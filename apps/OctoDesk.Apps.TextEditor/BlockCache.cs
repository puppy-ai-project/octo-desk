using OctoDesk.Applications.Abstractions;

namespace OctoDesk.Apps.TextEditor;

/// <summary>Instance-local security domain and version, application-wide byte accounting and eviction order.</summary>
internal sealed class BlockCache
{
    private const int Block = 256 * 1024;
    private sealed record Key(Guid Document, long Generation, long Offset);
    private readonly Dictionary<Key, (byte[] Data, long Used)> _entries = [];
    private readonly Dictionary<Key, Task<byte[]>> _pending = [];
    private long _clock, _bytes;

    public async Task<byte[]> ReadAsync(Guid id, long generation, ITextFileContext context, string path,
        long offset, int count, CancellationToken lifetime, CancellationToken token)
    {
        var result = new byte[count];
        int copied = 0;
        while (copied < count)
        {
            long pos = checked(offset+copied);
            long start = pos-pos%Block;
            var key = new Key(id,generation,start);
            Task<byte[]> task;
            lock (_entries)
            {
                if (_entries.TryGetValue(key,out var cached))
                {
                    _entries[key] = (cached.Data,++_clock);
                    task = Task.FromResult(cached.Data);
                }
                else if (!_pending.TryGetValue(key,out task!))
                {
                    task = FetchAsync(key,context,path,lifetime);
                    _pending.Add(key,task);
                }
            }
            var data = await task.WaitAsync(token);
            var begin = (int)(pos-start);
            var n = Math.Min(count-copied,data.Length-begin);
            if (n<=0) break;
            data.AsSpan(begin,n).CopyTo(result.AsSpan(copied));
            copied += n;
            if (data.Length<Block) break;
        }
        return copied == count ? result : result[..copied];
    }

    private async Task<byte[]> FetchAsync(Key key,ITextFileContext context,string path,CancellationToken token)
    {
        await Task.Yield();
        try
        {
            var bytes = await context.ReadRangeAsync(path,key.Offset,Block,token);
            token.ThrowIfCancellationRequested();
            lock (_entries)
            {
                while (_entries.Count(pair => pair.Key.Document==key.Document) >= 64)
                    Evict(_entries.Where(pair => pair.Key.Document==key.Document).MinBy(pair => pair.Value.Used).Key);
                while (_bytes+bytes.Length>128L<<20 && _entries.Count>0)
                    Evict(_entries.MinBy(pair => pair.Value.Used).Key);
                _entries[key]=(bytes,++_clock); _bytes+=bytes.Length;
            }
            return bytes;
        }
        finally { lock (_entries) _pending.Remove(key); }
    }
    private void Evict(Key key) { _bytes-=_entries[key].Data.Length; _entries.Remove(key); }
    public void Drop(Guid id)
    {
        lock (_entries) foreach(var key in _entries.Keys.Where(key => key.Document==id).ToArray()) Evict(key);
    }
}
