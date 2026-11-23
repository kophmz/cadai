using System;
using System.IO;
using System.Text;
using CadAi.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 插件生命周期内的服务宿主：只负责把 UI/HTTP 服务拉起来和停掉。
    /// 单独成类，避免 Plugin.Initialize 的 JIT 提前触碰到 CadAi.Core 的类型。
    ///
    /// 除了启服务，还负责写「运行时描述文件」——外部主代理靠它发现端口和令牌：
    ///   <包根>\users\runtime.json（兜底时 %LOCALAPPDATA%\CadAI\runtime.json）
    /// 端口每次启动都可能变、令牌每次随机，靠人去抄不现实。
    /// </summary>
    internal static class CadHost
    {
        private static readonly object Sync = new object();
        private static UiServer _server;
        private static string _token;

        public static bool IsRunning
        {
            get { return _server != null; }
        }

        public static string Url
        {
            get
            {
                var s = _server;
                return s == null ? null : s.Url;
            }
        }

        public static string Token { get { return _token; } }

        public static string RuntimePath
        {
            get { return _written.Count > 0 ? _written[0] : PrimaryPath(); }
        }

        private static readonly System.Collections.Generic.List<string> _written =
            new System.Collections.Generic.List<string>();

        /// <summary>首选位置：数据根下的 runtime.json（正常就是 &lt;包根&gt;\users\runtime.json）</summary>
        private static string PrimaryPath()
        {
            try
            {
                var p = DataRoot.RuntimePath;
                if (!string.IsNullOrWhiteSpace(p)) return p;
            }
            catch { }

            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local))
                local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrWhiteSpace(local)) return null;
            return Path.Combine(local, "CadAI", "runtime.json");
        }

        /// <summary>
        /// 描述文件的所有候选位置，按优先级。
        ///
        /// 为什么要多份：外部工具（tools/cadai.py、agent 的 bridge skill）靠这个文件
        /// 发现端口和令牌，而它不知道用户的包放在哪个盘。所以除了数据根那一份，
        /// 还要在每台机器都有的固定位置留一份**只用于发现**的镜像：
        ///
        ///   1. &lt;数据根&gt;\runtime.json              正本，跟着包走
        ///   2. %LOCALAPPDATA%\CadAI\runtime.json   每机固定路径，纯发现用（这个目录
        ///                                          本来就放 WebView2 缓存，不是用户数据）
        ///   3. %TEMP%\cadai_runtime.json           兜底（受限令牌下前两个可能都写不进去）
        ///
        /// 刻意不再写 %APPDATA%\CadAI\runtime.json：那个目录已经从数据链路上摘掉，
        /// 留一份过期的端口/令牌在里面只会让工具连到死端口。
        /// </summary>
        private static System.Collections.Generic.IEnumerable<string> RuntimePaths()
        {
            var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. 数据根（正本）
            string primary = null;
            try { primary = DataRoot.RuntimePath; } catch { }
            if (!string.IsNullOrWhiteSpace(primary))
            {
                string full = null;
                try { full = Path.GetFullPath(primary); } catch { }
                if (full != null && seen.Add(full)) yield return full;
            }

            // 2. 每机固定的发现入口
            var locals = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetEnvironmentVariable("LOCALAPPDATA")
            };
            foreach (var root in locals)
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                string full;
                try { full = Path.GetFullPath(Path.Combine(root, "CadAI", "runtime.json")); }
                catch { continue; }
                if (seen.Add(full)) yield return full;
            }

            // 3. 临时目录兜底
            string temp;
            try { temp = Path.Combine(Path.GetTempPath(), "cadai_runtime.json"); }
            catch { temp = null; }
            if (!string.IsNullOrEmpty(temp) && seen.Add(temp)) yield return temp;
        }

        public static string Start()
        {
            lock (Sync)
            {
                if (_server != null) return _server.Url;

                var cfg = AppConfig.Load();
                var token = ResolveToken(cfg);
                UiServer server = null;

                try
                {
                    server = new UiServer(cfg, new AcadToolHost(), cfg.port, token, BuildInfo());
                    server.Start();
                }
                catch (Exception)
                {
                    // 指定端口被占用时退回自动分配
                    if (server != null) { try { server.Dispose(); } catch { } }
                    server = new UiServer(cfg, new AcadToolHost(), 0, token, BuildInfo());
                    server.Start();
                }

                _server = server;
                _token = token;
                WriteRuntime(server, token);
                return server.Url;
            }
        }

        public static void Stop()
        {
            lock (Sync)
            {
                if (_server == null) return;
                try { _server.Dispose(); } catch { }
                _server = null;
                _token = null;

                // 三个候选位置都清掉，避免留下过期的端口/令牌骗到下一次启动
                foreach (var p in RuntimePaths())
                {
                    try { if (File.Exists(p)) File.Delete(p); } catch { }
                }
                _written.Clear();
            }
        }

        /// <summary>
        /// 令牌来源：环境变量 CADAI_TOKEN > 配置 api_token > 每次随机。
        /// 默认随机，配置文件留空即可；固定令牌只适合"主代理长期挂同一份配置"的场景。
        /// </summary>
        private static string ResolveToken(AppConfig cfg)
        {
            var env = Environment.GetEnvironmentVariable("CADAI_TOKEN");
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

            if (!string.IsNullOrWhiteSpace(cfg.api_token)) return cfg.api_token.Trim();

            var bytes = new byte[24];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
                rng.GetBytes(bytes);

            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private static void WriteRuntime(UiServer server, string token)
        {
            _written.Clear();

            JObject o;
            try
            {
                o = new JObject
                {
                    ["url"] = server.Url,
                    ["base"] = server.BaseUrl,
                    ["port"] = server.Port,
                    ["token"] = token,
                    ["pid"] = System.Diagnostics.Process.GetCurrentProcess().Id,
                    ["version"] = BuildInfo(),
                    ["started_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    // data_root 报真实物理路径，data_root_link 是联接名（两者等价）。
                    // 用 install-autoload.bat（联接安装）时前者才能真正告诉用户"数据在 E 盘"。
                    // 不再输出 appdata 字段：%APPDATA%\CadAI 已从数据链路上摘掉，
                    // 留一个看似"数据目录"的字段只会误导后来的人。
                    ["data_root"] = DataRoot.RealDir,
                    ["data_root_link"] = DataRoot.Dir,
                    ["data_mode"] = DataRoot.Mode,
                    ["api"] = new JObject
                    {
                        ["tools"] = "/api/tools",
                        ["invoke"] = "/api/tool",
                        ["chat"] = "/api/chat",
                        ["config"] = "/api/config"
                    },
                    ["auth"] = "请求头 X-CadAI-Token: <token>（或 ?token=<token>）",
                    ["usage"] = "GET /api/tools 取清单；POST /api/tool {\"name\":\"get_drawing_info\",\"args\":{}} 直接执行。"
                };
            }
            catch (Exception ex)
            {
                LogRuntime("构造描述内容失败：" + ex.Message);
                return;
            }

            var errors = new StringBuilder();

            foreach (var path in RuntimePaths())
            {
                try
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(path, o.ToString(Formatting.Indented), new UTF8Encoding(false));
                    _written.Add(path);
                }
                catch (Exception ex)
                {
                    errors.AppendLine(path + " -> " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            if (errors.Length > 0) LogRuntime("以下位置写入失败：\r\n" + errors);
            if (_written.Count == 0) LogRuntime("所有位置都写失败，主代理将无法发现本实例");
        }

        /// <summary>写失败不要静默：落到 %TEMP%\cadai_runtime.log，否则只能靠猜。</summary>
        private static void LogRuntime(string text)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "cadai_runtime.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text + Environment.NewLine);
            }
            catch { }
        }

        private static string BuildInfo()
        {
            try
            {
                var self = typeof(CadHost).Assembly;
                var built = File.GetLastWriteTime(self.Location);
                return "v" + self.GetName().Version + " (build " + built.ToString("MM-dd HH:mm") + ")";
            }
            catch { return ""; }
        }

    }
}
