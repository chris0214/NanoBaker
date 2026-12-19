// Copyright 2026 克里斯提亚娜
#include "includes/core.slang"
#include "includes/sobol_burley.slang"

struct PushConstants
{
    RayTracingData rt;
    uint sampling;
    uint lightCount;
    uint *materials;
    Light *lights;
    uint2 *pixels;
    float indirectIntensity;
    float aoIntensity;
    float aoRange;
    uint flags;
    float3 origin;
    float nearClip;
    float3 background;
    float farClip;
};
[[vk::push_constant]]
PushConstants Push;
#define GLIM_PROBE_CAPTURE 1
#include "includes/preview_radiance.slang"

// Unity CubemapFace order, row 0 at the top in D3D cubemap storage.
float3 CubeDirection(uint face, float2 uv)
{
    if (face == 0) return float3(1, -uv.y, -uv.x);
    if (face == 1) return float3(-1, -uv.y, uv.x);
    if (face == 2) return float3(uv.x, 1, uv.y);
    if (face == 3) return float3(uv.x, -1, -uv.y);
    if (face == 4) return float3(uv.x, -uv.y, 1);
    return float3(-uv.x, -uv.y, -1);
}

#include "includes/reflected_radiance.slang"
#include "includes/metal_path.slang"

// A bulb smaller than a cubemap texel can be missed for dozens of samples.
// Bound the face pixel by a cone and subdivide only pixels close to a small
// emitter. Each stratum still traces visibility, transmission and the scene
// behind the light. No image-space clamp or additive highlight.
bool NeedsStrata(float3 axis, float pixelRadius)
{
    if ((Push.flags & 1u) == 0u || Push.lightCount > 12u) return false;
    [loop] for (uint i=0; i<Push.lightCount; ++i)
    {
        Light l=Push.lights[i];
        float3 toLight;
        float radius;
        if (l.Type()==LightType::Directional)
        {
            toLight=l.direction;
            radius=.5*l.ShadowRadiusOrAngle;
            if (radius<=0) continue;
        }
        else if (l.Type()==LightType::Spot || l.Type()==LightType::Point)
        {
            toLight=l.position-Push.origin;
            radius=max(.002,l.ShadowRadiusOrAngle);
        }
        else continue;
        float t=dot(axis,toLight);
        if (t<=0 || radius>2*pixelRadius*t) continue;
        float3 delta=toLight-t*axis;
        float bound=radius+pixelRadius*length(toLight);
        if (dot(delta,delta)<=bound*bound) return true;
    }
    return false;
}

float3 ProbeDirection(uint3 id,float2 sub,uint size)
{
    float3 d=CubeDirection(id.z,2.0*(float2(id.xy)+sub)/float(size)-1.0);
    if (COORDINATE_SPACE==1) d.z=-d.z;
    return d;
}

// One thread owns all 16 subtexels of a base pixel. Reuse the actual
// direction of every path instead of tracing a second high-resolution cube.
uint2 PackFace(float3 color)
{
    uint3 bits=f32tof16(color);
    return uint2(bits.x | (bits.y << 16),bits.z | 0x3c000000u);
}
float4 BinRead(uint at)
{
    return asfloat(uint4(Push.pixels[at],Push.pixels[at+1]));
}
void BinWrite(uint at,float4 value)
{
    Push.pixels[at]=asuint(value.xy);
    Push.pixels[at+1]=asuint(value.zw);
}

[shader("compute")]
[numthreads(8,8,1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint size = Push.flags >> 16;
    if (any(id.xy >= size)) return;
    uint offset = (id.z * size + id.y)*size + id.x;
    uint seed = RNGPixelInit(uint2(id.x,id.y+id.z*size), SamplingPattern::BlueNoiseFirst);
    float2 jitter = 0.5;
    if (RadianceIndex() > 0)
    {
        uint3 s = BlueNoiseIndexing(seed,RadianceIndex(),~0u,RadianceCount(),SamplingPattern::BlueNoiseFirst);
        jitter = SobolBurleySample2D(s.x, 63, s.y, s.z);
    }
    float3 center=normalize(ProbeDirection(id,.5,size));
    uint count=NeedsStrata(center,1.415/float(size))?16u:1u;
    bool detail=(Push.flags&8u)!=0u;
    uint probes=(Push.flags>>4)&15u;
    uint index=((Push.flags>>8)&255u)-probes;
    uint plane=6u*size*size;
    // Push.pixels starts at the current probe within the packed base array.
    uint bins=(19u*probes+31u*index)*plane+offset*32u;
    if(detail && RadianceIndex()==0)
    {
        [loop] for(uint j=0;j<16u;j++) BinWrite(bins+2u*j,0);
    }
    float3 rgb=0;
    [loop] for(uint k=0;k<count;++k)
    {
        float2 sub=count==1u?jitter:(float2(k&3u,k>>2)+jitter)*.25;
        float3 dir=ProbeDirection(id,sub,size);
        Ray ray;
        ray.P=Push.origin;
        // Unity clips each 90-degree face against planes, not concentric spheres.
        float faceScale=length(dir);
        ray.D=dir/faceScale;
        ray.tMin=Push.nearClip*faceScale;
        ray.tMax=Push.farClip*faceScale;
        uint raySeed=seed^(0x9e3779b9u*k);
        float3 value;
        if ((Push.flags&4u)!=0u)
            value=MetalPath(ray,0,0,0,1u,raySeed,Push.background);
        else value=ProbeRay(ray,raySeed,Push.background);
        value=any(isnan(value))?0:clamp(value,0.0,65000.0);
        rgb+=value;
        if (detail)
        {
            uint2 cell=min(uint2(sub*4),3u);
            uint at=bins+2u*(cell.y*4u+cell.x);
            BinWrite(at,BinRead(at)+float4(value,1));
        }
    }
    rgb/=float(count);
    // The transfer cubemaps are followed by two private uint2 planes per
    // probe. No half-float quantization in the feedback loop.
    uint history = ((Push.flags >> 8) & 255u) * 6u * size * size + offset * 2u;
    if (RadianceIndex() != 0)
    {
        float3 old = asfloat(uint3(Push.pixels[history], Push.pixels[history+1u].x));
        rgb = lerp(old,rgb,1.0/(1.0+float(RadianceIndex())));
    }
    Push.pixels[history] = asuint(rgb.xy);
    Push.pixels[history+1u] = uint2(asuint(rgb.z),0u);
    Push.pixels[offset]=PackFace(rgb);
    if(detail && RadianceIndex()+1u==RadianceCount())
    {
        uint dst=(3u*probes+15u*index)*plane;
        [loop] for(uint j=0;j<16u;++j)
        {
            float4 bin=BinRead(bins+2u*j);
            uint2 q=id.xy*4u+uint2(j&3u,j>>2);
            uint outPixel=(id.z*size*4u+q.y)*size*4u+q.x;
            Push.pixels[dst+outPixel]=PackFace(bin.w>0?bin.rgb/max(1.0,bin.w):rgb);
        }
    }
}
