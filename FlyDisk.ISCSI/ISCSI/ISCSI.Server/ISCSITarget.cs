/* Copyright (C) 2012-2024 Tal Aloni <tal.aloni.il@gmail.com>. All rights reserved.
 * 
 * You can redistribute this program and/or modify it under the terms of
 * the GNU Lesser Public License as published by the Free Software Foundation,
 * either version 3 of the License, or (at your option) any later version.
 */
using DiskAccessLibrary;
using SCSI;
using System;
using System.Collections.Generic;
using System.Net;
using Utilities;

namespace ISCSI.Server
{
    public class ISCSITarget : SCSITargetInterface
    {
        private string m_targetName; // ISCSI name
        private SCSITargetInterface m_target;
        // FlyDisk 增量（W8.4）：可选单向 CHAP 配置（默认关闭，保持库兼容）
        private readonly object m_chapLock = new object();
        private bool m_requireChap;
        private string m_chapUsername = String.Empty;
        private string m_chapSecret = String.Empty;
        // SCSI events:
        public event EventHandler<StandardInquiryEventArgs> OnStandardInquiry;
        public event EventHandler<UnitSerialNumberInquiryEventArgs> OnUnitSerialNumberInquiry;
        public event EventHandler<DeviceIdentificationInquiryEventArgs> OnDeviceIdentificationInquiry;
        // iSCSI events:
        public event EventHandler<AuthorizationRequestArgs> OnAuthorizationRequest;
        public event EventHandler<TextRequestArgs> OnTextRequest;
        public event EventHandler<SessionTerminationArgs> OnSessionTermination;

        public ISCSITarget(string targetName, List<Disk> disks) : this(targetName, new VirtualSCSITarget(disks))
        {
        }

        /// <summary>
        /// 把 Caching 页的 WCE 透传给内层 <see cref="VirtualSCSITarget"/>。
        /// FlyDisk 增量：写透传时保持 false；W6-2 开写回后由 TargetService 置 true。
        /// </summary>
        public bool WriteCacheEnabled
        {
            // FD-107：包装层 ScsiParallelTarget 也实现同一可选能力接口；不能只认 VirtualSCSITarget，
            // 否则设置静默无效（WCE=0）而写回模式仍依赖 FLUSH 等写。
            get { return (m_target as IWriteCacheControllable)?.WriteCacheEnabled ?? false; }
            set { if (m_target is IWriteCacheControllable controllable) controllable.WriteCacheEnabled = value; }
        }

        public ISCSITarget(string targetName, SCSITargetInterface scsiTarget)
        {
            m_targetName = targetName;
            m_target = scsiTarget;
            m_target.OnStandardInquiry += new EventHandler<StandardInquiryEventArgs>(Target_OnStandardInquiry);
            m_target.OnDeviceIdentificationInquiry += new EventHandler<DeviceIdentificationInquiryEventArgs>(Target_OnDeviceIdentificationInquiry);
            m_target.OnUnitSerialNumberInquiry += new EventHandler<UnitSerialNumberInquiryEventArgs>(Target_OnUnitSerialNumberInquiry);
        }

        /// <summary>
        /// FlyDisk 增量（W8.4）：为本次目标启用单向 CHAP（RFC 3720 §11.1.4，算法 5 = MD5）。
        /// 未调用本方法时 CHAP 关闭，登录行为与上游一致。
        /// 用户名 / 密钥只保存在内存中，不落任何日志。
        /// </summary>
        public void SetChapAuthentication(string username, string secret)
        {
            if (String.IsNullOrEmpty(username))
            {
                throw new ArgumentException("CHAP username must not be empty", nameof(username));
            }
            if (String.IsNullOrEmpty(secret))
            {
                throw new ArgumentException("CHAP secret must not be empty", nameof(secret));
            }
            if (username.IndexOf('\0') >= 0 || username.IndexOf('=') >= 0)
            {
                throw new ArgumentException("CHAP username must not contain NUL or '='", nameof(username));
            }
            if (secret.IndexOf('\0') >= 0)
            {
                throw new ArgumentException("CHAP secret must not contain NUL", nameof(secret));
            }
            lock (m_chapLock)
            {
                m_chapUsername = username;
                m_chapSecret = secret;
                m_requireChap = true;
            }
        }

        /// <summary>FlyDisk 增量（W8.4）：关闭 CHAP（恢复默认登录行为）。</summary>
        public void ClearChapAuthentication()
        {
            lock (m_chapLock)
            {
                m_requireChap = false;
                m_chapUsername = String.Empty;
                m_chapSecret = String.Empty;
            }
        }

        /// <summary>FlyDisk 增量（W8.4）：是否要求发起端通过 CHAP 认证（默认 false）。</summary>
        public bool RequireChap
        {
            get
            {
                lock (m_chapLock)
                {
                    return m_requireChap;
                }
            }
        }

        /// <summary>FlyDisk 增量（W8.4）：CHAP 用户名（未启用时为空字符串）。</summary>
        public string ChapUsername
        {
            get
            {
                lock (m_chapLock)
                {
                    return m_chapUsername;
                }
            }
        }

        /// <summary>FlyDisk 增量（W8.4）：CHAP 密钥（未启用时为空字符串；不要在日志中输出）。</summary>
        public string ChapSecret
        {
            get
            {
                lock (m_chapLock)
                {
                    return m_chapSecret;
                }
            }
        }

        /// <summary>FlyDisk 增量（W8.4）：供 ISCSIServer 一次读取一致的 CHAP 配置快照。</summary>
        internal bool TryGetChapCredentials(out string username, out string secret)
        {
            lock (m_chapLock)
            {
                if (!m_requireChap || String.IsNullOrEmpty(m_chapUsername) || String.IsNullOrEmpty(m_chapSecret))
                {
                    username = null;
                    secret = null;
                    return false;
                }
                username = m_chapUsername;
                secret = m_chapSecret;
                return true;
            }
        }

        public void QueueCommand(byte[] commandBytes, LUNStructure lun, byte[] data, object task, OnCommandCompleted OnCommandCompleted)
        {
            m_target.QueueCommand(commandBytes, lun, data, task, OnCommandCompleted);
        }

        public SCSIStatusCodeName ExecuteCommand(byte[] commandBytes, LUNStructure lun, byte[] data, out byte[] response)
        {
            return m_target.ExecuteCommand(commandBytes, lun, data, out response);
        }

        public void Target_OnStandardInquiry(object sender, StandardInquiryEventArgs args)
        {
            args.Data.VersionDescriptors.Add(VersionDescriptorName.iSCSI);
            // To be thread-safe we must capture the delegate reference first
            EventHandler<StandardInquiryEventArgs> handler = OnStandardInquiry;
            if (handler != null)
            {
                handler(this, args);
            }
        }

        void Target_OnUnitSerialNumberInquiry(object sender, UnitSerialNumberInquiryEventArgs args)
        {
            // To be thread-safe we must capture the delegate reference first
            EventHandler<UnitSerialNumberInquiryEventArgs> handler = OnUnitSerialNumberInquiry;
            if (handler != null)
            {
                handler(this, args);
            }
        }

        public void Target_OnDeviceIdentificationInquiry(object sender, DeviceIdentificationInquiryEventArgs args)
        {
            // ISCSI identifier is needed for WinPE to pick up the disk during boot (after iPXE's sanhook)
            args.Page.IdentificationDescriptorList.Add(IdentificationDescriptor.GetSCSINameStringIdentifier(m_targetName));
            // To be thread-safe we must capture the delegate reference first
            EventHandler<DeviceIdentificationInquiryEventArgs> handler = OnDeviceIdentificationInquiry;
            if (handler != null)
            {
                handler(this, args);
            }
        }

        internal bool AuthorizeInitiator(string initiatorName, ulong isid, IPEndPoint initiatorEndPoint)
        {
            // To be thread-safe we must capture the delegate reference first
            EventHandler<AuthorizationRequestArgs> handler = OnAuthorizationRequest;
            if (handler != null)
            {
                AuthorizationRequestArgs args = new AuthorizationRequestArgs(initiatorName, isid, initiatorEndPoint);
                handler(this, args);
                return args.Accept;
            }
            return true;
        }

        internal List<KeyValuePair<string, string>> GetTextResponse(KeyValuePairList<string, string> requestParameters)
        {
            EventHandler<TextRequestArgs> handler = OnTextRequest;
            if (handler != null)
            {
                TextRequestArgs args = new TextRequestArgs(requestParameters);
                handler(this, args);
                return args.ResponseParaemeters;
            }
            return new List<KeyValuePair<string, string>>();
        }

        internal void NotifySessionTermination(string initiatorName, ulong isid, SessionTerminationReason reason)
        {
            EventHandler<SessionTerminationArgs> handler = OnSessionTermination;
            if (handler != null)
            {
                SessionTerminationArgs args = new SessionTerminationArgs(initiatorName, isid, reason);
                handler(this, args);
            }
        }

        public string TargetName
        {
            get
            {
                return m_targetName;
            }
        }

        public SCSITargetInterface SCSITarget
        {
            get
            {
                return m_target;
            }
        }
    }
}
