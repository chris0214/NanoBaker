#include "includes/core.slang"
#include "includes/sobol_burley.slang"

[[vk::push_constant]]
PushConstants Push;

struct PushConstants
{
    RayTracingData rt;

    uint texelCount;
    uint sampleIndex;
    uint sampleCount;
    uint mixed;

    float *lightmap;
    uint refineShadows;
    uint pad1;

    Light *lights;
    uint lightsStart;
    uint lightsEnd;
};

[shader("compute")]
[numthreads(64, 1, 1)]
void main(uint3 threadID: SV_DispatchThreadID)
{
    uint index = threadID.x;

    if (index >= Push.texelCount)
    {
        return;
    }

    uint sampleIndex = Push.sampleIndex;
    uint sampleCount = Push.sampleCount;
    uint lightsStart = Push.lightsStart;
    uint lightsEnd = Push.lightsEnd;
    bool mixed = Push.mixed == 1;
    float sampleScale = 1.0 / float(sampleCount);

    float3 positionWS;
    float3 normalWS;
    float3 geometricNormalWS;
    uint3 indexing;
    ShadowTerminator terminator;
    CreateSample(index, sampleIndex, sampleCount, positionWS, normalWS, geometricNormalWS, indexing, terminator);

    float2 xiLight = SobolBurleySample2D(indexing.x, DIMENSION_LIGHT, indexing.y, indexing.z);

    float4 color = float4(0.0, 0.0, 0.0, 1.0);
    float3 throughput = float3(1.0);
    float4 dominantDirection = 0.0;
    SHProbeL2 sh = SHProbeL2::zero();

    Light *lights = Push.lights;
    for (uint lightIndex = lightsStart; lightIndex < lightsEnd; lightIndex++)
    {
        Light light = lights[lightIndex];
        float3 L;
        float2 xi = DecorrelateSample2D(xiLight, lightIndex);
        bool pair = Push.refineShadows != 0 && CanPairShadow(light);
        for (uint tap = 0; tap < (pair ? 2u : 1u); ++tap)
        {
            float2 uv = tap == 0 ? xi : OppositeShadowSample(light, xi);
            float3 current = ShadeLightDirect(light, positionWS, normalWS, uv, throughput, L, false, terminator);
            current *= pair ? 0.5 : 1.0;
            float3 irradiance = current * saturate(dot(L, normalWS));
            color.rgb += irradiance;
            dominantDirection.xyz += L * Luminance(irradiance * sampleScale);
            AccumulateL1LightmapDirect(sh, current, L, normalWS);
        }
    }

    ValidateSampleColor(color);

    float *lightmap = Push.lightmap;

    lightmap[index * 3 + 0] += color.x * sampleScale;
    lightmap[index * 3 + 1] += color.y * sampleScale;
    lightmap[index * 3 + 2] += color.z * sampleScale;

    if (!mixed)
    {
        if (LIGHTMAP_MODE == LightmapMode::CombinedSH)
        {
            float3 L0 = sh.sh[0].xyz * sampleScale;

            // write L0
            uint index = index + Push.texelCount;
            lightmap[index * 3 + 0] += L0.x;
            lightmap[index * 3 + 1] += L0.y;
            lightmap[index * 3 + 2] += L0.z;

            float3 combinedSH = EncodeCombinedSHL1(sh);
            combinedSH *= sampleScale;

            // write L1
            index += Push.texelCount;
            lightmap[index * 3 + 0] += combinedSH.x;
            lightmap[index * 3 + 1] += combinedSH.y;
            lightmap[index * 3 + 2] += combinedSH.z;
        }
        else if (LIGHTMAP_MODE == LightmapMode::DominantDirection)
        {
            uint index = index + Push.texelCount;
            lightmap[index * 3 + 0] += dominantDirection.x;
            lightmap[index * 3 + 1] += dominantDirection.y;
            lightmap[index * 3 + 2] += dominantDirection.z;
        }
    }
}
