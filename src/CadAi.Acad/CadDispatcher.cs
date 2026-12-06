using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadAi.Acad
{
    /// <summary>
    /// AutoCAD 的数据库 API 只能在主线程、并且持文档锁访问。
    /// HTTP 请求线程不能直接调用，所以统一把委托塞进队列，
    /// 由 Application.Idle（主线程消息循环空闲时）取出来执行，
    /// 调用方通过 TaskCompletionSource 拿结果。
    ///
    /// 这是整个插件最容易翻车的地方，别绕过它直接调 API。
    /// </summary>
    internal static class CadDispatcher
    {
        /// <summary>
        /// 队列条目。比裸 Action 多包一层，是为了带上"调用方已经放弃"的标记 ——
        /// 超时之后如果队列里只剩一个 Action，谁也无法知道它还要不要执行，
        /// 于是它照样跑，写操作就落盘了，而调用方拿到的是"失败"。
        /// </summary>
        private sealed class Item
        {
            public Action Work;

            /// <summary>调用方已超时放弃。出队时看到它就跳过，不再碰图。</summary>
            public volatile bool Cancelled;

            /// <summary>
            /// 主线程已开始执行这个任务。
            /// 用来区分两种超时：「没出队」（肯定没写）和「执行中被卡住」（可能写了一半）。
            /// 出队后、调用 Work() 之前置位，所以它一旦为 true，Work 至少进过一次。
            /// </summary>
            public volatile bool Started;
        }

        /// <summary>
        /// 调度超时。带 Started：调用方据此判断「图有没有可能被改过」，
        /// 从而给出 outcome=not_applied 还是 unknown。
        /// </summary>
        internal sealed class DispatchTimeoutException : TimeoutException
        {
            public bool Started { get; private set; }
            public DispatchTimeoutException(string message, bool started) : base(message)
            {
                Started = started;
            }
        }

        private static readonly ConcurrentQueue<Item> Queue = new ConcurrentQueue<Item>();
        private static int _initialized;

        private static int _idleDepth;      // OnIdle 当前嵌套层数（0 = 不在里面，>1 = 重入）
        private static int _reentryCount;   // 观测：OnIdle 被重入的次数（正常应为 0）

        /// <summary>
        /// 诊断用：OnIdle 重入次数。0 是正常。
        /// 非 0 说明有 Work() 起了嵌套消息循环 —— 那时队列会被提前执行，
        /// 「超时后不重复执行」的保证在某些阻塞形态下不成立。
        /// </summary>
        internal static int ReentryCount { get { return Volatile.Read(ref _reentryCount); } }

        /// <summary>
        /// 文档结构变更（新建/打开/关闭）之后必须让出一轮 Idle。
        ///
        /// 踩过的坑：同一轮 Idle 里"关掉一张图"紧接着"读 MdiActiveDocument"，
        /// 会卡死在 CAD 原生层 —— 关图后文档集合正在重建，此时再取当前文档要等消息泵，
        /// 而我们正占着这个消息泵，于是双方互等。日志表现为关图那条之后就再无输出，
        /// 界面上也没有任何对话框。所以这类操作做完就把本轮 Idle 结束掉。
        /// </summary>
        private static volatile bool _settle;

        /// <summary>主线程 id。供"必须在主线程调、但又不能排进 Idle 等自己"的场景判断。</summary>
        private static int _mainThreadId;

        public static bool IsMainThread
        {
            get { return _mainThreadId != 0 && Environment.CurrentManagedThreadId == _mainThreadId; }
        }

        public static void RequireSettle() { _settle = true; }

        public static void Initialize()
        {
            if (Interlocked.Exchange(ref _initialized, 1) == 1) return;
            _mainThreadId = Environment.CurrentManagedThreadId;
            AcApp.Idle += OnIdle;
        }

        private static void OnIdle(object sender, EventArgs e)
        {
            // 观测用：Idle 理论上不该重入，但 Work() 里如果起了嵌套消息循环（比如 pick），
            // 就会在嵌套层再进一次 OnIdle —— 那时队列任务会被提前执行，"超时"机制在某些
            // 阻塞形态下根本不触发。这里只计数，不改行为：在没有「重入真实发生过」的证据之前
            // 动调度逻辑，风险大于收益。看 ReentryCount 有值了再来改。
            //
            // 用深度计数而不是布尔标志：布尔标志下，内层退出时会把标志清 0，
            // 而外层还在跑 —— 之后再进来的那层就被当成"首次"，重入被漏计。
            // 这条观测正是"要不要改调度"的唯一依据，漏计等于依据无效。
            if (Interlocked.Increment(ref _idleDepth) > 1)
                Interlocked.Increment(ref _reentryCount);

            try
            {
                Item item;
                var budget = 0;
                // 单次 Idle 最多跑 16 个任务，避免长时间占着消息循环造成界面卡顿
                while (budget++ < 16 && Queue.TryDequeue(out item))
                {
                    // 调用方已经超时走了。这里跳过，不然写操作会在"报失败"之后悄悄落盘。
                    // 注意：判断与 Work() 之间仍有微秒级窗口，Cancelled 在那一瞬被置位时任务仍会执行 ——
                    // 这个窗口无法消除（不能拿锁把整个主线程消息循环卡住），但它是微秒级，
                    // 而缺陷原本是"必然执行"，改后是"理论上极小概率执行"。
                    if (item.Cancelled) continue;

                    // 先置 Started 再执行：这样「超时且 Started=true」一定意味着
                    // Work 已经开始跑，图有可能被改过一半。
                    item.Started = true;

                    try { item.Work(); }
                    catch { /* 异常已经通过 TaskCompletionSource 传给调用方 */ }

                    if (_settle)
                    {
                        _settle = false;
                        break;
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _idleDepth);
            }
        }

        public static T Run<T>(Func<T> fn, int timeoutMs = 120000)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var item = new Item();
            item.Work = () =>
            {
                try { tcs.TrySetResult(fn()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            };
            Queue.Enqueue(item);

            if (!tcs.Task.Wait(timeoutMs))
            {
                // 先标记放弃，再抛。顺序反了（先抛后标记）在极端调度下会漏掉这个标记。
                item.Cancelled = true;
                var started = item.Started;
                throw new DispatchTimeoutException(
                    "CAD 主线程 " + timeoutMs + "ms 内无响应（可能正被模态对话框或长命令占用）。"
                    + (started
                        ? "任务已经开始执行、但没能在期限内结束 —— 如果它是写操作，图上可能已有部分改动，"
                          + "先 check_drawing 或 get_drawing_info 确认现状，不要盲目重试。"
                        : "任务还没轮到执行，图纸没有被这次调用改动。"),
                    started);
            }

            try { return tcs.Task.GetAwaiter().GetResult(); }
            catch (AggregateException ae)
            {
                throw ae.InnerException ?? ae;
            }
        }
    }
}
