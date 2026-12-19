// Copyright 2026 克里斯提亚娜. Test volume on a unit cube in a perspective BIRP camera.
Shader "Glim Lab/Light Volume Mist"
{
    Properties
    {
        _Density ("雾密度", Range(0,1)) = 0.105
        _Albedo ("散射颜色", Color) = (0.92,0.96,1,1)
        _Steps ("沿视线采样", Range(4,48)) = 24
        _Forward ("散射方向偏好", Range(-0.75,0.75)) = 0.52
        _HeightFalloff ("随高度减薄", Range(0,3)) = 0.65
    }
    SubShader
    {
        Tags {"Queue"="Transparent-100" "RenderType"="Transparent" "GlimVolumeReceiver"="True" "DisableBatching"="True"}
        Pass
        {
            Name "GLIM_MIST"
            ZWrite Off ZTest Always Cull Front
            Blend One OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #include "UnityCG.cginc"
            #include "Packages/red.sim.lightvolumes/Shaders/LightVolumes.cginc"
            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            float _GlimInteractiveOptics;
            #include "Packages/io.github.z3y.glim/Runtime/OpticalAir.cginc"
            struct Varyings { float4 pos:SV_POSITION; float3 world:TEXCOORD0; float4 screen:TEXCOORD1; };
            Varyings vert(appdata_base v)
            {
                Varyings o;
                o.pos=UnityObjectToClipPos(v.vertex);
                o.screen=ComputeScreenPos(o.pos);
                o.world=mul(unity_ObjectToWorld,v.vertex).xyz;
                return o;
            }
            float4 frag(Varyings i):SV_Target
            {
                if (_Density<=0 || unity_OrthoParams.w>0.5 || _UdonLightVolumeEnabled==0) return 0;
                float3 dir=normalize(i.world-_WorldSpaceCameraPos);
                float3 p=mul(unity_WorldToObject,float4(_WorldSpaceCameraPos,1)).xyz;
                float3 d=mul((float3x3)unity_WorldToObject,dir);
                float raw=SAMPLE_DEPTH_TEXTURE_PROJ(_CameraDepthTexture,UNITY_PROJ_COORD(i.screen));
                float limit=LinearEyeDepth(raw)/max(1e-5,-mul((float3x3)UNITY_MATRIX_V,dir).z);
                return GlimFog(_WorldSpaceCameraPos,dir,limit,p,d,(int)round(_Steps));
            }
            ENDCG
        }
    }
}
