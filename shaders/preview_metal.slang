// Copyright 2026 克里斯提亚娜
#include "includes/core.slang"
#include "includes/sobol_burley.slang"
struct PushConstants {
    RayTracingData rt;
    uint sampleIndex, sampleCount, lightCount, bounceCount;
    Light *lights;
    uint *pixels;
    float indirectIntensity, aoIntensity, aoRange;
    uint flags;
    float3 eye;
    uint width;
    uint *materials;
    uint height, pad;
};
[[vk::push_constant]] PushConstants Push;
#include "includes/preview_radiance.slang"
#include "includes/reflected_radiance.slang"

#include "includes/metal_path.slang"

// Sample the material within one camera pixel. A fixed normal-map lookup
// aliases into persistent pinpoints even when lighting has converged.
// Estimate derivatives only on the same triangle. Never cross a silhouette.
float2 BaryStep(int2 at, int2 dir, uint tri, float2 center) {
    int2 extent=int2(Push.width,Push.height);
    int2 q=at+dir;
    if(all(q<extent)) {
        float4 a=VisibilityBuffer[uint2(q)];
        if(asuint(a.z)==tri)return a.xy-center;
    }
    q=at-dir;
    if(all(q>=0)) {
        float4 a=VisibilityBuffer[uint2(q)];
        if(asuint(a.z)==tri)return center-a.xy;
    }
    return 0;
}

[shader("compute")]
[numthreads(8,8,1)]
void main(uint3 id:SV_DispatchThreadID) {
    if(id.x>=Push.width || id.y>=Push.height)return;
    uint k=id.y*Push.width+id.x;
    Push.pixels[k]=0u;
    float4 vis=VisibilityBuffer[id.xy];
    uint tri=asuint(vis.z);
    if((tri&PREVIEW_BACKFACE_BIT)!=0u)return;
    uint base=Push.materials[Push.rt.indices[tri*3]];
    if(base==0u)return;
    Surface hit=Surface::Get(tri,vis.xy,true);
    float3 v=normalize(Push.eye-hit.P),n;
    float4 mat;
    float2 uv;
    if(!ReadGloss(base,tri,vis.xy,hit,v,uv,mat,n))return;
    // Once a new screen generation begins, no sample from another camera,
    // geometry revision or lamp layout participates in this mean.
    uint seed=asuint(vis.w);
    if(Push.sampleIndex>0 && (Push.materials[base]&65535u)>1u){
        uint3 seq=BlueNoiseIndexing(seed,Push.sampleIndex,~0u,Push.sampleCount,SamplingPattern::BlueNoiseFirst);
        float2 jitter=SobolBurleySample2D(seq.x,0x102u,seq.y,seq.z)-.5;
        float2 b=vis.xy+jitter.x*BaryStep(int2(id.xy),int2(1,0),tri,vis.xy)
                       +jitter.y*BaryStep(int2(id.xy),int2(0,1),tri,vis.xy);
        if(all(b>=0) && b.x+b.y<1) {
            float2 uv1;
            float4 m;
            float3 mapped;
            if(ReadGloss(base,tri,b,hit,v,uv1,m,mapped)) {
                n=mapped;
                mat=m;
            }
        }
    }
    Ray ray;
    ray.P=RayOffset(hit.P,hit.Ng);
    ray.tMin=0;
    ray.tMax=RAY_MAX;
    float alpha=(1-mat.y)*(1-mat.y);
    float3 rgb=0;
    // One ray on the first (interactive) frame. Refine both the GGX lobe
    // and the lighting inside a sharp mirror with independent sequences.
    uint paths=Push.sampleIndex>0?4u:1u;
    [loop] for(uint i=0;i<paths;i++) {
        uint s=seed^(0x9e3779b9u*i);
        uint3 seq=BlueNoiseIndexing(s,Push.sampleIndex,~0u,Push.sampleCount,SamplingPattern::BlueNoiseFirst);
        float2 xi=SobolBurleySample2D(seq.x,61u,seq.y,seq.z);
        ray.D=GlossDirection(v,n,alpha,xi);
        if(dot(hit.Ng,ray.D)>0 && dot(n,ray.D)>0) {
            float3 li=MetalPath(ray,v,n,alpha,paths,s^0x159a55u,0);
            if(!any(isnan(li)))rgb+=clamp(li,0,65000);
        }
    }
    rgb/=float(paths);
    rgb+=SampleLights(ray,v,n,hit.Ng,alpha,paths,seed,false,1.0);
    uint acc=Push.width*Push.height+3*k;
    if(Push.sampleIndex>0) {
        float3 old=asfloat(uint3(Push.pixels[acc],Push.pixels[acc+1],Push.pixels[acc+2]));
        rgb=lerp(old,rgb,float(paths)/float(Push.sampleIndex*paths+1u));
    }
    Push.pixels[acc]=asuint(rgb.x);
    Push.pixels[acc+1]=asuint(rgb.y);
    Push.pixels[acc+2]=asuint(rgb.z);
    // RGBE transfer. Alpha zero is reserved for probe fallback, including
    // background and holes in the coverage mask. Traced black stays black.
    float exp2rgb=ceil(log2(max(max(rgb.x,rgb.y),max(rgb.z,1e-8))));
    uint3 code=uint3(round(saturate(rgb*exp2(-exp2rgb))*255));
    Push.pixels[k]=code.x|(code.y<<8)|(code.z<<16)|(uint(exp2rgb+128)<<24);
}
