using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Text;
using System.Text.Json;
using System.Net;
using System.Net.Http;
using Looted;

internal static class ThemeChecks
{
    private static void CheckUiEncoding([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        var root = System.IO.Directory.GetParent(source)!.Parent!.FullName;
        var utf8 = new UTF8Encoding(false, true);
        foreach (var path in System.IO.Directory.EnumerateFiles(root))
        {
            if (System.IO.Path.GetExtension(path) is not (".cs" or ".xaml")) continue;
            var text = utf8.GetString(System.IO.File.ReadAllBytes(path));
            Check(!text.Contains('\uFFFD') && !text.Contains("\u00e2\u20ac") &&
                !System.Text.RegularExpressions.Regex.IsMatch(text, """(?:Text|Content|Header)\s*=\s*"\?"|" \?"|[}] \? [{]"""),
                $"Possible damaged UI symbol in {System.IO.Path.GetFileName(path)}. Use Unicode escapes for symbols.");
        }
    }

    [STAThread]
    private static void Main()
    {
        CheckUiEncoding();
        var app = new App { ResourcesOnly = true };
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        using var api = new AirgetlamClient();
        var scratch = System.IO.Directory.CreateTempSubdirectory("looted-theme-");
        if(Environment.GetEnvironmentVariable("LOOTED_TEST_ITEMDB") is { } database)
        {
            var items=DropCatalog.Read(database);
            Console.WriteLine($"Loaded {items.Count} item names.");
            Check(items.Count>1000 && items.ContainsKey(5000000),"Real split item database");
        }
        var main = new MainWindow(new SettingsStore(System.IO.Path.Combine(scratch.FullName, "settings.json")), new Settings());
        var actions = new List<(uint Id, bool Highlight)>();
        var floorIgnored = new List<uint> { 200 };
        var monitor = new ObservationMonitor(api, new Uri("http://localhost:8318"));
        var loot = new LootView(monitor, () => floorIgnored, () => [200],
            (id, highlight) =>
            {
                actions.Add((id, highlight));
                if (!highlight && !floorIgnored.Remove(id)) floorIgnored.Add(id);
                return true;
            });

        var settings = new Settings
        {
            Slots = ["Head"], HighlightedItemIds = [100],
            Preferences = new() { ["Head"] = new() { ["equipment:Helm"] = new() { [1] = new() { Importance = 4 } } } }
        };
        var catalog = new ReforgeCatalog
        {
            Version = 1, Equipment = [new() { Code = "Helm", Name = "Helm", FeatureEnabled = true }],
            Effects = [new() { Id = 1, Name = "Strength", BaseMaxLevel = 20, FeatureEnabled = true, Equipment = ["Helm"] },
                new() { Id = 2, Name = "Dexterity", BaseMaxLevel = 20, FeatureEnabled = true, Equipment = ["Helm"] }]
        };
        monitor.Items.ApplyInventory(new CaptureClient { Id = "capture", CharacterId = "123", Name = "Test character" },
            new InventorySnapshot
            {
                Version = 2, ClientId = "capture", CharacterId = "123", ServerTime = DateTimeOffset.UtcNow,
                Complete = true, AmountsComplete = true, Items =
                [new PrivateItem { EntityId = "88", OwnerId = "123", ShineseekerOrb = "tradable_owner_tagged",
                    Info = new GroundItemInfo { ItemId = 5120169, Amount = 2 } }]
            });
        monitor.Items.ObserveItem(new CaptureClient { Id = "capture", CharacterId = "123", Name = "Test character" },
            new ObservationEvent
            {
                Kind = "packet", Direction = "inbound", Schema = "ItemNew", Acquisition = "ground_pickup",
                Status = "decoded", ObservedAt = DateTimeOffset.UtcNow,
                Data = System.Text.Json.JsonSerializer.SerializeToElement(new PrivateItem
                {
                    EntityId = "9007199254740993", OwnerId = "123",
                    Info = new() { ItemId = 100, ItemName = "Test helm", ReforgeEquipment = ["Helm"] },
                    Upgrades = [new() { Type = 7, ReforgeId = 1, ReforgeLevel = 20 },
                        new() { Type = 7, ReforgeId = 2, ReforgeLevel = 10 }]
                }, SettingsStore.JsonOptions)
            });
        var gearStore = new SettingsStore(System.IO.Path.Combine(scratch.FullName, "gear-ignore.json"));
        var gear = new ItemView(monitor, settings, () => catalog, (_, _) => throw new Exception("Type rule changed"),
            true, () => { gearStore.Save(settings); return true; });
        var recent = new ItemView(monitor, settings, () => catalog, (_, _) => true, false);
        try
        {
            var monitorField = typeof(MainWindow).GetField("monitor",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            monitorField.SetValue(main, monitor);
            var orbClients = new List<ClientLoot> { new(new CaptureClient { Id = "capture", CharacterId = "123", Name = "Test character" }, null, "") };
            for (int i = 1; i <= 15; i++)
            {
                var client = new CaptureClient { Id = $"capture-{i}", CharacterId = (1000 + i).ToString(), Name = $"Character{i:00}" };
                monitor.Items.ApplyInventory(client, new InventorySnapshot { ClientId = client.Id, CharacterId = client.CharacterId,
                    ServerTime = DateTimeOffset.UtcNow, Complete = true, AmountsComplete = true, Items = [],
                    ShineseekerOrbUsage = new() { Total = i == 1 ? 0UL : 1UL, Reason = "Observed history only." } });
                orbClients.Add(new(client, null, ""));
            }
            typeof(ObservationMonitor).GetProperty("Ground")!.SetValue(monitor, orbClients);
            typeof(MainWindow).GetMethod("RefreshOrbs",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(main, null);
            var orbGrid = (ItemsControl)main.FindName("OrbsGrid");
            Check(orbGrid.Items.OfType<OrbRow>().Single(row => row.Character == "Test character") is { Tradable: "2", Untradable: "0", Status: "" },
                "The main window combines tradable orb quantities.");
            var mainContent = (Grid)main.Content;
            mainContent.Measure(new Size(780, 900));
            mainContent.Arrange(new Rect(0, 0, 780, 900));
            mainContent.UpdateLayout();
            Check(orbGrid.Items.Count == 16 && orbGrid.ActualHeight <= 100 &&
                orbGrid.ItemContainerGenerator.ContainerFromIndex(15) is FrameworkElement { ActualHeight: > 0 },
                $"Sixteen characters fit in compact columns without scrolling, even at minimum window width (count {orbGrid.Items.Count}, height {orbGrid.ActualHeight}, last {(orbGrid.ItemContainerGenerator.ContainerFromIndex(15) as FrameworkElement)?.ActualHeight}).");
            for (int i = 0; i < orbGrid.Items.Count; i++)
            {
                var cell = (FrameworkElement)orbGrid.ItemContainerGenerator.ContainerFromIndex(i);
                var row = (Grid)VisualTreeHelper.GetChild(cell, 0);
                var lastCount = (TextBlock)row.Children[2];
                Check(lastCount.TranslatePoint(new Point(), cell).X + lastCount.ActualWidth <= cell.ActualWidth,
                    "Both orb totals must remain inside their column at minimum window width.");
            }
            mainContent.Measure(new Size(2000, 900));
            mainContent.Arrange(new Rect(0, 0, 2000, 900));
            mainContent.UpdateLayout();
            Check(orbGrid.ActualWidth <= 760,
                $"Orb columns must remain compact in a wide window (width {orbGrid.ActualWidth}).");
            var orbContainer = (FrameworkElement)orbGrid.ItemContainerGenerator.ContainerFromIndex(0);
            var orbRow = (Grid)VisualTreeHelper.GetChild(orbContainer, 0);
            var orbName = (TextBlock)orbRow.Children[0];
            var orbCount = (FrameworkElement)orbRow.Children[1];
            double nameEnd = orbName.TranslatePoint(new Point(), orbRow).X + orbName.DesiredSize.Width;
            double countStart = orbCount.TranslatePoint(new Point(), orbRow).X;
            Check(countStart - nameEnd <= 5 && countStart >= nameEnd,
                $"Orb totals must stay next to the name at wide window sizes (gap {countStart - nameEnd}).");
            Check(orbRow.Children.Count == 3, "Carried orb rows no longer include lifetime usage.");
            new System.Windows.Interop.WindowInteropHelper(main).EnsureHandle();
            typeof(MainWindow).GetMethod("OpenOrbUses",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(main, [main, new RoutedEventArgs()]);
            var usageWindow = (Window)typeof(MainWindow).GetField("orbUsesWindow",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(main)!;
            var usageList = (ItemsControl)typeof(MainWindow).GetField("orbUsesList",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(main)!;
            usageWindow.UpdateLayout();
            Check(usageList.Items.Count == 14 && usageList.Items.Cast<OrbUseRow>().All(r => r.Count is > 0)
                && usageList.ItemsPanel.LoadContent() is StackPanel,
                "The usage popout excludes zero and unknown counts.");
            var viewer = ((DockPanel)usageWindow.Content).Children.OfType<ScrollViewer>().Single();
            var rail = (System.Windows.Controls.Primitives.ScrollBar)viewer.Template.FindName("PART_VerticalScrollBar", viewer);
            Check(rail.Width == 12 && rail.Template.FindName("Activity", rail) != null, "Orb use has the fading scrollbar.");
            monitor.Items.ApplyInventory(new CaptureClient { Id = "capture-1", CharacterId = "1001", Name = "Character01" },
                new InventorySnapshot { ClientId = "capture-1", CharacterId = "1001", ServerTime = DateTimeOffset.UtcNow,
                    Complete = true, AmountsComplete = true, Items = [],
                    ShineseekerOrbUsage = new() { Total = 12, Reason = "Observed history only." } });
            typeof(MainWindow).GetMethod("RefreshOrbs",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(main, null);
            usageWindow.UpdateLayout();
            var useContainer = (FrameworkElement)usageList.ItemContainerGenerator.ContainerFromIndex(
                usageList.Items.IndexOf(usageList.Items.OfType<OrbUseRow>().Single(r => r.Character == "Character01")));
            var useRow = (DockPanel)VisualTreeHelper.GetChild(useContainer, 0);
            Check(((TextBlock)useRow.Children[0]).Text == "12",
                "The visible usage popout refreshes its per-character number.");
            Check(((TextBlock)useRow.Children[1]).Text == "\u2261", "Orb drag handle renders correctly.");
            var move = typeof(MainWindow).GetMethod("MoveOrb",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var original = usageList.Items.Cast<OrbUseRow>().Select(r => r.CharacterId).ToList();
            var expected = original.ToList();
            expected.RemoveAt(5);
            expected.Insert(0, original[5]);
            move.Invoke(main, [original[5], original[0]]);
            Check(expected.SequenceEqual(usageList.Items.Cast<OrbUseRow>().Select(r => r.CharacterId)) &&
                expected.SequenceEqual(orbGrid.Items.Cast<OrbRow>().Select(r => r.CharacterId).Where(original.Contains)), "Manual order applies to both lists.");
            move.Invoke(main, [original[5], original[4]]);
            Check(original.SequenceEqual(orbGrid.Items.Cast<OrbRow>().Select(r => r.CharacterId).Where(original.Contains)), "Moving down restores order.");
            usageWindow.Close();
            Check(typeof(MainWindow).GetField("orbUsesList",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(main) is null,
                "Closing the popout releases the list for reopening.");
            monitorField.SetValue(main, null);
            foreach (var window in new Window[] { main })
            {
                var style = (Style)app.FindResource(typeof(Window));
                var background = (Brush)style.Setters.OfType<Setter>().Single(s => s.Property == Control.BackgroundProperty).Value;
                var foreground = (Brush)style.Setters.OfType<Setter>().Single(s => s.Property == Control.ForegroundProperty).Value;
                Check(Equals(window.Background, background) && Equals(window.Foreground, foreground),
                    $"{window.GetType().Name} must actually apply the shared window theme, not default to white.");
                Check(window.FontFamily.Source == "Segoe UI", "Derived windows must inherit the configured font.");
            }
            var slots = (ListBox)main.FindName("SlotTabs");
            var sublists = (ListBox)main.FindName("ListTabs");
            foreach (var tabs in new[] { slots, sublists })
            {
                var baseStyle = (Style)app.FindResource(typeof(ListBox));
                Check(tabs.Style.BasedOn == baseStyle && tabs.Foreground is SolidColorBrush { Color.R: > 200 } &&
                    tabs.Background is SolidColorBrush { Color.R: < 50 },
                    "Keyed slot/sublist styles must retain the base dark surface and readable foreground.");
            }
            foreach (var section in new[] { "ReforgeSection", "ItemSection" })
                Check(main.FindName(section) is Expander { Foreground: SolidColorBrush { Color.R: > 200 } },
                    "Preference sections must have readable headers.");
            var gearGrid = (DataGrid)gear.FindName("ItemsGrid");
            var recentGrid = (DataGrid)recent.FindName("ItemsGrid");
            Check(gearGrid.Columns.Single(c => Equals(c.Header, "Score")).Visibility == Visibility.Visible &&
                recentGrid.Columns.Single(c => Equals(c.Header, "Score")).Visibility == Visibility.Collapsed,
                "Only the new-gear popout displays scores; Recently Seen remains an item picker.");
            Check(gearGrid.Items.OfType<ItemDisplayRow>().Single() is { Score: 4, Character: "Test character", IsHighlighted: true } &&
                recentGrid.Items.OfType<ItemDisplayRow>().Single().ItemId == 100,
                "The actual popouts bind scored acquisitions and recent item choices.");
            var ignore = typeof(ItemView).GetMethod("IgnoreClicked",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            void TogglePiece() => ignore.Invoke(gear, [new Button { DataContext = gearGrid.Items[0] }, new RoutedEventArgs()]);
            TogglePiece();
            Check(gearGrid.Items.Count == 0 && gearStore.Load().IgnoredGearEntities.SetEquals(["9007199254740993"]) &&
                settings.IgnoredItemIds.Count == 0, "Gear ignore saves the exact entity without a type rule.");
            var sameOwner = new CaptureClient { Id = "capture", CharacterId = "123", Name = "Test character" };
            monitor.Items.ObserveItem(sameOwner, new ObservationEvent {
                Kind = "packet", Direction = "inbound", Schema = "ItemNew", Acquisition = "ground_pickup",
                Status = "decoded", ObservedAt = DateTimeOffset.UtcNow,
                Data = JsonSerializer.SerializeToElement(new PrivateItem {
                    EntityId = "9007199254740994", OwnerId = "123",
                    Info = new() { ItemId = 100, ItemName = "Test helm", ReforgeEquipment = ["Helm"] }
                }, SettingsStore.JsonOptions)
            });
            gear.Refresh();
            Check(gearGrid.Items.OfType<ItemDisplayRow>().Single().EntityId == "9007199254740994",
                "A second copy of the same helm stays visible.");
            monitor.Items.ObserveItem(sameOwner, new ObservationEvent {
                Kind = "packet", Direction = "inbound", Schema = "ItemRemove", Status = "decoded",
                ObservedAt = DateTimeOffset.UtcNow,
                Data = JsonSerializer.SerializeToElement(new { entity_id = "123", item_entity_id = "9007199254740994" })
            });
            var showIgnored = (CheckBox)gear.FindName("ShowIgnored");
            showIgnored.IsChecked = true;
            Check(gearGrid.Items.OfType<ItemDisplayRow>().Single().IsIgnored, "Ignored gear can be shown again.");
            TogglePiece();
            showIgnored.IsChecked = false;
            Check(gearGrid.Items.Count == 1 && gearStore.Load().IgnoredGearEntities.Count == 0, "Unignore persists.");
            settings.IgnoredItemIds.Add(100);
            gear.Refresh();
            recent.Refresh();
            Check(gearGrid.Items.Count == 1 && recentGrid.Items.OfType<ItemDisplayRow>().Single().IsIgnored,
                "Ground ignores leave the gear row visible.");
            settings.IgnoredItemIds.Clear();
            settings.HighlightedItemIds.Clear();
            settings.Preferences["Head"]["equipment:Helm"][1].Importance = 0;
            gear.Refresh();
            Check(gearGrid.Items.Count == 0, "Zero importance removes an already evaluated pickup.");
            settings.Preferences["Head"]["equipment:Helm"][1].Importance = 4;
            gear.Refresh();
            Check(gearGrid.Items.Count == 1, "Changing preferences restores the same retained pickup without another acquisition.");
            var content = (Grid)gear.Content;
            var available = new Size(1328, 560);
            content.Measure(available);
            content.Arrange(new Rect(available));
            content.UpdateLayout();
            Check(gearGrid.ActualWidth > 1000 && gearGrid.Columns.Where(c => c.Visibility == Visibility.Visible).Sum(c => c.ActualWidth) <= gearGrid.ActualWidth,
                "The actual new-gear columns fit the default content width.");
            var reforgeCell = gearGrid.Columns.Single(c => Equals(c.Header, "Reforges")).GetCellContent(gearGrid.Items[0]) as TextBlock;
            Check(reforgeCell is not null && reforgeCell.Text.Split(Environment.NewLine)
                .SequenceEqual(new[] { "Strength 20/20", "Dexterity 10/20" }) &&
                reforgeCell.ActualHeight >= 2 * reforgeCell.FontSize,
                "The actual reforge cell vertically stacks both lines without clipping them to one line.");
            var floorGrid = (DataGrid)loot.FindName("ItemsGrid");
            foreach (var (panel, table) in new[] { (content, gearGrid), ((Grid)loot.Content, floorGrid) })
            foreach (var width in new[] { 940, 480, 1328 })
            {
                var size = new Size(width, 560);
                panel.Measure(size);
                panel.Arrange(new Rect(size));
                panel.UpdateLayout();
                var scroll = (ScrollViewer)table.Template.FindName("DG_ScrollViewer", table);
                var headers = (FrameworkElement)scroll.Template.FindName("PART_ColumnHeadersPresenter", scroll);
                if (width == 480 && table.HasItems)
                {
                    Check(scroll.ComputedHorizontalScrollBarVisibility == Visibility.Visible,
                        "Populated grid exposes a scrollbar.");
                    scroll.ScrollToRightEnd();
                    panel.UpdateLayout();
                    Check(scroll.HorizontalOffset > 0 && scroll.HorizontalOffset == scroll.ScrollableWidth,
                        "Populated grid reaches final column.");
                }
                Check(headers.ActualHeight is > 0 and <= 45, $"Header height {headers.ActualHeight} at {width}.");
                Check(table.Columns.All(c => c.ActualWidth >= 50), "Columns must remain readable after resizing.");
                Check(table.ColumnHeaderStyle != null && table.HorizontalScrollBarVisibility == ScrollBarVisibility.Auto,
                    "Loot grids use compact headers and scroll when narrow.");
            }
            foreach (var (view, table) in new[] { ((UserControl)gear, gearGrid), (loot, floorGrid) })
            {
                var viewport = (ScrollViewer)view.FindName("TableViewport");
                var oldRows = table.ItemsSource;
                table.ItemsSource = null;
                foreach (var width in new[] { 480, 1328, 680 })
                {
                    var size = new Size(width, 560);
                    view.Measure(size);
                    view.Arrange(new Rect(size));
                    view.UpdateLayout();
                    if (width == 1328 || (width == 680 && table == floorGrid))
                    {
                        Check(viewport.ScrollableWidth == 0, "No redundant scrollbar when the remaining columns fit.");
                        continue;
                    }
                    Check(viewport.ComputedHorizontalScrollBarVisibility == Visibility.Visible,
                        $"Empty {view.GetType().Name} exposes horizontal scrollbar at {width}.");
                    viewport.ScrollToRightEnd();
                    view.UpdateLayout();
                    Check(viewport.HorizontalOffset > 0 && viewport.HorizontalOffset == viewport.ScrollableWidth,
                        "Can scroll empty table to final header.");
                }
                table.ItemsSource = oldRows;
            }
            var snapshots = typeof(LootView).GetField("snapshots",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                ?? throw new InvalidOperationException("Ground snapshot fixture field not found.");
            snapshots.SetValue(loot, new[] { "capture", "other-capture" }.Select(client => new ClientLoot(
                new CaptureClient { Id = client, Name = client },
                new GroundLootState
                {
                    Active = true,
                    ShineseekerChests = new() { Active = true, Unopened = 3, RarePending = 1, Reason = "Observed visible chests only." },
                    GroundLoot = new uint[] { 100, 200, 300 }.Select(id => new GroundItem
                    {
                        EntityId = id.ToString(), ClientId = client,
                        Info = new GroundItemInfo { ItemId = id, Amount = 1 }
                    }).ToList()
                }, "")).ToArray());
            loot.Refresh();
            Check(floorGrid.Items.OfType<GroundRow>().Select(row => row.ItemId).SequenceEqual(new uint[] { 100, 300 }),
                "Saved ignored types are excluded across observers, even when highlighted.");
            var floorSearch = (TextBox)loot.FindName("ItemSearch");
            floorSearch.Text = "200";
            Check(floorGrid.Items.Count == 0, "Searching for an ignored type cannot make it appear.");
            var chestList = (ItemsControl)loot.FindName("ChestsList");
            var chestPanel = (DockPanel)loot.FindName("ChestPanel");
            var chestRow = (RowDefinition)loot.FindName("ChestAreaRow");
            var chestSplitter = (GridSplitter)loot.FindName("ChestSplitter");
            Check(chestList.Items.OfType<ChestRow>().Count() == 2 &&
                chestList.Items.OfType<ChestRow>().All(row => row.Unopened == 3 && row.RarePending == 1),
                "The floor popout shows per-character chest counts independently of item filters.");
            var label = (TextBlock)chestList.ItemTemplate.LoadContent();
            label.DataContext = chestList.Items[0];
            label.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.DataBind);
            System.Windows.Data.BindingOperations.GetMultiBindingExpression(label, TextBlock.TextProperty).UpdateTarget();
            label.Measure(new Size(400, 100));
            Check(label.Text == "capture: 3", $"A chest entry is only the character name and remaining count; actual '{label.Text}'.");
            var originalSnapshots = (ClientLoot[])snapshots.GetValue(loot)!;
            var renderGround = typeof(LootView).GetMethod("Render",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)!;
            var drops=new List<uint>();
            loot.DropObserved+=(id,_,fresh)=>{if(fresh)drops.Add(id);};
            floorSearch.Clear();
            renderGround.Invoke(loot, new object[] { true });
            Check(drops.Count==0,"Do not alert for initial ground items.");
            var appeared = DateTimeOffset.UtcNow;
            foreach (var snap in originalSnapshots)
            {
                snap.State!.ServerTime = appeared.AddMilliseconds(-1);
                loot.ObserveAppearance(snap.Client, new ObservationEvent {
                    Schema = "ItemAppears", ObservedAt = appeared,
                    Data = JsonSerializer.SerializeToElement(new { entity_id = "987", info = new { item_id = 987, item_name = "Fast drop", amount = 2 } })
                });
            }
            renderGround.Invoke(loot, new object[] { true });
            Check(!floorGrid.Items.OfType<GroundRow>().Any(r => r.EntityId == "987"), "An older poll cannot confirm pickup.");
            foreach (var snap in originalSnapshots) snap.State!.ServerTime = appeared.AddMilliseconds(5);
            loot.ObserveAppearance(originalSnapshots[0].Client, new ObservationEvent {
                Schema = "EntitiesAppear", ObservedAt = appeared,
                Data = JsonSerializer.SerializeToElement(new { items = new[] {
                    new { entity_id = "100", info = new { item_id = 100 } },
                    new { entity_id = "988", info = new { item_id = 988 } }
                } })
            });
            renderGround.Invoke(loot, new object[] { true });
            loot.Refresh();
            Check(drops.SequenceEqual(new uint[]{987,100,988}),"One alert per entity across observers, instant pickups and grid refreshes.");
            var fleeting = floorGrid.Items.OfType<GroundRow>().Single(r => r.EntityId == "987");
            Check(fleeting.IsGone && fleeting.Quantity == 2 && fleeting.Character.Contains("other-capture") &&
                floorGrid.Items.OfType<GroundRow>().Single(r => r.EntityId == "988").IsGone &&
                !floorGrid.Items.OfType<GroundRow>().Single(r => r.EntityId == "100").IsGone,
                "Instant pickups use the fade path once across clients and live items stay visible.");
            renderGround.Invoke(loot, new object[] { true });
            Check(floorGrid.Items.OfType<GroundRow>().Single(r => r.EntityId == "987").GoneAt == fleeting.GoneAt,
                "Polling must not restart a drop's fade.");
            var gone = (Dictionary<string, GroundRow[]>)typeof(LootView).GetField("goneRows",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(loot)!;
            foreach (var key in new[] { "987", "988" })
                gone[key] = gone[key].Select(r => r with { GoneAt = appeared.AddSeconds(-5) }).ToArray();
            loot.Refresh();
            Check(!floorGrid.Items.OfType<GroundRow>().Any(r => r.EntityId is "987" or "988"),
                "Fast drops leave the list once their fade ends.");
            var firstDrop = originalSnapshots[0].State!.GroundLoot[0];
            var secondDrop = originalSnapshots[1].State!.GroundLoot[0];
            originalSnapshots[0].State!.GroundLoot.RemoveAt(0);
            renderGround.Invoke(loot, new object[] { true });
            Check(!floorGrid.Items.OfType<GroundRow>().Single(row => row.ItemId == 100).IsGone,
                "A drop still seen by another client stays active.");
            int priorIndex = floorGrid.Items.Cast<GroundRow>().ToList().FindIndex(row => row.ItemId == 100);
            originalSnapshots[1].State!.GroundLoot.RemoveAt(0);
            renderGround.Invoke(loot, new object[] { true });
            Check(floorGrid.Items[priorIndex] is GroundRow { ItemId: 100, IsGone: true },
                "A vanished drop stays in place and is marked gone on the next snapshot.");
            originalSnapshots[0].State!.GroundLoot.Insert(0, firstDrop);
            originalSnapshots[1].State!.GroundLoot.Insert(0, secondDrop);
            renderGround.Invoke(loot, new object[] { true });
            Check(!floorGrid.Items.OfType<GroundRow>().Single(row => row.ItemId == 100).IsGone,
                "A reappearing drop cancels its disappearance.");
            originalSnapshots[0].State!.ShineseekerChests!.Unopened = 0;
            loot.Refresh();
            Check(chestList.Items.OfType<ChestRow>().Single().Character == "other-capture",
                "A character's chest line disappears immediately at zero without hiding others.");
            originalSnapshots[1].State!.ShineseekerChests!.Unopened = 0;
            originalSnapshots[1].State!.ShineseekerChests!.Unknown = 1;
            loot.Refresh();
            Check(chestList.Items.Count == 0 && chestPanel.Visibility == Visibility.Collapsed &&
                chestSplitter.Visibility == Visibility.Collapsed && chestRow.Height.Value == 0 &&
                ((TextBlock)loot.FindName("LootStatus")).Text.Contains("chest state(s) unknown"),
                "All-zero counts release their layout space; unknown-state warnings remain explicit.");
            snapshots.SetValue(loot, Enumerable.Range(1, 10).Select(index => new ClientLoot(
                new CaptureClient { Id = $"chest-{index}", Name = $"Character {index}" },
                new GroundLootState { Active = true, GroundLoot = [],
                    ShineseekerChests = new() { Active = true, Unopened = index, Reason = "Observed visible chests only." } }, "")).ToArray());
            loot.Refresh();
            var floorContent = (Grid)loot.Content;
            var floorAvailable = new Size(1088, 540);
            floorContent.Measure(floorAvailable);
            floorContent.Arrange(new Rect(floorAvailable));
            floorContent.UpdateLayout();
            Check(Grid.GetRow(chestPanel) == 0 && Grid.GetRow(chestSplitter) == 1, "Chests lead the ground loot pane.");
            var alert = new ChestPauseAlert();
            bool Tick(long ms, int a, int b) => alert.Update(new() { ["a"] = (a, (ulong)(2-a)), ["b"] = (b, (ulong)(2-b)) }, ms);
            Check(!alert.Update(new() { ["a"] = (5, 0) }, 0) &&
                !alert.Update(new() { ["a"] = (2, 0) }, 100) &&
                !alert.Update(new() { ["a"] = (2, 0) }, 11000),
                "Losing sight of unopened chests never starts a reminder.");
            Check(!Tick(12000, 2, 2) && !Tick(15000, 2, 2) && !Tick(16000, 1, 2) &&
                !Tick(25000, 1, 1) && !Tick(34999, 1, 1) && Tick(35000, 1, 1) &&
                !Tick(36000, 1, 1) && !Tick(37000, 0, 1) && Tick(47000, 0, 1) &&
                !Tick(48000, 0, 0) && !alert.Visible && !Tick(59000, 2, 2),
                "Chest reminder waits for an opening, resets across clients and fires once per pause.");
            void CheckChestColumns()
            {
                var positions = Enumerable.Range(0, 10).Select(index =>
                    ((FrameworkElement)chestList.ItemContainerGenerator.ContainerFromIndex(index))
                        .TranslatePoint(new Point(), chestList)).ToArray();
                for (int i = 0; i < positions.Length; i++)
                    Check(positions[i].Y == positions[i % 3].Y &&
                        (i == 0 || (i % 3 == 0 ? positions[i].X > positions[i-1].X :
                        positions[i].X == positions[i-1].X && positions[i].Y > positions[i-1].Y)),
                        "Unopened chests fill three rows before starting each new column.");
            }
            CheckChestColumns();
            double oldHeight = chestRow.ActualHeight;
            chestSplitter.RaiseEvent(new System.Windows.Controls.Primitives.DragStartedEventArgs(0, 0)
                { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragStartedEvent });
            chestSplitter.RaiseEvent(new System.Windows.Controls.Primitives.DragDeltaEventArgs(0, 70)
                { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragDeltaEvent });
            chestSplitter.RaiseEvent(new System.Windows.Controls.Primitives.DragCompletedEventArgs(0, 70, false)
                { RoutedEvent = System.Windows.Controls.Primitives.Thumb.DragCompletedEvent });
            floorContent.UpdateLayout();
            Check(chestRow.ActualHeight > oldHeight + 50 && chestList.Items.Count == 10,
                "Dragging the actual divider increases chest-list height without losing any of ten characters.");
            CheckChestColumns();
            var chestScroll = (ScrollViewer)loot.FindName("ChestScroll");
            chestScroll.ScrollToEnd();
            floorContent.UpdateLayout();
            Check(chestScroll.VerticalOffset >= chestScroll.ScrollableHeight - 1 &&
                chestScroll.ViewportHeight > 0, "All chest entries remain reachable by scrolling when space is limited.");
            var resizedHeight = chestRow.Height;
            loot.Refresh();
            Check(chestRow.Height == resizedHeight, "Polling does not reset the user's resized chest area.");
            snapshots.SetValue(loot, originalSnapshots);
            foreach (var snapshot in originalSnapshots) snapshot.State!.ShineseekerChests!.Unopened = 3;
            foreach (var snapshot in (ClientLoot[])snapshots.GetValue(loot)!) snapshot.State!.Active = false;
            loot.Refresh();
            Check(chestList.Items.Count == 0 && chestPanel.Visibility == Visibility.Collapsed,
                "Unavailable capture hides stale chest counts as well as floor items.");
            foreach (var snapshot in (ClientLoot[])snapshots.GetValue(loot)!) snapshot.State!.Active = true;
            loot.Refresh();
            Check(chestRow.Height == resizedHeight && chestPanel.Visibility == Visibility.Visible,
                "The resized chest height survives hiding and reopening the list.");
            floorSearch.Clear();
            var itemColumn = floorGrid.Columns.OfType<DataGridTemplateColumn>().Single(c => Equals(c.Header, "Item"));
            itemColumn.CellTemplate.Seal();
            var iconCell = (Companion.CompactItemCell)itemColumn.CellTemplate.LoadContent();
            iconCell.DataContext = new GroundRow("capture", "Character", "Stacked item", 9, 100, "Unknown", "123", false, false);
            Check(System.Windows.Automation.AutomationProperties.GetName(iconCell) == "Stacked item, quantity 9",
                "The compact item row must keep the item name and expose the stack count.");
            var actionColumn = floorGrid.Columns.OfType<DataGridTemplateColumn>().Single(c => Equals(c.Header, "Actions"));
            var actionPanel = (StackPanel)actionColumn.CellTemplate.LoadContent();
            actionPanel.DataContext = new GroundRow("capture", "Character", "Item", 1, 100, "Unknown", "123", false, false);
            var floorButtons = actionPanel.Children.OfType<Button>().ToArray();
            floorButtons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(floorGrid.Items.OfType<GroundRow>().Single().ItemId == 300,
                "Ignore immediately removes every sighting of that type, leaving other types visible.");
            floorButtons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(actions.SequenceEqual(new[] { (100U, false), (100U, true) }),
                "Ground row buttons invoke the ignore/highlight action with the exact item type ID.");
            floorIgnored.Remove(100);
            loot.Refresh();
            Check(floorGrid.Items.OfType<GroundRow>().Any(row => row.ItemId == 100),
                "Removing an ignore rule restores items that are still visible on the ground.");
            Task.Run(CheckBlockedProfileAsync).GetAwaiter().GetResult();
            Task.Run(CheckAuctionFeedAsync).GetAwaiter().GetResult();
            Task.Run(CheckForeignOwnerAsync).GetAwaiter().GetResult();
            Task.Run(CheckTradeCompletionAsync).GetAwaiter().GetResult();
            Task.Run(CheckSameClientSwitchAsync).GetAwaiter().GetResult();
            Task.Run(CheckIdleClientAsync).GetAwaiter().GetResult();
            foreach (string kind in new[] { "gap", "capture_started", "capture_stopped" })
                Task.Run(() => CheckCaptureRecoveryAsync(kind, true)).GetAwaiter().GetResult();
            Task.Run(() => CheckCaptureRecoveryAsync("gap", false)).GetAwaiter().GetResult();
            CheckMainWindowIntegration();
            var viewers = string.Join(", ", Enumerable.Range(1, 16).Select(i => $"Character{i}"));
            var viewerColumn = (DataGridTextColumn)floorGrid.Columns[0];
            var viewerText = new TextBlock { Style = viewerColumn.ElementStyle, Text = viewers,
                DataContext = new { Character = viewers }, FontSize = 16 };
            viewerText.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.DataBind);
            viewerText.Measure(new Size(viewerColumn.MaxWidth, double.PositiveInfinity));
            Check(viewerColumn.MaxWidth == 220 && viewerText.DesiredSize.Height == 44 &&
                viewerText.TextTrimming == TextTrimming.WordEllipsis && Equals(viewerText.ToolTip, viewers),
                "Long visibility lists take two lines and preserve every name on hover.");
            Console.WriteLine("Passed native theme, integrated-window and observation-feed checks.");
        }
        finally
        {
            loot.Dispose();
            gear.Dispose();
            recent.Dispose();
            app.Shutdown();
            scratch.Delete(true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void CheckMainWindowIntegration()
    {
        string directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"looted-window-checks-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(directory);
        string path = System.IO.Path.Combine(directory, "settings.json");
        var store = new SettingsStore(path);
        var settings = new Settings { AirgetlamUrl = "http://fixture:8318" };
        store.Save(settings);
        byte[] original = System.IO.File.ReadAllBytes(path);
        try
        {
            var window = new MainWindow(store, store.Load(), new AirgetlamClient(new AuctionFeedHandler()));
            window.Show();
            PumpUntil(() => ((ContentControl)window.FindName("GearHost")).Content is ItemView &&
                ((ContentControl)window.FindName("LootHost")).Content is LootView);
            var gearHost = (ContentControl)window.FindName("GearHost");
            var lootHost = (ContentControl)window.FindName("LootHost");
            var expander = (Expander)window.FindName("ReforgeSection");
            window.Width = 1200;
            window.Height = 760;
            window.Left = SystemParameters.WorkArea.Left + 40;
            window.Top = SystemParameters.WorkArea.Top + 40;
            window.UpdateLayout();
            Check(!expander.IsExpanded && gearHost.TranslatePoint(new Point(), window).X < lootHost.TranslatePoint(new Point(), window).X,
                "Preferences start collapsed and the live gear and ground views appear left and right.");
            double collapsedHeight = gearHost.ActualHeight;
            expander.IsExpanded = true;
            window.UpdateLayout();
            Check(gearHost.ActualHeight < collapsedHeight && !((Expander)window.FindName("ItemSection")).IsExpanded,
                "Reforge preferences expand independently of highlights.");
            double prioritiesHeight = ((DataGrid)window.FindName("EffectsGrid")).ActualHeight;
            Check(prioritiesHeight >= 150 && gearHost.ActualHeight >= 100,
                $"Expanded priorities and live lists need room (priorities {prioritiesHeight}, lists {gearHost.ActualHeight}, pane {expander.ActualHeight}).");
            var items = (Expander)window.FindName("ItemSection");
            items.IsExpanded = true;
            window.UpdateLayout();
            Check(!expander.IsExpanded && ((CheckBox)window.FindName("Masterwork")).IsVisible, "Highlights open outside reforge preferences.");
            items.IsExpanded = false;
            var gear = (Button)window.FindName("ConnectionGear");
            var connection = (Grid)window.FindName("ConnectionSettings");
            var status = (TextBlock)window.FindName("ConnectionStatus");
            Check(!connection.IsVisible && !status.IsVisible && ((FrameworkElement)window.FindName("ConnectionDot")).IsVisible, "Only the connection dot starts visible.");
            var soundButton=(Button)window.FindName("DropSoundButton");
            var pin=(CheckBox)window.FindName("AlwaysOnTop");
            window.UpdateLayout();
            var lootHeight=gearHost.ActualHeight;
            Check(!soundButton.IsVisible && !pin.IsVisible,"Sound and pin controls start hidden.");
            gear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Check(Math.Abs(gearHost.ActualHeight-lootHeight)<1 && PresentationSource.FromVisual(pin)!=PresentationSource.FromVisual(window), "Settings float above the live lists.");
            pin.IsChecked=true;
            Check(window.Topmost,"Popup pin controls the main window.");
            pin.IsChecked=false;
            Check(soundButton.IsVisible && pin.IsVisible,"Gear exposes both controls.");
            Check(connection.IsVisible && status.IsVisible, "Gear opens connection settings.");
            gear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            Check(gearHost.ActualHeight >= collapsedHeight - 1, "Collapsing preferences returns space to both live lists.");
            window.Close();
            Check(System.IO.File.ReadAllBytes(path).SequenceEqual(original),
                "Saving window size must not save or change preferences.");
            var reopened = new MainWindow(store, store.Load(), new AirgetlamClient(new AuctionFeedHandler()));
            Check(Math.Abs(reopened.Width - 1200) < 1 && Math.Abs(reopened.Height - 760) < 1 &&
                Math.Abs(reopened.Left - (SystemParameters.WorkArea.Left + 40)) < 1 &&
                Math.Abs(reopened.Top - (SystemParameters.WorkArea.Top + 40)) < 1,
                "Main-window dimensions and position survive reopening.");
            reopened.Show();
            PumpUntil(() => ((ContentControl)reopened.FindName("LootHost")).Content is LootView);
            reopened.Close();
        }
        finally
        {
            System.IO.Directory.Delete(directory, true);
        }
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => { if (condition() || DateTime.UtcNow >= deadline) frame.Continue = false; };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        timer.Stop();
        Check(condition(), "The integrated views must connect within five seconds.");
    }

    private static async Task CheckBlockedProfileAsync()
    {
        var handler = new AuctionFeedHandler(stallProfile: true);
        using var api = new AirgetlamClient(handler);
        var monitor = new ObservationMonitor(api, new Uri("http://fixture:8318"));
        var drop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.GroundAppeared += (_, _) => drop.TrySetResult();
        try
        {
            monitor.Start();
            await Task.WhenAll(drop.Task, handler.ProfileStarted.Task).WaitAsync(TimeSpan.FromSeconds(3));
            Check(handler.InventoryRequests == 1 && monitor.Items.InventoryWarnings.Count != 0,
                "Appearance reached listener while profile and history were still pending.");
        }
        finally { await monitor.StopAsync(); }
    }

    private static async Task CheckAuctionFeedAsync()
    {
        using var api = new AirgetlamClient(new AuctionFeedHandler());
        var monitor = new ObservationMonitor(api, new Uri("http://fixture:8318"));
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.Changed += () =>
        {
            if (monitor.Summary.Contains("Connection interrupted", StringComparison.Ordinal) ||
                monitor.Items.Recent.Any(r => r.ItemId == 100))
                processed.TrySetResult();
        };
        try
        {
            monitor.Start();
            await processed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(monitor.Items.InventoryWarnings.Count == 0 &&
                !monitor.Summary.Contains("Connection interrupted", StringComparison.Ordinal) &&
                monitor.Items.Recent.Select(r => r.ItemId).Order().SequenceEqual(new uint[] { 100, 200 }),
                $"The actual observation monitor must stay connected through auction traffic and the next owned item. {monitor.Summary}");
        }
        finally { await monitor.StopAsync(); }
    }

    private static async Task CheckCaptureRecoveryAsync(string kind, bool complete)
    {
        using var api = new AirgetlamClient(new AuctionFeedHandler(kind, complete));
        var monitor = new ObservationMonitor(api, new Uri("http://fixture:8318"));
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.Changed += () =>
        {
            if (monitor.Summary.Contains("Connection interrupted", StringComparison.Ordinal) ||
                monitor.Items.Recent.Any(r => r.ItemId == 100))
                processed.TrySetResult();
        };
        try
        {
            monitor.Start();
            await processed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check((monitor.Items.InventoryWarnings.Count == 0) == complete &&
                !monitor.Summary.Contains("Capture changed", StringComparison.Ordinal) &&
                !monitor.Summary.Contains("Connection interrupted", StringComparison.Ordinal) &&
                !monitor.Summary.Contains("gap; acquisitions", StringComparison.Ordinal) &&
                monitor.Items.Recent.Any(r => r.ItemId == 100),
                $"A {kind} must immediately refresh the authoritative baseline, without another ready/login event. {monitor.Summary}");
            Check(!monitor.Summary.Contains("Earlier capture/connection interruptions", StringComparison.Ordinal),
                "Earlier capture gaps must not leave a permanent warning after the baseline refresh.");
        }
        finally { await monitor.StopAsync(); }
    }

    private static async Task CheckTradeCompletionAsync()
    {
        using var handler = new AuctionFeedHandler(trade: true);
        using var api = new AirgetlamClient(handler);
        var monitor = new ObservationMonitor(api, new Uri("http://fixture:8318"));
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.Changed += () =>
        {
            if (monitor.Items.Recent.Any(item => item.ItemId == 100) ||
                monitor.Summary.Contains("Connection interrupted", StringComparison.Ordinal))
                processed.TrySetResult();
        };
        try
        {
            monitor.Start();
            await processed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(handler.InventoryRequests == 1 && monitor.Items.InventoryWarnings.Count == 0 &&
                !monitor.Summary.Contains("Connection interrupted", StringComparison.Ordinal) &&
                monitor.Items.Recent.Any(item => item.ItemId == 100) && !monitor.Items.Recent.Any(item => item.ItemId == 300),
                $"The trade partner's item must not interrupt the feed or block the next local item. {monitor.Summary}");
        }
        finally { await monitor.StopAsync(); }
    }

    private static async Task CheckForeignOwnerAsync()
    {
        using var api = new AirgetlamClient(new AuctionFeedHandler(foreignOwner: "456"));
        var monitor = new ObservationMonitor(api, new Uri("http://fixture:8318"));
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.Changed += () =>
        {
            if (monitor.Summary.Contains("differs from", StringComparison.Ordinal) ||
                monitor.Items.Recent.Any(r => r.ItemId == 101))
                processed.TrySetResult();
        };
        try
        {
            monitor.Start();
            await processed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!monitor.Summary.Contains("differs from", StringComparison.Ordinal) &&
                monitor.Items.InventoryWarnings.Count == 0 &&
                !monitor.Items.Recent.Any(r => r.ItemId == 100) && monitor.Items.Recent.Any(r => r.ItemId == 101),
                "A drop trade must keep the stream open for the next local item without importing foreign gear.");
        }
        finally { await monitor.StopAsync(); }
    }

    private static async Task CheckSameClientSwitchAsync()
    {
        var handler = new SwitchingFeedHandler();
        using var api = new AirgetlamClient(handler);
        var monitor = new ObservationMonitor(api, new Uri("http://fixture:8318"));
        var initial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var switched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.Changed += () =>
        {
            if (monitor.Items.InventoryWarnings.Count == 0) initial.TrySetResult();
            if (monitor.Items.Recent.Any(r => r.ItemId == 100)) switched.TrySetResult();
        };
        try
        {
            monitor.Start();
            await initial.Task.WaitAsync(TimeSpan.FromSeconds(5));
            handler.Switch();
            await switched.Task.WaitAsync(TimeSpan.FromSeconds(7));
            var settings = new Settings { Slots = ["Body"], Preferences = new()
            {
                ["Body"] = new() { ["equipment:ClothArmor"] = new() { [1] = new() { Importance = 4 } } }
            } };
            var catalog = new ReforgeCatalog
            {
                Equipment = [new() { Code = "ClothArmor", FeatureEnabled = true }],
                Effects = [new() { Id = 1, Name = "Strength", BaseMaxLevel = 20, FeatureEnabled = true,
                    Equipment = ["ClothArmor"] }]
            };
            Check(monitor.Items.InventoryWarnings.Count == 0 &&
                monitor.Items.Evaluate(settings, catalog, out _).Single() is { CharacterId: "456", EntityId: "901" },
                "A new character on the same client must reload its own inventory before comparing its pickup.");
            Check(monitor.Items.OrbUseRows().Single(r => r.CharacterId == "123").Used == "6" &&
                monitor.Items.OrbUseRows().Single(r => r.CharacterId == "456").Used == "2",
                "The actual same-client switch retains both characters with isolated lifetime totals.");
        }
        finally { await monitor.StopAsync(); }
    }

    private static async Task CheckIdleClientAsync()
    {
        var handler = new AuctionFeedHandler(unknown: true);
        using var api = new AirgetlamClient(handler);
        var monitor = new ObservationMonitor(api, new Uri("http://fixture:8318"));
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loggedIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loggedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        monitor.Changed += () =>
        {
            if (monitor.Ground.Count == 0 && monitor.Status == "No characters currently detected.")
                (loggedIn.Task.IsCompleted ? loggedOut : idle).TrySetResult();
            if (monitor.Ground.Count == 1 && monitor.Items.InventoryWarnings.Count == 0)
                loggedIn.TrySetResult();
        };
        try
        {
            monitor.Start();
            await idle.Task.WaitAsync(TimeSpan.FromSeconds(7));
            Check(handler.InventoryRequests == 0 && !monitor.Summary.Contains("baseline", StringComparison.OrdinalIgnoreCase),
                "An idle capture endpoint must not load inventory or ask for a relog.");
            handler.SetIdle(false);
            await loggedIn.Task.WaitAsync(TimeSpan.FromSeconds(7));
            Check(handler.InventoryRequests > 0, "A newly identified character must load their inventory.");
            handler.SetIdle(true);
            await loggedOut.Task.WaitAsync(TimeSpan.FromSeconds(7));
            Check(!monitor.Summary.Contains("baseline", StringComparison.OrdinalIgnoreCase) && !monitor.Items.OrbRows().Any(),
                "Logging out should clear the retired character baseline and warning.");
        }
        finally { await monitor.StopAsync(); }
    }


    private sealed class SwitchingFeedHandler : HttpMessageHandler
    {
        private int current;
        public void Switch() => Interlocked.Exchange(ref current, 1);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            bool next = Volatile.Read(ref current) != 0;
            string owner = next ? "456" : "123";
            var now = DateTimeOffset.UtcNow;
            PrivateItem Gear(string id, uint level) => new()
            {
                EntityId = id, OwnerId = owner, Info = new() { ItemId = 100, ReforgeEquipment = ["ClothArmor"] },
                Upgrades = [new() { Type = 7, ReforgeId = 1, ReforgeLevel = level }]
            };
            object body = request.RequestUri!.AbsolutePath switch
            {
                "/api/v2/clients" => new { version = 2, clients = new[] { new { id = "capture", name = owner, character_id = owner } } },
                "/api/v2/players" => new[] { new PlayerIdentity { Id = "123", Name = "123",
                    ShineseekerOrbUsage = new() { AsOf = now, Total = 6, Reason = "Observed history only." } } },
                "/api/v2/state" => new { version = 2, client_id = "capture", active = true, server_time = now, ground_loot = Array.Empty<GroundItem>() },
                "/api/v2/players/123" or "/api/v2/players/456" => new PlayerIdentity { Id = owner, Name = owner, Race = 10001 },
                "/api/v2/inventory" => new InventorySnapshot { Version = 2, ClientId = "capture", CharacterId = owner,
                    ServerTime = now, Complete = true, Items = next ? [] : [Gear("900", 20)],
                    ShineseekerOrbUsage = new() { AsOf = now, Total = next ? 2UL : 6UL, Reason = "Observed history only." } },
                "/api/v2/events" => "",
                _ => throw new InvalidOperationException($"Unexpected fixture request: {request.RequestUri}")
            };
            HttpContent content = new StringContent(JsonSerializer.Serialize(body, SettingsStore.JsonOptions));
            if (request.RequestUri.AbsolutePath == "/api/v2/events")
            {
                content.Dispose();
                var entries = new List<ObservationEvent> { new() { Version = 2, ClientId = "capture", Kind = "ready", ObservedAt = now } };
                if (next)
                    entries.Add(new ObservationEvent { Version = 2, ClientId = "capture", Kind = "packet", Direction = "inbound",
                        Schema = "ItemNew", Acquisition = "ground_pickup", Status = "decoded", ObservedAt = now,
                        Data = JsonSerializer.SerializeToElement(Gear("901", 10), SettingsStore.JsonOptions) });
                var options = new JsonSerializerOptions(SettingsStore.JsonOptions)
                {
                    WriteIndented = false,
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
                };
                content = new StreamContent(new HeldEventStream(Encoding.UTF8.GetBytes(
                    string.Join("\n", entries.Select(e => JsonSerializer.Serialize(e, options))) + "\n")));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class AuctionFeedHandler(string? control = null, bool restoredComplete = true, string? foreignOwner = null,
        bool unknown = false, bool trade = false, bool stallProfile = false) : HttpMessageHandler
    {
        public TaskCompletionSource ProfileStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int inventoryReads;
        private volatile bool isIdle = unknown;
        public int InventoryRequests => Volatile.Read(ref inventoryReads);
        public void SetIdle(bool idle) => isIdle = idle;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var now = DateTimeOffset.UtcNow;
            if (stallProfile && request.RequestUri!.AbsolutePath is "/api/v2/players" or "/api/v2/players/123")
            {
                if (request.RequestUri.AbsolutePath.EndsWith("/123")) ProfileStarted.TrySetResult();
                return new TaskCompletionSource<HttpResponseMessage>().Task.WaitAsync(token);
            }
            bool idle = isIdle;
            int read = request.RequestUri!.AbsolutePath == "/api/v2/inventory" ? Interlocked.Increment(ref inventoryReads) : 0;
            bool complete = !idle && (read <= 1 || restoredComplete);
            string hostname = idle ? "client-four.example" : "";
            object body = request.RequestUri!.AbsolutePath switch
            {
                "/api/v2/catalog/reforges" => new ReforgeCatalog { Version = 1, Equipment = [], Effects = [] },
                "/api/v2/players" => Array.Empty<PlayerIdentity>(),
                "/api/v2/players/123" => new PlayerIdentity { Id = "123", Name = "123", Race = 10001 },
                "/api/v2/clients" => new { version = 2, clients = new[] { new {
                    id = "capture", name = idle ? "" : "Test character", character_id = idle ? "" : "123",
                    ip = idle ? "192.0.2.42" : "", hostname } } },
                "/api/v2/state" => new { version = 2, client_id = "capture", active = true, server_time = now, ground_loot = Array.Empty<GroundItem>() },
                "/api/v2/inventory" => new InventorySnapshot { Version = 2, ClientId = "capture", CharacterId = idle ? "" : "123",
                    ServerTime = now, Complete = complete, Reason = complete ? "" : "Login inventory baseline unavailable.", Items = [] },
                "/api/v2/events" => "",
                _ => throw new InvalidOperationException($"Unexpected fixture request: {request.RequestUri}")
            };
            HttpContent content = new StringContent(JsonSerializer.Serialize(body, SettingsStore.JsonOptions));
            if (request.RequestUri.AbsolutePath == "/api/v2/events")
            {
                content.Dispose();
                var options = new JsonSerializerOptions(SettingsStore.JsonOptions)
                {
                    WriteIndented = false,
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
                };
                var entries = new List<ObservationEvent>
                {
                    new() { Version = 2, ClientId = "capture", Kind = "ready", ObservedAt = now }
                };
                if (control != null)
                    entries.Add(new ObservationEvent { Version = 2, ClientId = "capture", Kind = control, ObservedAt = now,
                        Error = control == "gap" ? "Core processing queue overflowed." : "" });
                if (stallProfile) entries.Add(Trade("ItemAppears", new { entity_id="111", info=new { item_id=222 } }));
                if (!idle && trade)
                {
                    entries.Add(Trade("TradePartnerInfo", new { entity_id = "123", partner_id = "456" }));
                    entries.Add(Item("456", 300));
                    entries.Add(Trade("TradeComplete", new { entity_id = "123" }));
                }
                if (!idle) entries.AddRange([Item("0", 200), Item(foreignOwner ?? "123", 100)]);
                if (!idle && foreignOwner != null) entries.Add(Item("123", 101));
                ObservationEvent Trade(string schema, object data) => new()
                {
                    Version = 2, ClientId = "capture", Kind = "packet", Direction = "inbound",
                    Status = "decoded", Schema = schema, ObservedAt = now,
                    Data = JsonSerializer.SerializeToElement(data)
                };
                content = new StreamContent(new HeldEventStream(Encoding.UTF8.GetBytes(
                    string.Join("\n", entries.Select(e => JsonSerializer.Serialize(e, options))) + "\n")));
                ObservationEvent Item(string owner, uint id) => new()
                {
                    Version = 2, ClientId = "capture", Kind = "packet", Direction = "inbound", Status = "decoded",
                    Schema = "ItemNew", ObservedAt = now,
                    Data = JsonSerializer.SerializeToElement(new PrivateItem
                    {
                        EntityId = id.ToString(), OwnerId = owner, Info = new() { ItemId = id }
                    }, SettingsStore.JsonOptions)
                };
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class HeldEventStream(byte[] prefix) : System.IO.MemoryStream(prefix)
    {
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            int count = base.Read(buffer.Span);
            return count > 0 ? count : await new TaskCompletionSource<int>().Task.WaitAsync(token);
        }
    }
}
