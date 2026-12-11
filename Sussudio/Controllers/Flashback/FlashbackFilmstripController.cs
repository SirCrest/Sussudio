using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Sussudio.Services.Flashback;
using Sussudio.ViewModels;
using Windows.UI;

namespace Sussudio.Controllers;

internal sealed class FlashbackFilmstripControllerContext
{
    public required MainViewModel ViewModel { get; init; }
    public required FrameworkElement TrackClipHost { get; init; }
    public required Grid FilmstripGrid { get; init; }
    public required Canvas TimeRulerCanvas { get; init; }
    public required FrameworkElement EmptyTrackHint { get; init; }
    public required FrameworkElement ScrubArea { get; init; }
    public required FrameworkElement HoverLine { get; init; }
    public required Border HoverTimeBorder { get; init; }
    public required TextBlock HoverTimeText { get; init; }
    public required Func<bool> IsScrubbing { get; init; }
    public Border? ClipHeaderChip { get; init; }
    public TextBlock? ClipHeaderText { get; init; }
}

/// <summary>
/// Renders the NLE-style Flashback track lanes: a dedicated 20px timecode ruler lane above a
/// seamless edge-to-edge 48px video filmstrip clip with a 4px Composition rounded clip, a
/// first-tile clip identity badge, and a borderless hover scrubber in the ruler lane.
/// </summary>
internal sealed class FlashbackFilmstripController
{
    internal const double RulerLaneHeight = 20.0;

    private static readonly SolidColorBrush TileBackgroundBrush = new(Color.FromArgb(0xFF, 0x16, 0x17, 0x1B));
    private static readonly SolidColorBrush MajorTickBrush = new(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush MinorTickBrush = new(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush TickLabelBrush = new(Color.FromArgb(0xFF, 0x6E, 0x70, 0x76));
    private static readonly FontFamily MonospaceFont = new("Consolas");

    private readonly FlashbackFilmstripControllerContext _context;
    private readonly List<TileSlotVisual> _tileVisuals = new();
    private CompositionRoundedRectangleGeometry? _clipGeometry;
    private Visual? _filmstripVisual;
    private CompositionEasingFunction? _conveyorLinearEase;
    private Visual? _hoverLineVisual;
    private Visual? _hoverTimeVisual;
    private bool _clipInitialized;
    private bool _hoverVisualsInitialized;
    private double _lastTrackWidth;
    private double _lastVideoHeight;
    private int _lastSlotCount;
    private long _lastConveyorBucketIndex = -1;
    private double _lastConveyorTileSeconds = -1;
    private float _lastConveyorOffsetPx;
    private long _lastRulerQuantizedSeconds = -1;
    private double _lastRulerWidth = -1;
    private static readonly TimeSpan ConveyorGlideDuration = TimeSpan.FromMilliseconds(260);

    private sealed class TileSlotVisual
    {
        public required Border Container { get; init; }
        public required Image Image { get; init; }
        public WriteableBitmap? Bitmap { get; set; }
        public long LastSequenceId { get; set; } = -1;
    }

    public FlashbackFilmstripController(FlashbackFilmstripControllerContext context)
    {
        _context = context;
    }

    public void Attach()
    {
        EnsureRoundedClip();
        _context.ScrubArea.PointerMoved += OnScrubAreaPointerMoved;
        _context.ScrubArea.PointerExited += OnScrubAreaPointerExited;
    }

    public void HandleTrackSizeChanged(double width, double totalHeight)
    {
        EnsureRoundedClip();
        var videoHeight = Math.Max(1.0, totalHeight - RulerLaneHeight);
        _lastTrackWidth = width;
        _lastVideoHeight = videoHeight;

        if (_clipGeometry != null && width > 0 && videoHeight > 0)
        {
            _clipGeometry.Size = new Vector2((float)width, (float)videoHeight);
        }

        _context.TrackClipHost.Width = width;
        _context.TrackClipHost.Height = videoHeight;
        _context.TimeRulerCanvas.Width = width;
        _context.TimeRulerCanvas.Height = RulerLaneHeight;
        _context.HoverLine.Height = totalHeight;

        EnsureTileSlots(width, videoHeight);
        UpdateFilmstripGridWidth(width);
        Refresh(force: true);
    }

    /// <summary>
    /// Returns the active conveyor viewport span (anchored to LIVE on the right) so the
    /// playhead, In/Out markers, hover cursor, and pointer scrub share the exact same time scale.
    /// </summary>
    public TimeSpan GetDisplaySpan(TimeSpan filledDuration)
    {
        var slots = _lastSlotCount;
        if (slots <= 0)
        {
            var width = _lastTrackWidth > 0 ? _lastTrackWidth : _context.ScrubArea.ActualWidth;
            var totalHeight = _context.ScrubArea.ActualHeight;
            var videoHeight = _lastVideoHeight > 0 ? _lastVideoHeight : Math.Max(1.0, totalHeight - RulerLaneHeight);
            slots = FlashbackThumbnailStripStore.ComputeSlotCount(width, videoHeight);
        }

        if (slots <= 0)
        {
            return filledDuration;
        }

        var tileSeconds = FlashbackThumbnailStripStore.ChooseConveyorTileSeconds(slots, filledDuration);
        return TimeSpan.FromSeconds(slots * tileSeconds);
    }

    public void Refresh(bool force = false)
    {
        var width = _lastTrackWidth > 0 ? _lastTrackWidth : _context.ScrubArea.ActualWidth;
        var totalHeight = _context.ScrubArea.ActualHeight;
        var videoHeight = _lastVideoHeight > 0 ? _lastVideoHeight : Math.Max(1.0, totalHeight - RulerLaneHeight);
        if (!FlashbackTimelineGeometry.IsUsableTrackDimension(width) ||
            !FlashbackTimelineGeometry.IsUsableTrackDimension(videoHeight))
        {
            return;
        }

        EnsureTileSlots(width, videoHeight);
        UpdateFilmstripGridWidth(width);

        var status = _context.ViewModel.GetFlashbackBufferStatus();
        UpdateClipHeaderBadge(status.IsActive);

        var store = _context.ViewModel.FlashbackThumbnailStrip;
        if (!status.IsActive || _lastSlotCount <= 0)
        {
            UpdateTimeRuler(TimeSpan.Zero, width, force);
            ClearTileImages();
            ResetConveyorOffset();
            _context.EmptyTrackHint.Visibility = Visibility.Visible;
            return;
        }

        var viewport = FlashbackThumbnailStripStore.ComputeConveyorViewport(
            _lastSlotCount,
            status.ValidStartPts,
            status.LatestPts);
        UpdateTimeRuler(viewport.ViewportSpan, width, force);

        var tiles = store.ProjectConveyorSlots(viewport);
        var hasAnyThumbnail = false;
        for (var i = 0; i < tiles.Length && i < _tileVisuals.Count; i++)
        {
            var tile = tiles[i];
            var visual = _tileVisuals[i];
            if (tile.Sample == null)
            {
                if (visual.LastSequenceId != -1)
                {
                    visual.Image.Source = null;
                    visual.Image.Opacity = 0;
                    visual.LastSequenceId = -1;
                }

                continue;
            }

            hasAnyThumbnail = true;
            if (!force && visual.LastSequenceId == tile.Sample.SequenceId)
            {
                continue;
            }

            UploadThumbnailToSlot(visual, tile.Sample);
        }

        ApplyConveyorTranslation(viewport, width, force);
        _context.EmptyTrackHint.Visibility = hasAnyThumbnail ? Visibility.Collapsed : Visibility.Visible;
    }

    public void HideHoverPreview()
    {
        _context.HoverLine.Visibility = Visibility.Collapsed;
        _context.HoverTimeBorder.Visibility = Visibility.Collapsed;
    }

    private void UpdateClipHeaderBadge(bool isActive)
    {
        // Keep the filmstrip unobstructed — resolution and frame rate already live in the source chip.
        if (_context.ClipHeaderChip != null)
        {
            _context.ClipHeaderChip.Visibility = Visibility.Collapsed;
        }
    }

    private void OnScrubAreaPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_context.IsScrubbing())
        {
            HideHoverPreview();
            return;
        }

        var duration = _context.ViewModel.FlashbackBufferFilledDuration;
        var width = _context.ScrubArea.ActualWidth;
        if (!FlashbackTimelineGeometry.IsUsableDuration(duration) ||
            !FlashbackTimelineGeometry.IsUsableTrackDimension(width))
        {
            HideHoverPreview();
            return;
        }

        var pointerX = e.GetCurrentPoint(_context.ScrubArea).Position.X;
        if (!FlashbackTimelineGeometry.TryComputeFraction(pointerX, width, out var fraction))
        {
            HideHoverPreview();
            return;
        }

        EnsureHoverVisuals();

        var x = Math.Clamp(fraction * width, 0, width);
        var displaySpan = GetDisplaySpan(duration);
        var rawGapSeconds = Math.Max(0.0, (1.0 - fraction) * displaySpan.TotalSeconds);
        var gapFromLive = TimeSpan.FromSeconds(Math.Min(rawGapSeconds, duration.TotalSeconds));
        _context.HoverTimeText.Text = gapFromLive.TotalSeconds < 0.75
            ? "LIVE"
            : $"-{FlashbackMarkerPresentationController.FormatDuration(gapFromLive)}";

        _context.HoverLine.Visibility = Visibility.Visible;
        _context.HoverTimeBorder.Visibility = Visibility.Visible;
        _context.HoverTimeBorder.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var labelW = _context.HoverTimeBorder.DesiredSize.Width;
        var labelX = Math.Clamp(x - (labelW * 0.5), 0, Math.Max(0, width - labelW));

        _hoverLineVisual?.Properties.InsertVector3("Translation", new Vector3((float)x, 0f, 0f));
        _hoverTimeVisual?.Properties.InsertVector3("Translation", new Vector3((float)labelX, 0f, 0f));
    }

    private void OnScrubAreaPointerExited(object sender, PointerRoutedEventArgs e)
        => HideHoverPreview();

    private void EnsureRoundedClip()
    {
        if (_clipInitialized)
        {
            return;
        }

        var visual = ElementCompositionPreview.GetElementVisual(_context.TrackClipHost);
        _clipGeometry = visual.Compositor.CreateRoundedRectangleGeometry();
        _clipGeometry.CornerRadius = new Vector2(4f, 4f);
        visual.Clip = visual.Compositor.CreateGeometricClip(_clipGeometry);
        ElementCompositionPreview.SetIsTranslationEnabled(_context.FilmstripGrid, true);
        _filmstripVisual = ElementCompositionPreview.GetElementVisual(_context.FilmstripGrid);
        _conveyorLinearEase = _filmstripVisual.Compositor.CreateLinearEasingFunction();
        _context.FilmstripGrid.HorizontalAlignment = HorizontalAlignment.Left;
        _clipInitialized = true;
    }

    private void UpdateFilmstripGridWidth(double trackWidth)
    {
        if (_lastSlotCount <= 0 || trackWidth <= 0)
        {
            return;
        }

        // One extra offscreen tile width so the conveyor glides seamlessly left across bucket boundaries.
        var tileWidth = trackWidth / _lastSlotCount;
        _context.FilmstripGrid.Width = trackWidth + tileWidth;
        _context.FilmstripGrid.Height = _lastVideoHeight;
    }

    private void ApplyConveyorTranslation(FlashbackConveyorViewport viewport, double trackWidth, bool forceSnap)
    {
        if (_filmstripVisual == null || _lastSlotCount <= 0 || trackWidth <= 0)
        {
            return;
        }

        var tileWidth = trackWidth / _lastSlotCount;
        var targetOffsetX = -(float)(viewport.SubTileShiftFraction * tileWidth);
        var sameTierAndBucket = !forceSnap &&
                                _lastConveyorBucketIndex == viewport.RightBucketIndex &&
                                Math.Abs(_lastConveyorTileSeconds - viewport.TileSeconds) < 0.01;

        _lastConveyorBucketIndex = viewport.RightBucketIndex;
        _lastConveyorTileSeconds = viewport.TileSeconds;

        if (!sameTierAndBucket || Math.Abs(targetOffsetX - _lastConveyorOffsetPx) < 0.15f)
        {
            _filmstripVisual.StopAnimation("Translation.X");
            _filmstripVisual.Properties.InsertVector3("Translation", new Vector3(targetOffsetX, 0f, 0f));
            _lastConveyorOffsetPx = targetOffsetX;
            return;
        }

        using var anim = _filmstripVisual.Compositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(0f, _lastConveyorOffsetPx);
        anim.InsertKeyFrame(1f, targetOffsetX, _conveyorLinearEase);
        anim.Duration = ConveyorGlideDuration;
        anim.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
        _filmstripVisual.StartAnimation("Translation.X", anim);
        _lastConveyorOffsetPx = targetOffsetX;
    }

    private void ResetConveyorOffset()
    {
        _lastConveyorBucketIndex = -1;
        _lastConveyorTileSeconds = -1;
        _lastConveyorOffsetPx = 0f;
        if (_filmstripVisual != null)
        {
            _filmstripVisual.StopAnimation("Translation.X");
            _filmstripVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
    }

    private void EnsureHoverVisuals()
    {
        if (_hoverVisualsInitialized)
        {
            return;
        }

        ElementCompositionPreview.SetIsTranslationEnabled(_context.HoverLine, true);
        ElementCompositionPreview.SetIsTranslationEnabled(_context.HoverTimeBorder, true);
        _hoverLineVisual = ElementCompositionPreview.GetElementVisual(_context.HoverLine);
        _hoverTimeVisual = ElementCompositionPreview.GetElementVisual(_context.HoverTimeBorder);
        Canvas.SetLeft(_context.HoverLine, 0);
        Canvas.SetLeft(_context.HoverTimeBorder, 0);
        _hoverVisualsInitialized = true;
    }

    private void EnsureTileSlots(double width, double height)
    {
        var desiredCount = FlashbackThumbnailStripStore.ComputeSlotCount(width, height);
        var columnCount = desiredCount > 0 ? desiredCount + 1 : 0;
        if (desiredCount == _lastSlotCount && _tileVisuals.Count == columnCount)
        {
            return;
        }

        _lastSlotCount = desiredCount;
        _context.FilmstripGrid.Children.Clear();
        _context.FilmstripGrid.ColumnDefinitions.Clear();
        _tileVisuals.Clear();

        for (var i = 0; i < columnCount; i++)
        {
            _context.FilmstripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var image = new Image
            {
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Opacity = 0,
                IsHitTestVisible = false,
            };

            // Edge-to-edge thumbnails with no dividers so the track reads as one continuous clip object.
            var container = new Border
            {
                Background = TileBackgroundBrush,
                Child = image,
                IsHitTestVisible = false,
            };
            Grid.SetColumn(container, i);
            _context.FilmstripGrid.Children.Add(container);

            _tileVisuals.Add(new TileSlotVisual
            {
                Container = container,
                Image = image,
            });
        }
    }

    private static void UploadThumbnailToSlot(TileSlotVisual slot, FlashbackThumbnailSample sample)
    {
        if (slot.Bitmap == null ||
            slot.Bitmap.PixelWidth != sample.Width ||
            slot.Bitmap.PixelHeight != sample.Height)
        {
            slot.Bitmap = new WriteableBitmap(sample.Width, sample.Height);
            slot.Image.Source = slot.Bitmap;
        }
        else if (!ReferenceEquals(slot.Image.Source, slot.Bitmap))
        {
            // Clearing a slot detaches Image.Source while keeping the reusable WriteableBitmap.
            // Re-attach it before uploading pixels so the tile never stays permanently blank.
            slot.Image.Source = slot.Bitmap;
        }

        using (var stream = slot.Bitmap.PixelBuffer.AsStream())
        {
            stream.Write(sample.BgraPixels, 0, sample.Width * sample.Height * 4);
        }

        slot.Bitmap.Invalidate();
        slot.Image.Opacity = 1.0;
        slot.LastSequenceId = sample.SequenceId;
    }

    private void ClearTileImages()
    {
        foreach (var tile in _tileVisuals)
        {
            if (tile.LastSequenceId != -1)
            {
                tile.Image.Source = null;
                tile.Image.Opacity = 0;
                tile.LastSequenceId = -1;
            }
        }
    }

    private void UpdateTimeRuler(TimeSpan filledDuration, double width, bool force)
    {
        var quantizedSeconds = (long)Math.Round(filledDuration.TotalSeconds);
        if (!force &&
            quantizedSeconds == _lastRulerQuantizedSeconds &&
            Math.Abs(width - _lastRulerWidth) < 2.0)
        {
            return;
        }

        _lastRulerQuantizedSeconds = quantizedSeconds;
        _lastRulerWidth = width;
        _context.TimeRulerCanvas.Children.Clear();

        var ticks = FlashbackThumbnailStripStore.BuildTimeRulerTicks(filledDuration, width);
        for (var i = 0; i < ticks.Count; i++)
        {
            var tick = ticks[i];
            var x = tick.PositionFraction * width;
            var tickHeight = tick.IsMajor ? 6.0 : 3.0;
            var tickLine = new Border
            {
                Width = 1,
                Height = tickHeight,
                Background = tick.IsMajor ? MajorTickBrush : MinorTickBrush,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(tickLine, x);
            Canvas.SetTop(tickLine, RulerLaneHeight - tickHeight - 1);
            _context.TimeRulerCanvas.Children.Add(tickLine);

            if (!string.IsNullOrEmpty(tick.Label))
            {
                var label = new TextBlock
                {
                    Text = tick.Label,
                    FontSize = 10,
                    FontFamily = MonospaceFont,
                    Foreground = TickLabelBrush,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(label, x + 4);
                Canvas.SetTop(label, 2);
                _context.TimeRulerCanvas.Children.Add(label);
            }
        }
    }
}
