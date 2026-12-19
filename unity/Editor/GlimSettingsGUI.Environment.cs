// Copyright 2026 克里斯提亚娜
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Glim
{
    internal sealed partial class GlimSettingsGUI
    {
        // Unity 2022.3 exposes the values publicly but keeps the scene object for Undo internal.
        static readonly MethodInfo GetEnvironment = typeof(RenderSettings).GetMethod("GetRenderSettings",
            BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Public);
        static readonly string[] AmbientLabels = { "天空盒", "渐变", "单色" };
        static readonly int[] AmbientValues = { (int)AmbientMode.Skybox, (int)AmbientMode.Trilight, (int)AmbientMode.Flat };
        static readonly string[] ReflectionLabels = { "天空盒", "自定义" };
        static readonly int[] ReflectionValues = { (int)DefaultReflectionMode.Skybox, (int)DefaultReflectionMode.Custom };
        static readonly int[] SideLengths = { 16, 32, 64, 128, 256, 512, 1024, 2048 };
        static readonly string[] SideLabels = System.Array.ConvertAll(SideLengths, n => n.ToString());
        SerializedObject environment;

        int EnvironmentChoice(string name, string label, string[] labels, int[] values)
        {
            var property = environment.FindProperty(name);
            EditorGUI.BeginChangeCheck();
            int next = EditorGUILayout.IntPopup(label, property.intValue, labels, values);
            if (EditorGUI.EndChangeCheck()) property.intValue = next;
            return property.intValue;
        }

        bool DrawEnvironment(Scene scene)
        {
            var obj = scene == SceneManager.GetActiveScene() ?
                GetEnvironment?.Invoke(null, null) as UnityEngine.Object : null;
            if (!obj)
            {
                EditorGUILayout.HelpBox("请切到烘焙组件所在的活动场景，在 Unity 光照窗口调整环境。", MessageType.Info);
                return false;
            }
            if (environment == null || environment.targetObject != obj)
            {
                environment?.Dispose();
                environment = new SerializedObject(obj);
            }
            environment.Update();
            EditorGUILayout.HelpBox("直接修改当前场景的 Unity 环境，停止预览后保留。", MessageType.None);
            Field(environment, "m_SkyboxMaterial", "天空盒材质", "同时影响天空照明和环境倒影。");
            Field(environment, "m_Sun", "太阳光", "供程序化天空盒确定太阳方向。请选择平行光。");
            var mode = (AmbientMode)EnvironmentChoice("m_AmbientMode", "环境光来源", AmbientLabels, AmbientValues);
            if (mode == AmbientMode.Skybox)
                Field(environment, "m_AmbientIntensity", "天空照明强度", "只影响天空提供的环境光。");
            else
            {
                Field(environment, "m_AmbientSkyColor", mode == AmbientMode.Flat ? "环境颜色" : "天空颜色", "从上方照来的环境光。");
                if (mode == AmbientMode.Trilight)
                {
                    Field(environment, "m_AmbientEquatorColor", "地平线颜色", "从四周照来的环境光。");
                    Field(environment, "m_AmbientGroundColor", "地面颜色", "从下方照来的环境光。");
                }
            }
            int source = EnvironmentChoice("m_DefaultReflectionMode", "默认环境反射", ReflectionLabels, ReflectionValues);
            if (source == (int)DefaultReflectionMode.Custom)
                Field(environment, "m_CustomReflection", "自定义反射贴图", "Unity 的环境倒影使用这张立方体贴图。");
            EnvironmentChoice("m_DefaultReflectionResolution", "天空采集分辨率", SideLabels, SideLengths);
            Field(environment, "m_ReflectionIntensity", "环境反射强度", "用于 Unity 的环境反射。");
            Field(environment, "m_ReflectionBounces", "探针反射次数", "用于 Unity 的反射探针烘焙。");
            return ApplyEnvironment(environment, scene);
        }

        internal static bool ApplyEnvironment(SerializedObject settings, Scene scene)
        {
            if (!settings.ApplyModifiedProperties()) return false;
            // First bake may reopen this scene to create lighting data. Include environment edits in the save prompt.
            if (!scene.isDirty) EditorSceneManager.MarkSceneDirty(scene);
            return true;
        }
    }
}
