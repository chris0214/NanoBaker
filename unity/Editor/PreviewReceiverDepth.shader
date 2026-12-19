// Copyright 2026 克里斯提亚娜
Shader "Hidden/Glim/Preview Receiver Depth"
{
    SubShader
    {
        Pass
        {
            Cull Off ZWrite On ZTest LEqual
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            float4 vert(float4 p : POSITION) : SV_POSITION { return UnityObjectToClipPos(p); }
            float frag(float4 p : SV_POSITION) : SV_Target { return p.z; }
            ENDCG
        }
    }
}
