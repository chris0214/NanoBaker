// Copyright 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Glim
{
    // Localize the controls, never the serialized field names or enum values.
    internal sealed partial class GlimSettingsGUI
    {
        bool preview = true, advanced, sky, setup, samples, probes, atlas, reflections, local, maintenance;
        readonly LocalSettings localSettings = new();
        int shownReport = -1;
        string report;
        string firstAO;
        GlimLightmapGroup group;
        SerializedObject groupObject;
        string deviceName;
        string[] deviceNames;

        internal static void Field(SerializedObject so, string name, string label, string hint)
        {
            EditorGUILayout.PropertyField(so.FindProperty(name), new GUIContent(label, hint), true);
        }

        internal static void Choice(SerializedObject so, string name, string label, string hint, params string[] options)
        {
            var p = so.FindProperty(name);
            var rect = EditorGUILayout.GetControlRect();
            var title = EditorGUI.BeginProperty(rect, new GUIContent(label, hint), p);
            EditorGUI.BeginChangeCheck();
            EditorGUI.showMixedValue = p.hasMultipleDifferentValues;
            int selected = EditorGUI.Popup(rect, title, p.enumValueIndex, Array.ConvertAll(options, x => new GUIContent(x)));
            EditorGUI.showMixedValue = false;
            if (EditorGUI.EndChangeCheck() && selected >= 0) p.enumValueIndex = selected;
            EditorGUI.EndProperty();
        }

        static bool Section(ref bool open, string title)
        {
            EditorGUILayout.Space(4);
            open = EditorGUILayout.Foldout(open, title, true, EditorStyles.foldoutHeader);
            return open;
        }

        static void DrawBounces(SerializedObject so)
        {
            var p = so.FindProperty("bounces");
            var rect = EditorGUILayout.GetControlRect();
            var label = EditorGUI.BeginProperty(rect, new GUIContent("光线反弹次数", "设为 0 只看直射光。增加次数可以看到更多墙面反光。"), p);
            EditorGUI.BeginChangeCheck();
            int value = EditorGUI.IntSlider(rect, label, p.intValue, 0, 127);
            if (EditorGUI.EndChangeCheck())
            {
                p.intValue = value;
            }
            EditorGUI.EndProperty();
        }

        void Device()
        {
            var saved = VulkanDevice.SelectedName;
            if (deviceNames == null || saved != deviceName)
            {
                deviceName = saved;
                var names = new List<string> { "自动选择" };
                names.AddRange(VulkanDevice.Devices);
                if (saved.Length > 0 && !names.Contains(saved)) names.Add(saved);
                deviceNames = names.ToArray();
            }
            int index = saved.Length == 0 ? 0 : Array.IndexOf(deviceNames, saved);
            int selected = EditorGUILayout.Popup("渲染显卡", index, deviceNames);
            if (index != selected && selected >= 0) VulkanDevice.SelectedName = selected == 0 ? "" : deviceNames[selected];
        }

        [MenuItem(GlimLightmapper.ToolMenu + "关于 " + GlimLightmapper.ProductName, false, 16)]
        static void About()
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(GlimSettingsGUI).Assembly);
            EditorUtility.DisplayDialog("关于 " + GlimLightmapper.ProductName,
                $"{GlimLightmapper.ProductName}   {info?.version}\n© 2026 {info?.author.name}\n\n" +
                "已内置 Glim 烘焙核心和 OIDN。\nVRC Light Volumes 按需另外安装。\n\n" +
                "Glim 原作 © 2026 z3y 及贡献者。\n完整版权与第三方许可见包内 license 目录。", "关闭");
        }

        void DrawActions(GlimLightmapper b)
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(GlimLightmapper.ProductName, EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("关于", EditorStyles.miniButton, GUILayout.Width(44))) About();
            }
            bool live = Bake.IsPreviewing;
            using (new EditorGUILayout.HorizontalScope())
            using (new EditorGUI.DisabledScope(Bake.IsBaking || GlimLightmapperEditor.Waiting || EditorApplication.isPlayingOrWillChangePlaymode))
            {
                if (GUILayout.Button(live ? "停止预览" : "光追预览", GUILayout.Height(30)))
                {
                    if (live) ScenePreview.Stop();
                    else EditorApplication.delayCall += () => GlimLightmapperEditor.StartPreview(b);
                }
                if (GUILayout.Button("一键烘焙", GUILayout.Height(30))) GlimLightmapperEditor.RequestBake(b);
            }

            if (Bake.IsBaking)
            {
                var rect = EditorGUILayout.GetControlRect(false, 20);
                EditorGUI.ProgressBar(rect, Mathf.Clamp01(Bake.BakeProgress), Bake.IsCancelling ? "正在取消并恢复" : Bake.WaitingForAtlas ? "正在保存光照体积" : $"正在烘焙   {Bake.BakeProgress:P0}");
                using (new EditorGUI.DisabledScope(Bake.IsCancelling))
                    if (GUILayout.Button("取消本次烘焙") && EditorUtility.DisplayDialog("取消烘焙", "确定要停止本次烘焙吗？", "停止烘焙", "继续烘焙"))
                        Bake.Cancel();
            }
            else if (GlimLightmapperEditor.Waiting)
            {
                if (GUILayout.Button("正在等待烘焙 · 取消排队")) Bake.Cancel();
            }
            else
            {
                GlimLightmapperEditor.AutoPreview = EditorGUILayout.ToggleLeft(
                    new GUIContent("调光时自动开启预览", "修改光照参数时启动光追。只改正式烘焙质量或贴图设置时不启动。"),
                    GlimLightmapperEditor.AutoPreview);
                if (!live && Bake.LastStatus != null) EditorGUILayout.HelpBox(Bake.LastStatus, MessageType.None);
                ScreenControls.Status();
                if (live && !string.IsNullOrEmpty(ScenePreview.MaterialStatus))
                    EditorGUILayout.HelpBox(ScenePreview.MaterialStatus, MessageType.None);
                if (live) EditorGUILayout.LabelField(ScenePreview.PendingChange ? "正在刷新预览…" :
                    $"光追预览    {ScenePreview.FrameTiming.sample} / {ScenePreview.Samples} 次采样    ·    {ScenePreview.LiveVolumeProbeCount} 个采光点",
                    EditorStyles.miniLabel);
            }
        }

        void Expand(bool open)
        {
            preview = true;
            samples = advanced = sky = setup = probes = reflections = atlas = local = open;
            maintenance = false;
        }

        public void Draw(SerializedObject so, GlimLightmapper b)
        {
            DrawActions(b);
            using (new EditorGUI.DisabledScope(Bake.IsBaking || GlimLightmapperEditor.Waiting))
            {
                BakeCheckGUI.Draw(b);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("只看常用", EditorStyles.miniButtonLeft)) Expand(false);
                    if (GUILayout.Button("展开全部参数", EditorStyles.miniButtonRight)) Expand(true);
                }
                if (Section(ref preview, "预览  ·  采样与显示")) ScreenControls.Basic(b);
                if (Section(ref advanced, "预览  ·  降噪与交互")) ScreenControls.Advanced();

                so.Update();
                EditorGUI.BeginChangeCheck();
                EditorGUILayout.Space(3);
                EditorGUILayout.LabelField("光照  ·  预览与烘焙共用", EditorStyles.boldLabel);
                DrawBounces(so);
                Field(so, "indirectMultiplier", "间接光强度", "控制从墙面、地面等物体反弹回来的光。设为 0 可观察直射光。");
                DrawAO(so);
                bool previewChanged = EditorGUI.EndChangeCheck();
                if (Section(ref setup, "光源与预览设备  ·  自动刷新"))
                {
                    EditorGUI.BeginChangeCheck();
                    Field(so, "emissiveMultiplier", "自发光强度", "调节发光材质照亮场景的强度。对矩形灯请修改灯光本身的强度。");
                    Choice(so, "lightFalloff", "灯光衰减", "控制点光源和聚光灯随距离变暗的方式。内置管线的自动选项使用传统衰减。",
                        "自动", "距离平方反比", "传统内置管线");
                    Field(so, "lightTree", "优化发光物采样", "优先采样小而亮的发光表面，减少噪点。");
                    Field(so, "hardwareRayTracing", "硬件光线追踪", "优先用显卡的光追硬件。不支持时使用软件光追。");
                    Device();
                    previewChanged |= EditorGUI.EndChangeCheck();
                }
                if (Section(ref sky, "场景环境  ·  天空与反射")) previewChanged |= DrawEnvironment(b.gameObject.scene);
                if (Section(ref probes, "角色光照与光照探针"))
                {
                    EditorGUI.BeginChangeCheck();
                    SampleField(so, "lightProbeSamples", "每个采光点的采样数", "用于角色取光的采样次数，越高越平滑。改动后自动刷新预览。");
                    Field(so, "lightProbeDeringing", "抑制明暗条纹", "减轻探针在强光附近出现的异常明暗条纹。");
                    using (new EditorGUI.DisabledScope(!so.FindProperty("lightProbeDeringing").boolValue))
                        Field(so, "deringingIntensity", "条纹抑制强度", "数值越大，明暗过渡越柔和。");
                    previewChanged |= EditorGUI.EndChangeCheck();
                    Field(so, "lightProbeRadius", "普通探针半径（米）", "正式烘焙时普通探针的采样范围。光照体积按自身网格计算。");
                }

                if (Section(ref samples, "正式烘焙  ·  质量和采样")) DrawOutput(so);
                if (Section(ref reflections, "反射探针")) previewChanged |= DrawReflections(so, b);
                bool showAtlas = Section(ref atlas, "贴图与降噪");
                if (showAtlas) DrawGroupReference(so, b);
                so.ApplyModifiedProperties();
                if (previewChanged) GlimLightmapperEditor.PreviewEdited(b);
                if (showAtlas && b.group) DrawGroup(b.group);
                if (samples) DrawSummary(b);
                if (Section(ref local, "单个物体与灯光")) localSettings.Draw(b.gameObject.scene);
            }

            if (shownReport != Bake.ReportVersion)
            {
                shownReport = Bake.ReportVersion;
                var last = Bake.LoadReport(b.gameObject.scene.path);
                firstAO = Array.Find(last?.auxiliary?.files ?? Array.Empty<string>(),
                    file => file != null && file.EndsWith("_AO.tga", StringComparison.Ordinal)
                        && System.IO.Path.GetFileName(file) == file);
                report = !DateTime.TryParse(last?.finishedAt, out var finished) ? null :
                    $"上次完成   {finished:HH:mm:ss}     用时 {last.bakeTime:F2} 秒\n" +
                    $"光照贴图 {last.lightmapCount} 张    采光点 {last.probeCount} 个\n" +
                    $"贴图文件 {EditorUtility.FormatBytes(last.lightmapBytes)}    压缩后 {EditorUtility.FormatBytes(last.lightmapMemoryBytes)}\n" +
                    $"光照数据 {EditorUtility.FormatBytes(last.lightingDataBytes)}";
            }
            if (report != null)
            {
                EditorGUILayout.HelpBox(report, MessageType.None);
                if (firstAO != null && GUILayout.Button("定位上次导出的 AO 贴图"))
                {
                    string dir = System.IO.Path.ChangeExtension(b.gameObject.scene.path, null);
                    var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(dir + "/" + firstAO);
                    if (texture) Selection.activeObject = texture;
                    else Debug.LogWarning("上次导出的 AO 贴图已被移动或移除。");
                }
            }
            if (Section(ref maintenance, "文件管理"))
            {
                using (new EditorGUI.DisabledScope(Bake.IsPreviewing || Bake.IsBaking || GlimLightmapperEditor.Waiting))
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        if (GUILayout.Button("恢复历史烘焙…")) BakeHistory.Choose(b.gameObject.scene, false);
                        if (GUILayout.Button("打开备份目录")) BakeHistory.Choose(b.gameObject.scene, true);
                    }
                    if (GUILayout.Button("移出并备份烘焙文件…"))
                    {
                        if (GlimLightmapperEditor.ClearLighting(b)) report = null;
                    }
                }
            }
        }

        public void Dispose()
        {
            groupObject?.Dispose();
            groupObject = null;
            group = null;
            environment?.Dispose();
            environment = null;
            localSettings.Dispose();
        }
    }
}
