using Looted;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Contains("--check-locked"))
{
    using var service = new AirgetlamClient();
    var origin = new Uri("http://127.0.0.1:18317");
    var tracking = new ItemTracking();
    var preferences = new SettingsStore(SettingsStore.DefaultPath()).Load();
    var catalog = await service.CatalogAsync(origin, default);
    var lockedItems = new HashSet<(string,string)>();
    int scanned = 0;
    foreach (var snapshot in await service.LootAsync(origin, default))
    {
        var inventory = await service.InventoryAsync(origin,snapshot.Client.Id,default);
        if (string.IsNullOrEmpty(inventory.CharacterId)) continue;
        var identity = await service.CharacterIdentityAsync(origin,inventory.CharacterId,default);
        tracking.ApplyInventory(snapshot.Client,inventory,identity.Race);
        foreach (var part in inventory.Items.Where(i => i.DungeonLoot is {Locked:true}))
            lockedItems.Add((part.OwnerId,part.EntityId));
        if (inventory.Complete) scanned++;
    }
    var watch = System.Diagnostics.Stopwatch.StartNew();
    var results = tracking.Evaluate(preferences,catalog,out var issues);
    Console.WriteLine($"Complete {scanned}, locked {lockedItems.Count}, red {results.Count(r=>r.IsDiscard)}, locked red {results.Count(r=>r.IsDiscard && lockedItems.Contains((r.CharacterId,r.EntityId)))}, locked gold {results.Count(r=>r.IsHighlighted && lockedItems.Contains((r.CharacterId,r.EntityId)))}, errors {issues.Distinct().Count()}, ms {watch.ElapsedMilliseconds}");
    foreach (var msg in issues.Distinct().Take(5)) Console.WriteLine(msg);
    foreach (var r in results.Where(r=>r.IsDiscard).Take(4)) Console.WriteLine($"{r.Character} {r.Name} {r.Profile}");
    return;
}

int checks = 0;
void Check(bool condition, string message)
{
    checks++;
    if (!condition) throw new InvalidOperationException(message);
}
void CheckRequests(List<string> requests, int count, string expected)
{
    var unexpected = requests.FirstOrDefault(q => q != expected);
    Check(requests.Count == count && unexpected == null,
        $"Expected {count} requests to {expected}, saw {requests.Count}. Unexpected request: {unexpected}");
}

async Task CheckValidation(Task operation, bool shouldReject, string scenario)
{
    bool rejected = false;
    try { await operation; }
    catch (InvalidDataException) { rejected = true; }
    Check(rejected == shouldReject, $"{scenario}: expected rejection = {shouldReject}.");
}

async Task CheckReady(IAsyncEnumerable<ObservationEvent> stream, string message)
{
    await using var events = stream.GetAsyncEnumerator();
    Check(await events.MoveNextAsync() && events.Current.Kind == "ready", message);
}

void Invalid(Action action, string message)
{
    bool rejected = false;
    try { action(); }
    catch (InvalidDataException) { rejected = true; }
    Check(rejected, message);
}

using (var names = new AirgetlamClient(new FixtureHandler(request =>
    request.RequestUri?.AbsolutePath == "/api/v2/catalog/items/85254"
        ? """{"name":"Briogh Crystals of Challenge"}""" : "{}")))
{
    var origin = new Uri("http://localhost:8318");
    Check(await names.ItemNameAsync(origin, 85254, default) == "Briogh Crystals of Challenge", "Rule item name");
    Check(await names.ItemNameAsync(origin, 1, default) == null, "Old catalog without names");
}

string scratch = Path.Combine(Path.GetTempPath(), $"looted-native-checks-{Guid.NewGuid():N}");
Directory.CreateDirectory(scratch);
try
{
    string path = Path.Combine(scratch, "settings.json");
    const string legacy = """
        {"version":2,"airgetlam_url":"http://127.0.0.1:8318","slots":["Head","Body"],
         "preferences":{"Head":{"shared":{"12":{"importance":4,"only_score_if_paired":false,"multipliers":[1,2],"future":"keep"}},"equipment:Helm":{"12":{"importance":1}}},
         "Body":{"shared":{"12":{"importance":2,"only_score_at_max_rank":true}}}},
         "ignored_item_ids":[1002,1001],"highlights":{"masterwork":false,"figures":true}}
        """;
    var freshStore = new SettingsStore(path);
    var fresh = freshStore.Load();
    Check(fresh.Preferences["Main Hand"]["equipment:Staff"].Count == 6 &&
        fresh.IgnoredGearEntities.Count == 0 && fresh.HighlightedItemIds.Count == 0 &&
        fresh.IgnoredItemIds.Count == 0, "Only reforge priorities are seeded.");
    fresh.Preferences.Clear();
    freshStore.Save(fresh);
    Check(freshStore.Load().Preferences.Count == 0, "An intentionally cleared profile stays empty.");
    File.WriteAllText(path, legacy);
    var store = new SettingsStore(path);
    var settings = store.Load();
    Check(settings.Version == 3, "Legacy settings migrate to version 3.");
    Check(!Reforges.PairedOnly(settings.Preferences["Head"]["shared"][12], 12), "Explicit unchecked default survives migration.");
    Check(Reforges.PairedOnly(settings.Preferences["Body"]["shared"][12], 12), "Missing pairing field retains Protection default.");
    Check(settings.Preferences["Body"]["shared"][12].OnlyScoreAtMaxRank && !settings.Preferences["Head"]["shared"][12].OnlyScoreAtMaxRank,
        "Max-rank flags remain independent by slot.");
    store.Save(settings);
    Check(File.ReadAllText(path + ".before-native.bak") == legacy, "First native save preserves original file backup.");
    var savedJson = File.ReadAllText(path);
    Check(!savedJson.Contains("multipliers") && savedJson.Contains("\"future\": \"keep\""),
        "Obsolete multipliers are removed without discarding unknown preference fields.");
    var restored = store.Load();
    Check(restored.Highlights is { Masterwork: false, Figures: true } &&
        restored.IgnoredItemIds.SequenceEqual(new uint[] { 1001, 1002 }), "Saved ignores and highlights survive round trip.");
    Check(restored.Preferences["Head"]["shared"][12].Importance == 4 &&
        restored.Preferences["Head"]["equipment:Helm"][12].Importance == 1 &&
        restored.Preferences["Body"]["shared"][12].Importance == 2, "Same effect retains independent sublist and slot priorities.");
    byte[] valid = File.ReadAllBytes(path);
    settings.Slots.Add("head");
    Invalid(() => store.Save(settings), "Invalid duplicate slots are rejected.");
    Check(File.ReadAllBytes(path).SequenceEqual(valid), "Rejected save cannot replace existing preferences.");
    Invalid(() => SettingsStore.ValidateOrigin("http://server/with/path"), "Origin paths are rejected.");

    var maxima = new Dictionary<uint, uint> { [1] = 20, [2] = 10, [7] = 20, [12] = 20 };
    double Score(GearLine[] lines, Dictionary<uint, Preference> prefs, bool legacyDuplicates = false) =>
        Reforges.Score(lines, prefs, maxima, legacyDuplicates);
    Check(Score([new(1, 10), new(2, 5)], new() { [1] = new() { Importance = 3 }, [2] = new() { Importance = 4 } }) == 3,
        "Distinct line scores multiply.");
    Check(Score([new(1, 10), new(2, 5)], new() { [1] = new() { Importance = 3 } }) == 1.5,
        "An unrelated zero-importance line cannot erase a desired reforge's positive score.");
    Check(Score([new(12, 20)], new() { [12] = new() { Importance = 4 } }) == 0, "Protection alone does not score.");
    Check(Score([new(12, 20), new(7, 20)], new() { [12] = new() { Importance = 4 }, [7] = new() { Importance = 3 } }) == 0,
        "Two conditional lines cannot qualify one another.");
    var conditional = new Dictionary<uint, Preference> { [1] = new() { Importance = 4, OnlyScoreAtMaxRank = true }, [12] = new() { Importance = 3 } };
    Check(Score([new(1, 19), new(12, 20)], conditional) == 0, "Below-max anchor cannot qualify paired line.");
    Check(Score([new(1, 20), new(12, 20)], conditional) == 12, "Normal maximum qualifies without limit break.");
    Check(Math.Abs(Score([new(1, 21)], conditional) - 4.2) < 1e-12, "Above normal maximum also qualifies.");
    Check(Score([new(1, 19), new(2, 10)], new() { [1] = conditional[1], [2] = new() { Importance = 3 } }) == 3,
        "Excluded line is skipped, not multiplied as zero.");
    Invalid(() => Score([new(1, 10), new(1, 20)], conditional), "Nonlegacy duplicates rejected.");
    Check(Score([new(1, 20), new(1, 20)], conditional, true) == 16, "Legacy duplicate scoring preserved.");
    Invalid(() => Reforges.Score([new(1, 1)], new Dictionary<uint, Preference>(), new Dictionary<uint, uint>()),
        "Missing maximum is an explicit error.");

    var fixtureCatalog = new ReforgeCatalog
    {
        Version = 1,
        Equipment = [
            new() { Code = "ClothArmor", Name = "Clothing", FeatureEnabled = true },
            new() { Code = "ClothArmorComm", Name = "Commerce Outfit", FeatureEnabled = true }
        ],
        Effects = [
            new() { Id = 12, FeatureEnabled = true },
            new() { Id = 1013, FeatureEnabled = true, BaseMaxLevel = 20, Equipment = ["ClothArmorComm"] }
        ]
    };
    var body = Reforges.Lists(fixtureCatalog, "Body");
    Check(body[0].Id == "shared" && body[0].Effects.Single().Id == 12, "Shared effects remain first.");
    Check(body.Single(l => l.Id == "equipment:ClothArmorComm").Effects.Single().Id == 1013 &&
        body.Single(l => l.Id == "equipment:ClothArmor").Effects.Count == 0, "Commerce-only effect remains separate.");

    var lootQueries = new List<string>();
    string[] states = [ "healthy", "missing-name", "removed", "degraded", "stopped", "identity-conflict", "capture-error", "mismatched", "unsupported", "bad-chests", "error"];
    foreach (string stateKind in states)
    {
        using var api = new AirgetlamClient(new FixtureHandler(request =>
        {
            if (stateKind == "missing-name" && request.RequestUri?.AbsolutePath == "/api/v2/players/123")
                throw new HttpRequestException("Missing", null, System.Net.HttpStatusCode.NotFound);
            if (stateKind == "missing-name" && request.RequestUri?.AbsolutePath == "/api/v2/clients")
                return """{"version":2,"clients":[{"id":"client|192.0.2.1","character_id":"123","name":""}]}""";
            if (request.RequestUri?.AbsolutePath == "/api/v2/clients")
                return """{"version":2,"clients":[{"id":"client|192.0.2.1","name":"Character"}]}""";
            lootQueries.Add(request.RequestUri!.PathAndQuery);
            if (stateKind == "error") throw new HttpRequestException("test outage");
            string item = """[{"entity_id":"9007199254740993","client_id":"client|192.0.2.1","info":{"item_id":4001,"amount":2}}]""";
            return JsonSerializer.Serialize(new
            {
                version = stateKind == "unsupported" ? 1 : 2,
                client_id = stateKind == "mismatched" ? "another client" : "client|192.0.2.1",
                active = stateKind != "stopped",
                degraded = stateKind == "degraded",
                identity_conflict = stateKind == "identity-conflict",
                capture_error = stateKind == "capture-error" ? "Capture fixture failure" : "",
                server_time = DateTimeOffset.UtcNow,
                shineseeker_chests = new { active = true, unopened = stateKind == "bad-chests" ? -1 : 3,
                    rare_pending = 1, unknown = 0, reason = "Observed visible chests only." },
                ground_loot = JsonNode.Parse(stateKind == "removed" ? "[]" : item)
            });
        }));
        var result = (await api.LootAsync(new Uri("http://localhost:8318"), CancellationToken.None)).Single();
        if (stateKind is "healthy" or "missing-name")
            Check(result.State?.GroundLoot.Single().EntityId == "9007199254740993" &&
                result.State.ShineseekerChests is { Active: true, Unopened: 3, RarePending: 1 },
                "Ground entity identity and per-client chest counts survive the API contract.");
        else
            Check(result.State?.GroundLoot.Count is null or 0, $"{stateKind} cannot display stale floor items.");
        if (stateKind is "error" or "mismatched" or "unsupported" or "bad-chests") Check(result.Error.Length > 0, $"{stateKind} surfaces an explicit error.");
    }

    CheckRequests(lootQueries, states.Length, "/api/v2/state?topics=loot&client=client%7C192.0.2.1");

    foreach (string invalidCatalog in new[]
    {
        """{"version":1,"effects":[{"id":12},{"id":12}],"equipment":[]}""",
        """{"version":1,"effects":[],"equipment":[{"code":"Helm"},{"code":"Helm"}]}""",
        """{"version":1,"effects":[],"equipment":[{"code":null}]}"""
    })
    {
        using var api = new AirgetlamClient(new FixtureHandler(_ => invalidCatalog));
        await CheckValidation(api.CatalogAsync(new Uri("http://localhost:8318"), CancellationToken.None),
            true, $"Malformed catalog {invalidCatalog}");
    }

    var floorA = new GroundRow("capture-a", "Character A", "Same item type", 2, 4001, "1: 20, 30",
        "9007199254740993", true, false);
    var floorB = floorA with { ClientId = "capture-b", Character = "Character B" };
    var separateDrop = floorA with { EntityId = "9007199254740994" };
    var condensedFloor = GroundRow.Condense([floorB, floorA, floorA, separateDrop]);
    Check(condensedFloor.Count == 2 && condensedFloor[0].Character == "Character A, Character B" &&
        condensedFloor[0].Quantity == 2 && condensedFloor[0].IsHighlighted,
        "Multi-character sightings become one row per exact entity, without double-counting quantity or observer names.");
    Check(GroundRow.Condense(new[] { floorB, floorA }.Where(r => r.ClientId == "capture-b")).Single().Character == "Character B",
        "Character filtering before condensation still shows only items visible to the selected character.");
    Check(GroundRow.Condense([floorA with { EntityId = "" }, floorB with { EntityId = "" }]).Count == 2,
        "Items without a usable entity ID cannot be assumed to be the same dropped item.");

    var tracking = new ItemTracking();
    var characterA = new CaptureClient { Id = "capture-a", CharacterId = "9007199254740993", Name = "Character A" };
    var orbTracker = new ItemTracking();
    var orbTime = DateTimeOffset.UtcNow;
    PrivateItem Orb(string entity, uint id, ushort amount, string kind) => new()
    {
        EntityId = entity, OwnerId = characterA.CharacterId, ShineseekerOrb = kind,
        Info = new GroundItemInfo { ItemId = id, Amount = amount }
    };
    orbTracker.ApplyInventory(characterA, new InventorySnapshot
    {
        Version = 2, ClientId = characterA.Id, CharacterId = characterA.CharacterId, ServerTime = orbTime,
        Complete = true, AmountsComplete = true,
        Items = [Orb("11", 5120169, 2, "tradable_untagged"), Orb("12", 5120169, 1, "tradable_owner_tagged"),
            Orb("13", 5120168, 3, "untradable"), Orb("14", 5120174, 10, "untradable"),
            Orb("15", 5120999, 4, "unknown")]
    });
    Check(orbTracker.OrbRows().Single() is { Tradable: "3+", Untradable: "13+", Status: "4 orb(s) have unknown tradeability." },
        "Orb counts combine both untradable variants while identifying unknown tradeability.");
    var sampleOrbs = new ItemTracking();
    List<PrivateItem> OrbStacks() =>
        [Orb("21", 5120169, 1, "tradable_untagged"), Orb("22", 5120168, 2, "untradable"),
         Orb("23", 5120174, 10, "untradable")];
    sampleOrbs.ApplyInventory(characterA, new InventorySnapshot
    {
        ClientId = characterA.Id, CharacterId = characterA.CharacterId, ServerTime = orbTime,
        Complete = true, AmountsComplete = true,
        Items = OrbStacks()
    });
    var carried = sampleOrbs.OrbRows().Single();
    Check(carried is { Tradable: "1", Untradable: "12", Status: "", HasTradableOrbs: true },
        "Known stacks combine both untradable variants and allow a positive tradable count to flash.");
    Check(carried is { Used: "N/A", UsageStatus.Length: > 0 },
        "Missing producer support does not look like zero lifetime use.");
    var zeroOrbs = new ItemTracking();
    var verifiedAt = DateTimeOffset.UtcNow;
    var secondPath = new CaptureClient { Id = "other-sample-path", CharacterId = characterA.CharacterId, Name = characterA.Name };
    zeroOrbs.ApplyInventory(characterA, new InventorySnapshot
    {
        ClientId = characterA.Id, CharacterId = characterA.CharacterId, ServerTime = verifiedAt,
        Complete = true, AmountsComplete = true, Items = []
    });
    zeroOrbs.ApplyInventory(secondPath, new InventorySnapshot
    {
        ClientId = secondPath.Id, CharacterId = secondPath.CharacterId, ServerTime = verifiedAt.AddSeconds(1),
        Complete = true, AmountsComplete = false, Reason = "Using last-known inventory.", Items = []
    });
    Check(zeroOrbs.OrbRows().Single() is { Tradable: "0", Untradable: "0", Status: "" },
        "A second capture path with retained inventory cannot hide verified zero orb counts.");
    zeroOrbs.InvalidateInventory(characterA.Id, "Capture interrupted");
    Check(zeroOrbs.OrbRows().Single() is { Tradable: "0", Untradable: "0", HasTradableOrbs: false, Status.Length: > 0 },
        "Retained counts display without tildes and keep their verification status.");
    sampleOrbs.ApplyInventory(characterA, new InventorySnapshot
    {
        ClientId = characterA.Id, CharacterId = characterA.CharacterId, ServerTime = orbTime.AddMilliseconds(1),
        Complete = true, AmountsComplete = true,
        Items = OrbStacks(),
        ShineseekerOrbUsage = new() { Total = 54, UnknownEntries = 1, Since = orbTime,
            Reason = "Observed history only." }
    });
    var withHistory = sampleOrbs.OrbRows().Single();
    Check(withHistory is { Used: "54", Tradable: "1", Untradable: "12" } &&
        withHistory.Details.Contains("1 entries have unverified"),
        "Observed use totals and excluded uncertain entries remain separate from carried orbs.");
    var rememberedOrbs = new ItemTracking();
    var reusedClient = new CaptureClient { Id = characterA.Id, CharacterId = "9007199254740995", Name = characterA.Name };
    rememberedOrbs.ApplyInventory(characterA, new InventorySnapshot
    {
        ClientId = characterA.Id, CharacterId = characterA.CharacterId, ServerTime = orbTime, Items = [],
        ShineseekerOrbUsage = new() { AsOf = orbTime, Total = 6, Reason = "Observed history only." }
    });
    rememberedOrbs.ApplyInventory(reusedClient, new InventorySnapshot
    {
        ClientId = reusedClient.Id, CharacterId = reusedClient.CharacterId, ServerTime = orbTime.AddSeconds(1), Items = [],
        ShineseekerOrbUsage = new() { AsOf = orbTime.AddSeconds(1), Total = 2, Reason = "Observed history only." }
    });
    Check(rememberedOrbs.OrbUseRows().Count == 2 &&
        rememberedOrbs.OrbUseRows().Single(r => r.CharacterId == characterA.CharacterId).Used == "6" &&
        rememberedOrbs.OrbUseRows().Single(r => r.CharacterId == reusedClient.CharacterId).Used == "2",
        "Two characters using the same client and display name keep distinct remembered usage rows.");
    PlayerIdentity[] savedOrbHistory =
    [
        new() { Id = characterA.CharacterId, Name = characterA.Name,
            ShineseekerOrbUsage = new() { AsOf = orbTime.AddSeconds(3), Total = 7, Reason = "Observed history only." } },
        new() { Id = reusedClient.CharacterId, Name = reusedClient.Name,
            ShineseekerOrbUsage = new() { AsOf = orbTime.AddSeconds(3), Total = 2, Reason = "Observed history only." } }
    ];
    var restoredOrbs = new ItemTracking();
    restoredOrbs.ApplyOrbHistory(savedOrbHistory);
    Check(restoredOrbs.OrbRows().Count == 0 && restoredOrbs.OrbUseRows().Count == 2 &&
        restoredOrbs.OrbUseRows().Single(r => r.CharacterId == characterA.CharacterId).Used == "7",
        "Restarted Looted restores inactive characters from producer history without any current-client baseline.");
    restoredOrbs.ApplyOrbHistory([new() { Id = characterA.CharacterId, Name = characterA.Name,
        ShineseekerOrbUsage = new() { AsOf = orbTime, Total = 6, Reason = "Older response." } }]);
    Check(restoredOrbs.OrbUseRows().Single(r => r.CharacterId == characterA.CharacterId).Used == "7",
        "An older asynchronous history response cannot roll back a character's newer total.");
    var firstDay = new DateOnly(2026, 12, 7);
    var combined = new ItemTracking(new() { [characterA.CharacterId] = new(firstDay, 20) });
    combined.ApplyOrbHistory(savedOrbHistory);
    combined.ApplyOrbHistory(savedOrbHistory);
    Check(combined.OrbUseRows().Single(r=>r.CharacterId==characterA.CharacterId).Used=="27" &&
        combined.OrbSummary(firstDay.AddDays(1)).Contains(14.5m.ToString("N2")),
        "One correction survives repeated refreshes and daily average uses the combined 29 over two days.");
    var orbAmount = new ObservationEvent { Kind = "packet", Direction = "inbound", Schema = "ItemAmount",
        Status = "decoded", ObservedAt = orbTime.AddSeconds(1),
        Data = JsonSerializer.SerializeToElement(new ItemAmount { EntityId = characterA.CharacterId, ItemEntityId = "11", Amount = 1 }, SettingsStore.JsonOptions) };
    orbTracker.ObserveItem(characterA, orbAmount);
    Check(orbTracker.OrbRows().Single().Tradable == "2+", "Stack quantity events update orb counts.");
    orbAmount.ObservedAt = orbTime.AddSeconds(-1);
    orbTracker.ObserveItem(characterA, orbAmount);
    Check(orbTracker.OrbRows().Single().Tradable == "2+", "Stale quantity events do not revert orb counts.");
    orbTracker.InvalidateInventory(characterA.Id, "Capture interrupted");
    Check(orbTracker.OrbRows().Single() is { Tradable: "?", Status: "Capture interrupted" },
        "Unavailable inventory does not appear as zero or a current count.");
    var characterB = new CaptureClient { Id = "capture-b", CharacterId = "9007199254740995", Name = "Character B" };
    var unknownClient = JsonSerializer.Deserialize<CaptureClient>(
        """{"id":"capture-unknown","ip":"192.0.2.42","hostname":"client-four.example"}""", SettingsStore.JsonOptions)!;
    var unknownTracking = new ItemTracking();
    unknownTracking.UpdateClient(unknownClient);
    unknownTracking.ApplyInventory(unknownClient, new InventorySnapshot
    {
        ClientId = unknownClient.Id, CharacterId = "", ServerTime = DateTimeOffset.UtcNow,
        Complete = false, Reason = "Log in again.", Items = []
    });
    Check(unknownTracking.InventoryWarnings.Single().Contains("client-four.example", StringComparison.Ordinal) &&
        unknownTracking.InventoryWarnings.Single().Contains("192.0.2.42", StringComparison.Ordinal),
        "An unknown-character inventory warning identifies its computer and IP.");
    unknownClient.Hostname = "renamed.example";
    unknownTracking.UpdateClient(unknownClient);
    Check(unknownTracking.InventoryWarnings.Single().Contains("renamed.example", StringComparison.Ordinal) &&
        unknownTracking.InventoryWarnings.Single().Contains("Log in again.", StringComparison.Ordinal),
        "A later hostname resolution updates an existing warning without replacing its reason.");
    unknownClient.Hostname = "";
    unknownTracking.UpdateClient(unknownClient);
    Check(unknownTracking.InventoryWarnings.Single().Contains("192.0.2.42", StringComparison.Ordinal),
        "The IP remains visible when reverse DNS is unavailable.");
    unknownClient.Name = "Known character";
    Check(unknownClient.Label == "Known character", "A computer name never replaces an identified character.");
    void SeedInventory(ItemTracking tracker, CaptureClient client, params PrivateItem[] items) =>
        tracker.ApplyInventory(client, new InventorySnapshot
        {
            Version = 2, ClientId = client.Id, CharacterId = client.CharacterId,
            ServerTime = DateTimeOffset.UtcNow, Complete = true, Items = items.ToList()
        });
    ObservationEvent ItemEvent(CaptureClient client, string schema, string entity, uint level = 20) => new()
    {
        Version = 2, ClientId = client.Id, Kind = "packet", Direction = "inbound", Status = "decoded",
        Acquisition = schema == "ItemNew" ? "ground_pickup" : "",
        Schema = schema, ObservedAt = DateTimeOffset.UtcNow,
        Data = JsonSerializer.SerializeToElement(new PrivateItem
        {
            EntityId = entity, OwnerId = client.CharacterId,
            Info = new() { ItemId = 4001, ItemName = "Commerce outfit", ReforgeEquipment = ["ClothArmorComm"] },
            Upgrades = [new() { Type = 7, ReforgeId = 1013, ReforgeLevel = level }]
        }, SettingsStore.JsonOptions)
    };
    var evaluatedSettings = new Settings
    {
        Slots = ["Body"], HighlightedItemIds = [4001],
        Preferences = new() { ["Body"] = new() { ["equipment:ClothArmorComm"] = new() { [1013] = new() { Importance = 4 } } } }
    };
    var raced = new ItemTracking();
    var delayed = ItemEvent(characterA, "ItemNew", "730", 1);
    delayed.Session = 7;
    delayed.Sequence = 42;
    var newer = ItemEvent(characterA, "ItemUpdate", "730", 20).Data.Deserialize<PrivateItem>(SettingsStore.JsonOptions)!;
    var racedSnapshot = new InventorySnapshot { ClientId = characterA.Id, CharacterId = characterA.CharacterId,
        Complete = true, Session = 7, Sequence = 43, ServerTime = delayed.ObservedAt.AddSeconds(1), Items = [newer] };
    raced.ApplyInventory(characterA, racedSnapshot);
    long orbVersion = raced.OrbRevision;
    raced.ApplyInventory(characterA, racedSnapshot);
    raced.ObserveItem(characterA, delayed);
    raced.ObserveItem(characterA, delayed);
    Check(raced.OrbRevision == orbVersion, "Gear updates do not invalidate the orb view.");
    Check(raced.Evaluate(evaluatedSettings, fixtureCatalog, out _).Single().Score == 4,
        "Delayed acquisition uses newer details exactly once.");
    raced.ObserveItem(characterB, ItemEvent(characterB, "ItemUpdate", "730", 1));
    Check(raced.Evaluate(evaluatedSettings, fixtureCatalog, out _).Count == 1, "Older transfer cannot displace current owner.");
    racedSnapshot.Items.Clear();
    raced.ApplyInventory(characterA, racedSnapshot);
    raced.ObserveItem(characterA, delayed);
    Check(raced.Evaluate(evaluatedSettings, fixtureCatalog, out _).Count == 0, "Absent pickup stays removed.");
    var auctionTracking = new ItemTracking();
    var auctionSettings = new Settings { Slots = evaluatedSettings.Slots, Preferences = evaluatedSettings.Preferences };
    SeedInventory(auctionTracking, characterA);
    var auctionEntry = ItemEvent(characterA, "ItemNew", "700");
    auctionEntry.Acquisition = "";
    var auctionItem = auctionEntry.Data.Deserialize<PrivateItem>(SettingsStore.JsonOptions)!;
    auctionItem.OwnerId = "0";
    auctionItem.Info.ItemId = 4002;
    auctionEntry.Data = JsonSerializer.SerializeToElement(auctionItem, SettingsStore.JsonOptions);
    auctionTracking.ObserveItem(characterA, auctionEntry);
    Check(auctionTracking.InventoryWarnings.Count == 0 &&
        auctionTracking.Recent.Single() is { ItemId: 4002, Source: "Unowned item" } &&
        auctionTracking.Evaluate(auctionSettings, fixtureCatalog, out _).Count == 0,
        "Decoded unowned auction announcements preserve the baseline and only populate Recently Seen.");
    auctionTracking.ObserveItem(characterA, ItemEvent(characterA, "ItemNew", "701", 1));
    Check(auctionTracking.Evaluate(auctionSettings, fixtureCatalog, out _).Single() is { EntityId: "701", Score: > 0 },
        "A real pickup after auction traffic is still evaluated; auction gear is not current best gear.");
    auctionEntry.Acquisition = "ground_pickup";
    Invalid(() => auctionTracking.ObserveItem(characterA, auctionEntry),
        "An unowned item cannot be accepted as a confirmed character pickup.");
    Invalid(() => SeedInventory(auctionTracking, characterA, auctionItem),
        "Current-inventory baselines still reject unowned auction records.");
    auctionEntry.Acquisition = "";
    auctionItem.OwnerClass = "character";
    auctionEntry.Data = JsonSerializer.SerializeToElement(auctionItem, SettingsStore.JsonOptions);
    Invalid(() => auctionTracking.ObserveItem(characterA, auctionEntry),
        "Contradictory zero-owner character metadata remains an explicit error.");
    SeedInventory(tracking, characterA);
    SeedInventory(tracking, characterB);
    tracking.ObserveItem(characterA, ItemEvent(characterA, "ItemUpdate", "9007199254741000", 1));
    Check(tracking.Evaluate(evaluatedSettings, fixtureCatalog, out var evaluationErrors).Count == 0 &&
        tracking.Recent.Single().ItemId == 4001, "Existing gear updates enter Recently Seen but are not new acquisitions.");
    var acquisition = ItemEvent(characterA, "ItemNew", "9007199254741001");
    tracking.ObserveItem(characterA, acquisition);
    tracking.ObserveItem(characterA, acquisition);
    var evaluations = tracking.Evaluate(evaluatedSettings, fixtureCatalog, out evaluationErrors);
    Check(evaluations.Count == 1 && evaluations[0].Score == 4 && evaluations[0].IsHighlighted && evaluationErrors.Count == 0,
        "Positive scores use the exact equipment sublist and repeated announcements do not duplicate gear.");
    tracking.ObserveItem(characterB, ItemEvent(characterB, "ItemNew", "9007199254741002", 10));
    evaluations = tracking.Evaluate(evaluatedSettings, fixtureCatalog, out evaluationErrors);
    Check(evaluations.Count == 2 && evaluations.Single(r => r.CharacterId == characterB.CharacterId).Score == 2,
        "Pickup comparisons are isolated by exact character identity.");
    var upgraded = ItemEvent(characterB, "ItemUpdate", "9007199254741002", 15);
    tracking.ObserveItem(characterB, upgraded);
    var stale = ItemEvent(characterB, "ItemUpdate", "9007199254741002", 1);
    stale.ObservedAt = upgraded.ObservedAt.AddMilliseconds(-1);
    tracking.ObserveItem(characterB, stale);
    Check(tracking.Evaluate(evaluatedSettings, fixtureCatalog, out _).Single(r => r.CharacterId == characterB.CharacterId).Score == 3,
        "Updates re-evaluate existing acquisitions, but older observations cannot regress their score.");
    evaluatedSettings.IgnoredItemIds = [4001];
    Check(tracking.Evaluate(evaluatedSettings, fixtureCatalog, out _).Count == 2 &&
        tracking.Recent.Count == 1, "Ground ignores leave both gear entities visible.");
    evaluatedSettings.IgnoredItemIds = [];
    evaluatedSettings.Preferences["Body"]["equipment:ClothArmorComm"][1013].Importance = 0;
    var zeroScoreHighlights = tracking.Evaluate(evaluatedSettings, fixtureCatalog, out _);
    Check(zeroScoreHighlights.Count == 2 && zeroScoreHighlights.All(r => r.Score == 0 && r.IsHighlighted),
        "Highlighted pickups remain visible when their reforge importance becomes zero.");
    evaluatedSettings.HighlightedItemIds.Clear();
    Check(tracking.Evaluate(evaluatedSettings, fixtureCatalog, out _).Count == 0, "Unhighlighted zero scores never appear.");
    evaluatedSettings.Preferences["Body"]["equipment:ClothArmorComm"][1013] = new() { Importance = 4, OnlyScoreAtMaxRank = true };
    Check(tracking.Evaluate(evaluatedSettings, fixtureCatalog, out _).Count == 1, "New-gear evaluations honor the normal-max-only gate.");
    Invalid(() => tracking.ObserveItem(characterB, acquisition), "Wrong-client private item ownership is rejected.");
    var oldApiItem = ItemEvent(characterA, "ItemNew", "9007199254741003");
    var missingFields = oldApiItem.Data.Deserialize<PrivateItem>(SettingsStore.JsonOptions)!;
    missingFields.Upgrades[0].ReforgeId = 0;
    oldApiItem.Data = JsonSerializer.SerializeToElement(missingFields, SettingsStore.JsonOptions);
    tracking.ObserveItem(characterA, oldApiItem);
    tracking.Evaluate(evaluatedSettings, fixtureCatalog, out evaluationErrors);
    Check(evaluationErrors.Any(e => e.Contains("metadata", StringComparison.OrdinalIgnoreCase)),
        "Missing upstream reforge metadata produces an explicit evaluation warning.");
    string rulesPath = Path.Combine(scratch, "item-rules.json");
    var rulesStore = new SettingsStore(rulesPath);
    evaluatedSettings.HighlightedItemIds.Add(4001);
    rulesStore.Save(evaluatedSettings);
    Check(rulesStore.Load().HighlightedItemIds.SequenceEqual(new uint[] { 4001 }),
        "Explicit per-item highlights persist without replacing existing special-item toggles.");
    var variantCatalog = new ReforgeCatalog
    {
        Version = 1,
        Equipment = [
            new() { Code = "Accessary", FeatureEnabled = true },
            new() { Code = "OHSword", FeatureEnabled = true }
        ],
        Effects = [new() { Id = 1, Name = "Strength", FeatureEnabled = true, BaseMaxLevel = 20,
            BaseMaxLevelAccessory = 5, BaseMaxLevelOneHandedMelee = 10 }]
    };
    var variantSettings = new Settings
    {
        Slots = ["Accessories", "Main Hand"],
        Preferences = new()
        {
            ["Accessories"] = new() { ["equipment:Accessary"] = new() { [1] = new() { Importance = 4 } } },
            ["Main Hand"] = new() { ["equipment:OHSword"] = new() { [1] = new() { Importance = 2 } } }
        }
    };
    var variantTracking = new ItemTracking();
    SeedInventory(variantTracking, characterA);
    foreach (string equipment in new[] { "Accessary", "OHSword" })
    {
        var entry = ItemEvent(characterA, "ItemNew", equipment == "Accessary" ? "100" : "101");
        var item = entry.Data.Deserialize<PrivateItem>(SettingsStore.JsonOptions)!;
        item.Info.ReforgeEquipment = [equipment];
        item.Upgrades = [new() { Type = 7, ReforgeId = 1, ReforgeLevel = 5 }];
        entry.Data = JsonSerializer.SerializeToElement(item, SettingsStore.JsonOptions);
        variantTracking.ObserveItem(characterA, entry);
    }
    var variantRows = variantTracking.Evaluate(variantSettings, variantCatalog, out var variantErrors);
    Check(variantRows.Count == 2 && variantErrors.Count == 0 &&
        variantRows.Single(r => r.Profile.StartsWith("Accessories")).Score == 4 &&
        variantRows.Single(r => r.Profile.StartsWith("Main Hand")).Score == 1,
        "Accessory and one-handed normal maximums and same-effect slot preferences remain independent.");

    var comparisonCatalog = new ReforgeCatalog
    {
        Version = 1, Equipment = [new() { Code = "ClothArmorComm", FeatureEnabled = true }],
        Effects = [
            new() { Id = 1013, Name = "Line A", FeatureEnabled = true, BaseMaxLevel = 20, Equipment = ["ClothArmorComm"] },
            new() { Id = 1014, Name = "Line B", FeatureEnabled = true, BaseMaxLevel = 20, Equipment = ["ClothArmorComm"] }
        ]
    };
    var comparisonSettings = new Settings
    {
        Slots = ["Body"],
        Preferences = new() { ["Body"] = new() { ["equipment:ClothArmorComm"] = new()
        {
            [1013] = new() { Importance = 4 }, [1014] = new() { Importance = 3 }
        } } }
    };
    PrivateItem PrivateOf(ObservationEvent entry) => entry.Data.Deserialize<PrivateItem>(SettingsStore.JsonOptions)
        ?? throw new InvalidDataException("Missing fixture item.");
    ObservationEvent ComparisonItem(CaptureClient client, string entity, params (uint Id, uint Level)[] lines)
    {
        var entry = ItemEvent(client, "ItemNew", entity);
        var item = PrivateOf(entry);
        item.Upgrades = lines.Select(l => new ItemUpgrade { Type = 7, ReforgeId = l.Id, ReforgeLevel = l.Level }).ToList();
        entry.Data = JsonSerializer.SerializeToElement(item, SettingsStore.JsonOptions);
        return entry;
    }
    var inheritanceCatalog = new ReforgeCatalog
    {
        Equipment = [new() { Code = "Armorboots", FeatureEnabled = true }],
        Effects = [
            new() { Id = 2720301, Name = "Transferred line A", FeatureEnabled = true, BaseMaxLevel = 20 },
            new() { Id = 5310305, Name = "Transferred line B", FeatureEnabled = true, BaseMaxLevel = 20 }
        ]
    };
    var inheritanceSettings = new Settings
    {
        Slots = ["Feet"],
        Preferences = new() { ["Feet"] = new() { ["shared"] = new()
        {
            [2720301] = new() { Importance = 4 }
        } } }
    };
    ObservationEvent Boots(CaptureClient client, string entity, uint id, params (uint Id, uint Level)[] lines)
    {
        var entry = ComparisonItem(client, entity, lines);
        var boots = PrivateOf(entry);
        boots.Info.ItemId = id;
        boots.Info.ReforgeEquipment = ["Armorboots"];
        entry.Data = JsonSerializer.SerializeToElement(boots, SettingsStore.JsonOptions);
        return entry;
    }
    var inheritanceTracking = new ItemTracking();
    void SeedBoots(CaptureClient client, uint race, params PrivateItem[] items) =>
        inheritanceTracking.ApplyInventory(client, new InventorySnapshot
        {
            ClientId = client.Id, CharacterId = client.CharacterId, ServerTime = DateTimeOffset.UtcNow,
            Complete = true, Items = items.ToList()
        }, race);
    var donor = PrivateOf(Boots(characterA, "910", 2410031, (2720301, 11), (5310305, 3)));
    donor.DungeonLoot = new() { Locked = false };
    SeedBoots(characterA, 10001, donor);
    SeedBoots(characterB, 10001);
    inheritanceTracking.ObserveItem(characterA, Boots(characterA, "911", 2410032));
    inheritanceTracking.ObserveItem(characterA, Boots(characterA, "912", 2400618));
    inheritanceTracking.ObserveItem(characterB, Boots(characterB, "913", 2410032));
    var inheritanceRows = inheritanceTracking.Evaluate(inheritanceSettings, inheritanceCatalog, out _);
    Check(inheritanceRows.Count == 2 &&
        inheritanceRows.Single(r => r.EntityId == "910") is { Score: > 0, Profile: var donorProfile } &&
        donorProfile.Contains("wrong gender") &&
        inheritanceRows.Single(r => r.EntityId == "911") is
            { IsHighlighted: true, Score: 0, Profile: var inheritanceProfile } && inheritanceProfile.StartsWith("Inherit Transferred line A "),
        "The wrong-gender donor still scores, and only its exact wearable counterpart highlights for its owner.");

    inheritanceSettings.IgnoredItemIds.Add(2410032);
    Check(inheritanceTracking.Evaluate(inheritanceSettings, inheritanceCatalog, out _).Any(r => r.EntityId == "911" && r.IsHighlighted),
        "Ground ignores preserve inheritance highlights.");
    inheritanceSettings.IgnoredItemIds.Clear();
    var wearable = PrivateOf(Boots(characterA, "914", 2400618, (2720301, 11)));
    var target = PrivateOf(Boots(characterA, "911", 2410032));
    SeedBoots(characterA, 10001, donor, target, wearable);
    Check(inheritanceTracking.Evaluate(inheritanceSettings, inheritanceCatalog, out _).All(r => !r.IsHighlighted),
        "A wearable item tied for the highest tracked rank ends the inheritance highlight.");
    wearable.Upgrades[0].ReforgeLevel = 10;
    SeedBoots(characterA, 10001, donor, target, wearable);
    Check(inheritanceTracking.Evaluate(inheritanceSettings, inheritanceCatalog, out _).Any(r => r.EntityId == "911" && r.IsHighlighted),
        "A lower wearable reforge does not prevent the inheritance highlight.");
    SeedBoots(characterA, 10001, target, wearable);
    Check(inheritanceTracking.Evaluate(inheritanceSettings, inheritanceCatalog, out _).All(r => !r.IsHighlighted),
        "Removing the donor clears inheritance highlights on retained pickups.");

    var reverse = PrivateOf(Boots(characterB, "915", 2410032, (2720301, 11)));
    SeedBoots(characterB, 10002, reverse);
    inheritanceTracking.ObserveItem(characterB, Boots(characterB, "916", 2410031));
    Check(inheritanceTracking.Evaluate(inheritanceSettings, inheritanceCatalog, out _)
        .Single(r => r.IsHighlighted).EntityId == "916", "A male character gets the male counterpart.");
    SeedBoots(characterB, 0, reverse, PrivateOf(Boots(characterB, "916", 2410031)));
    Check(inheritanceTracking.Evaluate(inheritanceSettings, inheritanceCatalog, out var genderWarnings)
        .All(r => !r.IsHighlighted) && genderWarnings.Any(w => w.Contains("gender unavailable")),
        "Missing character appearance metadata leaves inheritance unclassified and reports why.");

    inheritanceTracking.ApplyOrbHistory([new PlayerIdentity
    {
        Id = characterB.CharacterId, Name = "Late profile", Race = 10002, ShineseekerOrbUsage = new()
    }]);
    Check(inheritanceTracking.Evaluate(inheritanceSettings, inheritanceCatalog, out var refreshedWarnings)
        .Any(r => r.IsHighlighted && r.EntityId == "916" && r.Character == "Late profile") &&
        !refreshedWarnings.Any(w => w.Contains("gender unavailable")),
        "A late character refresh repairs inheritance and labels without another inventory snapshot.");

    var bootsCatalog = new ReforgeCatalog
    {
        Equipment = [new() { Code = "Armorboots", FeatureEnabled = true }],
        Effects =
        [
            new() { Id = 6, Name = "Max HP", FeatureEnabled = true, BaseMaxLevel = 20 },
            new() { Id = 7, Name = "Max MP", FeatureEnabled = true, BaseMaxLevel = 20 },
            new() { Id = 3500707, Name = "Wind Blast - Attack Radius", FeatureEnabled = true, BaseMaxLevel = 20 }
        ]
    };
    var bootsSettings = new Settings
    {
        Slots = ["Feet"],
        Preferences = new() { ["Feet"] = new() { ["shared"] = new()
        {
            [7] = new() { Importance = 2 }, [3500707] = new() { Importance = 1 }
        } } }
    };
    var mpDonor = PrivateOf(Boots(characterA, "920", 2400617, (7, 12)));
    var hpPickup = PrivateOf(Boots(characterA, "921", 2400618, (6, 5)));
    var windPickup = PrivateOf(Boots(characterA, "922", 2400618, (3500707, 15)));
    hpPickup.DungeonLoot = windPickup.DungeonLoot = new() { Locked = false };
    SeedBoots(characterA, 10001, mpDonor, hpPickup, windPickup);
    Check(inheritanceTracking.Evaluate(bootsSettings, bootsCatalog, out _).Single() is
        { EntityId: "922", IsHighlighted: false, Score: 0.75 },
        "Nascent's single Max MP donor does not highlight either pickup, and the Wind Blast boot keeps its score.");
    mpDonor.Upgrades.Add(new() { Type = 7, ReforgeId = 3500707, ReforgeLevel = 19 });
    bootsSettings.Preferences["Feet"]["shared"][3500707].OnlyScoreAtMaxRank = true;
    SeedBoots(characterA, 10001, mpDonor, hpPickup, windPickup);
    Check(inheritanceTracking.Evaluate(bootsSettings, bootsCatalog, out _).Count == 0,
        "A below-max second roll cannot qualify a pairing-only inheritance line.");
    mpDonor.Upgrades[1].ReforgeLevel = 20;
    SeedBoots(characterA, 10001, mpDonor, hpPickup, windPickup);
    var pairedBootRows = inheritanceTracking.Evaluate(bootsSettings, bootsCatalog, out _);
    Check(pairedBootRows.Count == 2 && pairedBootRows.All(row => row.IsHighlighted && row.Profile.Contains("Inherit Max MP")),
        "A qualifying second roll enables inheritance of the donor's Max MP on its exact counterpart.");

    bootsSettings.Preferences["Feet"]["shared"][3500707].OnlyScoreAtMaxRank = false;
    windPickup.DungeonLoot = new() { Locked = true };
    SeedBoots(characterA, 10001, mpDonor, hpPickup, windPickup);
    Check(inheritanceTracking.Evaluate(bootsSettings, bootsCatalog, out _).Any(r => r.IsHighlighted && r.EntityId == "922"),
        "An exact counterpart can upgrade a locked recipient's own tracked roll.");
    // Keep the incoming effect distinct for the spare protection cases.
    bootsCatalog.Effects.Add(new() { Id = 3500708, Name = "Separate effect", FeatureEnabled = true, BaseMaxLevel = 20 });
    bootsSettings.Preferences["Feet"]["shared"][3500708] = new() { Importance = 1 };
    mpDonor.Upgrades[1].ReforgeId = 3500708;
    SeedBoots(characterA, 10001, mpDonor, hpPickup, windPickup);
    Check(inheritanceTracking.Evaluate(bootsSettings, bootsCatalog, out _).Single(r => r.IsHighlighted).EntityId == "921",
        "An unrelated transfer cannot overwrite the best wearable locked roll.");
    var spare = PrivateOf(Boots(characterA, "923", 2400618, (3500707, 15)));
    spare.DungeonLoot = new() { Locked = true };
    SeedBoots(characterA, 10001, mpDonor, hpPickup, windPickup, spare);
    Check(inheritanceTracking.Evaluate(bootsSettings, bootsCatalog, out _).Single(r => r.IsHighlighted).EntityId == "921",
        "Tied best wearable pairs stay protected.");
    spare.Upgrades[0].ReforgeLevel = 16;
    SeedBoots(characterA, 10001, mpDonor, hpPickup, windPickup, spare);
    Check(inheritanceTracking.Evaluate(bootsSettings, bootsCatalog, out _).Any(r => r.EntityId == "922" && r.IsHighlighted),
        "A strictly better retained wearable pair frees the weaker one for inheritance.");

    var novaCatalog = new ReforgeCatalog
    {
        Equipment = [new() { Code = "ClothArmor", FeatureEnabled = true }],
        Effects = [new() { Id = 2720101, Name = "Nova Blast", FeatureEnabled = true, BaseMaxLevel = 20 },
                   new() { Id = 5310303, Name = "Vivace", FeatureEnabled = true, BaseMaxLevel = 20 }]
    };
    var novaSettings = new Settings { Slots = ["Body"], Preferences = new() { ["Body"] = new() {
        ["shared"] = new() { [2720101] = new() { Importance = 5 }, [5310303] = new() { Importance = 5 } } } } };
    var novaWear = PrivateOf(Boots(characterA, "930", 2201401, (2720101, 15)));
    var novaDonor = PrivateOf(Boots(characterA, "931", 2201400, (2720101, 19)));
    novaWear.Info.ReforgeEquipment = novaDonor.Info.ReforgeEquipment = ["ClothArmor"];
    novaWear.DungeonLoot = novaDonor.DungeonLoot = new() { Locked = true };
    SeedBoots(characterA, 10001, novaWear, novaDonor);
    Check(inheritanceTracking.Evaluate(novaSettings, novaCatalog, out _).Any(r => r.EntityId == "930" &&
        r.IsHighlighted && !r.IsDiscard && r.Profile.Contains("Nova Blast 19/20")), "Nova Blast can upgrade its own wearable chest.");
    novaWear.Upgrades.Add(new() { Type = 7, ReforgeId = 5310303, ReforgeLevel = 5 });
    var secondDonor = PrivateOf(Boots(characterA, "932", 2201400, (5310303, 10)));
    secondDonor.Info.ReforgeEquipment = ["ClothArmor"];
    SeedBoots(characterA, 10001, novaWear, novaDonor, secondDonor);
    Check(!inheritanceTracking.Evaluate(novaSettings, novaCatalog, out _).Any(r => r.EntityId == "930" && r.IsHighlighted),
        "Two separate donors cannot jointly replace one useful chest.");
    var hatCatalog = new ReforgeCatalog
    {
        Equipment = [new() { Code = "Headgear", FeatureEnabled = true }],
        Effects = [
            new() { Id = 4500102, Name = "Tracked hat reforge", FeatureEnabled = true, BaseMaxLevel = 20 },
            new() { Id = 4500103, Name = "Untracked donor reforge", FeatureEnabled = true, BaseMaxLevel = 20 }
        ]
    };
    var hatSettings = new Settings
    {
        Slots = ["Head"],
        Preferences = new() { ["Head"] = new() { ["shared"] = new() { [4500102] = new() { Importance = 5 } } } }
    };
    PrivateItem BohemianHat(string entity, uint id, bool locked) => new()
    {
        EntityId = entity, OwnerId = characterA.CharacterId,
        Info = new() { ItemId = id, ReforgeEquipment = ["Headgear"] },
        DungeonLoot = new() { Locked = locked }
    };
    var maleHat = BohemianHat("917", 2110266, true);
    maleHat.Info.ItemName = "Refined Bohemian Hat (M)";
    maleHat.Upgrades = [new() { Type = 7, ReforgeId = 4500102, ReforgeLevel = 20 },
        new() { Type = 7, ReforgeId = 4500103, ReforgeLevel = 7 }];
    var femaleHat = BohemianHat("918", 2110267, false);
    SeedBoots(characterA, 9001, maleHat, femaleHat);
    Check(inheritanceTracking.Evaluate(hatSettings, hatCatalog, out _).Single() is
        { EntityId: "918", IsHighlighted: true, Profile: "Inherit Tracked hat reforge 20/20", Lines: "" },
        "Alex's Refined Bohemian Hats match despite distinct worn models and icons.");

    var lockedHat = BohemianHat("919", 2110267, true);
    SeedBoots(characterA, 9001, maleHat, lockedHat);
    Check(inheritanceTracking.Evaluate(hatSettings, hatCatalog, out _).Single() is
        { EntityId: "919", IsHighlighted: true, IsDiscard: false },
        "A locked wearable inheritance target stays highlighted.");

    lockedHat.Upgrades = [new() { Type = 7, ReforgeId = 4500102, ReforgeLevel = 5 }];
    var improvedHat = BohemianHat("920", 2110267, false);
    improvedHat.Upgrades = [new() { Type = 7, ReforgeId = 4500102, ReforgeLevel = 10 }];
    SeedBoots(characterA, 9001, maleHat, lockedHat, improvedHat);
    Check(inheritanceTracking.Evaluate(hatSettings, hatCatalog, out _).Single(r => r.EntityId == "919")
        is { IsHighlighted: true, IsDiscard: false }, "Inheritance takes precedence over replacement.");
    SeedBoots(characterA, 9001, lockedHat, improvedHat);
    Check(inheritanceTracking.Evaluate(hatSettings, hatCatalog, out _).Single(r => r.EntityId == "919")
        is { IsHighlighted: false, IsDiscard: true }, "Removing the donor lets the replaced hat turn red.");
    improvedHat.DungeonLoot = new() { Locked = true };
    SeedBoots(characterA, 9001, lockedHat, improvedHat);
    Check(inheritanceTracking.Evaluate(hatSettings, hatCatalog, out _).Single() is { EntityId: "919", IsDiscard: true },
        "Keeping the replacement does not hide the superseded piece.");
    SeedBoots(characterA, 9001, lockedHat);
    Check(inheritanceTracking.Evaluate(hatSettings, hatCatalog, out _).Count == 0,
        "Removing the replacement clears its discard recommendation.");

    var comparison = new ItemTracking();
    SeedInventory(comparison, characterA, PrivateOf(ComparisonItem(characterA, "200", (1013, 20))));
    SeedInventory(comparison, characterB);
    var ordinary = ComparisonItem(characterA, "201", (1013, 20));
    ordinary.Acquisition = "";
    comparison.ObserveItem(characterA, ordinary);
    Check(comparison.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 0,
        "Unmarked ItemNew inventory announcements never become pickups.");
    comparison.ObserveItem(characterA, ComparisonItem(characterA, "202", (1013, 20)));
    Check(comparison.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 0,
        "An equal owned line suppresses a pickup even when the owned item was not newly acquired.");
    comparison.ObserveItem(characterA, ComparisonItem(characterA, "203", (1013, 21)));
    comparison.ObserveItem(characterB, ComparisonItem(characterB, "204", (1013, 20)));
    var improvements = comparison.Evaluate(comparisonSettings, comparisonCatalog, out _);
    Check(improvements.Any(r => r.EntityId == "200" && r.IsDiscard), "The old inferior piece is marked for discard.");
    Check(improvements.Where(r => !r.IsDiscard).Select(r => r.EntityId).Order()
        .SequenceEqual(new[] { "203", "204" }), "Stronger lines are shown, and another character's better gear cannot suppress a pickup.");

    var sameClient = new ItemTracking();
    var switchedCharacter = new CaptureClient { Id = characterA.Id, CharacterId = characterB.CharacterId, Name = characterB.Name };
    SeedInventory(sameClient, characterA, PrivateOf(ComparisonItem(characterA, "220", (1013, 20))));
    sameClient.InvalidateInventory(characterA.Id, "Character changed.");
    SeedInventory(sameClient, switchedCharacter);
    sameClient.ObserveItem(switchedCharacter, ComparisonItem(switchedCharacter, "221", (1013, 10)));
    Check(sameClient.Evaluate(comparisonSettings, comparisonCatalog, out _).Single() is
        { CharacterId: var owner, EntityId: "221" } && owner == switchedCharacter.CharacterId,
        "Another character's stronger reforge on the same client cannot suppress a pickup.");
    Invalid(() => sameClient.ApplyInventory(characterA, new InventorySnapshot
    {
        ClientId = characterA.Id, CharacterId = switchedCharacter.CharacterId,
        ServerTime = DateTimeOffset.UtcNow, Complete = true, Items = []
    }), "A baseline cannot be assigned to a different character on the same client.");
    sameClient.InvalidateInventory(characterA.Id, "Character changed.");
    SeedInventory(sameClient, characterA, PrivateOf(ComparisonItem(characterA, "220", (1013, 20))));
    sameClient.ObserveItem(characterA, ComparisonItem(characterA, "222", (1013, 10)));
    Check(sameClient.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 0,
        "Switching back restores the original character's own comparison baseline.");

    var slotCatalog = new ReforgeCatalog
    {
        Equipment = new[] { "ClothArmor", "Lightarmor", "HeavyArmor", "Headgear" }.Select(c =>
            new ReforgeEquipment { Code = c, FeatureEnabled = true }).ToList(),
        Effects = [new() { Id = 1013, Name = "Line A", BaseMaxLevel = 20, FeatureEnabled = true,
            Equipment = ["ClothArmor", "Lightarmor", "HeavyArmor", "Headgear"] },
            new() { Id = 1014, Name = "Line B", BaseMaxLevel = 20, FeatureEnabled = true,
            Equipment = ["ClothArmor", "Lightarmor", "HeavyArmor"] }]
    };
    var slotSettings = new Settings { Slots = ["Body", "Head"],
        Preferences = new() { ["Body"] = new() { ["shared"] = new() { [1013] = new() { Importance = 4 } } },
            ["Head"] = new() { ["shared"] = new() { [1013] = new() { Importance = 4 } } } } };
    ObservationEvent SlotItem(string entity, string code, bool locked, params (uint Id, uint Level)[] lines)
    {
        var entry = ComparisonItem(characterA, entity, lines);
        entry.Schema = "ItemUpdate";
        entry.Acquisition = "";
        var item = PrivateOf(entry);
        item.Info.ReforgeEquipment = [code];
        item.DungeonLoot = new() { Locked = locked };
        entry.Data = JsonSerializer.SerializeToElement(item, SettingsStore.JsonOptions);
        return entry;
    }
    var slotComparison = new ItemTracking();
    SeedInventory(slotComparison, characterA, PrivateOf(SlotItem("212", "ClothArmor", true, (1013, 20))));
    slotComparison.ObserveItem(characterA, SlotItem("213", "Lightarmor", false, (1013, 18)));
    slotComparison.ObserveItem(characterA, SlotItem("214", "HeavyArmor", false, (1013, 19), (1014, 10)));
    Check(slotComparison.Evaluate(slotSettings, slotCatalog, out var slotErrors).Count == 0 && slotErrors.Count == 0,
        "Locked clothing at 20/20 suppresses lower light/heavy armor rolls in the same slot, ignoring unwanted extra lines.");
    SeedInventory(slotComparison, characterA, PrivateOf(SlotItem("215", "Headgear", true, (1013, 20))),
        PrivateOf(SlotItem("213", "Lightarmor", false, (1013, 18))));
    Check(slotComparison.Evaluate(slotSettings, slotCatalog, out _).Single().EntityId == "213",
        "Matching reforges in a different slot cannot suppress a candidate.");
    SeedInventory(slotComparison, characterA, PrivateOf(SlotItem("212", "ClothArmor", false, (1013, 20))),
        PrivateOf(SlotItem("213", "Lightarmor", false, (1013, 18))));
    Check(slotComparison.Evaluate(slotSettings, slotCatalog, out _).Count == 2,
        "Unlocked provisional clothing still does not count as kept gear across subtypes.");
    slotSettings.Preferences["Body"]["shared"][1014] = new() { Importance = 3 };
    SeedInventory(slotComparison, characterA, PrivateOf(SlotItem("212", "ClothArmor", true, (1013, 20))),
        PrivateOf(SlotItem("214", "HeavyArmor", true, (1014, 20))),
        PrivateOf(SlotItem("213", "Lightarmor", false, (1013, 18), (1014, 10))));
    var stacked = slotComparison.Evaluate(slotSettings, slotCatalog, out _).Single(r => !r.IsDiscard);
    Check(stacked.EntityId == "213" && stacked.Lines.Split(Environment.NewLine)
        .SequenceEqual(new[] { "Line A 18/20", "Line B 10/20" }),
        "Separate kept subtypes cannot combine wanted lines; every displayed reforge occupies its own line.");

    var categoryCatalog = new ReforgeCatalog
    {
        Equipment = new[] { "Staff", "Wand", "Shield", "Orb" }.Select(c =>
            new ReforgeEquipment { Code = c, FeatureEnabled = true }).ToList(),
        Effects = [new() { Id = 1013, Name = "Line A", BaseMaxLevel = 20, FeatureEnabled = true,
            Equipment = ["Staff", "Wand", "Shield", "Orb"] }]
    };
    foreach (var category in new[] { (Slot: "Main Hand", Kept: "Staff", Candidate: "Wand"),
        (Slot: "Off-Hand", Kept: "Shield", Candidate: "Orb") })
    {
        var categorySettings = new Settings { Slots = [category.Slot],
            Preferences = new() { [category.Slot] = new() { ["shared"] = new() { [1013] = new() { Importance = 4 } } } } };
        var categoryTracking = new ItemTracking();
        SeedInventory(categoryTracking, characterA, PrivateOf(SlotItem("216", category.Kept, true, (1013, 20))),
            PrivateOf(SlotItem("217", category.Candidate, false, (1013, 18))));
        Check(categoryTracking.Evaluate(categorySettings, categoryCatalog, out var categoryErrors).Single().EntityId == "217" &&
            categoryErrors.Count == 0, $"{category.Slot} gear cannot suppress another category's matching lower reforge.");
        SeedInventory(categoryTracking, characterA, PrivateOf(SlotItem("216", category.Candidate, true, (1013, 20))),
            PrivateOf(SlotItem("217", category.Candidate, false, (1013, 18))));
        Check(categoryTracking.Evaluate(categorySettings, categoryCatalog, out _).Count == 0,
            $"{category.Slot} kept gear still suppresses lower rolls within its own category.");
    }

    var handCatalog = new ReforgeCatalog
    {
        Equipment = [new() { Code = "Gauntlet", FeatureEnabled = true }],
        Effects = [new() { Id = 7, Type = "ManaMax", Name = "Max MP", BaseMaxLevel = 20,
            InitialValue = 5, ValuePerLevel = 5, Equipment = ["Gauntlet"], FeatureEnabled = true }]
    };
    var handSettings = new Settings { Slots = ["Hands"],
        Preferences = new() { ["Hands"] = new() { ["shared"] = new() { [7] = new() { Importance = 4, OnlyScoreIfPaired = false } } } } };
    var gauntlet = PrivateOf(SlotItem("901", "Gauntlet", true));
    gauntlet.Upgrades = [new() { Type = 7, HandlerId = 27, Stat = 3, Value = 1, Check = "0A00000000000000" }];
    foreach (uint level in new uint[] { 1, 2 })
    {
        var hands = new ItemTracking();
        SeedInventory(hands, characterA, gauntlet, PrivateOf(SlotItem("902", "Gauntlet", false, (7, level))));
        var resultRows = hands.Evaluate(handSettings, handCatalog, out var errors);
        Check(resultRows.Count(r => !r.IsDiscard) == level - 1 && errors.Count == 0 &&
            resultRows.Count(r => r.IsDiscard && r.EntityId == "901") == level - 1,
            $"Legacy Nuadha Gauntlets Max MP level 1 compares against level {level} without a warning.");
    }

    var backlog = new ItemTracking();
    var weaker = PrivateOf(SlotItem("951", "Gauntlet", true, (7, 1)));
    var stronger = PrivateOf(SlotItem("952", "Gauntlet", true, (7, 2)));
    SeedInventory(backlog, characterA, stronger, weaker);
    Check(backlog.Evaluate(handSettings, handCatalog, out _).Single() is { EntityId: "951", IsDiscard: true },
        "Already locked gear is compared on initial load without an observed unlock.");
    SeedInventory(backlog, characterA, weaker, stronger, PrivateOf(SlotItem("953", "Gauntlet", true, (7, 2))));
    Check(backlog.Evaluate(handSettings, handCatalog, out _).Single() is { EntityId: "951", IsDiscard: true },
        "Two tied upgrades do not hide a weaker locked piece or flag each other.");

    var ordinaryGlove = PrivateOf(SlotItem("954", "Gauntlet", true, (7, 1)));
    ordinaryGlove.DungeonLoot = null;
    SeedInventory(backlog, characterA, ordinaryGlove, stronger);
    Check(backlog.Evaluate(handSettings, handCatalog, out _).Count == 0,
        "The locked backlog pass does not nominate ordinary gear.");
    var unmappedComparison = new ItemTracking();
    var oldPeer = PrivateOf(ComparisonItem(characterA, "205", (0, 15)));
    SeedInventory(unmappedComparison, characterA, oldPeer);
    unmappedComparison.ObserveItem(characterA, ComparisonItem(characterA, "206", (1013, 20)));
    var incompleteRows = unmappedComparison.Evaluate(comparisonSettings, comparisonCatalog, out var incompleteErrors);
    Check(incompleteRows.Single() is { EntityId: "206", Score: > 0 } &&
        incompleteRows[0].Profile.Contains("comparison incomplete") && incompleteErrors.Single().Contains("unmapped"),
        "An unmapped owned reforge does not erase a valid score; the row and warning explicitly mark the comparison incomplete.");
    SeedInventory(unmappedComparison, characterA, oldPeer,
        PrivateOf(ComparisonItem(characterA, "206", (1013, 20))),
        PrivateOf(ComparisonItem(characterA, "207", (1013, 20))));
    Check(unmappedComparison.Evaluate(comparisonSettings, comparisonCatalog, out var coveredErrors).Count == 0 &&
        coveredErrors.Count == 0,
        "A fully decoded owned piece proves coverage without a leftover warning about an unmapped peer.");
    oldPeer.Info.ReforgeEquipment = ["Helm"];
    SeedInventory(unmappedComparison, characterA, oldPeer, PrivateOf(ComparisonItem(characterA, "206", (1013, 20))));
    Check(unmappedComparison.Evaluate(comparisonSettings, comparisonCatalog, out var unrelatedErrors).Single().EntityId == "206" &&
        unrelatedErrors.Count == 0, "Unmapped gear in another slot does not affect this comparison.");

    var arrowComparison = new ItemTracking();
    var arrows = PrivateOf(ComparisonItem(characterA, "208"));
    arrows.Info.ReforgeEquipment = [];
    arrows.ItemGrade = new() { Category = 5 };
    SeedInventory(arrowComparison, characterA, arrows);
    arrowComparison.ObserveItem(characterA, ComparisonItem(characterA, "209", (1013, 20)));
    Check(arrowComparison.Evaluate(comparisonSettings, comparisonCatalog, out var arrowErrors).Single() is { Score: > 0 } &&
        arrowErrors.Count == 0, "Non-reforged Masterwork arrows cannot cover a wanted line and do not produce comparison warnings.");

    var legacyCatalog = new ReforgeCatalog
    {
        Equipment = [new() { Code = "Gauntlet", FeatureEnabled = true }],
        Effects = [new() { Id = 2200103, Name = "Windmill - Attack Range", Type = "SkillVar", SkillId = 22001,
            SkillVar = "3", BaseMaxLevel = 20, Equipment = ["Gauntlet"], FeatureEnabled = true }]
    };
    var legacySettings = new Settings { Slots = ["Hands"],
        Preferences = new() { ["Hands"] = new() { ["shared"] = new() { [2200103] = new() { Importance = 4 } } } } };
    var legacyUpgrade = JsonSerializer.Deserialize<ItemUpgrade>(
        """{"type":7,"stat":155,"value_type":0,"value":15,"skill_id":22001,"skill_var":3,"check_type":0,"check":"0A00000000000000"}""",
        SettingsStore.JsonOptions) ?? throw new InvalidDataException("Missing legacy upgrade fixture.");
    var legacyPeer = PrivateOf(ComparisonItem(characterA, "210"));
    legacyPeer.Info.ReforgeEquipment = ["Gauntlet"];
    legacyPeer.Upgrades = [legacyUpgrade];
    var legacyCandidate = ComparisonItem(characterA, "211", (2200103, 15));
    var legacyCandidateItem = PrivateOf(legacyCandidate);
    legacyCandidateItem.Info.ReforgeEquipment = ["Gauntlet"];
    legacyCandidate.Data = JsonSerializer.SerializeToElement(legacyCandidateItem, SettingsStore.JsonOptions);
    var legacyComparison = new ItemTracking();
    SeedInventory(legacyComparison, characterA, legacyPeer);
    legacyComparison.ObserveItem(characterA, legacyCandidate);
    Check(legacyComparison.Evaluate(legacySettings, legacyCatalog, out var legacyErrors).Count == 0 && legacyErrors.Count == 0,
        "The event Windmill range 15/20 reforge resolves by skill/variable and covers an equal modern line.");
    SeedInventory(legacyComparison, characterA);
    legacyCandidateItem.Upgrades = [legacyUpgrade];
    legacyCandidate.Data = JsonSerializer.SerializeToElement(legacyCandidateItem, SettingsStore.JsonOptions);
    legacyComparison.ObserveItem(characterA, legacyCandidate);
    var legacyRows = legacyComparison.Evaluate(legacySettings, legacyCatalog, out legacyErrors);
    Check(legacyRows.Single() is { Score: 3 } && legacyRows[0].Lines.Contains("15/20") && legacyErrors.Count == 0,
        "A legacy candidate's raw value 15 is its rank, not its 11.25% tooltip bonus.");
    legacyCatalog.Effects.Add(new() { Id = 2200199, Type = "SkillVar", SkillId = 22001, SkillVar = "3",
        BaseMaxLevel = 20, Equipment = ["Gauntlet"], FeatureEnabled = true });
    Check(legacyComparison.Evaluate(legacySettings, legacyCatalog, out var ambiguousErrors).Count == 0 &&
        ambiguousErrors.Single().Contains("ambiguous"),
        "Ambiguous legacy catalog identities remain explicit errors rather than guessed scores.");

    var elements = new[] { (Stat: 94, Id: 2000u, Type: "alchemy_fire"), (Stat: 95, Id: 2002u, Type: "alchemy_earth"),
        (Stat: 96, Id: 2003u, Type: "alchemy_wind"), (Stat: 97, Id: 2001u, Type: "alchemy_water") };
    var cylinderCatalog = new ReforgeCatalog
    {
        Equipment = [new() { Code = "Cylinder", FeatureEnabled = true }],
        Effects = elements.Select(e => new ReforgeEffect
        {
            Id = e.Id, Type = e.Type, Name = e.Type, InitialValue = 1, ValuePerLevel = 1,
            BaseMaxLevel = 20, Equipment = ["Cylinder"], FeatureEnabled = true
        }).ToList()
    };
    var cylinderSettings = new Settings { Slots = ["Main Hand"],
        Preferences = new() { ["Main Hand"] = new() { ["shared"] =
            elements.ToDictionary(e => e.Id, _ => new Preference { Importance = 4 }) } } };
    var legacyCylinder = PrivateOf(SlotItem("230", "Cylinder", true));
    legacyCylinder.Upgrades = elements.Select(e => JsonSerializer.Deserialize<ItemUpgrade>(
        $$"""{"type":7,"handler_id":27,"stat":{{e.Stat}},"value_type":0,"value":10,"check_type":0,"check":"0A00000000000000"}""",
        SettingsStore.JsonOptions) ?? throw new InvalidDataException("Missing legacy cylinder upgrade fixture.")).ToList();
    var cylinderTracking = new ItemTracking();
    SeedInventory(cylinderTracking, characterA, legacyCylinder,
        PrivateOf(SlotItem("231", "Cylinder", false, elements.Select(e => (e.Id, 10u)).ToArray())),
        PrivateOf(SlotItem("232", "Cylinder", false, (2000, 11))));
    Check(cylinderTracking.Evaluate(cylinderSettings, cylinderCatalog, out var cylinderErrors).Single() is
        { EntityId: "232", Score: > 0 } && cylinderErrors.Count == 0,
        "Legacy elemental cylinder reforges cover equal modern rolls and allow a higher roll without a warning.");
    cylinderCatalog.Effects[0].ValuePerLevel = 2;
    Check(cylinderTracking.Evaluate(cylinderSettings, cylinderCatalog, out var unknownCylinderErrors)
        .Any(row => row.EntityId == "231" && row.Profile.Contains("comparison incomplete")) &&
        unknownCylinderErrors.Any(e => e.Contains("unmapped")),
        "A non-unit catalog scale leaves a legacy elemental reforge unresolved.");

    var outfitCatalog = new ReforgeCatalog
    {
        Equipment = [new() { Code = "ClothArmor", FeatureEnabled = true }],
        Effects = [
            new() { Id = 3001, Name = "Marionette Min Damage", BaseMaxLevel = 20, Equipment = ["ClothArmor"], FeatureEnabled = true },
            new() { Id = 5, Name = "Luck", BaseMaxLevel = 20, Equipment = ["ClothArmor"], FeatureEnabled = true },
            new() { Id = 2700502, Name = "Spinning Slasher - Damage", Type = "SkillVar", SkillId = 27005,
                SkillVar = "2", BaseMaxLevel = 20, Equipment = ["ClothArmor"], FeatureEnabled = true }
        ]
    };
    var outfitSettings = new Settings { Slots = ["Body"],
        Preferences = new() { ["Body"] = new() { ["shared"] = new() { [5] = new() { Importance = 4 } } } } };
    var outfitCandidate = ComparisonItem(characterA, "212", (5, 9));
    var outfit = PrivateOf(ComparisonItem(characterA, "213"));
    outfit.Info.ReforgeEquipment = ["ClothArmor"];
    outfit.Upgrades = JsonSerializer.Deserialize<List<ItemUpgrade>>(
        """
        [
          {"type":7,"stat":177,"value_type":0,"value":15,"check_type":0,"check":"0A00000000000000"},
          {"type":7,"stat":14,"value_type":0,"value":9,"check_type":0,"check":"0A00000000000000"},
          {"type":7,"stat":155,"value_type":0,"value":18,"skill_id":27005,"skill_var":2,"check_type":0,"check":"0A00000000000000"}
        ]
        """, SettingsStore.JsonOptions) ?? throw new InvalidDataException("Missing outfit reforge fixture.");
    var outfitCandidateItem = PrivateOf(outfitCandidate);
    outfitCandidateItem.Info.ReforgeEquipment = ["ClothArmor"];
    outfitCandidate.Data = JsonSerializer.SerializeToElement(outfitCandidateItem, SettingsStore.JsonOptions);
    var outfitComparison = new ItemTracking();
    SeedInventory(outfitComparison, characterA, outfit);
    outfitComparison.ObserveItem(characterA, outfitCandidate);
    Check(outfitComparison.Evaluate(outfitSettings, outfitCatalog, out var outfitErrors).Count == 0 &&
        outfitErrors.Count == 0, "The observed outfit reforges decode and cover an equal Luck candidate.");


    var combinations = new ItemTracking();
    SeedInventory(combinations, characterA,
        PrivateOf(ComparisonItem(characterA, "300", (1013, 20))),
        PrivateOf(ComparisonItem(characterA, "301", (1014, 20))));
    var dual = ComparisonItem(characterA, "302", (1013, 20), (1014, 20));
    combinations.ObserveItem(characterA, dual);
    Check(combinations.Evaluate(comparisonSettings, comparisonCatalog, out _).Single(r => !r.IsDiscard).EntityId == "302",
        "Separate owned pieces cannot be combined to hide a useful dual-line pickup.");
    SeedInventory(combinations, characterA, PrivateOf(dual),
        PrivateOf(ComparisonItem(characterA, "303", (1013, 20), (1014, 21))));
    Check(combinations.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 0,
        "One owned piece covering every wanted line at equal or higher levels suppresses the pickup.");

    var ties = new ItemTracking();
    SeedInventory(ties, characterA);
    ties.ObserveItem(characterA, ComparisonItem(characterA, "400", (1013, 20)));
    ties.ObserveItem(characterA, ComparisonItem(characterA, "401", (1013, 20)));
    Check(ties.Evaluate(comparisonSettings, comparisonCatalog, out _).Single().EntityId == "400",
        "Equal new pickups retain one recommendation instead of hiding one another.");
    ties.ObserveItem(characterA, ComparisonItem(characterA, "402", (1013, 21)));
    Check(ties.Evaluate(comparisonSettings, comparisonCatalog, out _).Single(r => !r.IsDiscard).EntityId == "402",
        "A later strictly better pickup replaces weaker recommendations.");
    ties.InvalidateInventory(characterA.Id, "Test capture gap");
    Check(ties.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 0 && ties.InventoryWarnings.Count > 0,
        "Incomplete inventory coverage pauses recommendations and reports a warning.");

    var clocked = new ItemTracking();
    var serverTime = DateTimeOffset.UtcNow.AddMinutes(-5);
    var clockedSnapshot = new InventorySnapshot { ClientId = characterA.Id, CharacterId = characterA.CharacterId,
        ServerTime = serverTime, Complete = true, Items = [] };
    clocked.ApplyInventory(characterA, clockedSnapshot);
    clocked.InvalidateInventory(characterA.Id, "Refreshing after a gap");
    clockedSnapshot.ServerTime = serverTime.AddSeconds(1);
    clocked.ApplyInventory(characterA, clockedSnapshot);
    Check(clocked.InventoryWarnings.Count == 0,
        "A host clock ahead of Airgetlam must not prevent a newer authoritative inventory from recovering after a gap.");

    var removals = new ItemTracking();
    SeedInventory(removals, characterA, PrivateOf(ComparisonItem(characterA, "500", (1013, 20))));
    removals.ObserveItem(characterA, ComparisonItem(characterA, "501", (1013, 15)));
    var removal = new ObservationEvent
    {
        Kind = "packet", Direction = "inbound", Schema = "ItemRemove", Status = "decoded", ObservedAt = DateTimeOffset.UtcNow,
        Data = JsonSerializer.SerializeToElement(new ItemRemoval { EntityId = characterA.CharacterId, ItemEntityId = "500" },
            SettingsStore.JsonOptions)
    };
    var petRemoval = new ObservationEvent
    {
        Kind = "packet", Direction = "inbound", Schema = "ItemRemove", Status = "decoded",
        ObservedAt = removal.ObservedAt,
        Data = JsonSerializer.SerializeToElement(new { entity_id = "4504699138998273", entity_id_class = "pet", item_entity_id = "500", pocket = 2 })
    };
    removals.ObserveItem(characterA, petRemoval);
    Check(removals.InventoryWarnings.Count == 0 && removals.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 0,
        "A pet bag removal preserves the character inventory baseline and comparison gear.");
    petRemoval.Data = JsonSerializer.SerializeToElement(new { entity_id = "4503599627370504", entity_id_class = "character", item_entity_id = "500", pocket = 2 });
    try
    {
        removals.ObserveItem(characterA, petRemoval);
        throw new Exception("Another character's removal should still be rejected.");
    }
    catch (InvalidDataException) { }
    removals.ObserveItem(characterA, removal);
    Check(removals.Evaluate(comparisonSettings, comparisonCatalog, out _).Single().EntityId == "501",
        "Removed owned gear no longer suppresses a remaining pickup.");
    removal.ObservedAt = DateTimeOffset.UtcNow;
    removal.Data = JsonSerializer.SerializeToElement(new ItemRemoval { EntityId = characterA.CharacterId, ItemEntityId = "501" },
        SettingsStore.JsonOptions);
    removals.ObserveItem(characterA, removal);
    Check(removals.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 0,
        "A removed pickup is not retained as a keep recommendation.");

    var special = new ItemTracking();
    SeedInventory(special, characterA, PrivateOf(ComparisonItem(characterA, "600", (1014, 20))));
    var specialPickup = ComparisonItem(characterA, "601", (1014, 1));
    var masterwork = PrivateOf(specialPickup);
    masterwork.ItemGrade = new() { Category = 5 };
    specialPickup.Data = JsonSerializer.SerializeToElement(masterwork, SettingsStore.JsonOptions);
    var specialSettings = new Settings { Slots = ["Body"] };
    special.ObserveItem(characterA, specialPickup);
    Check(special.Evaluate(specialSettings, comparisonCatalog, out _).Single() is
        { EntityId: "601", Score: 0, IsHighlighted: true, Profile: "Masterwork" },
        "A confirmed Masterwork pickup is shown even with no wanted reforges.");
    specialSettings.Highlights.Masterwork = false;
    Check(special.Evaluate(specialSettings, comparisonCatalog, out _).Count == 0,
        "Disabling Masterwork highlighting re-filters the retained pickup.");
    specialSettings.HighlightedItemIds.Add(masterwork.Info.ItemId);
    Check(special.Evaluate(specialSettings, comparisonCatalog, out _).Single().IsHighlighted,
        "Explicitly highlighted gear is also shown at score zero.");
    specialSettings.Preferences["Body"] = new() { ["equipment:ClothArmorComm"] = new() { [1014] = new() { Importance = 4 } } };
    Check(special.Evaluate(specialSettings, comparisonCatalog, out _).Single() is { Score: > 0, IsHighlighted: true },
        "Better owned reforges cannot suppress a highlighted pickup.");
    specialSettings.IgnoredItemIds.Add(masterwork.Info.ItemId);
    Check(special.Evaluate(specialSettings, comparisonCatalog, out _).Single().IsHighlighted,
        "Ground ignores preserve gear highlights.");
    specialSettings.IgnoredItemIds.Clear();
    special.InvalidateInventory(characterA.Id, "test incomplete baseline");
    Check(special.Evaluate(specialSettings, comparisonCatalog, out _).Single().EntityId == "601" &&
        special.InventoryWarnings.Count > 0, "Highlighting does not guess inventory comparisons when the baseline is incomplete.");
    special.ObserveItem(characterA, new ObservationEvent
    {
        Kind = "packet", Direction = "inbound", Schema = "ItemRemove", Status = "decoded", ObservedAt = DateTimeOffset.UtcNow,
        Data = JsonSerializer.SerializeToElement(new ItemRemoval { EntityId = characterA.CharacterId, ItemEntityId = "601" },
            SettingsStore.JsonOptions)
    });
    Check(special.Evaluate(specialSettings, comparisonCatalog, out _).Count == 0,
        "Scrapped highlighted pickups are removed too, not retained as best gear.");

    ObservationEvent DungeonItem(CaptureClient client, string entity, bool? locked)
    {
        var entry = ComparisonItem(client, entity, (1013, 20));
        entry.Schema = "ItemUpdate";
        entry.Acquisition = "";
        var item = PrivateOf(entry);
        item.DungeonLoot = new() { Locked = locked, Reason = locked is null ? "Conflicting IMRSS values." : "" };
        entry.Data = JsonSerializer.SerializeToElement(item, SettingsStore.JsonOptions);
        return entry;
    }
    foreach (bool secondary in new[] { false, true })
    {
        var spiritTracking = new ItemTracking();
        var spirit = PrivateOf(DungeonItem(characterA, "805", false));
        if (secondary) spirit.Metadata2 = new() { NewEgo = true };
        else spirit.Metadata = new() { NewEgo = true };
        SeedInventory(spiritTracking, characterA, spirit, PrivateOf(DungeonItem(characterA, "806", false)));
        Check(spiritTracking.Evaluate(new Settings { Slots = ["Body"], HighlightedItemIds = [4001] },
            comparisonCatalog, out _).Single().EntityId == "806",
            "A spirit overrides the unlocked dungeon flag and highlighting, in either metadata map.");
        Check(spiritTracking.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 0,
            "A spirit weapon is kept gear and suppresses an equally reforged unlocked candidate.");
    }
    var spiritConversion = new ItemTracking();
    SeedInventory(spiritConversion, characterA);
    var beforeSpirit = ComparisonItem(characterA, "807", (1013, 20));
    spiritConversion.ObserveItem(characterA, beforeSpirit);
    Check(spiritConversion.Evaluate(comparisonSettings, comparisonCatalog, out _).Single().EntityId == "807",
        "An ordinary unspirited pickup remains eligible.");
    var afterSpirit = ComparisonItem(characterA, "807", (1013, 20));
    afterSpirit.Schema = "ItemUpdate";
    afterSpirit.Acquisition = "";
    var converted = PrivateOf(afterSpirit);
    converted.Metadata = new() { NewEgo = true };
    afterSpirit.Data = JsonSerializer.SerializeToElement(converted, SettingsStore.JsonOptions);
    spiritConversion.ObserveItem(characterA, afterSpirit);
    Check(spiritConversion.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 0,
        "Adding a spirit removes even a previously acquired ordinary weapon from New Gear.");
    beforeSpirit.ObservedAt = afterSpirit.ObservedAt.AddSeconds(-1);
    spiritConversion.ObserveItem(characterA, beforeSpirit);
    Check(spiritConversion.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 0,
        "An old unspirited update cannot undo a newer spirit conversion.");
    var noSpirit = PrivateOf(DungeonItem(characterA, "808", false));
    noSpirit.Metadata = JsonSerializer.Deserialize<ItemMetadata>("""{"NEW_EGO":false,"IMEEXP":"10"}""", SettingsStore.JsonOptions);
    SeedInventory(spiritConversion, characterA, noSpirit);
    Check(spiritConversion.Evaluate(comparisonSettings, comparisonCatalog, out _).Single().EntityId == "808",
        "An EXP bonus or explicit false spirit marker does not lock ordinary dungeon gear.");

    var dungeon = new ItemTracking();
    var looseA = PrivateOf(DungeonItem(characterA, "802", false));
    var looseB = PrivateOf(DungeonItem(characterA, "803", false));
    SeedInventory(dungeon, characterA, PrivateOf(ComparisonItem(characterA, "800", (1013, 10))), looseA, looseB);
    var dungeonRows = dungeon.Evaluate(comparisonSettings, comparisonCatalog, out var dungeonErrors);
    Check(dungeonRows.Single(r => r.IsDiscard).EntityId == "800" && dungeonRows.Where(r => !r.IsDiscard).Select(r => r.EntityId).Order().SequenceEqual(new[] { "802", "803" }) &&
        dungeonRows.All(r => r.Character == characterA.Label) && dungeonErrors.Count == 0,
        "Opening late discovers all unlocked dungeon gear, and provisional copies do not suppress each other.");
    var firstSeen = dungeonRows.Single(r => r.EntityId == "802").AcquiredAt;
    SeedInventory(dungeon, characterA, looseA, looseB);
    Check(dungeon.Evaluate(comparisonSettings, comparisonCatalog, out _).Single(r => r.EntityId == "802").AcquiredAt == firstSeen,
        "Inventory refresh does not reset an unlocked item's first-seen time.");
    var dungeonHighlights = new Settings { Slots = ["Body"], HighlightedItemIds = [4001] };
    var seal = DungeonItem(characterA, "802", true);
    dungeon.ObserveItem(characterA, seal);
    Check(dungeon.Evaluate(dungeonHighlights, comparisonCatalog, out _).Single().EntityId == "803",
        "Locking removes dungeon gear from New Gear even when its item type is highlighted.");
    Check(dungeon.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 0,
        "A locked dungeon item now counts as kept gear and can suppress a matching provisional item.");
    var staleUnlock = DungeonItem(characterA, "802", false);
    staleUnlock.ObservedAt = seal.ObservedAt.AddSeconds(-1);
    dungeon.ObserveItem(characterA, staleUnlock);
    Check(dungeon.Evaluate(dungeonHighlights, comparisonCatalog, out _).Single().EntityId == "803",
        "An older unlock update cannot undo a newer locked state.");
    var unseal = DungeonItem(characterA, "802", false);
    dungeon.ObserveItem(characterA, unseal);
    dungeon.ObserveItem(characterA, seal);
    Check(dungeon.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 2,
        "Unlocking returns gear to provisional status, and a stale lock cannot remove it.");
    dungeon.ObserveItem(characterA, new ObservationEvent
    {
        Kind = "packet", Direction = "inbound", Schema = "ItemRemove", Status = "decoded", ObservedAt = DateTimeOffset.UtcNow,
        Data = JsonSerializer.SerializeToElement(new ItemRemoval { EntityId = characterA.CharacterId, ItemEntityId = "803" },
            SettingsStore.JsonOptions)
    });
    Check(dungeon.Evaluate(dungeonHighlights, comparisonCatalog, out _).Single().EntityId == "802",
        "Destroyed unlocked dungeon gear disappears rather than remaining a recommendation.");
    SeedInventory(dungeon, characterA);
    Check(dungeon.Evaluate(dungeonHighlights, comparisonCatalog, out _).Count == 0,
        "Inventory reconciliation also removes missing provisional gear.");
    var manyDungeon = new ItemTracking();
    SeedInventory(manyDungeon, characterA, Enumerable.Range(10000, 502)
        .Select(id => PrivateOf(DungeonItem(characterA, id.ToString(), false))).ToArray());
    Check(manyDungeon.Evaluate(comparisonSettings, comparisonCatalog, out _).Count == 502 && !manyDungeon.HistoryLimited,
        "All currently unlocked gear survives the 500-entry historical pickup limit.");
    var unknownDungeon = new ItemTracking();
    SeedInventory(unknownDungeon, characterA, PrivateOf(DungeonItem(characterA, "804", null)));
    Check(unknownDungeon.Evaluate(dungeonHighlights, comparisonCatalog, out var unknownDungeonErrors).Count == 0 &&
        unknownDungeonErrors.Single().Contains("Conflicting IMRSS"),
        "Unknown dungeon lock state is explicitly reported, not guessed to be unlocked.");

    var historyQueries = new List<string>();
    foreach (bool duplicate in new[] { false, true })
    {
        using var api = new AirgetlamClient(new FixtureHandler(request =>
        {
            historyQueries.Add(request.RequestUri!.PathAndQuery);
            return JsonSerializer.Serialize(duplicate ? new[] { savedOrbHistory[0], savedOrbHistory[0] } : savedOrbHistory,
                SettingsStore.JsonOptions);
        }));
        await CheckValidation(api.OrbHistoryAsync(new Uri("http://localhost:8318"), CancellationToken.None),
            duplicate, "Duplicate orb history");
    }

    CheckRequests(historyQueries, 2, "/api/v2/players?orb_usage=true");

    var inventoryQueries = new List<string>();
    foreach (bool mismatched in new[] { false, true })
    {
        using var api = new AirgetlamClient(new FixtureHandler(request =>
        {
            inventoryQueries.Add(request.RequestUri!.PathAndQuery);
            return JsonSerializer.Serialize(new InventorySnapshot
            {
                Version = 2, ClientId = mismatched ? "another-client" : characterA.Id, CharacterId = characterA.CharacterId,
                ServerTime = DateTimeOffset.UtcNow, Complete = false, Reason = "Log in again.", Items = []
            }, SettingsStore.JsonOptions);
        }));
        await CheckValidation(api.InventoryAsync(new Uri("http://localhost:8318"), characterA.Id, CancellationToken.None),
            mismatched, "Inventory client mismatch");
    }

    CheckRequests(inventoryQueries, 2, "/api/v2/inventory?client=capture-a");

    var eventOptions = new JsonSerializerOptions(SettingsStore.JsonOptions)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
    };
    var eventQueries = new List<string>();
    foreach (string clientId in new[] { characterA.Id, "wrong-client" })
    {
        using var api = new AirgetlamClient(new FixtureHandler(request =>
        {
            eventQueries.Add(request.RequestUri!.PathAndQuery);
            return JsonSerializer.Serialize(new ObservationEvent
            {
                Version = 2, ClientId = clientId, Kind = "ready", ObservedAt = DateTimeOffset.UtcNow
            }, eventOptions) + "\n" + JsonSerializer.Serialize(acquisition, eventOptions) + "\n";
        }));
        bool rejected = false;
        int received = 0;
        try
        {
            await foreach (var entry in api.ItemEventsAsync(new Uri("http://localhost:8318"), characterA.Id, CancellationToken.None))
            {
                received++;
                if (entry.Kind == "packet")
                {
                    Check(entry.Data.GetProperty("owner_id").GetString() == characterA.CharacterId,
                        "Streamed item data preserves 64-bit owner identity.");
                    break;
                }
            }
        }
        catch (InvalidDataException) { rejected = true; }
        Check(clientId == characterA.Id ? !rejected && received == 2 : rejected && received == 0,
            "NDJSON item events validate client attribution before exposing observations.");
    }

    CheckRequests(eventQueries, 2, "/api/v2/events?schemas=ItemNew,ItemUpdate,ItemRemove,ItemAmount," +
        "DungeonInfo,TradePartnerInfo,TradeInfo,TradeComplete,TradeCancelR,ItemAppears,EntitiesAppear&client=capture-a");

    using (var compat = new AirgetlamClient(new LegacyViewerHandler()))
    {
        await CheckReady(compat.ItemEventsAsync(new Uri("http://localhost:8318"), "capture-a", CancellationToken.None),
            "Unsupported drop events must still yield a ready inventory stream.");
    }

    if (args.Contains("--observations"))
    {
        using var api = new AirgetlamClient();
        var clients = await api.LootAsync(new Uri("http://127.0.0.1:8318"), CancellationToken.None);
        Check(clients.Count > 0 && clients.All(c => c.Error.Length == 0),
            "Live floor snapshots and persisted character names load from updated Airgetlam.");
        Check(clients.All(c => c.State?.ShineseekerChests is not null), "Every live client exposes the chest observation contract.");
        var baselineOnly = new ItemTracking();
        var liveUnlocked = new HashSet<(string Owner, string Entity)>();
        var liveSpirits = new HashSet<(string Owner, string Entity)>();
        var spiritItemIds = new HashSet<uint>();
        foreach (var client in clients)
        {
            var inventory = await api.InventoryAsync(new Uri("http://127.0.0.1:8318"), client.Client.Id, CancellationToken.None);
            baselineOnly.ApplyInventory(client.Client, inventory);
            foreach (var item in inventory.Items.Where(i => i.DungeonLoot is { Locked: false }))
                liveUnlocked.Add((item.OwnerId, item.EntityId));
            foreach (var item in inventory.Items.Where(i => i.HasSpirit))
            {
                liveSpirits.Add((item.OwnerId, item.EntityId));
                spiritItemIds.Add(item.Info.ItemId);
            }
        }
        Check(baselineOnly.Evaluate(evaluatedSettings, fixtureCatalog, out _)
            .All(row => row.IsDiscard || row.IsHighlighted || liveUnlocked.Contains((row.CharacterId, row.EntityId))),
            "Real inventory snapshots only nominate unlocked dungeon gear, not ordinary existing equipment.");
        Check(baselineOnly.Evaluate(new Settings { Slots = ["Body"], HighlightedItemIds = spiritItemIds.ToList() },
            fixtureCatalog, out _).All(row => !liveSpirits.Contains((row.CharacterId, row.EntityId))),
            "Real spirit weapons stay out of New Gear even when their item types are explicitly highlighted.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await CheckReady(api.ItemEventsAsync(new Uri("http://127.0.0.1:8318"), clients[0].Client.Id, timeout.Token),
            "The live client-scoped item stream opens with a validated ready event.");
    }

    if (args.Contains("--live"))
    {
        using var api = new AirgetlamClient();
        var liveCatalog = await api.CatalogAsync(new Uri("http://127.0.0.1:8318"), CancellationToken.None);
        using var http = new HttpClient();
        var original = JsonNode.Parse(await http.GetStringAsync("http://127.0.0.1:8319/api/reforges"))
            ?? throw new InvalidDataException("Legacy catalog is missing.");
        foreach (var slotNode in original["slot_views"]?.AsArray() ?? throw new InvalidDataException("Legacy slot views missing."))
        {
            string slot = slotNode?["id"]?.GetValue<string>() ?? throw new InvalidDataException("Missing slot ID.");
            var actual = Reforges.Lists(liveCatalog, slot);
            foreach (var expected in slotNode?["sublists"]?.AsArray() ?? throw new InvalidDataException("Missing sublists."))
            {
                string id = expected?["id"]?.GetValue<string>() ?? throw new InvalidDataException("Missing list ID.");
                var ids = expected?["effects"]?.AsArray().Select(e => e?["id"]?.GetValue<uint>() ?? 0).ToArray() ?? [];
                Check(actual.Single(l => l.Id == id).Effects.Select(e => e.Id).SequenceEqual(ids), $"{slot}/{id} matches original catalog grouping.");
            }
            var shared = slotNode?["shared_effects"]?.AsArray().Select(e => e?["id"]?.GetValue<uint>() ?? 0).ToArray() ?? [];
            if (shared.Length > 0)
                Check(actual[0].Id == "shared" && actual[0].Effects.Select(e => e.Id).SequenceEqual(shared), $"{slot} shared effects preserve exact IDs.");
        }
        var liveLoot = await api.LootAsync(new Uri("http://127.0.0.1:8318"), CancellationToken.None);
        Check(liveLoot.Count > 0 && liveLoot.All(l => l.Error.Length == 0), "Direct Airgetlam loot works without Looted web API.");
    }

    if (args.FirstOrDefault(a => a.StartsWith("--settings=", StringComparison.Ordinal)) is { } settingsArg)
    {
        string source = settingsArg["--settings=".Length..];
        string copy = Path.Combine(scratch, "existing-settings.json");
        File.Copy(source, copy);
        var existingStore = new SettingsStore(copy);
        var existing = existingStore.Load();
        var before = JsonSerializer.SerializeToNode(existing, SettingsStore.JsonOptions);
        existingStore.Save(existing);
        Check(JsonNode.DeepEquals(before, JsonSerializer.SerializeToNode(existingStore.Load(), SettingsStore.JsonOptions)),
            "Actual existing preferences round-trip exactly through native storage.");
        Check(File.ReadAllBytes(source).SequenceEqual(File.ReadAllBytes(copy + ".before-native.bak")),
            "Actual preference source remains untouched and copied backup is exact.");
    }
    Console.WriteLine($"Passed {checks} native Looted checks.");
}
finally
{
    Directory.Delete(scratch, true);
}

sealed class FixtureHandler(Func<HttpRequestMessage, string> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(respond(request), Encoding.UTF8, "application/json")
        });
}

sealed class LegacyViewerHandler : HttpMessageHandler
{
    private int calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var query = request.RequestUri!.Query;
        if (!query.Contains("client=capture-a") || !query.Contains("ItemNew") || !query.Contains("TradeCancelR"))
            throw new InvalidOperationException("Missing inventory scope");
        if (++calls == 1 && query.Contains("ItemAppears"))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        if (calls != 2 || query.Contains("Appears")) throw new InvalidOperationException("Incorrect fallback");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new StringContent("""{"version":2,"client_id":"capture-a","kind":"ready","observed_at":"2026-12-26T00:00:00Z"}""")
        });
    }
}
