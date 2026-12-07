# tools/ —— 主代理侧的 CadAI 客户端与验证脚本

这批脚本是**主代理（DSH / WorkBuddy）**这一侧的工具，不是插件运行时依赖。
插件在 CAD 里跑，这些脚本在外面驱动它。

## 先拿端口和令牌

插件每次启动都会写 `<包根>\users\runtime.json`（包根 = `release\CADAI\` 下实际加载的那个包；
`%APPDATA%\CadAI` 是旧位置，**已废弃**，别再往那里找）：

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

### 验收与回归脚本（已移出仓库）

**23 个 `test_*.py` + `regress.py` + `routing_bench.py` 等 30 个验收/评测脚本不在本仓库里** ——
它们是开发期自测工具，放在与本工程平级的 **`CADAI-tests/`** 目录，不随 GitHub 分发。

| 脚本 | 用途 | 是否动图 |
|---|---|---|
| `regress.py` | 一键回归门（7 步 + selftest） | 调度 test 脚本 |
| `routing_bench.py` | 改 `tools.json` 后测"模型选错工具"有没有变多 | 不碰图纸（只调 LLM） |
| `test_*.py` × 23 | 各工具的专项验收 | **20 个会丢当前图，只能在废弃实例跑** |
| `stress_openclose.py` / `bisect_crash.py` | 开关图循环 / 崩溃定位 | 会开关图 |
| `demo_roundtrip.py` / `delegate_*.py` | 主代理→子代理分工验证 | 会画 |

完整登记表（每个脚本验什么、对应 T##、默认 `--dir`、副作用）见 **`CADAI-tests/README.md`**。

## 相关的服务端开关

| 变量 | 作用 |
|---|---|
| `CADAI_TOKEN` | 固定工具通道令牌（优先级最高） |
| `CADAI_DOC_TOOLS=0` | 关掉图纸级工具（止血开关） |
| `CADAI_DOC_STRICT=1` + `CADAI_DOC_DIRS="D:\项目;E:\图纸"` | 图纸级工具只允许操作白名单目录 |
| `CADAI_EXPORT_DIR` | `CADAI_EXPORT` 的输出目录（默认与图纸同目录） |
