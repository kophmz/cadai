CadAi —— AutoCAD AI 助手
====================================

在 AutoCAD 里用中文描述需求，直接完成查实体、统计、批量绘制、修改图层等操作。
面板停靠在 CAD 右侧，与图形区共用同一个窗口。

本包不含任何密钥，首次使用需要你自己填 API Key。


一、版本对应（就两个，务必选对）
------------------------------------
  包根目录下只有两个版本文件夹：

  net472-acad2015-2024\   →  AutoCAD 2015 ~ 2024   （.NET Framework 4.7.2）
  net8-acad2025-2027\     →  AutoCAD 2025 ~ 2027   （.NET 8）

  为什么一个文件夹能盖十年：AutoCAD 的 acdbmgd / acmgd / accoremgd /
  AcWindows 都属于"非强名称"程序集，.NET 在绑定引用时只认文件名、不校验
  版本号。所以用最老那版 API 编出来的 DLL，放到更新的 CAD 里照样能加载 ——
  net472-acad2015-2024\ 就是用 AutoCAD 2015 的 API 编的，一路能用到 2024。

  反过来不成立：用新版 API 编的包放到老 CAD 上会报"找不到方法"
  （MissingMethodException）。net8-acad2025-2027\ 也不能给 2024 用 —— 它是 .NET 8
  程序集，.NET Framework 的宿主根本加载不了。

  两个包都是 x64，32 位 AutoCAD 用不了。


二、安装
------------------------------------
注意：先确认运行库与 WebView2，缺了会加载失败或面板白板，见文末「九、运行前提与自检」。
四个 bat 各干什么，见包根下的 脚本说明.txt（一页看完）。
方式 A：自动加载（推荐，一次配置以后都自动加载）

  双击运行 install-autoload.bat。就这一个安装脚本，没有第二个。

  它不往 C 盘复制任何东西，只在下面这个位置建一个目录联接（一块指路牌）：

      %APPDATA%\Autodesk\ApplicationPlugins\CadAI.bundle
        └─ 联接 ─→ D:\Tools\CADAI      （就是你解压出来的这个文件夹）

  重启 AutoCAD 即自动加载，不需要 NETLOAD，也不用配 TRUSTEDPATHS
  （ApplicationPlugins 目录默认受信任）。

  插件和全部数据都留在你解压的那个文件夹里，C 盘除了这块指路牌什么都没有：

      D:\Tools\CADAI\net472-acad2015-2024\   AutoCAD 2015 ~ 2024 的程序集
      D:\Tools\CADAI\net8-acad2025-2027\     AutoCAD 2025 ~ 2027 的程序集
      D:\Tools\CADAI\users\config.json       配置和 API Key
      D:\Tools\CADAI\users\skills\           流程模板
      D:\Tools\CADAI\users\memory.md         长期记忆

  换机器：整个文件夹拷过去，双击一次 install-autoload.bat，填过的 Key 都在。

  移动 / 改名 / 换盘：搬完在新位置**再双击一次 install-autoload.bat** 就行。
  它删掉旧联接、按新路径重建，数据跟着文件夹一起走，不用重新配置。

  两个前提：这个文件夹要放在本地可写目录（别放 Program Files，也别放网络盘
  —— 目录联接只能指向本地盘）；搬动或重装前先关掉 AutoCAD。

  卸载：运行 uninstall-autoload.bat，重启 CAD。它只删联接，不动你的文件夹。
  如果以前装过老式的"复制安装"，它会先问要不要保留里面的 users\ 数据。

方式 A2：把这个包发给别人（不带你的 Key）

  CadAi 是纯绿色的：所有数据都在包内 users\ 里，包根下没有 users\ 时，
  插件第一次启动就自己建一个。所以分发时不要发 users\。

  双击 package-for-sharing.bat：它把整包复制到上一级的 CadAi-package\，
  users\ 排除在外，其余原样，可选顺手打成 zip。检查过才输出，
  防止把明文 Key 混进去。

  收到的人：解压到本地可写目录（不要 Program Files、不要网络盘）→
  双击 install-autoload.bat → 首次开 CAD 自动生成 users\，
  在面板里填一次 Key 即可。

  换机器只搬设置？把 users\ 整个文件夹拷到对方包根下同名位置就行，
  config（含 Key）、skills、memory 全在里面，不用重新配置。

  手工分发的替代做法：拷走整个文件夹后删掉 users\ 再打包。
  务必确认 users\config.json（明文 Key）和 users\runtime.json（活令牌）
  没有被带出去。

方式 B：手动 NETLOAD（临时试用）

1. 把整个 CADAI 文件夹拷到本机，例如：
      D:\Tools\CADAI

2. 打开 AutoCAD，命令行输入 TRUSTEDPATHS，
   把对应版本的目录加进去（例如 D:\Tools\CADAI\2024），保存。

   如果 SECURELOAD 为 1，这一步必须做，否则 NETLOAD 会被拒绝。
   临时验证也可以把 SECURELOAD 设为 0，但不建议长期这样。

3. 命令行输入 NETLOAD，选择对应版本的 CadAi.Acad.dll。

   加载成功会打印：
      [CadAI] 已加载，服务地址 http://127.0.0.1:xxxxx/chat.html

   注意：NETLOAD 只在本次会话有效，关掉 CAD 就要重新来一次。
   想省事就用方式 A。


三、首次配置（支持多家供应商）
------------------------------------
命令行输入 AICHAT 唤出面板 → 右上角「设置」：

  1. 「供应商」下拉选一家（默认 DeepSeek）；想加别家点「＋ 新建」，
     或选「内置模板」点「应用模板」自动带出端点和默认模型。
  2. 填 API Key（Endpoint 和模型一般已经有了）。
  3. 点「测试连接」确认显示 ✓ 连接正常，再点「保存」。

供应商是按家存的：每家一份 endpoint / Key / 模型，随时在同一个下拉里切换，
互不覆盖。当前选中的那家就是聊天和工具调用用的模型。

看图怎么办？默认不配置，图片直接发给当前模型。

如果当前模型看不了图，勾上「设置 → 视觉模型（可选）→ 额外配置视觉模型」，
展开后只有两项要填：

   视觉模型来源   默认「跟随当前供应商（共用同一份 Key）」
   视觉模型       例如 qwen-vl-max

这样同一份 Key 就够用（同端点、同 Key，只换模型名）。
只有当"文本在 A 家、看图必须去 B 家"时，才把来源改成 B 并给 B 填 Key。

不勾选就完全隐藏、不写配置、也不分流；勾了但没填模型，保存会拦住。

也可以命令行输入 AIPROV 列出所有供应商并切换；
或输入 AICFG 用记事本直接改配置文件（就在包内）：
   <包根>\users\config.json
改配置时请改 suppliers 里对应条目（顶层 api_key / model 只是当前供应商的
投影，会被自动覆盖）。

注意：Endpoint 只填到兼容接口的 base 地址，不要带 /chat/completions，
程序会自己补全。千问要带 /compatible-mode/v1，智谱要带 /paas/v4。
三个版本共用这一份配置，换版本不用重填。


3.1 配置文件和密钥存放位置
------------------------------------
CadAi 是纯绿色的：所有数据都在包内 users\ 目录，不写注册表、不写 C 盘。

包根 = CadAi.Core.dll 所在版本目录（net472-acad2015-2024 /
net8-acad2025-2027）的上一级。数据根判定按顺序，命中即停：

   1. 环境变量 CADAI_DATA_DIR              → 用它（想放别处时用）
   2. 包根下已有 users 目录（且可写）       → 用它
   3. 包根可写                             → 建 users\，用它（默认，不看任何标记）
   4. 包根不可写（装在 Program Files）      → 只能退回 %LOCALAPPDATA%\CadAI

第 4 条只在物理上没别的可写位置时出现。面板「设置」里那行数据目录会
明确标出「兜底」，看到它就说明包放在了不可写的目录。兜底故意放在
%LOCALAPPDATA%，和已废弃的 %APPDATA%\CadAI 是两个不同的目录。

所以：整个 CADAI 文件夹是一个自包含单元。插件、配置、Key、skills、
长期记忆全在一起，拷到任何机器、任何盘符都能直接用，不需要重装、
不需要重新配置。

只搬设置、不搬程序？把 users\ 整个文件夹复制到目标机器包根下即可。

   <包根>\users\config.json     配置文件，API Key 就存在这里（明文）
   <包根>\users\memory.md       长期记忆（没写过就没有这个文件）
   <包根>\users\skills\         流程模板，一个 .md 一个 skill
   <包根>\users\runtime.json    端口 + 令牌，每次启动重写
   <包根>\users\readme.txt      这个目录的用途说明

另外两处还会用到（都不是用户数据，删了会自动重建）：

   %LOCALAPPDATA%\CadAI\WebView2\        面板缓存，70~100MB
   %LOCALAPPDATA%\CadAI\runtime.json      端口 + 令牌的副本，给外部工具
                                           发现实例用（数据根里那份是正本）

%APPDATA%\CadAI 已经废弃：这个版本不再读它、也不再往里写。里面如果
还有 config.json / skills，是旧版本留下的，可以删掉。唯一的例外是
首次创建 users\ 的那一次会把 config.json / memory.md / skills 只补缺地
拷进 users\，省得你重填 Key；之后再也不碰。

想强制指定数据目录（优先级最高）：
   setx CADAI_DATA_DIR "D://我的数据//CadAI"
   重开 CAD 生效。

面板「设置」最下面会显示当前生效的配置文件路径 + 数据目录，
不确定读的是哪份，打开看一眼就知道。

几点说明：
   - Key 以明文保存，不要把 config.json 截图外发。
   - 分发用 package-for-sharing.bat，它会把 users\ 整个排除。
     手工分发的话，先删掉 users\config.json 和 users\runtime.json
     （后者是活令牌），或者干脆整个 users\ 都不发 —— 对方首次运行会自动建。
   - 换机器时把这份 config.json 复制过去即可，不用重新填。
   - 删掉 config.json 不会自动重建，要等你下次保存设置时才重新生成，
     而且 Key 需要重填一次。删之前先备份。
   - 本程序不写注册表，也不往 AutoCAD 安装目录写任何东西。


四、常用命令
------------------------------------
   AICHAT     唤出 / 重新显示 AI 面板
   AIHIDE     隐藏面板（服务继续运行）
   AIWEB      改用系统浏览器打开（面板异常时的备用方案）
   AICFG      打开配置文件（改 suppliers 条目）
   AIPROV     列出所有供应商并切换当前供应商
   AICHECK    图纸自检（空文字/零长度/图层/单位/块引用），改完图敲一下
   CADAI_OPS  读 ops JSON 跑原子批（脚本化批处理用）
   AIDIAG     面板自检：服务地址、WebView2 版本、最近错误
   AICAP      把当前视图截图存到临时目录（排查出图用）
   AISTATUS   查看服务地址与运行状态
   AISTOP     停止本地服务


五、拖入文件 / 让 AI 直接读写
------------------------------------
【方式一：拖放】
把文件从资源管理器直接拖进聊天面板即可，会出现虚线框提示。

支持：
   文本类  txt / md / csv / tsv / json / xml / ini / log / lsp / scr /
           dxf / py / js / cs / sql / html 等，按纯文本读取
   表格类  xlsx / xlsm —— 解包成制表符分隔的文本，多工作表可选
   文档类  docx / docm —— 提取正文与表格文字
   图片类  png / jpg / jpeg / webp / gif / bmp，交给视觉模型直接看

不支持（会明确报错）：
   pdf —— 需要额外解析库，当前未集成；可另存为图片后用 read_file
   xls / doc —— 老式二进制格式，请另存为 xlsx / docx
   dwg —— 二进制图纸，直接问当前打开的图纸更准

限制：
   拖放：单个文本 300 KB、单张图片 8 MB、一次最多 8 项
   read_file：单文件 30 MB，文本默认返回 6 万字符（可调至 20 万）

提示：拖入的内容只在本轮发给模型，不会写进对话历史，
      所以后续追问同一份文件时需要重新拖入。

【方式二：直接给路径】
不用拖，直接把路径写在提问里，例如：

   读一下 E:\项目\2024\料表.csv，统计每种规格的数量
   D:\datas\config.json 里超时是多少

AI 会调用 read_file 去读。规则：
   - 当前图纸所在目录默认允许
   - 其他目录会弹一次确认框，同意后本次 CAD 会话都记住
   - 文件内容会发送到你配置的模型服务，弹框里会明确提示
   - 目录太多时也可以先问"看看 E:\项目 里有什么"

【写文件】
AI 也可以写，但走"先预览、再确认"：
   1. 第一次调用只返回预览（路径、字节数、开头 200 字）
   2. 你明确同意后，它才带确认参数真正落盘
   3. 覆盖或追加已有文件时，还会再弹一次系统确认框
默认不会覆盖任何已存在的文件；删除、改名这类操作没有开放。


六、长期记忆（可选）
------------------------------------
面板「设置 → 长期记忆」里可以写一些每次都要遵守的约定，例如：

   - 图层按 DL- / DLG- 前缀命名
   - 面积统一用平方米，图纸单位是毫米要换算
   - 出图比例 1:500，文字高度 2.5

写进去之后每轮对话都会带上。输入框旁的「记」按钮可以把当前这句话
一键存进去。内容保存在 <包根>\users\memory.md（跟着包走）。


七、常见问题
------------------------------------
Q: NETLOAD 报"无法加载程序集 / 找不到方法"
   → 版本选错了。确认用的是与 CAD 版本对应的目录。

Q: 面板一片空白
   → 检查该目录下是否有 WebView2Loader.dll，且与 CadAi.Acad.dll 同级。
     整个目录要一起拷，不能只拷一个 DLL。

Q: 面板没出来
   → 命令行输入 AICHAT。若仍无反应，输入 AISTATUS 看服务是否启动。

Q: 中文输入跳到命令行（多见于 AutoCAD 2020）
   → 命令行输入 AIWEB，改用浏览器操作。
     或者用 AICFG 打开配置，把 "ui_mode" 改成 "browser"。

Q: 发图片时提示「视觉链路不可用」
   → 勾了「额外配置视觉模型」，但视觉来源指向的那家还没填 Key。
     把来源改回「跟随当前供应商」就行（同一份 Key，只换模型名）；
     或者先切到那家把 Key 填好，再把来源指回去。

Q: 提示 API Key 无效（401）
   → 先排除"生效延迟"：新申请的密钥，有的立即生效，有的要等十几分钟。
     实测遇到过刚创建时报 401、大约 15 分钟后同样的请求变 200 的情况。
     所以刚建好就报无效时，先等 10~15 分钟再点「测试连接」，
     不要急着重新生成密钥。
   → 等待后仍然无效，再检查这三点：
     1) 是否复制了完整密钥，而不是页面上的掩码（形如 sk-****8def）；
     2) 密钥是否在同一个账号下创建（换过登录方式容易开成两个账号）；
     3) 该密钥是否已经被删除或撤销。


八、卸载
------------------------------------
1. 命令行输入 AISTOP 停服务，退出 AutoCAD。
2. 删除 CADAI 文件夹。
3. 如需清理配置与缓存：
      数据就在你那个 CADAI 文件夹的 users\ 里，跟着文件夹一起没了。
      想留着（换机器接着用）：卸载前把 users\ 整个拷出来，
      解压新包后放回同名位置即可。
      %LOCALAPPDATA%\CadAI\        （WebView2 缓存 + 发现用的 runtime.json，可删）
      %APPDATA%\CadAI\             （旧版本遗留，本版本已不使用，可删）
4. 从 TRUSTEDPATHS 中移除对应路径。
   本版本已不含源泉（yqarch）相关功能。如果这台机器装过 2026-10-24 之前的
   旧包，CAD 的支持文件搜索路径里可能还留着一条 yqarch 的死路径 —— 不影响
   使用，想清掉就在 OPTIONS → 文件 → 支持文件搜索路径里手动删。

本程序不写注册表，不修改 AutoCAD 安装目录。

九、运行前提与自检
------------------------------------
运行库
  · 2020 / 2024（.NET Framework 4.7）—— Win10/11 自带 .NET Framework 4.8，一般无需安装
  · 2026（.NET 8）—— 需要 ".NET 8 Desktop Runtime (x64)"
      下载：https://dotnet.microsoft.com/download/dotnet/8.0
      是 Desktop Runtime 的 x64 版，不是 .NET Runtime，也不是 SDK。
      多数情况下装 AutoCAD 2026 时已经一并装好。

WebView2 Runtime
  · 面板靠它渲染；缺失时面板是白板，可用 AIWEB 降级到系统浏览器
  · 下载：https://developer.microsoft.com/microsoft-edge/webview2/consumer/

装完自检
  双击 check-install.bat，逐项检查：
    [1] AutoCAD 进程是否在运行（安装/卸载时必须在退出状态）
    [2] bundle 文件、各版本目录、每个 CadAi.Acad.dll 的时间与大小
    [2b] 安装方式（联接还是复制）、数据目录、config.json 在不在
    [3] .NET 8 Desktop Runtime
    [4] WebView2 Runtime
    [5] 启动后该看到的命令行输出

  最后一步要点：CAD 启动后命令行会打印
      [CadAI] 已加载 v1.0.0.0 (build MM-dd HH:mm)
  把这个构建时间与 check-install 列出的 CadAi.Acad.dll 时间对照，
  对不上就说明加载的还是旧 DLL（CAD 没重启，或装的位置不对）。
