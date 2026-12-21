using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace ProtectCleaner;

public enum RiskLevel
{
    Low = 0,
    Medium = 1,
    High = 2,
}

public enum ItemKind
{
    Service,
    Driver,
}

public sealed class ScanItem : INotifyPropertyChanged
{
    private bool _selected;

    public required string Name { get; init; }
    public string DisplayName { get; init; } = "";
    public ItemKind Kind { get; init; }
    public string State { get; init; } = "";
    public string StartMode { get; init; } = "";
    public string Signer { get; init; } = "";
    public string Path { get; init; } = "";
    public uint Pid { get; init; }
    public RiskLevel Risk { get; init; }
    public string Note { get; init; } = "";

    public string KindText => Kind == ItemKind.Driver ? "驱动" : "服务";
    public string RiskText => Risk switch
    {
        RiskLevel.High => "高危",
        RiskLevel.Medium => "关注",
        _ => "普通",
    };
    public string StartText => StartMode;
    public string ProcessText => Pid > 0 ? Pid.ToString() : "-";
    public string DisplayTitle => string.IsNullOrWhiteSpace(DisplayName) || DisplayName == Name
        ? Name
        : $"{Name}  ·  {DisplayName}";

    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            _selected = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
