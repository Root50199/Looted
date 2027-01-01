using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;
using System.Collections.Concurrent;

namespace Looted;

public sealed record ClientLoot(CaptureClient Client, GroundLootState? State, string Error);
public sealed record DiscoveryResult(IReadOnlyList<Uri> Addresses, IReadOnlyList<string> Errors);

public sealed class AirgetlamClient : IDisposable
{
    private readonly HttpClient http;
    private readonly ConcurrentDictionary<(Uri Origin, string Id), string> characterNames = new();

    public AirgetlamClient(HttpMessageHandler? handler = null)
    {
        http = handler == null ? new HttpClient() : new HttpClient(handler);
        http.Timeout = TimeSpan.FromSeconds(6);
        http.MaxResponseContentBufferSize = 32 << 20;
    }

    private async Task<T> GetAsync<T>(Uri origin, string path, CancellationToken token)
    {
        using var response = await http.GetAsync(new Uri(origin, path), token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        byte[] data = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        if (data.Length > 32 << 20) throw new InvalidDataException("Airgetlam response exceeds 32 MiB.");
        return JsonSerializer.Deserialize<T>(data, SettingsStore.JsonOptions)
            ?? throw new InvalidDataException("Airgetlam returned an empty JSON object.");
    }

    public async Task<string?> ItemNameAsync(Uri origin, uint id, CancellationToken token)
    {
        var data = await GetAsync<JsonElement>(origin, $"/api/v2/catalog/items/{id}", token).ConfigureAwait(false);
        return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("name", out var name)
            && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
    }

    public async Task<ReforgeCatalog> CatalogAsync(Uri origin, CancellationToken token)
    {
        var catalog = await GetAsync<ReforgeCatalog>(origin, "/api/v2/catalog/reforges", token).ConfigureAwait(false);
        if (catalog.Version != 1 || catalog.Effects is null || catalog.Equipment is null ||
            catalog.Equipment.Any(e => e is null || string.IsNullOrEmpty(e.Code) || e.Name is null) ||
            catalog.Effects.Any(e => e is null || e.Id == 0 || e.Code is null || e.Name is null || e.Equipment is null) ||
            catalog.Equipment.Select(e => e.Code).Distinct().Count() != catalog.Equipment.Count ||
            catalog.Effects.Select(e => e.Id).Distinct().Count() != catalog.Effects.Count)
            throw new InvalidDataException("Unsupported or incomplete Airgetlam reforge catalog.");
        return catalog;
    }

    public async Task<IReadOnlyList<ClientLoot>> LootAsync(Uri origin, CancellationToken token) =>
        await ReadGroundAsync(origin, await DiscoverClientsAsync(origin, token), token);

    internal async Task<IReadOnlyList<CaptureClient>> DiscoverClientsAsync(Uri origin, CancellationToken token)
    {
        var discovery = await GetAsync<ClientDiscovery>(origin, "/api/v2/clients", token).ConfigureAwait(false);
        if (discovery.Version != 2 || discovery.Clients is null || discovery.Clients.Count > 16 ||
            discovery.Clients.Any(c => c is null || string.IsNullOrEmpty(c.Id)) ||
            discovery.Clients.Select(c => c.Id).Distinct().Count() != discovery.Clients.Count)
            throw new InvalidDataException("Unsupported or incomplete Airgetlam client discovery.");
        return discovery.Clients;
    }

    internal async Task<IReadOnlyList<ClientLoot>> ReadGroundAsync(Uri origin, IReadOnlyList<CaptureClient> clients, CancellationToken token)
    {
        return await Task.WhenAll(clients.Select(async client =>
        {
            try
            {
                if (string.IsNullOrEmpty(client.Name) && !string.IsNullOrEmpty(client.CharacterId))
                    client.Name = await CharacterNameAsync(origin, client.CharacterId, token).ConfigureAwait(false);
                var state = await GetAsync<GroundLootState>(origin,
                    $"/api/v2/state?topics=loot&client={Uri.EscapeDataString(client.Id)}", token).ConfigureAwait(false);
                if (state.Version != 2 || state.ClientId != client.Id || state.GroundLoot is null ||
                    state.ServerTime == default || state.GroundLoot.Any(i => i is null || i.Info is null ||
                        (!string.IsNullOrEmpty(i.ClientId) && i.ClientId != client.Id)))
                    throw new InvalidDataException("Incomplete or mismatched loot snapshot.");
                if (state.UnavailableReason.Length > 0) state.GroundLoot.Clear();
                if (state.ShineseekerChests is { } chests &&
                    (chests.Unopened < 0 || chests.RarePending < 0 || chests.RarePending > chests.Unopened ||
                        chests.Unknown < 0 || string.IsNullOrWhiteSpace(chests.Reason)))
                    throw new InvalidDataException("Incomplete or invalid chest counts; update Airgetlam.");
                return new ClientLoot(client, state, "");
            }

            catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidDataException ||
                ex is OperationCanceledException && !token.IsCancellationRequested)
            {
                return new ClientLoot(client, null, ex.Message);
            }
        })).ConfigureAwait(false);
    }

    public async Task<InventorySnapshot> InventoryAsync(Uri origin, string clientId, CancellationToken token)
    {
        var snapshot = await GetAsync<InventorySnapshot>(origin,
            $"/api/v2/inventory?client={Uri.EscapeDataString(clientId)}", token).ConfigureAwait(false);
        if (snapshot.Version != 2 || snapshot.ClientId != clientId || snapshot.ServerTime == default ||
            snapshot.Items is null || snapshot.Reason is null ||
            snapshot.Complete && (!ulong.TryParse(snapshot.CharacterId, out ulong owner) || owner == 0) ||
            !snapshot.Complete && snapshot.Reason.Length == 0)
            throw new InvalidDataException("Unsupported or incomplete Airgetlam inventory baseline; update Airgetlam.");
        return snapshot;
    }

    public async Task<IReadOnlyList<PlayerIdentity>> OrbHistoryAsync(Uri origin, CancellationToken token)
    {
        var characters = await GetAsync<List<PlayerIdentity>>(origin, "/api/v2/players?orb_usage=true", token).ConfigureAwait(false);
        if (characters.Any(c => c is null || !ulong.TryParse(c.Id, out ulong owner) || owner == 0 ||
                c.Name is null || c.ShineseekerOrbUsage is not { Reason: not null } usage || usage.AsOf == default) ||
            characters.Select(c => c.Id).Distinct().Count() != characters.Count)
            throw new InvalidDataException("Incomplete character orb-use history; update Airgetlam.");
        return characters;
    }

    public async IAsyncEnumerable<ObservationEvent> ItemEventsAsync(Uri origin, string clientId,
        [EnumeratorCancellation] CancellationToken token)
    {
        const string inventory = "ItemNew,ItemUpdate,ItemRemove,ItemAmount,DungeonInfo,TradePartnerInfo,TradeInfo,TradeComplete,TradeCancelR";
        async Task<HttpResponseMessage> Subscribe(string schemas)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin,
                $"/api/v2/events?schemas={schemas}&client={Uri.EscapeDataString(clientId)}"));
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        }
        // Older public viewers reject the entire feed for one unsupported schema.
        var feed = await Subscribe(inventory + ",ItemAppears,EntitiesAppear").ConfigureAwait(false);
        if (feed.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
        {
            feed.Dispose();
            feed = await Subscribe(inventory).ConfigureAwait(false);
        }
        using var response = feed;
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(TimeSpan.FromSeconds(6));
            string? line;
            try { line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new IOException("Airgetlam item-stream heartbeat timed out."); }
            if (line is null) break;
            if (line.Length > 2 << 20) throw new InvalidDataException("Item event exceeds 2 MiB.");
            var entry = JsonSerializer.Deserialize<ObservationEvent>(line, SettingsStore.JsonOptions)
                ?? throw new InvalidDataException("Empty item event.");
            if (entry.Version != 2 || entry.ClientId != clientId || entry.ObservedAt == default)
                throw new InvalidDataException("Unsupported or mismatched item event.");
            if (entry.Kind == "overflow") throw new InvalidDataException(entry.Error);
            yield return entry;
        }
        throw new IOException("Airgetlam item stream ended; observations may have been missed.");
    }

    public async Task<string> CharacterNameAsync(Uri origin, string characterId, CancellationToken token)
    {
        if (characterNames.TryGetValue((origin, characterId), out string? name)) return name;
        PlayerIdentity identity;
        try { identity = await CharacterIdentityAsync(origin, characterId, token).ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // A newly discovered client can precede its profile. Retry on the next poll.
            return string.Empty;
        }
        if (identity.Name.Length > 0) characterNames[(origin, characterId)] = identity.Name;
        return identity.Name;
    }

    public async Task<PlayerIdentity> CharacterIdentityAsync(Uri origin, string characterId, CancellationToken token)
    {
        var identity = await GetAsync<PlayerIdentity>(origin, $"/api/v2/players/{Uri.EscapeDataString(characterId)}", token).ConfigureAwait(false);
        if (identity.Id != characterId || identity.Name is null)
            throw new InvalidDataException("Mismatched or incomplete character identity.");
        return identity;
    }

    public static async Task<DiscoveryResult> DiscoverAsync(CancellationToken token)
    {
        List<Uri> addresses = [];
        List<string> errors = [];
        var interfaces = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback);
        foreach (var adapter in interfaces)
        {
            foreach (var local in adapter.GetIPProperties().UnicastAddresses.Where(a =>
                a.Address.AddressFamily == AddressFamily.InterNetwork && a.IPv4Mask != null &&
                !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal)))
            {
                try
                {
                    using var socket = new UdpClient(new IPEndPoint(local.Address, 0)) { EnableBroadcast = true };
                    byte[] ip = local.Address.GetAddressBytes(), mask = local.IPv4Mask.GetAddressBytes();
                    var broadcast = new IPAddress(ip.Select((b, i) => (byte)(b | ~mask[i])).ToArray());
                    await socket.SendAsync(Encoding.ASCII.GetBytes("AIRGETLAM_DISCOVER_V2"), new IPEndPoint(broadcast, 8318), token);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(1.5));
                    try
                    {
                        while (true)
                        {
                            var reply = await socket.ReceiveAsync(timeout.Token);
                            const string prefix = "AIRGETLAM_SERVICE_V2 ";
                            string text = Encoding.ASCII.GetString(reply.Buffer);
                            if (reply.RemoteEndPoint.Port == 8318 && reply.Buffer.Length <= 64 && text.StartsWith(prefix, StringComparison.Ordinal) &&
                                int.TryParse(text.AsSpan(prefix.Length), out int port) && port is > 0 and <= 65535)
                                addresses.Add(new UriBuilder("http", reply.RemoteEndPoint.Address.ToString(), port).Uri);
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                }
                catch (SocketException ex)
                {
                    errors.Add($"{adapter.Name}: {ex.Message}");
                }
            }
        }
        return new DiscoveryResult(addresses.Distinct().ToArray(), errors);
    }

    public void Dispose() => http.Dispose();
}
