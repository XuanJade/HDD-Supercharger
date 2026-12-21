// Copyright (C) 2026 youke1686 (https://github.com/youke1686)
//
// This file is part of FlyDisk.
//
// FlyDisk is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace FlyDisk.Rescue
{
    /// <summary>FD-110：MSiSCSI 服务状态三态。查询异常/拒绝访问/超时都不能当成“已停止”。</summary>
    internal enum RescueServiceState
    {
        Stopped,
        RunningOrPending,
        Unknown,
    }

    internal struct RescueIscsiSessionId
    {
        public ulong AdapterUnique;
        public ulong AdapterSpecific;
        public string Key => $"{AdapterUnique:X16}:{AdapterSpecific:X16}";
    }

    internal sealed class RescueIscsiSession
    {
        public RescueIscsiSessionId Id { get; init; }
        public string Target { get; init; } = string.Empty;
    }

    internal sealed class IscsiCleanupResult
    {
        public bool Skipped { get; set; }
        public int LoggedOut { get; set; }
        public int FailedLogouts { get; set; }
        public int PortalsRemoved { get; set; }
        public string Error { get; set; } = string.Empty;
        public List<string> Messages { get; } = new();
    }

    /// <summary>
    /// FlyDisk 专用 iSCSI 残留清理（与主程序 IscsiInitiator.CleanupStale 同口径）：
    /// 只登出目标名等于配置 IQN（含多盘后缀 -2、-3…）的会话，只注销配置地址/端口及 +0..15 偏移的门户。
    /// 不启动 MSiSCSI 服务，不碰其它程序的 iSCSI 会话/门户。
    /// </summary>
    internal static class IscsiRescue
    {
        private const string ServiceName = "MSiSCSI";
        private const uint ERROR_SUCCESS = 0x00000000;
        private const uint ERROR_INSUFFICIENT_BUFFER = 0x0000007A;
        private const uint ISCSI_ALL_INITIATOR_PORTS = 0xFFFFFFFF;

        private const int MAX_ISCSI_PORTAL_NAME_LEN = 256;
        private const int MAX_ISCSI_PORTAL_ADDRESS_LEN = 256;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ISCSI_TARGET_PORTALW
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MAX_ISCSI_PORTAL_NAME_LEN)]
            public string SymbolicName;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MAX_ISCSI_PORTAL_ADDRESS_LEN)]
            public string Address;

            public ushort Socket;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ISCSI_UNIQUE_SESSION_ID
        {
            public ulong AdapterUnique;
            public ulong AdapterSpecific;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ISCSI_SESSION_INFOW
        {
            public ISCSI_UNIQUE_SESSION_ID SessionId;
            public IntPtr InitiatorName;
            public IntPtr TargetNodeName;
            public IntPtr TargetName;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public byte[]? Isid;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)] public byte[]? Tsid;
            public uint ConnectionCount;
            public IntPtr Connections;
        }

        [DllImport("iscsidsc.dll")]
        private static extern uint LogoutIScsiTarget(ref ISCSI_UNIQUE_SESSION_ID uniqueSessionId);

        [DllImport("iscsidsc.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetIScsiSessionListW(ref uint bufferSize, ref uint sessionCount, IntPtr sessionInfo);

        [DllImport("iscsidsc.dll", CharSet = CharSet.Unicode)]
        private static extern uint RemoveIScsiSendTargetPortalW(string? initiatorInstance, uint initiatorPortNumber,
            ref ISCSI_TARGET_PORTALW portal);

        /// <summary>
        /// FD-110：三态服务查询。只有明确 Stopped 才允许把“没有残留会话”作为放行依据；
        /// 任何异常/拒绝访问/超时/转换中的状态都返回 Unknown 并给出原因。
        /// 只有明确“服务不存在”（InvalidOperationException）才视为未安装=已停止（MSiSCSI 未运行就没有会话）。
        /// </summary>
        public static RescueServiceState QueryServiceState(out string error)
        {
            error = string.Empty;
            try
            {
                using var service = new ServiceController(ServiceName);
                ServiceControllerStatus status = service.Status;
                RescueServiceState state = ClassifyServiceStatus(status);
                if (state == RescueServiceState.Unknown)
                    error = "MSiSCSI 服务处于过渡/未知状态：" + status;
                return state;
            }
            catch (InvalidOperationException)
            {
                // ServiceController 对“服务未安装”抛 InvalidOperationException：没有 MSiSCSI = 没有其会话。
                return RescueServiceState.Stopped;
            }
            catch (Exception ex)
            {
                error = $"查询 MSiSCSI 服务状态失败（{ex.GetType().Name}）：{ex.Message}";
                return RescueServiceState.Unknown;
            }
        }

        public static bool IsServiceRunning() => QueryServiceState(out _) == RescueServiceState.RunningOrPending;

        /// <summary>FD-110：服务状态三态分类（纯函数，可自检）。停止中/暂停中都不能冒充已停止。</summary>
        internal static RescueServiceState ClassifyServiceStatus(ServiceControllerStatus status)
        {
            if (status == ServiceControllerStatus.Stopped) return RescueServiceState.Stopped;
            if (status == ServiceControllerStatus.Running ||
                status == ServiceControllerStatus.StartPending ||
                status == ServiceControllerStatus.ContinuePending ||
                status == ServiceControllerStatus.Paused ||
                status == ServiceControllerStatus.PausePending)
                return RescueServiceState.RunningOrPending;
            return RescueServiceState.Unknown;
        }

        /// <summary>
        /// 枚举目标名匹配 FlyDisk IQN（含 -2、-3 等后缀）的活动会话。
        /// 服务未运行或查询失败时返回空表，error 给出原因（服务未运行不算错误）。
        /// </summary>
        public static List<RescueIscsiSession> EnumerateMatchingSessions(string iqn, out string error)
        {
            error = string.Empty;
            var result = new List<RescueIscsiSession>();
            if (string.IsNullOrWhiteSpace(iqn)) return result;
            RescueServiceState serviceState = QueryServiceState(out string serviceError);
            if (serviceState == RescueServiceState.Stopped) return result;
            if (serviceState != RescueServiceState.RunningOrPending)
            {
                error = serviceError.Length > 0 ? serviceError : "MSiSCSI 服务状态未知，拒绝当作无会话";
                return result;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            uint bufferSize = 0;
            uint sessionCount = 0;
            uint rc = GetIScsiSessionListW(ref bufferSize, ref sessionCount, IntPtr.Zero);
            if (rc == ERROR_SUCCESS) return result;
            if (rc != ERROR_INSUFFICIENT_BUFFER || bufferSize == 0)
            {
                error = $"GetIScsiSessionListW 探测失败，rc=0x{rc:X8}";
                return result;
            }

            int structSize = Marshal.SizeOf<ISCSI_SESSION_INFOW>();
            IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize + structSize);
            try
            {
                sessionCount = bufferSize / (uint)structSize;
                rc = GetIScsiSessionListW(ref bufferSize, ref sessionCount, buffer);
                if (rc != ERROR_SUCCESS)
                {
                    error = $"GetIScsiSessionListW 读取失败，rc=0x{rc:X8}";
                    return result;
                }

                for (uint i = 0; i < sessionCount; i++)
                {
                    ISCSI_SESSION_INFOW info =
                        Marshal.PtrToStructure<ISCSI_SESSION_INFOW>(IntPtr.Add(buffer, (int)i * structSize));
                    string nodeName = ReadUni(info.TargetNodeName);
                    string targetName = ReadUni(info.TargetName);
                    if (!IsKnownTargetName(targetName, iqn) && !IsKnownTargetName(nodeName, iqn)) continue;

                    var id = new RescueIscsiSessionId
                    {
                        AdapterUnique = info.SessionId.AdapterUnique,
                        AdapterSpecific = info.SessionId.AdapterSpecific,
                    };
                    if (!seen.Add(id.Key)) continue;
                    result.Add(new RescueIscsiSession
                    {
                        Id = id,
                        Target = targetName.Length > 0 ? targetName : nodeName,
                    });
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return result;
        }

        public static IscsiCleanupResult Cleanup(string iqn, string address, int port)
        {
            var result = new IscsiCleanupResult();
            if (string.IsNullOrWhiteSpace(iqn) || string.IsNullOrWhiteSpace(address))
            {
                result.Error = "配置中的 iSCSI IQN 或地址为空";
                return result;
            }

            RescueServiceState serviceState = QueryServiceState(out string serviceError);
            if (serviceState == RescueServiceState.Stopped)
            {
                result.Skipped = true;
                return result;
            }
            if (serviceState != RescueServiceState.RunningOrPending)
            {
                result.Error = serviceError.Length > 0 ? serviceError : "MSiSCSI 服务状态未知，已拒绝清理";
                return result;
            }

            List<RescueIscsiSession> sessions = EnumerateMatchingSessions(iqn, out string listError);
            if (listError.Length > 0)
            {
                // FD-110：会话枚举失败/未知时不得继续登出或撤门户。
                result.Error = listError;
                return result;
            }

            foreach (RescueIscsiSession session in sessions)
            {
                ISCSI_UNIQUE_SESSION_ID id = new()
                {
                    AdapterUnique = session.Id.AdapterUnique,
                    AdapterSpecific = session.Id.AdapterSpecific,
                };
                try
                {
                    uint rc = LogoutIScsiTarget(ref id);
                    if (rc == ERROR_SUCCESS)
                    {
                        result.LoggedOut++;
                        result.Messages.Add($"已登出会话 {session.Id.Key}（{session.Target}）");
                    }
                    else
                    {
                        result.FailedLogouts++;
                        result.Messages.Add($"登出会话 {session.Id.Key}（{session.Target}）失败，rc=0x{rc:X8}");
                    }
                }
                catch (Exception ex)
                {
                    result.FailedLogouts++;
                    result.Messages.Add($"登出会话 {session.Id.Key} 异常：{ex.Message}");
                }
            }

            for (int offset = 0; offset < 16; offset++)
            {
                int socket = port + offset;
                if (socket < 1 || socket > 65535) continue;
                ISCSI_TARGET_PORTALW portal = new()
                {
                    SymbolicName = "FlyDisk",
                    Address = address,
                    Socket = (ushort)socket,
                };
                try
                {
                    uint rc = RemoveIScsiSendTargetPortalW(null, ISCSI_ALL_INITIATOR_PORTS, ref portal);
                    if (rc == ERROR_SUCCESS)
                    {
                        result.PortalsRemoved++;
                    }
                }
                catch (Exception ex)
                {
                    result.Messages.Add($"移除门户 {address}:{socket} 异常：{ex.Message}");
                }
            }

            return result;
        }

        /// <summary>目标名是否属于该 IQN（含多盘会话的 -2、-3… 后缀）</summary>
        internal static bool IsKnownTargetName(string candidate, string iqn)
        {
            if (candidate.Length == 0 || string.IsNullOrWhiteSpace(iqn)) return false;
            if (string.Equals(candidate, iqn, StringComparison.OrdinalIgnoreCase)) return true;
            if (candidate.Length <= iqn.Length + 1) return false;
            if (!candidate.StartsWith(iqn + "-", StringComparison.OrdinalIgnoreCase)) return false;
            return int.TryParse(candidate.Substring(iqn.Length + 1), out int index) && index >= 2;
        }

        private static string ReadUni(IntPtr p) =>
            p == IntPtr.Zero ? string.Empty : (Marshal.PtrToStringUni(p) ?? string.Empty);
    }
}
