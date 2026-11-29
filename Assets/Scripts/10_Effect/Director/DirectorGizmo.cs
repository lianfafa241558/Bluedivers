using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Rendering;
using FPSGame.Gameplay;

namespace FPSGame.Effect
{
/// <summary>
/// 导演模式的物体操作轴（简化版 Unity 场景视图 Gizmo）：三轴平移 + 三环旋转。
/// <para>键位在 <c>FreeCameraWnd_Director</c>：W 移动 / E 旋转 / R 来回切，只在解锁鼠标的选点态生效。</para>
///
/// <para>▍为什么拾取不用 Collider：手柄要随相机距离缩放，用**屏幕像素距离**判定才和看到的粗细一致，
/// 也免得和场景的碰撞层/触发器打架。</para>
/// </summary>
[AddComponentMenu("特效/导演操作轴")]
public class DirectorGizmo : MonoBehaviour
{
    public enum Tool
    {
        Move = 0,
        Rotate = 1,
    }

    private const int RingSegments = 48;
    private const float PickPixels = 14f;

    private static readonly Color[] AxisColors =
    {
        new(0.95f, 0.28f, 0.28f, 1f),
        new(0.35f, 0.95f, 0.40f, 1f),
        new(0.35f, 0.60f, 1f, 1f),
    };

    private static readonly Color ActiveColor = new(1f, 0.92f, 0.30f, 1f);

    private Camera _camera;
    private readonly LineRenderer[] _axes = new LineRenderer[3];
    private readonly LineRenderer[] _rings = new LineRenderer[3];

    private Transform _target;
    private Tool _tool = Tool.Move;
    private bool _visible;
    /// <summary>外部（导演状态机）是否允许显示。选中时也尊重它，避免接管相机期间突然冒出操作轴。</summary>
    private bool _visibleAllowed = true;

    private int _dragAxis = -1;
    /// <summary>按下时的工具。拖拽中允许按 R 切换，但本次拖拽必须沿用按下时的模式。</summary>
    private Tool _dragTool = Tool.Move;
    private Vector3 _dragOrigin;
    private Vector3 _dragStartPos;
    private Quaternion _dragStartRot;
    private Vector3 _dragBasePoint;
    private float _dragStartAngle;
    private Rigidbody _dragBody;
    private bool _dragBodyKinematic;
    private NavMeshAgent _dragAgent;
    private CharacterController _dragController;

    public bool HasTarget => _target != null;

    public Transform Target => _target;

    public Tool CurrentTool => _tool;

    public bool IsDragging => _dragAxis >= 0;

    #region 装配

    public void Init(Camera camera)
    {
        _camera = camera;
        BuildLines();
    }

    private void OnDestroy()
    {
        EndDrag();
        for (int i = 0; i < 3; i++)
        {
            if (_axes[i] != null) Destroy(_axes[i].material);
            if (_rings[i] != null) Destroy(_rings[i].material);
        }
    }

    private void BuildLines()
    {
        var shader = Shader.Find("Universal Render Pipeline/Unlit");
        if (!shader) shader = Shader.Find("Sprites/Default");
        if (!shader)
        {
            Debug.LogError("[导演] 操作轴找不到可用的线条 shader");
            return;
        }

        for (int i = 0; i < 3; i++)
        {
            _axes[i] = CreateLine("Axis" + i, shader, AxisColors[i], 2, 2);
            _rings[i] = CreateLine("Ring" + i, shader, AxisColors[i], RingSegments + 1, 0);
        }

        SetAllActive(false);
    }

    private LineRenderer CreateLine(string goName, Shader shader, Color color, int count, int caps)
    {
        var go = new GameObject(goName);
        go.transform.SetParent(transform, false);

        var line = go.AddComponent<LineRenderer>();
        line.useWorldSpace = true;
        line.positionCount = count;
        line.material = new Material(shader) { hideFlags = HideFlags.DontSave };
        line.startColor = color;
        line.endColor = color;
        line.shadowCastingMode = ShadowCastingMode.Off;
        line.receiveShadows = false;
        line.numCapVertices = caps;
        line.textureMode = LineTextureMode.Stretch;
        ApplyColor(line, color);
        return line;
    }

    private static void ApplyColor(LineRenderer line, Color color)
    {
        line.startColor = color;
        line.endColor = color;
        var mat = line.material;
        if (mat == null) return;
        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
    }

    #endregion

    #region 选中 / 工具

    public void Select(Transform target)
    {
        _target = target;
        _visible = _visibleAllowed && target != null;
        SetAllActive(false);
        if (_visible) LateUpdate();
    }

    public void Clear()
    {
        EndDrag();
        _target = null;
        _visible = false;
        SetAllActive(false);
    }

    /// <summary>只切显隐、保留选中目标（离开选点态时藏起来，回选点态原样出来）。</summary>
    public void SetVisible(bool visible)
    {
        if (!visible) EndDrag();
        _visibleAllowed = visible;
        _visible = visible && _target != null;
        if (!visible) SetAllActive(false);
    }

    public void ToggleTool() => SetTool(_tool == Tool.Move ? Tool.Rotate : Tool.Move);

    public void SetTool(Tool tool)
    {
        _tool = tool;
        RefreshToolHighlight();
    }

    private void RefreshToolHighlight()
    {
        for (int i = 0; i < 3; i++)
        {
            ApplyColor(_axes[i], AxisColors[i]);
            ApplyColor(_rings[i], AxisColors[i]);
        }

        // 正在拖的那根轴才高亮（用 _dragTool：拖到一半切换工具时高亮不能跟错）
        if (_dragAxis < 0) return;
        var line = _dragTool == Tool.Move ? _axes[_dragAxis] : _rings[_dragAxis];
        ApplyColor(line, ActiveColor);
    }

    #endregion

    #region 视觉

    private void LateUpdate()
    {
        // 拖拽必须在 LateUpdate 落位：玩家/AI 的 Update 每帧都会回写位姿与朝向
        // （角色控制器按鼠标位移转、第三人称朝相机 yaw 插值），晚一帧写才不会被立刻盖掉
        if (_dragAxis >= 0) ApplyDrag();

        if (!_visible || _target == null)
        {
            SetAllActive(false);
            return;
        }

        float size = CurrentSize;
        Vector3 origin = _target.position;
        bool moveMode = _tool == Tool.Move;

        for (int i = 0; i < 3; i++)
        {
            Vector3 axis = AxisVector(i);
            _axes[i].gameObject.SetActive(moveMode);
            _rings[i].gameObject.SetActive(!moveMode);

            if (moveMode)
            {
                float w = size * 0.025f;
                _axes[i].startWidth = w;
                _axes[i].endWidth = w;
                _axes[i].SetPosition(0, origin);
                _axes[i].SetPosition(1, origin + axis * size);
            }
            else
            {
                float w = size * 0.02f;
                _rings[i].startWidth = w;
                _rings[i].endWidth = w;
                Basis(axis, out var u, out var v);
                float radius = size * 0.85f;
                for (int s = 0; s <= RingSegments; s++)
                {
                    float a = s * Mathf.PI * 2f / RingSegments;
                    _rings[i].SetPosition(s, origin + (u * Mathf.Cos(a) + v * Mathf.Sin(a)) * radius);
                }
            }
        }
    }

    private void SetAllActive(bool active)
    {
        for (int i = 0; i < 3; i++)
        {
            if (_axes[i] != null) _axes[i].gameObject.SetActive(active);
            if (_rings[i] != null) _rings[i].gameObject.SetActive(active);
        }
    }

    /// <summary>屏幕空间恒定大小：远处不至于看不见、近处不至于糊满屏。</summary>
    private float CurrentSize
    {
        get
        {
            if (_camera == null || _target == null) return 1f;
            float distance = Vector3.Distance(_camera.transform.position, _target.position);
            return Mathf.Clamp(distance * 0.12f, 0.5f, 6f);
        }
    }

    private static Vector3 AxisVector(int index) => index switch
    {
        0 => Vector3.right,
        1 => Vector3.up,
        _ => Vector3.forward,
    };

    private static void Basis(Vector3 axis, out Vector3 u, out Vector3 v)
    {
        Vector3 reference = Mathf.Abs(Vector3.Dot(axis, Vector3.up)) > 0.9f ? Vector3.right : Vector3.up;
        u = Vector3.ProjectOnPlane(reference, axis).normalized;
        v = Vector3.Cross(axis, u).normalized;
    }

    #endregion

    #region 拖拽

    /// <summary>按下时判定是否点在某根操作轴上；命中就接管后续拖拽。</summary>
    public bool TryBeginDrag(Vector2 screenPos)
    {
        if (_target == null || _camera == null || _dragAxis >= 0) return false;

        bool moveMode = _tool == Tool.Move;
        float best = PickPixels;
        int bestAxis = -1;

        for (int i = 0; i < 3; i++)
        {
            float distance = moveMode ? ScreenDistanceToAxis(i, screenPos) : ScreenDistanceToRing(i, screenPos);
            if (distance < best)
            {
                best = distance;
                bestAxis = i;
            }
        }

        if (bestAxis < 0) return false;

        Vector3 axis = AxisVector(bestAxis);
        if (!RayPlane(_target.position, axis, screenPos, out var hit))
        {
            // 视线几乎与轴所在平面平行（正对着轴看）⇒ 这一步没法算位移，直接不接管
            return false;
        }

        _dragAxis = bestAxis;
        _dragTool = _tool;
        _dragOrigin = _target.position;
        _dragStartPos = _target.position;
        _dragStartRot = _target.rotation;

        if (moveMode) _dragBasePoint = hit;
        else _dragStartAngle = AngleOn(_dragOrigin, axis, hit);

        CacheDriver();
        RefreshToolHighlight();
        // 一句日志交代这次拖的是谁、摁住了哪些驱动：拖不动时看这行就能判断是"选错根"还是"驱动没摁住"
        Debug.Log($"[导演] 拖拽 {_target.name} · {(_dragTool == Tool.Move ? "移动" : "旋转")} · " +
                  $"CC={_dragController != null} Agent={_dragAgent != null} RB={_dragBody != null}");
        return true;
    }

    private void Update()
    {
        if (_dragAxis < 0) return;

        // 与按下走同一个键位（Fire 可能被玩家改绑到键盘），不能硬判 Input.GetMouseButton(0)
        if (!InputManager.Get(InputState.Fire)) EndDrag();
    }

    private void ApplyDrag()
    {
        if (_target == null)
        {
            EndDrag();
            return;
        }

        Vector3 axis = AxisVector(_dragAxis);

        if (_dragTool == Tool.Move)
        {
            if (!RayPlane(_dragOrigin, axis, Input.mousePosition, out var hit)) return;
            float delta = Vector3.Dot(hit - _dragBasePoint, axis);
            _target.position = _dragStartPos + axis * delta;
        }
        else
        {
            if (!RayPlane(_dragOrigin, axis, Input.mousePosition, out var hit)) return;
            float angle = AngleOn(_dragOrigin, axis, hit) - _dragStartAngle;
            _target.rotation = Quaternion.AngleAxis(angle, axis) * _dragStartRot;
        }
    }

    public void EndDrag()
    {
        if (_dragAxis < 0) return;

        RestoreDriver();
        _dragAxis = -1;
        RefreshToolHighlight();
    }

    /// <summary>
    /// 拖拽期间把"位姿的持有者"先摁住，松手再交还。
    /// <para>▍为什么非要动它们：这三类驱动都会在拖拽中把物体拽回去 ——
    /// ① <see cref="CharacterController"/>：内部位姿不跟随 <c>transform.position</c> 的外部写入，
    /// 下一次 <c>Move</c> 会把它弹回原处（玩家"拖不动"就是这个）；
    /// ② <see cref="NavMeshAgent"/>：启用状态下按内部位姿写 transform；停用再启用时也会把 transform 掰回内部位置；
    /// ③ <see cref="Rigidbody"/>：非运动学刚体由物理结算位置。</para>
    /// </summary>
    private void CacheDriver()
    {
        // 选中目标可能是"刚体根"/"Agent 根"/"CC 根"，驱动组件不一定是同一个：上下都找一遍
        _dragBody = _target.GetComponentInParent<Rigidbody>();
        if (_dragBody == null) _dragBody = _target.GetComponentInChildren<Rigidbody>();
        if (_dragBody != null)
        {
            _dragBodyKinematic = _dragBody.isKinematic;
            _dragBody.isKinematic = true;
        }

        _dragAgent = _target.GetComponentInParent<NavMeshAgent>();
        if (_dragAgent == null) _dragAgent = _target.GetComponentInChildren<NavMeshAgent>();
        if (_dragAgent != null) _dragAgent.enabled = false;

        _dragController = _target.GetComponentInParent<CharacterController>();
        if (_dragController == null) _dragController = _target.GetComponentInChildren<CharacterController>();
        if (_dragController != null) _dragController.enabled = false;
    }

    private void RestoreDriver()
    {
        if (_dragBody != null)
        {
            _dragBody.isKinematic = _dragBodyKinematic;
            _dragBody = null;
        }

        if (_dragController != null)
        {
            // ⚠ 与 PlayerController 的传送口径一致：先 SyncTransforms 让物理场景认下新位置，再启用 CC，
            // 否则 CC 会按它内部记着的旧位姿重新落位（松手瞬间被弹回原处）
            Physics.SyncTransforms();
            _dragController.enabled = true;
            _dragController = null;
        }

        if (_dragAgent != null)
        {
            // ⚠ 顺序不能反：`enabled = true` 的瞬间 Unity 会把 transform 掰回 Agent 内部记着的旧位置，
            // 所以必须在启用**之前**记下拖到的位置，启用之后再 Warp 回去（否则松手就"弹回原处"= 看起来完全不能移动）
            Transform agentTransform = _dragAgent.transform;
            Vector3 finalPos = agentTransform.position;
            _dragAgent.enabled = true;
            // Warp 只在"已启用 + 目标点贴着导航网格"时生效；拖到网格外就退回直接写位置（该单位本来也要靠投影兜底）
            if (!_dragAgent.Warp(finalPos)) agentTransform.position = finalPos;
            _dragAgent = null;
        }
    }

    #endregion

    #region 数学

    private bool RayPlane(Vector3 pointOnPlane, Vector3 normal, Vector2 screenPos, out Vector3 hit)
    {
        hit = default;
        Ray ray = _camera.ScreenPointToRay(screenPos);
        float denom = Vector3.Dot(normal, ray.direction);
        if (Mathf.Abs(denom) < 1e-4f) return false;

        float t = Vector3.Dot(pointOnPlane - ray.origin, normal) / denom;
        if (t <= 0f) return false;

        hit = ray.origin + ray.direction * t;
        return true;
    }

    private static float AngleOn(Vector3 center, Vector3 axis, Vector3 point)
    {
        Vector3 v = Vector3.ProjectOnPlane(point - center, axis);
        if (v.sqrMagnitude < 1e-6f) return 0f;

        Basis(axis, out var u, out var w);
        v.Normalize();
        return Mathf.Atan2(Vector3.Dot(v, w), Vector3.Dot(v, u)) * Mathf.Rad2Deg;
    }

    private float ScreenDistanceToAxis(int index, Vector2 screenPos)
    {
        Vector3 origin = _target.position;
        Vector3 a = _camera.WorldToScreenPoint(origin);
        Vector3 b = _camera.WorldToScreenPoint(origin + AxisVector(index) * CurrentSize);
        if (a.z <= 0f || b.z <= 0f) return float.MaxValue;
        return DistanceToSegment(screenPos, a, b);
    }

    private float ScreenDistanceToRing(int index, Vector2 screenPos)
    {
        var line = _rings[index];
        if (line == null) return float.MaxValue;

        float best = float.MaxValue;
        Vector3 prev = _camera.WorldToScreenPoint(line.GetPosition(0));
        for (int i = 1; i < line.positionCount; i++)
        {
            Vector3 cur = _camera.WorldToScreenPoint(line.GetPosition(i));
            if (prev.z > 0f && cur.z > 0f)
            {
                float d = DistanceToSegment(screenPos, prev, cur);
                if (d < best) best = d;
            }
            prev = cur;
        }
        return best;
    }

    private static float DistanceToSegment(Vector2 point, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float len2 = ab.sqrMagnitude;
        if (len2 < 1e-4f) return Vector2.Distance(point, a);
        float t = Mathf.Clamp01(Vector2.Dot(point - a, ab) / len2);
        return Vector2.Distance(point, a + ab * t);
    }

    #endregion
}
}
