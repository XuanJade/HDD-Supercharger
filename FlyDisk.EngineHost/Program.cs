// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
// ...
using System;
using System.Diagnostics;
using System.Linq;
using System.ServiceProcess;
using System.Threading.Tasks;
using FlyDisk.Engine;
using FlyDisk.EngineIpc;

namespace FlyDisk.EngineHost
{
    internal static class Program
    {
        private const string ServiceName = "FlyDiskEngineHost";

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Contains("--service"))
            {
                ServiceBase.Run(new EngineHostService());
                return 0;
            }

            string? pipeName = null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--pipe") { pipeName = args[i + 1]; break; }
            }

            var server = new EngineHostServer(pipeName);
            server.Start();

            // 独立宿主：没有会话且没有客户端持续一段时间后自动退出；
            // 有会话时持续运行，UI 崩溃/退出不会影响已挂载卷。
            var idleSince = Environment.TickCount64;
            while (!server.WaitForShutdownAsync().IsCompleted)
            {
                if (server.WaitForShutdownAsync().Wait(500)) break;
                if (!server.HasSessions && !server.HasClients)
                {
                    if (Environment.TickCount64 - idleSince >= 120_000)
                    {
                        server.RequestShutdown();
                        break;
                    }
                }
                else
                {
                    idleSince = Environment.TickCount64;
                }
            }

            server.Dispose();
            return 0;
        }
    }

    internal sealed class EngineHostService : ServiceBase
    {
        private EngineHostServer? _server;

        public EngineHostService()
        {
            ServiceName = "FlyDiskEngineHost";
            CanShutdown = true;
            CanStop = true;
        }

        protected override void OnStart(string[] args)
        {
            _server = new EngineHostServer(null, allowIdleShutdown: false);
            _server.Start();
        }

        protected override void OnStop()
        {
            EngineHostServer? server = _server;
            _server = null;
            if (server == null) return;
            bool disposed = false;
            try
            {
                // FD-020：服务停 SCM 的总等待有上限（20 秒 < 默认 30 秒 SCM）。任务在后台收尾，超预算时尽快返回 SCM。
                Task<bool> shutdown = Task.Run(() => server.ShutdownAllAndStop());
                bool finished = EngineHostServer.WaitForShutdownTask(shutdown, EngineHostServer.ServiceStopBudgetMs, out bool all);
                if (!finished)
                {
                    LogService.DebugFile($"EngineHost service stop: exceeded {EngineHostServer.ServiceStopBudgetMs} ms budget; returning to SCM while cleanup continues in background");
                    try { server.RequestShutdown(); } catch { }
                    return; // 不 Dispose：后台清理任务仍在使用 server
                }
                // FD-010：仍要消费并记录结果，不能把 false 静默丢弃。
                if (!all) LogService.DebugFile("EngineHost service stop: one or more session shutdown requests did not report cleanupComplete");
                disposed = true;
            }
            catch (Exception ex) { LogService.DebugFile($"EngineHost service stop: shutdown cleanup exception: {ex.Message}"); }
            if (disposed) { try { server.Dispose(); } catch { } }
        }

        protected override void OnShutdown()
        {
            OnStop();
            base.OnShutdown();
        }
    }
}
