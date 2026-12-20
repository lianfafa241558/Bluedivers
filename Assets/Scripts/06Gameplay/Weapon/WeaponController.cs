using System;
using System.Collections.Generic;
using System.Linq;
using FPSGame.Core;
using FPSGame.Core.Interface;
using FPSGame.Attributes;
using FPSGame.GameContract;
using PEMaths;

using UnityEngine;
using UnityEngine.Events;
using FPSGame.Utils;
using FPSGame.Gameplay;
// 原有一行 `using static UnityEngine.Rendering.DebugUI;` 是废弃 using（全文件 0 处使用），已删
// （DebugUI 属 Unity.RenderPipelines.Core 程序集，留着会把 06_Gameplay 拖上不必要的包依赖）
namespace FPSGame.Weapon
{
    using Attr = WeaponAttrType;

    public enum WeaponShootType
    {
        /// <summary>半自动</summary>
        [InspectorName("半自动")]
        Manual,
        /// <summary>全自动</summary>
        [InspectorName("全自动")]
        Automatic,
        /// <summary>充能</summary>
        [InspectorName("充能")]
        Charge,
        /// <summary>激光</summary>
        [InspectorName("激光")]
        Laser,
        /// <summary>锁定</summary>
        [InspectorName("锁定")]
        Lock,
    }

    [Flags]//flag不可以定义为0的，会和1<<0冲突
    public enum WeaponFlag
    {
        /// <summary>自动换弹</summary>
        [InspectorName("自动换弹")]
        AutomaticReload = 1 << 0,
        /// <summary>禁止手动换弹</summary>
        [InspectorName("禁止手动换弹")]
        NoManualReload = 1 << 1,
        /// <summary>子弹耗尽死亡/丢弃</summary>
        [InspectorName("子弹耗尽死亡/丢弃")]
        AutoDeath = 1 << 2,
        /// <summary>强制连射：开火后松手不停，直到弹匣打空(无限弹匣则一直打)</summary>
        [InspectorName("强制连射(打空弹匣才停)")]
        ForceShoot = 1 << 3,
        /// <summary>允许锁定重定向：锁满后每个节拍把最远的一层挪到最靠近屏幕中心的目标（没有它则是锁上就不改）</summary>
        [InspectorName("允许锁定重定向")]
        Relock = 1 << 4,
        /// <summary>满层自动射击：蓄力满 / 锁定层满时自动放枪，不用再松手（原 AutomaticReleaseOnCharged 字段并入此标旗）</summary>
        [InspectorName("满层自动射击")]
        AutoFireOnFull = 1 << 5,
    }

    public abstract partial class WeaponController : WeaponReloadController
    {
        /// <summary>锁定/解除锁定一个敌人时</summary>
        public UnityAction<IActor, bool> OnLockUpdate;
        /// <summary>充能百分比变化时</summary>
        public UnityAction<float> OnChargeRatioUpdate;
        /// <summary>需要更新ui</summary>
        public UnityAction OnUIUpdate;


        //public event UnityAction OnHit;
        public event UnityAction<bool> OnCharget;

        public event UnityAction<bool> OnLock;


        /*
        [ContextMenu("转移参数")]
        void SetPara()
        {
            TrySet(WeaponAttrType.Ammo, ClipSize);
            TrySet(WeaponAttrType.Magazine, MaxAmmo);
            TrySet(WeaponAttrType.ShootInterval, DelayBetweenShots);
            TrySet(WeaponAttrType.Catapult, 0);
            if(BulletsPerShot!=1) TrySet(WeaponAttrType.BulletsPerShot, BulletsPerShot);
            TrySet(WeaponAttrType.BulletsSpreadAngle, BulletSpreadAngle);
            if (!WeaponFlag.HasFlag(WeaponFlag.NoManualReload))
            {
                TrySet(WeaponAttrType.ReloadTime, AmmoReloadDelay);
            }
            
            if (WeaponFlag.HasFlag(WeaponFlag.AutomaticReload))
            {
                TrySet(WeaponAttrType.AutoReloadTime, AmmoReloadDelay);
                TrySet(WeaponAttrType.AutoReloadSpeed, AmmoReloadRate);
            }

            switch (ShootType)
            {
                case WeaponShootType.Manual:
                    break;
                case WeaponShootType.Automatic:
                    break;
                case WeaponShootType.Charge:
                    TrySet(WeaponAttrType.ChargeLowestStage, ChargeLowestStage);
                    TrySet(WeaponAttrType.ChargeHigheststage, Chargestage);
                    TrySet(WeaponAttrType.ChargeAmmoOnLowest, AmmoUsedOnStartCharge);
                    TrySet(WeaponAttrType.ChargeAmmoOnHighest, AmmoUsageRateWhileCharging);
                    TrySet(WeaponAttrType.ChargeDuration, MaxChargeDuration);
                    break;
                case WeaponShootType.Laser:
                    TrySet(WeaponAttrType.LaserWaitTime, WaitTime);
                    break;
                case WeaponShootType.Lock:

                    TrySet(WeaponAttrType.LockDistance, LockDistance);
                    TrySet(WeaponAttrType.LockRange, LockRange);
                    TrySet(WeaponAttrType.LockLayers, LockLayers);
                    TrySet(WeaponAttrType.LockPerCount, ActorMaxLockCount);
                    TrySet(WeaponAttrType.LockInterval, LockInterval);
                    break;
            }
            
           

            void TrySet(WeaponAttrType type,float value)
            {
                if (value == 0) return;
                cfg.SetPara(type, value);
            }
        }
        */

        #region 参数
        [Foldout("武器参数", true)]

        [InspectorName("射击类型")]
        public WeaponShootType ShootType;
        [InspectorName("武器标旗")]
        public WeaponFlag WeaponFlag;

        [Space]
        /// <summary>锁定形状</summary>
        [InspectorName("锁定形状")]
        [Compare("ShootType", (int)WeaponShootType.Lock, CompareOperate.Equal)]
        public ShapeType Lockshape = ShapeType.Circle;

        #endregion


        #region 特效

        [Foldout("特效和动画", true)]

        [InspectorName("换弹音效")]
        public AudioClip ReloadSfx;

        [InspectorName("切换此武器的音效")]
        public AudioClip ChangeWeaponSfx;
        [InspectorName("蓄力特效")]
        [Compare( "ShootType", (int)WeaponShootType.Charge, CompareOperate.Equal)]
        public ChargeView ChargeVfx;

        /// <summary>
        /// 目前仅返回装弹的trigger OnReload 和激光/连射/蓄力状态的bool IsActive
        /// </summary>
        [Space]
        [InspectorName("武器动画")]
        [Tooltip("目前仅返回装弹的trigger OnReload 和激光/连射/蓄力状态的bool IsActive")]
        public Animator WeaponAnimator;


        protected enum AttackEnum
        {
            Normal,
            Special1,
            Special2,
            Special3,
            None,
        };

        [Foldout("特效和动画")]
        [SerializeField]
        [InspectorName("射击时(单位)播放的动画类型")]
        private AttackEnum animNameType;


        public int AnimName => animNameType switch {
            AttackEnum.Special1 => Constants.k_AnimSpecialAttack1Parameter,
            AttackEnum.Special2 => Constants.k_AnimSpecialAttack2Parameter,
            AttackEnum.Special3 => Constants.k_AnimSpecialAttack3Parameter,
            //AttackEnum.Normal => Constants.k_AnimAttackParameter,
            _ => Constants.k_AnimAttackParameter,
        };

        #endregion

        #region 其他属性


        ///<summary>正在瞄准</summary>
        protected bool m_InAiming { get; set; }

        ///<summary>正在连射</summary>
        public bool InShoots { get; private set; }

        ///<summary>正在发射激光</summary>
        public bool InLasering { get; private set; }

        ///<summary>正在蓄力</summary>
        public bool InCharging { get; private set; }

        ///<summary>正在锁定</summary>
        public bool InLock { get; private set; }
        /// <summary>正在散热/自动换弹</summary>
        public bool InCooling { get; private set; }

        public bool IsWeaponActive { get; private set; }



        /// <summary>上次隐藏此武器的时间</summary>
        protected float m_LastTimeHide;

        /// <summary>每次锁定的目标</summary>
        public List<IActor> WeaponLockTarget { get; private set; } = new();

        protected ChargeView m_ChargeVfx;

        #endregion

        #region 武器属性
        /// <summary>自动装弹延迟</summary>
        public GameCurrentAttribute AutoReloadTime;

        /// <summary>蓄力时间</summary>
        public GameCurrentAttribute ChargeDuration;

        /// <summary>锁定冷却</summary>
        public GameCurrentAttribute LockInterval;
        #endregion
        #region 帮助属性

        /// <summary>正在自动恢复子弹</summary>
        public bool InAutoReload => WeaponFlag.HasFlag(WeaponFlag.AutomaticReload) && AutoReloadTime.ScaleValue >= 1;

        /// <summary> 子弹剩余百分比</summary></summary>
        public PEInt CurrentTotalAmmoRatio
        {
            get
            {
                if (InfiniteAmmo || InfiniteMagazine) return 1;
                if (Ammo.FinalValue == 0 && Magazine.FinalValue == 0) return 0;
                return CurrentTotalAmmo / TotalAmmo;
            }
        }
        /// <summary>子弹总量</summary>
        public PEInt TotalAmmo => PEMath.Max(Ammo.FinalValue, 0) + PEMath.Max(Magazine.FinalValue, 0);

        /// <summary>剩余子弹总量</summary>
        public PEInt CurrentTotalAmmo => PEMath.Max(Ammo.CurrValue, 0) + PEMath.Max(Magazine.CurrValue, 0);

        /// <summary>当前蓄力比例(离散值)(0-1但按阶段取值)</summary></summary>
        public override PEInt WeaponChargeScale_D=> new(AttrFinal(Attr.ChargeHigheststage) == default ? 1 : (ChargeDuration?.StageScale.RawFloat??1));

        /// <summary>射击消耗：蓄力武器改用**最低段蓄力**的弹药量当门槛（真正的扣除在 <see cref="TryReleaseCharge"/> 里按段数插值）。
        /// <para>⚠ 原来是在 <see cref="TryBeginCharge"/> 里直接给 ShootCost 字段赋值 —— 那样它只认 ChargeAmmoOnLowest，
        /// 而"射击消耗"属性在蓄力枪上就永远读不到（现在两者各归其位）。</para></summary>
        public override int ShootCost => ShootType == WeaponShootType.Charge
            ? AttrFinal(Attr.ChargeAmmoOnLowest).RawInt
            : base.ShootCost;

        #endregion
        #region 生命周期

        public override void LogicInit()
        {
            base.LogicInit();

            if (HasFlag(WeaponFlag.AutomaticReload)&&!TrySet(Attr.AutoReloadTime, out AutoReloadTime,true)) Debug.LogError(gameObject + "没有设置自动装弹时间", gameObject);

            switch (ShootType)
            {
                case WeaponShootType.Laser:
                    OnBulletShoot += GetLaserBullet;
                    break;
                case WeaponShootType.Charge:
                    OnBulletShoot += GetChargeBullet;
                    OnChargeRatioUpdate?.Invoke(0);
                    if (!TrySet(Attr.ChargeDuration, out ChargeDuration)) Debug.LogError(gameObject + "没有设置蓄力时间", gameObject);
                    //ShootCost = Get(Attr.ChargeAmmoOnLowest).RawInt;//重置为最低消耗
                    break;
                case WeaponShootType.Lock:
                    WeaponLockTarget.Clear();
                    OnBulletShoot += GetLockBullet;
                    if (!TrySet(Attr.LockInterval, out LockInterval)) Debug.LogError(gameObject + "没有设置锁定冷却");
                    break;
            }

            OnUIUpdate?.Invoke();
        }

        public override void LogicTick()
        {
            base.LogicTick();

            // 弹匣残余不足以完成下一次射击时自动换弹：
            // 齐射武器(UseManyMuzzle，每次消耗=发射点位数量)在弹匣残余 < 单次消耗时，
            // CanShoot=false 无法开火，而 UseMagazine 只在打空(<=0)时才触发换弹，
            // 导致"残余不足"状态永远卡死(既不射击也不换弹)。这里兜底触发手动换弹。
            // 排除：换弹中、自动恢复类武器(AutomaticReload)、无限弹匣、无后备弹。
            if (!IsReloading && !HasFlag(WeaponFlag.AutomaticReload) && !InfiniteMagazine
                && Magazine.CurrValue > 0 && Magazine.CurrValue < ShootCost
                && (InfiniteAmmo || Ammo.CurrValue > 0))
            {
                TryManualReload();
            }

            UpdateAmmo();
            switch (ShootType)
            {
                case WeaponShootType.Charge:
                    UpdateCharge();//防止鼠标切出屏幕打断
                    break;
                case WeaponShootType.Laser:
                    UpdateLaser();//防止鼠标切出屏幕打断
                    break;
                case WeaponShootType.Lock:
                    UpdateLock();//防止鼠标切出屏幕打断
                    break;
            }
        }

        public override void LogicUnInit()
        {
            switch (ShootType)
            {
                case WeaponShootType.Laser:
                    OnBulletShoot -= GetLaserBullet;
                    break;
                case WeaponShootType.Charge:
                    OnBulletShoot -= GetChargeBullet;
                    break;
                case WeaponShootType.Lock:
                    OnBulletShoot -= GetLockBullet;
                    break;
            }
            base.LogicUnInit();
        }

        #endregion

        #region 换弹

        /// <summary>
        /// 完成换弹
        /// </summary>
        protected override void ReloadEnd()
        {
            base.ReloadEnd();
            OnUIUpdate?.Invoke();
        }


        protected override void ReloadStart()
        {
            base.ReloadStart();
            InShoots = false;
            PlaySFX(ReloadSfx);
            SetTrigger(Constants.k_AnimOnReloadParameter, true);
            //换弹重置攻击触发器
            if (animNameType != AttackEnum.None) SetTrigger(AnimName, false);
            OnUIUpdate?.Invoke();
        }

        /// <summary>
        /// 尝试手动换弹
        /// </summary>
        public override void TryManualReload()
        {
            //禁止自动装弹的武器无法换弹
            if (WeaponFlag.HasFlag(WeaponFlag.NoManualReload)) return;
            base.TryManualReload();
        }

        void UpdateAmmo()
        {

            if (HasFlag(WeaponFlag.AutomaticReload)) AutoReloadTime.CurrValue += TickTime;
            var speed = AttrFinal(Attr.AutoReloadSpeed);
            //自动恢复子弹
            if (InAutoReload && Magazine.ScaleValue < 1 &&
                (AutoReloadTime.FinalValue ==0|| (!InCharging && !InLock && !InLasering)))
            {
                if (Ammo.CurrValue > 0 || InfiniteAmmo) {
                    if (speed > 99)
                    {
                        // 立即装填
                        ReloadEnd();
                    }
                    else
                    {
                        // 随着时间的推移重新装填武器
                        Magazine.CurrValue += speed * TickTime;
                        Ammo.CurrValue -= speed * TickTime;
                    }
                }
                InCooling = true;
            }
            else
            {
                InCooling = false;
            }


        }

        /// <summary>
        /// 重置射击间隔等属性
        /// </summary>
        protected override void ResetInterval()
        {
            base.ResetInterval();
            if(HasFlag(WeaponFlag.AutomaticReload)) AutoReloadTime.CurrValue = 0;
        }

        #endregion

        #region 蓄力

        //还没做好左右切换
        /// <summary>
        /// 尝试开始蓄力武器蓄力
        /// </summary>
        protected virtual bool TryBeginCharge()
        {
            // 消耗门槛由 ShootCost 属性按 ShootType 自己给（蓄力 = ChargeAmmoOnLowest），这里不再改值
            if (!InCharging && CanShoot && AllowShoot)
            {
                InCharging = true;
                SetBool(Constants.k_AnimIsActiveParameter, true);
                ChargeDuration.CurrValue = 0;
                OnCharget?.Invoke(true);
                var muzzle = GetMuzzle(0);
                if (ChargeVfx && muzzle) m_ChargeVfx = FPSGame.Core.VfxPool.Creat(ChargeVfx.gameObject, muzzle.position, muzzle.rotation, muzzle).GetComponent<ChargeView>();
                return true;
            }
            else
            {
                // 蓄力失败：收尾音同样走一次性音（别用 ShotSFX —— 那是循环源，loop=true，
                // 换上去的 End clip 会一直循环下去，直到下一次开火才被顶掉）
                if (UseContinuousShootSound) PlaySFX(ContinuousShootEndSfx);
                return false;
            }
        }


        void UpdateCharge()
        {
            if (InCharging)
            {
                if (ChargeDuration.ScaleValue < 1)
                {
                    ChargeDuration.CurrValue += TickTime;
                    if (m_ChargeVfx) m_ChargeVfx.UpdateCharget(ChargeDuration.ScaleValue.RawFloat);

                    OnChargeRatioUpdate?.Invoke(ChargeDuration.StageScale.RawFloat);
                }
                else if (HasFlag(WeaponFlag.AutoFireOnFull))
                {
                    TryReleaseCharge();
                }
            }
        }

        /// <summary>
        /// 尝试蓄力武器射击
        /// </summary>
        bool TryReleaseCharge()
        {
            if (InCharging)
            {
                //蓄力不够，取消
                //StageScale为-1时会发生问题(总是返回0),所以在这里也使用scale
                if (ChargeDuration.ScaleValue * AttrFinal(Attr.ChargeHigheststage, 1) < AttrFinal(Attr.ChargeLowestStage, 1))
                {
                    PlaySFX(ContinuousShootEndSfx);
                    EndCharge();//蓄力不足取消
                }
                else
                {
                    HandleShoot();
                    //Debug.LogError("开始射击" + gameObject + "蓄力最大值" + ChargeDuration.FinalValue + "当前值" + ChargeDuration.CurrValue + " 系数" + ChargeDuration.ScaleValue, gameObject);

                    //Debug.LogError("开始射击" + gameObject + "蓄力" + ChargeDuration.StageScale +"连续值" + ChargeDuration.CurrValue , gameObject);

                    UseMagazine(PEMath.Lerp(AttrFinal(Attr.ChargeAmmoOnLowest), AttrFinal(Attr.ChargeAmmoOnHighest), ChargeDuration.StageScale).RawInt);
                    EndCharge();//射击完毕
                }
            }
            return false;
        }


        protected virtual void EndCharge()
        {
            OnChargeRatioUpdate?.Invoke(0);
            ChargeDuration.CurrValue = 0;
            ResetInterval();
            OnCharget?.Invoke(false);
            InCharging = false;
            SetBool(Constants.k_AnimIsActiveParameter, false);
            if (m_ChargeVfx)FPSGame.Core.VfxPool.Release(m_ChargeVfx.gameObject);
            m_ChargeVfx = null;
        }

        void GetChargeBullet(ProjectileBase projectile)
        {
            if(projectile.TryGetComponent<ChargeView>(out var cv))
            {
                cv.UpdateCharget(ChargeDuration.ScaleValue.RawFloat);
            }
        }
        #endregion


        #region 激光武器

        /// <summary>激光没有扣扳机的"发"（一整段只 HandleShoot 一次）⇒ 热量不在这里结算，
        /// 改由 <see cref="UpdateLaser"/> 每个伤害节拍调 <c>AddHeatPerShot</c>。</summary>
        protected override bool HeatSettledPerShot => ShootType != WeaponShootType.Laser;

        /// <summary>
        /// 尝试开始发射激光
        /// </summary>
        bool TryBeginLaser()
        {
            if (AllowShoot && CanShoot && !IsOverheated)
            {
                SetBool(Constants.k_AnimIsActiveParameter,true);
                if(AttrFinal(Attr.LaserWaitTime)!=0) ShootInterval.CurrValue = -AttrFinal(Attr.LaserWaitTime);
                return true;
            }
            return false;
        }

        bool TryUpdateLaser()
        {
            if (!InLasering)
            { 
                if (AllowShoot && CanShoot && !IsOverheated)
                {
                    //Debug.LogError("激光创建自杀");
                    m_LastProjectiles.Clear();//开启新一轮激光，重置记录
                    HandleShoot();
                    OnUIUpdate?.Invoke();
                    InLasering = true;
                    return true;
                }
            }
            return false;
        }
        void UpdateLaser()
        {
            if (!InLasering) return;

            // 过热即断束：HandleShoot 开头那条只在"起手"判一次，持续输出里热量满了一样照打（热量形同虚设）
            if (IsOverheated)
            {
                EndLaser();
                return;
            }

            if (CanShoot && AllowShoot)
            {
                ResetInterval();
                UseMagazine(ShootCost);
                // 热量：一个伤害节拍一份 HeatPerShot（本方法被 AllowShoot 卡着，正好每个节拍进一次）
                AddHeatPerShot();
                // 无限弹匣(Magazine<0)时 CurrValue 为负,不能据此判定耗尽;只有有限弹匣打空才结束激光
                if (!InfiniteMagazine && Magazine.CurrValue <= 0)
                {
                    EndLaser();//子弹耗尽
                }
            }
        }

        protected virtual void EndLaser()
        {
            InLasering = false;
            SetBool(Constants.k_AnimIsActiveParameter, false);
            // 齐射时可能有多个激光子弹，全部释放
            foreach (var projectile in m_LastProjectiles)
            {
                if (projectile) projectile.Release();
            }
            m_LastProjectiles.Clear();
        }

        protected List<ProjectileBase> m_LastProjectiles = new();
        void GetLaserBullet(ProjectileBase projectile)
        {
            m_LastProjectiles.Add(projectile);
        }

        #endregion

        #region 锁定武器


        /// <summary>锁定查询的复用缓冲 / 缓存委托 / 本次调用的屏幕中心（供过滤函数读取，避免闭包捕获）。</summary>
        private readonly List<IActor> _lockBuffer = new();
        private Func<IActor, bool> _lockFilter;
        private Vector3 _lockScreenCenter;
        /// <summary>本次锁定节拍用的相机：`ActorInLockRange` 是委托回调拿不到参数 ⇒ 只能走字段。</summary>
        private Camera _lockCam;

        public bool GetLockActor(out IActor actor)
        {
            actor = null;
            // ⚠ 不用 Camera.main：多相机并存时它挑到谁不确定（倒地会换成观察相机）⇒ 锁定投影跟着错
            Camera cam = GameplayCamera.Current;
            if (cam == null) return false;      // 没有出图相机（大厅 / 换场景瞬间）：这一拍不锁
            _lockCam = cam;

            TargetCfg targetCfg = new() { actorState = ActorState.Normal, targetType = UnitTypeEnum.Enemy };
            // 获取屏幕中心点（屏幕坐标）
            _lockScreenCenter = cam.ViewportToScreenPoint(new(0.5f,0.5f,0));

            // 走零分配重载 + 缓存委托：本方法每个锁定节拍都会跑，
            // 原来每拍要 new List + new HashSet + 一个捕获闭包 + OrderBy 一整串
            if (_lockFilter == null) _lockFilter = ActorInLockRange;
            FPSGame.Game.UnitQuery.FindUnits(targetCfg, _lockFilter, _lockBuffer);

            // 取"屏幕上离准心最近"的一个（替代 OrderBy(...).FirstOrDefault()：等价于稳定排序取首个最小值）
            actor = null;
            float best = float.MaxValue;
            for (int i = 0, l = _lockBuffer.Count; i < l; ++i)
            {
                IActor item = _lockBuffer[i];
                float d = Vector3.Distance(cam.WorldToScreenPoint(item.CenterPos), _lockScreenCenter);
                if (d < best) { best = d; actor = item; }
            }
            return actor!=null;
        }

        /// <summary>锁定筛选：距离 + 锁定框形状 + 已锁层数上限。
        /// <para>⚠ 做成成员方法并缓存成委托（见 _lockFilter）：写在调用点的局部函数每拍都会新建闭包。
        /// 屏幕中心从 <see cref="_lockScreenCenter"/> 读，别改成参数捕获。</para></summary>
        private bool ActorInLockRange(IActor actor)
        {
            // 过滤器只由 GetLockActor 挂出去，走到这里 _lockCam 必然已就绪；判空只为挡住"被别处误调"
            if (_lockCam == null) return false;
            if (Vector3.Distance(actor.CenterPos, transform.position) >= AttrFinal( WeaponAttrType.LockDistance).RawFloat) return false;
            Vector3 Spos = _lockCam.WorldToScreenPoint(actor.CenterPos);
            float range = AttrFinal(WeaponAttrType.LockRange).RawFloat;
            switch (Lockshape)
            {
                case ShapeType.Circle:
                    if (Vector3.Distance(Spos, _lockScreenCenter) > range) return false;
                    break;
                case ShapeType.Rectangle:
                    if (Mathf.Abs(Spos.x-_lockScreenCenter.x) > range || Mathf.Abs(Spos.y - _lockScreenCenter.y) > range) return false;
                    break;
                default:
                    Debug.LogError("错误的锁定形状" + Lockshape);
                    return false;
            }
            // 每敌层数上限：<=0 = 不限制，谁都允许锁（总量仍由 LockLayers 卡）
            int perCap = AttrFinal(WeaponAttrType.LockPerCount).RawInt;
            if (perCap <= 0) return true;
            // 已锁层数计数：手写（原 Count(lambda) 每次调用都要建一份闭包）
            int locked = 0;
            for (int i = 0, l = WeaponLockTarget.Count; i < l; ++i)
            {
                if (WeaponLockTarget[i] == actor) ++locked;
            }
            return locked < perCap;
        }

        /// <summary>
        /// 锁定重定向（满层后才生效）：把"最背离准心的一层"改指向"当前最靠近准心的目标"。
        /// <para>⚠ 每节拍只挪 1 层，且必须"新的确实更近"才挪 —— 否则两个目标距离接近时会来回横跳，
        /// 层数永远攒不齐，锁定武器等于废掉。</para>
        /// </summary>
        void TryRelockOneLayer()
        {
            if (WeaponLockTarget.Count == 0) return;
            if (!GetLockActor(out var best)) return;//视口内没有可锁的(含"都已锁满每敌上限") ⇒ 不挪

            // 复用 GetLockActor 那一拍的相机：重新解析可能与筛选时不是同一台（换相机的那一帧）
            Camera cam = _lockCam;
            Vector3 screenCenter = cam.ViewportToScreenPoint(new(0.5f, 0.5f, 0));
            int farIndex = 0;
            float farDist = -1;
            for (int i = 0; i < WeaponLockTarget.Count; ++i)
            {
                float d = Vector3.Distance(cam.WorldToScreenPoint(WeaponLockTarget[i].CenterPos), screenCenter);
                if (d <= farDist) continue;
                farDist = d;
                farIndex = i;
            }

            var lost = WeaponLockTarget[farIndex];
            if (lost == best) return;//最近的目标就是手里最远的那个 ⇒ 已经对齐
            if (Vector3.Distance(cam.WorldToScreenPoint(best.CenterPos), screenCenter) >= farDist) return;

            //就地换目标：层数、列表长度不变，GetLockBullet 的弹出顺序也保持稳定
            WeaponLockTarget[farIndex] = best;
            OnLockUpdate?.Invoke(lost, false);
            OnLockUpdate?.Invoke(best, true);
        }

 

        /// <summary>
        /// 尝试开始锁定
        /// </summary>
        bool TryBeginLock()
        {
            //总是返回false,因为没有实际开始射击
            if (!InLock)
            {
                if(AttrFinal(Attr.LaserWaitTime)!=0) LockInterval.CurrValue = -AttrFinal(Attr.LaserWaitTime);
            }
            return false;
        }

        /// <summary>
        /// 尝试开始锁定
        /// </summary>
        bool TryUpdateBeginLock()
        {
            //总是返回false,因为没有实际开始射击
            if (!InLock)
            {
                LockInterval.CurrValue += TickTime;
                if (CanShoot && AllowShoot&& LockInterval.ScaleValue>=1)
                {
                    LockInterval.CurrValue = 0;
                    InLock = true;
                    OnLock?.Invoke(true);
                }
            }
            return false;
        }


        void UpdateLock()
        {
            if (InLock)
            {

                LockInterval.CurrValue += TickTime;
                if (LockInterval.ScaleValue >= 1)
                {
                    
                    LockInterval.CurrValue -= LockInterval.FinalValue;
                    for (int i = WeaponLockTarget.Count - 1; i >= 0; --i)
                    {
                        if (!WeaponLockTarget[i].IsValidMono())
                        {
                            WeaponLockTarget.RemoveAt(i);
                        }
                        else if (WeaponLockTarget[i].ActorState == ActorState.Dead)
                        {
                            OnLockUpdate?.Invoke(WeaponLockTarget[i], false);
                            WeaponLockTarget.RemoveAt(i);
                        }
                    }

                    int lockCap = PEMath.Min(AttrFinal(Attr.LockLayers), Magazine.CurrValue).RawInt;//本拍最多能锁几层
                    if (WeaponLockTarget.Count < lockCap)//没超过锁定上限
                    {
                        if (GetLockActor(out var target))
                        {
                            WeaponLockTarget.Add(target);
                            OnLockUpdate?.Invoke(target, true);
                        }

                    }
                    //锁满后：开了 AutoFireOnFull 就立刻放枪（层由下面 else 分支逐发打出去），没开才谈重定向
                    //（层每满即打空，重定向就没意义了，所以两者互斥）
                    if (WeaponLockTarget.Count > 0 && WeaponLockTarget.Count >= lockCap)
                    {
                        if (HasFlag(WeaponFlag.AutoFireOnFull)) TryReleaseLock();
                        else if (HasFlag(WeaponFlag.Relock)) TryRelockOneLayer();
                    }
                }
                
            }
            else if (WeaponLockTarget.Count > 0 && TryShoot())//完成攻速冷却
            {
                
            }
        }


        /// <summary>
        /// 尝试锁定武器开始射击
        /// </summary>
        bool TryReleaseLock()
        {
            if (InLock)
            {
                InLock = false;
                
                OnLock?.Invoke(false);
                return true;
            }
            else TryShoot();
            return false;
        }



        void GetLockBullet(ProjectileBase projectile)
        {
            while (WeaponLockTarget.Count > 0)
            {
                var tar = WeaponLockTarget[WeaponLockTarget.Count - 1];
                WeaponLockTarget.RemoveAt(WeaponLockTarget.Count - 1);
                //跳过死亡单位
                if (!tar.IsValidMono() || tar.ActorState == ActorState.Dead) continue;
                if (projectile is Gameplay.ProjectileLockStandard lockPro)
                {
                    lockPro.SetTarget(tar.AimPoint);
                    break;
                }
                
            }

        }

        protected virtual void EndLock()
        {
            WeaponLockTarget.Clear();
            InLock = false;
        }
        #endregion


        #region 射击


        protected override bool UseMagazine(int count)
        {
            if (base.UseMagazine(count))
            {
                OnUIUpdate?.Invoke();
                return true;
            }
            return false;
        }


        /// <summary>
        /// 设置武器状态
        /// <para>▍virtual 的原因：子类要"切到这把武器时"做一次同步（见 <c>WeaponGrenadeLinkController</c>），
        /// 而切枪的唯一入口就是这里 —— 别在子类再写一个同名 new 方法，调用方持有的是基类引用。</para>
        /// </summary>
        /// <param name="show"></param>
        public virtual void ShowWeapon(bool show)
        {
          
            WeaponRoot.SetActive(show);
            if (show)
            {
                if (gameObject.activeInHierarchy)
                {
                    PlaySFX(ChangeWeaponSfx);
                }

            }
            else
            {
                Animator anim = GetComponent<Animator>();
                if (anim&&gameObject.activeInHierarchy) anim.Play("Idle");
                IsReloading = false;
                WantsToShoot = false;
                // 连射：收起武器就取消没打完的弹丸（ShowWeapon 只关 WeaponRoot，不触发 OnDisable，
                // 不在这里掐掉的话换枪后会在隐藏的枪口继续出弹）
                CancelBurst();
                //PlaySFX(ContinuousShootEndSfx);
                if (m_Initialized)
                {
                    switch (ShootType)
                    {
                        case WeaponShootType.Manual:
                            break;
                        case WeaponShootType.Automatic:
                            break;
                        case WeaponShootType.Charge:
                            EndCharge();//武器隐藏
                            break;
                        case WeaponShootType.Laser:
                            EndLaser();//武器隐藏
                            break;
                        case WeaponShootType.Lock:
                            EndLock();//武器隐藏
                            break;
                    }
                }
                m_LastTimeHide = Time.time;
            }
            OnUIUpdate?.Invoke();

            IsWeaponActive = show;
        }


        /// <summary>
        /// 输入射击
        /// </summary>
        public virtual bool HandleShootInputs(bool inputDown, bool inputHeld, bool inputUp)
        {
            // 强制连射：开火后松手不停，直到弹匣打空(无限弹匣则一直打)
            if (HasFlag(WeaponFlag.ForceShoot))
            {
                // 弹匣已打空(不足以再打一发)，结束强制连射
                if ((InShoots || InLasering) && !CanShoot)
                {
                    if (InLasering) EndLaser();
                    else
                    {
                        InShoots = false;
                        SetBool(Constants.k_AnimIsActiveParameter, false);
                    }
                }
                // 连射中且仍有子弹：忽略松手输入，视同继续按住扳机
                else if (inputUp && (InShoots || InLasering) && CanShoot)
                {
                    inputUp = false;
                    inputHeld = true;
                }
            }

            // "还按着扳机"的口径：强制连射的武器松手后**仍在开火**（inputUp 已被上面吃掉，后面的帧 inputHeld 恒 false），
            // 而 Laser/Lock 的实际消耗在 LogicTick 的 UpdateLaser/UpdateLock 里继续跑。
            // ⚠ 若各分支还拿裸 inputHeld 算 WantsToShoot，连续射击音效会在松手那一帧被掐掉（枪却还在响/还在扣子弹）。
            bool holdFire = inputHeld || HasFlag(WeaponFlag.ForceShoot);

            switch (ShootType)
            {
                case WeaponShootType.Manual:
                    return inputDown && TryShoot();

                case WeaponShootType.Automatic:
                    if (InShoots && inputUp)
                    {
                        InShoots = false;
                        SetBool(Constants.k_AnimIsActiveParameter, false);
                    }
                    if (inputDown && !InShoots && CanShoot && AllowShoot)
                    {
                        //想搞二连击得动画就是两段，不然只会连着放两次动画
                        //敌人类型会一直返回true/true/false
                        if(AttrFinal(Attr.LaserWaitTime)!=0) ShootInterval.CurrValue = -AttrFinal(Attr.LaserWaitTime);
                        InShoots = true;
                        SetBool(Constants.k_AnimIsActiveParameter, true);
                    }
                    WantsToShoot = InShoots && CanShoot;
                    return InShoots && TryShoot();

                case WeaponShootType.Charge:
                    WantsToShoot = holdFire && InCharging;

                    //鼠标抬起或者满蓄自动发射
                    if (inputUp)
                    {
                        TryReleaseCharge();//总是false
                        return false;
                    }
                    //这里开始出现了分歧点，敌人我们希望开始蓄力的时候就播放动画
                    //而玩家武器我们希望释放的时候才true
                    //或者我们改一下，用事件过
                    //只有开始的时候有一次true
                    if (inputDown) return TryBeginCharge();

                    return false;

                case WeaponShootType.Laser:
                    WantsToShoot = holdFire && InLasering;

                    if (inputUp) EndLaser();//鼠标抬起
                    else if (inputHeld) return TryUpdateLaser();
                    else if (inputDown) return TryBeginLaser();
                    return false;

                case WeaponShootType.Lock:
                    WantsToShoot = holdFire && InLock;

                    if (inputUp) return TryReleaseLock();
                    else if (inputHeld) return TryUpdateBeginLock();
                    else if (inputDown) return TryBeginLock();

                    return false;

                default:
                    return false;
            }
        }


        /// <summary>
        /// 进行射击
        /// </summary>
        /// <returns></returns>
        protected override void HandleShoot()
        {
            base.HandleShoot();
            if(animNameType!= AttackEnum.None)SetTrigger(AnimName, true);

        }

  
           
        /// <summary>
        /// 设置武器散布
        /// </summary>
        /// <param name="shootTransform"></param>
        /// <returns></returns>
        public override Vector3 GetShotDirectionWithinSpread(Transform shootTransform)
        {
            var bsa = AttrFinal(WeaponAttrType.BulletsSpreadAngle);
            if (bsa == 0) return shootTransform.forward;
            PEInt spreadAngleRatio = bsa / 180 * (PEInt)(m_InAiming ? 0.3f : 1);
            //姿态（蹲/趴）在最末尾收一档：不动上面的定点除法口径（改 bsa 会连带改掉既有取整结果）
            float ratio = spreadAngleRatio.RawFloat * StanceSpreadScale;
            //从方向向球面随机方向移动spreadAngleRatio;
            Vector3 spreadWorldDirection = Vector3.Slerp(shootTransform.forward, UnityEngine.Random.insideUnitSphere,
                ratio);

            return spreadWorldDirection;
        }

        #endregion


        /// <summary>⚠ 别写回 <c>WeaponFlag.HasFlag(flag)</c>：那是 <see cref="Enum.HasFlag(Enum)"/>，参数每次都要装箱
        /// ⇒ 每个逻辑帧每把武器都分配一次（大厅 8 把武器实测就吃掉 LogicFrameHost 1.5KB/帧的一大半）。</summary>
        public bool HasFlag(WeaponFlag flag) => (WeaponFlag & flag) == flag;


        public void SetTrigger(int name,bool state)
        {
            var anim = WeaponAnimator;
            if (!anim) return;
            if (state)
            {
                anim.SetTrigger(name);
            }
            else
            {
                anim.ResetTrigger(name);
            }
        }
        public void SetBool(int name, bool state)
        {
            var anim = WeaponAnimator;
            if (!anim) return;
            anim.SetBool(name, state);
        }

    }



}