# batchPrintLA 性能与架构分析

- **分析对象**：https://gitee.com/Edwardhehe/batchPrintLA （LA批量打印 v1.15.10，MIT License）
- **分析方式**：源码静态阅读（仓库克隆于 2026-10-19），未做运行期基准测试
- **说明**：文中所有"预期收益"均为量级估计，需按第 8 节实测确认后才可作为结论

---

## 1. 结论摘要

1. 这个项目的出图主干是**正确**的：用 `PlotEngine` 在进程内出图、按文档分组、侧数据库扫描、按设备+样式预热，这些已经是批打插件里的较高水平。没有"写错了"的地方。
2. 可优化空间集中在**固定开销**，而不是算法：每张白等的轮询间隔、每张新建的引擎与进度框、跨文件的文档打开与重生成。
3. **单进程内多线程并行不可行**，不是性能问题，是 AutoCAD API 的契约问题（第 6.1 节）。
4. **多进程并行可行**，但需要先做出无界面入口，且受授权、内存、共享配置三重约束（第 6.2 节）。在几十张量级上通常是负收益。
5. 推荐顺序：先做 P0 两项（零架构风险），实测拿到 15%~30% 后再决定是否碰 P1/P2。

---

## 2. 项目画像

| 维度 | 实际情况 |
|---|---|
| 形态 | 进程内交互式插件（`NETLOAD` + WinForm 面板 + 菜单栏），非无人值守作业 |
| 宿主 | AutoCAD 与 ZWCAD 双平台，条件编译 `AUTOCAD` / `ZWCAD` |
| 目标框架 | AutoCAD 2015~2024 → `net48`；2025~2027 → `net8.0-windows`；ZWCAD 单独一份 |
| CAD 引用 | `AutoCAD.NET 20.0.1`（2015 SDK），`PrivateAssets=all` + `ExcludeAssets=runtime` |
| 出图 API | `PlotFactory.CreatePublishEngine()` → `BeginPlot` → `BeginDocument` → `BeginPage` → `EndPlot` |
| 并发 | 无。全程串行，靠 `Application.DoEvents()` 维持界面响应 |
| 任务编排 | `jobs.GroupBy(GetGroupKey(...))`，同一 DWG 只开一次，内部按布局/图框循环 |
| 输出格式 | PDF / PNG / JPG / DWF / 拆 DWG；PDF 用 PdfSharp 后置合并 |
| 自有设备 | `LA_png` / `LA_jpg`，由 `AcadPlotterInstaller` 注册，不回退到 CAD 自带设备 |

值得记录的一点：它用**最低版本的 SDK（2015）编译一份 DLL 覆盖 2015~2024**。这与"按大版本分别编译"的常见做法不同，说明 AutoCAD 在加载插件时对 `acdbmgd` 的版本绑定有兼容处理。对任何要做多版本插件的项目，这是有价值的参考样本。

---

## 3. 已经做对的四件事（优化基线）

这几项是分析时确认的，不需要再改：

| 做法 | 位置 | 价值 |
|---|---|---|
| 侧数据库扫描 | `src/Common/Services/Scanning/DwgSpaceCatalog.cs:92` 的 `db.ReadDwgFile(...)` | 扫描阶段不打开文档、不切 MDI、不触发 UI 重生成 |
| 按文档分组 | `src/AutoCAD/Plotter/PlotterService.cs:121` | 同一个 DWG 的多张图只 Open/Activate 一次 |
| 按需重生成 | `PlotterService.cs:249` 的 `lastSpaceKey` | 同一布局只 `Regen` 一次 |
| 出图管线预热 | `PlotterService.WarmUp.cs` | 把首次 `BeginDocument` 的驱动加载成本挪到用户操作之前，按"设备+样式"组合每会话只做一次 |

结论：**不要重写主干**。下面的优化都在主干之外。

---

## 4. 可优化点

### P0-1　`WaitForPlotIdle` 固定 250ms 轮询

**位置**：`src/AutoCAD/Plotter/PlotterService.Documents.cs:216`

```csharp
private static void WaitForPlotIdle()
{
    const int timeoutMs = 10 * 60 * 1000;
    var waited = 0;

    while (PlotFactory.ProcessPlotState != ProcessPlotState.NotPlotting)
    {
        if (waited >= timeoutMs)
            throw new InvalidOperationException("AutoCAD 当前打印任务长时间未结束。");

        System.Windows.Forms.Application.DoEvents();
        System.Threading.Thread.Sleep(250);
        waited += 250;
    }
}
```

**问题**：开销取决于"引擎何时转为空闲"。

- 进入时已空闲 → 0 开销（这是大多数情况，所以不要夸大影响）
- 引擎在进入循环后 10ms 转空闲 → 仍要睡满 250ms，**多等 240ms**
- 每张图出图前都会调一次（`Pipeline.cs:48`），清理路径还会再调（`Pipeline.cs:358/382/451`）

**改法**：自适应退避，语义不变。

```csharp
private static void WaitForPlotIdle()
{
    const int timeoutMs = 10 * 60 * 1000;
    var waited = 0;
    var delay = 5;                      // 首轮 5ms，最多放大到 100ms

    while (PlotFactory.ProcessPlotState != ProcessPlotState.NotPlotting)
    {
        if (waited >= timeoutMs)
            throw new InvalidOperationException("AutoCAD 当前打印任务长时间未结束。");

        System.Windows.Forms.Application.DoEvents();
        System.Threading.Thread.Sleep(delay);
        waited += delay;
        if (delay < 100) delay = Math.Min(100, delay * 2);
    }
}
```

**预期收益**：每张 0~250ms，平均约 100ms 量级；100 张约 10 秒上下。
**风险**：极低。循环条件与超时逻辑未变，只是等待粒度变细。
**注意**：`DoEvents` 调用频次会从 4 次/秒升到最多 200 次/秒，若担心消息泵重入，可把 `DoEvents` 移出内层、每 50ms 执行一次。

---

### P0-2　每张图都新建绘图引擎与进度对话框

**位置**：`src/AutoCAD/Plotter/PlotterService.Pipeline.cs:260`、`:264`

```csharp
private static void RunPlot(PlotInfo info, string documentName, string outputPath, string sheetName)
{
    using var engine = PlotFactory.CreatePublishEngine();          // 每张都建
    PlotProgressDialog? progress = BatchPlotHostProgress.SuppressEnginePlotDialog
        ? null
        : new PlotProgressDialog(false, 1, true);                   // 每张都建
    ...
}
```

**问题**：`CreatePublishEngine` 与 WinForms 对话框构造都是**每张一次**的固定开销。预热（`WarmUp`）解决的是驱动与介质的惰性加载，不覆盖这两个对象的构造与销毁。

**改法**：整批复用一个引擎，`BeginPlot` / `EndPlot` 只调用一次，中间按图 `BeginDocument` … `EndDocument` 循环。

```csharp
using var engine = PlotFactory.CreatePublishEngine();
engine.BeginPlot(progress, null);
try
{
    foreach (var job in jobs)
    {
        var info = BuildPlotInfo(job);              // 每张独立
        engine.BeginDocument(info, job.Name, null, 1, true, job.OutputPath);
        using var pageInfo = new PlotPageInfo();
        engine.BeginPage(pageInfo, info, true, null);
        engine.BeginGenerateGraphics(null);
        engine.EndGenerateGraphics(null);
        engine.EndPage(null);
        engine.EndDocument(null);
    }
}
finally
{
    engine.EndPlot(null);
}
```

`progress` 同理，整批复用一个实例，每张只更新 `SheetProgressCaption` 与进度值。

**风险（必须处理）**：单张失败会污染共享引擎。如果某张在 `BeginDocument` 之后抛异常，`EndDocument` 未调用，后续所有图都会失败。建议：

- 每个 job 用 `try/catch` 包住，`finally` 里按状态补 `EndPage` / `EndDocument`
- 检测到状态异常时**销毁引擎并重建**，然后把该张重新入队一次（只重试一次）

**预期收益**：每张几十到几百毫秒，需实测。**这是四个优化点里不确定性最大的一个**，建议先做 A/B 对比。
**风险**：中。需要完整的清理路径与失败隔离。

---

### P1-1　跨文件时逐文件打开、激活、重生成

**位置**：`src/AutoCAD/Plotter/PlotterService.MultiFile.cs:96`（`PlotExternalFileJobs`）、`:158`（`AcquireExternalDocument`）

**现状**：每个外部 DWG 都要 `DocumentCollection.Open` → `MdiActiveDocument` 切换 → 按布局 `Regen`，然后才出图。代价是每文件 0.5~2 秒（取决于图纸大小与外部参照）。

代码注释写明了原因：

> 必须等外部图真正成为活动文档并生成显示列表后再出图，否则会出现图号对、页面全白

这说明这是**踩过坑之后的保守选择**，不是疏忽。

**可行方向**：侧数据库出图。`PlotDatabase(Database db, ..., Document? plotDocument)` 的最后一个参数本就可空，改造基础存在。

**建议的边界条件**（必须同时满足才走侧库）：

- 只出模型空间，或布局内视口已缓存
- 打印窗口由已识别的图框坐标给出，不依赖当前显示
- 无外部参照，或已 `ResolveXrefs`
- 光照/着色为线框或"按显示"以外的模式

**建议做法**：加开关，默认关。先用 20 张图对比"侧库直出"与"打开文档出图"的输出像素差异（用 PdfSharp 或逐页渲染比对），确认无白图、无错位后再放开。

**预期收益**：每文件 0.5~2 秒，跨文件批量时是最大单项。
**风险**：高。这是唯一可能导致"输出正确性回归"的改动，必须做输出比对。

---

### P2-1　`DoEvents` 的使用方式

**位置**：`PlotterService.Documents.cs:228`，以及批量循环里其他位置

**问题**：`Application.DoEvents()` 会重入消息泵。批打过程中用户点击"停止"或关闭窗体，可能在 `PlotDatabase` 尚未返回时进入第二次调用，导致状态错乱。

**改法**（按成本从低到高）：

1. 限制频率：每 N 张或每 100ms 最多一次
2. 用 `Editor.UpdateScreen()` 代替部分 `DoEvents`，避免重入非必要消息
3. 批量期间禁用关键按钮（已有部分实现，建议统一到一个 `BusyScope`）

**预期收益**：主要为稳定性，性能收益次要。

---

## 5. 不建议做的改动

| 方案 | 不适用原因 |
|---|---|
| `BACKGROUNDPLOT` 后台绘图 | 现有逻辑建立在"串行 + `WaitForPlotIdle` 同步等待"之上，引入异步会破坏状态机；且后台绘图对自定义 PC3/CTB 路径敏感 |
| 单进程内多线程出图 | 见 6.1，属于 API 契约限制 |
| 用 `Task.Run` 包裹出图 | 同上，且会绕过 `DoEvents` 让 UI 直接假死 |
| 打开文件时并发 | `DocumentManager` 全局唯一活动文档，并发激活必然错位 |

---

## 6. 并发可行性

### 6.1 单进程多线程：不可行

AutoCAD 的 .NET API 建立在进程级全局状态之上，以下资源无法被两个线程安全共享：

| 全局/线程亲和资源 | 代码位置 | 并发后果 |
|---|---|---|
| `HostApplicationServices.WorkingDatabase` | `PlotterService.Pipeline.cs:55` | 进程级静态，A 线程的库被 B 覆盖，出到错误的图 |
| `PlotFactory.ProcessPlotState` | `PlotterService.Documents.cs:221` | 进程级状态机，`WaitForPlotIdle` 语义失效，引擎重入崩溃 |
| `DocumentManager.MdiActiveDocument` | `PlotterService.MultiFile.cs:164` | 全局唯一，互相 `Activate` 导致布局/视口/图框错位 |
| `Document.LockDocument()` | `MultiFile.cs:120` | 仅防跨命令写冲突，不是并行原语 |
| `ObjectId` / `Transaction` / `Entity` | 全文 | 数据库线程亲和，跨线程访问会 `AccessViolation` 或 `eNotOpenForWrite` |
| `PlotProgressDialog` / `DoEvents` | `Pipeline.cs:264`、`Documents.cs:228` | WinForms 要求 STA，跨线程 UI 操作抛异常 |

补充两点客观事实：

1. AutoCAD 自身的**后台绘图**是通过另起进程实现的（`AcBGPlot.crx` + 后台宿主），并未在单进程内并行。这是最直接的旁证。
2. 绘图引擎本身是单线程的，`BeginGenerateGraphics` 只占一个核，PDF 写出与光栅化也基本单线程。即使能并行，也要受核数限制。

### 6.2 多进程：可行，但有约束

技术上成立：每个 `accoreconsole.exe` 独立内存、独立全局状态、独立数据库。

| 约束 | 具体影响 |
|---|---|
| 授权 | 单机许可通常允许多实例；网络许可按席位计算，N 进程可能需要 N 个席位，需先与 IT 确认 |
| 内存 | 每实例 0.6~1.5 GB（大图更高）。8 并行需 8~12 GB |
| 共享配置 | `%APPDATA%\Autodesk` 配置、`PC3`/`CTB` 路径、`plot.log` 均共享，并行写日志会冲突 |
| 自有绘图仪 | `LA_png` / `LA_jpg` 需事先注册，否则子进程 `GetPlotDeviceNames` 找不到设备 |
| 输出冲突 | 同名 PDF 需预分配文件名或按任务分目录 |
| 结果合并 | 现有 PdfSharp 后置合并需改为"每进程独立输出目录 → 汇总合并" |
| 冷启动 | 每实例 3~5 秒，小批量时并行是负收益 |

### 6.3 何时才值得做多进程

判断标准建议定为：**单人单次任务经常超过 200 张**。

未达到时，P0 + P1 的收益占比更高、风险更低；达到后再投入无界面入口改造，才划算。

需要的改造面：

1. 插件内新增无界面命令（读任务 JSON → 执行 → 写结果 JSON），移除 `MessageBox` / `PlotProgressDialog` / `DocumentManager` 依赖
2. 调度器负责切分任务、拉起 N 个 `accoreconsole`、收集结果
3. PDF 合并后置到调度器侧

工作量主要在 1，不在 2。

---

## 7. 优先级与预期

| 优先级 | 改动 | 预期收益 | 风险 | 建议 |
|---|---|---|---|---|
| P0 | `WaitForPlotIdle` 自适应退避 | 每张 0~250ms | 极低 | 直接做 |
| P0 | 复用 `PlotEngine` / `PlotProgressDialog` | 每张几十~几百 ms | 中 | 先 A/B 实测 |
| P1 | 跨文件侧数据库出图 | 每文件 0.5~2s | 高 | 加开关，做像素比对 |
| P2 | `DoEvents` 限频 | 稳定性 | 低 | 顺手做 |
| P3 | 无界面入口 + 多进程并行 | 4~6 倍（8 核） | 高 | 超 200 张/次再考虑 |

收益不可简单相加：P0 两项作用于"每张"，P1 作用于"每文件"，实际总耗时取决于图纸张数与文件数之比。

---

## 8. 基准测试方案

任何优化前先建立基线，否则无法判断是否真的变快。

**样本**：20 张真实图纸（含 1 张 A0 大图、1 张带光栅底图），同一输出设备与 CTB。

**步骤**：

1. 每轮开始前先打 1 张弃用，消除预热差异
2. 用 `Stopwatch` 在三个点打时间戳：`BeginDocument` 前、`EndDocument` 后、`EndPlot` 后
3. 每轮跑 3 次取中位数
4. 记录：总时长、单张时长分布（P50/P95）、峰值内存

**对照**：

| 轮次 | 配置 |
|---|---|
| A | 基线（当前代码） |
| B | + P0-1 |
| C | + P0-1 + P0-2 |
| D | + P1-1（仅纯模型空间子集） |

**判定标准**：C 相对 A 提升低于 10% 时，不建议保留 P0-2（它会带来清理路径的复杂度）。

---

## 9. 落地顺序

1. 建基线（第 8 节 A 轮），记录在案
2. 合入 P0-1，重跑 B 轮
3. 合入 P0-2，重跑 C 轮；不达预期则回退
4. 评估 P1-1 的适用比例（有多少图属于"纯模型空间、无外参"），再决定是否投入
5. 只有当平均任务规模超过 200 张时，才启动无界面入口改造

---

## 附录：关键代码索引

| 文件 | 行 | 内容 |
|---|---|---|
| `src/AutoCAD/Plotter/PlotterService.Documents.cs` | 216 | `WaitForPlotIdle` |
| `src/AutoCAD/Plotter/PlotterService.Pipeline.cs` | 258 | `RunPlot`（引擎与进度框创建） |
| `src/AutoCAD/Plotter/PlotterService.Pipeline.cs` | 48 | 每张出图前的空闲等待 |
| `src/AutoCAD/Plotter/PlotterService.MultiFile.cs` | 96 | `PlotExternalFileJobs` |
| `src/AutoCAD/Plotter/PlotterService.MultiFile.cs` | 158 | `AcquireExternalDocument` |
| `src/AutoCAD/Plotter/PlotterService.cs` | 103 | `PlotMany` 入口 |
| `src/AutoCAD/Plotter/PlotterService.cs` | 121 | 按文档分组 |
| `src/AutoCAD/Plotter/PlotterService.WarmUp.cs` | 34 | `WarmUpPlotPipeline` |
| `src/Common/Services/Scanning/DwgSpaceCatalog.cs` | 92 | 侧数据库扫描 |
| `src/Common/Commands/BatchPlotCommands.cs` | 119 | `IsCoreConsole` 守卫 |

---

## 附：许可证提示

本项目为 MIT License（Copyright (c) 2026 lihao）。若复用其代码，需在分发物中保留版权声明与许可证文本。仅借鉴算法思路、不复制代码时，不受此约束，但建议在文档中注明参考来源。
