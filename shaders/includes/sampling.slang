float CalculateTriangleArea(uint primitiveID)
{
    uint *indices = Push.rt.indices;
    Vertex *vertices = Push.rt.vertices;
    uint i0 = indices[primitiveID * 3 + 0];
    uint i1 = indices[primitiveID * 3 + 1];
    uint i2 = indices[primitiveID * 3 + 2];

    float3 p0 = vertices[i0].position;
    float3 p1 = vertices[i1].position;
    float3 p2 = vertices[i2].position;

    float3 edge1 = p1 - p0;
    float3 edge2 = p2 - p0;

    float3 crossProduct = cross(edge1, edge2);
    float area = 0.5f * length(crossProduct);

    return area;
}

float3 RandomDirectionInSphere(float2 xi)
{
    float z = 1.0 - 2.0 * xi.x;
    float phi = 2.0 * float.getPi() * xi.y;

    float r = sqrt(saturate(1.0 - z * z));

    return float3(r * cos(phi), r * sin(phi), z);
}

float3 RandomDirectionInHemisphereCosine(float3 normal, float2 rand)
{
    // Malley's method: project an area-uniform disk sample up to the hemisphere.
    // The concentric disk mapping keeps the Sobol strata intact, polar mapping stretches them.
    float2 d = SampleDiskConcentric(rand);
    float3 localDir = float3(d, sqrt(saturate(1.0 - dot(d, d))));

    // Build tangent basis around the normal
    float3 up = abs(normal.z) < 0.999 ? float3(0, 0, 1) : float3(1, 0, 0);
    float3 tangent = normalize(cross(up, normal));
    float3 bitangent = cross(normal, tangent);

    // Transform to world space
    return tangent * localDir.x + bitangent * localDir.y + normal * localDir.z;
}

void AccumulateColor(inout float4 previous, uint sampleIndex, float4 color)
{
    if (sampleIndex == 0)
    {
        previous = color;
    }
    else
    {
        float weight = 1.0 / (float(sampleIndex) + 1.0);
        float4 accumulatedColor = lerp(previous, color, weight);
        previous = accumulatedColor;
    }
}

// window scales bands 1 and 2, see SHWindowL2
void AccumulateL2(inout SHProbeL2 previous, uint sampleIndex, float3 color, float3 wi, float2 window = float2(1.0, 1.0))
{
    // flip Z for Unity
    wi.z = -wi.z;

    float3 color1 = color * window.x;
    float3 color2 = color * window.y;

    previous.sh[0].xyz += color * Y0() * A_HAT_0 * L0_NORMALIZATION;

    previous.sh[1].xyz += color1 * Y1_1(wi) * A_HAT_1 * L1_NORMALIZATION;
    previous.sh[2].xyz += color1 * Y10(wi) * A_HAT_1 * L1_NORMALIZATION;
    previous.sh[3].xyz += color1 * Y11(wi) * A_HAT_1 * L1_NORMALIZATION;

    previous.sh[4].xyz += color2 * Y2_2(wi) * A_HAT_2 * L2_2_NORMALIZATION;
    previous.sh[5].xyz += color2 * Y2_1(wi) * A_HAT_2 * L2_2_NORMALIZATION;
    previous.sh[6].xyz += color2 * Y20(wi) * A_HAT_2 * L20_NORMALIZATION;
    previous.sh[7].xyz += color2 * Y21(wi) * A_HAT_2 * L2_2_NORMALIZATION;
    previous.sh[8].xyz += color2 * Y22(wi) * A_HAT_2 * L22_NORMALIZATION;
}

void AccumulateL1LightmapDirect(inout SHProbeL2 previous, float3 color, float3 wi, float3 normalWS)
{
    // flip Z for Unity
    wi.z = -wi.z;
    normalWS.z = -normalWS.z;

    float NoL = saturate(dot(wi, normalWS) * 4.0);
    float AY0 = 0.25;
    float AY1 = 0.50;

    color *= NoL;

    if (NoL > 0.001)
    {
        previous.sh[0].xyz += color * AY0;

        float luma = Luminance(color);

        previous.sh[3].xyz += luma * wi.x * AY1;
        previous.sh[1].xyz += luma * wi.y * AY1;
        previous.sh[2].xyz += luma * wi.z * AY1;
    }
}

void AccumulateL1LightmapIndirect(inout SHProbeL2 previous, float3 color, float3 wi, float3 normalWS)
{
    float NoL = saturate(dot(wi, normalWS));
    color *= 1.0 / NoL;

    // flip Z for Unity
    wi.z = -wi.z;
    normalWS.z = -normalWS.z;

    color *= saturate(NoL * 4.0);

    float AY0 = 0.25;
    float AY1 = 0.50;
    if (NoL > 0.001)
    {
        previous.sh[0].xyz += color * AY0;

        float luma = Luminance(color);

        previous.sh[3].xyz += luma * wi.x * AY1;
        previous.sh[1].xyz += luma * wi.y * AY1;
        previous.sh[2].xyz += luma * wi.z * AY1;
    }
}

float3 EncodeCombinedSHL1(SHProbeL2 probe)
{
    float3 L1x = probe.sh[3].xyz;
    float3 L1y = probe.sh[1].xyz;
    float3 L1z = probe.sh[2].xyz;

    float3 combined = float3(L1x.x, L1y.x, L1z.x);
    return combined;
}

float MISWeight(float a, float b)
{
    if (a <= 0.0)
    {
        return 0.0;
    }
    if (isinf(a))
    {
        return 1.0;
    }
    if (isinf(b))
    {
        return 0.0;
    }

    float r = b / a;
    return 1.0 / (1.0 + r * r);
}

float Luminance(float3 rgb)
{
    return dot(rgb, float3(0.2126, 0.7152, 0.0722));
}

float IndirectVisibility(float distance, float radius, float intensity)
{
    return distance < radius ? 1.0 - intensity : 1.0;
}

void ValidateSampleColor(inout float4 color)
{
    if (any(!isfinite(color)))
    {
        color = 0.0;
    }
    color = max(0.0, color);
}
