---
name: region-layout-irregular-city
overview: 把 RegionController 的"等宽街区 + 贯穿直街 + 零退让 + 零旋转 + 无街景"改造为：街段开关式非规则路网、地标/常规/补缝三轮建筑放置、4 向旋转、沿街与街角两级街景预制体，并配好对应 SO 字段（删除 AllowNeighbor）。
todos:
  - id: data-fields
    content: 修改 RegionPrefabEntry 与 AdditionalFactorData_SO：删 AllowNeighbor、加 FrontYawOffset 与地标/退让/街景/断街率字段
    status: completed
  - id: region-grid
    content: 新建 RegionGrid 并把 RegionLayoutContext 的街中心线换成 Grid 与共享 occ 网格
    status: completed
    dependencies:
      - data-fields
  - id: plan-layout
    content: 改造 PlanLayout：随机块宽、街段掩码、单臂交口修正，输出 RegionGrid
    status: completed
    dependencies:
      - region-grid
  - id: fill-roads
    content: 重写 FillRoads：按存在街段铺路面，交口按臂数选十字/三叉/L 角并补 yaw
    status: completed
    dependencies:
      - plan-layout
  - id: street-props
    content: 新增 FillStreetProps：沿街两侧按间隔铺件、路口四象限放街角件，分帧且不登记建筑表
    status: completed
    dependencies:
      - fill-roads
  - id: fill-buildings
    content: 重写 FillBuildings：街区遍历打乱、退让、三轮放置、4 向旋转并把每栋 yaw 传给落地回调
    status: completed
    dependencies:
      - street-props
  - id: preview-and-data
    content: 同步 RegionPreview 的 Grid/新表分类与占地记录，并迁移 AF_City、AF_Town 的两条地标条目
    status: completed
    dependencies:
      - fill-buildings
---

## Product Overview
把 `RegionController` 的区域生成从"整片等宽方格 + 每块塞满同尺寸楼 + 零退让 + 零旋转 + 街上空无一物"改造成"街区大小不一、出现 L 形/连片大块、楼不贴路缘、朝向杂乱、体量分级（地标/广场）、街沿有路灯护栏广告牌集装箱"的灵活城市；全部沿用现有轴对齐预制体（三类路口件正好对应 4/3/2 臂），不新增美术。

## Core Features
- **街区非规则**：相邻街区块宽/块深独立随机；内部街段按概率中断，形成 L 形街区、错位路口、连片大块与局部断头（断头处由已有三叉/L 角件收口），环路永不断。
- **街区留白与通道**：按街区随机留出空地（广场/公园由地标表条目直接生成）；沿街按 `Setback` 米退让，楼与路缘之间形成可走的人行道/前场；建筑遍历顺序打乱，取消"角→角成排"。
- **建筑分级放置**：三轮（地标表 → 常规表 → 小件补缝）；地标四周强制净空 `LandmarkGap`；每街区地标数与总栋数受上限控制。
- **建筑朝向多样**：4 向正交旋转（90/270 精确交换占地宽深），优先让正面朝最近街道，支持 `FrontYawOffset` 修正美术正面；占地登记带自身朝向，任务点清楼仍精确。
- **街景两级预制体**：`StreetSidePrefabs` 沿每条存在街段两侧按间隔铺（路灯/护栏/广告牌/集装箱等组合在预制体内），`StreetCornerPrefabs` 放路口四象限角；不参与建筑清楼。
- **编辑器预览一致**：`RegionPreview` 与运行时共用同一套算法，改动后预览仍能出图并画出新增街景占地。


## Tech Stack
- Unity 2022.3.62f3 / C# 9，程序集沿用 `Assembly-CSharp`（`09Manager`）与既有 `04Data`
- 数据：`AdditionalFactorData_SO` + `RegionPrefabEntry`（`[Singleline]` 内联绘制，`[Foldout("区域", true)]` 分组后续字段自动归组，新增字段无需改任何 Editor 代码）
- 数据资产：`Assets/Resources/GameData/AdditionalFactor/AF_City.asset`、`AF_Town.asset`、`AF_GiantFactory.asset`

## Implementation Approach
把原建议里"路网折线化"降级为**轴对齐网格 + 街段掩码**：街中心线仍是 `streetX/streetZ` 数组，但"每条街的每一段是否存在"改成显式表，于是 L 形街区、错位、连片大块由数据自然产生，而铺路/路口仍用现成轴对齐预制体（`Road1.prefab` 内无 Collider，纯视觉，断段不影响 NavMesh 与敌方寻路）。建筑侧用"块级随机宽 + 退让 + 三轮 + 4 向旋转"替换"全局等宽 + 顺序扫描 + 固定朝向"。街景按用户意见做成两级预制体列表（组合件内置路灯等），不做单件随机撒点。

关键决策与取舍：
- **不做**折线/斜向路网、分段独立路宽、任意角度旋转（任意角只能取保守 AABB，浪费 1m 网格；且无斜向美术）。`StreetWidth` 保持全局单一值，路口件仍按 `StreetWidth × StreetWidth` 缩放。
- **不做**"整块街区留空成广场"的独立机制：广场/公园作为 `LandmarkPrefabs` 条目自然生成。
- **不改**地面分层：城区已整片刷 `CityGroundLayer(5)`，路面预制体自带 `ModifyTerrain` 把下方刷 `CityRoadLayer(6)`。
- **不改** `Value` 语义：`Value` 是规划占地（比模型大 1~3m，差值即楼间天然缝），禁止按 Renderer bounds 回填。
- 街景点**不写** `occ`：由 `Setback > 0` 保证退让带内无楼；`Setback == 0` 时 `FillStreetProps` 直接一条日志跳过，不加兜底链。
- 兼容性：`PlanLayout`/`BuildLayout` 是运行时与 `RegionPreview` 共用入口，签名改动必须同步 `RegionPreview`；`OnBuildingPlaced` 增加 yaw 参数，两侧回调同步。

性能：occ 仍是 1m 网格（160m 城 ≈ 25600 格），街段 mask 让 `occ` 标记从"逐格遍历所有街中心线"降为"遍历存在段矩形"，复杂度反而下降；建筑/街景放置全部保留 `YieldStep = 16` 分帧 `yield return null`。街景数量受 `StreetSideSpacing` + 每街区上限约束，避免 draw call 与加载时间爆炸。建筑数会因退让与乱序下降约 20~30%（`maxBuildings` 是上限不是目标，不报错，必要时调低 `AreaPerBuilding`）。

## Architecture Design
```
RegionController.InitializeAsync
  └─ PlanLayout(cfg, wallThickness, targetW, targetD)
        → halfW/halfD, innerW/innerD, RegionGrid
            RegionGrid: 街中心线 + SegX[,]/SegZ[,] 掩码 + BlockRect + JunctionArms
  └─ BuildLayout(ctx)
        1. BuildBoundary（围墙/入口，不变）
        2. 建 occ（1m 网格，按存在街段标记 = 街宽/2 + Setback）
        3. FillRoads        → 环路四边 + 存在内部段 + 交口按臂数选 Cross/T/L
        4. FillStreetProps  → 沿街两侧段 + 路口象限角
        5. FillBuildings    → 街区遍历 + 打乱 + 三轮（地标/常规/补缝）
             └─ OnBuildingPlaced(instance, worldXZ, halfSize, yawDeg)
                  ├─ RegionBuildingRegistry.Register（清楼判定带每栋 yaw）
                  └─ RegionPreview.RecordFootprint（预览占地）
```

### 交口臂数与 yaw 映射（沿用现有实测约定）
- 四臂 → `CrossPrefabs`，yaw 0
- 三臂 → `TJunctionPrefabs`，按缺臂补 yaw：缺 N 0、缺 S 180、缺 E 90、缺 W 270（对应现有注释"北边 0/南边 180/东边 90/西边 270"）
- 两臂直角 → `RoadCornerPrefabs`，沿用 `PlaceRoadCorner` 现有四角映射（(-X,-Z)=0、(-X,+Z)=90、(+X,+Z)=180、(+X,-Z)=270）
- 两臂共线 → 用 `RoadPrefabs` 缩放到 `StreetWidth × StreetWidth` 补方块
- 一臂 → 生成阶段禁止（`PlanLayout` 修正掩码）

## Directory Structure
```
Assets/Scripts/
├── 04Data/
│   ├── RegionPrefabEntry.cs        # [MODIFY] 删 AllowNeighbor；加 FrontYawOffset；Value 注释改为"规划占地（含邻栋间隙，比模型大 1~3m）"并列出各表语义（建筑/围墙/沿街件/街角件）
│   └── AdditionalFactorData_SO.cs  # [MODIFY] 新增 LandmarkPrefabs / LandmarkGap / LandmarkPerBlock / Setback / StreetBreakChance / StreetSideSpacing / StreetSidePrefabs / StreetCornerPrefabs（全部沿用 [Foldout("区域", true)] 分组，附中文 [InspectorName] 与默认值）
└── 09Manager/Battle/
    ├── RegionGrid.cs               # [NEW] 街段掩码路网：StreetX/StreetZ、SegX[i,s]/SegZ[k,t]、Cols/Rows、BlockRect、JunctionArms、HasSegX/HasSegZ；只存数据与几何换算，不持有 Transform
    ├── RegionLayoutContext.cs      # [MODIFY] StreetX/StreetZ 换成 Grid；新增 Occ/OccW/OccD/OccOriginX/OccOriginZ 供 roads/props/buildings 共享；OnBuildingPlaced 增加 yaw 参数
    ├── RegionController.cs         # [MODIFY] PlanLayout 产出 RegionGrid（随机块宽 + 段掩码 + 连通修正）；BuildLayout 建 occ；FillRoads 重写为按段铺 + 按臂选表；新增 FillStreetProps；FillBuildings 重写为街区/打乱/三轮/退让/4 向旋转；RegisterBuilding 传每栋 yaw
    └── RegionPreview.cs            # [MODIFY] 同步 Grid 与 ctx 新字段；RecordFootprint 接收 yaw；CollectParts/AddParts 纳入沿街与街角表；PartKind 增加街景类与配色
Assets/Resources/GameData/AdditionalFactor/
├── AF_City.asset                   # [MODIFY] 两条 AllowNeighbor: 0 的 20×20 条目迁入 LandmarkPrefabs；清理残留 AllowNeighbor 行
└── AF_Town.asset                   # [MODIFY] 同上
```

## Key Code Structures
```csharp
// RegionGrid：街段掩码路网（世界本地坐标以区域中心为原点）
public sealed class RegionGrid
{
    public List<float> StreetX;          // 纵街中心线本地 X（升序）
    public List<float> StreetZ;          // 横街中心线本地 Z（升序）
    public bool[,] SegX;                 // [纵街 i, 间隔 s]：s=0(-hd→Z0)、s=k(Zk-1→Zk)、s=末(Zlast→+hd)
    public bool[,] SegZ;                 // [横街 k, 间隔 t]：t=0(-hw→X0)、t=i(Xi-1→Xi)、t=末(Xlast→+hw)
    public int Cols { get; }             // StreetX.Count + 1（街区列）
    public int Rows { get; }             // StreetZ.Count + 1（街区行）
    public Rect BlockRect(int col, int row);   // 街区矩形（已扣街宽/2）
    public int JunctionArms(int i, int k);     // bit0=N(+Z) bit1=E(+X) bit2=S(-Z) bit3=W(-X)
}

// PlanLayout：输出不变，仅街中心线换成 RegionGrid
public static void PlanLayout(AdditionalFactorData_SO cfg, float wallThickness, float targetW, float targetD,
    out float halfW, out float halfD, out float innerW, out float innerD, out RegionGrid grid);
```

## Implementation Notes
- `PlanLayout` 生成规则：环路段恒通；内部段以 `StreetBreakChance`(%) 断开；随机完对所有交口做一次修正，把 `JunctionArms` 为 1 臂的补成 2 臂直角（避免孤立死头）；每块街区单位数独立随机 `[max(1, m-1), m+2]`，保证每块 ≥ 1 unit；`innerW = Σ块宽 + nX*street`（外层"超界就缩放重规划"循环按返回值结算，改动安全）。
- `occ` 只标记**存在的街段**矩形（`streetHalf + Setback` 宽），不再逐格乘除街中心线；`BlockRect` 外的格子一律标占（含墙带与环路区）。
- 建筑落点必须把 `Value` 取整后按 yaw 交换宽深：`CanPlaceFootprint`、`Instantiate` 的 yaw、`OnBuildingPlaced` 的 halfSize、`RegionBuildingRegistry.Register` 的 yaw 四处必须同源，否则任务点清楼会用错角度。
- 补缝轮（第 3 轮）才允许"当前格放不下就标占"，前两轮只跳格不标占，否则补缝拿不到格子。
- `RegisterBuilding` 不再读静态 `_rotationDeg`；`RegionPreview.RecordFootprint` 直接用传入 yaw，不依赖 `transform.rotation`。
- 街景沿用 `YieldStep` 分帧；`FillStreetProps` 在 `Setback == 0` 或两张表都空时一条日志后 `yield break`。
- 日志沿用 `NetSyncLog.LoadLog("区域", ...)`，完成后补充"街段数/断街数/地标数/沿街件数"便于对比调参；不打印逐件日志。
- 改完用 `RegionPreview` 同种子对比前后占地图（蓝=建筑、绿=道路、黄=围墙），确认无压路压墙、L 形街区成形、无孤立死头。


## Agent Extensions
### Skill
- **bluedivers-unity**
  - Purpose: 按项目既有约定（命名、目录编号、程序集依赖、SO 数据定义、单行内联绘制）落实这批 C# 改动
  - Expected outcome: 新增/修改代码符合项目规范，不引入跨程序集反向依赖
- **data-editor**
  - Purpose: 确认 `RegionPrefabEntry` / `AdditionalFactorData_SO` 新增字段在数据编辑器右面板与 `[Singleline]` 内联行的呈现是否自动生效
  - Expected outcome: 确认无需改 `EditorOverride`/`DataTabModule`，或给出最小必要补充
### MCP
- **unityMCP**
  - Purpose: 改完后刷新资源并读取 Console 校验编译零错误；必要时用 `RegionPreview` 生成预览并截图对比
  - Expected outcome: 编译通过、预览能出图、占地 Gizmos 与街段一致
