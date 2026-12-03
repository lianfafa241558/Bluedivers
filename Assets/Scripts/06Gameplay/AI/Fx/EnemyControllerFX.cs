using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.Game;
using UnityEngine;
using FPSGame.Utils;
using FPSGame.Weapon;

namespace FPSGame.AI
{

    /// <summary>
    /// 允许任意 I_AIController 的表现控制器。
    /// 尽量不要让其他类直接引用
    /// 受击 / 死亡表现与特效管线来自 <see cref="FxControllerBase"/>，本类只额外绑定 AI 时机
    /// （攻击 / 发现目标 / 丢失目标）与诞生材质。
    /// </summary>
    public abstract partial class EnemyControllerFX : FxControllerBase
    {
        [InspectorName("初始材质")]
        [SerializeField]
        private Material BirthMaterial;

        [InspectorName("初始动画触发器")]
        [SerializeField]
        private bool BirthTrigger;

        protected I_AIController m_Controller;

        /// <summary>诞生材质替换前的原始材质（用于还原）</summary>
        private List<KVP<Renderer, Material[]>> originalMaterials;

        protected virtual void Start()
        {
            m_Controller = GetComponent<I_AIController>();

            m_Controller.OnAttack += OnAttack;
            m_Controller.OnDetectedTarget += OnDetectedTarget;
            m_Controller.OnLostTarget += OnLostTarget;
            m_Controller.OnHit += OnHit;
            m_Controller.OnDie += OnDie;

            InitFx();
            OnBirth();
            InitAboStateFxListener();
        }

        private void OnDestroy()
        {
            if (m_Controller == null) return;
            m_Controller.OnAttack -= OnAttack;
            m_Controller.OnDetectedTarget -= OnDetectedTarget;
            m_Controller.OnLostTarget -= OnLostTarget;
            m_Controller.OnHit -= OnHit;
            m_Controller.OnDie -= OnDie;
            OnDestroyAboStateFx();
        }

        protected virtual void Update()
        {
            UpdateFx();
        }

        protected virtual void OnBirth()
        {
            var birthDuration = m_Controller.BirthDuration;
            if (birthDuration > 0)
            {
                TriggerFX(OccasionTypeEnum.Birth, m_Controller.Pos, Quaternion.identity, transform);
                if (BirthMaterial) Invoke(nameof(RestoreMat), birthDuration);
                if (BirthTrigger) SetTrigger(Constants.k_AnimEntry,true);
            }
        }


        /// <summary>受击时</summary>
        protected virtual void OnHit(Vector3 pos,Vector3 normal) => PlayHitFx(pos, normal);

        /// <summary>攻击时</summary>
        protected virtual void OnAttack(WeaponBaseController weapon)
        {
            TriggerRS(OccasionTypeEnum.Attack);
        }

        /// <summary>发现目标</summary>
        protected virtual void OnDetectedTarget()
        {
            TriggerRS(OccasionTypeEnum.DetectedTarget);
            TriggerFX(OccasionTypeEnum.DetectedTarget, m_Controller.HpPos, Quaternion.identity, transform);
            SetBool(Constants.k_AnimIsActiveParameter, true);
        }

        /// <summary>丢失目标</summary>
        protected virtual void OnLostTarget()
        {
            TriggerRS(OccasionTypeEnum.LostTarget);
            TriggerFX(OccasionTypeEnum.LostTarget, m_Controller.Pos, Quaternion.identity, transform);
            SetBool(Constants.k_AnimIsActiveParameter, false);
        }

        /// <summary>死亡时</summary>
        protected virtual void OnDie() => PlayDieFx(m_Controller.Pos);

        /// <summary>
        /// 复活表现（倒地救援用）：<see cref="FxControllerBase.PlayResolveFx"/> 原本只给血条那边用，单位这里没有入口。
        /// <para>▍为什么要清死亡参数 + Rebind：单位动画的 <c>OnDeath</c> 是 <c>AnyState → Dead</c> 的条件，
        /// 而 Dead 状态**没有出边**（SOS 学生模型实测）⇒ 只把 allowDeath 复位的话，救起来还是躺着的尸体姿势。</para>
        /// </summary>
        public virtual void PlayReviveFx()
        {
            PlayResolveFx(m_Controller.Pos);

            // ⚠ 字段名与类型同名（FxControllerBase.Animator）：先解到局部再调，别写成 Animator.Rebind()
            Animator anim = Animator;
            if (!anim) return;

            // OnDeath 在不同控制器里可能是 bool（SOS 学生模型）也可能是 trigger（其它敌人）⇒ 按实际声明复位
            var parameters = anim.parameters;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].nameHash != Constants.k_AnimOnDeathParameter) continue;
                if (parameters[i].type == AnimatorControllerParameterType.Bool) anim.SetBool(Constants.k_AnimOnDeathParameter, false);
                else anim.ResetTrigger(Constants.k_AnimOnDeathParameter);
                break;
            }

            anim.Rebind();       // 回到默认状态（Idle），把死亡姿势清掉
            anim.Update(0f);
        }

        /// <summary>扫描开始：复位诞生材质记录</summary>
        protected override void OnFxInitBegin()
        {
            originalMaterials = new();
        }

        /// <summary>每个渲染器扫描完成：整块换成诞生材质，等待 BirthDuration 后还原</summary>
        protected override void OnFxRendererReady(Renderer renderer)
        {
            if (!BirthMaterial) return;
            originalMaterials.Add(new(renderer, renderer.sharedMaterials));
            Material[] newMats = new Material[renderer.sharedMaterials.Length];
            for (int i = 0; i < newMats.Length; i++)
            {
                newMats[i] = BirthMaterial;
            }
            if (m_Controller.BirthDuration > 0) renderer.sharedMaterials = newMats;
        }

        void RestoreMat()
        {
            for (int i = 0; i < originalMaterials.Count; ++i)
            {
                originalMaterials[i].Key.sharedMaterials = originalMaterials[i].Value; // 恢复原始材质
            }
        }
    }
}
