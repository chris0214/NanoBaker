// Copyright 2026 克里斯提亚娜. Test volume on a unit cube in a perspective BIRP camera.
Shader "Glim Lab/Segmented Mist"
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
        // Preserve the unattenuated background for the refracting mesh.
        GrabPass { "_GlimBeforeMist" }
        UsePass "Glim Lab/Light Volume Mist/GLIM_MIST"
    }
}
