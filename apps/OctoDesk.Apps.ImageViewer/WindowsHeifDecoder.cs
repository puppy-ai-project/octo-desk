using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace ImageViewer;

[SupportedOSPlatform("windows")]
internal static class WindowsHeifDecoder
{
    // WIC reads the HEIF primary image through the installed system codec. No shell or external viewer is invoked.
    public static DecodedPixels Decode(byte[] encoded, DecodeBudget budget)
    {
        var owned = new Stack<object>();
        T Own<T>(T value) where T : class { owned.Push(value); return value; }
        try
        {
            var factoryType = Type.GetTypeFromCLSID(new Guid("cacaf262-9370-4615-a13b-9f5539da4c0a"), true)!;
            var factory = Own((IFactory)Activator.CreateInstance(factoryType)!);
            var stream = Own(SHCreateMemStream(encoded, (uint)encoded.Length) ?? throw new OutOfMemoryException());
            factory.CreateDecoderFromStream(stream, 0, 0, out var decoder);
            Own(decoder).GetFrame(0, out var frame);
            Own(frame).GetSize(out var width, out var height);
            return HeifDecoder.Render(checked((int)width), checked((int)height), budget, pixels =>
            {
                ISource source = (ISource)frame;
                if (pixels.Width != width || pixels.Height != height)
                {
                    factory.CreateBitmapScaler(out var scaler);
                    Own(scaler).Initialize(source, (uint)pixels.Width, (uint)pixels.Height, 2);
                    source = (ISource)scaler;
                }
                var format = new Guid("6fddc324-4e03-4bfe-b185-3d77768dc910"); // 32bppPBGRA
                WICConvertBitmapSource(ref format, source, out var converted);
                Own(converted).CopyPixels(0, (uint)pixels.RowBytes, checked((uint)(pixels.RowBytes * pixels.Height)), pixels.GetPixels());
            });
        }
        catch (COMException ex) when ((uint)ex.HResult is 0x88982F50 or 0x88982F07 or 0xC00D5212)
        {
            throw new InvalidDataException("Windows 无法解码此 HEIF 照片，请检查 HEIF 图像扩展和 HEVC 视频扩展。", ex);
        }
        finally { while (owned.TryPop(out var obj)) Marshal.ReleaseComObject(obj); }
    }

    [DllImport("shlwapi.dll")] [return: MarshalAs(UnmanagedType.Interface)]
    private static extern IStream? SHCreateMemStream(byte[] bytes, uint size);
    [DllImport("windowscodecs.dll", PreserveSig = false)]
    private static extern void WICConvertBitmapSource(ref Guid format, ISource source, out ISource converted);

    // Unused methods preserve the native COM vtable slot order.
    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFactory
    {
        void CreateDecoderFromFilename();
        void CreateDecoderFromStream(IStream stream, nint vendor, uint options, out IDecoder decoder);
        void CreateDecoderFromFileHandle(); void CreateComponentInfo(); void CreateDecoder(); void CreateEncoder();
        void CreatePalette(); void CreateFormatConverter();
        void CreateBitmapScaler(out IScaler scaler);
    }
    [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDecoder
    {
        void QueryCapability(); void Initialize(); void GetContainerFormat(); void GetDecoderInfo(); void CopyPalette();
        void GetMetadataQueryReader(); void GetPreview(); void GetColorContexts(); void GetThumbnail(); void GetFrameCount();
        void GetFrame(uint index, out IFrame frame);
    }
    [ComImport, Guid("3b16811b-6a43-4ec9-a813-3d930c13b940"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFrame { void GetSize(out uint width, out uint height); }
    [ComImport, Guid("00000302-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IScaler
    {
        void GetSize(); void GetPixelFormat(); void GetResolution(); void CopyPalette(); void CopyPixels();
        void Initialize(ISource source, uint width, uint height, uint interpolation);
    }
    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISource
    {
        void GetSize(out uint width, out uint height); void GetPixelFormat(); void GetResolution(); void CopyPalette();
        void CopyPixels(nint rect, uint stride, uint size, nint pixels);
    }
}
