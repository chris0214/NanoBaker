// Copyright 2026 克里斯提亚娜
#define LIGHTPROBE_SH
#include "includes/core.slang"
#include "includes/sobol_burley.slang"

struct PushConstants
{
    RayTracingData rt;
    uint sampleIndex;
    uint sampleCount;
    uint lightCount;
    uint bounceCount;
    Light *lights;
    SHProbeL2 *probes;
    float indirectIntensity;
    float aoIntensity;
    float aoRange;
    uint count;
    uint batch;
};
[[vk::push_constant]]
PushConstants Push;
#include "includes/preview_radiance.slang"

[shader("compute")]
[numthreads(64,1,1)]
void main(uint3 tid : SV_DispatchThreadID)
{
    uint index = tid.x;
    if (index >= Push.count) return;
    SHProbeL2 probe = Push.probes[index];
    // Only the adjusted position and radius survive a light revision.
    SHProbeL2 sum = SHProbeL2::zero();
    uint seed = RNGPixelInit1D(index);
    float2 window = SHWindowL2(LIGHTPROBE_DERINGING);
    uint end = Push.sampleIndex + Push.batch;
    for (uint s = Push.sampleIndex; s < end; ++s)
    {
        // Use exactly the bake's sequence for direct lamps and sub-voxel sampling.
        uint3 rng = BlueNoiseIndexing(seed, s, ~0u, Push.sampleCount, SamplingPattern::BlueNoisePure);
        float2 lightXi = SobolBurleySample2D(rng.x, DIMENSION_LIGHT, rng.y, rng.z);
        float2 bounceXi = SobolBurleySample2D(rng.x, DIMENSION_BOUNCE, rng.y, rng.z);
        float3 pos = probe.position;
        if (probe.radius > 0.0)
        {
            float2 xy = SobolBurleySample2D(rng.x, DIMENSION_PROBE_JITTER_XY, rng.y, rng.z);
            float z = SobolBurleySample1D(rng.x, DIMENSION_PROBE_JITTER_Z, rng.y, rng.z);
            pos += (float3(xy,z)*2.0-1.0) * probe.radius;
        }
        for (uint k = 0; k < Push.lightCount; ++k)
        {
            Light light = Push.lights[k];
            if (light.Mixed()) continue;
            float3 L;
            float3 c = ShadeLightDirect(light, pos, 0.0, DecorrelateSample2D(lightXi,k),
                float3(1.0), L, true, ShadowTerminator::None());
            AccumulateL2(sum, s, c, L, window);
        }
        // The preview has no finalized diffuse atlas. Trace the same scene as the
        // camera at the hit, including sky and emission, with independent seeds.
        Ray ray;
        ray.P = pos;
        ray.D = RandomDirectionInSphere(bounceXi);
        ray.tMin = 0;
        ray.tMax = RAY_MAX;
        Hit hit;
        float3 incoming = 0;
        float3 tint;
        if (TraceRadianceRay(ray,hit,tint))
        {
            Surface surf = Surface::Get(hit.primitiveID,hit.bary,hit.frontFace);
            if (hit.frontFace || surf.backfaceGI)
                incoming = PreviewRadiance(hit.primitiveID,hit.bary,hit.frontFace,
                    RNGPixelInit1D(index ^ ((s+1)*0x9e3779b9u)), false).rgb;
        }
        else incoming = SampleSkybox(ray.D);
        AccumulateL2(sum, s, incoming * tint * 4.0, ray.D);
    }
    [unroll] for (uint i=0;i<4;++i)
    {
        float3 old = Push.sampleIndex == 0 ? float3(0) : probe.sh[i].xyz * Push.sampleIndex;
        probe.sh[i].xyz = (old + sum.sh[i].xyz) / float(end);
    }
    Push.probes[index] = probe;
}
