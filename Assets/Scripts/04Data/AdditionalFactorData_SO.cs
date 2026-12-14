using System.Collections.Generic;
using FPSGame.Attributes;
using FPSGame.Core;
using UnityEngine;

namespace FPSGame.Data
{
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

        /// <summary>区域：最小边长（米）——按面积算出的宽/深不足此值时按它保底</summary>
        [InspectorName("最小边长（米）")]
        public int MinSize = 60;

        /// <summary>区域：区域内允许的最大任务点尺寸（半径，米）；超过该值的任务点只能刷到区域外</summary>
        [InspectorName("区域内任务点最大尺寸（米）")]
        public int MaxInnerMissionSize = 20;

        /// <summary>区域：街道宽度（米）</summary>
        [InspectorName("街道宽度（米）")]
        public int StreetWidth = 12;


        /// <summary>区域：街区目标尺寸（米），只用来推算纵横街道条数；街道等距切分，街区宽深由可建区尺寸均分得到</summary>
        [InspectorName("街区目标尺寸（米）")]
        public int BlockSize = 60;

        /// <summary>区域：地标环路——开 = 放得下"地标 + 净空 + 全街宽环路 + 环路外一圈建筑"的街区生成居中环岛；
        /// 关掉 = 所有地标都直接贴街（临街那面借用城市街道当环路）</summary>
        [InspectorName("地标环路")]
        public bool LandmarkRing = true;

        /// <summary>区域：地标出现概率（%）——按街区抽取，0 = 不放地标（整城只排楼）；
        /// 放不下环路与一圈建筑的街区会自动退成"贴街"，再放不下就跳过</summary>
        [InspectorName("地标出现概率（%）")]
        [Range(0, 100)]
        public int LandmarkChance = 15;

        /// <summary>区域：入口数量，按四条边均摊（填 4 = 每边 1 个；填 6 = 每边 1 个、多出的 2 个随机再给两条边各 1 个；0 = 全封闭）</summary>
        [InspectorName("入口数量（每边均摊）")]
        [Range(0, 8)]
        public int EntranceCount = 3;

        /// <summary>区域：建筑预制体（占地 = 宽 × 深，米；带出现权重）。紧排：占地值本身已留出楼间缝隙。</summary>
        [InspectorName("建筑预制体")]
        public List<RegionPrefabEntry> BuildingPrefabs;

        /// <summary>区域：地标预制体（塔、工厂、广场、公园等大体量件），每街区最多 1 个。
        /// <para>▍居中环岛形态：地标居中、四周 <see cref="LandmarkGap"/> 米净空、再一圈全街宽环路，
        /// 且环路外侧还要放得下一圈建筑；放不下就退成"贴街"，直接临路不铺环。</para></summary>
        [InspectorName("地标预制体")]
        public List<RegionPrefabEntry> LandmarkPrefabs;

        /// <summary>区域：地标四周净空（米）——居中环岛形态下地标与环路之间的空地，贴街形态不用</summary>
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
