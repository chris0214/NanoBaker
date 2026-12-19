// Copyright 2026 克里斯提亚娜
using UnityEngine;
using UnityEngine.Rendering;
using UnityEditor;
using System;
using System.Runtime.InteropServices;
using Object=UnityEngine.Object;

namespace Glim
{
    internal static class CourtMotion {
        const string Key="Glim.Preview.CameraMotion";
        internal static int HoldMs = 180;
        internal static int DragScale = 2;
        static double HoldSeconds => HoldMs * .001;
        static bool enabled=EditorPrefs.GetBool(Key,false);
        internal static int MotionThreshold = 900000;
        internal static bool Enabled {
            get=>enabled;
            set{enabled=value;if(!Application.isBatchMode)EditorPrefs.SetBool(Key,value);}
        }
        internal static int Width,Height,Face;
        internal static bool Reduced {get;private set;}
        internal static bool Compact {get;private set;}
        static int lastWidth,lastHeight;
        static Matrix4x4 previousView,previousProjection;
        static ulong lastRevision;
        static double lastEdit;
        static Camera dragCamera;
        static double dragTime;
        static Material resolve;
        static Texture2D spare;
        static bool warm;
        static bool unavailable;
        static bool legacyOidn;
        [DllImport("GlimScreenOIDN",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern int QueueOIDNRegion(string path,IntPtr color,IntPtr albedo,IntPtr normal,
                                         IntPtr output,int w,int h,int compact);
        internal static int QueueFilter(string path,IntPtr color,IntPtr albedo,IntPtr normal,
                                        IntPtr output,int activeWidth,int activeHeight){
            // The displayed image may be a cached sample during a toolbar switch.
            // Use its actual recorded size, not that of the next requested trace.
            var target=RayStudio.Buffer(0);
            bool compact=activeWidth!=target.width || activeHeight!=target.height;
            if(legacyOidn || !compact && (!enabled || Face==0 || target.width*target.height<MotionThreshold))
                return 0;
            if(!compact)MotionSize(target.width,target.height,Face,out activeWidth,out activeHeight,out _);
            try{
                return QueueOIDNRegion(path,color,albedo,normal,output,activeWidth,activeHeight,compact?1:0);
            }catch(EntryPointNotFoundException){
                legacyOidn=true;
                return 0;
            }
        }

        internal static void Reset(){
            Width=Height=Face=lastWidth=lastHeight=0;
            dragCamera=null;
            lastEdit=double.NegativeInfinity;
            Reduced=Compact=unavailable=false;
        }
        internal static void ForgetUpload(){
            dragCamera=null;
            if(spare)Object.DestroyImmediate(spare);
            spare=null;
        }
        // The Unity host owns its current upload. Hold at most one other size while
        // the preview is open, so that resizing does not destroy an in-flight texture.
        internal static void SwapUpload(ref Texture2D current,int w,int h){
            if(!current || (current.width==w && current.height==h))return;
            if(spare && spare.width==w && spare.height==h){
                var next=spare;spare=current;current=next;
            }else{
                ForgetUpload();
                if(Reduced){spare=current;current=null;}
            }
        }
        internal static void Release(){
            if(resolve)Object.DestroyImmediate(resolve);
            resolve=null;warm=false;
        }
        static void MotionSize(int width,int height,int face,out int w,out int h,out int f){
            int Scale(int size) => (size * DragScale + (DragScale+1)/2) / (DragScale+1);
            w=Scale(width);h=Scale(height);
            f=Mathf.Min(face,w/6)/8*8;
        }
        internal static bool Update(Camera cam,ulong revision,int width,int height,int face){
            double now=EditorApplication.timeSinceStartup;
            bool moved=previousView!=cam.worldToCameraMatrix ||
                previousProjection!=cam.projectionMatrix;
            lastRevision=revision;
            previousView=cam.worldToCameraMatrix;previousProjection=cam.projectionMatrix;
            bool canReduce=enabled && !ScenePreview.ObjectInMotion && !unavailable && face>0 && width*height>=MotionThreshold &&
                width==lastWidth && height==lastHeight;
            lastWidth=width;lastHeight=height;
            bool recent=now-lastEdit<HoldSeconds;
            // Unity's Move tool can write the transform just after duringSceneGui.
            // Match a captured drag with a change on this tick or the very next
            // tick (including a quick MouseUp). Never downscale for input alone.
            var scene=SceneView.currentDrawingSceneView;
            bool dragging=canReduce && scene && scene.camera==cam &&
                Event.current?.rawType==EventType.MouseDrag && GUIUtility.hotControl!=0;
            bool fromDrag=dragging || (dragCamera==cam && now-dragTime<HoldSeconds);
            dragCamera=dragging && !moved ? cam : null;
            if(dragging)dragTime=now;
            Reduced=canReduce && ((moved && fromDrag) || (recent && (Reduced||moved)));
            if(!canReduce)lastEdit=double.NegativeInfinity;
            else if(moved)lastEdit=now;
            int w=width,h=height,f=face;
            if(Reduced){
                MotionSize(width,height,face,out w,out h,out f);
                if(f==0){Reduced=false;w=width;h=height;f=face;}
            }
            bool compact=Reduced && RayStudio.CudaOidn && RayStudio.Mode==RayStudio.OidnMode;
            bool changed=w!=Width || h!=Height || f!=Face || compact!=Compact;
            Compact=compact;
            Width=w;Height=h;Face=f;
            return changed;
        }
        internal static void Build(){
            var shader=Shader.Find("Hidden/Glim/CourtMotion");
            unavailable=!shader||!shader.isSupported;
            if(!unavailable){
                resolve=new Material(shader){hideFlags=HideFlags.HideAndDontSave};
                warm=true;
            }
        }
        internal static void Copy(CommandBuffer cmd,Texture2D source,RenderTexture target){
            // Warm both paths with their actual formats and viewport. The regular
            // full-size copies below and in RayStudio replace both scratch outputs
            // before any history or denoiser reads them.
            if(warm && enabled && Width*Height>=MotionThreshold && Face>0){
                warm=false;
                MotionSize(Width,Height,Face,out int w,out int h,out int f);
                if(f>0 && !spare){
                    spare=new Texture2D(w,h+f,TextureFormat.RGBAHalf,false,true){
                        name="Glim Preview",hideFlags=HideFlags.HideAndDontSave,
                        wrapMode=TextureWrapMode.Clamp,filterMode=FilterMode.Bilinear};
                    spare.Apply(false,false);
                    var depth=RayStudio.Buffer(6);
                    cmd.SetRenderTarget(depth);
                    cmd.ClearRenderTarget(false,true,Color.white);
                    cmd.SetGlobalVector("_CourtGrid",new Vector4(w,h,Width,Height));
                    cmd.SetGlobalVector("_CourtLens",new Vector4(1,1,f,0));
                    cmd.SetGlobalTexture("_CourtDepth",depth);
                    cmd.Blit(spare,target,resolve,0);
                    cmd.Blit(spare,RayStudio.Buffer(0),resolve,1);
                    cmd.SetGlobalTexture("_CourtDepth",Texture2D.blackTexture);
                }
            }
            cmd.CopyTexture(source,target);
        }
        internal static void Expand(CommandBuffer cmd,Texture2D source,RenderTexture target,
                                    RenderTexture z,Matrix4x4 proj){
            cmd.SetGlobalVector("_CourtGrid",new Vector4(Width,Height,z.width,z.height));
            cmd.SetGlobalVector("_CourtLens",new Vector4(1/proj.m00,1/proj.m11,Face,0));
            cmd.SetGlobalTexture("_CourtDepth",z);
            cmd.Blit(source,target,resolve,0);
            warm=false;
            cmd.SetGlobalTexture("_CourtDepth",Texture2D.blackTexture);
        }
        // Keep the OIDN allocations, but filter a contiguous 1:1 image. Resampling noisy
        // irradiance before the spatial filter creates correlated speckles.
        internal static void Pack(CommandBuffer cmd,Texture2D source,RenderTexture target,RenderTexture light){
            cmd.SetGlobalVector("_CourtGrid",new Vector4(Width,Height,Width,Height));
            cmd.Blit(source,target,resolve,0);
            cmd.Blit(source,light,resolve,1);
        }
    }
}
