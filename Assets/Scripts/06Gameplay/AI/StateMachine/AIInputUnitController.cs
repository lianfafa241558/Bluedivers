using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.Attributes;
using FPSGame.Game;
using FPSGame.Weapon;
using UnityEngine;

namespace FPSGame.AI
{

    /// <summary>
    /// 属于外挂组件，其他人不引用。
    /// 泛型状态机基类的"带炮台"扩展：在 AIInputBaseController<T> 基础上增加 turrets 炮台瞄准能力。
    /// 状态机框架（AiStateHook/SwitchState/InvokeCurrentState）继承自 AIInputBaseController<T>。
    /// </summary>
    public abstract class AIInputUnitController<T> : AIInputBaseController<T> where T : System.Enum
    {
        [InspectorName("炮台")]
        [SerializeField]
        protected List<Turret> turrets = new();

        /// <summary>共CD剩余秒数（炮台列表共用）</summary>
        private float _sharedCooldownRemain;
        /// <summary>共CD发起者：只有它自己不受共CD限制</summary>
        private WeaponEnemyController _sharedCooldownSource;

        protected override void Start()
        {
            base.Start();
            for (int i = 0; i < turrets.Count; i++)
            {
                turrets[i].Init(transform);
                //把本单位的共CD闸门注入给炮台武器
                WeaponEnemyController weapon = turrets[i].weapon;
                if (weapon) weapon.BindSharedCooldown(IsSharedCooldownBlocked, AddSharedCooldown);
            }
        }


        void LateUpdate()
        {
            TickSharedCooldown();
            UpdateTurretAiming();
        }

        /// <summary>逐帧扣减共CD</summary>
        private void TickSharedCooldown()
        {
            if (_sharedCooldownRemain <= 0f) return;
            _sharedCooldownRemain -= Time.deltaTime;
            if (_sharedCooldownRemain > 0f) return;
            _sharedCooldownRemain = 0f;
            _sharedCooldownSource = null;
        }

        /// <summary>共CD闸门：共CD中且发起者不是本武器 ⇒ 挡下</summary>
        private bool IsSharedCooldownBlocked(WeaponEnemyController weapon)
        {
            return _sharedCooldownRemain > 0f && _sharedCooldownSource != weapon;
        }

        /// <summary>计入共CD：取较大值不累加（否则小口径连射会把大炮CD刷上天）</summary>
        private void AddSharedCooldown(float seconds, WeaponEnemyController weapon)
        {
            if (seconds <= 0f) return;
            if (seconds > _sharedCooldownRemain) _sharedCooldownRemain = seconds;
            _sharedCooldownSource = weapon;
        }


        /// <summary>炮台锁头(LateUpdate)</summary>
        protected virtual void UpdateTurretAiming()
        {
            float blendTime = Time.time - m_TimeStartedDetection;
            for (int i = 0; i < turrets.Count; i++)
            {
                turrets[i].Aiming(blendTime);
            }
        }

        protected abstract bool AimTargrt();

        /// <summary> 设置锁定目标</summary>
        protected void CalculationAimTargrt(Vector3 targetPos)
        {
            for (int i = 0; i < turrets.Count; i++)
            {
                turrets[i].Look(targetPos);
            }
        }

#if UNITY_EDITOR
        /// <summary>
        /// 绘制炮塔限制角度与朝向（仅编辑器，选中时显示）
        /// </summary>
        protected virtual void OnDrawGizmosSelected()
        {
            for (int i = 0; i < turrets.Count; i++)
            {
                Turret t = turrets[i];
                if (!t) continue;
                t.DrawGizmosSelected();
            }
        }
#endif

    }
}
