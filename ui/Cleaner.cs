using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace ProtectCleaner;

public sealed record CleanResult(bool RebootRequired, string Summary);

/// <summary>Cleanup engine. All progress is published on the EventBus (LogMessage / CleanProgress / ItemCleaned).</summary>
public static class Cleaner
{
    public static Task<CleanResult> CleanAsync(ScanItem item, bool useDriver, int index = 1, int total = 1,
        CancellationToken ct = default)
        => Task.Run(() => Clean(item, useDriver, index, total, ct), ct);

    private static void Log(string message) => EventBus.Default.Publish(new LogMessage(message));

    private static void Progress(int index, int total, string itemName, string message) =>
        EventBus.Default.Publish(new CleanProgress(index, total, itemName, message));

    private static CleanResult Clean(ScanItem item, bool useDriver, int index, int total, CancellationToken ct)
    {
        bool reboot = false;
        Log($"=== 清理 {item.Name} [{item.KindText}] ===");
        Progress(index, total, item.Name, $"正在清理 {item.Name} …");

        // ---- 1. stop service + kill related processes (two rounds in case of watchdog respawn) ----
        for (int round = 0; round < 2; round++)
        {
            ct.ThrowIfCancellationRequested();

            bool stopped = Native.StopService(item.Name, 4000);
            Log(stopped ? $"  服务 {item.Name}: 已停止" : $"  服务 {item.Name}: 停止未成功（可能受保护或正在运行内核驱动）");

            int killed = KillRelatedProcesses(item, useDriver, ct);
            if (killed > 0) Log($"  已结束 {killed} 个关联进程");

            Thread.Sleep(350);
            int state = Native.GetServiceState(item.Name);
            if (state is 1 or -1 && killed == 0 && stopped) break;
        }

        // ---- 2. disable + delete service ----
        if (Native.DisableService(item.Name))
            Log("  已将服务启动类型设为“禁用”");
        else
            Log("  设置服务启动类型失败（可能已删除或权限不足）");

        if (Native.DeleteServiceByName(item.Name, out int err))
        {
            Log("  服务删除成功 (DeleteService)");
        }
        else if (err == (int)Native.ERROR_SERVICE_DOES_NOT_EXIST)
        {
            Log("  服务已不存在");
        }
        else
        {
            Log($"  DeleteService 返回错误 {err}（错误 1072 = 已标记删除，重启后消失）");
            TryDeleteServiceRegistryKey(item.Name);
        }

        // ---- 3. files ----
        if (!string.IsNullOrWhiteSpace(item.Path))
        {
            var path = item.Path;
            if (File.Exists(path) || Directory.Exists(path))
            {
                bool removed = TryDeletePath(path, out bool scheduledReboot);
                reboot |= scheduledReboot;
                if (!removed) reboot = true;
            }
            else
            {
                Log($"  文件已不存在: {path}");
            }
        }

        // ---- 4. residual registry key ----
        if (Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + item.Name) is not null)
            TryDeleteServiceRegistryKey(item.Name);

        string summary = reboot
            ? $"{item.Name}: 需要在重启后完成清理（部分文件/驱动已计划在重启时删除）"
            : $"{item.Name}: 清理完成";
        Log("  " + summary);
        EventBus.Default.Publish(new ItemCleaned(item.Name, reboot));
        return new CleanResult(reboot, summary);
    }

    private static int KillRelatedProcesses(ScanItem item, bool useDriver, CancellationToken ct)
    {
        var targets = new Dictionary<int, string>();
        int selfPid = Environment.ProcessId;

        int svcPid = Native.GetServicePid(item.Name);
        if (svcPid > 4 && svcPid != selfPid) targets[svcPid] = item.Name;

        string? exePath = item.Kind == ItemKind.Service && item.Path.Length > 0 ? item.Path : null;
        string? exeName = exePath is not null ? Path.GetFileNameWithoutExtension(exePath) : null;
        string? dir = exePath is not null ? Path.GetDirectoryName(exePath) : null;

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id <= 4 || p.Id == selfPid) continue;
                if (targets.ContainsKey(p.Id)) continue;

                bool match = false;
                string? mainPath = null;
                try { mainPath = p.MainModule?.FileName; } catch { /* access denied */ }

                if (exePath is not null)
                {
                    if (mainPath is not null && mainPath.Equals(exePath, StringComparison.OrdinalIgnoreCase))
                        match = true;
                    else if (mainPath is not null && dir is not null &&
                             mainPath.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        match = true;
                    else if (exeName is not null &&
                             p.ProcessName.Equals(exeName, StringComparison.OrdinalIgnoreCase))
                        match = true;
                }

                if (match) targets[p.Id] = p.ProcessName;
            }
            catch { /* ignore */ }
        }

        int killed = 0;
        foreach (var (pid, name) in targets)
        {
            ct.ThrowIfCancellationRequested();
            bool ok = false;

            if (useDriver && DriverClient.IsAvailable())
            {
                int status = DriverClient.KillProcess((uint)pid);
                if (status == 0)
                {
                    Log($"  内核驱动已终止进程 PID {pid} ({name})");
                    ok = true;
                }
                else
                {
                    Log($"  驱动终止 PID {pid} 失败 (NTSTATUS 0x{status:X8})，尝试用户态终止");
                }
            }

            if (!ok)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    p.Kill(true);
                    p.WaitForExit(2000);
                    Log($"  已终止进程 PID {pid} ({name})");
                    ok = true;
                }
                catch (ArgumentException) { ok = true; /* already gone */ }
                catch (Exception ex)
                {
                    Log($"  无法终止 PID {pid} ({name}): {ex.Message}");
                }
            }

            if (ok)
            {
                killed++;
                Thread.Sleep(120);
            }
        }
        return killed;
    }

    private static bool TryDeletePath(string path, out bool scheduledReboot)
    {
        scheduledReboot = false;
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                Log($"  已删除文件: {path}");
                return true;
            }
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
                Log($"  已删除目录: {path}");
                return true;
            }
            return true;
        }
        catch (Exception ex)
        {
            Log($"  直接删除失败: {ex.Message}，尝试获取所有权...");
        }

        TakeOwnership(path);

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                Log($"  已删除文件: {path}");
                return true;
            }
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
                Log($"  已删除目录: {path}");
                return true;
            }
            return true;
        }
        catch (Exception ex)
        {
            Log($"  获取所有权后仍无法删除: {ex.Message}");
        }

        // Still locked (e.g. loaded kernel driver): schedule deletion at next boot.
        if (File.Exists(path))
        {
            if (Native.ScheduleDeleteAtReboot(path))
            {
                Log($"  已计划重启后删除: {path}");
                scheduledReboot = true;
            }
            else
            {
                Log($"  计划重启后删除失败 (Win32 {System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
            }
            return false;
        }

        if (Directory.Exists(path))
        {
            int scheduled = 0;
            try
            {
                foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    if (Native.ScheduleDeleteAtReboot(f)) scheduled++;
                }
                if (Native.ScheduleDeleteAtReboot(path)) scheduled++;
            }
            catch (Exception ex)
            {
                Log($"  枚举残留文件失败: {ex.Message}");
            }
            Log($"  目录无法立即删除，已计划重启后删除 {scheduled} 项: {path}");
            scheduledReboot = scheduled > 0;
            return false;
        }
        return false;
    }

    private static void TakeOwnership(string path)
    {
        try
        {
            var isDir = Directory.Exists(path);
            string args = isDir
                ? $"/F \"{path}\" /A /R /D Y"
                : $"/F \"{path}\" /A";
            RunTool("takeown.exe", args);
            string grant = isDir
                ? $"\"{path}\" /grant *S-1-5-32-544:F /T /C /Q"
                : $"\"{path}\" /grant *S-1-5-32-544:F /C /Q";
            RunTool("icacls.exe", grant);
            Log("  已重置文件所有权/权限 (takeown + icacls)");
        }
        catch (Exception ex)
        {
            Log($"  重置所有权失败: {ex.Message}");
        }
    }

    private static void RunTool(string exe, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            p?.WaitForExit(20000);
        }
        catch { /* best effort */ }
    }

    private static void TryDeleteServiceRegistryKey(string name)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            hklm.DeleteSubKeyTree(@"SYSTEM\CurrentControlSet\Services\" + name, throwOnMissingSubKey: false);
            Log("  已清理服务注册表项");
        }
        catch (Exception ex)
        {
            Log($"  清理服务注册表项失败: {ex.Message}（重启后再试或使用注册表编辑器手动删除）");
        }
    }
}
