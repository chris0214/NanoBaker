// Draws the path traced preview over the whole scene view, before post processing so it still applies.
// The queue and depth write are set by ScenePreview.cs per render pipeline.
Shader "Hidden/Glim/Scene Preview"
{
    Properties
    {
        [HideInInspector] _GlimDepthTest ("Depth test", Float) = 8
        _MainTex ("Preview", 2D) = "black" {}
        // 1: writes near plane depth so nothing drawn after the quad (skybox, transparents) covers it.
        // the camera depth texture is already rendered at that point, so effects using it keep the scene depth
        [Toggle] _ZWrite ("Write Near Depth", Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Overlay" "RenderType"="Overlay" "IgnoreProjector"="True" "PreviewType"="Plane" }

        Pass
        {
            ZTest [_GlimDepthTest]
            ZWrite [_ZWrite]
            Cull Off
            Blend Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_local _ GLIM_RECEIVER_EDGES
            #pragma target 3.5
            // URP global keyword, set while Screen Space Ambient Occlusion is active (not in After Opaque mode)
            #pragma multi_compile _ _SCREEN_SPACE_OCCLUSION

            #include "UnityCG.cginc"

            Texture2D _MainTex;
            SamplerState sampler_MainTex;
            float4 _MainTex_TexelSize;
            float _GlimMotionClean;
            float _ZWrite;
            float4 _GlimReceiverDepth_TexelSize;
            sampler2D _GlimReceiverDepth;
            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);

            #ifdef _SCREEN_SPACE_OCCLUSION
            // URP globals, same as URP's AmbientOcclusion.hlsl
            Texture2D _ScreenSpaceOcclusionTexture;
            SamplerState sampler_ScreenSpaceOcclusionTexture;
            float4 _AmbientOcclusionParam;
            float4 _ScaledScreenParams;
            #endif

            struct Attributes
            {
                // quad corners in [-1, 1], already in clip space
                float3 positionOS : POSITION;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float4 screen : TEXCOORD1;
            };

            Varyings vert(Attributes input)
            {
                Varyings o;
                float2 ndc = input.positionOS.xy;
                // _ProjectionParams.x is -1 when unity renders with a flipped projection
                // 0.5 depth is inside the clip range for both conventions and reversed z,
                // the near plane value is slightly pulled in so it doesn't get clipped
                float z = _ZWrite > 0.5 ? UNITY_NEAR_CLIP_VALUE * 0.9999 : 0.5;
                o.positionCS = float4(ndc.x, ndc.y * _ProjectionParams.x, z, 1.0);
                o.screen = ComputeScreenPos(o.positionCS);
                // the first row of the readback is the top of the image, unity textures start at the bottom
                o.uv = float2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5);
                return o;
            }

            float4 frag(Varyings input
                #if defined(GLIM_RECEIVER_EDGES)
                , out float depth : SV_Depth
                #endif
            ) : SV_Target
            {
                #if defined(GLIM_RECEIVER_EDGES)
                depth = input.positionCS.z;
                {
                    float2 uv = input.screen.xy / input.screen.w;
                    float receiver = tex2D(_GlimReceiverDepth, uv).r;
                    float scene = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
                    // Some avatar passes never participate in Unity's camera depth prepass.
                    // Keep those too when the receiver is in front of the nearest occluder.
                    #if defined(UNITY_REVERSED_Z)
                    if (receiver >= 0 && receiver + 0.000002 >= scene) discard;
                    #else
                    if (receiver >= 0 && receiver <= scene + 0.000002) discard;
                    #endif

                    // The material's outline can extend outside the mesh used for the mask.
                    // At its edge, test against the depth actually written by opaque forward
                    // passes. A background pixel still gets the preview, even in a thin gap.
                    if (receiver < 0)
                    {
                        float2 stepUV = abs(_GlimReceiverDepth_TexelSize.xy);
                        float edge = -1.0;
                        [unroll] for (int y = -1; y <= 1; y++)
                        [unroll] for (int x = -1; x <= 1; x++)
                        {
                            if (x == 0 && y == 0) continue;
                            float2 p = uv + float2(x, y) * stepUV;
                            float z = tex2Dlod(_GlimReceiverDepth, float4(p, 0, 0)).r;
                            #if defined(UNITY_REVERSED_Z)
                            edge = max(edge, z);
                            #else
                            if (z >= 0.0) edge = edge < 0.0 ? z : min(edge, z);
                            #endif
                        }
                        #if defined(UNITY_REVERSED_Z)
                        if (edge > scene + 0.000002) depth = lerp(scene, edge, 0.5);
                        #else
                        if (edge >= 0 && edge + 0.000002 < scene) depth = lerp(scene, edge, 0.5);
                        #endif
                    }
                }
                #endif
                float4 center = _MainTex.SampleLevel(sampler_MainTex, input.uv, 0);
                float3 color = center.rgb;
                [branch] if (_GlimMotionClean > 0 && center.a > 0)
                {
                    // The path tracer supplies its own first hit depth. Never
                    // borrow a sample from a previous object transform.
                    float3 sum = 0;
                    float total = 0;
                    float invWidth = rcp(max(.001, center.a * .009));
                    [unroll] for (int y=-2; y<=2; ++y)
                    [unroll] for (int x=-2; x<=2; ++x)
                    {
                        float2 offset = float2(x,y);
                        float4 tap = _MainTex.SampleLevel(sampler_MainTex, input.uv + offset*_MainTex_TexelSize.xy, 0);
                        float z = (tap.a-center.a)*invWidth;
                        float w = exp2(-.27*dot(offset,offset)-z*z);
                        sum += tap.rgb*w;
                        total += w;
                    }
                    color = lerp(color, sum/max(1e-5,total), _GlimMotionClean);
                }

                // a single NaN or inf would spread over the whole screen with bloom
                color = any(isnan(color)) ? 0.0 : min(color, 65000.0);

                #ifdef _SCREEN_SPACE_OCCLUSION
                // URP lit shaders apply SSAO themselves, the path traced image doesn't separate direct
                // and indirect light so it's applied to everything, like the After Opaque mode does
                float2 screenUV = input.positionCS.xy / _ScaledScreenParams.xy;
                float ao = _ScreenSpaceOcclusionTexture.SampleLevel(sampler_ScreenSpaceOcclusionTexture, screenUV, 0).x;
                color *= saturate(ao + (1.0 - _AmbientOcclusionParam.x));
                #endif

                #ifdef UNITY_COLORSPACE_GAMMA
                color = LinearToGammaSpace(color);
                #endif

                return float4(color, 1.0);
            }
            ENDHLSL
        }
    }
}
