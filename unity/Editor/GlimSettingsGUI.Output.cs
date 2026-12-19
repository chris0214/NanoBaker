// Copyright 2026 克里斯提亚娜
using System;
using UnityEditor;
using UnityEngine;

namespace Glim
{
    internal sealed partial class GlimSettingsGUI
    {
        static void SampleField(SerializedObject so, string name, string label, string hint)
        {
            var p = so.FindProperty(name);
            var rect = EditorGUILayout.GetControlRect();
            var title = EditorGUI.BeginProperty(rect, new GUIContent(label, hint + " 支持 0 到 65536 次。"), p);
            EditorGUI.BeginChangeCheck();
            int value = EditorGUI.DelayedIntField(rect, title, (int)Math.Min(65536L, p.longValue));
            if (EditorGUI.EndChangeCheck()) p.intValue = Mathf.Clamp(value, 0, 65536);
            EditorGUI.EndProperty();
        }

        static void DrawAO(SerializedObject so)
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("环境遮蔽  ·  AO", EditorStyles.boldLabel);
            Choice(so, "occlusionMode", "AO 模式", "独立 AO 会额外采样附近的遮挡物，即使光线反弹次数为零也能工作。",
                "沿用旧版 · 仅间接光", "独立 AO · 合入光照", "独立 AO · 仅导出贴图");
            var mode = (OcclusionMode)so.FindProperty("occlusionMode").enumValueIndex;
            if (mode == OcclusionMode.Legacy)
            {
                Field(so, "ambientOcclusion", "间接光遮蔽强度", "只加深反弹光。设为 0 即关闭，不导出贴图。");
                using (new EditorGUI.DisabledScope(so.FindProperty("ambientOcclusion").floatValue <= 0))
                    Field(so, "ambientOcclusionRange", "遮蔽范围（米）", "周围多远的物体能产生遮蔽。");
                return;
            }
            Field(so, "aoStrength", "AO 强度", "0 为全白，1 为完整遮蔽。会作用于导出的贴图。");
            Field(so, "aoRadius", "遮蔽半径（米）", "适当缩小可将阴影集中在墙角和物体底部。");
            Field(so, "aoFalloff", "距离衰减", "越大越集中在接触处，越小越容易出现宽阴影。");
            Field(so, "aoSamples", "AO 烘焙采样数", "单独控制成品的平滑度。预览每次采样追加一条遮蔽射线。");
            bool merge = mode == OcclusionMode.Independent;
            if (merge) Field(so, "exportAO", "同时导出 AO 贴图", "每张保留的光照贴图另存一张线性黑白图。");
            string help = merge ? "预览和成品都会加深接触处。材质无需再乘一次 AO。" :
                "烘焙时另存 AO。预览和光照贴图保持原亮度。";
            if (!merge || so.FindProperty("exportAO").boolValue)
                help += "\nLightmap-序号_AO.tga 与光照贴图共用图集坐标，白色表示无遮挡。";
            EditorGUILayout.HelpBox(help, MessageType.None);
        }

        static void DrawOutput(SerializedObject so)
        {
            Choice(so, "bakeQuality", "烘焙质量", "预设只提高本次输出的下限，保留手填数值和共享贴图组。",
                "自定义 · 沿用场景", "高清烘焙", "精细定稿");
            Choice(so, "lightmapMode", "光照贴图模式", "方向信息可用于法线贴图。单色球谐需要材质支持。",
                "无方向", "主光方向", "单色球谐（MonoSH）");
            Choice(so, "mixedMode", "混合灯光模式", "仅作用于混合模式的灯。阴影遮罩会额外记录静态遮挡。",
                "仅烘焙间接光", "阴影遮罩");
            Field(so, "refineShadows", "精细软阴影", "烘焙时从光源两侧成对采样。用于有阴影半径的点光、聚光和有角度的平行光，会增加耗时。");
            SampleField(so, "directLightSamples", "直射光采样数", "用于点光源、聚光灯和平行光的直接照明。");
            SampleField(so, "directEmissionSamples", "面光与发光采样数", "用于矩形灯、发光材质和天空等直接照明。");
            SampleField(so, "indirectSamples", "间接光采样数", "用于光线反弹。采样越高，反射光产生的噪点越少。");
            Field(so, "coverageMinThreshold", "最小覆盖比例", "过滤覆盖面积过小的三角形。调低会增加耗时和内存开销。");
            Field(so, "coverageMaxSamples", "每像素覆盖采样上限", "限制单个贴图像素保留的表面采样数。");
            Field(so, "antiAliasing", "抗锯齿", "在三角形内部改变采样位置，改善边缘。");
            Field(so, "leakDetection", "漏光检测", "修正容易穿过墙面的采样点。");
            Field(so, "playBakeCompletionSound", "完成时播放提示音", "烘焙结束时播放提示音。");
            using (new EditorGUI.DisabledScope(so.FindProperty("lightmapMode").intValue != (int)LightmapMode.NonDirectional))
                Field(so, "protectDetail", "降噪后保护细节", "无方向贴图开降噪且间接光采样达到 4096 时，保留阴影边缘细节。");
        }

        static bool DrawReflections(SerializedObject so, GlimLightmapper b)
        {
            EditorGUI.BeginChangeCheck();
            Field(so, "bakeReflectionProbes", "烘焙反射探针", "在预览中更新已布置的探针。完成烘焙后生成探针倒影。");
            Field(so, "reflectionProbesSpecular", "显示灯光高光", "让灯在反射中显出光源形状。");
            bool changed = EditorGUI.EndChangeCheck();
            Field(so, "reflectionProbesSuperSampling", "反射超采样", "以两倍分辨率烘焙反射，再缩小以改善边缘。");
            using (new EditorGUI.DisabledScope(!so.FindProperty("reflectionProbesSuperSampling").boolValue))
                Field(so, "reflectionProbesFourfold", "小探针提升至 4 倍", "基础分辨率不超过 256 时用四倍边长，其余最多两倍。临时分辨率上限为 2048。");
            using (new EditorGUI.DisabledScope(Bake.IsPreviewing))
                if (GUILayout.Button("单独烘焙反射"))
                    EditorApplication.delayCall += () =>
                    {
                        if (b && !Bake.IsBaking && !Bake.IsPreviewing && !GlimLightmapperEditor.Waiting &&
                            b.gameObject.scene == UnityEngine.SceneManagement.SceneManager.GetActiveScene())
                            GlimLightmapperEditor.BakeAllReflectionProbesSnapshots(b.gameObject.scene,
                                new BakePlan(b, b.bakeQuality).probeScale, b.reflectionProbesSpecular);
                    };
            return changed;
        }

        static void DrawSummary(GlimLightmapper b)
        {
            var plan = new BakePlan(b, b.bakeQuality);
            bool denoise = plan.forceDenoise || !b.group || b.group.denoise;
            string filter = !denoise ? "关闭" : plan.protectDetail && plan.indirect >= 4096 ? "OIDN + 细节保护" : "OIDN";
            string probe = !b.bakeReflectionProbes ? "关闭" : plan.probeScale == 4 ? "小探针 4×，其余 2×" : $"{plan.probeScale}×";
            string output = b.group && b.group.discard ? "本组不保存贴图" : $"本组降噪 {filter}";
            string preset = plan.forceDenoise ? "预设会提高采样下限，保留手填值。切回自定义可完全手动控制。\n" : "";
            EditorGUILayout.HelpBox(preset +
                $"本次烘焙   直射 {Math.Min(65536u, plan.direct)}   面光与发光 {Math.Min(65536u, b.directEmissionSamples)}   间接 {Math.Min(65536u, plan.indirect)}\n" +
                $"{output}   ·   反射探针 {probe}", MessageType.None);
        }

        static void DrawGroupReference(SerializedObject so, GlimLightmapper b)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                Field(so, "group", "光照贴图组", "同一组的物体共用贴图设置。");
                if (GUILayout.Button("新建", GUILayout.Width(48)))
                {
                    var group = GlimLightmapGroupSelectorEditor.CreateGroupInSceneFolder(b.gameObject);
                    if (group) so.FindProperty("group").objectReferenceValue = group;
                }
            }
            if (!so.FindProperty("group").objectReferenceValue)
                EditorGUILayout.HelpBox("未指定贴图组，烘焙时使用默认设置。新建一组即可编辑。", MessageType.Info);
        }

        void DrawGroup(GlimLightmapGroup next)
        {
            if (next != group || groupObject == null || !groupObject.targetObject)
            {
                groupObject?.Dispose();
                group = next;
                groupObject = new SerializedObject(group);
            }
            Group(groupObject);
        }

        internal static void Group(SerializedObject so)
        {
            so.Update();
            Field(so, "resolution", "贴图分辨率", "每张方形贴图的边长，单位为像素。");
            Choice(so, "packingType", "贴图排布", "分块排布依赖静态合批，不支持的物体会改用缩放偏移。",
                "使用原始 UV", "缩放偏移", "分块排布");
            using (new EditorGUI.DisabledScope(so.FindProperty("packingType").intValue == (int)UVPackingType.None))
            {
                Field(so, "holeFilling", "填补空隙", "利用贴图中的剩余空隙进行排布。");
                Field(so, "scaleExponent", "尺寸权重", "物体在场景中的实际大小对贴图分配的影响。");
                Field(so, "packingIterations", "排布尝试次数", "尝试更多排布方案，可能增加耗时。");
                Field(so, "bruteForce", "穷举排布位置", "从头搜索每一块可用空间。复杂场景可能显著增加排布时间。");
            }
            Field(so, "denoise", "贴图降噪（OIDN）", "合成正式贴图时减少颗粒。");
            Field(so, "fixSeams", "修复接缝", "减轻贴图分块交界的明暗断层。");
            Field(so, "dilate", "扩展边缘", "把有效像素的颜色向外延伸，减少边缘渗色。");
            Field(so, "discard", "烘焙后丢弃本组贴图", "物体仍参与光照计算。勾选后不保存本组光照贴图，房间通常应保持关闭。");
            so.ApplyModifiedProperties();
        }
    }

    [CustomEditor(typeof(GlimLightmapGroup))]
    internal sealed class GlimLightmapGroupEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            using (new EditorGUI.DisabledScope(Bake.IsBaking || GlimLightmapperEditor.Waiting))
                GlimSettingsGUI.Group(serializedObject);
        }
    }
}
