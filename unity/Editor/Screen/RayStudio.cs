// Copyright 2026 克里斯提亚娜
using System;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glim
{
    internal static partial class RayStudio
    {
        [DllImport("glim",CallingConvention=CallingConvention.Cdecl)]
        static extern void app_preview_request_irradiance(Bindings.PreviewCamera cam,uint width,uint height,ulong view,uint step,ulong revision);

        [DllImport("glim",CallingConvention=CallingConvention.Cdecl)]
        static extern void app_preview_request_surround(Bindings.PreviewCamera cam,uint width,uint height,ulong view,uint step,ulong revision,uint face);
        // Keep the last submitted view and its six surrounding faces paired.
        // The host's incoming texture can be replaced before the next repaint.
        static RenderTexture packed;
        static int displayedFace,displayedWidth,displayedHeight;
        static uint lastSample;
        internal static bool UseSurround=true;
        internal static bool Refine=true;
        internal static uint AutoSwitch = 8, FilterEvery = 8;
        internal static int SurroundSize = 160;

        static int face;

        static readonly RenderTexture[] buffers=new RenderTexture[10];
        static readonly RenderTargetIdentifier[] mrt=new RenderTargetIdentifier[6];
        static readonly int[] indices={2,3,4,5,6,7};
        static readonly int Extent=Shader.PropertyToID("_GlimPerPixelSize");
        public static RenderTexture Buffer(int i)=>buffers[i];
        static Camera camera;
        static Material guide;
        const CameraEvent At=CameraEvent.BeforeForwardOpaque;
        const CameraEvent Off=CameraEvent.AfterForwardOpaque;
        static CommandBuffer commands,cleanup,work;
        static Bindings.PreviewCamera requestedCamera;
        static Quaternion requestedRotation;
        static IntPtr callback;
        static Frame frame;
        static Matrix4x4 previous,askedView,askedProjection;
        static ulong generation,received,recorded,light,traceLight;
        static int width,height,config,mean;
        static uint submitted;
        static bool history;
        static string error;
        public static uint Presented {get;private set;}
        public static ulong Generation=>generation;
        internal static uint FilteredAt {get;private set;}
        // A batch comparison can pause sampling without changing the target or resetting history.
        internal static uint HoldAt=uint.MaxValue;
        internal static float BatchScale=1f;
        public static int SequenceRestarts {get;private set;}
        internal const int AutoMode=5;
        internal static int Selected {get;private set;}=AutoMode;
        // Decide from the sample belonging to this view, never the previous pose.
        static int FilterFor(uint count){
            if(Selected!=AutoMode)return Selected;
            uint target=Math.Max(1u,Math.Min(HoldAt,ScenePreview.Samples));
            if(count>=Math.Min(AutoSwitch,target) && (count>1 || !CanRR))return OidnMode;
            return CanRR?2:1;
        }
        public static int Mode {get=>FilterFor(submitted);private set=>Selected=value;}
        public static bool Active {get;private set;}
        static RayStudio(){
            AssemblyReloadEvents.beforeAssemblyReload+=ShutdownScreen;
            EditorApplication.quitting+=ShutdownScreen;
        }
        internal static bool CanStart=>!EditorApplication.isPlayingOrWillChangePlaymode &&
            Application.platform==RuntimePlatform.WindowsEditor &&
            SystemInfo.graphicsDeviceType==GraphicsDeviceType.Direct3D11 &&
            SystemInfo.supportedRenderTargetCount>=6;

        internal static void SetMode(int mode){
            if(mode==2 && !CanRR)mode=AutoMode;
            Selected=mode>=0 && mode<=AutoMode?mode:AutoMode;
            oidnError=null;
            SceneView.RepaintAll();
        }
        public static bool StartScreen(){
            if(Active)return true;
            if(!CanStart)return false;
            Camera.onPostRender+=After;
            if (Selected == AutoMode) oidnError=null;
            error=null; Active=true; SequenceRestarts=0; light=0; width=0; height=0;

            CourtMotion.Reset();

            return true;
        }
        public static void EndScreen(){
            if(!Active)return;
            Camera.onPostRender-=After;
            Release();

            CourtMotion.ForgetUpload();

            Active=false; received=recorded=light=traceLight=0; Presented=submitted=0;
            Shader.SetGlobalVector(Extent,Vector4.zero);
        }
        // Ask for one new path at a time. The native readback carries the view
        // generation, so a late frame cannot be relabelled as a new camera.
        internal static void Request(Camera cam,GlimLightmapper baker){
            PollOidn();
            float scale=Application.isBatchMode?BatchScale:ScenePreview.Scale;
            int w=Mathf.Clamp(Mathf.RoundToInt(cam.pixelWidth*scale),1,8192);
            int h=Mathf.Clamp(Mathf.RoundToInt(cam.pixelHeight*scale),1,8192);
            var ao=new SurfaceAO(baker,true);
            int key=HashCode.Combine(ScenePreview.Samples,ScenePreview.EffectiveBounces(baker),baker.indirectMultiplier,
                ao.strength,ao.radius,AutoSwitch,FilterEvery);
            int extra=0;

            if(!cam.orthographic && UseSurround)
                extra=Math.Min(SurroundSize,Math.Min(w/6,Math.Min(h/4,8192-h)))/8*8;

            bool reset=key!=config || light!=ScenePreview.SentRevision || w!=width || h!=height || extra!=face;

            reset|=CourtMotion.Update(cam,ScenePreview.SentRevision,w,h,extra);

            if(reset){
                history=false;
                face=extra;
                width=w;height=h;config=key;light=ScenePreview.SentRevision;
            }
            RequestPose(cam,reset);
        }
        static void RequestPose(Camera cam,bool reset){
            bool moved=askedView!=cam.worldToCameraMatrix || askedProjection!=cam.projectionMatrix;
            // Keep one first sample in flight. Cancelling it every editor tick can
            // starve the tracer for the entire duration of a right-button turn.
            // Light, size and integrator changes always supersede that request.
            if(reset || (moved && recorded==generation)){
                askedView=cam.worldToCameraMatrix;askedProjection=cam.projectionMatrix;
                // Unity's matrix comparison has a tolerance. Reuse the very same
                // camera bits within one view, as the tracer compares them exactly.
                var t=cam.transform;
                requestedRotation=t.rotation;
                requestedCamera=new Bindings.PreviewCamera{position=t.position,forward=t.forward,
                    up=t.up,fov=cam.fieldOfView,ortho_size=cam.orthographic?cam.orthographicSize:0f};
                ++generation;Presented=submitted=0;
            }
            uint next=Math.Min(Presented+1,Math.Min(HoldAt,Math.Max(1u,ScenePreview.Samples)));
            // Give the next lamp or mesh edit priority over a second sample.
            // Keep the first sample immediate and leave camera motion alone.
            if(MetalScreen.Pace && light>1 && GUIUtility.hotControl!=0 && Presented==1 && !moved &&
               System.Diagnostics.Stopwatch.GetTimestamp()-ScenePreview.SentAt <
               System.Diagnostics.Stopwatch.Frequency/16)next=1;

            if(face>0){
                app_preview_request_surround(requestedCamera,(uint)CourtMotion.Width,(uint)CourtMotion.Height,
                    generation,next,light,(uint)CourtMotion.Face);
                return;
            }

            app_preview_request_irradiance(requestedCamera,(uint)width,(uint)height,generation,next,light);
        }
        internal static void Received(){received=generation;}
        // Screen requests are pose-specific. Finish a single matching sample before
        // superseding it. A light count change (on/off) bypasses this backpressure.
        internal static bool AwaitLight(ulong revision,long sent) =>
            Active && revision!=0 && traceLight!=revision &&
            System.Diagnostics.Stopwatch.GetTimestamp()-sent < System.Diagnostics.Stopwatch.Frequency/10;
        static void After(Camera cam){
            if(cam==camera && recorded==generation && commands!=null && commands.sizeInBytes>0)
                { Presented=submitted; MetalScreen.PostRender(traceLight,submitted); }
        }
    }
}
