using System.Collections.Generic;
using UnityEngine;

namespace FPSGame.Managers
{
    /// <summary>
    /// 区域部件占地表：记住每栋建筑/道路/沿街件的世界矩形，供任务点落位后清除被压住的部件。
    /// </summary>
    public static class RegionBuildingRegistry
    {
        private readonly static List<Building> _buildings = new();

        /// <summary>区域填充完成前收到的清除请求：填充过程中/之后生成的部件也要按同一矩形清掉。</summary>
        private struct ClearRequest
        {
            public bool UseFootprint;
            public Vector2 Center;
            public Vector2 Size;
            public float YawDeg;
            public float Radius;
        }

        private static readonly List<ClearRequest> _pendingClears = new();
        private static bool _deferClears;

        /// <summary>当前登记的部件数。</summary>
        public static int Count => _buildings.Count;

        /// <summary>是否还有待清除请求：没有时填充阶段可零开销跳过占位查询。</summary>
        public static bool HasPendingClears => _pendingClears.Count > 0;

        /// <summary>区域骨架已就绪、填充还没开始时调用：<see cref="ClearNear"/>/<see cref="ClearFootprint"/> 先记成待清除请求，等填充结束再统一清。</summary>
        public static void BeginDeferredClears()
        {
            _deferClears = true;
        }

        /// <summary>区域填充结束（或本局不生成区域）时调用：按登记的先后顺序兑现所有待清除请求。</summary>
        public static void EndDeferredClears()
        {
            _deferClears = false;
            if (_pendingClears.Count == 0) return;

            for (int i = 0; i < _pendingClears.Count; i++) ApplyClear(_pendingClears[i]);
            _pendingClears.Clear();
        }

        private struct Building
        {
            public GameObject Instance;
            public Vector2 Center;
            public Vector2 HalfSize;
            public float YawDeg;
            /// <summary>true = 必须整个矩形都被任务点圆覆盖才清除（道路/沿街件靠近边缘时保留）</summary>
            public bool RequireFullCoverage;
        }

        /// <summary>清空上一局登记的部件与待清除请求。</summary>
        public static void Clear()
        {
            _buildings.Clear();
            _pendingClears.Clear();
            _deferClears = false;
        }

        /// <summary>某个即将生成的部件是否会被已登记的待清除请求清掉（与 <see cref="ClearFootprint"/>/<see cref="ClearNear"/>
        /// 同一判定：普通部件相交即命中，<paramref name="requireFullCoverage"/> 的部件需被完整覆盖才命中）。
        /// <para>命中时调用方直接跳过实例化，等填充结束的延迟清除仍会兜底处理更晚生成的任务点。</para></summary>
        public static bool WouldClear(Vector2 centerWorldXZ, Vector2 halfSize, float yawDeg, bool requireFullCoverage)
        {
            if (_pendingClears.Count == 0 || halfSize.x <= 0f || halfSize.y <= 0f) return false;

            for (int i = 0; i < _pendingClears.Count; i++)
            {
                ClearRequest request = _pendingClears[i];
                if (request.UseFootprint)
                {
                    float w = Mathf.Max(0f, request.Size.x);
                    float d = Mathf.Max(0f, request.Size.y);
                    if (w <= 0f || d <= 0f) continue;
                    Vector2 half = new(w * 0.5f, d * 0.5f);
                    GetRectAxes(request.YawDeg, out Vector2 axisX, out Vector2 axisZ);
                    bool hit = requireFullCoverage
                        ? RectContainsRect(request.Center, half, axisX, axisZ, centerWorldXZ, halfSize, yawDeg)
                        : RectOverlapsRect(request.Center, half, axisX, axisZ, centerWorldXZ, halfSize, yawDeg);
                    if (hit) return true;
                }
                else if (CircleClears(request.Center, request.Radius, centerWorldXZ, halfSize, yawDeg, requireFullCoverage))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>登记一个区域部件的占地矩形（中心、半长、绕 Y 角）；无效参数直接忽略。</summary>
        /// <param name="requireFullCoverage">true = 只有矩形被任务点圆完全覆盖才清除；false = 与圆相交就清除</param>
        public static void Register(GameObject instance, Vector2 centerWorldXZ, Vector2 halfSize, float yawDeg,
            bool requireFullCoverage = false)
        {
            if (instance == null || halfSize.x <= 0f || halfSize.y <= 0f) return;

            _buildings.Add(new Building
            {
                Instance = instance,
                Center = centerWorldXZ,
                HalfSize = halfSize,
                YawDeg = yawDeg,
                RequireFullCoverage = requireFullCoverage
            });
        }

        /// <summary>清除落入给定圆的区域部件（按实际矩形判定，不用外接圆），返回实际清除数量。
        /// <para>区域填充尚未完成时只登记请求，等 <see cref="EndDeferredClears"/> 统一清除。</para></summary>
        public static int ClearNear(Vector2 centerWorldXZ, float radius)
        {
            if (_deferClears)
            {
                _pendingClears.Add(new ClearRequest { UseFootprint = false, Center = centerWorldXZ, Radius = radius });
                return 0;
            }

            return ClearNearNow(centerWorldXZ, radius);
        }

        private static int ClearNearNow(Vector2 centerWorldXZ, float radius)
        {
            if (_buildings.Count == 0) return 0;
            if (radius < 0f) radius = 0f;

            int cleared = 0;
            for (int i = _buildings.Count - 1; i >= 0; i--)
            {
                Building b = _buildings[i];
                if (b.Instance == null)
                {
                    _buildings.RemoveAt(i);
                    continue;
                }

                if (!CircleClears(centerWorldXZ, radius, b.Center, b.HalfSize, b.YawDeg, b.RequireFullCoverage)) continue;

                Object.Destroy(b.Instance);
                _buildings.RemoveAt(i);
                ++cleared;
            }

            return cleared;
        }

        /// <summary>圆清除请求是否命中某占地矩形：普通部件按"矩形到圆心最近距离 ≤ 半径"，RequireFullCoverage 按"最远角 ≤ 半径"。</summary>
        private static bool CircleClears(Vector2 circleCenterWorldXZ, float radius, Vector2 rectCenterWorldXZ,
            Vector2 rectHalfSize, float rectYawDeg, bool requireFullCoverage)
        {
            if (radius < 0f) radius = 0f;
            // 圆心化到部件本地坐标（绕 Y 取反旋转，x′ = x·cosθ − z·sinθ，z′ = x·sinθ + z·cosθ）
            float rad = rectYawDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad), sin = Mathf.Sin(rad);
            float dx = circleCenterWorldXZ.x - rectCenterWorldXZ.x, dz = circleCenterWorldXZ.y - rectCenterWorldXZ.y;
            float lx = dx * cos - dz * sin;
            float lz = dx * sin + dz * cos;
            float absX = Mathf.Abs(lx), absZ = Mathf.Abs(lz);

            if (requireFullCoverage)
            {
                float farX = absX + rectHalfSize.x;
                float farZ = absZ + rectHalfSize.y;
                return farX * farX + farZ * farZ <= radius * radius;
            }

            float qx = Mathf.Max(absX - rectHalfSize.x, 0f);
            float qz = Mathf.Max(absZ - rectHalfSize.y, 0f);
            return qx * qx + qz * qz <= radius * radius;
        }

        /// <summary>按矩形占地清除区域部件：普通建筑相交即清，RequireFullCoverage 的部件需被矩形完整覆盖才清。
        /// <para>区域填充尚未完成时只登记请求，等 <see cref="EndDeferredClears"/> 统一清除。</para></summary>
        public static int ClearFootprint(Vector2 centerWorldXZ, Vector2 footprintSize, float yawDeg)
        {
            if (_deferClears)
            {
                _pendingClears.Add(new ClearRequest
                {
                    UseFootprint = true,
                    Center = centerWorldXZ,
                    Size = footprintSize,
                    YawDeg = yawDeg
                });
                return 0;
            }

            return ClearFootprintNow(centerWorldXZ, footprintSize, yawDeg);
        }

        private static int ClearFootprintNow(Vector2 centerWorldXZ, Vector2 footprintSize, float yawDeg)
        {
            if (_buildings.Count == 0) return 0;
            float w = Mathf.Max(0f, footprintSize.x);
            float d = Mathf.Max(0f, footprintSize.y);
            if (w <= 0f || d <= 0f) return 0;

            Vector2 half = new(w * 0.5f, d * 0.5f);
            float rad = yawDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad), sin = Mathf.Sin(rad);
            Vector2 axisX = new(cos, -sin);
            Vector2 axisZ = new(sin, cos);
            int cleared = 0;

            for (int i = _buildings.Count - 1; i >= 0; i--)
            {
                Building b = _buildings[i];
                if (b.Instance == null)
                {
                    _buildings.RemoveAt(i);
                    continue;
                }

                if (b.RequireFullCoverage)
                {
                    if (!RectContainsRect(centerWorldXZ, half, axisX, axisZ,
                        b.Center, b.HalfSize, b.YawDeg)) continue;
                }
                else
                {
                    if (!RectOverlapsRect(centerWorldXZ, half, axisX, axisZ,
                        b.Center, b.HalfSize, b.YawDeg)) continue;
                }

                Object.Destroy(b.Instance);
                _buildings.RemoveAt(i);
                ++cleared;
            }

            return cleared;
        }

        private static void ApplyClear(ClearRequest request)
        {
            if (request.UseFootprint) ClearFootprintNow(request.Center, request.Size, request.YawDeg);
            else ClearNearNow(request.Center, request.Radius);
        }

        private static void GetRectAxes(float yawDeg, out Vector2 axisX, out Vector2 axisZ)
        {
            float rad = yawDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad), sin = Mathf.Sin(rad);
            axisX = new Vector2(cos, -sin);
            axisZ = new Vector2(sin, cos);
        }

        private static bool RectOverlapsRect(Vector2 centerA, Vector2 halfA, Vector2 axisX, Vector2 axisZ,
            Vector2 centerB, Vector2 halfB, float yawB)
        {
            GetRectAxes(yawB, out Vector2 bx, out Vector2 bz);
            Vector2 d = centerB - centerA;
            return !Separated(axisX, d, halfA, axisX, axisZ, halfB, bx, bz)
                && !Separated(axisZ, d, halfA, axisX, axisZ, halfB, bx, bz)
                && !Separated(bx, d, halfA, axisX, axisZ, halfB, bx, bz)
                && !Separated(bz, d, halfA, axisX, axisZ, halfB, bx, bz);
        }

        private static bool Separated(Vector2 axis, Vector2 d, Vector2 halfA, Vector2 axA, Vector2 azA,
            Vector2 halfB, Vector2 axB, Vector2 azB)
        {
            float dist = Mathf.Abs(Vector2.Dot(d, axis));
            float projA = halfA.x * Mathf.Abs(Vector2.Dot(axis, axA)) + halfA.y * Mathf.Abs(Vector2.Dot(axis, azA));
            float projB = halfB.x * Mathf.Abs(Vector2.Dot(axis, axB)) + halfB.y * Mathf.Abs(Vector2.Dot(axis, azB));
            return dist > projA + projB;
        }

        private static bool RectContainsRect(Vector2 centerA, Vector2 halfA, Vector2 axisX, Vector2 axisZ,
            Vector2 centerB, Vector2 halfB, float yawB)
        {
            GetRectAxes(yawB, out Vector2 bx, out Vector2 bz);
            Vector2 d = centerB - centerA;
            float dx = Mathf.Abs(Vector2.Dot(d, axisX));
            float dz = Mathf.Abs(Vector2.Dot(d, axisZ));
            float projX = halfB.x * Mathf.Abs(Vector2.Dot(axisX, bx)) + halfB.y * Mathf.Abs(Vector2.Dot(axisX, bz));
            float projZ = halfB.x * Mathf.Abs(Vector2.Dot(axisZ, bx)) + halfB.y * Mathf.Abs(Vector2.Dot(axisZ, bz));
            return dx + projX <= halfA.x + 0.001f && dz + projZ <= halfA.y + 0.001f;
        }
    }
}
