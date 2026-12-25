using System.IO;
using System.Text.Json;

namespace Looted;

public sealed class SettingsStore(string path)
{
    public string Path { get; } = System.IO.Path.GetFullPath(path);
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true
    };

    public static string DefaultPath()
    {
        string? configured = Environment.GetEnvironmentVariable("LOOTED_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
            return System.IO.Path.Combine(configured, "settings.json");
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(System.IO.Path.Combine(directory.FullName, "desktop", "Looted.csproj")) &&
                File.Exists(System.IO.Path.Combine(directory.FullName, "go.mod")))
                return System.IO.Path.Combine(directory.FullName, "data", "settings.json");
        }
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Looted", "settings.json");
    }

    public Settings Load()
    {
        using var stream = File.Exists(Path) ? File.OpenRead(Path) :
            typeof(SettingsStore).Assembly.GetManifestResourceStream("Looted.ReforgeDefaults.json")
            ?? throw new InvalidDataException("Missing built-in reforge preferences.");
        var settings = JsonSerializer.Deserialize<Settings>(stream, JsonOptions)
            ?? throw new InvalidDataException("Settings must contain a JSON object.");
        if (settings.Version == 2)
        {
            settings.Version = 3;
        }
        Validate(settings);
        foreach (var preference in settings.Preferences.Values.SelectMany(l => l.Values).SelectMany(e => e.Values))
            preference.Extra?.Remove("multipliers");
        return settings;
    }

    public static Uri ValidateOrigin(string origin)
    {
        if (string.IsNullOrWhiteSpace(origin) || !Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 ||
            uri.UserInfo.Length > 0 || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new InvalidDataException("Airgetlam URL must be an HTTP(S) origin without credentials or a path.");
        return uri;
    }

    public static void Validate(Settings settings)
    {
        if (settings.Version != 3) throw new InvalidDataException($"Unsupported settings version {settings.Version}.");
        settings.AirgetlamUrl = ValidateOrigin(settings.AirgetlamUrl).GetLeftPart(UriPartial.Authority);
        if (settings.Slots is null || settings.Slots.Count is < 1 or > 64 ||
            settings.Slots.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 64) ||
            settings.Slots.Distinct(StringComparer.OrdinalIgnoreCase).Count() != settings.Slots.Count)
            throw new InvalidDataException("Slots must contain 1-64 distinct, nonempty names of at most 64 characters.");
        if (settings.Preferences is null || settings.Highlights is null || settings.IgnoredItemIds is null || settings.HighlightedItemIds is null)
            throw new InvalidDataException("Settings are missing preferences, highlights, or ignored item IDs.");
        foreach (var (slot, lists) in settings.Preferences)
        {
            if (!settings.Slots.Contains(slot, StringComparer.OrdinalIgnoreCase) || lists is null)
                throw new InvalidDataException($"Preferences refer to invalid slot {slot}.");
            foreach (var (list, effects) in lists)
            {
                if (string.IsNullOrWhiteSpace(list) || effects is null || effects.Count > 10000 ||
                    effects.Any(e => e.Key == 0 || e.Value is null || e.Value.Importance is < 0 or > 5))
                    throw new InvalidDataException($"Invalid reforge preferences in {slot}/{list}.");
            }
        }
        if (settings.IgnoredGearEntities is null || settings.IgnoredGearEntities.Any(id =>
            !ulong.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) || value == 0))
            throw new InvalidDataException("Ignored gear requires a valid item entity ID.");
        if (settings.IgnoredItemIds.Contains(0) || settings.IgnoredItemIds.Distinct().Count() != settings.IgnoredItemIds.Count)
            throw new InvalidDataException("Ignored item IDs must be positive and unique.");
        settings.IgnoredItemIds.Sort();
        if (settings.HighlightedItemIds.Contains(0) || settings.HighlightedItemIds.Distinct().Count() != settings.HighlightedItemIds.Count)
            throw new InvalidDataException("Highlighted item IDs must be positive and unique.");
        settings.HighlightedItemIds.Sort();
    }

    public void Save(Settings settings)
    {
        Validate(settings);
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions);
        string directory = System.IO.Path.GetDirectoryName(Path) ?? throw new InvalidDataException("Settings directory is missing.");
        Directory.CreateDirectory(directory);
        if (File.Exists(Path) && !File.Exists(Path + ".before-native.bak"))
            File.Copy(Path, Path + ".before-native.bak");
        string temporary = System.IO.Path.Combine(directory, $".settings-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(true);
            }
            File.Move(temporary, Path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
