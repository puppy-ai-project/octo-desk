using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OctoDesk.Core.Models;
using OctoDesk.Desktop.ViewModels;

namespace OctoDesk.App.Controls;

/// <summary>
/// 虚拟窗口最小化/还原单帧变换快照（纯数学结构，便于单元测试验证曲线与边界）。
/// </summary>
public readonly record struct WindowTransitionFrame(
    double TranslateX,
    double TranslateY,
    double ScaleX,
    double ScaleY,
    double Opacity);

/// <summary>
/// macOS 风格虚拟窗口最小化 / 还原过渡动画控制器。
/// 最小化时将窗口沿平滑缩放曲线收纳入对应 Dock 图标中心；还原时从该 Dock 图标平滑展开回原位。
/// 支持随时中断与反向切换、多服务器 Tab 切换安全清理，且不影响原有 ViewModel 业务状态。
/// </summary>
public sealed class VirtualWindowTransitionAnimator : IDisposable
{
    public const int MinimizeDurationMs = 260;
    public const int RestoreDurationMs = 280;
    public const double MinScaleX = 0.08;
    public const double MinScaleY = 0.10;

    private static readonly CubicEaseInOut MinimizeEasing = new();
    private static readonly CubicEaseOut RestoreEasing = new();

    private readonly ItemsControl _windowsHost;
    private readonly Visual _dockContainer;
    private readonly Dictionary<VirtualWindowViewModel, CancellationTokenSource> _activeAnimations = new();
    private readonly List<VirtualWindowViewModel> _subscribedWindows = new();
    private INotifyCollectionChanged? _subscribedCollection;

    public VirtualWindowTransitionAnimator(ItemsControl windowsHost, Visual dockContainer)
    {
        _windowsHost = windowsHost;
        _dockContainer = dockContainer;
    }

    /// <summary>
    /// 绑定当前活动工作区的窗口集合（切换服务器 Tab 时调用，自动取消旧工作区进行中的动画）。
    /// </summary>
    public void BindWindows(IEnumerable<VirtualWindowViewModel>? windows)
    {
        CancelAllAnimations();
        DetachCollection();

        if (windows is INotifyCollectionChanged observable)
        {
            _subscribedCollection = observable;
            _subscribedCollection.CollectionChanged += OnWindowsCollectionChanged;
        }

        if (windows is not null)
        {
            foreach (var w in windows)
            {
                SubscribeWindow(w);
            }
        }
    }

    /// <summary>
    /// 计算最小化或还原动画在进度 progress ∈ [0, 1] 时的 macOS 风格缩放/位移/透明度帧。
    /// </summary>
    public static WindowTransitionFrame ComputeFrame(
        double progress,
        bool isMinimizing,
        double deltaXToDock,
        double deltaYToDock)
    {
        var t = Math.Clamp(progress, 0.0, 1.0);
        if (isMinimizing)
        {
            var e = MinimizeEasing.Ease(t);
            // 水平略快收窄、垂直顺滑拉入 Dock，模拟 macOS 吸入质感
            var scaleX = 1.0 - (1.0 - MinScaleX) * Math.Pow(e, 0.88);
            var scaleY = 1.0 - (1.0 - MinScaleY) * Math.Pow(e, 1.08);
            var tx = deltaXToDock * e;
            var ty = deltaYToDock * e;
            // 前 62% 保持完全清晰，尾段自然淡入 Dock 图标
            var opacity = t <= 0.62 ? 1.0 : Math.Clamp(1.0 - (t - 0.62) / 0.38, 0.0, 1.0);
            return new WindowTransitionFrame(tx, ty, scaleX, scaleY, opacity);
        }
        else
        {
            var e = RestoreEasing.Ease(t);
            var inv = 1.0 - e;
            var scaleX = MinScaleX + (1.0 - MinScaleX) * Math.Pow(e, 0.92);
            var scaleY = MinScaleY + (1.0 - MinScaleY) * Math.Pow(e, 1.04);
            var tx = deltaXToDock * inv;
            var ty = deltaYToDock * inv;
            // 前 38% 迅速清晰浮现
            var opacity = t >= 0.38 ? 1.0 : Math.Clamp(t / 0.38, 0.0, 1.0);
            return new WindowTransitionFrame(tx, ty, scaleX, scaleY, opacity);
        }
    }

    /// <summary>
    /// 解析虚拟窗口对应的 Dock 图标 CommandParameter 标识。
    /// </summary>
    public static string? ResolveDockKey(VirtualWindowViewModel window)
    {
        return window.Kind switch
        {
            VirtualWindowKind.FileManager => "files",
            VirtualWindowKind.ServiceManager => "services",
            VirtualWindowKind.SystemMonitor => "monitor",
            VirtualWindowKind.EditTasks => "edit-tasks",
            VirtualWindowKind.ServerPreferences => "server-preferences",
            _ => null
        };
    }

    private void OnWindowsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (var item in e.OldItems.OfType<VirtualWindowViewModel>())
            {
                CancelAnimation(item);
                UnsubscribeWindow(item);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (var item in e.NewItems.OfType<VirtualWindowViewModel>())
            {
                SubscribeWindow(item);
            }
        }
    }

    private void SubscribeWindow(VirtualWindowViewModel window)
    {
        if (_subscribedWindows.Contains(window)) return;
        window.PropertyChanged += OnWindowPropertyChanged;
        _subscribedWindows.Add(window);
    }

    private void UnsubscribeWindow(VirtualWindowViewModel window)
    {
        if (!_subscribedWindows.Remove(window)) return;
        window.PropertyChanged -= OnWindowPropertyChanged;
    }

    private void OnWindowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not VirtualWindowViewModel window) return;

        if (string.Equals(e.PropertyName, nameof(VirtualWindowViewModel.IsOpen), StringComparison.Ordinal))
        {
            if (!window.IsOpen)
            {
                CancelAnimation(window);
                window.IsMinimizeAnimating = false;
                ResetVisualState(window);
            }
            return;
        }

        if (!string.Equals(e.PropertyName, nameof(VirtualWindowViewModel.IsMinimized), StringComparison.Ordinal))
        {
            return;
        }

        if (!window.IsOpen) return;

        if (window.IsMinimized)
        {
            StartTransition(window, isMinimizing: true);
        }
        else
        {
            StartTransition(window, isMinimizing: false);
        }
    }

    private void StartTransition(VirtualWindowViewModel window, bool isMinimizing)
    {
        CancelAnimation(window);

        if (isMinimizing)
        {
            // 同步保持渲染可见，防止本帧立刻闪隐
            window.IsMinimizeAnimating = true;
        }
        else
        {
            window.IsMinimizeAnimating = false;
        }

        var visual = ResolveWindowVisual(window);
        if (visual is null)
        {
            if (isMinimizing)
            {
                window.IsMinimizeAnimating = false;
            }
            return;
        }

        var (deltaX, deltaY) = ComputeDeltaToDockIcon(window);
        var cts = new CancellationTokenSource();
        _activeAnimations[window] = cts;
        var token = cts.Token;

        // 立即应用首帧变换（尤其是还原时，确保不会先在原位闪现一帧再跳回 Dock）
        ApplyFrame(visual, ComputeFrame(0.0, isMinimizing, deltaX, deltaY));

        _ = RunTransitionAsync(window, visual, isMinimizing, deltaX, deltaY, token);
    }

    private async Task RunTransitionAsync(
        VirtualWindowViewModel window,
        Control visual,
        bool isMinimizing,
        double deltaX,
        double deltaY,
        CancellationToken token)
    {
        var durationMs = isMinimizing ? MinimizeDurationMs : RestoreDurationMs;
        var sw = Stopwatch.StartNew();

        try
        {
            while (!token.IsCancellationRequested)
            {
                var progress = Math.Clamp(sw.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
                var frame = ComputeFrame(progress, isMinimizing, deltaX, deltaY);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    ApplyFrame(visual, frame);
                }, DispatcherPriority.Render);

                if (progress >= 1.0)
                {
                    break;
                }

                await Task.Delay(12, token);
            }

            if (!token.IsCancellationRequested)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested) return;
                    if (isMinimizing)
                    {
                        window.IsMinimizeAnimating = false;
                    }
                    ClearVisualTransform(visual);
                    RemoveAnimationEntry(window, token);
                }, DispatcherPriority.Render);
            }
        }
        catch (OperationCanceledException)
        {
            // 被反向操作或窗口关闭/切换工作区打断
        }
    }

    private (double DeltaX, double DeltaY) ComputeDeltaToDockIcon(VirtualWindowViewModel window)
    {
        var winCenterX = window.Left + Math.Max(1.0, window.Width) * 0.5;
        var winCenterY = window.Top + Math.Max(1.0, window.Height) * 0.5;

        var dockAnchor = ResolveDockAnchorInWindowsHost(window);
        return (dockAnchor.X - winCenterX, dockAnchor.Y - winCenterY);
    }

    private Point ResolveDockAnchorInWindowsHost(VirtualWindowViewModel window)
    {
        var dockKey = ResolveDockKey(window);
        if (!string.IsNullOrEmpty(dockKey))
        {
            var iconButton = _dockContainer
                .GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => b.Classes.Contains("dock-item")
                                     && string.Equals(b.CommandParameter as string, dockKey, StringComparison.OrdinalIgnoreCase));

            if (iconButton is not null)
            {
                var pt = iconButton.TranslatePoint(
                    new Point(iconButton.Bounds.Width * 0.5, iconButton.Bounds.Height * 0.5),
                    _windowsHost);
                if (pt.HasValue)
                {
                    return pt.Value;
                }
            }
        }

        // 兜底：无专属 Dock 图标的动态应用窗口，统一飞向 Dock 正中央
        var dockCenter = _dockContainer.TranslatePoint(
            new Point(_dockContainer.Bounds.Width * 0.5, _dockContainer.Bounds.Height * 0.5),
            _windowsHost);
        if (dockCenter.HasValue)
        {
            return dockCenter.Value;
        }

        return new Point(_windowsHost.Bounds.Width * 0.5, Math.Max(0, _windowsHost.Bounds.Height - 48));
    }

    private Control? ResolveWindowVisual(VirtualWindowViewModel window)
    {
        var container = _windowsHost.ContainerFromItem(window);
        if (container is ContentPresenter presenter && presenter.Child is Control child)
        {
            return child;
        }

        return container?.GetVisualChildren().OfType<Control>().FirstOrDefault();
    }

    private static void ApplyFrame(Control visual, WindowTransitionFrame frame)
    {
        var group = new TransformGroup();
        group.Children.Add(new ScaleTransform(frame.ScaleX, frame.ScaleY));
        group.Children.Add(new TranslateTransform(frame.TranslateX, frame.TranslateY));
        visual.RenderTransformOrigin = RelativePoint.Center;
        visual.RenderTransform = group;
        visual.Opacity = frame.Opacity;
    }

    private static void ClearVisualTransform(Control visual)
    {
        visual.RenderTransform = null;
        visual.Opacity = 1.0;
    }

    private void ResetVisualState(VirtualWindowViewModel window)
    {
        var visual = ResolveWindowVisual(window);
        if (visual is not null)
        {
            ClearVisualTransform(visual);
        }
    }

    private void CancelAnimation(VirtualWindowViewModel window)
    {
        if (!_activeAnimations.Remove(window, out var cts)) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    private void RemoveAnimationEntry(VirtualWindowViewModel window, CancellationToken token)
    {
        if (_activeAnimations.TryGetValue(window, out var cts) && cts.Token == token)
        {
            _activeAnimations.Remove(window);
            cts.Dispose();
        }
    }

    private void CancelAllAnimations()
    {
        foreach (var (window, cts) in _activeAnimations)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
            window.IsMinimizeAnimating = false;
            ResetVisualState(window);
        }
        _activeAnimations.Clear();
    }

    private void DetachCollection()
    {
        if (_subscribedCollection is not null)
        {
            _subscribedCollection.CollectionChanged -= OnWindowsCollectionChanged;
            _subscribedCollection = null;
        }

        foreach (var w in _subscribedWindows)
        {
            w.PropertyChanged -= OnWindowPropertyChanged;
        }
        _subscribedWindows.Clear();
    }

    public void Dispose()
    {
        CancelAllAnimations();
        DetachCollection();
    }
}
