using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Xunit;

namespace Sussudio.Tests;

public sealed class GpuMjpegDecodeTests
{
    public GpuMjpegDecodeTests()
    {
        global::Program.EnsureTargetAssemblyLoadedForXUnit();
    }

    [Theory]
    [InlineData(0, 320, 180, 0, true)]   // 4:2:0, non-multiple-of-16 height, DRI=0, with DHT
    [InlineData(1, 320, 180, 0, true)]   // 4:2:2, non-multiple-of-16 height, DRI=0, with DHT
    [InlineData(2, 320, 180, 0, true)]   // 4:4:4, non-multiple-of-16 height, DRI=0, with DHT
    [InlineData(0, 320, 192, 4, true)]   // 4:2:0, DRI=4 (60 intervals >= 32) -> 100% pure GPU path
    [InlineData(1, 320, 192, 8, true)]   // 4:2:2, DRI=8 (60 intervals >= 32) -> 100% pure GPU path
    [InlineData(2, 320, 192, 16, true)]  // 4:4:4, DRI=16 (60 intervals >= 32) -> 100% pure GPU path
    [InlineData(0, 320, 180, 0, false)]  // 4:2:0, DHT omitted (Annex K UVC default tables)
    public void D3D11GpuMjpegDecoder_DecodesAllSubsamplingsAndPathsAccurately(
        int subsamplingMode,
        int width,
        int height,
        int restartInterval,
        bool includeDht)
    {
        var sample = SyntheticJpegEncoder.Encode(
            width,
            height,
            subsamplingMode,
            restartInterval,
            includeDht,
            includeEscapeAcCoeff: true);

        using var gpu = CreateGpuTestContext(width, height);
        var (parsedHeader, parserType) = ParseJpegHeader(sample.JpegBytes);

        Assert.Equal(width, GetField<int>(parsedHeader, "Width"));
        Assert.Equal(height, GetField<int>(parsedHeader, "Height"));
        Assert.Equal(restartInterval, GetField<int>(parsedHeader, "RestartInterval"));

        IntPtr nv12TexturePtr;
        if (restartInterval > 0)
        {
            var scanMethod = parserType.GetMethod("TryScanRestartIntervals", BindingFlags.Public | BindingFlags.Static)!;
            var scanned = InvokeTryScanRestartIntervals(scanMethod, sample.JpegBytes, parsedHeader);
            Assert.True(scanned);

            nv12TexturePtr = InvokeDecodeFromRestartIntervals(gpu.Decoder, sample.JpegBytes, parsedHeader);
        }
        else
        {
            var totalBlocks = GetField<int>(parsedHeader, "TotalBlocks");
            var blockMeta = new uint[totalBlocks];
            var blockDc = new short[totalBlocks];
            var sparseTokens = new ushort[Math.Max(4096, totalBlocks * 8)];
            var decodeSparse = parserType.GetMethod("DecodeHuffmanToSparseTokens", BindingFlags.Public | BindingFlags.Static)!;
            var tokenCount = InvokeDecodeSparse(decodeSparse, sample.JpegBytes, parsedHeader, blockMeta, blockDc, sparseTokens);
            Assert.True(tokenCount > 0, "Expected non-zero sparse AC tokens.");

            var gpuDecodeMethod = gpu.Decoder.GetType().GetMethod("DecodeFromSparseTokens", BindingFlags.Public | BindingFlags.Instance)!;
            nv12TexturePtr = (IntPtr)gpuDecodeMethod.Invoke(gpu.Decoder, new object[]
            {
                parsedHeader,
                blockMeta,
                blockDc,
                sparseTokens,
                tokenCount
            })!;
        }

        Assert.NotEqual(IntPtr.Zero, nv12TexturePtr);

        var (actualY, actualUv) = ReadBackNv12Texture(gpu.DevicePtr, gpu.ContextPtr, nv12TexturePtr, width, height);
        AssertPlaneAccuracy("Y", sample.ExpectedY, actualY, maxAllowedDiff: 1);
        AssertPlaneAccuracy("UV", sample.ExpectedUv, actualUv, maxAllowedDiff: 2);
    }

    [Theory]
    [InlineData(0)]   // 4K 4:2:0 sparse IDCT
    [InlineData(240)] // 4K 4:2:0 100% pure GPU restart decode (135 intervals)
    public void D3D11GpuMjpegDecoder_Decodes4KFrameToNv12Texture(int restartInterval)
    {
        const int width = 3840;
        const int height = 2160;
        var sample = SyntheticJpegEncoder.Encode(
            width,
            height,
            subsamplingMode: 0,
            restartInterval: restartInterval,
            includeDht: true,
            includeEscapeAcCoeff: false);

        using var gpu = CreateGpuTestContext(width, height);
        var (parsedHeader, parserType) = ParseJpegHeader(sample.JpegBytes);

        IntPtr nv12TexturePtr;
        if (restartInterval > 0)
        {
            var scanMethod = parserType.GetMethod("TryScanRestartIntervals", BindingFlags.Public | BindingFlags.Static)!;
            Assert.True(InvokeTryScanRestartIntervals(scanMethod, sample.JpegBytes, parsedHeader));
            nv12TexturePtr = InvokeDecodeFromRestartIntervals(gpu.Decoder, sample.JpegBytes, parsedHeader);
        }
        else
        {
            var totalBlocks = GetField<int>(parsedHeader, "TotalBlocks");
            var blockMeta = new uint[totalBlocks];
            var blockDc = new short[totalBlocks];
            var sparseTokens = new ushort[totalBlocks * 4];
            var decodeSparse = parserType.GetMethod("DecodeHuffmanToSparseTokens", BindingFlags.Public | BindingFlags.Static)!;
            var tokenCount = InvokeDecodeSparse(decodeSparse, sample.JpegBytes, parsedHeader, blockMeta, blockDc, sparseTokens);
            Assert.True(tokenCount > 0);

            var gpuDecodeMethod = gpu.Decoder.GetType().GetMethod("DecodeFromSparseTokens", BindingFlags.Public | BindingFlags.Instance)!;
            nv12TexturePtr = (IntPtr)gpuDecodeMethod.Invoke(gpu.Decoder, new object[]
            {
                parsedHeader,
                blockMeta,
                blockDc,
                sparseTokens,
                tokenCount
            })!;
        }

        Assert.NotEqual(IntPtr.Zero, nv12TexturePtr);
        var (actualY, actualUv) = ReadBackNv12Texture(gpu.DevicePtr, gpu.ContextPtr, nv12TexturePtr, width, height);
        AssertPlaneAccuracy("4K-Y", sample.ExpectedY, actualY, maxAllowedDiff: 1);
        AssertPlaneAccuracy("4K-UV", sample.ExpectedUv, actualUv, maxAllowedDiff: 1);
    }

    [Fact]
    public void JpegFrameParser_RejectsInvalidAndProgressiveStreams()
    {
        var parserType = RequireType("Sussudio.Services.Capture.Mjpeg.JpegFrameParser");
        var headerType = RequireType("Sussudio.Services.Capture.Mjpeg.JpegParsedFrameHeader");
        var header = Activator.CreateInstance(headerType)!;

        Assert.False(TryParseHeaderRaw(parserType, Array.Empty<byte>(), header, out var emptyErr));
        Assert.Equal("missing_soi", emptyErr);

        // SOF2 (Progressive DCT) must be rejected cleanly so callers never misdecode.
        var progressive = new byte[]
        {
            0xFF, 0xD8,
            0xFF, 0xC2, 0x00, 0x11, 0x08, 0x00, 0x10, 0x00, 0x10, 0x03,
            0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
            0xFF, 0xD9
        };
        Assert.False(TryParseHeaderRaw(parserType, progressive, header, out var progErr));
        Assert.Contains("unsupported_sof_0xC2", progErr ?? string.Empty);

        // Odd dimensions cannot map to DXGI_FORMAT_NV12.
        var oddDims = new byte[]
        {
            0xFF, 0xD8,
            0xFF, 0xC0, 0x00, 0x11, 0x08, 0x00, 0x11, 0x00, 0x11, 0x03,
            0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
            0xFF, 0xD9
        };
        Assert.False(TryParseHeaderRaw(parserType, oddDims, header, out var oddErr));
        Assert.Contains("unsupported_dimensions", oddErr ?? string.Empty);
    }

    [Fact]
    public void GpuMjpegDecodePipeline_EmitsStrictOrderGpuTexturesForMixedFrames()
    {
        var d3dManagerType = RequireType("Sussudio.Services.Gpu.SharedD3DDeviceManager");
        var pipelineType = RequireType("Sussudio.Services.Capture.Mjpeg.GpuMjpegDecodePipeline");
        var emitDelegateType = pipelineType.GetNestedType("EmitGpuFrameCallback", BindingFlags.Public)!;

        using var d3dManager = (IDisposable)Activator.CreateInstance(d3dManagerType)!;
        var probeType = RequireType("Sussudio.Services.Capture.Mjpeg.D3D11GpuMjpegDecoder");
        var device = d3dManagerType.GetProperty("Device")!.GetValue(d3dManager)!;
        var probeMethod = probeType.GetMethod("TryProbeSupport", BindingFlags.Public | BindingFlags.Static)!;
        var probeArgs = new object?[] { device, null, false, false };
        if (!(bool)probeMethod.Invoke(null, probeArgs)!)
        {
            // Headless software-adapter machine without hardware D3D11 GPU: skip hardware pipeline instantiation.
            return;
        }

        const int width = 320;
        const int height = 192;
        var sparseFrame = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval: 0, includeDht: true, includeEscapeAcCoeff: false);
        var restartFrame = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval: 4, includeDht: true, includeEscapeAcCoeff: false);

        var emittedSequences = new List<long>();
        var emittedTextures = new List<IntPtr>();
        using var allEmitted = new ManualResetEventSlim(false);
        const int totalFrames = 16;

        Action<IntPtr, int, int, int, long, long> onEmit = (tex, sub, w, h, tick, seq) =>
        {
            lock (emittedSequences)
            {
                emittedSequences.Add(seq);
                emittedTextures.Add(tex);
                if (emittedSequences.Count >= totalFrames)
                {
                    allEmitted.Set();
                }
            }
        };
        var emitCallback = Delegate.CreateDelegate(emitDelegateType, onEmit.Target, onEmit.Method);

        using var pipeline = (IDisposable)Activator.CreateInstance(
            pipelineType,
            d3dManager,
            width,
            height,
            emitCallback,
            null,
            120.0,
            new Func<bool>(() => true))!;

        var enqueueMethod = pipelineType.GetMethod("EnqueueFrame", BindingFlags.Public | BindingFlags.Instance)!;
        for (var i = 0; i < totalFrames; i++)
        {
            var bytes = (i & 1) == 0 ? sparseFrame.JpegBytes : restartFrame.JpegBytes;
            var accepted = InvokeEnqueueFrame(enqueueMethod, pipeline, bytes, width, height, i + 1);
            Assert.True(accepted, $"Frame {i} should be accepted.");
        }

        Assert.True(allEmitted.Wait(TimeSpan.FromSeconds(10)), $"Timed out waiting for GPU pipeline; emitted {emittedSequences.Count}/{totalFrames}.");

        var expectedOrder = Enumerable.Range(0, totalFrames).Select(i => (long)i).ToArray();
        Assert.Equal(expectedOrder, emittedSequences);
        Assert.All(emittedTextures, ptr => Assert.NotEqual(IntPtr.Zero, ptr));

        var timing = pipelineType.GetMethod("GetTimingMetrics", BindingFlags.Public | BindingFlags.Instance)!.Invoke(pipeline, null)!;
        Assert.Equal((long)totalFrames, Convert.ToInt64(timing.GetType().GetProperty("TotalDecoded")!.GetValue(timing)));
        Assert.Equal((long)totalFrames, Convert.ToInt64(timing.GetType().GetProperty("TotalEmitted")!.GetValue(timing)));
        Assert.Equal(0L, Convert.ToInt64(timing.GetType().GetProperty("DecodeFailures")!.GetValue(timing)));

        var tryStopArgs = new object?[] { TimeSpan.FromSeconds(5), null };
        var stopped = (bool)pipelineType.GetMethod("TryStop", BindingFlags.Public | BindingFlags.Instance)!.Invoke(pipeline, tryStopArgs)!;
        Assert.True(stopped, $"TryStop failed: {tryStopArgs[1]}");
    }

    [Theory]
    [InlineData(0, "Yuv420")]
    [InlineData(1, "Yuv422")]
    [InlineData(2, "Yuv444")]
    public void NvdecGpuMjpegDecoder_EndToEndD3D11Interop_DecodesAccuratelyWhenAvailable(
        int subsamplingMode,
        string expectedSubsampling)
    {
        const int width = 320;
        const int height = 192;

        var d3dManagerType = RequireType("Sussudio.Services.Gpu.SharedD3DDeviceManager");
        var d3dDecoderType = RequireType("Sussudio.Services.Capture.Mjpeg.D3D11GpuMjpegDecoder");
        var nvdecType = RequireType("Sussudio.Services.Capture.Mjpeg.NvdecGpuMjpegDecoder");

        using var d3dManager = (IDisposable)Activator.CreateInstance(d3dManagerType)!;
        var device = d3dManagerType.GetProperty("Device")!.GetValue(d3dManager)!;
        var context = d3dManagerType.GetProperty("ImmediateContext")!.GetValue(d3dManager)!;
        var probeMethod = d3dDecoderType.GetMethod("TryProbeSupport", BindingFlags.Public | BindingFlags.Static)!;
        var probeArgs = new object?[] { device, null, false, false };
        if (!(bool)probeMethod.Invoke(null, probeArgs)!)
        {
            return;
        }

        using var d3dDecoder = (IDisposable)Activator.CreateInstance(d3dDecoderType, d3dManager, width, height, 6, false)!;
        var ownedDev = d3dDecoderType.GetProperty("Device", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(d3dDecoder)!;
        var tryCreate = nvdecType.GetMethod("TryCreate", BindingFlags.Public | BindingFlags.Static)!;
        var createArgs = new object?[] { ownedDev, width, height, null, null };
        if (!(bool)tryCreate.Invoke(null, createArgs)!)
        {
            // Non-NVIDIA GPU or driver without CUVID JPEG support: must fail cleanly without throwing.
            Assert.False(string.IsNullOrWhiteSpace(createArgs[4] as string));
            return;
        }

        using var nvdec = (IDisposable)createArgs[3]!;
        var encoded = SyntheticJpegEncoder.Encode(width, height, subsamplingMode, restartInterval: 0, includeDht: true, includeEscapeAcCoeff: false);
        var (header, _) = ParseJpegHeader(encoded.JpegBytes);
        Assert.Equal(expectedSubsampling, header.GetType().GetField("Subsampling")!.GetValue(header)!.ToString());

        var attach = nvdecType.GetMethod("AttachCurrentThread", BindingFlags.Public | BindingFlags.Instance)!;
        var detach = nvdecType.GetMethod("DetachCurrentThread", BindingFlags.Public | BindingFlags.Instance)!;
        var copyToRing = nvdecType.GetMethod("CopyFrameToD3D11RingTexture", BindingFlags.Public | BindingFlags.Instance)!;
        var returnFrame = nvdecType.GetMethod("ReturnFrame", BindingFlags.Public | BindingFlags.Instance)!;

        attach.Invoke(nvdec, null);
        try
        {
            var decoded = InvokeNvdecDecode(nvdec, 0, encoded.JpegBytes, header, out var err);
            Assert.NotNull(decoded);
            Assert.Null(err);
            try
            {
                var texPtr = (IntPtr)copyToRing.Invoke(nvdec, [decoded, d3dDecoder])!;
                Assert.NotEqual(IntPtr.Zero, texPtr);

                var devPtr = (IntPtr)device.GetType().GetProperty("NativePointer")!.GetValue(device)!;
                var ctxPtr = (IntPtr)context.GetType().GetProperty("NativePointer")!.GetValue(context)!;
                var (actualY, actualUv) = ReadBackNv12Texture(devPtr, ctxPtr, texPtr, width, height);
                AssertPlaneAccuracy("Y", encoded.ExpectedY, actualY, maxAllowedDiff: 2);
                AssertPlaneAccuracy("UV", encoded.ExpectedUv, actualUv, maxAllowedDiff: 3);
            }
            finally
            {
                returnFrame.Invoke(nvdec, [decoded]);
            }
        }
        finally
        {
            detach.Invoke(nvdec, null);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GpuMjpegDecodePipeline_EmitsAccurateDriZeroFrames_ForNvdecAndD3D11Fallback(bool allowNvdec)
    {
        var d3dManagerType = RequireType("Sussudio.Services.Gpu.SharedD3DDeviceManager");
        var pipelineType = RequireType("Sussudio.Services.Capture.Mjpeg.GpuMjpegDecodePipeline");
        var emitDelegateType = pipelineType.GetNestedType("EmitGpuFrameCallback", BindingFlags.Public)!;
        var probeType = RequireType("Sussudio.Services.Capture.Mjpeg.D3D11GpuMjpegDecoder");

        using var d3dManager = (IDisposable)Activator.CreateInstance(d3dManagerType)!;
        var device = d3dManagerType.GetProperty("Device")!.GetValue(d3dManager)!;
        var context = d3dManagerType.GetProperty("ImmediateContext")!.GetValue(d3dManager)!;
        var probeMethod = probeType.GetMethod("TryProbeSupport", BindingFlags.Public | BindingFlags.Static)!;
        var probeArgs = new object?[] { device, null, false, false };
        if (!(bool)probeMethod.Invoke(null, probeArgs)!)
        {
            return;
        }

        const int width = 320;
        const int height = 192;
        var encoded = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval: 0, includeDht: true, includeEscapeAcCoeff: false);

        var emittedSequences = new List<long>();
        IntPtr lastTexture = IntPtr.Zero;
        using var allEmitted = new ManualResetEventSlim(false);
        const int totalFrames = 8;

        Action<IntPtr, int, int, int, long, long> onEmit = (tex, sub, w, h, tick, seq) =>
        {
            lock (emittedSequences)
            {
                emittedSequences.Add(seq);
                lastTexture = tex;
                if (emittedSequences.Count >= totalFrames)
                {
                    allEmitted.Set();
                }
            }
        };
        var emitCallback = Delegate.CreateDelegate(emitDelegateType, onEmit.Target, onEmit.Method);

        var ctor = pipelineType.GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            [d3dManagerType, typeof(int), typeof(int), emitDelegateType, typeof(Action<Exception>), typeof(double), typeof(Func<bool>), typeof(bool)],
            null)!;

        using var pipeline = (IDisposable)ctor.Invoke([d3dManager, width, height, emitCallback, null, 120.0, new Func<bool>(() => true), allowNvdec]);

        var isNvdecActive = (bool)pipelineType.GetProperty("IsNvdecActive", BindingFlags.Public | BindingFlags.Instance)!.GetValue(pipeline)!;
        if (!allowNvdec)
        {
            Assert.False(isNvdecActive);
        }

        var enqueueMethod = pipelineType.GetMethod("EnqueueFrame", BindingFlags.Public | BindingFlags.Instance)!;
        for (var i = 0; i < totalFrames; i++)
        {
            Assert.True(InvokeEnqueueFrame(enqueueMethod, pipeline, encoded.JpegBytes, width, height, i + 1));
        }

        Assert.True(allEmitted.Wait(TimeSpan.FromSeconds(10)), $"Timed out waiting for pipeline (allowNvdec={allowNvdec}).");
        Assert.Equal(Enumerable.Range(0, totalFrames).Select(i => (long)i).ToArray(), emittedSequences);
        Assert.NotEqual(IntPtr.Zero, lastTexture);

        var devPtr = (IntPtr)device.GetType().GetProperty("NativePointer")!.GetValue(device)!;
        var ctxPtr = (IntPtr)context.GetType().GetProperty("NativePointer")!.GetValue(context)!;
        var (actualY, actualUv) = ReadBackNv12Texture(devPtr, ctxPtr, lastTexture, width, height);
        AssertPlaneAccuracy("Y", encoded.ExpectedY, actualY, maxAllowedDiff: 2);
        AssertPlaneAccuracy("UV", encoded.ExpectedUv, actualUv, maxAllowedDiff: 3);

        var tryStopArgs = new object?[] { TimeSpan.FromSeconds(5), null };
        Assert.True((bool)pipelineType.GetMethod("TryStop", BindingFlags.Public | BindingFlags.Instance)!.Invoke(pipeline, tryStopArgs)!);
    }

    [Fact]
    public void PreviewReusePolicy_InvalidatesWhenMjpegGpuDecodeTogglesInHfrMode()
    {
        var captureServiceType = RequireType("Sussudio.Services.Capture.CaptureService");
        var uvcType = RequireType("Sussudio.Services.Capture.UnifiedVideoCapture");
        var settingsType = RequireType("Sussudio.Models.CaptureSettings");

        var service = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(captureServiceType);
        var uvc = Activator.CreateInstance(uvcType)!;
        SetField(uvc, "_width", 3840);
        SetField(uvc, "_height", 2160);
        SetField(uvc, "_fps", 120.0);
        SetField(uvc, "_isP010", false);
        SetField(uvc, "_isHighFrameRateMjpegMode", true);
        SetField(uvc, "_preferGpuMjpegDecode", true);

        var settings = Activator.CreateInstance(settingsType)!;
        settingsType.GetProperty("Width")!.SetValue(settings, 3840u);
        settingsType.GetProperty("Height")!.SetValue(settings, 2160u);
        settingsType.GetProperty("FrameRate")!.SetValue(settings, 120.0);
        settingsType.GetProperty("RequestedPixelFormat")!.SetValue(settings, "MJPG");
        settingsType.GetProperty("MjpegGpuDecode")!.SetValue(settings, true);

        var canReuse = captureServiceType.GetMethod("CanReuseVideoCaptureForPreview", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)canReuse.Invoke(service, new[] { uvc, settings })!);

        // Toggling to CPU decode must reject reuse so preview reinitializes with ParallelMjpegDecodePipeline.
        settingsType.GetProperty("MjpegGpuDecode")!.SetValue(settings, false);
        Assert.False((bool)canReuse.Invoke(service, new[] { uvc, settings })!);

        // Non-HFR mode ignores the MJPEG toggle.
        SetField(uvc, "_isHighFrameRateMjpegMode", false);
        settingsType.GetProperty("RequestedPixelFormat")!.SetValue(settings, "NV12");
        Assert.True((bool)canReuse.Invoke(service, new[] { uvc, settings })!);
    }

    [Theory]
    [InlineData(0)] // Sparse IDCT path
    [InlineData(4)] // Pure GPU restart-interval path
    public void D3D11GpuMjpegDecoder_LeasedSlotsAreNotOverwrittenAcrossRingWrapAndOverflow(int restartInterval)
    {
        const int width = 320;
        const int height = 192;
        var darkFrame = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval, includeDht: true, includeEscapeAcCoeff: false, lumaDcOffset: -55);
        var brightFrame = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval, includeDht: true, includeEscapeAcCoeff: false, lumaDcOffset: 55);

        using var gpu = CreateGpuTestContext(width, height);
        var ringSize = (int)gpu.Decoder.GetType().GetProperty("RingSize")!.GetValue(gpu.Decoder)!;
        Assert.Equal(6, ringSize);

        // Hold an entire ring worth of leases on darkFrame (simulating a stalled Flashback queue).
        var heldLeases = new List<IDisposable>(ringSize);
        var heldPointers = new HashSet<IntPtr>();
        try
        {
            for (var i = 0; i < ringSize; i++)
            {
                var lease = DecodeFrameLeased(gpu.Decoder, darkFrame.JpegBytes, restartInterval);
                var ptr = (IntPtr)lease.GetType().GetProperty("TexturePointer")!.GetValue(lease)!;
                Assert.True(heldPointers.Add(ptr), $"Expected unique ring slot pointer for held lease {i}.");
                heldLeases.Add(lease);
            }

            // Decode more than a full ring of bright frames while dark leases stay held.
            // None of the held textures may be reused or overwritten; overflow slots must serve them.
            for (var i = 0; i < ringSize + 4; i++)
            {
                using var brightLease = DecodeFrameLeased(gpu.Decoder, brightFrame.JpegBytes, restartInterval);
                var brightPtr = (IntPtr)brightLease.GetType().GetProperty("TexturePointer")!.GetValue(brightLease)!;
                Assert.DoesNotContain(brightPtr, heldPointers);
            }

            var overflowAllocs = (long)gpu.Decoder.GetType().GetProperty("OverflowSlotAllocations")!.GetValue(gpu.Decoder)!;
            Assert.True(overflowAllocs >= ringSize + 4, $"Expected overflow allocations >= {ringSize + 4}, got {overflowAllocs}.");

            // Every held dark frame must still contain dark pixels (uncorrupted by bright frames).
            foreach (var held in heldLeases)
            {
                var heldPtr = (IntPtr)held.GetType().GetProperty("TexturePointer")!.GetValue(held)!;
                var (actualY, actualUv) = ReadBackNv12Texture(gpu.DevicePtr, gpu.ContextPtr, heldPtr, width, height);
                AssertPlaneAccuracy("HeldDark-Y", darkFrame.ExpectedY, actualY, maxAllowedDiff: 1);
                AssertPlaneAccuracy("HeldDark-UV", darkFrame.ExpectedUv, actualUv, maxAllowedDiff: 2);
            }

            // Also validate TryReadbackNv12 directly on a held lease.
            var nv12Buf = new byte[width * height * 3 / 2];
            Assert.True(InvokeLeaseTryReadbackNv12(heldLeases[0], nv12Buf));
            AssertPlaneAccuracy("LeaseReadback-Y", darkFrame.ExpectedY, nv12Buf[..(width * height)], maxAllowedDiff: 1);
            AssertPlaneAccuracy("LeaseReadback-UV", darkFrame.ExpectedUv, nv12Buf[(width * height)..], maxAllowedDiff: 2);
        }
        finally
        {
            foreach (var held in heldLeases)
            {
                held.Dispose();
            }
        }

        // Once leases are released, subsequent decodes must reuse the base ring without new overflow allocations.
        var overflowAfterRelease = (long)gpu.Decoder.GetType().GetProperty("OverflowSlotAllocations")!.GetValue(gpu.Decoder)!;
        for (var i = 0; i < ringSize; i++)
        {
            using var reused = DecodeFrameLeased(gpu.Decoder, brightFrame.JpegBytes, restartInterval);
            var reusedPtr = (IntPtr)reused.GetType().GetProperty("TexturePointer")!.GetValue(reused)!;
            Assert.Contains(reusedPtr, heldPointers);
        }

        var overflowAfterReuse = (long)gpu.Decoder.GetType().GetProperty("OverflowSlotAllocations")!.GetValue(gpu.Decoder)!;
        Assert.Equal(overflowAfterRelease, overflowAfterReuse);
    }

    [Fact]
    public void NvdecGpuMjpegDecoder_CopyFrameToD3D11LeasedTexture_PreservesHeldSlotAcrossRingWrap()
    {
        const int width = 320;
        const int height = 192;

        var d3dManagerType = RequireType("Sussudio.Services.Gpu.SharedD3DDeviceManager");
        var d3dDecoderType = RequireType("Sussudio.Services.Capture.Mjpeg.D3D11GpuMjpegDecoder");
        var nvdecType = RequireType("Sussudio.Services.Capture.Mjpeg.NvdecGpuMjpegDecoder");

        using var d3dManager = (IDisposable)Activator.CreateInstance(d3dManagerType)!;
        var device = d3dManagerType.GetProperty("Device")!.GetValue(d3dManager)!;
        var context = d3dManagerType.GetProperty("ImmediateContext")!.GetValue(d3dManager)!;
        var probeMethod = d3dDecoderType.GetMethod("TryProbeSupport", BindingFlags.Public | BindingFlags.Static)!;
        var probeArgs = new object?[] { device, null, false, false };
        if (!(bool)probeMethod.Invoke(null, probeArgs)!)
        {
            return;
        }

        using var d3dDecoder = (IDisposable)Activator.CreateInstance(d3dDecoderType, d3dManager, width, height, 6, false)!;
        var ownedDev = d3dDecoderType.GetProperty("Device", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(d3dDecoder)!;
        var tryCreate = nvdecType.GetMethod("TryCreate", BindingFlags.Public | BindingFlags.Static)!;
        var createArgs = new object?[] { ownedDev, width, height, null, null };
        if (!(bool)tryCreate.Invoke(null, createArgs)!)
        {
            return;
        }

        using var nvdec = (IDisposable)createArgs[3]!;
        var darkFrame = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval: 0, includeDht: true, includeEscapeAcCoeff: false, lumaDcOffset: -55);
        var brightFrame = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval: 0, includeDht: true, includeEscapeAcCoeff: false, lumaDcOffset: 55);
        var (darkHeader, _) = ParseJpegHeader(darkFrame.JpegBytes);
        var (brightHeader, _) = ParseJpegHeader(brightFrame.JpegBytes);

        var attach = nvdecType.GetMethod("AttachCurrentThread", BindingFlags.Public | BindingFlags.Instance)!;
        var detach = nvdecType.GetMethod("DetachCurrentThread", BindingFlags.Public | BindingFlags.Instance)!;
        var copyLeased = nvdecType.GetMethod("CopyFrameToD3D11LeasedTexture", BindingFlags.Public | BindingFlags.Instance)!;
        var returnFrame = nvdecType.GetMethod("ReturnFrame", BindingFlags.Public | BindingFlags.Instance)!;

        attach.Invoke(nvdec, null);
        try
        {
            var decodedDark = InvokeNvdecDecode(nvdec, 0, darkFrame.JpegBytes, darkHeader, out var darkErr);
            Assert.NotNull(decodedDark);
            Assert.Null(darkErr);

            using var heldDarkLease = (IDisposable)copyLeased.Invoke(nvdec, [decodedDark, d3dDecoder])!;
            returnFrame.Invoke(nvdec, [decodedDark]);
            var heldDarkPtr = (IntPtr)heldDarkLease.GetType().GetProperty("TexturePointer")!.GetValue(heldDarkLease)!;

            // Wrap well past the 6-slot ring with bright frames while dark lease remains held.
            for (var i = 0; i < 10; i++)
            {
                var decodedBright = InvokeNvdecDecode(nvdec, 0, brightFrame.JpegBytes, brightHeader, out var brightErr);
                Assert.NotNull(decodedBright);
                Assert.Null(brightErr);
                try
                {
                    using var brightLease = (IDisposable)copyLeased.Invoke(nvdec, [decodedBright, d3dDecoder])!;
                    var brightPtr = (IntPtr)brightLease.GetType().GetProperty("TexturePointer")!.GetValue(brightLease)!;
                    Assert.NotEqual(heldDarkPtr, brightPtr);
                }
                finally
                {
                    returnFrame.Invoke(nvdec, [decodedBright]);
                }
            }

            var devPtr = (IntPtr)device.GetType().GetProperty("NativePointer")!.GetValue(device)!;
            var ctxPtr = (IntPtr)context.GetType().GetProperty("NativePointer")!.GetValue(context)!;
            var (actualY, actualUv) = ReadBackNv12Texture(devPtr, ctxPtr, heldDarkPtr, width, height);
            AssertPlaneAccuracy("NvdecHeldDark-Y", darkFrame.ExpectedY, actualY, maxAllowedDiff: 2);
            AssertPlaneAccuracy("NvdecHeldDark-UV", darkFrame.ExpectedUv, actualUv, maxAllowedDiff: 3);
        }
        finally
        {
            detach.Invoke(nvdec, null);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GpuMjpegDecodePipeline_BoundsPreparedBacklog_WhenGpuSubmitStalls(bool strictConsumer)
    {
        var d3dManagerType = RequireType("Sussudio.Services.Gpu.SharedD3DDeviceManager");
        var pipelineType = RequireType("Sussudio.Services.Capture.Mjpeg.GpuMjpegDecodePipeline");
        var probeType = RequireType("Sussudio.Services.Capture.Mjpeg.D3D11GpuMjpegDecoder");

        using var d3dManager = (IDisposable)Activator.CreateInstance(d3dManagerType)!;
        var device = d3dManagerType.GetProperty("Device")!.GetValue(d3dManager)!;
        var probeMethod = probeType.GetMethod("TryProbeSupport", BindingFlags.Public | BindingFlags.Static)!;
        var probeArgs = new object?[] { device, null, false, false };
        if (!(bool)probeMethod.Invoke(null, probeArgs)!)
        {
            return;
        }

        const int width = 320;
        const int height = 192;
        const int reorderCap = 4;
        var sample = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval: 0, includeDht: true, includeEscapeAcCoeff: false);

        using var firstEmitted = new ManualResetEventSlim(false);
        using var releaseSubmit = new ManualResetEventSlim(false);
        var emittedCount = 0;

        using var pipeline = CreateLeasePipeline(
            pipelineType,
            d3dManager,
            width,
            height,
            onLeaseEmit: (_, _, seq) =>
            {
                var count = Interlocked.Increment(ref emittedCount);
                if (count == 1)
                {
                    firstEmitted.Set();
                    releaseSubmit.Wait(TimeSpan.FromSeconds(5));
                }
            },
            fps: 120.0,
            strictFrameConsumerActive: () => strictConsumer,
            allowNvdec: false,
            preparedReorderCapacityOverride: reorderCap);

        var enqueueMethod = pipelineType.GetMethod("EnqueueFrame", BindingFlags.Public | BindingFlags.Instance)!;
        Assert.True(InvokeEnqueueFrame(enqueueMethod, pipeline, sample.JpegBytes, width, height, System.Diagnostics.Stopwatch.GetTimestamp()));
        Assert.True(firstEmitted.Wait(TimeSpan.FromSeconds(5)), "First frame never reached GPU submit thread.");

        var rejectedCount = 0;
        for (var i = 0; i < 64; i++)
        {
            var accepted = InvokeEnqueueFrame(enqueueMethod, pipeline, sample.JpegBytes, width, height, System.Diagnostics.Stopwatch.GetTimestamp());
            if (!accepted)
            {
                rejectedCount++;
            }

            if (i < 16)
            {
                Thread.Sleep(2);
            }
        }

        var timingWhileStalled = pipelineType.GetMethod("GetTimingMetrics", BindingFlags.Public | BindingFlags.Instance)!.Invoke(pipeline, null)!;
        var peakReorder = Convert.ToInt32(timingWhileStalled.GetType().GetProperty("PeakReorderDepth")!.GetValue(timingWhileStalled));
        var currentReorder = Convert.ToInt32(timingWhileStalled.GetType().GetProperty("ReorderBufferDepth")!.GetValue(timingWhileStalled));
        var forceDrops = Convert.ToInt64(timingWhileStalled.GetType().GetProperty("ReorderRingForceDrops")!.GetValue(timingWhileStalled));

        Assert.True(peakReorder <= reorderCap, $"PeakReorderDepth={peakReorder} exceeded bound {reorderCap} (strict={strictConsumer}).");
        Assert.True(currentReorder <= reorderCap, $"ReorderBufferDepth={currentReorder} exceeded bound {reorderCap} (strict={strictConsumer}).");
        Assert.True(
            rejectedCount > 0 || forceDrops > 0,
            $"Expected backpressure rejection or bounded eviction under GPU submit stall (strict={strictConsumer}, rejected={rejectedCount}, forceDrops={forceDrops}).");

        releaseSubmit.Set();
        var tryStopArgs = new object?[] { TimeSpan.FromSeconds(5), null };
        Assert.True((bool)pipelineType.GetMethod("TryStop", BindingFlags.Public | BindingFlags.Instance)!.Invoke(pipeline, tryStopArgs)!);
    }

    [Fact]
    public void GpuMjpegDecodePipeline_DisablesNvdecAfterPersistentInteropFailures_AndFallsBackToD3D11Sparse()
    {
        var d3dManagerType = RequireType("Sussudio.Services.Gpu.SharedD3DDeviceManager");
        var pipelineType = RequireType("Sussudio.Services.Capture.Mjpeg.GpuMjpegDecodePipeline");
        var probeType = RequireType("Sussudio.Services.Capture.Mjpeg.D3D11GpuMjpegDecoder");

        using var d3dManager = (IDisposable)Activator.CreateInstance(d3dManagerType)!;
        var device = d3dManagerType.GetProperty("Device")!.GetValue(d3dManager)!;
        var probeMethod = probeType.GetMethod("TryProbeSupport", BindingFlags.Public | BindingFlags.Static)!;
        var probeArgs = new object?[] { device, null, false, false };
        if (!(bool)probeMethod.Invoke(null, probeArgs)!)
        {
            return;
        }

        const int width = 320;
        const int height = 192;
        var sample = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval: 0, includeDht: true, includeEscapeAcCoeff: false);

        var interopAttempts = 0;
        var emittedFallbackFrames = 0;
        using var fallbackEmitted = new ManualResetEventSlim(false);
        byte[]? fallbackNv12 = null;

        using var pipeline = CreateLeasePipeline(
            pipelineType,
            d3dManager,
            width,
            height,
            onLeaseEmit: (lease, _, _) =>
            {
                var buf = new byte[width * height * 3 / 2];
                if (InvokeLeaseTryReadbackNv12(lease, buf))
                {
                    fallbackNv12 = buf;
                }

                if (Interlocked.Increment(ref emittedFallbackFrames) >= 3)
                {
                    fallbackEmitted.Set();
                }
            },
            fps: 120.0,
            strictFrameConsumerActive: () => true,
            allowNvdec: true,
            onBeforeNvdecInterop: _ =>
            {
                Interlocked.Increment(ref interopAttempts);
                throw new InvalidOperationException("injected_persistent_nvdec_interop_failure");
            });

        var isNvdecProp = pipelineType.GetProperty("IsNvdecActive", BindingFlags.Public | BindingFlags.Instance)!;
        if (!(bool)isNvdecProp.GetValue(pipeline)!)
        {
            // Non-NVIDIA environment where NVDEC is unavailable.
            return;
        }

        var enqueueMethod = pipelineType.GetMethod("EnqueueFrame", BindingFlags.Public | BindingFlags.Instance)!;
        for (var i = 0; i < 16; i++)
        {
            InvokeEnqueueFrame(enqueueMethod, pipeline, sample.JpegBytes, width, height, System.Diagnostics.Stopwatch.GetTimestamp());
            Thread.Sleep(10);
        }

        Assert.True(fallbackEmitted.Wait(TimeSpan.FromSeconds(10)), "Expected pipeline to switch to D3D11 sparse fallback after 5 interop failures.");
        Assert.False((bool)isNvdecProp.GetValue(pipeline)!, "NVDEC should be disabled after 5 consecutive interop failures even when decode workers succeed.");
        Assert.True(Volatile.Read(ref interopAttempts) >= 5, $"Expected at least 5 interop attempts before fallback, got {interopAttempts}.");
        Assert.NotNull(fallbackNv12);
        AssertPlaneAccuracy("Fallback-Y", sample.ExpectedY, fallbackNv12![..(width * height)], maxAllowedDiff: 2);
        AssertPlaneAccuracy("Fallback-UV", sample.ExpectedUv, fallbackNv12[(width * height)..], maxAllowedDiff: 3);

        var tryStopArgs = new object?[] { TimeSpan.FromSeconds(5), null };
        Assert.True((bool)pipelineType.GetMethod("TryStop", BindingFlags.Public | BindingFlags.Instance)!.Invoke(pipeline, tryStopArgs)!);
    }

    [Fact]
    public void GpuMjpegDecodePipeline_StrictConsumerWaitsForDelayedWorker_WhilePreviewSkipsPastDeadline()
    {
        var d3dManagerType = RequireType("Sussudio.Services.Gpu.SharedD3DDeviceManager");
        var pipelineType = RequireType("Sussudio.Services.Capture.Mjpeg.GpuMjpegDecodePipeline");
        var probeType = RequireType("Sussudio.Services.Capture.Mjpeg.D3D11GpuMjpegDecoder");

        using var d3dManager = (IDisposable)Activator.CreateInstance(d3dManagerType)!;
        var device = d3dManagerType.GetProperty("Device")!.GetValue(d3dManager)!;
        var probeMethod = probeType.GetMethod("TryProbeSupport", BindingFlags.Public | BindingFlags.Static)!;
        var probeArgs = new object?[] { device, null, false, false };
        if (!(bool)probeMethod.Invoke(null, probeArgs)!)
        {
            return;
        }

        const int width = 320;
        const int height = 192;
        const int totalFrames = 8;
        var sample = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval: 0, includeDht: true, includeEscapeAcCoeff: false);
        var enqueueMethod = pipelineType.GetMethod("EnqueueFrame", BindingFlags.Public | BindingFlags.Instance)!;

        // 1) Strict consumer active (recording/Flashback): worker delayed 80 ms (> ~21 ms 120fps preview deadline)
        //    must NOT be speculatively skipped.
        var strictSeqs = new List<long>();
        using var strictDone = new ManualResetEventSlim(false);
        using (var strictPipeline = CreateLeasePipeline(
            pipelineType,
            d3dManager,
            width,
            height,
            onLeaseEmit: (_, _, seq) =>
            {
                lock (strictSeqs)
                {
                    strictSeqs.Add(seq);
                    if (strictSeqs.Count >= totalFrames)
                    {
                        strictDone.Set();
                    }
                }
            },
            fps: 120.0,
            strictFrameConsumerActive: () => true,
            allowNvdec: false,
            onBeforeParseWorkerDecode: seq =>
            {
                if (seq == 1)
                {
                    Thread.Sleep(80);
                }
            }))
        {
            for (var i = 0; i < totalFrames; i++)
            {
                Assert.True(InvokeEnqueueFrame(enqueueMethod, strictPipeline, sample.JpegBytes, width, height, System.Diagnostics.Stopwatch.GetTimestamp()));
            }

            Assert.True(strictDone.Wait(TimeSpan.FromSeconds(10)), $"Strict pipeline only emitted {strictSeqs.Count}/{totalFrames} frames.");
            Assert.Equal(Enumerable.Range(0, totalFrames).Select(i => (long)i).ToArray(), strictSeqs);

            var strictTiming = pipelineType.GetMethod("GetTimingMetrics", BindingFlags.Public | BindingFlags.Instance)!.Invoke(strictPipeline, null)!;
            Assert.Equal(0L, Convert.ToInt64(strictTiming.GetType().GetProperty("ReorderSkips")!.GetValue(strictTiming)));
            Assert.Equal(0L, Convert.ToInt64(strictTiming.GetType().GetProperty("TotalDropped")!.GetValue(strictTiming)));
        }

        // 2) Preview-only consumer: worker delayed 140 ms (>> ~21 ms deadline) IS skipped so preview stays responsive.
        var previewSeqs = new List<long>();
        using var seq2Emitted = new ManualResetEventSlim(false);
        using (var previewPipeline = CreateLeasePipeline(
            pipelineType,
            d3dManager,
            width,
            height,
            onLeaseEmit: (_, _, seq) =>
            {
                lock (previewSeqs)
                {
                    previewSeqs.Add(seq);
                    if (seq >= 2)
                    {
                        seq2Emitted.Set();
                    }
                }
            },
            fps: 120.0,
            strictFrameConsumerActive: () => false,
            allowNvdec: false,
            onBeforeParseWorkerDecode: seq =>
            {
                if (seq == 1)
                {
                    Thread.Sleep(140);
                }
            }))
        {
            for (var i = 0; i < totalFrames; i++)
            {
                InvokeEnqueueFrame(enqueueMethod, previewPipeline, sample.JpegBytes, width, height, System.Diagnostics.Stopwatch.GetTimestamp());
            }

            Assert.True(seq2Emitted.Wait(TimeSpan.FromSeconds(5)), "Preview pipeline did not advance past delayed seq=1.");
            var previewTiming = pipelineType.GetMethod("GetTimingMetrics", BindingFlags.Public | BindingFlags.Instance)!.Invoke(previewPipeline, null)!;
            Assert.True(Convert.ToInt64(previewTiming.GetType().GetProperty("ReorderSkips")!.GetValue(previewTiming)) > 0);
        }
    }

    [Fact]
    public void UnifiedVideoCapture_OnGpuMjpegFrameEmitted_ReadsBackNv12ForCpuRecordingSinkFallback()
    {
        const int width = 320;
        const int height = 192;
        var sample = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval: 0, includeDht: true, includeEscapeAcCoeff: false);

        using var gpu = CreateGpuTestContext(width, height);
        using var lease = DecodeFrameLeased(gpu.Decoder, sample.JpegBytes, restartInterval: 0);

        var uvcType = RequireType("Sussudio.Services.Capture.UnifiedVideoCapture");
        var uvc = Activator.CreateInstance(uvcType)!;
        var receivedFrames = new List<byte[]>();
        var rawEncoder = CreateRawFrameCapturingEncoder(frameBytes => receivedFrames.Add(frameBytes));

        // Simulate LibAvEncoder falling back to software ingestion: _recordingActive=true,
        // _recordingEncoder != null, _gpuRecordingEncoder == null.
        SetField(uvc, "_recordingActive", true);
        SetField(uvc, "_recordingEncoder", rawEncoder);
        SetField(uvc, "_gpuRecordingEncoder", null);

        var onGpuEmitted = uvcType.GetMethod("OnGpuMjpegFrameEmitted", BindingFlags.Instance | BindingFlags.NonPublic)!;
        onGpuEmitted.Invoke(uvc, [lease, System.Diagnostics.Stopwatch.GetTimestamp(), 0L]);

        Assert.Single(receivedFrames);
        var nv12 = receivedFrames[0];
        Assert.Equal(width * height * 3 / 2, nv12.Length);
        AssertPlaneAccuracy("CpuFallbackRec-Y", sample.ExpectedY, nv12[..(width * height)], maxAllowedDiff: 1);
        AssertPlaneAccuracy("CpuFallbackRec-UV", sample.ExpectedUv, nv12[(width * height)..], maxAllowedDiff: 2);
        Assert.Equal(1L, Convert.ToInt64(uvcType.GetProperty("VideoFramesWrittenToSink")!.GetValue(uvc)));
        Assert.Equal(1L, Convert.ToInt64(uvcType.GetProperty("RecordingFramesDelivered")!.GetValue(uvc)));
    }

    [Fact]
    public void UnifiedVideoCapture_OnGpuMjpegFrameEmitted_HandsLeasedTextureToGpuEncoderWithoutCpuReadback()
    {
        const int width = 320;
        const int height = 192;
        var darkFrame = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval: 0, includeDht: true, includeEscapeAcCoeff: false, lumaDcOffset: -55);
        var brightFrame = SyntheticJpegEncoder.Encode(width, height, subsamplingMode: 0, restartInterval: 0, includeDht: true, includeEscapeAcCoeff: false, lumaDcOffset: 55);

        using var gpu = CreateGpuTestContext(width, height);
        var heldConsumerLeases = new List<IDisposable>();
        var cpuFallbackCount = 0;

        try
        {
            var uvcType = RequireType("Sussudio.Services.Capture.UnifiedVideoCapture");
            var uvc = Activator.CreateInstance(uvcType)!;
            var rawEncoder = CreateRawFrameCapturingEncoder(_ => Interlocked.Increment(ref cpuFallbackCount));
            var gpuLeaseEncoder = CreateGpuLeaseCapturingEncoder(consumerLease =>
            {
                heldConsumerLeases.Add(consumerLease);
                return true;
            });

            SetField(uvc, "_recordingActive", true);
            SetField(uvc, "_recordingEncoder", rawEncoder);
            SetField(uvc, "_gpuRecordingEncoder", gpuLeaseEncoder);

            var onGpuEmitted = uvcType.GetMethod("OnGpuMjpegFrameEmitted", BindingFlags.Instance | BindingFlags.NonPublic)!;
            IntPtr darkPtr;
            using (var darkLease = DecodeFrameLeased(gpu.Decoder, darkFrame.JpegBytes, restartInterval: 0))
            {
                darkPtr = (IntPtr)darkLease.GetType().GetProperty("TexturePointer")!.GetValue(darkLease)!;
                onGpuEmitted.Invoke(uvc, [darkLease, System.Diagnostics.Stopwatch.GetTimestamp(), 0L]);
            }

            // Producer lease is now disposed, but the recording consumer still holds its child lease.
            Assert.Equal(0, Volatile.Read(ref cpuFallbackCount));
            Assert.Single(heldConsumerLeases);

            // Decode 10 bright frames (> ring size of 6); the held dark texture must remain untouched.
            for (var i = 0; i < 10; i++)
            {
                using var brightLease = DecodeFrameLeased(gpu.Decoder, brightFrame.JpegBytes, restartInterval: 0);
                var brightPtr = (IntPtr)brightLease.GetType().GetProperty("TexturePointer")!.GetValue(brightLease)!;
                Assert.NotEqual(darkPtr, brightPtr);
            }

            var (actualY, actualUv) = ReadBackNv12Texture(gpu.DevicePtr, gpu.ContextPtr, darkPtr, width, height);
            AssertPlaneAccuracy("ConsumerLeased-Y", darkFrame.ExpectedY, actualY, maxAllowedDiff: 1);
            AssertPlaneAccuracy("ConsumerLeased-UV", darkFrame.ExpectedUv, actualUv, maxAllowedDiff: 2);
        }
        finally
        {
            foreach (var held in heldConsumerLeases)
            {
                held.Dispose();
            }
        }
    }

    public static bool CopySpanToCallback(ReadOnlySpan<byte> data, int expectedSize, Action<byte[]> onFrame)
    {
        onFrame(data[..expectedSize].ToArray());
        return true;
    }

    private static object CreateRawFrameCapturingEncoder(Action<byte[]> onFrame)
    {
        var assembly = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Sussudio.Tests"),
            System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect);
        var type = assembly.DefineDynamicModule("GpuMjpegRawFallback")
            .DefineType("RawFrameCapturingEncoder", TypeAttributes.Public | TypeAttributes.Sealed);
        type.DefineDefaultConstructor(MethodAttributes.Public);
        var rawContract = RequireType("Sussudio.Services.Contracts.IRawVideoFrameTryEncoder");
        type.AddInterfaceImplementation(rawContract);
        var source = rawContract.GetMethods().Single();
        var field = type.DefineField("Callback", typeof(Action<byte[]>), FieldAttributes.Public);
        var method = type.DefineMethod(
            source.Name,
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final,
            typeof(bool),
            source.GetParameters().Select(p => p.ParameterType).ToArray());
        var il = method.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, field);
        il.Emit(System.Reflection.Emit.OpCodes.Call, typeof(GpuMjpegDecodeTests).GetMethod(nameof(CopySpanToCallback), BindingFlags.Public | BindingFlags.Static)!);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        type.DefineMethodOverride(method, source);

        var instance = Activator.CreateInstance(type.CreateType()!)!;
        instance.GetType().GetField("Callback")!.SetValue(instance, onFrame);
        return instance;
    }

    private static object CreateGpuLeaseCapturingEncoder(Func<IDisposable, bool> onLease)
    {
        var assembly = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Sussudio.Tests"),
            System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect);
        var type = assembly.DefineDynamicModule("GpuMjpegLeaseCapture")
            .DefineType("GpuLeaseCapturingEncoder", TypeAttributes.Public | TypeAttributes.Sealed);
        type.DefineDefaultConstructor(MethodAttributes.Public);

        var gpuContract = RequireType("Sussudio.Services.Contracts.IGpuVideoFrameTryEncoder");
        var gpuLeaseContract = RequireType("Sussudio.Services.Contracts.IGpuVideoFrameLeaseTryEncoder");
        type.AddInterfaceImplementation(gpuContract);
        type.AddInterfaceImplementation(gpuLeaseContract);

        var gpuSource = gpuContract.GetMethods().Single();
        var gpuMethod = type.DefineMethod(
            gpuSource.Name,
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final,
            typeof(bool),
            gpuSource.GetParameters().Select(p => p.ParameterType).ToArray());
        var gpuIl = gpuMethod.GetILGenerator();
        gpuIl.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_0);
        gpuIl.Emit(System.Reflection.Emit.OpCodes.Ret);
        type.DefineMethodOverride(gpuMethod, gpuSource);

        var field = type.DefineField("Callback", typeof(Func<IDisposable, bool>), FieldAttributes.Public);
        var leaseSource = gpuLeaseContract.GetMethods().Single();
        var leaseMethod = type.DefineMethod(
            leaseSource.Name,
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final,
            typeof(bool),
            leaseSource.GetParameters().Select(p => p.ParameterType).ToArray());
        var leaseIl = leaseMethod.GetILGenerator();
        leaseIl.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        leaseIl.Emit(System.Reflection.Emit.OpCodes.Ldfld, field);
        leaseIl.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        leaseIl.Emit(System.Reflection.Emit.OpCodes.Callvirt, typeof(Func<IDisposable, bool>).GetMethod("Invoke")!);
        leaseIl.Emit(System.Reflection.Emit.OpCodes.Ret);
        type.DefineMethodOverride(leaseMethod, leaseSource);

        var instance = Activator.CreateInstance(type.CreateType()!)!;
        instance.GetType().GetField("Callback")!.SetValue(instance, onLease);
        return instance;
    }

    private static IDisposable DecodeFrameLeased(object decoder, byte[] jpegBytes, int restartInterval)
    {
        var (parsedHeader, parserType) = ParseJpegHeader(jpegBytes);
        if (restartInterval > 0)
        {
            var scanMethod = parserType.GetMethod("TryScanRestartIntervals", BindingFlags.Public | BindingFlags.Static)!;
            Assert.True(InvokeTryScanRestartIntervals(scanMethod, jpegBytes, parsedHeader));
            return InvokeDecodeFromRestartIntervalsLeased(decoder, jpegBytes, parsedHeader);
        }

        var totalBlocks = GetField<int>(parsedHeader, "TotalBlocks");
        var blockMeta = new uint[totalBlocks];
        var blockDc = new short[totalBlocks];
        var sparseTokens = new ushort[Math.Max(4096, totalBlocks * 8)];
        var decodeSparse = parserType.GetMethod("DecodeHuffmanToSparseTokens", BindingFlags.Public | BindingFlags.Static)!;
        var tokenCount = InvokeDecodeSparse(decodeSparse, jpegBytes, parsedHeader, blockMeta, blockDc, sparseTokens);
        Assert.True(tokenCount > 0);

        var gpuDecodeMethod = decoder.GetType().GetMethod("DecodeFromSparseTokensLeased", BindingFlags.Public | BindingFlags.Instance)!;
        return (IDisposable)gpuDecodeMethod.Invoke(decoder, [parsedHeader, blockMeta, blockDc, sparseTokens, tokenCount])!;
    }

    private static IDisposable CreateLeasePipeline(
        Type pipelineType,
        object d3dManager,
        int width,
        int height,
        Action<object, long, long> onLeaseEmit,
        double fps,
        Func<bool>? strictFrameConsumerActive,
        bool allowNvdec,
        int preparedReorderCapacityOverride = 0,
        long preparedQueueByteBudgetOverride = 0,
        Action<long>? onBeforeNvdecInterop = null,
        Action<long>? onBeforeParseWorkerDecode = null)
    {
        var leaseType = RequireType("Sussudio.Services.Contracts.GpuVideoFrameLease");
        var leaseDelegateType = pipelineType.GetNestedType("EmitGpuFrameLeaseCallback", BindingFlags.Public)!;
        var dm = new System.Reflection.Emit.DynamicMethod(
            "InvokeLeaseEmitCallback",
            typeof(void),
            [typeof(Action<object, long, long>), leaseType, typeof(long), typeof(long)],
            typeof(GpuMjpegDecodeTests).Module,
            skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_3);
        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, typeof(Action<object, long, long>).GetMethod("Invoke")!);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var emitDelegate = dm.CreateDelegate(leaseDelegateType, onLeaseEmit);

        var ctor = pipelineType.GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            [
                d3dManager.GetType(),
                typeof(int),
                typeof(int),
                leaseDelegateType,
                typeof(Action<Exception>),
                typeof(double),
                typeof(Func<bool>),
                typeof(bool),
                typeof(int),
                typeof(long),
                typeof(Action<long>),
                typeof(Action<long>)
            ],
            null)!;

        return (IDisposable)ctor.Invoke([
            d3dManager,
            width,
            height,
            emitDelegate,
            null,
            fps,
            strictFrameConsumerActive,
            allowNvdec,
            preparedReorderCapacityOverride,
            preparedQueueByteBudgetOverride,
            onBeforeNvdecInterop,
            onBeforeParseWorkerDecode]);
    }

    private sealed class GpuTestContext : IDisposable
    {
        public required IDisposable D3DManager { get; init; }
        public required IDisposable Decoder { get; init; }
        public required IntPtr DevicePtr { get; init; }
        public required IntPtr ContextPtr { get; init; }

        public void Dispose()
        {
            Decoder.Dispose();
            D3DManager.Dispose();
        }
    }

    private static GpuTestContext CreateGpuTestContext(int width, int height)
    {
        var d3dManagerType = RequireType("Sussudio.Services.Gpu.SharedD3DDeviceManager");
        var decoderType = RequireType("Sussudio.Services.Capture.Mjpeg.D3D11GpuMjpegDecoder");
        var d3dManager = (IDisposable)Activator.CreateInstance(d3dManagerType)!;
        try
        {
            var deviceObj = d3dManagerType.GetProperty("Device")!.GetValue(d3dManager)!;
            var contextObj = d3dManagerType.GetProperty("ImmediateContext")!.GetValue(d3dManager)!;
            var devicePtr = (IntPtr)deviceObj.GetType().GetProperty("NativePointer")!.GetValue(deviceObj)!;
            var contextPtr = (IntPtr)contextObj.GetType().GetProperty("NativePointer")!.GetValue(contextObj)!;

            var probeMethod = decoderType.GetMethod("TryProbeSupport", BindingFlags.Public | BindingFlags.Static)!;
            var hwProbeArgs = new object?[] { deviceObj, null, false, false };
            var allowSoftware = !(bool)probeMethod.Invoke(null, hwProbeArgs)!;

            var decoder = (IDisposable)Activator.CreateInstance(
                decoderType,
                d3dManager,
                width,
                height,
                6,
                allowSoftware)!;

            return new GpuTestContext
            {
                D3DManager = d3dManager,
                Decoder = decoder,
                DevicePtr = devicePtr,
                ContextPtr = contextPtr,
            };
        }
        catch
        {
            d3dManager.Dispose();
            throw;
        }
    }

    private static (object Header, Type ParserType) ParseJpegHeader(byte[] jpegBytes)
    {
        var parserType = RequireType("Sussudio.Services.Capture.Mjpeg.JpegFrameParser");
        var headerType = RequireType("Sussudio.Services.Capture.Mjpeg.JpegParsedFrameHeader");
        var header = Activator.CreateInstance(headerType)!;
        Assert.True(TryParseHeaderRaw(parserType, jpegBytes, header, out var err), $"TryParseHeader failed: {err}");
        return (header, parserType);
    }

    // Reflection cannot directly invoke ReadOnlySpan<byte> parameters via MethodInfo.Invoke;
    // compiling a tiny typed delegate keeps invocation clean and fast.
    private delegate bool TryParseHeaderDelegate(ReadOnlySpan<byte> data, object header, out string? errorReason);
    private delegate bool TryScanRestartDelegate(ReadOnlySpan<byte> data, object header);
    private delegate int DecodeSparseDelegate(ReadOnlySpan<byte> data, object header, uint[] blockMeta, short[] blockDc, ushort[] sparseOut);
    private delegate IntPtr DecodeRestartDelegate(object decoder, ReadOnlySpan<byte> data, object header);
    private delegate IDisposable DecodeRestartLeasedDelegate(object decoder, ReadOnlySpan<byte> data, object header);
    private delegate bool LeaseReadbackDelegate(object lease, Span<byte> destination);
    private delegate bool EnqueueFrameDelegate(object pipeline, ReadOnlySpan<byte> data, int width, int height, long arrivalTick);

    private static bool TryParseHeaderRaw(Type parserType, byte[] data, object header, out string? errorReason)
    {
        var method = parserType.GetMethod("TryParseHeader", BindingFlags.Public | BindingFlags.Static)!;
        var dm = new System.Reflection.Emit.DynamicMethod(
            "InvokeTryParseHeader",
            typeof(bool),
            [typeof(ReadOnlySpan<byte>), typeof(object), typeof(string).MakeByRefType()],
            typeof(GpuMjpegDecodeTests).Module,
            skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, method.GetParameters()[1].ParameterType);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Call, method);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var del = (TryParseHeaderDelegate)dm.CreateDelegate(typeof(TryParseHeaderDelegate));
        return del(data, header, out errorReason);
    }

    private static bool InvokeTryScanRestartIntervals(MethodInfo method, byte[] data, object header)
    {
        var dm = new System.Reflection.Emit.DynamicMethod(
            "InvokeTryScanRestart",
            typeof(bool),
            [typeof(ReadOnlySpan<byte>), typeof(object)],
            typeof(GpuMjpegDecodeTests).Module,
            skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, method.GetParameters()[1].ParameterType);
        il.Emit(System.Reflection.Emit.OpCodes.Call, method);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var del = (TryScanRestartDelegate)dm.CreateDelegate(typeof(TryScanRestartDelegate));
        return del(data, header);
    }

    private static int InvokeDecodeSparse(MethodInfo method, byte[] data, object header, uint[] blockMeta, short[] blockDc, ushort[] sparseOut)
    {
        var dm = new System.Reflection.Emit.DynamicMethod(
            "InvokeDecodeSparse",
            typeof(int),
            [typeof(ReadOnlySpan<byte>), typeof(object), typeof(uint[]), typeof(short[]), typeof(ushort[])],
            typeof(GpuMjpegDecodeTests).Module,
            skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, method.GetParameters()[1].ParameterType);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_3);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_S, (byte)4);
        il.Emit(System.Reflection.Emit.OpCodes.Call, method);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var del = (DecodeSparseDelegate)dm.CreateDelegate(typeof(DecodeSparseDelegate));
        return del(data, header, blockMeta, blockDc, sparseOut);
    }

    private static IntPtr InvokeDecodeFromRestartIntervals(object decoder, byte[] data, object header)
    {
        var method = decoder.GetType().GetMethod("DecodeFromRestartIntervals", BindingFlags.Public | BindingFlags.Instance)!;
        var dm = new System.Reflection.Emit.DynamicMethod(
            "InvokeDecodeRestart",
            typeof(IntPtr),
            [typeof(object), typeof(ReadOnlySpan<byte>), typeof(object)],
            typeof(GpuMjpegDecodeTests).Module,
            skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, decoder.GetType());
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, method.GetParameters()[1].ParameterType);
        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, method);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var del = (DecodeRestartDelegate)dm.CreateDelegate(typeof(DecodeRestartDelegate));
        return del(decoder, data, header);
    }

    private static IDisposable InvokeDecodeFromRestartIntervalsLeased(object decoder, byte[] data, object header)
    {
        var method = decoder.GetType().GetMethod("DecodeFromRestartIntervalsLeased", BindingFlags.Public | BindingFlags.Instance)!;
        var dm = new System.Reflection.Emit.DynamicMethod(
            "InvokeDecodeRestartLeased",
            typeof(IDisposable),
            [typeof(object), typeof(ReadOnlySpan<byte>), typeof(object)],
            typeof(GpuMjpegDecodeTests).Module,
            skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, decoder.GetType());
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, method.GetParameters()[1].ParameterType);
        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, method);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var del = (DecodeRestartLeasedDelegate)dm.CreateDelegate(typeof(DecodeRestartLeasedDelegate));
        return del(decoder, data, header);
    }

    private static bool InvokeLeaseTryReadbackNv12(object lease, byte[] destination)
    {
        var method = lease.GetType().GetMethod("TryReadbackNv12", BindingFlags.Public | BindingFlags.Instance)!;
        var dm = new System.Reflection.Emit.DynamicMethod(
            "InvokeLeaseReadbackNv12",
            typeof(bool),
            [typeof(object), typeof(Span<byte>)],
            typeof(GpuMjpegDecodeTests).Module,
            skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, lease.GetType());
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, method);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var del = (LeaseReadbackDelegate)dm.CreateDelegate(typeof(LeaseReadbackDelegate));
        return del(lease, destination);
    }

    private static bool InvokeEnqueueFrame(MethodInfo method, object pipeline, byte[] data, int width, int height, long arrivalTick)
    {
        var dm = new System.Reflection.Emit.DynamicMethod(
            "InvokeEnqueueFrame",
            typeof(bool),
            [typeof(object), typeof(ReadOnlySpan<byte>), typeof(int), typeof(int), typeof(long)],
            typeof(GpuMjpegDecodeTests).Module,
            skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, pipeline.GetType());
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_3);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_S, (byte)4);
        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, method);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var del = (EnqueueFrameDelegate)dm.CreateDelegate(typeof(EnqueueFrameDelegate));
        return del(pipeline, data, width, height, arrivalTick);
    }

    private delegate bool NvdecDecodeDelegate(object nvdec, int workerIndex, ReadOnlySpan<byte> data, object header, out object? frame, out string? err);

    private static object? InvokeNvdecDecode(object nvdec, int workerIndex, byte[] data, object header, out string? err)
    {
        var method = nvdec.GetType().GetMethod("TryDecodeOnWorker", BindingFlags.Public | BindingFlags.Instance)!;
        var frameParamType = method.GetParameters()[3].ParameterType.GetElementType()!;
        var dm = new System.Reflection.Emit.DynamicMethod(
            "InvokeNvdecDecode",
            typeof(bool),
            [typeof(object), typeof(int), typeof(ReadOnlySpan<byte>), typeof(object), typeof(object).MakeByRefType(), typeof(string).MakeByRefType()],
            typeof(GpuMjpegDecodeTests).Module,
            skipVisibility: true);
        var il = dm.GetILGenerator();
        var frameLocal = il.DeclareLocal(frameParamType);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, nvdec.GetType());
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_3);
        il.Emit(System.Reflection.Emit.OpCodes.Castclass, method.GetParameters()[2].ParameterType);
        il.Emit(System.Reflection.Emit.OpCodes.Ldloca, frameLocal);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_S, (byte)5);
        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, method);
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_S, (byte)4);
        il.Emit(System.Reflection.Emit.OpCodes.Ldloc, frameLocal);
        il.Emit(System.Reflection.Emit.OpCodes.Stind_Ref);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        var del = (NvdecDecodeDelegate)dm.CreateDelegate(typeof(NvdecDecodeDelegate));
        var ok = del(nvdec, workerIndex, data, header, out var frame, out err);
        return ok ? frame : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public uint SampleCount, SampleQuality;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11MappedSubresource
    {
        public IntPtr DataPointer;
        public uint RowPitch;
        public uint DepthPitch;
    }

    private static unsafe (byte[] Y, byte[] Uv) ReadBackNv12Texture(IntPtr devicePtr, IntPtr contextPtr, IntPtr nv12TexturePtr, int width, int height)
    {
        var devVt = *(IntPtr**)devicePtr;
        var ctxVt = *(IntPtr**)contextPtr;
        var createTex = (delegate* unmanaged[Stdcall]<IntPtr, D3D11Texture2DDesc*, IntPtr, out IntPtr, int>)devVt[5];
        var mapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, out D3D11MappedSubresource, int>)ctxVt[14];
        var unmapFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)ctxVt[15];
        var copyRes = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)ctxVt[47];

        var stagingDesc = new D3D11Texture2DDesc
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = 103, // DXGI_FORMAT_NV12
            SampleCount = 1,
            SampleQuality = 0,
            Usage = 3, // D3D11_USAGE_STAGING
            BindFlags = 0,
            CPUAccessFlags = 0x20000, // D3D11_CPU_ACCESS_READ
            MiscFlags = 0,
        };

        var hr = createTex(devicePtr, &stagingDesc, IntPtr.Zero, out var stagingPtr);
        Assert.Equal(0, hr);
        try
        {
            copyRes(contextPtr, stagingPtr, nv12TexturePtr);
            hr = mapFn(contextPtr, stagingPtr, 0, 1 /* D3D11_MAP_READ */, 0, out var mapped);
            Assert.Equal(0, hr);
            try
            {
                var yPlane = new byte[width * height];
                var uvPlane = new byte[width * (height / 2)];
                var srcBase = (byte*)mapped.DataPointer;
                var pitch = (int)mapped.RowPitch;

                for (var row = 0; row < height; row++)
                {
                    Marshal.Copy((IntPtr)(srcBase + row * pitch), yPlane, row * width, width);
                }

                var uvBase = srcBase + height * pitch;
                for (var row = 0; row < height / 2; row++)
                {
                    Marshal.Copy((IntPtr)(uvBase + row * pitch), uvPlane, row * width, width);
                }

                return (yPlane, uvPlane);
            }
            finally
            {
                unmapFn(contextPtr, stagingPtr, 0);
            }
        }
        finally
        {
            if (stagingPtr != IntPtr.Zero)
            {
                Marshal.Release(stagingPtr);
            }
        }
    }

    private static void AssertPlaneAccuracy(string label, byte[] expected, byte[] actual, int maxAllowedDiff)
    {
        Assert.Equal(expected.Length, actual.Length);
        var maxDiff = 0;
        var sumSq = 0L;
        for (var i = 0; i < expected.Length; i++)
        {
            var d = Math.Abs(expected[i] - actual[i]);
            if (d > maxDiff)
            {
                maxDiff = d;
            }

            sumSq += d * d;
        }

        var mse = sumSq / (double)expected.Length;
        var psnr = mse == 0 ? 999.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);
        Assert.True(maxDiff <= maxAllowedDiff, $"{label} maxDiff={maxDiff} exceeded {maxAllowedDiff} (PSNR={psnr:F2} dB)");
        Assert.True(psnr >= 48.0, $"{label} PSNR={psnr:F2} dB was below 48 dB.");
    }

    private static Type RequireType(string typeName)
        => SussudioAssembly.Load().GetType(typeName, throwOnError: true)!;

    private static T GetField<T>(object instance, string fieldName)
        => (T)instance.GetType().GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(instance)!;

    private static void SetField(object instance, string fieldName, object? value)
        => instance.GetType().GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(instance, value);

    /// <summary>
    /// Minimal deterministic baseline JPEG encoder (Annex K Huffman tables + SOF0 + optional DRI/RST)
    /// paired with exact double-precision 8x8 reference IDCT so GPU decoder tests run hermetically
    /// without external media files or codec DLLs.
    /// </summary>
    private static class SyntheticJpegEncoder
    {
        private static readonly byte[] ZigZag =
        [
             0,  1,  8, 16,  9,  2,  3, 10, 17, 24, 32, 25, 18, 11,  4,  5,
            12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13,  6,  7, 14, 21, 28,
            35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
            58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
        ];

        private static readonly byte[] DcLumaBits = [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
        private static readonly byte[] DcLumaVals = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
        private static readonly byte[] DcChromaBits = [0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0];
        private static readonly byte[] DcChromaVals = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
        private static readonly byte[] AcLumaBits = [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 125];
        private static readonly byte[] AcLumaVals =
        [
            0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
            0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08, 0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0,
            0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16, 0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
            0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
            0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
            0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
            0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7,
            0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5,
            0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
            0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8,
            0xf9, 0xfa
        ];
        private static readonly byte[] AcChromaBits = [0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 119];
        private static readonly byte[] AcChromaVals =
        [
            0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71,
            0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91, 0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0,
            0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34, 0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
            0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48,
            0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68,
            0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
            0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5,
            0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3,
            0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
            0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8,
            0xf9, 0xfa
        ];

        private static readonly (int Code, int Len)[] DcYEnc = BuildEncodeTable(DcLumaBits, DcLumaVals);
        private static readonly (int Code, int Len)[] DcCEnc = BuildEncodeTable(DcChromaBits, DcChromaVals);
        private static readonly (int Code, int Len)[] AcYEnc = BuildEncodeTable(AcLumaBits, AcLumaVals);
        private static readonly (int Code, int Len)[] AcCEnc = BuildEncodeTable(AcChromaBits, AcChromaVals);
        private static readonly double[,] CosTable = BuildCosTable();

        public sealed record EncodedSample(byte[] JpegBytes, byte[] ExpectedY, byte[] ExpectedUv);

        public static EncodedSample Encode(
            int width,
            int height,
            int subsamplingMode,
            int restartInterval,
            bool includeDht,
            bool includeEscapeAcCoeff,
            int lumaDcOffset = 0)
        {
            var (h0, v0, lumaBlocks) = subsamplingMode switch
            {
                0 => (2, 2, 4),
                1 => (2, 1, 2),
                _ => (1, 1, 1)
            };

            var mcuW = h0 * 8;
            var mcuH = v0 * 8;
            var mcusX = (width + mcuW - 1) / mcuW;
            var mcusY = (height + mcuH - 1) / mcuH;
            var totalMcus = mcusX * mcusY;

            // Distinct Y, Cb, Cr quant tables to exercise all three tables in the GPU shader.
            var quantY = new byte[64];
            var quantCb = new byte[64];
            var quantCr = new byte[64];
            for (var i = 0; i < 64; i++)
            {
                quantY[i] = (byte)(i == 0 ? 4 : 2);
                quantCb[i] = (byte)(i == 0 ? 6 : 3);
                quantCr[i] = (byte)(i == 0 ? 5 : 4);
            }

            using var ms = new MemoryStream(width * height / 4);
            ms.WriteByte(0xFF); ms.WriteByte(0xD8); // SOI

            WriteDqt(ms, 0, quantY);
            WriteDqt(ms, 1, quantCb);
            WriteDqt(ms, 2, quantCr);

            // SOF0
            ms.WriteByte(0xFF); ms.WriteByte(0xC0);
            WriteBe16(ms, 17);
            ms.WriteByte(8);
            WriteBe16(ms, height);
            WriteBe16(ms, width);
            ms.WriteByte(3);
            ms.WriteByte(1); ms.WriteByte((byte)((h0 << 4) | v0)); ms.WriteByte(0);
            ms.WriteByte(2); ms.WriteByte(0x11); ms.WriteByte(1);
            ms.WriteByte(3); ms.WriteByte(0x11); ms.WriteByte(2);

            if (includeDht)
            {
                WriteDht(ms, 0x00, DcLumaBits, DcLumaVals);
                WriteDht(ms, 0x01, DcChromaBits, DcChromaVals);
                WriteDht(ms, 0x10, AcLumaBits, AcLumaVals);
                WriteDht(ms, 0x11, AcChromaBits, AcChromaVals);
            }

            if (restartInterval > 0)
            {
                ms.WriteByte(0xFF); ms.WriteByte(0xDD);
                WriteBe16(ms, 4);
                WriteBe16(ms, restartInterval);
            }

            // SOS
            ms.WriteByte(0xFF); ms.WriteByte(0xDA);
            WriteBe16(ms, 12);
            ms.WriteByte(3);
            ms.WriteByte(1); ms.WriteByte(0x00);
            ms.WriteByte(2); ms.WriteByte(0x11);
            ms.WriteByte(3); ms.WriteByte(0x11);
            ms.WriteByte(0); ms.WriteByte(63); ms.WriteByte(0);

            var expectedY = new byte[width * height];
            var expectedUv = new byte[width * (height / 2)];
            var bw = new BitWriter(ms);
            var dcY = 0; var dcCb = 0; var dcCr = 0;
            var rstMod = 0;
            var zz = new int[64];
            var cbPixels = new byte[64];
            var crPixels = new byte[64];
            var yPixels = new byte[64];

            for (var mcuIdx = 0; mcuIdx < totalMcus; mcuIdx++)
            {
                var mx = mcuIdx % mcusX;
                var my = mcuIdx / mcusX;

                for (var b = 0; b < lumaBlocks; b++)
                {
                    Array.Clear(zz);
                    var dc = (((mx * 7 + my * 13 + b * 19) % 160) - 80) + lumaDcOffset;
                    zz[0] = dc;
                    zz[1] = ((mx + b) % 15) - 7;
                    zz[2] = ((my + b) % 15) - 7;
                    zz[9] = ((mx ^ my) % 11) - 5;
                    if (includeEscapeAcCoeff && mcuIdx == 0 && b == 0)
                    {
                        // Category-10 AC coefficient (|ac| > 511) exercises lossless escape path.
                        zz[3] = 520;
                        zz[4] = -530;
                    }

                    EncodeBlock(bw, zz, ref dcY, DcYEnc, AcYEnc);
                    ReferenceIdct8x8(zz, quantY, yPixels);

                    var bx = mx * mcuW + (subsamplingMode == 0 ? (b & 1) * 8 : (subsamplingMode == 1 ? b * 8 : 0));
                    var by = my * mcuH + (subsamplingMode == 0 ? (b >> 1) * 8 : 0);
                    for (var r = 0; r < 8; r++)
                    {
                        var py = by + r;
                        if (py >= height) continue;
                        for (var c = 0; c < 8; c++)
                        {
                            var px = bx + c;
                            if (px >= width) continue;
                            expectedY[py * width + px] = yPixels[r * 8 + c];
                        }
                    }
                }

                // Cb
                Array.Clear(zz);
                zz[0] = ((mx * 5 - my * 3) % 80) - 40;
                zz[1] = (mx % 9) - 4;
                EncodeBlock(bw, zz, ref dcCb, DcCEnc, AcCEnc);
                ReferenceIdct8x8(zz, quantCb, cbPixels);

                // Cr
                Array.Clear(zz);
                zz[0] = ((my * 7 - mx * 4) % 80) - 40;
                zz[2] = (my % 9) - 4;
                EncodeBlock(bw, zz, ref dcCr, DcCEnc, AcCEnc);
                ReferenceIdct8x8(zz, quantCr, crPixels);

                WriteExpectedUv(expectedUv, width, height, subsamplingMode, mx, my, cbPixels, crPixels);

                if (restartInterval > 0 && ((mcuIdx + 1) % restartInterval) == 0 && (mcuIdx + 1) < totalMcus)
                {
                    bw.FlushWithOnes();
                    ms.WriteByte(0xFF);
                    ms.WriteByte((byte)(0xD0 + (rstMod & 7)));
                    rstMod++;
                    dcY = 0; dcCb = 0; dcCr = 0;
                }
            }

            bw.FlushWithOnes();
            ms.WriteByte(0xFF); ms.WriteByte(0xD9); // EOI
            return new EncodedSample(ms.ToArray(), expectedY, expectedUv);
        }

        private static void WriteExpectedUv(
            byte[] expectedUv, int width, int height, int subsamplingMode,
            int mx, int my, byte[] cbPixels, byte[] crPixels)
        {
            var uvW = width / 2;
            var uvH = height / 2;
            if (subsamplingMode == 0)
            {
                for (var r = 0; r < 8; r++)
                {
                    var uy = my * 8 + r;
                    if (uy >= uvH) continue;
                    for (var c = 0; c < 8; c++)
                    {
                        var ux = mx * 8 + c;
                        if (ux >= uvW) continue;
                        expectedUv[uy * width + ux * 2] = cbPixels[r * 8 + c];
                        expectedUv[uy * width + ux * 2 + 1] = crPixels[r * 8 + c];
                    }
                }
            }
            else if (subsamplingMode == 1)
            {
                for (var r = 0; r < 4; r++)
                {
                    var uy = my * 4 + r;
                    if (uy >= uvH) continue;
                    for (var c = 0; c < 8; c++)
                    {
                        var ux = mx * 8 + c;
                        if (ux >= uvW) continue;
                        expectedUv[uy * width + ux * 2] = (byte)Math.Round(0.5 * (cbPixels[(r * 2) * 8 + c] + cbPixels[(r * 2 + 1) * 8 + c]));
                        expectedUv[uy * width + ux * 2 + 1] = (byte)Math.Round(0.5 * (crPixels[(r * 2) * 8 + c] + crPixels[(r * 2 + 1) * 8 + c]));
                    }
                }
            }
            else
            {
                for (var r = 0; r < 4; r++)
                {
                    var uy = my * 4 + r;
                    if (uy >= uvH) continue;
                    for (var c = 0; c < 4; c++)
                    {
                        var ux = mx * 4 + c;
                        if (ux >= uvW) continue;
                        var cb = 0.25 * (cbPixels[(r * 2) * 8 + c * 2] + cbPixels[(r * 2) * 8 + c * 2 + 1] +
                                         cbPixels[(r * 2 + 1) * 8 + c * 2] + cbPixels[(r * 2 + 1) * 8 + c * 2 + 1]);
                        var cr = 0.25 * (crPixels[(r * 2) * 8 + c * 2] + crPixels[(r * 2) * 8 + c * 2 + 1] +
                                         crPixels[(r * 2 + 1) * 8 + c * 2] + crPixels[(r * 2 + 1) * 8 + c * 2 + 1]);
                        expectedUv[uy * width + ux * 2] = (byte)Math.Round(cb);
                        expectedUv[uy * width + ux * 2 + 1] = (byte)Math.Round(cr);
                    }
                }
            }
        }

        private static void ReferenceIdct8x8(int[] zz, byte[] quantZz, byte[] dst)
        {
            var deq = new double[64];
            for (var i = 0; i < 64; i++)
            {
                deq[ZigZag[i]] = zz[i] * quantZz[i];
            }

            var invSqrt2 = 1.0 / Math.Sqrt(2.0);
            for (var y = 0; y < 8; y++)
            {
                for (var x = 0; x < 8; x++)
                {
                    var sum = 0.0;
                    for (var v = 0; v < 8; v++)
                    {
                        var cv = v == 0 ? invSqrt2 : 1.0;
                        var cosY = CosTable[y, v];
                        for (var u = 0; u < 8; u++)
                        {
                            var coeff = deq[v * 8 + u];
                            if (coeff == 0.0) continue;
                            var cu = u == 0 ? invSqrt2 : 1.0;
                            sum += cu * cv * coeff * CosTable[x, u] * cosY;
                        }
                    }

                    var val = Math.Clamp(sum * 0.25 + 128.0, 0.0, 255.0);
                    dst[y * 8 + x] = (byte)Math.Round(val);
                }
            }
        }

        private static double[,] BuildCosTable()
        {
            var t = new double[8, 8];
            for (var i = 0; i < 8; i++)
            {
                for (var k = 0; k < 8; k++)
                {
                    t[i, k] = Math.Cos((2 * i + 1) * k * Math.PI / 16.0);
                }
            }

            return t;
        }

        private static void EncodeBlock(BitWriter bw, int[] zz, ref int dcPred, (int Code, int Len)[] dcEnc, (int Code, int Len)[] acEnc)
        {
            var diff = zz[0] - dcPred;
            dcPred = zz[0];
            var dcCat = Category(diff);
            bw.WriteBits(dcEnc[dcCat].Code, dcEnc[dcCat].Len);
            if (dcCat > 0)
            {
                bw.WriteBits(AmplitudeBits(diff, dcCat), dcCat);
            }

            var zeroRun = 0;
            for (var k = 1; k < 64; k++)
            {
                var val = zz[k];
                if (val == 0)
                {
                    zeroRun++;
                    continue;
                }

                while (zeroRun >= 16)
                {
                    bw.WriteBits(acEnc[0xF0].Code, acEnc[0xF0].Len);
                    zeroRun -= 16;
                }

                var cat = Category(val);
                var sym = (zeroRun << 4) | cat;
                bw.WriteBits(acEnc[sym].Code, acEnc[sym].Len);
                bw.WriteBits(AmplitudeBits(val, cat), cat);
                zeroRun = 0;
            }

            if (zeroRun > 0)
            {
                bw.WriteBits(acEnc[0x00].Code, acEnc[0x00].Len);
            }
        }

        private static int Category(int v)
        {
            var a = Math.Abs(v);
            var cat = 0;
            while (a > 0)
            {
                cat++;
                a >>= 1;
            }

            return cat;
        }

        private static int AmplitudeBits(int v, int cat)
            => v >= 0 ? v : v + ((1 << cat) - 1);

        private static (int Code, int Len)[] BuildEncodeTable(byte[] bits16, byte[] vals)
        {
            var enc = new (int Code, int Len)[256];
            var code = 0;
            var idx = 0;
            for (var len = 1; len <= 16; len++)
            {
                for (var k = 0; k < bits16[len - 1]; k++)
                {
                    enc[vals[idx++]] = (code, len);
                    code++;
                }

                code <<= 1;
            }

            return enc;
        }

        private static void WriteDqt(Stream s, byte id, byte[] qZz)
        {
            s.WriteByte(0xFF); s.WriteByte(0xDB);
            WriteBe16(s, 67);
            s.WriteByte(id);
            s.Write(qZz, 0, 64);
        }

        private static void WriteDht(Stream s, byte tcTh, byte[] bits16, byte[] vals)
        {
            s.WriteByte(0xFF); s.WriteByte(0xC4);
            WriteBe16(s, 2 + 1 + 16 + vals.Length);
            s.WriteByte(tcTh);
            s.Write(bits16, 0, 16);
            s.Write(vals, 0, vals.Length);
        }

        private static void WriteBe16(Stream s, int v)
        {
            s.WriteByte((byte)((v >> 8) & 0xFF));
            s.WriteByte((byte)(v & 0xFF));
        }

        private sealed class BitWriter
        {
            private readonly Stream _stream;
            private ulong _buf;
            private int _count;

            public BitWriter(Stream stream) => _stream = stream;

            public void WriteBits(int bits, int length)
            {
                _buf = (_buf << length) | ((uint)bits & ((1UL << length) - 1UL));
                _count += length;
                while (_count >= 8)
                {
                    _count -= 8;
                    var b = (byte)((_buf >> _count) & 0xFF);
                    _stream.WriteByte(b);
                    if (b == 0xFF)
                    {
                        _stream.WriteByte(0x00);
                    }
                }
            }

            public void FlushWithOnes()
            {
                if (_count > 0)
                {
                    var pad = 8 - _count;
                    WriteBits((1 << pad) - 1, pad);
                }
            }
        }
    }
}
