// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// FlyDisk is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with FlyDisk.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FlyDisk.Engine.HandleScan;
using FlyDisk.Localization;
using Microsoft.Win32.SafeHandles;

namespace FlyDisk.Engine
{
    /// <summary>FD-049：卷查询必须区分「确认没有卷」「找到卷」「查询失败」，失败不能退化成确认无卷。</summary>
    internal enum VolumeQueryStatus
    {
        ConfirmedNone = 0,
        Found = 1,
        Failed = 2,
    }

    /// <summary>FD-049：一次完整卷查询的结果。Error/Trace 用于拒绝停止时留下可定位的原因。</summary>
    internal sealed class VolumeQueryResult
    {
        public VolumeQueryResult(VolumeQueryStatus status, IReadOnlyList<VolumeOccupancy.VolumeRef>? volumes,
            string? error, string? trace)
        {
            Status = status;
            Volumes = volumes ?? Array.Empty<VolumeOccupancy.VolumeRef>();
            Error = error ?? string.Empty;
            Trace = trace ?? string.Empty;
        }

        public VolumeQueryStatus Status { get; }
        public IReadOnlyList<VolumeOccupancy.VolumeRef> Volumes { get; }
        public string Error { get; }
        public string Trace { get; }
    }

    /// <summary>
    /// 「占用查询」的引擎入口：**盘号 → 该盘各卷的设备路径前缀 → 全系统句柄扫描**。
    ///
    /// 为什么不用盘符 / 挂载点：卷可能没有盘符，甚至没有挂载点；而句柄名里始终是
    /// `\Device\HarddiskVolumeN\…`，按它匹配既完整又与盘符无关。
    /// </summary>
    internal static class VolumeOccupancy
    {
        private const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;

        /// <summary>仅测试注入：整体替换卷查询结果（null = 使用真实系统调用）。</summary>
        internal static Func<int, VolumeQueryResult>? QueryHook;

        /// <summary>
        /// 一次扫描的完整入口。取消粒度：每 256 个句柄 / 每个进程。
        /// <paramref name="includeSelf"/> = true 时连本进程的句柄一起算（停止失败诊断用）。
        /// </summary>
        public static OccupancyScanResult Scan(int diskNumber, Action<int, int>? onProgress, CancellationToken ct,
            bool includeSelf = false)
        {
            VolumeQueryResult query = QueryVolumes(diskNumber);
            if (query.Status != VolumeQueryStatus.Found)
            {
                // 定位失败时把中间事实一并落盘并显示：枚举到几个卷、每个卷打开/IOCTL/反查的结果。
                // 这句诊断只在定位失败时出现，正常路径看不到。
                LogService.DebugFile($"占用查询：定位磁盘 {diskNumber} 的卷失败。{Environment.NewLine}{query.Trace}");

                return new OccupancyScanResult
                {
                    Error = (query.Error.Length > 0 ? query.Error : Locale.T("occupy.err.noVolume"))
                            + Environment.NewLine + Environment.NewLine + query.Trace,
                };
            }

            IReadOnlyList<VolumeRef> volumes = query.Volumes;
            var prefixes = new List<string>(volumes.Count + 1);
            var displayRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (VolumeRef volume in volumes)
            {
                prefixes.Add(volume.DevicePrefix);
                displayRoots[volume.DevicePrefix] = volume.DisplayRoot;
            }

            // 裸盘句柄：\\.\PhysicalDriveN 在对象管理器里的名字是 \Device\HarddiskN\DRN。
            // 任务管理器性能页、磁盘检测/备份工具常常直接开它；它不挂在任何卷前缀下，
            // 只按卷前缀扫就会漏掉（2026-12-04 任务管理器实测）。
            string rawDiskPrefix = @"\Device\Harddisk" + diskNumber + @"\";
            prefixes.Add(rawDiskPrefix);
            displayRoots[rawDiskPrefix] = @"\\.\PhysicalDrive" + diskNumber + @"\";

            return HandleInfoRetriever.FindOccupants(prefixes, displayRoots, onProgress, ct, includeSelf);
        }

        /// <summary>一个卷：卷路径（`\\?\Volume{GUID}\`）+ 句柄里出现的前缀 + 给人看的根路径</summary>
        internal readonly record struct VolumeRef(string VolumePath, string DevicePrefix, string DisplayRoot);

        /// <summary>
        /// FD-049：查询盘上的卷。只有完整成功且确无卷时才返回 ConfirmedNone；
        /// 枚举、打开、IOCTL、QueryDosDevice 任何一步失败都返回 Failed 并带原因。
        /// </summary>
        internal static VolumeQueryResult QueryVolumes(int diskNumber)
        {
            try
            {
                Func<int, VolumeQueryResult>? hook = QueryHook;
                VolumeQueryResult? result = hook != null ? hook(diskNumber) : QueryVolumesCore(diskNumber);
                if (result == null)
                    return new VolumeQueryResult(VolumeQueryStatus.Failed, null,
                        "卷查询返回空结果", "卷查询返回空结果");
                if (!Enum.IsDefined(result.Status))
                    return new VolumeQueryResult(VolumeQueryStatus.Failed, null,
                        Locale.T("occupy.err.inconsistentResult", "unknown status " + (int)result.Status), result.Trace);
                if (result.Status == VolumeQueryStatus.Found && result.Volumes.Count == 0)
                    return new VolumeQueryResult(VolumeQueryStatus.Failed, null,
                        Locale.T("occupy.err.inconsistentResult", "Found / 0 个卷"), result.Trace);
                if (result.Status == VolumeQueryStatus.ConfirmedNone && result.Volumes.Count != 0)
                    return new VolumeQueryResult(VolumeQueryStatus.Failed, null,
                        Locale.T("occupy.err.inconsistentResult", "ConfirmedNone / 非空卷列表"), result.Trace);
                return result;
            }
            catch (Exception ex)
            {
                // 查询路径无论抛出什么都不能退化成「没有卷」；把异常原因保留给停止拒绝文案与诊断日志。
                return new VolumeQueryResult(VolumeQueryStatus.Failed, null,
                    Locale.T("stop.fail.volumeLockPrepare", ex.Message), ex.ToString());
            }
        }

        private enum VolumeMembership { NoMatch, Match, Failed }

        private static VolumeQueryResult QueryVolumesCore(int diskNumber)
        {
            var prefixes = new List<VolumeRef>();
            var notes = new List<string>();
            var volumeName = new StringBuilder(260);
            string? failure = null;
            string error;

            using SafeFindVolumeHandle find = FindFirstVolumeW(volumeName, volumeName.Capacity);
            if (find.IsInvalid)
            {
                int firstError = Marshal.GetLastWin32Error();
                error = Locale.T("occupy.err.enumerateVolumes", firstError);
                string trace = "FindFirstVolume 失败，错误码 " + firstError;
                return new VolumeQueryResult(VolumeQueryStatus.Failed, null, error, trace);
            }

            notes.Add($"目标盘号：{diskNumber}");
            try
            {
                while (true)
                {
                    string volumePath = volumeName.ToString();
                    volumeName.Clear();

                    // 1) 这个卷里有没有落在目标盘上的 extent；查询失败与「不属于目标盘」必须分开。
                    VolumeMembership membership = ClassifyVolume(volumePath, diskNumber, notes, out string? memberError);
                    if (membership == VolumeMembership.Failed)
                    {
                        failure = memberError ?? Locale.T("occupy.err.volumeExtentUnavailable", volumePath);
                        break;
                    }

                    if (membership == VolumeMembership.Match)
                    {
                        // 2) \\?\Volume{GUID}\ → Volume{GUID} → \Device\HarddiskVolumeN
                        string dosName = volumePath.TrimEnd('\\');
                        if (dosName.StartsWith(@"\\?\", StringComparison.Ordinal)) dosName = dosName.Substring(4);

                        var target = new StringBuilder(260);
                        uint rc = QueryDosDeviceW(dosName, target, (uint)target.Capacity);
                        if (rc == 0)
                        {
                            int deviceError = Marshal.GetLastWin32Error();
                            failure = Locale.T("occupy.err.queryDevice", volumePath, deviceError);
                            notes.Add($"  {volumePath}：{failure}");
                            break;
                        }

                        string device = target.ToString();
                        if (device.Length == 0)
                        {
                            failure = Locale.T("occupy.err.emptyDevice", volumePath);
                            notes.Add($"  {volumePath}：{failure}");
                            break;
                        }

                        notes.Add($"  命中：{volumePath} → {device}");
                        prefixes.Add(new VolumeRef(volumePath, device.TrimEnd('\\') + "\\", GetDisplayRoot(volumePath)));
                    }

                    Marshal.SetLastPInvokeError(0);
                    if (!FindNextVolumeW(find, volumeName, volumeName.Capacity))
                    {
                        int nextError = Marshal.GetLastWin32Error();
                        if (nextError != ERROR_NO_MORE_FILES)
                        {
                            failure = Locale.T("occupy.err.enumerateVolumes", nextError);
                            notes.Add($"FindNextVolume 失败，错误码 {nextError}");
                        }
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                // 先保留已经确认的命中路径，不能因为遍历中途异常把「尚未检查完」当成「确认无卷」。
                return new VolumeQueryResult(VolumeQueryStatus.Failed, prefixes,
                    Locale.T("stop.fail.volumeLockPrepare", ex.Message), string.Join(Environment.NewLine, notes) + Environment.NewLine + ex);
            }

            if (notes.Count > 60)
            {
                // 保留最近的记录（失败原因通常在末尾），不要截掉真正导致拒绝的那一条。
                var kept = new List<string> { "…（较早的卷记录省略）" };
                kept.AddRange(notes.GetRange(notes.Count - 60, 60));
                notes = kept;
            }
            string traceText = string.Join(Environment.NewLine, notes);
            if (failure != null)
                return new VolumeQueryResult(VolumeQueryStatus.Failed, prefixes, failure, traceText);
            if (prefixes.Count == 0)
                return new VolumeQueryResult(VolumeQueryStatus.ConfirmedNone, prefixes, string.Empty, traceText);
            return new VolumeQueryResult(VolumeQueryStatus.Found, prefixes, string.Empty, traceText);
        }

        private static VolumeMembership ClassifyVolume(string volumePath, int diskNumber, List<string> notes,
            out string? failure)
        {
            failure = null;
            using SafeFileHandle volume = OpenVolume(volumePath, out int openError);
            if (volume.IsInvalid)
            {
                failure = Locale.T("occupy.err.openVolume", volumePath, openError);
                notes.Add($"{volumePath}：打开卷失败，错误码 {openError}");
                return VolumeMembership.Failed;
            }

            // FD-084：extent 数不设 8 个的假上限。首次给 8 个余量；ERROR_MORE_DATA 时按头中的
            // NumberOfDiskExtents 只重试一次，并用头里声明的数量校验真正返回的字节数。
            VolumeExtentIoctl ioctl = buffer =>
            {
                bool ok = DeviceIoControl(volume, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS,
                    IntPtr.Zero, 0, buffer, buffer.Length, out int returned, IntPtr.Zero);
                return (ok, returned, ok ? 0 : Marshal.GetLastWin32Error());
            };
            uint[]? found = ReadVolumeDiskNumbers(ioctl, volumePath, notes, out failure);
            if (found == null) return VolumeMembership.Failed;
            bool matches = Array.IndexOf(found, (uint)diskNumber) >= 0;
            notes.Add($"{volumePath}：" + (matches ? $"命中目标盘 {diskNumber}" : $"不属于目标盘 {diskNumber}"));
            return matches ? VolumeMembership.Match : VolumeMembership.NoMatch;
        }

        internal delegate (bool Ok, int Returned, int Error) VolumeExtentIoctl(byte[] buffer);

        internal const int VolumeExtentHeaderBytes = 8;
        internal const int VolumeExtentEntryBytes = 24;
        internal const int MaxVolumeExtents = 4096;
        private const int ERROR_MORE_DATA = 234;

        /// <summary>
        /// FD-084：读取一个卷的全部磁盘 extent 盘号。首次缓冲 8 个 extent；若 IOCTL 返回
        /// ERROR_MORE_DATA，按返回头声明的 NumberOfDiskExtents 重新分配并只重试一次（上限 4096）。
        /// 任何截断、越界、非法计数都返回 null + failure，不能把未知卷当成不属于目标盘。
        /// </summary>
        internal static uint[]? ReadVolumeDiskNumbers(VolumeExtentIoctl ioctl, string volumePath,
            List<string> notes, out string? failure)
        {
            failure = null;
            byte[] buffer = new byte[VolumeExtentHeaderBytes + VolumeExtentEntryBytes * 8];
            (bool Ok, int Returned, int Error) call = ioctl(buffer);
            // ERROR_MORE_DATA 时 lpBytesReturned 不保证包含头（有的实现返回 0）；失败时也读输出头，
            // 若驱动连头都没写则 NumberOfDiskExtents 为 0，下面的边界检查会有界失败，不会误读。
            if (!call.Ok && call.Error == ERROR_MORE_DATA)
            {
                uint declared = BitConverter.ToUInt32(buffer, 0);
                long need = VolumeExtentHeaderBytes + (long)declared * VolumeExtentEntryBytes;
                if (declared > 0 && declared <= MaxVolumeExtents && need > buffer.Length && need <= int.MaxValue)
                {
                    buffer = new byte[(int)need];
                    call = ioctl(buffer);
                }
                else
                {
                    notes.Add($"{volumePath}：ERROR_MORE_DATA 声明的 extent 数 {declared} 无法安全扩展（上限 {MaxVolumeExtents}）");
                }
            }
            if (!call.Ok)
            {
                failure = Locale.T("occupy.err.volumeExtent", volumePath, call.Error);
                notes.Add($"{volumePath}：IOCTL 失败，错误码 {call.Error}");
                return null;
            }
            if (call.Returned < VolumeExtentHeaderBytes || call.Returned > buffer.Length)
            {
                failure = Locale.T("occupy.err.volumeExtentTruncated", volumePath, 0, call.Returned);
                notes.Add($"{volumePath}：IOCTL 返回长度 {call.Returned}，不合法的头长度");
                return null;
            }
            uint count = BitConverter.ToUInt32(buffer, 0);
            long required = VolumeExtentHeaderBytes + (long)count * VolumeExtentEntryBytes;
            if (required > call.Returned || required > buffer.Length)
            {
                // 声明的 extent 数超出实际返回的字节数：若就此 break，后面的盘号会被漏读，
                // 于是「目标盘上的卷」可能被误判为「不属于目标盘」。这是查询失败，不是 NoMatch。
                failure = Locale.T("occupy.err.volumeExtentTruncated", volumePath, count, call.Returned);
                notes.Add($"{volumePath}：IOCTL 声明 {count} 个 extent，但只返回 {call.Returned} 字节（截断）");
                return null;
            }
            var found = new uint[count];
            for (int i = 0; i < found.Length; i++)
            {
                // DISK_EXTENT 的字段顺序是 **DiskNumber 在最前**，之后才是 StartingOffset / ExtentLength：
                //   ULONG DiskNumber (0) | 4 字节对齐填充 | LARGE_INTEGER StartingOffset (8) | LARGE_INTEGER ExtentLength (16)
                // 每个 extent 占 24 字节。
                int offset = VolumeExtentHeaderBytes + i * VolumeExtentEntryBytes;
                found[i] = BitConverter.ToUInt32(buffer, offset);
            }
            notes.Add($"{volumePath}：IOCTL 返回 {call.Returned} 字节，extent 数 {count}，盘号 [{string.Join(",", found)}]");
            return found;
        }

        /// <summary>
        /// 卷 → 给人看的根路径（`E:\`）。没有挂载点时退回卷 GUID 路径 `\\?\Volume{…}\`,
        /// 这样结果里仍然能看出"打开的是哪个卷"。
        /// </summary>
        private static string GetDisplayRoot(string volumePath)
        {
            var buffer = new char[512];
            if (GetVolumePathNamesForVolumeNameW(volumePath, buffer, (uint)buffer.Length, out uint length) && length > 0)
            {
                int end = Array.IndexOf(buffer, '\0');
                if (end > 0) return new string(buffer, 0, end);
            }
            return volumePath;
        }

        /// <summary>
        /// 打开卷句柄（只需要"能发 IOCTL"，所以访问权限给 0）。
        ///
        /// **必须去掉 `FindFirstVolume` 返回名字的尾反斜杠**：在 `\\?\` 前缀下，带尾反斜杠的
        /// `\\?\Volume{GUID}\` 会返回 `ERROR_PATH_NOT_FOUND (3)`，去掉后可正常打开。
        /// </summary>
        private static SafeFileHandle OpenVolume(string volumePath, out int error)
        {
            SafeFileHandle handle = CreateFileW(volumePath.TrimEnd('\\'), 0,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, IntPtr.Zero,
                OPEN_EXISTING, 0, IntPtr.Zero);
            error = Marshal.GetLastWin32Error();
            return handle;
        }

        #region Win32

        private const uint FILE_SHARE_READ = 0x1;
        private const uint FILE_SHARE_WRITE = 0x2;
        private const uint FILE_SHARE_DELETE = 0x4;
        private const uint OPEN_EXISTING = 3;
        private const int ERROR_NO_MORE_FILES = 18;

        private sealed class SafeFindVolumeHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public SafeFindVolumeHandle() : base(true) { }
            protected override bool ReleaseHandle() => FindVolumeClose(handle);
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeFindVolumeHandle FindFirstVolumeW(StringBuilder lpszVolumeName, int cchBufferLength);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextVolumeW(SafeFindVolumeHandle hFindVolume,
            StringBuilder lpszVolumeName, int cchBufferLength);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindVolumeClose(IntPtr hFindVolume);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess,
            uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition,
            uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode,
            IntPtr lpInBuffer, int nInBufferSize, byte[] lpOutBuffer, int nOutBufferSize,
            out int lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint QueryDosDeviceW(string lpDeviceName, StringBuilder lpTargetPath, uint ucchMax);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumePathNamesForVolumeNameW(string lpszVolumeName,
            [Out] char[] lpszVolumePathNames, uint cchBufferLength, out uint lpcchReturnLength);

        #endregion
    }
}
