// 回归测试只使用合成 ATA 页和临时目录中的 v5 账本，不打开物理设备。
// dotnet run --project tests/L2Counters -c Release
using System.Buffers.Binary;
using FlyDisk.Engine;
using static FlyDisk.Engine.L2TrustPolicy;

internal static class Program
{
    private const ulong Written = 0x1234_5678_9ABC;
    private const ulong Read = 0xABCD_0000_0011;
    private static int _checks;

    private static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
        _checks++;
    }

    private static int Main()
    {
        var temp = Directory.CreateTempSubdirectory("FlyDisk-L2Counters-");
        LogService.DataDirectoryOverrideForTests = temp.FullName;
        try
        {
            CheckCommands();
            var smart = CheckSmart();
            var stats = CheckStatistics();
            CheckPolicy(smart, stats);
            CheckPersistence(temp.FullName, smart, stats);
            RefreshTests.Run(temp.FullName, Check);
            Console.WriteLine($"L2 counters: {_checks} passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"L2 counters: {_checks} passed before failure. {ex}");
            if (File.Exists(LogService.DebugLogFilePath))
                Console.Error.WriteLine(File.ReadAllText(LogService.DebugLogFilePath));
            return 1;
        }
        finally
        {
            LogService.DataDirectoryOverrideForTests = null;
            temp.Delete(recursive: true);
        }
    }

    private static void CheckCommands()
    {
        Check(SmartCounterReader.BuildAtaTaskFile().SequenceEqual(
            new byte[] { 0xD0, 1, 1, 0x4F, 0xC2, 0xA0, 0xB0, 0 }), "SMART READ DATA task file");
        Check(SmartCounterReader.BuildDeviceStatisticsTaskFile().SequenceEqual(
            new byte[] { 0, 1, 4, 1, 0, 0xA0, 0x2F, 0 }), "READ LOG EXT task file");
        Check(SmartCounterReader.BuildDeviceStatisticsCdb().SequenceEqual(
            new byte[] { 0x85, 0x09, 0x0E, 0, 0, 0, 1, 0, 4, 0, 1, 0, 0, 0xA0, 0x2F, 0 }),
            "SAT16 READ LOG EXT, EXTEND=1, log 04h page 01h");
    }

    private static SmartCounterSnapshot CheckSmart()
    {
        var data = new byte[512];
        data[0] = 1;
        void Attribute(int index, byte id, ulong raw)
        {
            int offset = 2 + index * 12;
            data[offset] = id;
            for (int i = 0; i < 6; i++) data[offset + 5 + i] = (byte)(raw >> (8 * i));
        }
        Attribute(0, 0x0C, 7);
        Attribute(1, 0xF2, Read);
        for (int i = 2; i < 30; i++) Attribute(i, 0x09, 9);
        Attribute(30, 0xF1, Written);
        Check(!SmartCounterReader.TryParse(data, out var missing) && !missing.Valid,
            "No F1: ignore F2 and vendor bytes outside the 30 attributes");
        Attribute(29, 0xF1, Written);
        Check(SmartCounterReader.TryParse(data, out var smart) && smart.Valid && !smart.FromDeviceStatistics,
            "Last legal F1 in SMART table");
        Check(smart.Written == Written && smart.Read == Read && smart.PowerCycles == 7, "SMART raw values");
        return smart;
    }

    private static SmartCounterSnapshot CheckStatistics()
    {
        var page = new byte[512];
        page[0] = 1; // 版本
        page[2] = 1; // General Statistics
        void Entry(int offset, ulong value) =>
            BinaryPrimitives.WriteUInt64LittleEndian(page.AsSpan(offset), (3UL << 62) | value);
        Entry(8, 7);
        Entry(24, Written);
        Entry(32, 123); // 写命令数，不得当作写入扇区数
        Entry(40, Read);
        Check(SmartCounterReader.TryParseDeviceStatistics(page, out var stats) &&
              stats.Valid && stats.FromDeviceStatistics, "Device Statistics source");
        Check(stats.Written == Written && stats.Read == Read && stats.PowerCycles == 7,
            "48-bit logical sectors and reset count");

        static void Reject(byte[] invalid, string reason) =>
            Check(!SmartCounterReader.TryParseDeviceStatistics(invalid, out var parsed) && !parsed.Valid, reason);
        Reject(page[..511], "Short transfer");
        Reject(new byte[512], "Empty page");
        var saturated = (byte[])page.Clone();
        Array.Fill(saturated, (byte)0xff, 24, 6);
        Reject(saturated, "Saturated write counter");
        foreach (var (offset, value, reason) in new[]
        {
            (2, 2, "Wrong page"), (0, 0, "Missing revision"), (31, 0x40, "Unsupported write count"),
            (31, 0x80, "Invalid write count"), (31, 0xE0, "Normalized write count")
        })
        {
            var bad = (byte[])page.Clone();
            bad[offset] = (byte)value;
            Reject(bad, reason);
        }
        page[47] = 0x80;
        Check(SmartCounterReader.TryParseDeviceStatistics(page, out var writeOnly) &&
              writeOnly.Written == Written && writeOnly.Read == 0, "Optional read counter unavailable");
        return stats;
    }

    private static void CheckPolicy(SmartCounterSnapshot smart, SmartCounterSnapshot stats)
    {
        var offline = new BlockSourceInfo();
        var online = new BlockSourceInfo { WasOnline = true };
        var old = L2SourceState.FromCounters(smart, true);
        var baseline = L2SourceState.FromCounters(stats, true);
        Check(old.HasBaseline && !old.FromDeviceStatistics && (int)old.Flags == 7, "Legacy flags");
        Check(baseline.HasBaseline && baseline.FromDeviceStatistics && (int)baseline.Flags == 11,
            "Device Statistics uses bit 3 without the legacy baseline bit");
        Check(CompareCounters(old, smart) == L2CounterEvidence.Matching, "Legacy F1 restart");
        Check(CompareCounters(old, stats) == L2CounterEvidence.Unknown &&
              CompareCounters(baseline, smart) == L2CounterEvidence.Unknown, "Same number, different sources");
        Check(CompareCounters(baseline, default) == L2CounterEvidence.Unknown, "Missing current count");
        Check(CompareCounters(L2SourceState.Unknown, stats) == L2CounterEvidence.Unknown, "Missing baseline");
        var ambiguous = baseline;
        ambiguous.Flags |= L2SourceFlags.HasBaseline;
        Check(CompareCounters(ambiguous, stats) == L2CounterEvidence.Unknown, "Conflicting source flags");
        Check(CompareCounters(L2SourceState.FromCounters(stats, false), stats) == L2CounterEvidence.Unknown,
            "Unproven liveness");
        var match = CompareCounters(baseline, stats);
        Check(match == L2CounterEvidence.Matching, "Matching device statistics");
        Check(!Evaluate(L2LedgerStatus.Clean, offline, L2CounterEvidence.Unknown).Trusted,
            "Clean alone cannot establish trust");
        Check(!Evaluate(L2LedgerStatus.Clean, online, match).Trusted, "Source came online");
        Check(!Evaluate(L2LedgerStatus.Dirty, offline, match).Trusted, "Dirty ledger");
        Check(!Evaluate(L2LedgerStatus.Recovered, offline, L2CounterEvidence.Unknown).Trusted, "Unproven recovery");
        var written = stats with { Written = Written + 1 };
        var changed = CompareCounters(baseline, written);
        Check(changed == L2CounterEvidence.Changed && !Evaluate(L2LedgerStatus.Clean, offline, changed).Trusted,
            "One external sector written");
        Check(ProvesLiveness(stats, stats, baseline, false, false), "Idle session inherits liveness");
        Check(!ProvesLiveness(stats, stats, old, false, false), "No inheritance across sources");
        Check(!ProvesLiveness(stats, stats, default, false, false), "Idle cannot establish liveness");
        Check(!ProvesLiveness(stats, stats, baseline, true, true), "Static bridge with actual I/O");
        Check(!ProvesLiveness(stats, stats with { Read = Read + 1 }, baseline, true, true),
            "Moving read counter cannot hide a frozen write counter");
        Check(ProvesLiveness(stats, written, default, false, true), "Write counter advanced");
        Check(!ProvesLiveness(smart, written, old, false, true), "Source changed during session");
        var clean = new L2LedgerProbe { Status = L2LedgerStatus.Clean, IndexVersion = 5 };
        Check(CanRefreshOnDemand(clean, Evaluate(clean.Status, offline, changed)), "External changes refresh automatically");
        Check(CanRefreshOnDemand(clean, Evaluate(clean.Status, online, match)), "Online source refreshes automatically");
        Check(!CanRefreshOnDemand(clean, Evaluate(clean.Status, offline, match)), "Trusted cache stays hot");
        foreach (var status in new[] { L2LedgerStatus.Dirty, L2LedgerStatus.Recovered, L2LedgerStatus.Corrupt,
                                       L2LedgerStatus.Incompatible, L2LedgerStatus.Stale })
            Check(!CanRefreshOnDemand(new L2LedgerProbe { Status = status, IndexVersion = 5 },
                Evaluate(status, offline, L2CounterEvidence.Unknown)), $"No automatic refresh for {status}");
    }

    private static void CheckPersistence(string dir, SmartCounterSnapshot smart, SmartCounterSnapshot stats)
    {
        var source = L2SourceState.FromCounters(stats, true);
        var header = new L2IndexHeader
        {
            State = L2LedgerState.Clean, BlockSize = 4096, SlotCount = 256, Generation = 1,
            DeviceIdentity = 42, ContainerId = 17, Source = source, LogVersion = L2LedgerFormat.LogVersion
        };
        byte[] bytes = header.ToBytes();
        Check(bytes.Length == 128 && L2IndexHeader.TryRead(bytes, out var copy) && copy.Version == 5 &&
              copy.Source.Equals(source), "v5 header round-trip");
        bytes[76] ^= 0x08;
        Check(!L2IndexHeader.TryRead(bytes, out _), "Damaged source flag invalidates the header");

        // 模拟上次检查点用 F1，本次正常停止只追加同值的设备统计基线。
        header.Source = L2SourceState.FromCounters(smart, true);
        var container = new byte[header.BlockSize];
        new L2ContainerHeader
        {
            BlockSize = header.BlockSize, SlotCount = header.SlotCount,
            ContainerId = header.ContainerId, DeviceIdentity = header.DeviceIdentity
        }.Write(container);
        File.WriteAllBytes(Path.Combine(dir, "cache.dat"), container);
        using (var writer = new BinaryWriter(File.Create(Path.Combine(dir, "index.bin"))))
        {
            writer.Write(header.ToBytes());
            writer.Write(L2LedgerFormat.Hash(Array.Empty<byte>(), 0, 0));
        }
        var expected = new L2LogHeader
        {
            BlockSize = header.BlockSize, SlotCount = header.SlotCount, Generation = header.Generation,
            ContainerId = header.ContainerId, DeviceIdentity = header.DeviceIdentity
        };
        string path = Path.Combine(dir, L2LedgerFormat.LogFileName);
        Check(L2LedgerLog.ResetLogFile(path, expected, out var error), $"Create log: {error}");
        Check(L2LedgerLog.TryOpenAppend(path, expected, out var log, out error), $"Open log: {error}");
        using (log)
        {
            Check(log!.AppendControl(L2LogFrameKind.SessionStart) &&
                  log.AppendControl(L2LogFrameKind.DataBarrier) &&
                  log.AppendControl(L2LogFrameKind.CleanCommit, source) && log.Flush(true), "Commit log");
        }
        Check(L2LedgerLog.TryReadFile(path, out _, out var frames, out _, out error) &&
              frames[^1].Kind == L2LogFrameKind.CleanCommit && frames[^1].Source.Equals(source),
            $"Engine log replay: {error}");
        Check(SsdCacheService.TryReadLedgerStatusAt(dir, out var probe) &&
              probe.Status == L2LedgerStatus.Clean && probe.Source.Equals(source),
            "Preflight uses the last CleanCommit over stale F1 checkpoint");
        Check(Evaluate(probe.Status, new BlockSourceInfo(), CompareCounters(probe.Source, stats)).Trusted,
            "Clean offline restart with matching Device Statistics");
        Check(!Evaluate(probe.Status, new BlockSourceInfo(), CompareCounters(probe.Source, smart)).Trusted,
            "Restart with an equal F1 value must not reuse the Device Statistics baseline");
    }
}
