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
    // RegionController 分部：地标、沿街件与建筑填充
    public partial class RegionController
    {
        /// <summary>地标块：每个预落块本体就是一栋地标（20×20 / 50×20 / 50×50），周围单格路缘已由模板拼图铺好。</summary>
        private static IEnumerator FillLandmarks(RegionLayoutContext ctx)
        {
            List<RegionLandmarkBlock> blocks = ctx.LandmarkBlocks;
            if (blocks == null || blocks.Count == 0) yield break;

            float cellSize = ResolveCellSize(ctx.Cfg);
            float frameStart = Time.realtimeSinceStartup;
            for (int b = 0; b < blocks.Count; b++)
            {
                RegionLandmarkBlock block = blocks[b];
                if (block.Prefab == null) continue;
                Vector3 localCenter = new(
                    ctx.GridOriginX + (block.X + block.W * 0.5f) * cellSize,
                    0f,
                    ctx.GridOriginZ + (block.Z + block.H * 0.5f) * cellSize);
                bool square = Mathf.Abs(block.Width - block.Height) < 0.1f;
                bool rotated = Mathf.Abs(Mathf.Repeat(block.YawDeg, 180f)) > 45f;
                float localYaw = PickStreetFacingYaw(ctx, localCenter.x, localCenter.z,
                    block.W * cellSize, block.H * cellSize, square, rotated, block.FrontYawOffset, ctx.Rnd);
                Vector3 worldPos = ctx.Root.TransformPoint(localCenter);
                Vector2 landmarkHalf = new(block.Width * 0.5f, block.Height * 0.5f);
                if (InTerrainClip(ctx, localCenter, localYaw, landmarkHalf))
                {
                    // 已被任务点占位命中 ⇒ 省略实例化，保留计数/随机流与延迟清除兜底
                    bool cleared = RegionBuildingRegistry.HasPendingClears
                        && RegionBuildingRegistry.WouldClear(new Vector2(worldPos.x, worldPos.z),
                            landmarkHalf, ctx.RotationDeg + localYaw, false);
                    if (!cleared)
                    {
                        GameObject instance = InstantiatePart(ctx, block.Prefab, localCenter, localYaw, Vector3.one);
                        RecordFootprint(ctx, RegionFootprintKind.Prefab, localCenter,
                            new Vector2(block.Width, block.Height), localYaw);
                        ctx.OnBuildingPlaced?.Invoke(instance, new Vector2(worldPos.x, worldPos.z),
                            landmarkHalf, false);
                    }
                    ++ctx.LandmarkCount;
                    ++ctx.BuildingCount;
                }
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
            float cellSize = ResolveCellSize(cfg);
            float half = cellSize * 0.5f;
            int placed = 0;
            float frameStart = Time.realtimeSinceStartup;

            // 沿街件间隔要跨路格连续累计：按边缘走向存下一件的起始游标（沿 Z 的边按列 x 存，沿 X 的边按行 z 存）
            float[] carryAlongZ = sides.Count > 0 ? new float[n * 2] : null;
            float[] carryAlongX = sides.Count > 0 ? new float[m * 2] : null;

            for (int x = 0; x < n && placed < MaxStreetProps; x++)
            {
                for (int z = 0; z < m && placed < MaxStreetProps; z++)
                {
                    if (tiles[x, z] != RegionTileKind.Road)
                    {
                        // 非路格打断该列/该行的连续街边，游标归零，下一条街从头开始量间隔
                        if (carryAlongZ != null)
                        {
                            carryAlongZ[x * 2] = 0f;
                            carryAlongZ[x * 2 + 1] = 0f;
                            carryAlongX[z * 2] = 0f;
                            carryAlongX[z * 2 + 1] = 0f;
                        }
                        continue;
                    }
                    float cx = ctx.GridOriginX + (x + 0.5f) * cellSize;
                    float cz = ctx.GridOriginZ + (z + 0.5f) * cellSize;

                    // 沿街件：朝建筑/地标格或围墙外侧（格阵外）的边都铺，只跳过朝道路的边
                    for (int dir = 0; sides.Count > 0 && dir < 4 && placed < MaxStreetProps; dir++)
                    {
                        int nx = x + (dir == 0 ? 1 : dir == 1 ? -1 : 0);
                        int nz = z + (dir == 2 ? 1 : dir == 3 ? -1 : 0);
                        bool outside = nx < 0 || nz < 0 || nx >= n || nz >= m;
                        if (!outside && tiles[nx, nz] == RegionTileKind.Road)
                        {
                            // 该侧临路（不是街边）：断开这一侧边缘上的间隔累计
                            if (dir < 2) carryAlongZ[x * 2 + (dir == 1 ? 1 : 0)] = 0f;
                            else carryAlongX[z * 2 + (dir == 3 ? 1 : 0)] = 0f;
                            continue;
                        }

                        int carryIndex = dir < 2 ? x * 2 + (dir == 1 ? 1 : 0) : z * 2 + (dir == 3 ? 1 : 0);
                        float cursor = dir < 2 ? carryAlongZ[carryIndex] : carryAlongX[carryIndex];
                        while (cursor < cellSize - 1f && placed < MaxStreetProps)
                        {
                            RegionPrefabEntry entry = PickWeighted(sides, ctx.Rnd);
                            float len = Mathf.Max(1f, entry.Value.x);
                            float depth = Mathf.Max(1f, entry.Value.y);
                            if (cursor + len > cellSize) break;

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
                            if (InTerrainClip(ctx, propLocalPos, propYaw, sideHalf))
                            {
                                if (!ClearedByPendingMission(ctx, propLocalPos, propYaw, sideHalf, true))
                                {
                                    GameObject sideInstance = InstantiatePart(ctx, entry.Key, propLocalPos, propYaw, Vector3.one);
                                    NotifyPartPlaced(ctx, sideInstance, sideHalf);
                                    RecordFootprint(ctx, RegionFootprintKind.Prefab, propLocalPos,
                                        new Vector2(len, depth), propYaw);
                                }
                                ++ctx.StreetPropCount;
                            }
                            ++placed;
                            if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                            {
                                yield return null;
                                frameStart = Time.realtimeSinceStartup;
                            }
                            cursor += len + spacing;
                        }

                        // 剩余等待距离减掉本格长度，记到沿街方向的下一格
                        float nextCursor = Mathf.Max(0f, cursor - cellSize);
                        if (dir < 2) carryAlongZ[carryIndex] = nextCursor;
                        else carryAlongX[carryIndex] = nextCursor;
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
                        if (InTerrainClip(ctx, cornerLocalPos, cornerYaw, cornerHalf))
                        {
                            if (!ClearedByPendingMission(ctx, cornerLocalPos, cornerYaw, cornerHalf, true))
                            {
                                GameObject cornerInstance = InstantiatePart(ctx, entry.Key, cornerLocalPos, cornerYaw, Vector3.one);
                                NotifyPartPlaced(ctx, cornerInstance, cornerHalf);
                                RecordFootprint(ctx, RegionFootprintKind.Prefab, cornerLocalPos,
                                    new Vector2(w, d), cornerYaw);
                            }
                            ++ctx.StreetPropCount;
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
                    // 越出地形范围 ⇒ 不实例化；occ/随机流照旧推进，其余布局不变
                    if (!ctx.HasClipRect || ctx.IsInsideClip(new Vector2(worldPos.x, worldPos.z), buildingHalf, worldYaw))
                    {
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
                        if (ctx.BuildingCount >= maxBuildings) stop = true;
                    }
                    if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                    {
                        yield return null;
                        frameStart = Time.realtimeSinceStartup;
                    }
                }
            }

            float fill = ctx.BuildingCapacity > 0 ? ctx.BuildingArea * 100f / ctx.BuildingCapacity : 0f;
            NetSyncLog.LoadLog("区域", $"建筑填满：{ctx.BuildingCount - ctx.LandmarkCount} 栋、"
                + $"占格 {ctx.BuildingArea}/{ctx.BuildingCapacity}（{fill:F0}%）、"
                + $"{(ctx.BuildingCount >= maxBuildings ? "触到栋数上限" : "填到无空隙")}");
        }
    }
}
