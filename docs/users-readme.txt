这个目录是 CadAi 的「数据根」——插件所有会变的文件都在这里，不在 C 盘。
================================================================

一句话：整个 CADAI 文件夹是绿色的。
  插件、配置、API Key、skills、长期记忆全在这一个文件夹里。
  拷到任何机器、任何盘符都能直接用，不用重装、不用重新配置。

规则
  插件启动时按「CadAi.Core.dll 所在版本目录的上一级」定位包根，
  数据就放在 <包根>\users\。没有这个目录就在第一次运行时自动建出来。

  判定顺序（命中即停）：
      1. 环境变量 CADAI_DATA_DIR   → 用它（想把数据放别处时用）
      2. 已有 users 目录          → 用它
      3. 包根可写                 → 建 users\，用它（默认）
      4. 包根不可写               → 只能退回 %LOCALAPPDATA%\CadAI

  第 4 条只在包被放在 Program Files 这类只读位置时出现，面板「设置」里
  会标成「兜底」。正常情况下永远不会走到。

  %APPDATA%\CadAI 那套已经彻底废掉：本版本不会往那里写、也不会往那里建目录。
  它现在只剩一个用途——第一次生成 users\ 时，把旧版本留下的 config / skills
  拷过来一次，省得你重填 Key。拷完就再也不读那边，删掉它不影响任何功能。

搬动整个文件夹（换盘、改名、挪目录）
  整个 CADAI 文件夹随时可以搬，数据在 users\ 里跟着走，不用备份。
  搬完唯一要做的：在新位置双击一次 install-autoload.bat。
  它删掉旧联接（此时已指向空处）、按当前真实路径重建，CAD 重启即恢复。
  安装脚本只有这一个，它不往 C 盘复制任何东西。

只搬设置，不搬程序
  把整个 users\ 文件夹复制到目标机器包根下的同名位置即可。
  config.json（含 Key）、skills、memory.md 全在里面。

目录内容
  config.json      供应商配置（api_endpoint / api_key / model …）
                   删掉后要重新填 Key，删之前先备份
  memory.md        长期记忆（面板里「记忆」那栏），没有就是空
  skills\          流程模板，一个 .md 一个 skill
                   _ 开头的文件不参与加载（_模板.md 拿来照抄格式）
  runtime.json     运行时描述文件：端口 + 令牌，每次启动 CAD 重写
                   外部工具（tools\cadai.py）靠它找到当前实例

  这个目录可以整体备份、整体搬走。换机器复制两样就够：
  整个 CADAI 文件夹，或者目标机器已装插件时只复制 users\。

新增一个 skill
  在 skills\ 下新建 xxx.md，开头写 front-matter：
      ---
      name: 施工图审查
      when: 用户要求审查施工图、出审查意见时用
      tools: check_drawing, find_entities
      ---
      正文写步骤、闸门、验收标准
  存盘即生效，不用重启 CAD、不用重新编译。模型下一轮就能在清单里看到它。
  注意：正文里只能写插件真有的工具名（34 个），写了 CAD 命令（PDFIMPORT、ZB
  之类）会卡在那一步。

⚠ 分发 / 上传前务必清空这里
  config.json 里的 API Key 是明文，runtime.json 里是活令牌。
  最省事的办法：双击包根的 package-for-sharing.bat，它把整个 users\
  排除在外，对方首次运行会自动建自己的 users\。
  手工打包的话，至少删掉 config.json 和 runtime.json。
