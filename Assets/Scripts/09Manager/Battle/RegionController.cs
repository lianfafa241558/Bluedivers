using System.Collections;
using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.Data;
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
        private const float FlattenFeather = 25f;
        private const float ClearMargin = 2f;
        private const float MinBlockSize = 8f;
        private const int MaxEntranceSides = 4;
        private const int MinBuildings = 120;
        private const int MaxBuildings = 900;
        private const float AreaPerBuilding = 200f;
        private const int YieldStep = 16;
        private const int CandidateCount = 8;
        private const float CenterClearance = 40f;
        private const float CoverCenterPenalty = 1e6f;

        private static Vector2 _center;
        private static float _rotationDeg;
        private static Vector2 _halfSize;
        private static float _wallThickness;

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

        /// <summary>在可玩矩形内按外接盒内缩取候选中心：避开地图中心（主任务固定点），取最平坦的一处。</summary>
        private static Vector2 PickCenter(System.Random rnd, BoundsInt rect, float halfX, float halfZ)
        {
            Vector2 rectCenter = new(rect.center.x, rect.center.z);
            Vector2 min = new(rect.min.x + halfX + MapEdgeMargin, rect.min.z + halfZ + MapEdgeMargin);
            Vector2 span = new(
                Mathf.Max(0f, rect.size.x - 2f * (halfX + MapEdgeMargin)),
                Mathf.Max(0f, rect.size.z - 2f * (halfZ + MapEdgeMargin)));

            Vector2 best = rectCenter;
            float bestScore = float.MaxValue;
            for (int i = 0; i < CandidateCount; i++)
            {
                Vector2 candidate = new(
                    min.x + RandomUtils.Range(rnd, 0f, span.x),
                    min.y + RandomUtils.Range(rnd, 0f, span.y));
                float score = ScoreCandidate(candidate, rectCenter, halfX, halfZ);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = candidate;
                }
            }

            return best;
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

                AdditionalFactorData_SO cfg = FindRegionConfig(task.mapCfg.additionalFactors);
                if (cfg == null)
                {
                    Debug.LogWarning("[区域] 本图无可用的区域配置");
                    yield break;
                }

                var rnd = SeedUtil.NewStream(TaskState.Seed, SeedStream.Region) ?? BattleManager.Instance.BattleRandom;

                var wallEntry = cfg.WallPrefabs[rnd.Next(cfg.WallPrefabs.Count)];
                if (wallEntry == null || wallEntry.Key == null)
                {
                    Debug.LogWarning("[区域] 围墙预制体为空，跳过");
                    yield break;
                }

                GameObject wallPrefab = wallEntry.Key;
                _wallThickness = Mathf.Max(MinWallThickness, wallEntry.Value.y);
                float moduleL = Mathf.Max(MinModuleLength, wallEntry.Value.x);

                BoundsInt rect = mapRoot.rect;
                if (rect.size.x <= 0 || rect.size.z <= 0)
                {
                    Debug.LogWarning("[区域] 地图可玩矩形无效，跳过");
                    yield break;
                }

                float mapArea = rect.size.x * rect.size.z;
                float area = mapArea * cfg.AreaPercent / 100f;
                float aspect = rect.size.x / (float)rect.size.z;
                nW = Mathf.Max(2, Mathf.RoundToInt(Mathf.Sqrt(area * aspect) / moduleL));
                nD = Mathf.Max(2, Mathf.RoundToInt(Mathf.Sqrt(area / aspect) / moduleL));
                _rotationDeg = rnd.Next(0, 360);

                float cos = Mathf.Abs(Mathf.Cos(_rotationDeg * Mathf.Deg2Rad));
                float sin = Mathf.Abs(Mathf.Sin(_rotationDeg * Mathf.Deg2Rad));
                float halfX = (nW * moduleL * cos + nD * moduleL * sin) * 0.5f;
                float halfZ = (nW * moduleL * sin + nD * moduleL * cos) * 0.5f;
                float limitX = rect.size.x * 0.5f - MapEdgeMargin;
                float limitZ = rect.size.z * 0.5f - MapEdgeMargin;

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

                float centerY = TerrainUtils.WSToHeight(_center);
                Vector2 inner = new(_halfSize.x + _wallThickness, _halfSize.y + _wallThickness);
                Vector2 outer = inner + new Vector2(FlattenFeather, FlattenFeather);
                yield return TerrainUtils.ModifyHeightMapRect(
                    new Vector3(_center.x, centerY, _center.y), inner, outer, 0f, _rotationDeg, true, true);

                GameObject rootGo = new("Region");
                rootGo.transform.SetParent(mapRoot.transform);
                rootGo.transform.position = new Vector3(_center.x, TerrainUtils.WSToHeight(_center), _center.y);
                rootGo.transform.rotation = Quaternion.Euler(0f, _rotationDeg, 0f);

                float halfW = _halfSize.x;
                float halfD = _halfSize.y;
                yield return BuildBoundary(cfg, rootGo.transform, rnd, wallPrefab, nW, nD, moduleL, halfW, halfD);

                float hw = halfW - _wallThickness - cfg.StreetWidth;
                float hd = halfD - _wallThickness - cfg.StreetWidth;
                if (hw > 0f && hd > 0f)
                {
                    yield return FillBuildings(cfg, rootGo.transform, rnd, moduleL, halfW, halfD, hw, hd);
                }

                NetSyncLog.LoadLog("区域", $"生成完成：{nW}x{nD} 段围墙、{_buildingCount} 栋、旋转 {_rotationDeg}°、中心 ({_center.x:F0}, {_center.y:F0})、耗时 {sw.ElapsedMilliseconds} ms");
            }
            finally
            {
                IsInitialized = true;
            }
        }

        /// <summary>按 mapCfg.additionalFactors 顺序取第一份可用区域配置。</summary>
        private static AdditionalFactorData_SO FindRegionConfig(List<AdditionalFactorType> factors)
        {
            if (factors == null) return null;

            for (int i = 0; i < factors.Count; i++)
            {
                AdditionalFactorData_SO cfg = TaskManager.Instance.FindFactor(factors[i]);
                if (cfg == null) continue;
                if (cfg.AreaPercent <= 0) continue;
                if (cfg.WallPrefabs == null || cfg.WallPrefabs.Count == 0) continue;
                if (cfg.BuildingPrefabs == null || cfg.BuildingPrefabs.Count == 0) continue;
                return cfg;
            }

            return null;
        }

        /// <summary>在区域本地坐标里排布围墙与入口；四角由南北段完整覆盖。</summary>
        private IEnumerator BuildBoundary(AdditionalFactorData_SO cfg, Transform root, System.Random rnd,
            GameObject wallPrefab, int nW, int nD, float moduleL, float halfW, float halfD)
        {
            int westCount = nD - 2;
            bool[][] occupied = new bool[MaxEntranceSides][];
            occupied[0] = new bool[nW];
            occupied[1] = new bool[nW];
            occupied[2] = new bool[westCount];
            occupied[3] = new bool[westCount];

            int[] sideOrder = { 0, 1, 2, 3 };
            for (int i = sideOrder.Length - 1; i > 0; i--)
            {
                int j = rnd.Next(i + 1);
                int tmp = sideOrder[i];
                sideOrder[i] = sideOrder[j];
                sideOrder[j] = tmp;
            }

            int placedParts = 0;
            if (cfg.EntrancePrefabs != null && cfg.EntrancePrefabs.Count > 0)
            {
                int entranceLimit = Mathf.Min(cfg.EntranceCount, MaxEntranceSides);
                for (int e = 0; e < entranceLimit; e++)
                {
                    int side = sideOrder[e];
                    int slotCount = GetSlotCount(side, nW, nD);
                    if (slotCount < 3) continue;

                    var entrance = cfg.EntrancePrefabs[rnd.Next(cfg.EntrancePrefabs.Count)];
                    if (entrance == null || entrance.Key == null || entrance.Value.x <= 0f) continue;

                    float entranceLength = entrance.Value.x;
                    int k = Mathf.Clamp(Mathf.RoundToInt(entranceLength / moduleL), 1, slotCount - 2);
                    int s = rnd.Next(0, slotCount - k);
                    for (int slot = s; slot < s + k; slot++) occupied[side][slot] = true;

                    Vector3 first = GetSlotLocalPosition(side, s, nW, nD, moduleL, halfW, halfD, _wallThickness);
                    Vector3 last = GetSlotLocalPosition(side, s + k - 1, nW, nD, moduleL, halfW, halfD, _wallThickness);
                    Vector3 localPos = (first + last) * 0.5f;
                    // 缩放走预制体本地 X（沿墙长度轴）：预制体自己会跟着 yaw 转，四边都用同一个轴
                    float lengthScale = k * moduleL / entranceLength;
                    Vector3 localScale = new(lengthScale, 1f, 1f);

                    InstantiatePart(root, entrance.Key, localPos, _rotationDeg + GetSideYaw(side), localScale);
                    ++placedParts;
                    if (placedParts % YieldStep == 0) yield return null;
                }
            }

            for (int side = 0; side < MaxEntranceSides; side++)
            {
                int slotCount = GetSlotCount(side, nW, nD);
                for (int slot = 0; slot < slotCount; slot++)
                {
                    if (occupied[side][slot]) continue;

                    Vector3 localPos = GetSlotLocalPosition(side, slot, nW, nD, moduleL, halfW, halfD, _wallThickness);
                    InstantiatePart(root, wallPrefab, localPos, _rotationDeg + GetSideYaw(side), Vector3.one);
                    ++placedParts;
                    if (placedParts % YieldStep == 0) yield return null;
                }
            }
        }

        /// <summary>按 1m 占用网格切街道、填充建筑，并登记建筑占地圆。</summary>
        private IEnumerator FillBuildings(AdditionalFactorData_SO cfg, Transform root, System.Random rnd,
            float moduleL, float halfW, float halfD, float hw, float hd)
        {
            // 栋数上限按区域面积给（平均每栋占 AreaPerBuilding 平方米），避免大地图被一个常数卡成千篇一律的稀城
            int maxBuildings = Mathf.Clamp(
                Mathf.RoundToInt(2f * halfW * 2f * halfD / AreaPerBuilding), MinBuildings, MaxBuildings);
            float blockSize = Mathf.Max(MinBlockSize, cfg.BlockSize);
            int nSX = Mathf.Max(0, Mathf.RoundToInt(2f * hw / blockSize) - 1);
            int nSZ = Mathf.Max(0, Mathf.RoundToInt(2f * hd / blockSize) - 1);
            List<float> streetX = new(nSX);
            List<float> streetZ = new(nSZ);

            for (int j = 0; j < nSX; j++) streetX.Add(-hw + 2f * hw * (j + 1) / (nSX + 1));
            for (int j = 0; j < nSZ; j++) streetZ.Add(-hd + 2f * hd * (j + 1) / (nSZ + 1));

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
                    float edgeDistX = Mathf.Min(lx + halfW, halfW - lx);
                    float edgeDistZ = Mathf.Min(lz + halfD, halfD - lz);
                    if (edgeDistX < _wallThickness || edgeDistZ < _wallThickness)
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

            List<SKVP<GameObject, Vector2>> candidates = new();
            for (int i = 0; i < cfg.BuildingPrefabs.Count; i++)
            {
                var entry = cfg.BuildingPrefabs[i];
                if (entry != null && entry.Key != null && entry.Value.x > 0f && entry.Value.y > 0f)
                {
                    candidates.Add(entry);
                }
            }

            bool stop = false;
            for (int i = 0; i < gw && !stop; i++)
            {
                for (int j = 0; j < gd && !stop; j++)
                {
                    if (occ[i, j]) continue;

                    bool placed = false;
                    int attempts = Mathf.Min(candidates.Count, 6);
                    for (int a = 0; a < attempts; a++)
                    {
                        var entry = candidates[rnd.Next(candidates.Count)];
                        int fw = Mathf.Max(1, Mathf.RoundToInt(entry.Value.x));
                        int fd = Mathf.Max(1, Mathf.RoundToInt(entry.Value.y));
                        if (!CanPlaceFootprint(occ, i, j, fw, fd)) continue;

                        for (int x = i; x < i + fw; x++)
                        {
                            for (int z = j; z < j + fd; z++) occ[x, z] = true;
                        }

                        // 建筑本地朝向固定为 0（世界旋转 = 区域根旋转），footprint 才不会与占位错开。
                        Vector3 localCenter = new(-halfW + i + fw * 0.5f, 0f, -halfD + j + fd * 0.5f);
                        Vector3 worldPos = root.TransformPoint(localCenter);
                        worldPos.y = TerrainUtils.WSToHeight(new Vector2(worldPos.x, worldPos.z));
                        GameObject instance = Instantiate(entry.Key, worldPos, Quaternion.Euler(0f, _rotationDeg, 0f), root);
                        RegionBuildingRegistry.Register(
                            instance,
                            new Vector2(worldPos.x, worldPos.z),
                            Mathf.Sqrt(fw * fw + fd * fd) * 0.5f);

                        ++_buildingCount;
                        placed = true;
                        if (_buildingCount % YieldStep == 0) yield return null;
                        if (_buildingCount >= maxBuildings) stop = true;
                        break;
                    }

                    if (!placed) occ[i, j] = true;
                }
            }
        }

        /// <summary>创建单个区域部件：世界坐标取样高度，世界旋转 = 区域旋转 + 本地 yaw。</summary>
        private static GameObject InstantiatePart(Transform root, GameObject prefab, Vector3 localPos,
            float worldYawDeg, Vector3 localScale)
        {
            Vector3 worldPos = root.TransformPoint(localPos);
            worldPos.y = TerrainUtils.WSToHeight(new Vector2(worldPos.x, worldPos.z));
            GameObject instance = Instantiate(prefab, worldPos, Quaternion.Euler(0f, worldYawDeg, 0f), root);
            Vector3 prefabScale = instance.transform.localScale;
            instance.transform.localScale = new Vector3(
                prefabScale.x * localScale.x, prefabScale.y * localScale.y, prefabScale.z * localScale.z);
            return instance;
        }

        /// <summary> footprint 是否整块空闲。</summary>
        private static bool CanPlaceFootprint(bool[,] occ, int startX, int startZ, int fw, int fd)
        {
            if (startX + fw > occ.GetLength(0) || startZ + fd > occ.GetLength(1)) return false;

            for (int x = startX; x < startX + fw; x++)
            {
                for (int z = startZ; z < startZ + fd; z++)
                {
                    if (occ[x, z]) return false;
                }
            }

            return true;
        }

        private static int GetSlotCount(int side, int nW, int nD)
        {
            return side < 2 ? nW : nD - 2;
        }

        private static float GetSideYaw(int side)
        {
            return side switch
            {
                0 => 0f,
                1 => 180f,
                2 => 90f,
                _ => 270f
            };
        }

        private static Vector3 GetSlotLocalPosition(int side, int slot, int nW, int nD,
            float moduleL, float halfW, float halfD, float thickness)
        {
            float x, z;
            switch (side)
            {
                case 0:
                    x = -halfW + moduleL * (slot + 0.5f);
                    z = halfD - thickness * 0.5f;
                    break;
                case 1:
                    x = -halfW + moduleL * (slot + 0.5f);
                    z = -halfD + thickness * 0.5f;
                    break;
                case 2:
                    x = -halfW + thickness * 0.5f;
                    z = -halfD + moduleL * (slot + 1.5f);
                    break;
                default:
                    x = halfW - thickness * 0.5f;
                    z = -halfD + moduleL * (slot + 1.5f);
                    break;
            }

            return new Vector3(x, 0f, z);
        }
    }
}
