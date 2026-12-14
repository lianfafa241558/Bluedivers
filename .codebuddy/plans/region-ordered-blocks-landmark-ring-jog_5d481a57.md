---
name: region-ordered-blocks-landmark-ring-jog
overview: 在已落地的"街段掩码路网"基础上再改三件事：①建筑改成沿街区临街边成排（I 形/L 形/U 形排列，行剖面统一）并用"建筑密度"控制总量；②地标放在街区中央，四周铺一圈环路并向街区外街道开 1~2 个接口；③纵向街按行错位（jog），用现有直路 + L 角件拼出阶梯状路网，进一步去棋盘味。
todos:
  - id: data-fields
    content: 给 AdditionalFactorData_SO 加 BuildingDensity、BlockLane、LandmarkRing、StreetJogChance 四个字段（中文名、Range、注释）
    status: completed
  - id: grid-jog
    content: 扩展 RegionGrid：逐段 X 表与错位、RowBoundaryX/SegXCenter/ArmsAtX、BlockBounds 逐行取 X 且无街段不内缩
    status: completed
    dependencies:
      - data-fields
  - id: roads-occ
    content: 适配 BuildOccCells 与 FillRoads：逐段取 X 铺路、交口按位置枚举、Crossings 与朝街判定同步
    status: completed
    dependencies:
      - grid-jog
  - id: landmark-ring
    content: 用 [skill:bluedivers-unity] 实现 FillLandmarks：地标居中、四边环路加四个 L 角件、1~2 条接街接口并写占用
    status: completed
    dependencies:
      - roads-occ
  - id: buildings-rows
    content: 重写 FillBuildings 为沿边成排（I/L/U/口、统一进深、拐角让位、按建筑密度停）并清理无效分支
    status: completed
    dependencies:
      - landmark-ring
  - id: data-verify
    content: 调 AF_City/AF_Town 数值、补预览日志，并用 [mcp:unityMCP] 编译、空跑与出图验证
    status: completed
    dependencies:
      - buildings-rows
---

## User Requirements
在上一轮"街段掩码路网"基础上继续改造区域生成，解决三点：地标没有环路、建筑又少又散、道路仍过于方正。

## Product Overview
同一座城区继续朝"灵活多样但有秩序"的方向调整：地标（祭坛/营地这类广场）被一圈道路围住并接进路网；建筑不再零散随机撒点，而是沿街区临街边成排（I 形/L 形/U 形/口字形），一条排的进深与朝向统一、立面连续，总量由密度控制后更稀；纵向街允许在横街处横向错位，用直路 + L 形拐角/三叉路口件拼出阶梯状路网；断开的街段两侧街区合并，不再留空带。街道条数整体变多，路网不再只有几条贯穿直街。

## Core Features
- 地标居中成广场：地标放在街区中央，四周留净空后铺一圈与街宽同宽的环路，四个转角用 L 角件；从环路向街区外街道开 1~2 条接口路，连成"广场环岛"；地标本体、环路与接口路段全部计入占用，常规建筑不会压上去。放不下不生成环，只记一条汇总日志。
- 建筑沿边成排：按街区四条边是否临街决定排列组合（1 边 = I 形单排，2 邻边 = L 形，3 边 = U 形，4 边 = 口字形）；每条排统一进深、只取同进深条目沿边紧排，拐角处先排先占、后排让开；临街排满后按内巷宽向内再排，直到达到建筑密度目标。
- 建筑密度可控：新增"建筑密度（占街区可用面积 %）"，越低楼越稀、院落与空地越多；总栋数仍受既有上限保护。
- 街区合并：街段断开处两侧街区合并为不规则大块，不再留下一条街宽的空带，也不再是一个个等大矩形。
- 纵向街错位：部分纵向街段在横街处横向错开一列，错位处由一小段横街连接、两端各成一个 L 形拐角/三叉口，形成阶梯状路网；错位概率可配，配 0 时退回纯直街。
- 街道更密：街区目标尺寸下调，街道条数明显增加，配合错位与合并消除棋盘感。
- 编辑器预览同步：同一套算法、同一随机种子仍能出图，预览日志补出错位街段数、合并街区数、地标环数与建筑密度实际值。


## Tech Stack
- Unity 2022.3.62f3 / URP 14.0.12 / C# 9，沿用现有程序集（`09Manager` 与 `04Data`），不新增程序集。
- 全部复用既有美术：`RoadPrefabs`、`CrossPrefabs`、`TJunctionPrefabs`、`RoadCornerPrefabs`（L 角件）、`WallPrefabs`、`LandmarkPrefabs`（`TownAlter`/`TownCampC`）。不引入斜向路面、不新增美术资源。
- 数据仍走 `AdditionalFactorData_SO` + `RegionPrefabEntry`（`[Singleline]` 内联绘制，新增字段无需改任何 Editor 代码）。

## Implementation Approach
把"纵向街错位"收敛为**借用相邻纵街的 X**：错位幅度固定为 1 个街区列，因此所有街段中心线坐标仍落在既有全局 X 切分列表上，路口开口、交口臂数、占用网格、街区矩形全部继续在轴对齐体系内精确计算，不需要折线/斜线支持，也不需要新美术。街区矩形改为**逐行取 X**，并让"街段不存在时不内缩"，`BlockBounds` 就自然产出断裂合并后的不规则大块。交口放置从"按 (纵街, 横街) 索引"改为**按位置枚举**，一套代码同时兼容错位与不错位。地标提前到独立步骤生成（先定地标 → 铺环路与接口 → 标记占用），建筑随后只填剩下的行。

关键决策与取舍：
- 错位幅度固定 1 列而非任意米数：避免引入"每街段独立 X 切分表"导致横街区间索引重写；视觉上已足够形成 L 形转向，且路口件朝向约定（贯通路沿本地 X、断头路从本地 -Z 接入）完全不变。
- 地标环路宽度复用 `StreetWidth`（用户已选），接口段直接从环路中心线铺到街区外街道中心线（路面平面重叠即可，视觉连续），避免再新增一类"接入路口"朝向约定。
- 环路不登记 `RegionBuildingRegistry`（任务点清楼只清地标与常规建筑，不清路面）。
- 建筑排版从"块内格子打乱 + 小件补缝"整体替换为"沿边成排 + 密度上限"；不再需要随机朝向分支，相关的 `Shuffle`/`SmallEntries`/`QuarterOf` 若失去调用点就删除，避免死代码。
- 删除"地标街区不排常规建筑"的旧设想：地标只占街区中央与环路带，环路之外仍按行排楼，符合参考图里"广场被建筑包围"的样子。

性能：占用网格仍是 1m（160m 城约 25600 格）；建筑排布从"每格遍历全表过滤候选"（约 2.5 万格 × 条目数）降为"按行推进"（每整排件数个候选判定），复杂度显著下降；错位只改一张坐标表，O(段数)；环路与接口按段铺，沿用 `YieldStep = 16` 分帧 `yield return null`；街景上限 `MaxStreetProps` 保留。

风险与回退：三项改动各有独立开关——`StreetJogChance = 0` 退回直街、`LandmarkRing = false` 只放地标不铺环、`BuildingDensity` 调高即回到更密；全部是数据可逆，不锁死代码路径。

## Implementation Notes
- `RegionGrid` 新增逐段 X 后，所有取 X 的地方必须走 `SegXCenter(i, s)` / `RowBoundaryX(index, row)`，禁止再直接读旧的全居 X（否则错位处占用与铺路不一致，会出现建筑压路面）。
- `BlockBounds` 改为：边界 X 取该行实际 X；仅当该边界上**真的有街段**时才内缩半个街宽。断裂合并后相邻街区矩形会重叠，靠占用网格防重复放置，不要在街区层面做"已处理"标记。
- 交口统一由位置枚举：先收集横街上所有"有纵街接入"的 X 并去重排序（错位会带来两个 X），再按位置算四臂放件；4 臂十字、3 臂三叉、2 臂直角拐角、无垂直路则不发生交口。
- 地标必须早于建筑：新步骤顺序为 围墙/入口 → 占用网格 → 铺路 → 地标与环路 → 街景 → 建筑；地标与环路写同一张 `Occ`。
- 一条建筑排的朝向由它贴的那条边决定，`FrontYawOffset` 只用于修正美术正面；一排内进深统一、沿边紧排（件间间隙靠 `Value` 自带的规划留白，不额外加 gap）。
- 日志沿用 `NetSyncLog.LoadLog("区域", ...)` 汇总一次：街数、断街段数、错位段数、地标环数、建筑数（含地标）、实际密度、耗时；不打印逐件日志。
- `PlanLayout` 签名保持不变（错位在 `RegionGrid` 内部完成），`RegionPreview` 只需补日志字段与分类配色，不改调用链。
- 编辑后按项目规范保证 UTF-8 BOM（新建文件尤其注意），运行时代码不得 `using UnityEditor`。

## Architecture Design
```mermaid
flowchart TD
    A[PlanLayout] --> B[RegionGrid: 街中心线 + 街段掩码 + 逐段错位X]
    B --> C[BuildLayout]
    C --> D[BuildBoundary 围墙/入口]
    C --> E[BuildOccCells 1m 占用]
    C --> F[FillRoads 逐段铺路 + 位置式交口]
    C --> G[FillLandmarks 地标居中选择 + 环路 + 接口]
    C --> H[FillStreetProps 沿街/街角街景]
    C --> I[FillBuildings 沿边成排 + 密度]
    I --> J[OnBuildingPlaced 登记带朝向占地]
    G --> J
```

## Directory Structure
```
Assets/Scripts/
├── 04Data/
│   └── AdditionalFactorData_SO.cs      # [MODIFY] 新增 BuildingDensity（占街区可用面积 %）、BlockLane（排间内巷米）、LandmarkRing（是否铺地标环路）、StreetJogChance（纵向街错位概率 %），全部带中文 InspectorName 与 Range，继承既有"区域"分组；注释写清各自的视觉效果与 0 值含义
└── 09Manager/Battle/
    ├── RegionGrid.cs                   # [MODIFY] 核心扩展：每段 X 表与错位；SegXCenter/RowBoundaryX/HasVerticalAtX/ArmsAtX/BoundaryIndexAt；BlockBounds 改逐行取 X 且"无街段不内缩"；新增 ApplyStreetJogs 与 JogCount；保持 SegX/SegZ 语义与 BreakSegments 的修复逻辑
    ├── RegionController.cs             # [MODIFY] BuildOccCells 用逐段 X；FillRoads 逐段铺 + 交口按位置枚举；CrossingsOf* 改按位置；StreetFacingYaw 适配；新增 FillLandmarks（地标居中 + 环路四边 + 四角 L 件 + 1~2 条接口）；重写 FillBuildings 为沿边成排（选边组合、统一进深、拐角让位、按密度停）；删除随之失效的 Shuffle/SmallEntries/TryPlaceBuilding 分支
    └── RegionPreview.cs                # [MODIFY] 日志补错位段数/合并街区数/地标环数/实际密度；PartKind 分类保持不变（环路走道路绿、地标走建筑蓝）
Assets/Resources/GameData/AdditionalFactor/
├── AF_City.asset                       # [MODIFY] BlockSize 512→约 90（街更密）、BuildingDensity 约 25、StreetJogChance 约 30、LandmarkRing 开；其余条目结构不动
└── AF_Town.asset                       # [MODIFY] BlockSize 80→约 60、BuildingDensity 约 35、StreetJogChance 约 20
```

## Key Code Structures
```csharp
// RegionGrid 新增/调整的核心查询（错位后一切取 X 都走这里）
public float SegXCenter(int i, int s);                 // 纵街 i 在行段 s 的实际 X
public float RowBoundaryX(int index, int row);         // 第 index 条纵向分界在该行的 X（0/Cols 为内圈边）
public bool HasVerticalAtX(float x, int rowSegment);   // 该行段在 X 处是否有纵街（错位会换位置）
public int ArmsAtX(float x, int horizontalStreet);     // 位置式四臂（N/E/S/W 位掩码）
public void BlockBounds(int col, int row, out float xMin, out float xMax, out float zMin, out float zMax);
public int ApplyStreetJogs(System.Random rnd, int chancePercent);  // 返回实际错位段数
```


## Agent Extensions
### Skill
- **bluedivers-unity**
  - Purpose: 按项目既有约定（命名、目录编号、SO 字段定义、单行内联绘制、BOM 与注释风格）落实这批 C# 改动
  - Expected outcome: 新增/修改代码符合规范，不引入跨程序集反向依赖，不产生死代码
- **unity-mcp**
  - Purpose: 通过 Unity 桥完成刷新编译、读 Console 校验零错误，并用 execute_code 做一次性空跑验证
  - Expected outcome: 编译干净；空跑结果可量化（建筑不重叠/不越界、朝向正交、地标环数与错位段数大于 0）

### MCP
- **unityMCP**
  - Purpose: 设置活动实例（实时 ID 以 instances 资源为准）、refresh_unity 编译、read_console 取错误、execute_code 跑 dummy 预制体空跑、必要时用 RegionPreview 出图对比
  - Expected outcome: 零 error；空跑输出"建筑数/地标环数/错位段数/重叠 0/越界 0"；预览可正常生成
