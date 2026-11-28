using OctoDesk.Applications.Abstractions;

namespace ImageViewer;

internal sealed class ImageCache
{
    private sealed record Key(Guid Server, Guid Session, string Path, long Size, DateTime ModifiedUtc);
    private readonly Dictionary<Key, (byte[] Buffer, long Use)> _entries = [];
    private readonly object _gate = new();
    private long _bytes;
    private long _clock;

    public async Task<Stream> ReadAsync(AppLaunchRequest request, IAppInstanceContext context, string path,
        bool refresh, bool prefetch, CancellationToken token)
    {
        var stat = await context.StatAsync(path, token);
        var key = new Key(request.ServerId, request.SessionId, path, stat.Length, stat.ModifiedUtc);
        lock (_gate)
        {
            if (!refresh && _entries.TryGetValue(key, out var cached))
            {
                _entries[key] = (cached.Buffer, ++_clock);
                return new MemoryStream(cached.Buffer, writable: false);
            }
        }
        if (prefetch && stat.Length > 5L << 20) return Stream.Null;
        var input = await context.OpenReadAsync(path, 256L << 20, token);
        try
        {
            if (stat.Length != input.Length || await context.StatAsync(path, token) != stat)
                throw new IOException("文件在读取期间发生变化，请重新加载。");
            if (stat.Length > 10L << 20) return input;
            // Retain only the exact-length backing array. Larger files stay on the host's private spool.
            byte[] bytes;
            if (input is MemoryStream memory && memory.TryGetBuffer(out var segment) &&
                segment.Offset == 0 && segment.Array!.Length == stat.Length) bytes = segment.Array;
            else
            {
                bytes = new byte[checked((int)stat.Length)];
                await input.ReadExactlyAsync(bytes, token);
                input.Position = 0;
            }
            lock (_gate)
            {
                if (_entries.Remove(key, out var old)) _bytes -= old.Buffer.Length;
                while (_bytes + bytes.Length > 128L << 20)
                {
                    var victim = _entries.MinBy(pair => pair.Value.Use);
                    _entries.Remove(victim.Key);
                    _bytes -= victim.Value.Buffer.Length;
                }
                _entries.Add(key, (bytes, ++_clock));
                _bytes += bytes.Length;
            }
            return input;
        }
        catch { await input.DisposeAsync(); throw; }
    }
}
