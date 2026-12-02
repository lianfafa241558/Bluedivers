using System.Collections.Generic;
using FPSGame.Game;
using FPSGame.GameContract;
using FPSGame.Weapon;
using PEMaths;
using UnityEngine;

namespace FPSGame.AI
{
    /// <summary>
    /// 跟随玩家的 NPC 状态机（地面寻路），框架与写法参照 <see cref="EnemyMobile"/>，但只保留"跟着人走"一件事。
    /// <para>▍状态表：Follow 追向玩家（进入时写速度差量修饰、退出取反移除）/ Stay 原地待命（进入时 StopNav）/ Death 死亡后冻结。</para>
    /// <para>▍滞回：与玩家水平距离 &lt;= 停止距离就停下，&gt;= 重新起步距离才再追，避免玩家轻微挪动就反复起步刹车。</para>
    /// <para>▍目标：<see cref="ActorsManager.NearestPlayer"/>（多端都取"最近玩家"⇒ 两端结果一致），只在目标被销毁后才重选。</para>
    /// <para>⚠ 预制体要求：Actor + <see cref="EnemyController"/>（含 NavMeshAgent）；Actor.Type 别配成 Enemy，
    /// 否则会进 <see cref="ActorsManager.Enemys"/> 被当成敌人统计、还会被 <see cref="AiLod"/> 降频。</para>
    /// <para>⚠ 联机：<see cref="EnemyController.SetNavDestination"/> 在成员端会被 RemoteDrivenMovement 直接作废
    /// （移动以房主为准）⇒ NPC 要跨端同步得另走 09 的场景桥（同 <c>NPCWalk</c> 的做法）。</para>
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
        [InspectorName("当前状态(运行时)")]
        private AIState _showState;

        /// <summary>同物体上的敌人控制器：本状态机要用的寻路 / 速度接口都在它上面</summary>
        private EnemyController m_EnemyController;

        /// <summary>跟随目标（最近的玩家）</summary>
        private IActor m_Target;

        /// <summary>速度差量修饰（EnterFollow 计算、ExitFollow 取反移除）</summary>
        private PEInt _speedScale;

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
                    onUpdate = StayBehavior,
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

        /// <summary>Follow：每帧下发玩家位置（SetNavDestination 内部有去重/节流），炮塔朝玩家</summary>
        private void FollowBehavior()
        {
            if (!AcquireTarget()) return;
            m_EnemyController.SetNavDestination(m_Target.Pos);
            AimTargrt();
        }

        /// <summary>Stay：不移动；开启"待命时看向玩家"时只转炮塔</summary>
        private void StayBehavior()
        {
            if (!_lookAtTargetInStay) return;
            AimTargrt();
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
            InvokeCurrentState();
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

        /// <summary>炮塔朝玩家；NPC 不开火，恒返回 false</summary>
        protected override bool AimTargrt()
        {
            if (!HasValidTarget()) return false;
            CalculationAimTargrt(m_Target.Pos);
            return false;
        }

        /// <summary>受击不改行为：跟随型 NPC 不还手也不逃跑（要改请另拆状态）</summary>
        protected override void OnDamaged(Collider collider)
        {
        }

        /// <summary>跟随由"与玩家的距离"驱动，不依赖 DetectionModule；挂了侦测模块也不改跟随</summary>
        protected override void OnDetectedTarget()
        {
        }

        /// <summary>同上：丢失感知目标不影响跟随</summary>
        protected override void OnLostTarget()
        {
        }

        protected override void OnDie()
        {
            SwitchState(AIState.Death);
            if (m_EnemyController == null) return;   // Start 里因缺控制器停用的情况
            m_EnemyController.StopNav();
            for (int i = 0; i < turrets.Count; i++) m_EnemyController.TryStop(turrets[i].weapon);
        }

        #endregion
    }
}
