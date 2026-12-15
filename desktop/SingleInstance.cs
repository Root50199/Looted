using System.Runtime.InteropServices;
using System.Windows;

namespace Companion;

internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex mutex;
    private readonly EventWaitHandle activation;
    private readonly RegisteredWaitHandle registration;

    private SingleInstance(Mutex mutex, EventWaitHandle activation, Application app)
    {
        this.mutex = mutex;
        this.activation = activation;
        registration = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) =>
        {
            if (app.Dispatcher.HasShutdownStarted) return;
            app.Dispatcher.BeginInvoke(() =>
            {
                if (app.MainWindow is Looted.MainWindow window) window.RestoreFromTray();
            });
        }, null, Timeout.Infinite, false);
    }

    internal static SingleInstance? Start(string appName, Application app)
    {
        string prefix = @"Global\Root50199.Companion." + appName;
        var mutex = new Mutex(false, prefix + ".Instance", out bool primary);
        if (!primary)
        {
            mutex.Dispose();
            EventWaitHandle? signal = null;
            for (int attempt = 0; attempt < 40 && signal is null; attempt++)
            {
                try { signal = EventWaitHandle.OpenExisting(prefix + ".Activate"); }
                catch (WaitHandleCannotBeOpenedException) { Thread.Sleep(50); }
            }
            using (signal ?? throw new InvalidOperationException("The existing instance did not become ready."))
            {
                AllowSetForegroundWindow(uint.MaxValue);
                signal.Set();
            }
            return null;
        }
        try
        {
            var signal = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + ".Activate", out bool created);
            if (!created)
            {
                signal.Dispose();
                throw new InvalidOperationException("The activation signal is already in use.");
            }
            return new SingleInstance(mutex, signal, app);
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        registration.Unregister(null);
        activation.Dispose();
        mutex.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
