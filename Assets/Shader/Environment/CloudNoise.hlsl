#ifndef CLOUD_NOISE_INCLUDED
#define CLOUD_NOISE_INCLUDED

// 云层程序化噪声库，让天空云与地面云影共用同一套采样规则。
// _Time 由调用方在包含本文件前通过 Core.hlsl 提供。

// 用 frac 保留哈希小数低位，避免远处大坐标下 sin 精度丢失。
float Hash21(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float ValueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    return lerp(
        lerp(Hash21(i), Hash21(i + float2(1, 0)), u.x),
        lerp(Hash21(i + float2(0, 1)), Hash21(i + float2(1, 1)), u.x), u.y);
}

// 按倍频权重归一化合成噪声，避免倍频数变化时覆盖率阈值漂移。
float Fbm(float2 p, float octaves)
{
    octaves = saturate(octaves);
    float v = 0.0;
    float a = 0.5;
    float norm = 0.0;
    [unroll]
    for (int k = 0; k < 5; k++)
    {
        float w = saturate(octaves - k);
        v += a * w * ValueNoise(p);
        norm += a * w;
        p = p * 2.03 + float2(19.7, 7.3);
        a *= 0.5;
    }
    return v / max(norm, 1e-4);
}

// 按给定角度旋转噪声网格，消除掠射角下的轴向条纹。
float2 CloudRotate(float2 p, float degrees)
{
    float rotRad = radians(degrees);
    float2x2 rotMat = float2x2(cos(rotRad), sin(rotRad), -sin(rotRad), cos(rotRad));
    return mul(rotMat, p);
}

// 用低频噪声生成域扭曲偏移，让云团边缘更有机。
float2 CloudWarpOffset(float2 p, float warp)
{
    return (float2(ValueNoise(p * 0.4 + 13.7), ValueNoise(p * 0.4 + 71.3)) - 0.5) * warp;
}

// 将覆盖率转换成云场阈值。
float CloudThreshold(float coverage)
{
    return lerp(0.95, 0.28, coverage);
}

// 采样低频云团聚分布。
float CloudCluster(float2 p, float octaves)
{
    return Fbm(p * 0.12 + 137.31, min(octaves, 3.0));
}

// 合成大形状与细节采样。
float CloudCombine(float shape, float detailSample, float detailAmount)
{
    return shape * (1.0 - detailAmount) + detailSample * detailAmount;
}

// 一次性计算旋转、扭曲、阈值、形状与最终云场。
void SampleCloudField(float2 p, float noiseRotationDeg, float warp, float clusterStrength,
                      float detailAmount, float octaves, float coverage,
                      out float shape, out float field, out float threshold)
{
    float2 rotated = CloudRotate(p, noiseRotationDeg);
    float2 pw = rotated + CloudWarpOffset(rotated, warp);
    float clusters = CloudCluster(rotated, min(octaves, 3.0));
    threshold = CloudThreshold(coverage) + (clusters - 0.5) * clusterStrength;
    shape = Fbm(pw, octaves);
    float detailSample = Fbm(pw * 3.1 + _Time.y * 0.03, octaves);
    field = CloudCombine(shape, detailSample, detailAmount);
}

#endif
