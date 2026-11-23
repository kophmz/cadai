using System;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// 视觉能力"实测结论"的缓存。
    ///
    /// 为什么需要它：
    ///   · ModelCaps 只能按模型名猜，厂商又会悄悄改能力 —— deepseek-flash 就是反例，
    ///     名单里写着纯文本，实测收图后能准确说出随机颜色。
    ///   · "试一张图"是真发一张图去验证的，结论最可靠，没理由每点一次就重新跑一遍请求。
    ///
    /// 键用 protocol + endpoint + model：同一个模型名挂在不同网关下，能力可能不一样，
    /// 只按模型名缓存会串。只存 yes / no，unknown 不入库（别把"没测出来"固化成结论）。
    /// 落盘在 vision.json，跟 config.json 同目录（users\ 或兜底目录），
    /// 与 config.json 分开，避免污染用户手改的配置。
    /// </summary>
    public static class VisionCache
    {
        private static readonly object Sync = new object();
        private static JObject _entries;
        private static bool _loaded;

        public static string FilePath
        {
            get
            {
                try
                {
                    var dir = Path.GetDirectoryName(AppConfig.DefaultPath);
                    if (string.IsNullOrEmpty(dir)) dir = Path.GetTempPath();
                    return Path.Combine(dir, "vision.json");
                }
                catch
                {
                    return Path.Combine(Path.GetTempPath(), "cadai-vision.json");
                }
            }
        }

        private static string Key(string protocol, string endpoint, string model)
        {
            var e = (endpoint ?? "").Trim().TrimEnd('/').ToLowerInvariant();
            return LlmProtocol.Normalize(protocol) + "|" + e + "|" + (model ?? "").Trim().ToLowerInvariant();
        }

        private static JObject Entries()
        {
            if (_loaded && _entries != null) return _entries;
            lock (Sync)
            {
                if (_loaded && _entries != null) return _entries;

                _entries = new JObject();
                try
                {
                    var p = FilePath;
                    if (File.Exists(p))
                    {
                        var root = JObject.Parse(File.ReadAllText(p, Encoding.UTF8));
                        var e = root["entries"] as JObject;
                        if (e != null) _entries = e;
                    }
                }
                catch { }
                _loaded = true;
                return _entries;
            }
        }

        /// <summary>有实测结论就返回它，否则返回 fallback（通常是 ModelCaps 的猜测）。</summary>
        public static string Or(string protocol, string endpoint, string model, string fallback)
        {
            var v = Get(protocol, endpoint, model);
            return v.Length > 0 ? v : fallback;
        }

        /// <summary>yes / no / 空（空表示没实测过）。</summary>
        public static string Get(string protocol, string endpoint, string model)
        {
            try
            {
                var e = Entries()[Key(protocol, endpoint, model)] as JObject;
                var v = e == null ? "" : (e["vision"] ?? "").ToString();
                return (v == ModelCaps.Yes || v == ModelCaps.No) ? v : "";
            }
            catch { return ""; }
        }

        public static void Set(string protocol, string endpoint, string model, string vision)
        {
            if (vision != ModelCaps.Yes && vision != ModelCaps.No) return;

            lock (Sync)
            {
                try
                {
                    Entries()[Key(protocol, endpoint, model)] = new JObject
                    {
                        ["vision"] = vision,
                        ["model"] = model,
                        ["endpoint"] = endpoint,
                        ["at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
                    };

                    var root = new JObject { ["version"] = 1, ["entries"] = _entries };
                    var p = FilePath;
                    var dir = Path.GetDirectoryName(p);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                    // 先写临时文件再替换，避免写一半断电留下坏 JSON
                    var tmp = p + ".tmp";
                    File.WriteAllText(tmp, root.ToString(), Encoding.UTF8);
                    if (File.Exists(p)) File.Delete(p);
                    File.Move(tmp, p);
                }
                catch { }
            }
        }
    }
}
