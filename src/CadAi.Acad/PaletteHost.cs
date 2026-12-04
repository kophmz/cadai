using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Autodesk.AutoCAD.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CadAi.Acad
{
    /// <summary>
    /// 把聊天界面停靠进 AutoCAD 主窗口（PaletteSet + WebView2）。
    ///
    /// 为什么不用浏览器：面板要和图形区共享同一个窗口、可停靠/可浮动/可保存布局，
    /// 这是 PaletteSet 的能力；WebView2 负责渲染现成的那套 HTML，UI 与后端完全解耦。
    /// </summary>
    internal static class PaletteHost
    {
        private static readonly Guid PaletteGuid = new Guid("6C1F3B42-9A2E-4C77-9F0D-2B7E5A1C8D34");
        private static readonly Color DarkBg = Color.FromArgb(30, 31, 34);
        private static readonly Color LightBg = Color.FromArgb(246, 247, 249);

        private static PaletteSet _palette;
        private static WebView2 _web;
        private static TextBox _errorBox;
        private static TextBox _noticeBox;
        private static string _currentUrl;
        private static string _lastError;
        private static bool _reloadTried;
        private static bool _webReady;
        private static bool _failed;
        private static bool _notice;
        private static bool _quiet;

        // 冷启动实测可超过 60 秒（内存紧张时更久）：阈值只用来"尽快告知"，
        // 真正的失败仍然由初始化/导航回调判定。超时后页面若加载成功会自动恢复。
        private const int InitTimeoutMs = 60000;

        /// <summary>最近一次面板错误，供 AIDIAG 输出。</summary>
        public static string LastError
        {
            get { return _lastError; }
        }

        /// <summary>WebView2 运行时版本；取不到返回 null。</summary>
        public static string RuntimeVersion()
        {
            try { return CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch (Exception ex) { return "(取不到) " + ex.Message; }
        }

        /// <summary>面板用户数据目录（排查缓存/锁冲突时用）。</summary>
        public static string UserDataFolder()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CadAI", "WebView2");
        }

        /// <summary>
        /// WebView2 的原生加载器 WebView2Loader.dll 走 P/Invoke。
        /// AutoCAD 是宿主进程，原生库探测用的是 acad.exe 的 deps.json，
        /// 不会看我们插件自己的 runtimes 目录，所以这里显式接管解析。
        ///
        /// .NET Core 用 SetDllImportResolver；
        /// .NET Framework 没有这个 API，改用 SetDllDirectory 把插件目录加进原生搜索路径。
        /// </summary>
        static PaletteHost()
        {
#if NETFRAMEWORK
            try
            {
                var dir = Path.GetDirectoryName(typeof(PaletteHost).Assembly.Location);
                if (!string.IsNullOrEmpty(dir)) SetDllDirectory(dir);
            }
            catch { }
#else
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(CoreWebView2Environment).Assembly, ResolveNative);
            }
            catch { }
#endif
        }

#if NETFRAMEWORK
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);
#else
        private static IntPtr ResolveNative(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            try
            {
                if (libraryName.IndexOf("WebView2Loader", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var dir = Path.GetDirectoryName(typeof(PaletteHost).Assembly.Location);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        var p = Path.Combine(dir, "WebView2Loader.dll");
                        if (File.Exists(p)) return NativeLibrary.Load(p);
                    }
                }
            }
            catch { }
            return IntPtr.Zero; // 回落到默认解析
        }
#endif

        public static bool IsRuntimeAvailable()
        {
            try { return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
            catch { return false; }
        }

        public static bool IsVisible
        {
            get { return _palette != null && _palette.Visible; }
        }

        public static void Show(string url, bool dark)
        {
            // 面板已失败过就重建一次：用户改完环境（装运行时、清缓存）后不用重启 CAD
            if (_palette == null || _failed)
            {
                if (_palette != null) { try { _palette.Dispose(); } catch { } }
                _palette = null;
                _web = null;
                _errorBox = null;
                _noticeBox = null;
                _lastError = null;   // 重建即重新开始，别让 AIDIAG 一直报上一条旧错误
                _failed = false;
                _notice = false;
                _webReady = false;
                _reloadTried = false;
                Create(url, dark, true);
            }
            else if (!string.Equals(_currentUrl, url, StringComparison.OrdinalIgnoreCase) && _web != null)
            {
                _currentUrl = url;
                _web.Source = new Uri(url + ThemeQuery(dark));
            }

            _palette.Visible = true;
            try { _palette.Activate(0); } catch { }
        }

        /// <summary>
        /// 预热：面板建好但先不显示，让 WebView2 在后台把浏览器进程和页面启动完，
        /// 之后 AICHAT 只是把窗口显示出来。
        /// 返回 false 表示已有面板或在预热中，不做任何事。
        /// </summary>
        public static bool Prewarm(string url, bool dark)
        {
            if (_palette != null) return false;

            _quiet = true;   // 预热失败不弹红字、不打扰，等用户真正打开时再按正常路径重建
            try
            {
                Create(url, dark, false);
                return _palette != null;
            }
            catch
            {
                return false;
            }
            finally
            {
                _quiet = false;
            }
        }

        public static void Hide()
        {
            if (_palette != null) _palette.Visible = false;
        }

        public static void Dispose()
        {
            try { if (_palette != null) _palette.Dispose(); } catch { }
            _palette = null;
            _web = null;
            _currentUrl = null;
        }

        private static void Create(string url, bool dark, bool visible)
        {
            _currentUrl = url;
            _webReady = false;
            _failed = false;
            _notice = false;
            _reloadTried = false;

            var ps = new PaletteSet("CadAI", "CADAI", PaletteGuid)
            {
                Style = PaletteSetStyles.ShowCloseButton
                      | PaletteSetStyles.ShowPropertiesMenu
                      | PaletteSetStyles.Snappable,
                Dock = DockSides.Right,
                DockEnabled = DockSides.Left | DockSides.Right,

                // AutoCAD 2020 的 PaletteSet 默认不抢焦点：鼠标点进面板后，
                // 键盘焦点仍留在命令行，中文输入法的组合串就整段落到命令行里。
                // 2024/2026 的新版默认行为已经改善，所以只有 2020 暴露这个问题。
                KeepFocus = true
            };

            try
            {
                ps.MinimumSize = new Size(380, 420);
                ps.Size = new Size(430, 720);
            }
            catch { }

            var host = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = dark ? DarkBg : LightBg,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };

            _errorBox = null;

            WebView2 web = null;
            Timer watchdog = null;

            try
            {
                web = new WebView2
                {
                    Dock = DockStyle.Fill,
                    // 允许把文件拖进面板。注意 WebView2 的拖放由浏览器层处理，
                    // JS 只能拿到 File 对象、拿不到磁盘路径；要路径必须用界面上的
                    // 「文件 / 文件夹」按钮走宿主原生对话框。
                    AllowExternalDrop = true,
                    TabStop = true
                };

                // 用户数据目录必须可写：默认会尝试 acad.exe 目录，那里通常没有权限
                web.CreationProperties = new CoreWebView2CreationProperties
                {
                    UserDataFolder = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "CadAI", "WebView2")
                };

                web.CoreWebView2InitializationCompleted += (s, e) =>
                {
                    _webReady = e.IsSuccess;
                    try { if (watchdog != null) watchdog.Stop(); } catch { }

                    if (!e.IsSuccess)
                    {
                        Fail(host, web, url, "WebView2 初始化失败：" + (e.InitializationException == null
                            ? "未知原因"
                            : e.InitializationException.Message));
                        return;
                    }
                    try
                    {
                        var st = web.CoreWebView2.Settings;
                        st.AreDevToolsEnabled = false;
                        st.IsStatusBarEnabled = false;
                        st.AreDefaultContextMenusEnabled = false;
                        st.IsZoomControlEnabled = false;
                        st.IsPasswordAutosaveEnabled = false;
                        st.IsGeneralAutofillEnabled = false;
                    }
                    catch { }

                    // 页面点「文件 / 文件夹」→ 宿主弹原生对话框 → 回传真实路径。
                    // 网页自己拿不到路径（浏览器安全限制），只能这样绕。
                    web.CoreWebView2.WebMessageReceived += (s2, e2) =>
                    {
                        try
                        {
                            var msg = Newtonsoft.Json.Linq.JObject.Parse(e2.WebMessageAsJson);
                            var kind = (msg["kind"] ?? "").ToString();
                            var picked = new List<string>();

                            if (kind == "dir")
                            {
                                using (var dlg = new FolderBrowserDialog { Description = "选择要交给 AI 的文件夹" })
                                {
                                    if (dlg.ShowDialog() == DialogResult.OK) picked.Add(dlg.SelectedPath);
                                }
                            }
                            else
                            {
                                using (var dlg = new System.Windows.Forms.OpenFileDialog
                                {
                                    Title = "选择要交给 AI 的文件",
                                    Multiselect = true,
                                    Filter = "所有文件|*.*"
                                })
                                {
                                    if (dlg.ShowDialog() == DialogResult.OK) picked.AddRange(dlg.FileNames);
                                }
                            }

                            if (picked.Count > 0) PushPaths(web, picked.ToArray());
                        }
                        catch { }
                    };
                };

                web.NavigationCompleted += (s, e) =>
                {
                    if (e.IsSuccess)
                    {
                        _reloadTried = false;
                        // 超时提示先出现过也没关系：页面真的加载成功就把提示撤掉，
                        // 否则用户会对着一条已经不成立的错误没法用面板。
                        Recover(host, web, "页面已加载");
                        return;
                    }

                    // 首次加载失败可能是面板刚创建、服务还没就绪，重试一次再报错
                    if (!_reloadTried)
                    {
                        _reloadTried = true;
                        try { web.Reload(); return; } catch { }
                    }

                    Fail(host, web, url, "页面加载失败：" + e.WebErrorStatus + "（" + url + "）");
                };

                host.Controls.Add(web);
            }
            catch (Exception ex)
            {
                // 控件都建不出来（多半是 WebView2 程序集/加载器缺失）
                web = null;
                Fail(host, null, url, "WebView2 控件创建失败：" + ex.GetType().Name + "：" + ex.Message);
            }

            ps.Add("AI 助手", host);

            // 面板可见后主动把焦点推给浏览器控件：
            // 2020 里光靠 KeepFocus 有时还不够，构建/首次显示时控件还没拿到焦点。
            ps.StateChanged += (s, e) =>
            {
                if (!ps.Visible || web == null) return;
                FocusWeb(host, web);
            };

            _palette = ps;
            _web = web;

            if (web != null)
            {
                try
                {
                    web.Source = new Uri(url + ThemeQuery(dark));
                }
                catch (Exception ex)
                {
                    Fail(host, web, url, "页面地址无效：" + ex.Message);
                }
            }

            if (visible)
            {
                ps.Visible = true;
                if (web != null) FocusWeb(host, web);
            }

            // 初始化既没成功也没失败（浏览器进程起不来）时会一直白板。
            // 看门狗只在面板真正显示时才开：预热场景本来就不显示，超时提示没意义。
            // 超时 ≠ 失败——页面可能仍在后台加载，成功会走 Recover() 撤掉提示。
            if (visible && web != null && !_webReady && !_failed)
            {
                watchdog = new Timer { Interval = InitTimeoutMs };
                watchdog.Tick += (s, e) =>
                {
                    try { watchdog.Stop(); watchdog.Dispose(); } catch { }
                    if (_webReady || _failed) return;
                    Notice(host, web, url, "界面启动中…（已等待 " + (InitTimeoutMs / 1000) + " 秒）");
                };
                watchdog.Start();
            }
        }

        /// <summary>
        /// 温和提示：给"还没好但没出错"的情况用（冷启动慢）。
        /// 与 Fail 的区别是不报错、不列排查步骤、不用红字，
        /// 页面一加载成功就由 Recover() 自动撤掉。
        /// </summary>
        private static void Notice(Panel host, WebView2 web, string url, string message)
        {
            if (_failed || _notice) return;
            _notice = true;

            try { if (web != null) web.Visible = false; } catch { }

            try
            {
                if (_noticeBox == null || _noticeBox.IsDisposed)
                {
                    _noticeBox = new TextBox
                    {
                        Multiline = true,
                        ReadOnly = true,
                        Dock = DockStyle.Fill,
                        BorderStyle = BorderStyle.None,
                        ScrollBars = ScrollBars.None,
                        BackColor = Color.White,
                        ForeColor = Color.FromArgb(110, 110, 110),
                        Font = new Font("Microsoft YaHei UI", 9f)
                    };
                    host.Controls.Add(_noticeBox);
                }

                _noticeBox.Text = message + "\r\n\r\n"
                     + "首次启动或内存紧张时会慢一些，页面仍在后台加载，好了会自动显示，不用处理。\r\n\r\n"
                     + "急着用可以先执行 AIWEB，在系统浏览器里打开同一套界面：\r\n" + url;

                _noticeBox.BringToFront();
            }
            catch { }
        }

        /// <summary>
        /// 把拖入的文件/目录路径交给页面。页面只负责显示 chip，
        /// 真正的读取由模型调 read_file 完成（可分段、有权限闸门）。
        /// </summary>
        private static void PushPaths(WebView2 web, string[] paths)
        {
            try
            {
                if (web == null || web.CoreWebView2 == null) return;

                var arr = new Newtonsoft.Json.Linq.JArray();

                foreach (var p in paths)
                {
                    if (string.IsNullOrWhiteSpace(p)) continue;

                    bool isDir = false;
                    long size = 0;
                    string name = p;

                    try
                    {
                        isDir = Directory.Exists(p);
                        if (isDir) name = new DirectoryInfo(p).Name;
                        else if (File.Exists(p)) { size = new FileInfo(p).Length; name = Path.GetFileName(p); }
                    }
                    catch { }

                    arr.Add(new Newtonsoft.Json.Linq.JObject
                    {
                        ["path"] = p,
                        ["name"] = name,
                        ["isDir"] = isDir,
                        ["size"] = size
                    });
                }

                if (arr.Count == 0) return;

                var js = "window.__addPaths && window.__addPaths("
                       + arr.ToString(Newtonsoft.Json.Formatting.None) + ")";

                var ignored = web.CoreWebView2.ExecuteScriptAsync(js);
            }
            catch { }
        }

        /// <summary>
        /// 面板出问题时的兜底：把错误和服务地址直接显示出来，绝不留下白板。
        /// 同时写到命令行，方便远程排查。
        /// </summary>
        private static void Fail(Panel host, WebView2 web, string url, string message)
        {
            // 预热期间失败：只记下来，不弹框不打扰。用户真按 AICHAT 时
            // Show() 会因为 _failed 重建面板，那时才按正常路径报错。
            if (_quiet)
            {
                _failed = true;
                _lastError = message;
                return;
            }

            if (_failed) return;
            _failed = true;
            _notice = false;
            _lastError = message;
            try { if (web != null) web.Visible = false; } catch { }

            try
            {
                // 复用同一个错误框：重复 Fail 不会叠出一堆 TextBox
                if (_errorBox == null || _errorBox.IsDisposed)
                {
                    _errorBox = new TextBox
                    {
                        Multiline = true,
                        ReadOnly = true,
                        Dock = DockStyle.Fill,
                        BorderStyle = BorderStyle.None,
                        ScrollBars = ScrollBars.Vertical,
                        BackColor = Color.White,
                        ForeColor = Color.FromArgb(170, 30, 30),
                        Font = new Font("Microsoft YaHei UI", 9f)
                    };
                    host.Controls.Add(_errorBox);
                }

                _errorBox.Text = message + "\r\n\r\n"
                     + "服务地址（复制到浏览器可直接使用）：\r\n" + url + "\r\n\r\n"
                     + "排查顺序：\r\n"
                     + "1. 命令行执行 AIDIAG，看运行时版本与最近错误\r\n"
                     + "2. 先用 AIWEB 在系统浏览器里继续（同一会话与配置）\r\n"
                     + "3. 只有反复失败才：关闭 CAD，删除 %LOCALAPPDATA%\\CadAI\\WebView2 后重开\r\n\r\n"
                     + "提示：若这条错误稍后自行消失，说明页面只是加载慢，已自动恢复，可忽略。";

                _errorBox.BringToFront();
            }
            catch { }

            try
            {
                var doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
                if (doc != null) doc.Editor.WriteMessage("\n[CadAI] 面板异常：" + message + "\n");
            }
            catch { }
        }

        /// <summary>
        /// Fail() 的反向操作：初始化/导航最终成功时撤掉红字、恢复页面。
        /// 没有这一步就是「超时一次、永远红字」——页面其实已经加载好了。
        /// </summary>
        private static void Recover(Panel host, WebView2 web, string reason)
        {
            if (!_failed && !_notice) return;

            _failed = false;
            _notice = false;
            _lastError = null;

            ClearBox(host, ref _errorBox);
            ClearBox(host, ref _noticeBox);

            try { if (web != null) web.Visible = true; } catch { }

            try
            {
                var doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
                if (doc != null) doc.Editor.WriteMessage("\n[CadAI] 面板已恢复（" + reason + "）。\n");
            }
            catch { }
        }

        /// <summary>把提示框从容器里摘掉并释放。</summary>
        private static void ClearBox(Control host, ref TextBox box)
        {
            try
            {
                if (box != null && !box.IsDisposed)
                {
                    if (host != null && host.Controls.Contains(box)) host.Controls.Remove(box);
                    box.Dispose();
                }
            }
            catch { }
            box = null;
        }

        /// <summary>
        /// 把键盘焦点交给 WebView。用 BeginInvoke 延后一帧，
        /// 因为刚 Show 出来的控件句柄可能还没准备好。
        /// </summary>
        private static void FocusWeb(Control host, WebView2 web)
        {
            try
            {
                if (host == null || web == null || !host.IsHandleCreated) return;
                host.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        web.Focus();
                        if (web.CoreWebView2 != null)
                            web.CoreWebView2.ExecuteScriptAsync(
                                "window.focus();var e=document.getElementById('input');if(e)e.focus();");
                    }
                    catch { }
                }));
            }
            catch { }
        }

        private static string ThemeQuery(bool dark)
        {
            return dark ? "?theme=dark" : "?theme=light";
        }
    }
}
