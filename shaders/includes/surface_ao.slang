// Copyright 2026 克里斯提亚娜
// A cosine-weighted visibility sample. The same estimator is used on both grids.
float SurfaceVisibility(float3 p, float3 n, float3 ng, uint3 indexing, float radius, float strength)
{
    if (radius <= 0.0 || strength <= 0.0) return 1.0;
    float2 u = SobolBurleySample2D(indexing.x, 0x101u, indexing.y, indexing.z);
    Ray ray;
    ray.P = p;
    ray.D = RandomDirectionInHemisphereCosine(n, u);
    ray.tMin = 0;
    ray.tMax = radius;
    if (!IsAboveSurface(ray.D, ng)) return 1.0;

    Hit hit;
    float3 tint;
    if (!TraceRadianceRay(ray, hit, tint)) return 1.0;
    float weight = pow(saturate(1.0 - hit.t / radius), AO_FALLOFF);
    return 1.0 - saturate(strength) * weight * saturate(Luminance(tint));
}
