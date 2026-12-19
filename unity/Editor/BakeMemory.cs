// Copyright 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;

namespace Glim
{
    internal sealed class BakeMemory
    {
        const long MiB = 1024 * 1024;
        readonly HashSet<Texture> textures = new();
        long pixels, largest, textureBytes;
        internal long indices;
        internal int maps;
        internal int estimateMiB, budgetMiB, capacityMiB;
        internal string label;

        internal void AddMap(GlimLightmapGroup group)
        {
            long side = group ? group.Width : 2048;
            pixels += side * side;
            largest = Math.Max(largest, side * side);
            maps++;
        }

        internal void CountTextures(Material m)
        {
            foreach (int id in m.GetTexturePropertyNameIDs())
            {
                var t = m.GetTexture(id);
                if (t && textures.Add(t)) textureBytes += Profiler.GetRuntimeMemorySizeLong(t);
            }
        }

        // Empirical editor peak, calibrated with single 2K/4K/8K bakes. Source texture sizes
        // are a proxy. Leave headroom for driver, packing, coverage and denoiser variability.
        internal void Estimate(GlimLightmapper b, BakeQuality quality, BakeCheck check, GameObject[] roots)
        {
            textures.Clear(); // A saved inspector report must not keep source textures loaded.
            var plan = new BakePlan(b, quality);
            var ao = new SurfaceAO(b, false);
            long perPixel = 36 + (ao.samples > 0 ? 4 : 0) + (ao.export ? 2 : 0);
            if (b.lightmapMode != LightmapMode.NonDirectional) perPixel += 16;
            if (b.mixedMode == MixedLightMode.Shadowmask) perPixel += 8;
            long work = largest * (plan.protectDetail ? 24 : 14);
            long probes = 0;
            if (b.bakeReflectionProbes)
                foreach (var p in roots.SelectMany(r => r.GetComponentsInChildren<ReflectionProbe>()))
                {
                    if (!p.enabled || p.mode != ReflectionProbeMode.Baked) continue;
                    long side = GlimLightmapperEditor.ProbeSize(p.resolution, plan.probeScale);
                    probes += side * side * 6 * 8;
                }
            // Atlas work buffers and reflection captures run in separate stages.
            long bytes = 1800 * MiB + textureBytes + indices * 64 + Math.Max(pixels * perPixel + work, probes);
            estimateMiB = (int)((bytes + MiB - 1) / MiB);
            budgetMiB = (int)Math.Ceiling(estimateMiB * 1.25);
            string device = SystemInfo.graphicsDeviceName;
            string selected = VulkanDevice.SelectedName;
            if (string.IsNullOrEmpty(selected) ? VulkanDevice.Devices.Length == 1 && VulkanDevice.Devices[0] == device : selected == device)
                capacityMiB = Math.Max(0, SystemInfo.graphicsMemorySize);
            label = $"{maps} 张光照图 · 预计峰值 {estimateMiB / 1024f:F1} GiB · 建议预留 {budgetMiB / 1024f:F1} GiB";
            if (capacityMiB > 0 && budgetMiB >= capacityMiB)
                check.Warn(b, $"建议预留量已达到显卡总容量（{capacityMiB / 1024f:F1} GiB）。请降低贴图分辨率或反射超采样。");
        }
    }
}
