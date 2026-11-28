using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;

namespace ImageViewer;

internal sealed class ImageViewport : Control
{
    private static readonly IBrush LightCanvasBg = new SolidColorBrush(Color.Parse("#E4E9F0"));
    private static readonly IBrush DarkCanvasBg = new SolidColorBrush(Color.Parse("#171B24"));
    private static readonly IBrush LightCheckerA = new SolidColorBrush(Color.Parse("#F8FAFC"));
    private static readonly IBrush LightCheckerB = new SolidColorBrush(Color.Parse("#E2E8F0"));
    private static readonly IBrush DarkCheckerA = new SolidColorBrush(Color.Parse("#2B313F"));
    private static readonly IBrush DarkCheckerB = new SolidColorBrush(Color.Parse("#1F2430"));

    private Bitmap? _image;
    private bool _fit = true;
    private bool _showCheckerboard = true;
    private double _scale = 1;
    private double _rotationDegrees;
    private bool _mirror;
    private bool _flipVertical;
    private int _originalWidth;
    private Vector _offset;

    // 拖动与惯性状态
    private Point? _drag;
    private Vector _velocity;
    private long _lastMoveTicks;
    private readonly DispatcherTimer _inertiaTimer;

    // 双指捏合缩放基准
    private double _pinchStartScale;
    private bool _isPinching;

    public ImageViewport()
    {
        ClipToBounds = true;
        Focusable = true;

        _inertiaTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnInertiaTick);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        AddHandler(Gestures.PinchEvent, OnPinch);
        AddHandler(Gestures.PinchEndedEvent, OnPinchEnded);
        AddHandler(Gestures.PointerTouchPadGestureMagnifyEvent, OnTouchPadMagnify);
    }

    public event Action? ViewStateChanged;

    public bool ShowCheckerboard => _showCheckerboard;
    public bool IsFitMode => _fit;
    public int CurrentZoomPercent => (int)Math.Round(Math.Max(Scale, 0.01) * 100);
    public double RotationDegrees => _rotationDegrees;

    public void Replace(Bitmap? image, SkiaSharp.SKEncodedOrigin origin = SkiaSharp.SKEncodedOrigin.TopLeft, int originalWidth = 0)
    {
        StopInertia();
        var previous = _image;
        _image = image;
        _originalWidth = originalWidth;
        int turns;
        (turns, _mirror) = origin switch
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
        _rotationDegrees = NormalizeDegrees(turns * 90.0);
        _flipVertical = false;
        Fit();
        previous?.Dispose();
    }

    private double Scale
    {
        get
        {
            if (!_fit || _image is null || Bounds.Width <= 1 || Bounds.Height <= 1)
            {
                return _scale;
            }

            const double pad = 28;
            var availW = Math.Max(1, Bounds.Width - pad * 2);
            var availH = Math.Max(1, Bounds.Height - pad * 2);
            var rad = _rotationDegrees * Math.PI / 180.0;
            var cos = Math.Abs(Math.Cos(rad));
            var sin = Math.Abs(Math.Sin(rad));
            var rotW = _image.Size.Width * cos + _image.Size.Height * sin;
            var rotH = _image.Size.Width * sin + _image.Size.Height * cos;
            return Math.Min(Math.Min(availW / Math.Max(1, rotW), availH / Math.Max(1, rotH)), 1.0);
        }
    }

    public void Zoom(double factor, Point? anchor = null)
    {
        StopInertia();
        var old = Scale;
        if (old <= 0 || _image is null) return;
        _scale = Math.Clamp(old * factor, 0.05, 16);
        var center = new Rect(Bounds.Size).Center;
        var point = (anchor ?? center) - center;
        _offset = point - (point - _offset) * (_scale / old);
        _fit = false;
        InvalidateVisual();
        ViewStateChanged?.Invoke();
    }

    public void Fit()
    {
        StopInertia();
        _fit = true;
        _offset = default;
        InvalidateVisual();
        ViewStateChanged?.Invoke();
    }

    public void ActualSize()
    {
        if (_image is null) return;
        StopInertia();
        _fit = false;
        _scale = (_originalWidth > 0 ? _originalWidth / (double)_image.PixelSize.Width : 1.0)
                 / (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0);
        _offset = default;
        InvalidateVisual();
        ViewStateChanged?.Invoke();
    }

    public void Rotate() => SetRotationDegrees(NormalizeDegrees(_rotationDegrees + 90));

    public void RotateLeft() => SetRotationDegrees(NormalizeDegrees(_rotationDegrees - 90));

    public void SetRotationDegrees(double degrees)
    {
        var normalized = NormalizeDegrees(degrees);
        if (Math.Abs(normalized - _rotationDegrees) < 0.01) return;
        if (_fit && _image is not null)
        {
            _scale = Scale;
            _fit = false;
        }

        _rotationDegrees = normalized;
        InvalidateVisual();
        ViewStateChanged?.Invoke();
    }

    public void ToggleFlipHorizontal()
    {
        _mirror = !_mirror;
        InvalidateVisual();
        ViewStateChanged?.Invoke();
    }

    public void ToggleFlipVertical()
    {
        _flipVertical = !_flipVertical;
        InvalidateVisual();
        ViewStateChanged?.Invoke();
    }

    public void ToggleCheckerboard()
    {
        _showCheckerboard = !_showCheckerboard;
        InvalidateVisual();
        ViewStateChanged?.Invoke();
    }

    private static double NormalizeDegrees(double deg)
    {
        var d = deg % 360.0;
        if (d > 180.0) d -= 360.0;
        if (d <= -180.0) d += 360.0;
        return d;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty && _fit)
        {
            InvalidateVisual();
            ViewStateChanged?.Invoke();
        }
    }

    private bool IsDarkTheme => ActualThemeVariant == ThemeVariant.Dark;

    public override void Render(DrawingContext context)
    {
        var rect = new Rect(Bounds.Size);
        var bg = this.TryFindResource("DesktopBrush", ActualThemeVariant, out var res) && res is IBrush brush
            ? brush
            : (IsDarkTheme ? DarkCanvasBg : LightCanvasBg);
        context.FillRectangle(bg, rect);
        if (_image is null) return;

        var scale = Math.Max(Scale, 0.001);
        var center = rect.Center + _offset;
        var transform = Matrix.CreateScale(_mirror ? -scale : scale, _flipVertical ? -scale : scale)
                        * Matrix.CreateRotation(_rotationDegrees * Math.PI / 180.0)
                        * Matrix.CreateTranslation(center.X, center.Y);

        var destRect = new Rect(-_image.Size.Width / 2, -_image.Size.Height / 2, _image.Size.Width, _image.Size.Height);
        using (context.PushTransform(transform))
        {
            if (_showCheckerboard)
            {
                DrawCheckerboard(context, destRect, Math.Max(8, 14 / scale), IsDarkTheme);
            }

            context.DrawImage(_image, destRect);
        }
    }

    private static void DrawCheckerboard(DrawingContext context, Rect rect, double tileSize, bool isDark)
    {
        context.FillRectangle(isDark ? DarkCheckerB : LightCheckerB, rect);
        var lightBrush = isDark ? DarkCheckerA : LightCheckerA;
        var step = Math.Clamp(tileSize, 4, 256);
        var cols = (int)Math.Ceiling(rect.Width / step);
        var rows = (int)Math.Ceiling(rect.Height / step);
        if (cols * rows > 4000) return;

        for (var r = 0; r < rows; r++)
        {
            for (var c = r % 2; c < cols; c += 2)
            {
                var x = rect.X + c * step;
                var y = rect.Y + r * step;
                context.FillRectangle(
                    lightBrush,
                    new Rect(x, y, Math.Min(step, rect.Right - x), Math.Min(step, rect.Bottom - y)));
            }
        }
    }

    // 1. 双指捏合缩放（macOS 触控板 / 触摸屏）
    private void OnPinch(object? sender, PinchEventArgs e)
    {
        if (_image is null) return;
        StopInertia();

        if (!_isPinching)
        {
            _isPinching = true;
            _pinchStartScale = Scale;
        }

        var old = Scale;
        if (old <= 0) return;

        var targetScale = Math.Clamp(_pinchStartScale * e.Scale, 0.05, 16);
        var factor = targetScale / old;
        if (Math.Abs(factor - 1.0) > 0.0005)
        {
            var anchor = new Point(e.ScaleOrigin.X * Bounds.Width, e.ScaleOrigin.Y * Bounds.Height);
            Zoom(factor, anchor);
        }

        e.Handled = true;
    }

    private void OnPinchEnded(object? sender, PinchEndedEventArgs e)
    {
        _isPinching = false;
        e.Handled = true;
    }

    // macOS 触控板原生双指捏合缩放手势（NSEventTypeMagnify -> PointerTouchPadGestureMagnifyEvent）
    private void OnTouchPadMagnify(object? sender, PointerDeltaEventArgs e)
    {
        if (_image is null) return;
        StopInertia();
        var delta = Math.Abs(e.Delta.X) > 0.0001 ? e.Delta.X : e.Delta.Y;
        var factor = Math.Clamp(1.0 + delta, 0.5, 2.0);
        if (Math.Abs(factor - 1.0) > 0.0005)
        {
            Zoom(factor, e.GetPosition(this));
        }

        e.Handled = true;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (_image is null) return;

        // macOS 触控板双指捏合在某些系统版本也可能走 Ctrl+Wheel，统一平滑缩放
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta) ||
            Math.Abs(e.Delta.X) < 0.01)
        {
            Zoom(Math.Pow(1.18, e.Delta.Y), e.GetPosition(this));
        }
        else
        {
            // 触控板双指平移 + 惯性动量
            if (_fit)
            {
                _scale = Scale;
                _fit = false;
            }

            var pan = new Vector(e.Delta.X * 26, e.Delta.Y * 26);
            _offset += pan;
            _velocity = pan * 0.45;
            if (!_inertiaTimer.IsEnabled) _inertiaTimer.Start();
            InvalidateVisual();
        }

        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        StopInertia();

        if (e.ClickCount == 2)
        {
            if (_fit) ActualSize();
            else Fit();
            e.Handled = true;
            return;
        }

        _drag = e.GetPosition(this);
        _velocity = default;
        _lastMoveTicks = Stopwatch.GetTimestamp();
        Cursor = new Cursor(StandardCursorType.Hand);
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_drag is not { } old) return;
        var current = e.GetPosition(this);
        var delta = current - old;
        if (_fit && Math.Abs(delta.X) < 3 && Math.Abs(delta.Y) < 3) return;

        if (_fit)
        {
            _scale = Scale;
            _fit = false;
        }

        var now = Stopwatch.GetTimestamp();
        var elapsedMs = Math.Max(1.0, (now - _lastMoveTicks) * 1000.0 / Stopwatch.Frequency);
        _lastMoveTicks = now;

        // 归一化到每帧（16ms）的平滑速度，用于释放后惯性滑行
        var frameVelocity = delta * (16.0 / elapsedMs);
        _velocity = _velocity * 0.35 + frameVelocity * 0.65;

        _offset += delta;
        _drag = current;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_drag is not null)
        {
            _drag = null;
            Cursor = Cursor.Default;
            e.Pointer.Capture(null);

            var sinceLastMoveMs = (Stopwatch.GetTimestamp() - _lastMoveTicks) * 1000.0 / Stopwatch.Frequency;
            if (sinceLastMoveMs < 90 && _velocity.Length > 1.2)
            {
                _inertiaTimer.Start();
            }
            else
            {
                _velocity = default;
            }
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _drag = null;
        Cursor = Cursor.Default;
    }

    private void OnInertiaTick(object? sender, EventArgs e)
    {
        if (_drag is not null || _image is null || _velocity.Length < 0.35)
        {
            StopInertia();
            return;
        }

        _offset += _velocity;
        _velocity *= 0.90;
        InvalidateVisual();
    }

    private void StopInertia()
    {
        _inertiaTimer.Stop();
        _velocity = default;
    }
}
