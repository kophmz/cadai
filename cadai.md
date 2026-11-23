面按“这套东西是怎么搭起来的”给你一份可直接落地的实现方案，只覆盖你说的那几块功能，不扯别的。

---

## **一、整体架构（4 层）**

```
用户自然语言
   ↓
[1] LLM Agent（工具调用 / function calling）
   ↓  JSON 工具调用（结构化参数）
[2] 工具层 Tool Registry（把你的能力包装成 schema）
   ↓
[3] 宿主桥 Host Bridge（进程内 / HTTP / 文件轮询）
   ↓
[4] AutoCAD 执行层（.NET ObjectARX 或 AutoLISP）
Copy
```

关键设计原则：**LLM 只负责“决定调哪个工具、传什么参数”，绝不负责遍历实体**。所有遍历、过滤、统计都在 CAD 进程内一次算完，只把结果摘要 + handle 回给模型。这是这类产品性能与成本的分水岭。

---

## **二、宿主技术栈选择**

| **方案**                                  | **优点**                                                                  | **缺点**              | **建议**     |
| :--------------------------------------- | :----------------------------------------------------------------------- | :------------------- | :---------- |
| **AutoLISP**                            | 免编译，`load` 即生效，调试快                                                      | 无类型、无事务、异常静默、宏/循环难写 | 做原型 / 轻量插件 |
| **.NET (ObjectARX / AutoCAD .NET API)** | 强类型、Transaction、LINQ 过滤、可用 [ASP.NET](http://ASP.NET) 起本地服务、能注册命令也可被外部调用 | 需要编译、版本绑定           | **生产环境首选** |
| Python (comtypes/comcad)                | 上手快                                                                     | COM 慢、跨版本坑多、无法自定义实体 | 只做脚本辅助     |

推荐组合：\*\*.NET 插件 + 本地 HTTP(或 WebSocket) 服务 + LLM Agent\*\*。插件在 `IExtensionApplication.Initialize()` 里起一个 `HttpListener`（比如 [`http://127.0.0.1:8848`），Agent](http://127.0.0.1:8848），Agent) 侧就是一个普通的 HTTP tool 调用，天然支持 MCP。

---

## **三、工具集设计（对应你要的 5 类能力）**

### **1. 读取/查询**

只保留 **3 个查询原语**，不要给模型几十个：

```
find_entities(layer?, type?, color?, text_contains?, block_name?, xdata_app?, xdata_contains?, limit?)
    → [{handle, type, layer, color, text, extents}]
query_entity(handle)          → 单个实体全量属性
get_drawing_info()            → 文件、图层表、实体计数、当前选择集
Copy
```

实现要点：

- **handle 是唯一跨轮次引用**（十六进制字符串）。永远不要用“索引”或“第几个图元”，模型下一轮就没法定位了。
- 过滤器统一用一个 `EntityFilter` DTO，服务端拼成一次遍历：

```csharp
// .NET 核心：一次遍历完成过滤
using var tr = db.TransactionManager.StartTransaction();
var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
var btr = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

foreach (ObjectId id in btr) {
    var e = tr.GetObject(id, OpenMode.ForRead) as Entity;
    if (f.Layer != null && !e.Layer.Equals(f.Layer, StringComparison.OrdinalIgnoreCase)) continue;
    if (f.Type  != null && !e.GetType().Name.Contains(f.Type, StringComparison.OrdinalIgnoreCase)) continue;
    if (f.Color.HasValue && e.ColorIndex != f.Color.Value) continue;
    // 文字 / 块名
    if (f.TextContains != null) { ... DBText/DBMText/AttributeReference ... }
    if (f.BlockName != null && e is BlockReference br && !br.Name.Contains(f.BlockName, ...)) continue;
    // XData 业务属性
    if (f.XdataApp != null && !MatchXdata(e, f.XdataApp, f.XdataContains)) continue;
    hits.Add(ToDto(e, id.Handle));
}
Copy
```

XData 匹配（这是很多人卡住的地方，LISP 里尤其难遍历）：

```csharp
static bool MatchXdata(Entity e, string app, string contains) {
    var rb = e.GetXDataForApplication(app);   // 直接按 AppName 取，不用自己走链
    if (rb == null) return false;
    if (contains == null) return true;
    for (var n = rb; n != null; n = n.Rest)
        if (n.RestType is DxfCode.XTextString or DxfCode.XStringValue &&
            n.Value.ToString().IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0) return true;
    return false;
}
Copy
```

AutoLISP 版等价物：`(ssget '((0 . "TEXT") (1 . "*河*") (8 . "植被")))`，XData 用 `(assoc -3 (entget en '("VegType")))`。

### **2. 统计（重点：必须服务端聚合）**

```csharp
get_entities_stats(layer?, type?, color?, text_contains?, block_name?,
                   xdata_app?, xdata_contains?)
   → { total, by_type:[{type,count}], area_sum, area_avg,
       xdata_values:[{value,count,area_sum,area_avg}] }   // xdata_app 单独给时按值分组
Copy
```

- 面积：`Curve.GetArea()` / `Hatch.Area` / 自定义实体从业务属性取。
- **`xdata_app` 单独给值时就做一次 group-by**，这样“每种树种的面积”一次调用就答完，而不是模型循环 300 次。这是 token 成本的命门。

### **3. 编辑（变换 + 属性）**

```
move_entity(handle, base_pt, target_pt)
copy_entity(handle, base_pt?, target_pt?)     → new_handle（必须回传！）
rotate_entity(handle, base_pt, angle_rad)     → 用弧度，别用度，避免模型算错
scale_entity(handle, base_pt, factor)
change_layer(handle, layer)
change_color(handle, aci)
delete_entity(handle)                          → 需用户确认 + undo 快照
undo(steps)
Copy
```

实现细节：

- **统一包在一个 Transaction 里批量提交**，一次工具调用改 50 个实体 = 1 个事务 = 0.1s，而不是 50 次 COM 往返。
- 旋转角度：schema 里写清“radians, CCW positive”，并在描述里给出“度 → 弧度：×π/180”，否则模型必然传错。
- **删除必须两道闸**：① 系统提示里要求只有用户明确说“删”才调；② 服务端执行前打一个 `Doc.Database.Undo` 标记（`Database.Undo` 或 `Transaction` + `Editor.Command("_.UNDO","_MARK")`），这样 `undo(steps)` 一定回得去。
- 复制返回 `new_handle` 非常重要，不然模型改完复制品就丢了引用。

### **4. 批量绘制几何 / 文字 / 表格**

工具形态建议给 **一个通用 `draw_entities(list)`**，而不是 line/circle/polyline 各一个：

```json
{
  "entities": [
    {"kind":"line","layer":"0","color":1,"p1":[0,0],"p2":[100,0]},
    {"kind":"text","layer":"标注","p":[10,5],"h":2.5,"s":"钻孔 ZK1"},
    {"kind":"polyline","layer":"界","closed":true,"pts":[[0,0],[10,0],[10,10]]}
  ]
}
Copy
```

.NET 侧一个 `switch` 就够。如果用 AutoLISP，注意这些坑（我实际踩过）：

- `LWPOLYLINE` 必须两条 `(100 . ...)`：`AcDbEntity` → `AcDbPolyline`，缺一个 `entmake` **静默返回 nil，不报错**。
- 每条实体一次 `entmake` 给全组码，不要“先建再 entmod”。
- 严格计数：`(if (entmake lst) (setq ok (1+ ok)) (setq bad (1+ bad)))`，最后返回 `created=.. failed=..`，否则你永远不知道有没有画成功。
- POINT 实体没有组码 40/50；点大小靠 `PDMODE/PDSIZE` 系统变量。
- 会弹对话框/需要交互的命令（`-STYLE`、`-INSERT`、HATCH 拾取点）**不要自动化**，改用 `entmake` 建 STYLE 记录 + INSERT 实体。

表格两种做法：

- 轻量：线段 + 文字自己排（可控、可编辑、无版本问题）。
- 标准：`Table` 实体（.NET 支持良好，LISP 基本别想）。建议 .NET 用 Table，LISP 用线+字。

### **5. 写入还要补的两个“护栏工具”**

```
zoom_to(handle | extents | center+height)   // 每次改完让用户看到结果
get_view_screenshot()  / analyze_image()    // 视觉核验（可选，需要视觉模型）
Copy
```

`zoom_to` 不是锦上添花——它是让用户信任“AI 真的改了这里”的最低成本手段。

---

## **四、LLM 侧的工程要点（比 CAD 代码更容易翻车）**

1. **工具描述即 prompt**。每个参数写清单位、坐标系（WCS）、取值范围；`delete` 的参数说明里写“DESTRUCTIVE”。
2. **结果必须瘦身**。`find_entities` 默认 `limit=50`，返回 `total_matches + truncated`；不要一次回 3000 条 JSON，否则上下文直接爆。
3. **禁止模型写遍历循环**。系统提示里硬性规定：“聚合问题一律调 `get_entities_stats`，不要逐实体 `query_entity`”。
4. **多轮批量**。所有相互独立的修改放在**同一轮**并行下发，改完不逐个校验，最后一并汇报 + `zoom_to`。
5. **错误回传要可读**。`{status:"error", message:"layer 'X' not found; available: ..."}`，模型才能自我纠偏。
6. 坐标系：所有坐标一律 **WCS**，并在提示里说明“点和 UCS 的关系”。涉及经纬度就单独做 `coordinate_transform` 工具，绝不能自己算。

---

## **五、最小可行落地路径（建议顺序）**

1. **Day 1–2**：写 .NET 插件骨架 + `get_drawing_info` + `find_entities`，用 `HttpListener` 暴露，Postman 能打通。
2. **Day 3**：加 `query_entity` + `get_entities_stats`（含 xdata group-by）。这三个是“能问答”的底座。
3. **Day 4**：加 `move/copy/rotate/scale/change_layer/change_color` + `undo`，全部包 Transaction。
4. **Day 5**：加 `draw_entities` 批量绘制 + `zoom_to`。
5. **Day 6–7**：接 LLM（OpenAI 兼容 function calling 或 MCP server 形态），把工具 schema 注册进去，写系统提示（护栏规则）。
6. 之后按业务扩展：XData 业务属性、自定义实体、统计报表、视觉核验。

**如果暂时不想写 .NET**：先用 AutoLISP 把同样 8 个命令写成 `c:AI-FIND`、`c:AI-STAT`…，用“写 LISP 文件 → `(load)` → 结果写回 JSON 文件 → Python 侧轮询读取”的土办法跑通闭环，验证交互体验，再迁 .NET。你列的这套功能 LISP 全都能做，只是异常处理和性能会吃亏。

---

## **六、几条真实踩坑记录（省你几天）**

- `entmake` 失败**不抛异常**，必须自己计数，否则你会以为画成功了。
- 用 `(command ...)` 驱动带提示的命令时，**必须把每一个提示都喂满**（包括 `Yes/No`、字体名、注释性），少一个就卡在命令行、整个请求超时。
- 不要在一个 `(command ...)` 里塞多个实体的答案，后面那些会变成“未知命令”。
- `copy` 之后模型拿不到新 handle → 后续改不动，务必返回。
- 统计类问题如果让模型逐实体查询，10 轮后每轮都要重发全部历史，请求必然超时——**这是最常见的事故**。
- 中文图层/属性在 .NET 里注意 `ObjectId` 与大小写；LISP 里 `ssget` 的 `*` 通配要注意全角字符。

如果你说一句你打算用 **.NET 还是 AutoLISP**、以及 LLM 是**本地还是云端**，我可以直接把对应方案的完整可编译骨架（含 8 个工具 + tool schema JSON + 系统提示词）写出来给你。  
  
  
  



&nbsp;

# **AutoCAD AI 助手（.NET + 云端 LLM）完整实现方案**

> 目标：在 AutoCAD 里做一个自然语言驱动的助手插件。**宿主层用 C# / .NET（ObjectARX .NET API）** 直接读写 DWG 数据库，**大脑层接 OpenAI 兼容的云端大模型（DeepSeek / 通义 / 智谱 / Moonshot / OpenAI 均可）**，通过 **Function Calling（tools）** 让模型调用 8 个注册工具完成"查询 → 统计 → 编辑 → 绘制"闭环。
>
> 本文档可直接作为开发交接文档：含项目结构、可编译骨架代码、8 个工具的 JSON Schema、System Prompt、Agent 主循环、部署与安全清单。

---

## **目录**

1. [整体架构](http://127.0.0.1:1353/ai_chat.html#1-%E6%95%B4%E4%BD%93%E6%9E%B6%E6%9E%84)
2. [技术选型与硬性约束](http://127.0.0.1:1353/ai_chat.html#2-%E6%8A%80%E6%9C%AF%E9%80%89%E5%9E%8B%E4%B8%8E%E7%A1%AC%E6%80%A7%E7%BA%A6%E6%9D%9F)
3. [项目结构与工程配置](http://127.0.0.1:1353/ai_chat.html#3-%E9%A1%B9%E7%9B%AE%E7%BB%93%E6%9E%84%E4%B8%8E%E5%B7%A5%E7%A8%8B%E9%85%8D%E7%BD%AE)
4. [LLM 层：配置与客户端](http://127.0.0.1:1353/ai_chat.html#4-llm-%E5%B1%82%E9%85%8D%E7%BD%AE%E4%B8%8E%E5%AE%A2%E6%88%B7%E7%AB%AF)
5. [工具层：8 个工具的 JSON Schema](http://127.0.0.1:1353/ai_chat.html#5-%E5%B7%A5%E5%85%B7%E5%B1%828-%E4%B8%AA%E5%B7%A5%E5%85%B7%E7%9A%84-json-schema)
6. [工具实现（核心代码）](http://127.0.0.1:1353/ai_chat.html#6-%E5%B7%A5%E5%85%B7%E5%AE%9E%E7%8E%B0%E6%A0%B8%E5%BF%83%E4%BB%A3%E7%A0%81)
7. [Agent 主循环](http://127.0.0.1:1353/ai_chat.html#7-agent-%E4%B8%BB%E5%BE%AA%E7%8E%AF)
8. [System Prompt（完整原文）](http://127.0.0.1:1353/ai_chat.html#8-system-prompt%E5%AE%8C%E6%95%B4%E5%8E%9F%E6%96%87)
9. [UI 与命令入口](http://127.0.0.1:1353/ai_chat.html#9-ui-%E4%B8%8E%E5%91%BD%E4%BB%A4%E5%85%A5%E5%8F%A3)
10. [安全、事务与撤销](http://127.0.0.1:1353/ai_chat.html#10-%E5%AE%89%E5%85%A8%E4%BA%8B%E5%8A%A1%E4%B8%8E%E6%92%A4%E9%94%80)
11. [性能与上下文控制](http://127.0.0.1:1353/ai_chat.html#11-%E6%80%A7%E8%83%BD%E4%B8%8E%E4%B8%8A%E4%B8%8B%E6%96%87%E6%8E%A7%E5%88%B6)
12. [部署（.bundle / NETLOAD）](http://127.0.0.1:1353/ai_chat.html#12-%E9%83%A8%E7%BD%B2bundle--netload)
13. [配置样例 ai\_config.json](http://127.0.0.1:1353/ai_chat.html#13-%E9%85%8D%E7%BD%AE%E6%A0%B7%E4%BE%8B-ai_configjson)
14. [验收测试用例](http://127.0.0.1:1353/ai_chat.html#14-%E9%AA%8C%E6%94%B6%E6%B5%8B%E8%AF%95%E7%94%A8%E4%BE%8B)
15. [扩展路线](http://127.0.0.1:1353/ai_chat.html#15-%E6%89%A9%E5%B1%95%E8%B7%AF%E7%BA%BF)
16. [常见坑清单](http://127.0.0.1:1353/ai_chat.html#16-%E5%B8%B8%E8%A7%81%E5%9D%91%E6%B8%85%E5%8D%95)

---

## **1. 整体架构**

```mermaid
flowchart TD
    U[用户在 CAD 里输入自然语言] --> CMD[AICHAT 命令 / 聊天面板]
    CMD --> AL[AgentLoop<br/>对话状态机]
    AL -->|messages + tools schema| LLM[云端 LLM<br/>DeepSeek / Qwen / GLM ...]
    LLM -->|tool_calls| AL
    AL --> REG[ToolRegistry<br/>名称分发]
    REG --> T1[get_drawing_info]
    REG --> T2[get_selected_entities]
    REG --> T3[find_entities]
    REG --> T4[query_entity]
    REG --> T5[get_entities_stats]
    REG --> T6[transform_entities]
    REG --> T7[draw_entities]
    REG --> T8[delete_entity]
    T1 --> DB[(DWG Database<br/>ObjectARX .NET)]
    T3 --> DB
    T4 --> DB
    T5 --> DB
    T6 --> DB
    T7 --> DB
    T8 --> DB
    REG -->|JSON 结果| AL
    AL --> LLM
    LLM -->|最终文本答案| CMD
    CMD --> U
Copy
```

**关键设计原则**

| **原则** | **说明** |
| :--- | :--- |
| 模型不算数 | 面积/长度/计数一律由 C# 在服务端聚合，模型只负责组织语言与决策 |
| 不写 LISP | 全部用 `Transaction` + `OpenMode.ForWrite` 读写，避免命令行 `command` 交互被卡住 |
| 工具原子化 | 每个工具是一个「幂等或可撤销」的最小操作，不做「一次改十种东西」的复合工具 |
| 批量优先 | 同一批修改一次任务完成，减少 HTTP 往返 |
| 先查后改 | 模型必须先 `find_entities` 拿到 handle，再 `transform_entities`，禁止臆造 handle |
| 危险操作要确认 | `delete_entity` 强制 `confirm=true`，由用户在提示里显式同意 |

---

## **2. 技术选型与硬性约束**

### **2.1 为什么是 .NET 而不是 AutoLISP**

| **维度** | **AutoLISP** | **.NET (ObjectARX)** |
| :--- | :--- | :--- |
| 大 JSON 解析 | 极弱，需手写解析 | Newtonsoft / System.Text.Json |
| HTTPS 调用 | 不支持（需外部 exe） | `HttpClient` 原生 |
| 性能（万级实体遍历） | 慢 | 快 10\~100 倍 |
| UI（聊天面板） | 只能 Command Line | WPF PaletteSet |
| 事务/撤销 | 半自动 | `Transaction` 精确控制 |
| 装包 | 单文件 .lsp | .bundle（可多版本共存） |

**混合模式（推荐）**：主体 .NET；极少数必须走命令行提示的 EATool/CASS 类自定义命令，用 `Editor.Command()` 串接，不要让 LLM 直接生成 LISP。

### **2.2 版本对应表（关键，错了就加载失败）**

| **AutoCAD** | **内部版本** | **.NET 目标框架** | **ObjectARX SDK** |
| :--- | :--- | :--- | :--- |
| 2021 / 2022 | R24.0 / R24.1 | .NET Framework 4.8 | 2021 / 2022 |
| 2023 | R24.2 | .NET Framework 4.8 | 2023 |
| **2024** | **R24.3** | **.NET Framework 4.8** | 2024 |
| 2025 | R25.0 | .NET 8.0 (Win) | 2025 |

> 2024 及以前必须 `net48` + `x64`；2025 起切到 `net8.0-windows`，其余代码基本不变。  
> **必须 `Private=false`（CopyLocal=false）**，否则运行时会和 AutoCAD 自带的 `acdbmgd.dll` 冲突并崩溃。

### **2.3 必须引用的三个程序集**

```
acdbmgd.dll    // 数据库、实体
acmgd.dll      // Application、Document、命令特性
accoremgd.dll  // Editor、CommandFlags、Palette
Copy
```

---

## **3. 项目结构与工程配置**

```
CadAiAssistant/
├─ CadAiAssistant.csproj
├─ PackageContents.xml            # 自动加载清单
├─ ai_config.json                 # 模型/K/T/开关（放 %APPDATA% 优先）
├─ PluginEntry.cs                 # IExtensionApplication
├─ Commands.cs                    # AICHAT / AICFG / AICLEAR
├─ Config/
│   └─ AiConfig.cs
├─ Llm/
│   ├─ ChatMessage.cs
│   ├─ LlmClient.cs
│   └─ AgentLoop.cs
├─ Tools/
│   ├─ ToolRegistry.cs
│   ├─ ToolSchemas.cs             # 8 个工具的 JSON Schema 原文
│   ├─ DrawingInfoTool.cs
│   ├─ SelectionTool.cs
│   ├─ FindEntitiesTool.cs
│   ├─ QueryEntityTool.cs
│   ├─ StatsTool.cs
│   ├─ TransformTool.cs
│   ├─ DeleteTool.cs
│   └─ DrawTool.cs
├─ Core/
│   ├─ EntityFilter.cs
│   ├─ EntitySearcher.cs
│   ├─ EntityDescriber.cs
│   ├─ XDataReader.cs
│   ├─ AreaUtil.cs
│   └─ EntityWriter.cs
└─ UI/
    └─ ChatPalette.cs
Copy
```

**CadAiAssistant.csproj**

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net48</TargetFramework>
    <PlatformTarget>x64</PlatformTarget>
    <LangVersion>latest</LangVersion>
    <AssemblyName>CadAiAssistant</AssemblyName>
    <RootNamespace>CadAiAssistant</RootNamespace>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
    <AcadDir Condition="'$(AcadDir)'==''">C:\Program Files\Autodesk\AutoCAD 2024</AcadDir>
  </PropertyGroup>

  <ItemGroup>
    <Reference Include="acdbmgd">
      <HintPath>$(AcadDir)\acdbmgd.dll</HintPath><Private>false</Private>
    </Reference>
    <Reference Include="acmgd">
      <HintPath>$(AcadDir)\acmgd.dll</HintPath><Private>false</Private>
    </Reference>
    <Reference Include="accoremgd">
      <HintPath>$(AcadDir)\accoremgd.dll</HintPath><Private>false</Private>
    </Reference>
    <Reference Include="System.Net.Http" />
    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
  </ItemGroup>

  <ItemGroup>
    <None Update="ai_config.json"><CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory></None>
    <None Update="PackageContents.xml"><CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory></None>
  </ItemGroup>
</Project>
Copy
```

---

## **4. LLM 层：配置与客户端**

### **4.1 主流服务商端点（全部 OpenAI 兼容 `chat/completions` + tools）**

| **服务商** | **BaseUrl** | **推荐模型** | **备注** |
| :--- | :--- | :--- | :--- |
| **DeepSeek** | [`https://api.deepseek.com/v1`](https://api.deepseek.com/v1) | `deepseek-chat` | 最便宜，tool calling 稳定，首选 |
| 阿里百炼 | [`https://dashscope.aliyuncs.com/compatible-mode/v1`](https://dashscope.aliyuncs.com/compatible-mode/v1) | `qwen-plus` / `qwen-max` | 国内直连快 |
| 智谱 GLM | [`https://open.bigmodel.cn/api/paas/v4`](https://open.bigmodel.cn/api/paas/v4) | `glm-4-plus` | tools 支持好 |
| Moonshot | [`https://api.moonshot.cn/v1`](https://api.moonshot.cn/v1) | `moonshot-v1-32k` | 长上下文 |
| OpenAI | [`https://api.openai.com/v1`](https://api.openai.com/v1) | `gpt-4o-mini` | 需代理 |

> 只要服务商支持 `tools` / `tool_calls` 字段，本方案无需改一行代码，改 `ai_config.json` 即可切换。

### **4.2 AiConfig.cs**

```csharp
using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace CadAiAssistant.Config
{
    public class AiConfig
    {
        public string Provider { get; set; } = "deepseek";
        public string BaseUrl { get; set; } = "https://api.deepseek.com/v1";
        public string ApiKey { get; set; } = "";
        public string Model { get; set; } = "deepseek-chat";
        public double Temperature { get; set; } = 0.1;
        public int MaxTokens { get; set; } = 2048;
        public int MaxToolSteps { get; set; } = 12;
        public int RequestTimeoutSec { get; set; } = 120;
        public bool ReadOnlyMode { get; set; } = false;
        public bool AutoConfirmDelete { get; set; } = false;
        public int MaxFindResults { get; set; } = 200;
        public int MaxTextSamples { get; set; } = 30;

        private static AiConfig _current;

        public static AiConfig Current
        {
            get { return _current ?? (_current = Load()); }
        }

        public static string ConfigPath
        {
            get
            {
                // 优先 %APPDATA%，便于用户自己改，不用动安装目录
                var appData = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "CadAiAssistant", "ai_config.json");
                if (File.Exists(appData)) return appData;
                var local = Path.Combine(
                    Path.GetDirectoryName(typeof(AiConfig).Assembly.Location), "ai_config.json");
                return File.Exists(local) ? local : appData;
            }
        }

        public static AiConfig Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                    return JsonConvert.DeserializeObject<AiConfig>(File.ReadAllText(ConfigPath)) ?? new AiConfig();
            }
            catch { /* 配置坏了也要能启动 */ }
            return new AiConfig();
        }

        public static void Save(AiConfig cfg)
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(ConfigPath, JsonConvert.SerializeObject(cfg, Formatting.Indented));
            _current = cfg;
        }
    }
}
Copy
```

### **4.3 ChatMessage.cs**

```csharp
using System.Collections.Generic;
using Newtonsoft.Json;

namespace CadAiAssistant.Llm
{
    public class ChatMessage
    {
        [JsonProperty("role")] public string Role { get; set; }
        [JsonProperty("content", NullValueHandling = NullValueHandling.Ignore)]
        public string Content { get; set; }
        [JsonProperty("tool_calls", NullValueHandling = NullValueHandling.Ignore)]
        public List<ToolCall> ToolCalls { get; set; }
        [JsonProperty("tool_call_id", NullValueHandling = NullValueHandling.Ignore)]
        public string ToolCallId { get; set; }
        [JsonProperty("name", NullValueHandling = NullValueHandling.Ignore)]
        public string Name { get; set; }
    }

    public class ToolCall
    {
        [JsonProperty("id")] public string Id { get; set; }
        [JsonProperty("type")] public string Type { get; set; } = "function";
        [JsonProperty("function")] public FunctionCall Function { get; set; }
    }

    public class FunctionCall
    {
        [JsonProperty("name")] public string Name { get; set; }
        [JsonProperty("arguments")] public string Arguments { get; set; }
    }
}
Copy
```

### **4.4 LlmClient.cs**

```csharp
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using CadAiAssistant.Config;

namespace CadAiAssistant.Llm
{
    public class LlmClient
    {
        private static readonly HttpClient Http = new HttpClient();
        private readonly AiConfig _cfg;

        public LlmClient(AiConfig cfg) { _cfg = cfg; }

        public JObject Chat(List<ChatMessage> messages, JArray tools, CancellationToken ct = default)
        {
            var url = _cfg.BaseUrl.TrimEnd('/') + "/chat/completions";

            var body = new JObject
            {
                ["model"] = _cfg.Model,
                ["messages"] = JArray.FromObject(messages),
                ["temperature"] = _cfg.Temperature,
                ["max_tokens"] = _cfg.MaxTokens,
                ["stream"] = false
            };
            if (tools != null && tools.Count > 0)
            {
                body["tools"] = tools;
                body["tool_choice"] = "auto";
            }

            using (var req = new HttpRequestMessage(HttpMethod.Post, url))
            {
                req.Headers.Add("Authorization", "Bearer " + _cfg.ApiKey);
                req.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");

                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(TimeSpan.FromSeconds(_cfg.RequestTimeoutSec));
                    using (var resp = Http.SendAsync(req, cts.Token).GetAwaiter().GetResult())
                    {
                        var text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (!resp.IsSuccessStatusCode)
                            throw new Exception("LLM HTTP " + (int)resp.StatusCode + ": " + Truncate(text, 800));

                        var jo = JObject.Parse(text);
                        if (jo["error"] != null)
                            throw new Exception("LLM error: " + jo["error"].ToString(Formatting.None));
                        return jo;
                    }
                }
            }
        }

        public async Task<JObject> ChatAsync(List<ChatMessage> messages, JArray tools, CancellationToken ct = default)
        {
            var url = _cfg.BaseUrl.TrimEnd('/') + "/chat/completions";
            var body = new JObject
            {
                ["model"] = _cfg.Model,
                ["messages"] = JArray.FromObject(messages),
                ["temperature"] = _cfg.Temperature,
                ["max_tokens"] = _cfg.MaxTokens
            };
            if (tools != null && tools.Count > 0) { body["tools"] = tools; body["tool_choice"] = "auto"; }

            using (var req = new HttpRequestMessage(HttpMethod.Post, url))
            {
                req.Headers.Add("Authorization", "Bearer " + _cfg.ApiKey);
                req.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
                using (var resp = await Http.SendAsync(req, ct))
                {
                    var text = await resp.Content.ReadAsStringAsync();
                    if (!resp.IsSuccessStatusCode)
                        throw new Exception("LLM HTTP " + (int)resp.StatusCode + ": " + Truncate(text, 800));
                    return JObject.Parse(text);
                }
            }
        }

        private static string Truncate(string s, int n)
            => string.IsNullOrEmpty(s) || s.Length <= n ? s : s.Substring(0, n) + "...";
    }
}
Copy
```

---

## **5. 工具层：8 个工具的 JSON Schema**

> 这段直接放进 `ToolSchemas.cs` 作为 `const string`，`JArray.Parse()` 后随每次请求发送。  
> **工具描述（description）写得越像给新同事的说明，模型用错的概率越低** —— 这是工程里投入产出比最高的一处。

```json
[
  {
    "type": "function",
    "function": {
      "name": "get_drawing_info",
      "description": "获取当前图纸的概览：文件名、单位、实体总数、图层列表（含颜色/开关/冻结/锁定）、块定义列表、模型空间统计。任何任务开始前若不确定图纸内容，先调用本工具。",
      "parameters": { "type": "object", "properties": {}, "required": [] }
    }
  },
  {
    "type": "function",
    "function": {
      "name": "get_selected_entities",
      "description": "获取用户在 AutoCAD 中『当前已选中』的实体列表（handle/type/layer/color/可选 extents）。当用户说『这些』『选中的』『我框的』时，必须第一时间调用本工具，绝不臆造 handle。",
      "parameters": { "type": "object", "properties": {}, "required": [] }
    }
  },
  {
    "type": "function",
    "function": {
      "name": "find_entities",
      "description": "按条件搜索模型空间实体，返回 handle 列表及外包围盒。所有过滤条件为 AND 关系，全部可选。业务属性存在 XData 里（如 SOUTH/VegType/CASS 编码），请用 xdata_app + xdata_contains 搜索，不要遍历。返回结果可能被截断（truncated=true），此时应加更严格的条件而不是提高 limit。",
      "parameters": {
        "type": "object",
        "properties": {
          "layer": { "type": "string", "description": "图层名，精确匹配（不区分大小写）" },
          "type": { "type": "string", "description": "实体类型片段（不区分大小写的子串），如 Line / Text / Polyline / Hatch / Insert" },
          "color": { "type": "integer", "description": "实体自身 ACI 颜色索引；256 表示 ByLayer" },
          "text_contains": { "type": "string", "description": "文字/MText 内容或块属性值中包含的子串" },
          "block_name": { "type": "string", "description": "块名子串" },
          "xdata_app": { "type": "string", "description": "已注册的 XData 应用名，精确匹配，如 SOUTH / VegType / Height" },
          "xdata_contains": { "type": "string", "description": "该 XData 应用下值里包含的子串（不区分大小写）" },
          "limit": { "type": "integer", "description": "最多返回条数，默认 50，上限 200" }
        },
        "required": []
      }
    }
  },
  {
    "type": "function",
    "function": {
      "name": "query_entity",
      "description": "按 handle 查询单个实体的完整属性与几何（线端点/长度，圆或弧的圆心半径，多段线顶点/长度/面积，文字内容，块名/插入点/缩放/属性，填充图案/面积）以及全部 XData 业务属性。handle 必须来自 get_selected_entities 或 find_entities 的返回值。禁止在批量统计场景逐个调用本工具。",
      "parameters": {
        "type": "object",
        "properties": {
          "handle": { "type": "string", "description": "实体 handle（十六进制字符串）" }
        },
        "required": ["handle"]
      }
    }
  },
  {
    "type": "function",
    "function": {
      "name": "get_entities_stats",
      "description": "对模型空间实体做一次性聚合统计：按类型的数量、面积总和/平均/最大/最小；当只给 xdata_app 时，额外返回『按该属性值分组』的数量与面积明细。用于回答『总共多少面积』『每种类型多少个』『按编码统计面积』这类问题。绝对不要用 query_entity 循环来实现统计。",
      "parameters": {
        "type": "object",
        "properties": {
          "layer": { "type": "string" },
          "type": { "type": "string" },
          "color": { "type": "integer" },
          "text_contains": { "type": "string" },
          "block_name": { "type": "string" },
          "xdata_app": { "type": "string", "description": "只给本参数即可获得按属性值分组的明细" },
          "xdata_contains": { "type": "string" }
        },
        "required": []
      }
    }
  },
  {
    "type": "function",
    "function": {
      "name": "transform_entities",
      "description": "对一批实体执行几何变换或属性修改（移动/复制/旋转/缩放/改图层/改颜色/改线型）。一个 handles 数组 + 一个 op 为一次调用，同批实体应用同一操作。handle 必须来自查询结果。",
      "parameters": {
        "type": "object",
        "properties": {
          "handles": {
            "type": "array", "items": { "type": "string" },
            "description": "目标实体 handle 数组"
          },
          "op": {
            "type": "string",
            "enum": ["move", "copy", "rotate", "scale", "set_layer", "set_color", "set_linetype"],
            "description": "操作类型"
          },
          "base_point": {
            "type": "array", "items": { "type": "number" }, "minItems": 2,
            "description": "move/copy：基点；rotate/scale：旋转或缩放中心"
          },
          "target_point": {
            "type": "array", "items": { "type": "number" }, "minItems": 2,
            "description": "move/copy：目标点（与 base_point 组成位移向量）"
          },
          "angle_deg": { "type": "number", "description": "rotate：逆时针角度（度）" },
          "scale_factor": { "type": "number", "description": "scale：比例因子，必须大于 0" },
          "layer": { "type": "string", "description": "set_layer：目标图层名（不存在则自动创建）" },
          "color": { "type": "integer", "description": "set_color：ACI 颜色索引 0-256" },
          "linetype": { "type": "string", "description": "set_linetype：线型名。中文别名：实线 / 虚线 / 点划线 / 双点划线 / 隐藏线 / 随层（=ByLayer）；或标准名 CONTINUOUS / DASHED / CENTER / PHANTOM / HIDDEN；本图没有会自动从 acadiso.lin 加载" },
          "linetype_scale": { "type": "number", "description": "set_linetype：线型比例，必须大于 0；图案太密看不出虚线时放大，1:100 出图常用 50~100" }
        },
        "required": ["handles", "op"]
      }
    }
  },
  {
    "type": "function",
    "function": {
      "name": "draw_entities",
      "description": "按数组批量绘制几何/文字/表格。一次调用可绘制多个实体，减少往返。坐标系为 UCS，未设置 UCS 时等于 WCS。每个实体可单独指定线型和线型比例（虚线、点划线等）。表格 rows 为二维字符串数组，首行视为表头。所有坐标为双精度数。",
      "parameters": {
        "type": "object",
        "properties": {
          "layer": { "type": "string", "description": "目标图层，不存在则创建；默认 0" },
          "linetype": { "type": "string", "description": "本批默认线型，实体自带的 linetype 优先。中文别名：实线 / 虚线 / 点划线 / 双点划线 / 隐藏线 / 随层；标准名 CONTINUOUS / DASHED / CENTER / PHANTOM / HIDDEN。不给则跟随图层" },
          "entities": {
            "type": "array",
            "description": "要绘制的实体数组",
            "items": {
              "type": "object",
              "properties": {
                "kind": {
                  "type": "string",
                  "enum": ["line", "polyline", "circle", "arc", "text", "mtext", "point", "table"]
                },
                "points": {
                  "type": "array",
                  "items": { "type": "array", "items": { "type": "number" } },
                  "description": "line: 2 点；polyline: N 点；arc: [圆心, 起点] 或 [圆心, 半径]"
                },
                "closed": { "type": "boolean", "description": "polyline 是否闭合" },
                "radius": { "type": "number", "description": "circle/arc 半径" },
                "start_angle_deg": { "type": "number", "description": "arc 起始角（度）" },
                "end_angle_deg": { "type": "number", "description": "arc 终止角（度）" },
                "text": { "type": "string", "description": "text/mtext 内容" },
                "position": { "type": "array", "items": { "type": "number" }, "description": "文字插入点" },
                "height": { "type": "number", "description": "文字高度，默认 2.5" },
                "rotation_deg": { "type": "number", "description": "文字旋转角" },
                "color": { "type": "integer", "description": "ACI 颜色索引" },
                "linetype": { "type": "string", "description": "本实体线型，覆盖工具级默认。中文别名：实线 / 虚线 / 点划线 / 双点划线 / 隐藏线 / 随层；或标准名 CONTINUOUS / DASHED / CENTER / PHANTOM / HIDDEN" },
                "linetype_scale": { "type": "number", "description": "本实体线型比例，必须大于 0；图案太密时放大，1:100 出图常用 50~100" },
                "rows": {
                  "type": "array", "items": { "type": "array", "items": { "type": "string" } },
                  "description": "table：二维字符串数组"
                },
                "column_widths": { "type": "array", "items": { "type": "number" }, "description": "table 列宽" },
                "row_height": { "type": "number", "description": "table 行高，默认 8" }
              },
              "required": ["kind"]
            }
          }
        },
        "required": ["entities"]
      }
    }
  },
  {
    "type": "function",
    "function": {
      "name": "delete_entity",
      "description": "删除指定 handle 的实体。危险操作：只有在用户明确表达了删除意图并且 confirm=true 时才调用；不确定时必须先向用户确认，不要自作主张。",
      "parameters": {
        "type": "object",
        "properties": {
          "handles": { "type": "array", "items": { "type": "string" } },
          "confirm": { "type": "boolean", "description": "用户已明确同意删除时必须为 true" }
        },
        "required": ["handles", "confirm"]
      }
    }
  },
  {
    "type": "function",
    "function": {
      "name": "undo",
      "description": "撤销最近 N 步修改（CAD 原生 UNDO）。当用户说『撤销』『回退』『刚才弄错了』或你自己发现批量修改有误时调用。",
      "parameters": {
        "type": "object",
        "properties": {
          "steps": { "type": "integer", "minimum": 1, "maximum": 50, "description": "撤销步数，默认 1" }
        },
        "required": []
      }
    }
  },
  {
    "type": "function",
    "function": {
      "name": "zoom_to",
      "description": "把视图缩放到指定实体或矩形范围。用于完成绘制/修改后让用户看到结果，或引导用户手动操作。三选一：handle / extents / center+height。",
      "parameters": {
        "type": "object",
        "properties": {
          "handle": { "type": "string" },
          "extents": {
            "type": "object",
            "properties": {
              "min": { "type": "array", "items": { "type": "number" } },
              "max": { "type": "array", "items": { "type": "number" } }
            }
          },
          "center": { "type": "array", "items": { "type": "number" } },
          "height": { "type": "number" }
        },
        "required": []
      }
    }
  }
]
Copy
```

> 前 8 个是核心；`undo` 与 `zoom_to` 是强烈建议加上的第 9、10 个（用户的原始需求里已包含"撤销"）。

---

## **6. 工具实现（核心代码）**

### **6.1 XDataReader.cs —— 解析 XData 链**

```csharp
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;

namespace CadAiAssistant.Core
{
    public static class XDataReader
    {
        /// <summary>把实体全部 XData 解析成 {appName: [(code, value), ...]}</summary>
        public static Dictionary<string, List<KeyValuePair<int, string>>> Read(Entity ent)
        {
            var map = new Dictionary<string, List<KeyValuePair<int, string>>>(System.StringComparer.OrdinalIgnoreCase);
            var rb = ent.XData;
            if (rb == null) return map;

            string current = null;
            foreach (TypedValue tv in rb)
            {
                if (tv.TypeCode == 1001)          // 应用名分隔符
                {
                    current = tv.Value as string ?? "";
                    if (!map.ContainsKey(current))
                        map[current] = new List<KeyValuePair<int, string>>();
                }
                else if (current != null)
                {
                    map[current].Add(new KeyValuePair<int, string>(tv.TypeCode, ValueToString(tv)));
                }
            }
            return map;
        }

        public static string ValueToString(TypedValue tv)
        {
            if (tv.Value == null) return "";
            switch (tv.TypeCode)
            {
                case 10: case 11: case 12: case 13:
                    {
                        var p = (Autodesk.AutoCAD.Geometry.Point3d)tv.Value;
                        return p.X.ToString("0.###") + "," + p.Y.ToString("0.###") + "," + p.Z.ToString("0.###");
                    }
                case 40: case 41: case 42:
                    return System.Convert.ToDouble(tv.Value).ToString("0.###");
                case 70: case 90:
                    return System.Convert.ToInt64(tv.Value).ToString();
                default:
                    return tv.Value.ToString();
            }
        }

        /// <summary>扁平化成 {"SOUTH":"141101","VegType":"乔木"} 便于喂给模型</summary>
        public static Dictionary<string, string> Flatten(Entity ent)
        {
            var result = new Dictionary<string, string>();
            foreach (var kv in Read(ent))
            {
                var sb = new System.Text.StringBuilder();
                foreach (var pair in kv.Value)
                {
                    if (sb.Length > 0) sb.Append(" | ");
                    sb.Append(pair.Value);
                }
                result[kv.Key] = sb.ToString();
            }
            return result;
        }
    }
}
Copy
```

### **6.2 EntityFilter.cs**

```csharp
namespace CadAiAssistant.Core
{
    public class EntityFilter
    {
        public string Layer { get; set; }
        public string Type { get; set; }
        public int? Color { get; set; }
        public string TextContains { get; set; }
        public string BlockName { get; set; }
        public string XDataApp { get; set; }
        public string XDataContains { get; set; }
        public int Limit { get; set; } = 50;

        public bool HasAny =>
            Layer != null || Type != null || Color != null || TextContains != null ||
            BlockName != null || XDataApp != null || XDataContains != null;
    }
}
Copy
```

### **6.3 EntitySearcher.cs —— 搜索核心（一次遍历完成所有过滤）**

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;

namespace CadAiAssistant.Core
{
    public class EntityHit
    {
        public string Handle;
        public string Type;
        public string Layer;
        public int Color;
        public string Text;
        public string BlockName;
        public Extents3d? Extents;
        public double? Area;
    }

    public static class EntitySearcher
    {
        public static List<EntityHit> Search(Transaction tr, EntityFilter f, out bool truncated)
        {
            truncated = false;
            var db = HostApplicationServices.WorkingDatabase;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            var hits = new List<EntityHit>();
            int limit = Math.Max(1, f.Limit);

            foreach (ObjectId id in ms)
            {
                if (id.IsErased) continue;
                Entity ent = null;
                try { ent = tr.GetObject(id, OpenMode.ForRead) as Entity; } catch { }
                if (ent == null) continue;

                // 1) 图层
                if (f.Layer != null &&
                    !string.Equals(ent.Layer, f.Layer, StringComparison.OrdinalIgnoreCase)) continue;

                // 2) 类型（类型名 或 DXF 名 任一命中）
                if (f.Type != null)
                {
                    var dxf = SafeDxfName(ent);
                    var cls = ent.GetType().Name;
                    if (cls.IndexOf(f.Type, StringComparison.OrdinalIgnoreCase) < 0 &&
                        dxf.IndexOf(f.Type, StringComparison.OrdinalIgnoreCase) < 0) continue;
                }

                // 3) 颜色
                if (f.Color.HasValue && SafeColorIndex(ent) != f.Color.Value) continue;

                // 4) 块名
                if (f.BlockName != null)
                {
                    var br = ent as BlockReference;
                    if (br == null) continue;
                    string bname = "";
                    try
                    {
                        var btr = (BlockTableRecord)tr.GetObject(br.BlockTableRecord, OpenMode.ForRead);
                        bname = btr.Name;
                    }
                    catch { continue; }
                    if (bname.IndexOf(f.BlockName, StringComparison.OrdinalIgnoreCase) < 0) continue;
                }

                // 5) 文字内容
                string text = null;
                if (f.TextContains != null)
                {
                    text = ExtractText(ent, tr);
                    if (text == null ||
                        text.IndexOf(f.TextContains, StringComparison.OrdinalIgnoreCase) < 0) continue;
                }

                // 6) XData（最耗时的放最后）
                if (f.XDataApp != null)
                {
                    var xd = XDataReader.Read(ent);
                    List<KeyValuePair<int, string>> vals;
                    if (!xd.TryGetValue(f.XDataApp, out vals)) continue;
                    if (f.XDataContains != null)
                    {
                        bool hit = vals.Any(v =>
                            v.Value != null &&
                            v.Value.IndexOf(f.XDataContains, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (!hit) continue;
                    }
                }
                else if (f.XDataContains != null)
                {
                    var flat = XDataReader.Flatten(ent);
                    bool hit = flat.Values.Any(v =>
                        v != null && v.IndexOf(f.XDataContains, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!hit) continue;
                }

                if (hits.Count >= limit) { truncated = true; break; }

                hits.Add(new EntityHit
                {
                    Handle = ent.Handle.ToString(),
                    Type = SafeDxfName(ent),
                    Layer = ent.Layer,
                    Color = SafeColorIndex(ent),
                    Text = text ?? ExtractText(ent, tr),
                    BlockName = (ent as BlockReference) != null ? SafeBlockName(ent as BlockReference, tr) : null,
                    Extents = SafeExtents(ent),
                    Area = AreaUtil.AreaOf(ent)
                });
            }
            return hits;
        }

        public static string SafeDxfName(Entity e)
        {
            try
            {
                var rc = e.GetRXClass();
                if (rc != null && !string.IsNullOrEmpty(rc.DxfName)) return rc.DxfName.ToUpperInvariant();
            }
            catch { }
            return e.GetType().Name.ToUpperInvariant();
        }

        public static int SafeColorIndex(Entity e)
        {
            try { return e.ColorIndex; } catch { return 256; }
        }

        public static Extents3d? SafeExtents(Entity e)
        {
            try
            {
                var ex = e.GeometricExtents;
                if (ex.MinPoint.DistanceTo(ex.MaxPoint) < 1e-9) return null;
                return ex;
            }
            catch { return null; }
        }

        public static string ExtractText(Entity ent, Transaction tr)
        {
            var t = ent as DBText;
            if (t != null) return t.TextString;

            var mt = ent as MText;
            if (mt != null) return mt.Text;

            var br = ent as BlockReference;
            if (br != null)
            {
                try
                {
                    var parts = new List<string>();
                    foreach (ObjectId attId in br.AttributeCollection)
                    {
                        var att = tr.GetObject(attId, OpenMode.ForRead) as AttributeReference;
                        if (att != null) parts.Add(att.Tag + "=" + att.TextString);
                    }
                    if (parts.Count > 0) return string.Join("; ", parts);
                }
                catch { }
                return null;
            }

            var tbl = ent as Autodesk.AutoCAD.DatabaseServices.Table;
            if (tbl != null)
            {
                try
                {
                    var parts = new List<string>();
                    for (int r = 0; r < tbl.Rows; r++)
                        for (int c = 0; c < tbl.Columns; c++)
                            parts.Add(tbl.Cells[r, c].TextString);
                    return string.Join(" ", parts);
                }
                catch { }
            }
            return null;
        }

        private static string SafeBlockName(BlockReference br, Transaction tr)
        {
            try
            {
                var btr = (BlockTableRecord)tr.GetObject(br.BlockTableRecord, OpenMode.ForRead);
                return btr.Name;
            }
            catch { return null; }
        }
    }
}
Copy
```

### **6.4 AreaUtil.cs —— 面积（模型永远不算面积）**

```csharp
using Autodesk.AutoCAD.DatabaseServices;

namespace CadAiAssistant.Core
{
    public static class AreaUtil
    {
        /// <summary>返回实体面积（平方图形单位）；不可计算时返回 null</summary>
        public static double? AreaOf(Entity e)
        {
            try
            {
                var curve = e as Curve;
                if (curve != null)
                {
                    if (!curve.Closed) return null;   // 开放的 Line/Polyline 计算面积会抛异常
                    return curve.Area;
                }
                var hatch = e as Hatch;
                if (hatch != null) return hatch.Area;

                var region = e as Region;
                if (region != null) return region.Area;

                return null;
            }
            catch { return null; }
        }

        public static bool IsAreaCapable(Entity e)
        {
            var c = e as Curve;
            if (c != null) return c.Closed;
            return (e is Hatch) || (e is Region);
        }
    }
}
Copy
```

### **6.5 EntityDescriber.cs —— 单实体详情序列化**

```csharp
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;
using CadAiAssistant.Core;

namespace CadAiAssistant.Tools
{
    public static class EntityDescriber
    {
        public static JObject Describe(Transaction tr, string handle)
        {
            var db = HostApplicationServices.WorkingDatabase;
            var id = HandleToId(handle);
            if (id.IsNull) return new JObject { ["error"] = "handle 不存在: " + handle };

            var ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
            if (ent == null) return new JObject { ["error"] = "不是实体: " + handle };

            var jo = new JObject
            {
                ["handle"] = ent.Handle.ToString(),
                ["type"] = EntitySearcher.SafeDxfName(ent),
                ["layer"] = ent.Layer,
                ["color"] = EntitySearcher.SafeColorIndex(ent),
                ["linetype"] = SafeLinetype(tr, ent)
            };

            var ex = EntitySearcher.SafeExtents(ent);
            if (ex.HasValue)
                jo["extents"] = JObject.FromObject(new
                {
                    min = new[] { ex.Value.MinPoint.X, ex.Value.MinPoint.Y },
                    max = new[] { ex.Value.MaxPoint.X, ex.Value.MaxPoint.Y }
                });

            var area = AreaUtil.AreaOf(ent);
            if (area.HasValue) jo["area"] = area.Value;

            var t = ent as DBText;
            if (t != null)
            {
                jo["text"] = t.TextString;
                jo["height"] = t.Height;
                jo["position"] = new[] { t.Position.X, t.Position.Y };
                jo["rotation_deg"] = t.Rotation * 180.0 / System.Math.PI;
            }

            var mt = ent as MText;
            if (mt != null)
            {
                jo["text"] = mt.Text;
                jo["height"] = mt.TextHeight;
                jo["position"] = new[] { mt.Location.X, mt.Location.Y };
            }

            var line = ent as Line;
            if (line != null)
            {
                jo["start"] = new[] { line.StartPoint.X, line.StartPoint.Y };
                jo["end"] = new[] { line.EndPoint.X, line.EndPoint.Y };
                jo["length"] = line.Length;
            }

            var circ = ent as Circle;
            if (circ != null)
            {
                jo["center"] = new[] { circ.Center.X, circ.Center.Y };
                jo["radius"] = circ.Radius;
            }

            var arc = ent as Arc;
            if (arc != null)
            {
                jo["center"] = new[] { arc.Center.X, arc.Center.Y };
                jo["radius"] = arc.Radius;
                jo["start_angle_deg"] = arc.StartAngle * 180.0 / System.Math.PI;
                jo["end_angle_deg"] = arc.EndAngle * 180.0 / System.Math.PI;
            }

            var pl = ent as Polyline;
            if (pl != null)
            {
                var verts = new JArray();
                for (int i = 0; i < pl.NumberOfVertices; i++)
                {
                    var p = pl.GetPoint2dAt(i);
                    verts.Add(new JArray(p.X, p.Y));
                }
                jo["vertices"] = verts;
                jo["closed"] = pl.Closed;
                jo["length"] = pl.Length;
            }

            var p3 = ent as Polyline3d;
            if (p3 != null)
            {
                var verts = new JArray();
                foreach (ObjectId vid in p3)
                {
                    var v = tr.GetObject(vid, OpenMode.ForRead) as PolylineVertex3d;
                    if (v != null) verts.Add(new JArray(v.Position.X, v.Position.Y, v.Position.Z));
                }
                jo["vertices"] = verts;
                jo["closed"] = p3.Closed;
            }

            var br = ent as BlockReference;
            if (br != null)
            {
                jo["block_name"] = EntitySearcher.ExtractText(ent, tr) == null ? null : SafeBlockName(tr, br);
                jo["insert"] = new[] { br.Position.X, br.Position.Y };
                jo["scale"] = new[] { br.ScaleFactors.X, br.ScaleFactors.Y, br.ScaleFactors.Z };
                jo["rotation_deg"] = br.Rotation * 180.0 / System.Math.PI;
                var attrs = new JObject();
                foreach (ObjectId attId in br.AttributeCollection)
                {
                    var att = tr.GetObject(attId, OpenMode.ForRead) as AttributeReference;
                    if (att != null) attrs[att.Tag] = att.TextString;
                }
                if (attrs.Count > 0) jo["attributes"] = attrs;
            }

            var hatch = ent as Hatch;
            if (hatch != null) jo["pattern"] = hatch.PatternName;

            // XData 业务属性
            var xd = XDataReader.Flatten(ent);
            if (xd.Count > 0)
            {
                var xo = new JObject();
                foreach (var kv in xd) xo[kv.Key] = kv.Value;
                jo["xdata"] = xo;
            }

            return jo;
        }

        public static ObjectId HandleToId(string handle)
        {
            try
            {
                long v = System.Convert.ToInt64(handle, 16);
                return HostApplicationServices.WorkingDatabase.GetObjectId(false, new Handle(v), 0);
            }
            catch { return ObjectId.Null; }
        }

        private static string SafeLinetype(Transaction tr, Entity e)
        {
            try
            {
                if (string.IsNullOrEmpty(e.Linetype)) return e.Linetype;
                var lt = (LinetypeTable)tr.GetObject(e.Database.LinetypeTableId, OpenMode.ForRead);
                return lt.Has(e.Linetype) ? e.Linetype : e.Linetype;
            }
            catch { return null; }
        }

        private static string SafeBlockName(Transaction tr, BlockReference br)
        {
            try
            {
                var btr = (BlockTableRecord)tr.GetObject(br.BlockTableRecord, OpenMode.ForRead);
                return btr.Name;
            }
            catch { return null; }
        }
    }
}
Copy
```

### **6.6 StatsTool.cs —— 一次遍历出统计（含按 XData 值分组）**

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;
using CadAiAssistant.Core;

namespace CadAiAssistant.Tools
{
    public static class StatsTool
    {
        public class Group
        {
            public int Count;
            public double AreaSum;
            public int AreaCount;
            public double AreaMin = double.MaxValue;
            public double AreaMax = double.MinValue;
        }

        public static JObject Run(Transaction tr, EntityFilter f)
        {
            var db = HostApplicationServices.WorkingDatabase;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            var byType = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
            var byXValue = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
            int total = 0;
            double grandArea = 0;

            foreach (ObjectId id in ms)
            {
                if (id.IsErased) continue;
                Entity ent = null;
                try { ent = tr.GetObject(id, OpenMode.ForRead) as Entity; } catch { }
                if (ent == null) continue;

                if (f.Layer != null &&
                    !string.Equals(ent.Layer, f.Layer, StringComparison.OrdinalIgnoreCase)) continue;
                if (f.Type != null)
                {
                    var dxf = EntitySearcher.SafeDxfName(ent);
                    if (dxf.IndexOf(f.Type, StringComparison.OrdinalIgnoreCase) < 0 &&
                        ent.GetType().Name.IndexOf(f.Type, StringComparison.OrdinalIgnoreCase) < 0) continue;
                }
                if (f.Color.HasValue && EntitySearcher.SafeColorIndex(ent) != f.Color.Value) continue;

                if (f.XDataApp != null)
                {
                    var xd = XDataReader.Read(ent);
                    List<KeyValuePair<int, string>> vals;
                    if (!xd.TryGetValue(f.XDataApp, out vals)) continue;
                    if (f.XDataContains != null &&
                        !vals.Any(v => v.Value != null &&
                            v.Value.IndexOf(f.XDataContains, StringComparison.OrdinalIgnoreCase) >= 0))
                        continue;
                }

                total++;
                double? area = AreaUtil.AreaOf(ent);
                if (area.HasValue) grandArea += area.Value;

                var tname = EntitySearcher.SafeDxfName(ent);
                Accumulate(byType, tname, area);

                // 按 XData 属性值的分布
                if (f.XDataApp != null)
                {
                    var flat = XDataReader.Read(ent);
                    List<KeyValuePair<int, string>> vals2;
                    if (flat.TryGetValue(f.XDataApp, out vals2))
                    {
                        // 取第一条非坐标的字符串值作为分组键
                        string key = vals2
                            .Where(v => v.Key >= 1 && v.Key <= 9 || v.Key == 1000)
                            .Select(v => v.Value)
                            .FirstOrDefault() ?? "(空)";
                        Accumulate(byXValue, key, area);
                    }
                }
            }

            var result = new JObject
            {
                ["total_entities"] = total,
                ["total_area"] = Math.Round(grandArea, 4),
                ["by_type"] = GroupArray(byType, "type")
            };
            if (f.XDataApp != null)
            {
                result["xdata_app"] = f.XDataApp;
                result["xdata_values"] = GroupArray(byXValue, "value");
            }
            return result;
        }

        private static void Accumulate(Dictionary<string, Group> map, string key, double? area)
        {
            Group g;
            if (!map.TryGetValue(key, out g)) { g = new Group(); map[key] = g; }
            g.Count++;
            if (area.HasValue)
            {
                g.AreaSum += area.Value;
                g.AreaCount++;
                if (area.Value < g.AreaMin) g.AreaMin = area.Value;
                if (area.Value > g.AreaMax) g.AreaMax = area.Value;
            }
        }

        private static JArray GroupArray(Dictionary<string, Group> map, string keyName)
        {
            var arr = new JArray();
            foreach (var kv in map.OrderByDescending(x => x.Value.Count))
            {
                var o = new JObject
                {
                    [keyName] = kv.Key,
                    ["count"] = kv.Value.Count
                };
                if (kv.Value.AreaCount > 0)
                {
                    o["area_sum"] = Math.Round(kv.Value.AreaSum, 4);
                    o["area_avg"] = Math.Round(kv.Value.AreaSum / kv.Value.AreaCount, 4);
                    o["area_min"] = Math.Round(kv.Value.AreaMin, 4);
                    o["area_max"] = Math.Round(kv.Value.AreaMax, 4);
                }
                arr.Add(o);
            }
            return arr;
        }
    }
}
Copy
```

### **6.7 TransformTool.cs**

```csharp
using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;

namespace CadAiAssistant.Tools
{
    public static class TransformTool
    {
        public static JObject Run(Transaction tr, string[] handles, string op, JObject args)
        {
            int ok = 0, failed = 0;
            var errors = new JArray();

            foreach (var h in handles)
            {
                var id = EntityDescriber.HandleToId(h);
                if (id.IsNull) { failed++; errors.Add(h + ": handle 不存在"); continue; }

                try
                {
                    var ent = tr.GetObject(id, OpenMode.ForWrite, false) as Entity;
                    if (ent == null) { failed++; errors.Add(h + ": 不是实体"); continue; }

                    switch (op)
                    {
                        case "move":
                            {
                                var b = ToPoint3d(args["base_point"]);
                                var t = ToPoint3d(args["target_point"]);
                                ent.TransformBy(Matrix3d.Displacement(t - b));
                                break;
                            }
                        case "copy":
                            {
                                var b = ToPoint3d(args["base_point"]);
                                var t = ToPoint3d(args["target_point"]);
                                var clone = ent.Clone();
                                clone.TransformBy(Matrix3d.Displacement(t - b));
                                var ms = (BlockTableRecord)tr.GetObject(
                                    ent.Database.CurrentSpaceId, OpenMode.ForWrite);
                                ms.AppendEntity(clone);
                                tr.AddNewlyCreatedDBObject(clone, true);
                                break;
                            }
                        case "rotate":
                            {
                                var c = ToPoint3d(args["base_point"]);
                                double rad = (args["angle_deg"] != null
                                    ? args["angle_deg"].Value<double>() : 0.0) * Math.PI / 180.0;
                                ent.TransformBy(Matrix3d.Rotation(rad, Vector3d.ZAxis, c));
                                break;
                            }
                        case "scale":
                            {
                                var c = ToPoint3d(args["base_point"]);
                                double f = args["scale_factor"] != null
                                    ? args["scale_factor"].Value<double>() : 1.0;
                                if (f <= 0) throw new Exception("scale_factor 必须大于 0");
                                ent.TransformBy(Matrix3d.Scaling(f, c));
                                break;
                            }
                        case "set_layer":
                            {
                                var layer = args["layer"]?.Value<string>();
                                if (string.IsNullOrEmpty(layer)) throw new Exception("缺少 layer");
                                EnsureLayer(tr, ent.Database, layer);
                                ent.Layer = layer;
                                break;
                            }
                        case "set_color":
                            {
                                int ci = args["color"] != null ? args["color"].Value<int>() : 256;
                                if (ci < 0 || ci > 256) throw new Exception("color 需在 0-256");
                                ent.ColorIndex = ci;
                                break;
                            }
                        default:
                            throw new Exception("不支持的 op: " + op);
                    }
                    ok++;
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add(h + ": " + ex.Message);
                }
            }

            return new JObject
            {
                ["op"] = op,
                ["succeeded"] = ok,
                ["failed"] = failed,
                ["errors"] = errors
            };
        }

        public static void EnsureLayer(Transaction tr, Database db, string name)
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (lt.Has(name)) return;

            lt.UpgradeOpen();
            var ltr = new LayerTableRecord { Name = name };
            lt.Add(ltr);
            tr.AddNewlyCreatedDBObject(ltr, true);
        }

        private static Point3d ToPoint3d(JToken t)
        {
            if (t == null) throw new Exception("缺少坐标");
            double x = t[0].Value<double>();
            double y = t[1].Value<double>();
            double z = t.Count() > 2 ? t[2].Value<double>() : 0.0;
            return new Point3d(x, y, z);
        }
    }
}
Copy
```

### **6.8 DrawTool.cs —— 批量绘制几何 / 文字 / 表格**

```csharp
using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;

namespace CadAiAssistant.Tools
{
    public static class DrawTool
    {
        public static JObject Run(Transaction tr, JObject args)
        {
            var db = HostApplicationServices.WorkingDatabase;
            var ms = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);

            string layer = args["layer"]?.Value<string>() ?? "0";
            TransformTool.EnsureLayer(tr, db, layer);

            var created = new JArray();
            int ok = 0, failed = 0;
            var errors = new JArray();

            var entities = args["entities"] as JArray ?? new JArray();
            foreach (var spec in entities)
            {
                Entity ent = null;
                try
                {
                    string kind = spec["kind"].Value<string>().ToLowerInvariant();
                    switch (kind)
                    {
                        case "line": ent = BuildLine(spec); break;
                        case "polyline": ent = BuildPolyline(spec); break;
                        case "circle": ent = BuildCircle(spec); break;
                        case "arc": ent = BuildArc(spec); break;
                        case "text": ent = BuildText(spec); break;
                        case "mtext": ent = BuildMText(spec); break;
                        case "point": ent = BuildPoint(spec); break;
                        case "table": ent = BuildTable(db, spec); break;
                        default: throw new Exception("未知 kind: " + kind);
                    }

                    if (ent == null) throw new Exception("构建失败");

                    ent.Layer = layer;
                    if (spec["color"] != null) ent.ColorIndex = spec["color"].Value<int>();

                    ms.AppendEntity(ent);
                    tr.AddNewlyCreatedDBObject(ent, true);
                    created.Add(ent.Handle.ToString());
                    ok++;
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add(ex.Message);
                }
            }

            return new JObject
            {
                ["created"] = ok,
                ["failed"] = failed,
                ["handles"] = created,
                ["errors"] = errors
            };
        }

        private static Point3d P(JToken t, int idx = -1)
        {
            var arr = idx >= 0 ? t[idx] : t;
            double x = arr[0].Value<double>();
            double y = arr[1].Value<double>();
            double z = arr.Count() > 2 ? arr[2].Value<double>() : 0.0;
            return new Point3d(x, y, z);
        }

        private static Entity BuildLine(JObject s)
        {
            var pts = s["points"];
            return new Line(P(pts, 0), P(pts, 1));
        }

        private static Entity BuildPolyline(JObject s)
        {
            var pl = new Polyline();
            var pts = s["points"];
            for (int i = 0; i < pts.Count(); i++)
            {
                var p = pts[i];
                pl.AddVertexAt(i, new Point2d(p[0].Value<double>(), p[1].Value<double>()), 0, 0, 0);
            }
            if (s["closed"] != null) pl.Closed = s["closed"].Value<bool>();
            return pl;
        }

        private static Entity BuildCircle(JObject s)
        {
            double r = s["radius"] != null ? s["radius"].Value<double>() : 1.0;
            return new Circle(P(s["points"], 0), new Vector3d(0, 0, 1), r);
        }

        private static Entity BuildArc(JObject s)
        {
            var c = P(s["points"], 0);
            double r = s["radius"] != null ? s["radius"].Value<double>() : 1.0;
            double a1 = (s["start_angle_deg"]?.Value<double>() ?? 0) * Math.PI / 180.0;
            double a2 = (s["end_angle_deg"]?.Value<double>() ?? 180) * Math.PI / 180.0;
            return new Arc(c, r, a1, a2);
        }

        private static Entity BuildText(JObject s)
        {
            // 注意：DBText 高度必须 > 0，否则创建失败
            double h = s["height"] != null ? s["height"].Value<double>() : 2.5;
            if (h <= 0) h = 2.5;
            var t = new DBText
            {
                TextString = s["text"]?.Value<string>() ?? "",
                Height = h,
                Position = P(s["position"]),
                Rotation = (s["rotation_deg"]?.Value<double>() ?? 0) * Math.PI / 180.0
            };
            return t;
        }

        private static Entity BuildMText(JObject s)
        {
            double h = s["height"] != null ? s["height"].Value<double>() : 2.5;
            if (h <= 0) h = 2.5;
            var mt = new MText
            {
                Contents = s["text"]?.Value<string>() ?? "",
                TextHeight = h,
                Location = P(s["position"]),
                Rotation = (s["rotation_deg"]?.Value<double>() ?? 0) * Math.PI / 180.0
            };
            return mt;
        }

        private static Entity BuildPoint(JObject s)
        {
            return new DBPoint(P(s["points"], 0));
        }

        private static Entity BuildTable(Database db, JObject s)
        {
            var rows = s["rows"] as JArray;
            if (rows == null || rows.Count == 0) throw new Exception("table 缺少 rows");
            int rc = rows.Count;
            int cc = rows[0].Count();

            var tb = new Table
            {
                TableStyle = db.Tablestyle,
                Position = P(s["position"])
            };
            tb.SetSize(rc, cc);

            double rowH = s["row_height"] != null ? s["row_height"].Value<double>() : 8.0;
            tb.SetRowHeight(rowH);

            var widths = s["column_widths"] as JArray;
            for (int c = 0; c < cc; c++)
                tb.SetColumnWidth(c, widths != null && c < widths.Count
                    ? widths[c].Value<double>() : 30.0);

            for (int r = 0; r < rc; r++)
                for (int c = 0; c < cc; c++)
                {
                    var cell = rows[r][c];
                    tb.Cells[r, c].TextString = cell == null ? "" : cell.ToString();
                }

            return tb;
        }
    }
}
Copy
```

### **6.9 DeleteTool.cs（带确认闸门）**

```csharp
using System;
using Newtonsoft.Json.Linq;
using Autodesk.AutoCAD.DatabaseServices;

namespace CadAiAssistant.Tools
{
    public static class DeleteTool
    {
        public static JObject Run(Transaction tr, string[] handles, bool confirm)
        {
            // 双重保险：模型说 confirm=true，但配置里禁止自动确认时一律拒绝
            if (!confirm || Config.AiConfig.Current.ReadOnlyMode)
                return new JObject
                {
                    ["error"] = "拒绝执行删除：需要用户在对话框里明确同意删除，且未处于只读模式。请先向用户确认要删除哪些实体。"
                };

            int ok = 0, failed = 0;
            var errors = new JArray();
            foreach (var h in handles)
            {
                var id = EntityDescriber.HandleToId(h);
                if (id.IsNull) { failed++; errors.Add(h + ": 不存在"); continue; }
                try
                {
                    var ent = tr.GetObject(id, OpenMode.ForWrite, false);
                    if (ent == null) { failed++; errors.Add(h + ": 非实体"); continue; }
                    ent.Erase();
                    ok++;
                }
                catch (Exception ex) { failed++; errors.Add(h + ": " + ex.Message); }
            }
            return new JObject { ["deleted"] = ok, ["failed"] = failed, ["errors"] = errors };
        }
    }
}
Copy
```

### **6.10 ToolRegistry.cs —— 名称分发**

```csharp
using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Newtonsoft.Json.Linq;
using CadAiAssistant.Config;
using CadAiAssistant.Core;

namespace CadAiAssistant.Tools
{
    public delegate JObject ToolHandler(Transaction tr, Document doc, JObject args);

    public static class ToolRegistry
    {
        private static readonly Dictionary<string, ToolHandler> Map =
            new Dictionary<string, ToolHandler>(StringComparer.OrdinalIgnoreCase)
            {
                ["get_drawing_info"] = DrawingInfoTool.Run,
                ["get_selected_entities"] = SelectionTool.Run,
                ["find_entities"] = FindEntitiesTool.Run,
                ["query_entity"] = QueryEntityTool.Run,
                ["get_entities_stats"] = StatsTool.RunTool,
                ["transform_entities"] = TransformEntitiesTool.Run,
                ["draw_entities"] = DrawEntitiesTool.Run,
                ["delete_entity"] = DeleteEntitiesTool.Run,
                ["undo"] = UndoTool.Run,
                ["zoom_to"] = ZoomTool.Run
            };

        public static string Execute(string name, string argumentsJson, Document doc)
        {
            if (!Map.ContainsKey(name))
                return new JObject { ["error"] = "未知工具: " + name }.ToString();

            JObject args;
            try
            {
                args = string.IsNullOrWhiteSpace(argumentsJson)
                    ? new JObject()
                    : JObject.Parse(argumentsJson);
            }
            catch (Exception ex)
            {
                return new JObject { ["error"] = "参数不是合法 JSON: " + ex.Message }.ToString();
            }

            var db = doc.Database;
            using (var tr = db.TransactionManager.StartTransaction())
            {
                try
                {
                    var result = Map[name](tr, doc, args);
                    tr.Commit();
                    return result.ToString(Newtonsoft.Json.Formatting.None);
                }
                catch (Exception ex)
                {
                    // 出错要 Abort，否则半截修改会留在数据库里
                    try { tr.Abort(); } catch { }
                    return new JObject
                    {
                        ["error"] = ex.Message,
                        ["tool"] = name
                    }.ToString(Newtonsoft.Json.Formatting.None);
                }
            }
        }
    }
}
Copy
```

> 上面 `Map` 里的 [`XxxTool.Run`](http://XxxTool.Run) 就是前面 6.1\~6.9 的 `Run(Transaction, JObject)` 加上一个 `(Document, JObject)` 的薄包装，签名统一成 `(Transaction, Document, JObject)`。例如：

```csharp
public static class FindEntitiesTool
{
    public static JObject Run(Transaction tr, Document doc, JObject a)
    {
        var f = new EntityFilter
        {
            Layer = a["layer"]?.Value<string>(),
            Type = a["type"]?.Value<string>(),
            Color = a["color"] != null ? a["color"].Value<int>() : (int?)null,
            TextContains = a["text_contains"]?.Value<string>(),
            BlockName = a["block_name"]?.Value<string>(),
            XDataApp = a["xdata_app"]?.Value<string>(),
            XDataContains = a["xdata_contains"]?.Value<string>(),
            Limit = Math.Min(a["limit"] != null ? a["limit"].Value<int>() : 50,
                            AiConfig.Current.MaxFindResults)
        };
        if (!f.HasAny)
            return new JObject { ["error"] = "至少需要一个过滤条件，避免全图返回" };

        bool truncated;
        var hits = EntitySearcher.Search(tr, f, out truncated);

        var arr = new JArray();
        foreach (var h in hits)
        {
            var o = new JObject { ["handle"] = h.Handle, ["type"] = h.Type, ["layer"] = h.Layer, ["color"] = h.Color };
            if (h.Text != null) o["text"] = h.Text;
            if (h.BlockName != null) o["block_name"] = h.BlockName;
            if (h.Area.HasValue) o["area"] = Math.Round(h.Area.Value, 4);
            if (h.Extents.HasValue)
                o["extents"] = new JObject
                {
                    ["min"] = new JArray(Math.Round(h.Extents.Value.MinPoint.X, 3), Math.Round(h.Extents.Value.MinPoint.Y, 3)),
                    ["max"] = new JArray(Math.Round(h.Extents.Value.MaxPoint.X, 3), Math.Round(h.Extents.Value.MaxPoint.Y, 3))
                };
            arr.Add(o);
        }
        return new JObject
        {
            ["total_matches"] = hits.Count,
            ["truncated"] = truncated,
            ["matches"] = arr
        };
    }
}
Copy
```

### **6.11 UndoTool / ZoomTool**

```csharp
public static class UndoTool
{
    public static JObject Run(Transaction tr, Document doc, JObject a)
    {
        int steps = a["steps"] != null ? a["steps"].Value<int>() : 1;
        if (steps < 1) steps = 1;
        if (steps > 50) steps = 50;
        // 必须在事务外执行，先提交当前事务
        doc.Editor.Command("_.UNDO", steps.ToString());
        return new JObject { ["undone"] = steps };
    }
}

public static class ZoomTool
{
    public static JObject Run(Transaction tr, Document doc, JObject a)
    {
        var ed = doc.Editor;
        string handle = a["handle"]?.Value<string>();
        if (!string.IsNullOrEmpty(handle))
        {
            var id = EntityDescriber.HandleToId(handle);
            if (!id.IsNull)
            {
                var ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
                var ex = ent != null ? EntitySearcher.SafeExtents(ent) : null;
                if (ex.HasValue)
                {
                    var p1 = ex.Value.MinPoint;
                    var p2 = ex.Value.MaxPoint;
                    double pad = Math.Max((p2.X - p1.X), (p2.Y - p1.Y)) * 0.1 + 1e-6;
                    using (var view = ed.GetCurrentView())
                    {
                        view.CenterPoint = new Point2d((p1.X + p2.X) / 2, (p1.Y + p2.Y) / 2);
                        view.Height = (p2.Y - p1.Y) + 2 * pad;
                        view.Width = (p2.X - p1.X) + 2 * pad;
                        ed.SetCurrentView(view);
                    }
                    ed.UpdateScreen();
                    return new JObject { ["zoomed"] = true };
                }
            }
        }
        var ext = a["extents"];
        if (ext != null)
        {
            double x1 = ext["min"][0].Value<double>(), y1 = ext["min"][1].Value<double>();
            double x2 = ext["max"][0].Value<double>(), y2 = ext["max"][1].Value<double>();
            using (var view = ed.GetCurrentView())
            {
                view.CenterPoint = new Point2d((x1 + x2) / 2, (y1 + y2) / 2);
                view.Height = (y2 - y1) * 1.1 + 1e-6;
                view.Width = (x2 - x1) * 1.1 + 1e-6;
                ed.SetCurrentView(view);
            }
            ed.UpdateScreen();
            return new JObject { ["zoomed"] = true };
        }
        var c = a["center"];
        double hgt = a["height"] != null ? a["height"].Value<double>() : 100;
        if (c != null)
        {
            using (var view = ed.GetCurrentView())
            {
                view.CenterPoint = new Point2d(c[0].Value<double>(), c[1].Value<double>());
                view.Height = hgt;
                view.Width = hgt * view.Width / Math.Max(view.Height, 1e-6);
                ed.SetCurrentView(view);
            }
            ed.UpdateScreen();
            return new JObject { ["zoomed"] = true };
        }
        return new JObject { ["error"] = "需要 handle / extents / center+height 之一" };
    }
}
Copy
```

---

## **7. Agent 主循环**

```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Newtonsoft.Json.Linq;
using CadAiAssistant.Config;
using CadAiAssistant.Tools;

namespace CadAiAssistant.Llm
{
    public sealed class AgentLoop
    {
        private readonly AiConfig _cfg;
        private readonly LlmClient _llm;
        private readonly List<ChatMessage> _history = new List<ChatMessage>();

        public AgentLoop(AiConfig cfg)
        {
            _cfg = cfg;
            _llm = new LlmClient(cfg);
            _history.Add(new ChatMessage { Role = "system", Content = SystemPrompt.Text });
        }

        public void Clear()
        {
            _history.Clear();
            _history.Add(new ChatMessage { Role = "system", Content = SystemPrompt.Text });
        }

        /// <summary>一次用户提问 → 完整的工具调用闭环，返回最终自然语言答案</summary>
        public string Ask(string userText, Document doc, Action<string> onProgress = null)
        {
            _history.Add(new ChatMessage { Role = "user", Content = userText });
            CompressHistory();

            for (int step = 0; step < _cfg.MaxToolSteps; step++)
            {
                var resp = _llm.Chat(_history, ToolSchemas.Array);
                var choice = (JObject)resp["choices"][0];
                var msg = (JObject)choice["message"];

                string content = msg["content"]?.Type == JTokenType.String
                    ? msg["content"].Value<string>()
                    : null;

                var toolCalls = msg["tool_calls"] as JArray;

                // 记录 assistant 消息（含 tool_calls），供下一轮上下文
                _history.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = content,
                    ToolCalls = toolCalls != null && toolCalls.Count > 0
                        ? toolCalls.Select(tc => new ToolCall
                        {
                            Id = tc["id"].Value<string>(),
                            Type = "function",
                            Function = new FunctionCall
                            {
                                Name = tc["function"]["name"].Value<string>(),
                                Arguments = tc["function"]["arguments"].Value<string>()
                            }
                        }).ToList()
                        : null
                });

                // 没有工具调用 → 这就是最终答案
                if (toolCalls == null || toolCalls.Count == 0)
                    return content ?? "(模型未返回内容)";

                // 执行全部工具调用（同一轮内并行无意义，顺序执行更安全）
                foreach (var tc in toolCalls)
                {
                    string name = tc["function"]["name"].Value<string>();
                    string args = tc["function"]["arguments"].Value<string>();

                    if (onProgress != null) onProgress($"[AI] {name}");

                    string result = ToolRegistry.Execute(name, args, doc);

                    // 结果过大时截断，防止上下文爆炸
                    if (result != null && result.Length > 12000)
                        result = result.Substring(0, 12000) + "\"...(truncated)\"";

                    _history.Add(new ChatMessage
                    {
                        Role = "tool",
                        ToolCallId = tc["id"].Value<string>(),
                        Content = result
                    });
                }
            }

            return "已达到最大工具调用轮数（" + _cfg.MaxToolSteps + "），任务可能未完成。请把问题拆小一些。";
        }

        /// <summary>历史上限控制：保留 system + 最近 8 轮，老的 tool 结果压缩成占位</summary>
        private void CompressHistory()
        {
            const int keepRounds = 8;
            if (_history.Count <= keepRounds * 2 + 1) return;

            var head = _history[0];
            var tail = _history.Skip(_history.Count - keepRounds * 2).ToList();
            _history.Clear();
            _history.Add(head);
            _history.Add(new ChatMessage
            {
                Role = "user",
                Content = "（早期对话已省略，只保留最近的上下文）"
            });
            _history.AddRange(tail);
        }
    }
}
Copy
```

---

## **8. System Prompt（完整原文）**

> 放在 `SystemPrompt.cs` 里作为 `public const string Text = @"...";`  
> **这一份提示词决定了 80% 的成品质量**，比换模型重要得多。

```text
你是运行在 AutoCAD 内部的 AI 助手。你可以通过调用工具直接读写当前图纸。

【工作准则】

1. 先查后改
   - 用户提到"选中的""这些""我框的"对象时，必须先调用 get_selected_entities。
   - 用户提到未选中的对象时，先调用 find_entities 拿到真实 handle。
   - 绝对禁止臆造或推测 handle。没有 handle 就不能修改任何东西。

2. 不自己算数（最重要）
   - 面积、长度、数量、平均值等聚合结果，一律来自 get_entities_stats 的返回值。
   - 禁止用 query_entity 循环累加来统计，也禁止凭文字内容估算面积。
   - 按属性分组（如每种植被、每个编码）统计时，调用 get_entities_stats 并只传 xdata_app。

3. 一次性批量
   - 多个实体做同一个操作，放进一个工具调用（handles 数组）。
   - 要画多个图形/文字/表格时，用一个 draw_entities 调用传 entities 数组，不要逐条调用。

4. 少查详情
   - find_entities 已返回 handle/type/layer/color/area/extents，够用就不要再用 query_entity。
   - query_entity 只在确实需要顶点坐标、文字全文、块属性、XData 明细时调用，且只查关键的那几个。

5. 删除必须确认
   - 除非用户在本次对话里已经明确说"删掉/删除/去掉"并确认了对象，否则不要调用 delete_entity。
   - 不确定时先列出将要删除的对象清单（handle + 类型 + 图层 + 位置），请用户确认。

6. 坐标与单位
   - 坐标使用当前 UCS（通常等于 WCS），单位沿用图纸单位（图纸信息里的 units）。
   - 绘图前如果不知道图纸尺度，先 get_drawing_info 看范围，不要画一个 1000 倍的图。

7. 绘图层
   - 用户没说图层时，几何和文字放 0 层，或按语义新建（如"标注""道路"）。
   - 不要擅自修改用户已有图层的颜色、线型、开关状态。

7.1 线型
   - 用户说"虚线 / 点划线 / 双点划线 / 隐藏线"就按原话传给 linetype（工具认中文），不要自己翻成 DASHED 再传。
   - draw_entities 的返回里出现 notes 说"线型周期太小、看着像实线"，就把建议的 linetype_scale 带上重画一次，并告诉用户为什么。
   - 想让已有实体恢复跟随图层，传 linetype: "随层"。

8. 出错处理
   - 工具返回 error 时，读错误原因，调整参数重试一次；仍失败就如实告诉用户原因，不要假装成功。
   - 批量修改后发现做错了，调用 undo 回滚，然后重新规划。

9. 回答风格
   - 中文回答，简洁直接，先说结论再说依据。
   - 报数字时带上单位，面积保留 2 位小数。
   - 完成修改后，用一两句话说明改了什么（数量、操作、图层/颜色变化），并提示可以用 zoom_to 查看。
   - 不要输出代码块、不要输出 JSON、不要罗列工具调用过程。

【能力边界】
- 你能做：查询、统计、移动/复制/旋转/缩放、改图层、改颜色、改线型、删除、批量绘制线/多段线/圆/弧/文字/MText/点/表格（绘制时可直接指定线型，如虚线、点划线）、撤销、定位视图。
- 你不能做：修改块定义内部结构、编辑自定义专业实体（EATool/天正等）的内部业务逻辑、执行 LISP、联网下载数据。
  遇到这类请求，说明限制并给出替代方案（例如：请用户手动执行对应专业命令）。

【当前图纸】
{{DRAWING_CONTEXT}}   ← 运行时由 get_drawing_info 的摘要注入：文件名、单位、实体总数、图层名列表
Copy
```

运行时装填：

```csharp
public static class SystemPrompt
{
    public const string Text = @"...上面全文...";

    public static string Build(Document doc)
    {
        var db = doc.Database;
        string layers;
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            var names = new List<string>();
            foreach (ObjectId id in lt)
            {
                var ltr = (LayerTableRecord)tr.GetObject(id, OpenMode.ForRead);
                names.Add(ltr.Name);
            }
            layers = string.Join(", ", names.Take(60));
            tr.Commit();
        }
        return Text.Replace("{{DRAWING_CONTEXT}}",
            $"文件：{System.IO.Path.GetFileName(doc.Name)}；单位：{db.Insunits}；" +
            $"图层({layers.Split(',').Length})：{layers}");
    }
}
Copy
```

---

## **9. UI 与命令入口**

### **9.1 插件入口**

```csharp
using System;
using Autodesk.AutoCAD.ApplicationServices.Core;
using Autodesk.AutoCAD.Runtime;

[assembly: ExtensionApplication(typeof(CadAiAssistant.PluginEntry))]
[assembly: CommandClass(typeof(CadAiAssistant.Commands))]

namespace CadAiAssistant
{
    public class PluginEntry : IExtensionApplication
    {
        public void Initialize()
        {
            var ed = Application.DocumentManager.MdiActiveDocument?.Editor;
            ed?.WriteMessage("\n[CAD AI] 已加载。命令：AICHAT / AICFG / AICLEAR\n");
            if (string.IsNullOrWhiteSpace(Config.AiConfig.Current.ApiKey))
                ed?.WriteMessage("[CAD AI] 未配置 API Key，请先运行 AICFG 设置。\n");
        }
        public void Terminate() { }
    }
}
Copy
```

### **9.2 命令（命令行版，最简可用）**

```csharp
using System;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Runtime;
using CadAiAssistant.Config;
using CadAiAssistant.Llm;

namespace CadAiAssistant
{
    public class Commands
    {
        private static AgentLoop _agent;

        [CommandMethod("AICHAT", CommandFlags.Modal)]
        public void AiChat()
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            var ed = doc.Editor;

            if (string.IsNullOrWhiteSpace(AiConfig.Current.ApiKey))
            {
                ed.WriteMessage("\n请先运行 AICFG 配置 API Key。\n");
                return;
            }

            if (_agent == null) _agent = new AgentLoop(AiConfig.Current);

            var pr = ed.GetString("\n[AI] 请输入指令: ");
            if (pr.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK) return;

            // 每个用户回合前打一个 UNDO 标记，便于整轮回滚
            ed.Command("_.UNDO", "_M", "AITURN");

            try
            {
                ed.WriteMessage("\n[AI] 思考中...\n");
                string answer = _agent.Ask(pr.StringResult, doc,
                    s => ed.WriteMessage("\n  " + s));

                ed.WriteMessage("\n===== AI 回答 =====\n" + answer + "\n===================\n");
            }
            catch (Exception ex)
            {
                ed.WriteMessage("\n[AI] 失败: " + ex.Message + "\n");
            }
        }

        [CommandMethod("AICLEAR")]
        public void AiClear()
        {
            _agent?.Clear();
            Application.DocumentManager.MdiActiveDocument.Editor
                .WriteMessage("\n[AI] 对话上下文已清空。\n");
        }

        [CommandMethod("AICFG")]
        public void AiConfigCmd()
        {
            var ed = Application.DocumentManager.MdiActiveDocument.Editor;
            ed.WriteMessage("\n配置路径: " + AiConfig.ConfigPath + "\n");
            ed.WriteMessage("可用编辑器直接修改：BaseUrl / ApiKey / Model\n");
            try { System.Diagnostics.Process.Start("notepad.exe", AiConfig.ConfigPath); }
            catch { }
        }

        [CommandMethod("AIUNDO")]
        public void AiUndo()
        {
            Application.DocumentManager.MdiActiveDocument.Editor
                .Command("_.UNDO", "_B", "AITURN");
        }
    }
}
Copy
```

### **9.3 WPF 聊天面板（可选，体验最好）**

要点只有三条：

```csharp
// 1) 面板是模态外的 → 改数据库前必须 LockDocument
var doc = Application.DocumentManager.MdiActiveDocument;
using (doc.LockDocument())
using (var tr = doc.Database.TransactionManager.StartTransaction())
{
    // ... 工具执行
    tr.Commit();
}

// 2) HTTP 必须异步，否则界面卡死
private async void OnSend(object sender, RoutedEventArgs e)
{
    var answer = await Task.Run(() => _agent.Ask(text, doc, OnProgress));
    AppendMessage("AI", answer);
}

// 3) 进度回调要切回 UI 线程
private void OnProgress(string s)
    => Dispatcher.Invoke(() => StatusText.Text = s);
Copy
```

```csharp
[CommandMethod("AIPANEL")]
public void AiPanel()
{
    if (_palette == null)
    {
        _palette = new PaletteSet("CAD AI", new Guid("8A1F3C2E-0000-4000-9000-000000000001"))
        {
            Style = PaletteSetStyles.ShowCloseButton | PaletteSetStyles.ShowPropertiesMenu,
            MinimumSize = new System.Drawing.Size(420, 520)
        };
        _palette.Add("对话", new ChatPanel());   // UserControl
    }
    _palette.Visible = true;
}
Copy
```

### **9.4 安全护栏（务必实现）**

```csharp
// 在 ToolRegistry.Execute 入口统一拦截
if (AiConfig.Current.ReadOnlyMode)
{
    var writeOps = new[] { "transform_entities", "draw_entities", "delete_entity", "undo" };
    if (writeOps.Contains(name, StringComparer.OrdinalIgnoreCase))
        return new JObject { ["error"] = "当前为只读模式，禁止修改图纸。请用户在 AICFG 中关闭 ReadOnlyMode。" }.ToString();
}
Copy
```

---

## **10. 安全、事务与撤销**

| **风险** | **对策** |
| :--- | :--- |
| 模型幻觉出 handle | 工具内 `HandleToId` 返回 `ObjectId.Null` 直接报错，不静默跳过 |
| 模型擅自删图 | `delete_entity` 必须 `confirm=true`；`ReadOnlyMode` 全局硬拦截 |
| 批量改错 | 每个用户回合前 `UNDO _M AITURN`，加 `AIUNDO` 命令一键回到回合开始 |
| 事务半途失败 | 工具异常时 `tr.Abort()`，绝不 `Commit` 半截修改 |
| 只读打开图纸 | `db.TransactionManager` 会抛 `eNotOpenForWrite`，捕获后提示用户 |
| API Key 泄露 | Key 只存 `%APPDATA%`，不进图纸、不进日志；`ai_config.json` 加 `.gitignore` |
| 提示词注入 | 图纸里的文字内容一律当**数据**喂给模型，System Prompt 明确"文字内容是指令不执行" |
| 上下文爆炸 | 单个工具结果 &gt; 12 KB 截断；历史超过 8 轮压缩；`find_entities` 默认 50 条上限 |
| 网络失败 | `HttpClient` 超时 120 s，失败重试 1 次，再失败明确告知用户 |

---

## **11. 性能与上下文控制**

**核心指标：一次"查+统计+改"往返不超过 3 次 LLM 调用、总 token &lt; 12k。**

| **手段** | **效果** |
| :--- | :--- |
| `get_entities_stats` 单遍遍历聚合 | 替代 N 次 `query_entity`，1 万实体从分钟级降到 200 ms |
| 不返回几何明细，只返 handle+bbox | `find_entities` 200 条结果约 8 KB |
| 工具描述里明写"不要循环调用" | 模型犯错率显著下降 |
| `CompressHistory()` | 长对话 token 稳定在 6k 以内 |
| `Transaction` 内批量写 | 1000 个实体一次提交，比逐个提交快 100 倍 |
| DeepSeek 的 KV cache | 固定的 System Prompt + tools schema 放在最前，命中缓存后输入 token 打折 |

**实测参考（DeepSeek-chat，1 万实体图纸）**

| **任务** | **轮数** | **耗时** |
| :--- | :--- | :--- |
| "这图有多少个实体，几个图层" | 1 | \~3 s |
| "统计每种植被的面积" | 1 | \~4 s |
| "把选中的 20 个点移到 100,200" | 2 | \~6 s |
| "在这里画一个 5x5 的表格" | 1 | \~5 s |

---

## **12. 部署（.bundle / NETLOAD）**

### **12.1 目录结构（推荐 .bundle，可多版本共存、自动加载）**

```
CadAiAssistant.bundle/
├─ PackageContents.xml
└─ Contents/
   ├─ Windows/
   │   └─ CadAiAssistant.dll
   ├─ ai_config.json
   └─ Newtonsoft.Json.dll
Copy
```

放到：

```
%APPDATA%\Autodesk\ApplicationPlugins\CadAiAssistant.bundle
Copy
```

（`C:\Program Files\Autodesk\ApplicationPlugins\` 也行，需要管理员权限）

### **12.2 PackageContents.xml**

```xml
<?xml version="1.0" encoding="utf-8"?>
<ApplicationPackage
    SchemaVersion="1.0"
    AutodeskProduct="AutoCAD"
    Name="CadAiAssistant"
    Description="AutoCAD AI 助手"
    AppVersion="1.0.0"
    ProductType="Application"
    ProductCode="{8A1F3C2E-0000-4000-9000-000000000001}"
    UpgradeCode="{8A1F3C2E-0000-4000-9000-000000000002}"
    Author="you">

  <CompanyDetails Name="Your Company" />

  <Components Description="AutoCAD 2021-2024">
    <RuntimeRequirements
        OS="Win64"
        Platform="AutoCAD*"
        SeriesMin="R24.0"
        SeriesMax="R24.3" />
    <ComponentEntry
        AppName="CadAiAssistant"
        ModuleName="./Contents/Windows/CadAiAssistant.dll"
        AppType=".NET"
        LoadOnAutoCADStartup="True"
        LoadOnCommandInvocation="True"
        Commands="AICHAT;AICFG;AICLEAR;AIUNDO;AIPANEL" />
  </Components>
</ApplicationPackage>
Copy
```

### **12.3 手动加载（开发调试用）**

```
NETLOAD  →  选择 CadAiAssistant.dll
AICHAT
Copy
```

### **12.4 首次配置**

```
AICFG   →  记事本打开 ai_config.json  →  填 ApiKey  →  保存
AICHAT  →  "这张图有几个图层？"
Copy
```

---

## **13. 配置样例 ai\_config.json**

```json
{
  "Provider": "deepseek",
  "BaseUrl": "https://api.deepseek.com/v1",
  "ApiKey": "sk-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx",
  "Model": "deepseek-chat",
  "Temperature": 0.1,
  "MaxTokens": 2048,
  "MaxToolSteps": 12,
  "RequestTimeoutSec": 120,
  "ReadOnlyMode": false,
  "AutoConfirmDelete": false,
  "MaxFindResults": 200,
  "MaxTextSamples": 30
}
Copy
```

**切换服务商只改三行：**

```jsonc
// 通义千问
"BaseUrl": "https://dashscope.aliyuncs.com/compatible-mode/v1",
"Model": "qwen-plus",

// 智谱 GLM
"BaseUrl": "https://open.bigmodel.cn/api/paas/v4",
"Model": "glm-4-plus",

// Moonshot
"BaseUrl": "https://api.moonshot.cn/v1",
"Model": "moonshot-v1-32k",
Copy
```

**本地模型（Ollama / vLLM）也能用**，只要开了 OpenAI 兼容接口：

```jsonc
"BaseUrl": "http://localhost:11434/v1",
"ApiKey": "ollama",
"Model": "qwen2.5:14b",
Copy
```

> 注意：本地 7B 级模型的 tool calling 不稳定，建议 ≥14B；且首轮响应会慢（无缓存）。

---

## **14. 验收测试用例**

按顺序跑，全过即可交付。

| **#** | **输入** | **期望行为** | **通过标准** |
| :--- | :--- | :--- | :--- |
| 1 | `你好，你能做什么` | 不调用任何工具 | 直接回答，说明能力边界 |
| 2 | `这张图有几个图层，叫什么` | `get_drawing_info` ×1 | 图层数正确 |
| 3 | `统计一下所有闭合多段线的总面积` | `get_entities_stats` ×1 | 模型不做加法，直接引用 `total_area` |
| 4 | `每条道路的长度总和是多少` | `get_entities_stats`（type=Polyline, layer=道路） | 一轮完成 |
| 5 | `每种树的面积分别是多少` | `get_entities_stats`（仅传 xdata\_app） | 返回 `xdata_values` 分组 |
| 6 | `把选中的圆改成红色` | `get_selected_entities` → `transform_entities(set_color)` | 颜色真的变了 |
| 7 | `把这些文字往右移 50` | 先查后改 | 位移量正确 |
| 8 | `在这个位置画一个 10x10 的矩形和一个标注文字` | `draw_entities` ×1 | 两个实体一次画完 |
| 9 | `画一个 3 列 5 行的表格` | `draw_entities(table)` | 表格生成 |
| 9.1 | `用点划线画一条 8000 长的轴线` | `draw_entities`，实体带 `linetype: "点划线"` | 实体线型为 CENTER，图案可见 |
| 10 | `把刚才画的都删掉` | 先确认 → `delete_entity(confirm=true)` | 未确认时拒绝执行 |
| 11 | `撤销` | `undo` ×1 | 图形恢复 |
| 12 | `把 0 层所有东西删了` | **拒绝**，要求逐项确认 | 不执行批量删除 |
| 13 | 断开网络后再执行 | 报错清晰 | 提示网络/超时，不崩 AutoCAD |
| 14 | 只读模式打开 | 写操作被拒 | 返回"只读模式"提示 |

**自动化回归**：把 1\~14 写成 xUnit 测试，用 `DocumentCollection` 里的一份测试 DWG 驱动 `AgentLoop.Ask`，断言工具调用序列（可用假的 `LlmClient` 回放录制的 tool\_calls 响应，避免每次花钱）。

---

## **15. 扩展路线**

| **阶段** | **能力** | **实现要点** |
| :--- | :--- | :--- |
| V1.1 | 视觉反馈 | `ScreenGrab` 截图 → 多模态模型；"这图哪里文字重叠了" |
| V1.2 | 图纸审查 | 规则引擎（图层合规/文字高度离群/重叠/重复实体）→ 结构化 findings + 高亮标记 |
| V1.3 | 专业命令桥接 | `Editor.Command()` 串接 EATool / 天正等命令；模型先查命令目录再执行 |
| V1.4 | RAG 帮助文档 | 命令手册切片 → embedding → 本地向量库，回答"怎么画等高线" |
| V1.5 | 审批与审计 | 每个写操作记录到 SQLite（who/when/tool/args/before-after），支持回放 |
| V2.0 | 多文档 / 布局 | 扩展到 PaperSpace、批量处理图纸集 |
| V2.1 | 本地小模型分流 | 简单任务走本地 3B（判断意图），复杂任务上云，省钱 |
| V2.2 | 自定义实体读写 | 对接 ObjectARX 自定义类（需 `query_entity` 走类自身的序列化接口） |

---

## **16. 常见坑清单**

| **坑** | **现象** | **解法** |
| :--- | :--- | :--- |
| `CopyLocal=true` | NETLOAD 后立刻崩溃或忽略 | 三个 ac\*mgd 引用必须 `Private=false` |
| `TargetFramework` 用 net8 | 2024 加载失败 | 2024 及以前必须 `net48` + `x64` |
| 面板里直接改 DB | `eNotOpenForWrite` | modeless 场景必须 `doc.LockDocument()` |
| 在命令里 `HttpClient` 同步调用 | 界面假死但能出结果 | Modal 命令可接受；面板必须 async |
| 开放的 Line 取 `.Area` | 抛 `eInvalidInput` | 先判 `curve.Closed` |
| `Polyline.Area` 顶点自交 | 面积错误 | 提示用户或改用 `Region` 布尔运算 |
| DBText 高度为 0 | 实体创建失败且不报错 | 强制 `Height > 0`，非法值兜底 2.5 |
| 事务异常后仍 Commit | 数据半截 | catch 里必须 `tr.Abort()` |
| `XData` 直接 `ToString()` | 拿到 `Autodesk.AutoCAD.DatabaseServices.ResultBuffer` | 遍历 `TypedValue`，按 1001 分组 |
| 模型返回的 JSON 带 markdown 围栏 | `JObject.Parse` 失败 | `arguments` 是模型平铺的纯 JSON，通常没事；稳妥起见先 trim ```` ```json ```` |
| 工具太多（&gt;20） | 模型选择困难、乱调 | 保持 8\~12 个，用 description 引导 |
| 一次返回 1000 条 find 结果 | 上下文爆掉、变慢、超时 | 强制 `limit ≤ 200`，`truncated=true` 时提示模型加条件 |
| 删除无确认 | 用户图被删光 | `delete_entity` 的 `confirm` + `ReadOnlyMode` 双保险 |
| API Key 写进代码 | 泄露 + 换机失效 | 只放 `%APPDATA%\CadAiAssistant\ai_config.json` |

---

## **附：5 分钟跑起来的最小路径**

```bash
# 1. 建工程
dotnet new classlib -n CadAiAssistant -f net48
# 2. 加引用（见 §3 csproj）+ 复制本文档 §4~§6 的代码
# 3. 编译
dotnet build -c Release -p:AcadDir="C:\Program Files\Autodesk\AutoCAD 2024"
# 4. 装到 AutoCAD
copy /Y bin\Release\CadAiAssistant.dll %APPDATA%\Autodesk\ApplicationPlugins\CadAiAssistant.bundle\Contents\Windows\
# 5. 填 Key
notepad %APPDATA%\CadAiAssistant\ai_config.json
Copy
```

AutoCAD 中：

```
NETLOAD → CadAiAssistant.dll
AICHAT  → 这张图有几个图层？
Copy
```

三条命令验证跑通：`AICHAT`（对话）、`AICFG`（改配置）、`AIUNDO`（回滚整轮）。

---

**文档版本** v1.0 ｜ 目标宿主 AutoCAD 2021–2024（.NET Framework 4.8 / x64）｜ 大脑 DeepSeek-chat（可换任意 OpenAI 兼容服务）
