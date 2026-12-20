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
    // RegionController 分部：宏格拼图、区块模板、地标块与占用网格
    public partial class RegionController
    {
        /// <summary>可编辑区块模板的运行时形态：包含原模板索引与各旋转朝向的 bool 格子。</summary>
        private sealed class BlockTemplateRuntime
        {
            public string Name;
            public int TemplateIndex;
            public int Weight;
            public readonly List<bool[,]> Orientations = new();
        }

        /// <summary>宏格拼图：10m 格阵按 3×3 宏格铺设，模板形状来自 <see cref="AdditionalFactorData_SO.BlockTemplates"/>（可编辑）；
        /// 每块自带右/上 1 格共享路缘（宽/深各 +1 格需为 3 的倍数）；地标直接作为区块模板；放不下时 2×2 建筑兜底保证无空洞。</summary>
        private static void BuildTilingGrid(RegionLayoutContext ctx, float hw, float hd)
        {
            AdditionalFactorData_SO cfg = ctx.Cfg;
            float cellSize = ResolveCellSize(cfg);
            int capN = Mathf.FloorToInt((2f * hw + 0.01f) / cellSize);
            int capM = Mathf.FloorToInt((2f * hd + 0.01f) / cellSize);
            int n = MaxFeasibleCells(capN);
            int m = MaxFeasibleCells(capM);
            ctx.GridW = n;
            ctx.GridD = m;
            ctx.GridCellCount = n * m;
            ctx.RoadCellCount = 0;
            ctx.Tile20Count = 0;
            ctx.Tile50x20Count = 0;
            ctx.Tile50x50LCount = 0;
            ctx.BlockTemplateFallbackCount = 0;
            ctx.LandmarkBlocks = new List<RegionLandmarkBlock>();
            ctx.BlockCenters = new List<Vector2>();
            ctx.BlockSizes = new List<Vector2>();
            ctx.GridOriginX = -n * cellSize * 0.5f;
            ctx.GridOriginZ = -m * cellSize * 0.5f;
            RegionTileKind[,] kind = new RegionTileKind[Mathf.Max(0, n), Mathf.Max(0, m)];
            ctx.TileCells = kind;
            if (n < GridMacroCells + 1 || m < GridMacroCells + 1)
            {
                // 仍初始化模板统计，避免预览/日志读到空表
                BuildRuntimeBlockTemplates(cfg, ctx);
                return;
            }

            List<BlockTemplateRuntime> templates = BuildRuntimeBlockTemplates(cfg, ctx);
            int macroW = (n - 1) / GridMacroCells;
            int macroH = (m - 1) / GridMacroCells;
            bool[,] used = new bool[macroW, macroH];
            System.Random rnd = ctx.Rnd;

            // 外圈：左列与下行留 1 格路（右/上由模板自带的右/上路缘补上）
            for (int z = 0; z < m; z++) kind[0, z] = RegionTileKind.Road;
            for (int x = 0; x < n; x++) kind[x, 0] = RegionTileKind.Road;

            // 行优先扫描：有机会落 地标模板；普通格按可编辑模板权重抽取，抽中放不下再轮询其它模板，最后 2×2 建筑兜底铺满
            List<RegionPrefabEntry> landmarks = ValidLandmarkEntries(cfg.LandmarkPrefabs, cellSize);
            // LandmarkChance 按比例折算到宏格抽样（20 ≈ 约 10% 空闲宏格尝试，兼顾 20/50 两种地标尺寸）
            float landmarkChance = Mathf.Clamp(cfg.LandmarkChance * 0.5f, 0f, 100f);
            for (int mx = 0; mx < macroW; mx++)
            {
                for (int mz = 0; mz < macroH; mz++)
                {
                    if (used[mx, mz]) continue;
                    bool placed = false;
                    if (cfg.LandmarkRing && landmarkChance > 0f && landmarks.Count > 0
                        && rnd.NextDouble() * 100.0 < landmarkChance)
                    {
                        RegionPrefabEntry entry = PickWeighted(landmarks, rnd);
                        placed = TryPlaceLandmark(ctx, kind, used, macroW, macroH, mx, mz, entry);
                    }

                    if (!placed && templates.Count > 0)
                    {
                        int pick = PickWeightedBlockTemplate(templates, rnd);
                        if (pick >= 0) placed = TryPlaceBlockTemplate(ctx, kind, used, macroW, macroH, mx, mz, templates[pick]);
                        for (int i = 0; i < templates.Count && !placed; i++)
                        {
                            if (i == pick) continue;
                            placed = TryPlaceBlockTemplate(ctx, kind, used, macroW, macroH, mx, mz, templates[i]);
                        }
                    }

                    if (!placed) PlaceFallbackBlock20(ctx, kind, used, macroW, macroH, mx, mz);
                }
            }

            // 统计道路格并记录绿色道路占地（若有空余格一并视为路，正常不会发生）
            for (int x = 0; x < n; x++)
            {
                for (int z = 0; z < m; z++)
                {
                    if (kind[x, z] == RegionTileKind.Empty) kind[x, z] = RegionTileKind.Road;
                    if (kind[x, z] != RegionTileKind.Road) continue;
                    ++ctx.RoadCellCount;
                    RecordFootprint(ctx, RegionFootprintKind.Road,
                        new Vector3(ctx.GridOriginX + (x + 0.5f) * cellSize, 0f,
                            ctx.GridOriginZ + (z + 0.5f) * cellSize),
                        new Vector2(cellSize, cellSize), 0f);
                }
            }
        }

        /// <summary>把配置里的可编辑模板转成运行时模板与旋转朝向；统计表按原列表索引建立，非法尺寸/权重0跳过。</summary>
        private static List<BlockTemplateRuntime> BuildRuntimeBlockTemplates(AdditionalFactorData_SO cfg, RegionLayoutContext ctx)
        {
            List<RegionBlockTemplate> source = cfg.BlockTemplates;
            if (source == null || source.Count == 0) source = RegionBlockTemplate.CreateDefaults();
            ctx.BlockTemplateNames = new List<string>(source.Count);
            ctx.BlockTemplateCounts = new List<int>(source.Count);
            List<BlockTemplateRuntime> runtime = new(source.Count);
            for (int i = 0; i < source.Count; i++)
            {
                RegionBlockTemplate tpl = source[i];
                string name = tpl != null && !string.IsNullOrEmpty(tpl.Name) ? tpl.Name : $"模板{i + 1}";
                ctx.BlockTemplateNames.Add(name);
                ctx.BlockTemplateCounts.Add(0);
                if (tpl == null) continue;

                int w = Mathf.Max(1, tpl.Width);
                int h = Mathf.Max(1, tpl.Height);
                if ((w + 1) % GridMacroCells != 0 || (h + 1) % GridMacroCells != 0)
                {
                    Debug.LogWarning($"[区域] 模板「{name}」尺寸 {w}×{h} 格不合法：宽/深各加 1 格共享路缘后必须是 "
                        + $"{GridMacroCells} 的倍数（如 2×2 / 5×2 / 5×5 格），已跳过");
                    continue;
                }

                int weight = Mathf.Max(0, tpl.Weight);
                if (weight <= 0) continue;

                bool[,] grid = tpl.ToGrid();
                BlockTemplateRuntime rt = new()
                {
                    Name = name,
                    TemplateIndex = i,
                    Weight = weight
                };
                rt.Orientations.Add(grid);
                if (tpl.AllowRotation)
                {
                    bool[,] cur = grid;
                    for (int r = 1; r < 4; r++)
                    {
                        cur = RotateTemplateGrid90(cur);
                        rt.Orientations.Add(cur);
                    }
                }

                runtime.Add(rt);
            }

            if (runtime.Count == 0)
            {
                Debug.LogWarning("[区域] 没有可用的可编辑区块模板，将使用 2×2 建筑兜底填充");
            }

            return runtime;
        }

        private static int PickWeightedBlockTemplate(List<BlockTemplateRuntime> templates, System.Random rnd)
        {
            int total = 0;
            for (int i = 0; i < templates.Count; i++) total += Mathf.Max(0, templates[i].Weight);
            if (total <= 0) return -1;
            int roll = rnd.Next(total);
            for (int i = 0; i < templates.Count; i++)
            {
                roll -= Mathf.Max(0, templates[i].Weight);
                if (roll < 0) return i;
            }

            return templates.Count - 1;
        }

        private static bool TryPlaceBlockTemplate(RegionLayoutContext ctx, RegionTileKind[,] kind, bool[,] used,
            int macroW, int macroH, int mx, int mz, BlockTemplateRuntime tpl)
        {
            int count = tpl.Orientations.Count;
            if (count <= 0) return false;
            int start = count > 1 ? ctx.Rnd.Next(count) : 0;
            for (int t = 0; t < count; t++)
            {
                bool[,] grid = tpl.Orientations[(start + t) % count];
                if (TryPlaceBlockOrientation(ctx, kind, used, macroW, macroH, mx, mz, tpl, grid)) return true;
            }

            return false;
        }

        private static bool TryPlaceBlockOrientation(RegionLayoutContext ctx, RegionTileKind[,] kind, bool[,] used,
            int macroW, int macroH, int mx, int mz, BlockTemplateRuntime tpl, bool[,] grid)
        {
            int w = grid.GetLength(0);
            int h = grid.GetLength(1);
            int padW = w + 1;
            int padH = h + 1;
            if (padW % GridMacroCells != 0 || padH % GridMacroCells != 0) return false;
            int mw = padW / GridMacroCells;
            int mh = padH / GridMacroCells;
            if (!IsMacroAreaFree(used, macroW, macroH, mx, mz, mw, mh)) return false;
            MarkMacroArea(used, mx, mz, mw, mh);

            int ox = 1 + mx * GridMacroCells;
            int oz = 1 + mz * GridMacroCells;
            for (int x = 0; x < padW; x++)
            {
                for (int z = 0; z < padH; z++)
                {
                    bool building = x < w && z < h && grid[x, z];
                    kind[ox + x, oz + z] = building ? RegionTileKind.Building : RegionTileKind.Road;
                }
            }

            RecordBlockCenter(ctx, ox, oz, w, h);
            if (ctx.BlockTemplateCounts != null && tpl.TemplateIndex >= 0 && tpl.TemplateIndex < ctx.BlockTemplateCounts.Count)
            {
                ++ctx.BlockTemplateCounts[tpl.TemplateIndex];
            }

            // 旧日志/兼容计数字段按尺寸归类
            if (w == 2 && h == 2) ++ctx.Tile20Count;
            else if ((w == 5 && h == 2) || (w == 2 && h == 5)) ++ctx.Tile50x20Count;
            else if (w == 5 && h == 5) ++ctx.Tile50x50LCount;
            return true;
        }

        private static bool[,] RotateTemplateGrid90(bool[,] src)
        {
            int w = src.GetLength(0);
            int h = src.GetLength(1);
            bool[,] dst = new bool[h, w];
            for (int z = 0; z < h; z++)
            {
                for (int x = 0; x < w; x++)
                {
                    dst[h - 1 - z, x] = src[x, z];
                }
            }

            return dst;
        }

        /// <summary>所有可编辑模板都放不下时用 2×2 纯建筑兜底，保证宏格阵没有空洞。</summary>
        private static void PlaceFallbackBlock20(RegionLayoutContext ctx, RegionTileKind[,] kind, bool[,] used,
            int macroW, int macroH, int mx, int mz)
        {
            if (!IsMacroAreaFree(used, macroW, macroH, mx, mz, 1, 1)) return;
            MarkMacroArea(used, mx, mz, 1, 1);
            int ox = 1 + mx * GridMacroCells;
            int oz = 1 + mz * GridMacroCells;
            WritePaddedTile(kind, ox, oz, 2, 2, RegionTileKind.Building);
            RecordBlockCenter(ctx, ox, oz, 2, 2);
            ++ctx.Tile20Count;
            ++ctx.BlockTemplateFallbackCount;
        }

        /// <summary>把模板统计格式化成日志文本，如 "B20×5 / S50x20×11 / Q50L×13"。</summary>
        public static string FormatBlockTemplateSummary(RegionLayoutContext ctx)
        {
            if (ctx?.BlockTemplateNames == null || ctx.BlockTemplateNames.Count == 0) return "无";
            System.Text.StringBuilder sb = new();
            for (int i = 0; i < ctx.BlockTemplateNames.Count; i++)
            {
                if (i > 0) sb.Append(" / ");
                int count = ctx.BlockTemplateCounts != null && i < ctx.BlockTemplateCounts.Count
                    ? ctx.BlockTemplateCounts[i] : 0;
                sb.Append(ctx.BlockTemplateNames[i]).Append('×').Append(count);
            }

            if (ctx.BlockTemplateFallbackCount > 0)
            {
                sb.Append(" / 兜底20×20×").Append(ctx.BlockTemplateFallbackCount);
            }

            return sb.ToString();
        }

        /// <summary>记录一个部件的本地占地矩形；预览没注入 <see cref="RegionLayoutContext.Footprints"/> 时零开销。</summary>
        private static void RecordFootprint(RegionLayoutContext ctx, RegionFootprintKind kind, Vector3 localPos,
            Vector2 size, float yawDeg)
        {
            if (ctx.Footprints == null) return;
            ctx.Footprints.Add(new RegionFootprint
            {
                LocalPos = localPos,
                Size = size,
                YawDeg = yawDeg,
                Kind = kind
            });
        }

        /// <summary>记录一个已落位区块（建筑模板）的中心与占地尺寸（区域本地，米）：城内任务点吸附用。</summary>
        private static void RecordBlockCenter(RegionLayoutContext ctx, int ox, int oz, int wCells, int hCells)
        {
            if (ctx.BlockCenters == null) return;
            float cellSize = ResolveCellSize(ctx.Cfg);
            ctx.BlockCenters.Add(new Vector2(
                ctx.GridOriginX + (ox + wCells * 0.5f) * cellSize,
                ctx.GridOriginZ + (oz + hCells * 0.5f) * cellSize));
            ctx.BlockSizes?.Add(new Vector2(wCells * cellSize, hCells * cellSize));
        }

        /// <summary>地标块：本体直接占 2×2 / 5×2 / 5×5 等格，周围只留右/上 1 格路缘，实例化对应尺寸预制体。</summary>
        private static bool TryPlaceLandmark(RegionLayoutContext ctx, RegionTileKind[,] kind, bool[,] used,
            int macroW, int macroH, int mx, int mz, RegionPrefabEntry entry)
        {
            float cellSize = ResolveCellSize(ctx.Cfg);
            int w = Mathf.Max(1, Mathf.RoundToInt(entry.Value.x / cellSize));
            int h = Mathf.Max(1, Mathf.RoundToInt(entry.Value.y / cellSize));
            bool canRotate = w != h;
            bool vertical = canRotate && ctx.Rnd.Next(2) == 0;
            int fw = vertical ? h : w;
            int fh = vertical ? w : h;
            int padW = fw + 1, padH = fh + 1;
            if (padW % GridMacroCells != 0 || padH % GridMacroCells != 0) return false;
            int mw = padW / GridMacroCells, mh = padH / GridMacroCells;
            if (!IsMacroAreaFree(used, macroW, macroH, mx, mz, mw, mh)) return false;
            MarkMacroArea(used, mx, mz, mw, mh);
            int ox = 1 + mx * GridMacroCells;
            int oz = 1 + mz * GridMacroCells;
            for (int x = 0; x < padW; x++)
            {
                for (int z = 0; z < padH; z++)
                {
                    bool core = x < fw && z < fh;
                    kind[ox + x, oz + z] = core ? RegionTileKind.LandmarkCore : RegionTileKind.Road;
                }
            }

            RecordBlockCenter(ctx, ox, oz, fw, fh);
            ctx.LandmarkBlocks.Add(new RegionLandmarkBlock
            {
                X = ox,
                Z = oz,
                W = fw,
                H = fh,
                YawDeg = vertical ? 90f : 0f,
                Prefab = entry.Key,
                Width = entry.Value.x,
                Height = entry.Value.y,
                FrontYawOffset = entry.FrontYawOffset
            });
            return true;
        }

        /// <summary>过滤出占地尺寸加上 1 格路缘后正好能被 3 格宏格整除（如 20/50×20/50）的地标条目。</summary>
        private static List<RegionPrefabEntry> ValidLandmarkEntries(List<RegionPrefabEntry> table, float cellSize)
        {
            List<RegionPrefabEntry> entries = ValidEntries(table);
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                int w = Mathf.Max(1, Mathf.RoundToInt(entries[i].Value.x / cellSize));
                int h = Mathf.Max(1, Mathf.RoundToInt(entries[i].Value.y / cellSize));
                if ((w + 1) % GridMacroCells != 0 || (h + 1) % GridMacroCells != 0) entries.RemoveAt(i);
            }

            return entries;
        }

        private static bool IsMacroAreaFree(bool[,] used, int macroW, int macroH, int mx, int mz, int mw, int mh)
        {
            if (mx < 0 || mz < 0 || mx + mw > macroW || mz + mh > macroH) return false;
            for (int x = mx; x < mx + mw; x++)
            {
                for (int z = mz; z < mz + mh; z++)
                {
                    if (used[x, z]) return false;
                }
            }

            return true;
        }

        private static void MarkMacroArea(bool[,] used, int mx, int mz, int mw, int mh)
        {
            for (int x = mx; x < mx + mw; x++)
            {
                for (int z = mz; z < mz + mh; z++) used[x, z] = true;
            }
        }

        /// <summary>写一个带右/上 1 格路缘的矩形模板：内部填 <paramref name="fill"/>，外缘为路。</summary>
        private static void WritePaddedTile(RegionTileKind[,] kind, int ox, int oz, int footW, int footH,
            RegionTileKind fill)
        {
            for (int x = 0; x < footW + 1; x++)
            {
                for (int z = 0; z < footH + 1; z++)
                {
                    kind[ox + x, oz + z] = x < footW && z < footH ? fill : RegionTileKind.Road;
                }
            }
        }

        /// <summary>把区域半宽/半深向上扩展到能容纳完整 3 格宏格阵（10m 格）的尺寸；已对齐则返回 false。</summary>
        public static bool ExpandHalfSizeForGrid(AdditionalFactorData_SO cfg, float wallThickness,
            ref float halfW, ref float halfD)
        {
            float regW = 2f * halfW, regD = 2f * halfD;
            if (!TryGetExpandedExtents(regW, regD, wallThickness, cfg, out float needW, out float needD)) return false;
            halfW = needW * 0.5f;
            halfD = needD * 0.5f;
            return true;
        }

        private static bool TryGetExpandedExtents(float regW, float regD, float wallThickness,
            AdditionalFactorData_SO cfg, out float needW, out float needD)
        {
            needW = regW;
            needD = regD;
            bool expanded = false;
            float cellSize = ResolveCellSize(cfg);
            float innerW = regW - 2f * wallThickness;
            if (innerW > 0f)
            {
                int cap = Mathf.FloorToInt(innerW / cellSize);
                int target = NextFeasibleCells(cap);
                if (target > cap)
                {
                    needW = Mathf.Max(needW, target * cellSize + 2f * wallThickness);
                    expanded = true;
                }
            }

            float innerD = regD - 2f * wallThickness;
            if (innerD > 0f)
            {
                int cap = Mathf.FloorToInt(innerD / cellSize);
                int target = NextFeasibleCells(cap);
                if (target > cap)
                {
                    needD = Mathf.Max(needD, target * cellSize + 2f * wallThickness);
                    expanded = true;
                }
            }

            return expanded;
        }

        /// <summary>不小于 capacity 且满足 N = 1 + 3k（1 格外圈路 + 若干 3 格宏格）的最小格数。</summary>
        private static int NextFeasibleCells(int capacity)
        {
            if (capacity < GridMacroCells + 1) return capacity;
            int macro = Mathf.CeilToInt((capacity - 1f) / GridMacroCells);
            return 1 + Mathf.Max(1, macro) * GridMacroCells;
        }

        /// <summary>不大于 capacity 的最大可行格数；区域放不下扩展时退到它（剩余边带留空）。</summary>
        private static int MaxFeasibleCells(int capacity)
        {
            if (capacity < GridMacroCells + 1) return capacity;
            int macro = Mathf.Max(1, (capacity - 1) / GridMacroCells);
            return 1 + macro * GridMacroCells;
        }

        /// <summary>建 1m 占用网格：可建区外（墙带/格阵余边）、路格、地标核一律标占；建筑格留空给 FillBuildings。</summary>
        private static void BuildOccCells(RegionLayoutContext ctx, float hw, float hd)
        {
            float halfW = ctx.HalfW;
            float halfD = ctx.HalfD;
            int gw = Mathf.Max(1, Mathf.RoundToInt(2f * halfW));
            int gd = Mathf.Max(1, Mathf.RoundToInt(2f * halfD));
            bool[,] occ = new bool[gw, gd];
            RegionTileKind[,] tiles = ctx.TileCells;
            int n = ctx.GridW;
            int m = ctx.GridD;
            float cellSize = ResolveCellSize(ctx.Cfg);
            // 越界裁剪：地形范围外的 1m 格直接标占，建筑不会跨到地形外
            bool clip = ctx.HasClipRect && ctx.Root != null;
            Vector2 rootXZ = clip ? new Vector2(ctx.Root.position.x, ctx.Root.position.z) : default;
            float clipRad = ctx.RotationDeg * Mathf.Deg2Rad;
            float clipCos = Mathf.Cos(clipRad);
            float clipSin = Mathf.Sin(clipRad);

            for (int i = 0; i < gw; i++)
            {
                float lx = -halfW + i + 0.5f;
                for (int j = 0; j < gd; j++)
                {
                    float lz = -halfD + j + 0.5f;
                    if (clip)
                    {
                        float wx = rootXZ.x + lx * clipCos + lz * clipSin;
                        float wz = rootXZ.y - lx * clipSin + lz * clipCos;
                        if (wx < ctx.ClipMin.x || wx > ctx.ClipMax.x || wz < ctx.ClipMin.y || wz > ctx.ClipMax.y)
                        {
                            occ[i, j] = true;
                            continue;
                        }
                    }
                    if (Mathf.Abs(lx) > hw || Mathf.Abs(lz) > hd)
                    {
                        occ[i, j] = true;
                        continue;
                    }

                    int cx = Mathf.FloorToInt((lx - ctx.GridOriginX) / cellSize);
                    int cz = Mathf.FloorToInt((lz - ctx.GridOriginZ) / cellSize);
                    if (cx < 0 || cz < 0 || cx >= n || cz >= m)
                    {
                        occ[i, j] = true;
                        continue;
                    }

                    occ[i, j] = tiles == null || tiles[cx, cz] != RegionTileKind.Building;
                }
            }

            ctx.Occ = occ;
            ctx.OccW = gw;
            ctx.OccD = gd;
        }
    }
}
