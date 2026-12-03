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
            if (_mountPoint && !_mountPoint.HasIK)
            {
                Debug.LogWarning($"[NpcFollower] {name} 的 PlayerMountPoint 没有指定 fullIK ⇒ 武器握点不会吸到手上", this);
            }

            SwitchState(AIState.Stay);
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

        /// <summary>Follow：每帧下发玩家位置（SetNavDestination 内部有去重/节流）；瞄准与开火统一在 UpdateCombat</summary>
        private void FollowBehavior()
        {
            if (!AcquireTarget()) return;
            m_EnemyController.SetNavDestination(m_Target.Pos);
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
                    StopFiring();
                    return;
                }

                turret.Look(aimPos);
                UpdateWeaponFire(turret, aimPos, target);
                return;
            }

            // 目标没了 ⇒ 补一次 inputUp
            _lastCombatTarget = null;
            StopFiring();

            // 无敌人：沿用旧行为——跟随时炮塔朝玩家，待命时按开关决定
            if (AiState == AIState.Follow || _lookAtTargetInStay)
            {
                if (AcquireTarget()) AimTargrt();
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
            if (weapon) _mountPoint.SetHandIK(weapon.LHand, weapon.RHand);
            else _mountPoint.ClearHandIK();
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

        #endregion
    }
}
