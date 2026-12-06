using System.Runtime.InteropServices;

namespace SafeFrame.Windows.Native;

/// <summary>Service Control Manager APIs (winsvc.h). Read-side only here; writes live in the broker.</summary>
internal static class ServiceNative
{
    internal const uint SC_MANAGER_CONNECT = 0x0001;
    internal const uint SERVICE_QUERY_CONFIG = 0x0001;
    internal const uint SERVICE_CONFIG_DESCRIPTION = 1;
    internal const uint SERVICE_CONFIG_DELAYED_AUTO_START_INFO = 3;
    internal const uint SERVICE_CONFIG_TRIGGER_INFO = 8;
    internal const int ERROR_INSUFFICIENT_BUFFER = 122;

    internal const uint SERVICE_KERNEL_DRIVER = 0x1;
    internal const uint SERVICE_FILE_SYSTEM_DRIVER = 0x2;
    internal const uint SERVICE_WIN32_OWN_PROCESS = 0x10;
    internal const uint SERVICE_WIN32_SHARE_PROCESS = 0x20;
    internal const uint SERVICE_USER_SERVICE = 0x40;
    internal const uint SERVICE_USERSERVICE_INSTANCE = 0x80;

    internal const uint SERVICE_BOOT_START = 0;
    internal const uint SERVICE_SYSTEM_START = 1;
    internal const uint SERVICE_AUTO_START = 2;
    internal const uint SERVICE_DEMAND_START = 3;
    internal const uint SERVICE_DISABLED = 4;

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CloseServiceHandle(IntPtr h);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool QueryServiceConfigW(IntPtr service, IntPtr buffer, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool QueryServiceConfig2W(IntPtr service, uint level, IntPtr buffer, int size, out int needed);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct QUERY_SERVICE_CONFIG
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public IntPtr lpBinaryPathName;
        public IntPtr lpLoadOrderGroup;
        public uint dwTagId;
        public IntPtr lpDependencies;
        public IntPtr lpServiceStartName;
        public IntPtr lpDisplayName;
    }
}
