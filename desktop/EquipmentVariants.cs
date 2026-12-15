using System.IO;

namespace Looted;

internal enum EquipGender { Unknown, Female, Male }

internal static class EquipmentVariants
{
    internal readonly record struct Variant(EquipGender Gender, uint Counterpart, string Race);
    private static readonly IReadOnlyDictionary<uint, Variant> Variants = Load();

    internal static Variant ForItem(uint id) => Variants.GetValueOrDefault(id);

    internal static EquipGender GenderForRace(uint race) => race switch
    {
        8001 or 9001 or 10001 => EquipGender.Female,
        8002 or 9002 or 10002 => EquipGender.Male,
        _ => EquipGender.Unknown
    };

    internal static bool RaceMatches(string restriction, uint race) => restriction switch
    {
        "" => true,
        "giant" => race is 8001 or 8002,
        "elf" => race is 9001 or 9002,
        "human" => race is 10001 or 10002,
        _ => false
    };

    private static Dictionary<uint, Variant> Load()
    {
        using var stream = typeof(EquipmentVariants).Assembly.GetManifestResourceStream("Looted.EquipmentVariants.csv")
            ?? throw new InvalidDataException("Equipment variant catalog is missing.");
        using StreamReader reader = new(stream);
        Dictionary<uint, Variant> result = [];
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split(',');
            result.Add(uint.Parse(fields[0]), new(fields[1] == "female" ? EquipGender.Female : EquipGender.Male,
                uint.Parse(fields[2]), fields[3]));
        }
        return result;
    }
}
