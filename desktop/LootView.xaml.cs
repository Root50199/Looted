using Companion;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Windows.Controls;

namespace Looted;

public sealed record ClientChoice(string Id, string Label);

public partial class LootView : UserControl, IDisposable
{
    private readonly AirgetlamClient airgetlam;
    private readonly Func<IReadOnlyList<uint>> ignored;
    private readonly Func<IReadOnlyList<uint>> highlighted;
    private readonly Func<uint, bool, bool>? changeRule;
    private readonly CancellationTokenSource lifetime = new();
    private IReadOnlyList<ClientLoot> snapshots = [];
    private static readonly TimeSpan GoneHold = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GoneFade = TimeSpan.FromMilliseconds(450);
    private readonly DispatcherTimer goneTimer = new();
    private IReadOnlyList<GroundRow> lastObserved = [];
    private readonly Dictionary<string, GroundRow[]> goneRows = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Client, string Entity), GroundItem> pendingDrops = [];
    public event Action<uint,string,bool>? DropObserved;
    private readonly HashSet<(string Entity,uint Item)> announced=[];
    private readonly Queue<(string Entity,uint Item)> order=[];
    private readonly HashSet<(string Client,string Character)> initialized=[];
    private void ObserveDrop(GroundItem item,bool fresh)
    {
        var key=(item.EntityId,item.Info.ItemId);
        if(item.Info.ItemId==0 || !ulong.TryParse(item.EntityId,out var entity) || entity==0 || !announced.Add(key))return;
        order.Enqueue(key);
        if(order.Count>32768)announced.Remove(order.Dequeue());
        DropObserved?.Invoke(item.Info.ItemId,item.Info.DisplayName,fresh);
    }
    private bool updating;

    public void ObserveAppearance(CaptureClient observer, ObservationEvent entry)
    {
        if (disposed || entry.Data.ValueKind != JsonValueKind.Object) return;
        void Add(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object || pendingDrops.Count >= 8192) return;
            GroundItem? item;
            try { item = value.Deserialize<GroundItem>(SettingsStore.JsonOptions); }
            catch (JsonException) { return; }
            if (item?.Info == null || item.Info.ItemId == 0 || !ulong.TryParse(item.EntityId, out var id) || id == 0) return;
            item.AppearedAt = entry.ObservedAt;
            item.CharacterId = observer.CharacterId;
            item.PositionKnown = item.Info.Size >= 57;
            pendingDrops[(observer.Id, item.EntityId)] = item;
            ObserveDrop(item,true);
        }
        if (entry.Schema == "ItemAppears") Add(entry.Data);
        else if (entry.Data.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            foreach (var item in items.EnumerateArray()) Add(item);
    }
    private bool started;
    private bool disposed;
    private GridLength chestAreaHeight = new(128);
    public Uri Origin { get; }

    public LootView(AirgetlamClient airgetlam, Uri origin, Func<IReadOnlyList<uint>> ignored,
        Func<IReadOnlyList<uint>>? highlighted = null, Func<uint, bool, bool>? changeRule = null)
    {
        this.airgetlam = airgetlam;
        this.ignored = ignored;
        this.highlighted = highlighted ?? (() => []);
        this.changeRule = changeRule;
        Origin = origin;
        InitializeComponent();
        LootItemIcons.Install(ItemsGrid, Origin, row => row is GroundRow item
            ? new CompactItem(item.ItemId.ToString(), item.Name, item.Quantity.ToString(), item.Colors, item.Category, item.IsGone) : null);
        ClientFilter.ItemsSource = new[] { new ClientChoice("", "All characters") };
        ClientFilter.SelectedIndex = 0;
        goneTimer.Tick += (_, _) => Render();
    }

    private readonly ChestPauseAlert chestAlert = new();

    private void ObserveChests()
    {
        var counts = new Dictionary<string, (int Left, ulong Steps)>();
        foreach (var snapshot in snapshots)
        {
            if (snapshot.Error.Length != 0 || snapshot.State is not
                { UnavailableReason: "", ShineseekerChests: { Active: true, Unknown: 0 } chest }) continue;
            counts[snapshot.Client.Id] = (chest.Unopened, chest.OpenSteps);
        }
        if (chestAlert.Update(counts, Environment.TickCount64))
            System.Media.SystemSounds.Exclamation.Play();
        ChestReminder.Visibility = chestAlert.Visible ? Visibility.Visible : Visibility.Collapsed;
        if (chestAlert.Visible)
            ChestReminder.Text = $"Unopened chests remaining across all characters: {counts.Values.Sum(c => c.Left)}";
    }

    private async void ViewLoaded(object sender, RoutedEventArgs e)
    {
        if (started || lifetime.IsCancellationRequested) return;
        started = true;
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                try
                {
                    snapshots = ObservationMonitor.CharacterSnapshots(await airgetlam.LootAsync(Origin, lifetime.Token));
                    ObserveChests();
                    string selected = (ClientFilter.SelectedItem as ClientChoice)?.Id ?? "";
                    updating = true;
                    var choices = new[] { new ClientChoice("", "All characters") }
                        .Concat(snapshots.Select(s => new ClientChoice(s.Client.Id, s.Client.Label))
                            .InCharacterOrder(choice => choice.Label).ThenBy(choice => choice.Id, StringComparer.Ordinal)).ToArray();
                    if (ClientFilter.ItemsSource is not IEnumerable<ClientChoice> previous || !previous.SequenceEqual(choices))
                    {
                        ClientFilter.ItemsSource = choices;
                        ClientFilter.SelectedItem = choices.FirstOrDefault(c => c.Id == selected) ?? choices[0];
                    }
                    updating = false;
                    Render(observed: true);
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidDataException ||
                    ex is OperationCanceledException && !lifetime.IsCancellationRequested)
                {
                    snapshots = [];
                    ObserveChests();
                    pendingDrops.Clear();
                    lastObserved = [];
                    goneRows.Clear();
                    Render();
                    LootStatus.Text = $"Ground loot unavailable: {ex.Message}. Previous items hidden; retrying.";
                    LootStatus.Foreground = Brushes.LightSalmon;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(IsVisible ? 500 : 2000), lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { lifetime.Dispose(); }
    }

    private void FilterChanged(object sender, RoutedEventArgs e) { if (!updating && ItemsGrid != null) Render(); }

    public void Refresh() => Render();

    private void IgnoreClicked(object sender, RoutedEventArgs e) => ChangeRule(sender, false);
    private void HighlightClicked(object sender, RoutedEventArgs e) => ChangeRule(sender, true);
    private void ChangeRule(object sender, bool highlight)
    {
        if (sender is Button { DataContext: GroundRow { IsGone: false } row } && changeRule?.Invoke(row.ItemId, highlight) == true) Render();
    }

    private void Render(bool observed = false)
    {
        string selected = (ClientFilter.SelectedItem as ClientChoice)?.Id ?? "";
        string search = ItemSearch.Text.Trim();
        var ignoredIds = ignored().ToHashSet();
        var highlightedIds = highlighted().ToHashSet();
        List<GroundRow> rows = [];
        List<GroundRow> fleeting = [];
        List<ChestRow> chests = [];
        List<string> warnings = [];
        foreach (var snapshot in snapshots)
        {

            string warning = snapshot.Error.Length > 0 ? snapshot.Error : snapshot.State?.UnavailableReason ?? "Snapshot unavailable.";
            bool selectedClient = selected.Length == 0 || snapshot.Client.Id == selected;
            if (warning.Length > 0)
            {
                if (selectedClient) warnings.Add($"{snapshot.Client.Label}: {warning}");
                continue;
            }
            if (snapshot.State is not { } state) continue;
            if (selectedClient && state.GroundLootTruncated) warnings.Add($"{snapshot.Client.Label}: item limit reached; list incomplete.");
            if (selectedClient && state.ShineseekerChests is { Active: true } chest)
            {
                if (chest.Unknown > 0) warnings.Add($"{snapshot.Client.Label}: {chest.Unknown} chest state(s) unknown.");
                if (chest.Unopened > 0)
                    chests.Add(new(snapshot.Client.Label, chest.Unopened, chest.RarePending,
                        (chest.Unknown > 0 ? $"{chest.Unknown} chest state(s) unknown. " : "") + chest.Reason));
            }
            GroundRow ToRow(GroundItem item)
            {

                string character = !string.IsNullOrEmpty(item.CharacterName) ? item.CharacterName : snapshot.Client.Label;
                string position = item.PositionKnown ? $"{item.Info.Region}: {item.Info.X}, {item.Info.Y}" : "Unknown";
                return new GroundRow(snapshot.Client.Id, character, item.Info.DisplayName, item.Info.Amount,
                    item.Info.ItemId, position, item.EntityId, highlightedIds.Contains(item.Info.ItemId),
                    ignoredIds.Contains(item.Info.ItemId), string.Join(",", item.Info.Colors ?? []), item.Info.Category);
            }
            if(observed && !state.GroundLootTruncated)
            {
                bool fresh=!initialized.Add((snapshot.Client.Id,snapshot.Client.CharacterId));
                foreach(var item in state.GroundLoot)ObserveDrop(item,fresh);
            }
            rows.AddRange(state.GroundLoot.Select(ToRow));
            if (observed && !state.GroundLootTruncated && pendingDrops.Count != 0)
            {
                foreach (var (key, item) in pendingDrops)
                    if (key.Client == snapshot.Client.Id && item.CharacterId == snapshot.Client.CharacterId &&
                        item.AppearedAt <= state.ServerTime)
                        fleeting.Add(ToRow(item));
            }
        }
        var now = DateTimeOffset.UtcNow;
        if (observed)
        {
            var present = rows.Select(row => row.EntityId).ToHashSet(StringComparer.Ordinal);
            var reliable = snapshots.Where(s => s.Error.Length == 0 &&
                s.State is { UnavailableReason.Length: 0, GroundLootTruncated: false })
                .Select(s => s.Client.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var entity in present) goneRows.Remove(entity);
            // Only a snapshot taken after an appearance can confirm that it is gone.
            if (pendingDrops.Count != 0)
            {
                var byClient = snapshots.ToDictionary(s => s.Client.Id);
                foreach (var (key, item) in pendingDrops)
                    if (!reliable.Contains(key.Client) || !byClient.TryGetValue(key.Client, out var current) ||
                        current.Client.CharacterId != item.CharacterId || current.State!.ServerTime >= item.AppearedAt)
                        pendingDrops.Remove(key);
            }
            foreach (var group in lastObserved.Concat(fleeting).GroupBy(row => row.EntityId, StringComparer.Ordinal))
                if (ulong.TryParse(group.Key, out var id) && id != 0 && !present.Contains(group.Key) &&
                    group.All(row => reliable.Contains(row.ClientId)))
                {
                    var since = goneRows.TryGetValue(group.Key, out var prior) ? prior[0].GoneAt : now;
                    goneRows[group.Key] = group.Concat(prior ?? []).DistinctBy(row => row.ClientId)
                        .Select(row => row with { GoneAt = since }).ToArray();
                }
            lastObserved = rows;
        }
        foreach (var key in goneRows.Where(pair => pair.Value[0].GoneAt!.Value + GoneHold + GoneFade <= now)
            .Select(pair => pair.Key).ToArray())
            goneRows.Remove(key);
        goneTimer.Stop();
        if (goneRows.Count > 0)
        {
            var next = goneRows.Values.Min(group => group[0].GoneAt!.Value) + GoneHold + GoneFade - now;
            goneTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, next.TotalMilliseconds));
            goneTimer.Start();
        }

        bool Matches(GroundRow row) => !ignoredIds.Contains(row.ItemId) &&
            (selected.Length == 0 || row.ClientId == selected) &&
            (search.Length == 0 || row.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                row.ItemId.ToString().Contains(search, StringComparison.OrdinalIgnoreCase));
        var condensed = GroundRow.Condense(rows.Where(Matches));
        var displayed = condensed.ToList();
        var removed = GroundRow.Condense(goneRows.Values.SelectMany(group => group).Where(Matches))
            .ToDictionary(row => row.EntityId, StringComparer.Ordinal);
        if (ItemsGrid.ItemsSource is IReadOnlyList<GroundRow> oldDisplay)
            for (int i = 0; i < oldDisplay.Count; i++)
                if (removed.Remove(oldDisplay[i].EntityId, out var row))
                    displayed.Insert(Math.Min(i, displayed.Count), row);
        displayed.AddRange(removed.Values);
        var orderedChests = chests.InCharacterOrder(row => row.Character).ToArray();
        if (ChestsList.ItemsSource is not IReadOnlyList<ChestRow> previousChests || !previousChests.SequenceEqual(orderedChests))
            ChestsList.ItemsSource = orderedChests;
        if (chests.Count > 0 && ChestPanel.Visibility != Visibility.Visible)
        {
            ChestAreaRow.Height = chestAreaHeight;
            ChestPanel.Visibility = ChestSplitter.Visibility = Visibility.Visible;
        }
        else if (chests.Count == 0 && ChestPanel.Visibility == Visibility.Visible)
        {
            chestAreaHeight = ChestAreaRow.Height;
            ChestAreaRow.Height = new GridLength(0);
            ChestPanel.Visibility = ChestSplitter.Visibility = Visibility.Collapsed;
        }
        if (ItemsGrid.ItemsSource is not IReadOnlyList<GroundRow> previous || !previous.SequenceEqual(displayed))
            ItemsGrid.ItemsSource = displayed;
        LootStatus.Text = snapshots.Count == 0 ? "No capture clients detected. Start capture in Airgetlam."
            : $"{condensed.Count} items / {snapshots.Count} clients / Updated {DateTime.Now:MM/dd/yy h:mm:ss tt}";
        if (warnings.Count > 0) LootStatus.Text += "\n" + string.Join("\n", warnings);
        LootStatus.Foreground = warnings.Count > 0 ? Brushes.LightSalmon : Brushes.LightGreen;
    }

    private void AnimateGroundRow(object sender, DataGridRowEventArgs e)
    {
        var row = e.Row;
        row.BeginAnimation(OpacityProperty, null);
        row.Opacity = 1;
        if (row.Item is not GroundRow { GoneAt: { } goneAt }) return;
        var elapsed = DateTimeOffset.UtcNow - goneAt;
        var delay = GoneHold - elapsed;
        var remaining = GoneHold + GoneFade - elapsed;
        row.Opacity = Math.Clamp(remaining / GoneFade, 0, 1);
        if (remaining <= TimeSpan.Zero) return;
        row.BeginAnimation(OpacityProperty, new DoubleAnimation(0, new Duration(delay > TimeSpan.Zero ? GoneFade : remaining))
        {
            BeginTime = delay > TimeSpan.Zero ? delay : TimeSpan.Zero
        });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        goneTimer.Stop();
        lifetime.Cancel();
        if (!started) lifetime.Dispose();
    }

}
