using FPSGame.GameContract;
using UnityEngine;
using FPSGame.Data;
using FPSGame.Managers;
using FPSGame.AI;

namespace FPSGame.Effect
{

[AddComponentMenu("创建场景物体/建筑类单位")]
public class CreatBuilding : MonoBehaviour
{
    [SerializeField]
    EnemyActorVariant_SO data;
    [SerializeField]
    MapActorVariant_SO data2;
    [SerializeField]
    bool allowfloat;
    void Start()
    {
        var fallbackPos = transform.position;
        var fallbackRot = transform.rotation;
        var localPos = transform.localPosition;
        var localRot = transform.localRotation;
        var parent = transform.parent;

        BattleManager.EnqueueInit(() =>
        {
            GameObject tmp = null;
            if (data)
            {
                tmp = data.Get(TaskManager.Instance.EnemyVarietyType);
            }
            else if(data2)
            {
                tmp = data2.Get(TaskManager.Instance.MapId);
            }
            if (tmp == null) return;
            // 位置在真正生成时按父节点当前姿态换算：Start 那一刻实体根可能还没被 ModifyTerrain 落到最终高度，
            // 直接取世界坐标会生成在负高度并被 EnemyController 的掉落判定销毁
            Vector3 pos = parent ? parent.TransformPoint(localPos) : fallbackPos;
            Quaternion rotation = parent ? parent.rotation * localRot : fallbackRot;
            var go=Instantiate(tmp, pos, rotation, parent);
            if (go.TryGetComponent(out I_AIController cont)) cont.BirthDuration = 0;
            if (go.TryGetComponent(out IActor actor))
            {
                actor.IsFixed = true;
                if(allowfloat) actor.AddFlag(FPSGame.Core.ActorFlag.AllowFloating);
            }
            
        });

        Destroy(gameObject);
    }
}
}
