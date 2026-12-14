using System;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Sussudio.Models;
using Sussudio.Services.Audio;
using Sussudio.Services.Capture.Mjpeg;
using Sussudio.Services.Contracts;
using Sussudio.Services.Flashback;
using Sussudio.Services.Gpu;
using Sussudio.Services.Performance;
using Sussudio.Services.Preview;
using Sussudio.Services.Recording;
using Sussudio.Services.Runtime;
using Sussudio.Services.Telemetry;

namespace Sussudio.Services.Capture;

// Owns the single source-reader session used by both preview and recording.
// The important contract is fan-out: capture frames arrive once, then this
// class routes them to the live preview sink, optional Flashback sink, and
// optional user recording sink without starting a second device session.
internal sealed class UnifiedVideoCapture : IAsyncDisposable, ILiveVideoSource
{
    private readonly object _sync = new();
    private MfSourceReaderVideoCapture? _capture;
    private SharedD3DDeviceManager? _d3dManager;
    private bool _ownsD3DManager = true;
    private CancellationTokenSource? _readCts;
    private IPreviewFrameSink? _previewSink;
    private IRawVideoFrameTryEncoder? _recordingEncoder;
    private IGpuVideoFrameTryEncoder? _gpuRecordingEncoder;
    private FlashbackEncoderSink? _flashbackSink;
    private ParallelMjpegDecodePipeline? _mjpegPipeline;
    private GpuMjpegDecodePipeline? _gpuMjpegPipeline;
    private MjpegPreviewJitterBuffer? _mjpegPreviewJitterBuffer;
    private readonly FrameLedger _frameLedger = new();
    private readonly VisualCadenceTracker _visualCadenceTracker = new(cropLeft: 0.25, cropTop: 0.25, cropWidth: 0.5, cropHeight: 0.5);
    private readonly VisualCadenceTracker _visualCenterCadenceTracker = new(
        sampleColumns: 320,
        sampleRows: 180,
        cropLeft: 0.375,
        cropTop: 0.375,
        cropWidth: 0.25,
        cropHeight: 0.25);
    private bool _started;
    private bool _recordingActive;
    private bool _flashbackRecordingAccountingActive;
    private long _flashbackRecordingLastAcceptedSequence = -1;
    private long _flashbackRecordingSequenceGaps;
    private bool _disposed;
    private int _disposeStarted;
    private bool _isP010;
    private bool _isHighFrameRateMjpegMode;
    private bool _isGpuNativeMjpegDecodeActive;
    private bool _preferGpuMjpegDecode;
    private bool _strictPreviewTextureRequired;
    private int _fatalErrorSignaled;
    private int _consecutiveTextureFailures;
    private int _visualCadenceCpuDataUnavailable;
    private int _gpuMjpegCpuReadbackLogged;
    private long _gpuMjpegCpuReadbackFailures;
    private const int MaxConsecutiveTextureFailures = 5;
    private int _width;
    private int _height;
    private double _fps;
    private string _nativeInputFormat = "unknown";
    private string _negotiatedFormat = "unknown";
    private long _videoFramesArrived;
    private long _validVideoFramesDelivered;
    private long _videoFramesDropped;
    private long _livePreviewPresentId;
    private long _videoFramesWrittenToSink;
    private long _recordingFramesDelivered;
    private long _recordingFramesRejected;
    private long _recordingQueueRejectedFrames;
    private long _lastVideoFrameArrivedTick;
    private Action<string>? _pixelFormatDetectedCallback;
    private int _pixelFormatObserverFired;
    private PixelFormatObservation? _pixelFormatObservation;

    // A format notification is evidence from an actual frame callback. It is
    // sampled once per source session, not once per recording or for every frame.
    internal sealed record PixelFormatObservation(string PixelFormat);

    internal PixelFormatObservation? GetPixelFormatObservation()
        => Volatile.Read(ref _pixelFormatObservation);
    private volatile bool _previewSuppressed;
    private readonly bool _pooledCpuFanoutEnabled =
        EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_CAPTURE_POOLED_FANOUT", 1, 0, 1) != 0;

    public bool IsP010 => Volatile.Read(ref _isP010);
    public int Width => Volatile.Read(ref _width);
    public int Height => Volatile.Read(ref _height);
    public double Fps => Volatile.Read(ref _fps);
    public bool IsHighFrameRateMjpegMode => Volatile.Read(ref _isHighFrameRateMjpegMode);
    public bool IsGpuNativeMjpegDecodeActive => Volatile.Read(ref _isGpuNativeMjpegDecodeActive);
    public bool IsSoftwareMjpegPipelineActive => Volatile.Read(ref _mjpegPipeline) != null;
    public bool IsGpuMjpegPipelineActive => Volatile.Read(ref _gpuMjpegPipeline) != null;
    public bool PreferGpuMjpegDecode => Volatile.Read(ref _preferGpuMjpegDecode);
    public bool IsD3DOutputEnabled =>
        Volatile.Read(ref _capture)?.IsD3DOutputEnabled == true ||
        IsGpuMjpegPipelineActive;
    public string NativeInputFormat => Volatile.Read(ref _nativeInputFormat);
    public string NegotiatedFormat => Volatile.Read(ref _negotiatedFormat);
    public long VideoFramesArrived => Interlocked.Read(ref _videoFramesArrived);
    public long ValidVideoFramesDelivered => Interlocked.Read(ref _validVideoFramesDelivered);
    public bool HasDeliveredValidVideoFrame => ValidVideoFramesDelivered > 0;
    public long VideoFramesDropped
    {
        get
        {
            var captureDrops = _capture?.FramesDropped ?? 0;
            return Math.Max(captureDrops, Interlocked.Read(ref _videoFramesDropped));
        }
    }
    public long VideoFramesWrittenToSink => Interlocked.Read(ref _videoFramesWrittenToSink);
    public long RecordingFramesDelivered => Interlocked.Read(ref _recordingFramesDelivered);
    public long RecordingFramesRejected => Interlocked.Read(ref _recordingFramesRejected);
    public long RecordingQueueRejectedFrames => Interlocked.Read(ref _recordingQueueRejectedFrames);
    public long FlashbackRecordingSequenceGaps => Interlocked.Read(ref _flashbackRecordingSequenceGaps);
    public long LastVideoFrameArrivedTick => Interlocked.Read(ref _lastVideoFrameArrivedTick);
    public event EventHandler<Exception>? FatalErrorOccurred;
    public bool SourceReaderReadOutstanding => _capture?.IsReadSampleOutstanding ?? false;
    public long SourceReaderReadOutstandingMs => _capture?.ReadSampleOutstandingMs ?? 0;
    public long SourceReaderLastFrameTickMs => _capture?.LastFrameDeliveredTickMs ?? 0;
    public SharedD3DDeviceManager? D3DManager => Volatile.Read(ref _d3dManager);

    public readonly record struct MjpegPipelineTimingMetrics(
        int DecodeSampleCount,
        double DecodeAvgMs,
        double DecodeP95Ms,
        double DecodeMaxMs,
        int InteropCopySampleCount,
        double InteropCopyAvgMs,
        double InteropCopyP95Ms,
        double InteropCopyMaxMs,
        int CallbackSampleCount,
        double CallbackAvgMs,
        double CallbackP95Ms,
        double CallbackMaxMs);

    public readonly record struct MjpegPipelineTimingSnapshot(
        MjpegPipelineTimingMetrics Summary,
        ParallelMjpegDecodePipeline.PipelineTimingMetrics? Details);

    public void SetFlashbackSink(FlashbackEncoderSink? sink)
    {
        Volatile.Write(ref _flashbackSink, sink);
    }

    public void SetPixelFormatDetectedCallback(Action<string>? observer)
    {
        Volatile.Write(ref _pixelFormatDetectedCallback, observer);
    }

    public Task StartRecordingAsync(
        IRecordingSink sink,
        IRawVideoFrameTryEncoder encoder,
        IGpuVideoFrameTryEncoder? gpuEncoder = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(encoder);

        lock (_sync)
        {
            if (_capture == null)
            {
                throw new InvalidOperationException("Cannot start recording before capture is initialized.");
            }

            Volatile.Write(ref _recordingEncoder, encoder);
            Volatile.Write(ref _gpuRecordingEncoder, gpuEncoder);
            ResetRecordingFrameCounters();
            Volatile.Write(ref _recordingActive, true);
        }

        return Task.CompletedTask;
    }

    public void BeginFlashbackRecordingAccounting()
    {
        ResetRecordingFrameCounters();
        Interlocked.Exchange(ref _flashbackRecordingLastAcceptedSequence, -1);
        Interlocked.Exchange(ref _flashbackRecordingSequenceGaps, 0);
        Volatile.Write(ref _flashbackRecordingAccountingActive, true);
    }

    // Shared by every path that starts a fresh accounting window (record start,
    // Flashback recording start, session re-init) so the four counters can't drift apart.
    private void ResetRecordingFrameCounters()
    {
        Interlocked.Exchange(ref _videoFramesWrittenToSink, 0);
        Interlocked.Exchange(ref _recordingFramesDelivered, 0);
        Interlocked.Exchange(ref _recordingFramesRejected, 0);
        Interlocked.Exchange(ref _recordingQueueRejectedFrames, 0);
    }

    public void EndFlashbackRecordingAccounting()
    {
        Volatile.Write(ref _flashbackRecordingAccountingActive, false);
    }

    public Task StopRecordingAsync()
    {
        lock (_sync)
        {
            Volatile.Write(ref _recordingActive, false);
            Volatile.Write(ref _flashbackRecordingAccountingActive, false);
            Volatile.Write(ref _recordingEncoder, null);
            Volatile.Write(ref _gpuRecordingEncoder, null);
        }

        return Task.CompletedTask;
    }

    public bool SkipCpuReadback => _capture?.SkipCpuReadback ?? false;

    public void SetSkipCpuReadback(bool skip)
    {
        var capture = _capture;
        if (capture != null)
        {
            capture.SkipCpuReadback = skip;
        }
    }

    public MfSourceReaderVideoCapture.SourceCadenceMetrics GetSourceCadenceMetrics()
    {
        var capture = _capture;
        return capture?.GetSourceCadenceMetrics() ?? MfSourceReaderVideoCapture.SourceCadenceMetrics.Empty;
    }

    public MjpegPipelineTimingSnapshot GetMjpegPipelineTimingSnapshot()
    {
        var gpuPipeline = Volatile.Read(ref _gpuMjpegPipeline);
        if (gpuPipeline != null)
        {
            var gpuMetrics = gpuPipeline.GetTimingMetrics();
            return new MjpegPipelineTimingSnapshot(
                Summary: CreateMjpegPipelineTimingSummary(gpuMetrics),
                Details: gpuMetrics);
        }

        var pipeline = Volatile.Read(ref _mjpegPipeline);
        if (pipeline == null)
        {
            return default;
        }

        var metrics = pipeline.GetTimingMetrics();
        return new MjpegPipelineTimingSnapshot(
            Summary: CreateMjpegPipelineTimingSummary(metrics),
            Details: metrics);
    }

    public ParallelMjpegDecodePipeline.PipelineTimingMetrics? GetFullMjpegPipelineTimingMetrics()
    {
        return Volatile.Read(ref _gpuMjpegPipeline)?.GetTimingMetrics()
            ?? Volatile.Read(ref _mjpegPipeline)?.GetTimingMetrics();
    }

    private static MjpegPipelineTimingMetrics CreateMjpegPipelineTimingSummary(ParallelMjpegDecodePipeline.PipelineTimingMetrics metrics)
    {
        return new MjpegPipelineTimingMetrics(
            DecodeSampleCount: metrics.DecodeSampleCount,
            DecodeAvgMs: metrics.DecodeAvgMs,
            DecodeP95Ms: metrics.DecodeP95Ms,
            DecodeMaxMs: metrics.DecodeMaxMs,
            InteropCopySampleCount: 0,
            InteropCopyAvgMs: 0,
            InteropCopyP95Ms: 0,
            InteropCopyMaxMs: 0,
            CallbackSampleCount: metrics.PipelineSampleCount,
            CallbackAvgMs: metrics.PipelineAvgMs,
            CallbackP95Ms: metrics.PipelineP95Ms,
            CallbackMaxMs: metrics.PipelineMaxMs);
    }

    public MjpegPreviewJitterBuffer.Metrics GetMjpegPreviewJitterMetrics()
    {
        return Volatile.Read(ref _mjpegPreviewJitterBuffer)?.GetMetrics() ?? MjpegPreviewJitterBuffer.Metrics.Empty;
    }

    public VisualCadenceTracker.Metrics GetPreviewVisualCadenceMetrics()
    {
        return _visualCadenceTracker.GetMetrics();
    }

    public VisualCadenceTracker.Metrics GetPreviewVisualCenterCadenceMetrics()
    {
        return _visualCenterCadenceTracker.GetMetrics();
    }

    public FrameFingerprintCadenceTracker.Metrics GetMjpegPacketHashMetrics()
    {
        return Volatile.Read(ref _gpuMjpegPipeline)?.GetPacketHashMetrics()
            ?? Volatile.Read(ref _mjpegPipeline)?.GetPacketHashMetrics()
            ?? FrameFingerprintCadenceTracker.Empty;
    }

    public FrameLedgerSummary GetFrameLedgerSummary(int maxEvents = 64)
        => _frameLedger.GetSummary(maxEvents);

    /// <summary>Initializes the shared preview and recording source session.</summary>
    /// <remarks>
    /// Source-reader activation and negotiation run synchronously; see
    /// <see cref="MfSourceReaderVideoCapture.InitializeAsync"/> for the calling-thread and cancellation contract.
    /// This session resolves the source-reader negotiation mode and selects its D3D device manager.
    /// </remarks>
    public async Task InitializeAsync(
        string deviceSymbolicLink,
        VideoCaptureNegotiationOptions options,
        int mjpegDecoderCount = 4,
        SharedD3DDeviceManager? sharedD3DManager = null)
    {
        ThrowIfDisposed();

        lock (_sync)
        {
            if (_capture != null)
            {
                throw new InvalidOperationException("Unified video capture is already initialized.");
            }
        }

        var ownsD3DManager = sharedD3DManager == null;
        var d3dManager = sharedD3DManager ?? new SharedD3DDeviceManager();
        var dxgiDeviceManagerPtr = d3dManager.DxgiDeviceManagerPtr;
        var negotiationMode = ResolveSourceNegotiationMode(
            options.Mode,
            options.RequireP010,
            options.RequestedPixelFormat,
            options.Fps);
        ParallelMjpegDecodePipeline? mjpegPipeline = null;
        GpuMjpegDecodePipeline? gpuMjpegPipeline = null;
        var capture = new MfSourceReaderVideoCapture();

        Task InitializeSourceReaderAsync(SourceNegotiationMode sourceNegotiationMode)
            => capture.InitializeAsync(
                deviceSymbolicLink,
                options with
                {
                    DxgiDeviceManager = sourceNegotiationMode == SourceNegotiationMode.RawMjpgPassthrough
                        ? IntPtr.Zero
                        : dxgiDeviceManagerPtr,
                    Mode = sourceNegotiationMode
                });

        try
        {
            negotiationMode = await InitializeMjpegSourceReaderWithFallbackAsync(
                    negotiationMode,
                    InitializeSourceReaderAsync,
                    ex => Logger.Log(
                        "MJPEG_GPU_NATIVE_UNAVAILABLE " +
                        $"fallback=software type={ex.GetType().Name} msg={ex.Message}"))
                .ConfigureAwait(false);

            var resolvedFps = capture.Fps > 0 ? capture.Fps : options.Fps;
            if (negotiationMode == SourceNegotiationMode.RawMjpgPassthrough && options.PreferGpuMjpegDecode)
            {
                gpuMjpegPipeline = TryCreateGpuMjpegPipeline(
                    d3dManager,
                    capture.Width > 0 ? capture.Width : options.Width,
                    capture.Height > 0 ? capture.Height : options.Height,
                    resolvedFps);
            }

            if (gpuMjpegPipeline == null)
            {
                mjpegPipeline = CreateExternalMjpegPipelineIfNeeded(
                    negotiationMode,
                    mjpegDecoderCount,
                    options.Width,
                    options.Height,
                    options.Fps);

                if (mjpegPipeline != null)
                {
                    InstallMjpegPreviewJitterBuffer(resolvedFps);
                }
            }
        }
        catch
        {
            Interlocked.Exchange(ref _mjpegPreviewJitterBuffer, null)?.Dispose();
            gpuMjpegPipeline?.Dispose();
            mjpegPipeline?.Dispose();
            try
            {
                await capture.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception disposeEx)
            {
                Logger.Log($"UNIFIED_VIDEO_INIT_CAPTURE_DISPOSE_WARN type={disposeEx.GetType().Name} msg='{disposeEx.Message}'");
            }

            if (ownsD3DManager)
            {
                d3dManager.Dispose();
            }
            throw;
        }

        if (!capture.IsD3DOutputEnabled && gpuMjpegPipeline == null)
        {
            Logger.Log("UNIFIED_VIDEO_D3D_MANAGER_INACTIVE reason=source_reader_cpu_only");
        }

        lock (_sync)
        {
            _capture = capture;
            _d3dManager = d3dManager;
            _ownsD3DManager = ownsD3DManager;
            _mjpegPipeline = mjpegPipeline;
            _gpuMjpegPipeline = gpuMjpegPipeline;
            _preferGpuMjpegDecode = options.PreferGpuMjpegDecode;
            _isP010 = capture.IsP010;
            _isHighFrameRateMjpegMode = capture.IsHighFrameRateMjpegMode;
            _isGpuNativeMjpegDecodeActive = capture.IsGpuNativeMjpegDecodeActive;
            _strictPreviewTextureRequired =
                capture.IsHighFrameRateMjpegMode &&
                capture.IsD3DOutputEnabled &&
                !capture.IsCompressedMjpgOutput;
            _width = capture.Width;
            _height = capture.Height;
            _fps = capture.Fps;
            _nativeInputFormat = capture.NativeInputFormat;
            _negotiatedFormat = capture.NegotiatedFormat;
            _visualCadenceTracker.Reset();
            _visualCenterCadenceTracker.Reset();
            Interlocked.Exchange(ref _videoFramesArrived, 0);
            Interlocked.Exchange(ref _videoFramesDropped, 0);
            ResetRecordingFrameCounters();
            Interlocked.Exchange(ref _lastVideoFrameArrivedTick, 0);
            Interlocked.Exchange(ref _fatalErrorSignaled, 0);
            Interlocked.Exchange(ref _consecutiveTextureFailures, 0);
            Interlocked.Exchange(ref _visualCadenceCpuDataUnavailable, 0);
            Volatile.Write(ref _pixelFormatObservation, null);
            Interlocked.Exchange(ref _pixelFormatObserverFired, 0);
            _frameLedger.Reset();
        }

        var mjpegDecodePath = !capture.IsHighFrameRateMjpegMode
            ? "not_applicable"
            : capture.IsGpuNativeMjpegDecodeActive
                ? "gpu_native"
                : gpuMjpegPipeline != null
                    ? "gpu_compute"
                    : "software";
        Logger.Log(
            $"MJPEG_DECODE_PATH path={mjpegDecodePath} " +
            $"hfr={capture.IsHighFrameRateMjpegMode.ToString().ToLowerInvariant()} " +
            $"software_decoders={(mjpegPipeline?.DecoderCount ?? 0)} " +
            $"gpu_workers={(gpuMjpegPipeline?.WorkerCount ?? 0)} " +
            $"prefer_gpu={options.PreferGpuMjpegDecode.ToString().ToLowerInvariant()} " +
            $"fallback={(capture.IsHighFrameRateMjpegMode && negotiationMode == SourceNegotiationMode.RawMjpgPassthrough && gpuMjpegPipeline == null).ToString().ToLowerInvariant()}");

        capture.FatalErrorOccurred += OnCaptureFatalError;
    }

    public void Start()
    {
        ThrowIfDisposed();

        MfSourceReaderVideoCapture? capture;
        CancellationTokenSource readCts;

        lock (_sync)
        {
            capture = _capture ?? throw new InvalidOperationException("InitializeAsync must be called before Start.");
            if (_started)
            {
                throw new InvalidOperationException("Unified video capture read loop is already running.");
            }

            _started = true;
            readCts = new CancellationTokenSource();
            _readCts = readCts;
        }

        try
        {
            // D3D output and CPU/MJPEG output are mutually exclusive at source
            // reader initialization time; the callback shape is chosen from the
            // negotiated capture path and stays stable until StopAsync.
            var useDualCallback = capture.IsD3DOutputEnabled && Volatile.Read(ref _d3dManager) != null;
            if (useDualCallback)
            {
                capture.StartReading(OnDualFrameArrived, readCts.Token);
            }
            else
            {
                capture.StartReading(OnFrameArrived, readCts.Token);
            }
        }
        catch
        {
            lock (_sync)
            {
                _started = false;
                _readCts = null;
            }

            readCts.Dispose();
            throw;
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? readCts;
        MfSourceReaderVideoCapture? capture;
        ParallelMjpegDecodePipeline? mjpegPipelineToStop = null;
        GpuMjpegDecodePipeline? gpuMjpegPipelineToStop = null;

        lock (_sync)
        {
            _started = false;
            _recordingActive = false;
            _flashbackRecordingAccountingActive = false;
            _recordingEncoder = null;
            _gpuRecordingEncoder = null;
            Volatile.Write(ref _flashbackSink, null);
            readCts = _readCts;
            _readCts = null;
            capture = _capture;
        }

        try
        {
            readCts?.Cancel();
            if (capture != null)
            {
                await capture.StopAsync().ConfigureAwait(false);
                Volatile.Write(ref _negotiatedFormat, capture.NegotiatedFormat);
                _isP010 = capture.IsP010;
                _width = capture.Width;
                _height = capture.Height;
                _fps = capture.Fps;
                var captureDrops = capture.FramesDropped;
                var localDrops = Interlocked.Read(ref _videoFramesDropped);
                Interlocked.Exchange(ref _videoFramesDropped, Math.Max(captureDrops, localDrops));
            }

            lock (_sync)
            {
                mjpegPipelineToStop = _mjpegPipeline;
                gpuMjpegPipelineToStop = _gpuMjpegPipeline;
                if (mjpegPipelineToStop != null || gpuMjpegPipelineToStop != null)
                {
                    _previewSink = null;
                    _pixelFormatDetectedCallback = null;
                }
            }

            if (mjpegPipelineToStop != null)
            {
                StopAndDisposeMjpegPipeline(mjpegPipelineToStop);
            }

            if (gpuMjpegPipelineToStop != null)
            {
                StopAndDisposeGpuMjpegPipeline(gpuMjpegPipelineToStop);
            }
        }
        finally
        {
            readCts?.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
        => await DisposeCoreAsync(disposeSharedD3DDeviceManager: true).ConfigureAwait(false);

    public async ValueTask DisposeForPreviewReinitAsync()
        => await DisposeCoreAsync(disposeSharedD3DDeviceManager: false).ConfigureAwait(false);

    private async ValueTask DisposeCoreAsync(bool disposeSharedD3DDeviceManager)
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        Exception? stopException = null;
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            stopException = ex;
        }

        MfSourceReaderVideoCapture? capture;
        SharedD3DDeviceManager? d3dManager;
        bool ownsD3DManager;
        ParallelMjpegDecodePipeline? mjpegPipeline;
        GpuMjpegDecodePipeline? gpuMjpegPipeline;
        MjpegPreviewJitterBuffer? jitterBuffer;
        lock (_sync)
        {
            capture = _capture;
            _capture = null;
            d3dManager = _d3dManager;
            _d3dManager = null;
            ownsD3DManager = _ownsD3DManager;
            _ownsD3DManager = true;
            mjpegPipeline = _mjpegPipeline;
            _mjpegPipeline = null;
            gpuMjpegPipeline = _gpuMjpegPipeline;
            _gpuMjpegPipeline = null;
            jitterBuffer = _mjpegPreviewJitterBuffer;
            _mjpegPreviewJitterBuffer = null;
            _isHighFrameRateMjpegMode = false;
            _preferGpuMjpegDecode = false;
            _strictPreviewTextureRequired = false;
            _previewSink = null;
            _pixelFormatDetectedCallback = null;
            Volatile.Write(ref _flashbackSink, null);
            _disposed = true;
        }

        if (capture != null)
        {
            capture.FatalErrorOccurred -= OnCaptureFatalError;
            await capture.DisposeAsync().ConfigureAwait(false);
        }

        DisposeMjpegPipelineResources(mjpegPipeline, gpuMjpegPipeline, jitterBuffer);
        if (ownsD3DManager)
        {
            if (disposeSharedD3DDeviceManager)
            {
                d3dManager?.Dispose();
            }
            else if (d3dManager != null)
            {
                Logger.Log("UNIFIED_VIDEO_REINIT_RETIRE_SHARED_D3D_MANAGER skip_dispose=true");
            }
        }

        if (stopException != null)
        {
            ExceptionDispatchInfo.Capture(stopException).Throw();
        }
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(_disposed, this);

    private void OnCaptureFatalError(object? sender, Exception ex)
    {
        SignalFatalError(
            ex,
            $"UNIFIED_VIDEO_FATAL_CAPTURE_ERROR type={ex.GetType().Name} msg={ex.Message}");
    }

    private static SourceNegotiationMode ResolveSourceNegotiationMode(
        SourceNegotiationMode requestedMode,
        bool requireP010,
        string? requestedPixelFormat,
        double fps)
    {
        if (requestedMode is not (SourceNegotiationMode.Standard or
            SourceNegotiationMode.HighFrameRateMjpegRequested or
            SourceNegotiationMode.ConvertedMjpegNv12 or
            SourceNegotiationMode.RawMjpgPassthrough))
        {
            throw new ArgumentOutOfRangeException(nameof(requestedMode), requestedMode, "Source negotiation mode is not supported.");
        }

        if (requestedMode == SourceNegotiationMode.Standard)
        {
            return SourceNegotiationMode.Standard;
        }

        if (requireP010 || !string.Equals(requestedPixelFormat, "MJPG", StringComparison.OrdinalIgnoreCase))
        {
            return SourceNegotiationMode.Standard;
        }

        return requestedMode switch
        {
            SourceNegotiationMode.HighFrameRateMjpegRequested => ShouldPreferGpuNativeMjpegDecode(fps)
                ? SourceNegotiationMode.ConvertedMjpegNv12
                : SourceNegotiationMode.RawMjpgPassthrough,
            SourceNegotiationMode.ConvertedMjpegNv12 => SourceNegotiationMode.ConvertedMjpegNv12,
            SourceNegotiationMode.RawMjpgPassthrough => SourceNegotiationMode.RawMjpgPassthrough,
            _ => throw new ArgumentOutOfRangeException(nameof(requestedMode), requestedMode, "Source negotiation mode is not supported.")
        };
    }

    // D3D-backed output does not guarantee that MF's MJPEG conversion can
    // sustain 120 fps. Parallel decode keeps source reads independent of
    // that conversion; retain the native path at 60 fps and an A/B override.
    private static bool ShouldPreferGpuNativeMjpegDecode(double fps)
        => EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_MJPEG_GPU_NATIVE_DECODE", fps > 60 ? 0 : 1, 0, 1) != 0;

    private static async Task<SourceNegotiationMode> InitializeMjpegSourceReaderWithFallbackAsync(
        SourceNegotiationMode negotiationMode,
        Func<SourceNegotiationMode, Task> initializeAsync,
        Action<Exception> reportNativeFailure)
    {
        if (negotiationMode != SourceNegotiationMode.ConvertedMjpegNv12)
        {
            await initializeAsync(negotiationMode).ConfigureAwait(false);
            return negotiationMode;
        }

        try
        {
            await initializeAsync(negotiationMode).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Some drivers expose MJPG without a usable D3D11 Media Foundation
            // transform. Retry only the existing raw-MJPG software path.
            reportNativeFailure(ex);
            var fallbackMode = SourceNegotiationMode.RawMjpgPassthrough;
            await initializeAsync(fallbackMode).ConfigureAwait(false);
            return fallbackMode;
        }

        return negotiationMode;
    }

    private GpuMjpegDecodePipeline? TryCreateGpuMjpegPipeline(
        SharedD3DDeviceManager d3dManager,
        int width,
        int height,
        double fps)
    {
        GpuMjpegDecodePipeline? gpuPipeline = null;
        try
        {
            gpuPipeline = new GpuMjpegDecodePipeline(
                d3dManager,
                width,
                height,
                OnGpuMjpegFrameEmitted,
                OnMjpegPipelineFatalError,
                fps,
                strictFrameConsumerActive: () =>
                    Volatile.Read(ref _recordingActive) ||
                    Volatile.Read(ref _flashbackSink) != null);
            return gpuPipeline;
        }
        catch (Exception ex)
        {
            gpuPipeline?.Dispose();
            Logger.Log($"GPU_MJPEG_PIPELINE_UNAVAILABLE fallback=software type={ex.GetType().Name} msg='{ex.Message}'");
            return null;
        }
    }

    private ParallelMjpegDecodePipeline? CreateExternalMjpegPipelineIfNeeded(
        SourceNegotiationMode negotiationMode,
        int mjpegDecoderCount,
        int width,
        int height,
        double fps)
    {
        if (negotiationMode != SourceNegotiationMode.RawMjpgPassthrough)
        {
            return null;
        }

        ParallelMjpegDecodePipeline? mjpegPipeline = null;
        try
        {
            mjpegPipeline = new ParallelMjpegDecodePipeline(
                mjpegDecoderCount,
                width,
                height,
                OnMjpegPipelineFrameEmitted,
                OnMjpegPipelineFatalError,
                OnMjpegPipelinePreviewFrameDecoded,
                fps,
                strictFrameConsumerActive: () =>
                    Volatile.Read(ref _recordingActive) ||
                    Volatile.Read(ref _flashbackSink) != null);
            return mjpegPipeline;
        }
        catch (Exception ex)
        {
            mjpegPipeline?.Dispose();
            Logger.Log($"SW_MJPEG_PIPELINE_FAIL type={ex.GetType().Name} msg={ex.Message}");
            throw new InvalidOperationException(
                $"CPU MJPEG decode pipeline failed to initialize: {ex.Message}", ex);
        }
    }

    private void InstallMjpegPreviewJitterBuffer(double fps)
    {
        Volatile.Write(
            ref _mjpegPreviewJitterBuffer,
            new MjpegPreviewJitterBuffer(
                fps,
                () => Volatile.Read(ref _previewSink),
                () => _previewSuppressed,
                previewFrameProbe: null,
                targetDepth: 3));
    }

    private void StopAndDisposeMjpegPipeline(ParallelMjpegDecodePipeline mjpegPipelineToStop)
    {
        var jitterBuffer = Interlocked.Exchange(ref _mjpegPreviewJitterBuffer, null);
        jitterBuffer?.Dispose();

        if (!mjpegPipelineToStop.TryStop(TimeSpan.FromSeconds(5), out var failureReason))
        {
            // Stop must never throw — a wedged emitter must not block reinit or preview-stop.
            // Log and proceed; Dispose drains the ring with its own bounded timeout and does not throw.
            Logger.Log(
                $"UNIFIED_VIDEO_MJPEG_STOP_TIMEOUT reason='{failureReason ?? "unknown"}' — forcing cleanup");
        }

        lock (_sync)
        {
            if (ReferenceEquals(_mjpegPipeline, mjpegPipelineToStop))
            {
                _mjpegPipeline = null;
            }
        }

        mjpegPipelineToStop.Dispose();
    }

    private void StopAndDisposeGpuMjpegPipeline(GpuMjpegDecodePipeline gpuPipelineToStop)
    {
        if (!gpuPipelineToStop.TryStop(TimeSpan.FromSeconds(5), out var failureReason))
        {
            Logger.Log(
                $"UNIFIED_VIDEO_GPU_MJPEG_STOP_TIMEOUT reason='{failureReason ?? "unknown"}' — forcing cleanup");
        }

        lock (_sync)
        {
            if (ReferenceEquals(_gpuMjpegPipeline, gpuPipelineToStop))
            {
                _gpuMjpegPipeline = null;
            }
        }

        gpuPipelineToStop.Dispose();
    }

    private static void DisposeMjpegPipelineResources(
        ParallelMjpegDecodePipeline? mjpegPipeline,
        GpuMjpegDecodePipeline? gpuMjpegPipeline,
        MjpegPreviewJitterBuffer? jitterBuffer)
    {
        mjpegPipeline?.Dispose();
        gpuMjpegPipeline?.Dispose();
        jitterBuffer?.Dispose();
    }

    private void OnMjpegPipelineFatalError(Exception ex)
    {
        SignalFatalError(
            ex,
            $"UNIFIED_VIDEO_FATAL_MJPEG_ERROR type={ex.GetType().Name} msg={ex.Message}");
    }

    private void OnFrameArrived(ReadOnlySpan<byte> frameData, int width, int height, long arrivalTick)
    {
        var sourceSequence = Interlocked.Increment(ref _videoFramesArrived) - 1;
        Interlocked.Exchange(ref _lastVideoFrameArrivedTick, Environment.TickCount64);
        RecordCaptureArrived(sourceSequence, arrivalTick, width, height, frameData.Length);

        var gpuPipeline = Volatile.Read(ref _gpuMjpegPipeline);
        if (gpuPipeline != null)
        {
            var accepted = gpuPipeline.EnqueueFrame(frameData, width, height, arrivalTick);
            _frameLedger.RecordEvent(
                sourceSequence,
                FrameLedgerStage.CompressedQueued,
                subsystem: "mjpeg_gpu",
                byteDepth: frameData.Length,
                accepted: accepted,
                reason: accepted ? null : "mjpeg_queue_rejected");
            return;
        }

        var pipeline = Volatile.Read(ref _mjpegPipeline);
        if (pipeline != null)
        {
            var accepted = pipeline.EnqueueFrame(frameData, width, height, arrivalTick);
            _frameLedger.RecordEvent(
                sourceSequence,
                FrameLedgerStage.CompressedQueued,
                subsystem: "mjpeg",
                byteDepth: frameData.Length,
                accepted: accepted,
                reason: accepted ? null : "mjpeg_queue_rejected");
            return;
        }

        var isP010 = Volatile.Read(ref _isP010);
        if (!frameData.IsEmpty)
        {
            Interlocked.Increment(ref _validVideoFramesDelivered);
        }
        FirePixelFormatObserverOnce(isP010 ? "P010" : "NV12");

        var previewSink = Volatile.Read(ref _previewSink);
        var previewWanted = !_previewSuppressed && previewSink != null && !frameData.IsEmpty;

        if (_pooledCpuFanoutEnabled && !frameData.IsEmpty)
        {
            FanOutPooledCpuFrame(
                frameData,
                width,
                height,
                isP010,
                arrivalTick,
                sourceSequence,
                previewWanted ? previewSink : null);
            return;
        }

        // Preview is the latency-critical consumer; hand it the frame before
        // the recording and Flashback copies.
        if (previewWanted)
        {
            SubmitPreviewRawFrame(previewSink!, frameData, width, height, isP010, arrivalTick, sourceSequence);
        }

        EnqueueRecordingFrame(frameData, width, height, isP010, sourceSequence);
        EnqueueFlashbackFrame(frameData, width, height, isP010, sourceSequence);

        // Last, so the luma scan delays neither preview nor the sinks; the MF
        // buffer stays valid for the whole callback.
        if (previewWanted)
        {
            TrackPreviewVisualFrame(
                frameData,
                width,
                height,
                isP010 ? PooledVideoPixelFormat.P010 : PooledVideoPixelFormat.Nv12,
                arrivalTick,
                sequenceNumber: sourceSequence);
        }
    }

    // Single-copy fan-out for uncompressed CPU frames: the MF buffer is only
    // valid while this callback runs, so each consumer otherwise copies the
    // full frame inline on the capture read loop (~12 MB per consumer per
    // frame at 4K NV12, ~25 MB at P010). Copy once into a pooled frame and
    // hand refcounted leases to recording, Flashback, and preview instead.
    private void FanOutPooledCpuFrame(
        ReadOnlySpan<byte> frameData,
        int width,
        int height,
        bool isP010,
        long arrivalTick,
        long sourceSequence,
        IPreviewFrameSink? previewSink)
    {
        var recordingWanted = Volatile.Read(ref _recordingActive) && Volatile.Read(ref _recordingEncoder) != null;
        var flashbackWanted = Volatile.Read(ref _flashbackSink) != null;
        if (!recordingWanted && !flashbackWanted && previewSink == null)
        {
            return;
        }

        var frame = PooledVideoFrame.Rent(
            sourceSequence,
            arrivalTick,
            decodedTick: arrivalTick,
            width,
            height,
            isP010 ? PooledVideoPixelFormat.P010 : PooledVideoPixelFormat.Nv12,
            frameData.Length);
        try
        {
            frameData.CopyTo(frame.Span);

            // Preview first: it is the latency-critical consumer, and each
            // sink enqueue ahead of it adds to the frame's submit time.
            if (previewSink != null)
            {
                SubmitPreviewFrameLease(previewSink, frame, isP010, sourceSequence);
            }

            if (recordingWanted)
            {
                EnqueueRecordingFrame(frame);
            }

            if (flashbackWanted)
            {
                EnqueueFlashbackFrame(frame);
            }

            // Visual cadence tracking compares consecutive frames; this runs on
            // the single-threaded capture read loop, so ordering holds. It runs
            // last so the luma scan delays neither preview nor the sinks; the
            // pooled frame stays alive until the finally below.
            if (previewSink != null)
            {
                TrackPreviewVisualFrame(
                    frame.Span,
                    frame.Width,
                    frame.Height,
                    frame.PixelFormat,
                    frame.ArrivalTick,
                    sequenceNumber: sourceSequence);
            }
        }
        finally
        {
            frame.Dispose();
        }
    }

    private void OnMjpegPipelineFrameEmitted(PooledVideoFrame frame)
    {
        Interlocked.Increment(ref _validVideoFramesDelivered);
        FirePixelFormatObserverOnce("NV12");
        _frameLedger.RecordEvent(
            frame.SequenceNumber,
            FrameLedgerStage.StrictOrderReleased,
            subsystem: "mjpeg");

        EnqueueRecordingFrame(frame);
        EnqueueFlashbackFrame(frame);

        // Visual cadence tracking compares consecutive frames, so it must run
        // on this strictly ordered single-threaded path — the preview fork can
        // deliver frames out of order from multiple decode workers. It runs
        // after the enqueues so the luma scan does not delay the sinks; the
        // caller keeps the frame alive until this method returns.
        TrackPreviewVisualFrame(
            frame.Span,
            frame.Width,
            frame.Height,
            frame.PixelFormat,
            frame.ArrivalTick,
            frame.SequenceNumber);
    }

    private void OnGpuMjpegFrameEmitted(
        GpuVideoFrameLease frameLease,
        long arrivalTick,
        long sourceSequence)
    {
        ArgumentNullException.ThrowIfNull(frameLease);
        var gpuTexture = frameLease.TexturePointer;
        var gpuSubresource = frameLease.SubresourceIndex;
        var width = frameLease.Width;
        var height = frameLease.Height;
        if (gpuTexture == IntPtr.Zero)
        {
            return;
        }

        Interlocked.Increment(ref _validVideoFramesDelivered);
        FirePixelFormatObserverOnce("NV12");
        _frameLedger.RecordEvent(
            sourceSequence,
            FrameLedgerStage.StrictOrderReleased,
            subsystem: "mjpeg_gpu");

        var previewSink = Volatile.Read(ref _previewSink);
        if (!_previewSuppressed && previewSink != null)
        {
            try
            {
                var previewPresentId = Interlocked.Increment(ref _livePreviewPresentId);
                var submitTick = Stopwatch.GetTimestamp();
                var tracking = PreviewFrameTracking.Default with
                {
                    ArrivalTick = arrivalTick,
                    SourceSequenceNumber = sourceSequence,
                    PreviewPresentId = previewPresentId,
                    SchedulerSubmitTick = submitTick,
                };

                if (previewSink is IPreviewGpuTextureLeaseSink leasePreviewSink &&
                    frameLease.TryAddLease(out var previewLease))
                {
                    try
                    {
                        leasePreviewSink.SubmitTextureLease(previewLease, isHdr: false, tracking);
                        previewLease = null;
                    }
                    finally
                    {
                        previewLease?.Dispose();
                    }
                }
                else
                {
                    previewSink.SubmitTexture(
                        gpuTexture,
                        gpuSubresource,
                        width,
                        height,
                        isHdr: false,
                        tracking);
                }

                _frameLedger.RecordEvent(
                    sourceSequence,
                    FrameLedgerStage.PreviewEnqueued,
                    subsystem: "preview",
                    accepted: true);
                MarkPreviewVisualCadenceUnavailable("gpu_mjpeg_texture_only");
            }
            catch (Exception ex)
            {
                _frameLedger.RecordEvent(
                    sourceSequence,
                    FrameLedgerStage.PreviewEnqueued,
                    subsystem: "preview",
                    accepted: false,
                    reason: "texture_submit_exception");
                Logger.Log($"UNIFIED_VIDEO_GPU_MJPEG_PREVIEW_FAIL type={ex.GetType().Name} msg={ex.Message}");
            }
        }

        var recordingActive = Volatile.Read(ref _recordingActive);
        var gpuEncoder = Volatile.Read(ref _gpuRecordingEncoder);
        var cpuRecordingEncoder = recordingActive && gpuEncoder == null
            ? Volatile.Read(ref _recordingEncoder)
            : null;
        if (recordingActive && gpuEncoder != null)
        {
            EnqueueGpuRecordingFrameLease(gpuEncoder, frameLease, sourceSequence, arrivalTick);
        }

        var flashbackSink = Volatile.Read(ref _flashbackSink);
        var cpuFlashbackNeeded = flashbackSink != null && !flashbackSink.GpuEncodingEnabled;
        if (flashbackSink != null && flashbackSink.GpuEncodingEnabled)
        {
            EnqueueFlashbackGpuFrameLease(flashbackSink, frameLease, sourceSequence, arrivalTick);
        }

        // If recording or Flashback fell back to software frame ingestion (null GPU encoder
        // or hw_frames init failure), read back the decoded NV12 texture on demand into a
        // single pooled CPU frame rather than silently dropping video.
        if (cpuRecordingEncoder != null || cpuFlashbackNeeded)
        {
            DeliverGpuMjpegCpuFallbackFrame(
                frameLease,
                sourceSequence,
                arrivalTick,
                deliverRecording: cpuRecordingEncoder != null,
                deliverFlashback: cpuFlashbackNeeded);
        }
    }

    private void DeliverGpuMjpegCpuFallbackFrame(
        GpuVideoFrameLease frameLease,
        long sourceSequence,
        long arrivalTick,
        bool deliverRecording,
        bool deliverFlashback)
    {
        var expectedSize = PooledVideoFrame.GetFrameSizeBytes(frameLease.Width, frameLease.Height, isP010: false);
        if (expectedSize <= 0)
        {
            RecordGpuMjpegCpuFallbackFailure(sourceSequence, deliverRecording, deliverFlashback, "invalid_frame_size");
            return;
        }

        var frame = PooledVideoFrame.Rent(
            sourceSequence,
            arrivalTick,
            decodedTick: Stopwatch.GetTimestamp(),
            frameLease.Width,
            frameLease.Height,
            PooledVideoPixelFormat.Nv12,
            expectedSize);
        try
        {
            if (!frameLease.TryReadbackNv12(frame.Span))
            {
                RecordGpuMjpegCpuFallbackFailure(sourceSequence, deliverRecording, deliverFlashback, "gpu_readback_failed");
                return;
            }

            if (Interlocked.CompareExchange(ref _gpuMjpegCpuReadbackLogged, 1, 0) == 0)
            {
                Logger.Log(
                    $"UNIFIED_VIDEO_GPU_MJPEG_CPU_READBACK_FALLBACK width={frame.Width} height={frame.Height} " +
                    $"recording={deliverRecording.ToString().ToLowerInvariant()} " +
                    $"flashback={deliverFlashback.ToString().ToLowerInvariant()}");
            }

            if (deliverRecording)
            {
                EnqueueRecordingFrame(frame);
            }

            if (deliverFlashback)
            {
                EnqueueFlashbackFrame(frame);
            }
        }
        finally
        {
            frame.Dispose();
        }
    }

    private void RecordGpuMjpegCpuFallbackFailure(
        long sourceSequence,
        bool deliverRecording,
        bool deliverFlashback,
        string reason)
    {
        var failures = Interlocked.Increment(ref _gpuMjpegCpuReadbackFailures);
        if (failures == 1 || failures % 60 == 0)
        {
            Logger.Log(
                $"UNIFIED_VIDEO_GPU_MJPEG_CPU_READBACK_FAIL count={failures} seq={sourceSequence} reason={reason}");
        }

        if (deliverRecording)
        {
            Interlocked.Increment(ref _recordingFramesDelivered);
            Interlocked.Increment(ref _videoFramesDropped);
            RecordRecordingEnqueue(sourceSequence, accepted: false, reason);
        }

        if (deliverFlashback && Volatile.Read(ref _flashbackSink) is { } fbSink)
        {
            RecordFlashbackOutcome(fbSink, sourceSequence, accepted: false, rejectReason: reason);
        }
    }

    private void OnDualFrameArrived(
        IntPtr gpuTexture,
        int gpuSubresource,
        ReadOnlySpan<byte> frameData,
        int width,
        int height,
        long arrivalTick)
    {
        var sourceSequence = Interlocked.Increment(ref _videoFramesArrived) - 1;
        Interlocked.Exchange(ref _lastVideoFrameArrivedTick, Environment.TickCount64);
        RecordCaptureArrived(sourceSequence, arrivalTick, width, height, frameData.Length);
        if (gpuTexture != IntPtr.Zero || !frameData.IsEmpty)
        {
            Interlocked.Increment(ref _validVideoFramesDelivered);
        }

        var isP010 = Volatile.Read(ref _isP010);
        if (!frameData.IsEmpty)
        {
            Interlocked.Increment(ref _validVideoFramesDelivered);
        }
        FirePixelFormatObserverOnce(isP010 ? "P010" : "NV12");

        // A CPU-backed sample on the D3D-manager path (no DXGI buffer) would
        // otherwise be copied inline once per consumer. Take the single pooled
        // copy instead, unless strict texture delivery is required, in which
        // case the failure accounting below must still run.
        if (gpuTexture == IntPtr.Zero &&
            !frameData.IsEmpty &&
            _pooledCpuFanoutEnabled &&
            !Volatile.Read(ref _strictPreviewTextureRequired))
        {
            var cpuPreviewSink = Volatile.Read(ref _previewSink);
            FanOutPooledCpuFrame(
                frameData,
                width,
                height,
                isP010,
                arrivalTick,
                sourceSequence,
                !_previewSuppressed && cpuPreviewSink != null ? cpuPreviewSink : null);
            return;
        }

        // Preview first, as on the CPU paths: the sink enqueues below each add
        // an AddRef, a channel write and a wake before the frame would reach the
        // renderer. Nothing in the preview block depends on them. The luma scan
        // is deferred to the end of the method so it delays neither.
        var trackVisualCadence = false;
        var previewSink = Volatile.Read(ref _previewSink);
        if (!_previewSuppressed && previewSink != null)
        {
            var textureSubmitted = false;
            if (gpuTexture != IntPtr.Zero)
            {
                try
                {
                    var previewPresentId = Interlocked.Increment(ref _livePreviewPresentId);
                    var submitTick = Stopwatch.GetTimestamp();
                    previewSink.SubmitTexture(
                        gpuTexture,
                        gpuSubresource,
                        width,
                        height,
                        isP010,
                        PreviewFrameTracking.Default with
                        {
                            ArrivalTick = arrivalTick,
                            SourceSequenceNumber = sourceSequence,
                            PreviewPresentId = previewPresentId,
                            SchedulerSubmitTick = submitTick,
                        });
                    _frameLedger.RecordEvent(
                        sourceSequence,
                        FrameLedgerStage.PreviewEnqueued,
                        subsystem: "preview",
                        accepted: true);
                    textureSubmitted = true;
                    Interlocked.Exchange(ref _consecutiveTextureFailures, 0);
                    if (frameData.IsEmpty)
                    {
                        MarkPreviewVisualCadenceUnavailable("d3d_texture_only");
                    }
                    else
                    {
                        trackVisualCadence = true;
                    }
                }
                catch (Exception ex)
                {
                    _frameLedger.RecordEvent(
                        sourceSequence,
                        FrameLedgerStage.PreviewEnqueued,
                        subsystem: "preview",
                        accepted: false,
                        reason: "texture_submit_exception");
                    Logger.Log($"UNIFIED_VIDEO_PREVIEW_TEXTURE_FAIL type={ex.GetType().Name} msg={ex.Message}");
                }
            }

            if (!textureSubmitted &&
                Volatile.Read(ref _strictPreviewTextureRequired))
            {
                var failures = Interlocked.Increment(ref _consecutiveTextureFailures);
                Interlocked.Increment(ref _videoFramesDropped);

                if (failures >= MaxConsecutiveTextureFailures)
                {
                    SignalFatalError(
                        new InvalidOperationException(
                            $"4K120 MJPG mode requires D3D preview textures, but texture delivery failed {failures} consecutive times for native_input='{_nativeInputFormat}' negotiated='{_negotiatedFormat}'."),
                        $"UNIFIED_VIDEO_PREVIEW_TEXTURE_REQUIRED consecutive={failures} " +
                        $"native_input='{_nativeInputFormat}' negotiated='{_negotiatedFormat}'");
                }
                else
                {
                    Logger.Log($"UNIFIED_VIDEO_PREVIEW_TEXTURE_GRACE consecutive={failures}/{MaxConsecutiveTextureFailures}");
                }
            }
            else if (!textureSubmitted && !frameData.IsEmpty)
            {
                SubmitPreviewRawFrame(previewSink, frameData, width, height, isP010, arrivalTick, sourceSequence);
                trackVisualCadence = true;
            }
        }

        var gpuEncoder = Volatile.Read(ref _gpuRecordingEncoder);
        if (Volatile.Read(ref _recordingActive) && gpuEncoder != null && gpuTexture != IntPtr.Zero)
        {
            EnqueueGpuRecordingFrame(gpuEncoder, gpuTexture, gpuSubresource, sourceSequence, arrivalTick);
        }
        else
        {
            EnqueueRecordingFrame(frameData, width, height, isP010, sourceSequence);
        }

        if (gpuTexture != IntPtr.Zero)
        {
            EnqueueFlashbackGpuFrame(gpuTexture, gpuSubresource, sourceSequence, arrivalTick);
        }
        else
        {
            EnqueueFlashbackFrame(frameData, width, height, isP010, sourceSequence);
        }

        // Visual cadence tracking compares consecutive frames; this runs on the
        // single-threaded capture read loop, so ordering holds. Last, so the luma
        // scan delays neither preview nor the sinks; the MF buffer stays valid
        // for the whole callback.
        if (trackVisualCadence)
        {
            TrackPreviewVisualFrame(
                frameData,
                width,
                height,
                isP010 ? PooledVideoPixelFormat.P010 : PooledVideoPixelFormat.Nv12,
                arrivalTick,
                sequenceNumber: sourceSequence);
        }
    }

    private void RecordCaptureArrived(long sourceSequence, long arrivalTick, int width, int height, int compressedByteLength)
    {
        _frameLedger.RecordCaptureArrived(new FrameIdentity(
            SourceSequence: sourceSequence,
            CaptureArrivalQpc: arrivalTick,
            DeviceTimestamp100ns: null,
            InputFormat: Volatile.Read(ref _nativeInputFormat),
            Width: width,
            Height: height,
            FrameRateNominal: Volatile.Read(ref _fps),
            CompressedByteLength: compressedByteLength));
    }

    private void FirePixelFormatObserverOnce(string format)
    {
        // Plain read first: this runs once per frame and the flag is set for
        // the whole session after the first frame.
        if (Volatile.Read(ref _pixelFormatObserverFired) != 0 ||
            Interlocked.CompareExchange(ref _pixelFormatObserverFired, 1, 0) != 0)
        {
            return;
        }

        Volatile.Write(ref _pixelFormatObservation, new PixelFormatObservation(format));
        Volatile.Read(ref _pixelFormatDetectedCallback)?.Invoke(format);
    }

    private void SignalFatalError(Exception ex, string logMessage)
    {
        Logger.Log(logMessage);

        if (Interlocked.Exchange(ref _fatalErrorSignaled, 1) != 0)
        {
            return;
        }

        try
        {
            FatalErrorOccurred?.Invoke(this, ex);
        }
        catch (Exception callbackEx)
        {
            Logger.Log($"UNIFIED_VIDEO_FATAL_CALLBACK_FAIL type={callbackEx.GetType().Name} msg={callbackEx.Message}");
        }
    }

    public void SetPreviewSink(IPreviewFrameSink? sink)
    {
        Volatile.Write(ref _previewSink, sink);
    }

    public void SuppressPreviewSubmission()
    {
        // Flashback playback temporarily owns the preview renderer. Drain
        // pending live frames so an old live texture cannot flash over a
        // scrub/playback frame when presentation mode changes.
        _previewSuppressed = true;
        Volatile.Read(ref _mjpegPreviewJitterBuffer)?.ResetForPreviewSuppression();
        DropPendingPreviewFrames("live-preview-suppressed");
    }

    public void ResumePreviewSubmission()
    {
        // Playback routing re-applies "live" on state changes that never left
        // live. Without suppression there is no playback residue to drop, and
        // a redundant drop plus MJPEG re-prime would add frames of latency.
        if (!_previewSuppressed)
        {
            return;
        }

        // Drop before clearing suppression so the first resumed frame is a new
        // live source frame, not stale queue residue from the playback period.
        DropPendingPreviewFrames("live-preview-resumed");
        _previewSuppressed = false;
        Volatile.Read(ref _mjpegPreviewJitterBuffer)?.ReprimeAfterPreviewResume();
    }

    private void DropPendingPreviewFrames(string reason)
    {
        if (Volatile.Read(ref _previewSink) is not IPreviewFrameQueueControl queueControl)
        {
            return;
        }

        try
        {
            var dropped = queueControl.DropPendingFrames(reason);
            if (dropped > 0)
            {
                Logger.Log($"UNIFIED_VIDEO_PREVIEW_PENDING_DRAIN reason={reason} dropped={dropped}");
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"UNIFIED_VIDEO_PREVIEW_PENDING_DRAIN_WARN reason={reason} type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private void OnMjpegPipelinePreviewFrameDecoded(PooledVideoFrameLease frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        FirePixelFormatObserverOnce("NV12");
        _frameLedger.RecordEvent(
            frame.SequenceNumber,
            FrameLedgerStage.PreviewEnqueued,
            subsystem: "preview",
            accepted: true);

        var previewSink = Volatile.Read(ref _previewSink);
        var jitterBuffer = Volatile.Read(ref _mjpegPreviewJitterBuffer);
        if (_previewSuppressed || previewSink == null)
        {
            jitterBuffer?.Clear();
            frame.Dispose();
            return;
        }

        if (jitterBuffer != null)
        {
            jitterBuffer.Enqueue(frame);
            return;
        }

        PooledVideoFrameLease? ownedFrame = frame;
        try
        {
            var previewPresentId = Interlocked.Increment(ref _livePreviewPresentId);
            var submitTick = Stopwatch.GetTimestamp();
            previewSink.SubmitRawFrameLease(
                ownedFrame,
                isHdr: false,
                PreviewFrameTracking.Default with
                {
                    PreviewPresentId = previewPresentId,
                    SchedulerSubmitTick = submitTick,
                });
            ownedFrame = null;
        }
        finally
        {
            ownedFrame?.Dispose();
        }
    }

    private void SubmitPreviewFrameLease(
        IPreviewFrameSink previewSink,
        PooledVideoFrame frame,
        bool isP010,
        long sourceSequence)
    {
        try
        {
            if (!frame.TryAddLease(out var lease))
            {
                Interlocked.Increment(ref _videoFramesDropped);
                _frameLedger.RecordEvent(
                    sourceSequence,
                    FrameLedgerStage.PreviewEnqueued,
                    subsystem: "preview",
                    byteDepth: frame.Length,
                    accepted: false,
                    reason: "lease_unavailable");
                return;
            }

            PooledVideoFrameLease? ownedLease = lease;
            try
            {
                var previewPresentId = Interlocked.Increment(ref _livePreviewPresentId);
                var submitTick = Stopwatch.GetTimestamp();
                previewSink.SubmitRawFrameLease(
                    ownedLease,
                    isHdr: isP010,
                    PreviewFrameTracking.Default with
                    {
                        ArrivalTick = frame.ArrivalTick,
                        SourceSequenceNumber = sourceSequence,
                        PreviewPresentId = previewPresentId,
                        SchedulerSubmitTick = submitTick,
                    });
                ownedLease = null;
            }
            finally
            {
                ownedLease?.Dispose();
            }

            _frameLedger.RecordEvent(
                sourceSequence,
                FrameLedgerStage.PreviewEnqueued,
                subsystem: "preview",
                byteDepth: frame.Length,
                accepted: true);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _videoFramesDropped);
            _frameLedger.RecordEvent(
                sourceSequence,
                FrameLedgerStage.PreviewEnqueued,
                subsystem: "preview",
                byteDepth: frame.Length,
                accepted: false,
                reason: "exception");
            Logger.Log($"UNIFIED_VIDEO_PREVIEW_FRAME_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    private unsafe void SubmitPreviewRawFrame(
        IPreviewFrameSink previewSink,
        ReadOnlySpan<byte> frameData,
        int width,
        int height,
        bool isP010,
        long arrivalTick,
        long sourceSequence)
    {
        try
        {
            fixed (byte* pointer = frameData)
            {
                var previewPresentId = Interlocked.Increment(ref _livePreviewPresentId);
                var submitTick = Stopwatch.GetTimestamp();
                previewSink.SubmitRawFrame(
                    (IntPtr)pointer,
                    frameData.Length,
                    width,
                    height,
                    isP010,
                    PreviewFrameTracking.Default with
                    {
                        ArrivalTick = arrivalTick,
                        SourceSequenceNumber = sourceSequence,
                        PreviewPresentId = previewPresentId,
                        SchedulerSubmitTick = submitTick,
                    });
            }
            _frameLedger.RecordEvent(
                sourceSequence,
                FrameLedgerStage.PreviewEnqueued,
                subsystem: "preview",
                byteDepth: frameData.Length,
                accepted: true);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _videoFramesDropped);
            _frameLedger.RecordEvent(
                sourceSequence,
                FrameLedgerStage.PreviewEnqueued,
                subsystem: "preview",
                byteDepth: frameData.Length,
                accepted: false,
                reason: "exception");
            Logger.Log($"UNIFIED_VIDEO_PREVIEW_FRAME_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    private void TrackPreviewVisualFrame(
        ReadOnlySpan<byte> frameData,
        int width,
        int height,
        PooledVideoPixelFormat pixelFormat,
        long arrivalTick,
        long sequenceNumber)
    {
        try
        {
            Interlocked.Exchange(ref _visualCadenceCpuDataUnavailable, 0);

            // Timed here, outside the trackers' locks. Runs on the read thread (raw and dual paths) or the MJPEG
            // emitter (decoded paths), so the trace attributes it to whichever thread did the work.
            var scanStartTick = Stopwatch.GetTimestamp();
            _visualCadenceTracker.RecordFrame(
                frameData,
                width,
                height,
                pixelFormat,
                timestampTick: arrivalTick);
            _visualCenterCadenceTracker.RecordFrame(
                frameData,
                width,
                height,
                pixelFormat,
                timestampTick: arrivalTick);
            var scanTicks = Stopwatch.GetTimestamp() - scanStartTick;
            PerfMetrics.CaptureVisualScan.RecordTicks(scanTicks);
            FrameTrace.Record(FrameTraceEventKind.CaptureVisualScan, scanStartTick, scanTicks, arrivalTick);
        }
        catch (Exception ex)
        {
            Logger.Log(
                $"UNIFIED_VIDEO_VISUAL_CADENCE_FAIL type={ex.GetType().Name} " +
                $"msg={ex.Message} width={width} height={height} fmt={pixelFormat} seq={sequenceNumber}");
        }
    }

    private void MarkPreviewVisualCadenceUnavailable(string reason)
    {
        if (Interlocked.CompareExchange(ref _visualCadenceCpuDataUnavailable, 1, 0) != 0)
        {
            return;
        }

        _visualCadenceTracker.Reset();
        _visualCenterCadenceTracker.Reset();
        Logger.Log($"UNIFIED_VIDEO_VISUAL_CADENCE_UNAVAILABLE reason={reason}");
    }

    private void RecordRecordingEnqueue(long sourceSequence, bool accepted, string? reason)
    {
        if (!accepted)
        {
            Interlocked.Increment(ref _recordingFramesRejected);
            if (string.Equals(reason, "queue_rejected", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _recordingQueueRejectedFrames);
            }
        }

        _frameLedger.RecordEvent(
            sourceSequence,
            FrameLedgerStage.RecordingEnqueued,
            subsystem: "recording",
            accepted: accepted,
            reason: reason);
    }

    private void EnqueueRecordingFrame(ReadOnlySpan<byte> frameData, int width, int height, bool isP010, long sourceSequence)
    {
        if (!Volatile.Read(ref _recordingActive))
        {
            return;
        }

        var encoder = Volatile.Read(ref _recordingEncoder);
        if (encoder == null)
        {
            return;
        }

        Interlocked.Increment(ref _recordingFramesDelivered);

        try
        {
            var expectedSize = PooledVideoFrame.GetFrameSizeBytes(width, height, isP010);
            if (frameData.Length < expectedSize)
            {
                Interlocked.Increment(ref _videoFramesDropped);
                RecordRecordingEnqueue(sourceSequence, accepted: false, reason: "frame_size_mismatch");
                Logger.Log(
                    "UNIFIED_VIDEO_FRAME_SIZE_MISMATCH " +
                    $"expected={expectedSize} actual={frameData.Length} width={width} height={height} isP010={isP010}");
                return;
            }

            var accepted = encoder.TryEnqueueRawVideoFrame(frameData, expectedSize);
            if (accepted)
            {
                Interlocked.Increment(ref _videoFramesWrittenToSink);
            }
            RecordRecordingEnqueue(sourceSequence, accepted, accepted ? null : "queue_rejected");
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _videoFramesDropped);
            RecordRecordingEnqueue(sourceSequence, accepted: false, reason: "exception");
            Logger.Log($"UNIFIED_VIDEO_RECORDING_FRAME_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    private void EnqueueRecordingFrame(PooledVideoFrame frame)
    {
        if (!Volatile.Read(ref _recordingActive))
        {
            return;
        }

        var encoder = Volatile.Read(ref _recordingEncoder);
        if (encoder == null)
        {
            return;
        }

        Interlocked.Increment(ref _recordingFramesDelivered);

        try
        {
            var isP010 = frame.PixelFormat == PooledVideoPixelFormat.P010;
            var expectedSize = PooledVideoFrame.GetFrameSizeBytes(frame.Width, frame.Height, isP010);
            if (frame.Length < expectedSize)
            {
                Interlocked.Increment(ref _videoFramesDropped);
                RecordRecordingEnqueue(frame.SequenceNumber, accepted: false, reason: "frame_size_mismatch");
                Logger.Log(
                    "UNIFIED_VIDEO_FRAME_SIZE_MISMATCH " +
                    $"expected={expectedSize} actual={frame.Length} width={frame.Width} height={frame.Height} isP010={isP010}");
                return;
            }

            if (encoder is IRawVideoFrameLeaseTryEncoder leaseEncoder &&
                frame.TryAddLease(out var lease))
            {
                try
                {
                    var accepted = leaseEncoder.TryEnqueueRawVideoFrame(lease);
                    lease = null;
                    if (accepted)
                    {
                        Interlocked.Increment(ref _videoFramesWrittenToSink);
                    }
                    RecordRecordingEnqueue(frame.SequenceNumber, accepted, accepted ? null : "queue_rejected");
                }
                finally
                {
                    lease?.Dispose();
                }
            }
            else
            {
                var accepted = encoder.TryEnqueueRawVideoFrame(frame.Memory.Span, expectedSize);
                if (accepted)
                {
                    Interlocked.Increment(ref _videoFramesWrittenToSink);
                }
                RecordRecordingEnqueue(frame.SequenceNumber, accepted, accepted ? null : "queue_rejected");
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _videoFramesDropped);
            RecordRecordingEnqueue(frame.SequenceNumber, accepted: false, reason: "exception");
            Logger.Log($"UNIFIED_VIDEO_RECORDING_FRAME_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    private void EnqueueGpuRecordingFrame(IGpuVideoFrameTryEncoder encoder, IntPtr texture, int subresource, long sourceSequence, long arrivalTick)
    {
        Interlocked.Increment(ref _recordingFramesDelivered);
        try
        {
            var accepted = encoder.TryEnqueueGpuVideoFrame(texture, subresource, arrivalTick);
            if (accepted)
            {
                Interlocked.Increment(ref _videoFramesWrittenToSink);
            }
            RecordRecordingEnqueue(sourceSequence, accepted, accepted ? null : "queue_rejected");
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _videoFramesDropped);
            RecordRecordingEnqueue(sourceSequence, accepted: false, reason: "exception");
            Logger.Log($"UNIFIED_VIDEO_GPU_RECORDING_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    private void EnqueueGpuRecordingFrameLease(IGpuVideoFrameTryEncoder encoder, GpuVideoFrameLease frameLease, long sourceSequence, long arrivalTick)
    {
        Interlocked.Increment(ref _recordingFramesDelivered);
        try
        {
            bool accepted;
            if (encoder is IGpuVideoFrameLeaseTryEncoder leaseEncoder &&
                frameLease.TryAddLease(out var consumerLease))
            {
                try
                {
                    accepted = leaseEncoder.TryEnqueueGpuVideoFrame(consumerLease, arrivalTick);
                    consumerLease = null;
                }
                finally
                {
                    consumerLease?.Dispose();
                }
            }
            else
            {
                accepted = encoder.TryEnqueueGpuVideoFrame(frameLease.TexturePointer, frameLease.SubresourceIndex, arrivalTick);
            }

            if (accepted)
            {
                Interlocked.Increment(ref _videoFramesWrittenToSink);
            }
            RecordRecordingEnqueue(sourceSequence, accepted, accepted ? null : "queue_rejected");
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _videoFramesDropped);
            RecordRecordingEnqueue(sourceSequence, accepted: false, reason: "exception");
            Logger.Log($"UNIFIED_VIDEO_GPU_RECORDING_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    private void RecordFlashbackEnqueue(long sourceSequence, bool accepted, string? reason)
    {
        _frameLedger.RecordEvent(
            sourceSequence,
            FrameLedgerStage.FlashbackEnqueued,
            subsystem: "flashback",
            accepted: accepted,
            reason: reason);
    }

    private void RecordFlashbackOutcome(
        FlashbackEncoderSink sink,
        long sourceSequence,
        bool accepted,
        string? rejectReason = null)
    {
        var reason = accepted ? null : rejectReason ?? "queue_rejected";
        RecordFlashbackRecordingAccounting(sink, accepted, sourceSequence, reason);
        RecordFlashbackEnqueue(sourceSequence, accepted, reason);
    }

    private void EnqueueFlashbackFrame(ReadOnlySpan<byte> frameData, int width, int height, bool isP010, long sourceSequence)
    {
        var sink = Volatile.Read(ref _flashbackSink);
        if (sink == null)
        {
            return;
        }

        try
        {
            var expectedSize = PooledVideoFrame.GetFrameSizeBytes(width, height, isP010);
            if (frameData.Length < expectedSize)
            {
                RecordFlashbackOutcome(sink, sourceSequence, accepted: false, rejectReason: "frame_size_mismatch");
                return;
            }

            var accepted = sink.TryEnqueueRawVideoFrame(frameData, expectedSize);
            RecordFlashbackOutcome(sink, sourceSequence, accepted);
        }
        catch (Exception ex)
        {
            RecordFlashbackOutcome(sink, sourceSequence, accepted: false, rejectReason: "exception");
            Logger.Log($"UNIFIED_VIDEO_FLASHBACK_FRAME_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    private void EnqueueFlashbackFrame(PooledVideoFrame frame)
    {
        var sink = Volatile.Read(ref _flashbackSink);
        if (sink == null)
        {
            return;
        }

        try
        {
            var isP010 = frame.PixelFormat == PooledVideoPixelFormat.P010;
            var expectedSize = PooledVideoFrame.GetFrameSizeBytes(frame.Width, frame.Height, isP010);
            if (frame.Length < expectedSize)
            {
                RecordFlashbackOutcome(
                    sink,
                    frame.SequenceNumber,
                    accepted: false,
                    rejectReason: "frame_size_mismatch");
                return;
            }

            if (sink is IRawVideoFrameLeaseTryEncoder leaseEncoder &&
                frame.TryAddLease(out var lease))
            {
                try
                {
                    var accepted = leaseEncoder.TryEnqueueRawVideoFrame(lease);
                    lease = null;
                    RecordFlashbackOutcome(sink, frame.SequenceNumber, accepted);
                }
                finally
                {
                    lease?.Dispose();
                }

                return;
            }

            var rawAccepted = sink.TryEnqueueRawVideoFrame(frame.Memory.Span, expectedSize);
            RecordFlashbackOutcome(sink, frame.SequenceNumber, rawAccepted);
        }
        catch (Exception ex)
        {
            RecordFlashbackOutcome(sink, frame.SequenceNumber, accepted: false, rejectReason: "exception");
            Logger.Log($"UNIFIED_VIDEO_FLASHBACK_FRAME_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    private void EnqueueFlashbackGpuFrame(IntPtr texture, int subresource, long sourceSequence, long arrivalTick)
    {
        var sink = Volatile.Read(ref _flashbackSink);
        if (sink == null)
        {
            return;
        }

        try
        {
            var accepted = sink.TryEnqueueGpuVideoFrame(texture, subresource, arrivalTick);
            RecordFlashbackOutcome(sink, sourceSequence, accepted);
        }
        catch (Exception ex)
        {
            RecordFlashbackOutcome(sink, sourceSequence, accepted: false, rejectReason: "exception");
            Logger.Log($"UNIFIED_VIDEO_FLASHBACK_GPU_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    private void EnqueueFlashbackGpuFrameLease(FlashbackEncoderSink sink, GpuVideoFrameLease frameLease, long sourceSequence, long arrivalTick)
    {
        try
        {
            bool accepted;
            if (frameLease.TryAddLease(out var consumerLease))
            {
                try
                {
                    accepted = sink.TryEnqueueGpuVideoFrame(consumerLease, arrivalTick);
                    consumerLease = null;
                }
                finally
                {
                    consumerLease?.Dispose();
                }
            }
            else
            {
                accepted = sink.TryEnqueueGpuVideoFrame(frameLease.TexturePointer, frameLease.SubresourceIndex, arrivalTick);
            }

            RecordFlashbackOutcome(sink, sourceSequence, accepted);
        }
        catch (Exception ex)
        {
            RecordFlashbackOutcome(sink, sourceSequence, accepted: false, rejectReason: "exception");
            Logger.Log($"UNIFIED_VIDEO_FLASHBACK_GPU_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
    }

    private void RecordFlashbackRecordingAccounting(
        FlashbackEncoderSink sink,
        bool accepted,
        long sourceSequence,
        string? rejectedReason)
    {
        if (!Volatile.Read(ref _flashbackRecordingAccountingActive) ||
            !sink.IsRecordingActive)
        {
            return;
        }

        Interlocked.Increment(ref _recordingFramesDelivered);
        if (accepted)
        {
            TrackFlashbackRecordingAcceptedSequence(sourceSequence);
            Interlocked.Increment(ref _videoFramesWrittenToSink);
            return;
        }

        Interlocked.Increment(ref _recordingFramesRejected);
        if (string.Equals(rejectedReason, "queue_rejected", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _recordingQueueRejectedFrames);
        }
    }

    private void TrackFlashbackRecordingAcceptedSequence(long sourceSequence)
    {
        while (true)
        {
            var last = Interlocked.Read(ref _flashbackRecordingLastAcceptedSequence);
            if (sourceSequence <= last)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _flashbackRecordingLastAcceptedSequence, sourceSequence, last) == last)
            {
                if (last >= 0 && sourceSequence > last + 1)
                {
                    Interlocked.Add(ref _flashbackRecordingSequenceGaps, sourceSequence - last - 1);
                }

                return;
            }
        }
    }

}

// Ring buffer of recent per-frame routing decisions. It gives automation a
// compact "flight recorder" for one source sequence across capture, preview,
// Flashback, and recording without writing a log line for every frame forever.
internal sealed class FrameLedger
{
    public const int DefaultCapacity = 4096;

    private readonly object _sync = new();
    private readonly EventEntry[] _entries;
    private int _nextIndex;
    private int _count;
    private long _totalEventsRecorded;
    private long _eventsDroppedByRetention;

    public FrameLedger(int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Frame ledger capacity must be positive.");
        }

        _entries = new EventEntry[capacity];
    }

    public int Capacity => _entries.Length;

    public void Reset()
    {
        lock (_sync)
        {
            Array.Clear(_entries);
            _nextIndex = 0;
            _count = 0;
            _totalEventsRecorded = 0;
            _eventsDroppedByRetention = 0;
        }
    }

    public void RecordCaptureArrived(FrameIdentity identity, string subsystem = "capture")
    {
        Record(
            sourceSequence: identity.SourceSequence,
            stage: FrameLedgerStage.CaptureArrived,
            qpcTimestamp: identity.CaptureArrivalQpc,
            subsystem: subsystem,
            queueDepth: null,
            byteDepth: identity.CompressedByteLength > 0 ? (long?)identity.CompressedByteLength : null,
            accepted: true,
            reason: null,
            identity: identity);
    }

    public void RecordEvent(
        long sourceSequence,
        FrameLedgerStage stage,
        long qpcTimestamp = 0,
        string subsystem = "",
        int? queueDepth = null,
        long? byteDepth = null,
        bool? accepted = null,
        string? reason = null)
    {
        Record(
            sourceSequence,
            stage,
            qpcTimestamp == 0 ? Stopwatch.GetTimestamp() : qpcTimestamp,
            string.IsNullOrWhiteSpace(subsystem) ? stage.ToString() : subsystem,
            queueDepth,
            byteDepth,
            accepted,
            reason,
            identity: null);
    }

    public FrameLedgerSummary GetSummary(int maxEvents = 64)
    {
        if (maxEvents < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEvents), "Frame ledger max event count cannot be negative.");
        }

        lock (_sync)
        {
            if (_count == 0 || maxEvents == 0)
            {
                return new FrameLedgerSummary(
                    Capacity,
                    _totalEventsRecorded,
                    _eventsDroppedByRetention,
                    RecentEventCount: 0,
                    OldestSourceSequence: null,
                    NewestSourceSequence: null,
                    RecentEvents: Array.Empty<FrameLedgerEventSnapshot>());
            }

            var eventCount = Math.Min(_count, maxEvents);
            var firstIndex = GetChronologicalIndex(_count - eventCount);
            var events = new FrameLedgerEventSnapshot[eventCount];
            long? oldest = null;
            long? newest = null;
            for (var i = 0; i < eventCount; i++)
            {
                var entry = _entries[(firstIndex + i) % Capacity];
                events[i] = entry.ToSnapshot();
                oldest ??= entry.SourceSequence;
                newest = entry.SourceSequence;
            }

            return new FrameLedgerSummary(
                Capacity,
                _totalEventsRecorded,
                _eventsDroppedByRetention,
                eventCount,
                oldest,
                newest,
                events);
        }
    }

    private void Record(
        long sourceSequence,
        FrameLedgerStage stage,
        long qpcTimestamp,
        string subsystem,
        int? queueDepth,
        long? byteDepth,
        bool? accepted,
        string? reason,
        FrameIdentity? identity)
    {
        lock (_sync)
        {
            _entries[_nextIndex] = new EventEntry(
                sourceSequence,
                stage,
                qpcTimestamp,
                subsystem,
                queueDepth,
                byteDepth,
                accepted,
                reason,
                identity);

            _nextIndex = (_nextIndex + 1) % Capacity;
            _totalEventsRecorded++;
            if (_count < Capacity)
            {
                _count++;
            }
            else
            {
                _eventsDroppedByRetention++;
            }
        }
    }

    private int GetChronologicalIndex(int offset)
    {
        var start = _count == Capacity ? _nextIndex : 0;
        return (start + offset) % Capacity;
    }

    private readonly struct EventEntry
    {
        public EventEntry(
            long sourceSequence,
            FrameLedgerStage stage,
            long qpcTimestamp,
            string subsystem,
            int? queueDepth,
            long? byteDepth,
            bool? accepted,
            string? reason,
            FrameIdentity? identity)
        {
            SourceSequence = sourceSequence;
            Stage = stage;
            QpcTimestamp = qpcTimestamp;
            Subsystem = subsystem;
            QueueDepth = queueDepth;
            ByteDepth = byteDepth;
            Accepted = accepted;
            Reason = reason;
            Identity = identity;
        }

        public long SourceSequence { get; }
        public FrameLedgerStage Stage { get; }
        public long QpcTimestamp { get; }
        public string Subsystem { get; }
        public int? QueueDepth { get; }
        public long? ByteDepth { get; }
        public bool? Accepted { get; }
        public string? Reason { get; }
        public FrameIdentity? Identity { get; }

        public FrameLedgerEventSnapshot ToSnapshot()
            => new(
                SourceSequence,
                Stage,
                QpcTimestamp,
                Subsystem,
                QueueDepth,
                ByteDepth,
                Accepted,
                Reason,
                Identity);
    }
}
