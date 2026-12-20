using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace FlyDisk.Engine
{
    /// <summary>
    /// FD-048：一次关机收尾请求的单调信号。
    /// 正常 Stop 持有生命周期锁时可能等 drain 弹框；Windows 关机又在 UI 线程同步进入
    /// TryStopForShutdown。如果关机只能等锁，锁内回调又等 UI，就会互相卡死。
    /// 请求者先置位再等锁，锁内等待者则可被这个信号打断；不改变停止安全门、账本口径或锁的顺序。
    /// </summary>
    internal sealed class ShutdownStopGate
    {
        private readonly ManualResetEventSlim _shutdown = new(false);

        public bool IsShutdownRequested => _shutdown.IsSet;

        /// <summary>新一轮启动（持生命周期锁）清掉上一轮的关机信号。</summary>
        public void ResetForStart() => _shutdown.Reset();

        /// <summary>由 TryStopForShutdown 在获取生命周期锁之前调用。</summary>
        public void RequestShutdown() => _shutdown.Set();

        /// <summary>
        /// 等 drain 询问结果；关机信号一到立即返回 1（与用户选择强制停止同义：停止等待，
        /// 由 FD-043 的 AbandonPendingWrites 保留可恢复的写回日志并落脏账本）。
        /// 询问在独立工作项上执行，持锁线程不再同步回调 UI。
        /// </summary>
        public int AwaitPrompt(Func<int> prompt, int pollMs = 20, Func<bool>? skipRequested = null)
        {
            if (_shutdown.IsSet || (skipRequested?.Invoke() ?? false)) return 1;
            Task<int> task = Task.Run(prompt);
            while (true)
            {
                // FD-064：用户确认「跳过本轮」与关机信号同义：停止等待该询问，走保留日志的放弃路径。
                if (_shutdown.IsSet || (skipRequested?.Invoke() ?? false))
                {
                    // 未被采用的询问即使以后失败，也不让异常浮出成为未观察任务异常。
                    _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    return 1;
                }
                if (task.IsCompleted) return task.GetAwaiter().GetResult();
                _shutdown.Wait(pollMs);
            }
        }

        /// <summary>
        /// 等真正空闲：没有关机信号时保持原行为（无限等待，任何超时都不能越过资源释放）；
        /// 收到关机信号后只再给 graceMs，超时返回 false 并由 interrupted 告知调用方有界退出。
        /// </summary>
        public bool WaitForIdle(Func<int, bool> waitForIdle, int sliceMs, int graceMs, int logIntervalMs,
            Action<long>? onStillWaiting, out long waitedMs, out bool interrupted)
        {
            waitedMs = 0;
            interrupted = false;
            long shutdownSince = _shutdown.IsSet ? Stopwatch.GetTimestamp() : 0;
            long nextLog = logIntervalMs;
            while (true)
            {
                if (waitForIdle(sliceMs)) return true;
                waitedMs += sliceMs;
                if (_shutdown.IsSet)
                {
                    if (shutdownSince == 0) shutdownSince = Stopwatch.GetTimestamp();
                    else if (Stopwatch.GetElapsedTime(shutdownSince).TotalMilliseconds >= graceMs)
                    {
                        interrupted = true;
                        return false;
                    }
                }
                if (onStillWaiting != null && waitedMs >= nextLog)
                {
                    onStillWaiting(waitedMs);
                    nextLog += logIntervalMs;
                }
            }
        }
    }
}
