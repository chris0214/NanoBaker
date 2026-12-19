// Copyright 2026 克里斯提亚娜/椰果柠檬冰茶
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glim
{
    // At most one frame in flight. Capture guide textures in the same command
    // buffer as the mean, then run OIDN on a worker without touching Unity.
    internal static class CpuPreview
    {
        [DllImport("glim", CallingConvention = CallingConvention.Cdecl)]
        static extern unsafe int glim_oidn_preview(float* color, float* albedo, float* normal, int w, int h);

        sealed class Frame
        {
            internal readonly int width, height;
            internal readonly Vector4[][] data = new Vector4[3][];
            internal int remaining;
            internal ulong view, revision;
            internal uint sample;
            internal Task<int> task;
            internal bool failedRead, cancelled;

            internal Frame(int w, int h)
            {
                width = w;
                height = h;
                for (int i = 0; i < 3; ++i) data[i] = new Vector4[w * h];
            }

            internal unsafe int Filter()
            {
                fixed (Vector4* color = data[0], albedo = data[1], normal = data[2])
                    return glim_oidn_preview((float*)color, (float*)albedo, (float*)normal, width, height);
            }

            internal void Read(AsyncGPUReadbackRequest request, int index)
            {
                if (pending != this) return;
                if (request.hasError) failedRead = true;
                else
                {
                    var pixels = request.GetData<Vector4>();
                    if (pixels.Length == data[index].Length) pixels.CopyTo(data[index]);
                    else failedRead = true;
                }
                if (--remaining != 0) return;
                if (failedRead || view != RayStudio.Generation || revision != ScenePreview.SentRevision)
                    Complete(this, failedRead ? -7 : 0, false);
                else
                {
                    task = Task.Run(Filter);
                    EditorApplication.update += Poll;
                }
            }
        }

        static Frame pending, spare;
        static Texture2D output;
        static ulong outputView, outputRevision;
        static uint filtered;
        internal static Texture Result(ulong view, ulong revision) =>
            view == outputView && revision == outputRevision ? output : null;
        internal static uint Filtered => filtered;

        internal static void Queue(CommandBuffer cmd, RenderTexture color, RenderTexture albedo,
                                   RenderTexture normal, ulong view, ulong revision, uint sample, uint target)
        {
            if (pending != null || CourtMotion.Reduced) return;
            if (Result(view, revision) && (sample <= filtered ||
                (sample < target && sample - filtered < RayStudio.FilterEvery))) return;
            int w = color.width, h = color.height;
            if ((long)w * h > 16777216 || !SystemInfo.supportsAsyncGPUReadback)
            {
                RayStudio.CpuFailed("当前尺寸或设备不支持后台降噪");
                return;
            }
            var frame = spare != null && spare.width == w && spare.height == h ? spare : new Frame(w, h);
            spare = null;
            frame.view = view;
            frame.revision = revision;
            frame.sample = sample;
            frame.remaining = 3;
            pending = frame;
            cmd.RequestAsyncReadback(color, 0, r => frame.Read(r, 0));
            cmd.RequestAsyncReadback(albedo, 0, r => frame.Read(r, 1));
            cmd.RequestAsyncReadback(normal, 0, r => frame.Read(r, 2));
        }

        static void Poll()
        {
            var frame = pending;
            if (!frame.task.IsCompleted) return;
            EditorApplication.update -= Poll;
            int code;
            try { code = frame.task.GetAwaiter().GetResult(); }
            catch (Exception ex) { Debug.LogWarning(ex.Message); code = -8; }
            Complete(frame, code, true);
        }

        static void Complete(Frame frame, int code, bool processed)
        {
            pending = null;
            frame.task = null;
            if (!RayStudio.Active) return;
            if (frame.cancelled)
            {
                ScenePreview.Target?.Repaint();
                return;
            }
            bool current = frame.view == RayStudio.Generation && frame.revision == ScenePreview.SentRevision;
            if (current && code != 0) RayStudio.CpuFailed($"OIDN CPU 错误 {code}");
            else if (current && processed)
            {
                if (!output)
                    output = new Texture2D(frame.width, frame.height, TextureFormat.RGBAFloat, false, true)
                        { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point };
                output.SetPixelData(frame.data[0], 0);
                output.Apply(false, false);
                outputView = frame.view;
                outputRevision = frame.revision;
                filtered = frame.sample;
            }
            frame.failedRead = false;
            spare = frame;
            ScenePreview.Target?.Repaint();
        }

        internal static void Release()
        {
            if (pending?.task == null) pending = null;
            else pending.cancelled = true;
            spare = null;
            if (output) UnityEngine.Object.DestroyImmediate(output);
            output = null;
            filtered = 0;
        }
    }
}
