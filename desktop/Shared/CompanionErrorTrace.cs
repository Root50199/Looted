using System.Text.Json;
using System.Windows;

namespace Companion;

// Nuadha timestamps and stores the redirected standard error of managed apps.
internal static class CompanionErrorTrace
{
    private static readonly Dictionary<(string, Type), DateTimeOffset> last = new();

    internal static void Attach(Application application)
    {
        application.DispatcherUnhandledException += (_, args) => Report("dispatcher-unhandled", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception error) Report("appdomain-unhandled", error);
        };
        TaskScheduler.UnobservedTaskException += (_, args) => Report("unobserved-task", args.Exception);
    }

    internal static void Report(string operation, Exception error, string? detail = null)
    {
        var now = DateTimeOffset.UtcNow;
        lock (last)
        {
            var key = (operation, error.GetType());
            if (last.TryGetValue(key, out var prior) && now - prior < TimeSpan.FromSeconds(15)) return;
            last[key] = now;
        }
        Write(operation, detail, error.ToString());
    }

    internal static void Note(string operation, string detail) => Write(operation, detail, null);

    private static void Write(string operation, string? detail, string? exception)
    {
        try { Console.Error.WriteLine(JsonSerializer.Serialize(new { Operation = operation, Detail = detail, Exception = exception })); }
        catch (System.IO.IOException) { }
    }
}
