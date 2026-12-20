using System.Collections.Generic;
using UnityEngine;

namespace FPSGame.Weapon
{
    /// <summary>
    /// 武器释放限流器：按 string 键分桶，滑动窗口内配额固定为 1（参考 UnitSkill_Pounce 的配额写法）。
    /// 每个武器每次释放占掉 cost 名额，窗口内占用之和超过 1 即拒绝。
    /// 例：键 "Grenade"、窗口 1 秒、cost 0.5 ⇒ 任意 1 秒内最多 2 个手榴弹武器发起攻击。
    /// ⚠ 联机两端各有一份，可能错开一拍（与 UnitSkill_Pounce 同口径）。
    /// </summary>
    public static class WeaponReleaseLimiter
    {
        /// <summary>每个窗口允许占用的总名额：固定 1，各单位按自己的占用 cost 扣</summary>
        public const float WindowQuota = 1f;

        private struct ReleaseRecord
        {
            public float Time;
            public float Cost;
        }

        /// <summary>每个键的释放记录（只保留窗口内的；键来自武器上的限流键字符串）</summary>
        private static readonly Dictionary<string, Queue<ReleaseRecord>> _records = new();

        /// <summary>进入播放时清空静态配额：编辑器关掉 Domain Reload 时上一局的残留会挡住新一局</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetAll() => _records.Clear();

        /// <summary>窗口内还塞得下本次这一份？(不改状态)</summary>
        public static bool HasSlot(string key, float windowSeconds, float cost)
        {
            if (IsUnlimited(key, windowSeconds, cost)) return true;
            return UsedQuota(key, windowSeconds) + cost <= WindowQuota;
        }

        /// <summary>占掉本次这一份（确定要释放后调用）</summary>
        public static void TakeSlot(string key, float windowSeconds, float cost)
        {
            if (IsUnlimited(key, windowSeconds, cost)) return;
            TrimExpired(key, windowSeconds);
            if (!_records.TryGetValue(key, out var queue))
            {
                queue = new Queue<ReleaseRecord>();
                _records[key] = queue;
            }
            queue.Enqueue(new ReleaseRecord { Time = Time.time, Cost = cost });
        }

        /// <summary>窗口内已释放的次数（展示/调试用）</summary>
        public static int CountInWindow(string key, float windowSeconds)
        {
            if (string.IsNullOrEmpty(key) || windowSeconds <= 0f) return 0;
            TrimExpired(key, windowSeconds);
            return _records.TryGetValue(key, out var queue) ? queue.Count : 0;
        }

        /// <summary>窗口内已占用的名额总量(0~1)</summary>
        public static float UsedQuota(string key, float windowSeconds)
        {
            if (string.IsNullOrEmpty(key) || windowSeconds <= 0f) return 0f;
            TrimExpired(key, windowSeconds);
            if (!_records.TryGetValue(key, out var queue) || queue.Count == 0) return 0f;
            float used = 0f;
            foreach (var record in queue) used += record.Cost;
            return used;
        }

        /// <summary>是否不需要限流（空键 / 窗口&lt;=0 / 占用&lt;=0 都视为不限流，cost&lt;=0 = 不占名额恒放行）</summary>
        private static bool IsUnlimited(string key, float windowSeconds, float cost)
        {
            return string.IsNullOrEmpty(key) || windowSeconds <= 0f || cost <= 0f;
        }

        /// <summary>丢掉滑出窗口的旧记录；窗口&lt;=0 时清空（即不限流）</summary>
        private static void TrimExpired(string key, float windowSeconds)
        {
            if (!_records.TryGetValue(key, out var queue) || queue.Count == 0) return;
            if (windowSeconds <= 0f)
            {
                queue.Clear();
                return;
            }
            while (queue.Count > 0 && Time.time - queue.Peek().Time >= windowSeconds)
            {
                queue.Dequeue();
            }
        }
    }
}
