using System.IO;
using System.Text.Json;

namespace Looted;

public sealed record SeenItem(uint ItemId, string Name, string Character, string Source, DateTimeOffset LastSeen,
    ushort Quantity = 0, string Colors = "", string Category = "", ulong? CheckValue = null);
public sealed record AcquiredItem(string CharacterId, string Character, PrivateItem Item, DateTimeOffset AcquiredAt, DateTimeOffset ObservedAt);
public sealed record GearEvaluation(string CharacterId, string Character, string Name, uint ItemId, string EntityId,
    string Profile, double Score, string Lines, DateTimeOffset AcquiredAt, bool IsHighlighted,
    ushort Quantity = 0, string Colors = "", string Category = "", bool IsDiscard = false);

public sealed class ItemTracking
{
    private readonly Dictionary<string, string> entityOwners = [];
    private readonly Dictionary<string, (string Owner, ulong Session, ulong Sequence)> cursors = [];
    internal long OrbRevision { get; private set; }
    internal long GearRevision { get; private set; }
    internal long RecentRevision { get; private set; }
    private readonly Dictionary<uint, SeenItem> recent = [];
    private readonly Dictionary<string, OrbUsage> orbUsage = [];
    private readonly Dictionary<string, uint> characterRaces = [];
    private readonly Dictionary<string, string> orbCharacters = [];
    private readonly Dictionary<(string Owner, string Entity), AcquiredItem> acquired = [];
    private readonly Dictionary<(string Owner, string Entity),
        (PrivateItem Item, DateTimeOffset At, DateTimeOffset? UnlockedAt, string Character)> owned = [];
    private readonly Dictionary<string, (string Owner, string Character, bool Complete, bool AmountsComplete, string Reason, DateTimeOffset At)> baselines = [];
    public IReadOnlyCollection<SeenItem> Recent => recent.Values;
    public bool HistoryLimited { get; private set; }
    public IReadOnlyList<string> InventoryWarnings => baselines.Count == 0
        ? ["Inventory baseline not loaded; pickup comparisons paused."]
        : baselines.Values.Where(b => !b.Complete).Select(b => $"{b.Character}: {b.Reason}").Distinct().ToArray();

    public void UpdateClient(CaptureClient client)
    {
        if (!baselines.TryGetValue(client.Id, out var previous))
            baselines[client.Id] = (client.CharacterId, client.Label, false, false,
                "Inventory baseline not loaded; pickup comparisons paused.", default);
        else if (!string.IsNullOrEmpty(previous.Owner) && previous.Owner != client.CharacterId)
            baselines[client.Id] = (client.CharacterId, client.Label, false, false,
                "Character changed; refreshing Airgetlam's inventory baseline.", previous.At);
        else
            baselines[client.Id] = (previous.Owner, client.Label, previous.Complete, previous.AmountsComplete, previous.Reason, previous.At);
    }

    internal void ForgetInventoryBaseline(string clientId)
    {
        cursors.Remove(clientId);
        baselines.Remove(clientId);
    }

    public void InvalidateInventory(string clientId, string reason)
    {
        cursors.Remove(clientId);
        var previous = baselines.GetValueOrDefault(clientId);
        baselines[clientId] = (previous.Owner, previous.Character ?? clientId, false, false, reason, previous.At);
    }

    public void ApplyInventory(CaptureClient client, InventorySnapshot snapshot, uint race = 0)
    {
        if (snapshot.ClientId != client.Id ||
            (!string.IsNullOrEmpty(snapshot.CharacterId) && snapshot.CharacterId != client.CharacterId) ||
            snapshot.Items is null ||
            snapshot.Items.Select(i => i?.EntityId).Distinct().Count() != snapshot.Items.Count)
            throw new InvalidDataException("Mismatched client or character, or duplicate inventory baseline.");
        foreach (var item in snapshot.Items)
        {
            Validate(item);
            if (item.OwnerId != snapshot.CharacterId || item.OwnerClass is not ("" or "character"))
                throw new InvalidDataException("Inventory baseline contains another owner's item.");
        }
        if (baselines.TryGetValue(client.Id, out var previous) && previous.At > snapshot.ServerTime) return;
        if (snapshot.Complete && !snapshot.Stale && snapshot.Session > 0)
            cursors[client.Id] = (snapshot.CharacterId, snapshot.Session, snapshot.Sequence);
        else cursors.Remove(client.Id);
        GearRevision++;
        if (previous.Owner != snapshot.CharacterId || previous.Character != client.Label ||
            previous.Complete != snapshot.Complete || previous.AmountsComplete != snapshot.AmountsComplete ||
            previous.Reason != snapshot.Reason) OrbRevision++;
        baselines[client.Id] = (snapshot.CharacterId, client.Label,
            snapshot.Complete, snapshot.AmountsComplete, snapshot.Reason, snapshot.ServerTime);
        if (!string.IsNullOrEmpty(snapshot.CharacterId))
        {
            if (client.Name.Length > 0 || !orbCharacters.ContainsKey(snapshot.CharacterId))
                orbCharacters[snapshot.CharacterId] = client.Label;
            characterRaces[snapshot.CharacterId] = race;
        }
        if (snapshot.ShineseekerOrbUsage is { } usage)
            StoreOrbUsage(snapshot.CharacterId, usage);
        else if (orbUsage.Remove(snapshot.CharacterId)) OrbRevision++;
        var present = snapshot.Items.Select(i => i.EntityId).ToHashSet();
        foreach (var pair in owned.Where(p => p.Key.Owner == snapshot.CharacterId &&
            p.Value.At <= snapshot.ServerTime && !present.Contains(p.Key.Entity)).ToArray())
        {
            ForgetOwned(pair.Key);
            acquired.Remove(pair.Key);
        }
        foreach (var item in snapshot.Items.Where(item => IsGear(item) || IsOrb(item)))
        {
            if (!StoreOwned(item, snapshot.ServerTime, baselines[client.Id].Character)) continue;
            var key = (item.OwnerId, item.EntityId);
            if (item.DungeonLoot is not null || item.HasSpirit)
            {
                acquired.Remove(key);
                continue;
            }
            if (acquired.TryGetValue(key, out var acquisition) && snapshot.ServerTime >= acquisition.ObservedAt)
                acquired[key] = acquisition with { Item = item, ObservedAt = snapshot.ServerTime };
        }
    }

    public void ObserveGround(ClientLoot snapshot)
    {
        if (snapshot.Error.Length > 0 || snapshot.State is not { UnavailableReason.Length: 0 } state) return;
        foreach (var item in state.GroundLoot)
            Remember(item.Info, snapshot.Client.Label, "Ground", state.ServerTime);
    }

    public void ObserveItem(CaptureClient client, ObservationEvent entry)
    {
        if (entry.Kind != "packet" || entry.Direction != "inbound" || entry.Schema is not ("ItemNew" or "ItemUpdate" or "ItemRemove" or "ItemAmount")) return;
        if (entry.Status != "decoded") throw new InvalidDataException($"{entry.Schema}: {entry.Error}");
        if (entry.Schema == "ItemAmount")
        {
            if (entry.Unread != 0) throw new InvalidDataException("Item amount contains unrecognized fields.");
            var change = entry.Data.Deserialize<ItemAmount>(SettingsStore.JsonOptions);
            if (change is null || change.Amount is null || !ulong.TryParse(change.ItemEntityId, out ulong id) || id == 0)
                throw new InvalidDataException("Incomplete item amount.");
            if (change.EntityId != client.CharacterId) return;
            var amountKey = (change.EntityId, change.ItemEntityId);
            if (owned.TryGetValue(amountKey, out var held) && IsOrb(held.Item) && entry.ObservedAt >= held.At)
            {
                if (held.Item.Info.Amount != change.Amount.Value) OrbRevision++;
                held.Item.Info.Amount = change.Amount.Value;
                owned[amountKey] = (held.Item, entry.ObservedAt, held.UnlockedAt, held.Character);
            }
            return;
        }
        if (entry.Schema == "ItemRemove")
        {
            var removal = entry.Data.Deserialize<ItemRemoval>(SettingsStore.JsonOptions);
            if (removal is null || entry.Unread != 0 ||
                !ulong.TryParse(removal.EntityId, out ulong owner) || owner == 0 ||
                !ulong.TryParse(removal.ItemEntityId, out ulong removed) || removed == 0)
                throw new InvalidDataException("Incomplete item removal.");
            // Pet and partner inventories have their own removal event before
            // the character receives the transferred item.
            if (removal.EntityIdClass is "pet" or "partner") return;
            if (removal.EntityId != client.CharacterId)
                throw new InvalidDataException("Wrong-character item removal.");
            var removedKey = (removal.EntityId, removal.ItemEntityId);
            if (owned.TryGetValue(removedKey, out var held) && held.At <= entry.ObservedAt) ForgetOwned(removedKey);
            if (acquired.TryGetValue(removedKey, out var acquisition) && acquisition.ObservedAt <= entry.ObservedAt)
                acquired.Remove(removedKey);
            return;
        }
        var item = entry.Data.Deserialize<PrivateItem>(SettingsStore.JsonOptions);
        Validate(item, allowUnowned: true);
        if (item is null) throw new InvalidDataException("Empty private item observation.");
        if (entry.Acquisition is not ("" or "ground_pickup"))
            throw new InvalidDataException("Unsupported acquisition source; update Looted.");
        if (item.OwnerId == "0")
        {
            if (entry.Acquisition.Length > 0)
                throw new InvalidDataException("An unowned item cannot be a confirmed character pickup.");
            Remember(item.Info, client.Label, "Unowned item", entry.ObservedAt, item.CheckValue);
            return;
        }
        if (item.OwnerClass.Length > 0 && item.OwnerClass != "character")
        {
            Remember(item.Info, client.Label, "Other inventory", entry.ObservedAt, item.CheckValue);
            return;
        }
        if (item.OwnerId != client.CharacterId)
            throw new InvalidDataException($"Item owner {item.OwnerId} differs from {client.Label}; waiting for character discovery.");
        Remember(item.Info, client.Label, "Inventory", entry.ObservedAt, item.CheckValue);
        if (!IsGear(item) && !IsOrb(item)) return;
        var key = (item.OwnerId, item.EntityId);
        // A baseline may have overtaken this event. Only attach pickup evidence to
        // the same live instance. Never replace the snapshot or revive an absent item.
        if (entry.Session != 0 && cursors.TryGetValue(client.Id, out var activeCursor) &&
            activeCursor.Session != entry.Session && entry.ObservedAt <= baselines[client.Id].At) return;
        if (entry.Sequence > 0 && cursors.TryGetValue(client.Id, out var cursor) &&
            cursor.Owner == client.CharacterId && cursor.Session == entry.Session && entry.Sequence <= cursor.Sequence)
        {
            if (entry.Schema != "ItemNew" || entry.Acquisition != "ground_pickup" || entry.Unread != 0 ||
                !owned.TryGetValue(key, out var current) || current.Item.Info.ItemId != item.Info.ItemId ||
                !IsGear(current.Item) || current.Item.DungeonLoot != null || current.Item.HasSpirit ||
                acquired.ContainsKey(key)) return;
            item = current.Item;
            GearRevision++;
        }
        else if (!StoreOwned(item, entry.ObservedAt, client.Label)) return;
        if (!IsGear(item)) return;
        if (item.DungeonLoot is not null || item.HasSpirit)
        {
            acquired.Remove(key);
            return;
        }
        if (acquired.TryGetValue(key, out var previous))
        {
            if (entry.ObservedAt >= previous.ObservedAt)
                acquired[key] = previous with { Item = item, Character = client.Label, ObservedAt = entry.ObservedAt };
        }
        else if (entry.Schema == "ItemNew" && entry.Acquisition == "ground_pickup")
        {
            var current = owned[key];
            acquired[key] = new(item.OwnerId, client.Label, current.Item, entry.ObservedAt, current.At);
        }
        if (acquired.Count > 500)
        {
            acquired.Remove(acquired.MinBy(pair => pair.Value.AcquiredAt).Key);
            HistoryLimited = true;
        }
    }

    private static void Validate(PrivateItem? item, bool allowUnowned = false)
    {
        if (item?.Info is null || item.Info.ItemId == 0 || !ulong.TryParse(item.EntityId, out ulong entity) || entity == 0 ||
            !ulong.TryParse(item.OwnerId, out ulong owner) ||
            (owner == 0 && !(allowUnowned && item.OwnerClass == "")) || item.OwnerClass is null ||
            item.Upgrades is null || item.Upgrades.Any(u => u is null) || item.DungeonLoot is { Reason: null } ||
            item.Info.ReforgeEquipment is null ||
            item.Info.ReforgeEquipment.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Incomplete private item observation.");
    }

    private static bool IsGear(PrivateItem item) => item.Info.ReforgeEquipment.Count > 0 ||
        item.Upgrades.Any(u => u.Type == 7) || item.ItemGrade?.Category == 5 || item.DungeonLoot is not null || item.HasSpirit;

    private static bool IsOrb(PrivateItem item) => !string.IsNullOrEmpty(item.ShineseekerOrb);

    public void ApplyOrbHistory(IReadOnlyList<PlayerIdentity> characters)
    {
        foreach (var character in characters)
        {
            if (character.ShineseekerOrbUsage is not { } usage)
                throw new InvalidDataException("Remembered character has no orb-use totals.");
            orbCharacters[character.Id] = string.IsNullOrEmpty(character.Name) ? character.Id : character.Name;
            if (EquipmentVariants.GenderForRace(character.Race) != EquipGender.Unknown)
                characterRaces[character.Id] = character.Race;
            StoreOrbUsage(character.Id, usage);
        }
    }

    private void StoreOrbUsage(string owner, OrbUsage usage)
    {
        if (!orbUsage.TryGetValue(owner, out var previous) || usage.AsOf >= previous.AsOf)
        {
            if (previous == null || previous.Total != usage.Total || previous.UnknownEntries != usage.UnknownEntries ||
                previous.Since != usage.Since || previous.Reason != usage.Reason) OrbRevision++;
            orbUsage[owner] = usage;
        }
    }

    internal record OrbCorrection(DateOnly Day, uint Quantity);
    private readonly Dictionary<string, OrbCorrection> corrections;
    public ItemTracking() : this(ReadCorrections()) { }
    internal ItemTracking(Dictionary<string, OrbCorrection> corrections) => this.corrections = corrections;

    private static Dictionary<string, OrbCorrection> ReadCorrections()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Looted", "orb-corrections.json");
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, OrbCorrection>>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.TraceWarning("Cannot read orb corrections: {0}", ex.Message);
            return [];
        }
    }

    internal string OrbSummary(DateOnly today)
    {
        decimal total = 0;
        DateOnly? first = null;
        foreach (var owner in orbCharacters.Keys)
        {
            if (!orbUsage.TryGetValue(owner, out var usage)) continue;
            total += usage.Total;
            if (usage.Since != default)
            {
                var day = DateOnly.FromDateTime(usage.Since.LocalDateTime);
                if (first == null || day < first) first = day;
            }
            if (corrections.GetValueOrDefault(owner) is {} correction)
            {
                total += correction.Quantity;
                if (first == null || correction.Day < first) first = correction.Day;
            }
        }
        if (orbUsage.Count == 0) return "Orb history unavailable";
        string average = first is {} start && today >= start
            ? (total / (today.DayNumber - start.DayNumber + 1)).ToString("N2") : "Unavailable";
        return $"Total {total:N0}   |   Daily average {average}\nTracking since {first?.ToString("MM/dd/yy") ?? "Unavailable"}";
    }

    public IReadOnlyList<OrbUseRow> OrbUseRows() => orbCharacters
        .Select(pair => OrbUse(pair.Key, pair.Value))
        .InCharacterOrder(row => row.Character)
        .ThenBy(row => row.CharacterId, StringComparer.Ordinal).ToArray();

    private OrbUseRow OrbUse(string owner, string character)
    {
        orbUsage.TryGetValue(owner, out var usage);
        string status = usage is null ? "Orb-use tracking unavailable; update Airgetlam." :
            usage.Reason + (usage.UnknownEntries > 0 ? $" {usage.UnknownEntries} entries have unverified use quantities." : "");
        var correction = corrections.GetValueOrDefault(owner);
        if (correction != null) status += $" Includes {correction.Quantity} on {correction.Day:MM/dd/yy}.";
        return new(owner, character, usage is null ? null : (decimal)usage.Total + (correction?.Quantity ?? 0),
            $"Character ID: {owner}. {status}");
    }

    public IReadOnlyList<OrbRow> OrbRows(IReadOnlySet<string>? clients = null) => baselines
        .Where(pair => clients == null || clients.Contains(pair.Key))
        .GroupBy(pair => string.IsNullOrEmpty(pair.Value.Owner) ? "client:" + pair.Key : "owner:" + pair.Value.Owner, StringComparer.Ordinal)
        .Select(group =>
        {
            // Capture paths for the same character share Airgetlam's owner-keyed inventory.
            var baseline = group.Select(pair => pair.Value)
                .OrderByDescending(candidate => candidate.Complete)
                .ThenByDescending(candidate => candidate.AmountsComplete)
                .ThenByDescending(candidate => candidate.At)
                .First();
            bool known = baseline.Complete && !string.IsNullOrEmpty(baseline.Owner);
            var items = owned.Where(pair => pair.Key.Owner == baseline.Owner && IsOrb(pair.Value.Item))
                .Select(pair => pair.Value.Item).ToArray();
            int unknown = items.Where(item => item.ShineseekerOrb is not ("tradable_untagged" or "tradable_owner_tagged" or "tradable_unknown_tag" or "untradable"))
                .Sum(item => (int)item.Info.Amount);
            string status = !known ? baseline.Reason :
                !baseline.AmountsComplete ? "Unverified quantities; capture a fresh login." : "";
            if (known && unknown > 0) status += $" {unknown} orb(s) have unknown tradeability.";
            string Count(bool tradable) => !known ? "?" :

                items.Where(item => tradable ? item.ShineseekerOrb is "tradable_untagged" or "tradable_owner_tagged" or "tradable_unknown_tag" :
                    item.ShineseekerOrb == "untradable").Sum(item => (int)item.Info.Amount) +
                (unknown > 0 ? "+" : "");
            var usage = OrbUse(baseline.Owner, baseline.Character);
            return new OrbRow(baseline.Character, Count(true), Count(false), status.Trim())
            {
                CharacterId = usage.CharacterId,
                Used = usage.Used,
                UsageStatus = usage.UsageStatus
            };
        }).InCharacterOrder(row => row.Character).ToArray();

    private static bool IsUnlockedDungeonLoot(PrivateItem item) => !item.HasSpirit && item.DungeonLoot is { Locked: false };

    private static GearLine DecodeReforgeLine(ItemUpgrade upgrade, IReadOnlyDictionary<uint, ReforgeEffect> effects)
    {
        if (upgrade.ReforgeId > 0 && upgrade.ReforgeLevel > 0 && effects.ContainsKey(upgrade.ReforgeId))
            return new(upgrade.ReforgeId, upgrade.ReforgeLevel);
        if (upgrade.ReforgeId == 0 && upgrade.ReforgeLevel == 0 && upgrade.ValueType == 0 &&
            upgrade.Value > 0 && upgrade.CheckType == 0 && upgrade.Check == "0A00000000000000")
        {
            if (upgrade.Stat == 155 && upgrade.SkillId > 0 && upgrade.SkillVar >= 0)
            {
                var variable = upgrade.SkillVar.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var matches = effects.Values.Where(e => e.Type == "SkillVar" && e.SkillId == upgrade.SkillId &&
                    e.SkillVar == variable).Take(2).ToArray();
                if (matches.Length == 1) return new(matches[0].Id, (uint)upgrade.Value);
            }

            if (upgrade.SkillId == 0 && upgrade.SkillVar == 0)
            {
                // Airgetlam stat codes and client reforge catalog IDs use different numbering.
                if (upgrade.HandlerId == 0x1B)
                {
                    string? legacyType = upgrade.Stat switch
                    {
                        3 => "ManaMax",
                        29 => "lightning",
                        162 => "MWAttackRange",
                        163 => "MWCastingSpeed",
                        195 => "dualgun_attack_max",
                        _ => null
                    };
                    if (legacyType != null)
                    {
                        var matches = effects.Values.Where(e => e.Type == legacyType).Take(2).ToArray();
                        if (matches.Length == 1) return new(matches[0].Id, (uint)upgrade.Value);
                    }
                }
                uint effectId = upgrade.Stat switch
                {
                    14 => 5, // Luck
                    156 => 1006, // Close Range Auto Defense
                    177 => 3001, // Marionette Min Damage
                    _ => 0
                };
                if (effectId != 0 && effects.ContainsKey(effectId))
                    return new(effectId, (uint)upgrade.Value);

                // Legacy metalware records store elemental damage as a stat, without a reforge ID.
                string? elementalType = upgrade.Stat switch
                {
                    94 => "alchemy_fire",
                    95 => "alchemy_earth",
                    96 => "alchemy_wind",
                    97 => "alchemy_water",
                    _ => null
                };
                if (upgrade.HandlerId == 0x1B && elementalType is not null)
                {
                    var matches = effects.Values.Where(e => e.Type == elementalType).Take(2).ToArray();
                    if (matches.Length == 1 && matches[0] is { IsFloat: false, InitialValue: 1, ValuePerLevel: 1 })
                        return new(matches[0].Id, (uint)upgrade.Value);
                }
            }
        }
        throw new InvalidDataException("Reforge ID/level unavailable, ambiguous or absent from catalog; update Airgetlam.");
    }

    private bool StoreOwned(PrivateItem item, DateTimeOffset at, string character)
    {
        if (entityOwners.TryGetValue(item.EntityId, out var other) && other != item.OwnerId)
        {
            var previousKey = (other, item.EntityId);
            if (owned[previousKey].At > at) return false;
            ForgetOwned(previousKey);
            acquired.Remove(previousKey);
        }
        var key = (item.OwnerId, item.EntityId);
        bool present = owned.TryGetValue(key, out var previous);
        if (present && at < previous.At) return false;
        DateTimeOffset? unlockedAt = IsUnlockedDungeonLoot(item)
            ? present && IsUnlockedDungeonLoot(previous.Item) ? previous.UnlockedAt : at
            : present && item.DungeonLoot is { Locked: true } ? previous.UnlockedAt : null;
        entityOwners[item.EntityId] = item.OwnerId;
        if ((IsOrb(item) || present && IsOrb(previous.Item)) && (!present ||
            item.ShineseekerOrb != previous.Item.ShineseekerOrb || item.Info.Amount != previous.Item.Info.Amount))
            OrbRevision++;
        if (IsGear(item) || present && IsGear(previous.Item)) GearRevision++;
        owned[key] = (item, at, unlockedAt, character);
        return true;
    }

    private void ForgetOwned((string Owner, string Entity) key)
    {
        if (!owned.Remove(key, out var old)) return;
        entityOwners.Remove(key.Entity);
        if (IsOrb(old.Item)) OrbRevision++;
        if (IsGear(old.Item)) GearRevision++;
    }

    private void Remember(GroundItemInfo info, string character, string source, DateTimeOffset at, ulong? checkValue = null)
    {
        if (info.ItemId == 0) throw new InvalidDataException("Observed item is missing its item ID.");
        if (!recent.TryGetValue(info.ItemId, out var previous) || at >= previous.LastSeen)
        {
            RecentRevision++;
            recent[info.ItemId] = new(info.ItemId, info.DisplayName, character, source, at,
                info.Amount, string.Join(",", info.Colors ?? []), info.Category, checkValue);
        }
        if (recent.Count > 1000)
        {
            recent.Remove(recent.MinBy(pair => pair.Value.LastSeen).Key);
            HistoryLimited = true;
        }
    }

    private static bool IsKept(PrivateItem item) => item.HasSpirit || item.DungeonLoot is null or { Locked: true };

    private static bool IsWrongGender(PrivateItem item, EquipGender gender)
    {
        var restriction = EquipmentVariants.ForItem(item.Info.ItemId).Gender;
        return gender != EquipGender.Unknown && restriction != EquipGender.Unknown && gender != restriction;
    }

    private static Dictionary<uint, List<(GearLine Line, PrivateItem Donor)>> InheritanceTargets(IEnumerable<PrivateItem> items,
        uint race, IReadOnlyDictionary<uint, Preference> preferences, IReadOnlyDictionary<uint, ReforgeEffect> effects,
        Func<PrivateItem, IReadOnlyDictionary<uint, uint>> normalMaximaFor)
    {
        var gender = EquipmentVariants.GenderForRace(race);
        Dictionary<uint, (uint Level, bool HasUsable, List<PrivateItem> Donors)> best = [];
        foreach (var item in items)
        {
            bool wrongGender = IsWrongGender(item, gender);
            var variant = EquipmentVariants.ForItem(item.Info.ItemId);
            List<GearLine> decoded = [];
            foreach (var upgrade in item.Upgrades.Where(u => u.Type == 7))
            {
                try { decoded.Add(DecodeReforgeLine(upgrade, effects)); }
                catch (InvalidDataException) { continue; }
            }
            GearLine[] eligible;
            try { eligible = Reforges.EligibleLines(decoded, preferences, normalMaximaFor(item)).ToArray(); }
            catch (InvalidDataException) { continue; }
            foreach (var line in eligible)
            {
                if (!best.TryGetValue(line.EffectId, out var current) || line.Level > current.Level)
                    current = (line.Level, false, []);
                if (line.Level != current.Level) continue;
                current.HasUsable |= !wrongGender;
                if (wrongGender && variant.Counterpart != 0 && EquipmentVariants.RaceMatches(variant.Race, race))
                    current.Donors.Add(item);
                best[line.EffectId] = current;
            }
        }
        Dictionary<uint, List<(GearLine Line, PrivateItem Donor)>> targets = [];
        foreach (var (effect, rank) in best)
        {
            if (rank.HasUsable) continue;
            foreach (var donor in rank.Donors)
            {
                uint target = EquipmentVariants.ForItem(donor.Info.ItemId).Counterpart;
                if (!targets.TryGetValue(target, out var lines)) targets[target] = lines = [];
                lines.Add((new(effect, rank.Level), donor));
            }
        }
        return targets;
    }

    public IReadOnlyList<GearEvaluation> Evaluate(Settings settings, ReforgeCatalog catalog, out List<string> errors)
    {
        errors = [];
        List<GearEvaluation> rows = [];
        var effects = catalog.Effects.ToDictionary(e => e.Id);
        var profiles = settings.Slots.SelectMany(slot => Reforges.Lists(catalog, slot)
            .Where(list => list.Id.StartsWith("equipment:", StringComparison.Ordinal))
            .Select(list =>
            {
                Dictionary<uint, Preference> preferences = [];
                var saved = settings.Preferences.GetValueOrDefault(slot);
                if (saved?.GetValueOrDefault("shared") is { } shared)
                    foreach (var pair in shared) preferences[pair.Key] = pair.Value;
                if (saved?.GetValueOrDefault(list.Id) is { } specific)
                    foreach (var pair in specific) preferences[pair.Key] = pair.Value;
                return (Slot: slot, List: list, Codes: list.Id["equipment:".Length..].Split('+'), Preferences: preferences);
            })).ToArray();
        var slotCodes = profiles.GroupBy(p => p.Slot).ToDictionary(g => g.Key,
            g => g.SelectMany(p => p.Codes).ToHashSet(StringComparer.Ordinal));
        var normalMaxima = effects.Values.ToDictionary(e => e.Id, e => e.BaseMaxLevel);
        var accessoryMaxima = effects.Values.ToDictionary(e => e.Id, e => e.BaseMaxLevelAccessory > 0 ? e.BaseMaxLevelAccessory : e.BaseMaxLevel);
        var oneHandedMaxima = effects.Values.ToDictionary(e => e.Id, e => e.BaseMaxLevelOneHandedMelee > 0 ? e.BaseMaxLevelOneHandedMelee : e.BaseMaxLevel);
        IReadOnlyDictionary<uint, uint> NormalMaximaFor(PrivateItem item) =>
            item.Info.ReforgeEquipment.Contains("Accessary") ? accessoryMaxima :
            item.Info.ReforgeEquipment.Any(c => c is "OHSword" or "OHAxe" or "OHBlunt") ? oneHandedMaxima : normalMaxima;

        foreach (var held in owned.Values)
            if (!held.Item.HasSpirit && held.Item.DungeonLoot is { Locked: null } loot)
                errors.Add($"{held.Character}: {held.Item.Info.DisplayName}: " +
                    (string.IsNullOrWhiteSpace(loot.Reason)
                        ? "Dungeon-loot lock state unavailable; update Airgetlam." : loot.Reason));
        var candidates = acquired.Values.Concat(owned.Values
            .Where(h => !h.Item.HasSpirit && h.Item.DungeonLoot?.Locked is not null)
            .Select(h => new AcquiredItem(h.Item.OwnerId, h.Character, h.Item, h.UnlockedAt ?? h.At, h.At)));
        var completeOwners = baselines.Values.Where(b => b.Complete).Select(b => b.Owner).ToHashSet();
        var peersByOwner = owned.Where(p => IsKept(p.Value.Item) && p.Value.Item.Upgrades.Any(u => u.Type == 7))
            .ToLookup(p => p.Key.Owner);
        var gearByOwner = owned.Values.Where(h => IsGear(h.Item)).Select(h => h.Item).ToLookup(i => i.OwnerId);
        Dictionary<(string Owner, string Slot, string Profile), Dictionary<uint, List<(GearLine Line, PrivateItem Donor)>>> targetsByProfile = [];
        Dictionary<(string Owner, string Entity), GearEvaluation> displaced = [];
        foreach (var candidate in candidates.OrderByDescending(a => a.AcquiredAt))
        {
            var acquisition = candidate with { Character = orbCharacters.GetValueOrDefault(candidate.CharacterId, candidate.Character) };
            var item = acquisition.Item;
            bool locked = item.DungeonLoot is { Locked: true };
            bool highlighted = settings.HighlightedItemIds.Contains(item.Info.ItemId) ||
                settings.Highlights.Masterwork && item.ItemGrade?.Category == 5;
            bool baselineComplete = completeOwners.Contains(acquisition.CharacterId);
            uint race = characterRaces.GetValueOrDefault(acquisition.CharacterId);
            var gender = EquipmentVariants.GenderForRace(race);
            var variant = EquipmentVariants.ForItem(item.Info.ItemId);
            bool wrongGender = IsWrongGender(item, gender);
            var matchingProfiles = profiles.Where(p => p.Codes.Any(item.Info.ReforgeEquipment.Contains)).ToArray();
            Dictionary<uint, uint> inheritEffects = [];
            // The exact donor becomes wearable through this transfer. Never combine
            // rolls from different donors to justify overwriting a useful piece.
            bool CanOverwrite(PrivateItem donor)
            {
                try
                {
                    var rolls = item.Upgrades.Where(u => u.Type == 7).Select(u => DecodeReforgeLine(u, effects)).ToArray();
                    if (rolls.Length == 0) return true;
                    if (matchingProfiles.Length == 0) return false;
                    foreach (var profile in matchingProfiles)
                    {
                        var keep = Reforges.EligibleLines(rolls, profile.Preferences, NormalMaximaFor(item)).ToArray();
                        if (keep.Length == 0) continue;
                        var codes = profile.Slot is "Head" or "Body" or "Hands" or "Feet" or "Accessories"
                            ? slotCodes[profile.Slot].AsEnumerable() : profile.Codes;
                        if (!gearByOwner[acquisition.CharacterId].Any(other =>
                        {
                            if (other.EntityId == item.EntityId || (other.EntityId != donor.EntityId && IsWrongGender(other, gender)) ||
                                !EquipmentVariants.RaceMatches(EquipmentVariants.ForItem(other.Info.ItemId).Race, race) ||
                                !codes.Any(other.Info.ReforgeEquipment.Contains)) return false;
                            var decoded = other.Upgrades.Where(u => u.Type == 7).Select(u => DecodeReforgeLine(u, effects)).ToArray();
                            var replacement = Reforges.EligibleLines(decoded, profile.Preferences, NormalMaximaFor(other)).ToArray();
                            return keep.All(old => replacement.Any(next => next.EffectId == old.EffectId && next.Level > old.Level));
                        })) return false;
                    }
                    return true;
                }
                catch (InvalidDataException) { return false; }
            }
            if (baselineComplete && variant.Counterpart != 0 && variant.Gender == gender &&
                EquipmentVariants.RaceMatches(variant.Race, race))
            {
                foreach (var profile in matchingProfiles)
                {
                    var key = (acquisition.CharacterId, profile.Slot, profile.List.Id);
                    if (!targetsByProfile.TryGetValue(key, out var targets))
                    {
                        IEnumerable<string> comparisonCodes = profile.Slot is "Head" or "Body" or "Hands" or "Feet" or "Accessories"
                            ? slotCodes[profile.Slot] : profile.Codes;
                        targetsByProfile[key] = targets = InheritanceTargets(gearByOwner[acquisition.CharacterId]
                            .Where(peer => comparisonCodes.Any(peer.Info.ReforgeEquipment.Contains)), race, profile.Preferences, effects, NormalMaximaFor);
                    }
                    if (!targets.TryGetValue(item.Info.ItemId, out var lines)) continue;
                    foreach (var (line, donor) in lines)
                        if (CanOverwrite(donor))
                            inheritEffects[line.EffectId] = Math.Max(inheritEffects.GetValueOrDefault(line.EffectId), line.Level);
                }
            }
            if (baselineComplete && gender == EquipGender.Unknown && variant.Gender != EquipGender.Unknown)
            {
                string warning = $"{acquisition.Character}: Character gender unavailable for inheritance matching.";
                if (!errors.Contains(warning)) errors.Add(warning);
            }
            var targetMaxima = NormalMaximaFor(item);
            string inheritance = inheritEffects.Count == 0 ? "" : "Inherit " +
                string.Join(", ", inheritEffects.OrderBy(pair => pair.Key).Select(pair =>
                    $"{effects[pair.Key].Name} {pair.Value}/{targetMaxima[pair.Key]}"));
            string DescribeReforges(PrivateItem source) => string.Join(Environment.NewLine, source.Upgrades.Where(upgrade => upgrade.Type == 7)
                .Select(upgrade =>
                {
                    try
                    {
                        var roll = DecodeReforgeLine(upgrade, effects);
                        return $"{effects[roll.EffectId].Name} {roll.Level}/{NormalMaximaFor(source)[roll.EffectId]}";
                    }
                    catch (InvalidDataException)
                    {
                        string label = effects.GetValueOrDefault(upgrade.ReforgeId)?.Name ?? $"Reforge {upgrade.ReforgeId}";
                        return $"{label} {upgrade.ReforgeLevel}";
                    }
                }));
            highlighted = inheritance.Length > 0 || (!locked && highlighted);
            GearEvaluation? highlightRow = null;
            if (highlighted)
            {
                highlightRow = new(acquisition.CharacterId, acquisition.Character, item.Info.DisplayName, item.Info.ItemId,
                    item.EntityId, inheritance.Length > 0 ? inheritance :
                    item.ItemGrade?.Category == 5 ? "Masterwork" : "Highlighted", 0,
                    DescribeReforges(item),
                    acquisition.AcquiredAt, true, item.Info.Amount, string.Join(",", item.Info.Colors ?? []), item.Info.Category);
                rows.Add(highlightRow);
            }
            if (!highlighted && !baselineComplete) continue;
            var upgrades = item.Upgrades.Where(u => u.Type == 7).ToArray();
            if (upgrades.Length == 0) continue;
            try
            {
                if (item.Info.ReforgeEquipment.Count == 0)
                    throw new InvalidDataException("Equipment category unavailable; update Airgetlam.");
                var lines = upgrades.Select(u => DecodeReforgeLine(u, effects)).ToArray();
                var maxima = NormalMaximaFor(item);
                foreach (var profile in matchingProfiles)
                {
                    double score = Reforges.Score(lines, profile.Preferences, maxima);
                    if (score > 0)
                    {
                        IEnumerable<string> comparisonCodes = profile.Slot is "Head" or "Body" or "Hands" or "Feet" or "Accessories"
                            ? slotCodes[profile.Slot] : profile.Codes;
                        var wanted = lines.Where(l => profile.Preferences.TryGetValue(l.EffectId, out var preference) &&
                            preference.Importance > 0 && (!preference.OnlyScoreAtMaxRank || l.Level >= maxima[l.EffectId])).ToArray();
                        bool covered = false;
                        List<GearEvaluation> replaced = [];
                        List<string>? comparisonErrors = null;
                        foreach (var peer in peersByOwner[acquisition.CharacterId])
                        {
                            if (peer.Key.Entity == item.EntityId) continue;
                            var existing = peer.Value.Item;
                            if (locked && existing.DungeonLoot is not { Locked: true }) continue;
                            if (!wrongGender && IsWrongGender(existing, gender)) continue;
                            if (existing.Info.ReforgeEquipment.Count == 0)
                            {
                                (comparisonErrors ??= []).Add($"{acquisition.Character}: Owned item {existing.Info.DisplayName} lacks equipment metadata; comparison incomplete, candidate scores are not keep verdicts.");
                                continue;
                            }
                            if (!comparisonCodes.Any(existing.Info.ReforgeEquipment.Contains)) continue;
                            GearLine[] existingLines;
                            try { existingLines = existing.Upgrades.Where(u => u.Type == 7).Select(u => DecodeReforgeLine(u, effects)).ToArray(); }
                            catch (InvalidDataException)
                            {
                                (comparisonErrors ??= []).Add($"{acquisition.Character}: Owned item {existing.Info.DisplayName} has unmapped reforge metadata; comparison incomplete, candidate scores are not keep verdicts.");
                                continue;
                            }
                            var existingMaxima = NormalMaximaFor(existing);
                            if (Reforges.Score(existingLines, profile.Preferences, existingMaxima) <= 0) continue;
                            var existingWanted = existingLines.Where(l => profile.Preferences.TryGetValue(l.EffectId, out var p) &&
                                p.Importance > 0 && (!p.OnlyScoreAtMaxRank || l.Level >= existingMaxima[l.EffectId])).ToArray();
                            // One replacement must improve the set of tracked rolls.
                            bool earlier = peer.Value.UnlockedAt is { } first
                                ? first < acquisition.AcquiredAt
                                : !acquired.TryGetValue(peer.Key, out var prior) || prior.AcquiredAt < acquisition.AcquiredAt;
                            // Snapshot timestamps are observation times, not acquisition order.
                            bool bothLocked = locked;
                            if (baselineComplete && (bothLocked || earlier) && !wrongGender && !existing.HasSpirit &&
                                !IsWrongGender(existing, gender) &&
                                (gender != EquipGender.Unknown || (variant.Gender == EquipGender.Unknown &&
                                    EquipmentVariants.ForItem(existing.Info.ItemId).Gender == EquipGender.Unknown)) &&
                                !settings.HighlightedItemIds.Contains(existing.Info.ItemId) &&
                                existing.ItemGrade?.Category != 5 && existingWanted.Length > 0 &&
                                existingWanted.All(old => wanted.Any(next => next.EffectId == old.EffectId && next.Level >= old.Level)) &&
                                wanted.Any(next => !existingWanted.Any(old => old.EffectId == next.EffectId && old.Level >= next.Level)))
                            {
                                var oldScore = Reforges.Score(existingLines, profile.Preferences, existingMaxima);
                                replaced.Add(new(acquisition.CharacterId, acquisition.Character, existing.Info.DisplayName,
                                    existing.Info.ItemId, existing.EntityId, $"Discard candidate - replaced by {item.Info.DisplayName}",
                                    oldScore, DescribeReforges(existing), acquisition.AcquiredAt, false, existing.Info.Amount,
                                    string.Join(",", existing.Info.Colors ?? []), existing.Info.Category, IsDiscard: true));
                            }
                            if (!wanted.All(w => existingWanted.Any(l => l.EffectId == w.EffectId && l.Level >= w.Level))) continue;
                            bool older = !acquired.TryGetValue(peer.Key, out var peerAcquisition) ||
                                peerAcquisition.AcquiredAt < acquisition.AcquiredAt ||
                                peerAcquisition.AcquiredAt == acquisition.AcquiredAt &&
                                    string.CompareOrdinal(peer.Key.Entity, item.EntityId) < 0;
                            bool better = existingWanted.Any(l => !wanted.Any(w => w.EffectId == l.EffectId && w.Level >= l.Level));
                            if (better || older && !locked) { covered = true; break; }
                        }
                        if (!covered && comparisonErrors is null)
                            foreach (var old in replaced) displaced.TryAdd((old.CharacterId, old.EntityId), old);
                        if (locked || covered && !highlighted) continue;
                        if (comparisonErrors is not null) errors.AddRange(comparisonErrors);
                        if (highlightRow is not null) rows.Remove(highlightRow);
                        rows.Add(new(acquisition.CharacterId, acquisition.Character, item.Info.DisplayName, item.Info.ItemId,
                            item.EntityId, $"{profile.Slot} / {profile.List.Label}" +
                                (wrongGender ? " (wrong gender)" : "") +
                                (comparisonErrors is not null ? " (comparison incomplete)" : "") +
                                (inheritance.Length > 0 ? $"{Environment.NewLine}{inheritance}" : ""), score,
                            string.Join(Environment.NewLine, lines.Select(l => $"{effects[l.EffectId].Name} {l.Level}/{maxima[l.EffectId]}")),
                            acquisition.AcquiredAt, highlighted, item.Info.Amount, string.Join(",", item.Info.Colors ?? []), item.Info.Category));
                    }
                }
            }
            catch (InvalidDataException ex) { errors.Add($"{acquisition.Character}: {item.Info.DisplayName}: {ex.Message}"); }
        }
        foreach (var (key, old) in displaced)
        {
            if (rows.Any(r => r.CharacterId == key.Owner && r.EntityId == key.Entity && r.IsHighlighted)) continue;
            rows.RemoveAll(r => r.CharacterId == key.Owner && r.EntityId == key.Entity);
            rows.Add(old);
        }
        return rows;
    }
}
