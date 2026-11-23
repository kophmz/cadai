using System;
using System.IO;
using System.Reflection;
#if !NETFRAMEWORK
using System.Runtime.Loader;
#endif

namespace CadAi.Acad
{
    /// <summary>
    /// 依赖解析。AutoCAD 的探测路径是 acad.exe 所在目录，不是插件目录，
    /// 所以 Newtonsoft.Json、CadAi.Core 这类同目录 DLL 必须自己接回来。
    /// .NET Core 下同时挂 AssemblyLoadContext.Default.Resolving 更稳。
    ///
    /// 注意：本类不能引用任何 CadAi.Core 类型。JIT 会在调用方编译时解析签名，
    /// 一旦引用就会提前触发 Core 加载，跑到这里之前就失败了。
    /// </summary>
    internal static class Bootstrap
    {
        private static bool _done;

        public static void Ensure()
        {
            if (_done) return;
            _done = true;

            // 未处理异常落盘：AutoCAD 弹"应用程序的组件中发生了未经处理的异常"时，
            // 对话框里只有一句 NRE，看不到是谁抛的。这里把完整堆栈写进
            // %TEMP%\cadai_crash.log，排查真接照日志说话。
            try
            {
                AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
            }
            catch { }

            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
#if !NETFRAMEWORK
            // .NET Core+ 的默认 ALC 也要挂一遍；.NET Framework 没有这个概念
            AssemblyLoadContext.Default.Resolving += (ctx, name) => Load(name.Name + ".dll");
#endif
        }

        private static void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
        {
            try
            {
                var ex = e.ExceptionObject as System.Exception;
                var text = "==== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")
                           + (e.IsTerminating ? " (terminating)" : "") + " ====\r\n"
                           + (ex == null ? Convert.ToString(e.ExceptionObject) : ex.ToString())
                           + "\r\n\r\n";
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cadai_crash.log"),
                    text, System.Text.Encoding.UTF8);
            }
            catch { }
        }

        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            try { return Load(new AssemblyName(args.Name).Name + ".dll"); }
            catch { return null; }
        }

        private static Assembly Load(string fileName)
        {
            try
            {
                var dir = Path.GetDirectoryName(typeof(Bootstrap).Assembly.Location);
                if (string.IsNullOrEmpty(dir)) return null;
                var path = Path.Combine(dir, fileName);
                if (File.Exists(path)) return Assembly.LoadFrom(path);
            }
            catch { }
            return null;
        }
    }
}
