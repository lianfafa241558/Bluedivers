using System.Collections.Generic;
using UnityEngine;

namespace FPSGame.Managers
{
    /// <summary>
    /// 区域建筑占地表：只记住建筑的世界占地圆，供任务点落位后清除邻近建筑。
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
            public float Radius;
        }

        /// <summary>清空上一局登记的建筑。</summary>
        public static void Clear()
        {
            _buildings.Clear();
        }

        /// <summary>登记一栋区域建筑的世界占地圆；无效参数直接忽略。</summary>
        public static void Register(GameObject instance, Vector2 centerWorldXZ, float radius)
        {
            if (instance == null || radius <= 0f) return;

            _buildings.Add(new Building
            {
                Instance = instance,
                Center = centerWorldXZ,
                Radius = radius
            });
        }

        /// <summary>清除与给定圆相交的区域建筑，返回实际清除数量。</summary>
        public static int ClearNear(Vector2 centerWorldXZ, float radius)
        {
            if (_buildings.Count == 0) return 0;

            int cleared = 0;
            for (int i = _buildings.Count - 1; i >= 0; i--)
            {
                Building b = _buildings[i];
                if (b.Instance == null)
                {
                    _buildings.RemoveAt(i);
                    continue;
                }

                float sumRadius = b.Radius + radius;
                if ((b.Center - centerWorldXZ).sqrMagnitude > sumRadius * sumRadius) continue;

                Object.Destroy(b.Instance);
                _buildings.RemoveAt(i);
                ++cleared;
            }

            return cleared;
        }
    }
}
