// Copyright 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Glim
{
    // Only a receipt for this scene and these exact bytes permits silent replacement.
    // Names always come from the exporter, never from deserialized paths.
    internal static class BakeOutputGuard
    {
        const string Data = "LightingData.asset";
        const string Report = "bakeReport.json";

        internal static IEnumerable<string> Reflections(string directory)
        {
            if (!Directory.Exists(directory)) yield break;
            foreach (string path in Directory.EnumerateFiles(directory, "ReflectionProbe-*.exr*"))
            {
                var name = Path.GetFileName(path);
                if (name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    name = Path.GetFileNameWithoutExtension(name);
                if (BakeHistory.Known(name)) yield return name;
            }
        }

        // Only record files actually bound to a probe. A matching name alone
        // must never make an unrelated file eligible for future replacement.
        static IEnumerable<string> BakedReflections(Scene scene, string directory)
        {
            foreach (var root in scene.GetRootGameObjects())
            foreach (var probe in root.GetComponentsInChildren<ReflectionProbe>(false))
            {
                if (!probe.enabled || !probe.bakedTexture) continue;
                var path = AssetDatabase.GetAssetPath(probe.bakedTexture);
                var name = Path.GetFileName(path);
                if (path == directory + "/" + name && name.StartsWith("ReflectionProbe-", StringComparison.Ordinal)
                    && BakeHistory.Known(name)) yield return name;
            }
        }

        static IEnumerable<string> Auxiliary(BakeContext ctx, bool recording)
        {
            if (ctx.ao.export)
                for (int i = 0; i < ctx.groups.Count; i++)
                    if (!ctx.groups[i].settings.discard) yield return BakePublication.AO(i);
            yield return "SkyboxReflection.exr";
            if (ctx.bakeReflectionProbes)
            {
                var probes = recording ? BakedReflections(ctx.scene, ctx.outputDir) : Reflections(ctx.outputDir);
                foreach (string name in probes) yield return name;
            }
#if GLIM_LIGHT_VOLUMES_PACKAGE || LIGHT_VOLUMES_3
            yield return "VRCLightVolumes/LightVolumeAtlas.asset";
            foreach (var volume in ctx.probeVolumes)
            {
                if (!volume.source) throw new InvalidOperationException("光照体积已移除，已取消写入。");
                var id = GlobalObjectId.GetGlobalObjectIdSlow(volume.source.gameObject).targetObjectId;
                for (int i = 0; i < 3; i++) yield return $"LV_{id}-{i}.asset";
            }
#endif
        }

        internal static BakeOwnership RecordAuxiliary(BakeContext ctx) =>
            BakeOwnership.Capture(ctx.scene, ctx.outputDir, Auxiliary(ctx, recording: true).Distinct()
                .Where(name => File.Exists(ctx.outputDir + "/" + name)).ToArray());

        internal static bool Allow(BakeContext ctx, List<string> maps) =>
            Confirm(ctx.scene, ctx.outputDir, maps.Append(Data).Append(Report).Concat(Auxiliary(ctx, recording: false)));

        internal static bool AllowReflections(Scene scene)
        {
            var directory = Path.ChangeExtension(scene.path, null);
            if (AssetDatabase.GetAssetPath(Lightmapping.lightingDataAsset) != directory + "/" + Data)
                throw new InvalidOperationException("光照数据来自其他位置，已停止单独烘焙反射。");
            return Confirm(scene, directory, Reflections(directory).Append(Data));
        }

        internal static void RecordReflections(Scene scene)
        {
            string directory = Path.ChangeExtension(scene.path, null);
            var report = Bake.LoadReport(scene.path);
            string id = AssetDatabase.AssetPathToGUID(scene.path);
            if (report?.ownership?.sceneGuid != id || report.ownership.files == null) return;

            // Renew only what this command wrote. Never grant ownership of edited lightmaps.
            var old = report.auxiliary;
            var keep = (old?.files ?? Array.Empty<string>()).Where(n => BakeHistory.Known(n) &&
                !n.StartsWith("ReflectionProbe-", StringComparison.Ordinal) && old.Matches(id, directory, n));
            report.auxiliary = BakeOwnership.Capture(scene, directory,
                keep.Concat(BakedReflections(scene, directory)).Distinct().ToArray());
            var owner = report.ownership;
            int i = Array.IndexOf(owner.files, Data);
            if (i < 0 || owner.hashes?.Length != owner.files.Length || owner.guids?.Length != owner.files.Length) return;
            owner.hashes[i] = BakeOwnership.Digest(directory + "/" + Data);
            owner.guids[i] = AssetDatabase.AssetPathToGUID(directory + "/" + Data);
            Bake.SaveReport(scene.path, report);
        }

        static bool Confirm(Scene scene, string directory, IEnumerable<string> outputs)
        {
            string sceneId = AssetDatabase.AssetPathToGUID(scene.path);
            var report = Bake.LoadReport(scene.path);
            var conflicts = new List<string>();
            foreach (string name in outputs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string path = directory + "/" + name;
                if (!File.Exists(path) && !File.Exists(path + ".meta")) continue;
                bool known = name == Report
                    ? report?.ownership?.sceneGuid == sceneId
                    : report?.ownership?.Matches(sceneId, directory, name) == true ||
                      report?.auxiliary?.Matches(sceneId, directory, name) == true;
                if (!known) conflicts.Add(name);
            }
            if (conflicts.Count == 0) return true;

            string message = "以下文件未登记、来自旧项目或已被修改。\n" +
                string.Join("\n", conflicts.Select(n => directory + "/" + n));
            if (Application.isBatchMode || !EditorUtility.DisplayDialog("烘焙文件冲突", message +
                "\n\n继续会先将原件及 .meta 备份到项目根目录 GlimBackups，再替换这些文件。",
                "备份后继续", "保留原件并停止"))
            {
                Debug.LogWarning("Glim 已停止写入并保留原件。\n" + message);
                return false;
            }

            // The publication snapshots all originals, including conflicts, before any write.
            return true;
        }
    }
}
