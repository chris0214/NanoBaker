// Copyright (c) 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Glim
{
    // Keep the previous GUIDs and import settings when publishing to an
    // existing project. Only touch files which belong to this bake.
    internal sealed class BakePublication : IDisposable
    {
        readonly string output, previousData;
        internal string Backup { get; }
        readonly Scene scene;
        readonly LightmapData[] previousMaps;
        readonly LightmapsMode previousMode;
        readonly HashSet<string> tracked = new(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> originals = new(StringComparer.OrdinalIgnoreCase);
        readonly List<Action> undo = new();
        bool committed;
        internal bool ShadowMask { get; private set; }
        internal void OnRollback(Action action) => undo.Add(action);

        internal BakePublication(Scene scene)
        {
            output = Path.ChangeExtension(scene.path, null);
            this.scene = scene;
            Backup = BakeHistory.Snapshot(scene, output);
            previousData = AssetDatabase.GetAssetPath(Lightmapping.lightingDataAsset);
            previousMaps = LightmapSettings.lightmaps;
            previousMode = LightmapSettings.lightmapsMode;
            Directory.CreateDirectory(output);
        }

        // Record newly generated probe names while Unity still owns the operation.
        // Files created later by the user must never become rollback targets.
        internal void RenderReflections(Action render)
        {
            foreach (string name in BakeOutputGuard.Reflections(output)) Track(name);
            try { render(); }
            finally
            {
                foreach (string name in BakeOutputGuard.Reflections(output))
                {
                    tracked.Add(name);
                    tracked.Add(name + ".meta");
                }
            }
        }

        internal void Track(string file)
        {
            if (!BakeHistory.Known(file)) throw new IOException("未知烘焙文件 " + file);
            foreach (var name in new[] { file, file + ".meta" })
            {
                if (tracked.Contains(name)) continue;
                var path = output + "/" + name;
                if (File.Exists(path))
                {
                    if (!File.Exists(Backup + "/" + name)) throw new IOException("烘焙期间出现新文件 " + name);
                    originals.Add(name);
                }
                tracked.Add(name);
            }
        }

        internal static string AO(int i) => $"Lightmap-{i}_AO.tga";
        internal static string Diffuse(int i) => $"Lightmap-{i}_Diffuse.exr";
        internal static string Directional(int i) => $"Lightmap-{i}_Directional.tga";
        internal static string Mask(int i) => $"Lightmap-{i}_ShadowMask.tga";

        internal static bool HasDirectional(BakeContext ctx) =>
            ctx.lightmapMode == LightmapMode.DominantDirection || ctx.lightmapMode == LightmapMode.MonoSH;

        static bool HasShadowMask(BakeContext ctx) =>
            ctx.mixedMode == MixedLightMode.Shadowmask && ctx.bakeLights.Any(l => l.occlusion_channel >= 0);

        internal static List<string> MapFiles(BakeContext ctx)
        {
            bool shadowMask = HasShadowMask(ctx);
            var files = new List<string>();
            for (int i = 0; i < ctx.groups.Count; ++i)
            {
                if (ctx.groups[i].settings.discard) continue;
                files.Add(Diffuse(i));
                if (ctx.ao.export) files.Add(AO(i));
                if (HasDirectional(ctx)) files.Add(Directional(i));
                if (shadowMask) files.Add(Mask(i));
            }
            return files;
        }

        internal void ImportMaps(BakeContext ctx, string stage, List<string> files)
        {
            Track("bakeReport.json");
            Track("LightingData.asset");
            Track("SkyboxReflection.exr");
            ShadowMask = HasShadowMask(ctx);
            foreach (var file in files)
            {
                var src = stage + "/" + file;
                if (!File.Exists(src) || new FileInfo(src).Length == 0 || !File.Exists(src + ".meta"))
                    throw new IOException("本轮烘焙缺少有效输出 " + file);
                Track(file);
            }
            foreach (var file in files)
            {
                var dest = output + "/" + file;
                if (!File.Exists(dest + ".meta")) File.Copy(stage + "/" + file + ".meta", dest + ".meta");
                File.Copy(stage + "/" + file, dest, true);
            }
            SkyboxCapture.SaveAsCubemapAsset(ctx.skyboxPixels, ctx.skyboxReflectionPath);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            if (!AssetDatabase.LoadAssetAtPath<Cubemap>(ctx.skyboxReflectionPath))
                throw new IOException("天空反射贴图导入失败。");
            foreach (var file in files)
                if (!AssetDatabase.LoadAssetAtPath<Texture2D>(output + "/" + file))
                    throw new IOException("贴图导入失败 " + file);
        }

        internal string ImportData(LightingDataAsset data)
        {
            var src = AssetDatabase.GetAssetPath(data);
            var dest = output + "/LightingData.asset";
            AssetDatabase.SaveAssetIfDirty(data);
            // Keep the existing .meta, including its GUID, until commit.
            File.Copy(src, dest, true);
            AssetDatabase.ImportAsset(dest, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            if (!AssetDatabase.LoadAssetAtPath<LightingDataAsset>(dest))
                throw new IOException("光照数据导入失败。");
            return dest;
        }

        internal void Commit() => committed = true;

        public void Dispose()
        {
            if (committed) return;
            bool active = scene.isLoaded && scene == SceneManager.GetActiveScene() && SceneManager.sceneCount == 1;
            BakeHistory.CheckPaths(output);
            Bake.InvalidateReport();
            if (active) Lightmapping.lightingDataAsset = null;
            var errors = new List<Exception>();
            foreach (var name in tracked)
            {
                var path = output + "/" + name;
                try
                {
                    if (originals.Contains(name)) File.Copy(Backup + "/" + name, path, true);
                    else if (File.Exists(path)) File.Delete(path);
                }
                catch (Exception ex) { errors.Add(ex); }
            }
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            if (active)
            {
                for (int i = undo.Count - 1; i >= 0; --i)
                    try { undo[i](); } catch (Exception ex) { errors.Add(ex); }
                if (!string.IsNullOrEmpty(previousData))
                    Lightmapping.lightingDataAsset = AssetDatabase.LoadAssetAtPath<LightingDataAsset>(previousData);
                LightmapSettings.lightmapsMode = previousMode;
                LightmapSettings.lightmaps = previousMaps;
            }
            if (errors.Count > 0) throw new AggregateException("恢复未完成，备份在 " + Backup, errors);
        }
    }
}
