using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using OctoDesk.Core.Abstractions;
using OctoDesk.Core.Models;

namespace OctoDesk.Desktop.Services;

/// <summary>
/// 文件管理器图片缩略图懒加载服务（对齐《OctoDesk-图片查看器应用实现方案-v2.0》第 9 节）：
/// 有界 LRU 缓存（按主机+路径+修改时间+大小隔离）、5 MiB 文件上限、并发上限 2、支持取消与失败静默回退，支持 HEIC/HEIF。
/// </summary>
public sealed class RemoteThumbnailService : IDisposable
{
    public const int DefaultMaxSourceFileMb = 5;
    private const int MaxCacheEntries = 120;
    private const int DecodeTargetWidth = 128;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".gif", ".heic", ".heif"
    };

    private readonly ISshSessionManager _sshSessionManager;
    private readonly SemaphoreSlim _concurrencySlots = new(3, 3);
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<CacheItem>> _cacheMap = new(StringComparer.Ordinal);
    private readonly LinkedList<CacheItem> _lruList = new();
    private readonly ConcurrentDictionary<string, byte> _failedKeys = new(StringComparer.Ordinal);
    private long _maxSourceFileBytes = DefaultMaxSourceFileMb * 1024L * 1024L;
    private bool _isEnabled = true;
    private bool _disposed;

    public RemoteThumbnailService(ISshSessionManager sshSessionManager)
    {
        _sshSessionManager = sshSessionManager;
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    public long MaxSourceFileBytes
    {
        get => Interlocked.Read(ref _maxSourceFileBytes);
        set
        {
            var clamped = Math.Clamp(value, 1L * 1024L * 1024L, 100L * 1024L * 1024L);
            if (Interlocked.Exchange(ref _maxSourceFileBytes, clamped) != clamped)
            {
                // 调大或修改上限后清空失败记忆，让此前因超限跳过的大图可重新尝试
                _failedKeys.Clear();
            }
        }
    }

    public void ClearCache()
    {
        lock (_cacheLock)
        {
            _lruList.Clear();
            _cacheMap.Clear();
        }

        _failedKeys.Clear();
    }

    public static bool CanLoadThumbnail(RemoteFileEntry entry)
    {
        if (entry.IsDirectory || entry.IsAccessDenied || !entry.IsImage) return false;
        var ext = Path.GetExtension(entry.Name);
        return !string.IsNullOrEmpty(ext) && SupportedExtensions.Contains(ext);
    }

    public async Task<Bitmap?> GetThumbnailAsync(
        Guid hostId,
        Guid sessionId,
        string remotePath,
        RemoteFileEntry entry,
        CancellationToken cancellationToken)
    {
        if (_disposed || !_isEnabled || sessionId == Guid.Empty || !CanLoadThumbnail(entry)) return null;

        var maxBytes = MaxSourceFileBytes;
        if (TryParseSizeDisplayBytes(entry.SizeDisplay, out var approxBytes) && approxBytes > maxBytes * 1.05)
        {
            return null;
        }

        var cacheKey = $"{hostId:N}|{remotePath}|{entry.ModifiedDisplay}|{entry.SizeDisplay}";
        if (TryGetCached(cacheKey, out var cached))
        {
            return cached;
        }

        if (_failedKeys.ContainsKey(cacheKey))
        {
            return null;
        }

        await _concurrencySlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? timeoutCts = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryGetCached(cacheKey, out cached))
            {
                return cached;
            }

            maxBytes = MaxSourceFileBytes;
            var timeoutSeconds = Math.Clamp((int)(maxBytes / (1024L * 1024L) * 2), 12, 45);
            timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            await using var stream = await _sshSessionManager
                .ReadRegularFileAsync(sessionId, remotePath, maxBytes, timeoutCts.Token)
                .ConfigureAwait(false);

            timeoutCts.Token.ThrowIfCancellationRequested();

            var ext = Path.GetExtension(entry.Name);
            var isHeif = ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".heif", StringComparison.OrdinalIgnoreCase);

            var bitmap = await Task.Run(() =>
            {
                if (stream.CanSeek) stream.Position = 0;
                if (isHeif)
                {
                    if (!OperatingSystem.IsMacOS()) return null;
                    using var ms = new MemoryStream();
                    stream.CopyTo(ms);
                    return DecodeMacHeifThumbnail(ms.ToArray(), DecodeTargetWidth);
                }

                return Bitmap.DecodeToWidth(stream, DecodeTargetWidth);
            }, timeoutCts.Token).ConfigureAwait(false);

            if (bitmap is null)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    _failedKeys.TryAdd(cacheKey, 0);
                }
                return null;
            }

            PutCached(cacheKey, bitmap);
            return bitmap;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            // 仅在非取消、非超时的真实永久错误（如超限/损坏/无权限）时记录失败，避免快速滚动中断误拉黑
            if (!cancellationToken.IsCancellationRequested && timeoutCts?.IsCancellationRequested != true)
            {
                _failedKeys.TryAdd(cacheKey, 0);
            }
            return null;
        }
        finally
        {
            timeoutCts?.Dispose();
            if (!_disposed)
            {
                _concurrencySlots.Release();
            }
        }
    }

    private static bool TryParseSizeDisplayBytes(string? sizeDisplay, out double bytes)
    {
        bytes = 0;
        if (string.IsNullOrWhiteSpace(sizeDisplay)) return false;
        var parts = sizeDisplay.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var val))
        {
            return false;
        }

        var multiplier = parts[1].ToUpperInvariant() switch
        {
            "B" => 1d,
            "KB" => 1024d,
            "MB" => 1024d * 1024d,
            "GB" => 1024d * 1024d * 1024d,
            "TB" => 1024d * 1024d * 1024d * 1024d,
            _ => 0d
        };

        if (multiplier <= 0) return false;
        bytes = val * multiplier;
        return true;
    }

    private bool TryGetCached(string key, out Bitmap? bitmap)
    {
        lock (_cacheLock)
        {
            if (_cacheMap.TryGetValue(key, out var node))
            {
                _lruList.Remove(node);
                _lruList.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
        }

        bitmap = null;
        return false;
    }

    private void PutCached(string key, Bitmap bitmap)
    {
        lock (_cacheLock)
        {
            if (_disposed)
            {
                bitmap.Dispose();
                return;
            }

            if (_cacheMap.TryGetValue(key, out var existing))
            {
                _lruList.Remove(existing);
                _lruList.AddFirst(existing);
                bitmap.Dispose();
                return;
            }

            var node = new LinkedListNode<CacheItem>(new CacheItem(key, bitmap));
            _lruList.AddFirst(node);
            _cacheMap[key] = node;

            while (_lruList.Count > MaxCacheEntries && _lruList.Last is { } oldest)
            {
                _lruList.RemoveLast();
                _cacheMap.Remove(oldest.Value.Key);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_cacheLock)
        {
            foreach (var item in _lruList)
            {
                item.Bitmap.Dispose();
            }

            _lruList.Clear();
            _cacheMap.Clear();
        }

        _failedKeys.Clear();
        _concurrencySlots.Dispose();
    }

    private sealed record CacheItem(string Key, Bitmap Bitmap);

    private const string CfLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string IoLib = "/System/Library/Frameworks/ImageIO.framework/ImageIO";
    private const string CgLib = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";

    private static Bitmap? DecodeMacHeifThumbnail(byte[] encoded, int maxPixelSize)
    {
        var releases = new Stack<nint>();
        nint Own(nint value)
        {
            if (value != 0) releases.Push(value);
            return value;
        }

        var io = NativeLibrary.Load(IoLib);
        var cf = NativeLibrary.Load(CfLib);
        nint Const(nint lib, string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(lib, name));
        try
        {
            var data = Own(CFDataCreate(0, encoded, encoded.Length));
            if (data == 0) return null;
            var source = Own(CGImageSourceCreateWithData(data, 0));
            if (source == 0) return null;
            var index = CGImageSourceGetPrimaryImageIndex(source);
            var limit = Own(CFNumberCreate(0, 3, ref maxPixelSize));
            var yes = Const(cf, "kCFBooleanTrue");
            var options = Own(CFDictionaryCreate(
                0,
                [Const(io, "kCGImageSourceCreateThumbnailFromImageAlways"), Const(io, "kCGImageSourceCreateThumbnailWithTransform"), Const(io, "kCGImageSourceThumbnailMaxPixelSize")],
                [yes, yes, limit],
                3, 0, 0));
            var cgImage = Own(CGImageSourceCreateThumbnailAtIndex(source, index, options));
            if (cgImage == 0) return null;

            var width = (int)CGImageGetWidth(cgImage);
            var height = (int)CGImageGetHeight(cgImage);
            if (width <= 0 || height <= 0) return null;

            var stride = width * 4;
            var buffer = new byte[stride * height];
            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                var colorSpace = Own(CGColorSpaceCreateDeviceRGB());
                var ctx = Own(CGBitmapContextCreate(handle.AddrOfPinnedObject(), width, height, 8, stride, colorSpace, 0x2002));
                if (ctx == 0) return null;
                CGContextDrawImage(ctx, new CgRect(0, 0, width, height), cgImage);
                return new Bitmap(
                    PixelFormat.Bgra8888,
                    AlphaFormat.Premul,
                    handle.AddrOfPinnedObject(),
                    new PixelSize(width, height),
                    new Vector(96, 96),
                    stride);
            }
            finally
            {
                handle.Free();
            }
        }
        finally
        {
            while (releases.TryPop(out var v)) CFRelease(v);
            NativeLibrary.Free(cf);
            NativeLibrary.Free(io);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct CgRect(double X, double Y, double Width, double Height);
    [DllImport(CfLib)] private static extern nint CFDataCreate(nint allocator, byte[] bytes, nint length);
    [DllImport(CfLib)] private static extern void CFRelease(nint value);
    [DllImport(CfLib)] private static extern nint CFNumberCreate(nint allocator, int type, ref int value);
    [DllImport(CfLib)] private static extern nint CFDictionaryCreate(nint allocator, nint[] keys, nint[] values, nint count, nint keyCallbacks, nint valueCallbacks);
    [DllImport(IoLib)] private static extern nint CGImageSourceCreateWithData(nint data, nint options);
    [DllImport(IoLib)] private static extern nuint CGImageSourceGetPrimaryImageIndex(nint source);
    [DllImport(IoLib)] private static extern nint CGImageSourceCreateThumbnailAtIndex(nint source, nuint index, nint options);
    [DllImport(CgLib)] private static extern nuint CGImageGetWidth(nint image);
    [DllImport(CgLib)] private static extern nuint CGImageGetHeight(nint image);
    [DllImport(CgLib)] private static extern nint CGColorSpaceCreateDeviceRGB();
    [DllImport(CgLib)] private static extern nint CGBitmapContextCreate(nint data, nint width, nint height, nint bits, nint stride, nint color, uint flags);
    [DllImport(CgLib)] private static extern void CGContextDrawImage(nint context, CgRect rect, nint image);
}
