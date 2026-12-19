// CausticFields packs 64 axial slices in an 8 x 8 grid. The third
// texture contains the mean entry and exit XY of transmitted photons.
// All six coordinates are premultiplied by sqrt(transmitted fraction)
// before filtering, so an empty texel cannot pull a path to the origin.
struct BeamPath
{
    float3 entry;
    float3 exitPoint;
    float fraction;
};

float3 MeshBeamSlice(uint cookie, float2 uv, uint layer, bool paths, out float2 delta, out BeamPath path)
{
    float2 tile = float2(layer & 7u, layer >> 3u);
    float2 coord = (tile * 192 + 0.5 + saturate(uv) * 191) / 1536;
    float4 s = SampleCookie(coord, cookie);
    float4 dir = SampleCookie(coord, cookie+1);
    delta = (dir.rg * 255 - 128) / 64;
    path = {};
    [branch] if (paths && s.a > 0)
    {
        float4 ends = SampleCookie(coord, cookie+2);
        path.entry = float3(ends.xy,dir.b);
        path.exitPoint = float3(ends.zw,dir.a);
        path.fraction = s.a;
    }
    float3 intensity = s.rgb * (255.0 / 32.0);
    return intensity * intensity;
}

float3 BeamPoint(float3 uvw, Light light, float3 right, float3 up)
{
    float2 xy = (saturate(uvw.xy)-0.5) * light.AreaOrCookieSize.x;
    float axial = light.SpotOuter + saturate(uvw.z) * light.AreaOrCookieSize.y;
    return light.position + right*xy.x + up*xy.y - light.direction*axial;
}

float3 MeshBeam(Light light, float3 p, float3 right, float3 up, inout float3 L, out BeamPath path)
{
    path = {};
    float3 q = p - light.position;
    float z = (dot(q, -light.direction) - light.SpotOuter) / light.AreaOrCookieSize.y;
    float2 xy = float2(dot(q, right), dot(q, up)) / light.AreaOrCookieSize.x;
    float edge = 0.5 - max(abs(xy.x), abs(xy.y));
    if (edge <= 0 || z <= 0 || z >= 1) return 1;
    float f = z * 63;
    uint k = min(62u, (uint)f);
    float2 a, b;
    BeamPath pa, pb;
    bool paths = light.SpotInnerPercent == -9 && light.CastShadows();
    float3 lo = MeshBeamSlice(light.cookie, xy+0.5, k, paths, a, pa);
    float3 hi = MeshBeamSlice(light.cookie, xy+0.5, k+1, paths, b, pb);
    float w = saturate(min(edge*48, min(z, 1-z)*63));
    float3 flux = lerp(float3(1), lerp(lo, hi, f-k), w);
    float brightness = max(1e-5, Luminance(flux));
    float wa = pa.fraction * Luminance(lo) * (1-(f-k));
    float wb = pb.fraction * Luminance(hi) * (f-k);
    float bent = wa*pa.fraction + wb*pb.fraction;
    if (bent>1e-6)
    {
        path.entry = BeamPoint((pa.entry*wa+pb.entry*wb)/bent,light,right,up);
        path.exitPoint = BeamPoint((pa.exitPoint*wa+pb.exitPoint*wb)/bent,light,right,up);
        path.fraction = saturate(w*bent/brightness);
    }
    // The planes store energy projected onto the optical axis. Reorient
    // the irradiance vector for the receiver cosine and the probe moments.
    float2 delta = w * lerp(a * Luminance(lo), b * Luminance(hi), f-k) / brightness;
    float3 v = L - dot(L, light.direction) * (delta.x*right + delta.y*up);
    float norm = max(length(v), 1e-6);
    L = v / norm;
    return flux * norm;
}

// The lens already integrated the interfaces. Only trace the two external
// legs. A point light uses the SAME disk sample as the straight contribution.
float3 BeamVisibility(BeamPath path, Ray direct, float3 normal, ShadowTerminator terminator, bool pointLight)
{
    float3 visibility = 1;
    float3 toExit = path.exitPoint - direct.P;
    float dist = length(toExit);
    Ray segment;
    if (dist > .0001)
    {
        segment.P = direct.P;
        segment.D = toExit / dist;
        segment.tMin = 0;
        segment.tMax = dist;
        terminator.OffsetShadowRay(segment, normal, segment.D);
        visibility = TraceShadowRay(segment);
    }
    if (!any(visibility > 0)) return 0;
    segment.P = path.entry;
    segment.tMin = .0001;
    segment.D = direct.D;
    segment.tMax = RAY_MAX;
    if (pointLight)
    {
        float3 toLamp = direct.P + direct.tMax*direct.D - path.entry;
        segment.tMax = length(toLamp);
        if (segment.tMax <= segment.tMin) return visibility;
        segment.D = toLamp / segment.tMax;
    }
    return visibility * TraceShadowRay(segment);
}
