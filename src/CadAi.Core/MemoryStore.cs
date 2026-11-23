using System;
using System.IO;
using System.Text;

namespace CadAi.Core
{
    /// <summary>
    /// 长期记忆：一份用户维护的 Markdown 文本，每次请求注入 system prompt。
    ///
    /// 为什么单独存文件而不是塞进 config.json：
    /// 1. 多行文本放 JSON 里转义后不可读，用户根本没法维护；
    /// 2. 用户可能直接编辑这个文件（比如从别处粘贴规范），需要按 mtime 自动重载。
    ///
    /// 为什么注入 system 而不是 user：这段内容每次都要生效，且必须逐字节稳定，
    /// 才能吃满 DeepSeek 的前缀缓存。放 user 里反而会破坏缓存。
    /// </summary>
    public static class MemoryStore
    {
        /// <summary>上限按字符算，约 2000~3000 token。超过就拒绝保存，避免每轮白烧钱。</summary>
        public const int MaxChars = 6000;

        private static readonly object Sync = new object();
        private static string _cache;
        private static DateTime _stamp = DateTime.MinValue;

        /// <summary>长期记忆：跟着数据根走（便携模式在 &lt;包根&gt;\users\memory.md）</summary>
        public static string FilePath
        {
            get { return DataRoot.MemoryPath; }
        }

        public static string Load()
        {
            lock (Sync)
            {
                try
                {
                    var path = FilePath;
                    if (!File.Exists(path)) { _cache = ""; _stamp = DateTime.MinValue; return ""; }

                    var stamp = File.GetLastWriteTimeUtc(path);
                    if (_cache != null && stamp == _stamp) return _cache;

                    _cache = File.ReadAllText(path, Encoding.UTF8);
                    _stamp = stamp;
                    return _cache;
                }
                catch
                {
                    return _cache ?? "";
                }
            }
        }

        /// <summary>整体覆盖。返回写入后的字符数。</summary>
        public static int Save(string text)
        {
            text = (text ?? "").Replace("\r\n", "\n").Trim();
            if (text.Length > MaxChars)
                throw new InvalidOperationException(
                    "长期记忆超长：" + text.Length + " 字符，上限 " + MaxChars + "。请精简后再保存。");

            lock (Sync)
            {
                var path = FilePath;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                File.WriteAllText(path, text, new UTF8Encoding(false));
                _cache = text;
                _stamp = File.GetLastWriteTimeUtc(path);
                return text.Length;
            }
        }

        /// <summary>追加一条。已存在（忽略大小写与首尾空白）的条目不重复写入。</summary>
        public static int Append(string line)
        {
            line = (line ?? "").Trim();
            if (line.Length == 0) throw new InvalidOperationException("内容为空");

            var current = Load();
            var bullet = line.StartsWith("- ") ? line : "- " + line;

            foreach (var existing in current.Split('\n'))
            {
                if (string.Equals(existing.Trim(), bullet, StringComparison.OrdinalIgnoreCase))
                    return current.Length; // 已经有了，不重复
            }

            var next = string.IsNullOrWhiteSpace(current)
                ? bullet
                : current.TrimEnd() + "\n" + bullet;

            return Save(next);
        }

        public static void Clear()
        {
            Save("");
        }
    }
}
