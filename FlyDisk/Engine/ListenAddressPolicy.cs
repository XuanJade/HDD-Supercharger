using System.Net;
using System.Net.Sockets;

namespace FlyDisk.Engine
{
    /// <summary>
    /// FD-002：iSCSI 目标只允许把监听套接字绑定到 IPv4 回环地址 127.0.0.1。
    /// 本机任何用户都能访问回环端口，因此登录入口另行做认证与限额；这里不放开到局域网/通配地址。
    /// </summary>
    public static class ListenAddressPolicy
    {
        public const string LoopbackOnlyAddress = "127.0.0.1";
        public const int MinPort = 1;
        public const int MaxPort = 65535;

        public static bool IsLoopbackOnly(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string trimmed = text.Trim();
            if (!IPAddress.TryParse(trimmed, out IPAddress? address)) return false;
            return address.AddressFamily == AddressFamily.InterNetwork && address.Equals(IPAddress.Loopback);
        }

        /// <summary>FD-113/FD-117：配置/直接服务调用/UI 都要经过的端口范围校验。</summary>
        public static bool IsValidListenPort(int port) => port >= MinPort && port <= MaxPort;

        /// <summary>
        /// FD-117：多盘每块盘使用 基准端口 + 盘序号。用 long 加法并夹回 1..65535，
        /// 防止端口 + 序号溢出/越界被拖到源盘脱机之后才在 TcpListener 抛出。
        /// </summary>
        public static bool TryAllocateDiskPort(int basePort, int diskIndex, out int port)
        {
            port = 0;
            if (!IsValidListenPort(basePort) || diskIndex < 0) return false;
            long candidate = (long)basePort + diskIndex;
            if (candidate > MaxPort) return false;
            port = (int)candidate;
            return true;
        }
    }
}
