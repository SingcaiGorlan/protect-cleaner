using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ProtectCleaner;

namespace ProtectCleaner.CrossCli;

/// <summary>
/// Cross-platform CLI (Windows / macOS / Linux).
/// Cleaning requires Windows (SCM, registry, kernel driver); on other platforms this build
/// provides release/update utilities only.
/// </summary>
internal static class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static async Task<int> Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h") || args.Contains("help"))
        {
            PrintHelp();
            return args.Length == 0 ? 2 : 0;
        }
        if (args.Contains("--version") || args.Contains("-V") || args.Contains("version"))
        {
            Console.WriteLine($"pctl {UpdateService.CurrentVersionText} (ProtectCleaner CLI, {PlatformName()})");
            return 0;
        }

        var cmd = args[0].ToLowerInvariant();
        bool json = args.Contains("--json");
        try
        {
            switch (cmd)
            {
                case "info":
                case "about":
                    return CmdInfo(json);
                case "update":
                    return await CmdUpdate(args, json);
                case "scan":
                case "clean":
                case "stop":
                case "kill":
                case "driver":
                case "export":
                    if (IsWindows)
                    {
                        Console.Error.WriteLine("✗ 此发行版为跨平台更新客户端。Windows 清理命令请使用 Windows 版（安装包 / 便携版中的 pctl.exe）。");
                        return 2;
                    }
                    Console.Error.WriteLine("✗ 清理功能仅支持 Windows（SCM / 注册表 / 内核驱动为 Windows 专有机制）。");
                    Console.Error.WriteLine("  本平台可用: pctl info | pctl update check | pctl update download");
                    return 2;
                default:
                    Console.Error.WriteLine($"✗ 未知命令: {cmd}");
                    PrintHelp();
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("✗ 执行失败: " + ex.Message);
            return 1;
        }
    }

    private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    private static string PlatformName()
    {
        var os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos"
            : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux" : "unknown";
        var arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        return $"{os}-{arch}";
    }

    private static int CmdInfo(bool json)
    {
        var settings = SettingsStore.Load();
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                tool = "pctl",
                version = UpdateService.CurrentVersionText,
                platform = PlatformName(),
                cleaningSupported = IsWindows,
                feed = settings.UpdateFeedUrl,
                channel = settings.UpdateChannel,
                releasePage = "https://singcaigorlan.github.io/protect-cleaner/",
                repo = "https://github.com/SingcaiGorlan/protect-cleaner",
            }, JsonOpts));
            return 0;
        }
        Console.WriteLine($"ProtectCleaner CLI {UpdateService.CurrentVersionText}  ({PlatformName()})");
        Console.WriteLine($"清理功能支持: {(IsWindows ? "是（请使用 Windows 版 pctl.exe）" : "否（清理仅支持 Windows）")}");
        Console.WriteLine($"更新订阅源: {settings.UpdateFeedUrl}");
        Console.WriteLine($"频道: {settings.UpdateChannel}");
        Console.WriteLine("发布页: https://singcaigorlan.github.io/protect-cleaner/");
        Console.WriteLine("仓库:   https://github.com/SingcaiGorlan/protect-cleaner");
        return 0;
    }

    private static string? GetOpt(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }

    private static async Task<int> CmdUpdate(string[] args, bool json)
    {
        var sub = args.Length > 1 && !args[1].StartsWith("-") ? args[1].ToLowerInvariant() : "check";
        var settings = SettingsStore.Load();
        var feed = GetOpt(args, "--feed") ?? settings.UpdateFeedUrl;
        var channel = GetOpt(args, "--channel") ?? settings.UpdateChannel ?? "stable";

        if (sub == "check")
        {
            string message = "";
            bool hasUpdate = false, failed = false;
            UpdateInfo? info = null;
            using var s1 = EventBus.Default.Subscribe<UpdateCheckCompleted>(e =>
            {
                message = e.Message; hasUpdate = e.HasUpdate; info = e.Info;
                failed = info is null && (message.StartsWith("检查更新失败") || message.Contains("未配置") || message.Contains("无效") || message.Contains("没有订阅频道"));
            });
            var result = await UpdateService.CheckAsync(feed, channel);
            if (json)
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    current = UpdateService.CurrentVersionText,
                    platform = PlatformName(),
                    channel, feed, hasUpdate, failed,
                    latest = info?.LatestVersion.ToString(3),
                    released = info?.Released,
                    notes = info?.Notes,
                    assets = info?.Manifest.Assets.Select(a => new { rid = a.Rid, file = a.File, url = a.Url, sha256 = a.Sha256, size = a.Size }),
                    message,
                }, JsonOpts));
            }
            else if (failed) Console.Error.WriteLine("✗ " + message);
            else if (hasUpdate && info is not null)
            {
                Console.WriteLine("! " + message);
                if (!string.IsNullOrWhiteSpace(info.Notes)) Console.WriteLine(info.Notes);
                if (info.Manifest.Assets.Count > 0)
                    foreach (var a in info.Manifest.Assets) Console.WriteLine($"  {a.Rid,-14} {a.Url}");
            }
            else Console.WriteLine("✓ " + message);
            return result is not null ? 10 : (failed ? 1 : 0);
        }

        if (sub == "download")
        {
            UpdateInfo? info = await UpdateService.CheckAsync(feed, channel);
            if (info is null) { Console.WriteLine("✓ 已是最新版本，无需下载。"); return 0; }
            if (!IsWindows)
            {
                Console.WriteLine("当前平台不自动替换程序；下载地址：");
                foreach (var a in info.Manifest.Assets) Console.WriteLine($"  {a.Rid,-14} {a.Url}");
                return 0;
            }
            bool ok = false; string msg = "";
            using var s2 = EventBus.Default.Subscribe<UpdateDownloadCompleted>(e => { ok = e.Success; msg = e.Message; });
            await UpdateService.DownloadAndStageAsync(info);
            if (ok) Console.WriteLine("✓ " + msg); else Console.Error.WriteLine("✗ " + msg);
            return ok ? 0 : 1;
        }

        if (sub == "apply")
        {
            if (!IsWindows) { Console.Error.WriteLine("✗ 自动应用更新仅支持 Windows。"); return 2; }
            if (!UpdateService.HasStagedUpdate) { Console.Error.WriteLine("✗ 没有已下载的更新，请先运行: pctl update download"); return 1; }
            UpdateService.LaunchApplyScript();
            Console.WriteLine("更新脚本已启动；本进程退出后将替换文件并重启 ProtectCleaner.exe。");
            return 0;
        }

        Console.Error.WriteLine("用法: pctl update <check|download|apply> [--feed <url>] [--channel stable|beta] [--json]");
        return 2;
    }

    private static void PrintHelp()
    {
        Console.WriteLine($@"ProtectCleaner CLI (pctl) {UpdateService.CurrentVersionText} — 跨平台版本 ({PlatformName()})

用法:
  pctl info [--json]
  pctl update check [--feed <url>] [--channel stable|beta] [--json]
  pctl update download [--feed <url>] [--channel stable|beta]
  pctl update apply                (仅 Windows)
  pctl --version | --help

说明:
  - 清理功能（scan / clean / stop / kill / driver / export）仅 Windows 支持，请使用 Windows 版
    ProtectCleaner 安装包 / 便携版中的 pctl.exe。
  - 本跨平台发行版用于：版本与发布信息、联网更新清单检查与下载（退出码 10 = 有新版本）。
  - 默认订阅源: {UpdateService.DefaultFeedUrl}
  - 发布页: https://singcaigorlan.github.io/protect-cleaner/
");
    }
}
