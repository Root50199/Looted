using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Looted;

public sealed class EffectRow(ReforgeEffect effect, Preference preference, Action<Preference> changed) : INotifyPropertyChanged
{
    public static int[] ImportanceChoices { get; } = [0, 1, 2, 3, 4, 5];
    public string Name => effect.Name.Length > 0 ? effect.Name : effect.Code;
    public string Detail => $"{effect.Code} / #{effect.Id}";
    public uint Maximum => effect.BaseMaxLevel;
    public int Importance
    {
        get => preference.Importance;
        set { if (preference.Importance != value) { preference.Importance = value; Change(); } }
    }
    public bool OnlyAsDualLine
    {
        get => Reforges.PairedOnly(preference, effect.Id);
        set { preference.OnlyScoreIfPaired = value; Change(); }
    }
    public bool OnlyAtMaxRank
    {
        get => preference.OnlyScoreAtMaxRank;
        set { if (preference.OnlyScoreAtMaxRank != value) { preference.OnlyScoreAtMaxRank = value; Change(); } }
    }
    private void Change([CallerMemberName] string property = "")
    {
        changed(preference);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}
