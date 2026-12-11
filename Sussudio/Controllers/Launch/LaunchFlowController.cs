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
using Sussudio.Services.Runtime;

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
    public required Action<string> DismissSplash { get; init; }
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
        StartupTiming.MarkOnce("main_window_loaded");
        _context.MainContent.Loaded -= _context.LoadedHandler;
        _context.ScheduleNativeShellRevealAfterFirstFrame();

        _ = _context.RunUiEventHandlerAsync(async () =>
        {
            _context.Log("=== MainWindow_Loaded - Starting device enumeration ===");
            await _context.InitializeViewModelAsync();
            // LoadSettings just pushed saved volume to CaptureService; re-prime it
            // so WASAPI playback starts silent and fades in only after live frames render.
            _context.PrimePreviewAudioFadeIn();
            // Start automation as soon as the view model is initialized rather than
            // waiting for device discovery and preview startup to settle.
            _context.StartAutomationHost();
            try
            {
                await _context.RefreshDevicesAsync();
                if (!_context.IsPreviewing() && !_context.IsPreviewFirstVisualConfirmed())
                {
                    _context.RevealPreviewUnavailablePlaceholder();
                }
            }
            finally
            {
                if (!_context.IsPreviewing() && !_context.IsPreviewFirstVisualConfirmed())
                {
                    _context.DismissSplash("startup-settled-without-preview");
                }
            }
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
    public required Action StartSplashLoadingPhrases { get; init; }
    public required Action StopSplashLoadingPhrases { get; init; }
    public required Action FadeInControlBarShadow { get; init; }
}

internal sealed class LaunchEntranceAnimationController
{
    private const int SplashDismissDurationMs = 140;

    private readonly LaunchEntranceAnimationControllerContext _context;
    private DispatcherQueueTimer? _dismissFailsafeTimer;
    private bool _started;
    private bool _dismissed;

    public LaunchEntranceAnimationController(LaunchEntranceAnimationControllerContext context)
    {
        _context = context;
    }

    public bool IsSplashActive => !_dismissed;

    public void PrepareInitialState()
    {
        // Keep the shell chrome and preview surface composed at full opacity underneath
        // SplashOverlay so dismissing the splash reveals live video and interactive controls
        // immediately without an artificial staggered entrance delay.
        _context.SplashContent.Opacity = 1.0;
        _context.SplashOverlay.Opacity = 1.0;
        _context.SplashOverlay.Visibility = Visibility.Visible;
        _context.SplashOverlay.IsHitTestVisible = true;
        _context.SplashScale.ScaleX = 1.0;
        _context.SplashScale.ScaleY = 1.0;
    }

    public void PlaySplashAndEntrance()
    {
        if (_started || _dismissed)
        {
            return;
        }

        _started = true;
        _context.StartSplashLoadingPhrases();
    }

    /// <summary>
    /// Dismisses the startup splash as soon as capture initialization settles (first live
    /// frame rendered, no device detected, or preview start failure) instead of waiting on
    /// a fixed timer.
    /// </summary>
    public void DismissSplash(string reason)
    {
        if (_dismissed)
        {
            return;
        }

        _dismissed = true;
        _context.StopSplashLoadingPhrases();
        // Let clicks pass through immediately while the brief crossfade finishes.
        _context.SplashOverlay.IsHitTestVisible = false;
        _context.FadeInControlBarShadow();
        StartupTiming.MarkOnce("splash_dismissed", $"reason={reason}");
        Logger.Log($"LAUNCH_SPLASH_DISMISSED reason={reason}");

        var overlayVisual = ElementCompositionPreview.GetElementVisual(_context.SplashOverlay);
        var contentVisual = ElementCompositionPreview.GetElementVisual(_context.SplashContent);
        var compositor = overlayVisual.Compositor;
        var duration = TimeSpan.FromMilliseconds(SplashDismissDurationMs);

        using var easeOut = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));

        var centerExpr = compositor.CreateExpressionAnimation(
            "Vector3(this.Target.Size.X * 0.5f, this.Target.Size.Y * 0.5f, 0.0f)");
        contentVisual.StartAnimation("CenterPoint", centerExpr);

        using var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, overlayVisual.Opacity);
        fade.InsertKeyFrame(1f, 0f, easeOut);
        fade.Duration = duration;

        using var scale = compositor.CreateVector3KeyFrameAnimation();
        scale.InsertKeyFrame(0f, Vector3.One);
        scale.InsertKeyFrame(1f, new Vector3(0.975f, 0.975f, 1f), easeOut);
        scale.Duration = duration;

        void FinalizeCollapse()
        {
            _dismissFailsafeTimer?.Stop();
            _dismissFailsafeTimer = null;
            _context.SplashOverlay.Visibility = Visibility.Collapsed;
            overlayVisual.StopAnimation("Opacity");
            overlayVisual.Opacity = 1f;
            contentVisual.StopAnimation("Scale");
            contentVisual.Scale = Vector3.One;
        }

        _dismissFailsafeTimer = _context.DispatcherQueue.CreateTimer();
        _dismissFailsafeTimer.Interval = TimeSpan.FromMilliseconds(SplashDismissDurationMs + 160);
        _dismissFailsafeTimer.IsRepeating = false;
        _dismissFailsafeTimer.Tick += (_, _) => FinalizeCollapse();
        _dismissFailsafeTimer.Start();

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => _context.DispatcherQueue.TryEnqueue(FinalizeCollapse);
        overlayVisual.StartAnimation("Opacity", fade);
        contentVisual.StartAnimation("Scale", scale);
        batch.End();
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
