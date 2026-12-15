using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;

namespace TuanTimer;

internal sealed record ItemRaster(int Width, int Height, byte[] Bgra);

internal static class ItemIconRenderer
{
    internal static ItemRaster? Render(byte[] dds, string layout, IReadOnlyList<string> colors,
        IReadOnlyList<string>? defaultColors = null, byte drawMask = 7)
    {
        uint Word(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(dds.AsSpan(offset, 4));
        if (dds.Length < 128 || Word(0) != 0x20534444 || Word(4) != 124)
            return null;
        int width = (int)Word(16), height = (int)Word(12), depth = (int)Word(88);
        if (width is < 1 or > 1024 || height is < 1 or > 1024) return null;
        bool bc1 = (Word(80) & 4) != 0 && Word(84) == 0x31545844;
        if (!bc1 && ((Word(80) & 0x40) == 0 || depth is not (16 or 24 or 32))) return null;
        int stride = depth / 8;
        long rowBytes = (Word(8) & 8) != 0 ? Math.Max(width * stride, (long)Word(20)) : width * stride;
        if (128 + (bc1 ? ((width + 3) / 4) * ((height + 3) / 4) * 8 : rowBytes * height) > dds.Length) return null;
        uint[] masks = [Word(100), Word(96), Word(92), Word(104)];
        var channels = masks.Select(mask =>
        {
            var shift = BitOperations.TrailingZeroCount(mask);
            return (Mask: mask, Shift: shift, Max: mask == 0 ? 0 : mask >> shift);
        }).ToArray();

        var bgra = new byte[width * height * 4];
        if (bc1)
            DecodeBc1(dds.AsSpan(128), bgra, width, height);
        else
        {
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int from = 128 + y * (int)rowBytes + x * stride;
                uint pixel = 0;
                for (int i = 0; i < stride; i++) pixel |= (uint)dds[from + i] << (8 * i);
                int to = (y * width + x) * 4;
                for (int i = 0; i < channels.Length; i++)
                {
                    var channel = channels[i];
                    bgra[to + i] = channel.Max == 0 ? (i == 3 ? (byte)255 : (byte)0) :
                        (byte)(((ulong)((pixel & channel.Mask) >> channel.Shift) * 255 + channel.Max / 2) / channel.Max);
                }
            }
        }

        var parts = layout.Split(',');
        if (parts.Length != 5) return Crop(new(width, height, bgra));
        _ = int.TryParse(parts[0], out int columns);
        _ = int.TryParse(parts[1], out int rows);
        _ = byte.TryParse(parts[2], out byte pages);
        var catalogDyes = defaultColors?.Select(StaticDye).ToArray() ?? [];
        var dyes = new Vector3?[Math.Max(colors.Count, catalogDyes.Length)];
        for (int i = 0; i < dyes.Length; i++)
        {
            string observed = i < colors.Count ? colors[i] : "";
            Vector3? catalog = i < catalogDyes.Length ? catalogDyes[i] : null;
            dyes[i] = observed == "#00000000" && catalog.HasValue ? catalog : StaticDye(observed) ?? catalog;
        }
        int pageWidth = Math.Clamp(columns, 1, 42) * 24, pageHeight = Math.Clamp(rows, 1, 42) * 24;
        int pageCount = Math.Min(7, (width + pageWidth - 1) / pageWidth);
        if (pageWidth * 2 <= width && pageHeight <= height)
        {
            var composed = new byte[pageWidth * pageHeight * 4];
            for (int page = 0; page < pageCount; page++)
            {
                if ((drawMask & (1 << page)) == 0)
                    continue;
                // A page can contain baked artwork even if ItemDB exposes no dye for it.
                var dye = page < dyes.Length && (pages & (1 << page)) != 0 ? dyes[page] : null;
                for (int y = 0; y < pageHeight; y++)
                for (int x = 0; x < pageWidth && page * pageWidth + x < width; x++)
                {
                    int from = (y * width + page * pageWidth + x) * 4;
                    if (bgra[from + 3] <= 10) continue;
                    int to = (y * pageWidth + x) * 4;
                    var rgb = ReadColor(bgra, from);
                    if (dye is { } paint) rgb = Tint(rgb, paint);
                    float incoming = bgra[from + 3] / 255f;
                    float remaining = composed[to + 3] / 255f * (1 - incoming);
                    float alpha = incoming + remaining;
                    WriteColor(composed, to, (rgb * incoming + ReadColor(composed, to) * remaining) / alpha);
                    composed[to + 3] = Pixel(alpha);
                }
            }
            return new(pageWidth, pageHeight, composed);
        }

        var single = Crop(new(width, height, bgra));
        if ((pages & 1) != 0 && dyes.FirstOrDefault() is { } first)
        {
            for (int i = 0; i < single.Bgra.Length; i += 4)
                if (single.Bgra[i + 3] > 10) WriteColor(single.Bgra, i, Tint(ReadColor(single.Bgra, i), first));
        }
        return single;
    }

    private static void DecodeBc1(ReadOnlySpan<byte> blocks, byte[] pixels, int width, int height)
    {
        static Vector3 Expand(ushort color) => new((color >> 11) / 31f, ((color >> 5) & 63) / 63f, (color & 31) / 31f);

        Span<Vector3> palette = stackalloc Vector3[4];
        for (int top = 0; top < height; top += 4)
        for (int left = 0; left < width; left += 4)
        {
            ushort first = BinaryPrimitives.ReadUInt16LittleEndian(blocks);
            ushort second = BinaryPrimitives.ReadUInt16LittleEndian(blocks[2..]);
            uint selectors = BinaryPrimitives.ReadUInt32LittleEndian(blocks[4..]);
            blocks = blocks[8..];
            bool transparent = first <= second;
            palette[0] = Expand(first);
            palette[1] = Expand(second);
            palette[2] = transparent ? (palette[0] + palette[1]) / 2 : (2 * palette[0] + palette[1]) / 3;
            palette[3] = transparent ? Vector3.Zero : (palette[0] + 2 * palette[1]) / 3;
            for (int y = 0; y < 4 && top + y < height; y++)
            for (int x = 0; x < 4 && left + x < width; x++)
            {
                int index = (int)((selectors >> (2 * (y * 4 + x))) & 3);
                if (transparent && index == 3) continue;
                int offset = ((top + y) * width + left + x) * 4;
                WriteColor(pixels, offset, palette[index]);
                pixels[offset + 3] = 255;
            }
        }
    }

    private static Vector3? StaticDye(string raw)
    {
        if (raw.Equals("#10000000", StringComparison.OrdinalIgnoreCase)) return Vector3.Zero;
        if (raw.Length == 9 && raw[0] == '#' && (raw[1..3].Equals("FF", StringComparison.OrdinalIgnoreCase) ||
            raw[1..3] == "00") && uint.TryParse(raw.AsSpan(3), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            return new((rgb >> 16) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f);
        return null;
    }

    private static ItemRaster Crop(ItemRaster source)
    {
        int left = source.Width, top = source.Height, right = -1, bottom = -1;
        for (int y = 0; y < source.Height; y++)
        for (int x = 0; x < source.Width; x++)
        {
            if (source.Bgra[(y * source.Width + x) * 4 + 3] <= 10) continue;
            left = Math.Min(left, x); right = Math.Max(right, x);
            top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }
        if (right < left) return source;
        int width = right - left + 1, height = bottom - top + 1;
        var result = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            Array.Copy(source.Bgra, ((top + y) * source.Width + left) * 4, result, y * width * 4, width * 4);
        return new(width, height, result);
    }

    private static Vector3 ReadColor(byte[] data, int i) => new(data[i + 2] / 255f, data[i + 1] / 255f, data[i] / 255f);

    private static void WriteColor(byte[] data, int i, Vector3 rgb)
    {
        data[i] = Pixel(rgb.Z);
        data[i + 1] = Pixel(rgb.Y);
        data[i + 2] = Pixel(rgb.X);
    }

    private static byte Pixel(float value) => (byte)MathF.Round(Math.Clamp(value, 0, 1) * 255);

    private static Vector3 Tint(Vector3 source, Vector3 dye)
    {
        // rs_image_alpha_2x uses ADDSIGNED2X with CPU-halved vertex RGB.
        static float Channel(float texel, float color) =>
            Math.Clamp(2 * (texel + (Pixel(color) >> 1) / 255f - .5f), 0, 1);

        return new(Channel(source.X, dye.X), Channel(source.Y, dye.Y), Channel(source.Z, dye.Z));
    }
}
