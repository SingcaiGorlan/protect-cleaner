using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ProtectCleaner;

namespace ProtectCleaner.Cli;

internal static class Program
{
    private static bool _color = true;
    private static bool _quiet;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int nStdHandle);
    [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);
    [DllImport("kernel32.dll")] private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    private static async Task<int> Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { /* redirected / no console */ }
        EnableAnsi();

        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h") || args.Contains("help"))
        {
            PrintHelp();
            return args.Length == 0 ? 2 : 0;
        }
        if (args.Contains("--version") || args.Contains("-V") || args.Contains("version"))
        {
            Console.WriteLine($"pctl {UpdateService.CurrentVersionText} (ProtectCleaner CLI)");
            return 0;
        }

        ParsedArgs parsed;
        try { parsed = ParsedArgs.Parse(args); }
        catch (ArgumentException ex) { Err(ex.Message); return 2; }

        _quiet = parsed.Flag("--quiet") || parsed.Flag("-q");
        if (parsed.Flag("--no-color") || Environment.GetEnvironmentVariable("NO_COLOR") is not null) _color = false;

        var cmd = parsed.Positional[0].ToLowerInvariant();
        if (cmd is "clean" or "stop")
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            if (!principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            {
                Err("该命令需要管理员权限：请从“以管理员身份运行”的终端（或管理员 PowerShell/CMD）执行 pctl。");
                return 1;
            }
        }
        try
        {
            switch (cmd)
            {
                case "scan": return CmdScan(parsed);
                case "clean": return await CmdClean(parsed);
                case "stop": return CmdStop(parsed);
                case "kill": return CmdKill(parsed);
                case "driver": return CmdDriver(parsed);
                case "update": return await CmdUpdate(parsed);
                case "export": return CmdExport(parsed);
                case "serve": return await CmdServe(parsed);
                default:
                    Err($"未知命令: {cmd}");
                    PrintHelp();
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Err("执行失败: " + ex.Message);
            return 1;
        }
    }

    // ------------------------------------------------------------------ console helpers

    private static void EnableAnsi()
    {
        if (Console.IsOutputRedirected) { _color = false; return; }
        try
        {
            var h = GetStdHandle(-11);
            if (GetConsoleMode(h, out uint mode) && SetConsoleMode(h, mode | 0x0004)) return;
        }
        catch { }
        _color = false;
    }

    private static string C(string text, string code) =>
        _color && !string.IsNullOrEmpty(code) ? $"\x1b[{code}m{text}\x1b[0m" : text;

    private static void Info(string text) { if (!_quiet) Console.WriteLine(text); }
    private static void Ok(string text) => Console.WriteLine(C("✓ ", "32") + text);
    private static void Warn(string text) => Console.WriteLine(C("! ", "33") + text);
    private static void Err(string text) => Console.Error.WriteLine(C("✗ ", "31") + text);

    private static string Pad(string text, int width)
    {
        if (text.Length > width) return text.Substring(0, Math.Max(0, width - 1)) + "…";
        return text.PadRight(width);
    }

    // ------------------------------------------------------------------ commands

    private static IEnumerable<ScanItem> ApplyFilter(IEnumerable<ScanItem> items, ParsedArgs a)
    {
        if (a.Flag("--high")) items = items.Where(i => i.Risk == RiskLevel.High);
        if (a.Flag("--running")) items = items.Where(i => i.State == "运行中");
        var filter = a.Get("--filter");
        if (!string.IsNullOrWhiteSpace(filter))
        {
            var tokens = filter.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            items = items.Where(it => tokens.All(t =>
                it.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                it.DisplayName.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                it.KindText.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                it.State.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                it.StartText.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                it.Signer.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                it.Path.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                it.Note.Contains(t, StringComparison.OrdinalIgnoreCase)));
        }
        return items;
    }

    private static int CmdScan(ParsedArgs a)
    {
        var items = Scanner.Scan();
        var list = ApplyFilter(items, a).ToList();

        if (a.Flag("--json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(list.Select(i => new
            {
                name = i.Name,
                displayName = i.DisplayName,
                kind = i.KindText,
                state = i.State,
                startMode = i.StartText,
                risk = i.RiskText,
                pid = i.Pid,
                signer = i.Signer,
                path = i.Path,
                note = i.Note,
            }), JsonOpts));
            return 0;
        }

        if (list.Count == 0)
        {
            Info("没有匹配的组件。");
            return 0;
        }

        if (!_quiet)
        {
            Console.WriteLine(C($"{"风险",-4} {"类型",-4} {"状态",-6} {"启动",-4} {"PID",-6} {"签名者",-24} {"名称",-28} 路径", "1"));
            Console.WriteLine(C(new string('─', 110), "90"));
        }
        foreach (var it in list)
        {
            var riskPlain = Pad(it.RiskText, 4);
            var risk = it.Risk == RiskLevel.High ? C(riskPlain, "31;1") : it.Risk == RiskLevel.Medium ? C(riskPlain, "33") : C(riskPlain, "90");
            var state = it.State == "运行中" ? C(Pad(it.State, 6), "32") : C(Pad(it.State, 6), "90");
            var line = $"{risk} {Pad(it.KindText, 4)} {state} {Pad(it.StartText, 4)} {(it.Pid > 0 ? it.Pid.ToString() : "-"),-6} {Pad(it.Signer, 24)} {Pad(it.Name, 28)} {C(it.Path, "90")}";
            Console.WriteLine(line);
        }
        Info($"共 {list.Count} 项（高危 {list.Count(i => i.Risk == RiskLevel.High)}，运行中 {list.Count(i => i.State == "运行中")}）");
        return 0;
    }

    private static async Task<int> CmdClean(ParsedArgs a)
    {
        bool yes = a.Flag("--yes") || a.Flag("-y");
        bool useDriver = DriverClient.IsAvailable(out _);
        string? extraPath = a.Get("--path");
        var names = a.Positional.Skip(1).ToList();

        var scan = Scanner.Scan();
        var targets = new List<ScanItem>();

        if (a.Flag("--high"))
            targets.AddRange(scan.Where(i => i.Risk == RiskLevel.High));

        foreach (var name in names)
        {
            var item = scan.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                item = new ScanItem
                {
                    Name = name,
                    DisplayName = name,
                    Kind = ItemKind.Service,
                    Path = extraPath ?? "",
                    Note = "未在扫描结果中找到，按服务名直接清理",
                };
                extraPath = null;
            }
            else if (!string.IsNullOrEmpty(extraPath) && string.IsNullOrEmpty(item.Path))
            {
                item = new ScanItem
                {
                    Name = item.Name, DisplayName = item.DisplayName, Kind = item.Kind,
                    State = item.State, StartMode = item.StartMode, Signer = item.Signer,
                    Path = extraPath, Pid = item.Pid, Risk = item.Risk, Note = item.Note,
                };
                extraPath = null;
            }
            targets.Add(item);
        }

        if (targets.Count == 0)
        {
            Err("没有指定要清理的目标。用法: pctl clean <服务名...> | pctl clean --high");
            return 2;
        }

        if (!yes)
        {
            if (Console.IsInputRedirected)
            {
                Err("非交互环境下请加 --yes 确认清理。");
                return 2;
            }
            Console.Write($"将清理 {targets.Count} 项：{string.Join(", ", targets.Select(t => t.Name))}\n确认继续? [y/N] ");
            var ans = Console.ReadLine()?.Trim();
            if (!string.Equals(ans, "y", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(ans, "yes", StringComparison.OrdinalIgnoreCase) &&
                ans != "是")
            {
                Info("已取消。");
                return 1;
            }
        }

        var subs = new List<IDisposable>();
        if (!_quiet)
        {
            subs.Add(EventBus.Default.Subscribe<LogMessage>(e => Console.WriteLine(C("  " + e.Text, "90"))));
            subs.Add(EventBus.Default.Subscribe<CleanProgress>(e => Console.WriteLine(C($"[{e.Index}/{e.Total}] {e.Message}", "36"))));
        }

        bool reboot = false;
        int done = 0;
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var result = await Cleaner.CleanAsync(targets[i], useDriver, i + 1, targets.Count);
                reboot |= result.RebootRequired;
                done++;
                Console.WriteLine((result.RebootRequired ? C("! ", "33") : C("✓ ", "32")) + result.Summary);
            }
        }
        finally
        {
            foreach (var s in subs) s.Dispose();
        }

        Info($"清理完成 {done} 项" + (reboot ? "；部分驱动/文件已计划重启后删除（退出码 3）" : ""));
        return reboot ? 3 : 0;
    }

    private static int CmdStop(ParsedArgs a)
    {
        var names = a.Positional.Skip(1).ToList();
        if (names.Count == 0) { Err("用法: pctl stop <服务名...>"); return 2; }
        int fail = 0;
        foreach (var name in names)
        {
            bool stopped = Native.StopService(name, 4000);
            bool disabled = Native.DisableService(name);
            if (stopped && disabled) Ok($"{name}: 已停止并设为禁用");
            else
            {
                Warn($"{name}: 停止 {(stopped ? "成功" : "失败/未运行")}，禁用 {(disabled ? "成功" : "失败")}");
                if (!stopped && !disabled) fail++;
            }
        }
        return fail > 0 ? 1 : 0;
    }

    private static int CmdKill(ParsedArgs a)
    {
        var raw = a.Positional.Skip(1).ToList();
        if (raw.Count == 0) { Err("用法: pctl kill <PID...>"); return 2; }
        var pids = new List<int>();
        foreach (var s in raw)
        {
            if (!int.TryParse(s, out int pid) || pid <= 0) { Err($"无效 PID: {s}"); return 2; }
            pids.Add(pid);
        }

        bool hasDriver = DriverClient.IsAvailable(out _);
        int fail = 0;
        foreach (var pid in pids)
        {
            bool ok = false;
            string how = "";
            if (hasDriver)
            {
                int st = DriverClient.KillProcess((uint)pid);
                if (st == 0) { ok = true; how = "内核驱动"; }
            }
            if (!ok)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    p.Kill(true);
                    p.WaitForExit(2000);
                    ok = true;
                    how = "用户态";
                }
                catch (ArgumentException) { Info($"PID {pid} 已不存在"); ok = true; }
                catch (Exception ex) { Err($"PID {pid} 终止失败: {ex.Message}"); fail++; }
            }
            if (ok && how.Length > 0) Ok($"已通过{how}终止 PID {pid}");
        }
        return fail > 0 ? 1 : 0;
    }

    private static int CmdDriver(ParsedArgs a)
    {
        var sub = (a.Positional.Skip(1).FirstOrDefault() ?? "status").ToLowerInvariant();
        switch (sub)
        {
            case "status":
            {
                bool available = DriverClient.IsAvailable(out uint ver);
                string text = DriverClient.StatusText();
                if (a.Flag("--json"))
                {
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        available,
                        version = available ? $"{(ver >> 16)}.{ver & 0xFFFF}" : null,
                        serviceState = Native.GetServiceState(DriverClient.ServiceName),
                        storePath = DriverClient.DriverStorePath,
                        text,
                    }, JsonOpts));
                    return 0;
                }
                Console.WriteLine(text);
                Console.WriteLine($"服务状态: {Native.GetServiceState(DriverClient.ServiceName)} (1=停止, 4=运行中, -1=未安装)");
                Console.WriteLine($"驱动文件: {DriverClient.DriverStorePath} (存在={File.Exists(DriverClient.DriverStorePath)})");
                return 0;
            }
            case "install":
            {
                var (ok, msg) = DriverClient.InstallAndLoad();
                if (ok) Ok(msg); else Err(msg);
                return ok ? 0 : 1;
            }
            case "uninstall":
            {
                var (ok, msg) = DriverClient.UnloadAndRemove();
                if (ok) Ok(msg); else Err(msg);
                return ok ? 0 : 1;
            }
            default:
                Err("用法: pctl driver <status|install|uninstall>");
                return 2;
        }
    }

    private static async Task<int> CmdUpdate(ParsedArgs a)
    {
        var sub = (a.Positional.Skip(1).FirstOrDefault() ?? "check").ToLowerInvariant();
        var settings = SettingsStore.Load();
        var feed = a.Get("--feed") ?? settings.UpdateFeedUrl;
        var channel = a.Get("--channel") ?? settings.UpdateChannel ?? "stable";

        switch (sub)
        {
            case "check":
            {
                string message = "";
                bool hasUpdate = false;
                UpdateInfo? info = null;
                using var sub1 = EventBus.Default.Subscribe<UpdateCheckCompleted>(e =>
                {
                    message = e.Message; hasUpdate = e.HasUpdate; info = e.Info;
                });
                var result = await UpdateService.CheckAsync(feed, channel);
                bool failed = result is null &&
                    (message.StartsWith("检查更新失败") || message.Contains("未配置") || message.Contains("无效") || message.Contains("没有订阅频道"));
                if (a.Flag("--json"))
                {
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        current = UpdateService.CurrentVersionText,
                        channel,
                        feed,
                        hasUpdate,
                        failed,
                        latest = info?.LatestVersion.ToString(3),
                        released = info?.Released,
                        notes = info?.Notes,
                        asset = info?.Asset is null ? null : new
                        {
                            file = info.Asset.File,
                            url = info.Asset.Url,
                            sha256 = info.Asset.Sha256,
                            size = info.Asset.Size,
                        },
                        message,
                    }, JsonOpts));
                }
                else if (failed)
                {
                    Err(message);
                }
                else if (hasUpdate && info is not null)
                {
                    Warn(message);
                    if (!string.IsNullOrWhiteSpace(info.Notes)) Console.WriteLine(info.Notes);
                    if (info.Asset is not null) Console.WriteLine($"下载地址: {info.Asset.Url}\nSHA-256: {info.Asset.Sha256}");
                }
                else
                {
                    Ok(message);
                }
                if (result is not null) return 10;
                return failed ? 1 : 0;
            }
            case "download":
            {
                UpdateInfo? info = null;
                int lastPct = -1;
                using var p1 = EventBus.Default.Subscribe<UpdateProgress>(e =>
                {
                    int pct = (int)e.Percent;
                    if (pct / 10 == lastPct) return;
                    lastPct = pct / 10;
                    if (!_quiet) Console.WriteLine(C($"  {e.Status} ({e.Percent:F0}%)", "90"));
                });
                bool ok = false;
                string message = "";
                using var p2 = EventBus.Default.Subscribe<UpdateDownloadCompleted>(e => { ok = e.Success; message = e.Message; });
                info = await UpdateService.CheckAsync(feed, channel);
                if (info is null)
                {
                    Info("当前已是最新版本，无需下载。");
                    return 0;
                }
                await UpdateService.DownloadAndStageAsync(info);
                if (ok) Ok(message); else Err(message);
                return ok ? 0 : 1;
            }
            case "apply":
            {
                if (!UpdateService.HasStagedUpdate)
                {
                    Err("没有已下载的更新，请先运行: pctl update download");
                    return 1;
                }
                var script = UpdateService.LaunchApplyScript();
                Console.WriteLine("更新脚本已启动；本进程退出后将替换文件并重启 ProtectCleaner.exe。");
                Console.WriteLine(C($"  script: {script}", "90"));
                return 0;
            }
            default:
                Err("用法: pctl update <check|download|apply> [--feed <url>] [--channel stable|beta]");
                return 2;
        }
    }

    private static int CmdExport(ParsedArgs a)
    {
        var file = a.Positional.Skip(1).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(file)) { Err("用法: pctl export <file.csv> [--filter <text>] [--high] [--running]"); return 2; }
        var list = ApplyFilter(Scanner.Scan(), a).ToList();
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("选中,名称,显示名称,类型,状态,启动类型,风险,PID,签名者,路径,备注");
            foreach (var it in list)
            {
                sb.AppendLine(string.Join(",",
                    "否", Csv(it.Name), Csv(it.DisplayName), Csv(it.KindText), Csv(it.State), Csv(it.StartText),
                    Csv(it.RiskText), Csv(it.Pid.ToString()), Csv(it.Signer), Csv(it.Path), Csv(it.Note)));
            }
            var full = Path.GetFullPath(file);
            File.WriteAllText(full, sb.ToString(), new UTF8Encoding(true));
            Ok($"已导出 {list.Count} 项到 {full}");
            return 0;
        }
        catch (Exception ex)
        {
            Err("导出失败: " + ex.Message);
            return 1;
        }
    }

    private static string Csv(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }

    private static async Task<int> CmdServe(ParsedArgs a)
    {
        int port = 8766;
        var portText = a.Get("--port");
        if (!string.IsNullOrWhiteSpace(portText) && (!int.TryParse(portText, out port) || port < 1 || port > 65535))
        {
            Err("无效端口: " + portText);
            return 2;
        }
        var bind = a.Get("--bind") ?? "0.0.0.0";
        var token = a.Get("--token");
        if (string.IsNullOrWhiteSpace(token))
        {
            var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(4);
            token = Convert.ToHexString(bytes).ToLowerInvariant();
        }
        var server = new AgentServer(port, bind, token);
        await server.RunAsync();
        return 0;
    }

    // ------------------------------------------------------------------ help

    private static void PrintHelp()
    {
        Console.WriteLine($@"ProtectCleaner CLI (pctl) v{UpdateService.CurrentVersionText} — 顽固服务 / 自保护组件清理命令行接口

用法:
  pctl scan [--json] [--high] [--running] [--filter <关键词>]
  pctl clean <服务名...> [--yes] [--path <目录>]
  pctl clean --high [--yes]
  pctl stop <服务名...>
  pctl kill <PID...>
  pctl driver <status|install|uninstall> [--json]
  pctl update <check|download|apply> [--feed <url>] [--channel stable|beta] [--json]
  pctl export <文件.csv> [--high] [--running] [--filter <关键词>]
  pctl serve [--port 8766] [--bind 0.0.0.0|127.0.0.1] [--token <token>]   # 局域网远程 API（供跨平台客户端连接）
  pctl --version | --help

全局选项:
  -q, --quiet      减少日志输出
      --no-color   禁用 ANSI 颜色（也支持环境变量 NO_COLOR）
      --json       以 JSON 输出（scan / driver status / update check）

示例:
  pctl scan --high --running
  pctl clean AlibabaProtect --yes --path ""C:\Program Files (x86)\AlibabaProtect""
  pctl clean --high --yes
  pctl kill 2796
  pctl driver status
  pctl update check
  pctl update download --channel stable && pctl update apply
  pctl export %USERPROFILE%\Desktop\report.csv --high

退出码:
  0  成功
  1  失败 / 已取消
  2  用法错误
  3  清理完成，但部分内容需要重启后生效
  10 检查更新时发现可用新版本

说明:
  - 清理过程复用与界面完全相同的事件管线（EventBus），日志与进度输出到控制台。
  - 若内核驱动 ProtectCleaner.sys 已加载，kill/clean 优先通过内核驱动结束进程。
  - update 默认订阅源: {UpdateService.DefaultFeedUrl}
");
    }

    // ------------------------------------------------------------------ argument parser

    private sealed class ParsedArgs
    {
        public List<string> Positional { get; } = new();
        private readonly Dictionary<string, string?> _options = new();

        public bool Flag(string name) => _options.ContainsKey(name);
        public string? Get(string name) => _options.TryGetValue(name, out var v) ? v : null;

        private static readonly HashSet<string> Flags = new(StringComparer.Ordinal)
        {
            "--json", "--high", "--running", "--yes", "-y", "--quiet", "-q", "--no-color",
            "--help", "-h", "--version", "-V",
        };

        private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
        {
            "--filter", "--path", "--feed", "--channel", "--port", "--bind", "--token",
        };

        public static ParsedArgs Parse(string[] args)
        {
            var p = new ParsedArgs();
            for (int i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (arg == "--") { for (int j = i + 1; j < args.Length; j++) p.Positional.Add(args[j]); break; }
                if (arg.StartsWith("--") && arg.Contains('='))
                {
                    int eq = arg.IndexOf('=');
                    var name = arg.Substring(0, eq);
                    var value = arg.Substring(eq + 1);
                    if (ValueOptions.Contains(name)) { p._options[name] = value; continue; }
                    if (Flags.Contains(name)) { p._options[name] = value; continue; }
                    throw new ArgumentException($"未知选项: {name}");
                }
                if (Flags.Contains(arg)) { p._options[arg] = null; continue; }
                if (ValueOptions.Contains(arg))
                {
                    if (i + 1 >= args.Length) throw new ArgumentException($"选项 {arg} 需要一个值");
                    p._options[arg] = args[++i];
                    continue;
                }
                if (arg.StartsWith("-") && arg.Length > 1 && !arg.StartsWith("--"))
                    throw new ArgumentException($"未知选项: {arg}");
                p.Positional.Add(arg);
            }
            if (p.Positional.Count == 0 && !p.Flag("--help") && !p.Flag("--version"))
                throw new ArgumentException("缺少命令");
            return p;
        }
    }
}
