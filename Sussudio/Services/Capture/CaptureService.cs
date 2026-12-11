using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Sussudio.Models;
using Sussudio.Services.Audio;
using Sussudio.Services.Capture.Mjpeg;
using Sussudio.Services.Contracts;
using Sussudio.Services.Flashback;
using Sussudio.Services.Gpu;
using Sussudio.Services.Preview;
using Sussudio.Services.Recording;
using Sussudio.Services.Runtime;
using Sussudio.Services.Telemetry;

namespace Sussudio.Services.Capture;

internal readonly record struct CaptureSnapshotProducerSignature(
    CaptureSessionState SessionState,
    bool IsInitialized,
    bool IsRecording,
    bool IsVideoPreviewActive,
    bool IsAudioPreviewActive,
    string? CurrentDeviceId,
    string? AudioDeviceId,
    uint? RequestedWidth,
    uint? RequestedHeight,
    double? RequestedFrameRate,
    string? RequestedFrameRateArg,
    uint? RequestedFrameRateNumerator,
    uint? RequestedFrameRateDenominator,
    string? RequestedPixelFormat,
    RecordingFormat? RequestedFormat,
    bool? RequestedHdrEnabled,
    int? RequestedHdrNominalPeakNits,
    int? RequestedHdrMaxCll,
    int? RequestedHdrMaxFall,
    string? RequestedHdrMasterDisplayMetadata,
    bool? RequestedAudioEnabled,
    bool? RequestedMicrophoneEnabled,
    string? RequestedAudioDeviceId,
    string? RequestedMicrophoneDeviceId,
    string? RequestedOutputPath,
    uint? ActualWidth,
    uint? ActualHeight,
    double? ActualFrameRate,
    string? ActualFrameRateArg,
    uint? ActualFrameRateNumerator,
    uint? ActualFrameRateDenominator,
    string? ActualPixelFormat,
    string? LastMfSourceReaderNegotiatedFormat,
    string? LastOutputPath,
    string LastFinalizeStatus,
    DateTimeOffset? LastFinalizeUtc,
    RecordingLifecyclePhase RecordingLifecyclePhase,
    RecordingFinalizeOutcome RecordingFinalizeOutcome,
    string LastFinalizeFailureCode,
    bool LastFinalizationVerificationCompleted,
    bool RecordingFinalizationCleanupPending,
    long LastFinalizationElapsedMs,
    string? LastRecordingRecoveryPath,
    string RecordingFinalizationProgressStage,
    DateTimeOffset? LastRecordingFinalizationProgressUtc,
    string? FlashbackExportOutputPath);

// High-level capture orchestrator. It owns the lifetime of video capture,
// WASAPI capture/playback, recording sinks, Flashback backend pieces, source
// telemetry, and the snapshots consumed by automation. CaptureSessionCoordinator
// serializes public transitions; this class enforces the actual resource order.
public partial class CaptureService : IDisposable, IAsyncDisposable
{
    private readonly SemaphoreSlim _sessionTransitionLock = new(1, 1);
    // Lock ordering: acquire _sessionTransitionLock before _flashbackBackendLeaseLock.
    private readonly SemaphoreSlim _flashbackBackendLeaseLock = new(1, 1);
    private readonly object _captureSnapshotProducerEpochLock = new();
    private readonly ISourceSignalTelemetryProvider _sourceTelemetryProvider;
    private readonly RecordingArtifactManager _artifactManager = new();
    private readonly Func<CancellationToken, Task> _rebuildRecordingSettingsBackendAsync;

    private int _isDisposed;
    private int _disposeRequested;
    private int _cleanupRequired;
    // What the pending cleanup must release; meaningful only while _cleanupRequired is set.
    // Writes are serialized by _sessionTransitionLock.
    private CaptureCleanupScope _retainedCleanupScope;
    // Fault injection for the late-cleanup live check: the first N pre-cleanup renderer handoffs fail before any
    // handler runs, as a renderer stop timeout does, and leave capture cleanup half done. 0 (default) is off.
    private readonly int _preCleanupFaultFailures = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_CAPTURE_FAULT_PRE_CLEANUP_FAILURES", 0, 0, 100);
    private int _preCleanupFaultCount;
    // Fault injection for the start-rollback live check: the first N fresh preview starts fail after their capture
    // is running and before the pipeline installs it, so the rollback starts from a capture nothing owns yet.
    // 0 (default) is off.
    private readonly int _previewInstallFaultFailures = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_CAPTURE_FAULT_PREVIEW_INSTALL_FAILURES", 0, 0, 100);
    private int _previewInstallFaultCount;
    // Fault injection for the audio-graph rollback live check: the first N fresh preview starts fail where they would
    // start the Flashback backend, after program audio and the microphone monitor started, whether or not Flashback
    // is enabled. 0 (default) is off.
    private readonly int _previewFlashbackFaultFailures = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_CAPTURE_FAULT_PREVIEW_FLASHBACK_FAILURES", 0, 0, 100);
    private int _previewFlashbackFaultCount;
    private readonly object _disposalLock = new();
    private readonly object _sharedD3DManagerLock = new();
    private SharedD3DDeviceManager? _sharedD3DManager;
    private Task? _disposalTask;
    private bool _isInitialized;
    // Writes are serialized by _sessionTransitionLock; unsynchronized reads from
    // the UI thread can see an at-worst one-frame-stale value (no crash/corruption).
    private bool _isRecording;
    private bool _isVideoPreviewActive;
    private bool _isAudioPreviewActive;
    private readonly CaptureSessionStateMachine _sessionStateMachine = new();
    private CaptureDevice? _currentDevice;
    private CaptureSettings? _currentSettings;
    private SourceSignalTelemetrySnapshot _latestSourceTelemetry = SourceSignalTelemetrySnapshot.CreateUnavailable("telemetry-not-started");
    private readonly CaptureRecordingBackendResources _recordingBackend = new();
    private readonly FlashbackBackendResources _flashbackBackend;

    // Flashback uses a preview-owned continuous encoder when the user is not
    // recording, but can also become the recording backend. These flags track
    // deferred enable/settings changes so recording stop can restore the safe
    // preview backend without mutating capture topology mid-recording.
    private volatile bool _flashbackEnabled = true;
    private bool _hasAv1Nvenc;
    private bool _pendingFlashbackSettingsChange;
    private bool _pendingFlashbackEnableAfterRecording;
    private long _flashbackRecordingStartBytes;
    private readonly PreviewAudioGraphResources _previewAudioGraph = new();

    private string? _micMonitorDeviceId;
    private string? _micMonitorDeviceName;
    private bool _micMonitorEnabled;
    private int _fatalCleanupInProgress;
    private int _flashbackCleanupInProgress;
    private int _flashbackRecordingStartInProgress;
    private int _flashbackRecordingFinalizeInProgress;
    private readonly CaptureVideoPipelineResources _videoPipeline = new();

    private readonly Stopwatch _recordingStopwatch = new();
    private RecordingIntegritySummary _lastRecordingIntegrity = RecordingIntegritySummary.NotStarted;
    private RecordingIntegrityCounterSnapshot? _recordingIntegrityCounterBaseline;
    private RecordingAudioIntegrityCounterSnapshot? _recordingIntegrityAudioBaseline;
    private readonly SemaphoreSlim _flashbackExportOperationLock = new(1, 1);
    private readonly FlashbackExportState _flashbackExport = new();
    private string? _audioDeviceId;
    private string? _audioDeviceName;
    private int _audioSwitchGeneration;
    private bool _mfConvertersDisabled;
    private uint? _actualWidth;
    private uint? _actualHeight;
    private double? _actualFrameRate;
    private string? _actualFrameRateArg;
    private uint? _actualFrameRateNumerator;
    private uint? _actualFrameRateDenominator;
    private string? _actualPixelFormat;
    private string _activeVideoInputPixelFormat = "nv12";
    private long _videoFramesDropped;
    private long _lastMfSourceReaderFramesDelivered;
    private long _lastMfSourceReaderFramesDropped;
    private string? _lastMfSourceReaderNegotiatedFormat;
    private readonly object _telemetryPollSync = new();

    // Telemetry is advisory and read-only: it gates UI choices and diagnostics
    // but must not block capture or recording. Polling has its own generation so
    // stale results from an old device/session cannot overwrite the live state.
    private CancellationTokenSource? _telemetryPollCts;
    private Task? _telemetryPollTask;
    private bool _sourceTelemetryPollingRequested;
    private long _telemetryPollGeneration;
    private long _sourceTelemetryEpoch;
    private long _captureSnapshotProducerEpoch;
    private CaptureSnapshotProducerSignature _lastCaptureSnapshotProducerSignature;
    private const int TelemetryPollIntervalMs = 500;
    // Source (XU) telemetry is 24 to 52 synchronous USB control transfers to the streaming
    // device per refresh. The A/V drift sample keeps the 500 ms tick; the device is asked
    // every fourth tick (2 s), starting with the first.
    private const int SourceTelemetryRefreshEveryTicks = 4;
    private const int TelemetryPollStopDrainTimeoutMs = 750;

    public event EventHandler<string>? StatusChanged;
    public event EventHandler<CaptureErrorEventArgs>? ErrorOccurred;
    public event Func<CancellationToken, Task>? PreCleanupRequested;
    public event EventHandler<ulong>? FrameCaptured;
    public event EventHandler<AudioLevelEventArgs>? AudioLevelUpdated;
    public event EventHandler<AudioLevelEventArgs>? MicrophoneAudioLevelUpdated;
    public event EventHandler<SourceSignalTelemetrySnapshot>? SourceTelemetryUpdated;

    public bool IsRecording => _isRecording;
    public bool IsInitialized => _isInitialized;
    public bool IsVideoPreviewActive => _isVideoPreviewActive;
    public bool IsAudioPreviewActive => _isAudioPreviewActive;

    /// <summary>
    /// True while a video capture pipeline is open: during preview or recording, and after
    /// a normal preview stop that keeps capture running for Flashback. A teardown, device
    /// change, or Flashback disable with nothing else running closes it.
    /// </summary>
    public bool IsVideoCaptureOpen => _videoPipeline.Capture != null;

    public Task? GetPendingDeferredCaptureCleanupTask() => _videoPipeline.PendingDeferredCaptureCleanupTask;
    public CaptureSessionState SessionState => CurrentSessionState;
    public long SessionGeneration => CaptureSnapshotProducerEpoch();

    private CaptureSessionState CurrentSessionState
        => _sessionStateMachine.State;

    private long CurrentSessionGeneration
        => _sessionStateMachine.Generation;

    internal bool IsCaptureErrorCurrent(CaptureErrorOrigin origin)
        => Volatile.Read(ref _isDisposed) == 0 && (origin.Kind switch
        {
            CaptureErrorOriginKind.SessionTransition => CurrentSessionGeneration == origin.Generation,
            CaptureErrorOriginKind.AudioCaptureRegistration => _previewAudioGraph.IsCaptureErrorCurrent(origin),
            _ => false
        });

    private void PublishCaptureError(Exception exception, CaptureErrorOrigin origin)
    {
        if (IsCaptureErrorCurrent(origin))
        {
            ErrorOccurred?.Invoke(this, new CaptureErrorEventArgs(exception, origin));
        }
    }

    private long CaptureSnapshotProducerEpoch()
    {
        lock (_captureSnapshotProducerEpochLock)
        {
            var signature = BuildCaptureSnapshotProducerSignature();
            if (!_lastCaptureSnapshotProducerSignature.Equals(signature))
            {
                _lastCaptureSnapshotProducerSignature = signature;
                Interlocked.Increment(ref _captureSnapshotProducerEpoch);
            }

            return Interlocked.Read(ref _captureSnapshotProducerEpoch);
        }
    }

    private CaptureSnapshotProducerSignature BuildCaptureSnapshotProducerSignature()
    {
        var settings = _recordingBackend.SettingsSnapshot ?? _currentSettings;
        var recordingOutcome = CaptureRecordingOutcomeSnapshot();
        return new CaptureSnapshotProducerSignature(
            CurrentSessionState,
            _isInitialized,
            _isRecording,
            _isVideoPreviewActive,
            _isAudioPreviewActive,
            _currentDevice?.Id,
            _audioDeviceId,
            settings?.Width,
            settings?.Height,
            settings?.FrameRate,
            settings?.RequestedFrameRateArg,
            settings?.RequestedFrameRateNumerator,
            settings?.RequestedFrameRateDenominator,
            settings?.RequestedPixelFormat,
            settings?.Format,
            settings?.HdrEnabled,
            settings?.HdrNominalPeakNits,
            settings?.HdrMaxCll,
            settings?.HdrMaxFall,
            settings?.HdrMasterDisplayMetadata,
            settings?.AudioEnabled,
            settings?.MicrophoneEnabled,
            settings?.AudioDeviceId,
            settings?.MicrophoneDeviceId,
            settings?.OutputPath,
            _actualWidth,
            _actualHeight,
            _actualFrameRate,
            _actualFrameRateArg,
            _actualFrameRateNumerator,
            _actualFrameRateDenominator,
            _actualPixelFormat,
            _lastMfSourceReaderNegotiatedFormat,
            recordingOutcome.OutputPath,
            recordingOutcome.FinalizeStatus,
            recordingOutcome.FinalizeUtc,
            recordingOutcome.LifecyclePhase,
            recordingOutcome.FinalizeOutcome,
            recordingOutcome.FailureCode,
            recordingOutcome.VerificationCompleted,
            recordingOutcome.CleanupPending,
            recordingOutcome.FinalizationElapsedMs,
            recordingOutcome.RecoveryPath,
            recordingOutcome.ProgressStage,
            recordingOutcome.LastProgressUtc,
            _flashbackExport.OutputPath);
    }

    // A cleanup that failed part way (the renderer handoff timed out) keeps its owners and leaves
    // _cleanupRequired set. Finishing it re-runs the same scope, so a failed preview teardown is
    // finished as a teardown, never escalated into a full cleanup.
    private enum CaptureCleanupScope
    {
        // DisposePreviewPipelineAsync: capture stays initialized and Flashback segments are retired.
        PreviewPipeline,
        // CleanupCoreAsync: capture is uninitialized and Flashback segments are purged.
        FullCapture,
    }

    private void MarkCleanupRequired(CaptureCleanupScope scope)
    {
        // A full cleanup supersedes a pending pipeline teardown; a renderer handoff that fails
        // inside a full cleanup must not narrow it back to a teardown.
        if (Interlocked.Exchange(ref _cleanupRequired, 1) == 0 || scope == CaptureCleanupScope.FullCapture)
        {
            _retainedCleanupScope = scope;
        }
    }

    private Task FinishRetainedCleanupAsync(CancellationToken cancellationToken)
        => _retainedCleanupScope == CaptureCleanupScope.FullCapture
            ? CleanupCoreAsync(cancellationToken)
            : DisposePreviewPipelineAsync(cancellationToken, purgeFlashbackSegments: false);

    // finishesRetainedCleanup is the widest pending cleanup this transition may finish before it
    // runs. Null refuses any pending cleanup, so no transition runs over retained resources.
    private async Task RunTransitionAsync(
        CaptureSessionState transitionState,
        Func<CancellationToken, Task> action,
        CancellationToken cancellationToken = default,
        CaptureCleanupScope? finishesRetainedCleanup = null)
    {
        ThrowIfDisposed();
        await _sessionTransitionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _cleanupRequired) != 0 && transitionState != CaptureSessionState.CleaningUp)
            {
                var scope = _retainedCleanupScope;
                if (finishesRetainedCleanup is not { } widestScope || scope > widestScope)
                {
                    throw new InvalidOperationException("Capture cleanup must complete before starting another session transition.");
                }

                // Finish the half-done cleanup as its owner would have, then run the requested
                // transition under the same lock hold. If the finish fails, the transition never runs.
                Logger.Log($"CAPTURE_RETAINED_CLEANUP_BEGIN requested={transitionState} scope={scope}");
                EnterCleanupState();
                await FinishRetainedCleanupAsync(cancellationToken).ConfigureAwait(false);
                ResolveSessionSteadyState();
                Logger.Log($"CAPTURE_RETAINED_CLEANUP_COMPLETED requested={transitionState} scope={scope} initialized={_isInitialized}");
            }

            EnterTransitionState(transitionState);
            await action(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ResolveSessionSteadyState();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (Volatile.Read(ref _cleanupRequired) != 0) EnterFaultedState();
            else ResolveSessionSteadyState();
            throw;
        }
        catch (Exception ex)
        {
            EnterFaultedState();
            PublishCaptureError(ex, new CaptureErrorOrigin(CaptureErrorOriginKind.SessionTransition, CurrentSessionGeneration));
            throw;
        }
        finally
        {
            ReleaseSemaphoreBestEffort(_sessionTransitionLock, "session_transition");
        }
    }

    private CaptureSessionSteadyStateInputs BuildSteadyStateInputs()
        => new(
            _isDisposed != 0,
            _isRecording,
            _isVideoPreviewActive,
            _isAudioPreviewActive,
            _isInitialized);

    private void EnterTransitionState(CaptureSessionState transitionState)
        => _sessionStateMachine.EnterTransition(transitionState);

    private void EnterCleanupState()
        => _sessionStateMachine.EnterCleanup();

    private void ResolveSessionSteadyState()
        => _sessionStateMachine.ResolveSteadyState(BuildSteadyStateInputs());

    private void EnterFaultedState()
        => _sessionStateMachine.EnterFaulted();

    private void EnterDisposedState()
        => _sessionStateMachine.EnterDisposed();

    private void ResetSessionStateAfterCleanup()
        => _sessionStateMachine.ResetAfterCleanup(_isDisposed != 0);

    private void EnsureInitialized()
    {
        if (!_isInitialized)
        {
            throw new InvalidOperationException("Capture not initialized");
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposeRequested) != 0 || Volatile.Read(ref _isDisposed) != 0)
        {
            throw new ObjectDisposedException(nameof(CaptureService));
        }
    }

    public Task InitializeAsync(CaptureDevice device, CaptureSettings settings, CancellationToken cancellationToken = default)
        => RunTransitionAsync(CaptureSessionState.Initializing, async transitionToken =>
        {
            _currentDevice = device;
            _currentSettings = settings;
            _audioDeviceId = settings.UseCustomAudioInput ? settings.AudioDeviceId : device.AudioDeviceId;
            _audioDeviceName = settings.UseCustomAudioInput ? settings.AudioDeviceName : device.AudioDeviceName;
            _actualWidth = settings.Width;
            _actualHeight = settings.Height;
            _actualFrameRate = settings.FrameRate;
            _actualFrameRateNumerator = settings.RequestedFrameRateNumerator;
            _actualFrameRateDenominator = settings.RequestedFrameRateDenominator;
            _actualFrameRateArg = settings.RequestedFrameRateArg ?? settings.FrameRate.ToString("0.###");
            _actualPixelFormat = settings.RequestedPixelFormat ?? (settings.HdrEnabled ? "P010" : "NV12");
            _activeVideoInputPixelFormat = settings.HdrEnabled ? "p010le" : "nv12";
            Interlocked.Exchange(ref _videoFramesDropped, 0);
            ResetAvSyncDriftBaseline();
            ResetCachedMjpegTimingMetrics();
            _latestSourceTelemetry = BuildFallbackTelemetry();
            await RefreshSourceTelemetryAsync(transitionToken).ConfigureAwait(false);
            TryCorrectFrameRateFromTelemetry();
            _isInitialized = true;
            StartupTiming.MarkOnce("capture_initialized");
            StatusChanged?.Invoke(this, StatusMessages.DeviceReady);
        }, cancellationToken, finishesRetainedCleanup: CaptureCleanupScope.FullCapture);

    public CaptureService() : this(new ProcessSupervisor(), null)
    {
    }

    internal CaptureService(
        IProcessSupervisor processSupervisor,
        ISourceSignalTelemetryProvider? sourceSignalTelemetryProvider = null,
        Func<CancellationToken, Task>? rebuildRecordingSettingsBackendAsync = null)
    {
        _flashbackBackend = new FlashbackBackendResources(
            _flashbackExportOperationLock,
            OnFlashbackBackendFatalError,
            OnFlashbackFrameEncoded);
        _ = processSupervisor;
        _sourceTelemetryProvider = sourceSignalTelemetryProvider ?? CreateDefaultTelemetryProvider();
        _rebuildRecordingSettingsBackendAsync = rebuildRecordingSettingsBackendAsync ?? RebuildFlashbackPreviewBackendForSettingsChangeAsync;
    }

    private static ISourceSignalTelemetryProvider CreateDefaultTelemetryProvider()
    {
        return new NativeXuAtCommandProvider();
    }

    private readonly object _recordingFailureTelemetryLock = new();
    private bool _lastRecordingEncodingFailed;
    private string? _lastRecordingEncodingFailureType;
    private string? _lastRecordingEncodingFailureMessage;
    private bool _lastFlashbackEncodingFailed;
    private string? _lastFlashbackEncodingFailureType;
    private string? _lastFlashbackEncodingFailureMessage;

    public Task CleanupAsync(CancellationToken cancellationToken = default)
        => RunTransitionAsync(CaptureSessionState.CleaningUp, CleanupCoreAsync, cancellationToken);

    private async Task CleanupForDisposalAsync()
    {
        await _sessionTransitionLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            EnterCleanupState();
            await CleanupCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            EnterFaultedState();
            throw;
        }
        finally
        {
            ReleaseSemaphoreBestEffort(_sessionTransitionLock, "dispose_cleanup");
        }

        DisposeOrDeferSharedD3DManager();
        Volatile.Write(ref _isDisposed, 1);
        DisposeCoordinationLocksBestEffort();
        EnterDisposedState();
    }

    private static int _sharedD3DStartupPrewarmStarted;
    private static Task<SharedD3DDeviceManager?>? _prewarmedSharedD3DManagerTask;

    internal static void BeginSharedD3DStartupPrewarm()
    {
        if (Interlocked.Exchange(ref _sharedD3DStartupPrewarmStarted, 1) != 0)
        {
            return;
        }

        _prewarmedSharedD3DManagerTask = Task.Run<SharedD3DDeviceManager?>(() =>
        {
            try
            {
                var manager = new SharedD3DDeviceManager();
                StartupTiming.MarkOnce("prewarm_shared_d3d_done");
                return manager;
            }
            catch (Exception ex)
            {
                Logger.Log($"STARTUP_PREWARM_D3D_WARN type={ex.GetType().Name} msg='{ex.Message}'");
                return null;
            }
        });
    }

    internal static void DisposeUnconsumedPrewarmedSharedD3D()
    {
        var task = Interlocked.Exchange(ref _prewarmedSharedD3DManagerTask, null);
        if (task == null)
        {
            return;
        }

        if (task.IsCompleted)
        {
            DisposePrewarmedSharedD3DResult(task);
            return;
        }

        _ = task.ContinueWith(
            static completed => DisposePrewarmedSharedD3DResult(completed),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static SharedD3DDeviceManager? TryTakePrewarmedSharedD3DManager()
    {
        var task = Interlocked.Exchange(ref _prewarmedSharedD3DManagerTask, null);
        if (task == null)
        {
            return null;
        }

        try
        {
            var manager = task.GetAwaiter().GetResult();
            if (manager != null && manager.IsDeviceRemoved)
            {
                manager.Dispose();
                return null;
            }

            return manager;
        }
        catch (Exception ex)
        {
            Logger.Log($"STARTUP_PREWARM_D3D_TAKE_WARN type={ex.GetType().Name} msg='{ex.Message}'");
            return null;
        }
    }

    private static void DisposePrewarmedSharedD3DResult(Task<SharedD3DDeviceManager?> task)
    {
        if (!task.IsCompletedSuccessfully)
        {
            return;
        }

        try
        {
            task.Result?.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Log($"STARTUP_PREWARM_D3D_DISPOSE_WARN type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    // Reuses one hardware D3D11 device + IMFDXGIDeviceManager across preview reinits
    // and recording sessions so mode switches do not allocate and abandon a fresh
    // driver context (~350-550 MB + ~16 threads) on every format transition.
    private SharedD3DDeviceManager GetOrCreateSharedD3DManager()
    {
        lock (_sharedD3DManagerLock)
        {
            if (_sharedD3DManager != null)
            {
                if (!_sharedD3DManager.IsDeviceRemoved)
                {
                    return _sharedD3DManager;
                }

                // A removed device cannot be reset while MF readers may still hold handles;
                // drop the dead wrapper and allocate a fresh device for the next session.
                Logger.Log("SHARED_D3D_DEVICE_REPLACE reason=device_removed");
                _sharedD3DManager = null;
            }

            _sharedD3DManager = TryTakePrewarmedSharedD3DManager() ?? new SharedD3DDeviceManager();
            return _sharedD3DManager;
        }
    }

    internal void AbandonSharedD3DManager(string reason)
    {
        SharedD3DDeviceManager? abandoned;
        lock (_sharedD3DManagerLock)
        {
            abandoned = _sharedD3DManager;
            _sharedD3DManager = null;
        }

        if (abandoned != null)
        {
            // Deliberately do not dispose: a wedged native thread on this multithread-protected
            // device could hold the device lock and stall or crash concurrent disposal.
            Logger.Log($"SHARED_D3D_DEVICE_ABANDONED reason='{reason}'");
        }
    }

    private void DisposeOrDeferSharedD3DManager()
    {
        SharedD3DDeviceManager? manager;
        lock (_sharedD3DManagerLock)
        {
            manager = _sharedD3DManager;
            _sharedD3DManager = null;
        }

        if (manager == null)
        {
            return;
        }

        var pendingCapture = _videoPipeline.PendingDeferredCaptureCleanupTask;
        var pendingLibAv = _recordingBackend.PendingLibAvDrainTask;
        if (pendingCapture is { IsCompleted: false } || pendingLibAv is { IsCompleted: false })
        {
            var waits = new List<Task>(2);
            if (pendingCapture is { IsCompleted: false }) waits.Add(pendingCapture);
            if (pendingLibAv is { IsCompleted: false }) waits.Add(pendingLibAv);
            _ = Task.WhenAll(waits).ContinueWith(
                static (_, state) =>
                {
                    try
                    {
                        ((SharedD3DDeviceManager)state!).Dispose();
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"SHARED_D3D_DEVICE_DEFERRED_DISPOSE_WARN type={ex.GetType().Name} msg='{ex.Message}'");
                    }
                },
                manager,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return;
        }

        try
        {
            manager.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Log($"SHARED_D3D_DEVICE_DISPOSE_WARN type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    public void Dispose()
    {
        var timeoutMs = EnvironmentHelpers.GetIntFromEnv(
            "SUSSUDIO_CAPTURE_SERVICE_DISPOSE_TIMEOUT_MS", 30000, 1000, 300000);
        GetOrStartDisposalTask().WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).GetAwaiter().GetResult();
    }

    public ValueTask DisposeAsync()
        => new(GetOrStartDisposalTask());

    private Task GetOrStartDisposalTask()
    {
        lock (_disposalLock)
        {
            Volatile.Write(ref _disposeRequested, 1);
            // A caller timeout does not finish cleanup. Keep that attempt owned;
            // only a completed failure permits another disposal attempt.
            if (_disposalTask == null || _disposalTask.IsFaulted || _disposalTask.IsCanceled)
            {
                _disposalTask = Task.Run(CleanupForDisposalAsync);
            }

            return _disposalTask;
        }
    }

    private async Task CleanupCoreAsync(CancellationToken transitionToken)
    {
        CancelDeferredFlashbackStartup();
        MarkCleanupRequired(CaptureCleanupScope.FullCapture);
        // Recording finalization can release capture too, so the renderer must
        // acknowledge its stop before any cleanup helper receives ownership.
        await StopPreviewRendererBeforeCaptureCleanupAsync(transitionToken).ConfigureAwait(false);
        var cancellationRequested = false;
        var preserveFlashbackSegmentsAfterFailedRecordingFinalize = false;
        if (_isRecording || _recordingBackend.HasActiveBackend)
        {
            var stoppingFlashbackRecording = IsFlashbackRecordingBackendActive();
            try
            {
                transitionToken.ThrowIfCancellationRequested();
                PublishRecordingFinalizingOutcome();
                StatusChanged?.Invoke(this, StatusMessages.FinalizingRecording);
                var result = await StopAndDisposeRecordingBackendAsync(
                    "Stopped during cleanup",
                    emergency: false,
                    CancellationToken.None).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    Logger.Log($"Cleanup stop reported issues: {result.StatusMessage}");
                    if (stoppingFlashbackRecording)
                    {
                        _flashbackBackend.PreserveRecoverySegments("cleanup_stop_failed");
                        preserveFlashbackSegmentsAfterFailedRecordingFinalize = true;
                    }
                }
            }
            catch (OperationCanceledException) when (transitionToken.IsCancellationRequested)
            {
                cancellationRequested = true;
                if (stoppingFlashbackRecording)
                {
                    _flashbackBackend.PreserveRecoverySegments("cleanup_stop_cancelled");
                    preserveFlashbackSegmentsAfterFailedRecordingFinalize = true;
                }
            }
        }

        _recordingBackend.ClearPendingLibAvDrainIfCompletedSuccessfully();

        try
        {
            if (preserveFlashbackSegmentsAfterFailedRecordingFinalize)
            {
                Logger.Log("FLASHBACK_CLEANUP_PRESERVE_SEGMENTS reason=recording_finalize_failed");
            }

            await DisposeFlashbackPreviewBackendAsync(
                    transitionToken,
                    purgeSegments: !preserveFlashbackSegmentsAfterFailedRecordingFinalize)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_CLEANUP_DISPOSE_WARN type={ex.GetType().Name} msg='{ex.Message}'");
        }

        var pendingLibAvDrainTask = _recordingBackend.PendingLibAvDrainTask;
        var unifiedVideoCapture = _videoPipeline.Capture;
        if (unifiedVideoCapture != null)
        {
            try
            {
                CacheMjpegTimingMetrics(unifiedVideoCapture);
                _lastMfSourceReaderFramesDelivered = unifiedVideoCapture.VideoFramesArrived;
                _lastMfSourceReaderFramesDropped = unifiedVideoCapture.VideoFramesDropped;
                _lastMfSourceReaderNegotiatedFormat = unifiedVideoCapture.NegotiatedFormat;
                DetachUnifiedVideoCapture(unifiedVideoCapture);
                if (pendingLibAvDrainTask is { IsCompleted: false })
                {
                    var captureCleanupTask = _videoPipeline.ScheduleDeferredUnifiedVideoCaptureCleanup(
                        pendingLibAvDrainTask,
                        unifiedVideoCapture,
                        reason: "cleanup_after_deferred_recording");
                    SetPendingLibAvCleanupTask(
                        Task.WhenAll(pendingLibAvDrainTask, captureCleanupTask),
                        "LibAv+CaptureServiceCleanup");
                    _videoPipeline.ClearCapture();
                }
                else
                {
                    await unifiedVideoCapture.StopAsync().ConfigureAwait(false);
                    await unifiedVideoCapture.DisposeAsync().ConfigureAwait(false);
                    _videoPipeline.ClearCapture();
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"FLASHBACK_CLEANUP_UNIFIED_VIDEO_WARN type={ex.GetType().Name} msg='{ex.Message}'");
                throw;
            }
        }

        var wasapiCapture = _previewAudioGraph.ProgramCapture;
        _previewAudioGraph.ProgramCapture = null;
        _previewAudioGraph.DetachCapture(
            wasapiCapture,
            OnWasapiAudioLevelUpdated,
            _flashbackBackend.PlaybackController);
        if (wasapiCapture != null)
        {
            try
            {
                await wasapiCapture.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Log($"FLASHBACK_CLEANUP_WASAPI_WARN type={ex.GetType().Name} msg='{ex.Message}'");
            }
        }

        await DisposeMicrophoneCaptureAsync().ConfigureAwait(false);

        await StopTelemetryPollAsync().ConfigureAwait(false);
        _isVideoPreviewActive = false;
        _isAudioPreviewActive = false;
        _isInitialized = false;
        _currentDevice = null;
        _currentSettings = null;
        _recordingBackend.ClearContextAndSettings();
        ResetAvSyncDriftBaseline();
        ResetSessionStateAfterCleanup();
        Volatile.Write(ref _cleanupRequired, 0);

        if (cancellationRequested || transitionToken.IsCancellationRequested)
        {
            transitionToken.ThrowIfCancellationRequested();
        }
    }

    private async Task StopPreviewRendererBeforeCaptureCleanupAsync(CancellationToken cancellationToken)
    {
        if (_videoPipeline.Capture == null && _videoPipeline.PreviewFrameSink is not D3D11PreviewRenderer)
        {
            return;
        }

        try
        {
            if (_preCleanupFaultFailures > 0)
            {
                var faultCount = Interlocked.Increment(ref _preCleanupFaultCount);
                if (faultCount <= _preCleanupFaultFailures)
                {
                    Logger.Log($"CAPTURE_FAULT_PRE_CLEANUP_FAILED count={faultCount} of={_preCleanupFaultFailures}");
                    throw new InvalidOperationException("Injected fault: the pre-cleanup renderer handoff failed.");
                }
            }

            // The deadline only cancels admission to the UI queue. Once the UI
            // starts stopping the renderer, await the actual native fence/join.
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            admission.CancelAfter(TimeSpan.FromSeconds(2));
            var handlers = PreCleanupRequested;
            if (handlers != null)
            {
                foreach (Func<CancellationToken, Task> handler in handlers.GetInvocationList())
                {
                    await handler(admission.Token).ConfigureAwait(false);
                }
            }

            if (_videoPipeline.PreviewFrameSink is D3D11PreviewRenderer)
            {
                throw new InvalidOperationException("The preview renderer must stop and detach before capture cleanup.");
            }
        }
        catch
        {
            // Outside a named cleanup (start rollback, idle release after recording) the
            // handoff guards a preview pipeline release.
            MarkCleanupRequired(CaptureCleanupScope.PreviewPipeline);
            throw;
        }
    }

    private void ReleaseFlashbackBackendLeaseIfHeld(ref bool backendLeaseHeld)
    {
        if (!backendLeaseHeld)
        {
            return;
        }

        backendLeaseHeld = false;
        ReleaseSemaphoreBestEffort(_flashbackBackendLeaseLock, "flashback_backend_lease");
    }

    private void ReleaseFlashbackExportOperationLockIfHeld(ref bool exportOperationLockHeld)
    {
        if (!exportOperationLockHeld)
        {
            return;
        }

        exportOperationLockHeld = false;
        ReleaseSemaphoreBestEffort(_flashbackExportOperationLock, "flashback_export_operation");
    }

    private void DisposeCoordinationLocksBestEffort()
    {
        DisposeSemaphoreBestEffort(_sessionTransitionLock, "session_transition");
        DisposeSemaphoreBestEffort(_flashbackBackendLeaseLock, "flashback_backend_lease");
        DisposeSemaphoreBestEffort(_flashbackExportOperationLock, "flashback_export_operation");
    }

    private static void ReleaseSemaphoreBestEffort(SemaphoreSlim semaphore, string operation)
    {
        try
        {
            semaphore.Release();
        }
        catch (Exception ex)
        {
            Logger.Log($"CAPTURE_SERVICE_SEMAPHORE_RELEASE_WARN op={operation} type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private static void DisposeSemaphoreBestEffort(SemaphoreSlim semaphore, string operation)
    {
        try
        {
            semaphore.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Log($"CAPTURE_SERVICE_SEMAPHORE_DISPOSE_WARN op={operation} type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private static void ResumeFlashbackEvictionBestEffort(FlashbackBufferManager? bufferManager, string operation)
    {
        if (bufferManager == null)
        {
            return;
        }

        try
        {
            bufferManager.ResumeEviction();
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_EVICTION_RESUME_WARN op={operation} type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private void OnUnifiedVideoCaptureFatalError(object? sender, Exception ex)
    {
        Logger.Log($"UNIFIED_VIDEO_CAPTURE_FATAL type={ex.GetType().Name} msg={ex.Message}");
        if (Volatile.Read(ref _recordingFaultAttributionActive) != 0 ||
            Volatile.Read(ref _recordingAudioStartInProgress) != 0)
        {
            RecordLastRecordingFailure(ex);
        }

        if (_flashbackBackend.Sink != null)
        {
            RecordLastFlashbackFailure(ex);
        }

        BeginFatalCaptureCleanup(ex);
    }

    private void OnRecordingBackendFatalError(Exception ex)
    {
        Logger.Log($"RECORDING_BACKEND_FATAL type={ex.GetType().Name} msg={ex.Message}");
        if (Volatile.Read(ref _recordingFaultAttributionActive) != 0 ||
            Volatile.Read(ref _recordingAudioStartInProgress) != 0)
        {
            RecordLastRecordingFailure(ex);
        }

        BeginFatalCaptureCleanup(ex);
    }

    private void OnFlashbackBackendFatalError(Exception ex)
    {
        Logger.Log($"FLASHBACK_BACKEND_FATAL type={ex.GetType().Name} msg={ex.Message}");
        var flashbackIsRecordingBackend = IsFlashbackRecordingBackendOwnedByRecording();
        if (flashbackIsRecordingBackend)
        {
            RecordLastRecordingFailure(ex);
        }

        if (_flashbackBackend.Sink != null)
        {
            RecordLastFlashbackFailure(ex);
        }

        if (flashbackIsRecordingBackend)
        {
            BeginFatalCaptureCleanup(ex);
            return;
        }

        BeginFlashbackBackendCleanup(ex);
    }

    private void BeginFatalCaptureCleanup(Exception ex)
    {
        if (Interlocked.Exchange(ref _fatalCleanupInProgress, 1) != 0)
        {
            return;
        }

        var generationAtFault = CurrentSessionGeneration;

        _ = Task.Run(async () =>
        {
            try
            {
                await _sessionTransitionLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (CurrentSessionGeneration != generationAtFault)
                    {
                        Logger.Log("FATAL_CLEANUP_SKIP_STALE reason='session_generation_changed_before_cleanup'");
                        return;
                    }

                    EnterCleanupState();

                    try
                    {
                        await CleanupCoreAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    finally
                    {
                        EnterFaultedState();
                        PublishCaptureError(ex, new CaptureErrorOrigin(CaptureErrorOriginKind.SessionTransition, generationAtFault));
                    }
                }
                finally
                {
                    ReleaseSemaphoreBestEffort(_sessionTransitionLock, "fatal_capture_cleanup");
                }
            }
            catch (Exception cleanupEx)
            {
                Logger.Log($"Fatal capture cleanup warning: {cleanupEx.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _fatalCleanupInProgress, 0);
            }
        });
    }

    private void BeginFlashbackBackendCleanup(Exception ex)
    {
        // Preserve before the async cleanup task starts: a fatal error must never
        // destroy the user's DVR history. Idempotent, so the duplicate call some
        // callers already make before invoking this method is harmless. Setting
        // the flag makes DisposeFlashbackPreviewBackendAsync's purge short-circuit
        // and keeps FlashbackBufferManager.Dispose from deleting segment files;
        // bounded startup cleanup reclaims that disk space later instead.
        _flashbackBackend.PreserveRecoverySegments("backend_fatal");
        if (IsGpuDeviceLost(ex))
        {
            Logger.Log($"FLASHBACK_BACKEND_FATAL_DEVICE_LOST type={ex.GetType().Name} preserving_segments=true");
        }

        if (Volatile.Read(ref _fatalCleanupInProgress) != 0 ||
            Interlocked.Exchange(ref _flashbackCleanupInProgress, 1) != 0)
        {
            return;
        }

        var generationAtFault = CurrentSessionGeneration;

        _ = Task.Run(async () =>
        {
            try
            {
                await _sessionTransitionLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (CurrentSessionGeneration != generationAtFault)
                    {
                        Logger.Log("FLASHBACK_FATAL_CLEANUP_SKIP_STALE reason='session_generation_changed_before_cleanup'");
                        return;
                    }

                    var preserveDedicatedRecordingMic = _isRecording && !IsFlashbackRecordingBackendActive();
                    try
                    {
                        await DisposeFlashbackPreviewBackendAsync(
                            CancellationToken.None,
                            purgeSegments: false,
                            detachMicrophoneWriter: !preserveDedicatedRecordingMic).ConfigureAwait(false);
                    }
                    finally
                    {
                        try
                        {
                            StatusChanged?.Invoke(this, StatusMessages.FlashbackFailed(ex.Message));
                        }
                        catch (Exception statusEx)
                        {
                            try
                            {
                                Logger.Log($"FLASHBACK_FATAL_STATUS_PUBLISH_WARN type={statusEx.GetType().Name} msg={statusEx.Message}");
                            }
                            catch
                            {
                                // A logging failure must not prevent the restart attempt below.
                            }
                        }

                        try
                        {
                            TryScheduleFlashbackAutoRestart(ex, generationAtFault);
                        }
                        catch (Exception restartEx)
                        {
                            Logger.Log($"FLASHBACK_AUTO_RESTART_SCHEDULE_WARN cause={ex.GetType().Name} type={restartEx.GetType().Name} msg={restartEx.Message}");
                        }
                    }
                }
                finally
                {
                    ReleaseSemaphoreBestEffort(_sessionTransitionLock, "flashback_backend_cleanup");
                }
            }
            catch (Exception cleanupEx)
            {
                Logger.Log($"Flashback backend cleanup warning: {cleanupEx.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _flashbackCleanupInProgress, 0);
            }
        });
    }

    /// <summary>
    /// True for a GPU device-removed/hung/reset (TDR) HRESULT. The flashback
    /// rolling buffer is CPU-resident file data independent of GPU state, so on
    /// these it must survive backend cleanup rather than be purged.
    /// DEVICE_HUNG is included because the driver treats a hung GPU as a TDR
    /// reset (OS kills and recreates the device, buffer data intact).
    /// AUDCLNT_E_DEVICE_INVALIDATED and MF_E_* are excluded: not GPU TDR events.
    /// Unwraps one level of <see cref="AggregateException"/>, matching
    /// <c>App.IsRecoverableUnhandled</c>; deeper unwrap is a separate follow-up.
    /// </summary>
    private static bool IsGpuDeviceLost(Exception ex)
    {
        if (ex is AggregateException agg && agg.InnerExceptions.Count == 1 && agg.InnerException is not null)
        {
            ex = agg.InnerException;
        }

        if (ex is COMException com)
        {
            unchecked
            {
                return com.HResult == (int)0x887A0005   // DXGI_ERROR_DEVICE_REMOVED
                    || com.HResult == (int)0x887A0006   // DXGI_ERROR_DEVICE_HUNG
                    || com.HResult == (int)0x887A0007;  // DXGI_ERROR_DEVICE_RESET
            }
        }

        return false;
    }

    private void RecordLastRecordingFailure(Exception ex)
    {
        NotifyRecordingActivityStarted();
        lock (_recordingFailureTelemetryLock)
        {
            _lastRecordingEncodingFailed = true;
            _lastRecordingEncodingFailureType = ex.GetType().Name;
            _lastRecordingEncodingFailureMessage = ex.Message;
        }
    }

    private void RecordLastFlashbackFailure(Exception ex)
    {
        lock (_recordingFailureTelemetryLock)
        {
            _lastFlashbackEncodingFailed = true;
            _lastFlashbackEncodingFailureType = ex.GetType().Name;
            _lastFlashbackEncodingFailureMessage = ex.Message;
        }
    }

    private void ClearLastRecordingFailure()
    {
        lock (_recordingFailureTelemetryLock)
        {
            _lastRecordingEncodingFailed = false;
            _lastRecordingEncodingFailureType = null;
            _lastRecordingEncodingFailureMessage = null;
        }
    }

    private void ClearLastFlashbackFailure()
    {
        lock (_recordingFailureTelemetryLock)
        {
            _lastFlashbackEncodingFailed = false;
            _lastFlashbackEncodingFailureType = null;
            _lastFlashbackEncodingFailureMessage = null;
        }
    }

    private (
        bool RecordingFailed,
        string? RecordingFailureType,
        string? RecordingFailureMessage,
        bool FlashbackFailed,
        string? FlashbackFailureType,
        string? FlashbackFailureMessage) GetLastFailureTelemetry()
    {
        lock (_recordingFailureTelemetryLock)
        {
            return (
                _lastRecordingEncodingFailed,
                _lastRecordingEncodingFailureType,
                _lastRecordingEncodingFailureMessage,
                _lastFlashbackEncodingFailed,
                _lastFlashbackEncodingFailureType,
                _lastFlashbackEncodingFailureMessage);
        }
    }
}

// Resource holders owned by CaptureService. The service partials own transition
// policy and event projection; these classes own live capture/recording handles
// and their cleanup-adjacent state.
internal sealed class PreviewAudioGraphResources
{
    private PreviewAudioCaptureFaultSnapshot? _captureFault;
    private readonly object _captureErrorSync = new();
    private readonly Dictionary<WasapiAudioCapture, CaptureErrorRegistration> _captureErrorRegistrations = new();
    private long _captureErrorGeneration;

    private sealed record CaptureErrorRegistration(CaptureErrorOrigin Origin, EventHandler<Exception> Handler);

    public WasapiAudioCapture? ProgramCapture;
    public WasapiAudioCapture? MicrophoneCapture;
    public WasapiAudioPlayback? Playback;
    public float PreviewVolume = 1.0f;
    public bool IsMonitoringMuted;

    public void SetPreviewVolume(float volume)
    {
        PreviewVolume = Math.Clamp(volume, 0f, 1f);
        if (!IsMonitoringMuted)
        {
            Playback?.SetVolume(PreviewVolume);
        }
    }

    public void SetMonitoringMuted(bool muted)
    {
        IsMonitoringMuted = muted;
        Playback?.SetVolume(muted ? 0f : PreviewVolume);
    }

    public void AttachCaptureFailure(
        WasapiAudioCapture capture,
        string source,
        Action<Exception, CaptureErrorOrigin, string> onCaptureFailed)
    {
        lock (_captureErrorSync)
        {
            var origin = new CaptureErrorOrigin(CaptureErrorOriginKind.AudioCaptureRegistration, ++_captureErrorGeneration);
            EventHandler<Exception> handler = (_, exception) => onCaptureFailed(exception, origin, source);
            _captureErrorRegistrations.Add(capture, new CaptureErrorRegistration(origin, handler));
            capture.CaptureFailed += handler;
        }
    }

    public void DetachCaptureFailure(WasapiAudioCapture capture)
    {
        lock (_captureErrorSync)
        {
            // Invalidate before unsubscribe: a worker may already have copied the delegate.
            if (_captureErrorRegistrations.Remove(capture, out var registration))
            {
                capture.CaptureFailed -= registration.Handler;
            }
        }
    }

    public bool IsCaptureErrorCurrent(CaptureErrorOrigin origin)
    {
        lock (_captureErrorSync)
        {
            foreach (var registration in _captureErrorRegistrations.Values)
            {
                if (registration.Origin == origin)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public void RecordCaptureFault(string source, Exception ex)
    {
        Volatile.Write(
            ref _captureFault,
            new PreviewAudioCaptureFaultSnapshot(true, source, $"{source}: {ex.Message}"));
    }

    public void ResetCaptureFault()
    {
        Volatile.Write(ref _captureFault, null);
    }

    public PreviewAudioCaptureFaultSnapshot ConsumeCaptureFault()
    {
        return Interlocked.Exchange(ref _captureFault, null)
            ?? PreviewAudioCaptureFaultSnapshot.None;
    }

    public async Task StartPlaybackAsync(
        FlashbackPlaybackController? flashbackPlaybackController,
        CancellationToken cancellationToken = default)
    {
        var capture = ProgramCapture;
        if (capture == null)
        {
            return;
        }

        var playback = Playback;
        if (playback == null)
        {
            var newPlayback = new WasapiAudioPlayback();
            try
            {
                await newPlayback.InitializeAsync(cancellationToken).ConfigureAwait(false);
                newPlayback.SetVolume(0);
                newPlayback.Start();
                Playback = newPlayback;
                Logger.Log("WASAPI audio playback started.");
                newPlayback.SetVolume(IsMonitoringMuted ? 0f : PreviewVolume);
                playback = newPlayback;
            }
            catch (Exception ex)
            {
                Logger.Log($"WASAPI_PLAYBACK_START_FAIL type={ex.GetType().Name} msg='{ex.Message}'");
                if (ReferenceEquals(Playback, newPlayback))
                {
                    Playback = null;
                }

                StopPlaybackBestEffort(newPlayback, "start_fail");
                DisposePlaybackBestEffort(newPlayback);
                throw;
            }
        }

        try
        {
            capture.SetPlayback(playback);
        }
        catch (Exception ex)
        {
            Logger.Log($"WASAPI_PLAYBACK_ATTACH_FAIL type={ex.GetType().Name} msg='{ex.Message}'");
            StopPlayback(flashbackPlaybackController);
            throw;
        }

        // WASAPI starts after Flashback init; keep the playback controller's
        // audio references synchronized once playback becomes available.
        flashbackPlaybackController?.UpdateAudioComponents(playback, capture);
    }

    public void StopPlayback(FlashbackPlaybackController? flashbackPlaybackController)
    {
        flashbackPlaybackController?.UpdateAudioComponents(null, null);
        var playback = Playback;
        Playback = null;
        SafeClearCapturePlayback(ProgramCapture, "stop_playback");
        if (playback != null)
        {
            StopPlaybackBestEffort(playback, "stop_playback");
            DisposePlaybackBestEffort(playback);
        }
    }

    public void DetachCapture(
        WasapiAudioCapture? capture,
        EventHandler<AudioLevelEventArgs> audioLevelUpdated,
        FlashbackPlaybackController? flashbackPlaybackController)
    {
        if (capture == null)
        {
            StopPlayback(flashbackPlaybackController);
            return;
        }

        DetachCaptureFailure(capture);
        capture.AudioLevelUpdated -= audioLevelUpdated;
        SafeClearCapturePlayback(capture, "detach_capture");
        StopPlayback(flashbackPlaybackController);
    }

    private static void SafeClearCapturePlayback(WasapiAudioCapture? capture, string operation)
    {
        if (capture == null)
        {
            return;
        }

        try
        {
            capture.SetPlayback(null);
        }
        catch (Exception ex)
        {
            Logger.Log($"WASAPI audio playback detach warning op={operation}: {ex.Message}");
        }
    }

    private static void DisposePlaybackBestEffort(WasapiAudioPlayback playback)
    {
        try
        {
            playback.Dispose();
            Logger.Log("WASAPI audio playback disposed.");
        }
        catch (Exception ex)
        {
            Logger.Log($"WASAPI audio playback dispose warning: {ex.Message}");
        }
    }

    private static void StopPlaybackBestEffort(WasapiAudioPlayback playback, string operation)
    {
        try
        {
            playback.Stop();
        }
        catch (Exception ex)
        {
            Logger.Log($"WASAPI audio playback stop warning op={operation}: {ex.Message}");
        }
    }
}

internal sealed class CaptureRecordingBackendResources
{
    public LibAvRecordingSink? LibAvSink { get; set; }
    public IRecordingSink? Sink { get; set; }
    public RecordingContext? Context { get; set; }
    public CaptureSettings? SettingsSnapshot { get; set; }
    public Task? PendingLibAvDrainTask { get; set; }

    public bool HasActiveBackend => Sink != null || LibAvSink != null;

    public bool IsFlashbackBackend(FlashbackEncoderSink? flashbackSink)
        => ReferenceEquals(Sink, flashbackSink);

    public void InstallLibAv(
        LibAvRecordingSink libAvSink,
        IRecordingSink recordingSink,
        RecordingContext context,
        CaptureSettings settings)
    {
        LibAvSink = libAvSink;
        Sink = recordingSink;
        Context = context;
        SettingsSnapshot = settings;
        PendingLibAvDrainTask = null;
    }

    public void InstallFlashback(
        FlashbackEncoderSink flashbackSink,
        RecordingContext context,
        CaptureSettings settings)
    {
        Sink = flashbackSink;
        LibAvSink = null;
        Context = context;
        SettingsSnapshot = settings;
        PendingLibAvDrainTask = null;
    }

    public ActiveRecordingBackend DetachLibAvBackend()
    {
        var backend = new ActiveRecordingBackend(Sink, LibAvSink, Context);
        Sink = null;
        LibAvSink = null;
        PendingLibAvDrainTask = null;
        return backend;
    }

    public RecordingContext? DetachFlashbackBackend()
    {
        var context = Context;
        Sink = null;
        return context;
    }

    public void ClearActiveBackend()
    {
        Sink = null;
        LibAvSink = null;
        PendingLibAvDrainTask = null;
    }

    public void ClearContextAndSettings()
    {
        Context = null;
        SettingsSnapshot = null;
    }

    public void ClearPendingLibAvDrainIfCompletedSuccessfully()
    {
        if (PendingLibAvDrainTask?.IsCompletedSuccessfully == true)
        {
            PendingLibAvDrainTask = null;
        }
    }

    public void ThrowIfPendingLibAvDrainBlocksReentry()
    {
        var pendingLibAvDrainTask = PendingLibAvDrainTask;
        if (pendingLibAvDrainTask == null)
        {
            return;
        }

        if (pendingLibAvDrainTask.IsCompletedSuccessfully)
        {
            PendingLibAvDrainTask = null;
            return;
        }

        if (pendingLibAvDrainTask.IsFaulted)
        {
            throw new InvalidOperationException(
                "Previous recording backend failed to finalize cleanly. Check the logs and retry.",
                pendingLibAvDrainTask.Exception?.GetBaseException());
        }

        if (pendingLibAvDrainTask.IsCanceled)
        {
            throw new InvalidOperationException("Previous recording backend cleanup was canceled. Check the logs and retry.");
        }

        throw new InvalidOperationException("Previous recording backend is still finalizing. Please wait a moment and try again.");
    }

    internal readonly record struct ActiveRecordingBackend(
        IRecordingSink? Sink,
        LibAvRecordingSink? LibAvSink,
        RecordingContext? Context);
}

internal sealed class CaptureVideoPipelineResources
{
    private static readonly int DeferredCaptureCleanupSinkTimeoutMs = 5000;

    public UnifiedVideoCapture? Capture { get; set; }
    public IPreviewFrameSink? PreviewFrameSink { get; set; }
    public Task? PendingDeferredCaptureCleanupTask { get; private set; }
    public UnifiedVideoCapture.MjpegPipelineTimingMetrics LastMjpegPipelineTimingMetrics { get; private set; }
    public ParallelMjpegDecodePipeline.PipelineTimingMetrics? LastFullMjpegPipelineTimingMetrics { get; private set; }

    public void InstallCapture(UnifiedVideoCapture capture)
    {
        Capture = capture;
    }

    public UnifiedVideoCapture? TakeCapture()
    {
        var capture = Capture;
        Capture = null;
        return capture;
    }

    public void ClearCapture()
    {
        Capture = null;
    }

    public void SetPreviewFrameSink(IPreviewFrameSink? sink)
    {
        PreviewFrameSink = sink;
        Capture?.SetPreviewSink(sink);
    }

    public void CacheMjpegTimingMetrics(UnifiedVideoCapture? capture)
    {
        if (capture == null)
        {
            return;
        }

        var timingSnapshot = capture.GetMjpegPipelineTimingSnapshot();
        LastMjpegPipelineTimingMetrics = timingSnapshot.Summary;
        LastFullMjpegPipelineTimingMetrics = timingSnapshot.Details;
    }

    public void ResetCachedMjpegTimingMetrics()
    {
        LastMjpegPipelineTimingMetrics = default;
        LastFullMjpegPipelineTimingMetrics = null;
    }

    public ParallelMjpegDecodePipeline.PipelineTimingMetrics? GetMjpegPipelineTimingDetails()
    {
        return Capture?.GetFullMjpegPipelineTimingMetrics() ?? LastFullMjpegPipelineTimingMetrics;
    }

    public CaptureMjpegTimingSnapshot GetMjpegTimingSnapshot(UnifiedVideoCapture? capture)
    {
        var timingSnapshot = capture?.GetMjpegPipelineTimingSnapshot();
        return new CaptureMjpegTimingSnapshot(
            timingSnapshot?.Summary ?? LastMjpegPipelineTimingMetrics,
            timingSnapshot?.Details ?? LastFullMjpegPipelineTimingMetrics);
    }

    public Task ScheduleDeferredUnifiedVideoCaptureCleanup(
        Task sinkCompletionTask,
        UnifiedVideoCapture unifiedVideoCapture,
        string reason)
    {
        try
        {
            unifiedVideoCapture.SetPreviewSink(null);
        }
        catch (Exception ex)
        {
            Logger.Log($"UNIFIED_VIDEO_DEFERRED_PREVIEW_DETACH_WARN reason='{reason}' type={ex.GetType().Name} msg={ex.Message}");
        }

        var cleanupTask = Task.Run(async () =>
        {
            Exception? cleanupFailure = null;
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var completed = await Task.WhenAny(sinkCompletionTask, Task.Delay(DeferredCaptureCleanupSinkTimeoutMs)).ConfigureAwait(false);
                if (completed != sinkCompletionTask)
                {
                    Logger.Log($"DEFERRED_CAPTURE_CLEANUP_SINK_TIMEOUT reason='{reason}' ms={sw.ElapsedMilliseconds}");
                }
                else
                {
                    await sinkCompletionTask.ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"UNIFIED_VIDEO_DEFERRED_WAIT_WARN reason='{reason}' type={ex.GetType().Name} msg={ex.Message}");
            }
            finally
            {
                try
                {
                    await unifiedVideoCapture.StopAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    cleanupFailure ??= ex;
                    Logger.Log($"UNIFIED_VIDEO_DEFERRED_STOP_WARN reason='{reason}' type={ex.GetType().Name} msg={ex.Message}");
                }

                try
                {
                    await unifiedVideoCapture.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    cleanupFailure ??= ex;
                    Logger.Log($"UNIFIED_VIDEO_DEFERRED_DISPOSE_WARN reason='{reason}' type={ex.GetType().Name} msg={ex.Message}");
                }

                Logger.Log($"UNIFIED_VIDEO_DEFERRED_CLEANUP_END reason='{reason}'");

                if (cleanupFailure != null)
                {
                    throw new InvalidOperationException(
                        $"Deferred unified video cleanup failed for reason '{reason}'.",
                        cleanupFailure);
                }
            }
        });
        PendingDeferredCaptureCleanupTask = cleanupTask;
        return cleanupTask;
    }

    internal readonly record struct CaptureMjpegTimingSnapshot(
        UnifiedVideoCapture.MjpegPipelineTimingMetrics Summary,
        ParallelMjpegDecodePipeline.PipelineTimingMetrics? Details);
}

internal sealed record PreviewAudioCaptureFaultSnapshot(
    bool Faulted,
    string? Source,
    string? Message)
{
    public static PreviewAudioCaptureFaultSnapshot None { get; } = new(false, null, null);
}
