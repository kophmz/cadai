using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 让模型按路径读取本机文件（文本或图片）。
    ///
    /// 安全模型：默认只允许当前图纸所在目录；访问其他目录时弹一次确认框，
    /// 用户同意后记住该目录（本次 CAD 会话内有效）。消息里明确告知内容会发到模型 API，
    /// 不做静默读取 —— 这是一条把本机数据送到外部的路径。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private const long MaxReadFileBytes = 30L * 1024 * 1024;
        private const int DefaultReadChars = 60000;

        private static readonly object FileGate = new object();
        private static readonly HashSet<string> AllowedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ---------- 诊断入口 ----------

        /// <summary>供 AIREAD 命令直接调用，跳过模型与工具循环，用于验证解析结果。</summary>
        internal static string ReadFileForDiagnostics(Document doc, string path)
        {
            try
            {
                var r = new AcadToolHost().ReadFile(null, doc, new JObject { ["path"] = path });
                return r.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch (Exception ex)
            {
                return "{\"error\":\"" + ex.Message.Replace("\"", "'") + "\"}";
            }
        }

        // ---------- read_file ----------

        private JObject ReadFile(Transaction tr, Document doc, JObject a)
        {
            var raw = (a["path"] ?? "").ToString().Trim().Trim('"', '\'', ' ');
            if (raw.Length == 0)
                return ErrObj("ARGS_REQUIRED", "path 不能为空", "给绝对路径，或相对当前图纸目录的路径。");

            string path;
            try
            {
                path = Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.Combine(DrawingDir(doc) ?? "", raw);
                path = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                return ErrObj("路径无效：" + ex.Message);
            }

            if (Directory.Exists(path)) return ErrObj("这是目录，不是文件。要看目录内容请用 list_files：" + path);
            if (!File.Exists(path))
                return ErrObj("FILE_NOT_FOUND", "文件不存在：" + path,
                    "用 list_files 确认目录内容；路径来自用户，不要自己拼或猜。");

            var fi = new FileInfo(path);
            if (fi.Length > MaxReadFileBytes)
                return ErrObj("文件 " + Math.Round(fi.Length / 1048576.0, 1) + " MB，超过 30MB 上限");

            if (!EnsureAllowed(doc, path))
                return ErrObj("用户拒绝读取该目录：" + Path.GetDirectoryName(path));

            var ext = Path.GetExtension(path).ToLowerInvariant();

            // xlsx 是 zip，先解包转成文本，不能按普通文本读
            if (IsXlsx(ext)) return ReadXlsx(path, a);
            if (IsDocx(ext)) return ReadDocx(path, a);
            if (ext == ".xls")
                return ErrObj("不支持老式 .xls（二进制格式）。请在 Excel 里另存为 .xlsx 后再读。");
            if (ext == ".doc")
                return ErrObj("不支持老式 .doc（二进制格式）。请在 Word 里另存为 .docx 后再读。");
            if (ext == ".pdf")
                return ErrObj("PDF 暂不支持直接读文本：需要额外解析库（当前环境取不到可用的稳定版本）。"
                    + "替代做法：把 PDF 页面另存为图片（png/jpg）后用 read_file，或复制文字贴进对话。");

            // 图片走视觉
            if (ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".webp" || ext == ".gif" || ext == ".bmp")
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        var payload = BuildImagePayload(fs, MaxImageDimension);
                        var r = new JObject { ["path"] = path, ["bytes"] = fi.Length, ["kind"] = "image" };
                        foreach (var p in payload.Properties()) r[p.Name] = p.Value;
                        return r;
                    }
                }
                catch (Exception ex)
                {
                    return ErrObj("图片解码失败：" + ex.Message);
                }
            }

            // 文本：先看前 8KB 有没有 NUL，判定二进制
            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch (Exception ex) { return ErrObj("读取失败：" + ex.Message); }

            int probe = Math.Min(bytes.Length, 8192);
            for (int i = 0; i < probe; i++)
            {
                if (bytes[i] == 0) return ErrObj("这是二进制文件（含 NUL 字节），无法按文本读取：" + path);
            }

            var text = DecodeText(bytes);
            int maxChars = DefaultReadChars;
            if (a["max_chars"] != null)
            {
                try { maxChars = Math.Max(500, Math.Min(a["max_chars"].Value<int>(), 200000)); } catch { }
            }

            bool truncated = text.Length > maxChars;
            if (truncated) text = text.Substring(0, maxChars);

            var result = new JObject
            {
                ["path"] = path,
                ["bytes"] = fi.Length,
                ["chars"] = text.Length,
                ["truncated"] = truncated,
                ["kind"] = "text",
                ["content"] = text
            };

            if (truncated)
                result["note"] = "内容超过 " + maxChars + " 字符已截断。需要更多就分段读，或先用 list_files 确认目标。";

            return result;
        }

        // ---------- write_file ----------

        /// <summary>
        /// 写文件。默认只预览（dry run），必须显式 confirm=true 才落盘；
        /// 覆盖已有文件时再弹一次确认框。沿用 replace_text 的"先看后写"规则。
        /// </summary>
        private JObject WriteFile(Transaction tr, Document doc, JObject a)
        {
            var raw = (a["path"] ?? "").ToString().Trim().Trim('"', '\'', ' ');
            if (raw.Length == 0) return ErrObj("path 不能为空");

            var content = (a["content"] ?? "").ToString();
            if (content.Length > 2000000) return ErrObj("内容超过 200 万字符，请拆成多次写");

            var mode = (a["mode"] ?? "create").ToString().Trim().ToLowerInvariant();
            if (mode != "create" && mode != "overwrite" && mode != "append")
                return ErrObj("mode 只能是 create / overwrite / append");

            bool confirm = false;
            try { if (a["confirm"] != null) confirm = a["confirm"].Value<bool>(); } catch { }

            string path;
            try
            {
                path = Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.Combine(DrawingDir(doc) ?? "", raw);
                path = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                return ErrObj("路径无效：" + ex.Message);
            }

            if (Directory.Exists(path)) return ErrObj("目标是目录，不能写：" + path);

            var dir = Path.GetDirectoryName(path);
            bool dirExists = !string.IsNullOrEmpty(dir) && Directory.Exists(dir);
            bool exists = File.Exists(path);

            if (exists && mode == "create")
                return ErrObj("FILE_EXISTS",
                    "文件已存在：" + path,
                    "要覆盖用 mode=overwrite，要在末尾追加用 mode=append；两者都需要 confirm=true。",
                    DetailAvailable("overwrite", "append"));

            var bytes = Encoding.UTF8.GetByteCount(content);

            // 未确认：只回预览
            if (!confirm)
            {
                return new JObject
                {
                    ["will_write"] = false,
                    ["path"] = path,
                    ["mode"] = mode,
                    ["exists"] = exists,
                    ["bytes"] = bytes,
                    ["dir_exists"] = dirExists,
                    ["head"] = content.Length > 200 ? content.Substring(0, 200) + "…" : content,
                    ["note"] = "这是预览，还没有写盘。用户确认后，用同样的参数并传 confirm=true 再调一次。"
                };
            }

            if (!EnsureAllowed(doc, path))
                return ErrObj("DIR_DENIED", "用户拒绝写入该目录：" + Path.GetDirectoryName(path),
                    "换到已授权的目录（图纸目录或用户确认过的目录），或让用户手动确认。");

            // 覆盖/追加已有文件时再确认一次：这是不可逆操作
            if (exists)
            {
                var answer = MessageBox.Show(
                    "AI 要" + (mode == "append" ? "追加" : "覆盖") + "这个文件：\n\n" + path
                    + "\n\n现有大小 " + Math.Round(new FileInfo(path).Length / 1024.0, 1) + " KB，"
                    + "本次写入 " + Math.Round(bytes / 1024.0, 1) + " KB。\n\n"
                    + (mode == "append" ? "" : "覆盖后原内容无法恢复。\n\n")
                    + "确定执行吗？",
                    "CadAI 写入文件",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);

                if (answer != DialogResult.Yes) return ErrObj("用户取消了写入");
            }

            try
            {
                if (!dirExists && !string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                if (mode == "append") File.AppendAllText(path, content, new UTF8Encoding(false));
                else File.WriteAllText(path, content, new UTF8Encoding(false));

                return new JObject
                {
                    ["ok"] = true,
                    ["path"] = path,
                    ["mode"] = mode,
                    ["bytes_written"] = bytes,
                    ["existed_before"] = exists,
                    ["created_dir"] = !dirExists
                };
            }
            catch (Exception ex)
            {
                return ErrObj("IO_ERROR", "写入失败：" + ex.Message, "检查文件是否被占用/只读、目录权限是否足够。");
            }
        }

        // ---------- list_files ----------

        private JObject ListFiles(Transaction tr, Document doc, JObject a)
        {
            var raw = (a["path"] ?? "").ToString().Trim().Trim('"', '\'', ' ');
            if (raw.Length == 0) raw = DrawingDir(doc) ?? "";

            string dir;
            try
            {
                dir = Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.Combine(DrawingDir(doc) ?? "", raw);
                dir = Path.GetFullPath(dir);
            }
            catch (Exception ex)
            {
                return ErrObj("路径无效：" + ex.Message);
            }

            if (!Directory.Exists(dir)) return ErrObj("目录不存在：" + dir);
            if (!EnsureAllowed(doc, Path.Combine(dir, "x")))
                return ErrObj("用户拒绝访问该目录：" + dir);

            string pattern = (a["pattern"] ?? "").ToString().Trim();
            if (pattern.Length == 0) pattern = "*";

            var arr = new JArray();
            int total = 0;

            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, pattern))
                {
                    total++;
                    if (arr.Count >= 200) continue;
                    var fi = new FileInfo(f);
                    arr.Add(new JObject
                    {
                        ["name"] = fi.Name,
                        ["bytes"] = fi.Length,
                        ["modified"] = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm")
                    });
                }

                var dirs = new JArray();
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    if (dirs.Count >= 100) break;
                    dirs.Add(Path.GetFileName(d));
                }

                return new JObject
                {
                    ["dir"] = dir,
                    ["pattern"] = pattern,
                    ["files_total"] = total,
                    ["files"] = arr,
                    ["dirs"] = dirs,
                    ["truncated"] = total > arr.Count
                };
            }
            catch (Exception ex)
            {
                return ErrObj("列目录失败：" + ex.Message);
            }
        }

        // ---------- 权限与解码 ----------

        private static string DrawingDir(Document doc)
        {
            try
            {
                var name = doc.Database.Filename;
                if (string.IsNullOrWhiteSpace(name)) return null;
                var dir = Path.GetDirectoryName(name);
                return Directory.Exists(dir) ? dir : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// 目录白名单：图纸目录默认放行，其他目录首次访问弹确认。
        /// 注意这里比较的是「目录是否在已授权目录之下」，防止用 .. 逃逸。
        /// </summary>
        private static bool EnsureAllowed(Document doc, string filePath)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (string.IsNullOrEmpty(dir)) return false;
            dir = Path.GetFullPath(dir);

            lock (FileGate)
            {
                if (AllowedDirs.Count == 0)
                {
                    var dd = DrawingDir(doc);
                    if (!string.IsNullOrEmpty(dd)) AllowedDirs.Add(Path.GetFullPath(dd));
                }

                foreach (var root in AllowedDirs)
                {
                    if (IsUnder(dir, root)) return true;
                }

                var answer = MessageBox.Show(
                    "AI 请求读取这个目录：\n\n" + dir + "\n\n"
                    + "文件内容会被发送到你配置的模型服务（如 DeepSeek）。\n"
                    + "确定允许本次 CAD 会话访问该目录吗？",
                    "CadAI 文件访问",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);

                if (answer != DialogResult.Yes) return false;

                AllowedDirs.Add(dir);
                return true;
            }
        }

        private static bool IsUnder(string dir, string root)
        {
            var a = dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var b = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return a.StartsWith(b, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 中文 CSV 常是 GBK。先严格按 UTF-8 解，失败再试 GB18030，最后退回替换模式。
        /// GB18030 在 .NET Core 上需要 CodePages 提供程序，取不到就跳过。
        /// </summary>
        private static string DecodeText(byte[] bytes)
        {
            try
            {
                var strict = new UTF8Encoding(false, true);
                return strict.GetString(bytes);
            }
            catch { }

            try
            {
                var enc = Encoding.GetEncoding("GB18030");
                return enc.GetString(bytes);
            }
            catch { }

            return Encoding.UTF8.GetString(bytes);
        }
    }
}
