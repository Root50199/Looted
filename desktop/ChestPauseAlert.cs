namespace Looted;

internal sealed class ChestPauseAlert
{
    private Dictionary<string, (int Left, ulong Steps)> previous = [];
    private long? lastOpen;
    public bool Visible { get; private set; }

    public bool Update(Dictionary<string, (int Left, ulong Steps)> current, long now)
    {
        // Visible counts also drop when a player walks away.
        bool opened = current.Any(pair => previous.TryGetValue(pair.Key, out var old) &&
            pair.Value.Steps > old.Steps);
        bool continuous = current.Keys.Any(previous.ContainsKey);
        previous = current;
        if (!continuous || current.Values.All(c => c.Left == 0))
        {
            lastOpen = null;
            Visible = false;
        }
        else if (opened)
        {
            lastOpen = now;
            Visible = false;
        }
        if (Visible || lastOpen is not long start || now - start < 10000) return false;
        Visible = true;
        return true;
    }
}
