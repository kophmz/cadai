# CadAi 文件与目录清单

> 面向分发/部署。分三部分：**分发前有什么**、**加载后生成什么**、**卸载时清理什么**。

---

## 工具清单

工具 schema 的唯一来源是 `src/CadAi.Core/Web/tools.json`（**41 个**），
分发在 `src/CadAi.Acad/AcadToolHost.cs` 的 `Execute`。
清单和数量不在这里重复维护——README 有一份带说明的，改工具时同步 README 和 `PROTOCOLS.md` 的错误码表即可。

## 一、分发包：`release\CADAI\`（或直接发 `release\CADAI.zip`）

一键生成：`package.cmd` —— 先编两个包（net472-acad2015-2024 / net8-acad2025-2027），再组装 `release\CADAI\`，最后压成 `CADAI.zip`，并自动校验包内不含 API Key。

```
CADAI\
├─ README.txt                安装说明、命令、常见问题
├─ config.example.json       配置模板（api_key 为空，api_token 留空即随机）
├─ PackageContents.xml       bundle 清单（按 CAD 版本分发组件）
├─ install-autoload.bat      安装到 ApplicationPlugins，实现开机自动加载
├─ uninstall-autoload.bat    移除自动加载
├─ check-install.bat         装完自检：CAD 进程 / bundle 文件 / .NET 8 / WebView2
├─ manual-install-steps.txt  手工安装与常见问题（含受信任位置、版本对应）
├─ net472-acad2015-2024\     6 个文件（net472，AutoCAD 2015~2024）
└─ net8-acad2025-2027\       8 个文件（net8，AutoCAD 2025~2027，多两个 deps.json）
```

**不含源码、不含密钥。** 两个版本目录的内容与 `dist\` 下对应目录完全一致。

### 自动加载（bundle）

`NETLOAD` 只对当前会话有效。要每次启动自动加载，运行 `install-autoload.bat`，它把整个包复制到：

```
%APPDATA%\Autodesk\ApplicationPlugins\CadAI.bundle\
```

AutoCAD 启动时会扫描这个目录，读取 `PackageContents.xml`，按**版本区间**挑对应组件：

| Series 区间 | 版本 | 组件目录 | 运行时 |
|---|---|---|---|
| R20.0 – R24.3 | 2015 ~ 2024 | `./net472-acad2015-2024/` | .NET Framework 4.7.2 |
| R25.0 – R26.0 | 2025 ~ 2027 | `./net8-acad2025-2027/` | .NET 8 |

区间外不加载（例如 R19.x 的 2013/2014），需要另外编译。两个区间不重叠——如果重叠，两条 Components 都会匹配，AutoCAD 会加载两份程序集并报命令重复。

卸载：`uninstall-autoload.bat` + 重启 CAD。

**一份源码，两个二进制。** 分界点不是 CAD 年份，而是**运行时**：net472 一个、net8 一个。

为什么一个 net472 包能覆盖 2015~2024 这十年：AutoCAD 的 `acdbmgd / acmgd / accoremgd / AcWindows` 都是**非强名称**程序集，CLR 绑定引用时只按文件名匹配、**不校验版本号**。所以拿最老那版 API（2015，acdbmgd 20.0.0.0）编出来的 DLL，在 24.3 的宿主里照样绑得上。反过来不成立——用新 API 编、跑老宿主会 `MissingMethodException`；net8 程序集更是根本进不了 .NET Framework 宿主。

| 目录 | 目标框架 | 适用 AutoCAD | 编译所用 API |
|---|---|---|---|
| `dist\net472-acad2015-2024\` | net472 | 2015 ~ 2024（R20.0~R24.3） | acdbmgd 20.0.0.0（AutoCAD 2015） |
| `dist\net8-acad2025-2027\` | net8.0-windows | 2025 ~ 2027（R25.0~R26.0） | acdbmgd 25.1.0.0（AutoCAD 2026） |

API 来自 NuGet 官方包 `AutoCAD.NET`（`20.0.1` / `25.1.0`），**构建机不需要装任何 AutoCAD**。要给某个具体版本单独验证时，`-p:AcadDir="<安装目录>"` 仍可切回本地程序集。

每个目录约 1.6 / 1.9 MB。net472 的包 6 个文件：

```
dist\net472-acad2015-2024\
├─ CadAi.Acad.dll                        插件入口，NETLOAD 选这个
├─ CadAi.Core.dll                        核心逻辑（LLM / 工具循环 / HTTP / UI）
├─ Microsoft.Web.WebView2.Core.dll       面板渲染
├─ Microsoft.Web.WebView2.WinForms.dll   WinForms 宿主控件
├─ Newtonsoft.Json.dll                   JSON 序列化
└─ WebView2Loader.dll                    原生加载器（必须在根目录）
```

`dist\net8-acad2025-2027\` 多两个 `.deps.json`（.NET Core 的依赖解析需要），少一个也不需要删。

要点：

- **整个版本目录一起拷**，不能只拷 `CadAi.Acad.dll`。
- 缺 `WebView2Loader.dll` → 面板白屏；缺 `Core`/`Newtonsoft` → NETLOAD 报找不到程序集。
- 目录放哪都行，但必须能被 AutoCAD 信任（见下）。
- `build.cmd` 已自动剔除 `.pdb`、`.xml`、WPF 版 WebView2 和 `runtimes\` 多架构目录。

### 运行前提

| 依赖 | 说明 |
|---|---|
| 对应版本的 AutoCAD | 2015 ~ 2024 用 net472，2025 ~ 2027 用 net8 |
| .NET Framework 4.7.2 | net472 需要；Win10/11 自带 4.8 |
| .NET 8 Desktop Runtime (x64) | net8 需要 |
| WebView2 Runtime | Win10/11 + Edge 一般已内置；缺失时自动回退浏览器（AIWEB） |

### 部署三步

1. 把**对应版本**的目录拷到目标机，例如 `<安装目录>\net472-acad2015-2024\`（2015~2024）或 `<安装目录>\net8-acad2025-2027\`（2025~2027）
2. AutoCAD 里执行 `TRUSTEDPATHS`，加入该目录（`SECURELOAD=1` 时必须）
3. `NETLOAD` → 选该目录下的 `CadAi.Acad.dll` → `AICHAT`

批量部署可预置 `config.json`，或用环境变量 `CADAI_API_KEY` 注入密钥。

---

## 二、加载后：运行时生成的文件

| 路径 | 何时生成 | 内容 | 体积 |
|---|---|---|---|
| `<包根>\users\config.json` | `AICFG` / `AIPROV` 或面板保存设置 | 供应商表 `suppliers`、当前供应商、视觉兜底、采样参数 | < 4 KB |
| `<包根>\users\runtime.json` | 每次 CAD 启动 | 当前端口、`/api/tool` 令牌、pid、版本（服务停止时删除） | < 1 KB |
| `<包根>\users\memory.md` | 首次保存长期记忆 | 团队规范、单位约定（Markdown） | ≤ 6 KB |
| `<包根>\users\skills\*.md` | 首次启动生成 `_模板.md` 与示例 | 流程模板（skill），只读目录进 system，正文按需 load_skill | 每个 ≤ 20 KB |
| `%LOCALAPPDATA%\CadAI\WebView2\` | 首次打开面板 | WebView2 内核缓存 | 70 ~ 100 MB |
| `%LOCALAPPDATA%\CadAI\runtime.json` | 每次 CAD 启动 | 端口 + 令牌的**副本**，给不知道包在哪的外部工具当发现入口 | < 1 KB |

`<包根>` = `CadAi.Core.dll` 所在版本目录的上一级，就两个版本子目录
（`net472-acad2015-2024` / `net8-acad2025-2027`）共用同一份 `users\`，
换版本不用重填 Key。包根没有 `users\` 时首次运行自动建；
包根不可写时（装在 Program Files）才退到 `%LOCALAPPDATA%\CadAI`（面板标「兜底」）。

`%APPDATA%\CadAI` 已经废弃：只作为**只读迁移源**在首次建 `users\` 时被读一次，
不再被写、也不会被重建（2026-10-26）。

内存态（不落盘）：对话历史（24 条上限）、HTTP 端口（每次随机，`AISTATUS` 查看）。

**不写入**：注册表（零项）、AutoCAD 安装目录、系统临时目录。

---

## 三、卸载与清理

| 操作 | 影响 |
|---|---|
| 删除对应版本目录 | 该版本不再加载；需重启 CAD |
| 删除 `<包根>\users\` | 配置、记忆、skills 全丢（**建议先备份 memory.md**）；下次启动重新建空目录 |
| 删除 `%LOCALAPPDATA%\CadAI\` | 释放 70 MB+ 缓存；下次自动重建 |
| 删除 `%APPDATA%\CadAI\`（旧版本遗留） | 无影响，本版本不再使用 |
| `TRUSTEDPATHS` 里的记录 | 手动移除 |

`AISTOP` 只停 HTTP 服务，不卸载程序集。.NET 程序集加载后无法卸载，换版本必须重启 CAD。

---

## 四、源码目录（开发侧，不分发）

```
<工程根>\
├─ build.cmd                 一键编译两个包 → dist\{net472,core}
├─ package.cmd               编译 + 组装 release\CADAI + 打 zip
├─ README.md                 实现说明、坑位清单
├─ dist\                     中间产物（按版本）
├─ release\                  分发件（CADAI\ 与 CADAI.zip）
├─ docs\
│  ├─ README.md              目录导航（先看这份）
│  ├─ DECISIONS.md           已定决策 / 已否决方向 / 推翻记录
│  ├─ TODO.md                待办与验收标准
│  ├─ PROTOCOLS.md           多协议、错误码与 outcome 语义
│  ├─ ADD_TOOL.md            加新工具的四处改动与闸门范式
│  ├─ STRUCTURE.md           本文
│  └─ (打包资源)             bat/ps1/txt/xml/json —— package.cmd 按文件名取，勿挪勿改名
├─ src\
│  ├─ CadAi.Core\            net472 + net8.0   与 CAD 无关
│  ├─ CadAi.Acad\            net472 + net8.0-windows   插件层（net472 编两次）
│  └─ CadAi.Harness\         net472 + net8.0   离线验证台
├─ tools\                    主代理侧调用入口与无头批处理（随仓库分发）
│  ├─ cadai.py               桥接客户端，外部代理的命令行入口
│  ├─ cadai_orch.py          编排层，统一返回 dict
│  ├─ start_cad.py           启动 CAD 并点掉启动期模态框
│  ├─ cadbatch.py            accoreconsole 无头批量导出
│  ├─ cadfix.py              无头批量修复（只在副本上动）
│  └─ audit_report.py        读 *.cadai.json 出体检报告（纯离线）
└─ _tmp\                     调试产物，可整体删除
```

> **验收/评测脚本不在仓库里。** 23 个 `test_*.py` + `regress.py` + `routing_bench.py` 等 30 个开发期
> 自测工具放在与工程根平级的 `CADAI-tests/` 目录，不随 GitHub 分发。
> 登记表见该目录的 `README.md`。仓库内 `tools/` 只留调用入口与无头批处理能力。

编译细节：

- `net472-acad2015-2024` 用 `-p:AcadDir="<对应版本安装目录>"` 指定引用哪一版 AutoCAD 的托管程序集，`build.cmd` 已封装好。
- 两个目标都从 NuGet 官方包 `AutoCAD.NET` 取 API（`20.0.1` = AutoCAD 2015、`25.1.0` = AutoCAD 2026），构建机不需要装 AutoCAD；`-p:AcadDir` 可切回本地安装目录。
- 2026 目标是 `net8.0-windows`（实测 `acdbmgd.runtimeconfig.json` 为 `tfm: net8.0`），**.NET SDK 8 即可编译**，不需要 SDK 10。注意 NuGet 包的 `25.1.1` 是 2026.1.2 的 .NET 10 版，只有 net10 资产，net8 用不了 —— 必须用 `25.1.0`。
- 2025（R25.0）与 2026 同为 net8，`core` 包同时声明 R25.0~R26.0；2027（R26.0）属 .NET 10 宿主，net8 程序集按官方说明可继续运行，尚未真机验证。

---

## 五、多台机器部署检查表

- [ ] 目标机 AutoCAD 版本与 `dist\<版本>` 目录对应
- [ ] 目录内 6 个文件齐全，`WebView2Loader.dll` 在根目录
- [ ] `TRUSTEDPATHS` 已包含该目录
- [ ] `NETLOAD` 后命令行出现 `[CadAI] 已加载，服务地址 http://127.0.0.1:xxxxx/chat.html`
- [ ] `AICHAT` 后右侧出现面板（不是浏览器窗口）
- [ ] 设置里「测试连接」显示 `✓ 连接正常` 和模型列表
- [ ] 问"这张图里有什么"，能返回真实实体数
