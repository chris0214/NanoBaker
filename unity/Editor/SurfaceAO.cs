// Copyright 2026 克里斯提亚娜
using System;
using System.Runtime.InteropServices;

namespace Glim
{
    // Snapshot on the main thread. The worker never reads the live component.
    internal readonly struct SurfaceAO
    {
        internal readonly float strength, radius, falloff;
        internal readonly uint samples;
        internal readonly bool merge, export;

        internal SurfaceAO(GlimLightmapper b, bool preview)
        {
            merge = b.occlusionMode == OcclusionMode.Independent;
            bool separate = b.occlusionMode == OcclusionMode.TextureOnly;
            bool enabled = merge || (separate && !preview);
            export = !preview && (separate || (merge && b.exportAO));
            samples = enabled ? Math.Clamp(b.aoSamples, 1u, 4096u) : 0;
            falloff = enabled ? Math.Clamp(b.aoFalloff, 0.1f, 8f) : 1f;
            strength = enabled ? Math.Clamp(b.aoStrength, 0f, 1f) : separate ? 0 : b.ambientOcclusion;
            radius = enabled ? Math.Max(b.aoRadius, 0.01f) : separate ? 0 : b.ambientOcclusionRange;
        }

        internal void Configure(IntPtr app, BakeContext ctx)
        {
            if (samples == 0) return;
            string list = export ? string.Join(",", ctx.groups.ConvertAll(g => g.aoGuid)) : null;
            var ids = Bindings.FfiString.FromString(list);
            try { Bindings.app_set_surface_ao(app, samples, falloff, merge ? 1u : 0u, ids); }
            finally { Marshal.FreeCoTaskMem(ids.raw); }
        }
    }
}
