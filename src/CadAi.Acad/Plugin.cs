using System;
using System.Diagnostics;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Runtime;
using CadAi.Core;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: ExtensionApplication(typeof(CadAi.Acad.Plugin))]
[assembly: CommandClass(typeof(CadAi.Acad.Plugin))]

namespace CadAi.Acad
{
    /// <summary>
    /// 插件入口。NETLOAD 之后 AutoCAD 会调用 Initialize()。
    /// 命令：AICHAT 打开面板 / AICFG 编辑配置 / AISTOP 停止服务 / AISTATUS 查看状态。
    /// </summary>
    public class Plugin : IExtensionApplication
    {
        private static bool _panelOpened;

        public void Initialize()
        {
            // 必须在任何 CadAi.Core 类型被 JIT 之前注册依赖解析
            Bootstrap.Ensure();

            try
            {
                CadDispatcher.Initialize();
                // 核心控制台（accoreconsole）批量跑图时不启 HTTP 服务：
                // 那边用 CADAI_EXPORT 直接落 JSON，不需要监听端口，省一份开销。
                var url = IsCoreConsole() ? "(核心控制台，未启动 HTTP 服务)" : CadHost.Start();

                // 带上构建时间：排查"装了新版但行为没变"时，这一行能直接判定加载的是哪个包
                var self = typeof(Plugin).Assembly;
                var built = System.IO.File.GetLastWriteTime(self.Location);
                Write("已加载 v" + self.GetName().Version + " (build " + built.ToString("MM-dd HH:mm")
                    + ")，服务地址 " + url + "。输入 AICHAT 打开面板。");

                if (!IsCoreConsole())
                    Write("主代理入口（端口 + 令牌）：" + CadHost.RuntimePath);

                WarnIfCoreStale();

                // 不在 Initialize 里建面板：那时主窗口还没完全就绪。
                // 等第一次文档激活时再停靠，时序最稳。
                AcApp.DocumentManager.DocumentActivated += OnDocumentActivated;
            }
            catch (System.Exception ex)
            {
                Write("启动失败：" + ex.Message);
            }
        }

        private static void OnDocumentActivated(object sender, DocumentCollectionEventArgs e)
        {
            if (_panelOpened) return;
            _panelOpened = true;

            // 核心控制台（accoreconsole）没有 UI，建停靠面板会失败
            if (IsCoreConsole()) return;

            try
            {
                var cfg = AppConfig.Load();
                if (string.Equals(cfg.ui_mode, "browser", StringComparison.OrdinalIgnoreCase)) return;
                if (!PaletteHost.IsRuntimeAvailable()) return;

                if (cfg.auto_open_panel)
                {
                    PaletteHost.Show(CadHost.Start(), IsDarkTheme());
                    return;
                }

                // 不自动弹面板（默认）。可选预热：延迟 15 秒再建，避开 CAD 启动高峰，
                // 建好但不显示，之后 AICHAT 只是把窗口亮出来。
                if (!cfg.prewarm_panel) return;

                var timer = new System.Windows.Forms.Timer { Interval = 15000 };
                timer.Tick += (s2, e2) =>
                {
                    try { timer.Stop(); timer.Dispose(); } catch { }
                    try { PaletteHost.Prewarm(CadHost.Start(), IsDarkTheme()); } catch { }
                };
                timer.Start();
            }
            catch { }
        }

        public void Terminate()
        {
            try { AcApp.DocumentManager.DocumentActivated -= OnDocumentActivated; } catch { }
            try { PaletteHost.Dispose(); } catch { }
            try { CadHost.Stop(); } catch { }
        }

        /// <summary>
        /// 图纸级操作执行器。
        ///
        /// CommandFlags.Session = 在应用上下文执行，允许开关图纸 —— 这正是
        /// DocumentManager.Open / Add / Close 需要的环境。放在 Application.Idle 里做
        /// 会触发 CAD 的未处理 NRE（实测会弹模态框把主线程堵死），所以专门给它们
        /// 开了这条命令通道。由 DocJobs 用 SendStringToExecute 触发，做完即返回。
        /// </summary>
        [CommandMethod("CADAI_DOCOP", CommandFlags.Session)]
        public static void DocOpRunner()
        {
            DocJobs.RunPending();
        }

        /// <summary>
        /// 把当前图纸概览导出成 JSON：与图纸同目录的 &lt;dwg&gt;.cadai.json。
        /// 给 accoreconsole 无头批处理用 —— 那边没有 HTTP、没有 Idle，只有命令。
        /// </summary>
        [CommandMethod("CADAI_EXPORT")]
        public static void ExportDrawing()
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc == null) { Write("CADAI_EXPORT: 没有打开的图纸"); return; }

            try
            {
                var path = AcadExport.ExportDrawing(doc);
                if (string.IsNullOrEmpty(path)) Write("CADAI_EXPORT: 当前图未保存，无法确定输出位置");
                else Write("CADAI_EXPORT_OK " + path);
            }
            catch (System.Exception ex)
            {
                Write("CADAI_EXPORT_FAIL " + ex.Message);
            }
        }

        /// <summary>
        /// 图纸维护：单位补齐 + 清未使用的命名对象（图层/块定义/样式/线型）。
        /// 纯 API，没有 -PURGE 那串交互提示，适合 accoreconsole 脚本化调用。
        /// 不动几何。
        /// </summary>
        [CommandMethod("CADAI_MAINT")]
        public static void Maintenance()
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            try
            {
                var r = AcadMaint.Run(doc);
                Write("CADAI_MAINT_OK " + r);
            }
            catch (System.Exception ex)
            {
                Write("CADAI_MAINT_FAIL " + ex.Message);
            }
        }

        /// <summary>
        /// 图纸自检：与 check_drawing 工具同一套规则。
        /// 改完图敲一下，比肉眼靠谱；也可以给批量流程做出入口。
        /// </summary>
        [CommandMethod("AICHECK")]
        public static void CheckDrawingCommand()
        {
            try
            {
                var doc = AcApp.DocumentManager.MdiActiveDocument;
                if (doc == null) { Write("AICHECK: 没有打开的图纸"); return; }
                Write(AcadToolHost.RunCheckForCommand(doc));
            }
            catch (System.Exception ex)
            {
                Write("AICHECK 失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 原子批的文件入口：读一个 ops JSON，整批执行，结果写回同目录的
        /// &lt;ops&gt;.result.json。给 accoreconsole 批处理用（那边没有 HTTP）。
        ///
        ///   CADAI_OPS  → 提示输入 JSON 路径（脚本里用 (command "CADAI_OPS" "E:/x/ops.json")）
        /// </summary>
        [CommandMethod("CADAI_OPS")]
        public static void OpsCommand()
        {
            try
            {
                var doc = AcApp.DocumentManager.MdiActiveDocument;
                if (doc == null) { Write("CADAI_OPS: 没有打开的图纸"); return; }

                var opts = new Autodesk.AutoCAD.EditorInput.PromptStringOptions("\nops JSON 文件路径: ");
                opts.AllowSpaces = true;

                var res = doc.Editor.GetString(opts);
                if (res.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK) return;

                var path = (res.StringResult ?? "").Trim().Trim('"');
                if (path.Length == 0) return;
                if (!System.IO.File.Exists(path)) { Write("CADAI_OPS: 找不到 " + path); return; }

                Newtonsoft.Json.Linq.JObject body;
                try
                {
                    body = Newtonsoft.Json.Linq.JObject.Parse(System.IO.File.ReadAllText(path));
                }
                catch (System.Exception ex)
                {
                    Write("CADAI_OPS: JSON 解析失败 — " + ex.Message);
                    return;
                }

                var host = new AcadToolHost();
                var json = host.RunOpsForCommand(doc, body);

                var outPath = path + ".result.json";
                try { System.IO.File.WriteAllText(outPath, json); } catch { outPath = "(写入失败)"; }

                Write("CADAI_OPS " + AcadToolHost.SummarizeOps(json) + " -> " + outPath);
            }
            catch (System.Exception ex)
            {
                Write("CADAI_OPS 失败：" + ex.Message);
            }
        }

        [CommandMethod("AICHAT")]
        public void AiChat()
        {
            try
            {
                var url = CadHost.Start();
                var cfg = AppConfig.Load();

                // 配置里指定用浏览器（老版本 CAD 的输入法兼容兜底）
                if (string.Equals(cfg.ui_mode, "browser", StringComparison.OrdinalIgnoreCase))
                {
                    AiWeb();
                    return;
                }

                // 首选：停靠进 AutoCAD 主窗口
                if (PaletteHost.IsRuntimeAvailable())
                {
                    PaletteHost.Show(url, IsDarkTheme());
                    Write("AI 面板已停靠。可用 AICHAT 重新唤起，AIHIDE 隐藏，AIWEB 改用浏览器。");
                    return;
                }

                // 兜底：没有 WebView2 运行时才开浏览器
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                Write("未检测到 WebView2 运行时，已改用浏览器打开：" + url);
            }
            catch (System.Exception ex)
            {
                Write("打开面板失败：" + ex.Message);
            }
        }

        [CommandMethod("AIWEB")]
        public void AiWeb()
        {
            try
            {
                var url = CadHost.Start();
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                Write("已在浏览器打开：" + url + "（面板与这里共用同一份对话历史与配置）");
            }
            catch (System.Exception ex)
            {
                Write("打开浏览器失败：" + ex.Message);
            }
        }

        [CommandMethod("AIHIDE")]
        public void AiHide()
        {
            PaletteHost.Hide();
            Write("AI 面板已隐藏（服务仍在运行，AICHAT 可再次唤出）。");
        }

        /// <summary>
        /// COLORTHEME：0 = 深色，1 = 浅色。让面板跟随 CAD 主题，避免白面板配黑界面。
        /// </summary>
        private static bool IsDarkTheme()
        {
            try
            {
                var v = AcApp.GetSystemVariable("COLORTHEME");
                return Convert.ToInt32(v) == 0;
            }
            catch { return true; }
        }

        [CommandMethod("AICFG")]
        public void AiConfig()
        {
            try
            {
                var cfg = AppConfig.Load();
                cfg.Save(); // 文件不存在时先落一份默认配置
                Process.Start(new ProcessStartInfo("notepad.exe", cfg.FilePath) { UseShellExecute = true });
                Write("配置文件：" + cfg.FilePath);
                Write("提示：现在是多供应商结构，改 suppliers 里对应条目。"
                    + "顶层 api_key/api_endpoint/model 只是当前供应商的投影，会被覆盖。"
                    + "日常切换直接敲 AIPROV，或在面板「设置 → 供应商」里选。");
            }
            catch (System.Exception ex)
            {
                Write("打开配置失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 命令行切换供应商，不用开面板。适合部署/排障时快速验不同家的 Key。
        /// </summary>
        [CommandMethod("AIPROV")]
        public void AiProviders()
        {
            try
            {
                var cfg = AppConfig.Load();
                if (cfg.suppliers == null || cfg.suppliers.Count == 0)
                {
                    Write("还没有任何供应商配置，先执行 AICFG 或打开面板「设置」。");
                    return;
                }

                var names = new System.Collections.Generic.List<string>();
                foreach (var kv in cfg.suppliers) names.Add(kv.Key);

                Write("可用供应商（* 表示当前）：");
                for (int i = 0; i < names.Count; i++)
                {
                    var s = cfg.suppliers[names[i]] ?? new SupplierConfig();
                    var mark = string.Equals(names[i], cfg.current_supplier, StringComparison.Ordinal) ? "* " : "  ";
                    Write("  " + (i + 1) + ". " + mark + names[i]
                        + " · " + (string.IsNullOrWhiteSpace(s.model) ? "(未填模型)" : s.model)
                        + " · " + (string.IsNullOrWhiteSpace(s.api_key) ? "未填 Key" : "已有 Key")
                        + (s.vision ? " · 支持视觉" : ""));
                }
                Write(cfg.VisionConfigured
                    ? "视觉模型：" + cfg.VisionEndpoint().Model + "（来源 " + cfg.vision_supplier + "）"
                    : "视觉模型：未配置（图片直接发当前模型）");

                var doc = AcApp.DocumentManager.MdiActiveDocument;
                if (doc == null) return;

                var opts = new Autodesk.AutoCAD.EditorInput.PromptStringOptions(
                    "\n输入序号或名称切换（直接回车取消）: ");
                opts.AllowSpaces = true;

                var res = doc.Editor.GetString(opts);
                if (res.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK) return;

                var input = (res.StringResult ?? "").Trim();
                if (input.Length == 0) return;

                int idx;
                string target = null;
                if (int.TryParse(input, out idx) && idx >= 1 && idx <= names.Count)
                    target = names[idx - 1];
                else
                    target = cfg.ResolveSupplierName(input);

                if (target == null)
                {
                    Write("没有叫「" + input + "」的供应商。");
                    return;
                }

                cfg.current_supplier = target;
                cfg.Normalize();
                cfg.Save();
                Write("已切换到「" + target + "」：" + cfg.model + " @ " + cfg.api_endpoint
                    + "。面板里下一句话即生效。");
            }
            catch (System.Exception ex)
            {
                Write("切换供应商失败：" + ex.Message);
            }
        }

        [CommandMethod("AISTOP")]
        public void AiStop()
        {
            CadHost.Stop();
            Write("服务已停止。重新执行 AICHAT 可再次启动。");
        }

        [CommandMethod("AISTATUS")]
        public void AiStatus()
        {
            var url = CadHost.Url;
            Write(url == null ? "服务未运行。" : "服务运行中：" + url);
        }

        /// <summary>
        /// 两个 DLL 是同一批编译的。如果 Core 明显旧于 Acad，说明 bundle 或 dist
        /// 被部分覆盖过（曾因系统时间回退导致增量编译跳过 Core），工具表会是旧的。
        /// 这种情况不报错、只提示，避免用户对着"功能没生效"排查半天。
        /// </summary>
        private static void WarnIfCoreStale()
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
                var acad = System.IO.Path.Combine(dir, "CadAi.Acad.dll");
                var core = System.IO.Path.Combine(dir, "CadAi.Core.dll");
                if (!System.IO.File.Exists(acad) || !System.IO.File.Exists(core)) return;

                var gap = System.IO.File.GetLastWriteTime(acad) - System.IO.File.GetLastWriteTime(core);
                if (gap.TotalDays >= 1)
                {
                    Write("警告：CadAi.Core.dll 比 CadAi.Acad.dll 旧 " + Math.Round(gap.TotalDays)
                        + " 天，两者版本可能不一致（工具表会是旧的）。"
                        + "请关闭 CAD 后重新运行 install-autoload.bat，或重新拷贝 dist 目录。");
                }
            }
            catch { }
        }

        /// <summary>
        /// 把当前视图截图保存到临时目录，用于排查 capture_view 的绘图链路。
        /// 在 accoreconsole 里也能跑，不依赖消息循环和面板。
        /// </summary>
        [CommandMethod("AICAP")]
        public void AiCapture()
        {
            try
            {
                var doc = AcApp.DocumentManager.MdiActiveDocument;
                if (doc == null) { Write("没有打开的图纸"); return; }

                var path = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(),
                    "cadai_cap_" + DateTime.Now.ToString("HHmmss") + ".png");

                Write("截图开始：" + path);
                var json = AcadToolHost.CaptureToFile(doc, 1600, path);
                Write(json);
            }
            catch (System.Exception ex)
            {
                Write("截图失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 面板/服务自检：一次把地址、运行时版本、缓存目录、最近错误打出来。
        /// 面板白屏时先跑这个，比在面板里点什么都快。
        /// </summary>
        [CommandMethod("AIDIAG")]
        public void AiDiagnostics()
        {
            try
            {
                var self = typeof(Plugin).Assembly;
                Write("版本：v" + self.GetName().Version + " (build "
                    + System.IO.File.GetLastWriteTime(self.Location).ToString("yyyy-MM-dd HH:mm") + ")");
                Write("程序集：" + self.Location);

                Write("服务地址：" + (CadHost.IsRunning ? CadHost.Url : "(未启动)"));

                var rt = CadHost.RuntimePath;
                Write("主代理入口：" + rt + "（存在=" + System.IO.File.Exists(rt) + "）");

                Write("面板：已创建=" + (PaletteHost.IsVisible ? "可见" : "不可见或未创建"));

                Write("WebView2 运行时：" + PaletteHost.RuntimeVersion());

                // 0 是正常。非 0 说明有工具调用起了嵌套消息循环，队列被提前执行 ——
                // 那种情况下「超时后不重复执行」的保证不成立，要回来查。
                Write("OnIdle 重入次数：" + CadDispatcher.ReentryCount + "（正常为 0）");


                var udf = PaletteHost.UserDataFolder();
                var exists = System.IO.Directory.Exists(udf);
                long mb = 0;
                try
                {
                    if (exists)
                        foreach (var f in System.IO.Directory.GetFiles(udf, "*", System.IO.SearchOption.AllDirectories))
                            mb += new System.IO.FileInfo(f).Length;
                }
                catch { }

                Write("面板缓存目录：" + udf + "（存在=" + exists + "，约 " + Math.Round(mb / 1048576.0, 1) + " MB）");

                var err = PaletteHost.LastError;
                Write("最近错误：" + (string.IsNullOrEmpty(err) ? "(无)" : err));

                Write("提示：白屏时先关 CAD，删除上面那个缓存目录，再重开。");
            }
            catch (System.Exception ex)
            {
                Write("自检失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 直接读取一个文件并打印解析结果（不经过模型）。
        /// 用来验证 xlsx / docx / 文本 / 图片的解析是否正常。
        /// </summary>
        [CommandMethod("AIREAD")]
        public void AiReadFile()
        {
            try
            {
                var doc = AcApp.DocumentManager.MdiActiveDocument;
                if (doc == null) { Write("没有打开的图纸"); return; }

                var opts = new Autodesk.AutoCAD.EditorInput.PromptStringOptions("\n文件路径: ");
                opts.AllowSpaces = true;

                var res = doc.Editor.GetString(opts);
                if (res.Status != Autodesk.AutoCAD.EditorInput.PromptStatus.OK) return;

                var path = res.StringResult.Trim().Trim('"');
                Write(AcadToolHost.ReadFileForDiagnostics(doc, path));
            }
            catch (System.Exception ex)
            {
                Write("读取失败：" + ex.Message);
            }
        }

        private static bool IsCoreConsole()
        {
            try
            {
                return string.Equals(System.Diagnostics.Process.GetCurrentProcess().ProcessName,
                    "accoreconsole", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static void Write(string msg)
        {
            try
            {
                var doc = AcApp.DocumentManager.MdiActiveDocument;
                if (doc != null) doc.Editor.WriteMessage("\n[CadAI] " + msg + "\n");
            }
            catch { }
        }
    }
}
