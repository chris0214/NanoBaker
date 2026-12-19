// Copyright 2026 克里斯提亚娜/椰果柠檬冰茶. Optional DX11 / CUDA integration.
// Denoise the running mean, never the result of DLSS. Unity owns the inputs.
// Each queued render event keeps strong references until the copies finish.
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <wrl/client.h>
#include <cuda.h>
#include <cudaD3D11.h>
#include <OpenImageDenoise/oidn.h>
#include <chrono>
#include <cstdio>
#include <mutex>
#include <stdexcept>
#include <string>
#include <memory>

using Microsoft::WRL::ComPtr;
#define API extern "C" __declspec(dllexport)
#define CUDA_CHECK(expr) do { CUresult e=(expr); if(e!=CUDA_SUCCESS) throw std::runtime_error(std::string(#expr)+" failed "+std::to_string(e)); }while(0)

namespace {
struct Slot {
    int id=0;
    unsigned smallWidth=0,smallHeight=0;
    bool compact=false;
    ComPtr<ID3D11Texture2D> input[3], output;
    std::wstring path;
};
struct Status {
    unsigned frame, count, micros, width, height, failed;
    char message[256];
};
struct Current {
    explicit Current(CUcontext ctx){CUDA_CHECK(cuCtxPushCurrent(ctx));}
    ~Current(){CUcontext popped;cuCtxPopCurrent(&popped);}
};
struct Filter {
    HMODULE module{};
    CUdevice gpu{};
    CUcontext primary{};
    CUstream stream{};
    ComPtr<ID3D11Device> graphics;
    unsigned width{},height{};
    OIDNDevice device{};
    OIDNFilter filter{};
    OIDNFilter motionFilter{};
    unsigned smallWidth{},smallHeight{};
    OIDNBuffer storage[3]{};
    CUdeviceptr addr[3]{};
    CUgraphicsResource resource[3]{};
    ComPtr<ID3D11Texture2D> bridge[3];
    bool mapped=false;
#define ENTRY(n) decltype(&n) p_##n{}
    ENTRY(oidnNewCUDADevice); ENTRY(oidnCommitDevice); ENTRY(oidnGetDeviceError);
    ENTRY(oidnNewFilter); ENTRY(oidnSetFilterBool); ENTRY(oidnSetFilterImage);
    ENTRY(oidnNewBufferWithStorage); ENTRY(oidnGetBufferData); ENTRY(oidnCommitFilter);
    ENTRY(oidnExecuteFilterAsync); ENTRY(oidnSyncDevice); ENTRY(oidnReleaseFilter);
    ENTRY(oidnReleaseBuffer); ENTRY(oidnReleaseDevice);
    void check(){
        const char* msg=nullptr;
        auto code=p_oidnGetDeviceError(device,&msg);
        if(code!=OIDN_ERROR_NONE)throw std::runtime_error(msg?msg:"OIDN error");
    }
    // Both sizes use the same three CUDA allocations, tightly packed at the
    // current row width. Render events are serialized and finish before reuse.
    void configure(OIDNFilter& target,unsigned w,unsigned h){
        target=p_oidnNewFilter(device,"RT");check();
        if(!target)throw std::runtime_error("OIDN RT unavailable");
        p_oidnSetFilterBool(target,"hdr",true);
        p_oidnSetFilterBool(target,"cleanAux",true);
        const char* names[]={"color","albedo","normal"};
        for(int i=0;i<3;i++)
            p_oidnSetFilterImage(target,names[i],storage[i],OIDN_FORMAT_FLOAT3,w,h,0,16,0);
        p_oidnSetFilterImage(target,"output",storage[0],OIDN_FORMAT_FLOAT3,w,h,0,16,0);
        p_oidnCommitFilter(target);check();
    }
    void init(ID3D11Device* d,unsigned w,unsigned h,const wchar_t* path){
        module=LoadLibraryExW(path,nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
        if(!module)throw std::runtime_error("OpenImageDenoise load "+std::to_string(GetLastError()));
#define LOAD(n) if(!(p_##n=reinterpret_cast<decltype(p_##n)>(GetProcAddress(module,#n)))) throw std::runtime_error(#n)
        LOAD(oidnNewCUDADevice); LOAD(oidnCommitDevice); LOAD(oidnGetDeviceError);
        LOAD(oidnNewFilter); LOAD(oidnSetFilterBool); LOAD(oidnSetFilterImage);
        LOAD(oidnNewBufferWithStorage); LOAD(oidnGetBufferData); LOAD(oidnCommitFilter);
        LOAD(oidnExecuteFilterAsync); LOAD(oidnSyncDevice); LOAD(oidnReleaseFilter);
        LOAD(oidnReleaseBuffer); LOAD(oidnReleaseDevice);
        graphics=d;width=w;height=h;
        CUDA_CHECK(cuInit(0));
        unsigned n=0;
        CUDA_CHECK(cuD3D11GetDevices(&n,&gpu,1,d,CU_D3D11_DEVICE_LIST_ALL));
        if(n!=1)throw std::runtime_error("Expected one CUDA device for this DX11 viewport");
        CUDA_CHECK(cuDevicePrimaryCtxRetain(&primary,gpu));
        Current current(primary);
        CUDA_CHECK(cuStreamCreate(&stream,CU_STREAM_NON_BLOCKING));
        device=p_oidnNewCUDADevice(&gpu,&stream,1);check();
        if(!device)throw std::runtime_error("OIDN CUDA device unavailable");
        p_oidnCommitDevice(device);check();
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width=w;desc.Height=h;desc.SampleDesc.Count=desc.ArraySize=desc.MipLevels=1;
        desc.Format=DXGI_FORMAT_R32G32B32A32_FLOAT;desc.BindFlags=D3D11_BIND_SHADER_RESOURCE;
        for(int i=0;i<3;i++){
            if(FAILED(d->CreateTexture2D(&desc,nullptr,&bridge[i])))throw std::runtime_error("OIDN texture allocation");
            CUDA_CHECK(cuGraphicsD3D11RegisterResource(resource+i,bridge[i].Get(),CU_GRAPHICS_REGISTER_FLAGS_NONE));
            storage[i]=p_oidnNewBufferWithStorage(device,size_t(w)*h*16,OIDN_STORAGE_DEVICE);check();
            if(!storage[i])throw std::runtime_error("OIDN buffer allocation");
            addr[i]=reinterpret_cast<CUdeviceptr>(p_oidnGetBufferData(storage[i]));check();
            if(!addr[i])throw std::runtime_error("No OIDN device address");
        }
        configure(filter,w,h);
    }
    void run(const Slot& slot){
        Current current(primary);
        // Prepare the compact filter when OIDN starts, outside the first drag.
        if(slot.smallWidth && (!motionFilter || slot.smallWidth!=smallWidth || slot.smallHeight!=smallHeight)){
            if(motionFilter)p_oidnReleaseFilter(motionFilter);
            motionFilter=nullptr;
            smallWidth=slot.smallWidth;smallHeight=slot.smallHeight;
            configure(motionFilter,smallWidth,smallHeight);
        }
        unsigned w=slot.compact?smallWidth:width,h=slot.compact?smallHeight:height;
        ComPtr<ID3D11DeviceContext> dc;graphics->GetImmediateContext(&dc);
        for(int i=0;i<3;i++)dc->CopyResource(bridge[i].Get(),slot.input[i].Get());
        CUDA_CHECK(cuGraphicsMapResources(3,resource,stream));
        mapped=true;
        CUarray image[3]{};
        for(int i=0;i<3;i++){
            CUDA_CHECK(cuGraphicsSubResourceGetMappedArray(image+i,resource[i],0,0));
            CUDA_MEMCPY2D cp{};
            cp.srcMemoryType=CU_MEMORYTYPE_ARRAY;cp.srcArray=image[i];
            cp.dstMemoryType=CU_MEMORYTYPE_DEVICE;cp.dstDevice=addr[i];
            cp.WidthInBytes=cp.dstPitch=size_t(w)*16;cp.Height=h;
            CUDA_CHECK(cuMemcpy2DAsync(&cp,stream));
        }
        p_oidnExecuteFilterAsync(slot.compact?motionFilter:filter);check();
        CUDA_MEMCPY2D cp{};
        cp.srcMemoryType=CU_MEMORYTYPE_DEVICE;cp.srcDevice=addr[0];
        cp.dstMemoryType=CU_MEMORYTYPE_ARRAY;cp.dstArray=image[0];
        cp.WidthInBytes=cp.srcPitch=size_t(w)*16;cp.Height=h;
        CUDA_CHECK(cuMemcpy2DAsync(&cp,stream));
        CUDA_CHECK(cuGraphicsUnmapResources(3,resource,stream));
        mapped=false;
        p_oidnSyncDevice(device);check();
        CUDA_CHECK(cuStreamSynchronize(stream));
        dc->CopyResource(slot.output.Get(),bridge[0].Get());
    }
    ~Filter(){
        if(primary){
            if(cuCtxPushCurrent(primary)==CUDA_SUCCESS){
                if(mapped)cuGraphicsUnmapResources(3,resource,stream);
                if(stream)cuStreamSynchronize(stream);
                if(motionFilter)p_oidnReleaseFilter(motionFilter);
                if(filter)p_oidnReleaseFilter(filter);
                for(auto p:storage)if(p)p_oidnReleaseBuffer(p);
                if(device)p_oidnReleaseDevice(device);
                for(auto p:resource)if(p)cuGraphicsUnregisterResource(p);
                if(stream)cuStreamDestroy(stream);
                CUcontext popped;cuCtxPopCurrent(&popped);
            }
            cuDevicePrimaryCtxRelease(gpu);
        }
        if(module)FreeLibrary(module);
    }
};
std::mutex guard;
Slot pending[8];
Status last{};
int serial=0;
// Destruction must happen on the render thread, never in DllMain.
Filter* active=nullptr;
void __stdcall draw(int id){
    Slot slot;
    {
        std::lock_guard<std::mutex> lock(guard);
        if(id<=0){
            for(auto& s:pending)if(s.id<=-id)s={};
            last={};
        }else{
            auto& s=pending[id%8];
            if(s.id!=id)return;
            slot=std::move(s);s={};
        }
    }
    if(id<=0){delete active;active=nullptr;return;}
    using Clock=std::chrono::steady_clock;
    auto begin=Clock::now();
    Status result{};
    result.frame=id;
    ComPtr<ID3D11Device> device;slot.output->GetDevice(&device);
    D3D11_TEXTURE2D_DESC d{};slot.output->GetDesc(&d);
    try{
        if(slot.smallWidth>d.Width || slot.smallHeight>d.Height ||
           (slot.smallWidth==0)!=(slot.smallHeight==0) || (slot.compact && !slot.smallWidth))
            throw std::runtime_error("OIDN rectangle exceeds texture");
        result.width=slot.compact?slot.smallWidth:d.Width;
        result.height=slot.compact?slot.smallHeight:d.Height;
        for(auto* p:{slot.input[0].Get(),slot.input[1].Get(),slot.input[2].Get(),slot.output.Get()}){
            D3D11_TEXTURE2D_DESC q{};p->GetDesc(&q);
            ComPtr<ID3D11Device> dev;p->GetDevice(&dev);
            if(q.Width!=d.Width||q.Height!=d.Height||dev.Get()!=device.Get()||q.MipLevels!=1||q.SampleDesc.Count!=1||
              (q.Format!=DXGI_FORMAT_R32G32B32A32_FLOAT&&q.Format!=DXGI_FORMAT_R32G32B32A32_TYPELESS))
                throw std::runtime_error("OIDN texture format or size mismatch");
        }
        if(!active||active->graphics.Get()!=device.Get()||active->width!=d.Width||active->height!=d.Height){
            delete active;active=nullptr;
            auto f=std::make_unique<Filter>();f->init(device.Get(),d.Width,d.Height,slot.path.c_str());
            active=f.release();
        }
        active->run(slot);
    }catch(const std::exception& e){
        delete active;active=nullptr;
        result.failed=1;
        snprintf(result.message,sizeof(result.message),"%s",e.what());
        ComPtr<ID3D11DeviceContext> dc;device->GetImmediateContext(&dc);
        dc->CopyResource(slot.output.Get(),slot.input[0].Get());
    }
    result.micros=static_cast<unsigned>(std::chrono::duration_cast<std::chrono::microseconds>(Clock::now()-begin).count());
    std::lock_guard<std::mutex> lock(guard);
    result.count=last.count+1;last=result;
}
}
API int QueueOIDNRegion(const wchar_t* path,ID3D11Texture2D* mean,ID3D11Texture2D* albedo,ID3D11Texture2D* normal,
                        ID3D11Texture2D* out,unsigned smallWidth,unsigned smallHeight,int compact){
    if(!path||!*path||!mean||!albedo||!normal||!out)return -1;
    std::lock_guard<std::mutex> lock(guard);
    if(serial>=0x3fffffff)serial=0;
    int id=++serial;
    auto& s=pending[id%8];
    if(s.id!=0)return -1;
    try{s.path=path;}catch(...){return -1;}
    s.smallWidth=smallWidth;s.smallHeight=smallHeight;s.compact=compact!=0;
    s.input[0]=mean;s.input[1]=albedo;s.input[2]=normal;s.output=out;s.id=id;
    return id;
}
API int QueueOIDN(const wchar_t* path,ID3D11Texture2D* mean,ID3D11Texture2D* albedo,ID3D11Texture2D* normal,ID3D11Texture2D* out){
    return QueueOIDNRegion(path,mean,albedo,normal,out,0,0,0);
}
API void* GetOIDNEvent(){return reinterpret_cast<void*>(&draw);}
API int EndOIDN(){std::lock_guard<std::mutex> lock(guard);return -serial;}
API void ReadOIDN(Status* result){std::lock_guard<std::mutex> lock(guard);*result=last;}
