using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ProtectCleaner;

/// <summary>
/// Online updater. The client subscribes to a feed URL + channel; the publisher publishes a
/// manifest (JSON) and a versioned zip next to it. Checks publish events on the EventBus.
/// </summary>
public static class UpdateService
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("ProtectCleaner-Updater/1.0");
        return c;
    }

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);

    public static string CurrentVersionText => CurrentVersion.ToString(3);

    public static string LocalDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProtectCleaner");

    public static string UpdateWorkDir => Path.Combine(LocalDataDir, "update");
    public static string StagingDir => Path.Combine(UpdateWorkDir, "staging");

    /// <summary>Fetches the manifest feed and compares versions. Returns null if no update or on failure.</summary>
    public static async Task<UpdateInfo?> CheckAsync(string? feedUrl, string channel, CancellationToken ct = default)
    {
        EventBus.Default.Publish(new UpdateCheckStarted());
        try
        {
            if (string.IsNullOrWhiteSpace(feedUrl))
            {
                EventBus.Default.Publish(new UpdateCheckCompleted(false, null, "未配置更新订阅源（联网更新源地址）"));
                return null;
            }
            var url = feedUrl.Trim();
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                EventBus.Default.Publish(new UpdateCheckCompleted(false, null, "更新源地址必须以 http:// 或 https:// 开头"));
                return null;
            }

            var json = await Http.GetStringAsync(url, ct);
            UpdateManifest? manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<UpdateManifest>(json, JsonOptions);
            }
            catch (JsonException)
            {
                EventBus.Default.Publish(new UpdateCheckCompleted(false, null,
                    $"更新源返回的不是有效 JSON 清单（可能填了仓库/网页地址）。请填写 update-manifest.json 直链，例如 {DefaultFeedUrl}"));
                return null;
            }
            if (manifest is null)
            {
                EventBus.Default.Publish(new UpdateCheckCompleted(false, null, "更新清单内容为空"));
                return null;
            }
            if (manifest.Channels is null || !manifest.Channels.TryGetValue(channel, out var ch) || ch is null)
            {
                EventBus.Default.Publish(new UpdateCheckCompleted(false, null,
                    $"更新清单中没有订阅频道 “{channel}”（可用频道：{string.Join(", ", manifest.Channels?.Keys ?? Enumerable.Empty<string>())}）"));
                return null;
            }
            if (!Version.TryParse(ch.Version.TrimStart('v', 'V'), out var latest))
            {
                EventBus.Default.Publish(new UpdateCheckCompleted(false, null, $"清单中的版本号无效：{ch.Version}"));
                return null;
            }

            var current = CurrentVersion;
            var asset = ch.Assets?.FirstOrDefault(a => a.Rid.Equals("win-x64", StringComparison.OrdinalIgnoreCase))
                        ?? ch.Assets?.FirstOrDefault();
            var info = new UpdateInfo
            {
                CurrentVersion = current,
                LatestVersion = latest,
                Channel = channel,
                Manifest = ch,
                Asset = asset,
            };

            if (latest > current)
            {
                var msg = $"发现新版本 {latest.ToString(3)}（当前 {current.ToString(3)}，频道 {channel}）";
                EventBus.Default.Publish(new UpdateCheckCompleted(true, info, msg));
                return info;
            }

            EventBus.Default.Publish(new UpdateCheckCompleted(false, null, $"已是最新版本 {current.ToString(3)}（频道 {channel}）"));
            return null;
        }
        catch (Exception ex)
        {
            EventBus.Default.Publish(new UpdateCheckCompleted(false, null, "检查更新失败: " + ex.Message));
            return null;
        }
    }

    /// <summary>Downloads the update zip, verifies SHA-256 and extracts it to the staging directory.</summary>
    public static async Task<bool> DownloadAndStageAsync(UpdateInfo info, CancellationToken ct = default)
    {
        try
        {
            var asset = info.Asset ?? throw new InvalidOperationException("更新清单未提供 win-x64 资产");
            if (string.IsNullOrWhiteSpace(asset.Url))
                throw new InvalidOperationException("更新清单未提供下载地址");

            Directory.CreateDirectory(UpdateWorkDir);
            var fileName = Path.GetFileName(asset.File);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = $"ProtectCleaner-{info.LatestVersion}-win-x64.zip";
            var zipPath = Path.Combine(UpdateWorkDir, fileName);

            EventBus.Default.Publish(new UpdateProgress(0, "准备下载…"));
            using (var resp = await Http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? asset.Size;
                await using var fs = File.Create(zipPath);
                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[81920];
                long read = 0;
                int n;
                while ((n = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                    read += n;
                    var pct = total > 0 ? Math.Min(100.0, read * 100.0 / total) : 0;
                    var status = total > 0
                        ? $"下载中 {read / 1048576.0:F1} / {total / 1048576.0:F1} MB"
                        : $"下载中 {read / 1048576.0:F1} MB";
                    EventBus.Default.Publish(new UpdateProgress(pct, status));
                }
            }

            // SHA-256 verification
            EventBus.Default.Publish(new UpdateProgress(100, "正在校验 SHA-256…"));
            var actual = await Task.Run(() =>
            {
                using var sha = SHA256.Create();
                using var fs = File.OpenRead(zipPath);
                return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
            }, ct);

            if (!string.IsNullOrWhiteSpace(asset.Sha256) &&
                !actual.Equals(asset.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SHA-256 校验失败：清单 {asset.Sha256.Trim()[..Math.Min(12, asset.Sha256.Trim().Length)]}… ≠ 实际 {actual[..12]}…");
            }

            // Extract into staging
            if (Directory.Exists(StagingDir)) Directory.Delete(StagingDir, true);
            Directory.CreateDirectory(StagingDir);
            ZipFile.ExtractToDirectory(zipPath, StagingDir, overwriteFiles: true);

            // Zip may contain a single top-level folder: flatten it.
            var entries = Directory.GetFileSystemEntries(StagingDir);
            if (entries.Length == 1 && Directory.Exists(entries[0]) &&
                Directory.GetFiles(entries[0], "ProtectCleaner.exe").Length > 0)
            {
                var inner = entries[0];
                foreach (var item in Directory.GetFileSystemEntries(inner))
                {
                    var dest = Path.Combine(StagingDir, Path.GetFileName(item));
                    if (Directory.Exists(item)) Directory.Move(item, dest);
                    else File.Move(item, dest);
                }
                Directory.Delete(inner, true);
            }

            var exe = Path.Combine(StagingDir, "ProtectCleaner.exe");
            if (!File.Exists(exe))
                throw new InvalidDataException("更新包中缺少 ProtectCleaner.exe");

            File.WriteAllText(Path.Combine(UpdateWorkDir, "ready.txt"),
                $"{info.LatestVersion}\n{DateTime.Now:O}\n{actual}\n", new UTF8Encoding(false));

            EventBus.Default.Publish(new UpdateProgress(100, $"更新 {info.LatestVersion} 已下载并校验完成"));
            EventBus.Default.Publish(new UpdateDownloadCompleted(true, $"更新 {info.LatestVersion} 已下载并校验完成，可应用更新"));
            return true;
        }
        catch (Exception ex)
        {
            EventBus.Default.Publish(new UpdateDownloadCompleted(false, "下载更新失败: " + ex.Message));
            return false;
        }
    }

    /// <summary>Writes the apply-update helper script that swaps files after this process exits.</summary>
    public static string PrepareApplyScript(out string installDir)
    {
        installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Directory.CreateDirectory(UpdateWorkDir);

        var exePath = Environment.ProcessPath ?? Path.Combine(installDir, "ProtectCleaner.exe");
        var scriptPath = Path.Combine(UpdateWorkDir, "apply-update.ps1");
        int pid = Environment.ProcessId;

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine($"$targetPid = {pid}");
        sb.AppendLine("while (Get-Process -Id $targetPid -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 400 }");
        sb.AppendLine($"robocopy \"{StagingDir}\" \"{installDir}\" /E /R:3 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null");
        sb.AppendLine($"Start-Process -FilePath \"{exePath}\"");
        sb.AppendLine("Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force");
        File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(true));
        return scriptPath;
    }

    /// <summary>Starts the detached apply-update script. Caller decides whether to exit now.</summary>
    public static string LaunchApplyScript()
    {
        var script = PrepareApplyScript(out _);
        Process.Start(new ProcessStartInfo("powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
        return script;
    }

    public const string DefaultFeedUrl = "https://singcaigorlan.github.io/protect-cleaner/update-manifest.json";

    public static bool HasStagedUpdate => File.Exists(Path.Combine(UpdateWorkDir, "ready.txt"));
}
