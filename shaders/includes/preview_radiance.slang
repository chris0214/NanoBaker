#include "surface_ao.slang"

// Probe dispatches pack their bounded sample range to leave space for the
// same material buffer used by screen rays within 128 push-constant bytes.
#if defined(GLIM_PROBE_CAPTURE)
uint RadianceIndex(){ return Push.sampling & 255u; }
uint RadianceCount(){ return ((Push.sampling >> 8) & 255u) + 1u; }
uint RadianceBounces(){ return Push.sampling >> 16; }
#else
uint RadianceIndex(){ return Push.sampleIndex; }
uint RadianceCount(){ return Push.sampleCount; }
uint RadianceBounces(){ return Push.bounceCount; }
#endif

// A light volume measures bounced irradiance. The camera and reflection
// probes see the material itself, so only those rays need the diffuse color.
float4 PreviewRadiance(uint primitiveID, float2 bary, bool frontFace, uint pixelSeed, bool visibleSurface,
                       bool lightmapReceiver, uint sampleIndex, out float3 direct, bool pairShadows = false)
{
    direct = 0.0;
    Surface surface = Surface::Get(primitiveID, bary, frontFace);

    uint sampleCount = RadianceCount();

    uint3 indexing = BlueNoiseIndexing(pixelSeed, sampleIndex, ~0u, sampleCount, SamplingPattern::BlueNoiseFirst);
    uint dimension = 0;

    float4 color = float4(0.0, 0.0, 0.0, 1.0);
    float3 throughput = float3(1.0, 1.0, 1.0);

    // A live lightmap stores incident lighting. Unity's original forward
    // material applies its own albedo, emission, and specular exactly once.
    if (!lightmapReceiver)
    {
        color.rgb += SampleSurfaceEmission(surface);
        float3 albedo = SampleAlbedo(surface.coords, surface.lightmapGroup).rgb;
        // Remove the UnityStandardMeta roughness term on visible surfaces only.
        throughput = visibleSurface
            ? max(0.0, albedo - (0.04 * 0.5 / 255.0) * surface.previewMetaRoughness)
            : albedo;
    }

    float3 positionWS = RayOffset(surface.P, surface.Ng);
    float3 normalWS = surface.N;
    float3 geometricNormalWS = surface.Ng;
    ShadowTerminator terminator = ShadowTerminator::Create(primitiveID, bary, surface.Ng, frontFace, surface.shadowTerminator);

    // Attenuate the receiver once. Keep its own emission and specular reflection intact.
    if (AO_SAMPLES != 0 && visibleSurface)
        throughput *= SurfaceVisibility(positionWS, normalWS, geometricNormalWS, indexing, Push.aoRange, Push.aoIntensity);

    for (uint bounceIndex = 0; bounceIndex < (RadianceBounces() + 1); bounceIndex++)
    {
        float2 xiLight = SobolBurleySample2D(indexing.x, dimension++, indexing.y, indexing.z);

        for (uint lightIndex = 0; lightIndex < Push.lightCount; lightIndex++)
        {
            float3 L;
            Light light = Push.lights[lightIndex];
            // BIRP supplies real-time direct light for mixed receivers.
            if (lightmapReceiver && bounceIndex == 0 && light.Mixed()) continue;
            float2 xi = DecorrelateSample2D(xiLight, lightIndex);
            float3 current = ShadeLightDirect(light, positionWS, normalWS, xi, throughput, L, false, terminator);
            float NoL = saturate(dot(L, normalWS));
            float3 value = current * NoL;
            // Pair opposite directions on the emitter after the first
            // interactive samples. Each direction retains its own visibility.
            if (pairShadows && bounceIndex == 0 && CanPairShadow(light))
            {
                float3 opposite;
                float2 other = OppositeShadowSample(light, xi);
                float3 second = ShadeLightDirect(light, positionWS, normalWS, other, throughput, opposite, false, terminator);
                value = 0.5 * (value + second * saturate(dot(opposite, normalWS)));
            }
            color.rgb += value;
        }
        if (bounceIndex == 0) direct = color.rgb;

        float2 xiBounce = SobolBurleySample2D(indexing.x, dimension++, indexing.y, indexing.z);

        Ray ray;
        ray.tMin = 0;
        ray.tMax = RAY_MAX;
        ray.P = positionWS;
        ray.D = RandomDirectionInHemisphereCosine(normalWS, xiBounce);

        if (!IsAboveSurface(ray.D, geometricNormalWS))
        {
            break;
        }

        Hit bounceHit;
        float3 tint;
        bool found = TraceRadianceRay(ray, bounceHit, tint);
        throughput *= tint;
        if (found)
        {
            Surface surface = Surface::Get(bounceHit.primitiveID, bounceHit.bary, bounceHit.frontFace);
            positionWS = RayOffset(surface.P, surface.Ng);
            normalWS = surface.N;
            geometricNormalWS = surface.Ng;
            terminator = ShadowTerminator::Create(bounceHit.primitiveID, bounceHit.bary, surface.Ng, bounceHit.frontFace, surface.shadowTerminator);

            if (!bounceHit.frontFace)
            {
                if (!surface.backfaceGI)
                {
                    break;
                }
            }

            float3 bounceAlbedo = SampleAlbedo(surface.coords, surface.lightmapGroup).rgb;
            if (surface.emissive)
            {
                float3 bounceEmission = SampleSurfaceEmission(surface);
                color.rgb += bounceEmission * throughput;
            }

            // This segment's visible emitter is direct. Only the light arriving
            // after another reflection is occluded, and the gain applies once.
            if (bounceIndex == 0)
            {
                throughput *= Push.indirectIntensity;
            }
            throughput *= bounceAlbedo;
            if (AO_SAMPLES == 0)
                throughput *= IndirectVisibility(bounceHit.t, Push.aoRange, Push.aoIntensity);
        }
        else
        {
            color.rgb += throughput * SampleSkybox(ray.D);
            break;
        }
    }
    return color;
}

float4 PreviewRadiance(uint primitiveID, float2 bary, bool frontFace, uint pixelSeed, bool visibleSurface)
{
    float3 unused;
    return PreviewRadiance(primitiveID, bary, frontFace, pixelSeed, visibleSurface, false, RadianceIndex(), unused);
}
