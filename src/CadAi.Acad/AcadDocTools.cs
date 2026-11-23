using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadAi.Acad
{
    /// <summary>
    /// 图纸级工具：新建 / 打开 / 另存 / 关闭。
    ///
    /// 为什么单独放一份：这四个操作要在**文档锁之外**执行，而且 new/open 必须在
    /// "当前没有图纸"的情况下也能用 —— 批量处理图纸时，入口就是从零开一张。
    /// 现有 Execute() 一进门就 lock + 拿 MdiActiveDocument，所以这四个必须在它之前分流。
    ///
    /// 安全模型和 read_file 不同：这里只搬运图纸文件，不把图纸内容发给模型，
    /// 所以不弹目录确认框（否则批量跑 50 张图会弹 50 次、还会把 Idle 队列堵死）。
    /// 结果里一律回带解析后的绝对路径，operator 侧能看清动了哪个文件。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        /// <summary>
        /// 图纸级工具总开关。默认开启；设 CADAI_DOC_TOOLS=0 可在不改代码的情况下关掉。
        ///
        /// 历史坑（已绕开，别退回去）：早期直接在 Application.Idle 回调里调
        /// DocumentManager.Open/Add/Close，关图之后 CAD 会抛 "Object reference not set"
        /// 的未处理异常，弹模态框把主线程和 HTTP 队列一起堵死。
        /// 现在这些操作改由 CADAI_DOCOP 这个 CommandFlags.Session 命令执行，
        /// 在真正的命令上下文里开关图纸，Idle 只负责读类工具。
        /// </summary>
        private static readonly bool DocToolsEnabled = IsDocToolsEnabled();

        private static bool IsDocToolsEnabled()
        {
            try
            {
                var v = Environment.GetEnvironmentVariable("CADAI_DOC_TOOLS");
                if (string.IsNullOrWhiteSpace(v)) return true;
                v = v.Trim();
                return !(v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase));
            }
            catch { return true; }
        }

        /// <summary>
        /// 严格模式：只允许操作图纸目录、系统"文档"目录和 CADAI_DOC_DIRS 里的目录。
        ///
        /// 默认**关闭**。理由：这条通道是给本机主代理用的（已由 runtime.json 里的令牌保护），
        /// 批量体检时图纸散落在各个盘是常态，默认拦会让每个项目都要先改环境变量。
        /// 多用户机器 / 公用机建议开：CADAI_DOC_STRICT=1 + CADAI_DOC_DIRS="D:\项目;E:\图纸"。
        /// </summary>
        private static readonly bool DocStrict = IsOn("CADAI_DOC_STRICT");

        private static readonly string[] DocDirs = SplitDirs(
            Environment.GetEnvironmentVariable("CADAI_DOC_DIRS"));

        private static bool IsOn(string name)
        {
            try
            {
                var v = (Environment.GetEnvironmentVariable(name) ?? "").Trim();
                return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase)
                    || v.Equals("yes", StringComparison.OrdinalIgnoreCase)
                    || v.Equals("on", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static string[] SplitDirs(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return new string[0];
            return raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                      .Select(x => x.Trim().Trim('"'))
                      .Where(x => x.Length > 0)
                      .ToArray();
        }

        /// <summary>图纸级工具的名字集合，供 Invoke 分流用。</summary>
        internal static bool IsDocTool(string tool)
        {
            return tool == "new_drawing" || tool == "open_drawing"
                || tool == "save_drawing" || tool == "close_drawing";
        }

        // ================= new_drawing =================

        /// <summary>
        /// 新建图纸。走 DocumentManager.Add，必须在 CADAI_DOCOP（Session 命令）里执行，
        /// 不能在 Idle 回调里直接调 —— 后者会引发 CAD 侧的 NRE 对话框。
        /// </summary>
        internal static string DoNew(JObject a)
        {
            var rawTpl = (a["template"] ?? "").ToString().Trim();
            DocLog("new: start tpl='" + rawTpl + "'");

            Document nd;
            string used;
            try
            {
                if (rawTpl.Length == 0)
                {
                    // 空串 = 用 QNEW 的默认模板，用户改过"默认样板"也跟着走
                    nd = AcApp.DocumentManager.Add("");
                    used = "(CAD 默认模板)";
                }
                else
                {
                    var tpl = ResolveTemplate(rawTpl);
                    if (Path.IsPathRooted(tpl) && !File.Exists(tpl))
                        return ErrorJson("模板不存在：" + tpl);
                    nd = AcApp.DocumentManager.Add(tpl);
                    used = tpl;
                }
            }
            catch (Exception ex)
            {
                if (rawTpl.Length == 0)
                {
                    try { nd = AcApp.DocumentManager.Add("acadiso.dwt"); used = "acadiso.dwt"; }
                    catch (Exception ex2)
                    {
                        return ErrorJson("新建失败：" + ex.Message + " / 兜底也失败：" + ex2.Message);
                    }
                }
                else
                {
                    return ErrorJson("新建失败：" + ex.Message + "（模板：" + rawTpl + "）");
                }
            }

            if (nd == null) return ErrorJson("新建失败：DocumentManager.Add 返回空");

            var r = new JObject
            {
                ["created"] = true,
                ["file"] = string.IsNullOrEmpty(nd.Database.Filename) ? "(未保存)" : nd.Database.Filename,
                ["template"] = used,
                ["units"] = nd.Database.Insunits.ToString()
            };

            var saveTo = (a["path"] ?? "").ToString().Trim();
            if (saveTo.Length > 0)
            {
                string target;
                try { target = ResolvePath(saveTo, nd); }
                catch (Exception ex) { return ErrorJson("路径无效：" + ex.Message); }

                var gate = CheckDocPath(target);
                if (gate != null) return ErrorJson(gate);

                // 新建 + path 时不能再"静默落盘"：目标已存在的话，这一步等于用空白图盖掉原文件。
                var exists = File.Exists(target);
                var overwrite = a.Value<bool?>("overwrite") ?? false;
                var confirm = a.Value<bool?>("confirm") ?? false;

                if (exists && !overwrite)
                    return ErrorJson("OVERWRITE_BLOCKED",
                        "目标已存在：" + target + "；新建会把它覆盖成空白图。",
                        "确实要覆盖请显式传 overwrite=true，再带 confirm=true 落盘；否则换个文件名。");

                if (exists && overwrite && !confirm)
                    return SaveAsCore(nd, target, false, a).ToString(Formatting.None);

                var saved = SaveAsCore(nd, target, true, a);
                if (saved["error"] != null) return saved.ToString(Formatting.None);
                r["saved_to"] = saved["path"];
            }

            return r.ToString(Formatting.None);
        }

        // ================= open_drawing =================

        internal static string DoOpen(JObject a)
        {
            var raw = (a["path"] ?? "").ToString().Trim().Trim('"', '\'', ' ');
            if (raw.Length == 0) return ErrorJson("path 不能为空");

            DocLog("open: 请求 '" + raw + "'");

            string path;
            try { path = ResolvePath(raw, AcApp.DocumentManager.MdiActiveDocument); }
            catch (Exception ex) { return ErrorJson("路径无效：" + ex.Message); }

            if (!File.Exists(path)) return ErrorJson("FILE_NOT_FOUND", "图纸不存在：" + path,
                "先用 list_files 确认目录；绝对路径或相对当前图纸目录的路径。");
            if (!path.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase))
                return ErrorJson("UNSUPPORTED_FORMAT", "只支持 .dwg：" + path,
                "DXF 请先用 CAD 打开另存为 DWG，再交给本工具。", DetailAvailable(".dwg"));

            var gate = CheckDocPath(path);
            if (gate != null) return ErrorJson(gate);

            // 已经开着的图不要再开一份：直接激活，避免同一个文件两份文档互相覆盖
            var existing = FindOpenDoc(path);
            if (existing != null)
            {
                try { AcApp.DocumentManager.MdiActiveDocument = existing; } catch { }
                return new JObject
                {
                    ["opened"] = false,
                    ["already_open"] = true,
                    ["file"] = path,
                    ["note"] = "这张图已经打开，已切到它，没有重复打开。"
                }.ToString(Formatting.None);
            }

            bool readOnly = false;
            try { if (a["readonly"] != null) readOnly = a["readonly"].Value<bool>(); } catch { }

            Document nd;
            try
            {
                nd = AcApp.DocumentManager.Open(path, readOnly);
            }
            catch (Exception ex)
            {
                return ErrorJson("打开失败：" + ex.Message);
            }

            if (nd == null) return ErrorJson("打开失败：DocumentManager.Open 返回空");

            DocLog("open: 完成 -> " + Describe(nd));

            try { AcApp.DocumentManager.MdiActiveDocument = nd; } catch (Exception ex) { DocLog("open: 激活失败 " + ex.GetType().Name + ": " + ex.Message); }

            CadDispatcher.RequireSettle();

            return new JObject
            {
                ["opened"] = true,
                ["file"] = string.IsNullOrEmpty(nd.Database.Filename) ? path : nd.Database.Filename,
                ["read_only"] = readOnly,
                ["units"] = nd.Database.Insunits.ToString(),
                ["title"] = nd.Name
            }.ToString(Formatting.None);
        }

        // ================= save_drawing =================

        /// <summary>
        /// 另存 / 就地保存。不传 path 就是存回原文件。
        /// 沿用 write_file 的"先看后写"：不带 confirm 只回预览。
        /// </summary>
        internal static string DoSave(Document doc, JObject a)
        {
            if (doc == null)
                return ErrorJson("NO_DOCUMENT", "当前没有打开的图纸",
                    "先 new_drawing 或 open_drawing 建/开一张，再保存或关闭。");

            var raw = (a["path"] ?? "").ToString().Trim().Trim('"', '\'', ' ');
            string target;
            try
            {
                target = raw.Length == 0
                    ? (string.IsNullOrEmpty(doc.Database.Filename) ? "" : doc.Database.Filename)
                    : ResolvePath(raw, doc);
            }
            catch (Exception ex) { return ErrorJson("路径无效：" + ex.Message); }

            if (target.Length == 0)
                return ErrorJson("ARGS_REQUIRED", "这张图从没保存过，必须给 path（要存到哪）",
                "给一个 .dwg 目标路径，例如 目录/图名.dwg；相对路径按当前图纸目录解析。");

            if (!target.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase)) target += ".dwg";

            var gate = CheckDocPath(target);
            if (gate != null) return ErrorJson(gate);

            bool confirm = false;
            try { if (a["confirm"] != null) confirm = a["confirm"].Value<bool>(); } catch { }

            return SaveAsCore(doc, target, confirm, a).ToString(Formatting.None);
        }

        /// <summary>真正的落盘动作。confirm=false 时只返回预览。</summary>
        internal static JObject SaveAsCore(Document doc, string target, bool confirm, JObject a)
        {
            var current = doc.Database.Filename;
            bool isSame = !string.IsNullOrEmpty(current)
                          && string.Equals(Path.GetFullPath(current), Path.GetFullPath(target),
                                           StringComparison.OrdinalIgnoreCase);
            bool exists = File.Exists(target);
            var dir = Path.GetDirectoryName(target);

            if (!confirm)
            {
                return new JObject
                {
                    ["will_save"] = false,
                    ["path"] = target,
                    ["overwrite"] = exists && !isSame,
                    ["same_file"] = isSame,
                    ["dir_exists"] = !string.IsNullOrEmpty(dir) && Directory.Exists(dir),
                    ["current_file"] = string.IsNullOrEmpty(current) ? "(未保存)" : current,
                    ["note"] = "这是预览，还没落盘。确认后同样的参数再调一次并传 confirm=true。"
                };
            }

            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return ErrObj("DIR_NOT_FOUND", "目标目录不存在：" + dir, "先建目录，或换到已存在的目录。");
            if (exists && !isSame && File.Exists(target))
            {
                try
                {
                    var fi = new FileInfo(target);
                    if (fi.IsReadOnly) return ErrObj("FILE_READONLY", "目标文件是只读的：" + target,
                        "去掉只读属性或换目标文件；不要绕过。");
                }
                catch { }
            }

            try
            {
                DocLog("save: 落盘 " + target + "（当前 " + Describe(doc) + "，same=" + isSame + "）");
                // 保存改的是数据库，必须在文档锁内
                using (doc.LockDocument())
                {
                    if (isSame)
                    {
                        // 覆盖自身时不能用 2 参数重载：CAD 会抛 eFilerError。
                        // 带 bBakAndRenameFile=true 的 4 参数重载才是"就地保存 + 备份"语义。
                        doc.Database.SaveAs(target, true, DwgVersion.Current, doc.Database.SecurityParameters);
                    }
                    else
                    {
                        doc.Database.SaveAs(target, DwgVersion.Current);
                    }
                }
                DocLog("save: OK " + target);
            }
            catch (Exception ex)
            {
                return ErrObj("IO_ERROR", "保存失败：" + ex.Message,
                    "检查文件是否被其他程序占用、路径是否有写权限。");
            }

            long bytes = 0;
            try { bytes = new FileInfo(target).Length; } catch { }

            return new JObject
            {
                ["saved"] = true,
                ["path"] = target,
                ["overwrite"] = exists && !isSame,
                ["same_file"] = isSame,
                ["bytes"] = bytes
            };
        }

        // ================= close_drawing =================

        /// <summary>
        /// 关闭图纸。必须显式二选一：给 save_to（存到哪）或 discard=true（丢弃）。
        /// 不给就报错 —— 免得跑到"是否保存修改"的模态框上把整条流水线挂住。
        /// </summary>
        internal static string DoClose(Document doc, JObject a)
        {
            if (doc == null)
                return ErrorJson("NO_DOCUMENT", "当前没有打开的图纸",
                    "先 new_drawing 或 open_drawing 建/开一张，再保存或关闭。");

            var file = string.IsNullOrEmpty(doc.Database.Filename) ? "(未保存)" : doc.Database.Filename;
            var saveTo = (a["path"] ?? "").ToString().Trim();
            bool discard = false;
            try { if (a["discard"] != null) discard = a["discard"].Value<bool>(); } catch { }

            if (saveTo.Length == 0 && !discard)
                return ErrorJson("ARGS_REQUIRED",
                    "关图必须明确：给 path 先另存，或传 discard=true 丢弃修改。",
                    "批量流程里不要留未保存状态，否则会弹「是否保存」模态框把队列卡死。",
                    DetailAvailable("path", "discard"));

            string savedTo = null;
            if (saveTo.Length > 0)
            {
                bool confirm = true;
                try { if (a["confirm"] != null) confirm = a["confirm"].Value<bool>(); } catch { }
                var target = ResolvePath(saveTo, doc);
                var preview = SaveAsCore(doc, target, false, a);
                if (!confirm) return preview.ToString(Formatting.None);

                bool isSame = !string.IsNullOrEmpty(doc.Database.Filename)
                              && string.Equals(Path.GetFullPath(doc.Database.Filename),
                                               Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase);

                if (!isSame)
                {
                    // 存到别的文件：SaveAs 之后关掉，路径确定、已验证
                    var saved = SaveAsCore(doc, target, true, a);
                    if (saved["error"] != null) return saved.ToString(Formatting.None);
                    try { doc.CloseAndDiscard(); }
                    catch (Exception ex) { return ErrorJson("保存成功但关闭失败：" + ex.Message); }
                }
                else
                {
                    // 存回自身：CAD 的 CloseAndSave 在 DBMOD=0 时会直接关掉不写盘，
                    // 所以只有真有改动才走它；没改动直接关（文件本来就是最新的）。
                    bool dirty = true;
                    try { dirty = Convert.ToInt32(AcApp.GetSystemVariable("DBMOD")) != 0; } catch { }

                    try
                    {
                        DocLog("close: same-file dirty=" + dirty + " target=" + target);
                        if (dirty) doc.CloseAndSave(target);
                        else doc.CloseAndDiscard();
                    }
                    catch (Exception ex)
                    {
                        DocLog("close: 保存并关闭失败 " + ex.GetType().Name + ": " + ex.Message);
                        return ErrorJson("保存并关闭失败：" + ex.Message);
                    }
                }

                CadDispatcher.RequireSettle();
                return new JObject
                {
                    ["closed"] = true,
                    ["file"] = file,
                    ["saved_to"] = target,
                    ["discarded"] = false,
                    ["active_file_after"] = "(已切换，下一次调用会重新读取)"
                }.ToString(Formatting.None);
            }

            try
            {
                DocLog("close: 关闭 " + file + "（saved_to=" + (savedTo ?? "-") + ")");
                doc.CloseAndDiscard();
                DocLog("close: 完成");
            }
            catch (Exception ex)
            {
                DocLog("close: 失败 " + ex.GetType().Name + ": " + ex.Message);
                return ErrorJson("关闭失败：" + ex.Message);
            }

            // 关完不再去读 MdiActiveDocument：此刻文档集合正在重建，读它会把
            // 主线程和自己一起卡死（见 CadDispatcher.RequireSettle 的注释）。
            CadDispatcher.RequireSettle();

            return new JObject
            {
                ["closed"] = true,
                ["file"] = file,
                ["saved_to"] = savedTo,
                ["discarded"] = savedTo == null,
                ["active_file_after"] = "(已切换，下一次调用会重新读取)"
            }.ToString(Formatting.None);
        }

        // ================= 调试流水 =================

        /// <summary>
        /// 图纸级操作的流水，落在 %TEMP%\cadai_docops.log。
        /// 这几步最容易在 CAD 原生边界上炸（开图/关图/切文档），出问题时先看这份日志。
        /// </summary>
        /// <summary>供 DocJobs 等外部调用者写流水。</summary>
        internal static void DocTrace(string msg) { DocLog(msg); }

        private static void DocLog(string msg)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "cadai_docops.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg + Environment.NewLine,
                    System.Text.Encoding.UTF8);
            }
            catch { }
        }

        private static string Describe(Document d)
        {
            if (d == null) return "(null)";
            try
            {
                var f = d.Database == null ? null : d.Database.Filename;
                return string.IsNullOrEmpty(f) ? "(未保存)" : f;
            }
            catch (Exception ex) { return "(读取失败:" + ex.GetType().Name + ")"; }
        }

        // ================= helpers =================

        private static string ResolvePath(string raw, Document doc)
        {
            raw = (raw ?? "").Trim().Trim('"', '\'', ' ');
            if (raw.Length == 0) throw new ArgumentException("path 为空");

            string path;
            if (Path.IsPathRooted(raw))
            {
                path = raw;
            }
            else
            {
                // 未保存的新图没有目录：不能落到 CAD 进程的当前目录（通常是安装目录，写不进去），
                // 统一回落到"文档"目录。
                var dd = DrawingDir(doc);
                if (string.IsNullOrEmpty(dd))
                    dd = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

                path = string.IsNullOrEmpty(dd) ? raw : Path.Combine(dd, raw);
            }
            return Path.GetFullPath(path);
        }

        /// <summary>严格模式目录闸门。返回 null 表示放行，否则返回给调用方的错误文案。</summary>
        private static string CheckDocPath(string fullPath)
        {
            if (!DocStrict) return null;

            string dir;
            try { dir = Path.GetFullPath(Path.GetDirectoryName(Path.GetFullPath(fullPath))); }
            catch { return "路径无效：" + fullPath; }

            foreach (var root in DocRoots())
                if (IsUnder(dir, root)) return null;

            return "严格模式（CADAI_DOC_STRICT=1）不允许访问这个目录：" + dir
                 + "。把目录加进环境变量 CADAI_DOC_DIRS（分号分隔），或关掉严格模式。";
        }

        /// <summary>严格模式放行的根目录：当前图纸目录 + 系统"文档" + CADAI_DOC_DIRS。</summary>
        private static IEnumerable<string> DocRoots()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var dd = DrawingDir(AcApp.DocumentManager.MdiActiveDocument);
            if (!string.IsNullOrEmpty(dd) && seen.Add(dd)) yield return dd;

            var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (!string.IsNullOrEmpty(docs) && seen.Add(docs)) yield return docs;

            foreach (var d in DocDirs)
            {
                string full;
                try { full = Path.GetFullPath(d); } catch { continue; }
                if (seen.Add(full)) yield return full;
            }
        }

        private static Document FindOpenDoc(string fullPath)
        {
            string want;
            try { want = Path.GetFullPath(fullPath); } catch { want = fullPath; }

            foreach (Document d in AcApp.DocumentManager)
            {
                var f = d.Database == null ? null : d.Database.Filename;
                if (string.IsNullOrEmpty(f)) continue;
                try
                {
                    if (string.Equals(Path.GetFullPath(f), want, StringComparison.OrdinalIgnoreCase))
                        return d;
                }
                catch { }
            }
            return null;
        }

        /// <summary>模板解析：绝对路径直接用；只有文件名就去 TEMPLATEPATH 里找；都找不到就交给 CAD 自己找。</summary>
        private static string ResolveTemplate(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) name = "acadiso.dwt";

            if (Path.IsPathRooted(name)) return Path.GetFullPath(name);

            foreach (var d in TemplateDirs())
            {
                try
                {
                    var p = Path.Combine(d, name);
                    if (File.Exists(p)) return Path.GetFullPath(p);
                }
                catch { }
            }

            return name;
        }

        /// <summary>
        /// 模板目录来自系统变量 TEMPLATEPATH（分号分隔）。
        /// 不用 Application.Preferences.Files.TemplatePath：那个属性在 2026 上绑定成了 object，
        /// 编译期拿不到成员。
        /// </summary>
        private static IEnumerable<string> TemplateDirs()
        {
            string raw = null;
            try { raw = (AcApp.GetSystemVariable("TEMPLATEPATH") ?? "").ToString(); }
            catch { }

            if (!string.IsNullOrEmpty(raw))
            {
                foreach (var d in raw.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var t = d.Trim().Trim('"');
                    if (t.Length > 0) yield return t;
                }
            }
        }
    }
}
