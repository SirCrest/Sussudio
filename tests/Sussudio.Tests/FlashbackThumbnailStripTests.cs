using System;
using System.Linq;
using Sussudio.Services.Flashback;
using Xunit;

namespace Sussudio.Tests;

public sealed class FlashbackThumbnailStripTests
{
    private static byte[] MakePixels(byte tag, int width = 4, int height = 2)
    {
        var buffer = new byte[width * height * 4];
        Array.Fill(buffer, tag);
        return buffer;
    }

    [Fact]
    public void SyncSession_ClearsSamplesWhenSessionChanges()
    {
        var store = new FlashbackThumbnailStripStore(maxSamples: 16);
        store.SyncSession("session-a", TimeSpan.Zero);
        store.AddSample("session-a", TimeSpan.FromSeconds(1), 4, 2, MakePixels(1));
        Assert.Equal(1, store.Count);

        store.SyncSession("session-a", TimeSpan.Zero);
        Assert.Equal(1, store.Count);

        store.SyncSession("session-b", TimeSpan.Zero);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void AddSample_PrunesOldSamplesWhilePreservingLeftAnchor()
    {
        var store = new FlashbackThumbnailStripStore(maxSamples: 16);
        store.SyncSession("s1", TimeSpan.Zero);

        for (var s = 0; s < 10; s++)
        {
            store.AddSample("s1", TimeSpan.FromSeconds(s * 2), 4, 2, MakePixels((byte)s));
        }

        // Valid window starts at 9s: samples at 0, 2, 4, 6 are before 9s, 8s is the left anchor.
        store.PruneBefore(TimeSpan.FromSeconds(9));
        var slots = store.ProjectSlots(4, TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(18));

        Assert.All(slots, slot => Assert.NotNull(slot.Sample));
        Assert.Equal(TimeSpan.FromSeconds(10), slots[0].Sample!.Pts);
        Assert.Equal(TimeSpan.FromSeconds(16), slots[^1].Sample!.Pts);
        // Anchored sample at 8s stays retained so a dense slot centered at 8.5s hits it directly.
        var anchoredSlots = store.ProjectSlots(10, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(18));
        Assert.Equal(TimeSpan.FromSeconds(8), anchoredSlots[0].Sample!.Pts);
    }

    [Fact]
    public void AddSample_EnforcesMaxCapacityWhileKeepingEndpoints()
    {
        var store = new FlashbackThumbnailStripStore(maxSamples: 8);
        store.SyncSession("s1", TimeSpan.Zero);

        for (var i = 0; i < 20; i++)
        {
            store.AddSample("s1", TimeSpan.FromSeconds(i * 5), 4, 2, MakePixels((byte)i));
        }

        Assert.Equal(8, store.Count);
        var slots = store.ProjectSlots(4, TimeSpan.Zero, TimeSpan.FromSeconds(95));
        Assert.All(slots, slot => Assert.NotNull(slot.Sample));
        Assert.True(slots[^1].Sample!.Pts >= TimeSpan.FromSeconds(75));
    }

    [Fact]
    public void ProjectSlots_ReturnsNullSamplesWhenStoreIsEmpty()
    {
        var store = new FlashbackThumbnailStripStore();
        var slots = store.ProjectSlots(6, TimeSpan.Zero, TimeSpan.FromSeconds(30));

        Assert.Equal(6, slots.Length);
        Assert.All(slots, slot => Assert.Null(slot.Sample));
    }

    [Fact]
    public void SyncSession_ClearsStaleThumbnailsWhenPtsResetsBackwardsWithinSameSession()
    {
        var store = new FlashbackThumbnailStripStore(maxSamples: 16);
        store.SyncSession("session-same", TimeSpan.Zero, TimeSpan.FromSeconds(10));
        store.AddSample("session-same", TimeSpan.FromSeconds(5), 4, 2, MakePixels(1));
        store.AddSample("session-same", TimeSpan.FromSeconds(10), 4, 2, MakePixels(2));
        Assert.Equal(2, store.Count);

        // Simulate codec/format reset or manual buffer purge that restarts PTS at 0 with the same SessionId.
        store.SyncSession("session-same", TimeSpan.Zero, TimeSpan.FromSeconds(2));
        Assert.Equal(0, store.Count);

        // New thumbnails after the reset must be accepted cleanly.
        store.AddSample("session-same", TimeSpan.FromSeconds(2), 4, 2, MakePixels(9));
        Assert.Equal(1, store.Count);
        var slots = store.ProjectSlots(4, TimeSpan.Zero, TimeSpan.FromSeconds(4));
        Assert.Equal(TimeSpan.FromSeconds(2), slots[2].Sample!.Pts);
        Assert.Equal(9, slots[2].Sample!.BgraPixels[0]);
    }

    [Fact]
    public void AddSample_ResetsStoreOnLargeBackwardsPtsJumpButIgnoresSubSecondJitter()
    {
        var store = new FlashbackThumbnailStripStore(maxSamples: 16);
        store.SyncSession("s1", TimeSpan.Zero);
        store.AddSample("s1", TimeSpan.FromSeconds(20), 4, 2, MakePixels(1));

        // Sub-second out-of-order jitter is ignored without discarding history.
        store.AddSample("s1", TimeSpan.FromSeconds(19.5), 4, 2, MakePixels(2));
        Assert.Equal(1, store.Count);
        Assert.Equal(1, store.ProjectSlots(1, TimeSpan.FromSeconds(18), TimeSpan.FromSeconds(22))[0].Sample!.BgraPixels[0]);

        // Backwards jump > 1s indicates encoder/buffer restart within same SessionId.
        store.AddSample("s1", TimeSpan.FromSeconds(1), 4, 2, MakePixels(7));
        Assert.Equal(1, store.Count);
        Assert.Equal(7, store.ProjectSlots(1, TimeSpan.Zero, TimeSpan.FromSeconds(2))[0].Sample!.BgraPixels[0]);
    }

    [Fact]
    public void ProjectSlots_SelectsNearestSampleAndRespectsToleranceOnLargeGaps()
    {
        var store = new FlashbackThumbnailStripStore(maxSamples: 16);
        store.SyncSession("s1", TimeSpan.Zero);
        store.AddSample("s1", TimeSpan.FromSeconds(5), 4, 2, MakePixels(10));
        store.AddSample("s1", TimeSpan.FromSeconds(95), 4, 2, MakePixels(20));

        // 100s span across 10 slots -> each slot is 10s wide, tolerance = max(20s, 6s) = 20s.
        // Slot 0 center = 5s (matches 5s), Slot 5 center = 55s (distance 40s > 20s -> null), Slot 9 center = 95s (matches 95s).
        var slots = store.ProjectSlots(10, TimeSpan.Zero, TimeSpan.FromSeconds(100));

        Assert.NotNull(slots[0].Sample);
        Assert.Equal(10, slots[0].Sample!.BgraPixels[0]);
        Assert.Null(slots[5].Sample);
        Assert.NotNull(slots[9].Sample);
        Assert.Equal(20, slots[9].Sample!.BgraPixels[0]);
    }

    [Theory]
    [InlineData(0, 56, 0)]
    [InlineData(200, 56, 4)]
    [InlineData(1000, 56, 10)]
    [InlineData(3000, 56, 24)]
    public void ComputeSlotCount_AdaptsToTrackDimensionsAndClampsBounds(double width, double height, int expected)
    {
        Assert.Equal(expected, FlashbackThumbnailStripStore.ComputeSlotCount(width, height));
    }

    [Fact]
    public void ComputeCaptureIntervalMs_ScalesWithFilledAndConfiguredDuration()
    {
        var earlyMs = FlashbackThumbnailStripStore.ComputeCaptureIntervalMs(
            TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5));
        var midMs = FlashbackThumbnailStripStore.ComputeCaptureIntervalMs(
            TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));
        var fiveMinMs = FlashbackThumbnailStripStore.ComputeCaptureIntervalMs(
            TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));
        var thirtyMinMs = FlashbackThumbnailStripStore.ComputeCaptureIntervalMs(
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30));

        Assert.Equal(750, earlyMs);
        Assert.Equal(1500, midMs);
        Assert.True(fiveMinMs > midMs);
        Assert.True(thirtyMinMs > fiveMinMs);
    }

    [Fact]
    public void BuildTimeRulerTicks_ProducesMajorTicksInOrderAndAvoidsEdgeCollisions()
    {
        var ticks = FlashbackThumbnailStripStore.BuildTimeRulerTicks(TimeSpan.FromMinutes(5), trackWidth: 960);

        Assert.NotEmpty(ticks);
        var majorTicks = ticks.Where(t => t.IsMajor).ToList();
        Assert.NotEmpty(majorTicks);
        foreach (var tick in majorTicks)
        {
            Assert.InRange(tick.PositionFraction, 0.02, 0.98);
            if (tick.PositionFraction > 0.06 && tick.PositionFraction < 0.92)
            {
                Assert.False(string.IsNullOrWhiteSpace(tick.Label));
            }
        }
    }

    [Fact]
    public void ConveyorViewport_LocksFixedTileCadenceWithinTiersAndFreezesBucketSamples()
    {
        var store = new FlashbackThumbnailStripStore(maxSamples: 64);
        store.SyncSession("s1", TimeSpan.Zero);

        // Capture frames at 0.5s, 2.5s, 4.5s, 6.5s, 8.5s.
        store.AddSample("s1", TimeSpan.FromSeconds(0.5), 4, 2, MakePixels(10));
        store.AddSample("s1", TimeSpan.FromSeconds(2.5), 4, 2, MakePixels(20));
        store.AddSample("s1", TimeSpan.FromSeconds(4.5), 4, 2, MakePixels(30));
        store.AddSample("s1", TimeSpan.FromSeconds(6.5), 4, 2, MakePixels(40));
        store.AddSample("s1", TimeSpan.FromSeconds(8.5), 4, 2, MakePixels(50));

        // 10 visible slots: 0..20s stays locked on 2s/tile (20s viewport).
        var vp1 = FlashbackThumbnailStripStore.ComputeConveyorViewport(10, TimeSpan.Zero, TimeSpan.FromSeconds(9));
        var vp2 = FlashbackThumbnailStripStore.ComputeConveyorViewport(10, TimeSpan.Zero, TimeSpan.FromSeconds(15));
        Assert.Equal(2.0, vp1.TileSeconds);
        Assert.Equal(2.0, vp2.TileSeconds);

        // Add newer frames at 10.5s, 12.5s, 14.5s and confirm bucket #1 (2s..4s) keeps pixel tag 20 forever.
        store.AddSample("s1", TimeSpan.FromSeconds(10.5), 4, 2, MakePixels(60));
        store.AddSample("s1", TimeSpan.FromSeconds(12.5), 4, 2, MakePixels(70));
        store.AddSample("s1", TimeSpan.FromSeconds(14.5), 4, 2, MakePixels(80));

        var tiles1 = store.ProjectConveyorSlots(vp1);
        var tiles2 = store.ProjectConveyorSlots(vp2);
        var bucket1Before = tiles1.Single(t => t.BucketIndex == 1).Sample!;
        var bucket1After = tiles2.Single(t => t.BucketIndex == 1).Sample!;

        Assert.Equal(20, bucket1Before.BgraPixels[0]);
        Assert.Equal(bucket1Before.SequenceId, bucket1After.SequenceId);
    }

    [Fact]
    public void ConveyorTrackFractionMapping_RoundTripsAndClampsUnrecordedRunway()
    {
        var filled = TimeSpan.FromSeconds(12);
        var displaySpan = TimeSpan.FromSeconds(24);

        // Filled tape occupies right half [0.5 .. 1.0].
        Assert.Equal(0.5, FlashbackThumbnailStripStore.PositionToTrackFraction(TimeSpan.Zero, filled, displaySpan), 5);
        Assert.Equal(0.75, FlashbackThumbnailStripStore.PositionToTrackFraction(TimeSpan.FromSeconds(6), filled, displaySpan), 5);
        Assert.Equal(1.0, FlashbackThumbnailStripStore.PositionToTrackFraction(filled, filled, displaySpan), 5);

        // Inverse mapping round-trips inside filled tape and clamps left runway clicks to 0:00.
        Assert.Equal(TimeSpan.Zero, FlashbackThumbnailStripStore.TrackFractionToPosition(0.1, filled, displaySpan));
        Assert.Equal(TimeSpan.FromSeconds(6), FlashbackThumbnailStripStore.TrackFractionToPosition(0.75, filled, displaySpan));
        Assert.Equal(filled, FlashbackThumbnailStripStore.TrackFractionToPosition(1.0, filled, displaySpan));
    }
}
