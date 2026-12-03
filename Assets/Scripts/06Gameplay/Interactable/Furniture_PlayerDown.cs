using System.Collections;
using System.Collections.Generic;
using FPSGame.Core;
using FPSGame.Game;
using FPSGame.GameContract;
using UnityEngine;

namespace FPSGame.Gameplay
{
    /// <summary>
    /// 倒地救援组件（本机玩家、联机盟友实例、可被救的 NPC 共用）。
    /// <para>▍两侧口径不同：本机玩家靠 <c>Health.OnDie</c> 置"可救"；盟友实例的血量是**镜像**
    /// （<c>FriendController.ApplyVital</c> 直写字段、不触发 OnDie）⇒ 必须由 <see cref="ApplyRemoteDown"/> 显式驱动，
    /// 否则盟友永远 <c>canOperate == false</c>、救不起来。</para>
    /// <para>▍按基类 <see cref="Health"/> 取（不是 HealthPlayer）：跟随 NPC 用的是 <c>HealthEnemy</c>，
    /// 写死 HealthPlayer 时 GetComponent 返回 null ⇒ 永远等不到 OnDie、也救不起来。</para>
    /// </summary>
    [AddComponentMenu("交互/倒地救援")]
    public class Furniture_PlayerDown : Furniture_Attached
    {

        Health Health { get; set; }

        /// <summary>本次倒地是否占用了"增援医疗包"授权：只有玩家/盟友会占；NPC 倒了 HealBag 也捞不到它，别白解锁一次战备</summary>
        private bool _healBagAuthorized;

        protected override void Awake()
        {
            base.Awake();
            Health = GetComponent<Health>();
            canOperate = false;
            if (Health != null) Health.OnDie += OnDown;
        }

        private void OnDestroy()
        {
            if (Health != null) Health.OnDie -= OnDown;
            // 倒地中离场（盟友实例被销毁 / 换场景）：把本机的"待救"授权还回去，否则增援授权计数会漏一个
            ReleaseHealBagAuthorization();
        }

        public override void Operate()
        {
            base.Operate();
            ReviveSelf();
        }

        /// <summary>本机执行复活：本地玩家被救、以及收到 <c>PlayerReviveNtf</c>(4028) 时都走这一条。</summary>
        public void ReviveSelf()
        {
            // ⚠ 必须清掉 base.Operate() 置起的 inOperate（flags=0 的预制体不会自动清）：
            // 不清的话第二次倒地时 canOperate 虽重新为 true，CanOperate() 仍因 inOperate 为 true 返回 false ⇒ 救不起来
            EndHandle();

            // ⚠ 幂等（很重要）：救人路径不止一条 —— `PlayerOperationController` 手动扶、`HealBag`（增援）、
            //   `SpecUnitKei`（凯伊）都会调 `Handle → Operate`，而它们在各机器上**各跑一遍** ⇒ 同一个人
            //   可能连着收到两次 4028。而玩家侧 `HealthPlayer.Revive` 会把血量压回 `MaxHealth/10`
            //   ⇒ 刚被加满的血会被第二次"复活"拉掉（10%）。
            if (Health != null && Health.GetHpCurrent() > 0f)
            {
                canOperate = false;
                ReleaseHealBagAuthorization();
                return;
            }

            if (Health != null) Health.Revive();
            canOperate = false;
            ReleaseHealBagAuthorization();
        }

        /// <summary>归还本次倒地占用的增援授权（幂等：多次救人路径重复调用只会归还一次）</summary>
        private void ReleaseHealBagAuthorization()
        {
            if (!_healBagAuthorized) return;
            _healBagAuthorized = false;
            BattleEventBus.RequestAuthorize(Constants.HealBag, false);
        }

        /// <summary>【联机】按同步来的"倒地"标志置位——盟友实例的血量是镜像值，改血量不会走 <c>OnDie</c>。
        /// <para>⚠ 幂等：救人的那一下已经把 <c>canOperate</c> 置回 false，重复的 down=false 消息不能重复归还授权。</para>
        /// <para>⚠ 这条路径**拿不到伤害来源**（盟友的死亡结算发生在对方机器上）⇒ 播报会省掉"被谁"。</para></summary>
        public void ApplyRemoteDown(bool down) => ApplyDown(down, null);
        /// <param name="caused">**直接来源**——播报"被谁击倒"显示的是它（炮台击倒就报炮台，不报呼叫者）</param>
        /// <param name="origin">**起源**（统计口径；播报不用）</param>
        void OnDown(GameObject caused, GameObject origin)
        {
           
            ApplyDown(true, caused);
        }

        /// <summary>倒地置位（本机 <c>Health.OnDie</c> 与联机 down 标志共用同一条链）。</summary>
        private void ApplyDown(bool down, GameObject caused)
        {
            if (down == canOperate) return;
            canOperate = down;

            // 只有玩家/盟友倒地才解锁增援医疗包：HealBag.CaptureTargets 只扫 ActorsManager.Players，
            // NPC 不在这张表里 ⇒ 给它解锁也捞不到人，还会白送一次战备授权。
            if (GetComponent<IPlayerUnit>() != null && down)
            {
                _healBagAuthorized = true;
                BattleEventBus.RequestAuthorize(Constants.HealBag, true);
            }
            else if (!down)
            {
                ReleaseHealBagAuthorization();
            }
            if (down)
            {
                Debug.Log("击杀来源"+caused);
                PlaySound(audioClose);
                // 消息窗：谁被谁击倒了。名字/颜色都走 GameMsg.Of（玩家单位取玩家名 + 角色色），
                // 来源同一个漏斗（无源伤害 / 认不出 ⇒ 空串 ⇒ 播报省掉"被谁"）。
                GameMsg.PlayerDown(GameMsg.Of(Identity), GameMsg.NameOf(caused));
            }
        }


    }
}
