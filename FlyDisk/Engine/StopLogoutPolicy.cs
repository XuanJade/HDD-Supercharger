namespace FlyDisk.Engine
{
    /// <summary>正常停止在登出尝试后必须如何处理（FD-074）。</summary>
    internal enum StopLogoutAction { Continue, RejectLogout, RejectConnections }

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
    }
}
