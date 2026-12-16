using System.Collections;
using System.Collections.Generic;
using FPSGame.Game;
using UnityEngine;

namespace FPSGame.Managers
{
    /// <summary>
    /// 区域静态景物合批：把运行时/预览动态生成的纯静态 MeshRenderer 按区块+材质合并成少量网格，降低 draw call。
    /// 只处理不含 Actor/Health/Damageable/动画/粒子的景物；带逻辑的部件保持原样。
    /// </summary>
    public static class RegionStaticMerger
    {
        /// <summary>分块边长（米）：合并后仍按块保留视锥剔除粒度；60m 下同材质重复率明显高于 20m。</summary>
        private const float ChunkSize = 60f;

        /// <summary>运行时合批的单帧时间预算（毫秒）：加载期分帧完成，避免一次卡顿。</summary>
        private const float FrameBudgetMs = 8f;

        /// <summary>合批统计：合并掉的 Renderer 数、生成的合并网格数、各类跳过数与耗时。</summary>
        public struct MergeStats
        {
            public int MergedRenderers;
            public int CombinedMeshes;
            public int RemovedObjects;
            public int SkippedDynamic;
            public int SkippedUnreadable;
            public int SkippedTransparent;
            public float ElapsedMs;
        }

        /// <summary>同步合并（编辑器预览用）。</summary>
        public static MergeStats Merge(Transform regionRoot)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var buckets = CollectBuckets(regionRoot, out MergeStats stats,
                out List<Transform> owners, out HashSet<MeshRenderer> eligible);
            if (buckets == null) return stats;

            Transform mergeParent = CreateMergeParent(regionRoot);
            foreach (var kv in buckets)
            {
                MergeChunk(kv.Value, mergeParent, kv.Key, ref stats);
            }

            CleanupEmptyOwners(regionRoot, mergeParent, owners, eligible, ref stats);
            stats.ElapsedMs = sw.ElapsedMilliseconds;
            Log(stats);
            return stats;
        }

        /// <summary>运行时合并（加载期分帧推进，挂在 BattleManager 初始化 Mission/Fill 完成之后）。</summary>
        public static IEnumerator MergeRoutine(Transform regionRoot)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var frameSw = System.Diagnostics.Stopwatch.StartNew();
            var buckets = CollectBuckets(regionRoot, out MergeStats stats,
                out List<Transform> owners, out HashSet<MeshRenderer> eligible);
            if (buckets == null) yield break;

            Transform mergeParent = CreateMergeParent(regionRoot);
            foreach (var kv in buckets)
            {
                MergeChunk(kv.Value, mergeParent, kv.Key, ref stats);
                if (frameSw.ElapsedMilliseconds < FrameBudgetMs) continue;
                yield return null;
                frameSw.Restart();
            }

            CleanupEmptyOwners(regionRoot, mergeParent, owners, eligible, ref stats);
            stats.ElapsedMs = sw.ElapsedMilliseconds;
            Log(stats);
        }

        /// <summary>按世界 XZ 把可合并的静态渲染器分进区块桶；无可用对象时返回 null。</summary>
        private static Dictionary<Vector2Int, List<MeshRenderer>> CollectBuckets(Transform regionRoot, out MergeStats stats,
            out List<Transform> owners, out HashSet<MeshRenderer> eligible)
        {
            stats = default;
            owners = new List<Transform>();
            eligible = new HashSet<MeshRenderer>();
            if (regionRoot == null) return null;

            MeshRenderer[] all = regionRoot.GetComponentsInChildren<MeshRenderer>(true);
            var buckets = new Dictionary<Vector2Int, List<MeshRenderer>>();
            for (int i = 0; i < all.Length; i++)
            {
                MeshRenderer mr = all[i];
                if (mr == null || !mr.enabled || !mr.gameObject.activeInHierarchy) continue;

                MeshFilter mf = mr.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;

                if (!mf.sharedMesh.isReadable)
                {
                    ++stats.SkippedUnreadable;
                    continue;
                }

                if (IsDynamicOrInteractive(mr.transform, regionRoot))
                {
                    ++stats.SkippedDynamic;
                    continue;
                }

                if (HasTransparentMaterial(mr))
                {
                    ++stats.SkippedTransparent;
                    continue;
                }

                Vector3 c = mr.bounds.center;
                var key = new Vector2Int(Mathf.FloorToInt(c.x / ChunkSize), Mathf.FloorToInt(c.z / ChunkSize));
                if (!buckets.TryGetValue(key, out List<MeshRenderer> list))
                {
                    list = new List<MeshRenderer>();
                    buckets[key] = list;
                }
                list.Add(mr);
                owners.Add(mr.transform);
                eligible.Add(mr);
            }

            return buckets.Count == 0 ? null : buckets;
        }

        /// <summary>合并后自底向上清掉只剩 Transform 的源物体（如道路 prefab 与其 Plane 子物体），避免留下一堆空物体。</summary>
        private static void CleanupEmptyOwners(Transform regionRoot, Transform mergeParent,
            List<Transform> owners, HashSet<MeshRenderer> eligible, ref MergeStats stats)
        {
            var memo = new Dictionary<Transform, bool>();
            var candidates = new HashSet<Transform>();
            for (int i = 0; i < owners.Count; i++)
            {
                Transform t = owners[i];
                if (t == null) continue;

                Transform top = null;
                Transform cur = t;
                while (cur != null && cur != regionRoot && cur != mergeParent)
                {
                    if (!IsPureMergedSubtree(cur, eligible, memo)) break;
                    top = cur;
                    cur = cur.parent;
                }
                if (top != null) candidates.Add(top);
            }

            foreach (Transform top in candidates)
            {
                if (top == null) continue;
                ++stats.RemovedObjects;
                if (Application.isPlaying) Object.Destroy(top.gameObject);
                else Object.DestroyImmediate(top.gameObject);
            }
        }

        /// <summary>子树里除 Transform/MeshFilter/MeshRenderer（且全部在已合并集合内）以外没有别的组件时为 true。</summary>
        private static bool IsPureMergedSubtree(Transform t, HashSet<MeshRenderer> eligible, Dictionary<Transform, bool> memo)
        {
            if (memo.TryGetValue(t, out bool cached)) return cached;

            bool pure = true;
            Transform[] nodes = t.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < nodes.Length && pure; i++)
            {
                Component[] comps = nodes[i].GetComponents<Component>();
                for (int c = 0; c < comps.Length; c++)
                {
                    Component comp = comps[c];
                    if (comp == null || comp is Transform || comp is MeshFilter) continue;
                    if (comp is MeshRenderer mr)
                    {
                        if (!eligible.Contains(mr)) pure = false;
                        continue;
                    }
                    pure = false;
                    break;
                }
            }

            memo[t] = pure;
            return pure;
        }

        /// <summary>合并一个区块：同材质/子网格/阴影模式的分成一类，各自合成一个网格。</summary>
        private static void MergeChunk(List<MeshRenderer> renderers, Transform mergeParent, Vector2Int key, ref MergeStats stats)
        {
            renderers.RemoveAll(r => r == null);
            if (renderers.Count == 0) return;

            int before = mergeParent.childCount;
            string chunkName = "Chunk_" + key.x + "_" + key.y;
            MeshCombineUtility.Combine(renderers,
                MeshCombineUtility.RendererDisposeMethod.DestroyRendererAndFilter, chunkName, mergeParent);
            stats.MergedRenderers += renderers.Count;
            stats.CombinedMeshes += mergeParent.childCount - before;
        }

        /// <summary>自身或祖先（到区域根为止）带逻辑/动态组件则保持独立，不参与合并。</summary>
        private static bool IsDynamicOrInteractive(Transform t, Transform regionRoot)
        {
            while (t != null)
            {
                if (t.GetComponent<Actor>() != null) return true;
                if (t.GetComponent<Health>() != null) return true;
                if (t.GetComponent<Damageable>() != null) return true;
                if (t.GetComponent<Animator>() != null) return true;
                if (t.GetComponent<ParticleSystem>() != null) return true;
                if (t == regionRoot) break;
                t = t.parent;
            }
            return false;
        }

        /// <summary>透明/叠加队列材质合并会打乱排序，跳过。</summary>
        private static bool HasTransparentMaterial(MeshRenderer mr)
        {
            Material[] mats = mr.sharedMaterials;
            for (int i = 0; i < mats.Length; i++)
            {
                Material mat = mats[i];
                if (mat == null || mat.shader == null) return true;
                if (mat.renderQueue >= 2500) return true;
            }
            return false;
        }

        /// <summary>在区域根下建合并产物父节点（随区域根一起销毁/清理）。</summary>
        private static Transform CreateMergeParent(Transform regionRoot)
        {
            GameObject go = new("MergedStatic");
            if ((regionRoot.hideFlags & HideFlags.DontSave) != 0) go.hideFlags = HideFlags.DontSave;
            go.transform.SetParent(regionRoot, false);
            return go.transform;
        }

        private static void Log(MergeStats stats)
        {
            Debug.Log($"[区域合批] 合并静态渲染器 {stats.MergedRenderers} 个 → {stats.CombinedMeshes} 个合并网格、"
                + $"移除空物体 {stats.RemovedObjects} 个"
                + $"（跳过 动态/可交互 {stats.SkippedDynamic}、不可读 {stats.SkippedUnreadable}、透明 {stats.SkippedTransparent}），"
                + $"耗时 {stats.ElapsedMs:F0} ms");
        }
    }
}
