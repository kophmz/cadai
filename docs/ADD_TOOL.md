# 给 CadAI 增加一个 CAD 可调用功能

一个"AI 能调用的功能" = **一个工具（tool）**。模型只能调用在 `tools.json` 里声明过、并且 `Execute` 里能分发的名字。

整条链路只有两处需要动代码：

```
tools.json（schema：模型看到的说明书）
        │
        ▼
ChatSession 工具循环 ──► AcadToolHost.Invoke ──► Execute 的 switch ──► 具体方法
                                                      ▲
                                     CadDispatcher（主线程 + DocumentLock + Transaction）
```

---

## 一、四处改动（照抄即可）

### 1. 在 `src/CadAi.Core/Web/tools.json` 里加 schema

这是模型唯一的"说明书"。`description` 写得越具体，模型用错的概率越低。**写完必须保证 JSON 合法**，否则启动时解析失败。

```json
{
  "type": "function",
  "function": {
    "name": "count_blocks",
    "description": "统计当前图纸中每个块名被插入的次数，可按图层过滤。用于回答『这张图用了哪些块』『XX 块插了几个』。",
    "parameters": {
      "type": "object",
      "properties": {
        "layer": { "type": "string", "description": "只统计该图层，留空表示全图" }
      },
      "required": []
    }
  }
}
```

要点：

- `name` 用小写 + 下划线，和现有风格一致，**不要和已有工具重名**
- 参数类型只用 `string / number / integer / boolean / array / object`，别用 `anyOf`
- 所有参数都应有 `description`，模型主要靠它决定填什么
- 必填项放 `required`，能不给就不要给必填（模型更愿意调用）

### 2. 新建一个 partial 文件写实现

放在 `src/CadAi.Acad/` 下，比如 `AcadBlockTools.cs`。**partial class 的私有成员跨文件可见**，所以不用改任何现有文件：

```csharp
using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    internal sealed partial class AcadToolHost
    {
        private JObject CountBlocks(Transaction tr, Document doc, JObject a)
        {
            var layer = (a["layer"] ?? "").ToString().Trim();
            var db = doc.Database;

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            var counter = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int total = 0;

            foreach (ObjectId id in ms)
            {
                if (id.IsErased) continue;
                var br = tr.GetObject(id, OpenMode.ForRead, false) as BlockReference;
                if (br == null) continue;
                if (layer.Length > 0 && !string.Equals(br.Layer, layer, StringComparison.OrdinalIgnoreCase)) continue;

                var name = Dxf.BlockNameOf(br, tr) ?? "(匿名块)";
                counter[name] = (counter.ContainsKey(name) ? counter[name] : 0) + 1;
                total++;
            }

            return new JObject
            {
                ["total_inserts"] = total,
                ["by_block"] = ToCountArray(counter, "block_name")
            };
        }
    }
}
```

`ToCountArray`、`ErrObj`、`AllEntities`、`ToPoint`、`EnsureLayer`、`Dxf.*` 都是现成的，直接用。

### 3. 在 `AcadToolHost.Execute` 的 switch 里加一行

```csharp
case "measure": result = Measure(tr, doc, a); break;
case "count_blocks": result = CountBlocks(tr, doc, a); break;   // ← 新增
```

**这行漏了的表现是**：模型正常发起调用，但返回 `{"error":"未知工具：count_blocks"}`。

### 4. 在 `ChatSession.BuildSystemPrompt` 的【可用工具】清单里补名字

```csharp
sb.AppendLine("【可用工具】get_drawing_info / ... / zoom_to / count_blocks");
```

这行不影响功能（schema 才是权威），但对模型有引导作用，漏了容易"明明有这个工具却不用"。

---

## 二、写实现时的硬规矩

这几条不是风格问题，是踩过坑的：

| 规矩 | 原因 |
|---|---|
| **不要自己开 Transaction** | `Execute` 已经开好了，方法签名里的 `tr` 就是它。自己再开会导致嵌套事务与锁冲突 |
| **不要在方法里碰 `Application.DocumentManager` 之外的东西** | 已经在主线程 + DocumentLock 内，直接操作 `doc.Database` 即可 |
| **失败返回 `ErrObj("...")`，不要抛异常** | 异常会被 `Execute` 捕获成 `xxx 执行失败`，模型看不到细节；主动返回错误能写清原因和替代方案 |
| **不要返回整图实体数组** | 返回的是 token。一条 `find_entities` 返回 200 条就接近 1 万 token。批量统计一律在服务端聚合 |
| **写操作必须可预览或可撤销** | 见下面第三节 |
| **批量操作设上限并回报 `truncated` / `failed`** | 避免一次误改几千个对象 |
| **返回值用 `Math.Round(x, 4)`，不要 `Dxf.Round`** | `Dxf.Round` 返回 string，混进数值字段会让模型困惑 |

### 需要脱离事务的工具

`undo` 和 `zoom_to` 在 `Execute` 里是**提前返回**的，因为它们在事务外执行：

```csharp
if (tool == "undo") return DoUndo(doc, a).ToString(Formatting.None);
if (tool == "zoom_to") return DoZoom(doc, a).ToString(Formatting.None);

using (var tr = doc.Database.TransactionManager.StartTransaction())
{
    switch (tool) { ... }
}
```

如果你的工具需要发命令行命令（`SendStringToExecute`）、改视图、弹对话框，就必须照这个模式加到 `if` 分支里，**不能进事务**。

### 工具如何回传图片（多模态）

`return` 的 JSON 里加一个 `_images` 数组，元素是 data URL：

```csharp
return new JObject
{
    ["handle"] = handle,
    ["bytes"] = bytes.Length,
    ["_images"] = new JArray("data:image/png;base64," + Convert.ToBase64String(bytes))
};
```

`ChatSession` 会自动做三件事：

1. 从结果 JSON 里摘掉 `_images`，避免几 MB 的 base64 进入 `tool` 消息
2. 把图片转成 `{"type":"image_url", ...}`，在本轮工具全部执行完后，作为一条 **user 多模态消息**补进对话
3. 单轮最多 3 张、单张 data URL 上限 4M 字符，超出部分静默丢弃

注意：协议里 `tool` 消息的 `content` 只能是字符串，所以图片**不能**直接塞进 tool 结果，必须走这个约定。参考实现见 `AcadImageTools.cs`。

---

## 三、危险操作的闸门规范
现有两个工具的做法可以直接照搬：

**删除**（`delete_entity`）：

```csharp
bool confirm = a["confirm"] != null && a["confirm"].Value<bool>();
if (!confirm)
    return ErrObj("拒绝删除：这是破坏性操作。请先向用户说明要删除哪些对象，用户明确同意后再以 confirm=true 调用。");
```

**批量修改**（`replace_text`）：

```csharp
bool dryRun = a["dry_run"] == null || a["dry_run"].Value<bool>();   // 默认 true
bool confirm = a["confirm"] != null && a["confirm"].Value<bool>();
if (!dryRun && !confirm)
    return ErrObj("实际写入需要 confirm=true。先用 dry_run=true（默认）预览命中数量，确认后再以 dry_run=false 且 confirm=true 调用。");
```

**为什么要 double gate**：模型有时会"理解错用户意图但很自信"。`dry_run` 让它在动手前先把命中数量摆给用户看，一次往返就挡住绝大多数误改。

配套地，`ChatSession` 的系统提示里有对应规则（第 4、4.1 条），新增类似工具时最好也补一条。

**只读但可能误报的工具**（`find_gaps`）：误报治理参数不是可选项，要写进描述

```csharp
// 图框线、标注引线、T 接端点天生就是悬空的，不排除图层结果没法看
var exclude = StrSet(a["exclude_layers"]);
if (include != null && !include.Contains(layer)) continue;
if (exclude != null && exclude.Contains(layer)) continue;
```

描述里必须写死这句，否则模型会拿全图结果当问题报给用户。同时给 `max_results` + `truncated`：**计数始终完整，只截明细**，别让模型以为总共就这么多。

**内部会改视图的工具**（`trace_boundary`）：改完必须还原

```csharp
var saved = ed.GetCurrentView();
try
{
    ZoomToBox(ed, dbEx.Value);          // TraceBoundary 只扫可见范围，必须先缩放
    found = ed.TraceBoundary(p.Value, true);
}
finally
{
    try { ed.SetCurrentView(saved); } catch { }
    try { saved.Dispose(); } catch { }
}
```

不改视图就拿不到结果，改完不还原就是擅自改了用户的视角。两件事都要做。

**有条件写入的工具**（`trace_boundary write=true`）：`IsWriteTool` 要返回 true，但只读分支不能白拍快照

```csharp
// AcadJournal.TryCapture 开头
if (tool == "trace_boundary")
{
    var w = args == null ? null : args["write"];
    if (w == null || w.Type == JTokenType.Null || !w.Value<bool>()) return null;
}
if (!IsWriteTool(tool)) return null;
```

漏了这一步，`write=true` 写了图但 `undo` 撤不掉——这是实测踩出来的坑。

---

## 四、怎么验证

### 1. 编译三个版本

```bat
build.cmd
```

`net472` 和 `net8.0-windows` 两套目标都会编译，API 用错会在这一步暴露。特别注意：**AutoCAD 的 API 在三个版本间有差异**，比如

- `MText.Text` 是**只读**的，只能用 `Contents`
- `Table.Rows` 是集合不是整数
- `Editor.ZoomWindow / ZoomExtents` 在 2026 不存在

一定要三个版本都编过，别只测一个。

### 2. 离线验证台先跑通

在 `src/CadAi.Harness/MockToolHost.cs` 里加一个假实现：

```csharp
case "count_blocks": return CountBlocks(a);
```

```csharp
private string CountBlocks(JObject a)
{
    var byBlock = _items.Where(i => i.BlockName != null)
        .GroupBy(i => i.BlockName)
        .Select(g => new JObject { ["block_name"] = g.Key, ["count"] = g.Count() });
    return new JObject { ["by_block"] = new JArray(byBlock) }.ToString(Formatting.None);
}
```

然后：

```bat
dotnet build src\CadAi.Harness\CadAi.Harness.csproj
CadAi.Harness.exe --key=sk-xxx --ask "这张图用了哪些块？各几个？"
```

看输出里有没有 `→ 调用 count_blocks`。**这一步能验证 schema 是否被模型正确理解**，比直接进 CAD 快得多。

### 3. 进真 CAD 验证

`build.cmd` → 重启 CAD → `NETLOAD dist\<版本>\CadAi.Acad.dll` → `AICHAT`。

重点看三件事：

- 命令行有没有打印 `[CadAI] 已加载`
- 面板里发的指令，模型有没有选对工具
- 结果数值和你在 CAD 里手工量的对不对得上

---

## 五、发布

改完工具后：

```bat
package.cmd
```

会重新编译三个版本 → 组装 `release\CADAI` → 打 `CADAI.zip` → 校验包内无密钥。

如果已经用 `install-autoload.bat` 装过 bundle，**需要再跑一次**，因为 bundle 里是复制的文件，不跟着源码变。
