using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// 三种真实存在的对话协议，不再假装全世界都是 OpenAI 兼容：
    ///   openai    —— /chat/completions（DeepSeek、通义千问兼容模式、智谱 v4、Kimi、MiniMax、腾讯、vLLM/Ollama…）
    ///   anthropic —— /v1/messages（x-api-key + anthropic-version，content 是 blocks，工具用 tool_use/tool_result）
    ///   gemini    —— /v1beta/models/{model}:generateContent（x-goog-api-key，contents/parts，工具用 functionDeclarations）
    ///
    /// 对外只认一件事：**内部消息永远是 OpenAI 形状**。这里是唯一的翻译层，
    /// 进来时把 OpenAI 形状翻译成各家协议，出去时把各家响应翻译回 OpenAI 形状，
    /// 这样 ChatSession / 工具循环一行都不用改。
    /// </summary>
    public static class LlmProtocol
    {
        public const string OpenAi = "openai";
        public const string Anthropic = "anthropic";
        public const string Gemini = "gemini";

        /// <summary>把配置里五花八门的写法归一。</summary>
        public static string Normalize(string raw)
        {
            var s = (raw ?? "").Trim().ToLowerInvariant();
            if (s.Length == 0) return OpenAi;

            if (s == Anthropic || s == "claude" || s == "anthropic-messages" || s == "messages")
                return Anthropic;
            if (s == Gemini || s == "google" || s == "google-gemini" || s == "generatecontent")
                return Gemini;
            return OpenAi;
        }

        /// <summary>没写协议时按端点猜，让老配置也能对上。</summary>
        public static string GuessFromUrl(string url)
        {
            var u = (url ?? "").ToLowerInvariant();
            if (u.IndexOf("anthropic.com", StringComparison.Ordinal) >= 0) return Anthropic;
            if (u.IndexOf("generativelanguage.googleapis.com", StringComparison.Ordinal) >= 0) return Gemini;
            if (u.IndexOf(":generatecontent", StringComparison.Ordinal) >= 0) return Gemini;
            return OpenAi;
        }

        public static string ProtocolOf(LlmEndpoint ep)
        {
            if (ep == null) return OpenAi;
            if (!string.IsNullOrWhiteSpace(ep.Protocol)) return Normalize(ep.Protocol);
            return GuessFromUrl(ep.Endpoint);
        }

        public static string DisplayName(string protocol)
        {
            switch (Normalize(protocol))
            {
                case Anthropic: return "Anthropic Messages";
                case Gemini: return "Google Gemini";
                default: return "OpenAI 兼容";
            }
        }

        // ================= URL =================

        public static string BuildUrl(string protocol, string endpoint, string model)
        {
            var b = (endpoint ?? "").Trim().TrimEnd('/');
            if (b.Length == 0) throw new InvalidOperationException("api_endpoint 为空");
            var p = Normalize(protocol);
            var m = (model ?? "").Trim();

            if (p == Anthropic)
            {
                if (b.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)) return b;
                if (b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return b + "/messages";
                return b + "/v1/messages";
            }

            if (p == Gemini)
            {
                if (b.IndexOf(":generateContent", StringComparison.OrdinalIgnoreCase) >= 0) return b;
                if (m.Length == 0) throw new InvalidOperationException("Gemini 必须填模型名（要拼进 URL）");
                var path = "/models/" + Uri.EscapeDataString(m) + ":generateContent";
                if (b.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase)
                    || b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return b + path;
                return b + "/v1beta" + path;
            }

            // OpenAI 兼容：以 /v1 结尾补 /chat/completions，否则补 /v1/chat/completions
            if (b.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return b;
            if (b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return b + "/chat/completions";
            return b + "/v1/chat/completions";
        }

        public static void ApplyHeaders(HttpRequestMessage req, string protocol, string apiKey)
        {
            var p = Normalize(protocol);
            if (p == Anthropic)
            {
                req.Headers.TryAddWithoutValidation("x-api-key", apiKey ?? "");
                req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                return;
            }
            if (p == Gemini)
            {
                req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey ?? "");
                return;
            }
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + (apiKey ?? ""));
        }

        // ================= 请求体 =================

        public static JObject BuildBody(string protocol, LlmEndpoint ep, IList<JObject> messages, bool withTools)
        {
            var p = Normalize(protocol);
            if (p == Anthropic) return BuildAnthropic(ep, messages, withTools);
            if (p == Gemini) return BuildGemini(ep, messages, withTools);
            return BuildOpenAi(ep, messages, withTools);
        }

        private static JObject BuildOpenAi(LlmEndpoint ep, IList<JObject> messages, bool withTools)
        {
            var payload = new JObject
            {
                ["model"] = ep.Model,
                ["messages"] = new JArray(messages.ToArray()),
                ["temperature"] = ep.Temperature,
                ["max_tokens"] = ep.MaxTokens,
                ["stream"] = false
            };

            if (withTools)
            {
                // Schemas 已经剥掉 x-cadai 扩展字段：那是给宿主自己看的，模型不该看见
                payload["tools"] = ToolCatalog.Schemas;
                payload["tool_choice"] = "auto";
            }

            MergeExtraBody(payload, ep.ExtraBody);

            // DashScope 兼容模式：Qwen3 系列在 stream=false 时必须显式关思考，否则 400
            if (!string.IsNullOrEmpty(ep.Endpoint)
                && ep.Endpoint.IndexOf("dashscope", StringComparison.OrdinalIgnoreCase) >= 0
                && payload["enable_thinking"] == null)
            {
                payload["enable_thinking"] = false;
            }

            return payload;
        }

        private static JObject BuildAnthropic(LlmEndpoint ep, IList<JObject> messages, bool withTools)
        {
            var sys = new List<string>();
            var turns = NormalizeTurns(messages, "assistant");

            var arr = new JArray();
            foreach (var t in turns)
            {
                if (t.Role == "system") { if (t.Text.Length > 0) sys.Add(t.Text); continue; }

                var blocks = new JArray();
                if (t.Text.Length > 0) blocks.Add(new JObject { ["type"] = "text", ["text"] = t.Text });
                foreach (var img in t.Images) blocks.Add(ToAnthropicImage(img));

                foreach (var call in t.ToolCalls)
                {
                    blocks.Add(new JObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = call.Id,
                        ["name"] = call.Name,
                        ["input"] = ParseArgs(call.Arguments)
                    });
                }

                foreach (var res in t.ToolResults)
                {
                    blocks.Add(new JObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = res.Id,
                        ["content"] = res.Text
                    });
                }

                // Anthropic 不接受空 content
                if (blocks.Count == 0) blocks.Add(new JObject { ["type"] = "text", ["text"] = "…" });

                arr.Add(new JObject
                {
                    ["role"] = t.Role == "assistant" ? "assistant" : "user",
                    ["content"] = blocks
                });
            }

            if (arr.Count == 0)
                arr.Add(new JObject
                {
                    ["role"] = "user",
                    ["content"] = new JArray { new JObject { ["type"] = "text", ["text"] = "…" } }
                });

            var payload = new JObject
            {
                ["model"] = ep.Model,
                ["max_tokens"] = ep.MaxTokens > 0 ? ep.MaxTokens : 4096,
                ["temperature"] = ep.Temperature,
                ["messages"] = arr
            };
            if (sys.Count > 0) payload["system"] = string.Join("\n\n", sys.ToArray());

            if (withTools)
            {
                var tools = new JArray();
                foreach (var t in OpenAiTools())
                {
                    var fn = t["function"] as JObject;
                    if (fn == null) continue;
                    tools.Add(new JObject
                    {
                        ["name"] = fn["name"],
                        ["description"] = fn["description"],
                        ["input_schema"] = fn["parameters"] ?? new JObject { ["type"] = "object", ["properties"] = new JObject() }
                    });
                }
                if (tools.Count > 0) payload["tools"] = tools;
            }

            MergeExtraBody(payload, ep.ExtraBody);
            return payload;
        }

        private static JObject BuildGemini(LlmEndpoint ep, IList<JObject> messages, bool withTools)
        {
            var sys = new List<string>();
            var turns = NormalizeTurns(messages, "model");

            var contents = new JArray();
            foreach (var t in turns)
            {
                if (t.Role == "system") { if (t.Text.Length > 0) sys.Add(t.Text); continue; }

                var parts = new JArray();
                if (t.Text.Length > 0) parts.Add(new JObject { ["text"] = t.Text });

                foreach (var img in t.Images) parts.Add(ToGeminiPart(img));

                foreach (var call in t.ToolCalls)
                {
                    parts.Add(new JObject
                    {
                        ["functionCall"] = new JObject
                        {
                            ["name"] = call.Name,
                            ["args"] = ParseArgs(call.Arguments)
                        }
                    });
                }

                foreach (var res in t.ToolResults)
                {
                    parts.Add(new JObject
                    {
                        ["functionResponse"] = new JObject
                        {
                            ["name"] = res.Name,
                            ["response"] = new JObject { ["result"] = res.Text }
                        }
                    });
                }

                if (parts.Count == 0) parts.Add(new JObject { ["text"] = "…" });

                contents.Add(new JObject
                {
                    ["role"] = t.Role == "assistant" ? "model" : "user",
                    ["parts"] = parts
                });
            }

            var gen = new JObject
            {
                ["temperature"] = ep.Temperature,
                ["maxOutputTokens"] = ep.MaxTokens > 0 ? ep.MaxTokens : 8192
            };

            var payload = new JObject
            {
                ["contents"] = contents,
                ["generationConfig"] = gen
            };
            if (sys.Count > 0)
                payload["systemInstruction"] = new JObject
                {
                    ["parts"] = new JArray { new JObject { ["text"] = string.Join("\n\n", sys.ToArray()) } }
                };

            if (withTools)
            {
                var decls = new JArray();
                foreach (var t in OpenAiTools())
                {
                    var fn = t["function"] as JObject;
                    if (fn == null) continue;
                    decls.Add(new JObject
                    {
                        ["name"] = fn["name"],
                        ["description"] = fn["description"],
                        ["parameters"] = GeminiSchema(fn["parameters"] as JObject)
                    });
                }
                if (decls.Count > 0)
                    payload["tools"] = new JArray { new JObject { ["functionDeclarations"] = decls } };
            }

            MergeExtraBody(payload, ep.ExtraBody);
            return payload;
        }

        // ================= 响应解析（统一翻回 OpenAI 形状） =================

        public static JObject ParseResponse(string protocol, string body, string label)
        {
            var p = Normalize(protocol);
            JObject root;
            try { root = JObject.Parse(body); }
            catch (Exception)
            {
                throw new LlmException(Tag(label) + "响应不是合法 JSON：" + Truncate(body, 300), 200, body);
            }

            JObject msg;
            if (p == Anthropic) msg = ParseAnthropic(root, body, label);
            else if (p == Gemini) msg = ParseGemini(root, body, label);
            else msg = ParseOpenAi(root, body, label);

            AttachUsage(msg, p, root);
            return msg;
        }

        /// <summary>
        /// 把各家的 usage 归一成 <c>_usage {prompt, completion, cache_hit, cache_miss}</c> 挂在消息上。
        ///
        /// 为什么必须记：CADAI 的 system 提示词刻意排成"逐字节稳定"就是为了吃前缀缓存
        /// （实测命中能把 prefill 从 2176 token 降到 0 重算）。没有这个数字，改提示词
        /// 就只能靠"感觉快了/慢了"判断有没有破坏缓存。
        ///
        /// 缺字段一律留 <c>null</c>：**null 是"供应商没说"，0 是"说了、命中 0"**，
        /// 界面靠这个区分"不显示用量"和"显示 0"。
        /// </summary>
        private static void AttachUsage(JObject msg, string protocol, JObject root)
        {
            if (msg == null || root == null) return;

            JObject source;
            string promptKey, completionKey, hitKey, missKey = null;

            if (protocol == Anthropic)
            {
                // Anthropic：input/output_tokens，缓存命中的部分单独给 cache_read_input_tokens
                source = root["usage"] as JObject;
                promptKey = "input_tokens";
                completionKey = "output_tokens";
                hitKey = "cache_read_input_tokens";
            }
            else if (protocol == Gemini)
            {
                source = root["usageMetadata"] as JObject;
                promptKey = "promptTokenCount";
                completionKey = "candidatesTokenCount";
                hitKey = "cachedContentTokenCount";
            }
            else
            {
                source = root["usage"] as JObject;
                promptKey = "prompt_tokens";
                completionKey = "completion_tokens";
                hitKey = "prompt_cache_hit_tokens";
                missKey = "prompt_cache_miss_tokens";
            }

            if (source == null) return;

            var prompt = ReadLong(source, promptKey);
            var completion = ReadLong(source, completionKey);
            var hit = ReadLong(source, hitKey);
            var miss = ReadLong(source, missKey);

            if (prompt == null && completion == null && hit == null && miss == null) return;

            msg["_usage"] = new JObject
            {
                ["prompt"] = prompt == null ? JValue.CreateNull() : new JValue(prompt.Value),
                ["completion"] = completion == null ? JValue.CreateNull() : new JValue(completion.Value),
                ["cache_hit"] = hit == null ? JValue.CreateNull() : new JValue(hit.Value),
                ["cache_miss"] = miss == null ? JValue.CreateNull() : new JValue(miss.Value),
            };
        }

        /// <summary>读一个数值字段。字段缺失或不是数字都返回 null，不抛。</summary>
        private static long? ReadLong(JObject source, string key)
        {
            if (source == null || string.IsNullOrEmpty(key)) return null;

            var token = source[key];
            if (token == null || token.Type == JTokenType.Null) return null;

            long value;
            return long.TryParse(token.ToString(), out value) ? value : (long?)null;
        }

        private static JObject ParseOpenAi(JObject root, string body, string label)
        {
            var choices = root["choices"] as JArray;
            if (choices == null || choices.Count == 0)
                throw new LlmException(Tag(label) + "响应里没有 choices：" + Truncate(body, 300), 200, body);

            var msg = choices[0]["message"] as JObject;
            if (msg == null)
                throw new LlmException(Tag(label) + "响应里没有 message：" + Truncate(body, 300), 200, body);

            msg["_finish_reason"] = choices[0]["finish_reason"];
            return msg;
        }

        private static JObject ParseAnthropic(JObject root, string body, string label)
        {
            if (root["type"] != null && (root["type"].ToString() == "error" || root["error"] != null))
            {
                var em = root["error"] == null ? body : root["error"].ToString(Formatting.None);
                throw new LlmException(Tag(label) + "Anthropic 返回错误：" + Truncate(em, 400), 200, body);
            }

            var blocks = root["content"] as JArray;
            if (blocks == null)
                throw new LlmException(Tag(label) + "响应里没有 content：" + Truncate(body, 300), 200, body);

            var sb = new StringBuilder();
            var calls = new JArray();

            foreach (var b in blocks)
            {
                var type = (b["type"] ?? "").ToString();
                if (type == "text")
                {
                    sb.Append((b["text"] ?? "").ToString());
                }
                else if (type == "tool_use")
                {
                    calls.Add(new JObject
                    {
                        ["id"] = (b["id"] ?? "").ToString(),
                        ["type"] = "function",
                        ["function"] = new JObject
                        {
                            ["name"] = (b["name"] ?? "").ToString(),
                            ["arguments"] = (b["input"] ?? new JObject()).ToString(Formatting.None)
                        }
                    });
                }
            }

            var msg = new JObject { ["role"] = "assistant", ["content"] = sb.ToString() };
            if (calls.Count > 0) msg["tool_calls"] = calls;

            var stop = (root["stop_reason"] ?? "").ToString();
            msg["_finish_reason"] = stop == "tool_use" ? "tool_calls"
                : (stop == "max_tokens" ? "length" : stop);
            return msg;
        }

        private static JObject ParseGemini(JObject root, string body, string label)
        {
            if (root["error"] != null)
                throw new LlmException(Tag(label) + "Gemini 返回错误：" + Truncate(root["error"].ToString(Formatting.None), 400), 200, body);

            var cands = root["candidates"] as JArray;
            if (cands == null || cands.Count == 0)
            {
                var fb = root["promptFeedback"] == null
                    ? Truncate(body, 300)
                    : root["promptFeedback"].ToString(Formatting.None);
                throw new LlmException(Tag(label) + "响应里没有 candidates（可能被安全策略拦了）：" + Truncate(fb, 300), 200, body);
            }

            var parts = cands[0]["content"] == null ? null : cands[0]["content"]["parts"] as JArray;
            var sb = new StringBuilder();
            var calls = new JArray();
            var n = 0;

            if (parts != null)
            {
                foreach (var part in parts)
                {
                    if (part["text"] != null) sb.Append(part["text"].ToString());

                    var fc = part["functionCall"] as JObject;
                    if (fc != null)
                    {
                        var name = (fc["name"] ?? "").ToString();
                        // Gemini 不给调用 id，自己造一个并把名字编进去，回传 functionResponse 时要用
                        calls.Add(new JObject
                        {
                            ["id"] = "g" + (n++) + "#" + name,
                            ["type"] = "function",
                            ["function"] = new JObject
                            {
                                ["name"] = name,
                                ["arguments"] = (fc["args"] ?? new JObject()).ToString(Formatting.None)
                            }
                        });
                    }
                }
            }

            var msg = new JObject { ["role"] = "assistant", ["content"] = sb.ToString() };
            if (calls.Count > 0) msg["tool_calls"] = calls;

            var fr = (cands[0]["finishReason"] ?? "").ToString();
            msg["_finish_reason"] = fr == "MAX_TOKENS" ? "length"
                : (calls.Count > 0 ? "tool_calls" : (fr.Length == 0 ? "stop" : fr.ToLowerInvariant()));
            return msg;
        }

        // ================= 中间表示：把所有协议的消息拍平成「轮」 =================

        private sealed class Turn
        {
            public string Role = "user";
            public string Text = "";
            public List<Tuple<string, string>> Images = new List<Tuple<string, string>>(); // mime, base64 或 url
            public List<ToolCall> ToolCalls = new List<ToolCall>();
            public List<ToolResult> ToolResults = new List<ToolResult>();
        }

        private sealed class ToolCall
        {
            public string Id = "";
            public string Name = "";
            public string Arguments = "{}";
        }

        private sealed class ToolResult
        {
            public string Id = "";
            public string Name = "";
            public string Text = "";
        }

        private static void MergeExtraBody(JObject payload, string extraBody)
        {
            if (string.IsNullOrWhiteSpace(extraBody)) return;
            try
            {
                var extra = JObject.Parse(extraBody);
                foreach (var p in extra.Properties()) payload[p.Name] = p.Value;
            }
            catch (Exception)
            {
                // 配置写错不能让整个对话失败
            }
        }

        private static JArray OpenAiTools()
        {
            try
            {
                // 共享实例，只读不写：x-cadai 已剥掉，三套协议看到的是同一份 schema
                return ToolCatalog.Schemas;
            }
            catch (Exception)
            {
                return new JArray();
            }
        }

        /// <summary>
        /// 把 OpenAI 形状的 messages 拍平成轮次：
        ///   - system 单独抽出来
        ///   - 相邻同 role 合并（Anthropic 要求 user/assistant 交替，连续 tool 结果要并进一条 user）
        ///   - tool 消息变成 tool_result，挂在一条 user 轮里
        ///   - tool_call_id 为 "gN#name" 时能反解出工具名（Gemini 用）
        /// </summary>
        private static List<Turn> NormalizeTurns(IList<JObject> messages, string assistantRole)
        {
            var turns = new List<Turn>();

            foreach (var raw in messages)
            {
                var role = (raw["role"] ?? "").ToString().Trim().ToLowerInvariant();

                if (role == "system")
                {
                    var t0 = new Turn { Role = "system", Text = TextOf(raw["content"]) };
                    turns.Add(t0);
                    continue;
                }

                if (role == "tool")
                {
                    var id = (raw["tool_call_id"] ?? "").ToString();
                    var res = new ToolResult
                    {
                        Id = id,
                        Name = NameFromToolId(raw, id),
                        Text = TextOf(raw["content"])
                    };

                    var last = turns.Count > 0 ? turns[turns.Count - 1] : null;
                    if (last != null && last.Role == "user" && last.ToolResults.Count > 0)
                    {
                        last.ToolResults.Add(res);
                    }
                    else
                    {
                        var t = new Turn { Role = "user" };
                        t.ToolResults.Add(res);
                        turns.Add(t);
                    }
                    continue;
                }

                var turn = new Turn { Role = role == "assistant" ? "assistant" : "user" };

                var content = raw["content"];
                if (content != null && content.Type != JTokenType.Null)
                {
                    if (content.Type == JTokenType.String)
                    {
                        turn.Text = content.ToString();
                    }
                    else if (content is JArray)
                    {
                        foreach (var part in (JArray)content)
                        {
                            var type = (part["type"] ?? "").ToString();
                            if (type == "text")
                            {
                                turn.Text += (part["text"] ?? "").ToString();
                            }
                            else if (type == "image_url")
                            {
                                var url = part["image_url"] == null ? "" : (part["image_url"]["url"] ?? "").ToString();
                                var parsed = SplitDataUrl(url);
                                if (parsed != null) turn.Images.Add(parsed);
                            }
                        }
                    }
                }

                var calls = raw["tool_calls"] as JArray;
                if (calls != null)
                {
                    foreach (var c in calls)
                    {
                        var fn = c["function"] as JObject;
                        turn.ToolCalls.Add(new ToolCall
                        {
                            Id = (c["id"] ?? "").ToString(),
                            Name = fn == null ? "" : (fn["name"] ?? "").ToString(),
                            Arguments = fn == null || fn["arguments"] == null ? "{}" : fn["arguments"].ToString()
                        });
                    }
                }

                // 相邻同 role 且都不是"纯工具轮"时合并文本，避免 Anthropic 400
                var prev = turns.Count > 0 ? turns[turns.Count - 1] : null;
                if (prev != null && prev.Role == turn.Role && prev.Role != "system"
                    && prev.ToolResults.Count == 0 && turn.ToolResults.Count == 0)
                {
                    prev.Text += turn.Text;
                    prev.Images.AddRange(turn.Images);
                    prev.ToolCalls.AddRange(turn.ToolCalls);
                }
                else
                {
                    turns.Add(turn);
                }
            }

            return turns;
        }

        private static string NameFromToolId(JObject raw, string id)
        {
            var direct = (raw["name"] ?? "").ToString();
            if (direct.Length > 0) return direct;

            var i = (id ?? "").IndexOf('#');
            return i >= 0 && i + 1 < id.Length ? id.Substring(i + 1) : id;
        }

        private static Tuple<string, string> SplitDataUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = url.IndexOf(',');
                if (comma < 0) return null;
                var head = url.Substring(5, comma - 5);
                var semi = head.IndexOf(';');
                var mime = semi >= 0 ? head.Substring(0, semi) : head;
                var data = url.Substring(comma + 1);
                return Tuple.Create(mime.Length == 0 ? "image/png" : mime, data);
            }
            return Tuple.Create("", url);
        }

        private static JObject ToAnthropicImage(Tuple<string, string> img)
        {
            if (img.Item1.Length == 0)
                return new JObject
                {
                    ["type"] = "image",
                    ["source"] = new JObject { ["type"] = "url", ["url"] = img.Item2 }
                };
            return new JObject
            {
                ["type"] = "image",
                ["source"] = new JObject
                {
                    ["type"] = "base64",
                    ["media_type"] = img.Item1,
                    ["data"] = img.Item2
                }
            };
        }

        private static JObject ToGeminiPart(Tuple<string, string> img)
        {
            if (img.Item1.Length == 0)
                return new JObject
                {
                    ["fileData"] = new JObject { ["mimeType"] = "image/png", ["fileUri"] = img.Item2 }
                };
            return new JObject
            {
                ["inlineData"] = new JObject { ["mimeType"] = img.Item1, ["data"] = img.Item2 }
            };
        }

        /// <summary>Gemini 的 function declaration 只认 OpenAPI 子集，把不认识的键剔掉。</summary>
        private static JObject GeminiSchema(JObject schema)
        {
            if (schema == null) return new JObject { ["type"] = "object", ["properties"] = new JObject() };

            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "type", "description", "enum", "required", "properties", "items", "nullable", "format"
            };

            var o = new JObject();
            foreach (var p in schema.Properties())
            {
                if (!allowed.Contains(p.Name)) continue;
                if (p.Name == "properties" && p.Value is JObject)
                {
                    var props = new JObject();
                    foreach (var sub in ((JObject)p.Value).Properties())
                        props[sub.Name] = GeminiSchema(sub.Value as JObject);
                    o["properties"] = props;
                }
                else if (p.Name == "items" && p.Value is JObject)
                {
                    o["items"] = GeminiSchema((JObject)p.Value);
                }
                else
                {
                    var v = p.Value.DeepClone();
                    if (p.Name == "type" && v.Type == JTokenType.String)
                    {
                        var tv = v.ToString().ToLowerInvariant();
                        o["type"] = tv;
                    }
                    else o[p.Name] = v;
                }
            }
            if (o["type"] == null) o["type"] = "object";
            return o;
        }

        private static JObject ParseArgs(string args)
        {
            try
            {
                var t = JToken.Parse(string.IsNullOrWhiteSpace(args) ? "{}" : args);
                var o = t as JObject;
                return o ?? new JObject { ["value"] = t };
            }
            catch (Exception)
            {
                return new JObject { ["_raw"] = args ?? "" };
            }
        }

        private static string TextOf(JToken content)
        {
            if (content == null || content.Type == JTokenType.Null) return "";
            if (content.Type == JTokenType.String) return content.ToString();
            if (content is JArray)
            {
                var sb = new StringBuilder();
                foreach (var p in (JArray)content)
                {
                    if ((p["type"] ?? "").ToString() == "text") sb.Append((p["text"] ?? "").ToString());
                }
                return sb.ToString();
            }
            return content.ToString();
        }

        private static string Tag(string label)
        {
            return string.IsNullOrWhiteSpace(label) ? "" : "（" + label + "）";
        }

        private static string Truncate(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= n ? s : s.Substring(0, n) + "…";
        }
    }
}
