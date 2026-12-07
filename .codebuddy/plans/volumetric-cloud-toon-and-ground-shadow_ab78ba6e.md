---
name: volumetric-cloud-toon-and-ground-shadow
overview: 把现有程序化体积云（WalkingFat/VolumetricCloud_URP_Fixed）改造成日系柔和卡通（Genshin 式）外观，并新增半分辨率屏幕空间云影 Renderer Feature 让云影压到地面/建筑上；同时提供 billboard 云贴片层作为二次元云形补充。
todos:
  - id: extract-cloud-noise
    content: "[subagent:plan-executor-free] 抽出 CloudNoise.hlsl 并让 VolumetricCloud.shader include 它，行为保持不变"
    status: completed
  - id: toon-shading
    content: "[subagent:plan-executor-free] 给 VolumetricCloud.shader 加色阶/rim/描边/不透明 alpha/拉伸参数并重写着色段"
    status: completed
    dependencies:
      - extract-cloud-noise
  - id: cloud-shadow-globals
    content: "[subagent:plan-executor-free] DrawVolumetricCloud.cs 每帧输出 _CloudShadow* 全局参数并做昼夜天气太阳角联动"
    status: completed
  - id: cloud-shadow-shader
    content: "[subagent:plan-executor-free] 新增 CloudShadow.shader：半分辨率遮罩 Pass + 全屏乘算合成 Pass"
    status: completed
    dependencies:
      - extract-cloud-noise
      - cloud-shadow-globals
  - id: cloud-shadow-feature
    content: "[subagent:plan-executor-free] 新增 CloudShadowRendererFeature.cs 并用 [mcp:unity-mcp] 注册到 URP Renderer Data"
    status: completed
    dependencies:
      - cloud-shadow-shader
  - id: billboard-clouds
    content: "[subagent:plan-executor-free] 新增 CloudBillboard.shader 与 CloudBillboardField.cs 贴片云（默认关闭）"
    status: completed
    dependencies:
      - toon-shading
  - id: tune-materials
    content: "[subagent:plan-executor-free] 同步 Colud1.mat 与 新建材质 1.mat 的卡通参数默认值"
    status: completed
    dependencies:
      - toon-shading
  - id: verify-in-unity
    content: "[mcp:unity-mcp] 刷新编译、读 Console/lints、Play 截图核对卡通云外观与地面云影漂移"
    status: completed
    dependencies:
      - cloud-shadow-feature
      - billboard-clouds
      - tune-materials
---

## 需求概述
现有云层是程序化 fbm 噪声叠出来的"半写实"体积云（`DrawVolumetricCloud` + `VolumetricCloud.shader`）。项目是卡通二次元风格，不追求真实，因此需要把云层改造成**日系柔和卡通**外观，并让云层的阴影真正落到地面上。

## 核心功能

### 1. 云层卡通化（Genshin/原神式）
- 形状更"成团"：云块边缘干净、有明确轮廓，减少细碎噪声与雾状过渡；天空保留成团云隙，而不是均匀铺满。
- 明暗变成 2~3 档色阶（亮面 / 中间调 / 云底），不再是连续渐变；档与档之间过渡窄而干净。
- 配色分层：受光侧暖白提亮，云底偏冷紫，云团受光侧边缘有一圈柔和暖光边。
- 云核不透明，不再半透明地透出天空；边缘仍保持窄过渡以抗锯齿。
- 可选淡描边：沿云团轮廓压一道很淡的冷暗色边，强化二次元感，可调 0 关闭。
- 支持横向拉伸云带（长条云/卷云），配合原有旋转避免轴线网格感。
- 昼夜、天气、远景雾融合、地形遮挡等现有行为全部保留不变。

### 2. 云影投射到地面
- 天空中的云在地面/建筑/角色上投下随云一起漂移的阴影块，全场景统一压暗（不改任何材质）。
- 影子与天空云同源：风向、尺度、云量、太阳方向变化时影子同步变化。
- 影子边缘可做成 1~3 档阶梯，配合卡通风格；整体强度可调。
- 联动：云量越多影子越实；夜晚影子消失；太阳贴近地平线时影子变淡；远处影子随雾衰减，不出现硬边影带。
- 天空、云自身不被压暗（只影响地面与不透明物体）。
- 可一键关闭，关闭后零开销。

### 3. 贴片云（billboard 云朵）
- 在地平线上方的环形天空带上分布若干手绘云朵贴片，作为程序化云层的补充，形成二次元常见的"成团积云"。
- 云朵始终朝向相机、跟随相机平移（保持无限远感），随风缓慢漂移。
- 支持一张图集里取多个云朵、随机缩放/翻转/亮度，避免重复感。
- 与昼夜、曝光、远景雾融合联动，颜色与主云层一致。
- 默认关闭，避免没有美术图时污染画面。


## 技术栈
- **引擎/管线**：Unity 2022.3.62f3 + URP 14.0.12（Compatibility 模式，非 RenderGraph），C# 9，HLSL。
- **渲染扩展**：`ScriptableRendererFeature` + `ScriptableRenderPass`、`RTHandle` + `RenderingUtils.ReAllocateIfNeeded`、`cmd.Blit` / `CoreUtils.SetRenderTarget`、`SampleSceneDepth` + `ComputeWorldSpacePosition`。
- **复用现有资产与范式**：
  - 全屏 Blit 范式照抄 `Assets/Scripts/02Rendering/MyVolumeFeature.cs`（cameraColorTargetHandle → 临时 RTHandle → 回写，`FrameCleanup` 释放）。
  - Settings 类 + `[InspectorName("中文")]` 风格照抄 `SkyboxLayerBeforeFogRendererFeature.cs` / `SnowRendererFeature.cs`。
  - 天气/昼夜数据直接读 `Assets/Scripts/DayNightSystem/WeatherAtmosphereController.cs`（`CloudCoverageMultiplier` / `CloudBrightnessMultiplier` / `SkyDust` / `FogColor` / `SkyDustColor`）。
  - 新增脚本仍放 `Assets/Scripts/02Rendering/`，沿用 `02_Rendering.asmdef`（已引用 URP Runtime），**不需要改 asmdef**。
- **管线前提已满足**：`New Universal Render Pipeline Asset.asset` 已开 `m_RequireDepthTexture: 1`、`m_MSAA: 1`、HDR；深度纹理可直接采样，无需改 URP Asset。

## 实现方案

### A. 云层卡通化（改 Shader，不动几何与投影逻辑）
只重写 `VolumetricCloud.shader` 的"着色 + alpha"段，噪声采样/圆罩投影/遮挡/雾融合逻辑保持不变（这是已验证过的部分，改它风险大）。

关键决策：
1. **色阶 ramp 取代连续 lerp**：把现有 `shade`（`saturate((field-lit)*4 + 0.70)`）映射成 N 档纯色块：
   `t = shade * _ToneSteps`；`stepped = (floor(t) + smoothstep(0.5-w, 0.5+w, frac(t))) / _ToneSteps`，`w = _ToneSmooth`。默认 3 档，档间用 0.06 的窄 smoothstep 抗锯齿 —— 既平涂又不锯齿。
2. **硬边窄过渡**：`_EdgeSoftness` 从 0.5 降到 0.12 左右，并去掉 `smoothstep(threshold, threshold+softness+0.05, field)` 里那个固定 `+0.05`（现在它让边缘永远柔）。边缘宽度完全由 `_EdgeSoftness` 控制。
3. **云核不透明**：`alpha = saturate(pow(cloud, _AlphaPow) * pathFactor)`，再用 `max(alpha, _AlphaFloor * smoothstep(0.55, 0.95, cloud))` 保证云核 ≥ `_AlphaFloor`（默认 0.92），云隙仍然是 0（`discard` 保留）。`pathFactor` 保留，地平线增厚的手感不丢。
4. **配色分层**：`_ShadowTint` 默认改冷紫；新增 `_RimColor`/`_RimStrength`，用"云团边缘带 × 太阳方位权重"叠暖光边；新增 `_EdgeDarken`/`_EdgeDarkenColor`，用 `1 - smoothstep(0, 0.25, cloud)` 作为描边带压暗，`_EdgeDarken = 0` 完全关闭。
5. **各向异性**：新增 `_Stretch`，在 `_NoiseRotation` 旋转**之前**做 `p.x /= _Stretch`，拉出横向长条云；默认 1 时行为与现在完全一致（向后兼容）。
6. **降细节省 ALU**：新增 `_MaxOctaves`（默认 4）钳住 `fieldOctaves` 上限；卡通不需要 5 级微细节。注意 `threshold` 会随之轻微漂移，需在材质上重调一次。

**参数归属**：色阶/rim/描边/拉伸/octaves 属于"风格参数"，放材质 `Properties`（面板可见，随材质走）；只有随昼夜/天气每帧变化的量才继续走 `MaterialPropertyBlock`。

### B. 云影（新增 Renderer Feature + Shader）
**注入点**：`RenderPassEvent.AfterRenderingOpaques`（300）。此时不透明物体已画完，天空盒（400）/透明（450）/云本身（3001）都还没画 —— 云影天然只压地面、建筑、角色，不会压暗天空和云。

**流程（两段）**：
1. **遮罩 Pass**（半分辨率）：用 scene depth 重建世界坐标 → 沿太阳方向反投到云层高度 → 复用同一套噪声求覆盖率 → 输出 0~1 的 mask 到 `R8` RT。
2. **合成 Pass**（全分辨率）：`cmd.Blit(cameraColorTarget → tempColor, compositeMat)` 再 `Blit(tempColor → cameraColorTarget)`，composite 采样 `_MainTex`（场景色）× mask 乘算色。

**投影公式**（云影 shader 核心）：
```hlsl
float rawDepth = SampleSceneDepth(uv);
float3 wp = ComputeWorldSpacePosition(uv, rawDepth, UNITY_MATRIX_I_VP);
float t = (_CloudShadowAltitude - wp.y) / max(_CloudShadowSunDir.y, 0.05);
float2 cloudXZ = wp.xz + _CloudShadowSunDir.xz * t;
float2 p = (cloudXZ + _CloudShadowWind.xy) * _CloudShadowScale;
```

**与天空云同源**：`DrawVolumetricCloud.Update()` 每帧 `Shader.SetGlobal*` 写入 `_CloudShadow*` 一组参数（太阳方向、云层高度、风偏移、尺度、覆盖率、细节、团聚力、扭曲、噪声旋转、昼夜、天气覆盖、最终强度、乘算色）。**必须**把云 shader 里的 `Hash21/ValueNoise/Fbm` 抽到 `CloudNoise.hlsl` 供两者 include，否则风/尺度对不上。

**联动与衰减**：`strength *= saturate(_CloudLerp) * _WeatherCloudCoverage * saturate(sunDir.y * 4)`；距离衰减 `1 - smoothstep(_ShadowFadeStart, _ShadowFadeEnd, dist(wp, camera))`。影子边缘按 `_ShadowSteps`（默认 2）做阶梯，配合卡通。

**权衡**：天空云用圆罩投影 `dir.xz/(dir.y+_DomeFlatten)`，地面影用真正的平面投影，两者图案不会逐像素重合；但风向/尺度/覆盖率一致，卡通风格下视觉上完全够用。若强求逐像素一致就得放弃圆罩投影、地平线会重新出现条纹 —— 不划算。

**性能**：半分辨率 mask + 一次固定 3 级 `Fbm`（不做 ddx 自适应分支），外加一次全屏乘算；`_CloudShadowStrength <= 0.001` 时 Pass 直接 `return`，关闭后零成本。

### C. 贴片云（billboard）
- 新增 `CloudBillboardField.cs`：`Awake` 一次性生成 N 个（默认 24）云的方位角/仰角（2°~12°）/缩放/翻转/UV 子矩形/漂移速度；每帧只更新"跟随相机位置 + 风漂移后的世界中心点"，**不 new 任何对象**（数组预分配）。
- 用 `Graphics.DrawMesh(quadMesh, center, Quaternion.identity, mat, layer, camera, 0, mpb)` 逐个绘制，按距相机由远到近排序（alpha 混合需要远先画）。billboard 在**顶点着色器**里做（用 `UNITY_MATRIX_V` 的 right/up 轴），避免 CPU 每帧算四元数。
- Shader `CloudBillboard.shader`：贴图 alpha × `_Cutoff` 硬边 + 窄 `smoothstep` 抗锯齿、2 档受光/背光染色（云底冷紫、受光暖白）、按仰角溶进 `_CloudHazeColor`、`_CloudLerp` 昼夜、`_CloudExposure` 天气压暗；`Cull Off`、`ZWrite Off`、`ZTest Always`。
- 默认 `_useBillboardClouds = false`；贴图先用 `Assets/Art/VFX/Clpud/clouds1.png` 占位。

## 实现要点（防回归）
- **Shader 编译错误只能在 Unity 里看到**：每次改完必须 `refresh_unity` 后 `read_console`，别只看离线编译。
- **`MaterialPropertyBlock` 不能给全屏 Pass 用**：云影参数一律 `Shader.SetGlobal*`，并在 `OnDisable/OnDestroy` 把 `_CloudShadowStrength` 复位为 0，避免云组件被禁用后影子残留。
- **RenderPassEvent 必须卡 300**：改到 400 之后会压暗天空盒；改到 450 之后会压暗透明物体与云自身。
- **相机过滤**：沿用 `MyVolumeFeature` 的 `!renderingData.cameraData.isDefaultViewport` 早退；另加 `cameraData.cameraType` 白名单（Game / SceneView），并跳过没有深度纹理的相机。
- **云 shader 的 `ZTest Always` + `_OcclusionEnabled` 遮挡逻辑不要动**：地平线淡出与遮挡判断都依赖现有 `rayLength` 语义。
- **`Colud1.mat` 有大量历史残留属性**（来自别的 shader 切换），只改本 shader 用到的字段，不要整份重写材质。
- **改动波及 4 个场景**（`Teach` / `FastTest` / `BattleScene` / `Utnapishitim`）与 2 个材质（`Colud1.mat`、`新建材质 1.mat`），材质默认值需要同步调一遍，否则旧值（如 `_EdgeSoftness = 0.5`）会覆盖 shader 默认值。

## 架构设计
```mermaid
graph LR
    A[DrawVolumetricCloud.Update] -->|MPB 逐层| B[VolumetricCloud.shader]
    A -->|Shader.SetGlobal _CloudShadow*| C[CloudShadowRendererFeature]
    C --> D[Mask Pass 半分辨率 R8]
    D --> E[Composite Pass 全屏乘算]
    E --> F[CameraColor]
    A -->|DrawMesh + MPB| G[CloudBillboardField]
    G --> H[CloudBillboard.shader]
    I[CloudNoise.hlsl] --- B
    I --- D
```

## 目录结构
```
Assets/
├── Scripts/02Rendering/
│   ├── DrawVolumetricCloud.cs              # [MODIFY] 新增云影全局参数输出（_CloudShadow*）、太阳/昼夜/天气联动强度计算、OnDisable 复位；CloudLayer 可选新增 toon 相关字段
│   ├── CloudShadowRendererFeature.cs       # [NEW] 云影渲染器特性。含 [Serializable] Settings（开关/分辨率倍数/强度/乘算色/雾衰减起止/阶梯数/相机类型）、半分辨率 mask RTHandle 分配与释放、Mask Pass + Composite Pass、cameraType 过滤与 strength<=0 早退
│   └── CloudBillboardField.cs              # [NEW] 贴片云字段。Awake 一次性生成 N 朵云的方位/仰角/缩放/UV/漂移，Update 只更新世界中心点并按距离降序 DrawMesh（预分配数组，无 new）
├── Shader/Environment/
│   ├── VolumetricCloud.shader              # [MODIFY] 抽出噪声为 include；新增 _ToneSteps/_ToneSmooth/_RimColor/_RimStrength/_EdgeDarken/_EdgeDarkenColor/_AlphaPow/_AlphaFloor/_Stretch/_MaxOctaves；重写着色段与 alpha 段
│   ├── CloudNoise.hlsl                     # [NEW] 共用噪声库。Hash21/ValueNoise/Fbm + 旋转矩阵/域扭曲/覆盖率阈值 辅助函数，供云 shader 与云影 mask 共用
│   ├── CloudShadow.shader                  # [NEW] 云影。Pass0 = 半分辨率 mask（深度重建世界坐标 + 平面投影 + Fbm + 阶梯化 + 距离/太阳角衰减），Pass1 = 全屏乘算合成
│   ├── CloudBillboard.shader               # [NEW] 贴片云。顶点 billboard、图集 UV、alpha cutoff 硬边、2 档卡通染色、昼夜/曝光/远景雾联动
│   ├── Colud1.mat                          # [MODIFY] 同步卡通参数默认值（_EdgeSoftness 0.5→0.12、_ShadowTint 改冷紫、新增字段取值）
│   └── 新建材质 1.mat                       # [MODIFY] 同上（Utnapishitim 场景使用）
└── Setting/
    └── New Universal Render Pipeline Asset_Renderer.asset  # [MODIFY] 注册 CloudShadowRendererFeature（Inspector 或 MCP）
```

## 关键接口契约
云影全局 uniform（`DrawVolumetricCloud` 写、`CloudShadow.shader` 读）：

| 名称 | 类型 | 含义 |
| --- | --- | --- |
| `_CloudShadowSunDir` | Vector4 | 指向光源的单位方向（xyz） |
| `_CloudShadowAltitude` | float | 影子来源云层世界高度（米） |
| `_CloudShadowWind` | Vector4 | 该层的风偏移（xy，米） |
| `_CloudShadowScale` | float | 噪声尺度（与云同值） |
| `_CloudShadowCoverage` | float | 云量 × 天气倍率（已合成） |
| `_CloudShadowNoiseRot` / `_CloudShadowWarp` / `_CloudShadowCluster` / `_CloudShadowDetail` | float | 与云 shader 同名参数一致 |
| `_CloudShadowStrength` | float | 最终强度（已含昼夜/太阳角/天气）；≤0.001 时 Pass 跳过 |
| `_CloudShadowColor` | Vector4 | 乘算色（默认偏冷） |
| `_CloudShadowFadeStart` / `_CloudShadowFadeEnd` | float | 距离衰减起止（米） |
| `_CloudShadowSteps` | float | 影子边缘阶梯数（1~3） |


## Agent Extensions
### Skill
- **bluedivers-unity**
  - Purpose: 确保新增脚本遵守 Bluedivers 的 asmdef 依赖方向、命名规范（文件名==主类名、`_camelCase` 私有字段、`[InspectorName]` 中文标签）、以及 02_Rendering 与 Shader 目录的既有约定。
  - Expected outcome: 所有新增 C# 文件可直接编译进 `02_Rendering` 程序集，无需改 asmdef，且不违反运行时禁止 `using UnityEditor` 等硬规则。

### MCP
- **unity-mcp**
  - Purpose: 在 URP Renderer Data 上注册云影 Renderer Feature、刷新编译、进 Play 模式截图核对云外观与地面云影、读取 Console 排查 shader 编译错误。
  - Expected outcome: `CloudShadowRendererFeature` 成功出现在 Renderer 特性列表；Console 无 shader 报错；截图确认云层为卡通外观且地面有随云漂移的阴影。
  - 注意：调用前必须先 `set_active_instance(instance="Bluedivers@3d9f2357")`，写入类操作前用 `mcpforunity://project/info` 确认 `projectRoot == E:/Bluedivers`。

### SubAgent
- **plan-executor-free**
  - Purpose: 按本计划原样修改文件，不自行扩大范围、不改计划外文件、不执行 git 提交。
  - Expected outcome: 每个任务的 diff 与计划一致，主模型可逐项验收（需求覆盖、diff 一致性、lints/Console 结果）。
