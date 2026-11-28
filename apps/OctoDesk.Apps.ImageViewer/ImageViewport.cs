using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace ImageViewer;

internal sealed class ImageViewport : Control
{
    private static readonly IBrush Background = new SolidColorBrush(Color.Parse("#171B24"));
    private Bitmap? _image;
    private bool _fit = true;
    private double _scale = 1;
    private int _turns;
    private bool _mirror;
    private int _originalWidth;
    private Vector _offset;
    private Point? _drag;

    public ImageViewport() { ClipToBounds = true; Focusable = true; }

    public void Replace(Bitmap? image, SkiaSharp.SKEncodedOrigin origin = SkiaSharp.SKEncodedOrigin.TopLeft, int originalWidth = 0)
    {
        var previous = _image;
        _image = image;
        _originalWidth = originalWidth;
        (_turns, _mirror) = origin switch
        {
            SkiaSharp.SKEncodedOrigin.TopRight => (0, true),
            SkiaSharp.SKEncodedOrigin.BottomRight => (2, false),
            SkiaSharp.SKEncodedOrigin.BottomLeft => (2, true),
            SkiaSharp.SKEncodedOrigin.LeftTop => (3, true),
            SkiaSharp.SKEncodedOrigin.RightTop => (1, false),
            SkiaSharp.SKEncodedOrigin.RightBottom => (1, true),
            SkiaSharp.SKEncodedOrigin.LeftBottom => (3, false),
            _ => (0, false)
        };
        Fit();
        previous?.Dispose();
    }

    private double Scale => _fit && _image is not null
        ? Math.Min(Bounds.Width / (_turns % 2 == 0 ? _image.Size.Width : _image.Size.Height),
            Bounds.Height / (_turns % 2 == 0 ? _image.Size.Height : _image.Size.Width)) : _scale;

    public void Zoom(double factor, Point? anchor = null)
    {
        var old = Scale;
        if (old <= 0) return;
        _scale = Math.Clamp(old * factor, 0.05, 16);
        var point = (anchor ?? new Rect(Bounds.Size).Center) - new Rect(Bounds.Size).Center;
        _offset = point - (point - _offset) * (_scale / old);
        _fit = false;
        InvalidateVisual();
    }

    public void Fit() { _fit = true; _offset = default; InvalidateVisual(); }
    public void ActualSize()
    {
        _fit = false;
        _scale = (_image == null ? 1 : _originalWidth / (double)_image.PixelSize.Width) / (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
        _offset = default;
        InvalidateVisual();
    }
    public void Rotate() { _turns = (_turns + 1) % 4; InvalidateVisual(); }

    public override void Render(DrawingContext context)
    {
        var rect = new Rect(Bounds.Size);
        context.FillRectangle(Background, rect);
        if (_image is null) return;
        var center = rect.Center + _offset;
        var transform = Matrix.CreateScale(_mirror ? -Scale : Scale, Scale) * Matrix.CreateRotation(_turns * Math.PI / 2)
            * Matrix.CreateTranslation(center.X, center.Y);
        using (context.PushTransform(transform))
            context.DrawImage(_image, new Rect(-_image.Size.Width / 2, -_image.Size.Height / 2,
                _image.Size.Width, _image.Size.Height));
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        Zoom(Math.Pow(1.2, e.Delta.Y), e.GetPosition(this));
        e.Handled = true;
    }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        _drag = e.GetPosition(this);
        e.Pointer.Capture(this);
    }
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_drag is not { } old) return;
        var current = e.GetPosition(this);
        _offset += current - old;
        _drag = current;
        InvalidateVisual();
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e) => e.Pointer.Capture(null);
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) => _drag = null;
}
