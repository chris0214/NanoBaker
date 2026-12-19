// Copyright 2026 克里斯提亚娜
using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using Object=UnityEngine.Object;

namespace Glim
{
    internal static class MetalScreen {
        [DllImport("glim",CallingConvention=CallingConvention.Cdecl)]
        [return:MarshalAs(UnmanagedType.I1)]
        static extern bool app_preview_metal_data(IntPtr app,uint[] data,uint count);
        [DllImport("glim",CallingConvention=CallingConvention.Cdecl)]
        static extern IntPtr app_preview_metal_frame(ulong id);

        internal static bool Enabled=true;
        internal static bool MatchRough=true;
        internal static bool Pace=true;
        internal static ulong Displayed,DrawCount;
        internal static void PostRender(ulong revision,uint sample){
            if(sample==0 || Displayed==revision)return;
            Displayed=revision;
            DrawCount++;
        }
        // Never wait on Unity's main thread. Do not cancel an in-flight pose on
        // every MouseDrag. Read the latest Transform again after the first draw.
        internal static bool InFlight(ulong revision,ulong motion,long sent) =>
            Pace && RayStudio.Active && motion!=0 && motion==revision &&
            Displayed!=revision &&
            System.Diagnostics.Stopwatch.GetTimestamp()-sent < System.Diagnostics.Stopwatch.Frequency/8;
        internal static bool Ready {get;private set;}
        internal static Texture2D Image {get;private set;}
        static Texture2D spare;
        internal static int Count {get;set;}
        internal static void Upload(IntPtr app,uint[] words){
            if(words!=null && words.Length>0 && !app_preview_metal_data(app,words,(uint)words.Length))
                throw new InvalidOperationException("金属贴图与光追网格数量不符");
        }
        internal static unsafe void Copy(Bindings.PreviewFrame frame){
            Ready=false;
            var ptr=app_preview_metal_frame(frame.id);
            int w=CourtMotion.Width,h=CourtMotion.Height;
            if(ptr==IntPtr.Zero || w<1 || h<1 || w!=frame.width || h+CourtMotion.Face!=frame.height)return;
            if(!Image || Image.width!=w || Image.height!=h){
                var next=spare;
                if(next && (next.width!=w||next.height!=h)){Object.DestroyImmediate(next);next=null;}
                spare=Image;
                Image=next?next:new Texture2D(w,h,TextureFormat.RGBA32,false,true){
                    name="Glim · 逐像素反射",hideFlags=HideFlags.HideAndDontSave,filterMode=FilterMode.Point};
            }
            Image.LoadRawTextureData(ptr,w*h*4);
            Ready=true;
        }
        internal static void Present(CommandBuffer cmd,bool current){
            bool on=Enabled && Ready && current && Image;
            cmd.SetGlobalTexture("_MetalRays",on?Image:Texture2D.blackTexture);
            // Only a probe from this exact scene revision may guide the composite.
            bool matched=MatchRough && ScenePreview.LiveReflectionCount>0 &&
                ScenePreview.ReflectionRevision==ScenePreview.FrameTiming.revision;
            cmd.SetGlobalVector("_MetalGrid",on?new Vector4(Image.width,Image.height,1,matched?1:0):Vector4.zero);
        }
        internal static void Release(){
            if(Image)Object.DestroyImmediate(Image);
            if(spare)Object.DestroyImmediate(spare);
            spare=Image=null;Ready=false;Count=0;Displayed=DrawCount=0;
            Shader.SetGlobalVector("_MetalGrid",Vector4.zero);
            Shader.SetGlobalTexture("_MetalRays",Texture2D.blackTexture);
        }
    }
}
