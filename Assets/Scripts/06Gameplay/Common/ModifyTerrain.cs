using System.Collections;
using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.MapUtils;
using FPSGame.Attributes;
using UnityEngine;
using FPSGame.Utils;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace FPSGame.Gameplay
{

/// <summary>
/// 运行时挖坑与附加地形修改。
/// </summary>
[AddComponentMenu("特效/地形修改")]
//[ExecuteAlways]
public class ModifyTerrain : MonoBehaviour
{
    /// <summary>[Gizmos] 判定"物体已落在自己的地面上"的最大高差（米）。
    /// <para>超过它就认为向下射线打到了别处（典型：在 Prefab Mode 里编辑时，射线会穿过空的预制体场景、
    /// 打到主场景的地形上，实测高差 60m），此时不该把框画到那个命中点上。</para></summary>
    private const float GizmoGroundSnapRange = 20f;

    [SerializeField]
    List<ModifyTerrainData> datas=new();

    /// <summary>
    /// 只刷硬度、不改高度：条目内形状范围内的地形被"炸实"，之后炸弹坑按 (1 - 硬度) 削浅。
    /// <para>与 <see cref="datas"/> 分开是刻意的：硬度是"地表属性"，而整平条目是"这次要不要压平"，
    /// 两者半径往往不同（例如平台 20m 整平、硬度圈 30m）。</para>
    /// </summary>
    [SerializeField]
    List<ModifyTerrainHardnessData> hardnessDatas = new();

    /// <summary>
    /// 只刷地表纹理（alphamap）的条目：把指定地形层在形状范围内刷到目标权重，高度与硬度都不动。
    /// <para>与 <see cref="datas"/> / <see cref="hardnessDatas"/> 分开：纹理是"地表外观"（营地沙地、巢穴、弹坑黑土等），
    /// 常常和整平/硬化各是一块范围。</para>
    /// </summary>
    [SerializeField]
    [InspectorName("纹理修改(alphamap)")]
    List<ModifyTerrainAlphaData> alphaDatas = new();

    [SerializeField]
    Terrain additionTerrain;
    [SerializeField]
    float transitionDistance=5;


    [SerializeField]
    [InspectorName("测试时使用，在start修改地形")]
    bool StartModify;

    [SerializeField]
    [InspectorName("等待地形生成完后再改")]
    private bool _waitForTerrainReady;

#if UNITY_EDITOR
    /// <summary>仅编辑器生效：打开后把 prefab 拖进场景时立即写地形，宣传片摆放用。</summary>
    [SerializeField]
    [InspectorName("编辑器摆放时直接应用")]
    private bool _applyInEditor;

    [SerializeField]
    [HideInInspector]
    private string _editorAppliedId;
#endif

    private void Awake()
    {
#if UNITY_EDITOR
        if (!Application.isPlaying) return;
#endif
        if(!StartModify) StartCoroutine(nameof(Modify));
    }
    private void Start()
    {
#if UNITY_EDITOR
        if (!Application.isPlaying) return;
#endif
        if (StartModify) StartCoroutine(nameof(Modify));
    }

#if UNITY_EDITOR
    private void OnEnable()
    {
        if (Application.isPlaying) return;
        ScheduleEditorApply();
    }

    private void OnValidate()
    {
        if (Application.isPlaying || PrefabUtility.IsPartOfPrefabAsset(this)) return;
        if (!_applyInEditor)
        {
            if (!string.IsNullOrEmpty(_editorAppliedId))
            {
                Undo.RecordObject(this, "清除编辑器地形应用标记");
                _editorAppliedId = string.Empty;
                EditorUtility.SetDirty(this);
            }
            return;
        }
        ScheduleEditorApply();
    }

    private void ScheduleEditorApply()
    {
        if (!_applyInEditor || PrefabUtility.IsPartOfPrefabAsset(this) || !gameObject.scene.IsValid()) return;
        EditorApplication.delayCall -= ApplyInEditor;
        EditorApplication.delayCall += ApplyInEditor;
    }

    private void ApplyInEditor()
    {
        if (this == null || Application.isPlaying || !_applyInEditor) return;
        if (PrefabUtility.IsPartOfPrefabAsset(this) || !gameObject.scene.IsValid()) return;

        string objectId = GlobalObjectId.GetGlobalObjectIdSlow(this).ToString();
        if (!string.IsNullOrEmpty(objectId) && _editorAppliedId == objectId) return;
        if (!ResolveEditorTerrain()) return;

        TerrainData terrainData = TerrainUtils.Main.terrainData;
        Undo.RecordObject(terrainData, "编辑器修改地形");
        Undo.RecordObject(transform, "编辑器修改地形");

        float y = TerrainUtils.WSToHeight(transform.position);
        if (additionTerrain)
        {
            Undo.RecordObject(additionTerrain.transform, "编辑器放置附加地形");
            var size = additionTerrain.terrainData.size.x * -0.5f;
            additionTerrain.transform.position = transform.position +
                                                 new Vector3(size, additionTerrain.transform.localPosition.y, size);
        }
        transform.position = new(transform.position.x, y, transform.position.z);

        foreach (var data in datas)
        {
            Vector3 pos = transform.TransformPoint(data.localPos);
            if (data.shape == ShapeType.Rectangle)
            {
                Vector2 outerHalfSize = data.GetOuterHalfSize();
                Vector2 innerHalfSize = data.GetInnerHalfSize(outerHalfSize);
                RunEditorCoroutine(TerrainUtils.ModifyHeightMapRect(pos, innerHalfSize, outerHalfSize, data.depth,
                    transform.eulerAngles.y, true, false, 0f, 0f, false));
                TerrainClearer.ClearInRectXZ(pos, outerHalfSize - Vector2.one * transitionDistance, TerrainClearTarget.All,
                    Vector2Int.one * -1, Vector2Int.one * -1);
            }
            else
            {
                RunEditorCoroutine(TerrainUtils.ModifyHeightMap(pos, data.innerRadius, data.outerRadius, data.depth,
                    data.shape, true, false, 0f, 0f, false));
                TerrainClearer.ClearInRadius(pos, data.outerRadius - transitionDistance, TerrainClearTarget.All,
                    Vector2Int.one * -1, Vector2Int.one * -1);
            }
        }

        if (additionTerrain)
        {
            Vector3 addSize = additionTerrain.terrainData.size;
            Vector3 addCenter = additionTerrain.transform.position +
                                new Vector3(addSize.x * 0.5f, 0f, addSize.z * 0.5f);
            Vector2 halfSize = new(addSize.x * 0.5f - transitionDistance, addSize.z * 0.5f - transitionDistance);
            TerrainClearer.ClearInRectXZ(addCenter, halfSize, TerrainClearTarget.All,
                Vector2Int.one * -1, Vector2Int.one * -1);
            RunEditorCoroutine(TerrainUtils.AdditionTerrain(additionTerrain, transitionDistance,
                360 - transform.eulerAngles.y, y, false));
            // 只隐藏、不销毁：进 Play 后地形会重新生成，运行时还要用这份源地形再合并一次。
            Undo.RecordObject(additionTerrain.gameObject, "隐藏附加地形");
            additionTerrain.gameObject.SetActive(false);
        }

        foreach (var hard in hardnessDatas)
        {
            if (hard.innerHardness <= 0f && hard.outerHardness <= 0f) continue;
            Vector3 pos = transform.TransformPoint(hard.localPos);
            Vector2 outerHalfSize = ResolveOuterHalfSize(hard.rectHalfSize, hard.outerRadius);
            Vector2 innerHalfSize = ResolveInnerHalfSize(hard.rectInnerHalfSize, hard.innerRadius, hard.outerRadius, outerHalfSize);
            TerrainUtils.StampHardness(TerrainUtils.WSToUV(pos), innerHalfSize, outerHalfSize,
                hard.shape, transform.eulerAngles.y, hard.innerHardness, hard.outerHardness);
        }

        //纹理放在高度/硬度之后：改高度会顺带按高度重算弹坑/陡坡那几层，这里再覆盖一遍才是策划要的最终外观
        foreach (var alpha in alphaDatas)
        {
            if (!TryGetAlphaLayerIndex(alpha.layer, out int layerIndex)) continue;
            var (innerHalfSize, outerHalfSize) = GetAlphaHalfSizes(alpha);
            RunEditorCoroutine(TerrainUtils.ModifyAlphaMap(transform.TransformPoint(alpha.localPos),
                innerHalfSize, outerHalfSize, layerIndex, alpha.weight, alpha.shape, transform.eulerAngles.y));
        }

        TerrainClearer.Flush();
        TerrainUtils.Main.Flush();
        EditorUtility.SetDirty(terrainData);
        EditorUtility.SetDirty(TerrainUtils.Main);

        if (!string.IsNullOrEmpty(objectId))
        {
            Undo.RecordObject(this, "记录编辑器地形应用");
            _editorAppliedId = objectId;
            EditorUtility.SetDirty(this);
        }
        Debug.Log($"[ModifyTerrain] 编辑器地形已应用：{gameObject.name}", gameObject);
    }

    private bool ResolveEditorTerrain()
    {
        MapRoot mapRoot = FindObjectOfType<MapRoot>();
        Terrain target = mapRoot ? mapRoot.terrain : Terrain.activeTerrain;
        if (!target)
        {
            Debug.LogWarning("[ModifyTerrain] 场景里没有可用 Terrain；编辑器直接应用跳过。", gameObject);
            return false;
        }
        if (TerrainUtils.Main != target) TerrainUtils.Main = target;
        return true;
    }

    private static void RunEditorCoroutine(IEnumerator routine)
    {
        while (routine.MoveNext())
        {
            if (routine.Current is IEnumerator nested) RunEditorCoroutine(nested);
        }
    }
#endif

    private IEnumerator Modify()
    {
        TerrainUtils.BeginStamp();
        try
        {
            yield return ModifyInternal();
        }
        finally
        {
            TerrainUtils.EndStamp();
        }
        Destroy(this);
    }

    private IEnumerator ModifyInternal()
    {
        // Instantiate 的 transform 位置在 Awake 之后才落到实例上，先等一帧再读位置。
        yield return null;

        // 手动摆在场景里的宣传片实例：等本局地形生成完再改，否则会被后续 SetHeights 覆盖。
        if (_waitForTerrainReady)
        {
            while (!FPSGame.GameContract.BattleHub.Current.IsPresent ||
                   !FPSGame.Data.BattleState.IsTerrainReady ||
                   !TerrainUtils.Main)
            {
                yield return null;
            }
        }

        float y = TerrainUtils.WSToHeight(transform.position);
        if (additionTerrain)
        {
            var size = additionTerrain.terrainData.size.x * -0.5f;
            additionTerrain.transform.position = transform.position + (new Vector3(size, additionTerrain.transform.localPosition.y, size));
        }

        transform.position = new(transform.position.x,y,transform.position.z);
        //if (additionTerrain) Debug.LogError("贴图,0的高度为"+ additionTerrain.WSToHeight(additionTerrain.GetPosition()+5*Vector3.one), gameObject);

        //Debug.LogError("修改高度" + transform.position);
        // ⚠ 这里必须是"战斗服务**已就位**"（= 老的 `BattleManager.Instance != null`），**不是** `IsStartBattle`：
        //   本方法由 Awake/Start 启动的协程调用，那时战斗往往还没开始、`BattleManager` 也还没注册
        //   ⇒ 用 `IsStartBattle` 会永远为 false（空对象），整段地形修改/清物体被跳过（2026-10-01 实际踩过）。
        if (FPSGame.GameContract.BattleHub.Current.IsPresent)
        {
            foreach (var data in datas)
            {
                Vector3 pos = transform.TransformPoint(data.localPos);
                //Debug.LogError("修改高度"+ pos+"  "+ data.outerRadius,gameObject);
                if (data.shape == ShapeType.Rectangle)
                {
                    //矩形：外框（淡化到 0 的位置、地表物清除范围）与内框（完全拉平的范围）各自可填，
                    //留空则按 内外半径 回落；按矩形而不是外接圆清除，避免多清掉区域外的树
                    Vector2 outerHalfSize = data.GetOuterHalfSize();
                    Vector2 innerHalfSize = data.GetInnerHalfSize(outerHalfSize);
                    //⚠ 矩形要跟着本物体的**世界 Y 旋转**：兴趣点/任务点实例在运行时会被随机旋转，
                    //   TransformPoint 只保证中心对；不把角度传下去的话矩形本身仍是世界轴对齐的，
                    //   4 条边就会拧成"风车"（每条位置对、方向错）
                    // 只压高度、不按新高度/坡度重算地表纹理：否则整平范围会被刷成低地/陡坡层（深色斑块）；
                    // 明确要刷纹理的场景走下方 alphaDatas 的 ModifyAlphaMap
                    yield return TerrainUtils.ModifyHeightMapRect(pos, innerHalfSize, outerHalfSize, data.depth,
                        transform.eulerAngles.y, true, false, 0f, 0f, false);
                    //过渡带（transitionDistance）里的树/石块也要清：否则它们会被抬/挖了一半，表现为半悬空
                    //⚠ TerrainClearer.ClearInRectXZ 目前只支持**轴对齐**矩形：物体带 Y 旋转时这块清除范围不会跟着转
                    TerrainClearer.ClearInRectXZ(pos, outerHalfSize - Vector2.one * transitionDistance, TerrainClearTarget.All,
                        Vector2Int.one * -1, Vector2Int.one * -1);
                }
                else
                {
                    //圆形/椭圆：内外半径都是"米"，形状直接透传给 TerrainUtils
                    yield return TerrainUtils.ModifyHeightMap(pos, data.innerRadius, data.outerRadius, data.depth, data.shape, true, false, 0f, 0f, false);
                    //弹坑范围内的地表物统一清除：树 + 石块（走"清除"语义，忽略可被摧毁白名单）+ 草花 + 悬崖覆盖物。
                    //石块必须一起清：地面被挖低之后，留在原地的石块会整块悬空（实测 167 处悬空就是这么来的）
                    TerrainClearer.ClearInRadius(pos, data.outerRadius - transitionDistance, TerrainClearTarget.All,
                        Vector2Int.one * -1, Vector2Int.one*-1);
                    //Debug.LogError("修改了地形" + gameObject);
                }
            }
            if (additionTerrain)
            {
                //附加地形是"角点=position、XZ=size"的方块，中心 = 角点 + 半尺寸（上面已把它摆到 transform.position 附近）
                //按矩形而非外接圆清除，避免多清掉区域外的树（附加地形未被旋转，轴对齐矩形判定是精确的）
                var addSize = additionTerrain.terrainData.size;
                Vector3 addCenter = additionTerrain.transform.position + new Vector3(addSize.x * 0.5f, 0f, addSize.z * 0.5f);
                // 附加地形改的是"矩形 + transitionDistance 过渡带"，清除范围要把过渡带一起算进去，
                // 否则过渡带里的树/石块会被抬/挖了一半，表现为半悬空
                Vector2 halfSize = new Vector2(addSize.x * 0.5f - transitionDistance, addSize.z * 0.5f - transitionDistance);
                //矩形范围内的地表物统一清除（树 + 石块 + 草花 + 悬崖覆盖物）
                TerrainClearer.ClearInRectXZ(addCenter, halfSize, TerrainClearTarget.All,
                    Vector2Int.one * -1, Vector2Int.one * -1);
                yield return TerrainUtils.AdditionTerrain(additionTerrain, transitionDistance, 360 - transform.eulerAngles.y, y, false);
                Destroy(additionTerrain.gameObject);
                //Debug.LogError("附加了地形" + gameObject);
            }

            //硬度单独一遍，放在所有改高度的操作之后：先刷后挖的话，这次的坑会被自己刚刷的硬度削弱
            foreach (var hard in hardnessDatas)
            {
                if (hard.innerHardness <= 0f && hard.outerHardness <= 0f) continue;
                Vector3 pos = transform.TransformPoint(hard.localPos);
                Vector2 outerHalfSize = ResolveOuterHalfSize(hard.rectHalfSize, hard.outerRadius);
                Vector2 innerHalfSize = ResolveInnerHalfSize(hard.rectInnerHalfSize, hard.innerRadius, hard.outerRadius, outerHalfSize);
                //矩形要跟着物体的世界 Y 旋转（与上面整平那条路同一个角度），否则硬化的范围和压平的范围会拧成风车
                TerrainUtils.StampHardness(TerrainUtils.WSToUV(pos), innerHalfSize, outerHalfSize,
                    hard.shape, transform.eulerAngles.y, hard.innerHardness, hard.outerHardness);
            }

            //纹理放在高度/硬度之后：改高度会顺带按高度重算弹坑/陡坡那几层，这里再覆盖一遍才是策划要的最终外观
            foreach (var alpha in alphaDatas)
            {
                if (!TryGetAlphaLayerIndex(alpha.layer, out int layerIndex)) continue;
                var (innerHalfSize, outerHalfSize) = GetAlphaHalfSizes(alpha);
                yield return TerrainUtils.ModifyAlphaMap(transform.TransformPoint(alpha.localPos),
                    innerHalfSize, outerHalfSize, layerIndex, alpha.weight, alpha.shape, transform.eulerAngles.y);
            }

            // 地形刚被改过：标脏 + 立刻兑现一次（跳过 4/s、8/s 限流与 RefreshInterval），
            // 一次性完成"树/草提交 + 树碰撞体重建 + NavMesh 重烘"，避免"地面已经变了、树和石块还悬在半空"
            TerrainClearer.MarkTerrainChanged();
            TerrainClearer.Flush();
        }
    }


    private void OnDrawGizmosSelected()
    {
        if (Application.isPlaying) return;
        int groundMask = LayerMask.GetMask("Ground");
        foreach (var data in datas)
        {
            var pos = transform.TransformPoint(data.localPos);

            //⚠ 框一律画在 pos（物体自身位置）上，不要画在"向下射线命中点"上：
            //  ① 在 Prefab Mode（隔离编辑预制体）里没有地形，射线会打到主场景的地形上——实测本预制体 pos.y=0，
            //     命中 TestScene 的 Terrain 于 y=60.59，于是整组框被画到 60m 高空，表现为"什么都没显示"；
            //  ② 运行时 ModifyHeightMap 用的中心就是 pos.xz（Y 只作基准高度），画在 pos 才与运行范围一致。
            //射线只用来判断"物体是否已经落在自己的地面上"（命中点与物体高差过大就当作打到别处），据此上色。
            bool onGround = Physics.Raycast(pos + Vector3.up * 100, Vector3.down, out var hit, 1000, groundMask)
                            && Mathf.Abs(hit.point.y - pos.y) <= GizmoGroundSnapRange;
            Gizmos.color = onGround ? Color.blue : Color.red;
            //内框 = "压完 depth 之后的那个平面"（比物体基准低 depth），与外圈的差值就是过渡带
            Vector3 height = Vector3.down * data.depth;

            if (data.shape == ShapeType.Rectangle)
            {
                //矩形跟着物体的 Y 旋转（与传给 ModifyHeightMapRect 的 transform.eulerAngles.y 一致），
                //所以用物体自己的 X / Z 轴来画，而不是世界轴
                Vector2 outerHalfSize = data.GetOuterHalfSize();
                //内框直接取参数（留空才按 内/外半径 比例回落）：画出来的就是实际"完全拉平"的范围
                Vector2 innerHalfSize = data.GetInnerHalfSize(outerHalfSize);
                DrawRect(pos, outerHalfSize);
                DrawRect(pos + height, innerHalfSize);
            }
            else
            {
                DrawCircle(pos, data.outerRadius, Vector3.up);
                DrawCircle(pos + height, data.innerRadius, Vector3.up);
                Gizmos.DrawLine(pos - data.outerRadius*transform.TransformDirection(Vector3.forward), pos + data.outerRadius * transform.TransformDirection(Vector3.forward));
                Gizmos.DrawLine(pos - data.outerRadius * transform.TransformDirection(Vector3.left), pos + data.outerRadius * transform.TransformDirection(Vector3.left));
                
                Gizmos.DrawLine(pos + height - data.innerRadius * transform.TransformDirection(Vector3.forward), pos + height + data.innerRadius * transform.TransformDirection(Vector3.forward));
                Gizmos.DrawLine(pos + height - data.innerRadius * transform.TransformDirection(Vector3.left), pos + height + data.innerRadius * transform.TransformDirection(Vector3.left));
            }

            if (!onGround)
            {
                //没落在自己的地面上：补一根 1m 竖线当锚点（红=射线没打到物体脚下的地面）
                Gizmos.DrawLine(pos, pos + Vector3.up);
            }
        }

        //硬度圈（只刷硬度那批）：绿色外框，方便和上面的整平框对齐检查
        Gizmos.color = Color.green;
        foreach (var hard in hardnessDatas)
        {
            var pos = transform.TransformPoint(hard.localPos);
            if (hard.shape == ShapeType.Rectangle) DrawRect(pos, ResolveOuterHalfSize(hard.rectHalfSize, hard.outerRadius));
            else DrawCircle(pos, hard.outerRadius, Vector3.up);
        }

        //纹理圈（只刷 alphamap 那批）：品红外框，和整平（蓝/红）、硬度（绿）区分
        Gizmos.color = Color.magenta;
        foreach (var alpha in alphaDatas)
        {
            var pos = transform.TransformPoint(alpha.localPos);
            if (alpha.shape == ShapeType.Rectangle) DrawRect(pos, GetAlphaHalfSizes(alpha).outerHalfSize);
            else DrawCircle(pos, alpha.outerRadius, Vector3.up);
        }


        /// <summary>画矩形四边。用物体自己的 X / Z 轴 ⇒ 物体带 Y 旋转时框跟着转（与 ModifyHeightMapRect 的算法一致）</summary>
        void DrawRect(Vector3 center, Vector2 halfSize)
        {
            Vector3 right = transform.right * halfSize.x;
            Vector3 forward = transform.forward * halfSize.y;
            Vector3 a = center - right - forward;
            Vector3 b = center + right - forward;
            Vector3 c = center + right + forward;
            Vector3 d = center - right + forward;
            Gizmos.DrawLine(a, b);
            Gizmos.DrawLine(b, c);
            Gizmos.DrawLine(c, d);
            Gizmos.DrawLine(d, a);
        }

        void DrawCircle(Vector3 center, float radius, Vector3 normal)
        {
            Vector3 forward = Vector3.Cross(normal, Vector3.right);
            if (forward.magnitude < 0.01f)
            {
                forward = Vector3.Cross(normal, Vector3.forward);
            }

            for (int i = 0; i < 16; i++)
            {
                float angle1 = (float)i / 16 * Mathf.PI * 2f;
                float angle2 = (float)(i + 1) / 16 * Mathf.PI * 2f;

                Vector3 point1 = center + (Quaternion.AngleAxis(angle1 * Mathf.Rad2Deg, normal) * forward).normalized * radius;
                Vector3 point2 = center + (Quaternion.AngleAxis(angle2 * Mathf.Rad2Deg, normal) * forward).normalized * radius;

                Gizmos.DrawLine(point1, point2);
            }
        }
    }

    [System.Serializable]
    struct ModifyTerrainData
    {
        public Vector3 localPos;
        public ShapeType shape;
        [Compare("shape", (int)ShapeType.Circle, CompareOperate.Equal)]
        public int innerRadius;
        [Compare("shape", (int)ShapeType.Circle, CompareOperate.Equal)]
        public int outerRadius;

        [InspectorName("矩形内半尺寸(X,Z)")]
        [Compare("shape", (int)ShapeType.Rectangle, CompareOperate.Equal)]
        public Vector2 rectInnerHalfSize;
        [InspectorName("矩形外半尺寸(X,Z)")]
        [Compare("shape",(int)ShapeType.Rectangle,CompareOperate.Equal)]
        public Vector2 rectHalfSize;

        public float depth;
        /// <summary>
        /// 取矩形的**外框** XZ 半长（米）：地形改动/淡化到 0 的位置，同时决定地表物清除范围。
        /// <para>逐轴回落：某个分量 &lt;= 0 时该轴用 <see cref="outerRadius"/>，
        /// 这样"只填一轴"也能表达出来，并兼容项目里"矩形只给一个半长度"的惯例（Actor.shape）。</para>
        /// </summary>
        public Vector2 GetOuterHalfSize() => ResolveOuterHalfSize(rectHalfSize, outerRadius);

        /// <summary>
        /// 取矩形的**内框** XZ 半长（米）：该范围内地形完全按目标高度拉平。
        /// <para>逐轴回落：某个分量 &lt;= 0 时该轴按 外框 × (内半径 / 外半径) 推导，
        /// 与圆形的"内圈 = 外圈 × 内/外比例"语义一致。</para>
        /// </summary>
        /// <param name="outerHalfSize">外框半长（米），由 <see cref="GetOuterHalfSize"/> 给出</param>
        public Vector2 GetInnerHalfSize(Vector2 outerHalfSize)
            => ResolveInnerHalfSize(rectInnerHalfSize, innerRadius, outerRadius, outerHalfSize);
    }

    /// <summary>
    /// 只刷硬度的条目：不改高度，只把这块地表"炸实"，让之后的炸弹坑按 (1 - 硬度) 削浅。
    /// <para>⚠ 与 <see cref="ModifyTerrainData"/> 分开是刻意的：整平可能这次不做（改高度会被存档/回放影响），
    /// 但地表被压实的既成事实要保留，两者半径也常常不同。</para>
    /// </summary>
    [System.Serializable]
    struct ModifyTerrainHardnessData
    {
        public Vector3 localPos;
        public ShapeType shape;
        [Compare("shape", (int)ShapeType.Circle, CompareOperate.Equal)]
        public int innerRadius;
        [Compare("shape", (int)ShapeType.Circle, CompareOperate.Equal)]
        public int outerRadius;

        [InspectorName("矩形内半尺寸(X,Z)")]
        [Compare("shape", (int)ShapeType.Rectangle, CompareOperate.Equal)]
        public Vector2 rectInnerHalfSize;
        [InspectorName("矩形外半尺寸(X,Z)")]
        [Compare("shape", (int)ShapeType.Rectangle, CompareOperate.Equal)]
        public Vector2 rectHalfSize;

        [InspectorName("内圈硬度(0-1)")]
        [Range(0f, 1f)]
        public float innerHardness;
        [InspectorName("外圈硬度(0-1)")]
        [Range(0f, 1f)]
        public float outerHardness;
    }

    /// <summary>
    /// 只刷纹理（alphamap）的条目：把 <see cref="layer"/> 这一层在形状范围内刷到 <see cref="weight"/>，
    /// 其余层按原比例缩放，各层权重和保持 1（内框完全生效、内外框之间线性淡化回原值）。
    /// <para>⚠ 层直接挂 <see cref="TerrainLayer"/> 引用而不是填下标：下标会随地形层顺序变动。</para>
    /// </summary>
    [System.Serializable]
    struct ModifyTerrainAlphaData
    {
        public Vector3 localPos;
        public ShapeType shape;
        [Compare("shape", (int)ShapeType.Circle, CompareOperate.Equal)]
        public int innerRadius;
        [Compare("shape", (int)ShapeType.Circle, CompareOperate.Equal)]
        public int outerRadius;

        [InspectorName("矩形内半尺寸(X,Z)")]
        [Compare("shape", (int)ShapeType.Rectangle, CompareOperate.Equal)]
        public Vector2 rectInnerHalfSize;
        [InspectorName("矩形外半尺寸(X,Z)")]
        [Compare("shape", (int)ShapeType.Rectangle, CompareOperate.Equal)]
        public Vector2 rectHalfSize;

        [InspectorName("目标地形层")]
        public TerrainLayer layer;
        [InspectorName("纹理权重(0-1)")]
        [Range(0f, 1f)]
        public float weight;
    }

    /// <summary>矩形外框半长：逐轴回落，某分量 &lt;= 0 时该轴用 <paramref name="outerRadius"/></summary>
    private static Vector2 ResolveOuterHalfSize(Vector2 rectHalfSize, float outerRadius)
        => new(rectHalfSize.x > 0f ? rectHalfSize.x : outerRadius,
               rectHalfSize.y > 0f ? rectHalfSize.y : outerRadius);

    /// <summary>矩形内框半长：逐轴回落，某分量 &lt;= 0 时该轴按 外框 × (内半径 / 外半径) 推导</summary>
    private static Vector2 ResolveInnerHalfSize(Vector2 rectInnerHalfSize, float innerRadius, float outerRadius, Vector2 outerHalfSize)
    {
        float scale = innerRadius / (outerRadius + 0f);
        return new(rectInnerHalfSize.x > 0f ? rectInnerHalfSize.x : outerHalfSize.x * scale,
                   rectInnerHalfSize.y > 0f ? rectInnerHalfSize.y : outerHalfSize.y * scale);
    }

    /// <summary>
    /// 纹理条目的内外半长（米）：圆 / 椭圆直接用内外半径；矩形读各自半尺寸，某分量 &lt;= 0 时按半径回落。
    /// </summary>
    private static (Vector2 innerHalfSize, Vector2 outerHalfSize) GetAlphaHalfSizes(ModifyTerrainAlphaData data)
    {
        if (data.shape != ShapeType.Rectangle)
            return (new Vector2(data.innerRadius, data.innerRadius), new Vector2(data.outerRadius, data.outerRadius));
        Vector2 outerHalfSize = ResolveOuterHalfSize(data.rectHalfSize, data.outerRadius);
        return (ResolveInnerHalfSize(data.rectInnerHalfSize, data.innerRadius, data.outerRadius, outerHalfSize), outerHalfSize);
    }

    /// <summary>
    /// 地形层引用 → 当前地形的层下标（<c>TerrainData.terrainLayers</c> 顺序）。
    /// </summary>
    /// <returns>false = 这条条目不启用（没填层，静默跳过）或层不在当前地形上（已记日志）</returns>
    private bool TryGetAlphaLayerIndex(TerrainLayer layer, out int layerIndex)
    {
        layerIndex = -1;
        if (!layer) return false;
        Terrain terrain = TerrainUtils.Main;
        if (!terrain)
        {
            Debug.LogError("[ModifyTerrain] 还没有主地形，纹理条目无法解析地形层", this);
            return false;
        }
        int index = System.Array.IndexOf(terrain.terrainData.terrainLayers, layer);
        if (index < 0)
        {
            Debug.LogError($"[ModifyTerrain] 地形层「{layer.name}」不在当前地形的层列表里，纹理条目已跳过", this);
            return false;
        }
        layerIndex = index;
        return true;
    }
}
}
