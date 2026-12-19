// Copyright 2026 克里斯提亚娜
#include "includes/core.slang"
#include "includes/sobol_burley.slang"
#include "includes/surface_ao.slang"

[[vk::push_constant]]
PushConstants Push;

struct PushConstants
{
    RayTracingData rt;
    float *visibility;
    uint count;
    uint sampleIndex;
};

[shader("compute")]
[numthreads(64, 1, 1)]
void main(uint3 threadID: SV_DispatchThreadID)
{
    uint i = threadID.x;
    if (i >= Push.count) return;
    float3 p, n, ng;
    uint3 indexing;
    ShadowTerminator terminator;
    CreateSample(i, Push.sampleIndex, AO_SAMPLES, p, n, ng, indexing, terminator);
    float v = SurfaceVisibility(p, n, ng, indexing, AO_RANGE, AO_INTENSITY);
    float old = Push.sampleIndex == 0 ? 0.0 : Push.visibility[i];
    Push.visibility[i] = old + (v - old) / (Push.sampleIndex + 1);
}
