// Copyright 2026 克里斯提亚娜
// Live lightmaps only. The regular camera, probes and final bake do not read this buffer.
[[vk::binding(4, 0)]]
RWTexture2D<float4> Display;

struct FilterPush
{
    uint4 *hits;
    float4 *moments;
    uint *pairs;
    uint side;
    uint samples;
};
[[vk::push_constant]]
FilterPush Push;

struct Signal
{
    float3 direct;
    float3 indirect;
    float2 mean;
    float2 variance;
};

Signal ReadSignal(uint i)
{
    float4 total = Push.moments[2*i];
    float4 key = Push.moments[2*i+1];
    Signal s;
    s.direct = key.rgb;
    s.indirect = total.rgb - s.direct;
    const float3 y = float3(0.2126, 0.7152, 0.0722);
    s.mean = float2(dot(s.direct, y), dot(s.indirect, y));
    // Estimated variance of each sample mean.
    s.variance = max(0.0, float2(key.a, total.a) - s.mean*s.mean) / max(1.0, float(Push.samples)-1.0);
    return s;
}

[shader("compute")]
[numthreads(8,8,1)]
void main(uint3 threadID : SV_DispatchThreadID)
{
    uint2 p = threadID.xy;
    if (any(p >= Push.side)) return;
    uint i = p.y * Push.side + p.x;
    uint mask = Push.hits[i].w;
    if (mask == 0u)
    {
        Display[p] = float4(0,0,0,1);
        return;
    }
    // Reuse the filtered owner's exact value for bicubic padding. Borders
    // contribute no samples of their own and never vote in the neighborhood.
    if ((mask & 0x80000000u) != 0)
    {
        i = mask & 0x7fffffffu;
        mask = Push.hits[i].w;
    }
    float3 raw = Push.moments[2*i].rgb;
    float blend = 1.0 - smoothstep(8.0, 96.0, float(Push.samples));
    if (Push.samples == 0u || blend <= 0.0)
    {
        Display[p] = float4(raw,1);
        return;
    }
    Signal center = ReadSignal(i);
    float3 direct = center.direct;
    float3 indirect = center.indirect;
    float2 sum = 1.0;
    uint partner = Push.pairs[i];
    uint anchor = i;
    mask &= ~(1u << 12);
    [loop]
    while (mask != 0u || partner != 0xffffffffu)
    {
        if (mask == 0u)
        {
            anchor = partner;
            partner = 0xffffffffu;
            mask = Push.hits[anchor].w;
        }
        uint bit = firstbitlow(mask);
        mask &= mask-1;
        int2 d = int2(int(bit % 5) - 2, int(bit / 5) - 2);
        uint j = uint(int(anchor) + d.y*int(Push.side) + d.x);
        Signal neighbor = ReadSignal(j);
        float2 diff = center.mean - neighbor.mean;
        float2 variance = center.variance + neighbor.variance;
        float2 scale = max(center.mean,neighbor.mean);
        // Low variance protects settled shadows. Indirect illumination is
        // allowed a wider footprint than direct visibility.
        float2 range = variance * float2(2.0, 6.0) + scale*scale*float2(0.0004,0.018) + 1e-8;
        // A single sample has no variance estimate. Keep direct visibility
        // edges sharp and use a conservative prior on bounced illumination.
        if (Push.samples == 1u) range.y += 0.45 * scale.y * scale.y;
        float distance2 = dot(float2(d),float2(d)) + (anchor == i ? 0.0 : 1.0);
        float2 weights = exp2(-distance2*float2(0.90,0.30) - diff*diff / range);
        direct += neighbor.direct * weights.x;
        indirect += neighbor.indirect * weights.y;
        sum += weights;
    }
    float3 filtered = direct/sum.x + indirect/sum.y;
    Display[p] = float4(lerp(raw, filtered, blend), 1);
}
