using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace Glim
{
    [Serializable]
    public class BakeReport
    {
        public BakeOwnership ownership;
        public BakeOwnership auxiliary;
        public double bakeTime;
        public string finishedAt;
        public int lightmapCount;
        public long lightmapBytes;
        public long lightmapMemoryBytes;
        public long lightingDataBytes;
        public int probeCount;
    }

    public partial class Bake
    {
        static List<Bindings.SHProbe> _bakeProbesResults = new();
        static volatile bool _isComplete = false;
        static volatile bool _running = false;
        static int _progressID = -1;
        static volatile string _nativeFailure;
        static BakeContext _context = null;
        internal static BakeSession Session { get; private set; }
        static Thread _worker;

        static Bake()
        {
            AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
            EditorApplication.quitting += Shutdown;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.ExitingEditMode) Shutdown();
            };
        }

        internal static void Shutdown()
        {
            if (GlimLightmapperEditor.Waiting) GlimLightmapperEditor.CancelQueue();
            if (!_running) return;
            _cancelRequested = true;
            bool preview = _isPreview;
            if (preview) ScenePreview.Stop();
            Bindings.app_request_cancel();
            // Never unload a delegate or a texture while native code owns it.
            _worker?.Join();
            ResetBake(Progress.Status.Canceled);
            if (preview) ScenePreview.End();
        }

        static volatile float _progress = 0f;
        static volatile string _bakeMessage = "";
        public static StringBuilder bakeMessages = new();
        static volatile bool _isPreview = false;
        static volatile bool _cancelRequested = false;

        public static bool IsBaking => _running && !_isPreview;
        public static bool IsPreviewing => _running && _isPreview;
        public static bool IsCancelling => _cancelRequested && _running;
        public static float BakeProgress => _progress;
        public static string BakeMessage => _bakeMessage;

        public static void Cancel()
        {
            if (GlimLightmapperEditor.Waiting) GlimLightmapperEditor.CancelQueue();
            if (!_running || _isPreview || _cancelRequested)
            {
                return;
            }
            _cancelRequested = true;
            if (!_isComplete) Bindings.app_request_cancel();
        }

        public static void StopPreview()
        {
            if (_running && _isPreview)
            {
                _cancelRequested = true;
                Bindings.app_request_cancel();
            }
        }

        [AOT.MonoPInvokeCallback(typeof(Bindings.ReadbackProbesCallback))]
        public static void OnReadbackLightprobes(Bindings.LightprobesReadbackData data)
        {
            bakeMessages.AppendLine($"Received Probes {data.probes_count}");
            var probes = data.GetProbes();

            _bakeProbesResults.AddRange(probes);
        }

        [AOT.MonoPInvokeCallback(typeof(Bindings.LogCallback))]
        public static void OnLogCalback(Bindings.LogData data)
        {
            if (data.ty == 2) // progress
            {
                _progress = data.progress;
            }

            if (data.ty == 0) // info
            {
                _bakeMessage = data.message.ToString();
                bakeMessages.AppendLine(_bakeMessage);
            }
            if (data.ty == 1) // error
            {
                // Do not unwind through a native callback. Hand the error to
                // the main thread and skip writeback of any partial result.
                _nativeFailure = data.message.ToString();
                _cancelRequested = true;
                Bindings.app_request_cancel();
            }
        }

        static double _bakeStartTime = 0.0;

        static string BakeReportPath(string scenePath)
        {
            var dir = Path.GetDirectoryName(scenePath);
            var sceneName = Path.GetFileNameWithoutExtension(scenePath);
            return Path.Combine(dir, sceneName, "bakeReport.json");
        }

        public static BakeReport LoadReport(string scenePath)
        {
            if (string.IsNullOrEmpty(scenePath))
            {
                return null;
            }

            var path = BakeReportPath(scenePath);
            if (!File.Exists(path)) return null;
            try { return JsonUtility.FromJson<BakeReport>(File.ReadAllText(path)); }
            catch (ArgumentException) { return null; } // A corrupt or foreign report grants no ownership.
        }

        public static int ReportVersion { get; private set; }

        internal static void InvalidateReport() => ReportVersion++;

        internal static void SaveReport(string scenePath, BakeReport report)
        {
            if (string.IsNullOrEmpty(scenePath))
            {
                return;
            }

            var path = BakeReportPath(scenePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + "~";
            try
            {
                File.WriteAllText(temp, JsonUtility.ToJson(report));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            ReportVersion++;
        }

        public static void PlayCompletionSound()
        {
            try
            {
                // Using reflection to play a sound in audio preview API since EditorApplication.Beep can be unreliable
                var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(
                    "Packages/io.github.z3y.glim/Editor/BakeComplete.wav");
                var playClip = typeof(AudioImporter).Assembly.GetType("UnityEditor.AudioUtil")
                    .GetMethod("PlayPreviewClip", BindingFlags.Public | BindingFlags.Static);
                playClip.Invoke(null, new object[] { clip, 0, false });
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Glim could not play the bake sound: {exception.GetBaseException().Message}");
            }
        }

        private static void PrintBakeLogs()
        {
            string logs = bakeMessages.ToString();
            if (!string.IsNullOrEmpty(logs))
            {
                Debug.Log("Bake Logs:\n" + logs);
            }
        }

        static void ResetBake(Progress.Status status = Progress.Status.Failed)
        {
            EditorApplication.update -= PollBakeComplete;
            _worker = null;
            var session = Session;
            Session = null;
            finishPublication = null;
            atlasReady = null;
            session?.Dispose();
            if (session?.RecoveryFailed == true)
                LastStatus = "自动恢复未完成，请查看控制台中的备份路径。";
#if GLIM_APV
            // no-op if the results were already handed to unity
            AdaptiveProbeVolumeBake.Cancel();
#endif
            _bakeProbesResults = new();
            _isComplete = false;
            _running = false;
            _context = null;
            _progress = 0f;
            _bakeMessage = "";
            _isPreview = false;
            _cancelRequested = false;
            _nativeFailure = null;
            if (_progressID != -1)
            {
                if (Progress.Exists(_progressID)) Progress.Finish(_progressID, status);
            }
            _progressID = -1;
            bakeMessages.Clear();
        }

        // Refocus the window for QoL
        static void RestoreSelection()
        {
            var baker = UnityEngine.Object.FindAnyObjectByType<GlimLightmapper>();

            if (baker != null)
            {
                Selection.activeGameObject = baker.gameObject;
            }
        }

        public static void Start(GlimLightmapper baker, Bindings.GlimConfig config, bool fineBake = false) =>
            Start(baker, config, fineBake ? BakeQuality.High : BakeQuality.Scene);

        internal static void Start(GlimLightmapper baker, Bindings.GlimConfig config, BakeQuality quality)
        {
            if (_running)
            {
                Debug.LogError("Bake or preview already running");
                return;
            }

            ResetBake();

            BakeContext ctx;
            try
            {
                if (!config.is_preview)
                {
                    LastStatus = null;
                    Session = new BakeSession(baker.gameObject.scene);
                }
                ctx = new BakeContext(baker, config);
                foreach (var mesh in ctx.sceneMesh)
                {
                    int count = mesh.vertices?.Length ?? 0;
                    if (count == 0 || mesh.normals?.Length != count || mesh.tangents?.Length != count ||
                        mesh.lightmapUVs?.Length != count || mesh.mainUVs?.Length != count ||
                        mesh.indices == null || mesh.indices.Length == 0 || mesh.indices.Length % 3 != 0)
                        throw new InvalidDataException("网格顶点、法线、切线或 UV 数据不完整，已停止本次渲染。");
                }
                // Use the exported copy only. Leave the scene and shared atlas presets intact.
                var plan = new BakePlan(baker, quality);
                ctx.reflectionProbesSuperSampling = plan.probeScale > 1;
                ctx.fourfold = plan.probeScale == 4;
                ctx.protectDetail = plan.protectDetail && !config.is_preview;
                if (plan.forceDenoise && !config.is_preview)
                {
                    foreach (var group in ctx.groups)
                    {
                        var s = group.settings;
                        if (!s.discard)
                            group.settings = new Bindings.LightmapSettings(s.width, s.height, s.dilate, true, s.fix_seams, s.discard);
                    }
                    string label = quality == BakeQuality.Final ? "精细定稿" : "高清烘焙";
                    string probes = ctx.bakeReflectionProbes ? "，反射探针超采样已开启" : "";
                    Debug.Log($"Glim {label}已启用贴图降噪{probes}。直射 {plan.direct} 次，间接 {plan.indirect} 次。");
                }
#if GLIM_LIGHT_VOLUMES_PACKAGE || LIGHT_VOLUMES_3
                if (!config.is_preview) AddLightProbeVolumes(ctx);
#endif
            }
            catch (InvalidOperationException issue) when (!config.is_preview && Session == null)
            {
                LastStatus = issue.Message;
                Debug.LogWarning("Glim " + issue.Message);
                return;
            }
            catch (OperationCanceledException)
            {
                LastStatus = "已取消准备，保留原烘焙。";
                ResetBake(Progress.Status.Canceled);
                return;
            }
            catch
            {
                if (!config.is_preview) LastStatus = "准备烘焙失败，保留原烘焙。";
                ResetBake();
                throw;
            }

            EditorApplication.update += PollBakeComplete;

#if GLIM_APV
            if (!config.is_preview)
            {
                // after the BakeContext, the lighting data asset is created with a regular unity bake in a temp scene
                AdaptiveProbeVolumeBake.AddProbes(ctx, ctx.lightProbeRadius);
            }
#endif

            _context = ctx;

            _running = true;
            _isPreview = config.is_preview;

            if (!config.is_preview)
            {
                _progressID = Progress.Start("", null, Progress.Options.None);
                Progress.RegisterCancelCallback(_progressID, () => { Cancel(); return true; });
                RestoreSelection();
            }
            else
            {
                try
                {
                    ScenePreview.Begin(baker, ctx);
                }
                catch
                {
                    ResetBake();
                    ScenePreview.End();
                    throw;
                }
            }

            _bakeStartTime = Time.realtimeSinceStartupAsDouble;
            string nativeOutput = config.is_preview ? ctx.outputDir : Session.NativeDir;
            var thread = new Thread(() => RunWorker(ctx, config, nativeOutput));

            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            _worker = thread;
            try { thread.Start(); }
            catch
            {
                ResetBake();
                if (config.is_preview) ScenePreview.End();
                throw;
            }
        }

        static void RunWorker(BakeContext ctx, Bindings.GlimConfig config, string nativeOutput)
        {
            IntPtr app = IntPtr.Zero;
            try
            {
                if (_cancelRequested) return;
                var output_dir = Bindings.FfiString.FromString(nativeOutput);
                app = Bindings.app_new(config, output_dir);

                if (app == IntPtr.Zero)
                {
                    throw new Exception("failed to launch");
                }

                if (_cancelRequested) return;
                if (ctx.protectDetail) Bindings.app_enable_finish(app);

                ctx.ao.Configure(app, ctx);
                if (ctx.refineShadows) Bindings.app_refine_shadows(app);
                UploadGeometry(app, ctx);
                UploadLighting(app, ctx);

                if (_nativeFailure != null) return;
                if (config.is_preview && ctx.motionVertices != 0)
                {
                    try { Bindings.app_enable_preview_motion(app, ctx.motionVertices); }
                    catch (EntryPointNotFoundException) { /* Older DLL, use the normal scene restart. */ }
                }
                if (ctx.screenLighting) { MetalScreen.Upload(app,ctx.metalInputs); ctx.metalInputs=null; }
                if (ctx.previewAtlas && !ctx.screenLighting && !Bindings.app_enable_preview_atlas(app))
                    throw new InvalidOperationException("Glim 原材质预览无法使用当前光照贴图。");
                if (_cancelRequested) return;
                Bindings.app_run(app);
            }
            catch (Exception e)
            {
                _nativeFailure = e.ToString();
                _cancelRequested = true;
            }
            finally
            {
                try
                {
                    if (app != IntPtr.Zero) Bindings.app_destroy(app);
                }
                finally
                {
                    // Release ownership after main-thread import or preview cleanup.
                    _isComplete = true;
                }
            }
        }
    }
}
