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

        public static bool IsLoopbackOnly(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string trimmed = text.Trim();
            if (!IPAddress.TryParse(trimmed, out IPAddress? address)) return false;
            return address.AddressFamily == AddressFamily.InterNetwork && address.Equals(IPAddress.Loopback);
        }
    }
}
