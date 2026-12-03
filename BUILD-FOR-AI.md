# CadAI 复刻施工方案（给 AI 读）

> **读者**：一个具备 .NET / AutoCAD 二次开发能力，但**没有任何本项目上下文**的 AI 代理。
> **目标**：读完这一份文件，你能从空目录构建出一个与原版**行为等价**的 CadAI ——
> 一个跑在 AutoCAD 进程内、带停靠面板、能用自然语言读写图纸、并能被外部代理直连调工具的插件。
> **怎么用这份文件**：不要通读一遍就凭记忆动手。按 §13 的里程碑逐段做，每段结束跑 §10 对应的验收项；
> 验收不过就停在原地修，别往下堆功能。本文件的"必须/禁止"是硬约束，"建议"才可以自行取舍。

---

## §0 什么叫"构建出相同的 CadAI"

交付物不是"一份代码"，而是下面这套东西都能跑起来。**判定标准是行为，不是代码行数。**

| # | 能力 | 通过判据（必须能复现） |
|---|---|---|
| 1 | 可加载 | `NETLOAD` 后命令行打印 `[CadAI] 已加载 v… (build MM-dd HH:mm)，服务地址 http://127.0.0.1:xxxxx。` |
| 2 | 有面板 | `AICHAT` 在 CAD 右侧停靠一个 WebView2 面板，可拖动/浮动/随工作空间保存 |
| 3 | 能配模型 | 面板设置里能填供应商端点+Key、点"测试连接"打 `GET {base}/models` 并列出可用模型 |
| 4 | 能读图 | 问"这张图里有什么"，`get_drawing_info` 返回**真实**文件名/单位/图层/实体数 |
| 5 | 能改图 | `draw_entities` 画一个矩形后，实体数真的 +1；`check_drawing` 能返回结构化 findings |
| 6 | 有闸门 | `delete_entity` 不带 `confirm=true` 被服务端拒绝；`apply_ops` 默认 `dry_run` 返回 plan 且图纸零改动 |
| 7 | 能被直连 | 外部进程读 `runtime.json` 拿到端口+令牌，`POST /api/tool` 能直接执行工具，无令牌返回 401 |
| 8 | 双包 | net472 产物能在 2015~2024 任一版本 `NETLOAD`；net8 产物能在 2025+ 上跑 |
| 9 | 可绿色迁移 | 只拷目录就能换机；配置/记忆/skills 都在包内 `users\`，不写注册表，删掉能重建 |
| 10 | 弱网可用 | 只有明文 HTTP 到 127.0.0.1；不依赖外网（除模型 API 本身） |

**量级参考**（帮你判断自己是不是漏了一大块，不是硬指标）：
Core 约 5.5k 行 C#、Acad 约 6k 行 C#、`chat.html` 约 1.8k 行、34 个工具、两个产物目录分别 6 / 8 个文件。

---

## §1 不可动摇的七条

这七条是踩出来的，任何一条改掉都会推翻架构或让产品在真机上不可用。

**① 目标框架按"运行时"切，不按 CAD 年份切。**
只做两个产物：`net472` 和 `net8.0-windows`。不要"2020 一个、2022 一个、2024 一个"——那是维护地狱，
且没有必要（见 ②）。

**② net472 必须用**最老**的 API 编译，net8 必须钉住具体 NuGet 版本。**
`acdbmgd / acmgd / accoremgd / AcWindows` 都是**非强名称**程序集（PublicKey 为空），
CLR 只按简单名绑定、**不校验 AssemblyVersion**。所以用 AutoCAD 2015 的 API（acdbmgd 20.0.0.0）
编出来的 DLL，在 24.3 的宿主里照样绑得上。反过来必崩：用新 API 编、跑老宿主 = `MissingMethodException`。

```
net472  → NuGet AutoCAD.NET 20.0.1   （2015 API，故意取最低）→ 覆盖 R20.0~R24.3
net8    → NuGet AutoCAD.NET 25.1.0   （2026 API）           → 覆盖 R25.0~R26.0
```

**禁止用 `25.1.1`**：那是 AutoCAD 2026.1.2（.NET 10 宿主）的包，只带 `net10.0` 资产，net8 目标还原就会失败。

**③ CAD 数据库 API 只能在主线程 + 持文档锁调用。**
HTTP 线程永远不直接碰 `Database`。统一走一个 `CadDispatcher`：入队 → `Application.Idle` 出队执行 →
`TaskCompletionSource` 回结果 → 外层 `doc.LockDocument()`。绕过它 = 随机崩溃 / 静默死锁。

**④ 开关图纸（new/open/save/close）不能走 Idle。**
`DocumentManager.Open/Add/Close` 在 `Application.Idle` 回调里执行会触发 CAD 未处理 NRE，弹模态框把主线程和
HTTP 队列一起堵死。必须走 `[CommandMethod("CADAI_DOCOP", CommandFlags.Session)]` +
`SendStringToExecute` 的命令上下文通道（见 §6.5）。

**⑤ LLM 不遍历实体。**
所有遍历/过滤/聚合在 CAD 进程内一次算完，只回摘要和 handle。统计类请求必须由 `get_entities_stats`
服务端聚合；`query_entity` 只用于看单个对象，禁止循环调用。

**⑥ 一切写操作都有闸门，且预演与真做走同一条代码路径。**
`dry_run` 默认 true；`confirm=true` 才落盘；批量用 `apply_ops`：同一事务内全部执行，任一失败整批 `Abort`。
不要在"预览"分支里写一套简化逻辑——那必然出现"预览说 12 处、实际改 13 处"。

**⑦ 系统提示词必须逐字节稳定。**
动态内容（文件名、图层数、选择集大小）一律拼到 **user 消息开头**，不许进 system。
DeepSeek 的上下文缓存按前缀逐字节命中；实测把图况放 system 末尾会让 `hit` 从 2176 掉到 0。

另加两条工程纪律：

- **`chat.html` 是内嵌资源**：改完必须重新编译，光重启 CAD 无效。
- **`dotnet build` 必须 `-t:Rebuild`**：MSBuild 增量只看时间戳，系统时间回退会静默发出旧 DLL。

---

## §2 版本与依赖矩阵

| 项 | 取值 | 说明 |
|---|---|---|
| .NET SDK | 8.0.x（实测 8.0.426） | 足够编 `net472` + `net8.0-windows`，不需要 SDK 10 |
| 平台 | x64 | 32 位 AutoCAD 加载不了；要覆盖得另加 x86 目标 |
| `AutoCAD.NET`（net472） | `20.0.1` | 带出 `AutoCAD.NET.Core`(AcCoreMgd) / `AutoCAD.NET.Model`(AcDbMgd) |
| `AutoCAD.NET`（net8） | `25.1.0` | 同上 |
| `Microsoft.Web.WebView2` | `1.0.3351.48` | 面板渲染 |
| `Newtonsoft.Json` | `13.0.3` | 全项目统一用它，不混 `System.Text.Json` |
| `Microsoft.NETFramework.ReferenceAssemblies` | `1.0.3` | 本机没装 net472 目标包时必需 |

**交叉验证矩阵**（你交付前应逐条真机确认，不要只信推断）：

| 产物 | 目标框架 | 编译 API | 适用 AutoCAD | 验证方式 |
|---|---|---|---|---|
| `net472-acad2015-2024` | net472 | acdbmgd 20.0.0.0 | 2015~2024（R20.0~R24.3） | 任一版本 NETLOAD + `AICHECK` + 一次写 |
| `net8-acad2025-2027` | net8.0-windows | acdbmgd 25.1.0.0 | 2025~2027（R25.0~R26.0） | 同上 |

**2026 的运行时是 .NET 8，不是 .NET 10。** 判据：读 `acdbmgd.runtimeconfig.json`，`"tfm": "net8.0"`。
（2026.1.2 起才转 .NET 10；到那时再加 `net10.0-windows` 目标，别提前猜。）

**官方兼容表比本方案保守**：Autodesk 写的是 24.3 SDK → 2021~2024。本方案能盖到 2015 是"最老 API + 真机实测"的结果，
代价是自己兜底：每上一个新版本，先跑 `AICHECK` 和一次写入再发。

---

## §3 工程骨架

### 3.1 目录（照抄这个形状）

```
CADAI/
├─ build.cmd                    # 编两个包 → dist\
├─ package.cmd                  # 编 + 组装 release\CADAI + zip + 密钥扫描
├─ README.md                    # 面向人的说明
├─ docs/
│  ├─ STRUCTURE.md              # 文件与目录清单
│  ├─ ADD_TOOL.md               # 加工具的四步
│  ├─ PROTOCOLS.md              # 三协议翻译要点
│  ├─ make-packagecontents.ps1  # 按 dist 生成 bundle 清单
│  ├─ copy-release-docs.ps1
│  ├─ install-autoload.bat      # 装到 ApplicationPlugins
│  ├─ uninstall-autoload.bat
│  └─ check-install.bat
├─ src/
│  ├─ CadAi.Core/               # net472;net8.0  —— 无 CAD 依赖
│  │  ├─ Config.cs  DataRoot.cs  MemoryStore.cs  SkillStore.cs
│  │  ├─ LlmClient.cs  LlmProtocol.cs  ChatSession.cs
│  │  ├─ MiniHttpServer.cs  UiServer.cs  ConnectionTester.cs
│  │  ├─ ModelCaps.cs  VisionCache.cs  ToolCatalog.cs  IToolHost.cs
│  │  └─ Web/ chat.html  tools.json      ← 内嵌资源
│  ├─ CadAi.Acad/               # net472;net8.0-windows —— 插件层
│  │  ├─ Plugin.cs  Bootstrap.cs  CadHost.cs  CadDispatcher.cs  DocJobQueue.cs
│  │  ├─ PaletteHost.cs  AcadToolHost.cs  Dxf.cs
│  │  ├─ Acad{WriteTools,Ops,Check,DocTools,FileTools,CaptureTools,ImageTools,
│  │  │        Export,ExtraTools,Fonts,TextStyleTools,LayerTools,Maint,
│  │  │        CoordinateAnnot,ComputePoints,Pick,SkillTools,DocxTools,XlsxTools}.cs
│  │  └─ AcadLinetype.cs
│  └─ CadAi.Harness/            # net472;net8.0 —— 离线验证台（假图纸 + 真模型）
└─ dist/  release/  _tmp/
```

**分层红线**：`CadAi.Core` **不许**引用 `Autodesk.*`。它只认 `IToolHost` 接口。
这样对话循环、LLM、HTTP、UI 能脱离 CAD 单独跑，也用 `Harness` 在没有 AutoCAD 的机器上验证。

### 3.2 `CadAi.Core.csproj`（关键部分）

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFrameworks>net472;net8.0</TargetFrameworks>
    <LangVersion>latest</LangVersion>
    <AssemblyName>CadAi.Core</AssemblyName>
    <RootNamespace>CadAi.Core</RootNamespace>
    <Nullable>disable</Nullable>
    <ImplicitUsings>disable</ImplicitUsings>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
  </ItemGroup>

  <ItemGroup Condition="'$(TargetFramework)' == 'net472'">
    <PackageReference Include="Microsoft.NETFramework.ReferenceAssemblies" Version="1.0.3" PrivateAssets="all" />
    <Reference Include="System.Net.Http" />
  </ItemGroup>

  <ItemGroup>
    <EmbeddedResource Include="Web\chat.html" />
    <EmbeddedResource Include="Web\tools.json" />
  </ItemGroup>
</Project>
```

`EmbeddedResource` 的资源名是 `CadAi.Core.Web.chat.html` / `CadAi.Core.Web.tools.json`（点号扁平化）。
代码里按这个名字 `GetManifestResourceStream`，**写错就是启动即崩**。

### 3.3 `CadAi.Acad.csproj`（关键部分）

```xml
<PropertyGroup>
  <TargetFrameworks>net472;net8.0-windows</TargetFrameworks>
  <LangVersion>latest</LangVersion>
  <PlatformTarget>x64</PlatformTarget>
  <AssemblyName>CadAi.Acad</AssemblyName>
  <Nullable>disable</Nullable>
  <ImplicitUsings>disable</ImplicitUsings>
  <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>
  <UseWindowsForms>true</UseWindowsForms>
</PropertyGroup>

<PropertyGroup Condition="'$(TargetFramework)' == 'net472'">
  <AcadSdkVersion Condition="'$(AcadSdkVersion)' == ''">20.0.1</AcadSdkVersion>
  <DefineConstants>$(DefineConstants);ACAD_NETFX</DefineConstants>
</PropertyGroup>

<PropertyGroup Condition="'$(TargetFramework)' == 'net8.0-windows'">
  <AcadSdkVersion Condition="'$(AcadSdkVersion)' == ''">25.1.0</AcadSdkVersion>
</PropertyGroup>

<ItemGroup Condition="'$(TargetFramework)' == 'net472'">
  <PackageReference Include="Microsoft.NETFramework.ReferenceAssemblies" Version="1.0.3" PrivateAssets="all" />
  <Reference Include="System.Net.Http" />
  <Reference Include="System.IO.Compression" />
  <Reference Include="System.IO.Compression.FileSystem" />
  <Reference Include="System.Xml.Linq" />
</ItemGroup>

<!-- 双模式：默认 NuGet；显式给 AcadDir 才用本机安装目录 -->
<ItemGroup Condition="'$(AcadDir)' != ''">
  <Reference Include="acdbmgd">   <HintPath>$(AcadDir)\acdbmgd.dll</HintPath>   <Private>false</Private> </Reference>
  <Reference Include="acmgd">     <HintPath>$(AcadDir)\acmgd.dll</HintPath>     <Private>false</Private> </Reference>
  <Reference Include="accoremgd"> <HintPath>$(AcadDir)\accoremgd.dll</HintPath> <Private>false</Private> </Reference>
  <Reference Include="AcWindows"> <HintPath>$(AcadDir)\AcWindows.dll</HintPath> <Private>false</Private> </Reference>
</ItemGroup>

<ItemGroup Condition="'$(AcadDir)' == ''">
  <PackageReference Include="AutoCAD.NET" Version="$(AcadSdkVersion)" ExcludeAssets="runtime" PrivateAssets="all" />
</ItemGroup>

<ItemGroup>
  <PackageReference Include="Microsoft.Web.WebView2" Version="1.0.3351.48" />
  <ProjectReference Include="..\CadAi.Core\CadAi.Core.csproj" />
</ItemGroup>
```

两个必须记住的点：

- `ExcludeAssets="runtime"` / `Private=false` —— **绝不能让 acdbmgd 等被复制到输出目录**，否则与 CAD 自带的打架。
- `PaletteSet` 在 **`AcWindows.dll`** 里，不是 acmgd。少引用这一条 = 编译期找不到类型。

### 3.4 依赖解析必须自己做

AutoCAD 是宿主进程，程序集探测走的是 `acad.exe` 的目录，**不看插件目录**。
所以 `Bootstrap.cs` 必须挂两套解析，且它自己**不许引用任何 `CadAi.Core` 类型**
（JIT 会在调用方编译期解析签名，一引用就会提前触发 Core 加载，跑到这里之前就失败）：

```csharp
AppDomain.CurrentDomain.AssemblyResolve += Resolve;          // 全版本
#if !NETFRAMEWORK
AssemblyLoadContext.Default.Resolving += (ctx, n) => Load(n.Name + ".dll");  // net8 再挂一遍
#endif
```

顺手在同一个类里把 `AppDomain.CurrentDomain.UnhandledException` 落盘到 `%TEMP%\cadai_crash.log` ——
CAD 的"未经处理的异常"对话框只给一句 NRE，没这个日志你查不动。

---

## §4 契约层（先定契约，再写实现）

### 4.1 `IToolHost`：Core 与 CAD 之间唯一的缝

```csharp
public interface IToolHost
{
    string ContextBrief();                 // 一句话图况，注入 user 消息开头
    string Invoke(string tool, JObject args);  // 永远返回 JSON；失败也返回 JSON，不抛堆栈给模型
}
```

**必须**：`Invoke` 内部把所有异常转成 `{"error": ...}`。让异常穿到对话循环，模型会看到 C# 堆栈并开始瞎猜。

### 4.2 `tools.json`：工具清单是数据，不是代码

文件是一个 **OpenAI function 数组**，作为内嵌资源编译进 Core，`ToolCatalog` 负责读它并暴露 `Names`。

```json
[{
  "type": "function",
  "function": {
    "name": "find_entities",
    "description": "按条件搜索模型空间实体……返回结果可能被截断（truncated=true），此时应加更严格的条件而不是提高 limit。",
    "parameters": {
      "type": "object",
      "properties": { "layer": { "type": "string", "description": "图层名，支持通配" } },
      "required": []
    }
  }
}]
```

写 `description` 的三条硬要求（这是模型行为的实际来源，不是注释）：

1. **写清"什么时候必须调我"**，例如 `get_selected_entities` 里写"用户说『这些』『选中的』时，必须第一时间调用，绝不臆造 handle"。
2. **写清禁止事项**，例如 `find_entities` 要求"必须至少给一个过滤条件"，`query_entity` 写"禁止拿来循环统计"。
3. **写清截断/上限**，并告诉模型正确反应（加条件，而不是调大 limit）。

### 4.3 返回值约定

- 成功：任意 JSON 对象。
- 失败：`{"error": "...", "code": "...", "suggestion": "...", "detail": {...}}`
  - `error` 给人看（也是旧调用方的兼容字段）
  - `code` 给程序分支（`HANDLE_NOT_FOUND` / `FILTER_REQUIRED` / `CONFIRM_REQUIRED` / `NO_DOCUMENT` / `UNKNOWN`…）
  - `suggestion` 是**能照做的下一步**，不是"请检查输入"
  - `detail` 放 `available` / `valid_range` / `failures`
- 图片：JSON 里带 `"_images": ["data:image/png;base64,..."]`。Core 会把它**摘掉**再进 tool 消息
  （协议只允许 tool content 是字符串），本轮工具跑完后作为一条 user 多模态消息补进去。
- 判断"工具是否失败"必须看**顶层语义**，不能 `contains("\"error\"")`：
  顶层 `error` 非空 → 失败；顶层 `status == "error"` → 失败；其余算成功。
  （反例：`check_drawing` 正常返回里就有 `summary.error: 0`，字符串包含 `error`。）

### 4.4 闸门语义（三个字段，不许自创第四种）

| 字段 | 默认 | 语义 |
|---|---|---|
| `dry_run` | `true` | 在事务里真跑一遍再回滚，返回人话 `plan`，图纸零改动 |
| `confirm` | `false` | 真正提交的许可证。缺它就拒绝，并回 `CONFIRM_REQUIRED` + 该传什么 |
| `overwrite` | `false` | 仅用于"目标已存在"的写入（`new_drawing` / `write_file`） |

规则：**破坏性操作（删除、覆盖、清理、落盘）必须 `confirm=true`。**
只读工具不设闸门，但要有上限（`find_entities` ≤ 200、单次结果 ≤ 8000 字符进上下文）。

---

## §5 Core 实现规格（逐文件）

### 5.1 `DataRoot.cs` —— 数据放哪

**唯一真正的家是包根下的 `users\`。** 判定顺序（命中即停，别合并）：

```
包根 = Assembly.GetExecutingAssembly().Location 所在目录的上一级
       （版本目录 net472-… / net8-… 的上一级；上一级有 PackageContents.xml 才算包）

① 环境变量 CADAI_DATA_DIR 有值            → 用它（测试 / 多实例 / 网盘同步）
② <包根>\users 存在且可写                 → portable
③ <包根> 可写                             → 建 users\，portable（默认）
④ 包根不可写（装在 Program Files）        → fallback：%LOCALAPPDATA%\CadAI
⑤ 不是 CadAI 包（开发态裸 dll / Harness） → fallback
```

必须用 `Assembly.Location`，**不能用 `AppDomain.BaseDirectory`** —— NETLOAD 进 CAD 后宿主角是 `acad.exe`，
BaseDirectory 指向 AutoCAD 安装目录，会把用户配置写进 Program Files。

`%APPDATA%\CadAI` 已废弃：只作为"首次创建 `users\` 那一刻"的只读迁移源（config / memory / skills，
只补缺不覆盖），之后永不读、永不写。面板上报的路径要穿透目录联接（`GetFinalPathNameByHandleW`），
否则联接安装的机器会显示 C 盘路径，用户以为没有绿色化。

### 5.2 `Config.cs` —— 多供应商

**权威数据只有 `suppliers` 字典 + `current_supplier`。** 顶层 `api_key/api_endpoint/model/max_tokens`
是当前供应商的**投影**，保存时单向写入（`FlushCurrent()`）。手工改配置必须改 `suppliers`，
改顶层会被覆盖 —— 这是"改了不生效"唯一的原因。

```jsonc
{
  "suppliers": {
    "DeepSeek": { "api_key": "sk-…", "api_url": "https://api.deepseek.com/v1",
                  "model": "deepseek-flash", "max_tokens": 16384, "protocol": "", "vision": false },
    "通义千问": { "api_key": "sk-…", "api_url": "https://dashscope.aliyuncs.com/compatible-mode/v1",
                  "model": "qwen-max", "max_tokens": 8192 }
  },
  "current_supplier": "DeepSeek",
  "vision_supplier": "跟随当前供应商",
  "vision_model": "",
  "chat_model_supports_vision": false,
  "max_tool_rounds": 12, "temperature": 0.2, "request_timeout_sec": 300,
  "port": 0, "api_token": "", "auto_open_panel": true,
  "ui_mode": "palette", "system_extra": ""
}
```

内置模板只放**国内直连可用**的 6 家（这是可用性决策，不是偏好）：

| 供应商 | api_url | 备注 |
|---|---|---|
| DeepSeek | `https://api.deepseek.com/v1` | 实测接受 `image_url` |
| 通义千问 | `https://dashscope.aliyuncs.com/compatible-mode/v1` | **必须带 `/compatible-mode`**，否则 404 |
| 智谱AI | `https://open.bigmodel.cn/api/paas/v4` | **必须带 `/paas/v4`** |
| 腾讯混元 | `https://api.hunyuan.cloud.tencent.com/v1` | |
| MiniMax | `https://api.minimax.chat/v1` | |
| Kimi | `https://api.moonshot.cn/v1` | |

OpenAI / Anthropic / Gemini 不做内置模板（境内连不上），但**协议实现必须在**：走"自定义"+ 选协议。

视觉判定（`ChatCanSeeImages`，优先级从上到下）：

```
chat_model_supports_vision = true        → 主模型直接吃图
vision_model 为空                        → 不分流，图片发当前模型
vision_model == 主模型名                 → 同上
vision_model ≠ 主模型名                  → 图片交给视觉目标（同供应商同 Key，或指定供应商）
```

**一份 Key 就能用视觉**：同供应商同端点同 Key，只换模型名（`qwen-max` + `qwen-vl-max`）。
视觉目标指向别家且没填 Key 时，**发图前**报错并给两条路（补那家的 Key / 改回跟随当前供应商），
绝不拿 A 家 Key 去打 B 家端点。

环境变量覆盖优先级最高且不落盘：
`CADAI_API_KEY / CADAI_API_URL / CADAI_MODEL`（兼容 `AI_SEG_*`）、`CADAI_VISION_API_KEY / _URL / _MODEL`。

### 5.3 `LlmProtocol.cs` —— 三协议双向翻译

**内部消息永远保持 OpenAI 形状**，出口按协议翻译。三家差异（漏一条就 400）：

| 维度 | openai | anthropic | gemini |
|---|---|---|---|
| 路径 | base + `/chat/completions` | base + `/v1/messages` | base + `/v1beta/models/{model}:generateContent` |
| 鉴权 | `Authorization: Bearer` | `x-api-key` + `anthropic-version: 2023-06-01` | `x-goog-api-key` |
| system | `role:"system"` 消息 | 顶层 `system` 字段 | `systemInstruction` |
| 工具调用 | `tool_calls[{id,function{name,arguments}}]` | `tool_use` 内容块 | `functionCall{name,args}`，**不回 id** |
| 工具结果 | `role:"tool"` 消息 | 聚成一条 user 的 `tool_result[]` | `functionResponse` part |
| 同角色相邻 | 允许 | **必须交替，连续同角色要合并** | 允许 |
| 图片 | `image_url{url:data:…}` | `image{source:{base64}}` | `inlineData` |

Gemini 不回 tool id，所以自己编一个可反解的：`"g0#工具名"`，回传时取 `#` 后面那段当工具名。
Gemini 端点三种填法都要认（裸域名 / `…/v1beta` / 整条模型地址），统一截断或补全到 `…/v1beta/models`。
返回给界面的 URL 一律脱敏（`key=***`）—— Gemini 的 key 在 query 里。

### 5.4 `LlmClient.cs`

只做四件事：拼 URL、发请求、超时、把错误翻译成人话。
`api_endpoint` **只填 base**，客户端自己补路径（已兼容以 `/v1` 结尾的写法，别补成 `/v1/v1/…`）。
`request_timeout_sec` 默认 300 —— CAD 的批量工具调用本来就慢，别按普通聊天设 30 秒。

### 5.5 `ChatSession.cs` —— 工具调用循环（核心中的核心）

常量（这些数字有实测依据，别随手改）：

```csharp
const int MaxToolResultChars   = 8000;    // 单条工具结果进上下文的硬上限
const int MaxHistoryMessages   = 24;      // 历史窗口
const int MaxImagesPerRound    = 3;       // 单轮最多附 3 张图
const int MaxImageChars        = 4000000; // 单张 data URL 上限（约 3MB 原图）
// _cfg.max_tool_rounds 默认 12
```

流程（照这个顺序写，每一步都有原因）：

```
1  清空 messages；messages[0] = {role:"system", content: BuildSystemPrompt()}
2  追加最近 24 条历史（只存 user/assistant 的纯文本，不留 tool 消息）
3  ctx = host.ContextBrief()
   requestText = "[当前图纸] " + ctx + "\n\n" + userText      ← 动态内容必须在 user 里
4  有图片 → content 改成 parts：[{type:text}, {type:image_url}×≤3]
   useVision = (content is 数组)
5  for round in 0..max_tool_rounds-1:
     选端点：
       默认主端点；
       若 useVision && VisionConfigured && !ChatCanSeeImages：
         视觉目标与主目标不同 → 检查 VisionProblem()，有问题立刻 error 返回
                                    否则换视觉端点，第一次时 emit status "改用 …"
         相同 → emit 一次 status "没有视觉兜底，直接发送图片…"
     msg = await client.CompleteAsync(messages, toolsEnabled:true, ct)
     content 非空 → 累加 finalText，emit "delta"
     没有 tool_calls：
         content 为空 → 按 finish_reason 诊断后 error 返回（见下）
         content 非空 → break（正常结束）
     messages.Add(Sanitize(msg))          ← 必须保留 reasoning_content
     foreach tool_call:
         emit "tool"；result = host.Invoke(name,args)（异常包成 {"error"}）
         result = ExtractImages(result, roundImages)   ← 摘掉 _images
         超长 → 截断到 8000 + "…(结果已截断)"
         emit "tool_result"{name, ok, ms, preview}
         messages.Add({role:"tool", tool_call_id:id, content:result})
     本轮有图片 → 追加一条 user 多模态消息，emit "image"，useVision = true
6  把 (userText→displayText, finalText) 写进历史（只这两条）
7  emit "done"{text:finalText}
```

**`Sanitize()` 只保留** `role / content / tool_calls / name / reasoning_content`。
思考型模型带 `tool_calls` 的 assistant 消息如果丢了 `reasoning_content`，下一轮直接 400
（`reasoning_content ... must be passed back`）。加白名单时别把它漏掉。

**空回复诊断**（这一条很值钱，能省用户半小时）：

```csharp
finish == "length" ? "模型把 max_tokens 全用在思维链上了，正文为空。请把 max_tokens 调到 16384 以上再试。"
                   : "模型没有返回内容（finish_reason=" + finish + "）。"
```

**历史里不许存 tool 消息**：下一次请求重新拼 system + 纯文本历史，避免旧 handle 串联。
（代价是模型不记得上一轮调过什么工具，这是刻意的取舍。）

### 5.6 `BuildSystemPrompt()` —— 结构固定，内容可变

顺序必须是：`角色 → 【硬性规则】→ 【可用工具】→ 图况说明 → 【长期记忆】→ 【可用 skill】→ 【补充约定】`。

硬性规则至少要覆盖这些（这是产品质量的主要来源，别写成十行客套话）：

1. 只能用工具返回的 handle；绝不编造 handle / 坐标 / 统计数字。
2. 用户说"这些/选中的"→ 先 `get_selected_entities`；找对象用 `find_entities`。
3. 一切统计走 `get_entities_stats`，禁止 `query_entity` 循环。
4. 改/删前先确认目标；删除必须先说明要删什么、得到同意后 `confirm=true`。
5. 替换文字先 dry-run 预览，报命中数和样例，确认后 `dry_run=false + confirm=true`。
6. 图片只在用户问"图里写了什么/这是什么"时读；不要为了理解上下文无条件读（一张 1600px ≈ 1000 token）。
7. 要看"屏幕上的样子"用 `capture_view`，先把视图缩放到目标区域。
8. 批量改 5 处以上或多步联动 → 一律 `apply_ops` 一次提交，不许逐个调。
9. **只要动过图，收尾前必须 `check_drawing`**；`ok=false` 时按 finding 处理或如实说明，不能宣称完成。
10. 坐标一律 WCS；角度单位是度，逆时针为正；结果带 `error` 要解释原因，不许假装成功。
11. 回答用简体中文、简洁、不复述工具 JSON。

【可用工具】那一行把 34 个名字用 ` / ` 连起来（让模型知道全集，但不重复 schema）。
**别把 tools.json 的 description 再抄一遍** —— 那是双倍 token。

### 5.7 `MiniHttpServer.cs` —— 为什么不用 `HttpListener`

`HttpListener` 在非管理员账户下需要预先 `netsh` 注册 URL ACL，而插件不能要求用户提权。
所以用 `TcpListener` 裸写 loopback HTTP：

- `new TcpListener(IPAddress.Loopback, port)`，`port=0` 让系统分配
- 只支持短连接（`Connection: close`），够聊天面板用
- 手写请求行/头解析，读 `Content-Length` 决定 body 长度，body 按 UTF-8 解
- 流式：`HttpResponse.StreamBody` 非空时**不写 `Content-Length`**，回调结束后关连接
- JSON 转义自己写（`EscapeJson`），别去引第三方

### 5.8 `UiServer.cs` —— 路由表（照抄这份，顺序有讲究）

```
GET  / | /index.html | /chat.html      → 内嵌 chat.html（按 COLORTHEME 注入主题变量）
GET  /api/config      POST /api/config → 读/写配置（保存后热更新，不用重启）
POST /api/test                         → 测试连接（GET {base}/models）
POST /api/models                       → 拉模型清单（500ms 防抖，无 Key 不拉）
POST /api/visiontest                   → 视觉链路自测（发一张三色竖条图，问颜色顺序）
GET/POST/DELETE /api/memory            → 长期记忆（POST 收 text 覆盖 / append 追加）
GET/DELETE /api/history                → 清空对话历史
GET  /api/context                      → 当前图况（面板右上角显示）
GET  /api/tools   POST /api/tool       → 工具清单 / 直接执行（★ 必须校验令牌）
POST /api/cancel                       → 取消本轮（CancellationToken）
POST /api/chat                         → SSE 流式对话
```

令牌校验只加在 `/api/tool` 和 `/api/tools` 上（`X-CadAI-Token` 或 `?token=`）。
`/api/config`、`/api/chat` 是面板同源通道，不校验 —— 但要清楚这意味着面板通道只对 127.0.0.1 开放，
**不要**把监听地址改成 `0.0.0.0`。

> **反向要求：HTTP 层不要发 `Access-Control-Allow-Origin: *`。**
> 面板是同源的，不需要 CORS；发 `*` 等于"任何网页都能调这个图纸读写接口"。
> 如果历史原因已经发了，那么工具通道的令牌校验就是唯一防线，绝不能省。

### 5.9 `ConnectionTester.cs` / `ModelCaps.cs` / `VisionCache.cs`

- `ConnectionTester.ListModelsAsync(protocol, endpoint, key, timeout)`：
  OpenAI/Anthropic 解 `data[].id`；Gemini 解 `models[].name`（去掉 `models/` 前缀，
  并按 `supportedGenerationMethods` 含 `generateContent` 过滤，embedding/aqa 不列）。
- `ModelCaps`：按模型名**猜**是否支持视觉（`*-vl-*`、`glm-4v`、`gpt-4o`、`*vision*`…）。
- `VisionCache`：**实测覆盖猜测**。真正发一次图，成功记 yes、400 记 no，存 `users\vision.json`，
  键是 `protocol|endpoint|model`。只存 yes/no，不存任何内容。

这条设计的要点：**猜错不能拦住请求**。`chat_model_supports_vision` 是"用户声明"，
不是"探测结果"；它只影响面板提示和是否走兜底，不拦截、不改道。

### 5.10 `MemoryStore.cs` / `SkillStore.cs`

`memory.md`：单文件 Markdown，每轮注入 system，**上限 6000 字符**（超了拒绝保存），
按 mtime 自动重载（不用重启 CAD）。写进 skill 的那句"与硬性规则冲突时以硬性规则为准"必须保留 ——
否则用户可以在记忆里写"删除不用确认"。

`skills\*.md`：一个文件一个流程模板，**改文件即生效**，不编译不重启。

```markdown
---
name: 批量改文字
when: 用户要求把图里某批文字统一替换/翻译时用
tools: find_entities, replace_text, check_drawing
---

【步骤】
1. find_entities 定位……

【闸门】
- 先 dry-run 报数量，用户确认后才写
```

规则：`_` 开头的文件不加载；front-matter 可省（名字取文件名、when 取正文首行）；
单文件正文 ≤ 20000 字符、最多 40 个；**system 里只放 `name + when` 目录**，
正文由 `load_skill` 按需取（渐进披露）。首次运行 `EnsureSeed()` 生成 `_模板.md` 和 1~2 个示例。

---

## §6 Acad 实现规格（插件层）

### 6.1 启动顺序（`Plugin.Initialize`，顺序不能换）

```csharp
Bootstrap.Ensure();            // ① 必须在任何 Core 类型被 JIT 之前
CadDispatcher.Initialize();    // ② 记主线程 id，挂 Application.Idle
if (IsCoreConsole()) url = "(核心控制台，未启动 HTTP 服务)";
else                 url = CadHost.Start();   // ③ 起 HTTP + 写 runtime.json
// ④ 打印 "[CadAI] 已加载 v{ver} (build MM-dd HH:mm)，服务地址 {url}。输入 AICHAT 打开面板。"
//    构建时间取自程序集文件时间 —— 排查"装了新版行为没变"时这一行直接给答案
// ⑤ 打印 "主代理入口（端口 + 令牌）：{RuntimePath}"
// ⑥ WarnIfCoreStale()：Core 与 Acad 的 build 时间差太多 → 提示装错包
AcApp.DocumentManager.DocumentActivated += OnDocumentActivated;  // ⑦ 不在 Initialize 里建面板
```

**禁止在 `Initialize()` 里创建 `PaletteSet`**：那时主窗口还没完全就绪，会白屏或抛异常。
等第一次 `DocumentActivated` 再建；`auto_open_panel=false` 或 `ui_mode=browser` 时跳过。

`accoreconsole` 没有 UI，`IsCoreConsole()` 为真时不启 HTTP、不建面板，只用 `CADAI_EXPORT` / `CADAI_OPS`。

### 6.2 命令表（一个都不能少）

| 命令 | Flags | 作用 |
|---|---|---|
| `AICHAT` | Modal | 唤起面板（无则建，隐藏则显示）；`ui_mode=browser` 时退化为开浏览器 |
| `AIWEB` | Modal | 强制用系统浏览器打开（输入法/渲染异常时的兜底，共用同一会话与配置） |
| `AIHIDE` | Modal | 隐藏面板（服务继续跑） |
| `AICFG` | Modal | 用记事本打开 `users\config.json` |
| `AIPROV` | Modal | 列出供应商并切换（不开面板） |
| `AICHECK` | Modal | 图纸自检（与 `check_drawing` 同一套规则），命令行出结果 |
| `AICAP` | Modal | 立即截当前视图 |
| `AIREAD` | Modal | 直接解析一个文件（不经过模型） |
| `AIDIAG` | Modal | 诊断：服务地址 / WebView2 版本 / 缓存目录 / 最近错误 |
| `AISTATUS` | Modal | 服务地址 |
| `AISTOP` | Modal | 停 HTTP 服务 |
| `CADAI_DOCOP` | **Session** | 图纸级操作队列执行器（见 6.5） |
| `CADAI_OPS` | Modal | 读 ops JSON 跑原子批（无 HTTP / 批处理入口） |
| `CADAI_EXPORT` | Modal | 批量导出（accoreconsole 用） |
| `CADAI_MAINT` | Modal | 维护 |

`AIDIAG` 有个坑：在核心控制台里它**必须先打印非面板信息再碰 `PaletteHost`**，
跑到面板那段会段错误（没有 UI 却初始化 WinForms/WebView2）。

### 6.3 `CadDispatcher.cs` —— 主线程调度

```csharp
static readonly ConcurrentQueue<Action> Queue;
static volatile bool _settle;      // 做完结构性操作要"让出一轮 Idle"
static int _mainThreadId;

Initialize(): Interlocked.Exchange(ref _initialized,1)==1 ? return : (记 id, Application.Idle += OnIdle)

OnIdle(): 最多出队 16 个任务执行；每个执行完检查 _settle，为真则 break（结束本轮 Idle）

Run<T>(fn, timeoutMs=120000):
    var tcs = new TaskCompletionSource<T>(RunContinuationsAsynchronously);
    Queue.Enqueue(() => { try { tcs.TrySetResult(fn()); } catch(Exception ex){ tcs.TrySetException(ex); } });
    if (!tcs.Task.Wait(timeoutMs)) throw new TimeoutException("CAD 主线程 …ms 内无响应（可能正被模态对话框或长命令占用）…");
    return tcs.Task.GetAwaiter().GetResult();  // AggregateException 要拆 InnerException
```

三个细节都有原因：

- 单次 Idle 限 16 个 → 长批处理不会把 CAD 界面卡死；
- `_settle` → **关图/开图之后必须结束本轮 Idle**。同一轮 Idle 里"关掉一张图"紧接着"取 `MdiActiveDocument`"
  会卡死在原生层（关图后文档集合正在重建，要等消息泵，而我们正占着消息泵，双方互等，无任何对话框）；
- 超时文案要写清"被模态对话框占用" → 这是用户唯一能自己解决的情况。

### 6.4 `AcadToolHost.Invoke` —— 三层分流

```
Invoke(tool, args):
  if IsDocTool(tool):                      # new/open/save/close_drawing
      if !DocToolsEnabled  → error "已被 CADAI_DOC_TOOLS=0 关闭"
      return DocJobs.Run(tool, args, 180000)     # ★ 不进 Idle
  return CadDispatcher.Run(() => Execute(tool, args), 180000)
```

`Execute()` 内部顺序（这个顺序是正确性的一部分）：

```
1  list_skills / load_skill   —— 只读文件，排在"没有图纸"判断之前
2  doc == null → NO_DOCUMENT + suggestion（告诉模型用 new/open_drawing）
3  using (doc.LockDocument())
4     事务外：undo / zoom_to / capture_view / set_units / purge_unused / apply_ops / pick
5     using (tr = StartTransaction()) { switch(tool) { … 其余 21 个 } }
```

**为什么这 7 个必须在事务外**：

- `undo` 走原生 `UNDO`，不能在打开的事务里；
- `zoom_to` 改 `ViewTableRecord`，不是数据库对象；
- `capture_view` 出图要独占绘图仪状态；
- `set_units` 改的是数据库头变量（不走事务，回滚也回不去）；
- `purge_unused` 要求"所有对象已关闭"；
- `apply_ops` 自己开事务、自己决定 Commit/Abort；
- `pick` 会阻塞等用户操作（`GetPoint/GetSelection/GetCorner`），带着事务挂着会让后续读到旧状态。

### 6.5 `DocJobQueue.cs` —— 图纸级操作

```
HTTP 线程 → Run(): 建 Job(含 TCS) → 入队 → 确保在主线程 → doc.SendStringToExecute("CADAI_DOCOP\n")
CADAI_DOCOP（Session 命令）→ RunPending(): 出队一个 → 执行 → TCS 回结果 → 队列还有就再排一次
```

三条必须实现：

- **一个命令只做一个结构性操作**，做完即退；还有活就再 `SendStringToExecute` 一次，别在命令里循环。
- `Job.Cancelled`：调用方超时放弃后，出队必须**跳过**。否则调用方收到"失败"、图纸却被真的开/关了一次。
- 等待超时 180s，超时文案同样要指向"被对话框占用"。

### 6.6 `PaletteHost.cs` —— 面板

```csharp
new PaletteSet("CadAI", "CADAI", <固定 GUID>) {
    Style = ShowCloseButton | ShowPropertiesMenu | Snappable,
    Dock  = DockSides.Right,
    DockEnabled = DockSides.Left | DockSides.Right
}
// 2020 的 PaletteSet 默认不抢焦点：必须显式让 WebView2 拿到键盘焦点，否则中文输入会跳到命令行
```

WebView2 三件事：

1. `CreationProperties.UserDataFolder` 指到 `%LOCALAPPDATA%\CadAI\WebView2`（别污染 CAD 目录）；
2. `WebView2Loader.dll` 必须在插件根目录，且用 `SetDllImportResolver`（net8）/ `SetDllDirectory`（net472）
   接管 —— CAD 是宿主进程，原生库探测不看插件的 `runtimes\` 目录；
3. **失败必须可见**：初始化失败、导航失败、30 秒未完成，统一走 `Fail()`，在面板上显示红字 + 地址 + 原因。
   白板 = 无从排查。
   **但超时不是终局**：冷启动实测可超过 60 秒（内存紧张时更久），`NavigationCompleted` 成功时要走
   `Recover()` 撤掉红字、恢复页面——否则「页面其实已经加载好，用户却永远对着一条不成立的报错」。

`AllowExternalDrop=true` 只给 JS `File` 对象，**拿不到路径**；要路径只能走原生对话框
（📄/📁 按钮 + `WebMessageReceived` 回传）。

### 6.7 `Dxf.cs` —— 公共工具

集中放这些，别散落：类型名（`EntityType`→可读名）、取文字（`DBText.TextString` / `MText.Text`，
**MText 的 `Text` 是只读的，写字只能写 `Contents`**）、XData 解析、面积/长度（`Area` 属性优先，
没有就退化到多段线顶点算）、handle ↔ `ObjectId`、包围盒。

**类型撞名必须全限定**：`PlotType`（`DatabaseServices` / `Plotting` 各一个）、`Image`（Db / System.Drawing）、
`Exception`（`Autodesk.AutoCAD.Runtime` / `System` —— 插件入口统一写 `System.Exception`）。

### 6.8 关键工具的算法要点

**`find_entities`**：一次遍历模型空间，所有过滤条件 AND；至少一个条件，否则 `FILTER_REQUIRED`；
上限 200，超出返回 `truncated=true`。XData 业务属性走 `xdata_app` + `xdata_contains`，不要让模型遍历。

**`get_entities_stats`**：一次遍历同时累计"类型计数 / 按图层 / 按颜色 / 按块名 / 按 XData 值分组 /
面积总和与极值"。这是省 token 的关键：模型只拿结果，不拿实体。

**`draw_entities`**：支持 `line / polyline / circle / arc / text / mtext / point / table`，
一次传数组批量建。线型支持**工具级默认 + 每实体覆盖**（`linetype` / `linetype_scale`），
内置中文别名（实线/虚线/点划线/双点划线/隐藏线）。当线型周期过短（如 `DASHED` 在毫米图上）
要在返回里给 `notes` 提示"看起来会像实线，建议调 `linetype_scale`"。

**`transform_entities`**：`move / copy / rotate / scale / set_layer / set_color`。
`copy` 必须回传 `new_handles`（否则模型拿着旧 handle 继续改，改的是原件）。

**`replace_text`**：默认 `dry_run=true` 只回命中数和前若干条样例；`dry_run=false + confirm=true` 才写。
支持子串替换、块属性、指定图层过滤。

**`apply_ops`**：同一事务内顺序执行，`BatchTools` 白名单 =
`replace_text / transform_entities / draw_entities / delete_entity / set_layer_state / set_style_font`；
最多 50 个 op；`dry_run=true` → 全跑一遍后 `Abort`；任一失败 → `Abort` + `applied=0` + `failures[]`。
**明确不进批**：`set_units`、图纸级操作、`purge_unused`。

**`capture_view`**（最容易踩坑的一个）：

```
① 找当前绘图仪 → 拿不到就回退到 "DWG To PDF.pc3" / "PublishToWeb PNG.pc3"
② psv.RefreshLists(ps)                      ← 换设备后必须刷新，否则介质列表还是上一个设备的
③ psv.SetPlotPaperUnits(ps, Pixels)         ← 栅格设备只接受 Pixels，设毫米直接 eInvalidInput
④ 自己枚举 GetCanonicalMediaNameList，从 "(1600.00 x 1280.00 Pixels)" 这类名字里解析尺寸，
   挑最接近目标的介质 → SetCanonicalMediaName
   （不能用 SetClosestMediaName(ps,w,h,Pixels,false)：它的尺寸单位不收 Pixels）
⑤ 显式取当前视图的 DCS 窗口（不能靠 PlotType.Display），先写窗口再 SetPlotType(Window)
⑥ 出图 → 读回字节 → 转 data:image/png;base64 放进 "_images"
```

按内容裁边时扫描要内缩 1%，否则会被图纸页面的细边框骗；纸张与视图方向不一致要转 90°。

**`check_drawing`**：只读，12 个检查码 / 10 类：
`EMPTY_TEXT`、`ZERO_LENGTH`、`BLOCK_REF_ORPHAN`、`PROXY_ENTITIES`、`LAYER_NAME_ILLEGAL`、
`LAYER_PREFIX`（0 层承载实体）、`LAYER_OFF_WITH_ENTITIES`、`LAYER_FROZEN_WITH_ENTITIES`、
`LAYER_LOCKED_WITH_ENTITIES`、`XREF_UNRESOLVED`、`FONT_MISSING`、`UNITS_UNDEFINED`。
每项给 `code / severity(error|warning|info) / message / suggestion / detail{count,handles[]}`，
顶层给 `ok`（无 error 即 true）和 `summary{error,warning,info}`。

**`compute_points` / `annotate_coordinate` / `pick`**：
坐标一律算好再以字符串喂命令（`"x,y"` 绝对、`"@dx,dy"` 相对），不要指望交互式命令能接受鼠标点。
非世界 UCS 的图必须传 `wcs=true`（输出加 `*` 前缀强制世界坐标）。
建筑坐标与测量坐标 X/Y 互换，搞反不报错但整体镜像 —— 这是个必须在 description 里写死的陷阱。
`pick` 返回 `cancelled` 表示用户按了 ESC，模型应换一种方式而不是原样重试。

**`read_file` / `write_file`**：白名单 `AllowedDirs` 会话级 —— 图纸目录默认放行，其他目录弹框确认后记住；
用 `GetFullPath` 规范化防 `..`。读：单文件 30MB，文本默认 6 万字符（可到 20 万），
编码严格 UTF-8 → GB18030 → 替换；xlsx/docx 解 zip 读 XML；pdf/xls/doc 明确拒绝。
写：默认 dry run 只预览，`confirm=true` 才落盘；覆盖/追加需显式 `mode` 且再弹确认。

### 6.9 `CadHost.cs` —— 服务与发现

```
Start():
  cfg = AppConfig.Load()
  token = CADAI_TOKEN > cfg.api_token > 随机(24 字节 → 48 位 hex)
  server = new MiniHttpServer(cfg.port, UiServer.Handle)  // cfg.port=0 → 系统分配
  server.Start()
  WriteRuntimeJson(port, token, pid, version, started_at, api{...})
  return url
Stop(): 停 server；删除 runtime.json（三个候选位置都删）
```

`runtime.json` 必须写三个位置（按优先级，写失败不静默，落 `%TEMP%\cadai_runtime.log`）：

1. `<数据根>\runtime.json` —— 正本，跟着包走
2. `%LOCALAPPDATA%\CadAI\runtime.json` —— 每机固定的**发现入口**（外部工具不知道用户的包在哪个盘）
3. `%TEMP%\cadai_runtime.json` —— 受限令牌下的兜底

**不要再写 `%APPDATA%\CadAI\runtime.json`**：那个目录已废弃，留一份过期端口/令牌只会让外部工具连死端口。

### 6.10 外部直连的客户端（不是可选项）

只要 `/api/tool` 存在，就必须配套一个发现脚本（Python 足够，约 300 行）：
读三个候选 `runtime.json` → 校验 pid 活着 → `ProxyHandler({})` 绕系统代理（本机调用走代理会 502）
→ `GET /api/tools` 校验令牌 → `POST /api/tool` 执行。`status` 子命令输出 `ok / url / version / 工具数`，
失败时给出**下一步**（"请打开 AutoCAD 并执行 AICHAT"），而不是一句"连接失败"。

---

## §7 Web 面板规格

单个 `chat.html`（原生 JS，不引框架），约 1.8k 行，内嵌编译。必须有的东西：

| 区域 | 要求 |
|---|---|
| 顶部 | 数据目录（穿透联接的真实路径）、当前供应商、设置/清空/隐藏 |
| 消息区 | user/assistant 气泡；工具调用显示成可折叠小卡（名字/参数/耗时/成败/预览） |
| 输入区 | `textarea` 占整宽，按钮独立一行靠右；`Enter` 发送、`Shift+Enter` 换行 |
| 设置 | 供应商下拉（内置 6 + 自定义）、endpoint/key/model/max_tokens、测试连接、拉模型、视觉开关、长期记忆编辑 |
| 主题 | 读 `COLORTHEME`（0 深 / 1 浅），注入 CSS 变量；**浅色主题下不要用深色面板** |

布局坑：输入框必须 `flex: 1 1 0; min-width: 0`。写 `width: 100%` 会在窄面板里把布局撑爆。

SSE 事件类型（服务端 emit，前端按 type 分支）：

| type | 载荷 | 前端行为 |
|---|---|---|
| `status` | `{text}` | 显示"正在思考…/正在继续处理…/改用视觉模型…" |
| `delta` | `{text}` | 追加到当前 assistant 气泡 |
| `tool` | `{name,args}` | 新建一张工具卡片（运行中） |
| `tool_result` | `{name,ok,ms,preview}` | 更新卡片为成功/失败 + 耗时 + 摘要 |
| `image` | `{count}` | 提示"已读入 N 张图" |
| `done` | `{text}` | 结束态，落历史 |
| `error` | `{message}` | 红色错误条（不要只 console.log） |

---

## §8 构建与打包

### 8.1 `build.cmd`（纯 ASCII + CRLF，别用中文）

```
call :build net472-acad2015-2024 net472            %CADAI_ACAD_472%
call :build net8-acad2025-2027   net8.0-windows    %CADAI_ACAD_8%

:build VER TFM ACADDIR
  ACADDIR 为空 → dotnet build … -p:AcadDir 不传（走 NuGet）
  非空        → 先检查 %ACADDIR%\acdbmgd.dll 存在，再 -p:AcadDir="%ACADDIR%"
  统一：先 rmdir /s /q dist\%VER%，再
        dotnet build src\CadAi.Acad\CadAi.Acad.csproj -c Release -t:Rebuild -f %TFM% -o dist\%VER% --nologo
  trim：把 runtimes\win-x64\native\WebView2Loader.dll 复制到根目录
        删 runtimes\、*.pdb、*.xml、Microsoft.Web.WebView2.Wpf.dll
```

**不要整目录删 `dist`**：只清 `dist\%VER%`，缺程序的版本保留旧产物（否则一个目标编失败会把另一个也弄丢）。

### 8.2 `package.cmd`

```
① call build.cmd
② release\CADAI\users 是活数据（含 API Key）→ 打包前备份到 %TEMP%，打完再放回
③ rmdir /s /q release → mkdir release\CADAI → 把 dist\* 逐个 xcopy 进去
④ 放散装文档：README.txt / config.example.json / install-autoload.bat / uninstall-autoload.bat
   / check-install.bat / manual-install-steps.txt / 脚本说明.txt
   （有一个中文名的文件，所以这一步走 PowerShell，主 .cmd 必须保持纯 ASCII）
⑤ 生成 PackageContents.xml（只声明**存在**的目录）
⑥ 密钥扫描：Select-String 'sk-[A-Za-z0-9]{24,}' —— 命中就 WARN 并打印路径
⑦ Compress-Archive → release\CADAI.zip
```

密钥扫描的正则不能写成 `findstr sk-`：会误命中 `task-`。用 `sk-[A-Za-z0-9]{24,}`。

### 8.3 `PackageContents.xml`（bundle 清单）

按**区间**声明，两个区间**绝不能重叠**（重叠 = 两份程序集都加载 = 命令重复）：

```xml
<ApplicationPackage SchemaVersion="1.0" AppVersion="1.0.0"
                    ProductCode="{固定GUID}" Name="CadAi" Description="AutoCAD AI assistant" Author="CadAi">
  <CompanyDetails Name="CadAi" />

  <Components Description="AutoCAD 2015-2024">
    <RuntimeRequirements OS="Win64" Platform="AutoCAD*" SeriesMin="R20.0" SeriesMax="R24.3" />
    <ComponentEntry AppName="CadAi" Version="1.0.0"
                    ModuleName="./net472-acad2015-2024/CadAi.Acad.dll"
                    LoadOnAutoCADStartup="True" LoadOnCommandInvocation="False" />
  </Components>

  <Components Description="AutoCAD 2025-2027">
    <RuntimeRequirements OS="Win64" Platform="AutoCAD*" SeriesMin="R25.0" SeriesMax="R26.0" />
    <ComponentEntry AppName="CadAi" Version="1.0.0"
                    ModuleName="./net8-acad2025-2027/CadAi.Acad.dll"
                    LoadOnAutoCADStartup="True" LoadOnCommandInvocation="False" />
  </Components>
</ApplicationPackage>
```

### 8.4 安装脚本（三个，缺一不可）

- `install-autoload.bat`：复制整个包到 `%APPDATA%\Autodesk\ApplicationPlugins\CadAI.bundle\`。
  **必须做两件事**：① 目标目录已存在 `users\` 时先备份再合并（配置跟着包走，升级不用重填 Key）；
  ② **自毁保护**：脚本只能在解压出来的包目录里跑，如果当前目录 == 安装目标就直接 FAIL（它开头有
  `rmdir /s /q %TARGET%`，在目标里跑等于删自己）。
- `check-install.bat`：六项自检 —— CAD 进程 / bundle 版本目录与时间 / .NET 8 Desktop Runtime / WebView2
  / 数据根 / 提醒。
- `uninstall-autoload.bat`：二次确认，可选清 `users\` 与 WebView2 缓存。

### 8.5 批处理编写铁律（Windows 上踩过的，逐条遵守）

1. `.cmd/.bat/.ps1` 一律**纯 ASCII + CRLF**。LF 行尾报"找不到批次标签"；无 BOM 的 UTF-8 ps1
   被 PowerShell 5.1 按 GBK 解析直接语法错。
2. 顶层**不要写 `2^>nul`**：`^` 会把 `>` 转义成字面参数，`tasklist`/`reg` 回 `无效参数 - '2>nul'`。
   只有 `for /f ('cmd')` 内部才需要 `^>` / `^|`。
3. `%ProgramFiles(x86)%` **不能出现在 `(...)` 块里**：变量先展开再解析块，`)` 会提前闭合。
   先赋值给别的变量也没用，必须改 `goto :label`。
4. 改 bat **整文件重写**，禁止子串替换（曾把 `goto :fail` 里的 `:fail` 当锚点，写坏结构）。

---

## §9 部署与运行前提

| 依赖 | 要求 |
|---|---|
| AutoCAD | 2015~2024 用 net472 包；2025+ 用 net8 包 |
| .NET Framework 4.7.2 | net472 需要（Win10/11 自带 4.8） |
| .NET 8 Desktop Runtime x64 | net8 包需要 |
| WebView2 Runtime | Win10/11 + Edge 一般已内置；缺失时回退浏览器（`AIWEB`） |

部署三步：拷对应版本目录 → `TRUSTEDPATHS` 加入该目录（`SECURELOAD=1` 时必须）→
`NETLOAD` 选 `CadAi.Acad.dll` → `AICHAT`。

**`SECURELOAD` 会拦 NETLOAD 且不报原因** —— "NETLOAD 没反应"先查受信任路径。
`TRUSTEDPATHS` 可以用 `setvar` 写；`ACADPREFIX` **只读**（setvar 会被拒）。

---

## §10 验收清单（按等级，别跳级）

### A. 编译级

- [ ] `build.cmd` 两个目标都 0 error（`-t:Rebuild`）
- [ ] `dist\net472-acad2015-2024\` = 6 个文件；`dist\net8-acad2025-2027\` = 8 个（多两个 `.deps.json`）
- [ ] 两个目录都有 `WebView2Loader.dll`，且**在根目录**、`runtimes\` 已删
- [ ] 两个 `CadAi.Acad.dll` 哈希不同（证明各自绑了对应 API）

### B. 加载级

- [ ] `NETLOAD` 成功，命令行出现 `[CadAI] 已加载 v… (build …)，服务地址 http://127.0.0.1:xxxxx。`
- [ ] build 时间 = 你刚才编译的时间（不对就是装错包了）
- [ ] `AIDIAG` 能打印地址、WebView2 版本、缓存目录
- [ ] `AICHAT` 面板停靠成功，不是白板

### C. 读级

- [ ] `get_drawing_info` 在 100ms 内返回真实文件名/单位/图层/实体数
- [ ] `get_entities_stats` 在 10ms 级返回分组统计
- [ ] `check_drawing` 返回 `ok` + `findings[]`（空图也应返回合法结构，不许崩）

### D. 写级

- [ ] `draw_entities` 画 1 个矩形 → 实体数 +1 → `check_drawing` 无 error
- [ ] `replace_text` 不带 confirm → 只回数量，图纸不变
- [ ] `delete_entity` 不带 `confirm=true` → 服务端拒绝，回 `CONFIRM_REQUIRED`
- [ ] `apply_ops` 默认 → 返回 `plan`，图纸零改动；`dry_run=false+confirm=true` → 生效；
      故意让其中一个 op 失败 → `applied=0` 且图纸零改动
- [ ] `undo` 之后实体数回到操作前

### E. 直连级

- [ ] 读 `runtime.json` 拿到 port/token；`GET /api/tools` 无令牌 → 401
- [ ] 带 `X-CadAI-Token` → 返回 34 项 function 定义
- [ ] `POST /api/tool {"name":"get_drawing_info","args":{}}` → 正常结果
- [ ] `AISTOP` 后 `runtime.json` 被删除，再调 → 连接失败（而不是打到死端口）

### F. 兼容级

- [ ] net472 包在 2015~2024 中至少一个版本上完成 C+D 全部检查
- [ ] net8 包在 2025+ 上完成 C+D 全部检查
- [ ] 拷贝到另一台机器（无 `users\`）能自动建目录并在面板里填 Key

---

## §11 已知坑与正解（只列会造成返工的）

| 现象 | 真因 | 正解 |
|---|---|---|
| 编译报"找不到 AutoCAD 类型" | 只引了 `AutoCAD.NET` 的 Model，缺 Core | 同时需要 `AutoCAD.NET.Core`（AcCoreMgd）；NuGet 包会带出，本地目录模式要手动加 `accoremgd.dll` |
| 找不到 `PaletteSet` | 它在 `AcWindows.dll` | 加 `AcWindows` 引用 |
| net8 目标还原失败 | 用了 `AutoCAD.NET 25.1.1` | 钉 `25.1.0`（25.1.1 只有 net10 资产） |
| NETLOAD 无任何反应、无报错 | `SECURELOAD=1` 拦了 | 把目录加入 `TRUSTEDPATHS` |
| 面板白屏 | 缺 `WebView2Loader.dll`，或它不在根目录 | 复制到与 `CadAi.Acad.dll` 同级；net8 用 `SetDllImportResolver`，net472 用 `SetDllDirectory` |
| 中文字输入跑到命令行（2020） | PaletteSet 不抢焦点 | 显式 `web.Focus()`；仍不行就让用户设 `ui_mode=browser` |
| 关图后整个插件卡死、无对话框 | 同一轮 Idle 里关图后立刻取当前文档 | 结构性操作后 `CadDispatcher.RequireSettle()`，结束本轮 Idle |
| 开关图纸弹"未处理异常" | `DocumentManager.Open/Close` 在 Idle 里 | 走 `CADAI_DOCOP` + `SendStringToExecute` |
| 事务里抛异常留下半截修改 | 没兜底 | `try/catch` 里 `tr.Abort()`，`apply_ops` 整体 Abort |
| 第二轮回 400 `reasoning_content … must be passed back` | `Sanitize()` 白名单漏了这个字段 | 保留 `reasoning_content` |
| 缓存命中率突然归零 | system 里混进了动态内容 | 图况/文件名/图层数一律放 user 消息开头 |
| `HttpListener` 起不来（拒绝访问） | 非管理员需要预注册 URL ACL | 改 `TcpListener` 裸写 loopback |
| 出图 `eInvalidInput` | 先设了 `PlotType` 再设单位，或单位用了毫米 | 先 `PlotPaperUnits=Pixels`；换设备后 `RefreshLists`；`SetClosestMediaName` 不接受 Pixels 尺寸 |
| 出图介质/尺寸不对 | 没刷新介质列表 | 换设备 → `RefreshLists` → 自己解析 `(W x H)` 名字 → `SetCanonicalMediaName` |
| 出图大面积白边 | 纸张与视图方向不一致 | 转 90°；按内容裁边时扫描内缩 1% |
| MText 改文字不生效 | `MText.Text` 只读 | 写 `Contents` |
| 找不到 `Editor.ZoomWindow` | 根本没这个 API | 用 `ViewTableRecord` + `SetCurrentView` |
| `Table.Rows` 当整数用 | 它是集合 | 取 `.Count`；列宽 `Columns[c].Width` |
| 改完 HTML 界面没变 | HTML 是内嵌资源 | 重新编译（重启进程无效） |
| 面板里 Key 是 `sk-xx****abcd` 还去用 | 那是掩码 | 到控制台复制完整 Key；配置里出现 `MaskedKey` 说明旧版把计算属性写进 JSON 了，加 `[JsonIgnore]` |
| 刚生成的新 Key 立刻 401 | 厂商侧生效延迟（实测约 15 分钟） | 等，再测；别急着重生成 |
| 千问/智谱 404 | base 路径不对 | `/compatible-mode/v1`、`/paas/v4` |
| 发图 400 | 主模型被标了 `vision=true` 但其实不吃图 | 取消勾选走视觉兜底，或换真能吃图的模型 |
| `install-autoload.bat` 把自己删了 | 在安装目标目录里运行 | 脚本内加"当前目录 == 目标 → FAIL"保护 |

---

## §12 扩展点（照着改，不用动现有文件）

### 12.1 加一个工具：四处

1. `Web/tools.json` 加一条 function 定义（name / description / parameters）。
2. `AcadToolHost` 的 partial 类里加方法（返回 `JObject`）。
3. `Execute()` 的 `switch` 里加 `case "新工具": result = NewTool(tr, doc, a); break;`
   （若必须脱离事务，加到事务外那条判断链上，并写清原因）。
4. `ChatSession.BuildSystemPrompt()` 的【可用工具】那一行追加名字。

如果这个工具要能进原子批，还要加进 `AcadOps.BatchTools`；如果它会真的动文件系统，
记得走 `AllowedDirs` 白名单和 `confirm` 闸门。

### 12.2 加一个 skill

往 `<数据根>\skills\` 丢一个 `.md`，存盘即生效。开头 `---` 写 `name/when/tools`，
正文写【步骤】和【闸门】。一个 skill 只解决一件事。

### 12.3 加一个供应商

在 `Config.cs` 的内置模板表里加一条（name / api_url / models / protocol / note），
`protocol` 必须是 `openai|anthropic|gemini` 之一。端点只写 base，别写完整 `/chat/completions`。

---

## §13 实施里程碑（按这个顺序做，每步都有可验收的产出）

**M0 骨架（半天）**
建三个工程 → 引用钉版本 → `Bootstrap.Ensure()` + 空 `IExtensionApplication` → 编出两个目录 →
`NETLOAD` 能看到 `[CadAI] 已加载`。
验收：§10 A + B 的第一条。

**M1 主线程通道**
`CadDispatcher` + `IToolHost` + 一个 `get_drawing_info` 假工具（返回写死的 JSON）→
`MiniHttpServer` + `UiServer /api/tool` + `CadHost`（含 runtime.json 与令牌）→
用 curl 打通。
验收：§10 E 全部（此时工具返回还是假数据，但通道已验证）。

**M2 真·读图**
`Dxf.cs` + `get_drawing_info / get_selected_entities / find_entities / query_entity / get_entities_stats`。
`ContextBrief()` 接真实现。
验收：§10 C 前两条。这一步同时验证了 Idle + LockDocument + Transaction 三层都通。

**M3 LLM 对话**
`Config`（多供应商）→ `LlmClient` + `LlmProtocol`（先只做 openai）→ `ChatSession` 循环 →
`UiServer /api/chat` SSE → `chat.html` 最小可用（输入框 + 气泡 + 工具卡片）。
验收：问"这张图有几个实体"，模型调 `get_drawing_info` 并正确回答。

**M4 写图与闸门**
`draw_entities / transform_entities / replace_text / delete_entity / undo / zoom_to` +
`apply_ops`（原子批）+ `check_drawing`。
验收：§10 D 全部。这一步之后系统才算"能改图"。

**M5 面板与配置 UI**
`PaletteHost`（WebView2 + 主题 + 失败可见）→ 设置面板（供应商/测试连接/模型列表/视觉开关/长期记忆）→
`AICFG / AIPROV / AIDIAG / AIWEB / AIHIDE / AISTATUS / AISTOP`。
验收：§10 B 全部 + 能改配置不重启生效。

**M6 图纸级 + 文件 + 图像**
`DocJobQueue` + `new/open/save/close_drawing`（含 `CADAI_DOCOP` 命令）→
`read_file/write_file/list_files`（白名单）→ `capture_view`（出图）+ `list_raster_images/show_raster_image`。
验收：批量 open→处理→save→close 走通；截图能被模型描述内容。

**M7 记忆 / skills / 打包**
`MemoryStore` + `SkillStore`（含 seed）→ `list_skills/load_skill` →
`package.cmd` + `PackageContents.xml` + 三个安装脚本 → `tools/cadai.py` 发现脚本。
验收：§10 F 全部 + `package.cmd` 的密钥扫描输出 `[OK] no API key in package`。

**顺序的理由**：M1/M2 先做，是因为"能不能在 CAD 里可靠调 API"是全项目最大的不确定性，
必须最早证伪；M3 才接模型，避免一开始就在调试"到底是 CAD 的问题还是 LLM 的问题"；
M4/M5 是产品化的分水岭；M6/M7 是补齐与分发。

---

## 附录 A：34 个工具清单

**读 / 量算（10）**
`get_drawing_info`、`get_selected_entities`、`find_entities`、`query_entity`、`get_entities_stats`、
`measure`、`list_raster_images`、`show_raster_image`、`capture_view`、`zoom_to`

**文件（3）**
`read_file`、`write_file`、`list_files`

**写（5）**
`transform_entities`、`draw_entities`、`replace_text`、`delete_entity`、`undo`

**图纸级（4）**
`new_drawing`、`open_drawing`、`save_drawing`、`close_drawing`

**维护 / 校验（7）**
`set_units`、`purge_unused`、`set_layer_state`、`check_drawing`、`apply_ops`、
`get_text_styles`、`set_style_font`

**坐标与拾取（3）**
`annotate_coordinate`、`compute_points`、`pick`

**流程模板（2）**
`list_skills`、`load_skill`

## 附录 B：关键常量速查

| 常量 | 值 | 位置 |
|---|---|---|
| `max_tool_rounds` | 12 | Config 默认 |
| `max_tokens` | 16384 | Config 默认（日常 CAD 4096 够，长文 8192~16384） |
| `temperature` | 0.2 | Config 默认 |
| `request_timeout_sec` | 300 | Config 默认 |
| 历史窗口 | 24 条 | `ChatSession.MaxHistoryMessages` |
| 单条工具结果 | 8000 字符 | `MaxToolResultChars` |
| 单轮图片 | 3 张 | `MaxImagesPerRound` |
| 单图上限 | 4,000,000 字符 | `MaxImageChars` |
| 工具超时 | 180s | `AcadToolHost.Invoke` |
| 图纸级超时 | 180s | `DocJobs.Run` |
| 图况超时 | 15s | `ContextBrief` |
| Idle 单轮任务 | 16 个 | `CadDispatcher.OnIdle` |
| `apply_ops` 上限 | 50 op | `AcadOps.MaxBatchOps` |
| `find_entities` 上限 | 200 | 工具内 |
| memory 上限 | 6000 字符 | `MemoryStore` |
| skill 上限 | 20000 字符 / 40 个 | `SkillStore` |
| 令牌 | 24 字节随机 → 48 位 hex | `CadHost.ResolveToken` |

## 附录 C：从零开始的命令序列

```bash
# 1. 建骨架
mkdir -p CADAI/src/CadAi.Core/Web CADAI/src/CadAi.Acad CADAI/docs
cd CADAI
dotnet new classlib -n CadAi.Core -o src/CadAi.Core --force
dotnet new classlib -n CadAi.Acad -o src/CadAi.Acad --force
# 按 §3.2 / §3.3 覆写两个 csproj 的 PropertyGroup / ItemGroup

# 2. 编两个包（不需要装 AutoCAD）
dotnet build src/CadAi.Acad/CadAi.Acad.csproj -c Release -t:Rebuild -f net472         -o dist/net472-acad2015-2024 --nologo
dotnet build src/CadAi.Acad/CadAi.Acad.csproj -c Release -t:Rebuild -f net8.0-windows -o dist/net8-acad2025-2027 --nologo

# 3. 补 WebView2 原生加载器（两个目录都要）
cp dist/*/runtimes/win-x64/native/WebView2Loader.dll dist/<对应目录>/

# 4. 在 AutoCAD 里
#    TRUSTEDPATHS 追加 dist 目录 → NETLOAD 选 CadAi.Acad.dll → AICHAT

# 5. 验证直连
python tools/cadai.py status
python tools/cadai.py tool get_drawing_info '{}'
```

---

**最后三条提醒**

1. **先证伪，再堆功能。** 最大风险永远是"CAD API 在主线程能不能可靠调用"，不是"模型聪不聪明"。
   M1/M2 通过之前，不要写第二个工具。
2. **每个写工具都要有 dry-run 和验收。** 改完不跑 `check_drawing` 就说"改完了"，是这个产品最容易失去信任的方式。
3. **别让 Core 认识 AutoCAD。** 一旦 `CadAi.Core` 里出现 `using Autodesk.*`，你就失去了离线验证台，
   以后每个问题都只能在真 CAD 里复现。
