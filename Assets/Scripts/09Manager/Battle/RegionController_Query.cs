using System.Collections;
using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.Data;
using FPSGame.GameContract;
using FPSGame.Gameplay;
using FPSGame.MapUtils;
using FPSGame.Utils;
using UnityEngine;

namespace FPSGame.Managers
{
    // RegionController 分部：运行时查询、任务点落位与区域配置解析
    public partial class RegionController
    {
        /// <summary>世界 XZ 点是否落在区域矩形内（<paramref name="margin"/> &gt; 0 时按外扩算）；本局没区域恒 false。</summary>
        public static bool Contains(Vector3 worldPos, float margin)
        {
            if (!_hasRegion) return false;

            WorldToLocalXZ(worldPos, out float lx, out float lz);
            return Mathf.Abs(lx) <= _halfSize.x + margin && Mathf.Abs(lz) <= _halfSize.y + margin;
        }

        /// <summary>任务点能否落在该位置：尺寸超过 <see cref="AdditionalFactorData_SO.MaxInnerMissionSize"/> 的只能整体落在区域外；
        /// 允许的小任务点可与区域相交，但必须完整落在围墙以内。城区落位优先按 <paramref name="footprint"/> 占地矩形判断，未提供时才按半径。</summary>
        public static bool AllowsMission(Vector2 pos, int size, Vector2Int footprint = default)
        {
            if (!_hasRegion) return true;

            Vector3 worldPos = new(pos.x, 0f, pos.y);
            float halfExtent = size;
            bool useFootprint = footprint.x > 0 && footprint.y > 0;
            if (useFootprint) halfExtent = Mathf.Max(footprint.x, footprint.y) * 0.5f;

            // 占地范围与区域外接盒不相交 ⇒ 落在区域外，照旧允许
            if (!Contains(worldPos, halfExtent)) return true;
            // 超大任务点不允许与区域相交
            if (halfExtent > _maxInnerMissionSize) return false;
            // 允许的小任务点必须整个占地都在围墙内表面以内（不得压墙）
            WorldToLocalXZ(worldPos, out float lx, out float lz);
            float hw = _halfSize.x - _wallThickness;
            float hd = _halfSize.y - _wallThickness;
            return Mathf.Abs(lx) + halfExtent <= hw && Mathf.Abs(lz) + halfExtent <= hd;
        }

        /// <summary>任务点候选落进区域矩形时，吸附到最近的、能容纳任务占地矩形的区块（建筑模板）中心；
        /// 区块尺寸需不小于任务占地（允许 90° 旋转匹配），例如 40×40 只能吸到 50×50 区块，不会压进 20×20 区块覆盖路面。
        /// <para>优先挑"未占用且不与已占区块相邻"的区块（尽量把城内任务点分散开）；没有这种区块时依次放宽为
        /// 只避开已占区块、最后退回旧规则（任意能容纳的最近区块）。</para></summary>
        public static bool TrySnapMissionToBlockCenter(Vector2 candidate, Vector2Int footprint, out Vector2 snapped)
        {
            // maxDistance < 0 = 不限制区块离 candidate 多远（旧行为）；带约束的重载见下方
            return TrySnapMissionToBlockCenter(candidate, footprint, out snapped, Vector2.zero, -1f);
        }

        /// <summary>带活动范围约束的区块吸附：候选区块中心必须在 <paramref name="allowedCenter"/> 起 <paramref name="maxDistance"/> 内；
        /// <paramref name="maxDistance"/> &lt; 0 表示不限制。</summary>
        public static bool TrySnapMissionToBlockCenter(Vector2 candidate, Vector2Int footprint, out Vector2 snapped,
            Vector2 allowedCenter, float maxDistance)
        {
            snapped = candidate;
            if (!_hasRegion || _blockCenters.Count == 0) return false;
            if (!Contains(new Vector3(candidate.x, 0f, candidate.y), 0f)) return false;

            bool requireFit = footprint.x > 0 && footprint.y > 0;
            // 0 = 未占用且不相邻；1 = 未占用（允许相邻）；2 = 旧规则兜底
            if (TryFindNearestBlock(candidate, footprint, requireFit, 0, out snapped, allowedCenter, maxDistance)) return true;
            if (TryFindNearestBlock(candidate, footprint, requireFit, 1, out snapped, allowedCenter, maxDistance)) return true;
            return TryFindNearestBlock(candidate, footprint, requireFit, 2, out snapped, allowedCenter, maxDistance);
        }

        private static bool TryFindNearestBlock(Vector2 candidate, Vector2Int footprint, bool requireFit, int mode,
            out Vector2 snapped, Vector2 allowedCenter, float maxDistance)
        {
            snapped = candidate;
            float bestSqr = float.MaxValue;
            bool found = false;
            float maxSqr = maxDistance >= 0f ? maxDistance * maxDistance : float.MaxValue;
            for (int i = 0; i < _blockCenters.Count; i++)
            {
                if (requireFit && !BlockFitsMission(i, footprint)) continue;
                if (mode <= 1 && IsBlockOccupied(i)) continue;
                if (mode == 0 && IsBlockAdjacentToOccupied(i)) continue;
                if (maxDistance >= 0f && (_blockCenters[i] - allowedCenter).sqrMagnitude > maxSqr) continue;
                float sqr = (_blockCenters[i] - candidate).sqrMagnitude;
                if (sqr >= bestSqr) continue;
                bestSqr = sqr;
                snapped = _blockCenters[i];
                found = true;
            }

            return found;
        }

        /// <summary>标记某世界 XZ 落点所在区块已被城内任务点占用（不在城内 / 路口等不落在区块内的点忽略）。</summary>
        public static void MarkBlockOccupied(Vector3 worldPos)
        {
            if (!_hasRegion || _blockCenters.Count == 0) return;
            int index = FindBlockIndexAt(worldPos);
            if (index < 0 || index >= _blockCenters.Count) return;
            if (index < _blockOccupied.Count)
            {
                if (_blockOccupied[index]) return;
                _blockOccupied[index] = true;
            }
            _occupiedBlockIndices.Add(index);
        }

        private static bool IsBlockOccupied(int index)
        {
            return index >= 0 && index < _blockOccupied.Count && _blockOccupied[index];
        }

        /// <summary>区块是否与任一已占区块相邻：区块本体之间只隔 1 格共享路缘，外扩这个间距后 AABB 相交即视为相邻（含斜对角）。</summary>
        private static bool IsBlockAdjacentToOccupied(int candidateIndex)
        {
            if (_occupiedBlockIndices.Count == 0) return false;
            if (candidateIndex < 0 || candidateIndex >= _blockCenters.Count) return false;
            Vector2 candidateLocal = GetBlockLocalCenter(candidateIndex);
            Vector2 candidateHalf = candidateIndex < _blockSizes.Count ? _blockSizes[candidateIndex] * 0.5f : Vector2.zero;

            for (int i = 0; i < _occupiedBlockIndices.Count; i++)
            {
                int occupiedIndex = _occupiedBlockIndices[i];
                if (occupiedIndex == candidateIndex || occupiedIndex < 0 || occupiedIndex >= _blockCenters.Count) continue;
                Vector2 occupiedLocal = GetBlockLocalCenter(occupiedIndex);
                Vector2 occupiedHalf = occupiedIndex < _blockSizes.Count ? _blockSizes[occupiedIndex] * 0.5f : Vector2.zero;
                float neighborGap = _cellSize + BlockNeighborGapPadding;
                if (Mathf.Abs(candidateLocal.x - occupiedLocal.x) <= candidateHalf.x + occupiedHalf.x + neighborGap
                    && Mathf.Abs(candidateLocal.y - occupiedLocal.y) <= candidateHalf.y + occupiedHalf.y + neighborGap)
                {
                    return true;
                }
            }

            return false;
        }

        private static Vector2 GetBlockLocalCenter(int index)
        {
            Vector2 world = _blockCenters[index];
            WorldToLocalXZ(new Vector3(world.x, 0f, world.y), out float lx, out float lz);
            return new Vector2(lx, lz);
        }

        /// <summary>按区域本地坐标查某世界落点落在哪个区块本体内（容差 0.5m 吸收坐标往返误差）。</summary>
        private static int FindBlockIndexAt(Vector3 worldPos)
        {
            if (_blockCenters.Count == 0 || _blockSizes.Count == 0) return -1;
            WorldToLocalXZ(worldPos, out float lx, out float lz);
            int count = Mathf.Min(_blockCenters.Count, _blockSizes.Count);
            for (int i = 0; i < count; i++)
            {
                Vector2 size = _blockSizes[i];
                if (size.x <= 0f || size.y <= 0f) continue;
                Vector2 local = GetBlockLocalCenter(i);
                Vector2 half = size * 0.5f;
                if (Mathf.Abs(lx - local.x) <= half.x + 0.5f && Mathf.Abs(lz - local.y) <= half.y + 0.5f) return i;
            }

            return -1;
        }

        /// <summary>区块占地是否能容纳任务占地：允许 90° 旋转，宽深不小于任务占地。</summary>
        private static bool BlockFitsMission(int index, Vector2Int footprint)
        {
            if (index < 0 || index >= _blockSizes.Count) return false;
            Vector2 size = _blockSizes[index];
            if (size.x <= 0f || size.y <= 0f) return false;
            float fw = footprint.x, fd = footprint.y;
            return (size.x >= fw - 0.01f && size.y >= fd - 0.01f)
                || (size.x >= fd - 0.01f && size.y >= fw - 0.01f);
        }

        /// <summary>世界 XZ 点是否在城内（围墙以内）；是则输出区域朝向角（度），供城内任务点对齐区域方向。</summary>
        public static bool TryGetInnerYaw(Vector3 worldPos, out float regionYawDeg)
        {
            regionYawDeg = 0f;
            if (!_hasRegion) return false;

            WorldToLocalXZ(worldPos, out float lx, out float lz);
            float hw = _halfSize.x - _wallThickness;
            float hd = _halfSize.y - _wallThickness;
            if (Mathf.Abs(lx) > hw || Mathf.Abs(lz) > hd) return false;

            regionYawDeg = _rotationDeg;
            return true;
        }

        /// <summary>世界 XZ → 区域本地 XZ：区域根节点 yaw 为正，套同角度逆矩阵（x′ = x·cosθ − z·sinθ，z′ = x·sinθ + z·cosθ）。</summary>
        private static void WorldToLocalXZ(Vector3 worldPos, out float lx, out float lz)
        {
            float rad = _rotationDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad), sin = Mathf.Sin(rad);
            float dx = worldPos.x - _center.x, dz = worldPos.z - _center.y;
            lx = dx * cos - dz * sin;
            lz = dx * sin + dz * cos;
        }

        /// <summary>以 <paramref name="worldPos"/> 为圆心、半径 <paramref name="radius"/> 的圆是否整个落在围墙内表面以内。</summary>
        private static bool CircleInsideWalls(Vector3 worldPos, float radius)
        {
            WorldToLocalXZ(worldPos, out float lx, out float lz);
            float hw = _halfSize.x - _wallThickness;
            float hd = _halfSize.y - _wallThickness;
            return Mathf.Abs(lx) + radius <= hw && Mathf.Abs(lz) + radius <= hd;
        }

        /// <summary>本局区域是否铺满整块 terrain（占地 ≥ 100% 且主任务不在排除名单）——用于跳过噪声地形与植被生成。</summary>
        public static bool CoversWholeTerrain()
        {
            TaskManager tm = TaskManager.Instance;
            if (tm == null || tm.nowTask == null || tm.nowTask.mapCfg == null) return false;

            AdditionalFactorData_SO cfg = FindRegionConfig(tm.nowTask.taskCfg.additionalFactors)
                ?? FindRegionConfig(tm.nowTask.mapCfg.additionalFactors);
            if (cfg == null) return false;
            if (IsExcludedMainMission(tm.nowTask.taskCfg.main)) return false;

            return cfg.AreaPercent >= 100;
        }

        /// <summary>取本局生效的附加因素地图尺寸系数：与区域配置同一套解析（任务因素优先，其次地图级派发）；无区域配置或非法值时按 1。
        /// 主任务在 <see cref="ExcludedMainMissions"/> 名单时区域根本不生成，系数不生效（按 1）。</summary>
        public static float ResolveMapSizeScale(SelectTaskData task)
        {
            AdditionalFactorData_SO cfg = ResolveRegionConfig(task);
            return cfg != null && cfg.MapSizeScale > 0f ? cfg.MapSizeScale : 1f;
        }

        /// <summary>取本局生效的区域配置：任务因素优先、其次图级派发；无可用配置或主任务在排除名单内时返回 null。</summary>
        public static AdditionalFactorData_SO ResolveRegionConfig(SelectTaskData task)
        {
            if (task == null) return null;
            if (IsExcludedMainMission(task.taskCfg.main)) return null;
            return FindRegionConfig(task.taskCfg.additionalFactors)
                ?? FindRegionConfig(task.mapCfg != null ? task.mapCfg.additionalFactors : null);
        }

        /// <summary>主任务是否在 <see cref="ExcludedMainMissions"/> 名单里（名单为空 = 不排除）。</summary>
        private static bool IsExcludedMainMission(MissionEnum main)
        {
            for (int i = 0; i < ExcludedMainMissions.Length; i++)
            {
                if (ExcludedMainMissions[i] == main) return true;
            }

            return false;
        }

        /// <summary>按因素列表顺序取第一份可用区域配置（占地百分比 &gt; 0，且围墙/建筑预制体至少填一份）。</summary>
        private static AdditionalFactorData_SO FindRegionConfig(IEnumerable<AdditionalFactorType> factors)
        {
            if (factors == null) return null;

            foreach (var type in factors)
            {
                AdditionalFactorData_SO cfg = TaskManager.Instance.FindFactor(type);
                if (cfg == null) continue;
                if (cfg.AreaPercent <= 0) continue;

                bool hasWalls = cfg.WallPrefabs != null && cfg.WallPrefabs.Count > 0;
                bool hasBuildings = cfg.BuildingPrefabs != null && cfg.BuildingPrefabs.Count > 0;
                if (!hasWalls && !hasBuildings) continue;
                return cfg;
            }

            return null;
        }
    }
}
