using System.Collections.Generic;
using FPSGame.Attributes;
using FPSGame.Core;
using FPSGame.Core.Interface;
using FPSGame.Game;
using FPSGame.GameContract;
using FPSGame.Gameplay;
using FPSGame.Weapon;
using PEMaths;
using UnityEngine;
using UnityEngine.AI;

namespace FPSGame.AI
{
    /// <summary>
    /// 跟随玩家的 NPC 状态机（地面寻路）
    /// <para>▍状态表：Follow 追向玩家（进入时写速度差量修饰、退出取反移除）/ Stay 原地待命（进入时 StopNav）/ Death 死亡后冻结。</para>
    /// <para>▍滞回：与玩家水平距离 &lt;= 停止距离就停下，&gt;= 重新起步距离才再追，避免玩家轻微挪动就反复起步刹车。</para>
    /// <para>▍跟随目标：<see cref="ActorsManager.NearestPlayer"/>（多端都取"最近玩家"⇒ 两端结果一致），只在目标被销毁后才重选。</para>

    /// 没目标时炮塔回到"朝玩家"的旧表现（仍受"待命看玩家"开关约束）。</para>
    /// <para>▍同一时间只用一把武器：开局把 <c>turrets</c> 里的武器全部 <c>ShowWeapon(false)</c> 收起、只亮一把；
    /// 每隔换枪间隔检查当前这把还能不能打（没弹/过热/够不着）—— 打不了就按顺序换到下一把能打的，能打就不换。

    /// <para>⚠ 联机：<see cref="EnemyController.SetNavDestination"/> 在成员端会被 RemoteDrivenMovement 直接作废
    /// （移动以房主为准）⇒ NPC 要跨端同步得另走 09 的场景桥（同 <c>NPCWalk</c> 的做法）；开火判定同样各端本地算。</para>
    /// </summary>
    [AddComponentMenu("单位/_状态机/跟随NPC")]
    public class NpcFollower : AIInputUnitController<NpcFollower.AIState>
    {
        public enum AIState
        {
            Follow,
            Stay,
            Death,
        }

        [SerializeField]
        [InspectorName("跟随速度")]
        private float _followSpeed = 4f;

        [SerializeField]
        [InspectorName("停止距离(米)")]
        [Tooltip("与玩家的水平距离(已减去玩家半径)小于该值就停下")]
        private float _stopDistance = 3f;

        [SerializeField]
        [InspectorName("重新起步距离(米)")]
        [Tooltip("停下后玩家走远超过该距离才重新起步；小于停止距离时会被强制抬高，避免来回抖")]
        private float _resumeDistance = 5f;

        [SerializeField]
        [InspectorName("待命时看向玩家")]
        private bool _lookAtTargetInStay;

        [SerializeField]
        [InspectorName("模型手部IK挂点")]
        [Tooltip("切枪时把武器左右手握点吸到模型 IK；非玩家单位不会自动解析 fullIK，需在它的 Inspector 里手动指定")]
        private PlayerMountPoint _mountPoint;

        [SerializeField]
        [InspectorName("尝试换枪间隔(秒)")]
        [Tooltip("当前武器打不了就立刻换；能打则每隔这么久主动轮换到下一把能打的武器（蓄力/激光/锁定中不打断）")]
        private float _switchInterval = 1f;

        [SerializeField]
        [InspectorName("队友挡枪时侧移距离(米)")]
        [Tooltip("枪线被队友挡住时，往侧面这个距离找空位；还挡就试更远的一侧")]
        private float _flankDistance = 3f;

        [SerializeField]
        [InspectorName("重新找空位间隔(秒)")]
        [Tooltip("被挡住时隔多久重新扫一次侧移点，别每帧做射线+寻路采样")]
        private float _flankInterval = 0.8f;

        [SerializeField]
        [InspectorName("停止移动时攻击范围的系数")]
        [Tooltip("攻击范围指侦测模块的 AttackRange；停距 = 系数 × AttackRange（同 EnemyMobile.AttackStopDistanceRatio）")]
        [Range(0f, 1f)]
        private float _attackStopDistanceRatio = 0.1f;

        [SerializeField]
        [InspectorName("保持在攻击距离范围上的距离")]
        [Tooltip("目标太近就后撤、太远就追；关掉则只按跟随距离走（同 EnemyMobile.MaintainMaxDis）")]
        private bool _maintainMaxDis = true;

        /// <summary>侧移候选倍率（正负两侧、近远两档），静态数组避免高频路径分配</summary>
        private static readonly float[] s_FlankFactors = { 1f, -1f, 1.8f, -1.8f };

        [DisplayField]
        [SerializeField]
        [InspectorName("当前武器(运行时)")]
        private int _showWeaponIndex = -1;
        [DisplayField]
        [SerializeField]
        [InspectorName("当前状态(运行时)")]
        private AIState _showState;

        /// <summary>同物体上的敌人控制器：本状态机要用的寻路 / 速度接口都在它上面</summary>
        private EnemyController m_EnemyController;

        /// <summary>跟随目标（最近的玩家）</summary>
        private IActor m_Target;

        /// <summary>同物体上的侦测器：索敌（视野/视线/威胁值/转火冷却）全在它里面，本类只读它的目标</summary>
        private DetectionModule m_Detection;

        /// <summary>上一次用的战斗目标：只用来判"换目标了"（换目标要停火并重算开火延迟）</summary>
        private IActor _lastCombatTarget;

        /// <summary>速度差量修饰（EnterFollow 计算、ExitFollow 取反移除）</summary>
        private PEInt _speedScale;

        /// <summary>当前激活的炮塔下标（-1 = 没有可用武器）；同一时刻只有它的武器是亮着的</summary>
        private int _activeTurretIndex = -1;

        /// <summary>拿到（或换到）当前战斗目标的时间：套炮塔的 detectionFireDelay，别一锁定就秒开火</summary>
        private float _combatTargetAcquiredTime;

        /// <summary>下一次允许换枪检查的时间</summary>
        private float _nextSwitchTime;

        /// <summary>正在按住当前武器的扳机：条件失效时要补一次 inputUp，否则激光/蓄力/锁定会在 LogicTick 里继续跑</summary>
        private bool _firing;

        /// <summary>当前武器要求的模型侧身角（换枪时更新，LateUpdate 里 lerp 过去）</summary>
        private float _modelAngle;

        /// <summary>握点/fullIK 漏配提示只打一次，别随换枪间隔刷屏</summary>
        private bool _warnedNoHandPoints;
        private bool _warnedNoFullIK;

        /// <summary>本帧枪口到目标之间有没有同队单位：挡住就不开火，Follow 状态改走侧移点</summary>
        private bool _hasClearShot = true;

        /// <summary>上一帧是否处于"队友挡枪"：用于从挡→通的那一帧停掉侧移导航</summary>
        private bool _wasBlocked;

        /// <summary>当前侧移目标点是否有效</summary>
        private bool _flankDestinationValid;

        /// <summary>当前侧移目标点</summary>
        private Vector3 _flankDestination;

        /// <summary>下一次允许重新采样侧移点的时间</summary>
        private float _nextFlankTime;

        /// <summary>射线命中缓存：复用数组，避免每帧 RaycastAll 分配（最多取 8 个命中，够判枪线）</summary>
        private readonly RaycastHit[] _friendlyHits = new RaycastHit[8];

        /// <summary>生命组件：只用它的 OnRevive（倒地救援把状态机从 Death 拉回来）</summary>
        private IHealth _health;

        /// <summary>表现控制器：复活时要复位死亡姿势与 allowDeath，否则救起来还是躺着、也不播移动动画</summary>
        private EnemyControllerFX _fx;

        /// <summary>当前激活的那把武器所在炮塔（null = 没有可用武器）</summary>
        private Turret ActiveTurret => _activeTurretIndex >= 0 && _activeTurretIndex < turrets.Count ? turrets[_activeTurretIndex] : null;

        protected override void Start()
        {
            base.Start();
            m_EnemyController = m_Controller as EnemyController;
            if (m_EnemyController == null)
            {
                // 没有 EnemyController 就拿不到寻路入口，直接停用，别让状态机空转
                Debug.LogError("[NpcFollower] 同物体上需要 EnemyController（含 NavMeshAgent）", this);
                enabled = false;
                return;
            }

            // 倒地型单位：死后只派发"倒地"，不销毁本体、不禁用 agent/侦测（见 AIController.KeepCorpseOnDeath）
            // ⇒ 身上的 Furniture_PlayerDown 才有机会被交互，救起来也能继续跟随
            m_EnemyController.KeepCorpseOnDeath = true;

            m_Detection = m_EnemyController.DetectionModule;
            if (m_Detection == null)
            {
                // 没有侦测器就没有索敌来源：只跟随不开火（本类不再自建一套索敌）
                Debug.LogWarning("[NpcFollower] 没有 DetectionModule ⇒ 只会跟随、不会开火", this);
            }

            // 同一时间只用一把武器：先全部收起，再亮出第一把"还有弹"的
            for (int i = 0; i < turrets.Count; i++)
            {
                WeaponEnemyController weapon = turrets[i].weapon;
                if (weapon) weapon.ShowWeapon(false);
            }
            ActivateWeapon(FindNextUsableTurret(-1));
            RefreshHandIK();   // 找不到可用武器时 ActivateWeapon 会提前返回，这里统一刷一次（松手）

            // 倒地救援：NpcController 死后不销毁（留尸体等玩家扶），救起时由 Health.OnRevive 把状态机拉回待命
            _health = GetComponent<IHealth>();
            if (_health.IsValidMono()) _health.OnRevive += OnRevive;
            else Debug.LogWarning("[NpcFollower] 没有 IHealth ⇒ 倒地后无法被救起", this);
            _fx = GetComponent<EnemyControllerFX>();

            SwitchState(AIState.Stay);
        }

        protected override void OnDestroy()
        {
            // ⚠ 必须回调 base：基类在这里退订控制器的 4 个事件（写成 private 会遮住）
            base.OnDestroy();
            if (_health.IsValidMono()) _health.OnRevive -= OnRevive;
        }

        #region 状态表

        protected override Dictionary<AIState, AiStateHook> InitState()
        {
            return new Dictionary<AIState, AiStateHook>
            {
                [AIState.Follow] = new AiStateHook
                {
                    onEnter = EnterFollow,
                    onExit = ExitFollow,
                    onUpdate = FollowBehavior,
                },
                [AIState.Stay] = new AiStateHook
                {
                    onEnter = EnterStay,
                },
                [AIState.Death] = new AiStateHook(),
            };
        }

        /// <summary>进入 Follow：把最终速度拉到跟随速度（差量修饰，退出时取反抵消）</summary>
        private void EnterFollow()
        {
            if (m_EnemyController.Speed == null) return;
            _speedScale = (PEInt)_followSpeed - m_EnemyController.Speed.FinalValue;
            m_EnemyController.Speed.AddModifier(ModifierType.Extra, _speedScale);
        }

        private void ExitFollow()
        {
            m_EnemyController.Speed?.AddModifier(ModifierType.Extra, -_speedScale);
        }

        private void EnterStay()
        {
            m_EnemyController.StopNav();
        }

        /// <summary>Follow：每帧下发玩家位置（SetNavDestination 内部有去重/节流）；
        /// 队友挡枪时改走侧移点，让 NPC 自己挪出射界，而不是站在原地对着队友开火</summary>
        private void FollowBehavior()
        {
            if (!AcquireTarget()) return;
            Vector3 destination = !_hasClearShot && _flankDestinationValid ? _flankDestination : m_Target.Pos;
            m_EnemyController.SetNavDestination(destination);
        }

        #endregion

        #region 状态切换

        protected override void UpdateAiStateTransitions()
        {
            if (AiState == AIState.Death) return;

            // 目标被销毁（玩家离场）⇒ 回待命，Stay 期间会重选最近的玩家
            if (!AcquireTarget())
            {
                if (AiState != AIState.Stay) SwitchState(AIState.Stay);
                return;
            }

            float dis = FlatDistanceToTarget();
            switch (AiState)
            {
                case AIState.Stay:
                    // 策划可改的数值：起步距离至少比停止距离大 0.5m，否则两个状态会互相抖
                    if (dis > Mathf.Max(_resumeDistance, _stopDistance + 0.5f)) SwitchState(AIState.Follow);
                    break;

                case AIState.Follow:
                    if (dis <= _stopDistance) SwitchState(AIState.Stay);
                    break;
            }
        }

        protected override void UpdateCurrentAiState()
        {
            // 出生动画期间不动（与 EnemyMobile 同口径：EnemyController.BirthComplete）
            if (!m_EnemyController.BirthComplete) return;
            if (AiState == AIState.Death) return;

            _showState = AiState;
            UpdateCombat();
            InvokeCurrentState();
            UpdateCombatMovement();   // 战斗位移覆盖跟随位移；侧移找空位优先，不被这里冲掉
        }

        #endregion

        #region 战斗（索敌 / 开火）

        /// <summary>
        /// 侦测模块当前锁定的目标（null = 没目标 / 没挂侦测器）。
        /// 索敌本身全在 <see cref="DetectionModule"/> 里（视野锥 + 视线 + 威胁值 + 转火冷却 + 丢失超时），本类不再自己扫单位表。
        /// </summary>
        private IActor CombatTarget
        {
            get
            {
                if (m_Detection == null) return null;
                IActor actor = m_Detection.Target.Actor;
                return actor.IsValidMono() ? actor : null;
            }
        }

        /// <summary>每帧战斗驱动：取侦测目标 → 换枪 → 瞄准 → 开火；没有目标时退回"炮塔朝玩家"的跟随表现</summary>
        private void UpdateCombat()
        {
            IActor target = CombatTarget;

            if (target != null)
            {
                // 换目标：旧枪先停火（否则激光/蓄力会挂在旧目标上），新目标重新走一遍开火延迟
                if (!ReferenceEquals(target, _lastCombatTarget))
                {
                    _lastCombatTarget = target;
                    StopFiring();
                    _combatTargetAcquiredTime = Time.time;
                }

                TrySwitchWeapon();

                Turret turret = ActiveTurret;
                Vector3 aimPos = m_Detection.Target.Pos;
                if (!turret || !turret.weapon)
                {
                    // 没有能打的武器：炮塔照样朝敌人（只转不打），别让它们被钉在世界朝向
                    CalculationAimTargrt(aimPos);
                    _hasClearShot = true;
                    if (_wasBlocked) ClearFlank();
                    StopFiring();
                    return;
                }

                turret.Look(aimPos);   // 挡住也照常瞄敌人，只是不开枪

                // 友军枪线：从枪口到目标做一次射线，命中同队单位就停火并侧移找空位。
                // DetectionModule 的视线判定用的是侦测核心点，跟枪口不一致 ⇒ 这里必须按枪口再判一次。
                _hasClearShot = !IsFriendlyInLine(turret.FirePosition, aimPos, target);
                if (!_hasClearShot)
                {
                    _wasBlocked = true;
                    StopFiring();   // 蓄力/激光也要立刻松手，否则 LogicTick 还会继续结算打到队友
                    UpdateFlank(aimPos, target);
                    // Stay 状态没有 onUpdate：侧移点得在这里直接下发，否则会站着不动
                    if (AiState == AIState.Stay && _flankDestinationValid) m_EnemyController.SetNavDestination(_flankDestination);
                    return;
                }

                if (_wasBlocked) ClearFlank();
                UpdateWeaponFire(turret, aimPos, target);
                return;
            }

            // 目标没了 ⇒ 补一次 inputUp
            _lastCombatTarget = null;
            _hasClearShot = true;
            if (_wasBlocked) ClearFlank();
            StopFiring();

            // 无敌人：沿用旧行为——跟随时炮塔朝玩家，待命时按开关决定
            if (AiState == AIState.Follow || _lookAtTargetInStay)
            {
                if (AcquireTarget()) AimTargrt();
            }
        }

        /// <summary>
        /// 交战位移：按 "AttackStopDistanceRatio × AttackRange" 保持射程带——太远就追、太近就后撤
        /// （与 <see cref="EnemyMobile.MaintainMaxDis"/> 同口径：±1m 滞回，避免贴着边界反复起步刹车）。
        /// ⚠ 队友挡枪正在侧移时不覆盖导航点：找射界优先于保持距离。
        /// </summary>
        private void UpdateCombatMovement()
        {
            if (!_maintainMaxDis || m_Detection == null || CombatTarget == null) return;
            if (!_hasClearShot && _flankDestinationValid) return;

            IActor target = CombatTarget;
            Vector3 to = target.Pos - m_EnemyController.Pos;
            to.y = 0f;   // 寻路是地面导航，忽略高度差
            float dis = to.magnitude - target.HalfRange;
            float stopRange = Mathf.Max(1f, _attackStopDistanceRatio * m_Detection.AttackRange);

            if (dis >= stopRange + 1f)
            {
                m_EnemyController.SetNavDestination(target.Pos);
            }
            else if (dis < stopRange - 1f)
            {
                // 往远离目标的方向挪 1m；SetNavDestination 每帧重算，太近就会持续后撤
                m_EnemyController.SetNavDestination(transform.position + (transform.position - target.Pos).normalized);
            }
            else
            {
                m_EnemyController.StopNav();
            }
        }

        /// <summary>
        /// 按住当前武器扳机；条件不满足就补一次 inputUp。
        /// ⚠ 停火必须显式发 inputUp：激光/蓄力/锁定在 <c>LogicTick</c> 里自己往下走（EndLaser/UpdateCharge/UpdateLock），
        /// 只是"不再调用输入"的话它们会一直挂着继续结算。
        /// </summary>
        private void UpdateWeaponFire(Turret turret, Vector3 aimPos, IActor target)
        {
            WeaponEnemyController weapon = turret.weapon;
            // LogicInit 没跑完（如测试场景缺音频 MixGroup）时属性为空：这把枪打不了，别让 CanShoot 每帧抛 NRE
            if (weapon.Magazine == null || weapon.Ammo == null)
            {
                StopFiring();
                return;
            }

            // 蓄力武器：起手要判条件，之后一直按住到满蓄，再补一次 inputUp 才会放枪。
            // ⚠ 没配 AutoFireOnFull 标旗时 UpdateCharge 不会自动放；中途因瞄准波动松手会把蓄力取消（TryReleaseCharge 蓄力不足直接 EndCharge）。
            if (weapon.ShootType == WeaponShootType.Charge)
            {
                if (!weapon.InCharging && !CanFireNow(turret, aimPos, target))
                {
                    StopFiring();
                    return;
                }

                _firing = true;
                if (weapon.InCharging)
                {
                    if (weapon.ChargeDuration.ScaleValue >= 1)
                    {
                        weapon.ShootInputs(false, false, true);   // 满蓄放枪，下帧重新蓄
                    }
                    // 蓄力中只给 held：再给 inputDown 会每帧重试 TryBeginCharge，
                    // 失败分支每帧播一次 ContinuousShootEndSfx（WeaponBaseController.cs:450）
                    else weapon.HandleShootInputs(false, true, false);
                    return;
                }

                // 冷却没好同样别给 inputDown：TryBeginCharge 失败会每帧播一次结束音效
                if (weapon.AllowShoot && weapon.HandleShootInputs(true, true, false))
                {
                    // 与 EnemyController.TryAtack 同口径：开火即广播攻击事件（侦测模块用它做枪声扩散）
                    m_EnemyController.OnAttack?.Invoke(weapon);
                }
                return;
            }

            if (!CanFireNow(turret, aimPos, target))
            {
                StopFiring();
                return;
            }

            _firing = true;
            if (weapon.HandleShootInputs(true, true, false))
            {
                m_EnemyController.OnAttack?.Invoke(weapon);
            }
        }

        /// <summary>能不能开火：目标可见、过了开火延迟、炮口对上、射程/最小距离都满足</summary>
        private bool CanFireNow(Turret turret, Vector3 aimPos, IActor target)
        {
            // 看不见就别对着掩体扫射（与 EnemyMobile 的 Attack 口径一致：只在看见目标时开火）
            if (!m_Detection.IsSeeingTarget) return false;
            // 换目标/换枪后先等开火延迟，否则刚锁定就开火，看起来像对着空气扫射
            if (Time.time < _combatTargetAcquiredTime + turret.detectionFireDelay) return false;
            if (!turret.IsLockTarget(aimPos)) return false;   // 炮口没对上不开火
            if (!turret.CanFireAt(aimPos)) return false;
            return SurfaceDistanceTo(target, turret.FirePosition) <= turret.weapon.CurrentWeaponExtremeRange;
        }

        /// <summary>枪口到目标的连线上有没有同队单位（含玩家/其它 NPC；自己和要打的目标跳过）。
        /// 用 RaycastNonAlloc 复用命中数组，别每帧分配。</summary>
        private bool IsFriendlyInLine(Vector3 from, Vector3 to, IActor target)
        {
            Vector3 delta = to - from;
            float distance = delta.magnitude;
            if (distance < 0.2f) return false;

            // 终点留 0.15m 余量，避免打到目标自己的碰撞体（目标本来也要跳过）
            int count = Physics.RaycastNonAlloc(from, delta / distance, _friendlyHits, distance - 0.15f,
                LayerDefinition.UnitLayers, QueryTriggerInteraction.Ignore);
            if (count <= 0) return false;

            IActor self = m_EnemyController.Actor;
            for (int i = 0; i < count; i++)
            {
                IActor unit = _friendlyHits[i].collider.GetComponentInParent<IActor>();
                if (unit == null || !unit.IsValidMono()) continue;
                if (ReferenceEquals(unit, target) || ReferenceEquals(unit, self)) continue;
                if (unit.Team == self.Team) return true;
            }
            return false;
        }

        /// <summary>队友挡枪时找侧移点：往线的左右两侧各试近/远两档，取第一个"枪线干净且在寻路网格上"的点</summary>
        private void UpdateFlank(Vector3 aimPos, IActor target)
        {
            if (Time.time < _nextFlankTime) return;
            _nextFlankTime = Time.time + Mathf.Max(0.2f, _flankInterval);

            Turret turret = ActiveTurret;
            Vector3 from = turret != null ? turret.FirePosition : transform.position;
            Vector3 toTarget = aimPos - from;
            toTarget.y = 0f;
            if (toTarget.sqrMagnitude < 0.01f) return;
            Vector3 right = Vector3.Cross(Vector3.up, toTarget.normalized);
            float muzzleHeight = Mathf.Clamp(from.y - transform.position.y, 0.5f, 2.5f);

            for (int i = 0; i < s_FlankFactors.Length; i++)
            {
                Vector3 candidate = transform.position + right * (_flankDistance * s_FlankFactors[i]);
                Vector3 probe = candidate + Vector3.up * muzzleHeight;
                if (IsFriendlyInLine(probe, aimPos, target)) continue;
                if (!NavMesh.SamplePosition(candidate, out NavMeshHit navHit, 1.5f, NavMesh.AllAreas)) continue;

                _flankDestination = navHit.position;
                _flankDestinationValid = true;
                return;
            }

            // 两侧都被挡：放弃本次采样，保持上一次的侧移点（没有就原地，至少已经停火了）
        }

        /// <summary>枪线恢复：清掉侧移点；Stay 下没有 FollowBehavior 帮忙收尾，得在这里把导航停掉</summary>
        private void ClearFlank()
        {
            _wasBlocked = false;
            _flankDestinationValid = false;
            if (AiState == AIState.Stay) m_EnemyController.StopNav();
        }

        /// <summary>停火（只发一次 inputUp，不在开火时每帧空转）</summary>
        private void StopFiring()
        {
            if (!_firing) return;
            _firing = false;
            Turret turret = ActiveTurret;
            if (turret && turret.weapon) turret.weapon.ShootInputs(false, false, true);
        }

        /// <summary>炮塔到目标<b>表面</b>的距离（中心距 − 目标半径）：射程比目标半径小时按中心点算会永远"够不着"</summary>
        private float SurfaceDistanceTo(IActor target, Vector3 from)
        {
            Vector3 delta = target.Pos - from;
            return delta.magnitude - target.HalfRange;
        }

        #endregion

        #region 换枪（同一时间只用一把）

        /// <summary>
        /// 当前武器打不了 ⇒ 立刻换下一把能打的；能用 ⇒ 每隔换枪间隔主动轮换到下一把能打的。
        /// 蓄力/激光/锁定中不打断（切枪会 ShowWeapon(false) 取消这些持续状态 ⇒ 蓄力枪永远打不出来）。
        /// </summary>
        private void TrySwitchWeapon()
        {
            Turret current = ActiveTurret;
            bool needSwitch = !current || !IsTurretUsable(_activeTurretIndex);

            if (!needSwitch)
            {
                if (Time.time < _nextSwitchTime) return;
                WeaponEnemyController weapon = current.weapon;
                if (weapon && (weapon.InCharging || weapon.InLasering || weapon.InLock)) return;
            }
            _nextSwitchTime = Time.time + Mathf.Max(_switchInterval, 0.1f);

            int next = FindNextUsableTurret(_activeTurretIndex);
            if (next >= 0 && next != _activeTurretIndex) ActivateWeapon(next);
        }

        /// <summary>从 <paramref name="from"/> 之后按顺序找第一把"对当前目标还能打"的武器（-1 = 没有）</summary>
        private int FindNextUsableTurret(int from)
        {
            for (int step = 1; step <= turrets.Count; step++)
            {
                int index = (from + step) % turrets.Count;
                if (IsTurretUsable(index)) return index;
            }
            return -1;
        }

        /// <summary>该炮塔武器此刻是否可用：有枪、还有弹、不过热；有战斗目标时还要够得着（射程/最小距离）</summary>
        private bool IsTurretUsable(int index)
        {
            if (index < 0 || index >= turrets.Count) return false;

            Turret turret = turrets[index];
            WeaponEnemyController weapon = turret != null ? turret.weapon : null;
            if (!weapon) return false;
            // LogicInit 中断（如测试场景缺音频 MixGroup）时弹药属性为空：这把枪不参与轮换，也别让 Exhausted 抛 NRE
            if (weapon.Magazine == null || weapon.Ammo == null) return false;
            if (weapon.Exhausted || weapon.IsOverheated) return false;

            IActor target = CombatTarget;
            if (target == null) return true;

            Vector3 aimPos = m_Detection.Target.Pos;
            if (!turret.CanFireAt(aimPos)) return false;
            return SurfaceDistanceTo(target, turret.FirePosition) <= weapon.CurrentWeaponExtremeRange;
        }

        /// <summary>切到指定炮塔的武器：其它武器全部收起（同一时间只亮一把）；新枪要重新对准 ⇒ 重置开火延迟</summary>
        private void ActivateWeapon(int index)
        {
            if (index < 0 || index >= turrets.Count || index == _activeTurretIndex) return;

            for (int i = 0; i < turrets.Count; i++)
            {
                WeaponEnemyController weapon = turrets[i].weapon;
                // 收起会顺手取消连射/蓄力/激光，不必再单独停火
                if (weapon) weapon.ShowWeapon(i == index);
            }

            _activeTurretIndex = index;
            _showWeaponIndex = index;
            _firing = false;
            _combatTargetAcquiredTime = Time.time;

            // 换枪时同步模型侧身角：与玩家 PlayerWeaponsManager.UpdatePlayerAngle 同口径，
            // 只有 IK 武器配了 playerAngle，普通敌人武器保持 0（回正）
            Turret newTurret = turrets[index];
            WeaponEnemyIKController ikWeapon = newTurret != null ? newTurret.weapon as WeaponEnemyIKController : null;
            _modelAngle = ikWeapon != null ? ikWeapon.playerAngle : 0f;

            RefreshHandIK();   // 换枪后双手要立刻抓住新枪的握点
        }

        /// <summary>
        /// 把模型双手吸到当前武器的左右手握点上（没有可用武器就松手）。
        /// 握点只放在 <see cref="WeaponEnemyIKController"/> 子类里：普通敌人武器没有"被握住"这回事，不污染基类。
        /// 复用 <see cref="PlayerMountPoint.SetHandIK"/> 的权重/手肘处理，别在这里自己操作 solver。
        /// </summary>
        private void RefreshHandIK()
        {
            if (!_mountPoint) return;

            Turret turret = ActiveTurret;
            WeaponEnemyIKController weapon = turret && turret.weapon ? turret.weapon as WeaponEnemyIKController : null;
            if (!weapon)
            {
                _mountPoint.ClearHandIK();
                return;
            }

            // 单手持握是合法配置：只要有一个握点就照常吸附（SetHandIK 对 null 的那只会把权重置 0）
            if (!weapon.LHand && !weapon.RHand)
            {
                if (!_warnedNoHandPoints)
                {
                    _warnedNoHandPoints = true;
                    Debug.LogWarning($"[NpcFollower] {name} 的武器 {weapon.name} 左右手握点都没配 ⇒ 手部 IK 没东西可吸", this);
                }
                _mountPoint.ClearHandIK();
                return;
            }

            if (!_mountPoint.HasIK && !_warnedNoFullIK)
            {
                _warnedNoFullIK = true;
                Debug.LogWarning($"[NpcFollower] {name} 的 PlayerMountPoint 没有指定 fullIK ⇒ 武器 {weapon.name} 的握点不会吸到手上", this);
            }

            _mountPoint.SetHandIK(weapon.LHand, weapon.RHand);
        }

        #endregion

        #region 目标

        /// <summary>目标是否还可用（对象没被销毁）</summary>
        private bool HasValidTarget()
        {
            if (m_Target == null) return false;
            // ⚠ 接口引用判不出 Unity 的假 null（对象已销毁、引用还在）⇒ 借组件引用判一次
            return (m_Target as Component) != null;
        }

        /// <summary>取目标：有效就沿用，失效才重选最近玩家（不每帧扫玩家列表）</summary>
        private bool AcquireTarget()
        {
            if (HasValidTarget()) return true;
            m_Target = ActorsManager.NearestPlayer(transform.position);
            return HasValidTarget();
        }

        /// <summary>与目标的水平距离（已减去目标半径；寻路是地面导航，忽略高度差）</summary>
        private float FlatDistanceToTarget()
        {
            Vector3 to = m_Target.Pos - transform.position;
            to.y = 0f;
            return to.magnitude - m_Target.HalfRange;
        }

        #endregion

        #region 炮台 / 事件

        /// <summary>炮塔朝玩家（只在本帧没有战斗目标时由 <see cref="UpdateCombat"/> 调用；交战时单独瞄当前武器那把）</summary>
        protected override bool AimTargrt()
        {
            if (!HasValidTarget()) return false;
            CalculationAimTargrt(m_Target.Pos);
            return false;
        }

        /// <summary>
        /// LateUpdate 应用炮塔旋转：交战时只有当前武器那把在瞄准，其余随本体转。
        /// ⚠ 不能对所有炮塔都调 Aiming —— 没在瞄准的炮塔会被每帧写回 Init 时的世界朝向，看起来像被钉在原地。
        /// </summary>
        protected override void UpdateTurretAiming()
        {
            // NPC 预制体里 PlayerMountPoint 挂在模型根上（SOS_* 实测），直接拿它的 transform 当模型根用
            // ⚠ 借基类的 LateUpdate 钩子跑，别自己再声明 LateUpdate —— 基类的那个是 private，声明同名会被隐藏掉
            ApplyModelAngle();

            if (CombatTarget == null || _activeTurretIndex < 0 || _activeTurretIndex >= turrets.Count)
            {
                base.UpdateTurretAiming();
                return;
            }

            float blendTime = Time.time - m_TimeStartedDetection;
            for (int i = 0; i < turrets.Count; i++)
            {
                if (i == _activeTurretIndex) turrets[i].Aiming(blendTime);
                else turrets[i].Synchro();
            }
        }

        /// <summary>按当前武器把模型根侧身角 lerp 过去（系数与 PlayerWeaponsManager.LateUpdate 一致：deltaTime * 5）</summary>
        private void ApplyModelAngle()
        {
            Transform modelRoot = _mountPoint != null ? _mountPoint.transform : null;
            if (modelRoot == null) return;
            modelRoot.localEulerAngles = new Vector3(0f, Mathf.LerpAngle(modelRoot.localEulerAngles.y, _modelAngle, Time.deltaTime * 5f), 0f);
        }

        /// <summary>受击不改行为：转火/还手由 DetectionModule 的受击路径自己处理，本类不另做</summary>
        protected override void OnDamaged(Collider collider)
        {
        }

        /// <summary>感知回调：索敌目标由 <see cref="UpdateCombat"/> 每帧读 <c>DetectionModule.Target</c>，这里无需处理</summary>
        protected override void OnDetectedTarget()
        {
        }

        /// <summary>同上：目标丢了下一帧 UpdateCombat 自然停火，不用在这里停</summary>
        protected override void OnLostTarget()
        {
        }

        protected override void OnDie()
        {
            SwitchState(AIState.Death);
            _lastCombatTarget = null;
            _firing = false;
            if (m_EnemyController == null) return;   // Start 里因缺控制器停用的情况
            m_EnemyController.StopNav();
            for (int i = 0; i < turrets.Count; i++) m_EnemyController.TryStop(turrets[i].weapon);
        }

        /// <summary>被救起（Furniture_PlayerDown.Operate → Health.Revive → 这里）：从 Death 退回待命，
        /// 下一帧的距离判定会重新决定跟随还是原地待命。</summary>
        private void OnRevive()
        {
            SwitchState(AIState.Stay);
            _lastCombatTarget = null;
            _combatTargetAcquiredTime = Time.time;
            if (_fx != null) _fx.PlayReviveFx();
        }

        #endregion
    }
}
