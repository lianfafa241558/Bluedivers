using System.Collections.Generic;
using FPSGame.AI;
using FPSGame.Audio;
using FPSGame.Core;
using FPSGame.Game;
using FPSGame.GameContract;
using FPSGame.Gameplay;
using FPSGame.Mission;
using FPSGame.Utils;
using UnityEngine;
using UnityEngine.AI;
using Random = System.Random;

namespace FPSGame.Managers
{
    /// <summary>
    /// 波次基类：承载所有波次共用的生命周期(Start→Ongoing→NearEnd→End)、单位账本、
    /// 随机源、中心点跟踪、提示语音与结束回调。
    /// 子类只需实现开场倒计时(<see cref="TickStart"/>)与本波次特有的刷怪方式(<see cref="TickOngoing"/>)。
    /// </summary>
    public abstract class WaveBase : I_TickClass, System.IDisposable
    {
        /// <summary>阶段判定节拍(Tick)：每隔该数量 Tick 检查一次单位数量</summary>
        protected const int PhaseCheckInterval = 5;

        /// <summary>Start 阶段默认倒计时(Tick)：到点即进入 Ongoing</summary>
        protected const int StartDelayTick = -4;

        /// <summary>NearEnd 阶段的最长等待(Tick)：到点仍有残余单位 ⇒ 让它们撤向最近的巢穴任务、并从本波账本摘除。
        /// 本波每 Tick = 1s(见 <c>WaveManager</c> 的 TickTime) ⇒ 12 = 12 秒。</summary>
        protected const int NearEndRetreatTick = 12;

        /// <summary>波次待刷单位：population 直接取 prefab 上 Actor.Pops。</summary>
        public struct WaveUnitEntry
        {
            public GameObject prefab;
            public int population;

            public WaveUnitEntry(GameObject prefab, int population)
            {
                this.prefab = prefab;
                this.population = population;
            }
        }

        /// <summary>归巢落点的导航网格吸附范围(米)：超出这个距离才算"取不到有效落点"。
        /// ⚠ 不能用 <see cref="SnapToNavMesh"/> 的 100 米兜底 —— 那只保证"随便找个点"，判不出这里要的"有效"。</summary>
        protected const float NestPointSnapRange = 20f;

        /// <summary>空投点避让地表占地圆(巨型悬崖)的最大重试次数：超出就改为"推出圆外"，不再继续抽随机</summary>
        protected const int DropPointAvoidAttempts = 6;

        /// <summary>空投点与占地圆之间额外让出的间距(米)：贴着石头边缘空投会卡在峭壁面上</summary>
        protected const float DropPointClearance = 3f;

        protected List<GameObject> waveUseObject;
        protected Stack<WaveUnitEntry> creats;
        protected List<Actor> units;

        protected WaveState state;
        protected int time;
        /// <summary>NearEnd 已等待的 Tick 数(进入 NearEnd 时归零，见 <see cref="Trans"/>)</summary>
        protected int nearEndWait;
        protected Vector3 center;
        protected Vector3[] points;
        protected float range;
        protected bool completeCreat;
        protected bool tip;
        protected bool IsDisposed;
        protected System.Action onEnd;
        protected System.Func<Vector3> centerGetter;

        protected Random random;

        protected string startTipName;
        protected string infoTitle;

        /// <summary>
        /// 【波次确定性】这是本局第几波（由 <see cref="WaveManager"/> 在 new 波次**紧邻之前**设好）。
        /// 用它当随机流的细分键 ⇒ 两端"同一波"抽到同一份单位构成与同一批落点（2026-10-07）。
        /// ⚠ 静态字段，但只在构造那一瞬被赋值（单线程、无并发构造）⇒ 不会被别的波次抢走。
        /// </summary>
        internal static int PendingWaveIndex;

        protected WaveBase(WaveCreateParams param, Stack<WaveUnitEntry> creats, List<GameObject> waveUseObject)
        {
            // ⚠ 原来是 `new Random(RandomUtils.Range(0,1000))`：种子取自**全局静态流**，而那条流会被音效/弹孔/
            //   武器散布推进 ⇒ 两端必然抽到不同的波（怪物/巡逻队"完全没同步"的直接原因）。
            //   有权威种子时改走派生流，purpose 用 "Wave*1000 + 波序"（与 SeedStream.Puzzle 的细分约定一致）。
            int seed = FPSGame.Data.TaskState.Seed;
            random = seed != 0
                ? new Random(SeedUtil.Derive(seed, (int)SeedStream.Wave * 1000 + PendingWaveIndex))
                : new Random(RandomUtils.Range(0, 1000));
            this.waveUseObject = new(waveUseObject);
            this.creats = creats;
            tip = param.tip;
            onEnd = param.onEnd;
            centerGetter = param.centerGetter;
            range = param.range;
            points = param.points;
            center = param.center;
            units = new();

            UnitEventBus.OnEnemyDead += OnUnitDeath;

            //注意：子类字段初始化完成后需自行调用 Trans(WaveState.Start)
        }

        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;

            UnitEventBus.OnEnemyDead -= OnUnitDeath;

            //先让子类回收自身资源(此时基类的集合仍然可用)
            OnDispose();

            units?.Clear();
            waveUseObject?.Clear();
            creats?.Clear();

            waveUseObject = null;
            creats = null;
            units = null;
            points = null;
            random = null;
            centerGetter = null;

            //波次结束(所有单位清空)回调，用于续航/续刷
            var callback = onEnd;
            onEnd = null;
            callback?.Invoke();
        }

        /// <summary>子类释放自身额外资源(基类的订阅、集合与回调已由 <see cref="Dispose"/> 统一处理)</summary>
        protected virtual void OnDispose() { }

        public bool Tick()
        {
            --time;

            //中心点持续跟踪(追击)：有 centerGetter 时每 Tick 刷新，新空投的单位会走向最新位置
            if (centerGetter != null) OnCenterUpdated(centerGetter());

            switch (state)
            {
                case WaveState.Start:
                    TickStart();
                    break;

                case WaveState.Ongoing:
                    TickOngoing();
                    break;

                case WaveState.NearEnd:
                    TickNearEnd();
                    break;

                case WaveState.End:
                    Dispose();
                    return false;
            }
            return true;
        }

        /// <summary>中心点刷新：默认仅更新 center，子类可覆写做"偏离基准过远即重新部署空投点"等额外处理</summary>
        protected virtual void OnCenterUpdated(Vector3 newCenter)
        {
            center = newCenter;
        }

        /// <summary>Start 阶段：默认固定倒计时后进入 Ongoing，子类可覆写做开场空投</summary>
        protected virtual void TickStart()
        {
            if (time == StartDelayTick) Trans(WaveState.Ongoing);
        }

        /// <summary>Ongoing 阶段：子类实现各自刷怪逻辑，收尾判定调用 <see cref="TryEnterNearEnd"/></summary>
        protected abstract void TickOngoing();

        /// <summary>
        /// NearEnd 阶段：账本清空即进入结束；等了 <see cref="NearEndRetreatTick"/> 秒仍没清完 ⇒ 让残余单位归巢
        /// (见 <see cref="RetreatRemainingUnits"/>)。
        /// ⚠ 这里**不能**再调 <see cref="TryEnterNearEnd"/>：那条最终又是 <c>Trans(WaveState.NearEnd)</c>，
        /// 而 NearEnd 阶段每个 <see cref="PhaseCheckInterval"/> Tick 都会满足条件 ⇒ 反复重入 NearEnd、
        /// 每 5 秒重播一次「波次结束」提示，且永远走不到 End(波次永不回收)。2026-10-12 用户报「反复一直出
        /// WaveEnd_Zerg」的根因就在这里。
        /// </summary>
        protected virtual void TickNearEnd()
        {
            if (units.Count == 0)
            {
                Trans(WaveState.End);
                return;
            }

            if (++nearEndWait >= NearEndRetreatTick) RetreatRemainingUnits();
        }

        /// <summary>收尾判定：每隔 <see cref="PhaseCheckInterval"/> Tick 检查一次，单位数不超过阈值则切到 NearEnd</summary>
        protected void TryEnterNearEnd(int threshold = 3)
        {
            if (time % PhaseCheckInterval != 0) return;
            if (units.Count <= threshold) Trans(WaveState.NearEnd);
        }

        /// <summary>
        /// 【收尾归巢】NearEnd 超时后仍未清掉的残余单位：**一律从本波账本摘除**(本波立即可以结束)；
        /// 同时**尽量**让它们改去最近的巢穴任务(<see cref="MissionType.Nest"/>)内的随机位置。
        ///
        /// <para>▍找不到有效归巢目标(没有巢穴任务 / 该单位没有 <see cref="EnemyController"/> / 落点不落在导航网格上)时：
        /// 照样摘账本，但**不修改它的导航目标**(不硬塞一个假点把单位引到乱七八糟的地方)。</para>
        ///
        /// <para>▍只换目标点，不击杀也不销毁：单位继续活在场上(不凭空消失) ⇒ 不走联机死亡通道。
        /// 房主端 <c>SetNavDestination</c> 会经既有 4052(敌人移动) 把新目标下发给成员；成员端该调用本就作废
        /// (只认房主下发，见 <c>EnemyController.RemoteDrivenMovement</c>)，两端只需同步"摘账本"这一步。</para>
        /// </summary>
        protected virtual void RetreatRemainingUnits()
        {
            int count = units.Count;
            int retreated = 0;
            var nest = FindNearestNestMission(center);

            // 倒序遍历：内容只在本方法里删，倒序只是为了边删边遍历不出错
            for (int i = units.Count - 1; i >= 0; --i)
            {
                var actor = units[i];
                if (nest != null && actor && actor.TryGetComponent(out EnemyController ec) && TrySampleNestPoint(nest, out Vector3 target))
                {
                    // 与 SetUnitHome 同口径：既设长期落点、又立刻下发(途中被打断会继续走向巢穴)
                    ec.HomePoint = target;
                    ec.SetNavDestination(target);
                    ++retreated;
                }
                // 没拿到有效目标 ⇒ 只摘账本，导航目标保持原样
                units.RemoveAt(i);
            }

            NetSyncLog.SyncLog("波次归巢",
                $"收尾 {NearEndRetreatTick}s 未清完 ⇒ {count} 个单位从本波账本摘除(其中 {retreated} 个改去最近巢穴，其余没找到有效目标、导航目标不动)");
        }

        /// <summary>取最近的、还没结束的巢穴任务(没有则返回 null)</summary>
        static MissionBase FindNearestNestMission(Vector3 from)
        {
            var manager = BattleManager.Instance;
            var missions = manager != null && manager.MissionCont != null ? manager.MissionCont.missions : null;
            if (missions == null) return null;

            MissionBase best = null;
            float bestSqr = float.MaxValue;
            for (int i = 0; i < missions.Count; ++i)
            {
                var m = missions[i];
                if (m == null || m.missionType != MissionType.Nest || m.end) continue;
                float sqr = (m.pos - from).sqrMagnitude;
                if (sqr < bestSqr)
                {
                    bestSqr = sqr;
                    best = m;
                }
            }
            return best;
        }

        /// <summary>
        /// 在巢穴任务范围内取一个随机落点，**必须确实落在导航网格上**才算有效。
        /// <para>⚠ 不能用 <see cref="SnapToNavMesh"/>：它在采样失败时返回"保持原水平位置 + 取中心高度"的兜底点，
        /// 那个点同样可能在网格外 ⇒ 达不到这里"没找到有效目标就别改导航目标"的要求。</para>
        /// </summary>
        bool TrySampleNestPoint(MissionBase nest, out Vector3 point)
        {
            Vector3 candidate = nest.pos + RandomOffset(Mathf.Max(1f, nest.entitySize));
            if (NavMesh.SamplePosition(candidate, out var hit, NestPointSnapRange, NavMesh.AllAreas))
            {
                point = hit.position;
                return true;
            }
            point = default;
            return false;
        }

        /// <summary>状态切换：阶段计时、提示语音与背景音乐统一在此处理</summary>
        protected virtual void Trans(WaveState state)
        {
            this.state = state;
            switch (state)
            {
                case WaveState.Start:
                    if (tip)
                    {
                        WndManager.Instance.CreatNotice("Yuuka", startTipName);
                        AudioSvc.PlayMusic(AudioSvc.MusicGroup.Wave, 0.5f);
                        WindowRegistry.Information.Add(infoTitle);
                        
                    }
                    break;

                case WaveState.Ongoing:
                    time = 0;
                    break;

                case WaveState.NearEnd:
                    if (tip)
                    {
                        WndManager.Instance.CreatNotice("Yuuka", "WaveEnd_Zerg");
                        WindowRegistry.Information.Remove(infoTitle);
                    }
                    // 收尾计时归零：等 NearEndRetreatTick 秒仍未清完 ⇒ 残余单位归巢(见 TickNearEnd)
                    nearEndWait = 0;
                    break;

                case WaveState.End:
                    if (tip) AudioSvc.PlayMusic(AudioSvc.MusicGroup.Game, 0.5f);
                    break;
            }
        }

        /// <summary>单位死亡：从账本移除(订阅自 UnitEventSub.OnEnemyDead)</summary>
        protected virtual void OnUnitDeath(Actor actor)
        {
            units.Remove(actor);
        }

        /// <summary>把新建单位登记进账本并返回其 Actor(空引用则不入账)</summary>
        protected Actor RegisterUnit(GameObject go)
        {
            var actor = go.GetComponent<Actor>();
            if (actor) units.Add(actor);
            return actor;
        }

        /// <summary>设置单位的长期落点并让它走向该点(到达后不移除，途中被中断会继续走向该点)</summary>
        protected void SetUnitHome(GameObject go, float radius = 5f)
        {
            if (!go) return;
            if (!go.TryGetComponent(out EnemyController ec)) return;

            ec.HomePoint = center + RandomOffset(radius);
            ec.SetNavDestination(ec.HomePoint);
        }

        /// <summary>批量启用/禁用单位身上的行为组件(IHealth 除外，血条/承伤组件始终可用)</summary>
        protected static void SetBehaviourEnabled(GameObject go, bool value)
        {
            foreach (var item in go.GetComponents<Behaviour>())
            {
                if (item is not IHealth) item.enabled = value;
            }
        }


        /// <summary>确保单位所有 Collider 启用(Animator 关键帧可能在启用后把碰撞体关掉)</summary>
        protected static void EnableUnitColliders(GameObject go)
        {
            foreach (var col in go.GetComponentsInChildren<Collider>()) col.enabled = true;
        }

        /// <summary>随机水平朝向(空投特效/单位朝向用)</summary>
        protected Quaternion RandomYaw()
        {
            return Quaternion.Euler(0f, random.Range(0f, 360f), 0f);
        }

        /// <summary>以 center 为原点取一个圆内随机偏移量</summary>
        protected Vector3 RandomOffset(float radius)
        {
            return random.InsideUnitCircle().ToVector3() * radius;
        }

        /// <summary>把点投影到 NavMesh，失败时退化为保持原水平位置、取中心点高度</summary>
        protected Vector3 SnapToNavMesh(Vector3 point)
        {
            if (NavMesh.SamplePosition(point, out var hit, 100, NavMesh.AllAreas)) return hit.position;
            return new Vector3(point.x, center.y, point.z);
        }

        /// <summary>
        /// 取一个已投影到 NavMesh 的空投点：points 为 null 时围绕 center 取环，
        /// 否则从预设点中随机取一个并在其周围取环；<paramref name="pad"/> 为环内边距。
        /// <para>落进 <see cref="TerrainUtils.AreaCircles"/>（巨型悬崖等占地圆）就重抽，抽不到再沿圆心方向推出圆外。</para>
        /// </summary>
        protected Vector3 GetDropPoint(float pad)
        {
            // ⚠ 两处都必须走本波的随机流（原来 `points.RandomTake()` 与 `GetRandomPointInCircle(...)` 都落在
            //   全局静态流上 ⇒ 两端落点不同）
            Vector3 candidate = default;
            for (int attempt = 0; attempt < DropPointAvoidAttempts; attempt++)
            {
                Vector3 anchor = points == null ? center : points.RandomTake(random);
                candidate = FpsHelper.GetNavMeshPoint(anchor.GetRandomPointInCircle(random, range + pad, range + pad + 10f));
                if (!IsInAreaCircle(candidate)) return candidate;
            }

            // 环内被石头挤满：不再抽随机（避免与对端消耗的随机游标错开），贴着圆心方向推出去
            return FpsHelper.GetNavMeshPoint(PushOutOfAreaCircles(candidate));
        }

        /// <summary>候选点是否落在某个地表占地圆(含让距)内</summary>
        private static bool IsInAreaCircle(Vector3 point)
        {
            IReadOnlyList<TerrainUtils.AreaCircle> circles = TerrainUtils.AreaCircles;
            for (int i = 0; i < circles.Count; i++)
            {
                TerrainUtils.AreaCircle circle = circles[i];
                float sumRadius = circle.Radius + DropPointClearance;
                float dx = point.x - circle.Center.x;
                float dz = point.z - circle.Center.y;
                if (dx * dx + dz * dz < sumRadius * sumRadius) return true;
            }
            return false;
        }

        /// <summary>把点推到所有相交占地圆之外(多圈重叠时迭代几轮)；只动 XZ，Y 由调用方重新投影</summary>
        private static Vector3 PushOutOfAreaCircles(Vector3 point)
        {
            IReadOnlyList<TerrainUtils.AreaCircle> circles = TerrainUtils.AreaCircles;
            for (int pass = 0; pass < 4; pass++)
            {
                bool pushed = false;
                for (int i = 0; i < circles.Count; i++)
                {
                    TerrainUtils.AreaCircle circle = circles[i];
                    float sumRadius = circle.Radius + DropPointClearance;
                    float dx = point.x - circle.Center.x;
                    float dz = point.z - circle.Center.y;
                    float distanceSqr = dx * dx + dz * dz;
                    if (distanceSqr >= sumRadius * sumRadius) continue;

                    float distance = Mathf.Sqrt(distanceSqr);
                    // 正好压在圆心时没有可用方向：固定朝 +X 推，保证两端算出同一个点
                    if (distance < 0.01f)
                    {
                        dx = 1f;
                        dz = 0f;
                        distance = 1f;
                    }
                    point.x = circle.Center.x + dx / distance * sumRadius;
                    point.z = circle.Center.y + dz / distance * sumRadius;
                    pushed = true;
                }
                if (!pushed) break;
            }
            return point;
        }
    }
}
