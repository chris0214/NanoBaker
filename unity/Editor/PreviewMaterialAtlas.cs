// Copyright 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using Stopwatch = System.Diagnostics.Stopwatch;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glim
{
    // Only the target Scene View gets the temporary irradiance texture.
    // Repacked UV bindings are scoped to this camera and restored after drawing.
    internal sealed class PreviewMaterialAtlas : IDisposable
    {
        readonly PreviewSceneSync sync;
        readonly Texture2D baked;
        readonly LightmapData[] live = { new LightmapData() };
        readonly List<(Light light, LightBakingOutput output)> savedLights = new();
        readonly List<(MeshRenderer renderer, int index, Vector4 offset)> savedBindings = new();
        List<(MeshRenderer renderer, Vector4 offset)> offsets;
        LightmapData[] saved;
        Camera target;
        PreviewReflections reflections;
        ulong revision;
        static readonly int InteractiveID = Shader.PropertyToID("_GlimInteractiveOptics");
        float previousOptics;
        bool interactive;
        internal SharpSurfaces surfaces { get; private set; }
        internal bool UsesNativeAtlas => surfaces == null;
        bool versions = true;

        internal ulong FrameVersion(ulong id)
        {
            if (!versions) return 0;
            try { return Bindings.app_preview_atlas_version(id); }
            catch (EntryPointNotFoundException)
            {
                versions = false;
                return 0;
            }
        }
        bool haveView;
        Matrix4x4 view, projection;
        long navigationUntil;
        ulong lastDrawnEdit;
        long lastEditAt, dragUntil;

        internal bool FinishNavigation()
        {
            if (navigationUntil == 0 || Stopwatch.GetTimestamp() < navigationUntil) return false;
            navigationUntil = 0;
            return true;
        }

        internal const int MaxSide = 2048;
        internal ulong UploadedVersion { get; set; }

        // Older libraries have the original 1K entry point, but no version
        // query. Never request a large atlas on those installations.
        internal static bool SupportsSize(uint width, uint height)
        {
            if (width == 0 || width != height || width > MaxSide) return false;
            return width <= 1024 || width <= Bindings.app_preview_atlas_max_side();
        }

        internal static PreviewMaterialAtlas TryCreate(BakeContext ctx, PreviewSceneSync sync, out string status)
        {
            status = "已使用普通光追。原材质预览需要内置管线、线性空间、单场景、单组无方向贴图和烘焙间接光。";
            if (GraphicsSettings.currentRenderPipeline || QualitySettings.activeColorSpace != ColorSpace.Linear ||
                UnityEngine.SceneManagement.SceneManager.sceneCount != 1 || ctx.groups.Count != 1 ||
                ctx.lightmapMode != LightmapMode.NonDirectional || ctx.mixedMode != MixedLightMode.BakedIndirect)
                return null;

            var settings = ctx.groups[0].settings;
            if (settings.width > 0 && settings.width == settings.height && settings.width <= 4096 &&
                SharpSurfaces.Supports(ctx.previewRenderers))
            {
                status = "逐像素光照已开启。NaPBR 使用基础材质预览，平面镜使用光追倒影。";
                if (ctx.previewTemporaryCount > 0) status += $" 临时物体 {ctx.previewTemporaryCount} 个，仅参与预览。";
                return new PreviewMaterialAtlas(sync, null) { surfaces = new SharpSurfaces(ctx.previewRenderers) };
            }
            try
            {
                if (!SupportsSize(settings.width, settings.height)) return null;
            }
            catch (EntryPointNotFoundException)
            {
                status = "已使用普通光追。当前原生库只支持 1024 以内的原材质预览，更新 Glim 后请重启 Unity。";
                return null;
            }
            var materials = new List<Material>();
            bool found = false;
            foreach (var r in ctx.previewRenderers)
            {
                if (!r) continue;
                r.GetSharedMaterials(materials);
                foreach (var m in materials)
                    if (m && m.shader && m.shader.name == "Na-OpenPBR/OpenPBR") found = true;
                if (found) break;
            }
            if (!found)
            {
                status = "已使用普通光追。逐像素模式需要 Windows DX11、Standard 或基础不透明 NaPBR。复杂 NaPBR 可用已烘焙的贴图预览。";
                return null;
            }
            var maps = LightmapSettings.lightmaps;
            if ((!ctx.previewLayoutMatches && !ctx.previewRepackSafe) || maps.Length != 1 || maps[0] == null || !maps[0].lightmapColor ||
                maps[0].lightmapDir || maps[0].shadowMask ||
                maps[0].lightmapColor.width != settings.width || maps[0].lightmapColor.height != settings.height)
            {
                status = "已使用普通光追。请先烘焙一次，保持原来的物体和光照贴图排布。";
                return null;
            }
            try
            {
                Bindings.app_enable_preview_atlas(IntPtr.Zero);
                Bindings.app_preview_set_atlas_denoise(ScenePreview.DenoiseOriginalMaterials);
            }
            catch (EntryPointNotFoundException)
            {
                status = "已使用普通光追。请更新 Glim 原生库后重启 Unity。";
                return null;
            }
            status = $"正在用原材质绘制 {settings.width} × {settings.height} 光照贴图。请打开场景光照，停止预览后恢复上次烘焙。";
            if (!ctx.bakeReflectionProbes) status += "反射探针更新已关闭。";
            if (ctx.previewTemporaryCount > 0)
                status = $"临时试灯物体 {ctx.previewTemporaryCount} 个。要参与正式烘焙，请勾选「贡献全局照明」。";
            return new PreviewMaterialAtlas(sync, maps[0].lightmapColor) {
                offsets = ctx.previewLayoutMatches ? null : ctx.previewOffsets
            };
        }

        PreviewMaterialAtlas(PreviewSceneSync sync, Texture2D baked)
        {
            this.sync = sync;
            this.baked = baked;
            Camera.onPreCull += Bind;
            Camera.onPreRender += AfterCull;
            Camera.onPostRender += Unbind;
        }

        internal void Prepare(Camera camera, Texture2D atlas, PreviewReflections reflections, ulong revision)
        {
            Restore();
            // Reuse the normal interactive optics path on a camera drag.
            // Camera-only edits never invalidate the accumulated UV image.
            var current = camera.worldToCameraMatrix;
            var lens = camera.projectionMatrix;
            if (haveView && (current != view || lens != projection))
                navigationUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 8;
            view = current;
            projection = lens;
            haveView = true;
            target = camera;
            this.reflections = reflections;
            this.revision = revision;
            live[0].lightmapColor = atlas;
        }

        void Bind(Camera camera)
        {
            if (camera != target || !target || !ScenePreview.Target || ScenePreview.Target.camera != camera ||
                !live[0].lightmapColor || Bake.IsCancelling || ScenePreview.UpdatingGeometry) return;
            Restore();
            var maps = LightmapSettings.lightmaps;
            if (UsesNativeAtlas && (!baked || maps.Length != 1 || maps[0] == null || maps[0].lightmapColor != baked ||
                live[0].lightmapColor.width != baked.width || live[0].lightmapColor.height != baked.height))
            {
                ScenePreview.Stop();
                return;
            }
            try
            {
                if (UsesNativeAtlas) saved = maps;
                // A lamp edit can arrive while the last 2K frame is still
                // displayed. Use the existing interactive glass budget while
                // waiting and for the first few samples, never at convergence.
                bool pending = sync.Revision != revision;
                bool manipulating = revision > 1 || (revision != 0 && revision == sync.MotionRevision);
                uint sample = ScenePreview.FrameTiming.sample;
                // Time the burst from its first visible frame. On a busy GPU a
                // 2K result can already be >200 ms old when the camera binds it.
                long now = Stopwatch.GetTimestamp();
                if (!pending && manipulating && revision != lastDrawnEdit)
                {
                    if (lastDrawnEdit != 0 && now - lastEditAt < Stopwatch.Frequency &&
                        live[0].lightmapColor.width > 1024)
                        dragUntil = now + 2 * Stopwatch.Frequency;
                    lastEditAt = now;
                    lastDrawnEdit = revision;
                }
                bool recent = now - lastEditAt < Stopwatch.Frequency / 5 || now < dragUntil;
                // Never defer the final full-quality draw, even after a short drag.
                if (navigationUntil > now || pending || (manipulating && sample < ScenePreview.Samples && (sample < 16 || recent)))
                {
                    previousOptics = Shader.GetGlobalFloat(InteractiveID);
                    interactive = true;
                    Shader.SetGlobalFloat(InteractiveID, 1f);
                }
                if (RayStudio.Active) {
                    surfaces.Bind();
                    if (RayStudio.Mode != 3) sync.MatchPoses(surfaces);
                    RayStudio.Render(camera, live[0].lightmapColor);
                    if (RayStudio.Mode == 3) surfaces.Restore();
                }
                else LightmapSettings.lightmaps = live;
                if (offsets != null && !RayStudio.Active)
                {
                    foreach (var (r, offset) in offsets)
                    {
                        if (!r || (r.lightmapIndex == 0 && r.lightmapScaleOffset == offset)) continue;
                        savedBindings.Add((r, r.lightmapIndex, r.lightmapScaleOffset));
                        r.lightmapIndex = 0;
                        r.lightmapScaleOffset = offset;
                    }
                }
                if (!RayStudio.Active || RayStudio.Mode != 3) reflections.BindOriginal(revision);
                // A newly added baked lamp can still be selected for ForwardAdd
                // until its first bake. Exclude it for this camera's cull only.
                foreach (var l in sync.SceneLights)
                {
                    if (!l || !l.isActiveAndEnabled || l.lightmapBakeType != LightmapBakeType.Baked) continue;
                    var output = l.bakingOutput;
                    if (output.isBaked && output.lightmapBakeType == LightmapBakeType.Baked) continue;
                    savedLights.Add((l, output));
                    output.isBaked = true;
                    output.lightmapBakeType = LightmapBakeType.Baked;
                    l.bakingOutput = output;
                }
            }
            catch
            {
                Restore();
                throw;
            }
        }

        void AfterCull(Camera camera)
        {
            if (camera == target) RestoreLights();
        }

        void RestoreLights()
        {
            foreach (var (l, output) in savedLights)
                if (l) l.bakingOutput = output;
            savedLights.Clear();
        }

        void Unbind(Camera camera)
        {
            if (camera == target) Restore();
        }

        internal void Restore()
        {
            if (interactive)
            {
                Shader.SetGlobalFloat(InteractiveID, previousOptics);
                interactive = false;
            }
            foreach (var (r, index, offset) in savedBindings)
            {
                if (!r) continue;
                r.lightmapIndex = index;
                r.lightmapScaleOffset = offset;
            }
            savedBindings.Clear();
            surfaces?.Restore();
            reflections?.RestoreOriginal();
            if (saved != null)
            {
                LightmapSettings.lightmaps = saved;
                saved = null;
            }
            RestoreLights();
        }

        public void Dispose()
        {
            Camera.onPreCull -= Bind;
            Camera.onPreRender -= AfterCull;
            Camera.onPostRender -= Unbind;
            Restore();
            surfaces?.Dispose();
        }
    }
}
