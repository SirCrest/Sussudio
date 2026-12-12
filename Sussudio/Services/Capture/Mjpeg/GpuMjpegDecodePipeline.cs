using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using Sussudio.Services.Gpu;
using Sussudio.Services.Performance;
using Sussudio.Services.Runtime;

namespace Sussudio.Services.Capture.Mjpeg;

/// <summary>
/// GPU-accelerated MJPEG decode pipeline backed by <see cref="D3D11GpuMjpegDecoder"/> and,
/// when running on an NVIDIA GPU, <see cref="NvdecGpuMjpegDecoder"/> via driver-bundled
/// CUDA/CUVID -&gt; D3D11 VRAM interop.
/// Outputs GPU-resident DXGI_FORMAT_NV12 textures directly on <see cref="SharedD3DDeviceManager.Device"/>
/// in strict monotonic sequence order with zero 12 MB CPU pixel buffers.
/// Adaptive routing:
/// 1) 100% GPU D3D11 fused Huffman + AAN IDCT when restart markers (DRI &gt; 0) are present.
/// 2) NVIDIA CUVID/NVDEC GPU decode + zero-copy VRAM interop when DRI == 0 on NVIDIA GPUs.
/// 3) Lightweight sparse Huffman workers feeding the GPU AAN IDCT compute shader as universal fallback.
/// </summary>
internal sealed class GpuMjpegDecodePipeline : IDisposable
{
    public delegate void EmitGpuFrameCallback(
        IntPtr gpuTexture,
        int subresourceIndex,
        int width,
        int height,
        long arrivalTick,
        long sequenceNumber);

    private const long DefaultCompressedQueueByteBudget = 24L * 1024 * 1024;
    private const int InitialSparseTokenCapacity = 1024 * 1024; // 2 MB per pooled workspace; grows if needed.
    private const int MaxPooledWorkspaces = 10;
    private const int MaxConsecutiveNvdecFailures = 5;

    private readonly EmitGpuFrameCallback _emitCallback;
    private readonly Action<Exception>? _fatalErrorCallback;
    private readonly Func<bool>? _strictFrameConsumerActive;
    private readonly D3D11GpuMjpegDecoder _gpuDecoder;
    private readonly NvdecGpuMjpegDecoder? _nvdecDecoder;
    private int _nvdecDisabled;
    private int _nvdecConsecutiveFailures;
    private readonly Channel<CompressedWorkItem> _workQueue;
    private readonly FrameFingerprintCadenceTracker _packetHashTracker = new();
    private readonly int _parseWorkerCount;
    private readonly Thread[] _parseWorkers;
    private readonly Thread _gpuSubmitThread;
    private readonly AutoResetEvent _submitSignal = new(false);

    private readonly ConcurrentBag<SparseWorkspace> _workspacePool = new();
    private int _pooledWorkspaceCount;

    private readonly object _reorderLock = new();
    private readonly Dictionary<long, PreparedGpuFrame> _reorderMap = new(32);
    private readonly HashSet<long> _knownMissing = new();
    private long _nextEmitSeq;
    private long _waitingSeq = -1;
    private long _waitingSinceTick;
    private readonly long _reorderGapDeadlineTicks;
    private readonly long _shedAgeTicks;
    private readonly bool _loadSheddingEnabled =
        EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_MJPEG_LOAD_SHED", 1, 0, 1) != 0;
    private readonly string _decodeMmcssTask =
        Environment.GetEnvironmentVariable("SUSSUDIO_MJPEG_DECODE_MMCSS_TASK") ?? "Playback";
    private readonly int _decodeMmcssPriority =
        EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_MJPEG_DECODE_MMCSS_PRIORITY", 0, -2, 2);

    // Timing ring buffers matching ParallelMjpegDecodePipeline.PipelineTimingMetrics.
    private readonly object _timingLock = new();
    private readonly object[] _perWorkerTimingLocks;
    private readonly double[][] _perWorkerDecodeMs;
    private readonly int[] _perWorkerDecodeCount;
    private readonly int[] _perWorkerDecodeIndex;
    private readonly double[] _reorderLatencyMs = new double[300];
    private int _reorderLatencyCount;
    private int _reorderLatencyIndex;
    private readonly double[] _pipelineLatencyMs = new double[300];
    private int _pipelineLatencyCount;
    private int _pipelineLatencyIndex;

    private volatile bool _stopped;
    private int _stopRequested;
    private int _threadsStopped;
    private int _fatalErrorSignaled;
    private int _resourcesDisposed;
    private int _disposed;
    private int _firstDecodePathLogged;

    private long _nextDispatchSeq;
    private long _totalFramesDecoded;
    private long _totalFramesEmitted;
    private long _totalFramesDropped;
    private long _compressedFramesQueued;
    private long _compressedFramesDequeued;
    private long _compressedDropsQueueFull;
    private long _compressedDropsByteBudget;
    private long _compressedDropsDisposed;
    private long _startupInvalidCompressedDrops;
    private long _loadShedDrops;
    private long _decodeFailures;
    private long _reorderCollisions;
    private long _emitFailures;
    private long _reorderSkips;
    private long _reorderForceDrops;
    private int _compressedQueueDepth;
    private long _compressedQueueBytes;
    private int _peakReorderDepth;
    private long _peakCompressedQueueBytes;

    public int WorkerCount => _parseWorkerCount;

    private readonly record struct CompressedWorkItem(
        byte[] JpegBuffer,
        int JpegLength,
        int Width,
        int Height,
        long ArrivalTick,
        long SeqNo,
        long EnqueueTick);

    private sealed class SparseWorkspace
    {
        public uint[] BlockMeta;
        public short[] BlockDc;
        public ushort[] SparseTokens;
        public readonly JpegParsedFrameHeader Header = new();

        public SparseWorkspace(int initialBlocks, int initialSparseTokens)
        {
            BlockMeta = new uint[initialBlocks];
            BlockDc = new short[initialBlocks];
            SparseTokens = new ushort[initialSparseTokens];
        }

        public void EnsureBlockCapacity(int totalBlocks)
        {
            if (BlockMeta.Length < totalBlocks)
            {
                var next = Math.Max(totalBlocks, BlockMeta.Length * 2);
                BlockMeta = new uint[next];
                BlockDc = new short[next];
            }
        }

        public bool TryGrowSparseBuffer()
        {
            if (SparseTokens.Length >= JpegFrameParser.MaxSparseTokensLimit)
            {
                return false;
            }

            var next = Math.Min(SparseTokens.Length * 2, JpegFrameParser.MaxSparseTokensLimit);
            SparseTokens = new ushort[next];
            return true;
        }
    }

    private sealed class PreparedGpuFrame
    {
        public long SeqNo;
        public long ArrivalTick;
        public long ParseDoneTick;
        public long ParseTicks;
        public ushort WorkerTraceArg;
        public bool UseGpuRestartPath;
        public byte[]? RawJpegBuffer;
        public int RawJpegLength;
        public SparseWorkspace? Workspace;
        public int SparseTokenCount;
        public JpegParsedFrameHeader? RestartHeader;
        public NvdecGpuMjpegDecoder.CudaNv12Frame? NvdecFrame;
        public JpegSubsampling NvdecSubsampling;
    }

    public bool IsNvdecActive => _nvdecDecoder != null && Volatile.Read(ref _nvdecDisabled) == 0;

    public GpuMjpegDecodePipeline(
        SharedD3DDeviceManager d3dManager,
        int width,
        int height,
        EmitGpuFrameCallback emitCallback,
        Action<Exception>? fatalErrorCallback = null,
        double fps = 120.0,
        Func<bool>? strictFrameConsumerActive = null)
        : this(d3dManager, width, height, emitCallback, fatalErrorCallback, fps, strictFrameConsumerActive, allowNvdec: true)
    {
    }

    internal GpuMjpegDecodePipeline(
        SharedD3DDeviceManager d3dManager,
        int width,
        int height,
        EmitGpuFrameCallback emitCallback,
        Action<Exception>? fatalErrorCallback,
        double fps,
        Func<bool>? strictFrameConsumerActive,
        bool allowNvdec)
    {
        ArgumentNullException.ThrowIfNull(d3dManager);
        _emitCallback = emitCallback ?? throw new ArgumentNullException(nameof(emitCallback));
        _fatalErrorCallback = fatalErrorCallback;
        _strictFrameConsumerActive = strictFrameConsumerActive;

        _gpuDecoder = new D3D11GpuMjpegDecoder(d3dManager, width, height, D3D11GpuMjpegDecoder.DefaultTextureRingSize);
        if (allowNvdec)
        {
            if (NvdecGpuMjpegDecoder.TryCreate(_gpuDecoder.Device, width, height, out var nvdec, out var nvdecReason))
            {
                _nvdecDecoder = nvdec;
            }
            else
            {
                Logger.Log($"GPU_MJPEG_NVDEC_UNAVAILABLE reason={nvdecReason} fallback=d3d11_compute");
            }
        }

        _parseWorkerCount = _nvdecDecoder != null
            ? _nvdecDecoder.WorkerCount
            : (Environment.ProcessorCount >= 12 ? 5 : (Environment.ProcessorCount >= 8 ? 4 : 2));

        var nominalFps = fps > 1.0 ? fps : 120.0;
        var framePeriodMs = 1000.0 / nominalFps;
        var gapDeadlineMs = Math.Clamp(framePeriodMs * 2.5, 16.0, 100.0);
        _reorderGapDeadlineTicks = (long)(gapDeadlineMs * Stopwatch.Frequency / 1000.0);
        _shedAgeTicks = (long)(Math.Clamp(framePeriodMs * 4.0, 30.0, 160.0) * Stopwatch.Frequency / 1000.0);

        _workQueue = Channel.CreateBounded<CompressedWorkItem>(new BoundedChannelOptions(_parseWorkerCount * 6)
        {
            SingleWriter = false,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

        _perWorkerTimingLocks = new object[_parseWorkerCount];
        _perWorkerDecodeMs = new double[_parseWorkerCount][];
        _perWorkerDecodeCount = new int[_parseWorkerCount];
        _perWorkerDecodeIndex = new int[_parseWorkerCount];
        _parseWorkers = new Thread[_parseWorkerCount];

        try
        {
            for (var i = 0; i < _parseWorkerCount; i++)
            {
                _perWorkerTimingLocks[i] = new object();
                _perWorkerDecodeMs[i] = new double[300];
                var workerIdx = i;
                _parseWorkers[i] = new Thread(() => ParseWorkerLoop(workerIdx))
                {
                    IsBackground = true,
                    Name = $"GpuMjpegParse-{i}",
                };
                _parseWorkers[i].Start();
            }

            _gpuSubmitThread = new Thread(GpuSubmitLoop)
            {
                IsBackground = true,
                Name = "GpuMjpegSubmit",
            };
            _gpuSubmitThread.Start();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public bool EnqueueFrame(ReadOnlySpan<byte> jpegData, int width, int height, long arrivalTick)
    {
        if (_stopped || jpegData.IsEmpty)
        {
            return false;
        }

        if (Volatile.Read(ref _compressedFramesQueued) == 0 &&
            Volatile.Read(ref _compressedFramesDequeued) == 0 &&
            !(jpegData.Length >= 2 && jpegData[0] == 0xFF && jpegData[1] == 0xD8))
        {
            var dropped = Interlocked.Increment(ref _totalFramesDropped);
            var startupDrops = Interlocked.Increment(ref _startupInvalidCompressedDrops);
            Interlocked.Increment(ref _compressedDropsDisposed);
            if (startupDrops <= 8 || startupDrops % 30 == 0)
            {
                Logger.Log(
                    $"GPU_MJPEG_PIPELINE_STARTUP_DROP reason=missing_soi drops={startupDrops} " +
                    $"totalDropped={dropped} bytes={jpegData.Length}");
            }

            return false;
        }

        var seq = Interlocked.Increment(ref _nextDispatchSeq) - 1;
        var buffer = ArrayPool<byte>.Shared.Rent(jpegData.Length);
        jpegData.CopyTo(buffer);

        var queuedBytes = Interlocked.Add(ref _compressedQueueBytes, jpegData.Length);
        if (queuedBytes > DefaultCompressedQueueByteBudget)
        {
            Interlocked.Add(ref _compressedQueueBytes, -jpegData.Length);
            ArrayPool<byte>.Shared.Return(buffer);
            var dropped = Interlocked.Increment(ref _totalFramesDropped);
            var byteBudgetDrops = Interlocked.Increment(ref _compressedDropsByteBudget);
            MarkKnownMissing(seq);
            if (dropped == 1 || dropped % 30 == 0)
            {
                Logger.Log(
                    $"GPU_MJPEG_PIPELINE_COMPRESSED_DROP reason=byte_budget seq={seq} " +
                    $"drops={byteBudgetDrops} totalDropped={dropped} queuedBytes={queuedBytes}");
            }

            return false;
        }

        var currentPeak = Interlocked.Read(ref _peakCompressedQueueBytes);
        if (queuedBytes > currentPeak)
        {
            Interlocked.CompareExchange(ref _peakCompressedQueueBytes, queuedBytes, currentPeak);
        }

        Interlocked.Increment(ref _compressedFramesQueued);
        Interlocked.Increment(ref _compressedQueueDepth);

        if (!_workQueue.Writer.TryWrite(
                new CompressedWorkItem(buffer, jpegData.Length, width, height, arrivalTick, seq, Stopwatch.GetTimestamp())))
        {
            Interlocked.Add(ref _compressedQueueBytes, -jpegData.Length);
            AtomicCounter.TryDecrement(ref _compressedQueueDepth);
            Interlocked.Decrement(ref _compressedFramesQueued);
            ArrayPool<byte>.Shared.Return(buffer);
            var dropped = Interlocked.Increment(ref _totalFramesDropped);
            var fullDrops = Interlocked.Increment(ref _compressedDropsQueueFull);
            MarkKnownMissing(seq);
            if (dropped == 1 || dropped % 30 == 0)
            {
                Logger.Log(
                    $"GPU_MJPEG_PIPELINE_COMPRESSED_DROP reason=queue_full seq={seq} " +
                    $"drops={fullDrops} totalDropped={dropped}");
            }

            return false;
        }

        var packetHash = FrameFingerprintCadenceTracker.ComputeHash(jpegData);
        _packetHashTracker.RecordFrame(packetHash, arrivalTick);
        return true;
    }

    public FrameFingerprintCadenceTracker.Metrics GetPacketHashMetrics()
        => _packetHashTracker.GetMetrics();

    public ParallelMjpegDecodePipeline.PipelineTimingMetrics GetTimingMetrics()
    {
        var perWorker = new ParallelMjpegDecodePipeline.PerDecoderMetrics[_parseWorkerCount];
        var allDecodeSamples = new List<double>(_parseWorkerCount * 64);

        for (var i = 0; i < _parseWorkerCount; i++)
        {
            double[] workerCopy;
            lock (_perWorkerTimingLocks[i])
            {
                var count = _perWorkerDecodeCount[i];
                workerCopy = new double[count];
                Array.Copy(_perWorkerDecodeMs[i], 0, workerCopy, 0, count);
            }

            allDecodeSamples.AddRange(workerCopy);
            ComputeSummary(workerCopy, out var avg, out var p95, out var max);
            perWorker[i] = new ParallelMjpegDecodePipeline.PerDecoderMetrics(i, workerCopy.Length, avg, p95, max);
        }

        ComputeSummary(allDecodeSamples.ToArray(), out var decodeAvg, out var decodeP95, out var decodeMax);

        double[] reorderCopy;
        double[] pipelineCopy;
        lock (_timingLock)
        {
            reorderCopy = new double[_reorderLatencyCount];
            Array.Copy(_reorderLatencyMs, 0, reorderCopy, 0, _reorderLatencyCount);
            pipelineCopy = new double[_pipelineLatencyCount];
            Array.Copy(_pipelineLatencyMs, 0, pipelineCopy, 0, _pipelineLatencyCount);
        }

        ComputeSummary(reorderCopy, out var reorderAvg, out var reorderP95, out var reorderMax);
        ComputeSummary(pipelineCopy, out var pipelineAvg, out var pipelineP95, out var pipelineMax);

        int reorderDepth;
        lock (_reorderLock)
        {
            reorderDepth = _reorderMap.Count;
        }

        return new ParallelMjpegDecodePipeline.PipelineTimingMetrics(
            DecoderCount: _parseWorkerCount,
            DecodeSampleCount: allDecodeSamples.Count,
            DecodeAvgMs: decodeAvg,
            DecodeP95Ms: decodeP95,
            DecodeMaxMs: decodeMax,
            ReorderSampleCount: reorderCopy.Length,
            ReorderAvgMs: reorderAvg,
            ReorderP95Ms: reorderP95,
            ReorderMaxMs: reorderMax,
            PipelineSampleCount: pipelineCopy.Length,
            PipelineAvgMs: pipelineAvg,
            PipelineP95Ms: pipelineP95,
            PipelineMaxMs: pipelineMax,
            TotalDecoded: Interlocked.Read(ref _totalFramesDecoded),
            TotalEmitted: Interlocked.Read(ref _totalFramesEmitted),
            TotalDropped: Interlocked.Read(ref _totalFramesDropped),
            CompressedFramesQueued: Interlocked.Read(ref _compressedFramesQueued),
            CompressedFramesDequeued: Interlocked.Read(ref _compressedFramesDequeued),
            CompressedDropsQueueFull: Interlocked.Read(ref _compressedDropsQueueFull),
            CompressedDropsByteBudget: Interlocked.Read(ref _compressedDropsByteBudget),
            CompressedDropsDisposed: Interlocked.Read(ref _compressedDropsDisposed),
            LoadShedDrops: Interlocked.Read(ref _loadShedDrops),
            DecodeFailures: Interlocked.Read(ref _decodeFailures),
            ReorderCollisions: Interlocked.Read(ref _reorderCollisions),
            EmitFailures: Interlocked.Read(ref _emitFailures),
            CompressedQueueDepth: Volatile.Read(ref _compressedQueueDepth),
            CompressedQueueBytes: Interlocked.Read(ref _compressedQueueBytes),
            CompressedQueueByteBudget: DefaultCompressedQueueByteBudget,
            ReorderSkips: Interlocked.Read(ref _reorderSkips),
            ReorderBufferDepth: reorderDepth,
            PeakReorderDepth: Volatile.Read(ref _peakReorderDepth),
            PeakCompressedQueueBytes: Interlocked.Read(ref _peakCompressedQueueBytes),
            ReorderRingForceDrops: Interlocked.Read(ref _reorderForceDrops),
            PerDecoder: perWorker);
    }

    public bool TryStop(TimeSpan timeout, out string? failureReason)
    {
        failureReason = null;
        if (Interlocked.Exchange(ref _stopRequested, 1) != 0)
        {
            return Volatile.Read(ref _threadsStopped) != 0;
        }

        _stopped = true;
        _workQueue.Writer.TryComplete();
        _submitSignal.Set();

        var deadline = Stopwatch.GetTimestamp() + (long)(Math.Max(100.0, timeout.TotalMilliseconds) * Stopwatch.Frequency / 1000.0);
        var allStopped = true;

        for (var i = 0; i < _parseWorkers.Length; i++)
        {
            var remainingMs = GetRemainingMs(deadline);
            if (_parseWorkers[i] != null && !_parseWorkers[i].Join(remainingMs))
            {
                allStopped = false;
                failureReason = $"parse_worker_{i}_join_timeout";
            }
        }

        _submitSignal.Set();
        var submitRemainingMs = GetRemainingMs(deadline);
        if (_gpuSubmitThread != null && !_gpuSubmitThread.Join(submitRemainingMs))
        {
            allStopped = false;
            failureReason ??= "gpu_submit_thread_join_timeout";
        }

        if (allStopped)
        {
            Volatile.Write(ref _threadsStopped, 1);
            DrainRemainingItems();
        }

        return allStopped;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        TryStop(TimeSpan.FromSeconds(5), out var failureReason);
        if (Volatile.Read(ref _threadsStopped) == 0)
        {
            Logger.Log($"GPU_MJPEG_DISPOSE_SKIP_ACTIVE_THREADS reason='{failureReason ?? "timeout"}'");
            return;
        }

        if (Interlocked.Exchange(ref _resourcesDisposed, 1) == 0)
        {
            DrainRemainingItems();
            _nvdecDecoder?.Dispose();
            _gpuDecoder.Dispose();
            _submitSignal.Dispose();
        }
    }

    private void ParseWorkerLoop(int workerIndex)
    {
        var reader = _workQueue.Reader;
        var localHeader = new JpegParsedFrameHeader();
        using var mmcss = MmcssThreadRegistration.TryRegister(_decodeMmcssTask, _decodeMmcssPriority, message => Logger.Log(message));
        using var hotThread = HotThreads.Register("mjpeg.gpu_parse-" + workerIndex, mmcss is not null);
        var workerTraceArg = (ushort)(workerIndex + 1);
        var nvdecAttached = false;

        try
        {
            if (_nvdecDecoder != null)
            {
                _nvdecDecoder.AttachCurrentThread();
                nvdecAttached = true;
            }

            while (true)
            {
                if (!reader.TryRead(out var item))
                {
                    if (!reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                    {
                        break;
                    }

                    continue;
                }

                AtomicCounter.TryDecrement(ref _compressedQueueDepth);
                Interlocked.Add(ref _compressedQueueBytes, -item.JpegLength);
                Interlocked.Increment(ref _compressedFramesDequeued);

                if (_stopped)
                {
                    ArrayPool<byte>.Shared.Return(item.JpegBuffer);
                    Interlocked.Increment(ref _compressedDropsDisposed);
                    Interlocked.Increment(ref _totalFramesDropped);
                    MarkKnownMissing(item.SeqNo);
                    break;
                }

                var queueWaitTicks = Stopwatch.GetTimestamp() - item.EnqueueTick;
                PerfMetrics.MjpegQueueWait.RecordTicks(queueWaitTicks);
                FrameTrace.Record(FrameTraceEventKind.MjpegQueueWait, item.EnqueueTick, queueWaitTicks, item.ArrivalTick);

                if (ShouldShedStaleCompressedFrame(item.ArrivalTick))
                {
                    ArrayPool<byte>.Shared.Return(item.JpegBuffer);
                    Interlocked.Increment(ref _totalFramesDropped);
                    Interlocked.Increment(ref _loadShedDrops);
                    MarkKnownMissing(item.SeqNo);
                    continue;
                }

                var parseStart = Stopwatch.GetTimestamp();
                var rawBufferOwned = true;
                SparseWorkspace? workspace = null;

                try
                {
                    var jpegSpan = item.JpegBuffer.AsSpan(0, item.JpegLength);
                    if (!JpegFrameParser.TryParseHeader(jpegSpan, localHeader, out var parseError))
                    {
                        var failures = Interlocked.Increment(ref _decodeFailures);
                        Interlocked.Increment(ref _totalFramesDropped);
                        MarkKnownMissing(item.SeqNo);
                        if (failures <= 5 || failures % 60 == 0)
                        {
                            Logger.Log($"GPU_MJPEG_PARSE_FAIL seq={item.SeqNo} failures={failures} reason={parseError}");
                        }

                        continue;
                    }

                    // Adaptive path selection:
                    // 1) If DRI > 0 and restart intervals scan cleanly with enough parallelism (>= 32 intervals),
                    //    skip CPU Huffman decoding completely and run 100% pure GPU fused Huffman + IDCT!
                    if (localHeader.RestartInterval > 0 &&
                        JpegFrameParser.TryScanRestartIntervals(jpegSpan, localHeader) &&
                        localHeader.RestartIntervals.Count >= D3D11GpuMjpegDecoder.MinGpuRestartIntervals)
                    {
                        var restartHeader = new JpegParsedFrameHeader();
                        localHeader.CopyMetadataTo(restartHeader);
                        restartHeader.RestartIntervals.AddRange(localHeader.RestartIntervals);

                        var parseDone = Stopwatch.GetTimestamp();
                        var parseTicks = parseDone - parseStart;
                        RecordPerWorkerTiming(workerIndex, GetElapsedMs(parseStart, parseDone));

                        var prepared = new PreparedGpuFrame
                        {
                            SeqNo = item.SeqNo,
                            ArrivalTick = item.ArrivalTick,
                            ParseDoneTick = parseDone,
                            ParseTicks = parseTicks,
                            WorkerTraceArg = workerTraceArg,
                            UseGpuRestartPath = true,
                            RawJpegBuffer = item.JpegBuffer,
                            RawJpegLength = item.JpegLength,
                            RestartHeader = restartHeader,
                        };
                        rawBufferOwned = false; // Transferred to reorder map / GPU submitter.
                        EnqueuePreparedFrame(prepared);
                        continue;
                    }

                    // 2) No restart markers (e.g. Elgato 4K X DRI == 0): prefer NVIDIA NVDEC/CUVID GPU
                    //    decode + zero-copy VRAM interop when available on the active D3D11 adapter.
                    if (_nvdecDecoder != null &&
                        Volatile.Read(ref _nvdecDisabled) == 0 &&
                        _nvdecDecoder.SupportsFrame(localHeader.Width, localHeader.Height, localHeader.Subsampling))
                    {
                        if (_nvdecDecoder.TryDecodeOnWorker(workerIndex, jpegSpan, localHeader, out var nvdecFrame, out var nvdecErr) &&
                            nvdecFrame != null)
                        {
                            Volatile.Write(ref _nvdecConsecutiveFailures, 0);
                            var nvdecDone = Stopwatch.GetTimestamp();
                            var nvdecTicks = nvdecDone - parseStart;
                            RecordPerWorkerTiming(workerIndex, GetElapsedMs(parseStart, nvdecDone));

                            var preparedNvdec = new PreparedGpuFrame
                            {
                                SeqNo = item.SeqNo,
                                ArrivalTick = item.ArrivalTick,
                                ParseDoneTick = nvdecDone,
                                ParseTicks = nvdecTicks,
                                WorkerTraceArg = workerTraceArg,
                                UseGpuRestartPath = false,
                                NvdecFrame = nvdecFrame,
                                NvdecSubsampling = localHeader.Subsampling,
                            };
                            EnqueuePreparedFrame(preparedNvdec);
                            continue;
                        }

                        var consecutive = Interlocked.Increment(ref _nvdecConsecutiveFailures);
                        if (consecutive <= 3)
                        {
                            Logger.Log(
                                $"GPU_MJPEG_NVDEC_FRAME_FALLBACK worker={workerIndex} seq={item.SeqNo} " +
                                $"consecutive={consecutive} reason={nvdecErr ?? "unknown"}");
                        }

                        if (consecutive >= MaxConsecutiveNvdecFailures &&
                            Interlocked.Exchange(ref _nvdecDisabled, 1) == 0)
                        {
                            Logger.Log(
                                $"GPU_MJPEG_NVDEC_DISABLED reason={nvdecErr ?? "unknown"} " +
                                $"failures={consecutive} fallback=d3d11_sparse_idct");
                        }
                    }

                    // 3) Universal fallback (AMD/Intel or NVDEC unavailable): unpack compact 16-bit sparse tokens
                    //    on this worker thread, then release raw JPEG buffer immediately and run GPU AAN IDCT!
                    workspace = RentWorkspace(localHeader.TotalBlocks);
                    localHeader.CopyMetadataTo(workspace.Header);

                    int sparseCount;
                    while (true)
                    {
                        sparseCount = JpegFrameParser.DecodeHuffmanToSparseTokens(
                            jpegSpan,
                            workspace.Header,
                            workspace.BlockMeta,
                            workspace.BlockDc,
                            workspace.SparseTokens);
                        if (sparseCount >= 0)
                        {
                            break;
                        }

                        if (!workspace.TryGrowSparseBuffer())
                        {
                            break;
                        }
                    }

                    var unpackDone = Stopwatch.GetTimestamp();
                    var unpackTicks = unpackDone - parseStart;
                    RecordPerWorkerTiming(workerIndex, GetElapsedMs(parseStart, unpackDone));

                    if (sparseCount < 0)
                    {
                        Interlocked.Increment(ref _decodeFailures);
                        Interlocked.Increment(ref _totalFramesDropped);
                        MarkKnownMissing(item.SeqNo);
                        continue;
                    }

                    var preparedSparse = new PreparedGpuFrame
                    {
                        SeqNo = item.SeqNo,
                        ArrivalTick = item.ArrivalTick,
                        ParseDoneTick = unpackDone,
                        ParseTicks = unpackTicks,
                        WorkerTraceArg = workerTraceArg,
                        UseGpuRestartPath = false,
                        Workspace = workspace,
                        SparseTokenCount = sparseCount,
                    };
                    workspace = null; // Ownership transferred to reorder map.
                    EnqueuePreparedFrame(preparedSparse);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _decodeFailures);
                    Interlocked.Increment(ref _totalFramesDropped);
                    MarkKnownMissing(item.SeqNo);
                    Logger.Log($"GPU_MJPEG_PARSE_EXCEPTION worker={workerIndex} seq={item.SeqNo} type={ex.GetType().Name} msg='{ex.Message}'");
                }
                finally
                {
                    if (workspace != null)
                    {
                        ReturnWorkspace(workspace);
                    }

                    if (rawBufferOwned)
                    {
                        ArrayPool<byte>.Shared.Return(item.JpegBuffer);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"GPU_MJPEG_PARSE_WORKER_FATAL worker={workerIndex} type={ex.GetType().Name} msg='{ex.Message}'");
            SignalFatalError(ex);
        }
        finally
        {
            if (nvdecAttached)
            {
                _nvdecDecoder?.DetachCurrentThread();
            }
        }
    }

    private void GpuSubmitLoop()
    {
        using var mmcss = MmcssThreadRegistration.TryRegister(_decodeMmcssTask, _decodeMmcssPriority, message => Logger.Log(message));
        using var hotThread = HotThreads.Register("mjpeg.gpu_submit", mmcss is not null);
        var nvdecAttached = false;

        try
        {
            if (_nvdecDecoder != null)
            {
                _nvdecDecoder.AttachCurrentThread();
                nvdecAttached = true;
            }

            while (true)
            {
                if (TryDequeueNextInOrder(out var frame, out var waitMs))
                {
                    ProcessPreparedFrameOnGpu(frame);
                    continue;
                }

                if (_stopped)
                {
                    bool empty;
                    lock (_reorderLock)
                    {
                        empty = _reorderMap.Count == 0;
                    }

                    if (empty)
                    {
                        break;
                    }
                }

                _submitSignal.WaitOne(waitMs);
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"GPU_MJPEG_SUBMIT_FATAL type={ex.GetType().Name} msg='{ex.Message}'");
            SignalFatalError(ex);
        }
        finally
        {
            if (nvdecAttached)
            {
                _nvdecDecoder?.DetachCurrentThread();
            }
        }
    }

    private void ProcessPreparedFrameOnGpu(PreparedGpuFrame frame)
    {
        try
        {
            var submitStart = Stopwatch.GetTimestamp();
            var reorderMs = GetElapsedMs(frame.ParseDoneTick, submitStart);
            RecordReorderTiming(reorderMs);

            IntPtr gpuTexture;
            int width;
            int height;
            JpegSubsampling subsampling;
            string decodeMode;

            if (frame.NvdecFrame != null)
            {
                width = frame.NvdecFrame.Width;
                height = frame.NvdecFrame.Height;
                subsampling = frame.NvdecSubsampling;
                decodeMode = "gpu_nvdec_d3d11";
                gpuTexture = _nvdecDecoder!.CopyFrameToD3D11RingTexture(frame.NvdecFrame, _gpuDecoder);
            }
            else if (frame.UseGpuRestartPath)
            {
                var header = frame.RestartHeader!;
                width = header.Width;
                height = header.Height;
                subsampling = header.Subsampling;
                decodeMode = "gpu_full_restart";
                gpuTexture = _gpuDecoder.DecodeFromRestartIntervals(
                    frame.RawJpegBuffer.AsSpan(0, frame.RawJpegLength),
                    header);
            }
            else
            {
                var ws = frame.Workspace!;
                width = ws.Header.Width;
                height = ws.Header.Height;
                subsampling = ws.Header.Subsampling;
                decodeMode = "gpu_sparse_idct";
                gpuTexture = _gpuDecoder.DecodeFromSparseTokens(
                    ws.Header,
                    ws.BlockMeta,
                    ws.BlockDc,
                    ws.SparseTokens,
                    frame.SparseTokenCount);
            }

            var gpuDone = Stopwatch.GetTimestamp();
            var totalDecodeTicks = frame.ParseTicks + (gpuDone - submitStart);
            PerfMetrics.MjpegDecode.RecordTicks(totalDecodeTicks);
            FrameTrace.Record(FrameTraceEventKind.MjpegDecode, submitStart, totalDecodeTicks, frame.ArrivalTick, frame.WorkerTraceArg);

            if (Interlocked.Exchange(ref _firstDecodePathLogged, 1) == 0)
            {
                Logger.Log(
                    $"GPU_MJPEG_FIRST_FRAME mode={decodeMode} " +
                    $"size={width}x{height} subsampling={subsampling} workers={_parseWorkerCount} ring={_gpuDecoder.RingSize} " +
                    $"copy_to_vp={_gpuDecoder.RequiresCopyToVideoSurface.ToString().ToLowerInvariant()}");
            }

            Interlocked.Increment(ref _totalFramesDecoded);
            var pipelineDone = Stopwatch.GetTimestamp();
            var pipelineTicks = pipelineDone - frame.ArrivalTick;
            RecordPipelineTiming(GetElapsedMs(frame.ArrivalTick, pipelineDone));
            PerfMetrics.MjpegPipeline.RecordTicks(pipelineTicks);
            FrameTrace.Record(FrameTraceEventKind.MjpegPipeline, frame.ArrivalTick, pipelineTicks, frame.ArrivalTick);

            try
            {
                _emitCallback(gpuTexture, 0, width, height, frame.ArrivalTick, frame.SeqNo);
                Interlocked.Increment(ref _totalFramesEmitted);
            }
            catch (Exception emitEx)
            {
                Interlocked.Increment(ref _emitFailures);
                Interlocked.Increment(ref _totalFramesDropped);
                Logger.Log($"GPU_MJPEG_EMIT_FAIL seq={frame.SeqNo} type={emitEx.GetType().Name} msg='{emitEx.Message}'");
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _decodeFailures);
            Interlocked.Increment(ref _totalFramesDropped);
            if (frame.NvdecFrame != null &&
                Interlocked.Increment(ref _nvdecConsecutiveFailures) >= MaxConsecutiveNvdecFailures &&
                Interlocked.Exchange(ref _nvdecDisabled, 1) == 0)
            {
                Logger.Log($"GPU_MJPEG_NVDEC_DISABLED stage=interop type={ex.GetType().Name} msg='{ex.Message}' fallback=d3d11_sparse_idct");
            }

            Logger.Log($"GPU_MJPEG_DECODE_FAIL seq={frame.SeqNo} type={ex.GetType().Name} msg='{ex.Message}'");
        }
        finally
        {
            ReleasePreparedFrame(frame);
        }
    }

    private void EnqueuePreparedFrame(PreparedGpuFrame frame)
    {
        var droppedLate = false;
        PreparedGpuFrame? evicted = null;

        lock (_reorderLock)
        {
            if (_stopped || frame.SeqNo < _nextEmitSeq)
            {
                droppedLate = true;
            }
            else
            {
                if (_reorderMap.TryGetValue(frame.SeqNo, out var existing))
                {
                    evicted = existing;
                    Interlocked.Increment(ref _reorderCollisions);
                    Interlocked.Increment(ref _totalFramesDropped);
                }

                _reorderMap[frame.SeqNo] = frame;
                if (_reorderMap.Count > _peakReorderDepth)
                {
                    _peakReorderDepth = _reorderMap.Count;
                }
            }
        }

        if (evicted != null)
        {
            ReleasePreparedFrame(evicted);
        }

        if (droppedLate)
        {
            ReleasePreparedFrame(frame);
            Interlocked.Increment(ref _totalFramesDropped);
            return;
        }

        _submitSignal.Set();
    }

    private void MarkKnownMissing(long seqNo)
    {
        lock (_reorderLock)
        {
            if (seqNo >= _nextEmitSeq)
            {
                _knownMissing.Add(seqNo);
            }
        }

        _submitSignal.Set();
    }

    private bool TryDequeueNextInOrder(out PreparedGpuFrame frame, out int waitMs)
    {
        frame = null!;
        waitMs = 10;

        lock (_reorderLock)
        {
            while (true)
            {
                if (_reorderMap.Remove(_nextEmitSeq, out var ready))
                {
                    _knownMissing.Remove(_nextEmitSeq);
                    _nextEmitSeq++;
                    _waitingSeq = -1;
                    frame = ready;
                    return true;
                }

                if (_knownMissing.Remove(_nextEmitSeq))
                {
                    _nextEmitSeq++;
                    _waitingSeq = -1;
                    Interlocked.Increment(ref _reorderSkips);
                    continue;
                }

                if (_reorderMap.Count == 0)
                {
                    _waitingSeq = -1;
                    waitMs = 15;
                    return false;
                }

                var now = Stopwatch.GetTimestamp();
                if (_waitingSeq != _nextEmitSeq)
                {
                    _waitingSeq = _nextEmitSeq;
                    _waitingSinceTick = now;
                }

                var waitedTicks = now - _waitingSinceTick;
                if (_stopped || waitedTicks >= _reorderGapDeadlineTicks || _reorderMap.Count > _parseWorkerCount * 4)
                {
                    var minReadySeq = _reorderMap.Keys.Min();
                    var skipped = minReadySeq - _nextEmitSeq;
                    if (skipped > 0)
                    {
                        Interlocked.Add(ref _reorderSkips, skipped);
                        if (_reorderMap.Count > _parseWorkerCount * 4)
                        {
                            Interlocked.Add(ref _reorderForceDrops, skipped);
                        }
                    }

                    _knownMissing.RemoveWhere(seq => seq < minReadySeq);
                    _nextEmitSeq = minReadySeq;
                    _waitingSeq = -1;
                    continue;
                }

                var remainingTicks = _reorderGapDeadlineTicks - waitedTicks;
                waitMs = Math.Clamp((int)(remainingTicks * 1000.0 / Stopwatch.Frequency), 1, 10);
                return false;
            }
        }
    }

    private bool ShouldShedStaleCompressedFrame(long arrivalTick)
    {
        if (!_loadSheddingEnabled || _shedAgeTicks <= 0)
        {
            return false;
        }

        if (Volatile.Read(ref _compressedQueueDepth) <= _parseWorkerCount)
        {
            return false;
        }

        if (Stopwatch.GetTimestamp() - arrivalTick <= _shedAgeTicks)
        {
            return false;
        }

        var strict = _strictFrameConsumerActive;
        return strict != null && !strict();
    }

    private SparseWorkspace RentWorkspace(int requiredBlocks)
    {
        if (_workspacePool.TryTake(out var ws))
        {
            Interlocked.Decrement(ref _pooledWorkspaceCount);
            ws.EnsureBlockCapacity(requiredBlocks);
            return ws;
        }

        return new SparseWorkspace(Math.Max(requiredBlocks, 259200), InitialSparseTokenCapacity);
    }

    private void ReturnWorkspace(SparseWorkspace ws)
    {
        if (_stopped || Volatile.Read(ref _pooledWorkspaceCount) >= MaxPooledWorkspaces)
        {
            return;
        }

        if (Interlocked.Increment(ref _pooledWorkspaceCount) <= MaxPooledWorkspaces)
        {
            _workspacePool.Add(ws);
        }
        else
        {
            Interlocked.Decrement(ref _pooledWorkspaceCount);
        }
    }

    private void ReleasePreparedFrame(PreparedGpuFrame frame)
    {
        if (frame.RawJpegBuffer != null)
        {
            ArrayPool<byte>.Shared.Return(frame.RawJpegBuffer);
            frame.RawJpegBuffer = null;
        }

        if (frame.Workspace != null)
        {
            ReturnWorkspace(frame.Workspace);
            frame.Workspace = null;
        }

        if (frame.NvdecFrame != null)
        {
            _nvdecDecoder?.ReturnFrame(frame.NvdecFrame);
            frame.NvdecFrame = null;
        }
    }

    private void DrainRemainingItems()
    {
        while (_workQueue.Reader.TryRead(out var item))
        {
            ArrayPool<byte>.Shared.Return(item.JpegBuffer);
            Interlocked.Add(ref _compressedQueueBytes, -item.JpegLength);
            AtomicCounter.TryDecrement(ref _compressedQueueDepth);
            Interlocked.Increment(ref _compressedDropsDisposed);
            Interlocked.Increment(ref _totalFramesDropped);
        }

        List<PreparedGpuFrame>? leftover = null;
        lock (_reorderLock)
        {
            if (_reorderMap.Count > 0)
            {
                leftover = new List<PreparedGpuFrame>(_reorderMap.Values);
                _reorderMap.Clear();
            }

            _knownMissing.Clear();
        }

        if (leftover != null)
        {
            foreach (var frame in leftover)
            {
                ReleasePreparedFrame(frame);
            }
        }
    }

    private void RecordPerWorkerTiming(int workerIndex, double ms)
    {
        lock (_perWorkerTimingLocks[workerIndex])
        {
            var buf = _perWorkerDecodeMs[workerIndex];
            var idx = _perWorkerDecodeIndex[workerIndex];
            buf[idx] = ms;
            _perWorkerDecodeIndex[workerIndex] = (idx + 1) % buf.Length;
            if (_perWorkerDecodeCount[workerIndex] < buf.Length)
            {
                _perWorkerDecodeCount[workerIndex]++;
            }
        }
    }

    private void RecordReorderTiming(double ms)
    {
        lock (_timingLock)
        {
            _reorderLatencyMs[_reorderLatencyIndex] = ms;
            _reorderLatencyIndex = (_reorderLatencyIndex + 1) % _reorderLatencyMs.Length;
            if (_reorderLatencyCount < _reorderLatencyMs.Length)
            {
                _reorderLatencyCount++;
            }
        }
    }

    private void RecordPipelineTiming(double ms)
    {
        lock (_timingLock)
        {
            _pipelineLatencyMs[_pipelineLatencyIndex] = ms;
            _pipelineLatencyIndex = (_pipelineLatencyIndex + 1) % _pipelineLatencyMs.Length;
            if (_pipelineLatencyCount < _pipelineLatencyMs.Length)
            {
                _pipelineLatencyCount++;
            }
        }
    }

    private void SignalFatalError(Exception ex)
    {
        if (Interlocked.Exchange(ref _fatalErrorSignaled, 1) != 0)
        {
            return;
        }

        try
        {
            _fatalErrorCallback?.Invoke(ex);
        }
        catch (Exception callbackEx)
        {
            Logger.Log($"GPU_MJPEG_FATAL_CALLBACK_FAIL type={callbackEx.GetType().Name} msg='{callbackEx.Message}'");
        }
    }

    private static double GetElapsedMs(long startTick, long endTick)
        => Math.Max(0.0, (endTick - startTick) * 1000.0 / Stopwatch.Frequency);

    private static int GetRemainingMs(long deadlineTick)
    {
        var remaining = deadlineTick - Stopwatch.GetTimestamp();
        if (remaining <= 0)
        {
            return 1;
        }

        return Math.Max(1, (int)(remaining * 1000.0 / Stopwatch.Frequency));
    }

    private static void ComputeSummary(double[] samples, out double avg, out double p95, out double max)
    {
        if (samples.Length == 0)
        {
            avg = 0;
            p95 = 0;
            max = 0;
            return;
        }

        Array.Sort(samples);
        var sum = 0.0;
        for (var i = 0; i < samples.Length; i++)
        {
            sum += samples[i];
        }

        avg = sum / samples.Length;
        var p95Idx = Math.Clamp((int)Math.Ceiling(samples.Length * 0.95) - 1, 0, samples.Length - 1);
        p95 = samples[p95Idx];
        max = samples[^1];
    }
}
