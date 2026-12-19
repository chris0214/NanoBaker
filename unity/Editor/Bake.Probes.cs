using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

#if LIGHT_VOLUMES_3
using VRCLightVolumes;
using VolumeComponent = VRCLightVolumes.LightVolumeInstance;
#elif GLIM_LIGHT_VOLUMES_PACKAGE
using VolumeComponent = VRCLightVolumes.LightVolume;
#endif

namespace Glim
{
    public partial class Bake
    {
        static void ApplyProbes(SerializedObject lda)
        {
            // apply light probes
            var lightProbesRef = lda.FindProperty("m_LightProbes").objectReferenceValue;
            SphericalHarmonicsL2 sh = new();
            var obj = lightProbesRef as LightProbes;
            Debug.Assert(obj != null);
            if (obj != null && _bakeProbesResults.Count > 0)
            {
                SphericalHarmonicsL2[] bakedProbesArray = obj.bakedProbes;
                int bakedCoeffCount = bakedProbesArray.Length;

                for (int i = 0; i < bakedCoeffCount; i++)
                {
                    Bindings.SHProbe probeData = _bakeProbesResults[i];

                    sh[0, 0] = probeData.L0.x; sh[0, 1] = probeData.L1_1.x; sh[0, 2] = probeData.L10.x; sh[0, 3] = probeData.L11.x; sh[0, 4] = probeData.L2_2.x; sh[0, 5] = probeData.L2_1.x; sh[0, 6] = probeData.L20.x; sh[0, 7] = probeData.L21.x; sh[0, 8] = probeData.L22.x;
                    sh[1, 0] = probeData.L0.y; sh[1, 1] = probeData.L1_1.y; sh[1, 2] = probeData.L10.y; sh[1, 3] = probeData.L11.y; sh[1, 4] = probeData.L2_2.y; sh[1, 5] = probeData.L2_1.y; sh[1, 6] = probeData.L20.y; sh[1, 7] = probeData.L21.y; sh[1, 8] = probeData.L22.y;
                    sh[2, 0] = probeData.L0.z; sh[2, 1] = probeData.L1_1.z; sh[2, 2] = probeData.L10.z; sh[2, 3] = probeData.L11.z; sh[2, 4] = probeData.L2_2.z; sh[2, 5] = probeData.L2_1.z; sh[2, 6] = probeData.L20.z; sh[2, 7] = probeData.L21.z; sh[2, 8] = probeData.L22.z;

                    bakedProbesArray[i] = sh;
                }

                obj.bakedProbes = bakedProbesArray;
                EditorUtility.SetDirty(obj);

                if (_context.mixedMode == MixedLightMode.Shadowmask)
                {
                    WriteProbeOcclusion(obj, bakedCoeffCount);
                }
            }

            DynamicGI.UpdateEnvironment();
            sh = RenderSettings.ambientProbe;

            var ambientProbeProp = lda.FindProperty("m_BakedAmbientProbeInLinear");
            var child = ambientProbeProp.Copy();
            var end = child.GetEndProperty();

            int coefficient = 0;

            if (child.Next(true))
            {
                do
                {
                    if (child.propertyType == SerializedPropertyType.Float)
                    {
                        child.floatValue = sh[coefficient / 9, coefficient % 9];
                        coefficient++;
                    }
                }
                while (child.Next(false) &&
                       !SerializedProperty.EqualContents(child, end));
            }
        }

        static void WriteProbeOcclusion(LightProbes probes, int probeCount)
        {
            using var so = new SerializedObject(probes);
            LightingData.InspectorModeObject.SetValue(so, InspectorMode.DebugInternal);

            var occlusionProp = so.FindProperty("m_BakedLightOcclusion");
            if (occlusionProp == null)
            {
                Debug.LogWarning("m_BakedLightOcclusion not found, light probe occlusion not written");
                return;
            }

            if (probeCount == 0)
            {
                occlusionProp.arraySize = 0;
                so.ApplyModifiedPropertiesWithoutUndo();
                return;
            }

            // size the inner arrays on a single element, growing the array copies the last element into the new ones
            occlusionProp.arraySize = 1;
            var first = occlusionProp.GetArrayElementAtIndex(0);
            var firstLightIndex = first.FindPropertyRelative("m_ProbeOcclusionLightIndex");
            var firstOcclusion = first.FindPropertyRelative("m_Occlusion");
            var firstChannel = first.FindPropertyRelative("m_OcclusionMaskChannel");

            if (firstLightIndex == null || firstOcclusion == null || firstChannel == null)
            {
                Debug.LogWarning("unexpected m_BakedLightOcclusion layout, light probe occlusion not written");
                return;
            }

            firstLightIndex.arraySize = 4;
            firstOcclusion.arraySize = 4;
            firstChannel.arraySize = 4;
            occlusionProp.arraySize = probeCount;

            // walk the whole array once in serialization order
            // every probe has 12 values: 4 light indices, 4 occlusions, 4 mask channels
            var it = occlusionProp.Copy();
            var end = occlusionProp.GetEndProperty();

            int valueIndex = 0;
            int valueCount = probeCount * 12;

            while (it.Next(true) && !SerializedProperty.EqualContents(it, end))
            {
                var type = it.propertyType;
                if (type != SerializedPropertyType.Integer && type != SerializedPropertyType.Float)
                {
                    continue;
                }

                // skip array sizes
                if (it.name != "data")
                {
                    continue;
                }

                if (valueIndex >= valueCount)
                {
                    break;
                }

                int probeIndex = valueIndex / 12;
                int field = (valueIndex % 12) / 4;
                int slot = valueIndex % 4;
                valueIndex++;

                Bindings.SHProbe probe = _bakeProbesResults[probeIndex];
                int lightIndex = probe.GetOcclusionLight(slot);

                if (field == 0)
                {
                    it.intValue = lightIndex;
                }
                else if (field == 1)
                {
                    it.floatValue = lightIndex == -1 ? 0.0f : Mathf.Clamp01(probe.GetOcclusion(slot));
                }
                else
                {
                    it.intValue = lightIndex == -1 ? -1 : slot;
                }
            }

            if (valueIndex != valueCount)
            {
                Debug.LogWarning($"light probe occlusion: wrote {valueIndex} of {valueCount} values, unexpected m_BakedLightOcclusion layout");
            }

            so.ApplyModifiedPropertiesWithoutUndo();
        }

        public static Vector4[] GenerateProbeVolume(Vector3 center, Vector3 size, Quaternion rotation, Vector3Int resolution)
        {
            Vector4[] positions = new Vector4[resolution.x * resolution.y * resolution.z];

            Vector3 texelSize = new(
                size.x / resolution.x,
                size.y / resolution.y,
                size.z / resolution.z
            );

            Vector3 localOrigin = -size * 0.5f;
            localOrigin += texelSize / 2.0f;

            float radius = Mathf.Min(texelSize.x, texelSize.y, texelSize.z) / 2.0f;

            int i = 0;
            for (int z = 0; z < resolution.z; z++)
                for (int y = 0; y < resolution.y; y++)
                    for (int x = 0; x < resolution.x; x++)
                    {
                        Vector3 localPos = localOrigin + Vector3.Scale(new Vector3(x, y, z), texelSize);
                        Vector3 worldPos = center + rotation * localPos;

                        Vector4 probe = worldPos;
                        probe.w = radius;
                        positions[i++] = probe;
                    }

            return positions;
        }

#if GLIM_LIGHT_VOLUMES_PACKAGE || LIGHT_VOLUMES_3
        static void AddLightProbeVolumes(BakeContext ctx)
        {
#if LIGHT_VOLUMES_3
            var vrclv = ctx.scene.GetRootGameObjects()
                .SelectMany(x => x.GetComponentsInChildren<VRCLightVolumes.LightVolumeInstance>(false))
                .Where(x => x.enabled && x.Bake)
                .ToArray();
#else
            var vrclv = ctx.scene.GetRootGameObjects()
                .SelectMany(x => x.GetComponentsInChildren<VRCLightVolumes.LightVolume>(false))
                .Where(x => x.enabled)
                .ToArray();
#endif

            for (int i = 0; i < vrclv.Length; i++)
            {
                var lv = vrclv[i];
                var lvData = new LightProbeVolumeData
                {
                    indexStart = ctx.probePositions.Count,
                    id = lv.GetInstanceID(),
                    source = lv,
                    localToWorld = lv.transform.localToWorldMatrix,
                    resolution = lv.Resolution,
                };

                ctx.probeVolumes.Add(lvData);
                var volume = GenerateProbeVolume(lv.transform.position, lv.transform.lossyScale, lv.transform.rotation, lv.Resolution);
                ctx.probePositions.AddRange(volume);
            }
        }

        static void CreateLightVolumeTextures(BakeContext ctx, string directory, BakePublication publication)
        {
            var lvs = ctx.probeVolumes;
            publication.Track("VRCLightVolumes/LightVolumeAtlas.asset");

            // Match the component captured with the probes, even after a hierarchy reorder.
            // Validate the whole set before replacing any volume textures.
            foreach (var data in lvs)
            {
                var volume = data.source as VolumeComponent;
                if (!volume || volume.GetInstanceID() != data.id || volume.gameObject.scene != ctx.scene ||
                    !volume.isActiveAndEnabled || volume.Resolution != data.resolution ||
                    volume.transform.localToWorldMatrix != data.localToWorld ||
#if LIGHT_VOLUMES_3
                    !volume.Bake ||
#endif
                    data.indexStart + (long)data.resolution.x * data.resolution.y * data.resolution.z > _bakeProbesResults.Count)
                {
                    throw new InvalidOperationException("光照体积发生变化或采样不完整，已取消本次写入。");
                }
            }

            for (int volumeIndex = 0; volumeIndex < lvs.Count; volumeIndex++)
            {
                var data = lvs[volumeIndex];

                int w = data.resolution.x;
                int h = data.resolution.y;
                int d = data.resolution.z;

                int probeCount = w * h * d;

                TextureFormat format = TextureFormat.RGBAHalf;
                Texture3D tex0 = new(w, h, d, format, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
                Texture3D tex1 = new(w, h, d, format, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
                Texture3D tex2 = new(w, h, d, format, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };

                Color[] tex0Col = new Color[probeCount];
                Color[] tex1Col = new Color[probeCount];
                Color[] tex2Col = new Color[probeCount];

                int pixelIndex = 0;
                for (int i = data.indexStart; i < data.indexStart + probeCount; i++)
                {
                    var probe = _bakeProbesResults[i];

                    var L0 = probe.L0;
                    var L1x = probe.L11;
                    var L1y = probe.L1_1;
                    var L1z = probe.L10;

                    var L1r = new Vector3(L1x.x, L1y.x, L1z.x);
                    var L1g = new Vector3(L1x.y, L1y.y, L1z.y);
                    var L1b = new Vector3(L1x.z, L1y.z, L1z.z);

                    tex0Col[pixelIndex] = new Color(L0.x, L0.y, L0.z, L1r.z);
                    tex1Col[pixelIndex] = new Color(L1r.x, L1g.x, L1b.x, L1g.z);
                    tex2Col[pixelIndex] = new Color(L1r.y, L1g.y, L1b.y, L1b.z);

                    pixelIndex++;
                }

                tex0.SetPixels(tex0Col);
                tex1.SetPixels(tex1Col);
                tex2.SetPixels(tex2Col);
                tex0.Apply(false, false);
                tex1.Apply(false, false);
                tex2.Apply(false, false);

                var lv = (VolumeComponent)data.source;

                var globalId = GlobalObjectId.GetGlobalObjectIdSlow(lv.gameObject);
                var id = globalId.targetObjectId;

                var original = EditorJsonUtility.ToJson(lv);
                publication.OnRollback(() => { if (lv) EditorJsonUtility.FromJsonOverwrite(original, lv); });
                for (int channel = 0; channel < 3; ++channel)
                    publication.Track($"LV_{id}-{channel}.asset");
                AssetDatabase.CreateAsset(tex0, Path.Combine(directory, $"LV_{id}-0.asset"));
                AssetDatabase.CreateAsset(tex1, Path.Combine(directory, $"LV_{id}-1.asset"));
                AssetDatabase.CreateAsset(tex2, Path.Combine(directory, $"LV_{id}-2.asset"));

                if (!AssetDatabase.Contains(tex0) || !AssetDatabase.Contains(tex1) || !AssetDatabase.Contains(tex2))
                    throw new IOException("无法写入光照体积贴图。");
                lv.Texture0 = tex0;
                lv.Texture1 = tex1;
                lv.Texture2 = tex2;
#if LIGHT_VOLUMES_3
                lv.InvBakedRotation = Quaternion.Inverse(lv.transform.rotation);
#endif
                EditorUtility.SetDirty(lv);
            }

#if LIGHT_VOLUMES_3

            var manager = ctx.scene.GetRootGameObjects().SelectMany(x => x.GetComponentsInChildren<VRCLightVolumes.LightVolumeManager>(false)).FirstOrDefault();

            if (manager && lvs.Count > 0) GenerateVolumeAtlas(manager, publication);

#else
            var lvSetup = ctx.scene.GetRootGameObjects().SelectMany(x => x.GetComponentsInChildren<VRCLightVolumes.LightVolumeSetup>(false)).FirstOrDefault();
            if (lvSetup)
            {
                lvSetup.GenerateAtlas();
            }
#endif
        }

#endif
    }
}
