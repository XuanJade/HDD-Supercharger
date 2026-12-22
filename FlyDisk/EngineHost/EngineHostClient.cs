// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
// ...
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FlyDisk.Engine;
using FlyDisk.Models;

namespace FlyDisk.EngineIpc
{
    /// <summary>EngineHost 调用失败（连接断开、超时或宿主返回异常）。</summary>
    public sealed class EngineHostException : IOException
    {
        public string? ErrorKind { get; }
        public JsonElement? ErrorData { get; }

        public EngineHostException(string message, string? errorKind = null, JsonElement? errorData = null, Exception? inner = null)
            : base(message, inner)
        {
            ErrorKind = errorKind;
            ErrorData = errorData;
        }
    }

    /// <summary>FD-001：EngineHost 会话探测的三态结果。失败/未知绝不能当成“没有宿主”。</summary>
    public enum EngineHostSessionProbeState
    {
        LocalEngineForced,
        NoHost,
        HostAnswered,
        Failed,
    }

    /// <summary>一次不启动宿主的探测结果；只有 HostAnswered 时 Sessions 才是宿主确认的表。</summary>
    public sealed class EngineHostSessionProbeResult
    {
        public EngineHostSessionProbeState State { get; init; }
        public IReadOnlyList<SessionDescriptorWire> Sessions { get; init; } = Array.Empty<SessionDescriptorWire>();
        public string? Error { get; init; }
    }

    /// <summary>
    /// UI 侧的 EngineHost 连接管理：优先连接已运行宿主（服务/既有进程），否则启动独立宿主进程。
    /// UI 崩溃/退出不会结束宿主进程；下一次启动可以通过 listSessions 重新附着正在运行的会话。
    /// </summary>
    public static class EngineHostClient
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly SemaphoreSlim ConnectLock = new(1, 1);
        private static readonly ConcurrentDictionary<string, RemoteEngineSession> Proxies = new(StringComparer.Ordinal);
        private static EngineHostConnection? _connection;
        private static bool _loggedMissingHost;
        private const int SessionProbeConnectTimeoutMs = 200;
        private const int SessionProbeListTimeoutMs = 1500;

        public static string? HostExecutablePathOverride { get; set; }

        public static string ResolveHostExecutablePath()
        {
            string? env = null;
            try { env = Environment.GetEnvironmentVariable(EngineHostProtocol.HostExeEnvVar); }
            catch { /* 读不到环境变量时退回应用目录内宿主 */ }
            return ResolveHostExecutablePathCore(HostExecutablePathOverride, env, AppContext.BaseDirectory,
                !EngineHostProtocol.IsEnvironmentOverrideAllowed());
        }

        /// <summary>
        /// FD-019：宿主可执行文件必须是应用目录内的同一个 FlyDisk.EngineHost.exe。
        /// 提权进程完全忽略 FLYDISK_ENGINE_HOST_EXE；未提权的测试进程才接受目录内的环境覆盖。
        /// HostExecutablePathOverride 是进程内测试钩子（外部无法设置），保持原有优先级。
        /// </summary>
        internal static string ResolveHostExecutablePathCore(string? overridePath, string? envPath,
            string baseDirectory, bool isElevated)
        {
            if (!string.IsNullOrWhiteSpace(overridePath)) return overridePath!;
            if (!isElevated && !string.IsNullOrWhiteSpace(envPath) && IsPathWithinDirectory(envPath!, baseDirectory))
                return Path.GetFullPath(envPath!);
            return Path.Combine(baseDirectory, "FlyDisk.EngineHost.exe");
        }

        internal static bool IsPathWithinDirectory(string path, string baseDirectory)
        {
            try
            {
                string full = Path.GetFullPath(path);
                string root = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                              + Path.DirectorySeparatorChar;
                return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static bool IsLocalEngineForced
            => string.Equals(Environment.GetEnvironmentVariable(EngineHostProtocol.LocalEngineEnvVar), "1", StringComparison.Ordinal);

        /// <summary>是否走独立 EngineHost 进程；找不到宿主可执行文件时回退到同进程 TargetService（旧环境可用）。</summary>
        public static bool UseHost
        {
            get
            {
                if (IsLocalEngineForced) return false;
                string path = ResolveHostExecutablePath();
                if (File.Exists(path)) return true;
                if (!_loggedMissingHost)
                {
                    _loggedMissingHost = true;
                    LogService.DebugFile($"引擎宿主未找到（{path}），回退为同进程引擎。");
                }
                return false;
            }
        }

        /// <summary>创建会话句柄：默认返回跨进程远程代理；宿主不可用时回退本地 TargetService。</summary>
        public static IEngineSession CreateSession(DiskConfig config, PhysicalDiskInfo? disk)
        {
            if (UseHost)
                return new RemoteEngineSession(config, disk);
            return new TargetService(config);
        }

        internal static void RegisterProxy(string sessionId, RemoteEngineSession proxy)
            => Proxies[sessionId] = proxy;

        internal static void UnregisterProxy(string sessionId, RemoteEngineSession proxy)
        {
            if (Proxies.TryGetValue(sessionId, out RemoteEngineSession? current) && ReferenceEquals(current, proxy))
                Proxies.TryRemove(sessionId, out _);
        }

        private static RemoteEngineSession? FindProxy(string sessionId)
            => Proxies.TryGetValue(sessionId, out RemoteEngineSession? proxy) ? proxy : null;

        internal static int InvokeDrainPrompt(string sessionId, DrainResult result)
        {
            RemoteEngineSession? proxy = FindProxy(sessionId);
            if (proxy == null) return 1;
            try { return proxy.InvokeDrainPrompt(result); }
            catch { return 0; }
        }

        private static void DispatchEvent(HostEventPayload payload)
        {
            if (string.IsNullOrEmpty(payload.SessionId)) return;
            RemoteEngineSession? proxy = FindProxy(payload.SessionId);
            proxy?.HandleHostEvent(payload);
        }

        private static void OnConnectionClosed(EngineHostConnection conn)
        {
            bool wasCurrent = false;
            lock (ConnectLock)
            {
                if (ReferenceEquals(_connection, conn))
                {
                    _connection = null;
                    wasCurrent = true;
                }
            }
            // 只清掉当前连接；下一次请求会尝试重新连接。FD-020：当前连接断开时立即通知所有活动代理，
            // 由 UI 心跳调用 ReconcileAfterHostLoss() 做 listSessions 对账，不把未知状态当已停止。
            if (!wasCurrent) return;
            foreach (RemoteEngineSession proxy in Proxies.Values.ToArray())
            {
                try { proxy.MarkHostConnectionLost(); } catch { }
            }
        }

        /// <summary>
        /// FD-020：宿主连接断开后对账一次。调用 ProbeExistingSessions（allowStartHost=false，不拉起空宿主），
        /// 把 listSessions 结果交给所有失联代理：同 SessionId 用宿主状态补齐；不存在则标记会话缺失。
        /// </summary>
        public static EngineHostSessionProbeResult ReconcileAfterHostLoss()
        {
            EngineHostSessionProbeResult probe = ProbeExistingSessions();
            foreach (RemoteEngineSession proxy in Proxies.Values.ToArray())
            {
                try { proxy.ApplyHostProbe(probe); } catch { }
            }
            return probe;
        }

        private static async Task<EngineHostConnection> EnsureConnectionAsync(bool allowStartHost)
        {
            EngineHostConnection? existing = Volatile.Read(ref _connection);
            if (existing != null && !existing.IsClosed) return existing;

            await ConnectLock.WaitAsync().ConfigureAwait(false);
            try
            {
                existing = _connection;
                if (existing != null && !existing.IsClosed) return existing;

                string pipeName = EngineHostProtocol.PipeName;
                EngineHostConnection? conn = await TryConnectAsync(pipeName, 250).ConfigureAwait(false);
                if (conn == null && allowStartHost)
                {
                    string exe = ResolveHostExecutablePath();
                    if (!File.Exists(exe))
                        throw new EngineHostException($"EngineHost executable not found: {exe}");

                    var psi = new ProcessStartInfo
                    {
                        FileName = exe,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden,
                    };
                    psi.ArgumentList.Add("--pipe");
                    psi.ArgumentList.Add(pipeName);
                    try
                    {
                        Process.Start(psi);
                    }
                    catch (Exception ex)
                    {
                        throw new EngineHostException("failed to start EngineHost: " + ex.Message, "StartHostFailed", null, ex);
                    }

                    // 等宿主监听就绪（服务/旧进程的管道也可能刚好出现）
                    var deadline = Environment.TickCount64 + 15000;
                    while (Environment.TickCount64 < deadline && conn == null)
                    {
                        await Task.Delay(120).ConfigureAwait(false);
                        conn = await TryConnectAsync(pipeName, 250).ConfigureAwait(false);
                    }
                    if (conn == null)
                        throw new EngineHostException("EngineHost did not start listening in time");
                }

                if (conn == null)
                    throw new EngineHostException("EngineHost is not running");

                conn.EventReceived += DispatchEvent;
                conn.Closed += OnConnectionClosed;
                _connection = conn;
                return conn;
            }
            finally
            {
                ConnectLock.Release();
            }
        }

        private static async Task<EngineHostConnection?> TryConnectAsync(string pipeName, int timeoutMs)
        {
            var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            EngineHostConnection? conn = null;
            try
            {
                await stream.ConnectAsync(timeoutMs).ConfigureAwait(false);
                conn = new EngineHostConnection(stream);
                // FD-019：只接受同一协议版本的宿主；旧宿主没有 hello 应答或版本不符时断开，不当成可用宿主。
                IpcEnvelope helloEnv = await conn.RequestAsync("hello", null, 1500).ConfigureAwait(false);
                HostHelloWire? hello = helloEnv.Ok ? EngineHostProtocol.FromElement<HostHelloWire>(helloEnv.Result) : null;
                if (!IsCompatibleHostHello(hello))
                {
                    conn.Dispose();
                    return null;
                }
                return conn;
            }
            catch
            {
                try { conn?.Dispose(); } catch { }
                stream.Dispose();
                return null;
            }
        }

        internal static bool IsCompatibleHostHello(HostHelloWire? hello)
            => hello != null && hello.ProtocolVersion == EngineHostProtocol.ProtocolVersion;

        /// <summary>
        /// FD-001：不启动宿主，连接已运行的 EngineHost 并请求 listSessions。
        /// 只有连接成功且宿主明确回答才返回 HostAnswered；连接失败时若可能仍有宿主进程则 Failed。
        /// </summary>
        public static EngineHostSessionProbeResult ProbeExistingSessions()
        {
            if (IsLocalEngineForced) return new EngineHostSessionProbeResult { State = EngineHostSessionProbeState.LocalEngineForced };
            try
            {
                EngineHostConnection? existing = Volatile.Read(ref _connection);
                EngineHostConnection? conn = existing != null && !existing.IsClosed
                    ? existing
                    : TryConnectAsync(EngineHostProtocol.PipeName, SessionProbeConnectTimeoutMs).GetAwaiter().GetResult();
                if (conn == null)
                {
                    bool hostProcessSeen = IsEngineHostProcessPresent();
                    // 宿主 accept loop 可能在两次连接之间短暂没有可连接实例；再试一次。
                    conn = TryConnectAsync(EngineHostProtocol.PipeName, SessionProbeConnectTimeoutMs).GetAwaiter().GetResult();
                    if (conn == null)
                    {
                        if (hostProcessSeen || IsEngineHostProcessPresent())
                        {
                            return new EngineHostSessionProbeResult
                            {
                                State = EngineHostSessionProbeState.Failed,
                                Error = "EngineHost process exists but its pipe is unavailable (busy, starting or not responding)",
                            };
                        }
                        return new EngineHostSessionProbeResult { State = EngineHostSessionProbeState.NoHost };
                    }
                }

                if (!ReferenceEquals(conn, existing))
                {
                    lock (ConnectLock)
                    {
                        if (_connection == null || _connection.IsClosed)
                        {
                            conn.EventReceived += DispatchEvent;
                            conn.Closed += OnConnectionClosed;
                            _connection = conn;
                        }
                    }
                }

                IpcEnvelope env = conn.RequestAsync("listSessions", null, SessionProbeListTimeoutMs).GetAwaiter().GetResult();
                if (!env.Ok)
                {
                    return new EngineHostSessionProbeResult
                    {
                        State = EngineHostSessionProbeState.Failed,
                        Error = "listSessions failed: " + (env.Error ?? "unknown host error"),
                    };
                }
                List<SessionDescriptorWire>? sessions = EngineHostProtocol.FromElement<List<SessionDescriptorWire>>(env.Result);
                if (sessions == null)
                {
                    return new EngineHostSessionProbeResult
                    {
                        State = EngineHostSessionProbeState.Failed,
                        Error = "listSessions returned an invalid session list",
                    };
                }
                return new EngineHostSessionProbeResult { State = EngineHostSessionProbeState.HostAnswered, Sessions = sessions };
            }
            catch (Exception ex)
            {
                return new EngineHostSessionProbeResult
                {
                    State = EngineHostSessionProbeState.Failed,
                    Error = ex.Message,
                };
            }
        }

        /// <summary>兼容旧附着入口：只有宿主明确回答时才返回会话；失败/未知仍是空表，但绝不能据此推导出“无宿主”。</summary>
        public static List<SessionDescriptorWire> TryListExistingSessions()
        {
            EngineHostSessionProbeResult probe = ProbeExistingSessions();
            return probe.State == EngineHostSessionProbeState.HostAnswered
                ? new List<SessionDescriptorWire>(probe.Sessions)
                : new List<SessionDescriptorWire>();
        }

        private static bool IsEngineHostProcessPresent()
        {
            var names = new List<string> { "FlyDisk.EngineHost" };
            try
            {
                string exe = ResolveHostExecutablePath();
                string name = Path.GetFileNameWithoutExtension(exe) ?? string.Empty;
                if (name.Length > 0)
                {
                    bool seen = false;
                    foreach (string existingName in names)
                        if (string.Equals(existingName, name, StringComparison.OrdinalIgnoreCase)) { seen = true; break; }
                    if (!seen) names.Add(name);
                }
            }
            catch
            {
                return true; // 无法检查时按“可能有宿主”处理，避免把失败误判成无宿主
            }

            foreach (string name in names)
            {
                Process[] processes;
                try { processes = Process.GetProcessesByName(name); }
                catch { return true; }
                try { if (processes.Length > 0) return true; }
                finally { foreach (Process process in processes) process.Dispose(); }
            }
            return false;
        }

        public static async Task<IpcEnvelope> RequestAsync(string method, object? payload, int? timeoutMs = null,
            bool allowStartHost = true)
        {
            EngineHostConnection conn = await EnsureConnectionAsync(allowStartHost).ConfigureAwait(false);
            return await conn.RequestAsync(method, payload, timeoutMs).ConfigureAwait(false);
        }

        public static IpcEnvelope RequestSync(string method, object? payload, int? timeoutMs = null,
            bool allowStartHost = true)
            => RequestAsync(method, payload, timeoutMs, allowStartHost).GetAwaiter().GetResult();

        /// <summary>已有宿主管道连接时后台同步界面语言（不主动拉起新宿主；失败静默）。</summary>
        public static void NotifyLanguageInBackground(string language)
        {
            EngineHostConnection? conn = Volatile.Read(ref _connection);
            if (conn == null || conn.IsClosed || IsLocalEngineForced) return;
            _ = Task.Run(async () =>
            {
                try { await conn.RequestAsync("setLanguage", language, 500).ConfigureAwait(false); }
                catch { }
            });
        }

        public static void ResetForTests()
        {
            lock (ConnectLock)
            {
                _connection?.Dispose();
                _connection = null;
            }
            Proxies.Clear();
        }
    }

    internal sealed class EngineHostConnection : IDisposable
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private static long _nextRequestId;
        private readonly NamedPipeClientStream _stream;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly object _gate = new();
        private readonly Dictionary<long, TaskCompletionSource<IpcEnvelope>> _pending = new();
        private readonly CancellationTokenSource _cts = new();
        private volatile bool _closed;
        private bool _disposed;

        public event Action<HostEventPayload>? EventReceived;
        public event Action<EngineHostConnection>? Closed;

        public bool IsClosed => _closed;

        public EngineHostConnection(NamedPipeClientStream stream)
        {
            _stream = stream;
            _reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            _writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 4096, leaveOpen: true) { NewLine = "\n", AutoFlush = false };
            _ = Task.Run(ReadLoopAsync);
        }

        public async Task<IpcEnvelope> RequestAsync(string method, object? payload, int? timeoutMs)
        {
            if (_closed) throw new EngineHostException("EngineHost connection closed");
            long id = Interlocked.Increment(ref _nextRequestId);
            var tcs = new TaskCompletionSource<IpcEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_closed) throw new EngineHostException("EngineHost connection closed");
                _pending[id] = tcs;
            }

            var env = new IpcEnvelope
            {
                Type = "request",
                Id = id,
                Method = method,
                Payload = payload == null ? null : EngineHostProtocol.ToElement(payload),
            };

            try
            {
                await SendAsync(env).ConfigureAwait(false);
                if (timeoutMs.HasValue)
                {
                    using var cts = new CancellationTokenSource(timeoutMs.Value);
                    using var reg = cts.Token.Register(() => tcs.TrySetException(new TimeoutException("EngineHost request timeout: " + method)));
                    IpcEnvelope response = await tcs.Task.ConfigureAwait(false);
                    return response;
                }
                return await tcs.Task.ConfigureAwait(false);
            }
            catch
            {
                lock (_gate) _pending.Remove(id);
                throw;
            }
        }

        private async Task SendAsync(IpcEnvelope env)
        {
            if (_closed) throw new EngineHostException("EngineHost connection closed");
            string line = EngineHostProtocol.Serialize(env);
            await _writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_closed) throw new EngineHostException("EngineHost connection closed");
                await _writer.WriteLineAsync(line).ConfigureAwait(false);
                await _writer.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                CloseConnection();
                throw new EngineHostException("EngineHost send failed: " + ex.Message, "SendFailed", null, ex);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ReadLoopAsync()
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

                    switch (env.Type)
                    {
                        case "response":
                        {
                            TaskCompletionSource<IpcEnvelope>? tcs;
                            lock (_gate)
                            {
                                _pending.TryGetValue(env.Id, out tcs);
                                _pending.Remove(env.Id);
                            }
                            tcs?.TrySetResult(env);
                            break;
                        }
                        case "event":
                        {
                            HostEventPayload? payload = EngineHostProtocol.FromElement<HostEventPayload>(env.Payload);
                            if (payload != null)
                            {
                                try { EventReceived?.Invoke(payload); } catch { }
                            }
                            break;
                        }
                        case "prompt":
                        {
                            var promptEnv = env;
                            _ = Task.Run(() => HandlePromptAsync(promptEnv));
                            break;
                        }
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

        private async Task HandlePromptAsync(IpcEnvelope env)
        {
            // FD-020：断连/无法询问时默认“继续等待”，不再把 30 秒无响应等同强制丢写。
            int choice = 0;
            try
            {
                PromptPayload? prompt = EngineHostProtocol.FromElement<PromptPayload>(env.Payload);
                if (prompt != null)
                    choice = EngineHostClient.InvokeDrainPrompt(prompt.SessionId, prompt.Result ?? new DrainResult());
            }
            catch
            {
                choice = 0;
            }

            try
            {
                var response = new IpcEnvelope
                {
                    Type = "promptResponse",
                    Id = env.Id,
                    Payload = EngineHostProtocol.ToElement(new PromptResponse { Choice = choice }),
                };
                await SendAsync(response).ConfigureAwait(false);
            }
            catch
            {
                // 连接已断开
            }
        }

        private void CloseConnection()
        {
            if (_closed) return;
            _closed = true;
            try { _cts.Cancel(); } catch { }
            List<TaskCompletionSource<IpcEnvelope>> pending;
            lock (_gate)
            {
                pending = _pending.Values.ToList();
                _pending.Clear();
            }
            foreach (TaskCompletionSource<IpcEnvelope> tcs in pending)
                tcs.TrySetException(new EngineHostException("EngineHost connection closed"));
            try { _reader.Dispose(); } catch { }
            try { _writer.Dispose(); } catch { }
            try { _stream.Dispose(); } catch { }
            try { Closed?.Invoke(this); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CloseConnection();
            try { _writeLock.Dispose(); } catch { }
            try { _cts.Dispose(); } catch { }
        }
    }
}
