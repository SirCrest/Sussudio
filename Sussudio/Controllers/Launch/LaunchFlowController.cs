using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Sussudio.Controllers;

internal sealed class LaunchStartupControllerContext
{
    public required FrameworkElement MainContent { get; init; }
    public required RoutedEventHandler LoadedHandler { get; init; }
    public required Action ScheduleNativeShellRevealAfterFirstFrame { get; init; }
    public required Func<Func<Task>, string, Task> RunUiEventHandlerAsync { get; init; }
    public required Func<Task> InitializeViewModelAsync { get; init; }
    public required Action PrimePreviewAudioFadeIn { get; init; }
    public required Func<Task> RefreshDevicesAsync { get; init; }
    public required Func<bool> IsPreviewing { get; init; }
    public required Func<bool> IsPreviewFirstVisualConfirmed { get; init; }
    public required Action RevealPreviewUnavailablePlaceholder { get; init; }
    public required Action StartAutomationHost { get; init; }
    public required Action PlaySplashAndEntrance { get; init; }
    public required Action<string> Log { get; init; }
}

internal sealed class LaunchStartupController
{
    private readonly LaunchStartupControllerContext _context;

    public LaunchStartupController(LaunchStartupControllerContext context)
    {
        _context = context;
    }

    public void HandleLoaded(string operationName)
    {
        _context.MainContent.Loaded -= _context.LoadedHandler;
        _context.ScheduleNativeShellRevealAfterFirstFrame();

        _ = _context.RunUiEventHandlerAsync(async () =>
        {
            _context.Log("=== MainWindow_Loaded - Starting device enumeration ===");
            await _context.InitializeViewModelAsync();
            // LoadSettings just pushed saved volume to CaptureService; re-prime it
            // so WASAPI playback starts silent and fades in only after live frames render.
            _context.PrimePreviewAudioFadeIn();
            await _context.RefreshDevicesAsync();
            if (!_context.IsPreviewing() && !_context.IsPreviewFirstVisualConfirmed())
            {
                _context.RevealPreviewUnavailablePlaceholder();
            }

            _context.StartAutomationHost();
        }, operationName);

        _context.PlaySplashAndEntrance();
    }
}

internal sealed class LaunchEntranceAnimationControllerContext
{
    public required DispatcherQueue DispatcherQueue { get; init; }
    public required UIElement SplashContent { get; init; }
    public required UIElement SplashOverlay { get; init; }
    public required ScaleTransform SplashScale { get; init; }
    public required FrameworkElement ControlBarBorder { get; init; }
    public required FrameworkElement StatsRow { get; init; }
    public required FrameworkElement PreviewBorder { get; init; }
    public required ScaleTransform PreviewBorderScale { get; init; }
    public required Func<IReadOnlyList<FrameworkElement>> GetEntranceButtons { get; init; }
    public required Func<bool> IsPreviewFirstVisualConfirmed { get; init; }
    public required Action StartSplashLoadingPhrases { get; init; }
    public required Action StopSplashLoadingPhrases { get; init; }
    public required Action<int, int> AnimatePreviewShellEntrance { get; init; }
    public required Action FadeInControlBarShadow { get; init; }
}

internal sealed class LaunchEntranceAnimationController
{
    private readonly LaunchEntranceAnimationControllerContext _context;
    private DispatcherQueueTimer? _splashFailsafeTimer;
    private bool _played;
    private bool _splashDismissed;

    public LaunchEntranceAnimationController(LaunchEntranceAnimationControllerContext context)
    {
        _context = context;
    }

    public void PrepareInitialState()
    {
        PrepareCompositedElement(_context.ControlBarBorder, initialOpacity: 0f, initialTranslateY: 8f);

        _context.PreviewBorderScale.ScaleX = 1.0;
        _context.PreviewBorderScale.ScaleY = 1.0;
        var previewVisual = ElementCompositionPreview.GetElementVisual(_context.PreviewBorder);
        previewVisual.Opacity = 0f;
        previewVisual.Scale = new Vector3(0.985f, 0.985f, 1f);
        BindCenteredPoint(previewVisual);

        _context.SplashScale.ScaleX = 1.0;
        _context.SplashScale.ScaleY = 1.0;
        _context.SplashContent.Opacity = 1.0;
        _context.SplashOverlay.IsHitTestVisible = false;
        var splashContentVisual = ElementCompositionPreview.GetElementVisual(_context.SplashContent);
        ElementCompositionPreview.SetIsTranslationEnabled(_context.SplashContent, true);
        splashContentVisual.Opacity = 0f;
        splashContentVisual.Properties.InsertVector3("Translation", new Vector3(0f, 6f, 0f));
    }

    public void PlaySplashAndEntrance()
    {
        if (_played)
        {
            return;
        }

        _played = true;
        _context.SplashOverlay.IsHitTestVisible = false;

        // Failsafe guarantees the splash overlay never stays stuck above interactive chrome
        // even if a Composition batch callback is deferred while cloaked or occluded.
        _splashFailsafeTimer = _context.DispatcherQueue.CreateTimer();
        _splashFailsafeTimer.Interval = TimeSpan.FromMilliseconds(900);
        _splashFailsafeTimer.IsRepeating = false;
        _splashFailsafeTimer.Tick += (_, _) => DismissSplashAndPlayEntrance();
        _splashFailsafeTimer.Start();

        var contentVisual = ElementCompositionPreview.GetElementVisual(_context.SplashContent);
        var overlayVisual = ElementCompositionPreview.GetElementVisual(_context.SplashOverlay);
        var compositor = overlayVisual.Compositor;

        using var easeOut = compositor.CreateCubicBezierEasingFunction(
            PreviewLayoutMotionController.EaseOutExpoP1, PreviewLayoutMotionController.EaseOutExpoP2);
        using var easeOutFast = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.4f, 0f), new Vector2(1f, 1f));

        // Brief composed emblem fade-in (120ms), followed immediately by a clean 160ms dissolve.
        using var contentFade = compositor.CreateScalarKeyFrameAnimation();
        contentFade.InsertKeyFrame(0f, 0f);
        contentFade.InsertKeyFrame(1f, 1f, easeOut);
        contentFade.Duration = TimeSpan.FromMilliseconds(120);

        using var contentRise = compositor.CreateScalarKeyFrameAnimation();
        contentRise.InsertKeyFrame(0f, 6f);
        contentRise.InsertKeyFrame(1f, 0f, easeOut);
        contentRise.Duration = TimeSpan.FromMilliseconds(120);

        contentVisual.StartAnimation("Opacity", contentFade);
        contentVisual.StartAnimation("Translation.Y", contentRise);

        using var overlayFade = compositor.CreateScalarKeyFrameAnimation();
        overlayFade.DelayTime = TimeSpan.FromMilliseconds(140);
        overlayFade.InsertKeyFrame(0f, 1f);
        overlayFade.InsertKeyFrame(1f, 0f, easeOutFast);
        overlayFade.Duration = TimeSpan.FromMilliseconds(160);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => _context.DispatcherQueue.TryEnqueue(DismissSplashAndPlayEntrance);
        overlayVisual.StartAnimation("Opacity", overlayFade);
        batch.End();
    }

    private void DismissSplashAndPlayEntrance()
    {
        if (_splashDismissed)
        {
            return;
        }

        _splashDismissed = true;
        _splashFailsafeTimer?.Stop();
        _splashFailsafeTimer = null;

        try
        {
            _context.StopSplashLoadingPhrases();
        }
        catch (Exception ex)
        {
            Sussudio.Logger.Log($"LAUNCH_SPLASH_PHRASE_STOP_FAIL type={ex.GetType().Name} msg='{ex.Message}'");
        }
        finally
        {
            _context.SplashOverlay.IsHitTestVisible = false;
            _context.SplashOverlay.Visibility = Visibility.Collapsed;
            var overlayVisual = ElementCompositionPreview.GetElementVisual(_context.SplashOverlay);
            overlayVisual.StopAnimation("Opacity");
            overlayVisual.Opacity = 1f;
        }

        PlayEntranceAnimation();
    }

    private void PlayEntranceAnimation()
    {
        var barVisual = ElementCompositionPreview.GetElementVisual(_context.ControlBarBorder);
        var compositor = barVisual.Compositor;
        using var easeOut = compositor.CreateCubicBezierEasingFunction(
            PreviewLayoutMotionController.EaseOutExpoP1, PreviewLayoutMotionController.EaseOutExpoP2);

        // Single calm deck reveal (no button popcorn stagger).
        StartSlideFadeIn(barVisual, delayMs: 0, durationMs: 240, fromY: 8f, easeOut);

        if (_context.IsPreviewFirstVisualConfirmed())
        {
            _context.AnimatePreviewShellEntrance(40, 260);
        }
        else
        {
            Sussudio.Logger.Log("LAUNCH_PREVIEW_REVEAL_DEFERRED reason=waiting-for-first-visual");
        }

        _context.FadeInControlBarShadow();
    }

    private static void PrepareCompositedElement(UIElement element, float initialOpacity, float initialTranslateY)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.Opacity = initialOpacity;
        visual.Properties.InsertVector3("Translation", new Vector3(0f, initialTranslateY, 0f));
    }

    private static void BindCenteredPoint(Visual visual)
    {
        var expr = visual.Compositor.CreateExpressionAnimation(
            "Vector3(this.Target.Size.X * 0.5f, this.Target.Size.Y * 0.5f, 0.0f)");
        visual.StartAnimation("CenterPoint", expr);
    }

    private static void StartSlideFadeIn(
        Visual visual,
        int delayMs,
        int durationMs,
        float fromY,
        CompositionEasingFunction easing)
    {
        var compositor = visual.Compositor;
        var delay = TimeSpan.FromMilliseconds(delayMs);
        var duration = TimeSpan.FromMilliseconds(durationMs);

        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.DelayTime = delay;
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, easing);
        fade.Duration = duration;

        using var translate = compositor.CreateScalarKeyFrameAnimation();
        translate.DelayTime = delay;
        translate.InsertKeyFrame(0f, fromY);
        translate.InsertKeyFrame(1f, 0f, easing);
        translate.Duration = duration;

        visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Translation.Y", translate);
    }
}

internal sealed class SplashLoadingPhraseControllerContext
{
    public required TextBlock SplashLoadingTextA { get; init; }
    public required TextBlock SplashLoadingTextB { get; init; }
    public required TranslateTransform SplashLoadingTransformA { get; init; }
    public required TranslateTransform SplashLoadingTransformB { get; init; }
}

internal sealed class SplashLoadingPhraseController
{
    private const double SplashLineHeight = 18;
    private const double SplashSlideDurationMs = 240;

    private readonly SplashLoadingPhraseControllerContext _context;
    private readonly SplashLoadingPhrasePacingPolicy _pacingPolicy = new();
    private DispatcherTimer? _splashPhraseTimer;
    private string[] _splashPhrases = Array.Empty<string>();
    private int _splashPhraseIndex;
    private TextBlock[] _splashTextBlocks = Array.Empty<TextBlock>();
    private TranslateTransform[] _splashTransforms = Array.Empty<TranslateTransform>();
    private int _splashActiveBlock;

    public SplashLoadingPhraseController(SplashLoadingPhraseControllerContext context)
    {
        _context = context;
    }

    public void Start()
    {
        _splashPhrases = SplashLoadingPhraseCatalog.Load();
        if (_splashPhrases.Length == 0)
        {
            return;
        }

        _splashTextBlocks = new[] { _context.SplashLoadingTextA, _context.SplashLoadingTextB };
        _splashTransforms = new[] { _context.SplashLoadingTransformA, _context.SplashLoadingTransformB };

        _pacingPolicy.Reset();
        _splashActiveBlock = 0;
        _splashPhraseIndex = Random.Shared.Next(_splashPhrases.Length);
        _splashTextBlocks[0].Text = _splashPhrases[_splashPhraseIndex] + "...";
        _splashTextBlocks[0].Opacity = 0.6;
        _splashTransforms[0].Y = 0;
        _splashTextBlocks[1].Text = string.Empty;
        _splashTextBlocks[1].Opacity = 0;
        _splashTransforms[1].Y = SplashLineHeight;

        _splashPhraseTimer = new DispatcherTimer { Interval = _pacingPolicy.NextInterval() };
        _splashPhraseTimer.Tick += (_, _) =>
        {
            if (_splashPhraseTimer is not null)
            {
                _splashPhraseTimer.Interval = _pacingPolicy.NextInterval();
            }

            CyclePhrase();
        };
        _splashPhraseTimer.Start();
    }

    public void Stop()
    {
        _splashPhraseTimer?.Stop();
        _splashPhraseTimer = null;
    }

    private void CyclePhrase()
    {
        if (_splashTextBlocks.Length < 2 || _splashPhrases.Length == 0) return;

        _splashPhraseIndex = (_splashPhraseIndex + 1) % _splashPhrases.Length;
        var nextPhrase = _splashPhrases[_splashPhraseIndex] + "...";

        var outIdx = _splashActiveBlock;
        var inIdx = 1 - _splashActiveBlock;
        var outBlock = _splashTextBlocks[outIdx];
        var outXform = _splashTransforms[outIdx];
        var inBlock = _splashTextBlocks[inIdx];
        var inXform = _splashTransforms[inIdx];

        outXform.Y = 0;
        outBlock.Opacity = 0.6;
        inBlock.Text = nextPhrase;
        inXform.Y = SplashLineHeight;
        inBlock.Opacity = 0;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(SplashSlideDurationMs);
        var storyboard = new Storyboard();

        var outY = new DoubleAnimation { To = -SplashLineHeight, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(outY, outXform);
        Storyboard.SetTargetProperty(outY, "Y");
        storyboard.Children.Add(outY);

        var outOp = new DoubleAnimation { To = 0, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(outOp, outBlock);
        Storyboard.SetTargetProperty(outOp, "Opacity");
        storyboard.Children.Add(outOp);

        var inY = new DoubleAnimation { To = 0, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(inY, inXform);
        Storyboard.SetTargetProperty(inY, "Y");
        storyboard.Children.Add(inY);

        var inOp = new DoubleAnimation { To = 0.6, Duration = duration, EasingFunction = ease };
        Storyboard.SetTarget(inOp, inBlock);
        Storyboard.SetTargetProperty(inOp, "Opacity");
        storyboard.Children.Add(inOp);

        storyboard.Begin();
        _splashActiveBlock = inIdx;
    }
}

internal static class SplashLoadingPhraseCatalog
{
    private static readonly string[] DefaultSplashLoadingPhrases =
    {
        "Initializing capture pipeline",
        "Preparing video surface",
        "Syncing audio endpoints",
        "Checking hardware encoders",
        "Ready",
    };

    private static string[]? _cachedSplashPhrases;

    public static string[] Load()
    {
        if (_cachedSplashPhrases is not null) return _cachedSplashPhrases;

        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "SplashPhrases.md");
            if (File.Exists(path))
            {
                var phrases = new List<string>();
                var inPhraseSection = false;
                foreach (var raw in File.ReadAllLines(path))
                {
                    var line = raw.Trim();
                    if (line.Length == 0) continue;
                    if (line.StartsWith("##"))
                    {
                        inPhraseSection = true;
                        continue;
                    }
                    if (line.StartsWith('#')) continue;
                    if (!inPhraseSection) continue;
                    if (line.StartsWith("<!--")) continue;
                    if (line.StartsWith("- ") || line.StartsWith("* ") || line.StartsWith("+ "))
                    {
                        line = line[2..].Trim();
                    }
                    if (line.Length == 0) continue;

                    while (line.EndsWith('.'))
                    {
                        line = line[..^1].TrimEnd();
                    }

                    if (line.Length == 0) continue;
                    phrases.Add(line);
                }
                if (phrases.Count > 0)
                {
                    _cachedSplashPhrases = phrases.ToArray();
                    return _cachedSplashPhrases;
                }
            }
        }
        catch (Exception ex)
        {
            // Splash copy must never block startup, but silently falling back to the
            // built-in phrases hides a broken or missing asset.
            Sussudio.Logger.Log($"LAUNCH_SPLASH_PHRASES_FAIL type={ex.GetType().Name} msg='{ex.Message}'");
        }

        _cachedSplashPhrases = DefaultSplashLoadingPhrases;
        return _cachedSplashPhrases;
    }
}

internal sealed class SplashLoadingPhrasePacingPolicy
{
    private SplashLoadingPhrasePaceMode _mode;
    private int _ticksLeft;

    public TimeSpan NextInterval()
        => NextInterval(Random.Shared.NextDouble, Random.Shared.Next);

    internal TimeSpan NextInterval(Func<double> nextDouble, Func<int, int, int> nextInt)
    {
        if (_ticksLeft <= 0)
        {
            var roll = nextDouble();
            if (roll < 0.20)
            {
                _mode = SplashLoadingPhrasePaceMode.Burst;
                _ticksLeft = nextInt(2, 6);
            }
            else if (roll < 0.70)
            {
                _mode = SplashLoadingPhrasePaceMode.Normal;
                _ticksLeft = nextInt(1, 4);
            }
            else if (roll < 0.90)
            {
                _mode = SplashLoadingPhrasePaceMode.Stuck;
                _ticksLeft = 1;
            }
            else
            {
                _mode = SplashLoadingPhrasePaceMode.LongStuck;
                _ticksLeft = 1;
            }
        }

        _ticksLeft--;

        var ms = _mode switch
        {
            SplashLoadingPhrasePaceMode.Burst => nextInt(280, 420),
            SplashLoadingPhrasePaceMode.Normal => nextInt(380, 900),
            SplashLoadingPhrasePaceMode.Stuck => nextInt(900, 1500),
            SplashLoadingPhrasePaceMode.LongStuck => nextInt(1500, 2500),
            _ => 600,
        };
        return TimeSpan.FromMilliseconds(ms);
    }

    public void Reset()
    {
        _mode = default;
        _ticksLeft = 0;
    }
}

internal enum SplashLoadingPhrasePaceMode
{
    Burst,
    Normal,
    Stuck,
    LongStuck,
}
