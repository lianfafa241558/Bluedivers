using System.Collections.Generic;
using System.Linq;
using FPSGame.Core;
using FPSGame.MapUtils;
using FPSGame.GameContract;
using PEMaths;

using FPSGame.Game;
using UnityEngine;
using FPSGame.Utils;
using FPSGame.Rendering;
using FPSGame.Audio;
using FPSGame.Weapon;
using FPSGame.Core.Interface;

namespace FPSGame.Gameplay
{
    public static partial class FpsHelper
    {
        /// <summary>范围伤害查询的复用缓冲。<para>⚠ 只在"查询 → 立刻拷成快照"这两步之间用：
        /// 后面逐个 InflictDamage 可能连锁触发另一次爆炸，共享缓冲会被覆盖。</para></summary>
        private static readonly List<IActor> HitUnitBuffer = new();

        /// <summary>冲击波查询的复用缓冲：冲击波半径通常远大于伤害外半径，必须单独查一次。
        /// <para>⚠ 与 <see cref="HitUnitBuffer"/> 分开：这里遍历时会给每个单位 ApplyImpulse，
        /// 若与伤害那份共用，后续再有人查一次就把它踩掉。</para></summary>
        private static readonly List<IActor> ShockwaveUnitBuffer = new();

        /// <summary>冲击波竖直上抛占力度的比例：力度 10 ⇒ 上抛 5 m/s（玩家跳跃是 8 m/s），贴脸才真正腾空。</summary>
        private const float ShockwaveLiftScale = 0.5f;

        /// <summary>取离中心最近的肢体(单肢体单位即其主干)，返回是否找到</summary>
        static bool PickNearestPart(IActor unit, Vector3 center, out Damageable part, out Collider collider)
        {
            part = null;
            collider = null;
            var damageables = unit.Damageables;
            if (damageables == null) return false;

            float nearestSqr = float.MaxValue;
            for (int i = 0, l = damageables.Length; i < l; ++i)
            {
                Damageable dam = damageables[i] as Damageable;
                if (!dam) continue;

                Collider col = dam.ClosestCollider(center);
                if (!col) continue;

                float sqr = (col.ClosestPointOnBounds(center) - center).sqrMagnitude;
                if (sqr < nearestSqr)
                {
                    nearestSqr = sqr;
                    part = dam;
                    collider = col;
                }
            }
            return part != null;
        }

        /// <summary>按单位施加一次击退：方向背离中心，力度随距离衰减</summary>
        static void ApplyKnockback(List<IActor> unitList, KineticAreaHitData hitData)
        {
            PEInt radius = hitData.knockbackRadius;
            if (radius <= 0) return;

            for (int i = 0, l = unitList.Count; i < l; ++i)
            {
                IActor unit = unitList[i];
                if (!unit.transform.TryGetComponent(out IPhysical physical)) continue;

                PEVector3 offset = unit.Logic3Pos - hitData.pos;
                PEInt falloff = 1 - PEMath.Clamp(offset.Magnitude / radius,0,1);
                PEVector3 direction = offset.Magnitude > new PEInt(0.0001f) ? offset.Normalized : new(unit.transform.forward);
                PEVector3 vector = direction * (falloff * hitData.knockbackForce);
                vector.y *= hitData.knockbackUpScale;
                //Debug.LogError("施加力"+ vector);
                physical.ApplyImpulse(vector);
            }
        }


        /// <summary>荆棘护甲反伤伤害组（真实伤害，无视抗性稳定为24点）</summary>
        private static readonly List<SKVP<DamageTypeEnum, float>> ThornArmorDamageGroups = new() { new(DamageTypeEnum.Gun, 1) };

        /// <summary>范围动能伤害(HitAreaKinetic)未配置伤害成分时的兜底成分(动能)</summary>
        private static readonly List<SKVP<DamageTypeEnum, float>> DefaultKineticGroups = new() { new(DamageTypeEnum.Gun, 1) };

        /// <summary>
        /// 全队强化"荆棘护甲"：近战攻击玩家阵营单位的攻击者会受到 24 点反伤
        /// </summary>
        private static void TryThornArmorReflect(IDamageable target, GameObject attacker, Vector3 point, ProjectileHitData hitData)
        {
            // 仅近战攻击（子弹为 ProjectileMelee）触发反伤
            if (!hitData.weapon.IsValid() || !(hitData.self.GetComponent<ProjectileMelee>())) return;
            // 需要全队强化，且被攻击方为玩家阵营单位
            // 走数据自持：BattleManager 在 09_Managers，而本文件在玩法层 ⇒ 不能直连（见 BattleState.cs）
            if (!FPSGame.Data.BattleState.HaveBooster(BoosterType.ThornArmor)) return;
            if (!target.gameObject) return;
            Actor targetActor = target.gameObject.GetComponent<Actor>();
            if (!targetActor || (targetActor.Type != UnitTypeEnum.Player && targetActor.Type != UnitTypeEnum.Friend)) return;
            if (!attacker || !attacker.TryGetComponent(out Actor attackerActor)) return;

            // 对攻击者造成 24 点反伤
            IDamageable damageable = attackerActor.MainDamageable;

            if (damageable.Source.IsValid())
            {
                var thornPacket = new DamagePacket {
                    Damage = 24,
                    DamageGroups = ThornArmorDamageGroups,
                    WeaknessBonus = 0,
                    AP = 10,
                    NoSource = false,
                    // §6-⑤：荆棘反伤 = "反伤护甲的主人"造成的；它既是直接来源也是起源
                    // （target.gameObject 在上面已确认带 Actor，取不到就直接用 target.gameObject ⇒ 保持今天行为）
                    DamageOrigin = target.gameObject,
                    DamageCaused = targetActor ? targetActor.gameObject : target.gameObject,
                    Pos = point,
                    DemolishValue = 0,
                    isDirect = true,
                    damageAffected = null,
                    // ★ 反伤由"被打者本端"触发，两端都会算一遍 ⇒ 走同一道房主权威门（玩家/盟友目标例外）
                    LocalEffect = true,
                };
                //反甲
                damageable.InflictDamage(thornPacket);
            }
        }

        public static LayerMask GetHittableLayers(float speed){
            //高速武器不能穿盾
            if (speed>50){
                return LayerDefinition.HittableHighSpeedLayers;
            }
            else
            {
                return LayerDefinition.HittableLayers;
            }
        
        }

        /// <summary>
        /// 解析 <see cref="ProjectileHitData.IgnoreSelf"/>（"不会自伤"）要排除的那个单位。
        /// <para>⚠ 不能只看 <c>self</c>：近战弹（<c>ProjectileMelee</c>）的 prefab 是**独立生成的空 GameObject**
        /// （<c>Projectile_Melee.prefab</c> 只有 Transform + 本脚本），身上根本没有 <c>IActor</c> ⇒
        /// `self.TryGetComponent&lt;IActor&gt;()` 恒为 false，"近战不自伤"形同虚设（玩家被自己那一圈范围伤害打中）。
        /// 改为先看 <c>self</c>、再看**直接来源** <c>caused</c>（= 武器持有者/物件自己，见 <c>ProjectileBase.BuildHitData</c>）。</para>
        /// <para>⚠ 刻意**不**用 <c>origin</c>（起源 = 统计口径，如空投武器的"呼叫者"）：那类物件
        /// （<c>AirdropPod</c> 也置了 <c>IgnoreSelf</c>）本意是"舱体自己不吃自己的落地伤害"，
        /// 顺带把呼叫者也免掉是另一条设计决定，别在这里偷偷改。</para>
        /// </summary>
        private static IActor ResolveSelfActor(in ProjectileHitData hitData)
        {
            if (hitData.self && hitData.self.TryGetComponent(out IActor selfUnit)) return selfUnit;
            if (hitData.caused && hitData.caused.TryGetComponent(out selfUnit)) return selfUnit;
            return null;
        }

        /// <summary>
        /// 求爆炸伤害的落点（供伤害数字与受击反馈使用）：被命中碰撞体表面、朝向爆心的最近点。
        /// 直接用爆心会让大范围爆炸的所有伤害都堆在同一位置；用碰撞体 bounds.center 则巨型单位
        /// （例如一整片护盾）会把伤害点显示在球心，看不出真正命中在哪里。
        /// </summary>
        /// <param name="collider">被命中的碰撞体</param>
        /// <param name="explosionCenter">爆心（爆炸判定起点）</param>
        /// <returns>伤害落点；碰撞体无效或爆心在其内部时返回爆心本身</returns>
        private static Vector3 GetExplosionHitPoint(Collider collider, Vector3 explosionCenter)
        {
            if (!collider) return explosionCenter;
            // 非凸 MeshCollider 无法求表面最近点（会原样返回入参），退化为包围盒最近点
            Vector3 hitPoint = collider is MeshCollider mesh && !mesh.convex
                ? collider.ClosestPointOnBounds(explosionCenter)
                : collider.ClosestPoint(explosionCenter);
            // 爆心落在碰撞体内部时最近点就是爆心本身，此时直接沿用爆心
            if ((hitPoint - explosionCenter).sqrMagnitude <= 0.0001f) return explosionCenter;
            return hitPoint;
        }

        /// <summary>
        /// 命中/爆炸的**逻辑噪声半径**（与 <see cref="Hit"/> 内原本的算法逐字一致 ⇒ 单一事实来源）。
        /// 抽出来是为了让"远端表现弹"也能复刻同一条噪声（见 <see cref="PlayImpactFxRemote"/>）。
        /// </summary>
        private static PEInt ImpactNoiseRadius(ProjectileHitData hitData)
        {
            var data = hitData.data;
            if (data == null) return 0;

            PEInt noise = data.GetImpactSoundRadius(hitData.chargeScale);
            //爆炸本来就该是大动静：至少按伤害外半径发声
            if (data.UseExplode)
            {
                PEInt outer = data.GetDamageOuterRadius(hitData.chargeScale);
                if (outer > noise) noise = outer;
            }
            // 噪声倍率(改装)：开火噪声在 WeaponBaseController 那边缩放，命中噪声在这里统一乘，
            // 两处共用同一个属性 ⇒ 消音器不会只安静开火、落地却还是巨响。
            // weapon 为空(地雷/持续效果等自带伤害源)按原值，不受武器改装影响
            if (hitData.weapon) noise *= hitData.weapon.NoiseScale;
            return noise;
        }

        /// <summary>
        /// 【表现层】**远端表现弹**的命中：照常播表现 + **本地验算一次命中/爆炸噪声**（2026-10-11 用户口径"两边一致"）。
        ///
        /// <para>▍为什么要复刻：原来命中噪声只在**开枪者本机**发 ⇒ 本端的怪完全听不到"队友的子弹落地 / 爆炸"。</para>
        /// <para>⚠ 为什么单开一个方法（而不是给 <see cref="PlayImpactFx"/> 加参数）：它是挂到子弹 <c>OnHit</c> 委托上的，
        /// 与"真命中"那条路（<c>OnHit -= FpsHelper.Hit</c> 那套）共用同一个签名容易被误摘/误加。</para>
        /// </summary>
        public static void PlayImpactFxRemote(ProjectileHitData hitData)
        {
            PEInt noise = ImpactNoiseRadius(hitData);
            if (noise > 0)
            {
                FPSGame.Utils.NetSyncLog.AiLog("噪声·发(命中·远端复刻)",
                    $"{((hitData.origin != null) ? hitData.origin.name : "<无源>")} @{hitData.pos:F2} 半径={noise}",
                    (hitData.origin != null) ? hitData.origin.GetInstanceID() : 0, 0.5f);
                UnitEventBus.Noise(new NoiseData { source = hitData.origin, pos = (PEVector3)hitData.pos, radius = noise });
            }
            PlayImpactFx(hitData, false);
        }

        /// <summary>
        /// 只播"命中表现"：命中特效 / 命中音效 / 弹痕（**不结算任何伤害、不发噪声、不推命中事件**）。
        ///
        /// <para>▍为什么要单独抽出来（2026-10-09）：联机里"别人开枪"的表现弹
        /// （<c>WeaponBaseController.SpawnVisualBullet</c>）必须摘掉 <see cref="Hit"/>（伤害由开枪者本机结算），
        /// 但特效/音效/弹痕也都住在 <see cref="Hit"/> 里 ⇒ 一起被摘掉后，**对方屏幕上那颗子弹命中时没有任何反馈**，
        /// 看起来就是"穿过去了、没命中"（用户实测）。现在拆开：表现弹只挂本方法 ⇒ 伤害为零、表现照旧。</para>
        ///
        /// <para>⚠ 调用方应传**已经算好的命中点**（表现弹用同步过来的终点）。</para>
        /// </summary>
        public static void PlayImpactFx(ProjectileHitData hitData) => PlayImpactFx(hitData, true);

        /// <param name="canSpawnUnit">本次是不是"**真命中**"（= 伤害由本机结算的那一份）：
        /// 命中特效若是单位，只有它可以负责创建（见 <see cref="SpawnUnitImpact"/>）。</param>
        static void PlayImpactFx(ProjectileHitData hitData, bool canSpawnUnit)
        {
            var damageData = hitData.data;
            if (damageData == null)
            {
                // 数据说话：表现弹的伤害配置为空 ⇒ 命中时**一点反馈都没有**（本方法直接返回）
                FPSGame.Utils.NetSyncLog.Warn("命中表现", $"伤害配置为空 ⇒ 跳过全部命中表现 点={hitData.pos:F2} 武器={(hitData.weapon.IsValid() ? hitData.weapon.name : "<无>")}");
                return;
            }

            // ⚠ 先判开关再拼串：每发命中都走这里，BulletLog 不是 [Conditional]
            if (FPSGame.Utils.NetSyncLog.BulletEnabled)
                FPSGame.Utils.NetSyncLog.BulletLog("命中表现", $"点={hitData.pos:F2} 命中物={(hitData.collider != null ? hitData.collider.name : "<无>")}" +
                    $" 特效={damageData.ImpactVfx} 音效={damageData.ImpactSfx} 弹痕={damageData.UseHole}" +
                    // 三项都没有 ⇒ "打中了但什么也看不见"，这条日志就是那件事的直接证据
                    ((!damageData.ImpactVfx && !damageData.ImpactSfx && !damageData.UseHole) ? " ←三项全空：本发命中注定没有任何视觉反馈" : ""));

            Vector3 point = hitData.pos;
            Vector3 normal = hitData.normal;
            Collider collider = hitData.collider;   // 允许为空（表现弹只有终点、没有碰撞体）
            GameObject origin = hitData.origin;

            //特效
            if (damageData.ImpactVfx)
            {
                // ★ 命中特效本身是**单位**（带 IActor，如地雷/诱饵/护盾）⇒ 走可生成单位表的联机创建，
                //   不能走 VfxPool：那样两端各造一份且不领号，之后按号的伤害/死亡消息全部落空。
                if (damageData.ImpactVfx.GetComponentInChildren<IActor>(true) != null)
                {
                    // 表现弹（别人开火的复刻）只在"开枪者本机打不出真弹"时才由本端补造：
                    // 临时武器/布置类（地雷）在非权威端本来就只放表现弹 ⇒ 房主只能靠这条造。
                    // 玩家武器的真命中在开枪者那台，由它请求房主（否则房主自造 + 请求 = 两份）。
                    if (canSpawnUnit || hitData.weapon is WeaponTemporaryController)
                        SpawnUnitImpact(damageData, hitData);
                }
                else if (damageData.ImpactVfx.TryGetComponent(out ProjectileBase projectile))
                {
                    Component ps = VfxPool.Creat(projectile, point + (normal * damageData.ImpactVfxSpawnOffset), damageData.UseCollisionDirection ? Quaternion.LookRotation(normal) : default);
                    ps?.GetComponentInChildren<IVfxEffect>()?.SetOrigin(origin, hitData.weapon.IsValid() ? hitData.weapon.gameObject : null, collider, point);
                    ps?.GetComponentInChildren<ProjectileBase>()?.Shoot(hitData.weapon);
                }
                else
                {
                    GameObject ps = VfxPool.Creat(damageData.ImpactVfx, point + (normal * damageData.ImpactVfxSpawnOffset), damageData.UseCollisionDirection ? Quaternion.LookRotation(normal) : default, (collider.IsValid() && (!damageData.OnlyTerrain || collider is TerrainCollider)) ? collider.transform : null);
                    ps?.GetComponentInChildren<IVfxEffect>()?.SetOrigin(origin, hitData.weapon.IsValid() ? hitData.weapon.gameObject : null, collider, point);
                }

            }
            //音效
            if (damageData.ImpactSfx)
            {
                AudioSvc.PlaySound(new(damageData.ImpactSfx, point, hitData.sfxRange, AudioGroups.Impact));
            }
            //弹痕
            if (damageData.UseHole)
            {
                var parent = (collider.IsValid() && (!damageData.OnlyTerrain || collider is TerrainCollider)) ? collider.transform : null;
                var go=VfxPool.Creat(damageData.Hole.IsValid() ? damageData.Hole : bulletHoles.RandomTake(), point, Quaternion.LookRotation(normal), parent);
                //Debug.LogError(parent != null?( 1 << parent.gameObject.layer)+"/"+ LayerDefinition.UnitLayers.value: "无父级");
                if (parent!=null&&LayerDefinition.UnitLayers.Contains(1 << parent.gameObject.layer))
                {
                    go.transform.localScale *= 0.5f;
                }
            }
        }

        /// <summary>命中特效是**单位**时的创建：房主/单机真造并广播 4063；成员按武器来源决定"请求房主"还是"什么都不做"。
        /// <para>⚠ 预制体根必须挂 <see cref="NetObject"/> 编号（由 <c>Tools/可生成单位表</c> 收表），否则一条 Warn 后不创建。</para></summary>
        static void SpawnUnitImpact(IDamageData damageData, ProjectileHitData hitData)
        {
            GameObject prefab = damageData.ImpactVfx;
            var net = prefab.GetComponent<NetObject>();
            if (net == null || net.Id == 0)
            {
                NetSyncLog.Warn("命中表现", $"命中特效是单位但预制体没有 NetObject 编号 ⇒ 跳过创建：{prefab.name}（跑 Tools/可生成单位表）");
                return;
            }

            Vector3 normal = hitData.normal;
            Vector3 pos = hitData.pos + (normal * damageData.ImpactVfxSpawnOffset);
            float yaw = (damageData.UseCollisionDirection && normal.sqrMagnitude > 0.0001f
                ? Quaternion.LookRotation(normal) : Quaternion.identity).eulerAngles.y;

            IActor originActor = null;
            if (hitData.origin.IsValid()) hitData.origin.TryGetComponent(out originActor);
            int team = originActor != null ? originActor.Team : int.MinValue;   // int.MinValue = 不指定，用预制体上的队伍

            // 玩家武器只在开枪者本机真结算（对端只放表现弹）⇒ 成员必须**请求房主**，否则它那发的生成永远没人做；
            // AI 武器 / 持续效果 / 地雷链爆两端都在跑 ⇒ 房主自己那份就会造，成员再请求就是两份。
            GameObject ps = hitData.weapon is WeaponPlayerController
                ? BattleHub.Current.SpawnAtShared(net.Id, pos, yaw, team)
                : BattleHub.Current.SpawnAt(net.Id, pos, yaw, team);
            if (ps == null) return;

            // 归属：Origin 过不了网，只有造它这一端补得上（队伍已在创建时给过，随 4063 带到复刻端）
            ps.GetComponentInChildren<IVfxEffect>()?.SetOrigin(hitData.origin, hitData.weapon.IsValid() ? hitData.weapon.gameObject : null, hitData.collider, hitData.pos);
            if (originActor != null)
            {
                IActor actor = ps.GetComponent<IActor>();
                if (actor == null) actor = ps.GetComponentInChildren<IActor>(true);
                if (actor != null) actor.Origin = originActor;
            }
        }

        /// <summary>
        /// 击中
        /// </summary>
        public static void Hit(ProjectileHitData hitData)
        {
 

            //真的会有这种情况吗？？？
            if (!hitData.data.IsValid()) {
                Debug.LogError("没有伤害组件"+ hitData.origin + hitData.pos);
                return;
            }
            Vector3 point = hitData.pos;
            Vector3 normal = hitData.normal;
            Collider collider = hitData.collider;//要考虑碰撞体为空（爆炸）
            PEInt charg = hitData.chargeScale;
            GameObject soure = hitData.origin;
        
            var damageData = hitData.data;
            PEInt damageOuterRadius = damageData.GetDamageOuterRadius(charg);
            PEInt damageInnerRadius = damageData.GetDamageInnerRadius(charg);
            PEInt shockwave = damageData.GetShockwaveRadius(charg);
            PEInt shockwaveForce = damageData.GetShockwaveForce(charg);
            PEInt destructe = damageData.GetDestructeRadius(charg);
            PEInt soundRadius = damageData.GetSoundRadius(charg);

            PEInt damageScale= (hitData.useDiffScale ? DiffDamageScale() : 1);
            //Debug.LogWarning(collider + "蓄力" + charg + "最终范范围 + damageRange+"伤害组成数量"+ damageData.DamageGroup.Count, collider);
            //Debug.LogWarning(collider + "蓄力" + charg);
            //直击
            if (damageData.GetDirectDamage(1)>0&&collider.IsValid()&& collider.TryGetComponent(out IDamageable comp)&& comp.Source.IsValid())
            {
                //Debug.LogWarning("对" + collider.gameObject.name, collider.gameObject);
                //Debug.LogWarning("造成直击伤害" + damageData.GetDirectDamage(charg), collider.gameObject);
                //Debug.LogWarning(" 基础伤害" + damageData.DamageDirect, collider.gameObject);

                // 全队强化"荆棘护甲"：近战攻击玩家阵营单位时，攻击者受到 24 点反伤
                TryThornArmorReflect(comp, soure, point, hitData);
                //Debug.LogWarning("对" + comp.gameObject.name + "造成直击伤害" + damageData.GetDirectDamage(charg) * damageScale+"穿甲等级"+ damageData.GetDirectAP(charg)+"原始值");
                var directPacket = new DamagePacket
                {
                    Damage = damageData.GetDirectDamage(charg) * damageScale,
                    DamageGroups = damageData.DamageGroupDirect,
                    AboVulnerabilityGroup = damageData.AboVulnerabilityGroup,
                    WeaknessBonus = damageData.GetWeaknessBonus(),
                    AP = damageData.GetDirectAP(charg),
                    NoSource = damageData.NoSource || !soure,
                    // 起源 = 统计口径（空投炮台 ⇒ 呼叫者）；直接来源 = 显示/AI 口径（⇒ 炮台自己）
                    DamageOrigin = soure,
                    DamageCaused = hitData.caused,
                    Pos = point,
                    DemolishValue = damageData.GetDemolishValue(0),
                    isDirect = true,
                    damageAffected = collider,
                    // 透传"这只伤害物是各端本地生成的" ⇒ 门在 Damageable.InflictDamage（直击也要过它）
                    LocalEffect = hitData.localEffectDamage,
                };
                //直击
                comp.InflictDamage(directPacket);
            }
         
            //爆炸
            if (damageData.UseExplode)
            {
                // 查询走复用缓冲，紧接着拷成快照：下面 InflictDamage 可能重入（连锁爆炸），不能让缓冲被覆盖
                UnitQuery.FindUnits(new PECircle((PEVector2)point, damageOuterRadius), new(), null, HitUnitBuffer);
                // 近战"不自伤"：排除开枪者自己（⚠ 不能只看 self，见 ResolveSelfActor）
                if (hitData.IgnoreSelf)
                {
                    IActor selfUnit = ResolveSelfActor(hitData);
                    if (selfUnit != null) HitUnitBuffer.Remove(selfUnit);
                }
                //移除忽略环境效果的单位
                if (hitData.isSustainedEffect)
                {
                    HitUnitBuffer.RemoveAll(item => item.gameObject.TryGetComponent<IgnoreSustainedEffect>(out var _));
                }
                //Debug.LogError("忽略自身?"+hitData.IgnoreSelf+" "+owner);
                //Debug.LogError("目标数量"+unitList.Count);
                //for (int i = 0; i < unitList.Count; ++i)
                //{
                    //Debug.LogWarning("目标"+ unitList[i].gameObject);
                //}
                // 拷成快照：后面还可能连锁爆炸/单位死亡，缓冲会被下一次查询覆盖（冲击波那一段也要用这份）
                var unitList = new List<IActor>(HitUnitBuffer);

                // 展平成"伤害组件"快照（替代 Select/SelectMany/ToList 三个分配）
                var list = new List<IDamageable>(unitList.Count * 2);
                for (int i = 0, l = unitList.Count; i < l; ++i)
                {
                    IDamageable[] parts = unitList[i].Damageables;
                    if (parts == null) continue;
                    for (int k = 0, kl = parts.Length; k < kl; ++k) list.Add(parts[k]);
                }

                //Debug.LogWarning("范围" + "内的目标数量"+ list.Count);
                foreach (Damageable item in list)//每一个伤害组件
                {
                    if (item == null) continue;

                    Collider exolosionCollider = item.ClosestCollider(point);
                    if (!exolosionCollider)
                    {
                        Debug.LogError("目标"+item+"没有碰撞箱",item);
                        continue;
                    }
                    PEInt value = 0;
                    var centerDisance = PEVector3.Distance((PEVector3)exolosionCollider.bounds.center, (PEVector3)point);
                    //伤害数字/受击反馈的落点：碰撞体表面朝向爆心的最近点
                    //用爆心 point 会让大范围爆炸的所有伤害堆在同一处；用 bounds.center 则巨型单位（如整片护盾）会把数字显示在球心，看不出实际命中位置
                    Vector3 hitPoint = GetExplosionHitPoint(exolosionCollider, point);
                    float hitDistance = -1f;
                    bool blocked = false;
                    if (centerDisance <= damageInnerRadius)
                    {
                        value = damageData.GetExplosionDamage(charg, 0) * damageScale;
                        hitDistance = 0f;
                    }
                    else
                    {
                        blocked = !item.ExplosionBlocking(point, out var hitCollider);
                        if (!blocked)
                        {
                            hitDistance = Vector3.Distance(hitCollider.ClosestPointOnBounds(point), point);
                            value = damageData.GetExplosionDamage(charg, (PEInt)hitDistance) * damageScale;
                        }
                    }
                    var ownerGo = ((IDamageable)item).ActorGo;

                    if (value > 0)
                    {
                        //Debug.LogWarning("对" + item.gameObject.name + "造成爆炸伤害" + value +"穿甲等级"+ damageData.GetExplosionAP(charg), item.gameObject);
                    
                        var explosionPacket = new DamagePacket
                        {
                            Damage = value,
                            DamageGroups = damageData.DamageGroupExplosion,
                            AboVulnerabilityGroup = damageData.AboVulnerabilityGroup,
                            WeaknessBonus = damageData.GetWeaknessBonus(),
                            AP = damageData.GetExplosionAP(charg),
                            NoSource = damageData.NoSource || !soure,
                            DamageOrigin = soure,
                            DamageCaused = hitData.caused,
                            //Pos = point,//大范围爆炸时所有目标都显示在同一处
                            //Pos = exolosionCollider.bounds.center,//巨型单位会把伤害点显示在包围盒中心，看不出命中位置
                            Pos = hitPoint,
                            DemolishValue = damageData.GetDemolishValue(centerDisance),
                            isDirect = false,
                            damageAffected = exolosionCollider,
                            // 透传"各端本地生成"标记，门在 Damageable.InflictDamage
                            LocalEffect = hitData.localEffectDamage,
                            // 这一份是"每个部位各一份"的爆炸包 ⇒ 元素成分只给主体结算（肢体那份会被丢掉）
                            AreaHit = true,
                        };
                       
                        //爆炸
                        item.InflictDamage(explosionPacket);
                    }
                }

                //冲击波：半径可以远大于伤害范围，必须单独查一次
                //⚠ 原来复用上面"伤害外半径"那份 unitList ⇒ 冲击波填 40、伤害 25 时，25~40m 的目标根本进不来，半径白填
                if (shockwave>0) {
                    UnitQuery.FindUnits(new PECircle((PEVector2)point, shockwave), new(), null, ShockwaveUnitBuffer);
                    // 直接遍历缓冲：循环体只有 ApplyImpulse，不会重入命中流程，缓冲不存在被踩掉的风险
                    for (int i = 0, l = ShockwaveUnitBuffer.Count; i < l; ++i)
                    {
                        var item = ShockwaveUnitBuffer[i];
                        if (item == null || !item.transform.TryGetComponent(out IPhysical physical)) continue;

                        PEInt distance = PEVector3.Distance((PEVector3)item.CenterPos, (PEVector3)point);
                        // 衰减：伤害外半径内恒定满力，之后再线性衰减到冲击波半径处为 0
                        // ⚠ 不复用伤害的衰减曲线（内半径满、外半径归零）：冲击波是"推力"，在伤害圈外也该推得动
                        PEInt falloff;
                        if (distance <= damageOuterRadius || shockwave <= damageOuterRadius) falloff = 1;
                        else falloff = 1 - PEMath.Clamp((distance - damageOuterRadius) / (shockwave - damageOuterRadius), 0, 1);

                        PEVector3 vector = (PEVector3)(item.CenterPos - point).normalized * (falloff * shockwaveForce);
                        // 竖直分量：地面上的爆炸对地面单位几乎纯水平，被 GroundDrag(2/s) 一压只能滑 v₀/2 ⇒ 看着"推两米就停"。
                        // ⚠ 不能简单写 vector.y *= 2：爆炸点在空中时几何 y 是负的，那样是把人往地里按。
                        // 这里改成"至少给力度的 ShockwaveLiftScale 作为上抛"，离地后走 AirDrag(1/s)，位移翻倍还带腾空
                        PEInt lift = falloff * shockwaveForce * new PEInt(ShockwaveLiftScale);
                        if (vector.y < lift) vector.y = lift;

                        physical.ApplyImpulse(vector);
                        // 零力（爆炸边缘外）不打印：原来每次爆炸每个单位都刷一条 Warning，纯噪音
                        if (vector.x.RawInt != 0 || vector.y.RawInt != 0 || vector.z.RawInt != 0)
                            NetSyncLog.DamageLog("物理","对物体" + item.gameObject + "施加力" + vector);
                    }
                }


                //屏震：冲击波是"以世界点为源"的事件 ⇒ 附近所有相机（玩家/载具/炮台）一起抖。
                //半径放到冲击波的 1.6 倍：站在推力边缘外一点也该感到脚下发麻。
                //强度走开方映射：线性(力度×0.05)下力度 10 只有 0.5，再被 trauma² 砍到 1/4 ⇒ 中距离看着像没震；
                //开方后 10 ⇒ 0.63、25 ⇒ 1.0，小当量也有得看，大当量不至于顶满头
                if (shockwave > 0)
                    BaseSelfController.BroadcastCameraShake(point, shockwave.RawFloat * 1.6f,
                        Mathf.Clamp01(Mathf.Sqrt(Mathf.Max(0f, shockwaveForce.RawFloat)) * 0.2f));

                //地形破坏
                if (destructe > 0)
                {
                    //Debug.LogError($"地形破坏{point} 内半径{(destructe / new PEInt(1.5f)).RawFloat} 外半径{destructe.RawFloat} 深度{(destructe / 5).RawFloat}");
                    //按破坏外半径擦除积雪遮罩
                    SnowController.RemoveSnow(point, destructe.RawFloat);
                    //ModifyHeightMap 是协程（迭代器），必须用 StartCoroutine 启动，直接调用不会执行；
                    //⚠ 最后一个 refresh 传 false：原来默认 true ⇒ 每一发爆炸弹坑都整张 NavMesh 重烘。
                    //现在只"标脏"，由 TerrainClearer 按 RefreshInterval 合并成一次重烘
                    TimerHost.RunCoroutine(TerrainUtils.ModifyHeightMap(point, (destructe / new PEInt(1.5f)).RawFloat, destructe.RawFloat, (destructe / 5).RawFloat, ShapeType.Circle, false, false));
                    TerrainClearer.MarkTerrainChanged();
                    //地表物：与弹坑同半径摧毁（树/石块走"可被摧毁"白名单，内部按帧合并提交，不会逐棵重建地形树数据），
                    TerrainClearer.DestroyInRadius(point, destructe.RawFloat);
                }

           

            }

            //警告
            if (BattleHub.Current.IsPresent)
            {
                //表现层：HUD 擦弹/受击提示(仍用旧的音效半径口径)
                if (soundRadius > 0)
                {
                    UnitEventBus.BulletHit(soure, (PEVector3)point, soundRadius);
                }

                //逻辑层噪声：命中点发出(开火处的枪声由 WeaponBaseController 在开火时另发)
                // ⚠ 算法抽进 ImpactNoiseRadius ⇒ 与"远端表现弹的本地复刻"（PlayImpactFxRemote）共用同一份
                PEInt impactNoise = ImpactNoiseRadius(hitData);
                if (impactNoise > 0)
                {
                    FPSGame.Utils.NetSyncLog.AiLog("噪声·发(命中)",
                        $"{((soure != null) ? soure.name : "<无源>")} @{point:F2} 半径={impactNoise}",
                        (soure != null) ? soure.GetInstanceID() : 0, 0.5f);
                    UnitEventBus.Noise(new NoiseData { source = soure, pos = (PEVector3)point, radius = impactNoise });
                }
            }

            // 命中表现（特效 / 音效 / 弹痕）：抽进 PlayImpactFx —— 联机的"表现弹"要单独复用它
            // （只摘伤害、保留表现），见那个方法的说明。
            PlayImpactFx(hitData);
        }




        /// <summary>
        /// 范围动能(非爆炸)伤害：对范围内每个单位逐个结算一次"直击包"。
        /// 与 <see cref="Hit(ProjectileHitData)"/> 爆炸分支的区别：
        /// - isDirect=true：绕开爆炸抗性与爆炸遮挡判定(即"非爆炸伤害")
        /// - 每个单位只结算一次(取离中心最近的肢体)，而非每个肢体各算一次
        /// - 不派发命中特效/音效/弹痕/地形破坏等副作用
        /// - 可排除自身单位、可附加击退
        /// </summary>
        /// <param name="hitData">范围动能伤害参数</param>
        public static void HitAreaKinetic(KineticAreaHitData hitData)
        {
            if (!hitData.data.IsValid()) return;
            PEInt outer = hitData.data.GetDamageOuterRadius(1);
            float outerRadius = outer.RawFloat;
            if (outerRadius <= 0f) return;

            // 打击范围内任意单位(不做队伍过滤)，仅排除 hitData.exclude
            // 查询走 05_UnitCore 的入口（未接管时返回空列表 ⇒ 下面的 Count==0 提前 return，等价原 IsPresent 守卫）
            FPSGame.Game.UnitQuery.FindUnits(
                new PECircle((PEVector2)hitData.pos, outer),
                TargetCfg.All,
                unit => VaildTarget(unit)
                     && unit != hitData.exclude
                     && (hitData.filter == null || hitData.filter(unit)),
                HitUnitBuffer);
            if (HitUnitBuffer.Count == 0) return;
            // 拷成快照：下面逐个 InflictDamage 可能触发死亡/连锁效果，不能继续读共享缓冲（末尾 ApplyKnockback 也要用）
            var unitList = new List<IActor>(HitUnitBuffer);

            var groups = hitData.groups != null && hitData.groups.Count > 0 ? hitData.groups : DefaultKineticGroups;
            bool noSource = hitData.data.NoSource || !hitData.soure;

            // 依次逐个单位结算
            for (int i = 0, l = unitList.Count; i < l; ++i)
            {
                // 每个单位只结算一次：取离中心最近的肢体(单肢体单位即其主干)
                if (!PickNearestPart(unitList[i], hitData.pos.RawVector3, out Damageable part, out Collider collider)) continue;

                PEInt distance = PEVector3.Distance((PEVector3)collider.bounds.center, (PEVector3)hitData.pos);
                PEInt value = hitData.data.GetExplosionDamage(1, distance);
                if (value <= 0) continue;

                part.InflictDamage(new DamagePacket
                {
                    Damage = value,
                    DamageGroups = groups,
                    AboVulnerabilityGroup = hitData.data.AboVulnerabilityGroup,
                    WeaknessBonus = hitData.data.GetWeaknessBonus(),
                    AP = hitData.data.GetExplosionAP(1),
                    NoSource = noSource,
                    // 范围动能（踩踏等）：发起者自己即直接来源 ⇒ 不填 caused，由 Health 回落成起源
                    DamageOrigin = hitData.soure,
                    Pos = collider.ClosestPointOnBounds(hitData.pos.RawVector3),
                    DemolishValue = hitData.data.GetDemolishValue(distance),
                    isDirect = true,//直击包：绕开爆炸抗性/爆炸遮挡，即"非爆炸伤害"
                    damageAffected = collider,
                    // 透传"各端本地生成"标记（踩踏等），门在 Damageable.InflictDamage
                    LocalEffect = hitData.localEffectDamage,
                });
            }

            if (hitData.knockbackForce > 0) ApplyKnockback(unitList, hitData);
        }

        /// <summary>范围动能伤害参数(仿 <see cref="ProjectileHitData"/> 的扁平结构)</summary>
        public struct KineticAreaHitData
        {
            /// <summary>伤害配置：取用其外半径、伤害值、穿甲、弱点火、拆毁值、无源</summary>
            public IDamageData data;
            /// <summary>伤害成分(动能填 {Gun,1})；null/空则退化为 {动能,1}</summary>
            public List<SKVP<DamageTypeEnum, float>> groups;
            /// <summary>范围中心</summary>
            public PEVector3 pos;
            /// <summary>伤害来源(可空)</summary>
            public GameObject soure;
            /// <summary>需要排除的单位(通常为自身，可空)</summary>
            public IActor exclude;
            /// <summary>额外过滤(如只打敌人)；null=打范围内所有单位</summary>
            public System.Func<IActor, bool> filter;
            /// <summary>击退力度(0=不击退)</summary>
            public PEInt knockbackForce;
            /// <summary>击退半径(0=沿用伤害外半径)</summary>
            public PEInt knockbackRadius;
            /// <summary>击退竖直倍率(1=保持原方向)</summary>
            public PEInt knockbackUpScale;
            /// <summary>本端**本地生成**的效果伤害（踩踏等）：非权威端只对玩家/盟友落地，
            /// 口径与 <see cref="ProjectileHitData.localEffectDamage"/> 完全一致。</summary>
            public bool localEffectDamage;
        }
    }
}
