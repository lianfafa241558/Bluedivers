---
name: region-dense-fill-and-landmark-ring-fix
overview: 把区域生成从"沿街一圈就停"改成"街区基本填满（约 90%）"，同时把街区目标缩到 50m、街宽降到 12m 让路网明显变密；并修掉 TownAlter 被当普通楼（44×20 长框、无环路）的问题，使地标稳定按 20×20 居中并被全街宽环路围住。
todos:
  - id: data-defaults
    content: 调整 AdditionalFactorData_SO 的 BuildingDensity 默认值与注释（填充率语义）
    status: completed
  - id: fill-buildings
    content: 重写 FillBuildings 逐边独立内缩逐圈填满，LayBand 加收尾护栏
    status: completed
    dependencies:
      - data-defaults
  - id: landmark-ring-fix
    content: 修 FillLandmarks：按 Setback 内缩、去掉 reserve 门槛，地标必带环路
    status: completed
    dependencies:
      - fill-buildings
  - id: assets-dense
    content: 改 AF_City/AF_Town 街区与街宽密度数值，校验建筑表已无 TownAlter
    status: completed
    dependencies:
      - landmark-ring-fix
  - id: verify-run
    content: 用 [mcp:unityMCP] 编译并空跑校验填充率/重叠/越界/广场数，补预览日志
    status: completed
    dependencies:
      - assets-dense
---

## User Requirements
在已完成"街段掩码 + 纵向街错位 + 地标环路 + 沿边成排"的区域生成基础上，修三个具体问题：

## Product Overview
同一座城区从"沿街一圈就停、中间大片空地"改成"街区基本填满、路网明显更密"，并让地标稳定呈现为"居中的 20×20 广场，四周被一圈全街宽道路围住"。

## Core Features
- **街区填满**：建筑从四边向内一圈圈排，排到占可用面积约 90% 为止，只剩内巷与放不下的碎角，不再出现整块街区中心空着。
- **排深自适应**：同一条排统一进深，四条边各自按自己上一圈的进深向内推进（不再用"四边最大进深"统一推进导致窄边后面留大缝）；连续放不下时该排收尾，避免一条排横跨半个街区乱跳。
- **路网加密**：城区街区目标尺寸从 90m 降到 50m，街宽从 14m 降到 12m，同等面积下纵横街条数约翻倍。
- **地标尺寸与归属**：TownAlter 只作地标，占地按正确 20×20；不再以 44×20 的形态被当普通楼沿街摆放，因此预览里不会再出现"40×20 长框 + 没有环路"。
- **广场必带环路**：地标只在"地标 + 净空 + 一圈全街宽环路"放得下的街区生成；放得下就一定有环路与四角 L 角件，放不下就不放地标（不再出现孤立无环的地标）。
- **广场与建筑共存**：街区缩到 50m 级后，广场占满该街区内部，环路外侧直接临城市街道；环外还放得下一圈楼的街区，建筑照常沿环路外侧排。
- **可验证**：同一随机种子下，预览日志显示街区块数、广场块数、常规建筑数、实际填充率与目标密度；空跑校验建筑之间 0 重叠、0 越界、朝向正交。


## Tech Stack
- Unity 2022.3.62f3 / URP 14.0.12 / C# 9，沿用现有程序集（`04Data`、`09Manager`），不新增程序集、不新增美术资源。
- 全部复用现有 `RoadPrefabs`、`CrossPrefabs`、`TJunctionPrefabs`、`RoadCornerPrefabs`、`WallPrefabs`、`LandmarkPrefabs`（`TownAlter` / `TownCampC`）。
- 数据仍走 `AdditionalFactorData_SO` + `RegionPrefabEntry`，只调字段值与默认值，无需改任何 Editor 代码。

## Implementation Approach
三个问题各有明确根因，逐条按根因修，不重写算法：

1. **空地**：`FillBuildings` 的 `quota = avail * BuildingDensity / 100`，而 `BuildingDensity` 当前只有 25；沿四边各排一圈 20m 深楼就超过配额 ⇒ 配额一到就停。修法是"提高填充率 + 让内圈能真正推进到中心"：
   - 资产把 `BuildingDensity` 提到 90（AF_Town 88）；
   - `FillBuildings` 把"统一 `inset`"改成**逐边独立 `sideInset[4]`**：每条边每圈只按自己上一排实际进深 + `BlockLane` 向内推进。原来用四边最大进深统一推进，窄排后面会一次跳过十几米空档，这是"排了一圈中间仍空"的第二个原因。
   - `LayBand` 增加"连续放不下超过 6m 就收尾"的护栏，避免一条排为找空位横跨半个街区、把排打散。
2. **40×20 长框 + 无环路**：`TownAlter`（guid `bbf97978…`）此前同时挂在 `BuildingPrefabs`（44×20）与 `LandmarkPrefabs`（20×20）。用户已删掉建筑表条目，执行时校验两份资产确实无此 guid；`LandmarkPrefabs` 保留 20×20。
3. **地标环路门槛过严**：`FillLandmarks` 里 `reserve = 2 × Max(MinBlockSize, minSpan)`（minSpan = 建筑表最小边长 10 ⇒ reserve 20），且 `BlockBounds` 未扣 `Setback`——但占用网格里临街 `Setback` 带已被标占，环带外侧 2m 会判定为"已占用"，导致**街区再大也可能铺不出环**。修法：
   - 先按"真有街段"的边内缩 `Setback`，再算街区中心与环带（与 `FillBuildings` 同一套判据，避免两套边界口径）；
   - 去掉 `reserve` 兜底门槛，只要求"地标 + 净空 + 一圈全街宽环路"放得下；放不下就 `continue` 不生成地标，保证"有地标必被环路围住"；
   - `LandmarkGap` 由 3 调到 2，使 50m 级街区里也有一批能放下广场。
4. **路网加密**：只改数值——AF_City `BlockSize 90 → 50`、`StreetWidth 14 → 12`；AF_Town `BlockSize 60 → 50`（街宽保持 10）。`PlanLayout` / `StreetCountFor` / `RandomBlockUnits` 的既有逻辑无需改动。

复杂度：街区数由约 36 涨到约 100；`FillBuildings` 仍是"按排推进"（每排件数个候选判定），`CountFree` 每街区一次，`LayBand` 每件一次 `IsRectFree`（命中即短路）。最坏约数千次矩形判定，单次 ≤ 20×20 格，配合 `YieldStep` 分帧可控。改动全部是数据可逆：`BuildingDensity` 调低即回到稀疏、`BlockSize` 调大即回到疏路、`LandmarkChance = 0` 即只排楼。

## Implementation Notes
- `FillBuildings` 里必须拆成两个标志：`hasStreet[]`（该边真有街段，用于决定是否缩 `Setback`）与 `bandSides[]`（该边是否排面；四边都没街的内芯街区兜底四面全排）。目前把两者混用一个数组，会把内芯街区也缩 `Setback`，白白少 4m。
- `LayBand` 的进深继续按预制体原值用，禁止 `Min(Value.y, normalLimit)` 截断——那会让 20m 深的楼塞进 8m 余带里压到路面/环路。只在 `Value.y <= normalLimit` 的条目里抽。
- `FillLandmarks` 与 `FillBuildings` 的 `Setback` 内缩必须一致，否则广场环带会被街占格挡住（`IsRectFree` 返回 false）→ 静默不出环。
- 建筑落地仍走 `ctx.OnBuildingPlaced` 登记带朝向半尺寸（`Vector2(Value.x/2, Value.y/2)` + 世界 yaw），预览 Gizmos 才会画成 20×20 正方形而不是长条。
- 日志沿用 `NetSyncLog.LoadLog("区域", …)` 与 `Debug.Log("[区域预览] …")`，只汇总一次：街区数、广场数、常规建筑数、实际填充率（`BuildingArea / BuildingCapacity`）与目标密度、错位段数、耗时；不打印逐件日志。
- 保持 UTF-8 with BOM；运行时程序集不得 `using UnityEditor`；改完用 Unity MCP 编译 + 编辑模式空跑校验（不打开 Play）。

## Architecture Design
```mermaid
flowchart TD
    A[PlanLayout: BlockSize 50 / 街宽 12] --> B[RegionGrid: 街段掩码 + 纵向错位]
    B --> C[BuildLayout]
    C --> D[BuildBoundary]
    C --> E[BuildOccCells]
    C --> F[FillRoads]
    C --> G[FillLandmarks: 缩 Setback + 地标居中 + 全街宽环路 + L 角件]
    C --> H[FillStreetProps]
    C --> I[FillBuildings: 逐边独立内缩 + 逐圈填到 90%]
    G --> J[OnBuildingPlaced 登记占地]
    I --> J
```

## Directory Structure
```
Assets/Scripts/
├── 04Data/
│   └── AdditionalFactorData_SO.cs       # [MODIFY] BuildingDensity 默认值 35→85 并改注释为"填充率：从四边向内逐圈排到该比例，90 = 基本填满，只剩内巷与碎角"；LandmarkGap 注释补充"广场要放下地标+净空+一圈全街宽环路"
└── 09Manager/Battle/
    ├── RegionController.cs              # [MODIFY] 三处：①FillBuildings 拆 hasStreet/bandSides、改逐边 sideInset[4] 推进、quota 用填充率、按排 yield 节流；②LayBand 加"连续失败 6m 收尾"护栏，进深仍用原值不截断；③FillLandmarks 先按真临街边内缩 Setback 再算中心/环带，删除 reserve 门槛，放不下环直接不放地标
    └── RegionPreview.cs                # [MODIFY] 日志补"街区 N 块 / 广场 M 块 / 常规建筑 K 栋"，实际填充率沿用 BuildingArea/BuildingCapacity
Assets/Resources/GameData/AdditionalFactor/
├── AF_City.asset                        # [MODIFY] BlockSize 90→50、StreetWidth 14→12、BuildingDensity 25→90、新增 LandmarkGap: 2；确认 BuildingPrefabs 无 TownAlter(bbf97978…)
└── AF_Town.asset                        # [MODIFY] BlockSize 60→50、BuildingDensity 35→88、新增 LandmarkGap: 2；同样确认建筑表无 TownAlter
```

## Key Code Structures
```csharp
// 逐边独立推进：每条边只按自己上一排的进深向内（不再用四边最大进深统一跳过窄排后的空档）
private static int LayBand(RegionLayoutContext ctx, List<RegionPrefabEntry> table, bool[,] occ,
    float originX, float originZ, float xMin, float xMax, float zMin, float zMax,
    int side, float inset, int quotaLeft, out float depth);

// FillBuildings 内圈推进（最多 6 圈，某圈四边都没放下即停）
for (int ring = 0; ring < 6 && used < quota && ctx.BuildingCount < maxBuildings; ring++)
{
    bool anyBand = false;
    for (int side = 0; side < 4; side++)
    {
        if (!bandSides[side]) continue;
        int got = LayBand(ctx, normals, occ, originX, originZ, xMin, xMax, zMin, zMax,
            side, sideInset[side], quota - used, out float depth);
        if (depth > 0f) { sideInset[side] += depth + lane; anyBand = true; }
        used += got;
    }
    if (!anyBand) break;
}
```



## Agent Extensions
### Skill
- **bluedivers-unity**
  - Purpose: 按项目既有约定（09Manager/04Data 目录、`[InspectorName]` 中文名、`NetSyncLog` 日志、BOM、注释写"做了什么"）落实这批 C# 与资产改动
  - Expected outcome: 改动不引入跨程序集反向依赖、不保留失效分支与死代码，命名与注释风格与既有代码一致
### MCP
- **unityMCP**
  - Purpose: 先 `set_active_instance` 钉到本工作区实例（实时 ID 取 `mcpforunity://instances`），`refresh_unity` 编译、`read_console` 取错误；再 `execute_code` 用同一套 `PlanLayout` + `BuildLayout` 在编辑模式空跑（临时根节点，跑完销毁），量化重叠/越界/朝向/广场数/填充率
  - Expected outcome: 编译 0 error；空跑输出"街区约 100 块、广场数 > 0 且全部带环、常规建筑显著多于上一轮 642 栋、实际填充率接近 90%、重叠 0/越界 0/非法朝向 0"

