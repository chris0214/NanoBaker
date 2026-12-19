// Copyright 2026 克里斯提亚娜
using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Glim
{
    internal static partial class RayStudio
    {
        static void Release(){
            CpuPreview.Release();
            if(oidnCallback!=IntPtr.Zero)GL.IssuePluginEvent(oidnCallback,EndOIDN());
            if(oidnOutput)Object.DestroyImmediate(oidnOutput);
            oidnOutput=null;oidnCallback=oidnPtr=IntPtr.Zero;
            oidnId=oidnStart=0;OidnStats=default;hasDLSS=hasOidn=false;
            if(work!=null){work.Release();work=null;}

            CourtSurfaces.Release();
            CourtMotion.Release();
            if(packed)Object.DestroyImmediate(packed);
            packed=null;

            if(commands!=null){
                if(camera)camera.RemoveCommandBuffer(At,commands);
                commands.Release(); commands=null;
            }
            if(cleanup!=null){
                if(camera)camera.RemoveCommandBuffer(Off,cleanup);
                cleanup.Release(); cleanup=null;
            }
            PauseScreenRR();
            foreach(var rt in buffers)if(rt)Object.DestroyImmediate(rt);
            if(guide)Object.DestroyImmediate(guide);
            camera=null; history=false; mean=8;recorded=0;
        }
        static void Build(Camera cam,int w,int h){
            Release();
            if(SystemInfo.supportedRenderTargetCount<6)throw new Exception("显卡无法同时输出六张辅助贴图");
            var shader=Shader.Find("Hidden/Glim/ScreenIrradiance");
            if(!shader || !shader.isSupported)throw new Exception("辅助着色器不可用");
            guide=new Material(shader){hideFlags=HideFlags.HideAndDontSave};

            CourtSurfaces.Build(guide);
            CourtMotion.Build();
            if(face>0){
                packed=new RenderTexture(w,h+face,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear){
                    name="Glim | view and surround",hideFlags=HideFlags.HideAndDontSave,filterMode=FilterMode.Point};
                if(!packed.Create())throw new Exception("周边光照纹理分配失败");
                Debug.Log($"COURT surround face={face} view={w}x{h}");
            }

            var ptr=new IntPtr[10];
            for(int i=0;i<10;i++){
                var fmt=i==6?RenderTextureFormat.RFloat:i==5||i==7?RenderTextureFormat.RGFloat:RenderTextureFormat.ARGBFloat;
                var rt=buffers[i]=new RenderTexture(w,h,i==2?24:0,fmt,RenderTextureReadWrite.Linear){
                    name="Glim RR "+i,hideFlags=HideFlags.HideAndDontSave,filterMode=FilterMode.Point};
                if(!rt.Create())throw new Exception("显存分配失败");
                ptr[i]=rt.GetNativeTexturePtr();
            }
            for(int i=0;i<6;i++)mrt[i]=buffers[indices[i]];
            meanPtr[0]=ptr[8];meanPtr[1]=ptr[9];
            frame=new Frame{color=ptr[0],output=ptr[1],albedo=ptr[2],spec=ptr[3],normal=ptr[4],
                motion=ptr[5],depth=ptr[6],specMotion=ptr[7]};
            camera=cam;
            work=new CommandBuffer{name="Glim | preview lighting and denoising"};
            commands=new CommandBuffer{name="Glim | present irradiance"};
            cleanup=new CommandBuffer{name="Glim | restore material lighting"};
            cleanup.SetGlobalVector(Extent,Vector4.zero);
            MetalScreen.Present(cleanup,false);
            cleanup.SetGlobalTexture("_GlimPerPixel",Texture2D.blackTexture);

            cleanup.SetGlobalTexture("_GlimPacked",Texture2D.blackTexture);
            cleanup.SetGlobalTexture("_GlimMean",Texture2D.blackTexture);
            cleanup.SetGlobalTexture("_GlimGuideN",Texture2D.blackTexture);
            cleanup.SetGlobalFloat("_GlimDetailSamples",0);

            camera.AddCommandBuffer(At,commands);
            camera.AddCommandBuffer(Off,cleanup);
            Debug.Log($"SCREEN attached {w}x{h}");
        }
        static Vector3 lastPosition;
        static Quaternion lastRotation;
        static Matrix4x4 lastView,lastProjection;
        static void Present(){
            // A pending edit has zero submitted samples. Keep the denoiser that
            // belongs to the displayed image until its successor is available.
            int mode=FilterFor(lastSample);
            if(mode==3){commands.SetGlobalVector(Extent,Vector4.zero);return;}
            commands.SetGlobalMatrix("_GlimWorldToClip",lastProjection*lastView);
            Texture result=mode==0?buffers[0]:mode==2&&hasDLSS?buffers[1]:
                mode==OidnMode&&hasOidn?oidnOutput:buffers[mean];
            if(mode==OidnMode && !CudaOidn && CpuPreview.Result(recorded,traceLight) is Texture clean)
                result=clean;
            commands.SetGlobalTexture("_GlimPerPixel",result);
            var extent=new Vector4(buffers[0].width,buffers[0].height,0,0);

            commands.SetGlobalTexture("_GlimMean",buffers[mean]);
            commands.SetGlobalTexture("_GlimGuideN",buffers[4]);
            commands.SetGlobalFloat("_GlimDetailSamples",mode==2 && hasDLSS && Refine ? lastSample:0);
            if(packed){
                extent.x=displayedWidth;extent.y=displayedHeight;
                extent.z=displayedFace;
                extent.w=lastView!=camera.worldToCameraMatrix || lastProjection!=camera.projectionMatrix ? 1:0;
                commands.SetGlobalVector("_GlimEye",lastPosition);
                commands.SetGlobalTexture("_GlimPacked",packed);
            }

            // During a pending transform, keep depth-matched static metal stable.
            // For lamp changes, never use rays from the previous light revision.
            MetalScreen.Present(commands,traceLight==ScenePreview.FrameTiming.revision &&
                (traceLight==ScenePreview.SentRevision || ScenePreview.ObjectInMotion));
            commands.SetGlobalVector(Extent,extent);
        }
        static void PresentLast(Camera cam){
            // The shader projects the current world position into the last traced
            // camera. Never leave an empty binding while a new pose is pending:
            // that would re-enable the scene's saved (possibly much brighter) bake.
            if(camera==cam && recorded!=0 && commands!=null)Present();
        }
        internal static void Render(Camera cam,Texture2D incoming){
            commands?.Clear();
            var timing=ScenePreview.FrameTiming;
            if(!Active||error!=null)return;
            int expectedWidth=CourtMotion.Width,expectedRows=CourtMotion.Height+CourtMotion.Face;

            if(received!=generation || timing.revision!=light ||
                timing.sample==0||incoming.width!=expectedWidth||incoming.height!=expectedRows){
                PresentLast(cam);
                return;
            }
            try{
                bool layoutChanged=(packed ? packed.height-buffers[0].height : 0)!=face;

                if(layoutChanged || camera!=cam || !buffers[0].IsCreated() || buffers[0].width!=width || buffers[0].height!=height)
                    Build(cam,width,height);
                var stats=Stats;
                if(stats.stage!=0 && stats.stage!=100)FailRR($"CUDA / NGX {stats.stage} · {stats.code:X8}");
                if(recorded!=generation||submitted!=timing.sample){
                    // A native reset (e.g. settings changed between editor ticks)
                    // must start new history, never blend old and new samples.
                    if(timing.sample!=Presented+1){
                        SequenceRestarts++;
                        history=false;
                        if(timing.sample!=1){
                            ++generation;Presented=submitted=0;
                            received=0; // Request() sends the new generation next tick.
                            PresentLast(cam);
                            return;
                        }
                        Presented=0;
                    }
                    // A completed sample belongs to the requested camera, which
                    // may already differ from the camera being repainted.
                    bool reset=!history||traceLight!=light||Vector3.Distance(requestedCamera.position,lastPosition)>.6f||
                        Quaternion.Angle(requestedRotation,lastRotation)>16;
                    var now=GL.GetGPUProjectionMatrix(askedProjection,false)*askedView;
                    if(reset)previous=now;
                    work.Clear();

                    if(CourtMotion.Compact)CourtMotion.Pack(work,incoming,packed,buffers[0]);
                    else if(packed && !CourtMotion.Reduced){
                        CourtMotion.Copy(work,incoming,packed);
                        // Native pixels are top-down. Do not stretch the strip into
                        // the DLSS input, or pass hit distances as opacity.
                        work.Blit(incoming,buffers[0],guide,2);
                    }else if(!packed)

                        work.Blit(incoming,buffers[0]);
                    work.SetRenderTarget(mrt,buffers[2]);
                    work.ClearRenderTarget(true,true,Color.clear);
                    work.SetRenderTarget(buffers[6]);
                    work.ClearRenderTarget(false,true,new Color(cam.farClipPlane,0,0,0));
                    work.SetRenderTarget(mrt,buffers[2]);
                    work.SetGlobalMatrix("_RRNow",now);
                    work.SetGlobalMatrix("_RRPrev",previous);
                    work.SetGlobalMatrix("_RRView",askedView);
                    work.SetGlobalVector("_RRSize",new Vector4(.5f*width,-.5f*height,0,0));

                    displayedWidth=CourtMotion.Compact?CourtMotion.Width:width;
                    displayedHeight=CourtMotion.Compact?CourtMotion.Height:height;
                    // Non-flipped DX11 offscreen projection. Match the raw top-left trace region.
                    if(CourtMotion.Compact)work.SetViewport(new Rect(0,0,displayedWidth,displayedHeight));
                    CourtSurfaces.Draw(work);
                    displayedFace=CourtMotion.Face;
                    if(CourtMotion.Reduced && !CourtMotion.Compact){
                        CourtMotion.Expand(work,incoming,packed,buffers[6],askedProjection);
                        work.Blit(packed,buffers[0],guide,2);
                    }

                    int next=mean==8?9:8;
                    guide.SetTexture("_Previous",buffers[mean]);
                    guide.SetFloat("_Weight",1f/timing.sample);
                    work.Blit(buffers[0],buffers[next],guide,1);
                    mean=next;
                    // Retain a completed filter result only within the same stable camera and light generation.
                    // Always filter first, held, and last samples. Raw light and metal keep accumulating.
                    bool reuse=FilterFor(timing.sample)==OidnMode && hasOidn && recorded==generation && traceLight==light &&
                        timing.sample>32 && timing.sample<Math.Min(HoldAt, ScenePreview.Samples) &&
                        timing.sample%FilterEvery!=0 && FilteredAt+FilterEvery>timing.sample;
                    if(!reuse){
                        hasOidn=hasDLSS=false;
                        QueueDenoiser(reset,timing.sample);
                    }
                    // Submit the event immediately. A cancelled SceneView repaint
                    // can discard a camera buffer and strand its native queue slot.
                    Graphics.ExecuteCommandBuffer(work);
                    previous=now;traceLight=light;history=hasDLSS;
                    lastPosition=requestedCamera.position;lastRotation=requestedRotation;
                    lastView=askedView;lastProjection=askedProjection;
                    recorded=generation;submitted=timing.sample;

                    lastSample=submitted;

                }else if((Mode==OidnMode && !hasOidn &&
                    (CudaOidn || !OidnReady || CpuPreview.Filtered < submitted)) || (Mode==2&&!hasDLSS)){

                    // Switching between compact OIDN and full-grid DLSS needs a fresh
                    // generation. Request() issues it on the next editor update.
                    if(CourtMotion.Reduced && CourtMotion.Compact!=(CudaOidn && Mode==OidnMode)){Present();return;}

                    // A click after convergence must work without another ray,
                    // light revision or sample. Cached outputs survive toggles.
                    work.Clear();
                    QueueDenoiser(true,submitted);
                    Graphics.ExecuteCommandBuffer(work);
                    history=hasDLSS;
                }
                Present();
                // SceneView navigation can update the transform after the editor
                // tick. Start its next sample now while Unity draws the current
                // image. The previous matrices stay attached to that image.
                if(recorded==generation && askedView!=cam.worldToCameraMatrix &&
                    (requestedCamera.ortho_size>0)==cam.orthographic)
                    RequestPose(cam,false);
            }catch(Exception ex){
                error=ex.Message;Debug.LogError("SCREEN "+ex);Release();
                EditorApplication.delayCall+=()=>{if(Active)ScenePreview.Stop();};
            }
        }
    }
}
