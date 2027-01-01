using System.IO;
using System.Threading.Channels;
using System.Net.Http;
using System.Text.Json;

namespace Looted;

public sealed class ObservationMonitor(AirgetlamClient api, Uri origin)
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, (CancellationTokenSource Stop, Task Task)> feeds = [];
    private readonly Dictionary<string, string> feedErrors = [];
    private readonly Dictionary<string, CaptureClient> clients = [];
    private Task? running;
    public string OrbUsageStatus { get; private set; } = "Loading remembered characters...";
    internal Uri Origin => origin;
    public ItemTracking Items { get; } = new();
    public IReadOnlyList<ClientLoot> Ground { get; private set; } = [];
    public string Status { get; private set; } = "Connecting...";
    public bool HasWarnings => Ground.Count == 0 || feedErrors.Count > 0 || Items.HistoryLimited || Items.InventoryWarnings.Count > 0 ||
        Ground.Any(s => s.Error.Length > 0 || s.State is null || s.State.UnavailableReason.Length > 0 || s.State.GroundLootTruncated);
    public event Action? Changed;
    public event Action<CaptureClient, ObservationEvent>? GroundAppeared;
    internal event Action? GroundChanged;
    internal bool GroundVisible { get; set; }
    internal long OrbRevision { get; private set; }
    internal long GearRevision { get; private set; }
    public void Start() => running ??= Task.WhenAll(RunAsync(), ReadHistoryAsync());

    private async Task ReadHistoryAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                try
                {
                    Items.ApplyOrbHistory(await api.OrbHistoryAsync(origin, lifetime.Token));
                    OrbUsageStatus = "";
                }
                catch (Exception ex) when (Expected(ex, lifetime.Token))
                {
                    Companion.CompanionErrorTrace.Report("orb-history", ex);
                    OrbUsageStatus = $"Remembered orb-use history unavailable: {ex.Message} Retrying.";
                }
                OrbRevision++;
                Changed?.Invoke();
                await Task.Delay(TimeSpan.FromSeconds(30), lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private async Task RunAsync()
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                try
                {
                    var discovered = (await api.DiscoverClientsAsync(origin, lifetime.Token))
                        .Where(c => HasCharacter(c.CharacterId)).ToArray();
                    var ids = discovered.Select(c => c.Id).ToHashSet();
                    if (!ids.SetEquals(clients.Keys))
                    {
                        OrbRevision++;
                        GearRevision++;
                    }
                    foreach (string removed in feeds.Keys.Where(id => !ids.Contains(id)).ToArray())
                    {
                        var feed = feeds[removed];
                        feed.Stop.Cancel();
                        await feed.Task;
                        feed.Stop.Dispose();
                        feeds.Remove(removed);
                        feedErrors.Remove(removed);
                        clients.Remove(removed);
                        Items.ForgetInventoryBaseline(removed);
                    }
                    // Subscribe as soon as discovery completes, before slow state or name reads.
                    foreach (var client in discovered)
                    {
                        if (clients.TryGetValue(client.Id, out var previous) &&
                            previous.CharacterId != client.CharacterId &&
                            feeds.TryGetValue(client.Id, out var oldFeed))
                        {
                            OrbRevision++;
                            GearRevision++;
                            Items.InvalidateInventory(client.Id, "Character changed; refreshing Airgetlam's inventory baseline.");
                            oldFeed.Stop.Cancel();
                            await oldFeed.Task;
                            oldFeed.Stop.Dispose();
                            feeds.Remove(client.Id);
                        }
                        clients[client.Id] = client;
                        Items.UpdateClient(client);
                        if (!feeds.ContainsKey(client.Id))
                        {
                            var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                            feeds[client.Id] = (stop, WatchAsync(client.Id, stop.Token));
                        }
                    }
                    bool hadObservations = Ground.Count != 0;
                    Ground = await api.ReadGroundAsync(origin, discovered, lifetime.Token);
                    if (hadObservations != (Ground.Count != 0)) { GearRevision++; OrbRevision++; }
                    foreach (var snapshot in Ground) Items.ObserveGround(snapshot);
                    Status = Ground.Count == 0 ? "No characters currently detected." : $"Tracking {Ground.Count} clients. Updated {DateTime.Now:MM/dd/yy h:mm:ss tt}.";
                    var warnings = Ground.Select(s => s.Error.Length > 0 ? $"{s.Client.Label}: {s.Error}"
                        : s.State?.UnavailableReason is { Length: > 0 } reason ? $"{s.Client.Label}: {reason}" : "")
                        .Where(s => s.Length > 0);
                    if (warnings.Any()) Status += "\n" + string.Join("\n", warnings);
                }
                catch (Exception ex) when (Expected(ex, lifetime.Token))
                {
                    Companion.CompanionErrorTrace.Report("loot-observations", ex);
                    if (Ground.Count != 0) { GearRevision++; OrbRevision++; }
                    Ground = [];
                    Status = $"Observations unavailable: {ex.Message}. Retrying; history is not current inventory.";
                }
                GroundChanged?.Invoke();
                Changed?.Invoke();
                await Task.Delay(GroundVisible ? 500 : 2000, lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    public string Summary => Status +
        (Ground.Count == 0 || Items.InventoryWarnings.Count == 0 ? "" : "\n" + string.Join("\n", Items.InventoryWarnings)) +
        (feedErrors.Count == 0 ? "" : "\n" + string.Join("\n", feedErrors.Values)) +
        (Items.HistoryLimited ? "\nHistory limit reached: keeping 500 acquisitions and 1,000 recently seen item types." : "");

    private async Task RefreshInventoryAsync(string id, CancellationToken token)
    {
        var inventory = await api.InventoryAsync(origin, id, token);
        if (!HasCharacter(inventory.CharacterId))
        {
            OrbRevision++;
            GearRevision++;
            Items.ForgetInventoryBaseline(id);
            feedErrors.Remove(id);
            return;
        }
        var client = clients[id];
        if (client.CharacterId != inventory.CharacterId)
        {
            client = new CaptureClient { Id = id, Ip = client.Ip, Hostname = client.Hostname, CharacterId = inventory.CharacterId };
            client.Name = await api.CharacterNameAsync(origin, client.CharacterId, token);
            clients[id] = client;
        }
        uint race = 0;
        if (!string.IsNullOrEmpty(inventory.CharacterId))
        {
            try
            {
                var profile = await api.CharacterIdentityAsync(origin, inventory.CharacterId, token);
                race = profile.Race;
                if (profile.Name.Length > 0) client.Name = profile.Name;
            }
            catch (Exception ex) when (Expected(ex, token))
            {
                // Missing appearance metadata leaves ordinary inventory scoring available.
            }
        }
        Items.ApplyInventory(client, inventory, race);
        feedErrors.Remove(id);
    }

    // Drain appearances independently. Keep state-changing events ordered and bounded.
    private async IAsyncEnumerable<ObservationEvent> OrderedEvents(string id,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var queue = Channel.CreateBounded<ObservationEvent>(new BoundedChannelOptions(512)
            { SingleReader = true, SingleWriter = true });
        async Task Pump()
        {
            try
            {
                await foreach (var entry in api.ItemEventsAsync(origin, id, stop.Token))
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (entry.Schema is "ItemAppears" or "EntitiesAppear")
                    {
                        if (!token.IsCancellationRequested && entry.Kind == "packet" && entry.Direction == "inbound" &&
                            entry.Status == "decoded" && clients.TryGetValue(id, out var observer))
                            GroundAppeared?.Invoke(observer, entry);
                        continue;
                    }
                    if (entry.Kind != "heartbeat") await queue.Writer.WriteAsync(entry, stop.Token);
                }
                queue.Writer.TryComplete();
            }
            catch (Exception ex) { queue.Writer.TryComplete(ex); }
        }
        var pump = Pump();
        try
        {
            await foreach (var entry in queue.Reader.ReadAllAsync(token))
            {
                token.ThrowIfCancellationRequested();
                yield return entry;
            }
        }
        finally { stop.Cancel(); await pump; }
    }

    private async Task WatchAsync(string id, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    (string Owner, string Partner, ulong Session)? trade = null;
                    await foreach (var entry in OrderedEvents(id, token))
                    {
                        if (entry.Kind is "ready" or "gap" or "capture_stopped" or "capture_started" ||
                            entry.Schema is "DungeonInfo" or "TradeComplete" or "TradeCancelR")
                            trade = null;
                        if (entry.Schema is "TradePartnerInfo" or "TradeInfo")
                        {
                            trade = null;
                            string owner = clients[id].CharacterId;
                            if (entry.Kind == "packet" && entry.Direction == "inbound" &&
                                entry.Status == "decoded" && entry.Unread == 0 &&
                                entry.Data.ValueKind == JsonValueKind.Object &&
                                entry.Data.TryGetProperty("entity_id", out var actor) && actor.ValueKind == JsonValueKind.String &&
                                actor.GetString() == owner &&
                                entry.Data.TryGetProperty("partner_id", out var partner) && partner.ValueKind == JsonValueKind.String &&
                                partner.GetString() is { } partnerId && ulong.TryParse(partnerId, out ulong numericId) &&
                                numericId != 0 && partnerId != owner)
                                trade = (owner, partnerId, entry.Session);
                            continue;
                        }
                        if (entry.Kind is "ready" or "inventory" || entry.Schema == "DungeonInfo")
                        {
                            await RefreshInventoryAsync(id, token);
                        }
                        else if (entry.Kind is "gap" or "capture_stopped" or "capture_started")
                        {
                            Items.InvalidateInventory(id, "Capture changed; refreshing Airgetlam's inventory baseline.");
                            await RefreshInventoryAsync(id, token);
                        }
                        else
                        {
                            var client = clients[id];
                            if ((entry.Schema is "ItemNew" or "ItemUpdate") && entry.Kind == "packet" && entry.Status == "decoded" &&
                                entry.Data.Deserialize<PrivateItem>(SettingsStore.JsonOptions) is { } item)
                            {
                                if (item.OwnerId is not ("" or "0") && item.OwnerClass is "" or "character" &&
                                    client.CharacterId != item.OwnerId)
                                {
                                    // Drops can announce another character's item on this stream.
                                    // Only Airgetlam's inventory can confirm a character switch.
                                    bool foreignObservation = entry.Direction == "inbound" && entry.Unread == 0 &&
                                        entry.Acquisition.Length == 0 && ulong.TryParse(item.OwnerId, out ulong ownerId) && ownerId != 0;
                                    if (foreignObservation && (trade == (client.CharacterId, item.OwnerId, entry.Session) ||
                                        clients.Values.Any(other => other.Id != id && other.CharacterId == item.OwnerId)))
                                        continue;
                                    trade = null;
                                    string previousOwner = client.CharacterId;
                                    await RefreshInventoryAsync(id, token);
                                    client = clients[id];
                                    if (foreignObservation && client.CharacterId == previousOwner)
                                        continue;
                                }
                                if (string.IsNullOrEmpty(client.Name) && !string.IsNullOrEmpty(client.CharacterId))
                                    client.Name = await api.CharacterNameAsync(origin, client.CharacterId, token);
                                clients[id] = client;
                            }
                            Items.ObserveItem(client, entry);
                        }
                        if (entry.Kind != "heartbeat") Changed?.Invoke();
                    }
                }
                catch (Exception ex) when (Expected(ex, token))
                {
                    Companion.CompanionErrorTrace.Report("inventory-feed", ex, $"Capture client {id}");
                    Items.InvalidateInventory(id, "Connection interrupted; inventory comparison paused until refreshed.");
                    GearRevision++;
                    OrbRevision++;
                    feedErrors[id] = $"{clients[id].Label}: {ex.Message}. Retrying; acquisitions may have been missed.";
                    Changed?.Invoke();
                }
                await Task.Delay(TimeSpan.FromSeconds(2), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal static ClientLoot[] CharacterSnapshots(IEnumerable<ClientLoot> observed) =>
        observed.Where(snapshot => HasCharacter(snapshot.Client.CharacterId)).ToArray();

    private static bool HasCharacter(string? id) => !string.IsNullOrEmpty(id) && id != "0";

    private static bool Expected(Exception ex, CancellationToken token) =>
        ex is HttpRequestException or JsonException or IOException or InvalidDataException ||
        ex is OperationCanceledException && !token.IsCancellationRequested;

    public async Task StopAsync()
    {
        lifetime.Cancel();
        if (running != null) await running;
        await Task.WhenAll(feeds.Values.Select(f => f.Task));
        foreach (var feed in feeds.Values) feed.Stop.Dispose();
        lifetime.Dispose();
    }
}
