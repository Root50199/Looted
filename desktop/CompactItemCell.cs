using System.Net.Http.Json;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TuanTimer;

namespace Companion;

internal sealed record CompactItem(string Id, string Name, string Quantity = "", string Colors = "", string Category = "", bool IsGone = false, ulong? CheckValue = null);

internal sealed class CompactItemIcons(HttpClient http)
{
    private readonly Dictionary<(string Origin, string Id, ulong CheckValue), Task<(byte[] Bytes, string Layout, string Defaults, byte DrawMask)?>> textures = [];
    private readonly Dictionary<(string Origin, string Id, string Colors, string Category, ulong CheckValue), Task<ItemIcon?>> images = [];
    private AnimatedItemIcons? animations;
    private readonly Dictionary<string, Task<Dictionary<byte, string>?>> palettes = [];
    private readonly SemaphoreSlim fetchSlots = new(4);

    internal Task<ItemIcon?> Load(string origin, CompactItem item)
    {
        if (!uint.TryParse(item.Id, out uint number) || number == 0) return Task.FromResult<ItemIcon?>(null);
        ulong checkValue = item.CheckValue ?? 0;
        var key = (origin, item.Id, item.Colors, item.Category, checkValue);
        if (images.TryGetValue(key, out var cached)) return cached;
        if (images.Count >= 384) images.Remove(images.Keys.First());
        return images[key] = Decode(origin, item, checkValue);
    }

    private async Task<ItemIcon?> Decode(string origin, CompactItem item, ulong checkValue)
    {
        var key = (origin, item.Id, checkValue);
        if (!textures.TryGetValue(key, out var task))
        {
            if (textures.Count >= 192) textures.Remove(textures.Keys.First());
            textures[key] = task = Fetch(origin, item.Id, checkValue);
        }
        if (await task is not { } asset) return null;
        string[] colors = item.Colors.Split(',');
        string[] defaults = asset.Defaults.Split(',');
        string[] layout = asset.Layout.Split(',');
        int pages = layout.Length == 5 && int.TryParse(layout[2], out int mask) ? mask & asset.DrawMask : 0;
        BitmapSource? Render(string[] dyes)
        {
            var raster = ItemIconRenderer.Render(asset.Bytes, asset.Layout, dyes,
                defaultColors: defaults, drawMask: asset.DrawMask);
            if (raster == null) return null;
            var image = BitmapSource.Create(raster.Width, raster.Height, 96, 96, PixelFormats.Bgra32,
                null, raster.Bgra, raster.Width * 4);
            image.Freeze();
            return image;
        }

        if (await Task.Run(() => Render(colors)) is not { } initial) return null;
        if (!colors.Where((_, index) => index < 7 && (pages & (1 << index)) != 0).Any(FlashyDyeClock.IsFlashy))
            return new ItemIcon(initial);

        if (!palettes.TryGetValue(origin, out var pending))
            palettes[origin] = pending = FetchPalette(origin);
        if (await pending is not { } palette)
        {
            palettes.Remove(origin);
            return new ItemIcon(initial);
        }
        animations ??= new AnimatedItemIcons();
        return new ItemIcon(initial, publish => animations.Watch(colors, pages, palette, Render, publish));
    }

    private async Task<Dictionary<byte, string>?> FetchPalette(string origin)
    {
        try
        {
            return await http.GetFromJsonAsync<Dictionary<byte, string>>(origin.TrimEnd('/') + "/api/v2/dye-palette");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private async Task<(byte[] Bytes, string Layout, string Defaults, byte DrawMask)?> Fetch(string origin, string id, ulong checkValue)
    {
        await fetchSlots.WaitAsync();
        try
        {
            string url = origin.TrimEnd('/') + "/api/v2/icons/items/" + id;
            if (checkValue != 0)
                url += "?check_value=" + checkValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
            using var response = await http.GetAsync(url);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > 2_097_152) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes.Length > 2_097_152) return null;
            byte drawMask = 7;
            if (response.Headers.TryGetValues("X-Icon-Draw-Mask", out var mask))
                if (byte.TryParse(mask.FirstOrDefault(), out var providedMask)) drawMask = providedMask;
            return (bytes, response.Headers.TryGetValues("X-Icon-Layout", out var layout) ? layout.FirstOrDefault() ?? "" : "",
                response.Headers.TryGetValues("X-Icon-Default-Colors", out var defaults) ? defaults.FirstOrDefault() ?? "" : "", drawMask);
        }
        catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
        finally { fetchSlots.Release(); }
    }
}

public sealed class CompactItemCell : Border
{
    internal const double IconTileHeight = 64;
    internal static readonly DependencyProperty DescribeProperty = DependencyProperty.Register("Describe",
        typeof(Func<object, CompactItem?>), typeof(CompactItemCell));
    internal static readonly DependencyProperty LoadIconProperty = DependencyProperty.Register("LoadIcon",
        typeof(Func<CompactItem, Task<ItemIcon?>>), typeof(CompactItemCell));
    private readonly Image icon = new() { Stretch = Stretch.Uniform, Margin = new Thickness(6) };
    private readonly TextBlock title = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock count = new()
    {
        Foreground = Brushes.LightGoldenrodYellow, Background = Brushes.Black, FontWeight = FontWeights.Bold,
        FontSize = 10, Padding = new Thickness(2, 0, 2, 0), Margin = new Thickness(1),
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
    };
    private readonly TextBlock gone = new()
    {
        Text = "×", FontWeight = FontWeights.Bold, FontSize = 62, Foreground = Brushes.Red,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed, IsHitTestVisible = false
    };
    private int version;
    private IDisposable? animation;

    public CompactItemCell()
    {
        Padding = new Thickness(3, 2, 4, 2);
        Background = Brushes.Transparent;
        var row = new DockPanel();
        var tile = new Grid { Width = 62, Height = IconTileHeight, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(tile, Dock.Left);
        tile.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(21, 29, 36)),
            BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromRgb(66, 83, 97)),
            CornerRadius = new CornerRadius(4) });
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.NearestNeighbor);
        tile.Children.Add(icon);
        tile.Children.Add(count);
        tile.Children.Add(gone);
        row.Children.Add(tile);
        row.Children.Add(title);
        Child = row;
        DataContextChanged += (_, _) => Refresh();
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) =>
        {
            version++;
            animation?.Dispose();
        };
    }

    internal static DataGridTemplateColumn Column(string header, string sort, DataGridLength width, double minWidth,
        Func<object, CompactItem?> describe, Func<CompactItem, Task<ItemIcon?>> load)
    {
        var factory = new FrameworkElementFactory(typeof(CompactItemCell));
        factory.SetValue(DescribeProperty, describe);
        factory.SetValue(LoadIconProperty, load);
        return new DataGridTemplateColumn
        {
            Header = header, Width = width, MinWidth = minWidth, SortMemberPath = sort,
            CellTemplate = new DataTemplate { VisualTree = factory }
        };
    }

    private async void Refresh()
    {
        int ticket = ++version;
        animation?.Dispose();
        animation = null;
        icon.Source = null;
        gone.Visibility = Visibility.Collapsed;
        if (GetValue(DescribeProperty) is not Func<object, CompactItem?> describe || DataContext is not { } row ||
            describe(row) is not { } item)
        {
            title.Text = "";
            count.Visibility = Visibility.Collapsed;
            return;
        }
        title.Text = item.Name;
        gone.Visibility = item.IsGone ? Visibility.Visible : Visibility.Collapsed;
        string detail = item.Id == "2004" && item.CheckValue is null or 0 ? " (value unknown)" : "";
        ToolTip = item.Name + detail + (item.IsGone ? " (no longer visible)" : "");
        count.Text = item.Quantity;
        count.Visibility = item.Quantity is "" or "0" ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(this, count.Visibility == Visibility.Visible ? item.Name + ", quantity " + item.Quantity : item.Name);
        if (!IsLoaded || GetValue(LoadIconProperty) is not Func<CompactItem, Task<ItemIcon?>> load) return;
        var image = await load(item);
        if (ticket != version || image == null) return;
        icon.Source = image.Initial;
        animation = image.Animate?.Invoke(frame => icon.Source = frame);
    }
}
