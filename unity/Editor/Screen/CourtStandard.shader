// Copyright 2026 克里斯提亚娜. Local BIRP test material, metallic workflow.
Shader "Hidden/Glim/PreviewStandard"
{
    Properties {
        _Color("颜色",Color)=(1,1,1,1)
        _MainTex("底色",2D)="white"{}
        _Cutoff("镂空阈值",Range(0,1))=0.5
        [ToggleUI] _CourtLeaf("保留远处叶片",Float)=0
        _Glossiness("光滑度",Range(0,1))=0.5
        _GlossMapScale("光滑贴图倍率",Range(0,1))=1
        _Metallic("金属度",Range(0,1))=0
        _MetallicGlossMap("金属与光滑度",2D)="white"{}
        _BumpMap("法线",2D)="bump"{}
        _BumpScale("法线强度",Float)=1
        _OcclusionMap("遮蔽",2D)="white"{}
        _OcclusionStrength("遮蔽强度",Range(0,1))=1
        _EmissionColor("自发光",Color)=(0,0,0,0)
        _EmissionMap("自发光贴图",2D)="white"{}
        [HideInInspector] _Mode("Mode",Float)=0
        [HideInInspector] _SrcBlend("Source",Float)=1
        [HideInInspector] _DstBlend("Destination",Float)=0
        [HideInInspector] _ZWrite("Depth",Float)=1
        [HideInInspector] _UVSec("UV",Float)=0
        [HideInInspector] _DetailAlbedoMap("Detail",2D)="grey"{}
    }
    SubShader {
        Tags { "RenderType"="Opaque" "PerformanceChecks"="False" "GlimCameraCull"="Back" }
        LOD 300
        Pass {
            Name "FORWARD"
            Tags { "LightMode"="ForwardBase" }
            CGPROGRAM
            #pragma target 5.0
            #pragma vertex PreviewVertex
            #pragma fragment Court
            #pragma multi_compile_fwdbase
            #pragma multi_compile_fog
            #pragma shader_feature_local _NORMALMAP
            #pragma shader_feature_local _ALPHATEST_ON
            #pragma shader_feature_local _METALLICGLOSSMAP
            #pragma shader_feature_local _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A
            #pragma shader_feature_local _EMISSION
            #define UNITY_SETUP_BRDF_INPUT MetallicSetup
            #if defined(_ALPHATEST_ON)
                #include "UnityStandardInput.cginc"
                #include "CourtLeaf.cginc"
                half CourtAlpha(float2 uv){
                    if(_CourtLeaf<.5 || _Color.a<=0) return Alpha(uv);
                    return CourtLeafAlpha(_MainTex,uv,_Cutoff/_Color.a)*_Color.a;
                }
                #define Alpha CourtAlpha
            #endif
            #include "UnityStandardCore.cginc"
            #if defined(_ALPHATEST_ON)
                #undef Alpha
            #endif
            #include "PreviewPose.cginc"
            VertexOutputForwardBase PreviewVertex(VertexInput v)
            {
                if (_GlimPose[3][3] != 0)
                {
                    MatchPreviewPose(v.vertex, v.normal);
                    #ifdef _TANGENT_TO_WORLD
                        v.tangent.xyz = normalize(mul((float3x3)_GlimPose, v.tangent.xyz));
                    #endif
                }
                return vertForwardBase(v);
            }
            Texture2D<float4> _GlimPerPixel;
            Texture2D<float4> _GlimPacked;
            float4 _GlimPerPixelSize;
            float4x4 _GlimWorldToClip;
            float3 _GlimEye;

            // Inverse of SurroundDirection. A small, range-aware filter never
            // samples across the packed face boundaries or into the main view.
            float3 CourtSurround(float3 d, float dist) {
                float3 a=abs(d);
                int side;
                float2 p;
                if(a.x>=max(a.y,a.z)) {side=d.x>0?0:1; p=d.zy;}
                else if(a.y>=a.z) {side=d.y>0?2:3; p=d.xz;}
                else {side=d.z>0?4:5; p=d.xy;}
                int size=(int)_GlimPerPixelSize.z;
                float2 at=(p/max(max(a.x,a.y),max(a.z,1e-6))*float2(.5,-.5)+.5)*size-.5;
                int2 offset=int2(side*size,(int)_GlimPerPixelSize.y);
                float3 light=0;
                float total=0;
                [unroll] for(int y=-1;y<=1;y++) [unroll] for(int x=-1;x<=1;x++){
                    int2 q=clamp(int2(at+.5)+int2(x,y),0,size-1);
                    float4 sampleLight=_GlimPacked.Load(int3(offset+q,0));
                    float delta=(sampleLight.a-dist)/max(.015,dist*.025);
                    float2 r=q-at;
                    float w=sampleLight.a>0 ? exp2(-dot(r,r)*.65)/(1+delta*delta):0;
                    light+=sampleLight.rgb*w;
                    total+=w;
                }
                return light/max(total,1e-8);
            }

            Texture2D<float4> _GlimMean;
            Texture2D<float4> _GlimGuideN;
            float _GlimDetailSamples;
            float3 CourtSample(int2 pixel) {
                float3 light=_GlimPerPixel.Load(int3(pixel,0)).rgb;
                // Trust the independent mean only after the variance of that
                // mean is low. Keep DLSS on noisy diffuse walls and shadows.
                if(_GlimDetailSamples>8){
                    float4 m=_GlimMean.Load(int3(pixel,0));
                    float variance=m.a/(_GlimDetailSamples-1);
                    float tol=max(.000001,dot(m.rgb,m.rgb)*.000144);
                    float mix=saturate((_GlimDetailSamples-8)/32)*tol/(tol+variance);
                    light=lerp(light,m.rgb,mix);
                }
                return light;
            }
            // Match an already visible raster fragment to a sample from its own
            // surface. An alpha hole on either side must not inherit the other side's light.
            float3 CourtResolve(float2 uv,int2 pixel,float dist) {
                float2 at=uv*_GlimPerPixelSize.xy-.5;
                float2 delta=at-pixel;
                float tol=max(.006,dist*.004);
                float hit=_GlimPacked.Load(int3(pixel,0)).a;
                bool same=hit>0 && abs(hit-dist)<tol;
                [branch] if(same && dot(delta,delta)<.0001) return CourtSample(pixel);

                // At reduced tracing resolution the pixel centres differ. Reject
                // foreign depths before interpolation, never after it.
                int2 origin=int2(floor(at));
                float3 sum=0;
                float weight=0;
                [unroll] for(int y=0;y<2;y++) [unroll] for(int x=0;x<2;x++){
                    int2 tap=origin+int2(x,y);
                    int2 q=clamp(tap,0,int2(_GlimPerPixelSize.xy)-1);
                    float z=_GlimPacked.Load(int3(q,0)).a;
                    float2 f=1-abs(tap-at);
                    float w=z>0 && abs(z-dist)<tol ? f.x*f.y : 0;
                    sum+=CourtSample(q)*w;
                    weight+=w;
                }
                [branch] if(weight>.02) return sum/weight;

                // Sparse silhouettes can miss all four taps. Search only on a miss.
                float best=10;
                int2 chosen=pixel;
                [loop] for(int j=-2;j<=2;j++) [loop] for(int i=-2;i<=2;i++){
                    int2 q=clamp(pixel+int2(i,j),0,int2(_GlimPerPixelSize.xy)-1);
                    float z=_GlimPacked.Load(int3(q,0)).a;
                    float dz=abs(z-dist)/tol;
                    float2 offset=q-at;
                    float cost=dot(offset,offset)+dz*dz;
                    if(z>0 && cost<best){best=cost;chosen=q;}
                }
                return CourtSample(chosen);
            }
            // Use the live means only on smooth, well-supported surfaces. Keep
            // DLSS on boundaries. Albedo, normal maps and reflections come later.
            float3 CourtStable(float3 light,int2 pixel,float dist) {
                if(_GlimDetailSamples<=8)return light;
                float3 n=_GlimGuideN.Load(int3(pixel,0)).xyz;
                float z=_GlimPacked.Load(int3(pixel,0)).a;
                if(abs(z-dist)>max(.006,dist*.004) || dot(n,n)<.99)return light;
                float3 center=_GlimPerPixel.Load(int3(pixel,0)).rgb;
                float energy=max(dot(center,center),.0001);
                float3 sum=0;
                float wt=0;
                [loop] for(int y=-2;y<=2;y++) [loop] for(int x=-2;x<=2;x++){
                    int2 q=pixel+int2(x,y);
                    if(any(q<0) || any(q>=int2(_GlimPerPixelSize.xy)))continue;
                    float3 normal=_GlimGuideN.Load(int3(q,0)).xyz;
                    float depth=_GlimPacked.Load(int3(q,0)).a;
                    if(dot(normal,n)<.995 || abs(depth-z)>.04*z)continue;
                    float3 rr=_GlimPerPixel.Load(int3(q,0)).rgb;
                    float3 diff=rr-center;
                    float w=saturate(1-dot(diff,diff)/(energy*.01));
                    float4 m=_GlimMean.Load(int3(q,0));
                    w*=rcp(1+m.a/(energy*_GlimDetailSamples*.01));
                    sum+=w*m.rgb;
                    wt+=w;
                }
                float trust=saturate((wt-8)/12)*saturate((_GlimDetailSamples-8)/24);
                return lerp(light,sum/max(wt,1),trust);
            }
            float3 CourtLight(float3 world) {
                float4 clipPos=mul(_GlimWorldToClip,float4(world,1));
                float2 uv=clipPos.xy/(abs(clipPos.w)>1e-6?clipPos.w:1e-6)*float2(.5,-.5)+.5;
                int2 pixel=clamp(uv*_GlimPerPixelSize.xy,0,_GlimPerPixelSize.xy-1);
                if(_GlimPerPixelSize.w>0){
                    float3 d=(world-_GlimEye)*float3(1,1,-1);
                    float dist=length(d);
                    bool valid=clipPos.w>0 && all(uv>=0) && all(uv<1);
                    [branch] if(valid){
                        // For subpixel motion, interpolate only nearby hits with
                        // compatible depth. Do not soften stationary detail.
                        float2 at=uv*_GlimPerPixelSize.xy-.5;
                        int2 origin=int2(floor(at));
                        float3 light=0;
                        float total=0;
                        [unroll] for(int y=0;y<2;y++) [unroll] for(int x=0;x<2;x++){
                            int2 q=clamp(origin+int2(x,y),0,int2(_GlimPerPixelSize.xy)-1);
                            float hit=_GlimPacked.Load(int3(q,0)).a;
                            float2 f=1-abs(origin+int2(x,y)-at);
                            float w=(hit>0 && abs(hit-dist)<max(.02,dist*.02)) ? f.x*f.y:0;
                            light+=CourtSample(q)*w;
                            total+=w;
                        }
                        if(total>.001)return light/total;
                    }
                    return CourtSurround(d,dist);
                }
                if(_GlimPerPixelSize.z>0 && UNITY_MATRIX_P[3][3]==0){
                    float d=distance(world,_GlimEye);
                    return CourtStable(CourtResolve(uv,pixel,d),pixel,d);
                }
                return CourtSample(pixel);
            }
            #include "MetalResolve.cginc"
            half4 Court(VertexOutputForwardBase i):SV_Target {
                if(_GlimPerPixelSize.x<=0) return fragForwardBaseInternal(i);
                FRAGMENT_SETUP(s)
                UNITY_SETUP_INSTANCE_ID(i);
                half ao=Occlusion(i.tex.xy);
                UnityGI gi=FragmentGI(s,ao,i.ambientOrLightmapUV,1,MainLight());
                // SceneView can render to a flipped intermediate. Use the
                // tracer's projection rather than the current target's SV_Position.
                gi.indirect.diffuse=CourtLight(s.posWorld)*ao;
                float metal=saturate(1-s.oneMinusReflectivity/unity_ColorSpaceDielectricSpec.a);
                gi.indirect.specular=MetalIncident(s.posWorld,s.smoothness,metal,gi.indirect.specular,ao);
                gi.light.color=0;
                half4 result=UNITY_BRDF_PBS(s.diffColor,s.specColor,s.oneMinusReflectivity,s.smoothness,
                    s.normalWorld,-s.eyeVec,gi.light,gi.indirect);
                result.rgb+=Emission(i.tex.xy);
                UNITY_EXTRACT_FOG_FROM_EYE_VEC(i);
                UNITY_APPLY_FOG(_unity_fogCoord,result.rgb);
                return OutputForward(result,s.alpha);
            }
            ENDCG
        }
        UsePass "Standard/FORWARD_DELTA"
        UsePass "Standard/ShadowCaster"
        UsePass "Standard/META"
    }
    Fallback "Standard"
}
