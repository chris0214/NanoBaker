// Copyright 2026 克里斯提亚娜. Premultiplied scatter and opacity along an air
// segment. Include after LightVolumes.cginc, in the optional VRC sample only.
float _Density, _Steps, _Forward, _HeightFalloff;
float4 _Albedo;

float4 GlimFog(float3 world,float3 dir,float limit,float3 p,float3 d,int samples)
{
    if(_Density<=0 || unity_OrthoParams.w>.5 || _UdonLightVolumeEnabled==0 || limit<=0)return 0;
    // d is in object coordinates per world metre. Preserve its length.
    float3 inv=(step(0,d)*2-1)/max(abs(d),1e-7);
    float3 a=(-0.5-p)*inv,b=(0.5-p)*inv;
    float3 nearT=min(a,b),farT=max(a,b);
    float start=max(0,max(nearT.x,max(nearT.y,nearT.z)));
    float end=min(farT.x,min(farT.y,farT.z));
    end=min(end,limit);
    if (end<=start) return 0;
    int count=clamp(samples,2,48);
    if(_GlimInteractiveOptics>0.5) count=min(count,12);
    float stride=(end-start)/count;
    // Exponential density changes by a constant factor per step.
    float y0=p.y+d.y*(start+0.5*stride);
    // Integral of the exponential density over one world-space step.
    float delta=_HeightFalloff*d.y*stride;
    float halfStep=.5*delta;
    float correction=abs(halfStep)<.005?1+halfStep*halfStep/6:
        (exp(halfStep)-exp(-halfStep))/(2*halfStep);
    float opticalDepth=stride*_Density*exp(-_HeightFalloff*y0)*correction;
    float ratio=exp(-delta);
    float anisotropy=clamp(_Forward,-.75,.75);
    const float3 Y=float3(.2126,.7152,.0722);
    float3 scatter=0;
    float transmittance=1;
    [loop] for(int j=0;j<count;j++)
    {
        float3 x=world+dir*(start+(j+0.5)*stride);
        float3 l0,r,g,b1;
        LightVolumeSH(x,l0,r,g,b1);
        // A diffuse first-order probe has |L1| / L0 = 2 for a
        // single distant light. Keep the residual isotropic and
        // evaluate normalized Henyey-Greenstein on its main lobe.
        float3 moment=r*Y.r+g*Y.g+b1*Y.b;
        float strength=length(moment);
        float3 axis=moment/max(1e-6,strength);
        float cosine=clamp(dot(axis,dir),-1,1);
        float h=1+anisotropy*anisotropy-2*anisotropy*cosine;
        float phase=(1-anisotropy*anisotropy)*rsqrt(h)/h;
        float3 base=max(0,l0);
        float3 directed=clamp(.5*float3(dot(r,axis),dot(g,axis),dot(b1,axis)),0,base);
        float3 light=base+directed*(phase-1);
        float attenuation=exp(-opticalDepth);
        opticalDepth*=ratio;
        scatter+=transmittance*(1-attenuation)*light;
        transmittance*=attenuation;
        if(transmittance<0.001) break;
    }
    return float4(scatter*saturate(_Albedo.rgb),1-transmittance);
}
