// Copyright 2026 克里斯提亚娜
// Match Glim's LightMesh.shader emitters in the probe only. The first opaque
// surface limits the ray, so a lamp behind a wall cannot shine through it.
bool Emitter(Ray ray, inout float distance, out float3 emission, out uint source)
{
    source = uint::maxValue;
    emission = 0;
    bool found = false;
    for (uint index=0; index<Push.lightCount; ++index)
    {
        Light light = Push.lights[index];
        LightType ty = light.Type();
        if (all(light.color <= 0)) continue;
        float t;
        float area;
        if (ty == LightType::Directional)
        {
            float theta = 0.5 * light.ShadowRadiusOrAngle;
            if (theta <= 0 || dot(light.direction, ray.D) < cos(theta)) continue;
            t = ray.tMax * 0.999;
            area = 2.0 * float.getPi() * (1.0 - cos(theta));
        }
        else if (ty == LightType::Area)
        {
            float facing = dot(light.direction, ray.D);
            if (facing > -1e-5) continue;
            t = dot(light.position-ray.P,light.direction)/facing;
            float3 p = ray.P + t*ray.D - light.position;
            float2 uv = float2(dot(p,cross(light.up,light.direction)), dot(p,light.up));
            if (any(abs(uv) > 0.5*light.AreaOrCookieSize)) continue;
            area = float.getPi() * light.AreaOrCookieSize.x * light.AreaOrCookieSize.y;
        }
        else if (ty == LightType::Point || ty == LightType::Spot)
        {
            if (ty == LightType::Spot && dot(light.direction,-ray.D) < cos(radians(light.SpotOuter)*0.5)) continue;
            float radius = max(0.002,light.ShadowRadiusOrAngle);
            float3 toLight = light.position-ray.P;
            float along = dot(toLight,ray.D);
            // Small bulbs can be many thousands of radii away. Avoid
            // subtracting two nearly equal squared distances.
            float3 lateral = toLight - along*ray.D;
            float d = radius*radius - dot(lateral,lateral);
            if (d < 0) continue;
            t = along - sqrt(d);
            area = 4.0 * float.getPi() * radius*radius;
        }
        else continue;
        if (t < ray.tMin || t >= distance) continue;
        distance = t;
        source = index;
        emission = light.color / max(0.001,area);
        found = true;
    }
    return found;
}

// Keep the visible lamp separate from the window and sky terms. Only
// direct lamp hits participate in the metal light-sampling estimator.
struct ReflectedSegment
{
    float3 color;
    float3 weight;
    Hit surface;
    uint source;
};

bool ReflectedHit(inout Ray ray, out Hit hit)
{
    // Ignore only primary probe visibility. Continue through any number of
    // excluded surfaces without consuming the transparent-layer budget.
    [loop] while (TraceRayInternal(ray,hit,false,false,true))
    {
#if defined(GLIM_PROBE_CAPTURE)
        const uint skipProbeBit=1u<<21;
        if ((asuint(Push.rt.mainUVs[hit.primitiveID*3].z)&skipProbeBit)!=0)
        {
            float next=asfloat(asuint(hit.t)+1u);
            if (!(next>ray.tMin && next<ray.tMax)) return false;
            ray.tMin=next;
            continue;
        }
#endif
        return true;
    }
    return false;
}

ReflectedSegment TraceReflected(Ray ray, uint seed, float3 fallback, bool lightOnly)
{
    ReflectedSegment segment = {};
    segment.surface.primitiveID = uint::maxValue;
    segment.source = uint::maxValue;
    Hit hit;
    // Compose in depth order. A fractional pane must not pop from completely
    // invisible to completely solid as its coverage passes 50 percent.
    float3 tint = 1.0;
    float distance = ray.tMax;
    float3 lamp = 0;
    bool emitter = false;
    uint source = uint::maxValue;
    if ((Push.flags & 1u) != 0) emitter = Emitter(ray, distance, lamp, source);
    if (lightOnly && !emitter) return segment;
    ray.tMax = distance;
    [loop]
    for (uint layer = 0; layer <= MAX_PANE_LAYERS; ++layer)
    {
        if (ray.tMin >= ray.tMax || !ReflectedHit(ray, hit))
        {
            if (emitter)
            {
                segment.source = source;
                segment.weight = tint * lamp;
            }
            else segment.color += tint * ((Push.flags & 2u) != 0 ? SampleSkybox(ray.D) : fallback);
            return segment;
        }
        ray.tMin = asfloat(asuint(hit.t) + 1u);
        if (!hit.frontFace && !Surface::Get(hit.primitiveID,hit.bary,false).backfaceGI) continue;
        uint flags = asuint(Push.rt.mainUVs[hit.primitiveID * 3].z);
        bool blend = (flags & ALPHA_BLEND_BIT) != 0;
        if (!blend)
        {
            segment.surface = hit;
            segment.weight = tint;
            return segment;
        }
        TriangleAlpha a = {};
        a = TriangleAlpha::Get(hit.primitiveID, hit.bary);
        // The actual BIRP probe draws Standard Fade with SrcAlpha blending.
        // Only the visible layer follows that blend. Its lighting and the
        // lighting of surfaces behind it still use physical transmission.
        if ((flags & ALPHA_FADE_BIT) != 0) a.transmission = 0.0;
        float coverage = a.alpha * (1.0 - a.transmission);
        if (!lightOnly && coverage > 0.0)
            segment.color += tint * coverage * PreviewRadiance(hit.primitiveID, hit.bary, hit.frontFace, seed, true).rgb;
        tint *= PaneTransmittance(hit.primitiveID, hit.bary, a);
        if (all(tint <= SHADOW_TRANSMITTANCE_EPSILON)) return segment;
    }
    return segment;
}

float3 ResolveReflected(ReflectedSegment segment, uint seed)
{
    Hit hit = segment.surface;
    if (hit.primitiveID == uint::maxValue) return segment.color + segment.weight;
    return segment.color + segment.weight * PreviewRadiance(hit.primitiveID, hit.bary, hit.frontFace, seed, true).rgb;
}

float3 ProbeRay(Ray ray, uint seed, float3 fallback)
{
    return ResolveReflected(TraceReflected(ray, seed, fallback, false), seed);
}
