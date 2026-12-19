// Spherical rectangle sampling (Urena et al. 2013). x and y are the unit edge directions.
struct SphericalRectangle
{
    float3 o;
    float3 x;
    float3 y;
    float3 z;
    float x0;
    float x1;
    float y0;
    float y1;
    float z0;
    float b0;
    float b1;
    float k;
    float solidAngle;

    static SphericalRectangle Create(float3 p, float3 corner, float3 x, float3 y, float2 size)
    {
        SphericalRectangle r;
        r.o = p;
        r.x = x;
        r.y = y;
        r.z = cross(x, y);

        float3 d = corner - p;
        r.z0 = dot(d, r.z);
        if (r.z0 > 0.0)
        {
            r.z = -r.z;
            r.z0 = -r.z0;
        }
        r.x0 = dot(d, x);
        r.y0 = dot(d, y);
        r.x1 = r.x0 + size.x;
        r.y1 = r.y0 + size.y;

        float4 diff = float4(r.x0, r.y1, r.x1, r.y0) - float4(r.x1, r.y0, r.x0, r.y1);
        float4 nz = float4(r.y0, r.x1, r.y1, r.x0) * diff;
        nz = nz / sqrt(r.z0 * r.z0 * diff * diff + nz * nz);
        float g0 = acos(clamp(-nz.x * nz.y, -1.0, 1.0));
        float g1 = acos(clamp(-nz.y * nz.z, -1.0, 1.0));
        float g2 = acos(clamp(-nz.z * nz.w, -1.0, 1.0));
        float g3 = acos(clamp(-nz.w * nz.x, -1.0, 1.0));

        r.b0 = nz.x;
        r.b1 = nz.z;
        r.k = 2.0 * float.getPi() - g2 - g3;
        r.solidAngle = g0 + g1 - r.k;
        if (!isfinite(r.solidAngle))
        {
            r.solidAngle = 0.0;
        }
        return r;
    }

    // Small solid angles lose too much precision, area sampling is fine there anyway.
    bool UseForSampling()
    {
        return solidAngle >= 3e-4;
    }

    // Returns the sampled point on the rectangle, uniform in solid angle.
    float3 Sample(float2 xi)
    {
        float au = xi.x * solidAngle + k;
        float fu = (cos(au) * b0 - b1) / sin(au);
        float cu = clamp((fu > 0.0 ? 1.0 : -1.0) * rsqrt(fu * fu + b0 * b0), -1.0, 1.0);
        float xu = clamp(-(cu * z0) / max(sqrt(1.0 - cu * cu), 1e-7), x0, x1);

        float d = sqrt(xu * xu + z0 * z0);
        float h0 = y0 / sqrt(d * d + y0 * y0);
        float h1 = y1 / sqrt(d * d + y1 * y1);
        float hv = lerp(h0, h1, xi.y);
        float hv2 = hv * hv;
        float yv = (hv2 < 1.0 - 1e-6) ? (hv * d) / sqrt(1.0 - hv2) : y1;

        return o + xu * x + yv * y + z0 * z;
    }
};
