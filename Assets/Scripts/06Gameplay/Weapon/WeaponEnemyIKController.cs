using FPSGame.AI;
using FPSGame.Attributes;
using UnityEngine;

namespace FPSGame.Weapon
{
    /// <summary>
    /// 带手部握点的敌人武器：给 <see cref="NpcFollower"/> 这类"拿着枪"的 NPC 提供左右手 IK 目标。
    /// <para>▍为什么不直接加到 <see cref="WeaponEnemyController"/>：绝大多数敌人武器（炮台/无人机/固定枪）不需要握点，
    /// 加在基类会让所有敌人武器 prefab 多两个永远为空的字段，也把"能开火"和"能被握住"两件事混在一起。</para>
    /// <para>▍Turret.weapon 仍是 <see cref="WeaponEnemyController"/>：本类是它的子类，索敌/开火/换枪链路不用改；
    /// 只有需要 IK 的武器才换成本类型（Unity 的引用按可赋值性校验，基类字段能直接指本类组件）。</para>
    /// </summary>
    [AddComponentMenu("武器/敌人武器控制(IK握点)")]
    public class WeaponEnemyIKController : WeaponEnemyController
    {

        [Foldout("点位和信息", true)]
        [InspectorName("左手握点")]
        [Tooltip("留空 = 左手不吸附；一般填武器子级里的 Lhand")]
        public Transform LHand;

        [InspectorName("右手握点")]
        [Tooltip("留空 = 右手不吸附；一般填武器子级里的 RHand")]
        public Transform RHand;

        [InspectorName("装备时玩家模型旋转角度")]
        [Range(-90, 90)]
        [Tooltip("与 WeaponPlayerController.playerAngle 同口径：NPC 拿这把枪时模型根的侧身角，由 NpcFollower 换枪时应用")]
        public float playerAngle;
    }
}
