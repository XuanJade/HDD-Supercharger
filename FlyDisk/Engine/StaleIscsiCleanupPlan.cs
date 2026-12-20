// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
// FlyDisk is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License
// as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version.
//
using System;
using System.Collections.Generic;
using FlyDisk.EngineIpc;

namespace FlyDisk.Engine
{
    /// <summary>FD-001：启动残留清理可以做什么。任何不能证明无主的会话/门户都必须保留。</summary>
    internal enum StaleIscsiCleanupMode
    {
        SkipAll,
        CleanAll,
        CleanUnprotectedOnly,
    }

    /// <summary>当前仍由 EngineHost 持有的 iSCSI 会话（IQN + 监听端口）。</summary>
    internal sealed class StaleIscsiTargetIdentity
    {
        public string TargetIqn { get; init; } = string.Empty;
        public string ListenAddress { get; init; } = string.Empty;
        public int ListenPort { get; init; }
    }

    /// <summary>
    /// 纯决策：把 EngineHostClient 的三态探测结果翻译成启动清理计划。
    /// 只有确定没有宿主、宿主明确答复没有会话、或强制本地引擎时才整套清理；
    /// 宿主有活会话时只保护这些会话的 IQN/端口，剩余无主残留仍可清理。
    /// </summary>
    internal sealed class StaleIscsiCleanupPlan
    {
        public StaleIscsiCleanupMode Mode { get; }
        public IReadOnlyList<StaleIscsiTargetIdentity> ProtectedTargets { get; }
        public string Reason { get; }

        private StaleIscsiCleanupPlan(StaleIscsiCleanupMode mode, IReadOnlyList<StaleIscsiTargetIdentity> protectedTargets, string reason)
        {
            Mode = mode;
            ProtectedTargets = protectedTargets;
            Reason = reason;
        }

        public bool ProtectsTarget(string? targetName)
            => IsProtectedTarget(targetName, ProtectedTargets);

        public bool ProtectsPortal(int candidatePort)
            => IsProtectedPortal(candidatePort, ProtectedTargets);

        public static StaleIscsiCleanupPlan Create(string baseIqn, string listenAddress, int listenPort,
            EngineHostSessionProbeResult? probe)
        {
            if (probe == null) return NoCleanup("missing EngineHost session probe");
            if (probe.State == EngineHostSessionProbeState.Failed)
                return NoCleanup("host probe failed: " + (probe.Error ?? "unknown error"));
            if (probe.State == EngineHostSessionProbeState.LocalEngineForced || probe.State == EngineHostSessionProbeState.NoHost)
                return CleanEverything("host probe=" + probe.State);
            if (probe.State != EngineHostSessionProbeState.HostAnswered)
                return NoCleanup("unknown host probe state " + (int)probe.State);

            IReadOnlyList<SessionDescriptorWire>? sessions = probe.Sessions;
            if (sessions == null) return NoCleanup("host answered without a session list");
            if (sessions.Count == 0) return CleanEverything("host answered with no live sessions");

            var protectedTargets = new List<StaleIscsiTargetIdentity>(sessions.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SessionDescriptorWire? session in sessions)
            {
                DiskConfigWire? cfg = session?.Config;
                string iqn = cfg?.TargetIqn?.Trim() ?? string.Empty;
                int port = cfg?.ListenPort ?? 0;
                if (iqn.Length == 0 || port < 1 || port > 65535)
                    return NoCleanup("live session descriptor lacks a valid IQN/port");
                string key = iqn + "\0" + port;
                if (!seen.Add(key)) continue;
                protectedTargets.Add(new StaleIscsiTargetIdentity
                {
                    TargetIqn = iqn,
                    ListenAddress = cfg!.ListenAddress ?? string.Empty,
                    ListenPort = port,
                });
            }

            if (protectedTargets.Count == 0) return NoCleanup("no usable live session identity");
            return new StaleIscsiCleanupPlan(StaleIscsiCleanupMode.CleanUnprotectedOnly, protectedTargets,
                $"{sessions.Count} live session(s); protect {protectedTargets.Count} distinct IQN/port pair(s)");
        }

        internal static bool IsProtectedTarget(string? targetName, IReadOnlyList<StaleIscsiTargetIdentity>? protectedTargets)
        {
            if (protectedTargets == null || string.IsNullOrWhiteSpace(targetName)) return false;
            foreach (StaleIscsiTargetIdentity target in protectedTargets)
            {
                if (target is null) continue;
                if (string.Equals(target.TargetIqn, targetName, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        internal static bool IsProtectedPortal(int candidatePort, IReadOnlyList<StaleIscsiTargetIdentity>? protectedTargets)
        {
            if (protectedTargets == null || candidatePort < 1) return false;
            foreach (StaleIscsiTargetIdentity target in protectedTargets)
            {
                if (target is null) continue;
                if (target.ListenPort == candidatePort) return true;
            }
            return false;
        }

        private static StaleIscsiCleanupPlan NoCleanup(string reason)
            => new(StaleIscsiCleanupMode.SkipAll, Array.Empty<StaleIscsiTargetIdentity>(), reason);

        private static StaleIscsiCleanupPlan CleanEverything(string reason)
            => new(StaleIscsiCleanupMode.CleanAll, Array.Empty<StaleIscsiTargetIdentity>(), reason);
    }
}
