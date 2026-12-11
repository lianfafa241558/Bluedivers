namespace FPSGame.Utils
{
    /// <summary>
    /// 派生随机流的**用途标识**。
    ///
    /// <para>▍为什么需要它：项目里原本只有"一条全局静态流"（<see cref="RandomUtils"/>）与"每局一条战斗流"
    /// （<c>BattleManager.BattleRandom</c>）。凡是**必须两端一致**的随机（地形、装饰物、谜题序列…）
    /// 只要共用同一条流，就会被"音效/弹孔/武器散布"这类无关系统推进游标 ⇒ 结果漂移。
    /// 改为"按用途派生独立流"后，各用途互不干扰。</para>
    ///
    /// <para>▍⚠ 枚举值一旦发布**不可修改**（改值会改变所有人的随机结果，导致联机两端对不上）。</para>
    /// </summary>
    public enum SeedStream
    {
        /// <summary>全局静态流本体（保留占位，不改动 <see cref="RandomUtils"/> 的行为）。</summary>
        RandomUtils = 0,
        /// <summary>每局战斗流（与 <c>TaskState.Seed</c> 同源，仅供检索用）。</summary>
        Battle = 1,
        /// <summary>地形高度图（噪声偏移）。</summary>
        Terrain = 2,
        /// <summary>地形装饰（覆盖石 / 树 / 石块）。</summary>
        TerrainDecor = 3,
        /// <summary>谜题序列（实际用 <c>Puzzle * 1000 + puzzleId</c> 细分）。</summary>
        Puzzle = 4,
        /// <summary>任务/兴趣点实体的**朝向角**（位置当细分键）—— 各端各摇一次会让同一实体朝向不同。</summary>
        MissionEntity = 5,
        /// <summary>战斗波次（实际用 <c>Wave * 1000 + 本局第几波</c> 细分，与 <see cref="Puzzle"/> 同一约定）。</summary>
        Wave = 9,
        /// <summary>波次的**单位构成**抽取（同样用 <c>WaveUnits * 1000 + 波序</c> 细分）。</summary>
        WaveUnits = 10,
        /// <summary>单个单位的**落点抖动/朝向**（同样用 <c>UnitPlacement * 1000 + 波序</c> 细分）。</summary>
        UnitPlacement = 11,
        /// <summary>敌人的 **AI / 技能随机**（用 <c>Ai</c> 派生一次、再按实体的 <c>NetId</c> 细分 ⇒ 每个单位一条独立流）。</summary>
        Ai = 12,
        /// <summary>**武器/战备开火的随机**（弹道散布、炮击落点）—— 用 <c>Weapon * 1000 + 战备ID</c> 细分。
        /// <para>▍为什么必须独立：轨道轰炸这类战备**各端各自执行一次**，散布/落点随机若不播种，两端就是两片不同的火海
        /// （2026-10-07 用户实测"武器发射相关的随机没有使用种子，导致轨道轰炸的战备没有成功同步"）。</para></summary>
        Weapon = 13,
        /// <summary>开局**天气**抽取。▍必须独立：天气原来抽全局战斗流，而那条流在开局被任务点/兴趣点生成等系统
        /// 推进到不同的位置 ⇒ 同一颗种子也抽出不同天气（2026-10-10 用户实测"一边晴一边雨"）。</summary>
        Weather = 14,
        /// <summary>**场景摆放生成器**的落点抖动/概率（<c>CreatOOPart</c> / <c>CreatSupple</c>）——
        /// 用 <c>SeedUtil.NewPlacementStream</c> 按生成器坐标细分 ⇒ 两端同落点同数量。</summary>
        PropSpawn = 15,
        /// <summary>**敌人死亡掉落数量**（<c>DieLoot</c>）—— 按单位 NetId 细分 ⇒ 两端掉落数量一致（零消息）。</summary>
        DieLoot = 16,
        /// <summary>**兴趣点（据点/营地）的落点与朝向**（<c>MissionController.InitInterestPoint</c>）。
        /// <para>▍必须独立：原来吃全局 <c>BattleRandom</c>，两端游标不同 ⇒ 据点落点分叉 ⇒ 据点里那些带
        /// <c>Actor</c> 的嵌套道具（wire / LightA / 油桶 / 燃料桶…）世界坐标不同 ⇒ **派生号（含出生坐标）全对不上**
        /// （2026-10-20 用 netid_map 双端对照实测：10 类道具 260+ 个实例两端坐标分叉）。</para></summary>
        InterestPoint = 17,
        /// <summary>**场景点（装饰点）的落点与朝向**（<c>MissionController.InitScenePoint</c>）—— 同上。</summary>
        ScenePoint = 18,
        /// <summary>**随机变体生成**（<c>RandomChildSpawner</c> 从候选预制体里抽一个挂到自己身下）。
        /// <para>▍为什么必须独立：这类"变体抽签"是**两端各跑一次、零消息**的静态同步，只能吃派生流；
        /// 若共用 <see cref="PropSpawn"/> 等已有流，别处多抽一次就会让同一宿主在两端抽到不同 prefab。</para></summary>
        VariantSpawn = 19,
        /// <summary>区域（城市/城镇/工厂）整体布局：落位、旋转角、围墙模块与预制体抽签、建筑填充。
        /// <para>▍必须独立：区域由两端各自生成、零消息静态同步，抽签顺序一旦和别处共用就会分叉。</para></summary>
        Region = 20,
    }

    /// <summary>
    /// 派生随机流的**唯一入口**：把一个"本局权威种子"派生成若干条互不干扰的独立随机线。
    ///
    /// <para>▍放这里的原因（已核实程序集方向）：本文件在 <c>00Tools/</c>（asmdef = <c>00_Utils</c>），
    /// 而 <c>00_Utils</c> 被 <c>08_Map</c> / <c>09_Managers</c> / <c>06_Gameplay</c> / <c>10_Effect</c> /
    /// <c>04_Data</c> 全部引用 ⇒ 一处定义、全项目可用。
    /// ⚠ 但 <c>02_Net</c> 的 <c>references</c> 是空的（看不见本程序集）⇒ 网络层不要直接用它。</para>
    ///
    /// <para>▍纯函数要求：<see cref="Derive"/> 不读时间、不读任何可变静态状态 ⇒ 任何端、任何时刻、同参同值。</para>
    /// </summary>
    public static class SeedUtil
    {
        /// <summary>从权威种子派生一条独立流的种子（同 seed + 同 purpose ⇒ 恒等）。</summary>
        public static int Derive(int seed, int purpose) => unchecked(seed * 31 + purpose);

        /// <summary>同上，purpose 用枚举表达（可读性更好）。</summary>
        public static int Derive(int seed, SeedStream stream) => Derive(seed, (int)stream);

        /// <summary>新建一条派生随机线。<paramref name="seed"/> = 0（未指定）时返回 null，由调用方自行回落到本地随机。</summary>
        public static System.Random NewStream(int seed, int purpose)
            => seed == 0 ? null : new System.Random(Derive(seed, purpose));

        /// <summary>新建一条派生随机线（枚举版）。</summary>
        public static System.Random NewStream(int seed, SeedStream stream) => NewStream(seed, (int)stream);

        /// <summary>【联机】按"**生成器所在位置**"取一条派生流（场景摆放的生成器两端坐标一致 ⇒ 两端同流）。
        /// <para>▍用途：**开场初始化窗**里那些"随机落点 / 随机概率"的场景生成器（<c>CreatOOPart</c> / <c>CreatSupple</c>）——
        /// 它们原来吃全局静态流 <see cref="RandomUtils"/>，两端落点不同；而生成物是在**战斗开始前**创建的
        /// ⇒ <c>Actor.Awake</c> 取的是**派生号**（含位置）⇒ 落点一分叉，号就跟着错。</para>
        /// <para>⚠ 位置量化到 0.1m（同 <c>ActorsManager.DerivedNetId</c>）；<paramref name="seed"/> = 0（单机 / 无权威种子）⇒
        /// 返回 null，由调用方回落到原来的本地随机。</para></summary>
        public static System.Random NewPlacementStream(int seed, SeedStream purpose, UnityEngine.Vector3 pos)
        {
            if (seed == 0) return null;

            int key = UnityEngine.Mathf.RoundToInt(pos.x * 10f) * 31 + UnityEngine.Mathf.RoundToInt(pos.z * 10f);
            return new System.Random(Derive(Derive(seed, (int)purpose), key));
        }
    }
}
