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
    private TextBlock? orbSummary;
    private TextBlock? orbUsesStatus;
    private readonly WindowSizeStore windowSizeStore;
    private readonly TrayController tray;
    private GridLength reforgePanelHeight = new(3, GridUnitType.Star);
    private GridLength orbPanelHeight = GridLength.Auto;
    private ObservationMonitor? monitor;
    private Uri? monitorOrigin;
    private bool ready, dirty, windowSizeAvailable = true;

    private readonly System.Windows.Threading.DispatcherTimer autoSave = new() { Interval = TimeSpan.FromMilliseconds(750) };

    public MainWindow(SettingsStore store, Settings settings, AirgetlamClient? airgetlam = null)
    {
        this.store = store;
        this.settings = settings;
        Closed+=(_,_)=>dropSounds.Dispose();
        this.airgetlam = airgetlam ?? new AirgetlamClient();
        windowSizeStore = new WindowSizeStore(store.Path);
        InitializeComponent();
        AlwaysOnTop.SetBinding(CheckBox.IsCheckedProperty, new System.Windows.Data.Binding(nameof(Topmost))
        {
            Source = this, Mode = System.Windows.Data.BindingMode.TwoWay
        });
        AppVersionLabel.Text = $"  ver. {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}";
        MinimizeButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaximizeButton.Click += (_, _) => WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal : WindowState.Maximized;
        CloseButton.Click += (_, _) => Close();
        StateChanged += (_, _) =>
        {
            var full = WindowState == WindowState.Maximized;
            MaximizeButton.Content = full ? "\uE923" : "\uE922";
            var action = full ? "Restore" : "Maximize";
            MaximizeButton.ToolTip = action;
            System.Windows.Automation.AutomationProperties.SetName(MaximizeButton, action);
            BorderThickness = new Thickness(full ? SystemParameters.WindowResizeBorderThickness.Left + 4 : 0);
        };
        autoSave.Tick += (_, _) => Save();
        OrbSection.Expanded += (_, _) => { OrbSectionRow.Height = orbPanelHeight; ScheduleOrbs(); };
        IsVisibleChanged += (_, _) => ScheduleOrbs();
        OrbSection.Collapsed += (_, _) =>
        {
            orbPanelHeight = OrbSectionRow.Height;
            OrbSectionRow.Height = GridLength.Auto;
        };
        ItemSection.Expanded += (_, _) => ReforgeSection.IsExpanded = false;
        ReforgeSection.Expanded += (_, _) =>
        {
            ItemSection.IsExpanded = false;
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

    private void ToggleConnection(object sender, RoutedEventArgs e) => SettingsMenu.IsOpen = !SettingsMenu.IsOpen;

    private void SettingsOpened(object sender, EventArgs e)
    {
        // Outside clicks dismiss the popup. Avoid reopening it on the same gear click.
        ConnectionGear.IsHitTestVisible = false;
        AlwaysOnTop.Focus();
    }

    private void SettingsClosed(object sender, EventArgs e)
    {
        ConnectionGear.IsHitTestVisible = true;
    }

    private void SettingsKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        SettingsMenu.IsOpen = false;
        ConnectionGear.Focus();
    }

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
        autoSave.Stop();
        autoSave.Start();
        SaveStatus.Text = "Saving changes...";
        SaveStatus.Foreground = Brushes.Khaki;
        gearView?.Refresh();
        recentView?.Refresh();
    }

    private CancellationTokenSource? ruleLookup;
    private readonly Dictionary<(Uri, uint), string> ruleNames = new();

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        MarkDirty();
        if (ready && (sender == IgnoredIds || sender == HighlightedIds)) RefreshRuleNames();
    }

    private async void RefreshRuleNames()
    {
        ruleLookup?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        ruleLookup = request;
        var origin = monitorOrigin;
        static uint[] Parse(string text) => text.Split([',', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => uint.TryParse(s, out var id) ? id : 0u).Where(id => id != 0).Distinct().ToArray();
        var ignored = Parse(IgnoredIds.Text);
        var highlighted = Parse(HighlightedIds.Text);
        RuleChip Label(uint id) => new(id, origin != null && ruleNames.TryGetValue((origin, id), out var name)
            ? $"{name} ({id})" : $"Unknown item ({id})");
        void Render()
        {
            IgnoredNames.ItemsSource = ignored.Select(Label).ToArray();
            HighlightedNames.ItemsSource = highlighted.Select(Label).ToArray();
        }
        try
        {
            Render();
            if (origin == null) return;
            await Task.Delay(300, request.Token);
            foreach (var group in ignored.Union(highlighted).Where(id => !ruleNames.ContainsKey((origin, id))).Chunk(6))
            {
                await Task.WhenAll(group.Select(async id =>
                {
                    try
                    {
                        var name = await airgetlam.ItemNameAsync(origin, id, request.Token);
                        if (!string.IsNullOrWhiteSpace(name)) ruleNames[(origin, id)] = name;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidDataException or OperationCanceledException) { }
                }));
                request.Token.ThrowIfCancellationRequested();
                Render();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (ruleLookup == request) ruleLookup = null; }
    }
    private async void WindowLoaded(object sender, RoutedEventArgs e) => await ConnectAsync(true);
    private async void ConnectClicked(object sender, RoutedEventArgs e) => await ConnectAsync(false);

    private async Task ConnectAsync(bool discoverLoopback)
    {
        ConnectButton.IsEnabled = DiscoverButton.IsEnabled = false;
        try
        {
            var origin = SettingsStore.ValidateOrigin(ServiceUrl.Text);
            ConnectionStatus.Foreground = Brushes.Gold;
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
                lastOrbChange = -1;
                monitor.Changed += ScheduleOrbs;
                gearView = new ItemView(monitor, settings, () => catalog, ChangeItemRule, true, Save);
                lootView = new LootView(monitor, () => settings.IgnoredItemIds,
                    () => settings.HighlightedItemIds, ChangeItemRule);
                GearHost.Content = gearView;
                lootView.DropObserved += DropSeen;
                dropSounds.Error=text=>{SaveStatus.Text=text; SaveStatus.Foreground=Brushes.LightSalmon;};
                monitor.GroundAppeared += lootView.ObserveAppearance;
                LootHost.Content = lootView;
                monitor.Start();
            }
            else gearView?.Refresh();
            RefreshRuleNames();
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
        if (monitor != null) monitor.Changed -= ScheduleOrbs;
        OrbsGrid.ItemsSource = null;
        recentWindow?.Close();
        orbUsesWindow?.Close();
        gearView?.Dispose();
        if (monitor != null && lootView != null) monitor.GroundAppeared -= lootView.ObserveAppearance;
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

    private IReadOnlyList<OrbUseRow> SortOrbUses(IReadOnlyList<OrbUseRow> rows)
    {
        if (settings.OrbOrder is not { Count: > 0 }) return rows;
        var ranks = new Dictionary<string, int>();
        foreach (var id in settings.OrbOrder)
            if (!string.IsNullOrEmpty(id)) ranks.TryAdd(id, ranks.Count);
        return rows.OrderBy(r => ranks.GetValueOrDefault(r.CharacterId, int.MaxValue)).ToArray();
    }

    private void MoveOrb(string source, string target)
    {
        if (orbUsesList == null || source == target) return;
        var ids = orbUsesList.Items.Cast<OrbUseRow>().Select(r => r.CharacterId).ToList();
        int index = ids.IndexOf(target);
        if (index < 0 || !ids.Remove(source)) return;
        ids.Insert(index, source);
        // Retain the positions of remembered characters absent from this source.
        var pending = new Queue<string>(ids);
        var visible = ids.ToHashSet();
        var order = (settings.OrbOrder ?? []).Where(id => !string.IsNullOrEmpty(id)).Distinct()
            .Select(id => visible.Contains(id) ? pending.Dequeue() : id).ToList();
        order.AddRange(pending);
        settings.OrbOrder = order;
        RefreshOrbs();
        MarkDirty();
    }

    private void EnableOrbDrag(ItemsControl list)
    {
        string? source = null;
        Point start = default;
        FrameworkElement? marked = null;
        void Clear()
        {
            marked?.ClearValue(Control.OpacityProperty);
            marked = null;
            source = null;
        }
        FrameworkElement? Row(Point point) => list.InputHitTest(point) is DependencyObject hit
            ? ItemsControl.ContainerFromElement(list, hit) as FrameworkElement : null;
        // Drag only after the pointer moves beyond the system threshold.

        list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            start = e.GetPosition(list);
            if (Row(start)?.DataContext is OrbUseRow row && list.CaptureMouse())
                source = row.CharacterId;
        };
        list.LostMouseCapture += (_, _) => Clear();
        list.PreviewMouseMove += (_, e) =>
        {
            if (source == null) return;
            var point = e.GetPosition(list);
            if (Math.Abs(point.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            marked?.ClearValue(Control.OpacityProperty);
            marked = Row(point);
            if (marked != null) marked.Opacity = 0.55;
        };
        list.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (source == null) return;
            var id = source;
            var target = marked == null ? null : Row(e.GetPosition(list))?.DataContext as OrbUseRow;
            list.ReleaseMouseCapture();
            if (target != null) MoveOrb(id, target.CharacterId);
        };
    }

    private long lastOrbChange = -1;
    private bool orbPending;
    private void ScheduleOrbs()
    {
        if (monitor == null || orbPending || (!IsVisible || !OrbSection.IsExpanded) && orbUsesWindow == null ||
            lastOrbChange == monitor.OrbRevision + monitor.Items.OrbRevision) return;
        orbPending = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            orbPending = false;
            if (monitor == null || (!IsVisible || !OrbSection.IsExpanded) && orbUsesWindow == null) return;
            lastOrbChange = monitor.OrbRevision + monitor.Items.OrbRevision;
            RefreshOrbs();
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void RefreshOrbs()
    {
        var rows = monitor?.Items.OrbRows(monitor.Ground.Select(snapshot => snapshot.Client.Id).ToHashSet());
        var uses = monitor == null ? null : SortOrbUses(monitor.Items.OrbUseRows());
        if (rows != null && uses != null)
        {
            var ranks = uses.Select((r, index) => (r.CharacterId, index)).ToDictionary(x => x.CharacterId, x => x.index);
            rows = rows.OrderBy(r => ranks.GetValueOrDefault(r.CharacterId, int.MaxValue)).ToArray();
        }
        if (rows == null || OrbsGrid.ItemsSource is not IReadOnlyList<OrbRow> previous || !previous.SequenceEqual(rows))
            OrbsGrid.ItemsSource = rows;
        if (orbSummary != null) orbSummary.Text = monitor?.Items.OrbSummary(DateOnly.FromDateTime(DateTime.Now)) ?? "Loading orb usage...";
        if (orbUsesList != null)
        {
            var positive = uses?.Where(row => row.Count is > 0).ToArray();
            if (positive == null || orbUsesList.ItemsSource is not IReadOnlyList<OrbUseRow> prior || !prior.SequenceEqual(positive))
                orbUsesList.ItemsSource = positive;
        }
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
            orbSummary = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,6) };
            DockPanel.SetDock(orbSummary, Dock.Top);
            content.Children.Add(orbSummary);
            orbUsesStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSalmon };
            DockPanel.SetDock(orbUsesStatus, Dock.Top);
            content.Children.Add(orbUsesStatus);
            EnableOrbDrag(orbUsesList);
            var hint = new TextBlock { Text = "Drag names to reorder both orb lists.", TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 0, 0, 6) };
            DockPanel.SetDock(hint, Dock.Top);
            content.Children.Add(hint);
            content.Children.Add(new ScrollViewer { Content = orbUsesList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            orbUsesWindow = new Window
            {
                Title = "Looted - Orb use", Owner = this, Content = content,
                Width = 390, Height = 480, MinWidth = 250, MinHeight = 200,
                Style = (Style)FindResource(typeof(Window))
            };
            orbUsesWindow.Closed += (_, _) => { orbUsesWindow = null; orbSummary = null; orbUsesList = null; orbUsesStatus = null; };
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
            ConnectionStatus.Foreground = Brushes.Gold;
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
        autoSave.Stop();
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

    private sealed record RuleChip(uint Id, string Label);

    private void RemoveRule(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: RuleChip rule } button)
            ChangeItemRule(rule.Id, button.Tag as string == "Highlighted", removeOnly: true);
    }

    private bool ChangeItemRule(uint id, bool highlight) => ChangeItemRule(id, highlight, false);

    private bool ChangeItemRule(uint id, bool highlight, bool removeOnly)
    {
        try
        {
            var target = highlight ? HighlightedIds : IgnoredIds;
            var ids = ReadIds(target.Text);
            if (ids.RemoveAll(value => value == id) == 0)
            {
                if (removeOnly) return false;
                ids.Add(id);
            }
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
        if (dirty && !Save())
        {
            e.Cancel = MessageBox.Show(this, SaveStatus.Text + "\nClose and discard unsaved edits?", "Looted",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes;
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
