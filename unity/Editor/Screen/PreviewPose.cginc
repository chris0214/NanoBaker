// Copyright 2026 克里斯提亚娜
// Only set on a renderer while the tracer catches up to a newer edit.
float4x4 _GlimPose, _GlimPoseNormal;
void MatchPreviewPose(inout float4 position, inout half3 normal)
{
    position = mul(_GlimPose, position);
    normal = normalize(mul((float3x3)_GlimPoseNormal, normal));
}
