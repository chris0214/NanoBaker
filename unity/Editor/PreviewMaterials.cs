// Copyright 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace Glim
{
    // Reuse the exact UV layout captured before the editor restored the baked scene.
    // Changing a slot, shader, cutout or emitter still goes through scene collection.
    sealed class PreviewMaterials : IDisposable
    {
        [DllImport("glim", CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        static extern unsafe bool app_preview_send_materials(void* pixels, uint count, uint* maps, uint words, byte replaceMaps, ulong revision);

        readonly SharpSurfaces surfaces;
        readonly MetalInputs metals;
        readonly ConservativeMeshCache cache;
        readonly List<(MeshRenderer renderer, Vector4 offset)> offsets;
        readonly MeshRenderer[] renderers;
        readonly List<int> properties = new();
        readonly Dictionary<Material, int> hashes = new();
        readonly Material[] watched;
        readonly List<Material> dirty = new();
        readonly int side;
        double checkAt;

        internal PreviewMaterials(BakeContext ctx, SharpSurfaces surfaces, IEnumerable<Material> materials)
        {
            this.surfaces = surfaces;
            if (ctx.screenLighting)
            {
                metals = new MetalInputs(ctx);
                ctx.metalInputs = metals.Build(surfaces);
            }
            side = (int)ctx.groups[0].settings.width;
            cache = new ConservativeMeshCache(side);
            offsets = ctx.previewOffsets;
            renderers = ctx.previewRenderers.ToArray();
            if ((ctx.previewRepackSafe || ctx.previewLayoutMatches) && offsets.Count == renderers.Length)
                foreach (var m in materials) if (Eligible(m)) hashes.Add(m, Hash(m));
            watched = new Material[hashes.Count];
            hashes.Keys.CopyTo(watched, 0);
        }

        static bool Eligible(Material m) => m && m.shader && PreviewSurface.Supports(m) &&
            m.renderQueue <= (int)UnityEngine.Rendering.RenderQueue.GeometryLast &&
            !MetaTexture.IsMaterialTransparent(m) && !MetaTexture.IsMaterialEmissive(m) &&
            !m.IsKeywordEnabled("_EMISSION") && (!m.HasProperty("_Mode") || m.GetFloat("_Mode") == 0);

        // Topology-affecting changes stay in the slower resource scan.
        internal bool Tracks(Material m) => hashes.ContainsKey(m) && Eligible(m);

        int Hash(Material m)
        {
            var h = new HashCode();
            h.Add(m.ComputeCRC());
            m.GetTexturePropertyNameIDs(properties);
            foreach (int id in properties) PreviewSceneSync.AddTexture(ref h, m.GetTexture(id));
            return h.ToHashCode();
        }

        internal bool Changed(double now)
        {
            if (now < checkAt) return false;
            checkAt = now + (side > 2048 ? .12 : .05);
            dirty.Clear();
            foreach (var m in watched)
            {
                if (!m) continue;
                int hash = Hash(m);
                if (hash == hashes[m]) continue;
                dirty.Add(m);
                hashes[m] = hash;
            }
            return dirty.Count != 0;
        }

        public void Dispose() => cache.Dispose();

        internal unsafe bool Send(ulong revision)
        {
            try
            {
                foreach (var m in dirty) surfaces?.Refresh(m);
                using var atlas = new MetaTexture(side, MetaTexture.AtlasType.Albedo);
                var request = atlas.CreateAtlas(renderers, MetaTexture.AtlasType.Albedo, cache, offsets);
                var maps = metals?.Build(surfaces, dirty);
                request.WaitForCompletion();
                if (request.hasError) return false;
                var pixels = request.GetData<Color32>();
                fixed (uint* data = maps)
                    return app_preview_send_materials(pixels.GetUnsafeReadOnlyPtr(), (uint)pixels.Length,
                        data, (uint)(maps?.Length ?? 0), (byte)(maps == null ? 0 : 1), revision);
            }
            catch (EntryPointNotFoundException) { return false; }
        }
    }
}
