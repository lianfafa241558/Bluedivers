using System.Collections.Generic;
using UnityEngine;

namespace FPSGame.Managers
{
    /// <summary>
    /// 区域建筑占地表：记住每栋建筑的世界矩形，供任务点落位后清除被压住的建筑。
    /// </summary>
    public static class RegionBuildingRegistry
    {
        private readonly static List<Building> _buildings = new();

        /// <summary>当前登记的建筑数。</summary>
        public static int Count => _buildings.Count;

        private struct Building
        {
            public GameObject Instance;
            public Vector2 Center;
            public Vector2 HalfSize;
            public float YawDeg;
        }

        /// <summary>清空上一局登记的建筑。</summary>
        public static void Clear()
        {
            _buildings.Clear();
        }

        /// <summary>登记一栋区域建筑的占地矩形（中心、半长、绕 Y 角）；无效参数直接忽略。</summary>
        public static void Register(GameObject instance, Vector2 centerWorldXZ, Vector2 halfSize, float yawDeg)
        {
            if (instance == null || halfSize.x <= 0f || halfSize.y <= 0f) return;

            _buildings.Add(new Building
            {
                Instance = instance,
                Center = centerWorldXZ,
                HalfSize = halfSize,
                YawDeg = yawDeg
            });
        }

        /// <summary>清除与给定圆相交的区域建筑（按建筑实际矩形判定，不用外接圆），返回实际清除数量。</summary>
        public static int ClearNear(Vector2 centerWorldXZ, float radius)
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

                // 圆心化到建筑本地坐标（绕 Y 取反旋转，x′ = x·cosθ − z·sinθ，z′ = x·sinθ + z·cosθ），
                // 再把偏移夹到矩形边内，剩下的就是"矩形到圆心的最近距离"
                float rad = b.YawDeg * Mathf.Deg2Rad;
                float cos = Mathf.Cos(rad), sin = Mathf.Sin(rad);
                float dx = centerWorldXZ.x - b.Center.x, dz = centerWorldXZ.y - b.Center.y;
                float lx = dx * cos - dz * sin;
                float lz = dx * sin + dz * cos;
                float qx = Mathf.Max(Mathf.Abs(lx) - b.HalfSize.x, 0f);
                float qz = Mathf.Max(Mathf.Abs(lz) - b.HalfSize.y, 0f);
                if (qx * qx + qz * qz > radius * radius) continue;

                Object.Destroy(b.Instance);
                _buildings.RemoveAt(i);
                ++cleared;
            }

            return cleared;
        }
    }
}
