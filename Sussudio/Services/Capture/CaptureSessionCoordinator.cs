using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Sussudio.Models;
using Sussudio.Services.Flashback;
using Sussudio.Services.Recording;
using Sussudio.Services.Runtime;

namespace Sussudio.Services.Capture;

// Command names are the durable automation-facing lifecycle vocabulary. Keep
// additions explicit so snapshots, diagnostic sessions, and ssctl output can
// explain which transition was queued or failed.
public enum CaptureCommandKind
{
    Initialize,
    StartVideoPreview,
    StopVideoPreview,
    StartRecording,
    StopRecording,
    StartAudioPreview,
    StopAudioPreview,
    UpdateAudioMonitoring,
    UpdateAudioInput,
    UpdateMicrophoneMonitor,
    SetFlashbackEnabled,
    UpdateFlashbackSettings,
    Cleanup,
    RestartFlashback,
    UpdateFlashbackRecordingFormat,
    CycleFlashbackEncoderSettings
}

public enum CaptureCommandOutcome
{
    None,
    Completed,
    Failed,
    Canceled,
    Coalesced
}

// Lightweight queue receipt for a capture transition. CorrelationId is carried
// through diagnostics so automation can match a request to later state changes.
public readonly record struct CaptureCommand(
    CaptureCommandKind Kind,
    string CorrelationId,
    DateTimeOffset EnqueuedAtUtc);

// Thread-safe state projection of the serialized command worker. This snapshot
// intentionally reports queue health as well as CaptureService state, because
// pending/coalesced commands are often the real cause of "the UI is stuck".
public sealed class CaptureSessionSnapshot
{
    public DateTimeOffset LastTransitionUtc { get; init; }
    public long SessionGeneration { get; init; }
    public CaptureCommandKind? LastCommand { get; init; }
    public string? LastCorrelationId { get; init; }
    public string? LastError { get; init; }
    public long CommandsEnqueued { get; init; }
    public long CommandsCompleted { get; init; }
    public long CommandsFailed { get; init; }
    public long CommandsCanceled { get; init; }
    public long CommandsCoalesced { get; init; }
    public int PendingCommands { get; init; }
    public int MaxPendingCommands { get; init; }
    public long OldestPendingCommandAgeMs { get; init; }
    public long LastCommandQueueLatencyMs { get; init; }
    public long MaxCommandQueueLatencyMs { get; init; }
    public CaptureCommandOutcome LastOutcome { get; init; }
    public CaptureSessionState SessionState { get; init; }
    public bool IsRecording { get; init; }
    public bool IsInitialized { get; init; }
    public bool IsVideoPreviewActive { get; init; }
    public bool IsAudioPreviewActive { get; init; }
}

internal readonly record struct FlashbackPlaybackSnapshot(
    bool IsActive,
    FlashbackPlaybackState State,
    TimeSpan PlaybackPosition,
    TimeSpan GapFromLive,
    TimeSpan? InPoint,
    TimeSpan? OutPoint,
    TimeSpan? InPointFilePts,
    TimeSpan? OutPointFilePts,
    bool ThreadAlive,
    int PendingCommands,
    string LastCommandFailure,
    long LastCommandFailureUtcUnixMs)
{
    public static FlashbackPlaybackSnapshot Disabled { get; } = new(
        false,
        FlashbackPlaybackState.Disabled,
        TimeSpan.Zero,
        TimeSpan.Zero,
        null,
        null,
        null,
        null,
        false,
        0,
        string.Empty,
        0);

    public static FlashbackPlaybackSnapshot Inactive(
        string lastCommandFailure,
        long lastCommandFailureUtcUnixMs) => new(
        false,
        FlashbackPlaybackState.Disabled,
        TimeSpan.Zero,
        TimeSpan.Zero,
        null,
        null,
        null,
        null,
        false,
        0,
        lastCommandFailure,
        lastCommandFailureUtcUnixMs);
}

internal readonly record struct FlashbackBufferStatus(
    bool IsActive,
    TimeSpan BufferDuration,
    TimeSpan FilledDuration,
    long DiskBytes,
    bool IsDiskWarningActive,
    TimeSpan ValidStartPts = default,
    TimeSpan LatestPts = default,
    string? SessionId = null)
{
    public static FlashbackBufferStatus Inactive { get; } = new(
        false,
        TimeSpan.Zero,
        TimeSpan.Zero,
        0,
        false,
        TimeSpan.Zero,
        TimeSpan.Zero,
        null);
}

/// <summary>
/// Serializes all capture lifecycle mutations onto one worker. Public callers may enqueue
/// from UI, automation, and background diagnostics, while CaptureService sees one transition
/// at a time.
/// </summary>
/// <remarks>
/// A caller cancellation token cancels the returned task immediately and prevents queued work
/// from starting. Once an operation has started, caller cancellation only reaches the operation
/// when that enqueue explicitly opts into propagation; coordinator disposal uses its separate
/// worker token after the drain timeout.
/// </remarks>
public sealed class CaptureSessionCoordinator : IDisposable, IAsyncDisposable
{
    private const int DefaultDisposeDrainTimeoutMs = 15_000;
    private const int DefaultDisposeCancelTimeoutMs = 1_000;

    private readonly CaptureService _captureService;
    private readonly Channel<CoordinatorWorkItem> _queue;
    private readonly CancellationTokenSource _workerCancellation = new();
    private readonly Task _workerTask;
    private readonly object _snapshotLock = new();
    private readonly object _disposeLock = new();
    private bool _isDisposed;
    private int _pendingCommands;
    private int _latestFlashbackEncoderCycleGeneration;
    private int _maxPendingCommands;
    private long _commandsEnqueued;
    private long _commandsCompleted;
    private long _commandsFailed;
    private long _commandsCanceled;
    private long _commandsCoalesced;
    private long _lastCommandQueueLatencyMs;
    private long _maxCommandQueueLatencyMs;
    private long _lastFlashbackCommandRejectionUtcUnixMs;
    private string _lastFlashbackCommandRejection = string.Empty;
    private readonly LinkedList<DateTimeOffset> _pendingCommandEnqueuedAtUtc = new();
    private DateTimeOffset _lastTransitionUtc = DateTimeOffset.UtcNow;
    private CaptureCommandKind? _lastCommand;
    private string? _lastCorrelationId;
    private string? _lastError;
    private CaptureCommandOutcome _lastOutcome = CaptureCommandOutcome.None;

    public CaptureSessionCoordinator(CaptureService captureService)
    {
        _captureService = captureService ?? throw new ArgumentNullException(nameof(captureService));
        _queue = Channel.CreateUnbounded<CoordinatorWorkItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        _workerTask = Task.Run(ProcessQueueAsync);
    }

    // IDisposable fallback only; MainViewModel.DisposeAsync calls DisposeAsync
    // directly, so this sync path is never hit in production.
    public void Dispose()
    {
        if (!TryBeginDispose()) return;
        Task.Run(() => CoreDisposeAsync().AsTask()).GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (!TryBeginDispose()) return;
        await CoreDisposeAsync().ConfigureAwait(false);
    }

    public Task InitializeAsync(CaptureDevice device, CaptureSettings settings, CancellationToken cancellationToken = default)
        => EnqueueAsync(CaptureCommandKind.Initialize, ct => _captureService.InitializeAsync(device, settings, ct), cancellationToken);

    public Task StartVideoPreviewAsync(CaptureSettings settings, CancellationToken cancellationToken = default)
        => EnqueueAsync(CaptureCommandKind.StartVideoPreview, ct => _captureService.StartVideoPreviewAsync(settings, ct), cancellationToken);

    public Task StopVideoPreviewAsync(CancellationToken cancellationToken = default)
        => EnqueueAsync(CaptureCommandKind.StopVideoPreview, ct => _captureService.StopVideoPreviewAsync(ct), cancellationToken);

    public Task StopVideoPreviewWithTeardownAsync(CancellationToken cancellationToken = default)
        => EnqueueAsync(CaptureCommandKind.StopVideoPreview, ct => _captureService.StopVideoPreviewWithTeardownAsync(ct), cancellationToken);

    public Task StartRecordingAsync(CaptureSettings settings, CancellationToken cancellationToken = default)
    {
        _captureService.NotifyRecordingActivityStarted();
        return EnqueueAsync(CaptureCommandKind.StartRecording, ct => _captureService.StartRecordingAsync(settings, ct), cancellationToken);
    }

    public Task StopRecordingAsync(CancellationToken cancellationToken = default)
        => EnqueueAsync(CaptureCommandKind.StopRecording, ct => _captureService.StopRecordingAsync(ct), cancellationToken);

    // Keep emergency stops ordered with other capture commands, but ask the backend
    // to use its shorter finalization wait. Queueing still counts toward the app's
    // outer shutdown deadline.
    public Task StopRecordingForEmergencyAsync(CancellationToken cancellationToken = default)
        => EnqueueAsync(CaptureCommandKind.StopRecording, ct => _captureService.StopRecordingAsync(emergency: true, ct), cancellationToken);

    public Task StartAudioPreviewAsync(CancellationToken cancellationToken = default)
        => EnqueueAsync(CaptureCommandKind.StartAudioPreview, ct => _captureService.StartAudioPreviewAsync(ct), cancellationToken);

    public Task StopAudioPreviewAsync(CancellationToken cancellationToken = default)
        => EnqueueAsync(CaptureCommandKind.StopAudioPreview, ct => _captureService.StopAudioPreviewAsync(ct), cancellationToken);

    public Task StopAudioPreviewWithTeardownAsync(CancellationToken cancellationToken = default)
        => EnqueueAsync(CaptureCommandKind.StopAudioPreview, ct => _captureService.StopAudioPreviewWithTeardownAsync(ct), cancellationToken);

    public Task UpdateAudioMonitoringAsync(bool enabled, CancellationToken cancellationToken = default)
        => EnqueueAsync(
            CaptureCommandKind.UpdateAudioMonitoring,
            async ct =>
            {
                if (enabled)
                {
                    await _captureService.StartAudioPreviewAsync(ct).ConfigureAwait(false);
                    _captureService.SetMonitoringMuted(false);
                }
                else
                {
                    _captureService.SetMonitoringMuted(true);
                    await _captureService.StopAudioPreviewAsync(ct).ConfigureAwait(false);
                }
            },
            cancellationToken);

    internal void SetPreviewVolume(double volume)
    {
        ThrowIfDisposed();
        _captureService.SetPreviewVolume((float)volume);
    }

    public Task UpdateAudioInputAsync(string? audioDeviceId, string? audioDeviceName, CancellationToken cancellationToken = default)
        => EnqueueAsync(
            CaptureCommandKind.UpdateAudioInput,
            ct => _captureService.UpdateAudioInputAsync(audioDeviceId, audioDeviceName, ct),
            cancellationToken);

    public Task UpdateMicrophoneMonitorAsync(bool enabled, string? micDeviceId, string? micDeviceName, CancellationToken cancellationToken = default)
        => EnqueueAsync(
            CaptureCommandKind.UpdateMicrophoneMonitor,
            ct => _captureService.UpdateMicrophoneMonitorAsync(enabled, micDeviceId, micDeviceName, ct),
            cancellationToken);

    public Task CleanupAsync(CancellationToken cancellationToken = default)
        => EnqueueAsync(CaptureCommandKind.Cleanup, ct => _captureService.CleanupAsync(ct), cancellationToken);

    public Task RestartFlashbackAsync(CancellationToken cancellationToken = default)
        => EnqueueAsync(
            CaptureCommandKind.RestartFlashback,
            ct => _captureService.RestartFlashbackAsync(ct),
            cancellationToken,
            propagateCancellationToOperation: true);

    public Task RestartFlashbackAsync(CaptureSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return EnqueueAsync(
            CaptureCommandKind.RestartFlashback,
            ct => _captureService.RestartFlashbackAsync(settings, ct),
            cancellationToken,
            propagateCancellationToOperation: true);
    }

    internal async Task<RecordingSettingsApplyDisposition> ApplyRecordingSettingsAsync(
        RecordingSettingsSelection selection,
        RecordingSettingsChangeKind kind,
        CancellationToken cancellationToken = default)
    {
        var disposition = RecordingSettingsApplyDisposition.Superseded;
        await EnqueueAsync(
            kind == RecordingSettingsChangeKind.RecordingFormat
                ? CaptureCommandKind.UpdateFlashbackRecordingFormat
                : CaptureCommandKind.CycleFlashbackEncoderSettings,
            async ct => disposition = await _captureService.ApplyRecordingSettingsAsync(selection, kind, ct).ConfigureAwait(false),
            cancellationToken,
            coalesceLatest: kind == RecordingSettingsChangeKind.EncoderParameters).ConfigureAwait(false);
        return disposition;
    }

    public Task SetFlashbackEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        => EnqueueAsync(
            CaptureCommandKind.SetFlashbackEnabled,
            ct => _captureService.SetFlashbackEnabledAsync(enabled, ct),
            cancellationToken,
            propagateCancellationToOperation: true);

    public Task UpdateFlashbackSettingsAsync(int bufferMinutes, bool gpuDecode, CancellationToken cancellationToken = default)
        => EnqueueAsync(
            CaptureCommandKind.UpdateFlashbackSettings,
            ct => _captureService.UpdateFlashbackSettingsAsync(bufferMinutes, gpuDecode, ct),
            cancellationToken);

    internal bool IsFlashbackEnabled => _captureService.IsFlashbackEnabled;

    internal bool IsFlashbackActive => _captureService.IsFlashbackActive;

    internal bool IsVideoCaptureOpen => _captureService.IsVideoCaptureOpen;

    internal bool IsCurrentFlashbackPlaybackStateChange(FlashbackPlaybackStateChange change)
        => !Volatile.Read(ref _isDisposed) && _captureService.IsCurrentFlashbackPlaybackStateChange(change);

    internal void PreWarmFlashbackPlayback()
    {
        if (!Volatile.Read(ref _isDisposed))
        {
            _captureService.PreWarmFlashbackPlayback();
        }
    }

    internal long FlashbackTotalBytesWritten => _captureService.FlashbackTotalBytesWritten;

    internal FlashbackBufferStatus GetFlashbackBufferStatus()
    {
        ThrowIfDisposed();
        var bufferManager = _captureService.FlashbackBufferManager;
        if (bufferManager == null || !_captureService.IsFlashbackActive)
        {
            return FlashbackBufferStatus.Inactive;
        }

        return new FlashbackBufferStatus(
            true,
            bufferManager.Options.BufferDuration,
            bufferManager.BufferedDuration,
            _captureService.FlashbackDiskBytes,
            bufferManager.IsDiskWarningActive,
            bufferManager.ValidStartPts,
            bufferManager.LatestPts,
            bufferManager.SessionId);
    }

    internal FlashbackPlaybackSnapshot GetFlashbackPlaybackSnapshot()
    {
        ThrowIfDisposed();
        var controller = _captureService.FlashbackPlaybackController;
        return controller == null || controller.IsDisposed
            ? FlashbackPlaybackSnapshot.Inactive(
                Volatile.Read(ref _lastFlashbackCommandRejection),
                Interlocked.Read(ref _lastFlashbackCommandRejectionUtcUnixMs))
            : new FlashbackPlaybackSnapshot(
                true,
                controller.State,
                controller.PlaybackPosition,
                controller.GapFromLive,
                controller.InPoint,
                controller.OutPoint,
                controller.InPointFilePts,
                controller.OutPointFilePts,
                controller.PlaybackThreadAlive,
                controller.PendingCommands,
                controller.LastCommandFailure,
                controller.LastCommandFailureUtcUnixMs);
    }

    internal Task<FinalizeResult> ExportFlashbackRangeAsync(
        TimeSpan? inPoint,
        TimeSpan? outPoint,
        string outputPath,
        IProgress<ExportProgress>? progress,
        TimeSpan? inPointFilePts = null,
        TimeSpan? outPointFilePts = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _captureService.ExportFlashbackRangeAsync(
            inPoint,
            outPoint,
            outputPath,
            progress,
            inPointFilePts: inPointFilePts,
            outPointFilePts: outPointFilePts,
            cancellationToken: cancellationToken);
    }

    internal Task<FinalizeResult> ExportFlashbackLastNSecondsAsync(
        double seconds,
        string outputPath,
        IProgress<ExportProgress>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return _captureService.ExportFlashbackLastNSecondsAsync(seconds, outputPath, progress, cancellationToken);
    }

    internal IReadOnlyList<FlashbackSegmentInfo> GetFlashbackSegments()
    {
        ThrowIfDisposed();
        return _captureService.GetFlashbackSegments();
    }

    internal bool FlashbackBeginScrub(TimeSpan position)
    {
        if (!TryGetActiveFlashback(nameof(FlashbackBeginScrub), out var controller)) return false;
        return controller.BeginScrub(position);
    }

    internal bool FlashbackSeek(TimeSpan position)
    {
        if (!TryGetActiveFlashback(nameof(FlashbackSeek), out var controller)) return false;
        return controller.Seek(position);
    }

    internal bool FlashbackUpdateScrub(TimeSpan position)
    {
        if (!TryGetActiveFlashback(nameof(FlashbackUpdateScrub), out var controller)) return false;
        return controller.UpdateScrub(position);
    }

    internal bool FlashbackEndScrub()
    {
        if (!TryGetActiveFlashback(nameof(FlashbackEndScrub), out var controller)) return false;
        return controller.EndScrub();
    }

    internal bool FlashbackEndScrubAt(TimeSpan position)
    {
        if (!TryGetActiveFlashback(nameof(FlashbackEndScrubAt), out var controller)) return false;
        return controller.EndScrubAt(position);
    }

    internal bool FlashbackPlay()
    {
        if (!TryGetActiveFlashback(nameof(FlashbackPlay), out var controller)) return false;
        return controller.Play();
    }

    internal bool FlashbackPause()
    {
        if (!TryGetActiveFlashback(nameof(FlashbackPause), out var controller)) return false;
        return controller.Pause();
    }

    internal bool FlashbackGoLive()
    {
        if (!TryGetActiveFlashback(nameof(FlashbackGoLive), out var controller)) return false;
        return controller.GoLive();
    }

    internal bool FlashbackNudge(TimeSpan delta)
    {
        if (!TryGetActiveFlashback(nameof(FlashbackNudge), out var controller)) return false;
        return controller.NudgePosition(delta);
    }

    internal TimeSpan? FlashbackSetInPoint()
    {
        return TryGetActiveFlashback(nameof(FlashbackSetInPoint), out var controller)
            ? controller.SetInPoint()
            : null;
    }

    internal TimeSpan? FlashbackSetInPointAt(TimeSpan position)
    {
        return TryGetActiveFlashback(nameof(FlashbackSetInPointAt), out var controller)
            ? controller.SetInPointAt(position)
            : null;
    }

    internal TimeSpan? FlashbackSetOutPoint()
    {
        return TryGetActiveFlashback(nameof(FlashbackSetOutPoint), out var controller)
            ? controller.SetOutPoint()
            : null;
    }

    internal TimeSpan? FlashbackSetOutPointAt(TimeSpan position)
    {
        return TryGetActiveFlashback(nameof(FlashbackSetOutPointAt), out var controller)
            ? controller.SetOutPointAt(position)
            : null;
    }

    internal bool FlashbackClearInOutPoints()
    {
        if (!TryGetActiveFlashback(nameof(FlashbackClearInOutPoints), out var controller)) return false;
        controller.ClearInOutPoints();
        return true;
    }

    private bool TryGetActiveFlashback(
        string command,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FlashbackPlaybackController? controller)
    {
        ThrowIfDisposed();
        controller = _captureService.FlashbackPlaybackController;
        if (controller is { IsDisposed: false, IsInitialized: true, State: not FlashbackPlaybackState.Disabled })
        {
            return true;
        }

        var reason = controller == null
            ? "missing_controller"
            : controller.IsDisposed
                ? "disposed"
                : !controller.IsInitialized
                ? "not_initialized"
                : $"state_{controller.State}";
        Volatile.Write(ref _lastFlashbackCommandRejection, $"{reason}:{command}");
        Interlocked.Exchange(ref _lastFlashbackCommandRejectionUtcUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Logger.Log($"FLASHBACK_COORD_COMMAND_REJECTED command={command} reason={reason}");
        return false;
    }

    public CaptureSessionSnapshot Snapshot
    {
        get
        {
            lock (_snapshotLock)
            {
                var oldestPendingCommandAgeMs = _pendingCommandEnqueuedAtUtc.First is { } firstPending
                    ? ElapsedMsSince(firstPending.Value)
                    : 0L;
                return new CaptureSessionSnapshot
                {
                    LastTransitionUtc = _lastTransitionUtc,
                    SessionGeneration = _captureService.SessionGeneration,
                    LastCommand = _lastCommand,
                    LastCorrelationId = _lastCorrelationId,
                    LastError = _lastError,
                    CommandsEnqueued = Volatile.Read(ref _commandsEnqueued),
                    CommandsCompleted = Volatile.Read(ref _commandsCompleted),
                    CommandsFailed = Volatile.Read(ref _commandsFailed),
                    CommandsCanceled = Volatile.Read(ref _commandsCanceled),
                    CommandsCoalesced = Volatile.Read(ref _commandsCoalesced),
                    PendingCommands = Volatile.Read(ref _pendingCommands),
                    MaxPendingCommands = Volatile.Read(ref _maxPendingCommands),
                    OldestPendingCommandAgeMs = oldestPendingCommandAgeMs,
                    LastCommandQueueLatencyMs = Volatile.Read(ref _lastCommandQueueLatencyMs),
                    MaxCommandQueueLatencyMs = Volatile.Read(ref _maxCommandQueueLatencyMs),
                    LastOutcome = _lastOutcome,
                    SessionState = _captureService.SessionState,
                    IsRecording = _captureService.IsRecording,
                    IsInitialized = _captureService.IsInitialized,
                    IsVideoPreviewActive = _captureService.IsVideoPreviewActive,
                    IsAudioPreviewActive = _captureService.IsAudioPreviewActive
                };
            }
        }
    }

    private void UpdateSnapshot(CaptureCommand command, CaptureCommandOutcome outcome, string? error)
    {
        lock (_snapshotLock)
        {
            _lastTransitionUtc = DateTimeOffset.UtcNow;
            _lastCommand = command.Kind;
            _lastCorrelationId = command.CorrelationId;
            _lastOutcome = outcome;
            _lastError = error;
        }
    }

    private LinkedListNode<DateTimeOffset> TrackPendingCommandEnqueued(DateTimeOffset enqueuedAtUtc)
    {
        lock (_snapshotLock)
        {
            return _pendingCommandEnqueuedAtUtc.AddLast(enqueuedAtUtc);
        }
    }

    private void RemovePendingCommandNode(LinkedListNode<DateTimeOffset>? node)
    {
        if (node == null)
        {
            return;
        }

        lock (_snapshotLock)
        {
            if (node.List == _pendingCommandEnqueuedAtUtc)
            {
                _pendingCommandEnqueuedAtUtc.Remove(node);
            }
        }
    }

    private void RecordCommandQueueLatency(DateTimeOffset enqueuedAtUtc)
    {
        var latencyMs = ElapsedMsSince(enqueuedAtUtc);
        Volatile.Write(ref _lastCommandQueueLatencyMs, latencyMs);
        AtomicMax.Update(ref _maxCommandQueueLatencyMs, latencyMs);
    }

    private static long ElapsedMsSince(DateTimeOffset utc) =>
        Math.Max(0L, (long)(DateTimeOffset.UtcNow - utc).TotalMilliseconds);

    private sealed class CoordinatorWorkItem
    {
        public required CaptureCommand Command { get; init; }
        public required Func<CancellationToken, Task> Operation { get; init; }
        public required CancellationToken CancellationToken { get; init; }
        public required TaskCompletionSource<object?> Completion { get; init; }
        public required CancellationTokenRegistration CancellationRegistration { get; init; }
        public bool PropagateCancellationToOperation { get; init; }
        public int? CoalescingGeneration { get; init; }
        public LinkedListNode<DateTimeOffset>? PendingTimestampNode { get; set; }
    }

    private Task EnqueueAsync(
        CaptureCommandKind kind,
        Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken,
        bool coalesceLatest = false,
        bool propagateCancellationToOperation = false)
    {
        ThrowIfDisposed();
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        var coalescingGeneration = coalesceLatest
            ? Interlocked.Increment(ref _latestFlashbackEncoderCycleGeneration)
            : (int?)null;
        var correlationId = $"{kind}-{Guid.NewGuid():N}";
        var command = new CaptureCommand(kind, correlationId, DateTimeOffset.UtcNow);
        var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration cancellationRegistration = default;
        if (cancellationToken.CanBeCanceled)
        {
            cancellationRegistration = cancellationToken.Register(() =>
            {
                completion.TrySetCanceled(cancellationToken);
            });
        }

        var workItem = new CoordinatorWorkItem
        {
            Command = command,
            Operation = operation,
            CancellationToken = cancellationToken,
            Completion = completion,
            CancellationRegistration = cancellationRegistration,
            PropagateCancellationToOperation = propagateCancellationToOperation,
            CoalescingGeneration = coalescingGeneration
        };

        var pending = Interlocked.Increment(ref _pendingCommands);
        Interlocked.Increment(ref _commandsEnqueued);
        AtomicMax.Update(ref _maxPendingCommands, pending);
        workItem.PendingTimestampNode = TrackPendingCommandEnqueued(command.EnqueuedAtUtc);
        if (!_queue.Writer.TryWrite(workItem))
        {
            RemovePendingCommandNode(workItem.PendingTimestampNode);
            DisposeCancellationRegistrationBestEffort(cancellationRegistration, "enqueue_failed");
            DecrementPendingCommands("enqueue_failed");
            Interlocked.Increment(ref _commandsFailed);
            Logger.LogEvent("CAP-COORD-ENQUEUE-FAIL", $"{kind} corr={correlationId}");
            if (Volatile.Read(ref _isDisposed))
            {
                throw new ObjectDisposedException(nameof(CaptureSessionCoordinator));
            }
            throw new InvalidOperationException("Failed to enqueue capture command.");
        }

        return completion.Task;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _isDisposed))
        {
            throw new ObjectDisposedException(nameof(CaptureSessionCoordinator));
        }
    }

    private bool TryBeginDispose()
    {
        lock (_disposeLock)
        {
            if (Volatile.Read(ref _isDisposed)) return false;
            Volatile.Write(ref _isDisposed, true);
        }
        return true;
    }

    private async ValueTask CoreDisposeAsync()
    {
        _queue.Writer.TryComplete();
        var drainTimeoutMs = EnvironmentHelpers.GetIntFromEnv(
            "SUSSUDIO_COORDINATOR_DISPOSE_TIMEOUT_MS",
            DefaultDisposeDrainTimeoutMs,
            1000,
            300000);

        try
        {
            await _workerTask.WaitAsync(TimeSpan.FromMilliseconds(drainTimeoutMs)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Logger.Log($"CaptureSessionCoordinator dispose drain timed out after {drainTimeoutMs} ms; canceling worker.");
            CancelWorkerBestEffort();
            await WaitForWorkerCancellationAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            /* Expected during disposal - worker task was cancelled */
        }
        catch (Exception ex)
        {
            Logger.LogException(ex);
        }
        finally
        {
            DisposeWorkerCancellationWhenSafe();
        }
    }

    private async Task WaitForWorkerCancellationAsync()
    {
        var cancelTimeoutMs = EnvironmentHelpers.GetIntFromEnv(
            "SUSSUDIO_COORDINATOR_DISPOSE_CANCEL_TIMEOUT_MS",
            DefaultDisposeCancelTimeoutMs,
            100,
            300000);

        try
        {
            await _workerTask.WaitAsync(TimeSpan.FromMilliseconds(cancelTimeoutMs)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Logger.Log($"CaptureSessionCoordinator worker cancellation timed out after {cancelTimeoutMs} ms.");
        }
        catch (OperationCanceledException)
        {
            /* Expected during disposal - worker task was cancelled */
        }
        catch (Exception ex)
        {
            Logger.LogException(ex);
        }
    }

    private void DisposeWorkerCancellationWhenSafe()
    {
        if (_workerTask.IsCompleted)
        {
            DisposeWorkerCancellationBestEffort("worker_completed");
            return;
        }

        _ = _workerTask.ContinueWith(
            static (_, state) =>
            {
                var cancellation = (CancellationTokenSource)state!;
                try
                {
                    cancellation.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Log($"CAPTURE_COORD_WORKER_CTS_DISPOSE_WARN op=worker_continuation type={ex.GetType().Name} msg='{ex.Message}'");
                }
            },
            _workerCancellation,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void DisposeCancellationRegistrationBestEffort(
        CancellationTokenRegistration registration,
        string operation)
    {
        try
        {
            registration.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Log($"CAPTURE_COORD_CANCEL_REG_DISPOSE_WARN op={operation} type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private void CancelWorkerBestEffort()
    {
        try
        {
            _workerCancellation.Cancel();
        }
        catch (Exception ex)
        {
            Logger.Log($"CAPTURE_COORD_WORKER_CANCEL_WARN type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private void DisposeWorkerCancellationBestEffort(string operation)
    {
        try
        {
            _workerCancellation.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Log($"CAPTURE_COORD_WORKER_CTS_DISPOSE_WARN op={operation} type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            await foreach (var workItem in _queue.Reader.ReadAllAsync(_workerCancellation.Token))
            {
                var sw = Stopwatch.StartNew();
                Logger.LogEvent("CAP-COORD-START", $"{workItem.Command.Kind} corr={workItem.Command.CorrelationId}");
                RecordCommandQueueLatency(workItem.Command.EnqueuedAtUtc);

                try
                {
                    DisposeCancellationRegistrationBestEffort(workItem.CancellationRegistration, "begin_process");

                    if (workItem.CoalescingGeneration is int generation &&
                        generation != Volatile.Read(ref _latestFlashbackEncoderCycleGeneration))
                    {
                        workItem.Completion.TrySetResult(null);
                        Interlocked.Increment(ref _commandsCompleted);
                        Interlocked.Increment(ref _commandsCoalesced);
                        UpdateSnapshot(workItem.Command, CaptureCommandOutcome.Coalesced, null);
                        Logger.LogEvent("CAP-COORD-SKIP", $"{workItem.Command.Kind} corr={workItem.Command.CorrelationId} stale_generation={generation}");
                        continue;
                    }

                    if (workItem.CancellationToken.IsCancellationRequested)
                    {
                        workItem.Completion.TrySetCanceled(workItem.CancellationToken);
                        Interlocked.Increment(ref _commandsCanceled);
                        UpdateSnapshot(workItem.Command, CaptureCommandOutcome.Canceled, "Canceled before execution");
                        continue;
                    }

                    using var linkedCancellation = workItem.PropagateCancellationToOperation
                        ? CancellationTokenSource.CreateLinkedTokenSource(
                            workItem.CancellationToken,
                            _workerCancellation.Token)
                        : CancellationTokenSource.CreateLinkedTokenSource(_workerCancellation.Token);
                    var operationToken = linkedCancellation.Token;

                    if (operationToken.IsCancellationRequested)
                    {
                        workItem.Completion.TrySetCanceled(operationToken);
                        Interlocked.Increment(ref _commandsCanceled);
                        UpdateSnapshot(workItem.Command, CaptureCommandOutcome.Canceled, "Canceled before execution");
                        continue;
                    }

                    await workItem.Operation(operationToken);
                    workItem.Completion.TrySetResult(null);
                    Interlocked.Increment(ref _commandsCompleted);
                    UpdateSnapshot(workItem.Command, CaptureCommandOutcome.Completed, null);
                    Logger.LogEvent("CAP-COORD-DONE", $"{workItem.Command.Kind} corr={workItem.Command.CorrelationId} in {sw.ElapsedMilliseconds} ms");
                }
                catch (OperationCanceledException oce) when (
                    _workerCancellation.IsCancellationRequested ||
                    (workItem.PropagateCancellationToOperation && workItem.CancellationToken.IsCancellationRequested))
                {
                    var cancelToken = workItem.PropagateCancellationToOperation && workItem.CancellationToken.IsCancellationRequested
                        ? workItem.CancellationToken
                        : _workerCancellation.Token;
                    workItem.Completion.TrySetCanceled(cancelToken);
                    Interlocked.Increment(ref _commandsCanceled);
                    UpdateSnapshot(workItem.Command, CaptureCommandOutcome.Canceled, oce.Message);
                    Logger.LogEvent("CAP-COORD-CANCEL", $"{workItem.Command.Kind} corr={workItem.Command.CorrelationId} in {sw.ElapsedMilliseconds} ms");
                }
                catch (Exception ex)
                {
                    workItem.Completion.TrySetException(ex);
                    Interlocked.Increment(ref _commandsFailed);
                    UpdateSnapshot(workItem.Command, CaptureCommandOutcome.Failed, ex.Message);
                    Logger.LogException(ex);
                    Logger.LogEvent("CAP-COORD-FAIL", $"{workItem.Command.Kind} corr={workItem.Command.CorrelationId} in {sw.ElapsedMilliseconds} ms");
                }
                finally
                {
                    sw.Stop();
                    RemovePendingCommandNode(workItem.PendingTimestampNode);
                    DecrementPendingCommands("process_complete");
                }
            }
        }
        catch (OperationCanceledException)
        {
            /* Expected during disposal - worker loop cancelled via CancellationToken */
        }
        catch (Exception ex)
        {
            Logger.LogException(ex);
        }
        finally
        {
            Exception failure = Volatile.Read(ref _isDisposed)
                ? new ObjectDisposedException(nameof(CaptureSessionCoordinator))
                : new OperationCanceledException("Capture session coordinator stopped.");
            FailPendingCommands(failure);
        }
    }

    private void FailPendingCommands(Exception ex)
    {
        while (_queue.Reader.TryRead(out var pending))
        {
            RemovePendingCommandNode(pending.PendingTimestampNode);
            DisposeCancellationRegistrationBestEffort(pending.CancellationRegistration, "fail_pending");
            if (pending.Completion.Task.IsCanceled)
            {
                Interlocked.Increment(ref _commandsCanceled);
                UpdateSnapshot(pending.Command, CaptureCommandOutcome.Canceled, "Canceled before execution");
            }
            else if (pending.Completion.TrySetException(ex))
            {
                Interlocked.Increment(ref _commandsFailed);
                UpdateSnapshot(pending.Command, CaptureCommandOutcome.Failed, ex.Message);
            }
            // Not redundant with the arm above: cancellation that lands between
            // that check and TrySetException makes TrySetException return false.
            else if (pending.Completion.Task.IsCanceled)
            {
                Interlocked.Increment(ref _commandsCanceled);
                UpdateSnapshot(pending.Command, CaptureCommandOutcome.Canceled, "Canceled before execution");
            }
            else if (pending.Completion.Task.IsFaulted)
            {
                Interlocked.Increment(ref _commandsFailed);
                UpdateSnapshot(pending.Command, CaptureCommandOutcome.Failed, ex.Message);
            }

            DecrementPendingCommands("fail_pending");
        }
    }

    private void DecrementPendingCommands(string operation)
    {
        if (!AtomicCounter.TryDecrement(ref _pendingCommands))
        {
            Logger.Log($"CAPTURE_COORD_PENDING_UNDERFLOW op={operation}");
        }
    }
}
