/* FlyDisk 增量（W8.4）：RFC 3720 单向 CHAP（算法 5 = MD5）服务端安全协商状态机。
 *
 * 兼容 Windows MSiSCSI / RFC 3720 Appendix 示例：
 *   I -> T  Login(CSG=0,NSG=1,T=1)  AuthMethod=CHAP,...
 *   T -> I  Login(CSG=0,NSG=0,T=0)  AuthMethod=CHAP (+ TargetPortalGroupTag)
 *   I -> T  Login(CSG=0,NSG=0,T=0)  CHAP_A=5[,..]
 *   T -> I  Login(CSG=0,NSG=0,T=0)  CHAP_A=5 CHAP_I=<0..255> CHAP_C=0x<hex>
 *   I -> T  Login(CSG=0,NSG=1,T=1)  CHAP_N=<name> CHAP_R=0x<hex md5>
 *   T -> I  Login(CSG=0,NSG=1,T=1)  （成功；之后由 GetOperationalStageLoginResponse 处理运营参数阶段）
 *
 * 也接受发起端在第一条请求里同时携带 AuthMethod 与 CHAP_A（合并情况）。
 * 安全约束：
 *  - 每连接只生成一次随机 challenge（重复 CHAP_A 重发同一挑战，最多 3 次 CHAP_A 尝试）；
 *  - CHAP_N / CHAP_R 校验失败立即返回 AuthenticationFailure 并断开连接（RFC 3720 §11.1.4）；
 *  - AuthorizeInitiator 只在 CHAP 成功后调用，失败不触发 OnAuthorizationRequest；
 *  - 日志不输出密钥 / 挑战（CHAP_I / CHAP_C）/ CHAP_R。
 * 本文件为 FlyDisk 新增，随 FlyDisk.ISCSI 以 LGPL-3.0-or-later 发布。
 */
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using ISCSI.Logging;
using Utilities;

namespace ISCSI.Server
{
    public partial class ISCSIServer
    {
        /// <summary>每连接最多接受的 CHAP_A 次数（同一连接只生成一次挑战，重复 CHAP_A 重发同一挑战）。</summary>
        private const int MaxChapAlgorithmAttemptsPerConnection = 3;

        private LoginResponsePDU GetChapLoginResponsePDU(LoginRequestPDU request, KeyValuePairList<string, string> requestParameters, ConnectionParameters connection)
        {
            switch (connection.ChapState)
            {
                case LoginChapState.None:
                case LoginChapState.AuthMethodSelected:
                    return GetChapNegotiationResponse(request, requestParameters, connection);
                case LoginChapState.ChallengeSent:
                    return GetChapChallengeSentResponse(request, requestParameters, connection);
                case LoginChapState.Authorized:
                    return GetChapAuthenticatedResponse(request, requestParameters, connection);
                default:
                    return GetChapRejectResponse(request, connection, "invalid CHAP state", LoginResponseStatusName.AuthenticationFailure);
            }
        }

        /// <summary>AuthMethod 选择 / 等待 CHAP_A / 合并首包直接带 CHAP_A。</summary>
        private LoginResponsePDU GetChapNegotiationResponse(LoginRequestPDU request, KeyValuePairList<string, string> requestParameters, ConnectionParameters connection)
        {
            if (request.CurrentStage != 0)
            {
                return GetChapRejectResponse(request, connection, "CHAP required but initiator did not perform security negotiation", LoginResponseStatusName.AuthenticationFailure);
            }

            string authMethod = requestParameters.ValueOf("AuthMethod");
            string algorithmsText = requestParameters.ValueOf("CHAP_A");
            if (connection.ChapState == LoginChapState.None)
            {
                if (authMethod != null)
                {
                    if (!ChapHelper.ContainsAuthMethod(authMethod, "CHAP"))
                    {
                        return GetChapRejectResponse(request, connection, "CHAP required but not offered by initiator", LoginResponseStatusName.AuthenticationFailure);
                    }
                }
                else if (String.IsNullOrEmpty(algorithmsText))
                {
                    // 既没有 AuthMethod 也没有 CHAP_A：发起端没有提供 CHAP，fail-closed
                    return GetChapRejectResponse(request, connection, "CHAP required but not offered by initiator", LoginResponseStatusName.AuthenticationFailure);
                }
                connection.ChapState = LoginChapState.AuthMethodSelected;
            }

            if (String.IsNullOrEmpty(algorithmsText))
            {
                if (requestParameters.ContainsKey("CHAP_N") || requestParameters.ContainsKey("CHAP_R") ||
                    requestParameters.ContainsKey("CHAP_I") || requestParameters.ContainsKey("CHAP_C"))
                {
                    return GetChapRejectResponse(request, connection, "CHAP response received before CHAP_A", LoginResponseStatusName.AuthenticationFailure);
                }

                // 目标选择 CHAP，但还需要发起端先发送 CHAP_A（RFC 3720 §11.1.4 第一步）
                LoginResponsePDU authMethodResponse = GetLoginResponseTemplate(request);
                authMethodResponse.Transit = false;
                authMethodResponse.NextStage = 0;
                authMethodResponse.Status = LoginResponseStatusName.Success;
                authMethodResponse.TSIH = connection.Session.TSIH;
                KeyValuePairList<string, string> authMethodParameters = new KeyValuePairList<string, string>();
                authMethodParameters.Add("AuthMethod", "CHAP");
                connection.AuthMethodAcknowledged = true;
                AddTargetPortalGroupTagIfNeeded(authMethodParameters, connection);
                authMethodResponse.LoginParameters = authMethodParameters;
                return authMethodResponse;
            }

            return GetChapChallengeResponse(request, requestParameters, algorithmsText, connection);
        }

        /// <summary>首次收到 CHAP_A：选择算法 5（MD5）并生成随机挑战。</summary>
        private LoginResponsePDU GetChapChallengeResponse(LoginRequestPDU request, KeyValuePairList<string, string> requestParameters, string algorithmsText, ConnectionParameters connection)
        {
            if (request.CurrentStage != 0)
            {
                return GetChapRejectResponse(request, connection, "CHAP required but initiator did not perform security negotiation", LoginResponseStatusName.AuthenticationFailure);
            }
            if (requestParameters.ContainsKey("CHAP_N") || requestParameters.ContainsKey("CHAP_R"))
            {
                return GetChapRejectResponse(request, connection, "CHAP response received before challenge", LoginResponseStatusName.AuthenticationFailure);
            }
            if (connection.ChapAlgorithmAttempts >= MaxChapAlgorithmAttemptsPerConnection)
            {
                return GetChapRejectResponse(request, connection, "too many CHAP_A attempts", LoginResponseStatusName.AuthenticationFailure);
            }
            if (!ChapHelper.OffersChapAlgorithm(algorithmsText, ChapHelper.ChapAlgorithmMd5))
            {
                return GetChapRejectResponse(request, connection, "initiator did not offer CHAP algorithm 5 (MD5)", LoginResponseStatusName.AuthenticationFailure);
            }

            ISCSITarget target = connection.Session.Target;
            string username;
            string secret;
            if (target == null || !target.TryGetChapCredentials(out username, out secret))
            {
                return GetChapRejectResponse(request, connection, "target CHAP configuration unavailable", LoginResponseStatusName.AuthenticationFailure);
            }

            connection.ChapAlgorithmAttempts++;
            connection.ChapIdentifier = ChapHelper.CreateIdentifier();
            connection.ChapChallenge = ChapHelper.CreateChallenge();
            connection.ChapExpectedResponse = ChapHelper.ComputeResponse(connection.ChapIdentifier, connection.ChapChallenge, secret);
            connection.ChapExpectedUsername = Encoding.UTF8.GetBytes(username);
            connection.ChapState = LoginChapState.ChallengeSent;
            return BuildChapChallengeResponse(request, connection);
        }

        /// <summary>已发挑战：处理 CHAP_N/CHAP_R，或在重复 CHAP_A 时重发同一挑战。</summary>
        private LoginResponsePDU GetChapChallengeSentResponse(LoginRequestPDU request, KeyValuePairList<string, string> requestParameters, ConnectionParameters connection)
        {
            if (request.CurrentStage != 0)
            {
                return GetChapRejectResponse(request, connection, "CHAP response missing (initiator left security negotiation stage)", LoginResponseStatusName.AuthenticationFailure);
            }

            string algorithmsText = requestParameters.ValueOf("CHAP_A");
            bool hasChapResponse = requestParameters.ContainsKey("CHAP_N") || requestParameters.ContainsKey("CHAP_R");
            if (!String.IsNullOrEmpty(algorithmsText) && !hasChapResponse)
            {
                // 同一连接只启动一次挑战序列：重复 CHAP_A 时重发同一挑战（受每连接 CHAP_A 次数上限约束）
                if (connection.ChapAlgorithmAttempts >= MaxChapAlgorithmAttemptsPerConnection)
                {
                    return GetChapRejectResponse(request, connection, "too many CHAP_A attempts", LoginResponseStatusName.AuthenticationFailure);
                }
                if (!ChapHelper.OffersChapAlgorithm(algorithmsText, ChapHelper.ChapAlgorithmMd5))
                {
                    return GetChapRejectResponse(request, connection, "initiator did not offer CHAP algorithm 5 (MD5)", LoginResponseStatusName.AuthenticationFailure);
                }
                connection.ChapAlgorithmAttempts++;
                return BuildChapChallengeResponse(request, connection);
            }

            return GetChapVerificationResponse(request, requestParameters, connection);
        }

        /// <summary>校验 CHAP_N / CHAP_R；成功后调用 AuthorizeInitiator 并进入后续阶段。</summary>
        private LoginResponsePDU GetChapVerificationResponse(LoginRequestPDU request, KeyValuePairList<string, string> requestParameters, ConnectionParameters connection)
        {
            if (request.CurrentStage != 0)
            {
                return GetChapRejectResponse(request, connection, "CHAP response must be sent in the security negotiation stage", LoginResponseStatusName.AuthenticationFailure);
            }
            if (requestParameters.ContainsKey("CHAP_I") || requestParameters.ContainsKey("CHAP_C"))
            {
                // 本实现只做单向（发起端）认证，不支持发起端要求的双向目标认证
                return GetChapRejectResponse(request, connection, "target authentication is not supported", LoginResponseStatusName.AuthenticationFailure);
            }

            string chapName = requestParameters.ValueOf("CHAP_N");
            string chapResponseText = requestParameters.ValueOf("CHAP_R");
            if (chapName == null || chapResponseText == null)
            {
                return GetChapRejectResponse(request, connection, "CHAP_N or CHAP_R missing", LoginResponseStatusName.AuthenticationFailure);
            }

            // 常量时间比较；不记录 CHAP_N / CHAP_R / 密钥
            byte[] receivedResponse;
            bool responseParsed = ChapHelper.TryParseHexConstant(chapResponseText, out receivedResponse);
            byte[] receivedName = Encoding.UTF8.GetBytes(chapName);
            bool nameMatches = ChapHelper.FixedTimeEquals(receivedName, connection.ChapExpectedUsername);
            bool responseMatches = responseParsed && ChapHelper.FixedTimeEquals(receivedResponse, connection.ChapExpectedResponse);
            if (!(nameMatches & responseMatches))
            {
                return GetChapRejectResponse(request, connection, "invalid CHAP_N or CHAP_R", LoginResponseStatusName.AuthenticationFailure);
            }

            ISCSISession session = connection.Session;
            ISCSITarget target = session.Target;
            if (connection.PendingAuthorization)
            {
                // FlyDisk 增量（W8.4）：AuthorizeInitiator 只在 CHAP 成功之后调用
                bool authorized;
                lock (m_targets.Lock)
                {
                    authorized = target != null && target.AuthorizeInitiator(session.InitiatorName, session.ISID, connection.InitiatorEndPoint);
                }
                if (!authorized)
                {
                    string targetName = target != null ? target.TargetName : "<none>";
                    Log(Severity.Warning, "[{0}] Initiator was not authorized to access {1}", connection.ConnectionIdentifier, targetName);
                    connection.ClearChapSecrets();
                    return GetChapRejectResponse(request, connection, "initiator was not authorized", LoginResponseStatusName.AuthorizationFailure);
                }
                connection.PendingAuthorization = false;
            }

            // FD-019：CHAP 成功后才替换旧会话/旧连接。
            CompletePendingReinstatement(connection);
            connection.ClearChapSecrets();
            connection.ChapState = LoginChapState.Authorized;
            // 本轮请求携带的是 CHAP_N / CHAP_R，验证完成后按“已认证”处理同一请求的转段/收尾，
            // 不把 CHAP 参数当作认证后的重复声明。
            return GetChapAuthenticatedResponse(request, null, connection);
        }

        /// <summary>CHAP 成功后的安全阶段收尾 / 运营参数协商阶段。</summary>
        private LoginResponsePDU GetChapAuthenticatedResponse(LoginRequestPDU request, KeyValuePairList<string, string> requestParameters, ConnectionParameters connection)
        {
            ISCSISession session = connection.Session;
            if (request.CurrentStage == 1)
            {
                if (ContainsChapKeys(requestParameters))
                {
                    Log(Severity.Warning, "[{0}] Initiator error: CHAP parameters received after authentication", connection.ConnectionIdentifier);
                    return GetLoginRejectResponse(request, LoginResponseStatusName.InitiatorError);
                }
                return GetOperationalStageLoginResponse(request, requestParameters, connection);
            }
            if (request.CurrentStage != 0)
            {
                Log(Severity.Warning, "[{0}] Initiator error: Received login request with Invalid CurrentStage", connection.ConnectionIdentifier);
                return GetLoginRejectResponse(request, LoginResponseStatusName.InitiatorError);
            }
            if (ContainsChapKeys(requestParameters))
            {
                Log(Severity.Warning, "[{0}] Initiator error: CHAP parameters received after authentication", connection.ConnectionIdentifier);
                return GetLoginRejectResponse(request, LoginResponseStatusName.InitiatorError);
            }

            LoginResponsePDU response = GetLoginResponseTemplate(request);
            response.TSIH = session.TSIH;
            response.Status = LoginResponseStatusName.Success;
            if (request.Transit)
            {
                if (request.NextStage == 1)
                {
                    response.Transit = true;
                    response.NextStage = 1;
                }
                else if (request.NextStage == 3)
                {
                    connection.IsFullFeaturePhase = true;
                    session.IsFullFeaturePhase = true;
                    response.Transit = true;
                    response.NextStage = 3;
                }
                else
                {
                    Log(Severity.Warning, "[{0}] Initiator error: Received login request with Invalid NextStage", connection.ConnectionIdentifier);
                    response.Transit = false;
                    response.NextStage = 0;
                    response.Status = LoginResponseStatusName.InitiatorError;
                    return response;
                }
            }
            else
            {
                response.Transit = false;
                response.NextStage = 0;
            }

            if (response.Transit)
            {
                KeyValuePairList<string, string> responseParameters = new KeyValuePairList<string, string>();
                AddTargetPortalGroupTagIfNeeded(responseParameters, connection);
                if (responseParameters.Count > 0)
                {
                    response.LoginParameters = responseParameters;
                }
            }
            return response;
        }

        private LoginResponsePDU BuildChapChallengeResponse(LoginRequestPDU request, ConnectionParameters connection)
        {
            LoginResponsePDU response = GetLoginResponseTemplate(request);
            response.Transit = false;
            response.NextStage = 0;
            response.Status = LoginResponseStatusName.Success;
            response.TSIH = connection.Session.TSIH;
            KeyValuePairList<string, string> responseParameters = new KeyValuePairList<string, string>();
            if (!connection.AuthMethodAcknowledged)
            {
                // 合并首包（第一条请求同时带 AuthMethod 与 CHAP_A）时，在第一个响应里确认选择的认证方式
                responseParameters.Add("AuthMethod", "CHAP");
                connection.AuthMethodAcknowledged = true;
            }
            responseParameters.Add("CHAP_A", ChapHelper.ChapAlgorithmMd5.ToString(CultureInfo.InvariantCulture));
            responseParameters.Add("CHAP_I", connection.ChapIdentifier.ToString(CultureInfo.InvariantCulture));
            responseParameters.Add("CHAP_C", ChapHelper.ToHexConstant(connection.ChapChallenge));
            AddTargetPortalGroupTagIfNeeded(responseParameters, connection);
            response.LoginParameters = responseParameters;
            return response;
        }

        private static void AddTargetPortalGroupTagIfNeeded(KeyValuePairList<string, string> responseParameters, ConnectionParameters connection)
        {
            if (connection.Session != null && connection.Session.Target != null && !connection.TargetPortalGroupTagSent)
            {
                // RFC 3720 §5.3.1：在第一个允许的 Login Response 里返回 TargetPortalGroupTag
                responseParameters.Add("TargetPortalGroupTag", "1");
                connection.TargetPortalGroupTagSent = true;
            }
        }

        private static bool ContainsChapKeys(KeyValuePairList<string, string> requestParameters)
        {
            if (requestParameters == null)
            {
                return false;
            }
            return requestParameters.ContainsKey("CHAP_A") || requestParameters.ContainsKey("CHAP_N") ||
                   requestParameters.ContainsKey("CHAP_R") || requestParameters.ContainsKey("CHAP_I") ||
                   requestParameters.ContainsKey("CHAP_C");
        }

        private LoginResponsePDU GetLoginRejectResponse(LoginRequestPDU request, LoginResponseStatusName status)
        {
            LoginResponsePDU response = GetLoginResponseTemplate(request);
            response.Transit = false;
            response.NextStage = 0;
            response.Status = status;
            return response;
        }

        private LoginResponsePDU GetChapRejectResponse(LoginRequestPDU request, ConnectionParameters connection, string reason, LoginResponseStatusName status)
        {
            Log(Severity.Warning, "[{0}] Login rejected: {1}", connection.ConnectionIdentifier, reason);
            return GetLoginRejectResponse(request, status);
        }
    }
}
