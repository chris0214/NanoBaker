// Copyright 2026 克里斯提亚娜. One field per enabled light, resident for a bake/preview.
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glim
{
    internal sealed class CausticFields
    {
        const int Side = 1536;
        const string ComputeGuid = "893f14e1572f4d00bbeab0a5a4f061b4";
        readonly Dictionary<Light, (int key, Bindings.Light data)> loaded = new();

        static bool Optical(Material m) => m && m.shader &&
            (m.shader.name == OpticalMeshBuilder.ShaderName || m.shader.name == "Glim Lab/Glass in Mist");

        static GlimAdditionalLightSettings Options(Light light)
        {
            var o = light.GetComponent<GlimAdditionalLightSettings>();
            return o && o.enabled && o.glassMesh ? o : null;
        }

        // Read the same per-renderer overrides as OpticalMesh.shader.
        readonly MaterialPropertyBlock overrides = new();
        void Read(MeshRenderer r)
        {
            if (r.HasPropertyBlock()) r.GetPropertyBlock(overrides);
            else overrides.Clear();
        }
        float Scalar(Material m, string id) => overrides.HasFloat(id) ? overrides.GetFloat(id) : m.GetFloat(id);
        Color Colour(Material m, string id) => overrides.HasColor(id) ? overrides.GetColor(id) : m.GetColor(id);
        Texture Faces(Material m) => overrides.GetTexture("_Faces") ?? m.GetTexture("_Faces");

        int Key(Light l, GlimAdditionalLightSettings o, float aperture)
        {
            var r = o.glassMesh;
            var m = r.sharedMaterial;
            var h = new HashCode();
            h.Add(r.GetInstanceID());
            h.Add(r.localToWorldMatrix);
            h.Add(r.bounds);
            h.Add(r.enabled && !r.forceRenderingOff && r.gameObject.activeInHierarchy);
            h.Add(r.shadowCastingMode);
            h.Add(GameObjectUtility.GetStaticEditorFlags(r.gameObject));
            h.Add(m ? m.GetInstanceID() : 0);
            if (Optical(m))
            {
                Read(r);
                h.Add(Scalar(m,"_IOR"));
                h.Add(Scalar(m,"_Frost"));
                h.Add(Colour(m,"_Tint"));
                h.Add(Colour(m,"_FilmA").a);
                h.Add(Colour(m,"_FilmB").a);
                h.Add(Scalar(m,"_FilmAmount"));
                var faces = Faces(m);
                h.Add(faces ? faces.GetInstanceID() : 0);
                if (faces) h.Add(faces.updateCount);
            }
            h.Add(o.refractedShadows);
            h.Add(o.causticDepth);
            h.Add(o.causticWidth);
            h.Add(l.type);
            h.Add(l.lightmapBakeType);
            h.Add(l.type == LightType.Point ? l.transform.position : l.transform.forward);
            h.Add(aperture);
            h.Add((bool)l.cookie);
            h.Add((bool)o.glassSphere);
            return h.ToHashCode();
        }

        bool Valid(Light source, GlimAdditionalLightSettings o)
        {
            var r = o.glassMesh;
            if (!r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy) return false;
            Read(r);
            var m = r.sharedMaterial;
            if (source.cookie || o.glassSphere || source.lightmapBakeType != LightmapBakeType.Baked ||
                (source.type != LightType.Point && source.type != LightType.Directional) ||
                !Optical(m) || !Faces(m) ||
                r.bounds.extents.sqrMagnitude < 1e-9f ||
                r.shadowCastingMode != ShadowCastingMode.Off ||
                (GameObjectUtility.GetStaticEditorFlags(r.gameObject) & StaticEditorFlags.ContributeGI) != 0)
            {
                Debug.LogWarning("Glim 跳过网格焦散。请使用烘焙点光或平行光，清空遮罩和焦散球，选择关闭投影和贡献全局照明的 Glim/Optical Mesh。", source);
                return false;
            }
            if (source.type == LightType.Point &&
                Vector3.Distance(source.transform.position, r.bounds.center) <= 1.05f * r.bounds.extents.magnitude)
            {
                Debug.LogWarning("Glim 跳过网格焦散。点光源离玻璃太近，请移到模型包围球外。", source);
                return false;
            }
            return true;
        }

        public void Build(List<Light> sources, List<Bindings.Light> lights, List<CookiePixelsData> cookies)
        {
            for (int i = 0; i < sources.Count; i++)
            {
                var source = sources[i];
                var o = Options(source);
                if (!o) continue;
                var l = lights[i];
                if (Valid(source, o))
                {
                    var data = Shoot(source, o, ref l, out var angles, out var paths);
                    l.cookie = (uint)cookies.Count;
                    cookies.Add(data);
                    cookies.Add(angles);
                    if (o.refractedShadows) cookies.Add(paths);
                    lights[i] = l;
                }
                loaded.Add(source, (Key(source, o, l.shadow_radius_or_angle), l));
            }
        }

        // Only the geometrical inputs need a new texture. Colour and intensity
        // remain on the normal live update path, including off/on toggles.
        public bool NeedsRestart(Light source, ref Bindings.Light l, out int key)
        {
            var o = Options(source);
            key = o ? Key(source, o, l.shadow_radius_or_angle) : 0;
            if (!loaded.TryGetValue(source, out var entry)) return o != null;
            if (!o || entry.key != key) return true;
            var field = entry.data;
            if (field.spot_inner_percent == -8f || field.spot_inner_percent == -9f)
            {
                l.cookie = field.cookie;
                l.spot_inner_percent = field.spot_inner_percent;
                l.spot_outer = field.spot_outer;
                l.area_or_cookie_size = field.area_or_cookie_size;
                l.position = field.position;
                l.direction = field.direction;
                l.up = field.up;
            }
            return false;
        }

        CookiePixelsData Shoot(Light source, GlimAdditionalLightSettings o, ref Bindings.Light l, out CookiePixelsData angles, out CookiePixelsData paths)
        {
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(AssetDatabase.GUIDToAssetPath(ComputeGuid));
            if (!shader || !SystemInfo.supportsComputeShaders)
                throw new InvalidOperationException("无法运行网格焦散，请检查 MeshCaustic.compute 和显卡计算支持。");
            var r = o.glassMesh;
            var m = r.sharedMaterial;
            bool point = source.type == LightType.Point;
            Vector3 center = r.bounds.center;
            float radius = r.bounds.extents.magnitude;
            float distance = point ? Vector3.Distance(center, l.position) : 0;
            float aperture = Mathf.Max(0, l.shadow_radius_or_angle);
            if (!point) aperture = Mathf.Tan(Mathf.Min(1.4f, aperture));
            var axis = point ? (center - l.position).normalized : l.direction;
            var right = Vector3.Cross(Mathf.Abs(axis.y) > .98f ? Vector3.forward : Vector3.up, axis).normalized;
            l.up = Vector3.Cross(axis, right);
            l.direction = axis;
            if (!point) l.position = center;
            // Point/directional lights have no spot cone. The sentinel selects
            // a tiled depth lookup instead of a regular image / octahedral map.
            l.spot_inner_percent = o.refractedShadows ? -9f : -8f;
            // Include the lamp-facing part of the object for a glass base
            // resting directly on a receiver.
            float start = -radius;
            l.spot_outer = distance + start;
            l.area_or_cookie_size = new Vector2(Mathf.Max(.05f,o.causticWidth), Mathf.Max(.05f,o.causticDepth)-start);
            float span = point ? 2 * radius * (distance + aperture) / Mathf.Sqrt(distance*distance-radius*radius)
                               : 2 * radius * Mathf.Sqrt(1 + aperture*aperture);
            shader.SetMatrix("_ToLocal", r.worldToLocalMatrix);
            shader.SetVector("_Center", center);
            shader.SetVector("_Right", right);
            shader.SetVector("_Up", l.up);
            shader.SetVector("_Axis", axis);
            Color tint = Colour(m,"_Tint");
            shader.SetVector("_Tint", QualitySettings.activeColorSpace == ColorSpace.Linear ? tint.linear : tint);
            shader.SetFloat("_IOR", Mathf.Clamp(Scalar(m,"_IOR"),1,2.4f));
            shader.SetFloat("_Frost", Mathf.Clamp01(Scalar(m,"_Frost")));
            shader.SetVector("_Opacity", new Vector4(Colour(m,"_FilmA").a,Colour(m,"_FilmB").a,0,0) * Mathf.Clamp01(Scalar(m,"_FilmAmount")));
            shader.SetFloat("_Start", start);
            shader.SetFloat("_Span", span);
            shader.SetFloat("_Distance", distance);
            shader.SetFloat("_Width", l.area_or_cookie_size.x);
            shader.SetFloat("_Depth", l.area_or_cookie_size.y);
            shader.SetFloat("_Aperture", aperture);
            int clear = shader.FindKernel("Clear"), shoot = shader.FindKernel("Shoot"), resolve = shader.FindKernel("Resolve");
            using var flux = new ComputeBuffer(Side*Side,16);
            using var result = new ComputeBuffer(Side*Side,4);
            using var bend = new ComputeBuffer(Side*Side,8);
            using var directions = new ComputeBuffer(Side*Side,4);
            // Keep bindings valid on DX11 without allocating the extra 63 MiB
            // of temporary storage when using the straight shadow path.
            shader.SetInt("_WritePaths", o.refractedShadows ? 1 : 0);
            int pixelsForPaths = o.refractedShadows ? Side*Side : 1;
            using var entry = new ComputeBuffer(pixelsForPaths,12);
            using var leave = new ComputeBuffer(pixelsForPaths,12);
            using var endpoints = new ComputeBuffer(pixelsForPaths,4);
            foreach (int k in new[]{clear, shoot, resolve})
            {
                shader.SetBuffer(k,"_Flux",flux);
                shader.SetBuffer(k,"_Bend",bend);
                shader.SetBuffer(k,"_Entry",entry);
                shader.SetBuffer(k,"_Leave",leave);
            }
            shader.SetBuffer(resolve,"_Angles",directions);
            shader.SetBuffer(resolve,"_Paths",endpoints);
            shader.SetTexture(shoot,"_Faces",Faces(m));
            shader.SetBuffer(resolve,"_Pixels",result);
            shader.Dispatch(clear,Side/8,Side/8,1);
            shader.Dispatch(shoot,768/8,768/8,1);
            shader.Dispatch(resolve,Side/8,Side/8,1);
            var pixels = new Color32[Side*Side];
            result.GetData(pixels);
            angles = new CookiePixelsData { pixels = new Color32[Side*Side], width = Side, height = Side };
            directions.GetData(angles.pixels);
            paths = default;
            if (o.refractedShadows)
            {
                paths = new CookiePixelsData { pixels = new Color32[Side*Side], width = Side, height = Side };
                endpoints.GetData(paths.pixels);
            }
            return new CookiePixelsData { pixels = pixels, width = Side, height = Side };
        }
    }
}
