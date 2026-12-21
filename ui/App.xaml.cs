using System.Windows;

namespace ProtectCleaner;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // SeDebugPrivilege is required by the kernel driver IOCTL gate.
        Native.EnablePrivilege("SeDebugPrivilege");

        var settings = SettingsStore.Load();
        ThemeManager.Apply(settings.Theme, settings.Compact);

        base.OnStartup(e);
    }
}
