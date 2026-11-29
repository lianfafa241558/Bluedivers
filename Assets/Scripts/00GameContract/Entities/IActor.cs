using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.Core.Interface;
using PEMaths;
using UnityEngine;
using UnityEngine.Events;

namespace FPSGame.GameContract
{
    public interface IActor : IEntity
    {
        //public event UnityAction<I_Actor> OnStateChange;
        public event UnityAction<IActor> OnPosChange;
        public event UnityAction<IActor> OnAngleChange;
        public event UnityAction OnDeath;

        public int IndexID { get; }

        /// <summary>跨端稳定的网络标识（0 = 非同步单位）。实现见 <c>Actor.NetId</c>。</summary>
        int NetId { get; }

        public UnitTypeEnum Type { get; }
        public IPERange Range { get; }
        public ActorState ActorState { get; set; }

        public IActor Origin { get; set; }

        public int Pops { get;}

        public int Team { get; set; }

        /// <summary>仇恨系数</summary>
        public float Threat { get; }

        /// <summary>"被 AI 视觉发现"的距离倍率（1 = 站直；越小越难被发现）。
        /// <para>▍谁写：玩家控制器的姿态参数表（<c>StanceParam.DetectRangeScale</c>）在切姿态时写入；
        /// 盟友实例由 <c>FriendController</c> 按同名默认表写入。非玩家单位恒 1。</para>
        /// <para>▍为什么挂在 Actor 上：AI（<c>DetectionModule</c>）每拍要按候选逐个取这个值，
        /// 走组件查找/接口查询都太贵，而且 06 不应该依赖具体控制器类型。</para></summary>
        public float DetectRangeScale { get; }

        public Transform AimPoint { get; }

        public Vector3 HpPos { get; }

        public List<UnitQueryGridNode> GridNodes { get; }

        public IDamageable MainDamageable { get; }
        public IDamageable[] Damageables { get; }

        /// <summary>是否为地图单位只对EnemyMoble有效</summary>
        bool IsFixed { get; set; }
        public void Kill();

        public bool HasFlag(ActorFlag flag);

        public void AddFlag(ActorFlag flag);

        public void RemoveFlag(ActorFlag flag);

        public bool Equals(IActor obj);

        public int GetHashCode();



        // 转换为布尔值的转换函数
        //public static implicit operator bool(I_Actor obj);
    }
}
