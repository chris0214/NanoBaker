// Copyright 2026 克里斯提亚娜
using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Glim
{
    internal static partial class RayStudio
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Frame {
            public IntPtr color,output,albedo,spec,normal,motion,depth,specMotion;
            public float jitterX,jitterY;
            public int reset;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct Status { public uint stage,code,frames,resets,lastReset,width,height; }
        [DllImport("GlimRR",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern void ConfigureRR(string files,string logs);
        [DllImport("GlimRR")] static extern int QueueRR(ref Frame frame);
        [DllImport("GlimRR")] static extern IntPtr GetRREvent();
        [DllImport("GlimRR")] static extern void ReadRR(out Status s);
        [DllImport("GlimRR")] static extern int EndRR();
        [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Ansi)]
        internal struct OidnStatus {
            internal uint frame,count,micros,width,height,failed;
            [MarshalAs(UnmanagedType.ByValTStr,SizeConst=256)] internal string message;
        }
        [DllImport("GlimScreenOIDN",CharSet=CharSet.Unicode,ExactSpelling=true)]
        static extern int QueueOIDN(string path,IntPtr color,IntPtr albedo,IntPtr normal,IntPtr output);
        [DllImport("GlimScreenOIDN")] static extern IntPtr GetOIDNEvent();
        [DllImport("GlimScreenOIDN")] static extern int EndOIDN();
        [DllImport("GlimScreenOIDN")] static extern void ReadOIDN(out OidnStatus status);
        internal const int OidnMode=4;
        static string editorRoot;
        static string EditorRoot=>editorRoot??=Path.Combine(
            UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(RayStudio).Assembly)?.resolvedPath
                ?? Path.GetFullPath("Packages/io.github.z3y.glim"),"Editor");
        static string oidnPath;
        internal static string OidnPath {
            get=>oidnPath??=Path.Combine(EditorRoot,"OIDN~/bin/OpenImageDenoise.dll");
            set=>oidnPath=value;
        }
        internal static OidnStatus OidnStats {get;private set;}
        internal static string FilterError=>oidnError;
        static bool NvidiaDx11 => SystemInfo.graphicsDeviceType==GraphicsDeviceType.Direct3D11 &&
            SystemInfo.graphicsDeviceVendorID==0x10DE;
        internal static bool CanRR {get;private set;} = NvidiaDx11 &&
            File.Exists(Path.Combine(EditorRoot,"GlimRR.dll")) &&
            File.Exists(Path.Combine(EditorRoot,"DLSS~","nvngx_dlssd.dll"));
        internal static bool CudaOidn {get;private set;} = NvidiaDx11 &&
            File.Exists(Path.Combine(EditorRoot,"GlimScreenOIDN.dll"));
        public static bool OidnReady=>CudaOidn?
            hasOidn && oidnId>0 && OidnStats.frame==oidnId && OidnStats.failed==0:
            CpuPreview.Result(generation,light)!=null;
        static IntPtr oidnCallback,oidnPtr;
        static readonly IntPtr[] meanPtr=new IntPtr[2];
        static RenderTexture oidnOutput;
        static int oidnId,oidnStart;
        static string oidnError;
        static bool hasOidn,hasDLSS;
        public static Status Stats {
            get {
                if(Mode!=2 || callback==IntPtr.Zero)return default;
                try {ReadRR(out var s);return s;}
                catch(Exception ex){FailRR(ex.Message);return default;}
            }
        }
        static void ReleaseRR(){
            if(callback==IntPtr.Zero)return;
            try {GL.IssuePluginEvent(callback,EndRR());}
            catch(Exception ex){Debug.LogWarning("Glim DLSS · "+ex.Message);}
            finally {callback=IntPtr.Zero;}
        }
        static void FailRR(string reason){
            ReleaseRR();
            hasDLSS=history=false;
            CanRR=false;
            if(Selected!=AutoMode || !File.Exists(OidnPath))Mode=File.Exists(OidnPath)?OidnMode:1;
            oidnError=Selected==1?"降噪不可用，已显示普通累积":"DLSS 不可用，改用累积和 OIDN";
            Debug.LogWarning("Glim DLSS · "+reason);
            SceneView.RepaintAll();
        }
        static void EnsureRR(){
            if(callback!=IntPtr.Zero)return;
            if(SystemInfo.graphicsDeviceType!=GraphicsDeviceType.Direct3D11||SystemInfo.graphicsDeviceVendorID!=0x10DE)
                throw new NotSupportedException("DLSS 需要 NVIDIA 显卡和 DX11");
            var files=Path.Combine(EditorRoot,"DLSS~");
            if(!File.Exists(Path.Combine(files,"nvngx_dlssd.dll")))throw new FileNotFoundException("缺少 NVIDIA 光线重建库");
            if(idleCallback!=IntPtr.Zero){
                EditorApplication.update-=ExpireRR;
                callback=idleCallback;idleCallback=IntPtr.Zero;
                return;
            }
            ConfigureRR(files,Directory.CreateDirectory("Library/GlimRR").FullName);
            callback=GetRREvent();
            if(callback==IntPtr.Zero)throw new InvalidOperationException("DLSS 渲染入口不可用");
        }
        static void FailOidn(string reason){
            hasOidn=false;oidnId=oidnStart=0;
            CudaOidn=false;
            oidnError="GPU 降噪不可用，改用后台 CPU 降噪";
            Debug.LogWarning("Glim OIDN · "+reason);
            SceneView.RepaintAll();
        }
        internal static void CpuFailed(string reason){
            if(Selected!=AutoMode && Selected!=OidnMode)return;
            Mode=Selected==AutoMode && CanRR?2:1;
            oidnError=reason+(Mode==2?"，改用 DLSS":"，已保留普通累积");
            SceneView.RepaintAll();
        }
        static void PollOidn(){
            if(oidnId==0 || OidnStats.frame==oidnId)return;
            ReadOIDN(out var status);
            if(status.frame<oidnStart || status.frame>oidnId)return;
            OidnStats=status;
            if(status.failed!=0)FailOidn(status.message);
            else if(status.frame==oidnId && Mode==OidnMode)ScenePreview.Target?.Repaint();
        }
        static void QueueDenoiser(bool reset,uint samples){
            if(FilterFor(samples)==OidnMode){
                if(!CudaOidn){
                    try{
                        CpuPreview.Queue(work,buffers[mean],buffers[2],buffers[4],generation,light,samples,
                            Math.Min(HoldAt,ScenePreview.Samples));
                    }catch(Exception ex){CpuPreview.Release();CpuFailed(ex.Message);}
                    return;
                }
                try{
                    if(SystemInfo.graphicsDeviceType!=GraphicsDeviceType.Direct3D11)
                        throw new NotSupportedException("当前 OIDN 插件需要 DX11");
                    if(oidnCallback==IntPtr.Zero){
                        if(!File.Exists(OidnPath))throw new FileNotFoundException(OidnPath);
                        oidnCallback=GetOIDNEvent();
                        if(oidnCallback==IntPtr.Zero)throw new Exception("OIDN 渲染入口不可用");
                    }
                    if(!oidnOutput){
                        oidnOutput=new RenderTexture(width,height,0,RenderTextureFormat.ARGBFloat,RenderTextureReadWrite.Linear){
                            name="Glim | OIDN RT",hideFlags=HideFlags.HideAndDontSave,filterMode=FilterMode.Point};
                        if(!oidnOutput.Create())throw new Exception("OIDN 显存分配失败");
                        oidnPtr=oidnOutput.GetNativeTexturePtr();
                    }
                    int id=CourtMotion.QueueFilter(OidnPath,meanPtr[mean-8],frame.albedo,frame.normal,oidnPtr,
                        displayedWidth,displayedHeight);

                    if(id==0)id=QueueOIDN(OidnPath,meanPtr[mean-8],frame.albedo,frame.normal,oidnPtr);
                    if(id<=0)throw new Exception("OIDN 提交失败");
                    if(oidnStart==0)oidnStart=id;
                    oidnId=id;
                    FilteredAt=samples;
                    work.IssuePluginEvent(oidnCallback,id);
                    hasOidn=true;
                }catch(Exception ex){FailOidn(ex.Message);}
                return;
            }
            if(FilterFor(samples)!=2)return;
            try{
                EnsureRR();
                // When OIDN alone consumed some of the paths, DLSS no longer has
                // matching history. Seed a reset with the accumulated clean input,
                // preserving both the raw last path and the current mean for A/B.
                var input=frame;
                if(!history && samples>1){
                    int scratch=mean==8?9:8;
                    work.Blit(buffers[mean],buffers[scratch],guide,2);
                    input.color=meanPtr[scratch-8];
                }
                input.reset=(reset||!history)?1:0;
                int ticket=QueueRR(ref input);
                if(ticket<0)throw new Exception("无法提交光照样本");
                work.IssuePluginEvent(callback,ticket);
                hasDLSS=true;
            }catch(Exception ex){FailRR(ex.Message);}
        }
        [DllImport("GlimRR")] static extern int PrepareRR(IntPtr source);

        // Queue before UV packing so the CPU work can overlap NGX initialization.
        internal static void PrepareScreenRR(){
            if(!CanRR || !ScenePreview.UseOriginalMaterials || !CanStart)return;
            if((Selected!=AutoMode && Selected!=2)||idleCallback!=IntPtr.Zero||callback!=IntPtr.Zero)return;
            try{
                EnsureRR();
                int id=PrepareRR(Texture2D.whiteTexture.GetNativeTexturePtr());
                if(id>0)GL.IssuePluginEvent(callback,id);
            }catch(EntryPointNotFoundException){} // Older bridges initialize on the first frame.
            catch(Exception ex){FailRR(ex.Message);}
            finally{if(callback!=IntPtr.Zero)ParkRR();} // Also covers cancelled packing or atlas fallback.
        }

        static void ParkRR(){
            idleCallback=callback;callback=IntPtr.Zero;
            releaseAt=EditorApplication.timeSinceStartup+30;
            EditorApplication.update+=ExpireRR;
        }
        [DllImport("GlimRR")] static extern int PauseRR();
        static IntPtr idleCallback;
        static double releaseAt;
        static void ExpireRR(){
            if(EditorApplication.timeSinceStartup>=releaseAt)CloseIdleRR();
        }
        static void CloseIdleRR(){
            EditorApplication.update-=ExpireRR;
            if(idleCallback==IntPtr.Zero)return;
            try{GL.IssuePluginEvent(idleCallback,EndRR());}
            catch(Exception ex){Debug.LogWarning("Glim DLSS · "+ex.Message);}
            finally{idleCallback=IntPtr.Zero;}
        }
        static void ShutdownScreen(){
            try{EndScreen();}
            finally{CloseIdleRR();}
        }
        static void PauseScreenRR(){
            if(callback==IntPtr.Zero)return;
            try{
                // The event discards all textures and history immediately. A new
                // session will create its own feature with a clean first sample.
                GL.IssuePluginEvent(callback,PauseRR());
                ParkRR();
            }catch(EntryPointNotFoundException){ReleaseRR();}
            catch(Exception ex){Debug.LogWarning("Glim DLSS · "+ex.Message);ReleaseRR();}
        }
    }

    public partial class BakeContext
    {
        partial void BeforePacking()
        {
            if (lightmapMode == LightmapMode.NonDirectional && mixedMode == MixedLightMode.BakedIndirect &&
                SharpSurfaces.Supports(previewRenderers)) RayStudio.PrepareScreenRR();
        }
    }
}
