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
        private static string _currentUrl;
        private static string _lastError;
        private static bool _reloadTried;
        private static bool _webReady;
        private static bool _failed;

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
                _failed = false;
                _webReady = false;
                _reloadTried = false;
                Create(url, dark);
            }
            else if (!string.Equals(_currentUrl, url, StringComparison.OrdinalIgnoreCase) && _web != null)
            {
                _currentUrl = url;
                _web.Source = new Uri(url + ThemeQuery(dark));
            }

            _palette.Visible = true;
            try { _palette.Activate(0); } catch { }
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

        private static void Create(string url, bool dark)
        {
            _currentUrl = url;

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
                    if (e.IsSuccess) { _reloadTried = false; return; }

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

            ps.Visible = true;
            if (web != null) FocusWeb(host, web);

            // 初始化既没成功也没失败（浏览器进程起不来）时会一直白板，
            // 这里用 12 秒看门狗把它变成一条明确的错误信息。
            if (web != null && !_webReady && !_failed)
            {
                watchdog = new Timer { Interval = 12000 };
                watchdog.Tick += (s, e) =>
                {
                    try { watchdog.Stop(); watchdog.Dispose(); } catch { }
                    if (_webReady || _failed) return;
                    Fail(host, web, url, "WebView2 初始化超时（12 秒内没有完成）。"
                        + "通常是运行时无法启动浏览器进程，或当前会话没有桌面。");
                };
                watchdog.Start();
            }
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
            if (_failed) return;
            _failed = true;
            _lastError = message;
            try { if (web != null) web.Visible = false; } catch { }

            try
            {
                var box = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    Dock = DockStyle.Fill,
                    BorderStyle = BorderStyle.None,
                    ScrollBars = ScrollBars.Vertical,
                    BackColor = Color.White,
                    ForeColor = Color.FromArgb(170, 30, 30),
                    Font = new Font("Microsoft YaHei UI", 9f),
                    Text = message + "\r\n\r\n"
                         + "服务地址（复制到浏览器可直接使用）：\r\n" + url + "\r\n\r\n"
                         + "排查顺序：\r\n"
                         + "1. 命令行执行 AIDIAG，看运行时版本与最近错误\r\n"
                         + "2. 关闭 CAD，删除 %LOCALAPPDATA%\\CadAI\\WebView2 后重开\r\n"
                         + "3. 仍失败就执行 AIWEB，用系统浏览器打开"
                };
                host.Controls.Add(box);
                box.BringToFront();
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
