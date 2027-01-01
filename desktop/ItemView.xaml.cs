using Companion;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Looted;

public sealed record ItemDisplayRow(string CharacterId, string Character, string Name, uint ItemId, string Profile,
    double? Score, string Lines, string Source, DateTimeOffset SeenAt, bool IsHighlighted, bool IsIgnored,
    ushort Quantity = 0, string Colors = "", string Category = "", ulong? CheckValue = null, bool IsDiscard = false, string EntityId = "")
{
    public string IgnoreAction => IsIgnored ? "Unignore" : "Ignore";
}

public partial class ItemView : UserControl, IDisposable
{
    private readonly ObservationMonitor monitor;
    private readonly Settings settings;
    private readonly Func<ReforgeCatalog?> catalog;
    private readonly Func<uint, bool, bool> changeRule;
    private readonly Func<bool>? saveGearRules;
    private readonly bool gear;
    private bool updating;

    public ItemView(ObservationMonitor monitor, Settings settings, Func<ReforgeCatalog?> catalog,
        Func<uint, bool, bool> changeRule, bool gear, Func<bool>? saveGearRules = null)
    {
        this.monitor = monitor;
        this.settings = settings;
        this.catalog = catalog;
        this.changeRule = changeRule;
        this.gear = gear;
        this.saveGearRules = saveGearRules;
        InitializeComponent();
        LootItemIcons.Install(ItemsGrid, monitor.Origin, row => row is ItemDisplayRow item
            ? new CompactItem(item.ItemId.ToString(), item.Name, item.Quantity.ToString(), item.Colors, item.Category, CheckValue: item.CheckValue) : null);
        ShowIgnored.Visibility = gear ? Visibility.Visible : Visibility.Collapsed;
        Heading.Text = gear ? "New gear" : "Recently seen items";
        ScoreColumn.Visibility = ProfileColumn.Visibility = LinesColumn.Visibility = gear ? Visibility.Visible : Visibility.Collapsed;
        SourceColumn.Visibility = gear ? Visibility.Collapsed : Visibility.Visible;
        Footnote.ToolTip = gear
            ? "Ground pickups and unlocked dungeon gear with positive scores, plus highlighted gear (including enabled Masterwork highlights) regardless of score. Red marks older gear superseded on tracked reforges. Review before discarding. Gold inheritance targets remain visible when locked. Spirit weapons count as kept/locked and stay hidden. Armor/accessory comparisons cross subtypes within the same slot; weapons/offhands stay category-specific. Unlocked non-spirit dungeon gear does not count as kept comparison gear. Only individually ignored pieces are hidden by Ignore; ordinary recommendations require a complete inventory baseline. Preference edits re-filter immediately."
            : "Item types seen on the ground or in private inventory observations while Looted runs. Ignore applies to the item type across all characters. Ignore/unignore saves immediately.";
        Footnote.Text = gear
            ? "Red: review for discard. Gold: highlighted or useful for inheritance. Ignore hides only this piece."
            : "Observed item types. Ignore/unignore saves immediately.";
        monitor.Changed += Schedule;
        IsVisibleChanged += (_, _) => Schedule();
        Refresh();
    }

    private bool pending, disposed;
    private long displayed = -1;
    private long Revision => gear ? monitor.GearRevision + monitor.Items.GearRevision : monitor.Items.RecentRevision;

    private void Schedule()
    {
        if (disposed || pending || !IsVisible || displayed == Revision) return;
        pending = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            pending = false;
            if (!disposed && IsVisible && displayed != Revision) Refresh();
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    public void Refresh()
    {
        if (updating) return;
        displayed = Revision;
        List<string> errors = [];
        IReadOnlyList<ItemDisplayRow> rows;
        if (gear && catalog() is { } current)
            rows = monitor.Items.Evaluate(settings, current, out errors).Select(r =>
                new ItemDisplayRow(r.CharacterId, r.Character, r.Name, r.ItemId, r.Profile, r.Score, r.Lines,
                    "Inventory", r.AcquiredAt.ToLocalTime(), r.IsHighlighted, settings.IgnoredGearEntities.Contains(r.EntityId),
                    r.Quantity, r.Colors, r.Category, IsDiscard: r.IsDiscard, EntityId: r.EntityId)).ToArray();
        else if (gear)
        {
            rows = [];
            errors.Add("Reforge catalog unavailable; scores are not being guessed.");
        }
        else
            rows = monitor.Items.Recent.OrderByDescending(r => r.LastSeen).Select(r =>
                new ItemDisplayRow(r.Character, r.Character, r.Name, r.ItemId, "", null, "", r.Source,
                    r.LastSeen.ToLocalTime(), settings.HighlightedItemIds.Contains(r.ItemId), settings.IgnoredItemIds.Contains(r.ItemId),
                    r.Quantity, r.Colors, r.Category, r.CheckValue)).ToArray();
        string selected = (CharacterFilter.SelectedItem as ClientChoice)?.Id ?? "";
        var choices = new[] { new ClientChoice("", "All characters") }
            .Concat(rows.Select(r => new ClientChoice(r.CharacterId, r.Character)).Distinct()
                .InCharacterOrder(choice => choice.Label).ThenBy(choice => choice.Id, StringComparer.Ordinal)).ToArray();
        updating = true;
        if (CharacterFilter.ItemsSource is not IEnumerable<ClientChoice> previous || !previous.SequenceEqual(choices))
        {
            CharacterFilter.ItemsSource = choices;
            CharacterFilter.SelectedItem = choices.FirstOrDefault(c => c.Id == selected) ?? choices[0];
            selected = (CharacterFilter.SelectedItem as ClientChoice)?.Id ?? "";
        }
        updating = false;
        string search = ItemSearch.Text.Trim();
        var filtered = rows.Where(r => (!gear || !r.IsIgnored || ShowIgnored.IsChecked == true) && (selected.Length == 0 || r.CharacterId == selected) &&
            (search.Length == 0 || r.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || r.ItemId.ToString().Contains(search))).ToArray();
        if (ItemsGrid.ItemsSource is not IReadOnlyList<ItemDisplayRow> old || !old.SequenceEqual(filtered))
            ItemsGrid.ItemsSource = filtered;
        StatusText.Text = $"{filtered.Length} items / {monitor.Summary}" + (errors.Count == 0 ? "" : "\n" + string.Join("\n", errors.Distinct()));
        StatusText.ToolTip = StatusText.Text;
        StatusText.Foreground = errors.Count == 0 && !monitor.HasWarnings ? Brushes.LightGreen : Brushes.LightSalmon;
    }

    private void FilterChanged(object sender, RoutedEventArgs e) { if (ItemsGrid != null) Refresh(); }
    private void IgnoreClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ItemDisplayRow row }) return;
        if (!gear)
        {
            if (changeRule(row.ItemId, false)) Refresh();
            return;
        }
        if (string.IsNullOrEmpty(row.EntityId) || saveGearRules is null) return;
        var ignored = settings.IgnoredGearEntities;
        bool added = ignored.Add(row.EntityId);
        if (!added) ignored.Remove(row.EntityId);
        if (!saveGearRules())
        {
            if (added) ignored.Remove(row.EntityId);
            else ignored.Add(row.EntityId);
        }
        Refresh();
    }
    public void Dispose()
    {
        disposed = true;
        monitor.Changed -= Schedule;
    }
}
