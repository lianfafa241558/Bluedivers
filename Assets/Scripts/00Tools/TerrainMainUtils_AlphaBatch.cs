using System.Collections;
using System.Collections.Generic;
using FPSGame.Core;
using UnityEngine;

namespace FPSGame.Utils
{
    // TerrainUtils 分部：alphamap 批量修改（收集 → 一次提交），用于把大量重复的纹理修改合并成整块读写
    public static partial class TerrainUtils
    {
        /// <summary>一条待提交的 alphamap 修改（世界空间中心 + 绕 Y 朝向）。</summary>
        private struct PendingAlphaOp
        {
            public Vector3 Center;
            public float AngleDeg;
            public ShapeType Shape;
            public Vector2 InnerHalfSize;
            public Vector2 OuterHalfSize;
            public TerrainLayer Layer;
            public float Weight;
        }

        /// <summary>解析后的运行期条目：世界中心/朝向 + alphamap 像素包围盒。</summary>
        private struct ResolvedAlphaOp
        {
            public Vector3 Center;
            public ShapeType Shape;
            public Vector2 InnerHalfSize;
            public Vector2 OuterHalfSize;
            public int LayerIndex;
            public float Weight;
            public float CosA;
            public float SinA;
            public bool RotateRect;
            public int MinX;
            public int MinY;
            public int MaxX;
            public int MaxY;
        }

        private static readonly List<PendingAlphaOp> pendingAlphaOps = new();
        private static readonly List<ResolvedAlphaOp> resolvedAlphaOps = new();

        /// <summary>是否攒有待提交的批量 alphamap 修改。</summary>
        public static bool HasPendingAlphaBatch => pendingAlphaOps.Count > 0;

        /// <summary>入队一条 alphamap 修改（世界坐标中心、绕 Y 朝向角）。</summary>
        public static void QueueAlphaMapBatch(Vector3 worldCenter, float yawDeg, ShapeType shape,
            Vector2 innerHalfSize, Vector2 outerHalfSize, TerrainLayer layer, float weight)
        {
            if (layer == null) return;
            pendingAlphaOps.Add(new PendingAlphaOp
            {
                Center = worldCenter,
                AngleDeg = yawDeg,
                Shape = shape,
                InnerHalfSize = innerHalfSize,
                OuterHalfSize = outerHalfSize,
                Layer = layer,
                Weight = weight,
            });
        }

        /// <summary>丢弃尚未提交的批量 alphamap 修改（换地形/重新生成区域前清理残留）。</summary>
        public static void ResetAlphaBatch()
        {
            pendingAlphaOps.Clear();
            resolvedAlphaOps.Clear();
        }

        /// <summary>
        /// 一次性提交所有入队的 alphamap 修改：只按所有条目的并集包围盒分 128×128 分块各读-改-写一次，
        /// 每条修改只扫自己的像素范围；层权重规则与逐部件 <see cref="ModifyAlphaMap"/> 一致。
        /// </summary>
        public static IEnumerator CommitAlphaBatch()
        {
            if (pendingAlphaOps.Count == 0) yield break;

            BeginStamp();
            yield return AcquireAlphaWrite();
            try
            {
                yield return CommitAlphaBatchCore();
            }
            finally
            {
                ReleaseAlphaWrite();
                EndStamp();
                pendingAlphaOps.Clear();
                resolvedAlphaOps.Clear();
            }
        }

        private static IEnumerator CommitAlphaBatchCore()
        {
            if (!Main)
            {
                Debug.LogError($"[TerrainUtils] 批量纹理修改：主地形不存在，丢弃 {pendingAlphaOps.Count} 条");
                yield break;
            }

            TerrainData terrainData = data;
            if (terrainData == null) yield break;
            int res = terrainData.alphamapResolution;
            int layerCount = terrainData.alphamapLayers;
            TerrainLayer[] layers = terrainData.terrainLayers;
            Vector3 tPos = Main.transform.position;
            Vector3 tSize = terrainData.size;
            if (res <= 0 || layerCount <= 0 || tSize.x <= 0f || tSize.z <= 0f) yield break;

            float worldPerPixelX = tSize.x / res;
            float worldPerPixelZ = tSize.z / res;

            resolvedAlphaOps.Clear();
            int minX = res, minY = res, maxX = -1, maxY = -1;
            HashSet<TerrainLayer> missingLayers = null;
            for (int i = 0; i < pendingAlphaOps.Count; i++)
            {
                PendingAlphaOp op = pendingAlphaOps[i];
                if (op.Shape != ShapeType.Circle && op.Shape != ShapeType.Ellipse && op.Shape != ShapeType.Rectangle)
                {
                    Debug.LogError("[TerrainUtils] 批量纹理修改使用了错误的形状" + op.Shape);
                    continue;
                }

                int layerIndex = FindAlphaLayerIndex(layers, op.Layer);
                if (layerIndex < 0)
                {
                    // 地形层缺失只记一次，避免同类道路每条都刷一条报错
                    missingLayers ??= new HashSet<TerrainLayer>();
                    if (missingLayers.Add(op.Layer))
                    {
                        Debug.LogError($"[ModifyTerrain] 地形层「{op.Layer.name}」不在当前地形的层列表里，纹理条目已跳过");
                    }
                    continue;
                }

                Vector3 center = op.Center;
                float angleDeg = op.AngleDeg;
                bool rotateRect = op.Shape == ShapeType.Rectangle && !Mathf.Approximately(angleDeg, 0f);
                float cosA = 1f;
                float sinA = 0f;
                if (rotateRect)
                {
                    float rad = angleDeg * Mathf.Deg2Rad;
                    cosA = Mathf.Cos(rad);
                    sinA = Mathf.Sin(rad);
                }

                // 形状在世界 XZ 的包围半长：矩形按旋转展开，圆/椭圆按旧口径取 outerHalfSize.x
                float halfX;
                float halfZ;
                if (op.Shape == ShapeType.Rectangle)
                {
                    float ox = Mathf.Max(0f, op.OuterHalfSize.x);
                    float oz = Mathf.Max(0f, op.OuterHalfSize.y);
                    if (rotateRect)
                    {
                        halfX = Mathf.Abs(cosA) * ox + Mathf.Abs(sinA) * oz;
                        halfZ = Mathf.Abs(sinA) * ox + Mathf.Abs(cosA) * oz;
                    }
                    else
                    {
                        halfX = ox;
                        halfZ = oz;
                    }
                }
                else
                {
                    halfX = Mathf.Max(0f, op.OuterHalfSize.x);
                    halfZ = halfX;
                }

                int bx0 = Mathf.FloorToInt((center.x - halfX - tPos.x) / worldPerPixelX);
                int bx1 = Mathf.CeilToInt((center.x + halfX - tPos.x) / worldPerPixelX);
                int by0 = Mathf.FloorToInt((center.z - halfZ - tPos.z) / worldPerPixelZ);
                int by1 = Mathf.CeilToInt((center.z + halfZ - tPos.z) / worldPerPixelZ);
                if (bx1 < 0 || by1 < 0 || bx0 > res - 1 || by0 > res - 1) continue;
                bx0 = Mathf.Clamp(bx0, 0, res - 1);
                bx1 = Mathf.Clamp(bx1, 0, res - 1);
                by0 = Mathf.Clamp(by0, 0, res - 1);
                by1 = Mathf.Clamp(by1, 0, res - 1);

                resolvedAlphaOps.Add(new ResolvedAlphaOp
                {
                    Center = center,
                    Shape = op.Shape,
                    InnerHalfSize = op.InnerHalfSize,
                    OuterHalfSize = op.OuterHalfSize,
                    LayerIndex = layerIndex,
                    Weight = op.Weight,
                    CosA = cosA,
                    SinA = sinA,
                    RotateRect = rotateRect,
                    MinX = bx0,
                    MinY = by0,
                    MaxX = bx1,
                    MaxY = by1,
                });
                if (bx0 < minX) minX = bx0;
                if (by0 < minY) minY = by0;
                if (bx1 > maxX) maxX = bx1;
                if (by1 > maxY) maxY = by1;
            }

            if (resolvedAlphaOps.Count == 0 || maxX < minX || maxY < minY) yield break;

            const int ChunkSize = 128;
            long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            float frameStart = Time.realtimeSinceStartup;
            int chunkCount = 0;
            for (int cy = minY; cy <= maxY; cy += ChunkSize)
            {
                int ch = Mathf.Min(ChunkSize, maxY - cy + 1);
                for (int cx = minX; cx <= maxX; cx += ChunkSize)
                {
                    int cw = Mathf.Min(ChunkSize, maxX - cx + 1);
                    // 并集包围盒内可能有些块根本没有条目（稀疏道路），整块跳过不读不写
                    bool hasOp = false;
                    for (int oi = 0; oi < resolvedAlphaOps.Count; oi++)
                    {
                        ResolvedAlphaOp check = resolvedAlphaOps[oi];
                        if (check.MaxX < cx || check.MinX > cx + cw - 1
                            || check.MaxY < cy || check.MinY > cy + ch - 1) continue;
                        hasOp = true;
                        break;
                    }
                    if (!hasOp) continue;

                    float[,,] alphas = terrainData.GetAlphamaps(cx, cy, cw, ch);
                    for (int oi = 0; oi < resolvedAlphaOps.Count; oi++)
                    {
                        ResolvedAlphaOp op = resolvedAlphaOps[oi];
                        int ix0 = Mathf.Max(cx, op.MinX);
                        int ix1 = Mathf.Min(cx + cw - 1, op.MaxX);
                        int iy0 = Mathf.Max(cy, op.MinY);
                        int iy1 = Mathf.Min(cy + ch - 1, op.MaxY);
                        if (ix0 > ix1 || iy0 > iy1) continue;
                        ApplyAlphaOp(alphas, cx, cy, ix0, iy0, ix1, iy1, op,
                            tPos, worldPerPixelX, worldPerPixelZ, layerCount);
                    }
                    terrainData.SetAlphamaps(cx, cy, alphas);
                    ++chunkCount;

                    if (Time.realtimeSinceStartup - frameStart >= maxTimePerFrame)
                    {
                        yield return null;
                        frameStart = Time.realtimeSinceStartup;
                    }
                }
            }

            float elapsedMs = (float)(System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000f
                              / System.Diagnostics.Stopwatch.Frequency;
            NetSyncLog.LoadLog("区域", $"批量纹理：合并 {resolvedAlphaOps.Count} 条、写 {chunkCount} 个 128 块、耗时 {elapsedMs:F1}ms");
        }

        private static int FindAlphaLayerIndex(TerrainLayer[] layers, TerrainLayer layer)
        {
            if (layers == null || layer == null) return -1;
            for (int i = 0; i < layers.Length; i++)
            {
                if (layers[i] == layer) return i;
            }
            return -1;
        }

        /// <summary>把单条修改叠加到当前分块 alphas 的 [ix0..ix1]×[iy0..iy1]（全局像素下标）内；规则同 ModifyAlphaMapCore。</summary>
        private static void ApplyAlphaOp(float[,,] alphas, int chunkX, int chunkY,
            int ix0, int iy0, int ix1, int iy1, ResolvedAlphaOp op,
            Vector3 tPos, float worldPerPixelX, float worldPerPixelZ, int layerCount)
        {
            int targetLayer = op.LayerIndex;
            float weight = layerCount > 1 ? Mathf.Clamp01(op.Weight) : 1f;
            int fallbackLayer = targetLayer == 0 ? (layerCount > 1 ? 1 : 0) : 0;

            for (int gy = iy0; gy <= iy1; gy++)
            {
                int py = gy - chunkY;
                float wz = tPos.z + (gy + 0.5f) * worldPerPixelZ - op.Center.z;
                for (int gx = ix0; gx <= ix1; gx++)
                {
                    float wx = tPos.x + (gx + 0.5f) * worldPerPixelX - op.Center.x;
                    float lx = op.RotateRect ? wx * op.CosA - wz * op.SinA : wx;
                    float lz = op.RotateRect ? wx * op.SinA + wz * op.CosA : wz;

                    float power;
                    if (op.Shape == ShapeType.Rectangle)
                    {
                        float outerX = op.OuterHalfSize.x;
                        float outerZ = op.OuterHalfSize.y;
                        float ax = Mathf.Abs(lx);
                        float az = Mathf.Abs(lz);
                        if (ax > outerX || az > outerZ) continue;
                        float tx = (ax - op.InnerHalfSize.x) / Mathf.Max(MinFalloffWidth, outerX - op.InnerHalfSize.x);
                        float tz = (az - op.InnerHalfSize.y) / Mathf.Max(MinFalloffWidth, outerZ - op.InnerHalfSize.y);
                        power = Mathf.Clamp01(1f - Mathf.Max(tx, tz));
                    }
                    else if (op.Shape == ShapeType.Circle)
                    {
                        float outer = op.OuterHalfSize.x;
                        if (outer <= 0f) continue;
                        float dist = Mathf.Sqrt(wx * wx + wz * wz);
                        if (dist > outer) continue;
                        float span = 1f - op.InnerHalfSize.x / outer;
                        power = span > 1e-5f ? Mathf.Clamp01((1f - dist / outer) / span) : 1f;
                    }
                    else
                    {
                        // 椭圆沿用历史口径：按方框归一化（同 ModifyAlphaMapCore）
                        float outer = op.OuterHalfSize.x;
                        if (outer <= 0f) continue;
                        float normalized = Mathf.Max(Mathf.Abs(wx) * 2f, Mathf.Abs(wz) * 2f) / outer;
                        if (normalized > 1f) continue;
                        float span = 1f - op.InnerHalfSize.x / outer;
                        power = span > 1e-5f ? Mathf.Clamp01((1f - normalized) / span) : 1f;
                    }
                    if (power <= 0f) continue;

                    int px = gx - chunkX;
                    float oldWeight = alphas[py, px, targetLayer];
                    float newWeight = Mathf.Lerp(oldWeight, weight, power);
                    if (Mathf.Approximately(newWeight, oldWeight)) continue;

                    alphas[py, px, targetLayer] = newWeight;
                    // 其余层按原比例缩放到 (1 - 新权重)，保持各层权重和为 1（同 ModifyAlphaMapCore）
                    float others = 0f;
                    for (int i = 0; i < layerCount; i++)
                    {
                        if (i != targetLayer) others += alphas[py, px, i];
                    }
                    float remain = 1f - newWeight;
                    if (others > 1e-5f)
                    {
                        float scale = remain / others;
                        for (int i = 0; i < layerCount; i++)
                        {
                            if (i != targetLayer) alphas[py, px, i] *= scale;
                        }
                    }
                    else if (fallbackLayer != targetLayer)
                    {
                        alphas[py, px, fallbackLayer] = remain;
                    }
                }
            }
        }
    }
}
