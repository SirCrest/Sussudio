using System;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Sussudio.Models;
using Sussudio.Services.Flashback;
using Sussudio.ViewModels;
using Windows.Foundation;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;

namespace Sussudio.Controllers;

internal sealed class FlashbackCommandControllerContext
{
    public required MainViewModel ViewModel { get; init; }
    public required ToggleSwitch FlashbackEnabledToggle { get; init; }
    public required Func<Func<Task>, string, Task> RunUiEventHandlerAsync { get; init; }
}

internal sealed class FlashbackCommandController
{
    private readonly FlashbackCommandControllerContext _context;

    public FlashbackCommandController(FlashbackCommandControllerContext context)
    {
        _context = context;
    }

    public void SetInPointAtPlayhead()
    {
        // Use the visual playhead position, not the keyframe-snapped controller
        // position, or clicking In mid-GOP lands hundreds of ms early.
        var pos = _context.ViewModel.FlashbackSetInPointAt(_context.ViewModel.FlashbackPlaybackPosition);
        if (pos.HasValue)
        {
            _context.ViewModel.FlashbackInPoint = pos.Value;
            Sussudio.Logger.Log($"FLASHBACK_UI_SET_IN pos_ms={(long)pos.Value.TotalMilliseconds}");
        }
        else
        {
            _context.ViewModel.ReportFlashbackPlaybackRejection("set in point", "FLASHBACK_UI_SET_IN_REJECTED");
        }
    }

    public void SetOutPointAtPlayhead()
    {
        var pos = _context.ViewModel.FlashbackSetOutPointAt(_context.ViewModel.FlashbackPlaybackPosition);
        if (pos.HasValue)
        {
            _context.ViewModel.FlashbackOutPoint = pos.Value;
            Sussudio.Logger.Log($"FLASHBACK_UI_SET_OUT pos_ms={(long)pos.Value.TotalMilliseconds}");
        }
        else
        {
            _context.ViewModel.ReportFlashbackPlaybackRejection("set out point", "FLASHBACK_UI_SET_OUT_REJECTED");
        }
    }

    public void ClearInOutPoints()
    {
        if (!_context.ViewModel.FlashbackClearInOutPoints())
        {
            _context.ViewModel.ReportFlashbackPlaybackRejection("clear in/out", "FLASHBACK_UI_CLEAR_INOUT_REJECTED");
            return;
        }

        _context.ViewModel.FlashbackInPoint = null;
        _context.ViewModel.FlashbackOutPoint = null;
        Sussudio.Logger.Log("FLASHBACK_UI_CLEAR_INOUT");
    }

    public void TogglePlayPause()
    {
        var state = _context.ViewModel.FlashbackState;
        if (state == FlashbackPlaybackState.Playing || state == FlashbackPlaybackState.Live)
        {
            if (!_context.ViewModel.FlashbackPause())
            {
                _context.ViewModel.ReportFlashbackPlaybackRejection("pause", "FLASHBACK_UI_PAUSE_REJECTED");
            }
            else
            {
                Sussudio.Logger.Log("FLASHBACK_UI_PAUSE");
            }
        }
        else if (state == FlashbackPlaybackState.Paused || state == FlashbackPlaybackState.Scrubbing)
        {
            if (!_context.ViewModel.FlashbackPlay())
            {
                _context.ViewModel.ReportFlashbackPlaybackRejection("play", "FLASHBACK_UI_PLAY_REJECTED");
            }
            else
            {
                Sussudio.Logger.Log("FLASHBACK_UI_PLAY");
            }
        }
    }

    public void GoLive()
    {
        if (!_context.ViewModel.FlashbackGoLive())
        {
            _context.ViewModel.ReportFlashbackPlaybackRejection("go live", "FLASHBACK_UI_GOLIVE_REJECTED");
        }
        else
        {
            Sussudio.Logger.Log("FLASHBACK_UI_GOLIVE");
        }
    }

    public void NudgeBackward()
        => NudgePlayback(TimeSpan.FromSeconds(-5), "nudge back 5s", "FLASHBACK_UI_NUDGE_REJECTED direction=back5s");

    public void NudgeForward()
        => NudgePlayback(TimeSpan.FromSeconds(5), "nudge forward 5s", "FLASHBACK_UI_NUDGE_REJECTED direction=forward5s");

    public bool HandleFullScreenKeyboardCommand(VirtualKey key)
    {
        switch (key)
        {
            case VirtualKey.I:
                SetInPointAtPlayhead();
                return true;
            case VirtualKey.O:
                SetOutPointAtPlayhead();
                return true;
            case VirtualKey.Space:
                TogglePlayPause();
                return true;
            case VirtualKey.L:
                GoLive();
                return true;
            case VirtualKey.Left:
                NudgePlayback(TimeSpan.FromSeconds(-1), "nudge left", "FLASHBACK_UI_NUDGE_REJECTED direction=left");
                return true;
            case VirtualKey.Right:
                NudgePlayback(TimeSpan.FromSeconds(1), "nudge right", "FLASHBACK_UI_NUDGE_REJECTED direction=right");
                return true;
            default:
                return false;
        }
    }

    private void NudgePlayback(TimeSpan offset, string operationName, string rejectionDetail)
    {
        if (!_context.ViewModel.FlashbackNudge(offset))
        {
            _context.ViewModel.ReportFlashbackPlaybackRejection(operationName, rejectionDetail);
        }
    }

    public void Export(string operationName)
        => _ = _context.RunUiEventHandlerAsync(() => _context.ViewModel.ExportFlashbackAsync(), operationName);

    public void SaveLast5m(string operationName)
        => _ = _context.RunUiEventHandlerAsync(() => _context.ViewModel.SaveFlashbackLast5mAsync(), operationName);

    public void ApplySettings(string operationName)
        => _ = _context.RunUiEventHandlerAsync(() => _context.ViewModel.RestartFlashbackAsync(), operationName);

    public void ToggleEnabled(string operationName)
    {
        // The toggle follows IsFlashbackEnabled (FlashbackSettingsBindingController), so a
        // Toggled event that already matches it is that sync, not a user request.
        // MainViewModel.SetFlashbackEnabledAsync owns the transition and its rollback.
        var requestedEnabled = _context.FlashbackEnabledToggle.IsOn;
        if (requestedEnabled == _context.ViewModel.IsFlashbackEnabled)
        {
            return;
        }

        _ = _context.RunUiEventHandlerAsync(
            () => _context.ViewModel.SetFlashbackEnabledAsync(requestedEnabled),
            operationName);
    }
}

internal sealed class FlashbackPollingControllerContext
{
    public required DispatcherQueue DispatcherQueue { get; init; }
    public required MainViewModel ViewModel { get; init; }
    public required Func<bool> IsWindowClosing { get; init; }
}

internal sealed class FlashbackPollingController
{
    private readonly FlashbackPollingControllerContext _context;
    private DispatcherQueueTimer? _statusTimer;
    private DispatcherQueueTimer? _playbackTimer;

    public FlashbackPollingController(FlashbackPollingControllerContext context)
    {
        _context = context;
    }

    public void StartStatusPolling()
    {
        _statusTimer ??= _context.DispatcherQueue.CreateTimer();
        _statusTimer.Interval = TimeSpan.FromMilliseconds(250);
        _statusTimer.IsRepeating = true;
        _statusTimer.Tick -= StatusTimer_Tick;
        _statusTimer.Tick += StatusTimer_Tick;
        _statusTimer.Start();

        // Pre-warm hook: wake the playback thread as soon as the timeline panel
        // starts polling so the first play, pause, or scrub responds immediately.
        _context.ViewModel.PreWarmFlashbackPlayback();
    }

    public void StopStatusPolling()
    {
        if (_statusTimer is null)
        {
            return;
        }

        _statusTimer.Stop();
        _statusTimer.Tick -= StatusTimer_Tick;
        StopPlaybackPolling();
    }

    public void StartPlaybackPolling()
    {
        _playbackTimer ??= _context.DispatcherQueue.CreateTimer();
        if (_playbackTimer.IsRunning)
        {
            return;
        }

        _playbackTimer.Interval = TimeSpan.FromMilliseconds(33);
        _playbackTimer.IsRepeating = true;
        _playbackTimer.Tick -= PlaybackTimer_Tick;
        _playbackTimer.Tick += PlaybackTimer_Tick;
        _playbackTimer.Start();
    }

    public void StopPlaybackPolling()
    {
        if (_playbackTimer is null)
        {
            return;
        }

        _playbackTimer.Stop();
        _playbackTimer.Tick -= PlaybackTimer_Tick;
    }

    private void StatusTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            if (_context.IsWindowClosing())
            {
                return;
            }

            _context.ViewModel.UpdateFlashbackBufferStatus();
        }
        catch (Exception ex)
        {
            Sussudio.Logger.Log($"FLASHBACK_STATUS_TIMER_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    private void PlaybackTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            if (_context.IsWindowClosing())
            {
                return;
            }

            var playback = _context.ViewModel.GetFlashbackPlaybackSnapshot();
            if (!playback.IsActive || playback.State != FlashbackPlaybackState.Playing)
            {
                StopPlaybackPolling();
                return;
            }

            _context.ViewModel.FlashbackPlaybackPosition = playback.PlaybackPosition;
        }
        catch (Exception ex)
        {
            Sussudio.Logger.Log($"FLASHBACK_PLAYBACK_TIMER_FAIL type={ex.GetType().Name} msg={ex.Message}");
            StopPlaybackPolling();
        }
    }
}

internal sealed class FlashbackSettingsBindingControllerContext
{
    public required MainViewModel ViewModel { get; init; }
    public required ToggleSwitch FlashbackEnabledToggle { get; init; }
    public required ToggleSwitch FlashbackGpuDecodeToggle { get; init; }
    public required ComboBox FlashbackBufferDurationCombo { get; init; }
    public required Action ApplyFlashbackTimelineLockout { get; init; }
}

internal sealed class FlashbackSettingsBindingController
{
    private readonly FlashbackSettingsBindingControllerContext _context;

    public FlashbackSettingsBindingController(FlashbackSettingsBindingControllerContext context)
    {
        _context = context;
    }

    public void ApplyInitialSettings()
    {
        _context.FlashbackEnabledToggle.IsOn = _context.ViewModel.IsFlashbackEnabled;
        _context.FlashbackGpuDecodeToggle.IsOn = _context.ViewModel.FlashbackGpuDecode;
        _context.ApplyFlashbackTimelineLockout();
        SyncBufferDurationSelection();
    }

    public void AttachBindings()
    {
        _context.FlashbackGpuDecodeToggle.Toggled += (s, e) =>
            _context.ViewModel.FlashbackGpuDecode = _context.FlashbackGpuDecodeToggle.IsOn;
    }

    // Settings toggle and automation both change IsFlashbackEnabled through
    // MainViewModel.SetFlashbackEnabledAsync; the toggle only reflects the result.
    public void SyncEnabledToggle()
    {
        if (_context.FlashbackEnabledToggle.IsOn != _context.ViewModel.IsFlashbackEnabled)
        {
            _context.FlashbackEnabledToggle.IsOn = _context.ViewModel.IsFlashbackEnabled;
        }
    }

    public void SyncGpuDecodeToggle()
    {
        if (_context.FlashbackGpuDecodeToggle.IsOn != _context.ViewModel.FlashbackGpuDecode)
        {
            _context.FlashbackGpuDecodeToggle.IsOn = _context.ViewModel.FlashbackGpuDecode;
        }
    }

    public void SyncBufferDurationSelection()
    {
        var selectedMinutes = _context.ViewModel.FlashbackBufferMinutes.ToString();
        if (_context.FlashbackBufferDurationCombo.SelectedItem is ComboBoxItem current &&
            current.Tag is string currentTag &&
            currentTag == selectedMinutes)
        {
            return;
        }

        foreach (ComboBoxItem item in _context.FlashbackBufferDurationCombo.Items)
        {
            if (item.Tag is string tag && tag == selectedMinutes)
            {
                _context.FlashbackBufferDurationCombo.SelectedItem = item;
                break;
            }
        }
    }

    public void HandleBufferDurationSelectionChanged()
    {
        if (_context.FlashbackBufferDurationCombo.SelectedItem is ComboBoxItem item &&
            item.Tag is string tag &&
            int.TryParse(tag, out var minutes))
        {
            _context.ViewModel.FlashbackBufferMinutes = minutes;
            Sussudio.Logger.Log($"FLASHBACK_UI_BUFFER_DURATION_CHANGED minutes={minutes}");
        }
    }
}

internal sealed class FlashbackMarkerPresentationControllerContext
{
    public required FrameworkElement ScrubArea { get; init; }
    public required FrameworkElement InPointMarker { get; init; }
    public required FrameworkElement OutPointMarker { get; init; }
    public required FrameworkElement SelectionRegion { get; init; }
    public FrameworkElement? RangeRulerBar { get; init; }
    public FrameworkElement? DimLeftOverlay { get; init; }
    public FrameworkElement? DimRightOverlay { get; init; }
    public Border? SelectionDurationPill { get; init; }
    public TextBlock? SelectionDurationText { get; init; }
    public Button? ClearButton { get; init; }
    public Button? ExportButton { get; init; }
    public Func<TimeSpan, TimeSpan>? ResolveDisplaySpan { get; init; }
}

internal sealed class FlashbackMarkerPresentationController
{
    private static readonly SolidColorBrush ExportPrimaryBg = new(Color.FromArgb(0xFF, 0xED, 0xEE, 0xF0));
    private static readonly SolidColorBrush ExportPrimaryFg = new(Color.FromArgb(0xFF, 0x0C, 0x0D, 0x0F));
    private static readonly SolidColorBrush ExportGhostBg = new(Color.FromArgb(0xFF, 0x1B, 0x1C, 0x20));
    private static readonly SolidColorBrush ExportGhostFg = new(Color.FromArgb(0xFF, 0xA3, 0xA5, 0xAB));

    private readonly FlashbackMarkerPresentationControllerContext _context;

    public FlashbackMarkerPresentationController(FlashbackMarkerPresentationControllerContext context)
    {
        _context = context;
    }

    public static string FormatDuration(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
        {
            value = TimeSpan.Zero;
        }

        var totalMinutes = (int)value.TotalMinutes;
        var seconds = value.Seconds;
        return $"{totalMinutes}:{seconds:D2}";
    }

    public void UpdateMarkers(TimeSpan bufferDuration, TimeSpan? inPoint, TimeSpan? outPoint)
    {
        var trackWidth = _context.ScrubArea.ActualWidth;
        var totalHeight = _context.ScrubArea.ActualHeight;
        var hasUsableTrack = FlashbackTimelineGeometry.IsUsableTrackDimension(trackWidth) &&
                             FlashbackTimelineGeometry.IsUsableTrackDimension(totalHeight);
        var hasUsableDuration = FlashbackTimelineGeometry.IsUsableDuration(bufferDuration);

        var videoTop = Math.Min(FlashbackFilmstripController.RulerLaneHeight, Math.Max(0, totalHeight - 1));
        var videoHeight = Math.Max(1, totalHeight - videoTop);

        TimeSpan? inPtVal = null, outPtVal = null;
        double inX = 0, outX = trackWidth;

        var displaySpan = _context.ResolveDisplaySpan?.Invoke(bufferDuration) ?? bufferDuration;
        if (displaySpan < bufferDuration)
        {
            displaySpan = bufferDuration;
        }

        if (hasUsableTrack && hasUsableDuration && inPoint is TimeSpan inPt)
        {
            inPtVal = inPt;
            var inFrac = FlashbackThumbnailStripStore.PositionToTrackFraction(inPt, bufferDuration, displaySpan);
            inX = Math.Clamp(inFrac * trackWidth, 0, trackWidth);
            _context.InPointMarker.Visibility = Visibility.Visible;
            _context.InPointMarker.Height = videoHeight;
            Canvas.SetTop(_context.InPointMarker, videoTop);
            Canvas.SetLeft(_context.InPointMarker, Math.Clamp(inX - 1, 0, Math.Max(0, trackWidth - 2)));
        }
        else
        {
            _context.InPointMarker.Visibility = Visibility.Collapsed;
        }

        if (hasUsableTrack && hasUsableDuration && outPoint is TimeSpan outPt)
        {
            outPtVal = outPt;
            var outFrac = FlashbackThumbnailStripStore.PositionToTrackFraction(outPt, bufferDuration, displaySpan);
            outX = Math.Clamp(outFrac * trackWidth, 0, trackWidth);
            _context.OutPointMarker.Visibility = Visibility.Visible;
            _context.OutPointMarker.Height = videoHeight;
            Canvas.SetTop(_context.OutPointMarker, videoTop);
            var outMarkerWidth = double.IsFinite(_context.OutPointMarker.Width) && _context.OutPointMarker.Width > 2
                ? _context.OutPointMarker.Width
                : 2.0;
            Canvas.SetLeft(_context.OutPointMarker, Math.Clamp(outX - (outMarkerWidth - 1), 0, Math.Max(0, trackWidth - outMarkerWidth)));
        }
        else
        {
            _context.OutPointMarker.Visibility = Visibility.Collapsed;
        }

        var hasFullSelection = inPtVal is TimeSpan && outPtVal is TimeSpan && hasUsableTrack && hasUsableDuration;
        if (hasFullSelection)
        {
            var selLeft = Math.Min(inX, outX);
            var selRight = Math.Max(inX, outX);
            var selWidth = Math.Max(0, selRight - selLeft);
            _context.SelectionRegion.Visibility = Visibility.Visible;
            _context.SelectionRegion.Height = videoHeight;
            _context.SelectionRegion.Width = selWidth;
            Canvas.SetTop(_context.SelectionRegion, videoTop);
            Canvas.SetLeft(_context.SelectionRegion, selLeft);

            if (_context.RangeRulerBar != null)
            {
                _context.RangeRulerBar.Visibility = Visibility.Visible;
                _context.RangeRulerBar.Width = selWidth;
                Canvas.SetLeft(_context.RangeRulerBar, selLeft);
                Canvas.SetTop(_context.RangeRulerBar, Math.Max(0, videoTop - 2));
            }

            PositionDimOverlay(_context.DimLeftOverlay, 0, videoTop, selLeft, videoHeight);
            PositionDimOverlay(_context.DimRightOverlay, selRight, videoTop, Math.Max(0, trackWidth - selRight), videoHeight);

            if (_context.SelectionDurationPill != null && _context.SelectionDurationText != null)
            {
                var clipSpan = outPtVal!.Value - inPtVal!.Value;
                if (clipSpan > TimeSpan.Zero)
                {
                    _context.SelectionDurationText.Text = FormatDuration(clipSpan);
                    _context.SelectionDurationPill.Visibility = Visibility.Visible;
                    _context.SelectionDurationPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    var pillW = _context.SelectionDurationPill.DesiredSize.Width;
                    var pillCenter = selLeft + (selWidth * 0.5);
                    var pillLeft = Math.Clamp(pillCenter - (pillW * 0.5), 4, Math.Max(4, trackWidth - pillW - 4));
                    Canvas.SetLeft(_context.SelectionDurationPill, pillLeft);
                    Canvas.SetTop(_context.SelectionDurationPill, 1);
                }
                else
                {
                    _context.SelectionDurationPill.Visibility = Visibility.Collapsed;
                }
            }
        }
        else
        {
            _context.SelectionRegion.Visibility = Visibility.Collapsed;
            if (_context.RangeRulerBar != null)
            {
                _context.RangeRulerBar.Visibility = Visibility.Collapsed;
            }

            if (_context.SelectionDurationPill != null)
            {
                _context.SelectionDurationPill.Visibility = Visibility.Collapsed;
            }

            if (inPtVal.HasValue && hasUsableTrack)
            {
                PositionDimOverlay(_context.DimLeftOverlay, 0, videoTop, inX, videoHeight);
            }
            else
            {
                HideDimOverlay(_context.DimLeftOverlay);
            }

            if (outPtVal.HasValue && hasUsableTrack)
            {
                PositionDimOverlay(_context.DimRightOverlay, outX, videoTop, Math.Max(0, trackWidth - outX), videoHeight);
            }
            else
            {
                HideDimOverlay(_context.DimRightOverlay);
            }
        }

        if (_context.ClearButton != null)
        {
            var hasAnyMarker = inPoint.HasValue || outPoint.HasValue;
            _context.ClearButton.Opacity = hasAnyMarker ? 1.0 : 0.35;
        }

        if (_context.ExportButton != null)
        {
            _context.ExportButton.Background = hasFullSelection ? ExportPrimaryBg : ExportGhostBg;
            _context.ExportButton.Foreground = hasFullSelection ? ExportPrimaryFg : ExportGhostFg;
        }
    }

    private static void PositionDimOverlay(FrameworkElement? overlay, double left, double top, double width, double height)
    {
        if (overlay == null)
        {
            return;
        }

        if (width < 1)
        {
            overlay.Visibility = Visibility.Collapsed;
            return;
        }

        overlay.Visibility = Visibility.Visible;
        overlay.Width = width;
        overlay.Height = height;
        Canvas.SetLeft(overlay, left);
        Canvas.SetTop(overlay, top);
    }

    private static void HideDimOverlay(FrameworkElement? overlay)
    {
        if (overlay != null)
        {
            overlay.Visibility = Visibility.Collapsed;
        }
    }
}

internal sealed class FlashbackPlaybackPresentationControllerContext
{
    public required FontIcon PlayPauseIcon { get; init; }
    public required Button GoLiveButton { get; init; }
    public required TextBlock BufferDurationText { get; init; }
    public required TextBlock PlayheadTimeText { get; init; }
    public Border? LiveDot { get; init; }
    public Border? PlayheadTimeBorder { get; init; }
    public Func<TimeSpan>? GetConfiguredBufferDuration { get; init; }
}

internal sealed class FlashbackPlaybackPresentationController
{
    // Monochrome LIVE pill: white-filled at live edge, subtle raised graphite when behind live.
    private static readonly SolidColorBrush LiveActiveBg = new(Color.FromArgb(0xFF, 0xED, 0xEE, 0xF0));
    private static readonly SolidColorBrush LiveActiveFg = new(Color.FromArgb(0xFF, 0x0C, 0x0D, 0x0F));
    private static readonly SolidColorBrush LiveBehindBg = new(Color.FromArgb(0xFF, 0x1B, 0x1C, 0x20));
    private static readonly SolidColorBrush LiveBehindFg = new(Color.FromArgb(0xFF, 0xA3, 0xA5, 0xAB));
    private static readonly SolidColorBrush LiveDisabledFg = new(Color.FromArgb(0xFF, 0x46, 0x48, 0x4D));

    private readonly FlashbackPlaybackPresentationControllerContext _context;

    public FlashbackPlaybackPresentationController(FlashbackPlaybackPresentationControllerContext context)
    {
        _context = context;
    }

    public static string GetPlayPauseGlyph(FlashbackPlaybackState state)
        => state == FlashbackPlaybackState.Playing || state == FlashbackPlaybackState.Live
            ? "\uE769"
            : "\uE768";

    public static bool IsGoLiveEnabled(FlashbackPlaybackState state)
        => state != FlashbackPlaybackState.Live && state != FlashbackPlaybackState.Disabled;

    public static string FormatPositionLabel(
        FlashbackPlaybackState state,
        TimeSpan bufferDuration,
        TimeSpan gapFromLive)
    {
        if (state == FlashbackPlaybackState.Live)
        {
            return "LIVE";
        }

        var totalText = FlashbackMarkerPresentationController.FormatDuration(bufferDuration);
        return $"-{FlashbackMarkerPresentationController.FormatDuration(gapFromLive)} / {totalText}";
    }

    public void UpdateState(FlashbackPlaybackState state)
    {
        _context.PlayPauseIcon.Glyph = GetPlayPauseGlyph(state);
        _context.GoLiveButton.IsEnabled = IsGoLiveEnabled(state);

        var isLive = state == FlashbackPlaybackState.Live;
        var isDisabled = state == FlashbackPlaybackState.Disabled;
        _context.GoLiveButton.Background = isLive ? LiveActiveBg : LiveBehindBg;
        _context.GoLiveButton.Foreground = isDisabled ? LiveDisabledFg : (isLive ? LiveActiveFg : LiveBehindFg);

        if (_context.LiveDot != null)
        {
            _context.LiveDot.Background = isDisabled ? LiveDisabledFg : (isLive ? LiveActiveFg : LiveBehindFg);
        }
    }

    private long _lastBufferFillSeconds = long.MinValue;
    private long _lastConfiguredBufferSeconds = long.MinValue;
    private FlashbackPlaybackState? _lastPositionState;
    private long _lastPositionBufferSeconds = long.MinValue;
    private long _lastPositionGapSeconds = long.MinValue;

    public void UpdateBufferFill(TimeSpan duration)
    {
        var wholeSeconds = (long)Math.Max(0, duration.TotalSeconds);
        var configured = _context.GetConfiguredBufferDuration?.Invoke() ?? TimeSpan.Zero;
        var configuredSeconds = (long)Math.Max(0, configured.TotalSeconds);
        if (wholeSeconds == _lastBufferFillSeconds && configuredSeconds == _lastConfiguredBufferSeconds)
        {
            return;
        }

        _lastBufferFillSeconds = wholeSeconds;
        _lastConfiguredBufferSeconds = configuredSeconds;

        if (configured > TimeSpan.Zero)
        {
            _context.BufferDurationText.Text =
                $"{FlashbackMarkerPresentationController.FormatDuration(duration)} / {FlashbackMarkerPresentationController.FormatDuration(configured)}";
            return;
        }

        _context.BufferDurationText.Text = FlashbackMarkerPresentationController.FormatDuration(duration);
    }

    public void UpdatePosition(
        FlashbackPlaybackState state,
        TimeSpan bufferDuration,
        TimeSpan gapFromLive)
    {
        var bufferSeconds = (long)Math.Max(0, bufferDuration.TotalSeconds);
        var gapSeconds = (long)Math.Max(0, gapFromLive.TotalSeconds);
        if (_lastPositionState == state &&
            (state == FlashbackPlaybackState.Live ||
             (_lastPositionBufferSeconds == bufferSeconds && _lastPositionGapSeconds == gapSeconds)))
        {
            return;
        }

        _lastPositionState = state;
        _lastPositionBufferSeconds = bufferSeconds;
        _lastPositionGapSeconds = gapSeconds;
        _context.PlayheadTimeText.Text = FormatPositionLabel(state, bufferDuration, gapFromLive);
    }
}

internal sealed class FlashbackPlaybackUiCoordinatorContext
{
    public required MainViewModel ViewModel { get; init; }
    public required Action<double, double> ApplyTrackSize { get; init; }
    public Action<double, double>? ApplyFilmstripSize { get; init; }
    public Action? RefreshFilmstrip { get; init; }
    public required Action RequestPlayheadSnapOnNextUpdate { get; init; }
    public required Action UpdateMarkers { get; init; }
    public required Action<string> RefreshPlayheadMotion { get; init; }
    public required Func<bool> IsScrubbing { get; init; }
    public required Action StartPlaybackPolling { get; init; }
    public required Action StopPlaybackPolling { get; init; }
    public required FlashbackPlaybackPresentationController PlaybackPresentation { get; init; }
}

internal sealed class FlashbackPlaybackUiCoordinator
{
    private readonly FlashbackPlaybackUiCoordinatorContext _context;

    public FlashbackPlaybackUiCoordinator(FlashbackPlaybackUiCoordinatorContext context)
    {
        _context = context;
    }

    public void HandleTrackSizeChanged(double width, double height)
    {
        _context.ApplyTrackSize(width, height);
        _context.ApplyFilmstripSize?.Invoke(width, height);

        // Track resize jumps the playhead to its layout-correct position
        // without sweeping through stale translation from the old width.
        _context.RequestPlayheadSnapOnNextUpdate();

        UpdatePosition();
        _context.UpdateMarkers();
        _context.RefreshPlayheadMotion("size_changed");
    }

    public void UpdateState()
    {
        var state = _context.ViewModel.FlashbackState;
        _context.PlaybackPresentation.UpdateState(state);

        // Keep the 30Hz playback timer running during Playing; its writes to
        // FlashbackPlaybackPosition still feed label text and VM consumers. Playhead
        // visuals are driven by long-horizon extrapolation re-anchored on edges.
        if (state == FlashbackPlaybackState.Playing)
        {
            _context.StartPlaybackPolling();
        }
        else
        {
            _context.StopPlaybackPolling();
        }

        _context.RefreshPlayheadMotion("state_change");
    }

    public void UpdateBufferFill()
    {
        var duration = _context.ViewModel.FlashbackBufferFilledDuration;
        _context.PlaybackPresentation.UpdateBufferFill(duration);
    }

    public void UpdateBufferPresentation()
    {
        UpdateBufferFill();
        UpdatePosition();
        _context.UpdateMarkers();
        _context.RefreshFilmstrip?.Invoke();
    }

    // Refreshes label text on a position change. Paused/Live position changes mean a
    // seek or scrub-end and re-anchor the playhead; Playing ticks skip re-anchoring.
    public void UpdatePosition()
    {
        var state = _context.ViewModel.FlashbackState;
        var bufferDuration = _context.ViewModel.FlashbackBufferFilledDuration;
        var gapFromLive = _context.ViewModel.FlashbackGapFromLive;
        if (_context.IsScrubbing() || state == FlashbackPlaybackState.Scrubbing)
        {
            // The pointer owns the label while it is down. The controller's gap is the
            // last decoded frame, which trails the pointer by a decode.
            var pointerGap = bufferDuration - _context.ViewModel.FlashbackPlaybackPosition;
            gapFromLive = pointerGap < TimeSpan.Zero ? TimeSpan.Zero : pointerGap;
        }

        _context.PlaybackPresentation.UpdatePosition(
            state,
            bufferDuration,
            gapFromLive);

        if (!_context.IsScrubbing()
            && state != FlashbackPlaybackState.Playing
            && state != FlashbackPlaybackState.Scrubbing)
        {
            _context.RefreshPlayheadMotion("position_change");
        }
    }
}

internal sealed class FlashbackExportProgressPresentationControllerContext
{
    public required ProgressBar FlashbackExportProgressBar { get; init; }
}

internal sealed class FlashbackExportProgressPresentationController
{
    private readonly FlashbackExportProgressPresentationControllerContext _context;

    public FlashbackExportProgressPresentationController(FlashbackExportProgressPresentationControllerContext context)
    {
        _context = context;
    }

    public void UpdateProgress(double progress)
    {
        _context.FlashbackExportProgressBar.Value = progress;
    }

    public void UpdateExporting(bool isExporting)
    {
        _context.FlashbackExportProgressBar.Visibility = isExporting
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (!isExporting)
        {
            _context.FlashbackExportProgressBar.Value = 0;
        }
    }
}

internal sealed class FlashbackHealthPresentationControllerContext
{
    public required InfoBar FlashbackHealthInfoBar { get; init; }
    public required ButtonBase FlashbackHealthRestartButton { get; init; }
}

// Presents the UI health surfacing message (involuntary snap-to-live notice,
// not-buffering banner) set by MainViewModel.FlashbackState.cs. Empty message
// means hidden.
internal sealed class FlashbackHealthPresentationController
{
    private readonly FlashbackHealthPresentationControllerContext _context;

    public FlashbackHealthPresentationController(FlashbackHealthPresentationControllerContext context)
    {
        _context = context;
    }

    public void UpdateMessage(string message)
    {
        // The snap-to-live notice is informational and clears itself; only the
        // not-buffering banner is a fault, and only it offers a restart.
        var isNotBuffering = message == StatusMessages.FlashbackNotRunningNotice;
        _context.FlashbackHealthInfoBar.Severity = isNotBuffering
            ? InfoBarSeverity.Warning
            : InfoBarSeverity.Informational;
        _context.FlashbackHealthRestartButton.Visibility = isNotBuffering
            ? Visibility.Visible
            : Visibility.Collapsed;
        _context.FlashbackHealthInfoBar.Message = message;
        _context.FlashbackHealthInfoBar.IsOpen = !string.IsNullOrEmpty(message);
    }
}

internal sealed class FlashbackPropertyChangedControllerContext
{
    public required Func<bool> IsTimelineVisible { get; init; }
    public required Func<double> GetExportProgress { get; init; }
    public required Func<bool> IsExporting { get; init; }
    public required Action<bool> ApplyTimelineVisibility { get; init; }
    public required Action ApplyTimelineLockout { get; init; }
    public required Action SyncEnabledSetting { get; init; }
    public required Action RefreshStatusStripBitrate { get; init; }
    public required Action UpdateFlashbackKeepAliveHint { get; init; }
    public required Action UpdateState { get; init; }
    public required Action UpdateBuffer { get; init; }
    public required Action UpdatePlaybackPosition { get; init; }
    public required Action UpdateRangeMarkers { get; init; }
    public required Action<double> UpdateExportProgress { get; init; }
    public required Action<bool> UpdateExportingPresentation { get; init; }
    public required Action SyncGpuDecodeSetting { get; init; }
    public required Action SyncBufferDurationSetting { get; init; }
    public required Action UpdateHealthMessage { get; init; }
}

internal sealed class FlashbackPropertyChangedController
{
    private readonly FlashbackPropertyChangedControllerContext _context;

    public FlashbackPropertyChangedController(FlashbackPropertyChangedControllerContext context)
    {
        _context = context;
    }

    public bool TryHandlePropertyChanged(string propertyName)
    {
        switch (propertyName)
        {
            case nameof(MainViewModel.IsFlashbackTimelineVisible):
                _context.ApplyTimelineVisibility(_context.IsTimelineVisible());
                return true;

            case nameof(MainViewModel.IsFlashbackEnabled):
                _context.SyncEnabledSetting();
                _context.ApplyTimelineLockout();
                _context.RefreshStatusStripBitrate();
                _context.UpdateFlashbackKeepAliveHint();
                return true;

            case nameof(MainViewModel.IsFlashbackBuffering):
                _context.UpdateFlashbackKeepAliveHint();
                return true;

            case nameof(MainViewModel.FlashbackState):
                _context.UpdateState();
                return true;

            case nameof(MainViewModel.FlashbackBufferFillPercent):
            case nameof(MainViewModel.FlashbackBufferDiskBytes):
                _context.UpdateBuffer();
                return true;

            case nameof(MainViewModel.FlashbackPlaybackPosition):
                _context.UpdatePlaybackPosition();
                return true;

            case nameof(MainViewModel.FlashbackInPoint):
            case nameof(MainViewModel.FlashbackOutPoint):
                _context.UpdateRangeMarkers();
                return true;

            case nameof(MainViewModel.FlashbackExportProgress):
                _context.UpdateExportProgress(_context.GetExportProgress());
                return true;

            case nameof(MainViewModel.IsFlashbackExporting):
                _context.UpdateExportingPresentation(_context.IsExporting());
                return true;

            case nameof(MainViewModel.FlashbackGpuDecode):
                _context.SyncGpuDecodeSetting();
                return true;

            case nameof(MainViewModel.FlashbackBufferMinutes):
                _context.SyncBufferDurationSetting();
                return true;

            case nameof(MainViewModel.FlashbackHealthMessage):
                _context.UpdateHealthMessage();
                return true;

            default:
                return false;
        }
    }
}

internal sealed class FlashbackTimelineControllerContext
{
    public required MainViewModel ViewModel { get; init; }
    public required DispatcherQueue DispatcherQueue { get; init; }
    public required ToggleButton FlashbackToggle { get; init; }
    public required FrameworkElement FlashbackTimelinePanel { get; init; }
    public required FrameworkElement FlashbackTimelineSpacer { get; init; }
    public required PreviewLayoutMotionController PreviewLayoutMotion { get; init; }
    public required Func<bool> IsFullScreen { get; init; }
    public required FrameworkElement FlashbackTrackBackground { get; init; }
    public required FrameworkElement FlashbackScrubArea { get; init; }
    public required FrameworkElement FlashbackPlayhead { get; init; }
    public required Action SnapPlayheadOnNextOpen { get; init; }
    public required Action StartStatusPolling { get; init; }
    public required Action StopStatusPolling { get; init; }
    public required Action ClearScrubInteraction { get; init; }
    public Action? RefreshFilmstrip { get; init; }
}

internal sealed class FlashbackTimelineController
{
    private readonly FlashbackTimelineControllerContext _context;
    private readonly FlashbackTimelineAnimationController _animationController;
    private bool _suppressToggle;

    public FlashbackTimelineController(FlashbackTimelineControllerContext context)
    {
        _context = context;
        _animationController = new FlashbackTimelineAnimationController(
            context.DispatcherQueue,
            context.FlashbackTimelinePanel,
            context.FlashbackTimelineSpacer,
            context.PreviewLayoutMotion,
            context.IsFullScreen,
            context.SnapPlayheadOnNextOpen,
            ShouldKeepTimelineVisibleAfterAnimation);
        context.FlashbackTimelinePanel.SizeChanged += OnTimelinePanelSizeChanged;
    }

    public void OnToggleChecked()
    {
        if (_suppressToggle)
        {
            return;
        }

        if (!_context.ViewModel.IsFlashbackEnabled)
        {
            ApplyLockout();
            return;
        }

        _context.ViewModel.IsFlashbackTimelineVisible = true;
    }

    public void OnToggleUnchecked()
    {
        if (_suppressToggle)
        {
            return;
        }

        _context.ViewModel.IsFlashbackTimelineVisible = false;
    }

    public void ApplyVisibility(bool show)
    {
        if (show && !_context.ViewModel.IsFlashbackEnabled)
        {
            _context.ViewModel.IsFlashbackTimelineVisible = false;
            show = false;
        }

        SyncToggle(show);
        _context.FlashbackToggle.IsEnabled = _context.ViewModel.IsFlashbackEnabled;

        if (show)
        {
            _animationController.Animate(show: true);
            _context.RefreshFilmstrip?.Invoke();
            _context.StartStatusPolling();
            return;
        }

        _context.StopStatusPolling();
        _animationController.Animate(show: false);
    }

    public void ApplyTrackSize(double width, double height)
    {
        var videoHeight = Math.Max(1.0, height - FlashbackFilmstripController.RulerLaneHeight);
        _context.FlashbackTrackBackground.Width = width;
        _context.FlashbackTrackBackground.Height = videoHeight;
        _context.FlashbackScrubArea.Width = width;
        _context.FlashbackScrubArea.Height = height;
        _context.FlashbackPlayhead.Height = height;
    }

    public void ApplyLockout()
    {
        var flashbackEnabled = _context.ViewModel.IsFlashbackEnabled;
        _context.FlashbackToggle.IsEnabled = flashbackEnabled;
        if (flashbackEnabled)
        {
            return;
        }

        if (_context.ViewModel.IsFlashbackTimelineVisible)
        {
            _context.ViewModel.IsFlashbackTimelineVisible = false;
        }

        SyncToggle(isVisible: false);
        _context.StopStatusPolling();
        _context.ClearScrubInteraction();
        CollapseImmediately();
    }

    public void SyncToggle(bool isVisible)
    {
        if (_context.FlashbackToggle.IsChecked == isVisible)
        {
            return;
        }

        _suppressToggle = true;
        try
        {
            _context.FlashbackToggle.IsChecked = isVisible;
        }
        finally
        {
            _suppressToggle = false;
        }
    }

    public void CollapseImmediately()
        => _animationController.CollapseImmediately();

    public void ResetAnimationForFullScreen()
        => _animationController.ResetForFullScreen();

    public void RestoreSpacerAfterFullScreen()
        => _animationController.SyncSpacerImmediate(ShouldKeepTimelineVisibleAfterAnimation(), ignoreFullScreenCheck: true);

    private void OnTimelinePanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_animationController.IsAnimating ||
            _context.IsFullScreen() ||
            _context.FlashbackTimelinePanel.Parent is not Grid ||
            _context.FlashbackTimelinePanel.Visibility != Visibility.Visible ||
            !ShouldKeepTimelineVisibleAfterAnimation())
        {
            return;
        }

        var margin = _context.FlashbackTimelinePanel.Margin;
        var totalHeight = e.NewSize.Height + margin.Top + margin.Bottom;
        if (totalHeight > 0 && Math.Abs(_context.FlashbackTimelineSpacer.Height - totalHeight) >= 1.0)
        {
            _context.FlashbackTimelineSpacer.Height = totalHeight;
            _context.FlashbackTimelineSpacer.Visibility = Visibility.Visible;
        }
    }

    private bool ShouldKeepTimelineVisibleAfterAnimation()
        => _context.ViewModel.IsFlashbackEnabled &&
           _context.ViewModel.IsFlashbackTimelineVisible;
}

internal sealed class FlashbackTimelineAnimationController
{
    private const float SlideOffsetY = 16f;
    private static readonly TimeSpan OpenDuration = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan CloseDuration = TimeSpan.FromMilliseconds(170);

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly FrameworkElement _timelinePanel;
    private readonly FrameworkElement _spacer;
    private readonly PreviewLayoutMotionController _previewLayoutMotion;
    private readonly Func<bool> _isFullScreen;
    private readonly Action _snapPlayheadOnNextOpen;
    private readonly Func<bool> _shouldRemainVisible;
    private Visual? _panelVisual;
    private Compositor? _compositor;
    private CompositionScopedBatch? _activeBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completedHandler;
    private DispatcherQueueTimer? _failsafeTimer;
    private long _revision;
    private bool? _targetVisible;

    public FlashbackTimelineAnimationController(
        DispatcherQueue dispatcherQueue,
        FrameworkElement timelinePanel,
        FrameworkElement spacer,
        PreviewLayoutMotionController previewLayoutMotion,
        Func<bool> isFullScreen,
        Action snapPlayheadOnNextOpen,
        Func<bool> shouldRemainVisible)
    {
        _dispatcherQueue = dispatcherQueue;
        _timelinePanel = timelinePanel;
        _spacer = spacer;
        _previewLayoutMotion = previewLayoutMotion;
        _isFullScreen = isFullScreen;
        _snapPlayheadOnNextOpen = snapPlayheadOnNextOpen;
        _shouldRemainVisible = shouldRemainVisible;
    }

    public bool IsAnimating { get; private set; }

    public void Animate(bool show)
    {
        var currentlyVisible = _timelinePanel.Visibility == Visibility.Visible;
        if (!IsAnimating && currentlyVisible == show)
        {
            SyncSpacerImmediate(show && !_isFullScreen());
            return;
        }

        if (IsAnimating && _targetVisible == show)
        {
            return;
        }

        EnsureVisual();
        var revision = ++_revision;
        var wasAnimating = IsAnimating;
        StopBatchOnly();
        _targetVisible = show;
        IsAnimating = true;

        // Disable hit-testing immediately when hiding so a fading timeline can never eat clicks.
        _timelinePanel.IsHitTestVisible = show;
        if (show)
        {
            _snapPlayheadOnNextOpen();
            _timelinePanel.Visibility = Visibility.Visible;
        }

        var fullScreen = _isFullScreen();
        var duration = show ? OpenDuration : CloseDuration;
        var flipDuration = TimeSpan.FromMilliseconds(show ? 320 : 220);

        if (!fullScreen)
        {
            var spacerHeight = show ? MeasurePanelHeightWithMargin() : 0.0;
            _previewLayoutMotion.AnimateAroundLayoutChange(() =>
            {
                _spacer.Height = spacerHeight;
                _spacer.Visibility = show && spacerHeight > 0 ? Visibility.Visible : Visibility.Collapsed;
            }, flipDuration);
        }

        if (!_previewLayoutMotion.AnimationsEnabled)
        {
            ResetVisualToSettled(show);
            if (!show)
            {
                _timelinePanel.Visibility = Visibility.Collapsed;
            }

            IsAnimating = false;
            _targetVisible = null;
            return;
        }

        var visual = _panelVisual!;
        var compositor = _compositor!;
        using var easing = show
            ? compositor.CreateCubicBezierEasingFunction(PreviewLayoutMotionController.EaseOutExpoP1, PreviewLayoutMotionController.EaseOutExpoP2)
            : compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(1f, 1f));

        using var translateAnim = compositor.CreateScalarKeyFrameAnimation();
        if (!wasAnimating)
        {
            translateAnim.InsertKeyFrame(0f, show ? SlideOffsetY : 0f);
        }

        translateAnim.InsertKeyFrame(1f, show ? 0f : SlideOffsetY, easing);
        translateAnim.Duration = duration;
        translateAnim.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;

        using var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
        if (!wasAnimating)
        {
            opacityAnim.InsertKeyFrame(0f, show ? 0f : 1f);
        }

        opacityAnim.InsertKeyFrame(1f, show ? 1f : 0f, easing);
        opacityAnim.Duration = duration;
        opacityAnim.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _activeBatch = batch;
        _completedHandler = (_, _) => _dispatcherQueue.TryEnqueue(() => CompleteAnimationIfCurrent(revision));
        batch.Completed += _completedHandler;
        visual.StartAnimation("Translation.Y", translateAnim);
        visual.StartAnimation("Opacity", opacityAnim);
        batch.End();

        ArmFailsafeTimer(revision, duration);
    }

    private void CompleteAnimationIfCurrent(long revision)
    {
        if (revision != _revision)
        {
            return;
        }

        StopBatchOnly();
        var keepVisible = _shouldRemainVisible();
        if (!keepVisible)
        {
            _timelinePanel.Visibility = Visibility.Collapsed;
            _timelinePanel.IsHitTestVisible = false;
            if (!_isFullScreen())
            {
                _spacer.Height = 0;
                _spacer.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            _timelinePanel.IsHitTestVisible = true;
        }

        ResetVisualToSettled(keepVisible);
        IsAnimating = false;
        _targetVisible = null;
    }

    private void ArmFailsafeTimer(long revision, TimeSpan duration)
    {
        _failsafeTimer?.Stop();
        _failsafeTimer = _dispatcherQueue.CreateTimer();
        _failsafeTimer.Interval = duration + TimeSpan.FromMilliseconds(140);
        _failsafeTimer.IsRepeating = false;
        _failsafeTimer.Tick += (_, _) => CompleteAnimationIfCurrent(revision);
        _failsafeTimer.Start();
    }

    public void CollapseImmediately()
    {
        _revision++;
        StopBatchAndAnimations();
        _timelinePanel.Visibility = Visibility.Collapsed;
        _spacer.Height = 0;
        _spacer.Visibility = Visibility.Collapsed;
        ResetVisualToSettled(visible: false);
        IsAnimating = false;
        _targetVisible = null;
    }

    public void ResetForFullScreen()
    {
        _revision++;
        StopBatchAndAnimations();
        _spacer.Height = 0;
        _spacer.Visibility = Visibility.Collapsed;
        ResetVisualToSettled(visible: _timelinePanel.Visibility == Visibility.Visible);
        IsAnimating = false;
        _targetVisible = null;
    }

    public void SyncSpacerImmediate(bool visible, bool ignoreFullScreenCheck = false)
    {
        if (visible && (ignoreFullScreenCheck || !_isFullScreen()))
        {
            var height = MeasurePanelHeightWithMargin();
            _spacer.Height = height;
            _spacer.Visibility = height > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            _spacer.Height = 0;
            _spacer.Visibility = Visibility.Collapsed;
        }
    }

    private double MeasurePanelHeightWithMargin()
    {
        var availableWidth = _timelinePanel.Parent is FrameworkElement parent && parent.ActualWidth > 0
            ? parent.ActualWidth
            : 1200.0;
        _timelinePanel.Measure(new Size(availableWidth, double.PositiveInfinity));
        var desired = _timelinePanel.DesiredSize.Height;
        if (desired > 0)
        {
            return desired;
        }

        var margin = _timelinePanel.Margin;
        return Math.Max(0, _timelinePanel.ActualHeight + margin.Top + margin.Bottom);
    }

    private void EnsureVisual()
    {
        if (_compositor != null)
        {
            return;
        }

        ElementCompositionPreview.SetIsTranslationEnabled(_timelinePanel, true);
        _panelVisual = ElementCompositionPreview.GetElementVisual(_timelinePanel);
        _compositor = _panelVisual.Compositor;
    }

    private void StopBatchOnly()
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
    }

    private void StopBatchAndAnimations()
    {
        StopBatchOnly();
        _panelVisual?.StopAnimation("Translation.Y");
        _panelVisual?.StopAnimation("Opacity");
    }

    private void ResetVisualToSettled(bool visible)
    {
        if (_panelVisual == null)
        {
            return;
        }

        _panelVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        // Keep Composition opacity at 1 at rest (Visibility=Collapsed hides the panel when closed)
        // so any path setting Visibility=Visible directly never reveals an invisible hit-testable panel.
        _panelVisual.Opacity = 1f;
        _timelinePanel.Opacity = 1.0;
    }
}

internal sealed class FlashbackScrubInteractionControllerContext
{
    public required MainViewModel ViewModel { get; init; }
    public required FrameworkElement ScrubArea { get; init; }
    public required DispatcherQueue DispatcherQueue { get; init; }
    public required Action<double, double> PositionMagneticPlayhead { get; init; }
    public required Action<string> RefreshPlayheadMotion { get; init; }
    public required Func<long> GetTimestamp { get; init; }
    public Action? HideHoverPreview { get; init; }
    public Func<TimeSpan, TimeSpan>? ResolveDisplaySpan { get; init; }
}

internal sealed class FlashbackScrubInteractionController
{
    // Pointer moves arrive at the device rate (125 to 1000 Hz). The engine coalesces
    // queued scrub updates, so this window only bounds command traffic. A move that
    // lands inside the window is kept and flushed when the window closes, so the
    // last pointer position is always sent even when the pointer stops mid-drag.
    private const double MinUpdateIntervalMs = 8.0;

    private readonly FlashbackScrubInteractionControllerContext _context;
    private readonly long _minUpdateIntervalTicks;
    private bool _isScrubbing;
    private TimeSpan? _lastPointerPosition;
    private long _lastUpdateTick;
    private UIElement? _captureElement;
    private Pointer? _capturePointer;
    private bool _hasPendingMove;
    private TimeSpan _pendingPosition;
    private double _pendingPointerX;
    private DispatcherQueueTimer? _trailingTimer;

    public FlashbackScrubInteractionController(FlashbackScrubInteractionControllerContext context)
    {
        _context = context;
        _minUpdateIntervalTicks = (long)(Stopwatch.Frequency * MinUpdateIntervalMs / 1000.0);
    }

    public bool IsScrubbing => _isScrubbing;

    public void PointerPressed(UIElement? element, PointerRoutedEventArgs e)
    {
        var targetPosition = ComputeScrubPosition(e);
        if (!_context.ViewModel.FlashbackBeginScrub(targetPosition))
        {
            _lastPointerPosition = null;
            _context.ViewModel.ReportFlashbackPlaybackRejection("scrub begin", "FLASHBACK_UI_SCRUB_BEGIN_REJECTED");
            return;
        }

        ClearPendingMove();
        _captureElement = element;
        _capturePointer = e.Pointer;
        _isScrubbing = true;
        _lastPointerPosition = targetPosition;
        _lastUpdateTick = 0;
        _context.HideHoverPreview?.Invoke();
        element?.CapturePointer(e.Pointer);
        UpdateVisual(GetPointerX(e));
    }

    public void PointerMoved(UIElement? element, PointerRoutedEventArgs e)
    {
        if (!_isScrubbing) return;

        var targetPosition = ComputeScrubPosition(e);
        var pointerX = GetPointerX(e);
        var now = _context.GetTimestamp();
        if (now - _lastUpdateTick < _minUpdateIntervalTicks)
        {
            // Keep the newest move; the trailing flush sends it when the window closes.
            _hasPendingMove = true;
            _pendingPosition = targetPosition;
            _pendingPointerX = pointerX;
            ScheduleTrailingUpdate(now);
            return;
        }

        ClearPendingMove();
        _lastUpdateTick = now;
        if (!_context.ViewModel.FlashbackUpdateScrub(targetPosition))
        {
            _context.ViewModel.ReportFlashbackPlaybackRejection("scrub update", "FLASHBACK_UI_SCRUB_UPDATE_REJECTED");
            End(element, e.Pointer, "update_rejected");
            return;
        }

        _lastPointerPosition = targetPosition;
        UpdateVisual(pointerX);
    }

    public void PointerReleased(UIElement? element, PointerRoutedEventArgs e)
    {
        TimeSpan? releasePosition = null;
        if (_isScrubbing)
        {
            // The release position supersedes any move still waiting for its window.
            ClearPendingMove();
            var targetPosition = ComputeScrubPosition(e);
            releasePosition = targetPosition;
            _lastPointerPosition = targetPosition;
            if (!_context.ViewModel.FlashbackUpdateScrub(targetPosition))
            {
                _context.ViewModel.ReportFlashbackPlaybackRejection("scrub release update", "FLASHBACK_UI_SCRUB_RELEASE_UPDATE_REJECTED");
            }
            else
            {
                UpdateVisual(GetPointerX(e));
            }
        }

        End(element, e.Pointer, "released", releasePosition);
    }

    public void PointerCanceled(UIElement? element, PointerRoutedEventArgs e)
    {
        var carriedPosition = _isScrubbing ? _lastPointerPosition : null;
        Logger.Log($"FLASHBACK_SCRUB_END_CANCELED carried_position_ms={(long?)carriedPosition?.TotalMilliseconds}");
        End(element, e.Pointer, "cancelled", carriedPosition);
    }

    public void PointerCaptureLost(UIElement? element, PointerRoutedEventArgs e)
    {
        var carriedPosition = _isScrubbing ? _lastPointerPosition : null;
        Logger.Log($"FLASHBACK_SCRUB_END_CAPTURE_LOST carried_position_ms={(long?)carriedPosition?.TotalMilliseconds}");
        End(element, e.Pointer, "capture_lost", carriedPosition);
    }

    public void EndForFullScreen()
    {
        if (!_isScrubbing)
        {
            return;
        }

        var carriedPosition = _lastPointerPosition;
        Logger.Log($"FLASHBACK_SCRUB_END_FULLSCREEN carried_position_ms={(long?)carriedPosition?.TotalMilliseconds}");
        ClearLocalState();
        var ended = carriedPosition.HasValue
            ? _context.ViewModel.FlashbackEndScrubAt(carriedPosition.Value)
            : _context.ViewModel.FlashbackEndScrub();
        if (!ended)
        {
            _context.ViewModel.ReportFlashbackPlaybackRejection("scrub end (fullscreen_enter)", "FLASHBACK_UI_SCRUB_END_REJECTED reason=fullscreen_enter");
        }
    }

    public void ClearForLockout()
    {
        ClearLocalState();
    }

    private void End(UIElement? element, Pointer pointer, string reason, TimeSpan? releasePosition = null)
    {
        if (!_isScrubbing)
        {
            return;
        }

        ClearLocalState();
        element?.ReleasePointerCapture(pointer);
        var ended = releasePosition.HasValue
            ? _context.ViewModel.FlashbackEndScrubAt(releasePosition.Value)
            : _context.ViewModel.FlashbackEndScrub();
        if (!ended)
        {
            _context.ViewModel.ReportFlashbackPlaybackRejection($"scrub end ({reason})", $"FLASHBACK_UI_SCRUB_END_REJECTED reason={reason}");
        }

        Logger.Log($"FLASHBACK_UI_SCRUB_END reason={reason}");
        // Hand the visual back to the extrapolation driver from wherever the
        // pointer left it.
        _context.RefreshPlayheadMotion("scrub_end");
    }

    private void ClearLocalState()
    {
        ClearPendingMove();
        _isScrubbing = false;
        _lastUpdateTick = 0;
        _lastPointerPosition = null;
        _captureElement = null;
        _capturePointer = null;
    }

    private void ScheduleTrailingUpdate(long now)
    {
        var timer = _trailingTimer ??= CreateTrailingTimer();
        if (timer.IsRunning)
        {
            return;
        }

        var remainingTicks = Math.Max(1L, _minUpdateIntervalTicks - (now - _lastUpdateTick));
        var remaining = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond, remainingTicks * TimeSpan.TicksPerSecond / Stopwatch.Frequency));
        timer.Interval = remaining;
        timer.Start();
    }

    private DispatcherQueueTimer CreateTrailingTimer()
    {
        var timer = _context.DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Tick += (_, _) => FlushPendingMove();
        return timer;
    }

    private void FlushPendingMove()
    {
        if (!_isScrubbing || !_hasPendingMove)
        {
            ClearPendingMove();
            return;
        }

        var targetPosition = _pendingPosition;
        var pointerX = _pendingPointerX;
        ClearPendingMove();
        _lastUpdateTick = _context.GetTimestamp();
        if (!_context.ViewModel.FlashbackUpdateScrub(targetPosition))
        {
            _context.ViewModel.ReportFlashbackPlaybackRejection("scrub update", "FLASHBACK_UI_SCRUB_UPDATE_REJECTED reason=trailing");
            if (_captureElement != null && _capturePointer != null)
            {
                End(_captureElement, _capturePointer, "update_rejected");
            }
            else
            {
                ClearLocalState();
            }

            return;
        }

        _lastPointerPosition = targetPosition;
        UpdateVisual(pointerX);
    }

    private void ClearPendingMove()
    {
        _hasPendingMove = false;
        _trailingTimer?.Stop();
    }

    private void UpdateVisual(double pointerX)
    {
        var width = _context.ScrubArea.ActualWidth;
        if (!FlashbackTimelineGeometry.TryComputeFraction(pointerX, width, out var fraction)) return;

        var x = Math.Clamp(fraction * width, 0, width);
        // Magnetic = ease-out toward the pointer; longer than the pointer throttle so
        // successive events overlap into a single smooth trail rather than stepped jitter.
        _context.PositionMagneticPlayhead(x, width);

        var bufferDuration = _context.ViewModel.FlashbackBufferFilledDuration;
        if (FlashbackTimelineGeometry.IsUsableDuration(bufferDuration))
        {
            var displaySpan = _context.ResolveDisplaySpan?.Invoke(bufferDuration) ?? bufferDuration;
            _context.ViewModel.FlashbackPlaybackPosition =
                FlashbackThumbnailStripStore.TrackFractionToPosition(fraction, bufferDuration, displaySpan);
        }
    }

    private double GetPointerX(PointerRoutedEventArgs e)
        => e.GetCurrentPoint(_context.ScrubArea).Position.X;

    private TimeSpan ComputeScrubPosition(PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(_context.ScrubArea).Position;
        var width = _context.ScrubArea.ActualWidth;
        var bufferDuration = _context.ViewModel.FlashbackBufferFilledDuration;
        if (!FlashbackTimelineGeometry.TryComputeFraction(pos.X, width, out var fraction) ||
            !FlashbackTimelineGeometry.IsUsableDuration(bufferDuration))
        {
            return TimeSpan.Zero;
        }

        var displaySpan = _context.ResolveDisplaySpan?.Invoke(bufferDuration) ?? bufferDuration;
        return FlashbackThumbnailStripStore.TrackFractionToPosition(fraction, bufferDuration, displaySpan);
    }
}

internal static class FlashbackTimelineGeometry
{
    public static bool TryComputeFraction(double x, double width, out double fraction)
    {
        fraction = 0;
        if (!IsUsableTrackDimension(width) || !double.IsFinite(x))
        {
            return false;
        }

        fraction = Math.Clamp(x / width, 0, 1);
        return true;
    }

    public static bool TryComputePosition(double x, double width, TimeSpan bufferDuration, out TimeSpan position)
    {
        position = TimeSpan.Zero;
        if (!TryComputeFraction(x, width, out var fraction) || !IsUsableDuration(bufferDuration))
        {
            return false;
        }

        position = ComputePosition(fraction, bufferDuration);
        return true;
    }

    public static TimeSpan ComputePosition(double fraction, TimeSpan bufferDuration)
        => IsUsableDuration(bufferDuration)
            ? TimeSpan.FromSeconds(Math.Clamp(fraction, 0, 1) * bufferDuration.TotalSeconds)
            : TimeSpan.Zero;

    public static bool IsUsableTrackDimension(double value)
        => double.IsFinite(value) && value > 0;

    public static bool IsUsableDuration(TimeSpan value)
        => double.IsFinite(value.TotalSeconds) && value > TimeSpan.Zero;
}

internal sealed class FlashbackPlayheadMotionControllerContext
{
    public required MainViewModel ViewModel { get; init; }
    public required DispatcherQueue DispatcherQueue { get; init; }
    public required Func<bool> IsWindowClosing { get; init; }
    public required Func<bool> IsScrubbing { get; init; }
    public required FrameworkElement ScrubArea { get; init; }
    public required FrameworkElement Playhead { get; init; }
    public required FrameworkElement PlayheadHandle { get; init; }
    public required FrameworkElement PlayheadTimeBorder { get; init; }
    public Func<TimeSpan, TimeSpan>? ResolveDisplaySpan { get; init; }
}

internal sealed class FlashbackPlayheadMotionController
{
    private enum FlashbackPlayheadMotion
    {
        Snap,
        Magnetic,
    }

    private readonly FlashbackPlayheadMotionControllerContext _context;
    private Visual? _flashbackPlayheadVisual;
    private Visual? _flashbackPlayheadHandleVisual;
    private Visual? _flashbackPlayheadLabelVisual;
    private Compositor? _flashbackPlayheadCompositor;
    private CompositionEasingFunction? _flashbackPlayheadEaseWeighted;
    private bool _flashbackPlayheadVisualsReady;
    private bool _snapFlashbackPlayheadOnNextUpdate;
    private FlashbackPlaybackState? _flashbackLastPlayheadState;
    private DispatcherQueueTimer? _flashbackPlayheadAnchorTimer;
    private CompositionEasingFunction? _flashbackPlayheadEaseLinear;
    private bool _flashbackPlayheadAnchorRunning;
    private static readonly TimeSpan FlashbackPlayheadDurationMagnetic = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan FlashbackPlayheadExtrapolationHorizon = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan FlashbackPlayheadAnchorDriftCorrection = TimeSpan.FromMilliseconds(1000);

    public FlashbackPlayheadMotionController(FlashbackPlayheadMotionControllerContext context)
    {
        _context = context;
    }

    public void RequestSnapOnNextUpdate()
    {
        _snapFlashbackPlayheadOnNextUpdate = true;
    }

    public void PositionMagneticPlayhead(double x, double trackWidth)
    {
        PositionFlashbackPlayhead(x, trackWidth, FlashbackPlayheadMotion.Magnetic);
    }

    public void RefreshPlayheadMotion(string reason)
    {
        if (_context.IsScrubbing()) return;
        if (_context.IsWindowClosing()) return;

        EnsureFlashbackPlayheadVisuals();

        var trackW = _context.ScrubArea.ActualWidth;
        if (!FlashbackTimelineGeometry.IsUsableTrackDimension(trackW)) return;

        var state = _context.ViewModel.FlashbackState;

        // Anchor-timer lifecycle: only run during steady states with motion.
        if (state == FlashbackPlaybackState.Playing || state == FlashbackPlaybackState.Paused)
            StartFlashbackPlayheadAnchorTimer();
        else
            StopPlayheadAnchorTimer();

        var stateChanged = state != _flashbackLastPlayheadState;
        _flashbackLastPlayheadState = state;

        var explicitStart = stateChanged
                          || _snapFlashbackPlayheadOnNextUpdate
                          || reason == "size_changed"
                          || reason == "panel_show"
                          || reason == "scrub_end"
                          || reason == "seek";
        if (_snapFlashbackPlayheadOnNextUpdate) _snapFlashbackPlayheadOnNextUpdate = false;

        if (state == FlashbackPlaybackState.Live)
        {
            // Right-edge pin. No motion to extrapolate.
            SnapPlayheadVisualsToFraction(1.0, trackW);
            return;
        }

        var bufferDur = _context.ViewModel.FlashbackBufferFilledDuration;
        var bufferDurMs = bufferDur.TotalMilliseconds;
        if (bufferDurMs <= 0) return;

        var pos = _context.ViewModel.FlashbackPlaybackPosition;
        var posMs = pos.TotalMilliseconds;

        var posRate = state == FlashbackPlaybackState.Playing ? 1.0 : 0.0;
        var bufRate = _context.ViewModel.IsFlashbackEnabled ? 1.0 : 0.0;
        var horizonMs = FlashbackPlayheadExtrapolationHorizon.TotalMilliseconds;

        var posHorizon = TimeSpan.FromMilliseconds(Math.Max(0.0, posMs + posRate * horizonMs));
        var bufHorizon = TimeSpan.FromMilliseconds(Math.Max(1.0, bufferDurMs + bufRate * horizonMs));

        var displaySpan = _context.ResolveDisplaySpan?.Invoke(bufferDur) ?? bufferDur;
        if (displaySpan < bufferDur)
        {
            displaySpan = bufferDur;
        }

        var fracNow = FlashbackThumbnailStripStore.PositionToTrackFraction(pos, bufferDur, displaySpan);
        var fracHorizon = FlashbackThumbnailStripStore.PositionToTrackFraction(
            posHorizon,
            bufHorizon,
            displaySpan > bufHorizon ? displaySpan : bufHorizon);

        StartLinearPlayheadExtrapolation(fracNow, fracHorizon, trackW, FlashbackPlayheadExtrapolationHorizon, explicitStart);
    }

    public void StopPlayheadAnchorTimer()
    {
        if (_flashbackPlayheadAnchorTimer == null || !_flashbackPlayheadAnchorRunning) return;
        _flashbackPlayheadAnchorTimer.Stop();
        _flashbackPlayheadAnchorTimer.Tick -= FlashbackPlayheadAnchorTimer_Tick;
        _flashbackPlayheadAnchorRunning = false;
    }

    private void StartFlashbackPlayheadAnchorTimer()
    {
        _flashbackPlayheadAnchorTimer ??= _context.DispatcherQueue.CreateTimer();
        if (_flashbackPlayheadAnchorRunning) return;
        _flashbackPlayheadAnchorTimer.Interval = FlashbackPlayheadAnchorDriftCorrection;
        _flashbackPlayheadAnchorTimer.IsRepeating = true;
        _flashbackPlayheadAnchorTimer.Tick -= FlashbackPlayheadAnchorTimer_Tick;
        _flashbackPlayheadAnchorTimer.Tick += FlashbackPlayheadAnchorTimer_Tick;
        _flashbackPlayheadAnchorTimer.Start();
        _flashbackPlayheadAnchorRunning = true;
    }

    private void FlashbackPlayheadAnchorTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            if (_context.IsWindowClosing()) return;
            RefreshPlayheadMotion("anchor_tick");
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_CTI_ANCHOR_TICK_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    private void EnsureFlashbackPlayheadVisuals()
    {
        if (_flashbackPlayheadVisualsReady) return;

        _flashbackPlayheadVisual = ElementCompositionPreview.GetElementVisual(_context.Playhead);
        _flashbackPlayheadHandleVisual = ElementCompositionPreview.GetElementVisual(_context.PlayheadHandle);
        _flashbackPlayheadLabelVisual = ElementCompositionPreview.GetElementVisual(_context.PlayheadTimeBorder);
        _flashbackPlayheadCompositor = _flashbackPlayheadVisual.Compositor;
        _flashbackPlayheadEaseLinear = _flashbackPlayheadCompositor.CreateLinearEasingFunction();
        _flashbackPlayheadEaseWeighted = _flashbackPlayheadCompositor.CreateCubicBezierEasingFunction(
            new Vector2(0.2f, 0.7f), new Vector2(0.1f, 1.0f));

        ElementCompositionPreview.SetIsTranslationEnabled(_context.Playhead, true);
        ElementCompositionPreview.SetIsTranslationEnabled(_context.PlayheadHandle, true);
        ElementCompositionPreview.SetIsTranslationEnabled(_context.PlayheadTimeBorder, true);

        // Anchor Canvas.Left at 0; from now on Translation.X carries the position.
        Canvas.SetLeft(_context.Playhead, 0);
        Canvas.SetLeft(_context.PlayheadHandle, 0);
        Canvas.SetLeft(_context.PlayheadTimeBorder, 0);

        _flashbackPlayheadVisualsReady = true;
        // First placement after init must snap; otherwise the playhead would
        // sweep from x=0 when the timeline opens.
        _snapFlashbackPlayheadOnNextUpdate = true;
    }

    private void PositionFlashbackPlayhead(double x, double trackWidth, FlashbackPlayheadMotion motion)
    {
        EnsureFlashbackPlayheadVisuals();

        _context.PlayheadTimeBorder.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var labelW = _context.PlayheadTimeBorder.DesiredSize.Width;
        var handleW = GetPlayheadHandleWidth();
        var lineX = (float)Math.Clamp(x - 0.5, 0, Math.Max(0, trackWidth - 1));
        var handleX = (float)Math.Clamp(x - (handleW * 0.5), 0, Math.Max(0, trackWidth - handleW));
        var labelTargetX = ComputePlayheadLabelX(x, labelW, handleW, trackWidth);

        if (_snapFlashbackPlayheadOnNextUpdate)
        {
            _snapFlashbackPlayheadOnNextUpdate = false;
            motion = FlashbackPlayheadMotion.Snap;
        }

        if (motion == FlashbackPlayheadMotion.Snap)
        {
            SnapFlashbackPlayheadX(_flashbackPlayheadVisual, lineX);
            SnapFlashbackPlayheadX(_flashbackPlayheadHandleVisual, handleX);
            SnapFlashbackPlayheadX(_flashbackPlayheadLabelVisual, labelTargetX);
            return;
        }

        // Magnetic ease toward pointer.
        AnimateFlashbackPlayheadX(_flashbackPlayheadVisual, lineX, _flashbackPlayheadEaseWeighted, FlashbackPlayheadDurationMagnetic);
        AnimateFlashbackPlayheadX(_flashbackPlayheadHandleVisual, handleX, _flashbackPlayheadEaseWeighted, FlashbackPlayheadDurationMagnetic);
        AnimateFlashbackPlayheadX(_flashbackPlayheadLabelVisual, labelTargetX, _flashbackPlayheadEaseWeighted, FlashbackPlayheadDurationMagnetic);
    }

    private void StartLinearPlayheadExtrapolation(double fracStart, double fracEnd, double trackW, TimeSpan duration, bool explicitStart)
    {
        if (_flashbackPlayheadCompositor == null) return;
        var linear = _flashbackPlayheadEaseLinear;
        if (linear == null) return;

        var startX = fracStart * trackW;
        var endX = fracEnd * trackW;

        _context.PlayheadTimeBorder.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var labelW = _context.PlayheadTimeBorder.DesiredSize.Width;
        var handleW = GetPlayheadHandleWidth();
        var labelStart = ComputePlayheadLabelX(startX, labelW, handleW, trackW);
        var labelEnd = ComputePlayheadLabelX(endX, labelW, handleW, trackW);

        var lineStart = (float)Math.Clamp(startX - 0.5, 0, Math.Max(0, trackW - 1));
        var lineEnd = (float)Math.Clamp(endX - 0.5, 0, Math.Max(0, trackW - 1));
        var handleStart = (float)Math.Clamp(startX - (handleW * 0.5), 0, Math.Max(0, trackW - handleW));
        var handleEnd = (float)Math.Clamp(endX - (handleW * 0.5), 0, Math.Max(0, trackW - handleW));
        StartLinearKeyframe(_flashbackPlayheadVisual, lineStart, lineEnd, duration, linear, explicitStart);
        StartLinearKeyframe(_flashbackPlayheadHandleVisual, handleStart, handleEnd, duration, linear, explicitStart);
        StartLinearKeyframe(_flashbackPlayheadLabelVisual, labelStart, labelEnd, duration, linear, explicitStart);
    }

    private static void StartLinearKeyframe(Visual? v, float startX, float endX, TimeSpan duration, CompositionEasingFunction linear, bool explicitStart)
    {
        if (v == null) return;
        var anim = v.Compositor.CreateScalarKeyFrameAnimation();
        if (explicitStart) anim.InsertKeyFrame(0f, startX);
        anim.InsertKeyFrame(1f, endX, linear);
        anim.Duration = duration;
        v.StartAnimation("Translation.X", anim);
    }

    private void SnapPlayheadVisualsToFraction(double frac, double trackW)
    {
        var x = frac * trackW;
        var handleW = GetPlayheadHandleWidth();
        var lineX = (float)Math.Clamp(x - 0.5, 0, Math.Max(0, trackW - 1));
        var handleX = (float)Math.Clamp(x - (handleW * 0.5), 0, Math.Max(0, trackW - handleW));
        SnapFlashbackPlayheadX(_flashbackPlayheadVisual, lineX);
        SnapFlashbackPlayheadX(_flashbackPlayheadHandleVisual, handleX);

        _context.PlayheadTimeBorder.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var labelW = _context.PlayheadTimeBorder.DesiredSize.Width;
        var labelX = ComputePlayheadLabelX(x, labelW, handleW, trackW);
        SnapFlashbackPlayheadX(_flashbackPlayheadLabelVisual, labelX);
    }

    private double GetPlayheadHandleWidth()
    {
        var w = _context.PlayheadHandle.Width;
        return double.IsFinite(w) && w > 0 ? w : 9.0;
    }

    private static float ComputePlayheadLabelX(double x, double labelW, double handleW, double trackW)
    {
        // Keep the timecode badge cleanly beside the crown rather than overlapping it at either edge.
        const double gap = 4.0;
        var rightOfHandle = x + (handleW * 0.5) + gap;
        if (rightOfHandle + labelW <= trackW)
        {
            return (float)Math.Max(0, rightOfHandle);
        }

        var leftOfHandle = x - (handleW * 0.5) - gap - labelW;
        return (float)Math.Clamp(leftOfHandle, 0, Math.Max(0, trackW - labelW));
    }

    private void AnimateFlashbackPlayheadX(Visual? visual, float targetX, CompositionEasingFunction? easing, TimeSpan duration)
    {
        if (visual == null || _flashbackPlayheadCompositor == null || easing == null) return;
        var anim = _flashbackPlayheadCompositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(1f, targetX, easing);
        anim.Duration = duration;
        visual.StartAnimation("Translation.X", anim);
    }

    private static void SnapFlashbackPlayheadX(Visual? visual, float targetX)
    {
        if (visual == null) return;
        visual.StopAnimation("Translation.X");
        visual.Properties.InsertVector3("Translation", new Vector3(targetX, 0f, 0f));
    }
}
