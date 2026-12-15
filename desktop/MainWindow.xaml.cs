using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Companion;

namespace Looted;

public partial class MainWindow : Window
{
    private readonly string? managedAddress = Environment.GetEnvironmentVariable("NUADHA_AIRGETLAM_URL");
    private readonly SettingsStore store;
    private readonly Settings settings;
    private readonly AirgetlamClient airgetlam;
    private readonly CancellationTokenSource lifetime = new();
    private ReforgeCatalog? catalog;
    private LootView? lootView;
    private ItemView? gearView;
    private Window? recentWindow;
    private ItemView? recentView;
    private Window? orbUsesWindow;
    private ItemsControl? orbUsesList;
    private TextBlock? orbUsesStatus;
    private readonly WindowSizeStore windowSizeStore;
    private readonly TrayController tray;
    private GridLength reforgePanelHeight = new(3, GridUnitType.Star);
    private GridLength orbPanelHeight = GridLength.Auto;
    private ObservationMonitor? monitor;
    private Uri? monitorOrigin;
    private bool ready, dirty, windowSizeAvailable = true;

    public MainWindow(SettingsStore store, Settings settings, AirgetlamClient? airgetlam = null)
    {
        this.store = store;
        this.settings = settings;
        this.airgetlam = airgetlam ?? new AirgetlamClient();
        windowSizeStore = new WindowSizeStore(store.Path);
        InitializeComponent();
        OrbSection.Expanded += (_, _) => OrbSectionRow.Height = orbPanelHeight;
        OrbSection.Collapsed += (_, _) =>
        {
            orbPanelHeight = OrbSectionRow.Height;
            OrbSectionRow.Height = GridLength.Auto;
        };
        ReforgeSection.Expanded += (_, _) =>
        {
            ReforgeSectionRow.MinHeight = 180;
            ReforgeSectionRow.Height = reforgePanelHeight;
        };
        ReforgeSection.Collapsed += (_, _) =>
        {
            reforgePanelHeight = ReforgeSectionRow.Height;
            ReforgeSectionRow.MinHeight = 0;
            ReforgeSectionRow.Height = GridLength.Auto;
        };
        try
        {
            if (windowSizeStore.Load() is { } size)
            {
                Width = size.Width;
                Height = size.Height;
                if (size.Left is double left && size.Top is double top &&
                    left + Width > SystemParameters.VirtualScreenLeft + 50 &&
                    left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 50 &&
                    top >= SystemParameters.VirtualScreenTop &&
                    top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = left;
                    Top = top;
                }
                if (size.Maximized) WindowState = WindowState.Maximized;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            windowSizeAvailable = false;
            MessageBox.Show(this, $"Could not load window size; it will not be overwritten.\n\n{ex.Message}",
                "Window size error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        tray = new TrayController(this, "Looted");
        ServiceUrl.Text = managedAddress ?? settings.AirgetlamUrl;
        if (managedAddress != null)
        {
            ServiceUrl.IsReadOnly = true;
            ServiceUrl.ToolTip = "Airgetlam source selected in Nuadha";
            DiscoverButton.Visibility = Visibility.Collapsed;
        }
        Masterwork.IsChecked = settings.Highlights.Masterwork;
        Figures.IsChecked = settings.Highlights.Figures;
        IgnoredIds.Text = string.Join(", ", settings.IgnoredItemIds);
        HighlightedIds.Text = string.Join(", ", settings.HighlightedItemIds);
        SlotTabs.ItemsSource = settings.Slots;
        SlotTabs.SelectedIndex = 0;
        ready = true;
    }

    internal void RestoreFromTray() => tray.Restore();

    private void ResizeOrbs(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        double available = OrbSectionRow.ActualHeight + ReforgeSectionRow.ActualHeight;
        if (ReforgeSection.IsExpanded) available -= ReforgeSectionRow.MinHeight;
        available += Math.Max(0, ActualHeight - 480) * .25;
        OrbSectionRow.Height = new GridLength(Math.Clamp(OrbSectionRow.ActualHeight + e.VerticalChange,
            40, Math.Max(40, Math.Min(available, ActualHeight * .4))));
    }

    private void MarkDirty()
    {
        if (!ready) return;
        dirty = true;
        Title = "Looted *";
        SaveStatus.Text = "Unsaved changes.";
        SaveStatus.Foreground = Brushes.Khaki;
        gearView?.Refresh();
        recentView?.Refresh();
    }

    private void SettingsChanged(object sender, RoutedEventArgs e) => MarkDirty();
    private async void WindowLoaded(object sender, RoutedEventArgs e) => await ConnectAsync(true);
    private async void ConnectClicked(object sender, RoutedEventArgs e) => await ConnectAsync(false);

    private async Task ConnectAsync(bool discoverLoopback)
    {
        ConnectButton.IsEnabled = DiscoverButton.IsEnabled = false;
        try
        {
            var origin = SettingsStore.ValidateOrigin(ServiceUrl.Text);
            ConnectionStatus.Text = $"Connecting to {origin}...";
            try
            {
                catalog = await airgetlam.CatalogAsync(origin, lifetime.Token);
            }
            catch (Exception ex) when (managedAddress == null && discoverLoopback && origin.IsLoopback &&
                (ex is HttpRequestException || ex is OperationCanceledException && !lifetime.IsCancellationRequested))
            {
                Companion.CompanionErrorTrace.Report("local-connect", ex, origin.GetLeftPart(UriPartial.Authority));
                ConnectionStatus.Text = $"Saved local service unavailable ({ex.Message}). Searching LAN...";
                if (!await DiscoverOriginAsync()) return;
                origin = SettingsStore.ValidateOrigin(ServiceUrl.Text);
                catalog = await airgetlam.CatalogAsync(origin, lifetime.Token);
            }
            ConnectionStatus.Text = $"Airgetlam connected: {origin} / {catalog.Effects.Count} reforges";
            ConnectionStatus.Foreground = Brushes.LightGreen;
            RenderLists();
            if (monitorOrigin != origin)
            {
                await ClearObservationsAsync();
                if (lifetime.IsCancellationRequested) return;
                monitor = new ObservationMonitor(airgetlam, origin);
                monitorOrigin = origin;
                monitor.Changed += RefreshOrbs;
                monitor.Start();
                gearView = new ItemView(monitor, settings, () => catalog, ChangeItemRule, true);
                lootView = new LootView(airgetlam, origin, () => settings.IgnoredItemIds,
                    () => settings.HighlightedItemIds, ChangeItemRule);
                GearHost.Content = gearView;
                LootHost.Content = lootView;
            }
            else gearView?.Refresh();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidDataException or OperationCanceledException or NetworkInformationException)
        {
            Companion.CompanionErrorTrace.Report("connect", ex);
            catalog = null;
            EffectsGrid.ItemsSource = null;
            await ClearObservationsAsync();
            ConnectionStatus.Text = $"Airgetlam unavailable: {ex.Message}";
            ConnectionStatus.Foreground = Brushes.LightSalmon;
        }

        finally
        {
            ConnectButton.IsEnabled = DiscoverButton.IsEnabled = true;
        }
    }

    private async Task ClearObservationsAsync()
    {
        if (monitor != null) monitor.Changed -= RefreshOrbs;
        OrbsGrid.ItemsSource = null;
        recentWindow?.Close();
        orbUsesWindow?.Close();
        gearView?.Dispose();
        lootView?.Dispose();
        gearView = null;
        lootView = null;
        GearHost.Content = new TextBlock { Text = "Connect to Airgetlam to see new gear.", Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
        LootHost.Content = new TextBlock { Text = "Connect to Airgetlam to see ground loot.", Margin = new Thickness(8), TextWrapping = TextWrapping.Wrap };
        var oldMonitor = monitor;
        monitor = null;
        monitorOrigin = null;
        if (oldMonitor != null) await oldMonitor.StopAsync();
    }

    private void RefreshOrbs()
    {
        var rows = monitor?.Items.OrbRows(monitor.Ground.Select(snapshot => snapshot.Client.Id).ToHashSet());
        if (rows == null || OrbsGrid.ItemsSource is not IReadOnlyList<OrbRow> previous || !previous.SequenceEqual(rows))
            OrbsGrid.ItemsSource = rows;
        if (orbUsesList != null) orbUsesList.ItemsSource = monitor?.Items.OrbUseRows();
        if (orbUsesStatus != null) orbUsesStatus.Text = monitor?.OrbUsageStatus ?? "";
    }

    private void OpenOrbUses(object sender, RoutedEventArgs e)
    {
        if (monitor == null)
        {
            MessageBox.Show(this, "Connect to Airgetlam first.", "Observations unavailable");
            return;
        }
        if (orbUsesWindow == null)
        {
            var template = (DataTemplate)FindResource("OrbUseRowTemplate");
            orbUsesList = new ItemsControl { ItemTemplate = template };
            var content = new DockPanel { Margin = new Thickness(14) };
            var note = new TextBlock
            {
                Text = "Observed lifetime orb use\n+ excludes unverified entries; earlier unrecorded uses are not included.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
            };
            DockPanel.SetDock(note, Dock.Top);
            content.Children.Add(note);
            orbUsesStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSalmon };
            DockPanel.SetDock(orbUsesStatus, Dock.Top);
            content.Children.Add(orbUsesStatus);
            content.Children.Add(new ScrollViewer { Content = orbUsesList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            orbUsesWindow = new Window
            {
                Title = "Looted - Orb use", Owner = this, Content = content,
                Width = 340, Height = 480, MinWidth = 250, MinHeight = 200,
                Style = (Style)FindResource(typeof(Window))
            };
            orbUsesWindow.Closed += (_, _) => { orbUsesWindow = null; orbUsesList = null; orbUsesStatus = null; };
            RefreshOrbs();
            orbUsesWindow.Show();
        }
        orbUsesWindow.Activate();
    }

    private async Task<bool> DiscoverOriginAsync()
    {
        var result = await AirgetlamClient.DiscoverAsync(lifetime.Token);
        if (result.Addresses.Count != 1)
        {
            ConnectionStatus.Text = result.Addresses.Count == 0 ? "No Airgetlam service found. Enter the VM's Airgetlam URL."
                : "Multiple Airgetlam services found. Enter one URL: " + string.Join(", ", result.Addresses);
            if (result.Errors.Count > 0) ConnectionStatus.Text += "\n" + string.Join("\n", result.Errors);
            ConnectionStatus.Foreground = Brushes.LightSalmon;
            return false;
        }
        ServiceUrl.Text = result.Addresses[0].GetLeftPart(UriPartial.Authority);
        if (result.Errors.Count > 0)
            MessageBox.Show(this, string.Join("\n", result.Errors), "Discovery warnings", MessageBoxButton.OK, MessageBoxImage.Warning);
        return true;
    }

    private async void DiscoverClicked(object sender, RoutedEventArgs e)
    {
        ConnectButton.IsEnabled = DiscoverButton.IsEnabled = false;
        try
        {
            ConnectionStatus.Text = "Searching for Airgetlam on the LAN...";
            if (await DiscoverOriginAsync()) await ConnectAsync(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (NetworkInformationException ex)
        {
            ConnectionStatus.Text = $"LAN discovery failed: {ex.Message}";
            ConnectionStatus.Foreground = Brushes.LightSalmon;
        }
        finally { ConnectButton.IsEnabled = DiscoverButton.IsEnabled = true; }
    }

    private void SlotChanged(object sender, SelectionChangedEventArgs e) { if (ready) RenderLists(); }
    private void ListChanged(object sender, SelectionChangedEventArgs e) { if (ready) RenderEffects(); }
    private void SearchChanged(object sender, TextChangedEventArgs e) { if (ready) RenderEffects(); }

    private void RenderLists()
    {
        string? selected = (ListTabs.SelectedItem as ReforgeList)?.Id;
        var lists = catalog != null && SlotTabs.SelectedItem is string slot ? Reforges.Lists(catalog, slot) : [];
        ListTabs.ItemsSource = lists;
        ListTabs.SelectedItem = lists.FirstOrDefault(l => l.Id == selected) ?? lists.FirstOrDefault();
        RenderEffects();
    }

    private void RenderEffects()
    {
        if (SlotTabs.SelectedItem is not string slot || ListTabs.SelectedItem is not ReforgeList list)
        {
            EffectsGrid.ItemsSource = null;
            return;
        }
        string query = Search.Text.Trim();
        var effects = list.Effects.Where(e => query.Length == 0 ||
            e.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || e.Code.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        EffectsGrid.ToolTip = $"{slot} / {list.Label} / {effects.Length} of {list.Effects.Count} reforges";
        EffectsGrid.ItemsSource = effects.Select(effect =>
        {
            Preference preference = settings.Preferences.GetValueOrDefault(slot)?.GetValueOrDefault(list.Id)?.GetValueOrDefault(effect.Id) ?? new();
            return new EffectRow(effect, preference, updated =>
            {
                if (!settings.Preferences.TryGetValue(slot, out var lists)) settings.Preferences[slot] = lists = [];
                if (!lists.TryGetValue(list.Id, out var entries)) lists[list.Id] = entries = [];
                entries[effect.Id] = updated;
                MarkDirty();
            });
        }).ToArray();
    }

    private void AddSlot(object sender, RoutedEventArgs e)
    {
        var input = new TextBox { Margin = new Thickness(12), MinWidth = 250 };
        var ok = new Button { Content = "Add slot", IsDefault = true, Margin = new Thickness(12) };
        var panel = new StackPanel();
        panel.Children.Add(input);
        panel.Children.Add(ok);
        var dialog = new Window { Title = "Equipment slot name", Owner = this, Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => input.Focus();
        if (dialog.ShowDialog() != true) return;
        string name = input.Text.Trim();
        if (name.Length is < 1 or > 64 || settings.Slots.Count >= 64 || settings.Slots.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "Use a unique name of 1-64 characters, with at most 64 slots.", "Invalid slot");
            return;
        }
        settings.Slots.Add(name);
        SlotTabs.Items.Refresh();
        SlotTabs.SelectedItem = name;
        MarkDirty();
    }

    private bool Save()
    {
        try
        {
            var ids = ReadIds(IgnoredIds.Text);
            var highlighted = ReadIds(HighlightedIds.Text);
            if (managedAddress == null) settings.AirgetlamUrl = ServiceUrl.Text.Trim();
            settings.Highlights.Masterwork = Masterwork.IsChecked == true;
            settings.Highlights.Figures = Figures.IsChecked == true;
            settings.IgnoredItemIds = ids;
            settings.HighlightedItemIds = highlighted;
            store.Save(settings);
            dirty = false;
            Title = "Looted";
            SaveStatus.Text = "Preferences saved.";
            SaveStatus.Foreground = Brushes.LightGreen;
            gearView?.Refresh();
            recentView?.Refresh();
            lootView?.Refresh();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            SaveStatus.Text = $"Could not save: {ex.Message}";
            SaveStatus.Foreground = Brushes.LightSalmon;
            return false;
        }
    }

    private void SaveClicked(object sender, RoutedEventArgs e) => Save();

    private static List<uint> ReadIds(string text) => text.Split([',', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
        .Select(s => uint.TryParse(s, out uint id) && id > 0 ? id : throw new InvalidDataException($"Invalid item ID: {s}")).ToList();

    private bool ChangeItemRule(uint id, bool highlight)
    {
        try
        {
            var target = highlight ? HighlightedIds : IgnoredIds;
            var ids = ReadIds(target.Text);
            if (!ids.Remove(id)) ids.Add(id);
            target.Text = string.Join(", ", ids.Order());
            if (Save()) return true;
            MessageBox.Show(this, SaveStatus.Text, "Could not save item rule", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (InvalidDataException ex) { MessageBox.Show(this, ex.Message, "Invalid item IDs"); }
        return false;
    }

    private void OpenRecent(object sender, RoutedEventArgs e)
    {
        if (monitor == null)
        {
            MessageBox.Show(this, "Connect to Airgetlam first.", "Observations unavailable");
            return;
        }
        if (recentWindow == null)
        {
            recentView = new ItemView(monitor, settings, () => catalog, ChangeItemRule, false);
            recentWindow = new Window { Title = "Looted - Recently seen items", Owner = this, Content = recentView,
                Width = 1360, Height = 620, MinWidth = 850, MinHeight = 380,
                Style = (Style)FindResource(typeof(Window)) };
            recentWindow.Closed += (_, _) => { recentView?.Dispose(); recentView = null; recentWindow = null; };
            recentWindow.Show();
        }
        recentWindow.Activate();
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (dirty)
        {
            var result = MessageBox.Show(this, "Save your preference changes before closing?", "Looted",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            e.Cancel = result == MessageBoxResult.Cancel || result == MessageBoxResult.Yes && !Save();
        }
        if (e.Cancel || !windowSizeAvailable) return;
        try
        {
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
            if (!bounds.IsEmpty && double.IsFinite(bounds.Left) && double.IsFinite(bounds.Top))
                windowSizeStore.Save(new WindowSize(bounds.Width, bounds.Height, bounds.Left, bounds.Top,
                    tray.RestoreState == WindowState.Maximized));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(this, $"Could not save window size: {ex.Message}", "Window size error",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void WindowClosed(object? sender, EventArgs e)
    {
        lifetime.Cancel();
        gearView?.Dispose();
        lootView?.Dispose();
        if (monitor != null) await monitor.StopAsync();
        lifetime.Dispose();
        airgetlam.Dispose();
    }
}
