using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sussudio.ViewModels;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace Sussudio.Controllers;

internal sealed class FullScreenControllerContext
{
    public required DispatcherQueue DispatcherQueue { get; init; }
    public required MainViewModel ViewModel { get; init; }
    public required Grid RootGrid { get; init; }
    public required UIElement RootElement { get; init; }
    public required FrameworkElement RootFrameworkElement { get; init; }
    public FrameworkElement? CustomTitleBar { get; init; }
    public Border? FullScreenBackdropScrim { get; init; }
    public required Border PreviewBorder { get; init; }
    public required Border PreviewShadowHost { get; init; }
    public required Grid PreviewContentGrid { get; init; }
    public required Border VideoShadowHost { get; init; }
    public required Border SettingsOverlayPanel { get; init; }
    public required Border StatsDockPanel { get; init; }
    public required Border FlashbackTimelinePanel { get; init; }
    public required Border ControlBarShadowHost { get; init; }
    public required Border ControlBarBorder { get; init; }
    public required StackPanel FullScreenControlsOverlay { get; init; }
    public required Button FullScreenButton { get; init; }
    public required FontIcon FullScreenButtonIcon { get; init; }
    public required MenuFlyoutItem FullScreenMenuItem { get; init; }
    public required Func<AppWindow> GetAppWindow { get; init; }
    public Func<IntPtr>? GetWindowHandle { get; init; }
    public required Func<Windows.System.VirtualKey, bool> HandleFlashbackKeyboardCommand { get; init; }
    public required Action EndFlashbackScrubForFullScreen { get; init; }
    public required Action ResetFlashbackTimelineAnimation { get; init; }
    public required Action ResetSettingsShelfAnimation { get; init; }
    public Action? CancelPreviewLayoutMotion { get; init; }
    public Action<bool>? SetRendererLayoutTransitionActive { get; init; }
    public Action<bool>? RestoreSettingsShelfSpacer { get; init; }
    public Action? RestoreFlashbackTimelineSpacer { get; init; }
    public required Action<bool> SyncFlashbackTimelineToggle { get; init; }
    public required Action HideStatsDockPanelImmediate { get; init; }
    public required Action ShowStatsDockPanel { get; init; }
    public Action? ShowStatsDockPanelImmediate { get; init; }
    public required Action UpdateVideoContentOverlays { get; init; }
    public required Action FadeInVideoShadow { get; init; }
    public Action<bool>? SetFullScreenVideoClipDisabled { get; init; }
    public Action<float, float, TimeSpan, Vector2, Vector2>? AnimateVideoCornerRadius { get; init; }
    public required Func<bool> IsWindowClosing { get; init; }
}

internal sealed class FullScreenController
{
    private const int AutoHideDelayMs = 3000;
    private const double HotZoneHeight = 150;
    private static readonly TimeSpan EnterLiftDuration = TimeSpan.FromMilliseconds(360);
    private static readonly TimeSpan EnterScrimDuration = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan ExitSettleDuration = TimeSpan.FromMilliseconds(270);
    private static readonly Vector2 LiftEaseP1 = PreviewLayoutMotionController.EaseOutExpoP1;
    private static readonly Vector2 LiftEaseP2 = PreviewLayoutMotionController.EaseOutExpoP2;
    private static readonly Windows.UI.Color GraphiteCanvasColor = Windows.UI.Color.FromArgb(0xFF, 0x0C, 0x0D, 0x0F);

    private readonly FullScreenControllerContext _context;
    private readonly UISettings _uiSettings = new();
    private bool _isFullScreen;
    private bool _isEnteringFullScreen;
    private bool _isTransitioning;
    private bool _holdsRendererTransitionGate;
    private Windows.Graphics.RectInt32 _preFullScreenBounds;
    private bool _preFullScreenWasMaximized;
    private double _preFullScreenRootWidth;
    private double _preFullScreenRootHeight;
    private double _preFullScreenRasterizationScale = 1.0;
    private ScreenRectInt _preFullScreenMonitorBounds;
    private PreviewLayoutRect _preFullScreenVideoInMonDip;
    private bool _preFullScreenSettingsVisible;
    private bool _preFullScreenStatsDockVisible;
    private bool _preFullScreenSettingsViewModelVisible;
    private bool _preFullScreenStatsViewModelVisible;
    private bool _preFullScreenTimelineVisible;
    private int? _preFullScreenSourceWidth;
    private int? _preFullScreenSourceHeight;
    private bool _controlsVisible;
    private DispatcherQueueTimer? _autoHideTimer;
    private bool _pointerOverControls;
    private Brush? _preFullScreenControlBarBackground;
    private Brush? _preFullScreenFlashbackTimelineBackground;
    private long _transitionRevision;
    private CompositionScopedBatch? _activeTransitionBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _activeTransitionBatchHandler;
    private DispatcherQueueTimer? _activeTransitionFailsafe;
    private Action<bool>? _cancelPendingLayoutWait;
    private Action? _cancelActiveTransitionCompletion;
    private CompositionScopedBatch? _controlsHideBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _controlsHideBatchHandler;

    public FullScreenController(FullScreenControllerContext context)
    {
        _context = context;
    }

    public bool IsFullScreen => _isFullScreen;

    /// <summary>
    /// True both once fullscreen has settled and while entering fullscreen, so layout-spacer
    /// listeners (FlashbackTimelineSpacer, SettingsShelfSpacer) never re-expand Row 2/Row 3
    /// during the SetPresenter(FullScreen) resize pass.
    /// </summary>
    public bool IsFullScreenOrEntering => _isFullScreen || _isEnteringFullScreen;

    public void Toggle()
    {
        if (_isFullScreen)
        {
            Exit();
        }
        else
        {
            Enter();
        }
    }

    public Task SetEnabledAsync(bool enabled)
        => enabled ? EnterAsync() : ExitAsync();

    public void Enter()
        => _ = RunTransitionAsync(EnterAsync, "enter");

    public void Exit()
        => _ = RunTransitionAsync(ExitAsync, "exit");

    public Task EnterAsync()
        => RunSettledTransitionAsync(toFullScreen: true, EnterCoreAsync);

    public Task ExitAsync()
        => RunSettledTransitionAsync(toFullScreen: false, ExitCoreAsync);

    private async Task RunSettledTransitionAsync(bool toFullScreen, Func<Task> transition)
    {
        if (_isTransitioning || _isFullScreen == toFullScreen) return;
        _isTransitioning = true;
        try
        {
            await transition().ConfigureAwait(true);
        }
        // _isTransitioning is already false when the completion callback itself threw (the
        // transition finished) or when an enter failed before changing anything; neither settles.
        catch when (_isTransitioning)
        {
            SettleWindowedAfterFailedTransition();
            throw;
        }
    }

    private async Task EnterCoreAsync()
    {
        AppWindow appWindow;
        try
        {
            _preFullScreenSettingsVisible = _context.SettingsOverlayPanel.Visibility == Visibility.Visible;
            _preFullScreenStatsDockVisible = _context.StatsDockPanel.Visibility == Visibility.Visible;
            _preFullScreenSettingsViewModelVisible = _context.ViewModel.IsSettingsVisible;
            _preFullScreenStatsViewModelVisible = _context.ViewModel.IsStatsVisible;
            _preFullScreenTimelineVisible = ShouldShowFlashbackTimeline();
            _preFullScreenSourceWidth = _context.ViewModel.SourceWidth;
            _preFullScreenSourceHeight = _context.ViewModel.SourceHeight;
            appWindow = _context.GetAppWindow();

            var wasMinimized = appWindow.Presenter is OverlappedPresenter overlapped &&
                               overlapped.State == OverlappedPresenterState.Minimized;
            _preFullScreenWasMaximized = appWindow.Presenter is OverlappedPresenter overlappedMax &&
                                         overlappedMax.State == OverlappedPresenterState.Maximized;
            if (wasMinimized && appWindow.Presenter is OverlappedPresenter minimizedPresenter)
            {
                minimizedPresenter.Restore();
            }

            _preFullScreenBounds = new Windows.Graphics.RectInt32(
                appWindow.Position.X, appWindow.Position.Y,
                appWindow.Size.Width, appWindow.Size.Height);
            _preFullScreenRootWidth = _context.RootFrameworkElement.ActualWidth;
            _preFullScreenRootHeight = _context.RootFrameworkElement.ActualHeight;
            _preFullScreenRasterizationScale = GetRasterizationScale();
            _preFullScreenMonitorBounds = GetMonitorOuterBounds(appWindow);

            var clientOriginPhys = GetClientScreenOrigin(appWindow);
            if (wasMinimized || clientOriginPhys.X <= -16000 || clientOriginPhys.Y <= -16000)
            {
                // Skip lift animation when entering from a minimized or off-screen state so
                // sentinel coordinates (-32000) never fly the preview in from off-screen.
                _preFullScreenVideoInMonDip = default;
            }
            else
            {
                var clientFittedDip = MeasureCurrentFittedVideoRect();
                _preFullScreenVideoInMonDip = FullScreenTransitionMath.ProjectClientRectToMonitorDip(
                    clientFittedDip,
                    clientOriginPhys,
                    _preFullScreenMonitorBounds,
                    _preFullScreenRasterizationScale);
            }

            _context.EndFlashbackScrubForFullScreen();
        }
        catch
        {
            // Nothing on screen has changed yet, so skip the windowed settle.
            _isTransitioning = false;
            throw;
        }

        var revision = ++_transitionRevision;
        CancelActiveTransitionWork(cancelCompletion: true);
        _isEnteringFullScreen = true;
        AcquireRendererTransitionGate();
        _context.CancelPreviewLayoutMotion?.Invoke();
        PrepareChromeForOverlay();
        ApplyFullScreenChromeMaterials();

        if (_context.CustomTitleBar != null)
        {
            _context.CustomTitleBar.Visibility = Visibility.Collapsed;
        }

        _context.RootGrid.Children.Remove(_context.FlashbackTimelinePanel);
        _context.FullScreenControlsOverlay.Children.Insert(0, _context.FlashbackTimelinePanel);

        _context.RootGrid.Children.Remove(_context.ControlBarShadowHost);
        _context.ControlBarShadowHost.Visibility = Visibility.Collapsed;

        _context.RootGrid.Children.Remove(_context.ControlBarBorder);
        _context.ControlBarBorder.Visibility = Visibility.Visible;
        _context.FullScreenControlsOverlay.Children.Add(_context.ControlBarBorder);

        _context.FullScreenControlsOverlay.Visibility = Visibility.Visible;
        ElementCompositionPreview.SetIsTranslationEnabled(_context.FullScreenControlsOverlay, true);
        var overlayVisual = ElementCompositionPreview.GetElementVisual(_context.FullScreenControlsOverlay);
        overlayVisual.Properties.InsertVector3("Translation", new Vector3(0, 300, 0));
        overlayVisual.Opacity = 0;
        _context.FullScreenControlsOverlay.IsHitTestVisible = false;
        _controlsVisible = false;
        _pointerOverControls = false;

        if (_preFullScreenSettingsVisible)
        {
            _context.SettingsOverlayPanel.Visibility = Visibility.Collapsed;
            _context.SettingsOverlayPanel.Height = double.NaN;
            _context.SettingsOverlayPanel.Opacity = 1;
        }

        _context.ResetSettingsShelfAnimation();

        if (_preFullScreenStatsDockVisible)
        {
            _context.HideStatsDockPanelImmediate();
        }

        _context.PreviewBorder.Margin = new Thickness(0);
        _context.PreviewShadowHost.Margin = new Thickness(0);
        _context.PreviewShadowHost.CornerRadius = new CornerRadius(0);
        _context.VideoShadowHost.Visibility = Visibility.Collapsed;

        // Keep Graphite Canvas beneath the lifting preview and fade a pure-black cinema scrim in smoothly.
        _context.RootGrid.Background = new SolidColorBrush(GraphiteCanvasColor);
        PrepareBackdropScrim(initialOpacity: 0f);

        // Arm a synchronous SizeChanged lock-in BEFORE SetPresenter(FullScreen) so the very first
        // fullscreen frame committed to DWM already sits pixel-for-pixel at _preFullScreenVideoInMonDip.
        var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        DispatcherQueueTimer? fallbackTimer = null;
        SizeChangedEventHandler? onLayout = null;

        void CleanupEnterLayoutWait(bool cancelCompletion)
        {
            if (onLayout != null)
            {
                _context.PreviewContentGrid.SizeChanged -= onLayout;
                onLayout = null;
            }

            fallbackTimer?.Stop();
            fallbackTimer = null;
            if (cancelCompletion)
            {
                completion.TrySetCanceled();
            }
        }

        void BeginEnterLiftFromCurrentLayout(double width, double height)
        {
            if (started || revision != _transitionRevision)
            {
                return;
            }

            started = true;
            _cancelPendingLayoutWait = null;
            CleanupEnterLayoutWait(cancelCompletion: false);

            try
            {
                _context.UpdateVideoContentOverlays();

                var postRect = width > 0 && height > 0
                    ? ComputeFittedRectInHost(width, height)
                    : FullScreenTransitionMath.ComputeMonitorFullScreenFittedRect(
                        _preFullScreenMonitorBounds,
                        GetRasterizationScale(),
                        _context.ViewModel.SourceWidth,
                        _context.ViewModel.SourceHeight);
                if (!postRect.IsValid)
                {
                    postRect = MeasureCurrentFittedVideoRect();
                }

                var lift = FullScreenTransitionMath.ComputeEnterLiftStart(_preFullScreenVideoInMonDip, postRect);

                if (_uiSettings.AnimationsEnabled && lift.HasMotion && postRect.IsValid)
                {
                    StartEnterLiftCompositionAnimation(revision, postRect, lift, completion);
                }
                else
                {
                    SettleBackdropScrimOpaque();
                    ResetPreviewSurfaceVisual();
                    CompleteEnter();
                    completion.TrySetResult(null);
                }
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }

        onLayout = (_, e) =>
        {
            if (started || revision != _transitionRevision)
            {
                return;
            }

            // Ignore intermediate layout passes caused by collapsing windowed chrome before
            // SetPresenter(FullScreen) expands the window to monitor dimensions.
            if (!FullScreenTransitionMath.IsFullScreenHostLayoutReady(
                    e.NewSize.Width,
                    e.NewSize.Height,
                    _preFullScreenMonitorBounds,
                    GetRasterizationScale()))
            {
                return;
            }

            BeginEnterLiftFromCurrentLayout(e.NewSize.Width, e.NewSize.Height);
        };
        _context.PreviewContentGrid.SizeChanged += onLayout;

        fallbackTimer = _context.DispatcherQueue.CreateTimer();
        fallbackTimer.Interval = TimeSpan.FromMilliseconds(160);
        fallbackTimer.IsRepeating = false;
        fallbackTimer.Tick += (_, _) =>
        {
            if (started || revision != _transitionRevision)
            {
                return;
            }

            BeginEnterLiftFromCurrentLayout(
                _context.PreviewContentGrid.ActualWidth,
                _context.PreviewContentGrid.ActualHeight);
        };
        fallbackTimer.Start();
        _cancelPendingLayoutWait = CleanupEnterLayoutWait;

        try
        {
            appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }
        catch
        {
            _cancelPendingLayoutWait = null;
            CleanupEnterLayoutWait(cancelCompletion: false);
            throw;
        }

        if (!started &&
            revision == _transitionRevision &&
            FullScreenTransitionMath.IsFullScreenHostLayoutReady(
                _context.PreviewContentGrid.ActualWidth,
                _context.PreviewContentGrid.ActualHeight,
                _preFullScreenMonitorBounds,
                GetRasterizationScale()))
        {
            BeginEnterLiftFromCurrentLayout(
                _context.PreviewContentGrid.ActualWidth,
                _context.PreviewContentGrid.ActualHeight);
        }

        await completion.Task.ConfigureAwait(true);
    }

    private async Task ExitCoreAsync()
    {
        var exitStartTick = Stopwatch.GetTimestamp();
        var revision = ++_transitionRevision;
        CancelActiveTransitionWork(cancelCompletion: true);
        _isEnteringFullScreen = false;
        AcquireRendererTransitionGate();
        StopAutoHideTimer();

        ElementCompositionPreview.SetIsTranslationEnabled(_context.FullScreenControlsOverlay, true);
        var overlayVisual = ElementCompositionPreview.GetElementVisual(_context.FullScreenControlsOverlay);
        overlayVisual.StopAnimation("Translation");
        overlayVisual.StopAnimation("Opacity");
        overlayVisual.Properties.InsertVector3("Translation", new Vector3(0, 300, 0));
        overlayVisual.Opacity = 0;
        _context.FullScreenControlsOverlay.IsHitTestVisible = false;
        _controlsVisible = false;

        var timelineVisibleAtExit = ShouldShowFlashbackTimeline();
        var settingsVisibleAtExit = ResolveSettingsVisibilityForExit();
        var statsVisibleAtExit = ResolveStatsVisibilityForExit();
        var appWindow = _context.GetAppWindow();
        var currentMonitorBounds = GetMonitorOuterBounds(appWindow);
        var currentScale = GetRasterizationScale();
        var currentFullScreenRect = MeasureCurrentFittedVideoRect();

        // Preferred zero-clip exit path: shrink the preview down to its exact windowed screen slot
        // while STILL in FullScreen presenter (so the window border never clips the shrinking frame),
        // then swap back to Overlapped presenter on the exact landing frame.
        var canPreShrink = _uiSettings.AnimationsEnabled &&
            FullScreenTransitionMath.CanPreShrinkBeforeRestore(
                _preFullScreenMonitorBounds,
                currentMonitorBounds,
                _preFullScreenTimelineVisible,
                timelineVisibleAtExit,
                _preFullScreenVideoInMonDip,
                _preFullScreenStatsDockVisible,
                statsVisibleAtExit,
                _preFullScreenSettingsVisible,
                settingsVisibleAtExit,
                _preFullScreenSourceWidth,
                _preFullScreenSourceHeight,
                _context.ViewModel.SourceWidth,
                _context.ViewModel.SourceHeight,
                _preFullScreenRasterizationScale,
                currentScale);

        var preShrinkMs = 0.0;
        var preShrinkSource = "skipped";
        if (canPreShrink)
        {
            var settle = FullScreenTransitionMath.ComputeExitSettleTarget(
                currentFullScreenRect,
                _preFullScreenVideoInMonDip);

            if (settle.HasMotion && currentFullScreenRect.IsValid)
            {
                _context.RootGrid.Background = new SolidColorBrush(GraphiteCanvasColor);
                PrepareBackdropScrim(initialOpacity: 1f);
                var preShrinkStartTick = Stopwatch.GetTimestamp();
                preShrinkSource = await RunExitPreShrinkAnimationAsync(revision, currentFullScreenRect, settle).ConfigureAwait(true);
                preShrinkMs = Stopwatch.GetElapsedTime(preShrinkStartTick).TotalMilliseconds;
                if (revision != _transitionRevision)
                {
                    return;
                }
            }
        }

        await RestoreWindowedSynchronouslyAsync(
            revision,
            timelineVisibleAtExit,
            settingsVisibleAtExit,
            statsVisibleAtExit,
            exitStartTick,
            preShrinkMs,
            preShrinkSource).ConfigureAwait(true);
        if (revision != _transitionRevision)
        {
            return;
        }

        CompleteExit();
    }

    private void StartEnterLiftCompositionAnimation(
        long revision,
        PreviewLayoutRect postRect,
        FullScreenFlipTransform lift,
        TaskCompletionSource<object?> completion)
    {
        ClearActiveTransitionBatch();

        var host = _context.PreviewShadowHost;
        ElementCompositionPreview.SetIsTranslationEnabled(host, true);
        var visual = ElementCompositionPreview.GetElementVisual(host);
        var compositor = visual.Compositor;

        visual.StopAnimation("Scale");
        visual.StopAnimation("Translation");
        visual.CenterPoint = new Vector3((float)postRect.CenterX, (float)postRect.CenterY, 0f);
        visual.Scale = new Vector3(lift.Scale, lift.Scale, 1f);
        visual.Properties.InsertVector3("Translation", new Vector3(lift.TranslationX, lift.TranslationY, 0f));

        // Morph the video corners smoothly from screen-space 6px down to flush 0px as it fills the screen.
        var startLocalRadius = FullScreenTransitionMath.CompensateCornerRadiusForScale(
            PreviewSurfaceShadowController.VideoCornerRadius,
            lift.Scale);
        _context.AnimateVideoCornerRadius?.Invoke(startLocalRadius, 0f, EnterLiftDuration, LiftEaseP1, LiftEaseP2);

        // Dim the fullscreen backdrop scrim smoothly from Graphite Canvas (#0C0D0F) to pure black (#000000).
        AnimateBackdropScrimOpacity(fromOpacity: 0f, toOpacity: 1f, EnterScrimDuration);

        using var easing = compositor.CreateCubicBezierEasingFunction(LiftEaseP1, LiftEaseP2);

        using var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(0f, new Vector3(lift.Scale, lift.Scale, 1f));
        scaleAnim.InsertKeyFrame(1f, Vector3.One, easing);
        scaleAnim.Duration = EnterLiftDuration;
        scaleAnim.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;

        using var translationAnim = compositor.CreateVector3KeyFrameAnimation();
        translationAnim.InsertKeyFrame(0f, new Vector3(lift.TranslationX, lift.TranslationY, 0f));
        translationAnim.InsertKeyFrame(1f, Vector3.Zero, easing);
        translationAnim.Duration = EnterLiftDuration;
        translationAnim.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;

        var settled = false;
        var liftStartTick = Stopwatch.GetTimestamp();

        void FinishEnter(string source)
        {
            if (settled || revision != _transitionRevision)
            {
                return;
            }

            settled = true;
            _cancelActiveTransitionCompletion = null;
            ClearActiveTransitionBatch();

            try
            {
                ResetPreviewSurfaceVisual();
                SettleBackdropScrimOpaque();
                CompleteEnter();
                Logger.Log($"FULLSCREEN_ENTER_TIMING liftMs={Stopwatch.GetElapsedTime(liftStartTick).TotalMilliseconds:F1} source={source}");
                completion.TrySetResult(null);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }

        _cancelActiveTransitionCompletion = () => completion.TrySetCanceled();
        var failsafe = _context.DispatcherQueue.CreateTimer();
        failsafe.Interval = EnterLiftDuration + TimeSpan.FromMilliseconds(160);
        failsafe.IsRepeating = false;
        failsafe.Tick += (_, _) => FinishEnter("failsafe");
        _activeTransitionFailsafe = failsafe;
        failsafe.Start();

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _activeTransitionBatch = batch;
        _activeTransitionBatchHandler = (_, _) => _context.DispatcherQueue.TryEnqueue(() => FinishEnter("batch"));
        batch.Completed += _activeTransitionBatchHandler;
        visual.StartAnimation("Scale", scaleAnim);
        visual.StartAnimation("Translation", translationAnim);
        batch.End();
    }

    private Task<string> RunExitPreShrinkAnimationAsync(
        long revision,
        PreviewLayoutRect currentFullScreenRect,
        FullScreenFlipTransform settle)
    {
        ClearActiveTransitionBatch();

        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = _context.PreviewShadowHost;
        ElementCompositionPreview.SetIsTranslationEnabled(host, true);
        var visual = ElementCompositionPreview.GetElementVisual(host);
        var compositor = visual.Compositor;

        visual.StopAnimation("Scale");
        visual.StopAnimation("Translation");
        visual.CenterPoint = new Vector3((float)currentFullScreenRect.CenterX, (float)currentFullScreenRect.CenterY, 0f);
        visual.Scale = Vector3.One;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);

        var targetLocalRadius = FullScreenTransitionMath.CompensateCornerRadiusForScale(
            PreviewSurfaceShadowController.VideoCornerRadius,
            settle.Scale);
        _context.AnimateVideoCornerRadius?.Invoke(0f, targetLocalRadius, ExitSettleDuration, LiftEaseP1, LiftEaseP2);
        AnimateBackdropScrimOpacity(fromOpacity: 1f, toOpacity: 0f, ExitSettleDuration);

        using var easing = compositor.CreateCubicBezierEasingFunction(LiftEaseP1, LiftEaseP2);

        using var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(0f, Vector3.One);
        scaleAnim.InsertKeyFrame(1f, new Vector3(settle.Scale, settle.Scale, 1f), easing);
        scaleAnim.Duration = ExitSettleDuration;
        scaleAnim.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;

        using var translationAnim = compositor.CreateVector3KeyFrameAnimation();
        translationAnim.InsertKeyFrame(0f, Vector3.Zero);
        translationAnim.InsertKeyFrame(1f, new Vector3(settle.TranslationX, settle.TranslationY, 0f), easing);
        translationAnim.Duration = ExitSettleDuration;
        translationAnim.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;

        var settled = false;

        void FinishPreShrink(string source)
        {
            if (settled || revision != _transitionRevision)
            {
                return;
            }

            settled = true;
            _cancelActiveTransitionCompletion = null;
            ClearActiveTransitionBatch();
            completion.TrySetResult(source);
        }

        _cancelActiveTransitionCompletion = () => completion.TrySetCanceled();
        var failsafe = _context.DispatcherQueue.CreateTimer();
        failsafe.Interval = ExitSettleDuration + TimeSpan.FromMilliseconds(160);
        failsafe.IsRepeating = false;
        failsafe.Tick += (_, _) => FinishPreShrink("failsafe");
        _activeTransitionFailsafe = failsafe;
        failsafe.Start();

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _activeTransitionBatch = batch;
        _activeTransitionBatchHandler = (_, _) => _context.DispatcherQueue.TryEnqueue(() => FinishPreShrink("batch"));
        batch.Completed += _activeTransitionBatchHandler;
        visual.StartAnimation("Scale", scaleAnim);
        visual.StartAnimation("Translation", translationAnim);
        batch.End();

        return completion.Task;
    }

    private Task RestoreWindowedSynchronouslyAsync(
        long revision,
        bool timelineVisibleAtExit,
        bool settingsVisibleAtExit,
        bool statsVisibleAtExit,
        long exitStartTick,
        double preShrinkMs,
        string preShrinkSource)
    {
        var completion = new TaskCompletionSource<object?>();
        var done = false;
        DispatcherQueueTimer? fallback = null;
        SizeChangedEventHandler? onRootResized = null;
        var preFullScreenBoundsRect = new ScreenRectInt(
            _preFullScreenBounds.X,
            _preFullScreenBounds.Y,
            _preFullScreenBounds.Width,
            _preFullScreenBounds.Height);
        var setPresenterMs = 0.0;
        var moveResizeMs = 0.0;
        var movedResized = false;
        var afterPresenterBounds = string.Empty;

        bool IsRestoredRootReady(double width, double height)
            => FullScreenTransitionMath.IsWindowedRootLayoutReady(
                width,
                height,
                _preFullScreenRootWidth,
                _preFullScreenRootHeight,
                preFullScreenBoundsRect,
                _preFullScreenMonitorBounds,
                GetRasterizationScale(),
                _preFullScreenRasterizationScale,
                _preFullScreenWasMaximized);

        void CleanupExitLayoutWait(bool cancelCompletion)
        {
            if (onRootResized != null)
            {
                _context.RootFrameworkElement.SizeChanged -= onRootResized;
                onRootResized = null;
            }

            fallback?.Stop();
            fallback = null;
            if (cancelCompletion)
            {
                completion.TrySetCanceled();
            }
        }

        void FinalizeRestoredLayout(string source)
        {
            if (done || revision != _transitionRevision)
            {
                return;
            }

            done = true;
            _cancelPendingLayoutWait = null;
            CleanupExitLayoutWait(cancelCompletion: false);

            try
            {
                var chromeStartTick = Stopwatch.GetTimestamp();
                ElementCompositionPreview.SetIsTranslationEnabled(_context.FullScreenControlsOverlay, true);
                var overlayVisual = ElementCompositionPreview.GetElementVisual(_context.FullScreenControlsOverlay);
                overlayVisual.Properties.InsertVector3("Translation", Vector3.Zero);
                overlayVisual.Opacity = 1f;

                PrepareChromeForOverlay();
                MoveChromeToWindow();
                // Keep titlebar and control bar opaque so the restored overlapped window frame
                // never flashes blank dark bars before fading chrome in.
                SetRestoredChromeOpacityImmediate(1f);

                RestoreWindowedChrome(
                    timelineVisibleAtExit,
                    settingsVisibleAtExit,
                    statsVisibleAtExit,
                    enableVideoClip: false);
                _context.CancelPreviewLayoutMotion?.Invoke();
                ResetPreviewSurfaceVisual();
                HideBackdropScrim();
                _context.RootFrameworkElement.UpdateLayout();
                // Inside RootFrameworkElement.SizeChanged, re-entrant UpdateLayout may defer shrinking
                // PreviewContentGrid below the restored chrome until the immediate child layout pass;
                // only recompute overlays here if PreviewContentGrid already reflects the restored chrome.
                if (_context.PreviewContentGrid.ActualHeight < _context.RootFrameworkElement.ActualHeight - 1.0)
                {
                    _context.UpdateVideoContentOverlays();
                }

                _context.SetFullScreenVideoClipDisabled?.Invoke(false);
                _context.RootFrameworkElement.UpdateLayout();
                var chromeLayoutMs = Stopwatch.GetElapsedTime(chromeStartTick).TotalMilliseconds;

                var totalMs = Stopwatch.GetElapsedTime(exitStartTick).TotalMilliseconds;
                Logger.Log(
                    $"FULLSCREEN_EXIT_TIMING totalMs={totalMs:F1} preShrinkMs={preShrinkMs:F1} preShrinkSource={preShrinkSource} " +
                    $"setPresenterMs={setPresenterMs:F1} moveResizeMs={moveResizeMs:F1} movedResized={movedResized} " +
                    $"afterPresenter={afterPresenterBounds} target={_preFullScreenBounds.X},{_preFullScreenBounds.Y},{_preFullScreenBounds.Width}x{_preFullScreenBounds.Height} " +
                    $"chromeLayoutMs={chromeLayoutMs:F1} finalizeSource={source} " +
                    $"root={_context.RootFrameworkElement.ActualWidth:F0}x{_context.RootFrameworkElement.ActualHeight:F0} " +
                    $"host={_context.PreviewContentGrid.ActualWidth:F0}x{_context.PreviewContentGrid.ActualHeight:F0}");

                completion.TrySetResult(null);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }

        // Wait for RootFrameworkElement.SizeChanged (actual WM_SIZE from SetPresenter(Overlapped))
        // BEFORE unhiding windowed chrome so WinUI never lays out titlebar/control bar into a
        // still-fullscreen 1920x1080 root (which previously flashed an intermediate shrunk frame).
        onRootResized = (_, e) =>
        {
            if (done || revision != _transitionRevision)
            {
                return;
            }

            if (!IsRestoredRootReady(e.NewSize.Width, e.NewSize.Height))
            {
                return;
            }

            FinalizeRestoredLayout("rootSizeChanged");
        };
        _context.RootFrameworkElement.SizeChanged += onRootResized;

        fallback = _context.DispatcherQueue.CreateTimer();
        fallback.Interval = TimeSpan.FromMilliseconds(160);
        fallback.IsRepeating = false;
        fallback.Tick += (_, _) =>
        {
            if (done || revision != _transitionRevision)
            {
                return;
            }

            FinalizeRestoredLayout("fallback");
        };
        fallback.Start();
        _cancelPendingLayoutWait = CleanupExitLayoutWait;

        try
        {
            (setPresenterMs, moveResizeMs, movedResized, afterPresenterBounds) = RestoreWindowPresenter();
        }
        catch
        {
            _cancelPendingLayoutWait = null;
            CleanupExitLayoutWait(cancelCompletion: false);
            throw;
        }

        if (!done &&
            revision == _transitionRevision &&
            IsRestoredRootReady(_context.RootFrameworkElement.ActualWidth, _context.RootFrameworkElement.ActualHeight))
        {
            FinalizeRestoredLayout("sync");
        }

        // Always return completion.Task so synchronous restoration exceptions propagate to
        // RunSettledTransitionAsync -> SettleWindowedAfterFailedTransition instead of being swallowed.
        return completion.Task;
    }

    public void OnKeyDown(KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && _isFullScreen)
        {
            e.Handled = true;
            Exit();
            return;
        }

        HandleFlashbackKeyDown(e);
    }

    public void OnPointerActivity(PointerRoutedEventArgs e)
    {
        if (_context.IsWindowClosing() || !_isFullScreen || _isTransitioning) return;

        var position = e.GetCurrentPoint(_context.RootElement).Position;
        var contentHeight = _context.RootFrameworkElement.ActualHeight;
        var inHotZone = position.Y >= contentHeight - HotZoneHeight;
        _pointerOverControls = IsPointerWithinControlsBand(position, contentHeight);

        if (!_controlsVisible && inHotZone)
        {
            ShowControls();
            StartAutoHideTimer();
        }
        else if (_controlsVisible && (inHotZone || _pointerOverControls))
        {
            ResetAutoHideTimer();
        }
    }

    public void OnControlsPointerEntered()
    {
        _pointerOverControls = true;
        ResetAutoHideTimer();
    }

    public void OnControlsPointerExited(PointerRoutedEventArgs e)
    {
        var position = e.GetCurrentPoint(_context.RootElement).Position;
        _pointerOverControls = IsPointerWithinControlsBand(position);
        if (!_context.IsWindowClosing() && _isFullScreen && _controlsVisible)
        {
            ResetAutoHideTimer();
        }
    }

    public void StopAutoHideTimer()
    {
        _autoHideTimer?.Stop();
        _autoHideTimer = null;
    }

    public void CancelForShutdown()
    {
        _transitionRevision++;
        StopAutoHideTimer();
        CancelActiveTransitionWork(cancelCompletion: true, releaseGate: true);
        ClearControlsHideBatch();
        _isTransitioning = false;
        _isEnteringFullScreen = false;
    }

    private static async Task RunTransitionAsync(Func<Task> transition, string operation)
    {
        try
        {
            await transition().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Logger.Log($"FULLSCREEN_TRANSITION_FAIL operation={operation} type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    // A failed toggle lands windowed. Each step is idempotent and runs even when an earlier
    // one throws, so an enter or exit that stopped partway still ends with the window, the
    // chrome and the flags agreeing, and the next toggle starts clean.
    private void SettleWindowedAfterFailedTransition()
    {
        _transitionRevision++;
        CancelActiveTransitionWork(cancelCompletion: false);
        ClearControlsHideBatch();
        _isEnteringFullScreen = false;
        TrySettleStep(ResetPreviewSurfaceVisual, "visual-reset");
        TrySettleStep(HideBackdropScrim, "scrim-reset");
        TrySettleStep(() => SetRestoredChromeOpacityImmediate(1f), "chrome-opacity");
        TrySettleStep(PrepareChromeForOverlay, "chrome-reset");
        TrySettleStep(MoveChromeToWindow, "chrome-move");
        TrySettleStep(() =>
        {
            if (IsInFullScreenPresenter()) _ = RestoreWindowPresenter();
        }, "presenter");
        TrySettleStep(() => RestoreWindowedChrome(
            ShouldShowFlashbackTimeline(),
            ResolveSettingsVisibilityForExit(),
            ResolveStatsVisibilityForExit()), "layout");
        TrySettleStep(CompleteExit, "complete");
        // If Windows kept the FullScreen presenter, report full screen so Esc and F11 retry the exit.
        TrySettleStep(() =>
        {
            if (!IsInFullScreenPresenter()) return;
            _isFullScreen = true;
            UpdateButtonState();
        }, "presenter-check");
    }

    private bool IsInFullScreenPresenter()
        => _context.GetAppWindow().Presenter.Kind == AppWindowPresenterKind.FullScreen;

    private static void TrySettleStep(Action step, string name)
    {
        try
        {
            step();
        }
        catch (Exception ex)
        {
            Logger.Log($"FULLSCREEN_SETTLE_FAIL step={name} type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    // Idempotent: recovery runs it after an enter or exit that moved only some of the chrome.
    private void MoveChromeToWindow()
    {
        _context.FullScreenControlsOverlay.Children.Remove(_context.FlashbackTimelinePanel);
        _context.FlashbackTimelinePanel.Visibility = Visibility.Collapsed;
        _context.FlashbackTimelinePanel.IsHitTestVisible = false;
        AddToRootGridOnce(_context.FlashbackTimelinePanel);
        Canvas.SetZIndex(_context.FlashbackTimelinePanel, 1);

        _context.FullScreenControlsOverlay.Children.Remove(_context.ControlBarBorder);
        _context.ControlBarBorder.Visibility = Visibility.Collapsed;
        _context.FullScreenControlsOverlay.Visibility = Visibility.Collapsed;
        _context.FullScreenControlsOverlay.IsHitTestVisible = false;
        _controlsVisible = false;

        AddToRootGridOnce(_context.ControlBarShadowHost);
        AddToRootGridOnce(_context.ControlBarBorder);
        Canvas.SetZIndex(_context.ControlBarBorder, 2);
    }

    private void AddToRootGridOnce(UIElement element)
    {
        if (!_context.RootGrid.Children.Contains(element))
        {
            _context.RootGrid.Children.Add(element);
        }
    }

    private (double SetPresenterMs, double MoveResizeMs, bool MovedResized, string AfterPresenterBounds) RestoreWindowPresenter()
    {
        var appWindow = _context.GetAppWindow();
        var presenterStart = Stopwatch.GetTimestamp();
        appWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
        var setPresenterMs = Stopwatch.GetElapsedTime(presenterStart).TotalMilliseconds;
        var afterPresenterBounds = $"{appWindow.Position.X},{appWindow.Position.Y},{appWindow.Size.Width}x{appWindow.Size.Height}";

        var moveResizeStart = Stopwatch.GetTimestamp();
        var movedResized = false;
        if (_preFullScreenWasMaximized)
        {
            if (appWindow.Presenter is OverlappedPresenter restoredPresenter &&
                restoredPresenter.State != OverlappedPresenterState.Maximized)
            {
                restoredPresenter.Maximize();
                movedResized = true;
            }
        }
        else if (_preFullScreenBounds.Width > 0 && _preFullScreenBounds.Height > 0 &&
                 (appWindow.Position.X != _preFullScreenBounds.X ||
                  appWindow.Position.Y != _preFullScreenBounds.Y ||
                  appWindow.Size.Width != _preFullScreenBounds.Width ||
                  appWindow.Size.Height != _preFullScreenBounds.Height))
        {
            appWindow.MoveAndResize(_preFullScreenBounds);
            movedResized = true;
        }

        var moveResizeMs = Stopwatch.GetElapsedTime(moveResizeStart).TotalMilliseconds;
        return (setPresenterMs, moveResizeMs, movedResized, afterPresenterBounds);
    }

    private void RestoreWindowedChrome(
        bool showTimeline,
        bool showSettings,
        bool showStats,
        bool enableVideoClip = true)
    {
        if (_context.CustomTitleBar != null)
        {
            _context.CustomTitleBar.Visibility = Visibility.Visible;
        }

        _context.PreviewBorder.Margin = new Thickness(16);
        _context.PreviewShadowHost.Margin = new Thickness(0);
        _context.PreviewShadowHost.CornerRadius = new CornerRadius(6);
        if (enableVideoClip)
        {
            _context.SetFullScreenVideoClipDisabled?.Invoke(false);
        }

        _context.ControlBarBorder.Visibility = Visibility.Visible;
        _context.ControlBarShadowHost.Visibility = Visibility.Visible;
        RestoreWindowedChromeMaterials();
        if (showSettings)
        {
            _context.SettingsOverlayPanel.Visibility = Visibility.Visible;
            _context.SettingsOverlayPanel.IsHitTestVisible = true;
            _context.RestoreSettingsShelfSpacer?.Invoke(true);
        }
        else
        {
            _context.SettingsOverlayPanel.Visibility = Visibility.Collapsed;
            _context.SettingsOverlayPanel.IsHitTestVisible = false;
            _context.RestoreSettingsShelfSpacer?.Invoke(false);
        }

        if (showStats)
        {
            (_context.ShowStatsDockPanelImmediate ?? _context.ShowStatsDockPanel)();
        }
        else
        {
            _context.HideStatsDockPanelImmediate();
        }

        if (showTimeline)
        {
            _context.FlashbackTimelinePanel.Visibility = Visibility.Visible;
            _context.FlashbackTimelinePanel.IsHitTestVisible = true;
        }
        else
        {
            _context.FlashbackTimelinePanel.IsHitTestVisible = false;
        }

        _context.RestoreFlashbackTimelineSpacer?.Invoke();

        _context.RootGrid.Background = new SolidColorBrush(GraphiteCanvasColor);
    }

    internal static bool ResolveRestoredDrawerVisibility(
        bool preFullScreenVisualVisible,
        bool preFullScreenViewModelVisible,
        bool currentViewModelVisible,
        bool currentVisualVisible)
    {
        if (currentViewModelVisible != preFullScreenViewModelVisible)
        {
            return currentViewModelVisible;
        }

        if (currentVisualVisible)
        {
            return true;
        }

        return preFullScreenVisualVisible;
    }

    private bool ResolveSettingsVisibilityForExit()
        => ResolveRestoredDrawerVisibility(
            _preFullScreenSettingsVisible,
            _preFullScreenSettingsViewModelVisible,
            _context.ViewModel.IsSettingsVisible,
            _context.SettingsOverlayPanel.Visibility == Visibility.Visible);

    private bool ResolveStatsVisibilityForExit()
        => ResolveRestoredDrawerVisibility(
            _preFullScreenStatsDockVisible,
            _preFullScreenStatsViewModelVisible,
            _context.ViewModel.IsStatsVisible,
            _context.StatsDockPanel.Visibility == Visibility.Visible);

    private void CompleteEnter()
    {
        _isFullScreen = true;
        _isEnteringFullScreen = false;
        _isTransitioning = false;
        _context.SetFullScreenVideoClipDisabled?.Invoke(true);
        _context.RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
        ReleaseRendererTransitionGate();
        UpdateButtonState();
    }

    private void CompleteExit()
    {
        _isFullScreen = false;
        _isEnteringFullScreen = false;
        _isTransitioning = false;
        _context.SetFullScreenVideoClipDisabled?.Invoke(false);
        ReleaseRendererTransitionGate();
        UpdateButtonState();
        if (_context.PreviewContentGrid.ActualHeight < _context.RootFrameworkElement.ActualHeight - 1.0)
        {
            _context.UpdateVideoContentOverlays();
        }

        _context.VideoShadowHost.Visibility = Visibility.Visible;
        _context.FadeInVideoShadow();
    }

    private void AcquireRendererTransitionGate()
    {
        if (_holdsRendererTransitionGate)
        {
            return;
        }

        _holdsRendererTransitionGate = true;
        _context.SetRendererLayoutTransitionActive?.Invoke(true);
    }

    private void ReleaseRendererTransitionGate()
    {
        if (!_holdsRendererTransitionGate)
        {
            return;
        }

        _holdsRendererTransitionGate = false;
        _context.SetRendererLayoutTransitionActive?.Invoke(false);
    }

    private void ResetPreviewSurfaceVisual()
    {
        ElementCompositionPreview.SetIsTranslationEnabled(_context.PreviewShadowHost, true);
        var visual = ElementCompositionPreview.GetElementVisual(_context.PreviewShadowHost);
        visual.StopAnimation("Scale");
        visual.StopAnimation("Translation");
        visual.Scale = Vector3.One;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        visual.CenterPoint = Vector3.Zero;

        var borderVisual = ElementCompositionPreview.GetElementVisual(_context.PreviewBorder);
        borderVisual.StopAnimation("Scale");
        borderVisual.StopAnimation("Offset");
        borderVisual.Scale = Vector3.One;
        borderVisual.Offset = Vector3.Zero;
        borderVisual.CenterPoint = Vector3.Zero;
    }

    private void PrepareBackdropScrim(float initialOpacity)
    {
        var scrim = _context.FullScreenBackdropScrim;
        if (scrim == null)
        {
            return;
        }

        scrim.Visibility = Visibility.Visible;
        scrim.Opacity = 1.0;
        var visual = ElementCompositionPreview.GetElementVisual(scrim);
        visual.StopAnimation("Opacity");
        visual.Opacity = initialOpacity;
    }

    private void AnimateBackdropScrimOpacity(float fromOpacity, float toOpacity, TimeSpan duration)
    {
        var scrim = _context.FullScreenBackdropScrim;
        if (scrim == null)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(scrim);
        var compositor = visual.Compositor;
        using var easing = compositor.CreateCubicBezierEasingFunction(LiftEaseP1, LiftEaseP2);
        using var anim = compositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(0f, fromOpacity);
        anim.InsertKeyFrame(1f, toOpacity, easing);
        anim.Duration = duration;
        anim.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        visual.StartAnimation("Opacity", anim);
    }

    private void SettleBackdropScrimOpaque()
    {
        var scrim = _context.FullScreenBackdropScrim;
        if (scrim == null)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(scrim);
        visual.StopAnimation("Opacity");
        visual.Opacity = 1f;
        scrim.Visibility = Visibility.Visible;
    }

    private void HideBackdropScrim()
    {
        var scrim = _context.FullScreenBackdropScrim;
        if (scrim == null)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(scrim);
        visual.StopAnimation("Opacity");
        visual.Opacity = 0f;
        scrim.Visibility = Visibility.Collapsed;
    }

    private void SetRestoredChromeOpacityImmediate(float opacity)
    {
        SetElementVisualOpacityImmediate(_context.ControlBarBorder, opacity);
        if (_context.CustomTitleBar != null)
        {
            SetElementVisualOpacityImmediate(_context.CustomTitleBar, opacity);
        }
    }

    private static void SetElementVisualOpacityImmediate(UIElement element, float opacity)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        visual.Opacity = opacity;
    }

    private void CancelActiveTransitionWork(bool cancelCompletion, bool releaseGate = false)
    {
        var cancelLayout = _cancelPendingLayoutWait;
        _cancelPendingLayoutWait = null;
        cancelLayout?.Invoke(cancelCompletion);

        ClearActiveTransitionBatch();

        var cancelTask = _cancelActiveTransitionCompletion;
        _cancelActiveTransitionCompletion = null;
        if (cancelCompletion)
        {
            cancelTask?.Invoke();
        }

        if (releaseGate)
        {
            ReleaseRendererTransitionGate();
        }
    }

    private void ClearActiveTransitionBatch()
    {
        _activeTransitionFailsafe?.Stop();
        _activeTransitionFailsafe = null;
        if (_activeTransitionBatch != null)
        {
            if (_activeTransitionBatchHandler != null)
            {
                _activeTransitionBatch.Completed -= _activeTransitionBatchHandler;
            }

            _activeTransitionBatch.Dispose();
            _activeTransitionBatch = null;
            _activeTransitionBatchHandler = null;
        }
    }

    private void ClearControlsHideBatch()
    {
        if (_controlsHideBatch != null)
        {
            if (_controlsHideBatchHandler != null)
            {
                _controlsHideBatch.Completed -= _controlsHideBatchHandler;
            }

            _controlsHideBatch.Dispose();
            _controlsHideBatch = null;
            _controlsHideBatchHandler = null;
        }
    }

    private PreviewLayoutRect MeasureCurrentFittedVideoRect()
    {
        var grid = _context.PreviewContentGrid;
        var w = grid.ActualWidth;
        var h = grid.ActualHeight;
        if (w <= 0 || h <= 0)
        {
            return default;
        }

        Point origin;
        try
        {
            origin = grid.TransformToVisual(_context.RootElement).TransformPoint(new Point(0, 0));
        }
        catch
        {
            origin = new Point(0, 0);
        }

        var container = new PreviewLayoutRect(origin.X + (w * 0.5), origin.Y + (h * 0.5), w, h);
        return PreviewLayoutFlipMath.ComputeFittedRect(container, _context.ViewModel.SourceWidth, _context.ViewModel.SourceHeight);
    }

    private PreviewLayoutRect ComputeFittedRectInHost(double hostWidth, double hostHeight)
    {
        var container = new PreviewLayoutRect(hostWidth * 0.5, hostHeight * 0.5, hostWidth, hostHeight);
        return PreviewLayoutFlipMath.ComputeFittedRect(container, _context.ViewModel.SourceWidth, _context.ViewModel.SourceHeight);
    }

    private double GetRasterizationScale()
    {
        var scale = _context.RootFrameworkElement.XamlRoot?.RasterizationScale ?? 1.0;
        return double.IsFinite(scale) && scale > 0 ? scale : 1.0;
    }

    private ScreenPointInt GetClientScreenOrigin(AppWindow appWindow)
    {
        var hwnd = _context.GetWindowHandle?.Invoke() ?? IntPtr.Zero;
        if (hwnd != IntPtr.Zero)
        {
            var pt = new NativePoint { X = 0, Y = 0 };
            if (ClientToScreen(hwnd, ref pt))
            {
                return new ScreenPointInt(pt.X, pt.Y);
            }
        }

        return new ScreenPointInt(appWindow.Position.X, appWindow.Position.Y);
    }

    private static ScreenRectInt GetMonitorOuterBounds(AppWindow appWindow)
    {
        var displayArea = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
        var bounds = displayArea.OuterBounds;
        return new ScreenRectInt(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint lpPoint);

    private void HandleFlashbackKeyDown(KeyRoutedEventArgs e)
    {
        if (!_context.ViewModel.IsFlashbackEnabled || _context.FlashbackTimelinePanel.Visibility != Visibility.Visible)
        {
            return;
        }

        if (_context.HandleFlashbackKeyboardCommand(e.Key))
        {
            e.Handled = true;
        }
    }

    private void PrepareChromeForOverlay()
    {
        _context.ResetFlashbackTimelineAnimation();

        _context.ControlBarBorder.Opacity = 1;
        ElementCompositionPreview.SetIsTranslationEnabled(_context.ControlBarBorder, true);
        var controlBarVisual = ElementCompositionPreview.GetElementVisual(_context.ControlBarBorder);
        controlBarVisual.StopAnimation("Translation.Y");
        controlBarVisual.StopAnimation("Opacity");
        controlBarVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        controlBarVisual.Opacity = 1f;
        if (_context.ControlBarBorder.RenderTransform is TranslateTransform controlBarTranslate)
        {
            controlBarTranslate.Y = 0;
        }

        var showTimeline = ShouldShowFlashbackTimeline();
        _context.FlashbackTimelinePanel.Visibility = showTimeline ? Visibility.Visible : Visibility.Collapsed;
        _context.FlashbackTimelinePanel.Height = double.NaN;
        _context.FlashbackTimelinePanel.Opacity = 1;
        _context.FlashbackTimelinePanel.IsHitTestVisible = showTimeline && _context.ViewModel.IsFlashbackEnabled;
        _context.SyncFlashbackTimelineToggle(showTimeline);
    }

    private void ApplyFullScreenChromeMaterials()
    {
        _preFullScreenControlBarBackground ??= _context.ControlBarBorder.Background;
        _preFullScreenFlashbackTimelineBackground ??= _context.FlashbackTimelinePanel.Background;

        _context.ControlBarBorder.Background = new SolidColorBrush(
            Windows.UI.Color.FromArgb(0xF2, 0x13, 0x14, 0x17));
        _context.FlashbackTimelinePanel.Background = new SolidColorBrush(
            Windows.UI.Color.FromArgb(0xF2, 0x13, 0x14, 0x17));
    }

    private void RestoreWindowedChromeMaterials()
    {
        if (_preFullScreenControlBarBackground != null)
        {
            _context.ControlBarBorder.Background = _preFullScreenControlBarBackground;
            _preFullScreenControlBarBackground = null;
        }

        if (_preFullScreenFlashbackTimelineBackground != null)
        {
            _context.FlashbackTimelinePanel.Background = _preFullScreenFlashbackTimelineBackground;
            _preFullScreenFlashbackTimelineBackground = null;
        }
    }

    private bool ShouldShowFlashbackTimeline()
        => _context.ViewModel.IsFlashbackEnabled && _context.ViewModel.IsFlashbackTimelineVisible;

    private void UpdateButtonState()
    {
        if (_isFullScreen)
        {
            _context.FullScreenButtonIcon.Glyph = "\uE73F";
            ToolTipService.SetToolTip(_context.FullScreenButton, "Exit full screen (F11 or Esc)");
            _context.FullScreenMenuItem.Text = "Exit full screen";
            if (_context.FullScreenMenuItem.Icon is FontIcon icon) icon.Glyph = "\uE73F";
        }
        else
        {
            _context.FullScreenButtonIcon.Glyph = "\uE740";
            ToolTipService.SetToolTip(_context.FullScreenButton, "Enter full screen (F11)");
            _context.FullScreenMenuItem.Text = "Full screen";
            if (_context.FullScreenMenuItem.Icon is FontIcon icon) icon.Glyph = "\uE740";
        }
    }

    private void ShowControls()
    {
        if (_controlsVisible) return;
        _controlsVisible = true;
        _context.FullScreenControlsOverlay.IsHitTestVisible = true;

        var visual = ElementCompositionPreview.GetElementVisual(_context.FullScreenControlsOverlay);
        var compositor = visual.Compositor;
        using var easing = compositor.CreateCubicBezierEasingFunction(LiftEaseP1, LiftEaseP2);

        using var translationAnim = compositor.CreateVector3KeyFrameAnimation();
        translationAnim.InsertKeyFrame(1f, Vector3.Zero, easing);
        translationAnim.Duration = TimeSpan.FromMilliseconds(260);

        using var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.InsertKeyFrame(1f, 1f, easing);
        opacityAnim.Duration = TimeSpan.FromMilliseconds(220);

        visual.StartAnimation("Translation", translationAnim);
        visual.StartAnimation("Opacity", opacityAnim);
    }

    private void HideControls()
    {
        if (!_controlsVisible) return;
        if (_pointerOverControls) return;
        _controlsVisible = false;

        var visual = ElementCompositionPreview.GetElementVisual(_context.FullScreenControlsOverlay);
        var compositor = visual.Compositor;
        using var easing = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.4f, 0f), new Vector2(1f, 1f));

        var hideOffset = (float)Math.Max(200, _context.FullScreenControlsOverlay.ActualHeight + 20);

        using var translationAnim = compositor.CreateVector3KeyFrameAnimation();
        translationAnim.InsertKeyFrame(1f, new Vector3(0, hideOffset, 0), easing);
        translationAnim.Duration = TimeSpan.FromMilliseconds(200);

        using var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.InsertKeyFrame(1f, 0f, easing);
        opacityAnim.Duration = TimeSpan.FromMilliseconds(180);

        ClearControlsHideBatch();
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _controlsHideBatch = batch;
        _controlsHideBatchHandler = (_, _) =>
        {
            _context.DispatcherQueue.TryEnqueue(() =>
            {
                ClearControlsHideBatch();
                if (!_controlsVisible)
                {
                    _context.FullScreenControlsOverlay.IsHitTestVisible = false;
                }
            });
        };
        batch.Completed += _controlsHideBatchHandler;
        visual.StartAnimation("Translation", translationAnim);
        visual.StartAnimation("Opacity", opacityAnim);
        batch.End();
    }

    private bool IsPointerWithinControlsBand(
        Point position,
        double? contentHeight = null)
    {
        if (_context.FullScreenControlsOverlay.Visibility != Visibility.Visible)
        {
            return false;
        }

        var height = _context.FullScreenControlsOverlay.ActualHeight;
        if (height <= 0)
        {
            return false;
        }

        var visibleContentHeight = contentHeight ?? _context.RootFrameworkElement.ActualHeight;
        return position.Y >= visibleContentHeight - height - 8;
    }

    private void StartAutoHideTimer()
    {
        if (_autoHideTimer == null)
        {
            _autoHideTimer = _context.DispatcherQueue.CreateTimer();
            _autoHideTimer.Interval = TimeSpan.FromMilliseconds(AutoHideDelayMs);
            _autoHideTimer.IsRepeating = false;
            _autoHideTimer.Tick += (_, _) => HideControls();
        }
        _autoHideTimer.Start();
    }

    private void ResetAutoHideTimer()
    {
        _autoHideTimer?.Stop();
        _autoHideTimer?.Start();
    }
}
