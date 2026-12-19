// Copyright 2026 克里斯提亚娜
using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Glim
{
    // Reuse the component inspectors. Merely selecting a target never adds components.
    internal sealed class LocalSettings : IDisposable
    {
        GameObject target;
        Editor mesh, lamp, selector, native;
        bool showNative;

        internal void Draw(Scene scene)
        {
            var next = (GameObject)EditorGUILayout.ObjectField("场景物体", target, typeof(GameObject), true);
            if (target != next)
            {
                Dispose();
                target = next;
            }
            if (!target || target.scene != scene)
            {
                EditorGUILayout.HelpBox("把当前场景里的模型、灯光、反射探针或分组根物体拖到这里。", MessageType.None);
                return;
            }
            var light = target.GetComponent<Light>();
            var renderer = target.GetComponent<MeshRenderer>();
            var probe = target.GetComponent<ReflectionProbe>();
            Component component = light ? (Component)light : probe ? (Component)probe : renderer;
            if (component)
            {
                string label = light ? "Unity 灯光" : probe ? "Unity 反射探针" : "Unity 网格渲染器";
                showNative = EditorGUILayout.Foldout(showNative, label, true);
                if (showNative)
                {
                    if (component == renderer) DrawFlags();
                    DrawInspector(component, ref native);
                }
            }
            if (light) Settings<GlimAdditionalLightSettings>("灯光扩展 · 角度与焦散", ref lamp);
            if (renderer) Settings<GlimRendererSettings>("物体光照与透光", ref mesh);
            if (!light && !probe) Settings<GlimLightmapGroupSelector>("子物体贴图分组", ref selector);
        }

        void DrawFlags()
        {
            using var go = new SerializedObject(target);
            var prop = go.FindProperty("m_StaticEditorFlags");
            var flags = (StaticEditorFlags)prop.intValue;
            void Flag(StaticEditorFlags bit, string label)
            {
                bool on = (flags & bit) != 0;
                if (EditorGUILayout.Toggle(label, on) != on) flags ^= bit;
            }
            Flag(StaticEditorFlags.ContributeGI, "贡献全局照明");
            Flag(StaticEditorFlags.ReflectionProbeStatic, "反射探针静态");
            Flag(StaticEditorFlags.BatchingStatic, "静态合批");
            if (prop.intValue == (int)flags) return;
            prop.intValue = (int)flags;
            if (go.ApplyModifiedProperties()) SceneView.RepaintAll();
        }

        void Settings<T>(string label, ref Editor editor) where T : Component
        {
            var component = target.GetComponent<T>();
            if (!component)
            {
                if (GUILayout.Button("添加" + label)) Undo.AddComponent<T>(target);
                return;
            }
            EditorGUILayout.LabelField(label, EditorStyles.boldLabel);
            DrawInspector(component, ref editor);
        }

        static void DrawInspector(Component component, ref Editor editor)
        {
            Editor.CreateCachedEditor(component, null, ref editor);
            if (!editor) return;
            if (!(component is GlimRendererSettings))
            {
                var so = editor.serializedObject;
                so.UpdateIfRequiredOrScript();
                var enabled = so.FindProperty("m_Enabled");
                if (enabled != null) EditorGUILayout.PropertyField(enabled, new GUIContent("启用组件"));
                if (so.ApplyModifiedProperties()) SceneView.RepaintAll();
            }
            editor.OnInspectorGUI();
        }

        public void Dispose()
        {
            if (lamp) Object.DestroyImmediate(lamp);
            if (mesh) Object.DestroyImmediate(mesh);
            if (selector) Object.DestroyImmediate(selector);
            if (native) Object.DestroyImmediate(native);
            mesh = lamp = selector = native = null;
        }
    }

    [CustomEditor(typeof(GlimRendererSettings)), CanEditMultipleObjects]
    internal sealed class GlimRendererSettingsEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            var so = serializedObject;
            so.Update();
            using (new EditorGUI.DisabledScope(Bake.IsBaking || GlimLightmapperEditor.Waiting))
            {
                GlimSettingsGUI.Choice(so, "doubleSidedGI", "背面参与反弹", "控制背面是否接收并反射光线。",
                    "跟随材质", "开启", "关闭");
                GlimSettingsGUI.Field(so, "emissionMultiplier", "物体自发光倍率", "乘以全局自发光强度，仅对参与烘焙的发光材质生效。");
                GlimSettingsGUI.Field(so, "transmission", "彩色透光强度", "仅作用于半透明混合材质。数值越高，透过的光越接近材质底色。");
                GlimSettingsGUI.Field(so, "shadowTerminatorFix", "修正明暗交界", "改善低面数光滑模型的锯齿阴影。");
                GlimSettingsGUI.Choice(so, "uvPacking", "物体贴图排布", "贴图组使用原始 UV 时忽略此项。分块排布需要静态合批。",
                    "跟随贴图组", "缩放偏移", "分块排布");
            }
            if (so.ApplyModifiedProperties()) SceneView.RepaintAll();
        }
    }
}
