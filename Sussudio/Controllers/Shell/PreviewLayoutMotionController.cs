using System;
using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace Sussudio.Controllers;

internal sealed class PreviewLayoutMotionControllerContext
{
    public required DispatcherQueue DispatcherQueue { get; init; }
    public required FrameworkElement RootElement { get; init; }
    public required FrameworkElement PreviewSurfaceHost { get; init; }
    public required FrameworkElement PreviewContentGrid { get; init; }
    public required FrameworkElement VideoShadowHost { get; init; }
    public required FrameworkElement NoDevicePlaceholder { get; init; }
    public required Func<int?> GetSourceWidth { get; init; }
    public required Func<int?> GetSourceHeight { get; init; }
    public required Func<bool> IsVideoVisible { get; init; }
    public required Action<bool> SetRendererLayoutTransitionActive { get; init; }
}

/// <summary>
/// Drives silky GPU-composited FLIP transitions whenever shell panels (Settings shelf,
/// Flashback timeline, Stats dock) open or close. Layout mutates once to its final slot
/// while the compositor smoothly glides and scales the video surface, shadow, and empty-state
/// placeholder at native display refresh rate without per-frame SwapChainPanel resizing.
/// </summary>
internal sealed class PreviewLayoutMotionController : IDisposable
{
    internal static readonly Vector2 EaseOutExpoP1 = new(0.16f, 1.0f);
    internal static readonly Vector2 EaseOutExpoP2 = new(0.30f, 1.0f);
    internal static readonly TimeSpan DefaultDuration = TimeSpan.FromMilliseconds(320);

    private readonly PreviewLayoutMotionControllerContext _context;
    private readonly UISettings _uiSettings = new();
    private Visual? _surfaceVisual;
    private Visual? _shadowVisual;
    private Visual? _placeholderVisual;
    private Compositor? _compositor;
    private CompositionPropertySet? _progressProps;
    private CompositionScopedBatch? _activeBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completedHandler;
    private DispatcherQueueTimer? _failsafeTimer;
    private long _revision;
    private bool _animating;
    private bool _rendererTransitionClaimed;
    private long _animStartTick;
    private double _animDurationMs;
    private PreviewLayoutRect _animFromRect;
    private PreviewLayoutRect _animToRect;
    private bool _disposed;

    public PreviewLayoutMotionController(PreviewLayoutMotionControllerContext context)
    {
        _context = context;
    }

    public bool IsAnimating => _animating;

    public bool AnimationsEnabled => _uiSettings.AnimationsEnabled;

    /// <summary>
    /// Captures the preview's current on-screen rectangle (accounting for any in-flight
    /// FLIP animation), executes <paramref name="commitLayout"/> once, measures the settled
    /// layout, and smoothly FLIP-animates from old rect to new rect on the GPU compositor.
    /// </summary>
    public void AnimateAroundLayoutChange(Action commitLayout, TimeSpan? duration = null)
    {
        if (_disposed)
        {
            commitLayout();
            return;
        }

        if (!_uiSettings.AnimationsEnabled || !_context.RootElement.IsLoaded)
        {
            CancelActiveTransition();
            commitLayout();
            return;
        }

        var preRect = CaptureCurrentVisualRect();
        var prePlaceholderCenter = CaptureCurrentPlaceholderCenter();

        // Commit the single final layout change so SwapChainPanel resizes at most once.
        commitLayout();
        _context.RootElement.UpdateLayout();

        var postRect = MeasureLayoutFittedRect();
        var postPlaceholderCenter = MeasurePlaceholderCenter();
        if (!preRect.IsValid || !postRect.IsValid)
        {
            CancelActiveTransition();
            return;
        }

        var videoActive = _context.IsVideoVisible();
        var flip = videoActive
            ? PreviewLayoutFlipMath.ComputeInvert(preRect, postRect, uniformScale: true)
            : ComputePlaceholderTranslationOnly(prePlaceholderCenter, postPlaceholderCenter);

        if (!flip.HasMotion)
        {
            CancelActiveTransition();
            return;
        }

        EnsureVisuals();
        StartFlipAnimation(flip, preRect, postRect, videoActive, duration ?? DefaultDuration);
    }

    public void CancelActiveTransition()
    {
        _revision++;
        StopBatchAndAnimations();
        ResetVisualTransforms();
        ReleaseRendererTransitionGate();
        _animating = false;
    }

    private void StartFlipAnimation(
        PreviewFlipTransform flip,
        PreviewLayoutRect fromRect,
        PreviewLayoutRect toRect,
        bool animateVideoAndShadow,
        TimeSpan duration)
    {
        var revision = ++_revision;
        StopBatchAndAnimations();
        ResetVisualTransforms();

        _animFromRect = fromRect;
        _animToRect = toRect;
        _animStartTick = Stopwatch.GetTimestamp();
        _animDurationMs = Math.Max(1.0, duration.TotalMilliseconds);
        _animating = true;
        ClaimRendererTransitionGate();

        var compositor = _compositor!;
        _progressProps ??= compositor.CreatePropertySet();
        _progressProps.InsertScalar("Progress", 0f);

        using var easing = compositor.CreateCubicBezierEasingFunction(EaseOutExpoP1, EaseOutExpoP2);
        using var progressAnim = compositor.CreateScalarKeyFrameAnimation();
        progressAnim.InsertKeyFrame(0f, 0f);
        progressAnim.InsertKeyFrame(1f, 1f, easing);
        progressAnim.Duration = duration;

        if (animateVideoAndShadow)
        {
            StartSurfaceFlip(_surfaceVisual!, _context.PreviewSurfaceHost, flip, _progressProps, compositor);
            StartShadowFlip(_shadowVisual!, _context.VideoShadowHost, toRect, flip, _progressProps, compositor);
        }
        else if (_placeholderVisual != null)
        {
            StartTranslationOnlyFlip(_placeholderVisual, flip, _progressProps, compositor);
        }

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _activeBatch = batch;
        _completedHandler = (_, _) => _context.DispatcherQueue.TryEnqueue(() => CompleteFlipIfCurrent(revision));
        batch.Completed += _completedHandler;
        _progressProps.StartAnimation("Progress", progressAnim);
        batch.End();

        ArmFailsafeTimer(revision, duration);
    }

    private void CompleteFlipIfCurrent(long revision)
    {
        if (_disposed || revision != _revision)
        {
            return;
        }

        StopBatchAndAnimations();
        ResetVisualTransforms();
        ReleaseRendererTransitionGate();
        _animating = false;
    }

    private void ArmFailsafeTimer(long revision, TimeSpan duration)
    {
        _failsafeTimer?.Stop();
        _failsafeTimer = _context.DispatcherQueue.CreateTimer();
        _failsafeTimer.Interval = duration + TimeSpan.FromMilliseconds(140);
        _failsafeTimer.IsRepeating = false;
        _failsafeTimer.Tick += (_, _) => CompleteFlipIfCurrent(revision);
        _failsafeTimer.Start();
    }

    private static void StartSurfaceFlip(
        Visual visual,
        FrameworkElement element,
        PreviewFlipTransform flip,
        CompositionPropertySet props,
        Compositor compositor)
    {
        visual.CenterPoint = new Vector3((float)(element.ActualWidth * 0.5), (float)(element.ActualHeight * 0.5), 0f);

        using var scaleExpr = compositor.CreateExpressionAnimation(
            "Vector3(s.X + (1.0f - s.X) * p.Progress, s.Y + (1.0f - s.Y) * p.Progress, 1.0f)");
        scaleExpr.SetVector3Parameter("s", new Vector3(flip.StartScaleX, flip.StartScaleY, 1f));
        scaleExpr.SetReferenceParameter("p", props);

        using var translateExpr = compositor.CreateExpressionAnimation(
            "Vector3(t.X * (1.0f - p.Progress), t.Y * (1.0f - p.Progress), 0.0f)");
        translateExpr.SetVector3Parameter("t", new Vector3(flip.StartTranslationX, flip.StartTranslationY, 0f));
        translateExpr.SetReferenceParameter("p", props);

        visual.StartAnimation("Scale", scaleExpr);
        visual.StartAnimation("Translation", translateExpr);
    }

    private void StartShadowFlip(
        Visual shadowVisual,
        FrameworkElement shadowHost,
        PreviewLayoutRect postFittedRootRect,
        PreviewFlipTransform flip,
        CompositionPropertySet props,
        Compositor compositor)
    {
        var hostOrigin = TransformToRootOrigin(shadowHost);
        var centerX = (float)(postFittedRootRect.CenterX - hostOrigin.X);
        var centerY = (float)(postFittedRootRect.CenterY - hostOrigin.Y);
        shadowVisual.CenterPoint = new Vector3(centerX, centerY, 0f);

        using var scaleExpr = compositor.CreateExpressionAnimation(
            "Vector3(s.X + (1.0f - s.X) * p.Progress, s.Y + (1.0f - s.Y) * p.Progress, 1.0f)");
        scaleExpr.SetVector3Parameter("s", new Vector3(flip.StartScaleX, flip.StartScaleY, 1f));
        scaleExpr.SetReferenceParameter("p", props);

        using var translateExpr = compositor.CreateExpressionAnimation(
            "Vector3(t.X * (1.0f - p.Progress), t.Y * (1.0f - p.Progress), 0.0f)");
        translateExpr.SetVector3Parameter("t", new Vector3(flip.StartTranslationX, flip.StartTranslationY, 0f));
        translateExpr.SetReferenceParameter("p", props);

        shadowVisual.StartAnimation("Scale", scaleExpr);
        shadowVisual.StartAnimation("Translation", translateExpr);
    }

    private static void StartTranslationOnlyFlip(
        Visual visual,
        PreviewFlipTransform flip,
        CompositionPropertySet props,
        Compositor compositor)
    {
        using var translateExpr = compositor.CreateExpressionAnimation(
            "Vector3(t.X * (1.0f - p.Progress), t.Y * (1.0f - p.Progress), 0.0f)");
        translateExpr.SetVector3Parameter("t", new Vector3(flip.StartTranslationX, flip.StartTranslationY, 0f));
        translateExpr.SetReferenceParameter("p", props);
        visual.StartAnimation("Translation", translateExpr);
    }

    private PreviewLayoutRect CaptureCurrentVisualRect()
    {
        if (_animating && _animFromRect.IsValid && _animToRect.IsValid)
        {
            var elapsedMs = (Stopwatch.GetTimestamp() - _animStartTick) * 1000.0 / Stopwatch.Frequency;
            var t = Math.Clamp(elapsedMs / _animDurationMs, 0.0, 1.0);
            var eased = PreviewLayoutFlipMath.EvaluateCubicBezier(t, EaseOutExpoP1, EaseOutExpoP2);
            return PreviewLayoutFlipMath.InterpolateRect(_animFromRect, _animToRect, eased);
        }

        return MeasureLayoutFittedRect();
    }

    private Point CaptureCurrentPlaceholderCenter()
    {
        if (_animating && _animFromRect.IsValid && _animToRect.IsValid)
        {
            var rect = CaptureCurrentVisualRect();
            return new Point(rect.CenterX, rect.CenterY);
        }

        return MeasurePlaceholderCenter();
    }

    private PreviewLayoutRect MeasureLayoutFittedRect()
    {
        var grid = _context.PreviewContentGrid;
        var w = grid.ActualWidth;
        var h = grid.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            return default;
        }

        var origin = TransformToRootOrigin(grid);
        var container = new PreviewLayoutRect(origin.X + (w * 0.5), origin.Y + (h * 0.5), w, h);
        return PreviewLayoutFlipMath.ComputeFittedRect(container, _context.GetSourceWidth(), _context.GetSourceHeight());
    }

    private Point MeasurePlaceholderCenter()
    {
        var grid = _context.PreviewContentGrid;
        var origin = TransformToRootOrigin(grid);
        return new Point(origin.X + (grid.ActualWidth * 0.5), origin.Y + (grid.ActualHeight * 0.5));
    }

    private static PreviewFlipTransform ComputePlaceholderTranslationOnly(Point preCenter, Point postCenter)
    {
        var dx = preCenter.X - postCenter.X;
        var dy = preCenter.Y - postCenter.Y;
        var hasMotion = Math.Abs(dx) >= 0.5 || Math.Abs(dy) >= 0.5;
        return new PreviewFlipTransform(1f, 1f, (float)dx, (float)dy, hasMotion);
    }

    private Point TransformToRootOrigin(UIElement element)
    {
        try
        {
            return element.TransformToVisual(_context.RootElement).TransformPoint(new Point(0, 0));
        }
        catch
        {
            return new Point(0, 0);
        }
    }

    private void EnsureVisuals()
    {
        if (_compositor != null)
        {
            return;
        }

        ElementCompositionPreview.SetIsTranslationEnabled(_context.PreviewSurfaceHost, true);
        ElementCompositionPreview.SetIsTranslationEnabled(_context.VideoShadowHost, true);
        ElementCompositionPreview.SetIsTranslationEnabled(_context.NoDevicePlaceholder, true);

        _surfaceVisual = ElementCompositionPreview.GetElementVisual(_context.PreviewSurfaceHost);
        _shadowVisual = ElementCompositionPreview.GetElementVisual(_context.VideoShadowHost);
        _placeholderVisual = ElementCompositionPreview.GetElementVisual(_context.NoDevicePlaceholder);
        _compositor = _surfaceVisual.Compositor;
    }

    private void StopBatchAndAnimations()
    {
        _failsafeTimer?.Stop();
        _failsafeTimer = null;
        if (_activeBatch != null)
        {
            if (_completedHandler != null)
            {
                _activeBatch.Completed -= _completedHandler;
            }

            _activeBatch.Dispose();
            _activeBatch = null;
            _completedHandler = null;
        }

        _progressProps?.StopAnimation("Progress");
        _surfaceVisual?.StopAnimation("Scale");
        _surfaceVisual?.StopAnimation("Translation");
        _shadowVisual?.StopAnimation("Scale");
        _shadowVisual?.StopAnimation("Translation");
        _placeholderVisual?.StopAnimation("Translation");
    }

    private void ResetVisualTransforms()
    {
        if (_surfaceVisual != null)
        {
            _surfaceVisual.Scale = Vector3.One;
            _surfaceVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            _surfaceVisual.CenterPoint = Vector3.Zero;
        }

        if (_shadowVisual != null)
        {
            _shadowVisual.Scale = Vector3.One;
            _shadowVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            _shadowVisual.CenterPoint = Vector3.Zero;
        }

        if (_placeholderVisual != null)
        {
            _placeholderVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
    }

    private void ClaimRendererTransitionGate()
    {
        if (_rendererTransitionClaimed)
        {
            return;
        }

        _rendererTransitionClaimed = true;
        _context.SetRendererLayoutTransitionActive(true);
    }

    private void ReleaseRendererTransitionGate()
    {
        if (!_rendererTransitionClaimed)
        {
            return;
        }

        _rendererTransitionClaimed = false;
        _context.SetRendererLayoutTransitionActive(false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelActiveTransition();
        _progressProps?.Dispose();
        _progressProps = null;
        _surfaceVisual = null;
        _shadowVisual = null;
        _placeholderVisual = null;
        _compositor = null;
    }
}
