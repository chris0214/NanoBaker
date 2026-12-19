// Copyright 2026 克里斯提亚娜
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glim
{
    // Inspect the actual capture origin, not the offset influence box. No colliders required.
    internal static class ProbePlacement
    {
        static readonly Vector3[] Directions = {
            Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back
        };

        internal static void Inspect(GameObject[] roots, BakeCheck report)
        {
            var probes = roots.SelectMany(r => r.GetComponentsInChildren<ReflectionProbe>())
                .Where(p => p.isActiveAndEnabled && p.mode == ReflectionProbeMode.Baked).ToArray();
            report.probes = probes.Length;
            if (probes.Length == 0) return;

            var geometry = roots.SelectMany(r => r.GetComponentsInChildren<MeshRenderer>())
                .Where(r => r.enabled && !r.forceRenderingOff && r.shadowCastingMode != ShadowCastingMode.ShadowsOnly &&
                    (GameObjectUtility.GetStaticEditorFlags(r.gameObject) & StaticEditorFlags.ReflectionProbeStatic) != 0)
                .ToArray();
            var vertices = new List<Vector3>();
            var indices = new List<int>();
            foreach (var probe in probes)
            {
                var eye = probe.transform.position;
                // Ignore distant occluders outside the useful scale of a small local probe.
                float limit = Mathf.Max(probe.nearClipPlane, Mathf.Min(1.25f, probe.size.magnitude * .5f));
                bool clipped = false;
                var hits = Enumerable.Repeat(float.PositiveInfinity, Directions.Length).ToArray();
                foreach (var r in geometry)
                {
                    if ((probe.cullingMask & (1 << r.gameObject.layer)) == 0 ||
                        r.bounds.SqrDistance(eye) > limit * limit || !r.TryGetComponent<MeshFilter>(out var filter)) continue;
                    var mesh = filter.sharedMesh;
                    if (!mesh) continue;
                    var inv = r.worldToLocalMatrix;
                    var origin = inv.MultiplyPoint3x4(eye);
                    mesh.GetVertices(vertices);
                    for (int sub = 0; sub < mesh.subMeshCount; sub++)
                    {
                        if (mesh.GetTopology(sub) != MeshTopology.Triangles) continue;
                        mesh.GetTriangles(indices, sub);
                        for (int d = 0; d < hits.Length; d++)
                        {
                            if (!r.bounds.IntersectRay(new Ray(eye, Directions[d]), out float t) || t > limit) continue;
                            hits[d] = Nearest(vertices, indices, origin, inv.MultiplyVector(Directions[d]), hits[d], probe.nearClipPlane, ref clipped);
                        }
                    }
                }
                if (hits.Max() <= limit)
                    report.Warn(probe, $"取景点六个方向在 {hits.Max():F2} 米内都被挡住。检查是否困在模型里，移动取景点并核对覆盖范围。");
                else if (clipped) report.clipped.Add(probe);
            }
        }

        // Two-sided ray/triangle test. Keep the local direction unnormalized so t stays in metres.
        static float Nearest(List<Vector3> v, List<int> indices, Vector3 origin, Vector3 direction, float nearest,
            float near, ref bool clipped)
        {
            for (int i = 0; i < indices.Count; i += 3)
            {
                var a = v[indices[i]];
                var ab = v[indices[i + 1]] - a;
                var ac = v[indices[i + 2]] - a;
                var p = Vector3.Cross(direction, ac);
                float det = Vector3.Dot(ab, p);
                if (Mathf.Abs(det) < 1e-10f) continue;
                var offset = origin - a;
                float u = Vector3.Dot(offset, p) / det;
                if (u < -1e-5f || u > 1.00001f) continue;
                var q = Vector3.Cross(offset, ab);
                float w = Vector3.Dot(direction, q) / det;
                if (w < -1e-5f || u + w > 1.00001f) continue;
                float t = Vector3.Dot(ac, q) / det;
                if (t < 0 || t >= nearest) continue;
                if (t < near) clipped = true;
                else nearest = t;
            }
            return nearest;
        }
    }
}
