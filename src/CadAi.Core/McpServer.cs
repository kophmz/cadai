using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// MCP（Model Context Protocol）端点 —— 让外部 MCP 客户端（Claude Desktop、Cline、
    /// 各类 agent 框架）把 CadAI 的 35 个工具直接当成自己的工具用，不必再写一遍对接层。
    ///
    /// <para>
    /// **只做 Streamable HTTP 的"无状态同步"形态**：一次 POST 一个 JSON-RPC，直接回 JSON。
    /// 不做 SSE、不做流式、不分配 Mcp-Session-Id —— CAD 工具都是秒级返回，流式没有收益，
    /// 反而要多维护一条长连接和一套会话生命周期。规范允许服务端不分配 session，
    /// 客户端据此就知道了不要带 session id。
    /// </para>
    /// <para>
    /// 工具清单直接复用 <see cref="ToolCatalog.Schemas"/>，**不另建一份**：那份已经剥掉了
    /// <c>x-cadai</c> 扩展字段，形状正好是 MCP 要的 <c>{name, description, inputSchema}</c>
    /// （只差一层从 OpenAI 的 <c>function</c> 包装里取出来）。两份清单必然会漂移，
    /// 而漂移的表现是"面板里有这个工具、MCP 客户端看不到"，极难排查。
    /// </para>
    /// </summary>
    public static class McpServer
    {
        /// <summary>
        /// 我们自己能处理的协议版本，新的在前。
        ///
        /// 回哪个版本由客户端决定：它发上来的在列表里就照原样回（客户端只认自己发的），
        /// 不在列表里则回最新的——此时客户端大概率会断开，这是规范允许的行为，
        /// 比假装支持一个没实现过的版本要诚实。
        /// </summary>
        private static readonly string[] SupportedVersions =
        {
            "2025-06-18", "2025-03-26", "2024-11-05"
        };

        private const string DefaultVersion = "2025-06-18";

        /// <summary>
        /// 处理一条 JSON-RPC 消息。
        /// </summary>
        /// <param name="body">请求体原文。</param>
        /// <param name="execute">执行工具：(名字, 参数) → 工具返回的 JSON 字符串。</param>
        /// <returns>要回给客户端的 JSON；返回 <c>null</c> 表示这是通知、不该有响应体（HTTP 应回 202）。</returns>
        public static string Handle(string body, Func<string, JObject, string> execute)
        {
            JObject rpc;
            try { rpc = JObject.Parse(body ?? ""); }
            catch { return Error(null, -32700, "Parse error：请求体不是合法 JSON"); }

            var id = rpc["id"];
            var method = (rpc["method"] ?? "").ToString();
            var ps = rpc["params"] as JObject ?? new JObject();

            // 没有 id 就是通知（notifications/initialized、notifications/cancelled）。
            // 规范要求服务端不回复，HTTP 上回 202 Accepted 且空体。
            var isNotification = id == null || id.Type == JTokenType.Null;
            if (isNotification && method.StartsWith("notifications/", StringComparison.Ordinal))
                return null;

            switch (method)
            {
                case "initialize":
                    return Result(id, Initialize(ps));

                case "ping":
                    return Result(id, new JObject());

                case "tools/list":
                    return Result(id, new JObject { ["tools"] = BuildTools() });

                case "tools/call":
                    return Result(id, CallTool(ps, execute));

                default:
                    // 通知类方法不认识就直接吞掉，别给客户端抛错（规范允许忽略未知通知）
                    if (isNotification) return null;
                    return Error(id, -32601, "Method not found: " + method);
            }
        }

        private static JObject Initialize(JObject ps)
        {
            var asked = (ps["protocolVersion"] ?? "").ToString();
            var ver = Array.IndexOf(SupportedVersions, asked) >= 0 ? asked : DefaultVersion;

            return new JObject
            {
                ["protocolVersion"] = ver,
                // listChanged=false：工具清单只在插件启动时确定，运行期不会变，
                // 声明 true 却从不发通知，会让客户端一直等一个永远不来的消息。
                ["capabilities"] = new JObject
                {
                    ["tools"] = new JObject { ["listChanged"] = false }
                },
                ["serverInfo"] = new JObject
                {
                    ["name"] = "CadAI",
                    ["version"] = ServerVersion()
                },
                ["instructions"] = "运行在 AutoCAD 内部的 CAD 助手。改图前先查询确认目标；"
                                 + "删除、覆盖、写文件等破坏性操作需要用户明确同意后再带 confirm=true。"
            };
        }

        /// <summary>把 tools.json 的 OpenAI 形状转成 MCP 的 tool 形状。</summary>
        private static JArray BuildTools()
        {
            var arr = new JArray();
            foreach (var item in ToolCatalog.Schemas)
            {
                var fn = item["function"] as JObject;
                if (fn == null) continue;

                var name = (fn["name"] ?? "").ToString();
                if (name.Length == 0) continue;

                var schema = fn["parameters"] as JObject;
                // 没有参数的工具也必须给一个合法的空对象 schema，
                // 某些客户端会因为 inputSchema 缺失直接拒绝整个工具。
                if (schema == null)
                    schema = new JObject { ["type"] = "object", ["properties"] = new JObject() };

                arr.Add(new JObject
                {
                    ["name"] = name,
                    ["description"] = (fn["description"] ?? "").ToString(),
                    ["inputSchema"] = schema.DeepClone()
                });
            }
            return arr;
        }

        private static JObject CallTool(JObject ps, Func<string, JObject, string> execute)
        {
            var name = (ps["name"] ?? "").ToString().Trim();
            if (name.Length == 0)
            {
                // 参数错用 JSON-RPC 错误码；工具执行失败才用 isError —— 两者语义不同，
                // 混在一起会让客户端把"你参数没给"误当成"工具执行出错"。
                return new JObject
                {
                    ["content"] = new JArray { Text("缺少 params.name") },
                    ["isError"] = true
                };
            }

            var args = ps["arguments"] as JObject ?? new JObject();

            string raw;
            try
            {
                raw = execute(name, args);
            }
            catch (Exception ex)
            {
                raw = "{\"error\":" + Quote(ex.Message) + "}";
            }
            if (string.IsNullOrEmpty(raw)) raw = "{}";

            var failed = false;
            try
            {
                var parsed = JObject.Parse(raw);
                failed = parsed["error"] != null;
            }
            catch { /* 不是 JSON 就照原样交回去，别在这里二次包装 */ }

            return new JObject
            {
                ["content"] = new JArray { Text(raw) },
                ["isError"] = failed
            };
        }

        // ---------- JSON-RPC 封装 ----------

        private static JObject Text(string s)
        {
            return new JObject { ["type"] = "text", ["text"] = s ?? "" };
        }

        private static string Result(JToken id, JObject result)
        {
            return new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id == null ? JValue.CreateNull() : id.DeepClone(),
                ["result"] = result
            }.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static string Error(JToken id, int code, string message)
        {
            return new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id == null ? JValue.CreateNull() : id.DeepClone(),
                ["error"] = new JObject { ["code"] = code, ["message"] = message }
            }.ToString(Newtonsoft.Json.Formatting.None);
        }

        private static string Quote(string s)
        {
            return new JValue(s ?? "").ToString(Newtonsoft.Json.Formatting.None);
        }

        private static string ServerVersion()
        {
            try
            {
                var asm = typeof(McpServer).Assembly;
                var v = asm.GetName().Version;
                return v == null ? "0.0.0" : v.ToString();
            }
            catch { return "0.0.0"; }
        }
    }
}
