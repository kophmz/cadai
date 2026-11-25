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

#### T21 批量工具的失败信号统一

**修法**（在统一出口归一化，不逐个改 7 处）：

三态，不是二态：

| 情况 | `status` | `ok` | `StepTitles.Failed()` | 前端 |
|---|---|---|---|---|
| `succeeded>0, failed==0` | `ok` | true | false | 绿勾 |
| `succeeded>0, failed>0` | **`partial`** | **false** | **false**（不算失败，但必须显眼） | **黄条** |
| `succeeded==0, failed>0` | **`error`** | false | **true** | 红叉 |

- 不改批量语义：5 个画成 4 个仍是 4 个，不整批回滚
- 但**不再静默**：`partial` 显黄条并说明「N 个成功、M 个失败，失败原因…」
- `Failed()` 扩展：认 `status == "error"`
- 归一化放在 `AcadToolHost` 的统一返回处（与 `WithIgnoredArgs` 同一位置），7 处工具都不必改

**为什么不整批回滚**：`apply_ops` 已经是原子批，用户要原子就用它。`transform_entities`/`draw_entities` 保持"能做几个做几个"，但必须报告清楚。

**验收**：构造 7 个失败场景（每个工具一个），确认 `status` 与 `ok` 正确；Harness 加 3 条断言（全成/部分/全败）；`test_doctools` 25 项回归。

#### T18 `read_file` 解压上限

**实测**：压缩比 212:1、解压 30.9MB 的 xlsx → 2.09 秒照读不误，零拒绝。
`AcadXlsxTools.cs:180` 是 `XDocument.Load(entry.Open())`，全量进 DOM。

**修法**（业界三件套）：`entry.Length` 判比率（>100:1 拒）与绝对值（>100MB 拒）→ 限长 Stream 兜住伪造 Length → 只读需要的 entry。

**验收**：`tools/test_readfile.py` 4 条（构造炸弹拒 / 正常 xlsx 放行 / 正常 docx 放行 / 伪造 Length 被兜住）。

### P1 · 主体

#### T3 `check_drawing` 加 `requirements`

6 种正交 kind：`text_exists` / `text_value` / `count` / `property` / `measure` / `contain`。
判定六档 `pass / fail / unknown / unsupported / ambiguous / not_applicable`，**后四档不算通过**。
行业语义放参数与模板（`users/requirements/输电线路.md`），**不按行业命名 kind**。

不传 `requirements` 时 `ok` 语义完全不变，只多 `coverage`。

#### T4 提示词口径（`unknown` 说"没测到"，不说"不合格"）

### P2 · 补齐能力

| 编号 | 项 | 新判断 |
|---|---|---|
| **T11** | `mirror` | 用 `Matrix3d.Mirroring`，**不走负缩放**；真机确认文字方向即可 |
| **T16** | `offset` | `Curve.GetOffsetCurves` 覆盖全部 Curve 类型，不只多段线 |
| **T5** | `plan_token` | 签名必须覆盖内容（防 ABA）；自动存 `doc.UserData` 比对，**不让模型传参** |
| **T7** | `regress.py` | 串 Harness + test_doctools + routing_bench |
| **T20** | 写工具同参重复警告 | T6 的替代，约 10 行 |
| **T19** | `OnIdle` 重入观测 | 只加序号观测，不改行为 |

### P3 · 按需

`T9` 图层状态/字体入账、`T17` 旧记忆目录清理、`D4` 同义语料先测。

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
