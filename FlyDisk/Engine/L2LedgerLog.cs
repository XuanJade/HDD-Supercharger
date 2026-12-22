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
using System.Collections.Generic;
using System.IO;

namespace FlyDisk.Engine
{
    /// <summary>批帧内的紧凑操作码（按格式 v2 的字节编码）。</summary>
    internal enum L2LogOp : byte
    {
        Insert = 1,
        Update = 2,
        Invalidate = 3,
        RingPop = 4,
        RingPush = 5,
        Discard = 6
    }

    internal enum L2LogFrameKind : byte
    {
        OpBatch = 1,
        DataBarrier = 2,
        CleanCommit = 3,
        DirtyCommit = 4,
        SessionStart = 5
    }

    internal sealed class L2LogOpData
    {
        public L2LogOp Op;
        public int Slot;
        public long Block;
        public byte Flags;
        public uint DataHash;
    }

    internal sealed class L2LogFrame
    {
        public long Lsn;
        public L2LogFrameKind Kind;
        public L2SourceState Source;
        public List<L2LogOpData> Ops = new();
    }

    /// <summary>FD-034：只读探针使用的日志摘要；不保留帧/Op 对象，内存为 O(1)。</summary>
    internal sealed class L2LogSummary
    {
        public L2LogHeader Header;
        public int FrameCount;
        public int OpCount;
        public long LastLsn;
        public L2LogFrameKind LastKind;
        public bool HasLastKind;
        public bool HasCleanCommit;
        public L2SourceState LastCleanSource;
        public long ValidLength;
    }

    internal readonly struct L2LogHeader
    {
        public long Generation { get; init; }
        public long BaseLsn { get; init; }
        public long ContainerId { get; init; }
        public long DeviceIdentity { get; init; }
        public int BlockSize { get; init; }
        public int SlotCount { get; init; }
    }

    /// <summary>
    /// W9（写放大方案 A）：分帧 + 批操作的 append-only 元数据日志。
    /// 帧头 24 B（magic/长度/类型/frameSeq/头CRC/载荷CRC），OpBatch 内操作紧凑编码：
    /// Insert/Update 18 B、Invalidate 13 B、RingPush 6 B、RingPop/Discard 5 B；
    /// 运行期在内存攒批（≤64 op / 4 KiB），崩溃未落帧的批次只造成缓存 miss。
    /// </summary>
    internal sealed class L2LedgerLog : IDisposable
    {
        private FileStream? _stream;
        private bool _faulted;
        private MemoryStream _pendingOps = new();
        private int _pendingOpCount;
        public string FilePath { get; }
        public L2LogHeader Header { get; }
        public long LastLsn { get; private set; }
        public int OpsSinceBarrier { get; set; }
        public long Length => (_stream?.Length ?? 0) + _pendingOps.Length;
        public bool Faulted => _faulted;

        private L2LedgerLog(string path, FileStream stream, L2LogHeader header, long lastLsn)
        {
            FilePath = path;
            _stream = stream;
            Header = header;
            LastLsn = lastLsn;
        }

        #region 日志头

        public static byte[] BuildHeader(L2LogHeader h)
        {
            byte[] buf = new byte[L2LedgerFormat.LogHeaderSize];
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), L2LedgerFormat.LogMagic);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), L2LedgerFormat.LogVersion);
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(8, 8), h.Generation);
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(16, 8), h.BaseLsn);
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(24, 8), h.ContainerId);
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(32, 8), h.DeviceIdentity);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(40, 4), h.BlockSize);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(44, 4), h.SlotCount);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(L2LedgerFormat.LogHeaderHashOffset, 8),
                L2LedgerFormat.Hash(buf, 0, L2LedgerFormat.LogHeaderHashOffset));
            return buf;
        }

        public static bool TryParseHeader(byte[] buf, out L2LogHeader h)
        {
            h = default;
            if (buf.Length < L2LedgerFormat.LogHeaderSize) return false;
            if (BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4)) != L2LedgerFormat.LogMagic) return false;
            if (BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(4, 4)) != L2LedgerFormat.LogVersion) return false;
            if (L2LedgerFormat.Hash(buf, 0, L2LedgerFormat.LogHeaderHashOffset) !=
                BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(L2LedgerFormat.LogHeaderHashOffset, 8))) return false;
            h = new L2LogHeader
            {
                Generation = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(8, 8)),
                BaseLsn = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(16, 8)),
                ContainerId = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(24, 8)),
                DeviceIdentity = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(32, 8)),
                BlockSize = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(40, 4)),
                SlotCount = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(44, 4)),
            };
            return true;
        }

        public static bool HeaderMatches(L2LogHeader actual, L2LogHeader expected)
            => actual.Generation == expected.Generation &&
               actual.BaseLsn == expected.BaseLsn &&
               actual.ContainerId == expected.ContainerId &&
               actual.DeviceIdentity == expected.DeviceIdentity &&
               actual.BlockSize == expected.BlockSize &&
               actual.SlotCount == expected.SlotCount;

        #endregion

        #region 帧编码/解码

        private static byte[] EncodeFrame(long lsn, L2LogFrameKind kind, byte[] payload)
        {
            byte[] buf = new byte[L2LedgerFormat.LogFrameHeaderSize + payload.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), L2LedgerFormat.LogFrameMagic);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(4, 2), (ushort)payload.Length);
            buf[6] = (byte)kind;
            buf[7] = 0;
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(8, 8), lsn);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), L2LedgerFormat.Hash32(buf, 0, 16));
            if (payload.Length > 0) Buffer.BlockCopy(payload, 0, buf, L2LedgerFormat.LogFrameHeaderSize, payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4),
                L2LedgerFormat.Hash32(buf.AsSpan(L2LedgerFormat.LogFrameHeaderSize, payload.Length)));
            return buf;
        }

        private static byte[] EncodeSource(L2SourceState source)
        {
            byte[] buf = new byte[32];
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), source.LbaWritten);
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(8, 8), source.LbaRead);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), source.PowerCycles);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20, 4), (int)source.Flags);
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(24, 8), source.StopUtcTicks);
            return buf;
        }

        private static L2SourceState DecodeSource(byte[] payload)
            => new()
            {
                LbaWritten = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(0, 8)),
                LbaRead = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(8, 8)),
                PowerCycles = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(16, 4)),
                Flags = (L2SourceFlags)BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(20, 4)),
                StopUtcTicks = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(24, 8)),
            };

        private static void WriteOp(Stream stream, in L2LogOpData op)
        {
            Span<byte> tmp = stackalloc byte[8];
            stream.WriteByte((byte)op.Op);
            BinaryPrimitives.WriteInt32LittleEndian(tmp, op.Slot);
            stream.Write(tmp[..4]);
            if (op.Op == L2LogOp.Insert || op.Op == L2LogOp.Update || op.Op == L2LogOp.Invalidate)
            {
                BinaryPrimitives.WriteInt64LittleEndian(tmp, op.Block);
                stream.Write(tmp[..8]);
            }
            if (op.Op == L2LogOp.Insert || op.Op == L2LogOp.Update)
            {
                stream.WriteByte(op.Flags);
                BinaryPrimitives.WriteUInt32LittleEndian(tmp, op.DataHash);
                stream.Write(tmp[..4]);
            }
            else if (op.Op == L2LogOp.RingPush)
            {
                stream.WriteByte(op.Flags);
            }
        }

        private static bool TryDecodeOps(byte[] payload, List<L2LogOpData> ops)
        {
            int p = 0;
            while (p < payload.Length)
            {
                byte code = payload[p++];
                if (code == 0 || code > (byte)L2LogOp.Discard) return false;
                var op = new L2LogOpData { Op = (L2LogOp)code };
                if (p + 4 > payload.Length) return false;
                op.Slot = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(p, 4)); p += 4;
                if (op.Op == L2LogOp.Insert || op.Op == L2LogOp.Update || op.Op == L2LogOp.Invalidate)
                {
                    if (p + 8 > payload.Length) return false;
                    op.Block = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(p, 8)); p += 8;
                }
                if (op.Op == L2LogOp.Insert || op.Op == L2LogOp.Update)
                {
                    if (p + 5 > payload.Length) return false;
                    op.Flags = payload[p++];
                    op.DataHash = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(p, 4)); p += 4;
                }
                else if (op.Op == L2LogOp.RingPush)
                {
                    if (p >= payload.Length) return false;
                    op.Flags = payload[p++];
                }
                ops.Add(op);
                if (ops.Count > L2LedgerFormat.LogMaxOpsPerFrame) return false;
            }
            return ops.Count > 0;
        }

        #endregion

        #region 追加写

        /// <summary>创建新日志文件（原子替换），初始为 baseLsn 之后的空日志。</summary>
        public static bool ResetLogFile(string path, L2LogHeader header, out string error)
        {
            error = string.Empty;
            string temp = path + ".tmp";
            try
            {
                using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.None))
                {
                    byte[] hb = BuildHeader(header);
                    fs.Write(hb, 0, hb.Length);
                    fs.Flush(true);
                }
                if (File.Exists(path)) File.Move(temp, path, overwrite: true);
                else File.Move(temp, path);
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                error = ex.Message;
                return false;
            }
        }

        /// <summary>FD-024：测试注入点；在 FileStream 打开后、SetLength/Flush/Position/构造日志前调用，用于验证异常路径会关闭流。</summary>
        internal static Action<string>? TryOpenAppendTestHook;

        /// <summary>打开已有日志进行追加；若尾部有半帧/坏尾帧，截到最后有效帧边界。调用前应已校验头部。</summary>
        public static bool TryOpenAppend(string path, L2LogHeader expected, out L2LedgerLog? log, out string error)
        {
            log = null;
            error = string.Empty;
            FileStream? fs = null;
            try
            {
                if (!TryReadFile(path, out L2LogHeader header, out List<L2LogFrame> frames, out long validLength, out error))
                    return false;
                if (!HeaderMatches(header, expected))
                {
                    error = "log header mismatch";
                    return false;
                }
                fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                TryOpenAppendTestHook?.Invoke("opened");
                if (fs.Length != validLength)
                {
                    fs.SetLength(validLength);
                    fs.Flush(true);
                }
                fs.Position = validLength;
                long lastLsn = frames.Count > 0 ? frames[frames.Count - 1].Lsn : header.BaseLsn;
                log = new L2LedgerLog(path, fs, header, lastLsn);
                fs = null;   // ownership transferred to log
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                // FD-024：SetLength/Flush/Position/构造任一步抛异常都必须释放打开的流；成功则所有权已交给 log。
                try { fs?.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// FD-091：在调用方已经持有一致快照/已复制字节的前提下，直接以可信的 lastLsn 打开日志追加。
        /// 只校验头（不再全文件重读解析），供异步检查点交接后的新日志句柄使用。
        /// </summary>
        public static bool TryOpenTrustedAppend(string path, L2LogHeader expected, long lastLsn,
            out L2LedgerLog? log, out string error)
        {
            log = null;
            error = string.Empty;
            FileStream? fs = null;
            try
            {
                fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                if (fs.Length < L2LedgerFormat.LogHeaderSize) { error = "log too short"; return false; }
                byte[] hb = new byte[L2LedgerFormat.LogHeaderSize];
                fs.Position = 0;
                fs.ReadExactly(hb, 0, hb.Length);
                if (!TryParseHeader(hb, out L2LogHeader actual) || !HeaderMatches(actual, expected))
                {
                    error = "log header mismatch";
                    return false;
                }
                fs.Position = fs.Length;
                log = new L2LedgerLog(path, fs, actual, lastLsn);
                fs = null;   // ownership transferred to log
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                try { fs?.Dispose(); } catch { }
            }
        }

        /// <summary>FD-091：把当前日志的有效字节区间 [from,to) 原样复制到目标流（不重编码 CRC/LSN）。</summary>
        public bool TryCopyRangeTo(Stream destination, long from, long to, out string error)
        {
            error = string.Empty;
            if (_faulted || _stream == null) { error = "log faulted"; return false; }
            try
            {
                if (from < L2LedgerFormat.LogHeaderSize || to < from || to > _stream.Length)
                { error = "range invalid"; return false; }
                long saved = _stream.Position;
                _stream.Position = from;
                byte[] buf = new byte[1 << 20];
                long remaining = to - from;
                while (remaining > 0)
                {
                    int n = _stream.Read(buf, 0, (int)Math.Min(buf.Length, remaining));
                    if (n <= 0) { _stream.Position = saved; error = "short read"; return false; }
                    destination.Write(buf, 0, n);
                    remaining -= n;
                }
                _stream.Position = saved;
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        private bool AppendFrame(L2LogFrameKind kind, byte[] payload, L2SourceState source = default)
        {
            if (_faulted || _stream == null) return false;
            try
            {
                long lsn = LastLsn + 1;
                byte[] frame = EncodeFrame(lsn, kind, payload);
                _stream.Position = _stream.Length;
                _stream.Write(frame, 0, frame.Length);
                LastLsn = lsn;
                return true;
            }
            catch
            {
                _faulted = true;
                return false;
            }
        }

        /// <summary>把未落盘的一批 op 写成 OpBatch 帧（不 fsync）。</summary>
        public bool FlushPendingOps()
        {
            if (_pendingOpCount == 0) return true;
            if (_faulted || _stream == null) return false;
            try
            {
                byte[] payload = _pendingOps.ToArray();
                if (payload.Length > L2LedgerFormat.LogMaxFramePayload)
                {
                    _faulted = true;
                    return false;
                }
                if (!AppendFrame(L2LogFrameKind.OpBatch, payload)) return false;
                _pendingOps.SetLength(0);
                _pendingOpCount = 0;
                return true;
            }
            catch
            {
                _faulted = true;
                return false;
            }
        }

        public bool AppendOp(L2LogOp op, int slot, long block, byte flags, uint dataHash)
        {
            if (_faulted || _stream == null) return false;
            if (_pendingOpCount >= L2LedgerFormat.LogMaxOpsPerFrame ||
                _pendingOps.Length >= L2LedgerFormat.LogMaxFramePayload)
            {
                if (!FlushPendingOps()) return false;
            }
            try
            {
                WriteOp(_pendingOps, new L2LogOpData
                {
                    Op = op, Slot = slot, Block = block, Flags = flags, DataHash = dataHash,
                });
                _pendingOpCount++;
                return true;
            }
            catch
            {
                _faulted = true;
                return false;
            }
        }

        /// <summary>写控制帧（先落当前批 op，保证顺序）。</summary>
        public bool AppendControl(L2LogFrameKind kind, L2SourceState source = default)
        {
            if (_faulted || _stream == null) return false;
            if (!FlushPendingOps()) return false;
            byte[] payload = kind == L2LogFrameKind.CleanCommit ? EncodeSource(source) : Array.Empty<byte>();
            return AppendFrame(kind, payload);
        }

        public bool Flush(bool durable)
        {
            if (_faulted || _stream == null) return false;
            try
            {
                if (_pendingOpCount > 0 && !FlushPendingOps()) return false;
                _stream.Flush(durable);
                return true;
            }
            catch
            {
                _faulted = true;
                return false;
            }
        }

        public void Dispose()
        {
            // 正常 Dispose（非强杀）尽量把内存里未落帧的一批 op 写出；
            // 真正的进程强杀会丢掉这 ≤64 op，只是缓存 miss，不影响数据正确性。
            try { if (!_faulted && _pendingOpCount > 0) FlushPendingOps(); } catch { }
            try { _stream?.Dispose(); } catch { }
            _stream = null;
        }

        #endregion

        #region 读取/校验

        /// <summary>
        /// 只读读取全部有效帧。尾部半帧/坏尾帧丢弃（由调用方截断到 validLength）；
        /// 非尾部帧损坏或 frameSeq 断号返回 false（fail-closed）。
        /// </summary>
        public static bool TryReadFile(string path, out L2LogHeader header, out List<L2LogFrame> frames,
            out long validLength, out string error)
        {
            header = default;
            frames = new List<L2LogFrame>();
            validLength = 0;
            error = string.Empty;
            try
            {
                if (!File.Exists(path)) { error = "log missing"; return false; }
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
                if (fs.Length < L2LedgerFormat.LogHeaderSize) { error = "log too short"; return false; }
                byte[] hb = new byte[L2LedgerFormat.LogHeaderSize];
                fs.ReadExactly(hb, 0, hb.Length);
                if (!TryParseHeader(hb, out header)) { error = "log header invalid"; return false; }
                long pos = L2LedgerFormat.LogHeaderSize;
                long expectedLsn = header.BaseLsn + 1;
                byte[] fh = new byte[L2LedgerFormat.LogFrameHeaderSize];
                while (pos + L2LedgerFormat.LogFrameHeaderSize <= fs.Length)
                {
                    fs.Position = pos;
                    fs.ReadExactly(fh, 0, fh.Length);
                    bool atEnd = pos + L2LedgerFormat.LogFrameHeaderSize == fs.Length;
                    if (BinaryPrimitives.ReadUInt32LittleEndian(fh.AsSpan(0, 4)) != L2LedgerFormat.LogFrameMagic)
                    {
                        if (atEnd) break;
                        error = "log frame magic corrupt (non-tail)";
                        return false;
                    }
                    if (BinaryPrimitives.ReadUInt32LittleEndian(fh.AsSpan(16, 4)) != L2LedgerFormat.Hash32(fh, 0, 16))
                    {
                        if (atEnd) break;
                        error = "log frame header crc corrupt (non-tail)";
                        return false;
                    }
                    int payloadLen = BinaryPrimitives.ReadUInt16LittleEndian(fh.AsSpan(4, 2));
                    byte kind = fh[6];
                    long lsn = BinaryPrimitives.ReadInt64LittleEndian(fh.AsSpan(8, 8));
                    uint payloadCrc = BinaryPrimitives.ReadUInt32LittleEndian(fh.AsSpan(20, 4));
                    if (payloadLen > L2LedgerFormat.LogMaxFramePayload || kind == 0 || kind > (byte)L2LogFrameKind.SessionStart)
                    {
                        error = "log frame header invalid";
                        return false;
                    }
                    if (pos + L2LedgerFormat.LogFrameHeaderSize + payloadLen > fs.Length) break;   // 尾帧载荷不完整
                    byte[] payload = new byte[payloadLen];
                    if (payloadLen > 0)
                    {
                        fs.Position = pos + L2LedgerFormat.LogFrameHeaderSize;
                        fs.ReadExactly(payload, 0, payloadLen);
                    }
                    bool frameAtEnd = pos + L2LedgerFormat.LogFrameHeaderSize + payloadLen == fs.Length;
                    if (L2LedgerFormat.Hash32(payload) != payloadCrc)
                    {
                        if (frameAtEnd) break;   // 尾帧 CRC 坏视为尾部损坏
                        error = "log frame payload crc corrupt (non-tail)";
                        return false;
                    }
                    if (lsn != expectedLsn)
                    {
                        error = $"log frame lsn gap at {pos}: got {lsn}, expected {expectedLsn}";
                        return false;
                    }
                    var frame = new L2LogFrame { Lsn = lsn, Kind = (L2LogFrameKind)kind };
                    if (frame.Kind == L2LogFrameKind.OpBatch)
                    {
                        if (!TryDecodeOps(payload, frame.Ops))
                        {
                            error = "log op batch invalid";
                            return false;
                        }
                    }
                    else if (frame.Kind == L2LogFrameKind.CleanCommit)
                    {
                        if (payloadLen != 32) { error = "clean commit payload invalid"; return false; }
                        frame.Source = DecodeSource(payload);
                    }
                    else if (payloadLen != 0)
                    {
                        error = "control frame payload invalid";
                        return false;
                    }
                    frames.Add(frame);
                    expectedLsn++;
                    pos += L2LedgerFormat.LogFrameHeaderSize + payloadLen;
                }
                validLength = pos;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static int CountOps(List<L2LogFrame> frames)
        {
            int n = 0;
            foreach (L2LogFrame f in frames)
            {
                if (f.Kind == L2LogFrameKind.OpBatch) n += f.Ops.Count;
            }
            return n;
        }

        /// <summary>
        /// FD-034：轻量只读摘要。沿用 TryReadFile 的完整结构/CRC/LSN 判据，但只统计 OpBatch 的
        /// 操作个数，不构造 Op 对象；缓冲区 O(1)，供启动前探测/管理页使用。加载仍走 TryReadFile，
        /// 不会因摘要通过就跳过正式装载校验。
        /// </summary>
        public static bool TrySummarizeFile(string path, out L2LogSummary summary, out string error)
        {
            summary = new L2LogSummary();
            error = string.Empty;
            try
            {
                if (!File.Exists(path)) { error = "log missing"; return false; }
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.None);
                if (fs.Length < L2LedgerFormat.LogHeaderSize) { error = "log too short"; return false; }
                byte[] hb = new byte[L2LedgerFormat.LogHeaderSize];
                fs.ReadExactly(hb, 0, hb.Length);
                if (!TryParseHeader(hb, out L2LogHeader header)) { error = "log header invalid"; return false; }
                summary.Header = header;
                long pos = L2LedgerFormat.LogHeaderSize;
                long expectedLsn = header.BaseLsn + 1;
                byte[] fh = new byte[L2LedgerFormat.LogFrameHeaderSize];
                byte[] payload = new byte[L2LedgerFormat.LogMaxFramePayload];
                while (pos + L2LedgerFormat.LogFrameHeaderSize <= fs.Length)
                {
                    fs.Position = pos;
                    fs.ReadExactly(fh, 0, fh.Length);
                    bool atEnd = pos + L2LedgerFormat.LogFrameHeaderSize == fs.Length;
                    if (BinaryPrimitives.ReadUInt32LittleEndian(fh.AsSpan(0, 4)) != L2LedgerFormat.LogFrameMagic)
                    {
                        if (atEnd) break;
                        error = "log frame magic corrupt (non-tail)";
                        return false;
                    }
                    if (BinaryPrimitives.ReadUInt32LittleEndian(fh.AsSpan(16, 4)) != L2LedgerFormat.Hash32(fh, 0, 16))
                    {
                        if (atEnd) break;
                        error = "log frame header crc corrupt (non-tail)";
                        return false;
                    }
                    int payloadLen = BinaryPrimitives.ReadUInt16LittleEndian(fh.AsSpan(4, 2));
                    byte kind = fh[6];
                    long lsn = BinaryPrimitives.ReadInt64LittleEndian(fh.AsSpan(8, 8));
                    uint payloadCrc = BinaryPrimitives.ReadUInt32LittleEndian(fh.AsSpan(20, 4));
                    if (payloadLen > L2LedgerFormat.LogMaxFramePayload || kind == 0 || kind > (byte)L2LogFrameKind.SessionStart)
                    {
                        error = "log frame header invalid";
                        return false;
                    }
                    if (pos + L2LedgerFormat.LogFrameHeaderSize + payloadLen > fs.Length) break;
                    if (payloadLen > 0) fs.ReadExactly(payload, 0, payloadLen);
                    bool frameAtEnd = pos + L2LedgerFormat.LogFrameHeaderSize + payloadLen == fs.Length;
                    if (L2LedgerFormat.Hash32(payload.AsSpan(0, payloadLen)) != payloadCrc)
                    {
                        if (frameAtEnd) break;
                        error = "log frame payload crc corrupt (non-tail)";
                        return false;
                    }
                    if (lsn != expectedLsn)
                    {
                        error = $"log frame lsn gap at {pos}: got {lsn}, expected {expectedLsn}";
                        return false;
                    }
                    var frameKind = (L2LogFrameKind)kind;
                    int opCount = 0;
                    if (frameKind == L2LogFrameKind.OpBatch)
                    {
                        if (!TryCountOps(payload.AsSpan(0, payloadLen), out opCount))
                        {
                            error = "log op batch invalid";
                            return false;
                        }
                    }
                    else if (frameKind == L2LogFrameKind.CleanCommit)
                    {
                        if (payloadLen != 32) { error = "clean commit payload invalid"; return false; }
                        summary.HasCleanCommit = true;
                        summary.LastCleanSource = DecodeSource(payload);
                    }
                    else if (payloadLen != 0)
                    {
                        error = "control frame payload invalid";
                        return false;
                    }
                    summary.FrameCount++;
                    summary.OpCount += opCount;
                    summary.LastLsn = lsn;
                    summary.LastKind = frameKind;
                    summary.HasLastKind = true;
                    expectedLsn++;
                    pos += L2LedgerFormat.LogFrameHeaderSize + payloadLen;
                }
                summary.ValidLength = pos;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>与 TryDecodeOps 同一格式和上限，只计数，不分配 Op 列表。</summary>
        private static bool TryCountOps(ReadOnlySpan<byte> payload, out int count)
        {
            count = 0;
            int p = 0;
            while (p < payload.Length)
            {
                byte code = payload[p++];
                if (code == 0 || code > (byte)L2LogOp.Discard) return false;
                if (p + 4 > payload.Length) return false;
                p += 4;
                var op = (L2LogOp)code;
                if (op == L2LogOp.Insert || op == L2LogOp.Update || op == L2LogOp.Invalidate)
                {
                    if (p + 8 > payload.Length) return false;
                    p += 8;
                }
                if (op == L2LogOp.Insert || op == L2LogOp.Update)
                {
                    if (p + 5 > payload.Length) return false;
                    p += 5;
                }
                else if (op == L2LogOp.RingPush)
                {
                    if (p >= payload.Length) return false;
                    p++;
                }
                count++;
                if (count > L2LedgerFormat.LogMaxOpsPerFrame) return false;
            }
            return count > 0;
        }

        #endregion
    }
}
