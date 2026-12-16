using System.Collections.Generic;
using System.Linq;
using FPSGame.Core;
using FPSGame.Core.Interface;
using FPSGame.GameContract;
using FPSGame.Game;
using FPSGame.DayNightSystem;
using UnityEngine;
using FPSGame.Utils;
using FPSGame.Data;
using FPSGame.Gameplay;
using FPSGame.GameData;
using FPSGame.Net;

namespace FPSGame.Managers
{



    /// <summary>
    /// 任务生成、难度与结算结果管理。
    /// </summary>

    public class TaskManager : Singleton<TaskManager>,I_GlobaManager
    {
        /// <summary>无任务时的中性难度系数（全 0 ⇒ 不缩放）。</summary>
        private static readonly int[] s_neutralExtraDiff = new int[4];

        /// <summary>
        /// 把下层需要的那几个值发布到数据自持点（2026-10-01 取代 <c>ServiceLocator.Task</c> 槽 + <c>ITaskService</c> 契约）。
        ///
        /// <para>▍⚠ 必须在本类**所有**会改这些值的地方调用 —— 目前 4 处：<c>Init()</c>（建任务）、<c>SetTask()</c>（选图/难度）、
        /// <c>EnsureSceneData()</c>（场景模式：<c>CampaignCfg</c> 补数据）与 <c>ResetTask()</c>（回大厅清空）。</para>
        /// <para>▍<c>CollectProperty</c> 传的是**引用**：<c>OOPart</c> 会直接往这个字典里累加，不能做快照
        /// （已核对全仓：该字段在 <c>SelectTaskData</c> 初始化后再未被重新赋值）。</para>
        /// <para>▍<c>Countdown</c> 不在同步之列：它是"运行时读数"，由 <c>MedivacController</c> 推进（递减 / 按强化项设初值）；
        /// 复位到 16 发生在**开始新一局**（本类 <c>SetTask()</c>，与 <c>task.Countdown = 16</c> 原本的位置一致）。
        /// <c>TaskState.Countdown</c> 就是它的唯一存放处。</para>
        /// </summary>
        private void SyncTaskState()
        {
            // 场景模式（无 TaskCfg/main，由 CampaignCfg 驱动）也算"有任务"，否则撤离点等下层逻辑会按"无任务"整段跳过
            bool haseTask= nowTask.main != null || nowTask.SceneMode;
            TaskState.HasTask = haseTask;
            TaskState.ExtraDifficulty = haseTask && nowTask.ExtraDifficulty != null ? nowTask.ExtraDifficulty : s_neutralExtraDiff;
            TaskState.Difficulty = haseTask ? nowTask.difficulty : DifficultyEnum.Normal;
            TaskState.EnemyVarietyType = haseTask ? nowTask.EnemyVarietyType : default;
            TaskState.CollectProperty = haseTask ? nowTask.collectProperty : new Dictionary<OOPartEnum, int>();
            // 本局权威随机种子（联机：房主决定、随开局广播下发；无任务时归 0 = 未指定）
            TaskState.Seed = haseTask ? _matchSeed : 0;
        }

        /// <summary>
        /// 回到大厅（<see cref="GameStateEnum.Bridge"/>）时清空上一局任务：<c>nowTask</c> 换空 + 发布中性值。
        ///
        /// <para>▍为什么挂在阶段广播上：任务的"起"是 <see cref="SetTask"/>（选图开新局），"止"就是回大厅
        /// —— 撤离结算后由场景里的 <c>BridgeRoleManager</c>（或 EndGame 判负分支）把阶段落成 <c>Bridge</c>，
        /// 本方法在那儿收摊。不这么做，上一局的 <c>nowTask</c>（难度 / 收集表 / 战备表 / <c>activeTask</c>）
        /// 会一直留在大厅，让"还有没有任务"的判断读到过期值
        /// （<c>TaskState.HasTask</c>、<c>SettingWnd</c> 里按 <c>nowTask.activeTask</c> 决定显示/隐藏任务卡）。</para>
        ///
        /// <para>▍与 <see cref="SyncTaskState"/> 同一套发布口径：复位后直接复用它发布中性值，不另写一份。</para>
        /// </summary>
        private void OnGameStateChange(GameStateEnum exit, GameStateEnum entry)
        {
            if (entry != GameStateEnum.Bridge) return;
            ResetTask();
        }

        /// <summary>
        /// 清空当前任务：<c>nowTask</c> 换成一个空任务，并把中性值发布给下层（见 <see cref="SyncTaskState"/>）。
        ///
        /// <para>▍⚠ 换实例是安全的：<c>TaskState.CollectProperty</c> 是**活引用**，而所有消费点
        /// （<c>OOPart</c> / <c>BattleManager.SubmitOOPart</c> / <c>Furniture_KeiSubmit</c>）都是**当次读取**
        /// <c>TaskState</c> 或 <c>nowTask</c>，没有谁把老字典存下来；换完立刻由 <c>SyncTaskState</c>
        /// 把 <c>TaskState.CollectProperty</c> 改指到新空表。</para>
        ///
        /// <para>▍倒计时读数 <c>TaskState.Countdown</c> 不在这里复位：它归"开始新一局"
        /// （见 <see cref="SetTask"/> 里的 <c>TaskState.Countdown = 16</c>）。
        /// 这里只让 <c>HasTask=false</c>，把一局内的逻辑（撤离点 <c>MedivacController</c> 等）关掉 ——
        /// 与"还没选图"时的中性态完全一致。</para>
        /// </summary>
        private void ResetTask()
        {
            nowTask = new ();
            _matchSeed = 0;   // 回大厅：本局种子一并复位（下一局由 SetTask 写入）
            SyncTaskState();
        }

        public int AreaCount,TaskCount;

        private Dictionary<MissionEnum, MissionData_SO> Missions;
        public Dictionary<EnemyVarietyType, CampData_SO> Camps;
        public Dictionary<string, MapData_SO> MapData;

        /// <summary>附加因素目录（键 = 枚举，与 <see cref="Camps"/> 同一套"枚举 → SO"口径）。</summary>
        public Dictionary<AdditionalFactorType, AdditionalFactorData_SO> Factors;

        [SerializeField]
        private string[] codeA, codeB;
        private List<string> residualCodeA, residualCodeB;

        // 势力图标已搬到 OccupierData_SO 的名册（名字 + 图标同一处）⇒ 本类的 OccupierIcon 字典与
        // GetOccupierIcon 一并删除，别在这里再开第二条取图标的路径（名册见 OccupierState.GetIcon）。

        public string MapId => nowTask.mapCfg.AreaName;

        public EnemyVarietyType EnemyVarietyType => nowTask.taskCfg.enemyVarietyType;


        //[SerializeField]
        //private DisplayDic<string,KVP<Sprite,Sprite>> MapIcon;



        public TaskCfg[,] TaskCfgs;

        /// <summary>整张任务表重建完成（跨时间窗口，见 <see cref="CreatAllTask"/>）。
        /// <para>▍选图界面订阅它：外层图标与内层标记必须**同时**重画，否则换表后两边各显示各的。</para></summary>
        public event System.Action OnTaskTableRefreshed;

        public SelectTaskData nowTask { get;private set; }


        private System.Random TaskRandom { get; set; }

        /// <summary>正常刷新窗口：30 分钟（与"任务表每半小时换一批"的既有语义一致）。</summary>
        private const long BucketNormalSeconds = 1800;
        /// <summary>调试窗口：2 分钟（单机测试任务表刷新用，由 <see cref="useShortWindowForTest"/> 切换）。</summary>
        private const long BucketShortSeconds = 120;

        [InspectorName("单机调试：用 2 分钟窗口刷新任务表")]
        [SerializeField] private bool useShortWindowForTest;

        /// <summary>已应用过的窗口 id；<c>long.MinValue</c> = 尚未初始化（<see cref="Init"/> 会先定一次）。</summary>
        private long _lastBucket = long.MinValue;

        /// <summary>是否有"待执行"的刷新（跨桶时置位；只在舰桥真正执行）。</summary>
        private bool _pendingRefresh;

        /// <summary>本局权威随机种子（由 <see cref="SetTask"/> 写入；0 = 未指定）。发布到 <c>TaskState.Seed</c>。</summary>
        private int _matchSeed;

        /// <summary>
        /// 当前窗口 id：UTC 时间戳按窗口长度向下取整。
        /// <para>▍为什么用 UTC 而不是 <c>DateTime.Now</c>：后者是**本地时区**，跨时区必崩；
        /// 且桶 id 是连续整数，天然没有旧公式（<c>Month*100+Day+Hour*100+…</c>）的非单射碰撞问题。</para>
        /// </summary>
        private long CurrentBucket()
            => System.DateTimeOffset.UtcNow.ToUnixTimeSeconds() / (useShortWindowForTest ? BucketShortSeconds : BucketNormalSeconds);

        internal static Dictionary<string, int> DefaultBattleData = new() {
            ["击杀敌人"] = 0,
            ["开火次数"] = 0,
            ["命中次数"] = 0,
            ["死亡次数"] = 0,
            ["救援次数"] = 0,
        
            ["使用补给次数"] = 0,
            ["呼叫战备次数"] = 0,
            ["采集欧帕兹数量"] = 0,
        };



        /// <summary>
        /// 本机当前任务的**主任务类型枚举值**（<c>-1</c> = 没选任务 / 未就绪；**不抛异常**）。
        /// <para>▍为什么要这个属性：<c>taskCfg.main</c> 在没选任务时是 <c>default</c>（= 第 0 个枚举，是个**合法值**）
        /// ⇒ 直接取会把"还没选任务"误报成一个真任务（开房时广播里就会带上错的枚举）。
        /// 保护只写一份，调用点一律判 <c>&lt; 0</c>。</para>
        /// <para>▍用途：开房 / 确认任务时随广播下发（<c>LanRoomInfo.TaskMain</c>），
        /// 房间列表据此**精确**取任务类型图标与颜色。</para>
        /// </summary>
        public int NowTaskMain
        {
            get
            {
                var task = nowTask;
                if (task == null || !task.activeTask) return -1;
                return (int)task.taskCfg.main;
            }
        }

        /// <summary>
        /// 按**主任务枚举**精确取配置（房间列表走这条：广播里的 <c>LanRoomInfo.TaskMain</c> 是两端一致的整数）。
        /// 取不到（目录未就绪 / 枚举对不上）⇒ null，**不抛异常**。
        /// </summary>
        public MissionMainData_SO FindMainMission(MissionEnum main)
        {
            var catalog = MissionData_SO.Catalog;
            if (catalog == null) return null;

            MissionData_SO so;
            return catalog.TryGetValue(main, out so) ? so as MissionMainData_SO : null;
        }

        public void Init()
        {
            Awake();
            GlobalEventBus.OnGameStateChange += OnGameStateChange;//回大厅（Bridge）清空上一局任务（与 UnInit 的退订成对）
            Missions = Enumerable.ToDictionary(ResSvc.Instance.LoadObjects<MissionData_SO>("GameData/Mission"),item => item.type);
            MissionData_SO.Catalog = Missions;//数据自持：玩法层的 TaskCfg 从这里读（见 MissionData_SO.Catalog）
            Camps = Enumerable.ToDictionary(ResSvc.Instance.LoadObjects<CampData_SO>("GameData/Camp"),item => item.enemyVarietyType);
            Factors = Enumerable.ToDictionary(ResSvc.Instance.LoadObjects<AdditionalFactorData_SO>("GameData/AdditionalFactor"), item => item.type);
            MapData = Enumerable.ToDictionary(ResSvc.Instance.LoadObjects<MapData_SO>("GameData/Map"), item => item.name.Substring(3));
            TaskCfgs = new TaskCfg[AreaCount,TaskCount];

            // ⚠ 确定性排查用：把"任务表行下标 → 地图"的顺序打出来。
            //   两端这行顺序不同 ⇒ 同一时间窗口也会生成**完全不同的任务表**（原因见 OrderedMaps 注释）。
            Debug.Log($"[TaskManager] 任务表行下标→地图（按 mapId 排序）：" +
                      $"{string.Join(", ", OrderedMaps().Select(m => m.name.Substring(3)))}");

            ResetTask();
            _lastBucket = CurrentBucket();   // 先定桶，避免首帧 Update 因"桶变化"多刷一次
            CreatAllTask(_lastBucket);
            if (GameRoot.Instance.IsLocal)
            {
                SetTaskByIndex("Millennium", 0, DifficultyEnum.Insane, new int[4], 2);

            }

        }

        public void UnInit()
        {
            GlobalEventBus.OnGameStateChange -= OnGameStateChange;//与 Init 的订阅成对
        }

        /// <summary>
        /// 窗口刷新（2026-10-06 改造）：**桶变化检测** + **只在舰桥真正重建任务表**。
        ///
        /// <para>▍为什么不用原来的 <c>Minute == 0 || Minute == 30</c>：那是"只在整点/半点的某一分钟内"才触发
        /// ⇒ 笔记本休眠（13:29 睡到 13:41）、长卡顿跨过整点，都会**永远不刷新**（一直停在旧桶）。</para>
        ///
        /// <para>▍为什么只在舰桥执行：战斗中重建 <c>TaskCfgs</c> 对本局**无害**（<c>nowTask.taskCfg</c> 是引用拷贝，
        /// 重建只替换数组元素、不改旧对象），但会让大厅任务列表在玩家眼皮底下跳变 ⇒ 挪到舰桥。</para>
        ///
        /// <para>▍为什么"跨桶就自愈"是联机成立的关键：30 分钟窗口下"启动时算出的桶"与"最近一次整点/半点
        /// 算出的桶"**必然相等** ⇒ 两端只要都在运行就会收敛到同一张任务表。</para>
        /// </summary>
        void Update()
        {
            long bucket = CurrentBucket();
            if (bucket != _lastBucket)
            {
                _lastBucket = bucket;
                _pendingRefresh = true;
            }

            if (!_pendingRefresh) return;
            // ★ 刷新门（2026-10-06 放宽）：**只要不在战斗中**就允许换表。
            //   · 为什么放宽到 Ready/Armament（原先只允许 Bridge）：跨桶后两端的表要尽快对齐，
            //     否则会出现"房主已选完任务、成员的表还停在旧桶"这种别扭状态；
            //   · **为什么"已确认的本局"不会因此改变**：`TaskCfg` 是 **struct**，`SetTask` 已把它
            //     **值拷贝**进 `nowTask`（连当时的 extra/nestCount 数组实例一起）⇒ 换表只换 `TaskCfgs` 这个数组；
            //     战斗与 UI 读的都是 `nowTask`，只有"选图界面"读 `TaskCfgs`（它本就该显示最新表）。
            if (GameRoot.GameState == GameStateEnum.Game) return;   // 战斗中不换表（回大厅/舰桥补刷）

            _pendingRefresh = false;
            CreatAllTask(bucket);
        }

        /// <summary>
        /// ��ʼ��������������
        /// </summary>
        private void CreatAllTask(long bucket)
        {
            //TaskRandom = new(now.Month*100+now.Day+now.Hour*100+(now.Minute/30*30));//半小时刷新一次
            // ⚠ 桶由调用方传入（不再自己取 DateTime.Now）：保证"刷新判定"与"生成内容"用的是同一个桶
            TaskRandom = new System.Random(unchecked((int)bucket));
            residualCodeA = new(codeA);
            residualCodeB = new(codeB);
            var values = OrderedMaps();   // ⚠ 必须排序：见 OrderedMaps 的注释（否则两端行下标对不上）
            for (int i = 0; i < AreaCount; ++i)
            {
   
                if (values[i].mapItemInfos.Length == 0) continue;
                for (int u = 0; u < Mathf.Min(TaskCount, values[i].mapItemInfos.Length); ++u)
                {
                    var enemyType = values[i].mapItemInfos[u].enemyVarietyType;
                    var camp = Camps[enemyType];
                    var mainTypes = camp.mainTypes;
                    var extraTypes = camp.extraTypes;
                    var nestTypes = camp.nestTypes;

                    var mainType = mainTypes.RandomTake(TaskRandom);
                    var missionCfg = (MissionMainData_SO)Missions[mainType];
                    var pointFactors = TakeFactors(values[i].mapItemInfos[u]);
                    bool forbidden = IsMainForbiddenByFactors(mainType, pointFactors);

                    TaskCfgs[i, u] = new() {
                        // 区域的主任务在附加因素的禁止名单内 ⇒ 该任务点直接禁用（玩家选不了）
                        enable = !forbidden,
                        name = RandomName(),
                        seed = TaskRandom.Range(0, 114514),
                        scale = TaskRandom.Range(0, 1f),
                        main = mainType,
                        extra = CreatExtra(extraTypes, missionCfg.sizeType switch {
                            SizeType.Small => 2,
                            SizeType.Medium => 3,
                            SizeType.Large => 5,
                            _ => 0
                        }),
                        nestCount = missionCfg.sizeType switch {
                            SizeType.Small => new int[3] { 4, 0, 0 },
                            SizeType.Medium => new int[3] { 3, 1, 0 },
                            SizeType.Large => new int[3] { 2, 2, 1 },
                            _ => new int[3] { 0, 0, 0 },
                        },
                        terrainType = values[i].mapItemInfos[u].terrainType,
                        enemyVarietyType = values[i].mapItemInfos[u].enemyVarietyType,
                        // 任务点自带的固定因素先占位；本图的随机派发（AssignFactors）在其上继续追加
                        additionalFactors = pointFactors,
                    };
                }

                AssignFactors(values[i], i);
            }
            OnTaskTableRefreshed?.Invoke();   // 表换完了：UI 侧要把「外层图标 + 内层标记」一起重画

            MissionEnum[] CreatExtra(MissionEnum[] arr,int count)
            {
                MissionEnum[] re = new MissionEnum[count];
                for(int i = 0; i < re.Length; ++i)
                {
                    re[i] = arr.RandomTake(TaskRandom);
                }
                return re;
            }

            // 任务点的附加因素是图资产里写死的，不掷随机 ⇒ 消费 TaskRandom 的次数不变，两端任务表照旧复现。
            AdditionalFactorType[] TakeFactors(MapData_SO.MapItemInfo point)
            {
                var list = point.additionalFactors;
                if (list == null || list.Count == 0) return new AdditionalFactorType[0];

                int n = Mathf.Min(list.Count, MaxFactorsPerPoint);
                if (list.Count > MaxFactorsPerPoint)
                {
                    Debug.LogWarning($"[TaskManager] {point.name} 配了 {list.Count} 个附加因素，" +
                                     $"超过每点上限 {MaxFactorsPerPoint} ⇒ 只取前 {n} 个");
                }

                var re = new AdditionalFactorType[n];
                for (int k = 0; k < n; ++k) re[k] = list[k];
                return re;
            }
        }

        /// <summary>该任务点挂的附加因素中，是否有任一份把 <paramref name="main"/> 列进禁止名单。</summary>
        private bool IsMainForbiddenByFactors(MissionEnum main, AdditionalFactorType[] factors)
        {
            if (factors == null) return false;
            for (int k = 0; k < factors.Length; ++k)
            {
                var cfg = FindFactor(factors[k]);
                if (cfg != null && cfg.IsMainForbidden(main)) return true;
            }
            return false;
        }

        /// <summary>一个任务点最多挂几个附加因素 —— 必须与选图标记的图标槽位数对齐
        /// （<c>MapTaskButton.prefab</c> 的 <c>Layout</c>：槽 0 是任务图标，槽 1~3 才是附加因素）。
        /// <para>▍任务点自带 + 本图随机派发**合计**受此上限约束。</para></summary>
        private const int MaxFactorsPerPoint = 3;

        /// <summary>
        /// 把一张图的附加因素**轮转发牌**到本图已启用的任务点上（<c>TaskCfg.additionalFactors</c>）。
        ///
        /// <para>▍叠加口径：任务点自带的（<c>MapItemInfo.additionalFactors</c>）已先写进
        /// <c>TaskCfg</c>，这里只在其上追加，且跳过"已满 <see cref="MaxFactorsPerPoint"/> 个"或
        /// "已经有同一个枚举"的点 ⇒ 不会超出图标槽位、同一点也不出现重复阵营。</para>
        ///
        /// <para>▍规则：按 <c>additionalFactors</c> 的条目顺序逐个派，游标 a→b→c→d→a→b…
        /// ⇒ 各点的数量最多差 1，不会出现"某点堆满、另一个点空着"。</para>
        ///
        /// <para>▍为什么用 <c>TaskRandom</c>：整张任务表靠「窗口 id」在各端复现，附加因素的派发
        /// 必须跟同一个随机序列走，否则两端同一任务点的阵营不一致。⚠ 因此**只能在
        /// <see cref="CreatAllTask"/> 里、任务点字段全部写完之后调用**（改随机消费次数会换掉整张表）。</para>
        /// </summary>
        private void AssignFactors(MapData_SO map, int row)
        {
            var factors = map.additionalFactors;
            if (factors == null || factors.Count == 0) return;

            int capacity = Mathf.Min(TaskCount, map.mapItemInfos.Length);
            var points = new List<int>();
            for (int u = 0; u < capacity; ++u)
            {
                if (TaskCfgs[row, u].enable) points.Add(u);   // 禁用的点玩家选不了，派上去等于白丢
            }
            if (points.Count == 0) return;

            bool HasRoom()
            {
                for (int i = 0; i < points.Count; ++i)
                {
                    if (TaskCfgs[row, points[i]].additionalFactors.Length < MaxFactorsPerPoint) return true;
                }
                return false;
            }

            // 发牌起点随机（只掷一次，两端同流复现）：换窗口时"哪个点吃第一条"会变，别总从 0 号点开始
            int cursor = TaskRandom.Range(0, points.Count);

            for (int i = 0; i < factors.Count; ++i)
            {
                var type = factors[i];

                // 从游标往后找第一个"还能放"的点：没到上限、且这个点还没有同一个枚举
                int slot = -1;
                for (int step = 0; step < points.Count; ++step)
                {
                    int idx = (cursor + step) % points.Count;
                    var list = TaskCfgs[row, points[idx]].additionalFactors;
                    if (list.Length >= MaxFactorsPerPoint) continue;
                    if (System.Array.IndexOf(list, type) >= 0) continue;
                    slot = idx;
                    break;
                }

                if (slot < 0)
                {
                    // 还有空位，只是这个枚举在所有空位点上都已存在 ⇒ 跳过这一条，继续尝试后面的枚举
                    if (HasRoom()) continue;

                    Debug.LogWarning($"[TaskManager] {map.name} 的附加因素放不下：{factors.Count} 条 × 每点上限 " +
                                     $"{MaxFactorsPerPoint} 个（可用任务点 {points.Count} 个）⇒ 第 {i} 条起被丢弃");
                    break;
                }

                int point = points[slot];
                var cfg = TaskCfgs[row, point];   // struct ⇒ 取出来拼好再写回，别指望改副本生效
                int n = cfg.additionalFactors.Length;
                var merged = new AdditionalFactorType[n + 1];
                System.Array.Copy(cfg.additionalFactors, merged, n);
                merged[n] = type;
                cfg.additionalFactors = merged;
                TaskCfgs[row, point] = cfg;

                cursor = (slot + 1) % points.Count;   // 下一个因素从下一个点起 ⇒ 轮转，永远先铺数量最少的点
            }
        }

        /// <summary>按枚举取附加因素配置（UI / 后续生成逻辑的唯一入口）；目录里没配 ⇒ null。</summary>
        public AdditionalFactorData_SO FindFactor(AdditionalFactorType type)
        {
            AdditionalFactorData_SO cfg;
            return Factors != null && Factors.TryGetValue(type, out cfg) ? cfg : null;
        }


        /// <summary>
        /// 【确定性】按 <c>mapId</c> 排序后的地图列表 —— **`TaskCfgs` 的行下标就是它**。
        ///
        /// <para>▍⚠⚠ 为什么必须排序（2026-10-06 实测踩到）：`MapData` 来自
        /// <c>ResSvc.LoadObjects</c> = <c>Resources.LoadAll</c>（`ResSvc.cs:190`，**没有排序**），
        /// 其枚举顺序在 **编辑器 ↔ 打包版之间、以及不同构建/机器之间并不保证一致**。
        /// 而 `CreatAllTask` 里每个区域消费 `TaskRandom` 的次数取决于
        /// <c>Mathf.Min(TaskCount, mapItemInfos.Length)</c> ⇒ **顺序一变，整张表的随机序列分配全部错位**
        /// —— 即使在**同一个 30 分钟窗口**内，两端也会生成完全不同的任务表
        /// （表现为"同一个 `TaskIndex` 指向不同任务"，且静默）。
        /// 排序之后，`TaskCfgs` 只由「窗口 id + 地图集合 + Camp/Mission 资产」决定。</para>
        /// </summary>
        public List<MapData_SO> OrderedMaps()
        {
            if (MapData == null) return new List<MapData_SO>();
            return MapData.OrderBy(kv => kv.Key, System.StringComparer.Ordinal)
                          .Select(kv => kv.Value)
                          .ToList();
        }

        /// <summary>
        /// <c>TaskCfgs</c> 行下标 ↔ <c>mapId</c> 的**唯一权威换算**（与 <see cref="OrderedMaps"/> 同序）。
        /// <para>▍凡是"由 mapId 反查行下标"的地方都必须走它（`SetTaskByIndex`），
        /// 否则会出现"生成用一套顺序、查表用另一套"，正是上面那种静默错位。</para>
        /// </summary>
        public int MapIndex(string mapId)
        {
            if (MapData == null || string.IsNullOrEmpty(mapId)) return -1;
            var keys = MapData.Keys.OrderBy(k => k, System.StringComparer.Ordinal).ToList();
            return keys.IndexOf(mapId);
        }

        // ==================== 本局配置的"内容"上网（联机） ====================

        /// <summary>
        /// 【房主侧】把已确认的任务配置打成可上网的 DTO（随 <c>TaskConfirmNtf.Cfg</c> 下发）。
        /// <para>▍唯一来源 = `nowTask.taskCfg`（刚 SetTask 过的那一份），不重算、不查表。</para>
        /// </summary>
        public static TaskCfgDto ToDto(in TaskCfg c) => new TaskCfgDto
        {
            Main = (int)c.main,
            Extra = c.extra != null ? c.extra.Select(e => (int)e).ToArray() : new int[0],
            NestCount = c.nestCount != null ? (int[])c.nestCount.Clone() : new int[3],
            Seed = c.seed,
            Scale = c.scale,
            Terrain = (int)c.terrainType,
            EnemyVariety = (int)c.enemyVarietyType,
            Enable = c.enable,
            Name = c.name,
            AdditionalFactors = c.additionalFactors != null ? c.additionalFactors.Select(e => (int)e).ToArray() : new int[0],
        };

        /// <summary>【成员侧】把房主下发的 DTO 还原成 <see cref="TaskCfg"/>
        /// （⚠ 仅当 <c>dto.Main &gt;= 0</c> 时调用，见 <see cref="SetTask"/>）。</summary>
        public static TaskCfg FromDto(TaskCfgDto dto) => new TaskCfg
        {
            main = (MissionEnum)dto.Main,
            extra = dto.Extra != null ? dto.Extra.Select(e => (MissionEnum)e).ToArray() : new MissionEnum[0],
            nestCount = dto.NestCount != null ? (int[])dto.NestCount.Clone() : new int[3],
            seed = dto.Seed,
            scale = dto.Scale,
            terrainType = (TerrainType)dto.Terrain,
            enemyVarietyType = (EnemyVarietyType)dto.EnemyVariety,
            enable = dto.Enable,
            name = dto.Name,
            additionalFactors = dto.AdditionalFactors != null
                ? dto.AdditionalFactors.Select(e => (AdditionalFactorType)e).ToArray()
                : new AdditionalFactorType[0],
        };

        private string RandomName()//不会重复出现
        {
            if (residualCodeA.Count==0 || residualCodeB.Count==0)
            {
                residualCodeA = new(codeA);
                residualCodeB = new(codeB);
            }
            return TaskRandom.RandomTake(residualCodeA, true) + TaskRandom.RandomTake(residualCodeB,true);
        }

        public float FinalDiffScale()
        {
            float re= DiffScale(nowTask.difficulty);
            for(int i = 0; i < 4; ++i)
            {
                re += ExtraDiffScale(nowTask.difficulty)* nowTask.ExtraDifficulty[i];
            }
            return re;
        }

        public float DiffScale(DifficultyEnum value)
        {
            return value switch {
                DifficultyEnum.Normal => 0.4f,
                DifficultyEnum.Hard => 0.6f,
                DifficultyEnum.VeryHard => 0.8f,
                DifficultyEnum.HardCode => 1f,
                DifficultyEnum.Extreme => 1.5f,
                DifficultyEnum.Insane => 2f,
                DifficultyEnum.Torment => 2.5f,
                DifficultyEnum.Lunatic => 3f,
                _ => 0
            };
        }

        public float ExtraDiffScale(DifficultyEnum value)
        {
            switch (value)
            {
                case DifficultyEnum.Normal:
                    return 0.05f;
                case DifficultyEnum.Hard:
                    return 0.06f;
                case DifficultyEnum.VeryHard:
                    return 0.07f;
                case DifficultyEnum.HardCode:
                    return 0.08f;
                case DifficultyEnum.Extreme:
                    return 0.1f;
                case DifficultyEnum.Insane:
                    return 0.15f;
                case DifficultyEnum.Torment:
                    return 0.2f;
                case DifficultyEnum.Lunatic:
                    return 0.25f;
                default:
                    return 1f;
            }
        }

        /// <summary>
        /// 【唯一构建入口】按**任务内容**建本局任务（联机/单机都走它，"内容从哪来"由调用方决定）。
        /// <para>▍为什么以内容为准：任务表 <c>TaskCfgs</c> 是各端本地按时间窗口生成的，同一个下标跨窗口会指向
        /// 另一个任务；联机时房主直接下发内容（<c>TaskConfirmNtf.Cfg</c>），成员不再查表。</para>
        /// </summary>
        /// <param name="cfg">本局任务配置（已确定的那一份；<c>TaskCfg</c> 只有 9 个字段，内容即全部）</param>
        /// <param name="mapId">地图名（要加载的场景 + 雾色/天空/产品表都取自它）</param>
        /// <param name="seed">本局**权威随机种子**（房主决定；0 = 未指定 ⇒ 回落到该任务自己的 <c>cfg.seed</c>）。</param>
        /// <param name="mapPoint">本局任务点在 <c>MapData_SO.mapItemInfos</c> 里的下标（结算时给势力加控制度用；
        /// -1 = 未知。联机由房主随 <c>TaskConfirmNtf.MapPoint</c> 下发，成员不查本地表）。</param>
        public void SetTask(TaskCfg cfg, string mapId, DifficultyEnum difficulty, int[] extraDiff, int playMode, int seed = 0, int mapPoint = -1)
        {
            if (MapData == null || string.IsNullOrEmpty(mapId) || !MapData.ContainsKey(mapId))
            {
                Debug.LogError($"[TaskManager] SetTask 失败：本地没有地图 {mapId}");
                return;
            }

            var mapData = MapData[mapId];
            var task = nowTask;
            task.taskCfg = cfg;   // ★ 内容即全部（TaskCfg 只有 9 个字段）⇒ 之后所有派生都从这里出发
            // 结算要用"本局打的是哪张图的哪个任务点"（势力控制度增量按点记）——下标不在 TaskCfg 里，
            // 只能由调用方给：单机/房主取自本地表下标，成员取房主下发的 ntf.MapPoint
            task.mapId = mapId;
            task.mapPoint = mapPoint;

            // 本局权威种子：优先用调用方给的（联机由房主随开局广播下发）；未指定则回落到该任务自己的种子。
            // ⚠ 归一到非 0：TaskCfg.seed 由 TaskRandom.Range(0,114514) 生成、理论可为 0，
            //   而 0 在本项目里是"未指定"的中性值（见 TaskState.Seed / TeamManager.SetSeed）。
            _matchSeed = seed != 0 ? seed : (task.taskCfg.seed != 0 ? task.taskCfg.seed : 1);
            task.campData = Camps[task.taskCfg.enemyVarietyType];
            task.mapCfg = mapData;
            // 地图雾色注入氛围桥：昼夜模块从桥上取雾色本色，避免昼夜系统跨层直引地图数据
            WeatherAtmosphereController.FogColorGradient = mapData.fogColor;
            // 地图可选覆盖天空盒的天空/赤道色（未勾选则注入 null → 昼夜模块沿用场景 Day-Night-Manager 上的渐变）
            bool overSkyColor = mapData.skyColor != null && mapData.equatorColor != null;
            WeatherAtmosphereController.SkyColorGradient = overSkyColor ? mapData.skyColor : null;
            WeatherAtmosphereController.EquatorColorGradient = overSkyColor ? mapData.equatorColor : null;
            //Debug.LogError("选择的敌人类�? + mapData.enemyVarietyType+" 名称" + task.campData.name);


            task.collectProperty.Clear();
            task.main = new TaskItem((MissionMainData_SO)Missions[task.taskCfg.main], task.taskCfg.scale);
            task.evacuate = new TaskItem(Missions[task.MainCfg.evacuateType]);

            task.extras = task.taskCfg.extra.Select(item => new TaskItem(Missions[item])).ToArray();
            task.nests = task.taskCfg.nestCount.Select((count, index) =>
                Enumerable.Repeat(0, count)
                .Select(_ => new TaskItem(Missions[task.campData.nestTypes[index]])).ToArray()
            ).ToArray();

            var subTypes = (Missions[task.taskCfg.main] as MissionMainData_SO).subType;
            if (subTypes != null) task.subs = subTypes.Select(item => new TaskItem(Missions[item])).ToArray();
            else task.subs = new TaskItem[0];
            //task.RequiredAD = new() {10,11,16,17};
            task.RequiredAD = new() { Constants.SupplyId,Constants.HealBag,Constants.SOSId, Constants.IlluminatorId, Constants.LampTowerId };
            task.RequiredAD.AddRange(task.MainCfg.RequiredAD.Select(item => item.ID));
            task.RequiredAD.AddRange(task.taskCfg.extra.SelectMany(item => Missions[item].RequiredAD).Select(item => item.ID));
            if (subTypes != null) task.RequiredAD.AddRange(subTypes.SelectMany(item => Missions[item].RequiredAD).Select(item => item.ID));

            task.RequiredAD = task.RequiredAD.Distinct().ToList();

            // ⚠ 角色默认战备（RoleData_SO.DefaultAirdropIDs）**不再**并进来：那是"每人一份"的数据，
            //   原先按本机存档角色追加 ⇒ 战备界面每一行、以及每个客户端显示的都是"本机角色的默认"，别人的行就错了
            //   （2026-10-07 两人实测）。现在 RequiredAD 只放**任务级**，谁用谁按角色补：界面按行取
            //   RequiredADOf(players[i].roleName)，战斗里取 RequiredADOf(自己角色)。

            task.difficulty = difficulty;
            System.Array.Copy(extraDiff, task.ExtraDifficulty, 4);


            task.PlayMode = playMode;
            task.SpecialtyPropertys = mapData.product;
            task.OtherPropertys = mapData.otherProduct;
            TaskState.Countdown = 16;//倒计时读数复位（运行时唯一存放处是 TaskState；原 task.Countdown 已不参与逻辑）
            task.activeTask = true;


            task.BattleData.Clear();
            for (int i =0;i<TeamManager.Instance.players.Count;++i)
            {
                task.BattleData.Add(new(DefaultBattleData));
            }
            Constants.TaskBorder = task.MapBorder;
            GameRoot.GameState = GameStateEnum.Ready;
            //倒计时读数走数据自持（2026-10-01 取代 nowTask.Countdown）
            WndManager.Instance.CreatCountDown(()=> TaskState.Countdown,CountDownTypeEnum.Blue,16);
            SyncTaskState();//发布给下层（数据自持）：难度 / 系数 / 敌人种类 / 收集表

            // 阶段已是 Ready 时上面那句赋值不会触发状态机（旧值==新值）⇒ 舰桥任务面板得靠这条事件重刷
            GlobalEventBus.TaskChanged();
        }

        /// <summary>
        /// 【单机 / 房主本地 UI】按**本地任务表的下标**取一份配置，再转调 <see cref="SetTask"/>。
        /// <para>▍只有本机自己选的这一路还认下标（`SelectMapWnd` / `Init` 自测）；联机下行一律走
        /// <see cref="SetTask"/> + 房主下发的内容，不查本地表。</para>
        /// </summary>
        public void SetTaskByIndex(string mapId, int taskIndex, DifficultyEnum difficulty, int[] extraDiff, int playMode, int seed = 0)
        {
            if (MapData == null || string.IsNullOrEmpty(mapId) || !MapData.ContainsKey(mapId))
            {
                Debug.LogError($"[TaskManager] SetTaskByIndex 失败：本地没有地图 {mapId}");
                return;
            }

            int mapIndex = MapIndex(mapId);   // ⚠ 必须与 CreatAllTask 同序（见 OrderedMaps 注释）
            if (mapIndex < 0 || mapIndex >= AreaCount || TaskCfgs == null
                || taskIndex < 0 || taskIndex >= TaskCount)
            {
                Debug.LogError($"[TaskManager] SetTaskByIndex 失败：任务下标越界（地图 {mapId} 下标 {taskIndex}，" +
                               $"mapIndex={mapIndex}）");
                return;
            }

            SetTask(TaskCfgs[mapIndex, taskIndex], mapId, difficulty, extraDiff, playMode, seed, taskIndex);
        }

        /// <summary>
        /// 某个角色（玩家）的"任务所需战备" = 任务级 `RequiredAD` + 该角色的 `DefaultAirdropIDs`（去重）。
        ///
        /// <para>▍为什么必须按角色算：角色默认战备是每人一份的，不能塞进任务级的 RequiredAD（见 SetTask 末尾说明）。
        /// 战备界面每个玩家那一行、以及战斗里"本机玩家"的可用战备表，都该走这里。</para>
        /// </summary>
        public List<int> RequiredADOf(string roleId)
        {
            var list = new List<int>(nowTask.RequiredAD ?? new List<int>());
            if (string.IsNullOrEmpty(roleId)) return list;

            var roles = ResSvc.Instance != null ? ResSvc.Instance.LoadObjects<RoleData_SO>("GameData/Role") : null;
            var cfg = roles != null ? roles.Find(r => r.ID == roleId) : null;
            if (cfg == null || cfg.DefaultAirdropIDs == null) return list;

            for (int i = 0; i < cfg.DefaultAirdropIDs.Length; ++i)
            {
                if (!list.Contains(cfg.DefaultAirdropIDs[i])) list.Add(cfg.DefaultAirdropIDs[i]);
            }
            return list;
        }

        /// <summary>
        /// 场景模式：从 CampaignCfg 补全 nowTask 的地图级数据（RequiredAD、campData、BattleData），
        /// 置 <see cref="SelectTaskData.SceneMode"/> 并发布 <c>TaskState</c>（让本局被视为"有任务"）。
        /// </summary>
        public void EnsureSceneData(CampaignCfg cfg)
        {
            var task = Instance.nowTask;
            task.SceneMode = true;//场景模式标记：让 SyncTaskState 把本局视为"有任务"（TaskState.HasTask = true）
            task.RequiredAD = new List<int>(cfg.useAirdrops);
            task.campData = Instance.Camps[cfg.enemy];
            task.SceneSizeType = cfg.sizeType;
            if (task.BattleData == null || task.BattleData.Count == 0)
            {
                task.BattleData = new();
                for (int i = 0; i < TeamManager.Instance.players.Count; ++i)
                    task.BattleData.Add(new(DefaultBattleData));
            }
            SyncTaskState();//发布给下层：HasTask / 敌人种类 / 难度 / 收集表
        }

        /// <summary>
        /// 把 <see cref="SelectTaskData.BattleData"/> 的行数补齐到"当前玩家数"（新行 = <see cref="DefaultBattleData"/> 的一份副本）。
        ///
        /// <para>▍为什么必须有：<c>BattleData</c> 只在 <see cref="SetTask"/> / <see cref="EnsureSceneData"/> 那一刻按
        /// <c>players.Count</c> 建，而 Ready/Armament 阶段**仍允许玩家入房**（<c>TeamNetBridge</c>：名单重建 ⇒
        /// <c>players</c> 变长、<c>BattleData</c> 不变）⇒ 局内任何按 <c>players</c> 下标写统计的地方都会越界。
        /// 实测（2026-10-13）：房主收成员 4053 命中上报 → 起源解析成盟友实例 → <c>PlayerIndex</c> 已是新下标 →
        /// <c>BattleData[1]</c> 抛 <c>ArgumentOutOfRangeException</c>，整条消息处理失败；结算窗口
        /// （<c>GameEndWnd</c>，按 <c>players.Count</c> 遍历）同样会崩。</para>
        ///
        /// <para>▍只增不减：多出来的尾行没有任何消费方（除了结算窗口按 <c>players.Count</c> 取），
        /// 而"数量对不上"本身才是崩的根源 ⇒ 不做裁剪。名单每次重建后调用一次（见 <c>TeamNetBridge.HandlePlayerList</c>）。</para>
        /// </summary>
        public void EnsureBattleDataSize()
        {
            var task = nowTask;
            if (task == null) return;

            if (task.BattleData == null) task.BattleData = new List<Dictionary<string, int>>();

            var team = TeamManager.Instance;
            int need = team != null && team.players != null ? team.players.Count : 0;
            while (task.BattleData.Count < need) task.BattleData.Add(new Dictionary<string, int>(DefaultBattleData));
        }

        // ⚠ `EnterTransition()` 已于 2026-10-01 删除（原实现 = `TaskState.Countdown = 16` + `GameRoot.GameState = Armament`）：
        //   · **切阶段** → 交给发布方 `MedivacController` 走事件 `GlobalEventBus.RequestGameState(GameStateEnum.Armament)`
        //     （⚠ 同日 `IFlowService` 与 `ServiceLocator.Flow` 已整体删除：`MissionEvacuate*` 各自的 1 处也改成同一事件）
        //   · **倒计时复位** → 归位到"开始新一局"的职责（本类 `SetTask()`），不再由"结束一局"兼任
        //   ⇒ 于是不需要专属事件；`OnGameStateChange` 广播直到 2026-10-02 才被本类订阅 ——
        //     只用于「回到大厅（Bridge）时清空上一局任务」（见 ResetTask()），与本段流程无关。
        //   ⚠ 前提（已与用户确认）：`MedivacController` **一局只会走到该分支一次**。
        /*

        public void GetMainTaskInfo(MainTaskEnum type,out Sprite sprite,out Color color)
        {
            var item=MainTask.Get(type);
            sprite = item.sprite;
            color = item.color;
        }
    
        public void GetExtraTaskInfo(ExtraTaskEnum type)
        {
            return ExtraTask.Get(type);
        }
        */

        // 势力图标：见 OccupierState.GetIcon（读 OccupierData_SO 的名册），本类不再持有字典





    }
    }
