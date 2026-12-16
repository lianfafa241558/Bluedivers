using System.Collections;
using System.Collections.Generic;
using FPSGame.Attributes;
using FPSGame.Data;
using FPSGame.Utils;
using UnityEngine;

namespace FPSGame.Managers
{
    /// <summary>区域预览：按指定宽深即时生成一套区域布局（与运行时同一套算法），改算法时不用进 Play。
    /// <para>▍生成物是 <see cref="HideFlags.DontSave"/> 的临时根节点，不进场景存档；用完点"清除预览"。
    /// ▍必须放在运行时程序集：Editor 程序集里的组件挂不到场景对象上。</para></summary>
    [AddComponentMenu("地图/区域预览")]
    public class RegionPreview : MonoBehaviour
    {
        private const string PreviewRootName = "__RegionPreview";

        private readonly List<RegionFootprint> _footprints = new();

        [SerializeField]
        [InspectorName("区域配置")]
        private AdditionalFactorData_SO _config;

        [SerializeField]
        [InspectorName("宽度（米）")]
        private float _width = 160f;

        [SerializeField]
        [InspectorName("深度（米）")]
        private float _depth = 160f;

        [SerializeField]
        [InspectorName("旋转（度）")]
        private float _rotation;

        [SerializeField]
        [InspectorName("随机种子")]
        private int _seed = 20251214;

        [SerializeField]
        [InspectorName("跟随地形高度")]
        private bool _followTerrain = true;

        [ContextMenu("生成预览")]
        private void GeneratePreview()
        {
            if (_config == null)
            {
                Debug.LogError("[区域预览] 先在组件上指定区域配置");
                return;
            }

            ClearPreview();
            RegionController.ResolveWallMetrics(_config, out GameObject wallPrefab, out float moduleL,
                out float wallThickness);

            // 强制把预览外框扩展到能被 10m 宏格拼图完整铺满的尺寸（墙也随之外移）
            float halfW = _width * 0.5f;
            float halfD = _depth * 0.5f;
            if (RegionController.ExpandHalfSizeForGrid(_config, wallThickness, ref halfW, ref halfD))
            {
                Debug.Log($"[区域预览] 为铺满宏格拼图，区域从 {_width}×{_depth}m 扩展到 {2f * halfW:F0}×{2f * halfD:F0}m");
            }

            // 预览根挂在本组件对象下：Hierarchy 里直接展开这一项就能看到生成的全部部件
            GameObject rootGo = new(PreviewRootName) { hideFlags = HideFlags.DontSave };
            rootGo.transform.SetParent(transform, false);
            rootGo.transform.localPosition = Vector3.zero;
            rootGo.transform.localRotation = Quaternion.Euler(0f, _rotation, 0f);
            rootGo.transform.localScale = Vector3.one;

            RegionLayoutContext ctx = new()
            {
                Cfg = _config,
                Root = rootGo.transform,
                Rnd = new System.Random(_seed),
                HalfW = halfW,
                HalfD = halfD,
                WallThickness = wallThickness,
                ModuleL = moduleL,
                NW = Mathf.Max(2, Mathf.RoundToInt(2f * halfW / moduleL)),
                ND = Mathf.Max(2, Mathf.RoundToInt(2f * halfD / moduleL)),
                RotationDeg = _rotation,
                WallPrefab = wallPrefab,
                Footprints = _footprints,
            };
            // 空场景没有地形 ⇒ 直接铺在组件所在高度上（预览布局不需要真实地形）
            bool followTerrain = _followTerrain && TerrainUtils.Main != null;
            if (_followTerrain && !followTerrain) Debug.Log("[区域预览] 场景里没有地形，按组件高度的平面生成");
            ctx.SampleHeight = followTerrain ? SampleTerrainHeight : SampleFlatHeight;

            float hw = ctx.HalfW - wallThickness;
            float hd = ctx.HalfD - wallThickness;

            DriveLayout(RegionController.BuildLayout(ctx));

            // 生成立即合并纯静态景物，预览与运行时走同一套合批（产物挂在 rootGo 下随预览清理）
            RegionStaticMerger.Merge(rootGo.transform);

            // 整棵子树都标 DontSave：保存场景时不会把预览写进去
            foreach (Transform t in rootGo.GetComponentsInChildren<Transform>(true))
            {
                t.gameObject.hideFlags = HideFlags.DontSave;
            }

            float fill = ctx.BuildingCapacity > 0 ? ctx.BuildingArea * 100f / ctx.BuildingCapacity : 0f;
            float roadRatio = ctx.GridCellCount > 0 ? ctx.RoadCellCount * 100f / ctx.GridCellCount : 0f;
            int landmarkBlocks = ctx.LandmarkBlocks != null ? ctx.LandmarkBlocks.Count : 0;
            Debug.Log($"[区域预览] {_config.name} {_width}×{_depth}m、墙厚 {wallThickness:F1}、街宽 {_config.StreetWidth}、"
                + $"可建区 {2f * hw:F0}×{2f * hd:F0}m（{ctx.GridW}×{ctx.GridD} 格）、"
                + $"模板 {RegionController.FormatBlockTemplateSummary(ctx)} / 地标块×{landmarkBlocks}、"
                + $"道路格 {ctx.RoadCellCount}/{ctx.GridCellCount}（{roadRatio:F0}%）、"
                + $"建筑 {ctx.BuildingCount} 栋（地标 {ctx.LandmarkCount}、沿街件 {ctx.StreetPropCount}）、"
                + $"填充 {fill:F0}%（{ctx.BuildingArea}/{ctx.BuildingCapacity} 格）");
        }

        [ContextMenu("清除预览")]
        private void ClearPreview()
        {
            _footprints.Clear();
            Transform existing = transform.Find(PreviewRootName);
            if (existing != null) DestroyImmediate(existing.gameObject);

            // 兼容上一版生成在场景根上的预览
            GameObject[] roots = UnityEngine.SceneManagement.SceneManager.GetActiveScene().GetRootGameObjects();
            for (int i = 0; i < roots.Length; i++)
            {
                if (roots[i].name == PreviewRootName) DestroyImmediate(roots[i]);
            }
        }

        /// <summary>在 Scene 视图绘制预览占地：预制体蓝、道路绿、围墙黄。</summary>
        private void OnDrawGizmos()
        {
            if (_footprints == null || _footprints.Count == 0) return;

            Transform root = transform.Find(PreviewRootName);
            Matrix4x4 baseMatrix = root != null ? root.localToWorldMatrix : transform.localToWorldMatrix;
            Quaternion baseRot = root != null ? root.rotation : transform.rotation;
            Matrix4x4 oldMatrix = Gizmos.matrix;
            Color oldColor = Gizmos.color;

            for (int i = 0; i < _footprints.Count; i++)
            {
                RegionFootprint fp = _footprints[i];
                Gizmos.color = fp.Kind switch
                {
                    RegionFootprintKind.Road => new Color(0.15f, 0.9f, 0.25f, 0.4f),
                    RegionFootprintKind.Wall => new Color(1f, 0.85f, 0.1f, 0.4f),
                    _ => new Color(0.2f, 0.55f, 1f, 0.4f)
                };

                Vector3 worldPos = baseMatrix.MultiplyPoint3x4(fp.LocalPos);
                Quaternion rot = baseRot * Quaternion.Euler(0f, fp.YawDeg, 0f);
                Gizmos.matrix = Matrix4x4.TRS(worldPos, rot, Vector3.one);
                Gizmos.DrawCube(new Vector3(0f, 0.05f, 0f), new Vector3(fp.Size.x, 0.1f, fp.Size.y));
                Gizmos.DrawWireCube(new Vector3(0f, 0.05f, 0f), new Vector3(fp.Size.x, 0.1f, fp.Size.y));
            }

            Gizmos.matrix = oldMatrix;
            Gizmos.color = oldColor;
        }

        /// <summary>手动驱动嵌套协程：编辑模式没有 Unity 的协程调度器，<c>yield return 子协程</c> 必须自己压栈执行。</summary>
        private static void DriveLayout(IEnumerator layout)
        {
            Stack<IEnumerator> stack = new();
            stack.Push(layout);

            while (stack.Count > 0)
            {
                IEnumerator top = stack.Peek();
                if (!top.MoveNext())
                {
                    stack.Pop();
                    continue;
                }

                if (top.Current is IEnumerator child) stack.Push(child);
            }
        }

        private float SampleTerrainHeight(Vector2 worldXZ)
        {
            return TerrainUtils.WSToHeight(worldXZ);
        }

        private float SampleFlatHeight(Vector2 _)
        {
            return transform.position.y;
        }
    }
}
