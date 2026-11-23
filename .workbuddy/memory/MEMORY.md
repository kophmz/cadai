# CadAI 项目记忆

> 压缩前原稿：`.workbuddy/memory-backup-20261021/`（细节证据以备份为准）。

## 产物与结构
- `src/CadAi.Core`（`net472;net8.0`，LLM+对话循环+HTTP+WebUI，无 CAD 依赖）
- `src/CadAi.Acad`（`net472;net8.0-windows`，插件层）
- `src/CadAi.Harness`（离线验证台，`CADAI_MOCK_IMAGE` 注入图片）
- **两个包**：`dist/net472-acad2015-2024`（6 文件 1.6MB）、`dist/net8-acad2025-2027`（8 文件 1.9MB）—— 目录名带 CAD 版本区间，用户不必猜→ `release/CADAI/`（+可选 zip）。目录名直接用 .NET 版本号，一眼区分
- 旧的四版产物（2020/2022/2024/2026）已归档到 `_dist-archive/`，仅作回退
- 运行时：`%APPDATA%\CadAI\config.json`、`memory.md`；面板缓存 `%LOCALAPPDATA%\CadAI\WebView2`（70~100MB）。无注册表写入。

## 版本矩阵（两包口径，2026-10-25 落地）
| 包 | 目标框架 | 覆盖 | 编译所用 API | 说明 |
|---|---|---|---|---|
| `net472` | net472 | 2015~2024（R20.0~R24.3） | acdbmgd **20.0.0.0**（AutoCAD 2015，NuGet `AutoCAD.NET 20.0.1`） | 一份二进制盖十年；2026 上也实测可跑 |
| `net8` | net8.0-windows | 2025~2027（R25.0~R26.0） | acdbmgd **25.1.0.0**（AutoCAD 2026，NuGet `AutoCAD.NET 25.1.0`） | 需 .NET 8 Desktop Runtime；`25.1.1` 是 net10 资产，net8 用不了 |

- 分界点是**运行时**不是年份：net472 一个、net8 一个。
- ★ **构建不再需要装 AutoCAD**：默认走 NuGet `AutoCAD.NET`（依赖链自动带出 `AutoCAD.NET.Core`=AcCoreMgd、`AutoCAD.NET.Model`=AcDbMgd）。要对着真实安装验证仍可 `-p:AcadDir`，或 `set CADAI_ACAD_472` / `CADAI_ACAD_8` 让 build.cmd 读。
- 两个包都是 x64；32 位 AutoCAD 加载不了。要覆盖需另加 x86 目标。

## 跨版本兼容（官方表 + 实测，2026-10-25 核实）
- 官方「关于 Managed .NET 兼容性」：**用某版 SDK 编译，覆盖该行所列版本** —— 24.3 SDK → 2021/2022/2023/2024；23.1 SDK → 2020/2019；25.1 SDK → 2026/2025。这就是"一个 SDK 通吃多版"的出处。
- ★ 机制：Autodesk 的 `Acdbmgd/Acmgd/accoremgd/AcWindows` **都是非强名称**（PublicKey=null）→ CLR 绑定时只按简单名称、**不校验版本**。所以低版本 SDK 编的插件在高版本进程里不会因版本号报错，真崩只可能是 API 缺失/签名变化。硬断点只有两个：**Release 号（23.x / 24.x / 25.x）+ 运行时（net472 vs net8）**。
- ★ 实测反常结果：`dist\2020`（net472、引用 23.1）在 **AutoCAD 2026** 上 NETLOAD 成功、AICHECK OK、`CADAI_OPS` 写入成功（applied=1，实体 0→1）。说明 .NET 8 宿主经 mscorlib facade 能加载 net472 程序集并调 CAD API。"单包通吃 2019-2026"技术上成立（读+写已验证），但 **UI/WebView2 未验证**（`#if NETFRAMEWORK` 走 SetDllDirectory + WinForms），官方不背书 → 只建议用于 accoreconsole / `/api/tool` 无面板场景。
- 反向不成立：net8 包无法跑回 .NET Framework 宿主（2020-2024）。
- **2026.1.2（2026-08-06）起宿主升 .NET 10**；本机 `acdbmgd.runtimeconfig.json` 仍是 net8.0 → 说明未打 1.2。微软 2026-11-10 停更 .NET 8，Autodesk 已把 2025.1.4 / 2026.1.2 / 2027 全面转 .NET 10。下一步应加 `net10.0-windows` 目标（需 SDK 10），官方称 net8 编译的插件"应继续运行"。
- 另一条通吃路线是 **COM Interop**（跨版本无需重编），但只能做命令级操作，拿不到 Transaction/DocumentLock/PaletteSet —— 本项目不走。

## 构建铁律
1. `dotnet build` 必须 `-t:Rebuild`——系统时间回退会让增量判断跳过编译，静默发出旧 DLL。
2. `.cmd/.bat/.ps1` 一律 **纯 ASCII + CRLF**。LF 行尾报"找不到批次标签"；无 BOM 的 UTF-8 ps1 被 PS5.1 按 GBK 解析直接语法错。
2.1 **顶层行不要写 `2^>nul`**：`^` 会把 `>` 转义成字面参数，tasklist/reg 会回 `无效参数 - '2>nul'`。顶层写 `2>nul`；只有 `for /f ('cmd')` 内部才需要 `^>`/`^|`。稳妥做法是重定向到临时文件再用 findstr。
2.2 **`%ProgramFiles(x86)%` 不能出现在 `(...)` 块里**：变量先展开再解析块，`(x86)` 的 `)` 会提前闭合块。先赋值给 `PF86` 也没用，必须改用 `goto :label`。
3. 改 bat 整文件重写，禁止子串替换（曾把 `goto :fail` 里的 `:fail` 当锚点，写坏结构）。
4. `PackageContents.xml` 由 `docs/make-packagecontents.ps1` 按 dist 实际目录生成，只声明存在的版本。
5. `package.cmd` 密钥自检用 `sk-[A-Za-z0-9]{24,}`（`findstr sk-` 会误命中 task-）。
6. **2026 目标 = `net8.0-windows`**（`acdbmgd.runtimeconfig.json` 实测 `tfm: net8.0`），SDK 8.0.426 能编，不需要 SDK 10。早期误记为 net10 已纠正。
7. build.cmd 不再 `rmdir /s /q dist` 全删，改为每个版本只清自己的 `dist\%VER%`；装不了的那几版（本机缺 AutoCAD 2020/2024 程序集）保留旧产物，不会被顺带删掉。
8. `make-packagecontents.ps1` 按**区间**声明组件：`legacy`=R20.0~R24.3、`core`=R25.0~R26.0；脚本会检测区间重叠并 WARN（重叠 = AutoCAD 加载两份程序集、命令重复）。新增目录名要在脚本的 `$ranges` 里登记，否则 WARN skipped。
9. csproj 的 AutoCAD 引用是双模式：默认 `PackageReference AutoCAD.NET`（无 AutoCAD 也能编），显式给 `-p:AcadDir` 才用本地安装目录；`ExcludeAssets="runtime"` 保证 acdbmgd 不被复制进输出。
10. ★ **`install-autoload.bat` 只能在"解压出来的包目录"里运行**（如 `release\CADAI\`）。它会先 `rmdir /s /q %TARGET%`，若在安装目标 `%APPDATA%\...\CadAI.bundle` 里运行，等于删掉自己 → bundle 被清空。已加路径比较保护（在目标目录跑直接 FAIL、不动文件）；出问题时从 `release\CADAI` 整个复制回去即可。
11. 视觉能力判定 = **`ModelCaps` 按名字猜 + `VisionCache` 实测覆盖**。缓存落 `%APPDATA%\CadAI\vision.json`，键是 `protocol|endpoint|model`，只存 yes/no（unknown 不入库）；点过「试一张图」后，模型清单角标直接显示实测结论。

## 运行时要点
- CAD API 只在主线程：`CadDispatcher`（ConcurrentQueue + Application.Idle + TCS + DocumentLock）。
- HTTP 用 `TcpListener` 裸写（MiniHttpServer），避开 HttpListener 的 URL ACL。
- HTML 是内嵌资源：改完必须重编，重启进程无效。
- `WebView2Loader.dll` 必须在插件根目录，`PaletteHost` 静态构造用 `SetDllImportResolver` 接管。
- 端口每次 CAD 启动都变；本机调用须 `ProxyHandler({})` 绕系统代理。
- 带 tool_calls 的 assistant 消息必须回传 `reasoning_content`，否则 400。

## 工具（35 个）
get_drawing_info / get_selected_entities / find_entities / query_entity / get_entities_stats / measure / list_raster_images / show_raster_image / capture_view / zoom_to / read_file / write_file / list_files / transform_entities / draw_entities / replace_text / delete_entity / undo / new_drawing / open_drawing / save_drawing / close_drawing / set_units / purge_unused / set_layer_state / check_drawing / apply_ops / get_text_styles / set_style_font / yq_search / yq_run / yq_load / annotate_coordinate / compute_points / pick

- 扩展四处：`tools.json` schema → partial 类方法 → `Execute` switch → 系统提示【可用工具】。
- **check_drawing**：只读自检 9 项；`ok=false` 表示有 error 级问题；命令 `AICHECK`。改完图必须跑。
- **apply_ops**：原子批，同一事务，失败整批回滚；`dry_run` 默认，返回 `plan`；不支持 set_units/图纸级/purge。`CADAI_OPS <json>` 是 accoreconsole 入口。
- **错误协议**：`{"error","code","suggestion","detail"}`，`error` 保留兼容。新错误一律用 `ErrObj(code,msg,suggestion,detail)`。
- 图片：工具返回 `_images`，`ChatSession` 摘出后补一条 user 多模态消息（tool content 只能字符串）；单轮 3 张。
- 实测 token：1280×800 → 695；1600×1000 → 1002（不是"几万"）。
- 缓存按前缀匹配：图况放 system 末尾会让 `hit` 2176→0，必须放 user 开头（稳定 ~90%）。

## 文件读写
- 白名单 `AllowedDirs` 会话级：图纸目录默认放行，其他目录弹框确认后记住；`GetFullPath` 规范化防 `..`。
- `read_file`：单文件 30MB、文本默认 6 万字符（可到 20 万）；严格 UTF-8 → GB18030 → 替换；xlsx/docx 解 zip 读 XML；pdf/xls/doc 明确拒绝。
- `write_file`：默认 dry run 只预览，`confirm=true` 才落盘；覆盖/追加需显式 mode 且再弹确认。

## AutoCAD API 坑
| 现象 | 正解 |
|---|---|
| eInvalidInput | 先 `PlotPaperUnits=Pixels`；`SetClosestMediaName` 尺寸单位不能传 Pixels；先写窗口再切 `PlotType.Window` |
| 介质/尺寸不对 | 换设备后必须 `RefreshLists`；介质名自解析 `(W x H)` + `SetCanonicalMediaName` |
| 出图大面积白边 | 纸张与视图方向不一致要转 90°；按内容裁边，扫描须内缩 1%（否则被页面细边框骗） |
| 图片取不到像素 | `RasterImageDef` 无 SaveImage；嵌入图/源文件丢失无兜底 |
| MText 改字 | `Text` 只读，只能写 `Contents` |
| 缩放 | 无 `Editor.ZoomWindow`，用 `ViewTableRecord.SetCurrentView` |
| 类型撞名 | `PlotType`(Db/Plotting)、`Image`(Db/System.Drawing)、`Exception`(Acad/System) 全写全限定 |
| net472 缺 API | 无 `NativeLibrary`（改 `SetDllDirectory`）；压缩需显式引用 `System.IO.Compression[.FileSystem]`、`System.Xml.Linq` |

## UI / WebView2
- `AllowExternalDrop=true` 只给 JS `File` 对象，**拿不到路径**；`WebView2.AllowDrop` 只读，宿主接不住 OLE → 要路径只能原生对话框（📄/📁 + `WebMessageReceived`）。
- 失败必须可见：初始化/导航/12s 超时统一走 `Fail()`，面板显示红字+地址，否则白板无从排查。
- 输入区：textarea 占整宽、按钮独立一行靠右。
- Edge headless 最小窗宽 ~500px，`--window-size=430` 截图被裁是假象。

## 配置模型（多供应商）
- 权威数据 = `suppliers` 字典 + `current_supplier`；顶层 `api_key/api_endpoint/model/max_tokens` 只是**当前供应商的投影**（`FlushCurrent()` 单向写入）。手改配置必须改 `suppliers` 条目，改顶层会被覆盖。
- 内置模板 `ProviderTemplates`（**只留国内直连可用的 6 家**：DeepSeek / 通义千问 / 智谱AI / 腾讯混元 / MiniMax / Kimi + 自定义）：千问须 `/compatible-mode/v1`、智谱须 `/paas/v4`，用厂商标称根路径必 404。
- ★ OpenAI / Anthropic / Gemini **不再内置模板**（2026-10 用户决定）：官方端点境内连不上，要用走「自定义」+ 选协议。协议实现留在 `LlmProtocol`，功能不缩水。
- 视觉：**默认不分流**。`ChatCanSeeImages` 判定顺序 = `chat_model_supports_vision` > `vision_model≠model（主模型不看图）` > `vision` 标记。为假且目标确实不同才切 `vision_supplier`。
- ★ **一份 Key 就能用视觉**：同供应商同端点同 Key，只换 model 名（`model=qwen-max` + `vision_model=qwen-vl-max`）。别把"填了 vision_model"当成"主模型能吃图"，否则纯文本模型收到 image_url 必 400（已踩过）。
- 视觉目标缺 Key 时**发图前**报错并给两条路，绝不拿主供应商的 key 去打别家端点。
- `LlmEndpoint` + `SameTargetAs` 比较（端点/key/模型）；`LlmClient` 吃端点档案；`ChatSession` 按签名缓存双客户端，保存设置即时生效。
- 覆盖顺序：环境变量（`CADAI_*`，兼容 `AI_SEG_*`，走 `[JsonIgnore]` 运行期字段，**不落盘**）> 顶层 `vision_*` 覆盖 > `vision_supplier` 条目 > 当前供应商。
- Anthropic 协议**已原生支持**（`x-api-key` + `/v1/messages` + `tool_use` 块），只是不再预置官方端点；接第三方网关或直连都可以，走自定义。
- 连通性实测（2026-10，境内）：6 家国产 `/models` 均 1~3 秒回 401；`generativelanguage.googleapis.com` 8 秒无响应。

## 主代理直连（CadAI 当子代理）
- `/api/tools`（清单，25 项）+ `/api/tool`（直接执行）是主代理通道，必须带 `X-CadAI-Token` 或 `?token=`。
- 端口每次启动都变 → 插件写 `%APPDATA%\CadAI\runtime.json`（port/token/pid/version），Stop 时删。客户端一律读它，别写死端口。
- 令牌优先级：`CADAI_TOKEN` > 配置 `api_token` > 每次随机。`tools/cadai.py` 已自动处理。
- HTTP 层**不发** CORS 头：面板同源够用，发 `*` 等于任意网页可调工具通道。
- 图纸级工具闸门：`new_drawing(path=已存在)` 必须 `overwrite=true`+`confirm=true`；`CADAI_DOC_STRICT=1`+`CADAI_DOC_DIRS` 做目录白名单；`CADAI_DOC_TOOLS=0` 总开关。
- 回归：`python tools/test_doctools.py --port <p> --dir _tmp/xxx`（25 项）。**第 6 步会 discard 当前图，只能在废弃实例跑。**

## 排障
- `AIDIAG`（地址/WebView2 版本/缓存/最近错误）、`AICAP`（立即出图）、`AIREAD`（直接解析文件）、`AISTATUS`、`AISTOP`、`AIWEB`、`AIPROV`（列出/切换供应商）。
- 装完必看命令行 `[CadAI] 已加载 v... (build MM-dd HH:mm)`，时间不对就是没装进去。
- `SECURELOAD` 会拦 NETLOAD 且不报原因；目录须进受信任位置。
- `(arx)` 不含 .NET 程序集；防重复加载用 `*CADAI-LOADED*` 会话变量；重复 NETLOAD 静默无害。

## 明确不做
- 会话持久化（跨图纸恢复会串 handle）。
- PDF 文本解析（NuGet 取不到稳定 PdfPig）。
- 删除/改名/写二进制（不可逆）。
- `acgsGetScreenShot` 私有导出（签名可从修饰名还原，但语义与内存所有权无保证，崩在原生层）。

## 未闭合
- 2022 的 bundle 自动加载未真机验证（仅 NETLOAD 手工验证）。
- 2014 无程序集未编；老机 WebView2 / .NET 4.8 存疑。
- `capture_view` 在 2022 上的 PlotSettings 差异未测（`MissingMethodException` 风险点）。

12. **源泉设计（yqarch）用「随包精简版」，不再用本机的**（2026-10-25 用户决定）。
    - 精简包在 `release/CADAI/yqarch/`（约 11MB）：`yqarch.vlx` + `yqarch.dll` + `yqarch.slb` + `ACAD.PAT`/`ACADiso.PAT` + `_yqarch_res.txt` + `library/` + `fonts/` + `user1/`（`config.txt` 是必需文件）。
    - 刻意排除 `setup.exe`/`gsetup.exe`/`uninst.exe`/`install.vlx`、`*.cuix`/`*.mnu`/`*.mnl`/`*.mnr`、`acad.lsp`/`yqstart.lsp`/`yqpanel.lsp`、`*.chm`/`*.doc` —— 只要不跑 yqstart/yqpanel 不调 `c:yq_menu`，就不注册任何 UI（菜单/图标/面板）。
    - 生成：`docs/make-yqarch-pack.bat`（自动探测 C:/D:/E: 盘、用户目录、Program Files 的 yqarch，或传 sys 目录）。
    - `YqLocator` 顺序：`path=` 显式 > 随包精简版（从 dll 目录往上三层找 `yqarch/`）> **本机安装**（仅当包里没带时才兜底）。原来写死 `C:\yqarch\YQArch\sys\yqarch.vlx` 已删。
    - bundled 模式额外做三件事：`yqarch/` 进 TRUSTEDPATHS；把 `yqarch/`、`fonts`、`library`、`user1` **前置**到支持路径（findfile 取第一个命中，不前置会用本机那份的数据）；load 成功后把 `yq_library`/`yq_user` 指回包内。
    - 装过源泉的机器：源泉自己的 `sys/acad.lsp` 在 CAD 启动时已加载它并装上菜单/面板；我们再 load 包内一份 → `c:` 命令被重定义（后者赢），菜单按钮点下去也走包内版本。版本差得多时菜单里个别命令会「未知命令」，属预期。
    - `AIDIAG` 现在会打印「源泉设计：随包精简版 …（本机也装了 …，按统一策略未使用）」。这行必须排在面板/WebView2 之前——核心控制台里 `AIDIAG` 跑到 PaletteHost 那段会段错误。
13. 三个 bat 的分工：`install` 自毁保护 + **CAD 运行就拒绝**（`tasklist | findstr` 管道）+ 复制 `net472-acad2015-2024`/`net8-acad2025-2027`/`yqarch` + 校核 dll 落地 + 报源泉两种模式；`check` 六项（CAD/bundle/.NET8/WebView2/源泉[bundled+local]/提醒）；`uninstall` 二次确认 + 调 `yqarch-unlink.ps1` 清 ACAD 与 TRUSTEDPATHS 里的包内 yqarch 条目 + 可选清 `%APPDATA%\CadAI` 与 WebView2 缓存。
14. 装好的源泉路径证据：`HKCU\Software\Autodesk\AutoCAD\R25.1\ACAD-xxxx:804\Profiles\<profile>\General` 的 `ACAD` 值里有 `C:\YQARCH\YQARCH\SYS` 四项；`TRUSTEDPATHS`/`SECURELOAD` 在 `…\Variables` 下。TRUSTEDPATHS 可写（setvar 成功），ACADPREFIX **只读**（setvar 被拒）。
