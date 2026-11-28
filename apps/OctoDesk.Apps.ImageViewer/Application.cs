using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using OctoDesk.Applications.Abstractions;
using SkiaSharp;

namespace ImageViewer;

public sealed class Application : IOctoApplication
{
    private readonly SemaphoreSlim _slots = new(2);
    private readonly DecodeBudget _budget = new();
    private readonly ImageCache _cache = new();

    public ValueTask<IAppInstance> CreateAsync(AppLaunchRequest request, IAppInstanceContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IAppInstance>(new Viewer(request, context, _slots, _budget, _cache));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class DecodeBudget
{
    private long _reserved;
    public void Reserve(long bytes)
    {
        if (Interlocked.Add(ref _reserved, bytes) <= 256L << 20) return;
        Release(bytes);
        throw new IOException("图片内存预算已用尽，请关闭其他图片窗口。");
    }
    public void Release(long bytes) => Interlocked.Add(ref _reserved, -bytes);
}

internal sealed class Viewer : IAppInstance
{
    private static readonly string[] Extensions = [".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".heic", ".heif"];
    private readonly AppLaunchRequest _request;
    private readonly IAppInstanceContext _context;
    private readonly SemaphoreSlim _slots;
    private readonly DecodeBudget _budget;
    private readonly ImageCache _cache;
    private CancellationTokenSource? _prefetch;
    private bool _prefetchEnabled = true;
    private bool _suspended;
    private long _reservation;
    private readonly ImageViewport _viewport = new();
    private readonly TextBlock _status = new() { Margin = new Thickness(8, 4) };
    private readonly DockPanel _root = new();
    private readonly string[] _files;
    private CancellationTokenSource? _loading;
    private readonly CancellationTokenSource _lifetime = new();
    private string? _path;
    private bool _started;
    private bool _fullscreen;

    public Viewer(AppLaunchRequest request, IAppInstanceContext context, SemaphoreSlim slots, DecodeBudget budget, ImageCache cache)
    {
        _request = request;
        _context = context;
        _slots = slots;
        _budget = budget;
        _cache = cache;
        _path = request.RemotePath;
        _files = request.DirectorySnapshot.Where(path => Extensions.Contains(Path.GetExtension(path),
            StringComparer.OrdinalIgnoreCase)).ToArray();
        var bar = new WrapPanel { Orientation = Orientation.Horizontal };
        void Add(string label, Action action)
        {
            var button = new Button { Content = label, Margin = new Thickness(2) };
            button.Click += (_, _) => action();
            bar.Children.Add(button);
        }
        Add("上一张", () => Navigate(-1));
        Add("下一张", () => Navigate(1));
        Add("缩小", () => _viewport.Zoom(0.8));
        Add("放大", () => _viewport.Zoom(1.25));
        Add("适应", _viewport.Fit);
        Add("100%", _viewport.ActualSize);
        Add("旋转", _viewport.Rotate);
        Add("全屏", () => _context.SetMaximized(_fullscreen = !_fullscreen));
        Add("重新加载", () => _ = LoadAsync(refresh: true));
        var prefetch = new CheckBox { Content = "预取", IsChecked = true };
        prefetch.IsCheckedChanged += (_, _) =>
        {
            _prefetchEnabled = prefetch.IsChecked == true;
            if (!_prefetchEnabled) _prefetch?.Cancel();
        };
        bar.Children.Add(prefetch);
        Add("下载", () => _ = DownloadAsync());
        DockPanel.SetDock(bar, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        _root.Children.Add(bar);
        _root.Children.Add(_status);
        _root.Children.Add(_viewport);
        _root.KeyDown += (_, e) =>
        {
            if (e.KeyModifiers != KeyModifiers.None || e.Source is TextBox) return;
            switch (e.Key)
            {
                case Key.Left: Navigate(-1); break;
                case Key.Right: Navigate(1); break;
                case Key.Add: case Key.OemPlus: _viewport.Zoom(1.25); break;
                case Key.Subtract: case Key.OemMinus: _viewport.Zoom(0.8); break;
                case Key.D0: _viewport.Fit(); break;
                case Key.D1: _viewport.ActualSize(); break;
                case Key.R: _viewport.Rotate(); break;
                case Key.Escape when _fullscreen: _context.SetMaximized(_fullscreen = false); break;
                default: return;
            }
            e.Handled = true;
        };
    }

    public Guid InstanceId => _request.InstanceId;
    public Control CreateView()
    {
        if (!_started) { _started = true; _ = LoadAsync(); }
        return _root;
    }

    private void Navigate(int step)
    {
        var index = Array.IndexOf(_files, _path);
        if (index < 0 || index + step < 0 || index + step >= _files.Length) return;
        _path = _files[index + step];
        _ = LoadAsync();
    }

    private async Task DownloadAsync()
    {
        try { if (_path != null) await _context.DownloadAsync(_path, _lifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task LoadAsync(bool refresh = false)
    {
        _prefetch?.Cancel();
        _loading?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _loading = request;
        var token = request.Token;
        _viewport.Replace(null);
        _budget.Release(Interlocked.Exchange(ref _reservation, 0));
        _status.Text = "正在加载…";
        try
        {
            var path = _path ?? await _context.PickFileAsync(Extensions, token);
            token.ThrowIfCancellationRequested();
            if (path is null) { _status.Text = "未选择图片"; return; }
            _path = path;
            await _slots.WaitAsync(token);
            try
            {
                await using var stream = await _cache.ReadAsync(_request, _context, path, refresh, false, token);
                var fileSize = stream.Length;
                var decoded = await Task.Run(() => Decode(stream), token);
                if (token.IsCancellationRequested)
                {
                    decoded.Image.Dispose();
                    _budget.Release(decoded.Bytes);
                    return;
                }
                _reservation = decoded.Bytes;
                var bitmap = decoded.Image;
                _viewport.Replace(bitmap, decoded.Origin, decoded.OriginalWidth);
                var preview = bitmap.PixelSize.Width != decoded.OriginalWidth ? " · 降采样预览" : "";
                _status.Text = $"{path}   {decoded.OriginalWidth} × {decoded.OriginalHeight}   {decoded.Format} · {fileSize:N0} B{preview}";
            }
            finally { _slots.Release(); }
            if (!token.IsCancellationRequested && !_suspended && _prefetchEnabled) _ = PrefetchAsync(path);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) _status.Text = ex.Message; }
        finally { if (ReferenceEquals(_loading, request)) _loading = null; }
    }

    private async Task PrefetchAsync(string path)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _prefetch = work;
        try
        {
            // Give rapid navigation priority. Never queue a speculative download behind interactive work.
            await Task.Delay(350, work.Token);
            var index = Array.IndexOf(_files, path);
            if (index < 0) return;
            foreach (var neighbor in new[] { index + 1, index - 1 })
            {
                if (neighbor < 0 || neighbor >= _files.Length) continue;
                if (!await _slots.WaitAsync(0, work.Token)) return;
                try
                {
                    await using var data = await _cache.ReadAsync(_request, _context, _files[neighbor], false, true, work.Token);
                }
                finally { _slots.Release(); }
            }
        }
        catch (Exception) { /* A speculative failure must not displace the displayed image. */ }
        finally { if (ReferenceEquals(_prefetch, work)) _prefetch = null; }
    }

    private (Bitmap Image, long Bytes, SKEncodedOrigin Origin, int OriginalWidth, int OriginalHeight, SKEncodedImageFormat Format) Decode(Stream stream)
    {
        using var decoded = ImageDecoder.Decode(stream, _budget);
        var pixels = decoded.Pixels;
        var bitmap = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, pixels.GetPixels(),
            new PixelSize(pixels.Width, pixels.Height), new Vector(96, 96), pixels.RowBytes);
        return (bitmap, decoded.TransferReservation(), decoded.Origin, decoded.Original.Width, decoded.Original.Height, decoded.Format);
    }

    public ValueTask<bool> CanCloseAsync(CancellationToken ct) => ValueTask.FromResult(true);
    public ValueTask SetVisualSuspendedAsync(bool suspended, CancellationToken ct)
    {
        _suspended = suspended;
        if (suspended) _prefetch?.Cancel();
        _viewport.IsVisible = !suspended;
        return ValueTask.CompletedTask;
    }
    public ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        _viewport.Replace(null);
        _budget.Release(Interlocked.Exchange(ref _reservation, 0));
        return ValueTask.CompletedTask;
    }
}
