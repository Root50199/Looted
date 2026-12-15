using System.Diagnostics;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TuanTimer;

namespace Companion;

internal sealed record ItemIcon(BitmapSource Initial, Func<Action<BitmapSource>, IDisposable>? Animate = null);

internal sealed class AnimatedItemIcons
{
    private readonly FlashyDyeClock clock = new(unchecked((uint)Random.Shared.NextInt64()));
    private readonly Stopwatch time = Stopwatch.StartNew();
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly List<Subscription> active = [];

    internal AnimatedItemIcons()
    {
        timer.Tick += (_, _) =>
        {
            clock.Update(unchecked((uint)time.ElapsedMilliseconds));
            foreach (var item in active) item.Refresh();
        };
    }

    internal IDisposable Watch(string[] colors, int pages, IReadOnlyDictionary<byte, string> palette,
        Func<string[], BitmapSource?> render, Action<BitmapSource> publish)
    {
        var slots = new List<(int Index, FlashyDyeClock.Slot Slot)>();
        for (int i = 0; i < Math.Min(7, colors.Length); i++)
            if ((pages & (1 << i)) != 0 && clock.Assign(colors[i], palette) is { } slot)
                slots.Add((i, slot));

        var subscription = new Subscription(this, colors, slots, render, publish);
        if (slots.Count != 0)
        {
            active.Add(subscription);
            timer.Start();
            subscription.Refresh();
        }
        return subscription;
    }

    private sealed class Subscription(AnimatedItemIcons owner, string[] original,
        List<(int Index, FlashyDyeClock.Slot Slot)> slots,
        Func<string[], BitmapSource?> render, Action<BitmapSource> publish) : IDisposable
    {
        private string? previous;
        private bool rendering;
        private bool disposed;

        internal async void Refresh()
        {
            if (rendering || disposed) return;
            var colors = (string[])original.Clone();
            foreach (var (index, slot) in slots) colors[index] = slot.Tint;
            var key = string.Join(',', colors);
            if (key == previous) return;
            previous = key;
            rendering = true;
            try
            {
                if (await Task.Run(() => render(colors)) is { } image && !disposed) publish(image);
            }
            finally { rendering = false; }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            owner.active.Remove(this);
            foreach (var (_, slot) in slots) owner.clock.Remove(slot);
            if (owner.active.Count == 0) owner.timer.Stop();
        }
    }
}