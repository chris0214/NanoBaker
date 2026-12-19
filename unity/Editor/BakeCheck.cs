// Copyright 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Glim
{
    internal sealed class BakeCheck
    {
        internal readonly List<(Object target, string reason)> warnings = new();
        internal readonly List<ReflectionProbe> clipped = new();
        internal readonly BakeMemory memory = new();
        internal int probes, materials;
        internal string summary;
        internal void Warn(Object target, string reason) => warnings.Add((target, reason));

        internal static BakeCheck Inspect(Scene scene, GlimLightmapper baker = null, BakeQuality quality = BakeQuality.Scene)
        {
            var check = new BakeCheck();
            var roots = scene.GetRootGameObjects().Where(r => r.activeInHierarchy).ToArray();
            if (!baker || baker.bakeReflectionProbes) ProbePlacement.Inspect(roots, check);
            check.summary = $"已检查 {check.probes} 个反射探针";
            if (!baker) return check;

            var group = baker.group ? baker.group : ScriptableObject.CreateInstance<GlimLightmapGroup>();
            try
            {
                var lower = new HashSet<MeshRenderer>();
                BakeContext.FindLowerLods(roots, lower);
                var groups = BakeContext.CollectGroups(roots, group, lower, false, out _, log: false);
                var seen = new Dictionary<Material, string>();
                foreach (var pair in groups)
                {
                    check.memory.AddMap(pair.Key);
                    foreach (var renderer in pair.Value) check.CheckSlots(renderer, seen);
                }
                check.materials = seen.Count;
            }
            finally { if (!baker.group) Object.DestroyImmediate(group); }

            foreach (var t in roots.SelectMany(r => r.GetComponentsInChildren<Terrain>()))
                if (t.enabled && t.terrainData && GameObjectUtility.AreStaticEditorFlagsSet(t.gameObject, StaticEditorFlags.ContributeGI))
                    check.memory.AddMap(t.GetComponent<GlimLightmapGroupSelector>()?.group);

            if (check.memory.maps == 0) check.Warn(baker, "没有可烘焙的表面。检查模型的「贡献全局照明」、光照贴图接收方式和 UV。");
            check.summary = (baker.bakeReflectionProbes ? check.summary : "反射烘焙已关") + $" · {check.materials} 个材质";
            check.memory.Estimate(baker, quality, check, roots);
            return check;
        }

        void CheckSlots(MeshRenderer renderer, Dictionary<Material, string> seen)
        {
            var mesh = renderer.GetComponent<MeshFilter>().sharedMesh;
            var slots = renderer.sharedMaterials;
            if (slots.Length > mesh.subMeshCount)
                Warn(renderer, $"有 {slots.Length} 个材质槽、{mesh.subMeshCount} 个子网格。额外材质层不参与烘焙。");
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                memory.indices += mesh.GetIndexCount(i);
                var m = i < slots.Length ? slots[i] : null;
                if (!m) { Warn(renderer, $"第 {i + 1} 个材质槽缺失，烘焙会跳过该表面。请补齐材质。"); continue; }
                if (!seen.TryGetValue(m, out string reason))
                {
                    seen[m] = reason = Problem(m);
                    if (m.shader && m.shader.isSupported) memory.CountTextures(m);
                }
                if (reason != null) Warn(renderer, $"第 {i + 1} 槽「{m.name}」{reason}");
            }
        }

        static string Problem(Material m)
        {
            var s = m.shader;
            if (!s || s.name == "Hidden/InternalErrorShader" || !s.isSupported || ShaderUtil.ShaderHasError(s))
                return "着色器丢失、编译出错或当前平台不支持。请检查材质和控制台。";
            if (m.FindPass("META") < 0)
                return "缺少 META 烘焙通道，可能丢失反弹颜色或自发光。请核对着色器。";
            foreach (var key in new[] { "_Metallic", "_Smoothness", "_Glossiness", "_Cutoff" })
                if (m.HasFloat(key) && !float.IsFinite(m.GetFloat(key))) return $"的 {key} 数值无效。请重设该参数。";
            foreach (var key in new[] { "_Color", "_BaseColor", "_EmissionColor" })
            {
                if (!m.HasColor(key)) continue;
                var c = m.GetColor(key);
                for (int i = 0; i < 4; i++)
                    if (!float.IsFinite(c[i])) return $"的 {key} 数值无效。请重设该颜色。";
            }
            using var serialized = new SerializedObject(m);
            var textures = serialized.FindProperty("m_SavedProperties.m_TexEnvs");
            for (int i = 0; textures != null && i < textures.arraySize; i++)
            {
                var entry = textures.GetArrayElementAtIndex(i);
                var key = entry.FindPropertyRelative("first").stringValue;
                var value = entry.FindPropertyRelative("second.m_Texture");
                if (m.HasTexture(key) && !value.objectReferenceValue && value.objectReferenceInstanceIDValue != 0)
                    return $"的贴图 {key} 引用已丢失。请重新指定。";
            }
            return null;
        }
    }
}
