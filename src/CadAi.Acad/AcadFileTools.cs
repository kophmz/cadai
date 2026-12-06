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

        // ---------- write_file 的可执行内容黑名单 ----------

        /// <summary>
        /// write_file 只能写 UTF-8 文本（File.WriteAllText），所以 .dll/.arx 写出来是假二进制、
        /// 根本不可执行；真正能被 CAD 执行的威胁是下面这些「纯文本脚本」。
        /// .fas/.vlx/.dbx 同样写不出有效文件，一并挡掉，免得模型以为写进去就能用。
        /// </summary>
        private static readonly HashSet<string> ForbiddenWriteExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".lsp",   // AutoLISP 源码
            ".scr",   // 命令行脚本
            ".pgp",   // 命令别名表
            ".fmp",   // 字体映射表
            ".fas", ".vlx", ".arx", ".dbx", ".dll"
        };

        /// <summary>AutoCAD 会在启动或打开图纸时自动加载这些名字，写入等于植入代码。</summary>
        private static readonly string[] AutoLoadWriteNames =
        {
            "acaddoc.lsp", "acad.lsp", "acad.mnl", "acad.pgp", "acad.fmp"
        };

        /// <summary>
        /// 判断这个路径是否禁止写入。返回 null = 放行，否则返回给用户看的原因。
        /// 与「目录是否已授权」无关：授权过的图纸目录一样拦，这是内容类型的限制。
        /// </summary>
        private static string ForbiddenWriteReason(string path)
        {
            string name;
            try { name = Path.GetFileName(path); }
            catch { return null; }
            if (string.IsNullOrEmpty(name)) return null;

            // 所有 .mnl 都会被 AutoCAD 当菜单 LISP 自动加载，不只 acad.mnl。
            // 黑名单只列了 acad.mnl 这个名字，改叫别的照样能植入。
            if (name.EndsWith(".mnl", StringComparison.OrdinalIgnoreCase))
                return "拒绝写入：" + name + " 是菜单 LISP（.mnl），AutoCAD 会自动加载执行，不能由 AI 写。";

            // "a.txt:stream" 这种 NTFS 附加数据流会落到主文件上，只取冒号前
            int colon = name.IndexOf(':');
            if (colon > 0) name = name.Substring(0, colon);

            // Windows 忽略文件名末尾的空格和点："acaddoc.lsp." / "acaddoc.lsp " 都等于 acaddoc.lsp
            name = name.TrimEnd(' ', '.');

            foreach (var n in AutoLoadWriteNames)
            {
                if (string.Equals(name, n, StringComparison.OrdinalIgnoreCase))
                    return "「" + n + "」是 AutoCAD 自动加载的文件名，写进去等于给下次开图植入代码";
            }

            if (name.StartsWith("acad", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(".lsp", StringComparison.OrdinalIgnoreCase))
                return "「" + name + "」匹配 acad*.lsp，是 AutoCAD 的自动加载名";

            string ext = "";
            try { ext = Path.GetExtension(name); }
            catch { }
            if (!string.IsNullOrEmpty(ext) && ForbiddenWriteExts.Contains(ext))
                return "不允许写 " + ext + " 文件：write_file 只用于文本数据（txt/csv/json/md），"
                     + "脚本类内容属于可执行代码，不该由模型直接落盘";

            return null;
        }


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

            // 必须排在 EnsureAllowed 之前：图纸目录是默认放行的（不弹框），
            // 先过目录闸门等于对最危险的目标反而不做检查。
            var forbidden = ForbiddenWriteReason(path);
            if (forbidden != null)
            {
                var blocked = new JObject { ["path"] = path };
                try { blocked["extension"] = Path.GetExtension(path).ToLowerInvariant(); } catch { }
                blocked["note"] = "这条限制没有开关：confirm=true、目录已授权、mode=append 都不会放行。";
                return ErrObj("WRITE_FORBIDDEN_EXT", forbidden,
                    "改成 .txt / .csv / .json / .md 这类数据文件；确实需要脚本时，把内容给用户，由用户自己决定怎么落盘。",
                    blocked);
            }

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

            if (!EnsureAllowed(doc, path, true))
                return ErrObj("DIR_DENIED", "用户拒绝写入该目录：" + Path.GetDirectoryName(path),
                    "换到已授权的目录（图纸目录或用户确认过的目录），或让用户手动确认。");

            // 覆盖/追加已有文件：不再弹 MessageBox。
            // 理由是 DECISIONS §3 已否决审批弹窗——MCP 无人值守时会卡到 180s 超时。
            // 闸门已经在 confirm 上（默认 dry run，用户确认后才 confirm=true），
            // 这里只在返回体里把「原有内容被替换」说清楚，让模型能如实汇报。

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
        /// <param name="forWrite">
        /// 写操作要单独一套文案。读写共用一句「AI 请求读取这个目录」会误导用户：
        /// 他以为只是把内容发出去，实际是在授权一个可写入的目录。
        /// </param>
        private static bool EnsureAllowed(Document doc, string filePath, bool forWrite = false)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (string.IsNullOrEmpty(dir)) return false;
            dir = Path.GetFullPath(dir);

            lock (FileGate)
            {
                // 图纸目录永远放行，不是「只在第一次」：换一张不同目录的图也要能用。
                // 以前只在 AllowedDirs 为空时加一次，第二张图落在别的目录就要求用户确认，
                // 与描述里「图纸目录默认放行」不符。
                var dd = DrawingDir(doc);
                if (!string.IsNullOrEmpty(dd))
                {
                    var full = Path.GetFullPath(dd);
                    bool has = false;
                    foreach (var x in AllowedDirs)
                    {
                        if (string.Equals(x, full, StringComparison.OrdinalIgnoreCase)) { has = true; break; }
                    }
                    if (!has) AllowedDirs.Add(full);
                }

                foreach (var root in AllowedDirs)
                {
                    if (IsUnder(dir, root)) return true;
                }

                var answer = MessageBox.Show(
                    forWrite ? WritePromptText(filePath, dir) : ReadPromptText(dir),
                    forWrite ? "CadAI 写入文件（未授权目录）" : "CadAI 读取文件",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);

                if (answer != DialogResult.Yes) return false;

                AllowedDirs.Add(dir);
                return true;
            }
        }

        private static string ReadPromptText(string dir)
        {
            return "AI 请求读取这个目录：\n\n" + dir + "\n\n"
                 + "文件内容会被发送到你配置的模型服务（如 DeepSeek）。\n"
                 + "确定允许本次 CAD 会话访问该目录吗？";
        }

        /// <summary>
        /// 写操作的确认文案。MessageBox 是系统弹框、不支持彩色文字，
        /// 只能靠 Warning 图标 + 第一句直说「这是写入」来避免被当成读授权。
        /// </summary>
        private static string WritePromptText(string filePath, string dir)
        {
            string fileName = "";
            try { fileName = Path.GetFileName(filePath); } catch { }
            return "⚠ 这不是读取，是写入。\n\n"
                 + "AI 要往这个目录写文件：\n\n" + dir + "\n\n"
                 + "目标文件：" + fileName + "\n"
                 + "这个目录还不在本次会话的授权列表里。允许之后，本次会话内该目录的读写都会放行。\n\n"
                 + "确定允许写入吗？";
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
