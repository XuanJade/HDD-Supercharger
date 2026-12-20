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
using System.Threading;

namespace FlyDisk.Engine
{
    /// <summary>FD-050：启动失败后对源盘应采取的收尾方案。只有确认登出或登录前失败才允许恢复源盘。</summary>
    internal enum StartupFailureCleanupPlan
    {
        RestoreSourceAfterConfirmedLogout,
        KeepOfflineForCloneRetry,
        KeepOfflineLogoutUnconfirmed,
    }

    /// <summary>FD-050：一次启动失败收尾的登出证据。只有登出被接受、不再挂载、本机监听端口连接归零才可确认。</summary>
    internal readonly record struct StartupLogoutOutcome(bool LogoutAccepted, bool StillMounted, int ActiveConnections)
    {
        public bool Confirmed => LogoutAccepted && !StillMounted && ActiveConnections == 0;

        public override string ToString()
            => $"accepted={LogoutAccepted} mounted={StillMounted} active={ActiveConnections} confirmed={Confirmed}";
    }

    /// <summary>
    /// FD-050：登录成功后的启动失败，先确认 iSCSI 会话真的摘掉，才允许调用方恢复源盘联机。
    /// 连接数 -1 表示查询失败/未知，绝不能当成“已消失”。
    /// </summary>
    internal static class StartupLoginCleanup
    {
        internal const int DefaultPollAttempts = 10;
        internal const int DefaultPollDelayMs = 200;

        internal static StartupLogoutOutcome ConfirmLogout(bool logoutAccepted, Func<bool> isStillMounted,
            Func<int> getActiveConnections, int pollAttempts = DefaultPollAttempts, int pollDelayMs = DefaultPollDelayMs)
        {
            bool mounted;
            try
            {
                mounted = isStillMounted();
            }
            catch
            {
                // 连是否仍挂载都读不到：按仍挂载处理，不恢复源盘。
                return new StartupLogoutOutcome(logoutAccepted, true, -1);
            }

            if (!logoutAccepted || mounted)
                return new StartupLogoutOutcome(logoutAccepted, mounted, 0);

            int attempts = Math.Max(1, pollAttempts);
            int delay = Math.Max(0, pollDelayMs);
            int active = -1;
            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    active = getActiveConnections();
                }
                catch
                {
                    return new StartupLogoutOutcome(true, false, -1);
                }

                if (active == 0) break;
                if (active < 0) return new StartupLogoutOutcome(true, false, active);
                if (i + 1 < attempts && delay > 0) Thread.Sleep(delay);
            }

            return new StartupLogoutOutcome(true, false, active);
        }

        internal static StartupFailureCleanupPlan Decide(bool cloneCheckFailure, bool loginEstablished,
            StartupLogoutOutcome logout)
        {
            // 登录前失败沿用旧语义；登录后若登出未确认，任何异常（含克隆盘检查）都不得恢复源盘。
            if (loginEstablished && !logout.Confirmed) return StartupFailureCleanupPlan.KeepOfflineLogoutUnconfirmed;
            return cloneCheckFailure
                ? StartupFailureCleanupPlan.KeepOfflineForCloneRetry
                : StartupFailureCleanupPlan.RestoreSourceAfterConfirmedLogout;
        }
    }
}
