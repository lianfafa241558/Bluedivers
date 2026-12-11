# 波次投放配置（人口 / 最低出现难度）

> 定案 2026-12-11。触发词：波次人口、pops、最低出现难度、Actor 元数据归属、EnemyActor 子类。

## 结论

- `Actor.Pops` 与 `Actor.MinSpawnDifficulty` **都放 `Actor`**。
- **不开** `EnemyActor : Actor` 子类、**不加** `IWaveUnit` 接口、**不进** `CampData_SO.UnitWeightCfg`。

## 判据：字段的取值跟谁变

- **不随阵营 / tier 变** → 提到 prefab（唯一位置 = `Actor`）；**随阵营变** → 留 `UnitWeightCfg`。
- `pops` 原本就在 `UnitWeightCfg`，因「每个条目重复填」被搬到 `Actor`（用户决策）。`minSpawnDifficulty` 同样不随阵营变 ⇒ 同一落点。

## 为什么不做「子类 + 接口」

1. 全仓 **0 个 `: Actor` 子类**。`Actor` 是玩家 / NPC / 敌人 / 道具共享的唯一通用组件，`GetComponent<Actor>()` 是各处锚点。
2. **双判据**：`type == Enemy` 与 `is EnemyActor` 并存。漏换组件的 prefab ⇒ `GetComponent<IWaveUnit>()` 为 null ⇒ 静默缺怪。
3. **失败模式退化**：现在是 `GetUnitPops` 的 `LogError + 按 1`（响亮）；改接口后要么保留同款兜底（零收益），要么静默跳过（更难查）。
4. **迁移成本**：300+ prefab 换组件；`MovedFrom` 只支持重命名 / 挪命名空间，**不支持基类换子类** ⇒ 字段值不保留，得写脚本迁移。
5. 单实现者接口 = 噪音：`GetComponent<EnemyActor>()` 与 `GetComponent<IWaveUnit>()` 等价，后者还慢。
6. 若将来敌人专属字段 ≥5~6 个，落点是 `EnemyController`（已存在的敌人专属组件），不是新子类。

## 条件显隐（只对敌人显示）

```csharp
[SerializeField][InspectorName("人口")]
[Compare("type", (int)UnitTypeEnum.Enemy, CompareOperate.Contain)]
private int pops;
```

- `CompareDrawer.ShouldDisplayField` 走 `serializedObject.FindProperty` ⇒ private + `[SerializeField]` 字段可当控制字段；
- `EditorOverride.ShouldDisplayField` 在每帧绘制前调用 ⇒ 全局 Inspector 生效；
- 用 `Contain` 而非 `Equal`：`UnitTypeEnum` 是位标志（Player=1 / Friend=2 / Enemy=4 …）。
- ⚠ 别用 `[Foldout("波次投放", true)]` 给 `pops` 分组：`foldEverything = true` 会把之后**所有**无 Foldout 的字段（`aimPoint` / `UseHpBar` / `HpHeight`）一起收进该组。要用就得把字段挪到属性区末尾，那会改动策划熟悉的 Inspector 顺序。

## 建池过滤（位置不能错）

- 过滤在 **`Awake` 建 `TierItemWeight` 时**（`WaveManager.BuildTierTables`），难度读 `FPSGame.Data.TaskState.Difficulty`（`TaskManager.SyncTaskState` 发布，房主下发、两端一致）。
- ⚠ **不能**在 `InitWaveUnits` 的 `while (remain > 0)` 里 `continue`：`remain` 不递减 ⇒ 死循环。
- 被筛空的 tier 不进 `TierItemWeight` ⇒ `TierWeight` 的 `ContainsKey(item.tier)` 条件自动排除它，不必另删。
- 没有 `Actor` 的 prefab 返回「通过」而不是剔除：留给 `GetUnitPops` 报「未配置人口」，避免静默消失。

## 空池兜底（必须）

`00Tools/IEnumerableUtils.WeightTake` 末尾是 `return list[0]` ⇒ 空列表抛 `ArgumentOutOfRangeException`，每波中断。

- 建完 `TierWeight` 必须 `if (TierWeight.Count == 0)` → `LogError` + `BuildTierTables(template, ignoreDifficulty: true)` 回落。
- ⚠ 兜底 **不能**写成「一条日志 + return」：那会让波次永久开不出来（卡关）。

## 运营通道

- `Tools/怪物编辑器`（`Assets/Editor/EnemyStatEditorWindow.cs`）已按 `Actor` 扫 `Assets/Resources/Prefabs/Enemy`；本轮加了「波次投放」区（人口 / 最低出现难度，走 `SerializedObject` 写 private 字段）。
- 规则化批量改写：继承 `Assets/Editor/PrefabBatchToolBase.cs`（扫描 → 预览 → 按 prefab 去重写入）。

## 难度序

`DifficultyEnum`：Normal=0, Hard=1, VeryHard=2, HardCode=3, Extreme=4, Insane=5, Torment=6, Lunatic=7。比较直接用 int；新增成员只能**追加末尾**（声明顺序即序列化值）。默认 0 = Normal ⇒ 不配就是全难度出现。

## 相关文件

- `Scripts/05UnitCore/Actor/Actor.cs` — `Pops` / `MinSpawnDifficulty` / `[Compare]`
- `Scripts/09Manager/Battle/WaveManager.cs` — `BuildTierTables` / `MeetsDifficulty` / 空池兜底
- `Editor/EnemyStatEditorWindow.cs` — `DrawWaveSpawn`
