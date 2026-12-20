using System.Collections.ObjectModel;
using System.Linq;

namespace FlyDisk.Engine
{
    /// <summary>
    /// FD-045/046/047：克隆盘发现代次的显式状态。
    /// 会话登出成功后必须立刻离开 Confirmed（旧盘号已经不代表那块盘）；
    /// Checking / Failed 没有被确认的盘号，停止安全门不得把它们当作「没有克隆卷」放行。
    /// </summary>
    internal enum CloneDiskDiscoveryState
    {
        NoLogin = 0,       // 本次启动后从未登录过：没有本程序的克隆盘可锁
        Checking = 1,      // 登录已发生，发现 / 自动联机 / 身份检查尚未完成
        Confirmed = 2,     // 检查通过，Disks 是本代唯一的可信盘号与身份
        Failed = 3,        // 检查失败；原因见 FailureReason，禁止走 K 停止门
        LoggedOut = 4      // 本程序的会话已登出：旧盘号作废；可重试停止，重登重新 Checking
    }

    internal enum CloneDiskStopAction
    {
        SkipVolumes = 0,          // NoLogin / LoggedOut：没有本程序的在线克隆卷可锁
        UseConfirmedDisks = 1,    // 只能用本代 Confirmed 的盘号
        WaitForCheck = 2,         // 未知：有界等待检查完成，仍未知则拒绝
        Reject = 3,               // 检查失败：拒绝且不登出
    }

    /// <summary>确认时采集的不可变身份证据。停止锁卷前重新 Probe 并比较，盘号被别的盘复用就拒绝。</summary>
    internal readonly record struct CloneDiskEvidence(
        int DiskNumber, long SizeBytes, int BytesPerSector,
        string VendorId, string ProductId, string ProductRevision, string SerialNumber)
    {
        public static CloneDiskEvidence From(PhysicalDiskInfo disk) => new(
            disk.DiskNumber, disk.SizeBytes, disk.BytesPerSector,
            disk.VendorId ?? string.Empty, disk.ProductId ?? string.Empty,
            disk.ProductRevision ?? string.Empty, disk.SerialNumber ?? string.Empty);

        public bool Matches(PhysicalDiskInfo disk) =>
            DiskNumber == disk.DiskNumber && SizeBytes == disk.SizeBytes &&
            BytesPerSector == disk.BytesPerSector &&
            string.Equals(VendorId, disk.VendorId ?? string.Empty, StringComparison.Ordinal) &&
            string.Equals(ProductId, disk.ProductId ?? string.Empty, StringComparison.Ordinal) &&
            string.Equals(ProductRevision, disk.ProductRevision ?? string.Empty, StringComparison.Ordinal) &&
            string.Equals(SerialNumber, disk.SerialNumber ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>某一代的只读视图：状态和盘号 / 身份数组永远成对取自同一把锁下。</summary>
    internal sealed class CloneDiskDiscoverySnapshot
    {
        private readonly CloneDiskEvidence[] _disks;

        internal CloneDiskDiscoverySnapshot(long generation, CloneDiskDiscoveryState state,
            CloneDiskEvidence[] disks, string? failureReason)
        {
            Generation = generation;
            State = state;
            _disks = disks;
            FailureReason = failureReason;
        }

        public long Generation { get; }
        public CloneDiskDiscoveryState State { get; }
        public string? FailureReason { get; }

        /// <summary>每次都给新数组，调用方无法改坏状态对象中的证据。</summary>
        public int[] DiskNumbers => _disks.Length == 0 ? Array.Empty<int>() : _disks.Select(d => d.DiskNumber).ToArray();
        public IReadOnlyList<CloneDiskEvidence> Disks => Array.AsReadOnly(_disks);

        public CloneDiskStopAction StopAction => State switch
        {
            CloneDiskDiscoveryState.NoLogin => CloneDiskStopAction.SkipVolumes,
            CloneDiskDiscoveryState.LoggedOut => CloneDiskStopAction.SkipVolumes,
            CloneDiskDiscoveryState.Confirmed => CloneDiskStopAction.UseConfirmedDisks,
            CloneDiskDiscoveryState.Checking => CloneDiskStopAction.WaitForCheck,
            _ => CloneDiskStopAction.Reject,
        };
    }

    /// <summary>
    /// 克隆盘发现 / 停止门共用的同步点。锁内只做内存状态迁移，绝不持锁做 Probe / IOCTL。
    /// 每迁移一次代次 +1；迟到的检查只能凭自己的 token 发布，旧 token 永远不能再改当前代。
    /// </summary>
    internal sealed class CloneDiskDiscoveryGate
    {
        private readonly object _sync = new();
        private long _generation;
        private CloneDiskDiscoveryState _state = CloneDiskDiscoveryState.NoLogin;
        private CloneDiskEvidence[] _disks = Array.Empty<CloneDiskEvidence>();
        private string? _failureReason;

        public CloneDiskDiscoverySnapshot Snapshot()
        {
            lock (_sync) return SnapshotLocked();
        }

        private CloneDiskDiscoverySnapshot SnapshotLocked() =>
            new(_generation, _state, _disks, _failureReason);

        /// <summary>开始一代检查；正在 Checking 时不重开（重复登录回调不能替换进行中的 token）。</summary>
        public bool TryBeginCheck(out long token)
        {
            lock (_sync)
            {
                token = _generation;
                if (_state == CloneDiskDiscoveryState.Checking) return false;
                _generation++;
                token = _generation;
                _state = CloneDiskDiscoveryState.Checking;
                _disks = Array.Empty<CloneDiskEvidence>();
                _failureReason = null;
                Monitor.PulseAll(_sync);
                return true;
            }
        }

        public bool IsChecking(long token)
        {
            lock (_sync) return token == _generation && _state == CloneDiskDiscoveryState.Checking;
        }

        /// <summary>仅当前代的 Checking 可以确认，且必须是至少一块盘的完整身份证据。</summary>
        public bool Confirm(long token, IReadOnlyList<PhysicalDiskInfo> disks)
        {
            if (disks == null || disks.Count == 0) return false;
            var evidence = disks.Select(CloneDiskEvidence.From)
                .OrderBy(d => d.DiskNumber).ToArray();
            lock (_sync)
            {
                if (token != _generation || _state != CloneDiskDiscoveryState.Checking) return false;
                _disks = evidence;
                _state = CloneDiskDiscoveryState.Confirmed;
                _failureReason = null;
                Monitor.PulseAll(_sync);
                return true;
            }
        }

        /// <summary>记下失败原因并唤醒等待者；迟到 / 旧代的 token 返回 false，不能覆盖新代。</summary>
        public bool Fail(long token, string? reason)
        {
            lock (_sync)
            {
                if (token != _generation || _state != CloneDiskDiscoveryState.Checking) return false;
                _state = CloneDiskDiscoveryState.Failed;
                _disks = Array.Empty<CloneDiskEvidence>();
                _failureReason = reason ?? string.Empty;
                Monitor.PulseAll(_sync);
                return true;
            }
        }

        /// <summary>
        /// 登出成功 / 会话真正结束：立即作废本代快照。只从 Checking / Confirmed 迁移，
        /// 所以 StopCore 的 Reset 之后迟到的会话结束事件不会把状态误改成 LoggedOut。
        /// </summary>
        public bool MarkLoggedOut()
        {
            lock (_sync)
            {
                if (_state != CloneDiskDiscoveryState.Checking &&
                    _state != CloneDiskDiscoveryState.Confirmed) return false;
                _generation++;
                _state = CloneDiskDiscoveryState.LoggedOut;
                _disks = Array.Empty<CloneDiskEvidence>();
                _failureReason = null;
                Monitor.PulseAll(_sync);
                return true;
            }
        }

        public void Reset()
        {
            lock (_sync)
            {
                _generation++;
                _state = CloneDiskDiscoveryState.NoLogin;
                _disks = Array.Empty<CloneDiskEvidence>();
                _failureReason = null;
                Monitor.PulseAll(_sync);
            }
        }

        public bool IsCurrent(CloneDiskDiscoverySnapshot snapshot)
        {
            lock (_sync) return snapshot.Generation == _generation && snapshot.State == _state;
        }

        /// <summary>停止门有界等待：同代 Checking 转终态时立即被唤醒；超时原样返回 Checking。</summary>
        public CloneDiskDiscoverySnapshot WaitForResolution(long observedGeneration, int timeoutMs)
        {
            lock (_sync)
            {
                if (observedGeneration != _generation || _state != CloneDiskDiscoveryState.Checking)
                    return SnapshotLocked();
                long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
                while (observedGeneration == _generation && _state == CloneDiskDiscoveryState.Checking)
                {
                    int remain = (int)Math.Min(int.MaxValue, deadline - Environment.TickCount64);
                    if (remain <= 0) break;
                    Monitor.Wait(_sync, remain);
                }
                return SnapshotLocked();
            }
        }
    }
}
