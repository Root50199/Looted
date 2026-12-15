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
        grid.MinRowHeight = CompactItemCell.IconTileHeight + 6;
        grid.EnableRowVirtualization = true;
        VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
    }
}