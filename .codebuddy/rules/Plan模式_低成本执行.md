---
description: Plan 模式低成本执行规则：主模型制定计划与验收，低成本子代理执行，免费额度不可用时降级到 hy4flash。
alwaysApply: true
enabled: true
provider: 
updatedAt: 2026-12-04T00:00:00.000Z
---

# Plan 模式：主模型计划与验收，子代理执行

仅当当前处于 Plan 模式，或用户明确要求“先计划再执行”时生效。

## 角色分工

- **主模型**：理解需求、缩小范围、冻结执行计划；执行后校验结果。
- `plan-executor-free`：默认执行代理，模型 `hy4flash-free`。
- `plan-executor-paid`：备用执行代理，模型 `hy4flash`，仅在免费额度或模型不可用时启用。
- 项目调研若需要，继续优先使用 `repo-researcher-free` / `repo-researcher-paid`。

## 流程

1. 主模型先给出可执行计划：目标、修改文件、边界、验证方式。
2. 计划未确认前，不执行修改。
3. 执行时把已确认计划原样交给 `plan-executor-free`。
4. 只有明确出现免费额度用完、限时免费不可用、`hy4flash-free` unavailable / quota / exhausted 时，才改用 `plan-executor-paid` 重试一次。
5. 其他执行错误不自动降级；原样报告。
6. 子代理返回后，主模型必须校验：
   - 需求覆盖情况
   - 实际 diff 与计划是否一致
   - 是否出现计划外改动
   - lints / 编译 / 测试等可用验证结果
7. 校验不通过时，主模型自己修最小补丁，或带着具体问题重新委派一次；不要让子代理自行扩范围。

## 禁止

- 禁止让同一个子代理既制定计划又验收结果。
- 禁止子代理修改计划外文件或执行 `git commit` / `git push` 等提交发布操作。
- 禁止用“模型不可用”以外的理由自动切到备用模型。
- 禁止在最终回复中声称已校验，除非实际看过 diff 或跑过对应检查。
