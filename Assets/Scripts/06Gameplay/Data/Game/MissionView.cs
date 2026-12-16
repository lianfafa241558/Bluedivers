using System.Collections;
using System.Linq;
using FPSGame.Core;
using FPSGame.GameContract;
using FPSGame.Game;
using UnityEngine;
using UnityEngine.Events;
using FPSGame.Utils;
using FPSGame.Gameplay;
using FPSGame.Mission;
using FPSGame.Attributes;

namespace FPSGame.Game
{

    /// <summary>
    /// 任务点在场景中的显示与标记。
    /// </summary>
    [AddComponentMenu("任务/任务点显示")]
    public class MissionView : BaseObject, IMissionPoint
    {

        private static float lastVaildNoticeTime, lastUnvaildNoticeTime;
        #region 接口

        public override float HalfRange => mission.entitySize;

        float IMissionPoint.IconSizeScale => 1;

        float IMissionPoint.AreaRange { get => areaRange; set => areaRange = value; }

        public bool HaveTag(MissionTag tag) => mission.missionTag.HasFlag(tag);

        /// <summary>
        /// 仅场景中加载时使用
        /// </summary>
        public string Title;

        /// <summary>任务点在城区的占地尺寸（米，宽×深）：城区落位/清建筑按这个矩形处理，不再按任务半径。</summary>
        [InspectorName("占地面积（米，宽×深）")]
        public Vector2Int footprint = new Vector2Int(20, 20);
        #endregion
        #region

        #endregion
        /// <summary>在范围内</summary>
        private bool InHalfRange;
        /// <summary>在部署战备范围内</summary>
        private bool InAirdropRange;
        /// <summary>已使用战备</summary>
        private bool allowUseAirdrop;
        /// <summary>已被发现</summary>
        private bool discovered { get; set; }


        private float areaRange;//会变的
        //[HideInInspector]
        public MissionBase mission;//仅用来触发事件
        private int[] requiredAD;
        [SerializeField]
        private UnityEvent actions;


        public void Start()
        {
            StartCoroutine(nameof(Wait));
        }

        public void Init(MissionBase mission, int[] requiredAD)
        {
            this.mission = mission;
            this.requiredAD = requiredAD;
            this.discovered = HaveTag(MissionTag.StratDiscovered);
            areaRange = HaveTag(MissionTag.IsArea) ? mission.entitySize : 0;
            this.mission.OnMissionCompleted += OnMissionComplete;
            // ⚠ 已发现的任务（StratDiscovered 开局即暴露）不需要 Mark，订了也永远用不到
            if (!discovered) GlobalEventBus.OnMark += Mark;
            if (requiredAD.Length > 0) BattleEventBus.OnAirdrop += OnAirdrop;
        }

        public void Uninit()
        {
            this.mission.OnMissionCompleted -= OnMissionComplete;
            GlobalEventBus.OnMark -= Mark;
            if (requiredAD!=null&&requiredAD.Length > 0) BattleEventBus.OnAirdrop -= OnAirdrop;
            enabled = false;
        }

        /// <summary>
        /// ⚠ 静态事件不随场景卸载消失：任务未结束时转场/卸载任务 prefab 走不到 Uninit，
        /// 残留订阅会在下次 Mark 命中已销毁对象（MissingReferenceException）⇒ 销毁时再退一次。
        /// </summary>
        private void OnDestroy()
        {
            GlobalEventBus.OnMark -= Mark;
            BattleEventBus.OnAirdrop -= OnAirdrop;
        }

        private IEnumerator Wait()
        {
            while (GetComponent<ModifyTerrain>())
            {
                yield return null;
            }
            while (!mission)
            {
                yield return null;
            }
            mission.IsInitialized = true;
        }

        protected virtual void Update()
        {

            if (FPSGame.Data.FlowState.GameState != GameStateEnum.Game) return;
            if (!mission||!mission.IsInitialized) return;
            if (!FPSGame.Data.BattleState.IsStartBattle) return;// 数据自持：未就绪时 = false ⇒ 与原空对象语义一致

            var dis = Vector2.Distance(ActorsManager.Player.Pos.ToVector2(), Pos.ToVector2());

            bool entityRange = dis < HalfRange + 10;
            if (HaveTag(MissionTag.OneDiscovered))
            {
                if (entityRange && !discovered)
                {
                    TryDiscovered();
                }
            }
            else//超出距离自动消失的任务
            {
                if (entityRange != InHalfRange)
                {
                    InHalfRange = entityRange;
                    BattleEventBus.MissionStateChange(mission, entityRange);
                }
            }


            if (entityRange && !discovered)
            {
                TryDiscovered();
                if (mission.missionType == MissionType.Nest)
                {
                    ActorsManager.Player.gameObject.GetComponent<PlayerSpeechManager>().Speech(SpeechTypeEnum.DiscoveringOutpost);
                }
                else
                {
                    CreatNotice("Kotama", "ApproachingTarget", () => !InAirdropRange);
                }
                    

            }

            bool inAirdropRange = dis < mission.AirdropRange&& mission.data.cfg.RequiredAD.Count>0;
            if (inAirdropRange != InAirdropRange)
            {
                InAirdropRange = inAirdropRange;
                if (inAirdropRange)//进去又出来就不说了
                {
                    if (!allowUseAirdrop && Time.time - lastVaildNoticeTime > 30)
                    {
                        lastVaildNoticeTime = Time.time;
                        CreatNotice("Kotama", "TaskPodVaildAble", () => InAirdropRange);
                    }
                }
                else
                {
                    if (!allowUseAirdrop && Time.time - lastUnvaildNoticeTime > 30)
                    {
                        lastUnvaildNoticeTime = Time.time;
                        CreatNotice("Kotama", "TaskPodUnvaildAble", () => !InAirdropRange);
                    }
                }
            }

        }

        protected void CreatNotice(string role, string type, System.Func<bool> func = default, float delay = 0, float vaildTime = -1)
        {
            GlobalEventBus.Notice(role, type, func, vaildTime);
        }

        /// <summary>
        /// 尝试暴露该任务
        /// </summary>
        public void TryDiscovered()
        {
            // ⚠ 播报只在"首次发现"：雷达站 RevealAll / EventStart 会对已发现的任务再调一遍这里
            bool first = !discovered;
            discovered = true;
            BattleEventBus.MissionEnityShow(this);
            GlobalEventBus.OnMark -= Mark;
            if (HaveTag(MissionTag.OneDiscovered))
            {
                BattleEventBus.MissionStateChange(mission, true);
            }
            // 消息窗：发现任务点（触发者 = 本机玩家，与本方法上面的距离判定同一口径）
            if (first) GameMsg.Discover(GameMsg.Of(ActorsManager.Player), ShowName);
        }
        private void Mark(GameObject owner, GameObject target, Vector3 point)
        {
            // 静态事件在本帧 Destroy 之后仍可能回调（OnDestroy 还没跑）⇒ 取 transform 前先自检
            if (!this || !target) return;

            if (!discovered && target.transform.IsChildOf(transform))
            {
                TryDiscovered();
            }
        }

        private void OnAirdrop(GameObject source, GameObject _, Vector3 point, AirdropData data)
        {
            if (requiredAD.Contains(data.cfg.ID))
            {
                allowUseAirdrop = true;
                BattleEventBus.OnAirdrop -= OnAirdrop;
            }
        }

        private void OnMissionComplete(MissionBase _)
        {
            actions?.Invoke();
            if(mission.missionType== MissionType.Nest)
            {
                CreatNotice("Kotama", "NestClear",null,0,5);
            }
        }

        /// <summary>
        /// 仅供keyscreen调用来改变提示
        /// </summary>
        public void SetMissionTip(string tip)
        {
            mission.UpdateTip(tip);
        }
    }
}
