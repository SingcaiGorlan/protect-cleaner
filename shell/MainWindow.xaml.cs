using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace PclShell;

public sealed class Row
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Dir { get; set; } = "";
    public long Size { get; set; }
    public long Mtime { get; set; }
    public bool IsDir { get; set; }
    public string SizeText { get; set; } = "";
    public string TimeText { get; set; } = "";
    public object? NameVisual { get; set; }
}

public partial class MainWindow : Window
{
    private const int ShowLimit = 1000;
    private readonly ObservableCollection<Row> _rows = new();
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(110) };
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentQueue<TaskCompletionSource<string>> _pending = new();
    private Process? _pcl;
    private StreamWriter? _stdin;
    private string? _pclPath;
    private string _sort = "name";
    private bool _desc;
    private long _indexCount;
    private string _indexRoot = "";
    private bool _ready;
    private bool _busy;
    private bool _foldersize;
    private Process? _watchProc;
    private DispatcherTimer? _realtimeTimer;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public MainWindow()
    {
        InitializeComponent();
        Grid.ItemsSource = _rows;
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            _ = RunQueryAsync();
        };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        }
        catch { }
        SearchBox.Focus();
        _ = InitAsync();
    }

    private void OnClosing(object? s, System.ComponentModel.CancelEventArgs e)
    {
        StopWatchProcess();
        try { if (_pcl is { HasExited: false }) _pcl.Kill(true); } catch { }
    }

    // ------------------------------------------------------------------ pcl process

    private static string? FindPcl()
    {
        var bases = new List<string> { AppContext.BaseDirectory };
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 4 && d.Parent is not null; i++) { d = d.Parent; bases.Add(d.FullName); }
        bases.Add(Environment.CurrentDirectory);
        foreach (var b in bases)
        {
            var direct = System.IO.Path.Combine(b, "pcl.exe");
            if (File.Exists(direct)) return direct;
            var bin = System.IO.Path.Combine(b, "bin", "pcl.exe");
            if (File.Exists(bin)) return bin;
        }
        return null;
    }

    private async Task InitAsync()
    {
        _pclPath = FindPcl();
        if (_pclPath is null)
        {
            SetStatus("未找到 pcl.exe（请将 pcl.exe 放在本程序目录或 …\\bin\\ 下；可用 pcl index 建立索引）", "");
            return;
        }
        await StartServeAsync();
    }

    private async Task StartServeAsync()
    {
        if (_pclPath is null) return;
        _ready = false;
        SetStatus("正在启动 pcl 引擎…", "");
        var psi = new ProcessStartInfo(_pclPath, "serve")
        {
            WorkingDirectory = System.IO.Path.GetDirectoryName(_pclPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        try
        {
            _pcl = Process.Start(psi);
            if (_pcl is null) { SetStatus("无法启动 pcl.exe", ""); return; }
            _stdin = _pcl.StandardInput;
            _ = Task.Run(() => ReadLoopAsync(_pcl));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!_ready && DateTime.UtcNow < deadline) await Task.Delay(60);
            if (!_ready)
            {
                SetStatus("pcl 尚未建立索引：请按 F5 或运行 pcl index 建索引", "");
                return;
            }
            await RunQueryAsync();
        }
        catch (Exception ex)
        {
            SetStatus("启动 pcl 失败: " + ex.Message, "");
        }
    }

    private async Task ReadLoopAsync(Process proc)
    {
        try
        {
            var reader = proc.StandardOutput;
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null)
            {
                if (!_ready)
                {
                    // 首行：ready 信息
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        _indexCount = doc.RootElement.TryGetProperty("indexCount", out var ic) ? ic.GetInt64() : 0;
                        _indexRoot = doc.RootElement.TryGetProperty("root", out var rt) ? (rt.GetString() ?? "") : "";
                    }
                    catch { }
                    _ready = true;
                    continue;
                }
                if (_pending.TryDequeue(out var tcs)) tcs.TrySetResult(line);
            }
        }
        catch { }
        while (_pending.TryDequeue(out var tcs)) tcs.TrySetResult("{\"total\":0,\"totalBytes\":0,\"elapsedMs\":0,\"items\":[]}");
    }

    private async Task<string> QueryRawAsync(string line)
    {
        if (_stdin is null || !_ready) return "{\"total\":0,\"totalBytes\":0,\"elapsedMs\":0,\"items\":[]}";
        await _sendLock.WaitAsync();
        try
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Enqueue(tcs);
            await _stdin.WriteLineAsync(line);
            await _stdin.FlushAsync();
            var done = await Task.WhenAny(tcs.Task, Task.Delay(15000));
            if (done != tcs.Task) return "{\"total\":0,\"totalBytes\":0,\"elapsedMs\":0,\"items\":[]}";
            return await tcs.Task;
        }
        finally { _sendLock.Release(); }
    }

    // ------------------------------------------------------------------ query / UI

    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        _foldersize = FolderSizeCheck.IsChecked == true;
        if (IsLoaded) _ = RunQueryAsync();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        _debounce.Stop();
        _debounce.Start();
    }

    private async Task RunQueryAsync()
    {
        if (_busy) return;
        if (!_ready) return;
        _busy = true;
        try
        {
            var q = SearchBox.Text.Trim();
            var flags = "";
            if (CaseCheck.IsChecked == true) flags += "c";
            if (WholeCheck.IsChecked == true) flags += "w";
            if (RegexCheck.IsChecked == true) flags += "r";
            if (_foldersize) flags += "f";
            var line = $"{_sort}\t{(_desc ? "1" : "0")}\t{ShowLimit}\t{flags}\t{q}";
            var json = await QueryRawAsync(line);
            Populate(json, q);
        }
        catch (Exception ex)
        {
            SetStatus("查询失败: " + ex.Message, "");
        }
        finally { _busy = false; }
    }

    private void Populate(string json, string query)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            long total = root.TryGetProperty("total", out var t) ? t.GetInt64() : 0;
            long totalBytes = root.TryGetProperty("totalBytes", out var tb) ? tb.GetInt64() : 0;
            double ms = root.TryGetProperty("elapsedMs", out var el) ? el.GetDouble() : 0;
            long idxCount = root.TryGetProperty("indexCount", out var ic) ? ic.GetInt64() : _indexCount;

            _rows.Clear();
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in items.EnumerateArray())
                {
                    var name = it.GetProperty("name").GetString() ?? "";
                    var path = it.GetProperty("path").GetString() ?? "";
                    var isDir = it.TryGetProperty("isDir", out var d) && d.GetBoolean();
                    var size = it.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0;
                    var mtime = it.TryGetProperty("mtime", out var mt) ? mt.GetInt64() : 0;
                    var dir = path.Length > name.Length ? path[..^(name.Length)].TrimEnd('\\', '/') : "";
                    _rows.Add(new Row
                    {
                        Name = name,
                        Path = path,
                        Dir = dir,
                        Size = size,
                        Mtime = mtime,
                        IsDir = isDir,
                        SizeText = isDir ? (_foldersize ? FormatSize(size) : "<DIR>") : FormatSize(size),
                        TimeText = mtime > 0 ? DateTimeOffset.FromUnixTimeSeconds(mtime).LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "",
                        NameVisual = BuildNameVisual(name, query),
                    });
                }
            }
            var shown = _rows.Count;
            StatsText.Text = $"匹配 {total:N0} 项 · 共 {FormatSize(totalBytes)}" + (total > shown ? $" · 显示前 {shown} 项" : "");
            ElapsedText.Text = $"查询 {ms:F1} ms · 索引 {idxCount:N0} 项 · 排序 {_sort}{(_desc ? " ↓" : " ↑")}";
        }
        catch (Exception ex)
        {
            SetStatus("解析结果失败: " + ex.Message, "");
        }
    }

    // ------------------------------------------------------------------ 命中高亮

    private static List<string> ExtractTerms(string query)
    {
        var terms = new List<string>();
        foreach (Match m in Regex.Matches(query, "\"([^\"]+)\""))
        {
            var v = m.Groups[1].Value.Trim();
            if (v.Length > 0) terms.Add(v);
        }
        var rest = Regex.Replace(query, "\"[^\"]+\"", " ");
        foreach (var tok in rest.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var t = tok.Trim('(', ')', '<', '>', '!', '-', '|');
            if (t.Length == 0) continue;
            if (t.Contains(':'))
            {
                var k = t[..t.IndexOf(':')].ToLowerInvariant();
                if (k is "name" or "path" or "content" or "regex")
                {
                    var v = t[(t.IndexOf(':') + 1)..];
                    if (v.Length > 0) terms.Add(v);
                }
                continue;
            }
            terms.Add(t);
        }
        return terms;
    }

    private static List<(string Text, bool Hi)> HighlightSegments(string name, string query)
    {
        var terms = ExtractTerms(query);
        if (terms.Count == 0) return new() { (name, false) };
        var lower = name.ToLowerInvariant();
        var ranges = new List<(int Start, int Len)>();
        foreach (var term in terms)
        {
            var tl = term.ToLowerInvariant();
            if (tl.Length == 0) continue;
            int idx = 0;
            while ((idx = lower.IndexOf(tl, idx, StringComparison.Ordinal)) >= 0)
            {
                ranges.Add((idx, tl.Length));
                idx += tl.Length;
            }
        }
        if (ranges.Count == 0) return new() { (name, false) };
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<(int Start, int Len)>();
        foreach (var r in ranges)
        {
            if (merged.Count > 0 && r.Start <= merged[^1].Start + merged[^1].Len)
            {
                var last = merged[^1];
                var end = Math.Max(last.Start + last.Len, r.Start + r.Len);
                merged[^1] = (last.Start, end - last.Start);
            }
            else merged.Add(r);
        }
        var segments = new List<(string Text, bool Hi)>();
        int pos = 0;
        foreach (var m in merged)
        {
            if (m.Start > pos) segments.Add((name[pos..m.Start], false));
            segments.Add((name[m.Start..(m.Start + m.Len)], true));
            pos = m.Start + m.Len;
        }
        if (pos < name.Length) segments.Add((name[pos..], false));
        return segments;
    }

    private static TextBlock BuildNameVisual(string name, string query)
    {
        var tb = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        foreach (var (text, hi) in HighlightSegments(name, query))
        {
            var run = new Run(text);
            if (hi)
            {
                run.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xC4, 0x00));
                run.FontWeight = FontWeights.Bold;
            }
            tb.Inlines.Add(run);
        }
        return tb;
    }

    private static string FormatSize(long n)
    {
        if (n < 1024) return $"{n} B";
        if (n < 1048576) return $"{n / 1024.0:F1} KB";
        if (n < 1073741824) return $"{n / 1048576.0:F1} MB";
        return $"{n / 1073741824.0:F2} GB";
    }

    private void SetStatus(string left, string right)
    {
        StatsText.Text = left;
        ElapsedText.Text = right;
    }

    // ------------------------------------------------------------------ sorting

    private void OnSorting(object sender, DataGridSortingEventArgs e)
    {
        var key = e.Column.SortMemberPath switch
        {
            "Name" => "name",
            "Size" => "size",
            "Mtime" => "date",
            "Path" => "path",
            _ => "name",
        };
        if (_sort == key) _desc = !_desc;
        else { _sort = key; _desc = key == "size" || key == "date"; }
        e.Handled = true;
        // 更新表头方向指示
        foreach (var c in Grid.Columns)
            c.SortDirection = c.SortMemberPath == e.Column.SortMemberPath
                ? (_desc ? System.ComponentModel.ListSortDirection.Descending : System.ComponentModel.ListSortDirection.Ascending)
                : null;
        _ = RunQueryAsync();
    }

    // ------------------------------------------------------------------ actions

    private Row? Selected => Grid.SelectedItem as Row;

    private void OpenRow(Row? r)
    {
        if (r is null) return;
        try
        {
            if (r.IsDir) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{r.Path}\"") { UseShellExecute = true });
            else Process.Start(new ProcessStartInfo(r.Path) { UseShellExecute = true });
        }
        catch (Exception ex) { SetStatus("打开失败: " + ex.Message, ""); }
    }

    private void OpenFolder(Row? r)
    {
        if (r is null) return;
        try
        {
            if (r.IsDir) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{r.Path}\"") { UseShellExecute = true });
            else Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{r.Path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { SetStatus("打开目录失败: " + ex.Message, ""); }
    }

    private void OnChip(object sender, RoutedEventArgs e)
    {
        if (sender is Button b)
        {
            SearchBox.Text = b.Tag as string ?? "";
            SearchBox.Focus();
            SearchBox.CaretIndex = SearchBox.Text.Length;
        }
    }

    private void OnGridDoubleClick(object sender, MouseButtonEventArgs e) => OpenRow(Selected);
    private void OnOpen(object sender, RoutedEventArgs e) => OpenRow(Selected);
    private void OnOpenFolder(object sender, RoutedEventArgs e) => OpenFolder(Selected);

    private void CopyText(string text, string what)
    {
        try { Clipboard.SetText(text); SetStatus($"已复制{what}", ElapsedText.Text); } catch { }
    }

    private void OnCopyPath(object sender, RoutedEventArgs e) { if (Selected is { } r) CopyText(r.Path, "路径"); }
    private void OnCopyName(object sender, RoutedEventArgs e) { if (Selected is { } r) CopyText(r.Name, "文件名"); }

    // ------------------------------------------------------------------ toolbox blades (pcl space / dup / junk)

    private void OnToolSpace(object sender, RoutedEventArgs e) => ShowToolOutput("空间占用 Top（pcl space）", "space --limit 20", null);
    private void OnToolDup(object sender, RoutedEventArgs e) => ShowToolOutput("重复文件（pcl dup）", "dup --min 5MB --limit 20", null);
    private void OnToolJunk(object sender, RoutedEventArgs e) => ShowToolOutput("垃圾清理（pcl junk）", "junk", "junk --clean");

    private async void ShowToolOutput(string title, string args, string? cleanArgs)
    {
        if (_pclPath is null) { SetStatus("未找到 pcl.exe", ""); return; }
        var win = new Window
        {
            Title = title,
            Width = 900, Height = 560, MinWidth = 600, MinHeight = 360,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0F, 0x11, 0x15)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0xEA, 0xF2)),
            FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
            FontSize = 12.5,
        };
        var g = new Grid();
        g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var box = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x16, 0x1A, 0x22)),
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0xEA, 0xF2)),
            BorderThickness = new Thickness(0), Padding = new Thickness(8), Text = "正在运行 pcl " + args + " …",
            FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
        };
        g.Children.Add(box);
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8) };
        System.Windows.Controls.Grid.SetRow(bar, 1);
        var close = new Button { Content = "关闭", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(6, 0, 0, 0) };
        close.Click += (_, _) => win.Close();
        async Task RunPcl(string a)
        {
            box.Text = "正在运行 pcl " + a + " …";
            try
            {
                var psi = new ProcessStartInfo(_pclPath!, a)
                {
                    WorkingDirectory = System.IO.Path.GetDirectoryName(_pclPath!)!,
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                };
                using var proc = Process.Start(psi);
                if (proc is null) { box.Text = "启动 pcl 失败"; return; }
                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();
                await proc.WaitForExitAsync();
                box.Text = (await outTask) + (await errTask);
                box.ScrollToHome();
            }
            catch (Exception ex) { box.Text = "运行失败: " + ex.Message; }
        }
        if (cleanArgs is not null)
        {
            var cleanBtn = new Button { Content = "执行清理 (pcl " + cleanArgs + ")", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(6, 0, 0, 0) };
            cleanBtn.Click += async (_, _) => { await RunPcl(cleanArgs); SetStatus("垃圾清理完成，按 F5 可重建索引", ""); };
            bar.Children.Add(cleanBtn);
        }
        bar.Children.Add(close);
        g.Children.Add(bar);
        win.Content = g;
        win.Show();
        await RunPcl(args);
    }

    // ------------------------------------------------------------------ EFU 导出

    private async void OnExportEfu(object sender, RoutedEventArgs e)
    {
        if (_pclPath is null) { SetStatus("未找到 pcl.exe", ""); return; }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "pcl-results.efu",
            Filter = "Everything 文件列表 (*.efu)|*.efu|所有文件 (*.*)|*.*",
            DefaultExt = ".efu",
        };
        if (dlg.ShowDialog(this) != true) return;
        var flags = "";
        if (CaseCheck.IsChecked == true) flags += " --case";
        if (WholeCheck.IsChecked == true) flags += " --whole";
        if (RegexCheck.IsChecked == true) flags += " --regex";
        var q = SearchBox.Text.Trim().Replace("\"", "\\\"");
        SetStatus("正在导出 EFU…", "");
        var outText = await RunPclOutputAsync($"efu \"{dlg.FileName}\"{flags} \"{q}\"");
        SetStatus(outText.Length > 0 ? outText : $"已导出到 {dlg.FileName}", "");
    }

    private async Task<string> RunPclOutputAsync(string args)
    {
        if (_pclPath is null) return "未找到 pcl.exe";
        try
        {
            var psi = new ProcessStartInfo(_pclPath, args)
            {
                WorkingDirectory = System.IO.Path.GetDirectoryName(_pclPath)!,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return "启动 pcl 失败";
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            return ((await outTask) + (await errTask)).Trim();
        }
        catch (Exception ex) { return "运行失败: " + ex.Message; }
    }

    // ------------------------------------------------------------------ 实时监控

    private async void OnRealtimeChanged(object sender, RoutedEventArgs e)
    {
        if (RealtimeCheck.IsChecked == true) await StartWatchAsync();
        else StopWatch();
    }

    private async Task StartWatchAsync()
    {
        if (_pclPath is null) { SetStatus("未找到 pcl.exe", ""); RealtimeCheck.IsChecked = false; return; }
        try
        {
            StopWatchProcess();
            var psi = new ProcessStartInfo(_pclPath, "watch")
            {
                WorkingDirectory = System.IO.Path.GetDirectoryName(_pclPath)!,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            var proc = Process.Start(psi);
            _watchProc = proc;
            if (proc is not null)
            {
                _ = Task.Run(async () => { try { while (await proc.StandardOutput.ReadLineAsync() is not null) { } } catch { } });
                _ = Task.Run(async () => { try { while (await proc.StandardError.ReadLineAsync() is not null) { } } catch { } });
            }
            if (_realtimeTimer is null)
            {
                _realtimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                _realtimeTimer.Tick += async (_, _) =>
                {
                    if (RealtimeCheck.IsChecked == true && _ready) await RunQueryAsync();
                };
            }
            _realtimeTimer.Start();
            SetStatus("实时监控已启动（pcl watch + 每 2 秒自动刷新）", "");
        }
        catch (Exception ex)
        {
            SetStatus("启动实时监控失败: " + ex.Message, "");
            RealtimeCheck.IsChecked = false;
        }
    }

    private void StopWatch()
    {
        _realtimeTimer?.Stop();
        StopWatchProcess();
        SetStatus("实时监控已停止", "");
    }

    private void StopWatchProcess()
    {
        try { if (_watchProc is { HasExited: false }) _watchProc.Kill(true); } catch { }
        _watchProc = null;
    }

    // ------------------------------------------------------------------ keys

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.F5) { e.Handled = true; _ = ReindexAsync(); return; }
        if (e.Key == Key.L && mods == ModifierKeys.Control) { e.Handled = true; SearchBox.Focus(); SearchBox.SelectAll(); return; }
        if (e.Key == Key.Escape) { e.Handled = true; if (SearchBox.Text.Length > 0) SearchBox.Clear(); else Grid.Focus(); return; }
        if (SearchBox.IsKeyboardFocusWithin && (e.Key == Key.Down || e.Key == Key.Up) && _rows.Count > 0)
        {
            e.Handled = true;
            int idx = Grid.SelectedIndex;
            idx = e.Key == Key.Down ? Math.Min(_rows.Count - 1, idx + 1) : Math.Max(0, idx - 1);
            Grid.SelectedIndex = idx;
            Grid.ScrollIntoView(Grid.SelectedItem);
            return;
        }
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (mods == ModifierKeys.Control) OpenFolder(Selected); else OpenRow(Selected);
            return;
        }
        if (e.Key == Key.C && mods == ModifierKeys.Control) { e.Handled = true; if (Selected is { } r) CopyText(r.Path, "路径"); }
    }

    // ------------------------------------------------------------------ reindex

    private async void OnReindex(object sender, RoutedEventArgs e) => await ReindexAsync();

    private async Task ReindexAsync()
    {
        if (_pclPath is null || _busy) return;
        _busy = true;
        try
        {
            SetStatus("正在重建索引（pcl index）…", "");
            try { if (_pcl is { HasExited: false }) _pcl.Kill(true); } catch { }
            _ready = false;
            _stdin = null;
            var psi = new ProcessStartInfo(_pclPath, "index C:\\")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                var output = await proc.StandardOutput.ReadToEndAsync();
                await proc.WaitForExitAsync();
                var last = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "";
                SetStatus("索引完成: " + last, "");
            }
            await StartServeAsync();
        }
        catch (Exception ex) { SetStatus("重建索引失败: " + ex.Message, ""); }
        finally { _busy = false; }
    }
}
