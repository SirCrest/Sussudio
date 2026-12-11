using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Sussudio.Models;
using Sussudio.Services.Capture;
using Sussudio.Services.Flashback;

namespace Sussudio.ViewModels;

public partial class MainViewModel
{
    private readonly BitrateSampleWindow _flashbackBitrateSamples = new(BitrateWindowMs);
    private readonly FlashbackThumbnailStripStore _flashbackThumbnailStrip = new();
    // Lock-free state read by the D3D11 render thread (120-240 Hz) so live thumbnail gating
    // never touches FlashbackBufferManager._indexLock on the preview hot path.
    // _liveThumbnailCaptureIntervalMs: > 0 = adaptive interval ms, 0 = prime at 750 ms, -1 = suppressed.
    private int _flashbackEnabledFlag = 1;
    private int _liveThumbnailCaptureIntervalMs;
    private int _liveThumbnailCommitInFlight;
    private const int FlashbackCycleBeforeReinitializeTimeoutMs = 30000;
    private CancellationTokenSource? _exportCts;
    private readonly SemaphoreSlim _flashbackExportRequestGate = new(1, 1);
    private int _flashbackExportOperationId;
    private int _flashbackSettingsRestartGeneration;
    // UI-thread only. While enable requests are in flight IsFlashbackEnabled shows the
    // latest one; when the last settles it adopts the backend's state.
    private int _flashbackEnabledRequestsInFlight;
    private bool _flashbackTimelineVisibleBeforeEnableRequests;
    private bool _suppressFlashbackSettingsUpdate;
    private static readonly int[] SupportedFlashbackBufferMinutes = { 1, 2, 5, 10, 15, 30 };

    private const string FlashbackSnapToLiveHealthMessage = StatusMessages.FlashbackSnapToLiveNotice;
    private const string FlashbackDeadBackendHealthMessage = StatusMessages.FlashbackNotRunningNotice;
    private static readonly TimeSpan FlashbackHealthMessageClearDelay = TimeSpan.FromSeconds(5);

    private DispatcherQueueTimer? _flashbackHealthClearTimer;

    [ObservableProperty]
    public partial string FlashbackHealthMessage { get; set; } = "";

    [ObservableProperty]
    public partial bool FlashbackGpuDecode { get; set; } = true;

    [ObservableProperty]
    public partial int FlashbackBufferMinutes { get; set; } = 5;

    [ObservableProperty]
    public partial bool IsFlashbackEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool IsFlashbackTimelineVisible { get; set; }

    [ObservableProperty]
    public partial FlashbackPlaybackState FlashbackState { get; set; } = FlashbackPlaybackState.Disabled;

    [ObservableProperty]
    public partial double FlashbackBufferFillPercent { get; set; }

    [ObservableProperty]
    public partial TimeSpan FlashbackBufferFilledDuration { get; set; }

    [ObservableProperty]
    public partial TimeSpan FlashbackPlaybackPosition { get; set; }

    [ObservableProperty]
    public partial TimeSpan FlashbackGapFromLive { get; set; }

    [ObservableProperty]
    public partial TimeSpan? FlashbackInPoint { get; set; }

    [ObservableProperty]
    public partial TimeSpan? FlashbackOutPoint { get; set; }

    [ObservableProperty]
    public partial long FlashbackBufferDiskBytes { get; set; }

    [ObservableProperty]
    public partial string FlashbackBitrateInfo { get; set; } = LiveInfoUnavailable;

    /// <summary>
    /// True while the Flashback backend is buffering capture. It can outlive preview, so
    /// the window shows that the capture device stays in use. Preview start and stop
    /// republish it as they commit; the one-second lifecycle tick catches backend changes.
    /// </summary>
    [ObservableProperty]
    public partial bool IsFlashbackBuffering { get; set; }

    [ObservableProperty]
    public partial double FlashbackExportProgress { get; set; }

    [ObservableProperty]
    public partial bool IsFlashbackExporting { get; set; }

    [ObservableProperty]
    public partial bool IsDiskWarningActive { get; set; }

    partial void OnIsFlashbackEnabledChanged(bool value)
    {
        Volatile.Write(ref _flashbackEnabledFlag, value ? 1 : 0);
        Volatile.Write(ref _liveThumbnailCaptureIntervalMs, value ? 0 : -1);
        if (!value)
        {
            _flashbackThumbnailStrip?.Clear();
            IsFlashbackTimelineVisible = false;
            // A stale "not running" banner would be confusing once the user has
            // explicitly turned flashback off; the transient snap notice is left
            // alone here since it clears itself on its own timer.
            if (FlashbackHealthMessage == FlashbackDeadBackendHealthMessage)
            {
                FlashbackHealthMessage = "";
            }
        }
    }

    // Live Flashback enablement, restart, buffer-duration, and GPU-decode setting changes.

    /// <summary>
    /// The one Flashback enable transition, shared by the settings toggle and automation.
    /// Publishes the requested state first so the toggle, timeline lockout and keep-alive
    /// hint follow at once, then applies it through the session coordinator. When the
    /// last in-flight request settles, success or not, <see cref="IsFlashbackEnabled"/>
    /// adopts the backend's state, so a refused or cancelled request cannot leave the
    /// view model claiming a state the backend does not hold.
    /// </summary>
    public async Task SetFlashbackEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await InvokeOnUiThreadAsync(
            () =>
            {
                if (_flashbackEnabledRequestsInFlight == 0)
                {
                    _flashbackTimelineVisibleBeforeEnableRequests = IsFlashbackTimelineVisible;
                }

                IsFlashbackEnabled = enabled;
                _flashbackEnabledRequestsInFlight++;
                return true;
            },
            cancellationToken).ConfigureAwait(false);

        try
        {
            await _sessionCoordinator.SetFlashbackEnabledAsync(enabled, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Log(
                $"FLASHBACK_ENABLE_REQUEST_FAILED requested={enabled} " +
                $"type={ex.GetType().Name} error='{ex.Message}'");
            throw;
        }
        finally
        {
            await SettleFlashbackEnabledRequestAsync().ConfigureAwait(false);
        }
    }

    private async Task SettleFlashbackEnabledRequestAsync()
    {
        try
        {
            await InvokeOnUiThreadAsync(
                () =>
                {
                    if (--_flashbackEnabledRequestsInFlight > 0)
                    {
                        return false;
                    }

                    var backendEnabled = _sessionCoordinator.IsFlashbackEnabled;
                    if (IsFlashbackEnabled != backendEnabled)
                    {
                        Logger.Log($"FLASHBACK_ENABLE_SETTLED_TO_BACKEND enabled={backendEnabled}");
                        IsFlashbackEnabled = backendEnabled;

                        // A refused disable closed the timeline on its way out; reopen it.
                        if (backendEnabled && _flashbackTimelineVisibleBeforeEnableRequests)
                        {
                            IsFlashbackTimelineVisible = true;
                        }
                    }

                    // The status poll stops with the timeline, so run its inactive pass
                    // once: a backend that stopped buffering must not keep its last rate,
                    // fill or bitrate samples.
                    if (!_sessionCoordinator.IsFlashbackActive)
                    {
                        UpdateFlashbackBufferStatus();
                    }

                    return true;
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Only a dispatcher that is shutting down refuses this; the request's
            // own outcome is the one worth reporting.
            Logger.Log($"FLASHBACK_ENABLE_SETTLE_FAILED type={ex.GetType().Name} error='{ex.Message}'");
        }
    }

    public async Task SetFlashbackBufferMinutesAsync(int minutes, CancellationToken cancellationToken = default)
    {
        if (Array.IndexOf(SupportedFlashbackBufferMinutes, minutes) < 0)
        {
            throw new InvalidOperationException("Flashback buffer minutes must be one of: 1, 2, 5, 10, 15, or 30.");
        }

        var state = await InvokeOnUiThreadAsync(
            () =>
            {
                if (FlashbackBufferMinutes == minutes)
                {
                    return (
                        Changed: false,
                        IsPreviewing,
                        IsRecording,
                        IsLoadingSettings: _isLoadingSettings,
                        GpuDecode: FlashbackGpuDecode);
                }

                _suppressFlashbackSettingsUpdate = true;
                try
                {
                    FlashbackBufferMinutes = minutes;
                }
                finally
                {
                    _suppressFlashbackSettingsUpdate = false;
                }

                SaveSettingsOrThrow();
                return (
                    Changed: true,
                    IsPreviewing,
                    IsRecording,
                    IsLoadingSettings: _isLoadingSettings,
                    GpuDecode: FlashbackGpuDecode);
            },
            cancellationToken).ConfigureAwait(false);

        if (!state.Changed)
        {
            return;
        }

        if (state.IsPreviewing && !state.IsRecording && !state.IsLoadingSettings)
        {
            await RestartFlashbackAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await _sessionCoordinator.UpdateFlashbackSettingsAsync(
            minutes,
            state.GpuDecode,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task SetFlashbackGpuDecodeAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var state = await InvokeOnUiThreadAsync(
            () =>
            {
                if (FlashbackGpuDecode == enabled)
                {
                    return (Changed: false, BufferMinutes: FlashbackBufferMinutes);
                }

                _suppressFlashbackSettingsUpdate = true;
                try
                {
                    FlashbackGpuDecode = enabled;
                }
                finally
                {
                    _suppressFlashbackSettingsUpdate = false;
                }

                SaveSettingsOrThrow();
                return (Changed: true, BufferMinutes: FlashbackBufferMinutes);
            },
            cancellationToken).ConfigureAwait(false);

        if (!state.Changed)
        {
            return;
        }

        await _sessionCoordinator.UpdateFlashbackSettingsAsync(
            state.BufferMinutes,
            enabled,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task RestartFlashbackAsync(CancellationToken cancellationToken = default)
    {
        var settings = await InvokeOnUiThreadAsync(BuildCaptureSettings, cancellationToken).ConfigureAwait(false);
        await _sessionCoordinator.RestartFlashbackAsync(settings, cancellationToken).ConfigureAwait(false);
        await InvokeOnUiThreadAsync(
            () =>
            {
                _flashbackBitrateSamples.Clear();
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    partial void OnFlashbackBufferMinutesChanged(int value)
    {
        SaveSettings();
        if (_suppressFlashbackSettingsUpdate)
        {
            return;
        }

        // Push into the active CaptureSettings so RestartFlashbackAsync sees the new value.
        var updateTask = _sessionCoordinator.UpdateFlashbackSettingsAsync(FlashbackBufferMinutes, FlashbackGpuDecode);

        // Restart the flashback backend so the new duration takes effect immediately.
        if (IsPreviewing && !IsRecording && _isLoadingSettings is false)
        {
            var restartGeneration = Interlocked.Increment(ref _flashbackSettingsRestartGeneration);
            _ = RestartFlashbackAfterSettingsUpdateAsync(updateTask, restartGeneration);
        }
        else
        {
            TrackFlashbackCoordinatorTask(updateTask, "UpdateFlashbackSettings(buffer)");
        }
    }

    partial void OnFlashbackGpuDecodeChanged(bool value)
    {
        if (_suppressFlashbackSettingsUpdate)
        {
            return;
        }

        // Push into CaptureSettings so rebuilds (e.g., after buffer-duration restart
        // or format-change cycle) use the latest GPU decode preference.
        TrackFlashbackCoordinatorTask(
            _sessionCoordinator.UpdateFlashbackSettingsAsync(FlashbackBufferMinutes, FlashbackGpuDecode),
            "UpdateFlashbackSettings(gpu)");
        SaveSettings();
    }

    private async Task RestartFlashbackAfterSettingsUpdateAsync(Task settingsUpdateTask, int restartGeneration)
    {
        try
        {
            await settingsUpdateTask.ConfigureAwait(false);
            if (restartGeneration != Volatile.Read(ref _flashbackSettingsRestartGeneration))
            {
                Logger.Log($"RestartFlashbackAfterSettingsUpdate skipped stale generation {restartGeneration}");
                return;
            }

            var shouldRestart = await InvokeOnUiThreadAsync(
                    () => IsPreviewing && !IsRecording && _isLoadingSettings is false,
                    CancellationToken.None)
                .ConfigureAwait(false);
            if (shouldRestart is false)
            {
                Logger.Log($"RestartFlashbackAfterSettingsUpdate skipped inactive generation {restartGeneration}");
                return;
            }

            await RestartFlashbackAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            Logger.Log($"RestartFlashbackAfterSettingsUpdate canceled: {ex.Message}");
        }
        catch (Exception ex)
        {
            Logger.Log($"RestartFlashbackAfterSettingsUpdate failed: {ex.Message}");
        }
    }

    private static void TrackFlashbackCoordinatorTask(Task task, string description)
    {
        _ = task.ContinueWith(
            t => Logger.Log($"{description} failed: {t.Exception!.InnerException?.Message}"),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    // Presentation and persistence remain property reactions. The recording
    // settings controller owns admission and application for both UI and automation.
    partial void OnSelectedRecordingFormatChanged(string value)
    {
        SaveSettings();
        _recordingSettingsController.OnSelectionChanged(RecordingSettingsChangeKind.RecordingFormat, "recording format");
    }

    partial void OnCustomBitrateMbpsChanged(double value)
    {
        SaveSettings();
        _recordingSettingsController.OnSelectionChanged(RecordingSettingsChangeKind.EncoderParameters, "bitrate");
    }

    partial void OnSelectedQualityChanged(string value)
    {
        IsCustomBitrateVisible = value == "Custom";
        SaveSettings();
        _recordingSettingsController.OnSelectionChanged(RecordingSettingsChangeKind.EncoderParameters, "quality");
    }

    partial void OnSelectedPresetChanged(string value)
    {
        SaveSettings();
        _recordingSettingsController.OnSelectionChanged(RecordingSettingsChangeKind.EncoderParameters, "preset");
    }

    partial void OnSelectedSplitEncodeModeChanged(string value)
    {
        SaveSettings();
        _recordingSettingsController.OnSelectionChanged(RecordingSettingsChangeKind.EncoderParameters, "split encode");
    }

    internal FlashbackThumbnailStripStore FlashbackThumbnailStrip => _flashbackThumbnailStrip;

    internal FlashbackBufferStatus GetFlashbackBufferStatus()
        => _sessionCoordinator.GetFlashbackBufferStatus();

    /// <summary>
    /// Accepts a downscaled BGRA8 preview thumbnail from the D3D11 preview renderer and
    /// hands off Flashback coordinator/PTS lookup to the ThreadPool so the preview render
    /// thread never contends on Flashback buffer locks (e.g. during segment purges).
    /// </summary>
    internal void SubmitLiveFlashbackThumbnail(int width, int height, byte[] bgraPixels)
    {
        if (Volatile.Read(ref _disposeState) != 0 || Volatile.Read(ref _flashbackEnabledFlag) == 0)
        {
            return;
        }

        // Single in-flight worker guard: drop cleanly if a prior commit is waiting on buffer I/O.
        if (Interlocked.CompareExchange(ref _liveThumbnailCommitInFlight, 1, 0) != 0)
        {
            return;
        }

        if (!ThreadPool.QueueUserWorkItem(
                static state => state.Self.CommitLiveFlashbackThumbnailOnWorker(state.Width, state.Height, state.Pixels),
                (Self: this, Width: width, Height: height, Pixels: bgraPixels),
                preferLocal: false))
        {
            Volatile.Write(ref _liveThumbnailCommitInFlight, 0);
        }
    }

    private void CommitLiveFlashbackThumbnailOnWorker(int width, int height, byte[] bgraPixels)
    {
        try
        {
            if (Volatile.Read(ref _disposeState) != 0 || Volatile.Read(ref _flashbackEnabledFlag) == 0)
            {
                Volatile.Write(ref _liveThumbnailCaptureIntervalMs, -1);
                return;
            }

            var status = _sessionCoordinator.GetFlashbackBufferStatus();
            if (!status.IsActive || string.IsNullOrWhiteSpace(status.SessionId))
            {
                // Back off gently while Flashback is enabled but waiting for backend activation.
                Volatile.Write(ref _liveThumbnailCaptureIntervalMs, 2000);
                return;
            }

            var playback = _sessionCoordinator.GetFlashbackPlaybackSnapshot();
            if (playback.IsActive && playback.State != FlashbackPlaybackState.Live)
            {
                Volatile.Write(ref _liveThumbnailCaptureIntervalMs, -1);
                return;
            }

            _flashbackThumbnailStrip.SyncSession(status.SessionId, status.ValidStartPts, status.LatestPts);
            _flashbackThumbnailStrip.AddSample(status.SessionId, status.LatestPts, width, height, bgraPixels);
            _flashbackThumbnailStrip.PruneBefore(status.ValidStartPts);

            var nextInterval = FlashbackThumbnailStripStore.ComputeCaptureIntervalMs(
                status.FilledDuration,
                status.BufferDuration);
            Volatile.Write(ref _liveThumbnailCaptureIntervalMs, nextInterval);
        }
        catch (Exception)
        {
            // Best-effort UI enrichment: never propagate thumbnail failures.
        }
        finally
        {
            Volatile.Write(ref _liveThumbnailCommitInFlight, 0);
        }
    }

    internal int ResolveFlashbackThumbnailCaptureIntervalMs()
    {
        if (Volatile.Read(ref _disposeState) != 0 || Volatile.Read(ref _flashbackEnabledFlag) == 0)
        {
            return 0;
        }

        var intervalMs = Volatile.Read(ref _liveThumbnailCaptureIntervalMs);
        if (intervalMs < 0)
        {
            return 0;
        }

        return intervalMs > 0 ? intervalMs : 750;
    }

    /// <summary>
    /// Updates flashback buffer status properties from the buffer manager.
    /// Called from a periodic timer on the UI thread.
    /// </summary>
    public void UpdateFlashbackBufferStatus()
    {
        var bufferStatus = _sessionCoordinator.GetFlashbackBufferStatus();
        if (!bufferStatus.IsActive)
        {
            if (FlashbackState != FlashbackPlaybackState.Disabled)
                FlashbackState = FlashbackPlaybackState.Disabled;
            FlashbackBufferFillPercent = 0;
            FlashbackBufferFilledDuration = TimeSpan.Zero;
            FlashbackBufferDiskBytes = 0;
            FlashbackBitrateInfo = LiveInfoUnavailable;
            IsDiskWarningActive = false;
            FlashbackInPoint = null;
            FlashbackOutPoint = null;
            _flashbackBitrateSamples.Clear();
            _flashbackThumbnailStrip?.Clear();
            Volatile.Write(ref _liveThumbnailCaptureIntervalMs, IsFlashbackEnabled ? 2000 : -1);

            return;
        }

        _flashbackThumbnailStrip?.SyncSession(bufferStatus.SessionId, bufferStatus.ValidStartPts, bufferStatus.LatestPts);

        // Re-attempt per poll tick: polling starts before the controller is
        // initialized (and the controller is rebuilt on backend cycles), so the
        // one-shot call in StartStatusPolling alone never lands the warm-up.
        PreWarmFlashbackPlayback();

        FlashbackBufferFilledDuration = bufferStatus.FilledDuration;
        FlashbackBufferDiskBytes = bufferStatus.DiskBytes;
        FlashbackBufferFillPercent = bufferStatus.BufferDuration.TotalSeconds > 0
            ? Math.Clamp(bufferStatus.FilledDuration.TotalSeconds / bufferStatus.BufferDuration.TotalSeconds * 100, 0, 100)
            : 0;

        IsDiskWarningActive = bufferStatus.IsDiskWarningActive;

        UpdateFlashbackBitrate();

        RefreshFlashbackPlaybackState();

        var liveInterval = FlashbackState == FlashbackPlaybackState.Live && IsFlashbackEnabled
            ? FlashbackThumbnailStripStore.ComputeCaptureIntervalMs(bufferStatus.FilledDuration, bufferStatus.BufferDuration)
            : -1;
        Volatile.Write(ref _liveThumbnailCaptureIntervalMs, liveInterval);
    }

    /// <summary>
    /// Copies the playback controller's state into the bound properties. Runs on the
    /// UI thread from the status poll and from the pushed refresh that follows every
    /// controller state transition, so the play/pause glyph, Go Live enablement and
    /// position label do not wait for the next poll tick.
    /// </summary>
    private void RefreshFlashbackPlaybackState()
    {
        var playback = _sessionCoordinator.GetFlashbackPlaybackSnapshot();
        if (playback.IsActive)
        {
            FlashbackState = playback.State;
            if (playback.State != FlashbackPlaybackState.Scrubbing)
                FlashbackPlaybackPosition = playback.PlaybackPosition;
            FlashbackGapFromLive = playback.GapFromLive;
            FlashbackInPoint = playback.InPoint;
            FlashbackOutPoint = playback.OutPoint;

            if (playback.State != FlashbackPlaybackState.Live)
            {
                Volatile.Write(ref _liveThumbnailCaptureIntervalMs, -1);
            }
            else if (Volatile.Read(ref _liveThumbnailCaptureIntervalMs) < 0 && IsFlashbackEnabled)
            {
                Volatile.Write(ref _liveThumbnailCaptureIntervalMs, 0);
            }
        }
        else
        {
            if (FlashbackState != FlashbackPlaybackState.Live)
                FlashbackState = FlashbackPlaybackState.Live;
            if (Volatile.Read(ref _liveThumbnailCaptureIntervalMs) < 0 && IsFlashbackEnabled)
            {
                Volatile.Write(ref _liveThumbnailCaptureIntervalMs, 0);
            }
        }
    }

    // One pushed refresh in flight at a time; a burst of transitions collapses into it.
    private int _flashbackPlaybackRefreshQueued;

    private void QueueFlashbackPlaybackStateRefresh()
    {
        if (Interlocked.CompareExchange(ref _flashbackPlaybackRefreshQueued, 1, 0) != 0)
        {
            return;
        }

        var enqueued = _dispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _flashbackPlaybackRefreshQueued, 0);
            if (Volatile.Read(ref _disposeState) != 0 || !_sessionCoordinator.IsFlashbackActive)
            {
                return;
            }

            RefreshFlashbackPlaybackState();
        });
        if (!enqueued)
        {
            Interlocked.Exchange(ref _flashbackPlaybackRefreshQueued, 0);
        }
    }

    /// <summary>
    /// Refreshes the persistent banner from the runtime lifecycle, independently
    /// of timeline visibility. Transient playback notices retain their own timer.
    /// </summary>
    private void UpdateFlashbackHealthStatus()
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return;
        }

        // Flashback buffers what capture delivers, so it is expected to run whenever capture
        // is open: during preview or recording, and after a normal preview stop, which keeps
        // capture running for Flashback. Before the first preview, or after a teardown, not
        // running is expected rather than a fault worth a banner.
        if (IsFlashbackEnabled &&
            (IsPreviewing || IsRecording || _sessionCoordinator.IsVideoCaptureOpen) &&
            !_sessionCoordinator.IsFlashbackActive)
        {
            FlashbackHealthMessage = FlashbackDeadBackendHealthMessage;
        }
        else if (FlashbackHealthMessage == FlashbackDeadBackendHealthMessage)
        {
            FlashbackHealthMessage = "";
        }
    }

    /// <summary>
    /// Involuntary snap-to-live notice (F8-UI). Raised from the playback thread
    /// through the stable backend subscription. Recheck generation on the UI
    /// thread so a retired controller cannot publish a delayed health notice.
    /// </summary>
    private void OnFlashbackPlaybackStateChanged(FlashbackPlaybackStateChange change)
    {
        // Every transition reaches the UI now rather than on the 250 ms status poll.
        QueueFlashbackPlaybackStateRefresh();

        if (change.NewState != FlashbackPlaybackState.Live || !change.IsInvoluntaryLiveReturn)
        {
            return;
        }

        if (!_dispatcherQueue.TryEnqueue(() =>
        {
            if (Volatile.Read(ref _disposeState) != 0 ||
                !_sessionCoordinator.IsCurrentFlashbackPlaybackStateChange(change))
            {
                return;
            }

            UpdateFlashbackHealthStatus();
            if (!IsFlashbackEnabled || FlashbackHealthMessage == FlashbackDeadBackendHealthMessage)
            {
                return;
            }

            FlashbackHealthMessage = FlashbackSnapToLiveHealthMessage;
            ScheduleFlashbackHealthMessageClear();
        }))
        {
            Logger.Log($"FLASHBACK_HEALTH_UI_ENQUEUE_FAILED reason='{change.Reason}'");
        }
    }

    private void ScheduleFlashbackHealthMessageClear()
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return;
        }

        var timer = _flashbackHealthClearTimer ??= _dispatcherQueue.CreateTimer();
        timer.Stop();
        timer.Tick -= FlashbackHealthClearTimer_Tick;
        timer.Tick += FlashbackHealthClearTimer_Tick;
        timer.Interval = FlashbackHealthMessageClearDelay;
        timer.IsRepeating = false;
        timer.Start();
    }

    private void FlashbackHealthClearTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        // Only clear the transient snap notice; a persistent dead-backend
        // banner set in the meantime must not be swallowed by this timer.
        if (Volatile.Read(ref _disposeState) == 0 && FlashbackHealthMessage == FlashbackSnapToLiveHealthMessage)
        {
            FlashbackHealthMessage = "";
        }
    }

    private void StopFlashbackHealthPresentation()
    {
        // Disposal can run on a worker. Schedule and retire this timer on the
        // same queue so teardown cannot race a notice already executing there.
        if (!_dispatcherQueue.HasThreadAccess)
        {
            if (!_dispatcherQueue.TryEnqueue(StopFlashbackHealthPresentation))
            {
                Logger.Log("FLASHBACK_HEALTH_TIMER_STOP_ENQUEUE_FAILED");
            }
            return;
        }

        var timer = _flashbackHealthClearTimer;
        _flashbackHealthClearTimer = null;
        if (timer != null)
        {
            timer.Stop();
            timer.Tick -= FlashbackHealthClearTimer_Tick;
        }
    }

    /// <summary>
    /// Pre-warm hook: nudges the playback thread up once per controller
    /// instance so the first interaction after the flashback timeline opens
    /// isn't cold. No-op when there is no active controller or it has already
    /// been pre-warmed. Failures are swallowed and logged — pre-warming is a
    /// latency optimization, not a correctness requirement.
    /// </summary>
    public void PreWarmFlashbackPlayback() => _sessionCoordinator.PreWarmFlashbackPlayback();

    /// <summary>
    /// One-second lifecycle tick: publishes whether the backend is buffering and, while it
    /// is and nothing is recording, its write rate. A stopped backend clears the rate
    /// rather than leaving its last value on the status strip.
    /// </summary>
    private void UpdateFlashbackBuffering()
    {
        IsFlashbackBuffering = _sessionCoordinator.IsFlashbackActive;
        if (!IsFlashbackBuffering)
        {
            FlashbackBitrateInfo = LiveInfoUnavailable;
            _flashbackBitrateSamples.Clear();
            return;
        }

        if (!IsRecording)
        {
            UpdateFlashbackBitrate();
        }
    }

    private void UpdateFlashbackBitrate()
    {
        var diskBytes = _sessionCoordinator.FlashbackTotalBytesWritten;
        var now = Environment.TickCount64;
        var smoothed = _flashbackBitrateSamples.AddSampleAndCompute(now, diskBytes);
        FlashbackBitrateInfo = smoothed.HasValue ? DisplayFormatters.FormatBitrate(smoothed.Value) : LiveInfoUnavailable;
    }

    public IReadOnlyList<FlashbackSegmentInfo> GetFlashbackSegments()
        => _sessionCoordinator.GetFlashbackSegments();

    public Task<IReadOnlyList<FlashbackSegmentInfo>> GetFlashbackSegmentsAsync(CancellationToken cancellationToken = default)
        => FromSynchronousSnapshot(GetFlashbackSegments, cancellationToken);

    internal FlashbackPlaybackSnapshot GetFlashbackPlaybackSnapshot()
        => _sessionCoordinator.GetFlashbackPlaybackSnapshot();

    public void ReportFlashbackPlaybackRejection(string action, string logToken)
    {
        var playback = _sessionCoordinator.GetFlashbackPlaybackSnapshot();
        var lastFailure = string.IsNullOrWhiteSpace(playback.LastCommandFailure)
            ? "none"
            : playback.LastCommandFailure;
        var message = StatusMessages.FlashbackPlaybackRejected(
            action,
            playback.State.ToString(),
            playback.ThreadAlive,
            playback.PendingCommands,
            lastFailure);

        Logger.Log(
            $"{logToken} state={playback.State} threadAlive={playback.ThreadAlive} " +
            $"pending={playback.PendingCommands} lastFailure='{lastFailure}' " +
            $"failureUtc={playback.LastCommandFailureUtcUnixMs}");
        StatusText = message;
    }

    /// <summary>
    /// Forwards a scrub-begin command to the active flashback playback controller.
    /// Returns true when the controller accepted the command (timeline was
    /// running and not stopped); false when flashback is disabled or the
    /// controller refused.
    /// </summary>
    public bool FlashbackBeginScrub(TimeSpan position)
    {
        return _sessionCoordinator.FlashbackBeginScrub(position);
    }

    public bool FlashbackSeek(TimeSpan position)
    {
        return _sessionCoordinator.FlashbackSeek(position);
    }

    public bool FlashbackUpdateScrub(TimeSpan position)
    {
        return _sessionCoordinator.FlashbackUpdateScrub(position);
    }

    public bool FlashbackEndScrub()
    {
        return _sessionCoordinator.FlashbackEndScrub();
    }

    public bool FlashbackEndScrubAt(TimeSpan position)
    {
        return _sessionCoordinator.FlashbackEndScrubAt(position);
    }

    public bool FlashbackPlay()
    {
        return _sessionCoordinator.FlashbackPlay();
    }

    public bool FlashbackPause()
    {
        return _sessionCoordinator.FlashbackPause();
    }

    public bool FlashbackGoLive()
    {
        return _sessionCoordinator.FlashbackGoLive();
    }

    public bool FlashbackNudge(TimeSpan delta)
    {
        return _sessionCoordinator.FlashbackNudge(delta);
    }

    public TimeSpan? FlashbackSetInPoint()
        => _sessionCoordinator.FlashbackSetInPoint();

    /// <summary>
    /// Pin the flashback in-point at an explicit user-intended position.
    /// The UI calls this with the visual playhead location so a marker placed
    /// during scrubbing lands where the user is pointing instead of at the
    /// keyframe-snapped <c>PlaybackPosition</c> the controller publishes after
    /// each decode (which can lag by hundreds of milliseconds mid-GOP).
    /// </summary>
    public TimeSpan? FlashbackSetInPointAt(TimeSpan position)
        => _sessionCoordinator.FlashbackSetInPointAt(position);

    public TimeSpan? FlashbackSetOutPoint()
        => _sessionCoordinator.FlashbackSetOutPoint();

    /// <summary>
    /// Pin the flashback out-point at an explicit user-intended position.
    /// See <see cref="FlashbackSetInPointAt"/> for rationale.
    /// </summary>
    public TimeSpan? FlashbackSetOutPointAt(TimeSpan position)
        => _sessionCoordinator.FlashbackSetOutPointAt(position);

    public bool FlashbackClearInOutPoints()
        => _sessionCoordinator.FlashbackClearInOutPoints();

    public Task<bool> ExecuteFlashbackActionAsync(
        AutomationFlashbackAction action,
        TimeSpan? position = null,
        CancellationToken cancellationToken = default)
        => InvokeOnUiThreadAsync(() => ExecuteFlashbackAction(action, position), cancellationToken);

    private bool ExecuteFlashbackAction(AutomationFlashbackAction action, TimeSpan? position)
    {
        switch (action)
        {
            case AutomationFlashbackAction.Play:
                if (position.HasValue)
                {
                    if (!FlashbackSeek(position.Value))
                    {
                        return false;
                    }

                    return FlashbackPlay();
                }

                return FlashbackPlay();
            case AutomationFlashbackAction.Pause:
                return FlashbackPause();
            case AutomationFlashbackAction.GoLive:
                return FlashbackGoLive();
            case AutomationFlashbackAction.Seek:
                return FlashbackSeek(position ?? TimeSpan.Zero);
            case AutomationFlashbackAction.BeginScrub:
                return FlashbackBeginScrub(position ?? TimeSpan.Zero);
            case AutomationFlashbackAction.UpdateScrub:
                return FlashbackUpdateScrub(position ?? TimeSpan.Zero);
            case AutomationFlashbackAction.EndScrub:
                return position.HasValue
                    ? FlashbackEndScrubAt(position.Value)
                    : FlashbackEndScrub();
            case AutomationFlashbackAction.SetInPoint:
                return FlashbackSetInPoint().HasValue;
            case AutomationFlashbackAction.SetOutPoint:
                return FlashbackSetOutPoint().HasValue;
            case AutomationFlashbackAction.ClearInOutPoints:
                return FlashbackClearInOutPoints();
            default:
                throw new InvalidOperationException($"Unsupported flashback action '{action}'.");
        }
    }

    private abstract record ExportFlashbackOutcome
    {
        public sealed record Succeeded(FinalizeResult Result) : ExportFlashbackOutcome;
        public sealed record Failed(string ErrorMessage) : ExportFlashbackOutcome;
        public sealed record Stale : ExportFlashbackOutcome;
    }

    private bool IsCurrentFlashbackExport(int exportId, CancellationTokenSource exportCts)
        => Volatile.Read(ref _flashbackExportOperationId) == exportId && ReferenceEquals(_exportCts, exportCts);

    private static void CancelFlashbackExportCts(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A previous automation export may have completed on a background
            // thread while its UI cleanup was still queued.
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_EXPORT_CTS_CANCEL_WARN type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private static void DisposeFlashbackExportCtsBestEffort(CancellationTokenSource cts, string operation)
    {
        try
        {
            cts.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_EXPORT_CTS_DISPOSE_WARN op={operation} type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private static string FormatSuccessfulFlashbackExportStatus(
        string successPrefix,
        string exportPath,
        FinalizeResult result)
    {
        // Name the file, not its full path, so a partial-export caveat in the result
        // detail stays inside the width of the one-row status line.
        var fileName = Path.GetFileName(exportPath);
        var displayName = string.IsNullOrEmpty(fileName) ? exportPath : fileName;
        return StatusMessages.FlashbackFileSaved(successPrefix, displayName, result.StatusMessage);
    }

    private async Task<ExportFlashbackOutcome> ExportFlashbackCoreAsync(
        Func<IProgress<ExportProgress>, CancellationToken, Task<FinalizeResult>> exportAction)
    {
        await _flashbackExportRequestGate.WaitAsync();
        if (Volatile.Read(ref _disposeState) != 0)
        {
            _flashbackExportRequestGate.Release();
            return new ExportFlashbackOutcome.Failed("The app is closing.");
        }
        // Export snapshots the flashback backend under CaptureService locks, then runs
        // outside the transition lock so long FFmpeg work does not block lifecycle commands.
        var exportId = Interlocked.Increment(ref _flashbackExportOperationId);
        var oldExportCts = _exportCts;
        CancelFlashbackExportCts(oldExportCts);
        _exportCts = new CancellationTokenSource();
        var exportCts = _exportCts;
        var ct = exportCts.Token;

        IsFlashbackExporting = true;
        FlashbackExportProgress = 0;
        try
        {
            var progress = new Progress<ExportProgress>(p =>
            {
                if (!_dispatcherQueue.TryEnqueue(() =>
                {
                    if (IsCurrentFlashbackExport(exportId, exportCts))
                    {
                        FlashbackExportProgress = p.Percent;
                    }
                }))
                {
                    Logger.Log($"FLASHBACK_EXPORT_PROGRESS_UI_ENQUEUE_FAILED source=ui percent={p.Percent:0.###}");
                }
            });

            var result = await exportAction(progress, ct);
            return IsCurrentFlashbackExport(exportId, exportCts)
                ? new ExportFlashbackOutcome.Succeeded(result)
                : new ExportFlashbackOutcome.Stale();
        }
        catch (Exception ex)
        {
            Logger.LogException(ex);
            return IsCurrentFlashbackExport(exportId, exportCts)
                ? new ExportFlashbackOutcome.Failed(ex.Message)
                : new ExportFlashbackOutcome.Stale();
        }
        finally
        {
            if (IsCurrentFlashbackExport(exportId, exportCts))
            {
                IsFlashbackExporting = false;
                FlashbackExportProgress = 0;
                _exportCts = null;
                DisposeFlashbackExportCtsBestEffort(exportCts, "ui_current");
            }
            else
            {
                DisposeFlashbackExportCtsBestEffort(exportCts, "ui_stale");
            }
            _flashbackExportRequestGate.Release();
        }
    }

    public async Task ExportFlashbackAsync()
    {
        if (!EnsureFlashbackActiveForExport("export"))
        {
            return;
        }

        var file = await PickFlashbackExportFileAsync($"Flashback_{DateTime.Now:yyyyMMdd_HHmmss}");
        if (file == null) return;

        var playback = _sessionCoordinator.GetFlashbackPlaybackSnapshot();
        var inPoint = playback.InPoint;
        var outPoint = playback.OutPoint;
        var exportPath = ResolveUnusedFlashbackExportPath(file.Path);

        var outcome = await ExportFlashbackCoreAsync(async (progress, ct) =>
            await _sessionCoordinator.ExportFlashbackRangeAsync(
                inPoint,
                outPoint,
                exportPath,
                progress,
                inPointFilePts: playback.InPointFilePts,
                outPointFilePts: playback.OutPointFilePts,
                cancellationToken: ct));
        switch (outcome)
        {
            case ExportFlashbackOutcome.Stale:
                return;
            case ExportFlashbackOutcome.Failed failed:
                StatusText = StatusMessages.ExportFailed(failed.ErrorMessage);
                break;
            case ExportFlashbackOutcome.Succeeded succeeded:
                StatusText = succeeded.Result.Succeeded
                    ? FormatSuccessfulFlashbackExportStatus(StatusMessages.ExportComplete, exportPath, succeeded.Result)
                    : StatusMessages.ExportFailed(succeeded.Result.StatusMessage);
                break;
        }
    }

    public async Task SaveFlashbackLast5mAsync()
    {
        if (!EnsureFlashbackActiveForExport("save_last_5m"))
        {
            return;
        }

        var file = await PickFlashbackExportFileAsync($"Flashback_Last5m_{DateTime.Now:yyyyMMdd_HHmmss}");
        if (file == null) return;

        var exportPath = ResolveUnusedFlashbackExportPath(file.Path);
        var outcome = await ExportFlashbackCoreAsync(async (progress, ct) =>
            await _sessionCoordinator.ExportFlashbackLastNSecondsAsync(300, exportPath, progress, ct));
        switch (outcome)
        {
            case ExportFlashbackOutcome.Stale:
                return;
            case ExportFlashbackOutcome.Failed failed:
                StatusText = StatusMessages.SaveFailed(failed.ErrorMessage);
                break;
            case ExportFlashbackOutcome.Succeeded succeeded:
                StatusText = succeeded.Result.Succeeded
                    ? FormatSuccessfulFlashbackExportStatus(StatusMessages.SavedLastFiveMinutes, exportPath, succeeded.Result)
                    : StatusMessages.SaveFailed(succeeded.Result.StatusMessage);
                break;
        }
    }

    private async Task<Windows.Storage.StorageFile?> PickFlashbackExportFileAsync(string suggestedFileName)
    {
        var picker = new Windows.Storage.Pickers.FileSavePicker();
        picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.VideosLibrary;
        picker.FileTypeChoices.Add("MP4 Video", new[] { ".mp4" });
        picker.SuggestedFileName = suggestedFileName;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _windowHandle);
        return await picker.PickSaveFileAsync();
    }

    private static string ResolveUnusedFlashbackExportPath(string selectedPath)
    {
        if (!File.Exists(selectedPath) && !Directory.Exists(selectedPath))
        {
            return selectedPath;
        }

        var directory = Path.GetDirectoryName(selectedPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return selectedPath;
        }

        var baseName = Path.GetFileNameWithoutExtension(selectedPath);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "Flashback";
        }

        var extension = Path.GetExtension(selectedPath);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = ".mp4";
        }

        for (var suffix = 1; suffix <= 999; suffix++)
        {
            var candidate = Path.Combine(directory, $"{baseName} ({suffix}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, $"{baseName}.{Guid.NewGuid():N}{extension}");
    }

    private bool EnsureFlashbackActiveForExport(string operation)
    {
        if (_sessionCoordinator.IsFlashbackActive)
        {
            return true;
        }

        Logger.Log($"FLASHBACK_EXPORT_UI_REJECTED op={operation} reason=inactive");
        StatusText = StatusMessages.FlashbackNotActiveForExport;
        return false;
    }

    public async Task<FinalizeResult> ExportFlashbackAutomationAsync(
        double seconds, string outputPath, bool useSelectionRange, CancellationToken cancellationToken = default)
    {
        // Queue exports independently of capture lifecycle commands. Replacing
        // the active cancellation source here used to cancel a concurrent client.
        await _flashbackExportRequestGate.WaitAsync(cancellationToken);
        if (Volatile.Read(ref _disposeState) != 0)
        {
            _flashbackExportRequestGate.Release();
            return FlashbackExportFailureCodes.Create(outputPath, "The app is closing.", FlashbackExportFailureCodes.Disposed);
        }
        var exportId = Interlocked.Increment(ref _flashbackExportOperationId);
        var oldExportCts = _exportCts;
        CancelFlashbackExportCts(oldExportCts);
        _exportCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var exportCts = _exportCts;

        if (!_dispatcherQueue.TryEnqueue(() =>
        {
            if (IsCurrentFlashbackExport(exportId, exportCts))
            {
                IsFlashbackExporting = true;
                FlashbackExportProgress = 0;
            }
        }))
        {
            Logger.Log("FLASHBACK_EXPORT_START_UI_ENQUEUE_FAILED source=automation");
            if (IsCurrentFlashbackExport(exportId, exportCts))
            {
                IsFlashbackExporting = true;
                FlashbackExportProgress = 0;
            }
        }
        try
        {
            var progress = new Progress<ExportProgress>(p =>
            {
                if (!_dispatcherQueue.TryEnqueue(() =>
                {
                    if (IsCurrentFlashbackExport(exportId, exportCts))
                    {
                        FlashbackExportProgress = p.Percent;
                    }
                }))
                {
                    Logger.Log($"FLASHBACK_EXPORT_PROGRESS_UI_ENQUEUE_FAILED source=automation percent={p.Percent:0.###}");
                }
            });

            if (useSelectionRange)
            {
                var playback = _sessionCoordinator.GetFlashbackPlaybackSnapshot();
                return await _sessionCoordinator.ExportFlashbackRangeAsync(
                    playback.InPoint,
                    playback.OutPoint,
                    outputPath,
                    progress,
                    inPointFilePts: playback.InPointFilePts,
                    outPointFilePts: playback.OutPointFilePts,
                    cancellationToken: exportCts.Token);
            }

            return await _sessionCoordinator.ExportFlashbackLastNSecondsAsync(
                seconds, outputPath, progress, exportCts.Token);
        }
        finally
        {
            if (!_dispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    if (IsCurrentFlashbackExport(exportId, exportCts))
                    {
                        IsFlashbackExporting = false;
                        FlashbackExportProgress = 0;
                        _exportCts = null;
                    }
                }
                finally
                {
                    DisposeFlashbackExportCtsBestEffort(exportCts, "automation_dispatcher_cleanup");
                    _flashbackExportRequestGate.Release();
                }
            }))
            {
                if (IsCurrentFlashbackExport(exportId, exportCts))
                {
                    IsFlashbackExporting = false;
                    FlashbackExportProgress = 0;
                    _exportCts = null;
                }
                DisposeFlashbackExportCtsBestEffort(exportCts, "automation_inline_cleanup");
                _flashbackExportRequestGate.Release();
            }
        }
    }
}
