using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.Core.Interface;
using FPSGame.GameContract;

using FPSGame.Game;
using FPSGame.Gameplay;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using FPSGame.Utils;
using FPSGame.Weapon;
using PEMaths;
using FPSGame.GameData;
using FPSGame.Managers;

namespace FPSGame.UI
{
    /// <summary>
    /// 按当前武器切换准星。
    /// </summary>
    [AddComponentMenu("UI/HUD/准星管理")]
    public class CrosshairManager : CrosshairManagerBase
    {

        [SerializeField]
        protected PlayerWeaponsManager m_WeaponsManager;
        protected Dictionary<WeaponPlayerController, Animator> m_DicSightGo = new();
#pragma warning disable CS0414
        [SerializeField]
        bool isStartHave;
#pragma warning restore CS0414

        [Header("屏幕中心点")]
        [InspectorName("屏幕中心点")]
        [Tooltip("没有显示任何准星时才按存档设置「显示屏幕中心点」显示")]
        [SerializeField]
        protected GameObject m_CenterPoint;

        /// <summary>当前是否有准星真的在屏幕上。设置变化时不用重走瞄准判定，直接拿它重算中心点。</summary>
        private bool _crosshairShown;

        [Header("热量环")]
        [InspectorName("热量环（一圈填充）")]
        [Tooltip("不使用热量系统的武器会自动隐藏它")]
        [SerializeField] private Image _heatRing;

        [InspectorName("热量渐变色（0=冷 → 1=满热）")]
        [Tooltip("按当前热量取色，可手调冷→热的颜色与透明度")]
        [GradientUsage(true)]
        [SerializeField] private Gradient _heatGradient;

        [InspectorName("热量环跟随平滑速度")]
        [Tooltip("热量是「每发一档」的阶梯，直接赋值会跳格；0 = 不平滑")]
        [SerializeField] private float _heatSmoothSpeed = 12f;


        /// <summary>上次写入的填充量（0~1）：没变就别标脏 Canvas</summary>
        private float _lastHeat = -1f;

        /// <summary>平滑后的显示用热量：填充与取色共用，避免"条子还在走、颜色已跳档"</summary>
        private float _displayedHeat = -1f;

        /// <summary>准星的原始 localScale（按 Animator 实例缓存）：同一个准星会被多把武器复用，
        /// 不缓存就会在每次切武器时把已放大的尺寸再乘一次。</summary>
        private readonly Dictionary<Animator, Vector3> m_SightBaseScale = new();

        /// <summary>当前订阅散布属性的那个属性对象</summary>
        private GameAttribute m_SpreadAttr;

        /// <summary>当前订阅蓄力时长属性的那个属性对象（准星蓄力动画速度 = 1/蓄力时间）</summary>
        private GameAttribute m_ChargeDurationAttr;

        /// <summary>清理失效准星时的中转字典：遍历 <see cref="m_DicSightGo"/> 的途中不能直接增删</summary>
        private readonly Dictionary<WeaponPlayerController, Animator> _sightCache = new();

        /// <summary>热量环的原始 localScale（只取一次）：它不在准星层级里，得跟准星一起按同一倍率缩放</summary>
        private Vector3 m_HeatRingBaseScale;
        private bool m_HeatRingScaleCached;

        protected override void Start()
        {
            base.Start();

            m_WeaponsManager = GameObject.FindObjectOfType<PlayerWeaponsManager>();
            if (m_WeaponsManager)
            {
                OnPlayerCreate(null);
                isStartHave = true;
            }
            else
            {
                isStartHave = false;
            }
            UnitEventBus.OnPlayerCreate += OnPlayerCreate;
            GlobalEventBus.OnViewSwitch += OnViewSwitch;
            GlobalEventBus.OnSettingCange += OnSettingCange;
        }

        protected override void OnDestroy()
        {
            UnitEventBus.OnPlayerCreate -= OnPlayerCreate;
            GlobalEventBus.OnViewSwitch -= OnViewSwitch;
            GlobalEventBus.OnSettingCange -= OnSettingCange;
            if (m_WeaponsManager)
            {
                m_WeaponsManager.OnSwitchedToWeapon -= SwitchWeapon;
                m_WeaponsManager.OnAim -= OnAim;
                m_WeaponsManager.OnRemovedWeapon -= OnWeaponRemoved;
            }
            // ⚠ 必须在 base 之前：base 会把 m_Weapons 清空，之后就拿不到"这把武器属于谁"来做收尾了
            ReleaseAllSights();
            base.OnDestroy();
        }

        private void OnPlayerCreate(IActor go)
        {
            // 玩家重建（换场景 / 换角色）⇒ 上一批武器已销毁，它们扔在 ExchangeArea 的准星要一起收掉
            ReleaseInvalidSights();
            if(go.IsValidMono()) m_WeaponsManager = go.transform.GetComponent<PlayerWeaponsManager>();
            if (!m_WeaponsManager) return;
            // ⚠ 先 -= 再 +=：同一场战斗里创建事件可能重复广播，重复订阅会让切枪多跑一遍
            m_WeaponsManager.OnSwitchedToWeapon -= SwitchWeapon;
            m_WeaponsManager.OnSwitchedToWeapon += SwitchWeapon;
            m_WeaponsManager.OnAim -= OnAim;
            m_WeaponsManager.OnAim += OnAim;
            m_WeaponsManager.OnRemovedWeapon -= OnWeaponRemoved;
            m_WeaponsManager.OnRemovedWeapon += OnWeaponRemoved;
            SwitchWeapon(m_WeaponsManager.GetActiveWeapon(), false);
        }

        private void OnViewSwitch(bool isThirdPerson)
        {
            if(m_WeaponsManager) RefreshCrosshairVisibility(m_WeaponsManager.IsAiming);
        }
        protected override void SwitchWeapon(WeaponPlayerController weapon, bool isSec = false)
        {
            
            base.SwitchWeapon(weapon, isSec);
            // 切武器后刷新准星（考虑第三人称状态）
            RefreshCrosshairVisibility(m_WeaponsManager.IsAiming);
            RefreshHeatRing();
        }

        protected override void OnWeaponUnbound() => UnbindWeaponAttrs();

        protected override void OnWeaponBound(WeaponPlayerController weapon)
        {
            BindWeaponAttrs(weapon);
            ApplySightScale();
        }

        /// <summary>
        /// 用「子弹散布角」的 最终值/原始值 等比缩放当前准星（原始 5 → 最终 10 ⇒ 两倍大）。
        /// 由切武器与散布属性变化（升级/装模组）触发，不放在 Update 里。
        /// </summary>
        private void ApplySightScale()
        {
            float scale = GetSpreadScale();

            if (m_ActiveSightGo)
            {
                if (!m_SightBaseScale.TryGetValue(m_ActiveSightGo, out var baseScale))
                {
                    baseScale = m_ActiveSightGo.transform.localScale;
                    m_SightBaseScale.Add(m_ActiveSightGo, baseScale);
                }
                m_ActiveSightGo.transform.localScale = baseScale * scale;
            }

            // 热量环不在准星层级里（是 PlayerWnd 上独立的 UI 元素）⇒ 得单独跟着缩，否则散布变大时环会显得偏小
            if (_heatRing)
            {
                if (!m_HeatRingScaleCached)
                {
                    m_HeatRingBaseScale = _heatRing.transform.localScale;
                    m_HeatRingScaleCached = true;
                }
                _heatRing.transform.localScale = m_HeatRingBaseScale * scale;
            }
        }

        /// <summary>散布倍率。⚠ 原始值/最终值为 0 时比值无意义（最终值 0 会把准星缩成看不见），一律按 1 处理。</summary>
        private float GetSpreadScale()
        {
            if (!m_SpreadAttr) return 1f;
            float prime = m_SpreadAttr.PrimeValue.RawFloat;
            float final = m_SpreadAttr.FinalValue.RawFloat;
            if (prime <= 0f || final <= 0f) return 1f;
            return final / prime;
        }

        /// <summary>
        /// 订阅"会直接决定准星表现"的那两条武器属性：散布（尺寸）、蓄力时长（蓄力动画速度）。
        /// <para>⚠ 只订阅这两个，别拿每帧去读 <c>AttrFinal</c> 代替：属性变化是低频事件，而准星每帧都在屏幕上。</para>
        /// </summary>
        private void BindWeaponAttrs(WeaponPlayerController weapon)
        {
            UnbindWeaponAttrs();
            if (!weapon.IsValid()) return;

            m_SpreadAttr = weapon.cfg[WeaponAttrType.BulletsSpreadAngle];
            if (m_SpreadAttr) m_SpreadAttr.OnFinalValueChange += OnSpreadAttrChanged;

            m_ChargeDurationAttr = weapon.cfg[WeaponAttrType.ChargeDuration];
            if (m_ChargeDurationAttr) m_ChargeDurationAttr.OnFinalValueChange += OnChargeDurationChanged;
        }

        private void UnbindWeaponAttrs()
        {
            if (m_SpreadAttr)
            {
                m_SpreadAttr.OnFinalValueChange -= OnSpreadAttrChanged;
                m_SpreadAttr = null;
            }
            if (m_ChargeDurationAttr)
            {
                m_ChargeDurationAttr.OnFinalValueChange -= OnChargeDurationChanged;
                m_ChargeDurationAttr = null;
            }
        }

        /// <summary>属性值变了（升级/模组写回）时同步准星尺寸</summary>
        private void OnSpreadAttrChanged(PEInt value) => ApplySightScale();

        /// <summary>蓄力时长变了（升级/模组写回）时同步准星蓄力动画速度</summary>
        private void OnChargeDurationChanged(PEInt value) => ApplyChargeSpeed();

        /// <summary>
        /// 准星蓄力动画速度 = 1 / 蓄力时间。
        /// <para>⚠ 原来只在 <see cref="SetAnimGo"/> 里写一次 ⇒ 改装/升级改了蓄力时间后，动画还按旧速度播，
        /// 必须由属性事件再推一次；不用蓄力的武器按 0.1s 兜底（否则 1/0 直接无穷）。</para>
        /// </summary>
        private void ApplyChargeSpeed()
        {
            if (!m_ActiveSightGo || !m_Weapons.IsValid()) return;
            float duration = m_Weapons.AttrFinal(WeaponAttrType.ChargeDuration).RawFloat;
            if (duration >0)
                m_ActiveSightGo.SetFloat(Constants.k_AnimChatgetSpeedParameter, 1f / Mathf.Max(duration, 0.1f));
        }

        private void Update() => RefreshHeatRing();

        /// <summary>
        /// 热量环：填充与取色都用 <see cref="WeaponBaseController.HeatRatio"/>，不用热量的武器直接隐藏。
        /// ⚠ 热量是「每发一档」的阶梯，必须过一道帧率无关阻尼再写；只在数值变化时写 Image（每帧赋值会标脏 Canvas）。
        /// </summary>
        private void RefreshHeatRing()
        {
            if (!_heatRing) return;

            bool show = m_Weapons.IsValid() && m_Weapons.HasHeatSystem;
            if (_heatRing.enabled != show)
            {
                _heatRing.enabled = show;
                _lastHeat = -1f;
                _displayedHeat = -1f;   // 别从上一把枪的热量插值过来
            }
            if (!show) return;

            float heat = m_Weapons.HeatRatio;
            if (_displayedHeat < 0f) _displayedHeat = heat;
            else if (_heatSmoothSpeed > 0f)
                _displayedHeat = Mathf.Lerp(_displayedHeat, heat, 1f - Mathf.Exp(-_heatSmoothSpeed * Time.deltaTime));
            else _displayedHeat = heat;

            if (Mathf.Abs(_displayedHeat - _lastHeat) < 0.001f) return;
            _lastHeat = _displayedHeat;

            _heatRing.fillAmount = _displayedHeat;
            if (_heatGradient != null) _heatRing.color = _heatGradient.Evaluate(_displayedHeat);
        }

        protected override void SetAnimGo()
        {
            //如果是新插入进创建一个实例，已有就隐藏现在的，切过去
            if (m_DicSightGo.TryGetValue(m_Weapons, out var animator))
            {
                if (m_ActiveSightGo) m_ActiveSightGo.transform.SetParent(Tool.GetExchangeArea(), true);
                m_ActiveSightGo = animator;
                animator.transform.SetParent(transform, true);
                animator.SetTrigger(Constants.k_AnimResetParameter);
            }
            else
            {
                if (m_ActiveSightGo) m_ActiveSightGo.transform.SetParent(Tool.GetExchangeArea(), true);
                m_ActiveSightGo = Instantiate(m_Weapons.Sight, transform);
                m_DicSightGo.Add(m_Weapons, m_ActiveSightGo);
            }
            ApplyChargeSpeed();
            BindLockMarkers();
        }

        /// <summary>
        /// 武器出槽（换角色 / 卸枪 / <c>RebuildRoleWeapons</c>）⇒ 它的准星实例必须一起销毁。
        /// <para>⚠ 准星"切走"时会被扔进 <c>ExchangeArea</c>（GameRoot 下、DontDestroyOnLoad 常驻），
        /// 武器本体被 <c>Destroy</c> 时它不会跟着没 ⇒ 换一次角色就在那里堆一整组再也用不到的准星。</para>
        /// </summary>
        private void OnWeaponRemoved(WeaponPlayerController weapon, int slot) => ReleaseSight(weapon);

        private void ReleaseSight(WeaponPlayerController weapon)
        {
            if (!weapon) return;
            if (!m_DicSightGo.TryGetValue(weapon, out var sight)) return;
            m_DicSightGo.Remove(weapon);
            DestroySight(sight);
        }

        /// <summary>销毁一个准星实例并把它从缓存里摘掉（幂等：字典里没有、对象已销毁都不报错）。</summary>
        private void DestroySight(Animator sight)
        {
            if (sight == null) return;
            m_SightBaseScale.Remove(sight);
            if (m_ActiveSightGo == sight) m_ActiveSightGo = null;
            Tool.Destroy(sight.gameObject);
        }

        /// <summary>清掉"武器已经没了"的准星：整只玩家被销毁时收不到 <c>OnRemovedWeapon</c>，只能在这里兜。</summary>
        private void ReleaseInvalidSights()
        {
            if (m_DicSightGo.Count == 0) return;
            _sightCache.Clear();
            foreach (var kv in m_DicSightGo)
            {
                if (kv.Key) { _sightCache.Add(kv.Key, kv.Value); continue; }
                DestroySight(kv.Value);
            }
            if (_sightCache.Count == m_DicSightGo.Count) return;   // 全是活的，不必重建字典
            m_DicSightGo.Clear();
            foreach (var kv in _sightCache) m_DicSightGo.Add(kv.Key, kv.Value);
            _sightCache.Clear();
        }

        /// <summary>管理器销毁时把留在 ExchangeArea 的准星全部收掉（否则它们比 HUD 活得久）。</summary>
        private void ReleaseAllSights()
        {
            foreach (var kv in m_DicSightGo) DestroySight(kv.Value);
            m_DicSightGo.Clear();
            if (m_ActiveSightGo) DestroySight(m_ActiveSightGo);
            m_ActiveSightGo = null;
            m_SightBaseScale.Clear();
        }

        /// <summary>
        /// 把当前准星上的 <see cref="SightLockToTarget"/> 绑到本管理器。
        /// <para>⚠ 必须由这里显式绑定，别指望标记自己 GetComponentInParent：准星实例化后同一帧就会被
        /// <see cref="RefreshCrosshairVisibility"/> 挪进 ExchangeArea（y=-1000 的活跃隐藏区），Start 在那边跑
        /// ⇒ 父链上没有管理器，锁定标记永远收不到事件（图标/连线全无、锁定本身照常）。</para>
        /// </summary>
        private void BindLockMarkers()
        {
            if (m_ActiveSightGo == null) return;
            var markers = m_ActiveSightGo.GetComponentsInChildren<SightLockToTarget>(true);
            for (int i = 0; i < markers.Length; ++i) markers[i].Bind(this);
        }

        /// <summary>
        /// 瞄准状态变化时刷新准星显隐（第三人称：只有瞄准才显示；第一人称：瞄准即藏准星的武器才收起）
        /// </summary>
        void OnAim(bool state)
        {
            RefreshCrosshairVisibility(state);
        }

        private void RefreshCrosshairVisibility(bool aimState)
        {
            // 无武器 / 武器没配准星预制体（Sight 为空）同样算"没有显示任何准星"
            // ⚠ 不能在此直接 return：那会把中心点停在上一把枪的状态
            if (m_Weapons == null || m_ActiveSightGo == null)
            {
                _crosshairShown = false;
                RefreshCenterPoint();
                return;
            }

            bool isThirdPerson = m_WeaponsManager.GetComponent<PlayerController>().IsThirdPerson;
            bool hideCrosshair;

            if (isThirdPerson)
            {
                // 第三人称：非瞄准隐藏，瞄准显示
                hideCrosshair = !aimState;
            }
            else
            {
                // 第一人称：只有"瞄准即藏准星"的武器在瞄准时才收起
                // ⚠ 别在条件不成立时直接 return（原写法）：第三人称非瞄准是**藏**准星的，
                //   第三人称→第一人称若走"什么都不做"，准星就一直藏在交换区，要等换枪重挂父子才恢复
                hideCrosshair = aimState && m_Weapons.AimingHideCrosshair;
            }

            if (hideCrosshair)
                m_ActiveSightGo.transform.SetParent(Tool.GetExchangeArea(), true);
            else
                m_ActiveSightGo.transform.SetParent(transform, true);

            _crosshairShown = !hideCrosshair;
            RefreshCenterPoint();
        }

        /// <summary>
        /// 屏幕中心点：只有"当前没有任何准星"且存档开了「显示屏幕中心点」才显示。
        /// 由准星显隐刷新与设置广播触发，不进 Update。
        /// </summary>
        private void RefreshCenterPoint()
        {
            if (!m_CenterPoint) return;

            var archive = ArchivesData_SO.Current;
            bool show = !_crosshairShown && archive != null && archive.GetSetting("显示屏幕中心点") > 0f;
            if (m_CenterPoint.activeSelf != show) m_CenterPoint.SetActive(show);
        }

        private void OnSettingCange(string key, float value)
        {
            if (key == "显示屏幕中心点") RefreshCenterPoint();
        }
    }
}
