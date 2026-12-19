// SPDX-License-Identifier: BSD-3-Clause
// Copyright (c) 2026, Pema Malling
// Adapted parts of the code for editing the LightingData asset
// https://github.com/pema99/GITweaks/blob/master/Editor/GITweaksLightingDataAssetEditor.cs

using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEditor.SceneManagement;

namespace Glim
{
    public class LightingData
    {
        public const string TempScenePath = "Packages/io.github.z3y.glim/Editor/Scene/Temp.unity";

        public static System.Reflection.PropertyInfo InspectorModeObject =
                    typeof(SerializedObject).GetProperty("inspectorMode", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        public struct SerializedObjectID : System.IEquatable<SerializedObjectID>
        {
            public long MainLFID; // If prefab, LFID in MeshRenderer in prefab stage, else LFID of object
            public long PrefabLFID; // If prefab, LFID of "Prefab instance" object, points to prefab

            public SerializedObjectID(long main, long prefab)
            {
                MainLFID = main;
                PrefabLFID = prefab;
            }

            public bool Equals(SerializedObjectID other) => other.MainLFID == MainLFID && other.PrefabLFID == PrefabLFID;
            public override bool Equals(object obj) => obj is SerializedObjectID id && Equals(id);
            public static bool operator ==(SerializedObjectID a, SerializedObjectID b) => a.Equals(b);
            public static bool operator !=(SerializedObjectID a, SerializedObjectID b) => !(a == b);
            public override int GetHashCode() => System.HashCode.Combine(MainLFID, PrefabLFID);
        }

        public static SerializedObjectID ObjectToSOI(Object obj)
        {
            using var mainSO = new SerializedObject(obj);
            InspectorModeObject.SetValue(mainSO, InspectorMode.DebugInternal);
            long lfid = mainSO.FindProperty("m_LocalIdentfierInFile").longValue;

            var prefabInstance = mainSO.FindProperty("m_PrefabInstance");
            if (prefabInstance.objectReferenceValue != null)
            {
                using var prefabInstanceSO = new SerializedObject(prefabInstance.objectReferenceValue);
                InspectorModeObject.SetValue(prefabInstanceSO, InspectorMode.DebugInternal);

                using var correspondingSO = new SerializedObject(mainSO.FindProperty("m_CorrespondingSourceObject").objectReferenceValue);
                InspectorModeObject.SetValue(correspondingSO, InspectorMode.DebugInternal);

                long sourceLFID = correspondingSO.FindProperty("m_LocalIdentfierInFile").longValue;
                long prefabLFID = prefabInstanceSO.FindProperty("m_LocalIdentfierInFile").longValue;

                return new SerializedObjectID(sourceLFID, prefabLFID);
            }
            else
            {
                return new SerializedObjectID(lfid, 0);
            }
        }

        // [MenuItem("Test/ZeroL2Coefficients")]
        public static void ZeroL2Coefficients()
        {
            var lightingDataAsset = Lightmapping.lightingDataAsset;
            using var lda = new SerializedObject(lightingDataAsset);
            InspectorModeObject.SetValue(lda, InspectorMode.DebugInternal);

            var lightProbesRef = lda.FindProperty("m_LightProbes").objectReferenceValue;
            using var probesSo = new SerializedObject(lightProbesRef);
            InspectorModeObject.SetValue(probesSo, InspectorMode.DebugInternal);

            var bakedCoeff = probesSo.FindProperty("m_BakedCoefficients");

            for (int i = 0; i < bakedCoeff.arraySize; i++)
            {
                SerializedProperty prop = bakedCoeff.GetArrayElementAtIndex(i);
                Debug.Log($"Probe {i}:");

                prop.Next(true);

                for (int j = 0; j < 27; j++)
                {
                    // L2 starts at coefficient 4 for each color channel
                    // RGB blocks:
                    // 0-8   = R
                    // 9-17  = G
                    // 18-26 = B

                    int channelCoeff = j % 9;

                    if (channelCoeff >= 4)
                    {
                        prop.floatValue = 0f;
                    }
                    else
                    {
                        Debug.Log($" [{j}] = {prop.floatValue}");
                    }

                    prop.Next(false);
                }
            }

            probesSo.ApplyModifiedPropertiesWithoutUndo();
            Lightmapping.lightingDataAsset = lightingDataAsset;
        }

        internal static LightingDataAsset CreateAsset(Scene targetScene, BakeSession job)
        {
            BakeSession.Guard(targetScene);
            bool saved = EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo();

            // The temporary lighting scene below closes the target and opens it from disk.
            // Choosing "Don't Save" must not discard edits or bake the previous light poses.
            if (!saved || targetScene.isDirty)
            {
                if (saved) Debug.LogWarning("场景仍有未保存的改动，已取消烘焙。请先保存场景，确保烘焙使用当前灯位。");
                throw new System.OperationCanceledException();
            }

            BakeSession.Guard(targetScene);
            if (targetScene.path != job.ScenePath ||
                string.IsNullOrEmpty(AssetDatabase.CreateFolder("Assets", Path.GetFileName(job.TempDir))) ||
                !AssetDatabase.CopyAsset(TempScenePath, job.TempScene))
                throw new IOException("无法为本次烘焙准备独立的工作场景。");

            var tempScene = EditorSceneManager.OpenScene(job.TempScene, OpenSceneMode.Additive);
            try
            {
                if (!tempScene.isLoaded || !SceneManager.SetActiveScene(tempScene))
                    throw new IOException("无法打开烘焙工作场景。");
                foreach (var root in targetScene.GetRootGameObjects())
                foreach (var probe in root.GetComponentsInChildren<LightProbeGroup>(false))
                {
                    if (!probe.isActiveAndEnabled) continue;
                    var copy = new GameObject("Copy_" + probe.gameObject.name);
                    copy.transform.SetPositionAndRotation(probe.transform.position, probe.transform.rotation);
                    copy.transform.localScale = probe.transform.lossyScale;
                    copy.AddComponent<LightProbeGroup>().probePositions = probe.probePositions;
                }
                if (targetScene.isDirty || !EditorSceneManager.SaveScene(tempScene) ||
                    !EditorSceneManager.CloseScene(targetScene, true) ||
                    SceneManager.sceneCount != 1 || SceneManager.GetActiveScene() != tempScene ||
                    !Lightmapping.Bake())
                    throw new IOException("临时光照数据生成失败。");
            }
            finally
            {
                // Never use OpenSceneMode.Single here. Other scenes may have
                // been opened by editor callbacks while Unity was baking.
                try
                {
                    targetScene = SceneManager.GetSceneByPath(job.ScenePath);
                    if (!targetScene.isLoaded)
                        targetScene = EditorSceneManager.OpenScene(job.ScenePath, OpenSceneMode.Additive);
                    if (!SceneManager.SetActiveScene(targetScene))
                        throw new IOException("无法恢复原场景 " + job.ScenePath);
                }
                finally
                {
                    if (tempScene.isLoaded && SceneManager.sceneCount > 1)
                        EditorSceneManager.CloseScene(tempScene, true);
                }
            }
            job.Attach(targetScene);
            var lightingDataAsset = AssetDatabase.LoadAssetAtPath<LightingDataAsset>(job.TempData);
            if (!lightingDataAsset) throw new IOException("Unity 没有生成光照数据。");
            using var lda = new SerializedObject(lightingDataAsset);
            InspectorModeObject.SetValue(lda, InspectorMode.DebugInternal);

            var sceneAsset = AssetDatabase.LoadAssetAtPath<SceneAsset>(targetScene.path);

            var sceneProp = lda.FindProperty("m_Scene");
            Debug.Assert(sceneProp != null);
            sceneProp.objectReferenceValue = sceneAsset;
            lda.ApplyModifiedPropertiesWithoutUndo();

            return lightingDataAsset;
        }
    }
}
