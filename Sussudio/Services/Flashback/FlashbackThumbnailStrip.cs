using System;
using System.Collections.Generic;

namespace Sussudio.Services.Flashback;

internal sealed record FlashbackThumbnailSample(
    long SequenceId,
    TimeSpan Pts,
    int Width,
    int Height,
    byte[] BgraPixels);

internal readonly record struct FlashbackThumbnailSlot(
    int SlotIndex,
    double LeftFraction,
    double WidthFraction,
    FlashbackThumbnailSample? Sample);

internal readonly record struct FlashbackTimeRulerTick(
    double PositionFraction,
    string? Label,
    bool IsMajor);

internal readonly record struct FlashbackConveyorViewport(
    int VisibleSlotCount,
    double TileSeconds,
    TimeSpan ViewportSpan,
    long RightBucketIndex,
    double SubTileShiftFraction,
    TimeSpan ValidStartPts,
    TimeSpan LatestPts);

internal readonly record struct FlashbackConveyorTile(
    int ColumnIndex,
    long BucketIndex,
    FlashbackThumbnailSample? Sample);

/// <summary>
/// Thread-safe, bounded ring store of downscaled BGRA8 preview thumbnails keyed by
/// Flashback stream PTS. Keeps thumbnails evenly distributed across rolling buffers
/// from 1 to 30 minutes using minimum-gap temporal thinning rather than hard FIFO drops,
/// and projects stable tile slots + timecode ruler ticks for the timeline filmstrip.
/// </summary>
internal sealed class FlashbackThumbnailStripStore
{
    internal const int DefaultMaxSamples = 96;
    internal const int ThumbnailWidth = 160;
    internal const int ThumbnailHeight = 90;

    private readonly object _sync = new();
    private readonly int _maxSamples;
    private readonly List<FlashbackThumbnailSample> _samples = new();
    private string? _sessionId;
    private long _nextSequenceId;
    private long _version;

    public FlashbackThumbnailStripStore(int maxSamples = DefaultMaxSamples)
    {
        if (maxSamples < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSamples), "Capacity must be at least 4.");
        }

        _maxSamples = maxSamples;
    }

    public long Version
    {
        get
        {
            lock (_sync)
            {
                return _version;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _samples.Count;
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            if (_samples.Count == 0 && _sessionId == null)
            {
                return;
            }

            _samples.Clear();
            _sessionId = null;
            _version++;
        }
    }

    public void SyncSession(string? sessionId, TimeSpan validStartPts, TimeSpan? latestPts = null)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                if (_samples.Count > 0 || _sessionId != null)
                {
                    _samples.Clear();
                    _sessionId = null;
                    _version++;
                }

                return;
            }

            if (!string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
            {
                _samples.Clear();
                _sessionId = sessionId;
                _version++;
                return;
            }

            // A codec/format reset or manual buffer purge can reset stream PTS back to 0
            // while retaining the same SessionId. Clear stored thumbnails whenever the
            // active stream head moves backwards behind our newest captured sample.
            if (_samples.Count > 0 &&
                latestPts.HasValue &&
                (latestPts.Value < _samples[^1].Pts ||
                 (validStartPts == TimeSpan.Zero && latestPts.Value == TimeSpan.Zero)))
            {
                _samples.Clear();
                _version++;
                return;
            }

            PruneBeforeLocked(validStartPts);
        }
    }

    public void AddSample(string sessionId, TimeSpan pts, int width, int height, byte[] bgraPixels)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4)
        {
            return;
        }

        lock (_sync)
        {
            if (!string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
            {
                _samples.Clear();
                _sessionId = sessionId;
            }

            // Keep PTS monotonically ordered; overwrite the tail if a sample arrives at the same timestamp.
            // If PTS jumps backwards significantly (> 1s) within the same SessionId, treat it as an
            // encoder/buffer reset (e.g. codec change or purge) and clear stale thumbnails.
            if (_samples.Count > 0 && pts <= _samples[^1].Pts)
            {
                if (pts < _samples[^1].Pts)
                {
                    if (_samples[^1].Pts - pts > TimeSpan.FromSeconds(1))
                    {
                        _samples.Clear();
                    }
                    else
                    {
                        return;
                    }
                }
                else
                {
                    _samples[^1] = new FlashbackThumbnailSample(++_nextSequenceId, pts, width, height, bgraPixels);
                    _version++;
                    return;
                }
            }

            _samples.Add(new FlashbackThumbnailSample(++_nextSequenceId, pts, width, height, bgraPixels));
            while (_samples.Count > _maxSamples)
            {
                ThinDenseInteriorSampleLocked();
            }

            _version++;
        }
    }

    public void PruneBefore(TimeSpan validStartPts)
    {
        lock (_sync)
        {
            PruneBeforeLocked(validStartPts);
        }
    }

    /// <summary>
    /// Computes how many uniform 16:9 filmstrip tiles fit across <paramref name="trackWidth"/>
    /// for a given <paramref name="trackHeight"/>, clamped to keep layout crisp and light.
    /// </summary>
    public static int ComputeSlotCount(double trackWidth, double trackHeight)
    {
        if (!double.IsFinite(trackWidth) || !double.IsFinite(trackHeight) || trackWidth <= 0 || trackHeight <= 0)
        {
            return 0;
        }

        var tileWidth = Math.Max(48.0, trackHeight * (16.0 / 9.0));
        var count = (int)Math.Round(trackWidth / tileWidth, MidpointRounding.AwayFromZero);
        return Math.Clamp(count, 4, 24);
    }

    /// <summary>
    /// Computes the desired live thumbnail capture cadence in milliseconds based on the
    /// currently filled Flashback duration so short buffers fill rapidly with dense thumbnails
    /// while multi-minute buffers capture gently without wasting memory churn.
    /// </summary>
    public static int ComputeCaptureIntervalMs(TimeSpan filledDuration, TimeSpan configuredDuration)
    {
        var filledSeconds = Math.Max(0.0, filledDuration.TotalSeconds);
        if (filledSeconds < 12.0)
        {
            return 750;
        }

        if (filledSeconds < 60.0)
        {
            return 1500;
        }

        var targetSpanSeconds = Math.Max(filledSeconds, Math.Min(configuredDuration.TotalSeconds, 1800.0));
        var adaptiveSeconds = Math.Clamp(targetSpanSeconds / 48.0, 2.0, 12.0);
        return (int)Math.Round(adaptiveSeconds * 1000.0);
    }

    public FlashbackThumbnailSlot[] ProjectSlots(int slotCount, TimeSpan validStartPts, TimeSpan latestPts)
    {
        if (slotCount <= 0)
        {
            return Array.Empty<FlashbackThumbnailSlot>();
        }

        var slots = new FlashbackThumbnailSlot[slotCount];
        var durationTicks = latestPts.Ticks - validStartPts.Ticks;
        var slotWidth = 1.0 / slotCount;

        lock (_sync)
        {
            if (durationTicks <= 0 || _samples.Count == 0)
            {
                for (var i = 0; i < slotCount; i++)
                {
                    slots[i] = new FlashbackThumbnailSlot(i, i * slotWidth, slotWidth, null);
                }

                return slots;
            }

            // Allow a generous tolerance so freshly filling tracks still look populated
            // while avoiding smearing one old frame across huge uncaptured gaps.
            var slotTicks = durationTicks / slotCount;
            var maxToleranceTicks = Math.Max(slotTicks * 2L, TimeSpan.FromSeconds(6).Ticks);

            for (var i = 0; i < slotCount; i++)
            {
                var centerFraction = (i + 0.5) / slotCount;
                var targetTicks = validStartPts.Ticks + (long)(durationTicks * centerFraction);
                var best = FindNearestSampleLocked(targetTicks, maxToleranceTicks);
                slots[i] = new FlashbackThumbnailSlot(i, i * slotWidth, slotWidth, best);
            }
        }

        return slots;
    }

    private static readonly double[] ConveyorTileCadencesSeconds = { 2.0, 5.0, 10.0, 15.0, 30.0, 60.0, 120.0, 180.0 };

    /// <summary>
    /// Chooses a fixed time-per-tile cadence so the filmstrip acts like a steady rolling tape
    /// conveyor instead of rescaling every tile every second. Only steps up when filled duration
    /// crosses a coarse tier boundary, and locks permanently once the rolling buffer fills.
    /// </summary>
    public static double ChooseConveyorTileSeconds(int visibleSlotCount, TimeSpan filledDuration)
    {
        if (visibleSlotCount <= 0)
        {
            return 5.0;
        }

        var filledSeconds = Math.Max(0.0, filledDuration.TotalSeconds);
        foreach (var cadence in ConveyorTileCadencesSeconds)
        {
            if (visibleSlotCount * cadence >= filledSeconds)
            {
                return cadence;
            }
        }

        // Fallback for extraordinarily long buffers (> 36m).
        return Math.Ceiling(filledSeconds / visibleSlotCount / 30.0) * 30.0;
    }

    public static FlashbackConveyorViewport ComputeConveyorViewport(
        int visibleSlotCount,
        TimeSpan validStartPts,
        TimeSpan latestPts)
    {
        var safeSlots = Math.Max(1, visibleSlotCount);
        var filled = latestPts > validStartPts ? latestPts - validStartPts : TimeSpan.Zero;
        var tileSeconds = ChooseConveyorTileSeconds(safeSlots, filled);
        var viewportSpan = TimeSpan.FromSeconds(safeSlots * tileSeconds);

        var tileTicks = Math.Max(1L, (long)Math.Round(tileSeconds * TimeSpan.TicksPerSecond));
        var safeLatestTicks = Math.Max(0L, latestPts.Ticks);
        var rightBucketIndex = safeLatestTicks / tileTicks;
        var remainderTicks = safeLatestTicks - (rightBucketIndex * tileTicks);
        var subTileShift = Math.Clamp((double)remainderTicks / tileTicks, 0.0, 0.999999);

        return new FlashbackConveyorViewport(
            VisibleSlotCount: safeSlots,
            TileSeconds: tileSeconds,
            ViewportSpan: viewportSpan,
            RightBucketIndex: rightBucketIndex,
            SubTileShiftFraction: subTileShift,
            ValidStartPts: validStartPts,
            LatestPts: latestPts);
    }

    /// <summary>
    /// Maps a buffer-relative position (<c>0 .. filledDuration</c>) onto its exact normalized
    /// X fraction (<c>0 .. 1</c>) on a LIVE-right-anchored conveyor track of width <paramref name="displaySpan"/>.
    /// </summary>
    public static double PositionToTrackFraction(
        TimeSpan position,
        TimeSpan filledDuration,
        TimeSpan displaySpan)
    {
        if (displaySpan <= TimeSpan.Zero || filledDuration <= TimeSpan.Zero)
        {
            return 1.0;
        }

        var clampedPos = Math.Clamp(position.TotalSeconds, 0.0, filledDuration.TotalSeconds);
        var gapFromLive = filledDuration.TotalSeconds - clampedPos;
        return Math.Clamp(1.0 - (gapFromLive / displaySpan.TotalSeconds), 0.0, 1.0);
    }

    /// <summary>
    /// Inverse of <see cref="PositionToTrackFraction"/>: converts a track X fraction (<c>0 .. 1</c>)
    /// into a buffer-relative position (<c>0 .. filledDuration</c>), clamping clicks in the unrecorded
    /// left runway cleanly to <see cref="TimeSpan.Zero"/>.
    /// </summary>
    public static TimeSpan TrackFractionToPosition(
        double trackFraction,
        TimeSpan filledDuration,
        TimeSpan displaySpan)
    {
        if (displaySpan <= TimeSpan.Zero || filledDuration <= TimeSpan.Zero || !double.IsFinite(trackFraction))
        {
            return TimeSpan.Zero;
        }

        var clampedFraction = Math.Clamp(trackFraction, 0.0, 1.0);
        var gapFromLive = (1.0 - clampedFraction) * displaySpan.TotalSeconds;
        var positionSeconds = Math.Clamp(filledDuration.TotalSeconds - gapFromLive, 0.0, filledDuration.TotalSeconds);
        return TimeSpan.FromSeconds(positionSeconds);
    }

    /// <summary>
    /// Projects <c>VisibleSlotCount + 1</c> rolling-tape conveyor tiles keyed by absolute PTS
    /// bucket index. Once a bucket receives a thumbnail inside its fixed interval, that tile's
    /// frame remains locked for its entire glide across the timeline.
    /// </summary>
    public FlashbackConveyorTile[] ProjectConveyorSlots(FlashbackConveyorViewport viewport)
    {
        var columnCount = viewport.VisibleSlotCount + 1;
        var tiles = new FlashbackConveyorTile[columnCount];
        var tileTicks = Math.Max(1L, (long)Math.Round(viewport.TileSeconds * TimeSpan.TicksPerSecond));
        var validStartTicks = viewport.ValidStartPts.Ticks;
        var latestTicks = viewport.LatestPts.Ticks;

        lock (_sync)
        {
            var hasSamples = _samples.Count > 0 && latestTicks > validStartTicks;
            for (var i = 0; i < columnCount; i++)
            {
                var bucketIndex = viewport.RightBucketIndex - viewport.VisibleSlotCount + i;
                var bucketStartTicks = bucketIndex * tileTicks;
                var bucketEndTicks = (bucketIndex + 1) * tileTicks;

                if (!hasSamples || bucketIndex < 0 || bucketEndTicks <= validStartTicks || bucketStartTicks > latestTicks)
                {
                    tiles[i] = new FlashbackConveyorTile(i, bucketIndex, null);
                    continue;
                }

                var effectiveStart = Math.Max(bucketStartTicks, validStartTicks);
                var sample = FindStableBucketSampleLocked(effectiveStart, bucketEndTicks, tileTicks);
                tiles[i] = new FlashbackConveyorTile(i, bucketIndex, sample);
            }
        }

        return tiles;
    }

    public static IReadOnlyList<FlashbackTimeRulerTick> BuildTimeRulerTicks(
        TimeSpan filledDuration,
        double trackWidth)
    {
        if (!double.IsFinite(trackWidth) || trackWidth < 80 || filledDuration <= TimeSpan.FromSeconds(2))
        {
            return Array.Empty<FlashbackTimeRulerTick>();
        }

        var totalSeconds = filledDuration.TotalSeconds;
        var majorStepSeconds = ChooseMajorTickStepSeconds(totalSeconds, trackWidth);
        var minorStepSeconds = majorStepSeconds / 2.0;
        var ticks = new List<FlashbackTimeRulerTick>(32);

        // Place ticks backward from the live right edge (0s ago = 1.0) toward the oldest edge (0.0).
        if (minorStepSeconds >= 1.0)
        {
            for (var ago = minorStepSeconds; ago < totalSeconds; ago += minorStepSeconds)
            {
                var position = 1.0 - (ago / totalSeconds);
                if (position <= 0.02 || position >= 0.98)
                {
                    continue;
                }

                var isMajor = Math.Abs((ago / majorStepSeconds) - Math.Round(ago / majorStepSeconds)) < 0.01;
                string? label = isMajor && position > 0.06 && position < 0.92
                    ? FormatRelativeTickLabel(TimeSpan.FromSeconds(ago))
                    : null;
                ticks.Add(new FlashbackTimeRulerTick(position, label, isMajor));
            }
        }

        return ticks;
    }

    private static double ChooseMajorTickStepSeconds(double totalSeconds, double trackWidth)
    {
        // Aim for one labeled major tick roughly every 110px.
        var desiredMajorCount = Math.Max(2.0, trackWidth / 110.0);
        var rawStep = totalSeconds / desiredMajorCount;
        ReadOnlySpan<double> niceSteps = stackalloc double[] { 5, 10, 15, 30, 60, 120, 300, 600 };
        foreach (var step in niceSteps)
        {
            if (step >= rawStep)
            {
                return step;
            }
        }

        return 600;
    }

    private static string FormatRelativeTickLabel(TimeSpan ago)
    {
        var totalSeconds = (int)Math.Round(ago.TotalSeconds);
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        return minutes > 0
            ? $"-{minutes}:{seconds:D2}"
            : $"-{seconds}s";
    }

    private void PruneBeforeLocked(TimeSpan validStartPts)
    {
        if (_samples.Count <= 1)
        {
            return;
        }

        // Retain one anchor frame immediately preceding validStartPts so the leftmost
        // filmstrip slot stays filled until a newer frame crosses validStartPts.
        var removeCount = 0;
        while (removeCount + 1 < _samples.Count && _samples[removeCount + 1].Pts <= validStartPts)
        {
            removeCount++;
        }

        if (removeCount > 0)
        {
            _samples.RemoveRange(0, removeCount);
            _version++;
        }
    }

    private void ThinDenseInteriorSampleLocked()
    {
        // Preserve the oldest (index 0) and newest (index Count-1) anchors; drop the
        // interior sample whose removal leaves the smallest gap between its neighbors.
        if (_samples.Count <= 2)
        {
            return;
        }

        var bestIndex = 1;
        var smallestSpan = long.MaxValue;
        for (var i = 1; i < _samples.Count - 1; i++)
        {
            var span = _samples[i + 1].Pts.Ticks - _samples[i - 1].Pts.Ticks;
            if (span < smallestSpan)
            {
                smallestSpan = span;
                bestIndex = i;
            }
        }

        _samples.RemoveAt(bestIndex);
    }

    private FlashbackThumbnailSample? FindNearestSampleLocked(long targetTicks, long maxToleranceTicks)
    {
        var low = 0;
        var high = _samples.Count - 1;
        while (low <= high)
        {
            var mid = (low + high) >> 1;
            var midTicks = _samples[mid].Pts.Ticks;
            if (midTicks == targetTicks)
            {
                return _samples[mid];
            }

            if (midTicks < targetTicks)
            {
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        FlashbackThumbnailSample? candidate = null;
        var bestDistance = long.MaxValue;

        if (low < _samples.Count)
        {
            var dist = Math.Abs(_samples[low].Pts.Ticks - targetTicks);
            if (dist < bestDistance)
            {
                bestDistance = dist;
                candidate = _samples[low];
            }
        }

        if (high >= 0)
        {
            var dist = Math.Abs(_samples[high].Pts.Ticks - targetTicks);
            if (dist < bestDistance)
            {
                bestDistance = dist;
                candidate = _samples[high];
            }
        }

        return bestDistance <= maxToleranceTicks ? candidate : null;
    }

    /// <summary>
    /// Picks the earliest sample whose PTS falls inside [<paramref name="bucketStartTicks"/>, <paramref name="bucketEndTicks"/>).
    /// Because new samples always append at higher PTS, the earliest sample inside a bucket
    /// never changes once captured — keeping every gliding conveyor tile visually rock-steady.
    /// Falls back to the closest sample within one tile width for freshly opened buckets.
    /// </summary>
    private FlashbackThumbnailSample? FindStableBucketSampleLocked(
        long bucketStartTicks,
        long bucketEndTicks,
        long tileTicks)
    {
        // Binary search for the first sample with Pts >= bucketStartTicks.
        var low = 0;
        var high = _samples.Count;
        while (low < high)
        {
            var mid = (low + high) >> 1;
            if (_samples[mid].Pts.Ticks < bucketStartTicks)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        if (low < _samples.Count && _samples[low].Pts.Ticks < bucketEndTicks)
        {
            return _samples[low];
        }

        // If no sample landed strictly inside this bucket (e.g. brand-new leading bucket
        // or coarse capture cadence), fall back cleanly to the nearest sample within 1.5 tiles.
        var bucketMid = bucketStartTicks + ((bucketEndTicks - bucketStartTicks) / 2);
        return FindNearestSampleLocked(bucketMid, (long)(tileTicks * 1.5));
    }
}
