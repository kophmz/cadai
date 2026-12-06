using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// 把 ChatSession 暴露成本地 HTTP 接口，并内嵌单页聊天界面。
    /// </summary>
    public sealed class UiServer : IDisposable
    {
        private readonly AppConfig _cfg;
        private readonly ChatSession _session;
        private readonly IToolHost _host;
        private readonly MiniHttpServer _http;
        private readonly object _cfgLock = new object();
        private readonly string _token;
        private readonly string _build;
        private CancellationTokenSource _current;

        public string Url { get { return _http.Url + "chat.html"; } }
        public int Port { get { return _http.Port; } }
        public string Token { get { return _token; } }
        public string BaseUrl { get { return _http.Url.TrimEnd('/'); } }

        /// <summary>
        /// token 用于保护 /api/tool 这条"主代理直连"通道。
        /// 为空表示不校验（Harness 等本地调试场景），正式由 CadHost 传入。
        /// </summary>
        public UiServer(AppConfig cfg, IToolHost host, int port = 0, string token = null, string buildInfo = null)
        {
            _cfg = cfg;
            _host = host;
            _token = token ?? "";
            _build = buildInfo ?? "";
            _session = new ChatSession(cfg, host);
            _http = new MiniHttpServer(port, Handle);
        }

        public void Start()
        {
            _http.Start();
        }

        private HttpResponse Handle(HttpRequest req)
        {
            var path = (req.Path ?? "/").ToLowerInvariant();

            // 全局令牌：除首页和 /api/health 外，所有 /api/* 与 /mcp 都要令牌。
            // 不能只拿「监听在 127.0.0.1」当认证——跨源网页读不到响应，
            // 但请求本身照样能发到、写操作照样会执行。
            if (NeedsToken(path) && !TokenOk(req)) return Unauthorized();

            if (req.Method == "GET" && (path == "/" || path == "/index.html" || path == "/chat.html"))
                return new HttpResponse
                {
                    ContentType = "text/html; charset=utf-8",
                    // 令牌注入到页面里：面板的所有 fetch 都靠它，不注入就全 401
                    BodyBytes = Encoding.UTF8.GetBytes(
                        ReadResource("CadAi.Core.Web.chat.html")
                            .Replace("__CADAI_TOKEN__", _token ?? ""))
                };

            if (path == "/api/config" && req.Method == "GET") return GetConfig();
            if (path == "/api/config" && req.Method == "POST") return PostConfig(req);
            if (path == "/api/test" && req.Method == "POST") return PostTest(req);
            if (path == "/api/models" && req.Method == "POST") return PostModels(req);
            if (path == "/api/visiontest" && req.Method == "POST") return PostVisionTest(req);

            if (path == "/api/memory" && req.Method == "GET") return GetMemory();
            if (path == "/api/memory" && req.Method == "POST") return PostMemory(req);
            if (path == "/api/memory" && req.Method == "DELETE")
            {
                MemoryStore.Clear();
                return HttpResponse.Json("{\"status\":\"ok\",\"text\":\"\",\"chars\":0}");
            }

            if (path == "/api/history" && req.Method == "GET")
                return HttpResponse.Json(_session.History.ToString(Formatting.None));
            if (path == "/api/history" && req.Method == "DELETE")
            {
                _session.ClearHistory();
                return HttpResponse.Json("{\"status\":\"ok\"}");
            }

            if (path == "/api/context" && req.Method == "GET")
            {
                // 顺带回构建信息：外部主代理据此判断"这个实例是不是带工具通道的新版本"，
                // 不用登录、不用问人。不含密钥。
                var o = new JObject
                {
                    ["text"] = SafeContext(),
                    ["port"] = _http.Port,
                    ["pid"] = System.Diagnostics.Process.GetCurrentProcess().Id
                };
                if (!string.IsNullOrWhiteSpace(_build)) o["version"] = _build;
                return HttpResponse.Json(o.ToString(Formatting.None));
            }

            // 外部编排器（主 agent）用的工具直连通道：
            // /api/tools 给出工具清单，/api/tool 按名字执行一个工具。
            // 好处是绕开子模型的一次往返，读图/统计这类确定性任务快一个量级。
            //
            // 这两条能让调用方直接读写图纸，所以必须校验令牌 —— 不能只拿"监听在 127.0.0.1"
            // 当认证：我们刻意不发 Access-Control-Allow-Origin（见 MiniHttpServer 的说明），
            // 跨源网页读不到响应内容，但请求本身照样能发到、写操作照样会执行 —— 令牌不能省。
            if (path == "/api/tool" || path == "/api/tools")
            {
                if (!TokenOk(req)) return Unauthorized();
            }

            if (path == "/api/tools" && req.Method == "GET")
                return new HttpResponse
                {
                    ContentType = "application/json; charset=utf-8",
                    BodyBytes = Encoding.UTF8.GetBytes(ToolCatalog.Json)
                };

            if (path == "/api/tool" && req.Method == "POST") return PostTool(req);

            // MCP 端点（Streamable HTTP，无状态同步）。
            // 与 /api/tool 是同一批工具、同一套参数体检，只是协议壳不同：
            // 前者是 CadAI 自定的 {name,args}，后者是 JSON-RPC，好让外部 MCP 客户端直接用。
            if (path == "/mcp")
            {
                if (!TokenOk(req)) return Unauthorized();

                // GET 是客户端想开 SSE 长连接（可选能力，我们不做流式）。
                // DELETE 是关闭会话（无状态，没有会话可关）。两者都明确回 405，
                // 别回 404 —— 404 会让客户端以为地址写错了。
                if (req.Method != "POST")
                    return new HttpResponse
                    {
                        Status = 405,
                        ContentType = "application/json; charset=utf-8",
                        BodyBytes = Encoding.UTF8.GetBytes(
                            "{\"error\":\"本端点只支持 POST（JSON-RPC，无状态，不提供 SSE 流）\"}")
                    };

                string rpc;
                try { rpc = McpServer.Handle(req.Body, ExecuteToolCore); }
                catch (Exception ex)
                {
                    rpc = "{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":-32603,\"message\":"
                        + MiniHttpServer.EscapeJson(ex.Message) + "}}";
                }

                // 通知（notifications/initialized 等）不该有响应体
                if (rpc == null)
                    return new HttpResponse { Status = 202, ContentType = null, BodyBytes = new byte[0] };

                return HttpResponse.Json(rpc);
            }

            if (path == "/api/cancel" && req.Method == "POST")
            {
                var c = _current;
                if (c != null) { try { c.Cancel(); } catch { } }
                return HttpResponse.Json("{\"status\":\"ok\"}");
            }

            if (path == "/api/chat" && req.Method == "POST") return Chat(req);

            return new HttpResponse { Status = 404, BodyBytes = Encoding.UTF8.GetBytes("{\"error\":\"not found\"}") };
        }

        private string SafeContext()
        {
            try { return _host.ContextBrief(); }
            catch (Exception ex) { return "上下文获取失败：" + ex.Message; }
        }

        /// <summary>工具通道（/api/tool、/mcp）缺令牌时的统一响应。</summary>
        private static HttpResponse Unauthorized()
        {
            return new HttpResponse
            {
                Status = 401,
                ContentType = "application/json; charset=utf-8",
                BodyBytes = Encoding.UTF8.GetBytes("{\"error\":" + MiniHttpServer.EscapeJson(
                    "需要令牌：读 " + DataRoot.RuntimePath + " 里的 token，"
                  + "放到 X-CadAI-Token 请求头（或 ?token= 参数）再请求。") + "}")
            };
        }

        /// <summary>
        /// 哪些路径要令牌。首页（含内嵌的面板资源）和 /api/health 不要：
        /// health 是给外部探测实例用的，不带任何数据。
        /// </summary>
        private static bool NeedsToken(string path)
        {
            if (path == "/" || path == "/index.html" || path == "/chat.html") return false;
            if (path == "/api/health") return false;
            return path.StartsWith("/api/") || path == "/mcp";
        }

        /// <summary>令牌校验。支持请求头与 ?token= 两种写法（后者方便 curl 手测）。</summary>
        private bool TokenOk(HttpRequest req)
        {
            if (string.IsNullOrEmpty(_token)) return true;   // 未启用（Harness 调试）

            string v;
            if (req.Headers.TryGetValue("X-CadAI-Token", out v) && TokenEquals(v)) return true;

            if (!string.IsNullOrEmpty(req.Query))
            {
                foreach (var kv in req.Query.Split('&'))
                {
                    var i = kv.IndexOf('=');
                    if (i <= 0) continue;
                    if (!string.Equals(Uri.UnescapeDataString(kv.Substring(0, i)), "token",
                                       StringComparison.OrdinalIgnoreCase)) continue;
                    if (TokenEquals(Uri.UnescapeDataString(kv.Substring(i + 1)))) return true;
                }
            }
            return false;
        }

        /// <summary>定长比较，别用 == 让计时差泄露前缀。</summary>
        private bool TokenEquals(string v)
        {
            if (v == null) return false;
            var a = Encoding.UTF8.GetBytes(v.Trim());
            var b = Encoding.UTF8.GetBytes(_token ?? "");
            if (a.Length != b.Length) return false;

            var diff = 0;
            for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        /// <summary>
        /// 直接执行一个工具，把工具返回的 JSON 原样交回去。
        ///
        /// 给外部主 agent 用：它自己会规划、自己会看数据，不需要这里再套一层子模型。
        /// 走的是和面板里完全相同的 _host.Invoke，所以 CAD 侧照旧在 UI 线程上执行。
        ///
        /// body: {"name":"get_drawing_info","args":{}}
        /// 工具自身失败时返回 {"error":"..."}，HTTP 仍是 200 —— 由调用方判断内容。
        /// 写类工具（write_file / draw_entities / delete_entity）的确认语义不变：
        /// 是否带确认参数由调用方决定，这里不额外放行。
        /// </summary>
        private HttpResponse PostTool(HttpRequest req)
        {
            JObject body;
            try { body = JObject.Parse(req.Body); }
            catch { return HttpResponse.Json("{\"error\":\"请求体不是合法 JSON\"}"); }

            var name = (body["name"] ?? "").ToString().Trim();
            if (string.IsNullOrEmpty(name))
                return HttpResponse.Json("{\"error\":\"缺少 name\"}");

            var args = body["args"] as JObject ?? new JObject();

            try
            {
                return new HttpResponse
                {
                    ContentType = "application/json; charset=utf-8",
                    BodyBytes = Encoding.UTF8.GetBytes(ExecuteToolCore(name, args))
                };
            }
            catch (Exception ex)
            {
                return HttpResponse.Json("{\"error\":" + MiniHttpServer.EscapeJson(ex.Message) + "}");
            }
        }

        /// <summary>
        /// 执行一个工具并返回它的 JSON —— /api/tool 与 /mcp 共用这一条路径。
        ///
        /// <para>
        /// 参数体检必须留在这里，不能只在某一条通道上做：走这两条通道的恰恰是外部
        /// 编排器/客户端，一次静默忽略（比如把 points 写成 p1/p2）就多烧一整轮，
        /// 而且它看不出自己错了。
        /// </para>
        /// </summary>
        private string ExecuteToolCore(string name, JObject args)
        {
            var verdict = ToolArgumentCheck.Inspect(name, args.ToString(Formatting.None));
            if (!verdict.Ok) return InvalidArgsJson(verdict);

            var cleaned = verdict.Args ?? args;

            var result = _host.Invoke(name, cleaned);
            if (string.IsNullOrEmpty(result)) result = "{}";
            return WithIgnoredArgs(result, name, cleaned);
        }

        /// <summary>体检不通过的返回，按工程统一错误协议给出。</summary>
        private static string InvalidArgsJson(ToolArgumentCheck.Verdict v)
        {
            var o = new JObject
            {
                ["error"] = v.Problem,
                ["code"] = "INVALID_ARGS",
                ["suggestion"] = v.Suggestion
            };
            if (v.Detail != null) o["detail"] = v.Detail;
            return o.ToString(Formatting.None);
        }

        /// <summary>
        /// 给结果补 <c>_ignored_args</c>：schema 不认识、因而被工具当作没传的键。
        ///
        /// <para>
        /// 只增字段，不动成功/失败语义 —— 现有外部脚本照旧能跑；
        /// 但调用方能看见"我传的 count 被丢了"，不用靠猜。
        /// 结果不是 JSON 对象（或解析失败）时原样返回，绝不因此把成功改成失败。
        /// </para>
        /// </summary>
        private static string WithIgnoredArgs(string result, string tool, JObject args)
        {
            var ignored = ToolArgumentCheck.UnknownKeys(tool, args);
            if (ignored.Length == 0) return result;

            try
            {
                var obj = JObject.Parse(result);
                var arr = new JArray();
                foreach (var key in ignored) arr.Add(key);
                obj["_ignored_args"] = arr;
                return obj.ToString(Formatting.None);
            }
            catch
            {
                return result;
            }
        }

        private HttpResponse GetConfig()
        {
            lock (_cfgLock)
            {
                return HttpResponse.Json(ConfigSnapshot().ToString(Formatting.None));
            }
        }

        /// <summary>
        /// 一次性把前端要的东西全给出去：当前项目、供应商清单、内置模板、视觉解析结果。
        /// Key 一律脱敏，前端只负责回显。
        /// </summary>
        private JObject ConfigSnapshot()
        {
            var o = new JObject
            {
                ["api_endpoint"] = _cfg.api_endpoint,
                ["api_key"] = _cfg.MaskedKey,
                ["model"] = _cfg.model,
                ["max_tokens"] = _cfg.max_tokens,
                ["temperature"] = _cfg.temperature,
                ["request_timeout_sec"] = _cfg.request_timeout_sec,
                // config_path / data_root 一律报真实物理路径：用目录联接安装时
                // 内部路径是 %APPDATA%\...\CadAI.bundle\users，那是联接名，
                // 直接显示会让用户以为数据还留在 C 盘。link 字段单独给出联接名备查。
                ["config_path"] = DataRoot.Real(_cfg.FilePath ?? AppConfig.DefaultPath),
                ["data_root"] = DataRoot.RealDir,
                ["data_root_link"] = DataRoot.Dir,
                ["data_mode"] = DataRoot.Mode,
                ["data_desc"] = DataRoot.Describe(),

                ["current_supplier"] = _cfg.current_supplier,
                ["vision_supplier"] = _cfg.vision_supplier,
                ["vision_api_endpoint"] = _cfg.vision_api_endpoint,
                ["vision_api_key"] = AppConfig.Mask(_cfg.vision_api_key),
                ["vision_model"] = _cfg.vision_model,
                ["vision_protocol"] = _cfg.vision_protocol,
                ["chat_model_supports_vision"] = _cfg.chat_model_supports_vision,
                ["follow_current"] = AppConfig.FollowCurrent
            };

            var arr = new JArray();
            if (_cfg.suppliers != null)
            {
                foreach (var kv in _cfg.suppliers)
                {
                    var s = kv.Value ?? new SupplierConfig();
                    arr.Add(new JObject
                    {
                        ["name"] = kv.Key,
                        ["api_url"] = s.api_url,
                        ["protocol"] = string.IsNullOrWhiteSpace(s.protocol)
                            ? LlmProtocol.GuessFromUrl(s.api_url)
                            : LlmProtocol.Normalize(s.protocol),
                        ["api_key"] = AppConfig.Mask(s.api_key),
                        ["has_key"] = !string.IsNullOrWhiteSpace(s.api_key),
                        ["model"] = s.model,
                        ["max_tokens"] = s.max_tokens,
                        ["vision"] = s.vision,
                        ["vision_model"] = s.vision_model,
                        ["extra_body"] = s.extra_body
                    });
                }
            }
            o["suppliers"] = arr;

            var tpl = new JArray();
            foreach (var t in ProviderTemplates.All)
            {
                tpl.Add(new JObject
                {
                    ["name"] = t.name,
                    ["api_url"] = t.api_url,
                    ["model"] = t.model,
                    ["models"] = new JArray((object[])(t.models ?? new string[0])),
                    ["vision"] = t.vision,
                    ["vision_model"] = t.vision_model,
                    ["note"] = t.note,
                    ["protocol"] = t.protocol,
                    ["protocol_name"] = LlmProtocol.DisplayName(t.protocol)
                });
            }
            o["templates"] = tpl;
            o["protocols"] = new JArray(
                new JObject { ["value"] = LlmProtocol.OpenAi, ["label"] = "OpenAI 兼容（/chat/completions）" },
                new JObject { ["value"] = LlmProtocol.Anthropic, ["label"] = "Anthropic Messages（/v1/messages）" },
                new JObject { ["value"] = LlmProtocol.Gemini, ["label"] = "Google Gemini（generateContent）" });

            // 视觉链路实际会打到哪儿 —— 前端用来提前提示"这家没填 Key"
            var vep = _cfg.VisionEndpoint();
            var canSee = _cfg.ChatCanSeeImages;
            var distinct = _cfg.VisionIsDistinct();
            var configured = _cfg.VisionConfigured;

            string advice = null;
            if (!canSee && !configured)
                advice = "当前模型未标记视觉能力，也没有额外配置视觉模型：看图会直接发给它，可能报错。"
                       + "需要看图时把「额外配置视觉模型」勾上。";

            o["vision_enabled"] = configured;
            o["vision_effective"] = new JObject
            {
                ["supplier"] = vep.Label,
                ["endpoint"] = vep.Endpoint,
                ["model"] = vep.Model,
                ["has_key"] = !string.IsNullOrWhiteSpace(vep.ApiKey),
                ["distinct"] = distinct,
                ["chat_can_see_images"] = canSee,
                ["routing"] = _cfg.ShouldRouteToVision(),
                ["problem"] = configured ? _cfg.VisionProblem() : null,
                ["advice"] = advice ?? ""
            };

            // 哪些项被环境变量顶掉了（这些值不会落盘）
            o["env_overrides"] = new JObject
            {
                ["api_key"] = !string.IsNullOrWhiteSpace(_cfg.KeyOverride),
                ["api_url"] = !string.IsNullOrWhiteSpace(_cfg.EndpointOverride),
                ["model"] = !string.IsNullOrWhiteSpace(_cfg.ModelOverride),
                ["vision_api_key"] = !string.IsNullOrWhiteSpace(_cfg.VisionKeyOverride),
                ["vision_model"] = !string.IsNullOrWhiteSpace(_cfg.VisionModelOverride)
            };

            return o;
        }

        /// <summary>
        /// 连接自检：用「当前输入框里的」endpoint/key 打 /models，不落盘。
        /// 前端因此可以在保存之前先确认 Key 是否真的有效。
        /// </summary>
        private HttpResponse GetMemory()
        {
            var text = MemoryStore.Load();
            var o = new JObject
            {
                ["text"] = text,
                ["chars"] = text.Length,
                ["max_chars"] = MemoryStore.MaxChars,
                ["path"] = MemoryStore.FilePath
            };
            return HttpResponse.Json(o.ToString(Formatting.None));
        }

        /// <summary>
        /// body: { "text": "整体覆盖" } 或 { "append": "追加一条" }
        /// </summary>
        private HttpResponse PostMemory(HttpRequest req)
        {
            JObject body;
            try { body = JObject.Parse(req.Body); }
            catch { return HttpResponse.Json("{\"error\":\"请求体不是合法 JSON\"}"); }

            try
            {
                int chars;
                if (body["append"] != null)
                    chars = MemoryStore.Append(body["append"].ToString());
                else
                    chars = MemoryStore.Save(body["text"] == null ? "" : body["text"].ToString());

                var text = MemoryStore.Load();
                var o = new JObject { ["status"] = "ok", ["chars"] = chars, ["text"] = text };
                return HttpResponse.Json(o.ToString(Formatting.None));
            }
            catch (Exception ex)
            {
                return HttpResponse.Json("{\"error\":" + MiniHttpServer.EscapeJson(ex.Message) + "}");
            }
        }

        /// <summary>
        /// 连接自检：用「当前输入框里的」endpoint/key 打 /models，不落盘。
        /// 前端因此可以在保存之前先确认 Key 是否真的有效。
        ///
        /// body: { api_endpoint, api_key, supplier? }
        /// Key 留空或是掩码时：先按 supplier 取，再按端点匹配已存配置，最后退回当前供应商。
        /// </summary>
        private HttpResponse PostTest(HttpRequest req)
        {
            JObject body;
            try { body = JObject.Parse(req.Body); }
            catch { body = new JObject(); }

            var endpoint = body["api_endpoint"] == null
                ? _cfg.api_endpoint
                : body["api_endpoint"].ToString().Trim();
            if (string.IsNullOrWhiteSpace(endpoint)) endpoint = _cfg.api_endpoint;

            var key = body["api_key"] == null ? "" : body["api_key"].ToString().Trim();
            // 输入框留空，或粘进来的是掩码，就用已保存的
            if (key.Length == 0 || key.IndexOf("****", StringComparison.Ordinal) >= 0)
            {
                key = "";

                var byName = body["supplier"] == null
                    ? null
                    : _cfg.FindSupplier(body["supplier"].ToString());
                if (byName != null) key = byName.api_key ?? "";

                if (key.Length == 0 && _cfg.suppliers != null)
                {
                    foreach (var kv in _cfg.suppliers)
                    {
                        var s = kv.Value;
                        if (s == null) continue;
                        if (string.Equals((s.api_url ?? "").Trim().TrimEnd('/'),
                                          endpoint.Trim().TrimEnd('/'),
                                          StringComparison.OrdinalIgnoreCase))
                        {
                            key = s.api_key ?? "";
                            break;
                        }
                    }
                }

                if (key.Length == 0) key = _cfg.api_key;
            }

            var timeout = Math.Min(30, Math.Max(10, _cfg.request_timeout_sec));

            // 协议：请求里带了就用请求里的，否则按端点猜（前端会把下拉里的协议一起带上来）
            var protocol = body["protocol"] == null
                ? LlmProtocol.GuessFromUrl(endpoint)
                : LlmProtocol.Normalize(body["protocol"].ToString());

            var result = ConnectionTester.TestAsync(protocol, endpoint, key, timeout).GetAwaiter().GetResult();
            result["supplier"] = body["supplier"] == null ? "" : body["supplier"].ToString();

            return HttpResponse.Json(result.ToString(Formatting.None));
        }

        /// <summary>
        /// 拉某一家真实可用的模型清单 —— 前端选中供应商后自动填下拉，不用手敲模型名。
        /// body: { supplier?, api_endpoint?, api_key?, protocol?, vision? }
        /// </summary>
        private HttpResponse PostModels(HttpRequest req)
        {
            JObject body;
            try { body = JObject.Parse(req.Body); }
            catch { body = new JObject(); }

            var supplierName = body["supplier"] == null ? "" : body["supplier"].ToString().Trim();
            var vision = body["vision"] != null && body["vision"].Value<bool>();

            var endpoint = body["api_endpoint"] == null ? "" : body["api_endpoint"].ToString().Trim();
            var protocol = body["protocol"] == null ? "" : body["protocol"].ToString().Trim();
            var key = body["api_key"] == null ? "" : body["api_key"].ToString().Trim();

            // 没显式给端点，就按供应商档案补
            var sup = string.IsNullOrWhiteSpace(supplierName) ? null : _cfg.FindSupplier(supplierName);
            var tpl = ProviderTemplates.Find(supplierName);

            if (string.IsNullOrWhiteSpace(endpoint))
                endpoint = sup != null && !string.IsNullOrWhiteSpace(sup.api_url)
                    ? sup.api_url
                    : (tpl != null ? tpl.api_url : _cfg.api_endpoint);

            if (string.IsNullOrWhiteSpace(protocol))
                protocol = sup != null && !string.IsNullOrWhiteSpace(sup.protocol)
                    ? sup.protocol
                    : (tpl != null ? tpl.protocol : LlmProtocol.GuessFromUrl(endpoint));

            if (key.Length == 0 || key.IndexOf("****", StringComparison.Ordinal) >= 0)
            {
                key = sup != null ? (sup.api_key ?? "") : "";
                if (key.Length == 0 && vision) key = _cfg.vision_api_key ?? "";
                if (key.Length == 0) key = _cfg.api_key ?? "";
            }

            var timeout = Math.Min(60, Math.Max(10, _cfg.request_timeout_sec));
            var result = ConnectionTester.ListModelsAsync(protocol, endpoint, key, timeout).GetAwaiter().GetResult();
            result["supplier"] = supplierName;

            return HttpResponse.Json(result.ToString(Formatting.None));
        }

        /// <summary>
        /// 看图自检：真发一张 1x1 图片问一句，看这个模型收不收图。
        /// 名字猜不准的时候用它定案（厂商 /models 接口都不回模态能力）。
        /// </summary>
        private HttpResponse PostVisionTest(HttpRequest req)
        {
            JObject body;
            try { body = JObject.Parse(req.Body); }
            catch { body = new JObject(); }

            var supplierName = body["supplier"] == null ? "" : body["supplier"].ToString().Trim();
            var endpoint = body["api_endpoint"] == null ? "" : body["api_endpoint"].ToString().Trim();
            var protocol = body["protocol"] == null ? "" : body["protocol"].ToString().Trim();
            var model = body["model"] == null ? "" : body["model"].ToString().Trim();
            var key = body["api_key"] == null ? "" : body["api_key"].ToString().Trim();

            var sup = string.IsNullOrWhiteSpace(supplierName) ? null : _cfg.FindSupplier(supplierName);
            var tpl = ProviderTemplates.Find(supplierName);

            if (string.IsNullOrWhiteSpace(endpoint))
                endpoint = sup != null && !string.IsNullOrWhiteSpace(sup.api_url)
                    ? sup.api_url
                    : (tpl != null ? tpl.api_url : _cfg.api_endpoint);

            if (string.IsNullOrWhiteSpace(protocol))
                protocol = sup != null && !string.IsNullOrWhiteSpace(sup.protocol)
                    ? sup.protocol
                    : (tpl != null ? tpl.protocol : LlmProtocol.GuessFromUrl(endpoint));

            if (string.IsNullOrWhiteSpace(model))
                model = sup != null && !string.IsNullOrWhiteSpace(sup.model)
                    ? sup.model
                    : (tpl != null ? tpl.model : "");

            if (key.Length == 0 || key.IndexOf("****", StringComparison.Ordinal) >= 0)
            {
                key = sup != null ? (sup.api_key ?? "") : "";
                if (key.Length == 0) key = _cfg.api_key ?? "";
            }

            var timeout = Math.Min(60, Math.Max(10, _cfg.request_timeout_sec));
            var result = ConnectionTester.TestVisionAsync(protocol, endpoint, key, model, timeout)
                .GetAwaiter().GetResult();
            result["supplier"] = supplierName;
            result["model_caps"] = ModelCaps.Vision(model);
            return HttpResponse.Json(result.ToString(Formatting.None));
        }

        /// <summary>
        /// 保存设置。新协议按"供应商"为单位提交，一次保存就把
        /// suppliers / current_supplier / 视觉来源 / 采样参数 全部对齐，
        /// 不会再出现"只改了 suppliers 但顶层没改所以不生效"的情况。
        ///
        /// body: {
        ///   supplier: {name, api_url, api_key, model, max_tokens, vision, vision_model, extra_body},
        ///   current_supplier, vision_supplier, vision_api_endpoint, vision_api_key, vision_model,
        ///   chat_model_supports_vision, temperature, request_timeout_sec,
        ///   new_supplier?: "名称", delete_supplier?: "名称"
        /// }
        /// 旧版前端只传扁平字段时走兼容分支。
        /// </summary>
        private HttpResponse PostConfig(HttpRequest req)
        {
            JObject patch;
            try { patch = JObject.Parse(req.Body); }
            catch { return HttpResponse.Json("{\"error\":\"请求体不是合法 JSON\"}"); }

            lock (_cfgLock)
            {
                try
                {
                    // 1) 删除
                    if (patch["delete_supplier"] != null)
                    {
                        var del = patch["delete_supplier"].ToString();
                        if (!_cfg.RemoveSupplier(del))
                            return HttpResponse.Json("{\"error\":" + MiniHttpServer.EscapeJson(
                                "删不掉「" + del + "」：至少要保留一个供应商。") + "}");
                    }

                    // 2) 新建（只建壳，字段由下面的 supplier 提交填充）
                    if (patch["new_supplier"] != null)
                    {
                        _cfg.AddSupplier(patch["new_supplier"].ToString());
                        _cfg.current_supplier = _cfg.ResolveSupplierName(patch["new_supplier"].ToString())
                                                ?? _cfg.current_supplier;
                    }

                    // 3) 供应商本体
                    var sp = patch["supplier"] as JObject;
                    if (sp != null)
                    {
                        var name = sp["name"] == null ? _cfg.current_supplier : sp["name"].ToString().Trim();
                        var target = _cfg.FindSupplier(name);

                        // 名字改了：先按新名建壳，再把旧条目删掉
                        if (target == null)
                        {
                            target = _cfg.AddSupplier(name);
                            name = _cfg.ResolveSupplierName(name) ?? name;
                        }

                        if (sp["api_url"] != null) target.api_url = sp["api_url"].ToString().Trim();
                        if (sp["protocol"] != null) target.protocol = LlmProtocol.Normalize(sp["protocol"].ToString());
                        if (sp["model"] != null) target.model = sp["model"].ToString().Trim();
                        if (sp["max_tokens"] != null) target.max_tokens = sp["max_tokens"].Value<int>();
                        if (sp["vision"] != null) target.vision = sp["vision"].Value<bool>();
                        if (sp["vision_model"] != null) target.vision_model = sp["vision_model"].ToString().Trim();
                        if (sp["extra_body"] != null) target.extra_body = sp["extra_body"].ToString().Trim();

                        var k = sp["api_key"] == null ? "" : sp["api_key"].ToString().Trim();
                        // 前端回显的是掩码，别把掩码写进配置
                        if (k.Length > 0 && k.IndexOf("****", StringComparison.Ordinal) < 0)
                            target.api_key = k;

                        if (sp["current"] == null || sp["current"].Value<bool>())
                            _cfg.current_supplier = name;
                    }

                    // 4) 当前供应商 / 视觉来源
                    if (patch["current_supplier"] != null)
                    {
                        var n = _cfg.ResolveSupplierName(patch["current_supplier"].ToString());
                        if (n != null) _cfg.current_supplier = n;
                    }

                    if (patch["vision_supplier"] != null)
                    {
                        var v = patch["vision_supplier"].ToString().Trim();
                        _cfg.vision_supplier = string.IsNullOrWhiteSpace(v) ? AppConfig.FollowCurrent : v;
                    }

                    if (patch["vision_api_endpoint"] != null)
                        _cfg.vision_api_endpoint = patch["vision_api_endpoint"].ToString().Trim();
                    if (patch["vision_model"] != null)
                        _cfg.vision_model = patch["vision_model"].ToString().Trim();
                    if (patch["vision_protocol"] != null)
                    {
                        var vp = patch["vision_protocol"].ToString().Trim();
                        _cfg.vision_protocol = vp.Length == 0 ? "" : LlmProtocol.Normalize(vp);
                    }

                    if (patch["vision_api_key"] != null)
                    {
                        var vk = patch["vision_api_key"].ToString().Trim();
                        if (vk.Length == 0) _cfg.vision_api_key = "";
                        else if (vk.IndexOf("****", StringComparison.Ordinal) < 0) _cfg.vision_api_key = vk;
                    }

                    if (patch["chat_model_supports_vision"] != null)
                        _cfg.chat_model_supports_vision = patch["chat_model_supports_vision"].Value<bool>();

                    // 5) 全局采样参数
                    if (patch["temperature"] != null) _cfg.temperature = patch["temperature"].Value<double>();
                    if (patch["request_timeout_sec"] != null) _cfg.request_timeout_sec = patch["request_timeout_sec"].Value<int>();
                    if (patch["max_tool_rounds"] != null) _cfg.max_tool_rounds = patch["max_tool_rounds"].Value<int>();

                    // 6) 兼容旧前端：只有扁平字段时，改到"当前供应商"身上
                    if (sp == null)
                    {
                        var cur = _cfg.Current;
                        if (patch["api_endpoint"] != null) cur.api_url = patch["api_endpoint"].ToString().Trim();
                        if (patch["model"] != null) cur.model = patch["model"].ToString().Trim();
                        if (patch["max_tokens"] != null)
                        {
                            var mt = patch["max_tokens"].Value<int>();
                            cur.max_tokens = mt;
                            _cfg.max_tokens = mt;
                        }

                        var k = patch["api_key"] == null ? "" : patch["api_key"].ToString().Trim();
                        if (k.Length > 0 && k.IndexOf("****", StringComparison.Ordinal) < 0)
                            cur.api_key = k;
                    }

                    _cfg.Normalize();
                    _cfg.Save();
                }
                catch (Exception ex)
                {
                    return HttpResponse.Json("{\"error\":" + MiniHttpServer.EscapeJson("保存失败：" + ex.Message) + "}");
                }

                return HttpResponse.Json(ConfigSnapshot().ToString(Formatting.None));
            }
        }

        private HttpResponse Chat(HttpRequest req)
        {
            JObject body;
            try { body = JObject.Parse(req.Body); }
            catch { return HttpResponse.Json("{\"error\":\"请求体不是合法 JSON\"}"); }

            var text = (body["message"] ?? "").ToString();
            var display = (body["display"] ?? "").ToString();
            var images = new List<string>();
            var imgArr = body["images"] as JArray;
            if (imgArr != null)
            {
                foreach (var token in imgArr)
                {
                    var s = token == null ? null : token.ToString();
                    if (!string.IsNullOrEmpty(s)) images.Add(s);
                }
            }

            if (string.IsNullOrWhiteSpace(text) && images.Count == 0)
                return HttpResponse.Json("{\"error\":\"message 为空\"}");

            var prev = _current;
            if (prev != null) { try { prev.Cancel(); } catch { } }

            var cts = new CancellationTokenSource();
            _current = cts;
            var ct = cts.Token;

            return new HttpResponse
            {
                ContentType = "text/event-stream; charset=utf-8",
                StreamBody = stream =>
                {
                    /* 面板关掉 / 换图重建时，这条 SSE 连接会断。写入抛异常是完全正常的，
                     * 但它会一路冒泡到 ChatSession 的 catch，把**正在跑的任务**一起打断——
                     * 工具已经执行了一半，历史却没写进 _history，用户重开面板看不到刚才那轮。
                     *
                     * 所以这里必须吞掉写失败：断线只意味着"没人看直播了"，
                     * 不代表任务该停下。broken 置位后不再空转写。 */
                    var broken = false;

                    Action<string> emit = json =>
                    {
                        if (broken) return;

                        try
                        {
                            var bytes = Encoding.UTF8.GetBytes("data: " + json + "\n\n");
                            stream.Write(bytes, 0, bytes.Length);
                            stream.Flush();
                        }
                        catch (IOException)
                        {
                            broken = true;
                        }
                        catch (ObjectDisposedException)
                        {
                            broken = true;
                        }
                    };

                    emit("{\"type\":\"start\"}");
                    var task = _session.RunAsync(text, images, display, emit, ct);
                    task.GetAwaiter().GetResult();
                }
            };
        }

        private static string ReadResource(string name)
        {
            var asm = typeof(UiServer).Assembly;
            using (var s = asm.GetManifestResourceStream(name))
            {
                if (s == null) throw new FileNotFoundException("找不到内嵌资源 " + name);
                using (var r = new StreamReader(s, Encoding.UTF8))
                    return r.ReadToEnd();
            }
        }

        public void OpenBrowser()
        {
            try { Process.Start(new ProcessStartInfo(Url) { UseShellExecute = true }); }
            catch { }
        }

        public void Dispose()
        {
            try { if (_current != null) _current.Cancel(); } catch { }
            try { _session.Dispose(); } catch { }
            _http.Dispose();
        }
    }
}
