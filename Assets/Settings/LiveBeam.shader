Shader "Live/Beam"
{
    Properties
    {
        [HDR] _BeamColor("Beam Color", Color) = (0.3, 0.4, 0.7, 1)
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent" "RenderType"="Transparent" }
        Pass
        {
            Name "LiveBeam"
            Tags { "LightMode"="SRPDefaultUnlit" }
            Blend One One, Zero One
            ZWrite Off
            Cull Back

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
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                half3 normalWS : TEXCOORD1;
                half length01 : TEXCOORD2;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings Vert(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                Varyings output = (Varyings)0;
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.positionWS = TransformObjectToWorld(input.positionOS.xyz);
                output.positionCS = TransformWorldToHClip(output.positionWS);
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                output.length01 = input.uv.y;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float3 toEye = GetWorldSpaceViewDir(input.positionWS);
                half facing = saturate(dot(SafeNormalize(toEye), normalize(input.normalWS)));
                half distanceFade = smoothstep(0.35, 0.9, length(toEye));
                half axialFade = smoothstep(0, 0.04, input.length01)
                    * (1 - smoothstep(0.12, 1, input.length01));
                return half4(_BeamColor.rgb * (facing * facing * distanceFade * axialFade), 0);
            }
            ENDHLSL
        }
    }
}
