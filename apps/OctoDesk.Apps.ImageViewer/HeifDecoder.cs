using System.Buffers.Binary;
using SkiaSharp;

namespace ImageViewer;

internal static class HeifDecoder
{
    // Inspect the ISO BMFF file-type box, including compatible brands. AVIF also commonly declares mif1.
    public static bool Matches(Stream stream)
    {
        if (!stream.CanSeek || stream.Length < 16) return false;
        Span<byte> header = stackalloc byte[4096];
        var position = stream.Position;
        try
        {
            stream.ReadExactly(header[..16]);
            if (!header[4..8].SequenceEqual("ftyp"u8)) return false;
            var size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size < 16 || size > header.Length || size > stream.Length || size % 4 != 0) return false;
            stream.ReadExactly(header[16..(int)size]);
            bool heif = false;
            for (var offset = 8; offset < size; offset += 4)
            {
                if (offset == 12) continue;
                var brand = header.Slice(offset, 4);
                if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8)) return false;
                heif |= brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) ||
                    brand.SequenceEqual("hevc"u8) || brand.SequenceEqual("hevx"u8) ||
                    brand.SequenceEqual("mif1"u8) || brand.SequenceEqual("msf1"u8);
            }
            return heif;
        }
        finally { stream.Position = position; }
    }

    public static DecodedPixels Decode(Stream stream, DecodeBudget budget)
    {
        long encodedBytes = checked(stream.Length * 2);
        budget.Reserve(encodedBytes);
        try
        {
            var encoded = new byte[checked((int)stream.Length)];
            stream.ReadExactly(encoded);
            if (OperatingSystem.IsMacOS()) return MacHeifDecoder.Decode(encoded, budget);
            if (OperatingSystem.IsWindows()) return WindowsHeifDecoder.Decode(encoded, budget);
            throw new PlatformNotSupportedException("当前系统没有可用的 HEIF 解码器。");
        }
        finally { budget.Release(encodedBytes); }
    }

    public static DecodedPixels Render(int width, int height, DecodeBudget budget, Action<SKBitmap> draw)
    {
        long count = (long)width * height;
        if (width <= 0 || height <= 0 || count > 100_000_000)
            throw new InvalidDataException("HEIF 图片尺寸无效或超过 100 MP。");
        var ratio = Math.Min(1, Math.Sqrt((16L << 20) / (double)count));
        var w = Math.Max(1, (int)(width * ratio));
        var h = Math.Max(1, (int)(height * ratio));
        var bytes = checked((long)w * h * 12);
        budget.Reserve(bytes);
        SKBitmap? pixels = null;
        try
        {
            pixels = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
            draw(pixels);
            return new(pixels, SKEncodedOrigin.TopLeft, SKEncodedImageFormat.Heif, new(width, height), budget, bytes);
        }
        catch { pixels?.Dispose(); budget.Release(bytes); throw; }
    }
}
