using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen;
using Sussudio.Models;
using Sussudio.Services.Recording;
using Sussudio.Services.Runtime;

namespace Sussudio.Services.Flashback;

/// <summary>
/// Exports Flashback time ranges by remuxing finalized segment artifacts to .mp4.
/// No re-encoding - just packet copy with PTS adjustment.
/// </summary>
internal sealed unsafe class FlashbackExporter : IDisposable
{
    // Export reads finalized segment artifacts only. Live capture continues via
    // FlashbackEncoderSink while this class remuxes packets into the target MP4.
    private const int MaxSupportedInputStreams = 64;
    private const int ProgressHeartbeatIntervalMs = 1_000;
    private const int ExportLockWaitTimeoutSeconds = 30;

    private readonly SemaphoreSlim _exportLock = new(1, 1);
    private readonly object _lifetimeSync = new();
    private CancellationTokenSource? _disposeCts = new();
    private AVFormatContext* _activeInputContext;
    private AVFormatContext* _activeOutputContext;
    private bool _disposed;

    public void Dispose()
    {
        CancellationTokenSource? disposeCts;
        lock (_lifetimeSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            disposeCts = _disposeCts;
        }

        Logger.Log("FLASHBACK_EXPORT_DISPOSE");

        // Signal any running export to cancel. ExportCore/ExportSegmentsCore will exit
        // via OperationCanceledException, clean up native state, and release _exportLock.
        try { disposeCts?.Cancel(); }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_EXPORT_DISPOSE_CANCEL_WARN type={ex.GetType().Name} msg='{ex.Message}'");
        }

        // Wait for the export task to release the lock. The CTS is cancelled so
        // the task should exit promptly. Timeout prevents app hang if FFmpeg is stuck.
        var lockAcquired = _exportLock.Wait(TimeSpan.FromSeconds(10));
        if (!lockAcquired)
        {
            Logger.Log("FLASHBACK_EXPORT_DISPOSE: timed out waiting for export lock (10s)");
            Logger.Log("FLASHBACK_EXPORT_DISPOSE_TIMEOUT cleanup_invoked=false");
            Logger.Log("FLASHBACK_EXPORT_DISPOSE_TIMEOUT_OK");
            DisposeLinkedCtsBestEffort(disposeCts, "dispose_timeout");
            ClearDisposeCtsReference(disposeCts);
            GC.SuppressFinalize(this);
            return;
        }

        try
        {
            CleanupNativeState();
        }
        finally
        {
            if (lockAcquired)
            {
                ReleaseExportLockBestEffort("dispose");
            }
        }

        DisposeExportLockBestEffort();
        DisposeLinkedCtsBestEffort(disposeCts, "dispose");
        ClearDisposeCtsReference(disposeCts);
        GC.SuppressFinalize(this);
    }

    private CancellationTokenSource CreateExportCancellationSource(CancellationToken ct)
    {
        lock (_lifetimeSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var disposeCts = _disposeCts ?? throw new ObjectDisposedException(nameof(FlashbackExporter));
            return CancellationTokenSource.CreateLinkedTokenSource(ct, disposeCts.Token);
        }
    }

    private static void DisposeLinkedCtsBestEffort(CancellationTokenSource? cts, string operation)
    {
        if (cts == null) return;

        try
        {
            cts.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_EXPORT_LINKED_CTS_DISPOSE_WARN op={operation} type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private void ClearDisposeCtsReference(CancellationTokenSource? disposeCts)
    {
        lock (_lifetimeSync)
        {
            if (ReferenceEquals(_disposeCts, disposeCts))
            {
                _disposeCts = null;
            }
        }
    }

    private static FinalizeResult CreateCancelledExportResult(string outputPath)
    {
        const string message = "Flashback export canceled.";
        Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
        return FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.Cancelled);
    }

    private static FinalizeResult CreateDisposedExportResult(string outputPath)
    {
        const string message = "Flashback exporter is disposed.";
        Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
        return FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.Disposed);
    }

    private static void ThrowIfError(int errorCode, string operation, string failureCode)
    {
        if (errorCode >= 0)
        {
            return;
        }

        var message = GetErrorString(errorCode);
        Logger.Log($"FLASHBACK_EXPORT_LIBAV_ERROR operation={operation} code={errorCode} msg='{message}'");
        throw new FlashbackExportException($"FLASHBACK_EXPORT_LIBAV_ERROR operation={operation} code={errorCode} msg='{message}'", failureCode);
    }

    private static string GetErrorString(int errorCode)
    {
        var buffer = stackalloc byte[ffmpeg.AV_ERROR_MAX_STRING_SIZE];
        ffmpeg.av_strerror(errorCode, buffer, (ulong)ffmpeg.AV_ERROR_MAX_STRING_SIZE);
        return Marshal.PtrToStringAnsi((IntPtr)buffer) ?? $"unknown error {errorCode}";
    }

    private bool TryWaitForExportLock(string outputPath, CancellationToken ct, [NotNullWhen(false)] out FinalizeResult? cancellationResult)
    {
        try
        {
            if (!_exportLock.Wait(TimeSpan.FromSeconds(ExportLockWaitTimeoutSeconds), ct))
            {
                var message = $"Flashback export lock timed out after {ExportLockWaitTimeoutSeconds}s.";
                Logger.Log($"FLASHBACK_EXPORT_LOCK_WAIT_TIMEOUT timeout_s={ExportLockWaitTimeoutSeconds}");
                cancellationResult = FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.Timeout);
                return false;
            }

            cancellationResult = null;
            return true;
        }
        catch (OperationCanceledException)
        {
            const string message = "Flashback export canceled.";
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
            cancellationResult = FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.Cancelled);
            return false;
        }
        catch (ObjectDisposedException)
        {
            cancellationResult = CreateDisposedExportResult(outputPath);
            return false;
        }
    }

    private void ReleaseExportLockBestEffort(string operation)
    {
        try
        {
            _exportLock.Release();
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_EXPORT_LOCK_RELEASE_WARN op={operation} type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private void DisposeExportLockBestEffort()
    {
        try
        {
            _exportLock.Dispose();
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_EXPORT_LOCK_DISPOSE_WARN type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private void CloseActiveInput()
    {
        if (_activeInputContext == null)
        {
            return;
        }

        var inputContext = _activeInputContext;
        ffmpeg.avformat_close_input(&inputContext);
        _activeInputContext = null;
    }

    private int CloseOutputIo()
    {
        if (_activeOutputContext == null || _activeOutputContext->pb == null)
        {
            return 0;
        }

        var closeResult = ffmpeg.avio_closep(&_activeOutputContext->pb);
        if (closeResult < 0)
        {
            Logger.Log(
                $"FLASHBACK_EXPORT_WARN reason='avio_closep_failed' code={closeResult} msg='{GetErrorString(closeResult)}'");
        }

        return closeResult;
    }

    private void CleanupNativeState()
    {
        try
        {
            CloseActiveInput();
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_EXPORT_CLEANUP_WARN op=close_input type={ex.GetType().Name} msg='{ex.Message}'");
            _activeInputContext = null;
        }

        try
        {
            CloseOutputIo();
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_EXPORT_CLEANUP_WARN op=close_output_io type={ex.GetType().Name} msg='{ex.Message}'");
        }

        if (_activeOutputContext != null)
        {
            try
            {
                ffmpeg.avformat_free_context(_activeOutputContext);
            }
            catch (Exception ex)
            {
                Logger.Log($"FLASHBACK_EXPORT_CLEANUP_WARN op=free_output_context type={ex.GetType().Name} msg='{ex.Message}'");
            }
            finally
            {
                _activeOutputContext = null;
            }
        }
    }

    // --- FFmpeg stream and input/output context setup ---
    /// <summary>
    /// Copies stream templates from input to output, skipping streams with invalid codec parameters
    /// (e.g., audio with 0 channels). Returns a mapping array: streamMap[inputIndex] = outputIndex, or -1 if skipped.
    /// </summary>
    private static int[] CopyTemplateStreams(AVFormatContext* inputContext, AVFormatContext* outputContext, int inputStreamCount)
    {
        var streamMap = new int[inputStreamCount];

        for (var streamIndex = 0; streamIndex < inputStreamCount; streamIndex++)
        {
            var inStream = inputContext->streams[streamIndex];
            var codecType = inStream->codecpar->codec_type;

            // Skip streams with incomplete codec params.
            if (!TemplateStreamContributesToTemplateScore(
                    codecType,
                    inStream->codecpar->width,
                    inStream->codecpar->height,
                    inStream->codecpar->sample_rate,
                    inStream->codecpar->ch_layout.nb_channels))
            {
                if (codecType == AVMediaType.AVMEDIA_TYPE_AUDIO)
                {
                    Logger.Log($"FLASHBACK_EXPORT_STREAM_SKIP input_index={streamIndex} reason='invalid_audio_params' channels={inStream->codecpar->ch_layout.nb_channels} sample_rate={inStream->codecpar->sample_rate}");
                }
                else
                {
                    Logger.Log($"FLASHBACK_EXPORT_STREAM_SKIP input_index={streamIndex} reason='invalid_video_params' width={inStream->codecpar->width} height={inStream->codecpar->height}");
                }
                streamMap[streamIndex] = -1;
                continue;
            }

            var outStream = ffmpeg.avformat_new_stream(outputContext, null);
            if (outStream == null)
            {
                throw new FlashbackExportException("FLASHBACK_EXPORT_ERROR operation=avformat_new_stream msg='Stream allocation returned null.'", FlashbackExportFailureCodes.OutputWriteFailed);
            }

            ThrowIfError(ffmpeg.avcodec_parameters_copy(outStream->codecpar, inStream->codecpar), "avcodec_parameters_copy", FlashbackExportFailureCodes.OutputWriteFailed);
            outStream->codecpar->codec_tag = 0;
            outStream->time_base = inStream->time_base;
            outStream->avg_frame_rate = inStream->avg_frame_rate;
            outStream->sample_aspect_ratio = inStream->sample_aspect_ratio;

            streamMap[streamIndex] = outStream->index;
        }

        return streamMap;
    }

    private static int CountUsableTemplateStreams(AVFormatContext* inputContext, int inputStreamCount)
    {
        var usableStreamCount = 0;

        for (var streamIndex = 0; streamIndex < inputStreamCount; streamIndex++)
        {
            var inStream = inputContext->streams[streamIndex];
            var codecType = inStream->codecpar->codec_type;

            if (!TemplateStreamContributesToTemplateScore(
                    codecType,
                    inStream->codecpar->width,
                    inStream->codecpar->height,
                    inStream->codecpar->sample_rate,
                    inStream->codecpar->ch_layout.nb_channels))
            {
                continue;
            }

            usableStreamCount++;
        }

        return usableStreamCount;
    }

    private static bool TemplateStreamContributesToTemplateScore(
        AVMediaType codecType,
        int width,
        int height,
        int sampleRate,
        int channelCount)
    {
        return codecType switch
        {
            AVMediaType.AVMEDIA_TYPE_AUDIO => channelCount > 0 && sampleRate > 0,
            AVMediaType.AVMEDIA_TYPE_VIDEO => width > 0 && height > 0,
            _ => true
        };
    }

    private static string? FindSegmentStreamLayoutMismatch(
        AVFormatContext* inputContext,
        AVFormatContext* outputContext,
        int[] streamMap,
        int inputStreamCount)
    {
        if (inputContext == null || outputContext == null)
        {
            return "missing_context";
        }

        var comparableStreamCount = Math.Min(inputStreamCount, streamMap.Length);
        for (var streamIndex = 0; streamIndex < comparableStreamCount; streamIndex++)
        {
            var outputIndex = streamMap[streamIndex];
            if (outputIndex < 0)
            {
                continue;
            }

            if (outputIndex >= outputContext->nb_streams)
            {
                return $"stream={streamIndex} output_index_out_of_range output={outputIndex} output_count={outputContext->nb_streams}";
            }

            var inputStream = inputContext->streams[streamIndex];
            var outputStream = outputContext->streams[outputIndex];
            if (inputStream == null || outputStream == null || inputStream->codecpar == null || outputStream->codecpar == null)
            {
                return $"stream={streamIndex} missing_codec_params";
            }

            var inputCodec = inputStream->codecpar;
            var templateCodec = outputStream->codecpar;
            if (inputCodec->codec_type != templateCodec->codec_type)
            {
                return $"stream={streamIndex} codec_type expected={templateCodec->codec_type} actual={inputCodec->codec_type}";
            }

            if (inputCodec->codec_id != templateCodec->codec_id)
            {
                return $"stream={streamIndex} codec_id expected={templateCodec->codec_id} actual={inputCodec->codec_id}";
            }

            if (inputCodec->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
            {
                if (!VideoDimensionsMatchOrCanUseTemplate(inputCodec, templateCodec))
                {
                    return $"stream={streamIndex} video_size expected={templateCodec->width}x{templateCodec->height} actual={inputCodec->width}x{inputCodec->height}";
                }
            }
            else if (inputCodec->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
            {
                if (!AudioParamsMatchOrCanUseTemplate(inputCodec, templateCodec))
                {
                    return $"stream={streamIndex} audio_params expected={templateCodec->sample_rate}Hz/{templateCodec->ch_layout.nb_channels}ch/{templateCodec->format} actual={inputCodec->sample_rate}Hz/{inputCodec->ch_layout.nb_channels}ch/{inputCodec->format}";
                }
            }
        }

        return null;
    }

    private static bool VideoDimensionsMatchOrCanUseTemplate(AVCodecParameters* inputCodec, AVCodecParameters* templateCodec)
    {
        if (inputCodec->width == templateCodec->width && inputCodec->height == templateCodec->height)
        {
            return true;
        }

        var inputHasCompleteDimensions = inputCodec->width > 0 && inputCodec->height > 0;
        var templateHasCompleteDimensions = templateCodec->width > 0 && templateCodec->height > 0;
        return !inputHasCompleteDimensions && templateHasCompleteDimensions;
    }

    private static bool AudioParamsMatchOrCanUseTemplate(AVCodecParameters* inputCodec, AVCodecParameters* templateCodec)
    {
        return AudioParamsMatchOrCanUseTemplate(
            inputCodec->sample_rate,
            inputCodec->ch_layout.nb_channels,
            inputCodec->format,
            templateCodec->sample_rate,
            templateCodec->ch_layout.nb_channels,
            templateCodec->format);
    }

    private static bool AudioParamsMatchOrCanUseTemplate(
        int inputSampleRate,
        int inputChannelCount,
        int inputSampleFormat,
        int templateSampleRate,
        int templateChannelCount,
        int templateSampleFormat)
    {
        var inputAudioParamsIncomplete = inputSampleRate <= 0 || inputChannelCount <= 0;
        var templateHasCompleteAudioParams = templateSampleRate > 0 && templateChannelCount > 0;
        if (inputAudioParamsIncomplete)
        {
            return templateHasCompleteAudioParams;
        }

        if (inputSampleRate != templateSampleRate)
        {
            return false;
        }

        if (inputChannelCount != templateChannelCount)
        {
            return false;
        }

        return inputSampleFormat == templateSampleFormat;
    }

    private static int FindVideoStreamIndex(AVFormatContext* inputContext)
    {
        return ffmpeg.av_find_best_stream(inputContext, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
    }

    private static bool TryGetInputStreamCount(
        AVFormatContext* inputContext,
        string operation,
        out int streamCount,
        out string failureMessage)
    {
        streamCount = 0;
        if (inputContext == null)
        {
            failureMessage = $"Flashback export failed: input context was not available during {operation}.";
            return false;
        }

        var nativeStreamCount = inputContext->nb_streams;
        if (nativeStreamCount == 0)
        {
            failureMessage = $"Flashback export failed: input had no streams during {operation}.";
            return false;
        }

        if (nativeStreamCount > MaxSupportedInputStreams)
        {
            failureMessage = $"Flashback export failed: input stream count {nativeStreamCount} exceeds supported maximum {MaxSupportedInputStreams} during {operation}.";
            return false;
        }

        streamCount = (int)nativeStreamCount;
        failureMessage = string.Empty;
        return true;
    }

    private static void LogInputStreams(AVFormatContext* inputContext, int inputStreamCount)
    {
        for (var si = 0; si < inputStreamCount; si++)
        {
            var inStr = inputContext->streams[si];
            var codecId = inStr->codecpar->codec_id;
            var codecType = inStr->codecpar->codec_type;
            Logger.Log($"FLASHBACK_EXPORT_INPUT_STREAM idx={si} type={codecType} codec_id={codecId} " +
                $"w={inStr->codecpar->width} h={inStr->codecpar->height} " +
                $"extradata_size={inStr->codecpar->extradata_size} " +
                $"sample_rate={inStr->codecpar->sample_rate} channels={inStr->codecpar->ch_layout.nb_channels}");
        }
    }

    private static void LogTimestampBaseDrift(long[] timestampBasesUs, bool[] hasTimestampBase)
    {
        // All values are already in microseconds - find min/max to detect drift.
        long? minUs = null;
        long? maxUs = null;

        for (var i = 0; i < timestampBasesUs.Length; i++)
        {
            if (!hasTimestampBase[i])
            {
                continue;
            }

            var baseUs = timestampBasesUs[i];
            if (minUs == null || baseUs < minUs.Value) minUs = baseUs;
            if (maxUs == null || baseUs > maxUs.Value) maxUs = baseUs;
        }

        if (minUs == null || maxUs == null || minUs.Value == maxUs.Value)
        {
            return;
        }

        var driftUs = maxUs.Value - minUs.Value;
        if (driftUs > 100_000) // 100ms threshold
        {
            Logger.Log($"FLASHBACK_EXPORT_WARN reason='stream_base_drift' drift_us={driftUs}");
        }
    }

    private void OpenInput(string inputPath)
    {
        CloseActiveInput();

        AVFormatContext* inputContext = null;
        try
        {
            ThrowIfError(ffmpeg.avformat_open_input(&inputContext, inputPath, null, null), "avformat_open_input", FlashbackExportFailureCodes.InputReadFailed);

            // Increase probe size for TS segments that may start mid-stream.
            // H.264 TS segments from RotateOutput may not have SPS/PPS at the very start
            // (NVENC pipeline latency can push the first IDR several frames in).
            // Default probesize (5MB) may not be enough for 4K@120fps H.264 - increase
            // to 20MB so avformat_find_stream_info can find the first IDR and extract
            // video dimensions and extradata.
            inputContext->probesize = 20 * 1024 * 1024;
            inputContext->max_analyze_duration = 5 * ffmpeg.AV_TIME_BASE; // 5 seconds
        }
        catch
        {
            /* Cleanup must not throw - close partially-opened input before re-throwing */
            if (inputContext != null)
            {
                ffmpeg.avformat_close_input(&inputContext);
            }

            throw;
        }

        _activeInputContext = inputContext;
    }

    private void CreateOutputContext(string tmpPath, bool fastStart)
    {
        if (_activeOutputContext != null)
        {
            return;
        }

        AVFormatContext* outputContext = null;
        ThrowIfError(ffmpeg.avformat_alloc_output_context2(&outputContext, null, "mp4", tmpPath), "avformat_alloc_output_context2", FlashbackExportFailureCodes.OutputWriteFailed);
        if (outputContext == null)
        {
            throw new FlashbackExportException("FLASHBACK_EXPORT_ERROR operation=avformat_alloc_output_context2 msg='Output context allocation returned null.'", FlashbackExportFailureCodes.OutputWriteFailed);
        }

        _activeOutputContext = outputContext;
        // Negative timestamps carry decoder preroll. MP4 edit lists hide it
        // before the requested clip start without removing reference frames.
        outputContext->avoid_negative_ts = ffmpeg.AVFMT_AVOID_NEG_TS_DISABLED;

        if (fastStart)
        {
            Logger.Log($"FLASHBACK_EXPORT_MUX mode='faststart' path='{tmpPath}'");
        }
    }

    private static void OpenOutputIoAndWriteHeader(AVFormatContext* outputContext, string tmpPath, bool fastStart)
    {
        ThrowIfError(ffmpeg.avio_open2(&outputContext->pb, tmpPath, ffmpeg.AVIO_FLAG_WRITE, null, null), "avio_open2", FlashbackExportFailureCodes.OutputWriteFailed);

        AVDictionary* muxerOptions = null;
        try
        {
            ThrowIfError(ffmpeg.av_dict_set(&muxerOptions, "use_editlist", "1", 0), "av_dict_set(use_editlist)", FlashbackExportFailureCodes.OutputWriteFailed);
            if (fastStart)
            {
                ThrowIfError(ffmpeg.av_dict_set(&muxerOptions, "movflags", "+faststart", 0), "av_dict_set(movflags)", FlashbackExportFailureCodes.OutputWriteFailed);
            }

            ThrowIfError(ffmpeg.avformat_write_header(outputContext, &muxerOptions), "avformat_write_header", FlashbackExportFailureCodes.OutputWriteFailed);
        }
        finally
        {
            ffmpeg.av_dict_free(&muxerOptions);
        }
    }

    private const int ExportWriterYieldPacketInterval = 256;
    private const int ExportWriterThrottlePacketInterval = 4096;
    private const int ExportWriterThrottleSleepMs = 1;
    private const int ExportWriterAdaptiveThrottlePacketInterval = 4;
    private const int ExportWriterMaxAdaptiveThrottleSleepMs = 25;
    private static readonly AVRational SingleFilePacketUsTimeBase = new() { num = 1, den = 1_000_000 };
    private const int SingleFileMaxBufferedPackets = 600;

    [ThreadStatic]
    private static Func<int>? s_adaptiveThrottleDelayMsProvider;

    /// <summary>
    /// Exports a flashback range to .mp4 based on the request parameters.
    /// Uses multi-segment export when <see cref="FlashbackExportRequest.Segments"/> is set,
    /// otherwise falls back to single-file export from <see cref="FlashbackExportRequest.InputPath"/>.
    /// </summary>
    public Task<FinalizeResult> ExportAsync(
        FlashbackExportRequest request,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        if (request == null)
        {
            return Task.FromResult(FlashbackExportFailureCodes.Create(
                string.Empty,
                "Flashback export failed: request is required.",
                FlashbackExportFailureCodes.InvalidRequest));
        }

        lock (_lifetimeSync)
        {
            if (_disposed)
            {
                return Task.FromResult(CreateDisposedExportResult(request.OutputPath));
            }
        }

        if (request.Segments is { Count: > 0 })
        {
            return ExportSegmentsWithThrottleAsync(request.Segments, request.InPoint, request.OutPoint,
                request.OutputPath, request.FastStart, progress, request.AdaptiveThrottleDelayMsProvider, ct);
        }

        return ExportSingleAsync(request.InputPath!, request.InPoint, request.OutPoint,
            request.OutputPath, request.FastStart, progress, request.AdaptiveThrottleDelayMsProvider, ct);
    }

    /// <summary>
    /// Exports a time range from a single Flashback input file to an .mp4 file.
    /// Seeks to the nearest keyframe before <paramref name="inPoint"/> and copies packets
    /// until <paramref name="outPoint"/> is reached.
    /// </summary>
    private Task<FinalizeResult> ExportSingleAsync(
        string inputPath,
        TimeSpan inPoint,
        TimeSpan outPoint,
        string outputPath,
        bool fastStart,
        IProgress<ExportProgress>? progress,
        Func<int>? adaptiveThrottleDelayMsProvider,
        CancellationToken ct)
    {
        CancellationTokenSource linkedCts;
        try
        {
            linkedCts = CreateExportCancellationSource(ct);
        }
        catch (ObjectDisposedException)
        {
            return Task.FromResult(CreateDisposedExportResult(outputPath));
        }

        return Task.Run(() =>
        {
            return RunWithBackgroundPriority(
                () => RunWithAdaptiveThrottle(
                    adaptiveThrottleDelayMsProvider,
                    () => ExportCore(inputPath, inPoint, outPoint, outputPath, fastStart, progress, linkedCts.Token)),
                () => DisposeLinkedCtsBestEffort(linkedCts, "single_export"));
        });
    }

    private FinalizeResult ExportCore(
        string inputPath,
        TimeSpan inPoint,
        TimeSpan outPoint,
        string outputPath,
        bool fastStart,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return CreateCancelledExportResult(outputPath);
        }

        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            var message = $"Flashback export failed: input file not found '{inputPath}'.";
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
            return FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.InputUnavailable);
        }

        if (!TryValidateExportRange(inPoint, outPoint, out var rangeFailure))
        {
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{rangeFailure}'");
            return FlashbackExportFailureCodes.Create(outputPath, rangeFailure, FlashbackExportFailureCodes.InvalidRange);
        }

        if (!TryValidateOutputPath(outputPath, out var normalizedOutputPath, out var outputPathFailure))
        {
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{outputPathFailure}'");
            return FlashbackExportFailureCodes.Create(outputPath, outputPathFailure, FlashbackExportFailureCodes.InvalidOutputPath);
        }
        outputPath = normalizedOutputPath;

        if (IsSamePath(inputPath, outputPath))
        {
            var message = $"Flashback export failed: output path must not overwrite source segment '{outputPath}'.";
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
            return FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.InvalidOutputPath);
        }

        if (!TryValidateDestinationDoesNotExist(outputPath, out var destinationFailure))
        {
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{destinationFailure}'");
            return FlashbackExportFailureCodes.Create(outputPath, destinationFailure, FlashbackExportFailureCodes.InvalidOutputPath);
        }

        if (!TryWaitForExportLock(outputPath, ct, out var cancellationResult))
        {
            return cancellationResult;
        }

        try
        {
            FlashbackExportOutputTransaction? outputTransaction = null;

            try
            {
                if (!FlashbackExportOutputTransaction.TryReserve(outputPath, out outputTransaction, out var tempOutputFailure, out var tempOutputFailureCode))
                {
                    Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{tempOutputFailure}'");
                    return FlashbackExportFailureCodes.Create(outputPath, tempOutputFailure, tempOutputFailureCode);
                }

                if (IsSamePath(inputPath, outputTransaction.TemporaryPath))
                {
                    var message = $"Flashback export failed: temporary output path must not overwrite source segment '{outputTransaction.TemporaryPath}'.";
                    Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
                    return FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.InvalidOutputPath);
                }

                FfmpegRuntimeInit.EnsureInitialized(requireNativeRuntime: true);

                Logger.Log($"FLASHBACK_EXPORT_START input='{inputPath}' in_ms={(long)inPoint.TotalMilliseconds} out_ms={(long)(outPoint == TimeSpan.MaxValue ? -1 : outPoint.TotalMilliseconds)} output='{outputPath}'");
                ReportProgress(progress, new ExportProgress(0, 1, 0), "single_start");

                OpenInput(inputPath);
                ThrowIfError(ffmpeg.avformat_find_stream_info(_activeInputContext, null), "avformat_find_stream_info", FlashbackExportFailureCodes.InputReadFailed);
                if (!TryGetInputStreamCount(_activeInputContext, "single_export", out var streamCount, out var streamCountFailure))
                {
                    Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{streamCountFailure}'");
                    return FlashbackExportFailureCodes.Create(outputPath, streamCountFailure, FlashbackExportFailureCodes.InvalidInputStream);
                }

                if (inPoint > TimeSpan.Zero)
                {
                    var seekTimestamp = ToAvTimeBaseTimestamp(inPoint);
                    var seekResult = ffmpeg.av_seek_frame(_activeInputContext, -1, seekTimestamp, ffmpeg.AVSEEK_FLAG_BACKWARD);
                    if (seekResult < 0)
                    {
                        Logger.Log($"FLASHBACK_EXPORT_SEEK_WARN code={seekResult} target_ms={(long)inPoint.TotalMilliseconds}");
                    }
                }

                CreateOutputContext(outputTransaction.TemporaryPath, fastStart);
                var videoStreamIndex = FindVideoStreamIndex(_activeInputContext);
                var streamMap = CopyTemplateStreams(_activeInputContext, _activeOutputContext, streamCount);
                OpenOutputIoAndWriteHeader(_activeOutputContext, outputTransaction.TemporaryPath, fastStart);

                var packetWriteResult = WriteSingleFilePacketsToActiveOutput(
                    streamCount,
                    videoStreamIndex,
                    streamMap,
                    outPoint,
                    outputPath,
                    progress,
                    ct);
                if (packetWriteResult.Failure != null)
                {
                    return packetWriteResult.Failure;
                }

                var totalPackets = packetWriteResult.TotalPackets;
                if (!TryFinalizeActiveOutputFile(outputTransaction, outputPath, out var outputBytes, out var outputFailure, out var outputFailureCode, out var outputPreserved))
                {
                    return FlashbackExportFailureCodes.Create(
                        outputPath,
                        outputFailure,
                        outputFailureCode,
                        outputPreserved ? new[] { outputPath } : null);
                }

                Logger.Log(
                    $"FLASHBACK_EXPORT_OK output='{outputPath}' packets={totalPackets} bytes={outputBytes}");
                ReportProgress(progress, new ExportProgress(1, 1, 100.0), "single_complete");
                return FinalizeResult.Success(outputPath, $"Exported {totalPackets} packets from input file");
            }
            catch (OperationCanceledException)
            {
                const string message = "Flashback export canceled.";
                Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
                return FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.Cancelled);
            }
            catch (Exception ex)
            {
                var message = $"Flashback export failed: {ex.Message}";
                Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
                Logger.Log($"FLASHBACK_EXPORT_EXCEPTION mode=single output='{outputPath}' exception={ex}");
                return FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.FromException(ex));
            }
            finally
            {
                CleanupNativeState();
                if (outputTransaction != null)
                {
                    outputTransaction.Dispose();
                }
            }
        }
        finally
        {
            ReleaseExportLockBestEffort("single_export");
        }
    }

    private static SingleFilePacketWriteState CreateSingleFilePacketWriteState(int streamCount)
        => new(
            new long[streamCount],
            new bool[streamCount],
            new long[streamCount],
            new List<IntPtr>(),
            new List<int>());

    private SingleFilePacketWriteResult WriteSingleFilePacketsToActiveOutput(
        int streamCount,
        int videoStreamIndex,
        int[] streamMap,
        TimeSpan outPoint,
        string outputPath,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        var packetState = CreateSingleFilePacketWriteState(streamCount);
        WriteSingleFilePacketReadLoop(
            streamCount,
            videoStreamIndex,
            streamMap,
            ToAvTimeBaseTimestampOrMax(outPoint),
            progress,
            ct,
            ref packetState);

        LogTimestampBaseDrift(packetState.TimestampBasesUs, packetState.HasTimestampBase);

        if (videoStreamIndex >= 0 && videoStreamIndex < streamCount && packetState.PacketCounts[videoStreamIndex] == 0)
        {
            const string message = "Flashback export failed: no video packets were written.";
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
            return new SingleFilePacketWriteResult(FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.NoMediaWritten), packetState.TotalPackets);
        }

        for (var i = 0; i < streamCount; i++)
        {
            if (i != videoStreamIndex && packetState.HasTimestampBase[i] && packetState.PacketCounts[i] == 0)
            {
                Logger.Log($"FLASHBACK_EXPORT_WARN stream={i} reason='no_packets_written' (non-video stream)");
            }
        }

        if (packetState.TotalPackets == 0)
        {
            const string message = "Flashback export failed: no packets were written.";
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
            return new SingleFilePacketWriteResult(FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.NoMediaWritten), packetState.TotalPackets);
        }

        return new SingleFilePacketWriteResult(null, packetState.TotalPackets);
    }

    private void WriteSingleFilePacketReadLoop(
        int streamCount,
        int videoStreamIndex,
        int[] streamMap,
        long outPtsLimit,
        IProgress<ExportProgress>? progress,
        CancellationToken ct,
        ref SingleFilePacketWriteState packetState)
    {
        var packet = ffmpeg.av_packet_alloc();
        if (packet == null)
        {
            throw new InvalidOperationException("Failed to allocate AVPacket.");
        }

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                var readResult = ffmpeg.av_read_frame(_activeInputContext, packet);
                if (readResult == ffmpeg.AVERROR_EOF)
                {
                    break;
                }

                ThrowIfError(readResult, "av_read_frame", FlashbackExportFailureCodes.InputReadFailed);
                ReportSingleFileProgressHeartbeat(progress, ref packetState);

                try
                {
                    var streamIndex = packet->stream_index;
                    if (streamIndex < 0 || streamIndex >= streamCount)
                    {
                        continue;
                    }

                    var outputIndex = streamMap[streamIndex];
                    if (outputIndex < 0)
                    {
                        continue;
                    }

                    var inputStream = _activeInputContext->streams[streamIndex];
                    var outputStream = _activeOutputContext->streams[outputIndex];
                    var pastOutPoint = PacketPtsExceedsSingleFileOutPoint(packet, inputStream, outPtsLimit);
                    if (pastOutPoint && streamIndex == videoStreamIndex)
                    {
                        break;
                    }

                    if (pastOutPoint)
                    {
                        continue;
                    }

                    ffmpeg.av_packet_rescale_ts(packet, inputStream->time_base, outputStream->time_base);

                    if (!packetState.HasTimestampBase[streamIndex] &&
                        !TryRecordSingleFileTimestampBase(ref packetState, packet, streamIndex, outputStream))
                    {
                        continue;
                    }

                    if (!packetState.AllBasesDiscovered)
                    {
                        BufferSingleFilePacketOrFlushReady(streamCount, streamMap, streamIndex, ref packetState, packet);
                        continue;
                    }

                    WriteSingleFilePacket(packet, streamIndex, outputStream, ref packetState);
                }
                finally
                {
                    ffmpeg.av_packet_unref(packet);
                }
            }

            FlushSingleFileBufferedPacketsAtEof(streamCount, streamMap, ref packetState);
        }
        finally
        {
            FreeBufferedPackets(packetState.BufferedPackets, packetState.BufferedStreamIndices);
            var packetToFree = packet;
            ffmpeg.av_packet_free(&packetToFree);
        }
    }

    private static bool TryRecordSingleFileTimestampBase(
        ref SingleFilePacketWriteState state,
        AVPacket* packet,
        int streamIndex,
        AVStream* outputStream)
    {
        if (!TryResolveTimestampBase(packet, out var timestampBase))
        {
            return false;
        }

        var baseUs = ffmpeg.av_rescale_q(timestampBase, outputStream->time_base, SingleFilePacketUsTimeBase);
        state.TimestampBasesUs[streamIndex] = baseUs;
        state.HasTimestampBase[streamIndex] = true;
        if (state.GlobalMinBaseUs == null || baseUs < state.GlobalMinBaseUs.Value)
        {
            state.GlobalMinBaseUs = baseUs;
        }

        return true;
    }

    private void BufferSingleFilePacketOrFlushReady(
        int streamCount,
        int[] streamMap,
        int streamIndex,
        ref SingleFilePacketWriteState state,
        AVPacket* packet)
    {
        var clone = ClonePacketOrThrow(packet, "single_buffer");
        state.BufferedPackets.Add((IntPtr)clone);
        state.BufferedStreamIndices.Add(streamIndex);

        state.AllBasesDiscovered = HasDiscoveredAllMappedSingleFileBases(in state, streamCount, streamMap);
        if (!state.AllBasesDiscovered && state.BufferedPackets.Count >= SingleFileMaxBufferedPackets)
        {
            state.AllBasesDiscovered = true;
            state.GlobalMinBaseUs ??= 0;
            Logger.Log(
                $"FLASHBACK_EXPORT_PARTIAL_BASE_FLUSH buffered={state.BufferedPackets.Count} streams_discovered={CountDiscoveredSingleFileBases(in state, streamCount)}/{streamCount}");
        }

        if (state.AllBasesDiscovered)
        {
            state.TotalPackets += FlushBufferedPackets(
                state.BufferedPackets,
                state.BufferedStreamIndices,
                streamMap,
                state.GlobalMinBaseUs!.Value,
                SingleFilePacketUsTimeBase,
                state.PacketCounts);
        }
    }

    private void FlushSingleFileBufferedPacketsAtEof(
        int streamCount,
        int[] streamMap,
        ref SingleFilePacketWriteState state)
    {
        if (state.AllBasesDiscovered || state.BufferedPackets.Count == 0)
        {
            return;
        }

        state.GlobalMinBaseUs ??= 0;
        Logger.Log(
            $"FLASHBACK_EXPORT_PARTIAL_BASE_FLUSH streams_discovered={CountDiscoveredSingleFileBases(in state, streamCount)}/{streamCount} buffered={state.BufferedPackets.Count}");
        state.TotalPackets += FlushBufferedPackets(
            state.BufferedPackets,
            state.BufferedStreamIndices,
            streamMap,
            state.GlobalMinBaseUs!.Value,
            SingleFilePacketUsTimeBase,
            state.PacketCounts);
    }

    private void WriteSingleFilePacket(
        AVPacket* packet,
        int streamIndex,
        AVStream* outputStream,
        ref SingleFilePacketWriteState state)
    {
        var baseTs = ffmpeg.av_rescale_q(state.GlobalMinBaseUs!.Value, SingleFilePacketUsTimeBase, outputStream->time_base);
        if (packet->pts != ffmpeg.AV_NOPTS_VALUE)
        {
            packet->pts -= baseTs;
        }

        if (packet->dts != ffmpeg.AV_NOPTS_VALUE)
        {
            packet->dts -= baseTs;
        }

        NormalizePacketTimestampsBeforeWrite(packet);
        packet->pos = -1;
        packet->stream_index = outputStream->index;

        ThrowIfError(ffmpeg.av_interleaved_write_frame(_activeOutputContext, packet), "av_interleaved_write_frame", FlashbackExportFailureCodes.OutputWriteFailed);
        state.PacketCounts[streamIndex]++;
        state.TotalPackets++;
        ThrottleExportWriterIfNeeded(state.TotalPackets);
    }

    private static bool PacketPtsExceedsSingleFileOutPoint(
        AVPacket* packet,
        AVStream* inputStream,
        long outPtsLimit)
    {
        if (packet->pts == ffmpeg.AV_NOPTS_VALUE || outPtsLimit >= long.MaxValue)
        {
            return false;
        }

        var ptsUs = ffmpeg.av_rescale_q(packet->pts, inputStream->time_base, SingleFilePacketUsTimeBase);
        return ptsUs > outPtsLimit;
    }

    private static void ReportSingleFileProgressHeartbeat(
        IProgress<ExportProgress>? progress,
        ref SingleFilePacketWriteState state)
    {
        if (ShouldReportProgressHeartbeat(ref state.LastProgressHeartbeatTick))
        {
            ReportProgress(progress, new ExportProgress(0, 1, 0), "single_heartbeat");
        }
    }

    private static bool HasDiscoveredAllMappedSingleFileBases(
        in SingleFilePacketWriteState state,
        int streamCount,
        int[] streamMap)
    {
        for (var i = 0; i < streamCount; i++)
        {
            if (streamMap[i] >= 0 && !state.HasTimestampBase[i])
            {
                return false;
            }
        }

        return true;
    }

    private static int CountDiscoveredSingleFileBases(in SingleFilePacketWriteState state, int streamCount)
    {
        var discoveredCount = 0;
        for (var i = 0; i < streamCount; i++)
        {
            if (state.HasTimestampBase[i])
            {
                discoveredCount++;
            }
        }

        return discoveredCount;
    }

    private readonly record struct SingleFilePacketWriteResult(FinalizeResult? Failure, long TotalPackets);

    private struct SingleFilePacketWriteState
    {
        public SingleFilePacketWriteState(
            long[] timestampBasesUs,
            bool[] hasTimestampBase,
            long[] packetCounts,
            List<IntPtr> bufferedPackets,
            List<int> bufferedStreamIndices)
        {
            TimestampBasesUs = timestampBasesUs;
            HasTimestampBase = hasTimestampBase;
            PacketCounts = packetCounts;
            BufferedPackets = bufferedPackets;
            BufferedStreamIndices = bufferedStreamIndices;
        }

        public long[] TimestampBasesUs { get; }
        public bool[] HasTimestampBase { get; }
        public long[] PacketCounts { get; }
        public List<IntPtr> BufferedPackets { get; }
        public List<int> BufferedStreamIndices { get; }
        public long? GlobalMinBaseUs { get; set; }
        public bool AllBasesDiscovered { get; set; }
        public long TotalPackets { get; set; }
        public long LastProgressHeartbeatTick;
    }

    /// <summary>
    /// Exports a time range spanning multiple segment files to a single .mp4 file.
    /// Retained with its 7-parameter signature for direct reflection tests.
    /// </summary>
    private Task<FinalizeResult> ExportSegmentsAsync(
        IReadOnlyList<FlashbackExportSegment> segments,
        TimeSpan inPoint,
        TimeSpan outPoint,
        string outputPath,
        bool fastStart,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
        => ExportSegmentsWithThrottleAsync(segments, inPoint, outPoint, outputPath, fastStart, progress, adaptiveThrottleDelayMsProvider: null, ct);

    private Task<FinalizeResult> ExportSegmentsWithThrottleAsync(
        IReadOnlyList<FlashbackExportSegment> segments,
        TimeSpan inPoint,
        TimeSpan outPoint,
        string outputPath,
        bool fastStart,
        IProgress<ExportProgress>? progress,
        Func<int>? adaptiveThrottleDelayMsProvider,
        CancellationToken ct)
    {
        var segmentSnapshot = SnapshotSegments(segments);
        CancellationTokenSource linkedCts;
        try
        {
            linkedCts = CreateExportCancellationSource(ct);
        }
        catch (ObjectDisposedException)
        {
            return Task.FromResult(CreateDisposedExportResult(outputPath));
        }

        return Task.Run(() =>
        {
            return RunWithBackgroundPriority(
                () => RunWithAdaptiveThrottle(
                    adaptiveThrottleDelayMsProvider,
                    () => ExportSegmentsCore(segmentSnapshot, inPoint, outPoint, outputPath, fastStart, progress, linkedCts.Token)),
                () => DisposeLinkedCtsBestEffort(linkedCts, "segment_export"));
        });
    }

    private static FinalizeResult RunWithBackgroundPriority(Func<FinalizeResult> exportWork, Action cleanup)
    {
        var thread = Thread.CurrentThread;
        var previousPriority = thread.Priority;
        try
        {
            thread.Priority = ThreadPriority.BelowNormal;
            return exportWork();
        }
        finally
        {
            try
            {
                thread.Priority = previousPriority;
            }
            catch (Exception ex)
            {
                // Restoring priority must not mask export cleanup, but a thread left at
                // BelowNormal explains later pacing anomalies on this pool thread.
                Logger.Log(
                    $"FLASHBACK_EXPORT_PRIORITY_RESTORE_FAIL target={previousPriority} " +
                    $"type={ex.GetType().Name} msg='{ex.Message}'");
            }

            cleanup();
        }
    }

    private static IReadOnlyList<FlashbackExportSegment> SnapshotSegments(IReadOnlyList<FlashbackExportSegment>? segments)
    {
        if (segments == null || segments.Count == 0)
        {
            return Array.Empty<FlashbackExportSegment>();
        }

        var snapshot = new FlashbackExportSegment[segments.Count];
        for (var i = 0; i < snapshot.Length; i++)
        {
            var segment = segments[i];
            snapshot[i] = segment == null
                ? new FlashbackExportSegment { Path = string.Empty }
                : segment with { };
        }

        return snapshot;
    }

    private static void ReportProgress(IProgress<ExportProgress>? progress, ExportProgress value, string stage)
    {
        value = NormalizeExportProgress(value, stage);
        try
        {
            progress?.Report(value);
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_EXPORT_PROGRESS_WARN stage={stage} type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private static ExportProgress NormalizeExportProgress(ExportProgress value, string stage)
    {
        var totalSegments = Math.Max(0, value.TotalSegments);
        var segmentsProcessed = Math.Max(0, value.SegmentsProcessed);
        if (totalSegments > 0 && segmentsProcessed > totalSegments)
        {
            segmentsProcessed = totalSegments;
        }

        var percent = double.IsFinite(value.Percent)
            ? Math.Clamp(value.Percent, 0.0, 100.0)
            : 0.0;

        if (segmentsProcessed != value.SegmentsProcessed ||
            totalSegments != value.TotalSegments ||
            percent != value.Percent)
        {
            Logger.Log(
                $"FLASHBACK_EXPORT_PROGRESS_NORMALIZED stage={stage} " +
                $"raw_segments={value.SegmentsProcessed}/{value.TotalSegments} " +
                $"segments={segmentsProcessed}/{totalSegments} " +
                $"raw_percent={value.Percent:0.###} percent={percent:0.###}");
        }

        return new ExportProgress(segmentsProcessed, totalSegments, percent);
    }

    private static bool ShouldReportProgressHeartbeat(ref long lastHeartbeatTick)
    {
        var now = Stopwatch.GetTimestamp();
        var last = lastHeartbeatTick;
        if (last != 0 &&
            (now - last) * 1000.0 / Stopwatch.Frequency < ProgressHeartbeatIntervalMs)
        {
            return false;
        }

        lastHeartbeatTick = now;
        return true;
    }

    private static FinalizeResult RunWithAdaptiveThrottle(
        Func<int>? adaptiveThrottleDelayMsProvider,
        Func<FinalizeResult> exportWork)
    {
        var previousProvider = s_adaptiveThrottleDelayMsProvider;
        try
        {
            s_adaptiveThrottleDelayMsProvider = adaptiveThrottleDelayMsProvider;
            return exportWork();
        }
        finally
        {
            s_adaptiveThrottleDelayMsProvider = previousProvider;
        }
    }

    private static void ThrottleExportWriterIfNeeded(long packetsWritten)
    {
        if (packetsWritten <= 0)
        {
            return;
        }

        var adaptiveThrottleDelayMsProvider = s_adaptiveThrottleDelayMsProvider;
        if (adaptiveThrottleDelayMsProvider != null &&
            packetsWritten % ExportWriterAdaptiveThrottlePacketInterval == 0)
        {
            var adaptiveDelayMs = Math.Clamp(
                adaptiveThrottleDelayMsProvider(),
                0,
                ExportWriterMaxAdaptiveThrottleSleepMs);
            if (adaptiveDelayMs > 0)
            {
                Thread.Sleep(adaptiveDelayMs);
                return;
            }
        }

        if (packetsWritten % ExportWriterThrottlePacketInterval == 0)
        {
            Thread.Sleep(ExportWriterThrottleSleepMs);
            return;
        }

        if (packetsWritten % ExportWriterYieldPacketInterval == 0)
        {
            Thread.Yield();
        }
    }

    private bool TryFinalizeActiveOutputFile(
        FlashbackExportOutputTransaction outputTransaction,
        string outputPath,
        out long outputBytes,
        out string failureMessage,
        out string failureCode,
        out bool outputPreserved)
    {
        outputPreserved = false;
        ThrowIfError(ffmpeg.av_write_trailer(_activeOutputContext), "av_write_trailer", FlashbackExportFailureCodes.OutputWriteFailed);
        ThrowIfError(CloseOutputIo(), "avio_closep", FlashbackExportFailureCodes.OutputWriteFailed);

        if (!outputTransaction.TryPublish(outputPath, out outputBytes, out failureMessage, out failureCode, out outputPreserved))
        {
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{failureMessage}'");
            return false;
        }

        return true;
    }

    private static bool TryValidateSegmentExportInputs(
        IReadOnlyList<FlashbackExportSegment>? segments,
        TimeSpan inPoint,
        TimeSpan outPoint,
        string outputPath,
        out string normalizedOutputPath,
        [NotNullWhen(false)] out FinalizeResult? failure)
    {
        normalizedOutputPath = outputPath;
        failure = null;

        if (segments == null || segments.Count == 0)
        {
            const string message = "Flashback export failed: no segment paths provided.";
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
            failure = FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.SegmentUnavailable);
            return false;
        }

        if (!TryValidateExportRange(inPoint, outPoint, out var rangeFailure))
        {
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{rangeFailure}'");
            failure = FlashbackExportFailureCodes.Create(outputPath, rangeFailure, FlashbackExportFailureCodes.InvalidRange);
            return false;
        }

        var invalidSegmentIndex = FindInvalidSegmentPathIndex(segments);
        if (invalidSegmentIndex >= 0)
        {
            var message = $"Flashback export failed: segment path at index {invalidSegmentIndex} is empty.";
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
            failure = FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.SegmentUnavailable);
            return false;
        }

        var duplicateSegmentIndex = FindDuplicateSegmentPathIndex(segments);
        if (duplicateSegmentIndex >= 0)
        {
            var message = $"Flashback export failed: duplicate segment path at index {duplicateSegmentIndex}.";
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
            failure = FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.SegmentUnavailable);
            return false;
        }

        if (!TryValidateOutputPath(outputPath, out normalizedOutputPath, out var outputPathFailure))
        {
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{outputPathFailure}'");
            failure = FlashbackExportFailureCodes.Create(outputPath, outputPathFailure, FlashbackExportFailureCodes.InvalidOutputPath);
            return false;
        }

        var fullOutputPath = normalizedOutputPath;
        if (segments.Any(segment => IsSamePath(segment.Path, fullOutputPath)))
        {
            var message = $"Flashback export failed: output path must not overwrite source segment '{fullOutputPath}'.";
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
            failure = FlashbackExportFailureCodes.Create(fullOutputPath, message, FlashbackExportFailureCodes.InvalidOutputPath);
            return false;
        }

        if (!TryValidateDestinationDoesNotExist(fullOutputPath, out var destinationFailure))
        {
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{destinationFailure}'");
            failure = FlashbackExportFailureCodes.Create(fullOutputPath, destinationFailure, FlashbackExportFailureCodes.InvalidOutputPath);
            return false;
        }

        return true;
    }

    private static bool TryValidateDestinationDoesNotExist(string outputPath, out string failureMessage)
    {
        if (File.Exists(outputPath) || Directory.Exists(outputPath))
        {
            failureMessage = FlashbackExportOutputTransaction.CreateDestinationExistsMessage(outputPath);
            return false;
        }

        failureMessage = string.Empty;
        return true;
    }

    private static bool TryEstimateSegmentExportReadableBytes(
        IReadOnlyList<FlashbackExportSegment> segments,
        string outputPath,
        out long totalEstimatedBytes,
        [NotNullWhen(false)] out FinalizeResult? failure)
    {
        totalEstimatedBytes = 0;
        failure = null;
        var readableSegmentCount = 0;

        foreach (var segment in segments)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(segment.Path) && File.Exists(segment.Path))
                {
                    var segmentLength = new FileInfo(segment.Path).Length;
                    readableSegmentCount++;
                    totalEstimatedBytes = AddNonNegativeSaturated(totalEstimatedBytes, segmentLength);
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"FLASHBACK_EXPORT_PROGRESS_ESTIMATE_WARN path='{segment.Path}' type={ex.GetType().Name} msg='{ex.Message}'");
            }
        }

        if (readableSegmentCount > 0)
        {
            return true;
        }

        var message = $"Flashback export failed: no readable segment files were available from {segments.Count} planned segments.";
        Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
        failure = FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.SegmentUnavailable);
        return false;
    }

    private static int FindInvalidSegmentPathIndex(IReadOnlyList<FlashbackExportSegment> segments)
    {
        for (var i = 0; i < segments.Count; i++)
        {
            if (segments[i] == null || string.IsNullOrWhiteSpace(segments[i].Path))
            {
                return i;
            }
        }

        return -1;
    }

    private static int FindDuplicateSegmentPathIndex(IReadOnlyList<FlashbackExportSegment> segments)
    {
        for (var i = 1; i < segments.Count; i++)
        {
            for (var previous = 0; previous < i; previous++)
            {
                if (IsSamePath(segments[previous].Path, segments[i].Path))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static bool IsSamePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(left),
                Path.GetFullPath(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_EXPORT_PATH_COMPARE_WARN left='{left}' right='{right}' type={ex.GetType().Name} msg='{ex.Message}'");
            return false;
        }
    }

    private static bool TryValidateOutputPath(string outputPath, out string fullOutputPath, out string failureMessage)
    {
        fullOutputPath = string.Empty;
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            failureMessage = "Flashback export failed: output path is required.";
            return false;
        }

        try
        {
            fullOutputPath = Path.GetFullPath(outputPath);
        }
        catch (Exception ex)
        {
            failureMessage = $"Flashback export failed: output path is invalid '{outputPath}'.";
            Logger.Log($"FLASHBACK_EXPORT_PATH_VALIDATE_WARN path='{outputPath}' type={ex.GetType().Name} msg='{ex.Message}'");
            return false;
        }

        var outputDirectory = Path.GetDirectoryName(fullOutputPath);
        if (string.IsNullOrWhiteSpace(outputDirectory) || !Directory.Exists(outputDirectory))
        {
            failureMessage = $"Flashback export failed: output directory does not exist for '{outputPath}'.";
            return false;
        }

        if (Directory.Exists(fullOutputPath))
        {
            failureMessage = $"Flashback export failed: output path is a directory '{outputPath}'.";
            return false;
        }

        failureMessage = string.Empty;
        return true;
    }

    private static bool SegmentOverlapsExportRange(
        FlashbackExportSegment segment,
        TimeSpan inPoint,
        TimeSpan outPoint)
    {
        if (!segment.StartPts.HasValue || !segment.EndPts.HasValue)
        {
            return true;
        }

        var segmentStart = segment.StartPts.Value;
        var segmentEnd = segment.EndPts.Value;
        if (segmentEnd < segmentStart)
        {
            segmentEnd = segmentStart;
        }

        return segmentEnd > inPoint && segmentStart < outPoint;
    }

    private static bool TryValidateExportRange(TimeSpan inPoint, TimeSpan outPoint, out string failureMessage)
    {
        if (inPoint < TimeSpan.Zero)
        {
            failureMessage = "Flashback export failed: in point must not be negative.";
            return false;
        }

        if (outPoint != TimeSpan.MaxValue && outPoint <= inPoint)
        {
            failureMessage = "Flashback export failed: export range is empty or invalid.";
            return false;
        }

        failureMessage = string.Empty;
        return true;
    }

    // Segment export packet remuxing: template initialization, per-segment loop
    // orchestration, and skip validation.
    private FinalizeResult ExportSegmentsCore(
        IReadOnlyList<FlashbackExportSegment> segments,
        TimeSpan inPoint,
        TimeSpan outPoint,
        string outputPath,
        bool fastStart,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return CreateCancelledExportResult(outputPath);
        }

        if (!TryValidateSegmentExportInputs(
                segments,
                inPoint,
                outPoint,
                outputPath,
                out var normalizedOutputPath,
                out var validationFailure))
        {
            return validationFailure;
        }
        outputPath = normalizedOutputPath;

        if (!TryEstimateSegmentExportReadableBytes(
                segments,
                outputPath,
                out var totalEstimatedBytes,
                out var estimateFailure))
        {
            return estimateFailure;
        }

        if (!TryWaitForExportLock(outputPath, ct, out var cancellationResult))
        {
            return cancellationResult;
        }

        try
        {
            FlashbackExportOutputTransaction? outputTransaction = null;

            try
            {
                if (!FlashbackExportOutputTransaction.TryReserve(outputPath, out outputTransaction, out var tempOutputFailure, out var tempOutputFailureCode))
                {
                    Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{tempOutputFailure}'");
                    return FlashbackExportFailureCodes.Create(outputPath, tempOutputFailure, tempOutputFailureCode);
                }

                if (segments.Any(segment => IsSamePath(segment.Path, outputTransaction.TemporaryPath)))
                {
                    var message = $"Flashback export failed: temporary output path must not overwrite source segment '{outputTransaction.TemporaryPath}'.";
                    Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
                    return FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.InvalidOutputPath);
                }

                FfmpegRuntimeInit.EnsureInitialized(requireNativeRuntime: true);

                Logger.Log($"FLASHBACK_EXPORT_SEGMENTS_START segments={segments.Count} in_ms={(long)inPoint.TotalMilliseconds} out_ms={(long)(outPoint == TimeSpan.MaxValue ? -1 : outPoint.TotalMilliseconds)} output='{outputPath}'");
                ReportProgress(progress, new ExportProgress(0, segments.Count, 0), "segments_start");

                var packetWriteResult = WriteSegmentPacketsToActiveOutput(
                    segments,
                    inPoint,
                    outPoint,
                    outputTransaction.TemporaryPath,
                    outputPath,
                    fastStart,
                    totalEstimatedBytes,
                    progress,
                    ct);
                if (packetWriteResult.Failure != null)
                {
                    return packetWriteResult.Failure;
                }

                var totalPackets = packetWriteResult.TotalPackets;
                if (!TryFinalizeActiveOutputFile(outputTransaction, outputPath, out var outputBytes, out var outputFailure, out var outputFailureCode, out var outputPreserved))
                {
                    return FlashbackExportFailureCodes.Create(
                        outputPath,
                        outputFailure,
                        outputFailureCode,
                        outputPreserved ? new[] { outputPath } : null);
                }

                Logger.Log($"FLASHBACK_EXPORT_SEGMENTS_OK output='{outputPath}' segments={segments.Count} packets={totalPackets} bytes={outputBytes}");
                ReportProgress(progress, new ExportProgress(segments.Count, segments.Count, 100.0), "segments_complete");
                return FinalizeResult.Success(outputPath, $"Exported {totalPackets} packets from {segments.Count} segments");
            }
            catch (OperationCanceledException)
            {
                const string message = "Flashback export canceled.";
                Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
                return FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.Cancelled);
            }
            catch (Exception ex)
            {
                var message = $"Flashback export failed: {ex.Message}";
                Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
                Logger.Log($"FLASHBACK_EXPORT_EXCEPTION mode=segments output='{outputPath}' exception={ex}");
                return FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.FromException(ex));
            }
            finally
            {
                CleanupNativeState();
                if (outputTransaction != null)
                {
                    outputTransaction.Dispose();
                }
            }
        }
        finally
        {
            ReleaseExportLockBestEffort("segment_export");
        }
    }

    private bool TryInitializeSegmentOutputTemplate(
        IReadOnlyList<FlashbackExportSegment> segments,
        string tmpPath,
        bool fastStart,
        CancellationToken ct,
        out int selectedStreamCount,
        out int selectedVideoStreamIndex,
        out int[] selectedStreamMap,
        out string failureMessage,
        out string failureCode)
    {
        selectedStreamCount = 0;
        selectedVideoStreamIndex = -1;
        selectedStreamMap = Array.Empty<int>();
        failureMessage = "Flashback export failed: no usable segment template was found.";
        failureCode = FlashbackExportFailureCodes.NoMediaWritten;

        var bestTemplateSegIdx = -1;
        string? bestTemplatePath = null;
        var bestMappedStreamCount = -1;

        for (var templateSegIdx = 0; templateSegIdx < segments.Count; templateSegIdx++)
        {
            ct.ThrowIfCancellationRequested();
            var templatePath = segments[templateSegIdx].Path;
            if (!File.Exists(templatePath))
            {
                continue;
            }

            OpenInput(templatePath);
            try
            {
                ThrowIfError(ffmpeg.avformat_find_stream_info(_activeInputContext, null), "avformat_find_stream_info", FlashbackExportFailureCodes.InputReadFailed);
                if (!TryGetInputStreamCount(_activeInputContext, "segment_template", out var candidateStreamCount, out var streamCountFailure))
                {
                    Logger.Log($"FLASHBACK_EXPORT_TEMPLATE_SKIP path='{Path.GetFileName(templatePath)}' reason='invalid_stream_count' detail='{streamCountFailure}'");
                    failureMessage = streamCountFailure;
                    failureCode = FlashbackExportFailureCodes.InvalidInputStream;
                    continue;
                }

                var candidateVideoStreamIndex = FindVideoStreamIndex(_activeInputContext);
                LogInputStreams(_activeInputContext, candidateStreamCount);
                if (candidateVideoStreamIndex < 0)
                {
                    Logger.Log($"FLASHBACK_EXPORT_TEMPLATE_SKIP reason='video_stream_missing' seg={templateSegIdx} trying_next_segment={templateSegIdx < segments.Count - 1}");
                    failureMessage = "Flashback export failed: no usable video stream was found in any segment.";
                    failureCode = FlashbackExportFailureCodes.NoMediaWritten;
                    continue;
                }

                var videoStream = _activeInputContext->streams[candidateVideoStreamIndex];
                var videoWidth = videoStream->codecpar->width;
                var videoHeight = videoStream->codecpar->height;
                var videoExtradataSize = videoStream->codecpar->extradata_size;
                var videoHasValidParams = videoWidth > 0 && videoHeight > 0;

                if (!videoHasValidParams)
                {
                    Logger.Log($"FLASHBACK_EXPORT_TEMPLATE_SKIP reason='video_params_incomplete' seg={templateSegIdx} " +
                        $"w={videoWidth} " +
                        $"h={videoHeight} " +
                        $"extradata={videoExtradataSize} " +
                        $"trying_next_segment={templateSegIdx < segments.Count - 1}");
                    failureMessage = "Flashback export failed: no segment had complete video parameters.";
                    failureCode = FlashbackExportFailureCodes.NoMediaWritten;
                    continue;
                }

                var candidateMappedStreamCount = CountUsableTemplateStreams(_activeInputContext, candidateStreamCount);
                Logger.Log($"FLASHBACK_EXPORT_TEMPLATE_CANDIDATE seg={templateSegIdx} path='{Path.GetFileName(templatePath)}' mapped_streams={candidateMappedStreamCount} video_idx={candidateVideoStreamIndex}");
                if (candidateMappedStreamCount == candidateStreamCount &&
                    (segments.Count == 1 || candidateStreamCount >= 2))
                {
                    // Every declared stream in this segment already has complete parameters;
                    // initialize the output directly from the open input instead of probing
                    // every remaining segment and reopening the file a second time.
                    CreateOutputContext(tmpPath, fastStart);
                    selectedStreamMap = CopyTemplateStreams(_activeInputContext, _activeOutputContext, candidateStreamCount);
                    Logger.Log($"FLASHBACK_EXPORT_STREAM_MAP video_idx={candidateVideoStreamIndex} map=[{string.Join(",", selectedStreamMap)}]");
                    OpenOutputIoAndWriteHeader(_activeOutputContext, tmpPath, fastStart);
                    selectedStreamCount = candidateStreamCount;
                    selectedVideoStreamIndex = candidateVideoStreamIndex;
                    Logger.Log($"FLASHBACK_EXPORT_TEMPLATE_SELECTED seg={templateSegIdx} path='{Path.GetFileName(templatePath)}' mapped_streams={candidateMappedStreamCount}");
                    failureMessage = string.Empty;
                    failureCode = string.Empty;
                    return true;
                }

                if (candidateMappedStreamCount > bestMappedStreamCount)
                {
                    bestTemplateSegIdx = templateSegIdx;
                    bestTemplatePath = templatePath;
                    bestMappedStreamCount = candidateMappedStreamCount;
                }
            }
            finally
            {
                CloseActiveInput();
            }
        }

        if (bestTemplateSegIdx < 0 || string.IsNullOrWhiteSpace(bestTemplatePath))
        {
            return false;
        }

        ct.ThrowIfCancellationRequested();
        OpenInput(bestTemplatePath);
        try
        {
            ThrowIfError(ffmpeg.avformat_find_stream_info(_activeInputContext, null), "avformat_find_stream_info", FlashbackExportFailureCodes.InputReadFailed);
            if (!TryGetInputStreamCount(_activeInputContext, "segment_template", out var candidateStreamCount, out var streamCountFailure))
            {
                Logger.Log($"FLASHBACK_EXPORT_TEMPLATE_SKIP path='{Path.GetFileName(bestTemplatePath)}' reason='invalid_stream_count' detail='{streamCountFailure}'");
                failureMessage = streamCountFailure;
                failureCode = FlashbackExportFailureCodes.InvalidInputStream;
                return false;
            }

            var candidateVideoStreamIndex = FindVideoStreamIndex(_activeInputContext);
            LogInputStreams(_activeInputContext, candidateStreamCount);
            if (candidateVideoStreamIndex < 0)
            {
                Logger.Log($"FLASHBACK_EXPORT_TEMPLATE_SKIP reason='video_stream_missing' seg={bestTemplateSegIdx} trying_next_segment=False");
                failureMessage = "Flashback export failed: no usable video stream was found in any segment.";
                failureCode = FlashbackExportFailureCodes.NoMediaWritten;
                return false;
            }

            var videoStream = _activeInputContext->streams[candidateVideoStreamIndex];
            var videoWidth = videoStream->codecpar->width;
            var videoHeight = videoStream->codecpar->height;
            var videoExtradataSize = videoStream->codecpar->extradata_size;
            var videoHasValidParams = videoWidth > 0 && videoHeight > 0;
            if (!videoHasValidParams)
            {
                Logger.Log($"FLASHBACK_EXPORT_TEMPLATE_SKIP reason='video_params_incomplete' seg={bestTemplateSegIdx} " +
                    $"w={videoWidth} " +
                    $"h={videoHeight} " +
                    $"extradata={videoExtradataSize} " +
                    "trying_next_segment=False");
                failureMessage = "Flashback export failed: no segment had complete video parameters.";
                failureCode = FlashbackExportFailureCodes.NoMediaWritten;
                return false;
            }

            CreateOutputContext(tmpPath, fastStart);
            selectedStreamMap = CopyTemplateStreams(_activeInputContext, _activeOutputContext, candidateStreamCount);
            Logger.Log($"FLASHBACK_EXPORT_STREAM_MAP video_idx={candidateVideoStreamIndex} map=[{string.Join(",", selectedStreamMap)}]");
            OpenOutputIoAndWriteHeader(_activeOutputContext, tmpPath, fastStart);
            selectedStreamCount = candidateStreamCount;
            selectedVideoStreamIndex = candidateVideoStreamIndex;
            Logger.Log($"FLASHBACK_EXPORT_TEMPLATE_SELECTED seg={bestTemplateSegIdx} path='{Path.GetFileName(bestTemplatePath)}' mapped_streams={bestMappedStreamCount}");
            failureMessage = string.Empty;
            failureCode = string.Empty;
            return true;
        }
        finally
        {
            CloseActiveInput();
        }
    }

    private bool TryOpenSegmentInputForExport(
        FlashbackExportSegment segment,
        string segmentPath,
        int templateStreamCount,
        int[] streamMap,
        ref RequestedSegmentSkipTracker requestedSegmentSkips,
        out int currentStreamCount)
    {
        currentStreamCount = 0;

        if (!File.Exists(segmentPath))
        {
            Logger.Log($"FLASHBACK_EXPORT_SEGMENT_SKIP path='{Path.GetFileName(segmentPath)}' reason='not_found'");
            requestedSegmentSkips.Track(segment, "not_found");
            return false;
        }

        OpenInput(segmentPath);
        ThrowIfError(ffmpeg.avformat_find_stream_info(_activeInputContext, null), "avformat_find_stream_info", FlashbackExportFailureCodes.InputReadFailed);

        if (!TryGetInputStreamCount(_activeInputContext, "segment_export", out currentStreamCount, out var streamCountFailure))
        {
            Logger.Log($"FLASHBACK_EXPORT_SEGMENT_SKIP path='{Path.GetFileName(segmentPath)}' reason='invalid_stream_count' detail='{streamCountFailure}'");
            requestedSegmentSkips.Track(segment, "invalid_stream_count");
            CloseActiveInput();
            return false;
        }

        if (currentStreamCount != templateStreamCount)
        {
            Logger.Log($"FLASHBACK_EXPORT_SEGMENT_SKIP path='{Path.GetFileName(segmentPath)}' reason='stream_count_mismatch' expected={templateStreamCount} actual={currentStreamCount}");
            requestedSegmentSkips.Track(segment, "stream_count_mismatch");
            CloseActiveInput();
            return false;
        }

        var streamLayoutMismatch = FindSegmentStreamLayoutMismatch(
            _activeInputContext,
            _activeOutputContext,
            streamMap,
            currentStreamCount);
        if (streamLayoutMismatch != null)
        {
            Logger.Log($"FLASHBACK_EXPORT_SEGMENT_SKIP path='{Path.GetFileName(segmentPath)}' reason='stream_layout_mismatch' detail='{streamLayoutMismatch}'");
            requestedSegmentSkips.Track(segment, "stream_layout_mismatch");
            CloseActiveInput();
            return false;
        }

        return true;
    }

    private struct RequestedSegmentSkipTracker
    {
        private readonly TimeSpan _inPoint;
        private readonly TimeSpan _outPoint;
        private int _count;
        private string? _firstReason;

        public RequestedSegmentSkipTracker(TimeSpan inPoint, TimeSpan outPoint)
        {
            _inPoint = inPoint;
            _outPoint = outPoint;
            _count = 0;
            _firstReason = null;
        }

        public void Track(FlashbackExportSegment segment, string reason)
        {
            if (!SegmentOverlapsExportRange(segment, _inPoint, _outPoint))
            {
                return;
            }

            _count++;
            _firstReason ??= reason;
        }

        public bool TryCreateFailureMessage(out string message)
        {
            if (_count <= 0)
            {
                message = string.Empty;
                return false;
            }

            message = $"Flashback export failed: {_count} requested segment(s) were skipped; first reason: {_firstReason}.";
            return true;
        }
    }

    private readonly record struct SegmentExportWindow(
        bool UseSegmentTimeline,
        long SegmentTimelineStartUs,
        long SegmentInOffsetUs,
        long SegmentOutOffsetUs,
        bool SkipBecauseEmpty);

    private static SegmentExportWindow ProjectSegmentExportWindow(
        FlashbackExportSegment segment,
        TimeSpan inPoint,
        TimeSpan outPoint,
        long outPtsLimitUs)
    {
        var useSegmentTimeline = segment.StartPts.HasValue;
        if (!useSegmentTimeline)
        {
            return new SegmentExportWindow(
                UseSegmentTimeline: false,
                SegmentTimelineStartUs: 0,
                SegmentInOffsetUs: 0,
                SegmentOutOffsetUs: outPtsLimitUs,
                SkipBecauseEmpty: false);
        }

        var segmentInOffsetUs = ToMicrosecondsSaturated(SaturatingSubtract(inPoint, segment.StartPts!.Value));
        var segmentOutDelta = SaturatingSubtract(
            (segment.EndPts.HasValue && segment.EndPts.Value < outPoint) ? segment.EndPts.Value : outPoint,
            segment.StartPts!.Value);
        var segmentOutOffsetUs = ToMicrosecondsSaturated(segmentOutDelta);

        return new SegmentExportWindow(
            UseSegmentTimeline: true,
            SegmentTimelineStartUs: ToMicrosecondsSaturated(segment.StartPts!.Value),
            SegmentInOffsetUs: segmentInOffsetUs,
            SegmentOutOffsetUs: segmentOutOffsetUs,
            SkipBecauseEmpty: segmentOutDelta <= TimeSpan.Zero);
    }

    private SegmentPacketWriteResult WriteSegmentPacketsToActiveOutput(
        IReadOnlyList<FlashbackExportSegment> segments,
        TimeSpan inPoint,
        TimeSpan outPoint,
        string tmpPath,
        string outputPath,
        bool fastStart,
        long totalEstimatedBytes,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        var outPtsLimitUs = ToAvTimeBaseTimestampOrMax(outPoint);

        // Output state - initialized from first segment
        int streamCount = 0;
        int videoStreamIndex = -1;
        int[] streamMap = Array.Empty<int>();
        long totalPackets = 0;
        long bytesProcessed = 0;
        var requestedSegmentSkips = new RequestedSegmentSkipTracker(inPoint, outPoint);

        // Cross-segment PTS tracking (in microseconds)
        long outputPtsOffsetUs = 0; // accumulated offset for output continuity

        // Per-stream last DTS tracking for monotonicity enforcement
        var lastDtsPerStream = new long[64]; // indexed by OUTPUT stream index
        for (int i = 0; i < lastDtsPerStream.Length; i++) lastDtsPerStream[i] = long.MinValue;

        if (!TryInitializeSegmentOutputTemplate(segments, tmpPath, fastStart, ct, out streamCount, out videoStreamIndex, out streamMap, out var templateFailure, out var templateFailureCode))
        {
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{templateFailure}'");
            return new SegmentPacketWriteResult(FlashbackExportFailureCodes.Create(outputPath, templateFailure, templateFailureCode), 0);
        }

        var packet = ffmpeg.av_packet_alloc();
        if (packet == null)
            throw new InvalidOperationException("Failed to allocate AVPacket.");

        try
        {
            for (var segIdx = 0; segIdx < segments.Count; segIdx++)
            {
                ct.ThrowIfCancellationRequested();
                var segment = segments[segIdx];
                var segPath = segment.Path;
                var segmentExportWindow = ProjectSegmentExportWindow(segment, inPoint, outPoint, outPtsLimitUs);
                if (segmentExportWindow.SkipBecauseEmpty)
                {
                    continue;
                }
                var useSegmentTimeline = segmentExportWindow.UseSegmentTimeline;
                var segmentInOffsetUs = segmentExportWindow.SegmentInOffsetUs;
                var segmentOutOffsetUs = segmentExportWindow.SegmentOutOffsetUs;

                if (!TryOpenSegmentInputForExport(
                        segment,
                        segPath,
                        streamCount,
                        streamMap,
                        ref requestedSegmentSkips,
                        out var currentStreamCount))
                {
                    continue;
                }

                // Seek to inPoint in first segment
                if (segIdx == 0 && inPoint > TimeSpan.Zero && !useSegmentTimeline)
                {
                    var seekTimestamp = ToAvTimeBaseTimestamp(inPoint);
                    var seekResult = ffmpeg.av_seek_frame(_activeInputContext, -1, seekTimestamp, ffmpeg.AVSEEK_FLAG_BACKWARD);
                    if (seekResult < 0)
                        Logger.Log($"FLASHBACK_EXPORT_SEEK_WARN code={seekResult} target_ms={(long)inPoint.TotalMilliseconds}");
                }

                WriteSegmentPacketReadLoop(
                    segIdx,
                    segments.Count,
                    streamCount,
                    videoStreamIndex,
                    currentStreamCount,
                    streamMap,
                    lastDtsPerStream,
                    totalEstimatedBytes,
                    bytesProcessed,
                    ResolveSegmentOutputOffsetUs(segment.StartPts, inPoint, outputPtsOffsetUs),
                    in segmentExportWindow,
                    packet,
                    progress,
                    ct,
                    ref totalPackets,
                    out var segmentPacketState);

                // Update cross-segment offset: next segment's PTS starts after this segment's max + one frame
                if (segmentPacketState.MaxPtsUs > outputPtsOffsetUs)
                {
                    var videoStream = videoStreamIndex >= 0 ? _activeInputContext->streams[videoStreamIndex] : null;
                    long frameDurUs = ResolveFrameDurationUs(videoStream);
                    outputPtsOffsetUs = segmentPacketState.MaxPtsUs + frameDurUs;
                }

                // Track bytes for progress
                try { if (File.Exists(segPath)) bytesProcessed = AddNonNegativeSaturated(bytesProcessed, new FileInfo(segPath).Length); }
                catch (Exception ex)
                {
                    Logger.Log($"FLASHBACK_EXPORT_PROGRESS_UPDATE_WARN path='{segPath}' type={ex.GetType().Name} msg='{ex.Message}'");
                }

                // Close this segment's input
                CloseActiveInput();

                ReportProgress(
                    progress,
                    new ExportProgress(
                        segIdx + 1,
                        segments.Count,
                        totalEstimatedBytes > 0 ? 100.0 * bytesProcessed / totalEstimatedBytes : 100.0 * (segIdx + 1) / segments.Count),
                    "segment_complete");

                Logger.Log($"FLASHBACK_EXPORT_SEGMENT_OK seg={segIdx}/{segments.Count} path='{Path.GetFileName(segPath)}' packets={totalPackets} seg_max_pts_us={segmentPacketState.MaxPtsUs} seg_abs_max_pts_us={segmentPacketState.AbsMaxPtsUs} local_in_us={segmentInOffsetUs} local_out_us={segmentOutOffsetUs} bases_discovered={segmentPacketState.AllBasesDiscovered}");

                // If outPoint was hit, stop processing more segments
                // Use absolute PTS (not rebased) since outPtsLimitUs is in absolute encoder time
                if (outPtsLimitUs < long.MaxValue && segmentPacketState.AbsMaxPtsUs >= outPtsLimitUs)
                    break;
            }
        }
        finally
        {
            var packetToFree = packet;
            ffmpeg.av_packet_free(&packetToFree);
        }

        if (requestedSegmentSkips.TryCreateFailureMessage(out var skippedSegmentFailureMessage))
        {
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{skippedSegmentFailureMessage}'");
            return new SegmentPacketWriteResult(FlashbackExportFailureCodes.Create(outputPath, skippedSegmentFailureMessage, FlashbackExportFailureCodes.SegmentUnavailable), 0);
        }

        if (totalPackets == 0)
        {
            const string message = "Flashback export failed: no packets were written from any segment.";
            Logger.Log($"FLASHBACK_EXPORT_FAIL reason='{message}'");
            return new SegmentPacketWriteResult(FlashbackExportFailureCodes.Create(outputPath, message, FlashbackExportFailureCodes.NoMediaWritten), 0);
        }

        return new SegmentPacketWriteResult(null, totalPackets);
    }

    private readonly record struct SegmentPacketWriteResult(FinalizeResult? Failure, long TotalPackets);

    // Per-segment packet read loop: read frames from the active input, discover
    // timestamp bases, buffer early packets, and write rebased packets.
    private static readonly AVRational SegmentPacketUsTimeBase = new() { num = 1, den = 1_000_000 };

    private static SegmentPacketWriteState CreateSegmentPacketWriteState(
        int segmentIndex,
        int streamCount,
        bool useSegmentTimeline,
        long segmentTimelineStartUs,
        long segmentInOffsetUs,
        long segmentOutOffsetUs,
        long outputPtsOffsetUs,
        int videoStreamIndex,
        long videoFrameDurationUs)
        => new(
            segmentIndex,
            useSegmentTimeline,
            segmentTimelineStartUs,
            segmentInOffsetUs,
            segmentOutOffsetUs,
            outputPtsOffsetUs,
            videoStreamIndex,
            videoFrameDurationUs,
            new long[streamCount],
            new bool[streamCount],
            new List<IntPtr>(),
            new List<int>());

    private static bool TryRecordSegmentTimestampBase(
        ref SegmentPacketWriteState state,
        AVPacket* packet,
        int streamIndex,
        AVStream* outputStream)
    {
        if (!TryResolveTimestampBase(packet, out var timestampBase))
        {
            return false;
        }

        var baseUs = ffmpeg.av_rescale_q(timestampBase, outputStream->time_base, SegmentPacketUsTimeBase);
        state.TimestampBasesUs[streamIndex] = baseUs;
        state.HasTimestampBase[streamIndex] = true;
        if (state.MinBaseUs == null || baseUs < state.MinBaseUs.Value)
        {
            state.MinBaseUs = baseUs;
        }

        return true;
    }

    private static bool HasDiscoveredAllMappedSegmentBases(
        in SegmentPacketWriteState state,
        int streamCount,
        int[] streamMap)
    {
        for (var i = 0; i < streamCount; i++)
        {
            if (streamMap[i] >= 0 && !state.HasTimestampBase[i])
            {
                return false;
            }
        }

        return true;
    }

    private int FlushSegmentBufferedPackets(
        ref SegmentPacketWriteState state,
        int[] streamMap,
        long[] lastDtsPerOutputStream,
        out bool stopFlushing)
    {
        var written = 0;
        stopFlushing = false;
        try
        {
            for (var bufferedIndex = 0; bufferedIndex < state.BufferedPackets.Count; bufferedIndex++)
            {
                var bufferedPacket = (AVPacket*)state.BufferedPackets[bufferedIndex];
                var sourceStreamIndex = state.BufferedStreamIndices[bufferedIndex];
                var outputStreamIndex = streamMap[sourceStreamIndex];
                var outputStream = _activeOutputContext->streams[outputStreamIndex];
                var writeOutcome = WriteRebasedSegmentPacket(
                    ref state,
                    bufferedPacket,
                    sourceStreamIndex,
                    outputStreamIndex,
                    outputStream,
                    lastDtsPerOutputStream);
                if (writeOutcome == SegmentPacketWriteOutcome.StopAtVideoOutPoint)
                {
                    stopFlushing = true;
                }
                else if (writeOutcome == SegmentPacketWriteOutcome.Written)
                {
                    written++;
                    ThrottleExportWriterIfNeeded(written);
                }

                ffmpeg.av_packet_free(&bufferedPacket);
                state.BufferedPackets[bufferedIndex] = IntPtr.Zero;
            }
        }
        finally
        {
            FreeBufferedPackets(state.BufferedPackets, state.BufferedStreamIndices);
        }

        return written;
    }

    private void WriteSegmentPacketReadLoop(
        int segIdx,
        int segmentCount,
        int streamCount,
        int videoStreamIndex,
        int currentStreamCount,
        int[] streamMap,
        long[] lastDtsPerStream,
        long totalEstimatedBytes,
        long bytesProcessed,
        long outputPtsOffsetUs,
        in SegmentExportWindow window,
        AVPacket* packet,
        IProgress<ExportProgress>? progress,
        CancellationToken ct,
        ref long totalPackets,
        out SegmentPacketWriteState segmentPacketState)
    {
        var lastProgressHeartbeatTick = 0L;
        var segmentVideoFrameDurUs = 33333L;
        if (window.UseSegmentTimeline &&
            videoStreamIndex >= 0 &&
            videoStreamIndex < currentStreamCount)
        {
            segmentVideoFrameDurUs = ResolveFrameDurationUs(_activeInputContext->streams[videoStreamIndex]);
        }
        segmentPacketState = CreateSegmentPacketWriteState(
            segIdx,
            streamCount,
            window.UseSegmentTimeline,
            window.SegmentTimelineStartUs,
            window.SegmentInOffsetUs,
            window.SegmentOutOffsetUs,
            outputPtsOffsetUs,
            videoStreamIndex,
            segmentVideoFrameDurUs);
        segmentPacketState.IsZeroBasedContainer = IsZeroBasedSegmentContainer(_activeInputContext);

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                var readResult = ffmpeg.av_read_frame(_activeInputContext, packet);
                if (readResult == ffmpeg.AVERROR_EOF)
                    break;
                ThrowIfError(readResult, "av_read_frame", FlashbackExportFailureCodes.InputReadFailed);
                if (ShouldReportProgressHeartbeat(ref lastProgressHeartbeatTick))
                {
                    ReportProgress(
                        progress,
                        new ExportProgress(
                            segIdx,
                            segmentCount,
                            totalEstimatedBytes > 0
                                ? 100.0 * bytesProcessed / totalEstimatedBytes
                                : 100.0 * segIdx / segmentCount),
                        "segment_heartbeat");
                }

                try
                {
                    var streamIndex = packet->stream_index;
                    if (streamIndex < 0 || streamIndex >= streamCount)
                        continue;

                    // Skip streams filtered out by CopyTemplateStreams
                    var mappedIndex = streamMap[streamIndex];
                    if (mappedIndex < 0)
                        continue;

                    var inStream = _activeInputContext->streams[streamIndex];
                    var outStream = _activeOutputContext->streams[mappedIndex];

                    // Rescale to output time base
                    ffmpeg.av_packet_rescale_ts(packet, inStream->time_base, outStream->time_base);

                    // Discover per-stream base
                    if (!segmentPacketState.HasTimestampBase[streamIndex])
                    {
                        if (!TryRecordSegmentTimestampBase(ref segmentPacketState, packet, streamIndex, outStream))
                        {
                            continue;
                        }
                    }

                    // Phase 1: buffer until all bases known
                    const int MaxBufferedPackets = 600;
                    if (!segmentPacketState.AllBasesDiscovered)
                    {
                        var clone = ClonePacketOrThrow(packet, "segment_buffer");
                        segmentPacketState.BufferedPackets.Add((IntPtr)clone);
                        segmentPacketState.BufferedStreamIndices.Add(streamIndex);

                        segmentPacketState.AllBasesDiscovered = HasDiscoveredAllMappedSegmentBases(
                            in segmentPacketState,
                            streamCount,
                            streamMap);
                        if (!segmentPacketState.AllBasesDiscovered &&
                            segmentPacketState.BufferedPackets.Count >= MaxBufferedPackets)
                        {
                            segmentPacketState.MinBaseUs ??= 0; // Silent streams never set a base - default to 0
                            segmentPacketState.AllBasesDiscovered = true;
                        }

                        if (segmentPacketState.AllBasesDiscovered)
                        {
                            SeekSegmentToDecoderPreroll(in segmentPacketState, streamMap, ct);
                            totalPackets += FlushSegmentBufferedPackets(
                                ref segmentPacketState,
                                streamMap,
                                lastDtsPerStream,
                                out var stopFlushing);
                            if (stopFlushing)
                                break;
                        }
                        continue;
                    }

                    var writeOutcome = WriteRebasedSegmentPacket(
                        ref segmentPacketState,
                        packet,
                        streamIndex,
                        mappedIndex,
                        outStream,
                        lastDtsPerStream);
                    if (writeOutcome == SegmentPacketWriteOutcome.StopAtVideoOutPoint)
                    {
                        break;
                    }
                    if (writeOutcome == SegmentPacketWriteOutcome.Written)
                    {
                        totalPackets++;
                        ThrottleExportWriterIfNeeded(totalPackets);
                    }
                }
                finally
                {
                    ffmpeg.av_packet_unref(packet);
                }
            }

            // EOF: if Phase 1 never completed (some configured stream, typically a
            // silent mic, never produced packets and the buffer never reached the
            // 600-packet cap), flush whatever we have using a fallback base of 0.
            // Without this, every video packet in a short segment would be silently
            // discarded by the FreeBufferedPackets path that used to live here.
            if (!segmentPacketState.AllBasesDiscovered && segmentPacketState.BufferedPackets.Count > 0)
            {
                segmentPacketState.MinBaseUs ??= 0;
                segmentPacketState.AllBasesDiscovered = true;
                var discoveredCount = 0;
                for (var i = 0; i < streamCount; i++) { if (segmentPacketState.HasTimestampBase[i]) discoveredCount++; }
                Logger.Log($"FLASHBACK_EXPORT_SEGMENT_PARTIAL_BASE_FLUSH seg={segIdx} buffered={segmentPacketState.BufferedPackets.Count} streams_discovered={discoveredCount}/{streamCount}");
                totalPackets += FlushSegmentBufferedPackets(
                    ref segmentPacketState,
                    streamMap,
                    lastDtsPerStream,
                    out _);
            }
        }
        finally
        {
            FreeBufferedPackets(segmentPacketState.BufferedPackets, segmentPacketState.BufferedStreamIndices);
        }
    }

    private void SeekSegmentToDecoderPreroll(in SegmentPacketWriteState state, int[] streamMap, CancellationToken ct)
    {
        if (!state.UseSegmentTimeline ||
            (state.SegmentIndex > 0 && state.SegmentInOffsetUs <= 0) ||
            state.VideoStreamIndex < 0)
        {
            return;
        }

        var videoStream = _activeInputContext->streams[state.VideoStreamIndex];
        var targetUs = ResolveSegmentOutputTimestampBaseUs(state.TimestampOriginUs, state.SegmentInOffsetUs);
        // Audio may start before the first video packet in a segment. A cut in
        // that initial gap must still admit the first available video keyframe.
        var keyframeLimitUs = Math.Max(targetUs, state.TimestampBasesUs[state.VideoStreamIndex]);
        FreeBufferedPackets(state.BufferedPackets, state.BufferedStreamIndices);
        var packet = ffmpeg.av_packet_alloc();
        if (packet == null) throw new OutOfMemoryException("Failed to allocate preroll packet.");
        try
        {
            // MPEG-TS timestamp seeking can land on an interframe even with
            // BACKWARD. Scan from an earlier position to an actual key packet;
            // expand the search if the input's GOP is longer than two seconds.
            var searchLeadUs = 2_000_000L;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var localSeekUs = Math.Max(0, state.SegmentInOffsetUs - searchLeadUs);
                var seekUs = ResolveSegmentOutputTimestampBaseUs(state.TimestampOriginUs, localSeekUs);
                var seekTimestamp = ffmpeg.av_rescale_q(seekUs, SegmentPacketUsTimeBase, videoStream->time_base);
                ThrowIfError(
                    ffmpeg.av_seek_frame(_activeInputContext, state.VideoStreamIndex, seekTimestamp, ffmpeg.AVSEEK_FLAG_BACKWARD),
                    "av_seek_frame(segment_preroll)", FlashbackExportFailureCodes.InputReadFailed);

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    ffmpeg.av_packet_unref(packet);
                    var readResult = ffmpeg.av_read_frame(_activeInputContext, packet);
                    if (readResult == ffmpeg.AVERROR_EOF) break;
                    ThrowIfError(readResult, "av_read_frame(segment_preroll)", FlashbackExportFailureCodes.InputReadFailed);
                    if (packet->stream_index != state.VideoStreamIndex || packet->pts == ffmpeg.AV_NOPTS_VALUE) continue;
                    var ptsUs = ffmpeg.av_rescale_q(packet->pts, videoStream->time_base, SegmentPacketUsTimeBase);
                    if (ptsUs > keyframeLimitUs) break;
                    if ((packet->flags & ffmpeg.AV_PKT_FLAG_KEY) == 0) continue;

                    var outputStream = _activeOutputContext->streams[streamMap[state.VideoStreamIndex]];
                    ffmpeg.av_packet_rescale_ts(packet, videoStream->time_base, outputStream->time_base);
                    state.BufferedPackets.Add((IntPtr)ClonePacketOrThrow(packet, "segment_preroll"));
                    state.BufferedStreamIndices.Add(state.VideoStreamIndex);
                    Logger.Log($"FLASHBACK_EXPORT_PREROLL_SEEK seg={state.SegmentIndex} target_us={targetUs} keyframe_us={ptsUs} local_in_us={state.SegmentInOffsetUs}");
                    return;
                }

                if (localSeekUs == 0)
                {
                    if (state.SegmentInOffsetUs <= 250_000 &&
                        TrySeekFirstSegmentKeyframeForward(videoStream, in state, streamMap, packet, ct))
                    {
                        return;
                    }

                    throw new FlashbackExportException("Flashback export failed: no decodable keyframe precedes the requested start.", FlashbackExportFailureCodes.InputReadFailed);
                }
                searchLeadUs = Math.Min(state.SegmentInOffsetUs, searchLeadUs > long.MaxValue / 2 ? long.MaxValue : searchLeadUs * 2);
            }
        }
        finally
        {
            ffmpeg.av_packet_free(&packet);
        }
    }

    private bool TrySeekFirstSegmentKeyframeForward(
        AVStream* videoStream,
        in SegmentPacketWriteState state,
        int[] streamMap,
        AVPacket* packet,
        CancellationToken ct)
    {
        var seekTimestamp = ffmpeg.av_rescale_q(state.TimestampOriginUs, SegmentPacketUsTimeBase, videoStream->time_base);
        var seekResult = ffmpeg.av_seek_frame(_activeInputContext, state.VideoStreamIndex, seekTimestamp, ffmpeg.AVSEEK_FLAG_BACKWARD);
        if (seekResult < 0)
        {
            return false;
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            ffmpeg.av_packet_unref(packet);
            var readResult = ffmpeg.av_read_frame(_activeInputContext, packet);
            if (readResult == ffmpeg.AVERROR_EOF || readResult < 0)
            {
                return false;
            }

            if (packet->stream_index != state.VideoStreamIndex || packet->pts == ffmpeg.AV_NOPTS_VALUE)
            {
                continue;
            }

            var ptsUs = ffmpeg.av_rescale_q(packet->pts, videoStream->time_base, SegmentPacketUsTimeBase);
            var relativePtsUs = ptsUs - state.TimestampOriginUs;
            if (state.SegmentOutOffsetUs < long.MaxValue && relativePtsUs > state.SegmentOutOffsetUs)
            {
                return false;
            }

            if ((packet->flags & ffmpeg.AV_PKT_FLAG_KEY) == 0)
            {
                continue;
            }

            var outputStream = _activeOutputContext->streams[streamMap[state.VideoStreamIndex]];
            ffmpeg.av_packet_rescale_ts(packet, videoStream->time_base, outputStream->time_base);
            state.BufferedPackets.Add((IntPtr)ClonePacketOrThrow(packet, "segment_preroll_forward"));
            state.BufferedStreamIndices.Add(state.VideoStreamIndex);
            Logger.Log($"FLASHBACK_EXPORT_PREROLL_SEEK_FIRST_KEYFRAME seg={state.SegmentIndex} keyframe_us={ptsUs} local_in_us={state.SegmentInOffsetUs}");
            return true;
        }
    }

    private static long ResolveSegmentOutputTimestampBaseUs(long segmentBaseUs, long inOffsetUs)
        => inOffsetUs > 0 && segmentBaseUs > long.MaxValue - inOffsetUs
            ? long.MaxValue
            : segmentBaseUs + Math.Max(0, inOffsetUs);

    private static long ResolveSegmentOutputOffsetUs(TimeSpan? segmentStartPts, TimeSpan inPoint, long fallbackOffsetUs)
    {
        // Encoder delay can put the preceding segment's final packets in this file.
        // Keep their shared timeline instead of packing this file after the last
        // observed frame, which would overlap those delayed packets at the join.
        return segmentStartPts.HasValue
            ? ToMicrosecondsSaturated(SaturatingSubtract(segmentStartPts.Value, inPoint))
            : fallbackOffsetUs;
    }

    private SegmentPacketWriteOutcome WriteRebasedSegmentPacket(
        ref SegmentPacketWriteState state,
        AVPacket* packet,
        int sourceStreamIndex,
        int outputStreamIndex,
        AVStream* outputStream,
        long[] lastDtsPerOutputStream)
    {
        long pendingVideoRepairUs = 0;
        // Check outPoint against absolute PTS before remapping. At this point
        // packet->pts is in the output time base but still absolute encoder PTS.
        if (packet->pts != ffmpeg.AV_NOPTS_VALUE)
        {
            var absolutePtsUs = ffmpeg.av_rescale_q(packet->pts, outputStream->time_base, SegmentPacketUsTimeBase);
            var rawComparePtsUs = state.UseSegmentTimeline
                ? absolutePtsUs - state.TimestampOriginUs
                : absolutePtsUs;

            // Rotated fMP4 segments can exhibit a packet-0 -> packet-1 timestamp jump
            // equal to the A/V skew at rotation time. Evaluate the repair once BEFORE
            // checking SegmentOutOffsetUs so short rotated segments do not prematurely
            // trigger StopAtVideoOutPoint on packet 1.
            if (state.UseSegmentTimeline && sourceStreamIndex == state.VideoStreamIndex)
            {
                var unrepairedOutputPtsUs = rawComparePtsUs - Math.Max(0, state.SegmentInOffsetUs) + state.OutputPtsOffsetUs;
                pendingVideoRepairUs = ResolveSegmentBoundaryTimestampRepairUs(
                    unrepairedOutputPtsUs,
                    state.OutputPtsOffsetUs,
                    state.VideoFrameDurationUs,
                    state.VideoPacketsSeen,
                    state.VideoTimestampRepairUs);
            }

            var effectiveVideoRepairUs = state.UseSegmentTimeline && sourceStreamIndex == state.VideoStreamIndex
                ? state.VideoTimestampRepairUs + pendingVideoRepairUs
                : 0L;
            var comparePtsUs = rawComparePtsUs - effectiveVideoRepairUs;
            var sessionAbsolutePtsUs = state.UseSegmentTimeline
                ? state.SegmentTimelineStartUs + comparePtsUs
                : absolutePtsUs;
            if (sourceStreamIndex == state.VideoStreamIndex && sessionAbsolutePtsUs > state.AbsMaxPtsUs)
            {
                state.AbsMaxPtsUs = sessionAbsolutePtsUs;
            }

            if (state.SegmentOutOffsetUs < long.MaxValue && comparePtsUs > state.SegmentOutOffsetUs)
            {
                return sourceStreamIndex == state.VideoStreamIndex
                    ? SegmentPacketWriteOutcome.StopAtVideoOutPoint
                    : SegmentPacketWriteOutcome.Skipped;
            }
        }

        // Remap: subtract segment base, add cross-segment output offset.
        var segmentBaseTs = ffmpeg.av_rescale_q(
            ResolveSegmentOutputTimestampBaseUs(state.TimestampOriginUs, state.UseSegmentTimeline ? state.SegmentInOffsetUs : 0),
            SegmentPacketUsTimeBase,
            outputStream->time_base);
        var offsetTs = ffmpeg.av_rescale_q(
            state.OutputPtsOffsetUs,
            SegmentPacketUsTimeBase,
            outputStream->time_base);

        if (packet->pts != ffmpeg.AV_NOPTS_VALUE)
        {
            packet->pts = packet->pts - segmentBaseTs + offsetTs;
            var ptsUs = ffmpeg.av_rescale_q(packet->pts, outputStream->time_base, SegmentPacketUsTimeBase);
            if (state.UseSegmentTimeline && sourceStreamIndex == state.VideoStreamIndex)
            {
                if (pendingVideoRepairUs > 0)
                {
                    state.VideoTimestampRepairUs += pendingVideoRepairUs;
                    Logger.Log($"FLASHBACK_EXPORT_SEGMENT_PTS_REPAIR seg={state.SegmentIndex} stream={sourceStreamIndex} repair_us={pendingVideoRepairUs} total_repair_us={state.VideoTimestampRepairUs}");
                }

                if (state.VideoTimestampRepairUs > 0)
                {
                    var repairTs = ffmpeg.av_rescale_q(
                        state.VideoTimestampRepairUs,
                        SegmentPacketUsTimeBase,
                        outputStream->time_base);
                    packet->pts -= repairTs;
                    ptsUs = ffmpeg.av_rescale_q(packet->pts, outputStream->time_base, SegmentPacketUsTimeBase);
                }

                state.VideoPacketsSeen++;
            }

            if (ptsUs > state.MaxPtsUs)
            {
                state.MaxPtsUs = ptsUs;
            }
        }

        if (packet->dts != ffmpeg.AV_NOPTS_VALUE)
        {
            packet->dts = packet->dts - segmentBaseTs + offsetTs;
            if (state.UseSegmentTimeline &&
                sourceStreamIndex == state.VideoStreamIndex &&
                state.VideoTimestampRepairUs > 0)
            {
                var repairTs = ffmpeg.av_rescale_q(
                    state.VideoTimestampRepairUs,
                    SegmentPacketUsTimeBase,
                    outputStream->time_base);
                packet->dts -= repairTs;
            }

            // mp4 muxing rejects non-monotonic DTS; preserve the existing per-output-stream clamp.
            if (outputStreamIndex < lastDtsPerOutputStream.Length &&
                lastDtsPerOutputStream[outputStreamIndex] != long.MinValue &&
                packet->dts <= lastDtsPerOutputStream[outputStreamIndex])
            {
                packet->dts = lastDtsPerOutputStream[outputStreamIndex] + 1;
            }
        }

        if (outputStreamIndex < lastDtsPerOutputStream.Length &&
            packet->dts != ffmpeg.AV_NOPTS_VALUE)
        {
            lastDtsPerOutputStream[outputStreamIndex] = packet->dts;
        }

        NormalizePacketTimestampsBeforeWrite(packet, preservePreroll: state.UseSegmentTimeline && state.SegmentInOffsetUs > 0);
        packet->pos = -1;
        packet->stream_index = outputStreamIndex;
        ThrowIfError(ffmpeg.av_interleaved_write_frame(_activeOutputContext, packet), "av_interleaved_write_frame", FlashbackExportFailureCodes.OutputWriteFailed);
        return SegmentPacketWriteOutcome.Written;
    }

    private enum SegmentPacketWriteOutcome
    {
        Skipped,
        Written,
        StopAtVideoOutPoint,
    }

    private struct SegmentPacketWriteState
    {
        public SegmentPacketWriteState(
            int segmentIndex,
            bool useSegmentTimeline,
            long segmentTimelineStartUs,
            long segmentInOffsetUs,
            long segmentOutOffsetUs,
            long outputPtsOffsetUs,
            int videoStreamIndex,
            long videoFrameDurationUs,
            long[] timestampBasesUs,
            bool[] hasTimestampBase,
            List<IntPtr> bufferedPackets,
            List<int> bufferedStreamIndices)
        {
            SegmentIndex = segmentIndex;
            UseSegmentTimeline = useSegmentTimeline;
            SegmentTimelineStartUs = segmentTimelineStartUs;
            SegmentInOffsetUs = segmentInOffsetUs;
            SegmentOutOffsetUs = segmentOutOffsetUs;
            OutputPtsOffsetUs = outputPtsOffsetUs;
            VideoStreamIndex = videoStreamIndex;
            VideoFrameDurationUs = videoFrameDurationUs;
            TimestampBasesUs = timestampBasesUs;
            HasTimestampBase = hasTimestampBase;
            BufferedPackets = bufferedPackets;
            BufferedStreamIndices = bufferedStreamIndices;
        }

        public int SegmentIndex { get; }
        public bool UseSegmentTimeline { get; }
        public long SegmentTimelineStartUs { get; }
        public bool IsZeroBasedContainer { get; set; }
        public long TimestampOriginUs =>
            ResolveSegmentTimestampOriginUs(UseSegmentTimeline, SegmentTimelineStartUs, MinBaseUs, IsZeroBasedContainer);
        public long SegmentInOffsetUs { get; }
        public long SegmentOutOffsetUs { get; }
        public long OutputPtsOffsetUs { get; }
        public int VideoStreamIndex { get; }
        public long VideoFrameDurationUs { get; }
        public long[] TimestampBasesUs { get; }
        public bool[] HasTimestampBase { get; }
        public List<IntPtr> BufferedPackets { get; }
        public List<int> BufferedStreamIndices { get; }
        public long? MinBaseUs { get; set; }
        public bool AllBasesDiscovered { get; set; }
        public long MaxPtsUs { get; set; }
        public long AbsMaxPtsUs { get; set; }
        public long VideoTimestampRepairUs { get; set; }
        public int VideoPacketsSeen { get; set; }
    }

    private static long ResolveSegmentTimestampOriginUs(
        bool useSegmentTimeline,
        long segmentTimelineStartUs,
        long? minBaseUs,
        bool isZeroBasedContainer)
    {
        if (!useSegmentTimeline)
        {
            return minBaseUs!.Value;
        }

        if (IsZeroBasedSegmentTimeline(segmentTimelineStartUs, minBaseUs, isZeroBasedContainer))
        {
            return Math.Max(0, minBaseUs!.Value);
        }

        return segmentTimelineStartUs;
    }

    private static bool IsZeroBasedSegmentTimeline(
        long segmentTimelineStartUs,
        long? minBaseUs,
        bool isZeroBasedContainer)
    {
        if (segmentTimelineStartUs <= 0 || !minBaseUs.HasValue)
        {
            return false;
        }

        var fileBaseUs = minBaseUs.Value;
        if (isZeroBasedContainer)
        {
            return Math.Abs(fileBaseUs) < Math.Abs(fileBaseUs - segmentTimelineStartUs);
        }

        return segmentTimelineStartUs >= 500_000 && Math.Abs(fileBaseUs) < 50_000;
    }

    private static bool IsZeroBasedSegmentContainer(AVFormatContext* formatContext)
    {
        if (formatContext == null || formatContext->iformat == null || formatContext->iformat->name == null)
        {
            return false;
        }

        var name = Marshal.PtrToStringAnsi((IntPtr)formatContext->iformat->name);
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return name.Contains("mp4", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("mov", StringComparison.OrdinalIgnoreCase);
    }

    private static long AddNonNegativeSaturated(long left, long right)
    {
        left = Math.Max(0, left);
        right = Math.Max(0, right);
        return left > long.MaxValue - right ? long.MaxValue : left + right;
    }

    private static long ToAvTimeBaseTimestampOrMax(TimeSpan value)
        => value == TimeSpan.MaxValue ? long.MaxValue : ToAvTimeBaseTimestamp(value);

    private static long ToAvTimeBaseTimestamp(TimeSpan value)
        => ToMicrosecondsSaturated(value);

    private static long ToMicrosecondsSaturated(TimeSpan value)
    {
        if (value <= TimeSpan.Zero)
        {
            return 0;
        }

        var microseconds = value.TotalMilliseconds * 1000.0;
        if (!double.IsFinite(microseconds) || microseconds >= long.MaxValue)
        {
            return long.MaxValue;
        }

        return (long)microseconds;
    }

    private static TimeSpan SaturatingSubtract(TimeSpan left, TimeSpan right)
    {
        if (left <= right)
        {
            return TimeSpan.Zero;
        }

        var leftTicks = left.Ticks;
        var rightTicks = right.Ticks;
        if (rightTicks < 0 && leftTicks > long.MaxValue + rightTicks)
        {
            return TimeSpan.MaxValue;
        }

        return TimeSpan.FromTicks(leftTicks - rightTicks);
    }

    private static long ResolveFrameDurationUs(AVStream* videoStream)
    {
        if (videoStream != null && IsValidPositiveRational(videoStream->avg_frame_rate))
        {
            return Math.Max(1, 1_000_000L * videoStream->avg_frame_rate.den / videoStream->avg_frame_rate.num);
        }

        if (videoStream != null && IsValidPositiveRational(videoStream->r_frame_rate))
        {
            return Math.Max(1, 1_000_000L * videoStream->r_frame_rate.den / videoStream->r_frame_rate.num);
        }

        return 33333; // fallback ~30fps
    }

    private static bool IsValidPositiveRational(AVRational value)
        => value.num > 0 && value.den > 0;

    private static long ResolveSegmentBoundaryTimestampRepairUs(
        long ptsUs,
        long outputPtsOffsetUs,
        long frameDurUs,
        int segmentVideoPacketsSeen,
        long existingRepairUs)
    {
        if (outputPtsOffsetUs <= 0 ||
            frameDurUs <= 0 ||
            segmentVideoPacketsSeen <= 0 ||
            segmentVideoPacketsSeen > 12)
        {
            return 0;
        }

        var expectedPtsUs = outputPtsOffsetUs + segmentVideoPacketsSeen * frameDurUs;
        var repairedPtsUs = ptsUs - existingRepairUs;
        var gapUs = repairedPtsUs - expectedPtsUs;
        var thresholdUs = frameDurUs + frameDurUs / 2;
        if (gapUs <= thresholdUs)
        {
            return 0;
        }

        return gapUs;
    }

    private static bool TryResolveTimestampBase(AVPacket* packet, out long timestampBase)
    {
        timestampBase = 0;

        var hasPts = packet->pts != ffmpeg.AV_NOPTS_VALUE;
        var hasDts = packet->dts != ffmpeg.AV_NOPTS_VALUE;
        if (!hasPts && !hasDts)
        {
            return false;
        }

        if (hasPts && hasDts)
        {
            timestampBase = Math.Min(packet->pts, packet->dts);
            return true;
        }

        timestampBase = hasPts ? packet->pts : packet->dts;
        return true;
    }

    private static void NormalizePacketTimestampsBeforeWrite(AVPacket* packet, bool preservePreroll = false)
    {
        if (packet == null)
        {
            return;
        }

        (packet->pts, packet->dts) = NormalizePacketTimestamps(packet->pts, packet->dts, preservePreroll);
    }

    private static (long Pts, long Dts) NormalizePacketTimestamps(long pts, long dts, bool preservePreroll)
    {
        if (!preservePreroll)
        {
            if (pts != ffmpeg.AV_NOPTS_VALUE && pts < 0) pts = 0;
            if (dts != ffmpeg.AV_NOPTS_VALUE && dts < 0) dts = 0;
        }
        if (pts != ffmpeg.AV_NOPTS_VALUE && dts != ffmpeg.AV_NOPTS_VALUE && pts < dts) pts = dts;
        return (pts, dts);
    }

    /// <summary>
    /// Flushes all buffered packets by subtracting <paramref name="globalMinBaseUs"/> from PTS/DTS,
    /// clamping negative values to zero, and writing each packet to the active output context.
    /// Frees all packet clones and clears both lists. Returns the number of packets written.
    /// </summary>
    private long FlushBufferedPackets(
        List<IntPtr> bufferedPackets,
        List<int> bufferedStreamIndices,
        int[] streamMap,
        long globalMinBaseUs,
        AVRational usTimeBase,
        long[] packetCounts)
    {
        long flushed = 0;
        try
        {
            for (int bi = 0; bi < bufferedPackets.Count; bi++)
            {
                var buffPkt = (AVPacket*)bufferedPackets[bi];
                var si = bufferedStreamIndices[bi];
                var oi = streamMap[si];
                var outStr = _activeOutputContext->streams[oi];
                var bTs = ffmpeg.av_rescale_q(globalMinBaseUs, usTimeBase, outStr->time_base);
                if (buffPkt->pts != ffmpeg.AV_NOPTS_VALUE)
                {
                    buffPkt->pts -= bTs;
                }

                if (buffPkt->dts != ffmpeg.AV_NOPTS_VALUE)
                {
                    buffPkt->dts -= bTs;
                }

                NormalizePacketTimestampsBeforeWrite(buffPkt);
                buffPkt->pos = -1;
                buffPkt->stream_index = oi;
                ThrowIfError(ffmpeg.av_interleaved_write_frame(_activeOutputContext, buffPkt), "av_interleaved_write_frame", FlashbackExportFailureCodes.OutputWriteFailed);
                packetCounts[si]++;
                flushed++;
                ffmpeg.av_packet_free(&buffPkt);
                bufferedPackets[bi] = IntPtr.Zero;
            }
        }
        finally
        {
            FreeBufferedPackets(bufferedPackets, bufferedStreamIndices);
        }

        return flushed;
    }

    private static void FreeBufferedPackets(List<IntPtr> bufferedPackets, List<int>? bufferedStreamIndices = null)
    {
        foreach (var pktPtr in bufferedPackets)
        {
            if (pktPtr != IntPtr.Zero)
            {
                var p = (AVPacket*)pktPtr;
                ffmpeg.av_packet_free(&p);
            }
        }

        bufferedPackets.Clear();
        bufferedStreamIndices?.Clear();
    }

    private static AVPacket* ClonePacketOrThrow(AVPacket* packet, string operation)
    {
        var clone = ffmpeg.av_packet_clone(packet);
        if (clone != null)
        {
            return clone;
        }

        Logger.Log($"FLASHBACK_EXPORT_PACKET_CLONE_FAIL operation={operation}");
        throw new InvalidOperationException($"FLASHBACK_EXPORT_PACKET_CLONE_FAIL operation={operation}");
    }
}
