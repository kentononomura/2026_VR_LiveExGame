Shader "Live/Beam"
{
    Properties
    {
        [HDR] _BeamColor("Beam Color", Color) = (0.3, 0.4, 0.7, 1)
        [HDR] _SourceColor("Source Color", Color) = (0, 0, 0, 1)
        [HideInInspector] _BeamHaze("Haze Phase and Strength", Vector) = (0, 0, 0, 0)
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
                half4 _SourceColor;
                float4 _BeamHaze;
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
                half2 beamData : TEXCOORD2;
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
                output.beamData = input.uv;
                return output;
            }

            half HazeTransmission(float3 positionWS)
            {
                if (_BeamHaze.w <= 0.0) return 1.0h;
                // All beams sample the same drifting field, including at their intersections.
                float3 phase = float3(
                    dot(positionWS, float3(0.31, 0.52, -0.19)),
                    dot(positionWS, float3(-0.63, 0.35, 0.48)),
                    dot(positionWS, float3(0.46, 0.94, 0.67))) - _BeamHaze.xyz;
                half3 wave = abs(frac(phase) * 2.0 - 1.0);
                wave = wave * wave * (3.0h - 2.0h * wave);
                half density = dot(wave, half3(0.5h, 0.3h, 0.2h));
                return 1.0h - _BeamHaze.w * smoothstep(0.18h, 0.82h, density);
            }

            half4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float3 toEye = GetWorldSpaceViewDir(input.positionWS);
                half facing = saturate(dot(SafeNormalize(toEye), normalize(input.normalWS)));
                half distanceFade = smoothstep(0.35, 0.9, length(toEye));
                if (input.beamData.x > 0.5h)
                {
                    half core = smoothstep(0.08h, 0.86h, facing);
                    return half4(_SourceColor.rgb * (core * distanceFade), 0);
                }
                half axialFade = smoothstep(0, 0.04, input.beamData.y)
                    * (1 - smoothstep(0.12, 1, input.beamData.y));
                half transmission = HazeTransmission(input.positionWS);
                return half4(_BeamColor.rgb * (facing * facing * distanceFade * axialFade * transmission), 0);
            }
            ENDHLSL
        }
    }
}
