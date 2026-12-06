# 多协议与模型清单

## 一句话

内部消息永远保持 OpenAI 形状，`LlmProtocol` 负责按供应商协议双向翻译；选中供应商后自动向厂商 `/models` 拉真实模型清单，拉不到才手填。

## 支持的协议

| 协议 | 地址拼法 | 鉴权头 | 状态 |
| --- | --- | --- | --- |
| `openai` | base + `/chat/completions` | `Authorization: Bearer` | 全量工具调用 |
| `anthropic` | base + `/v1/messages` | `x-api-key` + `anthropic-version: 2023-06-01` | 全量工具调用 |
| `gemini` | base + `/v1beta/models/{模型}:generateContent` | `x-goog-api-key` | 全量工具调用 |

协议怎么定：供应商条目里写的 `protocol` > 内置模板 > 按端点猜（`api.anthropic.com` → anthropic，`generativelanguage.googleapis.com` → gemini，其余 openai）。

## 翻译要点

- **tool_calls**：OpenAI 是 `tool_calls[{id,function:{name,arguments}}]`；Anthropic 拆成 `tool_use` 内容块；Gemini 是 `functionCall{name,args}`，而 Gemini 不回 id，所以 id 编成 `g0#工具名`，回传时靠 `#` 后面那段反解工具名。
- **工具结果**：OpenAI 是独立 `role:"tool"` 消息；Anthropic 要聚成一条 user 的 `tool_result` 数组；Gemini 要 `functionResponse` part。
- **system**：Anthropic 是顶层 `system` 字段（不在 messages 里）；Gemini 是 `systemInstruction`；OpenAI 是 `role:"system"`。
- **相邻同角色合并**：Anthropic 要求 user/assistant 交替，连续同角色会被合并成一条。
- **图片**：`data:` URL 拆成 base64，Anthropic 走 `image/source`，Gemini 走 `inlineData`。

## 模型清单

- 选中供应商 → 前端 `POST /api/models` → 后端 `ConnectionTester.ListModelsAsync(protocol, endpoint, key, timeout)`。
- OpenAI/Anthropic 解析 `data[].id`；Gemini 解析 `models[].name`（去 `models/` 前缀，并按 `supportedGenerationMethods` 过滤 generateContent，embedding / aqa 之类不列）。
- **Gemini 的端点三种填法都认**：裸域名、`…/v1beta`、以及整条模型地址 `…/v1beta/models/gemini-2.5-flash` —— 后两种都会截断/补全成 `…/v1beta/models`，避免拼出 404 的地址。
- 没 Key 不拉（必然 401），有已存 Key 或刚输入 Key 才拉，500ms 防抖。
- 拉不到就退回模板里的候选名，用户可手填。
- **返回给界面的 `url` 一律脱敏**（`key=***`）：Gemini 的 key 是拼在 query 里的，不脱敏会随结果出现在面板和日志里。

真机验证（2026-10，DeepSeek Key）：`GET https://api.deepseek.com/models` → `deepseek-flash`、`deepseek-v4-pro`。
Gemini / Anthropic 的真实拉取未实测（沙箱里访问不了 googleapis），只验证了地址拼接与鉴权头形状。

## 自检

`/api/test` 走同一个 `ModelsUrl`，所以「测试连接」按钮既能验 Key，也能顺带把可用模型列出来（Anthropic 打 `/v1/models`，Gemini 打 `/v1beta/models?key=`）。

## 错误码与 outcome

写工具失败时返回 `code` + `outcome` + `retryable` 三件套，模型据此决定「能不能直接重试」。

| code | 含义 | outcome | retryable |
|---|---|---|---|
| `INVALID_ARGS` | 参数预检失败（工具没执行） | — | — |
| `ARGS_REQUIRED` | 缺必填参数（工具没执行） | — | — |
| `HANDLE_NOT_FOUND` | handle 不存在或已删除 | — | — |
| `BATCH_FAILED` | 批量写失败，整批回滚 | `not_applied` | `true` |
| `TOOL_FAILED_ROLLED_BACK` | 事务内异常，已 Abort | `not_applied` | `true` |
| `DISPATCH_TIMEOUT` | CAD 主线程超时 | `unknown`（已开始执行）/ `not_applied`（没轮到） | `false` / `true` |
| `DOC_TOOL_TIMEOUT` | 文档队列超时 | `unknown` | `false` |
| `DOC_TOOL_FAILED` | 文档工具异常 | — | — |
| `DOC_TOOLS_DISABLED` | 文档工具被配置关闭 | — | — |
| `FILE_NOT_FOUND` | 图纸文件不存在 | — | — |
| `BOUNDARY_NOT_FOUND` | 内点周围没有闭合区域，或边界校验发现开口 | `not_applied` | `true` |
| `BASELINE_OTHER_FILE` | 已废弃：跨图 diff 现在走签名级对比，不再拒绝 | — | — |

**怎么用**：`outcome=not_applied` 且 `retryable=true` 可以直接重发；`unknown` 必须先用 `check_drawing` / `get_drawing_info` 确认现状，不要盲目重试。

`outcome` 不给默认值：读工具成功不写这个字段（避免噪音），超时按「是否已开始执行」区分 `unknown` 与 `not_applied`（依据 `CadDispatcher.Item.Started`）。
