// Copyright 2026 克里斯提亚娜/椰果柠檬冰茶. Optional CUDA / NGX integration.
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <wrl/client.h>
#include <string>
#include <mutex>
#include <utility>
#include <cstdio>
#include <cmath>
#include <cuda.h>
#include <cudaD3D11.h>
#include <nvsdk_ngx.h>
#include <nvsdk_ngx_helpers_dlssd_cuda.h>
using Microsoft::WRL::ComPtr;
#define API extern "C" __declspec(dllexport)
struct Frame {
    ID3D11Texture2D* tex[8]; // color, output, diffuse, specular, normal+roughness, motion, depth, reflection motion
    float jitterX,jitterY;
    int reset;
};
struct Status { unsigned stage,code,frames,resets,lastReset,w,h; };
static_assert(sizeof(Frame)==80 && sizeof(Status)==28);
constexpr char project[]=NANOBAKER_NGX_PROJECT_ID;

struct Context {
    bool active;
    explicit Context(CUcontext c):active(c && cuCtxPushCurrent(c)==CUDA_SUCCESS){}
    ~Context(){if(active){CUcontext old;cuCtxPopCurrent(&old);}}
};
struct Reconstruction {
    Status status{};
    std::wstring files,logs;
    const wchar_t* path{};
    NVSDK_NGX_FeatureCommonInfo info{};
    NVSDK_NGX_Handle* model{};
    NVSDK_NGX_Parameter* params{};
    CUcontext cuda{};
    CUstream stream{};
    bool initialized=false;
    ComPtr<ID3D11Device> dev;
    ComPtr<ID3D11Texture2D> bridge[8];
    CUgraphicsResource res[8]{};
    CUarray array[8]{};
    CUtexObject tex[8]{};
    CUsurfObject output{};
    bool fail(unsigned stage,unsigned code){
        status.stage=stage;status.code=code;return false;
    }
#define CUDA_TRY(stage,expr) do{CUresult r=(expr);if(r!=CUDA_SUCCESS)return fail(stage,r);}while(0)
#define NGX_TRY(stage,expr) do{auto r=(expr);if(NVSDK_NGX_FAILED(r))return fail(stage,r);}while(0)
    void freeImages(){
        if(stream)cuStreamSynchronize(stream);
        if(model)NVSDK_NGX_CUDA_ReleaseFeature(model);
        model=nullptr;
        if(output)cuSurfObjectDestroy(output);
        output=0;
        for(int i=0;i<8;i++){
            if(tex[i])cuTexObjectDestroy(tex[i]);
            if(array[i])cuArrayDestroy(array[i]);
            if(res[i])cuGraphicsUnregisterResource(res[i]);
            tex[i]=0;array[i]=nullptr;res[i]=nullptr;bridge[i].Reset();
        }
    }
    // Retain only the device/NGX session between short edits. Release every
    // image, feature handle and registration on the owning render thread.
    bool pause(){
        if(!cuda || !initialized || status.stage!=100)return false;
        Context scoped(cuda);
        if(!scoped.active)return false;
        freeImages();
        params->Reset();
        status={};
        return true;
    }
    void release(){
        if(cuda){
            {
                Context scoped(cuda);
                if(scoped.active){
                    freeImages();
                    if(params)NVSDK_NGX_CUDA_DestroyParameters(params);
                    if(initialized)NVSDK_NGX_CUDA_Shutdown();
                    if(stream)cuStreamDestroy(stream);
                }
            }
            cuCtxDestroy(cuda);
        }
        initialized=false;cuda=nullptr;params=nullptr;stream=nullptr;dev.Reset();
    }
    bool init(ID3D11Device* device){
        CUDA_TRY(1,cuInit(0));
        CUdevice gpu;unsigned count=0;
        CUDA_TRY(2,cuD3D11GetDevices(&count,&gpu,1,device,CU_D3D11_DEVICE_LIST_ALL));
        if(count!=1)return fail(2,0);
        CUDA_TRY(3,cuCtxCreate(&cuda,CU_CTX_SCHED_BLOCKING_SYNC,gpu));
        CUcontext popped;cuCtxPopCurrent(&popped);
        Context scoped(cuda);if(!scoped.active)return fail(3,1);
        dev=device;
        CUDA_TRY(4,cuStreamCreate(&stream,CU_STREAM_DEFAULT));
        path=files.c_str();info.PathListInfo={&path,1};
        NGX_TRY(5,NVSDK_NGX_CUDA_Init_with_ProjectID(project,NVSDK_NGX_ENGINE_TYPE_UNITY,"2022.3.22f1",logs.c_str(),&info));
        initialized=true;
        NGX_TRY(6,NVSDK_NGX_CUDA_AllocateParameters(&params));
        return true;
    }
    static int channels(int i){return i==6?1:i==5||i==7?2:4;}
    static DXGI_FORMAT format(int i){
        return channels(i)==4?DXGI_FORMAT_R32G32B32A32_FLOAT:channels(i)==2?DXGI_FORMAT_R32G32_FLOAT:DXGI_FORMAT_R32_FLOAT;
    }
    bool allocate(unsigned w,unsigned h){
        freeImages();
        status.w=w;status.h=h;
        for(int i=0;i<8;i++){
            D3D11_TEXTURE2D_DESC d{};
            d.Width=w;d.Height=h;d.MipLevels=d.ArraySize=d.SampleDesc.Count=1;
            d.Format=format(i); d.BindFlags=D3D11_BIND_SHADER_RESOURCE;
            auto r=dev->CreateTexture2D(&d,nullptr,&bridge[i]);
            if(FAILED(r))return fail(10+i,r);
            CUDA_TRY(20+i,cuGraphicsD3D11RegisterResource(&res[i],bridge[i].Get(),CU_GRAPHICS_REGISTER_FLAGS_NONE));
            CUDA_ARRAY3D_DESCRIPTOR a{};
            a.Width=w;a.Height=h;a.NumChannels=channels(i);a.Format=CU_AD_FORMAT_FLOAT;
            if(i==1)a.Flags=CUDA_ARRAY3D_SURFACE_LDST;
            CUDA_TRY(30+i,cuArray3DCreate(&array[i],&a));
            CUDA_RESOURCE_DESC rd{};rd.resType=CU_RESOURCE_TYPE_ARRAY;rd.res.array.hArray=array[i];
            if(i==1){CUDA_TRY(41,cuSurfObjectCreate(&output,&rd));}
            else{
                CUDA_TEXTURE_DESC td{};
                for(auto& mode:td.addressMode)mode=CU_TR_ADDRESS_MODE_CLAMP;
                td.flags=CU_TRSF_NORMALIZED_COORDINATES;
                CUDA_TRY(40+i,cuTexObjectCreate(&tex[i],&rd,&td,nullptr));
            }
        }
        params->Reset();
        NVSDK_NGX_CUDA_DLSSD_Create_Params c{};
        c.InCUContext=cuda;c.InCUStream=stream;
        auto& f=c.Feature;
        f.InWidth=f.InTargetWidth=w;f.InHeight=f.InTargetHeight=h;
        f.InDenoiseMode=NVSDK_NGX_DLSS_Denoise_Mode_DLUnified;
        f.InRoughnessMode=NVSDK_NGX_DLSS_Roughness_Mode_Packed;
        f.InUseHWDepth=NVSDK_NGX_DLSS_Depth_Type_Linear;
        f.InPerfQualityValue=NVSDK_NGX_PerfQuality_Value_DLAA;
        f.InFeatureCreateFlags=NVSDK_NGX_DLSS_Feature_Flags_IsHDR|NVSDK_NGX_DLSS_Feature_Flags_MVLowRes|NVSDK_NGX_DLSS_Feature_Flags_AlphaUpscaling;
        params->Set(NVSDK_NGX_Parameter_FreeMemOnReleaseFeature,1);
        NGX_TRY(50,NGX_CUDA_CREATE_DLSSD_EXT(&model,params,&c));
        return model||fail(50,0);
    }
    bool copy(int i){
        CUarray mapped;
        CUDA_TRY(60+i,cuGraphicsSubResourceGetMappedArray(&mapped,res[i],0,0));
        CUDA_MEMCPY2D cp{};
        cp.srcMemoryType=cp.dstMemoryType=CU_MEMORYTYPE_ARRAY;
        cp.srcArray=i==1?array[i]:mapped;
        cp.dstArray=i==1?mapped:array[i];
        cp.WidthInBytes=status.w*channels(i)*sizeof(float);cp.Height=status.h;
        CUDA_TRY(70+i,cuMemcpy2DAsync(&cp,stream));
        return true;
    }
    bool evaluate(Frame& f){
        for(int i=0;i<8;i++)if(i!=1&&!copy(i))return false;
        params->Reset();
        params->Set(NVSDK_NGX_Parameter_Reset,f.reset);
        params->Set(NVSDK_NGX_Parameter_Jitter_Offset_X,f.jitterX);
        params->Set(NVSDK_NGX_Parameter_Jitter_Offset_Y,f.jitterY);
        params->Set(NVSDK_NGX_Parameter_Color,&tex[0]);
        params->Set(NVSDK_NGX_Parameter_Output,&output);
        params->Set(NVSDK_NGX_Parameter_DiffuseAlbedo,&tex[2]);
        params->Set(NVSDK_NGX_Parameter_SpecularAlbedo,&tex[3]);
        params->Set(NVSDK_NGX_Parameter_GBuffer_Normals,&tex[4]);
        params->Set(NVSDK_NGX_Parameter_GBuffer_Roughness,&tex[4]);
        params->Set(NVSDK_NGX_Parameter_MotionVectors,&tex[5]);
        params->Set(NVSDK_NGX_Parameter_Depth,&tex[6]);
        params->Set(NVSDK_NGX_Parameter_GBuffer_SpecularMvec,&tex[7]);
        params->Set(NVSDK_NGX_Parameter_DLSS_Render_Subrect_Dimensions_Width,status.w);
        params->Set(NVSDK_NGX_Parameter_DLSS_Render_Subrect_Dimensions_Height,status.h);
        NGX_TRY(81,NVSDK_NGX_CUDA_EvaluateFeature_C(model,params,nullptr));
        return copy(1);
    }
    bool run(Frame& f){
        if(status.stage!=0&&status.stage!=100)return false;
        ComPtr<ID3D11Device> device;f.tex[0]->GetDevice(&device);
        if(dev && dev.Get()!=device.Get())release();
        if(!dev&&!init(device.Get()))return false;
        Context scoped(cuda);if(!scoped.active)return fail(82,0);
        D3D11_TEXTURE2D_DESC d{};f.tex[0]->GetDesc(&d);
        for(int i=0;i<8;i++){
            D3D11_TEXTURE2D_DESC q{};f.tex[i]->GetDesc(&q);
            if(q.Width!=d.Width||q.Height!=d.Height||q.SampleDesc.Count!=1||q.MipLevels!=1||
                (q.Format!=format(i)&&q.Format!=(i==6?DXGI_FORMAT_R32_TYPELESS:format(i)-1)))return fail(90+i,q.Format);
        }
        if(!model||d.Width!=status.w||d.Height!=status.h){
            if(!allocate(d.Width,d.Height))return false;
            f.reset=1;
        }
        ComPtr<ID3D11DeviceContext> ctx;dev->GetImmediateContext(&ctx);
        for(int i=0;i<8;i++)if(i!=1)ctx->CopyResource(bridge[i].Get(),f.tex[i]);
        CUDA_TRY(83,cuGraphicsMapResources(8,res,stream));
        bool ok=evaluate(f);
        CUDA_TRY(84,cuGraphicsUnmapResources(8,res,stream));
        CUDA_TRY(85,cuStreamSynchronize(stream));
        if(!ok)return false;
        ctx->CopyResource(f.tex[1],bridge[1].Get());
        status.stage=100;status.code=1;status.frames++;status.lastReset=f.reset;status.resets+=f.reset;
        return true;
    }
};
// Each event owns its resource references until the render thread consumes it.
struct Slot {
    Frame frame{};
    int index=0;
    ComPtr<ID3D11Texture2D> keep[8];
};
static Reconstruction rr;
// The editor only enqueues tickets and reads the last complete status.
// Keep CUDA, driver calls and initialization off that short critical section.
static std::mutex lifecycle;
static std::mutex lock;
static Status completed{};
static Slot slots[8];
static int nextId=0;
// Positive event IDs are frame tickets. Negative IDs include the last ticket
// to retire. A separate bit distinguishes a short pause from a full teardown.
static constexpr int pauseBit=0x40000000;
API void ConfigureRR(const wchar_t* files,const wchar_t* logs){
    std::lock_guard<std::mutex> owner(lifecycle);
    std::lock_guard<std::mutex> guard(lock);
    if(!rr.dev){rr.files=files;rr.logs=logs;rr.status={};completed={};}
}
static int enqueue(const Frame* f,int count){
    std::lock_guard<std::mutex> guard(lock);
    if(!f||rr.files.empty())return -1;
    if(nextId>=0x3fffffff)nextId=0;
    int id=++nextId;
    auto& s=slots[id%8];
    if(s.index!=0)return -1;
    auto& resources=f->tex;
    for(int i=0;i<count;i++)if(!resources[i])return -1;
    for(int i=0;i<count;i++)s.keep[i]=resources[i];
    s.frame=*f;s.index=id;
    return id;
}
API int QueueRR(const Frame* f){return enqueue(f,8);}
API int PrepareRR(ID3D11Texture2D* source){
    Frame f{};f.tex[0]=source;
    return enqueue(&f,1);
}
static void __stdcall render(int id){
    // Only the render thread and ConfigureRR touch the reconstruction state.
    // When both locks are needed, lifecycle is always acquired first.
    std::lock_guard<std::mutex> owner(lifecycle);
    if(id<=0){
        const bool pause=id<=-pauseBit;
        const int last=pause?-(id+pauseBit):-id;
        Slot retired[8];
        {
            std::lock_guard<std::mutex> guard(lock);
            for(int i=0;i<8;i++){
                auto& s=slots[i];
                if(s.index && s.index<=last){retired[i]=std::move(s);s={};}
            }
            completed={};
        }
        if(!pause || !rr.pause())rr.release();
        rr.status={};
        return;
    }
    // Retain the ticket textures locally, including on the failure path.
    Slot job;
    {
        std::lock_guard<std::mutex> guard(lock);
        auto& s=slots[id%8];
        if(s.index!=id)return;
        job=std::move(s);
        s={};
    }
    // A startup ticket holds just a device reference via its source texture.
    // Leave frame counters untouched and allow the first frame to retry.
    if(!job.frame.tex[1]){
        ComPtr<ID3D11Device> d;job.frame.tex[0]->GetDevice(&d);
        if(!rr.dev&&!rr.init(d.Get())){rr.release();rr.status={};}
        return;
    }
    if(!rr.run(job.frame)){
        ComPtr<ID3D11Device> d;job.frame.tex[0]->GetDevice(&d);
        ComPtr<ID3D11DeviceContext> ctx;d->GetImmediateContext(&ctx);
        ctx->CopyResource(job.frame.tex[1],job.frame.tex[0]);
    }
    std::lock_guard<std::mutex> guard(lock);
    completed=rr.status;
}
API int PauseRR(){std::lock_guard<std::mutex> guard(lock);return -pauseBit-nextId;}
API int EndRR(){std::lock_guard<std::mutex> guard(lock);return -nextId;}
API void* GetRREvent(){return reinterpret_cast<void*>(&render);}
API void ReadRR(Status* result){
    std::lock_guard<std::mutex> guard(lock);*result=completed;
}
