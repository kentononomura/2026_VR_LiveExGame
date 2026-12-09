Shader "Live/Floor Pattern"
{
    Properties
    {
        [HDR] _BeamColor("Pattern Color", Color) = (0.3, 0.4, 0.7, 1)
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent-10" "RenderType"="Transparent" }
        Pass
        {
            Tags { "LightMode"="SRPDefaultUnlit" }
            Blend One One, Zero One
            Cull Back
            ZWrite Off
            ZTest LEqual

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _BeamColor;
            CBUFFER_END

            struct Attributes
            {
                float3 positionOS : POSITION;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                half2 uv : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings Vert(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings output = (Varyings)0;
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.positionCS = TransformObjectToHClip(input.positionOS);
                output.uv = input.uv;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                half radiusSquared = dot(input.uv, input.uv);
                half edge = 1 - smoothstep(0.68h, 1.0h, radiusSquared);
                half ring = 1 - smoothstep(0.045h, 0.16h, abs(radiusSquared - 0.56h));
                half petal = smoothstep(0.08h, 0.38h, abs(input.uv.x * input.uv.y));
                half center = 1 - smoothstep(0.015h, 0.18h, radiusSquared);
                half pattern = edge * (0.13h + 0.35h * ring + 0.30h * petal + 0.20h * center);
                return half4(_BeamColor.rgb * pattern, 0);
            }
            ENDHLSL
        }
    }
}
