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
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FlyDisk.Engine
{
    /// <summary>
    /// 一次源盘计数快照。SMART F1 与 ATA 设备统计页的计量单位可能不同，不能跨来源比较。
    /// </summary>
    public readonly struct SmartCounterSnapshot
    {
        public bool Valid { get; init; }
        public bool FromDeviceStatistics { get; init; }
        public string CounterName => FromDeviceStatistics ? "ATA Device Statistics" : "SMART F1";
        public ulong Written { get; init; }
        public ulong Read { get; init; }
        public int PowerCycles { get; init; }
    }

    /// <summary>
    /// 读源盘的累计写入计数。优先保留 SMART F1，缺失时尝试 ATA Device Statistics。
    ///
    /// 依次尝试：ATA PASS-THROUGH（直连 SATA）→ SCSI ATA PASS-THROUGH(16) → SCSI ATA PASS-THROUGH(12)
    /// （部分 USB 桥只认 12 字节）。48 位的 READ LOG EXT 仅走 ATA 和 SAT16。
    ///
    /// 已知边界（见 docs/L2可信判据改造_SMART写入计数与账本v4.md）：
    /// - 不是所有 USB 桥都转发 SMART；某些盘不实现 0xF1；
    /// - 桥返回静态表时"没变"会是假阴性，所以调用方还必须做**活性证明**；
    /// - 单条命令 3 秒超时，避免个别桥把启动 / 停止流程拖住。
    /// </summary>
    public static class SmartCounterReader
    {
        private const uint IOCTL_ATA_PASS_THROUGH = 0x0004D02C;
        private const uint IOCTL_SCSI_PASS_THROUGH_DIRECT = 0x0004D014;

        private const int SmartDataBytes = 512;
        private const int SenseBytes = 32;
        private const int TimeoutSeconds = 3;

        private const byte AtaCommandSmart = 0xB0;
        private const byte SmartFeaturesReadData = 0xD0;
        private const byte SmartSectorCount = 0x01;
        private const byte SmartLbaLow = 0x01;
        private const byte SmartLbaMid = 0x4F;
        private const byte SmartLbaHigh = 0xC2;
        private const byte SmartDevice = 0xA0;
        private const byte SmartCdbFlags = 0x0E;
        private const byte ReadLogExt = 0x2F;
        private const byte DeviceStatisticsLog = 0x04;
        private const byte GeneralStatisticsPage = 0x01;

        private const byte AttrTotalLbaWritten = 0xF1;
        private const byte AttrTotalLbaRead = 0xF2;
        private const byte AttrPowerCycle = 0x0C;

        /// <summary>读一次；失败返回 <c>Valid=false</c>（绝大多数情况下是桥 / 盘不支持，不是错误）</summary>
        /// <param name="context">诊断日志里的来源标签（例如 <c>disk 2</c>）；为空时只写 <c>Smart</c></param>
        public static bool TryRead(SafeFileHandle handle, out SmartCounterSnapshot snapshot, string context = "")
        {
            snapshot = default;
            string tag = string.IsNullOrWhiteSpace(context) ? "Smart" : $"Smart[{context}]";

            if (handle == null || handle.IsInvalid || handle.IsClosed)
            {
                LogService.DebugFile($"{tag} handle invalid");
                return false;
            }

            byte[] data = new byte[SmartDataBytes];

            // 某个 IOCTL 成功不代表 ATA 命令成功（盘可能返回 ABRT）；数据也未必带 0xF1。
            // 所以每一级都要"命令成功 + 解析出属性"双通过，否则继续下一级。
            bool ok = TryAtaPassThrough(handle, data, out string ataDetail);
            LogService.DebugFile($"{tag} ATA: {ataDetail}");
            if (ok && TryParse(data, out snapshot))
            {
                LogParsed(tag, "ATA", snapshot);
                return true;
            }
            if (ok) LogService.DebugFile($"{tag} ATA: command ok but no usable 0xF1");
            Array.Clear(data, 0, data.Length);

            ok = TryScsiAtaPassThrough(handle, data, cdb16: true, out string scsi16Detail);
            LogService.DebugFile($"{tag} SCSI16: {scsi16Detail}");
            if (ok && TryParse(data, out snapshot))
            {
                LogParsed(tag, "SCSI16", snapshot);
                return true;
            }
            if (ok) LogService.DebugFile($"{tag} SCSI16: command ok but no usable 0xF1");
            Array.Clear(data, 0, data.Length);

            ok = TryScsiAtaPassThrough(handle, data, cdb16: false, out string scsi12Detail);
            LogService.DebugFile($"{tag} SCSI12: {scsi12Detail}");
            if (ok && TryParse(data, out snapshot))
            {
                LogParsed(tag, "SCSI12", snapshot);
                return true;
            }
            if (ok) LogService.DebugFile($"{tag} SCSI12: command ok but no usable 0xF1");

            // 一些 SATA 盘（例如 WD4002FYYZ）不报告厂商属性 F1，但实现了标准的累计写入扇区统计。
            Array.Clear(data);
            ok = TryAtaPassThrough(handle, data, out ataDetail, deviceStatistics: true);
            LogService.DebugFile($"{tag} ATA READ LOG EXT 04/01: {ataDetail}");
            if (ok && TryParseDeviceStatistics(data, out snapshot))
            {
                LogParsed(tag, "ATA Device Statistics", snapshot);
                return true;
            }

            Array.Clear(data);
            ok = TryScsiAtaPassThrough(handle, data, cdb16: true, out scsi16Detail, deviceStatistics: true);
            LogService.DebugFile($"{tag} SCSI16 READ LOG EXT 04/01: {scsi16Detail}");
            if (ok && TryParseDeviceStatistics(data, out snapshot))
            {
                LogParsed(tag, "SAT16 Device Statistics", snapshot);
                return true;
            }

            snapshot = default;
            LogService.DebugFile($"{tag} all paths failed");
            return false;
        }

        /// <summary>
        /// 读**整页** SMART 数据（512 字节，ATA SMART READ DATA 的原始结构），供展示用
        /// （主页温度卡片、快捷工具里的 SMART 信息窗口）。展示只读取 SMART 属性页：
        /// ATA PASS-THROUGH → SCSI ATA PASS-THROUGH(16) → (12)；**失败返回 false，不抛异常、不重试**。
        ///
        /// 不为展示读取设备统计页，解析在 <see cref="SmartInfoReader"/> 里做。
        /// </summary>
        public static bool TryReadSmartPage(SafeFileHandle handle, out byte[] page, string context = "")
        {
            page = Array.Empty<byte>();
            if (handle == null || handle.IsInvalid || handle.IsClosed) return false;

            string tag = string.IsNullOrWhiteSpace(context) ? "SmartPage" : $"SmartPage[{context}]";
            byte[] data = new byte[SmartDataBytes];

            bool ok = TryAtaPassThrough(handle, data, out string ataDetail);
            if (ok && LooksLikeSmartPage(data))
            {
                LogService.DebugFile($"{tag} ATA: {ataDetail} (ok)");
                page = data;
                return true;
            }
            LogService.DebugFile($"{tag} ATA: {ataDetail}");
            Array.Clear(data, 0, data.Length);

            ok = TryScsiAtaPassThrough(handle, data, cdb16: true, out string scsi16Detail);
            if (ok && LooksLikeSmartPage(data))
            {
                LogService.DebugFile($"{tag} SCSI16: {scsi16Detail} (ok)");
                page = data;
                return true;
            }
            LogService.DebugFile($"{tag} SCSI16: {scsi16Detail}");
            Array.Clear(data, 0, data.Length);

            ok = TryScsiAtaPassThrough(handle, data, cdb16: false, out string scsi12Detail);
            if (ok && LooksLikeSmartPage(data))
            {
                LogService.DebugFile($"{tag} SCSI12: {scsi12Detail} (ok)");
                page = data;
                return true;
            }
            LogService.DebugFile($"{tag} SCSI12: {scsi12Detail}");
            return false;
        }

        /// <summary>
        /// 这一页是否真有 SMART 属性：标准布局是 2 字节版本 + 30 条 12 字节属性（到第 361 字节）。
        /// 桥/盘不支持时数据区通常全零，必须排除掉，否则会显示一张"没有属性"的空表。
        /// </summary>
        private static bool LooksLikeSmartPage(byte[] page)
        {
            if (page.Length < 362) return false;
            for (int i = 2; i < 362; i += 12)
            {
                if (page[i] != 0) return true;
            }
            return false;
        }

        private static void LogParsed(string tag, string method, SmartCounterSnapshot snapshot)
        {
            LogService.DebugFile(
                $"{tag} {method}: parsed Written={snapshot.Written} Read={snapshot.Read} PowerCycles={snapshot.PowerCycles}");
        }

        #region ATA PASS-THROUGH（直连 SATA）

        /// <summary>
        /// ATA_PASS_THROUGH_EX.CurrentTaskFile 的 8 个任务文件字节：Features/SectorCount/LBA_LOW/
        /// LBA_MID/LBA_HIGH/Device/Command/Reserved。SMART 命令的低字节寄存器顺序与 SCSI CDB 一致，
        /// 不能在 LBA_LOW 前漏掉 SectorCount=1，否则后面的 LBA_MID/HIGH 会整体错位。
        /// 本机 ATA IOCTL 被 Windows 拒绝，无法真机验这条直连路径；此构造供静态回归锁定布局。
        /// </summary>
        internal static byte[] BuildAtaTaskFile() => new[]
        {
            SmartFeaturesReadData, SmartSectorCount, SmartLbaLow, SmartLbaMid,
            SmartLbaHigh, SmartDevice, AtaCommandSmart, (byte)0x00
        };

        // 一个 512 B 扇区。页号 1 的高字节及其它扩展寄存器均为 0（PreviousTaskFile）。
        internal static byte[] BuildDeviceStatisticsTaskFile() =>
            [0, 1, DeviceStatisticsLog, GeneralStatisticsPage, 0, SmartDevice, ReadLogExt, 0];

        private static bool TryAtaPassThrough(SafeFileHandle handle, byte[] data, out string detail,
            bool deviceStatistics = false)
        {
            int structSize = Marshal.SizeOf(typeof(ATA_PASS_THROUGH_EX));
            int total = structSize + SmartDataBytes;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                buffer = Marshal.AllocHGlobal(total);
                for (int i = 0; i < total; i++) Marshal.WriteByte(buffer, i, 0);

                var request = new ATA_PASS_THROUGH_EX
                {
                    Length = (ushort)structSize,
                    AtaFlags = (ushort)(ATA_FLAGS_DRDY_REQUIRED | ATA_FLAGS_DATA_IN |
                        (deviceStatistics ? ATA_FLAGS_48BIT_COMMAND : 0)),
                    DataTransferLength = (uint)SmartDataBytes,
                    TimeOutValue = (uint)TimeoutSeconds,
                    DataBufferOffset = (IntPtr)structSize,
                    PreviousTaskFile = new byte[8],
                    CurrentTaskFile = deviceStatistics ? BuildDeviceStatisticsTaskFile() : BuildAtaTaskFile()
                };

                Marshal.StructureToPtr(request, buffer, false);
                if (!DeviceIoControl(handle, IOCTL_ATA_PASS_THROUGH, buffer, (uint)total,
                        buffer, (uint)total, out uint returned, IntPtr.Zero))
                {
                    detail = $"Win32={Marshal.GetLastWin32Error()}";
                    return false;
                }
                if (returned < (uint)total)
                {
                    detail = $"returned={returned} < {total}";
                    return false;
                }

                // IOCTL 成功 ≠ 命令成功：例如盘返回 ABRT 时，数据区是全零，直接解析会得到"没有 0xF1"。
                // 这里必须看返回的 CurrentTaskFile，失败就让调用方继续尝试 SCSI 路径。
                var after = Marshal.PtrToStructure<ATA_PASS_THROUGH_EX>(buffer);
                byte[] taskFile = after.CurrentTaskFile ?? Array.Empty<byte>();
                byte error = taskFile.Length > 0 ? taskFile[0] : (byte)0;
                byte status6 = taskFile.Length > 6 ? taskFile[6] : (byte)0;
                byte status7 = taskFile.Length > 7 ? taskFile[7] : (byte)0;
                detail = $"returned={returned}, taskfile=[{HexBytes(taskFile)}], " +
                         $"error=0x{error:X2}, status[6]=0x{status6:X2}, status[7]=0x{status7:X2}";

                if (AtaCommandFailed(after) || (deviceStatistics &&
                    (after.DataTransferLength != SmartDataBytes || ((status6 | status7) & 0xA8) != 0)))
                {
                    detail += " (ATA error or incomplete transfer)";
                    return false;
                }

                Marshal.Copy(IntPtr.Add(buffer, structSize), data, 0, SmartDataBytes);
                detail += " (ok)";
                return true;
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            }
        }

        private static string HexBytes(byte[] bytes)
        {
            if (bytes.Length == 0) return string.Empty;
            var sb = new System.Text.StringBuilder(bytes.Length * 3);
            for (int i = 0; i < bytes.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(bytes[i].ToString("X2"));
            }
            return sb.ToString();
        }

        /// <summary>
        /// ATA 命令是否失败。返回的 <c>CurrentTaskFile</c> 里索引 0 通常是 Error、索引 6 通常是 Status：
        /// ERR 位 = 0x01，ABRT = 0x04。IOCTL 本身成功但这里带 ERR，说明盘 / 驱动拒绝了 SMART 命令。
        /// </summary>
        private static bool AtaCommandFailed(ATA_PASS_THROUGH_EX after)
        {
            byte[] taskFile = after.CurrentTaskFile;
            if (taskFile == null || taskFile.Length < 8) return true;

            byte error = taskFile[0];
            byte status6 = taskFile[6];
            byte status7 = taskFile[7];
            if ((status6 & 0x01) != 0) return true;   // ERR（部分驱动把 Status 放在 [6]）
            if ((status7 & 0x01) != 0) return true;   // ERR（部分驱动把 Status 放在 [7]）
            if ((error & 0x04) != 0) return true;     // ABRT
            return false;
        }

        #endregion

        #region SCSI ATA PASS-THROUGH（USB 桥）

        /// <summary>
        /// 按 SAT 的 ATA PASS-THROUGH (12)/(16) 字段布局构造 SMART READ DATA CDB。
        /// 12 字节：Features[3]、SectorCount[4]、LBA_LOW[5]、LBA_MID[6]、LBA_HIGH[7]、Device[8]、Command[9]。
        /// 16 字节：上述 8 位寄存器是 16 位字段的低字节，位于 [4]/[6]/[8]/[10]/[12]/[13]/[14]，
        /// 对应高字节 [3]/[5]/[7]/[9]/[11] 全 0。flags=0x0E 为只读诊断在 L:/K: 上实际验证成功的值。
        /// </summary>
        internal static byte[] BuildAtaPassThroughCdb(bool cdb16)
        {
            if (!cdb16)
            {
                return new[]
                {
                    (byte)0xA1, (byte)0x08, SmartCdbFlags, SmartFeaturesReadData, SmartSectorCount,
                    SmartLbaLow, SmartLbaMid, SmartLbaHigh, SmartDevice, AtaCommandSmart, (byte)0x00, (byte)0x00
                };
            }
            return new[]
            {
                (byte)0x85, (byte)0x08, SmartCdbFlags, (byte)0x00, SmartFeaturesReadData,
                (byte)0x00, SmartSectorCount, (byte)0x00, SmartLbaLow, (byte)0x00,
                SmartLbaMid, (byte)0x00, SmartLbaHigh, SmartDevice, AtaCommandSmart, (byte)0x00
            };
        }

        /// <summary>
        /// 读取 sense 中统一展示用的 SenseKey/ASC/ASCQ。固定格式为 0x70/0x71（Key[2]/ASC[12]/ASCQ[13]）；
        /// descriptor 格式 0x72 的布局是 Key[1]/ASC[2]/ASCQ[3]，旧代码按 fixed 读取会把描述符字节误报成 sense。
        /// </summary>
        internal static (byte SenseKey, byte Asc, byte AscQ) DecodeAtaSense(byte[] sense)
        {
            if (sense == null || sense.Length == 0) return (0, 0, 0);
            if ((sense[0] & 0x7F) == 0x72 && sense.Length >= 4)
                return ((byte)(sense[1] & 0x0F), sense[2], sense[3]);
            if (sense.Length >= 14)
                return ((byte)(sense[2] & 0x0F), sense[12], sense[13]);
            return (0, 0, 0);
        }

        // SAT16: PIO Data-In + EXTEND，按 Sector Count 读一页。SAT12 表达不了 EXTEND。
        internal static byte[] BuildDeviceStatisticsCdb() =>
            [0x85, 0x09, SmartCdbFlags, 0, 0, 0, 1, 0, DeviceStatisticsLog, 0,
             GeneralStatisticsPage, 0, 0, SmartDevice, ReadLogExt, 0];

        private static bool TryScsiAtaPassThrough(SafeFileHandle handle, byte[] data, bool cdb16, out string detail,
            bool deviceStatistics = false)
        {
            IntPtr dataBuffer = IntPtr.Zero;
            IntPtr requestBuffer = IntPtr.Zero;
            int structSize = Marshal.SizeOf(typeof(SCSI_PASS_THROUGH_DIRECT));
            try
            {
                dataBuffer = Marshal.AllocHGlobal(SmartDataBytes);
                requestBuffer = Marshal.AllocHGlobal(structSize + SenseBytes);
                for (int i = 0; i < SmartDataBytes; i++) Marshal.WriteByte(dataBuffer, i, 0);
                for (int i = 0; i < structSize + SenseBytes; i++) Marshal.WriteByte(requestBuffer, i, 0);

                var request = new SCSI_PASS_THROUGH_DIRECT
                {
                    Length = (ushort)structSize,
                    CdbLength = (byte)(cdb16 ? 16 : 12),
                    SenseInfoLength = (byte)SenseBytes,
                    DataIn = 1,                         // SCSI_IO_DATA_IN
                    DataTransferLength = (uint)SmartDataBytes,
                    TimeOutValue = TimeoutSeconds,
                    DataBuffer = dataBuffer,
                    SenseInfoOffset = (uint)structSize,
                    Cdb = new byte[16]
                };
                byte[] cdb = deviceStatistics ? BuildDeviceStatisticsCdb() : BuildAtaPassThroughCdb(cdb16);
                request.CdbLength = (byte)cdb.Length;
                Array.Copy(cdb, request.Cdb, cdb.Length);

                // SCSI_PASS_THROUGH_DIRECT 的 SenseInfo 跟在本结构之后；把请求 + sense 放进同一块缓冲
                Marshal.StructureToPtr(request, requestBuffer, false);

                if (!DeviceIoControl(handle, IOCTL_SCSI_PASS_THROUGH_DIRECT, requestBuffer,
                        (uint)(structSize + SenseBytes), requestBuffer, (uint)(structSize + SenseBytes),
                        out uint returned, IntPtr.Zero))
                {
                    detail = $"Win32={Marshal.GetLastWin32Error()}";
                    return false;
                }

                var status = Marshal.PtrToStructure<SCSI_PASS_THROUGH_DIRECT>(requestBuffer);
                byte[] sense = new byte[SenseBytes];
                Marshal.Copy(IntPtr.Add(requestBuffer, structSize), sense, 0, SenseBytes);
                var decodedSense = DecodeAtaSense(sense);
                detail = $"returned={returned}, ScsiStatus=0x{status.ScsiStatus:X2}, " +
                         $"SenseKey=0x{decodedSense.SenseKey:X2}, ASC=0x{decodedSense.Asc:X2}, ASCQ=0x{decodedSense.AscQ:X2}";

                if (status.ScsiStatus != 0 || (deviceStatistics &&
                    (returned < structSize || status.DataTransferLength != SmartDataBytes || decodedSense.SenseKey != 0)))
                    return false;

                Marshal.Copy(dataBuffer, data, 0, SmartDataBytes);
                detail += " (ok)";
                return true;
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            finally
            {
                if (requestBuffer != IntPtr.Zero) Marshal.FreeHGlobal(requestBuffer);
                if (dataBuffer != IntPtr.Zero) Marshal.FreeHGlobal(dataBuffer);
            }
        }

        #endregion

        #region 属性解析

        // ACS Device Statistics, General Statistics page。每项 8 B，最高三位分别为支持、有效、归一化。
        // 写计数必须是非归一化的 48 位原值。读数和上电次数仅用于活性判断和诊断。
        internal static bool TryParseDeviceStatistics(byte[] data, out SmartCounterSnapshot snapshot)
        {
            snapshot = default;
            if (data.Length != SmartDataBytes || data[2] != GeneralStatisticsPage ||
                BinaryPrimitives.ReadUInt16LittleEndian(data) is 0 or ushort.MaxValue)
                return false;

            const ulong mask48 = (1UL << 48) - 1;
            static bool Raw(ulong value) => (value >> 61) == 0b110;
            ulong written = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x18));
            if (!Raw(written) || (written & mask48) == mask48) return false; // 饱和后不再递增
            ulong read = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x28));
            ulong resets = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x08));
            snapshot = new SmartCounterSnapshot
            {
                Valid = true,
                FromDeviceStatistics = true,
                Written = written & mask48,
                Read = Raw(read) ? read & mask48 : 0,
                PowerCycles = Raw(resets) ? unchecked((int)resets) : 0
            };
            return true;
        }

        // FD-024：ATA SMART READ DATA 固定30条属性到字节361（共362），页尾150字节是厂商/校验区不是属性表。
        internal const int SmartAttributeAreaEnd = 362;

        internal static bool TryParse(byte[] data, out SmartCounterSnapshot snapshot)
        {
            snapshot = default;
            bool hasWritten = false;
            bool hasRead = false;
            ulong written = 0;
            ulong read = 0;
            int powerCycles = 0;

            // FD-024：只解析 [2,362) 的30条属性；不得把512字节页尾伪造/残留的 F1 当真实计数。
            for (int offset = 2; offset + 12 <= SmartAttributeAreaEnd && offset + 12 <= data.Length; offset += 12)
            {
                byte id = data[offset];
                if (id == 0) break;

                ulong raw = 0;
                for (int i = 0; i < 6; i++) raw |= (ulong)data[offset + 5 + i] << (8 * i);

                switch (id)
                {
                    case AttrTotalLbaWritten:
                        written = raw;
                        hasWritten = true;
                        break;
                    case AttrTotalLbaRead:
                        read = raw;
                        hasRead = true;
                        break;
                    case AttrPowerCycle:
                        powerCycles = (int)(raw & 0xFFFFFFFF);
                        break;
                }
            }

            // **只认 0xF1**：0xF2 / 0x0C 只作活性与诊断，缺了不影响 Valid
            if (!hasWritten) return false;
            _ = hasRead;

            snapshot = new SmartCounterSnapshot
            {
                Valid = true,
                Written = written,
                Read = read,
                PowerCycles = powerCycles
            };
            return true;
        }

        #endregion

        #region Win32 API

        private const ushort ATA_FLAGS_DRDY_REQUIRED = 0x01;
        private const ushort ATA_FLAGS_DATA_IN = 0x02;
        private const ushort ATA_FLAGS_48BIT_COMMAND = 0x08;

        [StructLayout(LayoutKind.Sequential)]
        private struct ATA_PASS_THROUGH_EX
        {
            public ushort Length;
            public ushort AtaFlags;
            public byte PathId;
            public byte TargetId;
            public byte Lun;
            public byte ReservedAsUchar;
            public uint DataTransferLength;
            public uint TimeOutValue;
            public uint ReservedAsUlong;
            public IntPtr DataBufferOffset;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public byte[] PreviousTaskFile;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public byte[] CurrentTaskFile;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SCSI_PASS_THROUGH_DIRECT
        {
            public ushort Length;
            public byte ScsiStatus;
            public byte PathId;
            public byte TargetId;
            public byte Lun;
            public byte CdbLength;
            public byte SenseInfoLength;
            public byte DataIn;
            public uint DataTransferLength;
            public int TimeOutValue;
            public IntPtr DataBuffer;
            public uint SenseInfoOffset;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] Cdb;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            SafeFileHandle device, uint ioControlCode,
            IntPtr inBuffer, uint inBufferSize,
            IntPtr outBuffer, uint outBufferSize,
            out uint bytesReturned, IntPtr overlapped);

        #endregion
    }
}
