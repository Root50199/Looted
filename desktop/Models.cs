using System.Text.Json;
using System.Text.Json.Serialization;

namespace Looted;

public sealed class Settings
{
    public int Version { get; set; } = 3;
    public string AirgetlamUrl { get; set; } = "http://127.0.0.1:8318";
    public List<string> Slots { get; set; } = ["Head", "Body", "Hands", "Feet", "Main Hand", "Off-Hand", "Accessories"];
    public Dictionary<string, Dictionary<string, Dictionary<uint, Preference>>> Preferences { get; set; } = [];
    public List<string> OrbOrder { get; set; } = [];
    public HashSet<string> IgnoredGearEntities { get; set; } = [];
    public List<uint> IgnoredItemIds { get; set; } = [];
    public List<uint> HighlightedItemIds { get; set; } = [];
    public Dictionary<uint,string> DropSounds {get;set;}=[];
    public Dictionary<uint,string> DropNames {get;set;}=[];
    public string DropDatabase {get;set;}="";
    public HighlightSettings Highlights { get; set; } = new();
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class Preference
{
    public int Importance { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? OnlyScoreIfPaired { get; set; }
    public bool OnlyScoreAtMaxRank { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class HighlightSettings
{
    public bool Masterwork { get; set; } = true;
    public bool Figures { get; set; } = true;
}

public sealed record GroundRow(string ClientId, string Character, string Name, ushort Quantity, uint ItemId, string Position,
    string EntityId, bool IsHighlighted, bool IsIgnored, string Colors = "", string Category = "")
{
    public DateTimeOffset? GoneAt { get; init; }
    public bool IsGone => GoneAt.HasValue;
    public string IgnoreAction => IsIgnored ? "Unignore" : "Ignore";
    public string HighlightAction => IsHighlighted ? "Unhighlight" : "Highlight";

    public static IReadOnlyList<GroundRow> Condense(IEnumerable<GroundRow> rows) =>
        rows.Select((row, index) => (Row: row, Key: ulong.TryParse(row.EntityId, out ulong id) && id != 0
                ? id.ToString() : $"unknown:{index}"))
            .GroupBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(group => group.First().Row with
            {
                Character = string.Join(", ", group.Select(entry => entry.Row.Character)
                    .Distinct(StringComparer.Ordinal).InCharacterOrder(name => name))
            }).ToArray();
}

public sealed class ReforgeCatalog
{
    public int Version { get; set; }
    public required List<ReforgeEffect> Effects { get; set; }
    public required List<ReforgeEquipment> Equipment { get; set; }
}

public sealed class ReforgeEffect
{
    public uint Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public uint SkillId { get; set; }
    public string SkillVar { get; set; } = "";
    public uint BaseMaxLevel { get; set; }
    public uint BaseMaxLevelAccessory { get; set; }
    public uint BaseMaxLevelOneHandedMelee { get; set; }
    public double InitialValue { get; set; }
    public double ValuePerLevel { get; set; }
    public bool IsFloat { get; set; }
    public List<string> Equipment { get; set; } = [];
    public bool FeatureEnabled { get; set; }
}

public sealed class ReforgeEquipment
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool FeatureEnabled { get; set; }
}

public sealed class ClientDiscovery
{
    public int Version { get; set; }
    public required List<CaptureClient> Clients { get; set; }
}

public sealed class CaptureClient
{
    public string Id { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Hostname { get; set; } = "";
    public string CharacterId { get; set; } = "";
    public string Name { get; set; } = "";
    [JsonIgnore] public string Label
    {
        get
        {
            if (!string.IsNullOrEmpty(Name)) return Name;
            string character = !string.IsNullOrEmpty(CharacterId) ? $"Character {CharacterId}" : "Unidentified character";
            string location = !string.IsNullOrEmpty(Hostname) && !string.IsNullOrEmpty(Ip) ? $"{Hostname}, {Ip}"
                : !string.IsNullOrEmpty(Hostname) ? Hostname : Ip;
            return string.IsNullOrEmpty(location) ? character : $"{character} ({location})";
        }
    }
}

public sealed class GroundLootState
{
    public int Version { get; set; }
    public string ClientId { get; set; } = "";
    public bool Active { get; set; }
    public bool Degraded { get; set; }
    public bool IdentityConflict { get; set; }
    public string DegradedReason { get; set; } = "";
    public string CaptureError { get; set; } = "";
    public DateTimeOffset ServerTime { get; set; }
    public required List<GroundItem> GroundLoot { get; set; }
    public ShineseekerChests? ShineseekerChests { get; set; }
    public bool GroundLootTruncated { get; set; }

    [JsonIgnore] public string UnavailableReason => !string.IsNullOrEmpty(CaptureError) ? CaptureError
        : IdentityConflict ? "Character identity conflict; items hidden."
        : Degraded ? $"Capture gap; items hidden. {DegradedReason}"
        : !Active ? "Capture stopped; no current visibility." : "";
}

public sealed class GroundItem
{
    public string EntityId { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string CharacterId { get; set; } = "";
    public string CharacterName { get; set; } = "";
    public bool PositionKnown { get; set; }
    public DateTimeOffset AppearedAt { get; set; }
    public required GroundItemInfo Info { get; set; }
}

public sealed class GroundItemInfo
{
    public int Size { get; set; }
    public string Category { get; set; } = "";
    public List<string> ReforgeEquipment { get; set; } = [];
    public uint ItemId { get; set; }
    public string[] Colors { get; set; } = [];
    public string ItemName { get; set; } = "";
    public string ItemNameEnglish { get; set; } = "";
    public ushort Amount { get; set; }
    public uint Region { get; set; }
    public uint X { get; set; }
    public uint Y { get; set; }
    [JsonIgnore] public string DisplayName => !string.IsNullOrEmpty(ItemNameEnglish) ? ItemNameEnglish
        : !string.IsNullOrEmpty(ItemName) ? ItemName : $"Unknown item {ItemId}";
}

public sealed class PrivateItem
{
    public string OwnerClass { get; set; } = "";
    public string EntityId { get; set; } = "";
    public string OwnerId { get; set; } = "";
    public required GroundItemInfo Info { get; set; }
    public List<ItemUpgrade> Upgrades { get; set; } = [];
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public ulong? CheckValue { get; set; }
    public ItemGrade? ItemGrade { get; set; }
    public DungeonLoot? DungeonLoot { get; set; }
    public string ShineseekerOrb { get; set; } = "";
    public ItemMetadata? Metadata { get; set; }
    [JsonPropertyName("metadata_2")] public ItemMetadata? Metadata2 { get; set; }
    [JsonIgnore] public bool HasSpirit => Metadata?.NewEgo == true || Metadata2?.NewEgo == true;
}

public sealed class ItemMetadata
{
    [JsonPropertyName("NEW_EGO")] public bool NewEgo { get; set; }
}

public sealed class DungeonLoot
{
    public bool? Locked { get; set; }
    public string Reason { get; set; } = "";
}

public sealed class ItemGrade
{
    public uint Category { get; set; }
}

public sealed class ShineseekerChests
{
    public bool Active { get; set; }
    [JsonPropertyName("open_steps")] public ulong OpenSteps { get; set; }
    public int Unopened { get; set; }
    public int RarePending { get; set; }
    public int Unknown { get; set; }
    public string Reason { get; set; } = "";
}

public sealed record ChestRow(string Character, int Unopened, int RarePending, string Status);
public sealed record OrbRow(string Character, string Tradable, string Untradable, string Status)
{
    public string CharacterId { get; init; } = "";
    public string Used { get; init; } = "?";
    public string UsageStatus { get; init; } = "";
    public bool HasTradableOrbs => int.TryParse(Tradable.TrimEnd('+'), out int count) && count > 0;
    public string Details => (Status + " " + UsageStatus).Trim();
}

public sealed class OrbUsage
{
    public DateTimeOffset AsOf { get; set; }
    public ulong Total { get; set; }
    public ulong UnknownEntries { get; set; }
    public DateTimeOffset Since { get; set; }
    public string Reason { get; set; } = "";
}

public sealed record OrbUseRow(string CharacterId, string Character, decimal? Count, string UsageStatus)
{
    public string Used => Count?.ToString() ?? "N/A";
}

public sealed class InventorySnapshot
{
    public ulong Session { get; set; }
    public ulong Sequence { get; set; }
    public bool Stale { get; set; }
    public int Version { get; set; }
    public string ClientId { get; set; } = "";
    public string CharacterId { get; set; } = "";
    public DateTimeOffset ServerTime { get; set; }
    public bool Complete { get; set; }
    public bool AmountsComplete { get; set; }
    public string Reason { get; set; } = "";
    public required List<PrivateItem> Items { get; set; }
    public OrbUsage? ShineseekerOrbUsage { get; set; }
}

public sealed class ItemRemoval
{
    public string EntityId { get; set; } = "";
    public string EntityIdClass { get; set; } = "";
    public string ItemEntityId { get; set; } = "";
}

public sealed class ItemAmount
{
    public string EntityId { get; set; } = "";
    public string ItemEntityId { get; set; } = "";
    public ushort? Amount { get; set; }
}

public sealed class PlayerIdentity
{
    public uint Race { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public OrbUsage? ShineseekerOrbUsage { get; set; }
}

public sealed class ItemUpgrade
{
    public uint Type { get; set; }
    public byte HandlerId { get; set; }
    public uint ReforgeId { get; set; }
    public uint ReforgeLevel { get; set; }
    public byte Stat { get; set; }
    public byte ValueType { get; set; }
    public short Value { get; set; }
    public uint SkillId { get; set; }
    public short SkillVar { get; set; }
    public uint CheckType { get; set; }
    public string Check { get; set; } = "";
}

public sealed class ObservationEvent
{
    public string Acquisition { get; set; } = "";
    public int Version { get; set; }
    public string ClientId { get; set; } = "";
    public string Kind { get; set; } = "";
    public ulong Sequence { get; set; }
    public ulong Session { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
    public string Direction { get; set; } = "";
    public string Schema { get; set; } = "";
    public string Status { get; set; } = "";
    public int Unread { get; set; }
    public string Error { get; set; } = "";
    public JsonElement Data { get; set; }
}
