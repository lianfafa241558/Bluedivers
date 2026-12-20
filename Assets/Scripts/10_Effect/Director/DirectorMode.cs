using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.AI;
using FPSGame.AI;
using FPSGame.Core;
using FPSGame.Data;
using FPSGame.Game;
using FPSGame.GameContract;
using FPSGame.Gameplay;
using FPSGame.Managers;

namespace FPSGame.Effect
{
/// <summary>导演模式的三态：自由飞行取景 / 固定机位 / 解锁鼠标选点。</summary>
public enum DirectorState
{
    Fly = 0,
    Shot = 1,
    Pointer = 2,
}

/// <summary>
/// PV 导演模式核心：机位、时间控制、地面选点、定点生成单位与战备。
/// <para>▍为什么单独一个类而不是塞进 <c>FreeCameraWnd</c>：世界操作要调 09/06/05 三层，
/// UI 只做键位转发与面板刷新；下期加"指挥已有单位"时不用碰 UI。</para>
/// </summary>
[AddComponentMenu("特效/导演模式")]
public class DirectorMode : MonoBehaviour
{
    private const int ShotCount = 9;

    /// <summary>机位过渡时长（秒）的可调范围与默认值。面板滑条与 <see cref="BlendBase"/> 共用这一段，改这里就够。</summary>
    public const float MinBlend = 0.1f;
    public const float MaxBlend = 5f;
    public const float DefaultBlend = 2f;

    /// <summary>战备延迟释放（秒）的可调范围与默认值，面板滑条与 <see cref="AirdropDelay"/> 共用这一段。</summary>
    public const float MinAirdropDelay = 0f;
    public const float MaxAirdropDelay = 10f;
    public const float DefaultAirdropDelay = 0f;

    /// <summary>倍率档位。默认取 0.2：原来的 0.005 几乎静止，取景与布置都看不出变化。</summary>
    private static readonly float[] RateSteps = { 1f, 0.5f, 0.2f, 0.05f, 0.005f };

    private const int DefaultRateIndex = 2;
    private const float PickDistance = 2000f;

    /// <summary>倒计时相对落点的抬高量与字号（世界单位）。</summary>
    private const float CountdownHeight = 6f;
    private const float CountdownFontSize = 6f;
    private static readonly Color CountdownColor = new(1f, 0.85f, 0.35f, 1f);

    public struct CameraShot
    {
        public bool valid;
        public Vector3 position;
        public Vector3 euler;
        public float fov;
        /// <summary>存档时机位正在跟随的物体；null = 静态机位。</summary>
        public Transform followTarget;
        /// <summary>跟随时相机相对目标的世界偏移（相机朝向单独记在 <see cref="euler"/>，不随目标转）。</summary>
        public Vector3 followOffset;
    }

    /// <summary>排队中的一次延迟释放。落点必须在排队时存下来：拖拽松手后 marker 会被清掉。</summary>
    private sealed class PendingRelease
    {
        public AirdropData_SO data;
        public Vector3 point;
        public float remaining;
        /// <summary>已显示的十分之一秒刻度，用来避免每帧重拼字符串。</summary>
        public int shownTenth = -1;
        public Coroutine routine;
        public TextMeshPro label;
    }

    private readonly CameraShot[] _shots = new CameraShot[ShotCount];

    private FreeCameraController _controller;
    private Camera _camera;
    private DirectorMarker _marker;
    private DirectorGizmo _gizmo;

    private int _rateIndex = DefaultRateIndex;
    private bool _paused;
    private DirectorState _stateBeforePointer = DirectorState.Fly;
    private bool _markerVisible = true;
    private float _blendBase = DefaultBlend;
    private float _airdropDelay = DefaultAirdropDelay;

    private Coroutine _blendRoutine;
    private Coroutine _stepRoutine;
    /// <summary>排队中的延迟释放（各带一个世界空间倒计时）。</summary>
    private readonly List<PendingRelease> _pendingReleases = new();

    private bool _following;
    private Transform _followTarget;
    private Vector3 _followOffset;
    private Quaternion _followRotation = Quaternion.identity;
    private bool _cameraOverride;

    public DirectorState State { get; private set; } = DirectorState.Fly;

    /// <summary>当前实际倍率（暂停 = 0）。</summary>
    public float Rate => _paused ? 0f : RateSteps[_rateIndex];

    public bool Paused => _paused;

    public bool HasMarker => _marker != null && _marker.HasPoint;

    public Vector3 MarkerPoint => _marker != null ? _marker.Point : default;

    public FreeCameraController Controller => _controller;

    /// <summary>物体操作轴（仅选点态显示）。</summary>
    public DirectorGizmo Gizmo => _gizmo;

    /// <summary>相机是否正在跟随某个物体（目标被销毁后视为未跟随）。</summary>
    public bool IsFollowing => _following && _followTarget != null;

    public Transform FollowTarget => IsFollowing ? _followTarget : null;

    /// <summary>跟随时每帧把相机钉到"目标位置 + 固定偏移"；过渡/临时接管期间让出控制权。</summary>
    private void Update()
    {
        if (_controller == null || !_following) return;

        if (_followTarget == null)
        {
            Debug.LogWarning("[导演] 跟随目标已销毁，解除跟随");
            _following = false;
            ApplyStateControl();
            return;
        }
        if (_blendRoutine != null || _cameraOverride) return;

        _controller.SnapTo(_followTarget.position + _followOffset, _followRotation, _controller.Fov);
    }

    /// <summary>由 <c>FreeCameraWnd</c> 首次开窗时装配（prefab 里没有本组件，避免改 prefab 层级）。</summary>
    public void Init(FreeCameraController controller, Camera camera)
    {
        _controller = controller;
        _camera = camera;

        // 标记挂在场景根：Window 的根是 RectTransform，世界物体挂在 Canvas 下会被 UI 变换带偏
        var markerGo = new GameObject("DirectorMarker");
        _marker = markerGo.AddComponent<DirectorMarker>();

        var gizmoGo = new GameObject("DirectorGizmo");
        _gizmo = gizmoGo.AddComponent<DirectorGizmo>();
        _gizmo.Init(camera);
    }

    private void OnDestroy()
    {
        if (_blendRoutine != null) StopCoroutine(_blendRoutine);
        if (_stepRoutine != null) StopCoroutine(_stepRoutine);
        ClearPendingReleases();
        if (_marker != null) Destroy(_marker.gameObject);
        if (_gizmo != null) Destroy(_gizmo.gameObject);
    }

    #region 进入 / 退出

    public void Enter()
    {
        _rateIndex = DefaultRateIndex;
        _paused = false;
        ApplyRate();
        EnterFly();
        ClearMarker();
        ClearSelection();
        SetMarkerVisible(true);
    }

    public void Exit()
    {
        if (_blendRoutine != null)
        {
            StopCoroutine(_blendRoutine);
            _blendRoutine = null;
        }
        if (_stepRoutine != null)
        {
            StopCoroutine(_stepRoutine);
            _stepRoutine = null;
        }
        ClearPendingReleases();   // 关窗/退出导演：还没到点的战备释放全部作废
        _following = false;
        _followTarget = null;

        _paused = false;
        GameRoot.SetTimeScale(1f, false);
        if (_controller != null) _controller.UnlockFov();
        ClearMarker();
        ClearSelection();
        SetMarkerVisible(true);

        State = DirectorState.Fly;
        ApplyStateControl();
        LockCursor(true);
    }

    #endregion

    #region 状态切换

    public void EnterFly()
    {
        _following = false;
        _followTarget = null;
        State = DirectorState.Fly;
        ApplyStateControl();
        LockCursor(true);
    }

    /// <summary>Tab：在"选点"与进入前的状态（飞行 / 固定机位）之间来回。</summary>
    public void TogglePointer()
    {
        if (State == DirectorState.Pointer)
        {
            if (_stateBeforePointer == DirectorState.Shot) EnterShotFrozen();
            else EnterFly();
            return;
        }

        _stateBeforePointer = State;
        State = DirectorState.Pointer;
        ApplyStateControl();
        LockCursor(false);
    }

    private void EnterShotFrozen()
    {
        State = DirectorState.Shot;
        ApplyStateControl();
        LockCursor(true);
    }

    /// <summary>
    /// 把相机与玩家输入恢复成"当前状态该有的样子"。状态切换与"松开微调"共用同一处，
    /// 避免两处各写一遍导致某条路径漏复位（之前 Pointer 回 Shot 就靠这个方法兜住）。
    /// </summary>
    private void ApplyStateControl()
    {
        if (_controller == null) return;

        switch (State)
        {
            case DirectorState.Shot:
                // 固定机位：相机冻结、世界继续，把角色交还玩家
                _controller.InputEnabled = false;
                _controller.AllowLook = true;
                UIState.PlayerControl = true;
                break;

            case DirectorState.Pointer:
                // 选点：相机锁死（连 WASD 都不挪），避免按方向键时镜头漂移、落点判断跟着错。
                // 需要换取景就按住中键/Alt 临时接管（见 SetCameraOverride）。
                _controller.InputEnabled = false;
                _controller.AllowLook = false;
                UIState.PlayerControl = false;
                break;

            default:
                _controller.InputEnabled = true;
                _controller.AllowLook = true;
                UIState.PlayerControl = false;
                break;
        }

        // 操作轴只在解锁鼠标的选点态能用：锁鼠标时看不见光标，留着只会误导
        if (_gizmo != null) _gizmo.SetVisible(State == DirectorState.Pointer);
    }

    /// <summary>
    /// 按住中键/Alt 时临时接管相机（固定机位微调、选点态转视角）。
    /// <para>▍为什么接管时必须收回玩家输入：固定机位下玩家本来能走，WASD 会同时驱动相机和角色。</para>
    /// </summary>
    public void SetCameraOverride(bool on)
    {
        if (_controller == null) return;

        if (on)
        {
            _cameraOverride = true;
            _controller.InputEnabled = true;
            _controller.AllowLook = true;
            UIState.PlayerControl = false;
            // 转视角必须锁鼠标；选点态平时是解锁的
            if (State == DirectorState.Pointer) LockCursor(true);
            // 锁了鼠标就没法点轴了，先收起来（松手由 ApplyStateControl 重新亮出）
            if (_gizmo != null) _gizmo.SetVisible(false);
            return;
        }

        _cameraOverride = false;
        // 微调期间相机被挪走/转过 ⇒ 以新位姿作为跟随偏移，松手后从这儿继续跟
        if (_following && _followTarget != null)
        {
            var t = _controller.transform;
            _followOffset = t.position - _followTarget.position;
            _followRotation = t.rotation;
        }
        ApplyStateControl();
        LockCursor(State != DirectorState.Pointer);
    }

    private static void LockCursor(bool locked)
    {
        Cursor.lockState = locked ? CursorLockMode.Locked : CursorLockMode.None;
        Cursor.visible = !locked;
    }

    #endregion

    #region 机位

    public bool HasShot(int index) => index >= 0 && index < ShotCount && _shots[index].valid;

    public CameraShot GetShot(int index) => index >= 0 && index < ShotCount ? _shots[index] : default;

    /// <summary>滑动条设定的过渡时长（秒）。</summary>
    public float BlendBase => _blendBase;

    /// <summary>当前实际过渡时长 = 滑条设定值，与相机飞行速度无关。</summary>
    public float BlendDuration => _blendBase;

    public void SetBlendBase(float seconds) => _blendBase = Mathf.Clamp(seconds, MinBlend, MaxBlend);

    /// <summary>战备拖进场景后的延迟释放时间（秒），0 = 立即释放。</summary>
    public float AirdropDelay => _airdropDelay;

    public void SetAirdropDelay(float seconds) => _airdropDelay = Mathf.Clamp(seconds, MinAirdropDelay, MaxAirdropDelay);

    /// <summary>当前相机视野（度）。</summary>
    public float Fov => _controller != null ? _controller.Fov : FreeCameraController.FovMin;

    /// <summary>视野滑块改动当前相机 FOV；保存机位时会连同位姿一起记下来。</summary>
    public void SetFov(float fov)
    {
        if (_controller == null) return;
        _controller.SetFov(Mathf.Clamp(fov, FreeCameraController.FovMin, FreeCameraController.FovMax));
    }

    /// <summary>把当前位姿存进槽位（1..9）。</summary>
    public void SaveShot(int index)
    {
        if (index < 0 || index >= ShotCount || _controller == null) return;

        var t = _controller.transform;
        _shots[index] = new CameraShot
        {
            valid = true,
            position = t.position,
            euler = t.eulerAngles,
            fov = _controller.Fov,
            followTarget = IsFollowing ? _followTarget : null,
            followOffset = _followOffset,
        };
        Debug.Log($"[导演] 保存机位 {index + 1}：{t.position}  视野={_shots[index].fov:0.0}°" +
                  (_shots[index].followTarget != null ? $"  跟随={_shots[index].followTarget.name}" : ""));
    }

    /// <summary>跳到槽位；没存过就一条日志返回（不猜、不取当前位姿兜底）。</summary>
    public void GotoShot(int index)
    {
        if (!HasShot(index))
        {
            Debug.LogWarning($"[导演] 机位 {index + 1} 还没保存（Alt+{index + 1} 存当前位姿）");
            return;
        }

        if (_blendRoutine != null) StopCoroutine(_blendRoutine);
        _blendRoutine = StartCoroutine(BlendTo(_shots[index]));
        EnterShotFrozen();
    }

    /// <summary>双击机位：取消进行中的过渡，立即落到该机位（位姿与 FOV 一起还原）。</summary>
    public void JumpToShot(int index)
    {
        if (!HasShot(index))
        {
            Debug.LogWarning($"[导演] 机位 {index + 1} 还没保存（Alt+{index + 1} 存当前位姿）");
            return;
        }

        if (_blendRoutine != null)
        {
            StopCoroutine(_blendRoutine);
            _blendRoutine = null;
        }

        CameraShot shot = _shots[index];
        Quaternion toRot = Quaternion.Euler(shot.euler);
        if (shot.followTarget != null)
        {
            _following = true;
            _followTarget = shot.followTarget;
            _followOffset = shot.followOffset;
            _followRotation = toRot;
            _controller.SnapTo(shot.followTarget.position + shot.followOffset, toRot, shot.fov);
        }
        else
        {
            _following = false;
            _followTarget = null;
            _controller.SnapTo(shot.position, toRot, shot.fov);
        }
        EnterShotFrozen();
    }

    private IEnumerator BlendTo(CameraShot shot)
    {
        var t = _controller.transform;
        Vector3 fromPos = t.position;
        Quaternion fromRot = t.rotation;
        float fromFov = _controller.Fov;
        Quaternion toRot = Quaternion.Euler(shot.euler);
        Transform follow = shot.followTarget;

        // 开始过渡时取一次：中途改速度/滑条不会让进度条跳变
        float duration = BlendDuration;
        float k = 0f;
        while (k < 1f)
        {
            k += Time.unscaledDeltaTime / duration;
            float s = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(k));
            // 跟随机位的终点跟着目标走，过渡中目标是动的也不会落在旧位置
            Vector3 toPos = follow != null ? follow.position + shot.followOffset : shot.position;
            _controller.SnapTo(Vector3.Lerp(fromPos, toPos, s),
                               Quaternion.Slerp(fromRot, toRot, s),
                               Mathf.Lerp(fromFov, shot.fov, s));
            yield return null;
        }

        if (follow != null)
        {
            _following = true;
            _followTarget = follow;
            _followOffset = shot.followOffset;
            _followRotation = toRot;
            _controller.SnapTo(follow.position + shot.followOffset, toRot, shot.fov);
        }
        else
        {
            _following = false;
            _followTarget = null;
            _controller.SnapTo(shot.position, toRot, shot.fov);
        }
        _blendRoutine = null;
    }

    #endregion

    #region 跟随

    /// <summary>
    /// 面板"跟随选中"按钮：选中的就是当前跟随目标 ⇒ 停止跟随；选中了别的单位 ⇒ 改跟它；
    /// 没选中时若正在跟随则停止，否则提示先选单位。
    /// </summary>
    public void ToggleFollowSelected()
    {
        Transform selected = Selected;
        if (selected == null)
        {
            if (_following) StopFollow();
            else Debug.LogWarning("[导演] 还没选中单位：Tab 解锁鼠标后左键点单位");
            return;
        }

        if (_following && selected == _followTarget)
        {
            StopFollow();
            return;
        }

        if (_controller == null) return;
        if (_blendRoutine != null)
        {
            StopCoroutine(_blendRoutine);
            _blendRoutine = null;
        }

        var t = _controller.transform;
        StartFollow(selected, t.position - selected.position, t.rotation);
    }

    /// <summary>相机钉在"目标位置 + 偏移"上，朝向固定为 <paramref name="rotation"/>（目标转身不跟着转）。</summary>
    private void StartFollow(Transform target, Vector3 offset, Quaternion rotation)
    {
        _following = true;
        _followTarget = target;
        _followOffset = offset;
        _followRotation = rotation;

        // 跟随时相机由 Update 每帧接管：飞行态直接转固定机位，选点态保持解锁鼠标
        if (State == DirectorState.Fly) EnterShotFrozen();
        else ApplyStateControl();

        _controller.SnapTo(target.position + offset, rotation, _controller.Fov);
        Debug.Log($"[导演] 相机开始跟随 {target.name}");
    }

    public void StopFollow()
    {
        if (!_following) return;
        Transform target = _followTarget;
        _following = false;
        _followTarget = null;
        ApplyStateControl();
        Debug.Log($"[导演] 相机停止跟随 {(target != null ? target.name : "（目标已销毁）")}");
    }

    #endregion

    #region 时间

    /// <param name="direction">-1 = 更慢（档位变大），+1 = 更快（档位变小）。档位数组是从快到慢排列的。</param>
    public void CycleRate(int direction)
    {
        _paused = false;
        _rateIndex = Mathf.Clamp(_rateIndex - direction, 0, RateSteps.Length - 1);
        ApplyRate();
    }

    public void TogglePause()
    {
        _paused = !_paused;
        ApplyRate();
    }

    /// <summary>推进一个 50Hz 逻辑帧（暂停时有效）。</summary>
    public void StepOneTick()
    {
        if (!_paused || _stepRoutine != null) return;
        _stepRoutine = StartCoroutine(StepRoutine());
    }

    private IEnumerator StepRoutine()
    {
        // LogicFrameHost 用 Time.deltaTime 累加 ⇒ 让下一帧的 deltaTime 恰好等于一个逻辑帧，
        // 它就只会推进 1 tick（不是"渲染帧"，面板文案也这么写）。
        float step = Constants.LoginFrame.RawFloat;
        float dt = Mathf.Max(Time.unscaledDeltaTime, 1e-4f);
        GameRoot.SetTimeScale(step / dt, false);
        yield return null;
        GameRoot.SetTimeScale(Rate, false);
        _stepRoutine = null;
    }

    private void ApplyRate() => GameRoot.SetTimeScale(Rate, false);

    #endregion

    #region 选点

    /// <summary>正在从面板把条目拖到场景（期间只做落点预览，松手才生成）。</summary>
    public bool IsPlacing { get; private set; }

    public void BeginPlacement() => IsPlacing = true;

    public void EndPlacement() => IsPlacing = false;

    /// <summary>屏幕点 → 地面世界点。<c>screenPos</c> 由 UI 层传入，UI 悬停判定也在那一侧做。</summary>
    public bool TryPickScreenPoint(Vector2 screenPos, out Vector3 point)
    {
        point = default;
        if (_camera == null || _controller == null) return false;

        Ray ray = _camera.ScreenPointToRay(screenPos);
        if (!Physics.Raycast(ray, out RaycastHit hit, PickDistance, _controller.GroundMask)) return false;

        point = hit.point;
        return true;
    }

    public void SetMarker(Vector3 worldPoint)
    {
        if (_marker == null) return;
        // 单位与战备最终都要落在可站立的地面上：先吸到导航网格，吸不到就保持原样（GetNavMeshPoint 内部回落）
        _marker.Show(FpsHelper.GetNavMeshPoint(worldPoint));
        // 面板/标记被 H 藏起来时不要因为选了个点就突然冒出来
        _marker.SetVisualVisible(_markerVisible);
    }

    /// <summary>只切标记显隐、保留落点数据（H 隐藏 UI 面板时一起藏）；战备倒计时跟同一开关。</summary>
    public void SetMarkerVisible(bool visible)
    {
        _markerVisible = visible;
        if (_marker != null) _marker.SetVisualVisible(visible);
        for (int i = 0; i < _pendingReleases.Count; i++)
        {
            var label = _pendingReleases[i].label;
            if (label != null) label.gameObject.SetActive(visible);
        }
    }

    public void ClearMarker()
    {
        if (_marker != null) _marker.Hide();
    }

    #endregion

    #region 选中物体

    /// <summary>当前被操作轴选中的物体（没选中就是 null）。</summary>
    public Transform Selected => _gizmo != null ? _gizmo.Target : null;

    /// <summary>
    /// 选点态左键按下：操作轴 → 物体 → 地面，按这个优先级依次尝试，命中一个就收手。
    /// <para>▍为什么把地面放最后：点到物体背后的地面会"既选中又设落点"，两个反馈叠一起很迷糊。</para>
    /// </summary>
    public void OnPointerLeftDown(Vector2 screenPos)
    {
        if (_gizmo != null && _gizmo.TryBeginDrag(screenPos)) return;

        if (TrySelect(screenPos)) return;

        if (TryPickScreenPoint(screenPos, out var point))
        {
            SetMarker(point);
            ClearSelection();   // 点空地 = 取消选中（与 Unity 场景视图同义）
            return;
        }

        Debug.Log("[导演] 左键没打中地面：机位可能朝天或超过 2000m");
    }

    /// <summary>
    /// 选点态右键：把当前选中单位的目标点设为点击的地面点，落点圆环同步显示该点。
    /// </summary>
    public void OnPointerRightDown(Vector2 screenPos)
    {
        if (_gizmo != null && _gizmo.IsDragging) return;

        Transform unit = Selected;
        if (unit == null)
        {
            Debug.LogWarning("[导演] 还没选中场上单位：左键点单位后再右键下令");
            return;
        }

        if (!TryPickScreenPoint(screenPos, out var point))
        {
            Debug.LogWarning("[导演] 右键没打中地面：机位可能朝天或超过 2000m");
            return;
        }

        SetMarker(point);
        Vector3 target = MarkerPoint;

        var enemy = unit.GetComponentInParent<EnemyController>();
        if (enemy != null)
        {
            enemy.SetNavDestination(target);
        }
        else
        {
            var npc = unit.GetComponentInParent<NPCWalk>();
            if (npc != null)
            {
                npc.SetDirectorDestination(target);
            }
            else
            {
                var spec = unit.GetComponentInParent<SpecUnitController>();
                if (spec == null)
                {
                    Debug.LogWarning($"[导演] {unit.name} 没有可设置目标点的移动组件");
                    return;
                }
                spec.SetNavDestination(target);
            }
        }

        Debug.Log($"[导演] {unit.name} 目标点 → {target:F2}");
    }

    /// <summary>屏幕点 → 场景物体。地面层不参与选中（那是落点），只点到空地返回 false。</summary>
    public bool TrySelect(Vector2 screenPos)
    {
        if (_camera == null || _controller == null) return false;

        Ray ray = _camera.ScreenPointToRay(screenPos);
        RaycastHit[] hits = Physics.RaycastAll(ray, PickDistance);
        if (hits.Length == 0) return false;

        int groundMask = _controller.GroundMask;
        Transform best = null;
        float bestDistance = float.MaxValue;

        for (int i = 0; i < hits.Length; i++)
        {
            RaycastHit hit = hits[i];
            // 触发器基本都是技能/关卡判定区，拖走它会连着一片逻辑一起坏
            if (hit.collider == null || hit.collider.isTrigger) continue;
            if (hit.distance >= bestDistance) continue;
            if ((groundMask & (1 << hit.collider.gameObject.layer)) != 0) continue;

            best = ResolveSelectRoot(hit.collider.transform);
            bestDistance = hit.distance;
        }

        if (best == null) return false;

        SelectObject(best);
        return true;
    }

    public void SelectObject(Transform target)
    {
        if (_gizmo == null) return;
        _gizmo.Select(target);
        if (target != null) Debug.Log($"[导演] 选中 {target.name}");
    }

    public void ClearSelection()
    {
        if (_gizmo != null) _gizmo.Clear();
    }

    /// <summary>
    /// 命中碰撞体 → 真正该整体搬动的根。直接拖子碰撞体会把模型拽散、把动画/寻路撇下。
    /// <para>▍顺序按"谁拥有位姿"排：<see cref="NavMeshAgent"/> / <see cref="CharacterController"/> 才是单位位姿的持有者，
    /// 先认它们；本项目的 <see cref="IActor"/> 可能挂在子物体上，放后面。
    /// 刚体放最后才查——敌人身上常挂着零件刚体，先命中会只拖走一个部件。</para>
    /// </summary>
    private static Transform ResolveSelectRoot(Transform hit)
    {
        var agent = hit.GetComponentInParent<NavMeshAgent>();
        if (agent != null) return agent.transform;

        var controller = hit.GetComponentInParent<CharacterController>();
        if (controller != null) return controller.transform;

        var actor = hit.GetComponentInParent<IActor>();
        if (actor is Component component) return component.transform;

        var body = hit.GetComponentInParent<Rigidbody>();
        if (body != null) return body.transform;

        return hit;
    }

    #endregion

    #region 生成

    /// <summary>在落点生成白名单里的单位。成员端不生成（与 <c>WaveManager.CreatUnit</c> 同一口径）。</summary>
    public GameObject SpawnUnit(GameObject prefab)
    {
        if (prefab == null)
        {
            Debug.LogWarning("[导演] 没选单位预制体");
            return null;
        }
        if (!HasMarker)
        {
            Debug.LogWarning("[导演] 还没设落点：Tab 解锁鼠标后左键点地面");
            return null;
        }
        if (BattleManager.Instance != null && BattleManager.Instance.IsNetMember)
        {
            Debug.LogWarning("[导演] 联机成员端不生成单位（号段归房主）");
            return null;
        }

        Vector3 pos = FpsHelper.GetNavMeshPoint(MarkerPoint);

        var parent = ActorsManager.Instance != null ? ActorsManager.Instance.transform : null;
        float yaw = _controller != null ? _controller.transform.eulerAngles.y : 0f;
        var go = Object.Instantiate(prefab, pos, Quaternion.Euler(0f, yaw, 0f), parent);
        go.name = prefab.name;

        // 出生延迟清 0：PV 布景等不起站立动画（与 WaveManager.CreatUnit 的 IsFixed 同口径）
        var ai = go.GetComponent<I_AIController>();
        if (ai != null) ai.BirthDuration = 0f;
        var actor = go.GetComponent<IActor>();
        if (actor != null) actor.IsFixed = true;

        Debug.Log($"[导演] 生成 {go.name} @ {pos}");
        SelectObject(go.transform);
        return go;
    }

    /// <summary>
    /// 在落点释放一次战备（走契约层，不碰 <c>AirdropController</c> 的私有交互链）。
    /// <para>▍设了 <see cref="AirdropDelay"/> 就先等再释放；落点拖拽松手后会被清掉，所以这里先把它存下来。</para>
    /// </summary>
    public void ReleaseAirdrop(AirdropData_SO data)
    {
        if (data == null)
        {
            Debug.LogWarning("[导演] 未选战备");
            return;
        }
        if (!HasMarker)
        {
            Debug.LogWarning("[导演] 还没设落点：Tab 解锁鼠标后左键点地面");
            return;
        }

        Vector3 point = MarkerPoint;
        if (_airdropDelay <= 0f)
        {
            ReleaseAirdropAt(point, data);
            return;
        }

        Debug.Log($"[导演] 战备 {data.showName}({data.ID}) 将在 {_airdropDelay:0.0}s 后释放 @ {point:F2}");
        var pending = new PendingRelease
        {
            data = data,
            point = point,
            remaining = _airdropDelay,
            label = CreateCountdown(point),
        };
        _pendingReleases.Add(pending);
        pending.routine = StartCoroutine(ReleaseAirdropDelayed(pending));
    }

    /// <summary>倒计时按 <c>Time.deltaTime</c> 走，所以导演倍率会一起缩放、暂停会冻住。</summary>
    private IEnumerator ReleaseAirdropDelayed(PendingRelease pending)
    {
        while (pending.remaining > 0f)
        {
            UpdateCountdown(pending);
            yield return null;
            pending.remaining -= Time.deltaTime;
        }

        _pendingReleases.Remove(pending);
        DestroyCountdown(pending);
        ReleaseAirdropAt(pending.point, pending.data);
    }

    private void ReleaseAirdropAt(Vector3 point, AirdropData_SO data)
    {
        BattleHub.Current.ReleaseAirdrop(point, data.ID);
        Debug.Log($"[导演] 释放战备 {data.showName}({data.ID}) @ {point:F2}");
    }

    #region 战备倒计时

    /// <summary>落点上方的世界空间倒计时（朝向相机），单条释放一个。</summary>
    private TextMeshPro CreateCountdown(Vector3 point)
    {
        var go = new GameObject("DirectorAirdropCountdown", typeof(TextMeshPro));
        var label = go.GetComponent<TextMeshPro>();
        label.fontSize = CountdownFontSize;
        label.alignment = TextAlignmentOptions.Center;
        label.color = CountdownColor;
        label.raycastTarget = false;

        var t = go.transform;
        t.position = point + Vector3.up * CountdownHeight;
        FaceCamera(t);
        go.SetActive(_markerVisible);
        return label;
    }

    private void UpdateCountdown(PendingRelease pending)
    {
        if (pending.label == null) return;

        // 只在显示值变化时重拼字符串：每帧拼一次会有 GC 压力
        int tenth = Mathf.Max(0, Mathf.CeilToInt(pending.remaining * 10f));
        if (tenth != pending.shownTenth)
        {
            pending.shownTenth = tenth;
            pending.label.text = $"{tenth * 0.1f:0.0}s";
        }
        FaceCamera(pending.label.transform);
    }

    private void FaceCamera(Transform t)
    {
        if (_camera == null) return;
        t.rotation = _camera.transform.rotation;
    }

    private static void DestroyCountdown(PendingRelease pending)
    {
        if (pending.label == null) return;
        Destroy(pending.label.gameObject);
        pending.label = null;
    }

    /// <summary>停止排队中的释放并收掉倒计时（退出导演 / 组件销毁时）。</summary>
    private void ClearPendingReleases()
    {
        for (int i = 0; i < _pendingReleases.Count; i++)
        {
            var pending = _pendingReleases[i];
            if (pending.routine != null) StopCoroutine(pending.routine);
            DestroyCountdown(pending);
        }
        _pendingReleases.Clear();
    }

    #endregion

    #endregion
}
}
