using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using FPSGame.Core;
using FPSGame.Data;
using FPSGame.DayNightSystem;
using FPSGame.Effect;
using FPSGame.Gameplay;
using FPSGame.Managers;

namespace FPSGame.UI
{
/// <summary>
/// 自由相机窗口的导演部分：装配 <see cref="FPSGame.Effect.DirectorMode"/> 与面板、转发热键。
/// <para>⚠ 本分部同样**不能**定义 <c>Awake</c>/<c>OnEnable</c>（会顶掉 <see cref="Window"/> 的自注册）。</para>
/// </summary>
public partial class FreeCameraWnd
{
    private const string DirectorUnitDataPath = "GameData/DirectorUnitData";
    private const float PanelRefreshInterval = 0.2f;
    private const float ShotDoubleClickInterval = 0.3f;

    private DirectorMode _director;
    private TimeProgressionModule _timeProgression;
    private bool _timeModeSaved;
    private bool _timeModeBefore;
    private bool _timeWarned;

    /// <summary>面板本体在 prefab 里（静态结构可手改），这里只要引用。</summary>
    [InspectorName("导演面板")][SerializeField] private DirectorPanel _panel;

    private float _nextPanelRefresh;
    private bool _cameraOverride;
    /// <summary>当前是否处于导演模式（= 开窗时 / 开窗期间阶段为 Game 且已 Enter）。</summary>
    private bool _directorActive;
    /// <summary>本次按住 Alt 已经用于"Alt+数字存档位"⇒ 不再抢去做相机微调（否则松手前一直接管相机）。</summary>
    private bool _altUsedForShot;
    private int _lastShotKey = -1;
    private float _lastShotKeyTime;

    /// <summary>首次开窗装配。挂在 <c>FirstShowWnd</c> 下执行，避开 <c>Awake</c> 禁令。</summary>
    private void InitDirector()
    {
        var cam = camera.GetComponent<Camera>();
        var controller = camera.GetComponent<FreeCameraController>();

        _director = gameObject.AddComponent<DirectorMode>();
        _director.Init(controller, cam);

        var unitData = ResSvc.Instance != null
            ? ResSvc.Instance.LoadObject<DirectorUnitData_SO>(DirectorUnitDataPath)
            : null;
        if (unitData == null)
        {
            Debug.LogWarning($"[导演] 找不到单位白名单 Resources/{DirectorUnitDataPath}.asset，单位列表为空");
        }

        if (_panel == null)
        {
            Debug.LogError("[导演] FreeCameraWnd.prefab 上没有挂 DirectorPanel，导演面板不可用");
            return;
        }

        _panel.Bind(unitData != null ? unitData.groups : null, LoadAirdrops());
        _panel.BindFov(_director.Fov);
        _panel.ShotClicked = index => _director.GotoShot(index);
        _panel.ShotDoubleClicked = index => _director.JumpToShot(index);
        _panel.PauseClicked = () => _director.TogglePause();
        _panel.SlowerClicked = () => _director.CycleRate(-1);
        _panel.FasterClicked = () => _director.CycleRate(1);
        _panel.BlendChanged = seconds => _director.SetBlendBase(seconds);
        _panel.SetBlendValue(_director.BlendBase);
        _panel.TimeChanged = OnTimeSliderChanged;
        _panel.FovChanged = fov => _director.SetFov(fov);
        _panel.AirdropDelayChanged = seconds => _director.SetAirdropDelay(seconds);
        _panel.BindAirdropDelay(_director.AirdropDelay);
        _panel.FollowClicked = () => _director.ToggleFollowSelected();

        // 列表拖到场景放置（Unity 场景视图那种手感）：拖拽中实时跟落点，松手才生成
        _panel.RowDragBegan = (data, screenPos) => _director.BeginPlacement();
        _panel.RowDragging = (data, screenPos) =>
        {
            if (IsPointerOverUI()) return;
            if (_director.TryPickScreenPoint(screenPos, out var point)) _director.SetMarker(point);
        };
        _panel.RowDragEnded = (data, screenPos) =>
        {
            _director.EndPlacement();

            // 松手还在面板上 = 取消
            bool overUI = IsPointerOverUI();
            Vector3 point = default;
            bool picked = !overUI && _director.TryPickScreenPoint(screenPos, out point);

            if (picked)
            {
                _director.SetMarker(point);
                if (data is GameObject prefab) _director.SpawnUnit(prefab);
                else if (data is AirdropData_SO airdrop) _director.ReleaseAirdrop(airdrop);
            }
            else if (!overUI)
            {
                Debug.Log("[导演] 拖拽松手没打中地面");
            }

            // 落点圆环只做"拖动中"的预览：松手即收，不给画面留残影
            // （Tab 点选设的落点不走这里，仍会显示到下次清除）
            _director.ClearMarker();
        };

        _panel.Refresh(_director);
        ApplyHudVisibility();   // 非战斗阶段开窗时面板默认就是关的
    }

    private static bool IsPointerOverUI()
        => EventSystem.current != null && EventSystem.current.IsPointerOverGameObject();

    private static List<AirdropData_SO> LoadAirdrops()
    {
        var result = new List<AirdropData_SO>();
        var dic = ResSvc.airdropDic;
        if (dic == null) return result;

        foreach (var kv in dic)
        {
            if (kv.Value != null) result.Add(kv.Value);
        }
        result.Sort((a, b) => a.ID.CompareTo(b.ID));
        return result;
    }

    /// <summary>导演工具（暂停/倍率/机位/生成）只在真正的战斗阶段可用。</summary>
    private static bool DirectorAllowed => GameRoot.GameState == GameStateEnum.Game;

    /// <summary>
    /// 按当前阶段进出导演模式。Enter/Exit 会改 timeScale 与玩家输入，所以非战斗阶段一律不进入；
    /// 开窗后阶段变化（打完回结算等）也靠每帧调它兜住。
    /// </summary>
    private void SyncDirectorState()
    {
        if (_director == null) return;   // 首次开窗前

        bool allowed = DirectorAllowed;
        if (allowed == _directorActive) return;
        _directorActive = allowed;

        if (allowed)
        {
            _director.Enter();
            if (_panel != null) _panel.Refresh(_director);
        }
        else _director.Exit();

        ApplyHudVisibility();
    }

    private void UpdateDirectorHotkeys()
    {
        // 非战斗阶段：只保留原来的自由相机键位（H/U/加速），导演那套热键全部不响应
        if (_director == null || !_directorActive) return;

        if (Input.GetKeyDown(KeyCode.Tab)) _director.TogglePointer();

        // 固定机位没有"出口"会让人以为卡死：F 随时回自由飞行（与 Unity Scene 视图的 F 同义）
        if (Input.GetKeyDown(KeyCode.F)) _director.EnterFly();

        bool altHeld = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
        if (Input.GetKeyDown(KeyCode.LeftAlt) || Input.GetKeyDown(KeyCode.RightAlt)) _altUsedForShot = false;

        // 1..9 单击过渡、双击直达；Alt+1..9 把当前位姿存进去（Shift 与自由视角的「下降」冲突，已让位）
        for (int i = 0; i < 9; i++)
        {
            if (!Input.GetKeyDown(KeyCode.Alpha1 + i)) continue;
            if (altHeld)
            {
                _director.SaveShot(i);
                _altUsedForShot = true;
                _lastShotKey = -1;
                continue;
            }

            float now = Time.unscaledTime;
            if (_lastShotKey == i && now - _lastShotKeyTime <= ShotDoubleClickInterval)
            {
                _director.JumpToShot(i);
                _lastShotKey = -1;
                continue;
            }

            _director.GotoShot(i);
            _lastShotKey = i;
            _lastShotKeyTime = now;
        }

        // 按住中键或 Alt 临时接管相机：固定机位微调、选点态转视角（松开回到该状态常态）
        // ⚠ 本次 Alt 已用于存档位就不再接管，避免"Alt+1 存档位"顺手把玩家输入收走
        bool cameraOverride = Input.GetMouseButton(2) || (altHeld && !_altUsedForShot);
        if (cameraOverride != _cameraOverride)
        {
            _cameraOverride = cameraOverride;
            _director.SetCameraOverride(cameraOverride);
        }

        if (Input.GetKeyDown(KeyCode.LeftBracket)) _director.CycleRate(-1);
        if (Input.GetKeyDown(KeyCode.RightBracket)) _director.CycleRate(1);
        if (Input.GetKeyDown(KeyCode.Comma)) _director.StepOneTick();

        // 生成/释放已统一走拖拽；只留一个"在已设置的落点上补生成"的快捷入口
        if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
            _director.SpawnUnit(_panel != null ? _panel.SelectedUnit : null);
        if (Input.GetKeyDown(KeyCode.Backspace))
            _director.ClearMarker();

        // 操作轴工具切换（W 移动 / E 旋转 / R 来回切）。
        // 只在选点态且没被中键/Alt 接管相机时生效：接管期间 WASD 是镜头移动，不能同时切工具
        var gizmo = _director.Gizmo;
        if (gizmo != null && _director.State == DirectorState.Pointer && !_cameraOverride)
        {
            if (Input.GetKeyDown(KeyCode.W)) gizmo.SetTool(DirectorGizmo.Tool.Move);
            if (Input.GetKeyDown(KeyCode.E)) gizmo.SetTool(DirectorGizmo.Tool.Rotate);
            if (Input.GetKeyDown(KeyCode.R)) gizmo.ToggleTool();
        }

        // 只有指针态吃左键；点面板不能穿透。
        // 优先级在 DirectorMode 里分派：操作轴 → 选中物体 → 地面落点
        if (_director.State == DirectorState.Pointer && InputManager.GetDown(InputState.Fire))
        {
            if (!IsPointerOverUI()) _director.OnPointerLeftDown(Input.mousePosition);
        }

        // 右键：给当前选中单位下令，面板区域不响应
        if (_director.State == DirectorState.Pointer && Input.GetMouseButtonDown(1))
        {
            if (!IsPointerOverUI()) _director.OnPointerRightDown(Input.mousePosition);
        }
    }

    /// <summary>开窗时解析当前场景的昼夜时间模块；跨场景重开时重新找，找不到只警告一次。</summary>
    private void ResolveTimeProgression()
    {
        if (_timeProgression != null) return;

        var modules = FindObjectsByType<TimeProgressionModule>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        if (modules.Length == 0)
        {
            if (!_timeWarned) Debug.LogWarning("[自由相机] 当前场景没有 TimeProgressionModule，时间滑块不可用");
            _timeWarned = true;
            return;
        }

        _timeProgression = modules[0];
        _timeWarned = false;
        if (_panel != null) _panel.BindTime(_timeProgression.CycleDurationSecond, _timeProgression.CurrentTime);
    }

    /// <summary>开窗切到累加模式，关窗还原开窗前的模式。</summary>
    private void SetTimeAccumulation(bool on)
    {
        if (!on && _timeProgression == null)
        {
            _timeModeSaved = false;
            return;
        }

        ResolveTimeProgression();
        if (_timeProgression == null) return;

        if (on)
        {
            if (!_timeModeSaved)
            {
                _timeModeBefore = _timeProgression.UseDeltaTimeAccumulation;
                _timeModeSaved = true;
            }
            _timeProgression.UseDeltaTimeAccumulation = true;
            SyncTimeSlider();
            return;
        }

        if (!_timeModeSaved) return;
        _timeProgression.UseDeltaTimeAccumulation = _timeModeBefore;
        _timeModeSaved = false;
    }

    private void OnTimeSliderChanged(float seconds)
    {
        if (_timeProgression == null) return;
        _timeProgression.CurrentTime = seconds;
    }

    private void SyncTimeSlider()
    {
        if (_timeProgression == null || _panel == null || _panel.TimeDragging) return;
        _panel.SetTimeValue(_timeProgression.CurrentTime);
    }

    private void RefreshDirectorPanel()
    {
        if (_panel == null || _director == null || !_directorActive) return;
        if (Time.unscaledTime < _nextPanelRefresh) return;
        _nextPanelRefresh = Time.unscaledTime + PanelRefreshInterval;
        _panel.Refresh(_director);
        SyncTimeSlider();
        if (!_panel.FovDragging) _panel.SetFovValue(_director.Fov);
    }
}
}
