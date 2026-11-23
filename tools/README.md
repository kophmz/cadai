# tools/ —— 主代理侧的 CadAI 客户端与验证脚本

这批脚本是**主代理（DSH / WorkBuddy）**这一侧的工具，不是插件运行时依赖。
插件在 CAD 里跑，这些脚本在外面驱动它。

## 先拿端口和令牌

插件每次启动都会写 `%APPDATA%\CadAI\runtime.json`：

```json
{
  "port": 12618,
  "token": "6f3a…",
  "url": "http://127.0.0.1:12618/chat.html",
  "pid": 38380,
  "version": "0.1.0"
}
```

- 端口每次启动都可能变 —— **不要写死**，让脚本自己读。
- 令牌用于 `/api/tool`、`/api/tools`。`cadai.py` 已经自动读取：
  `CADAI_TOKEN` 环境变量 > `runtime.json`。手写 curl 时自己加 `X-CadAI-Token` 头。
- 固定令牌：配置里填 `api_token`，或启动 CAD 前设 `CADAI_TOKEN`。

## 常用

```bash
python tools/cadai.py ports                    # 列出实例（端口/PID/当前图纸）
python tools/cadai.py ctx                      # 当前图纸一句话摘要（最轻）
python tools/cadai.py tools --names            # 25 个工具的名字
python tools/cadai.py tool get_drawing_info    # 直接调工具，不走子模型
python tools/cadai.py tool find_entities --args-file q.json
python tools/cadai.py ask --prompt-file task.txt   # 交给子代理跑一整轮
```

编排层（返回 dict，不解析自然语言）：

```python
from cadai_orch import CadAI
cad = CadAI()                  # 自动找实例（优先 runtime.json）
info = cad.info()["data"]
hits = cad.find(layer="植被")["data"]
```

## 验证 / 批处理

| 脚本 | 用途 | 是否动图 |
|---|---|---|
| `test_doctools.py` | 图纸级工具 25 项回归（建/存/关/开/批量） | **会真建图、真存盘、会关当前图** |
| `stress_openclose.py` | 只循环开图关图，分离崩溃来源 | 会开关图 |
| `demo_roundtrip.py` | 主代理→子代理最小闭环 | 会画 |
| `delegate_batch.py` | 把批量活交给子代理，自己只汇总 | 会画 |
| `delegate_report.py` | 对账：子代理报的结果 vs 独立基线 | 只读 |
| `cadbatch.py` | accoreconsole 无头批处理，一张图一个进程 | 只读导出 |
| `audit_report.py` | 读 `*.cadai.json` 出体检报告 | 纯离线 |
| `cadfix.py` | 无头批量修复（只在副本上动） | 改副本 |

跑回归务必用**废弃实例**：

```bash
python tools/test_doctools.py --port <port> --dir _tmp/doctools-run
```

`test_doctools.py` 的第 6 步会 `discard=true` 关掉**当前活动图**，别在有未保存工作的实例上跑。

## 相关的服务端开关

| 变量 | 作用 |
|---|---|
| `CADAI_TOKEN` | 固定工具通道令牌（优先级最高） |
| `CADAI_DOC_TOOLS=0` | 关掉图纸级工具（止血开关） |
| `CADAI_DOC_STRICT=1` + `CADAI_DOC_DIRS="D:\项目;E:\图纸"` | 图纸级工具只允许操作白名单目录 |
| `CADAI_EXPORT_DIR` | `CADAI_EXPORT` 的输出目录（默认与图纸同目录） |
