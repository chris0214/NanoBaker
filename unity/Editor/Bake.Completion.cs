using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glim
{
    public partial class Bake
    {
        static Action finishPublication;
        static Func<bool> atlasReady;
        internal static string LastStatus { get; set; }
        internal static bool WaitingForAtlas => atlasReady != null;

        static void PollBakeComplete()
        {
            if (!_isComplete)
            {
                if (IsBaking && !_cancelRequested && (_context == null || !_context.scene.isLoaded ||
                    _context.scene != UnityEngine.SceneManagement.SceneManager.GetActiveScene() ||
                    UnityEngine.SceneManagement.SceneManager.sceneCount != 1 || _context.scene.path != Session.ScenePath))
                {
                    Cancel();
                    Debug.LogWarning("目标地图已切换，本次烘焙已取消。");
                }
                if (_progressID != -1 && Progress.Exists(_progressID))
                {
                    Progress.Report(_progressID, _progress, _bakeMessage);
                }
                return;
            }

            if (_nativeFailure != null) Debug.LogError("Glim: " + _nativeFailure);

            if (_context.isPreview)
            {
                if (_nativeFailure != null) ScenePreview.Stop();
                PrintBakeLogs();
                ResetBake();
                ScenePreview.End();
                return;
            }

            var status = Progress.Status.Failed;
            try
            {
                if (_nativeFailure == null)
                {
                    if (!_cancelRequested && finishPublication == null && !PublishBake())
                        _cancelRequested = true;

                    // Let the external writer finish before undoing any of its files.
                    if (atlasReady != null && !atlasReady()) return;
                    if (_cancelRequested) status = Progress.Status.Canceled;
                    else
                    {
                        finishPublication();
                        status = Progress.Status.Succeeded;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError("Glim 烘焙写入失败，正在恢复原文件。\n" + ex);
            }

            bool playSound = status == Progress.Status.Succeeded && _context.playBakeCompletionSound;
            LastStatus = status == Progress.Status.Succeeded ? "烘焙完成。" :
                status == Progress.Status.Canceled ? "已取消，保留原烘焙。" : "烘焙失败，保留原烘焙。请查看控制台。";
            PrintBakeLogs();
            ResetBake(status);
            if (playSound) PlayCompletionSound();
        }

        static bool PublishBake()
        {
            Session.Check(_context.scene);
            var report = new BakeReport
            {
                lightmapCount = _context.groups.Count,
                probeCount = _bakeProbesResults.Count,
            };
            var publication = Session.Publish(_context);
            if (publication == null) return false;

            bool hasDirectional = BakePublication.HasDirectional(_context);
            var maps = LoadMaps(report, hasDirectional, publication.ShadowMask);
            ApplyLightingData(publication, maps, hasDirectional, report);
            ApplyReflections(publication);

            Session.Check(_context.scene);
#if GLIM_LIGHT_VOLUMES_PACKAGE || LIGHT_VOLUMES_3
            CreateLightVolumeTextures(_context, _context.outputDir, publication);
#endif
#if GLIM_APV
            AdaptiveProbeVolumeBake.Complete(_bakeProbesResults);
#endif
            finishPublication = () =>
            {
                Session.Check(_context.scene);
                AssetDatabase.SaveAssetIfDirty(Lightmapping.lightingDataAsset);
                report.ownership = BakeOwnership.Record(_context.scene, _context.outputDir, maps);
                report.auxiliary = BakeOutputGuard.RecordAuxiliary(_context);
                report.bakeTime = Time.realtimeSinceStartupAsDouble - _bakeStartTime;
                report.finishedAt = DateTime.Now.ToString("o");
                SaveReport(_context.scene.path, report);
                publication.Commit();
            };
            return true;
        }

        static LightmapData[] LoadMaps(BakeReport report, bool directional, bool shadowMask)
        {
            Texture2D Load(string name)
            {
                var path = Path.Combine(_context.outputDir, name);
                var asset = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                report.lightmapMemoryBytes += GetCompressedTextureBytes(asset);
                report.lightmapBytes += new FileInfo(path).Length;
                return asset;
            }

            var maps = new LightmapData[report.lightmapCount];
            for (int i = 0; i < maps.Length; ++i)
            {
                var map = maps[i] = new LightmapData();
                if (_context.groups[i].settings.discard) continue;
                map.lightmapColor = Load(BakePublication.Diffuse(i));
                if (_context.ao.export) Load(BakePublication.AO(i));
                if (directional) map.lightmapDir = Load(BakePublication.Directional(i));
                if (shadowMask) map.shadowMask = Load(BakePublication.Mask(i));
            }
            return maps;
        }

        static void ApplyLightingData(BakePublication publication, LightmapData[] maps,
            bool directional, BakeReport report)
        {
            using var lda = new SerializedObject(_context.storage);
            LightingData.InspectorModeObject.SetValue(lda, InspectorMode.DebugInternal);

            Debug.Assert(_context.storage != null);

            var lightmapsProp = lda.FindProperty("m_Lightmaps");
            Debug.Assert(lightmapsProp != null);

            lightmapsProp.arraySize = maps.Length;
            for (int i = 0; i < maps.Length; i++)
            {
                var element = lightmapsProp.GetArrayElementAtIndex(i);

                element.FindPropertyRelative("m_Lightmap").objectReferenceValue = maps[i].lightmapColor;
                element.FindPropertyRelative("m_DirLightmap").objectReferenceValue = maps[i].lightmapDir;
                element.FindPropertyRelative("m_ShadowMask").objectReferenceValue = maps[i].shadowMask;
            }

            var mode = directional ? LightmapsMode.CombinedDirectional : LightmapsMode.NonDirectional;
            lda.FindProperty("m_LightmapsMode").intValue = (int)mode;
            ApplyProbes(lda);
            lda.ApplyModifiedPropertiesWithoutUndo();

            Session.Check(_context.scene);
            string destPath = publication.ImportData(_context.storage);
            var asset = AssetDatabase.LoadAssetAtPath<LightingDataAsset>(destPath);
            using var imported = new SerializedObject(asset);
            imported.FindProperty("m_Name").stringValue = "LightingData";
            imported.ApplyModifiedPropertiesWithoutUndo();
            Lightmapping.lightingDataAsset = asset;
            EditorSceneManager.MarkSceneDirty(_context.scene);
            LightmapSettings.lightmaps = maps;
            LightmapSettings.lightmapsMode = mode;
            report.lightingDataBytes = new FileInfo(destPath).Length;
        }

        static void ApplyReflections(BakePublication publication)
        {
#if XATLAS_LIGHTMAP_INCLUDED
            var packers = GameObject.FindObjectsOfType<z3y.XatlasLightmapPacker>();
            foreach (var packer in packers)
            {
                packer.OnValidate();
            }
#endif

            if (_context.bakeReflectionProbes)
            {
                publication.RenderReflections(() => GlimLightmapperEditor.RenderProbes(
                    _context.scene, _context.probeScale, _context.reflectionProbesSpecular));
            }

            using var lda = new SerializedObject(Lightmapping.lightingDataAsset);
            LightingData.InspectorModeObject.SetValue(lda, InspectorMode.DebugInternal);
            var skyboxReflectionProp = lda.FindProperty("m_BakedReflectionProbeCubemaps");
            if (skyboxReflectionProp != null)
            {
                skyboxReflectionProp.arraySize += 1;
                skyboxReflectionProp.GetArrayElementAtIndex(skyboxReflectionProp.arraySize - 1).objectReferenceValue =
                    AssetDatabase.LoadAssetAtPath<Cubemap>(_context.skyboxReflectionPath);
                lda.ApplyModifiedPropertiesWithoutUndo();

                Lightmapping.lightingDataAsset = (LightingDataAsset)lda.targetObject;
                EditorSceneManager.MarkSceneDirty(_context.scene);
            }
        }

        static readonly MethodInfo StorageMemorySize = ResolveStorageMemorySize();

        static MethodInfo ResolveStorageMemorySize()
        {
            var type = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("UnityEditor.TextureUtil", false))
                .FirstOrDefault(t => t != null);

            return type?.GetMethod("GetStorageMemorySizeLong",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        }

        static long GetCompressedTextureBytes(Texture2D texture)
        {
            if (texture == null || StorageMemorySize == null)
            {
                return 0;
            }

            return (long)StorageMemorySize.Invoke(null, new object[] { texture });
        }
    }
}
