using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace Glim
{
    public partial class BakeContext
    {
        // Optional preview backends may warm up during atlas packing.
        partial void BeforePacking();

        void PackGroup(GlimLightmapGroup lightmapGroup, List<MeshRenderer> renderers,
            Dictionary<MeshRenderer, List<MeshRenderer>> lowerLods, uint groupIndex,
            int groupCount, PreviewMeshBindings restore)
        {
            bool split = lightmapGroup.packingType == UVPackingType.SplitCharts;
            if (!split && lightmapGroup.packingType != UVPackingType.ScaleOffset)
            {
                foreach (var renderer in renderers)
                {
                    renderer.enlightenVertexStream = null;
                    renderer.additionalVertexStreams = null;
                    renderer.lightmapScaleOffset = new Vector4(1, 1, 0, 0);
                }
                return;
            }

            var sw = Stopwatch.StartNew();
            bool bruteForce = lightmapGroup.bruteForce;
            bool holeFilling = lightmapGroup.holeFilling;
            float worldScaleExponent = lightmapGroup.scaleExponent;
            var packer = UVPacking.uvpacker_create(lightmapGroup.Width, lightmapGroup.Height, lightmapGroup.packingIterations, bruteForce, holeFilling, split, worldScaleExponent);
            string progressTitle = $"Packing UVs (group {groupIndex + 1}/{groupCount})";
            try
            {
                // per renderer: true = split charts (uv mesh), false = scale offset
                var rendererSplit = new bool[renderers.Count];
                for (int rendererIndex = 0; rendererIndex < renderers.Count; rendererIndex++)
                {
                    var r = renderers[rendererIndex];
                    if (EditorUtility.DisplayCancelableProgressBar(progressTitle, $"Adding {r.name}", (float)rendererIndex / renderers.Count))
                    {
                        throw new OperationCanceledException("UV packing cancelled");
                    }
                    // lower LODs reuse the LOD0 scale offset, so LOD0 can't be split
                    rendererSplit[rendererIndex] = !lowerLods.ContainsKey(r) && Glim.UseSplitCharts(r, split);
                    AddMesh(packer, r, rendererIndex, rendererSplit[rendererIndex]);
                }

                bool cancelled = false;
                UVPacking.ProgressCallback progressCallback = (iteration, iterationCount) =>
                {
                    cancelled = EditorUtility.DisplayCancelableProgressBar(progressTitle, $"Iteration {iteration + 1}/{iterationCount}", (float)iteration / iterationCount);
                    return cancelled;
                };

                if (isPreview) BeforePacking();
                bool success = UVPacking.uvpacker_pack_progress(packer, progressCallback);
                GC.KeepAlive(progressCallback);

                if (cancelled)
                {
                    throw new OperationCanceledException("UV packing cancelled");
                }

                if (!success)
                {
                    throw new Exception("UV Packing failed, try increasing lightmap resolution, packing iteration count or brute force mode or disable ensure padding");
                }

                sw.Stop();
                var elapsed = sw.ElapsedMilliseconds;

                ApplyLayout(packer, renderers, rendererSplit, restore);
                float coverage = UVPacking.uvpacker_get_coverage(packer);
                Bake.bakeMessages.AppendLine($"Group {groupIndex} UVs packed in {elapsed}ms with {coverage * 100.0f}% coverage");
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                UVPacking.uvpacker_destroy(packer);
            }
        }

        static unsafe void AddMesh(IntPtr packer, MeshRenderer renderer, int index, bool split)
        {
            var mesh = renderer.GetComponent<MeshFilter>().sharedMesh;
            var positions = mesh.vertices;
            renderer.transform.TransformPoints(positions);
            var uvs = mesh.HasVertexAttribute(VertexAttribute.TexCoord1) ? mesh.uv2 : mesh.uv;
            var indices = mesh.triangles;
            fixed (Vector3* p = positions)
            fixed (Vector2* uv = uvs)
            fixed (int* i = indices)
            {
                var mode = split ? UVPacking.SplitMode.Split : UVPacking.SplitMode.ScaleOffset;
                UVPacking.uvpacker_add_mesh_ex(packer, p, (uint)positions.Length, uv, (uint)uvs.Length,
                    i, (uint)indices.Length, renderer.scaleInLightmap, (uint)index, mode);
            }
        }

        static void ApplyLayout(IntPtr packer, List<MeshRenderer> renderers, bool[] split, PreviewMeshBindings restore)
        {
            for (int index = 0; index < renderers.Count; ++index)
            {
                var renderer = renderers[index];
                if (!split[index])
                {
                    renderer.enlightenVertexStream = null;
                    renderer.additionalVertexStreams = null;
                    renderer.lightmapScaleOffset = UVPacking.uvpacker_get_scale_offset(packer, (uint)index);
                    continue;
                }

                var uvs = UVPacking.GetMeshUvs(packer, (uint)index);
                var source = renderer.GetComponent<MeshFilter>().sharedMesh;
                if (uvs == null || uvs.Length != source.vertexCount)
                {
                    Debug.LogError($"Uv packing failed for renderer {renderer.name}", renderer);
                    continue;
                }
                var clone = Object.Instantiate(source);
                restore.TemporaryMeshes.Add(clone);
                clone.name = "GlimUV_" + clone.name;
                clone.uv2 = uvs;
                renderer.enlightenVertexStream = clone;
                renderer.additionalVertexStreams = null;
                renderer.lightmapScaleOffset = new Vector4(1, 1, 0, 0);
            }
        }
    }
}
