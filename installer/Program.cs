using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace ProtectCleaner.Installer;

internal static class Program
{
    public const string AppName = "ProtectCleaner";
    public const string Publisher = "SingcaiGorlan";
    public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ProtectCleaner";
    public static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    public static string DefaultDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AppName);

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        bool silent = args.Any(a => a.Equals("/S", StringComparison.OrdinalIgnoreCase) ||
                                    a.Equals("--silent", StringComparison.OrdinalIgnoreCase));
        bool uninstall = args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)) ||
                         Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "")
                             .Equals("Uninstall", StringComparison.OrdinalIgnoreCase);
        string? dirArg = args.FirstOrDefault(a => a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase) ||
                                                   a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase));
        string? targetDir = dirArg?[(dirArg.IndexOf('=') + 1)..].Trim('"');
        if (string.IsNullOrWhiteSpace(targetDir)) targetDir = DefaultDir;

        if (silent)
        {
            try
            {
                if (uninstall) Uninstaller.Run(targetDir, _ => { });
                else Installer.Run(targetDir, true, false, _ => { });
                return 0;
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "ProtectCleanerSetup-error.log"), ex.ToString()); } catch { }
                return 1;
            }
        }

        Application.Run(new InstallerForm(uninstall, targetDir));
        return 0;
    }
}

internal static class Installer
{
    public static void Run(string targetDir, bool desktopShortcut, bool launchAfter, Action<string> log)
    {
        log("正在准备安装目录...");
        if (Directory.Exists(targetDir))
        {
            // upgrade / reinstall: remove previous files
            foreach (var entry in Directory.GetFileSystemEntries(targetDir))
            {
                try
                {
                    if (Directory.Exists(entry)) Directory.Delete(entry, true);
                    else File.Delete(entry);
                }
                catch { /* keep locked files, will be overwritten */ }
            }
        }
        Directory.CreateDirectory(targetDir);

        log("正在释放程序文件...");
        var temp = Path.Combine(Path.GetTempPath(), "ProtectCleanerSetup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
            {
                if (res is null) throw new InvalidOperationException("安装包缺少内嵌 payload.zip（构建时未传入 -p:PayloadZip）");
                using var zip = new ZipArchive(res, ZipArchiveMode.Read);
                zip.ExtractToDirectory(temp, overwriteFiles: true);
            }
            foreach (var src in Directory.GetFiles(temp, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(temp, src);
                var dst = Path.Combine(targetDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(src, dst, overwrite: true);
            }
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }

        // copy self as Uninstall.exe
        log("正在写入卸载程序与快捷方式...");
        try
        {
            var self = Environment.ProcessPath;
            if (self is not null && File.Exists(self))
                File.Copy(self, Path.Combine(targetDir, "Uninstall.exe"), overwrite: true);
        }
        catch { /* non fatal */ }

        var exePath = Path.Combine(targetDir, "ProtectCleaner.exe");
        if (desktopShortcut)
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            Shortcuts.Create(Path.Combine(desktop, "ProtectCleaner.lnk"), exePath, targetDir, $"{Program.AppName} {Program.Version}");
        }
        var startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Program.AppName);
        Directory.CreateDirectory(startMenu);
        Shortcuts.Create(Path.Combine(startMenu, "ProtectCleaner.lnk"), exePath, targetDir, $"{Program.AppName} {Program.Version}");
        Shortcuts.Create(Path.Combine(startMenu, "卸载 ProtectCleaner.lnk"), Path.Combine(targetDir, "Uninstall.exe"),
            targetDir, "卸载 ProtectCleaner", "--uninstall");

        log("正在注册卸载信息...");
        try
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = hklm.CreateSubKey(Program.UninstallKey);
            key.SetValue("DisplayName", Program.AppName);
            key.SetValue("DisplayVersion", Program.Version);
            key.SetValue("Publisher", Program.Publisher);
            key.SetValue("InstallLocation", targetDir);
            key.SetValue("DisplayIcon", exePath);
            key.SetValue("UninstallString", $"\"{Path.Combine(targetDir, "Uninstall.exe")}\" --uninstall");
            key.SetValue("QuietUninstallString", $"\"{Path.Combine(targetDir, "Uninstall.exe")}\" --uninstall /S");
            key.SetValue("NoModify", 1, Microsoft.Win32.RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, Microsoft.Win32.RegistryValueKind.DWord);
            try { key.SetValue("EstimatedSize", (int)(new DirectoryInfo(targetDir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024), Microsoft.Win32.RegistryValueKind.DWord); } catch { }
        }
        catch (Exception ex)
        {
            log("注册卸载信息失败（不影响使用）: " + ex.Message);
        }

        log("安装完成。");
        if (launchAfter && File.Exists(exePath))
        {
            try { Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true }); } catch { }
        }
    }
}

internal static class Uninstaller
{
    public static void Run(string targetDir, Action<string> log)
    {
        log("正在停止并移除 ProtectCleaner 驱动服务（如已安装）...");
        try
        {
            RunHidden("sc.exe", "stop ProtectCleaner");
            RunHidden("sc.exe", "delete ProtectCleaner");
        }
        catch { }

        log("正在清理快捷方式与注册表...");
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            File.Delete(Path.Combine(desktop, "ProtectCleaner.lnk"));
            var startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Program.AppName);
            if (Directory.Exists(startMenu)) Directory.Delete(startMenu, true);
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            hklm.DeleteSubKeyTree(Program.UninstallKey, throwOnMissingSubKey: false);
        }
        catch { }

        log("正在删除程序文件...");
        try
        {
            var driver = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "drivers", "ProtectCleaner.sys");
            if (File.Exists(driver)) File.Delete(driver);
        }
        catch { }
        try
        {
            var settingsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProtectCleaner");
            if (Directory.Exists(settingsDir)) Directory.Delete(settingsDir, true);
        }
        catch { }

        // schedule self + folder deletion (the uninstaller itself lives inside targetDir)
        try
        {
            var self = Environment.ProcessPath ?? Path.Combine(targetDir, "Uninstall.exe");
            if (Directory.Exists(targetDir))
            {
                // retry deletion of any file that was transiently locked (e.g. AV scan)
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    foreach (var f in Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories))
                    {
                        if (!string.Equals(Path.GetFullPath(f), Path.GetFullPath(self), StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(f); } catch { }
                        }
                    }
                    if (!Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories).Any()) break;
                    Thread.Sleep(400);
                }
                // delete everything except the running exe
                foreach (var f in Directory.GetFiles(targetDir, "*", SearchOption.AllDirectories))
                {
                    if (!string.Equals(Path.GetFullPath(f), Path.GetFullPath(self), StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
                foreach (var d in Directory.GetDirectories(targetDir, "*", SearchOption.AllDirectories).OrderByDescending(x => x.Length))
                {
                    try { Directory.Delete(d, true); } catch { }
                }
                RunHidden("cmd.exe", $"/c ping -n 2 127.0.0.1 >nul & rd /s /q \"{targetDir}\"");
            }
        }
        catch { }
        log("卸载完成。");
    }

    private static void RunHidden(string exe, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            p?.WaitForExit(8000);
        }
        catch { }
    }
}

internal static class Shortcuts
{
    public static void Create(string lnkPath, string target, string workDir, string description, string args = "")
    {
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t is null) return;
            dynamic shell = Activator.CreateInstance(t)!;
            dynamic lnk = shell.CreateShortcut(lnkPath);
            lnk.TargetPath = target;
            lnk.Arguments = args;
            lnk.WorkingDirectory = workDir;
            lnk.IconLocation = target;
            lnk.Description = description;
            lnk.Save();
        }
        catch { }
    }
}

internal sealed class InstallerForm : Form
{
    private readonly bool _uninstallMode;
    private readonly TextBox _dirBox = new();
    private readonly CheckBox _desktopCheck = new();
    private readonly CheckBox _launchCheck = new();
    private readonly Button _actionButton = new();
    private readonly Button _browseButton = new();
    private readonly ProgressBar _progress = new();
    private readonly Label _status = new();
    private readonly Label _title = new();

    public InstallerForm(bool uninstall, string initialDir)
    {
        _uninstallMode = uninstall;
        Text = uninstall ? "卸载 ProtectCleaner" : $"安装 ProtectCleaner {Program.Version}";
        ClientSize = new Size(560, 340);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(0xF3, 0xF5, 0xF8);
        Font = new Font("Microsoft YaHei UI", 9.5f);
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);

        var banner = new Panel { Dock = DockStyle.Top, Height = 68, BackColor = Color.FromArgb(0x16, 0x1B, 0x23) };
        Controls.Add(banner);
        banner.Controls.Add(new Label
        {
            Text = "PROTECT CLEANER",
            ForeColor = Color.FromArgb(0xFF, 0xC4, 0x00),
            Font = new Font("Bahnschrift", 16f, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(22, 12),
        });
        banner.Controls.Add(new Label
        {
            Text = uninstall ? "顽固自保护组件清理终端 · 卸载程序" : $"顽固自保护组件清理终端 · 版本 {Program.Version}",
            ForeColor = Color.FromArgb(0xB9, 0xC4, 0xD2),
            AutoSize = true,
            Location = new Point(24, 42),
        });

        _title = new Label
        {
            Text = uninstall ? "确认卸载 ProtectCleaner" : "选择安装位置，然后点击“开始安装”。",
            AutoSize = true,
            Location = new Point(24, 86),
            Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
        };
        Controls.Add(_title);

        var dirLabel = new Label { Text = "安装目录", AutoSize = true, Location = new Point(24, 124), ForeColor = Color.FromArgb(0x46, 0x52, 0x5F) };
        Controls.Add(dirLabel);
        _dirBox.Location = new Point(24, 146);
        _dirBox.Size = new Size(430, 26);
        _dirBox.Text = initialDir;
        _dirBox.ReadOnly = uninstall;
        Controls.Add(_dirBox);
        _browseButton.Text = "浏览…";
        _browseButton.Location = new Point(462, 145);
        _browseButton.Size = new Size(74, 27);
        _browseButton.Click += OnBrowse;
        Controls.Add(_browseButton);

        _desktopCheck.Text = "创建桌面快捷方式";
        _desktopCheck.Location = new Point(24, 188);
        _desktopCheck.AutoSize = true;
        _desktopCheck.Checked = true;
        _desktopCheck.Visible = !uninstall;
        Controls.Add(_desktopCheck);
        _launchCheck.Text = "安装完成后启动 ProtectCleaner";
        _launchCheck.Location = new Point(200, 188);
        _launchCheck.AutoSize = true;
        _launchCheck.Checked = true;
        _launchCheck.Visible = !uninstall;
        Controls.Add(_launchCheck);

        _progress.Location = new Point(24, 228);
        _progress.Size = new Size(512, 12);
        _progress.Style = ProgressBarStyle.Continuous;
        Controls.Add(_progress);
        _status.Text = uninstall ? "卸载将移除程序文件、快捷方式、驱动服务与设置。" : "推荐使用默认目录；需要管理员权限。";
        _status.AutoSize = false;
        _status.Location = new Point(24, 248);
        _status.Size = new Size(512, 22);
        _status.ForeColor = Color.FromArgb(0x46, 0x52, 0x5F);
        Controls.Add(_status);

        _actionButton.Text = uninstall ? "确认卸载" : "开始安装";
        _actionButton.Location = new Point(410, 286);
        _actionButton.Size = new Size(126, 34);
        _actionButton.FlatStyle = FlatStyle.Flat;
        _actionButton.BackColor = uninstall ? Color.FromArgb(0xC6, 0x28, 0x28) : Color.FromArgb(0xFF, 0xC4, 0x00);
        _actionButton.ForeColor = uninstall ? Color.White : Color.FromArgb(0x0B, 0x0D, 0x10);
        _actionButton.FlatAppearance.BorderSize = 0;
        _actionButton.Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
        _actionButton.Click += OnAction;
        Controls.Add(_actionButton);

        var cancel = new Button { Text = "取消", Location = new Point(324, 286), Size = new Size(78, 34), FlatStyle = FlatStyle.Flat };
        cancel.Click += (_, _) => Close();
        Controls.Add(cancel);

        if (uninstall && !Directory.Exists(initialDir))
        {
            _dirBox.Text = initialDir;
        }
    }

    private void OnBrowse(object? sender, EventArgs e)
    {
        using var dlg = new FolderBrowserDialog { SelectedPath = _dirBox.Text };
        if (dlg.ShowDialog(this) == DialogResult.OK) _dirBox.Text = dlg.SelectedPath;
    }

    private async void OnAction(object? sender, EventArgs e)
    {
        _actionButton.Enabled = false;
        _browseButton.Enabled = false;
        _dirBox.Enabled = false;
        _desktopCheck.Enabled = false;
        _launchCheck.Enabled = false;
        var dir = _dirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(dir)) { _status.Text = "请选择安装目录。"; _actionButton.Enabled = true; return; }

        _progress.Style = ProgressBarStyle.Marquee;
        try
        {
            await Task.Run(() =>
            {
                void Log(string m)
                {
                    try { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() => { if (!IsDisposed) _status.Text = m; })); } catch { }
                }
                if (_uninstallMode) Uninstaller.Run(dir, Log);
                else Installer.Run(dir, _desktopCheck.Checked, false, Log);
            });
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 100;
            _status.Text = _uninstallMode ? "卸载完成。" : "安装完成。";
            if (!_uninstallMode && _launchCheck.Checked)
            {
                var exe = Path.Combine(dir, "ProtectCleaner.exe");
                if (File.Exists(exe)) try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); } catch { }
            }
            MessageBox.Show(this, _uninstallMode ? "ProtectCleaner 已卸载。" : "ProtectCleaner 安装完成。", Program.AppName,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
        }
        catch (Exception ex)
        {
            _progress.Style = ProgressBarStyle.Continuous;
            _status.Text = "操作失败: " + ex.Message;
            MessageBox.Show(this, "操作失败：\n" + ex.Message, Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            _actionButton.Enabled = true;
            _browseButton.Enabled = true;
            _dirBox.Enabled = true;
            _desktopCheck.Enabled = true;
            _launchCheck.Enabled = true;
        }
    }
}
