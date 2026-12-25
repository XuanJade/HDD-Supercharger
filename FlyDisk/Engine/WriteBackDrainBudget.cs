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

        /// <summary>用户自定义 RAM 写回脏上限的 MiB 下限（自动值另按预算公式计算，不受此限制）。</summary>
        internal const int MinCustomDirtyLimitMiB = 24;
        /// <summary>用户自定义 RAM 写回脏上限的 MiB 上限；实际仍受内存硬上限 min(RAM/8, 2 GiB) 约束。</summary>
        internal const int MaxCustomDirtyLimitMiB = 2048;

        internal static int NormalizeIops(int iops) => iops <= 0 ? DefaultIops : Math.Clamp(iops, 16, 4096);

        /// <summary>规范化每盘配置中的自定义脏上限：0/负数=自动；正数夹到 [24, 2048] MiB。</summary>
        internal static int NormalizeDirtyLimitMiB(int requestedMiB)
            => requestedMiB <= 0 ? 0 : Math.Clamp(requestedMiB, MinCustomDirtyLimitMiB, MaxCustomDirtyLimitMiB);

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

        /// <summary>
        /// 计算实际脏上限。requestedDirtyLimitMiB=0 保留 FD-015 自动公式（逐字节不变）；
        /// &gt;0 时以用户显式请求为准，但仍夹在可工作下限与内存硬上限 min(RAM/8, 2 GiB) 之间。
        /// </summary>
        internal static long ComputeCapBytes(int blockSize, int drainTimeoutMs, int iops,
            bool memoryKnown, ulong totalPhysicalBytes, int requestedDirtyLimitMiB = 0)
        {
            if (blockSize <= 0) throw new ArgumentOutOfRangeException(nameof(blockSize));
            int effectiveIops = NormalizeIops(iops);
            int timeout = Math.Max(100, drainTimeoutMs);
            long budgetBlocks = Math.Max(1L, (long)Math.Floor(timeout / 1000.0 * effectiveIops * SafetyFactor));
            long budgetBytes;
            try { budgetBytes = checked(budgetBlocks * (long)blockSize); }
            catch (OverflowException) { budgetBytes = long.MaxValue; }
            long minimumBytes = Math.Max((long)blockSize * 64L, MinimumWorkableBytes);
            long memoryCap = MemoryCapBytes(memoryKnown, totalPhysicalBytes);
            long autoCap = Math.Min(memoryCap, Math.Max(minimumBytes, budgetBytes));
            int requested = NormalizeDirtyLimitMiB(requestedDirtyLimitMiB);
            if (requested <= 0) return Math.Max(blockSize, autoCap);

            long requestedBytes = Math.Max(minimumBytes, (long)requested * 1024L * 1024L);
            long customCap = Math.Min(memoryCap, requestedBytes);
            return Math.Max(blockSize, customCap);
        }

        /// <summary>与 CachedPhysicalDisk.ResolveDirtyCap 同源的本机计算（UI 估算也调用这里，避免两套口径）。</summary>
        internal static long ComputeCapForThisMachine(int blockSize, int drainTimeoutMs, int iops, int requestedDirtyLimitMiB = 0)
        {
            ReadMachineMemory(out bool memoryKnown, out ulong totalPhysicalBytes);
            return ComputeCapBytes(blockSize, drainTimeoutMs, iops, memoryKnown, totalPhysicalBytes, requestedDirtyLimitMiB);
        }

        internal static long HardCapForThisMachine()
        {
            ReadMachineMemory(out bool memoryKnown, out ulong totalPhysicalBytes);
            return MemoryCapBytes(memoryKnown, totalPhysicalBytes);
        }

        private static void ReadMachineMemory(out bool memoryKnown, out ulong totalPhysicalBytes)
        {
            memoryKnown = false;
            totalPhysicalBytes = 0;
            if (SystemMemory.TryRead(out MemoryStatus memory) && memory.TotalPhysicalBytes > 0)
            {
                memoryKnown = true;
                totalPhysicalBytes = memory.TotalPhysicalBytes;
            }
        }

        /// <summary>按有效随机吞吐（IOPS × 安全系数）估算排空指定字节脏数据所需秒数（UI 提醒用；不是 SLA）。</summary>
        internal static double EstimateDrainSecondsForBytes(long bytes, int blockSize, int iops)
        {
            if (bytes <= 0 || blockSize <= 0) return 0;
            double blocks = bytes / (double)blockSize;
            return blocks / (NormalizeIops(iops) * SafetyFactor);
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