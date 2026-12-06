using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CadAi.Core
{
    public sealed class HttpRequest
    {
        public string Method;
        public string Path;
        public string Query;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] BodyBytes = new byte[0];

        public string Body
        {
            get { return BodyBytes.Length == 0 ? "" : Encoding.UTF8.GetString(BodyBytes); }
        }
    }

    public sealed class HttpResponse
    {
        public int Status = 200;
        public string ContentType = "application/json; charset=utf-8";
        public byte[] BodyBytes = new byte[0];

        /// <summary>
        /// 设置后走流式输出（SSE）。此时不写 Content-Length，连接在回调结束后关闭。
        /// </summary>
        public Action<Stream> StreamBody;

        public static HttpResponse Json(string json)
        {
            return new HttpResponse
            {
                ContentType = "application/json; charset=utf-8",
                BodyBytes = Encoding.UTF8.GetBytes(json ?? "")
            };
        }

        public static HttpResponse Text(string text, string contentType = "text/plain; charset=utf-8")
        {
            return new HttpResponse
            {
                ContentType = contentType,
                BodyBytes = Encoding.UTF8.GetBytes(text ?? "")
            };
        }
    }

    /// <summary>
    /// 极简 loopback HTTP 服务。
    /// 不用 HttpListener 的原因：HttpListener 在非管理员账户下需要预先 netsh 注册 URL ACL，
    /// 而插件不能要求用户提权。TcpListener 裸写没有这个限制。
    /// 只支持本地短连接（Connection: close），够聊天面板用了。
    /// </summary>
    public sealed class MiniHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<HttpRequest, HttpResponse> _handler;
        private volatile bool _running;

        public int Port { get; private set; }
        public string Url { get { return "http://127.0.0.1:" + Port + "/"; } }

        public MiniHttpServer(int port, Func<HttpRequest, HttpResponse> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, port);
        }

        public void Start()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _running = true;
            Task.Run(new Func<Task>(AcceptLoop));
        }

        private async Task AcceptLoop()
        {
            while (_running)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                var c = client;
                _ = Task.Run(() => HandleClient(c));
            }
        }

        private void HandleClient(TcpClient client)
        {
            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    client.ReceiveTimeout = 30000;
                    client.SendTimeout = 600000;

                    using (var ns = client.GetStream())
                    {
                        HttpRequest req;
                        try { req = ReadRequest(ns); }
                        catch { return; }
                        if (req == null) return;

                        if (string.Equals(req.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
                        {
                            WriteHead(ns, 204, null, 0, true);
                            return;
                        }

                        HttpResponse resp;
                        try
                        {
                            resp = _handler(req) ?? new HttpResponse { Status = 404, BodyBytes = Encoding.UTF8.GetBytes("{\"error\":\"not found\"}") };
                        }
                        catch (Exception ex)
                        {
                            resp = HttpResponse.Json("{\"error\":" + EscapeJson(ex.Message) + "}");
                            resp.Status = 500;
                        }

                        if (resp.StreamBody != null)
                        {
                            WriteHead(ns, resp.Status, resp.ContentType, -1, true);
                            try { resp.StreamBody(ns); }
                            catch (IOException) { /* 前端断开，正常 */ }
                            catch (Exception) { /* 流已断，忽略 */ }
                        }
                        else
                        {
                            var body = resp.BodyBytes ?? new byte[0];
                            WriteHead(ns, resp.Status, resp.ContentType, body.Length, false);
                            if (body.Length > 0) ns.Write(body, 0, body.Length);
                        }
                        ns.Flush();
                    }
                }
            }
            catch
            {
                // 单个连接失败不能影响服务
            }
        }

        private static void WriteHead(Stream s, int status, string contentType, int contentLength, bool chunkless)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(StatusText(status)).Append("\r\n");
            sb.Append("Cache-Control: no-store\r\n");
            // 刻意不发 Access-Control-Allow-Origin：
            // 面板与本服务同源，不需要 CORS；发了 * 反而等于允许任意网页跨源调用
            // （包括 /api/tool 这种能直接读写图纸的接口）。
            sb.Append("Connection: close\r\n");
            if (contentType != null && status != 204)
                sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
            if (!chunkless)
                sb.Append("Content-Length: ").Append(contentLength).Append("\r\n");
            sb.Append("\r\n");
            var b = Encoding.UTF8.GetBytes(sb.ToString());
            s.Write(b, 0, b.Length);
            s.Flush();
        }

        private static string StatusText(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 202: return "Accepted";
                case 204: return "No Content";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 403: return "Forbidden";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                case 500: return "Internal Server Error";
                default: return "OK";
            }
        }

        private static HttpRequest ReadRequest(Stream ns)
        {
            var buf = new MemoryStream();
            var tmp = new byte[8192];
            var marker = new byte[] { 13, 10, 13, 10 };
            int headerEnd = -1;

            while (headerEnd < 0)
            {
                int n = ns.Read(tmp, 0, tmp.Length);
                if (n <= 0) return null;
                buf.Write(tmp, 0, n);
                headerEnd = IndexOf(buf.GetBuffer(), (int)buf.Length, marker);
                if (buf.Length > 8 * 1024 * 1024) return null;
            }

            var all = buf.ToArray();
            var headText = Encoding.UTF8.GetString(all, 0, headerEnd);
            var lines = headText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return null;

            var parts = lines[0].Split(' ');
            if (parts.Length < 2) return null;

            var req = new HttpRequest { Method = parts[0] };
            var target = parts[1];
            var q = target.IndexOf('?');
            if (q >= 0)
            {
                req.Path = target.Substring(0, q);
                req.Query = target.Substring(q + 1);
            }
            else
            {
                req.Path = target;
                req.Query = "";
            }

            for (int i = 1; i < lines.Length; i++)
            {
                var idx = lines[i].IndexOf(':');
                if (idx <= 0) continue;
                var k = lines[i].Substring(0, idx).Trim();
                var v = lines[i].Substring(idx + 1).Trim();
                req.Headers[k] = v;
            }

            int contentLength = 0;
            string cl;
            if (req.Headers.TryGetValue("Content-Length", out cl)) int.TryParse(cl, out contentLength);
            if (contentLength < 0) contentLength = 0;

            // 头有 8MB 上限，body 以前没有：Content-Length 给 2GB 就直接 OOM。
            // 32MB 够覆盖图纸内嵌数据与超长文本，再大的一律拒。
            const int MaxBody = 32 * 1024 * 1024;
            if (contentLength > MaxBody) return null;

            var body = new byte[contentLength];
            int already = all.Length - (headerEnd + 4);
            int copied = Math.Min(already, contentLength);
            if (copied > 0) Array.Copy(all, headerEnd + 4, body, 0, copied);
            while (copied < contentLength)
            {
                int n = ns.Read(body, copied, contentLength - copied);
                if (n <= 0) break;
                copied += n;
            }

            req.BodyBytes = body;
            return req;
        }

        private static int IndexOf(byte[] data, int len, byte[] pattern)
        {
            for (int i = 0; i <= len - pattern.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < pattern.Length; j++)
                {
                    if (data[i + j] != pattern[j]) { ok = false; break; }
                }
                if (ok) return i;
            }
            return -1;
        }

        public static string EscapeJson(string s)
        {
            if (s == null) return "\"\"";
            var sb = new StringBuilder("\"");
            foreach (var ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 32) sb.Append("\\u").Append(((int)ch).ToString("x4"));
                        else sb.Append(ch);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        public void Dispose()
        {
            _running = false;
            try { _listener.Stop(); } catch { }
        }
    }
}
