// Copyright 2026 克里斯提亚娜. BIRP, perspective, local unit-diameter sphere.
Shader "Glim Lab/Solid Sphere"
{
    Properties
    {
        _IOR ("折射率", Range(1,2.4)) = 1.52
        _Tint ("每米透过颜色", Color) = (0.88,0.97,1,1)
        _Range ("追踪距离", Range(1,24)) = 8
    }
    SubShader
    {
        Tags { "Queue"="Transparent+1" "RenderType"="Transparent" "DisableBatching"="True" }
        // Each draw reads the layers composited so far, including the volume.
        GrabPass {}
        Pass
        {
            ZWrite Off Cull Back
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #include "UnityCG.cginc"
            sampler2D _GrabTexture;
            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            float _IOR,_Range,_GlimInteractiveOptics;
            float4 _Tint;
            struct Pixel {float4 pos:SV_POSITION; float3 world:TEXCOORD0; float large:TEXCOORD1;};
            Pixel vert(appdata_base v)
            {
                Pixel o;
                o.pos=UnityObjectToClipPos(v.vertex);
                o.world=mul(unity_ObjectToWorld,v.vertex).xyz;
                // Small lenses cost little and lose thin details first. Estimate
                // the projected diameter once per vertex for a uniform branch.
                float radius=.5*length(mul((float3x3)unity_ObjectToWorld,float3(1,0,0)));
                float depth=-UnityObjectToViewPos(float3(0,0,0)).z;
                o.large=step(320.0*depth,radius*abs(UNITY_MATRIX_P._m11)*_ScreenParams.y);
                return o;
            }
            float3 environment(float3 p,float3 d)
            {
                if(unity_SpecCube0_ProbePosition.w>0){
                    float3 limits=lerp(unity_SpecCube0_BoxMin.xyz,unity_SpecCube0_BoxMax.xyz,step(0,d));
                    float3 t=(limits-p)*((step(0,d)*2-1)/max(abs(d),1e-6));
                    float dist=min(t.x,min(t.y,t.z));
                    if(dist>0)d=p+d*dist-unity_SpecCube0_ProbePosition.xyz;
                }
                return DecodeHDR(UNITY_SAMPLE_TEXCUBE_LOD(unity_SpecCube0,d,0),unity_SpecCube0_HDR);
            }
            float delta(float4 clip,out float2 uv)
            {
                float4 a=ComputeScreenPos(clip);
                uv=a.xy/max(1e-6,a.w);
                if(a.w<=0 || any(uv<=0) || any(uv>=1))return -1e5;
                return a.w-LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture,float4(uv,0,0)));
            }
            float3 traceScene(float3 p,float3 dir)
            {
                // Bracket the first crossing. Reject foreground disocclusions
                // and use the probe away from the viewport instead of edge smear.
                float2 uv;
                float3 fallback=environment(p,dir);
                float low=0;
                // Linear homogeneous coordinates allow one matrix pair per
                // ray, including all steps of the depth binary search.
                float4 origin=UnityWorldToClipPos(p);
                float4 slope=mul(UNITY_MATRIX_VP,float4(dir,0));
                if(delta(origin,uv)>0)return fallback;
                [loop] for(int i=1;i<=28;i++){
                    float high=_Range*(i*i/784.0);
                    float err=delta(origin+high*slope,uv);
                    if(err<=-1e4)return fallback;
                    if(err>=0){
                        [unroll] for(int j=0;j<8;j++){
                            float mid=(low+high)*.5;
                            if(delta(origin+mid*slope,uv)<0)low=mid;
                            else high=mid;
                        }
                        float4 hit=origin+high*slope;
                        float miss=abs(delta(hit,uv));
                        float4 grab=ComputeGrabScreenPos(hit);
                        float edge=min(min(uv.x,uv.y),min(1-uv.x,1-uv.y));
                        float weight=smoothstep(0,.075,edge)*(1-smoothstep(.06,.24,miss));
                        return lerp(fallback,tex2Dlod(_GrabTexture,float4(grab.xy/grab.w,0,0)).rgb,weight);
                    }
                    low=high;
                }
                return fallback;
            }
            float fresnel(float a,float b,float n){
                float s=(a-n*b)/max(a+n*b,1e-5);
                float p=(n*a-b)/max(n*a+b,1e-5);
                return saturate(.5*(s*s+p*p));
            }
            float3 through(float3 world)
            {
                float3 view=normalize(world-_WorldSpaceCameraPos);
                float3 origin=mul(unity_WorldToObject,float4(_WorldSpaceCameraPos,1)).xyz;
                float3 d=mul((float3x3)unity_WorldToObject,view);
                float a=dot(d,d),b=dot(origin,d);
                float3 front=origin+d*((-b-sqrt(max(0,b*b-a*(dot(origin,origin)-.25))))/a);
                float3 pos=mul(unity_ObjectToWorld,float4(front,1)).xyz;
                float3 n=UnityObjectToWorldNormal(front);
                float3 spec=environment(pos,reflect(view,n));
                float eta=max(_IOR,1);
                float3 inside=refract(view,n,1/eta);
                float3 local=mul((float3x3)unity_WorldToObject,inside);
                float len=max(0,-2*dot(front,local)/max(dot(local,local),1e-8));
                float3 rear=front+len*local;
                float3 normal=UnityObjectToWorldNormal(rear);
                float3 outgoing=refract(inside,-normal,eta);
                if(dot(outgoing,outgoing)<1e-7)return spec;
                float f0=fresnel(saturate(-dot(n,view)),saturate(-dot(n,inside)),eta);
                float f1=fresnel(saturate(dot(normal,outgoing)),saturate(dot(normal,inside)),eta);
                float3 filter=pow(clamp(_Tint.rgb,.001,1),len);
                float3 bg=traceScene(pos+len*inside,outgoing);
                // Approximate the secondary internal reflection with the probe.
                float3 secondary=environment(pos+len*inside,reflect(inside,normal));
                return lerp(filter*lerp(bg,secondary,f1),spec,f0);
            }
            float4 frag(Pixel i):SV_Target
            {
                // Four rotated subpixel rays only on the visible lens footprint.
                float3 dx=ddx(i.world),dy=ddy(i.world);
                float3 a=.375*dx+.125*dy,b=.125*dx-.375*dy;
                float3 sum=through(i.world+a)+through(i.world-a);
                [branch] if(i.large*_GlimInteractiveOptics>.5)return float4(sum*.5,1);
                return float4((sum+through(i.world+b)+through(i.world-b))*.25,1);
            }
            ENDCG
        }
    }
}
