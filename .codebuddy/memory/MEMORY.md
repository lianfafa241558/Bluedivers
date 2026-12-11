# Bluedivers 记忆 · 热区 + 路由表

> **热缓存 + 目录。** 新知识写 `topics/*.md`；L0 ≤4000 / topic ≤8000，超了下沉；daily 不注入。改前重读；体检 `memory_gate.py`。

## 热区 1 · 协作红线
- 写脚本用 Python 3.12 放 `plans/`；改文件名/移动由用户手动；
- 口径：先结论+证据(文件:行)再列选项；诊断序 = 谁调它 → prefab 数值 → 逻辑
- ⚠ 编辑安全（覆盖 / 回写 / BOM / 换行符 / GUIStyle）→ `topics/editor-safety.md`
- ⚠ token 口径：全历史重发 ⇒ 五杠杆 → `topics/tooling.md`
- ⚠ Play 模式：进 Play 为读真实数据 ⇒ 数据到手即可导入/编译；日志走 `NetSyncLog`（默认关）
- ⭐ 伤害两口径 `DamageOrigin`(统计) / `DamageCaused`(显示·AI)；两套圆禁混存 → `topics/gameplay.md`
- ⭐ 命中集 `HittableLayers`=`ground|unit`=**0x49**；`UnitLayers(0x40)` 只是"在哪层"，拿它筛会漏挂 Default 的肢体

## 热区 2 · 环境
- Unity **2022.3.62f3** / URP 14.0.12 / C#9；单机 + 联机；随机源 `BattleRandom` + `SeedUtil.Derive`
- 副本 `D:\Pro\Bluedivers`、`D:\Project\RTSClient`；MCP hash 不稳 ⇒ 读 `mcpforunity://instances`
- ⚠ `Editor.log` 常被别的工程覆盖 ⇒ 别用它查编译
- `Lib/PEMaths.dll`：PEInt/PEVector3 = 米标量，换算后不可再运算

## 热区 3 · 编译验证（细则 → `topics/tooling.md`）
- ⭐ 首选**离线编译** `plans/offline_compile.py <asm>...`（免域重载）；新文件 ⇒ `tmp_compile_newfile.py`
- 经 Unity 须 **三证齐**：dll mtime + Console 0 error + `is_compiling:false`；假空转/假 meta ⇒ **反射核验**
- ⚠ 失焦时重编卡住 ⇒ 让用户聚焦 Unity；`read_console` 可能返回 0 条

## 路由表（按触发词读对应文件）
| 触发词 | 去哪 |
|---|---|
| asmdef / 命名空间 / 类型归属 / 搬 .cs | `topics/architecture.md` |
| 契约层 / 能力下沉 / BattleHub / 接缝判据 / 枚举序列化 | `topics/contract.md` |
| UI 开窗 / Wnd 槽 / 面板布局 / 素材选图 | `topics/wnd-slot.md` · `ui-wnd.md` |
| 家具身份/交互 / 任务 / 逻辑帧 / 存档 / 地形 | `furniture-identity.md` · `gameplay-world.md` · `terrain-render.md` |
| 战斗 / AI / 伤害管线 / 组件存活 | `topics/gameplay.md` |
| 虚拟碰撞体 / 命中部位数学 / 肢体 collider 预算 | `topics/virtual-collider.md` |
| 武器升级 / 模组 / WUD_ 通用池（禁复制） | `skills/weapon-upgrade/SKILL.md` §4.1 |
| 玩家 / 相机 / 武器子弹 / 战备 / 寻路 | `topics/gameplay-player.md` |
| 附加因素 / 任务点派发 / 选图附加图标 | `2026-11-21.md` · `2026-11-23.md` |
| 拦截火车 / 轨道 / 路基 / 炮塔 / 卫队 | `mission-intercept-*.md` |
| 联机总览 / KCPNet / 房间 / 掉线 / 连不上 | `topics/net.md` · `net-flow.md` · `net-connect.md` |
| 战斗同步 / 世界模型 / 种子 / 波次 / 消息号 CmdId | `topics/net-battle.md` · `net-battle-msg.md` |
| 波次人口 / 最低出现难度 / Actor 元数据归属 | `topics/wave-spawn-config.md` |
| NetId / 号段 / HostSpawn 4063 / 任务炮塔 / 列车 4067 弧长 | `topics/net-netid.md` · `net-spawn.md §7.2y` |
| 伤害同步 / DamageMsg / 谁该上报 / 双倍 / 起源 vs 直接来源 | `net-damage.md` · `net-damage-report.md` · `net-dup-damage.md` |
| 载具 4059（上下机）/ 4035（开火）/ 位姿 / 外观 | `topics/net-vehicle*.md` |
| PV 导演 / 自由相机 / 机位 / 落点生成 | `2026-11-26.md` |
| 编辑器 / Drawer / MCP / 编译验证 | `topics/tooling.md` |
| 粒子特效 / VFX 规范 / 材质坑 / 挂单位的持续特效（根留 loop PS） | `topics/vfx.md` |
| 人设 / 语气 / 诺亚设定 | `rules/人设.md` + `topics/persona.md` |
| 帧率 / GC 分配 / Profiler / 装箱 / 渲染剔除 | `topics/perf-gc-hunt.md` |
| 技术债 / 待改架构 | `Assets/Scripts/00Tools/TechnicalDebt.cs` |
| plans 脚本 / 历史原文 | `topics/plans-scripts.md` · `archive/` |

