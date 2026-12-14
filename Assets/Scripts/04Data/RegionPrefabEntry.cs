using System;
using FPSGame.Attributes;
using UnityEngine;

namespace FPSGame.Data
{
    /// <summary>
    /// 区域里的一个预制体条目：占地尺寸 + 出现权重 + 正面朝向修正。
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

        /// <summary>规划占地（米，<b>含与邻栋之间的间隙</b> —— 比模型实际尺寸大 1~3m，差值就是楼间通道）。
        /// <para>建筑 / 地标 / 街角件 = 宽 × 深；围墙 / 入口 = 沿墙长度 × 厚度；
        /// 道路 / 路口 = 段长 × 路宽；沿街件 = 沿街长度 × 进深（进深应 ≤ 区域"沿街退让"）。</para>
        /// <para>⚠ 不要按模型包围盒回填：回填会把天然缝隙吃掉，也不再是"能占几格"的规划占地。</para></summary>
        [InspectorName("占地")]
        public Vector2 Value;

        /// <summary>出现权重（0 = 不出现；权重相对同表其它条目）</summary>
        [InspectorName("权重")]
        [Min(0)]
        public int Weight = 1;

        /// <summary>正面朝向修正（度）：预制体本地 +Z 是正面时填 0，正面朝其它轴就填 90/180/270。
        /// <para>建筑会优先把正面转向最近的街道，靠它把美术的实际正面转过去。</para></summary>
        [InspectorName("正面修正（度）")]
        public float FrontYawOffset;
    }
}
