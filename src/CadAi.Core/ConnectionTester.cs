using System;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// 连接自检 + 模型清单拉取。
    /// 目的不是"试一下能不能聊天"，而是把 Key 长度、尾号、HTTP 状态、服务商原始报错
    /// 一次性摊开，避免在 401 上来回猜。
    /// </summary>
    public static class ConnectionTester
    {
        /// <summary>按协议拼 models 列表地址。</summary>
        public static string ModelsUrl(string protocol, string endpoint, string apiKeyForQuery)
        {
            var p = LlmProtocol.Normalize(protocol);
            var b = (endpoint ?? "").Trim().TrimEnd('/');
            if (b.Length == 0) return "";

            if (p == LlmProtocol.Anthropic)
            {
                if (b.EndsWith("/models", StringComparison.OrdinalIgnoreCase)) return b;
                if (b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return b + "/models";
                return b + "/v1/models";
            }

            if (p == LlmProtocol.Gemini)
            {
                // 用户常见两种填法：base（…/v1beta）或整条模型地址（…/v1beta/models/gemini-2.5-flash）。
                // 后者要截回 /models，否则拼出来是 .../models/gemini-2.5-flash?key= → 404。
                var mi = b.IndexOf("/models", StringComparison.OrdinalIgnoreCase);
                if (mi >= 0 && b.IndexOf(":generateContent", StringComparison.OrdinalIgnoreCase) < 0)
                    b = b.Substring(0, mi + "/models".Length);   // 已是 …/models/xxx，截回 …/models
                else if (b.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase)
                      || b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                    b = b + "/models";                           // 只给了 base，补 /models
                else
                    b = b + "/v1beta/models";                    // 只给了裸域名

                var q = b.IndexOf('?');
                if (q >= 0) b = b.Substring(0, q);
                return b + "?key=" + Uri.EscapeDataString(apiKeyForQuery ?? "");
            }

            var baseUrl = b;
            var suffix = "/chat/completions";
            if (baseUrl.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                baseUrl = baseUrl.Substring(0, baseUrl.Length - suffix.Length);
            return baseUrl + "/models";
        }

        /// <summary>只拉模型清单，给「自动获取模型名」用。</summary>
        public static async Task<JObject> ListModelsAsync(
            string protocol, string endpoint, string apiKey, int timeoutSec)
        {
            var p = LlmProtocol.Normalize(protocol);
            var url = ModelsUrl(p, endpoint, apiKey);
            var result = new JObject
            {
                ["protocol"] = p,
                ["models"] = new JArray(),
                // 返回给界面的地址要脱敏：Gemini 的 key 是拼在 query 里的
                ["url"] = MaskUrl(url)
            };

            if (string.IsNullOrWhiteSpace(endpoint))
            {
                result["ok"] = false;
                result["error"] = "还没填端点";
                return result;
            }

            try
            {
                using (var http = new HttpClient())
                {
                    http.Timeout = TimeSpan.FromSeconds(Math.Max(10, Math.Min(timeoutSec, 60)));

                    var req = new HttpRequestMessage(HttpMethod.Get, url);
                    if (p == LlmProtocol.Gemini)
                        req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey ?? "");
                    else
                        LlmProtocol.ApplyHeaders(req, p, apiKey);

                    var resp = await http.SendAsync(req).ConfigureAwait(false);
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var status = (int)resp.StatusCode;
                    result["status"] = status;

                    if (!resp.IsSuccessStatusCode)
                    {
                        result["ok"] = false;
                        result["error"] = Explain(status);
                        result["raw"] = Truncate(body, 400);
                        return result;
                    }

                    var models = new JArray();
                    try
                    {
                        var root = JObject.Parse(body);

                        // OpenAI / Anthropic 都是 { data: [{ id }] }
                        var data = root["data"] as JArray;
                        if (data != null)
                        {
                            foreach (var m in data)
                            {
                                var id = (m["id"] ?? m["name"] ?? "").ToString();
                                if (id.Length > 0) models.Add(id);
                            }
                        }

                        // Gemini 是 { models: [{ name: "models/xxx", supportedGenerationMethods: [...] }] }
                        var gms = root["models"] as JArray;
                        if (gms != null)
                        {
                            foreach (var m in gms)
                            {
                                var methods = m["supportedGenerationMethods"] as JArray;
                                if (methods != null)
                                {
                                    var ok = false;
                                    foreach (var x in methods)
                                        if ((x ?? "").ToString().IndexOf("generateContent", StringComparison.OrdinalIgnoreCase) >= 0)
                                            ok = true;
                                    if (!ok) continue;
                                }
                                var name = (m["name"] ?? "").ToString();
                                if (name.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                                    name = name.Substring(7);
                                if (name.Length > 0) models.Add(name);
                            }
                        }
                    }
                    catch { }

                    // 顺手给每个模型贴上"能不能看图"的标签，界面上直接显示角标
                    var entries = new JArray();
                    foreach (var m in models)
                    {
                        var id = m.ToString();
                        entries.Add(new JObject
                        {
                            ["id"] = id,
                            // 实测过的直接用结论（点过"试一张图"就记下来了），没测过才按名字猜
                            ["vision"] = VisionCache.Or(p, endpoint, id, ModelCaps.Vision(id))
                        });
                    }

                    result["ok"] = true;
                    result["models"] = models;
                    result["entries"] = entries;
                    return result;
                }
            }
            catch (TaskCanceledException)
            {
                result["ok"] = false;
                result["error"] = "拉模型清单超时";
                return result;
            }
            catch (Exception ex)
            {
                result["ok"] = false;
                result["error"] = "拉模型清单失败：" + ex.Message;
                return result;
            }
        }


        // 探针图：16x16 纯色（各约 80 字节）。随机挑一张，问"是什么颜色"，
        // 再拿回答跟实际颜色比对 —— 只有真"看见"图才答得对，纯文本模型蒙不出来。
        //
        // 为什么不用之前那张 1x1 透明图：信息量为零。厂商可能嫌图太小直接 400
        // （误判成"不支持"），模型也可能压根忽略图片、照样 200 回话（误判成"支持"）。
        private static readonly string[] ProbeColors = { "红", "绿", "蓝" };
        private static readonly string[] ProbeWords =
        {
            "红|赤|red|crimson|scarlet",
            "绿|green",
            "蓝|蓝|blue|azure|navy"
        };
        private static readonly string[] ProbePngB64 =
        {
            "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAFklEQVR42mP4z8BAEmIY1TCqYfhqAACQ+f8B8u7oVwAAAABJRU5ErkJggg==",
            "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAFUlEQVR42mNgWMVAGhrVMKph+GoAAGJMqgF7Car7AAAAAElFTkSuQmCC",
            "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAFUlEQVR42mNgYPhPIhrVMKph2GoAAJLb/wHQPqPSAAAAAElFTkSuQmCC"
        };

        private static bool ColorMatched(string answer, int idx)
        {
            if (string.IsNullOrWhiteSpace(answer)) return false;
            var a = answer.ToLowerInvariant();
            foreach (var w in ProbeWords[idx].Split('|'))
                if (w.Length > 0 && a.IndexOf(w, StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        /// <summary>
        /// 真发一张 1x1 图片问一句，看这个模型收不收图。
        /// 比名字猜得准：多模态模型会正常回字，纯文本模型会 400/422 并说明"不支持图片"。
        /// </summary>
        public static async Task<JObject> TestVisionAsync(
            string protocol, string endpoint, string apiKey, string model, int timeoutSec)
        {
            var p = LlmProtocol.Normalize(protocol);
            var result = new JObject
            {
                ["protocol"] = p,
                ["model"] = model ?? "",
                ["url"] = LlmProtocol.BuildUrl(p, endpoint, model)
            };

            if (string.IsNullOrWhiteSpace(endpoint))
            {
                result["ok"] = false;
                result["error"] = "还没填端点";
                return result;
            }
            if (string.IsNullOrWhiteSpace(model))
            {
                result["ok"] = false;
                result["error"] = "还没填模型名";
                return result;
            }

            var pick = new Random().Next(ProbePngB64.Length);

            var ep = new LlmEndpoint
            {
                Label = "看图自检",
                Endpoint = endpoint,
                ApiKey = apiKey ?? "",
                Model = model,
                Protocol = p,
                // 推理型模型（deepseek-flash 这类）的思维链和正文共享这个预算。
                // 实测 64 时 reasoning_tokens=64、finish_reason=length、content 为空 ——
                // 看起来像"不支持"，其实只是没轮到正文。512 够 deepseek-flash（reasoning 118），
                // 但 deepseek-v4-pro 思考更长、512 仍被吃光，所以统一给 2048 兜住。
                // 这只是上限，不产生额外费用。
                MaxTokens = 2048,
                Temperature = 0
            };

            var msgs = new System.Collections.Generic.List<JObject>
            {
                new JObject
                {
                    ["role"] = "user",
                    ["content"] = new JArray
                    {
                        new JObject { ["type"] = "text", ["text"] = "这张图是什么颜色？只回答颜色，一个词。" },
                        new JObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JObject
                            {
                                ["url"] = "data:image/png;base64," + ProbePngB64[pick]
                            }
                        }
                    }
                }
            };

            try
            {
                using (var http = new HttpClient())
                {
                    http.Timeout = TimeSpan.FromSeconds(Math.Max(10, Math.Min(timeoutSec, 60)));

                    var req = new HttpRequestMessage(HttpMethod.Post, result["url"].ToString());
                    req.Content = new StringContent(
                        LlmProtocol.BuildBody(p, ep, msgs, false).ToString(),
                        Encoding.UTF8, "application/json");
                    LlmProtocol.ApplyHeaders(req, p, ep.ApiKey);

                    var resp = await http.SendAsync(req).ConfigureAwait(false);
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var status = (int)resp.StatusCode;
                    result["status"] = status;

                    if (!resp.IsSuccessStatusCode)
                    {
                        result["ok"] = false;
                        result["vision"] = ModelCaps.No;
                        result["error"] = Explain(status);
                        result["raw"] = Truncate(body, 400);

                        // 400/422 且报错里提到 image/multimodal 之类，基本可以定案
                        var low = (body ?? "").ToLowerInvariant();
                        if (low.IndexOf("image", StringComparison.Ordinal) >= 0
                            || low.IndexOf("vision", StringComparison.Ordinal) >= 0
                            || low.IndexOf("multimodal", StringComparison.Ordinal) >= 0
                            || low.IndexOf("content type", StringComparison.Ordinal) >= 0)
                        {
                            result["vision"] = ModelCaps.No;
                            result["verdict"] = "这个模型不吃图片，换一个带 vl / vision 的";
                            VisionCache.Set(p, endpoint, model, ModelCaps.No);
                        }
                        else
                        {
                            result["vision"] = ModelCaps.Unknown;
                            result["verdict"] = "报错看着不像图片问题，先修 Key 或端点";
                        }
                        return result;
                    }

                    string text = "";
                    string finish = "";
                    try
                    {
                        // ParseResponse 返回的是 message 对象本身（不是 {choices:[...]}），
                        // 结束原因被塞在 _finish_reason 里 —— 这里按那个形状取，别再套一层。
                        var msg = LlmProtocol.ParseResponse(p, body, "看图自检");
                        var content = msg["content"];
                        if (content is JArray)
                        {
                            var sb2 = new StringBuilder();
                            foreach (var part in (JArray)content)
                                if (part != null && part["type"] != null && part["type"].ToString() == "text")
                                    sb2.Append((part["text"] ?? "").ToString());
                            text = sb2.ToString();
                        }
                        else
                        {
                            text = (content ?? "").ToString();
                        }
                        finish = (msg["_finish_reason"] ?? "").ToString();
                    }
                    catch { }
                    if (finish.Length > 0) result["finish_reason"] = finish;

                    result["ok"] = true;
                    result["expected"] = ProbeColors[pick] + "色";
                    result["reply"] = Truncate(text, 160);

                    if (ColorMatched(text, pick))
                    {
                        result["vision"] = ModelCaps.Yes;
                        result["verdict"] = "图是" + ProbeColors[pick] + "色的，它答对了 —— 真能看图";
                        VisionCache.Set(p, endpoint, model, ModelCaps.Yes);
                    }
                    else if (string.IsNullOrWhiteSpace(text))
                    {
                        result["vision"] = ModelCaps.Unknown;
                        result["verdict"] = (finish == "length")
                            ? "收下了图，但思考把 token 预算吃光了（finish_reason=length），正文没出来 —— 不是不支持，调大 max_tokens 再试"
                            : "收下了图但没回话，换个模型再试";
                    }
                    else
                    {
                        // 模型自己承认看不到图 —— 这是强证据，直接判 no，别让用户反复试
                        var low = text.ToLowerInvariant();
                        bool admitsBlind = low.Contains("无法判断") || low.Contains("看不到")
                            || low.Contains("没有图片") || low.Contains("未收到图片")
                            || low.Contains("no image") || low.Contains("can't see")
                            || low.Contains("cannot see") || low.Contains("unable to see");

                        if (admitsBlind)
                        {
                            result["vision"] = ModelCaps.No;
                            result["verdict"] = "模型明确说看不到图（它答的是「" + Truncate(text, 40)
                                + "」），这个模型不吃图片，换带 vl / vision 的";
                            VisionCache.Set(p, endpoint, model, ModelCaps.No);
                        }
                        else
                        {
                            // 能回话却没说出随机色：多半只是接着话头往下编
                            result["vision"] = ModelCaps.Unknown;
                            result["verdict"] = "回话了但没说出颜色（它答的是「" + Truncate(text, 40)
                                + "」），没法确定它真看了图 —— 换个更明确的模型再测";
                        }
                    }
                    return result;
                }
            }
            catch (TaskCanceledException)
            {
                result["ok"] = false;
                result["vision"] = ModelCaps.Unknown;
                result["error"] = "看图自检超时";
                return result;
            }
            catch (Exception ex)
            {
                result["ok"] = false;
                result["vision"] = ModelCaps.Unknown;
                result["error"] = "看图自检失败：" + ex.Message;
                return result;
            }
        }

        public static Task<JObject> TestAsync(string endpoint, string apiKey, int timeoutSec)
        {
            return TestAsync(LlmProtocol.GuessFromUrl(endpoint), endpoint, apiKey, timeoutSec);
        }

        public static async Task<JObject> TestAsync(string protocol, string endpoint, string apiKey, int timeoutSec)
        {
            var p = LlmProtocol.Normalize(protocol);
            var result = new JObject
            {
                ["key_length"] = (apiKey ?? "").Length,
                ["key_tail"] = (apiKey ?? "").Length >= 4
                    ? apiKey.Substring(apiKey.Length - 4)
                    : "",
                ["endpoint"] = endpoint ?? "",
                ["protocol"] = p,
                ["protocol_name"] = LlmProtocol.DisplayName(p)
            };

            try
            {
                var url = ModelsUrl(p, endpoint, apiKey);
                result["url"] = MaskUrl(url);

                using (var http = new HttpClient())
                {
                    http.Timeout = TimeSpan.FromSeconds(Math.Max(10, timeoutSec));

                    var req = new HttpRequestMessage(HttpMethod.Get, url);
                    if (p == LlmProtocol.Gemini)
                        req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey ?? "");
                    else
                        LlmProtocol.ApplyHeaders(req, p, apiKey);

                    var resp = await http.SendAsync(req).ConfigureAwait(false);
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var status = (int)resp.StatusCode;
                    result["status"] = status;

                    if (!resp.IsSuccessStatusCode)
                    {
                        result["ok"] = false;
                        result["error"] = Explain(status);
                        result["raw"] = Truncate(body, 600);
                        return result;
                    }

                    var models = new JArray();
                    try
                    {
                        var root = JObject.Parse(body);
                        var data = root["data"] as JArray;
                        if (data != null)
                        {
                            foreach (var m in data)
                            {
                                var id = (m["id"] ?? m["name"] ?? "").ToString();
                                if (id.Length > 0) models.Add(id);
                            }
                        }
                        var gms = root["models"] as JArray;
                        if (gms != null)
                        {
                            foreach (var m in gms)
                            {
                                // 只留能对话的：Gemini 会把 embedding / aqa 之类一起列出来
                                var methods = m["supportedGenerationMethods"] as JArray;
                                if (methods != null)
                                {
                                    var canChat = false;
                                    foreach (var x in methods)
                                        if ((x ?? "").ToString().IndexOf("generateContent", StringComparison.OrdinalIgnoreCase) >= 0)
                                            canChat = true;
                                    if (!canChat) continue;
                                }
                                var name = (m["name"] ?? "").ToString();
                                if (name.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                                    name = name.Substring(7);
                                if (name.Length > 0) models.Add(name);
                            }
                        }
                    }
                    catch { }

                    result["ok"] = true;
                    result["models"] = models;
                    return result;
                }
            }
            catch (TaskCanceledException)
            {
                result["ok"] = false;
                result["error"] = "连接超时：检查网络/代理，或把超时时间调大。";
                return result;
            }
            catch (Exception ex)
            {
                result["ok"] = false;
                result["error"] = "连接失败：" + ex.Message;
                return result;
            }
        }

        /// <summary>把 URL 里的 key/密钥参数抹掉再交给界面或日志。</summary>
        private static string MaskUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            return System.Text.RegularExpressions.Regex.Replace(
                url, @"([?&](?:key|api_key|api-key|access_token)=)[^&]*",
                "$1***", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        private static string Explain(int status)
        {
            switch (status)
            {
                case 401:
                case 403:
                    return "服务商不认这个 Key（HTTP " + status + "）。格式没问题也不代表有效："
                         + "可能复制时错了字符、Key 已被删除、或 Key 属于另一个账号。"
                         + "请用控制台的「复制」按钮重新取一次。";
                case 402:
                    return "账户余额不足（HTTP 402）。";
                case 429:
                    return "触发限流（HTTP 429），稍后再试。";
                default:
                    if (status >= 500) return "服务商侧故障（HTTP " + status + "），不是配置问题。";
                    return "请求被拒绝（HTTP " + status + "）。";
            }
        }

        private static string Truncate(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length <= n ? s : s.Substring(0, n) + "…";
        }
    }
}
