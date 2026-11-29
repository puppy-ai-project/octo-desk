namespace OctoDesk.Apps.TextEditor;

internal sealed class DocumentBudget
{
    public BlockCache Blocks { get; } = new();
    private long _reserved;
    public IDisposable Reserve(long bytes)
    {
        if (Interlocked.Add(ref _reserved, bytes) <= 512L << 20)
            return new Reservation(this, bytes);
        Interlocked.Add(ref _reserved,-bytes);
        throw new IOException("编辑文档内存预算已满，请关闭其他文档或使用分页查看。");
    }
    private sealed class Reservation(DocumentBudget owner,long bytes) : IDisposable
    {
        private long _bytes = bytes;
        public void Dispose() => Interlocked.Add(ref owner._reserved,-Interlocked.Exchange(ref _bytes,0));
    }
}
