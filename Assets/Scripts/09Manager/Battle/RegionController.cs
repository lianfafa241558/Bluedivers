using System.Collections;
using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.Data;
using FPSGame.GameContract;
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
        private const float ClearMargin = 2f;
        private const float MinBlockSize = 8f;
        private const float MinRoadPiece = 0.2f;
        private const int MaxEntranceSides = 4;
        private const int MaxEntrances = 8;
        private const int EntranceCornerGap = 2;
        private const int MinBuildings = 120;
        private const int MaxBuildings = 900;
        private const float AreaPerBuilding = 200f;
        private const int YieldStep = 16;
        private const int CandidateCount = 8;
        private const float CenterClearance = 40f;
        private const float CoverCenterPenalty = 1e6f;

        /// <summary>这些主任务不需要区域（所有区域通用），把枚举填进这里即可，例如 <c>MissionEnum.Annihilation</c>。</summary>
        private static readonly MissionEnum[] ExcludedMainMissions = new MissionEnum[] { MissionEnum.Defend, MissionEnum.Eradicate };

        private static Vector2 _center;
        private static float _rotationDeg;
        private static Vector2 _halfSize;
        private static float _wallThickness;
        private static bool _hasRegion;
        private static int _maxInnerMissionSize;

        private MapRoot _mapRoot;
        private int _buildingCount;

        /// <summary>初始化是否已走完（无区域配置也会置 true）。</summary>
        public bool IsInitialized { get; private set; }

        /// <summary>用数据生成模式的地图根启动区域生成。</summary>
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
            IsInitialized = false;
            RegionBuildingRegistry.Clear();
            StartCoroutine(InitializeAsync());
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

            // 区域根节点 yaw 为正，这里套同角度逆矩阵（x′ = x·cosθ − z·sinθ，z′ = x·sinθ + z·cosθ）
            float rad = _rotationDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad), sin = Mathf.Sin(rad);
            float dx = worldPos.x - _center.x, dz = worldPos.z - _center.y;
            float lx = dx * cos - dz * sin;
            float lz = dx * sin + dz * cos;
            return Mathf.Abs(lx) <= _halfSize.x + margin && Mathf.Abs(lz) <= _halfSize.y + margin;
        }

        /// <summary>任务点能否落在该位置。临时口径：区域内部一律不刷任务点（专心调区域布局）。
        /// <para>恢复时改回：尺寸超过 <see cref="AdditionalFactorData_SO.MaxInnerMissionSize"/> 的只能整体落在区域外，
        /// 允许的小任务点若与区域相交，必须整个圆都在围墙以内。</para></summary>
        public static bool AllowsMission(Vector2 pos, int size)
        {
            if (!_hasRegion) return true;

            return !Contains(new Vector3(pos.x, 0f, pos.y), size);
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
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            int nW = 0, nD = 0;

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

                _halfSize = new Vector2(nW * moduleL * 0.5f, nD * moduleL * 0.5f);
                _center = PickCenter(rnd, rect, halfX, halfZ);

                // ClearInRectXZ 只支持轴对齐矩形，故用旋转外接盒多清四角，避免旋转矩形内残留地表物。
                TerrainClearer.ClearInRectXZ(
                    new Vector3(_center.x, rect.center.y, _center.y),
                    new Vector2(halfX + ClearMargin, halfZ + ClearMargin),
                    TerrainClearTarget.All);
                TerrainClearer.Flush();

                // 压平到区域**平均**高度，而不是采样中心点高度——中心落在山包上会把整块城抬成爬不上去的台地
                float centerY = TerrainUtils.WSToHeight(_center);
                float targetHeight = SampleMeanHeight(_center);
                Vector2 inner = new(_halfSize.x + _wallThickness, _halfSize.y + _wallThickness);
                Vector2 outer = inner + new Vector2(FlattenFeather, FlattenFeather);
                yield return TerrainUtils.ModifyHeightMapRect(
                    new Vector3(_center.x, centerY, _center.y), inner, outer, centerY - targetHeight, _rotationDeg, true, true);

                GameObject rootGo = new("Region");
                rootGo.transform.SetParent(mapRoot.transform);
                rootGo.transform.position = new Vector3(_center.x, TerrainUtils.WSToHeight(_center), _center.y);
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
                    SampleHeight = TerrainUtils.WSToHeight,
                    OnBuildingPlaced = RegisterBuilding,
                };
                yield return BuildLayout(ctx);
                _buildingCount = ctx.BuildingCount;

                _hasRegion = true;
                string wallInfo = wallPrefab != null ? $"{nW}x{nD} 段围墙" : "无围墙";
                float innerW = _halfSize.x - _wallThickness - cfg.StreetWidth;
                float innerD = _halfSize.y - _wallThickness - cfg.StreetWidth;
                NetSyncLog.LoadLog("区域", $"生成完成：{wallInfo}、{_buildingCount} 栋、旋转 {_rotationDeg}°、"
                    + $"中心 ({_center.x:F0}, {_center.y:F0})、墙厚 {_wallThickness:F1}、街宽 {cfg.StreetWidth}、"
                    + $"可建区半长 ({innerW:F0}, {innerD:F0})、区域内任务点上限 {_maxInnerMissionSize}、耗时 {sw.ElapsedMilliseconds} ms");
            }
            finally
            {
                IsInitialized = true;
            }
        }

        /// <summary>只做布局（围墙/入口/环路/街道/路口/建筑）：不选点、不压平、不建骨架，运行时与编辑器预览共用。</summary>
        public static IEnumerator BuildLayout(RegionLayoutContext ctx)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            if (cfg == null) yield break;

            float hw = ctx.HalfW - ctx.WallThickness - cfg.StreetWidth;
            float hd = ctx.HalfD - ctx.WallThickness - cfg.StreetWidth;
            if (hw <= 0f || hd <= 0f)
            {
                Debug.LogWarning($"[区域] 可建区为空：半宽 {ctx.HalfW:F0} / 半深 {ctx.HalfD:F0} 减去墙厚 "
                    + $"{ctx.WallThickness:F1} 与街宽 {cfg.StreetWidth} 后没有剩余空间");
                yield break;
            }

            if (ctx.WallPrefab != null && ctx.NW > 0 && ctx.ND > 0) yield return BuildBoundary(ctx);

            BuildStreetGrid(hw, hd, cfg, out List<float> streetX, out List<float> streetZ);
            yield return FillRoads(ctx, hw, hd, streetX, streetZ);
            yield return FillBuildings(ctx, hw, hd, streetX, streetZ);
        }

        /// <summary>按街宽与最小建筑边长反推街道网格：街区净空永远放得下最小那栋楼，配得再大也至少切一条街。</summary>
        public static void BuildStreetGrid(float hw, float hd, AdditionalFactorData_SO cfg,
            out List<float> streetX, out List<float> streetZ)
        {
            float minSpan = MinBuildingSpan(cfg);
            float pitch = Mathf.Max(MinBlockSize, cfg.BlockSize);

            int nSX = StreetCount(2f * hw, cfg.StreetWidth, minSpan, pitch);
            int nSZ = StreetCount(2f * hd, cfg.StreetWidth, minSpan, pitch);

            streetX = new List<float>(nSX);
            streetZ = new List<float>(nSZ);
            for (int j = 0; j < nSX; j++) streetX.Add(-hw + 2f * hw * (j + 1) / (nSX + 1));
            for (int j = 0; j < nSZ; j++) streetZ.Add(-hd + 2f * hd * (j + 1) / (nSZ + 1));
        }

        /// <summary>该方向能切几条街：街距 = 街宽 + 最小建筑边长（街区净空放不下楼就别再切）；目标街区尺寸只作上限。</summary>
        private static int StreetCount(float length, float streetWidth, float minSpan, float targetPitch)
        {
            int byFit = Mathf.FloorToInt(length / (streetWidth + minSpan)) - 1;
            int byTarget = Mathf.RoundToInt(length / targetPitch) - 1;

            // 目标街区配得比整块区域还大时也至少切一条（两侧都摆得下一栋楼）
            if (byFit >= 1 && byTarget < 1) byTarget = 1;
            return Mathf.Clamp(byTarget, 0, Mathf.Max(0, byFit));
        }

        /// <summary>建筑表里最小的占地边长（保证街区净空放得下楼）；没配建筑时按 MinBlockSize 的一半。</summary>
        private static float MinBuildingSpan(AdditionalFactorData_SO cfg)
        {
            float span = float.MaxValue;
            if (cfg.BuildingPrefabs != null)
            {
                for (int i = 0; i < cfg.BuildingPrefabs.Count; i++)
                {
                    RegionPrefabEntry entry = cfg.BuildingPrefabs[i];
                    if (entry == null || entry.Key == null || entry.Value.x <= 0f || entry.Value.y <= 0f) continue;
                    span = Mathf.Min(span, Mathf.Min(entry.Value.x, entry.Value.y));
                }
            }

            return span >= float.MaxValue ? MinBlockSize * 0.5f : Mathf.Max(1f, span);
        }

        /// <summary>建筑落地回调：按本局区域朝向登记占地圆。</summary>
        private static void RegisterBuilding(GameObject instance, Vector2 worldXZ, Vector2 halfSize)
        {
            RegionBuildingRegistry.Register(instance, worldXZ, halfSize, _rotationDeg);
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

                        InstantiatePart(ctx, entrance.Key, localPos, GetSideYaw(side), new Vector3(lengthScale, 1f, 1f));
                        ++placedParts;
                        if (placedParts % YieldStep == 0) yield return null;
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
                    InstantiatePart(ctx, wall.Key, localPos, GetSideYaw(side), new Vector3(segScale, 1f, 1f));
                    ++placedParts;
                    if (placedParts % YieldStep == 0) yield return null;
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
                ++placedParts;
                if (placedParts % YieldStep == 0) yield return null;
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

        /// <summary>按 1m 占用网格把街道网格切出的区块填满建筑，并登记建筑占地圆。</summary>
        private static IEnumerator FillBuildings(RegionLayoutContext ctx, float hw, float hd,
            List<float> streetX, List<float> streetZ)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            // 没配建筑预制体 ⇒ 区域只留围墙与街道
            if (cfg.BuildingPrefabs == null || cfg.BuildingPrefabs.Count == 0) yield break;

            float halfW = ctx.HalfW;
            float halfD = ctx.HalfD;

            // 栋数上限按区域面积给（平均每栋占 AreaPerBuilding 平方米），避免大地图被一个常数卡成千篇一律的稀城
            int maxBuildings = Mathf.Clamp(
                Mathf.RoundToInt(2f * halfW * 2f * halfD / AreaPerBuilding), MinBuildings, MaxBuildings);

            int gw = Mathf.RoundToInt(2f * halfW);
            int gd = Mathf.RoundToInt(2f * halfD);
            bool[,] occ = new bool[gw, gd];
            float streetHalf = cfg.StreetWidth * 0.5f;

            for (int i = 0; i < gw; i++)
            {
                float lx = -halfW + i + 0.5f;
                for (int j = 0; j < gd; j++)
                {
                    float lz = -halfD + j + 0.5f;
                    // 墙带（厚 _wallThickness）+ 环形街道（可建区以外一律占位）：否则建筑会长进环路、贴到墙上
                    if (Mathf.Abs(lx) > hw || Mathf.Abs(lz) > hd)
                    {
                        occ[i, j] = true;
                        continue;
                    }

                    for (int s = 0; s < streetX.Count; s++)
                    {
                        if (Mathf.Abs(lx - streetX[s]) <= streetHalf)
                        {
                            occ[i, j] = true;
                            break;
                        }
                    }
                    if (occ[i, j]) continue;

                    for (int s = 0; s < streetZ.Count; s++)
                    {
                        if (Mathf.Abs(lz - streetZ[s]) <= streetHalf)
                        {
                            occ[i, j] = true;
                            break;
                        }
                    }
                }
            }

            List<RegionPrefabEntry> candidates = new();
            for (int i = 0; i < cfg.BuildingPrefabs.Count; i++)
            {
                RegionPrefabEntry entry = cfg.BuildingPrefabs[i];
                if (entry != null && entry.Key != null && entry.Value.x > 0f && entry.Value.y > 0f)
                {
                    candidates.Add(entry);
                }
            }

            // 每格只在"当前放得下"的条目里抽：抽出来必然能放，不会因为反复落空把整片区块空着
            List<RegionPrefabEntry> fits = new(candidates.Count);
            bool stop = false;

            for (int i = 0; i < gw && !stop; i++)
            {
                for (int j = 0; j < gd && !stop; j++)
                {
                    if (occ[i, j]) continue;

                    fits.Clear();
                    for (int a = 0; a < candidates.Count; a++)
                    {
                        RegionPrefabEntry candidate = candidates[a];
                        // 不允许并排的楼：四周留 1m 空位当道路，不与任何建筑/街道边缘贴死
                        int cw = Mathf.Max(1, Mathf.RoundToInt(candidate.Value.x));
                        int cd = Mathf.Max(1, Mathf.RoundToInt(candidate.Value.y));
                        if (CanPlaceFootprint(occ, i, j, cw, cd, !candidate.AllowNeighbor)) fits.Add(candidate);
                    }

                    if (fits.Count == 0)
                    {
                        occ[i, j] = true;
                        continue;
                    }

                    RegionPrefabEntry entry = PickWeighted(fits, ctx.Rnd);
                    int fw = Mathf.Max(1, Mathf.RoundToInt(entry.Value.x));
                    int fd = Mathf.Max(1, Mathf.RoundToInt(entry.Value.y));
                    int pad = entry.AllowNeighbor ? 0 : 1;

                    for (int x = i; x < i + fw; x++)
                    {
                        for (int z = j; z < j + fd; z++) occ[x, z] = true;
                    }

                    // 孤立楼把周围一圈也标成占位：后面再摆别的楼时不会再贴上来
                    for (int x = i - pad; x < i + fw + pad; x++)
                    {
                        for (int z = j - pad; z < j + fd + pad; z++)
                        {
                            if (x >= 0 && x < gw && z >= 0 && z < gd) occ[x, z] = true;
                        }
                    }

                    // 建筑本地朝向固定为 0（世界旋转 = 区域根旋转），footprint 才不会与占位错开。
                    Vector3 localCenter = new(-halfW + i + fw * 0.5f, 0f, -halfD + j + fd * 0.5f);
                    Vector3 worldPos = ctx.Root.TransformPoint(localCenter);
                    worldPos.y = ctx.SampleHeightAt(new Vector2(worldPos.x, worldPos.z));
                    GameObject instance = Instantiate(entry.Key, worldPos,
                        Quaternion.Euler(0f, ctx.RotationDeg, 0f), ctx.Root);
                    ctx.OnBuildingPlaced?.Invoke(instance, new Vector2(worldPos.x, worldPos.z),
                        new Vector2(fw * 0.5f, fd * 0.5f));

                    ++ctx.BuildingCount;
                    if (ctx.BuildingCount % YieldStep == 0) yield return null;
                    if (ctx.BuildingCount >= maxBuildings) stop = true;
                }
            }
        }

        /// <summary>沿环路与街道中心线逐段铺路面，并压路口件：三交叉路口放内部街道接环路的 T 型口、
        /// 十字路口放纵横街交叉的 4 道口、道路拐角放环路四角（L 型）。</summary>
        private static IEnumerator FillRoads(RegionLayoutContext ctx, float hw, float hd,
            List<float> streetX, List<float> streetZ)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            List<RegionPrefabEntry> roads = new();
            if (cfg.RoadPrefabs != null)
            {
                for (int i = 0; i < cfg.RoadPrefabs.Count; i++)
                {
                    RegionPrefabEntry entry = cfg.RoadPrefabs[i];
                    if (entry != null && entry.Key != null && entry.Value.x > 0f && entry.Value.y > 0f) roads.Add(entry);
                }
            }
            // 没配路面预制体 ⇒ 街道只留空档（建筑照旧按空档排布）
            if (roads.Count == 0) yield break;

            List<RegionPrefabEntry> crosses = new();
            if (cfg.CrossPrefabs != null)
            {
                for (int i = 0; i < cfg.CrossPrefabs.Count; i++)
                {
                    RegionPrefabEntry entry = cfg.CrossPrefabs[i];
                    if (entry != null && entry.Key != null && entry.Value.x > 0f && entry.Value.y > 0f) crosses.Add(entry);
                }
            }

            List<RegionPrefabEntry> roadCorners = new();
            if (cfg.RoadCornerPrefabs != null)
            {
                for (int i = 0; i < cfg.RoadCornerPrefabs.Count; i++)
                {
                    RegionPrefabEntry entry = cfg.RoadCornerPrefabs[i];
                    if (entry != null && entry.Key != null && entry.Value.x > 0f && entry.Value.y > 0f) roadCorners.Add(entry);
                }
            }

            List<RegionPrefabEntry> tJunctions = new();
            if (cfg.TJunctionPrefabs != null)
            {
                for (int i = 0; i < cfg.TJunctionPrefabs.Count; i++)
                {
                    RegionPrefabEntry entry = cfg.TJunctionPrefabs[i];
                    if (entry != null && entry.Key != null && entry.Value.x > 0f && entry.Value.y > 0f) tJunctions.Add(entry);
                }
            }

            float half = cfg.StreetWidth * 0.5f;

            // 环路：四条边只铺到可建区边界（四角方块留给拐角预制体），并在内部街道接入处让出 T 型交口方块
            yield return LayRingSide(ctx, roads, true, hw + half, streetZ, -hd, hd, half);
            yield return LayRingSide(ctx, roads, true, -(hw + half), streetZ, -hd, hd, half);
            yield return LayRingSide(ctx, roads, false, hd + half, streetX, -hw, hw, half);
            yield return LayRingSide(ctx, roads, false, -(hd + half), streetX, -hw, hw, half);

            // 内部纵街：被每条横街的路口方块切开，逐段铺（streetX/streetZ 由生成时按升序填好）
            for (int i = 0; i < streetX.Count; i++)
            {
                float from = -hd;
                for (int k = 0; k < streetZ.Count; k++)
                {
                    float to = streetZ[k] - half;
                    if (to - from >= MinRoadPiece)
                    {
                        yield return LayRoad(ctx, roads,
                            new Vector3(streetX[i], 0f, from), new Vector3(streetX[i], 0f, to));
                    }
                    from = Mathf.Max(from, streetZ[k] + half);
                }
                if (hd - from >= MinRoadPiece)
                {
                    yield return LayRoad(ctx, roads,
                        new Vector3(streetX[i], 0f, from), new Vector3(streetX[i], 0f, hd));
                }
            }

            // 内部横街：同理被每条纵街的路口方块切开
            for (int k = 0; k < streetZ.Count; k++)
            {
                float from = -hw;
                for (int i = 0; i < streetX.Count; i++)
                {
                    float to = streetX[i] - half;
                    if (to - from >= MinRoadPiece)
                    {
                        yield return LayRoad(ctx, roads,
                            new Vector3(from, 0f, streetZ[k]), new Vector3(to, 0f, streetZ[k]));
                    }
                    from = Mathf.Max(from, streetX[i] + half);
                }
                if (hw - from >= MinRoadPiece)
                {
                    yield return LayRoad(ctx, roads,
                        new Vector3(from, 0f, streetZ[k]), new Vector3(hw, 0f, streetZ[k]));
                }
            }

            // 路口：环路四角是"两条垂直道路仅两向相接"的 L 型拐角 ⇒ 道路拐角预制体；
            // 内部街道接环路的 3 道口 ⇒ 三交叉路口预制体；纵横街交叉的 4 道口 ⇒ 十字路口预制体。占地都是 街宽 × 街宽
            int placed = 0;
            PlaceRoadCorner(ctx, roads, crosses, roadCorners, new Vector3(hw + half, 0f, hd + half), 180f);
            PlaceRoadCorner(ctx, roads, crosses, roadCorners, new Vector3(-(hw + half), 0f, hd + half), 90f);
            PlaceRoadCorner(ctx, roads, crosses, roadCorners, new Vector3(hw + half, 0f, -(hd + half)), 270f);
            PlaceRoadCorner(ctx, roads, crosses, roadCorners, new Vector3(-(hw + half), 0f, -(hd + half)), 0f);

            // 内部街道接环路的三道口：路面已在 LayRingSide 里让开方块，这里补三交叉路口。
            // 断头路朝向：北边朝 -Z(0)、南边朝 +Z(180)、东边朝 -X(90)、西边朝 +X(270)
            for (int i = 0; i < streetX.Count; i++)
            {
                PlaceTJunction(ctx, roads, crosses, tJunctions, new Vector3(streetX[i], 0f, hd + half), 0f);
                PlaceTJunction(ctx, roads, crosses, tJunctions, new Vector3(streetX[i], 0f, -(hd + half)), 180f);
                if (++placed % YieldStep == 0) yield return null;
            }
            for (int k = 0; k < streetZ.Count; k++)
            {
                PlaceTJunction(ctx, roads, crosses, tJunctions, new Vector3(hw + half, 0f, streetZ[k]), 90f);
                PlaceTJunction(ctx, roads, crosses, tJunctions, new Vector3(-(hw + half), 0f, streetZ[k]), 270f);
                if (++placed % YieldStep == 0) yield return null;
            }
            for (int i = 0; i < streetX.Count; i++)
            {
                for (int k = 0; k < streetZ.Count; k++)
                {
                    PlaceCross(ctx, roads, crosses, new Vector3(streetX[i], 0f, streetZ[k]));
                    if (++placed % YieldStep == 0) yield return null;
                }
            }
        }

        /// <summary>沿一条轴对齐直线段逐段铺路面：每段按权重抽，剩余长度不足一段就以剩余长度收尾缩放。</summary>
        private static IEnumerator LayRoad(RegionLayoutContext ctx, List<RegionPrefabEntry> roads, Vector3 start, Vector3 end)
        {
            bool alongZ = Mathf.Abs(end.z - start.z) > Mathf.Abs(end.x - start.x);
            float total = alongZ ? Mathf.Abs(end.z - start.z) : Mathf.Abs(end.x - start.x);
            if (total < MinRoadPiece) yield break;

            float sign = alongZ ? Mathf.Sign(end.z - start.z) : Mathf.Sign(end.x - start.x);
            // 预制体长度轴是本地 X：沿 Z 铺时多转 90°（与围墙东西边的朝向约定一致）
            float yaw = alongZ ? 90f : 0f;
            float cursor = 0f;
            int placed = 0;

            while (cursor < total - MinRoadPiece)
            {
                RegionPrefabEntry road = PickWeighted(roads, ctx.Rnd);
                float piece = Mathf.Min(road.Value.x, total - cursor);
                float mid = cursor + piece * 0.5f;
                Vector3 localPos = alongZ
                    ? new Vector3(start.x, 0f, start.z + sign * mid)
                    : new Vector3(start.x + sign * mid, 0f, start.z);
                // 长度按段长缩放，宽度铺满街宽（两者不一致时以配置的街道宽度为准）
                InstantiatePart(ctx, road.Key, localPos, yaw,
                    new Vector3(piece / road.Value.x, 1f, ctx.Cfg.StreetWidth / road.Value.y));

                cursor += piece;
                if (++placed % YieldStep == 0) yield return null;
            }
        }

        /// <summary>铺一条环路边：遇到内部街道接入的位置让出 街宽 × 街宽 的方块（该方块由十字路口预制体填）。</summary>
        private static IEnumerator LayRingSide(RegionLayoutContext ctx, List<RegionPrefabEntry> roads,
            bool alongZ, float fixedCoord, List<float> crossings, float from, float to, float half)
        {
            float cursor = from;
            for (int i = 0; i < crossings.Count; i++)
            {
                float stop = crossings[i] - half;
                if (stop - cursor >= MinRoadPiece)
                {
                    yield return LayRoad(ctx, roads, Along(alongZ, fixedCoord, cursor), Along(alongZ, fixedCoord, stop));
                }
                cursor = Mathf.Max(cursor, crossings[i] + half);
            }

            if (to - cursor >= MinRoadPiece)
            {
                yield return LayRoad(ctx, roads, Along(alongZ, fixedCoord, cursor), Along(alongZ, fixedCoord, to));
            }
        }

        /// <summary>按"沿 Z 还是沿 X"把一维坐标摊成区域本地坐标。</summary>
        private static Vector3 Along(bool alongZ, float fixedCoord, float t)
            => alongZ ? new Vector3(fixedCoord, 0f, t) : new Vector3(t, 0f, fixedCoord);

        /// <summary>放一块路口预制体：占地缩放到街宽 × 街宽；没配路口预制体时用路面预制体补这个方块。</summary>
        private static void PlaceCross(RegionLayoutContext ctx, List<RegionPrefabEntry> roads,
            List<RegionPrefabEntry> crosses, Vector3 localPos)
        {
            RegionPrefabEntry entry = crosses.Count > 0 ? PickWeighted(crosses, ctx.Rnd) : PickWeighted(roads, ctx.Rnd);
            float sw = ctx.Cfg.StreetWidth;
            InstantiatePart(ctx, entry.Key, localPos, 0f,
                new Vector3(sw / entry.Value.x, 1f, sw / entry.Value.y));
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
            InstantiatePart(ctx, entry.Key, localPos, localYawDeg,
                new Vector3(sw / entry.Value.x, 1f, sw / entry.Value.y));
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
            InstantiatePart(ctx, entry.Key, localPos, localYawDeg,
                new Vector3(sw / entry.Value.x, 1f, sw / entry.Value.y));
        }

        /// <summary>创建单个区域部件：世界坐标取样高度，世界旋转 = 区域旋转 + 本地 yaw。</summary>
        private static GameObject InstantiatePart(RegionLayoutContext ctx, GameObject prefab, Vector3 localPos,
            float localYawDeg, Vector3 localScale)
        {
            Vector3 worldPos = ctx.Root.TransformPoint(localPos);
            worldPos.y = ctx.SampleHeightAt(new Vector2(worldPos.x, worldPos.z));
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
            int total = 0;
            for (int i = 0; i < entries.Count; i++) total += Mathf.Max(0, entries[i].Weight);
            if (total <= 0) return entries[rnd.Next(entries.Count)];

            int roll = rnd.Next(total);
            for (int i = 0; i < entries.Count; i++)
            {
                roll -= Mathf.Max(0, entries[i].Weight);
                if (roll < 0) return entries[i];
            }

            return entries[entries.Count - 1];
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
