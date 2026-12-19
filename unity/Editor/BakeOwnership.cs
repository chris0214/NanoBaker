// Copyright (c) 2026 克里斯提亚娜
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Glim
{
    [Serializable]
    public sealed class BakeOwnership
    {
        public string sceneGuid;
        public string[] files;
        public string[] guids;
        public string[] hashes;

        internal static string Digest(string path)
        {
            using var sha = SHA256.Create();
            using var file = File.OpenRead(path);
            return Convert.ToBase64String(sha.ComputeHash(file));
        }

        static string[] Current(string directory, LightmapData[] maps)
        {
            var paths = new List<string>();
            void Add(UnityEngine.Object asset, string name)
            {
                if (!asset) return;
                if (AssetDatabase.GetAssetPath(asset) != directory + "/" + name)
                    throw new InvalidOperationException("当前光照包含来源不明的资源，已全部保留。");
                paths.Add(name);
            }
            if (!Lightmapping.lightingDataAsset) throw new InvalidOperationException("地图没有绑定光照数据。");
            Add(Lightmapping.lightingDataAsset, "LightingData.asset");
            for (int i = 0; i < maps.Length; ++i)
            {
                Add(maps[i]?.lightmapColor, BakePublication.Diffuse(i));
                Add(maps[i]?.lightmapDir, BakePublication.Directional(i));
                Add(maps[i]?.shadowMask, BakePublication.Mask(i));
            }
            return paths.ToArray();
        }

        internal static BakeOwnership Record(Scene scene, string directory, LightmapData[] maps)
        {
            return Capture(scene, directory, Current(directory, maps));
        }

        internal static BakeOwnership Capture(Scene scene, string directory, string[] names)
        {
            return new BakeOwnership {
                sceneGuid = AssetDatabase.AssetPathToGUID(scene.path), files = names,
                guids = names.Select(n => AssetDatabase.AssetPathToGUID(directory + "/" + n)).ToArray(),
                hashes = names.Select(n => Digest(directory + "/" + n)).ToArray()
            };
        }

        internal bool Matches(string sceneId, string directory, string name)
        {
            if (sceneGuid != sceneId || files == null || hashes?.Length != files.Length ||
                guids?.Length != files.Length) return false;
            int i = Array.IndexOf(files, name);
            string path = directory + "/" + name;
            return i >= 0 && !string.IsNullOrEmpty(guids[i]) && File.Exists(path) && File.Exists(path + ".meta") &&
                AssetDatabase.AssetPathToGUID(path) == guids[i] && Digest(path) == hashes[i];
        }

        internal static string[] Verified(Scene scene)
        {
            BakeSession.Guard(scene);
            var report = Bake.LoadReport(scene.path)?.ownership;
            var dir = Path.ChangeExtension(scene.path, null);
            if (report?.files == null || report.hashes == null || report.guids == null ||
                report.sceneGuid != AssetDatabase.AssetPathToGUID(scene.path) ||
                !Current(dir, LightmapSettings.lightmaps).SequenceEqual(report.files))
                throw new InvalidOperationException("找不到与这张地图和当前贴图匹配的 Glim 清单，已保留所有文件。");
            var paths = report.files.Select(n => dir + "/" + n).ToArray();
            if (!paths.Select(p => AssetDatabase.AssetPathToGUID(p)).SequenceEqual(report.guids) ||
                !paths.Select(Digest).SequenceEqual(report.hashes))
                throw new InvalidOperationException("烘焙文件已更换或修改，已保留所有文件。");
            CheckShared(scene, paths);
            return paths;
        }

        static void CheckShared(Scene scene, IEnumerable<string> paths)
        {
            var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            if (set.Count == 0) return;
            foreach (string id in AssetDatabase.FindAssets("t:Scene"))
            {
                var other = AssetDatabase.GUIDToAssetPath(id);
                if (other != scene.path && AssetDatabase.GetDependencies(other, true).Any(set.Contains))
                    throw new InvalidOperationException("下列地图也在使用光照文件，已全部保留。\n" + other);
            }
        }

        // Copying a scene in Unity does not make its lighting assets private.
        // Protect the original both on rebake and on explicit removal.
        internal static void CheckOutput(Scene scene, bool probeOnly = false)
        {
            var dir = Path.ChangeExtension(scene.path, null);
            BakeHistory.CheckPaths(dir);
            var paths = new List<string>();
            if (Directory.Exists(dir))
            {
                paths.AddRange(Directory.GetFiles(dir, "ReflectionProbe-*.exr"));
                paths.Add(dir + "/LightingData.asset");
                paths.Add(dir + "/SkyboxReflection.exr");
                if (!probeOnly)
                {
                    paths.AddRange(Directory.GetFiles(dir, "Lightmap-*"));
                    paths.AddRange(Directory.GetFiles(dir, "LV_*.asset"));
                    paths.Add(dir + "/VRCLightVolumes/LightVolumeAtlas.asset");
                }
            }
            if (probeOnly && Lightmapping.lightingDataAsset)
                paths.Add(AssetDatabase.GetAssetPath(Lightmapping.lightingDataAsset));
            CheckShared(scene, paths.Where(p => File.Exists(p) && !p.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Replace('\\', '/')));
        }

        internal static bool Clear(Scene scene) => Clear(scene, message =>
            EditorUtility.DisplayDialog("移出当前地图的烘焙文件", message, "移出并备份", "取消"));

        internal static bool Clear(Scene scene, Func<string, bool> confirm)
        {
            try
            {
                var paths = Verified(scene);
                if (!confirm("先在工程根目录 GlimBackups 保存历史，再移出以下光照文件和编号。\n\n" +
                    string.Join("\n", paths))) return false;
                if (!Verified(scene).SequenceEqual(paths)) return false;
                CheckOutput(scene);
                using var change = new BakePublication(scene);
                foreach (string path in paths) change.Track(Path.GetFileName(path));
                foreach (var path in paths)
                foreach (var src in new[] { path, path + ".meta" })
                    File.Delete(src); // Verified above and copied, including .meta, before the first removal.
                Lightmapping.lightingDataAsset = null;
                LightmapSettings.lightmaps = Array.Empty<LightmapData>();
                EditorSceneManager.MarkSceneDirty(scene);
                AssetDatabase.Refresh();
                change.Commit();
                Bake.InvalidateReport();
                Bake.LastStatus = "已移出光照贴图，可从文件管理恢复。";
                Debug.Log("Glim 已备份到 " + change.Backup);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("Glim " + ex.Message);
                return false;
            }
        }
    }
}
