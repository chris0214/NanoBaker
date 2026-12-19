using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glim
{
    public partial class BakeContext
    {
        private static int GetDepth(Transform t)
        {
            int depth = 0;
            while (t.parent != null) { t = t.parent; depth++; }
            return depth;
        }

        void ExportRenderers(GameObject[] rootObjects, GlimLightmapGroup globalGroup, SerializedObject lda, bool builtIn)
        {
            var lowerLodSet = new HashSet<MeshRenderer>();
            var lowerLods = FindLowerLods(rootObjects, lowerLodSet);
            var groupMap = CollectGroups(rootObjects, globalGroup, lowerLodSet, isPreview, out previewTemporaryCount);
            uint groupIndex = 0;
            int mrDataOffset = 0;
            foreach (var (lightmapGroup, renderers) in groupMap)
            {
                var rendererArray = renderers.ToArray();
                using var restore = new PreviewMeshBindings(rendererArray);
                // Packing is temporary for both modes. The new scale and UV mesh
                // are stored in the staged LightingData, applied only on success.
                if (isPreview) previewRenderers.AddRange(rendererArray);
                PackGroup(lightmapGroup, renderers, lowerLods, groupIndex, groupMap.Count, restore);

                if (!isPreview && !lightmapGroup.discard)
                {
                    var savedRenderers = IncludeLowerLods(rendererArray, lowerLods, restore);
                    mrDataOffset = SaveRenderers(lda, lightmapGroup, savedRenderers, groupIndex, mrDataOffset);
                }

                groups.Add(new BakeContextGroup(lightmapGroup, rendererArray));
                if (isPreview)
                {
                    previewLayoutMatches &= restore.MatchesBakedLayout((int)groupIndex);
                    previewRepackSafe &= lightmapGroup.packingType == UVPackingType.ScaleOffset &&
                        lowerLodSet.Count == 0 && restore.CanRebindOffsets;
                    foreach (var r in rendererArray) previewOffsets.Add((r, r.lightmapScaleOffset));
                }
                sceneMesh.AddRange(Glim.ExtractMeshData(rendererArray, groupIndex,
                    isPreview && builtIn && QualitySettings.activeColorSpace == ColorSpace.Linear));
                groupIndex++;
            }
        }

        internal static Dictionary<MeshRenderer, List<MeshRenderer>> FindLowerLods(
            GameObject[] rootObjects, HashSet<MeshRenderer> lowerLodSet)
        {
            // Only LOD0 gets baked. Lower LODs share the LOD0 uv space: they get the same lightmap
            // and scale offset as the LOD0 renderer they belong to, so LOD0 can't use split charts.
            var lodGroups = rootObjects.SelectMany(x => x.GetComponentsInChildren<LODGroup>(false));
            var lowerLods = new Dictionary<MeshRenderer, List<MeshRenderer>>(); // LOD0 -> lower LODs
            foreach (var lodGroup in lodGroups)
            {
                var lods = lodGroup.GetLODs();
                if (lods.Length < 2) continue;

                var lod0 = lods[0].renderers.OfType<MeshRenderer>().ToArray();

                for (int i = 1; i < lods.Length; i++)
                {
                    var lodRenderers = lods[i].renderers.OfType<MeshRenderer>().ToArray();
                    for (int j = 0; j < lodRenderers.Length; j++)
                    {
                        var mr = lodRenderers[j];
                        if (!mr || lod0.Contains(mr)) continue;

                        // always excluded from the bake, even without a LOD0 to share with
                        lowerLodSet.Add(mr);

                        if (lod0.Length == 0) continue;

                        // match renderers by index when LOD0 has several of them
                        var parent = lod0[Mathf.Min(j, lod0.Length - 1)];
                        if (!parent) continue;

                        if (!lowerLods.TryGetValue(parent, out var list))
                        {
                            list = new List<MeshRenderer>();
                            lowerLods[parent] = list;
                        }
                        list.Add(mr);
                    }
                }
            }
            return lowerLods;
        }

        internal static Dictionary<GlimLightmapGroup, List<MeshRenderer>> CollectGroups(
            GameObject[] rootObjects, GlimLightmapGroup globalGroup, HashSet<MeshRenderer> lowerLodSet,
            bool isPreview, out int previewTemporaryCount, bool log = true)
        {
            previewTemporaryCount = 0;
            var allSelectors = rootObjects
                .SelectMany(x => x.GetComponentsInChildren<GlimLightmapGroupSelector>(false))
                .Where(x => x.enabled)
                .ToArray();

            Array.Sort(allSelectors, (a, b) => GetDepth(b.transform).CompareTo(GetDepth(a.transform)));

            var groupMap = new Dictionary<GlimLightmapGroup, List<MeshRenderer>>();
            var claimed = new HashSet<MeshRenderer>();

            foreach (var selector in allSelectors)
            {
                if (selector.group == null) continue;

                var renderers = selector.GetComponentsInChildren<MeshRenderer>(false)
                    .Where(x => !lowerLodSet.Contains(x) && Glim.IsLightmapStatic(x, log));

                foreach (var r in renderers)
                {
                    if (claimed.Add(r))
                    {
                        if (!groupMap.TryGetValue(selector.group, out var list))
                        {
                            list = new List<MeshRenderer>();
                            groupMap[selector.group] = list;
                        }
                        list.Add(r);
                    }
                }
            }

            var allRenderers = rootObjects.SelectMany(x => x.GetComponentsInChildren<MeshRenderer>(false));

            var unclaimedRenderers = new List<MeshRenderer>();
            foreach (var r in allRenderers)
            {
                if (claimed.Contains(r) || lowerLodSet.Contains(r))
                {
                    continue;
                }

                bool temporary = isPreview && PreviewSceneSync.Temporary(r, ScenePreview.RestartMeshes);
                if (temporary || Glim.IsLightmapStatic(r, log))
                {
                    unclaimedRenderers.Add(r);
                    if (temporary) previewTemporaryCount++;
                }
            }
            if (unclaimedRenderers.Count > 0)
            {
                if (groupMap.TryGetValue(globalGroup, out var assigned)) assigned.AddRange(unclaimedRenderers);
                else groupMap[globalGroup] = unclaimedRenderers;
            }
            return groupMap;
        }

        static List<MeshRenderer> IncludeLowerLods(MeshRenderer[] rendererArray,
            Dictionary<MeshRenderer, List<MeshRenderer>> lowerLods, PreviewMeshBindings restore)
        {
            // lower LODs aren't baked, they use the LOD0 lightmap and scale offset
            var savedRenderers = new List<MeshRenderer>(rendererArray);
            foreach (var lod0 in rendererArray)
            {
                if (!lowerLods.TryGetValue(lod0, out var lodList)) continue;

                foreach (var lod in lodList)
                {
                    if (!Glim.IsLightmapStatic(lod)) continue;

                    restore.Capture(lod);
                    lod.enlightenVertexStream = null;
                    lod.additionalVertexStreams = null;
                    lod.lightmapScaleOffset = lod0.lightmapScaleOffset;
                    savedRenderers.Add(lod);
                }
            }
            return savedRenderers;
        }

        static int SaveRenderers(SerializedObject lda, GlimLightmapGroup lightmapGroup,
            List<MeshRenderer> savedRenderers, uint groupIndex, int mrDataOffset)
        {
            var rendererDataIds = lda.FindProperty("m_LightmappedRendererDataIDs");
            var rendererData = lda.FindProperty("m_LightmappedRendererData");
            rendererDataIds.arraySize += savedRenderers.Count;
            rendererData.arraySize += savedRenderers.Count;

            for (int i = 0; i < savedRenderers.Count; i++)
            {
                MeshRenderer mr = savedRenderers[i];
                var scaleOffset = mr.lightmapScaleOffset;

                var ids = rendererDataIds.GetArrayElementAtIndex(mrDataOffset + i);
                var lmData = rendererData.GetArrayElementAtIndex(mrDataOffset + i);

                var soi = LightingData.ObjectToSOI(mr);

                ids.Next(true);
                ids.longValue = soi.MainLFID;
                ids.Next(false);
                ids.longValue = soi.PrefabLFID;

                lmData.FindPropertyRelative("lightmapIndex").intValue = (int)groupIndex;
                lmData.FindPropertyRelative("lightmapST").vector4Value = scaleOffset;
                lmData.FindPropertyRelative("lightmapSTDynamic").vector4Value = new Vector4(1, 1, 0, 0);

                lmData.FindPropertyRelative("terrainDynamicUVST").vector4Value = scaleOffset;
                lmData.FindPropertyRelative("terrainChunkDynamicUVST").vector4Value = scaleOffset;

                lmData.FindPropertyRelative("lightmapIndexDynamic").intValue = 65535;

                var uvMeshProp = lmData.FindPropertyRelative("uvMesh");
                if (lightmapGroup.packingType != UVPackingType.None && mr.enlightenVertexStream)
                {
                    Mesh uvMesh = mr.enlightenVertexStream;
                    AssetDatabase.AddObjectToAsset(uvMesh, lda.targetObject);
                    uvMeshProp.objectReferenceValue = uvMesh;
                }
                else
                {
                    uvMeshProp.objectReferenceValue = null;
                }
            }
            return rendererData.arraySize;
        }
    }

    public partial class Glim
    {
        // Whether a renderer gets split charts (uv mesh) or a single scale offset, given the group default.
        public static bool UseSplitCharts(Renderer renderer, bool groupSplit)
        {
            var settings = renderer.GetComponent<GlimRendererSettings>();
            var mode = settings ? settings.uvPacking : GlimUVPackingOverride.Group;

            if (mode == GlimUVPackingOverride.ScaleOffset) return false;
            if (mode == GlimUVPackingOverride.SplitCharts) return true;
            if (!groupSplit) return false;

            // the uv mesh only gets applied through static batching
            if (!GameObjectUtility.GetStaticEditorFlags(renderer.gameObject).HasFlag(StaticEditorFlags.BatchingStatic)) return false;

            // static batching takes precedence over gpu instancing, but shaders with the DisableBatching tag
            // skip static batching and would never get the uv mesh
            foreach (var mat in renderer.sharedMaterials)
            {
                if (!mat) continue;
                var disableBatching = mat.GetTag("DisableBatching", false, "False");
                if (!disableBatching.Equals("False", System.StringComparison.OrdinalIgnoreCase)) return false;
            }

            return true;
        }

        public static bool IsLightmapStatic(MeshRenderer renderer) => IsLightmapStatic(renderer, true);

        internal static bool IsLightmapStatic(MeshRenderer renderer, bool log)
        {
            if (!renderer.enabled)
            {
                return false;
            }

            var gameObject = renderer.gameObject;

            if (gameObject.activeInHierarchy == false)
            {
                return false;
            }

            if (!GameObjectUtility.GetStaticEditorFlags(gameObject).HasFlag(StaticEditorFlags.ContributeGI))
            {
                return false;
            }

            if (renderer.receiveGI != ReceiveGI.Lightmaps)
            {
                return false;
            }

            if (gameObject.transform is RectTransform)
            {
                return false;
            }

            if (renderer.scaleInLightmap == 0)
            {
                if (log) Debug.LogWarning($"Scale In Lightmap 0 not supported <a href=\"https://github.com/z3y/glim/issues/19\">(Read Issue #19)</a> GameObject {renderer.name} will not be baked.", renderer.gameObject);
                return false;
            }

            var filter = renderer.GetComponent<MeshFilter>();

            if (!filter)
            {
                return false;
            }

            var mesh = filter.sharedMesh;

            if (mesh == null)
            {
                return false;
            }

            var vertices = mesh.vertexCount;

            if (vertices <= 0)
            {
                return false;
            }

            if (mesh.subMeshCount <= 0)
            {
                return false;
            }

            bool hasUv0 = mesh.HasVertexAttribute(VertexAttribute.TexCoord0);
            bool hasUv1 = mesh.HasVertexAttribute(VertexAttribute.TexCoord1);

            if (!(hasUv0 || hasUv1))
            {
                if (log) Debug.LogError("Lightmap static mesh has no UV0 and no UV1.", mesh);
                return false;
            }

            if (!mesh.HasVertexAttribute(VertexAttribute.Normal))
            {
                if (log) Debug.LogError("Lightmap static mesh has no normals.", mesh);
                return false;
            }

            return true;
        }
    }

    // UV packing uses live Unity renderers. Put the original streams and atlas
    // bindings back as soon as the CPU copies exist, including on cancellation.
    internal sealed class PreviewMeshBindings : IDisposable
    {
        readonly List<(MeshRenderer renderer, Vector4 st, Mesh baked, Mesh additional)> _saved = new();
        internal readonly List<Mesh> TemporaryMeshes = new();
        internal bool CanRebindOffsets => !_saved.Exists(r => r.baked || r.additional);

        internal PreviewMeshBindings(MeshRenderer[] renderers)
        {
            foreach (var r in renderers) Capture(r);
        }

        internal void Capture(MeshRenderer r) =>
            _saved.Add((r, r.lightmapScaleOffset, r.enlightenVertexStream, r.additionalVertexStreams));

        // Comparing the actual packer output catches map edits even when the
        // number and resolution of the previously baked maps are unchanged.
        internal bool MatchesBakedLayout(int index)
        {
            foreach (var (r, st, baked, additional) in _saved)
                if (!r || r.lightmapIndex != index || r.lightmapScaleOffset != st ||
                    r.enlightenVertexStream != baked || r.additionalVertexStreams != additional)
                    return false;
            return true;
        }

        public void Dispose()
        {
            foreach (var (r, st, baked, additional) in _saved)
            {
                if (!r) continue;
                r.lightmapScaleOffset = st;
                r.enlightenVertexStream = baked;
                r.additionalVertexStreams = additional;
            }
            foreach (var mesh in TemporaryMeshes)
                if (mesh && !EditorUtility.IsPersistent(mesh)) UnityEngine.Object.DestroyImmediate(mesh);
        }
    }
}
