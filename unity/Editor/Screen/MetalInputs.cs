// Copyright 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Glim
{
    // Same vertex order as the native exporter. Never retain its geometry arrays.
    sealed class MetalInputs
    {
        const int Limit = 64 * 1024 * 1024;
        readonly (Material material, int length, bool alpha)[] meshes;
        readonly Dictionary<Material, uint[]> cache = new();
        readonly int vertices;

        internal MetalInputs(BakeContext ctx)
        {
            meshes = ctx.sceneMesh.OrderBy(m => (m.transparent ? 1 : 0) + (m.noShadows ? 2 : 0))
                .Select(m => (m.metalMaterial, m.vertices.Length, (bool)m.alphaTexture)).ToArray();
            vertices = meshes.Sum(m => m.length);
        }

        // A wall color edit must not read back every unrelated metal texture.
        internal uint[] Build(SharpSurfaces surfaces, List<Material> dirty = null)
        {
            var shader = Shader.Find("Hidden/Glim/MetalInputs");
            if (!shader || !shader.isSupported || vertices > 1500000) return null;
            bool rebuild = dirty == null;
            if (dirty != null)
                foreach (var m in dirty)
                {
                    rebuild |= cache.TryGetValue(m, out var old) && old != null;
                    cache.Remove(m);
                }

            var offsets = new Dictionary<Material, int>();
            var pack = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            int size = vertices, count = 0;
            try
            {
                foreach (var (source, _, alpha) in meshes)
                {
                    if (!source || offsets.ContainsKey(source)) continue;
                    var m = surfaces.Map(source);
                    if ((m.shader.name != "Standard" && m.shader.name != "Hidden/Glim/PreviewStandard") ||
                        m.GetFloat("_Mode") > 1 || m.IsKeywordEnabled("_GLOSSYREFLECTIONS_OFF")) continue;
                    if (!cache.TryGetValue(source, out var words))
                    {
                        cache[source] = words = Encode(pack, m, alpha, Limit - size);
                        rebuild |= words != null;
                    }
                    if (words == null || size + words.Length > Limit) continue;
                    offsets.Add(source, size);
                    size += words.Length;
                    count++;
                }
            }
            finally { Object.DestroyImmediate(pack); }
            MetalScreen.Count = count;
            // Null keeps the last snapshot. An explicit empty snapshot clears the last metal.
            if (!rebuild) return null;
            if (count == 0) return Array.Empty<uint>();
            var data = new uint[size];
            foreach (var pair in offsets) cache[pair.Key].CopyTo(data, pair.Value);
            int start = 0;
            foreach (var (source, length, _) in meshes)
            {
                if (source && offsets.TryGetValue(source, out int offset))
                    Array.Fill(data, (uint)offset, start, length);
                start += length;
            }
            return data;
        }

        static uint[] Encode(Material pack, Material m, bool alpha, int budget)
        {
            var mask = m.IsKeywordEnabled("_METALLICGLOSSMAP") ? m.GetTexture("_MetallicGlossMap") : null;
            var normal = m.IsKeywordEnabled("_NORMALMAP") ? m.GetTexture("_BumpMap") : null;
            var smooth = m.IsKeywordEnabled("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A") ? m.mainTexture : null;
            float metal = mask ? 1 : m.GetFloat("_Metallic");
            float gloss = m.GetFloat(mask || smooth ? "_GlossMapScale" : "_Glossiness");
            if (metal < .065f || gloss < .18f) return null;
            int side = mask || normal || smooth ? 1024 : 1;
            if (budget < 5 + side * side) return null;
            bool mirror = side == 1 && metal >= .9999f && gloss >= .9999f &&
                !m.mainTexture && !m.GetTexture("_OcclusionMap") && !m.IsKeywordEnabled("_EMISSION");
            int ts = mirror || m.IsKeywordEnabled("_EMISSION") ? 0 : m.mainTexture ? 512 : 1;
            if (5 + side * side + ts * ts > budget) ts = 0;
            var tint = m.GetColor("_Color").linear;
            var st = alpha ? Vector2.one : m.mainTextureScale;
            var uv = alpha ? Vector2.zero : m.mainTextureOffset;
            var data = new uint[5 + side * side + ts * ts];
            data[0] = mirror ? 0u : (uint)side | ((uint)ts << 16);
            var header = mirror ? new Vector4(tint.r,tint.g,tint.b,0) : new Vector4(st.x,st.y,uv.x,uv.y);
            for (int i=0; i<4; i++) data[1+i] = unchecked((uint)BitConverter.SingleToInt32Bits(header[i]));
            if (side == 1) data[5] = 0x80800000u | Byte(metal) | (Byte(gloss) << 8);
            else
            {
                pack.SetTexture("_MetalTex", mask ? mask : Texture2D.whiteTexture);
                pack.SetTexture("_Normals", normal ? normal : Texture2D.normalTexture);
                pack.SetTexture("_TintMap", smooth);
                pack.SetVector("_Pack", new Vector4(metal,gloss,normal ? m.GetFloat("_BumpScale") : 0,smooth ? 3 : 0));
                Read(pack, side, data, 5);
                int i = 5;
                while (i < 5 + side*side && ((data[i] & 255) < 16 || (data[i] & 65280) < 45*256)) i++;
                if (i == 5 + side*side) return null;
            }
            if (ts == 1)
                data[^1] = 0xff000000u | Tint(tint.r) | (Tint(tint.g) << 8) | (Tint(tint.b) << 16);
            else if (ts > 1)
            {
                pack.SetVector("_Pack", new Vector4(0,0,0,1));
                pack.SetVector("_TintLinear", tint);
                pack.SetTexture("_TintMap", m.mainTexture);
                Read(pack, ts, data, 5 + side * side);
            }
            return data;
        }

        static uint Byte(float x) => (uint)Mathf.RoundToInt(255 * Mathf.Clamp01(x));
        static uint Tint(float x) => Byte(Mathf.Sqrt(Mathf.Clamp01(x)));

        static void Read(Material pack, int size, uint[] data, int offset)
        {
            var tex = RenderTexture.GetTemporary(size,size,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear);
            var prev = RenderTexture.active;
            var copy = new Texture2D(size,size,TextureFormat.RGBA32,false,true);
            try
            {
                Graphics.Blit(Texture2D.whiteTexture,tex,pack,0);
                RenderTexture.active = tex;
                copy.ReadPixels(new Rect(0,0,size,size),0,0,false);
                Unity.Collections.NativeArray<uint>.Copy(copy.GetRawTextureData<uint>(),0,data,offset,size*size);
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(tex);
                Object.DestroyImmediate(copy);
            }
        }
    }
}
