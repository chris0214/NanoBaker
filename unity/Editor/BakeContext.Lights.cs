using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Glim
{
    public partial class BakeContext
    {
        static MaterialPropertyBlock sphereOverrides;

        // Union for a baked directional light with no cookie. No layout change:
        // position = centre, unused spot fields = radius and negative IOR,
        // unused cookie size/range = linear transmittance per metre.
        static void ExportGlassSphere(MeshRenderer sphere, ref Bindings.Light l)
        {
            if (!sphere || !sphere.enabled || sphere.forceRenderingOff || !sphere.gameObject.activeInHierarchy ||
                sphere.shadowCastingMode != ShadowCastingMode.Off ||
                (GameObjectUtility.GetStaticEditorFlags(sphere.gameObject) & StaticEditorFlags.ContributeGI) != 0) return;
            Material m = sphere.sharedMaterial;
            if (!m || !m.shader || m.shader.name != "Glim Lab/Solid Sphere") return;
            var matrix = sphere.localToWorldMatrix;
            Vector3 a = matrix.GetColumn(0), b = matrix.GetColumn(1), c = matrix.GetColumn(2);
            float r = a.magnitude * .5f;
            if (r < .0001f || Mathf.Abs(b.magnitude - 2*r) > .002f*r || Mathf.Abs(c.magnitude - 2*r) > .002f*r ||
                Mathf.Max(Mathf.Abs(Vector3.Dot(a,b)), Mathf.Max(Mathf.Abs(Vector3.Dot(a,c)), Mathf.Abs(Vector3.Dot(b,c)))) > .004f*r*r) return;
            float ior = m.GetFloat("_IOR");
            var tint = m.GetColor("_Tint");
            if (sphere.HasPropertyBlock())
            {
                sphereOverrides ??= new MaterialPropertyBlock();
                sphere.GetPropertyBlock(sphereOverrides);
                if (sphereOverrides.HasFloat("_IOR")) ior = sphereOverrides.GetFloat("_IOR");
                if (sphereOverrides.HasColor("_Tint")) tint = sphereOverrides.GetColor("_Tint");
            }
            if (QualitySettings.activeColorSpace == ColorSpace.Linear) tint = tint.linear;
            l.position = sphere.transform.position;
            l.spot_outer = r;
            l.spot_inner_percent = -Mathf.Clamp(ior, 1f, 2.4f);
            l.area_or_cookie_size = new Vector2(tint.r,tint.g);
            l.range = tint.b;
        }

        internal static Bindings.Light ExportLight(Light light, bool builtIn, List<Texture> uniqueCookies)
        {
            var gammaColor = light.color;
            if (light.useColorTemperature)
            {
                Color temperature = Mathf.CorrelatedColorTemperatureToRGB(light.colorTemperature).gamma;
                gammaColor *= temperature;
            }
            var linear = gammaColor.linear;

            var color = new Vector3(linear.r, linear.g, linear.b) * light.intensity;

            var lightType = Bindings.LightType.Directional;
            if (light.type == LightType.Directional)
            {
                lightType = Bindings.LightType.Directional;
            }
            else if (light.type == LightType.Point)
            {
                lightType = Bindings.LightType.Point;
            }
            else if (light.type == LightType.Rectangle)
            {
                lightType = Bindings.LightType.Area;
            }
            else if (light.type == LightType.Disc)
            {
                lightType = Bindings.LightType.Disc;
            }

            float radiusOrAngle = light.type == LightType.Directional ?
#if UNITY_6000_6_OR_NEWER
                Mathf.Deg2Rad * light.shadowAngle : light.shapeRadius;
#else
                Mathf.Deg2Rad * light.shadowAngle : light.shadowRadius;
#endif

            var l = new Bindings.Light
            {
                ty = lightType,
                position = light.transform.position,
                direction = light.transform.forward,
                up = light.transform.up,
                range = light.range,
                color = color,
                shadow_radius_or_angle = radiusOrAngle,
                mixed = light.lightmapBakeType == LightmapBakeType.Mixed ? (byte)1 : (byte)0,
                cookie = uint.MaxValue,
                cast_shadows = light.shadows == LightShadows.None ? (byte)0 : (byte)1,
                occlusion_channel = -1,
            };

#if UNITY_6000_1_OR_NEWER
            l.area_or_cookie_size = light.cookieSize2D;
#else
            l.area_or_cookie_size = new Vector2(light.cookieSize, light.cookieSize);
#endif

            if (light.type == LightType.Spot)
            {
                l.spot_outer = light.spotAngle;
                l.ty = Bindings.LightType.Spot;
                l.direction = -light.transform.forward;
                l.spot_inner_percent = 80;
            }
            if (light.type == LightType.Rectangle)
            {
                l.direction = -light.transform.forward;
                l.area_or_cookie_size = light.areaSize;
            }
            if (light.type == LightType.Disc)
            {
                l.direction = -light.transform.forward;
                l.area_or_cookie_size = new Vector2(light.areaSize.x, light.areaSize.x);
            }

            if (!builtIn && light.type == LightType.Spot)
                l.spot_inner_percent = light.innerSpotAngle / light.spotAngle * 100.0f;

            var options = light.GetComponent<GlimAdditionalLightSettings>();
            Texture cookie = light.cookie;
            if (options && options.enabled)
            {
                if (builtIn && !cookie && light.type == LightType.Directional && light.lightmapBakeType == LightmapBakeType.Baked)
                    ExportGlassSphere(options.glassSphere, ref l);
                if (light.type == LightType.Spot)
                    l.spot_inner_percent = light.innerSpotAngle / light.spotAngle * 100.0f;
                if ((light.type == LightType.Rectangle || light.type == LightType.Disc) && options.areaCookie)
                    cookie = options.areaCookie;
            }

            if (cookie is Texture2D || cookie is Cubemap)
            {
                int index = uniqueCookies.IndexOf(cookie);
                if (index < 0)
                {
                    index = uniqueCookies.Count;
                    uniqueCookies.Add(cookie);
                }
                l.cookie = (uint)index;
            }
            return l;
        }

        void ExportLights(GameObject[] rootObjects, GlimLightmapper lightmapper, bool builtIn, SerializedObject lda)
        {
            var lights = rootObjects.SelectMany(x => x.GetComponentsInChildren<Light>(false)).ToArray();
            var addedLights = new List<Light>(lights.Length);
            foreach (var light in lights)
            {
                if (!light.isActiveAndEnabled || light.lightmapBakeType == LightmapBakeType.Realtime)
                {
                    continue;
                }

                var l = ExportLight(light, builtIn, uniqueCookies);

                addedLights.Add(light);
                bakeLights.Add(l);
            }

            foreach (var cookie in uniqueCookies)
            {
                if (cookie is Texture2D tex)
                {
                    var pixels = GetPixels32(tex);
                    cookies.Add(new CookiePixelsData()
                    {
                        pixels = pixels,
                        width = (uint)tex.width,
                        height = (uint)tex.height,
                    });
                }
                else if (cookie is Cubemap cube)
                {
                    var pixels = CubemapToOctahedralPixels(cube, out int size);
                    cookies.Add(new CookiePixelsData
                    {
                        pixels = pixels,
                        width = (uint)size,
                        height = (uint)size,
                    });
                }
            }

            if (builtIn) fields.Build(addedLights, bakeLights, cookies);
            this.mixedMode = lightmapper.mixedMode;
            var mixedMode = lightmapper.mixedMode switch
            {
                MixedLightMode.BakedIndirect => MixedLightingMode.IndirectOnly,
                // MixedLightMode.Subtractive => MixedLightingMode.Subtractive,
                MixedLightMode.Shadowmask => MixedLightingMode.Shadowmask,
                _ => MixedLightingMode.IndirectOnly,
            };

            unityLights = addedLights;
            var lightsArray = addedLights.ToArray();
            List<int> occlusionChannels = new();
            if (mixedMode == MixedLightingMode.Shadowmask)
            {
                occlusionChannels = ShadowMaskChannelAssigner.Assign(lightsArray);
            }

            if (!isPreview)
            {
                var lightsProp = lda.FindProperty("m_Lights");
                var lightsOutputsProp = lda.FindProperty("m_LightBakingOutputs");
                Debug.Assert(lightsProp != null);
                Debug.Assert(lightsOutputsProp != null);

                lightsProp.arraySize = lightsArray.Length;
                lightsOutputsProp.arraySize = lightsArray.Length;
                for (int lightIndex = 0; lightIndex < lightsArray.Length; lightIndex++)
                {
                    var light = lightsArray[lightIndex];
                    var outputElement = lightsOutputsProp.GetArrayElementAtIndex(lightIndex);
                    var ids = lightsProp.GetArrayElementAtIndex(lightIndex);

                    int occlusionChannel = -1;
                    if (occlusionChannels.Count > 0)
                    {
                        occlusionChannel = occlusionChannels[lightIndex];
                        var l = bakeLights[lightIndex];
                        l.occlusion_channel = (sbyte)occlusionChannel;
                        bakeLights[lightIndex] = l;
                    }

                    // matches m_ProbeOcclusionLightIndex in the probes m_BakedLightOcclusion
                    outputElement.FindPropertyRelative("probeOcclusionLightIndex").intValue = occlusionChannel == -1 ? -1 : lightIndex;
                    outputElement.FindPropertyRelative("occlusionMaskChannel").intValue = occlusionChannel;

                    var mixedLightingMode = mixedMode;

                    if (occlusionChannel == -1)
                    {
                        mixedLightingMode = MixedLightingMode.IndirectOnly;
                    }

                    var mode = outputElement.FindPropertyRelative("lightmapBakeMode");
                    mode.FindPropertyRelative("lightmapBakeType").intValue = (int)light.lightmapBakeType;
                    mode.FindPropertyRelative("mixedLightingMode").intValue = (int)mixedLightingMode;

                    outputElement.FindPropertyRelative("isBaked").boolValue = true;

                    var soi = LightingData.ObjectToSOI(light);

                    ids.Next(true);
                    ids.longValue = soi.MainLFID;
                    ids.Next(false);
                    ids.longValue = soi.PrefabLFID;
                }
            }
        }
    }
}
