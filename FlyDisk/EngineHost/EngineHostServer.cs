// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
// ...
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FlyDisk.Engine;
using FlyDisk.Localization;
using FlyDisk.Models;

namespace FlyDisk.EngineIpc
{
    /// <summary>
    /// EngineHost 服务端：持有跨进程的 TargetService 会话，通过命名管道接受 UI 的请求并推送事件。
    /// 不依赖 WinForms，可运行于独立宿主进程 / Windows 服务。
    /// </summary>
    public sealed class EngineHostServer : IDisposable
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string _pipeName;
        private readonly bool _allowIdleShutdown;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _gate = new();
        private readonly Dictionary<string, HostSession> _sessions = new(StringComparer.Ordinal);
        // FD-020：同一 SessionId 的 startSession 预留表——第二个并发启动在动磁盘之前就被拒绝。
        private readonly HashSet<string> _startingSessionIds = new(StringComparer.Ordinal);
        private readonly List<ClientConnection> _clients = new();
        private readonly TaskCompletionSource<bool> _shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? _acceptTask;
        private bool _disposed;
        // FD-019：只有首个监听实例可使用 PipeOptions.FirstPipeInstance；后续实例（服务多个客户端）不能再带该标志。
        private bool _pipeInstanceClaimed;

        public EngineHostServer(string? pipeName = null, bool allowIdleShutdown = true)
        {
            _pipeName = string.IsNullOrWhiteSpace(pipeName) ? EngineHostProtocol.PipeName : pipeName;
            _allowIdleShutdown = allowIdleShutdown;
        }

        public string PipeName => _pipeName;
        public Task WaitForShutdownAsync() => _shutdown.Task;

        public bool HasSessions
        {
            get { lock (_gate) return _sessions.Count > 0; }
        }

        public bool HasClients
        {
            get { lock (_gate) return _clients.Count > 0; }
        }

        public void Start()
        {
            if (_acceptTask != null) return;
            _acceptTask = Task.Run(AcceptLoop);
        }

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested && !_disposed)
            {
                NamedPipeServerStream stream;
                bool isFirstInstance = !_pipeInstanceClaimed;
                try
                {
                    stream = CreatePipeServer(isFirstInstance);
                    _pipeInstanceClaimed = true;
                }
                catch (Exception ex)
                {
                    if (isFirstInstance)
                    {
                        // FirstPipeInstance 已被另一个宿主占用：本进程不能成为第二个宿主，直接退出而不是等待重试。
                        LogService.DebugFile($"EngineHost：管道 {_pipeName} 已被另一实例占用，拒绝启动第二宿主：{ex.Message}");
                        RequestShutdown();
                        break;
                    }
                    // 后续实例无法创建时短暂等待后重试
                    try { await Task.Delay(500, _cts.Token).ConfigureAwait(false); } catch { break; }
                    continue;
                }

                try
                {
                    await stream.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    stream.Dispose();
                    break;
                }

                var conn = new ClientConnection(this, stream);
                lock (_gate) _clients.Add(conn);
                _ = Task.Run(() => conn.RunAsync());
            }
        }

        internal static PipeSecurity CreatePipeSecurity(SecurityIdentifier? currentUser, bool isElevatedAdministrator)
        {
            // SYSTEM / Administrators 始终可用。
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));

            // 提权管理员宿主不能再显式允许“当前用户 SID”：同一账户的 UAC 过滤令牌仍带
            // 用户 SID（只是 Administrators 组为 deny-only），会不经过管理员组检查就连上管道。
            // 只保留 SYSTEM / Administrators 时，过滤令牌没有已启用的管理员组，访问被拒绝；
            // 提权 UI 仍以已启用的 Administrators 组通过。非管理员宿主（如测试进程）才补当前用户。
            if (!isElevatedAdministrator && currentUser != null)
            {
                try
                {
                    security.AddAccessRule(new PipeAccessRule(currentUser,
                        PipeAccessRights.FullControl, AccessControlType.Allow));
                }
                catch
                {
                    // 当前用户 SID 无效时仍保留 SYSTEM + Administrators
                }
            }
            return security;
        }

        private static bool IsCurrentProcessElevatedAdministrator()
        {
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                // 无法判断时按提升处理：不再追加当前用户 ACE，保持 fail-closed。
                return true;
            }
        }

        private NamedPipeServerStream CreatePipeServer(bool firstInstance)
        {
            SecurityIdentifier? currentUser = null;
            try { currentUser = WindowsIdentity.GetCurrent().User; }
            catch { /* 仍保留 SYSTEM + Administrators；是否追加当前用户由下面的提升态决定 */ }

            PipeSecurity security = CreatePipeSecurity(currentUser, IsCurrentProcessElevatedAdministrator());
            PipeOptions options = PipeOptions.Asynchronous;
            if (firstInstance) options |= PipeOptions.FirstPipeInstance;
            return NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                options, 0, 0, security);
        }

        private void RemoveClient(ClientConnection conn)
        {
            lock (_gate) _clients.Remove(conn);
        }

        private List<ClientConnection> SnapshotClients()
        {
            lock (_gate) return _clients.ToList();
        }

        private ClientConnection? FindClientForSessionPrompt(string sessionId)
        {
            // 当前单一 UI 客户端；多个连接时取第一个仍连接的客户端。
            lock (_gate)
            {
                return _clients.FirstOrDefault(c => !c.IsClosed);
            }
        }

        internal void BroadcastEvent(string sessionId, string name, string? arg1 = null, string? arg2 = null,
            int int1 = 0, int int2 = 0, int int3 = 0)
        {
            var payload = new HostEventPayload
            {
                SessionId = sessionId,
                Name = name,
                Arg1 = arg1,
                Arg2 = arg2,
                Int1 = int1,
                Int2 = int2,
                Int3 = int3,
            };
            var env = new IpcEnvelope
            {
                Type = "event",
                Payload = EngineHostProtocol.ToElement(payload),
            };
            foreach (ClientConnection client in SnapshotClients())
            {
                _ = client.TrySendAsync(env);
            }
        }

        private List<SessionDescriptorWire> ListSessions()
        {
            var list = new List<SessionDescriptorWire>();
            lock (_gate)
            {
                foreach (HostSession session in _sessions.Values)
                {
                    try
                    {
                        list.Add(new SessionDescriptorWire
                        {
                            SessionId = session.Id,
                            Disk = DiskInfoWire.From(session.Disk),
                            Config = DiskConfigWire.From(session.Engine.Config),
                            State = SessionStateWire.From(session.Engine),
                        });
                    }
                    catch
                    {
                        // 会话正在收尾/释放：本次列表跳过
                    }
                }
            }
            return list;
        }

        private HostSession? FindSession(string id)
        {
            lock (_gate)
            {
                return _sessions.TryGetValue(id, out HostSession? session) ? session : null;
            }
        }

        private void RemoveSession(string id, HostSession session)
        {
            lock (_gate)
            {
                if (_sessions.TryGetValue(id, out HostSession? current) && ReferenceEquals(current, session))
                    _sessions.Remove(id);
            }
        }

        private async Task HandleRequestAsync(ClientConnection conn, IpcEnvelope env)
        {
            try
            {
                switch (env.Method)
                {
                    case "ping":
                        await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement("pong")).ConfigureAwait(false);
                        return;

                    case "hello":
                    {
                        // FD-019：协议版本握手。旧宿主无此方法 → 客户端拒绝复用连接。
                        var hello = new HostHelloWire
                        {
                            ProtocolVersion = EngineHostProtocol.ProtocolVersion,
                            ProcessId = Environment.ProcessId,
                            ExecutablePath = Environment.ProcessPath ?? string.Empty,
                        };
                        await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement(hello)).ConfigureAwait(false);
                        return;
                    }

                    case "setLanguage":
                    {
                        string? language = EngineHostProtocol.FromElement<string>(env.Payload);
                        if (!string.IsNullOrWhiteSpace(language))
                        {
                            try { Locale.SetLanguage(language); } catch { }
                        }
                        await conn.SendResponseAsync(env.Id, null).ConfigureAwait(false);
                        return;
                    }

                    case "listSessions":
                        await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement(ListSessions())).ConfigureAwait(false);
                        return;

                    case "startSession":
                    {
                        StartRequest req = EngineHostProtocol.FromElement<StartRequest>(env.Payload)
                            ?? throw new InvalidOperationException("invalid startSession payload");
                        if (string.IsNullOrWhiteSpace(req.SessionId))
                            req.SessionId = Guid.NewGuid().ToString("N");
                        bool duplicateId;
                        lock (_gate)
                        {
                            duplicateId = _sessions.ContainsKey(req.SessionId) || _startingSessionIds.Contains(req.SessionId);
                            if (!duplicateId) _startingSessionIds.Add(req.SessionId);
                        }
                        if (duplicateId)
                        {
                            await conn.SendErrorAsync(env.Id, new EngineHostException(
                                "duplicate session id: " + req.SessionId, "DuplicateSessionId")).ConfigureAwait(false);
                            return;
                        }
                        try
                        {
                        DiskConfig config = req.Config.ToDiskConfig();
                        PhysicalDiskInfo disk = req.Disk.ToPhysicalDiskInfo();
                        if (!string.IsNullOrWhiteSpace(config.Language))
                        {
                            try { Locale.SetLanguage(config.Language); } catch { }
                        }
                        var engine = new TargetService(config);
                        var hostSession = new HostSession(this, req.SessionId, engine, config, disk);
                        hostSession.AttachEvents();

                        EngineResult result;
                        try
                        {
                            result = engine.Start(disk, req.AllowOnlineLedger, req.LedgerTrustConfirmed);
                        }
                        catch (Exception ex)
                        {
                            await conn.SendErrorAsync(env.Id, ex).ConfigureAwait(false);
                            return;
                        }

                        if (result.Ok)
                        {
                            bool conflict = false;
                            lock (_gate)
                            {
                                if (_sessions.ContainsKey(req.SessionId)) conflict = true;
                                else _sessions[req.SessionId] = hostSession;
                            }
                            if (conflict)
                            {
                                // FD-020：并发的同 SessionId 启动只能有一个生效，后到者回滚自己已启动的引擎并报错。
                                try { engine.Stop(verifyVolumes: false); } catch { }
                                await conn.SendErrorAsync(env.Id, new EngineHostException(
                                    "duplicate session id: " + req.SessionId, "DuplicateSessionId")).ConfigureAwait(false);
                                return;
                            }
                        }

                        var response = new StartResponse
                        {
                            Result = EngineResultWire.From(result),
                            State = SessionStateWire.From(engine),
                        };
                        await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement(response)).ConfigureAwait(false);
                        return;
                        }
                        finally
                        {
                            lock (_gate) _startingSessionIds.Remove(req.SessionId);
                        }
                    }

                    case "stopSession":
                    {
                        StopRequest req = EngineHostProtocol.FromElement<StopRequest>(env.Payload)
                            ?? throw new InvalidOperationException("invalid stopSession payload");
                        HostSession? session = FindSession(req.SessionId);
                        if (session == null)
                        {
                            // FD-020：未知会话不得伪装成功（否则 UI 会清掉 sessionId，假称已停止）。
                            await conn.SendErrorAsync(env.Id, new EngineHostException(
                                "unknown session: " + req.SessionId, "UnknownSession")).ConfigureAwait(false);
                            return;
                        }

                        // FD-020：同一 SessionId 的停止/强停/关机收尾串行化；等待期间会话可能已被前一个操作移除。
                        await session.OpGate.WaitAsync().ConfigureAwait(false);
                        try
                        {
                        if (!ReferenceEquals(FindSession(req.SessionId), session))
                        {
                            await conn.SendErrorAsync(env.Id, new EngineHostException(
                                "unknown session: " + req.SessionId, "UnknownSession")).ConfigureAwait(false);
                            return;
                        }
                        Func<DrainResult, int>? prompt = req.Interactive
                            ? result => conn.RequestDrainPromptAsync(result, session.Id).GetAwaiter().GetResult()
                            : null;
                        Action<StopProgress> progress = p =>
                            BroadcastEvent(session.Id, "stopProgress", null, null, (int)p.Phase, p.Round, p.RoundCount);

                        EngineResult stopped;
                        try
                        {
                            stopped = session.Engine.Stop(req.VerifyVolumes, prompt, progress);
                        }
                        catch (Exception ex)
                        {
                            await conn.SendErrorAsync(env.Id, ex).ConfigureAwait(false);
                            return;
                        }

                        SessionStateWire state = SessionStateWire.From(session.Engine);
                        if (stopped.Ok && !session.Engine.IsRunning)
                            RemoveSession(session.Id, session);

                        var response = new SessionCommandResponse
                        {
                            Result = EngineResultWire.From(stopped),
                            State = state,
                        };
                        await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement(response)).ConfigureAwait(false);
                        return;
                        }
                        finally
                        {
                            session.OpGate.Release();
                        }
                    }

                    case "forceStopSession":
                    {
                        SessionIdRequest req = EngineHostProtocol.FromElement<SessionIdRequest>(env.Payload)
                            ?? throw new InvalidOperationException("invalid forceStopSession payload");
                        HostSession? session = FindSession(req.SessionId);
                        if (session == null)
                        {
                            await conn.SendErrorAsync(env.Id, new EngineHostException(
                                "unknown session: " + req.SessionId, "UnknownSession")).ConfigureAwait(false);
                            return;
                        }

                        await session.OpGate.WaitAsync().ConfigureAwait(false);
                        try
                        {
                        if (!ReferenceEquals(FindSession(req.SessionId), session))
                        {
                            await conn.SendErrorAsync(env.Id, new EngineHostException(
                                "unknown session: " + req.SessionId, "UnknownSession")).ConfigureAwait(false);
                            return;
                        }
                        EngineResult result;
                        try
                        {
                            result = session.Engine.ForceStop();
                        }
                        catch (Exception ex)
                        {
                            await conn.SendErrorAsync(env.Id, ex).ConfigureAwait(false);
                            return;
                        }

                        SessionStateWire state = SessionStateWire.From(session.Engine);
                        if (result.Ok && !session.Engine.IsRunning)
                            RemoveSession(session.Id, session);

                        var response = new SessionCommandResponse
                        {
                            Result = EngineResultWire.From(result),
                            State = state,
                        };
                        await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement(response)).ConfigureAwait(false);
                        return;
                        }
                        finally
                        {
                            session.OpGate.Release();
                        }
                    }

                    case "requestSkipStop":
                    {
                        SessionIdRequest req = EngineHostProtocol.FromElement<SessionIdRequest>(env.Payload)
                            ?? throw new InvalidOperationException("invalid requestSkipStop payload");
                        FindSession(req.SessionId)?.Engine.RequestSkipStop();
                        await conn.SendResponseAsync(env.Id, null).ConfigureAwait(false);
                        return;
                    }

                    case "resetSkipStop":
                    {
                        SessionIdRequest req = EngineHostProtocol.FromElement<SessionIdRequest>(env.Payload)
                            ?? throw new InvalidOperationException("invalid resetSkipStop payload");
                        FindSession(req.SessionId)?.Engine.ResetSkipStop();
                        await conn.SendResponseAsync(env.Id, null).ConfigureAwait(false);
                        return;
                    }

                    case "cancelPreheat":
                    {
                        SessionIdRequest req = EngineHostProtocol.FromElement<SessionIdRequest>(env.Payload)
                            ?? throw new InvalidOperationException("invalid cancelPreheat payload");
                        FindSession(req.SessionId)?.Engine.CancelPreheat();
                        await conn.SendResponseAsync(env.Id, null).ConfigureAwait(false);
                        return;
                    }

                    case "tryReadSmartPage":
                    {
                        SessionIdRequest req = EngineHostProtocol.FromElement<SessionIdRequest>(env.Payload)
                            ?? throw new InvalidOperationException("invalid tryReadSmartPage payload");
                        HostSession? session = FindSession(req.SessionId);
                        // FD-020：失联对账/重连后，未知会话的读 RPC 也不得返回默认成功形状（否则 UI 会误清 host-lost）。
                        if (session == null)
                        {
                            await conn.SendErrorAsync(env.Id, new EngineHostException(
                                "unknown session: " + req.SessionId, "UnknownSession")).ConfigureAwait(false);
                            return;
                        }
                        bool ok = false;
                        byte[] page = Array.Empty<byte>();
                        if (session != null)
                        {
                            try { ok = session.Engine.TryReadSmartPage(out page); }
                            catch { ok = false; }
                        }
                        var response = new SmartPageResponse { Ok = ok, Data = page };
                        await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement(response)).ConfigureAwait(false);
                        return;
                    }

                    case "createSnapshot":
                    {
                        SessionIdRequest req = EngineHostProtocol.FromElement<SessionIdRequest>(env.Payload)
                            ?? throw new InvalidOperationException("invalid createSnapshot payload");
                        HostSession? session = FindSession(req.SessionId);
                        // FD-020：失联对账/重连后，未知会话的读 RPC 也不得返回默认成功形状（否则 UI 会误清 host-lost）。
                        if (session == null)
                        {
                            await conn.SendErrorAsync(env.Id, new EngineHostException(
                                "unknown session: " + req.SessionId, "UnknownSession")).ConfigureAwait(false);
                            return;
                        }
                        CacheStats stats;
                        if (session == null)
                        {
                            stats = new CacheStats { IsRunning = false, Timestamp = DateTime.Now };
                        }
                        else
                        {
                            stats = session.Engine.CreateSnapshot();
                        }
                        await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement(stats)).ConfigureAwait(false);
                        return;
                    }

                    case "getActiveConnections":
                    {
                        SessionIdRequest req = EngineHostProtocol.FromElement<SessionIdRequest>(env.Payload)
                            ?? throw new InvalidOperationException("invalid getActiveConnections payload");
                        HostSession? session = FindSession(req.SessionId);
                        // FD-020：失联对账/重连后，未知会话的读 RPC 也不得返回默认成功形状（否则 UI 会误清 host-lost）。
                        if (session == null)
                        {
                            await conn.SendErrorAsync(env.Id, new EngineHostException(
                                "unknown session: " + req.SessionId, "UnknownSession")).ConfigureAwait(false);
                            return;
                        }
                        int count = 0;
                        if (session != null)
                        {
                            try { count = session.Engine.GetActiveConnectionCount(); }
                            catch { count = -1; }
                        }
                        await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement(count)).ConfigureAwait(false);
                        return;
                    }

                    case "tryStopForShutdown":
                    {
                        SessionIdRequest req = EngineHostProtocol.FromElement<SessionIdRequest>(env.Payload)
                            ?? throw new InvalidOperationException("invalid tryStopForShutdown payload");
                        HostSession? session = FindSession(req.SessionId);
                        bool ok = false; // FD-020：未知会话按未确认收尾返回 false，不能当成已停
                        if (session != null)
                        {
                            // FD-020：与同一 SessionId 的 stop/forceStop 串行。
                            await session.OpGate.WaitAsync().ConfigureAwait(false);
                            try
                            {
                                if (ReferenceEquals(FindSession(req.SessionId), session))
                                {
                                    try { ok = session.Engine.TryStopForShutdown(); }
                                    catch { ok = false; }
                                    // FD-010：只有确认收尾成功（pending 归零）才移除；IsRunning=false 但 IsStopping=true 的待收尾现场必须保留。
                                    if (ok) RemoveSession(session.Id, session);
                                }
                            }
                            finally { session.OpGate.Release(); }
                        }
                        await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement(ok)).ConfigureAwait(false);
                        return;
                    }

                    case "shutdownAll":
                    {
                        bool all = ShutdownAllSessions();
                        await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement(all)).ConfigureAwait(false);
                        return;
                    }

                    case "shutdownIfIdle":
                    {
                        if (!_allowIdleShutdown)
                        {
                            await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement(false)).ConfigureAwait(false);
                            return;
                        }
                        bool idle;
                        lock (_gate) idle = _sessions.Count == 0;
                        await conn.SendResponseAsync(env.Id, EngineHostProtocol.ToElement(idle)).ConfigureAwait(false);
                        if (idle)
                        {
                            await Task.Delay(100).ConfigureAwait(false);
                            RequestShutdown();
                        }
                        return;
                    }

                    default:
                        await conn.SendErrorAsync(env.Id, new InvalidOperationException("unknown method: " + env.Method)).ConfigureAwait(false);
                        return;
                }
            }
            catch (Exception ex)
            {
                await conn.SendErrorAsync(env.Id, ex).ConfigureAwait(false);
            }
        }

        private bool ShutdownAllSessions()
        {
            List<HostSession> sessions;
            lock (_gate) sessions = _sessions.Values.ToList();
            bool all = true;
            foreach (HostSession session in sessions)
            {
                bool ok = false;
                try
                {
                    // FD-020：服务停止/关机收尾与同一 SessionId 的 stop/forceStop 串行。
                    session.OpGate.Wait();
                    try
                    {
                        if (!ReferenceEquals(FindSession(session.Id), session)) continue;
                        try { ok = session.Engine.TryStopForShutdown(); }
                        catch { ok = false; }
                    }
                    finally { session.OpGate.Release(); }
                }
                catch
                {
                    ok = false;
                }
                if (!ok) all = false;
                // FD-010：失败/待收尾的会话继续留在宿主跟踪表中，不因 IsRunning=false 被误删。
                if (ok) RemoveSession(session.Id, session);
            }
            return all;
        }

        public void RequestShutdown()
        {
            if (_shutdown.Task.IsCompleted) return;
            _shutdown.TrySetResult(true);
            try { _cts.Cancel(); } catch { }
        }

        /// <summary>FD-020：Windows 服务 OnStop 返回 SCM 的总等待预算（小于默认 30 秒 SCM 超时）。</summary>
        public const int ServiceStopBudgetMs = 20000;

        /// <summary>
        /// FD-020：有界等待服务收尾任务。返回 false = 到预算仍在运行（调用者必须尽快返回 SCM，且不要 Dispose 仍被后台使用的 server）；
        /// 返回 true = 任务已结束（异常/取消视为未全部完成，绝不外抛到 SCM）。
        /// </summary>
        public static bool WaitForShutdownTask(Task<bool> task, int budgetMs, out bool allComplete)
        {
            allComplete = false;
            try
            {
                if (!task.Wait(budgetMs)) return false;
                if (task.Status == TaskStatus.RanToCompletion) allComplete = task.Result;
                return true;
            }
            catch (AggregateException)
            {
                return true;
            }
        }

        /// <summary>服务停止/退出时调用：按关机语义收尾全部会话并结束宿主。</summary>
        public bool ShutdownAllAndStop()
        {
            bool all = ShutdownAllSessions();
            RequestShutdown();
            return all;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            RequestShutdown();
            List<ClientConnection> clients;
            lock (_gate) clients = _clients.ToList();
            foreach (ClientConnection client in clients) client.Dispose();
            try { _cts.Dispose(); } catch { }
        }

        private sealed class HostSession
        {
            private readonly EngineHostServer _server;
            public string Id { get; }
            public TargetService Engine { get; }
            public DiskConfig Config { get; }
            public PhysicalDiskInfo Disk { get; }
            // FD-020：同一 SessionId 的 start/stop/forceStop/tryStopForShutdown 串行闸（start 由预留表先到先得）。
            public SemaphoreSlim OpGate { get; } = new SemaphoreSlim(1, 1);

            public HostSession(EngineHostServer server, string id, TargetService engine, DiskConfig config, PhysicalDiskInfo disk)
            {
                _server = server;
                Id = id;
                Engine = engine;
                Config = config;
                Disk = disk;
            }

            public void AttachEvents()
            {
                Engine.OnInitiatorConnected += (initiator, endpoint) =>
                    _server.BroadcastEvent(Id, "onInitiatorConnected", initiator, endpoint);
                Engine.OnCloneDiskIssue += message =>
                    _server.BroadcastEvent(Id, "onCloneDiskIssue", message);
                Engine.OnPreheatStatus += message =>
                    _server.BroadcastEvent(Id, "onPreheatStatus", message);
                Engine.OnWriteBackDegraded += message =>
                    _server.BroadcastEvent(Id, "onWriteBackDegraded", message);
                Engine.OnSourceGuardFault += message =>
                    _server.BroadcastEvent(Id, "onSourceGuardFault", message);
            }
        }

        private sealed class ClientConnection : IDisposable
        {
            private static long _nextPromptId;
            private readonly EngineHostServer _server;
            private readonly NamedPipeServerStream _stream;
            private readonly StreamReader _reader;
            private readonly StreamWriter _writer;
            private readonly SemaphoreSlim _writeLock = new(1, 1);
            private readonly object _gate = new();
            private readonly Dictionary<long, TaskCompletionSource<int>> _pendingPrompts = new();
            private volatile bool _closed;
            private bool _disposed;

            public bool IsClosed => _closed;

            public ClientConnection(EngineHostServer server, NamedPipeServerStream stream)
            {
                _server = server;
                _stream = stream;
                _reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                _writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 4096, leaveOpen: true) { NewLine = "\n", AutoFlush = false };
            }

            public async Task RunAsync()
            {
                try
                {
                    while (!_closed)
                    {
                        string? line = await _reader.ReadLineAsync().ConfigureAwait(false);
                        if (line == null) break;
                        if (line.Length == 0) continue;

                        IpcEnvelope? env;
                        try { env = EngineHostProtocol.Deserialize<IpcEnvelope>(line); }
                        catch { continue; }
                        if (env == null) continue;

                        if (env.Type == "promptResponse")
                        {
                            ResolvePrompt(env);
                        }
                        else if (env.Type == "request")
                        {
                            _ = Task.Run(() => _server.HandleRequestAsync(this, env));
                        }
                    }
                }
                catch
                {
                    // 连接断开
                }
                finally
                {
                    CloseConnection();
                }
            }

            private void ResolvePrompt(IpcEnvelope env)
            {
                PromptResponse? response = EngineHostProtocol.FromElement<PromptResponse>(env.Payload);
                TaskCompletionSource<int>? tcs;
                lock (_gate)
                {
                    _pendingPrompts.TryGetValue(env.Id, out tcs);
                }
                if (tcs != null)
                {
                    // FD-020：缺失/非法 choice 一律按继续等待（0），禁止静默强制丢写。
                    int choice = response?.Choice ?? 0;
                    if (choice < 0 || choice > 2) choice = 0;
                    tcs.TrySetResult(choice);
                }
            }

            public async Task<int> RequestDrainPromptAsync(DrainResult result, string sessionId)
            {
                if (_closed) return 0;
                long id = Interlocked.Increment(ref _nextPromptId);
                var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_gate)
                {
                    if (_closed) return 0;
                    _pendingPrompts[id] = tcs;
                }

                var payload = new PromptPayload { SessionId = sessionId, Result = result };
                var env = new IpcEnvelope
                {
                    Type = "prompt",
                    Id = id,
                    Method = "drainPrompt",
                    Payload = EngineHostProtocol.ToElement(payload),
                };
                bool sent = await TrySendAsync(env).ConfigureAwait(false);
                if (!sent)
                {
                    lock (_gate) _pendingPrompts.Remove(id);
                    return 0;
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                // FD-020：30 秒无应答不再等同“强制停止”；默认继续等待由 TargetService 再发提示。
                using var reg = timeout.Token.Register(() => tcs.TrySetResult(0));
                int choice = await tcs.Task.ConfigureAwait(false);
                lock (_gate) _pendingPrompts.Remove(id);
                return choice;
            }

            public async Task SendResponseAsync(long id, JsonElement? result)
            {
                var env = new IpcEnvelope
                {
                    Type = "response",
                    Id = id,
                    Ok = true,
                    Result = result,
                };
                await TrySendAsync(env).ConfigureAwait(false);
            }

            public async Task SendErrorAsync(long id, Exception ex)
            {
                var env = new IpcEnvelope
                {
                    Type = "response",
                    Id = id,
                    Ok = false,
                    Error = ex.Message,
                };

                if (ex is JournalReplayException jre)
                {
                    env.ErrorKind = "JournalReplayException";
                    env.ErrorData = EngineHostProtocol.ToElement(new JournalReplayErrorWire
                    {
                        Path = jre.Path,
                        Result = jre.Result,
                    });
                }
                else if (ex is IscsiCloneCheckException)
                {
                    env.ErrorKind = "IscsiCloneCheckException";
                }
                else if (ex is IscsiAutoLoginException)
                {
                    env.ErrorKind = "IscsiAutoLoginException";
                }
                else if (ex is EngineHostException hostEx && !string.IsNullOrEmpty(hostEx.ErrorKind))
                {
                    // FD-020：保留 UnknownSession / DuplicateSessionId 等明确错误类型，供远端识别。
                    env.ErrorKind = hostEx.ErrorKind;
                }
                else
                {
                    env.ErrorKind = "Exception";
                }

                await TrySendAsync(env).ConfigureAwait(false);
            }

            public async Task<bool> TrySendAsync(IpcEnvelope env)
            {
                if (_closed) return false;
                string line = EngineHostProtocol.Serialize(env);
                await _writeLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_closed) return false;
                    await _writer.WriteLineAsync(line).ConfigureAwait(false);
                    await _writer.FlushAsync().ConfigureAwait(false);
                    return true;
                }
                catch
                {
                    CloseConnection();
                    return false;
                }
                finally
                {
                    _writeLock.Release();
                }
            }

            private void CloseConnection()
            {
                if (_closed) return;
                _closed = true;
                lock (_gate)
                {
                    foreach (TaskCompletionSource<int> tcs in _pendingPrompts.Values)
                        tcs.TrySetResult(0);
                    _pendingPrompts.Clear();
                }
                try { _reader.Dispose(); } catch { }
                try { _writer.Dispose(); } catch { }
                try { _stream.Dispose(); } catch { }
                _server.RemoveClient(this);
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                CloseConnection();
                try { _writeLock.Dispose(); } catch { }
            }
        }
    }
}
