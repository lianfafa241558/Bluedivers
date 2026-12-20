
using System;
using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.Attributes;
using FPSGame.GameContract;
using UnityEngine;
using FPSGame.Utils;

namespace FPSGame.Weapon
{
    /// <summary>
    /// 敌人武器的瞄准与开火逻辑。
    /// </summary>
    [AddComponentMenu("武器/敌人武器控制")]
    public class WeaponEnemyController : WeaponController
    {
        [InspectorName("常驻显示射线")]
        [SerializeField]
        private bool allowShowGizmos;

        [InspectorName("共CD(秒)")]
        [Tooltip("本武器开火后，同一 AI 单位内其他武器要等待的秒数；0=不产生共CD")]
        [SerializeField]
        private float sharedCooldown;

        /// <summary>释放限流闸门（由同物体的 WeaponReleaseLimit 组件注入；未注入恒 true = 不限流）</summary>
        private Func<bool> _releaseLimitCheck = AlwaysPass;

        /// <summary>真实开火时占用限流名额（由 WeaponReleaseLimit 组件注入；未注入为空操作）</summary>
        private Action _releaseLimitTake;

        private static bool AlwaysPass() => true;

        /// <summary>注入释放限流（传 null 即解除限流）：未挂 WeaponReleaseLimit 组件就永不注入</summary>
        public void BindReleaseLimit(Func<bool> canRelease, Action takeSlot)
        {
            _releaseLimitCheck = canRelease ?? AlwaysPass;
            _releaseLimitTake = takeSlot;
        }

        /// <summary>共CD是否在生效中（由所属 AI 单位注入；发起开火的武器自己不算被挡）</summary>
        private Func<WeaponEnemyController, bool> _isSharedCooldownBlocked;

        /// <summary>写入共CD（由所属 AI 单位注入；本武器开火成功时调用）</summary>
        private Action<float, WeaponEnemyController> _addSharedCooldown;

        /// <summary>
        /// 注入共CD的查询/写入接口。不注入即无共CD（武器自己不去找 AI 单位，避免多一条取路径）。
        /// </summary>
        public void BindSharedCooldown(Func<WeaponEnemyController, bool> isBlocked, Action<float, WeaponEnemyController> addSharedCooldown)
        {
            _isSharedCooldownBlocked = isBlocked;
            _addSharedCooldown = addSharedCooldown;
        }

        /// <summary>本单位其他武器正在共CD中</summary>
        public bool InSharedCooldown => _isSharedCooldownBlocked != null && _isSharedCooldownBlocked(this);

        public override void LogicTick()
        {
            base.LogicTick();

            //子弹用尽自杀
            if (!InfiniteAmmo && !InfiniteMagazine &&
                Ammo.CurrValue+Magazine.CurrValue<=0 &&
                HasFlag(WeaponFlag.AutoDeath))
            {
                ShowWeapon(false);

                // ⚠ 有的武器挂点根本不在有血的对象下面：治疗无人机 Healdrone_Normal/Fire 的根节点就没有
                //   Health（Healdrone_Laser 的 WeaponFlag 还配成了 -1 = 全标志）。以前这里直接 NRE，
                //   而 ShowWeapon(false) 只关 WeaponRoot、逻辑帧照跑 ⇒ 每帧刷一条异常。
                //   没有可杀的对象就停火收工，不写别的兜底链（规范 §5）；数据上该给无人机配 Ammo=-1 或去掉 AutoDeath。
                var health = GetComponentInParent<IHealth>();
                if (health == null)
                {
                    Debug.LogWarning($"[武器] {name} 子弹打光要触发 AutoDeath，但父级没有 IHealth ⇒ 只停火（请检查预制体）", this);
                    enabled = false;
                    return;
                }

                health.Kill();
            }
        }



        public bool InAttackState()
        {
            //在蓄力/激光/射击
            if (InCharging||InLasering||InShoots) return true;
            //子弹还没打光
            return(!InAutoReload && CanShoot);
        }

        /// <summary>
        /// 输入射击命令
        /// </summary>
        public override bool HandleShootInputs(bool inputDown, bool inputHeld, bool inputUp)
        {
            // 共CD：同单位其他武器刚开过火，共CD内不接开火输入（松手照常放行，否则连射停不下来）
            if (!inputUp && InSharedCooldown) return false;
            // 释放限流：同键武器窗口内名额耗尽时不接新的开火输入（松手照常放行，否则蓄力/激光收不了尾）
            if (!inputUp && !CanPassReleaseLimit()) return false;
            if (!AllowShoot && !inputUp) return false;
            var muzzle = GetMuzzle(0);
            if ((!muzzle || !muzzle.gameObject.activeInHierarchy) && !inputUp) return false;
            return base.HandleShootInputs(inputDown, inputHeld, inputUp);
           
        }
        /// <summary>
        /// 输入射击命令(不关心结果)
        /// </summary>
        public void ShootInputs(bool inputDown, bool inputHeld, bool inputUp)
        {
            HandleShootInputs(inputDown, inputHeld, inputUp);
        }


        protected override bool TryShoot()
        {
            // 共CD：凡走 TryShoot 的开火路径（含锁定射击）都在这里挡一道
            if (InSharedCooldown) return false;
            // 释放限流：同键武器窗口内名额耗尽则不开火（不扣弹、不进冷却）
            if (!CanPassReleaseLimit()) return false;
            if (!AllowShoot) return false;

            if (InfiniteMagazine)
            {
                HandleShoot();
                ResetInterval();
            }
            else if (Magazine.CurrValue >= ShootCost)
            {
                HandleShoot();
                UseMagazine(ShootCost);
                ResetInterval();
            }
            else
            {
                return false;
            }

            return true;
        }

        /// <summary>蓄力起手就计入共CD（放枪时 HandleShoot 还会再计一次）</summary>
        protected override bool TryBeginCharge()
        {
            if (!CanPassReleaseLimit()) return false;
            if (!base.TryBeginCharge()) return false;
            _addSharedCooldown?.Invoke(sharedCooldown, this);
            return true;
        }

        /// <summary>真实开火（含蓄力释放/激光起手都汇到这里）：占限流名额并计入共CD</summary>
        protected override void HandleShoot()
        {
            // 释放限流兜底：绕过 TryShoot 直接进 HandleShoot 的路径（蓄力释放/激光起手）也在这里挡；
            // 过热时基类直接返回、不会真正开火，不占名额
            if (!IsOverheated)
            {
                if (!CanPassReleaseLimit()) return;
                TakeReleaseLimit();
            }
            base.HandleShoot();
            _addSharedCooldown?.Invoke(sharedCooldown, this);
        }

        /// <summary>限流窗口内还放得下本次释放</summary>
        private bool CanPassReleaseLimit()
        {
            return _releaseLimitCheck();
        }

        /// <summary>占掉本次限流名额（本次已经确定要释放了）</summary>
        private void TakeReleaseLimit()
        {
            _releaseLimitTake?.Invoke();
        }


        private void OnDrawGizmos()
        {
            if (allowShowGizmos) DrawGizmos();
        }


        private void OnDrawGizmosSelected()
        {
            if (!allowShowGizmos) DrawGizmos();
        }


        private void DrawGizmos()
        {
            // 编辑器下可能未配置伤害数据
            if (Damages == null || Damages.Count == 0) return;

            // 收集发射点位：齐射武器遍历齐射点位，否则遍历单点点位
            var muzzles = new List<Transform>();
            if (UseManyMuzzle && WeaponManyMuzzles.IsValid() && WeaponManyMuzzles.Count > 0)
            {
                muzzles.AddRange(WeaponManyMuzzles);
            }
            else
            {
                if (WeaponMuzzle.IsValid()) muzzles.Add(WeaponMuzzle);
                if (WeaponMuzzle2.IsValid()) muzzles.Add(WeaponMuzzle2);
            }
            if (muzzles.Count == 0) return;

            for (int i = 0; i < muzzles.Count; ++i) DrawBallistic(muzzles[i]);

            void DrawBallistic(Transform muzzle)
            {
                Gizmos.color = Color.cyan;

                Vector3 pos = muzzle.position;
                Vector3 muzzleVelocity = muzzle.forward * CurrentSpeed;
                Vector3 inheriteVelocity = CurrentDamgeData.InheritWeaponSpeed ? MuzzleWorldVelocity : Vector3.zero;
                Vector3 velocity = muzzleVelocity;
                float gravity = CurrentGravity;
                float totalRange = CurrentWeaponRange;
                const float stepTime = 0.02f;
                float elapsedDistance = 0f;
                Vector3 lastPos = pos;

                while (elapsedDistance < totalRange)
                {
                    Vector3 moveDelta = (velocity + inheriteVelocity) * stepTime;
                    pos += moveDelta;
                    velocity += Vector3.down * gravity * stepTime;
                    elapsedDistance += moveDelta.magnitude;

                    Gizmos.DrawLine(lastPos, pos);
                    lastPos = pos;
                }

                if (Damages[0].GetDamageOuterRadius(1) > 0)
                    Gizmos.DrawWireSphere(pos, Damages[0].GetDamageOuterRadius(1).RawFloat);
            }
        }

#if UNITY_EDITOR


        [ContextMenu("测试")]
        private void _Copy()
        {
            string jsonStr = JsonUtility.ToJson(GetComponent<WeaponController>());
            JsonUtility.FromJsonOverwrite(jsonStr, this);
        }
        /*
        [ContextMenu("射击")]
        private void _Shoot() {
            HandleShootInputs(true, false, false, true);
        }*/
#endif

    }
}
