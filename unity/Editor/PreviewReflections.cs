// Copyright 2026 克里斯提亚娜
using System;
using System.Collections.Generic;
using Unity.Collections.LowLevel.Unsafe;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Glim
{
    // BIRP overlay for the ray-traced view. In original-material mode the
    // Scene View borrows the live cubes for the duration of its own render.
    internal sealed class PreviewReflections : IDisposable
    {
        const int MaxProbes = 6;
        const string Path = "Packages/io.github.z3y.glim/Editor/PreviewReflections.shader";
        readonly List<ReflectionProbe> probes = new();
        readonly List<Surface> surfaces = new();
        readonly Bindings.ReflectionProbeInput[] inputs;
        readonly bool enabled, specular;
        readonly Cubemap[] quick;
        Cubemap[] cubes, fine;
        bool allowDetail;
        internal int FaceSize => cubes != null && cubes.Length>0 && cubes[0] ? cubes[0].width : 0;
        readonly List<(ReflectionProbe probe, Texture original, Cubemap live)> borrowed = new();
        Camera current;
        bool requestedDepth, sent, pending, bound;
        Material overlay;
        ComputeShader gloss;
        RenderTexture quickFilter, fineFilter;
        ulong sequence;

        internal int ReadyCount => bound && Samples > 0 ? probes.Count : 0;
        internal int ConfiguredCount => inputs?.Length ?? 0;
        internal uint Samples { get; private set; }
        internal ulong Revision { get; private set; }

        sealed class Surface
        {
            internal MeshRenderer renderer;
            internal Mesh mesh;
            internal int subMesh, first, second;
            internal MaterialPropertyBlock properties;
        }

        internal PreviewReflections(BakeContext context)
        {
            enabled = context.bakeReflectionProbes;
            specular = context.reflectionProbesSpecular;
            if (!enabled || GraphicsSettings.currentRenderPipeline || QualitySettings.activeColorSpace != ColorSpace.Linear)
                return;
            var nearby = new List<ReflectionProbeBlendInfo>();
            var materials = new List<Material>();
            bool limitReached = false;
            foreach (var renderer in context.previewRenderers)
            {
                if (!renderer || renderer.reflectionProbeUsage == ReflectionProbeUsage.Off ||
                    !renderer.TryGetComponent<MeshFilter>(out var filter) || !filter.sharedMesh) continue;
                var mesh = filter.sharedMesh;
                renderer.GetSharedMaterials(materials);
                bool queried = false;
                int first = -1, second = -1;
                float blend = 0;
                for (int sub=0; sub<materials.Count && sub<mesh.subMeshCount; sub++)
                {
                    var m = materials[sub];
                    if (!m || !m.shader) continue;
                    Texture metalMap = null;
                    if (!context.previewAtlas)
                    {
                        if ((m.shader.name != "Standard" && m.shader.name != "Hidden/Glim/PreviewStandard") || m.GetFloat("_Mode") > 1 ||
                            m.IsKeywordEnabled("_GLOSSYREFLECTIONS_OFF")) continue;
                        if (m.IsKeywordEnabled("_METALLICGLOSSMAP")) metalMap = m.GetTexture("_MetallicGlossMap");
                        if (!metalMap && m.GetFloat("_Metallic") < .07f) continue;
                    }
                    if (!queried)
                    {
                        queried = true;
                        nearby.Clear();
                        renderer.GetClosestReflectionProbes(nearby);
                        float w = 0;
                        foreach (var candidate in nearby)
                        {
                            var p = candidate.probe;
                            if (!p || !p.isActiveAndEnabled || p.mode != ReflectionProbeMode.Baked ||
                                p.gameObject.scene != context.scene || candidate.weight <= 0) continue;
                            int index = probes.IndexOf(p);
                            if (index < 0)
                            {
                                if (probes.Count >= MaxProbes)
                                {
                                    limitReached = true;
                                    continue;
                                }
                                index = probes.Count;
                                probes.Add(p);
                            }
                            if (first == -1)
                            {
                                first = index;
                                w = candidate.weight;
                                if (renderer.reflectionProbeUsage == ReflectionProbeUsage.Simple) break;
                            }
                            else
                            {
                                second = index;
                                blend = candidate.weight/(w+candidate.weight);
                                break;
                            }
                        }
                    }
                    if (first < 0 || context.previewAtlas) break;
                    var block = new MaterialPropertyBlock();
                    var uv = m.mainTextureScale;
                    var off = m.mainTextureOffset;
                    block.SetTexture("_BaseMap",m.mainTexture ? m.mainTexture : Texture2D.whiteTexture);
                    var bump = m.IsKeywordEnabled("_NORMALMAP") ? m.GetTexture("_BumpMap") : null;
                    block.SetTexture("_NormalMap",bump ? bump : Texture2D.normalTexture);
                    block.SetTexture("_MetalMap",metalMap ? metalMap : Texture2D.whiteTexture);
                    var occlusion = m.GetTexture("_OcclusionMap");
                    block.SetTexture("_OcclusionMap",occlusion ? occlusion : Texture2D.whiteTexture);
                    block.SetFloat("_OcclusionStrength",m.GetFloat("_OcclusionStrength"));
                    block.SetVector("_ScaleOffset",new Vector4(uv.x,uv.y,off.x,off.y));
                    block.SetVector("_Tint",m.color.linear);
                    block.SetFloat("_BumpStrength",bump ? m.GetFloat("_BumpScale") : 0);
                    block.SetFloat("_Metallic",metalMap ? 1 : m.GetFloat("_Metallic"));
                    bool albedoGloss = m.IsKeywordEnabled("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A");
                    block.SetFloat("_AlbedoGloss",albedoGloss ? 1 : 0);
                    block.SetFloat("_GlossScale",m.GetFloat(metalMap || albedoGloss ? "_GlossMapScale" : "_Glossiness"));
                    block.SetFloat("_Cutout",m.IsKeywordEnabled("_ALPHATEST_ON") ? m.GetFloat("_Cutoff") : 0);
                    block.SetFloat("_Blend",blend);
                    surfaces.Add(new Surface { renderer=renderer,mesh=mesh,subMesh=sub,
                        first=first,second=second,properties=block });
                }
            }
            if (limitReached)
                Debug.LogWarning($"Glim preview can update {MaxProbes} reflection probes. Some metal surfaces are outside this preview set.");
            if (probes.Count == 0) return;
            if (!context.previewAtlas)
            {
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(Path);
                if (!shader || !shader.isSupported) return;
                overlay = new Material(shader) {hideFlags=HideFlags.HideAndDontSave};
            }
            else if (SystemInfo.supportsComputeShaders && SystemInfo.supports2DArrayTextures &&
                     SystemInfo.SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat.ARGBHalf) &&
                     (SystemInfo.copyTextureSupport & (CopyTextureSupport.RTToTexture | CopyTextureSupport.DifferentTypes))
                     == (CopyTextureSupport.RTToTexture | CopyTextureSupport.DifferentTypes))
            {
                gloss = AssetDatabase.LoadAssetAtPath<ComputeShader>("Packages/io.github.z3y.glim/Editor/PreviewGloss.compute");
            }
            inputs = new Bindings.ReflectionProbeInput[probes.Count];
            cubes = quick = new Cubemap[probes.Count];
            allowDetail = probes.Count > 1;
            for (int i=0;i<probes.Count;i++){
                inputs[i]=Input(probes[i]);
                allowDetail &= (inputs[i].flags & 8u) != 0;
            }
        }

        Bindings.ReflectionProbeInput Input(ReflectionProbe p)
        {
            var background = p.backgroundColor.linear;
            return new Bindings.ReflectionProbeInput {
                origin=p.transform.position, near=p.nearClipPlane, far=p.farClipPlane,
                background=new Vector3(background.r,background.g,background.b),
                flags=(specular ? 1u : 0u) | (p.clearFlags==ReflectionProbeClearFlags.Skybox ? 2u : 0u) |
                      (gloss && probes.Count==1 && p.resolution>=128 ? 4u : 0u) |
                      (gloss && probes.Count>1 && p.resolution>=256 ? 8u : 0u)
            };
        }

        internal bool LayoutChanged(GlimLightmapper baker)
        {
            if (enabled != baker.bakeReflectionProbes || specular != baker.reflectionProbesSpecular) return true;
            if (inputs == null) return false;
            for (int i=0;i<inputs.Length;i++)
            {
                var p=probes[i];
                if (!p || !p.isActiveAndEnabled || p.mode != ReflectionProbeMode.Baked) return true;
                var b=Input(p);
                var a=inputs[i];
                if (a.origin!=b.origin || a.flags!=b.flags || a.near!=b.near || a.far!=b.far || a.background!=b.background) return true;
            }
            return false;
        }

        internal unsafe void SendLayout()
        {
            if (sent || inputs == null) return;
            fixed (Bindings.ReflectionProbeInput* p = inputs)
                sent = Bindings.app_preview_set_reflections(p,(uint)inputs.Length);
        }

        internal unsafe void Copy(Bindings.PreviewFrame frame, Bindings.PreviewTiming timing, Bindings.ReflectionInfo info)
        {
            if (info.count==0 || info.sequence==sequence) return;
            if (inputs==null || info.count!=inputs.Length || info.samples==0 ||
                (info.side!=64 && !(info.side==128 && info.count==1 && (inputs[0].flags & 4u)!=0) &&
                 !(allowDetail && info.side==256 && info.samples==256)))
                throw new InvalidOperationException("Incompatible live reflection frame.");
            int side=(int)info.side, bytes=side*side*8;
            // Only original materials can opt in. Retain the fast set so
            // returning to sample one on an edit needs no new textures.
            if (side==256 && fine==null) fine=new Cubemap[probes.Count];
            cubes=side==256 ? fine : quick;
            byte* src=(byte*)frame.pixels + (long)frame.width*frame.height*8;
            for (int i=0;i<cubes.Length;i++)
            {
                if (!cubes[i])
                    cubes[i]=new Cubemap(side,TextureFormat.RGBAHalf,true) {
                        hideFlags=HideFlags.HideAndDontSave, name="Glim live " + probes[i].name,
                        filterMode=FilterMode.Trilinear, wrapMode=TextureWrapMode.Clamp
                    };
                for (int f=0;f<6;f++)
                {
                    var dst=cubes[i].GetPixelData<byte>(0,(CubemapFace)f);
                    if (dst.Length!=bytes) throw new InvalidOperationException("Reflection face size mismatch.");
                    UnsafeUtility.MemCpy(NativeArrayUnsafeUtility.GetUnsafePtr(dst),src,bytes);
                    src+=bytes;
                }
            }
            pending=true;
            Samples=info.samples;
            sequence=info.sequence;
            Revision=timing.revision;
        }

        internal void Apply()
        {
            if (!pending) return;
            foreach (var cube in cubes)
            {
                cube.Apply(true, false);
                if (gloss) {
                    if(cubes==fine) Filter(cube,ref fineFilter);
                    else Filter(cube,ref quickFilter);
                }
            }
            pending=false;
            // The faces change in place. Only a new probe layout needs fresh
            // material bindings, never an ordinary repaint or a lamp drag.
            if (bound) return;
            foreach (var surface in surfaces)
            {
                Bind(surface.properties,surface.first,"");
                if (surface.second>=0) Bind(surface.properties,surface.second,"B");
            }
            bound=true;
        }

        void Filter(Cubemap cube, ref RenderTexture filtered)
        {
            // Convolve every rough mip from the original data before the
            // optional fine-level noise filter is copied back.
            int firstMip = cube.width==256 ? 0 : 1;
            if (!filtered)
            {
                filtered = new RenderTexture(cube.width>>firstMip, cube.height>>firstMip, 0,
                    RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                {
                    name = "Glim reflection mips", hideFlags = HideFlags.HideAndDontSave,
                    dimension = TextureDimension.Tex2DArray, volumeDepth = 6, useMipMap = true,
                    autoGenerateMips = false, enableRandomWrite = true
                };
            }
            if (!filtered.IsCreated() && !filtered.Create()) return;
            gloss.SetInt("_Side", cube.width);
            gloss.SetTexture(0, "_Source", cube);
            for (int mip = firstMip; mip < cube.mipmapCount; mip++)
            {
                int groups = ((cube.width >> mip) + 7) / 8;
                gloss.SetInt("_Mip", mip);
                gloss.SetTexture(0, "_Filtered", filtered, mip - firstMip);
                gloss.Dispatch(0, groups, groups, 6);
            }
            for (int mip = firstMip; mip < cube.mipmapCount; mip++)
                for (int face = 0; face < 6; face++)
                    Graphics.CopyTexture(filtered, face, mip - firstMip, cube, face, mip);
        }

        void Bind(MaterialPropertyBlock block, int index, string suffix)
        {
            var p=probes[index];
            if (!p) return;
            var pos=p.transform.position;
            block.SetTexture("_Environment"+suffix,cubes[index]);
            block.SetVector("_Origin"+suffix,new Vector4(pos.x,pos.y,pos.z,p.boxProjection?1:0));
            block.SetVector("_BoxMin"+suffix,p.bounds.min);
            block.SetVector("_BoxMax"+suffix,p.bounds.max);
            block.SetFloat("_Intensity"+suffix,p.intensity);
        }

        internal void BindOriginal(ulong revision)
        {
            if (overlay || ReadyCount == 0 || pending || Revision != revision) return;
            for (int i = 0; i < probes.Count; i++)
            {
                var p = probes[i];
                if (!p || !p.isActiveAndEnabled || p.mode != ReflectionProbeMode.Baked || !cubes[i]) continue;
                borrowed.Add((p, p.bakedTexture, cubes[i]));
                p.bakedTexture = cubes[i];
            }
        }

        internal void RestoreOriginal()
        {
            foreach (var (p, original, live) in borrowed)
                if (p && p.bakedTexture == live) p.bakedTexture = original;
            borrowed.Clear();
        }

        internal void Draw(Camera camera, ulong revision, PreviewSceneSync sync)
        {
            if (!camera || !overlay || ReadyCount==0 || Revision!=revision || pending) return;
            if (current!=camera)
            {
                RestoreDepth();
                current=camera;
                requestedDepth=(current.depthTextureMode & DepthTextureMode.Depth)==0;
            }
            current.depthTextureMode |= DepthTextureMode.Depth;
            foreach (var surface in surfaces)
            {
                var r=surface.renderer;
                if (!r || !r.enabled || !r.gameObject.activeInHierarchy || !surface.mesh ||
                    !probes[surface.first] || SceneVisibilityManager.instance.IsHidden(r.gameObject)) continue;
                if (surface.second>=0 && !probes[surface.second]) continue;
                Graphics.DrawMesh(surface.mesh,sync.DisplayPose(r),overlay,r.gameObject.layer,camera,
                    surface.subMesh,surface.properties,false,false,false);
            }
        }

        void RestoreDepth()
        {
            if (requestedDepth && current) current.depthTextureMode &= ~DepthTextureMode.Depth;
            current=null;
            requestedDepth=false;
        }

        public void Dispose()
        {
            RestoreOriginal();
            RestoreDepth();
            foreach (var filtered in new[]{quickFilter,fineFilter})
                if (filtered) { filtered.Release(); Object.DestroyImmediate(filtered); }
            if (quick!=null) foreach (var cube in quick) if (cube) Object.DestroyImmediate(cube);
            if (fine!=null) foreach (var cube in fine) if (cube) Object.DestroyImmediate(cube);
            if (overlay) Object.DestroyImmediate(overlay);
        }
    }
}
