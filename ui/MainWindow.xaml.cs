using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace ProtectCleaner;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<ScanItem> _items = new();
    private readonly List<IDisposable> _subscriptions = new();
    private ICollectionView? _view;
    private AppSettings _settings = new();
    private string[] _tokens = Array.Empty<string>();
    private bool _busy;
    private bool _useDriver;
    private bool _suppressThemeEvent;
    private bool _silentUpdateCheck;
    private UpdateInfo? _pendingUpdate;

    public MainWindow()
    {
        InitializeComponent();
        _settings = SettingsStore.Load();
        SubscribeEvents();
        LogBox.Text = "";
        AppendLog($"[{DateTime.Now:HH:mm:ss}] ProtectCleaner v{UpdateService.CurrentVersionText} 启动（发布-订阅事件总线已就绪）");
    }

    // ------------------------------------------------------------------ pub/sub wiring

    private void SubscribeEvents()
    {
        var bus = EventBus.Default;
        _subscriptions.Add(bus.Subscribe<LogMessage>(e => AppendLog(e.Text), onUiThread: true));
        _subscriptions.Add(bus.Subscribe<ScanStarted>(_ => Dispatch(() =>
        {
            Progress.Visibility = Visibility.Visible;
            SummaryText.Text = "扫描中…";
        }), onUiThread: true));
        _subscriptions.Add(bus.Subscribe<ScanCompleted>(OnScanCompleted, onUiThread: true));
        _subscriptions.Add(bus.Subscribe<CleanStarted>(e => Dispatch(() =>
        {
            Progress.Visibility = Visibility.Visible;
            SetUpdateStatus($"开始清理 {e.Count} 项…");
        }), onUiThread: true));
        _subscriptions.Add(bus.Subscribe<CleanProgress>(e => Dispatch(() =>
            SetUpdateStatus($"[{e.Index}/{e.Total}] {e.Message}")), onUiThread: true));
        _subscriptions.Add(bus.Subscribe<CleanCompleted>(e => Dispatch(() =>
        {
            Progress.Visibility = Visibility.Collapsed;
            SetUpdateStatus(e.RebootRequired ? "清理完成：部分文件/驱动已计划重启后删除" : "清理完成");
        }), onUiThread: true));
        _subscriptions.Add(bus.Subscribe<DriverStatusChanged>(OnDriverStatusChanged, onUiThread: true));
        _subscriptions.Add(bus.Subscribe<ThemeChanged>(_ => Dispatch(ApplyDarkTitleBar), onUiThread: true));
        _subscriptions.Add(bus.Subscribe<UpdateCheckStarted>(_ => Dispatch(() => SetUpdateStatus("正在检查更新…")), onUiThread: true));
        _subscriptions.Add(bus.Subscribe<UpdateCheckCompleted>(OnUpdateChecked, onUiThread: true));
        _subscriptions.Add(bus.Subscribe<UpdateProgress>(e => Dispatch(() =>
            SetUpdateStatus($"{e.Status} ({e.Percent:F0}%)")), onUiThread: true));
        _subscriptions.Add(bus.Subscribe<UpdateDownloadCompleted>(OnUpdateDownloaded, onUiThread: true));
    }

    private void Dispatch(Action action)
    {
        if (Dispatcher.CheckAccess()) action();
        else Dispatcher.BeginInvoke(action);
    }

    // ------------------------------------------------------------------ lifecycle

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyDarkTitleBar();
        VersionText.Text = "v" + UpdateService.CurrentVersionText;

        _suppressThemeEvent = true;
        ThemeCombo.ItemsSource = ThemeManager.Themes;
        ThemeCombo.DisplayMemberPath = "DisplayName";
        ThemeCombo.SelectedValuePath = "Id";
        ThemeCombo.SelectedValue = ThemeManager.ById(_settings.Theme)?.Id ?? ThemeManager.Themes[0].Id;
        CompactCheck.IsChecked = _settings.Compact;
        DetailsCheck.IsChecked = _settings.ShowDetails;
        LogCheck.IsChecked = _settings.ShowLog;
        HideLowCheck.IsChecked = _settings.HideLow;
        _suppressThemeEvent = false;

        if (_settings.Width >= MinWidth && _settings.Height >= MinHeight)
        {
            Width = Math.Min(_settings.Width, SystemParameters.WorkArea.Width);
            Height = Math.Min(_settings.Height, SystemParameters.WorkArea.Height);
        }

        _view = CollectionViewSource.GetDefaultView(_items);
        _view.Filter = FilterItem;
        ItemsGrid.ItemsSource = _view;

        RefreshDriverStatus();
        await ScanAsync();

        if (UpdateService.HasStagedUpdate)
            SetUpdateStatus("已有下载完成待安装的更新（点击“检查更新”）");
        else if (_settings.AutoCheckUpdates && !string.IsNullOrWhiteSpace(_settings.UpdateFeedUrl))
            _ = SilentUpdateCheckAsync();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _settings.Theme = ThemeManager.Current.Id;
        _settings.Compact = CompactCheck.IsChecked == true;
        _settings.ShowDetails = DetailsCheck.IsChecked == true;
        _settings.ShowLog = LogCheck.IsChecked == true;
        _settings.HideLow = HideLowCheck.IsChecked == true;
        if (WindowState == WindowState.Normal)
        {
            _settings.Width = Width;
            _settings.Height = Height;
        }
        SettingsStore.Save(_settings);
        foreach (var sub in _subscriptions) sub.Dispose();
    }

    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = ThemeManager.Current.IsDark ? 1 : 0;
            Native.DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
        }
        catch { /* older Windows */ }
    }

    // ------------------------------------------------------------------ logging / status

    private void AppendLog(string message)
    {
        if (LogBox is null) return;
        LogBox.AppendText(message + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private static string Ts() => DateTime.Now.ToString("HH:mm:ss");

    private void LogLine(string message)
    {
        EventBus.Default.Publish(new LogMessage($"[{Ts()}] {message}"));
    }

    private void SetUpdateStatus(string text) => UpdateStatusText.Text = text;

    // ------------------------------------------------------------------ themes / density

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressThemeEvent || !IsLoaded) return;
        if (ThemeCombo.SelectedValue is not string id) return;
        ThemeManager.Apply(id, CompactCheck.IsChecked == true);
        _settings.Theme = id;
        _settings.Compact = CompactCheck.IsChecked == true;
        SettingsStore.Save(_settings);
        EventBus.Default.Publish(new ThemeChanged(id, CompactCheck.IsChecked == true));
        LogLine($"已切换界面风格：{ThemeManager.Current.DisplayName}（{(CompactCheck.IsChecked == true ? "紧凑" : "舒适")}）");
    }

    private void OnDensityChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ThemeManager.Apply(ThemeManager.Current.Id, CompactCheck.IsChecked == true);
        _settings.Compact = CompactCheck.IsChecked == true;
        SettingsStore.Save(_settings);
        EventBus.Default.Publish(new ThemeChanged(ThemeManager.Current.Id, CompactCheck.IsChecked == true));
    }

    // ------------------------------------------------------------------ filtering / search

    private bool FilterItem(object obj)
    {
        if (obj is not ScanItem item) return false;
        if (HideLowCheck?.IsChecked == true && item.Risk == RiskLevel.Low) return false;
        if (OnlyHighCheck?.IsChecked == true && item.Risk != RiskLevel.High) return false;
        if (OnlyRunningCheck?.IsChecked == true && item.State != "运行中") return false;

        foreach (var token in _tokens)
        {
            if (item.Name.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;
            if (item.DisplayName.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;
            if (item.KindText.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;
            if (item.State.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;
            if (item.StartText.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;
            if (item.Signer.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;
            if (item.Path.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;
            if (item.Note.Contains(token, StringComparison.OrdinalIgnoreCase)) continue;
            return false;
        }
        return true;
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        _tokens = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _view?.Refresh();
        UpdateSummary();
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _view?.Refresh();
        UpdateSummary();
    }

    private IEnumerable<ScanItem> VisibleItems() => _view?.Cast<ScanItem>() ?? _items;

    private void UpdateSummary()
    {
        if (SummaryText is null) return;
        var visible = VisibleItems().ToList();
        int high = visible.Count(i => i.Risk == RiskLevel.High);
        int running = visible.Count(i => i.State == "运行中");
        int selected = _items.Count(i => i.Selected);
        int selVisible = visible.Count(i => i.Selected);
        SummaryText.Text = $"显示 {visible.Count} / 共 {_items.Count} 项 · 高危 {high} · 运行中 {running} · 已选 {selected}（当前视图 {selVisible}）";
        if (CleanButton is not null)
            CleanButton.Content = selected > 0 ? $"清理所选 ({selected})" : "清理所选 (Del)";
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScanItem.Selected)) UpdateSummary();
    }

    // ------------------------------------------------------------------ scanning

    private async Task ScanAsync()
    {
        if (_busy) return;
        _busy = true;
        SetBusy(true);
        try
        {
            await Task.Run(() => Scanner.Scan());
        }
        catch (Exception ex)
        {
            LogLine("扫描失败: " + ex.Message);
        }
        finally
        {
            _busy = false;
            SetBusy(false);
            Progress.Visibility = Visibility.Collapsed;
        }
    }

    private void OnScanCompleted(ScanCompleted e)
    {
        _items.Clear();
        foreach (var item in e.Items)
        {
            item.PropertyChanged += OnItemPropertyChanged;
            _items.Add(item);
        }

        if (_view is not null)
        {
            _view.SortDescriptions.Clear();
            _view.SortDescriptions.Add(new SortDescription(nameof(ScanItem.Risk), ListSortDirection.Descending));
            _view.SortDescriptions.Add(new SortDescription(nameof(ScanItem.State), ListSortDirection.Ascending));
            _view.SortDescriptions.Add(new SortDescription(nameof(ScanItem.Name), ListSortDirection.Ascending));
            _view.Refresh();
        }

        ElapsedText.Text = $"扫描耗时 {e.ElapsedMs} ms";
        Progress.Visibility = Visibility.Collapsed;
        ClearDetails();
        UpdateSummary();
        LogLine($"扫描完成：{e.Items.Count} 项候选（高危 {e.Items.Count(i => i.Risk == RiskLevel.High)}），耗时 {e.ElapsedMs} ms");
    }

    private void SetBusy(bool busy)
    {
        ScanButton.IsEnabled = !busy;
        CleanButton.IsEnabled = !busy;
        SelectHighButton.IsEnabled = !busy;
        SelectAllButton.IsEnabled = !busy;
        InvertButton.IsEnabled = !busy;
        UpdateButton.IsEnabled = !busy;
    }

    private async void OnScan(object sender, RoutedEventArgs e) => await ScanAsync();

    // ------------------------------------------------------------------ selection

    private void OnSelectHigh(object sender, RoutedEventArgs e)
    {
        foreach (var item in VisibleItems()) item.Selected = item.Risk == RiskLevel.High;
        UpdateSummary();
        LogLine($"已选中当前视图中的高危项（共 {_items.Count(i => i.Selected)} 项）。");
    }

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        foreach (var item in VisibleItems()) item.Selected = true;
        UpdateSummary();
    }

    private void OnInvertSelection(object sender, RoutedEventArgs e)
    {
        foreach (var item in VisibleItems()) item.Selected = !item.Selected;
        UpdateSummary();
    }

    private ScanItem? CurrentItem => ItemsGrid.SelectedItem as ScanItem;

    private void ToggleCurrentSelection()
    {
        if (CurrentItem is { } item)
        {
            item.Selected = !item.Selected;
            UpdateSummary();
        }
    }

    // ------------------------------------------------------------------ keyboard shortcuts

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;

        if (e.Key == Key.F5)
        {
            e.Handled = true;
            _ = ScanAsync();
            return;
        }
        if (e.Key == Key.F && mods == ModifierKeys.Control)
        {
            e.Handled = true;
            SearchBox.Focus();
            SearchBox.SelectAll();
            return;
        }
        if (e.Key == Key.Escape && SearchBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            if (SearchBox.Text.Length > 0) SearchBox.Clear();
            else Keyboard.ClearFocus();
            return;
        }
        if (SearchBox.IsKeyboardFocusWithin) return;   // don't hijack typing

        if (e.Key == Key.A && mods == ModifierKeys.Control)
        {
            e.Handled = true;
            OnSelectAll(this, new RoutedEventArgs());
            return;
        }
        if (e.Key == Key.D && mods == ModifierKeys.Control)
        {
            e.Handled = true;
            ToggleCurrentSelection();
            return;
        }
        if (e.Key == Key.Space && ItemsGrid.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            ToggleCurrentSelection();
            return;
        }
        if (e.Key == Key.Delete && mods == ModifierKeys.None)
        {
            e.Handled = true;
            OnCleanSelected(this, new RoutedEventArgs());
            return;
        }
        if (e.Key == Key.E && mods == ModifierKeys.Control)
        {
            e.Handled = true;
            OnExportCsv(this, new RoutedEventArgs());
            return;
        }
        if (e.Key == Key.C && mods == ModifierKeys.Control && ItemsGrid.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            OnCopyPath(this, new RoutedEventArgs());
        }
    }

    // ------------------------------------------------------------------ cleaning

    private void RefreshDriverStatus() => DriverClient.PublishStatus();

    private void OnDriverStatusChanged(DriverStatusChanged e)
    {
        _useDriver = e.Available;
        DriverStatusText.Text = e.Text;
        DriverDot.Fill = e.Available
            ? (Brush)FindResource("OkBrush")
            : (Brush)FindResource("MutedBrush");
    }

    private async void OnCleanSelected(object sender, RoutedEventArgs e)
    {
        var selected = _items.Where(i => i.Selected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "请先勾选要清理的项目（空格键切换勾选 / Ctrl+A 全选当前列表）。",
                "ProtectCleaner", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!Confirm(selected)) return;
        await CleanItemsAsync(selected);
    }

    private async void OnCleanSingle(object sender, RoutedEventArgs e)
    {
        if (CurrentItem is not { } item) return;
        if (!Confirm(new List<ScanItem> { item })) return;
        await CleanItemsAsync(new List<ScanItem> { item });
    }

    private bool Confirm(List<ScanItem> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"将停止服务、结束关联进程、删除服务与文件，共 {items.Count} 项：");
        sb.AppendLine();
        foreach (var i in items.Take(12)) sb.AppendLine($"  · {i.Name}  [{i.KindText}]  {i.RiskText}");
        if (items.Count > 12) sb.AppendLine($"  ... 以及其余 {items.Count - 12} 项");
        sb.AppendLine();
        sb.AppendLine("注意：反作弊驱动（ACE / HoYoProtect / BattlEye 等）被删除后，对应游戏需要修复或重装才能启动。");
        sb.AppendLine("部分内核驱动需要重启后才能完全删除。");
        sb.AppendLine();
        sb.Append("确认继续？");
        return MessageBox.Show(this, sb.ToString(), "确认清理", MessageBoxButton.YesNo,
                   MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    private async Task CleanItemsAsync(List<ScanItem> items)
    {
        if (_busy) return;
        _busy = true;
        SetBusy(true);
        bool anyReboot = false;
        EventBus.Default.Publish(new CleanStarted(items.Count));
        try
        {
            RefreshDriverStatus();
            LogLine($"开始清理 {items.Count} 项（内核驱动辅助: {(_useDriver ? "可用" : "不可用")}）。");
            await Task.Run(async () =>
            {
                int index = 0;
                foreach (var item in items)
                {
                    index++;
                    var result = await Cleaner.CleanAsync(item, _useDriver, index, items.Count);
                    anyReboot |= result.RebootRequired;
                }
            });
            EventBus.Default.Publish(new CleanCompleted(anyReboot, items.Count));
            LogLine("清理流程结束。");
        }
        catch (Exception ex)
        {
            LogLine("清理出错: " + ex.Message);
            EventBus.Default.Publish(new CleanCompleted(anyReboot, items.Count));
        }
        finally
        {
            _busy = false;
            SetBusy(false);
        }

        await ScanAsync();

        if (anyReboot)
        {
            MessageBox.Show(this,
                "部分项目（内核驱动 / 被占用的文件）已标记为“重启后删除”。\n请重启电脑以完成清理，重启后再次打开本工具确认结果。",
                "需要重启", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            MessageBox.Show(this, "清理完成。", "ProtectCleaner", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    // ------------------------------------------------------------------ driver

    private void OnInstallDriver(object sender, RoutedEventArgs e)
    {
        LogLine("正在安装并加载内核驱动...");
        var (ok, msg) = DriverClient.InstallAndLoad();
        LogLine(msg);
        MessageBox.Show(this, msg, "驱动", MessageBoxButton.OK,
            ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void OnUninstallDriver(object sender, RoutedEventArgs e)
    {
        LogLine("正在卸载内核驱动...");
        var (_, msg) = DriverClient.UnloadAndRemove();
        LogLine(msg);
    }

    // ------------------------------------------------------------------ update (pub/sub feed)

    private async Task SilentUpdateCheckAsync()
    {
        _silentUpdateCheck = true;
        try
        {
            await UpdateService.CheckAsync(_settings.UpdateFeedUrl, _settings.UpdateChannel);
        }
        finally
        {
            _silentUpdateCheck = false;
        }
    }

    private void OnUpdateChecked(UpdateCheckCompleted e)
    {
        if (e.HasUpdate && e.Info is not null)
        {
            _pendingUpdate = e.Info;
            SetUpdateStatus($"发现新版本 {e.Info.LatestVersion}（当前 {e.Info.CurrentVersion}）");
            if (!_silentUpdateCheck)
            {
                var open = MessageBox.Show(this,
                    $"{e.Message}\n频道：{e.Info.Channel}\n发布时间：{e.Info.Released}\n\n{e.Info.Notes}\n\n是否打开更新窗口下载并安装？",
                    "发现新版本", MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (open == MessageBoxResult.Yes) OpenUpdateWindow();
            }
        }
        else
        {
            SetUpdateStatus(e.Message);
            LogLine(e.Message);
        }
    }

    private void OnUpdateDownloaded(UpdateDownloadCompleted e)
    {
        SetUpdateStatus(e.Success ? "更新已下载并校验完成，可安装" : e.Message);
        LogLine(e.Message);
    }

    private void OnOpenUpdate(object sender, RoutedEventArgs e) => OpenUpdateWindow();

    private void OpenUpdateWindow()
    {
        var win = new UpdateWindow(_settings) { Owner = this };
        win.ShowDialog();
        if (win.SettingsChanged)
        {
            _settings = SettingsStore.Load();
            if (!string.IsNullOrWhiteSpace(_settings.UpdateFeedUrl) && _settings.AutoCheckUpdates)
                _ = SilentUpdateCheckAsync();
        }
    }

    // ------------------------------------------------------------------ export / clipboard

    private void OnExportCsv(object sender, RoutedEventArgs e)
    {
        var rows = VisibleItems().ToList();
        if (rows.Count == 0)
        {
            LogLine("当前视图没有可导出的项目。");
            return;
        }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"protect-cleaner-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("选中,名称,显示名称,类型,状态,启动类型,风险,PID,签名者,路径,备注");
            foreach (var it in rows)
            {
                sb.AppendLine(string.Join(",",
                    Csv(it.Selected ? "是" : "否"), Csv(it.Name), Csv(it.DisplayName), Csv(it.KindText),
                    Csv(it.State), Csv(it.StartText), Csv(it.RiskText), Csv(it.Pid.ToString()),
                    Csv(it.Signer), Csv(it.Path), Csv(it.Note)));
            }
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            LogLine($"已导出 {rows.Count} 项到 {dlg.FileName}");
        }
        catch (Exception ex)
        {
            LogLine("导出失败: " + ex.Message);
        }
    }

    private static string Csv(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }

    private void OnCopyLog(object sender, RoutedEventArgs e) => CopyToClipboard(LogBox.Text, "日志");
    private void OnClearLog(object sender, RoutedEventArgs e) { LogBox.Clear(); }

    private void OnCopyName(object sender, RoutedEventArgs e)
    {
        if (CurrentItem is { } it) CopyToClipboard(it.Name, "服务名");
    }

    private void OnCopyPath(object sender, RoutedEventArgs e)
    {
        if (CurrentItem is { } it) CopyToClipboard(it.Path, "路径");
    }

    private void OnCopySigner(object sender, RoutedEventArgs e)
    {
        if (CurrentItem is { } it) CopyToClipboard(it.Signer, "签名者");
    }

    private void CopyToClipboard(string text, string what)
    {
        try
        {
            Clipboard.SetText(text ?? "");
            LogLine($"已复制{what}到剪贴板。");
        }
        catch (Exception ex)
        {
            LogLine($"复制失败: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ details / row actions

    private void OnShowDetailsForSelection(object sender, RoutedEventArgs e)
    {
        DetailsCheck.IsChecked = true;
        if (CurrentItem is { } it)
        {
            DetailName.Text = it.DisplayTitle;
            DetailIdentity.Text = $"{it.Name}  ·  {it.DisplayName}";
            DetailState.Text = $"{it.State}  /  {it.StartMode}  /  PID {(it.Pid > 0 ? it.Pid.ToString() : "-")}";
            DetailSigner.Text = it.Signer;
            DetailPath.Text = it.Path;
            DetailNote.Text = $"[{it.RiskText}] {(string.IsNullOrEmpty(it.Note) ? "无额外说明" : it.Note)}";
            DetailCleanButton.IsEnabled = true;
            DetailStopButton.IsEnabled = true;
            DetailOpenButton.IsEnabled = !string.IsNullOrEmpty(it.Path);
        }
    }

    private void OnGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CurrentItem is { } it)
        {
            it.Selected = !it.Selected;
            UpdateSummary();
        }
    }

    private async void OnStopDisableSingle(object sender, RoutedEventArgs e)
    {
        if (CurrentItem is not { } item) return;
        bool stopped = Native.StopService(item.Name, 4000);
        bool disabled = Native.DisableService(item.Name);
        LogLine($"{item.Name}: 停止 {(stopped ? "成功" : "失败/未运行")}，禁用 {(disabled ? "成功" : "失败")}");
        await ScanAsync();
    }

    private void OnOpenLocation(object sender, RoutedEventArgs e)
    {
        if (CurrentItem is not { } item) return;
        try
        {
            var path = item.Path;
            if (File.Exists(path))
                Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Directory.Exists(Path.GetDirectoryName(path) ?? ""))
                Process.Start("explorer.exe", $"\"{Path.GetDirectoryName(path)}\"");
            else
                LogLine("路径不存在: " + path);
        }
        catch (Exception ex)
        {
            LogLine("打开目录失败: " + ex.Message);
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CurrentItem is not { } item)
        {
            ClearDetails();
            return;
        }
        DetailName.Text = item.DisplayTitle;
        DetailIdentity.Text = $"{item.Name}  ·  {item.DisplayName}";
        DetailState.Text = $"{item.State}  /  {item.StartMode}  /  PID {(item.Pid > 0 ? item.Pid.ToString() : "-")}";
        DetailSigner.Text = item.Signer;
        DetailPath.Text = item.Path;
        DetailNote.Text = $"[{item.RiskText}] {(string.IsNullOrEmpty(item.Note) ? "无额外说明" : item.Note)}";
        DetailCleanButton.IsEnabled = true;
        DetailStopButton.IsEnabled = true;
        DetailOpenButton.IsEnabled = !string.IsNullOrEmpty(item.Path);
    }

    private void ClearDetails()
    {
        DetailName.Text = "未选择项目";
        DetailIdentity.Text = "-";
        DetailState.Text = "-";
        DetailSigner.Text = "-";
        DetailPath.Text = "-";
        DetailNote.Text = "-";
        DetailCleanButton.IsEnabled = false;
        DetailStopButton.IsEnabled = false;
        DetailOpenButton.IsEnabled = false;
    }
}
