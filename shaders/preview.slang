#include "includes/core.slang"
#include "includes/sobol_burley.slang"

[[vk::push_constant]]
PushConstants Push;

struct PushConstants
{
    RayTracingData rt;

    uint sampleIndex;
    uint sampleCount;
    uint lightCount;
    uint bounceCount;

    uint2 resolution;
    Light *lights;
    float indirectIntensity;
    float aoIntensity;
    float aoRange;
    uint atlasMode;
    float4 *moments;
    uint surroundFace;
    uint surroundSamples;
};

#include "includes/preview_radiance.slang"

// Reconstruct the footprint of a bilinearly sampled, antialiased lightmap.
// Keep the camera hit fixed. Only the lighting evaluation moves on its triangle.
float2 ReceiverSample(uint primitiveID, float2 bary, uint pixelSeed, uint sampleIndex)
{
    Vertex[3] v = TriangleVertices(primitiveID);
    float2 a = v[1].uv - v[0].uv;
    float2 b = v[2].uv - v[0].uv;
    float det = a.x * b.y - a.y * b.x;
    if (abs(det) < 1e-12) return bary;
    float res = v[0].Resolution();
    float2 uv = v[0].uv + a * bary.x + b * bary.y;
    float2 f = frac(uv * res - 0.5);
    uint3 idx = BlueNoiseIndexing(pixelSeed, sampleIndex, ~0u, Push.sampleCount, SamplingPattern::BlueNoiseFirst);
    // Use a separate scramble from the light and bounce samples.
    float2 xi = SobolBurleySample2D(idx.x, 0x100u, idx.y, idx.z);
    // Pick a texel according to its bilinear weight and remap the residual
    // to a uniform sub-texel offset, just as the bake jitters each texel.
    float2 split = 1.0 - f;
    float2 shift = select(xi < split, xi / max(split, 1e-7) - 0.5,
                           (xi - split) / max(f, 1e-7) + 0.5) - f;
    float2 delta = float2(b.y*shift.x - b.x*shift.y, a.x*shift.y - a.y*shift.x) / (det*res);
    float2 p = bary + delta;
    return all(p >= 0) && p.x + p.y <= 1 ? p : bary;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 threadID: SV_DispatchThreadID)
{
    uint2 coords = threadID.xy;

    if (any(coords >= Push.resolution))
    {
        return;
    }

    bool surround = coords.y >= Push.resolution.y - Push.surroundFace;
    // Independent history survives rotating about a stationary camera.
    if (surround && Push.surroundSamples >= min(32u, Push.sampleCount)) return;
    float4 visibility = VisibilityBuffer[coords];
    uint primitiveID = asuint(visibility.z);
    if (primitiveID == uint::maxValue)
    {
        return;
    }

    bool frontFace = (primitiveID & PREVIEW_BACKFACE_BIT) == 0;
    primitiveID &= ~PREVIEW_BACKFACE_BIT;

    float2 bary = visibility.xy;
    float3 direct;
    uint sampleIndex = surround ? Push.surroundSamples : Push.sampleIndex;
    if (Push.atlasMode == 2u && Push.surroundFace != 0 && !surround &&
        JITTER_BARYCENTRICS != 0 && sampleIndex != 0)
        bary = ReceiverSample(primitiveID, bary, asuint(visibility.w), sampleIndex);
    float4 color = PreviewRadiance(primitiveID, bary, frontFace, asuint(visibility.w), true,
                                   Push.atlasMode != 0u, sampleIndex, direct,
                                   Push.surroundFace != 0u && !surround && sampleIndex >= 4u);
    if (Push.atlasMode == 2u)
    {
        // Unaccumulated, material-free camera irradiance. The receiver
        // reconstructs this signal before evaluating the original BRDF.
        float4 prior = LightmapDiffuse[coords];
        if (surround && sampleIndex > 0u)
            color.rgb = lerp(prior.rgb, color.rgb, 1.0 / (sampleIndex + 1u));
        LightmapDiffuse[coords] = float4(color.rgb, prior.a);
        return;
    }
    if (Push.atlasMode == 1u)
    {
        // Keep the raw sum-of-light estimate separate from the spatial filter.
        // The two alpha channels hold second moments for indirect and direct light.
        uint i = 2u * (coords.y * Push.resolution.x + coords.x);
        const float3 y = float3(0.2126, 0.7152, 0.0722);
        float di = dot(direct, y);
        float gi = dot(color.rgb - direct, y);
        float4 mean = sampleIndex == 0 ? 0.0 : Push.moments[i];
        float4 key = sampleIndex == 0 ? 0.0 : Push.moments[i+1];
        AccumulateColor(mean, sampleIndex, float4(color.rgb, gi*gi));
        AccumulateColor(key, sampleIndex, float4(direct, di*di));
        Push.moments[i] = mean;
        Push.moments[i+1] = key;
        return;
    }
    float4 previous = LightmapDiffuse[coords];
    float guide = previous.a;
    AccumulateColor(previous, sampleIndex, color);
    previous.a = guide;
    LightmapDiffuse[coords] = previous;
}
