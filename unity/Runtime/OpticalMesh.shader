// Copyright 2026 克里斯提亚娜. Perspective BIRP, exterior views.
// OpticalMeshBuilder packs closed shells and films into the same local space.
Shader "Glim/Optical Mesh"
{
    Properties
    {
        [NoScaleOffset] _Faces ("几何数据（由工具生成）", 2D) = "black" {}
        _IOR ("折射率", Range(1,2.4)) = 1.52
        _Tint ("每米透过颜色", Color) = (.77,.95,1,1)
        _Thickness ("烘焙参考厚度（米）", Float) = .1
        _Frost ("磨砂", Range(0,1)) = 0
        _FilmA ("薄片 A 颜色和透明度", Color) = (.12,.72,.95,.48)
        _FilmB ("薄片 B 颜色和透明度", Color) = (1,.49,.14,.51)
        _FilmAmount ("薄片总强度", Range(0,1)) = 1
        _Range ("背景追踪距离", Range(1,32)) = 10
        [Toggle] _GlassAA ("静止时细采样（四条光线）",Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Transparent+2" "RenderType"="Transparent" "DisableBatching"="True" }
        GrabPass {}
        Pass
        {
            ZWrite Off Cull Off Blend Off
            CGPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            #include "OpticalView.cginc"
            ENDCG
        }
        // Glim uses the META albedo as the transmission filter on shadow
        // and indirect rays. Two solid boundaries share one optical thickness.
        Pass
        {
            Name "META"
            Tags { "LightMode"="Meta" }
            Cull Off
            CGPROGRAM
            #pragma vertex vertMeta
            #pragma fragment fragMeta
            #include "UnityCG.cginc"
            #include "UnityMetaPass.cginc"
            float4 _Tint, _FilmA, _FilmB;
            float _IOR, _Thickness, _FilmAmount;
            struct MetaVaryings { float4 pos:SV_POSITION; float kind:TEXCOORD0; };
            MetaVaryings vertMeta(appdata_full v)
            {
                MetaVaryings o;
                o.pos=UnityMetaVertexPosition(v.vertex,v.texcoord1.xy,v.texcoord2.xy,unity_LightmapST,unity_DynamicLightmapST);
                o.kind=v.texcoord.y;
                return o;
            }
            half4 fragMeta(MetaVaryings i):SV_Target
            {
                UnityMetaInput m;
                UNITY_INITIALIZE_OUTPUT(UnityMetaInput,m);
                float r=(max(_IOR,1)-1)/(max(_IOR,1)+1);
                float3 glass=(1-r*r)*pow(clamp(_Tint.rgb,.0001,1),max(_Thickness,0)*.5);
                float4 film=i.kind<1.5?_FilmA:_FilmB;
                m.Albedo=i.kind<.5?glass:lerp(1,saturate(film.rgb),saturate(film.a*_FilmAmount));
                return UnityMetaFragment(m);
            }
            ENDCG
        }
    }
}
