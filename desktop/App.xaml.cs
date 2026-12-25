using System.IO;
using System.Text.Json;
using System.Windows;
using Companion;

namespace Looted;

public partial class App : Application
{
    public bool ResourcesOnly { get; init; }
    private SingleInstance? instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (ResourcesOnly) return;
        CompanionErrorTrace.Attach(this);
        try
        {
            instance = SingleInstance.Start("Looted", this);
            if (instance is null) { Shutdown(); return; }
            var store = new SettingsStore(SettingsStore.DefaultPath());
            var window = new MainWindow(store, store.Load());
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
        {
            CompanionErrorTrace.Report("startup", ex);
            MessageBox.Show($"Looted could not start or activate its existing instance. Settings have not been overwritten.\n\n{ex.Message}",
                "Looted startup error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
