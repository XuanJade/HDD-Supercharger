// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
// This file is part of FlyDisk (GPL-3.0-or-later).
using System;

namespace FlyDisk.Engine
{
    /// <summary>
    /// FD-035：从 TargetService 停止编排出的小型缓存/日志协调器。
    /// 负责 Freeze→CommitLedger→Release 的统一顺序与错误捕获，宿主停止代码只读结果。
    /// 不改变底层 CacheService/SsdCacheService 的持久化协议或停止安全门。
    /// </summary>
    internal sealed class CacheLogCoordinator
    {
        private readonly CacheService _cache;

        public CacheLogCoordinator(CacheService cache)
        {
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        }

        public string LastCommitError { get; private set; } = string.Empty;
        public string LastReleaseError { get; private set; } = string.Empty;

        /// <summary>冻结 L2 并提交账本；返回 false 时 LastCommitError 给出原因。不向停止路径抛异常。</summary>
        public bool Commit(LedgerCommit kind, L2SourceState? sourceState)
        {
            LastCommitError = string.Empty;
            try
            {
                _cache.FreezeForShutdown();
                _cache.CommitLedger(kind, sourceState);
                if (!string.IsNullOrEmpty(_cache.LastLedgerCommitError))
                {
                    LastCommitError = _cache.LastLedgerCommitError;
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                LastCommitError = ex.Message;
                LogService.DebugFile($"CacheLogCoordinator：提交 L2 账本时出错：{ex.Message}");
                return false;
            }
        }

        /// <summary>释放缓存资源；异常只记录到 LastReleaseError，不影响源盘句柄/磁盘恢复继续执行。</summary>
        public bool Release()
        {
            LastReleaseError = string.Empty;
            try
            {
                _cache.Release();
                return true;
            }
            catch (Exception ex)
            {
                LastReleaseError = ex.Message;
                LogService.DebugFile($"CacheLogCoordinator：释放缓存引擎时出错：{ex.Message}");
                return false;
            }
        }
    }
}
