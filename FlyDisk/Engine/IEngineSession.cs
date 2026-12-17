// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
// ...
using System;
using System.Collections.Generic;
using FlyDisk.Models;

namespace FlyDisk.Engine
{
    /// <summary>
    /// 界面层看到的“一次加速会话”接口：本机同进程实现由 <see cref="TargetService"/> 提供，
    /// 跨进程/服务实现由 EngineHost 的远程代理提供（W14 引擎/UI 分离）。
    /// 仅包含界面实际使用的只读状态、启停控制、SMART/联机与事件入口。
    /// </summary>
    public interface IEngineSession
    {
        DiskConfig Config { get; }
        BlockSourceInfo? SourceInfo { get; }
        int LocalDiskNumber { get; }
        string ListenEndpoint { get; }
        IReadOnlyList<int> CloneDiskNumbers { get; }
        bool IsRunning { get; }
        bool IsStopping { get; }
        bool WriteBackDegraded { get; }
        bool SourceGuardFaulted { get; }
        string? SourceGuardMessage { get; }
        int JournalReplayedBlocks { get; }
        int JournalIgnoredBlocks { get; }
        long JournalReplayElapsedMs { get; }
        LedgerCommit LastLedgerCommit { get; }
        long LastStopFlushMs { get; }
        int EffectiveShutdownFlushBudgetMs { get; }

        event Action<string>? OnCloneDiskIssue;
        event Action<string>? OnWriteBackDegraded;
        event Action<string>? OnSourceGuardFault;
        event Action<string>? OnPreheatStatus;
        event Action<string, string>? OnInitiatorConnected;

        EngineResult Start(PhysicalDiskInfo target, bool allowOnlineLedger = false,
            bool ledgerTrustEstablished = false);
        EngineResult Stop(bool verifyVolumes = true, Func<DrainResult, int>? drainPrompt = null,
            Action<StopProgress>? onProgress = null);
        EngineResult ForceStop();
        bool TryStopForShutdown();
        void RequestSkipStop();
        void ResetSkipStop();
        bool TryReadSmartPage(out byte[] page);
        bool TryReonlineDisk(int diskNumber, out string error);
        bool TryReonlineDisk(int diskNumber, bool allowNonEmptyJournal, out string error);
        CacheStats CreateSnapshot();
        void CancelPreheat();
        int GetActiveConnectionCount();
    }
}
