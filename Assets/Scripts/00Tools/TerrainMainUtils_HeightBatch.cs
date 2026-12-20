using System.Collections;
using System.Collections.Generic;
using FPSGame.Core;
using UnityEngine;

namespace FPSGame.Utils
{
    // TerrainUtils 分部：高度图批量修改（收集 → 一次提交），给道路这类大量重复的整平条目合并用
    public static partial class TerrainUtils
    {
        /// <summary>一条待提交的高度修改（世界空间中心 + 绕 Y 朝向）。</summary>
        private struct PendingHeightOp
        {
            public Vector3 Center;
            public float AngleDeg;
            public ShapeType Shape;
            public Vector2 InnerHalfSize;
            public Vector2 OuterHalfSize;
            public float Depth;
        }

        /// <summary>解析后的高度条目：世界中心 + 目标高度 + 像素包围盒。</summary>
        private struct ResolvedHeightOp
        {
            public Vector3 Center;
            public ShapeType Shape;
            public Vector2 InnerHalfSize;
            public Vector2 OuterHalfSize;
            public float TargetHeight01;
            public float CosA;
            public float SinA;
            public bool RotateRect;
            public int MinX;
            public int MinY;
            public int MaxX;
            public int MaxY;
        }

        private static readonly List<PendingHeightOp> pendingHeightOps = new();
        private static readonly List<ResolvedHeightOp> resolvedHeightOps = new();

        /// <summary>是否攒有待提交的批量高度修改。</summary>
        public static bool HasPendingHeightBatch => pendingHeightOps.Count > 0;

        /// <summary>最近一次批量高度提交实际改动的像素数。</summary>
        public static int LastHeightBatchPixels { get; private set; }

        /// <summary>最近一次批量高度提交生效的条目数。</summary>
        public static int LastHeightBatchEntries { get; private set; }

        /// <summary>入队一条高度修改（世界坐标中心、绕 Y 朝向角）。</summary>
        public static void QueueHeightMapBatch(Vector3 worldCenter, float yawDeg, ShapeType shape,
            Vector2 innerHalfSize, Vector2 outerHalfSize, float depth)
        {
            pendingHeightOps.Add(new PendingHeightOp
            {
                Center = worldCenter,
                AngleDeg = yawDeg,
                Shape = shape,
                InnerHalfSize = innerHalfSize,
                OuterHalfSize = outerHalfSize,
                Depth = depth,
            });
        }

        /// <summary>丢弃尚未提交的批量高度修改（换地形/重新生成区域前清理残留）。</summary>
        public static void ResetHeightBatch()
        {
            pendingHeightOps.Clear();
            resolvedHeightOps.Clear();
            LastHeightBatchPixels = 0;
            LastHeightBatchEntries = 0;
        }

        /// <summary>
        /// 一次性提交所有入队的高度修改：只按并集包围盒分 128×128 分块各读-改-写一次，
        /// 每条修改只扫自己的像素范围；语义同 ModifyHeightMapRect（isSet=true、不重算 alpha）。
        /// </summary>
        public static IEnumerator CommitHeightBatch()
        {
            if (pendingHeightOps.Count == 0) yield break;

            BeginStamp();
            try
            {
                yield return CommitHeightBatchCore();
            }
            finally
            {
                EndStamp();
                pendingHeightOps.Clear();
                resolvedHeightOps.Clear();
            }
        }

        private static IEnumerator CommitHeightBatchCore()
        {
            LastHeightBatchPixels = 0;
            LastHeightBatchEntries = 0;
            if (!Main)
            {
                Debug.LogError($"[TerrainUtils] 批量高度修改：主地形不存在，丢弃 {pendingHeightOps.Count} 条");
                yield break;
            }

            TerrainData terrainData = data;
            if (terrainData == null) yield break;
            int res = terrainData.heightmapResolution;
            Vector3 tPos = Main.transform.position;
            Vector3 tSize = terrainData.size;
            if (res < 2 || tSize.x <= 0f || tSize.z <= 0f || tSize.y <= 0f) yield break;

            float worldPerPixelX = tSize.x / (res - 1);
            float worldPerPixelZ = tSize.z / (res - 1);

            resolvedHeightOps.Clear();
            int minX = res, minY = res, maxX = -1, maxY = -1;
            for (int i = 0; i < pendingHeightOps.Count; i++)
            {
                PendingHeightOp op = pendingHeightOps[i];
                if (op.Shape != ShapeType.Circle && op.Shape != ShapeType.Ellipse && op.Shape != ShapeType.Rectangle)
                {
                    Debug.LogError("[TerrainUtils] 批量高度修改使用了错误的形状" + op.Shape);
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

                // 目标高度：中心当前高度 - depth（与原 ModifyHeightMap isSet=true 一致）
                float centerWorldY = WSToHeight(center);
                float targetHeight01 = Mathf.Clamp01((centerWorldY - tPos.y - op.Depth) / tSize.y);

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

                resolvedHeightOps.Add(new ResolvedHeightOp
                {
                    Center = center,
                    Shape = op.Shape,
                    InnerHalfSize = op.InnerHalfSize,
                    OuterHalfSize = op.OuterHalfSize,
                    TargetHeight01 = targetHeight01,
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

            if (resolvedHeightOps.Count == 0 || maxX < minX || maxY < minY) yield break;
            LastHeightBatchEntries = resolvedHeightOps.Count;

            const int ChunkSize = 128;
            float frameStart = Time.realtimeSinceStartup;
            for (int cy = minY; cy <= maxY; cy += ChunkSize)
            {
                int ch = Mathf.Min(ChunkSize, maxY - cy + 1);
                for (int cx = minX; cx <= maxX; cx += ChunkSize)
                {
                    int cw = Mathf.Min(ChunkSize, maxX - cx + 1);
                    bool hasOp = false;
                    for (int oi = 0; oi < resolvedHeightOps.Count; oi++)
                    {
                        ResolvedHeightOp check = resolvedHeightOps[oi];
                        if (check.MaxX < cx || check.MinX > cx + cw - 1
                            || check.MaxY < cy || check.MinY > cy + ch - 1) continue;
                        hasOp = true;
                        break;
                    }
                    if (!hasOp) continue;

                    float[,] heights = terrainData.GetHeights(cx, cy, cw, ch);
                    for (int oi = 0; oi < resolvedHeightOps.Count; oi++)
                    {
                        ResolvedHeightOp op = resolvedHeightOps[oi];
                        int ix0 = Mathf.Max(cx, op.MinX);
                        int ix1 = Mathf.Min(cx + cw - 1, op.MaxX);
                        int iy0 = Mathf.Max(cy, op.MinY);
                        int iy1 = Mathf.Min(cy + ch - 1, op.MaxY);
                        if (ix0 > ix1 || iy0 > iy1) continue;
                        ApplyHeightOp(heights, cx, cy, ix0, iy0, ix1, iy1, op,
                            tPos, worldPerPixelX, worldPerPixelZ);
                    }
                    terrainData.SetHeightsDelayLOD(cx, cy, heights);

                    if (Time.realtimeSinceStartup - frameStart >= maxTimePerFrame)
                    {
                        yield return null;
                        frameStart = Time.realtimeSinceStartup;
                    }
                }
            }

            terrainData.SyncHeightmap();
            Main.Flush();
        }

        /// <summary>把单条高度修改叠加到当前分块的 [ix0..ix1]×[iy0..iy1]（全局像素下标）内；衰减规则同 ModifyHeightMap。</summary>
        private static void ApplyHeightOp(float[,] heights, int chunkX, int chunkY,
            int ix0, int iy0, int ix1, int iy1, ResolvedHeightOp op,
            Vector3 tPos, float worldPerPixelX, float worldPerPixelZ)
        {
            for (int gy = iy0; gy <= iy1; gy++)
            {
                int py = gy - chunkY;
                float wz = tPos.z + gy * worldPerPixelZ - op.Center.z;
                for (int gx = ix0; gx <= ix1; gx++)
                {
                    float wx = tPos.x + gx * worldPerPixelX - op.Center.x;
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
                        // 椭圆沿用历史口径：按方框归一化
                        float outer = op.OuterHalfSize.x;
                        if (outer <= 0f) continue;
                        float normalized = Mathf.Max(Mathf.Abs(wx) * 2f, Mathf.Abs(wz) * 2f) / outer;
                        if (normalized > 1f) continue;
                        float span = 1f - op.InnerHalfSize.x / outer;
                        power = span > 1e-5f ? Mathf.Clamp01((1f - normalized) / span) : 1f;
                    }
                    if (power <= 0f) continue;

                    int px = gx - chunkX;
                    float oldHeight = heights[py, px];
                    float newHeight = Mathf.Lerp(oldHeight, op.TargetHeight01, power);
                    if (Mathf.Approximately(newHeight, oldHeight)) continue;
                    heights[py, px] = newHeight;
                    ++LastHeightBatchPixels;
                }
            }
        }
    }
}
