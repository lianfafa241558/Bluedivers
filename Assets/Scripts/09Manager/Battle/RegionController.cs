using System.Collections;
using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.Data;
using FPSGame.GameContract;
using FPSGame.Gameplay;
using FPSGame.MapUtils;
using FPSGame.Utils;
using UnityEngine;

namespace FPSGame.Managers
{
    /// <summary>
    /// 区域生成控制器：在地图可玩矩形内挑一处空地，生成带随机 Y 旋转、地面压平的矩形城镇，并登记建筑占地圆。
    /// </summary>
    [AddComponentMenu("地图/区域生成")]
    public partial class RegionController : MonoBehaviour
    {
        /// <summary>围墙最小厚度（米）：配置的墙厚小于此值时按此值兜底。</summary>
        private const float MinWallThickness = 5f;
        /// <summary>围墙分段模数下限（米）：模数取首个可用围墙的长度，过短时按此兜底；无围墙时默认模数即它。</summary>
        private const float MinModuleLength = 10f;
        /// <summary>区域外接盒与地形/可玩矩形边缘的最小留白（米），防止城镇越过边界与空气墙。</summary>
        private const float MapEdgeMargin = 5f;
        /// <summary>地形压平过渡带宽度（米）：从围墙外表面再向外延伸此距离，逐渐过渡回原地形。</summary>
        private const float FlattenFeather = 40f;
        /// <summary>城市地面压平的最低世界高度（米）：区域铺满整图时跳过噪声生成，地形高度场可能全 0。</summary>
        private const float MinCityTerrainHeight = 10f;
        /// <summary>清地表植被时在旋转外接盒外额外扩出的余量（米），避免旋转矩形四角残留地表物。</summary>
        private const float ClearMargin = 2f;
        /// <summary>宏格边长（格）：区块模板宽/深各 +1 格共享路缘后必须是它的倍数（3 格 = 1 宏格）。</summary>
        private const int GridMacroCells = 3;
        /// <summary>道路预制体放置数量上限（性能兜底，防极端配置超量实例化）。</summary>
        private const int MaxRoadPieces = 8000;
        /// <summary>区域四边数（南北东西）：入口配额与各边占用表的固定维度。</summary>
        private const int MaxEntranceSides = 4;

        /// <summary>入口离围墙拐角的最大间隔槽数：边越长留得越多，最多留这么多槽。</summary>
        private const int EntranceCornerGap = 2;
        /// <summary>建筑栋数上限的下限：按面积折算出的上限低于此值时取它，保证小图建筑密度。</summary>
        private const int MinBuildings = 120;
        /// <summary>建筑栋数上限的上限：按面积折算出的上限高于此值时取它，防大地图生成耗时失控。</summary>
        private const int MaxBuildings = 4000;
        /// <summary>平均每栋建筑占用的区域面积（平方米）：区域面积除以它得到建筑栋数上限。</summary>
        private const float AreaPerBuilding = 120f;
        /// <summary>沿街件/街角件放置数量上限（性能兜底，防极端配置超量实例化）。</summary>
        private const int MaxStreetProps = 12000;
        /// <summary>加载期单帧分片预算（秒）：替代固定每 N 件 yield，避免极轻的实例每件都等一帧</summary>
        private const float FrameBudgetSeconds = 0.016f;
        /// <summary>选址候选点数量：在可玩矩形内随机采这么多候选中心，取地表最平坦的一处。</summary>
        private const int CandidateCount = 8;
        /// <summary>选址避开地图中心的余量（米）：区域外接盒覆盖地图中心外扩此范围时加罚，使其尽量不被选中。</summary>
        private const float CenterClearance = 40f;
        /// <summary>区域覆盖地图中心时加到评分上的惩罚值（远大于高度方差），被选中的概率极低。</summary>
        private const float CoverCenterPenalty = 1e6f;
        /// <summary>相邻区块本体之间只隔 1 格共享路缘；任务点相邻判定在 1 格长度之上留 0.5m 容差</summary>
        private const float BlockNeighborGapPadding = 0.5f;

        /// <summary>这些主任务不需要区域（所有区域通用），把枚举填进这里即可，例如 <c>MissionEnum.Annihilation</c>。</summary>
        private static readonly MissionEnum[] ExcludedMainMissions = new MissionEnum[] { MissionEnum.Defend, MissionEnum.Eradicate };

        private static Vector2 _center;
        private static float _rotationDeg;
        private static Vector2 _halfSize;
        private static float _wallThickness;
        private static bool _hasRegion;
        private static int _maxInnerMissionSize;
        /// <summary>本局生效的单格边长（米）：初始化解析配置时写入，供静态判定方法使用。</summary>
        private static float _cellSize = AdditionalFactorData_SO.DefaultGridCellSize;

        /// <summary>已落位区块（建筑模板）的世界 XZ 中心与占地尺寸（米，宽×深）：城内任务点吸附到区块中央。</summary>
        private static readonly List<Vector2> _blockCenters = new();
        private static readonly List<Vector2> _blockSizes = new();
        /// <summary>已被城内任务点占用的区块（与 _blockCenters 同下标）；_occupiedBlockIndices 仅供相邻过滤快速遍历。</summary>
        private static readonly List<bool> _blockOccupied = new();
        private static readonly List<int> _occupiedBlockIndices = new();

        private MapRoot _mapRoot;
        private int _buildingCount;
        private RegionLayoutContext _layoutCtx;
        private bool _fillStarted;
        private bool _fillCompleted;
        private System.Diagnostics.Stopwatch _sw;

        /// <summary>区域骨架是否已就绪（格阵/区块/围墙已完成，任务点可开始落位；无区域配置也会置 true）。</summary>
        public bool IsInitialized { get; private set; }

        /// <summary>区域生成根节点（"Region"）：供加载完成后的静态景物合批遍历；本局不生成区域时为 null。</summary>
        public Transform RegionRoot => _layoutCtx != null ? _layoutCtx.Root : null;

        /// <summary>用数据生成模式的地图根启动区域生成：只生成骨架，视觉填充由 <see cref="StartFillCity"/> 延后推进。</summary>
        public void Init(MapRoot mapRoot)
        {
            _mapRoot = mapRoot;
            _center = default;
            _rotationDeg = 0f;
            _halfSize = default;
            _wallThickness = 0f;
            _hasRegion = false;
            _maxInnerMissionSize = 0;
            _cellSize = AdditionalFactorData_SO.DefaultGridCellSize;
            _buildingCount = 0;
            _layoutCtx = null;
            _fillStarted = false;
            _fillCompleted = false;
            _sw = System.Diagnostics.Stopwatch.StartNew();
            _blockCenters.Clear();
            _blockSizes.Clear();
            _blockOccupied.Clear();
            _occupiedBlockIndices.Clear();
            TerrainUtils.ClearReservedRects();
            IsInitialized = false;
            RegionBuildingRegistry.Clear();
            RegionBuildingRegistry.BeginDeferredClears();
            StartCoroutine(InitializeAsync());
        }

        /// <summary>骨架完成后启动城市视觉填充（道路/地标/沿街件/建筑/地形 alpha）；任务点生成可与它并行推进。</summary>
        public void StartFillCity()
        {
            if (_fillStarted) return;
            _fillStarted = true;
            if (_layoutCtx == null)
            {
                _fillCompleted = true;
                RegionBuildingRegistry.EndDeferredClears();
                return;
            }

            StartCoroutine(FillCityAsync(_layoutCtx));
        }

        /// <summary>等待城市视觉填充结束（本局不生成区域时立即通过）。</summary>
        public IEnumerator WaitForFillComplete()
        {
            while (!_fillCompleted) yield return null;
        }

        /// <summary>等待区域初始化结束。</summary>
        public IEnumerator WaitForInitialization()
        {
            while (!IsInitialized) yield return null;
        }

        private IEnumerator InitializeAsync()
        {
            System.Diagnostics.Stopwatch sw = _sw ?? (_sw = System.Diagnostics.Stopwatch.StartNew());
            int nW = 0, nD = 0;
            bool skeletonReady = false;

            try
            {
                MapRoot mapRoot = _mapRoot;
                var task = TaskManager.Instance != null ? TaskManager.Instance.nowTask : null;
                if (mapRoot == null || task == null || task.mapCfg == null)
                {
                    Debug.LogWarning("[区域] 缺少地图配置，跳过");
                    yield break;
                }

                // 先看本局任务点自带的因素（TaskCfg 已含"点自带 + 图级派发"，与 WaveManager 同源），
                // 再补查图级列表（区域因素被派到别的任务点时也能生效）。
                AdditionalFactorData_SO cfg = FindRegionConfig(task.taskCfg.additionalFactors)
                    ?? FindRegionConfig(task.mapCfg.additionalFactors);
                if (cfg == null)
                {
                    Debug.LogWarning($"[区域] 未找到可用区域配置：{task.mapCfg.AreaName} 任务点 #{task.mapPoint} "
                        + $"自带因素 {task.taskCfg.additionalFactors?.Length ?? 0} 个、图级因素 {task.mapCfg.additionalFactors?.Count ?? 0} 个"
                        + "（要求对应附加因素资产填了占地面积百分比，且围墙/建筑预制体至少填一份）");
                    yield break;
                }

                _maxInnerMissionSize = cfg.MaxInnerMissionSize;
                _cellSize = ResolveCellSize(cfg);

                // 主任务命中"不需要区域"的静态名单 ⇒ 本局不生成区域
                if (IsExcludedMainMission(task.taskCfg.main))
                {
                    NetSyncLog.LoadLog("区域", $"主任务 {task.taskCfg.main} 在排除名单内，跳过区域");
                    yield break;
                }

                var rnd = SeedUtil.NewStream(TaskState.Seed, SeedStream.Region) ?? BattleManager.Instance.BattleRandom;

                // 围墙与建筑各自可选：缺围墙 ⇒ 只铺街道+建筑；缺建筑 ⇒ 只铺围墙。都为空的配置在选型时已被排除。
                // 模数取列表第一份可用的长度（排布吸附用）；墙带厚度取全部围墙里最厚的，避免薄墙段留缝
                ResolveWallMetrics(cfg, out GameObject wallPrefab, out float moduleL, out float wallThickness);
                _wallThickness = wallThickness;

                BoundsInt rect = mapRoot.rect;
                Vector3 terrainSize = mapRoot.terrain != null ? mapRoot.terrain.terrainData.size : Vector3.zero;
                if (rect.size.x <= 0 || rect.size.z <= 0 || terrainSize.x <= 0f || terrainSize.z <= 0f)
                {
                    Debug.LogWarning("[区域] 地图可玩矩形/地形尺寸无效，跳过");
                    yield break;
                }

                // 面积按**整块 terrain** 算：100% = 整个地形都是区域（此时放弃随机旋转，否则转完必然出界）
                bool fullTerrain = cfg.AreaPercent >= 100;
                float mapArea = terrainSize.x * terrainSize.z;
                float area = mapArea * cfg.AreaPercent / 100f;
                float aspect = terrainSize.x / terrainSize.z;
                // 保底边长：按面积算出的宽/深不足 MinSize 时撑到 MinSize（小图也不至于缩成一个院子）
                float minSize = Mathf.Max(0, cfg.MinSize);
                float areaW = Mathf.Sqrt(area * aspect);
                float areaD = Mathf.Sqrt(area / aspect);
                float w0 = Mathf.Max(areaW, minSize);
                float d0 = Mathf.Max(areaD, minSize);
                nW = Mathf.Max(2, Mathf.RoundToInt(w0 / moduleL));
                nD = Mathf.Max(2, Mathf.RoundToInt(d0 / moduleL));
                _rotationDeg = fullTerrain ? 0 : rnd.Next(0, 360);

                float cos = Mathf.Abs(Mathf.Cos(_rotationDeg * Mathf.Deg2Rad));
                float sin = Mathf.Abs(Mathf.Sin(_rotationDeg * Mathf.Deg2Rad));
                float halfX = (nW * moduleL * cos + nD * moduleL * sin) * 0.5f;
                float halfZ = (nW * moduleL * sin + nD * moduleL * cos) * 0.5f;
                // 铺满整块地形时收敛到 terrain 边界，否则收敛到可玩矩形内（城市必须落在空气墙以内）
                float limitX = (fullTerrain ? terrainSize.x : rect.size.x) * 0.5f - MapEdgeMargin;
                float limitZ = (fullTerrain ? terrainSize.z : rect.size.z) * 0.5f - MapEdgeMargin;

                // 最小边长由 MinSize 决定且已超过地图可玩矩形 ⇒ 保持完整尺寸不再缩小：
                // 中心点允许移到地图外，超出地形的部分不生成（裁剪），并平移中心让可玩矩形内实际覆盖 = 占地面积百分比
                float capX = limitX * 2f;
                float capZ = limitZ * 2f;
                bool minDriven = w0 > areaW + 0.01f || d0 > areaD + 0.01f;
                bool overflowMap = minDriven && (minSize > capX || minSize > capZ);

                if (!overflowMap)
                {
                    while ((halfX > limitX || halfZ > limitZ) && (nW > 2 || nD > 2))
                    {
                        float exceedX = halfX - limitX;
                        float exceedZ = halfZ - limitZ;
                        if (exceedX >= exceedZ && nW > 2) --nW;
                        else if (nD > 2) --nD;
                        else if (nW > 2) --nW;

                        halfX = (nW * moduleL * cos + nD * moduleL * sin) * 0.5f;
                        halfZ = (nW * moduleL * sin + nD * moduleL * cos) * 0.5f;
                    }
                }

                // 强制把区域外框扩展到能被 10m 宏格拼图完整铺满的尺寸（越界模式同样扩，保证格阵与围墙对齐）
                float regW = nW * moduleL, regD = nD * moduleL;
                if (TryGetExpandedExtents(regW, regD, wallThickness, cfg, out float needW, out float needD))
                {
                    float newHalfX = (needW * cos + needD * sin) * 0.5f;
                    float newHalfZ = (needW * sin + needD * cos) * 0.5f;
                    if (overflowMap || (newHalfX <= limitX && newHalfZ <= limitZ))
                    {
                        regW = needW;
                        regD = needD;
                        halfX = newHalfX;
                        halfZ = newHalfZ;
                        nW = Mathf.Max(2, Mathf.RoundToInt(regW / moduleL));
                        nD = Mathf.Max(2, Mathf.RoundToInt(regD / moduleL));
                    }
                }

                _halfSize = new Vector2(regW * 0.5f, regD * 0.5f);
                Vector3 terrainPos = mapRoot.terrain.transform.position;
                if (overflowMap)
                {
                    // 覆盖面积按**可玩矩形**算（与 AreaPercent 注释口径一致）：留出区域外可玩空地给野外任务点，
                    // 不能按地形面积算，否则地形边条/四角被截掉的部分会把可玩区几乎全盖住
                    Vector2 rectCenter = new(rect.center.x, rect.center.z);
                    Vector2 rectHalf = new(rect.size.x * 0.5f, rect.size.z * 0.5f);
                    float targetArea = rect.size.x * rect.size.z * Mathf.Clamp(cfg.AreaPercent, 0, 100) / 100f;
                    _center = PickOverflowCenter(rnd, rectCenter, _halfSize.x, _halfSize.y, _rotationDeg,
                        rectHalf, targetArea);
                }
                else
                {
                    _center = PickCenter(rnd, rect, halfX, halfZ);
                }

                long tPick = sw.ElapsedMilliseconds;

                // 可建区 = 围墙内表面以内（格阵边界那一圈路格自带外环）
                float hw = _halfSize.x - _wallThickness;
                float hd = _halfSize.y - _wallThickness;
                if (hw <= 0f || hd <= 0f)
                {
                    Debug.LogWarning($"[区域] 可建区为空：半宽 {_halfSize.x:F0} / 半深 {_halfSize.y:F0} 减去墙厚 "
                        + $"{_wallThickness:F1} 后没有剩余空间");
                    yield break;
                }

                // 按区域本地的旋转矩形清地表物（中心外移时可跟随中心，不会按外接盒把整张地图的树清光）
                TerrainClearer.ClearInRectXZ(
                    new Vector3(_center.x, rect.center.y, _center.y),
                    new Vector2(_halfSize.x + ClearMargin, _halfSize.y + ClearMargin),
                    _rotationDeg, TerrainClearTarget.All);
                TerrainClearer.Flush();
                long tClear = sw.ElapsedMilliseconds;

                // 压平到区域**平均**高度，而不是采样中心点高度——中心落在山包上会把整块城抬成爬不上去的台地；
                // 下限 10m：区域铺满整图时会跳过噪声生成，地形高度场保持全 0，不兜底就会把城压到 0 米
                Vector2 innerInner = new(_halfSize.x + _wallThickness, _halfSize.y + _wallThickness);
                float flatHeight;
                if (overflowMap)
                {
                    // 越界模式：中心点可能在地图外，平均高度与压平都以地形内实际覆盖区域为准
                    float targetHeight = SampleMeanHeightInTerrain(_center, _halfSize.x, _halfSize.y, _rotationDeg,
                        mapRoot.terrain);
                    if (targetHeight < MinCityTerrainHeight) targetHeight = MinCityTerrainHeight;
                    yield return FlattenTerrainInRegion(mapRoot.terrain, _center, innerInner, FlattenFeather,
                        _rotationDeg, targetHeight);
                    flatHeight = targetHeight;
                }
                else
                {
                    float centerY = TerrainUtils.WSToHeight(_center);
                    float targetHeight = SampleMeanHeight(_center);
                    if (targetHeight < MinCityTerrainHeight) targetHeight = MinCityTerrainHeight;
                    Vector2 outer = innerInner + new Vector2(FlattenFeather, FlattenFeather);
                    // 只压高度不重算 alpha：过渡带保留原地表纹理，否则按压平后的高度/坡度重算会在城外刷出一圈深色纹理
                    yield return TerrainUtils.ModifyHeightMapRect(
                        new Vector3(_center.x, centerY, _center.y), innerInner, outer, centerY - targetHeight, _rotationDeg, true, true, 0f, 0f, false);
                    // 压平后在区域中心采样一次即可代表全城高度，缓存进 ctx 省掉逐件地形采样
                    flatHeight = TerrainUtils.WSToHeight(_center);
                }
                long tFlat = sw.ElapsedMilliseconds;

                GameObject rootGo = new("Region");
                rootGo.transform.SetParent(mapRoot.transform);
                rootGo.transform.position = new Vector3(_center.x, flatHeight, _center.y);
                rootGo.transform.rotation = Quaternion.Euler(0f, _rotationDeg, 0f);

                // 布局上下文：运行时与编辑器预览共用同一套排布算法
                RegionLayoutContext ctx = new()
                {
                    Cfg = cfg,
                    Root = rootGo.transform,
                    Rnd = rnd,
                    HalfW = _halfSize.x,
                    HalfD = _halfSize.y,
                    WallThickness = _wallThickness,
                    ModuleL = moduleL,
                    NW = nW,
                    ND = nD,
                    RotationDeg = _rotationDeg,
                    WallPrefab = wallPrefab,
                    FixedHeight = flatHeight,
                    OnBuildingPlaced = RegisterBuilding,
                    // 地形边界外不生成任何部件（越界模式中心外移后由裁剪截断）
                    HasClipRect = true,
                    ClipMin = new Vector2(terrainPos.x, terrainPos.z),
                    ClipMax = new Vector2(terrainPos.x + terrainSize.x, terrainPos.z + terrainSize.z),
                };

                // 骨架阶段只铺围墙 + 格阵模板 + 1m 占位，不实例化道路/建筑
                yield return BuildRegionSkeleton(ctx);

                // 区块中心转世界 XZ（城内任务点吸附用）；占地尺寸同步保留；地形外的区块不参与吸附
                _blockCenters.Clear();
                _blockSizes.Clear();
                _blockOccupied.Clear();
                _occupiedBlockIndices.Clear();
                if (ctx.BlockCenters != null)
                {
                    for (int i = 0; i < ctx.BlockCenters.Count; i++)
                    {
                        Vector2 local = ctx.BlockCenters[i];
                        Vector3 world = rootGo.transform.TransformPoint(new Vector3(local.x, 0f, local.y));
                        if (world.x < ctx.ClipMin.x || world.x > ctx.ClipMax.x
                            || world.z < ctx.ClipMin.y || world.z > ctx.ClipMax.y) continue;
                        _blockCenters.Add(new Vector2(world.x, world.z));
                        _blockSizes.Add(ctx.BlockSizes != null && i < ctx.BlockSizes.Count
                            ? ctx.BlockSizes[i]
                            : Vector2.zero);
                        _blockOccupied.Add(false);
                    }
                }

                _hasRegion = true;
                // 同时向共享薄数据登记区域矩形：拦截火车等下层系统规划道路时避开城区
                TerrainUtils.AddReservedRect(_center, _halfSize, _rotationDeg);
                _layoutCtx = ctx;
                skeletonReady = true;

                long tSkeleton = sw.ElapsedMilliseconds;
                NetSyncLog.LoadLog("区域", $"[计时] 选点 {tPick}ms、清地表 {tClear - tPick}ms、压平 {tFlat - tClear}ms、"
                    + $"骨架 {tSkeleton - tFlat}ms（围墙/模板/占位）");
                NetSyncLog.LoadLog("区域", $"骨架就绪：格阵 {ctx.GridW}×{ctx.GridD}、区块中心 {_blockCenters.Count} 个、"
                    + $"地标块×{(ctx.LandmarkBlocks != null ? ctx.LandmarkBlocks.Count : 0)}、旋转 {_rotationDeg}°、"
                    + $"中心 ({_center.x:F0}, {_center.y:F0})、{(overflowMap ? "越界截断" : "地图内")}、耗时 {tSkeleton} ms");
            }
            finally
            {
                IsInitialized = true;
                if (!skeletonReady)
                {
                    _fillCompleted = true;
                    RegionBuildingRegistry.EndDeferredClears();
                }
            }
        }

        /// <summary>视觉填充（道路/地标/沿街件/建筑/地形 alpha）：骨架就绪后由 <see cref="StartFillCity"/> 推进。</summary>
        private IEnumerator FillCityAsync(RegionLayoutContext ctx)
        {
            try
            {
                yield return FillRegion(ctx);
                _buildingCount = ctx.BuildingCount;

                long tAlphaStart = ElapsedMs();
                if (_mapRoot != null && _mapRoot.terrain != null)
                {
                    yield return PaintTerrainAlpha(ctx, _mapRoot.terrain);
                }
                long tAlpha = ElapsedMs() - tAlphaStart;

                LogLayoutSummary(ctx);
                string wallInfo = ctx.WallPrefab != null ? $"{ctx.NW}x{ctx.ND} 段围墙" : "无围墙";
                float innerW = _halfSize.x - _wallThickness;
                float innerD = _halfSize.y - _wallThickness;
                NetSyncLog.LoadLog("区域", $"生成完成：{wallInfo}、{_buildingCount} 栋、旋转 {_rotationDeg}°、"
                    + $"中心 ({_center.x:F0}, {_center.y:F0})、墙厚 {_wallThickness:F1}、街宽 {ctx.Cfg.StreetWidth}、"
                    + $"可建区半长 ({innerW:F0}, {innerD:F0})、区域内任务点上限 {_maxInnerMissionSize}、"
                    + $"[计时] alpha {tAlpha}ms、总耗时 {ElapsedMs()} ms");
            }
            finally
            {
                _fillCompleted = true;
                RegionBuildingRegistry.EndDeferredClears();
            }
        }

        private long ElapsedMs()
        {
            if (_sw == null) _sw = System.Diagnostics.Stopwatch.StartNew();
            return _sw.ElapsedMilliseconds;
        }

        /// <summary>只做布局（骨架 + 填充）：不选点、不压平，编辑器预览用；运行时拆成 <see cref="BuildRegionSkeleton"/> / <see cref="FillCityAsync"/> 两段推进。</summary>
        public static IEnumerator BuildLayout(RegionLayoutContext ctx)
        {
            yield return BuildRegionSkeleton(ctx);
            if (ctx.TileCells == null) yield break;

            yield return FillRegion(ctx);
            LogLayoutSummary(ctx);
        }

        /// <summary>骨架阶段：围墙 + 宏格模板拼图（格阵/地标块/区块中心） + 1m 占用网格；不实例化建筑与道路。</summary>
        private static IEnumerator BuildRegionSkeleton(RegionLayoutContext ctx)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            if (cfg == null) yield break;

            // 可建区 = 围墙内表面以内（格阵边界那一圈路格自带外环）
            float hw = ctx.HalfW - ctx.WallThickness;
            float hd = ctx.HalfD - ctx.WallThickness;
            if (hw <= 0f || hd <= 0f)
            {
                Debug.LogWarning($"[区域] 可建区为空：半宽 {ctx.HalfW:F0} / 半深 {ctx.HalfD:F0} 减去墙厚 "
                    + $"{ctx.WallThickness:F1} 后没有剩余空间");
                yield break;
            }

            if (ctx.WallPrefab != null && ctx.NW > 0 && ctx.ND > 0) yield return BuildBoundary(ctx);

            // 顺序固定：模板拼图定格阵（路格/建筑格/地标块）→ 1m 占位 → 铺路 → 放地标 → 沿街件 → 填建筑
            BuildTilingGrid(ctx, hw, hd);
            BuildOccCells(ctx, hw, hd);
        }

        /// <summary>填充阶段：铺路 → 放地标 → 沿街件 → 填建筑；带阶段计时日志。</summary>
        private static IEnumerator FillRegion(RegionLayoutContext ctx)
        {
            float hw = ctx.HalfW - ctx.WallThickness;
            float hd = ctx.HalfD - ctx.WallThickness;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            yield return FillRoads(ctx);
            long tRoad = sw.ElapsedMilliseconds;
            yield return FillLandmarks(ctx);
            long tLandmark = sw.ElapsedMilliseconds;
            yield return FillStreetProps(ctx);
            long tStreet = sw.ElapsedMilliseconds;
            yield return FillBuildings(ctx, hw, hd);
            long tBuilding = sw.ElapsedMilliseconds;
            NetSyncLog.LoadLog("区域", $"[计时] 道路 {tRoad}ms、地标 {tLandmark - tRoad}ms、"
                + $"沿街件 {tStreet - tLandmark}ms、建筑 {tBuilding - tStreet}ms（合计 {tBuilding}ms）");
        }

        private static void LogLayoutSummary(RegionLayoutContext ctx)
        {
            float fill = ctx.BuildingCapacity > 0 ? ctx.BuildingArea * 100f / ctx.BuildingCapacity : 0f;
            float roadRatio = ctx.GridCellCount > 0 ? ctx.RoadCellCount * 100f / ctx.GridCellCount : 0f;
            NetSyncLog.LoadLog("区域", $"布局：格阵 {ctx.GridW}×{ctx.GridD}、"
                + $"模板 {FormatBlockTemplateSummary(ctx)} / "
                + $"地标块×{(ctx.LandmarkBlocks != null ? ctx.LandmarkBlocks.Count : 0)}、"
                + $"路格 {ctx.RoadCellCount}/{ctx.GridCellCount}（{roadRatio:F0}%）、"
                + $"建筑 {ctx.BuildingCount} 栋（地标 {ctx.LandmarkCount}）、沿街件 {ctx.StreetPropCount} 件、"
                + $"街区填充 {fill:F0}%（{ctx.BuildingArea}/{ctx.BuildingCapacity} 格）");
        }

        /// <summary>过滤出可用的预制体条目（有预制体、占地两项都为正）；表为空时返回空表。</summary>
        private static List<RegionPrefabEntry> ValidEntries(List<RegionPrefabEntry> table)
        {
            List<RegionPrefabEntry> entries = new();
            if (table == null) return entries;

            for (int i = 0; i < table.Count; i++)
            {
                RegionPrefabEntry entry = table[i];
                if (entry == null || entry.Key == null || entry.Value.x <= 0f || entry.Value.y <= 0f) continue;
                entries.Add(entry);
            }

            return entries;
        }

        /// <summary>部件落地回调：按实例实际朝向登记占地矩形（地标可带 90° 本地旋转）。</summary>
        private static void RegisterBuilding(GameObject instance, Vector2 worldXZ, Vector2 halfSize, bool requireFullCoverage)
        {
            float yaw = instance != null ? instance.transform.eulerAngles.y : _rotationDeg;
            RegionBuildingRegistry.Register(instance, worldXZ, halfSize, yaw, requireFullCoverage);
        }

        /// <summary>取配置的单格边长（米）：未配或非法（≤0）时按默认 10m。</summary>
        private static float ResolveCellSize(AdditionalFactorData_SO cfg)
        {
            return cfg != null && cfg.GridCellSize > 0 ? cfg.GridCellSize : AdditionalFactorData_SO.DefaultGridCellSize;
        }

        /// <summary>即将生成的部件是否已被待清除的任务点占位命中；命中时调用方跳过实例化（随机抽取已完成，布局不变）。</summary>
        private static bool ClearedByPendingMission(RegionLayoutContext ctx, Vector3 localPos, float localYawDeg,
            Vector2 localHalfSize, bool requireFullCoverage)
        {
            if (!RegionBuildingRegistry.HasPendingClears) return false;
            Vector3 worldPos = ctx.Root.TransformPoint(localPos);
            return RegionBuildingRegistry.WouldClear(new Vector2(worldPos.x, worldPos.z), localHalfSize,
                ctx.RotationDeg + localYawDeg, requireFullCoverage);
        }

        /// <summary>把已实例化的道路/沿街件按实际世界位置与朝向登记到占地表；预览未注入回调时为空操作。
        /// 这类窄条部件只有被任务点圆完全覆盖才清除，靠近边缘的保留。</summary>
        /// <param name="requireFullCoverage">true = 只有被任务点圆完全覆盖才清除</param>
        private static void NotifyPartPlaced(RegionLayoutContext ctx, GameObject instance, Vector2 localHalfSize,
            bool requireFullCoverage = true)
        {
            if (instance == null || ctx.OnBuildingPlaced == null) return;
            Vector3 p = instance.transform.position;
            ctx.OnBuildingPlaced(instance, new Vector2(p.x, p.z), localHalfSize, requireFullCoverage);
        }

        /// <summary>部件占地（区域本地坐标 + 本地朝向）是否完整落在地形裁剪范围内；未启用裁剪（编辑器预览）恒 true。</summary>
        private static bool InTerrainClip(RegionLayoutContext ctx, Vector3 localPos, float localYawDeg, Vector2 localHalfSize)
        {
            if (!ctx.HasClipRect) return true;
            Vector3 world = ctx.Root.TransformPoint(localPos);
            return ctx.IsInsideClip(new Vector2(world.x, world.z), localHalfSize, ctx.RotationDeg + localYawDeg);
        }

        /// <summary>创建单个区域部件：世界坐标取样高度，世界旋转 = 区域旋转 + 本地 yaw。</summary>
        private static GameObject InstantiatePart(RegionLayoutContext ctx, GameObject prefab, Vector3 localPos,
            float localYawDeg, Vector3 localScale)
        {
            Vector3 worldPos = ctx.Root.TransformPoint(localPos);
            // 地形高度只决定贴地基准，localPos.y 作为相对根节点的高度偏移保留
            worldPos.y = ctx.SampleHeightAt(new Vector2(worldPos.x, worldPos.z)) + localPos.y;
            GameObject instance = Instantiate(prefab, worldPos,
                Quaternion.Euler(0f, ctx.RotationDeg + localYawDeg, 0f), ctx.Root);
            Vector3 prefabScale = instance.transform.localScale;
            instance.transform.localScale = new Vector3(
                prefabScale.x * localScale.x, prefabScale.y * localScale.y, prefabScale.z * localScale.z);
            return instance;
        }

        /// <summary>footprint（外加 <paramref name="pad"/> 圈空位）是否整块空闲且在网格内。</summary>
        private static bool CanPlaceFootprint(bool[,] occ, int startX, int startZ, int fw, int fd, bool keepMargin)
        {
            int pad = keepMargin ? 1 : 0;
            int gx = occ.GetLength(0), gz = occ.GetLength(1);

            for (int x = startX - pad; x < startX + fw + pad; x++)
            {
                if (x < 0 || x >= gx) return false;

                for (int z = startZ - pad; z < startZ + fd + pad; z++)
                {
                    if (z < 0 || z >= gz) return false;
                    if (occ[x, z]) return false;
                }
            }

            return true;
        }

        /// <summary>按 Weight 权重抽一个条目；权重全为 0 时退化成等概率。</summary>
        private static RegionPrefabEntry PickWeighted(List<RegionPrefabEntry> entries, System.Random rnd)
        {
            return entries[PickWeightedIndex(entries, rnd)];
        }

        private static int PickWeightedIndex(List<RegionPrefabEntry> entries, System.Random rnd)
        {
            int total = 0;
            for (int i = 0; i < entries.Count; i++) total += Mathf.Max(0, entries[i].Weight);
            if (total <= 0) return rnd.Next(entries.Count);

            int roll = rnd.Next(total);
            for (int i = 0; i < entries.Count; i++)
            {
                roll -= Mathf.Max(0, entries[i].Weight);
                if (roll < 0) return i;
            }

            return entries.Count - 1;
        }
    }
}
