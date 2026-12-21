using System.Windows;

namespace ProtectCleaner;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Ensure EventBus "onUiThread" subscriptions marshal to the WPF dispatcher.
        System.Threading.SynchronizationContext.SetSynchronizationContext(
            new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher));
        // SeDebugPrivilege is required by the kernel driver IOCTL gate.
        Native.EnablePrivilege("SeDebugPrivilege");

        var settings = SettingsStore.Load();
        ThemeManager.Apply(settings.Theme, settings.Compact);

        base.OnStartup(e);
    }
}
