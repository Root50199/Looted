using System.IO;

namespace Looted;

public sealed record ReforgeList(string Id, string Label, IReadOnlyList<ReforgeEffect> Effects)
{
    public string DisplayLabel => $"{Label} ({Effects.Count})";
}
public sealed record GearLine(uint EffectId, uint Level);

public static class Reforges
{
    public static IReadOnlySet<uint> PairingDefaults { get; } = new HashSet<uint>
    {
        7, 12, 3005, 2000104, 2302802, 2420104, 2420106, 3000301, 3046401,
        4000102, 4000105, 4100102, 4301102, 4301201, 4401103, 4401301,
        5003204, 5310406, 5310407
    };

    private static readonly Dictionary<string, (string Code, string Label)[]> FixedGroups = new()
    {
        ["Head"] = [("Headgear", "Hat"), ("Helm", "Heavy Helm")],
        ["Body"] = [("ClothArmor", "Clothing"), ("ClothArmorComm", "Commerce Outfit"), ("Lightarmor", "Light Armor"), ("HeavyArmor", "Heavy Armor")],
        ["Hands"] = [("Glove", "Gloves"), ("Gauntlet", "Heavy Gauntlets")],
        ["Feet"] = [("Shoes", "Shoes"), ("Armorboots", "Heavy Greaves")],
        ["Off-Hand"] = [("Shield", "Shield"), ("Orb", "Orb")],
        ["Accessories"] = [("Accessary", "Accessories")]
    };

    public static IReadOnlyList<ReforgeList> Lists(ReforgeCatalog catalog, string slot)
    {
        var enabled = catalog.Equipment.Where(e => e.FeatureEnabled && e.Code.Length > 0).ToDictionary(e => e.Code);
        List<(string Id, string Label, string[] Codes)> groups = [];
        if (FixedGroups.TryGetValue(slot, out var definitions))
        {
            foreach (var (code, fallback) in definitions)
                if (enabled.TryGetValue(code, out var equipment))
                    groups.Add(($"equipment:{code}", code == "ClothArmorComm" || equipment.Name.Length == 0 ? fallback : equipment.Name, [code]));
        }
        else if (slot == "Main Hand")
        {
            var used = FixedGroups.Values.SelectMany(v => v).Select(v => v.Code).ToHashSet();
            foreach (var group in enabled.Values.Where(e => !used.Contains(e.Code))
                .GroupBy(e => e.Name.Length > 0 ? e.Name : e.Code).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var codes = group.Select(e => e.Code).Order(StringComparer.Ordinal).ToArray();
                groups.Add(("equipment:" + string.Join("+", codes), group.Key, codes));
            }
        }
        else
            return [new("all", "All reforges", catalog.Effects.Where(e => e.FeatureEnabled).ToArray())];
        if (groups.Count == 0) return [];
        bool Applies(ReforgeEffect effect, string[] codes) =>
            effect.Equipment.Count == 0 || codes.Any(effect.Equipment.Contains);
        var eligible = catalog.Effects.Where(e => e.FeatureEnabled).ToArray();
        if (groups.Count == 1)
            return [new(groups[0].Id, groups[0].Label, eligible.Where(e => Applies(e, groups[0].Codes)).ToArray())];
        var shared = eligible.Where(e => groups.All(g => Applies(e, g.Codes))).ToArray();
        var sharedIds = shared.Select(e => e.Id).ToHashSet();
        List<ReforgeList> result = [new("shared", "Shared", shared)];
        result.AddRange(groups.Select(g => new ReforgeList(g.Id, g.Label,
            eligible.Where(e => !sharedIds.Contains(e.Id) && Applies(e, g.Codes)).ToArray())));
        return result;
    }

    public static bool PairedOnly(Preference preference, uint effectId) =>
        preference.OnlyScoreIfPaired ?? PairingDefaults.Contains(effectId);

    public static double Score(IReadOnlyList<GearLine> lines, IReadOnlyDictionary<uint, Preference> preferences,
        IReadOnlyDictionary<uint, uint> normalMaxLevels, bool legacyDuplicates = false)
    {
        double score = 1;
        bool scored = false;
        foreach (var line in EligibleLines(lines, preferences, normalMaxLevels, legacyDuplicates))
        {
            score *= preferences[line.EffectId].Importance * (double)line.Level / normalMaxLevels[line.EffectId];
            if (!double.IsFinite(score)) throw new InvalidDataException("Gear score overflow.");
            scored = true;
        }
        return scored ? score : 0;
    }

    internal static IEnumerable<GearLine> EligibleLines(IReadOnlyList<GearLine> lines,
        IReadOnlyDictionary<uint, Preference> preferences, IReadOnlyDictionary<uint, uint> normalMaxLevels,
        bool legacyDuplicates = false)
    {
        HashSet<uint> seen = [];
        foreach (var line in lines)
        {
            if (line.EffectId == 0 || (!seen.Add(line.EffectId) && !legacyDuplicates))
                throw new InvalidDataException($"Missing or duplicate reforge ID {line.EffectId}.");
            if (!normalMaxLevels.TryGetValue(line.EffectId, out uint maximum) || maximum == 0)
                throw new InvalidDataException($"Reforge {line.EffectId} has no normal maximum level.");
            if (preferences.TryGetValue(line.EffectId, out var preference) && preference.Importance is < 0 or > 5)
                throw new InvalidDataException($"Reforge {line.EffectId} has invalid importance.");
        }
        bool anchor = lines.Any(line => preferences.TryGetValue(line.EffectId, out var p) &&
            p.Importance > 0 && line.Level > 0 && !PairedOnly(p, line.EffectId) &&
            (!p.OnlyScoreAtMaxRank || line.Level >= normalMaxLevels[line.EffectId]));
        foreach (var line in lines)
        {
            if (!preferences.TryGetValue(line.EffectId, out var preference) || preference.Importance == 0 ||
                preference.OnlyScoreAtMaxRank && line.Level < normalMaxLevels[line.EffectId] ||
                PairedOnly(preference, line.EffectId) && !anchor)
                continue;
            yield return line;
        }
    }
}
