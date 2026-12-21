using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;

namespace ProtectCleaner;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<ScanItem> _items = new();
    private ICollectionView? _view;
    private bool _busy;
    private bool _useDriver;

    public MainWindow()
    {
        InitializeComponent();
        LogBox.Text = "";
        Log($"[{DateTime.Now:HH:mm:ss}] ProtectCleaner 启动");
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyDarkTitleBar();
        _view = CollectionViewSource.GetDefaultView(_items);
        _view.Filter = FilterItem;
        ItemsGrid.ItemsSource = _view;
        RefreshDriverStatus();
        _ = ScanAsync();
    }

    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1;
            Native.DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
        }
        catch { /* older Windows */ }
    }

    private void Log(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => Log(message));
            return;
        }
        LogBox.AppendText(message + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private static string Ts() => DateTime.Now.ToString("HH:mm:ss");
    private void LogLine(string message) => Log($"[{Ts()}] {message}");

    private bool FilterItem(object obj)
    {
        if (obj is not ScanItem item) return false;
        if (HideLowCheck.IsChecked == true && item.Risk == RiskLevel.Low) return false;
        return true;
    }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        _view?.Refresh();
        UpdateSummary();
    }

    private void RefreshDriverStatus()
    {
        bool available = DriverClient.IsAvailable(out uint version);
        _useDriver = available;
        DriverStatusText.Text = DriverClient.StatusText();
        DriverDot.Fill = available
            ? (Brush)FindResource("OkBrush")
            : (Brush)FindResource("MutedBrush");
    }

    private async Task ScanAsync()
    {
        if (_busy) return;
        _busy = true;
        SetBusy(true);
        try
        {
            LogLine("开始扫描服务与驱动...");
            var result = await Task.Run(() => Scanner.Scan(m => Dispatcher.Invoke(() => LogLine(m))));

            _items.Clear();
            foreach (var item in result) _items.Add(item);
            _view?.Refresh();
            UpdateSummary();
            ClearDetails();
            LogLine($"扫描完成：{_items.Count} 项候选，其中高危 {_items.Count(i => i.Risk == RiskLevel.High)} 项。");
        }
        catch (Exception ex)
        {
            LogLine("扫描失败: " + ex.Message);
        }
        finally
        {
            _busy = false;
            SetBusy(false);
        }
    }

    private void UpdateSummary()
    {
        int high = _items.Count(i => i.Risk == RiskLevel.High);
        int running = _items.Count(i => i.State == "运行中");
        int selected = _items.Count(i => i.Selected);
        SummaryText.Text = $"共 {_items.Count} 项 · 高危 {high} · 运行中 {running} · 已选 {selected}";
    }

    private void SetBusy(bool busy)
    {
        ScanButton.IsEnabled = !busy;
        CleanButton.IsEnabled = !busy;
        CleanHighButton.IsEnabled = !busy;
    }

    private async void OnScan(object sender, RoutedEventArgs e) => await ScanAsync();

    private void OnSelectHigh(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items)
            item.Selected = item.Risk == RiskLevel.High;
        UpdateSummary();
        LogLine($"已选中全部高危项（{_items.Count(i => i.Selected)} 项）。");
    }

    private async void OnCleanSelected(object sender, RoutedEventArgs e)
    {
        var selected = _items.Where(i => i.Selected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "请先勾选要清理的项目。", "ProtectCleaner", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!Confirm(selected)) return;
        await CleanItemsAsync(selected);
    }

    private async void OnCleanSingle(object sender, RoutedEventArgs e)
    {
        if (ItemsGrid.SelectedItem is not ScanItem item) return;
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
        try
        {
            RefreshDriverStatus();
            LogLine($"开始清理 {items.Count} 项（内核驱动辅助: {(_useDriver ? "可用" : "不可用")}）。");
            await Task.Run(async () =>
            {
                foreach (var item in items)
                {
                    var result = await Cleaner.CleanAsync(item, _useDriver, m => Dispatcher.Invoke(() => LogLine(m)));
                    anyReboot |= result.RebootRequired;
                }
            });
            LogLine("清理流程结束。");
        }
        catch (Exception ex)
        {
            LogLine("清理出错: " + ex.Message);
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

    private void OnInstallDriver(object sender, RoutedEventArgs e)
    {
        LogLine("正在安装并加载内核驱动...");
        var (ok, msg) = DriverClient.InstallAndLoad();
        LogLine(msg);
        RefreshDriverStatus();
        MessageBox.Show(this, msg, "驱动", MessageBoxButton.OK,
            ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void OnUninstallDriver(object sender, RoutedEventArgs e)
    {
        LogLine("正在卸载内核驱动...");
        var (_, msg) = DriverClient.UnloadAndRemove();
        LogLine(msg);
        RefreshDriverStatus();
    }

    private void OnStopDisableSingle(object sender, RoutedEventArgs e)
    {
        if (ItemsGrid.SelectedItem is not ScanItem item) return;
        bool stopped = Native.StopService(item.Name, 4000);
        bool disabled = Native.DisableService(item.Name);
        LogLine($"{item.Name}: 停止 {(stopped ? "成功" : "失败/未运行")}，禁用 {(disabled ? "成功" : "失败")}");
        _ = ScanAsync();
    }

    private void OnOpenLocation(object sender, RoutedEventArgs e)
    {
        if (ItemsGrid.SelectedItem is not ScanItem item) return;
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
        if (ItemsGrid.SelectedItem is not ScanItem item)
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
