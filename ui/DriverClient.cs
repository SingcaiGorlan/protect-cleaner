using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ProtectCleaner;

/// <summary>User-mode client for the ProtectCleaner kernel driver (\\.\ProtectCleaner).</summary>
public static class DriverClient
{
    public const string ServiceName = "ProtectCleaner";
    public const string DisplayName = "ProtectCleaner Kernel Helper";
    public const string DevicePath = @"\\.\ProtectCleaner";
    public const string DriverFileName = "ProtectCleaner.sys";

    public const uint IOCTL_PC_PING = 0x0022E000;
    public const uint IOCTL_PC_KILL_PROCESS = 0x0022E004;
    public const uint IOCTL_PC_ENUM_PROCESSES = 0x0022E008;

    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
    public const uint OPEN_EXISTING = 3;

    private static SafeFileHandle? TryOpen()
    {
        var h = Native.CreateFileW(DevicePath, GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid)
        {
            h.Dispose();
            return null;
        }
        return h;
    }

    public static bool IsAvailable(out uint version)
    {
        version = 0;
        using var h = TryOpen();
        if (h is null) return false;
        var outBuf = new byte[4];
        if (!Native.DeviceIoControl(h, IOCTL_PC_PING, null, 0, outBuf, 4, out _, IntPtr.Zero))
            return false;
        version = BitConverter.ToUInt32(outBuf, 0);
        return true;
    }

    public static bool IsAvailable() => IsAvailable(out _);

    /// <summary>Terminates a process from kernel mode. Returns NTSTATUS (0 = success).</summary>
    public static int KillProcess(uint pid)
    {
        using var h = TryOpen();
        if (h is null) return unchecked((int)0xC000_0022); // STATUS_ACCESS_DENIED

        var inBuf = new byte[8];
        BitConverter.GetBytes(pid).CopyTo(inBuf, 0);
        var outBuf = new byte[8];
        if (!Native.DeviceIoControl(h, IOCTL_PC_KILL_PROCESS, inBuf, 8, outBuf, 8, out _, IntPtr.Zero))
            return unchecked((int)0xC000_0001); // STATUS_UNSUCCESSFUL / IOCTL failed
        return BitConverter.ToInt32(outBuf, 0);
    }

    public static List<(uint Pid, uint Ppid, string Name)> EnumProcesses(int limit = 1024)
    {
        var result = new List<(uint, uint, string)>();
        using var h = TryOpen();
        if (h is null) return result;

        int outSize = Math.Max(limit, 64) * 48;
        var inBuf = new byte[8];
        BitConverter.GetBytes((uint)limit).CopyTo(inBuf, 0);
        var outBuf = new byte[outSize];
        if (!Native.DeviceIoControl(h, IOCTL_PC_ENUM_PROCESSES, inBuf, 8, outBuf, outSize, out int returned, IntPtr.Zero))
            return result;

        int count = returned / 48;
        for (int i = 0; i < count; i++)
        {
            int off = i * 48;
            uint pid = BitConverter.ToUInt32(outBuf, off);
            uint ppid = BitConverter.ToUInt32(outBuf, off + 4);
            int chars = (int)BitConverter.ToUInt32(outBuf, off + 8);
            chars = Math.Clamp(chars, 0, 15);
            string name = Encoding.Unicode.GetString(outBuf, off + 16, chars * 2);
            result.Add((pid, ppid, name));
        }
        return result;
    }

    public static string DriverStorePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "drivers", DriverFileName);

    /// <summary>Finds ProtectCleaner.sys next to the app or in ..\bin.</summary>
    public static string? FindDriverFile()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, DriverFileName),
            Path.Combine(AppContext.BaseDirectory, "..", "bin", DriverFileName),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "bin", DriverFileName),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "driver", "bin", DriverFileName),
        };
        foreach (var c in candidates)
        {
            var full = Path.GetFullPath(c);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    /// <summary>Copies the driver to System32\drivers, registers it as a kernel service and starts it.</summary>
    public static (bool Ok, string Message) InstallAndLoad()
    {
        var src = FindDriverFile();
        if (src is null)
            return (false, "未找到 ProtectCleaner.sys（请先运行 driver\\build.ps1 编译驱动）。");

        try
        {
            var dst = DriverStorePath;
            if (!string.Equals(Path.GetFullPath(src), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                File.Copy(src, dst, true);
        }
        catch (Exception ex)
        {
            return (false, $"复制驱动文件失败: {ex.Message}");
        }

        // Kernel drivers must be signed. On a normal machine an unsigned/test-signed driver
        // fails with error 577 (ERROR_INVALID_IMAGE_HASH).
        bool ok = Native.CreateAndStartKernelService(ServiceName, DisplayName,
            @"\SystemRoot\System32\drivers\" + DriverFileName, out int err);

        if (ok)
        {
            EventBus.Default.Publish(new DriverStatusChanged(true, StatusText()));
            return (true, "驱动已加载，保护进程可通过内核模式终止。");
        }

        string hint = err switch
        {
            577 => "错误 577：驱动未签名被系统拒绝。需开启测试签名（bcdedit /set testsigning on 并重启、关闭 Secure Boot）或使用正式签名的驱动。",
            1275 => "错误 1275：驱动被系统加载策略阻止。",
            1058 => "错误 1058：服务被禁用。",
            1060 => "错误 1060：服务创建失败。",
            _ => $"Win32 错误 {err}",
        };
        EventBus.Default.Publish(new DriverStatusChanged(false, StatusText()));
        return (false, $"驱动加载失败：{hint}（界面仍可在用户态完成清理）");
    }

    public static (bool Ok, string Message) UnloadAndRemove()
    {
        Native.StopService(ServiceName, 3000);
        bool deleted = Native.DeleteServiceByName(ServiceName, out int err);
        if (!deleted && err != (int)Native.ERROR_SERVICE_DOES_NOT_EXIST)
            if (err != (int)Native.ERROR_SERVICE_MARKED_FOR_DELETE)
            {
                EventBus.Default.Publish(new DriverStatusChanged(IsAvailable(out _), StatusText()));
                return (false, $"删除驱动服务失败：Win32 错误 {err}");
            }

        try
        {
            if (File.Exists(DriverStorePath))
            {
                File.Delete(DriverStorePath);
                EventBus.Default.Publish(new DriverStatusChanged(false, StatusText()));
                return (true, "驱动已卸载并删除。");
            }
        }
        catch
        {
            Native.ScheduleDeleteAtReboot(DriverStorePath);
            EventBus.Default.Publish(new DriverStatusChanged(false, StatusText()));
            return (true, "驱动服务已删除；文件将在重启后删除。");
        }
        EventBus.Default.Publish(new DriverStatusChanged(false, StatusText()));
        return (true, "驱动已卸载。");
    }

    public static void PublishStatus()
    {
        bool available = IsAvailable(out _);
        EventBus.Default.Publish(new DriverStatusChanged(available, StatusText()));
    }

    public static string StatusText()
    {
        if (IsAvailable(out uint ver))
            return $"驱动已加载 v{ver >> 16}.{ver & 0xFFFF}";
        int state = Native.GetServiceState(ServiceName);
        return state switch
        {
            4 => "驱动服务运行中（设备不可用）",
            1 => "驱动服务已停止",
            _ => "驱动未加载（用户态模式）",
        };
    }
}
