// Copyright 2026 克里斯提亚娜
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Glim
{
    // The same pre-write copy serves as the rollback journal and the user's history.
    internal static class BakeHistory
    {
        const string Receipt = "bakeReport.json";
        const string Data = "LightingData.asset";
        const string Atlas = "VRCLightVolumes/LightVolumeAtlas.asset";
        static readonly Regex Output = new(@"^(?:LightingData\.asset|bakeReport\.json|SkyboxReflection\.exr|ReflectionProbe-[0-9]+\.exr|Lightmap-[0-9]+_(?:Diffuse\.exr|(?:Directional|ShadowMask|AO)\.tga)|LV_[0-9]+-[012]\.asset|VRCLightVolumes/LightVolumeAtlas\.asset)\z");
        internal static bool Known(string name) => name != null && Output.IsMatch(name);

        static string Root(Scene scene) => "GlimBackups/Bakes/" + AssetDatabase.AssetPathToGUID(scene.path);

        internal static void Plain(string path)
        {
            for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                if ((File.Exists(current) || Directory.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("请先核对链接目录或文件 " + current);
        }

        internal static void CheckPaths(string dir)
        {
            Plain(dir + "/" + Atlas);
            Plain(dir + "/" + Atlas + ".meta");
            if (!Directory.Exists(dir)) return;
            foreach (var path in Directory.EnumerateFiles(dir))
                if (Known(Path.GetFileName(path.EndsWith(".meta") ? Path.ChangeExtension(path, null) : path)))
                    Plain(path);
        }

        internal static string Snapshot(Scene scene, string dir)
        {
            CheckPaths(dir);
            var backup = Root(scene) + "/" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N");
            Plain(backup);
            if (!Directory.Exists(dir)) return backup;
            var names = Directory.EnumerateFiles(dir).Select(Path.GetFileName)
                .Concat(new[] { Atlas, Atlas + ".meta" })
                .Where(n => Known(n.EndsWith(".meta") ? Path.ChangeExtension(n, null) : n) && File.Exists(dir + "/" + n))
                .OrderBy(n => n, StringComparer.Ordinal).ToArray();
            if (names.Length == 0) return backup;
            foreach (string name in names)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup + "/" + name));
                File.Copy(dir + "/" + name, backup + "/" + name);
            }
            var index = new BakeOwnership {
                sceneGuid = AssetDatabase.AssetPathToGUID(scene.path), files = names,
                hashes = names.Select(n => BakeOwnership.Digest(backup + "/" + n)).ToArray()
            };
            // A partial set (e.g. after explicit removal) is still useful for manual recovery.
            string manifest = names.Contains(Data) && names.Contains(Receipt) ? "history.json" : "partial.json";
            File.WriteAllText(backup + "/" + manifest, JsonUtility.ToJson(index));
            return backup;
        }

        internal static void Choose(Scene scene, bool openFolder)
        {
            try
            {
                BakeSession.Guard(scene);
                string root = Root(scene);
                Plain(root);
                if (!Directory.Exists(root)) throw new IOException("此地图尚无备份。下次覆盖或移出时会自动备份。");
                if (openFolder) { EditorUtility.RevealInFinder(Path.GetFullPath(root)); return; }
                var file = EditorUtility.OpenFilePanel("选择日期目录下的 history.json", Path.GetFullPath(root), "json");
                if (string.IsNullOrEmpty(file)) return;
                if (Path.GetFileName(file) != "history.json") throw new IOException("请选择完整备份中的 history.json。");
                if (EditorUtility.DisplayDialog("恢复这张地图的烘焙", "将先备份当前文件，再恢复所选版本的贴图、探针和光照数据。场景布局和灯光设置保持原样。\n\n" +
                    file, "备份并恢复", "取消")) Restore(scene, Path.GetDirectoryName(file));
            }
            catch (Exception ex) { EditorUtility.DisplayDialog("烘焙历史", ex.Message, "知道了"); }
        }

        static string[] Validate(Scene scene, string backup)
        {
            if (Path.GetDirectoryName(Path.GetFullPath(backup)) != Path.GetFullPath(Root(scene)))
                throw new IOException("请选择当前地图历史目录内的备份。");
            Plain(backup + "/history.json");
            var index = JsonUtility.FromJson<BakeOwnership>(File.ReadAllText(backup + "/history.json"));
            if (index?.files == null || index.hashes?.Length != index.files.Length ||
                index.sceneGuid != AssetDatabase.AssetPathToGUID(scene.path))
                throw new IOException("备份清单无效或来自其他地图。");

            void Verify(string name)
            {
                Plain(backup + "/" + name);
                int i = Array.IndexOf(index.files, name);
                if (i < 0 || BakeOwnership.Digest(backup + "/" + name) != index.hashes[i])
                    throw new IOException("备份不完整或已被修改，已停止恢复。\n" + name);
            }
            Verify(Receipt);
            var report = JsonUtility.FromJson<BakeReport>(File.ReadAllText(backup + "/" + Receipt));
            if (report?.ownership?.sceneGuid != index.sceneGuid || report.ownership.files == null ||
                !report.ownership.files.Contains(Data)) throw new IOException("历史缺少完整烘焙记录。");
            var files = report.ownership.files.Concat(report.auxiliary?.files ?? Array.Empty<string>()).Distinct().ToArray();
            foreach (string name in files)
            {
                if (!Known(name) || name == Receipt) throw new IOException("备份含未知文件。");
                Verify(name);
                Verify(name + ".meta");
                var owner = report.ownership.files.Contains(name) ? report.ownership : report.auxiliary;
                int i = Array.IndexOf(owner.files, name);
                if (owner.sceneGuid != index.sceneGuid || owner.guids?.Length != owner.files.Length ||
                    owner.hashes?.Length != owner.files.Length ||
                    owner.hashes[i] != index.hashes[Array.IndexOf(index.files, name)])
                    throw new IOException("备份和原烘焙记录不一致。\n" + name);
                string path = Path.ChangeExtension(scene.path, null) + "/" + name;
                string linked = AssetDatabase.GUIDToAssetPath(owner.guids[i]);
                if ((!string.IsNullOrEmpty(linked) && linked != path) ||
                    (File.Exists(path + ".meta") && AssetDatabase.AssetPathToGUID(path) != owner.guids[i]))
                    throw new IOException("资源已移动或同名文件的编号不同，请先核对。\n" + path);
            }
            if (index.files.Contains(Receipt + ".meta")) Verify(Receipt + ".meta");
            return files.Append(Receipt).ToArray();
        }

        internal static void Restore(Scene scene, string backup)
        {
            BakeSession.Guard(scene);
            if (Bake.IsBaking || Bake.IsPreviewing || GlimLightmapperEditor.Waiting ||
                EditorApplication.isPlayingOrWillChangePlaymode || scene.isDirty)
                throw new InvalidOperationException("请先结束预览或烘焙，保存场景再恢复。");
            var files = Validate(scene, backup);
            BakeOwnership.CheckOutput(scene);
            var dir = Path.ChangeExtension(scene.path, null);
            using var change = new BakePublication(scene);
            foreach (string file in files) change.Track(file);
            Lightmapping.lightingDataAsset = null;
            foreach (string file in files)
            foreach (string name in new[] { file, file + ".meta" })
            {
                if (!File.Exists(backup + "/" + name)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dir + "/" + name));
                File.Copy(backup + "/" + name, dir + "/" + name, true);
            }
            AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            var data = AssetDatabase.LoadAssetAtPath<LightingDataAsset>(dir + "/" + Data);
            if (!data) throw new IOException("导入历史光照数据失败。");
            Lightmapping.lightingDataAsset = data;
            BakeOwnership.Verified(scene);
            var extra = Bake.LoadReport(scene.path)?.auxiliary;
            if (extra?.files != null && extra.files.Any(n => !extra.Matches(AssetDatabase.AssetPathToGUID(scene.path), dir, n)))
                throw new IOException("附加贴图导入后校验失败。");
            change.Commit();
            EditorSceneManager.MarkSceneDirty(scene);
            Bake.InvalidateReport();
            Bake.LastStatus = "已恢复烘焙。请查看效果并保存场景。";
        }
    }
}
