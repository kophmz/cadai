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
| `routing_bench.py` | 改 `tools.json` 后测"模型选错工具"有没有变多 | 不碰图纸（只调 LLM） |

### 改完 tools.json 描述，先跑路由回归

工具描述是模型唯一的说明书，删短会省 token、但也可能让它分不清相邻工具。
改完用这个量化，别凭感觉：

```bash
python tools/routing_bench.py run                        # 工作区 vs HEAD
python tools/routing_bench.py run --baseline 954ae63     # 对比更早的版本
python tools/routing_bench.py run --rounds 6             # 样本少就加轮次
python tools/routing_bench.py run --no-skills            # 测 skill 模板有没有用（去掉目录段）
python tools/routing_bench.py report _tmp/routing/<时间戳>/result.json
```

做法：60 条真实话术，每条允许模型最多 6 跳工具调用（mock 结果回填让它继续），
调到期望工具即算命中。system prompt 从 `Prompts.cs` 抽字面量复刻、user 消息补 `[当前图纸]` 快照，
**两边只差 schema**。

system prompt 里的 skill 段只放 `name —— when` 目录（与线上 `SkillStore.CatalogText()` 一致），
不是全文——塞全文会测出线上不存在的效果。`load_skill` 的 mock 回真实正文，否则模型调了也拿不到步骤，
测出来的"skill 没用"是假的。

判读只看一件事：*被改动的工具* 和 *没被改动的对照组*，跌幅是否一致。
两组同幅下跌＝整批漂移（噪声），不是改动造成的。模型同一句话问两次本身就有约 20% 会翻盘，
所以差异小于 5pt 基本说明不了问题，别据此回滚。

> 2026-11-23 实测 P1 压缩（schema 10,252→8,506 token）：A 69.2% / B 68.3%，
> 压缩组 −0.9pt、对照组 −0.8pt，McNemar p=1.000 → 无退化，保留压缩。

> 2026-11-23 实测 skill 模板（`批量修改一次提交` / `坐标标注`，针对 apply_ops 与
> annotate_coordinate 两个 0% 工具）：6 跳 ×4 轮与 12 跳 ×3 轮各跑一遍，
> 含 skill 平均 18.0%、去掉 skill 平均 22.2%（差在噪声内，方向还略偏负）→ **无可测提升**。
> 原因不是模板写得不够细：`Prompts.cs` 4.9 / 4.12 早就把"多步联动一律 apply_ops""轴网交点给
> grid_a/grid_b，不要逐条查交点"写死了，模型照样先逐个查。这类链子失败是"不遵守已有规则"，
> 加信息救不回来。注意绝对命中率不能当"选错率"对外讲：模型很多次是查到一半**停下来问用户**
> （遵守 4/4.5 先说明再动手），被判定记成"选错"。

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
