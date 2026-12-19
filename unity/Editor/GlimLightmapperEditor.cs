using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Glim
{
    [CustomEditor(typeof(GlimLightmapper))]
    public class GlimLightmapperEditor : Editor
    {
        // Both Inspector and Scene view use the same launch path. Preview releases
        // its native renderer asynchronously, so wait for it before starting a bake.
        static GlimLightmapper queued;
        static BakeQuality queuedQuality;
        static bool waiting;
        internal static bool Waiting => waiting;
        internal static event Action<GlimLightmapper> BeforeBake;
        internal static bool AutoPreview;
        static GlimLightmapper autoTarget;

        internal static void RequestBake(GlimLightmapper baker)
        {
            if (baker) RequestBake(baker, baker.bakeQuality);
        }

        internal static void RequestBake(GlimLightmapper baker, bool fineBake) =>
            RequestBake(baker, fineBake ? BakeQuality.High : BakeQuality.Scene);

        internal static void RequestBake(GlimLightmapper baker, BakeQuality quality)
        {
            if (!Valid(baker) || waiting || Bake.IsBaking) return;
            autoTarget = null;
            queued = baker;
            queuedQuality = quality;
            waiting = true;
            if (Bake.IsPreviewing) ScenePreview.Stop();
            EditorApplication.update += StartWhenIdle;
        }

        static bool Valid(GlimLightmapper baker) => baker && !EditorApplication.isPlayingOrWillChangePlaymode &&
            baker.gameObject.scene == SceneManager.GetActiveScene() && !PrefabStageUtility.GetCurrentPrefabStage();

        internal static void CancelQueue()
        {
            EditorApplication.update -= StartWhenIdle;
            queued = null;
            waiting = false;
            Bake.LastStatus = "已取消排队。";
        }

        static void StartWhenIdle()
        {
            if (Bake.IsPreviewing && Valid(queued)) return;
            EditorApplication.update -= StartWhenIdle;
            var baker = queued;
            var quality = queuedQuality;
            queued = null;
            queuedQuality = BakeQuality.Scene;
            waiting = false;
            if (!Valid(baker) || Bake.IsBaking || Bake.IsPreviewing) return;
            if (!BakeCheckGUI.Confirm(baker.gameObject.scene, baker, quality)) return;
            BeforeBake?.Invoke(baker);
            if (Valid(baker)) Launch(baker, false, quality);
        }

        internal static void PreviewEdited(GlimLightmapper baker)
        {
            SceneView.RepaintAll();
            if (!AutoPreview || Bake.IsPreviewing || Bake.IsBaking || waiting || !Valid(baker)) return;
            autoTarget = baker;
            EditorApplication.delayCall -= StartAfterEdit;
            EditorApplication.delayCall += StartAfterEdit;
        }

        static void StartAfterEdit()
        {
            var baker = autoTarget;
            autoTarget = null;
            if (AutoPreview && Valid(baker)) StartPreview(baker);
        }

        internal static void StartPreview(GlimLightmapper lightmapper)
        {
            if (!Valid(lightmapper) || waiting || Bake.IsBaking || Bake.IsPreviewing) return;
            autoTarget = null;
            Launch(lightmapper, true);
        }

        static void Launch(GlimLightmapper b, bool preview, BakeQuality quality = BakeQuality.Scene)
        {
            var plan = new BakePlan(b, quality);
            var view = SceneView.lastActiveSceneView;
            if (preview && (!view || !view.camera))
            {
                Debug.LogWarning("Glim 请先打开场景视图，再启动光追预览。");
                return;
            }
            var settings = preview ? new Bindings.LightmapSettings(
                ScenePreview.InitialWidth, ScenePreview.InitialHeight, false, false, false, false)
                : new Bindings.LightmapSettings();
            var ao = new SurfaceAO(b, preview);
            Bake.Start(b, new Bindings.GlimConfig(
                Bindings.CoordinateSystem.Unity,
                preview ? ScenePreview.Samples : plan.direct,
                preview ? ScenePreview.Samples : b.directEmissionSamples,
                preview ? ScenePreview.Samples : plan.indirect,
                preview ? ScenePreview.EffectiveBounces(b) : b.bounces,
                preview, b.hardwareRayTracing, preview ? ScenePreview.ThrottleMs : 0,
                settings,
                preview ? view.camera.transform.position : Vector3.zero,
                preview ? view.camera.transform.forward : Vector3.zero,
                b.lightProbeSamples, b.lightFalloff, b.lightTree, b.lightmapMode,
                SkyboxCapture.AmbientIntensity, b.indirectMultiplier,
                b.lightProbeDeringing && b.deringingIntensity > 0 ? Mathf.Lerp(8f, 2f, b.deringingIntensity) : 0f,
                b.emissiveMultiplier, ao.strength, ao.radius,
                b.coverageMaxSamples, b.coverageMinThreshold, b.antiAliasing, b.leakDetection), quality);
        }

        readonly GlimSettingsGUI panel = new();
        void OnDisable() => panel.Dispose();
        public override bool RequiresConstantRepaint() => Bake.IsBaking || waiting || Bake.IsPreviewing;
        public override void OnInspectorGUI()
        {
            if (!(target is GlimLightmapper baker)) return;
            panel.Draw(serializedObject, baker);
        }

        internal static bool ClearLighting(GlimLightmapper lightmapper)
        {
            if (!Valid(lightmapper) || waiting || Bake.IsBaking || Bake.IsPreviewing) return false;
            return BakeOwnership.Clear(lightmapper.gameObject.scene);
        }

        // Bake.cs appends Glim's sky after the per-probe textures. Baking only
        // reflections after adding probes can append the new maps after that sky.
        // On scene reload Unity pairs the first N maps with N probe IDs, in order.
        static void RestoreSkyboxOrder()
        {
            var data = Lightmapping.lightingDataAsset;
            if (!data) return;
            using var asset = new SerializedObject(data);
            LightingData.InspectorModeObject.SetValue(asset, InspectorMode.DebugInternal);
            var ids = asset.FindProperty("m_BakedReflectionProbes");
            var maps = asset.FindProperty("m_BakedReflectionProbeCubemaps");
            if (ids == null || maps == null || maps.arraySize != ids.arraySize + 1) return;

            // Only move our own, uniquely identifiable sky. Preserve Unity's
            // original order for every probe, including those in prefabs.
            string directory = System.IO.Path.GetDirectoryName(AssetDatabase.GetAssetPath(data));
            if (string.IsNullOrEmpty(directory)) return;
            var sky = AssetDatabase.LoadAssetAtPath<Cubemap>(directory.Replace('\\','/') + "/SkyboxReflection.exr");
            if (!sky) return;
            int slot = -1;
            for (int i = 0; i < maps.arraySize; i++)
            {
                if (maps.GetArrayElementAtIndex(i).objectReferenceValue != sky) continue;
                if (slot >= 0) return;
                slot = i;
            }
            if (slot < 0 || slot == ids.arraySize) return;
            maps.MoveArrayElement(slot, ids.arraySize);
            asset.ApplyModifiedPropertiesWithoutUndo();
            Lightmapping.lightingDataAsset = data;
            AssetDatabase.SaveAssetIfDirty(data);
        }

        internal static int ProbeSize(int size, int supersampling)
        {
            if (supersampling <= 1) return size;
            int factor = supersampling >= 4 && size <= 256 ? 4 : 2;
            return Math.Max(size, Math.Min(2048, size * factor));
        }

        public static void BakeAllReflectionProbesSnapshots(Scene scene, int supersampling, bool specularProbes)
        {
            if (Lightmapping.lightingDataAsset == null)
            {
                Debug.LogError("请先烘焙光照贴图，再单独烘焙反射。");
                return;
            }

            if (Bake.IsPreviewing || Bake.IsBaking || waiting) return;
            try
            {
                BakeSession.Guard(scene);
                if (!BakeCheckGUI.Confirm(scene)) return;
                BakeOwnership.CheckOutput(scene, probeOnly: true);
                if (!BakeOutputGuard.AllowReflections(scene)) return;
                using var change = new BakePublication(scene);
                change.Track("LightingData.asset");
                change.Track("bakeReport.json");
                change.RenderReflections(() => RenderProbes(scene, supersampling, specularProbes));
                AssetDatabase.SaveAssetIfDirty(Lightmapping.lightingDataAsset);
                BakeOutputGuard.RecordReflections(scene);
                change.Commit();
                Bake.LastStatus = "反射探针已更新。";
            }
            catch (Exception issue)
            {
                Bake.LastStatus = "反射探针未更新，请查看控制台。";
                Debug.LogError("Glim " + issue);
            }
        }

        internal static void RenderProbes(Scene scene, int supersampling, bool specularProbes)
        {
            var root = scene.GetRootGameObjects();

            var probes = root.SelectMany(x => x.GetComponentsInChildren<ReflectionProbe>(false)).ToArray();

            var speculars = new List<GameObject>();
            var sizes = probes.Select(p => p.resolution).ToArray();
            try
            {
                if (specularProbes)
                {
                    var lights = root.SelectMany(x => x.GetComponentsInChildren<Light>(true))
                        .Where(l => l.enabled && l.gameObject.activeInHierarchy)
                        .Distinct()
                        .ToArray();

                    var lightMeshMat = AssetDatabase.LoadAssetAtPath<Material>("Packages/io.github.z3y.glim/Editor/LightMesh.mat");

                    foreach (var l in lights)
                    {
                        GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                        go.name = "Light Mesh";
                        speculars.Add(go);

                        go.transform.position = l.transform.position;
                        go.transform.forward = l.transform.forward;

                        GameObjectUtility.SetStaticEditorFlags(go, StaticEditorFlags.ReflectionProbeStatic);

                        var mr = go.GetComponent<MeshRenderer>();
                        mr.sharedMaterial = lightMeshMat;

                        var mpb = new MaterialPropertyBlock();

                        mpb.SetColor("_LightColor", l.color);//todo temperature
                        mpb.SetFloat("_LightIntensity", l.intensity);

#if UNITY_6000_6_OR_NEWER
                        float r = Mathf.Max(l.shapeRadius, 0.002f) * 2.0f;
#else
                        float r = Mathf.Max(l.shadowRadius, 0.002f) * 2.0f;
#endif

                        if (l.type == LightType.Point)
                        {
                            mpb.SetInt("_LightType", 0);
                            go.transform.localScale = new Vector3(r, r, r);
                        }
                        else if (l.type == LightType.Spot)
                        {
                            mpb.SetInt("_LightType", 1);
                            mpb.SetFloat("_LightSpotAngle", l.spotAngle);
                            go.transform.localScale = new Vector3(r, r, r);
                        }
                        else if (l.type == LightType.Directional)
                        {
                            mpb.SetInt("_LightType", 2);
                            mpb.SetFloat("_LightDirectionalAngle", l.shadowAngle);
                            go.transform.localScale = new Vector3(999, 999, 999); // todo this needs to be visible from all reflection probes and still not get culled
                        }
                        else if (l.type == LightType.Rectangle)
                        {
                            mpb.SetInt("_LightType", 3);
                            go.transform.localScale = new Vector3(l.areaSize.x, l.areaSize.y, 0.01f);
                        }

                        mr.SetPropertyBlock(mpb);
                    }
                }

                if (supersampling > 1)
                {
                    for (int i = 0; i < probes.Length; ++i)
                    {
                        // Bound temporary cubemap memory on high-resolution probes.
                        probes[i].resolution = ProbeSize(sizes[i], supersampling);
                    }
                }
                MethodInfo bakeMethod = typeof(Lightmapping).GetMethod(
                    "BakeAllReflectionProbesSnapshots",
                    BindingFlags.Static | BindingFlags.NonPublic
                );
                if (!(bool)bakeMethod.Invoke(null, null))
                    throw new InvalidOperationException("反射探针烘焙失败。");
                RestoreSkyboxOrder();
            }
            finally
            {
                // Restore the scene even when Unity clamps a size or an import fails.
                foreach (var go in speculars) DestroyImmediate(go);
                if (supersampling > 1)
                    for (int i = 0; i < probes.Length; ++i)
                        if (probes[i]) probes[i].resolution = sizes[i];
            }
            if (supersampling > 1)
            {
                foreach (var probe in probes)
                {
                    if (!probe || !probe.bakedTexture) continue;
                    var path = AssetDatabase.GetAssetPath(probe.bakedTexture);
                    if (!path.StartsWith(System.IO.Path.ChangeExtension(scene.path, null) + "/ReflectionProbe-", StringComparison.Ordinal) ||
                        !BakeHistory.Known(System.IO.Path.GetFileName(path)) || AssetImporter.GetAtPath(path) is not TextureImporter importer) continue;
                    importer.maxTextureSize = probe.resolution;
                    importer.SaveAndReimport();
                }
            }
        }
    }
}
