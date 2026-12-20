using System.Collections.Generic;
using FPSGame.Attributes;
using FPSGame.Core;
using FPSGame.GameContract;
using UnityEngine;

namespace FPSGame.Data
{
    /// <summary>区域建筑区块模板（可编辑）：1 格 = <see cref="AdditionalFactorData_SO.GridCellSize"/> 米，true=建筑，false=道路。</summary>
    [System.Serializable]
    public class RegionBlockTemplate
    {
        [InspectorName("模板名称")]
        public string Name = "区块";

        [InspectorName("出现权重")]
        [Range(0, 100)]
        public int Weight = 20;

        [InspectorName("允许旋转")]
        public bool AllowRotation = true;

        [InspectorName("宽（格）")]
        [Min(1)]
        public int Width = 2;

        [InspectorName("深（格）")]
        [Min(1)]
        public int Height = 2;

        /// <summary>行优先（z 行 × x 列）：true=建筑部分，false=道路部分。</summary>
        [InspectorName("格子（true=建筑，false=道路）")]
        public List<bool> Cells = new List<bool> { true, true, true, true };

        public RegionBlockTemplate()
        {
        }

        public RegionBlockTemplate(string name, int weight, int width, int height, bool[] cells, bool allowRotation = true)
        {
            Name = name;
            Weight = weight;
            Width = Mathf.Max(1, width);
            Height = Mathf.Max(1, height);
            AllowRotation = allowRotation;
            Cells = new List<bool>(Width * Height);
            for (int z = 0; z < Height; z++)
            {
                for (int x = 0; x < Width; x++)
                {
                    int index = z * width + x;
                    Cells.Add(cells != null && index < cells.Length && cells[index]);
                }
            }
        }

        /// <summary>取某格是否为建筑（越界按道路处理）。</summary>
        public bool IsBuilding(int x, int z)
        {
            if (x < 0 || z < 0 || x >= Width || z >= Height) return false;
            int index = z * Width + x;
            return Cells != null && index < Cells.Count && Cells[index];
        }

        /// <summary>转成 [x,z] 的二维 bool 数组：true=建筑，false=道路。</summary>
        public bool[,] ToGrid()
        {
            int w = Mathf.Max(1, Width);
            int h = Mathf.Max(1, Height);
            bool[,] grid = new bool[w, h];
            for (int z = 0; z < h; z++)
            {
                for (int x = 0; x < w; x++)
                {
                    int index = z * w + x;
                    grid[x, z] = Cells != null && index < Cells.Count && Cells[index];
                }
            }

            return grid;
        }

        /// <summary>默认三套模板：B20（2×2 建筑）、S50x20（5×2 建筑）、Q50L（5×5 内部 L 路）。</summary>
        public static List<RegionBlockTemplate> CreateDefaults()
        {
            bool[] b20 = { true, true, true, true };
            bool[] s50x20 = { true, true, true, true, true, true, true, true, true, true };
            bool[] q50l =
            {
                true, true, false, true, true,
                true, true, false, true, true,
                true, true, false, false, false,
                true, true, true, true, true,
                true, true, true, true, true
            };
            return new List<RegionBlockTemplate>
            {
                new RegionBlockTemplate("B20", 20, 2, 2, b20),
                new RegionBlockTemplate("S50x20", 40, 5, 2, s50x20),
                new RegionBlockTemplate("Q50L", 80, 5, 5, q50l)
            };
        }
    }

    /// <summary>道路地形高度修改条目（字段语义同 ModifyTerrain 的整平条目）：按每条道路预制体本地形状压/抬地表。</summary>
    [System.Serializable]
    public class RoadTerrainHeightEntry
    {
        [InspectorName("本地位置")]
        public Vector3 localPos;

        [InspectorName("形状")]
        public ShapeType shape = ShapeType.Rectangle;

        [Compare("shape", (int)ShapeType.Circle, CompareOperate.Equal)]
        [InspectorName("内半径")]
        public int innerRadius;

        [Compare("shape", (int)ShapeType.Circle, CompareOperate.Equal)]
        [InspectorName("外半径")]
        public int outerRadius;

        [Compare("shape", (int)ShapeType.Rectangle, CompareOperate.Equal)]
        [InspectorName("矩形内半尺寸(X,Z)")]
        public Vector2 rectInnerHalfSize;

        [Compare("shape", (int)ShapeType.Rectangle, CompareOperate.Equal)]
        [InspectorName("矩形外半尺寸(X,Z)")]
        public Vector2 rectHalfSize;

        [InspectorName("压深(米)")]
        public float depth;

        /// <summary>外框 XZ 半长：某分量 &lt;= 0 时该轴用 outerRadius。</summary>
        public Vector2 GetOuterHalfSize() => new(
            rectHalfSize.x > 0f ? rectHalfSize.x : outerRadius,
            rectHalfSize.y > 0f ? rectHalfSize.y : outerRadius);

        /// <summary>内框 XZ 半长：某分量 &lt;= 0 时该轴按 内半径/外半径 比例从外框推导。</summary>
        public Vector2 GetInnerHalfSize(Vector2 outerHalfSize)
        {
            float scale = innerRadius / (outerRadius + 0f);
            return new Vector2(
                rectInnerHalfSize.x > 0f ? rectInnerHalfSize.x : outerHalfSize.x * scale,
                rectInnerHalfSize.y > 0f ? rectInnerHalfSize.y : outerHalfSize.y * scale);
        }
    }

    /// <summary>道路地形纹理修改条目（字段语义同 ModifyTerrain 的 alphamap 条目）：按每条道路预制体本地形状刷地表纹理。</summary>
    [System.Serializable]
    public class RoadTerrainAlphaEntry
    {
        [InspectorName("本地位置")]
        public Vector3 localPos;

        [InspectorName("形状")]
        public ShapeType shape = ShapeType.Rectangle;

        [Compare("shape", (int)ShapeType.Circle, CompareOperate.Equal)]
        [InspectorName("内半径")]
        public int innerRadius;

        [Compare("shape", (int)ShapeType.Circle, CompareOperate.Equal)]
        [InspectorName("外半径")]
        public int outerRadius;

        [Compare("shape", (int)ShapeType.Rectangle, CompareOperate.Equal)]
        [InspectorName("矩形内半尺寸(X,Z)")]
        public Vector2 rectInnerHalfSize;

        [Compare("shape", (int)ShapeType.Rectangle, CompareOperate.Equal)]
        [InspectorName("矩形外半尺寸(X,Z)")]
        public Vector2 rectHalfSize;

        [InspectorName("目标地形层")]
        public TerrainLayer layer;

        [InspectorName("纹理权重(0-1)")]
        [Range(0f, 1f)]
        public float weight = 1f;

        /// <summary>内外框 XZ 半长：圆/椭圆用内外半径，矩形按各自半尺寸（某项 &lt;= 0 时按半径回落）。</summary>
        public (Vector2 innerHalfSize, Vector2 outerHalfSize) GetHalfSizes()
        {
            if (shape != ShapeType.Rectangle)
                return (new Vector2(innerRadius, innerRadius), new Vector2(outerRadius, outerRadius));
            Vector2 outer = new(
                rectHalfSize.x > 0f ? rectHalfSize.x : outerRadius,
                rectHalfSize.y > 0f ? rectHalfSize.y : outerRadius);
            float scale = innerRadius / (outerRadius + 0f);
            Vector2 inner = new(
                rectInnerHalfSize.x > 0f ? rectInnerHalfSize.x : outer.x * scale,
                rectInnerHalfSize.y > 0f ? rectInnerHalfSize.y : outer.y * scale);
            return (inner, outer);
        }
    }

    /// <summary>
    /// 附加因素配置：一种"本局额外压到某个任务点上"的敌方阵营（喷射旅 / 焚化兵团 …）。
    ///
    /// <para>▍谁派它：<c>TaskManager.CreatAllTask</c> —— 先照抄任务点自带的
    /// <c>MapData_SO.MapItemInfo.additionalFactors</c>，再把 <c>MapData_SO.additionalFactors</c>
    /// 随机摊到本图已启用的任务点上（跳过已满 <c>TaskManager.MaxFactorsPerPoint</c> 的点与同枚举重复），
    /// 结果落在 <c>TaskCfg.additionalFactors</c>，选图界面按它点亮任务标记上的附加图标。</para>
    ///
    /// <para>▍为什么按枚举建索引（与 <see cref="CampData_SO"/> 同口径）：地图只存轻量枚举，
    /// 名字/图标/描述都在资产里，改文案不用动地图资产。</para>
    /// </summary>
    [CreateAssetMenu(fileName = "new Data", menuName = "Data/附加因素")]
    public class AdditionalFactorData_SO : ScriptableObject
    {
        /// <summary>单格边长默认值（米）。</summary>
        public const int DefaultGridCellSize = 10;
        /// <summary>类型</summary>
        [Foldout("基本", true)]
        [InspectorName("类型")]
        public AdditionalFactorType type;

        /// <summary>名称</summary>
        [InspectorName("名称")]
        public string ShowName;

        /// <summary>图标</summary>
        [SpritePreview(4, 3)]
        [InspectorName("图标")]
        public Sprite Sprite;

        /// <summary>颜色（任务标记上的附加图标 + 右侧详情条染色）</summary>
        [InspectorName("颜色")]
        public Color Color;

        /// <summary>描述</summary>
        [TextArea(3, 5)]
        [InspectorName("描述")]
        public string Desc;

        /// <summary>波次模板（与 <see cref="CampData_SO.CampTemplate.template"/> 同一套 TierCfg）。
        /// <para>▍复用 <see cref="CampData_SO.TierCfg"/> 而不是另抄一份：绘制器
        /// <c>TierCfgDrawer</c> 按类型绑定，抄一份就得多养一个 Drawer。</para></summary>
        [Foldout("波次", true)]
        [InspectorName("波次模板")]
        public List<CampData_SO.TierCfg> template;

        /// <summary>区域：占地百分比（占本图可玩矩形面积，0 = 本因素不生成区域）</summary>
        [Foldout("区域", true)]
        [InspectorName("占地面积百分比")]
        [Range(0, 100)]
        public int AreaPercent;

        /// <summary>区域：禁止主任务名单——本因素所在任务点随机到这些主任务时，该任务点直接禁用（enable=false）。</summary>
        [InspectorName("禁止的主任务")]
        public List<MissionEnum> ForbiddenMissions = new();

        /// <summary>主任务是否在本因素的禁止名单内（名单为空 = 不禁止）。</summary>
        public bool IsMainForbidden(MissionEnum main)
        {
            return ForbiddenMissions != null && ForbiddenMissions.Contains(main);
        }

        /// <summary>区域：地图尺寸系数——本局命中该因素时地形与地图宽/深按此倍率放大（1 = 原始尺寸）。</summary>
        [InspectorName("地图尺寸系数")]
        [Min(0.1f)]
        public float MapSizeScale = 1f;

        /// <summary>区域：最小边长（米）——按面积算出的宽/深不足此值时按它保底；超过地图大小时保持该尺寸不缩，
        /// 中心点可移到地图外，地形外部分截断不生成，并平移中心使地形内实际覆盖面积仍等于「占地面积百分比」</summary>
        [InspectorName("最小边长（米）")]
        public int MinSize = 60;

        /// <summary>区域：区域内允许的最大任务点尺寸（半径，米）；超过该值的任务点只能刷到区域外</summary>
        [InspectorName("区域内任务点最大尺寸（米）")]
        public int MaxInnerMissionSize = 20;

        /// <summary>区域：街道宽度（米）——全城统一街宽，模板内部路与路口件都按它缩放（建议 10 = 1 格）</summary>
        [InspectorName("街道宽度（米）")]
        public int StreetWidth = 10;

        /// <summary>区域：单格长度（米）——区块模板/道路/地标等格阵换算的 1 格世界尺寸（默认 10m）</summary>
        [InspectorName("单格长度（米）")]
        [Min(1)]
        public int GridCellSize = DefaultGridCellSize;

        /// <summary>区域：城市地面地表纹理（写入 <see cref="Constants.CityGroundLayer"/> 层；未配则沿用地图 TerrainItem 同层）</summary>
        [InspectorName("城市地面纹理")]
        public TerrainItemInfo CityGroundTerrainItem;

        /// <summary>区域：城市道路地表纹理（写入 <see cref="Constants.CityRoadLayer"/> 层；未配则沿用地图 TerrainItem 同层）</summary>
        [InspectorName("城市道路纹理")]
        public TerrainItemInfo CityRoadTerrainItem;

        /// <summary>区域：建筑区块模板列表（可编辑）：每项为 bool 二维格子（true=建筑、false=道路，1 格 = <see cref="GridCellSize"/> 米）+ 权重；
        /// 编辑器绘图见 RegionBlockTemplateDrawer（点格切换真/假，改宽高自动扩缩）。</summary>
        [InspectorName("建筑区块模板")]
        public List<RegionBlockTemplate> BlockTemplates = RegionBlockTemplate.CreateDefaults();

        /// <summary>区域：地标块模板开关——开 = 允许生成 7×7 地标块（含地标、净空与全街宽环路）</summary>
        [InspectorName("地标块模板")]
        public bool LandmarkRing = true;

        /// <summary>区域：地标出现概率（%）——按区域面积折算尝试次数，每次按该概率尝试落一块 7×7 地标块，
        /// 0 = 不生成地标块（整城只拼普通模板）</summary>
        [InspectorName("地标出现概率（%）")]
        [Range(0, 100)]
        public int LandmarkChance = 15;

        /// <summary>区域：入口总数 </summary>
        [InspectorName("入口总数")]
        [Range(0, 16)]
        public int EntranceCount = 4;

        /// <summary>区域：建筑预制体（占地 = 宽 × 深，米；带出现权重）。紧排：占地值本身已留出楼间缝隙。</summary>
        [InspectorName("建筑预制体")]
        public List<RegionPrefabEntry> BuildingPrefabs;

        /// <summary>区域：地标预制体（塔、工厂、广场、公园等大体量件）；每个 7×7 地标块居中放 1 个，
        /// 四周 <see cref="LandmarkGap"/> 米净空 + 全街宽环路构成 44×44 外框。</summary>
        [InspectorName("地标预制体")]
        public List<RegionPrefabEntry> LandmarkPrefabs;

        /// <summary>区域：地标四周净空（米）——地标与环路之间的空地</summary>
        [InspectorName("地标净空（米）")]
        [Range(0, 10)]
        public int LandmarkGap = 2;

        /// <summary>区域：入口预制体（占地 = 沿墙长度 × 厚度，米；按权重抽）</summary>
        [InspectorName("入口预制体")]
        public List<RegionPrefabEntry> EntrancePrefabs;

        /// <summary>区域：围墙预制体（占地 = 沿墙长度 × 厚度，米；按权重逐段抽）</summary>
        [InspectorName("围墙预制体")]
        public List<RegionPrefabEntry> WallPrefabs;

        /// <summary>区域：围墙拐角预制体（占地 = 厚 × 厚，米；填四个角，四边围墙会给它让出这段）。
        /// <para>留空则四角由南北墙段包住（东西墙内缩一段）。</para></summary>
        [InspectorName("围墙拐角预制体")]
        public List<RegionPrefabEntry> CornerPrefabs;

        /// <summary>区域：道路地形高度修改（按每条道路预制体本地形状；空 = 不改高度）。
        /// <para>字段语义同 ModifyTerrain 的整平条目，但由区域铺路时统一批量应用，道路预制体上不用再挂 ModifyTerrain。</para></summary>
        [InspectorName("道路地形修改-高度")]
        public List<RoadTerrainHeightEntry> RoadTerrainHeights = new();

        /// <summary>区域：道路地形纹理修改（按每条道路预制体本地形状；空 = 不改纹理）。</summary>
        [InspectorName("道路地形修改-纹理")]
        public List<RoadTerrainAlphaEntry> RoadTerrainAlphas = new();

        /// <summary>区域：道路预制体（占地 = 段落长 × 路宽，米；沿街道中心线一段段铺）</summary>
        [InspectorName("道路预制体")]
        public List<RegionPrefabEntry> RoadPrefabs;

        /// <summary>区域：十字路口预制体（占地 = 宽 × 深，米；只放纵横街道交叉的 4 道交口）</summary>
        [InspectorName("十字路口预制体")]
        public List<RegionPrefabEntry> CrossPrefabs;

        /// <summary>区域：三交叉路口（T 型）预制体（占地 = 宽 × 深，米；铺满街宽 × 街宽）。
        /// <para>▍只用在三条路相接的口子（内部街道顶到环路）；4 道口仍走 <see cref="CrossPrefabs"/>，
        /// 两条路相接的 L 型拐角走 <see cref="RoadCornerPrefabs"/>。</para>
        /// <para>▍朝向约定：贯通路沿本地 X（两臂朝 ±X）、断头路从本地 -Z 接入；代码按所在边补 yaw
        /// （北边 0、南边 180、东边 90、西边 270）。留空则该口沿用十字路口预制体。</para></summary>
        [InspectorName("三交叉路口预制体")]
        public List<RegionPrefabEntry> TJunctionPrefabs;

        /// <summary>区域：道路拐角预制体（占地 = 宽 × 深，米；铺满街宽 × 街宽）。
        /// <para>▍只用于"两条垂直道路仅两向相接"的 L 型拐角（环路四角）；3/4 道交口仍走 <see cref="CrossPrefabs"/>。</para>
        /// <para>▍朝向约定：预制体的两条路臂分别朝本地 +X 与 +Z（拐角实体占 -X/-Z 侧），代码按角位补 0/90/180/270。
        /// 留空则环路四角沿用十字路口预制体。</para></summary>
        [InspectorName("道路拐角预制体")]
        public List<RegionPrefabEntry> RoadCornerPrefabs;

        /// <summary>区域：沿街预制体（占地 = 沿街长度 × 进深，米）。
        /// <para>▍沿每条街两侧从路缘向外按"长度 + <see cref="StreetSideSpacing"/>"步进铺，占地会写进建筑占用网格，
        /// 建筑自动绕开；路灯/护栏/广告牌这类组合件直接做进预制体里。</para></summary>
        [InspectorName("沿街预制体")]
        public List<RegionPrefabEntry> StreetSidePrefabs;

        /// <summary>区域：街角预制体（占地 = 宽 × 深，米；不进建筑占地表）。放在内部交口"有路的那个象限角"。</summary>
        [InspectorName("街角预制体")]
        public List<RegionPrefabEntry> StreetCornerPrefabs;

        /// <summary>区域：沿街件间隔（米）——两件之间的最小空档，0 = 首尾相接</summary>
        [InspectorName("沿街件间隔（米）")]
        [Range(0, 30)]
        public int StreetSideSpacing = 6;
    }
}
