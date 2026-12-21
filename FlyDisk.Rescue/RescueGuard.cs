// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
// SPDX-License-Identifier: GPL-3.0-or-later
//
// FD-022 / FD-126：Rescue 的引擎活动守卫。名字可能被改、只查一次也可能有竞态；
// 因此同时检查：进程名、整机单实例互斥体、FlyDiskEngineHost 服务、默认 EngineHost 管道。
// 任何一项存在或无法确认 → 不放行；救援命令在真正改盘前还会再次检查。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipes;
using System.ServiceProcess;
using System.Threading;

namespace FlyDisk.Rescue
{
    internal sealed class RescueGuardReport
    {
        public List<string> Blockers { get; } = new();
        public bool Unknown { get; set; }
        public bool Safe => Blockers.Count == 0;
    }

    internal static class RescueGuard
    {
        internal const string SingleInstanceMutexName = "Global\\FlyDisk.SingleInstance";
        internal const string EnginePipeName = "FlyDisk.EngineHost";
        internal const string EngineHostServiceName = "FlyDiskEngineHost";
        internal static readonly string[] ProcessNames = { "FlyDisk", "FlyDisk.EngineHost" };

        /// <summary>只读探测 FlyDisk 进程/服务/管道/单实例锁。不得把查询失败或无法访问当作“没有引擎”。</summary>
        public static RescueGuardReport Inspect()
        {
            var report = new RescueGuardReport();
            foreach (string name in ProcessNames)
            {
                try
                {
                    Process[] processes = Process.GetProcessesByName(name);
                    try
                    {
                        if (processes.Length > 0)
                            report.Blockers.Add(name + ".exe PID " + string.Join(",", System.Linq.Enumerable.Select(processes, p => p.Id)));
                    }
                    finally { foreach (Process p in processes) p.Dispose(); }
                }
                catch (Exception ex)
                {
                    report.Unknown = true;
                    report.Blockers.Add($"无法确认进程 {name} 是否在运行：{ex.Message}");
                }
            }

            // 即使 exe 被改名，主程序仍持有整机 Global 单实例互斥体（FD-021）。
            try
            {
                if (Mutex.TryOpenExisting(SingleInstanceMutexName, out Mutex? mutex))
                {
                    using (mutex) report.Blockers.Add("FlyDisk 单实例互斥体仍存在（主程序可能已改名但仍在运行）");
                }
            }
            catch (Exception ex)
            {
                report.Unknown = true;
                report.Blockers.Add($"无法查询 FlyDisk 单实例互斥体（状态未知）：{ex.Message}");
            }

            try
            {
                using var service = new ServiceController(EngineHostServiceName);
                ServiceControllerStatus status;
                try { status = service.Status; }
                catch (InvalidOperationException) { status = ServiceControllerStatus.Stopped; } // 服务未安装
                if (status != ServiceControllerStatus.Stopped)
                    report.Blockers.Add($"FlyDiskEngineHost 服务状态：{status}（可能持有会话）");
            }
            catch (Exception ex)
            {
                report.Unknown = true;
                report.Blockers.Add($"无法确认 FlyDiskEngineHost 服务状态：{ex.Message}");
            }

            try
            {
                using var pipe = new NamedPipeClientStream(".", EnginePipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    pipe.Connect(80);
                    report.Blockers.Add("EngineHost 命名管道 " + EnginePipeName + " 正在监听（引擎可能仍持有会话）");
                }
                catch (System.TimeoutException) { /* 没有监听实例 */ }
                catch (System.IO.IOException) { /* 典型为 ERROR_FILE_NOT_FOUND：未监听 */ }
                catch (UnauthorizedAccessException ex)
                {
                    report.Unknown = true;
                    report.Blockers.Add($"EngineHost 管道无法访问（可能存在但权限不足）：{ex.Message}");
                }
            }
            catch (Exception ex)
            {
                report.Unknown = true;
                report.Blockers.Add($"无法确认 EngineHost 管道状态：{ex.Message}");
            }

            return report;
        }

        public static string Describe(RescueGuardReport report)
        {
            if (report.Safe) return "未检测到 FlyDisk 进程 / EngineHost 服务 / 管道 / 单实例锁";
            return string.Join("；", report.Blockers);
        }
    }
}
