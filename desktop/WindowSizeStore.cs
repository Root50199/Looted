using System.IO;
using System.Text.Json;

namespace Looted;

public sealed record WindowSize(double Width, double Height, double? Left = null, double? Top = null, bool Maximized = false);

public sealed class WindowSizeStore(string settingsPath)
{
    private readonly string path = System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(settingsPath))!, "window-size.json");

    public WindowSize? Load()
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        var size = JsonSerializer.Deserialize<WindowSize>(stream, SettingsStore.JsonOptions)
            ?? throw new InvalidDataException("Window size must contain a JSON object.");
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) ||
            size.Width < 780 || size.Height < 540 || size.Width > 32768 || size.Height > 32768 ||
            size.Left is double left && !double.IsFinite(left) || size.Top is double top && !double.IsFinite(top))
            throw new InvalidDataException("Window size is outside the supported range.");
        return size;
    }

    public void Save(WindowSize size)
    {
        string directory = System.IO.Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        string temporary = System.IO.Path.Combine(directory, $".window-size-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, size, SettingsStore.JsonOptions);
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
