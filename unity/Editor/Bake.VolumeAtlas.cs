// Copyright 2026 克里斯提亚娜
#if LIGHT_VOLUMES_3
using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using VRCLightVolumes;

namespace Glim
{
    public partial class Bake
    {
        // Light Volumes 3 packs the atlas asynchronously, then persists it on a later editor tick.
        // Only accept this manager's new texture, never a file found by name alone.
        static void GenerateVolumeAtlas(LightVolumeManager manager, BakePublication publication)
        {
            string path = _context.outputDir + "/VRCLightVolumes/LightVolumeAtlas.asset";
            var previous = manager.LightVolumeAtlasBase;
            string original = EditorJsonUtility.ToJson(manager);
            publication.OnRollback(() =>
            {
                if (manager) EditorJsonUtility.FromJsonOverwrite(original, manager);
            });
            double deadline = EditorApplication.timeSinceStartup + 30;
            manager.GenerateAtlas();
            atlasReady = () =>
            {
                if (!manager || EditorApplication.timeSinceStartup >= deadline)
                    throw new IOException("未能保存本次光照体积总贴图。");
                var atlas = manager.LightVolumeAtlasBase;
                if (!atlas || ReferenceEquals(atlas, previous) || !AssetDatabase.Contains(atlas))
                    return false;
                if (AssetDatabase.GetAssetPath(atlas) != path)
                    throw new IOException("光照体积总贴图输出位置已改变。");
                AssetDatabase.SaveAssetIfDirty(atlas);
                return File.Exists(path) && new FileInfo(path).Length > 0;
            };
        }
    }
}
#endif
