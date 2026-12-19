using UnityEngine;

#if UNITY_EDITOR
using System.Linq;
using UnityEditor;
#endif

namespace Glim
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Light))]
    public class GlimAdditionalLightSettings : MonoBehaviour
    {
        public Texture2D areaCookie;
        [Tooltip("烘焙平行光穿过这个实心玻璃球，在球后表面形成聚光。使用示例球材质，关闭球的投影和贡献全局照明。")]
        public MeshRenderer glassSphere;
        public MeshRenderer glassMesh;
        [Tooltip("对入射和出射光分别检查遮挡，每盏灯额外占用约 9 MiB。关掉可对照直线阴影。")]
        public bool refractedShadows = true;
        [Min(.05f)] public float causticWidth = 3.2f;
        [Min(.05f)] public float causticDepth = 3.15f;

#if UNITY_EDITOR
        void OnDrawGizmosSelected()
        {
            var light = GetComponent<Light>();

            if (!light)
            {
                return;
            }

            if (light.type == LightType.Spot)
            {
                float range = light.range;
                float radius = range * Mathf.Tan(light.innerSpotAngle * 0.5f * Mathf.Deg2Rad);

                Gizmos.matrix = Matrix4x4.TRS(transform.position, transform.rotation, Vector3.one);
                Gizmos.color = new Color(1f, 0.9f, 0.3f, 1f);

                const int seg = 32;
                Vector3 prev = new Vector3(radius, 0f, range);
                for (int i = 1; i <= seg; i++)
                {
                    float a = i / (float)seg * Mathf.PI * 2f;
                    Vector3 next = new Vector3(Mathf.Cos(a) * radius, Mathf.Sin(a) * radius, range);
                    Gizmos.DrawLine(prev, next);
                    prev = next;
                }

                Gizmos.DrawLine(Vector3.zero, new Vector3(radius, 0f, range));
                Gizmos.DrawLine(Vector3.zero, new Vector3(-radius, 0f, range));
                Gizmos.DrawLine(Vector3.zero, new Vector3(0f, radius, range));
                Gizmos.DrawLine(Vector3.zero, new Vector3(0f, -radius, range));
            }

#if UNITY_6000_6_OR_NEWER
            float shapeRadius = light.shapeRadius;
#else
            float shapeRadius = light.shadowRadius;
#endif
            if ((light.type == LightType.Spot || light.type == LightType.Point) && shapeRadius > 0.0f)
            {
                Gizmos.color = Color.gray;
                Gizmos.DrawWireSphere(transform.position, shapeRadius);
            }

        }
#endif
    }

#if UNITY_EDITOR

    [CanEditMultipleObjects]
    [CustomEditor(typeof(GlimAdditionalLightSettings))]
    public class GlimAdditionalLightSettingsEditor : Editor
    {
        SerializedObject _light;

        SerializedProperty _type;
        SerializedProperty _outerAngle;
        SerializedProperty _innerAngle;

        SerializedProperty _areaCookie;

        void OnEnable()
        {
            var lights = targets
                .Select(t => ((Component)t).GetComponent<Light>())
                .Where(l => l != null)
                .ToArray();

            if (lights.Length == 0) return;

            _light = new SerializedObject(lights);

            _type = _light.FindProperty("m_Type");
            _outerAngle = _light.FindProperty("m_SpotAngle");
            _innerAngle = _light.FindProperty("m_InnerSpotAngle");

            _areaCookie = serializedObject.FindProperty(nameof(GlimAdditionalLightSettings.areaCookie));
        }

        void OnDisable() => _light?.Dispose();

        public override void OnInspectorGUI()
        {
            if (_light == null)
            {
                return;
            }

            serializedObject.Update();
            _light.Update();

            if (_type.hasMultipleDifferentValues)
                EditorGUILayout.HelpBox("请同时选择相同类型的灯光。", MessageType.Info);
            else
            {
                if (_type.intValue == (int)LightType.Spot)
                {
                    DrawSpotAngles();
                }

                if (_type.intValue == (int)LightType.Directional)
                {
                    var sphere = serializedObject.FindProperty(nameof(GlimAdditionalLightSettings.glassSphere));
                    EditorGUILayout.PropertyField(sphere, new GUIContent("焦散玻璃球（实验）"));
                    if (sphere.objectReferenceValue)
                        EditorGUILayout.HelpBox("使用已烘焙的平行光，留空灯光遮罩。先从包管理器导入「光学试灯材质」。球使用 Glim Lab/Solid Sphere 并保持均匀缩放，关闭投影和贡献全局照明。聚光落在球后方。", MessageType.Info);
                }

                if (_type.intValue == (int)LightType.Directional || _type.intValue == (int)LightType.Point)
                {
                    var mesh = serializedObject.FindProperty(nameof(GlimAdditionalLightSettings.glassMesh));
                    EditorGUILayout.PropertyField(mesh, new GUIContent("焦散玻璃网格（实验）"));
                    if (mesh.objectReferenceValue || mesh.hasMultipleDifferentValues)
                    {
                        EditorGUILayout.PropertyField(serializedObject.FindProperty("refractedShadows"), new GUIContent("沿折射光路检查遮挡"));
                        EditorGUILayout.PropertyField(serializedObject.FindProperty("causticWidth"), new GUIContent("聚光范围宽度（米）"));
                        EditorGUILayout.PropertyField(serializedObject.FindProperty("causticDepth"), new GUIContent("玻璃后方距离（米）"));
                        EditorGUILayout.HelpBox("选择 Glim/Optical Mesh 生成物。关闭玻璃投影和贡献全局照明，使用烘焙灯，留空遮罩和焦散球。范围越小，光纹越清晰。移动灯或玻璃后会重算。", MessageType.Info);
                    }
                }

                if (_type.intValue == (int)LightType.Rectangle || _type.intValue == (int)LightType.Disc)
                {
                    EditorGUILayout.PropertyField(_areaCookie, new GUIContent("面光源遮罩", "给矩形或圆盘灯添加图案。"));
                }
            }



            if (_light.ApplyModifiedProperties() | serializedObject.ApplyModifiedProperties())
                SceneView.RepaintAll();
        }

        void DrawSpotAngles()
        {
            Rect row = EditorGUI.PrefixLabel(EditorGUILayout.GetControlRect(), new GUIContent("内角 / 外角（度）"));

            int indent = EditorGUI.indentLevel;
            EditorGUI.indentLevel = 0;

            const float w = 40f, gap = 4f;
            var innerRect = new Rect(row.x, row.y, w, row.height);
            var outerRect = new Rect(row.xMax - w, row.y, w, row.height);
            var sliderRect = new Rect(innerRect.xMax + gap, row.y, outerRect.x - innerRect.xMax - gap * 2f, row.height);

            float inner = _innerAngle.floatValue;
            float outer = _outerAngle.floatValue;

            EditorGUI.BeginChangeCheck();
            inner = EditorGUI.FloatField(innerRect, inner);
            EditorGUI.MinMaxSlider(sliderRect, ref inner, ref outer, 1f, 179f);
            outer = EditorGUI.FloatField(outerRect, outer);
            if (EditorGUI.EndChangeCheck())
            {
                outer = Mathf.Clamp(outer, 1f, 179f);
                inner = Mathf.Clamp(inner, 1f, outer);
                _innerAngle.floatValue = inner;
                _outerAngle.floatValue = outer;
            }

            EditorGUI.indentLevel = indent;
        }

    }

#endif
}
