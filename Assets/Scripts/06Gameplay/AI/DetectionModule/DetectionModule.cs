using System;
using System.Collections.Generic;
using System.Linq;
using PEMaths;
using FPSGame.Core;
using UnityEngine;
using UnityEngine.Events;

using FPSGame.Core.Interface;
using FPSGame.Attributes;
using FPSGame.GameContract;
using FPSGame.Game;
using FPSGame.Utils;
using FPSGame.Gameplay;
using FPSGame.Weapon;

namespace FPSGame.AI
{
    [AddComponentMenu("单位/_侦测器/普通侦测器")]
    public class DetectionModule : TickBehaviour
    {
        /// <summary>向外扩散警告的最小间隔(秒)：交火中同一只单位会**反复满足**扩散条件 —— 听声那条的门 `noise &lt; m_BewareNoise`
        /// 放等响度过、受击那条则完全没有门 ⇒ 不限流就变成"每声/每发一次范围查询"(每次都要 new List)。
        /// 听声与受击**各算各的**窗口(互不吞掉对方)。</summary>
        private const float SpreadInterval = 2f;

        [SerializeField]
        [InspectorName("单位眼睛的点")]
        protected Transform EyePoint;

        [InspectorName("视线距离")]
        public float DetectionRange = 20f;

        [InspectorName("听力距离")]
        public float HearingRange = 10f;

        [InspectorName("攻击距离")]
        public float AttackRange = 10f;

        /// <summary>最小攻击距离：目标中心距侦测原点小于该值时视为不可攻击，避免贴脸目标仍进入攻击状态。&lt;=0 不限。</summary>
        [InspectorName("最小攻击距离")]
        [Tooltip("目标距离小于该值时 IsTargetInAttackRange=false；<=0 不限。与炮塔自己的 minAttackRange 取较大者生效。")]
        public float MinAttackRange;

        [InspectorName("警告距离")]
        public float AlertRange = 0;

        [InspectorName("受击不还击")]
        public bool Lazy;

        /// <summary>是否响应警告：关掉后 <see cref="Beware"/> 整个入口失效(不听示警、也不向外扩散)。
        /// <para>由控制器按"当前是否交战"设置：发现目标 → false、丢失目标 → true
        /// (见 <c>EnemyMobile</c>/<c>EnemyTurret</c> 的 OnDetectedTarget/OnLostTarget)⇒ 交战中一切以目标为准，
        /// 不被队友的示警带偏，也不重复喊话。</para>
        /// <para>⚠ 只关"噪声/示警"这条路；受击警告(<see cref="OnDamaged"/>)与视觉(<see cref="Tick"/>)不受影响。</para></summary>
        [InspectorName("响应警告")]
        public bool RespondWarning = true;

        /// <summary>丢失目标时间</summary>
        [InspectorName("丢失目标时间")]
        public float KnownTargetTimeout = 4f;

        /// <summary>最短转火时间（秒）：锁定目标后冷却期内不因受击/视野转火，避免被围殴时反复切换目标导致无法开火</summary>
        [InspectorName("最短转火时间(秒)")]
        public float MinSwitchTargetTime = 4f;

        /// <summary>锁定当前目标的时间（用于最短转火冷却）</summary>
        [SerializeField]
        [DisplayField]
        [InspectorName("锁定当前目标的时间（用于最短转火冷却）")]
        private float TimeLastTargetSet = Mathf.NegativeInfinity;




        /// <summary>是否处于转火冷却期（有目标且锁定时间不足最短转火时间）</summary>
        protected bool IsSwitchingCooldown => Target.Actor.IsValidMono() && Time.time - TimeLastTargetSet < MinSwitchTargetTime;

        public UnityAction onDetectedTarget;
        public UnityAction onLostTarget;

        /// <summary>被示警(自己听见噪声，或被队友扩散到警告)：需要反应的一方**直接订阅这里**(如炮台转向查看)。
        /// <para>⚠ 不再经控制器转发(原先的 `I_AIController.OnBeware` 已删)：控制器家族换一个就断链，而模块人人都有。</para></summary>
        public UnityAction<PEVector3, PEInt> onBeware;


        [SerializeField]
        private bool showGizmos;

        /// <summary>【联机】成员端**炮塔**：目标由房主下发（true ⇒ 本端不再自己扫目标）。
        /// <para>▍为什么需要：<see cref="Tick"/> 里的 <c>HandleTargetDetection</c> 两端都在跑 ⇒ 成员端每拍会把自己扫到的目标
        /// 盖回去，房主下发的目标根本立不住。门只对 <see cref="DetectionModuleTurret"/> 生效。</para>
        /// <para>⚠ **不能复用** <c>EnemyController.RemoteDrivenMovement</c>：那是全敌人共用的"移动"门，
        /// 拿它挡侦测会连带停掉会走位的敌人的感知。房主掉线时必须复位（见 <c>EnemyNetBridge.OnHostLost</c>）。</para></summary>
        public static bool RemoteDrivenTarget;

        //[DisplayField]
        public TargetData Target = new();// { get; protected set; } = new();


        Collider[] targetColliders;

        /// <summary>
        /// 目标在攻击范围内(肯定的吧，有目标包在范围内吧")
        /// </summary>
        public bool IsTargetInAttackRange { get; private set; }

        [DisplayField]
        /// <summary>目标是否可见</summary>
        public bool IsSeeingTarget;// { get; private set; }

        [DisplayField]
        [SerializeField]
        private GameObject obstacle;

        /// <summary>上次丢失目标的时间</summary>
        [SerializeField]
        [DisplayField]
        protected float TimeLastSeenTarget = Mathf.NegativeInfinity;

        /// <summary>目标最后已知位置（目标可见时持续更新，丢失后供 AI 前往搜索）</summary>
        public PEVector3? LastKnownTargetPos;

        /// <summary>上一帧是否看见目标（用于检测重新发现）</summary>
        private bool m_WasSeeingTargetLastFrame;

        protected Actor m_Actor;

        /// <summary>本单位生命组件（Start 缓存），用于判断受击时是否已被打空血</summary>
        protected IHealth _health;

        private Transform CorePoint;

        public Transform GetCorePoint()=> EyePoint == null ? transform : EyePoint;


        protected override void Start()
        {
            /*
            if (!BattleManager.Instance)
            {
                enabled = false;
                return;
            }*/
            base.Start();
            // 归属自取：Actor 在单位根上、本模块挂在子节点(从前靠控制器 SetActor 注入，漏注入就会空引用)。
            // ⚠ 必须 includeInactive：本模块挂的子节点可能在 prefab 里是关着的，那样向上找会断在半路。
            if (!m_Actor.IsValidMono()) m_Actor = GetComponentInParent<Actor>(true);
            _health = GetComponentInParent<IHealth>(true);
            CorePoint = GetCorePoint();
            //不知道为什么=无效，只能老老实实if
            //if (!SearchPoint) SearchPoint = transform;
            //逻辑层噪声统一入口(开枪/命中/爆炸都发这里，不再直接听"命中点"事件)
            UnitEventBus.OnNoise += OnNoise;

        }
        private void OnDestroy()
        {
            UnitEventBus.OnNoise -= OnNoise;
        }

        [DisplayField]
        public float show;



        public override bool Tick()
        {
            if(!FPSGame.GameContract.BattleHub.Current.IsPresent) return true;
            // 没归属(自取失败)就没法判敌我 ⇒ 直接歇着，别让下面解引用 m_Actor 刷空引用
            if (!m_Actor.IsValidMono()) return true;
            // ★ 成员端炮塔：目标由房主下发（见 RemoteDrivenTarget）⇒ 不做本端扫描，否则每拍会把下发目标盖回去
            if (RemoteDrivenTarget && this is DetectionModuleTurret) return true;
            // ★ 成员端 AI LOD（见 AiLod）：远处的**敌人**不必每秒重扫一遍（FindUnits + 视线判定是最贵的一步）；
            //   有目标 / 非敌人 / 房主 / 单机 ⇒ 照常扫。⚠ 必须 return true：返回 false 会被 TickBehaviour 摘出 ticks 列表。
            if (!AiLod.ShouldTick(m_Actor, Target.Actor != null)) return true;
            HandleTargetDetection();

            return true;
        }

        public void SetTargetActor(IActor actor)
        {
            if (Target.Actor != actor)
            {
                //Debug.LogError(transform.parent + "设置目标" + Target.Actor + "变为" + actor, transform);
                Target.Set(actor);

                if (actor != null)
                {

                    TimeLastTargetSet = Time.time;
                    targetColliders = actor.transform.GetComponentsInChildren<Collider>();
                    TimeLastSeenTarget = Time.time;

                }
                else
                {
                    targetColliders = null;
                    // 目标清空 ⇒ 没在交战 ⇒ 恢复响应警告。
                    // ⚠ 必须放在这里，不能只靠控制器的 OnLostTarget：清目标的路径不止那一条 ——
                    //   异常态(Freeze/Vertigo/Terror/中毒/Hacker)是直接 SetTargetActor(null)、不走 OnLostTarget，
                    //   只挂回调会让那只单位**永久失聪**。
                    RespondWarning = true;
                }
                
            }
            
        }


        public virtual void HandleTargetDetection()
        {
            bool haveOldTarget = Target.Actor.IsValidMono();

            // 目标被 Hide（进载具/机枪位/被收纳）或 GameObject 被关掉（回池、被停用）⇒ 立刻判丢失并抛回调：
            // 若放给下面的 KnownTargetTimeout，那 4 秒里开火判定与仇恨仍挂在一个碰不到的目标上（打空气）。
            if (haveOldTarget && !IsValidTarget(Target.Actor))
            {
                SetTargetActor(null);
                OnLostTarget();     // SetTargetActor 只改数据不抛回调，这里补上（与 Turret.ApplyRemoteTarget 同口径）
                haveOldTarget = false;
            }

            show = (Time.time - TimeLastSeenTarget);
            IsSeeingTarget = false;

            if (!IsValidTarget(Target.Actor) || !CheckOldTarget())
            {
                CheckNewTarget();
            }
            //处理已知的目标检测超时
            if (Target.Actor != null && !IsSeeingTarget && Time.time > TimeLastSeenTarget + KnownTargetTimeout)
            {
                SetTargetActor(null);
            }

            var haveNewTarget = IsValidTarget(Target.Actor);

            //目标是否在范围内：上限按表面距离(max 加 HalfRange)，下限按中心点(与 Turret.CanFireAt 的 minAttackRange 同口径)
            float attackDistance = haveNewTarget ? Vector3.Distance(CorePoint.position, Target.Pos) : 0f;
            IsTargetInAttackRange = haveNewTarget
                && attackDistance >= MinAttackRange
                && attackDistance <= AttackRange + Target.Actor.HalfRange;

            // 目标可见时持续记录最后已知位置，供丢失后搜索
            if (haveNewTarget && IsSeeingTarget)
            {
                LastKnownTargetPos = (PEVector3?)Target.Pos;
            }
   

            //发现目标（从无到有，或重新看见旧目标）
            if ((!haveOldTarget && haveNewTarget) || (haveNewTarget && !m_WasSeeingTargetLastFrame && IsSeeingTarget))
            {
                OnDetect();
            }
            //丢失目标
            if (haveOldTarget && !haveNewTarget)
            {
                OnLostTarget();
            }

            m_WasSeeingTargetLastFrame = IsSeeingTarget;

        }

        /// <param name="target">目标单位：它的姿态会缩放"被发现的距离"（趴/蹲更难被发现，见 <see cref="IActor.DetectRangeScale"/>）</param>
        protected bool CanLook(IActor target, Vector3 targetPos, bool ignoreAngle, out RaycastHit hit)
        {
            Vector3 startPoint = CorePoint.position;
            float distance = (targetPos - startPoint).magnitude;
            bool allowRay = ignoreAngle;
            if (!ignoreAngle)
            {   //将前方向绕y轴进行eulerAngles.y度的旋转
                var fow = Quaternion.Euler(0, CorePoint.eulerAngles.y, 0) * Vector3.forward;
                float angle = Vector3.Angle(targetPos - startPoint, fow);
                float scale = FastAngleScale(angle);

                // 目标姿态缩放：趴/蹲把"能看见它的距离"按倍率缩小（1 = 站直，见 IActor.DetectRangeScale）
                float stanceScale = target != null && target.IsValidMono() ? Mathf.Max(0.01f, target.DetectRangeScale) : 1f;

                //Debug.LogError(transform.parent+"到目标点" + targetPos + "的距离为" + distance+"角度"+ angle+"角度允许的距离为"+ DetectionRange * scale,gameObject);
                //如果到目标的距离小于视野范围*角度系数*姿态系数
                allowRay = distance < DetectionRange * scale * stanceScale;
            }

            if (allowRay)
            {
                //检查是否有地形/雾障碍物
                if (!Physics.Raycast(startPoint, (targetPos - startPoint).normalized, out hit, distance, LayerDefinition.UnitSeeLayers))
                { 
                    obstacle = null;
                    return true;
                }
                else if (Target.Actor != null && hit.collider.GetComponentInParent<IActor>() == Target.Actor)
                {
                    obstacle = hit.collider.gameObject;
                    return true;

                }else if (LayerDefinition.SmokeLayers.Contains(1 << hit.collider.gameObject.layer))
                {
                    //立即丢失目标
                    obstacle = hit.collider.gameObject;
                    TimeLastSeenTarget = Mathf.NegativeInfinity;

                }
                else
                {
                    obstacle = hit.collider.gameObject;
                }
            }

            hit = default;
            return false;
        }

        /// <summary>
        /// 到某点的视线是否无遮挡（用于"能不能看清某个位置"这类地形/位置查询，**不会**影响目标锁定状态）。
        /// 与 <see cref="CanLook"/> 的区别：不做视野角度判定，命中烟幕时也不会改写 TimeLastSeenTarget。
        /// </summary>
        /// <param name="pos">要观察的世界坐标（建议用该位置上方的观察高度，避免被地面自身挡住）</param>
        public bool HasLineOfSight(Vector3 pos)
        {
            Vector3 startPoint = CorePoint != null ? CorePoint.position : transform.position;
            Vector3 delta = pos - startPoint;
            float distance = delta.magnitude;
            if (distance <= 0.01f) return true;
            return !Physics.Raycast(startPoint, delta / distance, distance, LayerDefinition.UnitSeeLayers);
        }

        /// <summary>检查目标是否被友方单位遮挡</summary>
        protected bool IsBlockedByFriendly(Vector3 targetPos)
        {
            if (m_Actor == null) return false;

            Vector3 startPoint = CorePoint.position;
            Vector3 dir = (targetPos - startPoint).normalized;
            float distance = (targetPos - startPoint).magnitude;

            // 用单位层做射线检测，看中间是否有同队单位
            var hits = Physics.RaycastAll(startPoint, dir, distance, LayerDefinition.UnitLayers);
            foreach (var h in hits)
            {
                var actor = h.collider.GetComponentInParent<IActor>();
                if (actor != null && actor.IsValidMono() && actor != Target.Actor && actor.Team == m_Actor.Team)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 检查老对象是否还有效
        /// </summary>
        protected bool CheckOldTarget()
        {
            //旧目标锁上了无视角度限制
            if (CanLook(Target.Actor, Target.Pos, true, out var hit))//可见反而是没有hit，因为排除的单位层)
                //&& targetColliders.Contains(hit.collider))
            {
                // 如果有友方单位遮挡，视为不可见
                if (IsBlockedByFriendly(Target.Pos))
                {
                    return false;
                }

                TimeLastSeenTarget = Time.time;
                IsSeeingTarget = true;
                return true;
            }
            //Debug.LogError(transform.parent+"没有找到旧目标+ TargetActor,transform);
            return false;
        }

        /// <summary>索敌查询的复用缓冲与缓存委托：<see cref="CheckNewTarget"/> 每个 tick 都会跑
        /// （50+ 个检测模块），原来每拍 new List + new HashSet + 一个捕获闭包。</summary>
        private readonly List<IActor> _targetBuffer = new();
        private Func<IActor, bool> _targetFilter;

        /// <summary>
        /// 寻找新对象
        /// </summary>
        protected bool CheckNewTarget()
        {

            PEInt closestThreat = 0;
            //var fow = Quaternion.Euler(0, EyePoint.eulerAngles.y, 0) * Vector3.forward;
            var pos = m_Actor != null ? m_Actor.LogicPos : new(EyePoint.position);
            //没有无敌
            if (_targetFilter == null) _targetFilter = FilterNewTarget;
            FPSGame.Game.UnitQuery.FindUnits(new PECircle(pos, (PEInt)DetectionRange), TargetCfg.EnemyAI,
                _targetFilter, _targetBuffer);

            IActor newTarget=null;
            PEInt newThreat = 0;
            for (int i = 0, l = _targetBuffer.Count; i < l; ++i)
            {
                IActor item = _targetBuffer[i];
                if (CanLook(item, item.CenterPos, false, out var hit)//可见反而是没有hit
                    && (newThreat=FpsHelper.ThreatValue(CorePoint.position, item))>closestThreat)
                {
                    //Debug.LogError(transform.parent + "可以看见" + item+"碰撞"+hit.collider, transform);
                    newTarget = item;
                    closestThreat = newThreat;
                }

            }
            if (newTarget != null)
            {
                IsSeeingTarget = true;
                // 转火冷却期内保持当前目标，避免被围殴/目标被遮挡时反复切换
                if (!IsSwitchingCooldown)
                {
                    //Debug.LogError(transform.parent + "设置新目标从" + Target.Actor + "变为" + newTarget, transform);
                    SetTargetActor(newTarget);
                }
            }

            return false;
        }



        /// <summary>可锁定目标：在 <see cref="FpsHelper.VaildTarget"/> 之上再排除 <c>ActorState.Hide</c>
        /// （进了载具 / 机枪位 / 被收纳）与 GameObject 失活（回池、被停用）两种。
        /// <para>▍为什么不能只靠现成的两道关：①<see cref="FpsHelper.VaildTarget"/> 只挡 Dead 与 Invincible；
        /// ②<see cref="TargetCfg"/> 的 <c>actorState</c> 走位运算 <c>(state &amp; Normal) == Normal</c>，
        /// 而 <c>Hide = 3</c> 的 bit0 正好是 <c>Normal</c> ⇒ 隐身目标照样混进查询结果。</para>
        /// <para>⚠ 只在本模块内生效，别顺手改 <see cref="FpsHelper.VaildTarget"/>：它还被范围伤害 / 地雷 / 治疗复用，
        /// 改全局会把"正在开载具(Hide)的玩家"一起排除在爆炸与治疗之外。</para></summary>
        protected static bool IsValidTarget(IActor actor)
            => actor.IsValidMono()                       // 先判存活引用：下面取 gameObject 才不会对已销毁对象抛异常
               && FpsHelper.VaildTarget(actor)
               && actor.ActorState != ActorState.Hide
               && actor.gameObject.activeInHierarchy;

        /// <summary>索敌过滤（缓存成委托复用，别在调用点写 lambda：每拍新建闭包）。</summary>
        private bool FilterNewTarget(IActor item)
            => item.Team != m_Actor.Team && IsValidTarget(item);

        /// <summary>丢失目标</summary>
        protected virtual void OnLostTarget()
        {
            //Debug.LogWarning(gameObject + "丢失目标", gameObject);
            onLostTarget?.Invoke();
        }
        /// <summary>发现目标</summary>
        protected virtual void OnDetect()
        {
            //Debug.LogWarning(gameObject+"发现目标"+Target.Actor,gameObject);
            onDetectedTarget?.Invoke();
        }

        /// <summary>被击中</summary>
        public virtual void OnDamaged(GameObject damageSource,bool noSource)
        {
            // 这一击把本单位打空血（含一击秒杀）⇒ 不再自身反应、也不向附近队友扩散警告。
            // Health.TakeDamage 的顺序是「先扣血 → 发 OnDamaged → 最后 HandleDeath 置 m_IsDead/ActorState.Dead」，
            // 事件回调时 m_IsDead 还没置位，所以只能按当前血量判"这一击致死"。
            if (_health.IsValidMono() && _health.GetHpCurrent() <= 0f) return;
            //Debug.LogError("" + damageSource + "击中，无源伤害" + noSource);
            if (damageSource != null) {
                var actor = damageSource.GetComponent<Actor>();
                // ⚠ 地雷 / 空投舱这类**直接来源**自身没有 Actor（原来这里会空引用）⇒ 判不出同队就照常往下走，
                //   后面的 OnDamagedDiffuse 自己会用 IsValidMono 跳过"不是单位"的来源。
                if (actor != null && m_Actor.IsValidMono() && actor.Team == m_Actor.Team) return;
                //damageSource = actor.AimPoint.gameObject;
            }
            //无源伤害
            if (noSource)
            {
                return;
            }
            //警告(没归属时找不了同队，退化成只自己反应)
            if (AlertRange > 0 && m_Actor.IsValidMono())
            {
                // 扩散限流(连发武器每发都会走到这里)：限流期内**不扩散，但自己照常反应** ——
                // 原来的实现把"自己"也包在名单里，直接 continue 会让挨打的人自己都不还击
                if (Time.time > m_LastDamageSpreadTime)
                {
                    m_LastDamageSpreadTime = Time.time + SpreadInterval;
                    var list = FPSGame.Game.UnitQuery.FindUnits(new PECircle(m_Actor.LogicPos, (PEInt)AlertRange), new(){},(unit)=>unit.Team == m_Actor.Team)
                        .Select(item => item.transform.GetComponentInChildren<DetectionModule>())
                        .ToList().ToVaild();
                    foreach (var target in list)
                    {
                        target.OnDamagedDiffuse(damageSource);
                    }
                }
                else
                {
                    OnDamagedDiffuse(damageSource);
                }
            }
            else{
                OnDamagedDiffuse(damageSource);
            }

        }

        /// <summary>当前警惕点(最近听到的噪声点)（没有目标则为null</summary>
        public PEVector3? BewarePoint { get; protected set; }

        /// <summary>当前警惕点的响度(噪声半径/米)：只有更响的噪声才能覆盖它</summary>
        private PEInt m_BewareNoise;

        /// <summary>上次"听声扩散"的时间(限流，见 <see cref="SpreadInterval"/>)</summary>
        private float m_LastBewareSpreadTime = Mathf.NegativeInfinity;

        /// <summary>上次"受击扩散"的时间(限流，与听声各算各的)</summary>
        private float m_LastDamageSpreadTime = Mathf.NegativeInfinity;

        /// <summary>搜索指令点：丢失目标后要去查看的目标最后已知位置(优先于听觉噪声点，由 AI 消费后清空)</summary>
        public PEVector3? SearchPoint { get; set; }

        /// <summary>
        /// 警惕：记录"要去查看的噪声点"及其响度。
        /// 响度比当前警惕点更轻时直接忽略(不覆盖)——免得弹着点的小动静把枪声点顶掉。
        /// </summary>
        /// <param name="point">噪声点</param>
        /// <param name="noise">该噪声的响度(半径/米)</param>
        /// <param name="spread">是否把同一噪声扩散给附近队友</param>
        public virtual void Beware(PEVector3 point, PEInt noise, bool spread)
        {
            // 交战中关掉响应：连"被队友扩散进来的"也一起挡掉(所以门必须在入口，而不是在调用方)
            if (!RespondWarning) return;
            if (BewarePoint.HasValue && noise < m_BewareNoise) return;

            BewarePoint = point;
            m_BewareNoise = noise;
            onBeware?.Invoke(point, noise);

            // 扩散给附近队友：**模块→模块**直连(= 受击警告 OnDamaged 同口径)。
            // ⚠ 不再绕 I_AIController.Beware：那条只有 EnemyController 覆写、别的控制器(SimpleTurret/GuardDog)会静默丢；
            //   接受方 spread=false ⇒ 只扩一层；它自己那份 onBeware 照常发，谁订阅谁反应。
            if (spread && AlertRange > 0 && m_Actor.IsValidMono() && Time.time > m_LastBewareSpreadTime)
            {
                m_LastBewareSpreadTime = Time.time + SpreadInterval;
                var list = FPSGame.Game.UnitQuery.FindUnits(new PECircle(m_Actor.LogicPos, (PEInt)AlertRange), new() { }, (unit) => unit.Team == m_Actor.Team)
                    .Select(item => item.transform.GetComponentInChildren<DetectionModule>())
                    .ToList().ToVaild();
                foreach (var item in list)
                {
                    if (item == this) continue;      // 查询含己身，自己上面已示警过(否则 onBeware 会发两次)
                    item.Beware(point, noise, false);//不反复扩散
                }
            }

        }

        /// <summary>清除警惕</summary>
        public void ClearBeware()
        {
            BewarePoint = null;
            m_BewareNoise = 0;
        }




        /// <summary>
        /// 受击修改目标
        /// </summary>
        /// <param name="damageSource"></param>
        protected virtual void OnDamagedDiffuse(GameObject damageSource)
        {
            if (this == null|| Lazy || !damageSource || !damageSource.GetComponent<IActor>().IsValidMono())
            {
                return;
            }
            var newActor = damageSource.GetComponent<IActor>();
            //其他组件还要用OnDetect
            /*
            if (newActor.Equals(Target.Actor))
            {
                TimeLastSeenTarget = Time.time;
                return;
            }*/
            //Debug.LogError("受击设置锁定目标" + damageSource + "老目标存在" + Target.Actor.IsValid());

            //if (Target.Actor.IsValid())
            //{
            //Debug.LogError("老目标" + Target.Actor + "  老目标仇恨" + FpsHelper.ThreatValue(CorePoint.position, Target.Actor) +
            //    "新目标仇恨" + FpsHelper.ThreatValue(CorePoint.position, newActor));

            //}
            // 无敌单位（护卫犬等）不能被锁定：CheckNewTarget 的 FilterNewTarget 已经这么判，受击这条路原来只判
            // IsValidMono ⇒ 敌人被狗打一下就转火到狗身上，然后既不追也不开火（2026-11-08 实测"傻站"）
            if (!IsValidTarget(newActor) || CorePoint == null) return;

            var oldThreat = Target!=null? FpsHelper.ThreatValue(CorePoint.position, Target.Actor):0;
            var newThreat = FpsHelper.ThreatValue(CorePoint.position, newActor);
            // ThreatValue 越大越优先（见 FpsHelper.ThreatValue）⇒ 只有新来源更值得打才转火
            if (!Target.Actor.IsValidMono()|| newThreat > oldThreat)
            {
                // 有当前目标且处于转火冷却期时，不因受击切换目标，避免被围殴时反复转火无法开火
                if (!Target.Actor.IsValidMono() || !IsSwitchingCooldown)
                {
                    //Debug.LogWarning(transform.parent + "受击设置新目标" + Target.Actor + "变为" + newActor, transform);
                    SetTargetActor(newActor);
                    OnDetect();
                }
            }
            
            
        }

        public virtual void OnAttack(WeaponBaseController weapon)
        {

        }

        /// <summary>
        /// 逻辑层噪声入口(订阅 UnitEventSub.OnNoise)：开枪(枪口)与命中(弹着点/爆心)都走这里。
        /// 判定：无源噪声忽略；同队噪声忽略；噪声球(半径=响度)罩到本单位听力范围内就算听见。
        /// </summary>
        void OnNoise(NoiseData noise)
        {
            if (!m_Actor.IsValidMono()
                || noise.source == null
                || noise.radius <= 0)
            {
                return;
            }
            if (!noise.source.TryGetComponent(out Actor actor) || actor.Team == m_Actor.Team) return;

            if (PEVector3.Distance(noise.pos, m_Actor.Logic3Pos) - noise.radius < (PEInt)HearingRange)
            {
                // 数据说话：**只有听见的单位**打一行（含距离/半径/听力）——"怪没反应"时先区分
                // "没听见"（这行不出现）还是"听见了没起身"（看 EnemyMobile 的起身日志）。
                // 限流 1s/单位：一枪能惊动几十只，不限流会刷屏（2026-10-10 用户口径）。
                FPSGame.Utils.NetSyncLog.AiLog("噪声·听见",
                    $"{m_Actor.Id}(netId={m_Actor.NetId}) 声源@{noise.pos.RawVector3:F2} 半径={noise.radius} " +
                    $"本机@{m_Actor.Logic3Pos.RawVector3:F2} 水平距离={Vector3.Distance(noise.pos.RawVector3, m_Actor.Logic3Pos.RawVector3):F1} 听力={HearingRange} 响应警告={RespondWarning}",
                    m_Actor.NetId != 0 ? m_Actor.NetId : m_Actor.GetInstanceID(), 1f);

                // ★ 听觉扩散：听见的这只把"哪响了"再传给附近的同队(扩散半径 = 本单位的警告距离 AlertRange)。
                //   接受方 spread=false ⇒ 只扩一层，不会链式炸开；AlertRange<=0 的单位不扩。
                Beware(noise.pos, noise.radius, true);
            }
        }


 
        //直接算好，查表
        //15度一表
        public static float[] angleScale = new float[] {
            1,1,1,1,0.509f,0.357f,0.29f,0.26f,0.25f,0.25f,0.25f,0.25f,0.25f,
        };
         
        public static float FastAngleScale(float angle)
        {
            if (angle > 180) angle = -angle + 360;
            else if (angle < -180) angle += 360;
            else if (angle < 0) angle *= -1;
            return angleScale[Mathf.FloorToInt(angle / 15)];
        }
        
        [ContextMenu("计算偏移")]
        private void Test()
        {
            for (int i = 0; i <= 180; i+=15)
            {
                Debug.Log(i+"度"+DetectionAngleScale(i));
            }
        }


        /// <summary>
        /// 将夹角转为距离系数
        /// </summary>
        /// <param name="angle"></param>
        /// <returns></returns>
        private static float DetectionAngleScale(float angle)
        {
            if (angle > 180) angle = -angle+360;
            else if (angle < -180) angle+= 360;
            else if (angle < 0) angle *= -1;
            if (angle <= 45f)
            {
                return 1f;
            }
            else if (angle <= 120f)
            {
            // 45-90度 计算视觉上的直线连接
            // 我们需要找到一条直线连接(45°,1)和(120°,0.25)

                // 将角度转换为弧度
                float angleRad = angle * Mathf.Deg2Rad;

                // 两个端点的笛卡尔坐标
                Vector2 p1 = new Vector2(0.71f,0.71f);
                Vector2 p2 = new Vector2(-0.125f, 0.2165f);

                // 直线方程参数
                float A = p2.y - p1.y;//y差值
                float B = p1.x - p2.x;//x差值
                float C = p2.x * p1.y - p1.x * p2.y;//返回

                // 计算当前角度方向与直线的交点
                // 直线方程: A*x + B*y + C = 0
                // 射线方程: x = t*cosθ, y = t*sinθ

                // 解方程求t(即线段长度
                float t = -C / (A * Mathf.Cos(angleRad) + B * Mathf.Sin(angleRad));
                return t;
            }
            else
            {
                return 0.5f;
            }
        }

        /// <summary>
        /// 返回一个vector在y，vector面上的法向量
        /// </summary>
        /// <param name="vector"></param>
        /// <returns></returns>
        //因为c 在平面b 上，所以c 可以表示为a 和vector3.up 的线性组合：
        //c=X*a+Y*up;
        //并且c垂直a，所以Vector3.Dot(c, a)=0

        private Vector3 NormalY(Vector3 vector)
        {
            return ((-Vector3.Dot(Vector3.up, vector) / Vector3.Dot(vector, vector)) * vector + Vector3.up).normalized;
        }
        #region 调试

        private const int dx = 15;

        void OnDrawGizmosSelected()
        {
            if (!showGizmos) return;
            var eyeRange = DetectionRange;
            var earRange = HearingRange;
            var pos = (EyePoint == null ? transform : EyePoint).position;
            var fow = Quaternion.Euler(0, (EyePoint == null ? transform : EyePoint).eulerAngles.y, 0) * Vector3.forward;
            if (EyePoint == null)
            {
                //(没有眼睛)侦测范围
                for (int i = 0; i < 360; i += dx)
                {
                    var dirA = Quaternion.AngleAxis(i, NormalY(fow)) * fow;
                    var dirB = Quaternion.AngleAxis(i + dx, NormalY(fow)) * fow;
                    Gizmos.color = Color.blue;
                    Gizmos.DrawLine(pos + dirA * eyeRange, pos + dirB * eyeRange);
                    Gizmos.color = Color.yellow;
                    Gizmos.DrawLine(pos + dirA * earRange, pos + dirB * earRange);
                }

            }
            else
            {
                //侦测范围


                for (int i = 0; i < 360; i += dx)
                {
                    var scaleA = FastAngleScale(i);
                    var scaleB = FastAngleScale(i + dx);
                    var dirA = Quaternion.AngleAxis(i, NormalY(fow)) * fow;
                    var dirB = Quaternion.AngleAxis(i + dx, NormalY(fow)) * fow;
                    //从旋转x度到旋转x+dx度的连线
                    Gizmos.color = Color.blue;
                    Gizmos.DrawLine(pos + dirA * eyeRange * scaleA, pos + dirB * eyeRange * scaleB);
                    Gizmos.color = Color.yellow;
                    Gizmos.DrawLine(pos + dirA * earRange, pos + dirB * earRange);
                    //UnityEditor.Handles.Label(SearchPoint.position + Quaternion.Euler(0, i, 0) * fow * DetectionRange* scaleA + new Vector3(0, 0, 1), "夹角:" + angle+"距离A"+scaleA);
                }

                //攻击范围
                Gizmos.color = Color.red;
                Gizmos.DrawWireSphere(pos, 0.1f);

                //法线方向(做由方向向量和垂直向上的向量组成的平面的法线)
                Vector3 normalForward = Vector3.Cross(fow, Vector3.up).normalized;
                Vector3 endPos = pos + fow * AttackRange;
                Gizmos.DrawLine(pos + normalForward, endPos + normalForward);
                Gizmos.DrawLine(pos - normalForward, endPos - normalForward);
                Gizmos.DrawLine(endPos + normalForward, endPos - normalForward);
            }


            if (m_Actor)
            {
                //碰撞范围
                Gizmos.color = Color.yellow;
                switch (m_Actor.shape)
                {
                    case ShapeType.Circle:
                        Gizmos.DrawWireSphere(pos, m_Actor.HalfRange);
                        break;
                    case ShapeType.Rectangle:

                        Gizmos.DrawWireCube(pos, Vector3.one * m_Actor.HalfRange * 2);
                        break;
                }
            }
            //警告范围
            if (AlertRange > 0)
            {
                Gizmos.color = Color.cyan;
                Gizmos.DrawWireSphere(transform.position, AlertRange);
            }

        }

        #endregion
    }
}