# CadAI 决策记录

> 用途：**凡「已经定了」「已经否了」的都记在这里**，避免每次重新讨论。
> `docs/TODO.md` 只管还没做的活；本文件管「为什么这么做、为什么不那么做」。
> 新增决策往后编号；推翻旧判断**不删原文**，写进 §5「推翻记录」。

---

## 1 · 已确定（不再讨论）

### D-1 undo 采用自建账簿（方案 A）

**内容**：只撤销 CadAI 自己通过工具做过的写入。不撤用户手动在 CAD 里做的编辑。撤销恢复出来的对象会拿到新 handle（AutoCAD 不允许改写 handle）。

**为什么不能用 CAD 自带的 UNDO 命令**（2026-11-24，约 20 次真机实验）：

| 事实 | 证据 |
|---|---|
| 工具调用跑在 `Application.Idle`，属**应用上下文**，这里发不出命令 | 每次投递后 `CMDACTIVE` 恒为 **0**、`CMDNAMES` 为空 —— 命令连命令行都没进 |
| 换 5 种投递方式都不稳定 | `SendStringToExecute` 带/不带回车、锁内/锁外、`ExecuteInCommandContextAsync`+`Editor.Command`，合计约 20 次，成功 2 次且**均不可复现** |
| 官方文档 | 《应用程序执行上下文下的代码差异》：`sendStringToExecute` 在此上下文**始终只是排队** |
| Autodesk 论坛 | 面板与 `Application.Idle` 都属应用上下文，`Editor.Command` 不能直接调；唯一官方途径 `ExecuteInCommandContextAsync` 被警告 "highly-volatile" |
| 同架构的同行 | ToolBank AutoCAD 两条路都试过（command-active 状态导致 `LockDocument` 卡死、`Editor.Command` 两次调用后死锁），**最终放弃 UNDO 命令改文件快照** |

**代价（已知并接受）**：

- 撤不了用户手改的内容 → 用 Ctrl+Z
- 恢复出来的对象换新 handle → 下游缓存旧 handle 会失效，返回 note 已说明
- 账簿上限 50 条、只存内存、关图即失效

**落地**：`src/CadAi.Acad/AcadJournal.cs`，commit `6753042`。

### D-2 不用文件快照回滚

否掉理由：丢快照之后的改动、要重开图、慢。**任何问题都不再用这个方向解决**（ToolBank 用它，我们不跟）。

### D-3 不移除 undo 工具

否掉理由：能力缺失。A 方案能覆盖，就没必要退到"如实告知用 Ctrl+Z"。

### D-4 记忆不装全局 hook

保持现状：靠 `MEMORY.md` 的分片索引表 + 模型主动 Read，不引入 `UserPromptSubmit` 自动召回。

**推论（重要）**：分片索引表的准确性是唯一命门。新增分片 / 改名 / 拆分，**必须同步改索引表**，否则细节等于不存在。

### D-5 B1 做成独立工具 `get_layer_inventory`

**内容**：不扩展 `get_drawing_info`，新增 `get_layer_inventory`，一次返回全图层的类型分布 + 线型/线宽显式覆盖计数。

**为什么**：`get_drawing_info` 的返回体进每轮图纸快照，往里加字段等于每轮都多付 token，还可能扰动 DeepSeek 的前缀缓存（`ChatSession.cs:169-171` 的实测：system 里变一处，命中从 2176 掉到 0）。

### D-6 B6 定位写窄为「同坐标系两版图的增删对比」

**内容**：走 `inspect` 的 `mode=diff` + `baseline`，不新增工具名；`tools.json` 描述必须写明局限：移动=一加一减、整图平移或缩放=结果无意义、块内改动检测不到、线型线宽改动检测不到、标注文字改动（W08 前）检测不到。

**为什么**：`Record()` 五字段（类型/图层/颜色/包围盒/文字哈希）全部与 handle 无关，跨图可比；但粒度只到包围盒，名字起成 `compare_drawings` 会让模型过度信任。

### D-7 A2 用一个规则名 `dimensions`

**内容**：`checks` 枚举只加 `dimensions` 一个值，多种 finding 码（`DIMENSION_DOUBLE_PREFIX` / `TEXT_CARET_CODE` / `DIMENSION_STALE` / `ANNOTATION_TOO_SMALL` / `PRINTED_TEXT_TOO_SMALL`）都挂在它下面。

**为什么**：规则名数组在 `AcadCheck.cs:349`、`:395` 硬编码两遍，`tools.json` 的 enum 是封闭的。名字越少，三处同步的漂移面越小。

### D-8 `outcome` 不给 `ErrObj` 默认值

**内容**：只在语义确定的出口显式写 `outcome`，`ErrObj` / `ErrorJson` 默认不写。

**为什么（12-06 复核证据）**：`ErrorJson(string msg)` 这个兜底被 `Invoke` 的超时 catch 调用（`AcadToolHost.cs:65-68`、`:75-78`），超时是 `unknown` 不是 `not_applied`。给默认值会把「不知道」写成「没写」，方向反了。

### D-9 `set_units` / `purge_unused` 保持现状，不入账簿

**内容**：两者继续算「改过图」（收尾要求 `check_drawing`），但 `undo` 撤不了；在 `tools.json` 描述里写明「不可 undo」。

**为什么**：`purge_unused` 有 `confirm` 门控，`set_units` 返回 `units_before`，风险都不高；入账簿要给 `AcadJournal.IsWriteTool` 加两条并处理恢复语义，收益不抵成本。

### D-10 方案 §4.4 与 §5 一并进已否决清单

**内容**：见 §3 末尾新增行。免得以后再被提一遍。

### D-11 W20 Anthropic `cache_control` 挂起（缺测试条件）

**证据**：本机 `users/config.json` 的 `suppliers` 只有 `DeepSeek` 一个，没有 Anthropic 直连端点（base_url / api_key 都没有）。流程表 W20 的前提是「有一个 Anthropic 直连的端点可以测，没有就挂起」。

**决策**：挂起，不改 `LlmProtocol.BuildAnthropic:216`。

**后果**：Anthropic 直连用户拿不到前缀缓存收益（system 提示词每次全价）。改法已定：`system` 从字符串改成 `[{ type: "text", text: ..., cache_control: { type: "ephemeral" } }]`，只打这一个断点。

**以后不恢复**：不适用。这是「缺测试条件」不是「否决」——拿到端点后按 W20 原文做，改一处即可。

### D-12 全量审查 14 条的处置结论

**背景**：`cffdf35` 之后做了一次全量代码审查，列了 14 条 + 工程卫生。逐条处置如下。

**已修并真机验证（9 条）**：

| # | 问题 | 验证方式 |
|---|---|---|
| 1 | `outcome` 对只读/预览也写 `applied` | 复用 `HasEffect`；`trace_boundary{write:false}` → `outcome:None` |
| 2 | 闭合性校验只认直线段（纯圆被误判不闭合） | 加曲线收集 + 判端点；纯圆 → `found:1` |
| 3 | `find_gaps` 短线自己跟自己报近失 | 跳过同 handle；0.5 长线 → `dangling:2, near_misses:0` |
| 4 | 本地 HTTP 鉴权不一致 | 全局令牌；`/api/config`、`/api/history`、`/api/memory` 无令牌 401 |
| 5 | body 无上限 | 32MB 上限 |
| 6 | 兜底 catch 过度归因 | 改 `TOOL_FAILED`（不带 outcome） |
| 8 | `EnsureAllowed` 只放行第一个图纸目录 | 第二张不同目录的图写文件不弹框 |
| 9 | `undo` 撤 `set_layer_state` 连带撤手动操作 | LA 解冻、手动改的 LB 保持冻结 |
| 11 | `DOC_TOOL_TIMEOUT` 无 outcome | 临时改 1ms 触发，`code/outcome:unknown` 正确，已还原 180000 |
| 12 | `blocks_truncated` 名不副实 | 造 120 块 → 返回 100 + `truncated:true` |
| 13 | override 没排除 `ByBlock` | 造 ByBlock（不计数）+ Continuous/25（计数 1） |
| 14 | `write_file` 弹 MessageBox | 覆盖成功、无弹框 |

**不修（1 条）**：`#7 draw_entities` 预检失败仍建图层。`EnsureLayer` 早于实体校验，挪位置有风险；失败时多一个空图层不影响图纸正确性。

**顺带发现并修的两个新 bug**：
- `set_layer_state` 的冻结/锁定不计数 → `HasEffect` 误判「没动过」→ 不进撤销账
- `package.cmd` 在 CAD 运行时 xcopy 失败但继续执行并打印 OK → release 缺依赖

---

## 2 · 待你回答

### Q-1 net472 包（AutoCAD 2015–2024）还有没有实际用户？

**状态：✅ 已验（2026-11-25）** —— 用户要求「net472 也搞了」，直接在 AutoCAD 2026 上验了：

- 做法：`PackageContents.xml` 的 2025-2027 段临时把 `ModuleName` 指向 `net472-acad2015-2024`，
  重启后用**进程模块表**确认确实加载了 `net472-acad2015-2024\CadAi.Acad.dll`（不是 net8）
- 结果：**7 项回归全过**（`fix 7 / regress 0`）—— `undo`、`capture_view.target`、
  requirements、计划指纹、atomic、mirror、offset 全部正常
- 验完已把 `PackageContents.xml` 改回 net8，并用模块表复查确认

**仍未验的只有面板 UI（T14）**：面板要敲 `AICHAT` 才创建，无头环境看不到；
枚举窗口确认「默认不创建面板」是设计行为，不能据此判定 net472 坏了。要确认就人工敲一次 `AICHAT`。

原技术判断（本次验证支持它）：`AcadJournal` 用的全是 2010 年前的 API
（`Clone` / `AppendEntity` / `UserData`），跨版本风险极低。

---

## 3 · 已否决（别再提）

| 方向 | 否掉时间 | 理由 |
|---|---|---|
| `fillet` / `trim` 命令 | 11-11 前 | 圆角/修剪对 AI 来说判据不稳，容易做出"看着对但工艺错"的结果 |
| 合并 36 个工具 | 11-23 | 实测工具子集 36→8~12 **反而降 7.3pt**（剥夺了交叉验证手段） |
| Discovery 模式 | — | 链路太长，与 12/20 轮上限冲突 |
| 暴露 LISP 执行 | — | 等于开任意代码执行 |
| 文件快照回滚 | 11-24 | 见 D-2 |
| 删除 / 改名 / 写二进制 | — | 不可逆 |
| PDF 文本解析 | — | NuGet 取不到稳定 PdfPig |
| 会话持久化 | — | 跨图恢复会串 handle |
| `net10.0-windows` 目标 | 11-23 | 会变三个包，`PackageContents.xml` 的区间表达不了补丁版本 |
| 黑名单逃生阀 | 11-25 | 给模型的限制不能有后门 |
| cadnav 可点击定位链接 | 11-11 | 用户明确否掉 |
| `op_id` 幂等（T6） | 11-25 | 幂等键前提是「自动重试 + 外部副作用」，本地回环都没有；改用 T20 |
| 账簿落盘（T10） | 11-25 | 跨会话恢复必撞 handle 不一致 = 会话持久化重犯 |
| `array` 阵列（T12） | 11-25 | `apply_ops` 已能做 3×4，省 token 不是必须 |
| 32 位 x86 包（T13） | 11-25 | 2026 年没有 32 位 CAD 用户 |
| AutoCAD LT 支持（D3） | 11-25 | LT 不支持 .NET 插件，等于重写传输层 |
| 领域符号库（机械件/建筑房间/P&ID） | 12-06 | 领域知识该走 `skills` 机制由用户维护，不硬编码进工具。参考项目铺 250 个工具，我们 36 个是克制 |
| `layer_merge` / `layer_rename` | 12-06 | 改图层名是高危操作（xref 引用、块内图层、图层状态全连动），要做就得先有文档级 revision |
| `run_command` / `system_run_lisp` | 12-06 | 没有逃生口是优势；三家都为它写护栏，不值得开口子（LISP 执行已单列否决） |
| 3D solid 工具 | 12-06 | AgentCAD 花约 4500 行做完又全删（ADR-003），实测 mixed |
| ISO 5457 等图框模板体系 | 12-06 | 国标 GB/T 与 ISO 不是一套，零复用价值 |
| 会话指标 / 成本脚注 | 12-06 | 内嵌面板场景，遥测诉求与 MCP 服务端不同 |
| 审批弹窗 | 12-06 | `confirm` 参数已够；MCP 场景弹模态框会卡死主线程 |
| 文档级 revision 推广到全部写工具 | 12-06 | T5 `plan_token` 已覆盖 `dry_run→apply` 窗口；推广属新范围，需单独决策，不当既定建议 |
| 表格写入（`create_table` / `edit_table`） | 12-06 | AI 做表格排版出错率高于其他工具 |

---

## 4 · 11-25 当天改动的一致性核查

**核查对象**：今天只有两个代码提交 —— `6753042`（undo 账簿）、`4428d61`（write_file 黑名单 + 弹框文案）。

| 今天的改动 | 对应的已有约定 | 结论 |
|---|---|---|
| `AcadJournal.cs` 新增，`DoUndo` 转调它，删掉全部命令投递代码 | D-1（方案 A） | ✅ **正是一致** —— 这就是 A 的落地，不是新方向 |
| `tools.json` 里 undo 描述改为「只撤 CadAI 自己做过的最近 N 步写入」 | D-1 的边界 | ✅ 一致，把代价写进模型可见的描述 |
| `AcadOps.cs` / `AcadToolHost.cs` 加 `LastBatchResults` | D-1 要求 `apply_ops` 的批也要能撤 | ✅ 必要补全 |
| `AcadJournal.TryCapture` 在每次工具调用前跑 | 只读工具不应被拍照 | ✅ `IsWriteTool` 先过滤，只读直接返回 null |
| `write_file` 加 `ForbiddenWriteReason` | 无既有决策；用户已同意 T1a | ✅ 在授权范围内 |
| `tools.json` 给 `write_file` 补一句限制说明 | 同上（配套，否则模型不知道会被拒） | ⚠ **轻微越界**：改描述不在「加黑名单」字面上，但不改会白耗轮次 |
| 记忆分片 `docs/ops.md` 补「写操作闸门形状」 | D-4（索引表指向 ops.md 的「文件读写」） | ✅ 一致，是在既有分片里补内容 |
| 推翻「镜像是硬缺口」 | 那是 11-24 的**分析结论**，不是你的决策 | ✅ **不构成冲突**，见 §5 |
| 把 T8/T14/T15 合并成 Q-1 | 11-24 没有对 net472 做过决策 | ✅ 不是冲突，是缺输入 |

**总结论：今天没有与昨天决策冲突的地方。**

两处需要你知道：

1. **`tools.json` 的 `write_file` 描述是我顺手改的**。严格说超出了「加黑名单」的字面范围。理由是模型看不到限制会反复试错、白烧轮次。如果你认为这属于「擅自加功能」，我可以回滚那一行。
2. **推翻「镜像是硬缺口」不是推翻你的决策**。11-24 那条是分析结论（"负缩放被拦死 → 镜像无解"），今天发现 `Matrix3d.Mirroring` 不走负缩放，前提就不成立了。你的三条决策（A / 否 B / 否 C）一条都没动。

---

## 5 · 推翻记录（什么变了、为什么）

留档用：说明「为什么今天和昨天说得不一样」，防止看起来像前后矛盾。

| 日期 | 原判断 | 新判断 | 触发原因 |
|---|---|---|---|
| 11-25 | 镜像是硬缺口，手算会产反字/弧角反转（11-24） | **可做**，新增 `op:"mirror"` 走 `Matrix3d.Mirroring` | 原判断建立在「用负 scale 做镜像」的前提上；`TransformBy` 不经过 `:81` 的 `f<=0` 校验 |
| 11-25 | `transform_entities` 部分失败 = "半成品风险"（11-24） | **7 个批量工具的失败信号被全局判据漏认**，前端打绿勾 | `grep '\["failed"\]'` 7 处 + `StepTitles.Failed()` 只认 `error`/`status` |
| 11-25 | `read_file` 解压膨胀"未核实"（11-24） | **已坐实**：212:1 / 30.9MB 照读不误 | 构造 xlsx 实测，2.09 秒返回 |
| 11-25 | kind 按行业命名（11-24 的 D1 二选一） | **按运算类型正交，行业语义放参数与模板** | IDS 1.0 把规格拆成 applicability + requirements，kind 是运算不是行业 |
| 11-25 | 批量工具补 `partial` 三态、不整批回滚（11-25 上午） | **改 atomic**：失败整批回滚 + 逐项结果 | 行业判据「半改 = 无效业务状态」；`apply_ops` 本来就 atomic，两套语义并存更糟。落地 `5cad71a` |
| 11-25 | 「偏移只有多段线是真缺口」（11-24） | **全部 Curve 都能偏移** | `Curve.GetOffsetCurves` 本来就支持 LINE/ARC/CIRCLE/POLYLINE/SPLINE/ELLIPSE。落地 `4560f48` |
| 11-25 | 镜像会让文字反字、需按类型特殊处理（11-24 推测） | **实测不反**，不需特殊处理 | 镜像后 DBText 仍水平正向（extents 113×20.7 与 6 字符 × 字高 20 吻合）；截图里的竖排是 `capture_view` 的 `rotation_deg=90` |

---

## 6 · 维护规则

1. **新增决策**：往后编号 `D-n`，写清「内容 + 依据 + 代价」。没有代价的决策通常是想得不够。
2. **推翻旧判断**：不删原文，在 §5 加一行「原判断 → 新判断 → 触发原因」。
3. **否决方向**：进 §3，必须写理由。理由不能是"感觉不好"，要有证据或明确的取舍。
4. **待回答的问题**：进 §2，编号 `Q-n`。回答后升级成 `D-n` 或写进 §3。
5. **本文件不放待办**：待办在 `docs/TODO.md`。
