using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using FPSGame.Mission;
using FPSGame.GameContract;

using UnityEngine;
using FPSGame.Utils;
using FPSGame.Gameplay;

namespace FPSGame.Managers
{

public enum MissionInitMode
{
    [InspectorName("从数据生成")]
    GenerateFromData,
    [InspectorName("从场景获取")]
    FindFromScene
}

    /// <summary>
    /// 任务点的生成、布置与初始化，把任务配置实例化到场景。
    /// </summary>
    [AddComponentMenu("任务/任务点控制器")]
    public class MissionController : MonoBehaviour
    {
        BattleManager manager;
        System.Random random => manager.BattleRandom;

        /// <summary>兴趣点 / 场景点的**落点与朝向**随机源（两端必须一致）。
        /// <para>▍为什么不能用 <see cref="random"/>（全局战斗流）：那条流被各系统共同推进，两端走到的步数不同
        /// ⇒ 据点落点分叉 ⇒ 据点里带 <c>Actor</c> 的嵌套道具世界坐标不同 ⇒ **派生号（含出生坐标）全对不上**
        /// （2026-10-20 用 netid_map 双端对照实测：Container / OilDrum / fuel / post / wire / Spore / LightA|B /
        /// rollerShutter 共 260+ 实例两端坐标不同，命中它们的伤害/死亡消息因此落地失败）。
        /// 口径同 <see cref="SeedStream.PropSpawn"/>：单机（<c>TaskState.Seed == 0</c>）回落到原流，行为不变。</para></summary>
        System.Random PointRandom(SeedStream stream)
            => SeedUtil.NewStream(FPSGame.Data.TaskState.Seed, stream) ?? random;

        SelectTaskData root;

        [SerializeField]
        [InspectorName("任务初始化模式")]
        private MissionInitMode _initMode = MissionInitMode.GenerateFromData;

        List<TaskItem> waitMissions;
        /// <summary>当前战斗中所有任务实例</summary>
        public List<MissionBase> missions;

        /// <summary>
        /// 暴露全图所有未结束任务（雷达站完成时调用）。
        /// ▍原先这段遍历写在玩法层 `MissionLidarStation` 里（要访问 MissionCont.missions ⇒ 反向依赖 09Manager），
        /// 2026-09-30 收进本类，契约只暴露语义；2026-10-01 更进一步：契约成员本身已删，改由
        /// <c>BattleEventBus.OnRevealAllMissions</c> 事件驱动（订阅方 = <c>BattleManager.HandleRevealAllMissions</c>）。
        /// </summary>
        public void RevealAll()
        {
            if (missions == null) return;
            foreach (var mission in missions)
            {
                if (mission.end) continue;
                if (mission.entity.IsValid())
                {
                    //Debug.LogError("尝试暴露" + mission, mission);
                    mission.entity.TryDiscovered();
                }
            }
        }
        List<(Vector2 Pos,int Range)> missionCreatPoints;

        private bool isInitialized;
        private Transform EntityRoot;

        /// <summary>
        /// 地表占地圆缓存（巨型悬崖等）：每次生成任务点前从 <see cref="TerrainUtils.AreaCircles"/> 现读一次。
        /// <para>不能只读一次就长期用——石头可能被 ModifyTerrain 清除，缓存到底会一直躲着已经不存在的石头。</para>
        /// </summary>
        readonly List<TerrainUtils.AreaCircle> _areaCircles = new();

        public void Init(MissionInitMode mode)
        {
            _initMode = mode;
            StartCoroutine(InitializeAsync());
        }


        private List<TaskItem> GetTask()
        {
            List<TaskItem> list = new() {
                root.main,
                root.evacuate
            };
            list.AddRange(root.extras);
            list.AddRange(root.nests.SelectMany(nestItem => nestItem));
            list.AddRange(root.subs);
            return list;
        }

        private IEnumerator InitializeAsync()
        {
            manager = BattleManager.Instance;
            root = TaskManager.Instance.nowTask;

            missions = new();

            if (_initMode == MissionInitMode.FindFromScene)
            {
                NetSyncLog.LoadLog("任务", "从场景收集任务");
                yield return CollectMissionsFromScene();
            }
            else
            {
                EntityRoot = new GameObject("EntityRoot").transform;
                waitMissions = GetTask();
                missionCreatPoints = new();
                // 本局的"已占圆"从零开始登记（任务点由 TryGenerateNewMissionPoint 登记，见 TerrainUtils.ReservedCircles）
                TerrainUtils.ClearReservedCircles();

                NetSyncLog.LoadLog("任务", "开始生成任务");
                yield return InitAllMission();
                NetSyncLog.LoadLog("任务", "开始生成兴趣点");
                yield return InitInterestPoint();
                NetSyncLog.LoadLog("任务", "开始生成场景点");
                yield return InitScenePoint();

                var async = TerrainUtils.AsyncRefresh(true);
                while (!async.isDone)
                {
                    yield return null;
                }
            }

            isInitialized = true;
            while (!manager.IsStartBattle)
            {
                yield return null;
            }
            foreach (var item in missions)
            {
                if (!item.parent)
                {
                    item.enabled = true;
                    item.EventStart();

                }
            }
            yield return null;
            foreach (var item in missions)
            {
                if (item.parent)
                {
                    item.enabled = true;
                    item.EventStart();
                }
            }
            waitMissions = null;
            //missionCreatPoints = null;
            //missions = null;

            yield break;
        }

        public IEnumerator WaitForInitialization()
        {
            while (!isInitialized)
                yield return null;
        }


        /// <summary>
        /// 创建任务
        /// </summary>
        IEnumerator CreatMission(TaskItem task,Action<MissionBase> onComplete)
        {
        
            MissionBase go = Instantiate(task.cfg.controller, transform);
            // 装配根注入（本类是任务实例的**唯一创建点**）：必须在 Init 之前——Awake 在 Instantiate 内部就跑完，
            // 而注入对象要在 Init 里就可用了。2026-10-01 取代 ServiceLocator.Res 槽（见 IResConsumer）。
            if (go is IResConsumer resConsumer) resConsumer.Inject(ResSvc.Instance);
            // 提前确定实体预制体并读占地面积：城区落位/清建筑按 MissionView.footprint 占地矩形处理
            Vector2Int footprint = go.PrepareEntityFootprint();
            var size = RandomUtils.Range(random, go.mapEntitySize.x, go.mapEntitySize.y);
            // 任务点仍用全局战斗流（它的顺序在两端一致，实测任务实体 Id/位置都对得上）
            // 允许刷在区域内的任务点才可与区域相交；其余只能在区域外，落进区域时由该方法清掉压住的建筑。
            // ⚠ 找不到落点也**不跳过创建**：主线/撤离链少一个就会在下游空引用；方法内部已退到地图中心并记 error
            TryGenerateNewMissionPoint(size, random, out Vector3 point, footprint, !task.cfg.allowInRegion);
            // 城内任务点：朝向对齐区域方向（四向随机在 MissionAngle 里做）
            float regionYaw = RegionController.TryGetInnerYaw(point, out float innerYaw) ? innerYaw : float.NaN;
            go.Init(root, task, task.cfg.sprite, point, size, EntityRoot, regionYaw);
            // 只有**真正要生成的任务点**才清掉区域建筑：城区按占地矩形清，野外仍按半径清
            if (!float.IsNaN(regionYaw))
            {
                float footYaw = go.entity != null ? go.entity.transform.eulerAngles.y : regionYaw;
                RegionBuildingRegistry.ClearFootprint(new Vector2(point.x, point.z),
                    new Vector2(footprint.x, footprint.y), footYaw);
            }
            else
            {
                RegionBuildingRegistry.ClearNear(new Vector2(point.x, point.z), Mathf.Max(size, 8f));
            }
            while (!go.IsInitialized) yield return null;
            // 联机稳定键：按创建顺序（本模式的顺序由本局配置 + 稳定排序决定 ⇒ 两端一致）
            go.netOrder = missions.Count;
            missions.Add(go);
            go.enabled = false;
            onComplete?.Invoke(go);
        }



        /// <summary>
        /// 处理创建了，但是等待初始化的任务
        /// 最后按大小排列生成（优先刷大的，保证正确刷出）
        /// </summary>
        IEnumerator InitAllMission() 
        {
            foreach(var task in waitMissions)
            {
                if (task.cfg.controller == null)
                {
                    Debug.LogError("类型" + task.cfg.type + Tool.GetEnumString(task.cfg.type) + "没有控制器");
                }
            }
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            waitMissions = waitMissions.Where(task=>task.cfg.controller).OrderByDescending(task => task.cfg.controller.mapEntitySize.y).ToList();
            //这里的实现就很丑陋了，但是没办法，不能让主任务直接生成
            MissionBase main=null, evacuate = null;
            List<MissionBase> subs=new();
            //可选撤离点(次要撤离区)：由静态撤离任务统一呼叫信标、并支持就地切换撤离点
            List<MissionEvacuateSecondary> evacZones = new();
            foreach (var task in waitMissions)
            {
                MissionBase go=null;
                yield return CreatMission(task, (re) => go = re);
                //按控制器类型登记，不依赖标旗，避免数据配错导致漏登记
                if (go is MissionEvacuateSecondary zone) evacZones.Add(zone);
                switch (go.missionType)
                {
                    case MissionType.Main:
                        main = go;
                        break;
                    case MissionType.Extra:
                        break;
                    case MissionType.Nest:
                        break;
                    case MissionType.Sub:
                        subs.Add(go);
                        break;
                    case MissionType.Evacuate:
                        evacuate = go;
                        break;
                }
                NetSyncLog.LoadLog("任务", $"创建任务{go.name}耗时: {sw.ElapsedMilliseconds} ms");
                sw.Restart();
                yield return null;
            }
            //让撤离任务链接主任务
            evacuate.Link(main);
            //把次要撤离区交给撤离任务：静态撤离用它呼叫信标并由玩家选择，动态撤离用它在发起时选离玩家最近的一处
            if (evacuate is MissionEvacuateBase evacuateBase) evacuateBase.SetSecondaryZones(evacZones);
            foreach (var sub in subs)
            {
                sub.parent = main;
            }
            main.subTask = subs.ToArray();

            //waitMissions = null;
        }
        /// <summary>
        /// 场景模式：从场景中收集已布置好的 Mission，注入数据引用并建立链接
        /// </summary>
        private IEnumerator CollectMissionsFromScene()
        {
            var sceneMissions = FindObjectsByType<MissionBase>(FindObjectsInactive.Include, FindObjectsSortMode.None).ToList();
            foreach (var mission in sceneMissions)
            {
                // 场景预放置的任务走同一条注入（同上是装配根）
                if (mission is IResConsumer resConsumer) resConsumer.Inject(ResSvc.Instance);
                mission.InitFromSceneData(root);
                missions.Add(mission);
                mission.transform.parent = transform;
                mission.enabled = false;
                yield return null;
            }

            // 联机稳定键：本模式走 FindObjectsByType，**顺序两端不保证一致** ⇒ 按世界坐标排序后再赋值
            AssignNetOrdersByPosition(missions);

            // 按 MissionEnum 分类（与 InitAllMission 的分类逻辑一致）
            MissionBase main = null, evacuate = null;
            List<MissionBase> subs = new();
            //可选撤离点(次要撤离区)
            List<MissionEvacuateSecondary> evacZones = new();

            foreach (var go in sceneMissions)
            {
                if (go is MissionEvacuateSecondary zone) evacZones.Add(zone);
                switch (go.missionType)
                {
                    case MissionType.Main:
                        main = go;
                        break;
                    case MissionType.Extra:
                        break;
                    case MissionType.Nest:
                        break;
                    case MissionType.Sub:
                        subs.Add(go);
                        break;
                    case MissionType.Evacuate:
                        evacuate = go;
                        break;
                }
            }

            if (evacuate != null && main != null)
                evacuate.Link(main);
            // 把次要撤离区交给撤离任务：静态撤离用它呼叫信标并由玩家选择，动态撤离用它在发起时选离玩家最近的一处
            if (evacuate is MissionEvacuateBase evacuateBase) evacuateBase.SetSecondaryZones(evacZones);
            foreach (var sub in subs)
                sub.parent = main;
            if (main != null)
                main.subTask = subs.ToArray();
        }
        /// <summary>
        /// 创建兴趣点
        /// </summary>
        IEnumerator InitInterestPoint()
        {
            // 落点/朝向一律走**本用途的派生流**（见 PointRandom 的注释），不用全局战斗流
            var rnd = PointRandom(SeedStream.InterestPoint);
            int count = rnd.Range(6,2*(int)Mathf.Sqrt(root.CameraSize));
            //Debug.LogWarning("兴趣点数"+count);
            int totleWeight = root.mapCfg.interestPoints.Sum(item=>item.Value);
            //GameObject[] objects= new GameObject[count];
            for (int i =0;i< count;++i)
            {
                // 连中心兜底都摆不下（图被占满）⇒ 后面的也摆不下，直接收工；失败原因由方法内部记 error
                // 兴趣点只在城区外野外刷：候选阶段就排除区域，避免先占点再被 Contains 跳过
                if (!TryGenerateNewMissionPoint(8, rnd, out Vector3 pos, default, true)) break;
                Instantiate(root.mapCfg.interestPoints.WeightTake(totleWeight, rnd), pos, Quaternion.Euler(0, RandomUtils.Range(rnd, 0, 360), 0), EntityRoot);
                yield return null;
            }
        }
        /// <summary>
        /// 创建场景点
        /// </summary>
        IEnumerator InitScenePoint()
        {
            var rnd = PointRandom(SeedStream.ScenePoint);
            int count = rnd.Range(20, 3*(int)Mathf.Sqrt(root.CameraSize));
            //Debug.LogWarning("兴趣点数"+count);
            int totleWeight = root.mapCfg.scenePoints.Sum(item => item.Value);
            //GameObject[] objects= new GameObject[count];
            for (int i = 0; i < count; ++i)
            {
                // 同上：摆不下就收工，失败原因由方法内部记 error；场景点同样只在城区外野外刷
                if (!TryGenerateNewMissionPoint(6, rnd, out Vector3 pos, default, true)) break;
                Instantiate(root.mapCfg.scenePoints.WeightTake(totleWeight, rnd), pos, Quaternion.Euler(0, RandomUtils.Range(rnd, 0, 360), 0), EntityRoot);
                yield return null;
            }
        }
        /// <summary>
        /// 生成新的任务点（带确定性放宽）：先按原半径找，找不到就按半径逐级减半重试，仍无解则退到地图中心。
        /// <para>▍为什么必须放宽：<c>newRange &gt; mapRadius - 5</c> 时"没超出地图范围"那条判据会退化成
        /// "只接受正中心"，而候选点自带 ±0.3 格抖动 ⇒ 100 次必然全废。原实现此时返回 <c>Vector3.zero</c>，
        /// 任务实体被刷到世界原点（图外 + y=0 未取地表高度），主线于是永不发现、也不授权战备。</para>
        /// <para>▍放宽必须是确定性的：落点要进 <c>MissionAngle()</c> 与实体 Actor 的派生号，两端得走同一条分支，
        /// 所以放宽次序只由"半径减半"决定，不再额外掷骰。</para>
        /// <para>▍清除区域建筑是零消息静态同步的（两端落位同种子一致 ⇒ 清掉的建筑一致）；
        /// 任务点本身不限定在区域内，落进区域时清掉压住的建筑即可。</para>
        /// <para>返回 <c>false</c> = 用了中心兜底（本方法内已记 error），调用方据此决定还要不要继续摆物件。</para>
        /// </summary>
        bool TryGenerateNewMissionPoint(int newRange, System.Random rnd, out Vector3 pos,
            Vector2Int footprint = default, bool outsideRegion = false)
        {
            // 地表占地圆（巨型悬崖等）每次现读一遍：它们可能已被 ModifyTerrain 清除，
            // 只读一次就长期用的话会一直躲着已经不存在的石头
            RefreshAreaCircles();

            int mapRadius = (root.CameraSize) / 2;
            Vector2 center = root.MapSize / 2 * Vector2.one;
            Vector2 statrPoint = root.MapBorder * Vector2.one;
            if (newRange <= 0)
            {
                // 半径 0 的任务（如主任务）固定刷在地图中心，这里不做挪位，只警告：
                // 中心若已被占（任务点/地表占地圆如巨型悬崖），应该在地形或布局侧解决
                if (IsOverlapWithExistingPoints(center, 0))
                {
                    Debug.LogWarning($"地图中心 {center} 落在已占用范围内，该任务点可能与已有物体重叠");
                }
                pos = center.ToVector3();
                if (!outsideRegion) RegionController.MarkBlockOccupied(pos);
                return true;
            }

            // 半径逐级减半、最后保底 5m（= 间距判据里的最小间隔）；只有"原半径根本摆不下"才会走到后面几轮
            int searchRange = newRange;
            while (true)
            {
                if (TryFindPoint(center, mapRadius, statrPoint, searchRange, newRange, rnd, footprint, outsideRegion, out Vector2 bestPoint))
                {
                    // 登记一律用**真实半径**：放宽只表示"这次能挤在多小的空位里"，下次别人仍得躲开实体真实大小
                    missionCreatPoints.Add((bestPoint, newRange));
                    // 同步登记到共享"已占圆"：本类自己的列表只够自己避让，别的生产者（如铁轨路径规划）需要一份
                    // 不反向依赖 09_Managers 就能读到的薄数据（与 TerrainUtils.AreaCircles 同款）
                    TerrainUtils.AddReservedCircle(bestPoint, newRange);
                    pos = new Vector3(bestPoint.x, TerrainUtils.WSToHeight(bestPoint), bestPoint.y);
                    // 城内任务点记下所占区块：后续落点避开该区块及与它相邻的区块（尽量把任务点隔开）
                    if (!outsideRegion) RegionController.MarkBlockOccupied(pos);
                    if (searchRange != newRange)
                    {
                        Debug.LogWarning($"半径 {newRange} 找不到完整空位，已按 {searchRange} 放宽落点 {bestPoint}");
                    }
                    return true;
                }
                if (searchRange <= 5) break;
                searchRange = Mathf.Max(5, searchRange / 2);
            }

            NetSyncLog.LoadLog("任务",$"任务点完全无解（半径 {newRange}，地图半径 {mapRadius}，已有任务点 {missionCreatPoints.Count} 个，"
                + $"需避让的地表占地圆 {_areaCircles.Count} 个）⇒ 退到地图中心 {center}");
            Vector2 fallback = center;
            if (outsideRegion)
            {
                // 只允许刷区域外的任务/兴趣点：兜底也必须在区域外，不能再吸附到城区区块里
                if (TryFindOutsideRegionFallback(center, mapRadius, newRange, footprint, out Vector2 outsidePoint))
                {
                    fallback = outsidePoint;
                }
            }
            else
            {
                // 兜底吸附必须仍在空气墙活动圆内：相邻区块过滤会把最近区块挑到远处，不能因此落到墙外
                float wallLimit = Mathf.Max(0f, mapRadius - 5f - newRange);
                if (RegionController.TrySnapMissionToBlockCenter(center, footprint, out Vector2 snappedCenter, center, wallLimit)
                    && FitsAirWall(snappedCenter, center, mapRadius, newRange))
                {
                    fallback = snappedCenter;
                }
            }
            pos = fallback.ToVector3();
            if (!outsideRegion) RegionController.MarkBlockOccupied(pos);
            return false;
        }

        /// <summary>区域外兜底落点：从外圈向内圈按固定方向环扫，取第一个在空气墙内、不与已有点重叠且在区域外的点。
        /// <para>纯确定性扫描（不耗随机流），两端结果一致。</para></summary>
        private bool TryFindOutsideRegionFallback(Vector2 center, int mapRadius, int newRange, Vector2Int footprint,
            out Vector2 point)
        {
            point = center;
            float margin = footprint.x > 0 && footprint.y > 0
                ? Mathf.Max(footprint.x, footprint.y) * 0.5f
                : newRange;
            float maxRadius = Mathf.Max(0f, mapRadius - 5f - newRange);
            const int Rings = 16;
            const int Sectors = 24;
            for (int r = Rings; r >= 1; r--)
            {
                float radius = maxRadius * r / Rings;
                for (int s = 0; s < Sectors; s++)
                {
                    float angle = s * Mathf.PI * 2f / Sectors;
                    Vector2 candidate = center + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * radius;
                    if (RegionController.Contains(new Vector3(candidate.x, 0f, candidate.y), margin)) continue;
                    if (!FitsAirWall(candidate, center, mapRadius, newRange)) continue;
                    if (IsOverlapWithExistingPoints(candidate, newRange)) continue;
                    point = candidate;
                    return true;
                }
            }

            return false;
        }

        /// <summary>落点连同任务半径是否在地图中心为圆心、空气墙半径（CameraSize / 2）以内。</summary>
        private static bool FitsAirWall(Vector2 point, Vector2 center, int mapRadius, int range)
        {
            return Vector2.Distance(point, center) + range <= Mathf.Max(mapRadius - 5, range);
        }

        /// <summary>
        /// 在 <paramref name="searchRange"/> 这个半径要求下找一个可用点：网格采样 → 边界/占位校验 → 取最平坦。
        /// <para>半径只决定"这次要求多空"，不写任何全局状态 ⇒ 可被 <see cref="TryGenerateNewMissionPoint"/> 反复调用。</para>
        /// </summary>
        bool TryFindPoint(Vector2 center, int mapRadius, Vector2 statrPoint, int searchRange, int missionSize,
            System.Random rnd, Vector2Int footprint, bool outsideRegion, out Vector2 bestPoint)
        {
            bestPoint = default;
            // 步骤1：将地图划分为网格，保证均匀分布（网格大小为"最小安全间距"）
            float gridSize = searchRange * 2; // 新点与其他点的最小安全间距（避免相切）
            int gridCount = Mathf.CeilToInt(mapRadius * 2 / gridSize); // 网格数量
            if (gridCount < 1) return false;

            // 收集多个符合条件的候选点，然后选最平坦的
            const int candidateCount = 4;
            List<Vector2> candidates = new(candidateCount);

            for (int attemptCount=0; attemptCount < 100 && candidates.Count < candidateCount; ++attemptCount)
            {
                float gridX = Mathf.Clamp(RandomUtils.Range(rnd, 0, gridCount) +0.5f + RandomUtils.Range(rnd, -0.3f, 0.3f),0.5f, gridCount-0.5f) * gridSize;
                float gridY = Mathf.Clamp(RandomUtils.Range(rnd, 0, gridCount) +0.5f + RandomUtils.Range(rnd, -0.3f, 0.3f), 0.5f, gridCount - 0.5f) * gridSize;
                var candidatePos = statrPoint+ new Vector2(gridX, gridY);
                Vector3 candidateWorld = new(candidatePos.x, 0f, candidatePos.y);
                // 落进区域内的任务点吸附到能容纳其占地矩形的最近区块中央；找不到合适区块就丢弃该候选，避免压进 20×20 区块盖住路面
                if (!outsideRegion && RegionController.Contains(candidateWorld, 0f))
                {
                    // 吸附只能在空气墙活动圆内挑区块：相邻过滤不能再把任务点带到墙外
                    float snapLimit = Mathf.Max(0f, mapRadius - 5f - searchRange);
                    if (!RegionController.TrySnapMissionToBlockCenter(candidatePos, footprint, out Vector2 blockCenter, center, snapLimit)) continue;
                    candidatePos = blockCenter;
                    candidateWorld = new Vector3(candidatePos.x, 0f, candidatePos.y);
                }
                float regionMargin = missionSize;
                if (outsideRegion && footprint.x > 0 && footprint.y > 0)
                {
                    regionMargin = Mathf.Max(footprint.x, footprint.y) * 0.5f;
                }
                bool regionOk = outsideRegion
                    ? !RegionController.Contains(candidateWorld, regionMargin)
                    : RegionController.AllowsMission(candidatePos, missionSize, footprint);
                if (FitsAirWall(candidatePos, center, mapRadius, searchRange) //没超出地图范围
                    && !IsOverlapWithExistingPoints(candidatePos, (int)(searchRange*(100- attemptCount) /100f))//没和其他占地点（任务/兴趣点/地表占地圆）相交
                    && regionOk)//区域规则：兴趣点/场景点避开城区；任务点在城内按占地尺寸判断
                {
                    candidates.Add(candidatePos);
                }
            }

            if (candidates.Count == 0) return false;

            // 选最平坦的点：在候选点周围采样高度，计算标准差
            bestPoint = candidates[0];
            float bestFlatness = float.MaxValue;
            int sampleStep = Mathf.Max(2, searchRange / 4); // 采样间距

            foreach (var point in candidates)
            {
                float mean = 0;
                int sampleCount = 0;
                // 从 -range/2 到 +range/2 范围内均匀采样
                for (float dx = -searchRange * 0.5f; dx <= searchRange * 0.5f; dx += sampleStep)
                {
                    for (float dy = -searchRange * 0.5f; dy <= searchRange * 0.5f; dy += sampleStep)
                    {
                        mean += TerrainUtils.WSToHeight(point + new Vector2(dx, dy));
                        sampleCount++;
                    }
                }
                mean /= sampleCount;

                float variance = 0;
                for (float dx = -searchRange * 0.5f; dx <= searchRange * 0.5f; dx += sampleStep)
                {
                    for (float dy = -searchRange * 0.5f; dy <= searchRange * 0.5f; dy += sampleStep)
                    {
                        float h = TerrainUtils.WSToHeight(point + new Vector2(dx, dy));
                        variance += (h - mean) * (h - mean);
                    }
                }
                variance /= sampleCount;

                if (variance < bestFlatness)
                {
                    bestFlatness = variance;
                    bestPoint = point;
                }
            }

            return true;
        }

        /// <summary>
        /// 候选点是否与"已占用的地方"相交。两张表都查：
        /// <para>① <see cref="missionCreatPoints"/>（已生成的任务点 / 兴趣点）</para>
        /// <para>② <see cref="_areaCircles"/>（地表占地圆：巨型悬崖等，由 <see cref="RefreshAreaCircles"/> 现读缓存）</para>
        /// </summary>
        bool IsOverlapWithExistingPoints(Vector2 candidatePos, int newRange)
        {
            foreach (var existing in missionCreatPoints)
            {
                // 如果横坐标、纵坐标差值已超过半径和，直接跳过（减少距离计算）
                float dx = Mathf.Abs(candidatePos.x - existing.Pos.x);
                float dy = Mathf.Abs(candidatePos.y - existing.Pos.y);
                float sumRadius = newRange + existing.Range+5;//至少间隔5
                if (dx > sumRadius || dy > sumRadius)
                {
                    continue;
                }

                float distance = Vector2.Distance(candidatePos, existing.Pos);
                if (distance < sumRadius)
                {
                    return true;
                }
            }

            // 地表占地圆（巨型悬崖等）：同一套"圆心距 < 半径和 + 5"
            for (int i = 0; i < _areaCircles.Count; i++)
            {
                TerrainUtils.AreaCircle circle = _areaCircles[i];
                float circleSumRadius = newRange + circle.Radius + 5f;
                float dx = Mathf.Abs(candidatePos.x - circle.Center.x);
                float dy = Mathf.Abs(candidatePos.y - circle.Center.y);
                if (dx > circleSumRadius || dy > circleSumRadius)
                {
                    continue;
                }

                if (Vector2.Distance(candidatePos, circle.Center) < circleSumRadius)
                {
                    return true;
                }
            }

            // ③ 共享"已占圆"（TerrainUtils.ReservedCircles）：本类自己登记过的那份，也有别的生产者
            //   （如铁轨走廊）登记的 ⇒ 同一套"圆心距 < 半径和 + 5"
            IReadOnlyList<TerrainUtils.AreaCircle> reserved = TerrainUtils.ReservedCircles;
            for (int i = 0; i < reserved.Count; i++)
            {
                TerrainUtils.AreaCircle circle = reserved[i];
                float circleSumRadius = newRange + circle.Radius + 5f;
                if (Mathf.Abs(candidatePos.x - circle.Center.x) > circleSumRadius
                    || Mathf.Abs(candidatePos.y - circle.Center.y) > circleSumRadius)
                {
                    continue;
                }

                if (Vector2.Distance(candidatePos, circle.Center) < circleSumRadius)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 现读 <see cref="TerrainUtils.AreaCircles"/>（地表占地圆：巨型悬崖等）到本地缓存。
        /// <para>纯数据列表就是"当前还活着的占地集合"：石头被 <c>RockCoverDestructor</c> 清除后会自动从里面消失，
        /// 所以这里每次都重读，不需要事件、也不需要在别处维护副本。</para>
        /// <para>本类只认"圆"，不认识是谁放的、也不需要引用地形生成器所在程序集。</para>
        /// </summary>
        void RefreshAreaCircles()
        {
            int before = _areaCircles.Count;
            _areaCircles.Clear();
            IReadOnlyList<TerrainUtils.AreaCircle> circles = TerrainUtils.AreaCircles;
            for (int i = 0; i < circles.Count; i++)
            {
                _areaCircles.Add(circles[i]);
            }
            if (_areaCircles.Count != before)
            {
                NetSyncLog.LoadLog("任务", $"[任务点] 地表占地圆：{before} → {_areaCircles.Count}（石头被清除的话这里会减少）");
            }
        }



        /// <summary>
        /// 【联机】按世界坐标（0.1m 量化）排序后赋 <c>netOrder</c>。
        /// <para>用于 <see cref="MissionInitMode.FindFromScene"/>：<c>FindObjectsByType</c> 的顺序两端不保证一致，
        /// 而场景预置任务的位置由场景决定 ⇒ 位置才是跨端稳定的排序键（量化是为了吃掉浮点抖动）。</para>
        /// <para>⚠ 只决定"赋值顺序"，**不改动 <paramref name="list"/> 本身**（下游 main/subTask 分类依赖原顺序）。</para>
        /// </summary>
        static void AssignNetOrdersByPosition(List<MissionBase> list)
        {
            if (list == null || list.Count == 0) return;

            var sorted = new List<MissionBase>(list);
            sorted.Sort((a, b) =>
            {
                Vector3 pa = a.transform.position, pb = b.transform.position;
                int c = Mathf.RoundToInt(pa.x * 10f).CompareTo(Mathf.RoundToInt(pb.x * 10f));
                if (c != 0) return c;
                c = Mathf.RoundToInt(pa.z * 10f).CompareTo(Mathf.RoundToInt(pb.z * 10f));
                if (c != 0) return c;
                return Mathf.RoundToInt(pa.y * 10f).CompareTo(Mathf.RoundToInt(pb.y * 10f));
            });
            for (int i = 0; i < sorted.Count; ++i) sorted[i].netOrder = i;
        }

        /// <summary>【联机】按 <c>netOrder</c> 找本地任务实例（任务量小，线性查找足够）。</summary>
        public MissionBase FindByNetOrder(int order)
        {
            if (missions == null) return null;
            for (int i = 0; i < missions.Count; ++i)
            {
                if (missions[i] != null && missions[i].netOrder == order) return missions[i];
            }
            return null;
        }

        /// <summary>战斗统计**唯一写入口**（其他层统一走 <c>BattleEventBus.AddBattleDataItem</c>）。
        ///
        /// <para>▍这里同时兜三层防御（2026-10-13 修越界后保留）：<paramref name="playerIndex"/> 越界 ⇒ 就地补行；
        /// 行是 null ⇒ 补一份默认表；<paramref name="name"/> 不在表里（新增统计项忘了进 <c>DefaultBattleData</c>）
        /// ⇒ 先建 0 再累加。原来这三条都会抛（越界 / 空引用 / <c>KeyNotFoundException</c>），
        /// 而它们的来源是"远端消息"，抛出去等于整条消息处理失败。</para>
        /// <para>▍正常路径下表长已由 <c>TaskManager.EnsureBattleDataSize</c>（名单重建时）对好，这里只是兜底。</para>
        /// </summary>
        public void AddBattleDataItem(int playerIndex, string name)
        {
            if (root == null || string.IsNullOrEmpty(name) || playerIndex < 0) return;
            if (root.BattleData == null) root.BattleData = new();

            // ⚠ 只能补到 playerIndex 本身：'players.Count' 在这一层看不到，正常对齐由 EnsureBattleDataSize 负责
            while (root.BattleData.Count <= playerIndex) root.BattleData.Add(new(TaskManager.DefaultBattleData));

            var dict = root.BattleData[playerIndex];
            if (dict == null)
            {
                dict = new(TaskManager.DefaultBattleData);
                root.BattleData[playerIndex] = dict;
            }

            if (!dict.ContainsKey(name)) dict[name] = 0;
            ++dict[name];
        }


        private void OnDrawGizmosSelected()
        {
            // 非运行期 root 未初始化，下面要用 MapSize/CameraSize，直接返回避免空引用
            if (root == null) return;

            if (missionCreatPoints!=null)
            {
                for (int i = 0; i < missionCreatPoints.Count; ++i)
                {
                    Gizmos.color = Color.blue;
                    Gizmos.DrawWireSphere(missionCreatPoints[i].Pos.ToVector3(), missionCreatPoints[i].Range);
                    Gizmos.color = Color.yellow;
                    Gizmos.DrawWireSphere(missionCreatPoints[i].Pos.ToVector3(), missionCreatPoints[i].Range + 5);
                }
            }
            Gizmos.color = Color.green;
            Vector3 center= new Vector3(root.MapSize / 2,30, root.MapSize / 2);
            float range = root.CameraSize / 2;
            for (int i = 0; i < 36; ++i)
            {
                Gizmos.DrawLine(
                    center + new Vector3(Mathf.Sin(Mathf.PI / 18 * i) * range, 0, Mathf.Cos(Mathf.PI / 18 * i) * range),
                    center + new Vector3(Mathf.Sin(Mathf.PI / 18 * (i + 1)) * range, 0, Mathf.Cos(Mathf.PI / 18 * (i + 1)) * range)
                );
            }
        }

    }
}
