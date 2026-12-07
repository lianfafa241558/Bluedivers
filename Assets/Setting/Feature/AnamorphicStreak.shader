Shader "Feature/AnamorphicStreak"
{
    Properties
    {
        _Threshold ("Threshold", Range(0, 8)) = 1
        _Knee ("Knee", Range(0.01, 2)) = 0.5
        _StretchUV ("Stretch UV", Range(0.02, 0.4)) = 0.12
        _Falloff ("Falloff", Range(0.5, 0.999)) = 0.93
        _Samples ("Samples", Range(4, 24)) = 12
        _Intensity ("Intensity", Range(0, 4)) = 1
        [HDR] _Tint ("Tint", Color) = (0.55, 0.78, 1, 1)
    }

    HLSLINCLUDE
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
    #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

    float _Threshold;
    float _Knee;
    float _StretchUV;
    float _Falloff;
    float _Samples;
    float _Intensity;
    float _KeepThreshold;    // 拖尾保留门槛：低于此亮度直接截断，用于让亮度决定拖尾长度
    float _VerticalPinch;    // 纵向收窄：削掉拖尾两侧，让它变成细长条
    half4 _Tint;

    // 预滤波采样偏移（UV 单位），由 C# 按降采样倍数与源尺寸计算
    float2 _PrefilterOffset;

    // 低分辨率 RT 的单像素 UV 尺寸，纵向收窄用
    float2 _LowTexel;

    // 横向模糊结果，由 C# 每帧 SetGlobalTexture
    TEXTURE2D(_StreakTex);

    // 软阈值：阈值处平滑起亮，避免光源边缘出现硬台阶
    half3 BrightPass(half3 color)
    {
        half lum = max(color.r, max(color.g, color.b));
        half weight = saturate((lum - _Threshold) / max(_Knee, 1e-4));
        return color * weight * weight;
    }

    half3 SampleSource(float2 uv)
    {
        return SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv).rgb;
    }

    // Pass 0：亮度阈值提取 + 降采样预滤波，输出到低分辨率 RT
    half4 FragBright(Varyings input) : SV_Target
    {
        UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
        float2 uv = input.texcoord;

        // 2x2 双线性覆盖 Downscale x Downscale 的源像素块，避免低频下采样漏掉细小亮点
        half3 color = 0;
        color += SampleSource(uv + float2(-_PrefilterOffset.x, -_PrefilterOffset.y));
        color += SampleSource(uv + float2(_PrefilterOffset.x, -_PrefilterOffset.y));
        color += SampleSource(uv + float2(-_PrefilterOffset.x, _PrefilterOffset.y));
        color += SampleSource(uv + float2(_PrefilterOffset.x, _PrefilterOffset.y));
        color *= 0.25;

        return half4(BrightPass(color), 1);
    }

    // Pass 1：只沿横向采样，带指数衰减，形成拖尾而不是模糊
    half4 FragStreak(Varyings input) : SV_Target
    {
        UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
        float2 uv = input.texcoord;

        half3 sum = 0;
        half weightSum = 0;
        int count = (int)_Samples;

        [loop]
        for (int i = 1; i <= count; i++)
        {
            float t = (float)i / count;
            float offsetX = t * t * _StretchUV;   // 平方分布：近处密、远处稀
            half weight = pow(abs(_Falloff), i);  // Falloff 恒正，abs 只为消编译器的负底警告

            sum += (SampleSource(uv + float2(offsetX, 0)) + SampleSource(uv - float2(offsetX, 0))) * weight;
            weightSum += weight * 2;
        }

        half3 streak = sum / max(weightSum, 1e-4);

        // 纵向收窄：只削掉"上下两行也都亮"的部分 —— 拖尾从胖椭圆变成细长条，远端变细更明显
        if (_VerticalPinch > 0.001)
        {
            half3 up = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + float2(0, _LowTexel.y)).rgb;
            half3 down = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv - float2(0, _LowTexel.y)).rgb;
            half3 sides = min(up, down);
            streak = max(streak - sides * _VerticalPinch, 0);
        }

        // 拖尾截断：亮度低于门槛的尾巴被压掉，越亮的光源拖得越长
        // 用宽过渡的 smoothstep 而非 saturate(x/thr)^2：后者在门槛附近局部增益 > 1，会把采样抖动放大成整屏亮度抽动
        half lum = max(streak.r, max(streak.g, streak.b));
        half keep = smoothstep(_KeepThreshold * 0.5, _KeepThreshold * 2.0, lum);

        return half4(streak * keep, 1);
    }

    // Pass 2：原图 + streak 染色叠加
    half4 FragComposite(Varyings input) : SV_Target
    {
        UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
        float2 uv = input.texcoord;

        half4 source = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv);
        half3 streak = SAMPLE_TEXTURE2D(_StreakTex, sampler_LinearClamp, uv).rgb;
        return half4(source.rgb + streak * _Tint.rgb * _Intensity, source.a);
    }
    ENDHLSL

    SubShader
    {
        Tags { "RenderType" = "Opaque" "RenderPipeline" = "UniversalPipeline" }
        ZTest Always
        ZWrite Off
        Cull Off

        Pass
        {
            Name "Bright"

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment FragBright
            ENDHLSL
        }

        Pass
        {
            Name "Streak"

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment FragStreak
            ENDHLSL
        }

        Pass
        {
            Name "Composite"

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment FragComposite
            ENDHLSL
        }
    }

    Fallback Off
}
