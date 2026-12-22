// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
// ...
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FlyDisk.Engine;
using FlyDisk.Models;

namespace FlyDisk.EngineIpc
{
    /// <summary>
    /// 跨进程 EngineHost 会话代理：UI 通过命名管道驱动宿主中的 TargetService（W14 引擎/UI 分离）。
    /// 启停/进度/事件/快照等语义与同进程 <see cref="TargetService"/> 保持一致；引擎在宿主进程中运行，
    /// UI 崩溃或退出不会中断已挂载卷，重开的 UI 可以通过 listSessions 重新附着。
    /// </summary>
    public sealed class RemoteEngineSession : IEngineSession
    {
        private readonly DiskConfig _config;
        private PhysicalDiskInfo _disk;
        private string? _sessionId;
        private volatile bool _isRunning;
        private volatile bool _isStopping;
        private bool _writeBackDegraded;
        private bool _sourceGuardFaulted;
        private string? _sourceGuardMessage;
        private BlockSourceInfo? _sourceInfo;
        private List<int> _cloneDiskNumbers = new();
        private int _journalReplayedBlocks;
        private int _journalIgnoredBlocks;
        private long _journalReplayElapsedMs;
        private LedgerCommit _lastLedgerCommit;
        private long _lastStopFlushMs;
        private CacheStats? _lastSnapshot;
        // FD-020：宿主连接断开/对账状态。只由宿主连接关闭与 listSessions 对账更新，不把未知当已停止。
        private volatile bool _hostConnectionLost;
        private volatile bool _sessionMissingAfterReconcile;
        private volatile string _hostLostDetail = string.Empty;
        private volatile Func<DrainResult, int>? _drainPromptHandler;
        private volatile Action<StopProgress>? _stopProgressHandler;

        public RemoteEngineSession(DiskConfig config, PhysicalDiskInfo? disk)
        {
            _config = config;
            _disk = disk ?? new PhysicalDiskInfo();
        }

        public static RemoteEngineSession FromDescriptor(SessionDescriptorWire descriptor)
        {
            DiskConfig config = descriptor.Config.ToDiskConfig();
            var proxy = new RemoteEngineSession(config, descriptor.Disk.ToPhysicalDiskInfo());
            proxy._sessionId = descriptor.SessionId;
            proxy.ApplyState(descriptor.State);
            EngineHostClient.RegisterProxy(descriptor.SessionId, proxy);
            return proxy;
        }

        public DiskConfig Config => _config;
        public BlockSourceInfo? SourceInfo => _sourceInfo;
        public int LocalDiskNumber => _sourceInfo != null ? _localDiskNumber : _disk.DiskNumber;
        private int _localDiskNumber = -1;
        public string ListenEndpoint => string.IsNullOrEmpty(_listenEndpoint)
            ? $"{_config.ListenAddress}:{_config.ListenPort}"
            : _listenEndpoint;
        private string _listenEndpoint = string.Empty;
        public IReadOnlyList<int> CloneDiskNumbers => _cloneDiskNumbers.ToArray();
        public bool IsRunning => _isRunning;
        public bool IsStopping => _isStopping;
        public bool WriteBackDegraded => _writeBackDegraded;
        public bool SourceGuardFaulted => _sourceGuardFaulted;
        public string? SourceGuardMessage => _sourceGuardMessage;
        public int JournalReplayedBlocks => _journalReplayedBlocks;
        public int JournalIgnoredBlocks => _journalIgnoredBlocks;
        public long JournalReplayElapsedMs => _journalReplayElapsedMs;
        public LedgerCommit LastLedgerCommit => _lastLedgerCommit;
        public long LastStopFlushMs => _lastStopFlushMs;
        public bool HostConnectionLost => _hostConnectionLost;
        public bool SessionMissingAfterReconcile => _sessionMissingAfterReconcile;
        public string HostLostDetail => _hostLostDetail;
        public int EffectiveShutdownFlushBudgetMs =>
            TargetService.ClampShutdownFlushBudgetMs(_config.ShutdownFlushBudgetMs);

        public event Action<string>? OnCloneDiskIssue;
        public event Action<string>? OnWriteBackDegraded;
        public event Action<string>? OnSourceGuardFault;
        public event Action<string>? OnPreheatStatus;
        public event Action<string, string>? OnInitiatorConnected;

        public EngineResult Start(PhysicalDiskInfo target, bool allowOnlineLedger = false,
            bool ledgerTrustEstablished = false)
        {
            if (_isRunning) return EngineResult.Success;
            _disk = target;
            string sessionId = _sessionId ?? Guid.NewGuid().ToString("N");
            _sessionId = sessionId;
            EngineHostClient.RegisterProxy(sessionId, this);

            try
            {
                var request = new StartRequest
                {
                    SessionId = sessionId,
                    Disk = DiskInfoWire.From(target),
                    Config = DiskConfigWire.From(_config),
                    AllowOnlineLedger = allowOnlineLedger,
                    LedgerTrustConfirmed = ledgerTrustEstablished,
                };
                IpcEnvelope env = EngineHostClient.RequestSync("startSession", request);
                if (!env.Ok) ThrowFromEnvelope(env);
                StartResponse? response = EngineHostProtocol.FromElement<StartResponse>(env.Result);
                if (response == null) throw new EngineHostException("invalid startSession response");

                ApplyState(response.State);
                EngineResult result = response.Result.ToEngineResult();
                if (!result.Ok)
                {
                    EngineHostClient.UnregisterProxy(sessionId, this);
                    _sessionId = null;
                }
                return result;
            }
            catch
            {
                EngineHostClient.UnregisterProxy(sessionId, this);
                _sessionId = null;
                throw;
            }
        }

        public EngineResult Stop(bool verifyVolumes = true, Func<DrainResult, int>? drainPrompt = null,
            Action<StopProgress>? onProgress = null)
        {
            string? sessionId = _sessionId;
            if (sessionId == null) return EngineResult.Success;

            _isStopping = true;
            _drainPromptHandler = drainPrompt;
            _stopProgressHandler = onProgress;
            try
            {
                var request = new StopRequest
                {
                    SessionId = sessionId,
                    VerifyVolumes = verifyVolumes,
                    Interactive = drainPrompt != null,
                };
                IpcEnvelope env = EngineHostClient.RequestSync("stopSession", request, allowStartHost: false);
                if (!env.Ok) ThrowFromEnvelope(env);
                SessionCommandResponse? response = EngineHostProtocol.FromElement<SessionCommandResponse>(env.Result);
                if (response == null) throw new EngineHostException("invalid stopSession response");

                ApplyState(response.State);
                EngineResult result = response.Result.ToEngineResult();
                if (result.Ok)
                {
                    _isRunning = false;
                    EngineHostClient.UnregisterProxy(sessionId, this);
                    _sessionId = null;
                }
                return result;
            }
            finally
            {
                _isStopping = false;
                _drainPromptHandler = null;
                _stopProgressHandler = null;
            }
        }

        public EngineResult ForceStop()
        {
            string? sessionId = _sessionId;
            if (sessionId == null)
            {
                _isRunning = false;
                return EngineResult.Success;
            }

            IpcEnvelope env = EngineHostClient.RequestSync("forceStopSession", new SessionIdRequest { SessionId = sessionId }, allowStartHost: false);
            if (!env.Ok) ThrowFromEnvelope(env);
            SessionCommandResponse? response = EngineHostProtocol.FromElement<SessionCommandResponse>(env.Result);
            if (response == null) throw new EngineHostException("invalid forceStopSession response");
            ApplyState(response.State);
            EngineResult result = response.Result.ToEngineResult();
            if (result.Ok)
            {
                _isRunning = false;
                EngineHostClient.UnregisterProxy(sessionId, this);
                _sessionId = null;
            }
            return result;
        }

        public bool TryStopForShutdown()
        {
            string? sessionId = _sessionId;
            if (sessionId == null) return true;
            try
            {
                IpcEnvelope env = EngineHostClient.RequestSync("tryStopForShutdown",
                    new SessionIdRequest { SessionId = sessionId }, allowStartHost: false);
                if (!env.Ok) return false;
                bool ok = EngineHostProtocol.FromElement<bool>(env.Result);
                // FD-010：ok=false 说明宿主侧没有确认收尾完成（可能仍在运行/待收尾）；
                // 不能提前把代理解绑并清空 sessionId，否则 UI 永远失去这个会话的追踪与重试入口。
                if (ok)
                {
                    _isRunning = false;
                    EngineHostClient.UnregisterProxy(sessionId, this);
                    _sessionId = null;
                }
                return ok;
            }
            catch
            {
                return false;
            }
        }

        public void RequestSkipStop()
        {
            string? sessionId = _sessionId;
            if (sessionId == null) return;
            try { EngineHostClient.RequestSync("requestSkipStop", new SessionIdRequest { SessionId = sessionId }, 1500, allowStartHost: false); }
            catch { }
        }

        public void ResetSkipStop()
        {
            string? sessionId = _sessionId;
            if (sessionId == null) return;
            try { EngineHostClient.RequestSync("resetSkipStop", new SessionIdRequest { SessionId = sessionId }, 1500, allowStartHost: false); }
            catch { }
        }

        public bool TryReadSmartPage(out byte[] page)
        {
            page = Array.Empty<byte>();
            string? sessionId = _sessionId;
            if (sessionId == null) return false;
            try
            {
                IpcEnvelope env = EngineHostClient.RequestSync("tryReadSmartPage",
                    new SessionIdRequest { SessionId = sessionId }, 10000, allowStartHost: false);
                if (!env.Ok) return false;
                SmartPageResponse? response = EngineHostProtocol.FromElement<SmartPageResponse>(env.Result);
                if (response == null) return false;
                page = response.Data ?? Array.Empty<byte>();
                return response.Ok;
            }
            catch
            {
                return false;
            }
        }

        public bool TryReonlineDisk(int diskNumber, out string error)
            => TryReonlineDisk(diskNumber, allowNonEmptyJournal: false, out error);

        public bool TryReonlineDisk(int diskNumber, bool allowNonEmptyJournal, out string error)
        {
            // 会话停止后由本进程执行联机（与旧语义一致：不属于活动 target 的占用）
            try
            {
                var local = new TargetService(_config);
                return local.TryReonlineDisk(diskNumber, allowNonEmptyJournal, out error);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public CacheStats CreateSnapshot()
        {
            string? sessionId = _sessionId;
            if (sessionId == null || !_isRunning)
                return _lastSnapshot ?? CreateIdleSnapshot();

            try
            {
                IpcEnvelope env = EngineHostClient.RequestSync("createSnapshot",
                    new SessionIdRequest { SessionId = sessionId }, 500, allowStartHost: false);
                if (!env.Ok)
                {
                    if (env.ErrorKind == "UnknownSession")
                    {
                        _hostConnectionLost = true;
                        _sessionMissingAfterReconcile = true;
                        _hostLostDetail = env.Error ?? "unknown session";
                    }
                    return _lastSnapshot ?? CreateIdleSnapshot();
                }
                CacheStats? stats = EngineHostProtocol.FromElement<CacheStats>(env.Result);
                if (stats == null) return _lastSnapshot ?? CreateIdleSnapshot();
                // 成功拿到宿主快照 = 会话仍在，解除失联/缺会话标记。
                _hostConnectionLost = false;
                _sessionMissingAfterReconcile = false;
                _hostLostDetail = string.Empty;
                _lastSnapshot = stats;
                return stats;
            }
            catch
            {
                _hostConnectionLost = true;
                return _lastSnapshot ?? CreateIdleSnapshot();
            }
        }

        public void CancelPreheat()
        {
            string? sessionId = _sessionId;
            if (sessionId == null) return;
            try { EngineHostClient.RequestSync("cancelPreheat", new SessionIdRequest { SessionId = sessionId }, 1500, allowStartHost: false); }
            catch { }
        }

        public int GetActiveConnectionCount()
        {
            string? sessionId = _sessionId;
            if (sessionId == null) return 0;
            try
            {
                IpcEnvelope env = EngineHostClient.RequestSync("getActiveConnections",
                    new SessionIdRequest { SessionId = sessionId }, 1500, allowStartHost: false);
                if (!env.Ok) return -1;
                return EngineHostProtocol.FromElement<int>(env.Result);
            }
            catch
            {
                return -1;
            }
        }

        internal int InvokeDrainPrompt(DrainResult result)
        {
            Func<DrainResult, int>? callback = _drainPromptHandler;
            // FD-020：没有可用的 UI 回调时默认“继续等待”，只有用户显式选择强制停止才丢写。
            return callback != null ? callback(result) : 0;
        }

        internal void HandleHostEvent(HostEventPayload payload)
        {
            switch (payload.Name)
            {
                case "onInitiatorConnected":
                    try { OnInitiatorConnected?.Invoke(payload.Arg1 ?? string.Empty, payload.Arg2 ?? string.Empty); }
                    catch { }
                    break;
                case "onCloneDiskIssue":
                    try { OnCloneDiskIssue?.Invoke(payload.Arg1 ?? string.Empty); }
                    catch { }
                    break;
                case "onPreheatStatus":
                    try { OnPreheatStatus?.Invoke(payload.Arg1 ?? string.Empty); }
                    catch { }
                    break;
                case "onWriteBackDegraded":
                    _writeBackDegraded = true;
                    try { OnWriteBackDegraded?.Invoke(payload.Arg1 ?? string.Empty); }
                    catch { }
                    break;
                case "onSourceGuardFault":
                    _sourceGuardFaulted = true;
                    _sourceGuardMessage = payload.Arg1;
                    try { OnSourceGuardFault?.Invoke(payload.Arg1 ?? string.Empty); }
                    catch { }
                    break;
                case "stopProgress":
                    try
                    {
                        _stopProgressHandler?.Invoke(new StopProgress(
                            (StopPhase)payload.Int1, payload.Int2, payload.Int3));
                    }
                    catch { }
                    break;
            }
        }

        /// <summary>FD-020：EngineHostConnection 断开时由 EngineHostClient 通知；仅活动代理置失联，不清 sessionId、不伪造已停止。</summary>
        internal void MarkHostConnectionLost()
        {
            if (_sessionId == null) return;
            _hostConnectionLost = true;
        }

        /// <summary>
        /// FD-020：用 listSessions 的对账结果修正代理解析状态。
        /// 宿主已回答且仍找到同一 SessionId → 用宿主状态补齐（事件型状态字段来自 SessionStateWire）并解除失联；
        /// 宿主已回答但没有该会话 → 标记“原会话不存在（状态未确认）”，继续保持失联，绝不伪造成功；无宿主/失败保持失联。
        /// </summary>
        internal void ApplyHostProbe(EngineHostSessionProbeResult probe)
        {
            if (!_hostConnectionLost) return;
            if (probe.State == EngineHostSessionProbeState.HostAnswered)
            {
                SessionDescriptorWire? match = probe.Sessions.FirstOrDefault(d => string.Equals(d.SessionId, _sessionId, StringComparison.Ordinal));
                if (match != null)
                {
                    ApplyState(match.State);
                    _hostConnectionLost = false;
                    _sessionMissingAfterReconcile = false;
                    _hostLostDetail = string.Empty;
                }
                else
                {
                    _sessionMissingAfterReconcile = true;
                    _hostLostDetail = "listSessions 未返回会话 " + (_sessionId ?? "<none>");
                }
            }
            else if (probe.State == EngineHostSessionProbeState.NoHost)
            {
                _hostLostDetail = "EngineHost 未运行";
            }
            else if (probe.State == EngineHostSessionProbeState.Failed)
            {
                _hostLostDetail = probe.Error ?? "listSessions 探测失败";
            }
        }
        private void ApplyState(SessionStateWire? state)
        {
            if (state == null) return;
            _isRunning = state.IsRunning;
            _isStopping = state.IsStopping;
            _writeBackDegraded = state.WriteBackDegraded;
            _sourceGuardFaulted = state.SourceGuardFaulted;
            _sourceGuardMessage = state.SourceGuardMessage;
            _localDiskNumber = state.LocalDiskNumber;
            _listenEndpoint = state.ListenEndpoint ?? string.Empty;
            _cloneDiskNumbers = state.CloneDiskNumbers?.ToList() ?? new List<int>();
            _sourceInfo = state.SourceInfo?.ToBlockSourceInfo();
            _journalReplayedBlocks = state.JournalReplayedBlocks;
            _journalIgnoredBlocks = state.JournalIgnoredBlocks;
            _journalReplayElapsedMs = state.JournalReplayElapsedMs;
            _lastLedgerCommit = state.LastLedgerCommit;
            _lastStopFlushMs = state.LastStopFlushMs;
        }

        private CacheStats CreateIdleSnapshot()
        {
            BlockGeometry? geometry = _config.RuntimeGeometry;
            return new CacheStats
            {
                Timestamp = DateTime.Now,
                IsRunning = false,
                PhysicalDiskNumber = _disk.DiskNumber,
                DeviceModel = _disk.Model,
                DeviceSerial = _disk.SerialNumber,
                DeviceSizeBytes = _disk.SizeBytes,
                BytesPerSector = _disk.BytesPerSector,
                SectorsPerBlock = geometry?.SectorsPerBlock ?? 0,
                BlockSizeBytes = geometry?.BlockSize ?? 0,
                TargetIqn = _config.TargetIqn,
                ListenEndpoint = ListenEndpoint,
                Mode = _config.RuntimePolicy?.Mode ?? CacheMode.Safe,
                WriteStrategy = _config.RuntimePolicy?.Write ?? WritePolicy.WriteThrough,
                JournalEnabled = _config.RuntimePolicy?.JournalEnabled ?? false,
                DeferredWindowMs = _config.RuntimePolicy?.DeferredWindowMs ?? 0,
                EnableMemoryCache = _config.EnableMemoryCache,
                SsdCacheEnabled = _config.EnableSsdCache,
            };
        }

        private static void ThrowFromEnvelope(IpcEnvelope env)
        {
            string message = env.Error ?? "EngineHost request failed";
            if (env.ErrorKind == "JournalReplayException")
            {
                JournalReplayErrorWire? data = EngineHostProtocol.FromElement<JournalReplayErrorWire>(env.ErrorData);
                if (data != null) throw new JournalReplayException(data.Path, data.Result);
            }
            if (env.ErrorKind == "IscsiCloneCheckException")
                throw new IscsiCloneCheckException(message);
            if (env.ErrorKind == "IscsiAutoLoginException")
                throw new IscsiAutoLoginException(message);
            throw new EngineHostException(message, env.ErrorKind, env.ErrorData);
        }
    }
}
