using System;
using System.Collections.Generic;
using Unity.Collections.LowLevel.Unsafe;
using UnityEditor;
using UnityEditor.Overlays;
using UnityEngine;
using UnityEngine.Rendering;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Glim
{
    /// <summary>
    /// Displays the path-traced camera image or a temporary lightmap on the original BIRP materials.
    /// Frames are rendered by glim on its own Vulkan device and read back into CPU memory as linear RGBA16F,
    /// then uploaded into a regular Texture2D, so it works with any editor graphics API.
    /// Both paths render before the Scene View's post processing.
    /// </summary>
    public static class ScenePreview
    {
        const double ResizeDelay = 0.15;
        const string ScalePrefKey = "Glim.PreviewWindow.Scale";
        const string ShaderPath = "Packages/io.github.z3y.glim/Editor/ScenePreview.shader";
        static readonly int ZWriteId = Shader.PropertyToID("_ZWrite");
        static readonly int MotionCleanId = Shader.PropertyToID("_GlimMotionClean");

        internal static readonly float[] Scales = { 1f, 0.75f, 0.5f, 0.25f };
        internal static readonly string[] ScaleNames = { "100%", "75%", "50%", "25%" };

        // only the first frame, the scene view size takes over right after
        public const uint InitialWidth = 512;
        public const uint InitialHeight = 512;

        // Shared by the inspector and Scene View overlay.
        public static uint Samples = 512;
        internal static int IdleMs = -1;
        internal static float MotionClean = 1f;
        public static bool MatchBake = true;
        public static bool UseOriginalMaterials = true;
        internal static bool CreativeEditing = true;
        public static bool DenoiseOriginalMaterials = true;
        public static bool ShowingOriginalMaterials => _atlas != null && _texture && Target;
        public static string MaterialStatus { get; private set; }
        static PreviewMaterialAtlas _atlas;
        public static uint Bounces = 2;

        internal static uint EffectiveBounces(GlimLightmapper baker) =>
            Math.Min(MatchBake ? baker.bounces : Bounces, 127u);

        /// <summary>
        /// Same frame throttling as the editor, Preferences > General > Interaction Mode
        /// </summary>
        public static uint ThrottleMs
        {
            get
            {
                if (IdleMs >= 0) return (uint)IdleMs;
                const int DefaultIdleTimeMs = 4;
                switch (EditorPrefs.GetInt("InteractionMode", 0))
                {
                    case 1: // No Throttling
                        return 0;
                    case 2: // Monitor Refresh Rate
                        {
                            double hz = Screen.currentResolution.refreshRateRatio.value;
                            return hz > 0 ? (uint)Math.Round(1000.0 / hz) : DefaultIdleTimeMs;
                        }
                    case 3: // Custom
                        return (uint)Mathf.Max(0, EditorPrefs.GetInt("ApplicationIdleTime", DefaultIdleTimeMs));
                    default:
                        return DefaultIdleTimeMs;
                }
            }
        }

        public static float Scale
        {
            get
            {
                float scale = EditorPrefs.GetFloat(ScalePrefKey, 1f);
                return scale > 0f ? scale : 1f;
            }
            set => EditorPrefs.SetFloat(ScalePrefKey, value);
        }

        static bool _active;
        static GlimLightmapper _baker;
        static PreviewSceneSync _sync;
        internal static HashSet<MeshRenderer> RestartMeshes { get; private set; }
        public static uint GeometryGeneration { get; private set; }
        public static uint MotionUpdates => _sync?.MotionUpdates ?? 0;
        static PreviewReflections _reflections;
        static PreviewVolumes _volumes;
        static bool _refresh;
        static int initialSetup, pendingSetup;
        static double refreshAt;
        internal static bool PendingChange => _refresh || refreshAt != 0 || _sync?.StaleGeometry == true || _sync?.WaitingForFocus == true;
        public static bool UpdatingFocus => _sync?.WaitingForFocus == true;
        public static bool UpdatingGeometry => _sync?.StaleGeometry == true;

        // The renderer reads these when opening a session. Camera, light transforms,
        // bounces, indirect gain and AO use the existing per-frame path instead.
        internal static void AddLayout(ref HashCode hash, GlimLightmapGroup group)
        {
            hash.Add(group ? group.GetInstanceID() : 0);
            if (!group) return;
            hash.Add(group.resolution);
            hash.Add(group.packingType);
            if (group.packingType == UVPackingType.None) return;
            hash.Add(group.holeFilling);
            hash.Add(group.bruteForce);
            hash.Add(group.scaleExponent);
            hash.Add(group.packingIterations);
        }

        static int SetupKey(GlimLightmapper b)
        {
            var hash = new HashCode();
            hash.Add(b.lightFalloff);
            hash.Add(b.occlusionMode);
            if (b.occlusionMode == OcclusionMode.Independent) hash.Add(b.aoFalloff);
            hash.Add(b.mixedMode);
            hash.Add(b.lightTree);
            hash.Add(b.emissiveMultiplier);
            hash.Add(b.hardwareRayTracing);
            hash.Add(VulkanDevice.SelectedName);
            hash.Add(b.lightProbeSamples);
            hash.Add(b.lightProbeDeringing ? b.deringingIntensity : 0f);
            hash.Add(b.bakeReflectionProbes);
            hash.Add(b.reflectionProbesSpecular);
            hash.Add(UseOriginalMaterials);
            hash.Add(CreativeEditing);
            AddLayout(ref hash, b.group);
            if (UseOriginalMaterials) hash.Add(b.lightmapMode);
            return hash.ToHashCode();
        }
        static SceneView _sceneView;

        static Texture2D _texture;
        static Material _material;
        static Mesh _quad;

        static Bindings.PreviewStats _stats;

        static Vector2Int _size;
        static Vector2Int _pendingSize;
        static double _pendingSince;

        internal static Bindings.PreviewStats Stats => _stats;
        internal static bool HasFrame => _texture;

        // Last input and actual uploaded frame. No polling of the renderer's
        // aggregate stats to infer which light position is on screen.
        internal static bool PosesSent => _sync != null && _sync.SentAllTransforms();
        internal static bool ObjectInMotion => _sync != null && _sync.MotionRevision!=0 && _sync.MotionRevision==_sync.Revision &&
            (FrameTiming.revision!=_sync.Revision || Stopwatch.GetTimestamp()-_sync.SentAt<Stopwatch.Frequency/4);
        public static ulong SentRevision => _sync?.Revision ?? 0;
        public static long SentAt => _sync?.SentAt ?? 0;
        public static Bindings.PreviewTiming FrameTiming { get; private set; }
        public static long CopiedTicks { get; private set; }
        public static long ApplyTicks { get; private set; }
        public static long AppliedAt { get; private set; }
        // Count actual lightmap uploads independently of volume/reflector frames.
        public static uint MaterialUploads { get; private set; }
        public static long DrawnAt { get; private set; }
        public static ulong DrawnRevision { get; private set; }
        public static int LiveReflectionCount => _reflections?.ReadyCount ?? 0;
        public static int ConfiguredReflectionCount => _reflections?.ConfiguredCount ?? 0;
        public static uint ReflectionSamples => _reflections?.Samples ?? 0;
        public static int ReflectionFaceSize => _reflections?.FaceSize ?? 0;
        public static ulong ReflectionRevision => _reflections?.Revision ?? 0;
        public static ulong VolumeRevision => _volumes?.Revision ?? 0;
        public static uint VolumeSamples => _volumes?.Samples ?? 0;
        public static int LiveVolumeProbeCount => _volumes?.ReadyCount ?? 0;

        /// <summary>
        /// The scene view showing the preview, null when it isn't running
        /// </summary>
        public static SceneView Target => _active && Bake.IsPreviewing ? _sceneView : null;

        internal static void Begin(GlimLightmapper baker, BakeContext context)
        {
            if (_active)
            {
                return;
            }

            _refresh = false;
            _active = true;
            _baker = baker;
            initialSetup = SetupKey(baker);
            refreshAt = 0;
            _sync = new PreviewSceneSync(context);
            GeometryGeneration++;
            if (UseOriginalMaterials)
            {
                _atlas = PreviewMaterialAtlas.TryCreate(context, _sync, out var status);
                context.previewAtlas = _atlas != null;
                context.screenLighting = context.previewAtlas && !_atlas.UsesNativeAtlas && RayStudio.StartScreen();
                if (_atlas != null) _sync.WatchMaterials(context, _atlas.surfaces);
                MaterialStatus = status;
            }
            _reflections = new PreviewReflections(context);
            _volumes = new PreviewVolumes();
            _volumes.Initialize(context, baker, _sync);
            _sceneView = SceneView.lastActiveSceneView;
            _size = Vector2Int.zero;
            _pendingSize = Vector2Int.zero;
            _stats = default;

            EditorApplication.hierarchyChanged += _sync.HierarchyChanged;
            EditorApplication.update += Tick;
            SceneView.beforeSceneGui += BeforeSceneGui;
            SceneView.duringSceneGui += DuringSceneGui;

            ScenePreviewOverlay.UpdateAll();
            SceneView.RepaintAll();
        }

        /// <summary>
        /// Stops the preview, the bake calls <see cref="End"/> once the render thread exits
        /// </summary>
        public static void Stop()
        {
            _refresh = false;
            Bake.StopPreview();
        }

        /// <summary>
        /// Called by the bake when the preview finished
        /// </summary>
        public static void End()
        {
            if (!_active)
            {
                return;
            }

            var restart = _refresh ? _baker : null;
            var initial = _sync?.InitialMeshes;
            Cleanup();
            ScenePreviewOverlay.UpdateAll();
            SceneView.RepaintAll();
            if (restart && restart.gameObject.scene == UnityEngine.SceneManagement.SceneManager.GetActiveScene())
            {
                RestartMeshes = initial;
                try { GlimLightmapperEditor.StartPreview(restart); }
                finally { RestartMeshes = null; }
            }
        }

        static void Cleanup()
        {
            _active = false;
            _refresh = false;
            refreshAt = 0;
            RayStudio.EndScreen();
            MetalScreen.Release();
            _atlas?.Dispose();
            _atlas = null;
            MaterialStatus = null;
            if (_sync != null) EditorApplication.hierarchyChanged -= _sync.HierarchyChanged;
            _sync?.Dispose();
            _sync = null;
            _volumes?.Dispose();
            _volumes = null;
            _reflections?.Dispose();
            _reflections = null;
            FrameTiming = default;
            MaterialUploads = 0;
            CopiedTicks = ApplyTicks = AppliedAt = DrawnAt = 0;
            DrawnRevision = 0;
            _baker = null;
            _sceneView = null;

            EditorApplication.update -= Tick;
            SceneView.beforeSceneGui -= BeforeSceneGui;
            SceneView.duringSceneGui -= DuringSceneGui;

            if (_texture)
            {
                UnityEngine.Object.DestroyImmediate(_texture);
                _texture = null;
            }
            if (_material)
            {
                UnityEngine.Object.DestroyImmediate(_material);
                _material = null;
            }
            if (_quad)
            {
                UnityEngine.Object.DestroyImmediate(_quad);
                _quad = null;
            }
        }

        static void Tick()
        {
            if (!Bake.IsPreviewing || Bake.IsCancelling)
            {
                return;
            }

            try
            {
                UpdatePreview();
            }
            catch (Exception error)
            {
                Stop();
                Debug.LogException(error);
            }
        }

        static void UpdatePreview()
        {
            // A saved SceneView layout can restore its own displayed flag
            // after OnCreated, even if the previous requested state was false.
            _atlas?.Restore();
            // follows the scene view that was used last
            var last = SceneView.lastActiveSceneView;
            if (last && last != _sceneView)
            {
                var previous = _sceneView;
                _volumes.Detach();
                _sceneView = last;
                _size = Vector2Int.zero;
                if (previous)
                {
                    previous.Repaint();
                }
                ScenePreviewOverlay.UpdateAll();
            }

            if (!_baker || !_sceneView || !_sceneView.camera ||
                _baker.gameObject.scene != UnityEngine.SceneManagement.SceneManager.GetActiveScene())
            {
                Stop();
                return;
            }

            double now = EditorApplication.timeSinceStartup;
            int setup = SetupKey(_baker);
            if (setup != initialSetup)
            {
                if (refreshAt == 0 || pendingSetup != setup)
                {
                    pendingSetup = setup;
                    refreshAt = now + 0.22;
                }
                if (now < refreshAt) return;
            }
            else refreshAt = 0;

            if (refreshAt != 0 || _volumes.LayoutChanged(_baker) || _reflections.LayoutChanged(_baker) || _sync.NeedsRestart(now))
            {
                _refresh = true;
                Bake.StopPreview();
                return;
            }
            if (_atlas?.FinishNavigation() == true) _sceneView.Repaint();
            _reflections.SendLayout();
            if (_atlas != null && _atlas.UsesNativeAtlas)
                Bindings.app_preview_set_atlas_denoise(DenoiseOriginalMaterials);
            var camera = _sceneView.camera;

            var ao = new SurfaceAO(_baker, true);
            Bindings.app_preview_set_live_settings(new Bindings.PreviewSettings
            {
                sample_count = Samples,
                bounce_count = EffectiveBounces(_baker),
                throttle_ms = ThrottleMs,
            }, new Bindings.PreviewLighting
            {
                indirect_intensity = _baker.indirectMultiplier,
                ao_intensity = ao.strength,
                ao_range = ao.radius,
            });

            if (RayStudio.Active) RayStudio.Request(camera, _baker);
            else if (_atlas == null)
            {
                var transform = camera.transform;
                Bindings.app_preview_set_camera(new Bindings.PreviewCamera
                {
                    position = transform.position,
                    forward = transform.forward,
                    up = transform.up,
                    fov = camera.fieldOfView,
                    ortho_size = camera.orthographic ? camera.orthographicSize : 0f,
                });
                UpdateSize(camera);
            }

            Bindings.app_preview_get_stats(out _stats);

            UploadFrame(true);
        }

        static void UploadFrame(bool repaint)
        {
            if (Bindings.app_preview_acquire_volume_frame(out var frame, out var timing, out var info, out var volumes))
            {
                long start = Stopwatch.GetTimestamp();
                ulong atlasVersion = 0;
                bool upload = true;
                try
                {
                    // Probe-only frames still need their auxiliary data.
                    // Compare actual content versions, not sample counts:
                    // a light edit or filter change can keep the same count.
                    if (_atlas != null && _atlas.UsesNativeAtlas)
                    {
                        atlasVersion = _atlas.FrameVersion(frame.id);
                        upload = atlasVersion == 0 || atlasVersion != _atlas.UploadedVersion ||
                            !_texture || _texture.width != frame.width || _texture.height != frame.height;
                    }
                    if (upload) CopyFrame(frame);
                    if(RayStudio.Active) MetalScreen.Copy(frame);
                    _reflections.Copy(frame, timing, info);
                    _volumes.Copy(frame, timing, info, volumes);
                }
                finally
                {
                    Bindings.app_preview_release_frame();
                }

                long copied = Stopwatch.GetTimestamp();
                if (upload)
                {
                    _texture.Apply(false, false);
                    if (RayStudio.Active && MetalScreen.Ready) MetalScreen.Image.Apply(false, false);
                    if (_atlas != null)
                    {
                        _atlas.UploadedVersion = atlasVersion;
                        MaterialUploads++;
                    }
                }
                _reflections.Apply();
                _volumes.Apply();
                AppliedAt = Stopwatch.GetTimestamp();
                FrameTiming = timing;
                _sync.AcceptPose(timing.revision);
                if (RayStudio.Active) RayStudio.Received();
                CopiedTicks = copied - start;
                ApplyTicks = AppliedAt - copied;
                if (repaint) _sceneView.Repaint();
            }
        }

        static void UpdateSize(Camera camera)
        {
            // pixelWidth is already in pixels, the scene view camera matches its render target
            float scale = Scale;
            var size = new Vector2Int(
                Mathf.Max(1, Mathf.RoundToInt(camera.pixelWidth * scale)),
                Mathf.Max(1, Mathf.RoundToInt(camera.pixelHeight * scale)));

            if (size != _pendingSize)
            {
                _pendingSize = size;
                _pendingSince = EditorApplication.timeSinceStartup;
            }

            if (_size == Vector2Int.zero)
            {
                _size = size;
            }

            // debounce so dragging the window edge doesn't restart the render every frame
            if (_pendingSize != _size && EditorApplication.timeSinceStartup - _pendingSince > ResizeDelay)
            {
                _size = _pendingSize;
            }

            // sent every tick since the render thread resets it when the preview (re)starts
            Bindings.app_preview_resize((uint)_size.x, (uint)_size.y);
        }

        static unsafe void CopyFrame(Bindings.PreviewFrame frame)
        {
            int width = (int)frame.width;
            int height = (int)frame.height;
            if (RayStudio.Active) CourtMotion.SwapUpload(ref _texture, width, height);

            if (!_texture || _texture.width != width || _texture.height != height)
            {
                if (_texture)
                {
                    UnityEngine.Object.DestroyImmediate(_texture);
                }

                _texture = new Texture2D(width, height, TextureFormat.RGBAHalf, false, true)
                {
                    name = "Glim Preview",
                    hideFlags = HideFlags.HideAndDontSave,
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Bilinear,
                };
            }

            var data = _texture.GetRawTextureData<byte>();
            long bytes = (long)width * height * 8;
            Debug.Assert(data.Length >= bytes);

            UnsafeUtility.MemCpy(
                Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(data),
                (void*)frame.pixels,
                bytes);
        }

        // Handle drags can run between editor updates. Check the actual light
        // transforms after the handles run, even if the GUI consumed the event.
        static void DuringSceneGui(SceneView sceneView)
        {
            if (sceneView != Target || Bake.IsCancelling) return;
            var type = Event.current.rawType;
            if (type != EventType.MouseDrag && type != EventType.MouseUp) return;
            var last = SentRevision;
            Tick();
            if (last != SentRevision) sceneView.Repaint();
        }

        internal static void DrawReflections(Camera camera) => _reflections?.Draw(camera, FrameTiming.revision, _sync);

        static void BeforeSceneGui(SceneView sceneView)
        {
            if (sceneView != Target)
            {
                return;
            }

            var e = Event.current;
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
            {
                e.Use();
                Stop();
                return;
            }

            if (e.type != EventType.Repaint || Bake.IsCancelling)
            {
                return;
            }

            // Handles, inspector edits and undo can repaint before EditorApplication.update.
            if (_texture && _sync.HasUnsentPose() && FrameTiming.revision == SentRevision)
            {
                Tick();
                if (sceneView != Target || !Bake.IsPreviewing || Bake.IsCancelling) return;
            }
            // Never place a stale full-screen ray image over the moved Unity mesh.
            if (UpdatingGeometry)
            {
                _atlas?.Restore();
                _volumes?.Detach();
                return;
            }
            // A completed light edit can be picked up in this repaint rather
            // than waiting for the next update/repaint pair.
            if (FrameTiming.revision != SentRevision)
            {
                try { UploadFrame(false); }
                catch (Exception error)
                {
                    Stop();
                    Debug.LogException(error);
                    return;
                }
            }
            if (!_texture || !EnsureDrawResources())
            {
                return;
            }

            _material.mainTexture = _texture;
            // Spatial only. Never feed this short-lived display estimate back
            // into the sampler, and never soften the final requested sample.
            float clean = _atlas == null && FrameTiming.revision != 0 &&
                _sync.MotionRevision == FrameTiming.revision && FrameTiming.sample < Samples
                ? Mathf.Clamp01((24f - FrameTiming.sample) / 18f) : 0f;
            _material.SetFloat(MotionCleanId, clean * MotionClean);

            // Built-in: last opaque queue. Post Processing v2 composites forward AO after the opaques and skybox,
            // before transparents, so the quad has to be drawn before that. Near depth hides the skybox and scene
            // transparents that would otherwise draw over it, the camera depth texture (AO, DoF) is already
            // rendered by then (forward depth pass, deferred G-buffer copy) so it keeps the scene depth.
            // SRPs: overlay queue without depth, URP can copy the depth texture after the opaques.
            bool builtIn = GraphicsSettings.currentRenderPipeline == null;
            _material.renderQueue = builtIn ? (int)RenderQueue.GeometryLast : (int)RenderQueue.Overlay;
            _material.SetFloat(ZWriteId, builtIn ? 1f : 0f);
            _volumes.PrepareCamera(sceneView.camera, _material, FrameTiming.revision);

            // queued for this camera's next render only, which happens right after this callback
            if (_atlas != null)
                _atlas.Prepare(sceneView.camera, _texture, _reflections, FrameTiming.revision);
            else
            {
                Graphics.DrawMesh(_quad, Matrix4x4.identity, _material, 0, sceneView.camera, 0, null, false, false, false);
                if (builtIn) DrawReflections(sceneView.camera);
            }
            if (DrawnRevision != FrameTiming.revision)
            {
                DrawnRevision = FrameTiming.revision;
                DrawnAt = Stopwatch.GetTimestamp();
            }
        }

        static bool EnsureDrawResources()
        {
            if (!_material)
            {
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(ShaderPath);
                if (!shader)
                {
                    return false;
                }

                _material = new Material(shader)
                {
                    name = "Glim Scene Preview",
                    hideFlags = HideFlags.HideAndDontSave,
                };
            }

            if (!_quad)
            {
                // corners in clip space, the shader ignores the transform
                _quad = new Mesh
                {
                    name = "Glim Scene Preview Quad",
                    hideFlags = HideFlags.HideAndDontSave,
                    vertices = new[]
                    {
                        new Vector3(-1f, -1f, 0f),
                        new Vector3(1f, -1f, 0f),
                        new Vector3(1f, 1f, 0f),
                        new Vector3(-1f, 1f, 0f),
                    },
                    triangles = new[] { 0, 2, 1, 0, 3, 2 },
                };
                // never culled, it always covers the whole view
                _quad.bounds = new Bounds(Vector3.zero, Vector3.one * 1e7f);
            }

            return true;
        }
    }

    /// <summary>
    /// Stats and preview settings, shown in the scene view that displays the preview while it's running
    /// </summary>
#if UNITY_6000_0_OR_NEWER
    [Overlay(typeof(SceneView), Id, GlimLightmapper.ProductName + " 光追预览", false, defaultDockZone = DockZone.Floating, defaultDockPosition = DockPosition.Top)]
#else
    [Overlay(typeof(SceneView), Id, GlimLightmapper.ProductName + " 光追预览", false)]
#endif
    class ScenePreviewOverlay : IMGUIOverlay
    {
        const string Id = "glim-scene-preview";

        static readonly List<ScenePreviewOverlay> Instances = new();
        internal static int RestoreForTest(bool set) {
            if(!Application.isBatchMode) return -1;
            int visible=0;
            foreach(var overlay in Instances) {
                if(overlay.containerWindow!=ScenePreview.Target) continue;
                if(set)overlay.displayed=true;
                if(overlay.displayed)visible++;
            }
            return visible;
        }

        bool? _shown;

        public override void OnCreated()
        {
            Instances.Add(this);
            Update();
        }

        public override void OnWillBeDestroyed()
        {
            Instances.Remove(this);
        }

        internal static void UpdateAll()
        {
            foreach (var overlay in Instances)
            {
                overlay.Update();
            }
        }

        void Update()
        {
            bool show = ScenePreview.Target && containerWindow == ScenePreview.Target;
            // only on change, so it doesn't fight the user hiding it from the overlay menu
            if (_shown != show)
            {
                _shown = show;
                displayed = show;
            }
        }

        // fontSize 0 means the skin default
        static int Larger(GUIStyle style, int fallback) => (style.fontSize > 0 ? style.fontSize : fallback) + 1;

        static GUIStyle _label;
        static GUIStyle Label => _label ??= new GUIStyle(EditorStyles.miniLabel)
        {
            fontSize = Larger(EditorStyles.miniLabel, 9),
        };

        static GUIStyle _field;
        static GUIStyle Field => _field ??= new GUIStyle(EditorStyles.toolbarTextField)
        {
            fontSize = Larger(EditorStyles.toolbarTextField, 9),
        };

        static GUIStyle _popup;
        static GUIStyle Popup => _popup ??= new GUIStyle(EditorStyles.toolbarPopup)
        {
            fontSize = Larger(EditorStyles.toolbarPopup, 9),
        };

        public override void OnGUI()
        {
            if (!ScenePreview.Target)
            {
                GUILayout.Label("预览已停止", Label);
                return;
            }

            var stats = ScenePreview.Stats;
            if (RayStudio.Active) { stats.width = (uint)CourtMotion.Width; stats.height = (uint)CourtMotion.Height; }

            if (ScenePreview.UpdatingGeometry)
                GUILayout.Label("物体正在移动或变化，停下后自动更新光追…", Label);
            else if (ScenePreview.HasFrame)
            {
                GUILayout.Label(
                    // sample last so changing digits don't shift the other stats
                    (ScenePreview.UpdatingFocus ? "移动中，停稳后更新玻璃聚光  |  " : "") +
                    $"{stats.width}x{stats.height}  |  灯光 {stats.light_count}  |  {(stats.hardware_rt ? "硬件光追" : "软件光追")}  |  采样 {ScenePreview.FrameTiming.sample}/{stats.sample_count}" +
                    (ScenePreview.LiveVolumeProbeCount > 0 ? $"  |  采光点 {ScenePreview.LiveVolumeProbeCount} × {ScenePreview.VolumeSamples}" : ""),
                    Label);
            }
            else
            {
                GUILayout.Label("正在启动光追预览…", Label);
            }

            using (new GUILayout.HorizontalScope())
            {
                GUILayout.Label(new GUIContent("采样", "预览累积的采样次数，调整后从头计算"), Label);
                ScenePreview.Samples = (uint)Mathf.Clamp(EditorGUILayout.DelayedIntField((int)ScenePreview.Samples, Field, GUILayout.Width(50)), 1, 65536);

                ScenePreview.MatchBake = GUILayout.Toggle(ScenePreview.MatchBake,
                    new GUIContent("跟随烘焙", "使用烘焙面板的反弹次数，关闭后可单独设置预览的反弹次数。"),
                    EditorStyles.toolbarButton);
                if (!ScenePreview.MatchBake)
                {
                    GUILayout.Label("反弹", Label);
                    ScenePreview.Bounces = (uint)Mathf.Clamp(EditorGUILayout.DelayedIntField((int)ScenePreview.Bounces, Field, GUILayout.Width(30)), 0, 127);
                }

                if (ScenePreview.ShowingOriginalMaterials && !RayStudio.Active)
                    GUILayout.Label("原材质 · 贴图分辨率", Label);
                else
                {
                    GUILayout.Label(new GUIContent("分辨率", "相对场景视图大小的预览分辨率"), Label);
                    int current = Array.IndexOf(ScenePreview.Scales, ScenePreview.Scale);
                    if (current < 0) current = 0;
                    int selected = EditorGUILayout.Popup(current, ScenePreview.ScaleNames, Popup, GUILayout.Width(60));
                    if (selected != current)
                    {
                        ScenePreview.Scale = ScenePreview.Scales[selected];
                    }
                }

                GUILayout.FlexibleSpace();

                if (GUILayout.Button(new GUIContent("停止", "停止光追预览（Esc）"), EditorStyles.toolbarButton, GUILayout.Width(40)))
                {
                    ScenePreview.Stop();
                }
            }
        }
    }
}
