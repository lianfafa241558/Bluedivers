using System.Collections;
using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.GameContract;
using FPSGame.Game;
using UnityEngine;
using FPSGame.Audio;
using FPSGame.Weapon;
namespace FPSGame.AI
{
    /// <summary>
    /// 冲锋
    /// </summary>
    [AddComponentMenu("单位/_技能/冲锋", 30)]
    public class UnitSkill_Charge : UnitSkill_Base
    {
        public AudioClip cilp;

        [InspectorName("踩踏挂点")]
        [SerializeField]
        private GameObject TramplePoint;

        /// <summary>本次冲锋的 Speed/AngularSpeed 修饰是否还挂着。
        /// <para>▍为什么必须有它：属性修饰是**全局累加**的（<c>final = prime × ΣFactor + ΣExtra</c>），
        /// 而基类只保证"每拍最多 End 一次"，**不保证 Start/End 一一对应**
        /// （中途死亡、被禁用、联机复刻端重放都会破坏配对）。多减一次 = 速度永久少一倍，
        /// 表现就是"单位平时半速，只有开技能时才回到正常速度"。</para></summary>
        private bool m_Active;

        protected override void SkillStart()
        {
            if (m_Active) return;   // 幂等：重复 Start 不再叠 +1
            m_Active = true;

            // ⚠ 基类在调本方法前就已把 nowDurationTime 赋成 Duration，并在**同一拍**里再扣一次 TickTime
            //   ⇒ Duration=1（TickTime=1）时 Start 与 End 落在同一拍，技能实际生效 0 秒
            //   （踩踏挂点开了就关、速度一帧都没变过）。补回一整拍，让 Duration 真的是"生效几拍"。
            if (nowDurationTime > 0) nowDurationTime += TickTime;

            m_Controller.Speed.AddModifier(ModifierType.Factor,1);
            m_Controller.GetAttribute(UnitAttrType.AngularSpeed).AddModifier(ModifierType.Factor, -1);
            Vector3 pos = m_Controller.CenterPos;
            _ = AudioSvc.PlaySound(new(cilp, pos, 40, AudioGroups.Enemy, 1));

            // 冲锋期间激活踩踏挂点
            SetTramplePoint(true);
        }
        protected override void SkillEnd()
        {
            if (!m_Active) return;  // 幂等：没挂上去就不许减（否则这一笔 -1 永远留在属性上）
            m_Active = false;

            m_Controller.Speed.AddModifier(ModifierType.Factor, -1);
            m_Controller.GetAttribute(UnitAttrType.AngularSpeed).AddModifier(ModifierType.Factor, 1);

            SetTramplePoint(false);
        }

        protected override void OnDeath()
        {
            base.OnDeath();
            // 冲锋中阵亡必须把修饰还回去（基类死后再也不 Tick，SkillEnd 永远不会被调）
            // ⚠ 别在这里只关挂点：那样 +1 会跟着属性一起进池/进复刻，单位从此一直超速
            SkillEnd();
        }

        /// <summary>启用/停用踩踏挂点；启用时先下发伤害来源(自身)</summary>
        void SetTramplePoint(bool active)
        {
            if (!TramplePoint) return;
            if (active && TramplePoint.TryGetComponent(out IVfxEffect vfx))
            {
                vfx.SetOrigin(m_Controller.gameObject, null, null, m_Controller.CenterPos);
            }
            TramplePoint.SetActive(active);
        }
    }
}