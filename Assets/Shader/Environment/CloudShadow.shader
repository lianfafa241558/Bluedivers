Shader "Hidden/WalkingFat/CloudShadow"
{
    // 云影：Pass 0 输出半分辨率遮罩，Pass 1 把遮罩乘到相机颜色上。
    // 参数全部由 DrawVolumetricCloud 用 Shader.SetGlobal* 写入，材质面板无需手调。

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        // ---- Pass 0：半分辨率云影遮罩 ----
        Pass
        {
            Name "CloudShadowMask"
            ZTest Always
            ZWrite Off
            Cull Off
            Blend Off

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragMask
            #pragma target 3.0

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
            #include "CloudNoise.hlsl"

            // 影子是低频图案，固定 3 级倍频足够，也不做逐像素 LOD 分支
            #define CLOUD_SHADOW_OCTAVES 3.0

            // ---- DrawVolumetricCloud 写入的全局参数 ----
            float4 _CloudShadowSunDir;
            float _CloudShadowAltitude;
            float4 _CloudShadowWind;
            float _CloudShadowScale;
            float _CloudShadowCoverage;
            float _CloudShadowDetail;
            float _CloudShadowCluster;
            float _CloudShadowWarp;
            float _CloudShadowNoiseRot;
            float _CloudShadowStretch;
            float _CloudShadowFadeStart;
            float _CloudShadowFadeEnd;
            float _CloudShadowSteps;

            struct Attributes
            {
                uint vertexID : SV_VertexID;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                output.positionCS = GetFullScreenTriangleVertexPosition(input.vertexID);
                output.uv = GetFullScreenTriangleTexCoord(input.vertexID);
                return output;
            }

            // 边缘阶梯化：把 0~1 压成 steps 档，档间留窄过渡，卡通影子的边缘更硬
            float ToonStep(float value, float steps)
            {
                if (steps <= 1.01)
                    return saturate(value);

                float t = saturate(value) * steps;
                float baseIdx = floor(t);
                return saturate((baseIdx + smoothstep(0.35, 0.65, t - baseIdx)) / steps);
            }

            float4 FragMask(Varyings input) : SV_Target
            {
                float2 uv = input.uv;
                float rawDepth = SampleSceneDepth(uv);

                #if UNITY_REVERSED_Z
                    bool isSkyPixel = rawDepth <= 1e-6;
                #else
                    bool isSkyPixel = rawDepth >= 1.0 - 1e-6;
                #endif
                if (isSkyPixel)
                    return float4(0.0, 0.0, 0.0, 1.0);

                float3 worldPos = ComputeWorldSpacePosition(uv, rawDepth, UNITY_MATRIX_I_VP);

                // 沿太阳方向把地面点反投到云层高度，得到该点上方云的平面位置
                float sunY = max(_CloudShadowSunDir.y, 0.08);
                float travel = (_CloudShadowAltitude - worldPos.y) / sunY;
                float2 cloudXZ = worldPos.xz + _CloudShadowSunDir.xz * travel;

                float2 p = (cloudXZ + _CloudShadowWind.xy) * max(_CloudShadowScale, 1e-5);
                p.x /= max(_CloudShadowStretch, 0.01);

                float shape;
                float field;
                float threshold;
                SampleCloudField(p, _CloudShadowNoiseRot, _CloudShadowWarp, _CloudShadowCluster,
                    _CloudShadowDetail, CLOUD_SHADOW_OCTAVES, _CloudShadowCoverage, shape, field, threshold);

                float cloud = smoothstep(threshold, threshold + 0.08, field);
                cloud = ToonStep(cloud, _CloudShadowSteps);

                // 远处影子随雾淡出，避免地平线出现硬边影带
                float dist = distance(worldPos, _WorldSpaceCameraPos);
                float fade = 1.0 - smoothstep(_CloudShadowFadeStart, _CloudShadowFadeEnd, dist);

                // 太阳越低投影越长，影子越淡
                float sunFade = saturate(_CloudShadowSunDir.y * 3.0);

                return float4(cloud * fade * sunFade, 0.0, 0.0, 1.0);
            }
            ENDHLSL
        }

        // ---- Pass 1：全屏乘算合成 ----
        // 直接画到相机颜色上，靠 Blend DstColor Zero 做乘法混合：
        // 不需要临时 RT、不需要 blit 回写，因此不会和 MSAA / 多相机尺寸产生残影
        Pass
        {
            Name "CloudShadowComposite"
            ZTest Always
            ZWrite Off
            Cull Off
            Blend DstColor Zero, Zero One

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragComposite
            #pragma target 3.0

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_CloudShadowMask);
            SAMPLER(sampler_CloudShadowMask);

            float4 _CloudShadowColor;
            float _CloudShadowStrength;

            struct Attributes
            {
                uint vertexID : SV_VertexID;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                output.positionCS = GetFullScreenTriangleVertexPosition(input.vertexID);
                output.uv = GetFullScreenTriangleTexCoord(input.vertexID);
                return output;
            }

            float4 FragComposite(Varyings input) : SV_Target
            {
                float mask = SAMPLE_TEXTURE2D(_CloudShadowMask, sampler_CloudShadowMask, input.uv).r;

                // 用乘算色压暗：0 = 不变，1 = 完全变成云影色
                float shadow = saturate(mask * _CloudShadowStrength);
                float3 tint = lerp(float3(1.0, 1.0, 1.0), _CloudShadowColor.rgb, shadow);

                return float4(tint, 1.0);
            }
            ENDHLSL
        }
    }
}
