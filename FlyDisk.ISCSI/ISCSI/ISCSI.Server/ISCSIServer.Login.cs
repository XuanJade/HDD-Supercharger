/* Copyright (C) 2012-2016 Tal Aloni <tal.aloni.il@gmail.com>. All rights reserved.
 * 
 * You can redistribute this program and/or modify it under the terms of
 * the GNU Lesser Public License as published by the Free Software Foundation,
 * either version 3 of the License, or (at your option) any later version.
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using ISCSI.Logging;
using Utilities;

namespace ISCSI.Server
{
    public partial class ISCSIServer
    {
        private LoginResponsePDU GetLoginResponsePDU(LoginRequestPDU request, ConnectionParameters connection)
        {
            // RFC 3720: The numbering fields (StatSN, ExpCmdSN, MaxCmdSN) are only valid if status-Class is 0.
            // RFC 3720: Command numbering starts with the first login request on the first connection of a session
            if (request.Continue)
            {
                if (!connection.TryAddTextToSequence(request.InitiatorTaskTag, request.LoginParametersText))
                    return RejectLoginTextSequence(request, connection);
                LoginResponsePDU partialResponse = GetPartialLoginResponsePDU(request, connection);
                if (partialResponse.Status != LoginResponseStatusName.Success)
                {
                    CleanUpFailedLogin(connection);
                }
                return partialResponse;
            }
            else
            {
                if (!connection.TryAddTextToSequence(request.InitiatorTaskTag, request.LoginParametersText))
                    return RejectLoginTextSequence(request, connection);
                string text = connection.GetTextSequence(request.InitiatorTaskTag);
                connection.RemoveTextSequence(request.InitiatorTaskTag);
                Log(Severity.Verbose, "[{0}] Login parameters (reassembled): {1}", connection.ConnectionIdentifier, FormatNullDelimitedText(text));
                KeyValuePairList<string, string> loginParameters = KeyValuePairUtils.GetKeyValuePairList(text);
                if (connection.Session == null)
                {
                    LoginResponseStatusName status = SetUpSession(request, loginParameters, connection);
                    if (status != LoginResponseStatusName.Success)
                    {
                        LoginResponsePDU response = GetLoginResponseTemplate(request);
                        response.Transit = request.Transit;
                        response.Status = status;
                        // FlyDisk 增量（W8.4）：登录失败立即摘除本次新建的会话（不触发 OnSessionTermination）
                        CleanUpFailedLogin(connection);
                        return response;
                    }
                }
                LoginResponsePDU finalResponse = GetFinalLoginResponsePDU(request, loginParameters, connection);
                if (finalResponse.Status != LoginResponseStatusName.Success)
                {
                    // FlyDisk 增量（W8.4）：CHAP 失败等登录失败路径；失败响应仍由发送队列发出后再关闭连接
                    CleanUpFailedLogin(connection);
                }
                return finalResponse;
            }
        }

        // FD-002：登录文本超限时拒绝并清掉本次未完成序列（及本次新建的会话），不留下半条登录状态。
        private LoginResponsePDU RejectLoginTextSequence(LoginRequestPDU request, ConnectionParameters connection)
        {
            Log(Severity.Warning, "[{0}] Initiator error: Login text sequence exceeds {1} bytes or {2} pending sequences",
                connection.ConnectionIdentifier, MaxLoginTextBytes, MaxLoginTextSequences);
            connection.RemoveTextSequence(request.InitiatorTaskTag);
            LoginResponsePDU response = GetLoginResponseTemplate(request);
            response.Transit = false;
            response.Continue = false;
            response.Status = LoginResponseStatusName.InitiatorError;
            response.ExpCmdSN = request.CmdSN;
            CleanUpFailedLogin(connection);
            return response;
        }

        private LoginResponsePDU GetPartialLoginResponsePDU(LoginRequestPDU request, ConnectionParameters connection)
        {
            LoginResponsePDU response = GetLoginResponseTemplate(request);
            response.Transit = false;
            response.InitiatorTaskTag = request.InitiatorTaskTag;
            response.ExpCmdSN = request.CmdSN; // We must set ExpCmdSN ourselves because we haven't set up the session yet.
            if (request.Transit)
            {
                Log(Severity.Warning, "[{0}] Initiator error: Received login request with both Transit and Continue set to true", connection.ConnectionIdentifier);
                response.Status = LoginResponseStatusName.InitiatorError;
                return response;
            }
            response.Status = LoginResponseStatusName.Success;
            return response;
        }

        private LoginResponseStatusName SetUpSession(LoginRequestPDU request, KeyValuePairList<string, string> requestParameters, ConnectionParameters connection)
        {
            string initiatorName = requestParameters.ValueOf("InitiatorName");
            if (String.IsNullOrEmpty(initiatorName))
            {
                // RFC 3720: InitiatorName: The initiator of the TCP connection MUST provide this key [..]
                // at the first Login of the Login Phase for every connection.
                string loginIdentifier = String.Format("ISID={0},TSIH={1},CID={2}", request.ISID.ToString("x"), request.TSIH.ToString("x"), request.CID.ToString("x"));
                Log(Severity.Warning, "[{0}] Initiator error: InitiatorName was not included in the login request", loginIdentifier);
                return LoginResponseStatusName.InitiatorError;
            }

            if (request.TSIH == 0)
            {
                // Note: An initiator could login with the same ISID to a different target (another session),
                // We should only perform session reinstatement when an initiator is logging in to the same target.

                // For a new session, the request TSIH is zero,
                // As part of the response, the target generates a TSIH.
                string sessionType = requestParameters.ValueOf("SessionType");
                bool isDiscovery = sessionType == "Discovery";
                ISCSISession newSession;
                if (!m_sessionManager.TryStartSession(initiatorName, request.ISID, isDiscovery,
                        MaxActiveSessions, MaxDiscoverySessions, MaxUnauthenticatedSessions, out newSession))
                {
                    Log(Severity.Warning, "[{0}] Too many sessions: login rejected (active={1}, discovery={2}, unauthenticated={3})",
                        connection.ConnectionIdentifier, MaxActiveSessions, MaxDiscoverySessions, MaxUnauthenticatedSessions);
                    return LoginResponseStatusName.TooManyConnections;
                }
                connection.Session = newSession;
                connection.SessionCreated = true;
                connection.CID = request.CID;
                Log(Severity.Verbose, "[{0}] Session has been started", connection.Session.SessionIdentifier);
                connection.Session.CommandNumberingStarted = true;
                connection.Session.ExpCmdSN = request.CmdSN;

                if (isDiscovery)
                {
                    connection.Session.IsDiscovery = true;
                }
                else //sessionType == "Normal" or unspecified (default is Normal)
                {
                    if (requestParameters.ContainsKey("TargetName"))
                    {
                        string targetName = requestParameters.ValueOf("TargetName");
                        return SetUpNormalSession(request, targetName, connection);
                    }
                    else
                    {
                        // RFC 3720: For any connection within a session whose type is not "Discovery", the first Login Request MUST also include the TargetName key=value pair.
                        Log(Severity.Warning, "[{0}] Initiator error: TargetName was not included in a non-discovery session", connection.ConnectionIdentifier);
                        return LoginResponseStatusName.InitiatorError;
                    }
                }
            }
            else
            {
                ISCSISession existingSession = m_sessionManager.FindSession(initiatorName, request.ISID, request.TSIH);
                if (existingSession == null)
                {
                    return LoginResponseStatusName.SessionDoesNotExist;
                }
                else
                {
                    connection.Session = existingSession;
                    ConnectionState existingConnection = m_connectionManager.FindConnection(existingSession, request.CID);
                    if (existingConnection != null)
                    {
                        // FD-019：连接恢复也必须在 CHAP 成功后再释放旧连接；此前绝不能因未认证请求拆掉活跃连接。
                        Log(Severity.Verbose, "[{0}] Existing connection will be replaced after authentication: {1}", connection.ConnectionIdentifier, existingConnection.ConnectionIdentifier);
                        connection.PendingReinstatedConnection = existingConnection;
                    }
                    else
                    {
                        // add a new connection to the session.
                        // FlyDisk 增量（T-M04）：Windows iscsicli AddConnection 允许给已协商 MaxConnections=1 的会话
                        // 增加第二条连接（它会在后续运营协商里再次带 MaxConnections）。首个新连接放行到目标上限；
                        // 这次登录的运营参数阶段会把 session.MaxConnections 更新为「发起端声明 ∩ 目标上限」，
                        // 之后的新连接再严格按该值限制（超限在 CHAP 前拒绝）。
                        int allowedMax = existingSession.MaxConnections;
                        if (allowedMax <= 1 && ISCSIServer.DesiredParameters.MaxConnections > 1)
                            allowedMax = ISCSIServer.DesiredParameters.MaxConnections;
                        if (m_connectionManager.GetSessionConnections(existingSession).Count >= allowedMax)
                        {
                            Log(Severity.Warning, "[{0}] Too many connections to session (active={1}, allowed={2})",
                                connection.ConnectionIdentifier, m_connectionManager.GetSessionConnections(existingSession).Count, allowedMax);
                            return LoginResponseStatusName.TooManyConnections;
                        }
                    }
                    connection.CID = request.CID;
                    // FlyDisk 增量（W8.4）：已有会话的新连接 / 连接恢复也必须完成 CHAP
                    if (existingSession.Target != null && existingSession.Target.RequireChap)
                    {
                        connection.ChapRequired = true;
                        connection.PendingAuthorization = true;
                    }
                }
            }
            return LoginResponseStatusName.Success;
        }

        private LoginResponseStatusName SetUpNormalSession(LoginRequestPDU request, string targetName, ConnectionParameters connection)
        {
            ISCSISession session = connection.Session;
            session.IsDiscovery = false;
            // If there's an existing session between this initiator and the target, we should terminate the
            // old session before reinstating a new iSCSI session in its place.
            ISCSISession existingSession = m_sessionManager.FindSession(session.InitiatorName, request.ISID, targetName);
            if (existingSession != null)
            {
                // FD-019：旧会话/旧连接延迟到 CHAP（或非 CHAP 目标的授权）成功后再替换。
                // CHAP 失败或目标不存在/未授权时旧会话保持原样，未认证请求不能打断在用盘。
                Log(Severity.Verbose, "[{0}] Old session will be replaced after authentication: {1}", connection.ConnectionIdentifier, targetName);
                connection.PendingReinstatedSession = existingSession;
            }
            // We use m_targets.Lock to synchronize between the login logic and the target removal logic.
            lock (m_targets.Lock)
            {
                ISCSITarget target = m_targets.FindTarget(targetName);
                if (target != null)
                {
                    if (target.RequireChap)
                    {
                        // FlyDisk 增量（W8.4）：CHAP 目标把 AuthorizeInitiator 延后到 CHAP 校验成功之后；
                        // 此阶段失败不得触发 OnAuthorizationRequest / OnInitiatorConnected。
                        session.Target = target;
                        connection.ChapRequired = true;
                        connection.PendingAuthorization = true;
                        return LoginResponseStatusName.Success;
                    }
                    if (!target.AuthorizeInitiator(session.InitiatorName, session.ISID, connection.InitiatorEndPoint))
                    {
                        Log(Severity.Warning, "[{0}] Initiator was not authorized to access {1}", connection.ConnectionIdentifier, targetName);
                        return LoginResponseStatusName.AuthorizationFailure;
                    }
                    CompletePendingReinstatement(connection);
                    session.Target = target;
                }
                else
                {
                    Log(Severity.Warning, "[{0}] Initiator requested an unknown target: {1}", connection.ConnectionIdentifier, targetName);
                    return LoginResponseStatusName.NotFound;
                }
            }

            return LoginResponseStatusName.Success;
        }

        /// <summary>
        /// FD-019：只在认证/授权成功后完成会话替换或连接恢复。
        /// 旧的同名同 ISID 会话、同 CID 旧连接在此之前一直保持可用；失败的登录不得动它们。
        /// </summary>
        private void CompletePendingReinstatement(ConnectionParameters connection)
        {
            ConnectionState pendingConnection = connection.PendingReinstatedConnection;
            connection.PendingReinstatedConnection = null;
            if (pendingConnection != null)
            {
                m_connectionManager.ReleaseConnection(pendingConnection);
            }
            ISCSISession pendingSession = connection.PendingReinstatedSession;
            connection.PendingReinstatedSession = null;
            if (pendingSession != null &&
                ReferenceEquals(m_sessionManager.FindSession(pendingSession.InitiatorName, pendingSession.ISID, pendingSession.TSIH), pendingSession))
            {
                List<ConnectionState> existingConnections = m_connectionManager.GetSessionConnections(pendingSession);
                foreach (ConnectionState existingConnection in existingConnections)
                {
                    m_connectionManager.ReleaseConnection(existingConnection);
                }
                m_sessionManager.RemoveSession(pendingSession, SessionTerminationReason.ImplicitLogout);
            }
        }

        private LoginResponsePDU GetFinalLoginResponsePDU(LoginRequestPDU request, KeyValuePairList<string, string> requestParameters, ConnectionParameters connection)
        {
            if (connection.ChapRequired)
            {
                // FlyDisk 增量（W8.4）：CHAP 目标全程走安全协商状态机（含 CHAP 成功后的运营参数阶段）
                return GetChapLoginResponsePDU(request, requestParameters, connection);
            }

            LoginResponsePDU response = GetLoginResponseTemplate(request);
            response.Transit = request.Transit;
            response.TSIH = connection.Session.TSIH;

            string connectionIdentifier = connection.ConnectionIdentifier;
            response.Status = LoginResponseStatusName.Success;

            ISCSISession session = connection.Session;

            // RFC 3720:  The login process proceeds in two stages - the security negotiation
            // stage and the operational parameter negotiation stage.  Both stages are optional
            // but at least one of them has to be present.
            
            // The stage codes are:
            // 0 - SecurityNegotiation
            // 1 - LoginOperationalNegotiation
            // 3 - FullFeaturePhase
            if (request.CurrentStage == 0)
            {
                KeyValuePairList<string, string> responseParameters = new KeyValuePairList<string, string>();
                responseParameters.Add("AuthMethod", "None");
                if (session.Target != null)
                {
                    // RFC 3720: During the Login Phase the iSCSI target MUST return the TargetPortalGroupTag key with the first Login Response PDU with which it is allowed to do so
                    responseParameters.Add("TargetPortalGroupTag", "1");
                }

                if (request.Transit)
                {
                    if (session.IsDiscovery && request.NextStage != 1)
                    {
                        // FD-002：合法 Discovery 只能先进入运营协商（NextStage=1），不得从 CSG=0 直接跳到 FullFeature。
                        Log(Severity.Warning, "[{0}] Initiator error: Discovery cannot jump from stage 0 to NextStage {1}", connectionIdentifier, request.NextStage);
                        response.Status = LoginResponseStatusName.InitiatorError;
                    }
                    else if (request.NextStage == 3)
                    {
                        connection.IsFullFeaturePhase = true;
                        session.IsFullFeaturePhase = true;
                    }
                    else if (request.NextStage != 1)
                    {
                        Log(Severity.Warning, "[{0}] Initiator error: Received login request with Invalid NextStage", connectionIdentifier);
                        response.Status = LoginResponseStatusName.InitiatorError;
                    }
                }
                response.LoginParameters = responseParameters;
            }
            else if (request.CurrentStage == 1)
            {
                return GetOperationalStageLoginResponse(request, requestParameters, connection);
            }
            else
            {
                // Not valid
                Log(Severity.Warning, "[{0}] Initiator error: Received login request with Invalid CurrentStage", connectionIdentifier);
                response.Status = LoginResponseStatusName.InitiatorError;
            }

            return response;
        }

        /// <summary>
        /// FlyDisk 增量（W8.4）：运营参数协商阶段（CSG=1）。CHAP 成功后的运营阶段与非 CHAP 登录共用，
        /// 行为与上游 GetFinalLoginResponsePDU 的 stage 1 分支一致。
        /// </summary>
        private LoginResponsePDU GetOperationalStageLoginResponse(LoginRequestPDU request, KeyValuePairList<string, string> requestParameters, ConnectionParameters connection)
        {
            ISCSISession session = connection.Session;
            LoginResponsePDU response = GetLoginResponseTemplate(request);
            response.Transit = request.Transit;
            response.TSIH = session.TSIH;
            response.Status = LoginResponseStatusName.Success;

            if (!UpdateOperationalParameters(requestParameters, connection))
            {
                Log(Severity.Warning, "[{0}] Initiator error: Invalid or out-of-range operational login parameter", connection.ConnectionIdentifier);
                response.Status = LoginResponseStatusName.InitiatorError;
                return response;
            }
            response.LoginParameters = GetLoginResponseOperationalParameters(connection);

            if (request.Transit)
            {
                if (request.NextStage == 3)
                {
                    connection.IsFullFeaturePhase = true;
                    session.IsFullFeaturePhase = true;
                }
                else
                {
                    Log(Severity.Warning, "[{0}] Initiator error: Received login request with Invalid NextStage", connection.ConnectionIdentifier);
                    response.Status = LoginResponseStatusName.InitiatorError;
                }
            }
            return response;
        }

        /// <summary>
        /// FlyDisk 增量（W8.4）：登录失败时立即摘除本次连接新建的会话（避免失败登录留下幽灵会话 / 目标占用）。
        /// 保留 connection.Session 引用供发送线程安全读取；由 SessionTerminated 阻止连接终结时再启动延迟清理。
        /// 不触碰发送队列与 socket：失败响应仍由 ProcessSendQueue 发出后再关闭连接。
        /// </summary>
        private void CleanUpFailedLogin(ConnectionParameters connection)
        {
            connection.ClearChapSecrets();
            ISCSISession session = connection.Session;
            if (session == null) return;
            if (!connection.SessionCreated)
            {
                // FD-121：登录失败的新连接（挂在已有会话上）不是该会话的正式连接，其终结不得触发延迟清理线程；
                // 只给本连接自己的 ConnectionParameters 置位，不影响已有会话的活跃连接。
                connection.SessionTerminated = true;
                return;
            }
            if (connection.SessionTerminated) return;
            connection.SessionTerminated = true;
            // 先清空 Target 再移除：失败登录不触发目标会话结束通知
            session.Target = null;
            m_sessionManager.RemoveSession(session, SessionTerminationReason.ConnectionFailure);
        }

        private LoginResponsePDU GetLoginResponseTemplate(LoginRequestPDU request)
        {
            LoginResponsePDU response = new LoginResponsePDU();
            response.Continue = false;
            response.CurrentStage = request.CurrentStage;
            response.NextStage = request.NextStage;
            response.VersionMax = request.VersionMax;
            response.VersionActive = request.VersionMin;
            response.ISID = request.ISID;
            // TSIH: With the exception of the Login Final-Response in a new session, this field should
            // be set to the TSIH provided by the initiator in the Login Request.
            response.TSIH = request.TSIH;
            response.InitiatorTaskTag = request.InitiatorTaskTag;
            return response;
        }

        /// <summary>
        /// FD-002：运营协商阶段的全部数值/布尔键先完整校验再从局部结果一次性赋值。
        /// 未知键（例如 ErrorRecoveryLevel）仍按上游行为忽略；已知键畸形、超大、负数或越界时返回 false，
        /// 由调用者回 InitiatorError 并由发送线程关闭当前连接，绝不把 FormatException / OverflowException 抛出接收线程。
        /// </summary>
        private static bool UpdateOperationalParameters(KeyValuePairList<string, string> loginParameters, ConnectionParameters connection)
        {
            ISCSISession session = connection.Session;
            const int MaxSegmentBytes = 16 * 1024 * 1024;
            int? maxRecv = null, maxConnections = null, maxBurst = null, firstBurst = null;
            int? timeToWait = null, timeToRetain = null, maxOutstandingR2T = null;
            bool? initialR2T = null, immediateData = null, dataPduInOrder = null, dataSequenceInOrder = null;
            if (!TryParseOptionalInt(loginParameters, "MaxRecvDataSegmentLength", 512, MaxSegmentBytes, out maxRecv)) return false;
            if (!TryParseOptionalInt(loginParameters, "MaxConnections", 1, 65535, out maxConnections)) return false;
            if (!TryParseOptionalInt(loginParameters, "MaxBurstLength", 512, MaxSegmentBytes, out maxBurst)) return false;
            if (!TryParseOptionalInt(loginParameters, "FirstBurstLength", 512, MaxSegmentBytes, out firstBurst)) return false;
            if (!TryParseOptionalInt(loginParameters, "DefaultTime2Wait", 0, 3600, out timeToWait)) return false;
            if (!TryParseOptionalInt(loginParameters, "DefaultTime2Retain", 0, 3600, out timeToRetain)) return false;
            if (!TryParseOptionalInt(loginParameters, "MaxOutstandingR2T", 1, 65535, out maxOutstandingR2T)) return false;
            if (!TryParseOptionalBool(loginParameters, "InitialR2T", out initialR2T)) return false;
            if (!TryParseOptionalBool(loginParameters, "ImmediateData", out immediateData)) return false;
            if (!TryParseOptionalBool(loginParameters, "DataPDUInOrder", out dataPduInOrder)) return false;
            if (!TryParseOptionalBool(loginParameters, "DataSequenceInOrder", out dataSequenceInOrder)) return false;

            if (maxRecv.HasValue) connection.InitiatorMaxRecvDataSegmentLength = maxRecv.Value;
            if (maxConnections.HasValue) session.MaxConnections = Math.Min(maxConnections.Value, ISCSIServer.DesiredParameters.MaxConnections);
            if (initialR2T.HasValue) session.InitialR2T = initialR2T.Value || ISCSIServer.DesiredParameters.InitialR2T;
            if (immediateData.HasValue) session.ImmediateData = immediateData.Value && ISCSIServer.DesiredParameters.ImmediateData;
            if (maxBurst.HasValue) session.MaxBurstLength = Math.Min(maxBurst.Value, ISCSIServer.DesiredParameters.MaxBurstLength);
            if (firstBurst.HasValue) session.FirstBurstLength = Math.Min(firstBurst.Value, ISCSIServer.DesiredParameters.FirstBurstLength);
            if (dataPduInOrder.HasValue) session.DataPDUInOrder = dataPduInOrder.Value || ISCSIServer.DesiredParameters.DataPDUInOrder;
            if (dataSequenceInOrder.HasValue) session.DataSequenceInOrder = dataSequenceInOrder.Value || ISCSIServer.DesiredParameters.DataSequenceInOrder;
            if (timeToWait.HasValue) session.DefaultTime2Wait = Math.Max(timeToWait.Value, ISCSIServer.DesiredParameters.DefaultTime2Wait);
            if (timeToRetain.HasValue) session.DefaultTime2Retain = Math.Min(timeToRetain.Value, ISCSIServer.DesiredParameters.DefaultTime2Retain);
            if (maxOutstandingR2T.HasValue) session.MaxOutstandingR2T = Math.Min(maxOutstandingR2T.Value, ISCSIServer.DesiredParameters.MaxOutstandingR2T);
            return true;
        }

        private static bool TryParseOptionalInt(KeyValuePairList<string, string> loginParameters, string key, int min, int max, out int? parsed)
        {
            parsed = null;
            string value = loginParameters.ValueOf(key);
            if (value == null) return true;
            int number;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) || number < min || number > max)
                return false;
            parsed = number;
            return true;
        }

        private static bool TryParseOptionalBool(KeyValuePairList<string, string> loginParameters, string key, out bool? parsed)
        {
            parsed = null;
            string value = loginParameters.ValueOf(key);
            if (value == null) return true;
            if (value == "Yes") { parsed = true; return true; }
            if (value == "No") { parsed = false; return true; }
            return false;
        }

        private static KeyValuePairList<string, string> GetLoginResponseOperationalParameters(ConnectionParameters connection)
        {
            ISCSISession session = connection.Session;
            KeyValuePairList<string, string> loginParameters = new KeyValuePairList<string, string>();
            loginParameters.Add("HeaderDigest", "None");
            loginParameters.Add("DataDigest", "None");
            loginParameters.Add("MaxRecvDataSegmentLength", connection.TargetMaxRecvDataSegmentLength.ToString());
            if (!session.IsDiscovery)
            {
                loginParameters.Add("MaxConnections", session.MaxConnections.ToString());
                loginParameters.Add("InitialR2T", session.InitialR2T ? "Yes" : "No");    // Microsoft iSCSI Target support InitialR2T = No
                loginParameters.Add("ImmediateData", session.ImmediateData ? "Yes" : "No");
                loginParameters.Add("MaxBurstLength", session.MaxBurstLength.ToString());
                loginParameters.Add("FirstBurstLength", session.FirstBurstLength.ToString());
                loginParameters.Add("MaxOutstandingR2T", session.MaxOutstandingR2T.ToString());
                loginParameters.Add("DataPDUInOrder", session.DataPDUInOrder ? "Yes" : "No");
                loginParameters.Add("DataSequenceInOrder", session.DataSequenceInOrder ? "Yes" : "No");
            }
            loginParameters.Add("DefaultTime2Wait", session.DefaultTime2Wait.ToString());
            loginParameters.Add("DefaultTime2Retain", session.DefaultTime2Retain.ToString());
            loginParameters.Add("ErrorRecoveryLevel", session.ErrorRecoveryLevel.ToString());
            
            return loginParameters;
        }
    }
}
