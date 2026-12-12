using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Sussudio.Models;
using Sussudio.Services.Preview;
using Sussudio.ViewModels;

namespace Sussudio.Controllers;

internal sealed class PreviewAudioFadeControllerContext
{
    public required PreviewAudioVolumeTransitionController VolumeController { get; init; }
}

// Ties the preview audio fades to the visual lifecycle: prime mutes at the
// start request, first-visual readiness releases the fade-in once, and the
// stop button fades out before teardown. The volume owner runs both ramps, so
// easing, timing, writer admission, user supersession and the audio-ramp trace
// match every other preview-audio transition. A XAML storyboard cannot drive
// this: WinUI resolves Storyboard.TargetProperty through XAML type metadata,
// which a code-only DependencyObject does not have.
internal sealed class PreviewAudioFadeController
{
    private const string PreviewStartReason = "preview_start";
    private const string PreviewStopReason = "preview_stop";

    private readonly PreviewAudioFadeControllerContext _context;
    private PreviewAudioVolumeOperation _primedOperation;
    private bool _fadeInArmed;

    public PreviewAudioFadeController(PreviewAudioFadeControllerContext context)
    {
        _context = context;
    }

    public void PrimeFadeIn()
    {
        // A new operation supersedes any running fade through its writer lease.
        _primedOperation = _context.VolumeController.PrimeForAudioTransition(PreviewStartReason);
        // Even a zero target can be changed by the user before first-frame readiness.
        _fadeInArmed = _primedOperation.Generation != 0;
        Sussudio.Logger.Log($"PREVIEW_AUDIO_FADE_PRIMED targetPct={_context.VolumeController.RequestedVolume * 100:0}");
    }

    public void StartFadeIn()
    {
        if (!_fadeInArmed) return;
        _fadeInArmed = false;
        _ = RunFadeInAsync(_primedOperation);
    }

    // Never faults: the stop button awaits this before backend teardown.
    public async Task StartFadeOutAsync()
    {
        _fadeInArmed = false;
        var operation = _context.VolumeController.BeginTransition(PreviewStopReason);
        try
        {
            await _context.VolumeController.RampDownForAudioTransitionAsync(operation, PreviewStopReason);
        }
        catch (Exception ex)
        {
            Sussudio.Logger.LogException(ex);
        }
    }

    private async Task RunFadeInAsync(PreviewAudioVolumeOperation operation)
    {
        try
        {
            await _context.VolumeController.RampUpForAudioTransitionAsync(operation, PreviewStartReason);
        }
        catch (Exception ex)
        {
            Sussudio.Logger.LogException(ex);
            try
            {
                // A failed fade must not leave preview audio held at the primed mute.
                _context.VolumeController.RestoreAfterUnavailableAudio(operation, "preview_start_fade_failed");
            }
            catch (Exception restoreEx)
            {
                Sussudio.Logger.LogException(restoreEx);
            }
        }
    }
}

internal sealed class PreviewLifecycleEventControllerContext
{
    public required MainViewModel ViewModel { get; init; }
    public required Func<bool> ShouldBeginPreviewStartupAttempt { get; init; }
    public required Action BeginPreviewStartupAttempt { get; init; }
    public required Action<long> AdmitPreviewStartRequest { get; init; }
    public required Func<PreviewStartFailure, bool, bool> ResolvePreviewStartFailure { get; init; }
    public required Action PrimePreviewAudioFadeIn { get; init; }
    public required Func<bool> IsPreviewReinitAnimating { get; init; }
    public required Action PreparePreviewStartupPresentation { get; init; }
    public required Action StopPreviewStartupWatchdog { get; init; }
    public required Action StartPreviewStartupWatchdog { get; init; }
    public required Action StopPreviewStartupOverlay { get; init; }
    public required Action<PreviewStartupState, string?> SetPreviewStartupState { get; init; }
    public required Func<string> GetPreviewStartupAttemptLabel { get; init; }
    public required Func<Task> StartPreviewRendererAsync { get; init; }
    public required Func<bool> IsPreviewFirstVisualConfirmed { get; init; }
    public required Action RevealPreviewUnavailablePlaceholder { get; init; }
    public required Action<string> SchedulePreviewStartupFailureStop { get; init; }
    public required Action ShowStopPreviewButtonPresentation { get; init; }
    public required Action ShowStartPreviewButtonPresentation { get; init; }
    public required Action ApplyHdrToggleEnabledState { get; init; }
    public required Func<Task> StopPreviewRendererAsync { get; init; }
    public required Action<bool> ResetPreviewStartupTracking { get; init; }
    public required Action HandlePreviewReinitializingChanged { get; init; }
}

internal sealed class PreviewLifecycleEventController
{
    private readonly PreviewLifecycleEventControllerContext _context;
    private bool _stopRequestedByUser;

    public PreviewLifecycleEventController(PreviewLifecycleEventControllerContext context)
    {
        _context = context;
    }

    public bool StopRequestedByUser => _stopRequestedByUser;

    public void SetStopRequestedByUser(bool value)
        => _stopRequestedByUser = value;

    public async Task<bool> TryHandlePropertyChangedAsync(string propertyName)
    {
        switch (propertyName)
        {
            case nameof(MainViewModel.IsPreviewing):
                await HandlePreviewingChangedAsync();
                return true;

            case nameof(MainViewModel.IsPreviewReinitializing):
                _context.HandlePreviewReinitializingChanged();
                return true;

            default:
                return false;
        }
    }

    public void HandlePreviewStartRequested(long requestId)
    {
        _stopRequestedByUser = false;
        _context.AdmitPreviewStartRequest(requestId);

        _context.PrimePreviewAudioFadeIn();
        if (!_context.ViewModel.IsPreviewReinitializing && !_context.IsPreviewReinitAnimating())
        {
            _context.PreparePreviewStartupPresentation();
        }
    }

    // A start that ended before its capture session ran never reaches HandlePreviewStartedAsync,
    // so its outcome resolves the attempt here. While a reinitialize runs or animates, the reinit
    // completion presentation owns the placeholder.
    public void HandlePreviewStartFailed(PreviewStartFailure failure)
    {
        var reinitOwnsPresentation = _context.ViewModel.IsPreviewReinitializing || _context.IsPreviewReinitAnimating();
        if (_context.ResolvePreviewStartFailure(failure, reinitOwnsPresentation) && !reinitOwnsPresentation)
        {
            _context.RevealPreviewUnavailablePlaceholder();
        }
    }

    public void HandlePreviewStopRequested()
    {
        _stopRequestedByUser = _stopRequestedByUser || !_context.ViewModel.IsPreviewReinitializing;
        _context.StopPreviewStartupWatchdog();
        _context.StopPreviewStartupOverlay();
    }

    private async Task HandlePreviewingChangedAsync()
    {
        if (_context.ViewModel.IsPreviewing)
        {
            await HandlePreviewStartedAsync();
            return;
        }

        await HandlePreviewStoppedAsync();
    }

    private async Task HandlePreviewStartedAsync()
    {
        _stopRequestedByUser = false;
        if (_context.ShouldBeginPreviewStartupAttempt())
        {
            _context.BeginPreviewStartupAttempt();
        }

        _context.SetPreviewStartupState(PreviewStartupState.StartingSession, null);
        Logger.Log($"PREVIEW_SESSION_STARTED attempt={_context.GetPreviewStartupAttemptLabel()}");
        if (!_context.ViewModel.IsPreviewReinitializing && !_context.IsPreviewReinitAnimating())
        {
            _context.PreparePreviewStartupPresentation();
        }

        _context.SetPreviewStartupState(PreviewStartupState.RendererAttaching, null);
        try
        {
            await _context.StartPreviewRendererAsync();
        }
        catch (Exception ex)
        {
            var attachFailureReason = $"renderer-attach-failed:{ex.Message}";
            _context.SetPreviewStartupState(PreviewStartupState.Failed, attachFailureReason);
            _context.StopPreviewStartupWatchdog();
            _context.RevealPreviewUnavailablePlaceholder();
            Logger.Log(
                $"PREVIEW_RENDERER_ATTACH_FAILED attempt={_context.GetPreviewStartupAttemptLabel()} " +
                $"reason={attachFailureReason}");
            _context.SchedulePreviewStartupFailureStop(attachFailureReason);
            throw;
        }

        if (!_context.IsPreviewFirstVisualConfirmed())
        {
            _context.SetPreviewStartupState(PreviewStartupState.WaitingForFirstVisual, null);
            _context.StartPreviewStartupWatchdog();
        }

        _context.ShowStopPreviewButtonPresentation();
        _context.ApplyHdrToggleEnabledState();
    }

    private async Task HandlePreviewStoppedAsync()
    {
        _context.StopPreviewStartupWatchdog();
        _context.StopPreviewStartupOverlay();
        // During reinit, the renderer is kept alive (render thread stopped
        // by ViewModel_PreviewRendererStopRequested, instance preserved).
        // StartPreviewRendererAsync will reuse it via Start().
        if (!_context.ViewModel.IsPreviewReinitializing)
        {
            await _context.StopPreviewRendererAsync();
        }

        if (!_context.ViewModel.IsPreviewReinitializing && !_context.IsPreviewReinitAnimating())
        {
            _context.RevealPreviewUnavailablePlaceholder();
        }

        if (_context.ViewModel.IsPreviewReinitializing)
        {
            _context.ShowStopPreviewButtonPresentation();
        }
        else
        {
            _context.ShowStartPreviewButtonPresentation();
        }

        _context.ApplyHdrToggleEnabledState();
        _context.ResetPreviewStartupTracking(
            _context.ViewModel.IsPreviewReinitializing || _context.IsPreviewReinitAnimating());
    }
}

internal sealed class PreviewButtonActionControllerContext
{
    public required MainViewModel ViewModel { get; init; }
    public required Action<bool> SetPreviewStopRequestedByUser { get; init; }
    public required Func<string?> GetPreviewStartupAttemptId { get; init; }
    public required Action StopPreviewFadeInTimer { get; init; }
    public required Func<Task> StartPreviewAudioFadeOutAsync { get; init; }
    public required Func<Task> AnimatePreviewOutAsync { get; init; }
    public required Action<string> ClearPreviewReinitAnimation { get; init; }
    public required Action ResetPreviewContentTransform { get; init; }
    public required Action RevealPreviewUnavailablePlaceholder { get; init; }
}

internal sealed class PreviewButtonActionController
{
    private readonly PreviewButtonActionControllerContext _context;

    public PreviewButtonActionController(PreviewButtonActionControllerContext context)
    {
        _context = context;
    }

    public async Task TogglePreviewAsync(string operationName)
    {
        var viewModel = _context.ViewModel;
        if (viewModel.IsPreviewReinitializing && !viewModel.IsPreviewing)
        {
            _context.SetPreviewStopRequestedByUser(true);
            viewModel.CancelPendingPreviewRestart();
            Logger.Log($"PREVIEW_REINIT_CANCEL_REQUESTED attempt={_context.GetPreviewStartupAttemptId() ?? "none"}", operationName);
            return;
        }

        if (viewModel.IsPreviewing)
        {
            _context.SetPreviewStopRequestedByUser(true);
            _context.StopPreviewFadeInTimer();
            var audioFadeOutTask = _context.StartPreviewAudioFadeOutAsync();
            var previewFadeOutTask = _context.AnimatePreviewOutAsync();
            await Task.WhenAll(audioFadeOutTask, previewFadeOutTask);
            try
            {
                await viewModel.StopPreviewAsync(userInitiated: true);
            }
            finally
            {
                _context.ClearPreviewReinitAnimation(operationName);
                _context.ResetPreviewContentTransform();
            }

            return;
        }

        _context.SetPreviewStopRequestedByUser(false);
        try
        {
            await viewModel.StartPreviewAsync(userInitiated: true);
        }
        finally
        {
            if (!viewModel.IsPreviewing)
            {
                _context.RevealPreviewUnavailablePlaceholder();
            }
        }
    }
}

internal sealed class PreviewButtonPresentationControllerContext
{
    public required Button PreviewButton { get; init; }
    public required FontIcon PreviewButtonIcon { get; init; }
}

internal sealed class PreviewButtonPresentationController
{
    private const string StopPreviewGlyph = "\uE71A";
    private const string StartPreviewGlyph = "\uE768";

    private readonly PreviewButtonPresentationControllerContext _context;

    public PreviewButtonPresentationController(PreviewButtonPresentationControllerContext context)
    {
        _context = context;
    }

    public void ShowStopPreview()
    {
        _context.PreviewButtonIcon.Glyph = StopPreviewGlyph;
        ToolTipService.SetToolTip(_context.PreviewButton, "Stop preview (Ctrl+P)");
    }

    public void ShowStartPreview()
    {
        _context.PreviewButtonIcon.Glyph = StartPreviewGlyph;
        ToolTipService.SetToolTip(_context.PreviewButton, "Start preview (Ctrl+P)");
    }
}

internal sealed class PreviewFadeInControllerContext
{
    public required Func<D3D11PreviewRenderer?> GetRenderer { get; init; }
    public required Func<Task> AnimatePreviewInAsync { get; init; }
    public required Action StartPreviewAudioFadeIn { get; init; }
}

internal sealed class PreviewFadeInController
{
    private readonly PreviewFadeInControllerContext _context;

    public PreviewFadeInController(PreviewFadeInControllerContext context)
    {
        _context = context;
    }

    public void Schedule()
    {
        // ConfirmFirstVisual fires after SwapChain.Present succeeds on the first live frame,
        // so reveal the surface and start audio fade-in immediately rather than polling for
        // extra frames before showing the already-presented frame.
        var framesRendered = _context.GetRenderer()?.FramesRendered ?? 0;
        Logger.Log($"PREVIEW_FADE_IN_READY framesRendered={framesRendered} immediate=true");
        _ = _context.AnimatePreviewInAsync();
        _context.StartPreviewAudioFadeIn();
    }

    public void Stop()
    {
    }
}

internal sealed class PreviewTransitionAnimationControllerContext
{
    public required UIElement PreviewBorder { get; init; }
    public required ScaleTransform PreviewBorderScale { get; init; }
    public required UIElement PreviewContentGrid { get; init; }
    public required ScaleTransform PreviewContentScale { get; init; }
    public required UIElement NoDevicePlaceholder { get; init; }
    public required Func<bool> IsSplashActive { get; init; }
    public required Action StopPreviewFadeInTimer { get; init; }
    public required Action StartPreviewStartupOverlay { get; init; }
    public required Action StopPreviewStartupOverlay { get; init; }
    public required Action<int> FadeOutVideoFrameShadow { get; init; }
    public required Action<int, int> FadeInVideoFrameShadow { get; init; }
}

internal sealed class PreviewTransitionAnimationController
{
    // The latest opacity fade begun on each element (UI thread only). A start that fails within
    // the 200 ms placeholder fade-out reveals the placeholder again before that fade-out completes.
    private static readonly ConditionalWeakTable<UIElement, StrongBox<long>> LatestFadeRevisions = new();
    private static long _globalFadeRevision;

    private readonly PreviewTransitionAnimationControllerContext _context;

    public PreviewTransitionAnimationController(PreviewTransitionAnimationControllerContext context)
    {
        _context = context;
    }

    public void ResetPreviewContentTransform()
    {
        _context.PreviewContentGrid.Opacity = 1.0;
        _context.PreviewContentScale.ScaleX = 1.0;
        _context.PreviewContentScale.ScaleY = 1.0;
        var visual = ElementCompositionPreview.GetElementVisual(_context.PreviewContentGrid);
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Scale");
        visual.Opacity = 1f;
        visual.Scale = Vector3.One;
    }

    public Task AnimatePreviewOutAsync()
    {
        _context.FadeOutVideoFrameShadow(150);
        return AnimatePreviewTransitionAsync(0.0f, 0.975f, 180, easeIn: true);
    }

    public Task AnimatePreviewInAsync()
    {
        if (_context.IsSplashActive())
        {
            // During initial launch, SplashOverlay itself owns the reveal crossfade.
            // Keep the live video at full opacity underneath so the splash dissolves directly
            // onto live frames without a second staggered fade-in.
            _context.PreviewBorder.Opacity = 1.0;
            _context.PreviewBorderScale.ScaleX = 1.0;
            _context.PreviewBorderScale.ScaleY = 1.0;
            var borderVisual = ElementCompositionPreview.GetElementVisual(_context.PreviewBorder);
            borderVisual.StopAnimation("Opacity");
            borderVisual.StopAnimation("Scale");
            borderVisual.Opacity = 1f;
            borderVisual.Scale = Vector3.One;
            ResetPreviewContentTransform();
            _context.FadeInVideoFrameShadow(0, 150);
            return Task.CompletedTask;
        }

        _context.FadeInVideoFrameShadow(0, 200);
        return Task.WhenAll(
            AnimatePreviewShellInAsync(160),
            AnimatePreviewTransitionAsync(1.0f, 1.0f, 180, easeIn: false));
    }

    public Task AnimatePreviewShellInAsync(int durationMs)
    {
        var visual = ElementCompositionPreview.GetElementVisual(_context.PreviewBorder);
        if (visual.Opacity >= 0.999f &&
            Math.Abs(visual.Scale.X - 1.0f) < 0.001f &&
            Math.Abs(visual.Scale.Y - 1.0f) < 0.001f)
        {
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var compositor = visual.Compositor;
        BindCenteredPoint(visual);
        using var easing = compositor.CreateCubicBezierEasingFunction(
            PreviewLayoutMotionController.EaseOutExpoP1, PreviewLayoutMotionController.EaseOutExpoP2);
        var duration = TimeSpan.FromMilliseconds(durationMs);

        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, 1f, easing);
        fade.Duration = duration;

        using var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(1f, Vector3.One, easing);
        scale.Duration = duration;

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => tcs.TrySetResult(true);
        visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Scale", scale);
        batch.End();
        return tcs.Task;
    }

    public void PrepareStartupPresentation()
    {
        _context.StopPreviewFadeInTimer();
        if (_context.IsSplashActive())
        {
            // SplashOverlay covers the window during initial launch; collapse the placeholder
            // synchronously and keep the preview surface ready for immediate first-frame reveal.
            _context.NoDevicePlaceholder.Visibility = Visibility.Collapsed;
            _context.NoDevicePlaceholder.Opacity = 1.0;
            ResetPreviewContentTransform();
            return;
        }

        FadeOutElement(_context.NoDevicePlaceholder);
        _context.StartPreviewStartupOverlay();
        _context.PreviewContentGrid.Opacity = 1.0;
        _context.PreviewContentScale.ScaleX = 1.0;
        _context.PreviewContentScale.ScaleY = 1.0;
        var visual = ElementCompositionPreview.GetElementVisual(_context.PreviewContentGrid);
        BindCenteredPoint(visual);
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Scale");
        visual.Opacity = 0f;
        visual.Scale = new Vector3(0.975f, 0.975f, 1f);
    }

    public void RevealUnavailablePlaceholder()
    {
        _context.StopPreviewStartupOverlay();
        _context.StopPreviewFadeInTimer();
        ResetPreviewContentTransform();
        if (_context.IsSplashActive())
        {
            _context.PreviewBorder.Opacity = 1.0;
            _context.PreviewBorderScale.ScaleX = 1.0;
            _context.PreviewBorderScale.ScaleY = 1.0;
            var borderVisual = ElementCompositionPreview.GetElementVisual(_context.PreviewBorder);
            borderVisual.StopAnimation("Opacity");
            borderVisual.StopAnimation("Scale");
            borderVisual.Opacity = 1f;
            borderVisual.Scale = Vector3.One;
            _context.NoDevicePlaceholder.Opacity = 1.0;
            _context.NoDevicePlaceholder.Visibility = Visibility.Visible;
            return;
        }

        _ = AnimatePreviewShellInAsync(180);
        FadeInElement(_context.NoDevicePlaceholder);
    }

    public static void FadeOutElement(UIElement element)
    {
        var revision = ++_globalFadeRevision;
        LatestFadeRevisions.AddOrUpdate(element, new StrongBox<long>(revision));
        element.IsHitTestVisible = false;

        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var duration = TimeSpan.FromMilliseconds(180);
        using var easing = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.4f, 0f), new Vector2(0.2f, 1f));
        using var anim = compositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(1f, 0f, easing);
        anim.Duration = duration;

        DispatcherQueueTimer? failsafe = null;

        void CompleteFadeOut()
        {
            failsafe?.Stop();
            failsafe = null;

            if (!LatestFadeRevisions.TryGetValue(element, out var latest) || latest.Value != revision)
            {
                return;
            }

            element.Visibility = Visibility.Collapsed;
            visual.Opacity = 1f;
            element.Opacity = 1.0;
        }

        failsafe = element.DispatcherQueue.CreateTimer();
        failsafe.Interval = duration + TimeSpan.FromMilliseconds(140);
        failsafe.IsRepeating = false;
        failsafe.Tick += (_, _) => CompleteFadeOut();
        failsafe.Start();

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => element.DispatcherQueue.TryEnqueue(CompleteFadeOut);
        visual.StartAnimation("Opacity", anim);
        batch.End();
    }

    public static void FadeInElement(UIElement element)
    {
        var revision = ++_globalFadeRevision;
        LatestFadeRevisions.AddOrUpdate(element, new StrongBox<long>(revision));

        element.Opacity = 1.0;
        element.IsHitTestVisible = true;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        visual.Opacity = 0f;
        element.Visibility = Visibility.Visible;

        var compositor = visual.Compositor;
        using var easing = compositor.CreateCubicBezierEasingFunction(
            PreviewLayoutMotionController.EaseOutExpoP1, PreviewLayoutMotionController.EaseOutExpoP2);
        using var anim = compositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(0f, 0f);
        anim.InsertKeyFrame(1f, 1f, easing);
        anim.Duration = TimeSpan.FromMilliseconds(220);
        visual.StartAnimation("Opacity", anim);
    }

    private Task AnimatePreviewTransitionAsync(float opacityTarget, float scaleTarget, int durationMs, bool easeIn)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var visual = ElementCompositionPreview.GetElementVisual(_context.PreviewContentGrid);
        var compositor = visual.Compositor;
        BindCenteredPoint(visual);
        var duration = TimeSpan.FromMilliseconds(durationMs);
        using var easing = easeIn
            ? compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(0.2f, 1f))
            : compositor.CreateCubicBezierEasingFunction(PreviewLayoutMotionController.EaseOutExpoP1, PreviewLayoutMotionController.EaseOutExpoP2);

        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1f, opacityTarget, easing);
        fade.Duration = duration;

        using var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(1f, new Vector3(scaleTarget, scaleTarget, 1f), easing);
        scale.Duration = duration;

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => tcs.TrySetResult(true);
        visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Scale", scale);
        batch.End();
        return tcs.Task;
    }

    private static void BindCenteredPoint(Visual visual)
    {
        var expr = visual.Compositor.CreateExpressionAnimation(
            "Vector3(this.Target.Size.X * 0.5f, this.Target.Size.Y * 0.5f, 0.0f)");
        visual.StartAnimation("CenterPoint", expr);
    }
}

internal sealed class PreviewStartupOverlayControllerContext
{
    public required Panel PreviewLoadingOverlay { get; init; }
}

internal sealed class PreviewStartupOverlayController
{
    private readonly PreviewStartupOverlayControllerContext _context;

    public PreviewStartupOverlayController(PreviewStartupOverlayControllerContext context)
    {
        _context = context;
    }

    public void Start()
    {
        var ring = (ProgressRing)_context.PreviewLoadingOverlay.Children[0];
        ring.IsActive = true;
        PreviewTransitionAnimationController.FadeInElement(_context.PreviewLoadingOverlay);
    }

    public void Stop(bool isPreviewReinitAnimating)
    {
        if (_context.PreviewLoadingOverlay.Visibility == Visibility.Collapsed)
        {
            return;
        }

        var ring = (ProgressRing)_context.PreviewLoadingOverlay.Children[0];
        ring.IsActive = false;
        if (isPreviewReinitAnimating)
        {
            _context.PreviewLoadingOverlay.Visibility = Visibility.Collapsed;
            _context.PreviewLoadingOverlay.Opacity = 1.0;
            return;
        }

        PreviewTransitionAnimationController.FadeOutElement(_context.PreviewLoadingOverlay);
    }
}

internal enum PreviewReinitCompletionPresentation
{
    None,
    RevealUnavailablePlaceholder,
    ResetConfirmedVisual,
    ShowStartPreviewButton
}

internal sealed class PreviewReinitCompletionPresentationContext
{
    public required bool IsPreviewReinitializing { get; init; }

    public required bool IsPreviewing { get; init; }

    public required bool IsFirstVisualConfirmed { get; init; }

    public required string AttemptLabel { get; init; }

    public required string CallerName { get; init; }

    public required Action UpdateDeviceApplyButtonState { get; init; }

    public required Action RevealUnavailablePlaceholder { get; init; }

    public required Action StopPreviewStartupOverlay { get; init; }

    public required Action ResetPreviewContentTransform { get; init; }

    public required Action ShowStartPreviewButtonPresentation { get; init; }
}

internal sealed class PreviewReinitTransitionController
{
    public bool IsAnimating { get; private set; }

    public void BeginAnimateOut(string reason, string callerName)
    {
        IsAnimating = true;
        Logger.Log($"D3D11_RENDERER_REINIT_FLAG flag=true caller={callerName}");
        Logger.Log($"PREVIEW_REINIT_ANIMATE_OUT reason={reason}");
    }

    public PreviewReinitCompletionPresentation GetCompletionPresentation(
        bool isPreviewReinitializing,
        bool isPreviewing,
        bool isFirstVisualConfirmed)
    {
        if (!isPreviewReinitializing && IsAnimating)
        {
            if (!isPreviewing)
            {
                return PreviewReinitCompletionPresentation.RevealUnavailablePlaceholder;
            }

            if (isFirstVisualConfirmed)
            {
                return PreviewReinitCompletionPresentation.ResetConfirmedVisual;
            }
        }
        else if (!isPreviewReinitializing && !isPreviewing)
        {
            return PreviewReinitCompletionPresentation.ShowStartPreviewButton;
        }

        return PreviewReinitCompletionPresentation.None;
    }

    public void HandleReinitializingChanged(PreviewReinitCompletionPresentationContext context)
    {
        context.UpdateDeviceApplyButtonState();
        switch (GetCompletionPresentation(
            context.IsPreviewReinitializing,
            context.IsPreviewing,
            context.IsFirstVisualConfirmed))
        {
            case PreviewReinitCompletionPresentation.RevealUnavailablePlaceholder:
                Clear(context.CallerName, logWhenInactive: false);
                context.RevealUnavailablePlaceholder();
                break;

            case PreviewReinitCompletionPresentation.ResetConfirmedVisual:
                ResetConfirmedVisualTransition(
                    context.AttemptLabel,
                    "reinit-stop-failed",
                    context.CallerName);
                context.StopPreviewStartupOverlay();
                context.ResetPreviewContentTransform();
                break;

            case PreviewReinitCompletionPresentation.ShowStartPreviewButton:
                context.ShowStartPreviewButtonPresentation();
                break;
        }
    }

    public void CompleteFirstVisualTransition(string attemptLabel, string callerName)
    {
        if (!IsAnimating)
        {
            return;
        }

        Logger.Log($"PREVIEW_REINIT_ANIMATE_IN attempt={attemptLabel}");
        Clear(callerName, logWhenInactive: false);
    }

    public void ResetConfirmedVisualTransition(string attemptLabel, string reason, string callerName)
    {
        Logger.Log($"PREVIEW_REINIT_ANIMATE_RESET attempt={attemptLabel} reason={reason}");
        Clear(callerName, logWhenInactive: false);
    }

    public void ClearForStartupReset(bool preserveReinitAnimation, string callerName)
    {
        if (preserveReinitAnimation)
        {
            return;
        }

        Clear(callerName);
    }

    public void Clear(string callerName, bool logWhenInactive = true, string? operationName = null)
    {
        if (!IsAnimating && !logWhenInactive)
        {
            return;
        }

        IsAnimating = false;
        var message = $"D3D11_RENDERER_REINIT_FLAG flag=false caller={callerName}";
        if (operationName is null)
        {
            Logger.Log(message);
        }
        else
        {
            Logger.Log(message, operationName);
        }
    }
}

internal sealed class PreviewSurfacePresentationControllerContext
{
    public required Func<SwapChainPanel> GetPreviewSwapChainPanel { get; init; }
    public required FrameworkElement PreviewContentGrid { get; init; }
    public required FrameworkElement RecordingGlowBorder { get; init; }
    public Action<double, double, double>? OnPreviewPanelTargetSizeUpdated { get; init; }
}

internal sealed class PreviewSurfacePresentationController
{
    private readonly PreviewSurfacePresentationControllerContext _context;
    private readonly PreviewSurfaceShadowController _shadowController;

    public PreviewSurfacePresentationController(
        PreviewSurfacePresentationControllerContext context,
        PreviewSurfaceShadowController shadowController)
    {
        _context = context;
        _shadowController = shadowController;
    }

    public void UpdateVideoContentOverlays(int? sourceWidth, int? sourceHeight)
    {
        var srcW = (double)(sourceWidth ?? 0);
        var srcH = (double)(sourceHeight ?? 0);
        // Use the container size, not the SwapChainPanel, because the panel is
        // explicitly sized to the fitted video rect.
        var dstW = _context.PreviewContentGrid.ActualWidth;
        var dstH = _context.PreviewContentGrid.ActualHeight;

        if (dstW <= 0 || dstH <= 0)
        {
            _context.RecordingGlowBorder.Margin = new Thickness(0);
            _shadowController.ClearVideoFrameBounds();

            return;
        }

        double fitW, fitH;
        if (srcW <= 0 || srcH <= 0)
        {
            // Source dimensions unknown - fill the container (same as old Stretch behavior).
            fitW = dstW;
            fitH = dstH;
        }
        else
        {
            var srcAspect = srcW / srcH;
            var dstAspect = dstW / dstH;

            if (srcAspect > dstAspect)
            {
                fitW = dstW;
                fitH = dstW / srcAspect;
            }
            else
            {
                fitH = dstH;
                fitW = dstH * srcAspect;
            }
        }

        // Resize SwapChainPanel to exactly the video content area (no letterbox).
        var previewSwapChainPanel = _context.GetPreviewSwapChainPanel();
        previewSwapChainPanel.Width = fitW;
        previewSwapChainPanel.Height = fitH;

        var scale = previewSwapChainPanel.XamlRoot?.RasterizationScale
                    ?? _context.PreviewContentGrid.XamlRoot?.RasterizationScale
                    ?? 1.0;
        if (scale > 0 && double.IsFinite(scale))
        {
            _context.OnPreviewPanelTargetSizeUpdated?.Invoke(fitW, fitH, scale);
        }

        var marginH = (dstW - fitW) / 2;
        var marginV = (dstH - fitH) / 2;
        var videoMargin = new Thickness(marginH, marginV, marginH, marginV);
        _context.RecordingGlowBorder.Margin = videoMargin;

        _shadowController.UpdateVideoFrameBounds(marginH, marginV, fitW, fitH);
    }

    public void SetGpuPreviewVisibility(Visibility visibility)
    {
        // Letterbox areas stay transparent so the Composition DropShadow is
        // visible around the video.
        _context.GetPreviewSwapChainPanel().Visibility = visibility;
    }
}

internal sealed class PreviewSurfaceShadowControllerContext
{
    public required UIElement VideoShadowHost { get; init; }
    public required UIElement ControlBarShadowHost { get; init; }
    public required FrameworkElement ControlBarBorder { get; init; }
    public FrameworkElement? PreviewShadowHost { get; init; }
}

internal sealed class PreviewSurfaceShadowController
{
    internal const float VideoCornerRadius = 6f;

    private readonly PreviewSurfaceShadowControllerContext _context;
    private CompositionRoundedRectangleGeometry? _videoClipGeometry;
    private CompositionGeometricClip? _videoClip;
    private bool _fullScreenClipDisabled;
    private bool _cornerRadiusAnimated;
    private double _lastMarginH;
    private double _lastMarginV;
    private double _lastFitW;
    private double _lastFitH;

    public PreviewSurfaceShadowController(PreviewSurfaceShadowControllerContext context)
    {
        _context = context;
    }

    public void SetFullScreenClipDisabled(bool disabled)
    {
        _fullScreenClipDisabled = disabled;
        _cornerRadiusAnimated = false;
        if (!disabled && _videoClipGeometry != null)
        {
            _videoClipGeometry.StopAnimation("CornerRadius");
            _videoClipGeometry.CornerRadius = new Vector2(VideoCornerRadius, VideoCornerRadius);
        }

        ApplyVideoClip();
    }

    public void AnimateVideoCornerRadius(
        float fromRadius,
        float toRadius,
        TimeSpan duration,
        Vector2 easingP1,
        Vector2 easingP2)
    {
        if (_context.PreviewShadowHost == null || _lastFitW <= 0 || _lastFitH <= 0)
        {
            return;
        }

        _fullScreenClipDisabled = false;
        _cornerRadiusAnimated = true;
        EnsureVideoClip();
        if (_videoClipGeometry == null || _videoClip == null)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(_context.PreviewShadowHost);
        _videoClipGeometry.Offset = new Vector2((float)_lastMarginH, (float)_lastMarginV);
        _videoClipGeometry.Size = new Vector2((float)_lastFitW, (float)_lastFitH);
        _videoClipGeometry.StopAnimation("CornerRadius");
        _videoClipGeometry.CornerRadius = new Vector2(fromRadius, fromRadius);
        visual.Clip = _videoClip;

        var compositor = _videoClipGeometry.Compositor;
        using var easing = compositor.CreateCubicBezierEasingFunction(easingP1, easingP2);
        using var anim = compositor.CreateVector2KeyFrameAnimation();
        anim.InsertKeyFrame(0f, new Vector2(fromRadius, fromRadius));
        anim.InsertKeyFrame(1f, new Vector2(toRadius, toRadius), easing);
        anim.Duration = duration;
        anim.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        _videoClipGeometry.StartAnimation("CornerRadius", anim);
    }

    public void UpdateVideoFrameBounds(double marginH, double marginV, double fitW, double fitH)
    {
        _lastMarginH = marginH;
        _lastMarginV = marginV;
        _lastFitW = fitW;
        _lastFitH = fitH;
        ApplyVideoClip();
    }

    public void ClearVideoFrameBounds()
    {
        _lastFitW = 0;
        _lastFitH = 0;
        if (_context.PreviewShadowHost != null)
        {
            var visual = ElementCompositionPreview.GetElementVisual(_context.PreviewShadowHost);
            visual.Clip = null;
        }
    }

    public void SetupVideoFrameShadow()
    {
        // On the matte #0C0D0F canvas, a crisp 6px Composition rounded clip on the fitted
        // video rect frames the hardware SwapChainPanel cleanly without invisible black shadows.
        EnsureVideoClip();
        ApplyVideoClip();
    }

    public void SetupControlBarShadow()
    {
        // Control deck is docked flush to the window bottom with a 1px hairline; no drop shadow.
    }

    public void ClearVideoFrameShadow()
    {
        ClearVideoFrameBounds();
        _videoClip?.Dispose();
        _videoClip = null;
        _videoClipGeometry?.Dispose();
        _videoClipGeometry = null;
        ElementCompositionPreview.SetElementChildVisual(_context.VideoShadowHost, null);
    }

    public void FadeInVideoFrameShadow(int delayMs, int durationMs)
    {
        _ = delayMs;
        _ = durationMs;
    }

    public void FadeOutVideoFrameShadow(int durationMs)
    {
        _ = durationMs;
    }

    public void FadeInControlBarShadow(int delayMs, int durationMs)
    {
        _ = delayMs;
        _ = durationMs;
    }

    private void EnsureVideoClip()
    {
        if (_videoClip != null || _context.PreviewShadowHost == null)
        {
            return;
        }

        var compositor = ElementCompositionPreview.GetElementVisual(_context.PreviewShadowHost).Compositor;
        _videoClipGeometry = compositor.CreateRoundedRectangleGeometry();
        _videoClipGeometry.CornerRadius = new Vector2(VideoCornerRadius, VideoCornerRadius);
        _videoClip = compositor.CreateGeometricClip(_videoClipGeometry);
    }

    private void ApplyVideoClip()
    {
        if (_context.PreviewShadowHost == null)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(_context.PreviewShadowHost);
        if (_fullScreenClipDisabled || _lastFitW <= 0 || _lastFitH <= 0)
        {
            visual.Clip = null;
            return;
        }

        EnsureVideoClip();
        if (_videoClipGeometry == null || _videoClip == null)
        {
            return;
        }

        _videoClipGeometry.Offset = new Vector2((float)_lastMarginH, (float)_lastMarginV);
        _videoClipGeometry.Size = new Vector2((float)_lastFitW, (float)_lastFitH);
        if (!_cornerRadiusAnimated)
        {
            _videoClipGeometry.CornerRadius = new Vector2(VideoCornerRadius, VideoCornerRadius);
        }

        visual.Clip = _videoClip;
    }
}
