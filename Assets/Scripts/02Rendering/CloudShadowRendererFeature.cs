using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace FPSGame.Rendering
{

/// <summary>
/// 云影渲染器特性：把 DrawVolumetricCloud 写入的 _CloudShadow* 参数变成地面上的云影。
/// <para>
/// 两段式：Pass0 按半分辨率生成遮罩（场景深度重建世界坐标 → 沿太阳方向反投到云层高度 → 复用云噪声），
/// Pass1 把遮罩乘到相机颜色上。注入点 AfterRenderingOpaques 只压不透明物体，
/// 天空盒、透明物体与云自身都不会被压暗。
/// </para>
/// </summary>
public class CloudShadowRendererFeature : ScriptableRendererFeature
{
    /// <summary>云影特性配置</summary>
    [System.Serializable]
    public class CloudShadowSettings
    {
        [InspectorName("启用云影")] public bool enabled = true;
        [InspectorName("云影 Shader")]
        [Tooltip("引用 Assets/Shader/Environment/CloudShadow.shader；留空时用 Shader.Find 兜底，但打包可能被裁剪")]
        public Shader cloudShadowShader;
        [InspectorName("遮罩降采样(1=全分辨率)")] [Range(1, 4)] public int downsample = 2;
        [InspectorName("生效相机类型")] public CameraType renderCamera = CameraType.Game | CameraType.SceneView;

        [Header("云影外观")]
        [InspectorName("云影强度")] [Range(0f, 1f)] public float strength = 0.55f;
        [InspectorName("云影颜色")] public Color shadowColor = new Color(0.58f, 0.64f, 0.86f, 1f);
        [InspectorName("距离衰减起始(米)")] [Min(0f)] public float fadeStart = 3000f;
        [InspectorName("距离衰减结束(米)")] [Min(0f)] public float fadeEnd = 12000f;
        [InspectorName("边缘色阶数")] [Range(1f, 3f)] public float steps = 2f;
    }

    public CloudShadowSettings settings = new CloudShadowSettings();

    private CloudShadowPass _pass;

    /// <inheritdoc/>
    public override void Create()
    {
        _pass = new CloudShadowPass(settings);
        // 只压不透明物体：天空盒(400)/透明(450)/云(3001) 都排在它之后
        _pass.renderPassEvent = RenderPassEvent.AfterRenderingOpaques;
    }

    /// <inheritdoc/>
    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        if (_pass == null || !settings.enabled)
            return;
        if ((settings.renderCamera & renderingData.cameraData.cameraType) == 0)
            return;

        _pass.Setup();
        renderer.EnqueuePass(_pass);
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        _pass?.ReleaseResources();
        _pass = null;
    }

    /// <summary>云影两段式 Pass</summary>
    private class CloudShadowPass : ScriptableRenderPass
    {
        private const string ProfilerTag = "Cloud Shadow";
        private const string ShaderName = "Hidden/WalkingFat/CloudShadow";

        private static readonly int CloudShadowMaskId = Shader.PropertyToID("_CloudShadowMask");
        private static readonly int CloudShadowEnvScaleId = Shader.PropertyToID("_CloudShadowEnvScale");
        private static readonly int CloudShadowStrengthId = Shader.PropertyToID("_CloudShadowStrength");
        private static readonly int CloudShadowColorId = Shader.PropertyToID("_CloudShadowColor");
        private static readonly int CloudShadowFadeStartId = Shader.PropertyToID("_CloudShadowFadeStart");
        private static readonly int CloudShadowFadeEndId = Shader.PropertyToID("_CloudShadowFadeEnd");
        private static readonly int CloudShadowStepsId = Shader.PropertyToID("_CloudShadowSteps");

        private readonly CloudShadowSettings _settings;
        private Material _maskMaterial;
        private Material _compositeMaterial;
        private RTHandle _maskHandle;
        private bool _shaderWarningLogged;

        public CloudShadowPass(CloudShadowSettings settings)
        {
            _settings = settings;
        }

        /// <summary>每帧入队前准备材质；shader 丢失时只记一次日志</summary>
        public void Setup()
        {
            if (_maskMaterial != null && _compositeMaterial != null)
                return;

            Shader shader = _settings.cloudShadowShader != null ? _settings.cloudShadowShader : Shader.Find(ShaderName);
            if (shader == null)
            {
                if (!_shaderWarningLogged)
                {
                    _shaderWarningLogged = true;
                    Debug.LogWarning("[云影] 找不到 CloudShadow.shader，云影不会绘制");
                }
                return;
            }

            if (_maskMaterial == null)
                _maskMaterial = CoreUtils.CreateEngineMaterial(shader);
            if (_compositeMaterial == null)
                _compositeMaterial = CoreUtils.CreateEngineMaterial(shader);
        }

        /// <inheritdoc/>
        public override void Configure(CommandBuffer cmd, RenderTextureDescriptor cameraTextureDescriptor)
        {
            // 遮罩 Pass 要采样场景深度，显式声明依赖，避免某些相机拿不到 _CameraDepthTexture
            ConfigureInput(ScriptableRenderPassInput.Depth);

            int downsample = Mathf.Clamp(_settings.downsample, 1, 4);
            RenderTextureDescriptor desc = cameraTextureDescriptor;
            desc.msaaSamples = 1;
            desc.depthBufferBits = 0;
            desc.useMipMap = false;
            desc.autoGenerateMips = false;
            desc.colorFormat = RenderTextureFormat.R8;
            desc.width = Mathf.Max(1, cameraTextureDescriptor.width / downsample);
            desc.height = Mathf.Max(1, cameraTextureDescriptor.height / downsample);
            RenderingUtils.ReAllocateIfNeeded(ref _maskHandle, desc, FilterMode.Bilinear, TextureWrapMode.Clamp, name: "_CloudShadowMaskRT");
        }

        /// <inheritdoc/>
        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (_maskMaterial == null || _compositeMaterial == null || _maskHandle == null)
                return;
            if (!renderingData.cameraData.isDefaultViewport)
                return;
            // 只处理 Base 相机：Overlay/叠加相机画在已有内容上，再乘一次会重复压暗并留下残影
            if (renderingData.cameraData.renderType != CameraRenderType.Base)
                return;

            // 体积云组件只输出环境系数（昼夜/天气/太阳角），最终强度由本特性的 Settings 决定
            float envScale = Shader.GetGlobalFloat(CloudShadowEnvScaleId);
            float strength = _settings.strength * Mathf.Clamp01(envScale);
            if (strength <= 0.001f)
                return;

            RTHandle cameraColor = renderingData.cameraData.renderer.cameraColorTargetHandle;
            if (cameraColor == null)
                return;

            // 外观参数写进本特性自己的引擎材质，不再占用全局 uniform
            _maskMaterial.SetFloat(CloudShadowFadeStartId, Mathf.Max(_settings.fadeStart, 0f));
            _maskMaterial.SetFloat(CloudShadowFadeEndId, Mathf.Max(_settings.fadeEnd, _settings.fadeStart + 1f));
            _maskMaterial.SetFloat(CloudShadowStepsId, _settings.steps);
            _compositeMaterial.SetFloat(CloudShadowStrengthId, strength);
            _compositeMaterial.SetColor(CloudShadowColorId, _settings.shadowColor);

            CommandBuffer cmd = CommandBufferPool.Get(ProfilerTag);

            // Pass0：半分辨率云影遮罩
            CoreUtils.SetRenderTarget(cmd, _maskHandle, ClearFlag.All, Color.clear);
            cmd.DrawProcedural(Matrix4x4.identity, _maskMaterial, 0, MeshTopology.Triangles, 3, 1);

            // 遮罩画完再绑成全局纹理：避免同一张 RT 同时当 SRV/RTV（D3D 会自动解绑导致采样为空）
            cmd.SetGlobalTexture(CloudShadowMaskId, _maskHandle);

            // Pass1：靠 Blend DstColor Zero 直接乘到相机颜色上。
            // 不走"临时 RT + blit 回写"，避免 MSAA 解析与多相机共享 RT 尺寸不一致造成的残影
            CoreUtils.SetRenderTarget(cmd, cameraColor, ClearFlag.None);
            cmd.DrawProcedural(Matrix4x4.identity, _compositeMaterial, 1, MeshTopology.Triangles, 3, 1);

            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }

        /// <summary>释放 RT 与材质（特性被销毁或重载时调用）</summary>
        public void ReleaseResources()
        {
            _maskHandle?.Release();
            _maskHandle = null;
            CoreUtils.Destroy(_maskMaterial);
            CoreUtils.Destroy(_compositeMaterial);
            _maskMaterial = null;
            _compositeMaterial = null;
        }
    }
}
}
