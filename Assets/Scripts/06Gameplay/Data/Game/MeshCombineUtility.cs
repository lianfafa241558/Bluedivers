using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace FPSGame.Game
{
    public static class MeshCombineUtility
    {
        /// <summary>渲染器级纹理覆盖（如 ApplayMapTextureVariant）使用的属性名，分批与保留靠它判断。</summary>
        private static readonly int BaseMapPid = Shader.PropertyToID("_BaseMap");

        public class RenderBatchData
        {
            public class MeshAndTrs
            {
                public Mesh Mesh;
                public Matrix4x4 Trs;

                public MeshAndTrs(Mesh m, Matrix4x4 t)
                {
                    Mesh = m;
                    Trs = t;
                }
            }

            public Material Material;
            public int SubmeshIndex = 0;
            public ShadowCastingMode ShadowMode;
            public bool ReceiveShadows;
            public MotionVectorGenerationMode MotionVectors;
            /// <summary>带 _BaseMap 覆盖的原渲染器属性块快照；无覆盖时为 null，合并后挂到新渲染器上。</summary>
            public MaterialPropertyBlock PropertyBlock;
            public List<MeshAndTrs> MeshesWithTrs = new List<MeshAndTrs>();
        }

        public enum RendererDisposeMethod
        {
            DestroyGameObject,
            DestroyRendererAndFilter,
            DisableGameObject,
            DisableRenderer,
        }

        public static void Combine(List<MeshRenderer> renderers, RendererDisposeMethod disposeMethod,
            string newObjectName)
        {
            Combine(renderers, disposeMethod, newObjectName, null);
        }

        /// <summary>
        /// 合并渲染器；<paramref name="parent"/> 非空时把合并产物挂到它下面（区域预览/区域合批用，方便随根节点一起清理）。
        /// </summary>
        public static void Combine(List<MeshRenderer> renderers, RendererDisposeMethod disposeMethod,
            string newObjectName, Transform parent)
        {
            int renderersCount = renderers.Count;

            // 有父节点时把实例矩阵转到父节点局部空间：合并节点挂到 parent 下保持局部单位矩阵，
            // 否则世界坐标顶点会被父节点再变换一次（位置/旋转翻倍）
            Matrix4x4 parentToLocal = parent != null ? parent.worldToLocalMatrix : Matrix4x4.identity;
            List<RenderBatchData> renderBatches = new List<RenderBatchData>();
            MaterialPropertyBlock scratchBlock = new MaterialPropertyBlock();

            // Build render batches for all unique material + submeshIndex combinations
            for (int i = 0; i < renderersCount; i++)
            {
                MeshRenderer meshRenderer = renderers[i];

                if (meshRenderer == null)
                    continue;

                MeshFilter meshFilter = meshRenderer.GetComponent<MeshFilter>();

                if (meshFilter == null)
                    continue;

                Mesh mesh = meshFilter.sharedMesh;

                if (mesh == null || !mesh.isReadable)
                    continue;

                Transform t = meshRenderer.GetComponent<Transform>();
                Material[] materials = meshRenderer.sharedMaterials;

                // 渲染器级属性块里的 _BaseMap 覆盖（ApplayMapTextureVariant 等）要跟着合并结果走，否则合并后恢复默认纹理
                scratchBlock.Clear();
                meshRenderer.GetPropertyBlock(scratchBlock);
                Texture baseMapOverride = scratchBlock.isEmpty ? null : scratchBlock.GetTexture(BaseMapPid);
                MaterialPropertyBlock rendererBlock = null;
                if (baseMapOverride != null)
                {
                    rendererBlock = new MaterialPropertyBlock();
                    meshRenderer.GetPropertyBlock(rendererBlock);
                }

                for (int s = 0; s < mesh.subMeshCount; s++)
                {
                    if (s >= materials.Length || materials[s] == null)
                        continue;

                    int batchIndex = GetExistingRenderBatch(renderBatches, materials[s], meshRenderer, s, baseMapOverride);
                    if (batchIndex >= 0)
                    {
                        renderBatches[batchIndex].MeshesWithTrs
                            .Add(new RenderBatchData.MeshAndTrs(mesh,
                                parentToLocal * Matrix4x4.TRS(t.position, t.rotation, t.lossyScale)));
                    }
                    else
                    {
                        RenderBatchData newBatchData = new RenderBatchData();
                        newBatchData.Material = materials[s];
                        newBatchData.SubmeshIndex = s;
                        newBatchData.ShadowMode = meshRenderer.shadowCastingMode;
                        newBatchData.ReceiveShadows = meshRenderer.receiveShadows;
                        newBatchData.PropertyBlock = rendererBlock;
                        newBatchData.MeshesWithTrs.Add(new RenderBatchData.MeshAndTrs(mesh,
                            parentToLocal * Matrix4x4.TRS(t.position, t.rotation, t.lossyScale)));

                        renderBatches.Add(newBatchData);
                    }
                }
                /*
                // Destroy probuilder component if present
                ProBuilderMesh pbm = meshRenderer.GetComponent<ProBuilderMesh>();
                if (pbm)
                {
                    GameObject.Destroy(pbm);
                }*/

                switch (disposeMethod)
                {
                    case RendererDisposeMethod.DestroyGameObject:
                        if (Application.isPlaying)
                        {
                            GameObject.Destroy(meshRenderer.gameObject);
                        }
                        else
                        {
                            GameObject.DestroyImmediate(meshRenderer.gameObject);
                        }

                        break;
                    case RendererDisposeMethod.DestroyRendererAndFilter:
                        if (Application.isPlaying)
                        {
                            GameObject.Destroy(meshRenderer);
                            GameObject.Destroy(meshFilter);
                        }
                        else
                        {
                            GameObject.DestroyImmediate(meshRenderer);
                            GameObject.DestroyImmediate(meshFilter);
                        }

                        break;
                    case RendererDisposeMethod.DisableGameObject:
                        meshRenderer.gameObject.SetActive(false);
                        break;
                    case RendererDisposeMethod.DisableRenderer:
                        meshRenderer.enabled = false;
                        break;
                }
            }

            // Combine each unique render batch
            for (int i = 0; i < renderBatches.Count; i++)
            {
                RenderBatchData rbd = renderBatches[i];

                Mesh newMesh = new Mesh();
                newMesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
                CombineInstance[] combineInstances = new CombineInstance[rbd.MeshesWithTrs.Count];

                for (int j = 0; j < rbd.MeshesWithTrs.Count; j++)
                {
                    combineInstances[j].subMeshIndex = rbd.SubmeshIndex;
                    combineInstances[j].mesh = rbd.MeshesWithTrs[j].Mesh;
                    combineInstances[j].transform = rbd.MeshesWithTrs[j].Trs;
                }

                // Create mesh
                newMesh.CombineMeshes(combineInstances);
                newMesh.RecalculateBounds();

                // Create the gameObject
                string objectName = rbd.Material != null ? newObjectName + "_" + rbd.Material.name : newObjectName;
                GameObject combinedObject = new GameObject(objectName);
                if (parent != null)
                {
                    combinedObject.transform.SetParent(parent, false);
                    if ((parent.hideFlags & HideFlags.DontSave) != 0) combinedObject.hideFlags = HideFlags.DontSave;
                }

                MeshFilter mf = combinedObject.AddComponent<MeshFilter>();
                mf.sharedMesh = newMesh;
                MeshRenderer mr = combinedObject.AddComponent<MeshRenderer>();
                mr.sharedMaterial = rbd.Material;
                mr.shadowCastingMode = rbd.ShadowMode;
                mr.receiveShadows = rbd.ReceiveShadows;
                if (rbd.PropertyBlock != null) mr.SetPropertyBlock(rbd.PropertyBlock);
            }
        }

        static int GetExistingRenderBatch(List<RenderBatchData> renderBatches, Material mat, MeshRenderer ren, int submeshIndex,
            Texture baseMapOverride)
        {
            for (int i = 0; i < renderBatches.Count; i++)
            {
                RenderBatchData data = renderBatches[i];
                if (data.Material == mat &&
                    data.SubmeshIndex == submeshIndex &&
                    data.ShadowMode == ren.shadowCastingMode &&
                    data.ReceiveShadows == ren.receiveShadows &&
                    (data.PropertyBlock != null ? data.PropertyBlock.GetTexture(BaseMapPid) : null) == baseMapOverride)
                {
                    return i;
                }
            }

            return -1;
        }
    }
}