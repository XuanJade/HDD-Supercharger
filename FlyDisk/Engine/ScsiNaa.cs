// Copyright (C) 2026 youke1686
// This file is part of FlyDisk (GPL-3.0-or-later).
using System;
using System.Security.Cryptography;
using System.Text;
using SCSI;

namespace FlyDisk.Engine
{
    /// <summary>FD-023：为每块源盘生成稳定、跨盘不同的 NAA 6 (Registered Extended, 16 byte) 标识。</summary>
    public static class ScsiNaa
    {
        /// <summary>以源盘身份（厂商/产品/序列号/容量/扇区）和 target IQN 派生。相同盘重连稳定，多盘后缀不同。</summary>
        public static byte[] FromIdentity(string targetName, BlockSourceInfo info)
        {
            if (info == null) throw new ArgumentNullException(nameof(info));
            string seed = string.Join("\n", targetName ?? string.Empty, info.VendorId ?? string.Empty,
                info.ProductId ?? string.Empty, info.SerialNumber ?? string.Empty, info.Model ?? string.Empty,
                info.FirmwareRevision ?? string.Empty, info.SizeBytes.ToString(), info.BytesPerSector.ToString());
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
            byte[] identifier = new byte[16];
            Array.Copy(hash, identifier, identifier.Length);
            identifier[0] = (byte)((identifier[0] & 0x0F) | 0x60); // NAA type 6 (Registered Extended)
            return identifier;
        }

        public static IdentificationDescriptor Descriptor(string targetName, BlockSourceInfo info)
            => new(IdentifierTypeName.NAA, FromIdentity(targetName, info));
    }
}