Shader "WalkingFat/CloudBillboard"
{
    // 贴片云：billboard 云朵贴片，按 alpha 裁切出硬边云形，配合昼夜/雾色联动。
    // 每朵云的图集 UV、亮度、仰角由 CloudBillboardField 用 MaterialPropertyBlock 写入。

    Properties
    {
        [MainTexture] _MainTex ("云朵贴图", 2D) = "white" {}
        _Cutoff ("透明裁切", Range(0, 1)) = 0.35
        _EdgeSoftness ("边缘柔化", Range(0.001, 0.3)) = 0.06
        _AlphaPow ("不透明度曲线", Range(0.5, 3)) = 1
        _DayColor ("白天云色", Color) = (1, 0.98, 0.95, 1)
        _NightColor ("夜晚云色", Color) = (0.12, 0.14, 0.2, 1)
        _ShadowColor ("云底色调", Color) = (0.72, 0.73, 0.95, 1)
        _LitBoost ("受光面提亮", Range(0.5, 2)) = 1.15
        _HazeStart ("雾化起始仰角(度)", Range(0, 45)) = 3
        _HazeEnd ("雾化结束仰角(度)", Range(0, 45)) = 12
        _HazeStrength ("雾化强度", Range(0, 1)) = 0.7
    }

    SubShader
    {
        Tags {
            "RenderType" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Transparent"
        }

        Pass
        {
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            Cull Off
            ZWrite Off
            // 与主云层一致：不做硬件深度测试，靠绘制顺序与仰角雾化保证观感
            ZTest Always

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);

            CBUFFER_START(UnityPerMaterial)
                float4 _MainTex_ST;
                float _Cutoff;
                float _EdgeSoftness;
                float _AlphaPow;
                float4 _DayColor;
                float4 _NightColor;
                float4 _ShadowColor;
                float _LitBoost;
                float _HazeStart;
                float _HazeEnd;
                float _HazeStrength;
            CBUFFER_END

            // ---- 每朵云由脚本写入 ----
            float4 _CloudUvRect;      // xy = 图集起点, zw = 图集尺寸
            float4 _CloudTint;        // rgb = 亮度偏移
            float _CloudElevation;    // 该朵云的仰角（度）

            // ---- 每帧由脚本写入的全局参数 ----
            float4 _BillboardSunDir;
            float4 _BillboardSunColor;
            float4 _BillboardHazeColor;
            float _BillboardLerp;
            float _BillboardExposure;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float2 localUv : TEXCOORD1;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = TransformObjectToHClip(v.vertex.xyz);
                o.localUv = v.uv;
                o.uv = _CloudUvRect.xy + v.uv * _CloudUvRect.zw;
                return o;
            }

            half4 frag(v2f i) : SV_Target
            {
                float4 tex = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, i.uv);

                // 卡通硬边：alpha 阈值裁切 + 窄过渡抗锯齿
                float alpha = smoothstep(_Cutoff, _Cutoff + _EdgeSoftness, tex.a);
                alpha = pow(saturate(alpha), _AlphaPow);
                if (alpha <= 0.001)
                    discard;

                half3 baseCol = lerp(_NightColor.rgb, _DayColor.rgb, saturate(_BillboardLerp));
                baseCol *= _BillboardExposure * _CloudTint.rgb;

                // 云底偏冷压暗、云顶受光提亮
                float vertical = saturate(i.localUv.y);
                half3 shadowCol = baseCol * _ShadowColor.rgb;
                half3 litCol = baseCol * _BillboardSunColor.rgb * _LitBoost;
                half3 col = lerp(shadowCol, litCol, smoothstep(0.15, 0.85, vertical));

                // 近地平线的云溶进远景雾，避免出现硬边贴片
                float haze = 1.0 - smoothstep(_HazeStart, _HazeEnd, _CloudElevation);
                col = lerp(col, _BillboardHazeColor.rgb, haze * _HazeStrength);
                alpha *= 1.0 - haze * _HazeStrength;

                return half4(col, alpha);
            }
            ENDHLSL
        }
    }
}
