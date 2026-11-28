using SkiaSharp;

namespace ImageViewer;

internal sealed class DecodedPixels(SKBitmap pixels, SKEncodedOrigin origin, SKEncodedImageFormat format,
    SKImageInfo original, DecodeBudget budget, long bytes) : IDisposable
{
    public SKBitmap Pixels { get; } = pixels;
    public SKEncodedOrigin Origin { get; } = origin;
    public SKEncodedImageFormat Format { get; } = format;
    public SKImageInfo Original { get; } = original;
    public long ReservedBytes { get; private set; } = bytes;

    public long TransferReservation()
    {
        var result = ReservedBytes;
        ReservedBytes = 0;
        return result;
    }

    public void Dispose()
    {
        Pixels.Dispose();
        budget.Release(TransferReservation());
    }
}

internal static class ImageDecoder
{
    public static DecodedPixels Decode(Stream stream, DecodeBudget budget)
    {
        if (HeifDecoder.Matches(stream)) return HeifDecoder.Decode(stream, budget);
        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException("无法识别图片内容。");
        if (codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or
            SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp or SKEncodedImageFormat.Bmp or SKEncodedImageFormat.Heif))
            throw new InvalidDataException("不支持此图片格式。");
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || checked((long)info.Width * info.Height) > 100_000_000)
            throw new InvalidDataException("图片原始尺寸超过 100 MP。");
        var size = new SKSizeI(info.Width, info.Height);
        if ((long)size.Width * size.Height > 16L << 20)
            size = codec.GetScaledDimensions((float)Math.Sqrt((16L << 20) / ((double)info.Width * info.Height)));
        var count = checked((long)size.Width * size.Height);
        if (size.Width <= 0 || size.Height <= 0 || count > 16L << 20)
            throw new InvalidDataException("该格式无法在解码预算内生成预览。");
        var bytes = checked(count * 12);
        budget.Reserve(bytes);
        SKBitmap? pixels = null;
        try
        {
            pixels = new SKBitmap(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            if (codec.GetPixels(pixels.Info, pixels.GetPixels()) != SKCodecResult.Success)
                throw new InvalidDataException("图片损坏或不完整。");
            return new(pixels, codec.EncodedOrigin, codec.EncodedFormat, info, budget, bytes);
        }
        catch
        {
            pixels?.Dispose();
            budget.Release(bytes);
            throw;
        }
    }
}
