using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// 一次会话：持有历史、跑工具调用循环、把过程以事件流推给前端。
    /// 关键点：模型返回的 assistant 消息必须原样带回下一轮（含 tool_calls），
    /// 否则工具结果对不上 id，接口会直接报错。
    /// </summary>
    public sealed class ChatSession : IDisposable
    {
        private readonly AppConfig _cfg;
        private readonly IToolHost _host;
        private readonly List<JObject> _history = new List<JObject>();
        private readonly object _lock = new object();
        private const int MaxToolResultChars = 8000;

        /// <summary>同一个只读调用用完全相同的参数第几次开始提醒。写工具不适用——
        /// "再画一条"、"再删一个"都是合理的重复。</summary>
        private const int RepeatWarnAt = 3;

        /// <summary>同一个只读调用第几次直接中止。到这一步基本可以判定任务跑偏了。</summary>
        private const int RepeatStopAt = 5;

        /// <summary>连续多少轮"没有拿到新信息"时提醒模型停止收集。</summary>
        private const int StallNudgeAt = 3;

        /// <summary>连续多少轮没有进展就收手。取 6 是因为预算只有 12 轮，
        /// 再往上留不出"改变策略"的余地。</summary>
        private const int StallAbortAt = 6;

        /// <summary>单轮最多回传几张图，避免一次把上下文撑爆。</summary>
        private const int MaxImagesPerRound = 3;

        /// <summary>单张 data URL 的字符上限（约 3MB 二进制）。超出的由工具侧先压缩。</summary>
        private const int MaxImageChars = 4000000;

        // 主模型 / 视觉模型各缓存一个客户端。配置改了（签名变了）就重建，
        // 这样面板里保存设置后立刻生效，不用重启 CAD。
        private readonly object _clientLock = new object();
        private LlmClient _chatClient;
        private LlmClient _visionClient;
        private string _chatSig;
        private string _visionSig;

        public ChatSession(AppConfig cfg, IToolHost host)
        {
            _cfg = cfg;
            _host = host;
        }

        public JArray History
        {
            get
            {
                lock (_lock)
                {
                    var arr = new JArray();
                    foreach (var m in _history) arr.Add(m.DeepClone());
                    return arr;
                }
            }
        }

        public void ClearHistory()
        {
            lock (_lock) _history.Clear();
        }

        // ------------------------------------------------------------------
        // 端点选择：主模型跑文本与工具，视觉模型只负责"看图"
        // ------------------------------------------------------------------

        private static string Signature(LlmEndpoint ep)
        {
            return string.Join("\u0001", new[]
            {
                ep.Endpoint ?? "", ep.ApiKey ?? "", ep.Model ?? "",
                ep.MaxTokens.ToString(), ep.Temperature.ToString("R"),
                ep.TimeoutSec.ToString(), ep.ExtraBody ?? ""
            });
        }

        /// <summary>
        /// 取（或重建）某个槽位的客户端。配置在面板里改过之后签名会变，
        /// 这里自然换新客户端，不需要重启 CAD。
        /// </summary>
        private LlmClient ClientFor(LlmEndpoint ep, bool visionSlot)
        {
            var sig = Signature(ep);
            lock (_clientLock)
            {
                if (visionSlot)
                {
                    if (_visionClient != null && _visionSig == sig) return _visionClient;
                    if (_visionClient != null) { try { _visionClient.Dispose(); } catch { } }
                    _visionClient = new LlmClient(ep);
                    _visionSig = sig;
                    return _visionClient;
                }

                if (_chatClient != null && _chatSig == sig) return _chatClient;
                if (_chatClient != null) { try { _chatClient.Dispose(); } catch { } }
                _chatClient = new LlmClient(ep);
                _chatSig = sig;
                return _chatClient;
            }
        }

        public void Dispose()
        {
            lock (_clientLock)
            {
                try { if (_chatClient != null) _chatClient.Dispose(); } catch { }
                try { if (_visionClient != null) _visionClient.Dispose(); } catch { }
                _chatClient = null;
                _visionClient = null;
            }
        }

        public Task RunAsync(string userText, Action<string> emit, CancellationToken ct)
        {
            return RunAsync(userText, null, null, emit, ct);
        }

        public Task RunAsync(string userText, IList<string> images, Action<string> emit, CancellationToken ct)
        {
            return RunAsync(userText, images, null, emit, ct);
        }

        /// <summary>
        /// images：用户拖进来的图片（data URL），走 user 消息的 image_url 部分。
        /// displayText：写入历史/回放时用的简短版本。附件全文只在本轮发给模型，
        /// 不写进历史，否则每次回放都把整份文件再显示、再发送一遍。
        /// </summary>
        public async Task RunAsync(string userText, IList<string> images, string displayText,
            Action<string> emit, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(userText) && (images == null || images.Count == 0))
            {
                Emit(emit, "error", new JObject { ["message"] = "消息为空" });
                return;
            }

            var messages = new List<JObject>();
            messages.Add(new JObject { ["role"] = "system", ["content"] = BuildSystemPrompt() });

            /* 历史裁剪：按字节算，不到阈值一条不裁；超了才把最旧的一段折成一条摘要。
             *
             * 旧做法是"只带最近 24 条"——24 条 ≈ 12 轮，第 13 轮开始最早的对话凭空消失，
             * 用户说"按刚才说的那批图号改"时模型就不知道"刚才"是哪批了。而且条数和内容
             * 长短无关：三条各 5000 字的需求，和三条"嗯"占一样多的名额。 */
            HistoryTrim.Result history;
            lock (_lock) history = HistoryTrim.Trim(_history);
            if (history.Trimmed)
            {
                Emit(emit, "status", new JObject
                {
                    ["text"] = "历史较长，已把最早的 " + history.FoldedTurns + " 条压缩成摘要"
                });
            }
            messages.AddRange(history.Messages);

            // 图纸上下文必须放在 user 消息里，不能塞进 system：
            // DeepSeek 的上下文缓存按「前缀」命中，system 里只要有一处变化（文件名、图层数、选择集），
            // 整个缓存直接失效（实测 hit 从 2176 掉到 0）。放到 user 末尾后，前缀稳定，实测恒命中。
            var ctx = "";
            try { ctx = _host.ContextBrief(); } catch { }

            var requestText = string.IsNullOrWhiteSpace(ctx)
                ? userText
                : "[当前图纸] " + ctx + "\n\n" + userText;

            var userMsg = new JObject { ["role"] = "user", ["content"] = requestText };

            if (images != null && images.Count > 0)
            {
                var parts = new JArray();
                parts.Add(new JObject { ["type"] = "text", ["text"] = requestText });

                int used = 0;
                foreach (var url in images)
                {
                    if (string.IsNullOrEmpty(url)) continue;
                    if (!url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (url.Length > MaxImageChars) continue;
                    if (used >= MaxImagesPerRound) break;

                    parts.Add(new JObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JObject { ["url"] = url }
                    });
                    used++;
                }

                if (used > 0) userMsg["content"] = parts;
            }

            messages.Add(userMsg);

            // 一旦本轮消息里出现图片，后续每一轮都必须走同一个视觉目标：
            // 换成只吃文本的模型会把 image_url 直接判 400。
            var useVision = userMsg["content"] is JArray;

            var rounds = Math.Max(1, _cfg.max_tool_rounds);
            var finalText = "";
            var visionAnnounced = false;

            // 本轮的工具轨迹。界面收尾时按它校正步骤行——SSE 事件偶尔丢一条
            // （面板刚打开、写入失败）时，这份全量事实能把界面补齐。
            var trace = new List<JObject>();

            // 用量全程累加。只在供应商真的给了数字时才非空：
            // null 是"不知道"，0 是"说了、就是 0"，界面靠这个决定显不显示。
            long? promptTokens = null;
            long? completionTokens = null;
            long? cacheHitTokens = null;
            long? cacheMissTokens = null;

            /* 这一轮真的改过图没有（预演、缺 confirm、失败都不算）。
             * 它是三条判断的共同依据：收尾的 unchecked_changes、空口承诺纠正、
             * 以及"改完必须自检"这条铁律的代码兜底。 */
            var mutationCount = 0;
            var checkedAfterChange = false;

            /* 只读工具的重复调用计数，key = 工具名 + 参数原文。
             * 只统计只读：写工具同参数调两次效果不同（"再画一条"是合理的），
             * 而只读工具参数一样、结果必然一样，重调纯属烧预算。 */
            var repeats = new Dictionary<string, int>(StringComparer.Ordinal);

            /* 写工具的重复调用计数：只用来提醒一次，不中止（T20）。 */
            var writeRepeats = new Dictionary<string, int>(StringComparer.Ordinal);

            /* 无进展检测：判据是"这一轮有没有拿到新信息"，不是"参数是否相同"。
             * 模型每步换一个小参数（换个图层、换 offset、换个说法再搜一次）时，
             * 只认参数的计数器永远停在 1，一路读到预算耗尽。 */
            var readSignatures = new HashSet<string>(StringComparer.Ordinal);
            var stallRounds = 0;

            // 纠正只做一次：判据是文本规则，难免有误判；不设上限会变成死循环，
            // 设成 0 又等于完全不管"嘴上说改了、实际没动"。
            var claimCorrected = false;
            var emptyRetried = false;
            var completed = false;
            var aborted = false;

            // 声称改了但零写入，且已经没机会再纠正 → 收尾时留痕，别让它悄悄过去
            var unverifiedClaim = false;

            // 收尾那一轮要复用上一轮的端点：用完预算后再问一次时，视觉分流不能变。
            var lastEp = _cfg.ChatEndpoint();
            var lastVisionSlot = false;

            try
            {
                for (int round = 0; round < rounds; round++)
                {
                    ct.ThrowIfCancellationRequested();

                    Emit(emit, "status", new JObject
                    {
                        ["text"] = round == 0 ? "正在思考…" : "正在继续处理…"
                    });

                    // ---- 选择这一轮用哪个端点 ----
                    // 默认不分离：主模型能吃图就直接走它。
                    // 只有主模型看不了图、且确实配了另一个视觉目标时才分流。
                    var chatEp = _cfg.ChatEndpoint();
                    var ep = chatEp;
                    var visionSlot = false;

                    if (useVision && _cfg.VisionConfigured && !_cfg.ChatCanSeeImages)
                    {
                        var visEp = _cfg.VisionEndpoint();
                        if (!chatEp.SameTargetAs(visEp))
                        {
                            var problem = _cfg.VisionProblem();
                            if (problem != null)
                            {
                                Emit(emit, "error", new JObject { ["message"] = "视觉链路不可用：" + problem });
                                return;
                            }
                            ep = visEp;
                            visionSlot = true;

                            if (!visionAnnounced)
                            {
                                visionAnnounced = true;
                                Emit(emit, "status", new JObject
                                {
                                    ["text"] = "当前模型不支持看图，改用 " + visEp.Describe() + "…"
                                });
                            }
                        }
                        else if (!visionAnnounced)
                        {
                            // 没配兜底就只能直发。不拦：vision 只是用户打的标记，可能是旧的，
                            // 让服务端自己判更靠谱；但要让用户知道这是"没兜底"的路径。
                            visionAnnounced = true;
                            Emit(emit, "status", new JObject
                            {
                                ["text"] = "当前模型未标记视觉能力，也没有视觉兜底：直接发送图片…"
                            });
                        }
                    }

                    lastEp = ep;
                    lastVisionSlot = visionSlot;

                    JObject msg;
                    try
                    {
                        msg = await ClientFor(ep, visionSlot).CompleteAsync(messages, true, ct).ConfigureAwait(false);
                    }
                    catch (LlmException ex)
                    {
                        Emit(emit, "error", new JObject { ["message"] = ex.Message });
                        return;
                    }

                    var finish = (msg["_finish_reason"] ?? "").ToString();
                    var content = msg["content"] == null || msg["content"].Type == JTokenType.Null
                        ? ""
                        : msg["content"].ToString();

                    // 用量按轮累加：多步任务的"这条回复花了多少"必须是全部轮次之和，
                    // 只报最后一轮会把最贵的那几步漏掉。
                    var usage = msg["_usage"] as JObject;
                    if (usage != null)
                    {
                        Accumulate(ref promptTokens, usage["prompt"]);
                        Accumulate(ref completionTokens, usage["completion"]);
                        Accumulate(ref cacheHitTokens, usage["cache_hit"]);
                        Accumulate(ref cacheMissTokens, usage["cache_miss"]);
                    }

                    var toolCalls = msg["tool_calls"] as JArray;

                    if (!string.IsNullOrEmpty(content))
                    {
                        finalText += content;
                        Emit(emit, "delta", new JObject { ["text"] = content });
                    }

                    if (toolCalls == null || toolCalls.Count == 0)
                    {
                        /* 空答复先重试一次。直接收尾会留下一条没有内容的气泡，
                         * 下一轮又把它当上下文，越聊越糊。只重试一次、预算用完不重试——
                         * 不设上限会变成死循环。 */
                        if (string.IsNullOrEmpty(content))
                        {
                            if (!emptyRetried && round < rounds - 1)
                            {
                                emptyRetried = true;
                                Emit(emit, "status", new JObject { ["text"] = "模型返回空内容，重试一次…" });
                                messages.Add(new JObject
                                {
                                    ["role"] = "user",
                                    ["content"] = "你上一条回复没有任何内容。请重新作答，直接给出要说的正文或要调用的工具，不要再留空。"
                                });
                                continue;
                            }

                            var hint = finish == "length"
                                ? "模型把 max_tokens 全用在思维链上了，正文为空。请到设置里把 max_tokens 调到 16384 以上再试。"
                                : "模型没有返回内容（finish_reason=" + finish + "）。";
                            Emit(emit, "error", new JObject { ["message"] = hint });
                            return;
                        }

                        /* 嘴上说改了、实际一次没写 —— 最伤信任的一种错。用户会以为图已经改好，
                         * 可能直接拿去出图。只纠一次，且给一条合法出口（"这次没改"也是答案），
                         * 否则会把解释型答复逼成乱调工具。 */
                        var claimed = ClaimDetector.SaysItChanged(content);
                        if (claimed && mutationCount == 0 && !claimCorrected && round < rounds - 1)
                        {
                            claimCorrected = true;
                            finalText = "";     // 那句没兑现的话不能留在最终答复里

                            // 刚才那段文字已经通过 delta 流到界面上了，得让前端把气泡清掉，
                            // 否则用户会看到"已改好"和随后的正确答复叠在一起。
                            Emit(emit, "reset", new JObject());
                            Emit(emit, "status", new JObject { ["text"] = "答复说改了图，但本轮零写入，要求重做…" });

                            messages.Add(Sanitize(msg));
                            messages.Add(new JObject
                            {
                                ["role"] = "user",
                                ["content"] = "你刚才的答复说改动已经完成，但这一轮没有任何写操作真正落盘"
                                    + "（dry_run 的预演、缺 confirm 的预览、执行失败都不算）。现在二选一：\n"
                                    + "① 如果真的还没做，现在做——直接提交（该带 confirm 的带上），再跑 check_drawing；\n"
                                    + "② 如果你本来就只是回答或解释、不打算改图，就直接明说「这次没有改动」，"
                                    + "不要用「已完成」「已改好」这类说法。"
                            });
                            continue;
                        }

                        completed = true;
                        if (claimed && mutationCount == 0) unverifiedClaim = true;
                        break;
                    }

                    messages.Add(Sanitize(msg));

                    // 工具可以附带图片（约定 JSON 里有 "_images": ["data:image/...;base64,..."]）。
                    // 图片不能放进 tool 消息（协议只允许字符串），先抽出来，本轮工具跑完后再
                    // 作为一条 user 多模态消息补进去。
                    var roundImages = new List<JObject>();

                    // 这一轮有没有真改过图 / 是不是全在读重复的东西。轮末结算用。
                    var mutatedThisRound = false;
                    var redundantThisRound = false;
                    aborted = false;

                    // 用 for 而不是 foreach：中断时要能补齐"剩下没执行的那些调用"的占位结果，
                    // 否则 tool_calls 与 tool 结果配不上对，下一轮（含收尾问话）直接 400。
                    for (var ci = 0; ci < toolCalls.Count; ci++)
                    {
                        var tc = toolCalls[ci];
                        ct.ThrowIfCancellationRequested();

                        var id = (tc["id"] ?? "").ToString();
                        var fn = tc["function"] as JObject;
                        var name = fn == null ? "" : (fn["name"] ?? "").ToString();
                        var rawArgs = fn == null || fn["arguments"] == null ? "" : fn["arguments"].ToString();

                        /* 参数体检。坏 JSON（多半是被 max_tokens 截断）和缺必填字段在这里就拦，
                         * 能无损转的（数字带引号、数组写成字符串）当场转掉。
                         * 旧实现解析失败直接换成空对象，工具只会回一句"缺 handle"——
                         * 模型看不出是被截断，于是原样再发一遍，白烧一轮。 */
                        var verdict = ToolArgumentCheck.Inspect(name, rawArgs);

                        // 步骤行在这里产生：先推一条 running（界面沙漏转起来），
                        // 执行完用**同一个 index** 推终态（图标换勾/叉）。
                        // 标题与参数摘要都从 StepTitles 出，界面不自己拼词——
                        // 一旦页面也认工具名，新增一个工具就会漏改一处。
                        var desc = StepTitles.Describe(name, verdict.Args);
                        var stepIndex = trace.Count;

                        Emit(emit, "tool", new JObject
                        {
                            ["index"] = stepIndex,
                            ["name"] = name,
                            ["title"] = desc.Title,
                            ["summary"] = desc.Args,
                            ["status"] = "running",
                            ["args"] = verdict.Args
                        });

                        string result;
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        if (!verdict.Ok)
                        {
                            // 走同一套错误协议，界面上就是一条"失败 + 建议"，模型下一轮能照着改
                            result = new JObject
                            {
                                ["error"] = verdict.Problem,
                                ["code"] = "INVALID_ARGS",
                                ["suggestion"] = verdict.Suggestion,
                                ["detail"] = verdict.Detail
                            }.ToString(Formatting.None);
                        }
                        else
                        {
                            try
                            {
                                result = _host.Invoke(name, verdict.Args);
                            }
                            catch (Exception ex)
                            {
                                result = new JObject { ["error"] = ex.Message }.ToString(Formatting.None);
                            }
                        }
                        sw.Stop();

                        if (result == null) result = "{}";
                        result = ExtractImages(result, roundImages);

                        var ok = !StepTitles.Failed(result);

                        // 展开看的那份（人话 + JSON）。必须在截断前算：
                        // 截断后的 JSON 是坏的，解析不出来就只剩一串难看的原文。
                        var output = StepTitles.Output(result, StepTitles.MaxOutputChars);

                        /* 发给模型的那份要压到上限以内，但**必须保持 JSON 合法**。
                         *
                         * 旧写法是 Substring(0, 8000) 加一句"…(已截断)"——read_file 读满
                         * 6 万字符时，模型收到的是一段从中间断开的残文，解析不了；而它自己的
                         * truncated 字段还写着 false，跟实际自相矛盾。现在按结构砍：
                         * 先砍最长的字符串、再砍最长的数组，其余字段原样，补 _truncated 标记。 */
                        result = ToolResult.Fit(result, MaxToolResultChars);

                        var step = new JObject
                        {
                            ["index"] = stepIndex,
                            ["name"] = name,
                            ["title"] = desc.Title,
                            ["summary"] = desc.Args,
                            ["ok"] = ok,
                            ["status"] = ok ? "done" : "error",
                            ["ms"] = sw.ElapsedMilliseconds,
                            ["preview"] = Preview(result),
                            ["output"] = output
                        };
                        trace.Add(step);

                        // preview / ms / ok / name 是旧字段，离线验证台和 tools/cadai.py
                        // 都在读；新增的 index / title / summary / output 只是追加，不破坏它们。
                        Emit(emit, "tool_result", (JObject)step.DeepClone());

                        messages.Add(new JObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = id,
                            ["content"] = result
                        });

                        // ---- 改写判定：只有这几件事决定"这轮改过图没有" ----
                        if (ok)
                        {
                            if (ToolFacts.DidMutate(name, verdict.Args, ok))
                            {
                                mutationCount++;
                                mutatedThisRound = true;

                                // 改完必须重新自检：上一次的 check 结果对现在的图不作数
                                checkedAfterChange = false;
                            }
                            else if (string.Equals(name, "check_drawing", StringComparison.Ordinal))
                            {
                                checkedAfterChange = true;
                            }
                        }

                        // ---- 只读重复 / 无进展 ----
                        if (!ToolFacts.IsMutating(name))
                        {
                            var repeatKey = name + "|" + rawArgs;
                            int times;
                            repeats.TryGetValue(repeatKey, out times);
                            times++;
                            repeats[repeatKey] = times;

                            if (times >= RepeatStopAt)
                            {
                                Emit(emit, "error", new JObject
                                {
                                    ["message"] = name + " 用完全相同的参数调了 " + times
                                        + " 次，再调结果也一样。换参数（换图层 / 换范围 / 换说法），"
                                        + "或者直接用已经拿到的结果回答。"
                                });
                                aborted = true;

                                // 补齐还没执行的调用，保证 tool_calls 与 tool 结果成对
                                for (var rest = ci + 1; rest < toolCalls.Count; rest++)
                                {
                                    messages.Add(new JObject
                                    {
                                        ["role"] = "tool",
                                        ["tool_call_id"] = (toolCalls[rest]["id"] ?? "").ToString(),
                                        ["content"] = "{\"error\":\"本轮已中止，该调用未执行\"}"
                                    });
                                }
                                break;
                            }

                            // 提醒一次就够：说得越多，模型越容易把它当成失败而不是提醒
                            if (times == RepeatWarnAt)
                            {
                                messages.Add(new JObject
                                {
                                    ["role"] = "user",
                                    ["content"] = "你已经用完全相同的参数调过 " + name + " " + times
                                        + " 次了，返回的结果一模一样。换参数，或者直接用上面已经拿到的数据继续做。"
                                });
                            }

                            // 判据是**输出内容**不是参数：换了参数却读到同一份东西，也算白读
                            if (!readSignatures.Add(ToolFacts.ContentSignature(result)))
                                redundantThisRound = true;
                        }
                        else
                        {
                            /* 写工具的重复调用：**只提醒、不中止**。
                             *
                             * 「再画一条」「再删一个」是完全合理的重复，不能像只读那样 5 次就掐断；
                             * 但"完全相同的参数再写一遍"多半是模型没意识到上一次已经成功了
                             * （超时、断线重连之后最容易发生），提醒一次比让它静默画两遍划算。
                             */
                            var wkey = name + "|" + rawArgs;
                            int wtimes;
                            writeRepeats.TryGetValue(wkey, out wtimes);
                            wtimes++;
                            writeRepeats[wkey] = wtimes;

                            if (wtimes == 2)
                            {
                                messages.Add(new JObject
                                {
                                    ["role"] = "user",
                                    ["content"] = "你刚刚已经用完全相同的参数调过一次 " + name
                                        + "。如果目的相同，先用 get_drawing_info 或 check_drawing 确认现状，别重复写；"
                                        + "如果确实要做第二遍（比如再画一条同样的线），继续就行。"
                                });
                            }

                            if (ok)
                            {
                                // 真写过东西就是进展，之前的冗余记录一笔勾销。
                                // 不清的话，"改一处 → 看一眼 → 再改"这种正常节奏会被误判成原地打转。
                                readSignatures.Clear();
                            }
                        }
                    }

                    if (aborted) break;

                    if (roundImages.Count > 0)
                    {
                        var parts = new JArray();
                        parts.Add(new JObject
                        {
                            ["type"] = "text",
                            ["text"] = "以下是工具读取到的图片（共 " + roundImages.Count + " 张），请结合图片内容回答。"
                        });
                        foreach (var img in roundImages) parts.Add(img);

                        messages.Add(new JObject { ["role"] = "user", ["content"] = parts });
                        Emit(emit, "image", new JObject { ["count"] = roundImages.Count });

                        // 从这里开始上下文里就有图了，后面几轮也必须留在视觉目标上
                        useVision = true;
                    }

                    /* 轮末结算：这一轮到底有没有往前走。
                     *
                     * 判据不是"参数是否相同"而是"有没有拿到新信息"——模型每步换一个小参数
                     * （换个图层、换 offset、换个说法再搜一次）时，只认参数的计数器永远停在 1，
                     * 一路读到预算耗尽，用户看到的是"一直在读、什么都没做"。 */
                    if (mutatedThisRound)
                    {
                        stallRounds = 0;
                    }
                    else if (redundantThisRound)
                    {
                        stallRounds++;

                        if (stallRounds == StallNudgeAt)
                        {
                            messages.Add(new JObject
                            {
                                ["role"] = "user",
                                ["content"] = "最近 " + stallRounds + " 轮工具调用返回的都是已经读过的内容，没有往前走。"
                                    + "停止收集：用手上已有的数据直接把活干完（该写就写），"
                                    + "或者明确告诉我到底缺哪一块数据、为什么拿不到。"
                            });
                        }

                        if (stallRounds >= StallAbortAt)
                        {
                            Emit(emit, "error", new JObject
                            {
                                ["message"] = "连续 " + stallRounds + " 轮工具调用都在读已经读过的内容，图纸一点没动。"
                                    + "把任务拆小一点（一次只处理一类对象），或者先告诉我具体要改哪一块。"
                            });
                            aborted = true;
                        }
                    }
                    else
                    {
                        stallRounds = 0;
                    }

                    if (aborted) break;
                }

                /* 预算用完 ≠ 完成。旧实现到这里直接收尾（正文为空），用户看到的是空白气泡，
                 * 分不清"没做完"和"插件坏了"。现在再问一次——这次**不给工具**，
                 * 让它老实说清做到哪一步、还差什么。
                 *
                 * 中止（重复调用 / 无进展）时不问：已经给过明确错误，再把模型叫起来
                 * 只会继续烧 token，而且它拿不到工具也做不了任何补救。 */
                if (!completed && !aborted)
                {
                    Emit(emit, "status", new JObject { ["text"] = "工具预算用尽，让模型交代进度…" });

                    messages.Add(new JObject
                    {
                        ["role"] = "user",
                        ["content"] = "已经用完工具调用预算，这一轮不能再调用任何工具。"
                            + "用两三句话说清：做到哪一步、还差哪些没做、当前图纸是什么状态（没改就是没改）。"
                            + "不要问「需要我继续吗」——要么直接给出基于现有信息能给的结论，要么明确指出还缺什么。"
                    });

                    try
                    {
                        var farewell = await ClientFor(lastEp, lastVisionSlot)
                            .CompleteAsync(messages, false, ct).ConfigureAwait(false);

                        var usage = farewell["_usage"] as JObject;
                        if (usage != null)
                        {
                            Accumulate(ref promptTokens, usage["prompt"]);
                            Accumulate(ref completionTokens, usage["completion"]);
                            Accumulate(ref cacheHitTokens, usage["cache_hit"]);
                            Accumulate(ref cacheMissTokens, usage["cache_miss"]);
                        }

                        var text = farewell["content"] == null || farewell["content"].Type == JTokenType.Null
                            ? ""
                            : farewell["content"].ToString();

                        if (!string.IsNullOrEmpty(text))
                        {
                            finalText += text;
                            Emit(emit, "delta", new JObject { ["text"] = text });
                        }
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        // 收尾问话失败不影响已经拿到的结果，别把它变成一次整体失败
                        Emit(emit, "status", new JObject { ["text"] = "收尾问话失败：" + ex.Message });
                    }
                }

                lock (_lock)
                {
                    _history.Add(new JObject
                    {
                        ["role"] = "user",
                        ["content"] = string.IsNullOrEmpty(displayText) ? userText : displayText
                    });
                    if (!string.IsNullOrEmpty(finalText))
                        _history.Add(new JObject { ["role"] = "assistant", ["content"] = finalText });
                }

                // 轮次预算用完 ≠ 任务完成。收到收尾问话后仍然没内容时，替模型把它说清楚。
                var outOfSteps = string.IsNullOrEmpty(finalText);
                if (outOfSteps)
                {
                    Emit(emit, "status", new JObject
                    {
                        ["text"] = "已用完 " + rounds + " 轮工具调用预算，模型没有给出结论"
                    });
                }

                /* 收尾留痕。这些不是错误，是**用户该知道但模型不会主动说**的事：
                 *   unchecked_changes —— 改过图但没跑 check_drawing，"改完了"是它自己说的；
                 *   unverified_claim  —— 答复说改了，这一轮其实零写入；
                 *   out_of_steps      —— 预算用完，那条结论不是"任务完成"。
                 * 界面按它挂黄条，别让这三种情况悄悄过去。 */
                var warnings = new JArray();
                if (mutationCount > 0 && !checkedAfterChange) warnings.Add("unchecked_changes");
                if (unverifiedClaim) warnings.Add("unverified_claim");
                if (outOfSteps) warnings.Add("out_of_steps");

                var traceArr = new JArray();
                foreach (var step in trace) traceArr.Add(step.DeepClone());

                Emit(emit, "done", new JObject
                {
                    ["text"] = finalText,
                    ["trace"] = traceArr,
                    ["out_of_steps"] = outOfSteps,
                    ["tool_calls"] = trace.Count,
                    ["mutations"] = mutationCount,
                    ["warnings"] = warnings,
                    // 供应商一次都没给 usage 就整份是 null，界面据此不显示用量标签；
                    // 给了就照实报（哪怕 0），0 和"不知道"在排查缓存问题时差别很大。
                    ["usage"] = new JObject
                    {
                        ["prompt"] = Num(promptTokens),
                        ["completion"] = Num(completionTokens),
                        ["cache_hit"] = Num(cacheHitTokens),
                        ["cache_miss"] = Num(cacheMissTokens)
                    }
                });
            }
            catch (OperationCanceledException)
            {
                Emit(emit, "error", new JObject { ["message"] = "已取消" });
            }
            catch (Exception ex)
            {
                Emit(emit, "error", new JObject { ["message"] = "内部错误：" + ex.Message });
            }
        }

        /// <summary>
        /// 从工具返回的 JSON 里抽出 "_images" 并从原字符串删除，
        /// 避免几 MB 的 base64 进入 tool 消息。解析失败或没有该字段时原样返回。
        /// </summary>
        private static string ExtractImages(string result, List<JObject> sink)
        {
            if (string.IsNullOrEmpty(result) || result.IndexOf("\"_images\"", StringComparison.Ordinal) < 0)
                return result;

            try
            {
                var o = JObject.Parse(result);
                var arr = o["_images"] as JArray;
                if (arr == null) return result;

                o.Remove("_images");

                foreach (var token in arr)
                {
                    var url = token == null ? null : token.ToString();
                    if (string.IsNullOrEmpty(url)) continue;
                    if (!url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (url.Length > MaxImageChars) continue;
                    if (sink.Count >= MaxImagesPerRound) break;

                    sink.Add(new JObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JObject { ["url"] = url }
                    });
                }

                return o.ToString(Formatting.None);
            }
            catch
            {
                return result;
            }
        }

        /// <summary>
        /// 只保留协议允许的字段。
        ///
        /// reasoning_content 必须原样回传：DeepSeek 思考模式下，带 tool_calls 的 assistant 消息
        /// 如果丢了思维链，下一轮会直接 400（"reasoning_content ... must be passed back"）。
        /// 该字段只有支持思考模式的模型才会返回，其他服务商不会出现，回传也无副作用。
        /// </summary>
        private static JObject Sanitize(JObject msg)
        {
            var o = new JObject();
            o["role"] = msg["role"] ?? "assistant";
            o["content"] = msg["content"] ?? "";
            if (msg["tool_calls"] != null) o["tool_calls"] = msg["tool_calls"].DeepClone();
            if (msg["name"] != null) o["name"] = msg["name"].DeepClone();
            if (msg["reasoning_content"] != null)
                o["reasoning_content"] = msg["reasoning_content"].DeepClone();
            return o;
        }

        /// <summary>
        /// 组装 system prompt。正文在 <see cref="Prompts"/>，这里只负责取动态数据
        /// （长期记忆、skill 目录、用户补充约定）——那三样来自数据根，属于"用户维护的内容"，
        /// 跟规则正文的性质不同，混在一起改起来容易误伤规则。
        /// </summary>
        private string BuildSystemPrompt()
        {
            // skill 目录只放 name + when（渐进披露），全文由模型按需 load_skill 取。
            // 代价与 memory.md 相同：改 skill 文件会让 system 变一次，打断一次前缀缓存。
            if (!_seeded)
            {
                _seeded = true;
                try { SkillStore.EnsureSeed(); } catch { }
            }

            return Prompts.Build(
                MemoryStore.Load(),
                SkillStore.CatalogText(),
                _cfg.system_extra);
        }

        /// <summary>
        /// 把一轮的 usage 累加到本轮合计。
        /// 只有供应商真的给了数字才动 slot——保持 null 可以让界面区分
        /// "这家不给用量"和"用量是 0"。
        /// </summary>
        private static void Accumulate(ref long? slot, JToken value)
        {
            if (value == null || value.Type == JTokenType.Null) return;

            long parsed;
            if (!long.TryParse(value.ToString(), out parsed)) return;

            slot = (slot ?? 0) + parsed;
        }

        /// <summary>long? → JToken。null 要序列化成 JSON 的 null（不是 0）。</summary>
        private static JToken Num(long? value)
        {
            return value == null ? (JToken)JValue.CreateNull() : new JValue(value.Value);
        }

        private static bool _seeded;

        private static string Preview(string result)
        {
            if (string.IsNullOrEmpty(result)) return "";
            var one = result.Replace("\r", " ").Replace("\n", " ");
            return one.Length <= 240 ? one : one.Substring(0, 240) + "…";
        }

        private static void Emit(Action<string> emit, string type, JObject data)
        {
            data["type"] = type;
            emit(data.ToString(Formatting.None));
        }
    }
}
