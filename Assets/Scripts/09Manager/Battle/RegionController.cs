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
        private const int MaxBuildings = 4000;
        private const float AreaPerBuilding = 120f;
        private const int MaxStreetProps = 600;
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

            // 顺序固定：先定道路（等距街网）→ 再放地标（写占位）→ 最后建筑把剩下的空格填满
            BuildStreetGrid(hw, hd, cfg, out List<float> streetX, out List<float> streetZ);
            BuildOccCells(ctx, hw, hd, streetX, streetZ);
            yield return FillRoads(ctx, hw, hd, streetX, streetZ);
            yield return FillLandmarks(ctx, hw, hd, streetX, streetZ);
            yield return FillStreetProps(ctx, hw, hd, streetX, streetZ);
            yield return FillBuildings(ctx, hw, hd);

            float fill = ctx.BuildingCapacity > 0 ? ctx.BuildingArea * 100f / ctx.BuildingCapacity : 0f;
            NetSyncLog.LoadLog("区域", $"布局：街 {streetX.Count}+{streetZ.Count} 条、"
                + $"建筑 {ctx.BuildingCount} 栋（地标 {ctx.LandmarkCount}）、沿街件 {ctx.StreetPropCount} 件、"
                + $"街区填充 {fill:F0}%（{ctx.BuildingArea}/{ctx.BuildingCapacity} 格）");
        }

        /// <summary>按街宽与最小建筑边长反推街道网格：街区净空永远放得下最小那栋楼，配得再大也至少切一条街。</summary>
        public static void BuildStreetGrid(float hw, float hd, AdditionalFactorData_SO cfg,
            out List<float> streetX, out List<float> streetZ)
        {
            float minSpan = MinBuildingSpan(cfg);
            float pitch = Mathf.Max(MinBlockSize, cfg.BlockSize);

            int nSX = StreetCount(2f * hw, cfg.StreetWidth, minSpan, pitch);
            int nSZ = StreetCount(2f * hd, cfg.StreetWidth, minSpan, pitch);
            // 在目标条数附近挑"街区净宽最贴合建筑单位整数倍"的那档：少剩一条放不下楼的窄带，才填得满
            nSX = AlignStreetCount(2f * hw, cfg.StreetWidth, minSpan, nSX);
            nSZ = AlignStreetCount(2f * hd, cfg.StreetWidth, minSpan, nSZ);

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

        /// <summary>在目标街数 ±1 内挑"街区净宽除最小建筑边长余量最小"的一档；
        /// 街区净宽正好是建筑单位的整数倍时，逐格填满不会在每块街区留下半条窄带。</summary>
        private static int AlignStreetCount(float length, float street, float minSpan, int target)
        {
            int best = target;
            float bestWaste = float.MaxValue;
            for (int n = Mathf.Max(0, target - 1); n <= target + 1; n++)
            {
                float block = length / (n + 1) - street;
                if (block < minSpan) continue;

                float waste = block - Mathf.Floor(block / minSpan) * minSpan;
                if (waste < bestWaste - 0.01f)
                {
                    bestWaste = waste;
                    best = n;
                }
            }

            return best;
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

        /// <summary>建 1m 占用网格：可建区外（墙带 + 外围环路）、每条街道的街宽带一律标占；
        /// 后面的地标与建筑只往剩下的空格里放，谁也不会压到路面与墙上。</summary>
        private static void BuildOccCells(RegionLayoutContext ctx, float hw, float hd,
            List<float> streetX, List<float> streetZ)
        {
            float halfW = ctx.HalfW;
            float halfD = ctx.HalfD;
            int gw = Mathf.Max(1, Mathf.RoundToInt(2f * halfW));
            int gd = Mathf.Max(1, Mathf.RoundToInt(2f * halfD));
            bool[,] occ = new bool[gw, gd];
            float streetHalf = ctx.Cfg.StreetWidth * 0.5f;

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

            ctx.Occ = occ;
            ctx.OccW = gw;
            ctx.OccD = gd;
        }

        /// <summary>把一块本地米制矩形标成占用（按 1m 格吸附，越界自动夹住）。</summary>
        private static void MarkRect(RegionLayoutContext ctx, float x0, float x1, float z0, float z1)
        {
            float originX = -ctx.HalfW;
            float originZ = -ctx.HalfD;
            int gw = ctx.OccW;
            int gd = ctx.OccD;
            int i0 = Mathf.Max(0, Mathf.FloorToInt(x0 - originX));
            int i1 = Mathf.Min(gw - 1, Mathf.CeilToInt(x1 - originX) - 1);
            int j0 = Mathf.Max(0, Mathf.FloorToInt(z0 - originZ));
            int j1 = Mathf.Min(gd - 1, Mathf.CeilToInt(z1 - originZ) - 1);

            for (int i = i0; i <= i1; i++)
            {
                for (int j = j0; j <= j1; j++) ctx.Occ[i, j] = true;
            }
        }

        /// <summary>矩形内是否全空闲：只取**完整落在矩形内**的格子（向内取整），
        /// 贴到街区边的那种矩形才不会把隔壁街道路缘那一格算成占用。</summary>
        private static bool IsRectFree(RegionLayoutContext ctx, float x0, float x1, float z0, float z1)
        {
            float originX = -ctx.HalfW;
            float originZ = -ctx.HalfD;
            int gw = ctx.OccW;
            int gd = ctx.OccD;
            int i0 = Mathf.Max(0, Mathf.CeilToInt(x0 - originX));
            int i1 = Mathf.Min(gw - 1, Mathf.CeilToInt(x1 - originX) - 1);
            int j0 = Mathf.Max(0, Mathf.CeilToInt(z0 - originZ));
            int j1 = Mathf.Min(gd - 1, Mathf.CeilToInt(z1 - originZ) - 1);

            for (int i = i0; i <= i1; i++)
            {
                for (int j = j0; j <= j1; j++)
                {
                    if (ctx.Occ[i, j]) return false;
                }
            }

            return true;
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
        /// <summary>街区切分：可建区边缘 + 每条街的两侧路缘；结果成对出现，一对就是一个街区在某一轴上的边界。</summary>
        private static List<float> BlockCuts(float from, float to, List<float> streets, float streetHalf)
        {
            List<float> cuts = new();
            float cursor = from;
            for (int i = 0; i < streets.Count; i++)
            {
                float edge = streets[i] - streetHalf;
                if (edge >= cursor)
                {
                    cuts.Add(cursor);
                    cuts.Add(edge);
                }

                cursor = Mathf.Max(cursor, streets[i] + streetHalf);
            }

            if (to > cursor)
            {
                cuts.Add(cursor);
                cuts.Add(to);
            }

            return cuts;
        }

        /// <summary>该边能否贴地标：沿边方向放得下，且贴过去后对侧仍留得下一圈建筑（否则地标与街道之间会是空地）。</summary>
        private static bool CanAttachLandmark(int side, float x0, float x1, float z0, float z1,
            float lw, float ld, float band)
        {
            float blockW = x1 - x0;
            float blockD = z1 - z0;
            return side switch
            {
                0 => blockW >= lw && blockD - ld >= band,
                2 => blockW >= lw && blockD - ld >= band,
                1 => blockD >= lw && blockW - ld >= band,
                _ => blockD >= lw && blockW - ld >= band
            };
        }

        /// <summary>地标：按街区尺寸分两种形态，绝不让"环路自己贴着外街"。
        /// <para>▍① 居中环岛：街区放得下"地标 + 净空 + 全街宽环路 + 环路外一圈建筑"时，地标居中、四边铺环路、
        /// 四角 L 角件、1~2 条接口接外街；环路外侧那一圈建筑由建筑填满。</para>
        /// <para>▍② 贴街：放不下环岛的街区把地标直接贴到街道边上，临街那面借用城市街道当环路，
        /// 对侧留给建筑（仍放不下一圈建筑就整块跳过地标）。</para>
        /// <para>▍地标一律不旋转（世界轴摆放）：两套地标都是方形件，贴哪条边朝向都一样。</para></summary>
        private static IEnumerator FillLandmarks(RegionLayoutContext ctx, float hw, float hd,
            List<float> streetX, List<float> streetZ)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            if (ctx.Occ == null) yield break;

            List<RegionPrefabEntry> landmarks = ValidEntries(cfg.LandmarkPrefabs);
            if (landmarks.Count == 0)
            {
                Debug.Log("[区域] 未配地标预制体，跳过地标");
                yield break;
            }

            if (cfg.LandmarkChance <= 0) yield break;

            List<RegionPrefabEntry> roads = ValidEntries(cfg.RoadPrefabs);
            List<RegionPrefabEntry> crosses = ValidEntries(cfg.CrossPrefabs);
            List<RegionPrefabEntry> tJunctions = ValidEntries(cfg.TJunctionPrefabs);
            List<RegionPrefabEntry> corners = ValidEntries(cfg.RoadCornerPrefabs);

            float street = Mathf.Max(1f, cfg.StreetWidth);
            float ringHalf = street * 0.5f;
            float gap = Mathf.Max(0f, cfg.LandmarkGap);
            // 一圈建筑的最小进深：环路外侧留不够这个深度就会被判成"路旁边是路"
            float band = Mathf.Max(1f, MinBuildingSpan(cfg));

            List<float> cutsX = BlockCuts(-hw, hw, streetX, ringHalf);
            List<float> cutsZ = BlockCuts(-hd, hd, streetZ, ringHalf);

            int blocks = 0;
            for (int a = 0; a + 1 < cutsX.Count; a += 2)
            {
                for (int b = 0; b + 1 < cutsZ.Count; b += 2)
                {
                    if (++blocks % 8 == 0) yield return null;

                    float x0 = cutsX[a], x1 = cutsX[a + 1];
                    float z0 = cutsZ[b], z1 = cutsZ[b + 1];
                    float blockW = x1 - x0;
                    float blockD = z1 - z0;
                    if (blockW < 2f * band || blockD < 2f * band) continue;
                    if (ctx.Rnd.Next(100) >= cfg.LandmarkChance) continue;

                    RegionPrefabEntry entry = PickWeighted(landmarks, ctx.Rnd);
                    float lw = Mathf.Max(1f, entry.Value.x);
                    float ld = Mathf.Max(1f, entry.Value.y);

                    // ① 居中环岛：四边环路外各留一圈建筑，环路才不会直接贴外街
                    if (cfg.LandmarkRing && roads.Count > 0
                        && blockW >= lw + 2f * gap + 2f * street + 2f * band
                        && blockD >= ld + 2f * gap + 2f * street + 2f * band)
                    {
                        float cx = (x0 + x1) * 0.5f;
                        float cz = (z0 + z1) * 0.5f;
                        float hx = lw * 0.5f + gap;
                        float hz = ld * 0.5f + gap;
                        float northZ = cz + hz + ringHalf;
                        float southZ = cz - hz - ringHalf;
                        float eastX = cx + hx + ringHalf;
                        float westX = cx - hx - ringHalf;

                        bool free = IsRectFree(ctx, cx - hx, cx + hx, cz - hz, cz + hz)
                            && IsRectFree(ctx, cx + hx, cx + hx + street, cz - hz - ringHalf, cz + hz + ringHalf)
                            && IsRectFree(ctx, cx - hx - street, cx - hx, cz - hz - ringHalf, cz + hz + ringHalf)
                            && IsRectFree(ctx, cx - hx - ringHalf, cx + hx + ringHalf, cz + hz, cz + hz + street)
                            && IsRectFree(ctx, cx - hx - ringHalf, cx + hx + ringHalf, cz - hz - street, cz - hz);
                        if (!free) continue;

                        Vector3 localCenter = new(cx, 0f, cz);
                        GameObject instance = InstantiatePart(ctx, entry.Key, localCenter, 0f, Vector3.one);
                        Vector3 worldPos = ctx.Root.TransformPoint(localCenter);
                        ctx.OnBuildingPlaced?.Invoke(instance, new Vector2(worldPos.x, worldPos.z),
                            new Vector2(lw * 0.5f, ld * 0.5f));
                        MarkRect(ctx, cx - hx, cx + hx, cz - hz, cz + hz);
                        ++ctx.LandmarkCount;
                        ++ctx.BuildingCount;

                        // 四角 L 角件：(-X,-Z)=0、(-X,+Z)=90、(+X,+Z)=180、(+X,-Z)=270
                        PlaceRoadCorner(ctx, roads, crosses, corners, new Vector3(eastX, 0f, northZ), 180f);
                        PlaceRoadCorner(ctx, roads, crosses, corners, new Vector3(westX, 0f, northZ), 90f);
                        PlaceRoadCorner(ctx, roads, crosses, corners, new Vector3(westX, 0f, southZ), 0f);
                        PlaceRoadCorner(ctx, roads, crosses, corners, new Vector3(eastX, 0f, southZ), 270f);

                        // 四条直段：两端各让出半个街宽给角件
                        yield return LayRoad(ctx, roads,
                            new Vector3(westX + ringHalf, 0f, northZ), new Vector3(eastX - ringHalf, 0f, northZ));
                        yield return LayRoad(ctx, roads,
                            new Vector3(westX + ringHalf, 0f, southZ), new Vector3(eastX - ringHalf, 0f, southZ));
                        yield return LayRoad(ctx, roads,
                            new Vector3(eastX, 0f, southZ + ringHalf), new Vector3(eastX, 0f, northZ - ringHalf));
                        yield return LayRoad(ctx, roads,
                            new Vector3(westX, 0f, southZ + ringHalf), new Vector3(westX, 0f, northZ - ringHalf));

                        MarkRect(ctx, cx + hx, cx + hx + street, cz - hz - ringHalf, cz + hz + ringHalf);
                        MarkRect(ctx, cx - hx - street, cx - hx, cz - hz - ringHalf, cz + hz + ringHalf);
                        MarkRect(ctx, cx - hx - ringHalf, cx + hx + ringHalf, cz + hz, cz + hz + street);
                        MarkRect(ctx, cx - hx - ringHalf, cx + hx + ringHalf, cz - hz - street, cz - hz);

                        // 接口：1~2 条（取对边，互不重叠），从环带外缘铺到街区边 = 外街路缘
                        int links = 1 + ctx.Rnd.Next(2);
                        int start = ctx.Rnd.Next(4);
                        for (int t = 0; t < links; t++)
                        {
                            switch ((start + t * 2) % 4)
                            {
                                case 0:
                                    yield return LayRoad(ctx, roads,
                                        new Vector3(cx, 0f, northZ + ringHalf), new Vector3(cx, 0f, z1));
                                    MarkRect(ctx, cx - ringHalf, cx + ringHalf, northZ + ringHalf, z1);
                                    break;
                                case 1:
                                    yield return LayRoad(ctx, roads,
                                        new Vector3(eastX + ringHalf, 0f, cz), new Vector3(x1, 0f, cz));
                                    MarkRect(ctx, eastX + ringHalf, x1, cz - ringHalf, cz + ringHalf);
                                    break;
                                case 2:
                                    yield return LayRoad(ctx, roads,
                                        new Vector3(cx, 0f, southZ - ringHalf), new Vector3(cx, 0f, z0));
                                    MarkRect(ctx, cx - ringHalf, cx + ringHalf, z0, southZ - ringHalf);
                                    break;
                                default:
                                    yield return LayRoad(ctx, roads,
                                        new Vector3(westX - ringHalf, 0f, cz), new Vector3(x0, 0f, cz));
                                    MarkRect(ctx, x0, westX - ringHalf, cz - ringHalf, cz + ringHalf);
                                    break;
                            }
                        }

                        continue;
                    }

                    // ② 贴街：地标贴到某条街上，另一轴留给建筑
                    int side = -1;
                    int first = ctx.Rnd.Next(4);
                    for (int t = 0; t < 4; t++)
                    {
                        int candidate = (first + t) % 4;
                        if (!CanAttachLandmark(candidate, x0, x1, z0, z1, lw, ld, band)) continue;
                        side = candidate;
                        break;
                    }

                    if (side < 0) continue;

                    float px0, px1, pz0, pz1;
                    switch (side)
                    {
                        case 0:
                            px0 = x0 + (blockW - lw) * 0.5f;
                            px1 = px0 + lw;
                            pz0 = z0;
                            pz1 = z0 + ld;
                            break;
                        case 2:
                            px0 = x0 + (blockW - lw) * 0.5f;
                            px1 = px0 + lw;
                            pz1 = z1;
                            pz0 = z1 - ld;
                            break;
                        case 1:
                            pz0 = z0 + (blockD - lw) * 0.5f;
                            pz1 = pz0 + lw;
                            px0 = x0;
                            px1 = x0 + ld;
                            break;
                        default:
                            pz0 = z0 + (blockD - lw) * 0.5f;
                            pz1 = pz0 + lw;
                            px1 = x1;
                            px0 = x1 - ld;
                            break;
                    }

                    if (!IsRectFree(ctx, px0, px1, pz0, pz1)) continue;

                    Vector3 streetCenter = new((px0 + px1) * 0.5f, 0f, (pz0 + pz1) * 0.5f);
                    GameObject placed = InstantiatePart(ctx, entry.Key, streetCenter, 0f, Vector3.one);
                    Vector3 placedWorld = ctx.Root.TransformPoint(streetCenter);
                    ctx.OnBuildingPlaced?.Invoke(placed, new Vector2(placedWorld.x, placedWorld.z),
                        new Vector2((px1 - px0) * 0.5f, (pz1 - pz0) * 0.5f));
                    MarkRect(ctx, px0, px1, pz0, pz1);
                    ++ctx.LandmarkCount;
                    ++ctx.BuildingCount;
                }
            }

            NetSyncLog.LoadLog("区域", $"地标 {ctx.LandmarkCount} 个（居中环岛门槛 {2f * band + 2f * street + 2f * gap:F0}m + 地标）");
        }

        /// <summary>沿街件：沿每条街两侧从路缘向外按"件长 + 间隔"步进铺，写占位让建筑让开；
        /// 表为空直接跳过（两只区域配置目前都没填）。</summary>
        private static IEnumerator FillStreetProps(RegionLayoutContext ctx, float hw, float hd,
            List<float> streetX, List<float> streetZ)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            if (ctx.Occ == null) yield break;

            List<RegionPrefabEntry> sides = ValidEntries(cfg.StreetSidePrefabs);
            List<RegionPrefabEntry> cornerProps = ValidEntries(cfg.StreetCornerPrefabs);
            if (sides.Count == 0 && cornerProps.Count == 0) yield break;

            float half = Mathf.Max(0.5f, cfg.StreetWidth * 0.5f);
            float spacing = Mathf.Max(0f, cfg.StreetSideSpacing);
            int placed = 0;

            // 纵街两侧：件本地 X 沿街（沿 Z 铺 ⇒ yaw 90）
            for (int s = 0; sides.Count > 0 && s < streetX.Count && placed < MaxStreetProps; s++)
            {
                for (int t = 0; t < 2; t++)
                {
                    float sign = t == 0 ? -1f : 1f;
                    float cursor = -hd;
                    while (cursor < hd - 1f && placed < MaxStreetProps)
                    {
                        RegionPrefabEntry entry = PickWeighted(sides, ctx.Rnd);
                        float len = Mathf.Max(1f, entry.Value.x);
                        float depth = Mathf.Max(1f, entry.Value.y);
                        float x = streetX[s] + sign * (half + depth * 0.5f);
                        if (x - depth * 0.5f < -hw || x + depth * 0.5f > hw) break;

                        if (!IsRectFree(ctx, x - depth * 0.5f, x + depth * 0.5f, cursor, cursor + len))
                        {
                            cursor += 1f;
                            continue;
                        }

                        InstantiatePart(ctx, entry.Key, new Vector3(x, 0f, cursor + len * 0.5f), 90f, Vector3.one);
                        MarkRect(ctx, x - depth * 0.5f, x + depth * 0.5f, cursor, cursor + len);
                        ++ctx.StreetPropCount;
                        if (++placed % YieldStep == 0) yield return null;
                        cursor += len + spacing;
                    }
                }
            }

            // 横街两侧：件本地 X 沿街（沿 X 铺 ⇒ yaw 0）
            for (int s = 0; sides.Count > 0 && s < streetZ.Count && placed < MaxStreetProps; s++)
            {
                for (int t = 0; t < 2; t++)
                {
                    float sign = t == 0 ? -1f : 1f;
                    float cursor = -hw;
                    while (cursor < hw - 1f && placed < MaxStreetProps)
                    {
                        RegionPrefabEntry entry = PickWeighted(sides, ctx.Rnd);
                        float len = Mathf.Max(1f, entry.Value.x);
                        float depth = Mathf.Max(1f, entry.Value.y);
                        float z = streetZ[s] + sign * (half + depth * 0.5f);
                        if (z - depth * 0.5f < -hd || z + depth * 0.5f > hd) break;

                        if (!IsRectFree(ctx, cursor, cursor + len, z - depth * 0.5f, z + depth * 0.5f))
                        {
                            cursor += 1f;
                            continue;
                        }

                        InstantiatePart(ctx, entry.Key, new Vector3(cursor + len * 0.5f, 0f, z), 0f, Vector3.one);
                        MarkRect(ctx, cursor, cursor + len, z - depth * 0.5f, z + depth * 0.5f);
                        ++ctx.StreetPropCount;
                        if (++placed % YieldStep == 0) yield return null;
                        cursor += len + spacing;
                    }
                }
            }

            // 街角件：每个内部街口的四个象限角各放一个（面朝路口），占地同样写占位
            for (int s = 0; cornerProps.Count > 0 && s < streetX.Count && placed < MaxStreetProps; s++)
            {
                for (int k = 0; k < streetZ.Count && placed < MaxStreetProps; k++)
                {
                    for (int q = 0; q < 4 && placed < MaxStreetProps; q++)
                    {
                        float signX = q == 1 || q == 2 ? -1f : 1f;
                        float signZ = q >= 2 ? -1f : 1f;
                        RegionPrefabEntry entry = PickWeighted(cornerProps, ctx.Rnd);
                        float w = Mathf.Max(1f, entry.Value.x);
                        float d = Mathf.Max(1f, entry.Value.y);
                        float cx = streetX[s] + signX * (half + w * 0.5f);
                        float cz = streetZ[k] + signZ * (half + d * 0.5f);
                        if (Mathf.Abs(cx) + w * 0.5f > hw || Mathf.Abs(cz) + d * 0.5f > hd) continue;
                        if (!IsRectFree(ctx, cx - w * 0.5f, cx + w * 0.5f, cz - d * 0.5f, cz + d * 0.5f)) continue;

                        InstantiatePart(ctx, entry.Key, new Vector3(cx, 0f, cz), 90f * q, Vector3.one);
                        MarkRect(ctx, cx - w * 0.5f, cx + w * 0.5f, cz - d * 0.5f, cz + d * 0.5f);
                        ++ctx.StreetPropCount;
                        if (++placed % YieldStep == 0) yield return null;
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

            // 每格只在"当前放得下"的条目里抽：抽出来必然能放，不会因为反复落空把整片区块空着
            List<RegionPrefabEntry> fits = new(candidates.Count);
            bool stop = false;
            int scans = 0;

            for (int i = 0; i < gw && !stop; i++)
            {
                for (int j = 0; j < gd && !stop; j++)
                {
                    if (++scans % 2048 == 0) yield return null;
                    if (occ[i, j]) continue;

                    fits.Clear();
                    for (int a = 0; a < candidates.Count; a++)
                    {
                        RegionPrefabEntry candidate = candidates[a];
                        // 占地值本身已含楼间缝隙 ⇒ 一律紧排，不再额外留空
                        int cw = Mathf.Max(1, Mathf.RoundToInt(candidate.Value.x));
                        int cd = Mathf.Max(1, Mathf.RoundToInt(candidate.Value.y));
                        if (CanPlaceFootprint(occ, i, j, cw, cd, false)) fits.Add(candidate);
                    }

                    if (fits.Count == 0)
                    {
                        occ[i, j] = true;
                        continue;
                    }

                    RegionPrefabEntry entry = PickWeighted(fits, ctx.Rnd);
                    int fw = Mathf.Max(1, Mathf.RoundToInt(entry.Value.x));
                    int fd = Mathf.Max(1, Mathf.RoundToInt(entry.Value.y));

                    for (int x = i; x < i + fw; x++)
                    {
                        for (int z = j; z < j + fd; z++) occ[x, z] = true;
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
                    ctx.BuildingArea += fw * fd;
                    if (ctx.BuildingCount % YieldStep == 0) yield return null;
                    if (ctx.BuildingCount >= maxBuildings) stop = true;
                }
            }

            float fill = ctx.BuildingCapacity > 0 ? ctx.BuildingArea * 100f / ctx.BuildingCapacity : 0f;
            NetSyncLog.LoadLog("区域", $"建筑填满：{ctx.BuildingCount - ctx.LandmarkCount} 栋、"
                + $"占格 {ctx.BuildingArea}/{ctx.BuildingCapacity}（{fill:F0}%）、"
                + $"{(ctx.BuildingCount >= maxBuildings ? "触到栋数上限" : "填到无空隙")}");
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
