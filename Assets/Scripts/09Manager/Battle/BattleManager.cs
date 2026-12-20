using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using FPSGame.Core;
using FPSGame.MapUtils;
using FPSGame.Game;
using FPSGame.GameContract;
using PEMaths;
using UnityEngine;
using FPSGame.Utils;
using FPSGame.Data;
using FPSGame.Rendering;
using FPSGame.Gameplay;
using FPSGame.Net;

namespace FPSGame.Managers
{


    /// <summary>
    /// 战斗总控：单位查询、波次与天气调度、团灭判负与初始化。
    /// </summary>
    [AddComponentMenu("管理/战斗总控")]
    public class BattleManager : Singleton<BattleManager>, IBattleService, FPSGame.Game.IUnitQuerySink
    {
        // 契约成员里"字段 / 静态方法 / 子管理器字段"无法隐式实现接口 ⇒ 显式转发（见 IBattleService.cs）

        /// <summary>契约：服务已就位（本类被加载即 true）—— 等价于老的 `BattleManager.Instance != null`。</summary>
        bool IBattleService.IsPresent => true;
        int IBattleService.WaveCount => WaveCont.WaveCount;

        /// <summary>事件处理：暴露全图所有未结束任务（原 <c>IBattleService.RevealAllMissions</c>，2026-10-01 事件化）。</summary>
        private void HandleRevealAllMissions() => MissionCont.RevealAll();

        public bool IsStartBattle;
        public bool IsNormal;

        public ActorsManager ACCont;
        public AirdropController ADCont;
        public BattleRoleManager BRCont;
        public WaveManager WaveCont;
        public MissionController MissionCont;
        public RegionController RegionCont;
        public PatrolContriller PatrolCont;
        public PathRequestManager RequestManager;
        public WeatherSystem WeatherCont;

        /// <summary>本局"结束"是否已经请求过。
        /// <para>▍联机：房主广播(4064)与本地触发（团灭/撤离）可能并存 ⇒ 不加门会排两个定时器（两次加载场景）。
        /// 本类由 <see cref="Creat"/> 每局新建 ⇒ 不需要额外复位。</para></summary>
        private bool _gameOverRequested;

        private UnitQueryGrid unitQueryGrid;
        private MapRoot mapRoot;

        private static readonly Queue<Action> _initQueue = new();
        public static void EnqueueInit(Action action) => _initQueue.Enqueue(action);

        public System.Random BattleRandom { get;private set; }

        /// <summary>本局天气（开局随机抽取）</summary>
        public WeatherType Weather { get; private set; }

        /// <summary>
        /// 本局随机种子：**优先用权威种子**（联机由房主随开局广播下发，见 <c>TaskState.Seed</c>），
        /// 未指定（0）时回落到该任务自己的 <c>taskCfg.seed</c>（单机 / 旧版房主行为不变）。
        /// </summary>
        private int ResolveBattleSeed()
        {
            int seed = TaskState.Seed;
            return seed != 0 ? seed : TaskManager.Instance.nowTask.taskCfg.seed;
        }

        /// <summary>
        /// 天气抽取用的随机源：按**权威种子**派生一条独立流。
        /// <para>⚠ 不能用全局 <see cref="BattleRandom"/>：那条流在开局被任务点/兴趣点生成等系统共同推进，
        /// 两端推到的位置不同（同 <c>WaveManager.InitWaveUnits</c> 那个坑）⇒ 同一颗种子也会抽出不同天气
        /// （2026-10-10 用户实测"一边晴一边雨"）。
        /// 单机（<c>TaskState.Seed == 0</c>）保持原行为（沿用全局流，天气每局不同）。</para>
        /// </summary>
        private System.Random ResolveWeatherRandom()
        {
            int seed = TaskState.Seed;
            return seed != 0 ? SeedUtil.NewStream(seed, SeedStream.Weather) : BattleRandom;
        }



        /// <summary>本局选择的全队强化类型（null 表示未选择）</summary>
        private BoosterType[] _activeTeamEnhance;

        /// <summary>团灭判负的宽限时间（秒）。需大于治疗包部署时间，避免最后一次增援还在下落时误判</summary>
        private const float WipeFailGrace = 15f;

        /// <summary>增援战备（HealBag），初始化后缓存，避免判定时反复遍历</summary>
        private AirdropData _reinforceAd;

        /// <summary>是否已挂起判负计时器（防重复触发）</summary>
        private bool _wipeCheckPending;

        /// <summary>团灭判负倒计时计时器，用于中止倒计时</summary>
        private LogicTimer _wipeTimer;

        /// <summary>最近一次昼夜状态（true=白天）；null 表示本局还没收到过昼夜事件</summary>
        private bool? _dayIsNoon;

        /// <summary>是否已按"夜晚"给照明战备加过授权（授权是计数制，用于避免重复加减）</summary>
        private bool _nightAuthorized;

        #region 初始化

        public static void Creat(bool isNormal)
        {
            var manager = new GameObject("BattleManager").AddComponent<BattleManager>();
            manager.IsNormal = isNormal;
            if (isNormal)
            {
                manager.StartCoroutine(manager.Init());
            }
            else
            {
                manager.StartCoroutine(manager.InitSpecial());
            }

        }

        private IEnumerator InitSpecial()
        {
            Transform transMapRoot = GameObject.FindGameObjectWithTag("MapRoot").transform;
            TaskManager.Instance.EnsureSceneData(transMapRoot.GetComponent<CampaignCfg>());
            mapRoot = transMapRoot.GetComponent<MapRoot>();
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();

            BattleRandom = new(ResolveBattleSeed());
            BattleState.BattleRandom = BattleRandom;//数据自持同步点（见 BattleState.cs）
            ApplyTeamEnhance();
            TerrainUtils.Main = mapRoot.terrain;
            mapRoot.Init(false);
            BattleState.MarkTerrainReady();
            EnsureQueryGrid();   // ⚠ 必须早于任务实体创建（见 EnsureQueryGrid 注释）
        
            ACCont = new GameObject("ActorsManager").AddComponent<ActorsManager>();
            ACCont.transform.SetParent(transform);

            MissionCont = new GameObject("MissionController").AddComponent<MissionController>();
            MissionCont.Init(MissionInitMode.FindFromScene);
            MissionCont.transform.SetParent(transform);
            NetSyncLog.LoadLog("初始化",$"开始任务");
            yield return MissionCont.WaitForInitialization();
            NetSyncLog.LoadLog("初始化", $"任务耗时: {sw.ElapsedMilliseconds} ms");

            sw.Restart();

            ADCont = new GameObject("AirdropController").AddComponent<AirdropController>();
            ADCont.Init();
            CacheReinforceAd();
            ADCont.transform.SetParent(transform);
            // 战备控制器就绪，补发一次初始昼夜授权（开局即夜晚时夜间照明战备才能解锁）
            ApplyInitDaySwitch();
            BRCont = new GameObject("BattleRoleCont").AddComponent<BattleRoleManager>();
            BRCont.transform.SetParent(transform);
            WaveCont = new GameObject("WaveCont").AddComponent<WaveManager>();
            WaveCont.transform.SetParent(transform);
            PatrolCont = new GameObject("PatrolCont").AddComponent<PatrolContriller>();
            PatrolCont.transform.SetParent(transform);
            //WndManager.Instance.CreatNotice("Yuuka", "MissionStart");
            RequestManager = new GameObject("RequestManager").AddComponent<PathRequestManager>();
            RequestManager.transform.SetParent(transform);
            Weather = WeatherSystem.RollWeather(TaskManager.Instance.nowTask.mapCfg?.WeatherInfos, ResolveWeatherRandom());
            WeatherCont = WeatherSystem.Create(Weather, transform);
            //Debug.LogError($"本局天气: {Weather}（权威种子 {TaskState.Seed}）");

            yield return null;

            //ResManager.Instance.SetLoadSceneExtraProgress(1);
            GameRoot.GameState = GameStateEnum.Game;
            yield return null;
            WndManager.WindowState = WindowStateEnum.Game;
            DrainInitQueue();
            yield return WaitAllPlayersLoaded();   // ★ 联机：等所有端都加载完战斗场景再一起开打
            IsStartBattle = true;
            BattleState.MarkBattleStarted();//数据自持同步点 + 通知（见 BattleState.cs）
            NetSyncLog.LoadLog("初始化", $"其他初始化耗时 {sw.ElapsedMilliseconds} ms");


        }

        private IEnumerator Init()
        {
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();

            BattleRandom = new(ResolveBattleSeed());
            BattleState.BattleRandom = BattleRandom;//数据自持同步点（见 BattleState.cs）
            ApplyTeamEnhance();

            yield return InitTerrain();
            BattleState.MarkTerrainReady();
            NetSyncLog.LoadLog("初始化", $"地形耗时: {sw.ElapsedMilliseconds} ms");
            sw.Restart();


            ACCont = new GameObject("ActorsManager").AddComponent<ActorsManager>();
            ACCont.transform.SetParent(transform);

            RegionCont = new GameObject("RegionController").AddComponent<RegionController>();
            RegionCont.transform.SetParent(transform);
            RegionCont.Init(mapRoot);
            yield return RegionCont.WaitForInitialization();

            // 骨架（区块/围墙/格阵）已就绪：城市填充与任务点生成并行推进，最后再等两边都完成
            RegionCont.StartFillCity();

            MissionCont = new GameObject("MissionController").AddComponent<MissionController>();
            MissionCont.Init(MissionInitMode.GenerateFromData);
            MissionCont.transform.SetParent(transform);
            NetSyncLog.LoadLog("初始化", $"开始任务");
            yield return MissionCont.WaitForInitialization();
            yield return RegionCont.WaitForFillComplete();
            // 任务点清建筑（EndDeferredClears）与城市填充都落定：重烘一次 NavMesh。
            // 否则被清建筑处仍残留它的导航面，任务实体里的单位出生时 SamplePosition 会被吸到那上面（实测 RobotWall 11m→61m）
            while (TerrainUtils.IsNavRefreshing) yield return null;
            AsyncOperation navRefresh = TerrainUtils.AsyncRefresh(true);
            if (navRefresh != null)
            {
                while (!navRefresh.isDone) yield return null;
            }
            // 任务点清建筑（EndDeferredClears）已落地后再合批静态景物，否则会留下被清建筑的合并残影
            yield return RegionStaticMerger.MergeRoutine(RegionCont.RegionRoot);
            NetSyncLog.LoadLog("初始化", $"任务耗时: {sw.ElapsedMilliseconds} ms");
            sw.Restart();

            ADCont = new GameObject("AirdropController").AddComponent<AirdropController>();
            ADCont.Init();
            CacheReinforceAd();
            ADCont.transform.SetParent(transform);
            // 战备控制器就绪，补发一次初始昼夜授权（开局即夜晚时夜间照明战备才能解锁）
            ApplyInitDaySwitch();
            BRCont = new GameObject("BattleRoleCont").AddComponent<BattleRoleManager>();
            BRCont.transform.SetParent(transform);
            WaveCont = new GameObject("WaveCont").AddComponent<WaveManager>();
            WaveCont.transform.SetParent(transform);
            PatrolCont = new GameObject("PatrolCont").AddComponent<PatrolContriller>();
            PatrolCont.transform.SetParent(transform);

            RequestManager = new GameObject("RequestManager").AddComponent<PathRequestManager>();
            RequestManager.transform.SetParent(transform);
            Weather = WeatherSystem.RollWeather(TaskManager.Instance.nowTask.mapCfg?.WeatherInfos, ResolveWeatherRandom());
            WeatherCont = WeatherSystem.Create(Weather, transform);

            var source = mapRoot.GetComponent<AudioSource>();
            source.clip = TaskManager.Instance.nowTask.mapCfg.AmbienceCilp;
            source.Play();
            //Debug.LogError($"本局天气: {Weather}（权威种子 {TaskState.Seed}）");

            yield return null;

            //ResManager.Instance.SetLoadSceneExtraProgress(1);
            GameRoot.GameState = GameStateEnum.Game;
            yield return null;
            WndManager.WindowState = WindowStateEnum.Game;
            DrainInitQueue();
            yield return WaitAllPlayersLoaded();   // ★ 联机：等所有端都加载完战斗场景再一起开打
            IsStartBattle = true;
            BattleState.MarkBattleStarted();//数据自持同步点 + 通知（见 BattleState.cs）
            NetSyncLog.LoadLog("初始化", $"其他初始化耗时 {sw.ElapsedMilliseconds} ms");
            //Debug.Log($"敌人类型 {TaskManager.Instance.EnemyVarietyType}");
            //初始播报
            WndManager.Instance.CreatNotice("Yuuka", "MissionStart");
        }

        /// <summary>
        /// 【开局闸门】等**所有端**都把战斗场景加载完，再一起开打（2026-10-10 用户口径）。
        ///
        /// <para>▍为什么：各端各自加载自己的战斗场景，快慢能差十几秒；原来谁加载完谁就
        /// <c>IsStartBattle = true</c>（开波 / 刷怪 / 敌 AI / 任务全开）⇒ 快的那台已经在打、慢的那台还在读条。</para>
        ///
        /// <para>▍怎么等：本机加载完只**上报**（成员 → 房主；房主记自己一票，见 <c>NetRoomFlow.SendLoaded/HostLoaded</c>），
        /// 房主收齐后广播 <c>BattleStartSync</c>，各端凭它一起开打（判据 = <c>NetRoomFlow.BattleStarted</c>）。
        /// 房主侧对"卡住 / 掉线的成员"有兜底：空闲踢人会把走掉的人摘出名册，另有 <c>NetHostSvc.loadWaitTimeout</c> 超时。</para>
        ///
        /// <para>▍单机 / 没联机：<c>InRoom == false</c> ⇒ 立即放行（与改动前完全一致）。</para>
        /// </summary>
        private IEnumerator WaitAllPlayersLoaded()
        {
            var flow = NetRoomFlow.Instance;
            if (flow == null || !flow.InRoom) yield break;

            if (flow.IsHost) flow.HostLoaded();
            else flow.SendLoaded();

            // ⚠ 本机不再自己计时：等待上限只有房主那一处（他一定会发，超时兜底也发）
            //   —— 两端各算一个时间必然会错开，那就白等了。
            while (!flow.BattleStarted)
            {
                // 房主没了（关房 / 断线）⇒ 没必要再等，本机自行开打（否则永远卡在这一步）
                if (!flow.InRoom) break;
                yield return null;
            }
        }

        IEnumerator InitTerrain()
        {
            Transform transMapRoot = GameObject.FindGameObjectWithTag("MapRoot").transform;
            mapRoot = transMapRoot.GetComponent<MapRoot>();

            //var terrain = TerrainUtils.Main = mapRoot.terrain;
            var terrain = mapRoot.terrain;
            var cfg = TaskManager.Instance.nowTask;

            // ★ 换成本图**专属的 TerrainData**（方案A，2026-10-10）：
            //   `TerrainData.treePrototypes` / `detailPrototypes` 的 setter 是 **Editor-only**（打包运行时调用
            //   只刷 "only implemented in editor"、什么都不会改）⇒ 打包端"本图用哪些石头/树/草"**只能靠资产自带**。
            //   所以每张图一份资产（`MapData_SO.terrainAsset`，由编辑器工具
            //   `Tools/地形/生成每图 TerrainData（方案A）` 烘出），这里在**读 terrainData / 设 size / SetTextures
            //   之前**换掉；现场生成（高度、树实例、草层）全部照旧。
            //   留空（旧数据 / 没烘焙）= 沿用 BattleScene 里那套 MainMap，行为与改动前完全一致。
            //   ⚠ 已有树实例随旧资产一起被换走，新资产的实例随后由 SpawnVegetation 整表重写 ⇒ 不用手动清。
            if (cfg.mapCfg != null && cfg.mapCfg.terrainAsset != null && terrain.terrainData != cfg.mapCfg.terrainAsset)
            {
                terrain.terrainData = cfg.mapCfg.terrainAsset;
                // ★ TerrainCollider 自带**独立**一份 terrainData 引用（不跟随 Terrain 组件）：只换 Terrain 那份的话，
                //   物理仍按旧资产的高度场/尺寸算 ⇒ "看着是新地形、脚底下踩空/悬空"（2026-10-11 用户实测）。
                //   ⚠ 碰撞体与 Terrain 同挂在那一个 "Terrain" 物体上（BattleScene 里全场景仅此一个）。
                var terrainCollider = terrain.GetComponent<TerrainCollider>();
                if (terrainCollider != null) terrainCollider.terrainData = cfg.mapCfg.terrainAsset;
                NetSyncLog.LoadLog("地形", $"已切换到本图地形资产：{cfg.mapCfg.terrainAsset.name}（地图数据 {cfg.mapCfg.name}）");
            }

            var terrainData = terrain.terrainData;


            var mapRes = cfg.MainCfg.sizeType switch {
                SizeType.Small => 512,
                SizeType.Medium => 1024,
                SizeType.Large => 1024,
                _ => 512
            };

            terrainData.heightmapResolution = mapRes + 1;
            terrainData.alphamapResolution = mapRes;
            // 分辨率变更后重新设置Main，同步静态缓存
            //TerrainUtils.Main = terrain;
            //不能调换顺序，会出问题
            // 地图宽深按命中的附加因素尺寸系数缩放；同时同步任务 DTO 的派生尺寸/边界，任务点与区域共用同一尺度
            float mapSizeScale = RegionController.ResolveMapSizeScale(cfg);
            int scaledMapSize = Mathf.Max(1, Mathf.RoundToInt(cfg.MapSize * mapSizeScale));
            terrainData.size = new(scaledMapSize, cfg.MapHeight, scaledMapSize);
            cfg.ApplyRuntimeMapSizeScale(mapSizeScale);
            Constants.TaskBorder = cfg.MapBorder;
            // 尺寸变了 ⇒ 要等下面 Init(true) 才按新尺寸重算 mapRoot.rect，所以网格排序不能提前
            // size.y 变更后刷新 terrainHeight 缓存，否则 AdditionTerrain 高度计算使用旧值
            TerrainUtils.Main = terrain;
            // 新战斗的新地形：重置积雪遮罩，避免上一场战斗的弹坑痕迹残留（下次擦雪时按地形按需重建）
            SnowController.ResetMask();
            //Debug.LogWarning("地图尺寸" + cfg.MainCfg.sizeType + " 地图大小 + cfg.MapSize);
            //Debug.LogWarning("地图真实" + mapRoot.terrain.terrainData.size);
            //terrainData.size = new(cfg.MapSize, cfg.MapHeight, cfg.MapSize);
            mapRoot.Init(true);   // 按本图尺寸重算 rect（= 网格边界）
            // ⚠ 网格只在这里建一次：此时 rect 刚刷新，而本协程这一段仍是同步代码 ⇒ 早于任何 Actor 实例化
            EnsureQueryGrid();
            List<TerrainItemInfo> infos = new(TaskManager.Instance.nowTask.mapCfg.TerrainItem);
            var nestinfo = TaskManager.Instance.nowTask.campData.NestTerrainItem;
            infos[Constants.NestLayer] = nestinfo;
            // 区域因素自带城市地表纹理 ⇒ 覆盖城市地面/道路两层；未配的纹理沿用地图同层
            AdditionalFactorData_SO regionCfg = RegionController.ResolveRegionConfig(cfg);
            if (regionCfg != null)
            {
                if (regionCfg.CityGroundTerrainItem.diffuseTexture != null)
                    infos[Constants.CityGroundLayer] = regionCfg.CityGroundTerrainItem;
                else
                    Debug.LogWarning($"[地形] 区域因素 {regionCfg.name} 未配城市地面纹理，沿用地图层 {Constants.CityGroundLayer}");

                if (regionCfg.CityRoadTerrainItem.diffuseTexture != null)
                    infos[Constants.CityRoadLayer] = regionCfg.CityRoadTerrainItem;
                else
                    Debug.LogWarning($"[地形] 区域因素 {regionCfg.name} 未配城市道路纹理，沿用地图层 {Constants.CityRoadLayer}");
            }
            yield return mapRoot.GetComponent<GenerateNoiseTerrain>().SetTextures(infos.Select(item => item.diffuseTexture).ToArray(), infos.Select(item => item.tileSize).ToArray());

            // 原型与地图级倍率都由 MapData_SO 提供：
            //   地形树原型 = 石块 + 树（石块在前）；细节（草）原型 = detailPrototypes
            //   倍率：树密度 / 悬崖数量（缺省 1，0 = 本图不长树 / 不放悬崖）
            // 区域铺满整块地形时（占地 ≥100%），噪声地形与植被随后都会被压平覆盖 ⇒ 直接跳过生成
            bool wholeTerrainRegion = RegionController.CoversWholeTerrain();
            if (wholeTerrainRegion)
            {
                NetSyncLog.LoadLog("地形", "区域铺满整块地形 ⇒ 跳过噪声地形与植被生成");
            }

            yield return mapRoot.GetComponent<GenerateNoiseTerrain>().ApplyFractalNoiseToTerrain(
                cfg.taskCfg.terrainType,
                cfg.mapCfg?.stonePrototypes,
                cfg.mapCfg?.treePrototypes,
                cfg.mapCfg?.detailPrototypes,
                cfg.mapCfg?.StoneSpawnMultiplier ?? 1f,
                cfg.mapCfg?.TreeSpawnMultiplier ?? 1f,
                cfg.mapCfg?.RockCoverMultiplier ?? 1f,
                cfg.mapCfg?.DetailSpawnMultiplier ?? 1f,
                ResolveBattleSeed(),   // 本局权威种子 ⇒ 地形/装饰派生流（两端同种子即同地形）
                wholeTerrainRegion
            );

            var debugger = transMapRoot.GetComponent<UnitQueryGridDebugger>();
            if (debugger.IsValid())
            {
                debugger.grid = unitQueryGrid;
            }

        }

        #endregion



        #region 生命周期


        public override void Awake()
        {
            base.Awake();
            // 重复实例已被 base.Awake 判为待销毁 ⇒ 不得继续注册/订阅，
            // 否则它销毁时会顶掉存活实例刚注册的服务（见下方 OnDestroy 的身份判定）。
            if (Instance != this) return;

            BattleHub.Current = this;//注册战斗服务：供 05_UnitCore 等下层只读访问（见 ServiceLocator.cs）

            // 数据自持的**跨局重置**：BattleState 是静态的，不会随新实例自动归零
            // ⇒ 不清就会把上一局的全队强化 / 开战状态 / 随机源带进新一局（原实例字段是天然归零的）。
            BattleState.Reset();

            UnitEventBus.OnUnitPosChange += OnUnitPosChange;
            UnitEventBus.OnEnemyCreate += OnEnemyCreate;
            UnitEventBus.OnEnemyDead += OnEnemyDeath;
            UnitEventBus.OnPlayerCreate += OnPlayerCreate;
            UnitEventBus.OnPlayerDead += OnPlayerDeath;
            //GlobalEventBus.OnOOPartCollect += OOPartCollect;
            GlobalEventBus.OnDaySwitch += OnDatSwitch;
            // 战斗命令事件（2026-10-01 由服务契约下沉，见 BattleEventBus）
            BattleEventBus.OnEndGame += EndGame;
            BattleEventBus.OnSubmitOOPart += SubmitOOPart;
            BattleEventBus.OnRevealAllMissions += HandleRevealAllMissions;
            BattleEventBus.OnAddBattleDataItem += AddBattleDataItem;
            BattleEventBus.OnRequestAuthorize += Authorize;
        }

        /// <summary>建单位查询网格并接管 <see cref="UnitQuery.Sink"/>（每局只建一次）。
        /// <para>⚠ 调用点只有一个（<c>InitTerrain</c> 里 <c>mapRoot.Init(true)</c> 之后；<c>InitSpecial</c> 里
        /// <c>mapRoot.Init(false)</c> 之后）：<c>mapRoot.rect</c> 就是网格边界，而它是 <c>Init(true)</c> 才按本图尺寸
        /// 重算的 —— 早建读到的是场景遗留旧边界（实测 512@(16,16)，本图 780@(64,64)）⇒ 网格只盖半张图，
        /// 边界外的单位不入索引、圈外任务点（如 KaiserNest 在 y=614）永远查空。</para>
        /// <para>⚠ 也必须早于**任何 Actor 实例化**：<c>Actor.Awake</c> 立刻发 <c>UnitPosChange</c>，
        /// 而 <see cref="OnUnitPosChange"/> 直接解引用 <c>unitQueryGrid</c>。两个调用点都在各自协程的首段同步代码里，
        /// 所以不用再在 <c>Start()</c> 兜一次（原先那里空引用会打断整条 InitSpecial 协程，2026-10-26 实测）。</para></summary>
        private void EnsureQueryGrid()
        {
            if (unitQueryGrid != null) return;
            var bounds = mapRoot.rect;
            unitQueryGrid = new(new PERect((PEVector2)bounds.center, bounds.size.x / 2, bounds.size.z / 2), 30);
            // 查询入口接管：网格建好后对外可用（见 05_UnitCore/UnitQuery.cs）
            UnitQuery.Sink = this;
        }

        private void OnDestroy()
        {
            UnitEventBus.OnUnitPosChange -= OnUnitPosChange;
            UnitEventBus.OnEnemyCreate -= OnEnemyCreate;
            UnitEventBus.OnEnemyDead -= OnEnemyDeath;
            UnitEventBus.OnPlayerCreate -= OnPlayerCreate;
            UnitEventBus.OnPlayerDead -= OnPlayerDeath;
            //GlobalEventBus.OnOOPartCollect -= OOPartCollect;
            GlobalEventBus.OnDaySwitch -= OnDatSwitch;
            // 战斗命令事件退订（成对，见 Awake）
            BattleEventBus.OnEndGame -= EndGame;
            BattleEventBus.OnSubmitOOPart -= SubmitOOPart;
            BattleEventBus.OnRevealAllMissions -= HandleRevealAllMissions;
            BattleEventBus.OnAddBattleDataItem -= AddBattleDataItem;
            BattleEventBus.OnRequestAuthorize -= Authorize;
            if (_reinforceAd != null) _reinforceAd.OnStateChange -= OnReinforceStateChange;
            if (_wipeTimer != null) GameRoot.RemoveTimer(_wipeTimer);
            _initQueue.Clear();

            // 服务下线：把入口 / 查询入口都还回中性值，数据自持点归零，避免它们继续指向已销毁的实例
            // （接口引用不走 Unity 的 ==null 重载 ⇒ 上层不会自动回落到中性值）。
            // 身份判定 ⇒ 若已被新实例接管则不动，防止误清后来者。
            if (ReferenceEquals(BattleHub.Current, this))
            {
                BattleHub.Current = NullBattleService.Instance;
                if (ReferenceEquals(UnitQuery.Sink, this)) UnitQuery.Sink = null;
                BattleState.Reset();
            }
        }

        private void DrainInitQueue()
        {
            while (_initQueue.Count > 0)
            {
                var action = _initQueue.Dequeue();
                try { action?.Invoke(); }
                catch (System.Exception e) { 
                    Debug.LogError($"[BattleManager] 初始化队列执行异常: {e}"); 
                }
            }
        }

        #endregion

        #region API


        public List<IActor> FindUnits(IPERange range, TargetCfg targetCfg, System.Func<IActor, bool> customFilter = null)
        {
            return new List<IActor>(unitQueryGrid.QueryUnits(range, targetCfg, customFilter));
        }
        public List<IActor> FindUnits(TargetCfg targetCfg, System.Func<IActor, bool> customFilter = null)
        {
            return new List<IActor>(unitQueryGrid.QueryUnits(targetCfg, customFilter));
        }

        /// <summary>零分配版：结果写进调用方的 <paramref name="result"/>（先 Clear），不建中间 List/HashSet。</summary>
        public void FindUnits(IPERange range, TargetCfg targetCfg, System.Func<IActor, bool> customFilter, List<IActor> result)
        {
            if (unitQueryGrid == null) { if (result != null) result.Clear(); return; }
            unitQueryGrid.QueryUnits(range, targetCfg, customFilter, result);
        }

        /// <summary>零分配版（不限范围）：结果写进调用方的 <paramref name="result"/>（先 Clear）。</summary>
        public void FindUnits(TargetCfg targetCfg, System.Func<IActor, bool> customFilter, List<IActor> result)
        {
            if (unitQueryGrid == null) { if (result != null) result.Clear(); return; }
            unitQueryGrid.QueryUnits(targetCfg, customFilter, result);
        }

        public GameObject CreatUnit(UnitTier tier,Vector3 pos,float range,bool isFixed=true)
        {
           return WaveCont.CreatUnit(tier, pos,range, isFixed);
        }

        /// <summary>【联机】运行时生成的唯一入口（见 <see cref="IBattleService.CreatUnit"/>）。</summary>
        public GameObject CreatUnit(GameObject prefab, Vector3 pos, Quaternion rot, INetSpawner source, int slot, Vector3 target = default)
        {
            return WaveCont.CreatUnit(prefab, pos, rot, source, slot, target);
        }

        /// <summary>【联机】按可生成单位表编号凭空造单位（见 <see cref="IBattleService.SpawnAt"/>）：
        /// 房主/单机真生成并广播 4063 的 <c>Kind=Table</c>；成员返回 null（等复刻）。</summary>
        public GameObject SpawnAt(int prefabKey, Vector3 pos, float yaw, int team = NetHostSpawnBridge.NoTeamOverride)
        {
            return NetHostSpawnBridge.SpawnFromTable(prefabKey, pos, yaw, team);
        }

        /// <summary>【联机】"谁触发都要有"的按编号生成（见 <see cref="IBattleService.SpawnAtShared"/>）：
        /// 房主/单机同 <see cref="SpawnAt"/>；**成员发请求给房主**，由房主造完走 4063 广播。</summary>
        public GameObject SpawnAtShared(int prefabKey, Vector3 pos, float yaw, int team = NetHostSpawnBridge.NoTeamOverride)
        {
            return NetHostSpawnBridge.SpawnFromTableShared(prefabKey, pos, yaw, team);
        }

        /// <summary>【联机·刷怪器】按 tier 生成一只（房主唯一生成 + 上报 4063；给 <c>10_Effect/CreatEnemy</c> 用）。</summary>
        public GameObject CreatSpawnerUnit(UnitTier tier, Vector3 pos, float range, INetSpawner source)
        {
            return WaveCont.CreatSpawnerUnit(tier, pos, range, source);
        }

        /// <summary>【联机】本端是不是"只能等房主"的成员（单机 / 房主 = false）。
        /// <para>▍为什么暴露这个：<c>10_Effect</c> 的程序集看不见 <c>07_NetGame</c>（拿不到 <c>NetRoomFlow</c>），
        /// 而刷怪器必须知道"本端该不该跑自己那套随机 + 生成"。</para></summary>
        public bool IsNetMember
        {
            get
            {
                var flow = NetRoomFlow.Instance;
                return flow != null && !flow.IsHost && flow.SelfSid != 0u;
            }
        }

        public List<GameObject> CreatPatrol(Vector3 pos)
        {
            return WaveCont.CreatPatrol(pos);
        }

        public bool CreatWave(WaveCreateParams param) => WaveCont.CreatWave(param);

        private void OnUnitPosChange(IActor unit)
        {
            if (unit.Type != UnitTypeEnum.None)
            {
                unitQueryGrid.UpdateNodes(unit);
            }
        }

        private void OnEnemyDeath(Actor unit)
        {
            unitQueryGrid.RemoveUnit(unit);
        }

        private void OnEnemyCreate(Actor unit)
        {
            unitQueryGrid.AddUnit(unit);
        }
        private void OnPlayerDeath(Actor unit)
        {
            //unitQueryGrid.RemoveUnit(unit.GetComponent<Actor>());
            TryWipeFail();
        }

        /// <summary>缓存增援战备（HealBag）并订阅其状态变化</summary>
        private void CacheReinforceAd()
        {
            _reinforceAd = ADCont.useAd.FirstOrDefault(item => item.cfg.ID == Constants.HealBag);
            if (_reinforceAd != null) _reinforceAd.OnStateChange += OnReinforceStateChange;
        }

        /// <summary>是否全队阵亡</summary>
        public bool IsTeamWiped =>
            ActorsManager.Players.Count > 0
            && ActorsManager.Players.All(item => item.ActorState == ActorState.Dead);

        /// <summary>剩余增援次数（未携带增援时返回 0）</summary>
        public int ReinforcementCount => _reinforceAd != null ? _reinforceAd.count : 0;

        /// <summary>
        /// 尝试判定团灭失败：全队阵亡且增援已耗尽（State 为 Unavailable）时进入倒计时并结算失败。
        /// 倒计时期间逐秒广播剩余秒数，并持续校验条件，被救起则中止。
        /// </summary>
        private void TryWipeFail()
        {
            if (_wipeCheckPending || !IsStartBattle) return;
            // 本局未携带增援战备时不判负，避免误伤不带增援的任务
            if (_reinforceAd == null) return;
            if (_reinforceAd.State != AirdropState.Unavailable) return;
            if (!IsTeamWiped) return;

            _wipeCheckPending = true;
            _wipeTimer = GameRoot.CreateTimer((count) =>
            {
                // 逐秒校验：期间可能被在途治疗包救起，或已进入结算流程
                if (!CheckWipeFailValid())
                {
                    CancelWipeFail();
                    return;
                }
                // 首次回调在 1 秒后（count=0），此时剩余 WipeFailGrace-1 秒
                BattleEventBus.WipeFailCountdown(WipeFailGrace - count - 1);
            }, 1, Mathf.CeilToInt(WipeFailGrace), () =>
            {
                _wipeTimer = null;
                _wipeCheckPending = false;
                // 结算前最后校验一次
                if (!CheckWipeFailValid()) return;
                EndGame(1, GameResult.Failure);
            });
            // 立即广播初始值，避免首发回调前界面空白
            BattleEventBus.WipeFailCountdown(WipeFailGrace);
        }

        /// <summary>团灭判负条件是否仍然成立</summary>
        private bool CheckWipeFailValid()
        {
            if (!IsStartBattle || GameRoot.GameState != GameStateEnum.Game) return false;
            if (_reinforceAd == null) return false;
            if (_reinforceAd.State != AirdropState.Unavailable) return false;
            return IsTeamWiped;
        }

        /// <summary>中止团灭判负倒计时（被救起或条件失效）</summary>
        private void CancelWipeFail()
        {
            if (_wipeTimer != null)
            {
                GameRoot.RemoveTimer(_wipeTimer);
                _wipeTimer = null;
            }
            if (!_wipeCheckPending) return;
            _wipeCheckPending = false;
            BattleEventBus.WipeFailCancel();
        }

        /// <summary>增援战备状态变化：次数耗尽（Unavailable）且全队阵亡时进入判负流程</summary>
        private void OnReinforceStateChange(AirdropData data, AirdropState state)
        {
            if (state == AirdropState.Unavailable) TryWipeFail();
        }

        private void OnPlayerCreate(IActor unit)
        {
            unitQueryGrid.AddUnit(unit);
        }


        public void ReleaseAirdrop(Vector3 point,int id, System.Action<GameObject> action=default)
        {
            ReleaseAirdrop(point, RandomUtils.Range(0, 360), id, action);
        }
        /// <summary>不带呼叫者的重载（= 房主 / 任务脚本自己放的）—— 也是 <c>IBattleService</c> 的契约实现，
        /// ⚠ 签名不能改（改了契约接口就没实现）；要带呼叫者请走下面那个 5 参重载。</summary>
        public void ReleaseAirdrop(Vector3 point, float angle, int id, System.Action<GameObject> action = default)
        {
            ReleaseAirdrop(point, angle, id, action, 0u);
        }

        /// <summary>
        /// 带**呼叫者 sid** 的重载（联机远端复现用；0 = 房主）。
        /// <para>▍为什么要它：这次生成的载具（外骨骼/炮台/运输机）按**呼叫者的载具改装**渲染
        /// —— 远端复现那条路是这里建的、信标没有 owner ⇒ 只能由调用方把 sid 显式带下来
        /// （见 <c>NetFriendBridge.HandleAirdropCall</c>；本机玩家自己叫的走 <c>SetOwner</c> 那条路，不走这里）。</para>
        /// <param name="vehicleNetId">本次载具的 <c>Actor.NetId</c>（房主随 4034 分配）。
        /// <para>▍为什么要有：载具两端各生成一份、时机不同 ⇒ 自增号必错位（见 <c>ActorsManager.VehicleNetIdBase</c>）。
        /// <c>&lt;= 0</c> = 不托管（单机 / 旧版房主）⇒ 保持原来的自增号行为。默认值保证老调用点不受影响。</para></param>
        /// </summary>
        public void ReleaseAirdrop(Vector3 point, float angle, int id, System.Action<GameObject> action, uint callerSid, int vehicleNetId = 0)
        {
            var beacon = VFXManager.Creat(ResSvc.Instance.LoadObject<GameObject>("Prefabs/Airdrop/VFX_AirdropPoint"), point, Quaternion.Euler(0,angle, 0), null);
            // 走契约取组件（原 `GetComponent<VFXAirdropEffect>()` ⇒ 管理器反向依赖 Effect 层，
            // 且要传 `AirdropData_SO`；现在只传 id，配置解析交给实现方。见 FPSGame.GameContract.IAirdropEffect）
            var fx = beacon.GetComponent<FPSGame.GameContract.IAirdropEffect>();
            fx?.SetCallerSid(callerSid);
            // ★ 载具号：只在"真有号"时才托管（0 / 负数 = 不托管 ⇒ 保持自增号，兼容单机与旧版房主）
            if (vehicleNetId > 0) fx?.SetVehicleNetId(vehicleNetId);
            fx?.TmpAirdrop(point, id, action);
        }

        public void Authorize(int id, bool state)
        {
            ADCont.Authorize(id,state);
        }


        public void AddBattleDataItem(int playerIndex, string name)
        {
            MissionCont.AddBattleDataItem(playerIndex, name);
        }

        public void EndGame(int delay,GameResult result= GameResult.Unknow)
        {
            if (result != GameResult.Unknow) TaskManager.Instance.nowTask.result = result;

            // ★ 联机：本局只结束一次 —— 房主广播(4064)与本地触发可能并存，重复调用会排两个定时器。
            //   这里只挡"再排一次"，**结果仍允许被补正**（如本地以 Unknow 结束、随后收到房主权威的 Victory）。
            if (_gameOverRequested) return;
            _gameOverRequested = true;

            //GlobalEventManager.Evacuate();
            GameRoot.CreateTimer(() => {
                // 先切到 UI 状态，让 PlayerWnd/SubtitleWnd 的 Update 不再执行，避免场景卸载期间 NRE
                WndManager.WindowState = WindowStateEnum.UI;
                if (IsNormal)
                {
                    ResSvc.Instance.AsyncLoadScene("GameEnd", () => {

                        GameRoot.GameState = GameStateEnum.GameEnd;
                        WndManager.WindowState = WindowStateEnum.UI;
                    }, false);
                }
                else
                {
                    // ⚠ 必须在**旧场景里**先退出 Transition：船的 GameStateController 绑了
                    //   `state:8 退出 → Animator.SetTrigger("EndLoad")`，而 EndLoad.anim 第 2 秒的动画事件是
                    //   TransSceneController.Destroy()（那个组件就挂在 `MapRoot/Utnapishitim` 船本体上）。
                    //   教程（IsNormal=false）是**直接从战斗回大厅**：带着 Transition 把船加载出来，
                    //   随后的 Bridge 赋值就成了"船内退出 Transition" ⇒ 转场收尾把整条船删掉（2026-10-26 实测）。
                    GameRoot.GameState = GameStateEnum.Load;
                    ResSvc.Instance.AsyncLoadScene("Utnapishitim", () => {
                        GameRoot.GameState = GameStateEnum.Bridge;
                        WndManager.WindowState = WindowStateEnum.Game;
                    });
                }
            }, delay);
        }

        //private void OOPartCollect(GameObject user, OOPartEnum type, int count)
        //{
            // 采集事件：统计采集行为（采集动作），任务采集量由 Kei 交付时 SubmitOOPart 累加
        //    if (user && user.TryGetComponent(out PlayerController player))
        //}

        /// <summary>欧帕兹提交给凯伊(Kei)：累加任务采集量</summary>
        public void SubmitOOPart(GameObject user, OOPartEnum type, int count)
        {
            var dic = TaskManager.Instance.nowTask.collectProperty;
            if (!dic.TryAdd(type, count)) dic[type] += count;
            AddBattleDataItem(user.GetComponent<PlayerController>().PlayerIndex, "采集欧帕兹数量");
            GlobalEventBus.KeiSubmit(type, count);
        }
        private void OnDatSwitch(bool isNoon)
        {
            //Debug.LogError("昼夜交替"+ isNoon);
            // 战备控制器由初始化协程在地形/任务之后创建，早到的事件先存下来，
            // 等 ADCont 就绪后由 ApplyInitDaySwitch 补一次（否则开局即夜晚时夜间照明战备不会解锁）
            _dayIsNoon = isNoon;
            ApplyDaySwitch();
            //应该加语音播报
        }

        /// <summary>
        /// 战备控制器就绪后补一次昼夜授权。
        /// 场景里的 DayNightBrain.Start 会抛开局那次昼夜事件，但 BattleManager 是被
        /// AsyncLoadScene 的回调（被延后一帧）创建的，订阅永远晚于事件 → 开局那一次会漏，
        /// 所以这里按 GlobalEventBus 缓存的状态补一次（开局即夜晚时尤其重要）。
        /// </summary>
        private void ApplyInitDaySwitch()
        {
            bool? lastNoon = GlobalEventBus.LastDaySwitchIsNoon;
            if (lastNoon.HasValue) _dayIsNoon = lastNoon;
            ApplyDaySwitch();
        }

        /// <summary>
        /// 按当前昼夜状态授权夜间照明战备（夜晚解锁、白天收回）。
        /// 授权是计数制（authorizeCounter，0=未授权）且 0 就是"白天"的自然状态，所以白天不能做减法：
        /// 开局白天时计数本来就是 0，补发再 -1 会变 -1，之后入夜 +1 只回到 0，永远不满足
        /// IsAuthorize(counter > 0)（ADSO_Y_Lamp/ADSO_Y_Llluminator 都是 authorize=1）⇒ 战备永久锁死。
        /// 因此只在"入夜加一次 / 从夜晚回白天把那次收回"时动计数，同一状态不重复应用。
        /// </summary>
        private void ApplyDaySwitch()
        {
            if (ADCont == null || !_dayIsNoon.HasValue) return;
            bool isNight = !_dayIsNoon.Value;
            if (isNight == _nightAuthorized) return;
            _nightAuthorized = isNight;
            Authorize(Constants.LampTowerId, isNight);
            Authorize(Constants.IlluminatorId, isNight);
        }

        /// <summary>
        /// 应用本局选择的全队强化效果。
        /// 从 TeamManager.Self.teamEnhance 读取 ID，映射到对应强化类型并应用到各系统。
        /// </summary>
        private void ApplyTeamEnhance()
        {
            _activeTeamEnhance = TeamManager.Instance.players.Where(item => item.boosterId > 0).Select(item =>ResSvc.boostDic[item.boosterId].type).ToArray();
            BattleState.ApplyTeamEnhance(_activeTeamEnhance);//数据自持同步点（唯一写入点 + 通知，见 BattleState.cs）

        }

        public bool HaveBooster(BoosterType type)
        {
           return _activeTeamEnhance.Contains(type);
        }

        #endregion
    }
}
