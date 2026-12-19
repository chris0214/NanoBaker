// Copyright 2026 克里斯提亚娜. Perspective BIRP, exterior views.
// OpticalMeshBuilder packs closed shells and films into the same local space.
Shader "Glim Lab/Glass in Mist"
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
        _MistCenter ("雾盒中心",Vector)=(0,0,0,0)
        _MistSize ("雾盒尺寸",Vector)=(1,1,1,0)
        _Density ("雾密度",Range(0,1))=.14
        _Albedo ("散射颜色",Color)=(.92,.96,1,1)
        _Steps ("沿视线采样",Range(4,48))=48
        _Forward ("散射方向偏好",Range(-.75,.75))=.52
        _HeightFalloff ("随高度减薄",Range(0,3))=.65
        _Range ("背景追踪距离", Range(1,32)) = 10
        [Toggle] _GlassAA ("静止时细采样（四条光线）",Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Transparent+2" "RenderType"="Transparent" "DisableBatching"="True" }
        Pass
        {
            ZWrite Off Cull Off Blend Off
            CGPROGRAM
            #pragma target 4.5
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            #define GLIM_AIR_SEGMENTS
            #define _GrabTexture _GlimBeforeMist
            #include "Packages/io.github.z3y.glim/Runtime/OpticalView.cginc"
            ENDCG
        }
        UsePass "Glim/Optical Mesh/META"
    }
}
