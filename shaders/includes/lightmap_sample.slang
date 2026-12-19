// visibility.w of a sample, see adjust_samples.slang:
// 0 jittered sample at (bary, primitive), SAMPLE_FIXED_IN_PLACE same but never jittered,
// anything else is a sample moved by leak detection that stores (position, packed normal)
static const uint SAMPLE_FIXED_IN_PLACE = PACKED_NORMAL_UNUSED;

// The cosine lobe is built around the shading normal, with smooth normals part of it points
// under the actual triangle. Light can't arrive from there, so those directions count as zero.
bool IsAboveSurface(float3 direction, float3 geometricNormalWS)
{
    return dot(direction, geometricNormalWS) > 0.0;
}

// terminator is only set up for jittered samples, fixed samples (moved by leak detection,
// no room to jitter or jitter disabled) get ShadowTerminator::None()
// moved samples have no triangle, their geometric normal is the shading normal
void CreateSample(uint index, uint sampleIndex, uint sampleCount, out float3 positionWS, out float3 normalWS, out float3 geometricNormalWS, out uint3 indexing, out ShadowTerminator terminator)
{
    uint pixelSeed = RNGPixelInit1D(index);
    indexing = BlueNoiseIndexing(pixelSeed, sampleIndex, ~0u, sampleCount, SamplingPattern::BlueNoiseFirst);

    float4 visibility = Push.rt.visibility[index];
    uint flag = asuint(visibility.w);
    bool inPlace = flag == SAMPLE_FIXED_IN_PLACE;
    bool moved = flag != 0u && !inPlace;

    [branch]
    if (moved)
    {
        positionWS = visibility.xyz;
        normalWS = UnpackNormalOctahedron(visibility.w);
        geometricNormalWS = normalWS;
        terminator = ShadowTerminator::None();
        return;
    }

    float2 bary = visibility.xy;
    uint primitiveID = asuint(visibility.z);

    [branch]
    if (JITTER_BARYCENTRICS > 0 && !inPlace)
    {
        Vertex[3] v = TriangleVertices(primitiveID);

        float2 uv0 = v[0].uv;
        float2 uv1 = v[1].uv;
        float2 uv2 = v[2].uv;
        uint resolution = v[0].Resolution();

        float2 duv1 = uv1 - uv0;
        float2 duv2 = uv2 - uv0;

        float det = duv1.x * duv2.y - duv1.y * duv2.x;
        float invDetSigned = abs(det) > 1e-12 ? 1.0 / det : 0.0;

        float2 xiAA = SobolBurleySample2D(indexing.x, DIMENSION_AA, indexing.y, indexing.z);
        // inspired by cycles
        // https://projects.blender.org/blender/cycles/src/branch/main/src/kernel/integrator/init_from_bake.h
        const uint attempts = 10;
        [loop]
        for (uint i = 0; i < attempts; i++)
        {
            // barycentrics here are not always texel centers but centroids
            // jittering always by half a texel means they can end up in another texel
            // but it seems fine for now
            float2 jitterUV = (xiAA - 0.5) / (float)resolution;

            float2 dBary;
            dBary.x = (duv2.y * jitterUV.x - duv2.x * jitterUV.y) * invDetSigned;
            dBary.y = (-duv1.y * jitterUV.x + duv1.x * jitterUV.y) * invDetSigned;

            float2 jBary = bary + dBary;

            bool inside = jBary.x > 0.0 && jBary.y > 0.0 && (jBary.x + jBary.y) < 1.0;
            if (inside)
            {
                bary = jBary;
                break;
            }

            xiAA = hash_float2_to_float2(xiAA);
        }
    }

    bool frontFace = index < BACKFACE_TEXEL_START;
    Surface surface = Surface::Get(primitiveID, bary, frontFace);
    positionWS = RayOffset(surface.P, surface.Ng);
    normalWS = surface.N;
    geometricNormalWS = surface.Ng;
    terminator = inPlace ? ShadowTerminator::None() : ShadowTerminator::Create(primitiveID, bary, surface.Ng, frontFace, surface.shadowTerminator);
}

// Builds the shadowmask shadow ray, false if the position is outside the light range or spot cone.
// xi samples the light's shadow angle (directional) or radius (point/spot) for soft shadows,
// the same way ShadeLightDirect does.
bool ShadowMaskRay(Light light, float3 positionWS, float2 xi, out Ray shadowRay, out float3 L)
{
    shadowRay.P = positionWS;
    shadowRay.tMin = 0;

    LightType ty = light.Type();

    if (ty == LightType::Directional)
    {
        L = GetDirectionalLightAngle(light.direction, light.ShadowRadiusOrAngle, xi);
        shadowRay.D = L;
        shadowRay.tMax = RAY_MAX;
    }
    else
    {
        // range and spot cone are tested against the light center so the mask
        // footprint does not depend on the sampled shadow position
        float3 positionToCenter = light.position - positionWS;
        float centerDistanceSquare = dot(positionToCenter, positionToCenter);

        if (centerDistanceSquare > (light.range * light.range))
        {
            L = normalize(positionToCenter);
            return false;
        }

        if (ty == LightType::Spot)
        {
            float spotScale;
            float spotOffset;
            SpotLightScaleOffset(light.SpotOuter + 1, light.SpotInnerPercent, spotScale, spotOffset);

            if (SpotLightAngleAttenuation(light.direction, normalize(positionToCenter), spotScale, spotOffset) <= 0.0)
            {
                L = normalize(positionToCenter);
                return false;
            }
        }

        float3 lightPosition = light.position;
        if (light.ShadowRadiusOrAngle > 0.0)
        {
            lightPosition = RandomPointOnOrientedDisk(light.position, light.ShadowRadiusOrAngle, positionWS, xi);
        }

        float3 positionToLight = lightPosition - positionWS;
        float distanceSquare = dot(positionToLight, positionToLight);

        L = positionToLight * rsqrt(max(distanceSquare, 1e-12));
        shadowRay.D = L;
        shadowRay.tMax = sqrt(distanceSquare);
    }

    return true;
}

// shadowmask is a single channel, colored transmittance is reduced to its luminance
float ShadowMaskVisibility(Light light, float3 positionWS, float3 normalWS, float2 xi, ShadowTerminator terminator, out float3 L)
{
    Ray shadowRay;
    if (!ShadowMaskRay(light, positionWS, xi, shadowRay, L))
    {
        return 0.0;
    }

    // facing away, no need to trace
    if (dot(normalWS, L) <= 0.0)
    {
        return 0.0;
    }

    terminator.OffsetShadowRay(shadowRay, normalWS, L);
    return Luminance(TraceShadowRay(shadowRay));
}
