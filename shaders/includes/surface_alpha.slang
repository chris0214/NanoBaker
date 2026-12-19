// must match mesh.rs
static const uint ALPHA_TEXTURE_NONE = 0xFFFFu;
static const uint ALPHA_WRAP_BIT = 1u << 16;
static const uint ALPHA_BLEND_BIT = 1u << 17;
static const uint ALPHA_LINEAR_BIT = 1u << 18;
static const uint ALPHA_FRONT_BIT = 1u << 19;
static const uint ALPHA_FADE_BIT = 1u << 20;

bool CameraCullsBack(uint primitiveID)
{
    return (asuint(Push.rt.mainUVs[primitiveID * 3].z) & ALPHA_FRONT_BIT) != 0;
}

// below this transmittance a shadow ray counts as fully blocked and stops traversing
static const float SHADOW_TRANSMITTANCE_EPSILON = 1e-3;

// Per triangle alpha of meshes in the transparent geometry groups.
// Stored in the zw of the 3 main uv entries of a triangle:
// uv0.z packed texture index | wrap bit | blend bit, uv0.w cutoff, uv1.z alpha multiplier, uv1.w transmission
struct TriangleAlpha
{
    // coverage in [0, 1], cutout is either 0 or 1
    float alpha;
    // fraction of the covered part that lets light through, tinted by the albedo. 0 for cutout
    float transmission;
    bool blend;

    static TriangleAlpha Get(uint primitiveID, float2 bary)
    {
        float u = bary.x;
        float v = bary.y;
        float w = 1.0 - u - v;

        float4 *mainUV = Push.rt.mainUVs;

        float4 uv0 = mainUV[primitiveID * 3 + 0];
        float4 uv1 = mainUV[primitiveID * 3 + 1];
        float4 uv2 = mainUV[primitiveID * 3 + 2];

        uint packed = asuint(uv0.z);
        uint textureIndex = packed & 0xFFFFu;
        bool wrapUV = (packed & ALPHA_WRAP_BIT) != 0;
        float cutoff = uv0.w;

        TriangleAlpha result;
        result.blend = (packed & ALPHA_BLEND_BIT) != 0;
        result.transmission = uv1.w;

        float alpha = uv1.z;
        if (textureIndex != ALPHA_TEXTURE_NONE)
        {
            float2 uv = uv0.xy * w + uv1.xy * u + uv2.xy * v;
            alpha *= SampleAlpha(uv, textureIndex, wrapUV, (packed & ALPHA_LINEAR_BIT) != 0);
        }
        alpha = saturate(alpha);

        if (!result.blend)
        {
            alpha = alpha >= cutoff ? 1.0 : 0.0;
        }

        result.alpha = alpha;
        return result;
    }
}

// Seed for stochastic alpha, derived from the ray so every sample makes a new decision
// but the same ray and triangle always make the same one (any hit can run more than once).
uint RayAlphaSeed(Ray ray)
{
    return hash_uint3(asuint(ray.D.x) ^ asuint(ray.P.x), asuint(ray.D.y) ^ asuint(ray.P.y), asuint(ray.D.z) ^ asuint(ray.P.z));
}

// Closest hit visibility of a transparent triangle.
// Stochastic: hit with probability alpha, unbiased coverage for path tracing.
// Otherwise: hit if alpha >= 0.5, for geometry queries that need a stable answer.
bool TriangleVisible(uint primitiveID, float2 bary, bool stochastic, uint seed, bool composite)
{
    TriangleAlpha a = TriangleAlpha::Get(primitiveID, bary);
    float alpha = a.alpha;

    if (alpha >= 1.0)
    {
        return true;
    }
    if (alpha <= 0.0)
    {
        return false;
    }

    // Defer partial glass coverage until the closest pane is known. Applying
    // tint to arbitrary traversal candidates would include glass behind walls.
    if (composite || (stochastic && a.transmission > 0.0)) return true;
    if (!stochastic)
    {
        return alpha >= 0.5;
    }

    return uint_to_float_incl(hash_uint2(seed, primitiveID)) < alpha;
}

// Light passing through a transparent triangle: the uncovered part (1 - alpha)
// plus the transmitted part of the covered surface, tinted by its albedo.
float3 PaneTransmittance(uint primitiveID, float2 bary, TriangleAlpha a)
{
    float3 transmittance = 1.0 - a.alpha;

    [branch]
    if (a.transmission > 0.0 && a.alpha > 0.0)
    {
        Surface surface = Surface::Get(primitiveID, bary);
        float3 albedo = SampleAlbedo(surface.coords, surface.lightmapGroup).rgb;
        transmittance += a.alpha * a.transmission * albedo;
    }

    return transmittance;
}

float3 TriangleTransmittance(uint primitiveID, float2 bary)
{
    return PaneTransmittance(primitiveID, bary, TriangleAlpha::Get(primitiveID, bary));
}
