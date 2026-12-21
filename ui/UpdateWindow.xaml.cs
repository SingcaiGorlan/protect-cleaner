using System.Windows;

namespace ProtectCleaner;

public partial class UpdateWindow : Window
{
    private readonly AppSettings _settings;
    private readonly List<IDisposable> _subscriptions = new();
    private UpdateInfo? _info;

    public bool SettingsChanged { get; private set; }

    public UpdateWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;

        CurrentText.Text = $"当前版本：v{UpdateService.CurrentVersionText}";
        FeedBox.Text = settings.UpdateFeedUrl;
        ChannelCombo.ItemsSource = new[] { "stable", "beta" };
        ChannelCombo.SelectedItem = settings.UpdateChannel == "beta" ? "beta" : "stable";
        AutoCheckBox.IsChecked = settings.AutoCheckUpdates;

        var bus = EventBus.Default;
        _subscriptions.Add(bus.Subscribe<UpdateProgress>(e => Dispatcher.Invoke(() =>
        {
            Progress.Visibility = Visibility.Visible;
            Progress.IsIndeterminate = false;
            Progress.Value = e.Percent;
            ProgressText.Text = $"{e.Status} ({e.Percent:F0}%)";
        }), onUiThread: true));
        _subscriptions.Add(bus.Subscribe<UpdateCheckCompleted>(e => Dispatcher.Invoke(() =>
        {
            Progress.Visibility = Visibility.Collapsed;
            ProgressText.Text = "";
            ResultText.Text = e.Message;
            if (e.HasUpdate && e.Info is not null)
            {
                _info = e.Info;
                NotesBox.Text = BuildNotes(e.Info);
                DownloadButton.IsEnabled = e.Info.Asset is not null;
                ApplyButton.IsEnabled = UpdateService.HasStagedUpdate;
            }
            else
            {
                _info = null;
                DownloadButton.IsEnabled = false;
                ApplyButton.IsEnabled = UpdateService.HasStagedUpdate;
            }
        }), onUiThread: true));
        _subscriptions.Add(bus.Subscribe<UpdateDownloadCompleted>(e => Dispatcher.Invoke(() =>
        {
            ResultText.Text = e.Message;
            DownloadButton.IsEnabled = !e.Success && _info is not null;
            ApplyButton.IsEnabled = e.Success || UpdateService.HasStagedUpdate;
            if (!e.Success) Progress.Visibility = Visibility.Collapsed;
        }), onUiThread: true));

        if (UpdateService.HasStagedUpdate)
        {
            ApplyButton.IsEnabled = true;
            ResultText.Text = "检测到已下载并校验完成的更新，可直接点击“立即重启并应用更新”。";
        }
    }

    private static string BuildNotes(UpdateInfo info)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"版本：{info.LatestVersion}（频道 {info.Channel}）");
        sb.AppendLine($"发布时间：{info.Released}");
        if (info.Asset is not null)
        {
            sb.AppendLine($"文件：{info.Asset.File}  大小：{info.Asset.Size} 字节");
            sb.AppendLine($"SHA-256：{info.Asset.Sha256}");
        }
        sb.AppendLine();
        sb.AppendLine(string.IsNullOrWhiteSpace(info.Notes) ? "（无更新说明）" : info.Notes);
        return sb.ToString();
    }

    private void SaveFields()
    {
        var feed = (FeedBox.Text ?? "").Trim();
        var channel = ChannelCombo.SelectedItem as string ?? "stable";
        var auto = AutoCheckBox.IsChecked == true;
        if (_settings.UpdateFeedUrl != feed || _settings.UpdateChannel != channel || _settings.AutoCheckUpdates != auto)
        {
            _settings.UpdateFeedUrl = feed;
            _settings.UpdateChannel = channel;
            _settings.AutoCheckUpdates = auto;
            SettingsStore.Save(_settings);
            SettingsChanged = true;
        }
    }

    private async void OnCheck(object sender, RoutedEventArgs e)
    {
        SaveFields();
        CheckButton.IsEnabled = false;
        DownloadButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        NotesBox.Text = "";
        try
        {
            _info = await UpdateService.CheckAsync((FeedBox.Text ?? "").Trim(),
                ChannelCombo.SelectedItem as string ?? "stable");
        }
        finally
        {
            CheckButton.IsEnabled = true;
        }
    }

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        if (_info is null) return;
        SaveFields();
        DownloadButton.IsEnabled = false;
        CheckButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = false;
        Progress.Value = 0;
        try
        {
            await UpdateService.DownloadAndStageAsync(_info);
        }
        finally
        {
            CheckButton.IsEnabled = true;
        }
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            "将关闭 ProtectCleaner，等待进程退出后把新版本文件复制到安装目录并重新启动。\n\n确认立即应用更新？",
            "应用更新", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        SaveFields();
        UpdateService.LaunchApplyScript();
        Application.Current.Shutdown();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        SaveFields();
        foreach (var sub in _subscriptions) sub.Dispose();
    }
}
