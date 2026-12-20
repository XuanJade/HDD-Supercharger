using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FlyDisk.Engine;

/// <summary>
/// FD-066：物理盘号不等于枚举顺序。盘号由系统分配，可能超过 0..31；
/// 这里用 SetupAPI 的磁盘接口 GUID 找到系统当前存在的磁盘，再用零访问句柄
/// 的 IOCTL_STORAGE_GET_DEVICE_NUMBER 读出实际盘号。只取号，不读盘、不写盘，
/// 每个句柄在返回前关闭。
/// </summary>
internal static class PhysicalDiskNumberEnumerator
{
    private const uint DigcfPresent = 0x2;
    private const uint DigcfDeviceInterface = 0x10;
    private const uint IoctlStorageGetDeviceNumber = 0x002D1080;
    private const int ErrorNoMoreItems = 259;
    private const int ErrorInsufficientBuffer = 122;
    private static readonly Guid DiskInterfaceClass = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");

    /// <summary>测试注入用；生产为 null。返回的 Error 非空表示枚举不完整。</summary>
    internal static Func<(int[] Numbers, string? Error)>? EnumerateHook;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int Size;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StorageDeviceNumber
    {
        public int DeviceType;
        public int DeviceNumber;
        public int PartitionNumber;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData,
        ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceInterfaceDetailW", SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiDestroyDeviceInfoList", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, IntPtr inBuffer,
        uint inBufferSize, out StorageDeviceNumber outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);

    /// <summary>返回当前磁盘接口上报的实际盘号；不完整时同时返回首个错误（已得盘号仍保留）。</summary>
    internal static (int[] Numbers, string? Error) EnumeratePresentDisks()
    {
        var hook = EnumerateHook;
        if (hook != null) return hook();

        var numbers = new HashSet<int>();
        string? firstError = null;
        Guid classGuid = DiskInterfaceClass;
        IntPtr infoSet = SetupDiGetClassDevsW(ref classGuid, IntPtr.Zero, IntPtr.Zero,
            DigcfPresent | DigcfDeviceInterface);
        if (infoSet == IntPtr.Zero || infoSet == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            return (Array.Empty<int>(), $"SetupDiGetClassDevsW failed: {err} ({new Win32Exception(err).Message})");
        }

        try
        {
            for (uint index = 0; ; index++)
            {
                var data = new SpDeviceInterfaceData { Size = Marshal.SizeOf<SpDeviceInterfaceData>() };
                Guid interfaceClassGuid = DiskInterfaceClass;
                if (!SetupDiEnumDeviceInterfaces(infoSet, IntPtr.Zero, ref interfaceClassGuid, index, ref data))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != ErrorNoMoreItems)
                        firstError ??= $"SetupDiEnumDeviceInterfaces failed at {index}: {err} ({new Win32Exception(err).Message})";
                    break;
                }

                string? path = TryGetInterfacePath(infoSet, ref data, out string? pathError);
                if (path == null)
                {
                    firstError ??= pathError;
                    continue;
                }

                using SafeFileHandle handle = CreateFileW(path, 0, 3 /* FILE_SHARE_READ | WRITE */,
                    IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    firstError ??= $"CreateFileW({path}) failed: {err} ({new Win32Exception(err).Message})";
                    continue;
                }

                if (!DeviceIoControl(handle, IoctlStorageGetDeviceNumber, IntPtr.Zero, 0,
                        out StorageDeviceNumber number, (uint)Marshal.SizeOf<StorageDeviceNumber>(),
                        out uint returned, IntPtr.Zero) || returned < Marshal.SizeOf<StorageDeviceNumber>())
                {
                    int err = Marshal.GetLastWin32Error();
                    firstError ??= $"IOCTL_STORAGE_GET_DEVICE_NUMBER({path}) failed: {err} ({new Win32Exception(err).Message})";
                    continue;
                }

                if (number.DeviceNumber < 0)
                {
                    firstError ??= $"IOCTL_STORAGE_GET_DEVICE_NUMBER({path}) returned invalid disk number {number.DeviceNumber}";
                    continue;
                }
                numbers.Add(number.DeviceNumber);
            }
        }
        catch (Exception ex)
        {
            firstError ??= ex.Message;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(infoSet);
        }

        int[] result = numbers.ToArray();
        Array.Sort(result);
        return (result, firstError);
    }

    private static string? TryGetInterfacePath(IntPtr infoSet, ref SpDeviceInterfaceData data, out string? error)
    {
        error = null;
        if (SetupDiGetDeviceInterfaceDetailW(infoSet, ref data, IntPtr.Zero, 0, out uint required, IntPtr.Zero))
        {
            error = "SetupDiGetDeviceInterfaceDetailW unexpectedly succeeded without a buffer";
            return null;
        }
        int err = Marshal.GetLastWin32Error();
        if (err != ErrorInsufficientBuffer || required == 0 || required > 65536)
        {
            error = $"SetupDiGetDeviceInterfaceDetailW size query failed: {err} ({new Win32Exception(err).Message})";
            return null;
        }
        IntPtr buffer = Marshal.AllocHGlobal((int)required);
        try
        {
            Marshal.WriteInt32(buffer, 0, IntPtr.Size == 8 ? 8 : 6);
            if (!SetupDiGetDeviceInterfaceDetailW(infoSet, ref data, buffer, required, out _, IntPtr.Zero))
            {
                err = Marshal.GetLastWin32Error();
                error = $"SetupDiGetDeviceInterfaceDetailW failed: {err} ({new Win32Exception(err).Message})";
                return null;
            }
            return Marshal.PtrToStringUni(IntPtr.Add(buffer, 4));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
