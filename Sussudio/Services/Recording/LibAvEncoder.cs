using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using FFmpeg.AutoGen;
using Sussudio.Models;
using Sussudio.Services.Runtime;

namespace Sussudio.Services.Recording;

/// <summary>
/// In-process libav encoder for MP4 recording.
/// This type is not thread-safe; all libav calls must be serialized onto one thread.
/// </summary>
internal sealed unsafe partial class LibAvEncoder : IDisposable
{
    internal sealed record MuxPhaseTimingSnapshot(
        string Operation,
        double DrainMs,
        double TrailerMs,
        double CloseIoMs,
        double OpenOutputMs,
        double HeaderMs,
        double TotalMs)
    {
        public static readonly MuxPhaseTimingSnapshot Empty = new("none", 0, 0, 0, 0, 0, 0);
    }

    /// <summary>Forwards to <see cref="FfmpegLogSuppressionScope.SuppressRecoverableSeekFfmpegLogs"/>.</summary>
    internal static IDisposable SuppressRecoverableSeekFfmpegLogs()
        => FfmpegLogSuppressionScope.SuppressRecoverableSeekFfmpegLogs();

    private AVFormatContext* _formatCtx;
    private AVCodecContext* _videoCodecCtx;
    private AVStream* _videoStream;
    private AVFrame* _videoFrame;
    private AVPacket* _packet;
    private AVBSFContext* _bsfCtx;
    private LibAvEncoderOptions? _options;
    private long _nextVideoPts;
    private long _sessionEncodedVideoFrames;
    // Audio-clock lock state (LibAvEncoderOptions.LockVideoPtsToAudioClock); see
    // LibAvEncoder.Audio.cs AllocateVideoPts.
    private long _lastAudioInputTimestamp;
    private long _videoPtsSkippedByAudioLock;
    private long _videoPtsSkipEvents;
    private long _lastVideoLeadsAudioLogFrame;
    private double _audioLeadWindowMinFrames = double.MaxValue;
    private double _audioLeadWindowMaxFrames = double.MinValue;
    private int _audioLeadWindowCount;
    private long _encodedFrameCount;
    private long _droppedFrameCount;
    private long _videoPacketsWritten;
    private long _totalBytesWritten;
    private bool _isOpen;
    private bool _headerWritten;
    private AVRational _cachedVideoTimeBase;
    private bool _flushSent;
    private MuxPhaseTimingSnapshot _lastMuxPhaseTiming = MuxPhaseTimingSnapshot.Empty;
    private AVBufferRef* _hwDeviceCtx;
    private AVBufferRef* _hwFramesCtx;
    private AVFrame* _hwFrame;
    private bool _useHardwareFrames;
    private volatile bool _forceNextKeyframe;
    private IntPtr[]? _hwPoolTextures; // individual ArraySize=1 D3D11 textures for the hw frames pool
    private int _hwPoolIndex; // round-robin index into _hwPoolTextures

    // Which telemetry instruments this encoder feeds (recording or Flashback). Null records nothing, which is what
    // tests and any other embedder get. Only the encode thread touches the encoder, so PerfFrameId needs no fence.
    private readonly EncoderPerfMetrics? _perf;

    public LibAvEncoder() : this(null)
    {
    }

    public LibAvEncoder(EncoderPerfMetrics? perf)
    {
        _perf = perf;
    }

    /// <summary>
    /// Trace id (the frame arrival timestamp, or -1) for the next <c>encode_submit</c> span. The owning sink sets it
    /// on the encode thread right before each Send*Frame call; the encoder never reads it for any other purpose.
    /// </summary>
    internal long PerfFrameId { get; set; } = -1;

    /// <summary>No-op free callback for av_buffer_create; our pool textures outlive individual frames.</summary>
    private static readonly av_buffer_create_free HwPoolTextureFreeDelegate = (opaque, data) => { /* intentional no-op */ };
    private static readonly av_buffer_create_free_func HwPoolTextureFree = HwPoolTextureFreeDelegate;

    public long EncodedFrameCount => _encodedFrameCount;
    public long DroppedFrameCount => _droppedFrameCount;
    public long VideoPacketsWritten => Interlocked.Read(ref _videoPacketsWritten);
    public long TotalBytesWritten => _totalBytesWritten;
    internal MuxPhaseTimingSnapshot LastMuxPhaseTiming => Volatile.Read(ref _lastMuxPhaseTiming);
    public bool IsEncoding => _isOpen;
    public string VideoCodecName => _options?.CodecName ?? string.Empty;
    public string OutputPath => _options?.OutputPath ?? string.Empty;
    public bool UseHardwareFrames => _useHardwareFrames;
    public long NextVideoPts => _nextVideoPts;

    /// <summary>
    /// Raised on the encode thread for every video keyframe packet, right after it is handed
    /// to the muxer: the output path, the packet PTS in stream time, and the output byte
    /// position captured before the write. Flashback indexes segments with it so playback
    /// can seek by byte offset instead of bisecting an index-less MPEG-TS file.
    /// </summary>
    public event Action<string, TimeSpan, long>? VideoKeyframeWritten;

    /// <summary>
    /// Sets initial PTS counters for video (frame units) and audio (sample units).
    /// Used when continuing encoding after a sink-only cycle so file-level
    /// timestamps continue from the previous session.
    /// Must be called after <see cref="Initialize"/> and before encoding any frames.
    /// </summary>
    public void SetInitialPts(long videoPts, long audioPts)
    {
        Interlocked.Exchange(ref _nextVideoPts, videoPts);
        Interlocked.Exchange(ref _audio.NextPts, audioPts);
        Interlocked.Exchange(ref _mic.NextPts, audioPts);
        ResetAudioClockLockWindow();
    }

    /// <summary>Video PTS skipped so far to follow the audio clock (log-only telemetry).</summary>
    public long VideoPtsSkippedByAudioLock => Interlocked.Read(ref _videoPtsSkippedByAudioLock);

    public void SkipVideoFrame() { Interlocked.Increment(ref _nextVideoPts); }

    private void EnsureOpen()
    {
        if (!_isOpen || _formatCtx == null || _videoCodecCtx == null || _videoStream == null || _videoFrame == null || _packet == null)
        {
            throw new InvalidOperationException("LibAvEncoder is not initialized.");
        }
    }

    private static void ThrowIfError(int errorCode, string operation)
    {
        if (errorCode >= 0)
        {
            return;
        }

        var message = GetErrorString(errorCode);
        Logger.Log($"LIBAV_ENCODER_ERROR operation={operation} code={errorCode} msg='{message}'");
        throw new InvalidOperationException($"LIBAV_ENCODER_ERROR operation={operation} code={errorCode} msg='{message}'");
    }

    private static string GetErrorString(int errorCode)
    {
        var buffer = stackalloc byte[ffmpeg.AV_ERROR_MAX_STRING_SIZE];
        ffmpeg.av_strerror(errorCode, buffer, (ulong)ffmpeg.AV_ERROR_MAX_STRING_SIZE);
        return Marshal.PtrToStringAnsi((IntPtr)buffer) ?? $"unknown error {errorCode}";
    }

    private static InvalidOperationException CreateLibAvException(string message)
    {
        Logger.Log(message);
        return new InvalidOperationException(message);
    }

    /// <summary>
    /// Checks ID3D11Device::GetDeviceRemovedReason (vtable slot 39) to detect TDR.
    /// CopySubresourceRegion is void-return, so after a device-removed event all
    /// context calls silently no-op. This proactive check surfaces the error before
    /// NVENC encodes from stale/garbage textures, allowing the caller to finalize
    /// the recording and preserve already-encoded data.
    /// </summary>
    private static void CheckDeviceRemoved(IntPtr d3d11Device)
    {
        if (d3d11Device == IntPtr.Zero)
            return;

        var deviceVtable = *(IntPtr*)d3d11Device;
        // ID3D11Device vtable layout: IUnknown (0-2) + ID3D11Device methods (3+).
        // CreateTexture2D = slot 5 (validated elsewhere in this file).
        // GetDeviceRemovedReason = slot 39 (3 IUnknown + 36 ID3D11Device methods before it).
        var getDeviceRemovedReason =
            (delegate* unmanaged[Stdcall]<IntPtr, int>)*(IntPtr*)(deviceVtable + 39 * IntPtr.Size);
        var hr = getDeviceRemovedReason(d3d11Device);

        if (hr < 0)
        {
            throw CreateLibAvException(
                $"LIBAV_ENCODER_DEVICE_REMOVED hr=0x{unchecked((uint)hr):X8} " +
                "msg=GPU device was removed (TDR). Recording will be finalized with frames encoded so far.");
        }
    }

    private static void ValidateOptions(LibAvEncoderOptions options)
    {
        ValidateRequiredVideoOptions(options);

        if (options.AudioEnabled)
        {
            ValidateAudioOptions(options);
        }

        ValidateHdrOptions(options);
    }

    private static void ValidateRequiredVideoOptions(LibAvEncoderOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.OutputPath))
        {
            throw new ArgumentException("OutputPath is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.CodecName))
        {
            throw new ArgumentException("CodecName is required.", nameof(options));
        }

        if (options.Width <= 0 || options.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Width and Height must be positive.");
        }

        if (options.FrameRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "FrameRate must be positive.");
        }

        if (options.FrameRateNumerator.HasValue != options.FrameRateDenominator.HasValue)
        {
            throw new ArgumentException("FrameRateNumerator and FrameRateDenominator must be provided together.", nameof(options));
        }

        if (options.FrameRateNumerator is <= 0 || options.FrameRateDenominator is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "FrameRate numerator/denominator must be positive when provided.");
        }

        if (options.BitRate == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "BitRate must be positive.");
        }
    }

    private static void ValidateAudioOptions(LibAvEncoderOptions options)
    {
        RequirePositive(options.AudioSampleRate, "AudioSampleRate must be positive.");
        RequirePositive(options.AudioChannels, "AudioChannels must be positive.");
        RequirePositive(options.AudioBitRate, "AudioBitRate must be positive.");

        if (options.MicrophoneEnabled)
        {
            RequirePositive(options.MicrophoneSampleRate, "MicrophoneSampleRate must be positive.");
            RequirePositive(options.MicrophoneChannels, "MicrophoneChannels must be positive.");
            RequirePositive(options.MicrophoneBitRate, "MicrophoneBitRate must be positive.");
        }
    }

    private static void RequirePositive(int value, string message)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException("options", message);
        }
    }

    private static void ValidateHdrOptions(LibAvEncoderOptions options)
    {
        if (!options.HdrEnabled)
        {
            return;
        }

        if (!options.IsP010)
        {
            throw new InvalidOperationException("HDR10 encoding requires P010 input.");
        }

        if (!options.CodecName.Contains("hevc", StringComparison.OrdinalIgnoreCase) &&
            !options.CodecName.Contains("av1", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"HDR10 encoding requires HEVC or AV1, but codec '{options.CodecName}' was requested.");
        }
    }

    private static string? GetHdrBitstreamFilterName(string codecName)
    {
        if (codecName.Contains("hevc", StringComparison.OrdinalIgnoreCase))
        {
            return "hevc_metadata";
        }

        if (codecName.Contains("av1", StringComparison.OrdinalIgnoreCase))
        {
            return "av1_metadata";
        }

        return null;
    }

    private static string? GetVideoBitstreamFilterSpec(LibAvEncoderOptions options)
    {
        var filters = new List<string>();
        if (options.HdrEnabled)
        {
            var hdrFilter = GetHdrBitstreamFilterSpec(options.CodecName);
            if (hdrFilter != null)
            {
                filters.Add(hdrFilter);
            }
        }

        var parameterSetFilter = GetMpegTsParameterSetBitstreamFilterName(options);
        if (parameterSetFilter != null)
        {
            filters.Add(parameterSetFilter);
        }

        return filters.Count == 0
            ? null
            : string.Join(",", filters);
    }

    private static string? GetHdrBitstreamFilterSpec(string codecName)
    {
        if (codecName.Contains("hevc", StringComparison.OrdinalIgnoreCase))
        {
            return "hevc_metadata=colour_primaries=9:transfer_characteristics=16:matrix_coefficients=9";
        }

        if (codecName.Contains("av1", StringComparison.OrdinalIgnoreCase))
        {
            return "av1_metadata=color_primaries=9:transfer_characteristics=16:matrix_coefficients=9";
        }

        return null;
    }

    private static string? GetMpegTsParameterSetBitstreamFilterName(LibAvEncoderOptions options)
        => IsMpegTsParameterSetFilterCandidate(options) ? "dump_extra" : null;

    private static bool IsMpegTsParameterSetFilterCandidate(LibAvEncoderOptions options)
        => string.Equals(options.ContainerFormat, "mpegts", StringComparison.OrdinalIgnoreCase) &&
           (options.CodecName.Contains("h264", StringComparison.OrdinalIgnoreCase) ||
            options.CodecName.Contains("hevc", StringComparison.OrdinalIgnoreCase));

    private static string MapNvencPreset(NvencPreset preset) => preset switch
    {
        NvencPreset.Auto or NvencPreset.P4 => "p4",
        NvencPreset.Fast or NvencPreset.P1 => "p1",
        NvencPreset.P2 => "p2",
        NvencPreset.P3 => "p3",
        NvencPreset.P5 => "p5",
        NvencPreset.P6 => "p6",
        NvencPreset.Slow or NvencPreset.P7 => "p7",
        _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unknown NVENC preset.")
    };

    private static bool SupportsSplitEncodeMode(string codecName)
        => codecName.Contains("hevc", StringComparison.OrdinalIgnoreCase) ||
           codecName.Contains("265", StringComparison.OrdinalIgnoreCase) ||
           codecName.Contains("av1", StringComparison.OrdinalIgnoreCase);

    private static bool TryMapSplitEncodeMode(SplitEncodeMode splitEncodeMode, out long value)
    {
        switch (splitEncodeMode)
        {
            case SplitEncodeMode.Auto:
                value = 0;
                return true;
            case SplitEncodeMode.Disabled:
                value = 15;
                return true;
            case SplitEncodeMode.TwoWay:
                value = 2;
                return true;
            case SplitEncodeMode.ThreeWay:
                value = 3;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool IsSampleFormatSupported(AVCodec* codec, AVSampleFormat sampleFormat)
    {
        void* supportedFormats = null;
        var supportedFormatCount = 0;
        var result = ffmpeg.avcodec_get_supported_config(
            null,
            codec,
            AVCodecConfig.AV_CODEC_CONFIG_SAMPLE_FORMAT,
            0,
            &supportedFormats,
            &supportedFormatCount);
        if (result < 0 || supportedFormats == null || supportedFormatCount <= 0)
        {
            return true;
        }

        var formats = (AVSampleFormat*)supportedFormats;
        for (var i = 0; i < supportedFormatCount; i++)
        {
            if (formats[i] == sampleFormat)
            {
                return true;
            }
        }

        return false;
    }

    private static AVRational ToAvRational(double value)
    {
        var rational = ffmpeg.av_d2q(value, 1_000_000);
        if (rational.num == 0 || rational.den == 0)
        {
            throw CreateLibAvException($"LIBAV_ENCODER_ERROR operation=ToAvRational msg=Unable to convert frame rate value={value.ToString("0.###", CultureInfo.InvariantCulture)}");
        }

        return rational;
    }

    private static AVRational ResolveFrameRate(LibAvEncoderOptions options)
    {
        if (options.FrameRateNumerator.HasValue && options.FrameRateDenominator.HasValue)
        {
            return new AVRational
            {
                num = options.FrameRateNumerator.Value,
                den = options.FrameRateDenominator.Value
            };
        }

        return ToAvRational(options.FrameRate);
    }

    private static AVRational Invert(AVRational value)
    {
        if (value.num == 0)
        {
            return new AVRational { num = 0, den = 1 };
        }

        return new AVRational
        {
            num = value.den,
            den = value.num
        };
    }

    public void Initialize(LibAvEncoderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (_isOpen || _formatCtx != null || _videoCodecCtx != null)
        {
            throw new InvalidOperationException("LibAvEncoder is already initialized.");
        }

        ValidateOptions(options);
        _options = options;

        try
        {
            var codec = ffmpeg.avcodec_find_encoder_by_name(options.CodecName);
            if (codec == null)
            {
                throw CreateLibAvException(
                    $"LIBAV_ENCODER_ERROR operation=avcodec_find_encoder_by_name codec='{options.CodecName}' " +
                    "msg=Encoder not available.");
            }

            AVFormatContext* formatCtx = null;
            ThrowIfError(
                ffmpeg.avformat_alloc_output_context2(&formatCtx, null, options.ContainerFormat, options.OutputPath),
                "avformat_alloc_output_context2");
            if (formatCtx == null)
            {
                throw CreateLibAvException(
                    "LIBAV_ENCODER_ERROR operation=avformat_alloc_output_context2 msg=Output context allocation returned null.");
            }

            _formatCtx = formatCtx;

            _videoStream = ffmpeg.avformat_new_stream(_formatCtx, codec);
            if (_videoStream == null)
            {
                throw CreateLibAvException("LIBAV_ENCODER_ERROR operation=avformat_new_stream msg=Stream allocation returned null.");
            }

            _videoCodecCtx = ffmpeg.avcodec_alloc_context3(codec);
            if (_videoCodecCtx == null)
            {
                throw CreateLibAvException("LIBAV_ENCODER_ERROR operation=avcodec_alloc_context3 msg=Codec context allocation returned null.");
            }

            ConfigureVideoCodecContext(_videoCodecCtx, options);

            // For MP4: SPS/PPS goes in moov atom via extradata (GLOBAL_HEADER).
            // For MPEG-TS: SPS/PPS must be inline with every IDR so each segment
            // is independently decodable after segment rotation.
            if (options.ContainerFormat != "mpegts" &&
                (_formatCtx->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
            {
                _videoCodecCtx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
            }

            ApplyEncoderPrivateOptions(_videoCodecCtx, options);
            InitializeHardwareFramesIfNeeded(options);

            ThrowIfError(ffmpeg.avcodec_open2(_videoCodecCtx, codec, null), "avcodec_open2");

            // After avcodec_open2, verify NVENC retained a valid hardware frames context.
            // Never mutate pix_fmt on an already-open D3D11 codec context; fail cleanly instead.
            if (_useHardwareFrames &&
                _hwFramesCtx == null &&
                _videoCodecCtx->hw_frames_ctx != null)
            {
                _hwFramesCtx = ffmpeg.av_buffer_ref(_videoCodecCtx->hw_frames_ctx);
                if (_hwFramesCtx == null)
                {
                    throw CreateLibAvException(
                        "LIBAV_ENCODER_ERROR operation=post_open2_frames_ref msg=Failed to reference codec hw_frames_ctx after avcodec_open2.");
                }

                Logger.Log("LIBAV_ENCODER_HW_FRAMES mode=d3d11va_nvenc_managed frames_ctx_from_codec=true");
            }
            else if (_useHardwareFrames &&
                     _videoCodecCtx->hw_frames_ctx == null)
            {
                throw CreateLibAvException(
                    "LIBAV_ENCODER_ERROR operation=post_open2 msg=Codec opened in D3D11 hardware mode without hw_frames_ctx.");
            }

            _videoStream->time_base = _videoCodecCtx->time_base;
            _cachedVideoTimeBase = _videoCodecCtx->time_base;
            _videoStream->avg_frame_rate = _videoCodecCtx->framerate;
            _videoStream->r_frame_rate = _videoCodecCtx->framerate;

            ThrowIfError(
                ffmpeg.avcodec_parameters_from_context(_videoStream->codecpar, _videoCodecCtx),
                "avcodec_parameters_from_context");

            InitializeVideoBitstreamFilterIfNeeded(options);
            InitializeAudioIfNeeded(options);
            InitializeMicrophoneIfNeeded(options);

            ThrowIfError(ffmpeg.avio_open2(&_formatCtx->pb, options.OutputPath, ffmpeg.AVIO_FLAG_WRITE, null, null), "avio_open2");

            AVDictionary* muxerOptions = null;
            try
            {
                ApplyMuxerOptions(options.ContainerFormat, options.FragmentedMp4, &muxerOptions, "open");
                ThrowIfError(ffmpeg.avformat_write_header(_formatCtx, &muxerOptions), "avformat_write_header");
                _headerWritten = true;
            }
            finally
            {
                ffmpeg.av_dict_free(&muxerOptions);
            }

            if (_useHardwareFrames)
            {
                _hwFrame = ffmpeg.av_frame_alloc();
                if (_hwFrame == null)
                {
                    throw CreateLibAvException("LIBAV_ENCODER_ERROR operation=av_frame_alloc(hw) msg=Hardware frame allocation returned null.");
                }

                _hwFrame->format = (int)AVPixelFormat.AV_PIX_FMT_D3D11;
                _hwFrame->width = options.Width;
                _hwFrame->height = options.Height;

                _videoFrame = ffmpeg.av_frame_alloc();
                if (_videoFrame == null)
                {
                    throw CreateLibAvException("LIBAV_ENCODER_ERROR operation=av_frame_alloc msg=Frame allocation returned null.");
                }

                var swFormat = options.IsP010 ? AVPixelFormat.AV_PIX_FMT_P010LE : AVPixelFormat.AV_PIX_FMT_NV12;
                _videoFrame->format = (int)swFormat;
                _videoFrame->width = options.Width;
                _videoFrame->height = options.Height;
                // Skip av_frame_get_buffer on the GPU path (~25 MB at 4K P010); SendVideoFrame
                // allocates the CPU backing buffer lazily if a software frame is ever submitted.
            }
            else
            {
                _videoFrame = ffmpeg.av_frame_alloc();
                if (_videoFrame == null)
                {
                    throw CreateLibAvException("LIBAV_ENCODER_ERROR operation=av_frame_alloc msg=Frame allocation returned null.");
                }

                _videoFrame->format = (int)_videoCodecCtx->pix_fmt;
                _videoFrame->width = options.Width;
                _videoFrame->height = options.Height;
                ThrowIfError(ffmpeg.av_frame_get_buffer(_videoFrame, 32), "av_frame_get_buffer");
            }

            _packet = ffmpeg.av_packet_alloc();
            if (_packet == null)
            {
                throw CreateLibAvException("LIBAV_ENCODER_ERROR operation=av_packet_alloc msg=Packet allocation returned null.");
            }

            _nextVideoPts = 0;
            _sessionEncodedVideoFrames = 0;
            _audio.NextPts = 0;
            _mic.NextPts = 0;
            _encodedFrameCount = 0;
            _droppedFrameCount = 0;
            _videoPacketsWritten = 0;
            _audioSamplesReceived = 0;
            _micSamplesReceived = 0;
            _lastSyncLogVideoFrame = 0;
            _driftCorrectionAppliedSamples = 0;
            _audio.LastDriftCorrectionVideoFrame = 0;
            _mic.LastDriftCorrectionVideoFrame = 0;
            _lastAudioInputTimestamp = 0;
            _videoPtsSkippedByAudioLock = 0;
            _videoPtsSkipEvents = 0;
            _lastVideoLeadsAudioLogFrame = 0;
            ResetAudioClockLockWindow();
            _audio.AccumulatorBytes = 0;
            _audio.BufferedSamples = 0;
            _mic.AccumulatorBytes = 0;
            _mic.BufferedSamples = 0;
            _flushSent = false;
            _isOpen = true;

            Logger.Log(
                $"LIBAV_ENCODER_OPEN codec='{options.CodecName}' output='{options.OutputPath}' " +
                $"width={options.Width} height={options.Height} fps={options.FrameRate.ToString("0.###", CultureInfo.InvariantCulture)} " +
                $"bitrate={options.BitRate} pix_fmt='{(options.IsP010 ? "p010le" : "nv12")}' hdr={options.HdrEnabled} split_encode='{SplitEncodeModeParser.ToWireString(options.SplitEncodeMode)}' " +
                $"audio={options.AudioEnabled} audio_rate={options.AudioSampleRate} audio_channels={options.AudioChannels} audio_bitrate={options.AudioBitRate} " +
                $"microphone={options.MicrophoneEnabled} mic_rate={options.MicrophoneSampleRate} mic_channels={options.MicrophoneChannels} mic_bitrate={options.MicrophoneBitRate} " +
                $"hw_frames={_useHardwareFrames}");
        }
        catch
        {
            CleanupResources(writeTrailer: false);
            throw;
        }
    }

    private void ConfigureVideoCodecContext(AVCodecContext* codecContext, LibAvEncoderOptions options)
    {
        var frameRate = ResolveFrameRate(options);
        codecContext->width = options.Width;
        codecContext->height = options.Height;
        codecContext->time_base = Invert(frameRate);
        codecContext->framerate = frameRate;
        codecContext->pix_fmt = options.IsP010 ? AVPixelFormat.AV_PIX_FMT_P010LE : AVPixelFormat.AV_PIX_FMT_NV12;
        codecContext->bit_rate = options.BitRate;
        codecContext->gop_size = options.GopSize > 0 ? options.GopSize : Math.Max(1, (int)Math.Round(options.FrameRate * 2, MidpointRounding.AwayFromZero));
        codecContext->max_b_frames = 0;

        if (!options.HdrEnabled)
        {
            // MJPEG sources decode to full-range YUV (0-255). Without this flag,
            // NVENC treats the data as limited range (16-235), darkening the output.
            if (options.IsFullRangeInput)
            {
                codecContext->color_range = AVColorRange.AVCOL_RANGE_JPEG;
                codecContext->colorspace = AVColorSpace.AVCOL_SPC_BT709;
                codecContext->color_primaries = AVColorPrimaries.AVCOL_PRI_BT709;
                codecContext->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_BT709;
            }

            return;
        }

        codecContext->color_primaries = AVColorPrimaries.AVCOL_PRI_BT2020;
        codecContext->color_trc = AVColorTransferCharacteristic.AVCOL_TRC_SMPTE2084;
        codecContext->colorspace = AVColorSpace.AVCOL_SPC_BT2020_NCL;
        codecContext->color_range = AVColorRange.AVCOL_RANGE_MPEG;
    }

    private void ApplyEncoderPrivateOptions(AVCodecContext* codecContext, LibAvEncoderOptions options)
    {
        if (!options.CodecName.Contains("_nvenc", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var preset = MapNvencPreset(options.NvencPreset);
        ThrowIfError(ffmpeg.av_opt_set(codecContext->priv_data, "preset", preset, 0), "av_opt_set(preset)");
        if (options.ContainerFormat == "mpegts" || options.FragmentedMp4)
        {
            // Rotated files must start with their forced IDR, not delayed packets
            // from the previous segment. Regular MP4 recording keeps its usual delay.
            ThrowIfError(ffmpeg.av_opt_set_int(codecContext->priv_data, "delay", 0, 0), "av_opt_set_int(delay)");
        }

        if (!TryMapSplitEncodeMode(options.SplitEncodeMode, out var splitEncodeMode))
        {
            throw new InvalidOperationException($"Unknown split encode mode '{SplitEncodeModeParser.ToWireString(options.SplitEncodeMode)}'.");
        }

        if (SupportsSplitEncodeMode(options.CodecName))
        {
            ThrowIfError(
                ffmpeg.av_opt_set_int(codecContext->priv_data, "split_encode_mode", splitEncodeMode, 0),
                "av_opt_set_int(split_encode_mode)");
        }
        else if (splitEncodeMode is 2 or 3)
        {
            throw new InvalidOperationException(
                $"Split encode mode '{SplitEncodeModeParser.ToWireString(options.SplitEncodeMode)}' is not supported by codec '{options.CodecName}'.");
        }

        if (IsMpegTsParameterSetFilterCandidate(options) || options.FragmentedMp4)
        {
            ThrowIfError(
                ffmpeg.av_opt_set_int(codecContext->priv_data, "forced-idr", 1, 0),
                "av_opt_set_int(forced-idr)");
        }
    }

    private void InitializeVideoBitstreamFilterIfNeeded(LibAvEncoderOptions options)
    {
        var filterSpec = GetVideoBitstreamFilterSpec(options);
        if (filterSpec == null)
        {
            return;
        }

        AVBSFContext* bsfCtx = null;
        ThrowIfError(ffmpeg.av_bsf_list_parse_str(filterSpec, &bsfCtx), "av_bsf_list_parse_str");
        if (bsfCtx == null)
        {
            throw CreateLibAvException(
                $"LIBAV_ENCODER_BSF_INIT_FAIL codec='{options.CodecName}' filter='{filterSpec}' msg=Filter chain allocation returned null.");
        }

        _bsfCtx = bsfCtx;
        ThrowIfError(ffmpeg.avcodec_parameters_from_context(_bsfCtx->par_in, _videoCodecCtx), "avcodec_parameters_from_context(bsf)");
        _bsfCtx->time_base_in = _videoCodecCtx->time_base;

        ThrowIfError(ffmpeg.av_bsf_init(_bsfCtx), "av_bsf_init");
        Logger.Log($"LIBAV_ENCODER_BSF_INIT codec='{options.CodecName}' filter='{filterSpec}' hdr={options.HdrEnabled}");
    }

    // Output rotation, final close, muxer options, and native resource release share encoder lifecycle state.
    public RotateOutputResult RotateOutput(string newPath)
    {
        EnsureOpen();

        if (string.IsNullOrWhiteSpace(newPath))
        {
            throw new ArgumentException("New output path is required.", nameof(newPath));
        }

        var options = _options ?? throw new InvalidOperationException("Encoder options are not initialized.");
        var previousPath = options.OutputPath;
        var previousEncodedFrames = _encodedFrameCount;

        var outputDirectory = Path.GetDirectoryName(Path.GetFullPath(newPath));
        if (!string.IsNullOrWhiteSpace(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        var operationStartedAt = Stopwatch.GetTimestamp();
        var drainMs = 0.0;
        var trailerMs = 0.0;
        var closeIoMs = 0.0;
        var openOutputMs = 0.0;
        var headerMs = 0.0;

        try
        {
            var phaseStartedAt = Stopwatch.GetTimestamp();
            if (_audio.CodecCtx != null)
            {
                // Do not flush partial AAC frames while rotating; partial flushes act
                // like end-of-stream for the encoder and break the next segment.
                DrainBufferedFrames(ref _audio, flushPartialFrame: false);
                DrainStreamEncoderPackets(ref _audio);
            }

            if (_mic.CodecCtx != null)
            {
                DrainBufferedFrames(ref _mic, flushPartialFrame: false);
                DrainStreamEncoderPackets(ref _mic);
            }

            DrainEncoderPackets();
            drainMs = Stopwatch.GetElapsedTime(phaseStartedAt).TotalMilliseconds;

            phaseStartedAt = Stopwatch.GetTimestamp();
            if (_headerWritten && _formatCtx != null)
            {
                ThrowIfError(ffmpeg.av_write_trailer(_formatCtx), "av_write_trailer(rotate)");
            }
            trailerMs = Stopwatch.GetElapsedTime(phaseStartedAt).TotalMilliseconds;

            // Capture totals after drains/trailer and before segment state reset.
            var previousTotalBytes = _totalBytesWritten;

            phaseStartedAt = Stopwatch.GetTimestamp();
            CloseCurrentOutputIo();
            FreeCurrentOutputContext();
            closeIoMs = Stopwatch.GetElapsedTime(phaseStartedAt).TotalMilliseconds;
            ReinitializeOutputContext(newPath, out openOutputMs, out headerMs);

            ResetSegmentRuntimeState();
            _options = options with { OutputPath = newPath };

            Logger.Log(
                $"LIBAV_ENCODER_ROTATE old_output='{previousPath}' new_output='{newPath}' frames={previousEncodedFrames} bytes={previousTotalBytes}");
            return new RotateOutputResult(previousPath, previousEncodedFrames, previousTotalBytes);
        }
        catch (Exception ex)
        {
            // Validation above leaves the current output usable. Once native
            // draining starts, a failed write or close cannot safely be retried.
            _isOpen = false;
            Logger.Log($"LIBAV_ENCODER_ROTATE_FAILED path='{newPath}' error={ex.Message}");
            throw;
        }
        finally
        {
            PublishMuxPhaseTiming("rotate", drainMs, trailerMs, closeIoMs, openOutputMs, headerMs, operationStartedAt);
        }
    }

    private void CloseCurrentOutputIo()
    {
        if (_formatCtx == null || _formatCtx->pb == null)
        {
            return;
        }

        ThrowIfError(ffmpeg.avio_closep(&_formatCtx->pb), "avio_closep(rotate)");
    }

    private void FreeCurrentOutputContext()
    {
        if (_formatCtx == null)
        {
            return;
        }

        ffmpeg.avformat_free_context(_formatCtx);
        _formatCtx = null;
        _videoStream = null;
        _audio.Stream = null;
        _mic.Stream = null;
        _headerWritten = false;
    }

    private void ReinitializeOutputContext(string outputPath, out double openOutputMs, out double headerMs)
    {
        openOutputMs = 0;
        headerMs = 0;
        var containerFormat = _options?.ContainerFormat ?? "mp4";
        AVFormatContext* formatCtx = null;
        ThrowIfError(
            ffmpeg.avformat_alloc_output_context2(&formatCtx, null, containerFormat, outputPath),
            "avformat_alloc_output_context2(rotate)");
        if (formatCtx == null)
        {
            throw CreateLibAvException(
                "LIBAV_ENCODER_ERROR operation=avformat_alloc_output_context2(rotate) msg=Output context allocation returned null.");
        }

        _formatCtx = formatCtx;
        ReinitializeVideoStream();
        ReinitializeAudioStream();
        ReinitializeMicrophoneStream();
        ReinitializeVideoBitstreamFilter();

        var phaseStartedAt = Stopwatch.GetTimestamp();
        ThrowIfError(ffmpeg.avio_open2(&_formatCtx->pb, outputPath, ffmpeg.AVIO_FLAG_WRITE, null, null), "avio_open2(rotate)");
        openOutputMs = Stopwatch.GetElapsedTime(phaseStartedAt).TotalMilliseconds;

        AVDictionary* muxerOptions = null;
        try
        {
            phaseStartedAt = Stopwatch.GetTimestamp();
            ApplyMuxerOptions(containerFormat, _options?.FragmentedMp4 ?? false, &muxerOptions, "rotate");
            ThrowIfError(ffmpeg.avformat_write_header(_formatCtx, &muxerOptions), "avformat_write_header(rotate)");
            _headerWritten = true;
            headerMs = Stopwatch.GetElapsedTime(phaseStartedAt).TotalMilliseconds;
        }
        finally
        {
            ffmpeg.av_dict_free(&muxerOptions);
        }
    }

    private void ReinitializeVideoStream()
    {
        if (_formatCtx == null || _videoCodecCtx == null)
        {
            throw new InvalidOperationException("Video rotation state is not initialized.");
        }

        _videoStream = ffmpeg.avformat_new_stream(_formatCtx, null);
        if (_videoStream == null)
        {
            throw CreateLibAvException("LIBAV_ENCODER_ERROR operation=avformat_new_stream(rotate_video) msg=Stream allocation returned null.");
        }

        ThrowIfError(
            ffmpeg.avcodec_parameters_from_context(_videoStream->codecpar, _videoCodecCtx),
            "avcodec_parameters_from_context(rotate_video)");
        _videoStream->time_base = _videoCodecCtx->time_base;
        _videoStream->avg_frame_rate = _videoCodecCtx->framerate;
        _videoStream->r_frame_rate = _videoCodecCtx->framerate;
    }

    private void ReinitializeAudioStream()
    {
        if (_formatCtx == null || _audio.CodecCtx == null)
        {
            return;
        }

        _audio.Stream = ffmpeg.avformat_new_stream(_formatCtx, null);
        if (_audio.Stream == null)
        {
            throw CreateLibAvException("LIBAV_ENCODER_ERROR operation=avformat_new_stream(rotate_audio) msg=Stream allocation returned null.");
        }

        ThrowIfError(
            ffmpeg.avcodec_parameters_from_context(_audio.Stream->codecpar, _audio.CodecCtx),
            "avcodec_parameters_from_context(rotate_audio)");
        _audio.Stream->time_base = _audio.CodecCtx->time_base;
    }

    private void ReinitializeMicrophoneStream()
    {
        if (_formatCtx == null || _mic.CodecCtx == null)
        {
            return;
        }

        _mic.Stream = ffmpeg.avformat_new_stream(_formatCtx, null);
        if (_mic.Stream == null)
        {
            throw CreateLibAvException("LIBAV_ENCODER_ERROR operation=avformat_new_stream(rotate_mic) msg=Stream allocation returned null.");
        }

        ThrowIfError(
            ffmpeg.avcodec_parameters_from_context(_mic.Stream->codecpar, _mic.CodecCtx),
            "avcodec_parameters_from_context(rotate_mic)");
        _mic.Stream->time_base = _mic.CodecCtx->time_base;
    }

    private void ReinitializeVideoBitstreamFilter()
    {
        if (_bsfCtx != null)
        {
            var existingBsf = _bsfCtx;
            ffmpeg.av_bsf_free(&existingBsf);
            _bsfCtx = null;
        }

        var options = _options;
        if (options != null)
        {
            InitializeVideoBitstreamFilterIfNeeded(options);
        }
    }

    private void ResetSegmentRuntimeState()
    {
        // Keep PTS and AAC accumulators continuous across segment boundaries:
        // encoders may still emit packets from before the rotation.
        _forceNextKeyframe = true;
        _encodedFrameCount = 0;
        _droppedFrameCount = 0;
        _audioSamplesReceived = 0;
        _micSamplesReceived = 0;
        _lastSyncLogVideoFrame = 0;
        _driftCorrectionAppliedSamples = 0;
        _audio.LastDriftCorrectionVideoFrame = 0;
        _mic.LastDriftCorrectionVideoFrame = 0;
        _totalBytesWritten = 0;
        _flushSent = false;
    }

    private static unsafe void ApplyMuxerOptions(
        string containerFormat,
        bool fragmentedMp4,
        AVDictionary** muxerOptions,
        string operation)
    {
        if (containerFormat == "mpegts")
        {
            // AAC priming starts before video PTS zero. Preserve the encoder clock
            // instead of shifting only the first segment to make its audio positive.
            ThrowIfError(ffmpeg.av_dict_set(muxerOptions, "avoid_negative_ts", "disabled", 0), $"av_dict_set(avoid_negative_ts,{operation})");
            return;
        }

        if (containerFormat != "mp4")
        {
            return;
        }

        if (fragmentedMp4)
        {
            ThrowIfError(
                ffmpeg.av_dict_set(muxerOptions, "movflags", "frag_keyframe+empty_moov", 0),
                $"av_dict_set(movflags,{operation})");
            // Keep active Flashback playback A/V interleaving tight. Keyframe-only
            // fragmentation can batch about a GOP of video before matching audio.
            ThrowIfError(ffmpeg.av_dict_set(muxerOptions, "frag_duration", "100000", 0), $"av_dict_set(frag_duration,{operation})");
            ThrowIfError(ffmpeg.av_dict_set(muxerOptions, "flush_packets", "1", 0), $"av_dict_set(flush_packets,{operation})");
        }
    }

    public void FlushAndClose()
    {
        if (!_isOpen && _formatCtx == null && _videoCodecCtx == null && _audio.CodecCtx == null && _mic.CodecCtx == null)
        {
            return;
        }

        if (!_isOpen)
        {
            // A failed native rotation can leave codec buffers alive after its
            // output streams or I/O have closed. Release them without draining
            // more packets or attempting another trailer on that invalid output.
            CleanupResources(writeTrailer: false);
            return;
        }

        Exception? firstFailure = null;

        void RunFinalizationStep(string stage, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                firstFailure ??= new InvalidOperationException(
                    $"Libav recording finalization failed during {stage}: {ex.Message}",
                    ex);
                Logger.Log(
                    $"LIBAV_ENCODER_FINALIZE_FAIL stage={stage} type={ex.GetType().Name} msg='{ex.Message}'");
            }
        }

        RunFinalizationStep("video_flush", () =>
        {
            if (_isOpen && !_flushSent)
            {
                var flushResult = ffmpeg.avcodec_send_frame(_videoCodecCtx, null);
                if (flushResult != ffmpeg.AVERROR_EOF)
                {
                    ThrowIfError(flushResult, "avcodec_send_frame(flush)");
                    _flushSent = true;
                }

                DrainEncoderPackets();
            }
        });

        RunFinalizationStep("audio_flush", () =>
        {
            if (_audio.CodecCtx != null)
            {
                FlushPendingStreamSamples(ref _audio, "audio_flush",
                    trackDriftCorrection: true, DriftCorrectionThresholdMs);

                var flushResult = ffmpeg.avcodec_send_frame(_audio.CodecCtx, null);
                if (flushResult != ffmpeg.AVERROR_EOF)
                {
                    ThrowIfError(flushResult, "avcodec_send_frame(audio_flush)");
                }

                DrainStreamEncoderPackets(ref _audio);
            }
        });

        RunFinalizationStep("microphone_flush", () =>
        {
            if (_mic.CodecCtx != null)
            {
                FlushPendingStreamSamples(ref _mic, "mic_flush",
                    trackDriftCorrection: false, MicDriftCorrectionThresholdMs);

                var flushResult = ffmpeg.avcodec_send_frame(_mic.CodecCtx, null);
                if (flushResult != ffmpeg.AVERROR_EOF)
                {
                    ThrowIfError(flushResult, "avcodec_send_frame(mic_flush)");
                }

                DrainStreamEncoderPackets(ref _mic);
            }
        });

        RunFinalizationStep("trailer_and_close", () => CleanupResources(writeTrailer: true));

        if (firstFailure != null)
        {
            throw firstFailure;
        }
    }

    public void Dispose()
    {
        FlushAndClose();
    }

    private void CleanupResources(bool writeTrailer)
    {
        var operationStartedAt = Stopwatch.GetTimestamp();
        var trailerMs = 0.0;
        var outputPath = _options?.OutputPath;
        var normalClose = _isOpen;
        Exception? nativeCloseFailure = null;

        try
        {
            if (writeTrailer && _headerWritten && _formatCtx != null)
            {
                var phaseStartedAt = Stopwatch.GetTimestamp();
                var trailerResult = ffmpeg.av_write_trailer(_formatCtx);
                trailerMs = Stopwatch.GetElapsedTime(phaseStartedAt).TotalMilliseconds;
                if (trailerResult < 0)
                {
                    var message =
                        $"LIBAV_ENCODER_ERROR operation=av_write_trailer code={trailerResult} msg='{GetErrorString(trailerResult)}'";
                    Logger.Log(message);
                    nativeCloseFailure = new InvalidOperationException(message);
                }
            }
        }
        finally
        {
            var finalMicSamplesReceived = ReleaseNativeResources(out var outputCloseFailure);
            nativeCloseFailure ??= outputCloseFailure;

            var outputBytes = 0L;
            if (!string.IsNullOrWhiteSpace(outputPath) && File.Exists(outputPath))
            {
                outputBytes = new FileInfo(outputPath).Length;
            }

            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                if (normalClose)
                {
                    Logger.Log(
                        $"LIBAV_ENCODER_CLOSE output='{outputPath}' frames={_encodedFrameCount} dropped={_droppedFrameCount} audio_samples={_audioSamplesReceived} mic_samples={finalMicSamplesReceived} file_bytes={outputBytes}");
                }
                else if (_headerWritten || _encodedFrameCount > 0 || outputBytes > 0)
                {
                    Logger.Log(
                        $"LIBAV_ENCODER_CLEANUP init_failed=true output='{outputPath}' frames={_encodedFrameCount} dropped={_droppedFrameCount} audio_samples={_audioSamplesReceived} mic_samples={finalMicSamplesReceived} file_bytes={outputBytes}");
                }
            }

            // Normal local recordings keep the standard moov-at-end layout.
            // Omitting +faststart avoids FFmpeg's file-sized relocation pass at
            // Stop while retaining an ordinary non-fragmented MP4 container.
            PublishMuxPhaseTiming(
                _options?.FragmentedMp4 == true ? "fragmented_close" : "normal_mp4_finalize",
                0,
                trailerMs,
                0,
                0,
                0,
                operationStartedAt);
        }

        if (writeTrailer && nativeCloseFailure != null)
        {
            throw nativeCloseFailure;
        }
    }

    private void PublishMuxPhaseTiming(
        string operation,
        double drainMs,
        double trailerMs,
        double closeIoMs,
        double openOutputMs,
        double headerMs,
        long operationStartedAt)
    {
        var timing = new MuxPhaseTimingSnapshot(
            operation,
            drainMs,
            trailerMs,
            closeIoMs,
            openOutputMs,
            headerMs,
            Stopwatch.GetElapsedTime(operationStartedAt).TotalMilliseconds);
        Volatile.Write(ref _lastMuxPhaseTiming, timing);
        Logger.Log(
            $"LIBAV_MUX_PHASE operation={timing.Operation} drain_ms={timing.DrainMs:F1} trailer_ms={timing.TrailerMs:F1} " +
            $"close_io_ms={timing.CloseIoMs:F1} open_output_ms={timing.OpenOutputMs:F1} header_ms={timing.HeaderMs:F1} total_ms={timing.TotalMs:F1}");
    }

    private long ReleaseNativeResources(out Exception? outputCloseFailure)
    {
        outputCloseFailure = null;
        if (_formatCtx != null && _formatCtx->pb != null)
        {
            var closeResult = ffmpeg.avio_closep(&_formatCtx->pb);
            if (closeResult < 0)
            {
                var message =
                    $"LIBAV_ENCODER_ERROR operation=avio_closep code={closeResult} msg='{GetErrorString(closeResult)}'";
                Logger.Log(message);
                outputCloseFailure = new InvalidOperationException(message);
            }
        }

        if (_bsfCtx != null)
        {
            var bsfCtx = _bsfCtx;
            ffmpeg.av_bsf_free(&bsfCtx);
            _bsfCtx = null;
        }

        if (_packet != null)
        {
            var packet = _packet;
            ffmpeg.av_packet_free(&packet);
            _packet = null;
        }

        if (_audio.CodecCtx != null)
        {
            var audioCodecCtx = _audio.CodecCtx;
            ffmpeg.avcodec_free_context(&audioCodecCtx);
            _audio.CodecCtx = null;
        }

        if (_mic.CodecCtx != null)
        {
            var micCodecCtx = _mic.CodecCtx;
            ffmpeg.avcodec_free_context(&micCodecCtx);
            _mic.CodecCtx = null;
        }

        // Close NVENC before releasing _hwPoolTextures and hardware contexts: NVENC caches
        // registered D3D11 surfaces and unregisters them inside avcodec_free_context.
        if (_videoCodecCtx != null)
        {
            var videoCodecCtx = _videoCodecCtx;
            ffmpeg.avcodec_free_context(&videoCodecCtx);
            _videoCodecCtx = null;
        }

        if (_hwFrame != null)
        {
            var hwFrame = _hwFrame;
            ffmpeg.av_frame_free(&hwFrame);
            _hwFrame = null;
        }

        ReleaseRetainedHardwareContexts();

        _useHardwareFrames = false;

        if (_hwPoolTextures != null)
        {
            for (var i = 0; i < _hwPoolTextures.Length; i++)
            {
                if (_hwPoolTextures[i] != IntPtr.Zero)
                {
                    Marshal.Release(_hwPoolTextures[i]);
                    _hwPoolTextures[i] = IntPtr.Zero;
                }
            }

            _hwPoolTextures = null;
        }

        if (_audio.Frame != null)
        {
            var audioFrame = _audio.Frame;
            ffmpeg.av_frame_free(&audioFrame);
            _audio.Frame = null;
        }

        if (_mic.Frame != null)
        {
            var micFrame = _mic.Frame;
            ffmpeg.av_frame_free(&micFrame);
            _mic.Frame = null;
        }

        if (_videoFrame != null)
        {
            var videoFrame = _videoFrame;
            ffmpeg.av_frame_free(&videoFrame);
            _videoFrame = null;
        }

        if (_audio.SwrCtx != null)
        {
            var swrCtx = _audio.SwrCtx;
            ffmpeg.swr_free(&swrCtx);
            _audio.SwrCtx = null;
        }

        if (_mic.SwrCtx != null)
        {
            var micSwrCtx = _mic.SwrCtx;
            ffmpeg.swr_free(&micSwrCtx);
            _mic.SwrCtx = null;
        }

        if (_audio.InputAccumulatorBuffer != null)
        {
            ffmpeg.av_free(_audio.InputAccumulatorBuffer);
            _audio.InputAccumulatorBuffer = null;
        }

        if (_audio.SampleQueueBuffer != null)
        {
            ffmpeg.av_free(_audio.SampleQueueBuffer);
            _audio.SampleQueueBuffer = null;
        }

        if (_mic.InputAccumulatorBuffer != null)
        {
            ffmpeg.av_free(_mic.InputAccumulatorBuffer);
            _mic.InputAccumulatorBuffer = null;
        }

        if (_mic.SampleQueueBuffer != null)
        {
            ffmpeg.av_free(_mic.SampleQueueBuffer);
            _mic.SampleQueueBuffer = null;
        }

        if (_formatCtx != null)
        {
            ffmpeg.avformat_free_context(_formatCtx);
            _formatCtx = null;
        }

        _videoStream = null;
        _audio.Stream = null;
        _mic.Stream = null;
        _audio.FrameSize = 0;
        _mic.FrameSize = 0;
        _audio.AccumulatorCapacity = 0;
        _audio.SampleQueueCapacity = 0;
        _mic.AccumulatorCapacity = 0;
        _mic.SampleQueueCapacity = 0;
        _audio.AccumulatorBytes = 0;
        _audio.BufferedSamples = 0;
        _mic.AccumulatorBytes = 0;
        _mic.BufferedSamples = 0;
        _nextVideoPts = 0;
        _sessionEncodedVideoFrames = 0;
        _audio.NextPts = 0;
        _mic.NextPts = 0;
        _lastAudioInputTimestamp = 0;
        ResetAudioClockLockWindow();
        // Finalization reads these counters after native resources are closed.
        // Keep microphone totals just like game-audio totals until the next initialization.
        var finalMicSamplesReceived = _micSamplesReceived;
        _mic.CachedTimeBase = default;
        _isOpen = false;
        _headerWritten = false;
        _flushSent = false;

        return finalMicSamplesReceived;
    }

    private void ReleaseRetainedHardwareContexts()
    {
        if (_hwFramesCtx != null)
        {
            var hwFramesCtx = _hwFramesCtx;
            ffmpeg.av_buffer_unref(&hwFramesCtx);
            _hwFramesCtx = null;
        }

        if (_hwDeviceCtx != null)
        {
            var hwDeviceCtx = _hwDeviceCtx;
            ffmpeg.av_buffer_unref(&hwDeviceCtx);
            _hwDeviceCtx = null;
        }
    }
}

internal sealed record LibAvEncoderOptions
{
    public required string OutputPath { get; init; }
    public string ContainerFormat { get; init; } = "mp4";
    public required string CodecName { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required double FrameRate { get; init; }
    public int? FrameRateNumerator { get; init; }
    public int? FrameRateDenominator { get; init; }
    public required uint BitRate { get; init; }
    public required bool IsP010 { get; init; }
    public NvencPreset NvencPreset { get; init; } = NvencPreset.Auto;
    public SplitEncodeMode SplitEncodeMode { get; init; } = SplitEncodeMode.Auto;
    public int GopSize { get; init; } = -1;
    /// <summary>
    /// Use frag_keyframe+empty_moov instead of the normal moov-at-end MP4 layout.
    /// Required for flashback segments that are read while still being written.
    /// </summary>
    public bool FragmentedMp4 { get; init; }
    public bool AudioEnabled { get; init; }
    public int AudioSampleRate { get; init; } = 48_000;
    public int AudioChannels { get; init; } = 2;
    public int AudioBitRate { get; init; } = 320_000;
    public bool MicrophoneEnabled { get; init; }
    public int MicrophoneSampleRate { get; init; } = 48_000;
    public int MicrophoneChannels { get; init; } = 2;
    public int MicrophoneBitRate { get; init; } = 320_000;
    public bool HdrEnabled { get; init; }
    public bool IsFullRangeInput { get; init; }
    public string? HdrMasterDisplayMetadata { get; init; }
    public int HdrMaxCll { get; init; }
    public int HdrMaxFall { get; init; }
    public IntPtr D3D11DevicePtr { get; init; }
    public IntPtr D3D11DeviceContextPtr { get; init; }

    /// <summary>
    /// Lock video PTS to the audio sample clock. Audio PTS is a sample counter and video
    /// PTS a frame counter; frames lost before the sink (capture stalls and restarts)
    /// leave audio ahead of the picture for the rest of the session. With this on, a
    /// lead of two frames or more that persists across a whole evaluation window moves
    /// the next frame's PTS up to the audio time. Audio is never resampled or padded;
    /// a persistent video lead (missing audio) is logged only. Flashback segments turn
    /// this on; recordings keep their existing timestamps.
    /// </summary>
    public bool LockVideoPtsToAudioClock { get; init; }

    /// <summary>
    /// Optional live count of video frames accepted by the owning sink and still queued ahead
    /// of this encoder. Added to the encoded video position when evaluating
    /// <see cref="LockVideoPtsToAudioClock"/> so transient encoder backlogs do not trigger
    /// false video PTS skips.
    /// </summary>
    public Func<int>? PendingVideoFrameCount { get; init; }
}

internal readonly record struct RotateOutputResult(string PreviousPath, long PreviousEncodedFrames, long PreviousTotalBytes);
