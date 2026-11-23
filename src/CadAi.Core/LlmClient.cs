using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    public class LlmException : Exception
    {
        public int StatusCode { get; private set; }
        public string ResponseBody { get; private set; }

        public LlmException(string message, int status, string body) : base(message)
        {
            StatusCode = status;
            ResponseBody = body;
        }
    }

    /// <summary>
    /// 一个可以独立发请求的端点档案：端点 + 密钥 + 模型 + 采样参数。
    /// 主模型与视觉模型各持一份，互不干扰 —— 这是多供应商方案的核心。
    /// </summary>
    public sealed class LlmEndpoint
    {
        public string Label = "";       // 供应商名，只用于错误提示
        public string Endpoint = "";
        public string ApiKey = "";
        public string Model = "";

        /// <summary>协议：openai / anthropic / gemini。空则按端点自动判断。</summary>
        public string Protocol = "";

        public int MaxTokens = 8192;
        public double Temperature = 0.2;
        public int TimeoutSec = 300;
        public string ExtraBody = "";

        /// <summary>两个档案是否指向同一个目标（端点 + 密钥 + 模型全同）。</summary>
        public bool SameTargetAs(LlmEndpoint other)
        {
            if (other == null) return false;
            return string.Equals(Norm(Endpoint), Norm(other.Endpoint), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Norm(ApiKey), Norm(other.ApiKey), StringComparison.Ordinal)
                && string.Equals(Norm(Model), Norm(other.Model), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>展示用："通义千问 · qwen-vl-max"。</summary>
        public string Describe()
        {
            var who = string.IsNullOrWhiteSpace(Label) ? "未命名" : Label;
            return who + " · " + (string.IsNullOrWhiteSpace(Model) ? "(未填模型)" : Model);
        }

        private static string Norm(string s) { return (s ?? "").Trim(); }
    }

    /// <summary>
    /// OpenAI 兼容的 /chat/completions 客户端。
    /// base 地址拼接规则与 EAToolCAD 一致：以 /v1 结尾则补 /chat/completions，否则补 /v1/chat/completions。
    /// 只填 base，不要填完整的 completions 地址。
    /// </summary>
    public sealed class LlmClient : IDisposable
    {
        private readonly HttpClient _http;
        private readonly LlmEndpoint _ep;

        public LlmClient(LlmEndpoint endpoint)
        {
            if (endpoint == null) throw new ArgumentNullException("endpoint");

            _ep = endpoint;
            _http = new HttpClient();
            _http.Timeout = TimeSpan.FromSeconds(Math.Max(30, endpoint.TimeoutSec));
        }

        public LlmEndpoint Endpoint { get { return _ep; } }

        public static string BuildUrl(string endpoint)
        {
            return LlmProtocol.BuildUrl(LlmProtocol.OpenAi, endpoint, null);
        }

        public string Url { get { return LlmProtocol.BuildUrl(LlmProtocol.ProtocolOf(_ep), _ep.Endpoint, _ep.Model); } }

        /// <summary>错误信息前面挂上供应商名，多供应商时能一眼看出是哪一家挂了。</summary>
        private string Tag()
        {
            return string.IsNullOrWhiteSpace(_ep.Label) ? "" : "（" + _ep.Label + "）";
        }

        /// <summary>
        /// 发一轮对话，返回 assistant message 的 JObject（可能带 tool_calls）。
        /// 协议差异全压在 LlmProtocol 里，这里只负责发和收。
        /// </summary>
        public async Task<JObject> CompleteAsync(
            IList<JObject> messages,
            bool withTools,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_ep.Endpoint)) throw new LlmException("api_endpoint 为空", 0, null);
            if (string.IsNullOrWhiteSpace(_ep.ApiKey)) throw new LlmException("供应商「" + _ep.Label + "」未配置 API Key", 0, null);
            if (string.IsNullOrWhiteSpace(_ep.Model)) throw new LlmException("模型名为空", 0, null);

            var proto = LlmProtocol.ProtocolOf(_ep);
            var url = LlmProtocol.BuildUrl(proto, _ep.Endpoint, _ep.Model);
            var payload = LlmProtocol.BuildBody(proto, _ep, messages, withTools);

            var req = new HttpRequestMessage(HttpMethod.Post, url);
            LlmProtocol.ApplyHeaders(req, proto, _ep.ApiKey);
            req.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");

            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                throw new LlmException(Tag() + "请求超时。推理型模型处理复杂任务时可能需要更久，请调大 request_timeout_sec。", 0, null);
            }
            catch (Exception ex)
            {
                throw new LlmException(Tag() + "网络请求失败：" + ex.Message, 0, null);
            }

            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                var status = (int)resp.StatusCode;

                // 常见鉴权/额度错误翻译成能直接照做的中文，别把原始 JSON 糊到用户脸上
                if (status == 401 || status == 403)
                    throw new LlmException(
                        Tag() + "API Key 无效或已失效（HTTP " + status + "）。请确认这个 Key 属于「"
                        + _ep.Label + "」，且协议选的是它家真正在用的那套（当前："
                        + LlmProtocol.DisplayName(proto) + "）；再到面板「设置」里更新后保存。",
                        status, body);

                if (status == 402)
                    throw new LlmException(Tag() + "账户余额不足（HTTP 402），请充值后重试。", status, body);

                if (status == 429)
                    throw new LlmException(Tag() + "触发限流或额度上限（HTTP 429），稍等一会儿再试。", status, body);

                if (status == 404)
                    throw new LlmException(
                        Tag() + "端点不存在（HTTP 404）：实际打的是 " + url
                        + "。多数是协议或路径不对（Anthropic 走 /v1/messages、Gemini 走 /v1beta/models/{模型}:generateContent），"
                        + "或把完整 completions 地址当成了 base。",
                        status, body);

                if (status >= 500)
                    throw new LlmException(Tag() + "服务商侧故障（HTTP " + status + "），不是你的配置问题，稍后重试。", status, body);

                throw new LlmException(
                    Tag() + "接口返回 HTTP " + status + "：" + Truncate(body, 400),
                    status, body);
            }

            var msg = LlmProtocol.ParseResponse(proto, body, _ep.Label);
            return msg;
        }

        private static string Truncate(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= n ? s : s.Substring(0, n) + "…";
        }

        public void Dispose()
        {
            _http.Dispose();
        }
    }
}
