// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify it under the terms of the
// GNU General Public License as published by the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace FlyDisk.Engine
{
    /// <summary>只读探针识别到的一条有效日志记录范围。</summary>
    public readonly record struct JournalTrustRange(long FirstBlock, int BlockCount);

    /// <summary>
    /// 写回日志的只读可信判定结果。由主程序的 WriteBackJournal.Inspect 与 Rescue 写回日志安全门共用，
    /// 不写日志、不截断、不重放。RequiresAttention 的判据与 W8.2-1/003 的写回日志可信判据一致：
    /// 日志只要存在而头无效、有任何有效记录、尾损坏或比文件头长，就必须由用户按 T6 处理。
    /// </summary>
    public sealed class JournalTrustInfo
    {
        public string Path { get; set; } = string.Empty;
        public bool Exists { get; set; }
        public long Length { get; set; }
        public bool HeaderValid { get; set; }
        public int Version { get; set; }
        public int HeaderSize { get; set; }
        public int BlockSize { get; set; }
        public long DiskSize { get; set; }
        public long IdentityHash { get; set; }
        public int BytesPerSector { get; set; }
        public long SessionId { get; set; }
        public string Error { get; set; } = string.Empty;
        public int RecordCount { get; set; }
        public int BlockCount { get; set; }
        public long FirstBlock { get; set; } = -1;
        public long LastBlock { get; set; } = -1;
        public bool TailCorrupt { get; set; }
        public string TailReason { get; set; } = string.Empty;
        public long ValidLength { get; set; }
        public List<JournalTrustRange> Ranges { get; set; } = new();

        /// <summary>有需要用户处理的已确认写/损坏尾巴/无法解析的日志（干净空头不算）。</summary>
        public bool RequiresAttention =>
            Exists && (!HeaderValid || RecordCount > 0 || TailCorrupt || Length > HeaderSize);
    }

    /// <summary>
    /// W6-3 / W9 写回日志的公用只读检查器。Header/record 布局与 WriteBackJournal 的写入侧完全一致；
    /// 主程序 Inspect 和独立 Rescue 共用本文件（Rescue 以源码链接编译，不引用主程序 DLL）。
    /// </summary>
    public static class JournalTrustProbe
    {
        public const int HeaderSizeV1 = 32;
        public const int HeaderSizeV2 = 64;
        public const int VersionV1 = 1;
        public const int VersionV2 = 2;
        public const int RecordHeaderSize = 24;
        public const int MaxRecordBytes = 8 * 1024 * 1024;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("FDWB");

        public static JournalTrustInfo Inspect(string path, Func<string, Stream>? streamFactory = null)
        {
            var result = new JournalTrustInfo { Path = path };
            try
            {
                if (!File.Exists(path)) return result;
                result.Exists = true;

                using Stream fs = streamFactory?.Invoke(path) ?? new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                result.Length = fs.Length;
                if (!TryParseHeader(fs, fs.Length, result, out int headerSize))
                {
                    result.TailCorrupt = true;
                    result.TailReason = string.IsNullOrEmpty(result.Error) ? "bad-header" : result.Error;
                    result.ValidLength = 0;
                    return result;
                }
                result.HeaderValid = true;
                result.ValidLength = headerSize;

                long pos = headerSize;
                long total = fs.Length;
                // FD-069：先除后加余数；DiskSize 接近 long.MaxValue 时也不溢出。
                long capacityBlocks = CapacityBlocks(result.DiskSize, result.BlockSize);
                byte[] recordHeader = new byte[RecordHeaderSize];
                byte[] buffer = new byte[64 * 1024];

                while (pos + RecordHeaderSize <= total)
                {
                    long recordStart = pos;
                    fs.Position = pos;
                    if (!ReadExactly(fs, recordHeader, 0, RecordHeaderSize))
                    {
                        result.TailCorrupt = true;
                        result.TailReason = "truncated-record";
                        break;
                    }

                    long firstBlock = BitConverter.ToInt64(recordHeader, 0);
                    int blockCount = BitConverter.ToInt32(recordHeader, 8);
                    int dataLength = BitConverter.ToInt32(recordHeader, 12);
                    uint expectedCrc = BitConverter.ToUInt32(recordHeader, 16);

                    if (firstBlock < 0 || blockCount <= 0 || dataLength <= 0 ||
                        dataLength != (long)blockCount * result.BlockSize ||
                        dataLength > MaxRecordBytes ||
                        firstBlock > capacityBlocks - blockCount) // FD-069：不做可回绕的 firstBlock+blockCount
                    {
                        result.TailCorrupt = true;
                        result.TailReason = "bad-record-header";
                        break;
                    }
                    if (recordStart + RecordHeaderSize + (long)dataLength > total)
                    {
                        result.TailCorrupt = true;
                        result.TailReason = "truncated-record";
                        break;
                    }

                    uint crc = Crc32.Start();
                    crc = Crc32.Update(crc, recordHeader, 0, 16);
                    long remaining = dataLength;
                    bool readOk = true;
                    while (remaining > 0)
                    {
                        int want = (int)Math.Min(buffer.Length, remaining);
                        // FD-082：Stream.Read 允许短读，必须反复读满 want；只有真正 EOF 才是 truncated-record。
                        if (!ReadExactly(fs, buffer, 0, want))
                        {
                            readOk = false;
                            break;
                        }
                        crc = Crc32.Update(crc, buffer, 0, want);
                        remaining -= want;
                    }
                    if (!readOk)
                    {
                        result.TailCorrupt = true;
                        result.TailReason = "truncated-record";
                        break;
                    }
                    crc = Crc32.Finish(crc);
                    if (crc != expectedCrc)
                    {
                        result.TailCorrupt = true;
                        result.TailReason = "crc-mismatch";
                        break;
                    }

                    // FD-069：累计计数到 int.MaxValue 后拒绝继续接受记录，避免回绕为负数。
                    if (result.RecordCount == int.MaxValue || result.BlockCount > int.MaxValue - blockCount)
                    {
                        result.TailCorrupt = true;
                        result.TailReason = "bad-record-header";
                        break;
                    }
                    result.RecordCount++;
                    result.BlockCount += blockCount;
                    if (result.FirstBlock < 0) result.FirstBlock = firstBlock;
                    result.LastBlock = firstBlock + blockCount - 1;
                    result.Ranges.Add(new JournalTrustRange(firstBlock, blockCount));
                    pos = recordStart + RecordHeaderSize + (long)dataLength;
                    result.ValidLength = pos;
                }

                if (pos < total && !result.TailCorrupt)
                {
                    result.TailCorrupt = true;
                    result.TailReason = "truncated-record";
                }
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                result.TailCorrupt = true;
                result.TailReason = "read-error";
            }
            return result;
        }

        private static long CapacityBlocks(long diskSize, int blockSize)
            => diskSize / blockSize + (diskSize % blockSize == 0 ? 0 : 1);

        private static bool TryParseHeader(Stream stream, long length, JournalTrustInfo info, out int headerSize)
        {
            headerSize = 0;
            if (length < HeaderSizeV1)
            {
                info.Error = "short-header";
                return false;
            }
            stream.Position = 0;
            byte[] first = new byte[HeaderSizeV1];
            if (!ReadExactly(stream, first, 0, HeaderSizeV1))
            {
                info.Error = "short-header";
                return false;
            }
            for (int i = 0; i < Magic.Length; i++)
            {
                if (first[i] != Magic[i])
                {
                    info.Error = "bad-magic";
                    return false;
                }
            }

            int version = BitConverter.ToInt32(first, 4);
            int headerSizeField = BitConverter.ToInt32(first, 20);
            if (version == VersionV1 && headerSizeField == HeaderSizeV1)
            {
                info.Version = VersionV1;
                info.HeaderSize = HeaderSizeV1;
                info.BlockSize = BitConverter.ToInt32(first, 8);
                info.DiskSize = BitConverter.ToInt64(first, 12);
                info.IdentityHash = 0;
                info.BytesPerSector = 0;
                info.SessionId = 0;
                headerSize = HeaderSizeV1;
            }
            else if (version == VersionV2 && headerSizeField == HeaderSizeV2)
            {
                if (length < HeaderSizeV2)
                {
                    info.Error = "short-header";
                    return false;
                }
                byte[] rest = new byte[HeaderSizeV2 - HeaderSizeV1];
                if (!ReadExactly(stream, rest, 0, rest.Length))
                {
                    info.Error = "short-header";
                    return false;
                }
                info.Version = VersionV2;
                info.HeaderSize = HeaderSizeV2;
                info.BlockSize = BitConverter.ToInt32(first, 8);
                info.DiskSize = BitConverter.ToInt64(first, 12);
                info.IdentityHash = BitConverter.ToInt64(first, 24);
                info.BytesPerSector = BitConverter.ToInt32(rest, 0);
                info.SessionId = BitConverter.ToInt64(rest, 8);
                headerSize = HeaderSizeV2;
            }
            else
            {
                info.Error = "bad-version";
                return false;
            }

            if (info.BlockSize <= 0 || info.DiskSize <= 0)
            {
                info.Error = "bad-geometry";
                return false;
            }
            return true;
        }

        private static bool ReadExactly(Stream stream, byte[] buffer, int offset, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, offset + read, count - read);
                if (n <= 0) return false;
                read += n;
            }
            return true;
        }

        private static class Crc32
        {
            private static readonly uint[] Table = BuildTable();

            private static uint[] BuildTable()
            {
                var table = new uint[256];
                for (uint i = 0; i < 256; i++)
                {
                    uint value = i;
                    for (int bit = 0; bit < 8; bit++)
                    {
                        value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
                    }
                    table[i] = value;
                }
                return table;
            }

            public static uint Start() => 0xFFFFFFFFu;

            public static uint Update(uint crc, byte[] data, int offset, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    crc = Table[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
                }
                return crc;
            }

            public static uint Finish(uint crc) => ~crc;
        }
    }
}
