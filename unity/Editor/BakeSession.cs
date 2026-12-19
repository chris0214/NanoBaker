// Copyright (c) 2026 克里斯提亚娜
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Glim
{
    // The native worker sees only NativeDir. The editor owns the temporary
    // scene, its lighting data and the short publication phase.
    internal sealed class BakeSession : IDisposable
    {
        internal readonly string NativeDir;
        internal readonly string TempDir;
        internal readonly string ScenePath;
        readonly string sceneGuid;
        readonly string scratch;
        Scene target;
        BakePublication publication;
        internal bool RecoveryFailed { get; private set; }
        internal string TempScene => TempDir + "/Temp.unity";
        internal string TempData => TempDir + "/Temp/LightingData.asset";

        internal static void Guard(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded || SceneManager.sceneCount != 1 ||
                scene != SceneManager.GetActiveScene() || PrefabStageUtility.GetCurrentPrefabStage() ||
                string.IsNullOrEmpty(scene.path) || !scene.path.StartsWith("Assets/", StringComparison.Ordinal) ||
                string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(scene.path)))
                throw new InvalidOperationException("请只打开一张已保存在 Assets 下的地图，再操作烘焙文件。");
            if (scene.GetRootGameObjects().Any(o => o.name == "!ftraceLightmaps" ||
                o.GetComponentsInChildren<Transform>(true).Any(t => t.name == "!ftraceLightmaps")))
                throw new InvalidOperationException("检测到 Bakery 光照数据，已保留原场景。请在独立副本中处理 Bakery 数据后再烘焙。");
        }

        internal BakeSession(Scene scene)
        {
            Guard(scene);
            BakeOwnership.CheckOutput(scene);
            ScenePath = scene.path;
            sceneGuid = AssetDatabase.AssetPathToGUID(ScenePath);
            var id = Guid.NewGuid().ToString("N");
            TempDir = "Assets/GlimJob_" + id;
            scratch = "Library/GlimJobs/" + id;
            NativeDir = scratch + "/maps";
            Directory.CreateDirectory(NativeDir);
        }

        internal void Attach(Scene scene)
        {
            target = scene;
            Check(scene);
        }

        internal void Check(Scene scene)
        {
            Guard(scene);
            if (target != scene || scene.path != ScenePath || AssetDatabase.AssetPathToGUID(ScenePath) != sceneGuid)
                throw new InvalidOperationException("烘焙期间地图发生变化，已取消写入。");
        }

        internal BakePublication Publish(BakeContext ctx)
        {
            Check(ctx.scene);
            BakeOwnership.CheckOutput(ctx.scene);
            var files = BakePublication.MapFiles(ctx);
            if (!BakeOutputGuard.Allow(ctx, files)) return null;
            Check(ctx.scene);
            publication = new BakePublication(ctx.scene);
            publication.ImportMaps(ctx, NativeDir, files);
            return publication;
        }

        public void Dispose()
        {
            try
            {
                publication?.Dispose();
                if (Directory.Exists(scratch)) Directory.Delete(scratch, true);
            }
            catch (Exception ex)
            {
                RecoveryFailed = true;
                Debug.LogError($"Glim 恢复或清理失败。请保留 {scratch} 和 {publication?.Backup}。{ex}");
                return;
            }
            if (AssetDatabase.IsValidFolder(TempDir) && !SceneManager.GetSceneByPath(TempScene).isLoaded &&
                !AssetDatabase.DeleteAsset(TempDir))
                Debug.LogWarning("请检查临时工作目录 " + TempDir);
        }
    }
}
