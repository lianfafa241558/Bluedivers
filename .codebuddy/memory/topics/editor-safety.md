# 改文件 / 存资产的编辑安全红线

> 从 `MEMORY.md` 热区 1 下沉（2026-12-11）。这些坑的共同特征：**编译全过、git 可能只给一条 warning，但代码/资产已经坏了。**

## 1 外部编辑器会静默覆盖工作区文件

- 现象：编译还全过，文件内容被外部编辑器（另一个 IDE / MCP / 批量脚本）按内存旧值写回。
- 落法：大批改动收尾跑 `plans/audit_markers.py` + 逐行回查；单点优先 `replace_in_file`，批量 / 编码敏感才写字节级脚本。

## 2 MCP 存 prefab 会按内存旧值回写

- `LoadPrefabContents` + `SaveAsPrefabAsset` 会抹掉没碰的字段（已实测清空 `ImpactVfx` / `UseCollisionDirection`）。
- 落法：存完必 `git diff` 逐行核对；**单引用改动优先直接改 YAML**。见 `2026-11-02.md`。

## 3 引用体检别只看 YAML

- `{fileID, guid}` 里有 guid ≠ 引用有效：fileID 不存在 ⇒ 运行时就是 null。
- 判定用 `field == null` + `AssetDatabase.GetAssetPath` 两道，别只 grep guid。案例：2026-11-09 无人机战备。

## 4 BOM 与空白源文件

- BOM 用 `plans/add_bom.py`。
- **严禁** `open(p,'w').write(open(p).read())`：先截断后读 ⇒ 文件直接清空。
- **空 .cs 也是 0 error** ⇒ 改完跑 `plans/check_sources.py` 确认文件非空。

## 5 replace_in_file 会改换行符

- 可能把 LF 文件**整份写成 CRLF**（git 只给一条 warning）。
- 落法：改完核一眼换行符；`git diff --numstat` 不该出现"整文件重写"的行数。

## 6 EditorWindow 缓存的 GUIStyle 会被域重载还原

- 域重载后缓存的 `GUIStyle` 会变成默认空样式（黑字 / 字号 0 / clipping=Overflow），而 `_stylesBuilt` 标志照样是 `true`。
- 落法：缓存样式必须**哨兵自检**再重建（校验关键字段），别只信标志位。
