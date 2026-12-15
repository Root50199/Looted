using System.IO;
using System.Text.Json;

namespace Looted;

internal static class CharacterDisplayOrder
{
    private static readonly Dictionary<string, int> Ranks = LoadRanks();

    private static Dictionary<string, int> LoadRanks()
    {
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "character-order.local.json");
            if (File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(path)) is { } order)
                foreach (var (name, rank) in order)
                    if (!string.IsNullOrWhiteSpace(name)) ranks.TryAdd(name.Trim(), rank);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not load local character order: {0}", ex.GetType().Name);
        }
        return ranks;
    }

    internal static int Rank(string? name) =>
        name != null && Ranks.TryGetValue(name.Trim(), out int rank) ? rank : int.MaxValue;

    internal static IOrderedEnumerable<T> InCharacterOrder<T>(this IEnumerable<T> rows, Func<T, string?> name) =>
        rows.OrderBy(row => Rank(name(row))).ThenBy(name, StringComparer.OrdinalIgnoreCase);
}
