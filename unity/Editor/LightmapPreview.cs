// Copyright 2026 克里斯提亚娜
using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glim
{
    // Synchronous, same-layout BIRP check. All temporary textures are owned by
    // the caller. Never hold global lighting overrides across editor updates.
    public static class LightmapPreview
    {
        static readonly int VolumeId = Shader.PropertyToID("_UdonLightVolume");
        static bool active;

        public static void Render(Camera camera, LightmapData[] maps, Texture3D volume = null)
        {
            if (!camera || !camera.targetTexture || GraphicsSettings.currentRenderPipeline)
                throw new ArgumentException("A BIRP camera with an offscreen target is required.");
            if (active || Bake.IsPreviewing || Bake.IsBaking)
                throw new InvalidOperationException("Another lighting operation is running.");
            var old = LightmapSettings.lightmaps;
            if (maps == null || maps.Length == 0 || maps.Length != old.Length)
                throw new ArgumentException("Expected a complete set of lightmaps for the current layout.");
            for (int i=0; i<old.Length; ++i)
            {
                if (old[i] == null || maps[i] == null || !old[i].lightmapColor ||
                    !Compatible(old[i].lightmapColor, maps[i].lightmapColor) ||
                    !Compatible(old[i].lightmapDir, maps[i].lightmapDir) ||
                    !Compatible(old[i].shadowMask, maps[i].shadowMask))
                    throw new ArgumentException($"Lightmap {i} does not match the current layout.");
            }
            Texture originalVolume = volume ? Shader.GetGlobalTexture(VolumeId) : null;
            if (volume && (!(originalVolume is Texture3D atlas) || atlas.depth != volume.depth ||
                           !Compatible(atlas, volume)))
                throw new ArgumentException("Expected an active Light Volumes atlas of matching dimensions.");
            active = true;
            var previous = RenderTexture.active;
            try
            {
                LightmapSettings.lightmaps = maps;
                if (volume) Shader.SetGlobalTexture(VolumeId, volume);
                camera.Render();
            }
            finally
            {
                try
                {
                    if (volume) Shader.SetGlobalTexture(VolumeId, originalVolume);
                    LightmapSettings.lightmaps = old;
                }
                finally
                {
                    RenderTexture.active = previous;
                    active = false;
                }
            }
        }

        static bool Compatible(Texture a, Texture b) =>
            a ? b && a.width == b.width && a.height == b.height && a.graphicsFormat == b.graphicsFormat : !b;
    }
}
