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
    // RegionController 分部：围墙、入口与拐角排布
    public partial class RegionController
    {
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
            float frameStart = Time.realtimeSinceStartup;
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

                int total = cfg.EntranceCount;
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

                        float sideYaw = GetSideYaw(side);
                        if (InTerrainClip(ctx, localPos, sideYaw,
                            new Vector2(entrance.Value.x * lengthScale * 0.5f, entrance.Value.y * 0.5f)))
                        {
                            InstantiatePart(ctx, entrance.Key, localPos, sideYaw, new Vector3(lengthScale, 1f, 1f));
                            RecordFootprint(ctx, RegionFootprintKind.Wall, localPos,
                                new Vector2(entrance.Value.x * lengthScale, entrance.Value.y), sideYaw);
                            ++placedParts;
                        }
                        if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                        {
                            yield return null;
                            frameStart = Time.realtimeSinceStartup;
                        }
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
                    float wallYaw = GetSideYaw(side);
                    if (InTerrainClip(ctx, localPos, wallYaw, new Vector2(segLen * 0.5f, wall.Value.y * 0.5f)))
                    {
                        InstantiatePart(ctx, wall.Key, localPos, wallYaw, new Vector3(segScale, 1f, 1f));
                        RecordFootprint(ctx, RegionFootprintKind.Wall, localPos,
                            new Vector2(segLen, wall.Value.y), wallYaw);
                        ++placedParts;
                    }
                    if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                    {
                        yield return null;
                        frameStart = Time.realtimeSinceStartup;
                    }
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
                if (InTerrainClip(ctx, cornerPos[c], cornerYaw[c], new Vector2(thickness * 0.5f, thickness * 0.5f)))
                {
                    InstantiatePart(ctx, corner.Key, cornerPos[c], cornerYaw[c],
                        new Vector3(thickness / corner.Value.x, 1f, thickness / corner.Value.y));
                    RecordFootprint(ctx, RegionFootprintKind.Wall, cornerPos[c],
                        new Vector2(thickness, thickness), cornerYaw[c]);
                    ++placedParts;
                }
                if (Time.realtimeSinceStartup - frameStart >= FrameBudgetSeconds)
                {
                    yield return null;
                    frameStart = Time.realtimeSinceStartup;
                }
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
