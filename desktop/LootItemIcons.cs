using System.Net.Http;
using System.Windows.Controls;
using Companion;

namespace Looted;

internal static class LootItemIcons
{
    private static readonly HttpClient client = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 2 << 20 };
    private static readonly CompactItemIcons icons = new(client);

    internal static void Install(DataGrid grid, Uri origin, Func<object, CompactItem?> describe)
    {
        var text = grid.Columns[1];
        grid.Columns.RemoveAt(1);
        grid.Columns.Insert(1, CompactItemCell.Column("Item", "Name", text.Width, text.MinWidth,
            describe, item => icons.Load(origin.AbsoluteUri, item)));
        // WPF measures horizontal overflow from the rows, so empty grids need a header extent.
        void UpdateExtent()
        {
            grid.MinWidth = grid.HasItems ? 0 : 2 + grid.Columns
                .Where(c => c.Visibility == System.Windows.Visibility.Visible)
                .Sum(c => c.Width.IsAbsolute ? Math.Max(c.MinWidth, c.Width.Value) : c.MinWidth);
        }
        grid.Loaded += (_, _) => UpdateExtent();
        ((System.Collections.Specialized.INotifyCollectionChanged)grid.Items).CollectionChanged += (_, _) => UpdateExtent();
        UpdateExtent();
        grid.MinRowHeight = CompactItemCell.IconTileHeight + 6;
        grid.EnableRowVirtualization = true;
        VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
    }
}