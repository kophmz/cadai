# CadAI 待办清单 v3（2026-11-25 复核 11-24 决策后修订）

> v2 的 23 项重排 → v3 按「11-24 已确定的决策」重新对齐：**发现 1 处重大遗漏、2 处判断要推翻**。
> **已定决策、已否决方向、推翻记录一律见 `docs/DECISIONS.md`**，本文件只管还没做的活。
> 口径：不写工期，只写「执行顺序 + 验收标准」。编号不复用。
> 标注：**[外部]** 成熟方案 ｜ **[代码]** 仓库事实 ｜ **[实测]** 本机跑过 ｜ **[决策]** 用户已定

---

## 0 · 你昨天（11-24）已经确定的事

这三条是边界，不在下面重新讨论。

| # | 决策 | 依据 | 状态 |
|---|---|---|---|
| **D-1** | **undo 走方案 A：自研账簿**，只撤 CadAI 自己的写入 | 应用上下文发不出命令（`CMDACTIVE` 恒 0，20 次实验成功 2 次且不可复现）；ToolBank 走文件快照后仍放弃了 UNDO 命令 | 已落地 `6753042` |
| **D-2** | **否掉方案 B（文件快照回滚）** | 丢快照之后的改动、要重开图、慢 | — |
| **D-3** | **否掉方案 C（移除 undo）** | 能力缺失，但当时认为 A 更优 | — |
| **D-4** | 记忆管理保持现状，**不装全局 hook** | 靠 `MEMORY.md` 索引 + 主动 Read | 已落地 |

**这三条划出的边界**：
- 凡「让撤销跨越手改 / 跨会话」的方案自动出局 → v2 砍 T10（账簿落盘）正确
- 凡「用文件快照解决任何问题」的自动出局 → 后续不要再提这个方向
- **A 的代价是明确的：撤不了手改、恢复对象换新 handle**，这已经写进工具描述，不再作为待办

---

## 1 · v2 清单的对照结果

### ✅ 一致的 3 处

| 项 | v2 判断 | 11-24 依据 |
|---|---|---|
| 砍 T12 array | 砍 | 「阵列不是新能力，`apply_ops` 已能做」 |
| 保留 T3 requirements | 保留 · P1 龙头 | 「`check_drawing` 无 `not_checked+reason`、无 requirements」 |
| 砍 T10 账簿落盘 | 砍 | 等于重犯「会话持久化」 |

### ⚠ 要推翻的 2 处

**① T11 镜像 —— 不是「硬缺口」，是「换个 API 就行」**

11-24 的结论是「负缩放双处拦死 → 镜像块参照无解」。那个结论建立在**用负 scale 做镜像**的前提上：

```csharp
// AcadWriteTools.cs:80-82
double f = a["scale_factor"]..., 
if (f <= 0) throw new Exception("scale_factor 必须大于 0");
ent.TransformBy(Matrix3d.Scaling(f, c));     // 负因子被拦
```

但 `TransformBy` 本身完全支持镜像矩阵：
```csharp
ent.TransformBy(Matrix3d.Mirroring(new Line3d(p1, p2)));   // 或 Mirroring(Plane)
```
新增 `op: "mirror"` 走这条路径，**天然绕开负缩放校验**，一行不用改 `:81`。

关于「文字反字」：`MIRRTEXT` 只影响 `MIRROR` **命令**，`TransformBy` 不改文字内容——`DBText` 只存位置和旋转角，字符由字体渲染。所以镜像后文字大概率**不会反字**，但这个必须在真机确认（可能是旋转角被镜像成反向，需要按类型修正）。

→ **T11 从「硬缺口、高成本」改为「可做，需真机验文字方向」**，成本降到 P2。

**② T16 偏移 —— v2 降级错了**

11-24 原话：「偏移**只有多段线是真缺口**」。是「真缺口」就该排进来。
`Curve.GetOffsetCurves(distance)` 对 Line / Polyline / Circle / Arc / Spline / Ellipse 都支持，不是只能做多段线。难点是自交时返回多条曲线、闭合多段线的内外判断。

→ **T16 提到 P2**，与 T11 同批。

### ❌ 重大遗漏：批量工具的「部分失败」被静默判成功

11-24 实测记了一行：「`transform_entities` 部分失败 → `succeeded:1 / failed:1`，**不中断不回滚**，只在 `errors` 里报 → 半成品风险真实」。

**但真实情况比这严重**。核对代码后发现：

```csharp
// StepTitles.cs:218  ——全局唯一的失败判据
var err = o["error"];
if (err != null && ...) return true;
var st = o["status"];
if (st != null && st == "error") return true;
return false;          // ← 只认这两个键
```

而 `Transform` 的返回体是（`AcadWriteTools.cs:131-139`）：
```json
{"op":"move", "succeeded":1, "failed":1, "errors":["A2: handle 不存在"]}
```
**没有 `error`、没有 `status`** → `Failed()` 返回 **false** → 前端显示绿勾、模型认为完成、图上留半成品。

`grep '\["failed"\]'` 一查，**7 处都是这个形状**：

| 位置 | 工具 | 全失败会怎样 |
|---|---|---|
| `AcadWriteTools.cs:135` | `transform_entities` | 绿勾 |
| `AcadWriteTools.cs:207` | `draw_entities` | **5 个全画失败 → 绿勾** |
| `AcadWriteTools.cs:513` | `delete_entity` | 绿勾 |
| `AcadExtraTools.cs:89` | `measure` 批量 | 绿勾 |
| `AcadExtraTools.cs:214` | `replace_text` | 绿勾 |
| `AcadCoordinateAnnot.cs:244` | `annotate_coordinate` | 绿勾 |
| `AcadOps.cs:122` | `apply_ops` | 绿勾 |

这不是「某个工具没回滚」，是**返回体契约不统一**：批量工具用 `failed` 计数表达失败，全局判据只认 `error`/`status`。两边从来没对上。

→ 立为 **T21**，与 T18 并列 P0。理由：它每天都在发生，而且直接打穿「改完了但没验证」这个核心痛点——模型连「有没有失败」都不知道，谈何验证。

---

## 2 · 新定稿的执行顺序

### P0 · 现状是错的（不是缺功能，是有 bug）

#### T21 批量写工具统一为 atomic ✅ 已闭合

commit `5cad71a`（2026-11-25）。32 条真机断言全过，`test_doctools` 25 项、`test_writefile` 18 条回归全过。

**方案在实施中被推翻一次**（原方案见 `DECISIONS.md` §5）：原打算「出口补 `partial` 三态，不整批回滚」。
比对行业判据后改掉：

> **"Use atomic semantics when a half-applied batch would leave data in an invalid business state."**
> **"phased validation"**：语法层先过，过了才进结构层——否则一个根因炸出几十条噪音。
> **"for orthogonal failures... describe all errors at once"**：handle 数组彼此正交，必须一次报全。

半改的图纸正是「无效业务状态」（用户看不出哪几处改了），所以取 atomic，与 `apply_ops` 一致。
`partial` 状态随之不需要了——atomic 之后只有 ok / error 两态。

**范围修正**：grep 到的 7 处里，`apply_ops` 已经是 atomic（`status:error` + `rolled_back`），
`measure` 是只读工具（`failed` 只表示「有些实体测不出量」）→ **实际改 5 个**。

**实现**：新增 `BatchWrite.cs`（预检两层 + 统一返回体），5 个工具改造；旧字段
`succeeded`/`created`/`deleted`/`changed_texts` 保留，向后兼容。

**验收**：`tools/test_batch_atomic.py` 32 条，核心是「失败时图上实体数不变」这类硬证据。

#### T18 `read_file` 解压上限 ✅ 已闭合

commit `c9303e9`（2026-11-25）。11 条断言全过，四项回归全过。

**实测（改前）**：压缩比 212:1、解压 30.9MB 的 xlsx → 2.09 秒照读不误，零拒绝。
`AcadXlsxTools.cs:180` 是 `XDocument.Load(entry.Open())`，全量进 DOM。

**修法**（业界三件套）：新增 `ZipGuard.cs` —— 解压前按中央目录声明的大小判三条（单条 >100MB /
总量 >300MB / 压缩比 >100:1）；读时再用 `CappedStream` 数一遍字节（声明的 Length 可以伪造）；
xlsx 的 4 处、docx 的 1 处 `entry.Open()` 全部走它。

**验收**：`tools/test_readfile.py` 11 条 —— 212:1 的炸弹拒、单条 124MB 的拒（命中单条上限而非比率）、
正常 xlsx/docx 放行且内容正确、拒绝时 detail 给足数字。

### P1 · 主体

#### T3 `check_drawing` 加 `requirements` ✅ 已闭合

commit `eeb3e8e`（2026-11-25）。32 条断言全过，四项回归全过，`routing_bench` 7 case 配对 p=1.000 零退化。

6 种正交 kind：`text_exists` / `text_value` / `count` / `property` / `measure` / `contain`
（`text_forbid` 用 `text_exists{max:0}` 表达，少一个 kind）。
判定六档 `pass / fail / unknown / unsupported / ambiguous / not_applicable`，**后四档不算通过**。
行业语义放参数与模板，**不按行业命名 kind**。

不传 `requirements` 时 `ok` 语义完全不变，只多 `coverage`；`coverage.fixed_checks` 把
「没请求」与「请求了没查成」（字体扫描抛异常）分开记。

新增 `AcadCheckRequirements.cs`；`tools/test_check_requirements.py` 32 条覆盖六种 kind 的正反例、
`unknown` 与 `fail` 分开、`ok` 语义不变、`violations` 带 handle、`range_seen` 给实测范围。

#### T4 提示词口径 ✅ 已闭合

同 commit。`Prompts.cs` 新增 4.10.2（怎么用 requirements）与 4.10.3（**unknown 说"没测到"，
不说"不合格"**——假失败比假通过更伤信任，用户会去改本来没问题的地方）。

### P2 · 补齐能力

| 编号 | 项 | 状态 |
|---|---|---|
| **T11** | `mirror` | ✅ `4560f48` 用 `Matrix3d.Mirroring`；**实测文字不反字**，不需按类型特殊处理 |
| **T16** | `offset` | ✅ `4560f48` 用 `Curve.GetOffsetCurves`，覆盖全部曲线类型（不只多段线） |
| **T5** | `plan_token` | ✅ `779adcb` 内容签名 + `ConditionalWeakTable`，自动存比对，不让模型传参 |
| **T7** | `regress.py` | ✅ `a9dfbcd` 7 步一键回归，`--reopen` 自动切目录 |
| **T20** | 写工具同参重复警告 | ✅ `779adcb` 只提醒不中止 |
| **T19** | `OnIdle` 重入观测 | ✅ `779adcb` 计数 + `AIDIAG` 输出，不改行为 |

### P3 · 按需 ✅ 全部闭合

| 编号 | 项 | 结果 |
|---|---|---|
| **T9** | 图层状态 / 字体入账 | ✅ `ad7b1b4` 全量快照 + **只恢复差异项**（用户没碰过的图层不会被误改回去） |
| **T17** | 旧记忆目录清理 | ✅ `ad7b1b4` 13 个文件（184K）移到 `_archive/`，工程根 `.workbuddy/` 清空 |
| **D4** | 同义语料 | ✅ **测出不需要补**（见下） |

**D4 的实测结论**：用真实对话问「把这两条线的交点倒个圆角」，模型的表现是——

1. 先 `get_drawing_info` + `get_selected_entities` 看现状
2. 指出图是空的、追问要动哪两条线
3. **主动说明**：「我这边没有直接发 `FILLET` 命令的通道，倒角我会按几何算：求出交点、按半径定切点、把两条线缩到切点、再画圆弧接上。效果和 FILLET 一致」
4. 还追问了「哪一侧」「保留哪一段」

结论：**模型完全理解这些词，还能自己给替代路径**。不需要补 207 命令名 + 1479 同义词——那反而是维护负担。

### Q-1 net472（AutoCAD 2015–2024）✅ 已验

把 `PackageContents.xml` 的 2025-2027 段临时指向 `net472-acad2015-2024`，
模块查询确认进程确实加载了 `net472-acad2015-2024\CadAi.Acad.dll`，然后跑完整回归：

**7 项全过**（`fix 7 / regress 0`）—— 覆盖到：

| 项 | 验证内容 |
|---|---|
| T8 | `undo` 与图层状态撤销在 net472 上正常 |
| T15 | `capture_view` 的 `target` 在 net472 上正常（mirror 测试第 8 步） |
| — | T3 requirements / T5 计划指纹 / T21 atomic / T11 mirror / T16 offset 全部正常 |

**T14（面板 UI/WebView2）无法自动验证**：面板要敲 `AICHAT` 才创建，
无头环境看不到；枚举窗口确认「默认不创建面板」是设计行为，不是 net472 的问题。
要确认就人工敲一次 `AICHAT` 看面板是否出来。

### 已砍（连同 v2 的）

`T6` op_id、`T10` 账簿落盘、`T12` array、`T13` x86、`D3` LT；
`T8`/`T14`/`T15` 合并为 **Q-1**：net472 包还有没有用户（见 `docs/DECISIONS.md` §2）。

---

## 3 · 一句话总结这次复核

> 11-24 定的方向（A 方案、砍 array、requirements 缺口）**v2 都对齐了**；
> 但 v2 把 **mirror 判重了**（换个 API 就能做）、把 **offset 判轻了**（真缺口）、
> 并且**漏了一条每天都在发生的 bug**：7 个批量工具部分失败时，全局判据认不出来，前端打绿勾。

---

## 4 · 口径

- 不写工期；判定「完成」的唯一标准是验收命令跑过、结果贴出来。
- 编号不复用（T2 断号永不复用）。
- 「已否决」不再重提：`fillet`/`trim`、合并 36 工具、Discovery 模式、暴露 LISP 执行、
  文件快照回滚、删除/改名/写二进制、PDF 文本解析、会话持久化、`net10.0-windows`、
  黑名单逃生阀、cadnav 链接、T6 op_id、T10、T12、T13、D3。

---

## 5 · v4 · 2026-12-06 优化方案落档（T22–T37）

> 来源：`docs/CadAI优化方案-20261205.md`（第五轮复核版）+ `docs/CadAI优化工作流程表-20261206.md`。
> 决策：`DECISIONS.md` D-5~D-10。**一步一个提交，验收不过不进下一步。**
> 开工前对照两份文档列改动点，收工前跑 `check_drawing`。

### 第一批（不需要真机验证前置）

| 编号 | 项 | W | 前置 | 验收标准 |
|---|---|---|---|---|
| **T22** ✅ | `get_entities_stats` 补长度汇总 | W03 | W02 | ✅ `d4c14c3`；15 项全过，`length_sum` 与 `measure` 一致、>200 层计数对得上、路由无退化 |
| **T23** ✅ | 拆开 `UNKNOWN`（7 个出口） | W04 | W02 | ✅ `9343976`；`test_error_codes.py` 12 项全过；4 个码需特殊环境，标未实测 |
| **T24** ✅ | `check_drawing` coverage 补空间维度 | W05 | W02 | ✅ 15 项全过；**实现调整**：视口不计入 `entity_count`（默认布局天生带视口，算进去会让每张正常图都报「布局未检查」），`viewport_count` 单列 |
| **T25** ✅ | `list_system_variables` | W06 | W02 | ✅ 15 项全过；7 个变量与 COM `GetVariable` 逐个一致；工具数 36→37；路由无退化 |
| — | 第一批收尾 | W07 | T22~T25 | 11 个脚本全过；路由对照 W02 基线；MCP `tools/list`=37 |

### 第二批

| 编号 | 项 | W | 前置 | 验收标准 |
|---|---|---|---|---|
| **T26** ✅ | A2①：`Dxf.TextOf` 认标注 | W08 | 验证序 1 | ✅ 13 项全过；验证序 1 结论：默认标注 `DimensionText` 是**空串**，用 `Measurement` 兜底；`replace_text` 跳过标注并报 `dimensions_skipped`；旧 snapshot 被拒未实测 |
| **T27** ✅ | A2②：两条标注文字规则 | W09 | T26 | ✅ 15 项全过；`DIMENSION_DOUBLE_PREFIX` / `TEXT_CARET_CODE` 都是 warning；`test_check_requirements.py` 8/7 已改 9/8 并全过 |
| **T28** ✅ | A1②：`outcome` 三态 | W10 | T23 + 验证序 2 | ✅ 10 项全过；验证序 2 真机：pick 卡住 → `unknown`、排队写工具 → `not_applied`；`retryable` 未做（方案里没列） |
| **T29** ✅ | `get_layer_inventory` | W11 | T22 | ✅ 12 项全过；实体数与 `get_drawing_info`、类型分布与 `get_entities_stats` 逐个对账一致；工具数 37→38 |
| **T30** ✅ | `get_block_inventory` | W12 | W02 | ✅ 13 项全过；属性值与 query_entity 逐个一致；块名走 DynamicBlockTableRecord；动态块**已实测**（Sample/zh-CN/Dynamic Blocks/Annotation - Metric.dwg：10 个引用全 dynamic，块名真实无 *U） |
| **T31** ✅ | xref 状态补全 | W13 | W02 | ✅ 15 项全过；三条验收全过；overlay 字段因 2015 API 无 IsOverlayReference 未做 |
| — | 第二批收尾 | W14 | T26~T31 | 全量脚本；路由对照；MCP 数量一致；真图冒烟 |

### 第三批

| 编号 | 项 | W | 前置 | 验收标准 |
|---|---|---|---|---|
| **T32** ✅ | A2③④：其余三条标注规则 | W15 | T26/T27/T25 | ✅ 三条全做（分三个提交）；`DIMENSION_STALE` info、`ANNOTATION_TOO_SMALL` warning、`PRINTED_TEXT_TOO_SMALL` warning；多视口取最小**已实测**（1:100 与 1:50 两个视口，150mm 文字在 1:100 下 1.5mm 报出、1:50 下 3mm 不报） |
| **T33** ✅ | B6 跨文件签名级对比 | W16 | T26 | ✅ 13 项全过；加3删2→3/2；同图仍走 handle 分支报 modified |
| **T34** ✅ | `find_gaps` | W17 | W02 | ✅ 14 项全过；网格分桶；近失/悬空/闭合/图层排除/truncated 全验 |
| **T35** ✅ | `trace_boundary` | W18 | 验证序 4 | ✅ 10 项全过；验证序 4 通过（不弹框，只扫可见范围）；闭合性用边匹配校验 |
| **T36** ✅ | B8 描述补全 + `DATALINK` | W19 | W02 | ✅ 6 项全过；600 行→cells_truncated；DATALINK 源路径改用 ConnectionString（编译通过）；**已实测**（加 `find_entities space=layout` 后）：name=Piping Details、source=...mass-balance.xls!Sheet1 |
| **T37** ⏸ | A5 Anthropic `cache_control` | W20 | 有 Anthropic 端点 | **挂起**：本机只有 DeepSeek，无 Anthropic 直连端点；见 `DECISIONS.md` D-11。改法已定，有端点后改一处即可 |
| **T38** ✅ | `find_entities` 加 `space` 参数 | 补做 | T30/T36 | ✅ 8 项全过；model/layout/all 三态；布局结果带 space；解开 DATALINK 运行时验证；路由 B 90.3% vs A 83.9%（+2.2pt p=0.289，无退化） |
| — | 总收尾 | W21 | 以上 | 决策/待办/文档/出包/记忆 |

### 搁置与不做

| 项 | 状态 |
|---|---|
| A4 `ClaimDetector` 对账 | **已完整实现**，不需改动（方案 §3 A4） |
| W18 `trace_boundary` | 验证序 4 不通过则不做，按 ADR 记录 |
| W20 A5 | 没有 Anthropic 直连端点则挂起 |
| W05 让 check 真去查布局 | 不在范围（要给 `AllEntities` 加空间参数，所有调用方跟着变） |
