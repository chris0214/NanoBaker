// Copyright 2026 克里斯提亚娜. Disposable project only, outside the package.
using System;
using System.IO;
using System.Collections;
using System.Reflection;
using System.Linq;
using Glim;
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;
using Object = UnityEngine.Object;

public static class StandaloneCheck
{
    static readonly MethodInfo Paint = typeof(EditorWindow).GetMethod("RepaintImmediately",
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    static SceneView view;
    static string id, shot;
    static IEnumerator task;
    static double deadline;

    public static void Run()
    {
        id = Environment.GetEnvironmentVariable("NANO_CASE");
        Require(Application.isBatchMode && File.Exists(".standalone-check") &&
            System.Text.RegularExpressions.Regex.IsMatch(id, @"^[A-Za-z0-9]+$") &&
            !File.Exists("Assets/" + id + ".unity") && !Directory.Exists(id), "fresh isolated case required");
        Directory.CreateDirectory(id);
        deadline = EditorApplication.timeSinceStartup + 160;
        task = Steps();
        EditorApplication.update += Tick;
    }

    static void Tick()
    {
        try
        {
            Require(EditorApplication.timeSinceStartup < deadline, $"timeout {RayStudio.Presented} {RayStudio.Mode} {ScenePreview.MaterialStatus} {RayStudio.FilterError}");
            if (task.MoveNext()) return;
            EditorApplication.update -= Tick;
            Debug.Log("PLUGIN PASS " + id);
            EditorApplication.Exit(0);
        }
        catch (Exception e)
        {
            EditorApplication.update -= Tick;
            Debug.LogException(e);
            EditorApplication.Exit(2);
        }
    }

    static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    static MeshRenderer Shape(string name, PrimitiveType shape, Vector3 pos, Vector3 size, Color tint, float metallic = 0)
    {
        var go = GameObject.CreatePrimitive(shape);
        go.name = name;
        go.transform.position = pos;
        go.transform.localScale = size;
        GameObjectUtility.SetStaticEditorFlags(go, StaticEditorFlags.ContributeGI | StaticEditorFlags.ReflectionProbeStatic);
        var r = go.GetComponent<MeshRenderer>();
        r.receiveGI = ReceiveGI.Lightmaps;
        var m = new Material(Shader.Find("Standard")) { color = tint };
        m.SetFloat("_Metallic", metallic);
        m.SetFloat("_Glossiness", .91f);
        AssetDatabase.CreateAsset(m, "Assets/" + id + "/" + name + ".mat");
        r.sharedMaterial = m;
        return r;
    }

    static void Capture(Camera cam)
    {
        if (shot == null || cam != view.camera || ShaderUtil.anythingCompiling) return;
        var old = RenderTexture.active;
        var rt = cam.targetTexture ? cam.targetTexture : old;
        if (!rt) return;
        var raw = new Texture2D(rt.width, rt.height, TextureFormat.RGBAHalf, false, true);
        var png = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
        try
        {
            RenderTexture.active = rt;
            raw.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0, false);
            var px = raw.GetPixels();
            if (!rt.sRGB) for (int i = 0; i < px.Length; i++) px[i] = px[i].gamma;
            png.SetPixels(px);
            png.Apply();
            File.WriteAllBytes(id + "/" + shot + ".png", png.EncodeToPNG());
            shot = null;
        }
        finally
        {
            RenderTexture.active = old;
            Object.DestroyImmediate(raw);
            Object.DestroyImmediate(png);
        }
    }

    static void Draw()
    {
        view.Repaint();
        Paint.Invoke(view, null);
    }

    static IEnumerator Steps()
    {
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        Require(EditorSceneManager.SaveScene(scene, "Assets/" + id + ".unity"), "save");
        GlimLightmapper.CreateLightmapBaker();
        var b = Selection.activeGameObject.GetComponent<GlimLightmapper>();
        Require(b && b.group && b.CompareTag("EditorOnly"), "menu");
        b.group.resolution = Glim.Resolution._256;
        b.bounces = 2;
        b.directLightSamples = b.directEmissionSamples = b.indirectSamples = 32;
        b.bakeReflectionProbes = false;
        b.hardwareRayTracing = true;
        EditorUtility.SetDirty(b.group);
        Shape("Floor", PrimitiveType.Cube, new Vector3(0,-.05f,0), new Vector3(6,.1f,6), Color.white);
        Shape("Wall", PrimitiveType.Cube, new Vector3(0,1.5f,2), new Vector3(6,3,.1f), new Color(.4f,.6f,.9f));
        Shape("Brick", PrimitiveType.Cube, new Vector3(-1,.5f,0), new Vector3(.6f,1,.6f), new Color(.94f,.26f,.11f));
        var r = Shape("Metal", PrimitiveType.Sphere, new Vector3(.25f,.64f,0), Vector3.one*1.28f, Color.white, 1);
        var source = r.sharedMaterial;
        var lamp = new GameObject("Point").AddComponent<Light>();
        lamp.transform.position = new Vector3(-.6f,2,-1);
        lamp.type = LightType.Point;
        lamp.lightmapBakeType = LightmapBakeType.Baked;
        lamp.range = 6;
        lamp.intensity = 2;
        lamp.shadows = LightShadows.Soft;
        AssetDatabase.SaveAssets();
        Require(EditorSceneManager.SaveScene(scene) && LightmapSettings.lightmaps.Length == 0, "no initial bake");
        view = EditorWindow.GetWindow<SceneView>();
        view.position = new Rect(8,8,870,640);
        view.Focus();
        view.sceneLighting = true;
        view.drawGizmos = false;
        view.orthographic = false;
        view.LookAtDirect(new Vector3(-.15f,.62f,0), Quaternion.Euler(17,-8,0), 1.55f);
        Selection.activeObject = null;
        for (int i = 0; i < 10; i++) { Draw(); yield return null; }
        ScenePreview.Samples = 32;
        Camera.onPostRender += Capture;
        Require(!RayStudio.CanRR && !RayStudio.CudaOidn, "optional backends present");
        var previewShader = Shader.Find("Hidden/Glim/PreviewStandard");
        Require(previewShader && previewShader.isSupported && !ShaderUtil.ShaderHasError(previewShader), "preview shader");
        Debug.Log($"STANDARD shader supported={previewShader.isSupported} passes={previewShader.passCount}");
        GlimLightmapperEditor.StartPreview(b);
        Debug.Log("PLUGIN begin " + ScenePreview.MaterialStatus);
        while (!RayStudio.Active || RayStudio.Presented != 32 || !RayStudio.OidnReady || CpuPreview.Filtered != 32)
        {
            Require(Bake.IsPreviewing && string.IsNullOrEmpty(RayStudio.FilterError), "preview " + RayStudio.FilterError);
            Draw();
            yield return null;
        }
        Require(MetalScreen.Ready && MetalScreen.Count > 0, "missing metal buffer");
        int pixels = MetalScreen.Image.GetPixels32().Count(p => p.a > 0);
        Require(pixels > 100, "empty reflection mask");
        Debug.Log($"STANDARD cpu={CpuPreview.Filtered} metal={pixels} generation={RayStudio.Generation}");
        ulong first = RayStudio.Generation;
        view.LookAtDirect(new Vector3(-.05f,.6f,0), Quaternion.Euler(17,12,0), 1.55f);
        while (RayStudio.Generation == first) { Draw(); yield return null; }
        Require(!RayStudio.OidnReady, "stale CPU result after camera motion");
        while (RayStudio.Presented != 32 || !RayStudio.OidnReady || CpuPreview.Filtered != 32) { Draw(); yield return null; }
        Debug.Log($"STANDARD camera invalidated old result and reached {CpuPreview.Filtered}");
        foreach (int mode in new[] {4,1,3,5})
        {
            RayStudio.SetMode(mode);
            for (int i = 0; i < 6; i++) { Draw(); yield return null; }
            if (mode == 4 || mode == 5) Require(RayStudio.OidnReady, "OIDN");
            Require(r.sharedMaterial == source && LightmapSettings.lightmaps.Length == 0, "restore materials");
            shot = "mode" + mode;
            while (shot != null) { Draw(); yield return null; }
        }
        RayStudio.SetMode(2);
        Require(RayStudio.Selected == RayStudio.AutoMode && RayStudio.Mode != 2, "missing DLSS mode");
        Debug.Log("STANDARD no DLSS entry point");
        Camera.onPostRender -= Capture;
        GlimLightmapperEditor.RequestBake(b);
        while (GlimLightmapperEditor.Waiting || Bake.IsPreviewing || Bake.IsBaking) yield return null;
        // Creating the first LightingData asset can reload the target scene.
        scene = EditorSceneManager.GetActiveScene();
        Require(scene.path == "Assets/" + id + ".unity", "wrong scene");
        r = GameObject.Find("Metal").GetComponent<MeshRenderer>();
        Require(!RayStudio.Active && !MetalScreen.Image && r.sharedMaterial == source, "stop");
        Require(LightmapSettings.lightmaps.Length == 1 && LightmapSettings.lightmaps[0].lightmapColor &&
            r.lightmapIndex == 0 && EditorSceneManager.SaveScene(scene), "bake output");
        Debug.Log("PLUGIN bake " + AssetDatabase.GetAssetPath(LightmapSettings.lightmaps[0].lightmapColor));
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        EditorSceneManager.OpenScene("Assets/" + id + ".unity");
        Require(LightmapSettings.lightmaps.Length == 1 && LightmapSettings.lightmaps[0].lightmapColor &&
            GameObject.Find("Metal").GetComponent<MeshRenderer>().sharedMaterial == source, "reload");
    }
}
