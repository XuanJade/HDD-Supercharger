using System.Security.Principal;
using System.Text.Json;
using FlyDisk.Engine;
using FlyDisk.EngineIpc;
using FlyDisk.Models;

internal static class RefreshTests
{
    private static readonly BlockGeometry Geometry = BlockGeometry.Minimal(512, 512L << 20);
    private static readonly SmartCounterSnapshot Counters = new() { Valid = true, Written = 10, Read = 8 };

    public static void Run(string temp, Action<bool, string> check)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var previousSid = L2DirectoryAcl.TestAdditionalAllowedSid;
        try
        {
            L2DirectoryAcl.TestAdditionalAllowedSid = identity.User ??
                throw new InvalidOperationException("Missing test process SID");
            var dir = Directory.CreateDirectory(Path.Combine(temp, "refresh"));
            CheckRestart(Config(dir, "offline"), online: false, check);
            CheckRestart(Config(dir, "online"), online: true, check);
            CheckRepeatedRefresh(Config(dir, "unknown"), check);
            CheckInterruptedRefresh(Config(dir, "interrupted"), check);
            CheckTakeover(Config(dir, "takeover"), check);
            CheckIdleRestarts(Config(dir, "idle"), check);
            CheckUnclean(Config(dir, "dirty"), L2LedgerStatus.Dirty, check);
            CheckUnclean(Config(dir, "recovered"), L2LedgerStatus.Recovered, check);
        }
        finally
        {
            L2DirectoryAcl.TestAdditionalAllowedSid = previousSid;
        }
    }

    private static DiskConfig Config(DirectoryInfo dir, string name) => new()
    {
        EnableSsdCache = true,
        SsdCachePath = dir.CreateSubdirectory(name).FullName,
        SsdCacheMaxBytes = Geometry.SlabBytes,
        RuntimeGeometry = Geometry
    };

    private static SsdCacheService Open(DiskConfig config, bool online = false, bool trusted = false,
        SmartCounterSnapshot? takeover = null) =>
        new(config, new BlockSourceInfo
        {
            Model = "Synthetic", SerialNumber = "RefreshTest",
            BytesPerSector = Geometry.BytesPerSector, SizeBytes = Geometry.WholeBlocks * Geometry.BlockSize,
            WasOnline = online, LedgerTrustEstablished = trusted, CountersAtTakeover = takeover
        }, Geometry, CachePolicy.For(null, config));

    private static bool Rejected(DiskConfig config, bool online = false)
    {
        try
        {
            Open(config, online).Release();
            return false;
        }
        catch (L2LedgerUnusableException) { return true; }
    }

    private static void CheckRestart(DiskConfig config, bool online, Action<bool, string> check)
    {
        var old = new byte[Geometry.BlockSize];
        var fresh = new byte[Geometry.BlockSize];
        var written = new byte[Geometry.BlockSize];
        var buffer = new byte[Geometry.BlockSize];
        Array.Fill(old, (byte)0xAA);
        Array.Fill(fresh, (byte)0xBB);
        Array.Fill(written, (byte)0xCC);
        var cache = Open(config);
        try
        {
            foreach (long block in new long[] { 5, 30, 55 }) cache.Insert(block, old, 0);
            check(cache.UsedSlots == 3 && cache.Freeze(), "Seed three cached blocks");
            cache.CommitLedger(LedgerCommit.Clean, L2SourceState.Unknown);
            check(cache.LedgerCommitError.Length == 0, "Seed clean ledger without SMART");
        }
        finally { cache.Release(); }

        check(!config.RuntimeRefreshL2 && Rejected(config, online), "Normal untrusted startup still rejected");
        var refresh = config.Clone();
        refresh.RuntimeRefreshL2 = true;
        check(!JsonSerializer.Serialize(refresh).Contains(nameof(DiskConfig.RuntimeRefreshL2)),
            "Refresh mode must not leak into config.json");
        var wire = JsonSerializer.Serialize(DiskConfigWire.From(refresh));
        var session = JsonSerializer.Deserialize<DiskConfigWire>(wire)!.ToDiskConfig();
        check(session.RuntimeRefreshL2 && !DiskConfigWire.From(config).ToDiskConfig().RuntimeRefreshL2,
            "Refresh mode survives UI/EngineHost IPC only for this session");

        void CheckContents(SsdCacheService current)
        {
            check(current.TryRead(5, buffer, 0) && buffer.SequenceEqual(fresh), "Read refreshed source data");
            check(current.TryRead(30, buffer, 0) && buffer.SequenceEqual(written), "Read full-block write");
            check(!current.TryRead(55, buffer, 0) && !current.TryRead(55, buffer, 0, touch: false),
                "Unrefreshed third block must miss for normal and preheat reads");
            check(current.CollectPreheatCandidates(0).SequenceEqual(new long[] { 5, 30 }),
                "Only refreshed entries qualify for preheating");
        }

        cache = Open(session, online);
        try
        {
            check(cache.LoadedFromDisk && cache.CollectPreheatCandidates(0).Length == 0,
                "Loaded metadata cannot preheat stale blocks");
            check(!cache.TryRead(5, buffer, 0) && !cache.TryRead(30, buffer, 0, touch: false) &&
                  !cache.TryRead(55, buffer, 0) && buffer.All(b => b == 0), "No old bytes exposed");
            cache.Insert(5, fresh, 0);
            cache.UpdateExisting(30, written, 0);
            CheckContents(cache);

            check(cache.Freeze(), "Freeze before committing refresh");
            // 按需回源后提交有效基线必须重建检查点，排除未刷新的旧块。
            long generation = cache.Generation;
            cache.CommitLedger(LedgerCommit.Clean, L2SourceState.FromCounters(Counters, true));
            check(cache.LedgerCommitError.Length == 0 && cache.Generation > generation,
                "Live baseline forces a checkpoint of refreshed blocks");
        }
        finally { cache.Release(); }

        check(SsdCacheService.TryReadLedgerStatus(config, out var probe) && probe.Status == L2LedgerStatus.Clean,
            "Ledger stays clean after refresh");
        cache = Open(config, trusted: true, takeover: Counters);
        try { CheckContents(cache); }
        finally { cache.Release(); }
    }

    private static void SeedTrusted(DiskConfig config, Action<bool, string> check)
    {
        var cache = Open(config);
        try
        {
            var block = new byte[Geometry.BlockSize];
            Array.Fill(block, (byte)0xAA);
            cache.Insert(5, block, 0);
            check(cache.UsedSlots == 1 && cache.Freeze(), "Seed one block with a live baseline");
            cache.CommitLedger(LedgerCommit.Clean, L2SourceState.FromCounters(Counters, true));
            check(cache.LedgerCommitError.Length == 0, "Commit live baseline");
        }
        finally { cache.Release(); }

        check(SsdCacheService.TryReadLedgerStatus(config, out var probe) &&
              probe.Status == L2LedgerStatus.Clean && L2TrustPolicy.Evaluate(probe.Status, new BlockSourceInfo(),
                  L2TrustPolicy.CompareCounters(probe.Source, Counters)).Trusted, "Preflight trusts original count");
    }

    private static void CheckRepeatedRefresh(DiskConfig config, Action<bool, string> check)
    {
        SeedTrusted(config, check);
        config.RuntimeRefreshL2 = true;
        var cache = Open(config);
        var block = new byte[Geometry.BlockSize];
        try
        {
            long generation = cache.Generation;
            check(!cache.TryRead(5, block, 0), "First refresh ignores old live baseline");
            Array.Fill(block, (byte)0xBB);
            cache.Insert(5, block, 0);
            check(cache.Freeze(), "Freeze before a log-only commit");
            cache.CommitLedger(LedgerCommit.Clean, L2SourceState.Unknown);
            check(cache.LedgerCommitError.Length == 0 && cache.Generation == generation,
                "Unknown baseline appends CleanCommit without checkpoint rotation");
        }
        finally { cache.Release(); }

        check(SsdCacheService.TryReadLedgerStatus(config, out var probe) && probe.Status == L2LedgerStatus.Clean &&
              probe.LogRecords > 0 && !probe.Source.HasBaseline, "Unknown CleanCommit supersedes old live count");
        var decision = L2TrustPolicy.Evaluate(probe.Status, new BlockSourceInfo(),
            L2TrustPolicy.CompareCounters(probe.Source, Counters));
        config.RuntimeRefreshL2 = L2TrustPolicy.CanRefreshOnDemand(probe, decision);
        check(config.RuntimeRefreshL2, "Second clean restart can refresh on demand");
        cache = Open(config);
        try
        {
            var buffer = new byte[Geometry.BlockSize];
            check(cache.LoadedFromDisk && cache.UsedSlots == 1 && !cache.TryRead(5, buffer, 0) &&
                  cache.CollectPreheatCandidates(0).Length == 0, "Previous refresh does not carry over trust");
            Array.Fill(block, (byte)0xCC);
            cache.Insert(5, block, 0);
            check(cache.TryRead(5, buffer, 0) && buffer.SequenceEqual(block), "Second refresh accepts fresh bytes");
        }
        finally { cache.Release(); }
    }

    private static void CheckInterruptedRefresh(DiskConfig config, Action<bool, string> check)
    {
        SeedTrusted(config, check);
        config.RuntimeRefreshL2 = true;
        Open(config).Release(); // 结束会话但不提交，模拟 SessionStart 之后崩溃。
        check(SsdCacheService.TryReadLedgerStatus(config, out var probe) &&
              probe.Status == L2LedgerStatus.Recovered && !probe.Source.HasBaseline &&
              L2TrustPolicy.CompareCounters(probe.Source, Counters) == L2CounterEvidence.Unknown,
            "Interruption cannot restore the old live baseline");
    }

    private static void CheckTakeover(DiskConfig config, Action<bool, string> check)
    {
        SeedTrusted(config, check);
        var cache = Open(config, trusted: true, takeover: Counters with { Written = Counters.Written + 1 });
        try
        {
            var buffer = new byte[Geometry.BlockSize];
            check(cache.LoadedFromDisk && !cache.TryRead(5, buffer, 0) &&
                  cache.CollectPreheatCandidates(0).Length == 0, "Write between preflight and takeover blocks hits");
            var fresh = new byte[Geometry.BlockSize];
            Array.Fill(fresh, (byte)0xDD);
            cache.Insert(5, fresh, 0);
            check(cache.TryRead(5, buffer, 0) && buffer.SequenceEqual(fresh), "Takeover miss accepts source refill");
        }
        finally { cache.Release(); }
    }

    private static void CheckIdleRestarts(DiskConfig config, Action<bool, string> check)
    {
        var sample = Counters with { FromDeviceStatistics = true, Written = 200_000_000_012, Read = 48_000_000_001 };
        var cache = Open(config);
        var data = new byte[Geometry.BlockSize];
        Array.Fill(data, (byte)0x47);
        try
        {
            cache.Insert(47, data, 0);
            check(cache.Freeze(), "Freeze seeded ATA cache");
            cache.CommitLedger(LedgerCommit.Clean, L2SourceState.FromCounters(sample, true));
        }
        finally { cache.Release(); }
        for (int cycle = 0; cycle < 3; cycle++)
        {
            check(SsdCacheService.TryReadLedgerStatus(config, out var probe) &&
                  probe.Status == L2LedgerStatus.Clean && probe.Source.FromDeviceStatistics &&
                  L2TrustPolicy.CompareCounters(probe.Source, sample) == L2CounterEvidence.Matching,
                  "ATA counter stays trusted on idle restart");
            cache = Open(config, trusted: true, takeover: sample);
            try
            {
                var read = new byte[Geometry.BlockSize];
                check(cache.TryRead(47, read, 0) && data.SequenceEqual(read), "Warm L2 hit after idle restart");
                bool live = L2TrustPolicy.ProvesLiveness(sample, sample, cache.LoadedSourceState, false, false);
                check(live && cache.Freeze(), "No source IO needed to retain proven liveness");
                cache.CommitLedger(LedgerCommit.Clean, L2SourceState.FromCounters(sample, live));
                check(cache.LedgerCommitError.Length == 0, "Idle stop remains clean");
            }
            finally { cache.Release(); }
        }
    }

    private static void CheckUnclean(DiskConfig config, L2LedgerStatus expected, Action<bool, string> check)
    {
        var cache = Open(config);
        try
        {
            // 只有 SessionStart 而没有提交时为 Recovered。Dispose 会自动提交 Clean，必须单独 Release。
            if (expected == L2LedgerStatus.Dirty) cache.CommitLedger(LedgerCommit.Dirty);
        }
        finally { cache.Release(); }
        config.RuntimeRefreshL2 = true;
        check(SsdCacheService.TryReadLedgerStatus(config, out var probe) && probe.Status == expected,
            $"Seed {expected} ledger");
        check(Rejected(config), $"Refresh cannot bypass {expected} ledger gate");
    }
}
