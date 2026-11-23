# 图纸级工具：从"会挂死"到"稳定"的完整记录

状态：**已解决，默认开启**。走 `CADAI_DOCOP`（`CommandFlags.Session`）命令通道，
25 项回归全绿；另有 accoreconsole 无头批处理作为批量方案。

## 一、最初的问题

`new_drawing` / `open_drawing` / `save_drawing` / `close_drawing` 直接在
`Application.Idle` 回调里调 `DocumentManager.Open/Add/Close`：

- 关图之后 CAD 抛 `Object reference not set to an instance of an object` 未处理异常
- 弹模态框，点「继续」还会再弹
- 主线程被占，插件的 Idle 队列不再被调度 → 所有 HTTP 请求挂死 → 只能杀进程

证据链：

| 证据 | 说明 |
|---|---|
| `%TEMP%\cadai_docops.log` 断在 close 之后 | 下一条连 `>>` 都没写，说明根本没进我们的代码 |
| `%TEMP%\cadai_crash.log` 为空 | `AppDomain.UnhandledException` 没触发，异常在 AutoCAD 自己的托管层就被捕获弹框 |
| 关掉面板照样崩 | 排除 WebView2 |
| 纯 open→close 15 轮不崩，掺读类工具 2 轮内崩 | 指向"Idle 里做文档结构变更" |

## 二、解法：把图纸操作搬到命令上下文

```
HTTP 线程 ──入队──> DocJobs ──SendStringToExecute("CADAI_DOCOP")──> 主线程命令上下文
                          <──TaskCompletionSource──────────────────┘
```

- `[CommandMethod("CADAI_DOCOP", CommandFlags.Session)]`：Session 标志就是给
  "要开关图纸"的场景用的，在应用上下文里执行
- 一个命令只做一件结构性操作，做完退出；队列里还有就再排一次，避免连续开关图
- `Invoke` 里把这四个工具**绕开 CadDispatcher**，否则 HTTP 线程等命令、命令等 Idle，
  三方互等
- Job 有 180s 超时：CAD 忙/弹框时返回明确错误，不再无声挂死

配套修掉的两个真问题：

1. **同名覆盖 `eFilerError`**：`Database.SaveAs` 覆盖当前已打开的文件要用
   4 参数重载 `SaveAs(path, true, DwgVersion.Current, SecurityParameters)`
2. **`CloseAndSave` 在无改动时不写盘**：先查 `DBMOD`，有改动才 `CloseAndSave`，
   否则 `CloseAndDiscard`；存到别的文件则 `SaveAs` + `CloseAndDiscard`

## 三、验证

`tools/test_doctools.py`，25 项断言，`--port` 指向实例：

- 新建（CAD 默认模板，毫米单位）
- 复制模板 + 打开
- 绘制 → 预览 → 确认存盘 → 文件真的存在
- 关图参数缺失被拒（防止模态框）
- 关图、重开、读回实体数与图层
- 重复 open 同一张图不重复开
- 带 path 另存并关闭
- 打开不存在的图明确报错
- 批量：3 张图 建→画→存→关→再读回，实体数分别 2/3/4

结果：**25/25 通过**，无对话框，`cadai_crash.log` 为空。

## 四、批量处理：两条路

### 路线 A：同一实例里循环（适合几十张、要用当前 UI 状态）

```
new_drawing / open_drawing → 读类工具 → save_drawing → close_drawing
```

每次约 2–4s（大头是 CAD 打开图纸本身）。走的就是上面那套命令通道。

### 路线 B：accoreconsole 无头批处理（适合成百上千张、纯跑规则）

`tools/cadbatch.py`：一张图一个 `accoreconsole` 进程，加载插件 → `CADAI_EXPORT`
→ 落 `<dwg>.cadai.json`，全程无 UI、无 HTTP、无 Idle，和正在用的 CAD 完全隔离。

```
python tools/cadbatch.py 目录或文件... --jobs 3 --xlsx out/report.xlsx
```

实测 8 张图并发 3，8/8 成功，21 个实体，出 CSV + XLSX。两个坑已经处理：

- LISP 字符串里 `\` 是转义符，`(command "_.NETLOAD" "C:\Users\...")` 会被吃成
  `C:Usershumin...`；路径一律换正斜杠
- `accoreconsole` 脚本跑完会停在提示符等输入，必须 `stdin=DEVNULL`，否则永远不退出

## 五、何时还会出问题

- CAD 正在跑长命令或弹着对话框时，180s 超时会返回错误，属预期
- 批量跑几十张图时建议 `--jobs` 不超过 4：每个 accoreconsole 也是一个完整 CAD 内核
- `CADAI_DOC_TOOLS=0` 可一键关掉图纸级工具（出问题时的止血开关）

## 六、给主代理的直连通道（CadAI 当子代理）

定位：**主代理负责规划，CadAI 只负责执行 CAD 动作**。所以除了 `/api/chat`（会走一遍子模型），
还要一条 `/api/tool`：主代理自己看数据、自己决定下一步，不再为"读一次图"付一次模型往返。

发现方式：启动时写 `%APPDATA%\CadAI\runtime.json`（端口、令牌、pid、版本），停止时删除。
端口每次都可能变，靠人抄不现实，必须落文件。

令牌：`CADAI_TOKEN` 环境变量 > 配置 `api_token` > 每次随机。`/api/tool` 与 `/api/tools`
必须带 `X-CadAI-Token`（或 `?token=`），否则 401。

**为什么非加不可**：HTTP 层为了面板能跨源，发的是 `Access-Control-Allow-Origin: *`。
不加令牌时，任何本地网页扫到端口就能 `POST /api/tool` 删实体、写文件——那不是"监听 127.0.0.1"能挡住的。

## 七、闸门与开关（2026-10-22 加固）

| 闸门 | 位置 | 行为 |
|---|---|---|
| 新建覆盖 | `AcadDocTools.DoNew` | `path` 已存在时**直接拒绝**；要覆盖必须 `overwrite=true` + `confirm=true`，否则只回预览 |
| 超时作废 | `DocJobQueue.Run` | 调用方超时后给 job 打 `Cancelled`，命令上下文出队时跳过，不再"事后偷偷执行" |
| 目录严格模式 | `CADAI_DOC_STRICT=1` + `CADAI_DOC_DIRS` | 只放行图纸目录、"文档"目录与白名单目录；默认关闭（本机可信通道） |
| 总开关 | `CADAI_DOC_TOOLS=0` | 关掉四个图纸级工具 |
| 令牌 | `runtime.json` / `CADAI_TOKEN` | `/api/tool`、`/api/tools` 校验 |

另外修掉的两处小问题：`blocks_left` 不再用 `Count()-2` 猜；`Extents3d` 是结构体，
去掉永真/永假的 null 判断。

> 回归脚本已入库（`tools/`）。2026-10-22 在废弃实例（port 12618）上复跑：
> `python tools/test_doctools.py --port 12618 --dir _tmp/doctools-run-verify` → **25/25 通过**。
> 注意这次跑的是旧构建（该实例未加载带令牌的版本）；带令牌的通道在离线台
> （Harness `--token`）上验证过 401/200 两条分支。
