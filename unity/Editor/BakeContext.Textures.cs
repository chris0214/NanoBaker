// Copyright 2026 克里斯提亚娜
using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Object = UnityEngine.Object;

namespace Glim
{
    public partial class BakeContext
    {
        // Blit can change the active target. Restore the caller's target on
        // every exit, including failures during conversion and CPU readback.
        static T[] Readback<T>(Texture source, int width, int height, bool floating,
            Material conversion, Func<Texture2D, T[]> read)
        {
            var previous = RenderTexture.active;
            RenderTexture target = null;
            Texture2D copy = null;
            try
            {
                target = floating
                    ? RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
                    : RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
                if (conversion) Graphics.Blit(null, target, conversion);
                else Graphics.Blit(source, target);

                RenderTexture.active = target;
                copy = new Texture2D(width, height, floating ? TextureFormat.RGBAFloat : TextureFormat.RGBA32, false, floating);
                copy.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                return read(copy);
            }
            finally
            {
                RenderTexture.active = previous;
                if (target) RenderTexture.ReleaseTemporary(target);
                if (copy) Object.DestroyImmediate(copy);
            }
        }

        public static Color32[] GetPixels32(Texture2D texture) =>
            texture.isReadable ? texture.GetPixels32() :
            Readback(texture, texture.width, texture.height, false, null, image => image.GetPixels32());

        // Keeps only the last channel: 1 comp -> R, 2 -> G, 4 -> A.
        // 3 comps (RGB) has no alpha, so it returns 1.0 (opaque).
        // Accepts RenderTexture too (e.g. terrain holes, R8 unorm where 1 = solid, 0 = hole).
        public static byte[] GetAlphaPixels(Texture texture)
        {
            int components = (int)GraphicsFormatUtility.GetComponentCount(texture.graphicsFormat);
            bool alpha8 = texture is Texture2D t2 && t2.format == TextureFormat.Alpha8; // samples as (1,1,1,a)

            var pixels = texture is Texture2D { isReadable: true } readable
                ? readable.GetPixels()
                : Readback(texture, texture.width, texture.height, true, null, image => image.GetPixels());

            var result = new byte[pixels.Length];
            for (int i = 0; i < pixels.Length; i++)
            {
                float a = alpha8 ? pixels[i].a : components switch
                {
                    1 => pixels[i].r,
                    2 => pixels[i].g,
                    4 => pixels[i].a,
                    _ => 1.0f
                };
                result[i] = (byte)Mathf.RoundToInt(Mathf.Clamp01(a) * 255f);
            }
            return result;
        }

        public static Color32[] CubemapToOctahedralPixels(Cubemap cube, out int size)
        {
            size = Mathf.Clamp(cube.width * 2, 64, 2048);
            const string path = "Packages/io.github.z3y.glim/Editor/CubemapToOctahedral.mat";
            var template = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (!template) throw new InvalidOperationException("缺少立方体贴图转换材质 " + path);
            var conversion = new Material(template);
            try
            {
                conversion.SetTexture("_Cube", cube);
                return Readback(null, size, size, false, conversion, image => image.GetPixels32());
            }
            finally
            {
                Object.DestroyImmediate(conversion);
            }
        }
    }
}
