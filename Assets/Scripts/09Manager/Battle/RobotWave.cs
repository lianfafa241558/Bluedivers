using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.Core.Interface;
using FPSGame.AI;
using FPSGame.GameContract;
using FPSGame.Game;
using UnityEngine;
using FPSGame.Utils;
using FPSGame.Audio;
using FPSGame.Gameplay;
using PEMaths;
using UnityEngine.Events;
using Random = System.Random;

namespace FPSGame.Managers
{
    /// <summary>
    /// 运输船(凤凰鹰)空投波次：按人口把单位装船，飞到等待点后向下投放。
    /// 生命周期与单位账本由 <see cref="WaveBase"/> 提供，本类只负责鹰群编排与投放。
    /// </summary>
    public class RobotWave : WaveBase
    {
        /// <summary>鹰到达等待点后多久投放单位(秒)</summary>
        const float DropDelay = 4f;

        /// <summary>每船人口上限</summary>
        const int MaxPopulation = 16;

        /// <summary>运输船在投放前已被击落 ⇒ 舱内每个单位受到的伤害(算在击落它的人头上)</summary>
        const int LostShipDamage = 2000;

        class EagleGroupInfo
        {
            public GameObject eagle;
            public List<GameObject> unitObjects;
            public float waitStartTime; // -1表示尚未进入等待阶段
            public bool dropped;
            public bool eagleDead;      // 运输船在投放前已死亡
            public GameObject killer;   // 击落者(起源优先，缺省用直接来源)
            public UnityAction<GameObject, GameObject> dieHandler;
        }

        List<EagleGroupInfo> groups;

        /// <summary>本波待装船单位：从基类栈一次性拷出，保留 LIFO 顺序；population 来自 Actor.Pops。</summary>
        List<WaveBase.WaveUnitEntry> pending;

        float lastGroupSpawnTime;
        float spawnInterval;

        public RobotWave(WaveCreateParams param, Stack<WaveBase.WaveUnitEntry> creats, List<GameObject> waveUseObject)
            : base(param, creats, waveUseObject)
        {
            groups = new();
            pending = new(creats.Count);
            while (creats.TryPop(out var entry)) pending.Add(entry);
            creats.Clear();

            startTipName = "WaveStart_Robot";
            infoTitle = "侦测发现机器人";
            // 人口取阵营表 size，间隔按待刷单位数摊到 480 秒。
            spawnInterval = Mathf.Clamp(480f / Mathf.Max(1, pending.Count), 5, 10);
            lastGroupSpawnTime = Time.time - spawnInterval + 5;

            Trans(WaveState.Start);
        }

        protected override void OnDispose()
        {
            foreach (var g in groups)
            {
                if (!g.eagle) continue;

                if (!g.dropped && g.eagle.TryGetComponent(out PhoenixEagleController ctrl))
                {
                    ctrl.onWait.RemoveAllListeners();
                }
                UnhookEagleDeath(g);
            }
            groups.Clear();
            pending?.Clear();
        }

        protected override void TickStart()
        {
            if (time == StartDelayTick) Trans(WaveState.Ongoing);
        }

        protected override void TickOngoing()
        {
            // 检查鹰群是否需要投放单位（等待阶段开始后3秒）
            bool hasPendingDrop = DropReadyGroups();

            // 周期性生成新鹰群
            if (pending.Count > 0)
            {
                if (Time.time - lastGroupSpawnTime >= spawnInterval)
                {
                    lastGroupSpawnTime = Time.time;
                    SpawnGroup();
                }
            }
            else
            {
                completeCreat = true;
            }

            // 所有单位已生成完毕，且没有待投放的单位，才检查是否进入 NearEnd
            if (completeCreat && !hasPendingDrop) TryEnterNearEnd();
        }

        protected override void TickNearEnd()
        {
            // NearEnd 阶段仍需检查投放（可能有鹰刚到达等待点）
            DropReadyGroups();
            base.TickNearEnd();
        }

        /// <summary>投放所有等待满 <see cref="DropDelay"/> 秒的鹰群，返回是否还有未投放的鹰群</summary>
        bool DropReadyGroups()
        {
            bool hasPending = false;

            for (int i = groups.Count - 1; i >= 0; --i)
            {
                var g = groups[i];
                if (g.dropped) continue;

                if (g.waitStartTime > 0 && Time.time - g.waitStartTime >= DropDelay)
                {
                    DropGroupUnits(g);
                    g.dropped = true;
                }
                else
                {
                    hasPending = true;
                }
            }

            return hasPending;
        }

        /// <summary>从剩余单位里选一组人口和尽量接近上限的组合，按 LIFO 顺序优先；选中的从 pending 移除。</summary>
        List<WaveBase.WaveUnitEntry> TakeFullLoad()
        {
            int count = pending.Count;
            if (count == 0) return null;

            var dp = new int[MaxPopulation + 1];
            var take = new bool[count, MaxPopulation + 1];

            for (int i = 0; i < count; ++i)
            {
                int pop = pending[i].population;
                if (pop <= 0 || pop > MaxPopulation) continue;

                for (int cap = MaxPopulation; cap >= pop; --cap)
                {
                    if (dp[cap - pop] + pop <= dp[cap]) continue;
                    dp[cap] = dp[cap - pop] + pop;
                    take[i, cap] = true;
                }
            }

            int bestCap = 0;
            for (int cap = 1; cap <= MaxPopulation; ++cap)
            {
                if (dp[cap] > dp[bestCap]) bestCap = cap;
            }

            if (dp[bestCap] <= 0)
            {
                // 只有人口非法(<=0 或 >上限)的单位会走到这里：让它单独成船，避免卡死波次。
                var only = new List<WaveBase.WaveUnitEntry>(1) { pending[0] };
                pending.RemoveAt(0);
                return only;
            }

            var selected = new List<WaveBase.WaveUnitEntry>();
            int rest = bestCap;
            for (int i = count - 1; i >= 0 && rest > 0; --i)
            {
                if (!take[i, rest]) continue;
                selected.Add(pending[i]);
                rest -= pending[i].population;
                pending.RemoveAt(i);
            }
            return selected;
        }

        /// <summary>创建运输船并按人口尽量装满</summary>
        void SpawnGroup()
        {
            // 先建鹰再取单位：VFXManager.Creat 失败时不能把单位从队列里丢掉。
            var eaglePos = GetDropPoint(points == null ? 5f : 0f);
            var eagle = VFXManager.Creat(waveUseObject[0], eaglePos, RandomYaw(), null);
            if (!eagle) return;

            var selected = TakeFullLoad();
            if (selected == null || selected.Count == 0) return;

            EagleGroupInfo group = new()
            {
                eagle = eagle,
                unitObjects = new(),
                waitStartTime = -1,
                dropped = false
            };
            groups.Add(group);

            // 到达等待点时记录时间，DropDelay 秒后由 Tick 统一投放
            if (eagle.TryGetComponent(out PhoenixEagleController eagleCtrl))
            {
                EagleGroupInfo capturedGroup = group;
                eagleCtrl.onWait.RemoveAllListeners();
                eagleCtrl.onWait.AddListener(() =>
                {
                    if (!capturedGroup.dropped) capturedGroup.waitStartTime = Time.time;
                });
            }

            // 运输船可能被提前击落：记下击落者，投放时让舱内单位吃这份伤害(见 DropGroupUnits)
            if (eagle.TryGetComponent(out IHealth eagleHealth))
            {
                group.dieHandler = (caused, origin) =>
                {
                    group.eagleDead = true;
                    group.killer = origin != null ? origin : caused;
                };
                eagleHealth.OnDie += group.dieHandler;
            }

            SpawnSelectedUnits(selected, group);
        }

        /// <summary>按体型分层挂载：大型单位悬在 Y=-10，普通单位仍是 2 列 Y=-1；人口不再从 HalfRange 推。</summary>
        void SpawnSelectedUnits(List<WaveBase.WaveUnitEntry> selected, EagleGroupInfo group)
        {
            const float columnOffsetX = 7f;
            const float totalLengthZ = 12f;
            const float normalHeightY = -1f;
            const float bigHeightY = -10f;
            const int columnCount = 2;

            var bigPrefabs = new List<GameObject>();
            var normalPrefabs = new List<GameObject>();

            for (int i = 0; i < selected.Count; ++i)
            {
                var prefab = selected[i].prefab;
                var entity = prefab.GetComponent<IEntity>();
                if (entity != null && entity.HalfRange >= 1f) bigPrefabs.Add(prefab);
                else normalPrefabs.Add(prefab);
            }

            int bigCount = bigPrefabs.Count;
            for (int i = 0; i < bigCount; ++i)
            {
                float x = bigCount == 1 ? 0f : Mathf.Lerp(-6f, 6f, i / (float)(bigCount - 1));
                SpawnOne(bigPrefabs[i], group, new Vector3(x, bigHeightY, 0f));
            }

            int normalCount = normalPrefabs.Count;
            if (normalCount == 0) return;

            int rowCount = (normalCount + columnCount - 1) / columnCount;
            float startZ = -totalLengthZ / 2f;
            float rowSpacingZ = rowCount > 1 ? totalLengthZ / (rowCount - 1) : 0f;
            for (int i = 0; i < normalCount; ++i)
            {
                int col = i % columnCount;
                int row = i / columnCount;
                float x = col == 0 ? -columnOffsetX : columnOffsetX;
                float z = startZ + row * rowSpacingZ;
                SpawnOne(normalPrefabs[i], group, new Vector3(x, normalHeightY, z));
            }
        }

        void SpawnOne(GameObject prefab, EagleGroupInfo group, Vector3 localPos)
        {
            var go = Object.Instantiate(prefab, FpsHelper.GetNavMeshPoint(center), default, null);
            SetBehaviourEnabled(go, false);

            go.transform.parent = group.eagle.transform;
            go.transform.localPosition = localPos;
            group.unitObjects.Add(go);

            RegisterUnit(go);
        }

        void DropGroupUnits(EagleGroupInfo group)
        {
            if (!group.eagle) return;

            // 运输船在投放前已被击落 ⇒ 舱内单位落地即吃一次伤害。
            // ⚠ 只由权威端(房主/单机)结算：成员端这些单位是房主那份的镜像，本地再扣一次就是两份伤害。
            bool shipLost = group.eagleDead && FPSGame.Data.BattleState.IsTickDamageAuthority;

            foreach (var unit in group.unitObjects)
            {
                if (!unit) continue;

                unit.transform.SetParent(null);
                var pos = unit.transform.position;
                unit.transform.position = FpsHelper.GetNavMeshPoint(pos);
                SetBehaviourEnabled(unit, true);

                // 确保所有Collider处于启用状态（Animator关键帧可能在启用后将其关闭）
                EnableUnitColliders(unit);

                // 设置长期落点：到达后不移除，途中被中断(回Idle)会继续走向该点
                SetUnitHome(unit);

                if (shipLost) DamageLostShipUnit(unit, group.killer);
            }

            UnhookEagleDeath(group);
        }

        /// <summary>运输船被击落：舱内单位受到固定真实伤害，击杀归属记在击落运输船的人头上</summary>
        static void DamageLostShipUnit(GameObject unit, GameObject killer)
        {
            if (!unit.TryGetComponent(out IHealth health)) return;

            var groups = new List<SKVP<DamageTypeEnum, PEInt>>(1)
            {
                new SKVP<DamageTypeEnum, PEInt>(DamageTypeEnum.Real, (PEInt)LostShipDamage)
            };
            var args = DamageSettleArgs.Of(groups, killer == null, killer, null, unit.transform.position);
            health.TakeDamage(in args);
        }

        /// <summary>解除运输船的死亡监听(投放完成 / 波次结束时调用，可重复调用)</summary>
        static void UnhookEagleDeath(EagleGroupInfo group)
        {
            if (group.dieHandler == null) return;
            if (group.eagle && group.eagle.TryGetComponent(out IHealth health)) health.OnDie -= group.dieHandler;
            group.dieHandler = null;
        }
    }
}
