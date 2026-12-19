// Copyright 2026 克里斯提亚娜
using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Glim
{
    internal static class BakeCheckGUI
    {
        static GlimLightmapper owner;
        static BakeCheck last;
        static bool expanded, showNear;
        static int page;
        const int PageSize = 4;

        internal static bool Confirm(Scene scene, GlimLightmapper b = null, BakeQuality quality = BakeQuality.Scene)
        {
            var result = Scan(scene, b, quality);
            if (result == null) return false;
            if (result.warnings.Count == 0) return true;
            string message = result.memory.label + "\n" + string.Join("\n", result.warnings.Take(3)
                .Select(w => $"• {w.target.name}　{w.reason}"));
            if (result.warnings.Count > 3) message += $"\n共 {result.warnings.Count} 条，请在烘焙前检查里查看。";
            if (!Application.isBatchMode)
                return EditorUtility.DisplayDialog(GlimLightmapper.ProductName + " · 烘焙前检查", message.Trim(), "继续烘焙", "返回检查");
            Debug.LogWarning("Glim 烘焙前检查\n" + message.Trim(), b);
            return true;
        }

        static BakeCheck Scan(Scene scene, GlimLightmapper b, BakeQuality quality)
        {
            owner = b ? b : scene.GetRootGameObjects().SelectMany(r => r.GetComponentsInChildren<GlimLightmapper>()).FirstOrDefault();
            page = 0;
            showNear = false;
            expanded = true;
            last = null;
            try { return last = BakeCheck.Inspect(scene, b, quality); }
            catch (Exception e)
            {
                Debug.LogException(e, owner);
                if (!Application.isBatchMode)
                    EditorUtility.DisplayDialog(GlimLightmapper.ProductName + " · 检查未完成", "请查看控制台定位问题。本次没有开始烘焙。", "知道了");
                return null;
            }
        }

        internal static void Draw(GlimLightmapper b)
        {
            using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode || !b.gameObject.scene.isLoaded))
                if (GUILayout.Button("烘焙前检查　·　探针 / 显存 / 材质"))
                    Scan(b.gameObject.scene, b, b.bakeQuality);
            if (!b || b != owner || last == null) return;

            var items = last.warnings;
            var title = items.Count == 0 ? "未发现异常" : $"{items.Count} 条提醒";
            expanded = EditorGUILayout.Foldout(expanded, "上次检查　·　" + title, true);
            if (!expanded) return;
            var memory = last.memory;
            if (memory.label != null)
            {
                string total = memory.capacityMiB > 0 ? $"显卡总容量 {memory.capacityMiB / 1024f:F1} GiB" : "未确认烘焙显卡容量";
                EditorGUILayout.HelpBox(memory.label + "\n" + total + "。按场景估算，未扣除后台占用。", MessageType.Info);
            }
            EditorGUILayout.LabelField(last.summary, EditorStyles.miniLabel);
            for (int i = page * PageSize; i < Math.Min(items.Count, (page + 1) * PageSize); i++)
            {
                var (target, reason) = items[i];
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.HelpBox((target ? target.name : "对象已删除") + "　" + reason, MessageType.Warning);
                    using (new EditorGUI.DisabledScope(!target))
                        if (GUILayout.Button("定位", GUILayout.Width(46)))
                        {
                            Selection.activeObject = target is Component c ? c.gameObject : target;
                            EditorGUIUtility.PingObject(Selection.activeObject);
                        }
                }
            }
            if (last.clipped.Count > 0)
            {
                showNear = EditorGUILayout.Foldout(showNear, $"近裁剪忽略了表面 · {last.clipped.Count} 个探针", true);
                if (showNear)
                {
                    EditorGUILayout.HelpBox("用于避开自身的近裁剪可以保留。若反射穿墙，请移动取景点或调小近裁剪距离。", MessageType.Info);
                    foreach (var p in last.clipped)
                        if (p && GUILayout.Button(p.name, EditorStyles.miniButton)) EditorGUIUtility.PingObject(p.gameObject);
                }
            }
            if (items.Count <= PageSize) return;
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(page == 0))
                    if (GUILayout.Button("上一页")) page--;
                GUILayout.Label($"{page + 1} / {(items.Count + PageSize - 1) / PageSize}");
                using (new EditorGUI.DisabledScope((page + 1) * PageSize >= items.Count))
                    if (GUILayout.Button("下一页")) page++;
            }
        }
    }
}
