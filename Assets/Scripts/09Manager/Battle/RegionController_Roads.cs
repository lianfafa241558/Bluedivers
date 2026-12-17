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

        /// <summary>放一格路面件（10m 长）：长度按格宽缩放，宽度按配置街宽缩放。</summary>
        private static void PlaceRoadPiece(RegionLayoutContext ctx, List<RegionPrefabEntry> roads, Vector3 localPos,
            float localYawDeg)
        {
            RegionPrefabEntry entry = PickWeighted(roads, ctx.Rnd);
            float sw = ctx.Cfg.StreetWidth;
            float cellSize = ResolveCellSize(ctx.Cfg);
            Vector2 half = new(cellSize * 0.5f, sw * 0.5f);
            if (ClearedByPendingMission(ctx, localPos, localYawDeg, half, true)) return;
            GameObject instance = InstantiatePart(ctx, entry.Key, localPos, localYawDeg,
                new Vector3(cellSize / entry.Value.x, 1f, sw / entry.Value.y));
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
