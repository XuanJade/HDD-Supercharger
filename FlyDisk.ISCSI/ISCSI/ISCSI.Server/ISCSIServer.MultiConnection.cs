/* FlyDisk 增量（T-M04）：多连接会话的命令号有序投递。
 *
 * RFC 3720 §3.2.2.1：CmdSN 是会话级的；非立即命令可以落在 [ExpCmdSN, MaxCmdSN] 窗口内，
 * 但目标必须按 CmdSN 顺序交付。多连接后每条 TCP 连接各有接收线程，必须有：
 *  - 会话级命令锁（顺带保护 CommandsInTransfer / DelayedCommands）；
 *  - 窗口内乱序到达的命令排队，等缺号补齐后按序交付；
 *  - ExpCmdSN 只在连续交付后前进。
 * 单连接行为保持原样（仍是同一段逻辑，窗口内只有 cmdSN == ExpCmdSN）。
 */
using System.Diagnostics;
using System.Threading;
using ISCSI.Logging;

namespace ISCSI.Server
{
    public partial class ISCSIServer
    {
        private static bool CommandNumberAdvances(ISCSIPDU pdu)
        {
            return !pdu.ImmediateDelivery &&
                   (pdu is LogoutRequestPDU || pdu is TextRequestPDU || pdu is SCSICommandPDU || pdu is RejectPDU);
        }

        private static bool IsCmdSNInPendingWindow(uint cmdSN, uint expCmdSN, uint queueSize)
        {
            int delta = unchecked((int)(cmdSN - expCmdSN));
            return delta > 0 && delta <= (int)queueSize;
        }

        /// <summary>
        /// 交付一个（可能带 CmdSN 的）PDU，并处理同会话其他连接乱序到达的命令。
        /// 返回 true = 本次 PDU 已被交付（计数/日志统计口径与原路径一致）。
        /// </summary>
        private bool ProcessPduWithSessionOrdering(ISCSIPDU pdu, ConnectionState state)
        {
            ISCSISession session = state.Session;
            if (session == null)
            {
                // 首条登录（session 尚未建立）沿用原行为；登录成功后才会有会话级状态。
                if (!ValidateCommandNumbering(pdu, state))
                {
                    Log(Severity.Warning, "[{0}] Ignoring PDU with CmdSN outside of expected range", state.ConnectionIdentifier);
                    return false;
                }
                ProcessPduTimed(pdu, state);
                return true;
            }

            lock (session.CommandGate)
            {
                uint? maybeCmdSN = PDUHelper.GetCmdSN(pdu);
                if (!maybeCmdSN.HasValue)
                {
                    // Data-Out 等没有 CmdSN 的 PDU：仍按到达处理，但与会话级列表互斥。
                    ProcessPduTimed(pdu, state);
                    return true;
                }

                uint cmdSN = maybeCmdSN.Value;
                if (session.CommandNumberingStarted && cmdSN != session.ExpCmdSN)
                {
                    if (CommandNumberAdvances(pdu) &&
                        IsCmdSNInPendingWindow(cmdSN, session.ExpCmdSN, session.CommandQueueSize))
                    {
                        if (!session.HasPendingOutOfOrderCommand(cmdSN))
                        {
                            session.AddPendingOutOfOrderCommand(cmdSN, pdu, state);
                            Log(Severity.Verbose, "[{0}] Queued out-of-order CmdSN {1}; waiting for ExpCmdSN {2}",
                                state.ConnectionIdentifier, cmdSN, session.ExpCmdSN);
                        }
                        return false;
                    }

                    // 立即命令不占 CmdSN；其余超窗/重复命令按 RFC 静默忽略（保留原日志）。
                    Log(Severity.Warning, "[{0}] Ignoring PDU with CmdSN outside of expected range", state.ConnectionIdentifier);
                    return false;
                }

                if (!session.CommandNumberingStarted)
                {
                    session.CommandNumberingStarted = true;
                    session.ExpCmdSN = cmdSN;
                }

                bool advances = CommandNumberAdvances(pdu);
                if (advances) session.ExpCmdSN++;
                ProcessPduTimed(pdu, state);
                if (advances) DrainPendingSessionCommands(session);
                return true;
            }
        }

        private void DrainPendingSessionCommands(ISCSISession session)
        {
            while (true)
            {
                ISCSISession.PendingInboundCommand pending = session.TakePendingOutOfOrderCommand(session.ExpCmdSN);
                if (pending == null) return;
                // 只有 CommandNumberAdvances 的 PDU 才会入队；按连续顺序交付后推进 ExpCmdSN。
                session.ExpCmdSN++;
                ProcessPduTimed(pending.Pdu, pending.Connection);
            }
        }

        private void ProcessPduTimed(ISCSIPDU pdu, ConnectionState state)
        {
            long begin = Stopwatch.GetTimestamp();
            ProcessPDU(pdu, state);
            Interlocked.Add(ref _receiveTicks, Stopwatch.GetTimestamp() - begin);
            Interlocked.Increment(ref _receiveCount);
        }
    }
}
