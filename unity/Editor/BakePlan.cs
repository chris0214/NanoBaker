// Copyright 2026 克里斯提亚娜
using System;

namespace Glim
{
    // Both the inspector readout and the renderer use this plan. Presets never edit group assets.
    internal readonly struct BakePlan
    {
        internal readonly uint direct, indirect;
        internal readonly int probeScale;
        internal readonly bool protectDetail, forceDenoise;

        internal BakePlan(GlimLightmapper b, BakeQuality quality)
        {
            bool final = quality == BakeQuality.Final;
            forceDenoise = final || quality == BakeQuality.High;
            direct = Math.Max(b.directLightSamples, final ? 1024u : forceDenoise ? 256u : 0u);
            indirect = Math.Max(b.indirectSamples, final ? 4096u : forceDenoise ? 1024u : 0u);
            protectDetail = (final || b.protectDetail) && b.lightmapMode == LightmapMode.NonDirectional;
            int scale = b.reflectionProbesSuperSampling ? (b.reflectionProbesFourfold ? 4 : 2) : 1;
            probeScale = Math.Max(scale, final ? 4 : forceDenoise ? 2 : 1);
        }
    }
}
