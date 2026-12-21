using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ProtectCleaner;

internal static class Native
{
    // ---------------- privileges ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state,
        int stateSize, IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public const uint SE_PRIVILEGE_ENABLED = 2;

    public static bool EnablePrivilege(string name)
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x28 /* ADJUST | QUERY */, out var token))
            return false;
        try
        {
            if (!LookupPrivilegeValueW(null, name, out var luid)) return false;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            return AdjustTokenPrivileges(token, false, ref tp, Marshal.SizeOf<TOKEN_PRIVILEGES>(), IntPtr.Zero, IntPtr.Zero)
                   && Marshal.GetLastWin32Error() == 0;
        }
        finally { CloseHandle(token); }
    }

    // ---------------- SCM ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode,
            CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "OpenSCManagerW")]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "OpenServiceW")]
    private static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int level, out SERVICE_STATUS_PROCESS info,
        int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, out SERVICE_STATUS_PROCESS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ChangeServiceConfigW(IntPtr service, uint serviceType, uint startType,
        uint errorControl, IntPtr binaryPath, IntPtr loadOrderGroup, IntPtr tagId, IntPtr dependencies,
        IntPtr serviceStartName, IntPtr password, IntPtr displayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateServiceW")]
    private static extern IntPtr CreateServiceW(IntPtr scm, string name, string displayName, uint desiredAccess,
        uint serviceType, uint startType, uint errorControl, string binaryPath, IntPtr loadOrderGroup,
        IntPtr tagId, IntPtr dependencies, IntPtr serviceStartName, IntPtr password);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "StartServiceW")]
    private static extern bool StartServiceW(IntPtr service, int argc, IntPtr argv);

    public const uint SC_MANAGER_CONNECT = 0x0001;
    public const uint SC_MANAGER_CREATE_SERVICE = 0x0002;

    public const uint SERVICE_QUERY_STATUS = 0x0004;
    public const uint SERVICE_STOP = 0x0020;
    public const uint SERVICE_START = 0x0010;
    public const uint SERVICE_CHANGE_CONFIG = 0x0002;
    public const uint DELETE_ACCESS = 0x00010000;

    public const uint SERVICE_WIN32_OWN_PROCESS = 0x10;
    public const uint SERVICE_KERNEL_DRIVER = 0x01;
    public const uint SERVICE_DEMAND_START = 3;
    public const uint SERVICE_DISABLED = 4;
    public const uint SERVICE_CONTROL_STOP = 1;

    public const uint ERROR_SERVICE_DOES_NOT_EXIST = 1060;
    public const uint ERROR_SERVICE_NOT_ACTIVE = 1062;
    public const uint ERROR_SERVICE_MARKED_FOR_DELETE = 1072;
    public const uint ERROR_SERVICE_CANNOT_ACCEPT_CTRL = 1061;

    /// <summary>Returns current state (1 stopped .. 4 running), or -1 if service not found.</summary>
    public static int GetServiceState(string name)
    {
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return -1;
        try
        {
            var svc = OpenServiceW(scm, name, SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return -1;
            try
            {
                if (!QueryServiceStatusEx(svc, 0, out var info, Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _))
                    return -1;
                return (int)info.CurrentState;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public static int GetServicePid(string name)
    {
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return 0;
        try
        {
            var svc = OpenServiceW(scm, name, SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return 0;
            try
            {
                if (!QueryServiceStatusEx(svc, 0, out var info, Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _))
                    return 0;
                return (int)info.ProcessId;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public static bool StopService(string name, int waitMs = 5000)
    {
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return false;
        try
        {
            var svc = OpenServiceW(scm, name, SERVICE_STOP | SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return false;
            try
            {
                if (!ControlService(svc, SERVICE_CONTROL_STOP, out _))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == (int)ERROR_SERVICE_NOT_ACTIVE) return true;
                }
                var deadline = Environment.TickCount64 + waitMs;
                while (Environment.TickCount64 < deadline)
                {
                    if (!QueryServiceStatusEx(svc, 0, out var info, Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _))
                        break;
                    if (info.CurrentState == 1 /* stopped */) return true;
                    Thread.Sleep(150);
                }
                return GetServiceState(name) == 1;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public static bool DisableService(string name)
    {
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return false;
        try
        {
            var svc = OpenServiceW(scm, name, SERVICE_CHANGE_CONFIG);
            if (svc == IntPtr.Zero) return false;
            try
            {
                return ChangeServiceConfigW(svc, 0xFFFFFFFF, SERVICE_DISABLED, 0xFFFFFFFF,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public static bool DeleteServiceByName(string name, out int error)
    {
        error = 0;
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) { error = Marshal.GetLastWin32Error(); return false; }
        try
        {
            var svc = OpenServiceW(scm, name, DELETE_ACCESS);
            if (svc == IntPtr.Zero) { error = Marshal.GetLastWin32Error(); return false; }
            try
            {
                bool ok = DeleteService(svc);
                if (!ok) error = Marshal.GetLastWin32Error();
                return ok;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    public static bool CreateAndStartKernelService(string name, string displayName, string imagePath, out int error)
    {
        error = 0;
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_CREATE_SERVICE);
        if (scm == IntPtr.Zero) { error = Marshal.GetLastWin32Error(); return false; }
        try
        {
            var svc = OpenServiceW(scm, name, DELETE_ACCESS);
            if (svc != IntPtr.Zero)
            {
                DeleteService(svc);
                CloseServiceHandle(svc);
                Thread.Sleep(200);
            }
            svc = CreateServiceW(scm, name, displayName, SERVICE_START | SERVICE_QUERY_STATUS,
                SERVICE_KERNEL_DRIVER, SERVICE_DEMAND_START, 1, imagePath, IntPtr.Zero, IntPtr.Zero,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (svc == IntPtr.Zero) { error = Marshal.GetLastWin32Error(); return false; }
            try
            {
                if (!StartServiceW(svc, 0, IntPtr.Zero))
                {
                    error = Marshal.GetLastWin32Error();
                    return false;
                }
                return true;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    // ---------------- file / device helpers ----------------

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    public static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr sa,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? inBuffer, int inSize,
        byte[]? outBuffer, int outSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "MoveFileExW")]
    private static extern bool MoveFileExW(string existing, string? newName, uint flags);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Schedules a file or directory for deletion on next reboot (smss.exe does it as SYSTEM).</summary>
    public static bool ScheduleDeleteAtReboot(string path)
    {
        return MoveFileExW(path, null, 0x4 /* MOVEFILE_DELAY_UNTIL_REBOOT */);
    }
}
