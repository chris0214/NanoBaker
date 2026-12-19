#if ENABLE_RAY_QUERY
uint GlobalPrimitiveID(uint group, uint geometryID, uint localPrimitiveID)
{
    uint variant = group * 2 + geometryID;

    [flatten]
    if (variant == 1)
    {
        return localPrimitiveID + GEOMETRIES_1_OFFSET;
    }
    else if (variant == 2)
    {
        return localPrimitiveID + GEOMETRIES_2_OFFSET;
    }
    else if (variant == 3)
    {
        return localPrimitiveID + GEOMETRIES_3_OFFSET;
    }
    else
    {
        return localPrimitiveID; // no offset
    }
}

uint CandidateGlobalPrimitiveID<let T : uint>(inout RayQuery<T> query)
{
    uint primitiveID = query.CandidatePrimitiveIndex();
    uint geometryID = query.CandidateGeometryIndex();
    uint group = query.CandidateInstanceID();

    return GlobalPrimitiveID(group, geometryID, primitiveID);
}

void QueryHandleAlpha<let T : uint>(inout RayQuery<T> query, bool stochasticAlpha, uint alphaSeed, bool frontCards, bool composite)
{
    if (query.CandidateType() != CANDIDATE_NON_OPAQUE_TRIANGLE)
    {
        return;
    }

    uint primitiveID = CandidateGlobalPrimitiveID(query);
    if (frontCards && !query.CandidateTriangleFrontFace() && CameraCullsBack(primitiveID)) return;
    float2 bary = query.CandidateTriangleBarycentrics();

    if (TriangleVisible(primitiveID, bary, stochasticAlpha, alphaSeed, composite))
    {
        query.CommitNonOpaqueTriangleHit();
    }
}

// Multiplies the transmittance of every non opaque candidate, never commits them.
// Transparent geometries are built with NO_DUPLICATE_ANY_HIT_INVOCATION so every triangle
// is reported once. Opaque triangles commit on their own and end the search
// (RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH), which means fully blocked.
float3 QueryShadowTransmittance<let T : uint>(inout RayQuery<T> query)
{
    float3 transmittance = 1.0;

    while (query.Proceed())
    {
        if (query.CandidateType() != CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            continue;
        }

        uint primitiveID = CandidateGlobalPrimitiveID(query);
        float2 bary = query.CandidateTriangleBarycentrics();

        transmittance *= TriangleTransmittance(primitiveID, bary);

        if (all(transmittance <= SHADOW_TRANSMITTANCE_EPSILON))
        {
            query.Abort();
            return 0.0;
        }
    }

    if (query.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        return 0.0;
    }

    return transmittance;
}
#endif

bool TraceRayInternal(Ray ray, out Hit hit, bool stochasticAlpha, bool frontCards = false, bool composite = false)
{
    hit = {};

    uint alphaSeed = stochasticAlpha ? RayAlphaSeed(ray) : 0u;

#if ENABLE_RAY_QUERY
    if (HARDWARE_RT == 1)
    {
        RayDesc rayDesc;
        rayDesc.Origin = ray.P;
        rayDesc.Direction = ray.D;
        rayDesc.TMin = ray.tMin;
        rayDesc.TMax = ray.tMax;

        RayQuery query;
        query.TraceRayInline(TopLevelAS, RAY_FLAG_NONE, 0x01, rayDesc);

        while (query.Proceed())
        {
            QueryHandleAlpha(query, stochasticAlpha, alphaSeed, frontCards, composite);
        }

        if (query.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
        {
            hit.bary = query.CommittedTriangleBarycentrics();
            hit.primitiveID = query.CommittedPrimitiveIndex();
            uint geometryID = query.CommittedGeometryIndex();
            uint group = query.CommittedInstanceID();

            hit.primitiveID = GlobalPrimitiveID(group, geometryID, hit.primitiveID);

            hit.t = query.CommittedRayT();
            hit.frontFace = query.CommittedTriangleFrontFace();
            return true;
        }
        return false;
    }
    else
#endif
    {
        float3 transmittance;
        return BVHTraceRay(ray, hit, false, false, stochasticAlpha, alphaSeed, transmittance, frontCards, composite);
    }
}

// Thin, straight-through transmission. Keep the original origin so distance
// based AO and the emitter PDF measure the complete unbroken segment.
static const uint MAX_PANE_LAYERS = 16;
bool TraceRadianceRay(Ray ray, out Hit hit, out float3 tint)
{
    tint = 1.0;
    [loop]
    for (uint layer = 0; layer <= MAX_PANE_LAYERS; ++layer)
    {
        if (!TraceRayInternal(ray, hit, true)) return false;
        // mesh.rs writes zero here for opaque, cutout and ordinary fade.
        if (Push.rt.mainUVs[hit.primitiveID * 3 + 1].w <= 0.0) return true;
        TriangleAlpha a = TriangleAlpha::Get(hit.primitiveID, hit.bary);
        float scatter = a.alpha * (1.0 - a.transmission);
        if (uint_to_float_incl(hash_uint2(RayAlphaSeed(ray), hit.primitiveID)) < scatter)
            return true;
        // The uncovered and transmitted portions share the same direction.
        // Condition on passing the pane so their expected weight equals the
        // shadow ray's exact transmittance. A clear pane adds no variance.
        float pass = (1.0 - a.alpha) + a.alpha * a.transmission;
        tint *= PaneTransmittance(hit.primitiveID, hit.bary, a) / max(pass, 1e-20);
        if (layer == MAX_PANE_LAYERS || all(tint <= SHADOW_TRANSMITTANCE_EPSILON))
        {
            tint = 0.0;
            return false;
        }
        ray.tMin = asfloat(asuint(hit.t) + 1u);
        if (ray.tMin >= ray.tMax) return false;
    }
    return false;
}

// Closest hit for geometry queries (leak detection, probe placement, preview visibility).
// Semi transparent surfaces are hit if alpha >= 0.5, so the result does not change per sample.
bool TraceRayAlphaTested(Ray ray, out Hit hit)
{
    return TraceRayInternal(ray, hit, false);
}

float3 TraceTransmittance(Ray ray, uint instanceMask, bool shadowRenderers)
{
#if ENABLE_RAY_QUERY
    if (HARDWARE_RT == 1)
    {
        RayDesc rayDesc;
        rayDesc.Origin = ray.P;
        rayDesc.Direction = ray.D;
        rayDesc.TMin = ray.tMin;
        rayDesc.TMax = ray.tMax;

        RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> query;
        query.TraceRayInline(TopLevelAS, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH, instanceMask, rayDesc);

        return QueryShadowTransmittance(query);
    }
    else
#endif
    {
        Hit hit = {};
        float3 transmittance;
        BVHTraceRay(ray, hit, true, shadowRenderers, false, 0u, transmittance);
        return transmittance;
    }
}

// Fraction of light that reaches the end of the ray, in [0, 1] per channel.
// Excludes renderers with no shadow casting.
float3 TraceShadowRay(Ray ray)
{
    return TraceTransmittance(ray, 0x02, false);
}

// Same as TraceShadowRay but includes renderers with no shadow casting.
float3 TraceAnyHit(Ray ray)
{
    return TraceTransmittance(ray, 0x01, true);
}
