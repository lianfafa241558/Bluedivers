using System;
using System.Collections.Generic;
using FPSGame.Data;
using UnityEngine;

namespace FPSGame.Managers
{
    /// <summary>格阵里单个 10m 格的用途。</summary>
    public enum RegionTileKind : byte
    {
        Empty = 0,
        Building = 1,
        Road = 2,
        LandmarkCore = 3
    }

    /// <summary>预览 Gizmo 的占地类型：预制体（蓝）/ 道路（绿）/ 围墙（黄）。</summary>
    public enum RegionFootprintKind : byte
    {
        Prefab = 0,
        Road = 1,
        Wall = 2
    }

    /// <summary>一个已放置部件的占地记录（区域本地坐标，供预览画 Gizmo）。</summary>
    public struct RegionFootprint
    {
        /// <summary>中心点（区域根本地坐标，y=0）</summary>
        public Vector3 LocalPos;

        /// <summary>占地尺寸：x=本地 X 方向长，y=本地 Z 方向深（米）</summary>
        public Vector2 Size;

        /// <summary>本地 yaw（度）</summary>
        public float YawDeg;

        /// <summary>占地类型</summary>
        public RegionFootprintKind Kind;
    }

    /// <summary>贴图时落下的一个地标块：本体直接占格并实例化对应尺寸预制体，不带环路与外包建筑。</summary>
    public struct RegionLandmarkBlock
    {
        /// <summary>本体左上角格阵坐标（格）</summary>
        public int X;

        /// <summary>本体左上角格阵坐标（格）</summary>
        public int Z;

        /// <summary>本体占格宽（格，已含旋转后的朝向）</summary>
        public int W;

        /// <summary>本体占格深（格，已含旋转后的朝向）</summary>
        public int H;

        /// <summary>预制体本地 yaw（度，0 或 90）</summary>
        public float YawDeg;

        /// <summary>地标预制体</summary>
        public GameObject Prefab;

        /// <summary>预制体本地规划宽（米）</summary>
        public float Width;

        /// <summary>预制体本地规划深（米）</summary>
        public float Height;

        /// <summary>预制体正面朝向修正（度，同 RegionPrefabEntry.FrontYawOffset）</summary>
        public float FrontYawOffset;
    }

    /// <summary>一次区域布局的输入与输出：运行时生成与编辑器预览共用同一套排布算法。</summary>
    public sealed class RegionLayoutContext
    {
        /// <summary>区域配置（围墙/入口/道路/路口/建筑预制体表）</summary>
        public AdditionalFactorData_SO Cfg;

        /// <summary>预制体挂载的根节点（已设好世界位置与旋转）</summary>
        public Transform Root;

        /// <summary>随机流</summary>
        public System.Random Rnd;

        /// <summary>区域半宽（米，含围墙厚度）</summary>
        public float HalfW;

        /// <summary>区域半深（米，含围墙厚度）</summary>
        public float HalfD;

        /// <summary>围墙厚度（米）</summary>
        public float WallThickness;

        /// <summary>围墙模数（每段沿墙长度，米）</summary>
        public float ModuleL;

        /// <summary>围墙横向段数</summary>
        public int NW;

        /// <summary>围墙纵向段数</summary>
        public int ND;

        /// <summary>区域根的 yaw（度）</summary>
        public float RotationDeg;

        /// <summary>围墙预制体（null = 不铺围墙也不开入口）</summary>
        public GameObject WallPrefab;

        /// <summary>世界 XZ → 地表高度（预览可直接给固定高度）</summary>
        public Func<Vector2, float> SampleHeight;

        /// <summary>非 NaN 时所有部件统一取这个高度（运行时区域已压平，省掉逐件地形采样）；NaN = 走 <see cref="SampleHeight"/></summary>
        public float FixedHeight = float.NaN;

        /// <summary>是否启用越界裁剪（仅运行时设：地形范围外的部件不实例化；编辑器预览不设 = 不裁剪）</summary>
        public bool HasClipRect;

        /// <summary>裁剪范围左下角（世界 XZ：x = 世界 X，y = 世界 Z，通常是地形起点）</summary>
        public Vector2 ClipMin;

        /// <summary>裁剪范围右上角（世界 XZ，通常是地形起点 + 地形尺寸）</summary>
        public Vector2 ClipMax;

        /// <summary>部件落地回调（实例, 世界 XZ, 占地半尺寸, 是否要求完全覆盖才清除）；运行时用它登记占地表，预览传 null</summary>
        public Action<GameObject, Vector2, Vector2, bool> OnBuildingPlaced;

        /// <summary>1m 占用网格（<c>BuildOccCells</c> 建好：可建区外、路格、地标块核心一律标占），建筑只往空格里放</summary>
        public bool[,] Occ;

        /// <summary>占用网格宽（格数，沿 X）</summary>
        public int OccW;

        /// <summary>占用网格深（格数，沿 Z）</summary>
        public int OccD;

        /// <summary>10m 格阵（<c>BuildTilingGrid</c> 写好后所有格都落定为 建筑/路/地标核）</summary>
        public RegionTileKind[,] TileCells;

        /// <summary>格阵宽（格数，沿 X）</summary>
        public int GridW;

        /// <summary>格阵深（格数，沿 Z）</summary>
        public int GridD;

        /// <summary>格阵左下角在区域本地坐标里的 X（米）</summary>
        public float GridOriginX;

        /// <summary>格阵左下角在区域本地坐标里的 Z（米）</summary>
        public float GridOriginZ;

        /// <summary>格阵总格数（用于算道路格占比）</summary>
        public int GridCellCount;

        /// <summary>道路格数（未被任何模板覆盖的格 + 模板内部路格）</summary>
        public int RoadCellCount;

        /// <summary>已落下的 B20 模板数（2×2 纯建筑；兼容旧统计，自定义模板按尺寸归类）</summary>
        public int Tile20Count;

        /// <summary>已落下的 S50x20 模板数（5×2 或 2×5；兼容旧统计，自定义模板按尺寸归类）</summary>
        public int Tile50x20Count;

        /// <summary>已落下的 Q50x50 模板数（5×5；兼容旧统计，自定义模板按尺寸归类）</summary>
        public int Tile50x50LCount;

        /// <summary>可编辑区块模板名称（与 <see cref="BlockTemplateCounts"/> 一一对应，含权重0/非法模板的 0 计数）</summary>
        public List<string> BlockTemplateNames;

        /// <summary>可编辑区块模板实际落位次数（按配置 BlockTemplates 列表索引）</summary>
        public List<int> BlockTemplateCounts;

        /// <summary>所有可编辑模板都放不下时，2×2 建筑兜底落位次数</summary>
        public int BlockTemplateFallbackCount;

        /// <summary>地标块列表（每块为 2×2 / 5×5 / 5×2 等 10m 格整块，周围只有单格路缘）</summary>
        public List<RegionLandmarkBlock> LandmarkBlocks;

        /// <summary>已落下的区块（建筑模板）中心列表（区域本地 XZ）：城内任务点吸附到区块中央用</summary>
        public List<Vector2> BlockCenters;

        /// <summary>与 <see cref="BlockCenters"/> 一一对应的区块占地尺寸（米，宽×深）</summary>
        public List<Vector2> BlockSizes;

        /// <summary>本次布局实际放置的建筑数（由布局过程写入）</summary>
        public int BuildingCount;

        /// <summary>其中地标数（由布局过程写入）</summary>
        public int LandmarkCount;

        /// <summary>沿街件数（由布局过程写入）</summary>
        public int StreetPropCount;

        /// <summary>建筑（不含地标）实际占用的格子数（由布局过程写入，用来算实际填充率）</summary>
        public int BuildingArea;

        /// <summary>建筑开始排布时街区剩余的空闲格数（由布局过程写入）</summary>
        public int BuildingCapacity;

        /// <summary>可选占地记录表（null = 不记录；预览注入它后用 Gizmo 画占地）。</summary>
        public List<RegionFootprint> Footprints;

        /// <summary>取地表高度；优先用压平后的固定高度，没注入采样器时按 0 处理。</summary>
        public float SampleHeightAt(Vector2 worldXZ)
        {
            if (!float.IsNaN(FixedHeight)) return FixedHeight;
            return SampleHeight != null ? SampleHeight(worldXZ) : 0f;
        }

        /// <summary>世界 XZ 处的占地矩形（本地半尺寸 + 世界朝向角）是否整块落在地形裁剪范围内；未启用裁剪时恒 true。</summary>
        public bool IsInsideClip(Vector2 worldXZ, Vector2 localHalfSize, float worldYawDeg)
        {
            if (!HasClipRect) return true;
            float rad = worldYawDeg * Mathf.Deg2Rad;
            float c = Mathf.Abs(Mathf.Cos(rad));
            float s = Mathf.Abs(Mathf.Sin(rad));
            float hx = localHalfSize.x * c + localHalfSize.y * s;
            float hz = localHalfSize.x * s + localHalfSize.y * c;
            return worldXZ.x - hx >= ClipMin.x && worldXZ.x + hx <= ClipMax.x
                && worldXZ.y - hz >= ClipMin.y && worldXZ.y + hz <= ClipMax.y;
        }
    }
}
