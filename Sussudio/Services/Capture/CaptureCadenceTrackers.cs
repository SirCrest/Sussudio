using System;
using System.Buffers;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Sussudio.Services.Runtime;

namespace Sussudio.Services.Capture;

// Samples luma from rendered frames to estimate what the viewer actually sees.
// This detects repeated visual output even when source frames keep arriving,
// which is why it complements source-reader and renderer-submit counters.
internal sealed class VisualCadenceTracker
{
    private const int DefaultSampleColumns = 640;
    private const int DefaultSampleRows = 360;
    private const int WindowSize = 720;

    private readonly object _sync = new();
    private readonly int _sampleColumns;
    private readonly int _sampleRows;
    private readonly int _sampleSize;
    private readonly double _cropLeft;
    private readonly double _cropTop;
    private readonly double _cropWidth;
    private readonly double _cropHeight;
    private byte[] _lastSample;
    private byte[] _currentSample;
    private readonly double[] _outputIntervalsMs = new double[WindowSize];
    private readonly double[] _changeIntervalsMs = new double[WindowSize];
    private readonly double[] _deltaWindow = new double[WindowSize];

    private int _outputIntervalCount;
    private int _outputIntervalIndex;
    private int _changeIntervalCount;
    private int _changeIntervalIndex;
    private int _deltaCount;
    private int _deltaIndex;
    private bool _hasLastSample;
    private long _lastOutputTick;
    private long _lastChangeTick;
    private long _sampleCount;
    private long _changedFrameCount;
    private long _repeatFrameCount;
    private long _currentRepeatRun;
    private long _longestRepeatRun;
    private double _lastDelta;
    private int _lastSampleLength;
    private int _lastBytesPerLuma;

    public readonly record struct Metrics(
        int SampleCount,
        long ChangedFrameCount,
        long RepeatFrameCount,
        long LongestRepeatRun,
        double OutputObservedFps,
        double ChangeObservedFps,
        double RepeatFramePercent,
        double LastDelta,
        double AverageDelta,
        double P95Delta,
        double MotionScore,
        string MotionConfidence,
        double[] RecentOutputIntervalsMs,
        double[] RecentChangeIntervalsMs);

    public static Metrics Empty { get; } = new(
        SampleCount: 0,
        ChangedFrameCount: 0,
        RepeatFrameCount: 0,
        LongestRepeatRun: 0,
        OutputObservedFps: 0,
        ChangeObservedFps: 0,
        RepeatFramePercent: 0,
        LastDelta: 0,
        AverageDelta: 0,
        P95Delta: 0,
        MotionScore: 0,
        MotionConfidence: "NoSamples",
        RecentOutputIntervalsMs: Array.Empty<double>(),
        RecentChangeIntervalsMs: Array.Empty<double>());

    private readonly record struct LumaSample(int Length, double ChangedPixels);

    public VisualCadenceTracker(
        int sampleColumns = DefaultSampleColumns,
        int sampleRows = DefaultSampleRows,
        double cropLeft = 0,
        double cropTop = 0,
        double cropWidth = 1,
        double cropHeight = 1)
    {
        _sampleColumns = Math.Max(1, sampleColumns);
        _sampleRows = Math.Max(1, sampleRows);
        _sampleSize = _sampleColumns * _sampleRows;
        _cropLeft = Math.Clamp(cropLeft, 0, 0.999);
        _cropTop = Math.Clamp(cropTop, 0, 0.999);
        _cropWidth = Math.Clamp(cropWidth, 0.001, 1.0 - _cropLeft);
        _cropHeight = Math.Clamp(cropHeight, 0.001, 1.0 - _cropTop);
        _lastSample = new byte[_sampleSize * 2];
        _currentSample = new byte[_sampleSize * 2];
    }

    public void Reset()
    {
        lock (_sync)
        {
            Array.Clear(_lastSample, 0, _lastSample.Length);
            Array.Clear(_currentSample, 0, _currentSample.Length);
            Array.Clear(_outputIntervalsMs, 0, _outputIntervalsMs.Length);
            Array.Clear(_changeIntervalsMs, 0, _changeIntervalsMs.Length);
            Array.Clear(_deltaWindow, 0, _deltaWindow.Length);
            _outputIntervalCount = 0;
            _outputIntervalIndex = 0;
            _changeIntervalCount = 0;
            _changeIntervalIndex = 0;
            _deltaCount = 0;
            _deltaIndex = 0;
            _hasLastSample = false;
            _lastOutputTick = 0;
            _lastChangeTick = 0;
            _sampleCount = 0;
            _changedFrameCount = 0;
            _repeatFrameCount = 0;
            _currentRepeatRun = 0;
            _longestRepeatRun = 0;
            _lastDelta = 0;
            _lastSampleLength = 0;
            _lastBytesPerLuma = 0;
        }
    }

    public void RecordFrame(
        ReadOnlySpan<byte> frame,
        int width,
        int height,
        PooledVideoPixelFormat pixelFormat,
        long timestampTick = 0)
    {
        if (frame.IsEmpty || width <= 0 || height <= 0)
        {
            return;
        }

        var bytesPerLuma = pixelFormat == PooledVideoPixelFormat.P010 ? 2 : 1;
        var requiredLumaBytes = width * height * bytesPerLuma;
        if (requiredLumaBytes <= 0 || frame.Length < requiredLumaBytes)
        {
            if (frame.Length >= width * height)
            {
                bytesPerLuma = 1;
                requiredLumaBytes = width * height;
            }
            else
            {
                return;
            }
        }

        var nowTick = timestampTick > 0 ? timestampTick : Stopwatch.GetTimestamp();
        lock (_sync)
        {
            var sample = SampleLumaAndCompare(frame, width, height, bytesPerLuma, _currentSample, _hasLastSample ? _lastSample : null);
            var sampleLength = sample.Length;
            if (sampleLength <= 0)
            {
                return;
            }

            if (_lastOutputTick > 0)
            {
                AddTimingSample(_outputIntervalsMs, ref _outputIntervalCount, ref _outputIntervalIndex, ElapsedMs(_lastOutputTick, nowTick));
            }

            _lastOutputTick = nowTick;
            _sampleCount++;

            if (!_hasLastSample)
            {
                PromoteCurrentSample(sampleLength, bytesPerLuma);
                _hasLastSample = true;
                _changedFrameCount++;
                _lastChangeTick = nowTick;
                return;
            }

            var sampleShapeChanged = sampleLength != _lastSampleLength || bytesPerLuma != _lastBytesPerLuma;
            var delta = sampleShapeChanged
                ? Math.Max(
                    sampleLength / Math.Max(1, bytesPerLuma),
                    _lastSampleLength / Math.Max(1, _lastBytesPerLuma))
                : sample.ChangedPixels;
            _lastDelta = delta;
            AddValueSample(_deltaWindow, ref _deltaCount, ref _deltaIndex, delta);

            if (delta > 0)
            {
                if (_lastChangeTick > 0)
                {
                    AddTimingSample(_changeIntervalsMs, ref _changeIntervalCount, ref _changeIntervalIndex, ElapsedMs(_lastChangeTick, nowTick));
                }

                _lastChangeTick = nowTick;
                _changedFrameCount++;
                _currentRepeatRun = 0;
                PromoteCurrentSample(sampleLength, bytesPerLuma);
                return;
            }

            _repeatFrameCount++;
            _currentRepeatRun++;
            if (_currentRepeatRun > _longestRepeatRun)
            {
                _longestRepeatRun = _currentRepeatRun;
            }
        }
    }

    public Metrics GetMetrics(int maxRecentIntervals = 180)
    {
        long sampleCount;
        long changedFrameCount;
        long repeatFrameCount;
        long longestRepeatRun;
        double lastDelta;
        double[] outputIntervals;
        double[] changeIntervals;
        double[]? deltaScratch = null;
        int deltaCount;

        lock (_sync)
        {
            if (_sampleCount <= 0)
            {
                return Empty;
            }

            sampleCount = _sampleCount;
            changedFrameCount = _changedFrameCount;
            repeatFrameCount = _repeatFrameCount;
            longestRepeatRun = _longestRepeatRun;
            lastDelta = _lastDelta;
            outputIntervals = RingBufferHelpers.Copy(_outputIntervalsMs, _outputIntervalCount, _outputIntervalIndex, maxRecentIntervals);
            changeIntervals = RingBufferHelpers.Copy(_changeIntervalsMs, _changeIntervalCount, _changeIntervalIndex, maxRecentIntervals);
            deltaCount = _deltaCount;
            if (deltaCount > 0)
            {
                deltaScratch = ArrayPool<double>.Shared.Rent(deltaCount);
                RingBufferHelpers.CopyNewest(_deltaWindow, deltaCount, _deltaIndex, deltaScratch.AsSpan(0, deltaCount));
            }
        }

        (double Average, double P95) deltaStats;
        if (deltaScratch != null)
        {
            try
            {
                deltaStats = ComputeStatsInPlace(deltaScratch.AsSpan(0, deltaCount));
            }
            finally
            {
                ArrayPool<double>.Shared.Return(deltaScratch);
            }
        }
        else
        {
            deltaStats = (0, 0);
        }

        var outputAvg = ComputeAverage(outputIntervals);
        var changeAvg = ComputeAverage(changeIntervals);
        var repeatPercent = sampleCount > 1
            ? repeatFrameCount * 100.0 / Math.Max(1, sampleCount - 1)
            : 0;
        var motionScore = Math.Clamp(deltaStats.Average / Math.Max(1, _sampleSize) * 100.0, 0.0, 100.0);
        var motionConfidence = ResolveMotionConfidence(sampleCount, deltaStats.Average, repeatPercent, changeIntervals.Length);

        return new Metrics(
            SampleCount: (int)Math.Min(int.MaxValue, sampleCount),
            ChangedFrameCount: changedFrameCount,
            RepeatFrameCount: repeatFrameCount,
            LongestRepeatRun: longestRepeatRun,
            OutputObservedFps: outputAvg > 0 ? 1000.0 / outputAvg : 0,
            ChangeObservedFps: changeAvg > 0 ? 1000.0 / changeAvg : 0,
            RepeatFramePercent: repeatPercent,
            LastDelta: lastDelta,
            AverageDelta: deltaStats.Average,
            P95Delta: deltaStats.P95,
            MotionScore: motionScore,
            MotionConfidence: motionConfidence,
            RecentOutputIntervalsMs: outputIntervals,
            RecentChangeIntervalsMs: changeIntervals);
    }

    private LumaSample SampleLumaAndCompare(
        ReadOnlySpan<byte> frame,
        int width,
        int height,
        int bytesPerLuma,
        byte[] destination,
        byte[]? previous)
    {
        var cropX = Math.Clamp((int)Math.Round(width * _cropLeft), 0, Math.Max(0, width - 1));
        var cropY = Math.Clamp((int)Math.Round(height * _cropTop), 0, Math.Max(0, height - 1));
        var cropWidth = Math.Clamp((int)Math.Round(width * _cropWidth), 1, width - cropX);
        var cropHeight = Math.Clamp((int)Math.Round(height * _cropHeight), 1, height - cropY);
        var sampleWidth = Math.Min(_sampleColumns, cropWidth);
        var sampleHeight = Math.Min(_sampleRows, cropHeight);
        var sampleX = cropX + Math.Max(0, (cropWidth - sampleWidth) / 2);
        var sampleY = cropY + Math.Max(0, (cropHeight - sampleHeight) / 2);

        var rowCopyBytes = sampleWidth * bytesPerLuma;
        var rowStrideBytes = width * bytesPerLuma;
        var colOffsetBytes = sampleX * bytesPerLuma;
        var totalBytes = sampleHeight * rowCopyBytes;
        var destSpan = destination.AsSpan(0, totalBytes);
        var comparePrevious = previous != null && previous.Length >= totalBytes;
        var prevSpan = comparePrevious ? previous!.AsSpan(0, totalBytes) : ReadOnlySpan<byte>.Empty;

        var changed = 0;
        var destOffset = 0;
        for (var row = 0; row < sampleHeight; row++)
        {
            var srcRow = frame.Slice(((sampleY + row) * rowStrideBytes) + colOffsetBytes, rowCopyBytes);
            srcRow.CopyTo(destSpan.Slice(destOffset, rowCopyBytes));
            if (comparePrevious)
            {
                var prevRow = prevSpan.Slice(destOffset, rowCopyBytes);
                changed += bytesPerLuma == 2
                    ? CountChangedUInt16Pixels(srcRow, prevRow)
                    : CountChangedBytePixels(srcRow, prevRow);
            }

            destOffset += rowCopyBytes;
        }

        return new LumaSample(totalBytes, changed);
    }

    private static int CountChangedBytePixels(ReadOnlySpan<byte> current, ReadOnlySpan<byte> previous)
    {
        var length = current.Length;
        var changed = 0;
        var i = 0;
        ref var aRef = ref MemoryMarshal.GetReference(current);
        ref var bRef = ref MemoryMarshal.GetReference(previous);

        if (Vector256.IsHardwareAccelerated && length >= Vector256<byte>.Count)
        {
            var vecEnd = length - (length % Vector256<byte>.Count);
            for (; i < vecEnd; i += Vector256<byte>.Count)
            {
                var va = Vector256.LoadUnsafe(ref aRef, (nuint)i);
                var vb = Vector256.LoadUnsafe(ref bRef, (nuint)i);
                var eqMask = Vector256.Equals(va, vb).ExtractMostSignificantBits();
                changed += BitOperations.PopCount(~eqMask);
            }
        }
        else if (Vector128.IsHardwareAccelerated && length >= Vector128<byte>.Count)
        {
            var vecEnd = length - (length % Vector128<byte>.Count);
            for (; i < vecEnd; i += Vector128<byte>.Count)
            {
                var va = Vector128.LoadUnsafe(ref aRef, (nuint)i);
                var vb = Vector128.LoadUnsafe(ref bRef, (nuint)i);
                var eqMask = Vector128.Equals(va, vb).ExtractMostSignificantBits();
                changed += BitOperations.PopCount((~eqMask) & 0xFFFFu);
            }
        }

        for (; i < length; i++)
        {
            if (current[i] != previous[i])
            {
                changed++;
            }
        }

        return changed;
    }

    private static int CountChangedUInt16Pixels(ReadOnlySpan<byte> current, ReadOnlySpan<byte> previous)
    {
        var curPixels = MemoryMarshal.Cast<byte, ushort>(current);
        var prevPixels = MemoryMarshal.Cast<byte, ushort>(previous);
        var count = curPixels.Length;
        var changed = 0;
        var i = 0;
        ref var aRef = ref MemoryMarshal.GetReference(curPixels);
        ref var bRef = ref MemoryMarshal.GetReference(prevPixels);

        if (Vector256.IsHardwareAccelerated && count >= Vector256<ushort>.Count)
        {
            var vecEnd = count - (count % Vector256<ushort>.Count);
            for (; i < vecEnd; i += Vector256<ushort>.Count)
            {
                var va = Vector256.LoadUnsafe(ref aRef, (nuint)i);
                var vb = Vector256.LoadUnsafe(ref bRef, (nuint)i);
                var eqMask = Vector256.Equals(va, vb).AsByte().ExtractMostSignificantBits();
                changed += BitOperations.PopCount(~eqMask) >> 1;
            }
        }
        else if (Vector128.IsHardwareAccelerated && count >= Vector128<ushort>.Count)
        {
            var vecEnd = count - (count % Vector128<ushort>.Count);
            for (; i < vecEnd; i += Vector128<ushort>.Count)
            {
                var va = Vector128.LoadUnsafe(ref aRef, (nuint)i);
                var vb = Vector128.LoadUnsafe(ref bRef, (nuint)i);
                var eqMask = Vector128.Equals(va, vb).AsByte().ExtractMostSignificantBits();
                changed += BitOperations.PopCount((~eqMask) & 0xFFFFu) >> 1;
            }
        }

        for (; i < count; i++)
        {
            if (curPixels[i] != prevPixels[i])
            {
                changed++;
            }
        }

        return changed;
    }

    private void PromoteCurrentSample(int sampleLength, int bytesPerLuma)
    {
        var oldLast = _lastSample;
        _lastSample = _currentSample;
        _currentSample = oldLast;
        _lastSampleLength = sampleLength;
        _lastBytesPerLuma = bytesPerLuma;
    }

    private static void AddTimingSample(double[] window, ref int count, ref int index, double value)
    {
        if (!double.IsFinite(value) || value < 0 || value > 5000)
        {
            return;
        }

        RingBufferHelpers.Add(window, ref count, ref index, value);
    }

    private static void AddValueSample(double[] window, ref int count, ref int index, double value)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            return;
        }

        RingBufferHelpers.Add(window, ref count, ref index, value);
    }

    private static double ComputeAverage(double[] values)
    {
        if (values.Length == 0)
        {
            return 0;
        }

        var sum = 0.0;
        for (var i = 0; i < values.Length; i++)
        {
            sum += values[i];
        }

        return sum / values.Length;
    }

    private static (double Average, double P95) ComputeStatsInPlace(Span<double> values)
    {
        if (values.IsEmpty)
        {
            return (0, 0);
        }

        var sum = 0.0;
        for (var i = 0; i < values.Length; i++)
        {
            sum += values[i];
        }

        values.Sort();
        return (sum / values.Length, PercentileHelpers.FromSorted(values, 0.95));
    }

    private static string ResolveMotionConfidence(long samples, double averageDelta, double repeatPercent, int changeIntervalCount)
    {
        if (samples < 8)
        {
            return "WarmingUp";
        }

        if (changeIntervalCount < 4 || averageDelta <= 0 || repeatPercent > 90)
        {
            return "LowMotion";
        }

        if (averageDelta >= 1024 && repeatPercent < 35)
        {
            return "HighMotion";
        }

        return "ModerateMotion";
    }

    private static double ElapsedMs(long startTick, long endTick)
        => (endTick - startTick) * 1000.0 / Stopwatch.Frequency;
}
