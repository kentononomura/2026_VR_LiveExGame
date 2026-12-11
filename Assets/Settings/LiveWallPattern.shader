Shader "Live/Wall Pattern"
{
    Properties
    {
        [HDR] _BeamColor("Pattern Color", Color) = (0, 0, 0, 1)
        _WallSweep("Sweep Offset", Float) = 0
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent-20" "RenderType"="Transparent" }
        Pass
        {
            Tags { "LightMode"="SRPDefaultUnlit" }
            Blend One One, Zero One
            Cull Back
            ZWrite Off
            ZTest Equal

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _BeamColor;
                half _WallSweep;
            CBUFFER_END

            struct Attributes
            {
                float3 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionOS : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings Vert(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings output = (Varyings)0;
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.positionCS = GetVertexPositionInputs(input.positionOS).positionCS;
                output.positionOS = input.positionOS;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                // Mask out the center behind the screen and keep the wash on the back wall.
                float depth = -input.positionOS.z;
                float lateral = input.positionOS.x / max(depth, 1.0);
                float side = abs(lateral);
                clip(min(min(depth - 4.0, side - 0.24), 1.08 - side));
                half x = (abs(lateral - _WallSweep) - 0.62) / 0.36;
                half y = (input.positionOS.y - 3.8) / 2.15;
                half radial = dot(half2(x, y), half2(x, y));
                half edge = 1.0h - smoothstep(0.38h, 1.0h, radial);
                half stripes = 1.0h - smoothstep(0.06h, 0.20h, abs(frac(x * 1.7h + y * 0.38h) - 0.5h));
                half screenMargin = smoothstep(0.24h, 0.36h, side);
                return half4(_BeamColor.rgb * edge * screenMargin * (0.27h + 0.73h * stripes), 0);
            }
            ENDHLSL
        }
    }
}
