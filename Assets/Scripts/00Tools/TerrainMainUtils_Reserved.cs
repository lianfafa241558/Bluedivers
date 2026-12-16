using System.Collections.Generic;
using UnityEngine;

namespace FPSGame.Utils
{
    public static partial class TerrainUtils
    {
        /// <summary>
        /// 非地形类"已占圆"（世界 XZ 圆心 + 半径）：任务点 / 兴趣点 / 场景点、临时划出的走廊（如铁轨）等。
        /// <para>生产者登记、后来的布点方避让——与 <see cref="AreaCircles"/>（地表覆盖物）同款"薄数据 + 谁生产谁登记"，
        /// 好处是需要避让的玩法层（06_Gameplay）不必反向引用登记方（09_Managers）。</para>
        /// <para>⚠ 与 <see cref="AreaCircles"/> <b>分开存</b>是必须的：那套会被 <c>RockCoverDestructor</c>
        /// 整体重建（<c>ClearAreaCircles</c> ⇒ 再把自己登记的加回去），混在一起会被误删。</para>
        /// </summary>
        private static readonly List<AreaCircle> reservedCircles = new();

        /// <summary>已占圆（只读，可能为空）</summary>
        public static IReadOnlyList<AreaCircle> ReservedCircles => reservedCircles;

        /// <summary>登记一处"已占圆"（半径 &lt;= 0 会被忽略）</summary>
        public static void AddReservedCircle(Vector2 center, float radius)
        {
            if (radius <= 0f) return;
            reservedCircles.Add(new AreaCircle(center, radius));
        }

        /// <summary>清空已占圆（重新生成任务点 / 换地形前由生产者调用一次）</summary>
        public static void ClearReservedCircles() => reservedCircles.Clear();

        /// <summary>非地形类"已占矩形"（世界 XZ 中心 + 本地半宽/半深 + 绕 Y 朝向角）：区域（城市/工厂）等大块占位。</summary>
        public struct ReservedRect
        {
            /// <summary>世界 XZ 中心</summary>
            public Vector2 Center;

            /// <summary>本地半宽/半深（米，沿朝向角旋转）</summary>
            public Vector2 HalfSize;

            /// <summary>绕 Y 朝向角（度）</summary>
            public float YawDeg;
        }

        private static readonly List<ReservedRect> reservedRects = new();

        /// <summary>已占矩形（只读，可能为空）</summary>
        public static IReadOnlyList<ReservedRect> ReservedRects => reservedRects;

        /// <summary>登记一处"已占矩形"（供下层如铁轨规划避开区域，无需反向引用 09_Managers）</summary>
        public static void AddReservedRect(Vector2 center, Vector2 halfSize, float yawDeg)
        {
            if (halfSize.x <= 0f || halfSize.y <= 0f) return;
            reservedRects.Add(new ReservedRect { Center = center, HalfSize = halfSize, YawDeg = yawDeg });
        }

        /// <summary>清空已占矩形（重新生成区域 / 换地形时调用）</summary>
        public static void ClearReservedRects() => reservedRects.Clear();
    }
}
