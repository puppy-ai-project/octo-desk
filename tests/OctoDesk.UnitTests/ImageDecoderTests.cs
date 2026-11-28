using ImageViewer;
using SkiaSharp;
using Xunit;

namespace OctoDesk.UnitTests;

public sealed class ImageDecoderTests
{
    [Fact]
    public void DecodesHeicPrimaryImage()
    {
        using var input = typeof(ImageDecoderTests).Assembly.GetManifestResourceStream("viewer-icon.heic")!;
        using var image = ImageDecoder.Decode(input, new DecodeBudget());
        Assert.Equal(SKEncodedImageFormat.Heif, image.Format);
        Assert.Equal(new SKSizeI(64, 64), image.Pixels.Info.Size);
        Assert.True(image.Pixels.GetPixel(12, 12).Blue > 180);
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Webp)]
    public void DecodesEncodedPixels(SKEncodedImageFormat format)
    {
        using var pattern = new SKBitmap(19, 7);
        pattern.Erase(SKColors.Blue);
        using var encoded = pattern.Encode(format, 95);
        using var input = encoded.AsStream();
        using var decoded = ImageDecoder.Decode(input, new DecodeBudget());
        Assert.Equal(new SKSizeI(19, 7), decoded.Pixels.Info.Size);
        Assert.Equal(format, decoded.Format);
        Assert.True(decoded.Pixels.GetPixel(5, 3).Blue > 200);
    }

    [Theory]
    [InlineData("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7", SKEncodedImageFormat.Gif)]
    [InlineData("Qk06AAAAAAAAADYAAAAoAAAAAQAAAAEAAAABABgAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAA/wAAAA==", SKEncodedImageFormat.Bmp)]
    public void DecodesSinglePixelFixture(string fixture, SKEncodedImageFormat format)
    {
        using var input = new MemoryStream(Convert.FromBase64String(fixture));
        using var decoded = ImageDecoder.Decode(input, new DecodeBudget());
        Assert.Equal(format, decoded.Format);
        Assert.Equal(new SKSizeI(1, 1), decoded.Pixels.Info.Size);
    }

    [Fact]
    public void RejectsInvalidDataAndReleasesReservations()
    {
        var budget = new DecodeBudget();
        using var invalid = new MemoryStream("not an image"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => ImageDecoder.Decode(invalid, budget));
        budget.Reserve(256L << 20);
        Assert.Throws<IOException>(() => budget.Reserve(1));
        budget.Release(256L << 20);
        budget.Reserve(256L << 20);
    }
}
