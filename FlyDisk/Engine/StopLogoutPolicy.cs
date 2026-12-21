namespace FlyDisk.Engine
{
    /// <summary>正常停止在登出尝试后必须如何处理（FD-074）。</summary>
    internal enum StopLogoutAction { Continue, RejectLogout, RejectConnections }

    /// <summary>FD-009：登出成功并提交停止门后只剩两种不可回滚的收尾（正常 / 自动转脏强制停止）。</summary>
    internal enum StopPostLogoutAction { ContinueNormal, ForceDirtyExternalConnections, ForceDirtyInFlight }

    /// <summary>
    /// 登出结果优先于连接数：logoutOk=false 时，即使活动连接数报告为 0 或未知（-1），
    /// 也不能认为旧会话已经摘除，必须拒绝停止并保留 target/源盘句柄。
    /// 只有登出成功后才允许用连接数判断是否还有外部会话。
    /// </summary>
    internal static class StopLogoutPolicy
    {
        internal static StopLogoutAction Decide(bool logoutOk, int activeConnections)
            => !logoutOk ? StopLogoutAction.RejectLogout
               : activeConnections > 0 ? StopLogoutAction.RejectConnections
               : StopLogoutAction.Continue;

        /// <summary>
        /// FD-009：K 门会锁卷、临时脱机并登出，这些动作之后无法原样恢复。必须在动卷之前识别
        /// “额外的 iSCSI 连接”：自动挂载由本对象建立且 MaximumConnections=1，最多只应有一条属于它的
        /// ESTABLISHED 连接；手动挂载（autoMounted=false）则任何连接都是外部的。未知（-1）沿用原口径，
        /// 不据此拒绝，交给登出后的实测兜底。
        /// </summary>
        internal static bool HasExternalConnectionsBeforeGate(bool autoMounted, int activeConnections)
            => activeConnections >= 0 && activeConnections > (autoMounted ? 1 : 0);

        /// <summary>
        /// FD-009：Commit 之后不得再返回可“重试”的拒绝——此时盘的自动会话已经登出，锁/脱机的 guard 也已提交。
        /// 仍然存在连接 ⇒ 自动按强制停止收尾并落脏账本；连接已清但仍有在途读写 ⇒ 同理。只有两者都通过才走正常收尾。
        /// </summary>
        internal static StopPostLogoutAction DecideAfterLogout(int activeConnections, bool idle)
            => activeConnections > 0 ? StopPostLogoutAction.ForceDirtyExternalConnections
               : !idle ? StopPostLogoutAction.ForceDirtyInFlight
               : StopPostLogoutAction.ContinueNormal;
    }
}
