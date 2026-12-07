using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace FPSGame.Rendering
{

/// <summary>
/// 各向异性泛光渲染器特性：在 1/Downscale 分辨率上做亮度阈值提取 + 多趟横向模糊，
/// 再加法叠回相机的 HDR 画面，形成横向光晕（电影镜头 anamorphic streak）
/// </summary>
public class AnamorphicStreakRendererFeature : ScriptableRendererFeature
{
    [System.Serializable]
    public class Settings
    {
        [InspectorName("泛光 Shader")]
        public Shader Shader = null;

        [InspectorName("触发阶段")]
        public RenderPassEvent RenderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing;

        [InspectorName("亮度阈值"), Range(0f, 8f)]
        public float Threshold = 1f;

        [InspectorName("软阈值宽度"), Range(0.01f, 2f)]
        public float Knee = 0.5f;

        [InspectorName("单趟拖尾长度(屏幕宽比例)"), Range(0.005f, 0.1f)]
        public float StretchUV = 0.02f;

        [InspectorName("尾部衰减"), Range(0.5f, 0.999f)]
        public float Falloff = 0.93f;

        [InspectorName("强度"), Range(0f, 8f)]
        public float Intensity = 2f;

        [InspectorName("染色"), ColorUsage(true, true)]
        public Color Tint = new Color(0.55f, 0.78f, 1f, 1f);

        [InspectorName("横向模糊趟数"), Range(1, 5)]
        public int Iterations = 3;

        [InspectorName("拖尾截断门槛"), Range(0.01f, 4f)]
        public float KeepThreshold = 1f;

        [InspectorName("纵向收窄(0=不削, 1=最细)"), Range(0f, 1f)]
        public float VerticalPinch = 0.6f;

        [InspectorName("降采样倍数"), Range(2, 8)]
        public int Downscale = 4;
    }

    public Settings settings = new Settings();

    private AnamorphicStreakPass _streakPass;
    private Material _material;

    public override void Create()
    {
        if (settings.Shader == null)
        {
            Debug.LogError("AnamorphicStreakRendererFeature: 泛光 Shader 未指定");
            return;
        }

        if (_material == null)
        {
            _material = CoreUtils.CreateEngineMaterial(settings.Shader);
        }

        _streakPass = new AnamorphicStreakPass(settings, _material);
        _streakPass.renderPassEvent = settings.RenderPassEvent;
    }

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        if (_streakPass == null || _material == null)
        {
            return;
        }

        _streakPass.renderPassEvent = settings.RenderPassEvent;
        renderer.EnqueuePass(_streakPass);
    }

    protected override void Dispose(bool disposing)
    {
        _streakPass?.Dispose();
        _streakPass = null;

        if (_material != null)
        {
            CoreUtils.Destroy(_material);
            _material = null;
        }
    }
}

/// <summary>
/// 横向泛光 Pass：阈值提取到低分辨率 RT → 多趟横向模糊 → 加法合成回相机颜色
/// </summary>
public class AnamorphicStreakPass : ScriptableRenderPass
{
    private const string CommandBufferName = "AnamorphicStreakPass";

    private static readonly int ThresholdId = Shader.PropertyToID("_Threshold");
    private static readonly int KneeId = Shader.PropertyToID("_Knee");
    private static readonly int StretchId = Shader.PropertyToID("_StretchUV");
    private static readonly int FalloffId = Shader.PropertyToID("_Falloff");
    private static readonly int SamplesId = Shader.PropertyToID("_Samples");
    private static readonly int KeepThresholdId = Shader.PropertyToID("_KeepThreshold");
    private static readonly int VerticalPinchId = Shader.PropertyToID("_VerticalPinch");
    private static readonly int LowTexelId = Shader.PropertyToID("_LowTexel");
    private static readonly int PrefilterOffsetId = Shader.PropertyToID("_PrefilterOffset");
    private static readonly int IntensityId = Shader.PropertyToID("_Intensity");
    private static readonly int TintId = Shader.PropertyToID("_Tint");
    private static readonly int StreakTexId = Shader.PropertyToID("_StreakTex");

    private const int BrightPassIndex = 0;
    private const int StreakPassIndex = 1;
    private const int CompositePassIndex = 2;

    private readonly AnamorphicStreakRendererFeature.Settings _settings;
    private readonly Material _material;

    private RTHandle _brightHandle;     // 阈值提取结果（低分辨率）
    private RTHandle _streakHandle;     // 横向模糊结果（低分辨率，与 _brightHandle 交替复用）
    private RTHandle _compositeHandle;  // 合成临时目标（全分辨率）

    public AnamorphicStreakPass(AnamorphicStreakRendererFeature.Settings settings, Material material)
    {
        _settings = settings;
        _material = material;
    }

    public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
    {
        if (_material == null)
        {
            return;
        }

        // 只处理主相机：UI / 反射 / 非标准视口相机不跑
        CameraData cameraData = renderingData.cameraData;
        if (!cameraData.isDefaultViewport)
        {
            return;
        }

        RTHandle cameraColor = cameraData.renderer.cameraColorTargetHandle;

        int downscale = Mathf.Max(_settings.Downscale, 1);
        RenderTextureDescriptor lowDesc = cameraData.cameraTargetDescriptor;
        lowDesc.msaaSamples = 1;
        lowDesc.depthBufferBits = 0;
        lowDesc.width = Mathf.Max(1, lowDesc.width / downscale);
        lowDesc.height = Mathf.Max(1, lowDesc.height / downscale);

        RenderingUtils.ReAllocateIfNeeded(ref _brightHandle, lowDesc, FilterMode.Bilinear, TextureWrapMode.Clamp, name: "_AnamorphicBrightRT");
        RenderingUtils.ReAllocateIfNeeded(ref _streakHandle, lowDesc, FilterMode.Bilinear, TextureWrapMode.Clamp, name: "_AnamorphicStreakRT");

        RenderTextureDescriptor fullDesc = cameraData.cameraTargetDescriptor;
        fullDesc.msaaSamples = 1;
        fullDesc.depthBufferBits = 0;
        RenderingUtils.ReAllocateIfNeeded(ref _compositeHandle, fullDesc, FilterMode.Bilinear, TextureWrapMode.Clamp, name: "_AnamorphicCompositeRT");

        // 预滤波偏移：一次 2x2 双线性覆盖 Downscale x Downscale 的源像素块，偏移量取 UV 单位
        float sourceWidth = Mathf.Max(1, cameraData.cameraTargetDescriptor.width);
        float sourceHeight = Mathf.Max(1, cameraData.cameraTargetDescriptor.height);
        float prefilterX = downscale * 0.5f / sourceWidth;
        float prefilterY = downscale * 0.5f / sourceHeight;

        // 采样数按最大一趟的半径自动推算：保证相邻采样点落在 1 个低分辨率像素以内，否则会出现"断条"条纹
        int iterations = Mathf.Clamp(_settings.Iterations, 1, 5);
        float stretchUV = _settings.StretchUV;
        float maxStretchUV = stretchUV * Mathf.Pow(2f, iterations - 1);
        int samples = Mathf.Clamp(Mathf.CeilToInt(maxStretchUV * lowDesc.width) + 2, 4, 32);

        _material.SetFloat(ThresholdId, _settings.Threshold);
        _material.SetFloat(KneeId, _settings.Knee);
        _material.SetFloat(FalloffId, _settings.Falloff);
        _material.SetFloat(SamplesId, samples);
        _material.SetFloat(KeepThresholdId, _settings.KeepThreshold);
        _material.SetFloat(VerticalPinchId, _settings.VerticalPinch);
        _material.SetVector(LowTexelId, new Vector4(1f / lowDesc.width, 1f / lowDesc.height, 0f, 0f));
        _material.SetVector(PrefilterOffsetId, new Vector4(prefilterX, prefilterY, 0f, 0f));
        _material.SetFloat(IntensityId, _settings.Intensity);
        _material.SetColor(TintId, _settings.Tint);

        CommandBuffer cmd = CommandBufferPool.Get(CommandBufferName);

        // 1) 亮度阈值提取 + 预滤波 → 低分辨率
        Blitter.BlitCameraTexture(cmd, cameraColor, _brightHandle, _material, BrightPassIndex);

        // 2) 横向模糊：多趟小半径串起来 = 一趟大半径；半径每趟翻倍，采样间距始终小于 1 个低分辨率像素
        RTHandle source = _brightHandle;
        RTHandle destination = _streakHandle;
        float passStretch = stretchUV;

        for (int i = 0; i < iterations; i++)
        {
            _material.SetFloat(StretchId, passStretch);
            Blitter.BlitCameraTexture(cmd, source, destination, _material, StreakPassIndex);

            RTHandle swap = source;
            source = destination;
            destination = swap;
            passStretch = Mathf.Min(passStretch * 2f, maxStretchUV);
        }

        // 3) 原图 + streak 染色叠加，再写回相机颜色
        cmd.SetGlobalTexture(StreakTexId, source);
        Blitter.BlitCameraTexture(cmd, cameraColor, _compositeHandle, _material, CompositePassIndex);
        Blitter.BlitCameraTexture(cmd, _compositeHandle, cameraColor);

        context.ExecuteCommandBuffer(cmd);
        CommandBufferPool.Release(cmd);
    }

    public void Dispose()
    {
        _brightHandle?.Release();
        _streakHandle?.Release();
        _compositeHandle?.Release();

        _brightHandle = null;
        _streakHandle = null;
        _compositeHandle = null;
    }
}
}
