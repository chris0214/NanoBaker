// Copyright 2026 克里斯提亚娜
// BIRP Standard metallic surfaces. Both probes follow the current preview frame.
Shader "Hidden/Glim/Preview Reflections"
{
    SubShader
    {
        Tags { "Queue"="Transparent-499" "IgnoreProjector"="True" }
        Pass
        {
            ZTest Always ZWrite Off Cull Back
            Blend One OneMinusSrcAlpha
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.0
            #include "UnityCG.cginc"
            #include "UnityPBSLighting.cginc"
            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            UNITY_DECLARE_TEXCUBE(_Environment);
            UNITY_DECLARE_TEXCUBE(_EnvironmentB);
            sampler2D _BaseMap, _NormalMap, _MetalMap, _OcclusionMap;
            float _OcclusionStrength;
            float4 _Tint, _ScaleOffset, _Origin, _BoxMin, _BoxMax;
            float4 _OriginB, _BoxMinB, _BoxMaxB;
            float _GlossScale, _BumpStrength, _Cutout, _AlbedoGloss, _Metallic;
            float _Intensity, _IntensityB, _Blend;

            // Live cubemaps have ordinary image mips. Integrate the reflection
            // lobe here instead of treating these mips as prefiltered probes.
            float3 Glossy(UNITY_ARGS_TEXCUBE(env), float3 reflection, float alpha)
            {
                float3 r = normalize(reflection);
                if (alpha < 0.008) return UNITY_SAMPLE_TEXCUBE_LOD(env,r,0).rgb;
                float3 t = normalize(cross(abs(r.y) < 0.98 ? float3(0,1,0) : float3(1,0,0), r));
                float3 b = cross(r,t);
                float3 sum = 0;
                float weight = 0;
                const int count = 16;
                float a2 = alpha * alpha;
                [unroll]
                for (int k=0; k<count; k++)
                {
                    float u = (k+0.5)/count;
                    float d = 1+(a2-1)*u;
                    float nl = saturate(2*(1-u)/d - 1);
                    float s,c;
                    sincos(k*2.39996323,s,c);
                    float3 ray = r*nl + (c*t+s*b)*sqrt(saturate(1-nl*nl));
                    // Cube texels cover less solid angle near face corners.
                    // Divide this GGX sample's footprint by the local texel's
                    // solid angle 4 * major^3 / side^2 before choosing the mip.
                    float major = max(max(abs(ray.x),abs(ray.y)),abs(ray.z));
                    float lod = max(0,0.5*log2(UNITY_PI*64*64*a2/(count*d*d*major*major*major)));
                    sum += nl*UNITY_SAMPLE_TEXCUBE_LOD(env,ray,lod).rgb;
                    weight += nl;
                }
                return sum/max(weight,1e-4);
            }

            struct Varyings
            {
                float4 pos : SV_POSITION;
                float4 screen : TEXCOORD0;
                float2 uv : TEXCOORD1;
                float3 world : TEXCOORD2;
                half3 normal : TEXCOORD3;
                half3 tangent : TEXCOORD4;
                half3 bitangent : TEXCOORD5;
            };
            Varyings vert(appdata_full v)
            {
                Varyings o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.screen = ComputeScreenPos(o.pos);
                o.uv = v.texcoord.xy * _ScaleOffset.xy + _ScaleOffset.zw;
                o.world = mul(unity_ObjectToWorld,v.vertex).xyz;
                o.normal = UnityObjectToWorldNormal(v.normal);
                o.tangent = UnityObjectToWorldDir(v.tangent.xyz);
                o.bitangent = cross(o.normal,o.tangent) * (v.tangent.w * unity_WorldTransformParams.w);
                return o;
            }
            half4 frag(Varyings i) : SV_Target
            {
                // Glim writes near depth over the color target. Compare against the prepass instead.
                float sceneZ = SAMPLE_DEPTH_TEXTURE_PROJ(_CameraDepthTexture,UNITY_PROJ_COORD(i.screen));
                clip(0.000002 - abs(sceneZ - i.pos.z));
                half4 mask = tex2D(_MetalMap,i.uv);
                mask.r *= _Metallic;
                clip(mask.r - 0.07h);
                half4 albedo = tex2D(_BaseMap,i.uv);
                half4 base = albedo * _Tint;
                clip(lerp(base.a, _Tint.a, _AlbedoGloss) - _Cutout);
                half3 tn = UnpackScaleNormal(tex2D(_NormalMap,i.uv),_BumpStrength);
                half3 n = normalize(i.normal*tn.z + i.tangent*tn.x + i.bitangent*tn.y);
                half3 v = normalize(UnityWorldSpaceViewDir(i.world));
                half smooth = saturate(lerp(mask.a,albedo.a,_AlbedoGloss) * _GlossScale);
                half3 spec;
                half inverse;
                DiffuseAndSpecularFromMetallic(base.rgb,mask.r,spec,inverse);
                Unity_GlossyEnvironmentData g = UnityGlossyEnvironmentSetup(smooth,v,n,spec);
                half rough = SmoothnessToRoughness(smooth);
                float3 a = BoxProjectedCubemapDirection(g.reflUVW,i.world,_Origin,_BoxMin,_BoxMax);
                half3 light = Glossy(UNITY_PASS_TEXCUBE(_Environment),a,rough) * _Intensity;
                [branch] if (_Blend > 0.00001)
                {
                    float3 b = BoxProjectedCubemapDirection(g.reflUVW,i.world,_OriginB,_BoxMinB,_BoxMaxB);
                    half3 other = Glossy(UNITY_PASS_TEXCUBE(_EnvironmentB),b,rough) * _IntensityB;
                    light = lerp(light,other,_Blend);
                }
                half fresnel = saturate(smooth + 1 - inverse);
                half3 brdf = FresnelLerp(spec,fresnel,saturate(abs(dot(n,v)))) / (1 + rough*rough);
                // Unity's Standard META includes rough metal scatter in the bounce albedo.
                // Remove that fraction at the visible surface when supplying the real probe reflection.
                half weight = smoothstep(0.07h,0.75h,mask.r);
                half scatter = mask.r * rough * 0.5h;
                half replace = scatter / max(inverse + scatter,0.0001h);
                half occlusion = lerp(1,tex2D(_OcclusionMap,i.uv).g,_OcclusionStrength);
                return half4(light * brdf * weight * occlusion,weight * replace);
            }
            ENDCG
        }
    }
}
