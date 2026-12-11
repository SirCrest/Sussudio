using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Threading;
using FFmpeg.AutoGen;
using Sussudio.Services.Gpu;
using Sussudio.Services.Recording;
using Sussudio.Services.Runtime;

namespace Sussudio.Services.Flashback;

/// <summary>
/// A decoded video frame. Either a D3D11 texture (GPU-direct) or raw NV12/P010 data.
/// For D3D11: <see cref="DecodedVideoFrame.TexturePtr"/> and <see cref="DecodedVideoFrame.SubresourceIndex"/> are valid.
/// For software: <see cref="DecodedVideoFrame.Data"/> is valid until the next decode call.
/// </summary>
internal readonly struct DecodedVideoFrame
{
    public IntPtr Data { get; init; }
    public int DataLength { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public bool IsHdr { get; init; }
    public TimeSpan Pts { get; init; }
    public IntPtr TexturePtr { get; init; }
    public int SubresourceIndex { get; init; }
    public bool IsD3D11Texture { get; init; }
    public IntPtr HeldFrame { get; init; } // AVFrame* that must be freed after texture is consumed
}

/// <summary>
/// A decoded audio chunk in f32le interleaved stereo 48kHz format.
/// <see cref="DecodedAudioChunk.Samples"/> is rented from <see cref="ArrayPool{T}"/> and should be returned when done.
/// </summary>
internal readonly struct DecodedAudioChunk
{
    public byte[] Samples { get; init; }
    public int ValidLength { get; init; }
    public TimeSpan Pts { get; init; }
}

/// <summary>
/// Stream parameters the writer publishes for the segments it is producing. They let the
/// decoder open a segment without probe-decoding it: the demuxer only has to parse headers.
/// </summary>
internal readonly record struct FlashbackPlaybackStreamHints(
    int Width,
    int Height,
    bool IsP010,
    string CodecName,
    double FrameRate);

/// <summary>
/// A keyframe the writer muxed: its stream PTS and the output byte position just before it
/// was written. Seeking to that byte position and decoding keyframes only yields the IDR.
/// </summary>
internal readonly record struct FlashbackKeyframeLocation(TimeSpan Pts, long BytePosition);

/// <summary>Why <see cref="FlashbackDecoder.PrebufferAudio"/> stopped reading.</summary>
internal enum FlashbackAudioPrebufferStop
{
    Satisfied,
    StashFull,
    EndOfInput,
    PacketCloneFailed
}

/// <summary>
/// Video+audio decoder for Flashback segment (.ts or .mp4) files.
/// Decodes HEVC/H.264 video via D3D11VA (GPU-direct) or software fallback to NV12/P010,
/// and AAC audio to f32le interleaved stereo 48kHz.
/// This type is NOT thread-safe — all calls must come from the playback controller's thread.
/// </summary>
internal sealed unsafe class FlashbackDecoder : IDisposable
{
    private const int OutputAudioSampleRate = 48000;
    private const int OutputAudioChannels = 2;
    private const int VideoFrameBufferCount = 2;
    internal const int MaxRetainedHardwareFrames = 12;
    private const int MaxSupportedInputStreams = 64;
    private const int MaxDecodedVideoDimension = 8192;
    private const int MaxDecodedVideoFrameBytes = 512 * 1024 * 1024;
    private const int MaxDecodedAudioFrameBytes = 16 * 1024 * 1024;
    private const int MaxMpegTsProbeSizeBytes = 20 * 1024 * 1024;
    private const int MaxMpegTsAnalyzeDurationUs = 5 * 1000 * 1000;
    // A hinted open parses container headers only: no probe decode, no frame-rate sampling.
    private const int HintedProbeSizeBytes = 8 * 1024 * 1024;
    private const int HintedAnalyzeDurationUs = 200 * 1000;
    // The writer's GOP is round(fps) frames, about one second. A keyframe seek without an
    // index backs off one GOP plus a margin so the packet-granular MPEG-TS binary seek lands
    // before the IDR at or before the target.
    private static readonly TimeSpan MpegTsNominalGop = TimeSpan.FromSeconds(1.0);
    private static readonly TimeSpan MpegTsKeyframeSeekBackoff = TimeSpan.FromSeconds(1.1);
    // Exact seeks decode forward from the keyframe; two GOPs covers the no-index fallback.
    private const int MaxExactSeekForwardFrames = 960;

    private AVFormatContext* _formatCtx;
    private AVCodecContext* _videoCodecCtx;
    private AVCodecContext* _audioCodecCtx;
    private SwrContext* _swrCtx;
    private AVFrame* _videoFrame;
    private AVFrame* _audioFrame;
    private AVPacket* _packet;

    private int _videoStreamIndex = -1;
    private int _audioStreamIndex = -1;
    private AVRational _videoTimeBase;
    private AVRational _audioTimeBase;

    // Double-buffered video output: alternate between two managed buffers
    // so the renderer can consume one while we decode the next.
    // Only used for software decode path.
    private byte[]?[] _videoFrameBuffers = new byte[VideoFrameBufferCount][];
    private GCHandle[] _videoFrameHandles = new GCHandle[VideoFrameBufferCount];
    private int _currentVideoBufferIndex;

    // Pending frame stash: SeekTo() decodes forward to the target frame but must
    // not discard it — stash it so the next TryDecodeNextVideoFrame() returns it.
    private DecodedVideoFrame _pendingVideoFrame;
    private bool _hasPendingVideoFrame;
    private bool _completedInputDrainStarted;
    private bool _suppressRecoverableSeekLogsForNextVideoFrame;

    // SeekTo forward-decode cap observability
    private long _seekToCapHits;
    private bool _lastSeekHitForwardDecodeCap;

    // Video packets read ahead while priming audio. They are fed to the decoder before the
    // demuxer is read again, so audio can be primed without decoding or rewinding video.
    private readonly Queue<IntPtr> _stashedVideoPackets = new();
    private FlashbackPlaybackStreamHints? _openHints;

    /// <summary>
    /// Resolves the writer-indexed keyframe at or before a target PTS for a segment path.
    /// Null, or a null result, means the index does not cover the target.
    /// </summary>
    public Func<string, TimeSpan, FlashbackKeyframeLocation?>? KeyframeLookup { get; set; }

    /// <summary>
    /// Resolves the session-timeline start PTS for a segment path so zero-based containers
    /// (fragmented MP4 / AV1 segments) can translate seamlessly between file-local and session PTS.
    /// </summary>
    public Func<string, TimeSpan?>? SegmentStartPtsLookup { get; set; }

    public int StashedVideoPacketCount => _stashedVideoPackets.Count;

    private bool _isOpen;
    private bool _disposed;
    private bool _initialized;
    private string? _currentFilePath;
    private TimeSpan _ptsOffset;

    /// <summary>
    /// When set, audio packets encountered during video reads are decoded and
    /// delivered here immediately — no stashing, no separate audio loop.
    /// This keeps audio naturally interleaved with video, like any video player.
    /// </summary>
    public Action<DecodedAudioChunk>? AudioChunkCallback { get; set; }

    // Video info (populated after OpenFile)
    private int _videoWidth;
    private int _videoHeight;
    private bool _isHdr;
    private double _frameRate;
    private double _metadataFrameRate;
    private int _ptsCalibrationCount;
    private long _firstCalibrationPtsTicks;
    private long _lastCalibrationPtsTicks;
    private const int PtsCalibrationFrames = 10;
    private TimeSpan _currentPosition;
    private AVPixelFormat _decodedPixelFormat;
    private bool _needsConvert;

    // D3D11VA hardware decode state (persistent across file opens)
    private AVBufferRef* _d3d11HwDeviceCtx;
    private bool _isD3D11HwAccelerated;

    public bool IsOpen => _isOpen;
    public int VideoWidth => _videoWidth;
    public int VideoHeight => _videoHeight;
    public bool IsHdr => _isHdr;
    public double FrameRate => _frameRate;
    /// <summary>The decoded position achieved, including an earlier fallback selected by <see cref="SeekTo"/>.</summary>
    public TimeSpan CurrentPosition => _currentPosition;
    public bool IsD3D11HwAccelerated => _isD3D11HwAccelerated;

    /// <summary>
    /// Total number of times SeekTo() hit the forward-decode cap AND the best frame
    /// was more than one frame interval behind the seek target (i.e., a missed seek).
    /// </summary>
    public long SeekToForwardDecodeCapHits => Interlocked.Read(ref _seekToCapHits);

    /// <summary>
    /// True if the most recent SeekTo() call hit the forward-decode cap and the
    /// returned frame's PTS was more than one frame interval behind the target.
    /// Reset to false on each SeekTo() entry. An earlier fallback at EOF does not set this flag.
    /// </summary>
    public bool LastSeekHitForwardDecodeCap => _lastSeekHitForwardDecodeCap;

    private void ThrowIfNotInitialized()
    {
        if (!_initialized)
        {
            throw new InvalidOperationException("FlashbackDecoder has not been initialized. Call Initialize() first.");
        }
    }

    private void ThrowIfNotOpen()
    {
        ThrowIfDisposed();
        if (!_isOpen)
        {
            throw new InvalidOperationException("No file is open. Call OpenFile() first.");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static void ThrowIfError(int errorCode, string operation)
    {
        if (errorCode >= 0)
        {
            return;
        }

        var message = GetErrorString(errorCode);
        Logger.Log($"FLASHBACK_DECODER_ERROR operation={operation} code={errorCode} msg='{message}'");
        throw new InvalidOperationException(
            $"FLASHBACK_DECODER_ERROR operation={operation} code={errorCode} msg='{message}'");
    }

    private static string GetErrorString(int errorCode)
    {
        var buffer = stackalloc byte[ffmpeg.AV_ERROR_MAX_STRING_SIZE];
        ffmpeg.av_strerror(errorCode, buffer, (ulong)ffmpeg.AV_ERROR_MAX_STRING_SIZE);
        return Marshal.PtrToStringAnsi((IntPtr)buffer) ?? $"unknown error {errorCode}";
    }

    private static InvalidOperationException CreateException(string message)
    {
        Logger.Log($"FLASHBACK_DECODER_ERROR {message}");
        return new InvalidOperationException($"FLASHBACK_DECODER_ERROR {message}");
    }

    private static int CalculateFrameBufferSize(int width, int height, bool isHdr)
    {
        ValidateVideoDimensions(width, height);
        var pixels = (long)width * height;
        var bytes = isHdr ? pixels * 3 : pixels + pixels / 2;
        if (bytes <= 0 || bytes > MaxDecodedVideoFrameBytes || bytes > int.MaxValue)
        {
            throw CreateException($"Invalid decoded video frame size: {bytes} bytes for {width}x{height} hdr={isHdr}.");
        }

        return (int)bytes;
    }

    private static void ValidateVideoDimensions(int width, int height)
    {
        if (width <= 0 ||
            height <= 0 ||
            width > MaxDecodedVideoDimension ||
            height > MaxDecodedVideoDimension ||
            (width & 1) != 0 ||
            (height & 1) != 0)
        {
            throw CreateException($"Invalid video dimensions: {width}x{height}.");
        }
    }

    private static bool TryValidateSoftwareVideoFrame(
        AVFrame* frame,
        AVPixelFormat format,
        int width,
        int height,
        bool isHdr,
        out string failure)
    {
        failure = string.Empty;
        if (frame == null)
        {
            failure = "frame_null";
            return false;
        }

        if (frame->width > 0 && frame->width != width)
        {
            failure = $"width_mismatch frame={frame->width} expected={width}";
            return false;
        }

        if (frame->height > 0 && frame->height != height)
        {
            failure = $"height_mismatch frame={frame->height} expected={height}";
            return false;
        }

        var targetFormat = isHdr ? AVPixelFormat.AV_PIX_FMT_P010LE : AVPixelFormat.AV_PIX_FMT_NV12;
        if (format == targetFormat)
        {
            // NV12/P010 luma and chroma planes share the same line size.
            var lineBytes = isHdr ? width * 2 : width;
            return TryValidatePlane(frame, 0, lineBytes, out failure) &&
                   TryValidatePlane(frame, 1, lineBytes, out failure);
        }

        if (!isHdr && IsConvertibleSdrPlanarFormat(format))
        {
            return TryValidatePlane(frame, 0, width, out failure) &&
                   TryValidatePlane(frame, 1, width / 2, out failure) &&
                   TryValidatePlane(frame, 2, width / 2, out failure);
        }

        if (isHdr && format == AVPixelFormat.AV_PIX_FMT_YUV420P10LE)
        {
            return TryValidatePlane(frame, 0, width * 2, out failure) &&
                   TryValidatePlane(frame, 1, width, out failure) &&
                   TryValidatePlane(frame, 2, width, out failure);
        }

        failure = $"unsupported_format:{format}";
        return false;
    }

    private static bool TryValidatePlane(AVFrame* frame, int planeIndex, int minLineSize, out string failure)
    {
        var plane = (uint)planeIndex;
        if (frame->data[plane] == null)
        {
            failure = $"plane_{planeIndex}_null";
            return false;
        }

        if (frame->linesize[plane] < minLineSize)
        {
            failure = $"plane_{planeIndex}_linesize:{frame->linesize[plane]}<{minLineSize}";
            return false;
        }

        failure = string.Empty;
        return true;
    }

    private static bool IsConvertibleSdrPlanarFormat(AVPixelFormat format)
        => format == AVPixelFormat.AV_PIX_FMT_YUV420P ||
           format == AVPixelFormat.AV_PIX_FMT_YUVJ420P;

    private static bool TryValidateD3D11VideoFrame(AVFrame* frame, int width, int height, out string failure)
    {
        failure = string.Empty;
        if (frame == null)
        {
            failure = "frame_null";
            return false;
        }

        if (frame->width > 0 && frame->width != width)
        {
            failure = $"width_mismatch frame={frame->width} expected={width}";
            return false;
        }

        if (frame->height > 0 && frame->height != height)
        {
            failure = $"height_mismatch frame={frame->height} expected={height}";
            return false;
        }

        if (frame->data[0] == null)
        {
            failure = "texture_null";
            return false;
        }

        var subresource = (long)frame->data[1];
        if (subresource < 0 || subresource > int.MaxValue)
        {
            failure = $"subresource_out_of_range:{subresource}";
            return false;
        }

        return true;
    }

    private static bool TryGetInputStreamCount(AVFormatContext* formatCtx, out int streamCount, out string failureMessage)
    {
        streamCount = 0;
        if (formatCtx == null)
        {
            failureMessage = "input context was not available.";
            return false;
        }

        var nativeStreamCount = formatCtx->nb_streams;
        if (nativeStreamCount == 0)
        {
            failureMessage = "input had no streams.";
            return false;
        }

        if (nativeStreamCount > MaxSupportedInputStreams)
        {
            failureMessage = $"input stream count {nativeStreamCount} exceeds supported maximum {MaxSupportedInputStreams}.";
            return false;
        }

        streamCount = (int)nativeStreamCount;
        failureMessage = string.Empty;
        return true;
    }

    private static bool IsValidStreamIndex(int streamIndex, int streamCount)
        => streamIndex >= 0 && streamIndex < streamCount;

    /// <summary>
    /// Opens a .ts or .mp4 file for decoding.
    /// </summary>
    public void OpenFile(string filePath, FlashbackPlaybackStreamHints? hints = null)
    {
        ThrowIfNotInitialized();
        ThrowIfDisposed();
        var openStartedAt = Stopwatch.GetTimestamp();

        if (_isOpen)
        {
            CloseFile();
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path is required.", nameof(filePath));
        }

        _currentFilePath = filePath;

        try
        {
            if (!System.IO.File.Exists(filePath))
            {
                Logger.Log($"FLASHBACK_DECODER_OPEN_FAIL reason=file_not_found path='{filePath}'");
                throw new System.IO.FileNotFoundException($"File not found: '{filePath}'", filePath);
            }

            // Open input
            AVFormatContext* formatCtx = null;
            ThrowIfError(
                ffmpeg.avformat_open_input(&formatCtx, filePath, null, null),
                "avformat_open_input");
            _formatCtx = formatCtx;
            _formatCtx->flags |= ffmpeg.AVFMT_FLAG_GENPTS;

            var hinted = hints.HasValue && TryApplyStreamHints(_formatCtx, hints.Value);
            _openHints = hinted ? hints : null;
            if (hinted)
            {
                // The writer described the streams, so the probe only parses container
                // headers: no probe decode, no frame-rate sampling, and no end-of-file
                // duration scan on a segment that is still growing.
                _formatCtx->probesize = HintedProbeSizeBytes;
                _formatCtx->max_analyze_duration = HintedAnalyzeDurationUs;
                _formatCtx->fps_probe_size = 0;
                _formatCtx->skip_estimate_duration_from_pts = 1;
            }
            else
            {
                // Rotated MPEG-TS segments can start mid-stream before the next IDR/SPS.
                // Use the same larger probe window as the exporter so playback can recover
                // dimensions and extradata from high-bitrate 4K120 flashback segments.
                _formatCtx->probesize = MaxMpegTsProbeSizeBytes;
                _formatCtx->max_analyze_duration = MaxMpegTsAnalyzeDurationUs;
            }

            var probeStartedAt = Stopwatch.GetTimestamp();
            FindInputStreamInfo(_formatCtx);
            var probeMs = Stopwatch.GetElapsedTime(probeStartedAt).TotalMilliseconds;
            if (!TryGetInputStreamCount(_formatCtx, out var streamCount, out var streamCountFailure))
            {
                throw CreateException(streamCountFailure);
            }

            _videoStreamIndex = ffmpeg.av_find_best_stream(
                _formatCtx, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
            if (!IsValidStreamIndex(_videoStreamIndex, streamCount))
            {
                throw CreateException("No video stream found in file.");
            }

            _audioStreamIndex = ffmpeg.av_find_best_stream(
                _formatCtx, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
            if (_audioStreamIndex >= 0 && !IsValidStreamIndex(_audioStreamIndex, streamCount))
            {
                Logger.Log($"FLASHBACK_DECODER_AUDIO_WARN reason=invalid_stream_index index={_audioStreamIndex} stream_count={streamCount}; audio disabled");
                _audioStreamIndex = -1;
            }

            var codecStartedAt = Stopwatch.GetTimestamp();
            InitializeVideoDecoder();
            _ptsOffset = ResolveOpenSegmentPtsOffset(filePath);

            if (_audioStreamIndex >= 0)
            {
                InitializeAudioDecoder();
            }

            // Allocate shared packet
            _packet = ffmpeg.av_packet_alloc();
            if (_packet == null)
            {
                throw CreateException("Failed to allocate AVPacket.");
            }

            _currentPosition = _ptsOffset;
            _isOpen = true;

            Logger.Log($"FLASHBACK_DECODER_OPEN path='{filePath}' " +
                       $"video={_videoWidth}x{_videoHeight} fps={_frameRate:F2} hdr={_isHdr} " +
                       $"hw_accel={((_isD3D11HwAccelerated ? "D3D11VA" : "Software"))} " +
                       $"audio={(_audioStreamIndex >= 0 ? "yes" : "no")} hinted={hinted} " +
                       $"pts_offset_ms={(long)_ptsOffset.TotalMilliseconds} " +
                       $"probe_ms={probeMs:F1} codec_ms={Stopwatch.GetElapsedTime(codecStartedAt).TotalMilliseconds:F1} total_ms={Stopwatch.GetElapsedTime(openStartedAt).TotalMilliseconds:F1}");
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_DECODER_OPEN_WARN path='{filePath}' type={ex.GetType().Name} msg='{ex.Message}'");
            CloseFileCore();
            throw;
        }
    }

    /// <summary>
    /// Pre-fills codec parameters the writer already knows so <see cref="FindInputStreamInfo"/>
    /// can skip probe decoding. Returns false when the file does not match the hints, in which
    /// case nothing is changed and the normal probe runs.
    /// </summary>
    private static bool TryApplyStreamHints(AVFormatContext* formatCtx, FlashbackPlaybackStreamHints hints)
    {
        if (hints.Width <= 0 || hints.Height <= 0 ||
            !TryGetInputStreamCount(formatCtx, out var streamCount, out _))
        {
            return false;
        }

        var expectedVideoCodec = ResolveHintedVideoCodecId(hints.CodecName);
        if (expectedVideoCodec == AVCodecID.AV_CODEC_ID_NONE)
        {
            return false;
        }

        for (var i = 0; i < streamCount; i++)
        {
            var codecPar = formatCtx->streams[i]->codecpar;
            if (codecPar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && codecPar->codec_id != expectedVideoCodec)
            {
                return false;
            }
        }

        var videoMatched = false;
        for (var i = 0; i < streamCount; i++)
        {
            var codecPar = formatCtx->streams[i]->codecpar;
            if (codecPar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
            {
                videoMatched = true;
                if (codecPar->width <= 0 || codecPar->height <= 0)
                {
                    codecPar->width = hints.Width;
                    codecPar->height = hints.Height;
                }

                if (codecPar->format == (int)AVPixelFormat.AV_PIX_FMT_NONE)
                {
                    codecPar->format = (int)(hints.IsP010
                        ? AVPixelFormat.AV_PIX_FMT_YUV420P10LE
                        : AVPixelFormat.AV_PIX_FMT_YUV420P);
                }
            }
            else if (codecPar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO &&
                     codecPar->codec_id == AVCodecID.AV_CODEC_ID_AAC &&
                     codecPar->sample_rate <= 0)
            {
                // The writer encodes 48 kHz stereo AAC. A segment can begin with seconds of
                // video before its first audio packet, so a header-only probe may not see
                // one; the ADTS headers correct these values if they ever differ.
                codecPar->sample_rate = OutputAudioSampleRate;
                codecPar->format = (int)AVSampleFormat.AV_SAMPLE_FMT_FLTP;
                ffmpeg.av_channel_layout_uninit(&codecPar->ch_layout);
                ffmpeg.av_channel_layout_default(&codecPar->ch_layout, OutputAudioChannels);
            }
        }

        return videoMatched;
    }

    private static AVCodecID ResolveHintedVideoCodecId(string? codecName)
    {
        if (string.IsNullOrWhiteSpace(codecName))
        {
            return AVCodecID.AV_CODEC_ID_NONE;
        }

        if (codecName.Contains("hevc", StringComparison.OrdinalIgnoreCase) ||
            codecName.Contains("265", StringComparison.OrdinalIgnoreCase))
        {
            return AVCodecID.AV_CODEC_ID_HEVC;
        }

        if (codecName.Contains("264", StringComparison.OrdinalIgnoreCase))
        {
            return AVCodecID.AV_CODEC_ID_H264;
        }

        if (codecName.Contains("av1", StringComparison.OrdinalIgnoreCase))
        {
            return AVCodecID.AV_CODEC_ID_AV1;
        }

        return AVCodecID.AV_CODEC_ID_NONE;
    }

    private static bool IsMpegTsPath(string? filePath)
        => string.Equals(System.IO.Path.GetExtension(filePath), ".ts", StringComparison.OrdinalIgnoreCase);

    private static void FindInputStreamInfo(AVFormatContext* formatCtx)
    {
        if (formatCtx->nb_streams == 0)
        {
            // Some demuxers discover their streams only while probing.
            ThrowIfError(ffmpeg.avformat_find_stream_info(formatCtx, null), "avformat_find_stream_info");
            return;
        }

        if (!TryGetInputStreamCount(formatCtx, out var streamCount, out var failure))
            throw CreateException(failure);

        var probeOptions = stackalloc AVDictionary*[streamCount];
        for (var i = 0; i < streamCount; i++)
            probeOptions[i] = null;

        try
        {
            for (var i = 0; i < streamCount; i++)
            {
                var codecPar = formatCtx->streams[i]->codecpar;
                var codecId = codecPar->codec_id;
                if ((codecId is AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_H264) &&
                    codecPar->width > 0 && codecPar->height > 0 &&
                    codecPar->format != (int)AVPixelFormat.AV_PIX_FMT_NONE)
                {
                    // Skip probe decoding only when the required video metadata is
                    // already known. H.264 can leave its pixel format unknown when
                    // every frame is skipped, even with dimensions in its headers.
                    // These options do not affect the separate playback decoder.
                    ThrowIfError(ffmpeg.av_dict_set(&probeOptions[i], "skip_frame", "all", 0), "av_dict_set(probe_skip_frame)");
                }
            }

            ThrowIfError(ffmpeg.avformat_find_stream_info(formatCtx, probeOptions), "avformat_find_stream_info");
        }
        finally
        {
            for (var i = 0; i < streamCount; i++)
                ffmpeg.av_dict_free(&probeOptions[i]);
        }
    }

    /// <summary>
    /// Advances a completed MPEG-TS input without draining the codecs. Delayed
    /// video frames and queued audio remain continuous across compatible segments.
    /// A rejected candidate leaves the current input untouched for drain/reopen.
    /// </summary>
    public bool TryContinueMpegTsSegment(string filePath, CancellationToken cancellationToken = default)
    {
        ThrowIfNotOpen();
        cancellationToken.ThrowIfCancellationRequested();
        if (_completedInputDrainStarted || _hasPendingVideoFrame || _stashedVideoPackets.Count > 0 ||
            !IsMpegTsPath(_currentFilePath) ||
            !IsMpegTsPath(filePath) ||
            _videoCodecCtx->codec_id is not (AVCodecID.AV_CODEC_ID_HEVC or AVCodecID.AV_CODEC_ID_H264))
        {
            Logger.Log($"FLASHBACK_DECODER_CONTINUE_SKIP drained={_completedInputDrainStarted} pending={_hasPendingVideoFrame} stashed={_stashedVideoPackets.Count} codec={_videoCodecCtx->codec_id}");
            return false;
        }

        var startedAt = Stopwatch.GetTimestamp();
        AVFormatContext* candidate = null;
        try
        {
            ThrowIfError(ffmpeg.avformat_open_input(&candidate, filePath, null, null), "avformat_open_input(continuation)");
            candidate->flags |= ffmpeg.AVFMT_FLAG_GENPTS;
            candidate->probesize = MaxMpegTsProbeSizeBytes;
            // Continuation needs matching codec headers, not a duration or frame-rate
            // estimate. Keep the ordinary full probe for a rejected candidate.
            candidate->max_analyze_duration = 100_000;
            candidate->skip_estimate_duration_from_pts = 1;
            candidate->fps_probe_size = 0;
            if (_openHints is { } continuationHints)
            {
                TryApplyStreamHints(candidate, continuationHints);
            }

            FindInputStreamInfo(candidate);
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetInputStreamCount(candidate, out var streamCount, out _) ||
                !IsValidStreamIndex(_videoStreamIndex, streamCount) ||
                candidate->nb_streams != _formatCtx->nb_streams)
                return false;

            for (var i = 0; i < streamCount; i++)
            {
                var current = _formatCtx->streams[i];
                var next = candidate->streams[i];
                if (current->time_base.num != next->time_base.num ||
                    current->time_base.den != next->time_base.den ||
                    !AreContinuationParametersCompatible(current->codecpar, next->codecpar))
                {
                    Logger.Log($"FLASHBACK_DECODER_CONTINUE_SKIP stream={i} current_codec={current->codecpar->codec_id} next_codec={next->codecpar->codec_id} current_format={current->codecpar->format} next_format={next->codecpar->format} current_profile={current->codecpar->profile} next_profile={next->codecpar->profile} current_extra={current->codecpar->extradata_size} next_extra={next->codecpar->extradata_size}");
                    return false;
                }
            }

            // Do not seek or flush: the new demuxer still owns its opening packets,
            // and the codecs still own the previous segment's delayed frames.
            var previous = _formatCtx;
            _formatCtx = candidate;
            candidate = null;
            ffmpeg.avformat_close_input(&previous);
            _currentFilePath = filePath;
            Logger.Log($"FLASHBACK_DECODER_CONTINUE path='{filePath}' elapsed_ms={Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F1}");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_DECODER_CONTINUE_WARN path='{filePath}' type={ex.GetType().Name} msg='{ex.Message}'");
            return false;
        }
        finally
        {
            if (candidate != null)
                ffmpeg.avformat_close_input(&candidate);
        }
    }

    private static bool AreContinuationParametersCompatible(AVCodecParameters* current, AVCodecParameters* next)
    {
        if (current == null || next == null ||
            current->codec_type != next->codec_type || current->codec_id != next->codec_id ||
            current->format != next->format || current->profile != next->profile ||
            current->width != next->width || current->height != next->height ||
            current->sample_rate != next->sample_rate ||
            ffmpeg.av_channel_layout_compare(&current->ch_layout, &next->ch_layout) != 0 ||
            current->extradata_size != next->extradata_size || current->extradata_size < 0)
            return false;

        return current->extradata_size == 0 ||
            (current->extradata != null && next->extradata != null &&
             new ReadOnlySpan<byte>(current->extradata, current->extradata_size)
                 .SequenceEqual(new ReadOnlySpan<byte>(next->extradata, next->extradata_size)));
    }

    /// <summary>
    /// Closes the currently open file and frees per-file decoder resources.
    /// The D3D11VA device context is NOT freed (persistent across files).
    /// </summary>
    public void CloseFile()
    {
        if (!_isOpen)
        {
            return;
        }

        var closedPath = _currentFilePath;
        CloseFileCore();
        Logger.Log($"FLASHBACK_DECODER_CLOSE path='{closedPath}'");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AudioChunkCallback = null;
        CloseFileCore();

        // Free persistent D3D11VA device context
        if (_d3d11HwDeviceCtx != null)
        {
            var h = _d3d11HwDeviceCtx;
            ffmpeg.av_buffer_unref(&h);
            _d3d11HwDeviceCtx = null;
        }

        Logger.Log("FLASHBACK_DECODER_DISPOSED");
    }

    private void CloseFileCore()
    {
        Logger.Log($"FLASHBACK_DECODER_CLOSE_CORE path='{_currentFilePath}' had_swr={_swrCtx != null} had_video={_videoCodecCtx != null} had_audio={_audioCodecCtx != null}");
        _isOpen = false;
        _completedInputDrainStarted = false;
        _suppressRecoverableSeekLogsForNextVideoFrame = false;
        _openHints = null;
        ReleaseStashedVideoPackets();

        // Clear any stashed pending frame (free held D3D11VA surface if present).
        ClearPendingVideoFrame("close_pending");

        // Free pinned handles used by the software decode path.
        for (var i = 0; i < VideoFrameBufferCount; i++)
        {
            if (_videoFrameHandles[i].IsAllocated)
            {
                _videoFrameHandles[i].Free();
            }

            if (_videoFrameBuffers[i] != null)
            {
                ArrayPool<byte>.Shared.Return(_videoFrameBuffers[i]!);
                _videoFrameBuffers[i] = null;
            }
        }

        if (_packet != null)
        {
            var pkt = _packet;
            ffmpeg.av_packet_free(&pkt);
            _packet = null;
        }

        if (_videoFrame != null)
        {
            var frame = _videoFrame;
            ffmpeg.av_frame_free(&frame);
            _videoFrame = null;
        }

        if (_audioFrame != null)
        {
            var frame = _audioFrame;
            ffmpeg.av_frame_free(&frame);
            _audioFrame = null;
        }

        // _d3d11HwDeviceCtx is persistent across files. _isD3D11HwAccelerated
        // is reset per file in InitializeVideoDecoder.
        if (_swrCtx != null)
        {
            ffmpeg.swr_convert(_swrCtx, null, 0, null, 0);
            var swr = _swrCtx;
            ffmpeg.swr_free(&swr);
            _swrCtx = null;
        }

        if (_videoCodecCtx != null)
        {
            var ctx = _videoCodecCtx;
            ffmpeg.avcodec_free_context(&ctx);
            _videoCodecCtx = null;
        }

        if (_audioCodecCtx != null)
        {
            var ctx = _audioCodecCtx;
            ffmpeg.avcodec_free_context(&ctx);
            _audioCodecCtx = null;
        }

        if (_formatCtx != null)
        {
            var fmt = _formatCtx;
            ffmpeg.avformat_close_input(&fmt);
            _formatCtx = null;
        }

        _videoStreamIndex = -1;
        _audioStreamIndex = -1;
        _videoWidth = 0;
        _videoHeight = 0;
        _isHdr = false;
        _frameRate = 0;
        _metadataFrameRate = 0;
        ResetPtsCalibration();
        _currentPosition = TimeSpan.Zero;
        _currentFilePath = null;
        _ptsOffset = TimeSpan.Zero;
        _needsConvert = false;
        _currentVideoBufferIndex = 0;
    }

    /// <summary>
    /// Frees the cloned AVFrame held by a D3D11VA <see cref="DecodedVideoFrame"/>,
    /// releasing the D3D11VA surface reference back to the decoder pool.
    /// Safe to call on software frames (no-op when <see cref="DecodedVideoFrame.HeldFrame"/> is zero).
    /// </summary>
    internal static void ReleaseHeldFrame(DecodedVideoFrame frame)
    {
        if (frame.HeldFrame != IntPtr.Zero)
        {
            var heldFrame = (AVFrame*)frame.HeldFrame;
            ffmpeg.av_frame_free(&heldFrame);
        }
    }

    private static void ReleaseHeldFrameBestEffort(DecodedVideoFrame frame, string operation)
    {
        try
        {
            ReleaseHeldFrame(frame);
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_DECODER_RELEASE_HELD_FRAME_WARN op={operation} type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private PlaybackDecodePhaseTimings _lastDecodePhaseTimings;

    public PlaybackDecodePhaseTimings LastDecodePhaseTimings => _lastDecodePhaseTimings;

    public readonly record struct PlaybackDecodePhaseTimings(
        double ReceiveMs,
        double FeedMs,
        double ReadMs,
        double SendMs,
        double AudioMs,
        double ConvertMs);

    /// <summary>
    /// Seeks so the next decoded frame is the keyframe at or before <paramref name="target"/>.
    /// Uses the writer's keyframe index when it covers the target (one byte seek, one IDR
    /// decode); otherwise backs off one GOP and decodes keyframes only, so no frame is
    /// decoded against missing references and no later IDR is shown in place of the target.
    /// The frame is stashed for the next <see cref="TryDecodeNextVideoFrame"/>.
    /// </summary>
    public bool SeekToKeyframe(TimeSpan target, CancellationToken cancellationToken = default)
    {
        ThrowIfNotOpen();
        cancellationToken.ThrowIfCancellationRequested();
        var seekStartedAt = Stopwatch.GetTimestamp();
        var isMpegTs = IsMpegTsPath(_currentFilePath);

        if (isMpegTs && TryLookupKeyframe(target, out var indexed))
        {
            if (TrySeekDemuxerToBytePosition(indexed, cancellationToken) &&
                TryDecodeKeyframeOnly(out var indexedFrame, cancellationToken))
            {
                if (indexedFrame.Pts <= target + OneFrameInterval())
                {
                    StashPendingVideoFrame(indexedFrame);
                    Logger.Log(
                        $"FLASHBACK_DECODER_SEEK_INDEXED target_ms={(long)target.TotalMilliseconds} " +
                        $"key_ms={(long)indexed.Pts.TotalMilliseconds} pos={indexed.BytePosition} " +
                        $"frame_ms={(long)indexedFrame.Pts.TotalMilliseconds} elapsed_ms={ElapsedMsSince(seekStartedAt):F1}");
                    return true;
                }

                // The bytes before the recorded position decoded to a later IDR; the index
                // entry is stale for this file. Fall back to the timestamp path.
                ReleaseHeldFrameBestEffort(indexedFrame, "seek_indexed_overshoot");
                Logger.Log(
                    $"FLASHBACK_DECODER_SEEK_INDEXED_MISS target_ms={(long)target.TotalMilliseconds} " +
                    $"key_ms={(long)indexed.Pts.TotalMilliseconds} frame_ms={(long)indexedFrame.Pts.TotalMilliseconds}");
            }
        }

        var seekStart = ResolveExactSeekStart(target, _currentFilePath);
        if (!SeekDemuxerToTimestamp(seekStart, cancellationToken))
        {
            return false;
        }

        if (!TryDecodeKeyframeOnly(out var keyframe, cancellationToken))
        {
            Logger.Log($"FLASHBACK_DECODER_SEEK_KEYFRAME_NONE target_ms={(long)target.TotalMilliseconds} start_ms={(long)seekStart.TotalMilliseconds}");
            return false;
        }

        if (isMpegTs && target - keyframe.Pts >= MpegTsNominalGop - OneFrameInterval())
        {
            // Backing off one GOP can land just before an earlier IDR. The next IDR may still
            // be at or before the target; prefer it when it is.
            if (TryDecodeKeyframeOnly(out var laterKeyframe, cancellationToken))
            {
                if (laterKeyframe.Pts <= target)
                {
                    ReleaseHeldFrameBestEffort(keyframe, "seek_keyframe_superseded");
                    keyframe = laterKeyframe;
                }
                else
                {
                    ReleaseHeldFrameBestEffort(laterKeyframe, "seek_keyframe_overshoot");
                }
            }
        }

        StashPendingVideoFrame(keyframe);
        Logger.Log(
            $"FLASHBACK_DECODER_SEEK_KEYFRAME target_ms={(long)target.TotalMilliseconds} " +
            $"start_ms={(long)seekStart.TotalMilliseconds} frame_ms={(long)keyframe.Pts.TotalMilliseconds} " +
            $"indexed=false elapsed_ms={ElapsedMsSince(seekStartedAt):F1}");
        return true;
    }

    /// <summary>
    /// Seeks to the keyframe at or before <paramref name="target"/> and decodes forward to the
    /// first frame at or after it. Intermediate frames are kept only as reference-counted
    /// decoder frames; the single frame that is presented is converted. At EOF or the
    /// forward-decode limit, keeps the best earlier frame when one was decoded.
    /// </summary>
    /// <returns>True when a usable frame was selected for the next decode call; false when seeking failed or no frame was obtained.</returns>
    /// <remarks>
    /// <see cref="CurrentPosition"/> reports the achieved PTS. Success does not require reaching the requested PTS.
    /// <see cref="LastSeekHitForwardDecodeCap"/> identifies a cap-limited result more than one frame interval behind the target.
    /// </remarks>
    public bool SeekTo(TimeSpan target, CancellationToken cancellationToken = default)
    {
        ThrowIfNotOpen();
        cancellationToken.ThrowIfCancellationRequested();
        _lastSeekHitForwardDecodeCap = false;
        var seekStartedAt = Stopwatch.GetTimestamp();

        if (!SeekToKeyframe(target, cancellationToken))
        {
            return false;
        }

        if (_pendingVideoFrame.Pts.Ticks >= target.Ticks)
        {
            return true;
        }

        // The keyframe is the best frame so far. Take it out of the pending slot so a
        // cancellation or failure below cannot leave it dangling.
        var bestFrame = _pendingVideoFrame;
        var hasBestFrame = true;
        _pendingVideoFrame = default;
        _hasPendingVideoFrame = false;
        AVFrame* bestRaw = null;
        var decoded = 0;
        try
        {
            for (; decoded < MaxExactSeekForwardFrames; decoded++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryReceiveRawVideoFrame(cancellationToken))
                {
                    break;
                }

                var pts = ResolveRawFramePts(_videoFrame);
                if (pts.Ticks >= target.Ticks)
                {
                    var targetFrame = ConvertAndOutputVideoFrame(_videoFrame, takeOwnership: false);
                    if (targetFrame.Width <= 0)
                    {
                        return false;
                    }

                    ReleaseSeekCandidates(ref bestFrame, ref hasBestFrame, ref bestRaw, "seek_replace_best");
                    StashPendingVideoFrame(targetFrame);
                    return true;
                }

                // Keep the closest frame as a reference-counted clone; converting it would be
                // wasted work unless the decode ends before the target.
                ReleaseSeekCandidates(ref bestFrame, ref hasBestFrame, ref bestRaw, "seek_best_superseded");
                bestRaw = ffmpeg.av_frame_clone(_videoFrame);
                ffmpeg.av_frame_unref(_videoFrame);
                if (bestRaw == null)
                {
                    Logger.Log("FLASHBACK_DECODER_SEEK_WARN reason=clone_failed");
                    return false;
                }
            }

            if (bestRaw != null)
            {
                var rawToConvert = bestRaw;
                bestRaw = null;
                var bestConverted = ConvertAndOutputVideoFrame(rawToConvert, takeOwnership: true);
                if (bestConverted.Width <= 0)
                {
                    return false;
                }

                bestFrame = bestConverted;
                hasBestFrame = true;
            }

            if (!hasBestFrame)
            {
                return false;
            }

            if (decoded >= MaxExactSeekForwardFrames)
            {
                var bestMs = (long)bestFrame.Pts.TotalMilliseconds;
                var targetMs = (long)target.TotalMilliseconds;
                var gapMs = targetMs - bestMs;
                var frameIntervalMs = _frameRate > 0.0 ? (long)(1000.0 / _frameRate) : 0L;
                if (gapMs > frameIntervalMs)
                {
                    _lastSeekHitForwardDecodeCap = true;
                    Interlocked.Increment(ref _seekToCapHits);
                    Logger.Log($"FLASHBACK_DECODER_SEEK_CAP_HIT target_ms={targetMs} best_ms={bestMs} gap_ms={gapMs} frames_decoded={decoded}");
                }
                else
                {
                    Logger.Log($"FLASHBACK_DECODER_SEEK_FRAME_LIMIT target_ms={targetMs} best_ms={bestMs} frames={decoded}");
                }
            }

            StashPendingVideoFrame(bestFrame);
            hasBestFrame = false;
            Logger.Log(
                $"FLASHBACK_DECODER_SEEK_EXACT_SHORT target_ms={(long)target.TotalMilliseconds} " +
                $"frame_ms={(long)bestFrame.Pts.TotalMilliseconds} frames_decoded={decoded} elapsed_ms={ElapsedMsSince(seekStartedAt):F1}");
            return true;
        }
        finally
        {
            ReleaseSeekCandidates(ref bestFrame, ref hasBestFrame, ref bestRaw, "seek_best_abandoned");
        }
    }

    private static void ReleaseSeekCandidates(
        ref DecodedVideoFrame bestFrame,
        ref bool hasBestFrame,
        ref AVFrame* bestRaw,
        string operation)
    {
        if (hasBestFrame)
        {
            ReleaseHeldFrameBestEffort(bestFrame, operation);
            bestFrame = default;
            hasBestFrame = false;
        }

        if (bestRaw != null)
        {
            var raw = bestRaw;
            ffmpeg.av_frame_free(&raw);
            bestRaw = null;
        }
    }

    /// <summary>
    /// Positions the demuxer at or before <paramref name="target"/> and flushes decoder state.
    /// Packet-granular: an MPEG-TS binary seek lands on whatever packet precedes the timestamp.
    /// </summary>
    private bool SeekDemuxerToTimestamp(TimeSpan target, CancellationToken cancellationToken)
    {
        var fileTarget = target > _ptsOffset ? target - _ptsOffset : TimeSpan.Zero;
        var streamTimestamp = ToStreamTimestamp(fileTarget, _videoTimeBase);
        var result = ffmpeg.av_seek_frame(
            _formatCtx, _videoStreamIndex, streamTimestamp, ffmpeg.AVSEEK_FLAG_BACKWARD);
        cancellationToken.ThrowIfCancellationRequested();

        if (result < 0)
        {
            var streamSeekResult = result;
            var timestampUs = ToAvTimeBaseTimestamp(fileTarget);
            result = ffmpeg.av_seek_frame(
                _formatCtx, -1, timestampUs, ffmpeg.AVSEEK_FLAG_BACKWARD);
            cancellationToken.ThrowIfCancellationRequested();

            if (result < 0)
            {
                Logger.Log(
                    $"FLASHBACK_DECODER_SEEK_WARN keyframe_seek_failed code={result} " +
                    $"stream_code={streamSeekResult} target_ms={(long)target.TotalMilliseconds} file_target_ms={(long)fileTarget.TotalMilliseconds} stream_ts={streamTimestamp}");
                return false;
            }

            Logger.Log(
                $"FLASHBACK_DECODER_SEEK_FALLBACK_OK target_ms={(long)target.TotalMilliseconds} " +
                $"file_target_ms={(long)fileTarget.TotalMilliseconds} stream_ts={streamTimestamp} us_ts={timestampUs}");
        }

        ResetDecodeStateAfterSeek();
        Logger.Log(
            $"FLASHBACK_DECODER_SEEK_OK target_ms={(long)target.TotalMilliseconds} " +
            $"file_target_ms={(long)fileTarget.TotalMilliseconds} stream_index={_videoStreamIndex} stream_ts={streamTimestamp}");
        return true;
    }

    private bool TrySeekDemuxerToBytePosition(FlashbackKeyframeLocation key, CancellationToken cancellationToken)
    {
        var result = ffmpeg.av_seek_frame(_formatCtx, -1, key.BytePosition, ffmpeg.AVSEEK_FLAG_BYTE);
        cancellationToken.ThrowIfCancellationRequested();
        if (result < 0)
        {
            Logger.Log($"FLASHBACK_DECODER_SEEK_BYTE_WARN code={result} key_ms={(long)key.Pts.TotalMilliseconds} pos={key.BytePosition}");
            return false;
        }

        ResetDecodeStateAfterSeek();
        return true;
    }

    private void ResetDecodeStateAfterSeek()
    {
        _completedInputDrainStarted = false;
        if (_videoCodecCtx != null)
        {
            ffmpeg.avcodec_flush_buffers(_videoCodecCtx);
        }

        if (_audioCodecCtx != null)
        {
            ffmpeg.avcodec_flush_buffers(_audioCodecCtx);
        }

        ReleaseStashedVideoPackets();
        ClearPendingVideoFrame("seek_pending");
        ResetPtsCalibration();
        _suppressRecoverableSeekLogsForNextVideoFrame = true;
    }

    private void ResetPtsCalibration()
    {
        _ptsCalibrationCount = 0;
        _firstCalibrationPtsTicks = 0;
        _lastCalibrationPtsTicks = 0;
    }

    private void ClearPendingVideoFrame(string operation)
    {
        if (_hasPendingVideoFrame)
        {
            ReleaseHeldFrameBestEffort(_pendingVideoFrame, operation);
            _pendingVideoFrame = default;
            _hasPendingVideoFrame = false;
        }
    }

    private void StashPendingVideoFrame(DecodedVideoFrame frame)
    {
        ClearPendingVideoFrame("pending_replaced");
        // Seek paths (SeekToKeyframe / SeekTo) convert one or more non-contiguous frames
        // before stashing the landed frame; reset PTS calibration here so the intra-GOP
        // jump never contaminates the consecutive playback calibration window.
        ResetPtsCalibration();
        _pendingVideoFrame = frame;
        _hasPendingVideoFrame = true;
        _currentPosition = frame.Pts;
    }

    /// <summary>
    /// Decodes with non-keyframes discarded at the slice header, so the next output frame is an
    /// IDR and no frame is reconstructed from missing references.
    /// </summary>
    /// <summary>
    /// Decodes forward to the first keyframe after a demuxer seek. Without frame threading
    /// (the D3D11VA path) the decoder is told to discard non-key input, so the keyframe costs
    /// one decode. A frame-threaded software decoder submits packets ahead of the frame being
    /// received: a skip_frame change there would also discard the frames right after the
    /// keyframe, and a keyframe with reorder delay would never leave the decoder. That path
    /// decodes normally and drops frames until the first keyframe.
    /// </summary>
    private bool TryDecodeKeyframeOnly(out DecodedVideoFrame frame, CancellationToken cancellationToken)
    {
        if ((_videoCodecCtx->active_thread_type & ffmpeg.FF_THREAD_FRAME) != 0)
        {
            return TryDecodeDroppingUntilKeyframe(out frame, cancellationToken);
        }

        var previous = _videoCodecCtx->skip_frame;
        _videoCodecCtx->skip_frame = AVDiscard.AVDISCARD_NONKEY;
        try
        {
            return TryDecodeNextVideoFrame(out frame, cancellationToken);
        }
        finally
        {
            _videoCodecCtx->skip_frame = previous;
        }
    }

    private bool TryDecodeDroppingUntilKeyframe(out DecodedVideoFrame frame, CancellationToken cancellationToken)
    {
        frame = default;
        if (_hasPendingVideoFrame)
        {
            ClearPendingVideoFrame("keyframe_search");
        }

        for (var dropped = 0; dropped < MaxExactSeekForwardFrames; dropped++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReceiveRawVideoFrame(cancellationToken))
            {
                return false;
            }

            if ((_videoFrame->flags & ffmpeg.AV_FRAME_FLAG_KEY) != 0)
            {
                frame = ConvertAndOutputVideoFrame(_videoFrame, takeOwnership: false);
                return frame.Width > 0;
            }

            ffmpeg.av_frame_unref(_videoFrame);
        }

        return false;
    }

    private bool TryLookupKeyframe(TimeSpan target, out FlashbackKeyframeLocation key)
    {
        key = default;
        var lookup = KeyframeLookup;
        var path = _currentFilePath;
        if (lookup == null || path == null)
        {
            return false;
        }

        try
        {
            if (lookup(path, target) is { } found && found.Pts <= target && found.BytePosition >= 0)
            {
                key = found;
                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_DECODER_KEYFRAME_LOOKUP_WARN type={ex.GetType().Name} msg='{ex.Message}'");
        }

        return false;
    }

    private TimeSpan OneFrameInterval()
        => _frameRate > 1.0 ? TimeSpan.FromSeconds(1.0 / _frameRate) : TimeSpan.FromMilliseconds(16.7);

    private void ReleaseStashedVideoPackets()
    {
        while (_stashedVideoPackets.Count > 0)
        {
            var packet = (AVPacket*)_stashedVideoPackets.Dequeue();
            ffmpeg.av_packet_free(&packet);
        }
    }

    /// <summary>
    /// Reads packets forward from the current position, decoding and delivering audio while
    /// stashing the video packets it passes, until <paramref name="shouldStop"/> returns true,
    /// the stash is full, or the input ends. Stashed packets are fed to the video decoder
    /// before the demuxer is read again, so playback continues from exactly where it was:
    /// no video is decoded to prime audio and nothing has to be rewound.
    /// </summary>
    public FlashbackAudioPrebufferStop PrebufferAudio(
        Func<bool> shouldStop,
        int maxStashedVideoPackets,
        CancellationToken cancellationToken,
        out int stashedVideoPackets)
    {
        ThrowIfNotOpen();
        ArgumentNullException.ThrowIfNull(shouldStop);
        stashedVideoPackets = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (shouldStop())
            {
                return FlashbackAudioPrebufferStop.Satisfied;
            }

            if (_stashedVideoPackets.Count >= maxStashedVideoPackets)
            {
                return FlashbackAudioPrebufferStop.StashFull;
            }

            ffmpeg.av_packet_unref(_packet);
            var readResult = ffmpeg.av_read_frame(_formatCtx, _packet);
            if (readResult < 0)
            {
                if (_formatCtx->pb != null)
                    _formatCtx->pb->eof_reached = 0;
                return FlashbackAudioPrebufferStop.EndOfInput;
            }

            try
            {
                if (_packet->stream_index == _videoStreamIndex)
                {
                    var clone = ffmpeg.av_packet_clone(_packet);
                    if (clone == null)
                    {
                        Logger.Log("FLASHBACK_DECODER_PREBUFFER_WARN reason=packet_clone_failed");
                        return FlashbackAudioPrebufferStop.PacketCloneFailed;
                    }

                    _stashedVideoPackets.Enqueue((IntPtr)clone);
                    stashedVideoPackets++;
                }
                else if (_packet->stream_index == _audioStreamIndex && _audioCodecCtx != null)
                {
                    DecodeAndDeliverAudioPacket(_packet);
                }
            }
            finally
            {
                ffmpeg.av_packet_unref(_packet);
            }
        }
    }

    /// <summary>
    /// Decodes the next video frame.
    /// For D3D11VA: returns a <see cref="DecodedVideoFrame"/> with <see cref="DecodedVideoFrame.IsD3D11Texture"/> = true.
    /// For software: returns raw NV12/P010 data in <see cref="DecodedVideoFrame.Data"/>.
    /// </summary>
    public bool TryDecodeNextVideoFrame(out DecodedVideoFrame frame, CancellationToken cancellationToken = default)
    {
        frame = default;
        ThrowIfNotOpen();
        cancellationToken.ThrowIfCancellationRequested();
        _lastDecodePhaseTimings = default;

        // Return stashed frame from a seek before decoding new ones.
        if (_hasPendingVideoFrame)
        {
            frame = _pendingVideoFrame;
            _pendingVideoFrame = default;
            _hasPendingVideoFrame = false;
            return true;
        }

        using var recoverableSeekLogScope = BeginRecoverableSeekLogSuppressionIfNeeded();

        if (!TryReceiveRawVideoFrame(cancellationToken))
        {
            return false;
        }

        var convertStart = Stopwatch.GetTimestamp();
        frame = ConvertAndOutputVideoFrame(_videoFrame, takeOwnership: false);
        AddLastDecodeConvertMs(ElapsedMsSince(convertStart));
        return frame.Width > 0; // a clone failure is treated as a decode failure
    }

    /// <summary>
    /// Receives the next decoded frame into the reusable decoder frame without converting
    /// it, feeding packets as needed. False means EOF (temporary at the live edge) or an error.
    /// </summary>
    private bool TryReceiveRawVideoFrame(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // First try to receive a frame from the decoder (may have buffered frames).
            var receiveStart = Stopwatch.GetTimestamp();
            var receiveResult = ffmpeg.avcodec_receive_frame(_videoCodecCtx, _videoFrame);
            AddLastDecodeReceiveMs(ElapsedMsSince(receiveStart));
            if (receiveResult == 0)
            {
                return true;
            }

            if (receiveResult == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                // Decoder needs more packets.
                var feedStart = Stopwatch.GetTimestamp();
                if (!FeedNextVideoPacket(cancellationToken))
                {
                    // Temporary EOF on a growing segment: do not enter drain mode.
                    // The encoder is still appending; drain mode is permanent and
                    // would prevent decoding any future frames.
                    AddLastDecodeFeedMs(ElapsedMsSince(feedStart));
                    return false;
                }

                AddLastDecodeFeedMs(ElapsedMsSince(feedStart));
                continue;
            }

            if (receiveResult == ffmpeg.AVERROR_EOF)
            {
                // Decoder was previously drained; reset so it can accept new packets.
                ffmpeg.avcodec_flush_buffers(_videoCodecCtx);
                return false;
            }

            // Unexpected error.
            Logger.Log($"FLASHBACK_DECODER_VIDEO_ERROR receive_frame code={receiveResult}");
            return false;
        }
    }

    public bool BeginCompletedInputDrain(CancellationToken cancellationToken = default)
    {
        ThrowIfNotOpen();
        cancellationToken.ThrowIfCancellationRequested();
        if (_completedInputDrainStarted)
            return false;

        // Only the controller can establish that a file has finished growing.
        // Frame-threaded decoding retains its last frames until explicit EOF.
        ThrowIfError(ffmpeg.avcodec_send_packet(_videoCodecCtx, null), "avcodec_send_packet(completed_input)");
        _completedInputDrainStarted = true;
        return true;
    }

    /// <summary>
    /// Where a timestamp seek without a keyframe index starts. MPEG-TS has no index, so the
    /// binary seek lands on the packet before the timestamp; backing off one GOP plus a margin
    /// guarantees the IDR at or before the target is reached by a keyframe-only decode.
    /// </summary>
    private static TimeSpan ResolveExactSeekStart(TimeSpan target, string? filePath)
    {
        if (!IsMpegTsPath(filePath))
            return target;

        return target > MpegTsKeyframeSeekBackoff ? target - MpegTsKeyframeSeekBackoff : TimeSpan.Zero;
    }

    /// <summary>
    /// Reads packets until a video packet is sent to the decoder.
    /// Audio packets are decoded inline via AudioChunkCallback.
    /// </summary>
    private bool FeedNextVideoPacket(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_stashedVideoPackets.Count > 0)
            {
                // Packets read ahead while priming audio come before anything new from the demuxer.
                var stashed = (AVPacket*)_stashedVideoPackets.Dequeue();
                var stashedSendStart = Stopwatch.GetTimestamp();
                var stashedSendResult = ffmpeg.avcodec_send_packet(_videoCodecCtx, stashed);
                AddLastDecodeSendMs(ElapsedMsSince(stashedSendStart));
                ffmpeg.av_packet_free(&stashed);
                if (stashedSendResult < 0 && stashedSendResult != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    Logger.Log($"FLASHBACK_DECODER_VIDEO_WARN send_packet(stashed) code={stashedSendResult}");
                    continue;
                }

                return true;
            }

            ffmpeg.av_packet_unref(_packet);
            var readStart = Stopwatch.GetTimestamp();
            var readResult = ffmpeg.av_read_frame(_formatCtx, _packet);
            AddLastDecodeReadMs(ElapsedMsSince(readStart));
            if (readResult < 0)
            {
                // Clear AVIO EOF flag so subsequent reads can see newly appended data.
                // Without this, C stdio's fread EOF is cached and av_read_frame keeps
                // returning EOF even after the encoder writes more to the file.
                if (_formatCtx->pb != null)
                    _formatCtx->pb->eof_reached = 0;
                return false;
            }

            if (_packet->stream_index == _videoStreamIndex)
            {
                var sendStart = Stopwatch.GetTimestamp();
                var sendResult = ffmpeg.avcodec_send_packet(_videoCodecCtx, _packet);
                AddLastDecodeSendMs(ElapsedMsSince(sendStart));
                ffmpeg.av_packet_unref(_packet);
                if (sendResult < 0 && sendResult != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    Logger.Log($"FLASHBACK_DECODER_VIDEO_WARN send_packet code={sendResult}");
                    continue;
                }

                return true;
            }

            // Decode audio inline; keeps A/V naturally interleaved.
            try
            {
                if (_packet->stream_index == _audioStreamIndex && _audioCodecCtx != null)
                {
                    var audioStart = Stopwatch.GetTimestamp();
                    DecodeAndDeliverAudioPacket(_packet);
                    AddLastDecodeAudioMs(ElapsedMsSince(audioStart));
                }
            }
            finally
            {
                ffmpeg.av_packet_unref(_packet);
            }
        }
    }

    private void InitializeAudioDecoder()
    {
        var audioStream = _formatCtx->streams[_audioStreamIndex];
        _audioTimeBase = audioStream->time_base;

        var codecPar = audioStream->codecpar;

        var codec = ffmpeg.avcodec_find_decoder(codecPar->codec_id);
        if (codec == null)
        {
            Logger.Log($"FLASHBACK_DECODER_AUDIO_WARN no decoder for codec_id={codecPar->codec_id}, audio disabled");
            _audioStreamIndex = -1;
            return;
        }

        _audioCodecCtx = ffmpeg.avcodec_alloc_context3(codec);
        if (_audioCodecCtx == null)
        {
            throw CreateException("Failed to allocate audio codec context.");
        }

        ThrowIfError(
            ffmpeg.avcodec_parameters_to_context(_audioCodecCtx, codecPar),
            "avcodec_parameters_to_context(audio)");

        ThrowIfError(
            ffmpeg.avcodec_open2(_audioCodecCtx, codec, null),
            "avcodec_open2(audio)");

        _audioFrame = ffmpeg.av_frame_alloc();
        if (_audioFrame == null)
        {
            throw CreateException("Failed to allocate audio frame.");
        }

        InitializeAudioResampler();

        var audioCodecName = codec->name != null ? Marshal.PtrToStringAnsi((IntPtr)codec->name) : "?";
        Logger.Log($"FLASHBACK_DECODER_AUDIO codec={audioCodecName} " +
                   $"sample_rate={_audioCodecCtx->sample_rate} sample_fmt={_audioCodecCtx->sample_fmt} " +
                   $"channels={_audioCodecCtx->ch_layout.nb_channels}");
    }

    private void InitializeAudioResampler()
    {
        AVChannelLayout outputLayout = default;
        ffmpeg.av_channel_layout_default(&outputLayout, OutputAudioChannels);

        var swrCtx = _swrCtx;

        try
        {
            var result = ffmpeg.swr_alloc_set_opts2(
                &swrCtx,
                &outputLayout,
                AVSampleFormat.AV_SAMPLE_FMT_FLT,
                OutputAudioSampleRate,
                &_audioCodecCtx->ch_layout,
                _audioCodecCtx->sample_fmt,
                _audioCodecCtx->sample_rate,
                0,
                null);
            _swrCtx = swrCtx;
            ThrowIfError(result, "swr_alloc_set_opts2(decode)");

            if (_swrCtx == null)
            {
                throw CreateException("Failed to allocate audio resampler.");
            }

            ThrowIfError(ffmpeg.swr_init(_swrCtx), "swr_init(decode)");
        }
        finally
        {
            ffmpeg.av_channel_layout_uninit(&outputLayout);
        }
    }

    /// <summary>
    /// Sends an audio packet to the decoder and delivers any resulting chunks
    /// via <see cref="AudioChunkCallback"/>. If no callback is set, audio is
    /// silently decoded so audio and video codec state advance together.
    /// </summary>
    private void DecodeAndDeliverAudioPacket(AVPacket* packet)
    {
        var sendResult = ffmpeg.avcodec_send_packet(_audioCodecCtx, packet);
        if (sendResult < 0 && sendResult != ffmpeg.AVERROR(ffmpeg.EAGAIN))
        {
            return;
        }

        while (ffmpeg.avcodec_receive_frame(_audioCodecCtx, _audioFrame) == 0)
        {
            var callback = AudioChunkCallback;
            if (callback == null)
            {
                ffmpeg.av_frame_unref(_audioFrame);
                continue; // Codec advanced, but no delivery during seek/scrub
            }

            var chunk = ConvertAndOutputAudioFrame();
            if (chunk.ValidLength > 0)
            {
                try
                {
                    callback(chunk);
                }
                catch (Exception ex)
                {
                    Logger.Log($"FLASHBACK_DECODE_AUDIO_CALLBACK_FAIL type={ex.GetType().Name} msg={ex.Message}");
                    if (chunk.Samples != null)
                    {
                        ArrayPool<byte>.Shared.Return(chunk.Samples);
                    }
                }
            }
            else if (chunk.Samples != null && chunk.Samples.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(chunk.Samples);
            }
        }
    }

    private DecodedAudioChunk ConvertAndOutputAudioFrame()
    {
        var inputSamples = _audioFrame->nb_samples;
        var pts = ApplyPtsOffset(DecodePtsToTimeSpan(ResolveBestEffortFrameTimestamp(_audioFrame), _audioTimeBase));
        byte[]? result = null;
        var returnResultToPool = true;

        try
        {
            if (inputSamples <= 0)
            {
                return new DecodedAudioChunk { Samples = Array.Empty<byte>(), ValidLength = 0, Pts = pts };
            }

            var maxOutputSamples = ffmpeg.swr_get_out_samples(_swrCtx, inputSamples);
            if (maxOutputSamples < 0)
            {
                maxOutputSamples = ToBoundedAudioSampleCount((long)inputSamples * 2);
            }

            if (!TryCalculateAudioBufferBytes(maxOutputSamples, out var outputBytesNeeded))
            {
                Logger.Log($"FLASHBACK_DECODER_AUDIO_WARN reason=invalid_output_size input_samples={inputSamples} max_output_samples={maxOutputSamples}");
                return new DecodedAudioChunk { Samples = Array.Empty<byte>(), ValidLength = 0, Pts = pts };
            }

            result = ArrayPool<byte>.Shared.Rent(outputBytesNeeded);

            int outputSamplesProduced;
            fixed (byte* outputPtr = result)
            {
                var outputPlanes = stackalloc byte*[1];
                outputPlanes[0] = outputPtr;

                outputSamplesProduced = ffmpeg.swr_convert(
                    _swrCtx,
                    outputPlanes, maxOutputSamples,
                    _audioFrame->extended_data, inputSamples);
            }

            if (outputSamplesProduced <= 0)
            {
                return new DecodedAudioChunk { Samples = Array.Empty<byte>(), ValidLength = 0, Pts = pts };
            }

            if (!TryCalculateAudioBufferBytes(outputSamplesProduced, out var validBytes) || validBytes > result.Length)
            {
                Logger.Log($"FLASHBACK_DECODER_AUDIO_WARN reason=invalid_converted_size output_samples={outputSamplesProduced} buffer_bytes={result.Length}");
                return new DecodedAudioChunk { Samples = Array.Empty<byte>(), ValidLength = 0, Pts = pts };
            }

            returnResultToPool = false;
            return new DecodedAudioChunk
            {
                Samples = result,
                ValidLength = validBytes,
                Pts = pts
            };
        }
        finally
        {
            ffmpeg.av_frame_unref(_audioFrame);
            if (returnResultToPool && result is { Length: > 0 })
            {
                ArrayPool<byte>.Shared.Return(result);
            }
        }
    }

    private static int ToBoundedAudioSampleCount(long sampleCount)
    {
        var maxSamples = MaxDecodedAudioFrameBytes / (OutputAudioChannels * sizeof(float));
        if (sampleCount <= 0)
        {
            return 0;
        }

        if (sampleCount > maxSamples)
        {
            return maxSamples;
        }

        return (int)sampleCount;
    }

    private static bool TryCalculateAudioBufferBytes(int sampleCount, out int bytes)
    {
        bytes = 0;
        if (sampleCount <= 0)
        {
            return false;
        }

        var calculated = (long)sampleCount * OutputAudioChannels * sizeof(float);
        if (calculated <= 0 || calculated > MaxDecodedAudioFrameBytes || calculated > int.MaxValue)
        {
            return false;
        }

        bytes = (int)calculated;
        return true;
    }

    private void AddLastDecodeReceiveMs(double elapsedMs)
        => _lastDecodePhaseTimings = _lastDecodePhaseTimings with { ReceiveMs = _lastDecodePhaseTimings.ReceiveMs + elapsedMs };

    private void AddLastDecodeFeedMs(double elapsedMs)
        => _lastDecodePhaseTimings = _lastDecodePhaseTimings with { FeedMs = _lastDecodePhaseTimings.FeedMs + elapsedMs };

    private void AddLastDecodeReadMs(double elapsedMs)
        => _lastDecodePhaseTimings = _lastDecodePhaseTimings with { ReadMs = _lastDecodePhaseTimings.ReadMs + elapsedMs };

    private void AddLastDecodeSendMs(double elapsedMs)
        => _lastDecodePhaseTimings = _lastDecodePhaseTimings with { SendMs = _lastDecodePhaseTimings.SendMs + elapsedMs };

    private void AddLastDecodeAudioMs(double elapsedMs)
        => _lastDecodePhaseTimings = _lastDecodePhaseTimings with { AudioMs = _lastDecodePhaseTimings.AudioMs + elapsedMs };

    private void AddLastDecodeConvertMs(double elapsedMs)
        => _lastDecodePhaseTimings = _lastDecodePhaseTimings with { ConvertMs = _lastDecodePhaseTimings.ConvertMs + elapsedMs };

    private static double ElapsedMsSince(long startTimestamp)
        => (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;

    private IDisposable? BeginRecoverableSeekLogSuppressionIfNeeded()
    {
        if (!_suppressRecoverableSeekLogsForNextVideoFrame)
        {
            return null;
        }

        _suppressRecoverableSeekLogsForNextVideoFrame = false;
        return LibAvEncoder.SuppressRecoverableSeekFfmpegLogs();
    }

    private static long ToAvTimeBaseTimestamp(TimeSpan value)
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

    private static long ToStreamTimestamp(TimeSpan value, AVRational timeBase)
    {
        if (value <= TimeSpan.Zero || timeBase.num <= 0 || timeBase.den <= 0)
        {
            return 0;
        }

        var timestamp = value.TotalSeconds * timeBase.den / timeBase.num;
        if (!double.IsFinite(timestamp) || timestamp >= long.MaxValue)
        {
            return long.MaxValue;
        }

        return (long)timestamp;
    }

    // get_format callback: tells the decoder to use D3D11VA when available.
    // Must be stored as a field to prevent GC collection while the decoder is alive.
    private static readonly AVCodecContext_get_format GetFormatD3D11Callback = GetFormatD3D11;

    /// <summary>
    /// Initializes the decoder with D3D11 device pointers for GPU-direct decode.
    /// Must be called before <see cref="OpenFile"/>.
    /// </summary>
    public void Initialize(IntPtr d3dDevicePtr, IntPtr d3dContextPtr)
    {
        ThrowIfDisposed();

        if (_initialized)
        {
            return;
        }

        FfmpegRuntimeInit.EnsureInitialized(requireNativeRuntime: true);

        // Create persistent D3D11VA hw device context (reused across all file opens)
        if (d3dDevicePtr != IntPtr.Zero && d3dContextPtr != IntPtr.Zero)
        {
            AVBufferRef* hwDeviceCtx = null;
            try
            {
                hwDeviceCtx = ffmpeg.av_hwdevice_ctx_alloc(AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA);
                if (hwDeviceCtx != null)
                {
                    var hwCtx = (AVHWDeviceContext*)hwDeviceCtx->data;
                    var d3d11vaCtx = (AVD3D11VADeviceContext*)hwCtx->hwctx;
                    FfmpegD3D11Ownership.TransferBorrowedReferences(
                        d3d11vaCtx,
                        d3dDevicePtr,
                        d3dContextPtr);

                    var initResult = ffmpeg.av_hwdevice_ctx_init(hwDeviceCtx);
                    if (initResult >= 0)
                    {
                        _d3d11HwDeviceCtx = hwDeviceCtx;
                        hwDeviceCtx = null;
                        Logger.Log($"FLASHBACK_DECODER_INIT d3d11va=true device=0x{d3dDevicePtr:X}");
                    }
                    else
                    {
                        Logger.Log($"FLASHBACK_DECODER_INIT d3d11va=false reason=init_fail code={initResult}");
                    }
                }
                else
                {
                    Logger.Log("FLASHBACK_DECODER_INIT d3d11va=false reason=alloc_fail");
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"FLASHBACK_DECODER_INIT d3d11va=false reason=exception type={ex.GetType().Name} msg='{ex.Message}'");
            }
            finally
            {
                if (hwDeviceCtx != null)
                {
                    ffmpeg.av_buffer_unref(&hwDeviceCtx);
                }
            }
        }
        else
        {
            Logger.Log("FLASHBACK_DECODER_INIT d3d11va=false reason=no_device");
        }

        _initialized = true;
    }

    private static AVPixelFormat GetFormatD3D11(AVCodecContext* ctx, AVPixelFormat* fmt)
    {
        for (var p = fmt; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
        {
            if (*p == AVPixelFormat.AV_PIX_FMT_D3D11)
                return AVPixelFormat.AV_PIX_FMT_D3D11;
        }

        var offered = new StringBuilder();
        for (var p = fmt; *p != AVPixelFormat.AV_PIX_FMT_NONE; p++)
        {
            if (offered.Length > 0) offered.Append(',');
            offered.Append((int)*p);
        }

        Logger.Log($"FLASHBACK_DECODER_D3D11VA_NOT_OFFERED formats=[{offered}] fallback={(int)*fmt}");
        return *fmt;
    }

    /// <summary>
    /// Attempts to initialize a D3D11VA hardware decoder using the persistent device context.
    /// Returns true on success. Output textures live on the same D3D11 device as the renderer.
    /// </summary>
    private bool TryInitializeD3D11VADecoder(AVCodecParameters* codecPar)
    {
        if (_d3d11HwDeviceCtx == null)
            return false;

        if (codecPar->codec_id != AVCodecID.AV_CODEC_ID_H264 &&
            codecPar->codec_id != AVCodecID.AV_CODEC_ID_HEVC &&
            codecPar->codec_id != AVCodecID.AV_CODEC_ID_AV1)
        {
            return false;
        }

        var codec = FindD3D11VADecoder(codecPar->codec_id, out var codecName);
        if (codec == null)
        {
            Logger.Log($"FLASHBACK_DECODER_D3D11VA_SKIP reason=no_d3d11_device_ctx_decoder id={codecPar->codec_id}");
            return false;
        }

        AVCodecContext* decoderCtx = null;

        try
        {
            decoderCtx = ffmpeg.avcodec_alloc_context3(codec);
            if (decoderCtx == null)
            {
                Logger.Log("FLASHBACK_DECODER_D3D11VA_SKIP reason=alloc_context_fail");
                return false;
            }

            var paramsResult = ffmpeg.avcodec_parameters_to_context(decoderCtx, codecPar);
            if (paramsResult < 0)
            {
                Logger.Log($"FLASHBACK_DECODER_D3D11VA_SKIP reason=params_to_ctx_fail code={paramsResult}");
                goto cleanup;
            }

            // D3D11VA is activated by attaching the device context and selecting
            // AV_PIX_FMT_D3D11 from get_format during avcodec_open2.
            decoderCtx->hw_device_ctx = ffmpeg.av_buffer_ref(_d3d11HwDeviceCtx);
            if (decoderCtx->hw_device_ctx == null)
            {
                Logger.Log("FLASHBACK_DECODER_D3D11VA_SKIP reason=hw_device_ref_fail");
                goto cleanup;
            }

            decoderCtx->get_format = GetFormatD3D11Callback;
            // Playback retains a bounded read-ahead queue plus the last submitted
            // frame. Reserve those surfaces in addition to the codec's own pool.
            decoderCtx->extra_hw_frames = MaxRetainedHardwareFrames + 4;

            var openResult = ffmpeg.avcodec_open2(decoderCtx, codec, null);
            if (openResult < 0)
            {
                Logger.Log($"FLASHBACK_DECODER_D3D11VA_SKIP reason=open_fail code={openResult} codec={codecName}");
                goto cleanup;
            }

            _videoCodecCtx = decoderCtx;
            _isD3D11HwAccelerated = true;
            _needsConvert = false;
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_DECODER_D3D11VA_SKIP reason=exception type={ex.GetType().Name} msg='{ex.Message}'");
        }

    cleanup:
        if (decoderCtx != null) ffmpeg.avcodec_free_context(&decoderCtx);
        return false;
    }

    private const int MaxHardwareConfigCount = 64;
    private const int AvCodecHwConfigMethodHwDeviceCtx = 0x01;
    private const int AvCodecHwConfigMethodHwFramesCtx = 0x02;
    private const int AvCodecHwConfigMethodInternal = 0x04;
    private const int AvCodecHwConfigMethodAdHoc = 0x08;

    private static AVCodec* FindD3D11VADecoder(AVCodecID codecId, out string codecName)
    {
        codecName = codecId.ToString();
        var preferredName = GetPreferredD3D11DecoderName(codecId);
        if (!string.IsNullOrWhiteSpace(preferredName))
        {
            var preferred = ffmpeg.avcodec_find_decoder_by_name(preferredName);
            if (preferred != null &&
                TryDescribeD3D11DecoderCandidate(preferred, codecId, "preferred", out codecName))
            {
                Logger.Log($"FLASHBACK_DECODER_D3D11VA_SELECT source=preferred codec={codecName}");
                return preferred;
            }
        }

        var generic = ffmpeg.avcodec_find_decoder(codecId);
        if (generic != null &&
            TryDescribeD3D11DecoderCandidate(generic, codecId, "generic", out codecName))
        {
            Logger.Log($"FLASHBACK_DECODER_D3D11VA_SELECT source=generic codec={codecName}");
            return generic;
        }

        return null;
    }

    private static string? GetPreferredD3D11DecoderName(AVCodecID codecId)
        => codecId switch
        {
            AVCodecID.AV_CODEC_ID_AV1 => "av1",
            AVCodecID.AV_CODEC_ID_HEVC => "hevc",
            AVCodecID.AV_CODEC_ID_H264 => "h264",
            _ => null
        };

    private static bool TryDescribeD3D11DecoderCandidate(
        AVCodec* codec,
        AVCodecID codecId,
        string source,
        out string codecName)
    {
        codecName = GetCodecName(codec, codecId);
        var hardwareConfigSummary = DescribeHardwareConfigs(codec, out var hasD3D11DeviceConfig);
        Logger.Log(
            $"FLASHBACK_DECODER_D3D11VA_CANDIDATE source={source} codec={codecName} configs=[{hardwareConfigSummary}] d3d11_device_ctx={hasD3D11DeviceConfig}");
        return hasD3D11DeviceConfig;
    }

    private static string DescribeHardwareConfigs(AVCodec* codec, out bool hasD3D11DeviceConfig)
    {
        hasD3D11DeviceConfig = false;
        var parts = new List<string>();

        for (var i = 0; i < MaxHardwareConfigCount; i++)
        {
            var config = ffmpeg.avcodec_get_hw_config(codec, i);
            if (config == null)
            {
                break;
            }

            var pixelFormat = config->pix_fmt;
            var deviceType = config->device_type;
            var methods = config->methods;
            var supportsD3D11DeviceCtx =
                pixelFormat == AVPixelFormat.AV_PIX_FMT_D3D11 &&
                deviceType == AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA &&
                (methods & AvCodecHwConfigMethodHwDeviceCtx) != 0;

            hasD3D11DeviceConfig |= supportsD3D11DeviceCtx;
            parts.Add(
                $"idx={i}:pix_fmt={GetPixelFormatName(pixelFormat)} device={GetHardwareDeviceName(deviceType)} methods={FormatHardwareConfigMethods(methods)}");
        }

        return parts.Count == 0 ? "none" : string.Join(";", parts);
    }

    private static string FormatHardwareConfigMethods(int methods)
    {
        var parts = new List<string>(4);
        if ((methods & AvCodecHwConfigMethodHwDeviceCtx) != 0) parts.Add("HW_DEVICE_CTX");
        if ((methods & AvCodecHwConfigMethodHwFramesCtx) != 0) parts.Add("HW_FRAMES_CTX");
        if ((methods & AvCodecHwConfigMethodInternal) != 0) parts.Add("INTERNAL");
        if ((methods & AvCodecHwConfigMethodAdHoc) != 0) parts.Add("AD_HOC");
        var knownMask = AvCodecHwConfigMethodHwDeviceCtx |
                        AvCodecHwConfigMethodHwFramesCtx |
                        AvCodecHwConfigMethodInternal |
                        AvCodecHwConfigMethodAdHoc;
        var unknown = methods & ~knownMask;
        if (unknown != 0) parts.Add($"UNKNOWN_0x{unknown:X}");
        return parts.Count == 0 ? "none" : string.Join("+", parts);
    }

    private static string GetCodecName(AVCodec* codec, AVCodecID codecId)
    {
        if (codec != null && codec->name != null)
        {
            return Marshal.PtrToStringAnsi((IntPtr)codec->name) ?? codecId.ToString();
        }

        return ffmpeg.avcodec_get_name(codecId) ?? codecId.ToString();
    }

    private static string GetPixelFormatName(AVPixelFormat pixelFormat)
    {
        return ffmpeg.av_get_pix_fmt_name(pixelFormat) ?? pixelFormat.ToString();
    }

    private static string GetHardwareDeviceName(AVHWDeviceType deviceType)
    {
        return ffmpeg.av_hwdevice_get_type_name(deviceType) ?? deviceType.ToString();
    }

    private void InitializeVideoDecoder()
    {
        // Reset hw accel flag; it persists across file opens but must reflect
        // the decoder chosen for this file.
        _isD3D11HwAccelerated = false;

        var videoStream = _formatCtx->streams[_videoStreamIndex];
        _videoTimeBase = videoStream->time_base;

        var codecPar = videoStream->codecpar;
        _videoWidth = codecPar->width;
        _videoHeight = codecPar->height;
        ValidateVideoDimensions(_videoWidth, _videoHeight);

        _decodedPixelFormat = (AVPixelFormat)codecPar->format;
        if (_decodedPixelFormat == AVPixelFormat.AV_PIX_FMT_NONE)
        {
            throw CreateException("Video pixel format is unknown after stream probing.");
        }

        _isHdr = (codecPar->codec_id == AVCodecID.AV_CODEC_ID_HEVC ||
                  codecPar->codec_id == AVCodecID.AV_CODEC_ID_AV1) &&
                 (_decodedPixelFormat == AVPixelFormat.AV_PIX_FMT_YUV420P10LE ||
                  _decodedPixelFormat == AVPixelFormat.AV_PIX_FMT_P010LE);

        if (TryResolveReasonableFrameRate(videoStream->avg_frame_rate, out var avgFps))
        {
            _frameRate = avgFps;
        }
        else if (TryResolveReasonableFrameRate(videoStream->r_frame_rate, out var realFps))
        {
            _frameRate = realFps;
        }
        else if (_openHints is { FrameRate: > 1.0 and <= 1000.0 } hintedRate)
        {
            // A header-only (hinted) probe can leave MPEG-TS r_frame_rate at the 90 kHz
            // clock base (90000/1); fall through to the writer's authoritative rate.
            _frameRate = hintedRate.FrameRate;
        }
        else
        {
            _frameRate = 30.0;
            Logger.Log($"FLASHBACK_DECODER_VIDEO_WARN reason=framerate_fallback default=30.0 path='{_currentFilePath}'");
        }

        Logger.Log($"FLASHBACK_DECODER_STREAM_INFO " +
                   $"avg_frame_rate={{num={videoStream->avg_frame_rate.num}, den={videoStream->avg_frame_rate.den}}} " +
                   $"r_frame_rate={{num={videoStream->r_frame_rate.num}, den={videoStream->r_frame_rate.den}}} " +
                   $"time_base={{num={videoStream->time_base.num}, den={videoStream->time_base.den}}} " +
                   $"computed_fps={_frameRate:F4}");

        _metadataFrameRate = _frameRate;
        ResetPtsCalibration();

        if (TryInitializeD3D11VADecoder(codecPar))
        {
            _videoFrame = ffmpeg.av_frame_alloc();
            if (_videoFrame == null)
            {
                throw CreateException("Failed to allocate video frame.");
            }

            Logger.Log($"FLASHBACK_DECODER_VIDEO hw_accel=D3D11VA " +
                       $"sw_fmt={(_isHdr ? "P010" : "NV12")} {_videoWidth}x{_videoHeight}");
            return;
        }

        var codec = ffmpeg.avcodec_find_decoder(codecPar->codec_id);
        if (codec == null)
        {
            throw CreateException($"No decoder found for codec_id={codecPar->codec_id}.");
        }

        _videoCodecCtx = ffmpeg.avcodec_alloc_context3(codec);
        if (_videoCodecCtx == null)
        {
            throw CreateException("Failed to allocate video codec context.");
        }

        ThrowIfError(
            ffmpeg.avcodec_parameters_to_context(_videoCodecCtx, codecPar),
            "avcodec_parameters_to_context(video)");

        // MJPEG frames are independently decodable; FFmpeg auto-threading can add
        // avoidable per-frame latency spikes at 4K120 playback.
        if (codecPar->codec_id == AVCodecID.AV_CODEC_ID_MJPEG)
        {
            _videoCodecCtx->thread_count = 1;
        }
        else
        {
            // FFmpeg's single-thread default cannot sustain 4K120 HEVC playback.
            // Bound frame parallelism so playback keeps headroom for live capture
            // without unbounded decoded-frame memory or startup latency.
            _videoCodecCtx->thread_count = Math.Clamp(Environment.ProcessorCount / 2, 1, 12);
            _videoCodecCtx->thread_type = ffmpeg.FF_THREAD_FRAME | ffmpeg.FF_THREAD_SLICE;
        }

        ThrowIfError(
            ffmpeg.avcodec_open2(_videoCodecCtx, codec, null),
            "avcodec_open2(video)");

        _videoFrame = ffmpeg.av_frame_alloc();
        if (_videoFrame == null)
        {
            throw CreateException("Failed to allocate video frame.");
        }

        var targetFormat = _isHdr ? AVPixelFormat.AV_PIX_FMT_P010LE : AVPixelFormat.AV_PIX_FMT_NV12;

        var actualDecodedFormat = _videoCodecCtx->pix_fmt;
        if (actualDecodedFormat != AVPixelFormat.AV_PIX_FMT_NONE)
        {
            _decodedPixelFormat = actualDecodedFormat;
        }

        _needsConvert = _decodedPixelFormat != targetFormat;

        if (_needsConvert)
        {
            var canConvert =
                IsConvertibleSdrPlanarFormat(_decodedPixelFormat) ||
                _decodedPixelFormat == AVPixelFormat.AV_PIX_FMT_YUV420P10LE;

            if (!canConvert)
            {
                throw CreateException($"Unsupported decoded format {_decodedPixelFormat} -> {targetFormat}");
            }
        }

        AllocateVideoOutputBuffers();

        var videoCodecName = codec->name != null ? Marshal.PtrToStringAnsi((IntPtr)codec->name) : "?";
        Logger.Log($"FLASHBACK_DECODER_VIDEO codec={videoCodecName} hw_accel=Software " +
                   $"pix_fmt={_decodedPixelFormat} target={targetFormat} " +
                   $"needs_convert={_needsConvert} threads={_videoCodecCtx->thread_count} thread_type={_videoCodecCtx->active_thread_type}");
    }

    private void AllocateVideoOutputBuffers()
    {
        var outputFrameSize = CalculateFrameBufferSize(_videoWidth, _videoHeight, _isHdr);
        for (var i = 0; i < VideoFrameBufferCount; i++)
        {
            _videoFrameBuffers[i] = ArrayPool<byte>.Shared.Rent(outputFrameSize);
            _videoFrameHandles[i] = GCHandle.Alloc(_videoFrameBuffers[i], GCHandleType.Pinned);
        }

        _currentVideoBufferIndex = 0;
    }

    private TimeSpan ResolveRawFramePts(AVFrame* frame)
        => ApplyPtsOffset(DecodePtsToTimeSpan(ResolveBestEffortFrameTimestamp(frame), _videoTimeBase));

    private TimeSpan ApplyPtsOffset(TimeSpan filePts)
    {
        if (_ptsOffset <= TimeSpan.Zero)
        {
            return filePts;
        }

        return filePts.Ticks > TimeSpan.MaxValue.Ticks - _ptsOffset.Ticks
            ? TimeSpan.MaxValue
            : filePts + _ptsOffset;
    }

    private TimeSpan ResolveOpenSegmentPtsOffset(string filePath)
    {
        var lookup = SegmentStartPtsLookup;
        if (lookup == null || _formatCtx == null || _videoStreamIndex < 0)
        {
            return TimeSpan.Zero;
        }

        TimeSpan? segmentStartPts;
        try
        {
            segmentStartPts = lookup(filePath);
        }
        catch (Exception ex)
        {
            Logger.Log($"FLASHBACK_DECODER_SEGMENT_START_LOOKUP_WARN type={ex.GetType().Name} msg='{ex.Message}'");
            return TimeSpan.Zero;
        }

        TimeSpan? streamStartPts = null;
        var videoStream = _formatCtx->streams[_videoStreamIndex];
        if (videoStream->start_time != ffmpeg.AV_NOPTS_VALUE)
        {
            streamStartPts = DecodePtsToTimeSpan(videoStream->start_time, _videoTimeBase);
        }
        else if (_formatCtx->start_time != ffmpeg.AV_NOPTS_VALUE && _formatCtx->start_time >= 0)
        {
            streamStartPts = TimeSpan.FromTicks(_formatCtx->start_time * (TimeSpan.TicksPerSecond / ffmpeg.AV_TIME_BASE));
        }

        return ResolveSegmentPtsOffset(IsMpegTsPath(filePath), segmentStartPts, streamStartPts);
    }

    internal static bool TryResolveReasonableFrameRate(AVRational rate, out double fps)
    {
        if (rate.den > 0 && rate.num > 0)
        {
            var candidate = (double)rate.num / rate.den;
            if (double.IsFinite(candidate) && candidate > 1.0 && candidate <= 1000.0)
            {
                fps = candidate;
                return true;
            }
        }

        fps = 0;
        return false;
    }

    internal static TimeSpan ResolveSegmentPtsOffset(
        bool isMpegTs,
        TimeSpan? segmentStartPts,
        TimeSpan? streamStartPts)
    {
        if (isMpegTs || !segmentStartPts.HasValue || segmentStartPts.Value <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        if (!streamStartPts.HasValue)
        {
            return segmentStartPts.Value;
        }

        var startTicks = streamStartPts.Value.Ticks;
        var expectedTicks = segmentStartPts.Value.Ticks;
        return Math.Abs(startTicks) < Math.Abs(startTicks - expectedTicks)
            ? segmentStartPts.Value
            : TimeSpan.Zero;
    }

    /// <summary>
    /// Converts a decoded frame into a <see cref="DecodedVideoFrame"/>. With
    /// <paramref name="takeOwnership"/> false, <paramref name="source"/> is the reusable decoder
    /// frame and is unreferenced afterwards; with it true, <paramref name="source"/> is a
    /// standalone reference that this call consumes.
    /// </summary>
    private DecodedVideoFrame ConvertAndOutputVideoFrame(AVFrame* source, bool takeOwnership)
    {
        // Calculate PTS first (used by both paths). MPEG-TS frames can have
        // AV_NOPTS_VALUE in pts even when FFmpeg recovered a usable timestamp.
        var pts = ResolveRawFramePts(source);

        _currentPosition = pts;

        if (_ptsCalibrationCount < PtsCalibrationFrames && pts > TimeSpan.Zero)
        {
            if (_ptsCalibrationCount == 0)
                _firstCalibrationPtsTicks = pts.Ticks;
            _lastCalibrationPtsTicks = pts.Ticks;
            _ptsCalibrationCount++;

            if (_ptsCalibrationCount == PtsCalibrationFrames && _lastCalibrationPtsTicks > _firstCalibrationPtsTicks)
            {
                var elapsedSec = (_lastCalibrationPtsTicks - _firstCalibrationPtsTicks) / (double)TimeSpan.TicksPerSecond;
                if (elapsedSec > 0.001)
                {
                    var measuredFps = (PtsCalibrationFrames - 1) / elapsedSec;
                    if (_metadataFrameRate > measuredFps * 1.5 && measuredFps > 10)
                    {
                        Logger.Log($"FLASHBACK_DECODER_FPS_OVERRIDE metadata={_metadataFrameRate:F2} measured={measuredFps:F2}");
                        _frameRate = measuredFps;
                    }
                    else if (_metadataFrameRate > 0 &&
                             Math.Abs(_frameRate - _metadataFrameRate) > 0.5 &&
                             Math.Abs(measuredFps - _metadataFrameRate) <= _metadataFrameRate * 0.10)
                    {
                        Logger.Log($"FLASHBACK_DECODER_FPS_RESTORE metadata={_metadataFrameRate:F2} measured={measuredFps:F2} prev={_frameRate:F2}");
                        _frameRate = _metadataFrameRate;
                    }
                }
            }
        }

        // Check actual frame format; D3D11VA may silently fall back to software
        // (get_format callback runs on first decode, not during avcodec_open2).
        var actualFormat = (AVPixelFormat)source->format;
        if (_isD3D11HwAccelerated && actualFormat != AVPixelFormat.AV_PIX_FMT_D3D11)
        {
            Logger.Log($"FLASHBACK_DECODER_D3D11VA_FALLBACK actual_fmt={actualFormat} switching_to=software");
            _isD3D11HwAccelerated = false;
            _decodedPixelFormat = actualFormat;
            var targetFmt = _isHdr ? AVPixelFormat.AV_PIX_FMT_P010LE : AVPixelFormat.AV_PIX_FMT_NV12;
            _needsConvert = actualFormat != targetFmt;
            AllocateVideoOutputBuffers();
        }

        if (_isD3D11HwAccelerated)
        {
            // D3D11VA path: frame->data[0] is ID3D11Texture2D*, data[1] is subresource index.
            // Hold the D3D11VA surface through a standalone AVFrame reference; the reusable
            // decoder frame is unreferenced by the next avcodec_receive_frame call, which can
            // release the surface back to the pool before the renderer copies it. The held
            // frame must be freed after the texture is consumed (via HeldFrame).
            AVFrame* clonedFrame;
            if (takeOwnership)
            {
                clonedFrame = source;
            }
            else
            {
                clonedFrame = ffmpeg.av_frame_clone(source);
                ffmpeg.av_frame_unref(source); // release pool slot immediately
                if (clonedFrame == null)
                {
                    Logger.Log("FLASHBACK_DECODE_CLONE_FAIL reason='av_frame_clone returned null'");
                    return default;
                }
            }

            if (!TryValidateD3D11VideoFrame(clonedFrame, _videoWidth, _videoHeight, out var d3dFrameFailure))
            {
                Logger.Log($"FLASHBACK_DECODER_VIDEO_WARN reason=invalid_d3d11_frame detail='{d3dFrameFailure}' w={_videoWidth} h={_videoHeight}");
                ffmpeg.av_frame_free(&clonedFrame);
                return default;
            }

            var texturePtr = (IntPtr)clonedFrame->data[0];
            var subresource = (int)(long)clonedFrame->data[1];

            return new DecodedVideoFrame
            {
                TexturePtr = texturePtr,
                SubresourceIndex = subresource,
                Width = _videoWidth,
                Height = _videoHeight,
                IsHdr = _isHdr,
                Pts = pts,
                IsD3D11Texture = true,
                HeldFrame = (IntPtr)clonedFrame
            };
        }

        // Software decode path
        if (actualFormat != AVPixelFormat.AV_PIX_FMT_NONE && actualFormat != _decodedPixelFormat)
        {
            _decodedPixelFormat = actualFormat;
            var targetFmt = _isHdr ? AVPixelFormat.AV_PIX_FMT_P010LE : AVPixelFormat.AV_PIX_FMT_NV12;
            _needsConvert = _decodedPixelFormat != targetFmt;
        }

        if (!TryValidateSoftwareVideoFrame(source, _decodedPixelFormat, _videoWidth, _videoHeight, _isHdr, out var frameFailure))
        {
            Logger.Log($"FLASHBACK_DECODER_VIDEO_WARN reason=invalid_software_frame detail='{frameFailure}' fmt={_decodedPixelFormat} w={_videoWidth} h={_videoHeight}");
            ReleaseConvertSource(source, takeOwnership);
            return default;
        }

        try
        {
            var outputSize = CalculateFrameBufferSize(_videoWidth, _videoHeight, _isHdr);

            // Select the next buffer in the double-buffer ring.
            var bufferIndex = _currentVideoBufferIndex;
            _currentVideoBufferIndex = (_currentVideoBufferIndex + 1) % VideoFrameBufferCount;

            var buffer = _videoFrameBuffers[bufferIndex]!;
            if (buffer.Length < outputSize)
            {
                Logger.Log($"FLASHBACK_DECODER_VIDEO_REALLOC old={buffer.Length} new={outputSize}");
                if (_videoFrameHandles[bufferIndex].IsAllocated)
                {
                    _videoFrameHandles[bufferIndex].Free();
                }

                ArrayPool<byte>.Shared.Return(buffer);
                buffer = ArrayPool<byte>.Shared.Rent(outputSize);
                _videoFrameBuffers[bufferIndex] = buffer;
                _videoFrameHandles[bufferIndex] = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            }

            var dataPtr = _videoFrameHandles[bufferIndex].AddrOfPinnedObject();

            if (_needsConvert)
            {
                if (!_isHdr)
                    ConvertYuv420pToNv12(source, (byte*)dataPtr);
                else
                    ConvertYuv420p10leToP010(source, (byte*)dataPtr);
            }
            else
            {
                CopyFramePlanesToBuffer(source, (byte*)dataPtr, outputSize);
            }

            return new DecodedVideoFrame
            {
                Data = dataPtr,
                DataLength = outputSize,
                Width = _videoWidth,
                Height = _videoHeight,
                IsHdr = _isHdr,
                Pts = pts,
                IsD3D11Texture = false,
                HeldFrame = IntPtr.Zero
            };
        }
        finally
        {
            ReleaseConvertSource(source, takeOwnership);
        }
    }

    private static void ReleaseConvertSource(AVFrame* source, bool takeOwnership)
    {
        if (takeOwnership)
        {
            var owned = source;
            ffmpeg.av_frame_free(&owned);
        }
        else
        {
            ffmpeg.av_frame_unref(source);
        }
    }

    private static TimeSpan DecodePtsToTimeSpan(long pts, AVRational timeBase)
    {
        if (pts == ffmpeg.AV_NOPTS_VALUE || timeBase.num <= 0 || timeBase.den <= 0)
        {
            return TimeSpan.Zero;
        }

        var seconds = (double)pts * timeBase.num / timeBase.den;
        if (!double.IsFinite(seconds) || seconds <= 0 || seconds > TimeSpan.MaxValue.TotalSeconds)
        {
            return TimeSpan.Zero;
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private static long ResolveBestEffortFrameTimestamp(AVFrame* frame)
    {
        if (frame == null)
        {
            return ffmpeg.AV_NOPTS_VALUE;
        }

        if (frame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE)
        {
            return frame->best_effort_timestamp;
        }

        return frame->pts;
    }

    private void CopyFramePlanesToBuffer(AVFrame* frame, byte* dest, int destSize)
    {
        // NV12 and P010 share layout; P010 just doubles the bytes per sample.
        var bytesPerSample = _isHdr ? 2 : 1;
        var lineSize = _videoWidth * bytesPerSample;
        var yPlaneSize = lineSize * _videoHeight;

        CopyPlane(frame->data[0], frame->linesize[0],
                  dest, lineSize, _videoHeight);
        CopyPlane(frame->data[1], frame->linesize[1],
                  dest + yPlaneSize, lineSize, _videoHeight / 2);
    }

    private static void CopyPlane(byte* src, int srcLinesize, byte* dst, int dstLinesize, int height)
    {
        if (srcLinesize == dstLinesize)
        {
            Buffer.MemoryCopy(src, dst, (long)dstLinesize * height, (long)srcLinesize * height);
            return;
        }

        var copyWidth = Math.Min(srcLinesize, dstLinesize);
        for (var y = 0; y < height; y++)
        {
            Buffer.MemoryCopy(
                src + y * srcLinesize,
                dst + y * dstLinesize,
                dstLinesize, copyWidth);
        }
    }

    private void ConvertYuv420pToNv12(AVFrame* frame, byte* dest)
    {
        var w = _videoWidth;
        var h = _videoHeight;

        CopyPlane(frame->data[0], frame->linesize[0], dest, w, h);

        var uvDest = dest + w * h;
        var halfW = w / 2;
        var uStride = frame->linesize[1];
        var vStride = frame->linesize[2];

        for (var row = 0; row < h / 2; row++)
        {
            var uRow = frame->data[1] + row * uStride;
            var vRow = frame->data[2] + row * vStride;
            var destRow = uvDest + row * w;

            InterleaveUvRow(uRow, vRow, destRow, halfW);
        }
    }

    private void ConvertYuv420p10leToP010(AVFrame* frame, byte* dest)
    {
        var w = _videoWidth;
        var h = _videoHeight;

        // Planar ten-bit samples occupy the low bits; P010 uses the high ten bits.
        var yStride = frame->linesize[0];
        var yDest = (ushort*)dest;
        for (var row = 0; row < h; row++)
        {
            var yRow = (ushort*)(frame->data[0] + row * yStride);
            var destRow = yDest + row * w;
            ShiftLeft6RowUInt16(yRow, destRow, w);
        }

        var uvDest = (ushort*)(dest + w * h * 2);
        var halfW = w / 2;
        var uStride = frame->linesize[1];
        var vStride = frame->linesize[2];

        for (var row = 0; row < h / 2; row++)
        {
            var uRow = (ushort*)(frame->data[1] + row * uStride);
            var vRow = (ushort*)(frame->data[2] + row * vStride);
            var destRow = uvDest + row * w;
            InterleaveUvRowP010(uRow, vRow, destRow, halfW);
        }
    }

    private static void ShiftLeft6RowUInt16(ushort* src, ushort* dest, int count)
    {
        var col = 0;
        if (Avx2.IsSupported)
        {
            for (; col + 16 <= count; col += 16)
            {
                var v = Avx.LoadVector256(src + col);
                Avx.Store(dest + col, Avx2.ShiftLeftLogical(v, 6));
            }
        }
        else if (Sse2.IsSupported)
        {
            for (; col + 8 <= count; col += 8)
            {
                var v = Sse2.LoadVector128(src + col);
                Sse2.Store(dest + col, Sse2.ShiftLeftLogical(v, 6));
            }
        }

        for (; col < count; col++)
        {
            dest[col] = (ushort)(src[col] << 6);
        }
    }

    private static void InterleaveUvRowP010(ushort* uRow, ushort* vRow, ushort* dest, int halfW)
    {
        var col = 0;
        if (Avx2.IsSupported)
        {
            for (; col + 16 <= halfW; col += 16)
            {
                var u = Avx2.ShiftLeftLogical(Avx.LoadVector256(uRow + col), 6);
                var v = Avx2.ShiftLeftLogical(Avx.LoadVector256(vRow + col), 6);
                var lo = Avx2.UnpackLow(u, v);
                var hi = Avx2.UnpackHigh(u, v);
                Avx.Store(dest + (col * 2), Avx2.Permute2x128(lo, hi, 0x20));
                Avx.Store(dest + (col * 2) + 16, Avx2.Permute2x128(lo, hi, 0x31));
            }
        }
        else if (Sse2.IsSupported)
        {
            for (; col + 8 <= halfW; col += 8)
            {
                var u = Sse2.ShiftLeftLogical(Sse2.LoadVector128(uRow + col), 6);
                var v = Sse2.ShiftLeftLogical(Sse2.LoadVector128(vRow + col), 6);
                Sse2.Store(dest + (col * 2), Sse2.UnpackLow(u, v));
                Sse2.Store(dest + (col * 2) + 8, Sse2.UnpackHigh(u, v));
            }
        }

        for (; col < halfW; col++)
        {
            dest[col * 2] = (ushort)(uRow[col] << 6);
            dest[(col * 2) + 1] = (ushort)(vRow[col] << 6);
        }
    }

    private static void InterleaveUvRow(byte* uRow, byte* vRow, byte* dest, int halfW)
    {
        var col = 0;

        if (Avx2.IsSupported)
        {
            for (; col + 32 <= halfW; col += 32)
            {
                var u = Avx.LoadVector256(uRow + col);
                var v = Avx.LoadVector256(vRow + col);

                var lo = Avx2.UnpackLow(u, v);
                var hi = Avx2.UnpackHigh(u, v);

                var out0 = Avx2.Permute2x128(lo, hi, 0x20);
                var out1 = Avx2.Permute2x128(lo, hi, 0x31);

                Avx.Store(dest + col * 2, out0);
                Avx.Store(dest + col * 2 + 32, out1);
            }
        }
        else if (Sse2.IsSupported)
        {
            for (; col + 16 <= halfW; col += 16)
            {
                var u = Sse2.LoadVector128(uRow + col);
                var v = Sse2.LoadVector128(vRow + col);

                var lo = Sse2.UnpackLow(u, v);
                var hi = Sse2.UnpackHigh(u, v);

                Sse2.Store(dest + col * 2, lo);
                Sse2.Store(dest + col * 2 + 16, hi);
            }
        }

        for (; col < halfW; col++)
        {
            dest[col * 2] = uRow[col];
            dest[col * 2 + 1] = vRow[col];
        }
    }
}
