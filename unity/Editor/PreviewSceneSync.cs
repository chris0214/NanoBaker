// Copyright (c) 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using Unity.Collections.LowLevel.Unsafe;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Glim
{
    internal sealed class PreviewSceneSync : IDisposable
    {
        readonly Scene _scene;
        readonly List<GameObject> _roots = new();
        readonly List<Light> _children = new();
        readonly List<Light> _lights = new();
        readonly List<ReflectionProbe> _probes = new();
        readonly List<Terrain> _terrains = new();
        readonly List<GlimLightmapGroupSelector> _groups = new();
        readonly bool _trackProbes;
        readonly CausticFields _fields;
        readonly List<Texture> _cookies;
        readonly List<MeshRenderer> _renderers;
        readonly List<MeshRenderer> _meshes = new();
        internal readonly HashSet<MeshRenderer> InitialMeshes;
        readonly Dictionary<Transform, Matrix4x4> _poses = new();
        sealed class LiveMesh
        {
            internal Transform transform;
            internal Matrix4x4 original, inverse, sent, displayed;
            internal readonly List<(uint first, uint count)> ranges = new();
        }
        readonly Dictionary<MeshRenderer, LiveMesh> _live = new();
        Bindings.Motion[] _edits;
        bool _repack;
        internal uint MotionUpdates { get; private set; }
        internal ulong MotionRevision { get; private set; }

        // The scene view repaints between the less frequent geometry scans.
        // Reject the old ray image immediately when the selected handle moves.
        internal bool StaleGeometry
        {
            get
            {
                if (_repack || _pendingGeometry != _geometry) return true;
                var selected = Selection.activeTransform;
                return selected && _poses.TryGetValue(selected, out var pose) &&
                       selected.localToWorldMatrix != pose;
            }
        }
        int _geometry, _pendingGeometry;
        double _geometryAt;
        int _pendingField;
        double _fieldAt;
        internal bool WaitingForFocus => _fieldAt != 0;
        readonly List<Material> _materials = new();
        readonly HashSet<Material> _seen = new();
        readonly List<int> _properties = new();
        readonly int _cookieCount;
        int _resources;
        PreviewMaterials _liveMaterials;

        public void Dispose() => _liveMaterials?.Dispose();

        internal void WatchMaterials(BakeContext ctx, SharpSurfaces surfaces)
        {
            _liveMaterials = new PreviewMaterials(ctx, surfaces, _seen);
            _resources = ResourceHash();
        }
        Bindings.Light[] _next = Array.Empty<Bindings.Light>();
        Bindings.Light[] _sent = Array.Empty<Bindings.Light>();
        int _sentCount = -1;
        internal IReadOnlyList<Light> SceneLights => _lights;
        internal ulong Revision { get; private set; }
        internal long SentAt { get; private set; }
        double _scanAt;
        bool _hierarchyChanged;

        // Unity batches creation, duplication, deletion and undo. Re-scan once
        // on the next tick, and only restart if the traced geometry changed.
        internal void HierarchyChanged() => _hierarchyChanged = true;

        internal PreviewSceneSync(BakeContext ctx)
        {
            _scene = ctx.scene;
            _fields = ctx.fields;
            _cookies = ctx.uniqueCookies;
            _cookieCount = _cookies.Count;
            _renderers = ctx.previewRenderers;
            BuildLiveRanges(ctx);
            foreach (var renderer in _renderers)
            {
                if (_live.ContainsKey(renderer)) continue;
                for (var t = renderer.transform; t && !_poses.ContainsKey(t); t = t.parent)
                    _poses.Add(t, t.localToWorldMatrix);
            }
            InitialMeshes = ScenePreview.RestartMeshes ?? new HashSet<MeshRenderer>();
            _geometry = _pendingGeometry = GeometryHash(ScenePreview.RestartMeshes == null);
            _trackProbes = ctx.bakeReflectionProbes && !GraphicsSettings.currentRenderPipeline &&
                           QualitySettings.activeColorSpace == ColorSpace.Linear;
            _resources = ResourceHash();
        }

        // Native export concatenates opaque, transparent, then both non-shadow
        // variants. Include terrain and ineligible meshes in the offsets too.
        void BuildLiveRanges(BakeContext ctx)
        {
            if (_renderers.Count > 2048) return;
            static int Stream(Glim.MeshData m) => (m.transparent ? 1 : 0) + (m.noShadows ? 2 : 0);
            var cursor = new uint[4];
            var skip = new HashSet<MeshRenderer>();
            long total = 0;
            foreach (var m in ctx.sceneMesh)
            {
                total += m.vertices.Length;
                if (total > 1500000) return; // bound persistent build scratch and drag workload
                cursor[Stream(m)] += (uint)m.vertices.Length;
                if (m.previewOwner && (m.emissive && m.emissionMultiplier > 0 || m.previewOwner.isPartOfStaticBatch))
                    skip.Add(m.previewOwner);
            }
            uint start = 0;
            for (int i = 0; i < 4; i++)
            {
                var length = cursor[i]; cursor[i] = start; start += length;
            }
            foreach (var m in ctx.sceneMesh)
            {
                int k = Stream(m);
                uint first = cursor[k], count = (uint)m.vertices.Length;
                cursor[k] += count;
                var r = m.previewOwner;
                if (!r || count == 0 || skip.Contains(r)) continue;
                if (!_live.TryGetValue(r, out var item))
                {
                    var t = r.transform;
                    var initial = t.localToWorldMatrix;
                    if (Mathf.Abs(initial.determinant) < 1e-10f) continue;
                    item = new LiveMesh { transform = t, original = initial, sent = initial, displayed = initial, inverse = initial.inverse };
                    _live.Add(r, item);
                }
                item.ranges.Add((first, count));
            }
            if (_live.Count == 0) return;
            _edits = new Bindings.Motion[ctx.sceneMesh.Count];
            ctx.motionVertices = start;
        }

        internal bool SentAllTransforms()
        {
            foreach (var mesh in _live.Values)
                if (!mesh.transform || !mesh.transform.localToWorldMatrix.Equals(mesh.sent)) return false;
            return true;
        }

        // Submitted transforms can be newer than the ray image on screen.
        // Advance all affected meshes together, never on a late light-only frame.
        ulong _displayedMotion;
        internal void AcceptPose(ulong revision)
        {
            if (revision < MotionRevision || _displayedMotion == MotionRevision) return;
            foreach (var mesh in _live.Values) mesh.displayed = mesh.sent;
            _displayedMotion = MotionRevision;
        }

        internal Matrix4x4 DisplayPose(MeshRenderer renderer) =>
            _live.TryGetValue(renderer, out var mesh) ? mesh.displayed : renderer.localToWorldMatrix;

        internal void MatchPoses(SharpSurfaces surfaces)
        {
            if (_displayedMotion == MotionRevision && !_repaintEdit) return;
            foreach (var (renderer, mesh) in _live)
                if (renderer && !mesh.transform.localToWorldMatrix.Equals(mesh.displayed))
                    surfaces.MatchPose(renderer, mesh.displayed);
        }

        // Transform original vertices each time and keep the preview UV layout.
        unsafe bool SyncMotion()
        {
            int count = 0;
            foreach (var mesh in _live.Values)
            {
                if (!mesh.transform) return false;
                var now = mesh.transform.localToWorldMatrix;
                if (now.Equals(mesh.sent)) continue;
                var d = now.Equals(mesh.original) ? Matrix4x4.identity : now * mesh.inverse;
                Vector3 x = d.GetColumn(0), y = d.GetColumn(1), z = d.GetColumn(2);
                // Reflections change index winding; near-singular stretches
                // cannot produce a reliable inverse transpose for the normals.
                float volume = Vector3.Dot(Vector3.Cross(x,y), z);
                float lengths = x.sqrMagnitude * y.sqrMagnitude * z.sqrMagnitude;
                if (!(volume > 1e-10f && volume * volume > 1e-8f * lengths)) return false;
                d.m02 = -d.m02; d.m12 = -d.m12; d.m20 = -d.m20; d.m21 = -d.m21; d.m23 = -d.m23;
                foreach (var (first, length) in mesh.ranges)
                    _edits[count++] = new Bindings.Motion { first = first, count = length, delta = d };
                mesh.sent = now;
            }
            if (count == 0) return true;
            try
            {
                long sent = System.Diagnostics.Stopwatch.GetTimestamp();
                fixed (Bindings.Motion* data = _edits)
                    if (!Bindings.app_preview_send_motion(data, (uint)count, Revision + 1)) return false;
                ++Revision;
                ++MotionUpdates;
                MotionRevision = Revision;
                SentAt = sent;
                return true;
            }
            catch (EntryPointNotFoundException) { return false; }
        }

        internal static bool CreatedDuringPreview(MeshRenderer r, HashSet<MeshRenderer> initial) =>
            ScenePreview.CreativeEditing && initial != null && !initial.Contains(r);

        // A mirror is a preview receiver even when its runtime object has GI off.
        internal static bool Temporary(MeshRenderer r, HashSet<MeshRenderer> initial)
        {
            bool mirror = ScenePreview.CreativeEditing && ScenePreview.UseOriginalMaterials && PreviewSurface.Mirror(r.sharedMaterial);
            if ((!mirror && !CreatedDuringPreview(r, initial)) || !r.enabled || r.forceRenderingOff ||
                !r.gameObject.activeInHierarchy || r.gameObject.hideFlags != HideFlags.None ||
                r.transform is RectTransform || r.scaleInLightmap <= 0 ||
                (GameObjectUtility.GetStaticEditorFlags(r.gameObject) & StaticEditorFlags.ContributeGI) != 0 ||
                !r.TryGetComponent<MeshFilter>(out var filter)) return false;
            var m = r.sharedMaterial;
            var mesh = filter.sharedMesh;
            return m && m.shader && m.renderQueue <= (int)RenderQueue.GeometryLast &&
                mesh && mesh.vertexCount > 0 && mesh.subMeshCount > 0 &&
                mesh.HasVertexAttribute(VertexAttribute.Normal) &&
                (mesh.HasVertexAttribute(VertexAttribute.TexCoord0) || mesh.HasVertexAttribute(VertexAttribute.TexCoord1));
        }

        int GeometryHash(bool capture = false)
        {
            var hash = new HashCode();
            _scene.GetRootGameObjects(_roots);
            foreach (var root in _roots)
            {
                root.GetComponentsInChildren(capture, _meshes);
                foreach (var r in _meshes)
                {
                    if (!r) continue;
                    if (capture) InitialMeshes.Add(r);
                    if (!r.enabled || !r.gameObject.activeInHierarchy) continue;
                    bool marked = (GameObjectUtility.GetStaticEditorFlags(r.gameObject) & StaticEditorFlags.ContributeGI) != 0;
                    if (marked && (r.receiveGI != ReceiveGI.Lightmaps || r.transform is RectTransform || r.scaleInLightmap == 0)) continue;
                    if (!marked && !Temporary(r, InitialMeshes)) continue;
                    hash.Add(r.GetInstanceID());
                    hash.Add(marked);
                    hash.Add(GameObjectUtility.GetStaticEditorFlags(r.gameObject) &
                        (StaticEditorFlags.ReflectionProbeStatic | StaticEditorFlags.BatchingStatic));
                    if (!_live.ContainsKey(r) || _repack) hash.Add(r.localToWorldMatrix);
                    hash.Add(r.receiveGI);
                    hash.Add(r.scaleInLightmap);
                    hash.Add(r.shadowCastingMode);
                    var mesh = r.TryGetComponent<MeshFilter>(out var f) ? f.sharedMesh : null;
                    if (mesh)
                    {
                        hash.Add(mesh.GetInstanceID());
                        hash.Add(mesh.vertexCount);
                        hash.Add(mesh.subMeshCount);
                        hash.Add(EditorUtility.GetDirtyCount(mesh));
                    }
                    if (r.TryGetComponent<GlimRendererSettings>(out var s))
                    {
                        hash.Add(s.transmission);
                        hash.Add(s.doubleSidedGI);
                        hash.Add(s.emissionMultiplier);
                        hash.Add(s.shadowTerminatorFix);
                        hash.Add(s.uvPacking);
                    }
                }
            }
            return hash.ToHashCode();
        }

        internal static void AddTexture(ref HashCode hash, Texture t)
        {
            if (!t) return;
            hash.Add(t.GetInstanceID());
            // Live camera feeds can change every frame. Only track replacement.
            if (t is RenderTexture) return;
            hash.Add(t.updateCount);
            hash.Add(EditorUtility.GetDirtyCount(t));
        }

        // Rebuild atlases only on material/texture changes. Do not read pixels
        // back while the user is just dragging a light.
        int ResourceHash()
        {
            var hash = new HashCode();
            _scene.GetRootGameObjects(_roots);
            hash.Add(RenderSettings.ambientMode);
            hash.Add(RenderSettings.ambientIntensity);
            hash.Add(RenderSettings.ambientSkyColor);
            hash.Add(RenderSettings.ambientEquatorColor);
            hash.Add(RenderSettings.ambientGroundColor);
            hash.Add(RenderSettings.defaultReflectionMode);
            hash.Add(RenderSettings.defaultReflectionResolution);
            hash.Add(RenderSettings.reflectionIntensity);
            AddTexture(ref hash, RenderSettings.customReflectionTexture);
            var sky = RenderSettings.skybox;
            hash.Add(sky ? sky.GetInstanceID() : 0);
            if (sky)
            {
                hash.Add(sky.ComputeCRC());
                sky.GetTexturePropertyNameIDs(_properties);
                foreach (var id in _properties) AddTexture(ref hash, sky.GetTexture(id));
            }
            if (sky && sky.shader && sky.shader.name == "Skybox/Procedural" && RenderSettings.sun)
                hash.Add(RenderSettings.sun.transform.forward);
            foreach (var root in _roots)
            {
                root.GetComponentsInChildren(false, _groups);
                foreach (var selector in _groups)
                {
                    if (!selector.enabled) continue;
                    hash.Add(selector.GetInstanceID());
                    ScenePreview.AddLayout(ref hash, selector.group);
                }
                root.GetComponentsInChildren(false, _terrains);
                foreach (var t in _terrains)
                {
                    if (!t || !t.isActiveAndEnabled || !t.terrainData ||
                        (GameObjectUtility.GetStaticEditorFlags(t.gameObject) & StaticEditorFlags.ContributeGI) == 0) continue;
                    var data = t.terrainData;
                    hash.Add(t.GetInstanceID());
                    hash.Add(t.transform.localToWorldMatrix);
                    hash.Add(data.GetInstanceID());
                    hash.Add(EditorUtility.GetDirtyCount(data));
                    hash.Add(data.size);
                    hash.Add(data.heightmapTexture.updateCount);
                    if (data.holesTexture) hash.Add(data.holesTexture.updateCount);
                    for (int i = 0; i < data.alphamapTextureCount; ++i)
                        AddTexture(ref hash, data.GetAlphamapTexture(i));
                    if (t.materialTemplate) hash.Add(t.materialTemplate.ComputeCRC());
                }
            }
            // Closest-probe choices and projection boxes are cached for the preview.
            // Rebuild them on a layout edit, including adding the very first probe.
            if (_trackProbes)
            {
                foreach (var root in _roots)
                {
                    root.GetComponentsInChildren(false, _probes);
                    foreach (var p in _probes)
                    {
                        if (!p || !p.isActiveAndEnabled || p.mode != ReflectionProbeMode.Baked) continue;
                        hash.Add(p.GetInstanceID());
                        hash.Add(p.bounds);
                        hash.Add(p.boxProjection);
                        hash.Add(p.intensity);
                        hash.Add(p.importance);
                        hash.Add(p.blendDistance);
                    }
                }
            }
            foreach (var cookie in _cookies) AddTexture(ref hash, cookie);
            _seen.Clear();
            foreach (var renderer in _renderers)
            {
                if (!renderer) continue;
                if (_trackProbes)
                {
                    hash.Add(renderer.reflectionProbeUsage);
                    if (renderer.probeAnchor) hash.Add(renderer.probeAnchor.position);
                }
                renderer.GetSharedMaterials(_materials);
                foreach (var m in _materials)
                {
                    hash.Add(m ? m.GetInstanceID() : 0);
                    if (!m || !_seen.Add(m)) continue;
                    if (_liveMaterials != null && _liveMaterials.Tracks(m))
                    {
                        hash.Add(m.shader.GetInstanceID());
                        hash.Add(m.doubleSidedGI);
                        hash.Add(m.renderQueue);
                        continue;
                    }
                    hash.Add(m.ComputeCRC());
                    m.GetTexturePropertyNameIDs(_properties);
                    foreach (var id in _properties) AddTexture(ref hash, m.GetTexture(id));
                }
            }
            return hash.ToHashCode();
        }

        // A scene repaint may run before the next editor update. Only the
        // existing synchronization path may validate and send an edit.
        int lastLampPose;
        bool haveLampPose;
        bool _repaintEdit;

        internal bool HasUnsentPose()
        {
            if (_repack) return false;
            _repaintEdit = !SentAllTransforms();
            if (_repaintEdit) return true;

            var pose = new HashCode();
            foreach (var light in _lights)
            {
                if (!light || !light.isActiveAndEnabled || light.lightmapBakeType == LightmapBakeType.Realtime)
                    continue;
                pose.Add(light.GetInstanceID());
                pose.Add(light.transform.localToWorldMatrix);
            }
            int current = pose.ToHashCode();
            bool changed = haveLampPose && lastLampPose != current;
            lastLampPose = current;
            haveLampPose = true;
            return changed;
        }

        internal bool NeedsRestart(double now)
        {
            if (!_repack && !MetalScreen.InFlight(Revision,MotionRevision,SentAt) && !SyncMotion())
            {
                _repack = true;
                _scanAt = 0;
            }
            if (_hierarchyChanged || now >= _scanAt)
            {
                bool hierarchy = _hierarchyChanged;
                _hierarchyChanged = false;
                int geometry = GeometryHash();
                if (hierarchy && geometry != _geometry) return true;
                if (geometry != _pendingGeometry)
                {
                    _pendingGeometry = geometry;
                    _geometryAt = now + 0.13;
                }
                if (geometry != _geometry && now >= _geometryAt) return true;
                _scanAt = now + (geometry == _geometry ? 0.2 : 0.07);
                if (ResourceHash() != _resources) return true;
                _lights.Clear();
                foreach (var root in _roots)
                {
                    root.GetComponentsInChildren(true, _children);
                    _lights.AddRange(_children);
                }
                if (_next.Length < _lights.Count)
                {
                    _next = new Bindings.Light[_lights.Count];
                    _sent = new Bindings.Light[_lights.Count];
                    _sentCount = -1;
                }
            }

            if (_liveMaterials != null && _liveMaterials.Changed(now))
            {
                if (ResourceHash() != _resources || !_liveMaterials.Send(Revision + 1)) return true;
                ++Revision;
                SentAt = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            return SyncLights(now);
        }

        unsafe bool SyncLights(double now)
        {
            int count = 0;
            int fieldKey = 0;
            bool rebuildField = false;
            bool builtIn = GraphicsSettings.currentRenderPipeline == null;
            foreach (var light in _lights)
            {
                if (!light || !light.isActiveAndEnabled || light.lightmapBakeType == LightmapBakeType.Realtime)
                    continue;
                _next[count] = BakeContext.ExportLight(light, builtIn, _cookies);
                if (builtIn && _fields.NeedsRestart(light, ref _next[count], out int key))
                {
                    // ExportLight has already captured the new direct light.
                    // NeedsRestart leaves it untouched on a mismatch, so the
                    // obsolete caustic cannot follow a moving lamp.
                    fieldKey = HashCode.Combine(fieldKey, light.GetInstanceID(), key);
                    rebuildField = true;
                }
                count++;
            }
            if (!rebuildField) _fieldAt = 0;
            else if (_fieldAt == 0 || _pendingField != fieldKey)
            {
                _pendingField = fieldKey;
                _fieldAt = now + .12;
            }
            else if (now >= _fieldAt) return true;
            // The running shader can only address textures in its current array.
            if (_cookies.Count != _cookieCount) return true;
            fixed (Bindings.Light* src = _next, dst = _sent)
            {
                if (count == _sentCount && (count == 0 ||
                    UnsafeUtility.MemCmp(src, dst, count * sizeof(Bindings.Light)) == 0)) return false;
                long sent = System.Diagnostics.Stopwatch.GetTimestamp();
                if (count == _sentCount && RayStudio.AwaitLight(Revision, SentAt)) return false;
                if (Bindings.app_preview_send_lights(src, (uint)count, Revision + 1))
                {
                    ++Revision;
                    SentAt = sent;
                    Array.Copy(_next, _sent, count);
                    _sentCount = count;
                }
            }
            return false;
        }
    }
}
