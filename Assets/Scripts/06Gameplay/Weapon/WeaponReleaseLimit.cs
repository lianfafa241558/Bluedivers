using FPSGame.Attributes;
using UnityEngine;

namespace FPSGame.Weapon
{
    /// <summary>
    /// 武器释放限流组件：挂在武器节点上，把限流闸门注入同物体的 WeaponEnemyController。
    /// 按 string 键分桶（见 WeaponReleaseLimiter）：每窗口总名额固定为 1，每个武器按占用名额扣。
    /// 例：键 "Grenade"、窗口 1 秒、占用 0.5 ⇒ 任意 1 秒内最多 2 个手榴弹武器发起攻击。
    /// ⚠ 不挂本组件（或键为空）即完全不限流。
    /// </summary>
    [AddComponentMenu("武器/武器释放限流")]
    public class WeaponReleaseLimit : MonoBehaviour
    {
        private const float ShowRefreshInterval = 0.2f;

        [Foldout("释放限流", true)]
        [InspectorName("限流键(留空不限流)")]
        [Tooltip("按此字符串分组限流：相同键的武器共用同一份窗口配额；留空 = 不限流。例：手榴弹武器都填 Grenade")]
        [SerializeField]
        private string _limitKey;

        [InspectorName("限流窗口(秒)")]
        [Tooltip("滑动窗口长度(秒)：任意该时长内，同键武器占用名额之和不超过 1；<=0 = 不限流")]
        [SerializeField]
        private float _limitWindowSeconds = 1f;

        [InspectorName("本次占用名额")]
        [Tooltip("本武器每次释放占掉多少名额(float)；每窗口总名额固定为 1；<=0 = 不占名额(恒放行)。例：1 秒内最多 2 个手榴弹武器发起攻击 ⇒ 窗口 1、占用 0.5")]
        [SerializeField]
        private float _limitCost = 1f;

        [DisplayField]
        [InspectorName("已释放个数(展示)")]
        [SerializeField]
        private int _showReleasedCount;

        [DisplayField]
        [InspectorName("已用名额(展示)")]
        [SerializeField]
        private float _showUsedQuota;

        private WeaponEnemyController _weapon;
        private float _nextShowTime;

        private void Awake()
        {
            _weapon = GetComponent<WeaponEnemyController>();
            if (_weapon == null)
            {
                Debug.LogWarning($"武器限流: {name} 缺少同物体的 WeaponEnemyController，限流不生效", this);
                return;
            }
            ValidateConfig();
        }

        private void OnEnable()
        {
            if (_weapon != null) _weapon.BindReleaseLimit(CanPassReleaseLimit, TakeReleaseSlot);
        }

        private void OnDisable()
        {
            if (_weapon != null) _weapon.BindReleaseLimit(null, null);
        }

        /// <summary>限流键为空时直接跳过；有键时降频刷检视器展示（静态量没法直接序列化显示）</summary>
        private void Update()
        {
            if (string.IsNullOrEmpty(_limitKey)) return;
            if (Time.unscaledTime < _nextShowTime) return;
            _nextShowTime = Time.unscaledTime + ShowRefreshInterval;
            RefreshShowFields();
        }

        /// <summary>限流窗口内还放得下本次释放？</summary>
        private bool CanPassReleaseLimit()
        {
            return WeaponReleaseLimiter.HasSlot(_limitKey, _limitWindowSeconds, _limitCost);
        }

        /// <summary>占掉本次限流名额（武器确定要开火时被调用）</summary>
        private void TakeReleaseSlot()
        {
            WeaponReleaseLimiter.TakeSlot(_limitKey, _limitWindowSeconds, _limitCost);
            RefreshShowFields();
        }

        /// <summary>刷检视器展示：同键武器窗口内已释放个数 + 已用名额</summary>
        private void RefreshShowFields()
        {
            if (string.IsNullOrEmpty(_limitKey) || _limitWindowSeconds <= 0f)
            {
                _showReleasedCount = 0;
                _showUsedQuota = 0f;
                return;
            }
            _showReleasedCount = WeaponReleaseLimiter.CountInWindow(_limitKey, _limitWindowSeconds);
            _showUsedQuota = WeaponReleaseLimiter.UsedQuota(_limitKey, _limitWindowSeconds);
        }

        /// <summary>校验限流配置：配了键但窗口无效、或单次占用大于整窗配额时显式报一次</summary>
        private void ValidateConfig()
        {
            if (string.IsNullOrEmpty(_limitKey)) return;
            if (_limitWindowSeconds <= 0f)
            {
                Debug.LogWarning($"武器限流: {name} 配了限流键 {_limitKey} 但窗口({_limitWindowSeconds})<=0，将视为不限流", this);
                return;
            }
            if (_limitCost > WeaponReleaseLimiter.WindowQuota)
            {
                Debug.LogWarning($"武器限流: {name} 本次占用名额 {_limitCost} > 每窗口配额 {WeaponReleaseLimiter.WindowQuota}，该武器永远不会释放", this);
            }
        }
    }
}
