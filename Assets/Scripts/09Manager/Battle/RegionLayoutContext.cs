using System;
using FPSGame.Data;
using UnityEngine;

namespace FPSGame.Managers
{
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

        /// <summary>建筑落地回调（实例, 世界 XZ, 占地半尺寸）；运行时用它登记占地圆，预览传 null</summary>
        public Action<GameObject, Vector2, Vector2> OnBuildingPlaced;

        /// <summary>本次布局实际放置的建筑数（由布局过程写入）</summary>
        public int BuildingCount;

        /// <summary>取地表高度；没注入采样器时按 0 处理。</summary>
        public float SampleHeightAt(Vector2 worldXZ)
        {
            return SampleHeight != null ? SampleHeight(worldXZ) : 0f;
        }
    }
}
