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
    // RegionController 分部：铺路、路口件与朝街朝向
    public partial class RegionController
    {
        /// <summary>道路地形修改的提交单位：同方向连续路格合成的一条线段。</summary>
        private struct RoadTerrainSegment
        {
            /// <summary>线段中心（区域本地 X）</summary>
            public float CenterX;

            /// <summary>线段中心（区域本地 Z）</summary>
            public float CenterZ;

            /// <summary>沿道路轴线长度（米）</summary>
            public float Length;

            /// <summary>区域本地朝向（0 = 沿 X，90 = 沿 Z）</summary>
            public float YawDeg;

            /// <summary>合并的路格数</summary>
            public int CellCount;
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
            bool[,] placedCells = new bool[n, m];

            int placed = 0;
            float cellSize = ResolveCellSize(cfg);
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
                        ctx.GridOriginX + (x + 0.5f) * cellSize,
                        0.07f,
                        ctx.GridOriginZ + (z + 0.5f) * cellSize);

                    bool cellPlaced;
                    if (arms == 15)
                    {
                        cellPlaced = PlaceCross(ctx, roads, crosses, localPos);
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
                        cellPlaced = PlaceTJunction(ctx, roads, crosses, tJunctions, localPos, yaw);
                    }
                    else if (arms == 3 || arms == 12)
                    {
                        cellPlaced = PlaceRoadPiece(ctx, roads, localPos, arms == 3 ? 0f : 90f);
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
                        cellPlaced = PlaceRoadCorner(ctx, roads, crosses, roadCorners, localPos, yaw);
                    }
                    else
                    {
                        // 单臂/孤立：路面件收头，沿臂方向摆
                        cellPlaced = PlaceRoadPiece(ctx, roads, localPos, (arms == 4 || arms == 8) ? 90f : 0f);
                    }
                    if (cellPlaced) placedCells[x, z] = true;

                    ++placed;
                    if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                    {
                        yield return null;
                        frameStart = Time.realtimeSinceStartup;
                    }
                }
            }

            if (Application.isPlaying)
            {
                bool hasRoadTerrain = cfg != null
                    && ((cfg.RoadTerrainHeights != null && cfg.RoadTerrainHeights.Count > 0)
                        || (cfg.RoadTerrainAlphas != null && cfg.RoadTerrainAlphas.Count > 0));
                if (hasRoadTerrain)
                {
                    List<RoadTerrainSegment> segments = BuildRoadTerrainSegments(placedCells, n, m, cellSize,
                        ctx.GridOriginX, ctx.GridOriginZ);
                    QueueRoadTerrainModify(ctx, segments);
                }

                // 合并提交（先高度后纹理，与 ModifyTerrain 的顺序一致）
                bool heightChanged = false;
                if (TerrainUtils.HasPendingHeightBatch)
                {
                    yield return TerrainUtils.CommitHeightBatch();
                    heightChanged = TerrainUtils.LastHeightBatchPixels > 0;
                }
                if (TerrainUtils.HasPendingAlphaBatch) yield return TerrainUtils.CommitAlphaBatch();
                if (heightChanged)
                {
                    TerrainClearer.MarkTerrainChanged();
                    TerrainClearer.Flush();
                }
            }
        }

        /// <summary>把已放置的道路格切成连续线段：先横向合并、再纵向合并剩余格（被横向街/路口截断的竖街拆成多段），最后孤立格各自成段。</summary>
        private static List<RoadTerrainSegment> BuildRoadTerrainSegments(bool[,] roadCells, int n, int m,
            float cellSize, float originX, float originZ)
        {
            List<RoadTerrainSegment> segments = new();
            bool[,] used = new bool[n, m];

            for (int z = 0; z < m; z++)
            {
                int x = 0;
                while (x < n)
                {
                    if (!roadCells[x, z])
                    {
                        ++x;
                        continue;
                    }
                    int x0 = x;
                    while (x < n && roadCells[x, z]) ++x;
                    int len = x - x0;
                    if (len < 2) continue;
                    for (int k = x0; k < x; k++) used[k, z] = true;
                    segments.Add(new RoadTerrainSegment
                    {
                        CenterX = originX + (x0 + x) * cellSize * 0.5f,
                        CenterZ = originZ + (z + 0.5f) * cellSize,
                        Length = len * cellSize,
                        YawDeg = 0f,
                        CellCount = len,
                    });
                }
            }

            for (int x = 0; x < n; x++)
            {
                int z = 0;
                while (z < m)
                {
                    if (used[x, z] || !roadCells[x, z])
                    {
                        ++z;
                        continue;
                    }
                    int z0 = z;
                    while (z < m && roadCells[x, z] && !used[x, z]) ++z;
                    int len = z - z0;
                    if (len < 2) continue;
                    for (int k = z0; k < z; k++) used[x, k] = true;
                    segments.Add(new RoadTerrainSegment
                    {
                        CenterX = originX + (x + 0.5f) * cellSize,
                        CenterZ = originZ + (z0 + z) * cellSize * 0.5f,
                        Length = len * cellSize,
                        YawDeg = 90f,
                        CellCount = len,
                    });
                }
            }

            for (int x = 0; x < n; x++)
            {
                for (int z = 0; z < m; z++)
                {
                    if (!roadCells[x, z] || used[x, z]) continue;
                    bool hasX = IsPlacedRoad(roadCells, n, m, x - 1, z) || IsPlacedRoad(roadCells, n, m, x + 1, z);
                    bool hasZ = IsPlacedRoad(roadCells, n, m, x, z - 1) || IsPlacedRoad(roadCells, n, m, x, z + 1);
                    used[x, z] = true;
                    segments.Add(new RoadTerrainSegment
                    {
                        CenterX = originX + (x + 0.5f) * cellSize,
                        CenterZ = originZ + (z + 0.5f) * cellSize,
                        Length = cellSize,
                        YawDeg = !hasX && hasZ ? 90f : 0f,
                        CellCount = 1,
                    });
                }
            }

            return segments;
        }

        private static bool IsPlacedRoad(bool[,] roadCells, int n, int m, int x, int z)
        {
            return x >= 0 && z >= 0 && x < n && z < m && roadCells[x, z];
        }

        /// <summary>按线段入队区域配置的道路高度/纹理修改：多格线段把沿线路方向的内外半长按线段长度展开，只保留端部羽化余量。</summary>
        private static void QueueRoadTerrainModify(RegionLayoutContext ctx, List<RoadTerrainSegment> segments)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            if (cfg == null || segments == null || segments.Count == 0) return;
            bool hasHeight = cfg.RoadTerrainHeights != null && cfg.RoadTerrainHeights.Count > 0;
            bool hasAlpha = cfg.RoadTerrainAlphas != null && cfg.RoadTerrainAlphas.Count > 0;
            if (!hasHeight && !hasAlpha) return;
            float cellSize = ResolveCellSize(cfg);
            Transform root = ctx.Root;

            for (int i = 0; i < segments.Count; i++)
            {
                RoadTerrainSegment seg = segments[i];
                float worldYaw = ctx.RotationDeg + seg.YawDeg;
                Quaternion rotation = Quaternion.Euler(0f, worldYaw, 0f);
                Vector3 segmentCenter = root.TransformPoint(new Vector3(seg.CenterX, 0f, seg.CenterZ));

                if (hasHeight)
                {
                    for (int j = 0; j < cfg.RoadTerrainHeights.Count; j++)
                    {
                        RoadTerrainHeightEntry entry = cfg.RoadTerrainHeights[j];
                        if (entry == null) continue;
                        Vector2 outer = entry.GetOuterHalfSize();
                        Vector2 inner = entry.GetInnerHalfSize(outer);
                        ShapeType entryShape = entry.shape;
                        if (seg.CellCount > 1)
                        {
                            ExpandSegmentHalfSizes(cellSize, seg, ref inner, ref outer);
                            entryShape = ShapeType.Rectangle;
                        }
                        Vector3 center = segmentCenter + rotation * entry.localPos;
                        TerrainUtils.QueueHeightMapBatch(center, worldYaw, entryShape,
                            inner, outer, entry.depth);
                    }
                }

                if (hasAlpha)
                {
                    for (int j = 0; j < cfg.RoadTerrainAlphas.Count; j++)
                    {
                        RoadTerrainAlphaEntry entry = cfg.RoadTerrainAlphas[j];
                        if (entry == null || !entry.layer) continue;
                        var (alphaInner, alphaOuter) = entry.GetHalfSizes();
                        Vector2 inner = alphaInner;
                        Vector2 outer = alphaOuter;
                        ShapeType entryShape = entry.shape;
                        if (seg.CellCount > 1)
                        {
                            ExpandSegmentHalfSizes(cellSize, seg, ref inner, ref outer);
                            entryShape = ShapeType.Rectangle;
                        }
                        Vector3 center = segmentCenter + rotation * entry.localPos;
                        TerrainUtils.QueueAlphaMapBatch(center, worldYaw, entryShape,
                            inner, outer, entry.layer, entry.weight);
                    }
                }
            }
        }

        /// <summary>多格线段沿本地 X 展开：内半长 = 半线段长 + (原内半长 - 半格)，外半长同理，保留端部羽化余量。</summary>
        private static void ExpandSegmentHalfSizes(float cellSize, RoadTerrainSegment seg,
            ref Vector2 inner, ref Vector2 outer)
        {
            float halfCell = cellSize * 0.5f;
            float halfLength = seg.Length * 0.5f;
            float innerX = halfLength + (inner.x - halfCell);
            float outerX = halfLength + (outer.x - halfCell);
            inner = new Vector2(Mathf.Max(0f, innerX), inner.y);
            outer = new Vector2(Mathf.Max(inner.x, outerX), outer.y);
        }

        private static bool IsRoadCell(RegionTileKind[,] tiles, int n, int m, int x, int z)
        {
            return x >= 0 && z >= 0 && x < n && z < m && tiles[x, z] == RegionTileKind.Road;
        }

        /// <summary>放一格路面件（10m 长）：长度按格宽缩放，宽度按配置街宽缩放。</summary>
        private static bool PlaceRoadPiece(RegionLayoutContext ctx, List<RegionPrefabEntry> roads, Vector3 localPos,
            float localYawDeg)
        {
            RegionPrefabEntry entry = PickWeighted(roads, ctx.Rnd);
            float sw = ctx.Cfg.StreetWidth;
            float cellSize = ResolveCellSize(ctx.Cfg);
            Vector2 half = new(cellSize * 0.5f, sw * 0.5f);
            if (!InTerrainClip(ctx, localPos, localYawDeg, half)) return false;
            if (ClearedByPendingMission(ctx, localPos, localYawDeg, half, true)) return false;
            GameObject instance = InstantiatePart(ctx, entry.Key, localPos, localYawDeg,
                new Vector3(cellSize / entry.Value.x, 1f, sw / entry.Value.y));
            NotifyPartPlaced(ctx, instance, half);
            return true;
        }

        /// <summary>放一块路口预制体：占地缩放到街宽 × 街宽；没配路口预制体时用路面预制体补这个方块。</summary>
        private static bool PlaceCross(RegionLayoutContext ctx, List<RegionPrefabEntry> roads,
            List<RegionPrefabEntry> crosses, Vector3 localPos)
        {
            RegionPrefabEntry entry = crosses.Count > 0 ? PickWeighted(crosses, ctx.Rnd) : PickWeighted(roads, ctx.Rnd);
            float sw = ctx.Cfg.StreetWidth;
            Vector2 half = new(sw * 0.5f, sw * 0.5f);
            if (!InTerrainClip(ctx, localPos, 0f, half)) return false;
            if (ClearedByPendingMission(ctx, localPos, 0f, half, true)) return false;
            GameObject instance = InstantiatePart(ctx, entry.Key, localPos, 0f,
                new Vector3(sw / entry.Value.x, 1f, sw / entry.Value.y));
            NotifyPartPlaced(ctx, instance, half);
            return true;
        }

        /// <summary>放一块三交叉路口（T 型）预制体：占地缩放到街宽 × 街宽；没配三叉表时退回十字路口那套。</summary>
        /// <param name="localYawDeg">按预制体"贯通路沿本地 X、断头路从本地 -Z 接入"的约定补的角度</param>
        private static bool PlaceTJunction(RegionLayoutContext ctx, List<RegionPrefabEntry> roads,
            List<RegionPrefabEntry> crosses, List<RegionPrefabEntry> tJunctions, Vector3 localPos, float localYawDeg)
        {
            if (tJunctions.Count == 0)
            {
                return PlaceCross(ctx, roads, crosses, localPos);
            }

            RegionPrefabEntry entry = PickWeighted(tJunctions, ctx.Rnd);
            float sw = ctx.Cfg.StreetWidth;
            Vector2 half = new(sw * 0.5f, sw * 0.5f);
            if (!InTerrainClip(ctx, localPos, localYawDeg, half)) return false;
            if (ClearedByPendingMission(ctx, localPos, localYawDeg, half, true)) return false;
            GameObject instance = InstantiatePart(ctx, entry.Key, localPos, localYawDeg,
                new Vector3(sw / entry.Value.x, 1f, sw / entry.Value.y));
            NotifyPartPlaced(ctx, instance, half);
            return true;
        }

        /// <summary>放环路拐角（两条垂直道路的 L 型交口）：占地缩放到街宽 × 街宽；没配拐角预制体时沿用十字路口那套。</summary>
        /// <param name="localYawDeg">按预制体"两条路臂分别朝本地 +X / +Z"的约定补的角度：(-X,-Z)=0、(-X,+Z)=90、(+X,+Z)=180、(+X,-Z)=270</param>
        private static bool PlaceRoadCorner(RegionLayoutContext ctx, List<RegionPrefabEntry> roads,
            List<RegionPrefabEntry> crosses, List<RegionPrefabEntry> roadCorners, Vector3 localPos, float localYawDeg)
        {
            if (roadCorners.Count == 0)
            {
                return PlaceCross(ctx, roads, crosses, localPos);
            }

            RegionPrefabEntry entry = PickWeighted(roadCorners, ctx.Rnd);
            float sw = ctx.Cfg.StreetWidth;
            Vector2 half = new(sw * 0.5f, sw * 0.5f);
            if (!InTerrainClip(ctx, localPos, localYawDeg, half)) return false;
            if (ClearedByPendingMission(ctx, localPos, localYawDeg, half, true)) return false;
            GameObject instance = InstantiatePart(ctx, entry.Key, localPos, localYawDeg,
                new Vector3(sw / entry.Value.x, 1f, sw / entry.Value.y));
            NotifyPartPlaced(ctx, instance, half);
            return true;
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
            float cellSize = ResolveCellSize(ctx.Cfg);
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
                        lz = cz + halfNormal + cellSize * 0.5f;
                        break;
                    case 1:
                        lx = cx + halfNormal + cellSize * 0.5f;
                        lz = cz + along;
                        break;
                    case 2:
                        lx = cx + along;
                        lz = cz - halfNormal - cellSize * 0.5f;
                        break;
                    default:
                        lx = cx - halfNormal - cellSize * 0.5f;
                        lz = cz + along;
                        break;
                }

                int cellX = Mathf.FloorToInt((lx - ctx.GridOriginX) / cellSize);
                int cellZ = Mathf.FloorToInt((lz - ctx.GridOriginZ) / cellSize);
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
            float cellSize = ResolveCellSize(ctx.Cfg);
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
                        lz = cz + halfNormal + cellSize * 0.5f;
                        break;
                    case 1:
                        lx = cx + halfNormal + cellSize * 0.5f;
                        lz = cz + along;
                        break;
                    case 2:
                        lx = cx + along;
                        lz = cz - halfNormal - cellSize * 0.5f;
                        break;
                    default:
                        lx = cx - halfNormal - cellSize * 0.5f;
                        lz = cz + along;
                        break;
                }

                int cellX = Mathf.FloorToInt((lx - ctx.GridOriginX) / cellSize);
                int cellZ = Mathf.FloorToInt((lz - ctx.GridOriginZ) / cellSize);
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
    }
}
