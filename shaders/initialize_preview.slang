#include "includes/bindings.slang"
#include "includes/core.slang"
#include "includes/sobol_burley.slang"

[[vk::push_constant]]
PushConstants Push;

struct PushConstants
{
    RayTracingData rt;

    float3 cameraPosition;
    float fov; // tan(fov / 2), or the half view height when orthographic
    float3 cameraDirection;
    uint orthographic;
    float3 cameraUp;
    uint atlasMode;

    uint2 resolution;
    uint4 *atlas;
    uint surroundFace;
    uint surroundSamples;
}

// Renderer world axes. The Unity host negates Z. Positive row = down.
// Keep in sync with CourtSurround in the isolated Sponza preview.
float3 SurroundDirection(uint side, float2 p)
{
    if (side == 0u) return float3( 1, p.y, p.x);
    if (side == 1u) return float3(-1, p.y, p.x);
    if (side == 2u) return float3(p.x,  1, p.y);
    if (side == 3u) return float3(p.x, -1, p.y);
    return float3(p, side == 4u ? 1 : -1);
}

[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 threadID: SV_DispatchThreadID)
{
    uint2 coords = threadID.xy;

    uint2 resolution = Push.resolution;

    if (any(coords >= resolution))
    {
        return;
    }

    if (Push.atlasMode == 1u)
    {
        uint4 hit = Push.atlas[coords.y * resolution.x + coords.x];
        hit.w = RNGPixelInit(coords, SamplingPattern::BlueNoiseFirst);
        VisibilityBuffer[coords] = asfloat(hit);
        LightmapDiffuse[coords] = float4(0, 0, 0, 1);
        return;
    }

    resolution.y -= Push.surroundFace;
    bool surround = coords.y >= resolution.y;
    if (surround && Push.surroundSamples > 0u) return;
    if (surround && coords.x >= 6u * Push.surroundFace)
    {
        VisibilityBuffer[coords] = float4(0, 0, asfloat(uint::maxValue), 0);
        LightmapDiffuse[coords] = 0;
        return;
    }
    float2 ndc = (float2(coords) + 0.5) / float2(resolution);
    ndc = ndc * 2.0 - 1.0;
    ndc.y = -ndc.y;

    float aspect = float(resolution.x) / float(resolution.y);
    ndc.x *= aspect * Push.fov;
    ndc.y *= Push.fov;

    float3 camForward = Push.cameraDirection;
    float3 camUp = Push.cameraUp;
    float3 camRight = cross(camForward, camUp);

    Ray ray;
    if (surround)
    {
        uint face = Push.surroundFace;
        float2 pixel = float2(coords.x % face, coords.y - resolution.y);
        float3 d = SurroundDirection(coords.x / face, ((pixel + 0.5) / face - 0.5) * float2(2, -2));
        ray.P = Push.cameraPosition;
        ray.D = normalize(d);
    }
    else if (Push.orthographic != 0)
    {
        ray.P = Push.cameraPosition + ndc.x * camRight + ndc.y * camUp;
        ray.D = camForward;
    }
    else
    {
        ray.P = Push.cameraPosition;
        ray.D = normalize(camForward + ndc.x * camRight + ndc.y * camUp);
    }
    ray.tMin = 0.001;
    ray.tMax = RAY_MAX;

    float4 visibility = float4(0.0, 0.0, asfloat(uint::maxValue), 0.0);
    bool keepDistance = Push.surroundFace != 0u || Push.atlasMode == 3u;
    float4 color = float4(0.0, 0.0, 0.0, keepDistance ? 0.0 : 1.0);
    Hit hit;
    // The Standard screen receiver culls back faces even on double-sided GI
    // foliage. Leave secondary rays and shadow casters two-sided.
    if (TraceRayInternal(ray, hit, false, Push.surroundFace != 0u))
    {
        bool backfaceGI = !hit.frontFace && Surface::Get(hit.primitiveID, hit.bary, false).backfaceGI;
        if (hit.frontFace || backfaceGI)
        {
            uint primitiveID = hit.primitiveID;
            if (!hit.frontFace)
            {
                primitiveID |= PREVIEW_BACKFACE_BIT;
            }
            visibility.xy = hit.bary;
            visibility.z = asfloat(primitiveID);
            uint pixelSeed = RNGPixelInit(coords, SamplingPattern::BlueNoiseFirst);
            visibility.w = asfloat(pixelSeed);
            if (keepDistance) color.a = min(hit.t, 65504.0);
        }
    }
    else
    {
        color.rgb = SampleSkybox(ray.D);
    }

    LightmapDiffuse[coords] = color;
    VisibilityBuffer[coords] = visibility;
}
