// Copyright 2026 克里斯提亚娜. Shared camera-side optical transport.
Texture2D<float4> _Faces;
sampler2D _GrabTexture;
UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
float4 _Tint, _FilmA, _FilmB;
float _IOR, _Range, _FilmAmount, _Frost, _GlassAA, _GlimInteractiveOptics;
#if defined(GLIM_AIR_SEGMENTS)
    #include "Packages/red.sim.lightvolumes/Shaders/LightVolumes.cginc"
    #include "OpticalAir.cginc"
    float4 _MistCenter, _MistSize;
    float4 cameraFog(float3 p,float3 d,float t,int budget)
    {
        float3 inv=rcp(max(_MistSize.xyz,.0001));
        return GlimFog(p,d,t,(p-_MistCenter.xyz)*inv,d*inv,budget);
    }
    void crossAir(float3 p,float3 d,float t,inout float3 light,inout float3 energy)
    {
        // Use the world distance of THIS segment. Keep short gaps cheap.
        int count=(int)ceil(min(_Steps,_Steps*t/max(.1,length(_MistSize.xyz)*.55)));
        float4 fog=cameraFog(p,d,t,count);
        light+=energy*fog.rgb;
        energy*=1-fog.a;
    }
#endif
struct Pixel { float4 pos:SV_POSITION; float3 world:TEXCOORD0; nointerpolation uint face:TEXCOORD1; };
Pixel vert(appdata_base v)
{
    Pixel o;
    o.pos=UnityObjectToClipPos(v.vertex);
    o.world=mul(unity_ObjectToWorld,v.vertex).xyz;
    o.face=(uint)round(v.texcoord.x);
    return o;
}

#define GLIM_TO_LOCAL unity_WorldToObject
#include "OpticalPath.cginc"
float3 environment(float3 p,float3 d,float mip)
{
    if(unity_SpecCube0_ProbePosition.w>0){
        float3 limits=lerp(unity_SpecCube0_BoxMin.xyz,unity_SpecCube0_BoxMax.xyz,step(0,d));
        float3 t=(limits-p)*((step(0,d)*2-1)/max(abs(d),1e-6));
        float dist=min(t.x,min(t.y,t.z));
        if(dist>0)d=p+d*dist-unity_SpecCube0_ProbePosition.xyz;
    }
    return DecodeHDR(UNITY_SAMPLE_TEXCUBE_LOD(unity_SpecCube0,d,mip),unity_SpecCube0_HDR);
}
float depthDelta(float4 clip,out float2 uv)
{
    float4 screen=ComputeScreenPos(clip);
    uv=screen.xy/max(1e-6,screen.w);
    if(screen.w<=0 || any(uv<=0) || any(uv>=1))return -1e5;
    return screen.w-LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture,float4(uv,0,0)));
}
float3 filterBackground(float4 hit,float2 depthUV,float width,float exitZ)
{
    float4 grab=ComputeGrabScreenPos(hit);
    float2 uv=grab.xy/grab.w;
    float3 c=tex2Dlod(_GrabTexture,float4(uv,0,0)).rgb;
    // Symmetric, low-discrepancy square with both one-dimensional
    // projections stratified. Dense near the centre, no frame noise.
    float2 scale=.5*abs(float2(UNITY_MATRIX_P._m00,UNITY_MATRIX_P._m11))*width/hit.w;
    if(scale.y*_ScreenParams.y<.45)return c;
    // Keep the centre for the empty-footprint fallback only. A full
    // centre tap would imprint the sharp background on heavy frost.
    float total=.0001;
    c*=total;
    bool wide=scale.y*_ScreenParams.y>30;
    int taps=wide?144:89;
    int stride=wide?55:34;
    int offset=wide?27:61;
    float ySign=_ProjectionParams.x;
    #if UNITY_UV_STARTS_AT_TOP
    ySign=-ySign;
    #endif
    [loop] for(int j=0;j<taps;++j){
        float2 u=(float2(j,(stride*j+offset)%taps)+.5)*(2.0/taps)-1;
        float2 delta=scale*u;
        float2 coord=uv+delta;
        if(any(coord<=0)||any(coord>=1))continue;
        float2 duv=depthUV+delta*float2(1,ySign);
        float z=LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture,float4(duv,0,0)));
        // Only reject objects IN FRONT of the exit, not nearer
        // objects behind it. Their silhouettes must soften too.
        if(z<=exitZ+.0001)continue;
        float2 k=1-u*u;
        float w=k.x*k.y;
        w*=w;
        c+=tex2Dlod(_GrabTexture,float4(coord,0,0)).rgb*w;
        total+=w;
    }
    return c/total;
}
float3 backdrop(float3 p,float3 d,float spread,float radius,out float travel)
{
    travel=_Range;
    float3 fallback=environment(p,d,5*sqrt(spread));
    float4 origin=UnityWorldToClipPos(p);
    float4 slope=mul(UNITY_MATRIX_VP,float4(d,0));
    float2 uv;
    if(depthDelta(origin,uv)>0)return fallback;
    float low=0;
    [loop] for(int i=1;i<=32;i++){
        float high=_Range*(i*i/1024.0);
        float err=depthDelta(origin+high*slope,uv);
        if(err<=-1e4)return fallback;
        if(err>=0){
            [unroll] for(int j=0;j<8;j++){
                float mid=(low+high)*.5;
                if(depthDelta(origin+mid*slope,uv)<0)low=mid;
                else high=mid;
            }
            float4 hit=origin+high*slope;
            float miss=abs(depthDelta(hit,uv));
            // If the depth discontinuity was a foreground edge, the
            // ray is already behind that surface. Reproject it to
            // the last visible background plane. If still hidden,
            // sample just outside the silhouette for short gaps.
            if(miss>.04){
                float4 last=origin+low*slope;
                float2 farUV;
                float oldDelta=depthDelta(last,farUV);
                if(oldDelta>-_Range && oldDelta<=0 && slope.w>.05){
                    float farT=low-oldDelta/slope.w;
                    float4 projected=origin+farT*slope;
                    float2 targetUV;
                    float err2=depthDelta(projected,targetUV);
                    float2 gap=(targetUV-farUV)*_ScreenParams.xy;
                    float dist=length(gap);
                    if(farT<=_Range && abs(err2)<.045){
                        hit=projected; uv=targetUV; high=farT; miss=abs(err2);
                    }else if(farT<=_Range && err2>0 && dist>1e-4){
                        // Use the centre of the far depth texel when
                        // stepping back would land on another edge.
                        // Otherwise bilinear sampling can pull the
                        // foreground across the one-pixel boundary.
                        float4 smoothPos=last;
                        float2 inset=gap/dist*1.15/_ScreenParams.xy;
                        smoothPos.xy-=2*inset*float2(1,_ProjectionParams.x)*last.w;
                        float2 nearUV;
                        float hidden=depthDelta(smoothPos,nearUV);
                        if(hidden<=0 && hidden>-_Range && abs(hidden-oldDelta)<.17){
                            uv=nearUV;
                            last=smoothPos;
                        }else{
                            uv=(floor(farUV*_ScreenParams.xy)+.5)/_ScreenParams.xy;
                            last.xy+=2*(uv-farUV)*float2(1,_ProjectionParams.x)*last.w;
                        }
                        high=farT;
                        hit=last*(projected.w/last.w);
                        miss*=smoothstep(.035,.07,dist/_ScreenParams.y);
                    }
                }
            }
            float edge=min(min(uv.x,uv.y),min(1-uv.x,1-uv.y));
            float w=smoothstep(0,.06,edge)*(1-smoothstep(.04,.19,miss));
            travel=high;
            return lerp(fallback,filterBackground(hit,uv,radius+spread*high,origin.w),w);
        }
        low=high;
    }
    return fallback;
}
float3 outsideReflection(float3 p,float3 d,float mip)
{
    float3 radiance=environment(p,d,mip);
    #if defined(GLIM_AIR_SEGMENTS)
        // A probe has no hit depth. Use the exit of the fog box.
        float4 fog=cameraFog(p,d,_Range,5);
        radiance=fog.rgb+(1-fog.a)*radiance;
    #endif
    return radiance;
}

// A Fresnel reflection from the inner surface is still inside the solid.
// Trace it to its next exit before consulting the external environment.
// Continue the reflected remainder and preserve absorption on every leg.
float3 innerReflection(float3 p,float3 d,uint ignore,float3 weight)
{
    float3 sum=0;
    float eta=max(1,_IOR);
    int limit=_GlimInteractiveOptics>.5?3:10;
    [loop] for(int j=0;j<limit;j++){
        if(max(max(weight.r,weight.g),weight.b)<.0005)break;
        Hit h=closest(p,d,1e5,ignore);
        if(!h.addr)break;
        p+=h.t*d;
        ignore=h.addr;
        weight*=pow(clamp(_Tint.rgb,.0001,1),h.t);
        float kind=fetch(ignore).w;
        if(kind>.5){
            float4 film=kind<1.5?_FilmA:_FilmB;
            float alpha=saturate(film.a*_FilmAmount);
            sum+=weight*film.rgb*alpha;
            weight*=1-alpha;
            continue;
        }
        float3 gn;
        float3 n=surfaceNormal(h,d,gn);
        float3 t=refract(d,n,eta);
        if(dot(t,gn)>0){n=gn;t=refract(d,n,eta);}
        if(dot(t,t)>1e-7){
            float f=fresnel(saturate(-dot(n,d)),saturate(-dot(n,t)),rcp(eta));
            sum+=weight*(1-f)*outsideReflection(p,t,5*_Frost);
            weight*=f;
        }
        d=reflect(d,n);
        if(dot(d,gn)<=0)d=reflect(d,gn);
    }
    return sum;
}
float4 traceGlass(float3 d,Hit h,float3 world,out float3 firstGlint)
{
    float3 p=_WorldSpaceCameraPos;
    firstGlint=0;
    float3 energy=1,light=0;
    bool inside=false, bent=false;
    float spread=0,radius=0;
    // Thin rims can trap a ray in total internal reflection.
    // Resolve more interfaces at rest, without inventing an
    // environment hit for a ray that never left the glass.
    int limit=_GlassAA>.5 && _GlimInteractiveOptics<.5?24:12;
    [loop] for(int bounce=0;bounce<limit;++bounce){
        #if defined(GLIM_AIR_SEGMENTS)
            if(!inside)crossAir(p,d,h.t,light,energy);
        #endif
        p+=d*h.t;
        radius+=spread*h.t;
        if(inside)energy*=pow(clamp(_Tint.rgb,.0001,1),h.t);
        float kind=fetch(h.addr).w;
        if(kind>.5){
            float4 film=kind<1.5?_FilmA:_FilmB;
            float alpha=saturate(film.a*_FilmAmount);
            light+=energy*film.rgb*alpha;
            energy*=1-alpha;
        }else{
            float3 gn;
            float3 n=surfaceNormal(h,d,gn);
            float eta=inside?max(1,_IOR):rcp(max(1,_IOR));
            float3 outRay=refract(d,n,eta);
            if(dot(outRay,gn)>0){n=gn;outRay=refract(d,n,eta);}
            if(dot(outRay,outRay)<1e-7){
                // Total internal reflection stays inside the shell.
                d=reflect(d,n);
                if(dot(d,gn)<=0)d=reflect(d,gn);
            }else{
                float f=fresnel(saturate(-dot(n,d)),saturate(-dot(n,outRay)),1/eta);
                if(f>1e-6){
                    float3 r=reflect(d,n);
                    if(dot(r,gn)<=0)r=reflect(d,gn);
                    if(inside)light+=innerReflection(p,r,h.addr,energy*f);
                    else{
                        float3 glint=energy*f*outsideReflection(p,r,5*_Frost);
                        if(bounce==0)firstGlint=glint;
                        else light+=glint;
                    }
                }
                energy*=1-f;
                inside=!inside;
                d=normalize(outRay);
            }
            bent=bent || _IOR>1.000001;
            spread=min(.4,spread+.16*_Frost*_Frost*abs(eta-1));
        }
        if(max(max(energy.x,energy.y),energy.z)<.0001)return float4(light,1);
        Hit next=closest(p,d,1e8,h.addr);
        if(next.addr==0)break;
        float2 at;
        if(!inside && depthDelta(UnityWorldToClipPos(p+next.t*d),at)>.002)break;
        h=next;
    }
    float3 bg;
    float travel=0;
    if(!bent){
        float2 at;
        travel=clamp(-depthDelta(UnityWorldToClipPos(p),at)/max(.0001,-mul((float3x3)UNITY_MATRIX_V,d).z),0,_Range);
        float4 grab=ComputeGrabScreenPos(UnityWorldToClipPos(world));
        bg=tex2Dlod(_GrabTexture,float4(grab.xy/grab.w,0,0)).rgb;
    }else if(inside)bg=0;
    else bg=backdrop(p,d,spread,radius,travel);
    #if defined(GLIM_AIR_SEGMENTS)
        if(!inside && travel>0)crossAir(p,d,travel,light,energy);
    #endif
    return float4(light+energy*bg,1);
}
float4 frag(Pixel i):SV_Target
{
    float3 p=_WorldSpaceCameraPos;
    float3 d=normalize(i.world-p);
    float3 dx=ddx(d),dy=ddy(d);
    Hit h=closest(p,d,length(i.world-p)+.002,0);
    // Only the closest rasterized face composites the glass.
    if(h.addr==0 || h.addr!=i.face)discard;
    // One trace site keeps the volume code out of a second shader copy.
    int taps=_GlassAA>.5 && _GlimInteractiveOptics<.5 && _Frost<=.05?4:1;
    float3 color=0,highest=0;
    float peak=0,second=0;
    bool covered=true;
    [loop] for(int j=0;j<taps;j++){
        float3 ray=d;
        Hit sub=h;
        if(taps>1){
            float2 off=float2(j-1.5, (j==0?-.5:j==1?1.5:j==2?-1.5:.5))*.25;
            ray=normalize(d+dx*off.x+dy*off.y);
            sub=closest(p,ray,1e8,0);
        }
        if(sub.addr!=0){
            float3 glint;
            float3 c=traceGlass(ray,sub,p+sub.t*ray,glint).rgb;
            color+=glint+c;
            float l=dot(c,float3(.2126,.7152,.0722));
            second=max(second,min(peak,l));
            if(l>peak){peak=l;highest=c;}
        }else{
            covered=false;
            float4 pos=UnityWorldToClipPos(p+h.t*ray);
            float4 grab=ComputeGrabScreenPos(pos);
            float3 bg=tex2Dlod(_GrabTexture,float4(grab.xy/grab.w,0,0)).rgb;
            #if defined(GLIM_AIR_SEGMENTS)
                float2 uv;
                float z=pos.w-depthDelta(pos,uv);
                float dist=z/max(.0001,-mul((float3x3)UNITY_MATRIX_V,ray).z);
                float4 fog=cameraFog(p,ray,min(dist,_Range),(int)round(_Steps));
                bg=fog.rgb+(1-fog.a)*bg;
            #endif
            color+=bg;
        }
    }
    // A single subpixel can catch an HDR emitter after several interfaces.
    // Soft-limit only that outlier. Never touch the direct front reflection,
    // a coherent highlight or a silhouette partially covering the pixel.
    float knee=second*1.6+.08;
    if(taps>1 && covered && peak>knee){
        float excess=peak-knee;
        float trimmed=excess*excess/(excess+knee);
        color-=highest*(trimmed/peak);
    }
    return float4(color/taps,1);
}
