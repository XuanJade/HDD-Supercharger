using System;

namespace FlyDisk.Engine
{
    /// <summary>
    /// FD-015：把 RAM 写回脏上限与停止 drain 预算（DrainTimeoutMs）绑定，按假定的 HDD 随机写 IOPS 反推；
    /// 同时保留内存硬上限与最小可工作下限。预算只是保守估算，不承诺硬盘 SLA。
    /// </summary>
    internal static class WriteBackDrainBudget
    {
        internal const int DefaultIops = 180;
        internal const double SafetyFactor = 0.75;
        internal const long MinimumWorkableBytes = 24L * 1024 * 1024;
        internal const long MaxMemoryDirtyBytes = 2L * 1024 * 1024 * 1024;
        internal const long FallbackMemoryBytes = 512L * 1024 * 1024;

        internal static int NormalizeIops(int iops) => iops <= 0 ? DefaultIops : Math.Clamp(iops, 16, 4096);

        internal static long MemoryCapBytes(bool memoryKnown, ulong totalPhysicalBytes)
        {
            long cap = FallbackMemoryBytes;
            if (memoryKnown && totalPhysicalBytes > 0)
            {
                ulong eighth = totalPhysicalBytes / 8;
                cap = eighth > (ulong)MaxMemoryDirtyBytes ? MaxMemoryDirtyBytes : (long)eighth;
            }
            return cap;
        }

        internal static long ComputeCapBytes(int blockSize, int drainTimeoutMs, int iops,
            bool memoryKnown, ulong totalPhysicalBytes)
        {
            if (blockSize <= 0) throw new ArgumentOutOfRangeException(nameof(blockSize));
            int effectiveIops = NormalizeIops(iops);
            int timeout = Math.Max(100, drainTimeoutMs);
            long budgetBlocks = Math.Max(1L, (long)Math.Floor(timeout / 1000.0 * effectiveIops * SafetyFactor));
            long budgetBytes;
            try { budgetBytes = checked(budgetBlocks * (long)blockSize); }
            catch (OverflowException) { budgetBytes = long.MaxValue; }
            long minimumBytes = Math.Max((long)blockSize * 64L, MinimumWorkableBytes);
            long cap = Math.Min(MemoryCapBytes(memoryKnown, totalPhysicalBytes), Math.Max(minimumBytes, budgetBytes));
            return Math.Max(blockSize, cap);
        }

        /// <summary>按有效随机吞吐（IOPS × 安全系数）估算排空当前待写回块所需秒数。</summary>
        internal static double EstimateDrainSeconds(int pendingBlocks, int iops)
        {
            if (pendingBlocks <= 0) return 0;
            return pendingBlocks / (NormalizeIops(iops) * SafetyFactor);
        }

        internal static bool IsOverDrainBudget(int pendingBlocks, int drainTimeoutMs, int iops)
            => EstimateDrainSeconds(pendingBlocks, iops) * 1000.0 > Math.Max(100, drainTimeoutMs);
    }
}