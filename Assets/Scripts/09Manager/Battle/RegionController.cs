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
    public class RegionController : MonoBehaviour
    {
        private const float MinWallThickness = 0.5f;
        private const float MinModuleLength = 2f;
        private const float MapEdgeMargin = 5f;
        private const float FlattenFeather = 40f;
        /// <summary>城市地面压平的最低世界高度（米）：区域铺满整图时跳过噪声生成，地形高度场可能全 0。</summary>
        private const float MinCityTerrainHeight = 10f;
        private const float ClearMargin = 2f;
        private const float CellSize = AdditionalFactorData_SO.GridCellSize;
        private const int GridMacroCells = 3;
        private const int MaxRoadPieces = 8000;
        private const int MaxEntranceSides = 4;
        private const int MaxEntrances = 8;
        private const int EntranceCornerGap = 2;
        private const int MinBuildings = 120;
        private const int MaxBuildings = 4000;
        private const float AreaPerBuilding = 120f;
        private const int MaxStreetProps = 12000;
        /// <summary>加载期单帧分片预算（秒）：替代固定每 N 件 yield，避免极轻的实例每件都等一帧</summary>
        private const float FrameBudgetSeconds = 0.016f;
        private const int CandidateCount = 8;
        private const float CenterClearance = 40f;
        private const float CoverCenterPenalty = 1e6f;
        /// <summary>相邻区块本体之间只隔 1 格共享路缘（10m）；任务点相邻判定在此之上留 0.5m 容差</summary>
        private const float BlockNeighborGap = CellSize + 0.5f;

        /// <summary>这些主任务不需要区域（所有区域通用），把枚举填进这里即可，例如 <c>MissionEnum.Annihilation</c>。</summary>
        private static readonly MissionEnum[] ExcludedMainMissions = new MissionEnum[] { MissionEnum.Defend, MissionEnum.Eradicate };

        private static Vector2 _center;
        private static float _rotationDeg;
        private static Vector2 _halfSize;
        private static float _wallThickness;
        private static bool _hasRegion;
        private static int _maxInnerMissionSize;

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

        /// <summary>世界 XZ 点是否落在区域矩形内（<paramref name="margin"/> &gt; 0 时按外扩算）；本局没区域恒 false。</summary>
        public static bool Contains(Vector3 worldPos, float margin)
        {
            if (!_hasRegion) return false;

            WorldToLocalXZ(worldPos, out float lx, out float lz);
            return Mathf.Abs(lx) <= _halfSize.x + margin && Mathf.Abs(lz) <= _halfSize.y + margin;
        }

        /// <summary>任务点能否落在该位置：尺寸超过 <see cref="AdditionalFactorData_SO.MaxInnerMissionSize"/> 的只能整体落在区域外；
        /// 允许的小任务点可与区域相交，但必须完整落在围墙以内。城区落位优先按 <paramref name="footprint"/> 占地矩形判断，未提供时才按半径。</summary>
        public static bool AllowsMission(Vector2 pos, int size, Vector2Int footprint = default)
        {
            if (!_hasRegion) return true;

            Vector3 worldPos = new(pos.x, 0f, pos.y);
            float halfExtent = size;
            bool useFootprint = footprint.x > 0 && footprint.y > 0;
            if (useFootprint) halfExtent = Mathf.Max(footprint.x, footprint.y) * 0.5f;

            // 占地范围与区域外接盒不相交 ⇒ 落在区域外，照旧允许
            if (!Contains(worldPos, halfExtent)) return true;
            // 超大任务点不允许与区域相交
            if (halfExtent > _maxInnerMissionSize) return false;
            // 允许的小任务点必须整个占地都在围墙内表面以内（不得压墙）
            WorldToLocalXZ(worldPos, out float lx, out float lz);
            float hw = _halfSize.x - _wallThickness;
            float hd = _halfSize.y - _wallThickness;
            return Mathf.Abs(lx) + halfExtent <= hw && Mathf.Abs(lz) + halfExtent <= hd;
        }

        /// <summary>任务点候选落进区域矩形时，吸附到最近的、能容纳任务占地矩形的区块（建筑模板）中心；
        /// 区块尺寸需不小于任务占地（允许 90° 旋转匹配），例如 40×40 只能吸到 50×50 区块，不会压进 20×20 区块覆盖路面。
        /// <para>优先挑"未占用且不与已占区块相邻"的区块（尽量把城内任务点分散开）；没有这种区块时依次放宽为
        /// 只避开已占区块、最后退回旧规则（任意能容纳的最近区块）。</para></summary>
        public static bool TrySnapMissionToBlockCenter(Vector2 candidate, Vector2Int footprint, out Vector2 snapped)
        {
            // maxDistance < 0 = 不限制区块离 candidate 多远（旧行为）；带约束的重载见下方
            return TrySnapMissionToBlockCenter(candidate, footprint, out snapped, Vector2.zero, -1f);
        }

        /// <summary>带活动范围约束的区块吸附：候选区块中心必须在 <paramref name="allowedCenter"/> 起 <paramref name="maxDistance"/> 内；
        /// <paramref name="maxDistance"/> &lt; 0 表示不限制。</summary>
        public static bool TrySnapMissionToBlockCenter(Vector2 candidate, Vector2Int footprint, out Vector2 snapped,
            Vector2 allowedCenter, float maxDistance)
        {
            snapped = candidate;
            if (!_hasRegion || _blockCenters.Count == 0) return false;
            if (!Contains(new Vector3(candidate.x, 0f, candidate.y), 0f)) return false;

            bool requireFit = footprint.x > 0 && footprint.y > 0;
            // 0 = 未占用且不相邻；1 = 未占用（允许相邻）；2 = 旧规则兜底
            if (TryFindNearestBlock(candidate, footprint, requireFit, 0, out snapped, allowedCenter, maxDistance)) return true;
            if (TryFindNearestBlock(candidate, footprint, requireFit, 1, out snapped, allowedCenter, maxDistance)) return true;
            return TryFindNearestBlock(candidate, footprint, requireFit, 2, out snapped, allowedCenter, maxDistance);
        }

        private static bool TryFindNearestBlock(Vector2 candidate, Vector2Int footprint, bool requireFit, int mode,
            out Vector2 snapped, Vector2 allowedCenter, float maxDistance)
        {
            snapped = candidate;
            float bestSqr = float.MaxValue;
            bool found = false;
            float maxSqr = maxDistance >= 0f ? maxDistance * maxDistance : float.MaxValue;
            for (int i = 0; i < _blockCenters.Count; i++)
            {
                if (requireFit && !BlockFitsMission(i, footprint)) continue;
                if (mode <= 1 && IsBlockOccupied(i)) continue;
                if (mode == 0 && IsBlockAdjacentToOccupied(i)) continue;
                if (maxDistance >= 0f && (_blockCenters[i] - allowedCenter).sqrMagnitude > maxSqr) continue;
                float sqr = (_blockCenters[i] - candidate).sqrMagnitude;
                if (sqr >= bestSqr) continue;
                bestSqr = sqr;
                snapped = _blockCenters[i];
                found = true;
            }

            return found;
        }

        /// <summary>标记某世界 XZ 落点所在区块已被城内任务点占用（不在城内 / 路口等不落在区块内的点忽略）。</summary>
        public static void MarkBlockOccupied(Vector3 worldPos)
        {
            if (!_hasRegion || _blockCenters.Count == 0) return;
            int index = FindBlockIndexAt(worldPos);
            if (index < 0 || index >= _blockCenters.Count) return;
            if (index < _blockOccupied.Count)
            {
                if (_blockOccupied[index]) return;
                _blockOccupied[index] = true;
            }
            _occupiedBlockIndices.Add(index);
        }

        private static bool IsBlockOccupied(int index)
        {
            return index >= 0 && index < _blockOccupied.Count && _blockOccupied[index];
        }

        /// <summary>区块是否与任一已占区块相邻：区块本体之间只隔 1 格共享路缘，外扩这个间距后 AABB 相交即视为相邻（含斜对角）。</summary>
        private static bool IsBlockAdjacentToOccupied(int candidateIndex)
        {
            if (_occupiedBlockIndices.Count == 0) return false;
            if (candidateIndex < 0 || candidateIndex >= _blockCenters.Count) return false;
            Vector2 candidateLocal = GetBlockLocalCenter(candidateIndex);
            Vector2 candidateHalf = candidateIndex < _blockSizes.Count ? _blockSizes[candidateIndex] * 0.5f : Vector2.zero;

            for (int i = 0; i < _occupiedBlockIndices.Count; i++)
            {
                int occupiedIndex = _occupiedBlockIndices[i];
                if (occupiedIndex == candidateIndex || occupiedIndex < 0 || occupiedIndex >= _blockCenters.Count) continue;
                Vector2 occupiedLocal = GetBlockLocalCenter(occupiedIndex);
                Vector2 occupiedHalf = occupiedIndex < _blockSizes.Count ? _blockSizes[occupiedIndex] * 0.5f : Vector2.zero;
                if (Mathf.Abs(candidateLocal.x - occupiedLocal.x) <= candidateHalf.x + occupiedHalf.x + BlockNeighborGap
                    && Mathf.Abs(candidateLocal.y - occupiedLocal.y) <= candidateHalf.y + occupiedHalf.y + BlockNeighborGap)
                {
                    return true;
                }
            }

            return false;
        }

        private static Vector2 GetBlockLocalCenter(int index)
        {
            Vector2 world = _blockCenters[index];
            WorldToLocalXZ(new Vector3(world.x, 0f, world.y), out float lx, out float lz);
            return new Vector2(lx, lz);
        }

        /// <summary>按区域本地坐标查某世界落点落在哪个区块本体内（容差 0.5m 吸收坐标往返误差）。</summary>
        private static int FindBlockIndexAt(Vector3 worldPos)
        {
            if (_blockCenters.Count == 0 || _blockSizes.Count == 0) return -1;
            WorldToLocalXZ(worldPos, out float lx, out float lz);
            int count = Mathf.Min(_blockCenters.Count, _blockSizes.Count);
            for (int i = 0; i < count; i++)
            {
                Vector2 size = _blockSizes[i];
                if (size.x <= 0f || size.y <= 0f) continue;
                Vector2 local = GetBlockLocalCenter(i);
                Vector2 half = size * 0.5f;
                if (Mathf.Abs(lx - local.x) <= half.x + 0.5f && Mathf.Abs(lz - local.y) <= half.y + 0.5f) return i;
            }

            return -1;
        }

        /// <summary>区块占地是否能容纳任务占地：允许 90° 旋转，宽深不小于任务占地。</summary>
        private static bool BlockFitsMission(int index, Vector2Int footprint)
        {
            if (index < 0 || index >= _blockSizes.Count) return false;
            Vector2 size = _blockSizes[index];
            if (size.x <= 0f || size.y <= 0f) return false;
            float fw = footprint.x, fd = footprint.y;
            return (size.x >= fw - 0.01f && size.y >= fd - 0.01f)
                || (size.x >= fd - 0.01f && size.y >= fw - 0.01f);
        }

        /// <summary>世界 XZ 点是否在城内（围墙以内）；是则输出区域朝向角（度），供城内任务点对齐区域方向。</summary>
        public static bool TryGetInnerYaw(Vector3 worldPos, out float regionYawDeg)
        {
            regionYawDeg = 0f;
            if (!_hasRegion) return false;

            WorldToLocalXZ(worldPos, out float lx, out float lz);
            float hw = _halfSize.x - _wallThickness;
            float hd = _halfSize.y - _wallThickness;
            if (Mathf.Abs(lx) > hw || Mathf.Abs(lz) > hd) return false;

            regionYawDeg = _rotationDeg;
            return true;
        }

        /// <summary>世界 XZ → 区域本地 XZ：区域根节点 yaw 为正，套同角度逆矩阵（x′ = x·cosθ − z·sinθ，z′ = x·sinθ + z·cosθ）。</summary>
        private static void WorldToLocalXZ(Vector3 worldPos, out float lx, out float lz)
        {
            float rad = _rotationDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad), sin = Mathf.Sin(rad);
            float dx = worldPos.x - _center.x, dz = worldPos.z - _center.y;
            lx = dx * cos - dz * sin;
            lz = dx * sin + dz * cos;
        }

        /// <summary>以 <paramref name="worldPos"/> 为圆心、半径 <paramref name="radius"/> 的圆是否整个落在围墙内表面以内。</summary>
        private static bool CircleInsideWalls(Vector3 worldPos, float radius)
        {
            WorldToLocalXZ(worldPos, out float lx, out float lz);
            float hw = _halfSize.x - _wallThickness;
            float hd = _halfSize.y - _wallThickness;
            return Mathf.Abs(lx) + radius <= hw && Mathf.Abs(lz) + radius <= hd;
        }

        /// <summary>本局区域是否铺满整块 terrain（占地 ≥ 100% 且主任务不在排除名单）——用于跳过噪声地形与植被生成。</summary>
        public static bool CoversWholeTerrain()
        {
            TaskManager tm = TaskManager.Instance;
            if (tm == null || tm.nowTask == null || tm.nowTask.mapCfg == null) return false;

            AdditionalFactorData_SO cfg = FindRegionConfig(tm.nowTask.taskCfg.additionalFactors)
                ?? FindRegionConfig(tm.nowTask.mapCfg.additionalFactors);
            if (cfg == null) return false;
            if (IsExcludedMainMission(tm.nowTask.taskCfg.main)) return false;

            return cfg.AreaPercent >= 100;
        }

        /// <summary>在可玩矩形内取候选中心（内缩外接盒；区域比矩形还大时就居中）：避开地图中心，取最平坦的一处。</summary>
        private static Vector2 PickCenter(System.Random rnd, BoundsInt rect, float halfX, float halfZ)
        {
            Vector2 rectCenter = new(rect.center.x, rect.center.z);
            float rangeX = Mathf.Max(0f, rect.size.x * 0.5f - halfX - MapEdgeMargin);
            float rangeZ = Mathf.Max(0f, rect.size.z * 0.5f - halfZ - MapEdgeMargin);

            Vector2 best = rectCenter;
            float bestScore = float.MaxValue;
            for (int i = 0; i < CandidateCount; i++)
            {
                Vector2 candidate = new(
                    rectCenter.x + RandomUtils.Range(rnd, -rangeX, rangeX),
                    rectCenter.y + RandomUtils.Range(rnd, -rangeZ, rangeZ));
                float score = ScoreCandidate(candidate, rectCenter, halfX, halfZ);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            return best;
        }

        /// <summary>区域内平均地表高度（网格采样），用作压平目标高度。</summary>
        private static float SampleMeanHeight(Vector2 center)
        {
            float step = Mathf.Max(4f, Mathf.Min(_halfSize.x, _halfSize.y) / 5f);
            float sum = 0f;
            int count = 0;
            for (float dx = -_halfSize.x; dx <= _halfSize.x; dx += step)
            {
                for (float dz = -_halfSize.y; dz <= _halfSize.y; dz += step)
                {
                    sum += TerrainUtils.WSToHeight(new Vector2(center.x + dx, center.y + dz));
                    ++count;
                }
            }

            return count > 0 ? sum / count : TerrainUtils.WSToHeight(center);
        }

        /// <summary>候选点评分：外接盒覆盖地图中心时加罚，其余按地表高度方差（越平越小）。</summary>
        private static float ScoreCandidate(Vector2 candidate, Vector2 rectCenter, float halfX, float halfZ)
        {
            bool coversCenter =
                Mathf.Abs(candidate.x - rectCenter.x) < halfX + CenterClearance &&
                Mathf.Abs(candidate.y - rectCenter.y) < halfZ + CenterClearance;

            float step = Mathf.Max(4f, Mathf.Min(_halfSize.x, _halfSize.y) / 5f);
            float mean = 0f;
            int count = 0;
            for (float dx = -_halfSize.x; dx <= _halfSize.x; dx += step)
            {
                for (float dz = -_halfSize.y; dz <= _halfSize.y; dz += step)
                {
                    mean += TerrainUtils.WSToHeight(new Vector2(candidate.x + dx, candidate.y + dz));
                    ++count;
                }
            }
            if (count == 0) return float.MaxValue;
            mean /= count;

            float variance = 0f;
            for (float dx = -_halfSize.x; dx <= _halfSize.x; dx += step)
            {
                for (float dz = -_halfSize.y; dz <= _halfSize.y; dz += step)
                {
                    float h = TerrainUtils.WSToHeight(new Vector2(candidate.x + dx, candidate.y + dz)) - mean;
                    variance += h * h;
                }
            }
            variance /= count;

            return coversCenter ? variance + CoverCenterPenalty : variance;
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
                if (wallPrefab == null && cfg.WallPrefabs != null && cfg.WallPrefabs.Count > 0)
                {
                    Debug.LogWarning("[区域] 围墙预制体全部为空，本次不铺围墙");
                }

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
                float w0 = Mathf.Max(Mathf.Sqrt(area * aspect), minSize);
                float d0 = Mathf.Max(Mathf.Sqrt(area / aspect), minSize);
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

                // 强制把区域外框扩展到能被 10m 宏格拼图完整铺满的尺寸（地图边界内的前提下）
                float regW = nW * moduleL, regD = nD * moduleL;
                if (TryGetExpandedExtents(regW, regD, wallThickness, cfg, out float needW, out float needD))
                {
                    float newHalfX = (needW * cos + needD * sin) * 0.5f;
                    float newHalfZ = (needW * sin + needD * cos) * 0.5f;
                    if (newHalfX <= limitX && newHalfZ <= limitZ)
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
                _center = PickCenter(rnd, rect, halfX, halfZ);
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

                // ClearInRectXZ 只支持轴对齐矩形，故用旋转外接盒多清四角，避免旋转矩形内残留地表物。
                TerrainClearer.ClearInRectXZ(
                    new Vector3(_center.x, rect.center.y, _center.y),
                    new Vector2(halfX + ClearMargin, halfZ + ClearMargin),
                    TerrainClearTarget.All);
                TerrainClearer.Flush();
                long tClear = sw.ElapsedMilliseconds;

                // 压平到区域**平均**高度，而不是采样中心点高度——中心落在山包上会把整块城抬成爬不上去的台地；
                // 下限 10m：区域铺满整图时会跳过噪声生成，地形高度场保持全 0，不兜底就会把城压到 0 米
                float centerY = TerrainUtils.WSToHeight(_center);
                float targetHeight = SampleMeanHeight(_center);
                if (targetHeight < MinCityTerrainHeight) targetHeight = MinCityTerrainHeight;
                Vector2 innerInner = new(_halfSize.x + _wallThickness, _halfSize.y + _wallThickness);
                Vector2 outer = innerInner + new Vector2(FlattenFeather, FlattenFeather);
                // 只压高度不重算 alpha：过渡带保留原地表纹理，否则按压平后的高度/坡度重算会在城外刷出一圈深色纹理
                yield return TerrainUtils.ModifyHeightMapRect(
                    new Vector3(_center.x, centerY, _center.y), innerInner, outer, centerY - targetHeight, _rotationDeg, true, true, 0f, 0f, false);
                long tFlat = sw.ElapsedMilliseconds;

                // 压平后在区域中心采样一次即可代表全城高度，缓存进 ctx 省掉逐件地形采样
                float flatHeight = TerrainUtils.WSToHeight(_center);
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
                };

                // 骨架阶段只铺围墙 + 格阵模板 + 1m 占位，不实例化道路/建筑
                yield return BuildRegionSkeleton(ctx);

                // 区块中心转世界 XZ（城内任务点吸附用）；占地尺寸同步保留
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
                    + $"中心 ({_center.x:F0}, {_center.y:F0})、耗时 {tSkeleton} ms");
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

        /// <summary>在区域范围内的地形 alphamap 上批量绘制：区域矩形内所有像素（含道路下方）城市地面占 65%、
        /// 原有地表纹理按原比例保留 35%，道路不再单独覆盖纹理。</summary>
        private static IEnumerator PaintTerrainAlpha(RegionLayoutContext ctx, Terrain terrain)
        {
            TerrainData terrainData = terrain.terrainData;
            if (terrainData == null) yield break;
            int layerCount = terrainData.alphamapLayers;
            if (Constants.CityGroundLayer >= layerCount)
            {
                Debug.LogWarning($"[区域] 地形层数 {layerCount} 不足以写入城市地表层"
                    + $"（地面 {Constants.CityGroundLayer}），跳过 alpha 绘制");
                yield break;
            }

            int res = terrainData.alphamapResolution;
            Vector3 terrainPos = terrain.transform.position;
            Vector3 terrainSize = terrainData.size;
            if (res <= 0 || terrainSize.x <= 0f || terrainSize.z <= 0f) yield break;

            float halfW = _halfSize.x;
            float halfD = _halfSize.y;
            if (halfW <= 0f || halfD <= 0f) yield break;

            float rad = _rotationDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);
            float absCos = Mathf.Abs(cos);
            float absSin = Mathf.Abs(sin);
            float boundHalfX = halfW * absCos + halfD * absSin;
            float boundHalfZ = halfW * absSin + halfD * absCos;
            float minWX = _center.x - boundHalfX;
            float maxWX = _center.x + boundHalfX;
            float minWZ = _center.y - boundHalfZ;
            float maxWZ = _center.y + boundHalfZ;

            float resPerWorldX = res / terrainSize.x;
            float resPerWorldZ = res / terrainSize.z;
            int x0 = Mathf.Clamp(Mathf.FloorToInt((minWX - terrainPos.x) * resPerWorldX), 0, res - 1);
            int x1 = Mathf.Clamp(Mathf.CeilToInt((maxWX - terrainPos.x) * resPerWorldX), 0, res);
            int y0 = Mathf.Clamp(Mathf.FloorToInt((minWZ - terrainPos.z) * resPerWorldZ), 0, res - 1);
            int y1 = Mathf.Clamp(Mathf.CeilToInt((maxWZ - terrainPos.z) * resPerWorldZ), 0, res);
            if (x1 <= x0 || y1 <= y0) yield break;

            float worldPerPixelX = terrainSize.x / res;
            float worldPerPixelZ = terrainSize.z / res;
            const float CityGroundWeight = 0.65f;
            const int ChunkSize = 128;

            TerrainUtils.BeginStamp();
            float frameStart = Time.realtimeSinceStartup;
            for (int yBase = y0; yBase < y1; yBase += ChunkSize)
            {
                int bh = Mathf.Min(ChunkSize, y1 - yBase);
                for (int xBase = x0; xBase < x1; xBase += ChunkSize)
                {
                    int bw = Mathf.Min(ChunkSize, x1 - xBase);
                    float[,,] alphas = terrainData.GetAlphamaps(xBase, yBase, bw, bh);
                    for (int py = 0; py < bh; py++)
                    {
                        float wz = terrainPos.z + (yBase + py + 0.5f) * worldPerPixelZ;
                        float dz = wz - _center.y;
                        for (int px = 0; px < bw; px++)
                        {
                            float wx = terrainPos.x + (xBase + px + 0.5f) * worldPerPixelX;
                            float dx = wx - _center.x;
                            float lx = dx * cos - dz * sin;
                            float lz = dx * sin + dz * cos;
                            if (Mathf.Abs(lx) > halfW || Mathf.Abs(lz) > halfD) continue;

                            // 城市地面占 65%，原有地表各层按原比例保留 35%
                            float total = 0f;
                            for (int layer = 0; layer < layerCount; layer++) total += alphas[py, px, layer];
                            if (total > 0.0001f)
                            {
                                float keep = (1f - CityGroundWeight) / total;
                                for (int layer = 0; layer < layerCount; layer++) alphas[py, px, layer] *= keep;
                                alphas[py, px, Constants.CityGroundLayer] += CityGroundWeight;
                            }
                            else
                            {
                                // 原地表 alphamap 全 0（如整块地形区域跳过噪声/纹理生成）时没有 35% 可分摊，
                                // 直接整层铺城市地面，避免总和只有 0.65 被地形着色器压暗
                                for (int layer = 0; layer < layerCount; layer++) alphas[py, px, layer] = 0f;
                                alphas[py, px, Constants.CityGroundLayer] = 1f;
                            }
                        }
                    }

                    terrainData.SetAlphamaps(xBase, yBase, alphas);
                    if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                    {
                        yield return null;
                        frameStart = Time.realtimeSinceStartup;
                    }
                }
            }

            terrain.Flush();
            TerrainUtils.EndStamp();
        }

        /// <summary>可编辑区块模板的运行时形态：包含原模板索引与各旋转朝向的 bool 格子。</summary>
        private sealed class BlockTemplateRuntime
        {
            public string Name;
            public int TemplateIndex;
            public int Weight;
            public readonly List<bool[,]> Orientations = new();
        }

        /// <summary>宏格拼图：10m 格阵按 3×3 宏格铺设，模板形状来自 <see cref="AdditionalFactorData_SO.BlockTemplates"/>（可编辑）；
        /// 每块自带右/上 1 格共享路缘（宽/深各 +1 格需为 3 的倍数）；地标直接作为区块模板；放不下时 2×2 建筑兜底保证无空洞。</summary>
        private static void BuildTilingGrid(RegionLayoutContext ctx, float hw, float hd)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            int capN = Mathf.FloorToInt((2f * hw + 0.01f) / CellSize);
            int capM = Mathf.FloorToInt((2f * hd + 0.01f) / CellSize);
            int n = MaxFeasibleCells(capN);
            int m = MaxFeasibleCells(capM);
            ctx.GridW = n;
            ctx.GridD = m;
            ctx.GridCellCount = n * m;
            ctx.RoadCellCount = 0;
            ctx.Tile20Count = 0;
            ctx.Tile50x20Count = 0;
            ctx.Tile50x50LCount = 0;
            ctx.BlockTemplateFallbackCount = 0;
            ctx.LandmarkBlocks = new List<RegionLandmarkBlock>();
            ctx.BlockCenters = new List<Vector2>();
            ctx.BlockSizes = new List<Vector2>();
            ctx.GridOriginX = -n * CellSize * 0.5f;
            ctx.GridOriginZ = -m * CellSize * 0.5f;
            RegionTileKind[,] kind = new RegionTileKind[Mathf.Max(0, n), Mathf.Max(0, m)];
            ctx.TileCells = kind;
            if (n < GridMacroCells + 1 || m < GridMacroCells + 1)
            {
                // 仍初始化模板统计，避免预览/日志读到空表
                BuildRuntimeBlockTemplates(cfg, ctx);
                return;
            }

            List<BlockTemplateRuntime> templates = BuildRuntimeBlockTemplates(cfg, ctx);
            int macroW = (n - 1) / GridMacroCells;
            int macroH = (m - 1) / GridMacroCells;
            bool[,] used = new bool[macroW, macroH];
            System.Random rnd = ctx.Rnd;

            // 外圈：左列与下行留 1 格路（右/上由模板自带的右/上路缘补上）
            for (int z = 0; z < m; z++) kind[0, z] = RegionTileKind.Road;
            for (int x = 0; x < n; x++) kind[x, 0] = RegionTileKind.Road;

            // 行优先扫描：有机会落 地标模板；普通格按可编辑模板权重抽取，抽中放不下再轮询其它模板，最后 2×2 建筑兜底铺满
            List<RegionPrefabEntry> landmarks = ValidLandmarkEntries(cfg.LandmarkPrefabs);
            // LandmarkChance 按比例折算到宏格抽样（20 ≈ 约 10% 空闲宏格尝试，兼顾 20/50 两种地标尺寸）
            float landmarkChance = Mathf.Clamp(cfg.LandmarkChance * 0.5f, 0f, 100f);
            for (int mx = 0; mx < macroW; mx++)
            {
                for (int mz = 0; mz < macroH; mz++)
                {
                    if (used[mx, mz]) continue;
                    bool placed = false;
                    if (cfg.LandmarkRing && landmarkChance > 0f && landmarks.Count > 0
                        && rnd.NextDouble() * 100.0 < landmarkChance)
                    {
                        RegionPrefabEntry entry = PickWeighted(landmarks, rnd);
                        placed = TryPlaceLandmark(ctx, kind, used, macroW, macroH, mx, mz, entry);
                    }

                    if (!placed && templates.Count > 0)
                    {
                        int pick = PickWeightedBlockTemplate(templates, rnd);
                        if (pick >= 0) placed = TryPlaceBlockTemplate(ctx, kind, used, macroW, macroH, mx, mz, templates[pick]);
                        for (int i = 0; i < templates.Count && !placed; i++)
                        {
                            if (i == pick) continue;
                            placed = TryPlaceBlockTemplate(ctx, kind, used, macroW, macroH, mx, mz, templates[i]);
                        }
                    }

                    if (!placed) PlaceFallbackBlock20(ctx, kind, used, macroW, macroH, mx, mz);
                }
            }

            // 统计道路格并记录绿色道路占地（若有空余格一并视为路，正常不会发生）
            for (int x = 0; x < n; x++)
            {
                for (int z = 0; z < m; z++)
                {
                    if (kind[x, z] == RegionTileKind.Empty) kind[x, z] = RegionTileKind.Road;
                    if (kind[x, z] != RegionTileKind.Road) continue;
                    ++ctx.RoadCellCount;
                    RecordFootprint(ctx, RegionFootprintKind.Road,
                        new Vector3(ctx.GridOriginX + (x + 0.5f) * CellSize, 0f,
                            ctx.GridOriginZ + (z + 0.5f) * CellSize),
                        new Vector2(CellSize, CellSize), 0f);
                }
            }
        }

        /// <summary>把配置里的可编辑模板转成运行时模板与旋转朝向；统计表按原列表索引建立，非法尺寸/权重0跳过。</summary>
        private static List<BlockTemplateRuntime> BuildRuntimeBlockTemplates(AdditionalFactorData_SO cfg, RegionLayoutContext ctx)
        {
            List<RegionBlockTemplate> source = cfg.BlockTemplates;
            if (source == null || source.Count == 0) source = RegionBlockTemplate.CreateDefaults();
            ctx.BlockTemplateNames = new List<string>(source.Count);
            ctx.BlockTemplateCounts = new List<int>(source.Count);
            List<BlockTemplateRuntime> runtime = new(source.Count);
            for (int i = 0; i < source.Count; i++)
            {
                RegionBlockTemplate tpl = source[i];
                string name = tpl != null && !string.IsNullOrEmpty(tpl.Name) ? tpl.Name : $"模板{i + 1}";
                ctx.BlockTemplateNames.Add(name);
                ctx.BlockTemplateCounts.Add(0);
                if (tpl == null) continue;

                int w = Mathf.Max(1, tpl.Width);
                int h = Mathf.Max(1, tpl.Height);
                if ((w + 1) % GridMacroCells != 0 || (h + 1) % GridMacroCells != 0)
                {
                    Debug.LogWarning($"[区域] 模板「{name}」尺寸 {w}×{h} 格不合法：宽/深各加 1 格共享路缘后必须是 "
                        + $"{GridMacroCells} 的倍数（如 2×2 / 5×2 / 5×5 格），已跳过");
                    continue;
                }

                int weight = Mathf.Max(0, tpl.Weight);
                if (weight <= 0) continue;

                bool[,] grid = tpl.ToGrid();
                BlockTemplateRuntime rt = new()
                {
                    Name = name,
                    TemplateIndex = i,
                    Weight = weight
                };
                rt.Orientations.Add(grid);
                if (tpl.AllowRotation)
                {
                    bool[,] cur = grid;
                    for (int r = 1; r < 4; r++)
                    {
                        cur = RotateTemplateGrid90(cur);
                        rt.Orientations.Add(cur);
                    }
                }

                runtime.Add(rt);
            }

            if (runtime.Count == 0)
            {
                Debug.LogWarning("[区域] 没有可用的可编辑区块模板，将使用 2×2 建筑兜底填充");
            }

            return runtime;
        }

        private static int PickWeightedBlockTemplate(List<BlockTemplateRuntime> templates, System.Random rnd)
        {
            int total = 0;
            for (int i = 0; i < templates.Count; i++) total += Mathf.Max(0, templates[i].Weight);
            if (total <= 0) return -1;
            int roll = rnd.Next(total);
            for (int i = 0; i < templates.Count; i++)
            {
                roll -= Mathf.Max(0, templates[i].Weight);
                if (roll < 0) return i;
            }

            return templates.Count - 1;
        }

        private static bool TryPlaceBlockTemplate(RegionLayoutContext ctx, RegionTileKind[,] kind, bool[,] used,
            int macroW, int macroH, int mx, int mz, BlockTemplateRuntime tpl)
        {
            int count = tpl.Orientations.Count;
            if (count <= 0) return false;
            int start = count > 1 ? ctx.Rnd.Next(count) : 0;
            for (int t = 0; t < count; t++)
            {
                bool[,] grid = tpl.Orientations[(start + t) % count];
                if (TryPlaceBlockOrientation(ctx, kind, used, macroW, macroH, mx, mz, tpl, grid)) return true;
            }

            return false;
        }

        private static bool TryPlaceBlockOrientation(RegionLayoutContext ctx, RegionTileKind[,] kind, bool[,] used,
            int macroW, int macroH, int mx, int mz, BlockTemplateRuntime tpl, bool[,] grid)
        {
            int w = grid.GetLength(0);
            int h = grid.GetLength(1);
            int padW = w + 1;
            int padH = h + 1;
            if (padW % GridMacroCells != 0 || padH % GridMacroCells != 0) return false;
            int mw = padW / GridMacroCells;
            int mh = padH / GridMacroCells;
            if (!IsMacroAreaFree(used, macroW, macroH, mx, mz, mw, mh)) return false;
            MarkMacroArea(used, mx, mz, mw, mh);

            int ox = 1 + mx * GridMacroCells;
            int oz = 1 + mz * GridMacroCells;
            for (int x = 0; x < padW; x++)
            {
                for (int z = 0; z < padH; z++)
                {
                    bool building = x < w && z < h && grid[x, z];
                    kind[ox + x, oz + z] = building ? RegionTileKind.Building : RegionTileKind.Road;
                }
            }

            RecordBlockCenter(ctx, ox, oz, w, h);
            if (ctx.BlockTemplateCounts != null && tpl.TemplateIndex >= 0 && tpl.TemplateIndex < ctx.BlockTemplateCounts.Count)
            {
                ++ctx.BlockTemplateCounts[tpl.TemplateIndex];
            }

            // 旧日志/兼容计数字段按尺寸归类
            if (w == 2 && h == 2) ++ctx.Tile20Count;
            else if ((w == 5 && h == 2) || (w == 2 && h == 5)) ++ctx.Tile50x20Count;
            else if (w == 5 && h == 5) ++ctx.Tile50x50LCount;
            return true;
        }

        private static bool[,] RotateTemplateGrid90(bool[,] src)
        {
            int w = src.GetLength(0);
            int h = src.GetLength(1);
            bool[,] dst = new bool[h, w];
            for (int z = 0; z < h; z++)
            {
                for (int x = 0; x < w; x++)
                {
                    dst[h - 1 - z, x] = src[x, z];
                }
            }

            return dst;
        }

        /// <summary>所有可编辑模板都放不下时用 2×2 纯建筑兜底，保证宏格阵没有空洞。</summary>
        private static void PlaceFallbackBlock20(RegionLayoutContext ctx, RegionTileKind[,] kind, bool[,] used,
            int macroW, int macroH, int mx, int mz)
        {
            if (!IsMacroAreaFree(used, macroW, macroH, mx, mz, 1, 1)) return;
            MarkMacroArea(used, mx, mz, 1, 1);
            int ox = 1 + mx * GridMacroCells;
            int oz = 1 + mz * GridMacroCells;
            WritePaddedTile(kind, ox, oz, 2, 2, RegionTileKind.Building);
            RecordBlockCenter(ctx, ox, oz, 2, 2);
            ++ctx.Tile20Count;
            ++ctx.BlockTemplateFallbackCount;
        }

        /// <summary>把模板统计格式化成日志文本，如 "B20×5 / S50x20×11 / Q50L×13"。</summary>
        public static string FormatBlockTemplateSummary(RegionLayoutContext ctx)
        {
            if (ctx?.BlockTemplateNames == null || ctx.BlockTemplateNames.Count == 0) return "无";
            System.Text.StringBuilder sb = new();
            for (int i = 0; i < ctx.BlockTemplateNames.Count; i++)
            {
                if (i > 0) sb.Append(" / ");
                int count = ctx.BlockTemplateCounts != null && i < ctx.BlockTemplateCounts.Count
                    ? ctx.BlockTemplateCounts[i] : 0;
                sb.Append(ctx.BlockTemplateNames[i]).Append('×').Append(count);
            }

            if (ctx.BlockTemplateFallbackCount > 0)
            {
                sb.Append(" / 兜底20×20×").Append(ctx.BlockTemplateFallbackCount);
            }

            return sb.ToString();
        }

        /// <summary>记录一个部件的本地占地矩形；预览没注入 <see cref="RegionLayoutContext.Footprints"/> 时零开销。</summary>
        private static void RecordFootprint(RegionLayoutContext ctx, RegionFootprintKind kind, Vector3 localPos,
            Vector2 size, float yawDeg)
        {
            if (ctx.Footprints == null) return;
            ctx.Footprints.Add(new RegionFootprint
            {
                LocalPos = localPos,
                Size = size,
                YawDeg = yawDeg,
                Kind = kind
            });
        }

        /// <summary>记录一个已落位区块（建筑模板）的中心与占地尺寸（区域本地，米）：城内任务点吸附用。</summary>
        private static void RecordBlockCenter(RegionLayoutContext ctx, int ox, int oz, int wCells, int hCells)
        {
            if (ctx.BlockCenters == null) return;
            ctx.BlockCenters.Add(new Vector2(
                ctx.GridOriginX + (ox + wCells * 0.5f) * CellSize,
                ctx.GridOriginZ + (oz + hCells * 0.5f) * CellSize));
            ctx.BlockSizes?.Add(new Vector2(wCells * CellSize, hCells * CellSize));
        }

        /// <summary>地标块：本体直接占 2×2 / 5×2 / 5×5 等格，周围只留右/上 1 格路缘，实例化对应尺寸预制体。</summary>
        private static bool TryPlaceLandmark(RegionLayoutContext ctx, RegionTileKind[,] kind, bool[,] used,
            int macroW, int macroH, int mx, int mz, RegionPrefabEntry entry)
        {
            int w = Mathf.Max(1, Mathf.RoundToInt(entry.Value.x / CellSize));
            int h = Mathf.Max(1, Mathf.RoundToInt(entry.Value.y / CellSize));
            bool canRotate = w != h;
            bool vertical = canRotate && ctx.Rnd.Next(2) == 0;
            int fw = vertical ? h : w;
            int fh = vertical ? w : h;
            int padW = fw + 1, padH = fh + 1;
            if (padW % GridMacroCells != 0 || padH % GridMacroCells != 0) return false;
            int mw = padW / GridMacroCells, mh = padH / GridMacroCells;
            if (!IsMacroAreaFree(used, macroW, macroH, mx, mz, mw, mh)) return false;
            MarkMacroArea(used, mx, mz, mw, mh);
            int ox = 1 + mx * GridMacroCells;
            int oz = 1 + mz * GridMacroCells;
            for (int x = 0; x < padW; x++)
            {
                for (int z = 0; z < padH; z++)
                {
                    bool core = x < fw && z < fh;
                    kind[ox + x, oz + z] = core ? RegionTileKind.LandmarkCore : RegionTileKind.Road;
                }
            }

            RecordBlockCenter(ctx, ox, oz, fw, fh);
            ctx.LandmarkBlocks.Add(new RegionLandmarkBlock
            {
                X = ox,
                Z = oz,
                W = fw,
                H = fh,
                YawDeg = vertical ? 90f : 0f,
                Prefab = entry.Key,
                Width = entry.Value.x,
                Height = entry.Value.y,
                FrontYawOffset = entry.FrontYawOffset
            });
            return true;
        }

        /// <summary>过滤出占地尺寸加上 1 格路缘后正好能被 3 格宏格整除（如 20/50×20/50）的地标条目。</summary>
        private static List<RegionPrefabEntry> ValidLandmarkEntries(List<RegionPrefabEntry> table)
        {
            List<RegionPrefabEntry> entries = ValidEntries(table);
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                int w = Mathf.Max(1, Mathf.RoundToInt(entries[i].Value.x / CellSize));
                int h = Mathf.Max(1, Mathf.RoundToInt(entries[i].Value.y / CellSize));
                if ((w + 1) % GridMacroCells != 0 || (h + 1) % GridMacroCells != 0) entries.RemoveAt(i);
            }

            return entries;
        }

        private static bool IsMacroAreaFree(bool[,] used, int macroW, int macroH, int mx, int mz, int mw, int mh)
        {
            if (mx < 0 || mz < 0 || mx + mw > macroW || mz + mh > macroH) return false;
            for (int x = mx; x < mx + mw; x++)
            {
                for (int z = mz; z < mz + mh; z++)
                {
                    if (used[x, z]) return false;
                }
            }

            return true;
        }

        private static void MarkMacroArea(bool[,] used, int mx, int mz, int mw, int mh)
        {
            for (int x = mx; x < mx + mw; x++)
            {
                for (int z = mz; z < mz + mh; z++) used[x, z] = true;
            }
        }

        /// <summary>写一个带右/上 1 格路缘的矩形模板：内部填 <paramref name="fill"/>，外缘为路。</summary>
        private static void WritePaddedTile(RegionTileKind[,] kind, int ox, int oz, int footW, int footH,
            RegionTileKind fill)
        {
            for (int x = 0; x < footW + 1; x++)
            {
                for (int z = 0; z < footH + 1; z++)
                {
                    kind[ox + x, oz + z] = x < footW && z < footH ? fill : RegionTileKind.Road;
                }
            }
        }

        /// <summary>把区域半宽/半深向上扩展到能容纳完整 3 格宏格阵（10m 格）的尺寸；已对齐则返回 false。</summary>
        public static bool ExpandHalfSizeForGrid(AdditionalFactorData_SO cfg, float wallThickness,
            ref float halfW, ref float halfD)
        {
            float regW = 2f * halfW, regD = 2f * halfD;
            if (!TryGetExpandedExtents(regW, regD, wallThickness, cfg, out float needW, out float needD)) return false;
            halfW = needW * 0.5f;
            halfD = needD * 0.5f;
            return true;
        }

        private static bool TryGetExpandedExtents(float regW, float regD, float wallThickness,
            AdditionalFactorData_SO cfg, out float needW, out float needD)
        {
            needW = regW;
            needD = regD;
            bool expanded = false;
            float innerW = regW - 2f * wallThickness;
            if (innerW > 0f)
            {
                int cap = Mathf.FloorToInt(innerW / CellSize);
                int target = NextFeasibleCells(cap);
                if (target > cap)
                {
                    needW = Mathf.Max(needW, target * CellSize + 2f * wallThickness);
                    expanded = true;
                }
            }

            float innerD = regD - 2f * wallThickness;
            if (innerD > 0f)
            {
                int cap = Mathf.FloorToInt(innerD / CellSize);
                int target = NextFeasibleCells(cap);
                if (target > cap)
                {
                    needD = Mathf.Max(needD, target * CellSize + 2f * wallThickness);
                    expanded = true;
                }
            }

            return expanded;
        }

        /// <summary>不小于 capacity 且满足 N = 1 + 3k（1 格外圈路 + 若干 3 格宏格）的最小格数。</summary>
        private static int NextFeasibleCells(int capacity)
        {
            if (capacity < GridMacroCells + 1) return capacity;
            int macro = Mathf.CeilToInt((capacity - 1f) / GridMacroCells);
            return 1 + Mathf.Max(1, macro) * GridMacroCells;
        }

        /// <summary>不大于 capacity 的最大可行格数；区域放不下扩展时退到它（剩余边带留空）。</summary>
        private static int MaxFeasibleCells(int capacity)
        {
            if (capacity < GridMacroCells + 1) return capacity;
            int macro = Mathf.Max(1, (capacity - 1) / GridMacroCells);
            return 1 + macro * GridMacroCells;
        }

        /// <summary>建 1m 占用网格：可建区外（墙带/格阵余边）、路格、地标核一律标占；建筑格留空给 FillBuildings。</summary>
        private static void BuildOccCells(RegionLayoutContext ctx, float hw, float hd)
        {
            float halfW = ctx.HalfW;
            float halfD = ctx.HalfD;
            int gw = Mathf.Max(1, Mathf.RoundToInt(2f * halfW));
            int gd = Mathf.Max(1, Mathf.RoundToInt(2f * halfD));
            bool[,] occ = new bool[gw, gd];
            RegionTileKind[,] tiles = ctx.TileCells;
            int n = ctx.GridW;
            int m = ctx.GridD;

            for (int i = 0; i < gw; i++)
            {
                float lx = -halfW + i + 0.5f;
                for (int j = 0; j < gd; j++)
                {
                    float lz = -halfD + j + 0.5f;
                    if (Mathf.Abs(lx) > hw || Mathf.Abs(lz) > hd)
                    {
                        occ[i, j] = true;
                        continue;
                    }

                    int cx = Mathf.FloorToInt((lx - ctx.GridOriginX) / CellSize);
                    int cz = Mathf.FloorToInt((lz - ctx.GridOriginZ) / CellSize);
                    if (cx < 0 || cz < 0 || cx >= n || cz >= m)
                    {
                        occ[i, j] = true;
                        continue;
                    }

                    occ[i, j] = tiles == null || tiles[cx, cz] != RegionTileKind.Building;
                }
            }

            ctx.Occ = occ;
            ctx.OccW = gw;
            ctx.OccD = gd;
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

        /// <summary>从围墙表算排布参数：模数 = 首个可用围墙长度，厚度 = 全部围墙里最厚的（无围墙 = 0）。</summary>
        public static void ResolveWallMetrics(AdditionalFactorData_SO cfg, out GameObject wallPrefab,
            out float moduleL, out float wallThickness)
        {
            wallPrefab = null;
            moduleL = MinModuleLength;
            wallThickness = 0f;
            if (cfg == null || cfg.WallPrefabs == null) return;

            for (int i = 0; i < cfg.WallPrefabs.Count; i++)
            {
                RegionPrefabEntry entry = cfg.WallPrefabs[i];
                if (entry == null || entry.Key == null || entry.Value.x <= 0f) continue;

                if (wallPrefab == null)
                {
                    wallPrefab = entry.Key;
                    moduleL = Mathf.Max(MinModuleLength, entry.Value.x);
                }
                wallThickness = Mathf.Max(wallThickness, entry.Value.y);
            }

            if (wallPrefab != null) wallThickness = Mathf.Max(MinWallThickness, wallThickness);
        }

        /// <summary>取本局生效的附加因素地图尺寸系数：与区域配置同一套解析（任务因素优先，其次地图级派发）；无区域配置或非法值时按 1。
        /// 主任务在 <see cref="ExcludedMainMissions"/> 名单时区域根本不生成，系数不生效（按 1）。</summary>
        public static float ResolveMapSizeScale(SelectTaskData task)
        {
            AdditionalFactorData_SO cfg = ResolveRegionConfig(task);
            return cfg != null && cfg.MapSizeScale > 0f ? cfg.MapSizeScale : 1f;
        }

        /// <summary>取本局生效的区域配置：任务因素优先、其次图级派发；无可用配置或主任务在排除名单内时返回 null。</summary>
        public static AdditionalFactorData_SO ResolveRegionConfig(SelectTaskData task)
        {
            if (task == null) return null;
            if (IsExcludedMainMission(task.taskCfg.main)) return null;
            return FindRegionConfig(task.taskCfg.additionalFactors)
                ?? FindRegionConfig(task.mapCfg != null ? task.mapCfg.additionalFactors : null);
        }

        /// <summary>主任务是否在 <see cref="ExcludedMainMissions"/> 名单里（名单为空 = 不排除）。</summary>
        private static bool IsExcludedMainMission(MissionEnum main)
        {
            for (int i = 0; i < ExcludedMainMissions.Length; i++)
            {
                if (ExcludedMainMissions[i] == main) return true;
            }

            return false;
        }

        /// <summary>按因素列表顺序取第一份可用区域配置（占地百分比 &gt; 0，且围墙/建筑预制体至少填一份）。</summary>
        private static AdditionalFactorData_SO FindRegionConfig(IEnumerable<AdditionalFactorType> factors)
        {
            if (factors == null) return null;

            foreach (var type in factors)
            {
                AdditionalFactorData_SO cfg = TaskManager.Instance.FindFactor(type);
                if (cfg == null) continue;
                if (cfg.AreaPercent <= 0) continue;

                bool hasWalls = cfg.WallPrefabs != null && cfg.WallPrefabs.Count > 0;
                bool hasBuildings = cfg.BuildingPrefabs != null && cfg.BuildingPrefabs.Count > 0;
                if (!hasWalls && !hasBuildings) continue;
                return cfg;
            }

            return null;
        }

        /// <summary>在区域本地坐标里排布围墙与入口；配了拐角件时四边各让出墙厚、四角交给拐角件，否则四角由南北段包住。</summary>
        private static IEnumerator BuildBoundary(RegionLayoutContext ctx)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            System.Random rnd = ctx.Rnd;
            float moduleL = ctx.ModuleL, halfW = ctx.HalfW, halfD = ctx.HalfD, thickness = ctx.WallThickness;

            // 逐段可用的围墙样式（长度 != 段长时沿墙轴缩放，厚度不缩放）
            List<RegionPrefabEntry> walls = new(cfg.WallPrefabs.Count);
            for (int i = 0; i < cfg.WallPrefabs.Count; i++)
            {
                var entry = cfg.WallPrefabs[i];
                if (entry != null && entry.Key != null && entry.Value.x > 0f) walls.Add(entry);
            }
            if (walls.Count == 0) yield break;

            // 拐角件：有它就四边各让出墙厚（四角由它填满），没有就退回"南北段包住四角、东西墙内缩一段"
            List<RegionPrefabEntry> corners = new();
            if (cfg.CornerPrefabs != null)
            {
                for (int i = 0; i < cfg.CornerPrefabs.Count; i++)
                {
                    var entry = cfg.CornerPrefabs[i];
                    if (entry != null && entry.Key != null && entry.Value.x > 0f && entry.Value.y > 0f) corners.Add(entry);
                }
            }
            bool useCorners = corners.Count > 0;
            float insetX = useCorners ? thickness : 0f;
            float insetZ = useCorners ? thickness : moduleL;

            // 各边沿墙轴的起点与长度：side 0/1 走 X 轴，side 2/3 走 Z 轴
            float spanX = 2f * halfW - 2f * insetX;
            float spanZ = 2f * halfD - 2f * insetZ;
            float startX = -halfW + insetX;
            float startZ = -halfD + insetZ;

            float SpanStart(int side) => side < 2 ? startX : startZ;
            float SpanLength(int side) => side < 2 ? spanX : spanZ;

            // 段数按可用区间重算：段长贴着模数，且无角件时与 nW / nD-2 完全一致
            int SlotCount(int side)
            {
                float span = SpanLength(side);
                if (span <= 0f) return 0;
                return Mathf.Max(1, Mathf.RoundToInt(span / moduleL));
            }

            float SegLen(int side)
            {
                int slots = SlotCount(side);
                return slots > 0 ? SpanLength(side) / slots : 0f;
            }

            // 第 slot 段的中心（本地坐标）
            Vector3 SlotPos(int side, float slot)
            {
                float along = SpanStart(side) + SegLen(side) * (slot + 0.5f);
                return side switch
                {
                    0 => new Vector3(along, 0f, halfD - thickness * 0.5f),
                    1 => new Vector3(along, 0f, -halfD + thickness * 0.5f),
                    2 => new Vector3(-halfW + thickness * 0.5f, 0f, along),
                    _ => new Vector3(halfW - thickness * 0.5f, 0f, along)
                };
            }

            bool[][] occupied = new bool[MaxEntranceSides][];
            occupied[0] = new bool[SlotCount(0)];
            occupied[1] = new bool[SlotCount(1)];
            occupied[2] = new bool[SlotCount(2)];
            occupied[3] = new bool[SlotCount(3)];

            // 入口专用占用表（入口自身 + 两侧各一段间距），围墙那圈不读它 ⇒ 间距里仍会被墙填上
            bool[][] entranceSlots = new bool[MaxEntranceSides][];
            entranceSlots[0] = new bool[SlotCount(0)];
            entranceSlots[1] = new bool[SlotCount(1)];
            entranceSlots[2] = new bool[SlotCount(2)];
            entranceSlots[3] = new bool[SlotCount(3)];

            int[] sideOrder = { 0, 1, 2, 3 };
            for (int i = sideOrder.Length - 1; i > 0; i--)
            {
                int j = rnd.Next(i + 1);
                int tmp = sideOrder[i];
                sideOrder[i] = sideOrder[j];
                sideOrder[j] = tmp;
            }

            int placedParts = 0;
            float frameStart = Time.realtimeSinceStartup;
            List<RegionPrefabEntry> entrances = new();
            if (cfg.EntrancePrefabs != null)
            {
                for (int i = 0; i < cfg.EntrancePrefabs.Count; i++)
                {
                    var entry = cfg.EntrancePrefabs[i];
                    if (entry != null && entry.Key != null && entry.Value.x > 0f) entrances.Add(entry);
                }
            }

            if (entrances.Count > 0 && cfg.EntranceCount > 0)
            {
                // 入口数按四条边均摊：填 4 = 每边 1 个，多出来的按洗过的边序依次各加 1
                int total = Mathf.Clamp(cfg.EntranceCount, 0, MaxEntrances);
                int basePerSide = total / MaxEntranceSides;
                int[] quota = new int[MaxEntranceSides];
                for (int s = 0; s < MaxEntranceSides; s++) quota[s] = basePerSide;
                for (int r = 0; r < total % MaxEntranceSides; r++) ++quota[sideOrder[r]];

                for (int t = 0; t < MaxEntranceSides; t++)
                {
                    int side = sideOrder[t];
                    int slotCount = SlotCount(side);
                    if (slotCount < 3) continue;   // 这条边太短，开不了口

                    for (int e = 0; e < quota[side]; e++)
                    {
                        RegionPrefabEntry entrance = PickWeighted(entrances, rnd);
                        float entranceLength = entrance.Value.x;
                        int useK = Mathf.Clamp(
                            Mathf.RoundToInt(entranceLength / Mathf.Max(0.01f, SegLen(side))), 1, slotCount - 2);
                        // 入口不许贴围墙拐角：两端各留几槽（拐角由南北墙段整段覆盖）
                        int gap = Mathf.Clamp((slotCount - useK) / 3, 0, EntranceCornerGap);
                        // 用"入口专用占用表"查空槽：里面已把上一个入口两侧各 1 段也标上，两次只能隔一段
                        int startSlot = FindFreeRun(entranceSlots[side], slotCount, useK, rnd, gap);
                        if (startSlot < 0) break;   // 这条边挤不下更多口了

                        for (int slot = startSlot; slot < startSlot + useK; slot++) occupied[side][slot] = true;
                        // 入口两侧各留一段间距，避免两个门贴在一起
                        for (int slot = startSlot - 1; slot <= startSlot + useK; slot++)
                        {
                            if (slot >= 0 && slot < slotCount) entranceSlots[side][slot] = true;
                        }

                        Vector3 first = SlotPos(side, startSlot);
                        Vector3 last = SlotPos(side, startSlot + useK - 1);
                        Vector3 localPos = (first + last) * 0.5f;
                        // 缩放走预制体本地 X（沿墙长度轴）：预制体自己会跟着 yaw 转，四边都用同一个轴
                        float lengthScale = useK * SegLen(side) / entranceLength;

                        float sideYaw = GetSideYaw(side);
                        InstantiatePart(ctx, entrance.Key, localPos, sideYaw, new Vector3(lengthScale, 1f, 1f));
                        RecordFootprint(ctx, RegionFootprintKind.Wall, localPos,
                            new Vector2(entrance.Value.x * lengthScale, entrance.Value.y), sideYaw);
                        ++placedParts;
                        if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                        {
                            yield return null;
                            frameStart = Time.realtimeSinceStartup;
                        }
                    }
                }
            }

            for (int side = 0; side < MaxEntranceSides; side++)
            {
                int slotCount = SlotCount(side);
                float segLen = SegLen(side);
                if (segLen <= 0f) continue;

                for (int slot = 0; slot < slotCount; slot++)
                {
                    if (occupied[side][slot]) continue;

                    Vector3 localPos = SlotPos(side, slot);
                    // 逐段按权重抽样式：整圈能把列表里的每一种围墙都用上（长度与段长不符的段沿墙轴缩放）
                    RegionPrefabEntry wall = PickWeighted(walls, rnd);
                    float segScale = segLen / wall.Value.x;
                    float wallYaw = GetSideYaw(side);
                    InstantiatePart(ctx, wall.Key, localPos, wallYaw, new Vector3(segScale, 1f, 1f));
                    RecordFootprint(ctx, RegionFootprintKind.Wall, localPos,
                        new Vector2(segLen, wall.Value.y), wallYaw);
                    ++placedParts;
                    if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                    {
                        yield return null;
                        frameStart = Time.realtimeSinceStartup;
                    }
                }
            }

            if (!useCorners) yield break;

            // 四角：占地缩放到 墙厚 × 墙厚，yaw 顺时针 0/90/180/270，L 形角件按这个朝向对齐
            float cornerX = halfW - thickness * 0.5f;
            float cornerZ = halfD - thickness * 0.5f;
            Vector3[] cornerPos =
            {
                new(-cornerX, 0f, cornerZ), new(cornerX, 0f, cornerZ),
                new(cornerX, 0f, -cornerZ), new(-cornerX, 0f, -cornerZ)
            };
            float[] cornerYaw = { 0f, 90f, 180f, 270f };

            for (int c = 0; c < cornerPos.Length; c++)
            {
                RegionPrefabEntry corner = PickWeighted(corners, rnd);
                InstantiatePart(ctx, corner.Key, cornerPos[c], cornerYaw[c],
                    new Vector3(thickness / corner.Value.x, 1f, thickness / corner.Value.y));
                RecordFootprint(ctx, RegionFootprintKind.Wall, cornerPos[c],
                    new Vector2(thickness, thickness), cornerYaw[c]);
                ++placedParts;
                if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                {
                    yield return null;
                    frameStart = Time.realtimeSinceStartup;
                }
            }
        }

        /// <summary>在占用表里找一段长度为 <paramref name="length"/> 的连续空槽（随机起点扫描），找不到返回 -1。
        /// <para><paramref name="edgeGap"/>：两端各留几槽不占，避免入口贴到围墙拐角。</para></summary>
        private static int FindFreeRun(bool[] occupied, int count, int length, System.Random rnd, int edgeGap = 0)
        {
            int lo = Mathf.Max(0, edgeGap);
            int hi = count - length - lo;      // 最后一个允许的起点
            if (length <= 0 || hi < lo) return -1;

            int span = hi - lo + 1;
            int start = rnd.Next(span);
            for (int offset = 0; offset < span; offset++)
            {
                int s = lo + (start + offset) % span;

                bool free = true;
                for (int i = 0; i < length; i++)
                {
                    if (occupied[s + i])
                    {
                        free = false;
                        break;
                    }
                }
                if (free) return s;
            }

            return -1;
        }

        /// <summary>地标块：每个预落块本体就是一栋地标（20×20 / 50×20 / 50×50），周围单格路缘已由模板拼图铺好。</summary>
        private static IEnumerator FillLandmarks(RegionLayoutContext ctx)
        {
            List<RegionLandmarkBlock> blocks = ctx.LandmarkBlocks;
            if (blocks == null || blocks.Count == 0) yield break;

            float frameStart = Time.realtimeSinceStartup;
            for (int b = 0; b < blocks.Count; b++)
            {
                RegionLandmarkBlock block = blocks[b];
                if (block.Prefab == null) continue;
                Vector3 localCenter = new(
                    ctx.GridOriginX + (block.X + block.W * 0.5f) * CellSize,
                    0f,
                    ctx.GridOriginZ + (block.Z + block.H * 0.5f) * CellSize);
                bool square = Mathf.Abs(block.Width - block.Height) < 0.1f;
                bool rotated = Mathf.Abs(Mathf.Repeat(block.YawDeg, 180f)) > 45f;
                float localYaw = PickStreetFacingYaw(ctx, localCenter.x, localCenter.z,
                    block.W * CellSize, block.H * CellSize, square, rotated, block.FrontYawOffset, ctx.Rnd);
                Vector3 worldPos = ctx.Root.TransformPoint(localCenter);
                // 已被任务点占位命中 ⇒ 省略实例化，保留计数/随机流与延迟清除兜底
                bool cleared = RegionBuildingRegistry.HasPendingClears
                    && RegionBuildingRegistry.WouldClear(new Vector2(worldPos.x, worldPos.z),
                        new Vector2(block.Width * 0.5f, block.Height * 0.5f), ctx.RotationDeg + localYaw, false);
                if (!cleared)
                {
                    GameObject instance = InstantiatePart(ctx, block.Prefab, localCenter, localYaw, Vector3.one);
                    RecordFootprint(ctx, RegionFootprintKind.Prefab, localCenter,
                        new Vector2(block.Width, block.Height), localYaw);
                    ctx.OnBuildingPlaced?.Invoke(instance, new Vector2(worldPos.x, worldPos.z),
                        new Vector2(block.Width * 0.5f, block.Height * 0.5f), false);
                }
                ++ctx.LandmarkCount;
                ++ctx.BuildingCount;
                if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                {
                    yield return null;
                    frameStart = Time.realtimeSinceStartup;
                }
            }

            NetSyncLog.LoadLog("区域", $"地标 {ctx.LandmarkCount} 个（地标区块模板）");
        }

        /// <summary>沿街件：每个路格朝相邻建筑格的边强制放件（长度沿街、进深伸入建筑格），只叠加视觉、不占地面；
        /// 街角件放在横纵道路交汇路格的四象限角，同样不占地面。表为空直接跳过。</summary>
        private static IEnumerator FillStreetProps(RegionLayoutContext ctx)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            if (ctx.Occ == null) yield break;

            List<RegionPrefabEntry> sides = ValidEntries(cfg.StreetSidePrefabs);
            List<RegionPrefabEntry> cornerProps = ValidEntries(cfg.StreetCornerPrefabs);
            if (sides.Count == 0 && cornerProps.Count == 0) yield break;

            RegionTileKind[,] tiles = ctx.TileCells;
            int n = ctx.GridW;
            int m = ctx.GridD;
            if (tiles == null || n <= 0 || m <= 0) yield break;

            float spacing = Mathf.Max(0f, cfg.StreetSideSpacing);
            float half = CellSize * 0.5f;
            int placed = 0;
            float frameStart = Time.realtimeSinceStartup;

            for (int x = 0; x < n && placed < MaxStreetProps; x++)
            {
                for (int z = 0; z < m && placed < MaxStreetProps; z++)
                {
                    if (tiles[x, z] != RegionTileKind.Road) continue;
                    float cx = ctx.GridOriginX + (x + 0.5f) * CellSize;
                    float cz = ctx.GridOriginZ + (z + 0.5f) * CellSize;

                    // 沿街件：朝建筑/地标格或围墙外侧（格阵外）的边都铺，只跳过朝道路的边
                    for (int dir = 0; sides.Count > 0 && dir < 4 && placed < MaxStreetProps; dir++)
                    {
                        int nx = x + (dir == 0 ? 1 : dir == 1 ? -1 : 0);
                        int nz = z + (dir == 2 ? 1 : dir == 3 ? -1 : 0);
                        bool outside = nx < 0 || nz < 0 || nx >= n || nz >= m;
                        if (!outside && tiles[nx, nz] == RegionTileKind.Road) continue;

                        float cursor = 0f;
                        while (cursor < CellSize - 1f && placed < MaxStreetProps)
                        {
                            RegionPrefabEntry entry = PickWeighted(sides, ctx.Rnd);
                            float len = Mathf.Max(1f, entry.Value.x);
                            float depth = Mathf.Max(1f, entry.Value.y);
                            if (cursor + len > CellSize) break;

                            float along = cursor + len * 0.5f - half;
                            bool eastWest = dir < 2;
                            float px = eastWest ? cx + (dir == 0 ? 1f : -1f) * (half + depth * 0.5f) : cx + along;
                            float pz = eastWest ? cz + along : cz + (dir == 2 ? 1f : -1f) * (half + depth * 0.5f);

                            // 正面朝道路中心：+X 侧件朝 -X、-X 侧件朝 +X、+Z 侧件朝 -Z、-Z 侧件朝 +Z
                            float targetYaw = dir switch
                            {
                                0 => 270f,
                                1 => 90f,
                                2 => 180f,
                                _ => 0f
                            };
                            float propYaw = Mathf.Repeat(targetYaw - entry.FrontYawOffset, 360f);
                            Vector2 sideHalf = new(len * 0.5f, depth * 0.5f);
                            Vector3 propLocalPos = new(px, 0f, pz);
                            if (!ClearedByPendingMission(ctx, propLocalPos, propYaw, sideHalf, true))
                            {
                                GameObject sideInstance = InstantiatePart(ctx, entry.Key, propLocalPos, propYaw, Vector3.one);
                                NotifyPartPlaced(ctx, sideInstance, sideHalf);
                                RecordFootprint(ctx, RegionFootprintKind.Prefab, propLocalPos,
                                    new Vector2(len, depth), propYaw);
                            }
                            ++ctx.StreetPropCount;
                            ++placed;
                            if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                            {
                                yield return null;
                                frameStart = Time.realtimeSinceStartup;
                            }
                            cursor += len + spacing;
                        }
                    }

                    // 街角件：横纵道路都有的路格，四个象限角各试一件
                    if (cornerProps.Count == 0) continue;
                    bool hasX = IsRoadCell(tiles, n, m, x + 1, z) || IsRoadCell(tiles, n, m, x - 1, z);
                    bool hasZ = IsRoadCell(tiles, n, m, x, z + 1) || IsRoadCell(tiles, n, m, x, z - 1);
                    if (!hasX || !hasZ) continue;

                    for (int q = 0; q < 4 && placed < MaxStreetProps; q++)
                    {
                        float signX = q == 1 || q == 2 ? -1f : 1f;
                        float signZ = q >= 2 ? -1f : 1f;
                        RegionPrefabEntry entry = PickWeighted(cornerProps, ctx.Rnd);
                        float w = Mathf.Max(1f, entry.Value.x);
                        float d = Mathf.Max(1f, entry.Value.y);
                        float px = cx + signX * (half + w * 0.5f);
                        float pz = cz + signZ * (half + d * 0.5f);

                        // 街角件正面斜向路口中心
                        float toCenterYaw = Mathf.Atan2(-signX, -signZ) * Mathf.Rad2Deg;
                        float cornerYaw = Mathf.Repeat(toCenterYaw - entry.FrontYawOffset, 360f);
                        Vector2 cornerHalf = new(w * 0.5f, d * 0.5f);
                        Vector3 cornerLocalPos = new(px, 0f, pz);
                        if (!ClearedByPendingMission(ctx, cornerLocalPos, cornerYaw, cornerHalf, true))
                        {
                            GameObject cornerInstance = InstantiatePart(ctx, entry.Key, cornerLocalPos, cornerYaw, Vector3.one);
                            NotifyPartPlaced(ctx, cornerInstance, cornerHalf);
                            RecordFootprint(ctx, RegionFootprintKind.Prefab, cornerLocalPos,
                                new Vector2(w, d), cornerYaw);
                        }
                        ++ctx.StreetPropCount;
                        ++placed;
                        if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                        {
                            yield return null;
                            frameStart = Time.realtimeSinceStartup;
                        }
                    }
                }
            }
        }

        /// <summary>建筑填满：在已标好道路与地标占位的 1m 网格上从一个角逐格扫描，每格只在"当前放得下"的条目里抽一栋，
        /// 放不下就把该格标占跳过 ⇒ 街区被无缝填满，且所有楼正交对齐（朝向 = 区域旋转）。</summary>
        private static IEnumerator FillBuildings(RegionLayoutContext ctx, float hw, float hd)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            bool[,] occ = ctx.Occ;
            if (occ == null) yield break;

            List<RegionPrefabEntry> candidates = ValidEntries(cfg.BuildingPrefabs);
            if (candidates.Count == 0)
            {
                Debug.LogWarning("[区域] 未配建筑预制体，本次只铺道路与地标");
                yield break;
            }

            float halfW = ctx.HalfW;
            float halfD = ctx.HalfD;
            int gw = ctx.OccW;
            int gd = ctx.OccD;

            // 栋数上限按区域面积给（平均每栋占 AreaPerBuilding 平方米），避免大地图被一个常数卡成千篇一律的稀城
            int maxBuildings = Mathf.Clamp(
                Mathf.RoundToInt(2f * halfW * 2f * halfD / AreaPerBuilding), MinBuildings, MaxBuildings);

            // 填充率分母：地标与道路已经占掉的格子不算可用面积
            ctx.BuildingArea = 0;
            ctx.BuildingCapacity = 0;
            for (int x = 0; x < gw; x++)
            {
                for (int z = 0; z < gd; z++)
                {
                    if (!occ[x, z]) ++ctx.BuildingCapacity;
                }
            }

            // 每格只在"当前放得下"的条目里抽：非方形建筑同时尝试旋转 90° 的占位，抽出来必然能放
            List<RegionPrefabEntry> fits = new(candidates.Count * 2);
            List<bool> fitRotated = new(candidates.Count * 2);
            bool stop = false;
            float frameStart = Time.realtimeSinceStartup;

            for (int i = 0; i < gw && !stop; i++)
            {
                for (int j = 0; j < gd && !stop; j++)
                {
                    if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                    {
                        yield return null;
                        frameStart = Time.realtimeSinceStartup;
                    }
                    if (occ[i, j]) continue;

                    fits.Clear();
                    fitRotated.Clear();
                    for (int a = 0; a < candidates.Count; a++)
                    {
                        RegionPrefabEntry candidate = candidates[a];
                        // 占地值本身已含楼间缝隙 ⇒ 一律紧排，不再额外留空
                        int cw = Mathf.Max(1, Mathf.RoundToInt(candidate.Value.x));
                        int cd = Mathf.Max(1, Mathf.RoundToInt(candidate.Value.y));
                        bool square = cw == cd;
                        if (CanPlaceFootprint(occ, i, j, cw, cd, false)
                            && HasDirectFacingRoad(ctx, -halfW + i + cw * 0.5f, -halfD + j + cd * 0.5f,
                                cw, cd, square, false, candidate.FrontYawOffset))
                        {
                            fits.Add(candidate);
                            fitRotated.Add(false);
                        }
                        if (cw != cd && CanPlaceFootprint(occ, i, j, cd, cw, false)
                            && HasDirectFacingRoad(ctx, -halfW + i + cd * 0.5f, -halfD + j + cw * 0.5f,
                                cd, cw, false, true, candidate.FrontYawOffset))
                        {
                            fits.Add(candidate);
                            fitRotated.Add(true);
                        }
                    }

                    if (fits.Count == 0)
                    {
                        occ[i, j] = true;
                        continue;
                    }

                    int pick = PickWeightedIndex(fits, ctx.Rnd);
                    RegionPrefabEntry entry = fits[pick];
                    bool rotated = fitRotated[pick];
                    int localW = Mathf.Max(1, Mathf.RoundToInt(entry.Value.x));
                    int localD = Mathf.Max(1, Mathf.RoundToInt(entry.Value.y));
                    int fw = rotated ? localD : localW;
                    int fd = rotated ? localW : localD;

                    for (int x = i; x < i + fw; x++)
                    {
                        for (int z = j; z < j + fd; z++) occ[x, z] = true;
                    }

                    // 面朝相邻街道；非方形只允许保持占位长宽的两组正交朝向
                    Vector3 localCenter = new(-halfW + i + fw * 0.5f, 0f, -halfD + j + fd * 0.5f);
                    float localYaw = PickStreetFacingYaw(ctx, localCenter.x, localCenter.z,
                        fw, fd, localW == localD, rotated, entry.FrontYawOffset, ctx.Rnd);
                    RecordFootprint(ctx, RegionFootprintKind.Prefab, localCenter,
                        new Vector2(localW, localD), localYaw);
                    Vector3 worldPos = ctx.Root.TransformPoint(localCenter);
                    worldPos.y = ctx.SampleHeightAt(new Vector2(worldPos.x, worldPos.z));
                    Vector2 buildingHalf = new(localW * 0.5f, localD * 0.5f);
                    float worldYaw = ctx.RotationDeg + localYaw;
                    // 已被任务点占位命中 ⇒ 不实例化也不登记；occ/随机流照旧推进，布局与旧版清完后一致
                    bool cleared = RegionBuildingRegistry.HasPendingClears
                        && RegionBuildingRegistry.WouldClear(new Vector2(worldPos.x, worldPos.z),
                            buildingHalf, worldYaw, false);
                    if (!cleared)
                    {
                        GameObject instance = Instantiate(entry.Key, worldPos,
                            Quaternion.Euler(0f, worldYaw, 0f), ctx.Root);
                        ctx.OnBuildingPlaced?.Invoke(instance, new Vector2(worldPos.x, worldPos.z),
                            buildingHalf, false);
                    }

                    ++ctx.BuildingCount;
                    ctx.BuildingArea += fw * fd;
                    if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                    {
                        yield return null;
                        frameStart = Time.realtimeSinceStartup;
                    }
                    if (ctx.BuildingCount >= maxBuildings) stop = true;
                }
            }

            float fill = ctx.BuildingCapacity > 0 ? ctx.BuildingArea * 100f / ctx.BuildingCapacity : 0f;
            NetSyncLog.LoadLog("区域", $"建筑填满：{ctx.BuildingCount - ctx.LandmarkCount} 栋、"
                + $"占格 {ctx.BuildingArea}/{ctx.BuildingCapacity}（{fill:F0}%）、"
                + $"{(ctx.BuildingCount >= maxBuildings ? "触到栋数上限" : "填到无空隙")}");
        }

        /// <summary>按 10m 格逐格铺路：四臂=十字、三臂=T 型、两臂相邻=拐角、两臂对直/单臂/孤立=路面件。</summary>
        private static IEnumerator FillRoads(RegionLayoutContext ctx)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            List<RegionPrefabEntry> roads = ValidEntries(cfg.RoadPrefabs);
            // 没配路面预制体 ⇒ 街道只留空档（建筑照旧按空档排布）
            if (roads.Count == 0) yield break;

            RegionTileKind[,] tiles = ctx.TileCells;
            int n = ctx.GridW;
            int m = ctx.GridD;
            if (tiles == null || n <= 0 || m <= 0) yield break;

            List<RegionPrefabEntry> crosses = ValidEntries(cfg.CrossPrefabs);
            List<RegionPrefabEntry> roadCorners = ValidEntries(cfg.RoadCornerPrefabs);
            List<RegionPrefabEntry> tJunctions = ValidEntries(cfg.TJunctionPrefabs);

            int placed = 0;
            float frameStart = Time.realtimeSinceStartup;
            for (int x = 0; x < n && placed < MaxRoadPieces; x++)
            {
                for (int z = 0; z < m && placed < MaxRoadPieces; z++)
                {
                    if (tiles[x, z] != RegionTileKind.Road) continue;
                    bool east = IsRoadCell(tiles, n, m, x + 1, z);
                    bool west = IsRoadCell(tiles, n, m, x - 1, z);
                    bool north = IsRoadCell(tiles, n, m, x, z + 1);
                    bool south = IsRoadCell(tiles, n, m, x, z - 1);
                    int arms = (east ? 1 : 0) | (west ? 2 : 0) | (north ? 4 : 0) | (south ? 8 : 0);

                    Vector3 localPos = new(
                        ctx.GridOriginX + (x + 0.5f) * CellSize,
                        0.07f,
                        ctx.GridOriginZ + (z + 0.5f) * CellSize);

                    if (arms == 15)
                    {
                        PlaceCross(ctx, roads, crosses, localPos);
                    }
                    else if (arms == 11 || arms == 14 || arms == 7 || arms == 13)
                    {
                        // 缺臂方向：+Z→0、+X→90、-Z→180、-X→270（与三交叉件"断头从 -Z 接入"的约定对齐）
                        float yaw = arms switch
                        {
                            11 => 0f,
                            14 => 90f,
                            7 => 180f,
                            _ => 270f
                        };
                        PlaceTJunction(ctx, roads, crosses, tJunctions, localPos, yaw);
                    }
                    else if (arms == 3 || arms == 12)
                    {
                        PlaceRoadPiece(ctx, roads, localPos, arms == 3 ? 0f : 90f);
                    }
                    else if (arms == 5 || arms == 9 || arms == 10 || arms == 6)
                    {
                        // 两臂相邻：+X+Z→0、+X-Z→90、-X-Z→180、-X+Z→270（拐角件两臂朝本地 +X/+Z）
                        float yaw = arms switch
                        {
                            5 => 0f,
                            9 => 90f,
                            10 => 180f,
                            _ => 270f
                        };
                        PlaceRoadCorner(ctx, roads, crosses, roadCorners, localPos, yaw);
                    }
                    else
                    {
                        // 单臂/孤立：路面件收头，沿臂方向摆
                        PlaceRoadPiece(ctx, roads, localPos, (arms == 4 || arms == 8) ? 90f : 0f);
                    }

                    ++placed;
                    if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                    {
                        yield return null;
                        frameStart = Time.realtimeSinceStartup;
                    }
                }
            }
        }

        private static bool IsRoadCell(RegionTileKind[,] tiles, int n, int m, int x, int z)
        {
            return x >= 0 && z >= 0 && x < n && z < m && tiles[x, z] == RegionTileKind.Road;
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

        /// <summary>放一格路面件（10m 长）：长度按格宽缩放，宽度按配置街宽缩放。</summary>
        private static void PlaceRoadPiece(RegionLayoutContext ctx, List<RegionPrefabEntry> roads, Vector3 localPos,
            float localYawDeg)
        {
            RegionPrefabEntry entry = PickWeighted(roads, ctx.Rnd);
            float sw = ctx.Cfg.StreetWidth;
            Vector2 half = new(CellSize * 0.5f, sw * 0.5f);
            if (ClearedByPendingMission(ctx, localPos, localYawDeg, half, true)) return;
            GameObject instance = InstantiatePart(ctx, entry.Key, localPos, localYawDeg,
                new Vector3(CellSize / entry.Value.x, 1f, sw / entry.Value.y));
            NotifyPartPlaced(ctx, instance, half);
        }

        /// <summary>放一块路口预制体：占地缩放到街宽 × 街宽；没配路口预制体时用路面预制体补这个方块。</summary>
        private static void PlaceCross(RegionLayoutContext ctx, List<RegionPrefabEntry> roads,
            List<RegionPrefabEntry> crosses, Vector3 localPos)
        {
            RegionPrefabEntry entry = crosses.Count > 0 ? PickWeighted(crosses, ctx.Rnd) : PickWeighted(roads, ctx.Rnd);
            float sw = ctx.Cfg.StreetWidth;
            Vector2 half = new(sw * 0.5f, sw * 0.5f);
            if (ClearedByPendingMission(ctx, localPos, 0f, half, true)) return;
            GameObject instance = InstantiatePart(ctx, entry.Key, localPos, 0f,
                new Vector3(sw / entry.Value.x, 1f, sw / entry.Value.y));
            NotifyPartPlaced(ctx, instance, half);
        }

        /// <summary>放一块三交叉路口（T 型）预制体：占地缩放到街宽 × 街宽；没配三叉表时退回十字路口那套。</summary>
        /// <param name="localYawDeg">按预制体"贯通路沿本地 X、断头路从本地 -Z 接入"的约定补的角度</param>
        private static void PlaceTJunction(RegionLayoutContext ctx, List<RegionPrefabEntry> roads,
            List<RegionPrefabEntry> crosses, List<RegionPrefabEntry> tJunctions, Vector3 localPos, float localYawDeg)
        {
            if (tJunctions.Count == 0)
            {
                PlaceCross(ctx, roads, crosses, localPos);
                return;
            }

            RegionPrefabEntry entry = PickWeighted(tJunctions, ctx.Rnd);
            float sw = ctx.Cfg.StreetWidth;
            Vector2 half = new(sw * 0.5f, sw * 0.5f);
            if (ClearedByPendingMission(ctx, localPos, localYawDeg, half, true)) return;
            GameObject instance = InstantiatePart(ctx, entry.Key, localPos, localYawDeg,
                new Vector3(sw / entry.Value.x, 1f, sw / entry.Value.y));
            NotifyPartPlaced(ctx, instance, half);
        }

        /// <summary>放环路拐角（两条垂直道路的 L 型交口）：占地缩放到街宽 × 街宽；没配拐角预制体时沿用十字路口那套。</summary>
        /// <param name="localYawDeg">按预制体"两条路臂分别朝本地 +X / +Z"的约定补的角度：(-X,-Z)=0、(-X,+Z)=90、(+X,+Z)=180、(+X,-Z)=270</param>
        private static void PlaceRoadCorner(RegionLayoutContext ctx, List<RegionPrefabEntry> roads,
            List<RegionPrefabEntry> crosses, List<RegionPrefabEntry> roadCorners, Vector3 localPos, float localYawDeg)
        {
            if (roadCorners.Count == 0)
            {
                PlaceCross(ctx, roads, crosses, localPos);
                return;
            }

            RegionPrefabEntry entry = PickWeighted(roadCorners, ctx.Rnd);
            float sw = ctx.Cfg.StreetWidth;
            Vector2 half = new(sw * 0.5f, sw * 0.5f);
            if (ClearedByPendingMission(ctx, localPos, localYawDeg, half, true)) return;
            GameObject instance = InstantiatePart(ctx, entry.Key, localPos, localYawDeg,
                new Vector3(sw / entry.Value.x, 1f, sw / entry.Value.y));
            NotifyPartPlaced(ctx, instance, half);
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

        /// <summary>按相邻道路方向选建筑朝向：结合 FrontYawOffset 把预制体实际正面转向路，优先面朝路更长/贴路更多的街，并保持占位长宽不变。</summary>
        private static float PickStreetFacingYaw(RegionLayoutContext ctx, float cx, float cz, float fw, float fd,
            bool square, bool rotated, float frontYawOffset, System.Random rnd)
        {
            // 第一遍只看直接相邻的道路：有直接临街面就绝不朝被建筑挡住的方向
            float bestScore = -1f;
            float chosen = 0f;
            int ties = 0;
            for (int k = 0; k < 4; k++)
            {
                if (!square)
                {
                    // 非方形只能选保持占位长宽的两组正交朝向
                    if (!rotated && (k == 1 || k == 3)) continue;
                    if (rotated && (k == 0 || k == 2)) continue;
                }

                float yaw = k * 90f;
                int side = Mathf.RoundToInt(Mathf.Repeat(yaw + frontYawOffset, 360f) / 90f) & 3;
                int hits = CountDirectRoadAlongSide(ctx, cx, cz, fw, fd, side);
                if (hits <= 0) continue;
                float sideLength = (side & 1) == 0 ? fw : fd;
                float score = hits * sideLength;
                if (score > bestScore + 0.01f)
                {
                    bestScore = score;
                    chosen = yaw;
                    ties = 1;
                }
                else if (Mathf.Abs(score - bestScore) <= 0.01f)
                {
                    ++ties;
                    if (rnd.Next(ties) == 0) chosen = yaw;
                }
            }

            if (bestScore >= 0f) return chosen;

            // 第二遍：地标等没有直接临街面的情况，按离街区最近的道路方向打分
            bestScore = -1f;
            ties = 0;
            for (int k = 0; k < 4; k++)
            {
                if (!square)
                {
                    if (!rotated && (k == 1 || k == 3)) continue;
                    if (rotated && (k == 0 || k == 2)) continue;
                }

                float yaw = k * 90f;
                int side = Mathf.RoundToInt(Mathf.Repeat(yaw + frontYawOffset, 360f) / 90f) & 3;
                float reach = RoadReachScore(ctx, cx, cz, fw, fd, side);
                if (reach <= 0f) continue;
                float sideLength = (side & 1) == 0 ? fw : fd;
                float score = reach * sideLength;
                if (score > bestScore + 0.01f)
                {
                    bestScore = score;
                    chosen = yaw;
                    ties = 1;
                }
                else if (Mathf.Abs(score - bestScore) <= 0.01f)
                {
                    ++ties;
                    if (rnd.Next(ties) == 0) chosen = yaw;
                }
            }

            if (bestScore >= 0f) return chosen;

            // 仍没有结果时随机正交朝向，避免全城统一
            if (square) return rnd.Next(4) * 90f;
            return rotated ? (rnd.Next(2) == 0 ? 90f : 270f) : (rnd.Next(2) == 0 ? 0f : 180f);
        }

        /// <summary>候选朝向里是否存在直接贴路（正面外第一格就是道路）的选择；用于放建筑时剔除只能朝内部的内部格。</summary>
        private static bool HasDirectFacingRoad(RegionLayoutContext ctx, float cx, float cz, float fw, float fd,
            bool square, bool rotated, float frontYawOffset)
        {
            for (int k = 0; k < 4; k++)
            {
                if (!square)
                {
                    if (!rotated && (k == 1 || k == 3)) continue;
                    if (rotated && (k == 0 || k == 2)) continue;
                }

                float yaw = k * 90f;
                int side = Mathf.RoundToInt(Mathf.Repeat(yaw + frontYawOffset, 360f) / 90f) & 3;
                if (CountDirectRoadAlongSide(ctx, cx, cz, fw, fd, side) > 0) return true;
            }

            return false;
        }

        /// <summary>某条边外紧邻格中直接是道路的采样点数（只查紧贴外侧一格）。</summary>
        private static int CountDirectRoadAlongSide(RegionLayoutContext ctx, float cx, float cz, float fw, float fd,
            int side)
        {
            RegionTileKind[,] tiles = ctx.TileCells;
            if (tiles == null) return 0;
            int n = ctx.GridW;
            int m = ctx.GridD;
            bool zSide = (side & 1) == 0;
            float halfNormal = zSide ? fd * 0.5f : fw * 0.5f;
            float halfAlong = zSide ? fw * 0.5f : fd * 0.5f;
            int hits = 0;
            for (int k = 0; k < 3; k++)
            {
                float along = (0.25f + 0.25f * k - 0.5f) * 2f * halfAlong;
                float lx, lz;
                switch (side)
                {
                    case 0:
                        lx = cx + along;
                        lz = cz + halfNormal + CellSize * 0.5f;
                        break;
                    case 1:
                        lx = cx + halfNormal + CellSize * 0.5f;
                        lz = cz + along;
                        break;
                    case 2:
                        lx = cx + along;
                        lz = cz - halfNormal - CellSize * 0.5f;
                        break;
                    default:
                        lx = cx - halfNormal - CellSize * 0.5f;
                        lz = cz + along;
                        break;
                }

                int cellX = Mathf.FloorToInt((lx - ctx.GridOriginX) / CellSize);
                int cellZ = Mathf.FloorToInt((lz - ctx.GridOriginZ) / CellSize);
                if (cellX >= 0 && cellZ >= 0 && cellX < n && cellZ < m
                    && tiles[cellX, cellZ] == RegionTileKind.Road) ++hits;
            }

            return hits;
        }

        /// <summary>某条边朝外能摸到街道的评分：沿边 3 个采样点各自沿法线逐格找最近道路，越近权重越高；
        /// 用于让不直接贴路的内部建筑也朝向街区外侧最近的道路，而不是随机朝内。</summary>
        private static float RoadReachScore(RegionLayoutContext ctx, float cx, float cz, float fw, float fd, int side)
        {
            RegionTileKind[,] tiles = ctx.TileCells;
            if (tiles == null) return 0f;
            int n = ctx.GridW;
            int m = ctx.GridD;
            bool zSide = (side & 1) == 0;
            float halfNormal = zSide ? fd * 0.5f : fw * 0.5f;
            float halfAlong = zSide ? fw * 0.5f : fd * 0.5f;
            int stepX = side == 1 ? 1 : side == 3 ? -1 : 0;
            int stepZ = side == 0 ? 1 : side == 2 ? -1 : 0;
            const int MaxScanCells = 8;
            float score = 0f;
            for (int k = 0; k < 3; k++)
            {
                float along = (0.25f + 0.25f * k - 0.5f) * 2f * halfAlong;
                float lx, lz;
                switch (side)
                {
                    case 0:
                        lx = cx + along;
                        lz = cz + halfNormal + CellSize * 0.5f;
                        break;
                    case 1:
                        lx = cx + halfNormal + CellSize * 0.5f;
                        lz = cz + along;
                        break;
                    case 2:
                        lx = cx + along;
                        lz = cz - halfNormal - CellSize * 0.5f;
                        break;
                    default:
                        lx = cx - halfNormal - CellSize * 0.5f;
                        lz = cz + along;
                        break;
                }

                int cellX = Mathf.FloorToInt((lx - ctx.GridOriginX) / CellSize);
                int cellZ = Mathf.FloorToInt((lz - ctx.GridOriginZ) / CellSize);
                for (int dist = 1; dist <= MaxScanCells; dist++)
                {
                    if (cellX < 0 || cellZ < 0 || cellX >= n || cellZ >= m) break;
                    if (tiles[cellX, cellZ] == RegionTileKind.Road)
                    {
                        score += 1f / dist;
                        break;
                    }

                    cellX += stepX;
                    cellZ += stepZ;
                }
            }

            return score;
        }

        private static float GetSideYaw(int side)
        {
            // 0=北(+Z) / 1=南(-Z) / 2=西(-X) / 3=东(+X)：东西两边的 ±90 与预制体朝向反了，这里按实测对调
            return side switch
            {
                0 => 0f,
                1 => 180f,
                2 => 270f,
                _ => 90f
            };
        }

    }
}
