using System;
using System.Collections.Generic;
using UnityEngine;

using FPSGame.Core;
using FPSGame.Data;
using FPSGame.Game;
using FPSGame.GameContract;
using FPSGame.Managers;
using FPSGame.Utils;

namespace FPSGame.Effect
{
    /// <summary>
    /// SOS 信标落地后，从候选小兵里随机挑一个"id 与场上任何单位都不同"的单位生成。
    /// <para>▍只在房主/单机侧选择并生成；成员端等 4063 的 Table 形态复刻，绝不本地生成。</para>
    /// </summary>
    [AddComponentMenu("特效/SOS 小兵创建器")]
    public class SOSUnitCreator : MonoBehaviour
    {
        [SerializeField]
        [InspectorName("候选小兵")]
        private List<GameObject> _candidates = new List<GameObject>();

        private void Start()
        {
            TryCreate(transform.position, transform.eulerAngles.y);
        }

        /// <summary>选择并生成一个候选小兵；成员端 / 无可选项时返回 null。</summary>
        public GameObject TryCreate(Vector3 pos, float yaw)
        {
            if (BattleManager.Instance != null && BattleManager.Instance.IsNetMember) return null;

            List<int> eligible = CollectEligible();
            if (eligible.Count == 0)
            {
                NetSyncLog.Warn("战备/SOS", "没有 id 与场上单位都不同的候选小兵 ⇒ 本次不生成");
                return null;
            }

            int seed = SeedUtil.Derive(TaskState.Seed, SeedStream.VariantSpawn);
            seed = SeedUtil.Derive(seed, gameObject.GetInstanceID());
            var rng = new System.Random(seed);
            int candidateIndex = eligible[rng.Next(eligible.Count)];

            GameObject prefab = _candidates[candidateIndex];
            var net = prefab.GetComponent<NetObject>();
            var actor = prefab.GetComponent<Actor>();
            if (actor == null) actor = prefab.GetComponentInChildren<Actor>(true);

            GameObject spawned = BattleHub.Current.SpawnAt(net.Id, pos, yaw);
            if (spawned == null)
            {
                NetSyncLog.Warn("战备/SOS", $"生成失败：候选={actor.Id} 表编号={net.Id}");
                return null;
            }

            NetSyncLog.SyncLog("战备/SOS", $"生成候选={actor.Id} 表编号={net.Id} 位置={pos:F1}");
            return spawned;
        }

        /// <summary>返回"Actor.Id 不在场上任何单位 id 集合里、且配了有效 NetObject 编号"的候选下标。</summary>
        private List<int> CollectEligible()
        {
            // 场上已存在的 SOS 小兵属于 SpecUnit，不在 Players 里 ⇒ 必须查全量表，否则会和已生成的重复。
            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            List<IActor> actors = ActorsManager.Actors;
            for (int i = 0; i < actors.Count; ++i)
            {
                IActor actor = actors[i];
                var comp = actor as Component;
                if (comp == null) continue;
                if (!string.IsNullOrEmpty(actor.Id)) usedIds.Add(actor.Id);
            }

            var result = new List<int>();
            for (int i = 0; i < _candidates.Count; ++i)
            {
                GameObject prefab = _candidates[i];
                if (prefab == null) continue;

                var actor = prefab.GetComponent<Actor>();
                if (actor == null) actor = prefab.GetComponentInChildren<Actor>(true);
                if (actor == null || string.IsNullOrEmpty(actor.Id)) continue;
                if (usedIds.Contains(actor.Id)) continue;

                var net = prefab.GetComponent<NetObject>();
                if (net == null || net.Id == 0)
                {
                    NetSyncLog.Warn("战备/SOS", $"候选「{actor.Id}」没有根 NetObject 编号 ⇒ 跳过（请先跑可生成单位表重建）");
                    continue;
                }

                result.Add(i);
            }
            return result;
        }
    }
}
