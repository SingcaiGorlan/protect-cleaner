namespace ProtectCleaner;

// -------- update manifest feed (publish-subscribe model) --------
// Publisher: scripts/Publish-Update.ps1 packages bin/ui + manifest per channel.
// Subscriber (client): polls the configured feed URL for its subscribed channel.

public sealed class UpdateManifest
{
    public int Schema { get; set; } = 1;
    public Dictionary<string, UpdateChannelManifest> Channels { get; set; } = new();
}

public sealed class UpdateChannelManifest
{
    public string Version { get; set; } = "0.0.0";
    public string Released { get; set; } = "";
    public string Notes { get; set; } = "";
    public List<UpdateAsset> Assets { get; set; } = new();
}

public sealed class UpdateAsset
{
    public string Rid { get; set; } = "win-x64";
    public string File { get; set; } = "";
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
}

public sealed class UpdateInfo
{
    public required Version CurrentVersion { get; init; }
    public required Version LatestVersion { get; init; }
    public required string Channel { get; init; }
    public required UpdateChannelManifest Manifest { get; init; }
    public UpdateAsset? Asset { get; init; }
    public string Notes => Manifest.Notes;
    public string Released => Manifest.Released;
}

// -------- update events on the EventBus --------
public sealed record UpdateCheckStarted;
public sealed record UpdateCheckCompleted(bool HasUpdate, UpdateInfo? Info, string Message);
public sealed record UpdateProgress(double Percent, string Status);
public sealed record UpdateDownloadCompleted(bool Success, string Message);
