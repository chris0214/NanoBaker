// Copyright 2026 克里斯提亚娜. Editor-only builder for BIRP.
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glim
{
    // Each group is a snapshot. Only the generated mesh, linear data texture
    // and material are needed for rendering. No per-frame scene script.
    public sealed class OpticalMeshBuilder : EditorWindow
    {
        [SerializeField] MeshFilter solid, filmA, filmB;
        [SerializeField] bool transmit;
        public const string ShaderName = "Glim/Optical Mesh";
        const int Width = 256, MaxFaces = 16384;

        [MenuItem(GlimLightmapper.ToolMenu + "生成厚玻璃与彩膜", false, 2)]
        static void ShowTool() => GetWindow<OpticalMeshBuilder>("厚玻璃与彩膜");

        void OnGUI()
        {
            EditorGUILayout.HelpBox("指定一件封闭的玻璃模型，或加入两层薄片。请使用可读三角网格。生成独立副本后，先隐藏原件再观察。组内相对位置固定，改动形状或单独移动薄片后需重新生成。", MessageType.Info);
            MeshFilter Slot(string title, MeshFilter value) =>
                (MeshFilter)EditorGUILayout.ObjectField(title, value, typeof(MeshFilter), true);
            solid = Slot("实心玻璃", solid);
            filmA = Slot("薄片 A", filmA);
            filmB = Slot("薄片 B", filmB);
            transmit = EditorGUILayout.Toggle("烘焙透光着色", transmit);
            if (transmit) EditorGUILayout.HelpBox("静态玻璃按材质厚度估算直线透光。生成后请核对厚度，重烤后可看到地面染色。", MessageType.Info);
            else if (solid) EditorGUILayout.HelpBox("想让玻璃聚光，可把生成的副本拖进烘焙点光或平行光的 Glim Additional Light Settings → 焦散玻璃网格。请隐藏原件，避免重复投影。", MessageType.Info);
            using (new EditorGUI.DisabledScope(!solid && !filmA && !filmB))
            {
                if (!GUILayout.Button("生成独立副本")) return;
                try
                {
                    var renderer = Create(solid, filmA, filmB, "Assets/Glim Glass.asset", transmit);
                    Undo.RegisterCreatedObjectUndo(renderer.gameObject, "生成光学网格");
                    Selection.activeGameObject = renderer.gameObject;
                }
                catch (Exception e) { Debug.LogError("生成光学网格失败，" + e.Message); }
            }
        }

        struct Face
        {
            public Vector3 a, b, c, na, nb, nc;
            public int slot;
            public Vector3 Center => (a + b + c) / 3;
        }

        static void Append(MeshFilter filter, int slot, Vector3 anchor, List<Face> faces)
        {
            if (!filter) return;
            Mesh mesh = filter.sharedMesh;
            if (!mesh || !mesh.isReadable)
                throw new ArgumentException(filter.name + " 需要可读的网格。");
            for (int i = 0; i < mesh.subMeshCount; ++i)
                if (mesh.GetTopology(i) != MeshTopology.Triangles)
                    throw new ArgumentException(filter.name + " 只能使用三角面。");
            var matrix = filter.transform.localToWorldMatrix;
            if (Mathf.Abs(matrix.determinant) < 1e-12f)
                throw new ArgumentException(filter.name + " 缩放过小。");
            var normalMatrix = matrix.inverse.transpose;
            var idx = mesh.triangles;
            if (idx.Length == 0 || faces.Count + idx.Length / 3 > MaxFaces)
                throw new ArgumentException($"每组需要 1 到 {MaxFaces} 个三角面。");
            var v = mesh.vertices;
            var n = mesh.normals;
            // UV / hard normal seams can legally duplicate vertices. Count
            // geometric edges before the transform, not shared vertex indices.
            var edges = new HashSet<(Vector3, Vector3)>();
            void Edge(Vector3 p, Vector3 q)
            {
                if (slot != 0) return;
                if (!edges.Add((p, q))) throw new ArgumentException(filter.name + " 含重叠面或朝向不一致的边。");
            }
            Vector3 offset = filter.transform.position - anchor;
            Vector3 Point(int i) => matrix.MultiplyVector(v[i]) + offset;
            Vector3 Normal(int i, Vector3 flat) => n.Length == v.Length && n[i].sqrMagnitude > 1e-8f
                ? normalMatrix.MultiplyVector(n[i]).normalized : flat;
            for (int j = 0; j < idx.Length; j += 3)
            {
                int x = idx[j], y = idx[j+1], z = idx[j+2];
                if (matrix.determinant < 0) (y, z) = (z, y);
                var a = Point(x); var b = Point(y); var c = Point(z);
                Vector3 flat = Vector3.Cross(b - a, c - a);
                float area = flat.magnitude;
                if (!(area > 1e-12f) || float.IsInfinity(area))
                    throw new ArgumentException(filter.name + " 含退化或无效三角面。");
                flat /= area;
                Edge(v[x], v[y]); Edge(v[y], v[z]); Edge(v[z], v[x]);
                faces.Add(new Face { a=a, b=b, c=c, na=Normal(x,flat), nb=Normal(y,flat), nc=Normal(z,flat), slot=slot });
            }
            foreach (var edge in edges)
                if (!edges.Contains((edge.Item2, edge.Item1)))
                    throw new ArgumentException(filter.name + " 有开口，请封闭玻璃表面，或改放到薄片槽。");
        }

        // Pre-order, stackless BVH. Two texels per node, six per triangle.
        // A missed box jumps straight to the first texel beyond that subtree.
        static void Pack(List<Face> faces, int start, int count, List<Vector4> data, List<Vector2> uv)
        {
            Vector3 lo = faces[start].a, hi = lo;
            void Expand(Vector3 p) { lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p); }
            for (int i = start; i < start + count; ++i)
            {
                Face t = faces[i];
                Expand(t.a); Expand(t.b); Expand(t.c);
            }
            int node = data.Count;
            data.Add(default); data.Add(default);
            bool leaf = count <= 4;
            if (!leaf)
            {
                Vector3 size = hi - lo;
                int axis = size.x > size.y ? 0 : 1;
                if (size.z > size[axis]) axis = 2;
                faces.Sort(start, count, Comparer<Face>.Create((a,b) => a.Center[axis].CompareTo(b.Center[axis])));
                Pack(faces, start, count/2, data, uv);
                Pack(faces, start+count/2, count-count/2, data, uv);
            }
            else for (int i = start; i < start + count; i++)
            {
                Face t = faces[i];
                var id = new Vector2(data.Count, t.slot);
                uv.Add(id); uv.Add(id); uv.Add(id);
                data.Add(new Vector4(t.a.x, t.a.y, t.a.z, t.slot));
                data.Add(t.b - t.a); data.Add(t.c - t.a);
                data.Add(t.na); data.Add(t.nb); data.Add(t.nc);
            }
            data[node] = new Vector4(lo.x, lo.y, lo.z, data.Count);
            data[node+1] = new Vector4(hi.x, hi.y, hi.z, leaf ? count : 0);
        }

        public static MeshRenderer Create(MeshFilter solid, MeshFilter a, MeshFilter b, string path, bool transmit = false)
        {
            if (!solid && !a && !b) throw new ArgumentException("请指定至少一件模型。");
            if ((solid && (solid == a || solid == b)) || (a && a == b))
                throw new ArgumentException("请勿重复添加同一件模型。");
            var shader = Shader.Find(ShaderName);
            if (!shader || !shader.isSupported || ShaderUtil.ShaderHasError(shader))
                throw new InvalidOperationException("当前环境无法使用 " + ShaderName);
            var origin = (solid ? solid : a ? a : b).transform.position;
            var faces = new List<Face>();
            Append(solid, 0, origin, faces);
            Append(a, 1, origin, faces);
            Append(b, 2, origin, faces);
            var data = new List<Vector4>();
            var uv = new List<Vector2>();
            Pack(faces, 0, faces.Count, data, uv);
            int h = (data.Count + Width - 1) / Width;
            while (data.Count < Width*h) data.Add(default);
            var texture = new Texture2D(Width, h, TextureFormat.RGBAFloat, false, true) {
                name="Optical BVH", filterMode=FilterMode.Point, wrapMode=TextureWrapMode.Clamp };
            texture.SetPixelData(data.ToArray(), 0);
            texture.Apply(false, false);

            var positions = new Vector3[faces.Count*3];
            var normals = new Vector3[positions.Length];
            var indices = new int[positions.Length];
            for (int i = 0; i < faces.Count; i++)
            {
                Face t = faces[i]; int k = 3*i;
                positions[k] = t.a; positions[k+1] = t.b; positions[k+2] = t.c;
                normals[k] = t.na; normals[k+1] = t.nb; normals[k+2] = t.nc;
                indices[k] = k; indices[k+1] = k+1; indices[k+2] = k+2;
            }
            var mesh = new Mesh { name="Optical Mesh", vertices=positions, normals=normals, triangles=indices };
            mesh.SetUVs(0, uv);
            if (transmit && !Unwrapping.GenerateSecondaryUVSet(mesh))
            {
                DestroyImmediate(texture);
                DestroyImmediate(mesh);
                throw new InvalidOperationException("生成光照贴图 UV 失败。");
            }
            var mat = new Material(shader) { name="厚玻璃与彩膜" };
            mat.SetTexture("_Faces", texture);
            mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.EmissiveIsBlack;
            if (solid)
            {
                Vector3 size = Vector3.Scale(solid.sharedMesh.bounds.size, solid.transform.lossyScale);
                mat.SetFloat("_Thickness", Mathf.Min(Mathf.Abs(size.x), Mathf.Min(Mathf.Abs(size.y), Mathf.Abs(size.z))));
            }
            path = AssetDatabase.GenerateUniqueAssetPath(path);
            AssetDatabase.CreateAsset(mesh, path);
            AssetDatabase.AddObjectToAsset(texture, mesh);
            AssetDatabase.AddObjectToAsset(mat, mesh);
            EditorUtility.SetDirty(mesh);
            AssetDatabase.SaveAssetIfDirty(mesh);
            var obj = new GameObject("厚玻璃与彩膜");
            obj.transform.position = origin;
            obj.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = obj.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = mat;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.reflectionProbeUsage = ReflectionProbeUsage.Simple;
            if (transmit)
            {
                GameObjectUtility.SetStaticEditorFlags(obj, StaticEditorFlags.ContributeGI);
                renderer.receiveGI = ReceiveGI.Lightmaps;
                renderer.shadowCastingMode = ShadowCastingMode.TwoSided;
                var settings = obj.AddComponent<GlimRendererSettings>();
                settings.transmission = 1;
                settings.uvPacking = GlimUVPackingOverride.ScaleOffset;
            }
            return renderer;
        }
    }
}
