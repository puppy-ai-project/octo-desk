using System.Runtime.InteropServices;
using SkiaSharp;

namespace ImageViewer;

internal static class MacHeifDecoder
{
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string IO = "/System/Library/Frameworks/ImageIO.framework/ImageIO";
    private const string CG = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    public static DecodedPixels Decode(byte[] encoded, DecodeBudget budget)
    {
        // All CF objects created or copied below are owned here. Dictionary keys and boolean constants are borrowed.
        var releases = new Stack<nint>();
        nint Own(nint value)
        {
            if (value == 0) throw new InvalidDataException("HEIF 主图损坏或无法解码。");
            releases.Push(value);
            return value;
        }
        var io = NativeLibrary.Load(IO);
        var cf = NativeLibrary.Load(CF);
        nint Constant(nint library, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));
        try
        {
            var data = Own(CFDataCreate(0, encoded, encoded.Length));
            var source = Own(CGImageSourceCreateWithData(data, 0));
            var index = CGImageSourceGetPrimaryImageIndex(source);
            var props = Own(CGImageSourceCopyPropertiesAtIndex(source, index, 0));
            int Number(string key)
            {
                var number = CFDictionaryGetValue(props, Constant(io, key));
                return number != 0 && CFNumberGetValue(number, 3, out var value) ? value : 0;
            }
            int width = Number("kCGImagePropertyPixelWidth"), height = Number("kCGImagePropertyPixelHeight");
            if (Number("kCGImagePropertyOrientation") is >= 5 and <= 8) (width, height) = (height, width);
            return HeifDecoder.Render(width, height, budget, pixels =>
            {
                int max = Math.Max(pixels.Width, pixels.Height);
                var limit = Own(CFNumberCreate(0, 3, ref max));
                var yes = Constant(cf, "kCFBooleanTrue");
                var options = Own(CFDictionaryCreate(0,
                    [Constant(io, "kCGImageSourceCreateThumbnailFromImageAlways"), Constant(io, "kCGImageSourceCreateThumbnailWithTransform"),
                        Constant(io, "kCGImageSourceThumbnailMaxPixelSize")], [yes, yes, limit], 3, 0, 0));
                var image = Own(CGImageSourceCreateThumbnailAtIndex(source, index, options));
                var color = Own(CGColorSpaceCreateDeviceRGB());
                var bitmap = Own(CGBitmapContextCreate(pixels.GetPixels(), pixels.Width, pixels.Height, 8,
                    pixels.RowBytes, color, 0x2002)); // little-endian, premultiplied first = BGRA
                CGContextDrawImage(bitmap, new Rect(0, 0, pixels.Width, pixels.Height), image);
            });
        }
        finally
        {
            while (releases.TryPop(out var value)) CFRelease(value);
            NativeLibrary.Free(cf);
            NativeLibrary.Free(io);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct Rect(double X, double Y, double Width, double Height);
    [DllImport(CF)] private static extern nint CFDataCreate(nint allocator, byte[] bytes, nint length);
    [DllImport(CF)] private static extern void CFRelease(nint value);
    [DllImport(CF)] private static extern nint CFDictionaryGetValue(nint dictionary, nint key);
    [DllImport(CF)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CFNumberGetValue(nint number, int type, out int value);
    [DllImport(CF)] private static extern nint CFNumberCreate(nint allocator, int type, ref int value);
    [DllImport(CF)] private static extern nint CFDictionaryCreate(nint allocator, nint[] keys, nint[] values, nint count, nint keyCallbacks, nint valueCallbacks);
    [DllImport(IO)] private static extern nint CGImageSourceCreateWithData(nint data, nint options);
    [DllImport(IO)] private static extern nuint CGImageSourceGetPrimaryImageIndex(nint source);
    [DllImport(IO)] private static extern nint CGImageSourceCopyPropertiesAtIndex(nint source, nuint index, nint options);
    [DllImport(IO)] private static extern nint CGImageSourceCreateThumbnailAtIndex(nint source, nuint index, nint options);
    [DllImport(CG)] private static extern nint CGColorSpaceCreateDeviceRGB();
    [DllImport(CG)] private static extern nint CGBitmapContextCreate(nint data, nint width, nint height, nint bits, nint stride, nint color, uint flags);
    [DllImport(CG)] private static extern void CGContextDrawImage(nint context, Rect rect, nint image);
}
