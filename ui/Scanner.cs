using System.Diagnostics;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace ProtectCleaner;

public static class Scanner
{
    private static readonly (string Pattern, string Family)[] KnownFamilies =
    {
        ("AlibabaProtect|AliPaladin", "阿里 AlibabaProtect 自保护组件"),
        ("HoYo|mhyprot", "米哈游反作弊 HoYoProtect"),
        ("ACE-|AntiCheatExpert|SGuard", "腾讯 ACE 反作弊"),
        ("TenProtect|TenTP|QQProtect|QQPC|QQPCTray", "腾讯游戏保护 / 电脑管家"),
        ("qutmdrv|sysdiag|\\b360\\b|360[A-Za-z]", "360 安全组件"),
        ("Kingsoft|ksafe|\\bkav\\b", "金山毒霸组件"),
        ("BaiduProtect|baidup|Baidu", "百度组件"),
        ("Xunlei|ThunderPlatform", "迅雷组件"),
        ("Sogou", "搜狗输入法组件"),
        ("Alipay|Aliedr|alibiz", "支付宝安全组件"),
        ("npgg|EasyAntiCheat|BEService|vgk|Vanguard|BattlEye|PGL", "网游反作弊驱动"),
    };

    private static readonly string WindowsDir =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    private static readonly Dictionary<int, string> StartNames = new()
    {
        [0] = "引导", [1] = "系统", [2] = "自动", [3] = "手动", [4] = "禁用",
    };

    public static List<ScanItem> Scan()
    {
        var sw = Stopwatch.StartNew();
        EventBus.Default.Publish(new ScanStarted());
        var items = new List<ScanItem>();
        using var servicesKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        if (servicesKey is null) return items;

        foreach (var name in servicesKey.GetSubKeyNames())
        {
            using var key = servicesKey.OpenSubKey(name);
            if (key is null) continue;

            int type = ToInt(key.GetValue("Type"));
            if (type == 0) continue;

            bool isDriver = (type & 0x0F) is 1 or 2 or 8;   // kernel / file system driver
            bool isWin32 = (type & 0x30) != 0;               // win32 own/shared process
            if (!isDriver && !isWin32) continue;

            int start = ToInt(key.GetValue("Start"));
            string rawImage = key.GetValue("ImagePath") as string ?? "";
            string display = key.GetValue("DisplayName") as string ?? name;
            string path = ResolveImagePath(rawImage);
            string signer = GetSigner(path);
            bool isMs = signer.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
            string? family = MatchFamily(name, display, path);

            if (isMs && family is null) continue;   // Microsoft signed component: not our business
            if (string.IsNullOrWhiteSpace(path)) continue;      // built-in kernel driver without image path
            bool inWindowsDir = path.StartsWith(WindowsDir, StringComparison.OrdinalIgnoreCase);
            // Inbox components are catalog-signed (no embedded certificate), so their signer shows
            // as unknown. Anything living under the Windows directory is treated as a system file.
            if (inWindowsDir && family is null) continue;

            int state = Native.GetServiceState(name);
            int pid = state == 4 ? Native.GetServicePid(name) : 0;
            bool isAuto = start is 0 or 1 or 2;
            bool outsideWindows = path.Length > 0 &&
                                  !path.StartsWith(WindowsDir, StringComparison.OrdinalIgnoreCase);
            bool inUserWritable = outsideWindows && (
                path.Contains(@"\ProgramData\", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(@"\Users\", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase));

            RiskLevel risk;
            string note;
            if (family is not null)
            {
                risk = RiskLevel.High;
                note = family;
            }
            else if (isDriver && isAuto)
            {
                risk = RiskLevel.High;
                note = isMs ? "" : "非微软签名的自动启动内核驱动，可能具备自保护能力";
            }
            else if (!isDriver && isAuto && inUserWritable)
            {
                risk = RiskLevel.High;
                note = "自动启动且位于用户可写目录，常见于常驻/自保护类软件";
            }
            else if (!isDriver && isAuto && outsideWindows)
            {
                risk = RiskLevel.Medium;
                note = "非微软签名的自动启动服务";
            }
            else if (isDriver && !isMs && outsideWindows)
            {
                risk = RiskLevel.Medium;
                note = "非系统目录中的内核驱动";
            }
            else
            {
                risk = RiskLevel.Low;
                note = isMs ? "" : "非微软签名组件";
            }

            if (state == 1 && !isAuto && risk == RiskLevel.Low)
                continue;   // stopped manual low-risk component: ignore

            if (state == 4 && start == 4)
                note = string.IsNullOrEmpty(note) ? "已禁用但驱动仍在运行（等待重启）" : note + "；已禁用但仍在运行（等待重启）";
            if (state == 4 && isDriver && start == 4)
                risk = RiskLevel.High;

            items.Add(new ScanItem
            {
                Name = name,
                DisplayName = display,
                Kind = isDriver ? ItemKind.Driver : ItemKind.Service,
                State = StateText(state),
                StartMode = StartNames.TryGetValue(start, out var st) ? st : start.ToString(),
                Signer = string.IsNullOrEmpty(signer) ? "（无签名/未知）" : signer,
                Path = path.Length > 0 ? path : rawImage,
                Pid = (uint)pid,
                Risk = risk,
                Note = note,
            });
        }

        var ordered = items
            .OrderByDescending(i => i.Risk)
            .ThenByDescending(i => i.State == "运行中")
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        sw.Stop();
        EventBus.Default.Publish(new ScanCompleted(ordered, sw.ElapsedMilliseconds));
        return ordered;
    }

    private static string? MatchFamily(string name, string display, string path)
    {
        foreach (var (pattern, family) in KnownFamilies)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(name, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
                System.Text.RegularExpressions.Regex.IsMatch(display, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
                System.Text.RegularExpressions.Regex.IsMatch(path, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                return family;
        }
        return null;
    }

    public static string ResolveImagePath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        if (s.StartsWith(@"\??\")) s = s.Substring(4);
        s = Environment.ExpandEnvironmentVariables(s);
        if (s.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            s = Path.Combine(WindowsDir, s.Substring(@"\SystemRoot\".Length));
        else if (s.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase) ||
                 s.StartsWith(@"SysWOW64\", StringComparison.OrdinalIgnoreCase) ||
                 s.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase))
            s = Path.Combine(WindowsDir, s);

        if (s.StartsWith('"'))
        {
            int q = s.IndexOf('"', 1);
            if (q > 0) s = s.Substring(1, q - 1);
        }
        else
        {
            int exe = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            int sys = s.IndexOf(".sys", StringComparison.OrdinalIgnoreCase);
            if (exe > 0 && (sys < 0 || exe < sys)) s = s.Substring(0, exe + 4);
            else if (sys > 0) s = s.Substring(0, sys + 4);
            else
            {
                int sp = s.IndexOf(' ');
                if (sp > 0) s = s.Substring(0, sp);
            }
        }
        return s;
    }

    private static int ToInt(object? value) => value switch
    {
        int i => i,
        long l => (int)l,
        string s when int.TryParse(s, out int r) => r,
        _ => 0,
    };

    private static string StateText(int state) => state switch
    {
        1 => "已停止",
        2 => "启动中",
        3 => "停止中",
        4 => "运行中",
        5 => "继续中",
        6 => "暂停中",
        7 => "已暂停",
        _ => "未知",
    };

    public static string GetSigner(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
        try
        {
#pragma warning disable SYSLIB0057
            using var cert = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            var subject = cert.Subject ?? "";
            var m = System.Text.RegularExpressions.Regex.Match(subject, @"CN=([^,]+)");
            return m.Success ? m.Groups[1].Value.Trim('"') : subject;
        }
        catch
        {
            return "";
        }
    }
}
