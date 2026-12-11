using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Sussudio.Models;
using Sussudio.Services.Capture;
using Sussudio.Services.Preview;
using Sussudio.ViewModels;

namespace Sussudio.Controllers;

internal sealed record PreviewRendererStartupPlan(
    bool UseD3DRenderer,
    int RendererWidth,
    int RendererHeight,
    double RendererFps,
    bool IsHdr,
    double PreviewMinPresentationIntervalMs);

internal static class PreviewRendererStartupPlanBuilder
{
    private const int DefaultWidth = 1920;
    private const int DefaultHeight = 1080;
    private const double DefaultFps = 60.0;

    public static double ResolveExpectedIntervalMs(MediaFormat? selectedFormat)
    {
        var sourceFps = selectedFormat?.FrameRateExact ?? 0;
        if (sourceFps <= 0)
        {
            sourceFps = DefaultFps;
        }

        return ResolveFrameIntervalMs(sourceFps);
    }

    public static PreviewRendererStartupPlan Build(
        bool useD3DRenderer,
        MediaFormat? selectedFormat,
        CaptureSettings? settings,
        VideoSourceProbeResult? sourceProbe)
    {
        if (!useD3DRenderer)
        {
            return new PreviewRendererStartupPlan(
                UseD3DRenderer: false,
                RendererWidth: DefaultWidth,
                RendererHeight: DefaultHeight,
                RendererFps: DefaultFps,
                IsHdr: false,
                PreviewMinPresentationIntervalMs: ResolveExpectedIntervalMs(selectedFormat));
        }

        var isHdr = settings != null && HdrOutputPolicy.IsEnabled(settings);
        var settingsWidth = (int)(settings?.Width ?? DefaultWidth);
        var settingsHeight = (int)(settings?.Height ?? DefaultHeight);
        var settingsFps = settings?.FrameRate ?? DefaultFps;

        var negotiatedWidth = sourceProbe?.SessionActive == true ? sourceProbe.CurrentWidth : 0;
        var negotiatedHeight = sourceProbe?.SessionActive == true ? sourceProbe.CurrentHeight : 0;
        var negotiatedFps = sourceProbe?.SessionActive == true ? sourceProbe.CurrentFrameRate : 0.0;

        var rendererWidth = negotiatedWidth > 0 ? negotiatedWidth : settingsWidth;
        var rendererHeight = negotiatedHeight > 0 ? negotiatedHeight : settingsHeight;
        var rendererFps = negotiatedFps > 0 ? negotiatedFps : settingsFps;

        return new PreviewRendererStartupPlan(
            UseD3DRenderer: true,
            RendererWidth: rendererWidth,
            RendererHeight: rendererHeight,
            RendererFps: rendererFps,
            IsHdr: isHdr,
            PreviewMinPresentationIntervalMs: ResolveFrameIntervalMs(rendererFps));
    }

    private static double ResolveFrameIntervalMs(double fps)
        => Math.Max(1.0, 1000.0 / fps);
}

internal sealed class PreviewRendererHostControllerContext
{
    public required MainViewModel ViewModel { get; init; }
    public required DispatcherQueue DispatcherQueue { get; init; }
    public required Func<SwapChainPanel> GetPreviewSwapChainPanel { get; init; }
    public required Action<SwapChainPanel> SetPreviewSwapChainPanel { get; init; }
    public required Grid PreviewContentGrid { get; init; }
    public required Image PreviewImage { get; init; }
    public required SizeChangedEventHandler PreviewContentGridSizeChangedHandler { get; init; }
    public required SizeChangedEventHandler PreviewSwapChainPanelSizeChangedHandler { get; init; }
    public required Func<bool> IsPreviewReinitAnimating { get; init; }
    public required Action ClearPreviewReinitAnimatingForShutdown { get; init; }
    public required Func<string> GetPreviewStartupAttemptLabel { get; init; }
    public required Func<bool> IsPreviewFirstVisualConfirmed { get; init; }
    public required Action<string> ConfirmPreviewFirstVisual { get; init; }
    public required Action<string> MarkStartupFailed { get; init; }
    public required Action StopPreviewStartupWatchdog { get; init; }
    public required Action RevealPreviewUnavailablePlaceholder { get; init; }
    public required Action<string> SchedulePreviewStartupFailureStop { get; init; }
    public required Action ClearVideoFrameShadow { get; init; }
    public required Action SetupVideoFrameShadow { get; init; }
    public required Action<Visibility> SetGpuPreviewVisibility { get; init; }
    public required Action ResetPreviewSignalState { get; init; }
    public required Action ResetPreviewResizeTelemetry { get; init; }
    public required Action StopPreviewFadeInTimer { get; init; }
    public required Action ResetPreviewContentTransform { get; init; }
    public required Action UpdateVideoContentOverlays { get; init; }
    public required Action MarkPreviewRendererAttached { get; init; }
    public required Action<PreviewStartupStrategy, PreviewStartupSignalFlags> ConfigurePreviewStartupSignals { get; init; }
    public required Action<string> Log { get; init; }
}

internal sealed class PreviewRendererHostController
{
    private readonly PreviewRendererHostControllerContext _context;
    private SoftwareBitmapSource? _previewSource;
    private D3D11PreviewRenderer? _d3d11Renderer;
    private long _previewFramesArrived;
    private long _previewFramesDisplayed;
    private long _previewFramesDropped;
    private long _previewLastPresentedTick;
    private double _previewMinPresentationIntervalMs;
    private long _lastRendererStopTick;
    private long _rendererReinitUnsafeWindows;
    // The panel an abandoned renderer's swap chain is still bound to; the next start replaces it.
    private SwapChainPanel? _panelHeldByAbandonedRenderer;
    private int _abandonedRendererCount;

    public PreviewRendererHostController(PreviewRendererHostControllerContext context)
    {
        _context = context;
        _previewMinPresentationIntervalMs = PreviewRendererStartupPlanBuilder.ResolveExpectedIntervalMs(
            _context.ViewModel.SelectedFormat);
    }

    public D3D11PreviewRenderer? Renderer => _d3d11Renderer;

    public bool HasD3D11Renderer => _d3d11Renderer != null;

    public bool IsCpuPreviewSourceAttached => _previewSource != null;

    public long FramesArrived => Interlocked.Read(ref _previewFramesArrived);

    public long FramesDisplayed => Interlocked.Read(ref _previewFramesDisplayed);

    public long FramesDropped => Interlocked.Read(ref _previewFramesDropped);

    public long LastPresentedTick => Interlocked.Read(ref _previewLastPresentedTick);

    public double PreviewMinPresentationIntervalMs => _previewMinPresentationIntervalMs;

    public long RendererReinitUnsafeWindows => Interlocked.Read(ref _rendererReinitUnsafeWindows);

    public int? PendingFrameCount => _d3d11Renderer?.PendingFrameCount;

    public void OnPanelSizeChanged(double width, double height, double scale)
        => _d3d11Renderer?.OnPanelSizeChanged(width, height, scale);

    public void SetLayoutTransitionActive(bool active)
        => _d3d11Renderer?.SetLayoutTransitionActive(active);

    public void SetHdrPassthroughEnabled(bool enabled)
        => _d3d11Renderer?.SetHdrPassthroughEnabled(enabled);

    public void StopForShutdown()
    {
        _context.ClearPreviewReinitAnimatingForShutdown();
        _context.StopPreviewFadeInTimer();
        _context.ResetPreviewContentTransform();
        CleanupPreviewResources();
    }

    public Task StartAsync()
    {
        // Observability: detect the unsafe window where a new renderer could be allocated
        // while the prior instance still has an active swap chain (see reasoning_d3d11_preview.md).
        RecordPreviewRendererReinitUnsafeWindow(_d3d11Renderer, _context.IsPreviewReinitAnimating());

        Interlocked.Exchange(ref _previewFramesArrived, 0);
        Interlocked.Exchange(ref _previewFramesDisplayed, 0);
        Interlocked.Exchange(ref _previewFramesDropped, 0);
        _context.ResetPreviewResizeTelemetry();
        Interlocked.Exchange(ref _previewLastPresentedTick, 0);
        var startupPlan = BuildPreviewRendererStartupPlan();
        _previewMinPresentationIntervalMs = startupPlan.PreviewMinPresentationIntervalMs;

        if (startupPlan.UseD3DRenderer)
        {
            StartD3DRenderer(startupPlan);
        }
        else
        {
            StartCpuRenderer();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        CleanupPreviewResources();
        Interlocked.Exchange(ref _previewLastPresentedTick, 0);
        _previewMinPresentationIntervalMs = 1000.0 / 60.0;
        MarkPreviewRendererStopped();
        _context.Log("Preview renderer stopped.");
        return Task.CompletedTask;
    }

    public Task StopRendererForReinitTeardownAsync()
    {
        if (_d3d11Renderer != null)
        {
            _context.Log("PREVIEW_REINIT_RENDERER_STOP: stopping render thread before pipeline teardown");
            DisposeD3D11PreviewRendererForReinit();
        }

        return Task.CompletedTask;
    }

    public void DisposeD3D11PreviewRendererForReinit()
    {
        var renderer = _d3d11Renderer;
        if (renderer == null)
        {
            return;
        }

        // Capture pipeline teardown runs this before every teardown, not only reinit. Declining here left capture
        // cleanup half done, so the next start failed on it, and the renderer still could not stop afterwards.
        // An abandoned renderer keeps its duplicate shared-device reference along with everything else it holds.
        if (!TryStopOrAbandonRenderer(renderer))
        {
            _context.ViewModel.SetPreviewFrameSink(null);
            return;
        }

        renderer.FirstFrameRendered -= OnD3DRendererFirstFrameRendered;
        renderer.RenderThreadFailed -= OnD3DRendererRenderThreadFailed;
        renderer.SetThumbnailCaptureCallbacks(null, null);
        _context.GetPreviewSwapChainPanel().SizeChanged -= _context.PreviewSwapChainPanelSizeChangedHandler;
        _context.ViewModel.SetPreviewFrameSink(null);
        // Safe because CaptureService keeps its SharedD3DDeviceManager alive across reinits:
        // Dispose() decrements the duplicate COM reference and releases _frameReadyEvent
        // without destroying the native ID3D11Device during mode teardown.
        renderer.Dispose();
        _d3d11Renderer = null;
    }

    private PreviewRendererStartupPlan BuildPreviewRendererStartupPlan()
        => PreviewRendererStartupPlanBuilder.Build(
            _context.ViewModel.IsPreviewing,
            _context.ViewModel.SelectedFormat,
            _context.ViewModel.IsPreviewing ? _context.ViewModel.BuildCaptureSettings() : null,
            _context.ViewModel.IsPreviewing ? _context.ViewModel.ProbeVideoSource() : null);

    private void StartCpuRenderer()
    {
        // Fallback CPU preview path: SoftwareBitmapSource -> Image (unchanged)
        _context.SetupVideoFrameShadow();
        _context.PreviewContentGrid.SizeChanged -= _context.PreviewContentGridSizeChangedHandler;
        _context.PreviewContentGrid.SizeChanged += _context.PreviewContentGridSizeChangedHandler;
        _context.ViewModel.SetPreviewFrameSink(null);
        _context.ConfigurePreviewStartupSignals(PreviewStartupStrategy.CpuSoftwareBitmap, PreviewStartupSignalFlags.FirstVisual);
        _previewSource = new SoftwareBitmapSource();
        _context.MarkPreviewRendererAttached();
        _context.PreviewImage.Source = _previewSource;
        _context.PreviewImage.Visibility = Visibility.Visible;
        _context.SetGpuPreviewVisibility(Visibility.Collapsed);
        _context.Log($"Preview renderer started (mode=CpuSoftwareBitmap, expectedIntervalMs={_previewMinPresentationIntervalMs:0.###}).");
        _context.Log($"PREVIEW_RENDERER_ATTACHED mode=CpuSoftwareBitmap attempt={_context.GetPreviewStartupAttemptLabel()}");
    }

    private void StartD3DRenderer(PreviewRendererStartupPlan startupPlan)
    {
        var rendererWidth = startupPlan.RendererWidth;
        var rendererHeight = startupPlan.RendererHeight;
        var rendererFps = startupPlan.RendererFps;
        var isHdr = startupPlan.IsHdr;

        var replacingReinitSurface = _d3d11Renderer != null && _context.IsPreviewReinitAnimating();
        if (replacingReinitSurface)
        {
            // Reinit can switch SDR/HDR format, resolution, or frame cadence.
            // A previously bound WinUI SwapChainPanel can keep native DXGI/COM
            // state tied to the old swap chain, so pair the fresh renderer with
            // a fresh panel surface instead of rebinding to the old one.
            DisposeD3D11PreviewRendererForReinit();
        }

        var renderer = CreateFreshD3D11PreviewRenderer(replacingReinitSurface);

        renderer.SetExpectedFrameRate(rendererFps);

        if (!replacingReinitSurface)
        {
            // Wire SizeChanged and make panel visible BEFORE starting the render
            // thread so the renderer has the panel's pixel dimensions from the start.
            _context.SetupVideoFrameShadow();
            _context.PreviewContentGrid.SizeChanged -= _context.PreviewContentGridSizeChangedHandler;
            _context.PreviewContentGrid.SizeChanged += _context.PreviewContentGridSizeChangedHandler;
        }

        var previewSwapChainPanel = _context.GetPreviewSwapChainPanel();
        previewSwapChainPanel.SizeChanged -= _context.PreviewSwapChainPanelSizeChangedHandler;
        previewSwapChainPanel.SizeChanged += _context.PreviewSwapChainPanelSizeChangedHandler;
        _context.SetGpuPreviewVisibility(Visibility.Visible);
        _context.PreviewImage.Visibility = Visibility.Collapsed;

        // Pre-seed panel size and renderer dimensions.
        // Force layout so the container has ActualWidth/Height, then
        // UpdateVideoContentOverlays sets the panel to fitW x fitH.
        previewSwapChainPanel.UpdateLayout();
        _context.UpdateVideoContentOverlays();
        previewSwapChainPanel.UpdateLayout();
        var panelW = previewSwapChainPanel.ActualWidth;
        var panelH = previewSwapChainPanel.ActualHeight;
        if (panelW > 0 && panelH > 0)
        {
            var scale = previewSwapChainPanel.XamlRoot?.RasterizationScale ?? 1.0;
            renderer.OnPanelSizeChanged(panelW, panelH, scale);
        }

        _context.ViewModel.ApplySharedPreviewDevice(renderer);
        renderer.Start(rendererWidth, rendererHeight, rendererFps, isHdr);
        if (isHdr && _context.ViewModel.IsTrueHdrPreviewEnabled)
        {
            renderer.SetHdrPassthroughEnabled(true);
        }

        _context.ViewModel.SetPreviewFrameSink(_d3d11Renderer);
        _context.ConfigurePreviewStartupSignals(
            PreviewStartupStrategy.D3D11VideoProcessor,
            PreviewStartupSignalFlags.FirstVisual);
        _context.MarkPreviewRendererAttached();

        _context.Log("Preview renderer started (mode=D3D11VideoProcessor).");
        _context.Log($"PREVIEW_RENDERER_ATTACHED mode=D3D11VideoProcessor attempt={_context.GetPreviewStartupAttemptLabel()}");
    }

    private void CleanupPreviewResources()
    {
        var renderer = _d3d11Renderer;
        if (renderer != null && !TryStopOrAbandonRenderer(renderer))
        {
            renderer = null;
        }

        _context.ViewModel.SetPreviewFrameSink(null);
        if (renderer != null)
        {
            renderer.Dispose();
            _context.GetPreviewSwapChainPanel().SizeChanged -= _context.PreviewSwapChainPanelSizeChangedHandler;
            renderer.FirstFrameRendered -= OnD3DRendererFirstFrameRendered;
            renderer.RenderThreadFailed -= OnD3DRendererRenderThreadFailed;
            _d3d11Renderer = null;
        }

        _context.ClearVideoFrameShadow();
        _context.PreviewContentGrid.SizeChanged -= _context.PreviewContentGridSizeChangedHandler;
        _context.SetGpuPreviewVisibility(Visibility.Collapsed);
        _context.ResetPreviewSignalState();

        // Clean up CPU preview
        _context.PreviewImage.Source = null;
        _context.PreviewImage.Visibility = Visibility.Collapsed;
        _previewSource = null;
    }

    // Stop() times out when the render thread is inside a native call that does not return (the native fence) or
    // does not exit after one (the join). Nothing on the UI thread can end that call, so a retry fails the same way:
    // keeping the renderer turned every later stop (startup-failure stop, user stop, window close) into the same
    // timeout, and preview stayed down until the app exited. Every stop lets the renderer go instead.
    private bool TryStopOrAbandonRenderer(D3D11PreviewRenderer renderer)
    {
        try
        {
            renderer.Stop();
            return true;
        }
        catch (TimeoutException ex)
        {
            AbandonUnstoppableRenderer(renderer, ex);
            return false;
        }
    }

    private void AbandonUnstoppableRenderer(D3D11PreviewRenderer renderer, TimeoutException stopFailure)
    {
        // The swap chain stays bound and every D3D resource stays with the stuck thread: unbinding or releasing
        // under an in-flight call is the BEX64 crash the fence exists for, so neither Dispose nor the shared-device
        // retirement runs here. Stop() already asked the thread to exit; if the call returns, it cleans up after
        // itself, and its late callbacks reach no handler. Every caller detaches the frame sink next.
        renderer.FirstFrameRendered -= OnD3DRendererFirstFrameRendered;
        renderer.RenderThreadFailed -= OnD3DRendererRenderThreadFailed;
        renderer.SetThumbnailCaptureCallbacks(null, null);
        var panel = _context.GetPreviewSwapChainPanel();
        panel.SizeChanged -= _context.PreviewSwapChainPanelSizeChangedHandler;
        _panelHeldByAbandonedRenderer = panel;
        _d3d11Renderer = null;
        _abandonedRendererCount++;
        // Drop CaptureService's persistent shared D3D11 device without disposing it so the
        // next session gets a fresh device and cannot stall on the stuck thread's device lock.
        _context.ViewModel.AbandonSharedPreviewDevice("preview_renderer_abandoned");
        _context.Log($"PREVIEW_RENDERER_ABANDONED abandoned_total={_abandonedRendererCount} reason='{stopFailure.Message}'; its swap chain stays on the current panel and the next start uses a fresh one.");
    }

    private void OnD3DRendererFirstFrameRendered()
    {
        _context.Log($"PREVIEW_D3D11_FIRST_FRAME attempt={_context.GetPreviewStartupAttemptLabel()}");
        _context.ConfirmPreviewFirstVisual("D3D11FirstFrame");
    }

    private void OnD3DRendererRenderThreadFailed(string reason)
    {
        _context.Log($"PREVIEW_D3D11_RENDER_THREAD_FAILED attempt={_context.GetPreviewStartupAttemptLabel()} reason={reason}");
        if (!_context.ViewModel.IsPreviewing || _context.IsPreviewFirstVisualConfirmed())
        {
            return;
        }

        var failureReason = $"d3d-render-thread-failed:{reason}";
        _context.MarkStartupFailed(failureReason);
        _context.StopPreviewStartupWatchdog();
        _context.RevealPreviewUnavailablePlaceholder();
        _context.SchedulePreviewStartupFailureStop(failureReason);
    }

    private D3D11PreviewRenderer CreateFreshD3D11PreviewRenderer(bool replaceSwapChainSurface)
    {
        // Never bind a second swap chain to the panel an abandoned renderer's chain is still bound to.
        var panelHeldByAbandonedRenderer = ReferenceEquals(_panelHeldByAbandonedRenderer, _context.GetPreviewSwapChainPanel());
        if (replaceSwapChainSurface || panelHeldByAbandonedRenderer)
        {
            ReplacePreviewSwapChainPanelSurface(replaceSwapChainSurface ? "reinit" : "abandoned-renderer");
        }

        var renderer = new D3D11PreviewRenderer(_context.GetPreviewSwapChainPanel(), _context.DispatcherQueue);
        renderer.FirstFrameRendered += OnD3DRendererFirstFrameRendered;
        renderer.RenderThreadFailed += OnD3DRendererRenderThreadFailed;
        renderer.SetThumbnailCaptureCallbacks(
            _context.ViewModel.ResolveFlashbackThumbnailCaptureIntervalMs,
            _context.ViewModel.SubmitLiveFlashbackThumbnail);
        _d3d11Renderer = renderer;
        return renderer;
    }

    private void RecordPreviewRendererReinitUnsafeWindow(D3D11PreviewRenderer? previousRenderer, bool reinitAnimating)
    {
        if (previousRenderer == null || reinitAnimating)
        {
            return;
        }

        var previousSwapChainAddress = previousRenderer.SwapChainAddress;
        var previousIsRendering = previousRenderer.IsRendering;
        var timeSinceStopMs = Environment.TickCount64 - Interlocked.Read(ref _lastRendererStopTick);
        Interlocked.Increment(ref _rendererReinitUnsafeWindows);
        _context.Log($"D3D11_RENDERER_REINIT_UNSAFE_WINDOW prev_present={previousSwapChainAddress} reinit_animating={reinitAnimating} prev_rendering={previousIsRendering} time_since_last_stop_ms={timeSinceStopMs}");
    }

    private void MarkPreviewRendererStopped()
    {
        Interlocked.Exchange(ref _lastRendererStopTick, Environment.TickCount64);
    }

    private void ReplacePreviewSwapChainPanelSurface(string reason)
    {
        var oldPanel = _context.GetPreviewSwapChainPanel();
        oldPanel.SizeChanged -= _context.PreviewSwapChainPanelSizeChangedHandler;

        var automationId = AutomationProperties.GetAutomationId(oldPanel);
        var freshPanel = new SwapChainPanel
        {
            Width = oldPanel.Width,
            Height = oldPanel.Height,
            MinWidth = oldPanel.MinWidth,
            MinHeight = oldPanel.MinHeight,
            MaxWidth = oldPanel.MaxWidth,
            MaxHeight = oldPanel.MaxHeight,
            Visibility = oldPanel.Visibility,
            HorizontalAlignment = oldPanel.HorizontalAlignment,
            VerticalAlignment = oldPanel.VerticalAlignment,
            Margin = oldPanel.Margin,
            Opacity = oldPanel.Opacity,
            RenderTransform = oldPanel.RenderTransform,
            RenderTransformOrigin = oldPanel.RenderTransformOrigin,
            IsHitTestVisible = oldPanel.IsHitTestVisible
        };
        AutomationProperties.SetAutomationId(freshPanel, automationId);

        var childIndex = _context.PreviewContentGrid.Children.IndexOf(oldPanel);
        if (childIndex >= 0)
        {
            _context.PreviewContentGrid.Children.RemoveAt(childIndex);
            _context.PreviewContentGrid.Children.Insert(childIndex, freshPanel);
        }
        else
        {
            _context.PreviewContentGrid.Children.Add(freshPanel);
        }

        _context.SetPreviewSwapChainPanel(freshPanel);
        _panelHeldByAbandonedRenderer = null;
        _context.Log($"PREVIEW_SWAPCHAIN_PANEL_REPLACED reason={reason}: created fresh WinUI SwapChainPanel surface");
    }
}

internal sealed class PreviewResizeTelemetryController
{
    private long _previewLastResizeLogTick;

    public void HandleSizeChanged(bool isPreviewing, bool hasD3dRenderer, Visibility previewVisibility)
    {
        var nowTick = Environment.TickCount64;
        if (!isPreviewing ||
            !hasD3dRenderer ||
            previewVisibility != Visibility.Visible)
        {
            return;
        }

        var lastLogTick = Interlocked.Read(ref _previewLastResizeLogTick);
        if (nowTick - lastLogTick < 1000)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _previewLastResizeLogTick, nowTick, lastLogTick) == lastLogTick)
        {
            Sussudio.Logger.Log("Preview resize active. Updating compositor transform without resizing swap-chain buffers.");
        }
    }

    public void Reset()
    {
        Interlocked.Exchange(ref _previewLastResizeLogTick, 0);
    }
}
