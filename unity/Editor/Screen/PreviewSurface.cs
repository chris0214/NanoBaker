// Copyright 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Glim
{
    // Camera-only copies. Feed the same metallic/roughness map to Unity and the tracer.
    sealed class PreviewSurface : IDisposable
    {
        const string Na = "Na-OpenPBR/OpenPBR";
        const string NaMirror = "Na-OpenPBR/Mirror";
        const string VrcMirror = "FX/MirrorReflection";
        readonly Dictionary<Material, RenderTexture> masks = new();
        Material pack;

        internal static bool Mirror(Material m) => m && m.shader &&
            (m.shader.name == NaMirror || m.shader.name == VrcMirror);

        internal static bool Supports(Material m) => m.shader.name switch
        {
            "Standard" or "Hidden/Glim/PreviewStandard" => m.GetFloat("_Mode") <= 1,
            Na or NaMirror => m.GetFloat("_BlendMode") == 0 && !MetaTexture.IsMaterialTransparent(m)
                && !m.IsKeywordEnabled("_OPENPBR_EMISSION") && !m.IsKeywordEnabled("_OPENPBR_COAT")
                && !m.IsKeywordEnabled("_PARALLAXMAP") && !m.IsKeywordEnabled("_DETAIL_MAP")
                && !m.IsKeywordEnabled("_OPENPBR_ANISOTROPY") && !m.IsKeywordEnabled("_OPENPBR_THINFILM"),
            VrcMirror => true,
            _ => false
        };

        internal void Update(Material m, Material copy)
        {
            if (m.shader.name == "Standard")
            {
                copy.CopyPropertiesFromMaterial(m);
                return;
            }
            bool vrc = m.shader.name == VrcMirror;
            bool mirror = Mirror(m);
            string map = vrc ? "_MainTex" : "_BaseColorMap";
            copy.mainTexture = m.GetTexture(map);
            copy.mainTextureScale = m.GetTextureScale(map);
            copy.mainTextureOffset = m.GetTextureOffset(map);
            copy.color = vrc ? Color.white : (m.GetColor("_BaseColor").linear * m.GetFloat("_BaseWeight")).gamma;
            float metal = mirror ? (vrc ? 1 : m.GetFloat("_MirrorStrength")) : m.GetFloat("_BaseMetalness");
            float rough = mirror ? 0 : m.GetFloat("_SpecularRoughness");
            copy.SetFloat("_Metallic", metal);
            copy.SetFloat("_Glossiness", 1 - rough);
            if (vrc) return;
            copy.SetTexture("_BumpMap", m.GetTexture("_BumpMap"));
            copy.SetFloat("_BumpScale", m.GetFloat("_BumpScale"));
            if (m.IsKeywordEnabled("_NORMALMAP")) copy.EnableKeyword("_NORMALMAP");
            else copy.DisableKeyword("_NORMALMAP");
            var src = mirror ? null : m.GetTexture("_ORMMap");
            var mask = src ? ConvertMask(m, src, metal, rough) : null;
            copy.SetTexture("_MetallicGlossMap", mask);
            copy.SetTexture("_OcclusionMap", mask);
            copy.SetFloat("_OcclusionStrength", m.GetFloat("_OcclusionStrength"));
            if (mask) copy.EnableKeyword("_METALLICGLOSSMAP");
            else copy.DisableKeyword("_METALLICGLOSSMAP");
        }

        RenderTexture ConvertMask(Material m, Texture src, float metal, float rough)
        {
            if (!pack) pack = new Material(Shader.Find("Hidden/Glim/MetalInputs")) { hideFlags = HideFlags.HideAndDontSave };
            if (!masks.TryGetValue(m, out var mask) || mask.width != src.width || mask.height != src.height)
            {
                if (mask) Object.DestroyImmediate(mask);
                masks[m] = mask = new RenderTexture(src.width, src.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                    { hideFlags = HideFlags.HideAndDontSave, useMipMap = true };
            }
            mask.wrapMode = src.wrapMode;
            mask.filterMode = src.filterMode;
            Vector4 channels = (int)m.GetFloat("_ORMChannelPreset") switch
            {
                1 or 2 => new Vector4(1, 3, 0, 1),
                3 => new Vector4(m.GetFloat("_AOChannel"), m.GetFloat("_RoughnessChannel"),
                    m.GetFloat("_MetallicChannel"), m.GetFloat("_RoughnessInvert")),
                _ => new Vector4(0, 1, 2, 0)
            };
            pack.SetTexture("_MetalTex", src);
            pack.SetVector("_Pack", new Vector4(metal, rough, 0, 2));
            pack.SetVector("_Channels", channels);
            var saved = RenderTexture.active;
            try { Graphics.Blit(Texture2D.whiteTexture, mask, pack, 0); }
            finally { RenderTexture.active = saved; }
            return mask;
        }

        public void Dispose()
        {
            if (pack) Object.DestroyImmediate(pack);
            foreach (var mask in masks.Values) if (mask) Object.DestroyImmediate(mask);
        }
    }
}
