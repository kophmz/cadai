using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Newtonsoft.Json.Linq;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadAi.Acad
{
    /// <summary>
    /// 图纸级操作的任务队列。
    ///
    /// 为什么要有它：DocumentManager.Open/Add/Close 不能在 Application.Idle 回调里做
    /// （实测会触发 CAD 的未处理 NRE，弹模态框把主线程和 HTTP 队列一起堵死）。
    /// 这些东西必须由真正的命令上下文执行，也就是
    /// [CommandMethod("CADAI_DOCOP", CommandFlags.Session)]。
    ///
    /// 数据流：
    ///   HTTP 线程 → 入队 → SendStringToExecute("CADAI_DOCOP") → 命令在主线程出队执行
    ///             → 结果写回 TaskCompletionSource → HTTP 线程返回
    ///
    /// 一个命令只做一件结构性操作，做完就退出；队列里还有就再排一次，
    /// 免得连续开关图把 CAD 顶住。
    /// </summary>
    internal static class DocJobs
    {
        private const string CommandName = "CADAI_DOCOP";

        private sealed class Job
        {
            public string Tool;
            public JObject Args;
            public TaskCompletionSource<string> Tcs;

            /// <summary>
            /// 调用方已经超时放弃。出队时必须跳过 —— 否则调用方拿到"失败"之后
            /// 图纸还会被真的开/关一次，日志和实际状态就对不上了。
            /// </summary>
            public volatile bool Cancelled;
        }

        private static readonly ConcurrentQueue<Job> Pending = new ConcurrentQueue<Job>();
        private static int _pumping;

        /// <summary>HTTP 线程调用：排队、触发命令、等结果。</summary>
        public static string Run(string tool, JObject args, int timeoutMs)
        {
            var job = new Job
            {
                Tool = tool,
                Args = args ?? new JObject(),
                Tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            Pending.Enqueue(job);
            AcadToolHost.DocTrace("queue: " + tool);
            Pump();

            if (!job.Tcs.Task.Wait(timeoutMs))
            {
                // 标记作废：命令上下文稍后出队时会跳过，不再偷偷执行
                job.Cancelled = true;
                AcadToolHost.DocTrace("queue: 超时作废 " + tool);
                throw new TimeoutException(
                    "CAD 在 " + timeoutMs + "ms 内没有执行 " + tool
                    + "（可能正被模态对话框或长命令占用）。关掉对话框后重试。");
            }

            return job.Tcs.Task.GetAwaiter().GetResult();
        }

        private static void Pump()
        {
            if (Interlocked.CompareExchange(ref _pumping, 1, 0) != 0) return;

            try
            {
                Trigger();
            }
            catch (Exception ex)
            {
                _pumping = 0;
                AcadToolHost.DocTrace("queue: 触发失败 " + ex.GetType().Name + ": " + ex.Message);
                FailAll("触发 CADAI_DOCOP 失败：" + ex.Message);
            }
        }

        private static void Trigger()
        {
            // SendStringToExecute 要在主线程上调；不在主线程就借 Idle 派发过去
            if (CadDispatcher.IsMainThread)
            {
                SendOrDrainInline();
                return;
            }

            CadDispatcher.Run(() => { SendOrDrainInline(); return true; }, 30000);
        }

        private static void SendOrDrainInline()
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc == null)
            {
                // 没有文档时 SendStringToExecute 无处可发：就地执行。
                // 此时没有可关闭的图，正是风险最低的 state。
                DrainInline();
                return;
            }

            doc.SendStringToExecute(CommandName + "\n", true, false, false);
            AcadToolHost.DocTrace("queue: 已排队到 " + CommandName);
        }

        /// <summary>由 CADAI_DOCOP 命令调用（主线程、命令上下文）。</summary>
        public static void RunPending()
        {
            try
            {
                Job job;
                while (Pending.TryDequeue(out job))
                {
                    if (job.Cancelled)
                    {
                        AcadToolHost.DocTrace("cmd: 跳过已作废 " + job.Tool);
                        continue;
                    }

                    var t0 = DateTime.Now;
                    AcadToolHost.DocTrace("cmd: 执行 " + job.Tool);
                    string result;
                    try
                    {
                        result = Execute(job);
                    }
                    catch (Exception ex)
                    {
                        AcadToolHost.DocTrace("cmd: 异常 " + ex.GetType().Name + ": " + ex.Message);
                        result = "{\"code\":\"DOC_TOOL_FAILED\",\"error\":\"" + Escape(ex.Message) + "\"}";
                    }
                    AcadToolHost.DocTrace("cmd: 完成 " + job.Tool + " "
                        + (int)(DateTime.Now - t0).TotalMilliseconds + "ms");
                    job.Tcs.TrySetResult(result);

                    // 结构性操作一次一件，做完让 CAD 喘口气
                    if (job.Tool != "save_drawing") break;
                }
            }
            finally
            {
                _pumping = 0;
                if (!Pending.IsEmpty) Pump();
            }
        }

        private static string Execute(Job job)
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            switch (job.Tool)
            {
                case "new_drawing": return AcadToolHost.DoNew(job.Args);
                case "open_drawing": return AcadToolHost.DoOpen(job.Args);
                case "save_drawing": return AcadToolHost.DoSave(doc, job.Args);
                case "close_drawing": return AcadToolHost.DoClose(doc, job.Args);
                default: return "{\"error\":\"未知的图纸操作：" + Escape(job.Tool) + "\"}";
            }
        }

        private static void DrainInline()
        {
            Job job;
            while (Pending.TryDequeue(out job))
            {
                if (job.Cancelled) { AcadToolHost.DocTrace("queue: 跳过已作废 " + job.Tool); continue; }

                AcadToolHost.DocTrace("queue: 就地执行 " + job.Tool);
                try { job.Tcs.TrySetResult(Execute(job)); }
                catch (Exception ex) { job.Tcs.TrySetResult("{\"code\":\"DOC_TOOL_FAILED\",\"error\":\"" + Escape(ex.Message) + "\"}"); }
            }
            _pumping = 0;
        }

        private static void FailAll(string msg)
        {
            Job job;
            while (Pending.TryDequeue(out job))
                job.Tcs.TrySetResult("{\"code\":\"DOC_TOOL_FAILED\",\"error\":\"" + Escape(msg) + "\"}");
        }

        private static string Escape(string s)
        {
            return (s ?? "").Replace("\\", "\\\\").Replace("\"", "'").Replace("\r", " ").Replace("\n", " ");
        }
    }
}
