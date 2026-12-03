using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using FPSGame.Core;
using FPSGame.GameContract;
using PEMaths;

using FPSGame.Game;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Events;
using FPSGame.Utils;
using FPSGame.Weapon;

namespace FPSGame.AI
{

public interface IUnit
{
    public GameAttribute GetAttribute(UnitAttrType type);
    public T GetAttribute<T>(UnitAttrType type) where T: GameAttribute;

    public void InitAttribute();

}

/// <summary>
/// 武器还没抽象化，所以塞不进去程序集
/// </summary>
public interface I_AIController
{
    public UnityAction<WeaponBaseController> OnAttack { get; set; }
    public UnityAction OnDetectedTarget { get; set; }
    public UnityAction OnLostTarget { get; set; }
    public UnityAction<Collider> OnDamaged { get; set; }

    public UnityAction<Vector3, Vector3> OnHit { get; set; }
    public UnityAction OnDie { get; set; }

    public Vector3 HpPos { get; }
    public Vector3 Pos { get; set; }
    public Vector3 CenterPos { get; }

    Vector3 Velocity { get; }
    public float BirthDuration { get; set; }

    public string ID { get; }

    //public WeaponCurrentAttribute Speed { get;}

    public void Kill(bool isRemove);

    public IActor Actor { get; }
    public GameAttribute GetAttribute(UnitAttrType type);

    public T GetAttribute<T>(UnitAttrType type) where T : GameAttribute;
}



/// <summary>
/// 这个只是基础单位控制器
/// </summary>
public abstract class AIController : MonoBehaviour, I_AIController, IUnit, FPSGame.GameContract.IUnitScale
{
    /// <summary>体型（供 05_UnitCore 的表现逻辑按体型缩放特效等；属性查询留在本层，见 FPSGame.GameContract.IUnitScale）。</summary>
    float FPSGame.GameContract.IUnitScale.VisualScale => ((IUnit)this).GetAttribute(UnitAttrType.Size)?.FinalValue.RawFloat ?? 1f;

    public IActor Actor => m_Actor;
    public Transform AimPoint => m_Actor.AimPoint;
    public Vector3 CenterPos => m_Actor.CenterPos;
    public virtual Vector3 Pos {
        get => m_Actor.Pos;
        set
        {
            m_Actor.transform.position = value;
        }
    }
    public Vector3 HpPos => m_Actor.HpPos;
    public string ID => m_Actor.Id;
    float I_AIController.BirthDuration
    {
        get => this.BirthDuration;
        set => this.BirthDuration=value;
    }

    public virtual Vector3 Velocity => Vector3.zero;

    //public WeaponCurrentAttribute Speed => speed;

    //感觉可能需要加是第X号武器进行攻击的参数
    public UnityAction<WeaponBaseController> OnAttack { get => onAttack; set => onAttack = value; }
    public UnityAction OnDetectedTarget { get => onDetectedTarget; set => onDetectedTarget = value; }
    public UnityAction OnLostTarget { get => onLostTarget; set => onLostTarget = value; }
    public UnityAction<Collider> OnDamaged { get => onDamaged; set => onDamaged = value; }

    public UnityAction<Vector3, Vector3> OnHit { get => onHit; set => onHit = value; }
    public UnityAction OnDie { get => onDie; set => onDie = value; }

    event UnityAction<WeaponBaseController> onAttack;//这里没有注册攻击事件
    event UnityAction onDetectedTarget;
    event UnityAction onLostTarget;
    event UnityAction<Collider> onDamaged;
    event UnityAction<Vector3,Vector3> onHit;
    event UnityAction onDie;


    [InspectorName("死亡后延迟，GameObject被销毁（以允许动画）")]
    public float DeathDuration = 0f;

    [InspectorName("诞生后延迟（以允许动画）")]
    public float BirthDuration = 0f;

    /// <summary>
    /// 死亡后保留本体（倒地型单位）：<c>_OnDie</c> 只派发"倒地"事件，**不销毁、不退订生命事件、不禁用组件**。
    /// <para>▍给谁用：跟随型 NPC —— 死后要留着尸体让玩家扶（<c>Furniture_PlayerDown</c>），
    /// 救起时 <c>Health.Revive</c> 还要能继续走同一条受击/再倒地链。普通敌人保持 false。</para>
    /// <para>▍由 <c>NpcFollower.Start</c> 在运行时置位，不用策划在预制体上勾（漏勾就是"一死就消失"）。</para>
    /// </summary>
    [InspectorName("死亡后保留（留给倒地救援）")]
    public bool KeepCorpseOnDeath;

    //protected WeaponCurrentAttribute speed;

    protected IHealth m_Health;
    protected IActor m_Actor;

    [HideInInspector]
    public float birthTime;

    /// <summary>是被移除而不是正常死亡/summary>
    [HideInInspector]
    public bool IsRemove;


    protected Dictionary<UnitAttrType, GameAttribute> attrs;

    private void Awake()
    {
        InitComponent();
        InitAttribute();
    }

    protected virtual void InitComponent()
    {
        m_Health = GetComponent<IHealth>();
        m_Actor = GetComponent<Actor>();
    }

    protected virtual void Start()
    {
        birthTime = Time.time;

        //订阅伤害和死亡行为
        m_Health.OnHit += _OnHit;
        m_Health.OnDie += _OnDie;
        m_Health.OnDamaged += _OnDamaged;
        // ⚠ 这里**不再**订阅 OnSettled：联机上报已统一到 UnitEventBus.OnUnitSettled
        //   （09 的 NetUnitDamageReporter，2026-11-11）。Health.OnSettled 现在只留给本端表现类订阅方。
    }

    /// <param name="caused">**直接来源**（显示/AI 口径）</param>
    /// <param name="origin">**起源**（统计口径）</param>
    protected virtual void _OnDie(GameObject caused, GameObject origin)
    {
        // 倒地型单位：只派发"倒地"。不销毁、不退订生命事件、不关碰撞 —— 救起来还要继续受伤/再倒地
        if (KeepCorpseOnDeath && !IsRemove)
        {
            OnDie?.Invoke();
            return;
        }

        if (!IsRemove)
        {
            OnDie?.Invoke();
            OnLostTarget?.Invoke();
            Invoke(nameof(DisableCollider), 1f);
            //GetComponent<Collider>().enabled = false;
        }
        m_Health.OnHit -= _OnHit;
        m_Health.OnDie -= _OnDie;
        m_Health.OnDamaged -= _OnDamaged;

        Tool.Destroy(gameObject, IsRemove?0: DeathDuration);

    }

    protected virtual void _OnLostTarget()
    {
        OnLostTarget?.Invoke();
    }

    protected virtual void _OnDetectedTarget()
    {
        OnDetectedTarget?.Invoke();
    }
    /// <param name="caused">**直接来源**（AI 阵营过滤/受击改目标用这个；起源会让炮台打的目标记到玩家身上）</param>
    /// <param name="origin">**起源**（统计口径）</param>
    protected virtual void _OnDamaged(PEInt damage, GameObject caused, GameObject origin, Collider collider, bool noSource)
    {
        OnDamaged?.Invoke(collider);
    }

    /// <summary>受击   来源，受击点,法线，是弱点</summary>
    protected virtual void _OnHit(GameObject _, Vector3 pos, Vector3 normal1, bool _2)
    {
        OnHit?.Invoke(pos, normal1);
    }

    public void Kill(bool IsRemove)
    {
        this.IsRemove = IsRemove;
        m_Health.Kill();
    }

    private void DisableCollider()
    {
        foreach (var item in GetComponentsInChildren<Collider>())
        {
            item.enabled = false;
        }
    }

    public GameAttribute GetAttribute(UnitAttrType type)
    {
        if (attrs.TryGetValue(type,out var attr)){
            return attr;
        }
        return null;
    }

    public T GetAttribute<T>(UnitAttrType type) where T : GameAttribute
    {
        if (attrs.TryGetValue(type, out var attr))
        {
            return attr as T;
        }
        return null;
    }

    public virtual void InitAttribute()
    {
        attrs = UnitAttributeFactory.CreateBaseUnit(new Dictionary<UnitAttrType, PEInt> {
            [UnitAttrType.Speed] = 0,
            [UnitAttrType.AngularSpeed] = 0,
        }); ;
    }
}
}
