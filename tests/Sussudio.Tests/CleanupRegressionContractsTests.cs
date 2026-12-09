using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Xunit;

namespace Sussudio.Tests;

public sealed class CleanupRegressionContractsTests
{
    private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private delegate int SpanCompareDelegate(ReadOnlySpan<byte> current, ReadOnlySpan<byte> previous);
    private unsafe delegate void ShiftLeft6RowDelegate(ushort* src, ushort* dest, int count);
    private unsafe delegate void InterleaveUvRowP010Delegate(ushort* uRow, ushort* vRow, ushort* dest, int halfW);
    private delegate bool TryEnqueueRawSpanDelegate(ReadOnlySpan<byte> data, int expectedSize);

    private readonly Assembly _assembly = SussudioAssembly.Load();

    [Fact]
    public void MfInterop_ImfActivateAndImfMediaType_FlattenAttributesToSlot33()
    {
        var mfAttributes = RequireType("Sussudio.Services.Capture.IMFAttributes");
        var attrMethods = mfAttributes
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .OrderBy(m => m.MetadataToken)
            .ToArray();
        Assert.Equal(30, attrMethods.Length);

        AssertFlattenedComVtable(
            RequireType("Sussudio.Services.Capture.IMFActivate"),
            attrMethods,
            expectedMethodAtSlot33: "ActivateObject");

        AssertFlattenedComVtable(
            RequireType("Sussudio.Services.Capture.IMFMediaType"),
            attrMethods,
            expectedMethodAtSlot33: "GetMajorType");
    }

    private static void AssertFlattenedComVtable(
        Type comInterface,
        MethodInfo[] attrMethods,
        string expectedMethodAtSlot33)
    {
        Assert.Empty(comInterface.GetInterfaces());
        var declared = comInterface
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .OrderBy(m => m.MetadataToken)
            .ToArray();

        Assert.True(declared.Length > attrMethods.Length, $"{comInterface.Name} must declare IMFAttributes + derived methods.");
        for (var i = 0; i < attrMethods.Length; i++)
        {
            var actualName = declared[i].Name.StartsWith("_Attr_", StringComparison.Ordinal)
                ? declared[i].Name["_Attr_".Length..]
                : declared[i].Name;
            Assert.Equal(attrMethods[i].Name, actualName);
            if (!declared[i].Name.StartsWith("_Attr_", StringComparison.Ordinal))
            {
                Assert.Equal(attrMethods[i].GetParameters().Length, declared[i].GetParameters().Length);
            }
        }

        // IUnknown occupies slots 0..2, IMFAttributes occupies slots 3..32, first derived method is slot 33 (index 30).
        Assert.Equal(expectedMethodAtSlot33, declared[30].Name);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(65)]
    [InlineData(640)]
    public void VisualCadenceTracker_SimdByteAndUInt16Compare_MatchesScalarReference(int pixelCount)
    {
        var trackerType = RequireType("Sussudio.Services.Capture.VisualCadenceTracker");
        var countBytes = trackerType.GetMethod("CountChangedBytePixels", AnyStatic)!
            .CreateDelegate<SpanCompareDelegate>();
        var countUInt16 = trackerType.GetMethod("CountChangedUInt16Pixels", AnyStatic)!
            .CreateDelegate<SpanCompareDelegate>();

        var rng = new Random(1337 + pixelCount);
        var a8 = new byte[pixelCount];
        var b8 = new byte[pixelCount];
        rng.NextBytes(a8);
        Array.Copy(a8, b8, pixelCount);

        // Identical buffers -> 0 changes.
        Assert.Equal(0, countBytes(a8, b8));

        // Mutate deterministic pattern including first, middle, and tail elements.
        var expected8 = 0;
        for (var i = 0; i < pixelCount; i++)
        {
            if (i == 0 || i == pixelCount - 1 || (i % 5 == 0))
            {
                b8[i] ^= 0x5A;
                expected8++;
            }
        }
        Assert.Equal(expected8, countBytes(a8, b8));

        // 16-bit P010 luma pixels: changing low byte only, high byte only, or both each count as 1 pixel.
        var a16 = new byte[pixelCount * 2];
        var b16 = new byte[pixelCount * 2];
        rng.NextBytes(a16);
        Array.Copy(a16, b16, a16.Length);
        Assert.Equal(0, countUInt16(a16, b16));

        var expected16 = 0;
        for (var p = 0; p < pixelCount; p++)
        {
            var mode = p % 4;
            if (mode == 0)
            {
                b16[p * 2] ^= 0x01; // low byte only
                expected16++;
            }
            else if (mode == 1)
            {
                b16[(p * 2) + 1] ^= 0x80; // high byte only
                expected16++;
            }
            else if (mode == 2)
            {
                b16[p * 2] ^= 0xFF;
                b16[(p * 2) + 1] ^= 0xFF; // both bytes -> still 1 changed pixel
                expected16++;
            }
        }
        Assert.Equal(expected16, countUInt16(a16, b16));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(65)]
    public unsafe void FlashbackDecoder_P010SimdRowHelpers_MatchScalarReference(int count)
    {
        var decoderType = RequireType("Sussudio.Services.Flashback.FlashbackDecoder");
        var shiftRow = decoderType.GetMethod("ShiftLeft6RowUInt16", AnyStatic)!
            .CreateDelegate<ShiftLeft6RowDelegate>();
        var interleaveUv = decoderType.GetMethod("InterleaveUvRowP010", AnyStatic)!
            .CreateDelegate<InterleaveUvRowP010Delegate>();

        var srcY = new ushort[count];
        var dstY = new ushort[count];
        var srcU = new ushort[count];
        var srcV = new ushort[count];
        var dstUv = new ushort[count * 2];

        for (var i = 0; i < count; i++)
        {
            srcY[i] = (ushort)((i * 37 + 13) & 0x03FF);
            srcU[i] = (ushort)((i * 53 + 7) & 0x03FF);
            srcV[i] = (ushort)((i * 71 + 19) & 0x03FF);
        }

        fixed (ushort* pSrcY = srcY)
        fixed (ushort* pDstY = dstY)
        fixed (ushort* pSrcU = srcU)
        fixed (ushort* pSrcV = srcV)
        fixed (ushort* pDstUv = dstUv)
        {
            shiftRow(pSrcY, pDstY, count);
            interleaveUv(pSrcU, pSrcV, pDstUv, count);
        }

        for (var i = 0; i < count; i++)
        {
            Assert.Equal((ushort)(srcY[i] << 6), dstY[i]);
            Assert.Equal((ushort)(srcU[i] << 6), dstUv[i * 2]);
            Assert.Equal((ushort)(srcV[i] << 6), dstUv[(i * 2) + 1]);
        }
    }

    [Theory]
    [InlineData(44_100, 441, 10)]
    [InlineData(44_100, 220, 12)]
    [InlineData(96_000, 960, 8)]
    [InlineData(96_000, 479, 10)] // odd input packet size
    public void WasapiAudioCapture_ContinuousResampler_PreservesSinePhaseAcrossPacketBoundaries(
        int inputSampleRate,
        int packetFrames,
        int packetCount)
    {
        var captureType = RequireType("Sussudio.Services.Audio.WasapiAudioCapture");
        var capture = Activator.CreateInstance(captureType, nonPublic: true)!;
        var formatType = RequireType("Sussudio.Services.Audio.WasapiAudioFormat");
        var sampleTypeEnum = RequireType("Sussudio.Services.Audio.WasapiSampleType");
        var float32Value = Enum.Parse(sampleTypeEnum, "Float32");
        var format = Activator.CreateInstance(
            formatType,
            inputSampleRate,
            2,
            32,
            32,
            8,
            0x3u,
            float32Value)!;

        captureType.GetField("_captureFormat", AnyInstance)!.SetValue(capture, format);
        captureType.GetField("_fastPathCopy", AnyInstance)!.SetValue(capture, false);

        var convertMethod = captureType.GetMethod("ConvertToOutputFormat", AnyInstance)!;
        var convertedPacketType = captureType.GetNestedType("ConvertedAudioPacket", BindingFlags.NonPublic)!;
        var bufferField = convertedPacketType.GetProperty("Buffer")!;
        var lengthField = convertedPacketType.GetProperty("Length")!;
        var isPooledField = convertedPacketType.GetProperty("IsPooled")!;

        const double freqHz = 440.0;
        var allLeft = new List<float>(packetFrames * packetCount * 2);
        var inputCursor = 0;

        for (var p = 0; p < packetCount; p++)
        {
            var packetSamples = new float[packetFrames * 2];
            for (var f = 0; f < packetFrames; f++)
            {
                var sample = (float)Math.Sin(2.0 * Math.PI * freqHz * inputCursor / inputSampleRate);
                packetSamples[f * 2] = sample;
                packetSamples[(f * 2) + 1] = -sample;
                inputCursor++;
            }

            var handle = GCHandle.Alloc(packetSamples, GCHandleType.Pinned);
            try
            {
                var result = convertMethod.Invoke(capture, new object[] { handle.AddrOfPinnedObject(), packetFrames, false })!;
                var buf = (byte[]?)bufferField.GetValue(result);
                var len = (int)lengthField.GetValue(result)!;
                var isPooled = (bool)isPooledField.GetValue(result)!;
                if (buf != null && len > 0)
                {
                    try
                    {
                        var floats = MemoryMarshal.Cast<byte, float>(buf.AsSpan(0, len));
                        for (var i = 0; i < floats.Length; i += 2)
                        {
                            allLeft.Add(floats[i]);
                            Assert.Equal(-floats[i], floats[i + 1], precision: 5);
                        }
                    }
                    finally
                    {
                        if (isPooled)
                        {
                            ArrayPool<byte>.Shared.Return(buf);
                        }
                    }
                }
            }
            finally
            {
                handle.Free();
            }
        }

        // Expected max step between adjacent 48 kHz samples of a 440 Hz unit sine is 2*pi*440/48000 ~= 0.0576.
        // A broken per-packet resampler produces jumps >> 0.15 at every packet boundary.
        var maxExpectedDelta = (2.0 * Math.PI * freqHz / 48_000.0) * 1.15;
        Assert.True(allLeft.Count > 500, $"Expected > 500 resampled frames, got {allLeft.Count}.");
        for (var i = 2; i < allLeft.Count; i++)
        {
            var delta = Math.Abs(allLeft[i] - allLeft[i - 1]);
            Assert.True(
                delta <= maxExpectedDelta,
                $"Phase discontinuity at output frame {i} (rate={inputSampleRate}, pkt={packetFrames}): delta={delta:F5} > {maxExpectedDelta:F5}");
        }
    }

    [Fact]
    public void RecordingSinks_RejectCpuFramesWhenGpuEncodingIsActive()
    {
        var payload = new byte[64];

        // LibAvRecordingSink
        var libAvSinkType = RequireType("Sussudio.Services.Recording.LibAvRecordingSink");
        var libAvSink = Activator.CreateInstance(libAvSinkType)!;
        try
        {
            var videoPacketType = libAvSinkType.GetNestedType("VideoFramePacket", BindingFlags.NonPublic)!;
            var channel = CreateUnboundedChannel(videoPacketType);
            libAvSinkType.GetField("_videoQueue", AnyInstance)!.SetValue(libAvSink, channel);
            libAvSinkType.GetField("_started", AnyInstance)!.SetValue(libAvSink, true);
            libAvSinkType.GetField("_gpuEncodingEnabled", AnyInstance)!.SetValue(libAvSink, true);

            var enqueueSpan = libAvSinkType.GetMethod(
                "TryEnqueueRawVideoFrame",
                AnyInstance,
                binder: null,
                new[] { typeof(ReadOnlySpan<byte>), typeof(int) },
                modifiers: null)!.CreateDelegate<TryEnqueueRawSpanDelegate>(libAvSink);

            Assert.False(enqueueSpan(payload, payload.Length));
            Assert.Equal(1L, (long)libAvSinkType.GetField("_videoDropsGpuModeMismatch", AnyInstance)!.GetValue(libAvSink)!);
            Assert.Equal(0L, (long)libAvSinkType.GetField("_videoDropsQueueSaturated", AnyInstance)!.GetValue(libAvSink)!);
        }
        finally
        {
            ((IDisposable)libAvSink).Dispose();
        }

        // FlashbackEncoderSink
        var flashbackSinkType = RequireType("Sussudio.Services.Flashback.FlashbackEncoderSink");
        var bufferManagerType = RequireType("Sussudio.Services.Flashback.FlashbackBufferManager");
        var bufferManagerStub = RuntimeHelpers.GetUninitializedObject(bufferManagerType);
        var flashbackSink = Activator.CreateInstance(flashbackSinkType, bufferManagerStub)!;
        try
        {
            var videoPacketType = flashbackSinkType.GetNestedType("VideoFramePacket", BindingFlags.NonPublic)!;
            var channel = CreateUnboundedChannel(videoPacketType);
            flashbackSinkType.GetField("_videoQueue", AnyInstance)!.SetValue(flashbackSink, channel);
            flashbackSinkType.GetField("_started", AnyInstance)!.SetValue(flashbackSink, true);
            flashbackSinkType.GetField("_gpuEncodingEnabled", AnyInstance)!.SetValue(flashbackSink, true);

            var enqueueSpan = flashbackSinkType.GetMethod(
                "TryEnqueueRawVideoFrame",
                AnyInstance,
                binder: null,
                new[] { typeof(ReadOnlySpan<byte>), typeof(int) },
                modifiers: null)!.CreateDelegate<TryEnqueueRawSpanDelegate>(flashbackSink);

            Assert.False(enqueueSpan(payload, payload.Length));
            var lastRejectReason = (string?)flashbackSinkType.GetField("_lastVideoQueueRejectReason", AnyInstance)!.GetValue(flashbackSink);
            Assert.Equal("gpu_encoding_active", lastRejectReason);
        }
        finally
        {
            ((IDisposable)flashbackSink).Dispose();
        }
    }

    [Fact]
    public void FlashbackExporter_ZeroBasedFmp4Segment_ResolvesLocalTimestampOrigin()
    {
        var exporterType = RequireType("Sussudio.Services.Flashback.FlashbackExporter");
        var resolveOrigin = exporterType.GetMethod("ResolveSegmentTimestampOriginUs", AnyStatic)!;

        // Zero-based fMP4 (AV1) rotated segment: session start is 60.483s, file packets start at 0.
        Assert.Equal(0L, (long)resolveOrigin.Invoke(null, new object?[] { true, 60_483_000L, 0L, true })!);
        // Short fMP4 rotation (500ms) with file packets starting at 0 still resolves local origin.
        Assert.Equal(0L, (long)resolveOrigin.Invoke(null, new object?[] { true, 500_000L, 0L, true })!);
        // Negative audio priming in a zero-based fMP4 clamps origin to 0 so video frame 0 maps to StartPts.
        Assert.Equal(0L, (long)resolveOrigin.Invoke(null, new object?[] { true, 15_641_000L, -21_333L, true })!);
        // Absolute-PTS MPEG-TS rotated segment with delayed tail packets keeps SegmentTimelineStartUs.
        Assert.Equal(165_700_000L, (long)resolveOrigin.Invoke(null, new object?[] { true, 165_700_000L, 165_630_667L, false })!);
        // Synthetic MP4 carrying absolute session timestamps still keeps SegmentTimelineStartUs.
        Assert.Equal(60_483_000L, (long)resolveOrigin.Invoke(null, new object?[] { true, 60_483_000L, 60_483_000L, true })!);
        // When segment timeline is disabled, always uses discovered MinBaseUs.
        Assert.Equal(12_345L, (long)resolveOrigin.Invoke(null, new object?[] { false, 60_483_000L, 12_345L, true })!);
    }

    [Fact]
    public void FlashbackDecoder_ResolveSegmentPtsOffset_TranslatesZeroBasedFmp4Only()
    {
        var decoderType = RequireType("Sussudio.Services.Flashback.FlashbackDecoder");
        var resolveOffset = decoderType.GetMethod("ResolveSegmentPtsOffset", AnyStatic)!;

        var startPts = TimeSpan.FromMilliseconds(60_483);

        // Zero-based fMP4 segment (stream start_time=0) translates by segmentStartPts.
        Assert.Equal(startPts, (TimeSpan)resolveOffset.Invoke(null, new object?[] { false, startPts, TimeSpan.Zero })!);
        // fMP4 with missing stream start_time defaults to segmentStartPts.
        Assert.Equal(startPts, (TimeSpan)resolveOffset.Invoke(null, new object?[] { false, startPts, null })!);
        // MPEG-TS carries continuous session PTS; offset must remain zero.
        Assert.Equal(TimeSpan.Zero, (TimeSpan)resolveOffset.Invoke(null, new object?[] { true, startPts, TimeSpan.Zero })!);
        // fMP4 whose stream start_time already matches session StartPts requires no offset.
        Assert.Equal(TimeSpan.Zero, (TimeSpan)resolveOffset.Invoke(null, new object?[] { false, startPts, startPts })!);
        // First segment (StartPts == 0) requires no offset.
        Assert.Equal(TimeSpan.Zero, (TimeSpan)resolveOffset.Invoke(null, new object?[] { false, TimeSpan.Zero, TimeSpan.Zero })!);
    }

    [Fact]
    public void FlashbackExporter_ResolveSegmentBoundaryTimestampRepairUs_RepairsRotatedFmp4PacketOneJump()
    {
        var exporterType = RequireType("Sussudio.Services.Flashback.FlashbackExporter");
        var resolveRepair = exporterType.GetMethod("ResolveSegmentBoundaryTimestampRepairUs", AnyStatic)!;

        // Rotated segment (outputPtsOffsetUs=733ms) where packet 1 lands +366.667ms after packet 0 at 120fps (8.333ms/frame).
        var repairUs = (long)resolveRepair.Invoke(null, new object?[] { 733_000L + 366_667L, 733_000L, 8_333L, 1, 0L })!;
        Assert.Equal(358_334L, repairUs);

        // Segment 0 (outputPtsOffsetUs == 0) must never be repaired so EndPts trimming remains intact.
        Assert.Equal(0L, (long)resolveRepair.Invoke(null, new object?[] { 366_667L, 0L, 8_333L, 1, 0L })!);

        // Packet 0 of any segment is not repaired.
        Assert.Equal(0L, (long)resolveRepair.Invoke(null, new object?[] { 733_000L, 733_000L, 8_333L, 0, 0L })!);
    }

    [Fact]
    public void FlashbackDecoder_TryResolveReasonableFrameRate_RejectsMpegTsClockBase()
    {
        var decoderType = RequireType("Sussudio.Services.Flashback.FlashbackDecoder");
        var tryResolve = decoderType.GetMethod("TryResolveReasonableFrameRate", AnyStatic)!;
        var rationalType = tryResolve.GetParameters()[0].ParameterType;

        object MakeRational(int num, int den)
        {
            var r = Activator.CreateInstance(rationalType)!;
            rationalType.GetField("num")!.SetValue(r, num);
            rationalType.GetField("den")!.SetValue(r, den);
            return r;
        }

        // MPEG-TS 90 kHz clock base (90000/1) must be rejected so hinted frame rate is used.
        var bogusArgs = new object?[] { MakeRational(90_000, 1), 0.0 };
        Assert.False((bool)tryResolve.Invoke(null, bogusArgs)!);

        // Zero / invalid rationals are rejected.
        var zeroArgs = new object?[] { MakeRational(0, 0), 0.0 };
        Assert.False((bool)tryResolve.Invoke(null, zeroArgs)!);

        // Valid 120 fps and 119.88 fps rationals are accepted.
        var fps120Args = new object?[] { MakeRational(120, 1), 0.0 };
        Assert.True((bool)tryResolve.Invoke(null, fps120Args)!);
        Assert.Equal(120.0, (double)fps120Args[1]!, 6);

        var fps11988Args = new object?[] { MakeRational(120_000, 1001), 0.0 };
        Assert.True((bool)tryResolve.Invoke(null, fps11988Args)!);
        Assert.InRange((double)fps11988Args[1]!, 119.87, 119.89);
    }

    [Fact]
    public void LibAvEncoder_ApplyAudioClockLock_RespectsWarmupPendingQueueAndSkipCap()
    {
        var encoderType = RequireType("Sussudio.Services.Recording.LibAvEncoder");
        var optionsType = RequireType("Sussudio.Services.Recording.LibAvEncoderOptions");
        var audioStateType = encoderType.GetNestedType("AudioStreamState", BindingFlags.NonPublic)!;
        var rationalType = encoderType.GetField("_cachedVideoTimeBase", AnyInstance)!.FieldType;

        object MakeRational(int num, int den)
        {
            var r = Activator.CreateInstance(rationalType)!;
            rationalType.GetField("num")!.SetValue(r, num);
            rationalType.GetField("den")!.SetValue(r, den);
            return r;
        }

        var pendingFrames = 40;
        var encoder = Activator.CreateInstance(encoderType)!;
        var options = Activator.CreateInstance(optionsType)!;
        optionsType.GetProperty("AudioEnabled")!.SetValue(options, true);
        optionsType.GetProperty("LockVideoPtsToAudioClock")!.SetValue(options, true);
        optionsType.GetProperty("PendingVideoFrameCount")!.SetValue(options, (Func<int>)(() => pendingFrames));
        encoderType.GetField("_options", AnyInstance)!.SetValue(encoder, options);
        encoderType.GetField("_cachedVideoTimeBase", AnyInstance)!.SetValue(encoder, MakeRational(1, 120));
        encoderType.GetField("_lastAudioInputTimestamp", AnyInstance)!.SetValue(encoder, Stopwatch.GetTimestamp());

        var audioState = Activator.CreateInstance(audioStateType)!;
        audioStateType.GetField("CachedTimeBase")!.SetValue(audioState, MakeRational(1, 48_000));
        var audioField = encoderType.GetField("_audio", AnyInstance)!;
        var setInitialPts = encoderType.GetMethod("SetInitialPts", AnyInstance)!;
        var allocateVideoPts = encoderType.GetMethod("AllocateVideoPts", AnyInstance)!;

        // 1. Continuation start (large PTS after SetInitialPts) must still wait out the 2s (240-frame) warmup.
        setInitialPts.Invoke(encoder, new object[] { 5_000L, (5_000L + 100L) * 400L }); // audio leads by 100 frames
        audioState = audioField.GetValue(encoder)!;
        audioStateType.GetField("CachedTimeBase")!.SetValue(audioState, MakeRational(1, 48_000));
        audioField.SetValue(encoder, audioState);
        pendingFrames = 0;

        for (var i = 0; i < 240; i++)
        {
            allocateVideoPts.Invoke(encoder, null);
        }

        Assert.Equal(0L, (long)encoderType.GetProperty("VideoPtsSkippedByAudioLock", AnyInstance)!.GetValue(encoder)!);

        // 2. After warmup, a 40-frame audio lead fully accounted for by 40 pending queued video frames must NOT skip.
        pendingFrames = 40;
        var currentVideoPts = (long)encoderType.GetProperty("NextVideoPts", AnyInstance)!.GetValue(encoder)!;
        audioState = audioField.GetValue(encoder)!;
        audioStateType.GetField("NextPts")!.SetValue(audioState, (currentVideoPts + 40L) * 400L);
        audioField.SetValue(encoder, audioState);
        encoderType.GetField("_lastAudioInputTimestamp", AnyInstance)!.SetValue(encoder, Stopwatch.GetTimestamp());

        for (var i = 0; i < 240; i++)
        {
            // Keep audio advancing 1:1 with video while 40 frames remain queued.
            audioState = audioField.GetValue(encoder)!;
            var curAudio = (long)audioStateType.GetField("NextPts")!.GetValue(audioState)!;
            audioStateType.GetField("NextPts")!.SetValue(audioState, curAudio + 400L);
            audioField.SetValue(encoder, audioState);
            allocateVideoPts.Invoke(encoder, null);
        }

        Assert.Equal(0L, (long)encoderType.GetProperty("VideoPtsSkippedByAudioLock", AnyInstance)!.GetValue(encoder)!);

        // 3. With 0 pending frames and a genuine 100-frame (833ms) audio lead, skip is capped at 30 frames (250ms at 120fps).
        pendingFrames = 0;
        currentVideoPts = (long)encoderType.GetProperty("NextVideoPts", AnyInstance)!.GetValue(encoder)!;
        audioState = audioField.GetValue(encoder)!;
        audioStateType.GetField("NextPts")!.SetValue(audioState, (currentVideoPts + 100L) * 400L);
        audioField.SetValue(encoder, audioState);
        encoderType.GetField("_lastAudioInputTimestamp", AnyInstance)!.SetValue(encoder, Stopwatch.GetTimestamp());

        for (var i = 0; i < 240; i++)
        {
            audioState = audioField.GetValue(encoder)!;
            var curAudio = (long)audioStateType.GetField("NextPts")!.GetValue(audioState)!;
            audioStateType.GetField("NextPts")!.SetValue(audioState, curAudio + 400L);
            audioField.SetValue(encoder, audioState);
            allocateVideoPts.Invoke(encoder, null);
        }

        Assert.Equal(30L, (long)encoderType.GetProperty("VideoPtsSkippedByAudioLock", AnyInstance)!.GetValue(encoder)!);
    }

    [Fact]
    public async Task UnifiedVideoCapture_BorrowedD3DManager_IsNotDisposedOnDisposeAsync()
    {
        var captureType = RequireType("Sussudio.Services.Capture.UnifiedVideoCapture");
        var managerType = RequireType("Sussudio.Services.Gpu.SharedD3DDeviceManager");

        // Default ownership for reflection-constructed instances must stay true.
        var defaultCapture = Activator.CreateInstance(captureType, nonPublic: true)!;
        Assert.True((bool)captureType.GetField("_ownsD3DManager", AnyInstance)!.GetValue(defaultCapture)!);
        await ((IAsyncDisposable)defaultCapture).DisposeAsync();

        // Borrowed SharedD3DDeviceManager (_ownsD3DManager = false) must stay undisposed after DisposeAsync.
        var borrowedCapture = Activator.CreateInstance(captureType, nonPublic: true)!;
        var stubManager = RuntimeHelpers.GetUninitializedObject(managerType);
        managerType.GetField("_sync", AnyInstance)!.SetValue(stubManager, new object());
        captureType.GetField("_d3dManager", AnyInstance)!.SetValue(borrowedCapture, stubManager);
        captureType.GetField("_ownsD3DManager", AnyInstance)!.SetValue(borrowedCapture, false);

        await ((IAsyncDisposable)borrowedCapture).DisposeAsync();

        Assert.Null(captureType.GetField("_d3dManager", AnyInstance)!.GetValue(borrowedCapture));
        Assert.Equal(0, (int)managerType.GetField("_disposed", AnyInstance)!.GetValue(stubManager)!);
    }

    private Type RequireType(string fullName)
        => _assembly.GetType(fullName, throwOnError: true)!;

    private static object CreateUnboundedChannel(Type elementType)
    {
        var factory = typeof(Channel).GetMethods()
            .Single(method => method.Name == nameof(Channel.CreateUnbounded) && method.GetParameters().Length == 0);
        return factory.MakeGenericMethod(elementType).Invoke(null, null)!;
    }
}
