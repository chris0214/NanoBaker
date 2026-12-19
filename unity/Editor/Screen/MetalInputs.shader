// Copyright 2026 克里斯提亚娜
Shader "Hidden/Glim/MetalInputs" {
    SubShader {
        Pass {
            Cull Off ZWrite Off ZTest Always
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 4.0
            #include "UnityCG.cginc"
            #include "UnityStandardUtils.cginc"
            sampler2D _MetalTex,_Normals,_TintMap;
            float4 _Pack,_TintLinear,_Channels;
            float4 frag(v2f_img i):SV_Target {
                if (_Pack.w == 2) {
                    float4 orm = tex2D(_MetalTex,i.uv);
                    int3 channels = (int3)clamp(_Channels.xyz,0,3);
                    float rough = orm[channels.y];
                    if (_Channels.w > 0) rough = 1 - rough;
                    return saturate(float4(orm[channels.z] * _Pack.x,
                        orm[channels.x], 0, 1 - rough * _Pack.y));
                }
                if(_Pack.w==1){
                    float3 c=tex2D(_TintMap,i.uv).rgb*_TintLinear.rgb;
                    return float4(sqrt(saturate(c)),1);
                }
                float4 m=tex2D(_MetalTex,i.uv);
                if (_Pack.w == 3) m.a = tex2D(_TintMap,i.uv).a;
                float2 xy=UnpackScaleNormal(tex2D(_Normals,i.uv),_Pack.z).xy;
                return saturate(float4(m.r*_Pack.x, m.a*_Pack.y,(xy*127+128)/255));
            }
            ENDCG
        }
    }
}
