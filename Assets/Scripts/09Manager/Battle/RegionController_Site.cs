using System.Collections;
using FPSGame.Core;
using FPSGame.Utils;
using UnityEngine;

namespace FPSGame.Managers
{
    // RegionController 分部：选址评分与地形处理
    public partial class RegionController
    {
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

        /// <summary>越界选址：区域完整尺寸不变，沿随机方向平移中心，使旋转矩形与目标范围（中心 terrainCenter、
        /// 半尺寸 terrainHalf，调用方传可玩矩形）的交集面积等于 <paramref name="targetArea"/>；居中已满足（≤目标或居中已不足目标）时直接居中。
        /// 返回值为世界 XZ 中心，允许落到地图外。</summary>
        private static Vector2 PickOverflowCenter(System.Random rnd, Vector2 terrainCenter, float halfW, float halfD,
            float yawDeg, Vector2 terrainHalf, float targetArea)
        {
            Vector2 half = new(halfW, halfD);
            float centeredArea = IntersectionArea(terrainCenter, half, yawDeg, terrainCenter, terrainHalf);
            if (targetArea <= 0f || centeredArea <= targetArea + 0.5f) return terrainCenter;

            double angle = rnd.NextDouble() * System.Math.PI * 2.0;
            Vector2 dir = new((float)System.Math.Cos(angle), (float)System.Math.Sin(angle));
            float rad = yawDeg * Mathf.Deg2Rad;
            float c = Mathf.Abs(Mathf.Cos(rad));
            float s = Mathf.Abs(Mathf.Sin(rad));
            float aabbHalfX = halfW * c + halfD * s;
            float aabbHalfZ = halfW * s + halfD * c;
            // 位移上界：区域与地形完全分离的距离
            float hi = Mathf.Abs(dir.x) * (aabbHalfX + terrainHalf.x)
                + Mathf.Abs(dir.y) * (aabbHalfZ + terrainHalf.y) + 1f;
            float lo = 0f;
            for (int i = 0; i < 32; i++)
            {
                float mid = (lo + hi) * 0.5f;
                float covered = IntersectionArea(terrainCenter + dir * mid, half, yawDeg, terrainCenter, terrainHalf);
                if (covered >= targetArea) lo = mid;
                else hi = mid;
            }

            return terrainCenter + dir * lo;
        }

        /// <summary>旋转矩形（中心 center、半尺寸 half、朝向 yawDeg）与轴对齐地形矩形（中心 rectCenter、半尺寸 rectHalf）的交集面积（世界 XZ）。</summary>
        private static float IntersectionArea(Vector2 center, Vector2 half, float yawDeg, Vector2 rectCenter, Vector2 rectHalf)
        {
            float rad = yawDeg * Mathf.Deg2Rad;
            float c = Mathf.Cos(rad);
            float s = Mathf.Sin(rad);
            Vector2[] poly = new Vector2[16];
            Vector2[] buf = new Vector2[16];
            Vector2[] local =
            {
                new(-half.x, -half.y), new(half.x, -half.y),
                new(half.x, half.y), new(-half.x, half.y)
            };
            for (int i = 0; i < 4; i++)
            {
                float lx = local[i].x, lz = local[i].y;
                poly[i] = new Vector2(
                    center.x - rectCenter.x + lx * c + lz * s,
                    center.y - rectCenter.y - lx * s + lz * c);
            }

            int count = 4;
            count = ClipPolygonPlane(poly, buf, count, 0, -rectHalf.x, true);
            count = ClipPolygonPlane(buf, poly, count, 0, rectHalf.x, false);
            count = ClipPolygonPlane(poly, buf, count, 1, -rectHalf.y, true);
            count = ClipPolygonPlane(buf, poly, count, 1, rectHalf.y, false);
            if (count < 3) return 0f;

            float area = 0f;
            for (int i = 0; i < count; i++)
            {
                Vector2 a = poly[i];
                Vector2 b = poly[(i + 1) % count];
                area += a.x * b.y - b.x * a.y;
            }

            return Mathf.Abs(area) * 0.5f;
        }

        /// <summary>用一条轴对齐半平面裁剪凸多边形（axis 0=X / 1=Y；keepGreater = 保留 &gt;= bound 一侧）；返回裁剪后顶点数。</summary>
        private static int ClipPolygonPlane(Vector2[] src, Vector2[] dst, int count, int axis, float bound, bool keepGreater)
        {
            if (count <= 0) return 0;
            int outCount = 0;
            Vector2 prev = src[count - 1];
            bool prevIn = keepGreater ? prev[axis] >= bound : prev[axis] <= bound;
            for (int i = 0; i < count; i++)
            {
                Vector2 cur = src[i];
                bool curIn = keepGreater ? cur[axis] >= bound : cur[axis] <= bound;
                if (curIn != prevIn)
                {
                    float denom = cur[axis] - prev[axis];
                    float t = Mathf.Abs(denom) > 1e-6f ? (bound - prev[axis]) / denom : 0f;
                    Vector2 hit = Vector2.LerpUnclamped(prev, cur, t);
                    if (outCount < dst.Length) dst[outCount++] = hit;
                }
                if (curIn && outCount < dst.Length) dst[outCount++] = cur;
                prev = cur;
                prevIn = curIn;
            }

            return outCount;
        }

        /// <summary>区域覆盖范围内（只计地形内与旋转矩形相交处）的平均地表高度，供越界模式压平使用。</summary>
        private static float SampleMeanHeightInTerrain(Vector2 center, float halfW, float halfD, float yawDeg, Terrain terrain)
        {
            if (terrain == null) return TerrainUtils.WSToHeight(center);
            Vector3 tPos = terrain.transform.position;
            Vector3 tSize = terrain.terrainData.size;
            if (tSize.x <= 0f || tSize.z <= 0f) return TerrainUtils.WSToHeight(center);

            float step = Mathf.Max(4f, Mathf.Min(Mathf.Min(tSize.x, tSize.z) / 10f, Mathf.Min(halfW, halfD) / 5f));
            float rad = yawDeg * Mathf.Deg2Rad;
            float c = Mathf.Cos(rad);
            float s = Mathf.Sin(rad);
            float sum = 0f;
            int count = 0;
            for (float wx = tPos.x + step * 0.5f; wx < tPos.x + tSize.x; wx += step)
            {
                for (float wz = tPos.z + step * 0.5f; wz < tPos.z + tSize.z; wz += step)
                {
                    float dx = wx - center.x, dz = wz - center.y;
                    float lx = dx * c - dz * s;
                    float lz = dx * s + dz * c;
                    if (Mathf.Abs(lx) > halfW || Mathf.Abs(lz) > halfD) continue;
                    sum += TerrainUtils.WSToHeight(new Vector2(wx, wz));
                    ++count;
                }
            }

            return count > 0 ? sum / count : TerrainUtils.WSToHeight(center);
        }

        /// <summary>按地形像素把区域内（内框 + 过渡带）的地形压平到 targetHeight；中心点可在地形外，只改地形内的像素。
        /// <para>与 <see cref="TerrainUtils.ModifyHeightMapRect"/> 的区别：那个用居中 patch，中心越界/外框大于地形时
        /// patch 被裁到地形边后与中心错位；这里直接用世界像素坐标判定区域内外，裁剪正确。</para></summary>
        private static IEnumerator FlattenTerrainInRegion(Terrain terrain, Vector2 center, Vector2 innerHalf,
            float feather, float yawDeg, float targetHeight)
        {
            if (terrain == null) yield break;
            TerrainData terrainData = terrain.terrainData;
            if (terrainData == null) yield break;
            int res = terrainData.heightmapResolution;
            Vector3 tPos = terrain.transform.position;
            Vector3 tSize = terrainData.size;
            if (res < 2 || tSize.x <= 0f || tSize.z <= 0f || tSize.y <= 0f) yield break;

            float worldPerX = tSize.x / (res - 1);
            float worldPerZ = tSize.z / (res - 1);
            float rad = yawDeg * Mathf.Deg2Rad;
            float c = Mathf.Cos(rad);
            float s = Mathf.Sin(rad);
            float outerHalfX = innerHalf.x + feather;
            float outerHalfZ = innerHalf.y + feather;
            float boundX = outerHalfX * Mathf.Abs(c) + outerHalfZ * Mathf.Abs(s);
            float boundZ = outerHalfX * Mathf.Abs(s) + outerHalfZ * Mathf.Abs(c);
            float minWX = center.x - boundX;
            float maxWX = center.x + boundX;
            float minWZ = center.y - boundZ;
            float maxWZ = center.y + boundZ;
            int x0 = Mathf.Clamp(Mathf.FloorToInt((minWX - tPos.x) / worldPerX), 0, res - 1);
            int x1 = Mathf.Clamp(Mathf.CeilToInt((maxWX - tPos.x) / worldPerX), 0, res - 1);
            int y0 = Mathf.Clamp(Mathf.FloorToInt((minWZ - tPos.z) / worldPerZ), 0, res - 1);
            int y1 = Mathf.Clamp(Mathf.CeilToInt((maxWZ - tPos.z) / worldPerZ), 0, res - 1);
            if (x1 < x0 || y1 < y0) yield break;

            float targetHeight01 = Mathf.Clamp01((targetHeight - tPos.y) / tSize.y);
            float featherSafe = Mathf.Max(0.01f, feather);
            const int ChunkSize = 128;
            TerrainUtils.BeginStamp();
            float frameStart = Time.realtimeSinceStartup;
            for (int yBase = y0; yBase <= y1; yBase += ChunkSize)
            {
                int bh = Mathf.Min(ChunkSize, y1 - yBase + 1);
                for (int xBase = x0; xBase <= x1; xBase += ChunkSize)
                {
                    int bw = Mathf.Min(ChunkSize, x1 - xBase + 1);
                    float[,] heights = terrainData.GetHeights(xBase, yBase, bw, bh);
                    for (int py = 0; py < bh; py++)
                    {
                        float wz = tPos.z + (yBase + py) * worldPerZ;
                        float dz = wz - center.y;
                        for (int px = 0; px < bw; px++)
                        {
                            float wx = tPos.x + (xBase + px) * worldPerX;
                            float dx = wx - center.x;
                            float lx = dx * c - dz * s;
                            float lz = dx * s + dz * c;
                            float tx = (Mathf.Abs(lx) - innerHalf.x) / featherSafe;
                            float tz = (Mathf.Abs(lz) - innerHalf.y) / featherSafe;
                            float power = Mathf.Clamp01(1f - Mathf.Max(tx, tz));
                            if (power <= 0f) continue;
                            heights[py, px] = Mathf.Lerp(heights[py, px], targetHeight01, power);
                        }
                    }

                    terrainData.SetHeights(xBase, yBase, heights);
                    if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                    {
                        yield return null;
                        frameStart = Time.realtimeSinceStartup;
                    }
                }
            }

            terrainData.SyncHeightmap();
            TerrainUtils.EndStamp();
            TerrainUtils.AsyncRefresh(true);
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

        /// <summary>在区域范围内的地形 alphamap 上批量绘制：区域矩形内所有像素（含道路下方）城市地面占 65%、
        /// 原有地表纹理按原比例保留 35%，道路不再单独覆盖纹理。</summary>
        private static IEnumerator PaintTerrainAlpha(RegionLayoutContext ctx, Terrain terrain)
        {
            // 等路面/建筑等 ModifyTerrain 全部刷完再盖城市地面；否则它们隔帧写回的旧快照会覆盖这里刷的层
            while (TerrainUtils.IsStampingTerrain) yield return null;
            yield return TerrainUtils.AcquireAlphaWrite();
            try
            {
                yield return PaintTerrainAlphaCore(ctx, terrain);
            }
            finally
            {
                TerrainUtils.ReleaseAlphaWrite();
            }
        }

        private static IEnumerator PaintTerrainAlphaCore(RegionLayoutContext ctx, Terrain terrain)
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
    }
}
