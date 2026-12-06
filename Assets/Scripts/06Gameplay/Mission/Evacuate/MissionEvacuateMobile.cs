using System.Collections.Generic;
using FPSGame.Audio;
using FPSGame.Core;
using FPSGame.Game;
using FPSGame.GameContract;
using FPSGame.Gameplay;
using FPSGame.Utils;
using UnityEngine;
using FPSGame.Core.Interface;

namespace FPSGame.Mission
{

    //第一步 SpecUnitKei调用一个方法显示ReturnBag（要写一个简单的furniture或者写进Furniture_AttachedGeneral或者Furniture_General），然后这边注册监听 播放语音
    //第二步 等待玩家和ReturnBag交互
    //第三步 创建运输机并落地等待登机，要在300秒内完成撤离√播放语音
    //此时会在玩家周围先后刷出多个独立追击波次(第二波在第一波之后 15 秒)，每波清空后各自续刷、持续追咬玩家
    // SpecUnitKei会在触发BattleEventBus.Evacuate后尝试前往撤离点，并且每5米往地上放一根returnPoint
    //第四步 玩家全部登机或者时间到了就起飞
    /// <summary>
    /// 撤离任务(移动)
    /// </summary>
    [AddComponentMenu("任务/撤离/动态撤离", 30)]
    public class MissionEvacuateMobile : MissionEvacuateBase
    {

        enum EvacuateState
        {
            /// <summary>等待凯伊取出回收信标</summary>
            Activation,
            /// <summary>已请求撤离，运输船接近中</summary>
            Approach,
            /// <summary>运输船已就位，等待登机</summary>
            Land,
            /// <summary>结束(撤离成功或超时)</summary>
            End
        }

        [SerializeField]
        [InspectorName("撤离时限(秒)")]
        [Tooltip("从玩家请求撤离开始计时，超时运输船起飞、任务失败")]
        private int m_EvacuateTime = 180;

        [SerializeField]
        [InspectorName("运输船接近时长(秒)")]
        [Tooltip("运输船从高空下降至撤离点上空所用的表现时长")]
        private float m_ApproachTime = 3f;

        [SerializeField]
        [InspectorName("着陆时长(秒)")]
        private float m_LandTime = 3f;

        [SerializeField]
        [InspectorName("悬停高度(米)")]
        private float m_HoverHeight = 50f;

        [SerializeField]
        [InspectorName("每名玩家波次倍率")]
        [Tooltip("请求撤离后，为每名玩家在其位置刷出的追击增援**每一波**的倍率；波次结束后会自动续刷")]
        private float m_WaveScale = 0.35f;

        [SerializeField]
        [InspectorName("每名玩家追击波次数")]
        [Tooltip("每名玩家同时存在的独立追击波次数量；每波各自续刷、互不等待")]
        private int m_ChaseWaveCount = 2;

        [SerializeField]
        [InspectorName("追击波次间隔(秒)")]
        [Tooltip("同一名玩家，第 N 波在前一波创建后经过该秒数才开波")]
        private int m_ChaseWaveInterval = 15;

        /// <summary>是否持续为玩家续刷追击增援(波次结束后自动续刷，任务结束/超时后停止)</summary>
        private bool m_ChaseReinforce;

        /// <summary>还没开波的链：等间隔倒计时，或因玩家阵亡暂停等复活(每 Tick 推进)</summary>
        private readonly List<ChaseLane> m_WaitLanes = new();

        /// <summary>一条追击波次链：(玩家, 槽位)唯一确定，波次清空后自己续刷，与同玩家其他链互不影响</summary>
        private sealed class ChaseLane
        {
            public IActor Player;
            /// <summary>槽位(第几波)，续刷时原样保留</summary>
            public int Index;
            /// <summary>距离开波还有多少秒，每 Tick 减一，&lt;=0 立即开波</summary>
            public int Delay;
            /// <summary>玩家阵亡暂停中：复活后立即开波</summary>
            public bool Paused;
        }

        private EvacuateState stage = EvacuateState.Activation;

        /// <summary>动态撤离的撤离点由任务实体给出，快速模式也不必换成场景起始点</summary>
        protected override bool UseSceneStartPoint => false;


        public override void Activation(MissionBase mission)
        {
            base.Activation(mission);
            stage = EvacuateState.Activation;

            //快速模式：跳过"等凯伊取出信标+等玩家交互"，激活即发起撤离
            if (IsFast)
            {
                OnStartEvacuate(null);
                return;
            }

            //回收信标是凯伊身上的家具，直接订阅它的取出/交互，只有本任务激活时才允许交互
            if (kei)
            {
                kei.OnReturnBagShow += OnReturnBagShow;

                var bag = kei.ReturnBag;
                if (bag)
                {
                    bag.Usable = true;
                    bag.OnRequestEvacuate += OnReturnBagOperate;
                }
            }

            UpdateText("呼叫撤离", "呼叫凯伊取出回收信标");
        }


        public override bool Tick()
        {
            base.Tick();

            switch (stage)
            {
                case EvacuateState.Activation:

                    break;
                case EvacuateState.Approach:
                    UpdateTip("运输船接近中，前往撤离点 [" + Tool.FloatToTime(countDown) + "]");
                    if (--countDown <= 0) TimeOut();
                    break;
                case EvacuateState.Land:
                    UpdateTip("进入雨云号完成撤离 [" + Tool.FloatToTime(countDown) + "]");
                    if (countDown == 60)
                    {
                        CreatNotice("Ayane", "EvacuateMobile60S");
                    }
                    else if (countDown == 30)
                    {
                        CreatNotice("Ayane", "EvacuateMobile30S");
                    }
                    else if (countDown == 10)
                    {
                        CreatNotice("Ayane", "EvacuateMobile10S");
                    }
                    if (--countDown <= 0) TimeOut();
                    break;
                case EvacuateState.End:
                    //与静态撤离一致：收尾 6 秒后播报最终台词
                    if (--countDown == -6) CreatNotice("Yuuka", IsComplete ? "End" : "Fail");
                    break;
            }

            TickWaitLanes();

            return true;
        }

        protected override void Uninit()
        {
            //任务卸载时停掉追击增援的续刷链
            StopChaseReinforcement();
            base.Uninit();
            if (kei)
            {
                kei.OnReturnBagShow -= OnReturnBagShow;

                var bag = kei.ReturnBag;
                if (bag)
                {
                    bag.Usable = false;
                    bag.OnRequestEvacuate -= OnReturnBagOperate;
                }
            }
        }


        /// <summary>凯伊取出回收信标：播报语音并提示玩家交互</summary>
        private void OnReturnBagShow()
        {
            if (stage != EvacuateState.Activation) return;
            CreatNotice("Yuuka", IsComplete ? "Evacuate" : "EvacuateFail");
            UpdateTip("在Kei的回收信标上交互，请求撤离");
        }

        /// <summary>玩家在回收信标上请求撤离</summary>
        private void OnReturnBagOperate(GameObject user)
        {
            if (stage != EvacuateState.Activation) return;
            OnStartEvacuate(user);
        }

        /// <summary>发起撤离：user 为空表示快速模式，没有玩家点击信标</summary>
        private void OnStartEvacuate(GameObject user)
        {
            stage = EvacuateState.Approach;
            countDown = m_EvacuateTime;

            //联动次要撤离区：把本任务自己的撤离点和所有次要撤离区放在一起，选一处离玩家最近的作为实际撤离点
            SelectNearestEvacuatePoint(user);

            UpdateText("运输船接近中", "前往撤离点");
            CreatNotice("Ayane", "CountDownBegins");
            WindowRegistry.CreatCountDown(() => countDown, CountDownTypeEnum.Yellow,61);
            if (user) GlobalEventBus.PlayMeetSpeech(user, SpeechTypeEnum.Evacuate);
            AudioSvc.PlayMusic(AudioSvc.MusicGroup.Evacuate, 0.5f);
            AudioSvc.SetLockMusic(true);
            //通知凯伊带队前往撤离点(沿途留下回收标记)，巡逻队也会随之向撤离点收缩
            BattleEventBus.Evacuate(new(areaPoint));

            CreatReinforcement();
            CreatMedivac();
        }

        /// <summary>
        /// 选择实际使用的撤离点：把"本任务自己的撤离点"与所有次要撤离区放在一起，
        /// 取离玩家最近的一处，并把 area/areaPoint/pos 整体切过去(随后运输机下落、通知凯伊带队等都用这一处)。
        /// </summary>
        private void SelectNearestEvacuatePoint(GameObject user)
        {
            Vector3 playerPos = GetEvacuateRequestPos(user);
            //基准候选是本任务自己的撤离点
            float best = Vector3.Distance(playerPos, areaPoint);
            MissionEvacuateSecondary nearest = null;

            foreach (var zone in _secondaryZones)
            {
                if (!zone) continue;
                float d = Vector3.Distance(playerPos, zone.EvacuatePoint);
                if (d < best)
                {
                    best = d;
                    nearest = zone;
                }
            }

            //最近的仍是本任务自己的点，保持不变
            if (!nearest) return;
            area = nearest.EvacuateAnchor;
            areaPoint = nearest.EvacuatePoint;
            pos = areaPoint;
        }

        /// <summary>
        /// 取"用来挑撤离点"的位置：**触发者优先**（发起撤离的那个人在哪，就按他的位置挑最近的一处）；
        /// 没有触发者（快速模式）则一律按**房主**位置。
        /// <para>▍为什么要换（2026-10-11）：原来第二档是"离当前撤离点最近的玩家" —— 那是**本机视角**的判定，
        /// 两端的玩家集合/位姿都不同 ⇒ 各挑各的撤离点，随后 area/areaPoint、运输机落点、通知凯伊的点全分叉。
        /// 换成"同一个触发者 / 房主"后，两端的输入位置同源 ⇒ 选出同一处。</para>
        /// </summary>
        private Vector3 GetEvacuateRequestPos(GameObject user)
        {
            if (user) return user.transform.position;
            return GetHostPos();
        }

        /// <summary>房主的位置：本机是房主 ⇒ 本机玩家；成员 ⇒ 房主的盟友实例（<see cref="FriendController.NetSid"/> == 0）。
        /// <para>都没找到（房主掉线 / 盟友实例还没建出来）⇒ 退回本机玩家位置。</para></summary>
        private Vector3 GetHostPos()
        {
            var players = ActorsManager.Players;
            for (int i = 0; i < players.Count; ++i)
            {
                var p = players[i];
                if (!p.IsValidMono()) continue;
                if (p.gameObject.TryGetComponent(out FriendController friend) && friend.NetSid == 0u) return p.Pos;
            }
            var self = ActorsManager.Player;
            return self.IsValidMono() ? self.Pos : areaPoint;
        }

        /// <summary>
        /// 为每名玩家各起 N 条独立追击链：第 0 条立即开波，之后每条间隔 m_ChaseWaveInterval 秒再起，
        /// 每条链自己续刷，互不等待(第一波还在打时第二波已经在路上)。
        /// </summary>
        private void CreatReinforcement()
        {
            m_ChaseReinforce = true;
            m_WaitLanes.Clear();
            int count = Mathf.Max(1, m_ChaseWaveCount);
            foreach (var player in ActorsManager.Players)
            {
                for (int lane = 0; lane < count; ++lane)
                {
                    StartLaneLater(player, lane, lane * m_ChaseWaveInterval);
                }
            }
        }

        /// <summary>停掉追击增援的续刷链(任务结束/超时/卸载时调用)</summary>
        private void StopChaseReinforcement()
        {
            m_ChaseReinforce = false;
            m_WaitLanes.Clear();
        }

        /// <summary>延迟开波：delay &lt;= 0 立即开，否则挂进等待表由 TickWaitLanes 推进</summary>
        private void StartLaneLater(IActor player, int lane, int delay)
        {
            if (!m_ChaseReinforce) return;
            if (delay <= 0)
            {
                CreatChaseWave(player, lane);
                return;
            }
            if (HasLane(player, lane)) return;
            m_WaitLanes.Add(new ChaseLane { Player = player, Index = lane, Delay = delay });
        }

        /// <summary>
        /// 为指定玩家的指定槽位刷出一波以其当前位置为目标的追击增援：
        /// 波次 center 每 Tick 跟踪该玩家(玩家跑动时增援持续追来)，该波清空后使用 onEnd 续刷同一槽位；
        /// 若玩家已阵亡(倒地)则暂停这条链，等其复活后由 TickWaitLanes 恢复。
        /// </summary>
        private void CreatChaseWave(IActor player, int lane)
        {
            if (!m_ChaseReinforce) return;

            //玩家对象已销毁：这条链彻底结束，不再续刷
            if (!player.IsValidMono()) return;

            //玩家阵亡(倒地)：暂停这条链，等复活后恢复
            if (player.ActorState == ActorState.Dead)
            {
                PauseLane(player, lane);
                return;
            }

            var param = WaveCreateParams.Evacuate.Set(player.Pos).Scale(m_WaveScale);
            // 波次中心持续跟踪"离当前中心最近的玩家"。
            // ⚠ 不能绑"某个具体玩家"、更不能绑"本机玩家"：前者在两端可能一个有一个没有（盟友幽灵的存活/清理时机不同），
            //   后者只有本机是真身 ⇒ 联机时两端会把同一波怪落到不同地方（2026-10-07 用户口径）。
            Vector3 last = player.Pos;
            param.centerGetter = () => last = ActorsManager.NearestPlayerPos(last);
            param.onEnd = () => CreatChaseWave(player, lane);
            FPSGame.GameContract.BattleHub.Current.CreatWave(param);
        }

        /// <summary>挂起一条链(玩家阵亡)：复活前不再刷，复活后由 TickWaitLanes 立即重开</summary>
        private void PauseLane(IActor player, int lane)
        {
            if (HasLane(player, lane)) return;
            m_WaitLanes.Add(new ChaseLane { Player = player, Index = lane, Paused = true });
        }

        /// <summary>等待表里是否已有这条链(同一玩家同一槽位只允许一条)</summary>
        private bool HasLane(IActor player, int lane)
        {
            for (int i = 0; i < m_WaitLanes.Count; ++i)
            {
                var item = m_WaitLanes[i];
                if (item.Index == lane && item.Player == player) return true;
            }
            return false;
        }

        /// <summary>每秒推进等待中的链：倒计时到点就开波，阵亡的等复活后再开</summary>
        private void TickWaitLanes()
        {
            if (!m_ChaseReinforce || m_WaitLanes.Count == 0) return;

            for (int i = m_WaitLanes.Count - 1; i >= 0; --i)
            {
                var lane = m_WaitLanes[i];
                //玩家对象已销毁：彻底移除
                if (!lane.Player.IsValidMono())
                {
                    m_WaitLanes.RemoveAt(i);
                    continue;
                }
                //阵亡暂停：还没复活就继续等
                if (lane.Paused)
                {
                    if (lane.Player.ActorState == ActorState.Dead) continue;
                    lane.Paused = false;
                }
                if (--lane.Delay > 0) continue;

                m_WaitLanes.RemoveAt(i);
                CreatChaseWave(lane.Player, lane.Index);
            }
        }

        /// <summary>创建撤离用运输机：从高空下降至撤离点上空，随后着陆</summary>
        private void CreatMedivac()
        {
            medivac = Res.CreatPrefab("Prefabs/BattleBase/NeoNimbus", true,
                areaPoint + Vector3.up * 500).GetComponent<MedivacController>();
            medivac.transform.LookAt(areaPoint);
            medivac.Complete += End;
            medivac.SetType(MedivacController.MedivacState.Evacuate);
            medivac.Play("Idle");

            // 落点算一次并存下来：降落时直接用它；顺手把落点旁的树/石块/悬崖清掉（石头会直接穿进机腹）
            PrepareMedivacLanding(medivac.transform);

            float scale = medivac.transform.lossyScale.x;
            Vector3 hover = areaPoint + Vector3.up * (m_HoverHeight * scale);
            Vector3 euler = area.eulerAngles;
            TimerHost.CreatePerTimer(() => {
                if (!medivac || stage != EvacuateState.Approach) return;
                medivac.transform.position = Vector3.Lerp(medivac.transform.position, hover, 30 * Time.deltaTime);
                medivac.transform.eulerAngles = Vector3.Lerp(medivac.transform.eulerAngles, euler, 30 * Time.deltaTime);
            }, m_ApproachTime, Landing);
        }

        /// <summary>着陆：运输船落到撤离点，开始等待登机</summary>
        private void Landing()
        {
            if (stage != EvacuateState.Approach || !medivac) return;
            stage = EvacuateState.Land;
            CreatNotice("Ayane", "Landing");
            UpdateTip("进入雨云号完成撤离 [" + Tool.FloatToTime(countDown) + "]");

            float scale = medivac.transform.lossyScale.x;
            Vector3 forward = Vector3.ProjectOnPlane(area.forward, Vector3.up).normalized;
            // 先摆到落点正后方，再由计时器压过去（垂直方向两者相同，下降表现交给 Land 动画）
            medivac.transform.position = medivacLandPos + forward * (15.5f * scale);
            medivac.Play("Land");

            TimerHost.CreatePerTimer(() => {
                if (!medivac || stage != EvacuateState.Land) return;
                medivac.transform.position = Vector3.Lerp(medivac.transform.position, medivacLandPos, 15 * Time.deltaTime);
            }, m_LandTime, null);
        }

        /// <summary>超时：强制起飞(只带走已登船玩家)，收尾统一由运输机的 Complete 回调处理</summary>
        private void TimeOut()
        {
            if (stage == EvacuateState.End) return;
            //没有运输机(异常)时直接走统一收尾
            if (!medivac)
            {
                End();
                return;
            }
            medivac.ForceTakeOff();
        }

        /// <summary>
        /// 统一收尾(与静态撤离 MissionEvacuateStatic.End 一致)：运输船起飞 → 进入过场 → 14 秒后结算；
        /// 不论玩家是否全部登机(超时会强制起飞)都会走到这里，最终台词由 Tick 的 End 阶段播报。
        /// </summary>
        private void End()
        {
            if (stage == EvacuateState.End) return;
            stage = EvacuateState.End;
            AudioSvc.SetLockMusic(false);
            StopChaseReinforcement();
            countDown = 0;
            // 起飞 = 本局再无交付机会：各玩家背包里还没交的欧帕兹直接在此时算已提交，
            // 否则结算中栏（GameEndWnd 读 CollectProperty）会显示"一件都没交"。
            Furniture_KeiSubmit.SubmitAllPlayersBags();
            kei.gameObject.SetActive(false);
            CreatNotice("Ayane", "TakeOff");
            // 切阶段走事件（原 ServiceLocator.Flow.SetGameState）：GameRoot 订阅后落成既有的静态 setter
            GlobalEventBus.RequestGameState(GameStateEnum.Transition);
            BattleEventBus.EndGame(14);
        }


    }
}
