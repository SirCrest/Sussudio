using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Sussudio.Controllers;
using Sussudio.Models;
using Sussudio.Services.Audio;
using Sussudio.Services.Automation;
using Sussudio.Services.Gpu;
using Sussudio.Services.Performance;
using Sussudio.Services.Preview;
using Sussudio.ViewModels;

namespace Sussudio;

// Main window composition root. This partial owns construction, service wiring,
// and XAML-facing adapter glue; feature behavior lives in named controllers.
public sealed partial class MainWindow : Window, IAutomationWindowControl
{
    public MainViewModel ViewModel { get; }
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly WindowAutomationHostLifecycleController _automationHostLifecycleController;
    private NvmlMonitor? _nvmlMonitor;

    // The UI responsiveness probe re-enqueues one Action every 100 ms while perf demand lasts; converting it to the
    // dispatcher's delegate type once keeps that enqueue allocation-free. Only the probe thread touches these two.
    private Action? _telemetryProbeAction;
    private DispatcherQueueHandler? _telemetryProbeHandler;
    private FullScreenController _fullScreenController = null!;
    private WindowShutdownCleanupController _windowShutdownCleanupController = null!;
    private int _wasapiEmergencyCloseStarted;
    private MainWindowPropertyChangedRouter _propertyChangedRouter = null!;
    private FlashbackPropertyChangedController _flashbackPropertyChangedController = null!;
    private FlashbackCommandController _flashbackCommandController = null!;
    private FlashbackExportProgressPresentationController _flashbackExportProgressPresentationController = null!;
    private FlashbackHealthPresentationController _flashbackHealthPresentationController = null!;
    private FlashbackMarkerPresentationController _flashbackMarkerPresentationController = null!;
    private FlashbackPlayheadMotionController _flashbackPlayheadMotionController = null!;
    private FlashbackPlaybackPresentationController _flashbackPlaybackPresentationController = null!;
    private FlashbackPlaybackUiCoordinator _flashbackPlaybackUiCoordinator = null!;
    private FlashbackPollingController _flashbackPollingController = null!;
    private FlashbackScrubInteractionController _flashbackScrubInteractionController = null!;
    private FlashbackSettingsBindingController _flashbackSettingsBindingController = null!;
    private FlashbackTimelineController _flashbackTimelineController = null!;
    private FlashbackFilmstripController _flashbackFilmstripController = null!;
    private PreviewLayoutMotionController _previewLayoutMotionController = null!;

    public MainWindow()
    {
        InitializeComponent();

        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        ViewModel = new MainViewModel();
        WasapiWorkerQuarantine.EmergencyCloseRequested += WasapiWorkerQuarantine_EmergencyCloseRequested;
        InitializeWindowCloseRequestController();
        ViewModel.StatsSectionVisibilityHandler = SetStatsSectionVisible;
        ViewModel.FrameTimeOverlayVisibilityHandler = SetFrameTimeOverlayVisible;
        InitializeWindowTitleController();
        ApplyWindowTitle();
        _nvmlMonitor = new NvmlMonitor();
        TelemetrySensors.Configure(TryEnqueueTelemetryProbe, new NvmlDemandSensor(_nvmlMonitor));
        _automationHostLifecycleController = new WindowAutomationHostLifecycleController(
            ViewModel,
            GetPreviewRuntimeSnapshotAsync,
            this);
        InitializePreviewReinitTransitionController();
        InitializePreviewRendererHostController();
        InitializePreviewLayoutMotionController();
        InitializeStatsOverlayCompositionController();
        InitializeWindowShutdownCleanupController();

        var appWindow = InitializeNativeShellWindow();
        SetTitleBar(CustomTitleBar);
        appWindow.Changed += StatsWindowVisibility_Changed;
        Activated += StatsWindow_Activated;
        RegisterCloseLifecycle(appWindow);
        InitializeShellControllers();

        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        ViewModel.PreviewStartRequested += ViewModel_PreviewStartRequested;
        ViewModel.PreviewStartFailed += ViewModel_PreviewStartFailed;
        ViewModel.PreviewStopRequested += ViewModel_PreviewStopRequested;
        ViewModel.PreviewReinitRequested += ViewModel_PreviewReinitRequested;
        ViewModel.PreviewRendererStopRequested += ViewModel_PreviewRendererStopRequested;

        SetupBindings();
        SetupButtonHoverAnimations();
        SetupControlBarShadow();

        // Allow Esc to exit full-screen mode.
        ((FrameworkElement)Content).KeyDown += OnContentKeyDown;

        InitializeFullScreenController();

        // Reveal the full-screen control overlay when the pointer enters the bottom edge.
        ((UIElement)Content).PointerMoved += OnFullScreenPointerActivity;
        FullScreenControlsOverlay.PointerEntered += OnFullScreenControlsPointerEntered;
        FullScreenControlsOverlay.PointerExited += OnFullScreenControlsPointerExited;

        PrepareLaunchEntranceInitialState();
        ApplyShellElevation();

        // Defer initial device discovery until Loaded so XAML controls are fully initialized.
        var mainContent = (FrameworkElement)this.Content;
        mainContent.Loaded += MainWindow_Loaded;
        mainContent.SizeChanged += MainWindow_SizeChanged;
        Closed += MainWindow_Closed;
    }

    // Phased controller initialization and property-change routing for the
    // MainWindow composition root. Keep these groups ordered by runtime surface
    // so startup wiring stays auditable.
    private void InitializeShellControllers()
    {
        InitializeWindowAutomationControllers();
        InitializeFlashbackControllers();
        InitializeShellPresentationControllers();
        InitializePreviewControllers();
        InitializeRecordingControllers();
        InitializeLaunchAndStatusControllers();
        InitializePreviewActionControllers();
        InitializeAudioControllers();
        InitializeResponsiveShellLayoutController();
        InitializeCaptureControllers();
        InitializeOutputControllers();
        InitializePreviewScreenshotController();
        InitializeMainWindowPropertyChangedRouter();
    }

    private void InitializeWindowAutomationControllers()
    {
        InitializeWindowAutomationController();
        InitializeWindowScreenshotController();
    }

    private void InitializeFlashbackControllers()
    {
        InitializeFlashbackPollingController();
        InitializeFlashbackScrubInteractionController();
        InitializeFlashbackPlayheadMotionController();
        InitializeFlashbackFilmstripController();
        InitializeFlashbackTimelineController();
        InitializeFlashbackSettingsBindingController();
        InitializeFlashbackCommandController();
        InitializeFlashbackMarkerPresentationController();
        InitializeFlashbackPlaybackPresentationController();
        InitializeFlashbackPlaybackUiCoordinator();
        InitializeFlashbackExportProgressPresentationController();
        InitializeFlashbackHealthPresentationController();
        InitializeFlashbackPropertyChangedController();
    }

    private void InitializeShellPresentationControllers()
    {
        InitializeSettingsShelfController();
        InitializeSplashLoadingPhraseController();
        InitializeControlBarAnimationController();
        InitializeShellElevationController();
        InitializeShellPropertyChangedController();
    }

    private void InitializePreviewControllers()
    {
        InitializePreviewResizeTelemetryController();
        InitializePreviewSurfacePresentationController();
        InitializePreviewStartupSessionController();
        InitializePreviewLifecycleEventController();
        InitializePreviewRuntimeSnapshotSamplingController();
        InitializePreviewStartupOverlayController();
        InitializePreviewFadeInController();
        InitializePreviewTransitionAnimationController();
        InitializePreviewButtonPresentationController();
    }

    private void InitializeRecordingControllers()
    {
        InitializeRecordingButtonChromeController();
        InitializeRecordingStatePresentationController();
        InitializeRecordingButtonActionController();
    }

    private void InitializeLaunchAndStatusControllers()
    {
        InitializeLaunchEntranceAnimationController();
        InitializeLaunchStartupController();
        InitializeLiveSignalInfoController();
        InitializeStatusStripPresentationController();
        InitializeNoticesDrawerController();
    }

    private void InitializePreviewActionControllers()
    {
        InitializePreviewAudioFadeController();
        InitializePreviewButtonActionController();
    }

    private void InitializeAudioControllers()
    {
        InitializeMicrophoneControlsController();
        InitializeAudioControlBindingController();
        InitializeAudioControlPresentationController();
    }

    private void InitializeCaptureControllers()
    {
        InitializeCaptureSelectionBindingController();
        InitializeCaptureDeviceActionController();
        InitializeCaptureOptionPresentationController();
        InitializeCaptureOptionBindingController();
    }

    private void InitializeOutputControllers()
        => InitializeOutputPathController();

    private void InitializeMainWindowPropertyChangedRouter()
    {
        _propertyChangedRouter = new MainWindowPropertyChangedRouter(new MainWindowPropertyChangedRouterContext
        {
            TryHandleCaptureSelection = propertyName => _captureSelectionBindingController.TryHandlePropertyChanged(propertyName),
            TryHandleStatusStrip = TryHandleStatusStripPropertyChanged,
            TryHandlePreviewAsync = propertyName => _previewLifecycleEventController.TryHandlePropertyChangedAsync(propertyName),
            TryHandleRecording = propertyName => _recordingStatePresentationController.TryHandlePropertyChanged(propertyName),
            TryHandleOutput = propertyName => _outputPathController.TryHandlePropertyChanged(propertyName),
            TryHandleCaptureOption = propertyName => _captureOptionBindingController.TryHandlePropertyChanged(propertyName),
            TryHandleAudio = propertyName => _audioControlPresentationController.TryHandlePropertyChanged(propertyName),
            TryHandleShell = propertyName => _shellPropertyChangedController.TryHandlePropertyChanged(propertyName),
            TryHandleLiveSignal = propertyName => _liveSignalInfoController.TryHandlePropertyChanged(
                propertyName,
                ViewModel.LiveResolution,
                ViewModel.LiveFrameRate,
                ViewModel.LivePixelFormat),
            TryHandleFlashback = propertyName => _flashbackPropertyChangedController.TryHandlePropertyChanged(propertyName)
        });
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var propertyName = e.PropertyName;
        if (string.Equals(propertyName, nameof(MainViewModel.IsPreviewing), StringComparison.Ordinal) ||
            string.Equals(propertyName, nameof(MainViewModel.IsPreviewReinitializing), StringComparison.Ordinal))
        {
            _ = RunUiEventHandlerAsync(
                () => HandleViewModelPropertyChangedAsync(e),
                $"ViewModel_PropertyChanged:{propertyName}");
            return;
        }

        try
        {
            _propertyChangedRouter.RouteSync(propertyName);
        }
        catch (Exception ex)
        {
            var operationName = $"ViewModel_PropertyChanged:{propertyName}";
            Logger.Log($"UI_EVENT_HANDLER_FAIL op='{operationName}' type={ex.GetType().Name} msg='{ex.Message}'");
            Logger.LogException(ex);
            ViewModel.StatusText = StatusMessages.OperationFailed(operationName, ex.Message);
        }
    }

    private Task HandleViewModelPropertyChangedAsync(PropertyChangedEventArgs e)
        => _propertyChangedRouter.RouteAsync(e.PropertyName);

    // XAML-facing Flashback interaction adapter. Behavior lives in focused controllers.
    private void InitializeFlashbackCommandController()
    {
        _flashbackCommandController = new FlashbackCommandController(new FlashbackCommandControllerContext
        {
            ViewModel = ViewModel,
            FlashbackEnabledToggle = FlashbackEnabledToggle,
            RunUiEventHandlerAsync = RunUiEventHandlerAsync
        });
    }

    private void FlashbackInButton_Click(object sender, RoutedEventArgs e)
        => _flashbackCommandController.SetInPointAtPlayhead();

    private void FlashbackOutButton_Click(object sender, RoutedEventArgs e)
        => _flashbackCommandController.SetOutPointAtPlayhead();

    private void FlashbackClearButton_Click(object sender, RoutedEventArgs e)
        => _flashbackCommandController.ClearInOutPoints();

    private void FlashbackPlayPauseButton_Click(object sender, RoutedEventArgs e)
        => _flashbackCommandController.TogglePlayPause();

    private void FlashbackGoLiveButton_Click(object sender, RoutedEventArgs e)
        => _flashbackCommandController.GoLive();

    private void FlashbackNudgeBackButton_Click(object sender, RoutedEventArgs e)
        => _flashbackCommandController.NudgeBackward();

    private void FlashbackNudgeForwardButton_Click(object sender, RoutedEventArgs e)
        => _flashbackCommandController.NudgeForward();

    private void FlashbackExportButton_Click(object sender, RoutedEventArgs e)
        => _flashbackCommandController.Export(nameof(FlashbackExportButton_Click));

    private void FlashbackSaveLast5mButton_Click(object sender, RoutedEventArgs e)
        => _flashbackCommandController.SaveLast5m(nameof(FlashbackSaveLast5mButton_Click));

    private void FlashbackEnabledToggle_Toggled(object sender, RoutedEventArgs e)
        => _flashbackCommandController.ToggleEnabled(nameof(FlashbackEnabledToggle_Toggled));

    private void FlashbackApplyButton_Click(object sender, RoutedEventArgs e)
        => _flashbackCommandController.ApplySettings(nameof(FlashbackApplyButton_Click));

    private void InitializeFlashbackPollingController()
    {
        _flashbackPollingController = new FlashbackPollingController(new FlashbackPollingControllerContext
        {
            DispatcherQueue = _dispatcherQueue,
            ViewModel = ViewModel,
            IsWindowClosing = () => _isWindowClosing,
        });
    }

    private void StopFlashbackStatusPolling()
    {
        _flashbackPollingController.StopStatusPolling();
        StopFlashbackPlayheadAnchorTimer();
    }

    // XAML-facing Flashback playhead motion adapter.
    private void InitializeFlashbackPlayheadMotionController()
    {
        _flashbackPlayheadMotionController = new FlashbackPlayheadMotionController(new FlashbackPlayheadMotionControllerContext
        {
            ViewModel = ViewModel,
            DispatcherQueue = _dispatcherQueue,
            IsWindowClosing = () => _isWindowClosing,
            IsScrubbing = () => _flashbackScrubInteractionController.IsScrubbing,
            ScrubArea = FlashbackScrubArea,
            Playhead = FlashbackPlayhead,
            PlayheadHandle = FlashbackPlayheadHandle,
            PlayheadTimeBorder = FlashbackPlayheadTimeBorder,
            ResolveDisplaySpan = filled => _flashbackFilmstripController.GetDisplaySpan(filled),
        });
    }

    private void StopFlashbackPlayheadAnchorTimer()
        => _flashbackPlayheadMotionController.StopPlayheadAnchorTimer();

    // XAML-facing Flashback pointer scrub adapter.
    private void InitializeFlashbackScrubInteractionController()
    {
        _flashbackScrubInteractionController = new FlashbackScrubInteractionController(new FlashbackScrubInteractionControllerContext
        {
            ViewModel = ViewModel,
            ScrubArea = FlashbackScrubArea,
            PositionMagneticPlayhead = (x, trackWidth) => _flashbackPlayheadMotionController.PositionMagneticPlayhead(x, trackWidth),
            RefreshPlayheadMotion = reason => _flashbackPlayheadMotionController.RefreshPlayheadMotion(reason),
            DispatcherQueue = DispatcherQueue,
            GetTimestamp = System.Diagnostics.Stopwatch.GetTimestamp,
            HideHoverPreview = () => _flashbackFilmstripController.HideHoverPreview(),
            ResolveDisplaySpan = filled => _flashbackFilmstripController.GetDisplaySpan(filled),
        });
    }

    private void FlashbackScrubArea_PointerPressed(object sender, PointerRoutedEventArgs e)
        => _flashbackScrubInteractionController.PointerPressed(sender as UIElement, e);

    private void FlashbackScrubArea_PointerMoved(object sender, PointerRoutedEventArgs e)
        => _flashbackScrubInteractionController.PointerMoved(sender as UIElement, e);

    private void FlashbackScrubArea_PointerReleased(object sender, PointerRoutedEventArgs e)
        => _flashbackScrubInteractionController.PointerReleased(sender as UIElement, e);

    private void FlashbackScrubArea_PointerCanceled(object sender, PointerRoutedEventArgs e)
        => _flashbackScrubInteractionController.PointerCanceled(sender as UIElement, e);

    private void FlashbackScrubArea_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        => _flashbackScrubInteractionController.PointerCaptureLost(sender as UIElement, e);

    private void InitializeFlashbackSettingsBindingController()
    {
        _flashbackSettingsBindingController = new FlashbackSettingsBindingController(new FlashbackSettingsBindingControllerContext
        {
            ViewModel = ViewModel,
            FlashbackEnabledToggle = FlashbackEnabledToggle,
            FlashbackGpuDecodeToggle = FlashbackGpuDecodeToggle,
            FlashbackBufferDurationCombo = FlashbackBufferDurationCombo,
            ApplyFlashbackTimelineLockout = () => _flashbackTimelineController.ApplyLockout()
        });
    }

    private void ApplyInitialFlashbackSettings()
        => _flashbackSettingsBindingController.ApplyInitialSettings();

    private void AttachFlashbackSettingsBindings()
        => _flashbackSettingsBindingController.AttachBindings();

    private void FlashbackBufferDurationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel == null || _flashbackSettingsBindingController == null)
        {
            return;
        }

        _flashbackSettingsBindingController.HandleBufferDurationSelectionChanged();
    }

    private void InitializeFlashbackFilmstripController()
    {
        _flashbackFilmstripController = new FlashbackFilmstripController(new FlashbackFilmstripControllerContext
        {
            ViewModel = ViewModel,
            TrackClipHost = FlashbackTrackClipHost,
            FilmstripGrid = FlashbackFilmstripGrid,
            TimeRulerCanvas = FlashbackTimeRulerCanvas,
            EmptyTrackHint = FlashbackEmptyTrackHint,
            ScrubArea = FlashbackScrubArea,
            HoverLine = FlashbackHoverLine,
            HoverTimeBorder = FlashbackHoverTimeBorder,
            HoverTimeText = FlashbackHoverTimeText,
            ClipHeaderChip = FlashbackClipHeaderChip,
            ClipHeaderText = FlashbackClipHeaderText,
            IsScrubbing = () => _flashbackScrubInteractionController.IsScrubbing,
        });
        _flashbackFilmstripController.Attach();
    }

    private void InitializeFlashbackTimelineController()
    {
        _flashbackTimelineController = new FlashbackTimelineController(new FlashbackTimelineControllerContext
        {
            ViewModel = ViewModel,
            DispatcherQueue = _dispatcherQueue,
            FlashbackToggle = FlashbackToggle,
            FlashbackTimelinePanel = FlashbackTimelinePanel,
            FlashbackTimelineSpacer = FlashbackTimelineSpacer,
            PreviewLayoutMotion = _previewLayoutMotionController,
            IsFullScreen = () => _fullScreenController?.IsFullScreenOrEntering ?? false,
            FlashbackTrackBackground = FlashbackTrackBackground,
            FlashbackScrubArea = FlashbackScrubArea,
            FlashbackPlayhead = FlashbackPlayhead,
            SnapPlayheadOnNextOpen = () => _flashbackPlayheadMotionController.RequestSnapOnNextUpdate(),
            StartStatusPolling = () => _flashbackPollingController.StartStatusPolling(),
            StopStatusPolling = StopFlashbackStatusPolling,
            ClearScrubInteraction = () => _flashbackScrubInteractionController.ClearForLockout(),
            RefreshFilmstrip = () => _flashbackFilmstripController.Refresh(force: true),
        });
    }

    private void FlashbackToggle_Checked(object sender, RoutedEventArgs e)
        => _flashbackTimelineController.OnToggleChecked();

    private void FlashbackToggle_Unchecked(object sender, RoutedEventArgs e)
        => _flashbackTimelineController.OnToggleUnchecked();

    private void InitializeFlashbackMarkerPresentationController()
    {
        _flashbackMarkerPresentationController = new FlashbackMarkerPresentationController(new FlashbackMarkerPresentationControllerContext
        {
            ScrubArea = FlashbackScrubArea,
            InPointMarker = FlashbackInPointMarker,
            OutPointMarker = FlashbackOutPointMarker,
            SelectionRegion = FlashbackSelectionRegion,
            RangeRulerBar = FlashbackRangeRulerBar,
            DimLeftOverlay = FlashbackDimLeftOverlay,
            DimRightOverlay = FlashbackDimRightOverlay,
            SelectionDurationPill = FlashbackSelectionDurationPill,
            SelectionDurationText = FlashbackSelectionDurationText,
            ClearButton = FlashbackClearButton,
            ExportButton = FlashbackExportButton,
            ResolveDisplaySpan = filled => _flashbackFilmstripController.GetDisplaySpan(filled),
        });
    }

    private void UpdateFlashbackMarkers()
        => _flashbackMarkerPresentationController.UpdateMarkers(
            ViewModel.FlashbackBufferFilledDuration,
            ViewModel.FlashbackInPoint,
            ViewModel.FlashbackOutPoint);

    private void InitializeFlashbackPlaybackPresentationController()
    {
        _flashbackPlaybackPresentationController = new FlashbackPlaybackPresentationController(new FlashbackPlaybackPresentationControllerContext
        {
            PlayPauseIcon = FlashbackPlayPauseIcon,
            GoLiveButton = FlashbackGoLiveButton,
            BufferDurationText = FlashbackBufferDurationText,
            PlayheadTimeText = FlashbackPlayheadTimeText,
            PlayheadTimeBorder = FlashbackPlayheadTimeBorder,
            GetConfiguredBufferDuration = () => TimeSpan.FromMinutes(Math.Max(1, ViewModel.FlashbackBufferMinutes)),
        });
    }

    private void InitializeFlashbackPlaybackUiCoordinator()
    {
        _flashbackPlaybackUiCoordinator = new FlashbackPlaybackUiCoordinator(new FlashbackPlaybackUiCoordinatorContext
        {
            ViewModel = ViewModel,
            ApplyTrackSize = _flashbackTimelineController.ApplyTrackSize,
            ApplyFilmstripSize = _flashbackFilmstripController.HandleTrackSizeChanged,
            RefreshFilmstrip = () => _flashbackFilmstripController.Refresh(),
            RequestPlayheadSnapOnNextUpdate = () => _flashbackPlayheadMotionController.RequestSnapOnNextUpdate(),
            UpdateMarkers = UpdateFlashbackMarkers,
            RefreshPlayheadMotion = reason => _flashbackPlayheadMotionController.RefreshPlayheadMotion(reason),
            IsScrubbing = () => _flashbackScrubInteractionController.IsScrubbing,
            StartPlaybackPolling = () => _flashbackPollingController.StartPlaybackPolling(),
            StopPlaybackPolling = () => _flashbackPollingController.StopPlaybackPolling(),
            PlaybackPresentation = _flashbackPlaybackPresentationController,
        });
    }

    private void FlashbackTrack_SizeChanged(object sender, SizeChangedEventArgs e)
        => _flashbackPlaybackUiCoordinator.HandleTrackSizeChanged(e.NewSize.Width, e.NewSize.Height);

    private void UpdateFlashbackStateUI()
        => _flashbackPlaybackUiCoordinator.UpdateState();

    private void UpdateFlashbackPositionUI()
        => _flashbackPlaybackUiCoordinator.UpdatePosition();

    private void UpdateFlashbackBufferPresentation()
        => _flashbackPlaybackUiCoordinator.UpdateBufferPresentation();

    private void InitializeFlashbackExportProgressPresentationController()
    {
        _flashbackExportProgressPresentationController = new FlashbackExportProgressPresentationController(
            new FlashbackExportProgressPresentationControllerContext
            {
                FlashbackExportProgressBar = FlashbackExportProgressBar,
            });
    }

    private void InitializeFlashbackPropertyChangedController()
    {
        _flashbackPropertyChangedController = new FlashbackPropertyChangedController(new FlashbackPropertyChangedControllerContext
        {
            IsTimelineVisible = () => ViewModel.IsFlashbackTimelineVisible,
            GetExportProgress = () => ViewModel.FlashbackExportProgress,
            IsExporting = () => ViewModel.IsFlashbackExporting,
            ApplyTimelineVisibility = show => _flashbackTimelineController.ApplyVisibility(show),
            ApplyTimelineLockout = () => _flashbackTimelineController.ApplyLockout(),
            SyncEnabledSetting = () => _flashbackSettingsBindingController.SyncEnabledToggle(),
            RefreshStatusStripBitrate = () => _statusStripPresentationController.RefreshIdleBitrateSlot(
                ViewModel.IsRecording,
                ViewModel.IsFlashbackEnabled,
                ViewModel.FlashbackBitrateInfo,
                ViewModel.RecordingBitrateInfo),
            UpdateFlashbackKeepAliveHint = UpdateFlashbackKeepAliveHint,
            UpdateState = UpdateFlashbackStateUI,
            UpdateBuffer = UpdateFlashbackBufferPresentation,
            UpdatePlaybackPosition = UpdateFlashbackPositionUI,
            UpdateRangeMarkers = UpdateFlashbackMarkers,
            UpdateExportProgress = progress => _flashbackExportProgressPresentationController.UpdateProgress(progress),
            UpdateExportingPresentation = isExporting => _flashbackExportProgressPresentationController.UpdateExporting(isExporting),
            SyncGpuDecodeSetting = () => _flashbackSettingsBindingController.SyncGpuDecodeToggle(),
            SyncBufferDurationSetting = () => _flashbackSettingsBindingController.SyncBufferDurationSelection(),
            UpdateHealthMessage = UpdateFlashbackHealthPresentation
        });
    }

    private void InitializeFlashbackHealthPresentationController()
    {
        _flashbackHealthPresentationController = new FlashbackHealthPresentationController(
            new FlashbackHealthPresentationControllerContext
            {
                FlashbackHealthInfoBar = FlashbackHealthInfoBar,
                FlashbackHealthRestartButton = FlashbackHealthRestartButton,
            });
    }

    private void UpdateFlashbackHealthPresentation()
        => _flashbackHealthPresentationController.UpdateMessage(ViewModel.FlashbackHealthMessage);

    private void FlashbackHealthRestartButton_Click(object sender, RoutedEventArgs e)
        => _flashbackCommandController.ApplySettings(nameof(FlashbackHealthRestartButton_Click));

    private void InitializeWindowShutdownCleanupController()
    {
        _windowShutdownCleanupController = new WindowShutdownCleanupController(new WindowShutdownCleanupControllerContext
        {
            LifecycleController = _windowCloseLifecycleController,
            IsRecording = () => ViewModel.IsRecording,
            IsPreviewing = () => ViewModel.IsPreviewing,
            CancelNativeShellRevealAfterFirstFrame = CancelNativeShellRevealAfterFirstFrame,
            CompleteWindowCloseRequest = () => CompleteWindowCloseRequest(),
            DetachMeterActivationHandlers = DetachMeterActivationHandlers,
            StopTimers = StopShutdownTimers,
            StopTelemetrySensors = TelemetrySensors.Shutdown,
            StopStatsOverlay = StopStatsOverlayForShutdown,
            StopRecordingVisuals = StopRecordingVisualsForShutdown,
            DetachMainContentSizeChanged = DetachMainContentSizeChanged,
            DetachViewModelEventHandlers = DetachViewModelEventHandlers,
            StopPreviewForShutdown = StopPreviewForShutdown,
            ResetPreviewStartupTracking = () => ResetPreviewStartupTracking(),
            StopRecordingAfterClosedBestEffortAsync = () => _windowCloseRecordingFinalizationController.StopAfterClosedBestEffortAsync(
                ViewModel,
                Content as FrameworkElement),
            DisposeAutomationHostAsync = () => _automationHostLifecycleController.DisposeAsync(),
            DisposeNvmlMonitor = () => _nvmlMonitor?.Dispose(),
            DisposeViewModelAsync = ViewModel.DisposeAsync
        });
    }

    // Non-blocking by contract: TryEnqueue only queues. Called from the telemetry probe thread, one probe at a time.
    private bool TryEnqueueTelemetryProbe(Action probe)
    {
        if (!ReferenceEquals(_telemetryProbeAction, probe))
        {
            _telemetryProbeHandler = new DispatcherQueueHandler(probe);
            _telemetryProbeAction = probe;
        }

        return _dispatcherQueue.TryEnqueue(_telemetryProbeHandler!);
    }

    private async void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        try
        {
            await _windowShutdownCleanupController.RunAsync();
        }
        catch (Exception ex)
        {
            Logger.LogException(ex);
        }
        finally
        {
            _noticesDrawerController?.Dispose();
            WasapiWorkerQuarantine.EmergencyCloseRequested -= WasapiWorkerQuarantine_EmergencyCloseRequested;
        }
    }

    private void WasapiWorkerQuarantine_EmergencyCloseRequested(
        object? sender,
        WasapiWorkerQuarantinedEventArgs args)
    {
        if (Interlocked.CompareExchange(ref _wasapiEmergencyCloseStarted, 1, 0) != 0)
        {
            return;
        }

        _dispatcherQueue.TryEnqueue(() => _ = RunWasapiEmergencyCloseAsync(args));
    }

    private async Task RunWasapiEmergencyCloseAsync(WasapiWorkerQuarantinedEventArgs args)
    {
        var audioPath = args.Role == WasapiWorkerRole.Playback ? "Audio monitoring" : "Audio capture";
        var message =
            $"{audioPath} did not shut down cleanly, so Sussudio needs to close before audio resources can be reused. " +
            "Any recording in progress is being saved now. Select Close now to exit immediately, or Sussudio will close automatically in 10 seconds.";
        ViewModel.StatusText = StatusMessages.AudioShutdownTimedOut;

        Task emergencyCleanup;
        try
        {
            emergencyCleanup = ViewModel.StopRecordingForEmergencyAsync();
        }
        catch (Exception ex)
        {
            Logger.Log($"WASAPI_EMERGENCY_RECORDING_CLEANUP_START_FAILED error='{ex.Message}'");
            emergencyCleanup = Task.CompletedTask;
        }

        var countdown = Task.Delay(TimeSpan.FromSeconds(10));
        ContentDialog? dialog = null;
        Task? acknowledgment = null;
        if (Content is FrameworkElement root && root.XamlRoot != null)
        {
            dialog = new ContentDialog
            {
                XamlRoot = root.XamlRoot,
                Title = "Sussudio needs to close",
                Content = message,
                CloseButtonText = "Close now",
            };
            acknowledgment = dialog.ShowAsync().AsTask();
        }

        await Task.WhenAny(acknowledgment ?? countdown, countdown);
        if (dialog != null && acknowledgment != null && !acknowledgment.IsCompleted)
        {
            dialog.Hide();
        }

        if (!emergencyCleanup.IsCompleted)
        {
            ViewModel.MarkRecordingFinalizationUnresolved(
                $"Recording cleanup was interrupted after {args.TimeoutEvent}; Sussudio closed to quarantine an unsafe audio worker.");
        }
        else
        {
            try
            {
                await emergencyCleanup;
            }
            catch (Exception ex)
            {
                ViewModel.MarkRecordingFinalizationUnresolved(
                    $"Emergency recording cleanup failed after {args.TimeoutEvent}: {ex.Message}");
            }
        }

        Logger.LogFatalBreadcrumb(
            $"WASAPI_WORKER_QUARANTINE_PROCESS_EXIT role={args.Role.ToString().ToLowerInvariant()} timeout_event={args.TimeoutEvent}");
        await Logger.ShutdownAsync(TimeSpan.FromSeconds(1));
        Environment.Exit(1);
    }

    private void DetachMeterActivationHandlers()
    {
        ViewModel.AudioMeterActivated -= EnsureAudioMeterTimerRunning;
        ViewModel.MicrophoneMeterActivated -= EnsureAudioMeterTimerRunning;
    }

    private void StopShutdownTimers()
    {
        StopAudioMeterTimer();
        StopLiveSignalInfoTimers();
        StopFullScreenAutoHideTimer();
        StopFlashbackStatusPolling();
        _splashLoadingPhraseController?.Stop();
        _flashbackScrubInteractionController?.ClearForLockout();
    }

    private void StopStatsOverlayForShutdown()
    {
        AppWindow.Changed -= StatsWindowVisibility_Changed;
        Activated -= StatsWindow_Activated;
        DetachStatsOverlayToggleBindings();
        StopStatsDockPolling();
        HideStatsDockPanel(immediate: true);
        _statsOverlayCompositionController.Dispose();
    }

    private void StopRecordingVisualsForShutdown()
    {
        StopMicMeterRowAnimation();
        RecordingGlowBorder.Opacity = 0;
    }

    private void DetachMainContentSizeChanged()
    {
        if (Content is FrameworkElement mainContent)
        {
            mainContent.SizeChanged -= MainWindow_SizeChanged;
        }
    }

    private void DetachViewModelEventHandlers()
    {
        ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        ViewModel.PreviewStartRequested -= ViewModel_PreviewStartRequested;
        ViewModel.PreviewStartFailed -= ViewModel_PreviewStartFailed;
        ViewModel.PreviewStopRequested -= ViewModel_PreviewStopRequested;
        ViewModel.PreviewReinitRequested -= ViewModel_PreviewReinitRequested;
    }

    private AudioControlBindingController _audioControlBindingController = null!;
    private AudioControlPresentationController _audioControlPresentationController = null!;
    private AudioMeterController _audioMeterController = null!;
    private MicrophoneControlsController _microphoneControlsController = null!;
    private RecordingButtonActionController _recordingButtonActionController = null!;
    private RecordingButtonChromeController _recordingButtonChromeController = null!;
    private RecordingStatePresentationController _recordingStatePresentationController = null!;
    private CaptureDeviceActionController _captureDeviceActionController = null!;
    private OutputPathController _outputPathController = null!;
    private PreviewScreenshotController _previewScreenshotController = null!;
    private CaptureSelectionBindingController _captureSelectionBindingController = null!;
    private CaptureOptionBindingController _captureOptionBindingController = null!;
    private CaptureOptionPresentationController _captureOptionPresentationController = null!;

    private void InitializeAudioControlBindingController()
    {
        _audioControlBindingController = new AudioControlBindingController(new AudioControlBindingControllerContext
        {
            ViewModel = ViewModel,
            AudioRecordToggle = AudioRecordToggle,
            AudioPreviewToggle = AudioPreviewToggle,
            PreviewVolumeSlider = PreviewVolumeSlider,
            PreviewVolumeLabel = PreviewVolumeLabel,
            CustomAudioToggle = CustomAudioToggle,
            MicrophoneToggle = MicrophoneToggle,
            AudioInputComboBox = AudioInputComboBox,
            MicrophoneComboBox = MicrophoneComboBox,
            DeviceAudioModeToggle = DeviceAudioModeToggle,
            AnalogAudioGainSlider = AnalogAudioGainSlider,
            AnalogAudioGainValueTextBlock = AnalogAudioGainValueTextBlock,
            AudioMeterTrack = AudioMeterTrack,
            MicMeterTrack = MicMeterTrack,
            InitializeAudioMeterBrushes = InitializeAudioMeterBrushes,
            EnsureAudioMeterTimerRunning = EnsureAudioMeterTimerRunning,
            SetAudioMeterMonitoringState = SetAudioMeterMonitoringState,
            PrimePreviewAudioFadeIn = PrimePreviewAudioFadeIn,
            SetupMicrophoneVolumeBindings = SetupMicrophoneVolumeBindings,
            ApplyInitialMicrophoneControlsVisibility = ApplyInitialMicrophoneControlsVisibility,
            ApplyDeviceAudioControlState = ApplyDeviceAudioControlState,
            AnimateAudioMeterTick = AnimateAudioMeterTick
        });
    }

    private void AttachAudioMeterActivationBindings()
    {
        _audioControlBindingController.AttachAudioMeterActivationBindings();
    }

    private void ApplyInitialAudioControlBindings()
        => _audioControlBindingController.ApplyInitialAudioControlBindings();

    private void AttachAudioSelectionBindings()
        => _audioControlBindingController.AttachAudioSelectionBindings();

    private void AttachAudioRecordPreviewToggleBindings()
        => _audioControlBindingController.AttachAudioRecordPreviewToggleBindings();

    private void AttachAudioInputToggleBindings()
        => _audioControlBindingController.AttachAudioInputToggleBindings();

    private void AttachDeviceAudioGainAndMeterBindings()
        => _audioControlBindingController.AttachDeviceAudioGainAndMeterBindings();

    private void InitializeAudioControlPresentationController()
    {
        _audioControlPresentationController = new AudioControlPresentationController(new AudioControlPresentationControllerContext
        {
            ViewModel = ViewModel,
            CustomAudioToggle = CustomAudioToggle,
            AudioInputComboBox = AudioInputComboBox,
            MicrophoneToggle = MicrophoneToggle,
            MicrophoneComboBox = MicrophoneComboBox,
            AudioRecordToggle = AudioRecordToggle,
            AudioPreviewToggle = AudioPreviewToggle,
            PreviewVolumeSlider = PreviewVolumeSlider,
            PreviewVolumeLabel = PreviewVolumeLabel,
            ApplyPreviewVolumePresentation = _audioControlBindingController.ApplyPreviewVolumePresentation,
            SetAudioMeterMonitoringState = SetAudioMeterMonitoringState,
            AnimateAudioMeterDisabled = AnimateAudioMeterDisabled,
            UpdateMicrophoneControlsVisibility = UpdateMicrophoneControlsVisibility,
            SyncMicrophoneVolumeControls = SyncMicrophoneVolumeControls
        });
    }

    private void InitializeAudioMeterBrushes()
    {
        _audioMeterController = new AudioMeterController(new AudioMeterControllerContext
        {
            DispatcherQueue = _dispatcherQueue,
            ViewModel = ViewModel,
            AudioMeterTrack = AudioMeterTrack,
            AudioMeterContent = AudioMeterContent,
            AudioMeterRawFill = AudioMeterRawFill,
            AudioMeterFill = AudioMeterFill,
            AudioMeterRawClip = AudioMeterRawClip,
            AudioMeterColorClip = AudioMeterColorClip,
            AudioPeakHoldIndicator = AudioPeakHoldIndicator,
            AudioPeakHoldTranslate = AudioPeakHoldTranslate,
            AudioRangeMinMarker = AudioRangeMinMarker,
            AudioRangeMinTranslate = AudioRangeMinTranslate,
            AudioRangeMaxMarker = AudioRangeMaxMarker,
            AudioRangeMaxTranslate = AudioRangeMaxTranslate,
            MicMeterTrack = MicMeterTrack,
            MicMeterContent = MicMeterContent,
            MicMeterClip = MicMeterClip,
        });
        _audioMeterController.Initialize();
    }

    private void AnimateAudioMeterTick()
        => _audioMeterController.AnimateTick();

    private void ResetAudioMeterVisuals()
        => _audioMeterController.ResetVisuals();

    private void EnsureAudioMeterTimerRunning()
        => _audioMeterController.EnsureTimerRunning();

    private void StopAudioMeterTimer()
        => _audioMeterController.StopTimer();

    private void SetAudioMeterMonitoringState(bool isMonitoring)
        => _audioMeterController.SetMonitoringState(isMonitoring);

    private void AnimateAudioMeterDisabled(bool isDisabled)
        => _audioMeterController.AnimateDisabled(isDisabled);

    private void InitializeMicrophoneControlsController()
    {
        _microphoneControlsController = new MicrophoneControlsController(new MicrophoneControlsControllerContext
        {
            ViewModel = ViewModel,
            MicVolumeSlider = MicVolumeSlider,
            MicVolumeShelfSlider = MicVolumeShelfSlider,
            MicVolumeLabel = MicVolumeLabel,
            MicMeterRow = MicMeterRow,
            DeviceAudioRowTranslate = DeviceAudioRowTranslate,
            MicMeterRowTranslate = MicMeterRowTranslate,
            ResetMicrophoneMeterVisuals = () => _audioMeterController.ResetMicrophoneVisuals(),
        });
    }

    private void SetupMicrophoneVolumeBindings()
        => _microphoneControlsController.AttachVolumeBindings();

    private void SyncMicrophoneVolumeControls(double volumePercent)
        => _microphoneControlsController.SyncVolumeControls(volumePercent);

    private void ApplyInitialMicrophoneControlsVisibility()
        => _microphoneControlsController.ApplyInitialVisibility();

    private void UpdateMicrophoneControlsVisibility()
        => _microphoneControlsController.UpdateVisibility();

    private void StopMicMeterRowAnimation()
        => _microphoneControlsController.StopRowAnimation();

    private void InitializeRecordingButtonActionController()
    {
        _recordingButtonActionController = new RecordingButtonActionController(new RecordingButtonActionControllerContext
        {
            ViewModel = ViewModel,
            GetPreviewActivitySnapshot = () => new RecordingPreviewActivitySnapshot(
                _previewRendererHostController.HasD3D11Renderer && PreviewSwapChainPanel.Visibility == Visibility.Visible,
                _previewRendererHostController.IsCpuPreviewSourceAttached && PreviewImage.Visibility == Visibility.Visible,
                NoDevicePlaceholder.Visibility == Visibility.Visible)
        });
    }

    private void InitializeRecordingButtonChromeController()
    {
        _recordingButtonChromeController = new RecordingButtonChromeController(new RecordingButtonChromeControllerContext
        {
            RecordingGlowBorder = RecordingGlowBorder,
            RecordButton = RecordButton,
            RecordButtonNormalContent = RecordButtonNormalContent,
            RecordButtonStartingContent = RecordButtonStartingContent,
            RecordButtonRecordingContent = RecordButtonRecordingContent,
            TitleBarRecordingPill = TitleBarRecordingPill,
        });
    }

    private void InitializeRecordingStatePresentationController()
    {
        _recordingStatePresentationController = new RecordingStatePresentationController(new RecordingStatePresentationControllerContext
        {
            ViewModel = ViewModel,
            RecordingButtonChrome = _recordingButtonChromeController,
            RecordingUnavailableInfoBar = RecordingUnavailableInfoBar,
            AudioRecordToggle = AudioRecordToggle,
            CustomAudioToggle = CustomAudioToggle,
            MicrophoneToggle = MicrophoneToggle,
            AudioInputComboBox = AudioInputComboBox,
            MicrophoneComboBox = MicrophoneComboBox,
            DeviceAudioModeToggle = DeviceAudioModeToggle,
            AnalogAudioGainSlider = AnalogAudioGainSlider,
            ResetAudioMeterVisuals = ResetAudioMeterVisuals,
            ApplyHdrToggleEnabledState = () => _captureOptionPresentationController.ApplyHdrToggleEnabledState(),
            RefreshHdrHintText = RefreshHdrHintText,
            UpdateDeviceApplyButtonState = UpdateDeviceApplyButtonState,
            ApplyWindowTitle = ApplyWindowTitle,
            UpdateRecordingStatsVisibility = isRecording => _statusStripPresentationController.UpdateRecordingStatsVisibility(isRecording),
        });
    }

    private void InitializeCaptureDeviceActionController()
    {
        _captureDeviceActionController = new CaptureDeviceActionController(new CaptureDeviceActionControllerContext
        {
            ViewModel = ViewModel,
            RefreshButton = RefreshButton,
            ApplyDeviceButton = ApplyDeviceButton,
            DeviceComboBox = DeviceComboBox,
            UpdateDeviceApplyButtonState = UpdateDeviceApplyButtonState
        });
    }

    private void InitializeOutputPathController()
    {
        _outputPathController = new OutputPathController(new OutputPathControllerContext
        {
            OutputPathTextBox = OutputPathTextBox,
            GetWindowHandle = () => _hwnd,
            GetOutputPath = () => ViewModel.OutputPath,
            SetOutputPath = path => ViewModel.OutputPath = path,
            SetStatusText = text => ViewModel.StatusText = text,
            OpenRecordingsFolderAsync = () => OpenRecordingsFolderAsync()
        });
    }

    private void InitializePreviewScreenshotController()
    {
        _previewScreenshotController = new PreviewScreenshotController(new PreviewScreenshotControllerContext
        {
            ViewModel = ViewModel,
            ScreenshotButton = ScreenshotButton,
        });
    }

    private void InitializeCaptureSelectionBindingController()
    {
        _captureSelectionBindingController = new CaptureSelectionBindingController(
            new CaptureSelectionBindingControllerContext
            {
                DispatcherQueue = _dispatcherQueue,
                ViewModel = ViewModel,
                DeviceComboBox = DeviceComboBox,
                AudioInputComboBox = AudioInputComboBox,
                MicrophoneComboBox = MicrophoneComboBox,
                ResolutionComboBox = ResolutionComboBox,
                FrameRateComboBox = FrameRateComboBox,
                FormatComboBox = FormatComboBox,
                QualityComboBox = QualityComboBox,
                PresetComboBox = PresetComboBox,
                SplitEncodeComboBox = SplitEncodeComboBox,
                ApplyDeviceButton = ApplyDeviceButton,
                DeviceAudioControlPanel = DeviceAudioControlPanel,
                DeviceAudioModeToggle = DeviceAudioModeToggle,
                AnalogAudioGainPanel = AnalogAudioGainPanel,
                AnalogAudioGainSlider = AnalogAudioGainSlider,
                AnalogAudioGainValueTextBlock = AnalogAudioGainValueTextBlock,
                ActiveDeviceNameText = ActiveDeviceNameText,
            });
    }

    private void InitializeCaptureOptionPresentationController()
    {
        _captureOptionPresentationController = new CaptureOptionPresentationController(new CaptureOptionPresentationControllerContext
        {
            ViewModel = ViewModel,
            VideoFormatComboBox = VideoFormatComboBox,
            FrameRateComboBox = FrameRateComboBox,
            DecoderCountPanel = DecoderCountPanel,
            DecoderCountComboBox = DecoderCountComboBox,
            MjpegGpuDecodePanel = MjpegGpuDecodePanel,
            MjpegGpuDecodeToggle = MjpegGpuDecodeToggle,
            HdrToggle = HdrToggle,
            TrueHdrPreviewToggle = TrueHdrPreviewToggle,
            CustomBitratePanel = CustomBitratePanel,
            PresetPanel = PresetPanel,
            AudioClipText = AudioClipText
        });
    }

    private void InitializeCaptureOptionBindingController()
    {
        _captureOptionBindingController = new CaptureOptionBindingController(new CaptureOptionBindingControllerContext
        {
            ViewModel = ViewModel,
            ResolutionComboBox = ResolutionComboBox,
            FrameRateComboBox = FrameRateComboBox,
            FormatComboBox = FormatComboBox,
            QualityComboBox = QualityComboBox,
            PresetComboBox = PresetComboBox,
            SplitEncodeComboBox = SplitEncodeComboBox,
            VideoFormatComboBox = VideoFormatComboBox,
            DecoderCountComboBox = DecoderCountComboBox,
            MjpegGpuDecodeToggle = MjpegGpuDecodeToggle,
            CustomBitrateNumberBox = CustomBitrateNumberBox,
            HdrToggle = HdrToggle,
            TrueHdrPreviewToggle = TrueHdrPreviewToggle,
            ApplyInitialDecoderCountSelection = () => _captureOptionPresentationController.ApplyInitialDecoderCountSelection(),
            ApplyBitrateVisibility = ApplyBitrateVisibility,
            ApplyHdrToggleEnabledState = () => _captureOptionPresentationController.ApplyHdrToggleEnabledState(),
            ApplyAudioClipVisibility = ApplyAudioClipVisibility,
            RefreshHdrHintText = RefreshHdrHintText,
            UpdateFpsTelemetryTooltip = UpdateFpsTelemetryTooltip,
            UpdateVideoContentOverlays = UpdateVideoContentOverlays,
            SetHdrPassthroughEnabled = enabled => _previewRendererHostController.SetHdrPassthroughEnabled(enabled),
            UpdateDecoderCountVisibility = UpdateDecoderCountVisibility,
            EnsureResolutionSelection = () => _captureSelectionBindingController.EnsureResolutionSelection(),
            EnsureFrameRateSelection = () => _captureSelectionBindingController.EnsureFrameRateSelection(),
            EnsureFormatSelection = () => _captureSelectionBindingController.EnsureFormatSelection(),
            EnsureQualitySelection = () => _captureSelectionBindingController.EnsureQualitySelection(),
            EnsurePresetSelection = () => _captureSelectionBindingController.EnsurePresetSelection(),
            EnsureSplitEncodeModeSelection = () => _captureSelectionBindingController.EnsureSplitEncodeModeSelection(),
            SaveSettings = () => ViewModel.TriggerSaveSettings(),
            DispatcherQueue = DispatcherQueue
        });
    }

    private void AttachCaptureSelectionBindings()
        => _captureSelectionBindingController.AttachCollectionBindings();

    private void AttachDeviceSelectionChangedBinding()
        => _captureSelectionBindingController.AttachDeviceSelectionChangedBinding();

    private void EnsureDeviceSelection()
        => _captureSelectionBindingController.EnsureDeviceSelection();

    private void UpdateDeviceApplyButtonState()
        => _captureSelectionBindingController.UpdateDeviceApplyButtonState();

    private void ApplyDeviceAudioControlState()
        => _captureSelectionBindingController.ApplyDeviceAudioControlState();

    private void InitializeCaptureOptionCollections()
        => _captureOptionBindingController.InitializeCollections();

    private void ApplyInitialCaptureOptionSelections()
        => _captureOptionBindingController.ApplyInitialSelections();

    private void EnsureInitialCaptureOptionSelections()
        => _captureOptionBindingController.EnsureInitialSelections();

    private void AttachCaptureModeSelectionBindings()
        => _captureOptionBindingController.AttachCaptureModeSelectionBindings();

    private void AttachRecordingOptionBindings()
        => _captureOptionBindingController.AttachRecordingOptionBindings();

    private Task ToggleRecordingFromButtonAsync()
        => _recordingButtonActionController.ToggleRecordingAsync();

    private void ApplyInitialRecordingStatePresentation()
        => _recordingStatePresentationController.HandleFfmpegMissingChanged();

    private Task RefreshDevicesFromButtonAsync()
        => _captureDeviceActionController.RefreshDevicesAsync();

    private Task ApplySelectedDeviceFromButtonAsync()
        => _captureDeviceActionController.ApplySelectedDeviceAsync();

    private void AttachOutputPathDisplay()
        => _outputPathController.AttachDisplay();

    private void UpdateOutputPathDisplay()
        => _outputPathController.UpdateDisplay();

    private Task BrowseOutputPathFromButtonAsync()
        => _outputPathController.BrowseAsync();

    private Task OpenRecordingsFolderFromButtonAsync()
        => _outputPathController.OpenRecordingsFolderIfAvailableAsync();

    private Task CapturePreviewScreenshotAsync()
        => _previewScreenshotController.CaptureAsync();

    private void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RunUiEventHandlerAsync(() => ToggleRecordingFromButtonAsync(), nameof(RecordButton_Click));
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RunUiEventHandlerAsync(() => RefreshDevicesFromButtonAsync(), nameof(RefreshButton_Click));
    }

    private void ApplyDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RunUiEventHandlerAsync(() => ApplySelectedDeviceFromButtonAsync(), nameof(ApplyDeviceButton_Click));
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RunUiEventHandlerAsync(() => BrowseOutputPathFromButtonAsync(), nameof(BrowseButton_Click));
    }

    private void OpenRecordingsButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RunUiEventHandlerAsync(() => OpenRecordingsFolderFromButtonAsync(), nameof(OpenRecordingsButton_Click));
    }

    private void RecordingUnavailableOpenFfmpegFolderButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiEventHandlerAsync(
            _recordingStatePresentationController.OpenFfmpegFolderAsync,
            nameof(RecordingUnavailableOpenFfmpegFolderButton_Click));

    private void ScreenshotButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RunUiEventHandlerAsync(() => CapturePreviewScreenshotAsync(), nameof(ScreenshotButton_Click));
    }

    private void UpdateDecoderCountVisibility()
        => _captureOptionPresentationController.UpdateDecoderCountVisibility();

    private void DecoderCountComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => _captureOptionPresentationController.HandleDecoderCountSelectionChanged();

    private void RefreshHdrHintText()
        => _captureOptionPresentationController.RefreshHdrHintText();

    private void UpdateFpsTelemetryTooltip()
        => _captureOptionPresentationController.UpdateFpsTelemetryTooltip();

    private void ApplyBitrateVisibility()
        => _captureOptionPresentationController.ApplyBitrateVisibility();

    private void ApplyAudioClipVisibility()
        => _captureOptionPresentationController.ApplyAudioClipVisibility();

    // Manual binding layer for WinUI controls. The app deliberately avoids
    // x:Bind, so startup maps view-model state to concrete UI updates here.
    private void SetupBindings()
    {
        AttachAudioMeterActivationBindings();

        ApplyInitialFlashbackSettings();
        UpdateFlashbackKeepAliveHint();

        AttachCaptureSelectionBindings();
        InitializeCaptureOptionCollections();

        UpdateOutputPathDisplay();
        ApplyInitialStatusStripPresentation();
        UpdateLiveSignalInfoVisibility();
        ApplyInitialAudioControlBindings();
        ApplyInitialCaptureOptionSelections();
        _audioMeterController.ResetVisuals();
        _audioMeterController.SetAudioMeterTargetLevel(ViewModel.AudioMeterTarget);
        ApplyAudioClipVisibility();
        ApplyInitialRecordingStatePresentation();
        RefreshHdrHintText();
        UpdateFpsTelemetryTooltip();
        EnsureDeviceSelection();
        _captureSelectionBindingController.EnsureAudioInputSelection();
        _captureSelectionBindingController.EnsureMicrophoneSelection();
        _captureSelectionBindingController.EnsureDeviceAudioModeSelection();
        EnsureInitialCaptureOptionSelections();

        AttachDeviceSelectionChangedBinding();
        AttachAudioSelectionBindings();
        AttachCaptureModeSelectionBindings();

        AttachRecordingOptionBindings();
        AttachAudioRecordPreviewToggleBindings();
        AttachStatsOverlayToggleBindings();
        AttachAudioInputToggleBindings();
        AttachFlashbackSettingsBindings();
        AttachDeviceAudioGainAndMeterBindings();
        SetupResponsiveShellLayoutBindings();
        AttachOutputPathDisplay();
        ApplyStatsVisibility(ViewModel.IsStatsVisible, immediate: true);
        UpdateStatsWindowVisibility();
    }
    private readonly NativeWindowBootstrapController _nativeWindowBootstrapController = new();
    private IntPtr _hwnd;
    private ControlBarAnimationController _controlBarAnimationController = null!;
    private LaunchEntranceAnimationController _launchEntranceAnimationController = null!;
    private LaunchStartupController _launchStartupController = null!;
    private SettingsShelfController _settingsShelfController = null!;
    private ShellElevationController _shellElevationController = null!;
    private ShellPropertyChangedController _shellPropertyChangedController = null!;
    private SplashLoadingPhraseController _splashLoadingPhraseController = null!;
    private ControlBarLabelVisibilityController _controlBarLabelVisibilityController = null!;
    private ResponsiveShellLayoutController _responsiveShellLayoutController = null!;
    private LiveSignalInfoController _liveSignalInfoController = null!;
    private StatsOverlayCompositionController _statsOverlayCompositionController = null!;
    private WindowTitleController _windowTitleController = null!;
    private StatusStripPresentationController _statusStripPresentationController = null!;
    private NoticesDrawerController _noticesDrawerController = null!;
    private WindowUiDispatchController? _windowUiDispatchController;
    private WindowAutomationController _windowAutomationController = null!;
    private readonly WindowCloseLifecycleController _windowCloseLifecycleController = new();
    private readonly WindowCloseRecordingFinalizationController _windowCloseRecordingFinalizationController = new();
    private WindowCloseRequestController _windowCloseRequestController = null!;
    private WindowAppClosingController _windowAppClosingController = null!;
    private WindowScreenshotController _windowScreenshotController = null!;
    private bool _isWindowClosing => _windowCloseLifecycleController.IsClosing;

    private WindowUiDispatchController WindowUiDispatchController =>
        _windowUiDispatchController ??= new WindowUiDispatchController(
            new WindowUiDispatchControllerContext
            {
                DispatcherQueue = _dispatcherQueue,
                ViewModel = ViewModel
            });

    private UiAutomationBridge? _uiAutomationBridge;

    private UiAutomationBridge UiAutomationBridge =>
        _uiAutomationBridge ??= new UiAutomationBridge(new UiAutomationBridgeContext
        {
            GetContent = () => Content,
            InvokeOnUiThreadAsync = InvokeOnUiThreadAsync
        });

    private AppWindow InitializeNativeShellWindow()
    {
        var result = _nativeWindowBootstrapController.Initialize(this, ViewModel.SetWindowHandle);
        _hwnd = result.Hwnd;
        return result.AppWindow;
    }

    private AppWindow GetAppWindow()
        => _nativeWindowBootstrapController.GetAppWindow(this);

    private void ScheduleNativeShellRevealAfterFirstFrame()
        => _nativeWindowBootstrapController.ScheduleRevealAfterFirstComposedFrame(_hwnd);

    private void CancelNativeShellRevealAfterFirstFrame()
        => _nativeWindowBootstrapController.CancelPendingFirstFrameReveal();

    private void InitializeWindowCloseRequestController()
    {
        _windowCloseRequestController = new WindowCloseRequestController(new WindowCloseRequestControllerContext
        {
            LifecycleController = _windowCloseLifecycleController,
            CloseWindow = Close,
            ExitApplication = () => Application.Current.Exit(),
            IsRecording = () => ViewModel.IsRecording,
            IsRecordingTransitioning = () => ViewModel.IsRecordingTransitioning
        });

        _windowAppClosingController = new WindowAppClosingController(new WindowAppClosingControllerContext
        {
            LifecycleController = _windowCloseLifecycleController,
            IsRecording = () => ViewModel.IsRecording,
            IsRecordingTransitioning = () => ViewModel.IsRecordingTransitioning,
            GetStatusText = () => ViewModel.StatusText,
            SetStatusText = value => ViewModel.StatusText = value,
            StopRecordingBeforeCloseAsync = TryStopRecordingBeforeCloseAsync,
            PrepareForCloseAsync = ViewModel.DisposeAsync,
            IsEmergencyClosePending = () => Volatile.Read(ref _wasapiEmergencyCloseStarted) != 0,
            RequestWindowClose = RequestWindowClose
        });
    }

    private void InitializeWindowAutomationController()
    {
        _windowAutomationController = new WindowAutomationController(
            new WindowAutomationControllerContext
            {
                DispatcherQueue = _dispatcherQueue,
                ViewModel = ViewModel,
                GetAppWindow = GetAppWindow,
                GetWindowHandle = () => _hwnd,
                InvokeOnUiThreadAsync = InvokeOnUiThreadAsync
            });
    }

    private void InitializeWindowScreenshotController()
    {
        _windowScreenshotController = new WindowScreenshotController(
            _dispatcherQueue,
            () => _hwnd);
    }

    private void RegisterCloseLifecycle(AppWindow appWindow)
        => appWindow.Closing += MainWindow_Closing;

    private async void MainWindow_Closing(
        AppWindow sender,
        AppWindowClosingEventArgs args)
    {
        try
        {
            await _windowAppClosingController.HandleClosingAsync(args);
        }
        catch (Exception ex)
        {
            Logger.LogException(ex);
        }
    }

    private Task InvokeOnUiThreadAsync(Action action, CancellationToken cancellationToken = default)
        => WindowUiDispatchController.InvokeAsync(action, cancellationToken);

    private Task InvokeOnUiThreadAsync(Func<Task> action, CancellationToken cancellationToken = default)
        => WindowUiDispatchController.InvokeAsync(action, cancellationToken);

    private Task RunUiEventHandlerAsync(Func<Task> operation, string operationName)
        => WindowUiDispatchController.RunUiEventHandlerAsync(operation, operationName);

    private Task<bool> TryStopRecordingBeforeCloseAsync()
        => _windowCloseRecordingFinalizationController.StopBeforeCloseAsync(
            ViewModel,
            Content as FrameworkElement,
            () => _windowCloseLifecycleController.IsAllowedAfterRecordingStop);

    public Task CloseAsync(CancellationToken cancellationToken = default)
        => _windowCloseLifecycleController.CloseAsync(_dispatcherQueue, RequestWindowClose, cancellationToken);

    private void CompleteWindowCloseRequest(Exception? exception = null)
        => _windowCloseLifecycleController.CompleteRequest(exception);

    private void RequestWindowClose()
        => _windowCloseRequestController.RequestClose();

    public Task MinimizeAsync(CancellationToken cancellationToken = default)
        => _windowAutomationController.MinimizeAsync(cancellationToken);

    public Task MaximizeAsync(CancellationToken cancellationToken = default)
        => _windowAutomationController.MaximizeAsync(cancellationToken);

    public Task RestoreAsync(CancellationToken cancellationToken = default)
        => _windowAutomationController.RestoreAsync(cancellationToken);

    public Task OpenRecordingsFolderAsync(CancellationToken cancellationToken = default)
        => _windowAutomationController.OpenRecordingsFolderAsync(cancellationToken);

    public Task MoveToAsync(int x, int y, CancellationToken cancellationToken = default)
        => _windowAutomationController.MoveToAsync(x, y, cancellationToken);

    public Task ResizeToAsync(int width, int height, CancellationToken cancellationToken = default)
        => _windowAutomationController.ResizeToAsync(width, height, cancellationToken);

    public Task SnapToRegionAsync(AutomationWindowAction region, CancellationToken cancellationToken = default)
        => _windowAutomationController.SnapToRegionAsync(region, cancellationToken);

    public Task<WindowScreenshotResult> CaptureWindowScreenshotAsync(
        string outputPath,
        CancellationToken cancellationToken = default)
        => _windowScreenshotController.CaptureAsync(outputPath, cancellationToken);

    public Task<UiTreeResult> GetUiTreeAsync(UiTreeRequest request, CancellationToken cancellationToken = default)
        => UiAutomationBridge.GetTreeAsync(request, cancellationToken);

    public Task<UiInvokeResult> InvokeUiElementAsync(UiInvokeRequest request, CancellationToken cancellationToken = default)
        => UiAutomationBridge.InvokeAsync(request, cancellationToken);

    private void InitializeControlBarAnimationController()
    {
        _controlBarAnimationController = new ControlBarAnimationController(new ControlBarAnimationControllerContext
        {
            ControlBarButtons = new FrameworkElement[]
            {
                SettingsToggleButton,
                OpenRecordingsButton,
                ScreenshotButton,
                RecordButton,
                PreviewButton,
                FlashbackToggle,
                HdrToggle,
                TrueHdrPreviewToggle,
                AudioRecordToggle,
                AudioPreviewToggle,
                StatsToggle,
                FrameTimeOverlayToggle,
                FullScreenButton,
            },
        });
    }

    private void InitializeResponsiveShellLayoutController()
    {
        _controlBarLabelVisibilityController = new ControlBarLabelVisibilityController(new ControlBarLabelVisibilityControllerContext
        {
            ControlBarBorder = ControlBarBorder,
            ControlBarLabels = Array.Empty<UIElement>(),
        });

        _responsiveShellLayoutController = new ResponsiveShellLayoutController(new ResponsiveShellLayoutControllerContext
        {
            CaptureSettingsGrid = CaptureSettingsGrid,
            VideoFormatColumn = VideoFormatColumn,
            PresetColumn = PresetColumn,
            SplitColumn = SplitColumn,
            VideoFormatPanel = VideoFormatPanel,
            PresetPanel = PresetPanel,
            SplitPanel = SplitPanel,
            CustomBitratePanel = CustomBitratePanel,
        });
    }

    private void SetupResponsiveShellLayoutBindings()
    {
        _controlBarLabelVisibilityController.Attach();
        _responsiveShellLayoutController.Attach();
    }

    private void SetupButtonHoverAnimations()
        => _controlBarAnimationController.AttachHoverAnimations();

    private void InitializeLaunchEntranceAnimationController()
    {
        _launchEntranceAnimationController = new LaunchEntranceAnimationController(new LaunchEntranceAnimationControllerContext
        {
            DispatcherQueue = _dispatcherQueue,
            SplashContent = SplashContent,
            SplashOverlay = SplashOverlay,
            SplashScale = SplashScale,
            StartSplashLoadingPhrases = () => _splashLoadingPhraseController.Start(),
            StopSplashLoadingPhrases = () => _splashLoadingPhraseController.Stop(),
            FadeInControlBarShadow = () => FadeInControlBarShadow(delayMs: 0, durationMs: 180),
        });
    }

    private void PrepareLaunchEntranceInitialState()
        => _launchEntranceAnimationController.PrepareInitialState();

    private void PlaySplashAndEntrance()
        => _launchEntranceAnimationController.PlaySplashAndEntrance();

    private bool IsLaunchSplashActive
        => _launchEntranceAnimationController?.IsSplashActive == true;

    private void DismissLaunchSplash(string reason)
        => _launchEntranceAnimationController?.DismissSplash(reason);

    private void InitializeLaunchStartupController()
    {
        _launchStartupController = new LaunchStartupController(new LaunchStartupControllerContext
        {
            MainContent = (FrameworkElement)Content,
            LoadedHandler = MainWindow_Loaded,
            ScheduleNativeShellRevealAfterFirstFrame = ScheduleNativeShellRevealAfterFirstFrame,
            RunUiEventHandlerAsync = RunUiEventHandlerAsync,
            InitializeViewModelAsync = InitializeViewModelForLaunchAsync,
            PrimePreviewAudioFadeIn = PrimePreviewAudioFadeIn,
            RefreshDevicesAsync = () => ViewModel.RefreshDevicesForStartupAsync(),
            IsPreviewing = () => ViewModel.IsPreviewing,
            IsPreviewFirstVisualConfirmed = () => IsPreviewFirstVisualConfirmed,
            RevealPreviewUnavailablePlaceholder = RevealPreviewUnavailablePlaceholder,
            DismissSplash = DismissLaunchSplash,
            StartAutomationHost = _automationHostLifecycleController.Start,
            PlaySplashAndEntrance = PlaySplashAndEntrance,
            Log = message => Logger.Log(message),
        });
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateTitleBarInsets();
        _launchStartupController.HandleLoaded(nameof(MainWindow_Loaded));
    }

    private void UpdateTitleBarInsets()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        var scale = CustomTitleBar.XamlRoot?.RasterizationScale ?? 1.0;
        if (scale <= 0)
        {
            scale = 1.0;
        }

        var titleBar = AppWindow.TitleBar;
        var leftInset = Math.Max(12.0, titleBar.LeftInset / scale);
        var rightInset = Math.Max(138.0, (titleBar.RightInset / scale) + 12.0);
        CustomTitleBar.Padding = new Thickness(leftInset, 0, rightInset, 0);
    }

    private async Task InitializeViewModelForLaunchAsync()
    {
        await ViewModel.InitializeAsync();
        _ = RunUiEventHandlerAsync(async () =>
        {
            if (await ViewModel.RestoreLastRecordingFailureAsync())
            {
                RecordingRecoveryInfoBar.Message = ViewModel.RecoveredRecordingFailureMessage ?? string.Empty;
                RecordingRecoveryInfoBar.IsOpen = !string.IsNullOrWhiteSpace(ViewModel.RecoveredRecordingFailurePath);
            }
        }, nameof(InitializeViewModelForLaunchAsync) + ".RecordingRecovery");
    }

    private void RecordingRecoveryOpenLocationButton_Click(object sender, RoutedEventArgs e)
        => _ = RunUiEventHandlerAsync(
            OpenRecoveredRecordingLocationAsync,
            nameof(RecordingRecoveryOpenLocationButton_Click));

    private async Task OpenRecoveredRecordingLocationAsync()
    {
        var recoveryPath = ViewModel.RecoveredRecordingFailurePath;
        var directory = Directory.Exists(recoveryPath)
            ? recoveryPath
            : Path.GetDirectoryName(recoveryPath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            await OpenRecordingsFolderFromButtonAsync();
            return;
        }

        var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(directory);
        await Windows.System.Launcher.LaunchFolderAsync(folder);
    }

    private void InitializePreviewLayoutMotionController()
    {
        _previewLayoutMotionController = new PreviewLayoutMotionController(new PreviewLayoutMotionControllerContext
        {
            DispatcherQueue = _dispatcherQueue,
            RootElement = (FrameworkElement)Content,
            PreviewSurfaceHost = PreviewShadowHost,
            PreviewContentGrid = PreviewContentGrid,
            VideoShadowHost = VideoShadowHost,
            NoDevicePlaceholder = NoDevicePlaceholder,
            GetSourceWidth = () => ViewModel.SourceWidth,
            GetSourceHeight = () => ViewModel.SourceHeight,
            IsVideoVisible = () => PreviewSwapChainPanel.Visibility == Visibility.Visible ||
                                   PreviewImage.Visibility == Visibility.Visible,
            SetRendererLayoutTransitionActive = active => _previewRendererHostController.SetLayoutTransitionActive(active),
        });
    }

    private void InitializeSettingsShelfController()
    {
        _settingsShelfController = new SettingsShelfController(new SettingsShelfControllerContext
        {
            DispatcherQueue = _dispatcherQueue,
            SettingsOverlayPanel = SettingsOverlayPanel,
            SettingsShelfSpacer = SettingsShelfSpacer,
            PreviewLayoutMotion = _previewLayoutMotionController,
            IsFullScreen = () => _fullScreenController?.IsFullScreenOrEntering ?? false,
            SyncViewModelVisibility = visible =>
            {
                if (ViewModel.IsSettingsVisible != visible)
                {
                    ViewModel.IsSettingsVisible = visible;
                }
            },
            SettingsToggleButton = SettingsToggleButton,
        });
    }

    private void SettingsToggleButton_Click(object sender, RoutedEventArgs e)
        => _settingsShelfController.Toggle();

    private void InitializeShellElevationController()
    {
        _shellElevationController = new ShellElevationController(new ShellElevationControllerContext
        {
            ControlBarBorder = ControlBarBorder,
            SettingsOverlayPanel = SettingsOverlayPanel,
            RecordButton = RecordButton,
        });
    }

    private void ApplyShellElevation()
        => _shellElevationController.Apply();

    private void InitializeShellPropertyChangedController()
    {
        _shellPropertyChangedController = new ShellPropertyChangedController(new ShellPropertyChangedControllerContext
        {
            StatsOverlayComposition = _statsOverlayCompositionController,
            SettingsShelf = _settingsShelfController,
            IsStatsVisible = () => ViewModel.IsStatsVisible,
            IsSettingsVisible = () => ViewModel.IsSettingsVisible,
        });
    }

    private void InitializeStatsOverlayCompositionController()
    {
        _statsOverlayCompositionController = new StatsOverlayCompositionController(new StatsOverlayCompositionControllerContext
        {
            Shell = CreateStatsOverlayShellContext(),
            SnapshotSources = CreateStatsOverlaySnapshotSourceContext(),
            DockTargets = CreateStatsOverlayDockTargetsContext(),
            HardwareSources = CreateStatsOverlayHardwareSourceContext(),
            FrameTimeTargets = CreateStatsOverlayFrameTimeTargetsContext(),
        });
    }

    private StatsOverlayShellContext CreateStatsOverlayShellContext()
        => new()
        {
            DispatcherQueue = _dispatcherQueue,
            StatsToggle = StatsToggle,
            StatsDockPanel = StatsDockPanel,
            StatsDockMotionSurface = StatsDockMotionSurface,
            StatsDockSpacer = StatsDockSpacer,
            PreviewLayoutMotion = _previewLayoutMotionController,
            FrameTimeOverlay = FrameTimeOverlay,
            FrameTimeOverlayToggle = FrameTimeOverlayToggle,
            IsWindowClosing = () => _isWindowClosing,
            SetStatsVisible = visible => ViewModel.IsStatsVisible = visible,
            Log = message => Logger.Log(message),
        };

    private StatsOverlaySnapshotSourceContext CreateStatsOverlaySnapshotSourceContext()
        => new()
        {
            GetCaptureHealthSnapshot = ViewModel.GetCaptureHealthSnapshot,
            GetCaptureSessionEpoch = ViewModel.GetCaptureSnapshotProducerEpoch,
            GetRenderer = () => _previewRendererHostController.Renderer,
            CopyFrameTimeSamples = CopyPresentFrameTimeSamples,
            GetPreviewMinPresentationIntervalMs = () => _previewRendererHostController.PreviewMinPresentationIntervalMs,
            IsPreviewing = () => ViewModel.IsPreviewing,
            IsRecording = () => ViewModel.IsRecording,
        };

    private PreviewFrameTimeHistoryRead CopyPresentFrameTimeSamples(
        PreviewFrameTimeCursor cursor,
        Span<PreviewFrameTimeSample> destination)
        => _previewRendererHostController.Renderer?.CopyPresentFrameTimeSamples(cursor, destination) ?? default;

    private void StatsWindowVisibility_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        UpdateTitleBarInsets();
        UpdateStatsWindowVisibility();
    }

    private void StatsWindow_Activated(object sender, WindowActivatedEventArgs args)
        => UpdateStatsWindowVisibility();

    private void UpdateStatsWindowVisibility()
    {
        var appWindow = AppWindow;
        var minimized = appWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized;
        var visible = appWindow.IsVisible && !minimized && !_isWindowClosing;
        _statsOverlayCompositionController?.SetWindowVisible(visible);
        _audioMeterController?.SetWindowVisible(visible);
    }

    private StatsOverlayDockTargetsContext CreateStatsOverlayDockTargetsContext()
        => new()
        {
            DiagnosticsContent = Diagnostics_Content,
            SessionStateValue = Stats_SessionStateValue,
            SummaryCaptureValue = Stats_SummaryCaptureValue,
            SummaryPreviewValue = Stats_SummaryPreviewValue,
            SummaryRecordingValue = Stats_SummaryRecordingValue,
            SummaryRendererFpsValue = Stats_SummaryRendererFpsValue,
            SummaryVisualFpsValue = Stats_SummaryVisualFpsValue,
            SummaryLatencyValue = Stats_SummaryLatencyValue,
            SourceResolutionValue = Stats_SourceResolutionValue,
            SourceFrameRateValue = Stats_SourceFrameRateValue,
            SourceHdrValue = Stats_SourceHdrValue,
            SourceFormatValue = Stats_SourceFormatValue,
            TelemetryOriginValue = Stats_TelemetryOriginValue,
            AdcOnOffValue = Stats_AdcOnOffValue,
            AdcGainValue = Stats_AdcGainValue,
            SourceFpsValue = Stats_SourceFpsValue,
            SourceExpectedFpsValue = Stats_SourceExpectedFpsValue,
            SourceAvgValue = Stats_SourceAvgValue,
            SourceP95Value = Stats_SourceP95Value,
            SourceJitterValue = Stats_SourceJitterValue,
            SourceGapsValue = Stats_SourceGapsValue,
            SourceDropsValue = Stats_SourceDropsValue,
            PreviewFpsValue = Stats_PreviewFpsValue,
            PreviewAvgValue = Stats_PreviewAvgValue,
            PreviewP95Value = Stats_PreviewP95Value,
            PreviewSlowValue = Stats_PreviewSlowValue,
            VisualFpsValue = Stats_VisualFpsValue,
            VisualMotionValue = Stats_VisualMotionValue,
            PipelineLatencyValue = Stats_PipelineLatencyValue,
            SourceDeliveredValue = Stats_SourceDeliveredValue,
            SourceDroppedValue = Stats_SourceDroppedValue,
            RendererRenderedValue = Stats_RendererRenderedValue,
            RendererDroppedValue = Stats_RendererDroppedValue,
            PerformanceScoreValue = Stats_PerfScoreValue,
            AvSyncDriftValue = Stats_AvSyncDriftValue,
            AvSyncDriftRateValue = Stats_AvSyncDriftRateValue,
            AvSyncEncoderRow = Stats_AvSyncEncoderRow,
            AvSyncEncoderValue = Stats_AvSyncEncoderValue,
            EncoderSection = EncoderSection,
            EncoderCodecValue = Stats_EncoderCodecValue,
            EncoderResolutionValue = Stats_EncoderResolutionValue,
            EncoderFrameRateValue = Stats_EncoderFrameRateValue,
            EncoderBitrateValue = Stats_EncoderBitrateValue,
            DecodeSection = DecodeSection,
            DecodeContent = Decode_Content,
            GpuContent = GPU_Content,
        };

    private StatsOverlayHardwareSourceContext CreateStatsOverlayHardwareSourceContext()
        => new()
        {
            GetMjpegPipelineTimingDetails = ViewModel.GetMjpegPipelineTimingDetails,
            GetPendingPreviewFrameCount = () => _previewRendererHostController.PendingFrameCount,
            GetNvmlSnapshot = () => _nvmlMonitor?.GetLatestSnapshot(),
            SetHardwareSamplingDemand = active => _nvmlMonitor?.SetPollingDemand(NvmlPollingDemand.StatsDock, active),
        };

    private StatsOverlayFrameTimeTargetsContext CreateStatsOverlayFrameTimeTargetsContext()
        => new()
        {
            FrameTimeSourceValue = FrameTime_SourceValue,
            FrameTimeVisualValue = FrameTime_VisualValue,
            FrameTimePreviewValue = FrameTime_PreviewValue,
            FrameTimeLatencyValue = FrameTime_LatencyValue,
            FrameTimeStatusValue = FrameTime_StatusValue,
            FrameTimeFpsScaleValue = FrameTime_FpsScaleValue,
            FrameTimeBudgetScaleValue = FrameTime_BudgetScaleValue,
            FrameTimeCanvas = FrameTime_Canvas,
            FpsCanvas = FrameTime_FpsCanvas,
        };

    private void AttachStatsOverlayToggleBindings()
        => _statsOverlayCompositionController.AttachToggleBindings();

    private void DetachStatsOverlayToggleBindings()
        => _statsOverlayCompositionController.DetachToggleBindings();

    private void ApplyStatsVisibility(bool visible, bool immediate = false)
        => _statsOverlayCompositionController.ApplyStatsVisibility(visible, immediate);

    private void StopStatsDockPolling()
        => _statsOverlayCompositionController.StopPolling();

    private void HideStatsDockPanel(bool immediate = false)
        => _statsOverlayCompositionController.HideDockPanel(immediate);

    private void StatsSectionHeader_Tapped(object sender, TappedRoutedEventArgs e)
        => _statsOverlayCompositionController.ToggleSectionFromHeader(sender);

    private void SetStatsSectionVisible(string section, bool visible)
        => _statsOverlayCompositionController.SetSectionVisible(section, visible);

    private void SetFrameTimeOverlayVisible(bool visible)
        => _statsOverlayCompositionController.SetFrameTimeOverlayVisible(visible);

    private void InitializeLiveSignalInfoController()
    {
        _liveSignalInfoController = new LiveSignalInfoController(new LiveSignalInfoControllerContext
        {
            DispatcherQueue = DispatcherQueue,
            LiveSignalInfoPanel = LiveSignalInfoPanel,
            LiveSignalInfoScale = LiveSignalInfoScale,
            LiveResolutionTextBlock = LiveResolutionTextBlock,
            LiveFrameRateTextBlock = LiveFrameRateTextBlock,
            LivePixelFormatTextBlock = LivePixelFormatTextBlock,
            SignalDot = SignalStatusDot,
        });
    }

    private void InitializeWindowTitleController()
    {
        _windowTitleController = new WindowTitleController();
        var buildDateLabel = _windowTitleController.BuildDateLabel;
        if (!string.IsNullOrEmpty(buildDateLabel))
        {
            TitleBarBuildDateText.Text = buildDateLabel;
            TitleBarBuildDatePanel.Visibility = Visibility.Visible;
        }
        else
        {
            TitleBarBuildDatePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void InitializeStatusStripPresentationController()
    {
        _statusStripPresentationController = new StatusStripPresentationController(new StatusStripPresentationControllerContext
        {
            DiskWarningInfoBar = DiskWarningInfoBar,
            StatusTextBlock = StatusTextBlock,
            RecordingTimeTextBlock = RecordingTimeTextBlock,
            DiskSpaceTextBlock = DiskSpaceTextBlock,
            RecordingSizeTextBlock = RecordingSizeTextBlock,
            RecordingBitrateTextBlock = RecordingBitrateTextBlock,
            RecordingStatsPanel = RecordingStatsPanel,
        });
    }

    private void InitializeNoticesDrawerController()
    {
        _noticesDrawerController = new NoticesDrawerController(new NoticesDrawerControllerContext
        {
            DispatcherQueue = _dispatcherQueue,
            NoticesDrawerPanel = NoticesDrawerPanel,
            NoticesToggleButton = NoticesToggleButton,
            NoticesCountText = NoticesCountText,
            Notices = new[]
            {
                RecordingUnavailableInfoBar,
                DiskWarningInfoBar,
                FlashbackHealthInfoBar,
                RecordingRecoveryInfoBar,
            },
        });
    }

    private void NoticesToggleButton_Click(object sender, RoutedEventArgs e)
        => _noticesDrawerController.Toggle();

    private void NoticesCloseButton_Click(object sender, RoutedEventArgs e)
        => _noticesDrawerController.Hide();

    private void ApplyInitialStatusStripPresentation()
        => _statusStripPresentationController.ApplyInitial(BuildStatusStripPresentationSnapshot());

    private void UpdateLiveSignalInfoVisibility()
        => _liveSignalInfoController.Update(
            ViewModel.LiveResolution,
            ViewModel.LiveFrameRate,
            ViewModel.LivePixelFormat);

    private void StopLiveSignalInfoTimers()
        => _liveSignalInfoController.StopTimers();

    private bool TryHandleStatusStripPropertyChanged(string? propertyName)
        => StatusStripPresentationController.HandlesProperty(propertyName) &&
           _statusStripPresentationController.TryHandlePropertyChanged(
               propertyName,
               BuildStatusStripPresentationSnapshot(),
               ApplyWindowTitle);

    private StatusStripPresentationSnapshot BuildStatusStripPresentationSnapshot()
        => new(
            ViewModel.StatusText,
            ViewModel.RecordingTime,
            ViewModel.DiskSpaceInfo,
            ViewModel.RecordingSizeInfo,
            ViewModel.RecordingBitrateInfo,
            ViewModel.FlashbackBitrateInfo,
            ViewModel.IsDiskWarningActive,
            ViewModel.IsRecording);

    private void ApplyWindowTitle()
        => Title = _windowTitleController.BuildTitle(ViewModel.IsRecording, ViewModel.RecordingTime);

    private void InitializeSplashLoadingPhraseController()
    {
        _splashLoadingPhraseController = new SplashLoadingPhraseController(new SplashLoadingPhraseControllerContext
        {
            SplashLoadingTextA = SplashLoadingTextA,
            SplashLoadingTextB = SplashLoadingTextB,
            SplashLoadingTransformA = SplashLoadingTransformA,
            SplashLoadingTransformB = SplashLoadingTransformB,
        });
    }

    private void InitializeFullScreenController()
    {
        ElementCompositionPreview.SetIsTranslationEnabled(FullScreenControlsOverlay, true);

        _fullScreenController = new FullScreenController(new FullScreenControllerContext
        {
            DispatcherQueue = _dispatcherQueue,
            ViewModel = ViewModel,
            RootGrid = (Grid)Content,
            RootElement = (UIElement)Content,
            RootFrameworkElement = (FrameworkElement)Content,
            CustomTitleBar = CustomTitleBar,
            FullScreenBackdropScrim = FullScreenBackdropScrim,
            PreviewBorder = PreviewBorder,
            PreviewShadowHost = PreviewShadowHost,
            PreviewContentGrid = PreviewContentGrid,
            VideoShadowHost = VideoShadowHost,
            SettingsOverlayPanel = SettingsOverlayPanel,
            StatsDockPanel = StatsDockPanel,
            FlashbackTimelinePanel = FlashbackTimelinePanel,
            ControlBarShadowHost = ControlBarShadowHost,
            ControlBarBorder = ControlBarBorder,
            FullScreenControlsOverlay = FullScreenControlsOverlay,
            FullScreenButton = FullScreenButton,
            FullScreenButtonIcon = FullScreenButtonIcon,
            FullScreenMenuItem = FullScreenMenuItem,
            GetAppWindow = GetAppWindow,
            GetWindowHandle = () => _hwnd,
            HandleFlashbackKeyboardCommand = _flashbackCommandController.HandleFullScreenKeyboardCommand,
            EndFlashbackScrubForFullScreen = _flashbackScrubInteractionController.EndForFullScreen,
            ResetFlashbackTimelineAnimation = _flashbackTimelineController.ResetAnimationForFullScreen,
            ResetSettingsShelfAnimation = _settingsShelfController.ResetAnimationState,
            CancelPreviewLayoutMotion = () => _previewLayoutMotionController.CancelActiveTransition(),
            SetRendererLayoutTransitionActive = active => _previewRendererHostController.SetLayoutTransitionActive(active),
            RestoreSettingsShelfSpacer = visible => _settingsShelfController.RestoreSpacerAfterFullScreen(visible),
            RestoreFlashbackTimelineSpacer = () => _flashbackTimelineController.RestoreSpacerAfterFullScreen(),
            SyncFlashbackTimelineToggle = _flashbackTimelineController.SyncToggle,
            HideStatsDockPanelImmediate = () => HideStatsDockPanel(immediate: true),
            ShowStatsDockPanel = () => _statsOverlayCompositionController.ShowDockPanel(),
            ShowStatsDockPanelImmediate = () => _statsOverlayCompositionController.ShowDockPanel(immediate: true),
            UpdateVideoContentOverlays = UpdateVideoContentOverlays,
            FadeInVideoShadow = () => FadeInVideoFrameShadow(delayMs: 0, durationMs: 400),
            SetFullScreenVideoClipDisabled = disabled => _previewSurfaceShadowController.SetFullScreenClipDisabled(disabled),
            AnimateVideoCornerRadius = (from, to, duration, p1, p2) =>
                _previewSurfaceShadowController.AnimateVideoCornerRadius(from, to, duration, p1, p2),
            IsWindowClosing = () => _isWindowClosing,
        });
    }

    private void PreviewBorder_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        ToggleFullScreen();
    }

    private void FullScreenMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullScreen();
    }

    private void FullScreenButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullScreen();
    }

    private void ToggleFullScreen()
    {
        _noticesDrawerController.Hide(immediate: true);
        _fullScreenController.Toggle();
    }

    public Task SetFullScreenEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        => InvokeOnUiThreadAsync(
            () =>
            {
                if (enabled)
                {
                    _noticesDrawerController.Hide(immediate: true);
                }

                return _fullScreenController.SetEnabledAsync(enabled);
            },
            cancellationToken);

    private void OnContentKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && _noticesDrawerController.IsOpen)
        {
            _noticesDrawerController.Hide();
            e.Handled = true;
            return;
        }

        _fullScreenController.OnKeyDown(e);
    }

    private void OnFullScreenPointerActivity(object sender, PointerRoutedEventArgs e)
        => _fullScreenController.OnPointerActivity(e);

    private void OnFullScreenControlsPointerEntered(object sender, PointerRoutedEventArgs e)
        => _fullScreenController.OnControlsPointerEntered();

    private void OnFullScreenControlsPointerExited(object sender, PointerRoutedEventArgs e)
        => _fullScreenController.OnControlsPointerExited(e);

    private void StopFullScreenAutoHideTimer()
        => _fullScreenController.CancelForShutdown();

    // Preview lifecycle, renderer, startup, and transition adapter wiring; behavior stays in named controllers.
    private PreviewAudioFadeController _previewAudioFadeController = null!;
    private PreviewButtonActionController _previewButtonActionController = null!;
    private PreviewButtonPresentationController _previewButtonPresentationController = null!;
    private PreviewFadeInController _previewFadeInController = null!;
    private PreviewLifecycleEventController _previewLifecycleEventController = null!;
    private PreviewRendererHostController _previewRendererHostController = null!;
    private PreviewResizeTelemetryController _previewResizeTelemetryController = null!;
    private PreviewRuntimeSnapshotSamplingController _previewRuntimeSnapshotSamplingController = null!;
    private PreviewSurfacePresentationController _previewSurfacePresentationController = null!;
    private PreviewSurfaceShadowController _previewSurfaceShadowController = null!;
    private PreviewStartupSessionController _previewStartupSessionController = null!;
    private PreviewStartupOverlayController _previewStartupOverlayController = null!;
    private PreviewTransitionAnimationController _previewTransitionAnimationController = null!;
    private PreviewReinitTransitionController _previewReinitTransitionController = null!;

    private void InitializePreviewButtonPresentationController()
    {
        _previewButtonPresentationController = new PreviewButtonPresentationController(new PreviewButtonPresentationControllerContext
        {
            PreviewButton = PreviewButton,
            PreviewButtonIcon = PreviewButtonIcon,
        });
    }

    private void ShowStartPreviewButtonPresentation()
        => _previewButtonPresentationController.ShowStartPreview();

    // XAML-facing preview surface adapter. Surface and shadow behavior stays in
    // focused controllers; MainWindow only wires XAML elements to them.
    private void InitializePreviewSurfacePresentationController()
    {
        _previewSurfaceShadowController = new PreviewSurfaceShadowController(new PreviewSurfaceShadowControllerContext
        {
            VideoShadowHost = VideoShadowHost,
            ControlBarShadowHost = ControlBarShadowHost,
            ControlBarBorder = ControlBarBorder,
            PreviewShadowHost = PreviewShadowHost,
        });

        _previewSurfacePresentationController = new PreviewSurfacePresentationController(
            new PreviewSurfacePresentationControllerContext
            {
                GetPreviewSwapChainPanel = () => PreviewSwapChainPanel,
                PreviewContentGrid = PreviewContentGrid,
                RecordingGlowBorder = RecordingGlowBorder,
                OnPreviewPanelTargetSizeUpdated = (width, height, scale) =>
                    _previewRendererHostController?.OnPanelSizeChanged(width, height, scale),
            },
            _previewSurfaceShadowController);
    }

    private void InitializePreviewLifecycleEventController()
    {
        _previewLifecycleEventController = new PreviewLifecycleEventController(new PreviewLifecycleEventControllerContext
        {
            ViewModel = ViewModel,
            ShouldBeginPreviewStartupAttempt = () => _previewStartupSessionController.ShouldBeginAttempt,
            BeginPreviewStartupAttempt = _previewStartupSessionController.BeginStartupAttempt,
            AdmitPreviewStartRequest = _previewStartupSessionController.AdmitStartRequest,
            ResolvePreviewStartFailure = _previewStartupSessionController.ResolveStartFailure,
            PrimePreviewAudioFadeIn = () => _previewAudioFadeController.PrimeFadeIn(),
            IsPreviewReinitAnimating = () => IsPreviewReinitAnimating,
            PreparePreviewStartupPresentation = () => _previewTransitionAnimationController.PrepareStartupPresentation(),
            StopPreviewStartupWatchdog = () => _previewStartupSessionController.StopWatchdog(),
            StartPreviewStartupWatchdog = () => _previewStartupSessionController.StartWatchdog(),
            StopPreviewStartupOverlay = () => _previewStartupOverlayController.Stop(IsPreviewReinitAnimating),
            SetPreviewStartupState = _previewStartupSessionController.SetStartupState,
            GetPreviewStartupAttemptLabel = () => _previewStartupSessionController.AttemptLabel,
            StartPreviewRendererAsync = _previewRendererHostController.StartAsync,
            IsPreviewFirstVisualConfirmed = () => _previewStartupSessionController.FirstVisualConfirmed,
            RevealPreviewUnavailablePlaceholder = RevealPreviewUnavailablePlaceholder,
            SchedulePreviewStartupFailureStop = reason => _previewStartupSessionController.ScheduleFailureStop(reason),
            ShowStopPreviewButtonPresentation = () => _previewButtonPresentationController.ShowStopPreview(),
            ShowStartPreviewButtonPresentation = () => _previewButtonPresentationController.ShowStartPreview(),
            ApplyHdrToggleEnabledState = () => _captureOptionPresentationController.ApplyHdrToggleEnabledState(),
            StopPreviewRendererAsync = _previewRendererHostController.StopAsync,
            ResetPreviewStartupTracking = preserveReinitAnimation => _previewStartupSessionController.ResetStartupTracking(
                keepRecoveryCount: false,
                preserveReinitAnimation: preserveReinitAnimation),
            HandlePreviewReinitializingChanged = HandlePreviewReinitializingChanged,
        });
    }

    private void InitializePreviewRendererHostController()
    {
        _previewRendererHostController = new PreviewRendererHostController(new PreviewRendererHostControllerContext
        {
            ViewModel = ViewModel,
            DispatcherQueue = _dispatcherQueue,
            GetPreviewSwapChainPanel = () => PreviewSwapChainPanel,
            SetPreviewSwapChainPanel = panel => PreviewSwapChainPanel = panel,
            PreviewContentGrid = PreviewContentGrid,
            PreviewImage = PreviewImage,
            PreviewContentGridSizeChangedHandler = OnPreviewContentGridSizeChanged,
            PreviewSwapChainPanelSizeChangedHandler = OnPreviewSwapChainPanelSizeChanged,
            IsPreviewReinitAnimating = () => IsPreviewReinitAnimating,
            ClearPreviewReinitAnimatingForShutdown = () =>
            {
                _previewReinitTransitionController.Clear(nameof(StopPreviewForShutdown));
            },
            GetPreviewStartupAttemptLabel = () => PreviewStartupAttemptLabel,
            IsPreviewFirstVisualConfirmed = () => IsPreviewFirstVisualConfirmed,
            ConfirmPreviewFirstVisual = ConfirmPreviewFirstVisual,
            MarkStartupFailed = reason => SetPreviewStartupState(PreviewStartupState.Failed, reason),
            StopPreviewStartupWatchdog = StopPreviewStartupWatchdog,
            RevealPreviewUnavailablePlaceholder = RevealPreviewUnavailablePlaceholder,
            SchedulePreviewStartupFailureStop = SchedulePreviewStartupFailureStop,
            ClearVideoFrameShadow = ClearVideoFrameShadow,
            SetupVideoFrameShadow = SetupVideoFrameShadow,
            SetGpuPreviewVisibility = SetGpuPreviewVisibility,
            ResetPreviewSignalState = ResetPreviewSignalState,
            ResetPreviewResizeTelemetry = ResetPreviewResizeTelemetry,
            StopPreviewFadeInTimer = StopPreviewFadeInTimer,
            ResetPreviewContentTransform = ResetPreviewContentTransform,
            UpdateVideoContentOverlays = UpdateVideoContentOverlays,
            MarkPreviewRendererAttached = MarkPreviewRendererAttached,
            ConfigurePreviewStartupSignals = ConfigurePreviewStartupSignals,
            Log = message => Logger.Log(message)
        });
    }

    private void InitializePreviewResizeTelemetryController()
    {
        _previewResizeTelemetryController = new PreviewResizeTelemetryController();
    }

    private void InitializePreviewRuntimeSnapshotSamplingController()
    {
        _previewRuntimeSnapshotSamplingController = new PreviewRuntimeSnapshotSamplingController(new PreviewRuntimeSnapshotSamplingControllerContext
        {
            UiDispatchController = WindowUiDispatchController,
            ViewModel = ViewModel,
            RendererHostController = _previewRendererHostController,
            StartupSessionController = _previewStartupSessionController,
            IsGpuElementVisible = () => PreviewSwapChainPanel.Visibility == Visibility.Visible,
            IsCpuElementVisible = () => PreviewImage.Visibility == Visibility.Visible,
            IsPlaceholderVisible = () => NoDevicePlaceholder.Visibility == Visibility.Visible,
        });
    }

    private void StopPreviewForShutdown()
    {
        _previewLayoutMotionController?.Dispose();
        ViewModel.DisposePreviewAudioVolume();
        _previewRendererHostController.StopForShutdown();
        ViewModel.PreviewRendererStopRequested -= ViewModel_PreviewRendererStopRequested;
    }

    public long RendererReinitUnsafeWindows
        => _previewRendererHostController.RendererReinitUnsafeWindows;

    private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTitleBarInsets();
        _previewResizeTelemetryController.HandleSizeChanged(
            ViewModel.IsPreviewing,
            _previewRendererHostController.HasD3D11Renderer,
            PreviewSwapChainPanel.Visibility);
    }

    private void OnPreviewSwapChainPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Ignore a stale queued SizeChanged notification if UpdateVideoContentOverlays has
        // already assigned a newer explicit target size to PreviewSwapChainPanel.
        var targetW = PreviewSwapChainPanel.Width;
        var targetH = PreviewSwapChainPanel.Height;
        if (double.IsFinite(targetW) && targetW > 0 &&
            double.IsFinite(targetH) && targetH > 0 &&
            (Math.Abs(e.NewSize.Width - targetW) > 1.0 || Math.Abs(e.NewSize.Height - targetH) > 1.0))
        {
            return;
        }

        var scale = PreviewSwapChainPanel.XamlRoot?.RasterizationScale ?? 1.0;
        _previewRendererHostController.OnPanelSizeChanged(e.NewSize.Width, e.NewSize.Height, scale);
    }

    private void OnPreviewContentGridSizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateVideoContentOverlays();

    private void UpdateVideoContentOverlays()
        => _previewSurfacePresentationController.UpdateVideoContentOverlays(ViewModel.SourceWidth, ViewModel.SourceHeight);

    private void SetupVideoFrameShadow()
        => _previewSurfaceShadowController.SetupVideoFrameShadow();

    private void SetupControlBarShadow()
        => _previewSurfaceShadowController.SetupControlBarShadow();

    private void SetGpuPreviewVisibility(Visibility visibility)
        => _previewSurfacePresentationController.SetGpuPreviewVisibility(visibility);

    private void ClearVideoFrameShadow()
        => _previewSurfaceShadowController.ClearVideoFrameShadow();

    private void FadeInVideoFrameShadow(int delayMs, int durationMs)
        => _previewSurfaceShadowController.FadeInVideoFrameShadow(delayMs, durationMs);

    private void FadeOutVideoFrameShadow(int durationMs)
        => _previewSurfaceShadowController.FadeOutVideoFrameShadow(durationMs);

    private void FadeInControlBarShadow(int delayMs, int durationMs)
        => _previewSurfaceShadowController.FadeInControlBarShadow(delayMs, durationMs);

    private void ResetPreviewResizeTelemetry()
        => _previewResizeTelemetryController.Reset();

    private async Task<PreviewRuntimeSnapshot> GetPreviewRuntimeSnapshotAsync(CancellationToken cancellationToken = default)
        => await _previewRuntimeSnapshotSamplingController.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

    private bool IsPreviewStopRequestedByUser
        => _previewLifecycleEventController.StopRequestedByUser;

    private void SetPreviewStopRequestedByUser(bool value)
        => _previewLifecycleEventController.SetStopRequestedByUser(value);

    private void ViewModel_PreviewStartRequested(object? sender, PreviewStartRequest e)
        => _previewLifecycleEventController.HandlePreviewStartRequested(e.RequestId);

    private void ViewModel_PreviewStartFailed(object? sender, PreviewStartFailure e)
        => _previewLifecycleEventController.HandlePreviewStartFailed(e);

    private void ViewModel_PreviewStopRequested(object? sender, EventArgs e)
        => _previewLifecycleEventController.HandlePreviewStopRequested();

    private void InitializePreviewAudioFadeController()
    {
        _previewAudioFadeController = new PreviewAudioFadeController(new PreviewAudioFadeControllerContext
        {
            VolumeController = ViewModel.PreviewVolumeController,
        });
    }

    private void PrimePreviewAudioFadeIn()
        => _previewAudioFadeController.PrimeFadeIn();

    private void StartPreviewAudioFadeIn()
        => _previewAudioFadeController.StartFadeIn();

    private Task StartPreviewAudioFadeOutAsync()
        => _previewAudioFadeController.StartFadeOutAsync();

    private void InitializePreviewButtonActionController()
    {
        _previewButtonActionController = new PreviewButtonActionController(new PreviewButtonActionControllerContext
        {
            ViewModel = ViewModel,
            SetPreviewStopRequestedByUser = SetPreviewStopRequestedByUser,
            GetPreviewStartupAttemptId = () => PreviewStartupAttemptId,
            StopPreviewFadeInTimer = StopPreviewFadeInTimer,
            StartPreviewAudioFadeOutAsync = StartPreviewAudioFadeOutAsync,
            AnimatePreviewOutAsync = AnimatePreviewOutAsync,
            ClearPreviewReinitAnimation = operationName =>
            {
                _previewReinitTransitionController.Clear(operationName, operationName: operationName);
            },
            ResetPreviewContentTransform = ResetPreviewContentTransform,
            RevealPreviewUnavailablePlaceholder = RevealPreviewUnavailablePlaceholder,
        });
    }

    private Task TogglePreviewFromButtonAsync()
        => _previewButtonActionController.TogglePreviewAsync(nameof(PreviewButton_Click));

    private void PreviewButton_Click(object sender, RoutedEventArgs e)
    {
        _ = RunUiEventHandlerAsync(() => TogglePreviewFromButtonAsync(), nameof(PreviewButton_Click));
    }

    private void InitializePreviewFadeInController()
    {
        _previewFadeInController = new PreviewFadeInController(new PreviewFadeInControllerContext
        {
            GetRenderer = () => _previewRendererHostController.Renderer,
            AnimatePreviewInAsync = AnimatePreviewInAsync,
            StartPreviewAudioFadeIn = StartPreviewAudioFadeIn,
        });
    }

    private void SchedulePreviewFadeIn()
        => _previewFadeInController.Schedule();

    private void StopPreviewFadeInTimer()
        => _previewFadeInController.Stop();

    private void InitializePreviewStartupOverlayController()
    {
        _previewStartupOverlayController = new PreviewStartupOverlayController(new PreviewStartupOverlayControllerContext
        {
            PreviewLoadingOverlay = PreviewLoadingOverlay,
        });
    }

    private void StartPreviewStartupOverlay()
        => _previewStartupOverlayController.Start();

    private void StopPreviewStartupOverlay()
        => _previewStartupOverlayController.Stop(IsPreviewReinitAnimating);

    private void InitializePreviewTransitionAnimationController()
    {
        _previewTransitionAnimationController = new PreviewTransitionAnimationController(new PreviewTransitionAnimationControllerContext
        {
            PreviewBorder = PreviewBorder,
            PreviewBorderScale = PreviewBorderScale,
            PreviewContentGrid = PreviewContentGrid,
            PreviewContentScale = PreviewContentScale,
            NoDevicePlaceholder = NoDevicePlaceholder,
            IsSplashActive = () => IsLaunchSplashActive,
            StopPreviewFadeInTimer = StopPreviewFadeInTimer,
            StartPreviewStartupOverlay = StartPreviewStartupOverlay,
            StopPreviewStartupOverlay = StopPreviewStartupOverlay,
            FadeOutVideoFrameShadow = FadeOutVideoFrameShadow,
            FadeInVideoFrameShadow = FadeInVideoFrameShadow,
        });
    }

    private void ResetPreviewContentTransform()
        => _previewTransitionAnimationController.ResetPreviewContentTransform();

    private Task AnimatePreviewOutAsync()
        => _previewTransitionAnimationController.AnimatePreviewOutAsync();

    private Task AnimatePreviewInAsync()
        => _previewTransitionAnimationController.AnimatePreviewInAsync();

    private void RevealPreviewUnavailablePlaceholder()
    {
        _previewTransitionAnimationController.RevealUnavailablePlaceholder();
        DismissLaunchSplash("preview-unavailable");
    }

    // Shown only while the Flashback backend is buffering, which keeps capture open after preview
    // stops; enabled-but-idle Flashback (no device, never previewed, or a failed start) holds
    // nothing. The enabled setting hides it the moment Flashback is turned off, before the
    // lifecycle tick sees the backend stop. It follows those two properties alone, not the
    // placeholder reveal, so its state is already current whenever the placeholder shows.
    private void UpdateFlashbackKeepAliveHint()
        => FlashbackKeepAliveHintText.Visibility = ViewModel.IsFlashbackEnabled && ViewModel.IsFlashbackBuffering
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void InitializePreviewReinitTransitionController()
        => _previewReinitTransitionController = new PreviewReinitTransitionController();

    private bool IsPreviewReinitAnimating
        => _previewReinitTransitionController.IsAnimating;

    private async Task ViewModel_PreviewReinitRequested(string reason)
    {
        if (!ViewModel.IsPreviewing)
        {
            return;
        }

        _previewReinitTransitionController.BeginAnimateOut(reason, nameof(ViewModel_PreviewReinitRequested));
        await AnimatePreviewOutAsync();
    }

    private Task ViewModel_PreviewRendererStopRequested()
        => _previewRendererHostController.StopRendererForReinitTeardownAsync();

    private void HandlePreviewReinitializingChanged()
        => _previewReinitTransitionController.HandleReinitializingChanged(
            new PreviewReinitCompletionPresentationContext
            {
                IsPreviewReinitializing = ViewModel.IsPreviewReinitializing,
                IsPreviewing = ViewModel.IsPreviewing,
                IsFirstVisualConfirmed = IsPreviewFirstVisualConfirmed,
                AttemptLabel = PreviewStartupAttemptLabel,
                CallerName = nameof(HandleViewModelPropertyChangedAsync),
                UpdateDeviceApplyButtonState = UpdateDeviceApplyButtonState,
                RevealUnavailablePlaceholder = RevealPreviewUnavailablePlaceholder,
                StopPreviewStartupOverlay = StopPreviewStartupOverlay,
                ResetPreviewContentTransform = ResetPreviewContentTransform,
                ShowStartPreviewButtonPresentation = ShowStartPreviewButtonPresentation,
            });

    private void InitializePreviewStartupSessionController()
        => _previewStartupSessionController = new PreviewStartupSessionController(new PreviewStartupSessionControllerContext
        {
            IsPreviewing = () => ViewModel.IsPreviewing,
            IsPreviewStopRequestedByUser = () => IsPreviewStopRequestedByUser,
            GetSelectedDeviceName = () => ViewModel.SelectedDevice?.Name,
            StopOverlay = StopPreviewStartupOverlay,
            StopFadeInTimer = StopPreviewFadeInTimer,
            ScheduleFadeIn = SchedulePreviewFadeIn,
            CompleteFirstVisualTransition = (attemptLabel, callerName) =>
                _previewReinitTransitionController.CompleteFirstVisualTransition(attemptLabel, callerName),
            ClearReinitTransitionForStartupReset = (preserveReinitAnimation, callerName) =>
                _previewReinitTransitionController.ClearForStartupReset(preserveReinitAnimation, callerName),
            Log = message => Logger.Log(message),
            CreateAttemptId = () => Guid.NewGuid().ToString("N"),
            GetUtcNow = () => DateTimeOffset.UtcNow,
            DispatcherQueue = _dispatcherQueue,
            IsWindowClosing = () => _isWindowClosing,
            GetTimeoutDiagnosticSnapshot = GetPreviewStartupTimeoutDiagnosticSnapshot,
            GetPlaybackSnapshotState = GetPreviewStartupPlaybackSnapshotState,
            GetStatusText = () => ViewModel.StatusText,
            SetStatusText = value => ViewModel.StatusText = value,
            StopPreviewForFailureAsync = _ => ViewModel.StopPreviewAsync(userInitiated: true, teardownPipeline: true),
            RunUiEventHandlerAsync = RunUiEventHandlerAsync
        });

    private string PreviewStartupAttemptLabel
        => _previewStartupSessionController.AttemptLabel;

    private string? PreviewStartupAttemptId
        => _previewStartupSessionController.AttemptId;

    private bool IsPreviewFirstVisualConfirmed
        => _previewStartupSessionController.FirstVisualConfirmed;

    private void SetPreviewStartupState(PreviewStartupState state, string? reason = null)
        => _previewStartupSessionController.SetStartupState(state, reason);

    private void MarkPreviewRendererAttached()
        => _previewStartupSessionController.MarkRendererAttached(DateTimeOffset.UtcNow);

    private void ConfirmPreviewFirstVisual(string source)
    {
        _previewStartupSessionController.ConfirmFirstVisual(source);
        if (IsPreviewFirstVisualConfirmed)
        {
            DismissLaunchSplash("first-visual");
        }
    }

    private void ResetPreviewStartupTracking(bool keepRecoveryCount = false, bool preserveReinitAnimation = false)
        => _previewStartupSessionController.ResetStartupTracking(keepRecoveryCount, preserveReinitAnimation);

    private void ResetPreviewSignalState()
        => _previewStartupSessionController.ResetSignalState();

    private void ConfigurePreviewStartupSignals(PreviewStartupStrategy strategy, PreviewStartupSignalFlags requiredSignals)
        => _previewStartupSessionController.ConfigureSignals(strategy, requiredSignals);

    private PreviewStartupPlaybackSnapshotState GetPreviewStartupPlaybackSnapshotState()
    {
        var renderer = _previewRendererHostController.Renderer;
        return new PreviewStartupPlaybackSnapshotState(
            renderer != null,
            renderer?.IsRendering == true,
            PreviewSwapChainPanel.Visibility.ToString());
    }

    private void StopPreviewStartupWatchdog()
        => _previewStartupSessionController.StopWatchdog();

    private void SchedulePreviewStartupFailureStop(string reason)
        => _previewStartupSessionController.ScheduleFailureStop(reason);

    private (string PlaceholderVisibility, string GpuVisibility, string CpuVisibility) GetPreviewStartupTimeoutDiagnosticSnapshot()
        => (
            NoDevicePlaceholder.Visibility.ToString(),
            PreviewSwapChainPanel.Visibility.ToString(),
            PreviewImage.Visibility.ToString());
}

internal sealed class MainWindowPropertyChangedRouterContext
{
    public required Func<string, bool> TryHandleCaptureSelection { get; init; }
    public required Func<string, bool> TryHandleStatusStrip { get; init; }
    public required Func<string, Task<bool>> TryHandlePreviewAsync { get; init; }
    public required Func<string, bool> TryHandleRecording { get; init; }
    public required Func<string, bool> TryHandleOutput { get; init; }
    public required Func<string, bool> TryHandleCaptureOption { get; init; }
    public required Func<string, bool> TryHandleAudio { get; init; }
    public required Func<string, bool> TryHandleShell { get; init; }
    public required Func<string, bool> TryHandleLiveSignal { get; init; }
    public required Func<string, bool> TryHandleFlashback { get; init; }
}

internal sealed class MainWindowPropertyChangedRouter
{
    private readonly MainWindowPropertyChangedRouterContext _context;

    public MainWindowPropertyChangedRouter(MainWindowPropertyChangedRouterContext context)
    {
        _context = context;
    }

    public void RouteSync(string? propertyNameValue)
    {
        var propertyName = propertyNameValue ?? string.Empty;

        if (_context.TryHandleCaptureSelection(propertyName) ||
            _context.TryHandleStatusStrip(propertyName))
        {
            return;
        }

        if (_context.TryHandleRecording(propertyName) ||
            _context.TryHandleOutput(propertyName) ||
            _context.TryHandleCaptureOption(propertyName) ||
            _context.TryHandleAudio(propertyName) ||
            _context.TryHandleShell(propertyName) ||
            _context.TryHandleLiveSignal(propertyName) ||
            _context.TryHandleFlashback(propertyName))
        {
            return;
        }
    }

    public async Task RouteAsync(string? propertyNameValue)
    {
        var propertyName = propertyNameValue ?? string.Empty;

        if (_context.TryHandleCaptureSelection(propertyName))
        {
            return;
        }

        if (_context.TryHandleStatusStrip(propertyName))
        {
            return;
        }

        if (await _context.TryHandlePreviewAsync(propertyName))
        {
            return;
        }

        if (_context.TryHandleRecording(propertyName))
        {
            return;
        }

        if (_context.TryHandleOutput(propertyName))
        {
            return;
        }

        if (_context.TryHandleCaptureOption(propertyName))
        {
            return;
        }

        if (_context.TryHandleAudio(propertyName))
        {
            return;
        }

        if (_context.TryHandleShell(propertyName))
        {
            return;
        }

        if (_context.TryHandleLiveSignal(propertyName))
        {
            return;
        }

        if (_context.TryHandleFlashback(propertyName))
        {
            return;
        }
    }
}
