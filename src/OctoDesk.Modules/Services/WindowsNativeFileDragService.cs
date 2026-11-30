using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using OctoDesk.Core.Models;

namespace OctoDesk.Modules.Services;

/// <summary>
/// Windows 原生 OLE 拖拽桥接（基于 DoDragDrop + IDataObject CF_HDROP 延迟渲染 + IDragSourceHelper 鼠标预览图）。
/// 拖动远端文件/目录时鼠标旁实时跟随显示高清文件图标与名称；松手落入 Windows 桌面或任意资源管理器目录后，
/// 立即触发 SFTP 流式下载并交由 Explorer 精准写入用户松手的宿主机目标目录。
/// </summary>
internal static class WindowsNativeFileDragService
{
    private const short CfHdrop = 15;
    private const int DropEffectNone = 0;
    private const int DropEffectCopy = 1;
    private const int DropEffectMove = 2;
    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const int DRAGDROP_S_DROP = 0x00040100;
    private const int DRAGDROP_S_CANCEL = 0x00040101;
    private const int DRAGDROP_S_USEDEFAULTCURSORS = 0x00040102;
    private const int DV_E_FORMATETC = unchecked((int)0x80040064);
    private const int E_NOTIMPL = unchecked((int)0x80004001);
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint GMEM_ZEROINIT = 0x0040;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const uint PM_REMOVE = 0x0001;
    private const uint MK_LBUTTON = 0x0001;
    private const uint CLSCTX_INPROC_SERVER = 1;

    private static readonly Guid ClsidDragDropHelper = new("4657278A-411B-11D2-839A-00C04FD918D0");
    private static readonly Guid IidDragSourceHelper = new("DE5BF786-477A-11D2-839D-00C04FD918D0");

    public static bool TryBeginRemoteFileDrag(
        Visual sourceVisual,
        RemoteFileEntry entry,
        Func<string, string, Task<bool>> writeToDestinationAsync,
        IReadOnlyList<RemoteFileEntry>? previewEntries = null,
        IReadOnlyDictionary<string, Bitmap>? thumbnails = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var dataObject = new RemoteFileDataObject(entry, writeToDestinationAsync);
            var dropSource = new RemoteFileDropSource();

            // 为 Windows Shell 注入高清列表式拖拽预览图（鼠标旁实时显示文件/目录图标与名称）
            AttachDragImage(
                sourceVisual,
                previewEntries is { Count: > 0 } ? previewEntries : [entry],
                thumbnails,
                dataObject);

            var hr = DoDragDrop(dataObject, dropSource, DropEffectCopy | DropEffectMove, out _);
            dataObject.ScheduleStagingCleanup();
            return hr == DRAGDROP_S_DROP || hr == DRAGDROP_S_CANCEL || hr == S_OK;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 供单元测试验证 DROPFILES（Unicode）二进制结构布局正确性。
    /// </summary>
    internal static byte[] BuildDropFilesPayload(string localPath)
    {
        // DROPFILES 结构体固定 20 字节：pFiles(4), pt.x(4), pt.y(4), fNC(4), fWide(4)
        var pathBytes = Encoding.Unicode.GetBytes(localPath + "\0\0");
        var payload = new byte[20 + pathBytes.Length];
        BitConverter.GetBytes(20).CopyTo(payload, 0);  // pFiles = 20
        BitConverter.GetBytes(1).CopyTo(payload, 16);  // fWide = 1 (UTF-16LE)
        Buffer.BlockCopy(pathBytes, 0, payload, 20, pathBytes.Length);
        return payload;
    }

    private static void AttachDragImage(
        Visual sourceVisual,
        IReadOnlyList<RemoteFileEntry> entries,
        IReadOnlyDictionary<string, Bitmap>? thumbnails,
        IDataObject dataObject)
    {
        IntPtr hBitmap = IntPtr.Zero;
        try
        {
            var scale = TopLevel.GetTopLevel(sourceVisual)?.RenderScaling ?? 1.0;
            if (scale <= 0) scale = 1.0;

            var preview = DragPreviewRenderer.Render(entries, scale, thumbnails);
            hBitmap = CreateAlphaBitmap(preview.Bgra32Pixels, preview.PixelWidth, preview.PixelHeight);
            if (hBitmap == IntPtr.Zero) return;

            var clsid = ClsidDragDropHelper;
            var iid = IidDragSourceHelper;
            var hr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iid, out var helperObj);
            if (hr != S_OK || helperObj is not IDragSourceHelper helper)
            {
                DeleteObject(hBitmap);
                return;
            }

            var shdi = new SHDRAGIMAGE
            {
                SizeDragImage = new SIZE { cx = preview.PixelWidth, cy = preview.PixelHeight },
                PtOffset = new POINT
                {
                    x = Math.Min((int)Math.Round(28 * scale), preview.PixelWidth / 2),
                    y = Math.Min((int)Math.Round(14 * scale), preview.PixelHeight / 2)
                },
                HBmpDragImage = hBitmap,
                CrColorKey = 0xFFFFFFFF
            };

            // InitializeFromBitmap 成功后所有权移交给 Shell，无需手动 DeleteObject
            if (helper.InitializeFromBitmap(ref shdi, dataObject) != S_OK)
            {
                DeleteObject(hBitmap);
            }
        }
        catch
        {
            if (hBitmap != IntPtr.Zero)
            {
                DeleteObject(hBitmap);
            }
        }
    }

    private static IntPtr CreateAlphaBitmap(byte[] bgraPixels, int width, int height)
    {
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down DIB，与 Avalonia 像素行序一致
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB
            }
        };

        var hdc = GetDC(IntPtr.Zero);
        try
        {
            var hBitmap = CreateDIBSection(hdc, ref bmi, DIB_RGB_COLORS, out var bitsPtr, IntPtr.Zero, 0);
            if (hBitmap != IntPtr.Zero && bitsPtr != IntPtr.Zero)
            {
                var maxBytes = Math.Min(bgraPixels.Length, width * height * 4);
                Marshal.Copy(bgraPixels, 0, bitsPtr, maxBytes);
            }

            return hBitmap;
        }
        finally
        {
            if (hdc != IntPtr.Zero)
            {
                ReleaseDC(IntPtr.Zero, hdc);
            }
        }
    }

    private sealed class RemoteFileDropSource : IDropSource
    {
        public int QueryContinueDrag(bool fEscapePressed, uint grfKeyState)
        {
            if (fEscapePressed)
            {
                return DRAGDROP_S_CANCEL;
            }

            if ((grfKeyState & MK_LBUTTON) == 0)
            {
                return DRAGDROP_S_DROP;
            }

            return S_OK;
        }

        public int GiveFeedback(uint dwEffect) => DRAGDROP_S_USEDEFAULTCURSORS;
    }

    private sealed class RemoteFileDataObject : IDataObject
    {
        private static readonly short CfInShellDragLoop = (short)RegisterClipboardFormatW("InShellDragLoop");

        private readonly RemoteFileEntry _entry;
        private readonly Func<string, string, Task<bool>> _writeToDestinationAsync;
        private readonly List<(FORMATETC Format, byte[] Data)> _extraFormats = [];
        private readonly object _syncLock = new();

        private bool _inDragLoop = true;
        private string? _stagingDir;
        private string? _downloadedPath;
        private bool _downloadAttempted;

        public RemoteFileDataObject(
            RemoteFileEntry entry,
            Func<string, string, Task<bool>> writeToDestinationAsync)
        {
            _entry = entry;
            _writeToDestinationAsync = writeToDestinationAsync;
        }

        public int QueryGetData(ref FORMATETC format)
        {
            if (format.cfFormat == CfHdrop && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
            {
                return S_OK;
            }

            lock (_syncLock)
            {
                foreach (var item in _extraFormats)
                {
                    if (item.Format.cfFormat == format.cfFormat && (item.Format.tymed & format.tymed) != 0)
                    {
                        return S_OK;
                    }
                }
            }

            return DV_E_FORMATETC;
        }

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            medium = default;

            if (format.cfFormat == CfHdrop && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
            {
                // 仅在用户松手退出拖拽循环后才触发远端 SFTP 流式下载，避免拖动过程中误触发
                if (_inDragLoop)
                {
                    Marshal.ThrowExceptionForHR(DV_E_FORMATETC);
                }

                var localPath = EnsureDownloadedToStaging();
                if (string.IsNullOrWhiteSpace(localPath))
                {
                    Marshal.ThrowExceptionForHR(DV_E_FORMATETC);
                }

                var payload = BuildDropFilesPayload(localPath!);
                medium = CreateHGlobalMedium(payload);
                return;
            }

            lock (_syncLock)
            {
                foreach (var item in _extraFormats)
                {
                    if (item.Format.cfFormat == format.cfFormat && (item.Format.tymed & format.tymed) != 0)
                    {
                        medium = CreateHGlobalMedium(item.Data);
                        return;
                    }
                }
            }

            Marshal.ThrowExceptionForHR(DV_E_FORMATETC);
        }

        public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release)
        {
            try
            {
                if (medium.tymed != TYMED.TYMED_HGLOBAL || medium.unionmember == IntPtr.Zero)
                {
                    return;
                }

                var bytes = ReadHGlobalBytes(medium.unionmember);
                if (bytes is null) return;

                if (formatIn.cfFormat == CfInShellDragLoop && bytes.Length >= 4)
                {
                    _inDragLoop = BitConverter.ToInt32(bytes, 0) != 0;
                }

                lock (_syncLock)
                {
                    for (var i = 0; i < _extraFormats.Count; i++)
                    {
                        if (_extraFormats[i].Format.cfFormat == formatIn.cfFormat)
                        {
                            _extraFormats[i] = (formatIn, bytes);
                            return;
                        }
                    }

                    _extraFormats.Add((formatIn, bytes));
                }
            }
            finally
            {
                if (release)
                {
                    ReleaseStgMedium(ref medium);
                }
            }
        }

        public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
        {
            var formats = new List<FORMATETC>
            {
                new()
                {
                    cfFormat = CfHdrop,
                    dwAspect = DVASPECT.DVASPECT_CONTENT,
                    lindex = -1,
                    tymed = TYMED.TYMED_HGLOBAL
                }
            };

            lock (_syncLock)
            {
                formats.AddRange(_extraFormats.Select(x => x.Format));
            }

            return new FormatEtcEnumerator(formats);
        }

        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => Marshal.ThrowExceptionForHR(E_NOTIMPL);
        public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut) { formatOut = formatIn; return E_NOTIMPL; }
        public int DAdvise(ref FORMATETC pFormatetc, ADVF advf, IAdviseSink adviseSink, out int connection) { connection = 0; return E_NOTIMPL; }
        public void DUnadvise(int connection) => Marshal.ThrowExceptionForHR(E_NOTIMPL);
        public int EnumDAdvise(out IEnumSTATDATA? enumAdvise) { enumAdvise = null; return E_NOTIMPL; }

        public void ScheduleStagingCleanup()
        {
            var dir = _stagingDir;
            if (string.IsNullOrWhiteSpace(dir)) return;

            _ = Task.Run(async () =>
            {
                // 留出时间给 Windows Explorer 完成跨盘拷贝后清理暂存目录
                await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                try
                {
                    if (Directory.Exists(dir))
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                }
                catch
                {
                }
            });
        }

        private string? EnsureDownloadedToStaging()
        {
            if (_downloadAttempted)
            {
                return _downloadedPath;
            }

            _downloadAttempted = true;
            _stagingDir = Path.Combine(Path.GetTempPath(), "OctoDeskDrag", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_stagingDir);

            var downloadTask = _writeToDestinationAsync(_stagingDir, _entry.Name);

            // 在 STA 线程泵送 Win32 消息循环，确保下载期间主窗口进度条、速率与取消按钮保持实时响应
            while (!downloadTask.IsCompleted)
            {
                while (PeekMessageW(out var msg, IntPtr.Zero, 0, 0, PM_REMOVE))
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }

                Thread.Sleep(16);
            }

            if (downloadTask.IsCompletedSuccessfully && downloadTask.Result)
            {
                var expected = Path.Combine(_stagingDir, _entry.Name);
                if (File.Exists(expected) || Directory.Exists(expected))
                {
                    _downloadedPath = expected;
                    return _downloadedPath;
                }

                var fallback = Directory.EnumerateFileSystemEntries(_stagingDir).FirstOrDefault();
                _downloadedPath = fallback;
                return _downloadedPath;
            }

            return null;
        }

        private static STGMEDIUM CreateHGlobalMedium(byte[] bytes)
        {
            var hGlobal = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, (nuint)Math.Max(1, bytes.Length));
            var ptr = GlobalLock(hGlobal);
            try
            {
                if (ptr != IntPtr.Zero && bytes.Length > 0)
                {
                    Marshal.Copy(bytes, 0, ptr, bytes.Length);
                }
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }

            return new STGMEDIUM
            {
                tymed = TYMED.TYMED_HGLOBAL,
                unionmember = hGlobal,
                pUnkForRelease = null
            };
        }

        private static byte[]? ReadHGlobalBytes(IntPtr hGlobal)
        {
            var size = (int)GlobalSize(hGlobal);
            if (size <= 0) return null;
            var ptr = GlobalLock(hGlobal);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                var buffer = new byte[size];
                Marshal.Copy(ptr, buffer, 0, size);
                return buffer;
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }
        }
    }

    private sealed class FormatEtcEnumerator : IEnumFORMATETC
    {
        private readonly List<FORMATETC> _formats;
        private int _index;

        public FormatEtcEnumerator(List<FORMATETC> formats, int startIndex = 0)
        {
            _formats = formats;
            _index = startIndex;
        }

        public int Next(int celt, FORMATETC[] rgelt, int[]? pceltFetched)
        {
            var fetched = 0;
            while (fetched < celt && _index < _formats.Count)
            {
                rgelt[fetched++] = _formats[_index++];
            }

            if (pceltFetched is { Length: > 0 })
            {
                pceltFetched[0] = fetched;
            }

            return fetched == celt ? S_OK : S_FALSE;
        }

        public int Skip(int celt)
        {
            _index += celt;
            return _index <= _formats.Count ? S_OK : S_FALSE;
        }

        public int Reset()
        {
            _index = 0;
            return S_OK;
        }

        public void Clone(out IEnumFORMATETC newEnum)
        {
            newEnum = new FormatEtcEnumerator(_formats, _index);
        }
    }

    [ComImport]
    [Guid("00000121-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropSource
    {
        [PreserveSig]
        int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool fEscapePressed, uint grfKeyState);

        [PreserveSig]
        int GiveFeedback(uint dwEffect);
    }

    [ComImport]
    [Guid("DE5BF786-477A-11D2-839D-00C04FD918D0")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDragSourceHelper
    {
        [PreserveSig]
        int InitializeFromBitmap(ref SHDRAGIMAGE pshdi, IDataObject pDataObject);

        [PreserveSig]
        int InitializeFromWindow(IntPtr hwnd, ref POINT ppt, IDataObject pDataObject);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx;
        public int cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHDRAGIMAGE
    {
        public SIZE SizeDragImage;
        public POINT PtOffset;
        public IntPtr HBmpDragImage;
        public uint CrColorKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    [DllImport("ole32.dll")]
    private static extern int DoDragDrop(IDataObject pDataObj, IDropSource pDropSource, int dwOKEffects, out int pdwEffect);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM pmedium);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(IntPtr hMem);
}
