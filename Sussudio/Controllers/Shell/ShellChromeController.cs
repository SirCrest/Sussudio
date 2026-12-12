using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Sussudio.ViewModels;
using Windows.Foundation;
using Windows.UI;

namespace Sussudio.Controllers;

internal sealed class ControlBarAnimationControllerContext
{
    public required IReadOnlyList<FrameworkElement> ControlBarButtons { get; init; }
}

internal sealed class ControlBarAnimationController
{
    private static readonly TimeSpan PressDuration = TimeSpan.FromMilliseconds(90);
    private static readonly TimeSpan ReleaseDuration = TimeSpan.FromMilliseconds(120);
    private readonly ControlBarAnimationControllerContext _context;

    public ControlBarAnimationController(ControlBarAnimationControllerContext context)
    {
        _context = context;
    }

    public void AttachHoverAnimations()
    {
        // Standard buttons rely on crisp background-only visual states (no web-app hover scaling
        // that blurs 16px glyphs). Only hero transport buttons receive subtle 0.97x tactile press.
        foreach (var button in _context.ControlBarButtons)
        {
            if (button.Name is not ("RecordButton" or "PreviewButton"))
            {
                continue;
            }

            var visual = ElementCompositionPreview.GetElementVisual(button);
            var compositor = visual.Compositor;
            var centerExpr = compositor.CreateExpressionAnimation(
                "Vector3(this.Target.Size.X * 0.5f, this.Target.Size.Y * 0.5f, 0.0f)");
            visual.StartAnimation("CenterPoint", centerExpr);

            button.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) =>
                AnimateScale(visual, 0.97f, PressDuration)), handledEventsToo: true);
            button.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) =>
                AnimateScale(visual, 1.0f, ReleaseDuration)), handledEventsToo: true);
            button.PointerExited += (_, _) => AnimateScale(visual, 1.0f, ReleaseDuration);
            button.PointerCanceled += (_, _) => AnimateScale(visual, 1.0f, ReleaseDuration);
        }
    }

    private static void AnimateScale(Visual visual, float to, TimeSpan duration)
    {
        var compositor = visual.Compositor;
        using var easing = compositor.CreateCubicBezierEasingFunction(
            PreviewLayoutMotionController.EaseOutExpoP1, PreviewLayoutMotionController.EaseOutExpoP2);
        using var anim = compositor.CreateVector3KeyFrameAnimation();
        anim.InsertKeyFrame(1f, new Vector3(to, to, 1f), easing);
        anim.Duration = duration;
        anim.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        visual.StartAnimation("Scale", anim);
    }
}

internal sealed class ShellElevationControllerContext
{
    public required UIElement ControlBarBorder { get; init; }
    public required UIElement SettingsOverlayPanel { get; init; }
    public required UIElement RecordButton { get; init; }
}

internal sealed class ShellElevationController
{
    private readonly ShellElevationControllerContext _context;

    public ShellElevationController(ShellElevationControllerContext context)
    {
        _context = context;
    }

    public void Apply()
    {
        // Docked matte graphite chrome uses clean surface contrast and 1px hairlines rather than
        // ThemeShadow Z-translations (which also conflict with Composition Translation animations).
        _ = _context;
    }
}

internal sealed class ShellPropertyChangedControllerContext
{
    public required StatsOverlayCompositionController StatsOverlayComposition { get; init; }
    public required SettingsShelfController SettingsShelf { get; init; }
    public required Func<bool> IsStatsVisible { get; init; }
    public required Func<bool> IsSettingsVisible { get; init; }
}

internal sealed class ShellPropertyChangedController
{
    private readonly ShellPropertyChangedControllerContext _context;

    public ShellPropertyChangedController(ShellPropertyChangedControllerContext context)
    {
        _context = context;
    }

    public bool TryHandlePropertyChanged(string propertyName)
    {
        if (_context.StatsOverlayComposition.TryHandlePropertyChanged(propertyName, _context.IsStatsVisible()))
        {
            return true;
        }

        if (_context.SettingsShelf.TryHandlePropertyChanged(propertyName, _context.IsSettingsVisible()))
        {
            return true;
        }

        return false;
    }
}

internal sealed class SettingsShelfControllerContext
{
    public required DispatcherQueue DispatcherQueue { get; init; }
    public required FrameworkElement SettingsOverlayPanel { get; init; }
    public required FrameworkElement SettingsShelfSpacer { get; init; }
    public required PreviewLayoutMotionController PreviewLayoutMotion { get; init; }
    public Func<bool>? IsFullScreen { get; init; }
    public Action<bool>? SyncViewModelVisibility { get; init; }
    public FrameworkElement? SettingsActiveIndicator { get; init; }
    public Button? SettingsToggleButton { get; init; }
}

internal sealed class SettingsShelfController
{
    private const float SlideOffsetY = 16f;
    private static readonly TimeSpan OpenDuration = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan CloseDuration = TimeSpan.FromMilliseconds(170);
    private static readonly SolidColorBrush ToggleActiveFill = new(Color.FromArgb(0xFF, 0x23, 0x25, 0x2A));
    private static readonly SolidColorBrush ToggleIdleFill = new(Color.FromArgb(0x00, 0x00, 0x00, 0x00));

    private readonly SettingsShelfControllerContext _context;
    private Visual? _panelVisual;
    private Compositor? _compositor;
    private CompositionScopedBatch? _activeBatch;
    private TypedEventHandler<object, CompositionBatchCompletedEventArgs>? _completedHandler;
    private DispatcherQueueTimer? _failsafeTimer;
    private long _revision;
    private bool _isAnimating;
    private bool? _targetVisible;

    public SettingsShelfController(SettingsShelfControllerContext context)
    {
        _context = context;
        _context.SettingsOverlayPanel.SizeChanged += OnPanelSizeChanged;
    }

    public bool IsAnimating => _isAnimating;

    public bool IsVisible => _targetVisible ?? (_context.SettingsOverlayPanel.Visibility == Visibility.Visible);

    public void Toggle()
    {
        if (IsVisible)
        {
            Hide();
        }
        else
        {
            Show();
        }
    }

    public void ApplyVisibility(bool visible)
    {
        if (visible == IsVisible)
        {
            return;
        }

        if (visible)
        {
            Show();
        }
        else
        {
            Hide();
        }
    }

    public bool TryHandlePropertyChanged(string propertyName, bool isSettingsVisible)
    {
        switch (propertyName)
        {
            case nameof(MainViewModel.IsSettingsVisible):
                ApplyVisibility(isSettingsVisible);
                return true;

            default:
                return false;
        }
    }

    public void Show()
        => Animate(show: true);

    public void Hide()
        => Animate(show: false);

    public void ResetAnimationState()
    {
        _revision++;
        StopBatchAndAnimations();
        _context.SettingsShelfSpacer.Height = 0;
        _context.SettingsShelfSpacer.Visibility = Visibility.Collapsed;
        ResetVisualToSettled(visible: _context.SettingsOverlayPanel.Visibility == Visibility.Visible);
        UpdateActiveIndicator(_context.SettingsOverlayPanel.Visibility == Visibility.Visible);
        _isAnimating = false;
        _targetVisible = null;
    }

    public void RestoreSpacerAfterFullScreen(bool visible)
    {
        if (visible)
        {
            var height = MeasurePanelHeightWithMargin();
            _context.SettingsShelfSpacer.Height = height;
            _context.SettingsShelfSpacer.Visibility = height > 0 ? Visibility.Visible : Visibility.Collapsed;
            ResetVisualToSettled(visible: true);
            UpdateActiveIndicator(true);
        }
        else
        {
            _context.SettingsShelfSpacer.Height = 0;
            _context.SettingsShelfSpacer.Visibility = Visibility.Collapsed;
            UpdateActiveIndicator(false);
        }
    }

    private void Animate(bool show)
    {
        var currentlyVisible = _context.SettingsOverlayPanel.Visibility == Visibility.Visible;
        if (!_isAnimating && currentlyVisible == show)
        {
            UpdateActiveIndicator(show);
            return;
        }

        if (_isAnimating && _targetVisible == show)
        {
            return;
        }

        EnsureVisual();
        var revision = ++_revision;
        var wasAnimating = _isAnimating;
        StopBatchOnly();
        _isAnimating = true;
        _targetVisible = show;
        _context.SyncViewModelVisibility?.Invoke(show);
        UpdateActiveIndicator(show);

        // Disable hit-testing immediately when hiding so a fading drawer can never eat clicks.
        _context.SettingsOverlayPanel.IsHitTestVisible = show;
        if (show)
        {
            _context.SettingsOverlayPanel.Visibility = Visibility.Visible;
        }

        var fullScreen = _context.IsFullScreen?.Invoke() ?? false;
        var duration = show ? OpenDuration : CloseDuration;
        var flipDuration = TimeSpan.FromMilliseconds(show ? 320 : 220);

        if (!fullScreen)
        {
            var spacerHeight = show ? MeasurePanelHeightWithMargin() : 0.0;
            _context.PreviewLayoutMotion.AnimateAroundLayoutChange(() =>
            {
                _context.SettingsShelfSpacer.Height = spacerHeight;
                _context.SettingsShelfSpacer.Visibility = show && spacerHeight > 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }, flipDuration);
        }

        if (!_context.PreviewLayoutMotion.AnimationsEnabled)
        {
            ResetVisualToSettled(show);
            if (!show)
            {
                _context.SettingsOverlayPanel.Visibility = Visibility.Collapsed;
            }

            _isAnimating = false;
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
        _completedHandler = (_, _) => _context.DispatcherQueue.TryEnqueue(() => CompleteAnimationIfCurrent(revision, show));
        batch.Completed += _completedHandler;
        visual.StartAnimation("Translation.Y", translateAnim);
        visual.StartAnimation("Opacity", opacityAnim);
        batch.End();

        ArmFailsafeTimer(revision, show, duration);
    }

    private void CompleteAnimationIfCurrent(long revision, bool show)
    {
        if (revision != _revision)
        {
            return;
        }

        StopBatchOnly();
        if (!show)
        {
            _context.SettingsOverlayPanel.Visibility = Visibility.Collapsed;
            _context.SettingsOverlayPanel.IsHitTestVisible = false;
            _context.SettingsShelfSpacer.Height = 0;
            _context.SettingsShelfSpacer.Visibility = Visibility.Collapsed;
        }
        else
        {
            _context.SettingsOverlayPanel.IsHitTestVisible = true;
        }

        ResetVisualToSettled(show);
        _isAnimating = false;
        _targetVisible = null;
    }

    private void ArmFailsafeTimer(long revision, bool show, TimeSpan duration)
    {
        _failsafeTimer?.Stop();
        _failsafeTimer = _context.DispatcherQueue.CreateTimer();
        _failsafeTimer.Interval = duration + TimeSpan.FromMilliseconds(140);
        _failsafeTimer.IsRepeating = false;
        _failsafeTimer.Tick += (_, _) => CompleteAnimationIfCurrent(revision, show);
        _failsafeTimer.Start();
    }

    private void OnPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isAnimating ||
            (_context.IsFullScreen?.Invoke() ?? false) ||
            _context.SettingsOverlayPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        var margin = _context.SettingsOverlayPanel.Margin;
        var totalHeight = e.NewSize.Height + margin.Top + margin.Bottom;
        if (totalHeight > 0 && Math.Abs(_context.SettingsShelfSpacer.Height - totalHeight) >= 1.0)
        {
            _context.SettingsShelfSpacer.Height = totalHeight;
            _context.SettingsShelfSpacer.Visibility = Visibility.Visible;
        }
    }

    private double MeasurePanelHeightWithMargin()
    {
        var panel = _context.SettingsOverlayPanel;
        var availableWidth = panel.Parent is FrameworkElement parent && parent.ActualWidth > 0
            ? parent.ActualWidth
            : 1200.0;
        panel.Measure(new Size(availableWidth, double.PositiveInfinity));
        var desired = panel.DesiredSize.Height;
        if (desired > 0)
        {
            return desired;
        }

        var margin = panel.Margin;
        return Math.Max(0, panel.ActualHeight + margin.Top + margin.Bottom);
    }

    private void UpdateActiveIndicator(bool active)
    {
        if (_context.SettingsActiveIndicator != null)
        {
            _context.SettingsActiveIndicator.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_context.SettingsToggleButton != null)
        {
            _context.SettingsToggleButton.Background = active ? ToggleActiveFill : ToggleIdleFill;
        }
    }

    private void EnsureVisual()
    {
        if (_compositor != null)
        {
            return;
        }

        ElementCompositionPreview.SetIsTranslationEnabled(_context.SettingsOverlayPanel, true);
        _panelVisual = ElementCompositionPreview.GetElementVisual(_context.SettingsOverlayPanel);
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
        _panelVisual.Opacity = visible ? 1f : 0f;
        _context.SettingsOverlayPanel.Opacity = 1.0;
    }
}

internal sealed class StatusStripPresentationControllerContext
{
    public required InfoBar DiskWarningInfoBar { get; init; }
    public required TextBlock StatusTextBlock { get; init; }
    public required TextBlock RecordingTimeTextBlock { get; init; }
    public required TextBlock DiskSpaceTextBlock { get; init; }
    public required TextBlock RecordingSizeTextBlock { get; init; }
    public required TextBlock RecordingBitrateTextBlock { get; init; }
    public FrameworkElement? RecordingStatsPanel { get; init; }
    public Border? StatusIndicatorDot { get; init; }
    public Border? StatusPillBorder { get; init; }
}

internal readonly record struct StatusStripPresentationSnapshot(
    string StatusText,
    string RecordingTime,
    string DiskSpaceInfo,
    string RecordingSizeInfo,
    string RecordingBitrateInfo,
    string FlashbackBitrateInfo,
    bool IsDiskWarningActive,
    bool IsRecording);

internal sealed class StatusStripPresentationController
{
    private static readonly SolidColorBrush StatusIdleDotBrush = new(Color.FromArgb(0xFF, 0x46, 0x48, 0x4D));
    private static readonly SolidColorBrush StatusActiveDotBrush = new(Color.FromArgb(0xFF, 0x3D, 0xD6, 0x8C));
    private static readonly SolidColorBrush StatusRecordDotBrush = new(Color.FromArgb(0xFF, 0xF2, 0x35, 0x3B));
    private static readonly SolidColorBrush StatusWarnDotBrush = new(Color.FromArgb(0xFF, 0xF0, 0xB4, 0x3C));
    private static readonly SolidColorBrush StatusErrorDotBrush = new(Color.FromArgb(0xFF, 0xF2, 0x35, 0x3B));

    private readonly StatusStripPresentationControllerContext _context;

    public StatusStripPresentationController(StatusStripPresentationControllerContext context)
    {
        _context = context;
        _context.StatusTextBlock.IsTextTrimmedChanged += (_, _) => UpdateStatusToolTip();
    }

    public void ApplyInitial(StatusStripPresentationSnapshot snapshot)
    {
        UpdateStatusText(snapshot.StatusText, snapshot.IsRecording);
        UpdateRecordingTime(snapshot.RecordingTime);
        UpdateDiskSpace(snapshot.DiskSpaceInfo);
        UpdateRecordingSize(snapshot.RecordingSizeInfo);
        UpdateRecordingBitrate(snapshot.RecordingBitrateInfo);
        UpdateRecordingStatsVisibility(snapshot.IsRecording);
        UpdateDiskWarning(snapshot.IsDiskWarningActive);
    }

    public void UpdateRecordingStatsVisibility(bool isRecording)
    {
        if (_context.RecordingStatsPanel != null)
        {
            _context.RecordingStatsPanel.Visibility = isRecording
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    public static bool HandlesProperty(string? propertyName)
        => propertyName is nameof(MainViewModel.StatusText)
            or nameof(MainViewModel.RecordingTime)
            or nameof(MainViewModel.DiskSpaceInfo)
            or nameof(MainViewModel.RecordingSizeInfo)
            or nameof(MainViewModel.RecordingBitrateInfo)
            or nameof(MainViewModel.FlashbackBitrateInfo)
            or nameof(MainViewModel.IsDiskWarningActive);

    public bool TryHandlePropertyChanged(
        string? propertyName,
        StatusStripPresentationSnapshot snapshot,
        Action applyWindowTitle)
    {
        switch (propertyName)
        {
            case nameof(MainViewModel.StatusText):
                UpdateStatusText(snapshot.StatusText, snapshot.IsRecording);
                return true;

            case nameof(MainViewModel.RecordingTime):
                UpdateRecordingTime(snapshot.RecordingTime);
                if (snapshot.IsRecording)
                {
                    applyWindowTitle();
                }

                return true;

            case nameof(MainViewModel.DiskSpaceInfo):
                UpdateDiskSpace(snapshot.DiskSpaceInfo);
                return true;

            case nameof(MainViewModel.RecordingSizeInfo):
                UpdateRecordingSize(snapshot.RecordingSizeInfo);
                return true;

            case nameof(MainViewModel.RecordingBitrateInfo):
                UpdateRecordingBitrate(snapshot.RecordingBitrateInfo);
                return true;

            case nameof(MainViewModel.FlashbackBitrateInfo):
                UpdateFlashbackBitrate(snapshot.FlashbackBitrateInfo, snapshot.IsRecording);
                return true;

            case nameof(MainViewModel.IsDiskWarningActive):
                UpdateDiskWarning(snapshot.IsDiskWarningActive);
                return true;

            default:
                return false;
        }
    }

    private void UpdateStatusText(string statusText, bool isRecording)
    {
        _context.StatusTextBlock.Text = statusText;
        _context.StatusTextBlock.Visibility = IsRoutineStatusChatter(statusText)
            ? Visibility.Collapsed
            : Visibility.Visible;
        UpdateStatusTone(statusText, isRecording);
        UpdateStatusToolTip();
    }

    private static bool IsRoutineStatusChatter(string? statusText)
    {
        if (string.IsNullOrWhiteSpace(statusText))
        {
            return true;
        }

        var trimmed = statusText.Trim();
        return string.Equals(trimmed, "Ready", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Preview started", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Preview stopped", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Preview starting...", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Starting preview...", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Stopping preview...", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Recording", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "Recording...", StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateStatusTone(string statusText, bool isRecording)
    {
        if (_context.StatusIndicatorDot == null && _context.StatusPillBorder == null)
        {
            return;
        }

        var text = statusText ?? string.Empty;
        var isIdle = string.IsNullOrWhiteSpace(text) ||
                     string.Equals(text, "Ready", StringComparison.OrdinalIgnoreCase);

        SolidColorBrush dotBrush;
        if (isRecording)
        {
            dotBrush = StatusRecordDotBrush;
        }
        else if (isIdle)
        {
            dotBrush = StatusIdleDotBrush;
        }
        else if (text.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("unavailable", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("timed out", StringComparison.OrdinalIgnoreCase))
        {
            dotBrush = StatusErrorDotBrush;
        }
        else if (text.Contains("warn", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("cancel", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("paused", StringComparison.OrdinalIgnoreCase) ||
                 text.StartsWith("no ", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains(" no ", StringComparison.OrdinalIgnoreCase))
        {
            dotBrush = StatusWarnDotBrush;
        }
        else
        {
            dotBrush = StatusActiveDotBrush;
        }

        if (_context.StatusIndicatorDot != null)
        {
            _context.StatusIndicatorDot.Background = dotBrush;
        }

        if (_context.StatusPillBorder != null)
        {
            _context.StatusPillBorder.Opacity = isIdle ? 0.65 : 1.0;
        }
    }

    // The status line is one ellipsis-trimmed row, so a long message is cut off. Offer the
    // full text as a tooltip only while it is trimmed; a message that fits needs no tooltip.
    private void UpdateStatusToolTip()
    {
        var statusTextBlock = _context.StatusTextBlock;
        ToolTipService.SetToolTip(
            statusTextBlock,
            statusTextBlock.IsTextTrimmed ? statusTextBlock.Text : null);
    }

    private void UpdateRecordingTime(string recordingTime)
    {
        _context.RecordingTimeTextBlock.Text = recordingTime;
    }

    private void UpdateDiskSpace(string diskSpaceInfo)
    {
        _context.DiskSpaceTextBlock.Text = diskSpaceInfo;
    }

    private void UpdateRecordingSize(string recordingSizeInfo)
    {
        _context.RecordingSizeTextBlock.Text = recordingSizeInfo;
    }

    private void UpdateRecordingBitrate(string recordingBitrateInfo)
    {
        _context.RecordingBitrateTextBlock.Text = recordingBitrateInfo;
    }

    // While not recording, the bitrate slot shows Flashback's write rate. The view model
    // resets that rate to the no-value mark whenever Flashback stops buffering, including
    // when it is turned off, so no enabled check is needed here.
    public void UpdateFlashbackBitrate(string flashbackBitrateInfo, bool isRecording)
    {
        if (!isRecording)
        {
            _context.RecordingBitrateTextBlock.Text = flashbackBitrateInfo;
        }
    }

    // Turning Flashback on or off changes which rate the idle bitrate slot shows, so
    // re-project it rather than leave the last Flashback rate behind.
    public void RefreshIdleBitrateSlot(
        bool isRecording,
        bool isFlashbackEnabled,
        string flashbackBitrateInfo,
        string recordingBitrateInfo)
    {
        if (isRecording)
        {
            return;
        }

        _context.RecordingBitrateTextBlock.Text = isFlashbackEnabled
            ? flashbackBitrateInfo
            : recordingBitrateInfo;
    }

    private void UpdateDiskWarning(bool isDiskWarningActive)
    {
        _context.DiskWarningInfoBar.IsOpen = isDiskWarningActive;
    }
}

internal sealed class WindowTitleController
{
    private const string DefaultTitle = "Simple Sussudio";

    private readonly string _baseTitle;
    private readonly string _buildDateLabel;

    public WindowTitleController()
        : this(BuildWindowTitleBase(), BuildWindowDateLabel())
    {
    }

    internal WindowTitleController(string baseTitle)
        : this(baseTitle, string.Empty)
    {
    }

    internal WindowTitleController(string baseTitle, string buildDateLabel)
    {
        _baseTitle = string.IsNullOrWhiteSpace(baseTitle) ? DefaultTitle : baseTitle;
        _buildDateLabel = buildDateLabel ?? string.Empty;
    }

    public string BuildDateLabel => _buildDateLabel;

    public string BuildTitle(bool isRecording, string recordingTime)
        => FormatTitle(_baseTitle, isRecording, recordingTime);

    internal static string BuildWindowTitleBase()
        => TryGetExecutableBuildTime(out var buildTime)
            ? FormatBuildTitle(buildTime)
            : DefaultTitle;

    internal static string BuildWindowDateLabel()
        => TryGetExecutableBuildTime(out var buildTime)
            ? FormatBuildDateLabel(buildTime)
            : string.Empty;

    private static bool TryGetExecutableBuildTime(out DateTime buildTime)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            buildTime = DateTime.MinValue;
            return false;
        }

        buildTime = File.GetLastWriteTime(exePath);
        return buildTime != DateTime.MinValue;
    }

    internal static string FormatBuildTitle(DateTime buildTime)
    {
        if (buildTime == DateTime.MinValue)
        {
            return DefaultTitle;
        }

        return $"{DefaultTitle} (build {buildTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)})";
    }

    internal static string FormatBuildDateLabel(DateTime buildTime)
    {
        if (buildTime == DateTime.MinValue)
        {
            return string.Empty;
        }

        return $"build {buildTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}";
    }

    internal static string FormatTitle(string baseTitle, bool isRecording, string recordingTime)
        => isRecording ? $"{baseTitle} - REC {recordingTime}" : baseTitle;
}

internal enum ResponsiveCaptureSettingsLayoutKind
{
    Wide,
    Narrow,
}

internal readonly record struct ResponsiveGridSlot(int Row, int Column);

internal readonly record struct ResponsiveCaptureSettingsPlacement(
    bool CollapseCaptureOptionColumns,
    ResponsiveGridSlot VideoFormat,
    ResponsiveGridSlot Preset,
    ResponsiveGridSlot Split,
    ResponsiveGridSlot CustomBitrate);

internal static class ResponsiveShellLayoutPolicy
{
    public const double ControlBarLabelThreshold = 900.0;
    public const double CaptureSettingsNarrowWidth = 700.0;

    private static readonly ResponsiveCaptureSettingsPlacement NarrowPlacement = new(
        true,
        new ResponsiveGridSlot(1, 1),
        new ResponsiveGridSlot(1, 2),
        new ResponsiveGridSlot(1, 3),
        new ResponsiveGridSlot(1, 2));

    private static readonly ResponsiveCaptureSettingsPlacement WidePlacement = new(
        false,
        new ResponsiveGridSlot(0, 0),
        new ResponsiveGridSlot(0, 5),
        new ResponsiveGridSlot(0, 6),
        new ResponsiveGridSlot(0, 5));

    public static bool ShouldShowControlBarLabels(double controlBarWidth)
        => controlBarWidth >= ControlBarLabelThreshold;

    public static ResponsiveCaptureSettingsLayoutKind GetCaptureSettingsLayoutKind(double width)
        => width < CaptureSettingsNarrowWidth
            ? ResponsiveCaptureSettingsLayoutKind.Narrow
            : ResponsiveCaptureSettingsLayoutKind.Wide;

    public static ResponsiveCaptureSettingsPlacement GetCaptureSettingsPlacement(
        ResponsiveCaptureSettingsLayoutKind layoutKind)
        => layoutKind == ResponsiveCaptureSettingsLayoutKind.Narrow
            ? NarrowPlacement
            : WidePlacement;
}

internal sealed class ControlBarLabelVisibilityControllerContext
{
    public required Border ControlBarBorder { get; init; }
    public required UIElement[] ControlBarLabels { get; init; }
}

internal sealed class ControlBarLabelVisibilityController
{
    private readonly ControlBarLabelVisibilityControllerContext _context;
    private bool _toggleLabelsVisible;

    public ControlBarLabelVisibilityController(ControlBarLabelVisibilityControllerContext context)
    {
        _context = context;
    }

    public void Attach()
    {
        _context.ControlBarBorder.SizeChanged += (_, e) => ApplyControlBarWidth(e.NewSize.Width);
    }

    private void ApplyControlBarWidth(double controlBarWidth)
    {
        var showLabels = ResponsiveShellLayoutPolicy.ShouldShowControlBarLabels(controlBarWidth);
        if (showLabels == _toggleLabelsVisible)
        {
            return;
        }

        _toggleLabelsVisible = showLabels;
        var visibility = showLabels ? Visibility.Visible : Visibility.Collapsed;
        foreach (var label in _context.ControlBarLabels)
        {
            label.Visibility = visibility;
        }
    }
}

internal sealed class ResponsiveShellLayoutControllerContext
{
    public required Grid CaptureSettingsGrid { get; init; }
    public required ColumnDefinition VideoFormatColumn { get; init; }
    public required ColumnDefinition PresetColumn { get; init; }
    public required ColumnDefinition SplitColumn { get; init; }
    public required FrameworkElement VideoFormatPanel { get; init; }
    public required FrameworkElement PresetPanel { get; init; }
    public required FrameworkElement SplitPanel { get; init; }
    public required FrameworkElement CustomBitratePanel { get; init; }
}

internal sealed class ResponsiveShellLayoutController
{
    private readonly ResponsiveShellLayoutControllerContext _context;
    private bool _captureSettingsNarrow;

    public ResponsiveShellLayoutController(ResponsiveShellLayoutControllerContext context)
    {
        _context = context;
    }

    public void Attach()
    {
        _context.CaptureSettingsGrid.SizeChanged += (_, e) => ApplyCaptureSettingsWidth(e.NewSize.Width);
    }

    private void ApplyCaptureSettingsWidth(double width)
    {
        var layoutKind = ResponsiveShellLayoutPolicy.GetCaptureSettingsLayoutKind(width);
        var narrow = layoutKind == ResponsiveCaptureSettingsLayoutKind.Narrow;
        if (narrow == _captureSettingsNarrow)
        {
            return;
        }

        _captureSettingsNarrow = narrow;
        ApplyCaptureSettingsLayout(ResponsiveShellLayoutPolicy.GetCaptureSettingsPlacement(layoutKind));
    }

    private void ApplyCaptureSettingsLayout(ResponsiveCaptureSettingsPlacement placement)
    {
        var responsiveColumnWidth = placement.CollapseCaptureOptionColumns
            ? new GridLength(0)
            : new GridLength(1, GridUnitType.Star);
        _context.VideoFormatColumn.Width = responsiveColumnWidth;
        _context.PresetColumn.Width = responsiveColumnWidth;
        _context.SplitColumn.Width = responsiveColumnWidth;
        ApplyGridSlot(_context.VideoFormatPanel, placement.VideoFormat);
        ApplyGridSlot(_context.PresetPanel, placement.Preset);
        ApplyGridSlot(_context.SplitPanel, placement.Split);
        ApplyGridSlot(_context.CustomBitratePanel, placement.CustomBitrate);
    }

    private static void ApplyGridSlot(FrameworkElement element, ResponsiveGridSlot slot)
    {
        Grid.SetRow(element, slot.Row);
        Grid.SetColumn(element, slot.Column);
    }
}

internal sealed class LiveSignalInfoControllerContext
{
    public required DispatcherQueue DispatcherQueue { get; init; }
    public required StackPanel LiveSignalInfoPanel { get; init; }
    public required ScaleTransform LiveSignalInfoScale { get; init; }
    public required TextBlock LiveResolutionTextBlock { get; init; }
    public required TextBlock LiveFrameRateTextBlock { get; init; }
    public required TextBlock LivePixelFormatTextBlock { get; init; }
    public FrameworkElement? SignalDot { get; init; }
}

internal sealed class LiveSignalInfoController
{
    private const string LiveInfoUnavailable = "\u2014";
    private static readonly TimeSpan ShowDebounce = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan HideDebounce = TimeSpan.FromMilliseconds(800);

    private readonly LiveSignalInfoControllerContext _context;
    private bool _visible;
    private DispatcherQueueTimer? _showDebounceTimer;
    private DispatcherQueueTimer? _hideDebounceTimer;
    private string _liveResolution = LiveInfoUnavailable;
    private string _liveFrameRate = LiveInfoUnavailable;
    private string _livePixelFormat = LiveInfoUnavailable;

    public LiveSignalInfoController(LiveSignalInfoControllerContext context)
    {
        _context = context;
    }

    public void Update(string liveResolution, string liveFrameRate, string livePixelFormat)
    {
        _liveResolution = liveResolution;
        _liveFrameRate = liveFrameRate;
        _livePixelFormat = livePixelFormat;
        _context.LiveResolutionTextBlock.Text = liveResolution;
        _context.LiveFrameRateTextBlock.Text = liveFrameRate;
        _context.LivePixelFormatTextBlock.Text = livePixelFormat;

        if (HasCompleteLiveSignal() && !_visible)
        {
            if (_showDebounceTimer is null)
            {
                _showDebounceTimer = _context.DispatcherQueue.CreateTimer();
                _showDebounceTimer.Interval = ShowDebounce;
                _showDebounceTimer.IsRepeating = false;
                _showDebounceTimer.Tick += (_, _) =>
                {
                    _showDebounceTimer = null;
                    if (HasCompleteLiveSignal() && !_visible)
                    {
                        _visible = true;
                        AnimateIn();
                    }
                };
            }

            _showDebounceTimer.Start();
        }
        else if (!HasCompleteLiveSignal())
        {
            StopShowDebounce();

            if (_visible)
            {
                if (_hideDebounceTimer is null)
                {
                    _hideDebounceTimer = _context.DispatcherQueue.CreateTimer();
                    _hideDebounceTimer.Interval = HideDebounce;
                    _hideDebounceTimer.IsRepeating = false;
                    _hideDebounceTimer.Tick += (_, _) =>
                    {
                        _hideDebounceTimer = null;
                        if (HasMissingLiveSignal() && _visible)
                        {
                            _visible = false;
                            AnimateOut();
                        }
                    };
                }

                _hideDebounceTimer.Start();
            }
        }
        else if (HasCompleteLiveSignal() && _hideDebounceTimer is not null)
        {
            StopHideDebounce();
        }
    }

    public bool TryHandlePropertyChanged(string propertyName, string liveResolution, string liveFrameRate, string livePixelFormat)
    {
        switch (propertyName)
        {
            case nameof(MainViewModel.LiveResolution):
            case nameof(MainViewModel.LiveFrameRate):
            case nameof(MainViewModel.LivePixelFormat):
                Update(liveResolution, liveFrameRate, livePixelFormat);
                return true;

            default:
                return false;
        }
    }

    public void StopTimers()
    {
        StopShowDebounce();
        StopHideDebounce();
    }

    private bool HasCompleteLiveSignal()
        => _liveResolution != LiveInfoUnavailable &&
           _liveFrameRate != LiveInfoUnavailable &&
           _livePixelFormat != LiveInfoUnavailable;

    private bool HasMissingLiveSignal()
        => _liveResolution == LiveInfoUnavailable ||
           _liveFrameRate == LiveInfoUnavailable ||
           _livePixelFormat == LiveInfoUnavailable;

    private void StopShowDebounce()
    {
        _showDebounceTimer?.Stop();
        _showDebounceTimer = null;
    }

    private void StopHideDebounce()
    {
        _hideDebounceTimer?.Stop();
        _hideDebounceTimer = null;
    }

    private static readonly SolidColorBrush SignalLockedDotBrush = new(Color.FromArgb(0xFF, 0xD8, 0xDA, 0xE0));
    private static readonly SolidColorBrush SignalIdleDotBrush = new(Color.FromArgb(0xFF, 0x52, 0x55, 0x5E));

    private void AnimateIn()
    {
        if (_context.SignalDot is IconElement icon)
        {
            icon.Foreground = SignalLockedDotBrush;
        }
        else if (_context.SignalDot is Border dot)
        {
            dot.Background = SignalLockedDotBrush;
        }
        else if (_context.SignalDot is Microsoft.UI.Xaml.Shapes.Shape shape)
        {
            shape.Fill = SignalLockedDotBrush;
        }

        _context.LiveSignalInfoScale.ScaleX = 1.0;
        _context.LiveSignalInfoScale.ScaleY = 1.0;
        _context.LiveSignalInfoPanel.Opacity = 1.0;
        _context.LiveSignalInfoPanel.Visibility = Visibility.Visible;

        var visual = ElementCompositionPreview.GetElementVisual(_context.LiveSignalInfoPanel);
        var compositor = visual.Compositor;
        using var easing = compositor.CreateCubicBezierEasingFunction(
            PreviewLayoutMotionController.EaseOutExpoP1, PreviewLayoutMotionController.EaseOutExpoP2);
        using var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.InsertKeyFrame(0f, 0f);
        opacityAnim.InsertKeyFrame(1f, 1f, easing);
        opacityAnim.Duration = TimeSpan.FromMilliseconds(180);
        visual.StartAnimation("Opacity", opacityAnim);
    }

    private void AnimateOut()
    {
        if (_context.SignalDot is IconElement icon)
        {
            icon.Foreground = SignalIdleDotBrush;
        }
        else if (_context.SignalDot is Border dot)
        {
            dot.Background = SignalIdleDotBrush;
        }
        else if (_context.SignalDot is Microsoft.UI.Xaml.Shapes.Shape shape)
        {
            shape.Fill = SignalIdleDotBrush;
        }

        var visual = ElementCompositionPreview.GetElementVisual(_context.LiveSignalInfoPanel);
        var compositor = visual.Compositor;
        using var easing = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.4f, 0f), new Vector2(1f, 1f));
        using var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.InsertKeyFrame(1f, 0f, easing);
        opacityAnim.Duration = TimeSpan.FromMilliseconds(130);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => _context.DispatcherQueue.TryEnqueue(() =>
        {
            if (!_visible)
            {
                _context.LiveSignalInfoPanel.Visibility = Visibility.Collapsed;
                visual.Opacity = 1f;
            }
        });
        visual.StartAnimation("Opacity", opacityAnim);
        batch.End();
    }
}

internal sealed class NoticesDrawerControllerContext
{
    public required DispatcherQueue DispatcherQueue { get; init; }
    public required Border NoticesDrawerPanel { get; init; }
    public required ToggleButton NoticesToggleButton { get; init; }
    public required TextBlock NoticesCountText { get; init; }
    public required IReadOnlyList<InfoBar> Notices { get; init; }
}

internal sealed class NoticesDrawerController : IDisposable
{
    private readonly NoticesDrawerControllerContext _context;
    private readonly List<(InfoBar InfoBar, long Token)> _registrations = new();
    private bool _isOpen;
    private int _activeCount;
    private bool _disposed;

    public NoticesDrawerController(NoticesDrawerControllerContext context)
    {
        _context = context;
        ElementCompositionPreview.SetIsTranslationEnabled(_context.NoticesDrawerPanel, true);
        foreach (var infoBar in _context.Notices)
        {
            var token = infoBar.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => RefreshCount());
            _registrations.Add((infoBar, token));
        }

        RefreshCount();
    }

    public bool IsOpen => _isOpen;

    internal static string FormatNoticeTooltip(int activeCount)
        => activeCount <= 0
            ? "Notices"
            : activeCount == 1
                ? "1 notice"
                : $"{activeCount} notices";

    public void Toggle()
    {
        if (_disposed)
        {
            return;
        }

        if (_isOpen)
        {
            Hide(immediate: false);
        }
        else
        {
            Show();
        }
    }

    public void Show()
    {
        if (_disposed)
        {
            return;
        }

        if (_activeCount == 0)
        {
            Hide(immediate: true);
            return;
        }

        _isOpen = true;
        _context.NoticesToggleButton.IsChecked = true;
        _context.NoticesDrawerPanel.IsHitTestVisible = true;
        _context.NoticesDrawerPanel.Visibility = Visibility.Visible;

        var visual = ElementCompositionPreview.GetElementVisual(_context.NoticesDrawerPanel);
        var compositor = visual.Compositor;
        using var easeOut = compositor.CreateCubicBezierEasingFunction(
            PreviewLayoutMotionController.EaseOutExpoP1, PreviewLayoutMotionController.EaseOutExpoP2);

        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, easeOut);
        fade.Duration = TimeSpan.FromMilliseconds(150);

        using var slide = compositor.CreateScalarKeyFrameAnimation();
        slide.InsertKeyFrame(0f, 6f);
        slide.InsertKeyFrame(1f, 0f, easeOut);
        slide.Duration = TimeSpan.FromMilliseconds(180);

        visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Translation.Y", slide);
    }

    public void Hide(bool immediate = false)
    {
        _isOpen = false;
        _context.NoticesToggleButton.IsChecked = false;
        _context.NoticesDrawerPanel.IsHitTestVisible = false;

        var visual = ElementCompositionPreview.GetElementVisual(_context.NoticesDrawerPanel);
        if (immediate || _disposed || _context.NoticesDrawerPanel.Visibility != Visibility.Visible)
        {
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation.Y");
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            _context.NoticesDrawerPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var compositor = visual.Compositor;
        using var easeIn = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.4f, 0f), new Vector2(1f, 1f));

        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 0f, easeIn);
        fade.Duration = TimeSpan.FromMilliseconds(110);

        using var slide = compositor.CreateScalarKeyFrameAnimation();
        slide.InsertKeyFrame(1f, 5f, easeIn);
        slide.Duration = TimeSpan.FromMilliseconds(110);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => _context.DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isOpen && !_disposed)
            {
                _context.NoticesDrawerPanel.Visibility = Visibility.Collapsed;
                visual.Opacity = 1f;
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
            }
        });
        visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Translation.Y", slide);
        batch.End();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var (infoBar, token) in _registrations)
        {
            infoBar.UnregisterPropertyChangedCallback(InfoBar.IsOpenProperty, token);
        }

        _registrations.Clear();
    }

    private void RefreshCount()
    {
        if (_disposed)
        {
            return;
        }

        var count = 0;
        foreach (var infoBar in _context.Notices)
        {
            if (infoBar.IsOpen)
            {
                count++;
            }
        }

        _activeCount = count;
        if (count == 0)
        {
            _context.NoticesToggleButton.Visibility = Visibility.Collapsed;
            Hide(immediate: true);
            return;
        }

        _context.NoticesCountText.Text = count.ToString(CultureInfo.InvariantCulture);
        _context.NoticesToggleButton.Visibility = Visibility.Visible;
        ToolTipService.SetToolTip(
            _context.NoticesToggleButton,
            FormatNoticeTooltip(count));
    }
}
