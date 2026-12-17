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
