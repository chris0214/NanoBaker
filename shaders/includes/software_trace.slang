#pragma warning(disable: 41035)

float4 UnpackBytes(uint p)
{
    return float4((uint4(p, p, p, p) >> uint4(0, 8, 16, 24)) & 0xFFu);
}

float SafeDirComponent(float d)
{
    const float EPS = 1e-15f;
    if (abs(d) < EPS)
        return (asuint(d) & 0x80000000u) != 0u ? -EPS : EPS;
    return d;
}

// Half-open rule in the sheared ray plane. Adjacent triangles share an
// edge with opposite winding and exactly one must attenuate the shadow.
bool OwnsPaneEdge(float2 p, float2 q, float det)
{
    bool topLeft = p.y == q.y ? p.x < q.x : p.y < q.y;
    return det > 0.0 ? topLeft : !topLeft;
}

// shadowRay: any hit, accumulates the transmittance of every transparent triangle along the ray.
// Each transparent triangle is referenced by exactly one leaf (the builder never spatially splits them),
// so the product needs no deduplication and the order of hits does not matter.
// Returns true if the ray is fully blocked, transmittance is 0 then.
// Otherwise closest hit, transparent triangles are tested with TriangleVisible.
[ForceInline]
bool BVHTraceRay(Ray ray, out Hit hit, bool shadowRay, bool shadowRenderers, bool stochasticAlpha, uint alphaSeed, out float3 transmittance, bool frontCards = false, bool composite = false)
{
    hit = {};
    transmittance = 1.0;

    float3 O = ray.P;
    float3 D = float3(SafeDirComponent(ray.D.x), SafeDirComponent(ray.D.y), SafeDirComponent(ray.D.z));
    float tmax = ray.tMax;

    float3 invDir = rcp(D);
    float3 ad = abs(ray.D);
    uint kz = ad.x > ad.y ? (ad.x > ad.z ? 0u : 2u) : (ad.y > ad.z ? 1u : 2u);
    uint kx = (kz + (ray.D[kz] < 0.0 ? 2u : 1u)) % 3u;
    uint ky = 3u - kz - kx;
    float2 shear = float2(ray.D[kx], ray.D[ky]) * invDir[kz];
    bool3 neg = D < 0.0;
    uint octinv = 7u - ((neg.x ? 4u : 0u) | (neg.y ? 2u : 0u) | (neg.z ? 1u : 0u));
    uint octinv4 = octinv * 0x1010101u;

    uint2 stack[32];
    uint stackPtr = 0;
    uint2 nodeGroup = uint2(0, 0x80000000u);
    uint2 triGroup = uint2(0, 0u);

    float2 uv = float2(0, 0);
    uint hitTriIndex = 0;
    float hitA = 0;

    float4 *bvhNodes = Push.rt.BVHNodes;
    float4 *bvhTriangles = Push.rt.BVHTriangles;

    while (true)
    {
        if (nodeGroup.y > 0x00FFFFFFu)
        {
            uint mask = nodeGroup.y;
            uint childBitIndex = firstbithigh(mask);
            uint childNodeBaseIndex = nodeGroup.x;

            nodeGroup.y &= ~(1u << childBitIndex);
            if (nodeGroup.y > 0x00FFFFFFu)
            {
                stack[stackPtr++] = nodeGroup;
            }

            uint slotIndex = (childBitIndex - 24u) ^ octinv;
            uint relativeIndex = countbits(mask & ~(0xFFFFFFFFu << slotIndex));
            uint childNodeIndex = childNodeBaseIndex + relativeIndex;

            float4 n0 = bvhNodes[childNodeIndex * 5 + 0];
            float4 n1 = bvhNodes[childNodeIndex * 5 + 1];
            float4 n2 = bvhNodes[childNodeIndex * 5 + 2];
            float4 n3 = bvhNodes[childNodeIndex * 5 + 3];
            float4 n4 = bvhNodes[childNodeIndex * 5 + 4];

            uint packed = asuint(n0.w);
            int3 ex = (int3(asint(packed)) << int3(24, 16, 8)) >> 24;
            float3 nodeInvDir = asfloat(uint3(ex + 127) << 23) * invDir;
            float3 nodePos = (n0.xyz - O) * invDir;

            uint2 xl = neg.x ? asuint(n3.zw) : asuint(n2.xy);
            uint2 xh = neg.x ? asuint(n2.xy) : asuint(n3.zw);
            uint2 yl = neg.y ? asuint(n4.xy) : asuint(n2.zw);
            uint2 yh = neg.y ? asuint(n2.zw) : asuint(n4.xy);
            uint2 zl = neg.z ? asuint(n4.zw) : asuint(n3.xy);
            uint2 zh = neg.z ? asuint(n3.xy) : asuint(n4.zw);
            uint2 meta2 = asuint(n1.zw);

            uint hitmask = 0;

            [unroll]
            for (int i = 0; i < 2; ++i)
            {
                uint meta = meta2[i];
                float4 lox = UnpackBytes(xl[i]);
                float4 loy = UnpackBytes(yl[i]);
                float4 loz = UnpackBytes(zl[i]);
                float4 hix = UnpackBytes(xh[i]);
                float4 hiy = UnpackBytes(yh[i]);
                float4 hiz = UnpackBytes(zh[i]);

                float4 tminx = lox * nodeInvDir.x + nodePos.x;
                float4 tmaxx = hix * nodeInvDir.x + nodePos.x;
                float4 tminy = loy * nodeInvDir.y + nodePos.y;
                float4 tmaxy = hiy * nodeInvDir.y + nodePos.y;
                float4 tminz = loz * nodeInvDir.z + nodePos.z;
                float4 tmaxz = hiz * nodeInvDir.z + nodePos.z;

                float4 cmin = max(max(max(tminx, tminy), tminz), 0.0);
                float4 cmax = min(min(min(tmaxx, tmaxy), tmaxz), tmax);

                uint isInner = (meta & (meta << 1)) & 0x10101010u;
                uint innerMask = (isInner >> 4) * 0xFFu;
                uint bitIndex = (meta ^ (octinv4 & innerMask)) & 0x1F1F1F1Fu;
                uint childBits = (meta >> 5) & 0x07070707u;

                [unroll]
                for (int j = 0; j < 4; ++j)
                {
                    if (cmin[j] <= cmax[j])
                    {
                        uint shiftBits = (childBits >> (j * 8)) & 255u;
                        uint bitShift = (bitIndex >> (j * 8)) & 31u;
                        hitmask |= shiftBits << bitShift;
                    }
                }
            }

            nodeGroup.x = asuint(n1.x);
            nodeGroup.y = (hitmask & 0xFF000000u) | (packed >> 24);
            triGroup.x = asuint(n1.y);
            triGroup.y = hitmask & 0x00FFFFFFu;
        }

        while (triGroup.y != 0u)
        {
            int triangleIndex = firstbithigh(triGroup.y);
            int triAddr = triGroup.x + triangleIndex * 3;
            triGroup.y -= 1u << triangleIndex;

            // Packed as original vertices so both triangles see the same edge.
            float4 v2 = bvhTriangles[triAddr + 0];
            float4 v1 = bvhTriangles[triAddr + 1];
            float4 v0 = bvhTriangles[triAddr + 2];
            if (!shadowRenderers && shadowRay && v2.w != 0) continue;

            // Project along the dominant ray axis. Reversing an edge must negate
            // its signed area exactly, even when the ray lies on the diagonal.
            float3 p0 = v0.xyz - O;
            float3 p1 = v1.xyz - O;
            float3 p2 = v2.xyz - O;
            precise float2 a = float2(p0[kx], p0[ky]) - shear * p0[kz];
            precise float2 b = float2(p1[kx], p1[ky]) - shear * p1[kz];
            precise float2 c = float2(p2[kx], p2[ky]) - shear * p2[kz];
            precise float w0 = c.x * b.y - c.y * b.x;
            precise float w1 = a.x * c.y - a.y * c.x;
            precise float w2 = b.x * a.y - b.y * a.x;
            if (min(w0, min(w1, w2)) < 0.0 && max(w0, max(w1, w2)) > 0.0) continue;

            float det = w0 + w1 + w2;
            if (det == 0.0) continue;
            float invDet = rcp(det);
            float d = (w0 * p0[kz] + w1 * p1[kz] + w2 * p2[kz]) * invDir[kz] * invDet;
            if (!(d > 0.0 && d >= ray.tMin && d < tmax)) continue;
            float2 bary = float2(w1, w2) * invDet;

            [branch]
            if (v1.w != 0)
            {
                uint primitiveID = asuint(v0.w);
                if (shadowRay)
                {
                    if ((w0 == 0.0 && !OwnsPaneEdge(b, c, det)) ||
                        (w1 == 0.0 && !OwnsPaneEdge(c, a, det)) ||
                        (w2 == 0.0 && !OwnsPaneEdge(a, b, det))) continue;
                    transmittance *= TriangleTransmittance(primitiveID, bary);
                    if (all(transmittance <= SHADOW_TRANSMITTANCE_EPSILON))
                    {
                        transmittance = 0.0;
                        return true;
                    }
                    continue;
                }
                if (frontCards && det < 0.0 && CameraCullsBack(primitiveID)) continue;
                if (!TriangleVisible(primitiveID, bary, stochasticAlpha, alphaSeed, composite)) continue;
            }

            if (shadowRay)
            {
                transmittance = 0.0;
                return true;
            }

            tmax = d;
            hitTriIndex = triAddr;
            hitA = det;
            uv = bary;
        }

        if (nodeGroup.y <= 0x00FFFFFFu)
        {
            if (stackPtr > 0)
                nodeGroup = stack[--stackPtr];
            else
                break;
        }
    }

    if (tmax < ray.tMax)
    {
        hit.bary = uv;
        hit.primitiveID = asuint(bvhTriangles[hitTriIndex + 2].w);
        hit.frontFace = hitA > 0.0;
        hit.t = tmax;
        return true;
    }

    return false;
}
#pragma warning(default: 41035)
