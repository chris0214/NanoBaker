// Copyright 2026 克里斯提亚娜. Decode only the matched primary surface.
// No additive overlay. The same Standard BRDF evaluates probe and traced light.
Texture2D<float4> _MetalRays;
float4 _MetalGrid;
float3 MetalDecode(float4 rgbe){
    return rgbe.rgb*exp2(round(rgbe.a*255)-128);
}
float3 MetalIncident(float3 world,float smoothness,float metal,float3 probe,float ao) {
    [branch] if(_MetalGrid.z<.5 || metal<.07 || smoothness<.18 || _GlimPerPixelSize.z<=0)return probe;
    // Preserve the original BIRP probe selection, box projection and blend
    // at rough surfaces. Continuous transition for gloss maps on polished metal.
    float traced=_MetalGrid.w>.5?smoothstep(.82,.96,smoothness):1;
    [branch] if(traced<=0)return probe;
    float4 clip=mul(_GlimWorldToClip,float4(world,1));
    float2 uv=clip.xy/max(.000001,clip.w)*float2(.5,-.5)+.5;
    if(clip.w<=0 || any(uv<0) || any(uv>=1))return probe;
    int2 pixel=int2(uv*_MetalGrid.xy);
    int2 full=int2(uv*_GlimPerPixelSize.xy);
    float z=_GlimPacked.Load(int3(full,0)).a;
    float dist=distance(world,_GlimEye);
    if(z<=0 || abs(z-dist)>max(.008,.008*dist))return probe;
    float4 center=_MetalRays.Load(int3(pixel,0));
    if(center.a==0)return probe;
    float3 light=MetalDecode(center);
    // Rough lobes only. Reject occluders and high curvature. A polished
    // surface keeps every pixel, independently of the diffuse denoiser.
    float rough=1-smoothness;
    if(rough>.095 && all(_MetalGrid.xy==_GlimPerPixelSize.xy)){
        float3 n=_GlimGuideN.Load(int3(full,0)).xyz;
        float3 sum=light;
        float total=1;
        int radius=rough>.24?2:1;
        [loop] for(int j=-radius;j<=radius;j++) [loop] for(int i=-radius;i<=radius;i++){
            if(i==0 && j==0)continue;
            int2 p=pixel+int2(i,j);
            if(any(p<0)||any(p>=int2(_MetalGrid.xy)))continue;
            float4 hit=_MetalRays.Load(int3(p,0));
            float3 dn=_GlimGuideN.Load(int3(p,0)).xyz-n;
            float dz=(_GlimPacked.Load(int3(p,0)).a-z)/max(.005,z*.004);
            float w=hit.a>0?exp2(-.32*(i*i+j*j)-dz*dz-150*dot(dn,dn)):0;
            sum+=MetalDecode(hit)*w;total+=w;
        }
        light=lerp(light,sum/total,smoothstep(.095,.25,rough));
    }
    return lerp(probe,light*ao,traced*smoothstep(.07,.35,metal)*smoothstep(.18,.42,smoothness));
}
