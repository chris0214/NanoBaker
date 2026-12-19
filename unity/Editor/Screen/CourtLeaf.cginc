// Copyright 2026 克里斯提亚娜. Shared by the Standard view, guide, and mask test.
#ifndef COURT_LEAF_INCLUDED
#define COURT_LEAF_INCLUDED
float _CourtLeaf;
float CourtLeafAlpha(sampler2D mask, float2 uv, float cutoff)
{
    // Retain overlap between the four footprints to avoid sparkling between mips.
    float2 dx=ddx(uv), dy=ddy(uv);
    float2 u=(dx+dy)*.25, v=(dx-dy)*.25;
    float4 taps=float4(
        tex2Dgrad(mask,uv+u,dx*.7,dy*.7).a,
        tex2Dgrad(mask,uv-u,dx*.7,dy*.7).a,
        tex2Dgrad(mask,uv+v,dx*.7,dy*.7).a,
        tex2Dgrad(mask,uv-v,dx*.7,dy*.7).a);
    // Return a value relative to the original cutoff. No stochastic dither.
    return cutoff+dot(saturate((taps-cutoff)*3+.5),.25)-.5;
}
#endif
