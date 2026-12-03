using FPSGame.Core;
using FPSGame.GameContract;
using FPSGame.Game;
using UnityEngine;
using FPSGame.Utils;
using FPSGame.Weapon;

namespace FPSGame.Gameplay
{
    /// <summary>
    /// 一个持续的效果，例如地面的火焰、毒气等。它会在一定时间内持续对进入范围的对象造成影响。
    /// 持续时间由另一个组件控制，例如LimitedLife组件。这个类主要用于处理持续效果的逻辑，例如检测进入范围的对象并应用效果。
    /// </summary>
    [AddComponentMenu("持续效果/基础持续效果")]
    public class SustainedEffect : MonoBehaviour, IVfxEffect
    {
        const QueryTriggerInteraction k_TriggerInteraction = QueryTriggerInteraction.Collide;
        


        [Header("通用")]
        [InspectorName("伤害中心锚点")]
        [SerializeField]
        protected Transform DamageAnchor;
        [InspectorName("伤害间隔(秒)")]
        [SerializeField]
        private float TickInterval = 0.5f;

        [SerializeField]
        private bool UseDiffScale = false;

        [SerializeField]
        protected SustainedDamageData DamageData;


        /// <summary>伤害来源</summary>
        public GameObject Origin { get;private set; }

        //LimitedLife m_limitedLife;
        float m_NextTickTime;

        protected virtual void OnEnable()
        {
            //m_limitedLife = GetComponent<LimitedLife>();
            m_NextTickTime = Time.time;
        }

        void Update()
        {
            TryTick();
        }


        void TryTick()
        {
            // 持续时间由LimitedLife控制，没有则一直持续
            //if (m_limitedLife && !m_limitedLife.IsAlive()) return;
            if (Time.time < m_NextTickTime) return;
            m_NextTickTime = Time.time + TickInterval;
            if (!DamageData.IsValid()) return;
            if (!DamageAnchor.gameObject.activeInHierarchy) return;
            // 挂在**子弹身上**的持续效果（如喷雾）：它不经 PlayImpactFx 创建 ⇒ 没人调 SetOrigin，
            // 起源会一直是 null（友伤/击杀归属全丢）。这里退一步从子弹的 Owner 取。
            if (Origin == null && TryGetComponent(out ProjectileBase projectile)) Origin = projectile.Owner;
            ApplyEffect();
        }

        /// <summary>
        /// 对范围内所有目标施加一次效果。默认实现为范围爆炸伤害(不产生直击伤害)；
        /// 子类可重写以自定义结算方式(如踩踏的动能伤害)。
        /// </summary>
        protected virtual void ApplyEffect()
        {
            FpsHelper.Hit(new ProjectileHitData
            {
                pos = DamageAnchor ? DamageAnchor.position : transform.position,
                normal = Vector3.up,
                collider = null,//不产生直击伤害，仅范围伤害
                data = DamageData,
                chargeScale = 1,
                origin = Origin,
                self = gameObject,
                sfxRange = DamageData.SoundRadius,
                weapon = null,
                useDiffScale = UseDiffScale,
                IgnoreSelf = false,
                // ★ 本端本地生成的持续效果：非权威端只对玩家/盟友落地，否则毒烟/火焰每跳两端各结算一次
                localEffectDamage = true,
                isSustainedEffect = true,
            });
        }

        protected virtual void OnDrawGizmos()
        {
            if (!DamageAnchor) return;
            Gizmos.color = Color.yellow;
            if (DamageData.IsValid())
            {
                Gizmos.DrawWireSphere(DamageAnchor.position, DamageData.GetDamageOuterRadius(1).RawFloat);
            }
            Gizmos.color = Color.red;
            if (DamageData.IsValid())
            {
                Gizmos.DrawWireSphere(DamageAnchor.position, DamageData.GetDamageInnerRadius(1).RawFloat);
            }
        }

        public void SetOrigin(GameObject origin, GameObject _, Collider _2, Vector3 _3)
        {
            Origin = origin;
        }
    }
}
