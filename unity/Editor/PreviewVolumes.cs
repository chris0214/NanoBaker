// Copyright 2026 克里斯提亚娜
using System;
using UnityEngine;
#if LIGHT_VOLUMES_3
using System.Collections.Generic;
using System.Linq;
using Unity.Collections.LowLevel.Unsafe;
using UnityEditor;
using UnityEngine.Rendering;
using VRCLightVolumes;
using Object = UnityEngine.Object;
#endif

namespace Glim
{
    // The scene keeps its baked textures. Only the preview camera sees the temporary atlas.
    internal sealed class PreviewVolumes : IDisposable
    {
        public ulong Revision { get; private set; }
        public uint Samples { get; private set; }
        public int ReadyCount { get; private set; }
#if LIGHT_VOLUMES_3
        const int MaxPoints = 8192;
        const int MaxAtlasPixels = 1024 * 1024;
        static readonly int AtlasID = Shader.PropertyToID("_UdonLightVolume");
        static readonly int MaskID = Shader.PropertyToID("_GlimReceiverDepth");
        static readonly int DepthTestID = Shader.PropertyToID("_GlimDepthTest");
        const string EdgeKeyword = "GLIM_RECEIVER_EDGES";

        sealed class Block
        {
            public LightVolumeInstance source;
            public Matrix4x4 transform;
            public Vector3Int size;
            public Vector4 uv0, uv1, uv2;
            public Vector3 tone;
            public Quaternion inverse;
            public int first;
            public int[] origin;
        }

        readonly List<Block> blocks = new();
        readonly List<(Renderer renderer,int subMesh)> receivers = new();
        bool originalMaterials;
        LightVolumeManager manager;
        Texture3D baked, atlas;
        Bindings.SHProbe[] points;
        Color[] pixels;
        int[] indices;
        uint target;
        float deringing;
        ulong sequence;
        bool pending, addedDepth;
        Material depthMaterial;
        Camera current;
        CommandBuffer before, after;
        RenderTexture mask;

        static Vector3 Tone(LightVolumeInstance lv) => new(lv.Shadows,lv.Highlights,lv.Exposure);
        static float Window(GlimLightmapper b) => b.lightProbeDeringing ? b.deringingIntensity : 0;

        internal void Initialize(BakeContext context, GlimLightmapper baker, PreviewSceneSync sync)
        {
            if (GraphicsSettings.currentRenderPipeline || QualitySettings.activeColorSpace!=ColorSpace.Linear ||
                baker.lightProbeSamples==0 || context.probePositions.Count!=0) return;
            var roots=context.scene.GetRootGameObjects();
            var managers=roots.SelectMany(o=>o.GetComponentsInChildren<LightVolumeManager>())
                .Where(m=>m.isActiveAndEnabled).ToArray();
            if (managers.Length!=1) return;
            manager=managers[0];
            originalMaterials=context.previewAtlas;
            bool transparentReceiver=false;
            foreach (var r in roots.SelectMany(o=>o.GetComponentsInChildren<Renderer>()))
            {
                if (!r.enabled || r.forceRenderingOff || !(r is SkinnedMeshRenderer || r is MeshRenderer)) continue;
                var materials=r.sharedMaterials;
                for (int i=0;i<materials.Length;i++)
                {
                    var m=materials[i];
                    if (!m) continue;
                    bool optedIn=string.Equals(m.GetTag("GlimVolumeReceiver",false),"True",StringComparison.OrdinalIgnoreCase);
                    if (m.renderQueue>(int)RenderQueue.GeometryLast)
                    {
                        // Forward alpha can sample the live volume, but a fog
                        // box must never punch a solid hole in receiver depth.
                        transparentReceiver |= originalMaterials && optedIn;
                        continue;
                    }
                    if (!(r is SkinnedMeshRenderer) && !optedIn) continue;
                    receivers.Add((r,i));
                }
            }
            if (receivers.Count==0 && !transparentReceiver) return;
            baked=manager.LightVolumeAtlas as Texture3D;
            if (!baked || !BuildLayout(context))
            {
                Debug.LogWarning("Glim: 角色光预览需要已有的 Light Volumes 3 图集。请检查采光点数量、重复贴图区块和分辨率，然后烘焙一次。");
                return;
            }
            if (!originalMaterials)
            {
                var shader=AssetDatabase.LoadAssetAtPath<Shader>("Packages/io.github.z3y.glim/Editor/PreviewReceiverDepth.shader");
                if (!shader || !shader.isSupported) throw new InvalidOperationException("Missing Glim volume receiver shader");
                depthMaterial=new Material(shader) {hideFlags=HideFlags.HideAndDontSave};
            }
            atlas=new Texture3D(baked.width,baked.height,baked.depth,TextureFormat.RGBAHalf,false) {
                name="Glim live light volume",hideFlags=HideFlags.HideAndDontSave,
                filterMode=baked.filterMode,wrapMode=baked.wrapMode
            };
            lights=sync.SceneLights;
            target=baker.lightProbeSamples;
            deringing=Window(baker);
        }

        bool BuildLayout(BakeContext ctx)
        {
            int w=baked.width,h=baked.height,d=baked.depth;
            if ((long)w*h*d>MaxAtlasPixels || manager.LightVolumeInstances==null) return false;
            var used=new HashSet<int>();
            var mapped=new List<int>();
            var positions=new List<Vector4>();
            var atlasSize=new Vector3(w,h,d);
            foreach (var v in manager.LightVolumeInstances)
            {
                if (!v || !v.isActiveAndEnabled || !v.Bake || v.gameObject.scene!=ctx.scene ||
                    !v.Texture0 || !v.Texture1 || !v.Texture2 ||
                    Quaternion.Angle(v.transform.rotation*v.InvBakedRotation,Quaternion.identity)>.05f) return false;
                var s=v.Resolution;
                if (s.x<1 || s.y<1 || s.z<1 || s.x>w || s.y>h || s.z>d ||
                    positions.Count+(long)s.x*s.y*s.z>MaxPoints) return false;
                var b=new Block { source=v,transform=v.transform.localToWorldMatrix,size=s,
                    uv0=v.BoundsUvwMin0,uv1=v.BoundsUvwMin1,uv2=v.BoundsUvwMin2,
                    tone=Tone(v),inverse=v.InvBakedRotation,first=positions.Count,origin=new int[3] };
                if (Vector3Int.RoundToInt(Vector3.Scale(new Vector3(b.uv0.w,b.uv1.w,b.uv2.w),atlasSize))!=s) return false;
                var uv=new[]{b.uv0,b.uv1,b.uv2};
                for (int c=0;c<3;c++)
                {
                    var o=Vector3Int.RoundToInt(Vector3.Scale(uv[c],atlasSize));
                    if (o.x<1 || o.y<1 || o.z<1 || o.x+s.x>=w || o.y+s.y>=h || o.z+s.z>=d) return false;
                    b.origin[c]=o.x+w*(o.y+h*o.z);
                }
                // One border voxel on all sides. Never write a shared/deduplicated island twice.
                for (int z=-1;z<=s.z;z++)
                for (int y=-1;y<=s.y;y++)
                for (int x=-1;x<=s.x;x++)
                {
                    int i=b.first+Mathf.Clamp(x,0,s.x-1)+s.x*(Mathf.Clamp(y,0,s.y-1)+s.y*Mathf.Clamp(z,0,s.z-1));
                    mapped.Add(i);
                    for (int c=0;c<3;c++)
                    {
                        int dest=b.origin[c]+x+w*(y+h*z);
                        if (!used.Add(dest)) return false;
                        mapped.Add(dest);
                    }
                }
                positions.AddRange(Bake.GenerateProbeVolume(v.transform.position,v.transform.lossyScale,v.transform.rotation,s));
                blocks.Add(b);
            }
            if (positions.Count==0) return false;
            ctx.probePositions.AddRange(positions);
            points=new Bindings.SHProbe[positions.Count];
            indices=mapped.ToArray();
            pixels=new Color[w*h*d];
            return true;
        }

        // A newly added baked light still has realtime output until its first bake.
        // Glim already includes it in the volume. Keep it out of this camera's
        // forward light list for culling only and restore Unity's exact output.
        IReadOnlyList<Light> lights;
        readonly List<(Light light, LightBakingOutput output)> savedLights = new();

        void BeforeCull(Camera camera)
        {
            RestoreLights();
            if (camera!=current || !current) return;
            try
            {
                for (int i=0;i<lights.Count;++i)
                {
                    var light=lights[i];
                    if (!light || !light.isActiveAndEnabled || light.lightmapBakeType!=LightmapBakeType.Baked) continue;
                    var output=light.bakingOutput;
                    if (output.isBaked && output.lightmapBakeType==LightmapBakeType.Baked) continue;
                    savedLights.Add((light,output));
                    output.isBaked=true;
                    output.lightmapBakeType=LightmapBakeType.Baked;
                    light.bakingOutput=output;
                }
            }
            catch
            {
                RestoreLights();
                throw;
            }
        }

        void AfterCull(Camera camera)
        {
            if (camera==current) RestoreLights();
        }

        void RestoreLights()
        {
            foreach (var (light,output) in savedLights)
                if (light) light.bakingOutput=output;
            savedLights.Clear();
        }

        internal bool LayoutChanged(GlimLightmapper baker)
        {
            // Also cover a render aborted between pre-cull and pre-render.
            RestoreLights();
            if (!atlas) return false;
            if (!manager || !manager.isActiveAndEnabled || manager.LightVolumeAtlas!=baked ||
                manager.LightVolumeInstances==null || manager.LightVolumeInstances.Length!=blocks.Count ||
                target!=baker.lightProbeSamples || deringing!=Window(baker)) return true;
            for (int i=0;i<blocks.Count;i++)
            {
                var b=blocks[i];
                var v=b.source;
                if (!v || !v.isActiveAndEnabled || !v.Bake || v!=manager.LightVolumeInstances[i] ||
                    v.gameObject.scene!=baker.gameObject.scene || v.Resolution!=b.size ||
                    v.transform.localToWorldMatrix!=b.transform || v.InvBakedRotation!=b.inverse ||
                    v.BoundsUvwMin0!=b.uv0 || v.BoundsUvwMin1!=b.uv1 || v.BoundsUvwMin2!=b.uv2 ||
                    Tone(v)!=b.tone) return true;
            }
            return false;
        }

        internal unsafe void Copy(Bindings.PreviewFrame frame, Bindings.PreviewTiming timing,
            Bindings.ReflectionInfo faces, Bindings.VolumeInfo info)
        {
            if (info.count==0 || info.sequence==sequence) return;
            if (points==null || info.count!=points.Length || info.samples==0 || sizeof(Bindings.SHProbe)!=160)
                throw new InvalidOperationException("Incompatible light volume readback");
            long offset=8L*frame.width*frame.height+48L*faces.count*faces.side*faces.side;
            fixed (Bindings.SHProbe* dst=points)
                UnsafeUtility.MemCpy(dst,(byte*)frame.pixels+offset,(long)points.Length*sizeof(Bindings.SHProbe));
            sequence=info.sequence;
            Samples=info.samples;
            Revision=timing.revision;
            pending=true;
        }

        static Vector3 Correct(Vector3 v, float low, float gain)
        {
            float length=v.magnitude;
            return length<1e-6f ? Vector3.zero : v*(Mathf.Max(0,length-low)*gain/length);
        }

        internal void Apply()
        {
            if (!pending) return;
            // Same Y, Z, X coefficient order and directional clamp as the LV 3 atlas builder.
            foreach (var b in blocks)
            {
                float low=-.5f*b.tone.x;
                float gain=Mathf.Pow(2,b.tone.z)/Mathf.Max(1e-6f,1-.5f*b.tone.y-low);
                int end=b.first+b.size.x*b.size.y*b.size.z;
                for (int i=b.first;i<end;i++)
                {
                    ref var p=ref points[i];
                    var r=Correct(LVUtils.DeringSingleSH(p.L0.x,new Vector3(p.L11.x,p.L1_1.x,p.L10.x)),low,gain);
                    var g=Correct(LVUtils.DeringSingleSH(p.L0.y,new Vector3(p.L11.y,p.L1_1.y,p.L10.y)),low,gain);
                    var blue=Correct(LVUtils.DeringSingleSH(p.L0.z,new Vector3(p.L11.z,p.L1_1.z,p.L10.z)),low,gain);
                    p.L0=Correct(p.L0,low,gain);
                    p.L11=r; p.L1_1=g; p.L10=blue;
                }
            }
            for (int j=0;j<indices.Length;j+=4)
            {
                ref var p=ref points[indices[j]];
                pixels[indices[j+1]]=new Color(p.L0.x,p.L0.y,p.L0.z,p.L11.z);
                pixels[indices[j+2]]=new Color(p.L11.x,p.L1_1.x,p.L10.x,p.L1_1.z);
                pixels[indices[j+3]]=new Color(p.L11.y,p.L1_1.y,p.L10.y,p.L10.z);
            }
            atlas.SetPixels(pixels);
            atlas.Apply(false,false);
            ReadyCount=points.Length;
            pending=false;
        }

        internal void PrepareCamera(Camera camera,Material screen,ulong revision)
        {
            bool active = atlas && ReadyCount>0 && Revision==revision && camera && baked &&
                camera.pixelWidth>0 && camera.pixelHeight>0 &&
                Shader.GetGlobalTexture(AtlasID)==baked && !GraphicsSettings.currentRenderPipeline;
            bool needMask=active && !originalMaterials;
            if (screen.IsKeywordEnabled(EdgeKeyword)!=needMask)
            {
                if (needMask) screen.EnableKeyword(EdgeKeyword);
                else screen.DisableKeyword(EdgeKeyword);
                screen.SetInt(DepthTestID,(int)(needMask ? CompareFunction.LessEqual : CompareFunction.Always));
            }
            if (!active)
            {
                Detach();
                return;
            }
            if (current!=camera || (needMask && (!mask || mask.width!=camera.pixelWidth || mask.height!=camera.pixelHeight)))
            {
                Detach();
                current=camera;
                addedDepth=(current.depthTextureMode & DepthTextureMode.Depth)==0;
                // PreviewMaterialAtlas already handles baked lights in this mode.
                if (needMask)
                {
                    Camera.onPreCull+=BeforeCull;
                    Camera.onPreRender+=AfterCull;
                    mask=new RenderTexture(camera.pixelWidth,camera.pixelHeight,24,RenderTextureFormat.RFloat,RenderTextureReadWrite.Linear) {
                        name="Glim receiver depth",hideFlags=HideFlags.HideAndDontSave,filterMode=FilterMode.Point,wrapMode=TextureWrapMode.Clamp
                    };
                    mask.Create();
                }
                before=new CommandBuffer {name="Glim preview light volumes"};
                after=new CommandBuffer {name="Glim restore light volumes"};
                current.AddCommandBuffer(CameraEvent.BeforeForwardOpaque,before);
                current.AddCommandBuffer(CameraEvent.AfterForwardAlpha,after);
            }
            current.depthTextureMode|=DepthTextureMode.Depth;
            before.Clear();
            after.Clear();
            before.SetGlobalTexture(AtlasID,atlas);
            after.SetGlobalTexture(AtlasID,baked);
            if (!needMask) return;
            before.SetRenderTarget(mask);
            before.ClearRenderTarget(true,true,new Color(-1,0,0,0));
            foreach (var (r,subMesh) in receivers)
            {
                if (!r || !r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff ||
                    (camera.cullingMask & (1<<r.gameObject.layer))==0 || SceneVisibilityManager.instance.IsHidden(r.gameObject)) continue;
                before.DrawRenderer(r,depthMaterial,subMesh,0);
            }
            before.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            screen.SetTexture(MaskID,mask);
        }

        internal void Detach()
        {
            Camera.onPreCull-=BeforeCull;
            Camera.onPreRender-=AfterCull;
            RestoreLights();
            if (current)
            {
                if (addedDepth) current.depthTextureMode&=~DepthTextureMode.Depth;
                if (before!=null) current.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque,before);
                if (after!=null) current.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha,after);
            }
            before?.Release();
            after?.Release();
            before=after=null;
            current=null;
            if (mask) Object.DestroyImmediate(mask);
            mask=null;
        }

        public void Dispose()
        {
            Detach();
            if (atlas) Object.DestroyImmediate(atlas);
            if (depthMaterial) Object.DestroyImmediate(depthMaterial);
        }
#else
        internal void Initialize(BakeContext ctx,GlimLightmapper baker,PreviewSceneSync sync) {}
        internal bool LayoutChanged(GlimLightmapper baker) => false;
        internal void Copy(Bindings.PreviewFrame frame, Bindings.PreviewTiming timing,
            Bindings.ReflectionInfo faces, Bindings.VolumeInfo info) {}
        internal void Apply() {}
        internal void PrepareCamera(Camera camera,Material screen,ulong revision) {}
        internal void Detach() {}
        public void Dispose() {}
#endif
    }
}
