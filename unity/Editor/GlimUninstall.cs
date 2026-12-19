// Copyright 2026 克里斯提亚娜
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Glim
{
    internal static class GlimUninstall
    {
        [MenuItem(GlimLightmapper.ToolMenu + "卸载前清理当前地图…", false, 30)]
        static void Prepare()
        {
            try
            {
                Clean(SceneManager.GetActiveScene(), message => EditorUtility.DisplayDialog(
                    "卸载前清理当前地图", message, "备份并移除", "取消"));
            }
            catch (Exception ex) { EditorUtility.DisplayDialog("卸载准备", ex.Message, "知道了"); }
        }

        internal static void Clean(Scene scene, Func<string, bool> confirm)
        {
            BakeSession.Guard(scene);
            if (scene.isDirty || EditorApplication.isPlayingOrWillChangePlaymode ||
                Bake.IsBaking || Bake.IsPreviewing || GlimLightmapperEditor.Waiting)
                throw new InvalidOperationException("请结束预览和烘焙，保存当前地图后重试。");
            var items = scene.GetRootGameObjects().SelectMany(x => x.GetComponentsInChildren<MonoBehaviour>(true))
                .Where(c => c is GlimLightmapper || c is GlimRendererSettings ||
                    c is GlimAdditionalLightSettings || c is GlimLightmapGroupSelector).ToArray();
            if (items.Length == 0) throw new InvalidOperationException("当前地图没有 Glim 烘焙组件。");
            if (!confirm(
                $"先备份 {scene.name} 到 GlimBackups/Scenes，再移除 {items.Length} 个烘焙组件。保留物体、灯光和烘焙结果。\n\n请检查后保存，或按 Ctrl+Z 撤销。其他地图、预制体和专用材质需要单独检查。")) return;
            string dir = "GlimBackups/Scenes/" + Guid.NewGuid().ToString("N");
            BakeHistory.Plain(dir);
            Directory.CreateDirectory(dir);
            File.Copy(scene.path, dir + "/" + Path.GetFileName(scene.path));
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            try
            {
                foreach (var component in items) Undo.DestroyObjectImmediate(component);
                Undo.SetCurrentGroupName("移除当前地图的 Glim 组件");
                Undo.CollapseUndoOperations(group);
            }
            catch { Undo.RevertAllDownToGroup(group); throw; }
            Debug.Log("Glim 原地图备份在 " + Path.GetFullPath(dir));
        }
    }
}
