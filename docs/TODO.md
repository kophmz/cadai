# CadAI 待办清单

> 生成：2026-11-25 ｜ 替换此前的「22 项」清单，已核对代码与记忆
> 口径：**不写工期**（按规矩），只写「执行顺序 + 验收标准」
> 编号：沿用 T 系列，可直接当任务号；T2 为合并断号（见文末）

## 相对上一版的 4 处修正

| # | 上一版 | 修正后 |
|---|---|---|
| 1 | 每项带「0.5 天 / 2~3 天」 | 全部删除，改验收标准 |
| 2 | D1 问「机械还是建筑」 | 用户做**输电线路**，两选项都不对（见 D1） |
| 3 | T7 归因「作废数字因缺回归门」 | 作废因**评测台 mock 造假**（13 类假失败源），回归门只防未来退化 |
| 4 | T1a 按 8 种扩展名平铺 | `write_file` 只能写文本，真威胁只有 4 类；且漏了「图纸目录默认放行」这个放大器 |

---

## 总览

| 区 | 编号 | 项数 | 前置决策 |
|---|---|---|---|
| P0 立即做 | ✅ 全部闭合（T0 / T1a / T1b） | 0 | — |
| P1 主体 | T3, T4 | 2 | D1（可从记忆定） |
| P2 护栏 | T5, T6, T7, T19 | 4 | 无 |
| P3 未闭合 | T8 ~ T18 | 11 | 按需 |
| 待决策 | D1 ~ D4 | 4 | 你定 |
| 已否决 | — | 11 | 不再提 |

---

## P0 · 立即做

### T0 提交 undo 整套改动 ✅ 已闭合

commit `6753042`（2026-11-25），5 文件 / +577 −17；`git status` 干净。

- 构建：`dotnet build src/CadAi.Acad/CadAi.Acad.csproj -c Release -t:Rebuild` → net472 + net8.0-windows **0 错误**（仅原有 WindowsBase 警告）
- 顺手清理：删掉未被引用的 `KeyOf`；每次 `Undo` 开头重置 `LastError`（否则上一次的失败原因会被挂到本次 `warning` 上，属误导性假失败）

提交前的工作区状态（留档）：

```
?? src/CadAi.Acad/AcadJournal.cs            新增，约 380 行
 M src/CadAi.Acad/AcadOps.cs                +5
 M src/CadAi.Acad/AcadToolHost.cs           +21/-2
 M src/CadAi.Acad/AcadWriteTools.cs         +19/-14
 M src/CadAi.Core/Web/tools.json            undo 两条描述改为「只撤 CadAI 自己的写入」
```

11-24 已验：15 个真机用例 + `test_doctools` 25 项 + `routing_bench --ids U1 U2` 6/6。

- 动作：`git add` 上述 5 项 → commit（说明写清「方案 A 自建账簿替换命令投递」）
- 验收：`git log --oneline -1` 有该项；`git status --porcelain` 为空
- 注意：`AcadToolHost.cs.bak` 不进仓库（`*.bak` 已在 `.gitignore:13` 覆盖，已 `check-ignore` 确认）

### T1a `write_file` 拒绝可执行文本扩展名 ✅ 已闭合

commit `4428d61`（2026-11-25）。真机 18 条断言全过，`test_doctools` 25 项全过，
`routing_bench WF1/WF2` 100%（p=1.000，schema 只涨 0.2%）。

**真实威胁面（已核对代码，非推测）**

`AcadFileTools.cs:230-231` 是 `File.WriteAllText`，只能写 UTF-8 文本。所以：

| 扩展名 | 判断 |
|---|---|
| `.lsp` `.scr` `.pgp` `.fmp` | **真能生效**（纯文本，CAD 直接执行/加载） |
| `acaddoc.lsp` / `acad.lsp` / `acad.mnl` | **最高危**（自动加载，开图即执行） |
| `.dll` `.arx` `.fas` `.vlx` `.dbx` | 写出来是假二进制，**不可执行**（PE 头都不对），低危 |

**放大器（上一版漏了这条，是它被低估的原因）**

`AcadFileTools.cs:341-345`：`AllowedDirs` 为空时**自动把图纸目录加入白名单，不弹框**；
新建文件也不弹覆盖确认。于是：

```
用户在 D:\项目\ 开图 → 图纸目录自动放行
→ 模型 write_file("acaddoc.lsp", confirm=true) → 零弹框直接落盘
→ 若 D:\项目 在支持搜索路径内（项目自带 lisp/字体很常见）
→ 下次开图自动执行任意 LISP
```

`confirm=true` 是**模型自己传的参数**，不是用户点确认 —— 所以这不是「有确认所以安全」。

**实现**

- 单函数 `IsForbiddenWrite(path)` 顺序判，**不要写三套判据**（上一版①③与②互相重叠）
- 放在 `WriteFile` 里、**`EnsureAllowed` 之前**（目录已放行也必须拦）
- 返回 `WRITE_FORBIDDEN_EXT`，不给逃生阀
- 判据只做两类：① 文件名在 `acad*.lsp|acaddoc.lsp|acad.lsp|acad.mnl|acad.pgp|acad.fmp`；② 扩展名在 `.lsp .scr .pgp .fmp .fas .vlx .arx .dbx .dll`
- **不要**自己拼 `ACADPREFIX` 判「是否在支持路径内」（记忆里踩过 `(arx)` 与支持路径的坑）。黑名单对所有目录一视同仁，比「分目录放宽」简单且不漏

**验收**（实际落在新脚本 `tools/test_writefile.py`，18 条断言）

没有塞进 `test_doctools.py`：那个脚本是「图纸级工具」测试，第 6 步会关图，而且 write_file
不需要图。独立脚本只连实例、不依赖当前图纸。

1. 拒 `acaddoc.lsp` / `acad.pgp` / `acad.fmp` / `acad.mnl`（4 条，且确认未落盘）
2. 拒 `acad2018.lsp`（`acad*.lsp` 通配）
3. 拒 `绘图.lsp` / `批量.scr` / `x.dll`
4. 绕不过：尾点 `acaddoc.lsp.`、尾空格、大写 `ACADDOC.LSP`、附加数据流 `acaddoc.lsp:any`
5. 放行 `说明.txt` 且内容正确
6. **不带 confirm 的预览阶段就拒**（不让模型白跑一趟）
7. 目录里无残留脚本
8. `test_doctools` 25 项全绿

★ 反例要记：`note.txt:evil.lsp` **应当放行** —— NTFS 附加数据流只创建「冒号前那个文件」，
实测只生成 0 字节的 `note.txt`、不会产生 `evil.lsp`。第一版测试把它写成「应拒」，
是测试判据错了，不是代码错。

### T1b 弹框文案读写不分 ✅ 已闭合

（同 commit `4428d61`）

`AcadFileTools.cs` 的 `MessageBox` 原来硬写「AI 请求**读取**这个目录」，而写操作也走
`EnsureAllowed`。

- 动作：`EnsureAllowed` 加 `bool forWrite` 参数，两套文案；写操作显示**真实文件名**（不只目录）
- 实现约束：`MessageBox.Show` 是 WinForms 系统弹框，**不支持红色文字**。上一版写的「红色警告」做不到，别为此自绘窗体 —— 用 `MessageBoxIcon.Warning` + 文案前缀「⚠ 即将写入文件」即可
- 验证：`grep EnsureAllowed` 三处调用已确认（ReadFile 默认 / WriteFile `true` / ListFiles 默认）；编译 + 两轮回归通过
- **未自动验证**：弹框文案本身需要人在场点掉确认框，自动化会卡住 CAD 主线程。下次遇到「未授权目录」时目视一次即可

---

## P1 · 主体工作

### T3 `check_drawing` 加 `requirements`

现状（11-24 实测）：只有 8 项 `checked`，**没有 `not_checked + reason`、没有 requirements**，
自检会报 `FONT_MISSING` 却不说明「哪些没查」。

- 判定五档 `pass / fail / unknown / unsupported / ambiguous`，**后三档一律不算通过**
- 9 项固定自检每项必须给 `checked` 或 `not_checked + reason`
- `requirements ≤ 50` 进 schema
- 不传参时 `ok` 语义**完全不变**，只多一个 `coverage` 字段
- `kind` 枚举按 D1 定（建议电力语义，见下）

- 验收：Harness +12 断言（`unknown`、`ambiguous` 各至少 1 条）；真图 3 条需求全 pass；老 25 项回归
- 注意：新增 `coverage` 后要顺一遍 `test_doctools` 里对返回结构的断言，避免严格匹配卡住

### T4 系统提示同步改口

`unknown` 必须说「没测到」，不能说「不合格」。**假失败比假通过更伤信任** —— 这条不改，
T3 反而制造噪音。

- 改动：`Prompts.cs` 里 check 相关段落 + `tools.json` 的 check_drawing 描述
- 验收：改后读一遍 `Prompts.cs` 全文，确认无「未通过」覆盖 `unknown` 的表述

---

## P2 · 护栏

### T5 `plan_token` 陈旧检测

`dry_run` 把命中 handle 集合哈希成 token，apply 时重算不一致就拒 `STALE_PLAN`。

- **复用 `inspect` 的 diff 机制**，别另造第二套状态（`users\baseline\<图纸SHA1>.json`）
- `dry_run` 只存 handle 数组哈希（轻量），不存 3.9MB 全量快照
- 是**近似指纹，不是真 revision**（CAD 的 `Database` 没有修订号）—— 这话必须写进工具描述
- 验收：dry_run → 手动改图 → apply 返 `STALE_PLAN`；未改则正常执行

### T6 `op_id` 幂等

- 可选入参，内存 LRU 128 条 / 60 秒
- 只挡网络重试造成的重复画线，**不跨重启**
- 验收：同 `op_id` 连发两次，第二次返「已执行过」且图上只多一份

### T7 `tools/regress.py`

串起 `Harness --selftest` + `test_doctools.py` + `routing_bench.py`（对标子集），
输出 `fix N / regress M`。

- **定位要写对**：它防的是「改 A 坏了 B」。上一版说它能解释那批作废数字（18.0/22.2/38.9%）是错的 ——
  那批数字作废因为评测台 mock 造假，与回归门无关
- 验收：故意改坏一个工具描述 → 脚本报 regress ≥ 1 且退出码非 0

### T19 `OnIdle` 重入保护

11-23 遗留：`_initialized` 只管初始化，`OnIdle` 本身无重入保护。Idle 重入会让队列在嵌套层
提前执行 → 「超时」在某些阻塞形态下**根本不触发**。当时结论是「未验证，不下结论」。

- 与 T5/T6 同类（幂等与重试），一起看
- 验收：加一个入队序号 + 执行序号断言，重入发生时能被观测到（不必强行复现）

---

## P3 · 未闭合（按需，不排期）

| 编号 | 项 | 关键限制 |
|---|---|---|
| T8 | net472 包验 undo | `Clone`/`AppendEntity` 在 2015 SDK 可能有行为差异，需真机 |
| T9 | `set_layer_state`/`set_style_font` 入账 | 要存「状态快照」而非实体副本，多一层设计 |
| T10 | 账簿落盘 | 跨会话恢复会重新撞 handle 不一致，先判值不值 |
| T11 | `mirror` | 双障：负缩放被 `AcadWriteTools.cs:81`/`:370` 拦死 + `MIRRTEXT` 文字反字 |
| T12 | `array` | 已降级：`apply_ops` 可做 3×4，但上限 50 op（7×8=55 拒） |
| T13 | 32 位 x86 包 | 看还有没有用户 |
| T14 | net472 在 2026 的 UI/WebView2 | 只验过无面板链路 |
| T15 | `capture_view.target` | 只在 2026 + net8 验过 |
| T16 | `offset` 偏移 | 押后：自交、闭合、多段线宽度 |
| T17 | 旧记忆目录并存 | **已核实存在** `CADAI/CADAI/.workbuddy/memory/`（16KB `MEMORY.md` + 8 份 10 月日志），与工作区根 `.workbuddy/memory` 重复；建议整体移 `_archive/` |
| T18 | `read_file` 解压膨胀上限 | **未核实**：30MB 只管压缩包大小，不管解压后 |

另有撤销语义的两条已知边界（不改，但下游要知道）：恢复出的对象**换新 handle**；
账簿 50 条上限、只在内存、关图即失效。

---

## 待决策

**D1 图纸类型 —— 选项设错了，建议直接改**

上一版问「机械（孔位/公差）还是建筑（门窗/面积）」。用户做的是**输电线路设计与审查**
（杆塔分类/档距/耐张段、弧垂 f=g·l²/8σ₀、电缆沟结构、交叉跨越），两个选项都不对。

建议 `kind` 收窄为：

| kind | 判什么 |
|---|---|
| `model_spec` | 导线/地线型号规格（如 JL/G1A-400/35） |
| `tower_id` | 杆塔编号、塔型、呼高 |
| `span_sag` | 档距、弧垂值 |
| `clearance` | 交叉跨越/对地距离 |
| `titleblock` | 图框图签字段（工程名、图号、设计人） |

这样比通用 6 种（count/property/measure/within/absence/text）准，但**要先确认用户是否只做线路**。

**D2 行业语义包**：成本最高，方向错比不做更贵。T3+T4 落地后可折掉大半，建议挂起。

**D3 AutoCAD LT**：不是补丁，是另一个产品形态（LT 不支持 .NET 插件，只能 LISP + 文件 IPC），
等于重写传输层。收益与成本不成比例，建议挂起。

**D4 同义语料**：先用 `routing_bench` 加一组「FILLET/倒角/圆角」用例**测量**，测出没用就不补
207 命令名 + 1479 同义词。

---

## 已否决（别再提）

`fillet`/`trim`、合并 36 工具、Discovery 模式、暴露 LISP 执行、文件快照回滚（被方案 A 取代）、
删除/改名/写二进制、PDF 文本解析、会话持久化、`net10.0-windows`、黑名单逃生阀、
cadnav 可点击定位链接。

---

## 附：口径与维护

- **不写工期**：只给执行顺序与可执行验收。做完勾选，状态改「已闭合 + commit」。
- **编号不复用**：删掉的项留空号，新项往后排，避免「T7 是指哪个版本」。
- **T2 断号**：上一版从 T1b 直接跳到 T3，疑为合并去重时吃掉了。回查原始材料后再补，
  暂不复用该号。
- 判定「完成」的唯一标准：**验收命令跑过且结果贴出来**，不是「代码改完了」。
