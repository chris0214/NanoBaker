// Copyright 2026 克里斯提亚娜
Shader "Hidden/Glim/ScreenIrradiance"
{
    Properties { _MainTex("Incident light",2D)="black"{} _Previous("Running mean",2D)="black"{} }
    SubShader {
        Pass {
            Cull Front ZTest LEqual ZWrite On
            CGPROGRAM
            #pragma target 5.0
            #pragma vertex VS
            #pragma fragment PS
            #pragma multi_compile_local __ COURT_CLIP
            #include "UnityCG.cginc"
            float4x4 _RRNow, _RRPrev, _RRView;
            float4 _RRSize;
            #include "CourtLeaf.cginc"
            sampler2D _Coverage;
            float4 _UVScaleOffset;
            float _Threshold;
            struct V { float4 clip:SV_POSITION; float3 p:TEXCOORD0; float3 n:TEXCOORD1; float2 uv:TEXCOORD2; };
            #include "PreviewPose.cginc"
            V VS(appdata_base a) {
                if (_GlimPose[3][3] != 0) MatchPreviewPose(a.vertex, a.normal);
                V v;
                v.p=mul(unity_ObjectToWorld,a.vertex).xyz;
                v.clip=mul(_RRNow,float4(v.p,1));
                v.n=UnityObjectToWorldNormal(a.normal);
                v.uv=a.texcoord.xy*_UVScaleOffset.xy+_UVScaleOffset.zw;
                return v;
            }
            struct G {
                float4 diffuse:SV_Target0; float4 spec:SV_Target1; float4 normal:SV_Target2;
                float2 motion:SV_Target3; float depth:SV_Target4; float2 specMotion:SV_Target5;
            };
            G PS(V i) {
                #ifdef COURT_CLIP
                clip((_CourtLeaf>.5 ? CourtLeafAlpha(_Coverage,i.uv,_Threshold) : tex2D(_Coverage,i.uv).a)-_Threshold);
                #endif
                G g;
                // Irradiance on a neutral diffuse receiver. No material detail
                // or glossy motion is present until the material forward pass.
                g.diffuse=float4(1,1,1,1);
                g.spec=float4(0,0,0,1);
                g.normal=float4(normalize(i.n),1);
                float4 p=float4(i.p,1), a=mul(_RRNow,p), b=mul(_RRPrev,p);
                g.motion=b.w>.001?(b.xy/b.w-a.xy/a.w)*_RRSize.xy:0;
                g.depth=-mul(_RRView,p).z;
                g.specMotion=g.motion;
                return g;
            }
            ENDCG
        }
        Pass {
            Cull Off ZTest Always ZWrite Off
            CGPROGRAM
            #pragma target 5.0
            #pragma vertex vert_img
            #pragma fragment mean
            #include "UnityCG.cginc"
            Texture2D<float4> _MainTex, _Previous;
            float _Weight;
            float4 mean(v2f_img i):SV_Target {
                int3 p=int3(i.pos.xy,0);
                float3 x=_MainTex.Load(p).rgb;
                if(_Weight>=1)return float4(x,0);
                float4 prev=_Previous.Load(p);
                float3 delta=x-prev.rgb;
                // Welford variance (sum of RGB channels, divided by n).
                return float4(prev.rgb+delta*_Weight,
                    (1-_Weight)*(prev.a+_Weight*dot(delta,delta)));
            }
            ENDCG
        }
        Pass {
            Cull Off ZTest Always ZWrite Off
            CGPROGRAM
            #pragma target 5.0
            #pragma vertex vert_img
            #pragma fragment cameraOnly
            #include "UnityCG.cginc"
            Texture2D<float4> _MainTex;
            float4 cameraOnly(v2f_img i):SV_Target {
                return float4(_MainTex.Load(int3(i.pos.xy,0)).rgb,1);
            }
            ENDCG
        }
    }
}
