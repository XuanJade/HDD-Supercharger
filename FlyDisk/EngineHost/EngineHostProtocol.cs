// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
// ...
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using FlyDisk.Engine;
using FlyDisk.Models;

namespace FlyDisk.EngineIpc
{
    /// <summary>EngineHost ↔ UI 的 JSON 行协议与 DTO。所有类型跨进程传输用，保持字段可空、向后兼容。</summary>
    public static class EngineHostProtocol
    {
        public const string DefaultPipeName = "FlyDisk.EngineHost";
        public const string PipeNameEnvVar = "FLYDISK_ENGINE_PIPE";
        public const string HostExeEnvVar = "FLYDISK_ENGINE_HOST_EXE";
        public const string LocalEngineEnvVar = "FLYDISK_LOCAL_ENGINE";
        /// <summary>FD-019：宿主与客户端必须一致的协议版本（hello 握手校验）。</summary>
        public const int ProtocolVersion = 1;

        /// <summary>
        /// FD-019：是否允许环境变量覆盖管道名 / 宿主路径。
        /// 提权进程绝不接受调用者环境提供的覆盖（普通用户可用环境诱导提权 UI 启动任意 exe / 连接伪造管道）；
        /// 测试进程（未提权）仍可用环境变量隔离测试管道。
        /// </summary>
        public static bool IsEnvironmentOverrideAllowed()
        {
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                return !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        internal static string ResolvePipeName(string? envValue, bool allowEnvOverride)
        {
            if (!allowEnvOverride || string.IsNullOrWhiteSpace(envValue)) return DefaultPipeName;
            return envValue!;
        }

        public static string PipeName
        {
            get
            {
                string? value = Environment.GetEnvironmentVariable(PipeNameEnvVar);
                return ResolvePipeName(value, IsEnvironmentOverrideAllowed());
            }
        }

        public static readonly JsonSerializerOptions JsonOptions = CreateOptions();

        private static JsonSerializerOptions CreateOptions()
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                PropertyNameCaseInsensitive = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            };
            options.Converters.Add(new JsonStringEnumConverter());
            return options;
        }

        public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);
        public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOptions);
        public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, JsonOptions);
        public static T? FromElement<T>(JsonElement? element) =>
            element.HasValue ? element.Value.Deserialize<T>(JsonOptions) : default;
    }

    public sealed class IpcEnvelope
    {
        /// <summary>request | response | event | prompt | promptResponse</summary>
        public string Type { get; set; } = string.Empty;
        public long Id { get; set; }
        public string? Method { get; set; }
        public JsonElement? Payload { get; set; }
        public JsonElement? Result { get; set; }
        public bool Ok { get; set; } = true;
        public string? Error { get; set; }
        public string? ErrorKind { get; set; }
        public JsonElement? ErrorData { get; set; }
    }

    /// <summary>FD-019：客户端连接后首先调用的 hello 应答；协议版本不符或旧宿主无 hello 时拒绝复用该连接。</summary>
    public sealed class HostHelloWire
    {
        public int ProtocolVersion { get; set; }
        public int ProcessId { get; set; }
        public string ExecutablePath { get; set; } = string.Empty;
    }

    // ===== 基本对象 wire DTO =====

    public sealed class DiskInfoWire
    {
        public int DiskNumber { get; set; }
        public int BytesPerSector { get; set; }
        public long SizeBytes { get; set; }
        public bool IsOnline { get; set; }
        public bool IsReadOnly { get; set; }
        public bool RemovableMedia { get; set; }
        public int BusType { get; set; }
        public bool DeviceHotplug { get; set; }
        public string VendorId { get; set; } = string.Empty;
        public string ProductId { get; set; } = string.Empty;
        public string ProductRevision { get; set; } = string.Empty;
        public string SerialNumber { get; set; } = string.Empty;
        public bool IncursSeekPenalty { get; set; }
        public bool SeekPenaltyKnown { get; set; }
        public List<string> DriveLetters { get; set; } = new();

        public static DiskInfoWire From(PhysicalDiskInfo info) => new()
        {
            DiskNumber = info.DiskNumber,
            BytesPerSector = info.BytesPerSector,
            SizeBytes = info.SizeBytes,
            IsOnline = info.IsOnline,
            IsReadOnly = info.IsReadOnly,
            RemovableMedia = info.RemovableMedia,
            BusType = info.BusType,
            DeviceHotplug = info.DeviceHotplug,
            VendorId = info.VendorId,
            ProductId = info.ProductId,
            ProductRevision = info.ProductRevision,
            SerialNumber = info.SerialNumber,
            IncursSeekPenalty = info.IncursSeekPenalty,
            SeekPenaltyKnown = info.SeekPenaltyKnown,
            DriveLetters = info.DriveLetters.ToList(),
        };

        public PhysicalDiskInfo ToPhysicalDiskInfo()
        {
            var info = new PhysicalDiskInfo
            {
                DiskNumber = DiskNumber,
                BytesPerSector = BytesPerSector,
                SizeBytes = SizeBytes,
                IsOnline = IsOnline,
                IsReadOnly = IsReadOnly,
                RemovableMedia = RemovableMedia,
                BusType = BusType,
                DeviceHotplug = DeviceHotplug,
                VendorId = VendorId,
                ProductId = ProductId,
                ProductRevision = ProductRevision,
                SerialNumber = SerialNumber,
                IncursSeekPenalty = IncursSeekPenalty,
                SeekPenaltyKnown = SeekPenaltyKnown,
            };
            info.DriveLetters.AddRange(DriveLetters ?? new List<string>());
            return info;
        }
    }

    public sealed class BlockSourceInfoWire
    {
        public string Model { get; set; } = string.Empty;
        public string SerialNumber { get; set; } = string.Empty;
        public string VendorId { get; set; } = string.Empty;
        public string ProductId { get; set; } = string.Empty;
        public string FirmwareRevision { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public int BytesPerSector { get; set; }
        /// <summary>FD-023：0xB1 MediumRotationRate 源盘属性（0=未报告，1=非旋转，>1=RPM）。</summary>
        public ushort MediumRotationRate { get; set; }
        public bool WasOnline { get; set; }
        public bool IsRemovableDevice { get; set; }
        public bool IsHotPlugDisk { get; set; }
        public bool AllowOnlineLedger { get; set; }
        public bool LedgerTrustEstablished { get; set; }

        public static BlockSourceInfoWire From(BlockSourceInfo info) => new()
        {
            Model = info.Model,
            SerialNumber = info.SerialNumber,
            VendorId = info.VendorId,
            ProductId = info.ProductId,
            FirmwareRevision = info.FirmwareRevision,
            SizeBytes = info.SizeBytes,
            BytesPerSector = info.BytesPerSector,
            MediumRotationRate = info.MediumRotationRate,
            WasOnline = info.WasOnline,
            IsRemovableDevice = info.IsRemovableDevice,
            IsHotPlugDisk = info.IsHotPlugDisk,
            AllowOnlineLedger = info.AllowOnlineLedger,
            LedgerTrustEstablished = info.LedgerTrustEstablished,
        };

        public BlockSourceInfo ToBlockSourceInfo() => new()
        {
            Model = Model,
            SerialNumber = SerialNumber,
            VendorId = VendorId,
            ProductId = ProductId,
            FirmwareRevision = FirmwareRevision,
            SizeBytes = SizeBytes,
            BytesPerSector = BytesPerSector,
            MediumRotationRate = MediumRotationRate,
            WasOnline = WasOnline,
            IsRemovableDevice = IsRemovableDevice,
            IsHotPlugDisk = IsHotPlugDisk,
            AllowOnlineLedger = AllowOnlineLedger,
            LedgerTrustEstablished = LedgerTrustEstablished,
        };
    }

    public sealed class BlockGeometryWire
    {
        public int BytesPerSector { get; set; }
        public int SectorsPerBlock { get; set; }
        public long WholeBlocks { get; set; }
        public int BlockSize { get; set; }

        public static BlockGeometryWire From(BlockGeometry geometry) => new()
        {
            BytesPerSector = geometry.BytesPerSector,
            SectorsPerBlock = geometry.SectorsPerBlock,
            WholeBlocks = geometry.WholeBlocks,
            BlockSize = geometry.BlockSize,
        };

        public BlockGeometry ToGeometry()
        {
            long size = WholeBlocks > 0 ? WholeBlocks * Math.Max(1, BlockSize) : 0;
            return BlockGeometry.Clamped(BytesPerSector, SectorsPerBlock, size);
        }
    }

    public sealed class L2DiskConfigWire
    {
        public string DiskIdentity { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public string CacheVolume { get; set; } = string.Empty;
        public long MaxBytes { get; set; }
        public int SectorsPerBlock { get; set; }
        public long OwnerHash { get; set; }
        public int BytesPerSector { get; set; }

        public static L2DiskConfigWire From(L2DiskConfig c) => new()
        {
            DiskIdentity = c.DiskIdentity,
            Enabled = c.Enabled,
            CacheVolume = c.CacheVolume,
            MaxBytes = c.MaxBytes,
            SectorsPerBlock = c.SectorsPerBlock,
            OwnerHash = c.OwnerHash,
            BytesPerSector = c.BytesPerSector,
        };

        public L2DiskConfig ToConfig() => new()
        {
            DiskIdentity = DiskIdentity,
            Enabled = Enabled,
            CacheVolume = CacheVolume,
            MaxBytes = MaxBytes,
            SectorsPerBlock = SectorsPerBlock,
            OwnerHash = OwnerHash,
            BytesPerSector = BytesPerSector,
        };
    }

    /// <summary>DiskConfig 的完整 wire（含 [JsonIgnore] 的运行期字段，用于跨进程传递本次会话配置）。</summary>
    public sealed class DiskConfigWire
    {
        public int SchemaVersion { get; set; }
        public BlockGeometryWire? RuntimeGeometry { get; set; }
        public bool EnableSsdCache { get; set; }
        public bool RuntimeRefreshL2 { get; set; }
        public string SsdCachePath { get; set; } = string.Empty;
        public long SsdCacheMaxBytes { get; set; }
        public CachePolicy? RuntimePolicy { get; set; }
        public JournalDirective JournalDirective { get; set; }
        public List<string> RuntimeJournalVolumes { get; set; } = new();
        public List<string> RuntimeJournalCacheDirectories { get; set; } = new();

        public string Language { get; set; } = string.Empty;
        public bool ShowTrivia { get; set; } = true;
        public string ThemeMode { get; set; } = "system";
        public bool AutoReonlineAfterStop { get; set; }
        public bool EnableAutoIscsiLogin { get; set; } = true;
        public bool AllowRiskBypass { get; set; }
        public bool ParallelTarget { get; set; } = true;
        public int ParallelWorkers { get; set; } = 4;
        public int ParallelIo { get; set; } = 8;
        public string TargetIqn { get; set; } = string.Empty;
        public string ListenAddress { get; set; } = "127.0.0.1";
        public int ListenPort { get; set; } = 3260;
        public List<DiskModeConfig> DiskModes { get; set; } = new();
        public bool EnableMemoryCache { get; set; }
        public bool EnablePreheat { get; set; }
        public int PreheatDelaySeconds { get; set; } = 10;
        public int PreheatRateMBps { get; set; } = 100;
        public double EvictionThreshold { get; set; } = 0.8;
        public double StopCachingThreshold { get; set; } = 0.9;
        public long L1MaxBytes { get; set; }
        public int EvictionWindowSeconds { get; set; } = 3600;
        public int EvictionGraceSeconds { get; set; } = 2;
        public int EvictionBatchBlocks { get; set; } = 256;
        public List<L2DiskConfigWire> L2Disks { get; set; } = new();
        public double SsdConservativeThreshold { get; set; } = 0.8;
        public double SsdCacheGhostFraction { get; set; } = 1.0;
        public bool TraceFileLogging { get; set; }
        public int DrainTimeoutMs { get; set; } = 60000;
        public int ShutdownFlushBudgetMs { get; set; } = 15000;

        public static DiskConfigWire From(DiskConfig c) => new()
        {
            SchemaVersion = c.SchemaVersion,
            RuntimeGeometry = c.RuntimeGeometry is { } geometry ? BlockGeometryWire.From(geometry) : null,
            EnableSsdCache = c.EnableSsdCache,
            RuntimeRefreshL2 = c.RuntimeRefreshL2,
            SsdCachePath = c.SsdCachePath,
            SsdCacheMaxBytes = c.SsdCacheMaxBytes,
            RuntimePolicy = c.RuntimePolicy,
            JournalDirective = c.JournalDirective,
            RuntimeJournalVolumes = c.RuntimeJournalVolumes.ToList(),
            RuntimeJournalCacheDirectories = c.RuntimeJournalCacheDirectories.ToList(),
            Language = c.Language,
            ShowTrivia = c.ShowTrivia,
            ThemeMode = c.ThemeMode,
            AutoReonlineAfterStop = c.AutoReonlineAfterStop,
            EnableAutoIscsiLogin = c.EnableAutoIscsiLogin,
            AllowRiskBypass = c.AllowRiskBypass,
            ParallelTarget = c.ParallelTarget,
            ParallelWorkers = c.ParallelWorkers,
            ParallelIo = c.ParallelIo,
            TargetIqn = c.TargetIqn,
            ListenAddress = c.ListenAddress,
            ListenPort = c.ListenPort,
            DiskModes = c.DiskModes.Select(m => m.Clone()).ToList(),
            EnableMemoryCache = c.EnableMemoryCache,
            EnablePreheat = c.EnablePreheat,
            PreheatDelaySeconds = c.PreheatDelaySeconds,
            PreheatRateMBps = c.PreheatRateMBps,
            EvictionThreshold = c.EvictionThreshold,
            StopCachingThreshold = c.StopCachingThreshold,
            L1MaxBytes = c.L1MaxBytes,
            EvictionWindowSeconds = c.EvictionWindowSeconds,
            EvictionGraceSeconds = c.EvictionGraceSeconds,
            EvictionBatchBlocks = c.EvictionBatchBlocks,
            L2Disks = c.L2Disks.Select(L2DiskConfigWire.From).ToList(),
            SsdConservativeThreshold = c.SsdConservativeThreshold,
            SsdCacheGhostFraction = c.SsdCacheGhostFraction,
            TraceFileLogging = c.TraceFileLogging,
            DrainTimeoutMs = c.DrainTimeoutMs,
            ShutdownFlushBudgetMs = c.ShutdownFlushBudgetMs,
        };

        public DiskConfig ToDiskConfig()
        {
            var config = new DiskConfig
            {
                SchemaVersion = SchemaVersion,
                RuntimeGeometry = RuntimeGeometry?.ToGeometry(),
                EnableSsdCache = EnableSsdCache,
                RuntimeRefreshL2 = RuntimeRefreshL2,
                SsdCachePath = SsdCachePath,
                SsdCacheMaxBytes = SsdCacheMaxBytes,
                RuntimePolicy = RuntimePolicy,
                JournalDirective = JournalDirective,
                RuntimeJournalVolumes = RuntimeJournalVolumes?.ToList() ?? new List<string>(),
                RuntimeJournalCacheDirectories = RuntimeJournalCacheDirectories?.ToList() ?? new List<string>(),
                Language = Language,
                ShowTrivia = ShowTrivia,
                ThemeMode = ThemeMode,
                AutoReonlineAfterStop = AutoReonlineAfterStop,
                EnableAutoIscsiLogin = EnableAutoIscsiLogin,
                AllowRiskBypass = AllowRiskBypass,
                ParallelTarget = ParallelTarget,
                ParallelWorkers = ParallelWorkers,
                ParallelIo = ParallelIo,
                TargetIqn = TargetIqn,
                ListenAddress = ListenAddress,
                ListenPort = ListenPort,
                DiskModes = (DiskModes ?? new List<DiskModeConfig>()).Select(m => m.Clone()).ToList(),
                EnableMemoryCache = EnableMemoryCache,
                EnablePreheat = EnablePreheat,
                PreheatDelaySeconds = PreheatDelaySeconds,
                PreheatRateMBps = PreheatRateMBps,
                EvictionThreshold = EvictionThreshold,
                StopCachingThreshold = StopCachingThreshold,
                L1MaxBytes = L1MaxBytes,
                EvictionWindowSeconds = EvictionWindowSeconds,
                EvictionGraceSeconds = EvictionGraceSeconds,
                EvictionBatchBlocks = EvictionBatchBlocks,
                L2Disks = (L2Disks ?? new List<L2DiskConfigWire>()).Select(e => e.ToConfig()).ToList(),
                SsdConservativeThreshold = SsdConservativeThreshold,
                SsdCacheGhostFraction = SsdCacheGhostFraction,
                TraceFileLogging = TraceFileLogging,
                DrainTimeoutMs = DrainTimeoutMs,
                ShutdownFlushBudgetMs = ShutdownFlushBudgetMs,
            };
            return config;
        }
    }

    // ===== 会话状态 / 结果 =====

    public sealed class SessionStateWire
    {
        public bool IsRunning { get; set; }
        public bool IsStopping { get; set; }
        public bool WriteBackDegraded { get; set; }
        public bool SourceGuardFaulted { get; set; }
        public string? SourceGuardMessage { get; set; }
        public int LocalDiskNumber { get; set; } = -1;
        public string ListenEndpoint { get; set; } = string.Empty;
        public List<int> CloneDiskNumbers { get; set; } = new();
        public BlockSourceInfoWire? SourceInfo { get; set; }
        public int JournalReplayedBlocks { get; set; }
        public int JournalIgnoredBlocks { get; set; }
        public long JournalReplayElapsedMs { get; set; }
        public LedgerCommit LastLedgerCommit { get; set; }
        public long LastStopFlushMs { get; set; }

        public static SessionStateWire From(TargetService engine) => new()
        {
            IsRunning = engine.IsRunning,
            IsStopping = engine.IsStopping,
            WriteBackDegraded = engine.WriteBackDegraded,
            SourceGuardFaulted = engine.SourceGuardFaulted,
            SourceGuardMessage = engine.SourceGuardMessage,
            LocalDiskNumber = engine.LocalDiskNumber,
            ListenEndpoint = engine.ListenEndpoint,
            CloneDiskNumbers = engine.CloneDiskNumbers.ToList(),
            SourceInfo = engine.SourceInfo is { } info ? BlockSourceInfoWire.From(info) : null,
            JournalReplayedBlocks = engine.JournalReplayedBlocks,
            JournalIgnoredBlocks = engine.JournalIgnoredBlocks,
            JournalReplayElapsedMs = engine.JournalReplayElapsedMs,
            LastLedgerCommit = engine.LastLedgerCommit,
            LastStopFlushMs = engine.LastStopFlushMs,
        };
    }

    public sealed class EngineResultWire
    {
        public EngineOutcome Outcome { get; set; }
        public string Message { get; set; } = string.Empty;
        public StopFailureKind FailureKind { get; set; }
        public int Connections { get; set; }
        public uint LogoutRc { get; set; }
        public DrainResult? Drain { get; set; }
        public bool PostLogoutForcedDirty { get; set; }
        public string LedgerCommitWarning { get; set; } = string.Empty;

        public static EngineResultWire From(EngineResult result) => new()
        {
            Outcome = result.Outcome,
            Message = result.Message,
            FailureKind = result.FailureKind,
            Connections = result.Connections,
            LogoutRc = result.LogoutRc,
            Drain = result.Drain,
            PostLogoutForcedDirty = result.PostLogoutForcedDirty,
            LedgerCommitWarning = result.LedgerCommitWarning,
        };

        public EngineResult ToEngineResult() =>
            EngineResult.FromParts(Outcome, Message, FailureKind, Connections, LogoutRc, Drain, PostLogoutForcedDirty,
                LedgerCommitWarning ?? string.Empty);
    }

    public sealed class SessionDescriptorWire
    {
        public string SessionId { get; set; } = string.Empty;
        public DiskInfoWire Disk { get; set; } = new();
        public DiskConfigWire Config { get; set; } = new();
        public SessionStateWire State { get; set; } = new();
    }

    public sealed class StartRequest
    {
        public string SessionId { get; set; } = string.Empty;
        public DiskInfoWire Disk { get; set; } = new();
        public DiskConfigWire Config { get; set; } = new();
        public bool AllowOnlineLedger { get; set; }
        public bool LedgerTrustConfirmed { get; set; }
    }

    public sealed class StartResponse
    {
        public EngineResultWire Result { get; set; } = new();
        public SessionStateWire State { get; set; } = new();
    }

    public sealed class StopRequest
    {
        public string SessionId { get; set; } = string.Empty;
        public bool VerifyVolumes { get; set; } = true;
        public bool Interactive { get; set; }
    }

    public sealed class SessionCommandResponse
    {
        public EngineResultWire Result { get; set; } = new();
        public SessionStateWire? State { get; set; }
    }

    public sealed class SessionIdRequest
    {
        public string SessionId { get; set; } = string.Empty;
    }

    public sealed class SmartPageResponse
    {
        public bool Ok { get; set; }
        public byte[] Data { get; set; } = Array.Empty<byte>();
    }

    public sealed class PromptResponse
    {
        public int Choice { get; set; }
    }

    public sealed class PromptPayload
    {
        public string SessionId { get; set; } = string.Empty;
        public DrainResult Result { get; set; } = new();
    }

    public sealed class HostEventPayload
    {
        public string SessionId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string? Arg1 { get; set; }
        public string? Arg2 { get; set; }
        public int Int1 { get; set; }
        public int Int2 { get; set; }
        public int Int3 { get; set; }
    }

    public sealed class JournalReplayErrorWire
    {
        public string Path { get; set; } = string.Empty;
        public JournalReplayResult Result { get; set; } = new();
    }
}
