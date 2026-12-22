/* Copyright (C) 2012-2024 Tal Aloni <tal.aloni.il@gmail.com>. All rights reserved.
 * 
 * You can redistribute this program and/or modify it under the terms of
 * the GNU Lesser Public License as published by the Free Software Foundation,
 * either version 3 of the License, or (at your option) any later version.
 */
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using SCSI;
using Utilities;

namespace ISCSI.Client
{
    public partial class ISCSIClient
    {
        private static readonly int DefaultResponseTimeoutInMilliseconds = 5000;

        private ConnectionParameters m_connection = new ConnectionParameters();

        private string m_initiatorName;
        // FlyDisk 增量（W8.4）：可选 CHAP 凭据（默认均未设置 -> 行为与上游完全一致）
        private string m_chapUsername;
        private string m_chapSecret;
        private IPAddress m_targetAddress;
        private int m_targetPort;
        private int m_responseTimeoutInMilliseconds;
        private bool m_isConnected;
        private Socket m_clientSocket;
        
        private object m_incomingQueueLock = new object();
        private List<ISCSIPDU> m_incomingQueue = new List<ISCSIPDU>();
        private EventWaitHandle m_incomingQueueEventHandle = new EventWaitHandle(false, EventResetMode.AutoReset);

        public static object m_logSyncLock = new object();
        private static FileStream m_logFile = null;

        public ISCSIClient(string initiatorName)
        {
            m_initiatorName = initiatorName;
        }

        /// <summary>FlyDisk 增量（W8.4）：构造时同时配置可选的单向 CHAP 凭据（用户名 + 密钥）。</summary>
        public ISCSIClient(string initiatorName, string chapUsername, string chapSecret) : this(initiatorName)
        {
            SetChapAuthentication(chapUsername, chapSecret);
        }

        /// <summary>
        /// FlyDisk 增量（W8.4）：配置 CHAP 用户名 / 密钥。未调用时（或两者均为空）保持原有 AuthMethod=None 行为。
        /// 凭据只保存在内存中，不会被写入日志。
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
            m_chapUsername = username;
            m_chapSecret = secret;
        }

        /// <summary>FlyDisk 增量（W8.4）：关闭 CHAP（恢复 AuthMethod=None 的默认行为）。</summary>
        public void ClearChapAuthentication()
        {
            m_chapUsername = null;
            m_chapSecret = null;
        }

        /// <summary>FlyDisk 增量（W8.4）：CHAP 用户名（未配置时为 null）。</summary>
        public string ChapUsername
        {
            get { return m_chapUsername; }
            set { m_chapUsername = value; }
        }

        /// <summary>FlyDisk 增量（W8.4）：是否已配置完整的 CHAP 凭据。</summary>
        public bool IsChapEnabled
        {
            get { return !String.IsNullOrEmpty(m_chapUsername) && !String.IsNullOrEmpty(m_chapSecret); }
        }

        public bool Connect(IPAddress targetAddress, int targetPort)
        {
            return Connect(targetAddress, targetPort, DefaultResponseTimeoutInMilliseconds);
        }

        public bool Connect(IPAddress targetAddress, int targetPort, int responseTimeoutInMilliseconds)
        {
            m_targetAddress = targetAddress;
            m_targetPort = targetPort;
            m_responseTimeoutInMilliseconds = responseTimeoutInMilliseconds;
            if (!m_isConnected)
            {
                m_clientSocket = new Socket(m_targetAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                m_clientSocket.NoDelay = true;
                try
                {
                    m_clientSocket.Connect(m_targetAddress, m_targetPort);
                }
                catch (SocketException)
                {
                    return false;
                }
                ConnectionState state = new ConnectionState();
                ISCSIConnectionReceiveBuffer buffer = state.ReceiveBuffer;
                m_clientSocket.BeginReceive(buffer.Buffer, buffer.WriteOffset, buffer.AvailableLength, SocketFlags.None, new AsyncCallback(OnClientSocketReceive), state);
                m_isConnected = true;
            }
            return m_isConnected;
        }

        public void Disconnect()
        {
            if (m_isConnected)
            {
                m_clientSocket.Disconnect(false);
                m_isConnected = false;
            }
        }

        /// <param name="targetName">Set to null for discovery session</param>
        public bool Login(string targetName)
        {
            return Login(targetName, null, null, null);
        }

        /// <param name="targetName">Set to null for discovery session</param>
        protected internal bool Login(string targetName, ulong? isid, ushort? tsih, ushort? cid)
        {
            if (!m_isConnected)
            {
                throw new InvalidOperationException("iSCSI client is not connected");
            }

            // FlyDisk 增量（W8.4）：可选 CHAP 凭据校验；未配置时 useChap=false，后续流程与上游完全一致
            bool useChap = !String.IsNullOrEmpty(m_chapUsername) || !String.IsNullOrEmpty(m_chapSecret);
            if (useChap && (String.IsNullOrEmpty(m_chapUsername) || String.IsNullOrEmpty(m_chapSecret)))
            {
                throw new InvalidOperationException("CHAP authentication requires both ChapUsername and ChapSecret");
            }
            m_connection.Session = new ISCSISession();
            m_connection.Session.ISID = isid ?? ClientHelper.GetRandomISID();
            m_connection.Session.TSIH = tsih ?? 0; // 0 is used on the first connection for a new session
            m_connection.CID = cid ?? m_connection.Session.GetNextCID();
            m_connection.ChapUsername = useChap ? m_chapUsername : null;
            m_connection.ChapSecret = useChap ? m_chapSecret : null;
            // p.s. It's possible to perform a single stage login (stage 1 to stage 3, tested against Microsoft iSCSI Target v3.1)
            LoginRequestPDU request = ClientHelper.GetFirstStageLoginRequest(m_initiatorName, targetName, m_connection);
            SendPDU(request);
            LoginResponsePDU response = WaitForPDU<LoginResponsePDU>(request.InitiatorTaskTag);
            if (response != null && response.Status == LoginResponseStatusName.Success)
            {
                m_connection.Session.TSIH = response.TSIH;
                // Status numbering starts with the Login response to the first Login request of the connection
                m_connection.StatusNumberingStarted = true;
                m_connection.ExpStatSN = response.StatSN + 1;

                if (useChap && ClientHelper.IsChapSelected(response))
                {
                    // FlyDisk 增量（W8.4）：RFC 3720 单向 CHAP 三轮交换（CHAP_A -> 挑战 -> CHAP_N/CHAP_R）
                    LoginResponsePDU authenticatedResponse;
                    if (!PerformChapAuthentication(response, out authenticatedResponse))
                    {
                        return false;
                    }
                    response = authenticatedResponse;
                }

                if (response.Transit && response.NextStage == 3)
                {
                    // 目标直接把登录收尾（单阶段登录）
                    KeyValuePairList<string, string> finalLoginParameters = KeyValuePairUtils.GetKeyValuePairList(response.LoginParametersText);
                    ClientHelper.UpdateOperationalParameters(finalLoginParameters, m_connection);
                    return true;
                }

                request = ClientHelper.GetSecondStageLoginRequest(response, m_connection, targetName == null);
                SendPDU(request);
                response = WaitForPDU<LoginResponsePDU>(request.InitiatorTaskTag);
                if (response != null && response.Status == LoginResponseStatusName.Success)
                {
                    KeyValuePairList<string, string> loginParameters = KeyValuePairUtils.GetKeyValuePairList(response.LoginParametersText);
                    ClientHelper.UpdateOperationalParameters(loginParameters, m_connection);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// FlyDisk 增量（W8.4）：执行 CHAP 交换。targetResponse 是第一个 Login Response
        /// （AuthMethod=CHAP，或已带 CHAP_A/CHAP_I/CHAP_C 的合并形式）。
        /// 成功后 authenticatedResponse 为目标的 CHAP 成功响应（CSG=0,NSG=1,T=1）。
        /// </summary>
        private bool PerformChapAuthentication(LoginResponsePDU targetResponse, out LoginResponsePDU authenticatedResponse)
        {
            authenticatedResponse = null;
            LoginResponsePDU challengeResponse = targetResponse;
            if (!ClientHelper.ContainsChapChallenge(challengeResponse))
            {
                LoginRequestPDU algorithmRequest = ClientHelper.GetChapAlgorithmRequest(m_connection);
                SendPDU(algorithmRequest);
                challengeResponse = WaitForPDU<LoginResponsePDU>(algorithmRequest.InitiatorTaskTag);
                if (challengeResponse == null || challengeResponse.Status != LoginResponseStatusName.Success)
                {
                    return false;
                }
            }

            LoginRequestPDU responseRequest = ClientHelper.GetChapResponseRequest(challengeResponse, m_connection);
            if (responseRequest == null)
            {
                return false;
            }
            SendPDU(responseRequest);
            LoginResponsePDU finalResponse = WaitForPDU<LoginResponsePDU>(responseRequest.InitiatorTaskTag);
            if (finalResponse == null || finalResponse.Status != LoginResponseStatusName.Success)
            {
                return false;
            }
            authenticatedResponse = finalResponse;
            return true;
        }

        public bool Logout()
        {
            if (!m_isConnected)
            {
                throw new InvalidOperationException("iSCSI client is not connected");
            }

            if (m_connection.Session == null)
            {
                throw new InvalidOperationException("A login session must be successfully established before attempting to logout");
            }

            LogoutRequestPDU request = ClientHelper.GetLogoutRequest(m_connection);
            SendPDU(request);
            LogoutResponsePDU response = WaitForPDU<LogoutResponsePDU>(request.InitiatorTaskTag);
            return (response != null && response.Response == LogoutResponse.ClosedSuccessfully);
        }

        public List<string> ListTargets()
        {
            if (!m_isConnected)
            {
                throw new InvalidOperationException("iSCSI client is not connected");
            }

            if (m_connection.Session == null)
            {
                throw new InvalidOperationException("A login session must be successfully established before attempting to list targets");
            }

            TextRequestPDU request = ClientHelper.GetSendTargetsRequest(m_connection);
            SendPDU(request);
            TextResponsePDU response = WaitForPDU<TextResponsePDU>(request.InitiatorTaskTag);
            if (response != null && response.Final)
            {
                KeyValuePairList<string, string> entries = KeyValuePairUtils.GetKeyValuePairList(response.Text);
                List<string> result = new List<string>();
                foreach(KeyValuePair<string, string> entry in entries)
                {
                    if (entry.Key == "TargetName")
                    {
                        result.Add(entry.Value);
                    }
                }
                return result;
            }
            return null;
        }

        public List<ushort> GetLUNList()
        {
            if (!m_isConnected)
            {
                throw new InvalidOperationException("iSCSI client is not connected");
            }

            if (m_connection.Session == null)
            {
                throw new InvalidOperationException("A login session must be successfully established before attempting to retrieve LUN list");
            }

            SCSICommandPDU reportLUNs = ClientHelper.GetReportLUNsCommand(m_connection, ReportLUNsParameter.MinimumAllocationLength);
            SendPDU(reportLUNs);
            SCSIDataInPDU data = WaitForPDU<SCSIDataInPDU>(reportLUNs.InitiatorTaskTag);
            if (data != null && data.StatusPresent && data.Status == SCSIStatusCodeName.Good)
            {
                uint requiredAllocationLength = ReportLUNsParameter.GetRequiredAllocationLength(data.Data);
                if (requiredAllocationLength > ReportLUNsParameter.MinimumAllocationLength)
                {
                    reportLUNs = ClientHelper.GetReportLUNsCommand(m_connection, requiredAllocationLength);
                    m_clientSocket.Send(reportLUNs.GetBytes());
                    data = WaitForPDU<SCSIDataInPDU>(reportLUNs.InitiatorTaskTag);

                    if (data == null || !data.StatusPresent || data.Status != SCSIStatusCodeName.Good)
                    {
                        return null;
                    }
                }

                ReportLUNsParameter parameter = new ReportLUNsParameter(data.Data);
                List<ushort> result = new List<ushort>();
                foreach(LUNStructure lun in parameter.LUNList)
                {
                    if (lun.IsSingleLevelLUN)
                    {
                        result.Add(lun);
                    }
                }
                return result;
                
            }
            return null;
        }

        /// <returns>Capacity in bytes</returns>
        public ulong ReadCapacity(ushort LUN, out int bytesPerSector)
        {
            if (!m_isConnected)
            {
                throw new InvalidOperationException("iSCSI client is not connected");
            }

            if (m_connection.Session == null)
            {
                throw new InvalidOperationException("A login session must be successfully established before attempting to send SCSI commands");
            }

            SCSICommandPDU readCapacity = ClientHelper.GetReadCapacity10Command(m_connection, LUN);
            SendPDU(readCapacity);
            // SCSIResponsePDU with CheckCondition could be returned in case of an error
            SCSIDataInPDU data = WaitForPDU<SCSIDataInPDU>(readCapacity.InitiatorTaskTag);
            if (data != null && data.StatusPresent && data.Status == SCSIStatusCodeName.Good)
            {
                ReadCapacity10Parameter capacity = new ReadCapacity10Parameter(data.Data);
                if (capacity.ReturnedLBA != 0xFFFFFFFF)
                {
                    bytesPerSector = (int)capacity.BlockLengthInBytes;
                    return (ulong)(capacity.ReturnedLBA + 1) * capacity.BlockLengthInBytes;
                }

                readCapacity = ClientHelper.GetReadCapacity16Command(m_connection, LUN);
                m_clientSocket.Send(readCapacity.GetBytes());
                data = WaitForPDU<SCSIDataInPDU>(readCapacity.InitiatorTaskTag);
                if (data != null && data.StatusPresent && data.Status == SCSIStatusCodeName.Good)
                {
                    ReadCapacity16Parameter capacity16 = new ReadCapacity16Parameter(data.Data);
                    bytesPerSector = (int)capacity16.BlockLengthInBytes;
                    return (ulong)(capacity16.ReturnedLBA + 1) * capacity16.BlockLengthInBytes;
                }
            }

            bytesPerSector = 0;
            return 0;
        }

        public byte[] Read(ushort LUN, ulong sectorIndex, uint sectorCount, int bytesPerSector)
        {
            if (!m_isConnected)
            {
                throw new InvalidOperationException("iSCSI client is not connected");
            }

            if (m_connection.Session == null)
            {
                throw new InvalidOperationException("A login session must be successfully established before attempting to send SCSI commands");
            }

            SCSICommandPDU readCommand = ClientHelper.GetRead16Command(m_connection, LUN, sectorIndex, sectorCount, bytesPerSector);
            SendPDU(readCommand);
            // RFC 3720: Data payload is associated with a specific SCSI command through the Initiator Task Tag
            SCSIDataInPDU data = WaitForPDU<SCSIDataInPDU>(readCommand.InitiatorTaskTag);
            long expectedLength = (long)sectorCount * bytesPerSector;
            if (expectedLength > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(sectorCount));
            byte[] result = new byte[(int)expectedLength];
            int bytesReceived = 0;
            while (data != null)
            {
                // FD-167：Data-In 短读/越界不能留下零填充的“成功整块”。
                uint segmentOffset = data.BufferOffset;
                uint segmentLength = data.DataSegmentLength;
                if (segmentOffset > (uint)result.Length || segmentLength > (uint)result.Length - segmentOffset)
                    return null;
                Array.Copy(data.Data, 0, result, (int)segmentOffset, (int)segmentLength);
                bytesReceived += (int)segmentLength;
                if (data.StatusPresent)
                {
                    break;
                }
                data = WaitForPDU<SCSIDataInPDU>(readCommand.InitiatorTaskTag);
            }
            if (data != null && data.Status == SCSIStatusCodeName.Good && bytesReceived == result.Length)
            {
                return result;
            }
            else
            {
                return null;
            }
        }

        public bool Write(ushort LUN, ulong sectorIndex, byte[] data, int bytesPerSector)
        {
            if (!m_isConnected)
            {
                throw new InvalidOperationException("iSCSI client is not connected");
            }

            if (m_connection.Session == null)
            {
                throw new InvalidOperationException("A login session must be successfully established before attempting to send SCSI commands");
            }

            SCSICommandPDU writeCommand = ClientHelper.GetWrite16Command(m_connection, LUN, sectorIndex, data, bytesPerSector);
            SendPDU(writeCommand);
            ISCSIPDU response = WaitForPDU(writeCommand.InitiatorTaskTag);
            while (response is ReadyToTransferPDU)
            {
                List<SCSIDataOutPDU> requestedData = ClientHelper.GetWriteData(m_connection, LUN, sectorIndex, data, bytesPerSector, (ReadyToTransferPDU)response);
                foreach (SCSIDataOutPDU dataOut in requestedData)
                {
                    SendPDU(dataOut);
                }
                response = WaitForPDU(writeCommand.InitiatorTaskTag);
            }

            if (response is SCSIResponsePDU)
            {
                if (((SCSIResponsePDU)response).Status == SCSIStatusCodeName.Good)
                {
                    return true;
                }
            }
            return false;
        }

        public bool PingTarget()
        {
            return PingTarget(new byte[0]);
        }

        public bool PingTarget(byte[] pingData)
        {
            return PingTarget(pingData, out _);
        }

        public bool PingTarget(byte[] pingData, out byte[] replyData)
        {
            if (!m_isConnected)
            {
                throw new InvalidOperationException("iSCSI client is not connected");
            }

            if (m_connection.Session == null)
            {
                throw new InvalidOperationException("A login session must be successfully established before attempting to ping target");
            }

            if (pingData.Length > m_connection.TargetMaxRecvDataSegmentLength)
            {
                throw new InvalidOperationException($"Attempted to send {pingData.Length} bytes which exceed the maximum allowed by the target ({m_connection.TargetMaxRecvDataSegmentLength})");
            }

            if (pingData.Length > m_connection.InitiatorMaxRecvDataSegmentLength)
            {
                throw new InvalidOperationException($"Attempted to request {pingData.Length} bytes which exceed the maximum allowed by the initiator ({m_connection.InitiatorMaxRecvDataSegmentLength})");
            }

            NOPOutPDU request = ClientHelper.GetPingRequest(m_connection);
            request.Data = pingData;
            SendPDU(request);
            NOPInPDU response = WaitForPDU<NOPInPDU>(request.InitiatorTaskTag);
            replyData = response?.Data;
            return response != null;
        }

        private void OnClientSocketReceive(IAsyncResult ar)
        {
            // FD-167：异步接收回调里任何未处理异常都会终结进程；统一兜底并标记断线。
            try
            {
                OnClientSocketReceiveCore(ar);
            }
            catch (Exception ex)
            {
                m_isConnected = false;
                Log("[ReceiveCallback] unexpected exception: " + ex);
            }
        }

        private void OnClientSocketReceiveCore(IAsyncResult ar)
        {
            ConnectionState state = (ConnectionState)ar.AsyncState;

            int numberOfBytesReceived = 0;
            try
            {
                numberOfBytesReceived = m_clientSocket.EndReceive(ar);
            }
            catch (ArgumentException) // The IAsyncResult object was not returned from the corresponding synchronous method on this class.
            {
                m_isConnected = false;
                return;
            }
            catch (ObjectDisposedException)
            {
                Log("[ReceiveCallback] EndReceive ObjectDisposedException");
                m_isConnected = false;
                return;
            }
            catch (SocketException ex)
            {
                Log("[ReceiveCallback] EndReceive SocketException: " + ex.Message);
                m_isConnected = false;
                return;
            }

            if (numberOfBytesReceived == 0)
            {
                m_isConnected = false;
            }
            else
            {
                ISCSIConnectionReceiveBuffer buffer = state.ReceiveBuffer;
                buffer.SetNumberOfBytesReceived(numberOfBytesReceived);
                ProcessConnectionBuffer(state);

                try
                {
                    m_clientSocket.BeginReceive(buffer.Buffer, buffer.WriteOffset, buffer.AvailableLength, SocketFlags.None, new AsyncCallback(OnClientSocketReceive), state);
                }
                catch (ObjectDisposedException)
                {
                    m_isConnected = false;
                    Log("[ReceiveCallback] BeginReceive ObjectDisposedException");
                }
                catch (SocketException ex)
                {
                    m_isConnected = false;
                    Log("[ReceiveCallback] BeginReceive SocketException: " + ex.Message);
                }
            }
        }

        private void ProcessConnectionBuffer(ConnectionState state)
        {
            ISCSIConnectionReceiveBuffer buffer = state.ReceiveBuffer;
            while (buffer.HasCompletePDU())
            {
                ISCSIPDU pdu = null;
                try
                {
                    pdu = buffer.DequeuePDU();
                }
                catch (Exception)
                {
                    throw;
                }

                if (pdu.GetType() == typeof(ISCSIPDU))
                {
                    throw new Exception("Unsupported");
                }
                else
                {
                    ProcessPDU(pdu, state);
                }
            }
        }

        private void ProcessPDU(ISCSIPDU pdu, ConnectionState state)
        {
            if (pdu is NOPInPDU)
            {
                if (((NOPInPDU)pdu).TargetTransferTag != 0xFFFFFFFF)
                {
                    // Send NOP-OUT
                    NOPOutPDU response = ClientHelper.GetPingResponse((NOPInPDU)pdu, m_connection);
                    SendPDU(response);
                    return;
                }
            }
            
            if (m_connection.StatusNumberingStarted)
            {
                uint? responseStatSN = PDUHelper.GetStatSN(pdu);
                if (m_connection.ExpStatSN == responseStatSN)
                {
                    m_connection.ExpStatSN++;
                }
            }
            lock (m_incomingQueueLock)
            {
                m_incomingQueue.Add(pdu);
                m_incomingQueueEventHandle.Set();
            }
        }

        public T WaitForPDU<T>(uint initiatorTaskTag) where T : ISCSIPDU
        {
            ISCSIPDU response = WaitForPDU(initiatorTaskTag);
            if (response is RejectPDU rejectPDU)
            {
                throw new InvalidOperationException($"Request rejected, reason: {rejectPDU.Reason}");
            }
            else if (response != null && !(response is T))
            {
                throw new InvalidDataException($"Server returned invalid PDU type, OpCode returned: {response.OpCode}");
            }

            return response as T;
        }

        public ISCSIPDU WaitForPDU(uint initiatorTaskTag)
        {
            Stopwatch stopwatch = new Stopwatch();
            stopwatch.Start();
            while (stopwatch.ElapsedMilliseconds < m_responseTimeoutInMilliseconds)
            {
                lock (m_incomingQueueLock)
                {
                    if (!m_clientSocket.Connected && m_incomingQueue.Count == 0)
                    {
                        return null;
                    }

                    for (int index = 0; index < m_incomingQueue.Count; index++)
                    {
                        ISCSIPDU pdu = m_incomingQueue[index];
                        if (pdu is RejectPDU rejectPDU)
                        {
                            uint rejectedTaskTag = ISCSIPDU.GetInitiatorTaskTag(rejectPDU.Data, 0);
                            if (rejectedTaskTag == initiatorTaskTag)
                            {
                                m_incomingQueue.RemoveAt(index);
                                return pdu;
                            }
                        }
                        else if (pdu.InitiatorTaskTag == initiatorTaskTag)
                        {
                            m_incomingQueue.RemoveAt(index);
                            return pdu;
                        }
                    }
                }
                m_incomingQueueEventHandle.WaitOne(100);
            }
            return null;
        }

        public void SendPDU(ISCSIPDU request)
        {
            try
            {
                if (m_connection.StatusNumberingStarted)
                {
                    PDUHelper.SetExpStatSN(request, m_connection.ExpStatSN);
                }
                m_clientSocket.Send(request.GetBytes());
                Log("[{0}][SendPDU] Sent request to target, Operation: {1}, Size: {2}", m_connection.ConnectionIdentifier, (ISCSIOpCodeName)request.OpCode, request.Length);
            }
            catch (SocketException ex)
            {
                Log("[{0}][SendPDU] Failed to send PDU to target (Operation: {1}, Size: {2}), SocketException: {3}", m_connection.ConnectionIdentifier, (ISCSIOpCodeName)request.OpCode, request.Length, ex.Message);
                m_isConnected = false;
            }
            catch (ObjectDisposedException)
            {
                m_isConnected = false;
            }
        }

        public bool IsConnected
        {
            get
            {
                return m_isConnected;
            }
        }

        public ulong ISID
        {
            get
            {
                return m_connection.Session.ISID;
            }
        }

        public ushort TSIH
        {
            get
            {
                return m_connection.Session.TSIH;
            }
        }

        public ushort CID
        {
            get
            {
                return m_connection.CID;
            }
        }

        public static void Log(string message, params object[] args)
        {
            Log(String.Format(message, args));
        }

        public static void Log(string message)
        {
            if (m_logFile != null)
            {
                lock (m_logSyncLock)
                {
                    StreamWriter writer = new StreamWriter(m_logFile);
                    string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ");
                    writer.WriteLine(timestamp + message);
                    writer.Flush();
                }
            }
        }
    }
}
