# CadAI —— AutoCAD AI 助手

在 AutoCAD 里用自然语言读写图纸：查实体、做统计、批量绘制、移动/旋转/缩放、改图层颜色、删除、撤销。
实现方案对应 `cadai.md`，代码已按 **AutoCAD 2026** 落地。

---

## 0. 两个包，覆盖 2015 ~ 2027

**分界点不是 CAD 年份，是运行时。**

| 产物 | 目标框架 | 覆盖版本 | 编译所用 API |
|---|---|---|---|
| `dist\net472-acad2015-2024\` | net472 | AutoCAD 2015 ~ 2024（R20.0 ~ R24.3） | acdbmgd 20.0.0.0（AutoCAD 2015） |
| `dist\net8-acad2025-2027\` | net8.0-windows | AutoCAD 2025 ~ 2027（R25.0 ~ R26.0） | acdbmgd 25.1.0.0（AutoCAD 2026） |

### 为什么一个 net472 包能盖十年

三条实测依据，不是推断：

1. **Autodesk 的托管程序集不是强名称。** `acdbmgd / acmgd / accoremgd / AcWindows` 的 PublicKey 为空，
   CLR 绑定时只按文件名匹配、**不校验 AssemblyVersion**。所以引用 20.0.0.0 的插件，
   在 acdbmgd 24.3 的宿主里照样绑得上。
2. **代码只用了 2015 就已存在的 API。** 拿 `AutoCAD.NET 20.0.1`（2015）编全部 12k 行代码：
   0 错误 0 警告，一行都不用改。
3. **真机跑过。** 该产物在 AutoCAD 2026 上：`NETLOAD` 成功、`check_drawing` 报 OK、
   `CADAI_OPS` 写入成功（实体 0 → 1）。

反向不成立：用新 API 编、跑老宿主会 `MissingMethodException`；net8 程序集更是根本进不了
.NET Framework 宿主（2020 ~ 2024）。所以 `net8-acad2025-2027\` 只能给 2025 及以后。

两个包都是 **x64**，32 位 AutoCAD 加载不了。

### 两个容易搞错的点

**① 2026 是 .NET 8，不是 .NET 10。** 本机实测
`D://Program Files\Autodesk\AutoCAD 2026\acdbmgd.runtimeconfig.json`：

```json
{ "runtimeOptions": {
  "tfm": "net8.0",
  "frameworks": [
    { "name": "Microsoft.NETCore.App",        "version": "8.0.0" },
    { "name": "Microsoft.WindowsDesktop.App", "version": "8.0.0" } ] } }
```

用 **.NET SDK 8** 就能编（本机 8.0.426 实测）。2026.1.2 起宿主才转 .NET 10；
NuGet 侧的对应变化是 `AutoCAD.NET 25.1.1` 只带 net10 资产，所以 net8 目标必须钉 `25.1.0`。

**② 官方兼容表比本项目的做法保守。** Autodesk「关于 Managed .NET 兼容性」写的是
24.3 SDK → 2021~2024、23.1 SDK → 2020/2019。上表能盖到 2015 是"用最老 API 编 + 真机实测"
的结果，比官方表走得远，代价是自己兜底：每上一个新版本，先跑一遍 `AICHECK` + 一次写入再发。

---

## 1. 架构

```
AutoCAD 主窗口
└─ PaletteSet（可停靠/可浮动/随布局保存）
   └─ WebView2 ── 内嵌 chat.html（跟随 COLORTHEME 深/浅色）
        │  fetch / SSE
        ▼
   UiServer ── 127.0.0.1:<随机端口>（TcpListener 裸写，不需要管理员注册 URL ACL）
        │
   ChatSession ── 工具调用循环（最多 12 轮），历史裁剪，空回复诊断
        │
   ┌────┴─────┐
   │          │
LlmClient   IToolHost
(OpenAI 兼容)  │
(主模型/视觉兜底双端点)
              ▼
        CadDispatcher ── 把委托排进 Application.Idle，回主线程执行 + DocumentLock
              │
              ▼
        AcadToolHost ── Transaction 内的 10 个工具 + 2 个扩展工具（measure / replace_text）
```

UI 是**停靠在 CAD 里的面板**，不是外部浏览器：

- `Autodesk.AutoCAD.Windows.PaletteSet` 负责容器（拖到左侧/浮动/随工作空间保存都支持）
- `Microsoft.Web.WebView2` 负责渲染，UI 改动不用重编译 C#
- `AICHAT` 唤起，`AIHIDE` 隐藏；`auto_open_panel=true` 时首次打开文档自动停靠

两条设计红线：

1. **LLM 不遍历实体。** 所有遍历/过滤/聚合在 CAD 进程内一次算完，只回摘要和 handle。
2. **CAD API 只在主线程调。** HTTP 线程永远不直接碰 `Database`，统一走 `CadDispatcher`。

---

## 2. 目录

```
CADAI/
├─ build.cmd                      一键 Release 构建，产物进 dist\
├─ cadai.md                       设计文档（原始方案）
├─ src/
│  ├─ CadAi.Core/                 与 CAD 无关：配置、LLM、对话循环、HTTP、Web UI
│  │  ├─ DataRoot.cs              数据根解析：一律用包内 users\（纯绿色）
│  │  ├─ Config.cs                config.json（在数据根下）
│  │  ├─ MemoryStore.cs           长期记忆（数据根下 memory.md）
│  │  ├─ LlmClient.cs             base 地址拼接 + 超时 + 错误可读化
│  │  ├─ ChatSession.cs           工具循环 / 系统提示 / 历史
│  │  ├─ MiniHttpServer.cs        loopback HTTP + SSE
│  │  ├─ UiServer.cs              路由 + 配置热更新
│  │  └─ Web/{chat.html, tools.json}
│  ├─ CadAi.Acad/                 AutoCAD 插件层（net472 + net8.0-windows，各编一次）
│  │  ├─ Plugin.cs                IExtensionApplication + AICHAT/AICFG/AISTOP/AIHIDE
│  │  ├─ PaletteHost.cs           PaletteSet + WebView2 内嵌面板
│  │  ├─ Bootstrap.cs             依赖解析（插件目录优先）
│  │  ├─ CadDispatcher.cs         主线程调度 + TaskCompletionSource
│  │  ├─ AcadToolHost.cs          读类工具 + 过滤器
│  │  ├─ AcadWriteTools.cs        变换 / 绘制 / 删除 / 撤销 / 缩放
│  │  └─ Dxf.cs                   类型名、文字、XData、面积、handle
│  └─ CadAi.Harness/              离线验证台（假图纸 + 真模型）
└─ dist/                          构建产物（NETLOAD 用这个目录）
```

---

## 3. 编译

需要 **.NET SDK 8**（本机 8.0.426 实测）。`build.cmd` 产出两个包，**不需要装任何 AutoCAD**——API 从 NuGet 官方包 `AutoCAD.NET` 取：

```bat
build.cmd
```

产物：

```
dist\net472-acad2015-2024\    net472            → AutoCAD 2015 ~ 2024（API 取自 AutoCAD.NET 20.0.1）
dist\net8-acad2025-2027\      net8.0-windows    → AutoCAD 2025 ~ 2027（API 取自 AutoCAD.NET 25.1.0）
```

`net472-acad2015-2024` 6 个文件（约 1.6 MB），`net8-acad2025-2027` 8 个（多两个 `.deps.json`，约 1.9 MB）：

```
CadAi.Acad.dll  CadAi.Core.dll  Newtonsoft.Json.dll
Microsoft.Web.WebView2.Core.dll  Microsoft.Web.WebView2.WinForms.dll  WebView2Loader.dll
```

单独编其中一个，或对着本机真实安装的 AutoCAD 编（用于验证某个具体版本）：

```bat
dotnet build src\CadAi.Acad\CadAi.Acad.csproj -c Release -t:Rebuild -f net472 -o dist\net472-acad2015-2024

dotnet build src\CadAi.Acad\CadAi.Acad.csproj -c Release -t:Rebuild -f net8.0-windows -o dist\net8-acad2025-2027

rem 指定真实安装目录（覆盖 NuGet 包）
dotnet build src\CadAi.Acad\CadAi.Acad.csproj -c Release -t:Rebuild -f net472 ^
  -p:AcadDir="D:\Program Files\Autodesk\AutoCAD 2018" -o dist\net472-acad2015-2024
```

> `-t:Rebuild` 不能省：MSBuild 的增量判断只看时间戳，系统时间一旦回退就会**静默跳过编译发旧 DLL**。
> `-p:AcadDir` 也可以走环境变量：`set CADAI_ACAD_472=...` / `set CADAI_ACAD_8=...`，`build.cmd` 会读。

`-p:AcadDir` 决定引用哪个版本的 `acdbmgd/acmgd/accoremgd/AcWindows`。三个版本对应的默认路径写在 `build.cmd` 顶部，装到别处就改那三行。

`acdbmgd / acmgd / accoremgd / AcWindows` 引用已设 `Private=false`，**不会**被复制出来——复制出来反而会和 AutoCAD 自带的版本打架。

> **WebView2Loader.dll 为什么必须挪到根目录**：AutoCAD 是宿主进程，原生库探测走的是 `acad.exe` 的 `deps.json`，不会看插件自己的 `runtimes\win-x64\native`。.NET 10 用 `NativeLibrary.SetDllImportResolver` 接管，.NET Framework 用 `SetDllDirectory`，两条路径都要求文件与 `CadAi.Acad.dll` 同级。`build.cmd` 会自动复制。

---

## 4. 在 AutoCAD 里加载

1. 命令行输入 `SECURELOAD`，确认值；若为 `1`，把**对应版本目录**加入受信任路径：
   ```
   TRUSTEDPATHS  → 追加 D:\workbuddy\CADAI\CADAI\dist\net472
   ```
   临时省事也可以 `SECURELOAD 0`（不推荐长期这样）。
2. `NETLOAD` → 选对应目录的 `CadAi.Acad.dll`（**别选错版本**）。
3. 命令行会打印：`[CadAI] 已加载，服务地址 http://127.0.0.1:xxxxx/chat.html`
4. 输入 `AICHAT`，面板会**停靠到 CAD 右侧**（可拖到左边或拖出来浮动）。

| 命令 | 作用 |
|---|---|
| `AICHAT` | 唤起 AI 面板（未创建则创建，已隐藏则显示） |
| `AIWEB` | 改用系统浏览器打开（输入法/渲染异常时的兜底，共用同一份会话与配置） |
| `AIHIDE` | 隐藏面板（服务继续跑） |
| `AICFG` | 用记事本打开数据根下的 `config.json`（改 `suppliers` 条目） |
| `AIPROV` | 列出所有供应商并切换当前供应商（不开面板） |
| `AICHECK` | 图纸自检（与 check_drawing 同一套规则），命令行列结果 |
| `CADAI_OPS` | 读 ops JSON 跑原子批（无 HTTP 场景 / accoreconsole 批处理） |
| `AISTOP` | 停掉本地服务 |
| `AISTATUS` | 查看服务地址 |

面板跟随 CAD 主题：读取 `COLORTHEME`，0 深色 / 1 浅色。
`auto_open_panel`（默认 true）为真时，CAD 打开第一个文档时自动停靠，不用手动敲命令。

### 主代理直连（把 CadAI 当子代理）

插件除了聊天面板，还开了一条**工具直连通道**：外部主代理不用经过对话模型，
直接按名字调工具，读图/统计这类确定性任务快一个量级。

端口每次启动都变、令牌每次随机，所以启动后会把一份描述文件写到：

```
<数据根>\runtime.json          （便携模式 = <包根>\users\runtime.json）
{
  "url": "http://127.0.0.1:51234/chat.html",
  "base": "http://127.0.0.1:51234",
  "port": 51234,
  "token": "6f3a…（48 位十六进制）",
  "pid": 12345,
  "version": "0.1.0",
  "started_at": "2026-10-22 16:30:00",
  "api": { "tools": "/api/tools", "invoke": "/api/tool", "chat": "/api/chat" }
}
```

用法（两步）：

```bash
# 1. 取工具清单（35 个，OpenAI function 格式）
curl -H "X-CadAI-Token: <token>" http://127.0.0.1:<port>/api/tools

# 2. 直接执行一个工具
curl -X POST http://127.0.0.1:<port>/api/tool \
  -H "Content-Type: application/json" \
  -H "X-CadAI-Token: <token>" \
  -d '{"name":"get_drawing_info","args":{}}'
```

- 令牌也可以走 `?token=`，方便手测；正式调用建议用请求头。
- 令牌优先级：环境变量 `CADAI_TOKEN` > 配置 `api_token` > 每次随机。要固定就用前两个。
- **必须校验令牌**：HTTP 层发的是 `Access-Control-Allow-Origin: *`，任何网页都能扫端口打过来。
  没有令牌的话，`/api/tool` 等于一个"任意网页可调用的图纸读写接口"。
- `/api/config`、`/api/chat` 等面板通道不受令牌影响（面板同源访问）。
- 工具自身的 `confirm` 语义不变：直连方自己负责"先看预览再确认"，服务端只按参数执行。
  文档级工具另有 `CADAI_DOC_STRICT=1`（配合 `CADAI_DOC_DIRS="D:\项目;E:\图纸"`）做目录白名单，
  多用户机器建议开。

### 首次配置（多模型 / 多供应商）

面板右上角「设置」按**供应商**维度配置，已经不再是一组扁平字段：

```
供应商（每家一份完整配置）
  ├─ DeepSeek    endpoint + key + model + max_tokens
  └─ 通义千问     endpoint + key + model + max_tokens
当前供应商 current_supplier ──→ 聊天与工具调用走这一家

视觉模型（可选，一个开关）
  └─ 不勾：图片直接发当前模型；勾了：填「来源 + 模型名」，默认同 Key
```

三层结构（与 EAToolCAD 的 `ai_config.json` 对齐，可直接迁移）：

| 层 | 字段 | 作用 |
|---|---|---|
| 模板表 | 内置 6 项 + 自定义 | 下拉选中自动带出 endpoint、协议与默认模型 |
| 供应商字典 | `suppliers.<名称>.{api_key, api_url, model, max_tokens}` | 每家存一份，随时切换 |
| 视觉模型 | `vision_supplier` + `vision_model`（`vision_api_endpoint/key` 为高级覆盖） | 勾了"额外配置视觉模型"才生效 |

**权威数据只有 `suppliers` + `current_supplier`。** 顶层 `api_key` / `api_endpoint` / `model` / `max_tokens` 是当前供应商的投影，保存时自动同步写入 —— 所以不会出现参考实现里"只改 `suppliers` 不生效"的坑。手工改配置请改 `suppliers` 里对应条目。

#### 内置模板

| 供应商 | api_url | 候选 model | 协议 | 备注 |
|---|---|---|---|---|
| DeepSeek | `https://api.deepseek.com/v1` | `deepseek-flash`、`deepseek-v4-pro` | openai | **实测支持图像**（2026-10-26） |
| 通义千问 | `https://dashscope.aliyuncs.com/compatible-mode/v1` | `qwen-max` 等 | openai | **必须带 `/compatible-mode`** |
| 智谱AI | `https://open.bigmodel.cn/api/paas/v4` | `glm-4-plus` 等 | openai | **必须带 `/paas/v4`** |
| 腾讯混元 | `https://api.hunyuan.cloud.tencent.com/v1` | `hunyuan-turbo` 等 | openai | |
| MiniMax | `https://api.minimax.chat/v1` | `MiniMax-Text-01` 等 | openai | |
| Kimi | `https://api.moonshot.cn/v1` | `kimi-latest` 等 | openai | |

选中供应商后会自动向厂商 `/models` 拉真实清单（拉不到才用上表的候选名，也可手填）。

> **只内置国内直连可用的厂商。** OpenAI / Anthropic / Gemini 的官方端点在境内连不上
> （2026-10 实测：上面六家 `/models` 都在 1~3 秒内回 401，`generativelanguage.googleapis.com`
> 8 秒无响应），所以不预置。需要的话选「自定义」：填自己的端点（直连或代理/镜像都行），
> 再在协议下拉里选 `openai` / `anthropic` / `gemini`。
>
> 协议实现全在 `LlmProtocol` 里，三家都没缩水：`/v1/messages`、`x-api-key` + `anthropic-version`、
> `tool_use` 内容块、连续同角色合并；Gemini 的 `generateContent` + `x-goog-api-key`、
> `functionCall` 无 id 的补偿编码 —— 都保留。

#### 视觉模型（可选，一个开关）

默认**不配置、不分流**：图片直接发给当前模型。面板「设置 → 视觉模型（可选）」里勾上才展开，
展开后只有两项要填：

| 项 | 说明 |
|---|---|
| 视觉模型来源 | 默认「跟随当前供应商（共用同一份 Key）」；也可以选另一家 |
| 视觉模型 | 模型名，如 `qwen-vl-max` / `glm-4v-plus` / `gpt-4o` |

不勾就完全隐藏、不写配置、不分流。勾了但没填模型，保存会拦住。

**优先选「跟随当前供应商」** —— 同端点、同 Key，只换模型名，不需要第二份 Key：

```
供应商 通义千问
  api_url       https://dashscope.aliyuncs.com/compatible-mode/v1
  api_key       sk-xxxx        ← 就这一份
  model         qwen3.8-max    ← 聊天、工具调用

额外配置视觉模型  ✓
视觉模型来源        跟随当前供应商
视觉模型            qwen-vl-max   ← 看图也用它，Key 不变
```

判定规则（`Config.ChatCanSeeImages`）：

```
vision_model 为空                      → 图片发当前模型，不分流
vision_model == 主模型名                → 同上
vision_model ≠ 主模型名                → 图片交给这个模型（同 Key 或指定供应商）
```

只有"文本在 A 家、看图必须去 B 家"才需要第二份 Key；此时若 B 家没填 Key，
发图会**提前报错**并告诉你两条路（补 B 的 Key，或改回同一家），不会拿 A 的 Key 去撞 401。

> **`chat_model_supports_vision` 是「用户声明」，不是「探测结果」。**
> 填 `true` = 这个模型能直接吃图，不用分流；不填 = 面板按"可能看不了"处理。
> 判错的代价只有两条：填 `false` 时面板多一句"看图可能报错"的提示；填 `true` 但模型真不吃图，
> 则发图 400（见下表"发图一直 400"）。它**不会**拦截请求，也不会自动改道。
>
> 2026-10-26 实测：`deepseek-flash` 接受 `image_url`。方法是不给任何图纸上下文，只发一张
> 红/绿/蓝三条竖条的 PNG 问颜色顺序，答"红、绿、蓝"（238 prompt tokens）；再走
> `/api/chat → capture_view → image → delta` 完整链路，模型能描述截图内容。
> 所以 DeepSeek 这条线**不需要**再配视觉兜底，直接把 `chat_model_supports_vision` 置 `true` 即可。

#### 环境变量（优先级最高，且不落盘）

| 变量 | 覆盖 |
|---|---|
| `CADAI_API_KEY` / `AI_SEG_API_KEY` | 当前供应商的 Key |
| `CADAI_API_URL` / `AI_SEG_API_URL` | 端点 |
| `CADAI_MODEL` / `AI_SEG_MODEL` | 模型 |
| `CADAI_VISION_API_KEY` / `CADAI_VISION_API_URL` / `CADAI_VISION_MODEL` | 视觉链路 |

#### 一个供应商的配置长这样

```json
{
  "suppliers": {
    "DeepSeek": {
      "api_key": "sk-...", "api_url": "https://api.deepseek.com/v1",
      "model": "deepseek-flash", "max_tokens": 16384
    },
    "通义千问": {
      "api_key": "sk-...", "api_url": "https://dashscope.aliyuncs.com/compatible-mode/v1",
      "model": "qwen3.8-max", "max_tokens": 8192
    }
  },
  "current_supplier": "通义千问",
  "vision_supplier": "跟随当前供应商",
  "vision_model": "qwen-vl-max",
  "chat_model_supports_vision": false
}
```

`vision_supplier` 为空 + `vision_model` 为空 = 没开视觉（默认）。
`vision_model` 是全局唯一的一份视觉模型配置，不再往每家供应商条目里各存一份。

完整样例见 [`docs/config.example.json`](docs/config.example.json)。

- `ui_mode`：`palette`（默认，停靠进 CAD）/ `browser`（用系统浏览器）。**AutoCAD 2020 若中文输入仍跳到命令行，改成 `browser`**。
- `api_endpoint` **只填 base**，代码自己补 `/v1/chat/completions`（已兼容以 `/v1` 结尾的写法）。
- 推理型模型（如 `deepseek-flash`）的思维链 token **和正文共享 `max_tokens`**。

> 设置面板里有 **测试连接**：按当前输入框里的 endpoint/key 打一次 `GET {base}/models`，
> 直接告诉你 HTTP 状态、可用模型、Key 长度和尾号。切供应商时逐个测一遍，比发消息试错快。

| 现象 | 原因 | 处理 |
|---|---|---|
| 401 且报错里带供应商名 | Key 不属于这家 / 端点填成了别家 | 用「测试连接」核对，别拿掩码当 Key |
| 请求 404 | base 路径不对（千问/智谱最常见） | 补 `/compatible-mode/v1` 或 `/paas/v4` |
| `视觉链路不可用：…还没有 API Key` | 视觉来源指向了没填 Key 的那家 | 要么补那家的 Key，要么改回「跟随当前供应商」+ 填当前供应商的视觉模型（一份 Key） |
| 发图一直 400 | 主模型被标了 `vision=true` 但其实不吃图 | 取消勾选，让视觉兜底接手 |


### `max_tokens` 怎么定（实测依据）

用本机 key 实测 CAD 典型请求的思考消耗：

| 场景 | 思考 token | 正文 token |
|---|---|---|
| 工具决策（“有几个实体”） | 0 | 24 |
| 复杂规范性分析（首轮） | 12 | 33 |
| 画矩形 + 4 个标注（首轮） | 226 | 202 |
| “写 300 字” 但上限只有 100 | 100 | **0**（全被思考吃掉） |

结论：日常 CAD 问答 4096 就够；生成文档/长表格/代码用 8192–16384；不要贴模型上限（393216），那只会让它有空间啰嗦。

### 上下文缓存（直接影响费用）

DeepSeek 的缓存是**自动**的，不用配置，按“前缀逐字节相同”命中。实测：

| 做法 | 命中 token / 总 prompt |
|---|---|
| 图纸上下文写在 system 末尾 | **0 / 2420**（每次改图况就整段失效） |
| 图纸上下文放到 user 消息开头 | **2176 / 2420**（稳定命中 ~90%） |

所以 `BuildSystemPrompt()` 里**刻意不放任何动态内容**，图纸快照在 `RunAsync` 里拼到用户消息前面。改这个文件时别往里加文件名、图层数这类字段，否则缓存全废。

### 数据根（config / memory / skills 放哪）

**纯绿色：全部落在包内 `users\`，不写注册表、不写 C 盘。**

`DataRoot.cs` 一个地方决定，判定顺序（命中即停）：

```
包根 = CadAi.Core.dll 所在版本目录（net472-… / net8-…）的上一级
       判据是上一级有 PackageContents.xml（dist\ 和 bin\ 都没有，
       所以开发态不会被误认成包）

① CADAI_DATA_DIR 环境变量          → env（测试 / 多实例 / 网盘同步）
② <包根>\users 存在且可写          → portable
③ 包根可写                         → 建 users\，portable（默认，不看任何标记）
④ 包根不可写（Program Files）      → fallback（%LOCALAPPDATA%\CadAI，面板标「兜底」）
```

- 用 `Assembly.Location` 而不是 `AppDomain.BaseDirectory` —— NETLOAD 进 CAD 后宿主是 acad.exe，
  BaseDirectory 指向 AutoCAD 安装目录，会把数据写进 Program Files。
- **只有 ③ 会读 `%APPDATA%\CadAI`，而且只在 `users\` 刚被创建的那一刻**：把旧位置的
  config / memory / skills **只补缺、不覆盖**地拷进来，免得用户重填 Key。
  `users\` 一旦存在就再也不读那边 —— 所以删掉 `users\config.json` 想重来，
  不会被旧文件复活。
- `%APPDATA%\CadAI` 已从数据链路上摘掉（2026-10-26），现在**只作只读迁移源**：
  不再往里建目录、不再往里写文件。兜底目录刻意选 `%LOCALAPPDATA%\CadAI`
  （`DataRoot.FallbackDir`），就是为了让老目录删掉之后不会被任何一次运行复活。
  `portable.flag` / `use-appdata.flag` 两个标记文件同时作废，代码里已无任何引用。
- `runtime.json` 除数据根那份正本外，还写 `%LOCALAPPDATA%\CadAI\runtime.json`
  作为**发现入口**：外部工具（`tools/cadai.py`、bridge skill）不知道用户的包放在
  哪个盘，需要一个每机固定的位置。那个目录本来就放 WebView2 缓存，不是用户数据。
- 分发不带 `users\`：`package-for-sharing.bat` = robocopy `/E /XD <包根>\users`
  + 三道断言（输出里不能有 `users\`、必须有 `CadAi.Acad.dll`、必须有 `PackageContents.xml`）。
- 面板和 `runtime.json` 里的 `data_root` 报**真实物理路径**（`DataRoot.RealDir`，
  经 `GetFinalPathNameByHandleW` 穿透目录联接），`data_root_link` 才是联接名。
  联接安装（`install-autoload.bat`）的机器，联接名是 `%APPDATA%\...\CadAI.bundle\users`，
  只报它会让用户以为数据还在 C 盘。

### 长期记忆

数据根下的 `memory.md` 是一份用户维护的 Markdown，每轮注入 system prompt。用来写那种"每次都要重复一遍"的约定：

```markdown
- 图层按 DL- / DLG- 前缀命名
- 面积统一用平方米，图纸单位是毫米要换算
- 出图比例 1:500，文字高度 2.5
- 常用图块：sym_dlyx / tjdm_30m_hl
```

三个入口：

| 方式 | 操作 |
|---|---|
| 面板「设置 → 长期记忆」 | 多行编辑 + 保存/清空，显示字符数 |
| 输入框旁的「记」按钮 | 把当前这句话（或上一条提问）一键追加，自动去重 |
| 直接编辑文件 | 按 mtime 自动重载，不用重启 CAD |

约束：

- 上限 6000 字符（约 2~3k token），超了拒绝保存
- 它在 system 里，读的是**缓存价**，每轮几乎免费；但改一次会打断一次缓存
- 与硬性规则冲突时以硬性规则为准（例如它不能让你跳删除确认）

接口：`GET/POST/DELETE /api/memory`（POST 传 `{"text":"..."}` 覆盖，或 `{"append":"..."}` 追加）。

---

### skill：可编辑的流程模板

工具解决"能不能做"，skill 解决"按你们的规矩怎么做"。每个 skill 是一个 Markdown 文件，
放在数据根的 `skills\` 下，**改完存盘即生效，不用重编译、不用重启 CAD**。

```
<数据根>\skills\
├─ _模板.md          格式说明（下划线开头的文件不加载）
├─ 施工图审查.md      示例：审查流程 + 你们院的审查要点清单
└─ 批量改文字.md      示例：替换的预览/确认/验收三步
```

文件头是 front-matter，下面写步骤：

```markdown
---
name: 施工图审查
when: 用户要求审查/检查一套施工图、出审查意见时用
tools: get_drawing_info, check_drawing, apply_ops
---

## 步骤
1. get_drawing_info 摸清规模，太大先问范围
2. check_drawing 跑通用检查，按 severity 排序
## 闸门
- 只读检查，不主动改图
```

**渐进披露**：system prompt 里只放目录（`name` + `when`），几十个 skill 也只占几十行；
模型判断要用时调 `load_skill` 拿全文，正文不占每轮 token。`list_skills` 随时列出现有流程。

两条经验：闸门（先预览再 confirm、必须先问用户）一定写进 skill，别指望模型自觉；
一个 skill 只解决一件事，不要重复工具 schema 里已有的参数说明。

注意：改 skill 会让 system prompt 变化一次，打断一次前缀缓存 —— 和改 `memory.md` 一样的代价。

## 5. 工具清单（34 个）

**读 / 量算**

| 工具 | 关键约束 |
|---|---|
| `get_drawing_info` | 文件、单位、实体计数、图层、块、选择集 |
| `get_selected_entities` | 用户说"这些/选中的"时先调它 |
| `find_entities` | 必须至少给一个过滤条件，禁止全图返回；上限 200 |
| `query_entity` | 单个实体全量属性，禁止拿来循环统计 |
| `get_entities_stats` | 服务端一次遍历聚合，支持按 XData 值分组 |
| `measure` | 按 handles 汇总长度/面积；或 from+to 两点距离、dx/dy、方位角 |
| `list_raster_images` | 光栅图元数据：路径、像素尺寸、插入点、是否嵌入 |
| `show_raster_image` | 读像素交给视觉模型；单轮最多 3 张 |
| `capture_view` | 虚拟打印当前视图为 PNG，能看最终呈现效果 |
| `zoom_to` | 按 handle / extents / center+height 设视图 |

**文件**：`read_file` / `write_file` / `list_files`（白名单 + 先预览后确认）

**写入**

| 工具 | 关键约束 |
|---|---|
| `transform_entities` | move/copy/rotate/scale/set_layer/set_color，copy 回传 `new_handles` |
| `draw_entities` | 批量 line/polyline/circle/arc/text/mtext/point/table |
| `replace_text` | 默认只预览，写入需 `dry_run=false` + `confirm=true` |
| `delete_entity` | 必须 `confirm=true` |
| `undo` | 走原生 `UNDO`，异步生效 |

**图纸级**（走 `CADAI_DOCOP` Session 命令通道）

| 工具 | 关键约束 |
|---|---|
| `new_drawing` | 目标已存在会拒绝；覆盖要 `overwrite=true` + `confirm=true` |
| `open_drawing` | 已打开只切图；`readonly=true` 只读打开 |
| `save_drawing` | 默认预览，`confirm=true` 才落盘 |
| `close_drawing` | 必须给 `path` 或 `discard=true`，否则拒绝（防模态框） |

**维护 / 校验**

| 工具 | 关键约束 |
|---|---|
| `set_units` | 只改 INSUNITS，不动几何 |
| `purge_unused` | 默认只回候选数量，`confirm=true` 才清；不碰几何 |
| `set_layer_state` | 开/关、冻结/解冻、锁定/解锁；当前层/0 层/Defpoints 跳过 |
| `check_drawing` | 只读自检 10 项，返回 findings；改完必须调 |
| `apply_ops` | 原子批：全成或全不写，默认 dry-run + plan |
| `get_text_styles` | 列出文字样式与字体，标出 `font_exists=false`（本机缺字体） |
| `set_style_font` | 直接改 TextStyleTableRecord 的字体（天正锁字体也能改）；默认只预览 |

**坐标与拾取**

| 工具 | 关键约束 |
|---|---|
| `compute_points` | 把「在哪里」算成坐标串：轴网求交 / 对象几何取点 / 两点等分 / 直接给点；返回 `points`、`args_strings`、`deltas` |
| `annotate_coordinate` | 批量标建筑/测量坐标，不用人点选（`ZB` 这类交互命令要先点一个点，喂不进鼠标点） |
| `pick` | 位置算不出来时反向让用户点/框/框选；ESC 视为「不想给」，不要原样重试同一提示 |

坐标系陷阱：命令行发的坐标按**当前 UCS** 解析，非世界 UCS 的图要传 `wcs=true`（输出 `*x,y` 强制世界坐标）；搞反建筑/测量坐标不报错，但结果整体镜像。


### 5.1 可靠性三件套

**① 自检是独立工具，不靠模型自觉**

```json
{"name":"check_drawing","args":{}}
→ {
  "ok": false,
  "summary": {"error":1,"warning":2,"info":1},
  "findings": [
    {"code":"EMPTY_TEXT","severity":"warning","message":"空文字 1 处",
     "suggestion":"确认是否模板残留…","detail":{"count":1,"handles":["2F"]}},
    {"code":"UNITS_UNDEFINED","severity":"error","message":"图纸单位未定义（INSUNITS=0）",
     "suggestion":"用 set_units {units:\"mm\"} 补齐后 save_drawing"}
  ]
}
```

检查项（10 类）：空文字、零长度/退化几何、块引用丢失、代理对象、图层名非法、图层关闭/冻结/锁定却仍有实体、0 层承载实体、外部参照未解析、**文字样式字体本机缺失**、单位未定义。命令行也能跑：`AICHECK`。

**② 原子批 + dry-run + plan**

```json
{"name":"apply_ops","args":{
  "ops":[
    {"tool":"replace_text","args":{"find":"旧图号","replace":"新图号","layer":"TK-标注"}},
    {"tool":"transform_entities","args":{"handles":["2F","30"],"op":"set_layer","layer":"DL-标注"}}
  ]}}
```

- 默认 `dry_run=true`：所有 op 在事务里跑一遍再整批回滚，返回人话版 `plan`，**图纸零改动**；
- `dry_run=false` + `confirm=true` 才提交；
- 任一 op 报错或有对象失败 → 整批 `Abort`，`applied=0`，返回 `failures[]`；
- 预演与真做走同一条代码路径，不会出现"预览说 12 处、实际改 13 处"。
- 不进批：`set_units`（头变量不走事务）、图纸级操作、`purge_unused`。

**③ 错误协议：`code` + `suggestion` + `detail`**

```json
{
  "error": "handle 不存在：3AF",
  "code": "HANDLE_NOT_FOUND",
  "suggestion": "handle 必须来自 get_selected_entities / find_entities；撤销后旧 handle 会失效。",
  "detail": { "available": ["layer","type","color"] }
}
```

`error` 保留原有字段（不破坏旧调用方），`code` 给程序分支判断，`suggestion` 是能照做的下一步，`detail` 放 `available` / `valid_range` / `failures`。已接入：未知工具、缺参数、缺过滤条件、handle 失效、确认缺失、文件不存在/只读/目录不存在、覆盖拦截、超时、原子批与自检。

**加新工具怎么改**：见 [`docs/ADD_TOOL.md`](docs/ADD_TOOL.md)，四处改动、不需动现有文件。

---

## 6. 已实测 / 待实测

**已实测（离线验证台，假图纸 + 真实 DeepSeek）：**

- LLM 连接、工具 schema 注册、多轮 tool_calls 回填 ✅
- 读链路：`get_drawing_info` → `get_entities_stats` → 生成表格答案 ✅
- 筛选链路：模型能发现"0 层只有 1 条线"与用户描述不符，主动停下来确认 ✅
- 删除闸门：`confirm=false` 时服务端拒绝 ✅

**已实测（AutoCAD 2026 真机）：**

- `NETLOAD` 成功，依赖解析（含 WebView2）正常 ✅
- `PaletteSet + WebView2` 面板正常显示、可输入、可保存设置 ✅
- **真实图纸读取**：`get_drawing_info` 22ms、`get_entities_stats` 3ms，正确返回当前 dwg 的文件名/单位/图层/实体数 ✅
  —— 这一条同时验证了 `Application.Idle` 调度、`DocumentLock`、`Transaction` 三层都是通的

**已实测（2020 / 2024）：**

- 用两版各自的 `acdbmgd/acmgd/accoremgd/AcWindows` 编译通过，源码零修改 ✅
- 同源码在 **.NET Framework 4.7** 上跑完整链路（HTTP 服务、JSON、多轮 tool_calls、SSE）通过 ✅
- 三个产物哈希互不相同，确认各自绑定对应版本的程序集 ✅
- **待真机 NETLOAD 验证**（需要你分别在 2020 / 2024 里加载一次）

**待实测：**

1. 写入类工具（draw / transform / delete）在真图上的表现
2. 模态对话框打开期间 `Application.Idle` 暂停的行为
3. `Table` 实体创建（`TableStyle` 缺失时的兜底分支）
4. `UNDO` 的异步时序
5. `zoom_to` 的 `ViewTableRecord` 观感

---

## 7. 下一步建议

1. **加视觉核验**：截图 + 视觉模型回传问题清单（`deepseek-flash` 已支持图片输入，实测可识别）。
2. **2024 兼容分支**：`CadAi.Core` 加 `net48` 目标，`CadAi.Acad` 加条件编译，一套源码两个产物。
3. **XData 业务化**：把 `xdata_app` 分组做成可配置的统计报表。
4. **写操作快照**：批量修改前导出选中实体到临时 JSON，提供 `restore_snapshot`。
5. **多轮工具预算**：给单次请求加 token 预算与超时熔断，避免长任务把面板卡住。

---

## 8. 常见坑（本项目里已经踩过并修掉的）

| 坑 | 处理 |
|---|---|
| `Editor.ZoomWindow / ZoomExtents` 不存在 | 改用 `ViewTableRecord` + `SetCurrentView` |
| `Table.Rows / Columns` 是集合不是整数 | 取 `.Count`；列宽用 `Columns[c].Width` |
| `Autodesk.AutoCAD.Runtime.Exception` 与 `System.Exception` 撞名 | 插件入口显式写 `System.Exception` |
| HTTP 线程直接调 CAD API | 一律经 `CadDispatcher`，`doc.LockDocument()` |
| 事务里抛异常留下半截修改 | `tr.Abort()` 兜底 |
| 依赖 DLL 找不到 | `Bootstrap` 挂 `AssemblyResolve` + `AssemblyLoadContext.Default.Resolving` |
| `HttpListener` 非管理员起不来 | 改用 `TcpListener` 自写 loopback HTTP |
| WebView2 白屏 / 找不到 `WebView2Loader.dll` | loader 复制到插件根目录 + `SetDllImportResolver` 接管 |
| 面板宽度下输入框把布局撑爆 | textarea `flex:1 1 0; min-width:0`，不要写 `width:100%` |
| 改完 HTML 但界面没变 | HTML 是**内嵌资源**，必须重新编译，光重启进程无效 |
| `reasoning_content ... must be passed back` | 思考模型带 `tool_calls` 的 assistant 消息必须原样回传 `reasoning_content`，`Sanitize()` 已保留该字段，别再加白名单时漏掉 |
| 缓存命中率突然归零 | 检查 system prompt 里是不是混进了动态内容（文件名、图层数、选择集） |
| `HTTP 401 Authentication Fails` | Key 无效/已撤销，不是代码问题。用面板里的「测试连接」先验一次，别靠聊天试错 |
| **刚生成的新 Key 立刻用也 401** | 新 Key 有的立即生效，有的要等十几分钟（实测出现过等约 15 分钟才从 401 变 200）。先等再测，别急着重新生成 |
| 面板里显示的是掩码 `sk-xx****abcd` | 别复制这个值，必然 401。到控制台点「复制」取完整 Key |
| 配置里出现 `MaskedKey` | 旧版把计算属性写进了 JSON，新版已加 `[JsonIgnore]`，可手动删掉该行 |

## 9. 许可

本项目以 [MIT License](LICENSE) 开源。可自由使用、修改、分发，包括商业用途，保留版权声明即可。

---

## 附：与 AI 协作

仓库里的 `BUILD-FOR-AI.md` 是给 AI 助手看的施工说明（含踩坑清单与验收标准），人和 AI 都能读。改用别的模型或换人来接手时，先让它读这份，比读代码快。

