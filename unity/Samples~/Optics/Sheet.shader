// Copyright 2026 克里斯提亚娜. Premultiplied linear color in BIRP.
Shader "Glim Lab/Laminated Film"
{
    Properties
    {
        _Color ("薄膜颜色与透明度", Color) = (.2,.74,.84,.42)
        _Opacity ("覆盖率", Range(0,1)) = 1
    }
    SubShader
    {
        Tags { "Queue"="Transparent+5" "RenderType"="Transparent" "GlimVolumeReceiver"="True" }
        Pass
        {
            ZWrite Off Cull Off
            Blend One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #include "UnityCG.cginc"
            #include "Packages/red.sim.lightvolumes/Shaders/LightVolumes.cginc"
            float4 _Color;
            float _Opacity;
            struct Pixel { float4 pos:SV_POSITION; float2 uv:TEXCOORD0; float3 world:TEXCOORD1; };
            Pixel vert(appdata_base v)
            {
                Pixel o;
                o.pos=UnityObjectToClipPos(v.vertex);
                o.uv=v.texcoord.xy;
                o.world=mul(unity_ObjectToWorld,v.vertex).xyz;
                return o;
            }
            float4 frag(Pixel i):SV_Target
            {
                float2 q=abs(i.uv-.5)-.44;
                float sd=length(max(q,0))+min(max(q.x,q.y),0)-.05;
                float aa=max(fwidth(sd),.0001);
                float shape=saturate(.5-sd/aa);
                float rim=saturate(1.55+sd/aa);
                float3 l0,r,g,b;
                LightVolumeSH(i.world,l0,r,g,b);
                float3 tint=_Color.rgb*max(l0,0);
                float alpha=shape*_Opacity*lerp(_Color.a,.78,rim);
                return float4(alpha*lerp(tint,max(l0,0),rim*.7),alpha);
            }
            ENDCG
        }
    }
}
