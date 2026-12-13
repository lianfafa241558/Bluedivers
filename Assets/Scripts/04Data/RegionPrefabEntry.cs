using System;
using FPSGame.Attributes;
using UnityEngine;

namespace FPSGame.Data
{
    /// <summary>
    /// 区域里的一个预制体条目：占地尺寸 + 出现权重 + 是否允许与邻栋并排。
    /// <para>▍字段名沿用 <c>Key</c>/<c>Value</c>：旧数据是 <c>SKVP&lt;GameObject, Vector2&gt;</c>，
    /// 同名字段才能被 Unity 直接反序列化到新类型，已配好的预制体表不会丢。</para>
    /// </summary>
    [Singleline]
    [Serializable]
    public class RegionPrefabEntry
    {
        /// <summary>预制体</summary>
        [InspectorName("预制体")]
        public GameObject Key;

        /// <summary>占地：建筑 = 宽 × 深；围墙/入口 = 沿墙长度 × 厚度（米）</summary>
        [InspectorName("占地")]
        public Vector2 Value;

        /// <summary>出现权重（0 = 不出现；权重相对同表其它条目）</summary>
        [InspectorName("权重")]
        [Min(0)]
        public int Weight = 1;

        /// <summary>是否允许与邻栋并排：false ⇒ 这栋四周留一圈空位（当道路），不与任何建筑贴边</summary>
        [InspectorName("并排")]
        public bool AllowNeighbor = true;
    }
}
