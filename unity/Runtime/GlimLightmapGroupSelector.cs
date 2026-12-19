#if UNITY_EDITOR
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Glim
{
    public class GlimLightmapGroupSelector : MonoBehaviour
    {
        public GlimLightmapGroup group;

        void Start() { }
    }

    [CustomEditor(typeof(GlimLightmapGroupSelector))]
    public class GlimLightmapGroupSelectorEditor : Editor
    {
        SerializedProperty groupProp;
        Editor groupEditor;
        bool expanded = true;

        void OnEnable()
        {
            groupProp = serializedObject.FindProperty("group");
        }

        void OnDisable()
        {
            if (groupEditor != null)
                DestroyImmediate(groupEditor);
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.PropertyField(groupProp, new GUIContent("光照贴图组"));
            if (GUILayout.Button("新建", GUILayout.Width(50)))
            {
                var created = CreateGroupInSceneFolder(((Component)target).gameObject);
                if (created != null)
                    groupProp.objectReferenceValue = created;
            }
            EditorGUILayout.EndHorizontal();

            serializedObject.ApplyModifiedProperties();

            var group = groupProp.objectReferenceValue;
            if (group == null)
            {
                EditorGUILayout.HelpBox("选择已有贴图组，或点「新建」。子物体会沿用这组贴图设置。", MessageType.Info);
                return;
            }

            expanded = EditorGUILayout.InspectorTitlebar(expanded, group);
            if (expanded)
            {
                CreateCachedEditor(group, null, ref groupEditor);

                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                groupEditor.OnInspectorGUI();
                EditorGUILayout.EndVertical();
            }
        }

        public static GlimLightmapGroup CreateGroupInSceneFolder(GameObject go)
        {
            var scene = go.scene;

            string folder = "Assets";
            string name = go.name;

            if (!string.IsNullOrEmpty(scene.path))
            {
                folder = Path.GetDirectoryName(scene.path).Replace('\\', '/');
            }
            else
            {
                Debug.LogWarning("场景尚未保存，新贴图组将放在 Assets 目录。");
            }

            string path = AssetDatabase.GenerateUniqueAssetPath($"{folder}/{name}_LightmapGroup.asset");

            var asset = CreateInstance<GlimLightmapGroup>();
            AssetDatabase.CreateAsset(asset, path);
            AssetDatabase.SaveAssets();

            EditorGUIUtility.PingObject(asset);
            return asset;
        }
    }
}
#endif
