// Copyright 2026 克里斯提亚娜
using System;
using UnityEditor;
using UnityEngine;

namespace Glim
{
    internal static class ScreenControls
    {
        static readonly string[] Modes = { "自动 · DLSS → OIDN", "DLSS RR", "OIDN", "累积", "单次", "原场景对照" };
        static readonly int[] Ids = { RayStudio.AutoMode, 2, RayStudio.OidnMode, 1, 0, 3 };
        static readonly string[] Standard = { "自动 · 累积 → OIDN", "OIDN", "累积", "单次", "原场景对照" };
        static readonly int[] StandardIds = { RayStudio.AutoMode, RayStudio.OidnMode, 1, 0, 3 };
        static readonly string[] Reflection = { "混合 · 粗糙金属用探针", "逐像素反射", "烘焙对齐 · 探针" };
        static readonly string[] Motion = { "50%", "67%", "75%" };
        static readonly string[] Surround = { "64", "96", "128", "160" };
        static readonly int[] Sides = { 64, 96, 128, 160 };

        internal static void Basic(GlimLightmapper baker)
        {
            EditorGUI.BeginChangeCheck();
            ScenePreview.CreativeEditing = EditorGUILayout.Toggle(new GUIContent("创作预览",
                "新建或复制的普通网格可临时参加光照和反射。关闭后按正式烘焙标记收集。"), ScenePreview.CreativeEditing);
            ScenePreview.UseOriginalMaterials = EditorGUILayout.Toggle(new GUIContent("原材质预览",
                "Standard 和基础 NaPBR 可逐像素试光。复杂 NaPBR 使用已烘焙的贴图排布。"), ScenePreview.UseOriginalMaterials);
            ScenePreview.Samples = (uint)Mathf.Clamp(EditorGUILayout.DelayedIntField(new GUIContent("预览采样数",
                "1 到 65536 次。输入后按回车生效。预览反射探针最多累积 256 次。"), (int)ScenePreview.Samples), 1, 65536);
            bool atlas = ScenePreview.ShowingOriginalMaterials && !RayStudio.Active;
            using (new EditorGUI.DisabledScope(atlas))
            {
                int current = Math.Max(0, Array.IndexOf(ScenePreview.Scales, ScenePreview.Scale));
                int selected = EditorGUILayout.Popup("预览分辨率", current, ScenePreview.ScaleNames);
                if (current != selected) ScenePreview.Scale = ScenePreview.Scales[selected];
            }
            if (atlas) EditorGUILayout.HelpBox("当前按光照贴图分辨率预览。可在「贴图与降噪」中调整。", MessageType.None);
            ScenePreview.MatchBake = EditorGUILayout.Toggle("反弹跟随烘焙", ScenePreview.MatchBake);
            using (new EditorGUI.DisabledScope(ScenePreview.MatchBake))
            {
                int value = EditorGUILayout.IntSlider("预览反弹次数", (int)ScenePreview.EffectiveBounces(baker), 0, 127);
                if (!ScenePreview.MatchBake) ScenePreview.Bounces = (uint)value;
            }
            if (ScenePreview.UseOriginalMaterials)
            {
                using (new EditorGUI.DisabledScope(Bake.IsPreviewing && !RayStudio.Active))
                {
                    int mode = EditorGUILayout.IntPopup("逐像素降噪", RayStudio.Selected,
                        RayStudio.CanRR ? Modes : Standard, RayStudio.CanRR ? Ids : StandardIds);
                    if (mode != RayStudio.Selected) RayStudio.SetMode(mode);
                    int current = !MetalScreen.Enabled ? 2 : MetalScreen.MatchRough ? 0 : 1;
                    int reflection = EditorGUILayout.Popup("金属反射", current, Reflection);
                    if (current != reflection)
                    {
                        MetalScreen.Enabled = reflection != 2;
                        MetalScreen.MatchRough = reflection == 0;
                    }
                }
            }
            if (EditorGUI.EndChangeCheck()) SceneView.RepaintAll();
        }

        internal static void Advanced()
        {
            EditorGUI.BeginChangeCheck();
            bool follow = ScenePreview.IdleMs < 0;
            if (EditorGUILayout.Toggle("等待时间跟随 Unity", follow) != follow)
                ScenePreview.IdleMs = follow ? (int)ScenePreview.ThrottleMs : -1;
            using (new EditorGUI.DisabledScope(ScenePreview.IdleMs < 0))
            {
                int delay = EditorGUILayout.DelayedIntField(new GUIContent("帧间等待（毫秒）",
                    "设为 0 时不主动等待。调大可给其他程序留出显卡时间。"), (int)ScenePreview.ThrottleMs);
                if (ScenePreview.IdleMs >= 0) ScenePreview.IdleMs = Mathf.Clamp(delay, 0, 1000);
            }
            ScenePreview.MotionClean = EditorGUILayout.Slider(new GUIContent("普通光追拖动降噪",
                "仅影响关闭原材质或回退到普通光追时的过渡画面。"), ScenePreview.MotionClean, 0, 1);
            ScenePreview.DenoiseOriginalMaterials = EditorGUILayout.Toggle(new GUIContent("贴图预览降噪",
                "仅限贴图预览。累积到 96 次时恢复原始结果。"), ScenePreview.DenoiseOriginalMaterials);
            using (new EditorGUI.DisabledScope(!ScenePreview.UseOriginalMaterials || (Bake.IsPreviewing && !RayStudio.Active)))
            {
                EditorGUILayout.LabelField("逐像素预览", EditorStyles.boldLabel);
                using (new EditorGUI.DisabledScope(RayStudio.Selected != RayStudio.AutoMode))
                    RayStudio.AutoSwitch = (uint)Mathf.Clamp(EditorGUILayout.DelayedIntField(new GUIContent("转用 OIDN 的采样数",
                        "自动模式在画面稳定后切换到 OIDN，最晚在最后一次采样切换。"), (int)RayStudio.AutoSwitch), 2, 65536);
                RayStudio.FilterEvery = (uint)EditorGUILayout.IntSlider(new GUIContent("OIDN 更新间隔",
                    "后台降噪两次更新的最小采样间隔。最后一帧始终处理。"), (int)RayStudio.FilterEvery, 1, 32);
                if (RayStudio.CanRR)
                    RayStudio.Refine = EditorGUILayout.Toggle(new GUIContent("DLSS 细节修正",
                        "累积后用稳定的采样结果修正地面等区域。"), RayStudio.Refine);
                MetalScreen.Pace = EditorGUILayout.Toggle(new GUIContent("拖动优先显示首帧",
                    "拖灯、拖物体时先显示第一张新画面，再继续累积。"), MetalScreen.Pace);
                RayStudio.UseSurround = EditorGUILayout.Toggle(new GUIContent("视野外补光",
                    "在透视视图周围额外采样，供快速转向、逐像素反射和移动提速使用。"), RayStudio.UseSurround);
                if (!RayStudio.UseSurround)
                    EditorGUILayout.HelpBox("关闭后逐像素反射和转向提速暂停，金属使用环境反射。", MessageType.Info);
                using (new EditorGUI.DisabledScope(!RayStudio.UseSurround))
                {
                    RayStudio.SurroundSize = EditorGUILayout.IntPopup("视野外单面上限", RayStudio.SurroundSize, Surround, Sides);
                    bool adapt = EditorGUILayout.Toggle("快速转向自动提速", CourtMotion.Enabled);
                    if (adapt != CourtMotion.Enabled) CourtMotion.Enabled = adapt;
                    using (new EditorGUI.DisabledScope(!adapt))
                    {
                        CourtMotion.DragScale = EditorGUILayout.Popup("转向时分辨率", CourtMotion.DragScale - 1, Motion) + 1;
                        CourtMotion.HoldMs = EditorGUILayout.IntSlider("恢复延迟（毫秒）", CourtMotion.HoldMs, 0, 1000);
                        CourtMotion.MotionThreshold = Mathf.Clamp(EditorGUILayout.DelayedIntField("提速起点（像素数）",
                            CourtMotion.MotionThreshold), 1, 8192 * 8192);
                    }
                }
            }
            if (EditorGUI.EndChangeCheck()) SceneView.RepaintAll();
        }

        internal static void Status()
        {
            if (!RayStudio.Active) return;
            if (RayStudio.Selected == RayStudio.AutoMode || RayStudio.Selected == RayStudio.OidnMode)
                EditorGUILayout.LabelField("当前降噪", RayStudio.Mode == 2 ? "DLSS RR" :
                    RayStudio.Mode == 1 ? "累积" : !RayStudio.OidnReady ? "OIDN 处理中" :
                    RayStudio.CudaOidn ? "OIDN · GPU" : $"OIDN · CPU · {CpuPreview.Filtered} 次", EditorStyles.miniLabel);
            if (!string.IsNullOrEmpty(RayStudio.FilterError))
                EditorGUILayout.HelpBox(RayStudio.FilterError, MessageType.Warning);
        }
    }
}
