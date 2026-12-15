using System.Globalization;

namespace TuanTimer;

internal sealed class FlashyDyeClock(uint seed)
{
    internal static bool IsFlashy(string raw) =>
        raw.Length == 9 && raw[0] == '#' && raw[1] is >= '4' and <= '9' &&
        uint.TryParse(raw.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _);

    internal sealed class Slot(int mode, int frequency, int period, int phase, uint a, uint b)
    {
        internal int Mode { get; } = mode;
        internal int Frequency { get; } = frequency;
        internal int Period { get; } = period;
        internal int Phase { get; set; } = phase;
        internal uint A { get; } = a;
        internal uint B { get; } = b;
        internal uint? Color { get; set; }
        internal string Tint => $"#FF{Color.GetValueOrDefault():X6}";
    }

    private readonly List<Slot> slots = [];
    private uint state = seed;
    private uint? previous;
    private uint carry;
    private ulong tick;
    private bool alternating;

    internal Slot? Assign(string raw, IReadOnlyDictionary<byte, string> palette)
    {
        if (!IsFlashy(raw)) return null;
        uint word = uint.Parse(raw.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (!ReadColor((byte)word, out uint a) || !ReadColor((byte)(word >> 8), out uint b)) return null;
        var slot = new Slot((int)(word >> 28), (int)((word >> 24) & 15),
            (int)((word >> 20) & 15) + 1, (int)((word >> 16) & 15), a, b);
        Evaluate(slot, 0);
        Evaluate(slot, 0);
        slots.Add(slot);
        return slot;

        bool ReadColor(byte index, out uint value)
        {
            value = 0;
            return palette.TryGetValue(index, out string? hex) && hex.Length == 7 && hex[0] == '#' &&
                uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }
    }

    internal void Remove(Slot slot) => slots.Remove(slot);

    internal void Update(uint now)
    {
        uint elapsed = previous is uint last ? unchecked(now - last + carry) : 0;
        previous = now;
        uint ticks = elapsed / 33;
        carry = elapsed % 33;
        foreach (var slot in slots)
        {
            uint period = (uint)slot.Period;
            int steps = (int)((tick % period + ticks) / period);
            if (steps != 0) Evaluate(slot, steps);
        }
        tick += ticks;
        alternating = !alternating;
    }

    private uint NextRandom()
    {
        state = unchecked(state * 214013 + 2531011);
        return (state >> 16) & 0x7fff;
    }

    private void Evaluate(Slot slot, int steps)
    {
        if (slot.Mode != 9) slot.Phase = (slot.Phase + (slot.Frequency + 1) * steps) & 15;
        switch (slot.Mode)
        {
            case 9:
                slot.Color = alternating ? slot.A : slot.B;
                break;
            case 8:
                slot.Color = Shade(slot.A, slot.B, (int)(NextRandom() % 16) + 1);
                break;
            case 7:
                slot.Color = NextRandom() % 17 <= slot.Frequency ? slot.B : slot.A;
                break;
            default:
                bool reverse = slot.Mode == 5 || (slot.Mode == 6 && slot.Phase >= 8);
                uint from = reverse ? slot.B : slot.A, to = reverse ? slot.A : slot.B;
                int weight = slot.Mode == 6 ? 2 * (slot.Phase & 7) + 1 : slot.Phase + 1;
                slot.Color = slot.Color == to ? from : Shade(from, to, weight);
                break;
        }
    }

    private static uint Shade(uint from, uint to, int weight)
    {
        uint result = 0;
        for (int shift = 0; shift < 24; shift += 8)
        {
            int start = (int)((from >> shift) & 255);
            int delta = (int)((to >> shift) & 255) - start;
            int step = delta * weight / 16;
            result |= (uint)(start + (step == 0 ? Math.Sign(delta) : step)) << shift;
        }
        return result;
    }
}