using UnityEngine;

namespace FPSGame.DayNightSystem
{
    /// <summary>
    /// 控制昼夜相位：默认按墙钟直接取相位，保证多端不随帧率漂移；开启累加模式后改为按 deltaTime 累加。
    /// 累加模式受 Time.timeScale 影响，可通过 UseDeltaTimeAccumulation / CurrentTime 从外部控制。
    /// </summary>
    [AddComponentMenu("昼夜系统/时间进度模块")]
    public class TimeProgressionModule : MonoBehaviour, IDayNightModule
    {
        private const float DefaultCycleDurationSecond = 1800f;

        [SerializeField]
        [InspectorName("使用 DeltaTime 累加")]
        private bool _useDeltaTimeAccumulation;

        private DayNightState _state;
        private float _currentTimeSeconds;

        /// <summary>false=墙钟取相位；true=按 deltaTime 累加。</summary>
        public bool UseDeltaTimeAccumulation
        {
            get => _useDeltaTimeAccumulation;
            set => _useDeltaTimeAccumulation = value;
        }

        /// <summary>当前相位秒数；墙钟模式下下一帧会被系统时钟覆盖。</summary>
        public float CurrentTime
        {
            get => _currentTimeSeconds;
            set
            {
                _currentTimeSeconds = value;
                if (_state != null)
                {
                    _state.CurrentAngle = AngleAt(_state, _currentTimeSeconds);
                }
            }
        }

        /// <summary>当前昼夜周期长度（秒），供外部滑动条设置范围。</summary>
        public float CycleDurationSecond => _state != null
            ? Mathf.Max(1f, _state.CycleDurationSecond)
            : DefaultCycleDurationSecond;

        public void Initialize(DayNightState state)
        {
            _state = state;
            _currentTimeSeconds = WallClockSeconds();
            state.CurrentAngle = AngleAt(state, _currentTimeSeconds);
        }

        public void Tick(DayNightState state, float deltaTime)
        {
            if (_useDeltaTimeAccumulation)
            {
                _currentTimeSeconds += deltaTime;
            }
            else
            {
                _currentTimeSeconds = WallClockSeconds();
            }

            state.CurrentAngle = AngleAt(state, _currentTimeSeconds);
        }

        /// <summary>当日累计秒数（含毫秒），墙钟模式下作为相位来源。</summary>
        static float WallClockSeconds()
        {
            System.DateTime now = System.DateTime.Now;
            return now.Hour * 3600f + now.Minute * 60f + now.Second + now.Millisecond * 0.001f;
        }

        /// <summary>
        /// 把相位秒数映射成角度：前 2/3 周期白天 0°→180°，后 1/3 夜晚 180°→360°。
        /// Mathf.Repeat 环绕保证外部设置的负数时间也落在 0~360°。
        /// </summary>
        static float AngleAt(DayNightState state, float seconds)
        {
            float cycle = Mathf.Max(1f, state.CycleDurationSecond);
            float dayDuration = cycle * (2f / 3f);
            float nightDuration = cycle * (1f / 3f);

            float phase = Mathf.Repeat(seconds, cycle);
            if (phase < dayDuration) return phase / dayDuration * 180f;
            return 180f + (phase - dayDuration) / nightDuration * 180f;
        }

        public void Dispose() { }
    }
}
