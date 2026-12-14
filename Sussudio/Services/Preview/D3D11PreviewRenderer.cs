using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Sussudio.Models;
using Sussudio.Services.Contracts;
using Sussudio.Services.Performance;
using Sussudio.Services.Runtime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32.SafeHandles;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sussudio.Services.Preview;

internal readonly record struct PreviewDisplayClockSnapshot(
    long LastPresentTick,
    long FrameIntervalTicks,
    double ExpectedFrameIntervalMs,
    int SampleCount);

internal interface IPreviewDisplayClock
{
    bool TryGetDisplayClock(out PreviewDisplayClockSnapshot snapshot);
}

internal interface IPreviewFrameQueueControl
{
    int DropPendingFrames(string reason);
}

internal sealed partial class D3D11PreviewRenderer : IPreviewFrameSink, IPreviewGpuTextureLeaseSink, IPreviewFrameQueueControl, IPreviewDisplayClock, IDisposable
{
    [ComImport]
    [Guid("63aad0b8-7c24-40ff-85a8-640d944cc325")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISwapChainPanelNative
    {
        void SetSwapChain(IntPtr swapChain);
    }

    private const string RendererModeNone = "None";
    private const string RendererModeVideoProcessor = "D3D11VideoProcessor";
    private const string RendererModeHdrPassthrough = "HdrPassthrough";

    private readonly SwapChainPanel _panel;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly object _lifecycleLock = new();
    private object? _swapChainTransformLock = new();
    private readonly ManualResetEventSlim _frameReadyEvent = new(false);
    private readonly ConcurrentQueue<PendingFrame> _pendingFrames = new();

    // Wait before upload/render, keeping Present(1) from consuming a full frame
    // interval after that work at 4K120. Keep the compositor queue shallow and
    // retain overrides for measurements on other machines or display modes.
    private readonly int _presentSyncInterval = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_PRESENT_SYNC_INTERVAL", 1, 0, 1);
    private readonly int _dxgiMaxFrameLatency = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_DXGI_MAX_FRAME_LATENCY", 1, 1, 3);
    private readonly int _swapChainBufferCount = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_SWAPCHAIN_BUFFER_COUNT", 2, 2, 4);
    private readonly int _maxPendingFrames = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_RENDER_QUEUE_DEPTH", 4, 1, 8);
    private readonly bool _waitableSwapChainEnabled = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_WAITABLE_SWAPCHAIN", 1, 0, 1) != 0;
    private readonly bool _externalInputViewCacheEnabled = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_INPUT_VIEW_CACHE", 1, 0, 1) != 0;
    private readonly bool _dxgiFrameStatisticsEnabled = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_DXGI_FRAME_STATS", 1, 0, 1) != 0;
    private readonly int _dxgiFrameStatisticsSampleIntervalFrames = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_DXGI_FRAME_STATS_SAMPLE_INTERVAL", 2, 1, 120);
    private readonly bool _dxgiFrameStatisticsDwmFlushEnabled = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_DXGI_FRAME_STATS_DWM_FLUSH", 0, 0, 1) != 0;
    private readonly bool _compositionModeProbeEnabled = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_COMPOSITION_MODE_PROBE", 0, 0, 1) != 0;
    private string _lastCompositionProbeState = string.Empty;
    private readonly double _slowFrameDiagnosticThresholdMs = EnvironmentHelpers.GetDoubleFromEnv("SUSSUDIO_PREVIEW_SLOW_FRAME_THRESHOLD_MS", 0, 0, 1000);
    private readonly bool _mediaPresentDurationEnabled = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_MEDIA_PRESENT_DURATION", 0, 0, 1) != 0;
    private readonly bool _renderStaleDropEnabled = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_RENDER_STALE_DROP", 1, 0, 1) != 0;
    private readonly int _inputTextureRingSize = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_INPUT_TEXTURE_RING", 3, 1, 4);
    private readonly string _renderMmcssTask = Environment.GetEnvironmentVariable("SUSSUDIO_PREVIEW_RENDER_MMCSS_TASK") ?? "Playback";
    private readonly int _renderMmcssPriority = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_RENDER_MMCSS_PRIORITY", 1, -2, 2);
    private readonly int _nativeStopFenceTimeoutMs = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_NATIVE_STOP_FENCE_TIMEOUT_MS", 1000, 100, 10000);
    private readonly int _renderThreadStopTimeoutMs = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_RENDER_THREAD_STOP_TIMEOUT_MS", 3000, 500, 30000);
    // Fault injection for the wedged-renderer live check: the Nth renderer started in this process holds its render
    // thread inside its first video-processor creation, within the native-call fence where the observed wedge sat,
    // for WedgeFaultHoldMs. It stands in for a driver or compositor call that does not return. 0 (default) is off.
    private readonly int _wedgeFaultRendererStart = EnvironmentHelpers.GetIntFromEnv("SUSSUDIO_PREVIEW_FAULT_WEDGE_RENDERER_START", 0, 0, 1000);
    private const int WedgeFaultHoldMs = 30_000;
    private static int _rendererStartCount;
    private bool _wedgeFaultArmed;

    private int _naturalWidth;
    private int _naturalHeight;
    private Thread? _renderThread;
    private int _disposed;
    private int _isRendering;
    private int _startupWidth;
    private int _startupHeight;
    private double _startupFps = 60.0;

    private const int CadenceWindowSeconds = 20;


    private string _inputColorSpaceLabel = "Unknown";
    private string _outputColorSpaceLabel = "Unknown";
    private string _rendererMode = RendererModeNone;

    private int _configuredInputWidth;
    private int _configuredInputHeight;
    private int _configuredOutputWidth;
    private int _configuredOutputHeight;
    private int _requestedOutputWidth;
    private int _requestedOutputHeight;
    private long _lastPanelSizeChangeTick;
    private long _lastOutputResizeTick;
    private long _outputResizeCount;
    private int _layoutTransitionActiveCount;
    private long _layoutTransitionStartedTick;
    private Format _configuredInputFormat = Format.Unknown;
    private bool _configuredHdr;
    private bool _fullRangeInput;
    private bool _hdrCapableSwapChain;
    private uint _outputFrameIndex;
    private int _hdrPassthroughEnabled;
    private int _swapChainColorSpaceDirty;
    private int _compositionTransformDirty;
    private int _pendingPostResizeTransformUpdate;
    private bool _hasAppliedCompositionTransform;
    private float _lastAppliedTransformScale;
    private float _lastAppliedTransformOffsetX;
    private float _lastAppliedTransformOffsetY;
    private int _panelPixelWidth = 1;
    private int _panelPixelHeight = 1;
    private double _panelLogicalWidth = 1.0;
    private double _panelLogicalHeight = 1.0;
    private double _rasterizationScale = 1.0;
    private int _swapChainBound; // Cleared only after the UI acknowledges unbind.
    private SwapChainUnbindRequest? _pendingSwapChainUnbind;
    private int _renderThreadCleanupPending;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;
    private SafeWaitHandle? _frameLatencyWaitHandle;
    private bool _frameLatencyTokenAcquired;
    private int _stopRequested;
    private int _inNativeCall; // 1 while render thread is between guard-check and Present return
    private int _pendingFrameCount;
    private bool _loggedNv12ShaderMissing;
    private int _lastNv12IsHdr = -1; // tri-state: -1 = unset, 0 = SDR, 1 = HDR

    private sealed class PendingFrame : IDisposable
    {
        public PendingFrame(
            ID3D11Texture2D? d3dTexture,
            int d3dSubresourceIndex,
            byte[]? rawData,
            int rawDataLength,
            int width,
            int height,
            bool isHdr,
            long arrivalTick,
            long sourceSequenceNumber = -1,
            long previewPresentId = 0,
            long schedulerSubmitTick = 0,
            long sourcePtsTicks = 0,
            PooledVideoFrameLease? frameLease = null,
            IntPtr d3dTextureY = default,
            IntPtr d3dTextureUV = default,
            ID3D11Texture2D? d3dTextureYObject = null,
            ID3D11Texture2D? d3dTextureUVObject = null,
            bool countForPresentCadence = true)
        {
            D3DTexture = d3dTexture;
            D3DSubresourceIndex = Math.Max(0, d3dSubresourceIndex);
            RawData = rawData;
            RawDataLength = rawDataLength;
            Width = width;
            Height = height;
            IsHdr = isHdr;
            ArrivalTick = arrivalTick;
            SourceSequenceNumber = sourceSequenceNumber;
            PreviewPresentId = previewPresentId;
            SourcePtsTicks = sourcePtsTicks;
            SchedulerSubmitTick = schedulerSubmitTick;
            FrameLease = frameLease;
            D3DTextureY = d3dTextureY;
            D3DTextureUV = d3dTextureUV;
            D3DTextureYObject = d3dTextureYObject;
            D3DTextureUVObject = d3dTextureUVObject;
            CountForPresentCadence = countForPresentCadence;
        }

        public ID3D11Texture2D? D3DTexture { get; private set; }
        public int D3DSubresourceIndex { get; }
        public IntPtr D3DTextureY { get; private set; }
        public IntPtr D3DTextureUV { get; private set; }
        public ID3D11Texture2D? D3DTextureYObject { get; private set; }
        public ID3D11Texture2D? D3DTextureUVObject { get; private set; }
        public byte[]? RawData { get; private set; }
        public int RawDataLength { get; private set; }
        public PooledVideoFrameLease? FrameLease { get; private set; }
        public GpuVideoFrameLease? TextureLease { get; set; }
        public int Width { get; }
        public int Height { get; }
        public bool IsHdr { get; }
        public long ArrivalTick { get; }
        public long SourceSequenceNumber { get; }
        public long PreviewPresentId { get; }
        public long SourcePtsTicks { get; }
        public long SchedulerSubmitTick { get; }
        public bool CountForPresentCadence { get; }
        public long SubmissionGeneration { get; set; }

        /// <summary>QPC stamp taken as the frame joined the render queue; read on dequeue for preview.queue_dwell.</summary>
        public long EnqueueTick { get; set; }

        public void Dispose()
        {
            D3DTexture?.Dispose();
            D3DTexture = null;
            if (D3DTextureYObject != null)
            {
                D3DTextureYObject.Dispose();
                D3DTextureYObject = null;
                D3DTextureY = IntPtr.Zero;
            }
            else if (D3DTextureY != IntPtr.Zero)
            {
                Marshal.Release(D3DTextureY);
                D3DTextureY = IntPtr.Zero;
            }

            if (D3DTextureUVObject != null)
            {
                D3DTextureUVObject.Dispose();
                D3DTextureUVObject = null;
                D3DTextureUV = IntPtr.Zero;
            }
            else if (D3DTextureUV != IntPtr.Zero)
            {
                Marshal.Release(D3DTextureUV);
                D3DTextureUV = IntPtr.Zero;
            }

            if (RawData != null)
            {
                ArrayPool<byte>.Shared.Return(RawData);
                RawData = null;
                RawDataLength = 0;
            }

            FrameLease?.Dispose();
            FrameLease = null;

            TextureLease?.Dispose();
            TextureLease = null;
        }
    }

    public D3D11PreviewRenderer(SwapChainPanel panel, DispatcherQueue dispatcherQueue)
    {
        _panel = panel ?? throw new ArgumentNullException(nameof(panel));
        _dispatcherQueue = dispatcherQueue ?? throw new ArgumentNullException(nameof(dispatcherQueue));
    }

    public event Action? FirstFrameRendered;
    public event Action<string>? RenderThreadFailed;

    public long FramesSubmitted => Interlocked.Read(ref _framesSubmitted);
    public long FramesRendered => Interlocked.Read(ref _framesRendered);
    public long FramesDropped => Interlocked.Read(ref _framesDropped);
    public long RenderThreadFailureCount => Interlocked.Read(ref _renderThreadFailureCount);
    public int PendingFrameCount => Math.Max(0, Volatile.Read(ref _pendingFrameCount));
    public bool IsRendering => Volatile.Read(ref _isRendering) != 0;
    public bool IsHdrCapableSwapChain => _hdrCapableSwapChain;
    public string RendererMode => Volatile.Read(ref _rendererMode);
    public string LastRenderThreadFailureType => Volatile.Read(ref _lastRenderThreadFailureType);
    public string LastRenderThreadFailureMessage => Volatile.Read(ref _lastRenderThreadFailureMessage);
    public int LastRenderThreadFailureHResult => Volatile.Read(ref _lastRenderThreadFailureHResult);
    public string InputColorSpaceLabel => _inputColorSpaceLabel;
    public string OutputColorSpaceLabel => _outputColorSpaceLabel;
    public int PresentSyncInterval => _presentSyncInterval;
    public int DxgiMaxFrameLatency => _dxgiMaxFrameLatency;
    public int SwapChainBufferCount => _swapChainBufferCount;
    public bool WaitableSwapChainEnabled => _waitableSwapChainEnabled;
    public int NaturalWidth => Volatile.Read(ref _naturalWidth);
    public int NaturalHeight => Volatile.Read(ref _naturalHeight);
    public string SwapChainAddress
    {
        get
        {
            var address = Interlocked.Read(ref _swapChainAddress);
            return address == 0 ? string.Empty : $"0x{address:X}";
        }
    }

    public void SetHdrPassthroughEnabled(bool enabled)
    {
        Interlocked.Exchange(ref _hdrPassthroughEnabled, enabled ? 1 : 0);
        Interlocked.Exchange(ref _swapChainColorSpaceDirty, 1);
        SignalFrameReady("hdr_passthrough");
    }

    /// <summary>
    /// Set to true when the input NV12 data uses full range (0-255), e.g. from MJPEG/NVDEC decode.
    /// Must be set before frames are submitted. Affects VP input color space.
    /// </summary>
    public bool FullRangeInput
    {
        get => Volatile.Read(ref _fullRangeInput);
        set => Volatile.Write(ref _fullRangeInput, value);
    }

    public void SetLayoutTransitionActive(bool active)
    {
        if (active)
        {
            var count = Interlocked.Increment(ref _layoutTransitionActiveCount);
            if (count == 1)
            {
                Interlocked.Exchange(ref _layoutTransitionStartedTick, Environment.TickCount64);
            }

            return;
        }

        var decremented = Interlocked.Decrement(ref _layoutTransitionActiveCount);
        var remaining = PreviewOutputSizePolicy.ClampLayoutTransitionRefCount(decremented);
        if (decremented < 0)
        {
            Interlocked.Exchange(ref _layoutTransitionActiveCount, 0);
        }

        if (remaining == 0)
        {
            Interlocked.Exchange(ref _layoutTransitionStartedTick, 0);
            // Anchor the trailing settle window at transition end so swap-chain buffer
            // reallocation waits until DWM and XAML settle, while GPU composition scaling
            // keeps the surface crisp and artifact-free throughout.
            Interlocked.Exchange(ref _lastPanelSizeChangeTick, Environment.TickCount64);
            if (!TryApplyCompositionScaleTransformImmediate())
            {
                Interlocked.Exchange(ref _compositionTransformDirty, 1);
            }

            SignalFrameReady("layout_transition_end");
        }
    }

    public void OnPanelSizeChanged(double logicalWidth, double logicalHeight, double rasterizationScale)
    {
        if (logicalWidth <= 0 || logicalHeight <= 0 || rasterizationScale <= 0) return;

        var previousLogicalWidth = Volatile.Read(ref _panelLogicalWidth);
        var previousLogicalHeight = Volatile.Read(ref _panelLogicalHeight);
        var previousScale = Volatile.Read(ref _rasterizationScale);
        if (Math.Abs(logicalWidth - previousLogicalWidth) < 0.01 &&
            Math.Abs(logicalHeight - previousLogicalHeight) < 0.01 &&
            Math.Abs(rasterizationScale - previousScale) < 0.0001 &&
            Volatile.Read(ref _compositionTransformDirty) == 0 &&
            _hasAppliedCompositionTransform)
        {
            return;
        }

        Volatile.Write(ref _panelLogicalWidth, logicalWidth);
        Volatile.Write(ref _panelLogicalHeight, logicalHeight);
        var pixelWidth = Math.Max(1, (int)(logicalWidth * rasterizationScale));
        var pixelHeight = Math.Max(1, (int)(logicalHeight * rasterizationScale));

        Volatile.Write(ref _panelPixelWidth, pixelWidth);
        Volatile.Write(ref _panelPixelHeight, pixelHeight);
        Volatile.Write(ref _rasterizationScale, rasterizationScale);
        var target = PreviewOutputSizePolicy.Resolve(
            pixelWidth,
            pixelHeight,
            Math.Max(1, Volatile.Read(ref _naturalWidth)),
            Math.Max(1, Volatile.Read(ref _naturalHeight)));
        Volatile.Write(ref _requestedOutputWidth, target.Width);
        Volatile.Write(ref _requestedOutputHeight, target.Height);
        Interlocked.Exchange(ref _lastPanelSizeChangeTick, Environment.TickCount64);

        // Apply IDXGISwapChain2.MatrixTransform synchronously on the UI thread inside the
        // same XAML layout commit so SwapChainPanel never presents a 1-frame stale scale
        // during fullscreen transitions, drawer toggles, or interactive window resize.
        var appliedImmediate = TryApplyCompositionScaleTransformImmediate();
        if (appliedImmediate)
        {
            Interlocked.Exchange(ref _compositionTransformDirty, 0);
        }
        else
        {
            Interlocked.Exchange(ref _compositionTransformDirty, 1);
        }

        SignalFrameReady("panel_size_changed");
        Logger.Log($"D3D11_PREVIEW_PANEL_SIZE width={pixelWidth} height={pixelHeight} target={target.Width}x{target.Height} scale={rasterizationScale} syncTransform={appliedImmediate}.");
    }

    public void SubmitRawFrame(
        IntPtr data,
        int dataLength,
        int width,
        int height,
        bool isHdr,
        PreviewFrameTracking tracking)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopRequested) != 0)
        {
            return;
        }

        if (data == IntPtr.Zero || dataLength <= 0 || width <= 0 || height <= 0)
        {
            return;
        }

        var copied = ArrayPool<byte>.Shared.Rent(dataLength);
        try
        {
            Marshal.Copy(data, copied, 0, dataLength);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(copied);
            throw;
        }

        var frame = new PendingFrame(
            null,
            0,
            copied,
            dataLength,
            width,
            height,
            isHdr,
            tracking.ArrivalTick,
            tracking.SourceSequenceNumber,
            tracking.PreviewPresentId,
            tracking.SchedulerSubmitTick,
            tracking.SourcePtsTicks,
            countForPresentCadence: tracking.CountForPresentCadence);
        EnqueuePendingFrame(frame);
    }

    public void SubmitRawFrameLease(
        PooledVideoFrameLease frame,
        bool isHdr,
        PreviewFrameTracking tracking)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopRequested) != 0)
        {
            frame.Dispose();
            return;
        }

        if (frame.Length <= 0 || frame.Width <= 0 || frame.Height <= 0)
        {
            frame.Dispose();
            return;
        }

        EnqueuePendingFrame(new PendingFrame(
            null,
            0,
            null,
            frame.Length,
            frame.Width,
            frame.Height,
            isHdr,
            frame.ArrivalTick,
            frame.SequenceNumber,
            tracking.PreviewPresentId,
            tracking.SchedulerSubmitTick,
            sourcePtsTicks: tracking.SourcePtsTicks,
            frameLease: frame,
            countForPresentCadence: tracking.CountForPresentCadence));
    }

    public void SubmitTexture(
        IntPtr d3dTexture,
        int subresourceIndex,
        int width,
        int height,
        bool isHdr,
        PreviewFrameTracking tracking)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopRequested) != 0)
        {
            return;
        }

        if (d3dTexture == IntPtr.Zero || width <= 0 || height <= 0)
        {
            return;
        }

        if (Volatile.Read(ref _sharedDeviceActive) == 0)
        {
            throw new InvalidOperationException("Shared D3D11 device is not active for texture submission.");
        }

        IntPtr ownedTexturePtr = IntPtr.Zero;
        ID3D11Texture2D? texture = null;
        try
        {
            Marshal.AddRef(d3dTexture);
            ownedTexturePtr = d3dTexture;
            texture = new ID3D11Texture2D(ownedTexturePtr);
        }
        catch
        {
            texture?.Dispose();
            if (texture == null && ownedTexturePtr != IntPtr.Zero)
            {
                Marshal.Release(ownedTexturePtr);
            }

            throw;
        }

        var frame = new PendingFrame(
            texture,
            subresourceIndex,
            null,
            0,
            width,
            height,
            isHdr,
            tracking.ArrivalTick,
            tracking.SourceSequenceNumber,
            tracking.PreviewPresentId,
            tracking.SchedulerSubmitTick,
            tracking.SourcePtsTicks,
            countForPresentCadence: tracking.CountForPresentCadence);
        EnqueuePendingFrame(frame);
    }

    public void SubmitTextureLease(
        GpuVideoFrameLease textureLease,
        bool isHdr,
        PreviewFrameTracking tracking)
    {
        ArgumentNullException.ThrowIfNull(textureLease);

        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopRequested) != 0)
        {
            textureLease.Dispose();
            return;
        }

        var d3dTexture = textureLease.TexturePointer;
        var width = textureLease.Width;
        var height = textureLease.Height;
        if (d3dTexture == IntPtr.Zero || width <= 0 || height <= 0)
        {
            textureLease.Dispose();
            return;
        }

        if (Volatile.Read(ref _sharedDeviceActive) == 0)
        {
            textureLease.Dispose();
            throw new InvalidOperationException("Shared D3D11 device is not active for texture submission.");
        }

        IntPtr ownedTexturePtr = IntPtr.Zero;
        ID3D11Texture2D? texture = null;
        GpuVideoFrameLease? ownedLease = textureLease;
        try
        {
            Marshal.AddRef(d3dTexture);
            ownedTexturePtr = d3dTexture;
            texture = new ID3D11Texture2D(ownedTexturePtr);

            var frame = new PendingFrame(
                texture,
                textureLease.SubresourceIndex,
                null,
                0,
                width,
                height,
                isHdr,
                tracking.ArrivalTick,
                tracking.SourceSequenceNumber,
                tracking.PreviewPresentId,
                tracking.SchedulerSubmitTick,
                tracking.SourcePtsTicks,
                countForPresentCadence: tracking.CountForPresentCadence)
            {
                TextureLease = ownedLease
            };
            texture = null;
            ownedTexturePtr = IntPtr.Zero;
            ownedLease = null;
            EnqueuePendingFrame(frame);
        }
        finally
        {
            texture?.Dispose();
            if (texture == null && ownedTexturePtr != IntPtr.Zero)
            {
                Marshal.Release(ownedTexturePtr);
            }

            ownedLease?.Dispose();
        }
    }

    public void SubmitNv12PlaneTextures(
        IntPtr yTexturePtr,
        IntPtr uvTexturePtr,
        int width,
        int height,
        bool isHdr,
        PreviewFrameTracking tracking)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopRequested) != 0)
        {
            return;
        }

        if (yTexturePtr == IntPtr.Zero || uvTexturePtr == IntPtr.Zero || width <= 0 || height <= 0)
        {
            return;
        }

        if (_nv12ShaderCompileFailed)
        {
            if (!_loggedNv12ShaderMissing)
            {
                Logger.Log("D3D11_RENDERER_WARN NV12 pixel shader not available - frames will be dropped via this path");
                _loggedNv12ShaderMissing = true;
            }
            return;
        }

        if (Volatile.Read(ref _sharedDeviceActive) == 0)
        {
            throw new InvalidOperationException("Shared D3D11 device is not active for NV12 texture submission.");
        }

        // Log the first frame and any HDR/SDR transition through the NV12 plane path.
        var hdrInt = isHdr ? 1 : 0;
        var prev = Interlocked.Exchange(ref _lastNv12IsHdr, hdrInt);
        if (prev != hdrInt)
        {
            var prevLabel = prev == -1 ? "unset" : (prev == 1 ? "HDR" : "SDR");
            var curLabel = isHdr ? "HDR" : "SDR";
            Logger.Log($"D3D11_PREVIEW_NV12_HDR_TRANSITION from={prevLabel} to={curLabel} pathTag=PlaneTextures");
        }

        IntPtr ownedYTexturePtr = IntPtr.Zero;
        IntPtr ownedUvTexturePtr = IntPtr.Zero;
        ID3D11Texture2D? yTexture = null;
        ID3D11Texture2D? uvTexture = null;
        try
        {
            Marshal.AddRef(yTexturePtr);
            ownedYTexturePtr = yTexturePtr;
            yTexture = new ID3D11Texture2D(ownedYTexturePtr);

            Marshal.AddRef(uvTexturePtr);
            ownedUvTexturePtr = uvTexturePtr;
            uvTexture = new ID3D11Texture2D(ownedUvTexturePtr);

            EnqueueNv12Frame(
                ownedYTexturePtr,
                yTexture,
                ownedUvTexturePtr,
                uvTexture,
                width,
                height,
                isHdr,
                tracking);
        }
        catch
        {
            uvTexture?.Dispose();
            if (uvTexture == null && ownedUvTexturePtr != IntPtr.Zero)
            {
                Marshal.Release(ownedUvTexturePtr);
            }

            yTexture?.Dispose();
            if (yTexture == null && ownedYTexturePtr != IntPtr.Zero)
            {
                Marshal.Release(ownedYTexturePtr);
            }

            throw;
        }
    }

    private void EnqueueNv12Frame(
        IntPtr yTexturePtr,
        ID3D11Texture2D yTexture,
        IntPtr uvTexturePtr,
        ID3D11Texture2D uvTexture,
        int width,
        int height,
        bool isHdr,
        PreviewFrameTracking tracking)
    {
        var frame = new PendingFrame(
            d3dTexture: null,
            d3dSubresourceIndex: 0,
            rawData: null,
            rawDataLength: 0,
            width: width,
            height: height,
            isHdr: isHdr,
            arrivalTick: tracking.ArrivalTick,
            sourceSequenceNumber: tracking.SourceSequenceNumber,
            previewPresentId: tracking.PreviewPresentId,
            schedulerSubmitTick: tracking.SchedulerSubmitTick,
            sourcePtsTicks: tracking.SourcePtsTicks,
            d3dTextureY: yTexturePtr,
            d3dTextureUV: uvTexturePtr,
            d3dTextureYObject: yTexture,
            d3dTextureUVObject: uvTexture,
            countForPresentCadence: tracking.CountForPresentCadence);
        EnqueuePendingFrame(frame);
    }

    private void EnqueuePendingFrame(PendingFrame frame)
    {
        // A drop is counted under _lifecycleLock (interlocked adds, no string classification) but its trace instant is
        // recorded after the lock is released, in the finally block. The trim below drops one frame per submit at most,
        // so one deferred stamp covers it; a second drop in the same call (not reachable while the trim runs on every
        // submit) traces inline.
        DroppedFrameStamp deferredDrop = default;
        try
        {
            lock (_lifecycleLock)
            {
                if (Volatile.Read(ref _disposed) != 0 ||
                    Volatile.Read(ref _stopRequested) != 0 ||
                    _renderThread == null)
                {
                    deferredDrop = CountFrameDropped(frame, "renderer-stopped", PreviewDropReason.RendererStopped);
                    frame.Dispose();
                    return;
                }

                frame.SubmissionGeneration = Interlocked.Read(ref _submissionGeneration);
                var pendingFrameCount = Interlocked.Increment(ref _pendingFrameCount);

                // One QPC read serves both the frame's queue-dwell stamp and the submitted-frame snapshot. The stamp
                // must be on the frame before it is visible to the render thread.
                var submitTick = Stopwatch.GetTimestamp();
                frame.EnqueueTick = submitTick;
                _pendingFrames.Enqueue(frame);
                TrackFrameSubmitted(frame, submitTick);

                // Trim oldest frames if the queue exceeds the elastic limit.
                // Under normal operation the render thread keeps up and the queue
                // stays at 0-1 (no added latency). The extra slots only absorb
                // brief render hiccups instead of dropping frames.
                while (pendingFrameCount > _maxPendingFrames)
                {
                    if (TryDequeuePendingFrame(out var oldest))
                    {
                        var stamp = CountFrameDropped(oldest, "renderer-backlog", PreviewDropReason.RendererBacklog);
                        if (deferredDrop.DroppedTick == 0)
                        {
                            deferredDrop = stamp;
                        }
                        else
                        {
                            TraceFrameDropped(stamp);
                        }

                        oldest.Dispose();
                        pendingFrameCount = PendingFrameCount;
                    }
                    else
                    {
                        Interlocked.Exchange(ref _pendingFrameCount, 0);
                        break;
                    }
                }

                Volatile.Write(ref _naturalWidth, frame.Width);
                Volatile.Write(ref _naturalHeight, frame.Height);
                Interlocked.Increment(ref _framesSubmitted);
            }

            SignalFrameReady("pending_frame");
        }
        finally
        {
            TraceFrameDropped(deferredDrop);
        }
    }

    private void SignalFrameReady(string operation)
    {
        try
        {
            _frameReadyEvent.Set();
        }
        catch (ObjectDisposedException)
        {
            Logger.Log($"D3D11_PREVIEW_FRAME_SIGNAL_SKIPPED op={operation} reason=disposed");
        }
    }

    private void ResetFrameReady(string operation)
    {
        try
        {
            _frameReadyEvent.Reset();
        }
        catch (ObjectDisposedException)
        {
            Logger.Log($"D3D11_PREVIEW_FRAME_RESET_SKIPPED op={operation} reason=disposed");
        }
    }

    private bool TryDequeuePendingFrame([NotNullWhen(true)] out PendingFrame? frame)
    {
        if (_pendingFrames.TryDequeue(out var dequeued))
        {
            frame = dequeued;
            DecrementPendingFrameCount();
            return true;
        }

        frame = null;
        return false;
    }

    public int DropPendingFrames(string reason)
    {
        var normalizedReason = string.IsNullOrWhiteSpace(reason)
            ? "explicit-drain"
            : reason.Trim();
        var dropped = 0;
        Volatile.Write(ref _submissionGenerationDropReason, normalizedReason);
        Interlocked.Increment(ref _submissionGeneration);

        // Classified once, before the lock, so the string match is not repeated per frame inside it. Each dropped
        // frame is counted under _lifecycleLock; the trace instants are recorded after it is released. A drain holds at
        // most _maxPendingFrames + 1 frames (8 + 1 at the largest configurable depth); a frame past the stamp buffer
        // would trace inline.
        var dropCode = PreviewDropReasons.Classify(normalizedReason);
        Span<DroppedFrameStamp> stamps = stackalloc DroppedFrameStamp[MaxDeferredDropStamps];
        lock (_lifecycleLock)
        {
            while (TryDequeuePendingFrame(out var stale))
            {
                var stamp = CountFrameDropped(stale, normalizedReason, dropCode);
                if (dropped < stamps.Length)
                {
                    stamps[dropped] = stamp;
                }
                else
                {
                    TraceFrameDropped(stamp);
                }

                stale.Dispose();
                dropped++;
            }
        }

        for (var i = 0; i < Math.Min(dropped, stamps.Length); i++)
        {
            TraceFrameDropped(stamps[i]);
        }

        if (dropped > 0)
        {
            Logger.Log($"D3D11_PREVIEW_PENDING_DRAIN reason={normalizedReason} dropped={dropped}");
            if (_pendingFrames.IsEmpty &&
                Volatile.Read(ref _compositionTransformDirty) == 0 &&
                Volatile.Read(ref _sharedDeviceResetPending) == 0)
            {
                ResetFrameReady("pending_drain");
            }
        }

        return dropped;
    }

    private void DecrementPendingFrameCount()
        => AtomicCounter.TryDecrement(ref _pendingFrameCount);

    public void Start(int width, int height, double fps, bool isHdr)
    {
        ThrowIfDisposed();
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (fps <= 0) throw new ArgumentOutOfRangeException(nameof(fps));

        Stop();

        lock (_lifecycleLock)
        {
            _startupWidth = width;
            _startupHeight = height;
            _startupFps = fps;

            Volatile.Write(ref _naturalWidth, width);
            Volatile.Write(ref _naturalHeight, height);
            if (Volatile.Read(ref _panelPixelWidth) <= 0) Volatile.Write(ref _panelPixelWidth, width);
            if (Volatile.Read(ref _panelPixelHeight) <= 0) Volatile.Write(ref _panelPixelHeight, height);
            var outputTarget = PreviewOutputSizePolicy.Resolve(
                Volatile.Read(ref _panelPixelWidth),
                Volatile.Read(ref _panelPixelHeight),
                width,
                height);
            Volatile.Write(ref _requestedOutputWidth, outputTarget.Width);
            Volatile.Write(ref _requestedOutputHeight, outputTarget.Height);
            Interlocked.Exchange(ref _lastPanelSizeChangeTick, 0);
            Interlocked.Exchange(ref _lastOutputResizeTick, 0);
            Interlocked.Exchange(ref _outputResizeCount, 0);

            _configuredInputWidth = 0;
            _configuredInputHeight = 0;
            _configuredOutputWidth = 0;
            _configuredOutputHeight = 0;
            _configuredInputFormat = Format.Unknown;
            _configuredHdr = isHdr;
            _outputFrameIndex = 0;
            Volatile.Write(ref _rendererMode, RendererModeNone);

            Interlocked.Exchange(ref _stopRequested, 0);
            Interlocked.Exchange(ref _compositionTransformDirty, 1);
            Interlocked.Exchange(ref _pendingPostResizeTransformUpdate, 0);
            ResetFirstFrameNotification();
            Interlocked.Exchange(ref _sharedDeviceResetPending, 0);
            ResetFrameReady("start");
            _wedgeFaultArmed = _wedgeFaultRendererStart > 0 &&
                               Interlocked.Increment(ref _rendererStartCount) == _wedgeFaultRendererStart;

            _renderThread = new Thread(RenderThreadMain)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "D3D11PreviewRenderer"
            };
            _renderThread.Start();
        }

        Logger.Log($"D3D11_PREVIEW_RENDERER_START width={width} height={height} fps={fps:0.###} hdr={isHdr}.");
    }

    private void RenderThreadMain()
    {
        Interlocked.Exchange(ref _isRendering, 1);
        using var mmcss = MmcssThreadRegistration.TryRegister(_renderMmcssTask, _renderMmcssPriority, message => Logger.Log(message));
        using var hotThread = HotThreads.Register("preview.render", mmcss is not null);
        RegisterPerfDisplaySource();
        try
        {
            InitializeD3D();
            while (Volatile.Read(ref _stopRequested) == 0)
            {
                _frameReadyEvent.Wait(TimeSpan.FromMilliseconds(200));
                if (Volatile.Read(ref _stopRequested) != 0) break;

                if (Interlocked.CompareExchange(ref _sharedDeviceResetPending, 0, 1) == 1)
                {
                    HandlePendingSharedDeviceResetOnRenderThread();
                }

                if (Volatile.Read(ref _pendingPostResizeTransformUpdate) == 0 &&
                    Interlocked.CompareExchange(ref _compositionTransformDirty, 0, 1) == 1)
                {
                    if (!TryApplyPendingCompositionTransformOnRenderThread(out var skipFrameDispatch))
                    {
                        break;
                    }

                    if (skipFrameDispatch)
                    {
                        continue;
                    }
                }

                if (!ProcessRenderThreadFrameOrIdle())
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"D3D11_PREVIEW_RENDER_THREAD_FAILED type={ex.GetType().Name} hr=0x{ex.HResult:X8} msg={ex.Message}");
            NotifyRenderThreadFailed(ex);
        }
        finally
        {
            CleanupRenderThreadExit();
        }
    }

    private void HandlePendingSharedDeviceResetOnRenderThread()
    {
        while (TryDequeuePendingFrame(out var stale))
        {
            TrackFrameDropped(stale, "shared-device-reset", PreviewDropReason.SharedDeviceReset);
            stale.Dispose();
        }

        // The existing chain must be detached before replacing its resources.
        // A UI stop can complete this same request inline while we wait.
        UnbindSwapChainFromPanel();
        CleanupD3DResources();
        if (Volatile.Read(ref _stopRequested) != 0)
        {
            return;
        }

        InitializeD3D();
        Interlocked.Exchange(ref _compositionTransformDirty, 1);
    }

    private bool TryApplyPendingCompositionTransformOnRenderThread(out bool skipFrameDispatch)
    {
        skipFrameDispatch = false;

        // Re-check stop flag and fence native access: Stop() may unbind the swap
        // chain concurrently unless _inNativeCall is held. Accessing an unbound
        // chain causes native stack corruption (BEX64 / 0xc0000409).
        if (!TryEnterNativeRenderCall())
        {
            return Volatile.Read(ref _stopRequested) == 0;
        }

        Exception? transformError = null;
        try
        {
            lock (GetSwapChainTransformLock())
            {
                var swapChain = _swapChain;
                if (swapChain != null &&
                    Volatile.Read(ref _swapChainBound) == 1 &&
                    Volatile.Read(ref _pendingPostResizeTransformUpdate) == 0)
                {
                    ApplyCompositionScaleTransform(swapChain, "render_thread");
                }
            }
        }
        catch (Exception ex)
        {
            transformError = ex;
        }
        finally
        {
            ExitNativeRenderCall();
        }

        // Handle device loss outside the native call fence so UnbindSwapChainFromPanel
        // cannot deadlock against Stop() waiting for _inNativeCall to drain.
        if (transformError != null)
        {
            if (IsDeviceLostException(transformError))
            {
                HandleDeviceLost(transformError);
                skipFrameDispatch = true;
                return true;
            }

            Logger.Log($"D3D11_PREVIEW_COMPOSITION_TRANSFORM_FAILED type={transformError.GetType().Name} hr=0x{transformError.HResult:X8} msg={transformError.Message}");
        }

        return true;
    }

    private bool ProcessRenderThreadFrameOrIdle()
    {
        if (_pendingFrames.IsEmpty)
        {
            ResetFrameReady("render_loop_idle");
            if (!_pendingFrames.IsEmpty ||
                (Volatile.Read(ref _pendingPostResizeTransformUpdate) == 0 &&
                 Volatile.Read(ref _compositionTransformDirty) != 0) ||
                Volatile.Read(ref _sharedDeviceResetPending) != 0)
            {
                SignalFrameReady("render_loop_race");
            }

            return true;
        }

        if (Volatile.Read(ref _stopRequested) != 0)
        {
            return false;
        }

        // Wait for display latency and select a fresh frame BEFORE calling ResizeBuffers
        // so buffer reallocation, render, MatrixTransform update, and Present execute
        // back-to-back with zero intervening waits or uninitialized frames.
        WaitForFrameLatencySignal();

        if (Volatile.Read(ref _stopRequested) != 0)
        {
            return false;
        }

        if (Volatile.Read(ref _sharedDeviceResetPending) != 0)
        {
            return true;
        }

        if (!TryDequeuePendingFrame(out var frame))
        {
            return true;
        }

        frame = SkipStalePendingFrames(frame);

        if (Volatile.Read(ref _stopRequested) != 0)
        {
            TrackFrameDropped(frame, "renderer-stopped", PreviewDropReason.RendererStopped);
            frame.Dispose();
            return false;
        }

        if (TryDropIfStaleGeneration(frame))
        {
            return true;
        }

        // Non-device-lost resize failures intentionally escape ProcessRenderThreadFrameOrIdle
        // to end the render thread, while ensuring the dequeued frame is always disposed.
        bool resizeRecoveredDeviceLost;
        try
        {
            resizeRecoveredDeviceLost = TryResizeOutputForPendingFrameCore(enforceNativeFence: true);
        }
        catch
        {
            frame.Dispose();
            throw;
        }

        if (resizeRecoveredDeviceLost)
        {
            TrackFrameDropped(frame, "device-lost", PreviewDropReason.DeviceLost);
            frame.Dispose();
            return true;
        }

        // Re-check stop, shared-device reset, and submission generation after ResizeBuffers:
        // Stop() or Flashback DropPendingFrames() can race while ResizeBuffers held or released
        // the native fence, and no subsequent native render or color-space call may run if so.
        if (Volatile.Read(ref _stopRequested) != 0)
        {
            TrackFrameDropped(frame, "renderer-stopped", PreviewDropReason.RendererStopped);
            frame.Dispose();
            return false;
        }

        if (Volatile.Read(ref _sharedDeviceResetPending) != 0)
        {
            TrackFrameDropped(frame, "shared-device-reset", PreviewDropReason.SharedDeviceReset);
            frame.Dispose();
            return true;
        }

        if (TryDropIfStaleGeneration(frame))
        {
            return true;
        }

        try
        {
            // Queue dwell of a frame that is about to be rendered: recorded only after every drop check above (skipped
            // as stale, renderer stopping, superseded generation), because a dropped frame is a drop, not a dwell. A
            // frame the render pass then skips is still recorded. Runs on the render thread, outside _lifecycleLock.
            var dwellTicks = Stopwatch.GetTimestamp() - frame.EnqueueTick;
            PerfMetrics.PreviewQueueDwell.RecordTicks(dwellTicks);
            FrameTrace.Record(FrameTraceEventKind.PreviewQueueDwell, frame.EnqueueTick, dwellTicks, frame.ArrivalTick);

            var framesRenderedBefore = Interlocked.Read(ref _framesRendered);
            RenderFrame(frame);
            EndRenderFailureStreak();
            if (Interlocked.Read(ref _framesRendered) == framesRenderedBefore)
            {
                TrackFrameDropped(frame, "render-skipped", PreviewDropReason.RenderSkipped);
            }

            // Keep the event set while more frames are queued so the
            // render thread drains the elastic buffer without waiting.
            if (!_pendingFrames.IsEmpty)
            {
                SignalFrameReady("render_loop_drain");
            }
        }
        catch (Exception ex)
        {
            if (IsDeviceLostException(ex))
            {
                HandleDeviceLost(ex);
            }
            else if (ShouldLogRenderFailure(out var renderFailureStreak))
            {
                // A persistent failure would otherwise log once per frame at the capture rate.
                Logger.Log($"D3D11_PREVIEW_RENDER_FAILED streak={renderFailureStreak} type={ex.GetType().Name} hr=0x{ex.HResult:X8} msg={ex.Message}");
            }

            TrackFrameDropped(frame, "render-failed", PreviewDropReason.RenderFailed);
        }
        finally
        {
            frame.Dispose();
        }

        if (_pendingFrames.IsEmpty &&
            (Volatile.Read(ref _pendingPostResizeTransformUpdate) != 0 ||
             Volatile.Read(ref _compositionTransformDirty) == 0) &&
            Volatile.Read(ref _sharedDeviceResetPending) == 0)
        {
            ResetFrameReady("render_loop_empty_after_failure");
            // A submit that landed between the emptiness check and the reset
            // would otherwise wait for the next submit and then be dropped as
            // stale. Mirror the idle path's re-check.
            if (!_pendingFrames.IsEmpty ||
                (Volatile.Read(ref _pendingPostResizeTransformUpdate) == 0 &&
                 Volatile.Read(ref _compositionTransformDirty) != 0) ||
                Volatile.Read(ref _sharedDeviceResetPending) != 0)
            {
                SignalFrameReady("render_loop_race_after_render");
            }
        }

        return true;
    }

    private bool TryDropIfStaleGeneration(PendingFrame frame)
    {
        if (frame.SubmissionGeneration == Interlocked.Read(ref _submissionGeneration))
        {
            return false;
        }

        try
        {
            var reason = Volatile.Read(ref _submissionGenerationDropReason);
            if (string.IsNullOrWhiteSpace(reason))
            {
                TrackFrameDropped(frame, "stale-generation", PreviewDropReason.StaleGeneration);
            }
            else
            {
                TrackFrameDropped(frame, $"{reason}:stale", PreviewDropReason.Stale);
            }

            return true;
        }
        finally
        {
            frame.Dispose();
        }
    }

    // Direct seam invoked by PreviewRendererDeviceLostTests on an uninitialized
    // fixture (where _stopRequested=1 and _swapChainBound=0); production render
    // loops call TryResizeOutputForPendingFrameCore(enforceNativeFence: true).
    private void TryResizeOutputForPendingFrame()
        => _ = TryResizeOutputForPendingFrameCore(enforceNativeFence: false);

    /// <summary>
    /// Returns true if ResizeBuffers encountered device loss and ran in-place recovery
    /// (signaling the caller to drop any pending frame tied to the removed device).
    /// </summary>
    private bool TryResizeOutputForPendingFrameCore(bool enforceNativeFence)
    {
        var target = new PreviewOutputSize(
            Math.Max(1, Volatile.Read(ref _requestedOutputWidth)),
            Math.Max(1, Volatile.Read(ref _requestedOutputHeight)));
        var current = new PreviewOutputSize(_configuredOutputWidth, _configuredOutputHeight);
        if (!PreviewOutputSizePolicy.ShouldResize(current, target))
        {
            return false;
        }

        var now = Environment.TickCount64;
        var layoutTransitionActive = Volatile.Read(ref _layoutTransitionActiveCount) > 0;
        var layoutTransitionStarted = Interlocked.Read(ref _layoutTransitionStartedTick);
        var lastPanelSizeChange = Interlocked.Read(ref _lastPanelSizeChangeTick);
        var lastResize = Interlocked.Read(ref _lastOutputResizeTick);
        if (!PreviewOutputSizePolicy.CanResizeOutputNow(
                _configuredOutputWidth,
                _configuredOutputHeight,
                layoutTransitionActive,
                lastPanelSizeChange,
                lastResize,
                now,
                layoutTransitionStarted))
        {
            return false;
        }

        Exception? deviceLostError = null;
        if (enforceNativeFence)
        {
            if (!TryEnterNativeRenderCall())
            {
                return false;
            }

            try
            {
                ResizeCompositionSwapChain(target);
            }
            catch (Exception ex) when (IsDeviceLostException(ex))
            {
                deviceLostError = ex;
            }
            finally
            {
                ExitNativeRenderCall();
            }
        }
        else
        {
            try
            {
                ResizeCompositionSwapChain(target);
            }
            catch (Exception ex) when (IsDeviceLostException(ex))
            {
                deviceLostError = ex;
            }
        }

        if (deviceLostError != null)
        {
            // Runs outside the native fence and per-frame catch: a removal surfaced by ResizeBuffers recovers like
            // one surfaced by Present (the new swap chain takes the requested size). Other resize failures still end
            // the render thread.
            HandleDeviceLost(deviceLostError);
            return true;
        }

        Interlocked.Exchange(ref _lastOutputResizeTick, now);
        var resizeCount = Interlocked.Increment(ref _outputResizeCount);
        Logger.Log($"D3D11_PREVIEW_OUTPUT_RESIZED width={target.Width} height={target.Height} count={resizeCount} debounceMs={PreviewOutputSizePolicy.ResizeDebounceMilliseconds}.");
        return false;
    }

    // Skip stale queued frames after the display wait so a backlog does not add
    // another refresh of latency per frame. Both direct capture and the MJPEG
    // jitter scheduler supply submission timestamps for this freshness check.
    private PendingFrame SkipStalePendingFrames(PendingFrame frame)
    {
        if (!_renderStaleDropEnabled)
        {
            return frame;
        }

        while (!_pendingFrames.IsEmpty && IsStaleScheduledFrame(frame, Stopwatch.GetTimestamp()))
        {
            if (!TryDequeuePendingFrame(out var newer))
            {
                break;
            }

            TrackFrameDropped(frame, "stale-before-render", PreviewDropReason.StaleBeforeRender);
            frame.Dispose();
            frame = newer;
        }

        return frame;
    }

    private bool IsStaleScheduledFrame(PendingFrame frame, long nowTick)
    {
        // Live capture and continuous playback carry submission timestamps.
        // Seek/step redraws are excluded through CountForPresentCadence.
        if (frame.SchedulerSubmitTick <= 0 || !frame.CountForPresentCadence)
        {
            return false;
        }

        var sourceIntervalTicks = Math.Max(1, (long)Math.Round(Stopwatch.Frequency / Math.Max(1.0, _startupFps)));
        return nowTick - frame.SchedulerSubmitTick > (sourceIntervalTicks * 3) / 2;
    }

    private void ConfigureFrameLatencyWaitableObject()
    {
        DisposeFrameLatencyWaitHandle();
        _swapChain2?.Dispose();
        _swapChain2 = null;

        if (!_waitableSwapChainEnabled || _swapChain == null)
        {
            return;
        }

        _swapChain2 = _swapChain.QueryInterfaceOrNull<IDXGISwapChain2>();
        if (_swapChain2 == null)
        {
            Logger.Log("D3D11_PREVIEW_WAITABLE_SWAPCHAIN_UNAVAILABLE reason=IDXGISwapChain2_unsupported");
            return;
        }

        _swapChain2.MaximumFrameLatency = (uint)_dxgiMaxFrameLatency;
        var nativeHandle = _swapChain2.FrameLatencyWaitableObject;
        if (nativeHandle != IntPtr.Zero)
        {
            _frameLatencyWaitHandle = new SafeWaitHandle(nativeHandle, ownsHandle: true);
        }

        Logger.Log($"D3D11_PREVIEW_WAITABLE_SWAPCHAIN_CONFIGURED handle=0x{nativeHandle.ToInt64():X} latency={_dxgiMaxFrameLatency}.");
    }

    private void WaitForFrameLatencySignal()
    {
        var waitHandle = _frameLatencyWaitHandle;
        if (!_waitableSwapChainEnabled || waitHandle == null || waitHandle.IsInvalid || waitHandle.IsClosed)
        {
            return;
        }

        // The waitable object is a semaphore decremented on WaitObject0 and only
        // incremented back when Present() succeeds. If an earlier iteration waited
        // and then skipped Present (stale generation, empty queue, render skip), we
        // already hold a latency token; waiting again would guaranteed time out.
        if (_frameLatencyTokenAcquired)
        {
            return;
        }

        var waitStart = Stopwatch.GetTimestamp();
        var result = WaitForSingleObject(waitHandle, ResolveFrameLatencyWaitTimeoutMs());
        var waitTicks = Stopwatch.GetTimestamp() - waitStart;
        if (result == WaitObject0)
        {
            _frameLatencyTokenAcquired = true;
        }

        TrackFrameLatencyWait(result, waitTicks);
        // Happens before a frame is chosen, so the span carries no frame id.
        FrameTrace.Record(FrameTraceEventKind.PreviewFrameLatencyWait, waitStart, waitTicks, -1);
        if (result != WaitObject0 && result != WaitTimeout)
        {
            Logger.Log($"D3D11_PREVIEW_WAITABLE_SWAPCHAIN_WAIT result={result}.");
        }
    }

    /// <summary>
    /// One and a half refresh intervals, clamped to 4..50 ms: uses DXGI's measured
    /// refresh rate once available (falling back to the configured startup cadence
    /// so 60/50/30 Hz displays do not falsely time out during warm-up), while still
    /// bounding a stalled compositor wait.
    /// </summary>
    private uint ResolveFrameLatencyWaitTimeoutMs()
    {
        var refreshTicks = Volatile.Read(ref _measuredRefreshIntervalTicks);
        var refreshMs = refreshTicks > 0
            ? refreshTicks * 1000.0 / Stopwatch.Frequency
            : 1000.0 / Math.Max(1.0, _startupFps);
        return (uint)Math.Clamp(Math.Ceiling(refreshMs * 1.5), 4.0, 50.0);
    }

    private void DisposeFrameLatencyWaitHandle()
    {
        // Configuration and cleanup run on the render thread after its wait has
        // returned. SafeHandle also pins the handle for the duration of a native wait.
        _frameLatencyTokenAcquired = false;
        Interlocked.Exchange(ref _frameLatencyWaitHandle, null)?.Dispose();
    }

    private void CleanupRenderThreadExit()
    {
        while (TryDequeuePendingFrame(out var stale))
        {
            TrackFrameDropped(stale, "renderer-exit", PreviewDropReason.RendererExit);
            stale.Dispose();
        }

        FailPendingFrameCapture("Render thread exited before frame capture completed.");
        UnregisterPerfDisplaySource();
        try
        {
            CleanupD3DResources();
            // Positive evidence that the thread released its swap chain itself;
            // an abandoned renderer has no other witness to its late cleanup.
            Logger.Log("D3D11_PREVIEW_RENDER_THREAD_EXITED cleanup=complete");
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _renderThreadCleanupPending, 1);
            Logger.Log($"D3D11_PREVIEW_RENDER_THREAD_CLEANUP_RETAINED type={ex.GetType().Name} msg='{ex.Message}'");
        }

        Interlocked.Exchange(ref _isRendering, 0);
        Volatile.Write(ref _rendererMode, RendererModeNone);
    }

    /// <summary>
    /// Stops the render thread before capture pipeline teardown.
    /// </summary>
    public void StopRenderThread()
    {
        // Reinit has two native lifetime constraints that have to be ordered:
        // stop rendering before UnifiedVideoCapture tears down the shared D3D
        // device, and detach SwapChainPanel while the old swap chain is still
        // alive. HDR<->SDR or resolution changes can alter swap-chain format
        // and size; replacing a still-attached stale chain later lets WinUI call
        // through a released native reference during SetSwapChain(newPtr).
        Stop();
        Logger.Log("D3D11_PREVIEW_RENDER_THREAD_STOPPED reason=reinit");
    }

    public void Stop()
    {
        Thread? renderThread;
        lock (_lifecycleLock)
        {
            renderThread = _renderThread;
            if (renderThread == null)
            {
                FailPendingFrameCapture("Preview renderer is not running.");
                Volatile.Write(ref _rendererMode, RendererModeNone);
                ResetPresentCadence();
                return;
            }

            Interlocked.Exchange(ref _stopRequested, 1);
        }

        // Do not detach the panel while the render thread has a native call in flight.
        WaitForNativeCallToDrainOrThrow("stop");

        // A reset may already have queued an unbind behind this UI callback.
        // Complete that same request inline before joining its render thread.
        UnbindSwapChainFromPanel();

        // Wake the render thread AFTER the swap chain is safely unbound so it
        // sees _stopRequested and exits without attempting to Present.
        SignalFrameReady("stop");
        if (Thread.CurrentThread != renderThread)
        {
            if (!renderThread.Join(TimeSpan.FromMilliseconds(_renderThreadStopTimeoutMs)))
            {
                Logger.Log($"D3D11_PREVIEW_RENDERER_STOP_TIMEOUT timeout_ms={_renderThreadStopTimeoutMs}ms; leaving renderer owned by the stop path to avoid blocking UI indefinitely.");
                throw new TimeoutException("D3D11 preview render thread did not stop before timeout.");
            }
        }

        if (Volatile.Read(ref _renderThreadCleanupPending) != 0)
        {
            CleanupD3DResources();
            Volatile.Write(ref _renderThreadCleanupPending, 0);
        }

        lock (_lifecycleLock)
        {
            if (ReferenceEquals(_renderThread, renderThread))
            {
                _renderThread = null;
            }
        }

        while (TryDequeuePendingFrame(out var stale))
        {
            TrackFrameDropped(stale, "renderer-stop", PreviewDropReason.RendererStop);
            stale.Dispose();
        }

        FailPendingFrameCapture("Preview renderer stopped before frame capture completed.");
        Volatile.Write(ref _rendererMode, RendererModeNone);
        ResetPresentCadence();
        Logger.Log("D3D11_PREVIEW_RENDERER_STOP_OK");
    }

    private void WaitForNativeCallToDrainOrThrow(string operation)
    {
        if (Volatile.Read(ref _inNativeCall) == 0)
        {
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        var spinner = new SpinWait();
        while (Volatile.Read(ref _inNativeCall) != 0)
        {
            if (stopwatch.ElapsedMilliseconds >= _nativeStopFenceTimeoutMs)
            {
                Logger.Log($"D3D11_PREVIEW_NATIVE_STOP_FENCE_TIMEOUT op={operation} timeout_ms={_nativeStopFenceTimeoutMs}ms.");
                throw new TimeoutException("D3D11 preview native render call did not return before timeout.");
            }

            spinner.SpinOnce();
            if (spinner.NextSpinWillYield)
            {
                Thread.Sleep(1);
            }
        }
    }

    private bool TryEnterNativeRenderCall()
    {
        if (Volatile.Read(ref _stopRequested) != 0 || Volatile.Read(ref _swapChainBound) == 0)
        {
            return false;
        }

        Interlocked.Exchange(ref _inNativeCall, 1);
        if (Volatile.Read(ref _stopRequested) == 0 && Volatile.Read(ref _swapChainBound) != 0)
        {
            return true;
        }

        ExitNativeRenderCall();
        return false;
    }

    private void ExitNativeRenderCall()
        => Interlocked.Exchange(ref _inNativeCall, 0);

    private void HoldRenderThreadForWedgeFault()
    {
        _wedgeFaultArmed = false;
        Logger.Log($"D3D11_PREVIEW_FAULT_WEDGE_HOLD hold_ms={WedgeFaultHoldMs} in_native_call={Volatile.Read(ref _inNativeCall)}");
        Thread.Sleep(WedgeFaultHoldMs);
        Logger.Log($"D3D11_PREVIEW_FAULT_WEDGE_RELEASED stop_requested={Volatile.Read(ref _stopRequested)}");
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(D3D11PreviewRenderer));
        }
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Stop();
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ID3D11Device? sharedDevice;
        lock (_lifecycleLock)
        {
            sharedDevice = _sharedDevice;
            _sharedDevice = null;
        }

        sharedDevice?.Dispose();
        _frameReadyEvent.Dispose();
    }

    private object GetSwapChainTransformLock()
        => LazyInitializer.EnsureInitialized(ref _swapChainTransformLock, static () => new object());

    private bool TryApplyCompositionScaleTransformImmediate()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Volatile.Read(ref _stopRequested) != 0 ||
            Volatile.Read(ref _swapChainBound) == 0 ||
            Volatile.Read(ref _pendingPostResizeTransformUpdate) != 0)
        {
            return false;
        }

        var transformLock = GetSwapChainTransformLock();
        if (!Monitor.TryEnter(transformLock))
        {
            return false;
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                Volatile.Read(ref _stopRequested) != 0 ||
                Volatile.Read(ref _swapChainBound) == 0 ||
                Volatile.Read(ref _pendingPostResizeTransformUpdate) != 0)
            {
                return false;
            }

            var swapChain = _swapChain;
            if (swapChain == null || _configuredOutputWidth <= 0 || _configuredOutputHeight <= 0)
            {
                return false;
            }

            ApplyCompositionScaleTransform(swapChain, "ui_sync");
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log($"D3D11_PREVIEW_COMPOSITION_TRANSFORM_UI_FAILED type={ex.GetType().Name} hr=0x{ex.HResult:X8} msg={ex.Message}");
            return false;
        }
        finally
        {
            Monitor.Exit(transformLock);
        }
    }

    private void ApplyCompositionScaleTransform(IDXGISwapChain1 swapChain, string source = "render_thread", bool force = false)
    {
        using var swapChain2 = swapChain.QueryInterfaceOrNull<IDXGISwapChain2>();
        if (swapChain2 == null)
        {
            return;
        }

        var panelLogicalW = Volatile.Read(ref _panelLogicalWidth);
        var panelLogicalH = Volatile.Read(ref _panelLogicalHeight);
        var swapW = (double)Math.Max(1, _configuredOutputWidth);
        var swapH = (double)Math.Max(1, _configuredOutputHeight);

        if (panelLogicalW <= 0 || panelLogicalH <= 0)
        {
            swapChain2.MatrixTransform = Matrix3x2.Identity;
            _hasAppliedCompositionTransform = false;
            return;
        }

        var uniformScale = (float)Math.Min(panelLogicalW / swapW, panelLogicalH / swapH);
        var offsetX = (float)((panelLogicalW - swapW * uniformScale) * 0.5);
        var offsetY = (float)((panelLogicalH - swapH * uniformScale) * 0.5);

        if (!force &&
            _hasAppliedCompositionTransform &&
            MathF.Abs(uniformScale - _lastAppliedTransformScale) < 0.00005f &&
            MathF.Abs(offsetX - _lastAppliedTransformOffsetX) < 0.05f &&
            MathF.Abs(offsetY - _lastAppliedTransformOffsetY) < 0.05f)
        {
            return;
        }

        swapChain2.MatrixTransform = new Matrix3x2(
            uniformScale, 0,
            0, uniformScale,
            offsetX, offsetY);
        _lastAppliedTransformScale = uniformScale;
        _lastAppliedTransformOffsetX = offsetX;
        _lastAppliedTransformOffsetY = offsetY;
        _hasAppliedCompositionTransform = true;

        Logger.Log($"D3D11_PREVIEW_COMPOSITION_TRANSFORM_SET source={source} scale={uniformScale:F4} offset=({offsetX:F1},{offsetY:F1}) panel={panelLogicalW:F0}x{panelLogicalH:F0} swap={swapW}x{swapH}.");
    }

    private void BindSwapChainToPanel(IDXGISwapChain1 swapChain)
    {
        // ISwapChainPanelNative.SetSwapChain must be called on the UI thread
        // because _panel is a XAML element. Marshal from the render thread.
        //
        // Reinit deadlock guard: if the UI thread is blocked in StopRenderThread().Join()
        // waiting for this render thread to exit, dispatching here would deadlock until
        // the Join times out. Two safeguards: (a) the wait below polls _stopRequested in
        // short chunks so it can bail early, (b) the queued lambda re-checks both
        // _stopRequested and that _swapChain still equals the chain we are trying to
        // bind. If either has changed, the renderer has been stopped or the chain
        // superseded, and SetSwapChain on a stale chain would AV.
        var done = new ManualResetEventSlim(false);
        Exception? uiError = null;
        var aborted = false;

        var enqueued = _dispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (Volatile.Read(ref _stopRequested) != 0 ||
                    !ReferenceEquals(_swapChain, swapChain))
                {
                    uiError = new OperationCanceledException(
                        "Swap chain binding superseded before reaching the UI thread.");
                    return;
                }

                if (_panel?.XamlRoot == null)
                {
                    uiError = new InvalidOperationException(
                        "Panel is no longer in the visual tree; swap chain binding skipped.");
                    return;
                }

                var panelNative = WinRT.CastExtensions.As<ISwapChainPanelNative>(_panel);
                panelNative.SetSwapChain(swapChain.NativePointer);
                Interlocked.Exchange(ref _swapChainAddress, swapChain.NativePointer.ToInt64());
                Interlocked.Exchange(ref _swapChainBound, 1);
            }
            catch (Exception ex)
            {
                uiError = ex;
            }
            finally
            {
                // Only a disposed wait handle is an expected race here; any other
                // failure would strand the caller waiting on this fence.
                try { done.Set(); }
                catch (ObjectDisposedException) { /* aborted bind already disposed the fence */ }
            }
        });

        if (!enqueued)
        {
            done.Dispose();
            throw new InvalidOperationException("Failed to enqueue swap chain binding to UI thread.");
        }

        const int waitChunkMs = 50;
        const int maxWaitMs = 5000;
        var elapsedMs = 0;
        var completed = false;
        while (elapsedMs < maxWaitMs)
        {
            if (done.Wait(waitChunkMs))
            {
                completed = true;
                break;
            }

            elapsedMs += waitChunkMs;
            if (Volatile.Read(ref _stopRequested) != 0)
            {
                aborted = true;
                Logger.Log($"D3D11_PREVIEW_SWAPCHAIN_BIND_ABORTED elapsed_ms={elapsedMs}ms: stop requested during UI dispatcher wait.");
                break;
            }
        }

        if (!completed)
        {
            // Leave done undisposed: the queued lambda may still run later and
            // call done.Set(). Disposing now would race with that and risk an
            // ObjectDisposedException on the UI thread. The lambda's stale-chain
            // guard above prevents it from binding a disposed swap chain.
            if (aborted)
            {
                return;
            }

            throw new TimeoutException("Swap chain binding to UI thread timed out.");
        }

        done.Dispose();
        if (uiError != null)
        {
            if (uiError is OperationCanceledException)
            {
                Logger.Log("D3D11_PREVIEW_SWAPCHAIN_BIND_CANCELLED reason=shutting_down");
                return;
            }

            throw new InvalidOperationException("Swap chain binding failed on UI thread.", uiError);
        }
    }

    private sealed class SwapChainUnbindRequest(IDXGISwapChain1? swapChain)
    {
        public IDXGISwapChain1? SwapChain { get; } = swapChain;
        public TaskCompletionSource<object?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Enqueued;
    }

    private SwapChainUnbindRequest? GetOrCreateSwapChainUnbindRequest()
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _swapChainBound) == 0)
            {
                return null;
            }

            var request = _pendingSwapChainUnbind;
            if (request == null || request.Completion.Task.IsCompleted || !ReferenceEquals(request.SwapChain, _swapChain))
            {
                request = new SwapChainUnbindRequest(_swapChain);
                _pendingSwapChainUnbind = request;
            }

            return request;
        }
    }

    private void UnbindSwapChainFromPanel()
    {
        var request = GetOrCreateSwapChainUnbindRequest();
        if (request == null)
        {
            return;
        }

        if (_dispatcherQueue.HasThreadAccess)
        {
            ExecuteSwapChainUnbindOnUiThread(request);
        }
        else if (Interlocked.CompareExchange(ref request.Enqueued, 1, 0) == 0 &&
                 !_dispatcherQueue.TryEnqueue(() => ExecuteSwapChainUnbindOnUiThread(request)))
        {
            request.Completion.TrySetException(new InvalidOperationException("Failed to enqueue swap chain unbind to the UI thread."));
        }

        // Only the caller's wait expires. The request remains owned so a UI stop
        // can complete it inline, and a late callback never sees a disposed signal.
        request.Completion.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
    }

    private void ExecuteSwapChainUnbindOnUiThread(SwapChainUnbindRequest request)
        => ExecuteSwapChainUnbindRequest(request, () =>
        {
            if (_panel?.XamlRoot == null)
            {
                throw new InvalidOperationException("The preview panel is unavailable for swap chain detach acknowledgement.");
            }

            var panelNative = WinRT.CastExtensions.As<ISwapChainPanelNative>(_panel);
            panelNative.SetSwapChain(IntPtr.Zero);
        });

    private void ExecuteSwapChainUnbindRequest(SwapChainUnbindRequest request, Action unbind)
    {
        lock (_lifecycleLock)
        {
            if (request.Completion.Task.IsCompleted)
            {
                return;
            }

            if (!ReferenceEquals(_pendingSwapChainUnbind, request) || !ReferenceEquals(_swapChain, request.SwapChain))
            {
                request.Completion.TrySetException(new InvalidOperationException("Swap chain unbind was superseded before UI acknowledgement."));
                return;
            }
        }

        try
        {
            unbind();
            Interlocked.Exchange(ref _swapChainAddress, 0);
            Volatile.Write(ref _swapChainBound, 0);
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_pendingSwapChainUnbind, request))
                {
                    _pendingSwapChainUnbind = null;
                }
            }

            request.Completion.TrySetResult(null);
        }
        catch (Exception ex)
        {
            request.Completion.TrySetException(ex);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

public readonly record struct PresentCadenceMetrics(
        int SampleCount,
        double ObservedFps,
        double ExpectedIntervalMs,
        double AverageIntervalMs,
        double P95IntervalMs,
        double P99IntervalMs,
        double MaxIntervalMs,
        double OnePercentLowFps,
        double FivePercentLowFps,
        double SampleDurationMs,
        double[] RecentIntervalsMs,
        double JitterStdDevMs,
        long SlowFrameCount,
        double SlowFramePercent);

    public readonly record struct CpuStageTimingMetrics(
        int SampleCount,
        double AverageMs,
        double P95Ms,
        double P99Ms,
        double MaxMs);

    public readonly record struct RenderCpuTimingMetrics(
        CpuStageTimingMetrics InputUpload,
        CpuStageTimingMetrics RenderSubmit,
        CpuStageTimingMetrics PresentCall,
        CpuStageTimingMetrics TotalFrame);

    public readonly record struct PipelineLatencyMetrics(
        int SampleCount,
        double AverageMs,
        double P95Ms,
        double P99Ms,
        double MaxMs);

    public readonly record struct FrameLatencyWaitMetrics(
        bool Enabled,
        bool HandleActive,
        long CallCount,
        long SignaledCount,
        long TimeoutCount,
        long UnexpectedResultCount,
        uint LastResult,
        double LastWaitMs,
        CpuStageTimingMetrics Timing);

    public readonly record struct FrameOwnershipMetrics(
        long LastSubmittedPreviewPresentId,
        long LastSubmittedSourceSequenceNumber,
        long LastSubmittedSourcePtsTicks,
        long LastSubmittedQpc,
        long LastSubmittedUtcUnixMs,
        long LastRenderedPreviewPresentId,
        long LastRenderedSourceSequenceNumber,
        long LastRenderedSourcePtsTicks,
        long LastRenderedQpc,
        long LastRenderedUtcUnixMs,
        double LastRenderedSchedulerToPresentMs,
        double LastRenderedPipelineLatencyMs,
        long LastDroppedPreviewPresentId,
        long LastDroppedSourceSequenceNumber,
        long LastDroppedSourcePtsTicks,
        long LastDroppedQpc,
        long LastDroppedUtcUnixMs,
        string LastDropReason);

    public readonly record struct DxgiFrameStatisticsMetrics(
        long SampleCount,
        long SuccessCount,
        long FailureCount,
        string LastError,
        long PresentCount,
        long PresentRefreshCount,
        long SyncRefreshCount,
        long SyncQpcTime,
        long LastPresentDelta,
        long LastPresentRefreshDelta,
        long LastSyncRefreshDelta,
        // Every refresh beyond one per present: grows at the source frame rate when the display refresh is a multiple
        // of it (60 fps on 120 Hz) even with perfect pacing.
        long MissedRefreshCount,
        // Refreshes where a new source frame was due but the previous one was shown (PreviewRefreshCadencePolicy).
        long CadenceMissedRefreshCount);

    private readonly object _presentCadenceLock = new();
    private readonly PreviewFrameTimeHistory _presentFrameTimeHistory = new();
    private double[] _presentIntervalWindowMs = new double[1200];
    private int _presentIntervalCount;
    private int _presentIntervalIndex;
    private long _lastPresentTick;
    private int _presentCadenceBaselinePending;
    private readonly object _pipelineLatencyLock = new();
    private double[] _pipelineLatencyWindowMs = new double[1200];
    private int _pipelineLatencyCount;
    private int _pipelineLatencyIndex;
    private readonly object _renderCpuTimingLock = new();
    private double[] _inputUploadCpuTimingWindowMs = new double[1200];
    private double[] _renderSubmitCpuTimingWindowMs = new double[1200];
    private double[] _presentCallTimingWindowMs = new double[1200];
    private double[] _renderTotalCpuTimingWindowMs = new double[1200];
    private int _renderCpuTimingCount;
    private int _renderCpuTimingIndex;
    // Consecutive non-device-loss render failures. A rendered frame ends the streak, so a
    // later, unrelated failure logs in full instead of being absorbed by an earlier storm.
    private long _renderFailureStreak;

    private bool ShouldLogRenderFailure(out long streak)
    {
        streak = Interlocked.Increment(ref _renderFailureStreak);
        return streak <= 5 || streak % 300 == 0;
    }

    private void EndRenderFailureStreak()
    {
        if (Volatile.Read(ref _renderFailureStreak) == 0)
        {
            return;
        }

        var streak = Interlocked.Exchange(ref _renderFailureStreak, 0);
        if (streak > 5)
        {
            Logger.Log($"D3D11_PREVIEW_RENDER_RECOVERED failed_frames={streak}");
        }
    }

    private readonly object _frameLatencyWaitTimingLock = new();
    private double[] _frameLatencyWaitTimingWindowMs = new double[1200];
    private int _frameLatencyWaitTimingCount;
    private int _frameLatencyWaitTimingIndex;
    private long _frameLatencyWaitCallCount;
    private long _frameLatencyWaitSignaledCount;
    private long _frameLatencyWaitTimeoutCount;
    private long _frameLatencyWaitUnexpectedResultCount;
    private long _frameLatencyWaitLastResult;
    private long _frameLatencyWaitLastTicks;
    private long _framesSubmitted;
    private long _framesRendered;
    private long _framesDropped;
    private long _lastSubmittedPreviewPresentId;
    private long _lastSubmittedSourceSequenceNumber = -1;
    private long _lastSubmittedSourcePtsTicks;
    private long _lastSubmittedQpc;
    private long _lastSubmittedUtcUnixMs;
    private long _lastRenderedPreviewPresentId;
    private long _lastRenderedSourceSequenceNumber = -1;
    private long _lastRenderedSourcePtsTicks;
    private long _lastRenderedQpc;
    private long _lastRenderedUtcUnixMs;
    private long _lastRenderedSchedulerToPresentTicks;
    private long _lastRenderedPipelineLatencyTicks;
    private long _lastDroppedPreviewPresentId;
    private long _lastDroppedSourceSequenceNumber = -1;
    private long _lastDroppedSourcePtsTicks;
    private long _lastDroppedQpc;
    private long _lastDroppedUtcUnixMs;
    private long _submissionGeneration;
    private string _lastDropReason = string.Empty;
    private string _submissionGenerationDropReason = "transition";
    private readonly object _slowFrameDiagnosticsLock = new();
    private readonly PreviewSlowFrameDiagnostic[] _slowFrameDiagnostics = new PreviewSlowFrameDiagnostic[64];
    private string _lastRenderThreadFailureType = string.Empty;
    private string _lastRenderThreadFailureMessage = string.Empty;
    private int _firstFrameRaised;
    private int _lastRenderThreadFailureHResult;
    private int _slowFrameDiagnosticsCount;
    private int _slowFrameDiagnosticsIndex;
    private long _renderThreadFailureCount;

    private readonly record struct SlowFrameDxgiSlipSnapshot(
        long PresentDelta,
        long PresentRefreshDelta,
        long SyncRefreshDelta,
        long MissedRefreshCount,
        bool IsRefreshSlip);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmFlush();

    private readonly object _dxgiFrameStatisticsLock = new();
    private long _dxgiFrameStatisticsSampleCount;
    private long _dxgiFrameStatisticsSuccessCount;
    private long _dxgiFrameStatisticsFailureCount;
    private string _dxgiFrameStatisticsLastError = string.Empty;
    private long _dxgiFrameStatisticsPresentCount = -1;
    private long _dxgiFrameStatisticsPresentRefreshCount = -1;
    private long _dxgiFrameStatisticsSyncRefreshCount = -1;
    private long _dxgiFrameStatisticsSyncQpcTime;
    private long _dxgiFrameStatisticsLastPresentDelta;
    private long _dxgiFrameStatisticsLastPresentRefreshDelta;
    private long _dxgiFrameStatisticsLastSyncRefreshDelta;
    private long _dxgiFrameStatisticsMissedRefreshCount;
    private long _dxgiFrameStatisticsCadenceMissedRefreshCount;
    private long _dxgiFrameStatisticsLastCadenceMissedRefreshes;
    private long _dxgiFrameStatisticsFrameCounter;
    private long _dxgiFrameStatisticsLastSampleFrameCounter;
    private bool _dxgiFrameStatisticsHasBaseline;

    public void SetExpectedFrameRate(double fps)
    {
        if (fps <= 0) return;
        _startupFps = fps;
        var targetSize = Math.Max(600, (int)Math.Ceiling(fps * CadenceWindowSeconds));
        lock (_presentCadenceLock)
        {
            if (_presentIntervalWindowMs.Length != targetSize)
            {
                _presentIntervalWindowMs = new double[targetSize];
                _presentIntervalCount = 0;
                _presentIntervalIndex = 0;
                _presentFrameTimeHistory.Reset();
            }
        }

        lock (_pipelineLatencyLock)
        {
            if (_pipelineLatencyWindowMs.Length != targetSize)
            {
                _pipelineLatencyWindowMs = new double[targetSize];
                _pipelineLatencyCount = 0;
                _pipelineLatencyIndex = 0;
            }
        }

        lock (_renderCpuTimingLock)
        {
            if (_renderTotalCpuTimingWindowMs.Length != targetSize)
            {
                _inputUploadCpuTimingWindowMs = new double[targetSize];
                _renderSubmitCpuTimingWindowMs = new double[targetSize];
                _presentCallTimingWindowMs = new double[targetSize];
                _renderTotalCpuTimingWindowMs = new double[targetSize];
                _renderCpuTimingCount = 0;
                _renderCpuTimingIndex = 0;
            }
        }

        lock (_frameLatencyWaitTimingLock)
        {
            if (_frameLatencyWaitTimingWindowMs.Length != targetSize)
            {
                _frameLatencyWaitTimingWindowMs = new double[targetSize];
                _frameLatencyWaitTimingCount = 0;
                _frameLatencyWaitTimingIndex = 0;
            }
        }
    }

    public PresentCadenceMetrics GetPresentCadenceMetrics(double expectedIntervalMs)
    {
        double[] samples;
        lock (_presentCadenceLock)
        {
            if (_presentIntervalCount <= 0)
            {
                return new PresentCadenceMetrics(
                    SampleCount: 0,
                    ObservedFps: 0,
                    ExpectedIntervalMs: expectedIntervalMs,
                    AverageIntervalMs: 0,
                    P95IntervalMs: 0,
                    P99IntervalMs: 0,
                    MaxIntervalMs: 0,
                    OnePercentLowFps: 0,
                    FivePercentLowFps: 0,
                    SampleDurationMs: 0,
                    RecentIntervalsMs: Array.Empty<double>(),
                    JitterStdDevMs: 0,
                    SlowFrameCount: 0,
                    SlowFramePercent: 0);
            }

            // Unlike the summary reads below, this copy is kept: it is published as RecentIntervalsMs (the snapshot's
            // PreviewCadenceRecentIntervalsMs and the stats overlay graph). Compute sorts in its own pooled scratch.
            samples = RingBufferHelpers.Copy(_presentIntervalWindowMs, _presentIntervalCount, _presentIntervalIndex);
        }

        var stats = IntervalCadenceStatistics.Compute(samples, expectedIntervalMs);
        var slowPercent = stats.SlowIntervalCount <= 0
            ? 0
            : (double)stats.SlowIntervalCount / Math.Max(1, stats.SampleCount) * 100.0;

        return new PresentCadenceMetrics(
            SampleCount: stats.SampleCount,
            ObservedFps: stats.ObservedFps,
            ExpectedIntervalMs: stats.TargetIntervalMs,
            AverageIntervalMs: stats.AverageIntervalMs,
            P95IntervalMs: stats.P95IntervalMs,
            P99IntervalMs: stats.P99IntervalMs,
            MaxIntervalMs: stats.MaxIntervalMs,
            OnePercentLowFps: stats.OnePercentLowFps,
            FivePercentLowFps: stats.FivePercentLowFps,
            SampleDurationMs: stats.SampleDurationMs,
            RecentIntervalsMs: samples,
            JitterStdDevMs: stats.JitterStdDevMs,
            SlowFrameCount: stats.SlowIntervalCount,
            SlowFramePercent: slowPercent);
    }

    public PreviewFrameTimeHistoryRead CopyPresentFrameTimeSamples(
        PreviewFrameTimeCursor cursor, Span<PreviewFrameTimeSample> destination)
    {
        lock (_presentCadenceLock)
        {
            return _presentFrameTimeHistory.CopyAfter(cursor, destination);
        }
    }

    public double GetEstimatedPipelineLatencyMs()
    {
        lock (_pipelineLatencyLock)
        {
            if (_pipelineLatencyCount <= 0)
            {
                return 0;
            }

            var sum = 0.0;
            for (var i = 0; i < _pipelineLatencyCount; i++)
            {
                var idx = (_pipelineLatencyIndex - _pipelineLatencyCount + i + _pipelineLatencyWindowMs.Length)
                    % _pipelineLatencyWindowMs.Length;
                sum += _pipelineLatencyWindowMs[idx];
            }

            return sum / _pipelineLatencyCount;
        }
    }

    public PipelineLatencyMetrics GetPipelineLatencyMetrics()
    {
        // The render thread takes this lock once per presented frame. Copy the
        // window into pooled scratch under the lock and sort it outside, so a
        // stats poll neither holds the render thread for a full-window sort nor
        // allocates a copy of the window (the hub reads this every tick).
        double[] scratch;
        int count;
        lock (_pipelineLatencyLock)
        {
            count = _pipelineLatencyCount;
            if (count <= 0)
            {
                return default;
            }

            scratch = ArrayPool<double>.Shared.Rent(count);
            RingBufferHelpers.CopyNewest(_pipelineLatencyWindowMs, count, _pipelineLatencyIndex, scratch.AsSpan(0, count));
        }

        try
        {
            var timing = SummarizeCpuStageTiming(scratch.AsSpan(0, count));
            return new PipelineLatencyMetrics(
                timing.SampleCount,
                timing.AverageMs,
                timing.P95Ms,
                timing.P99Ms,
                timing.MaxMs);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(scratch);
        }
    }

    public RenderCpuTimingMetrics GetRenderCpuTimingMetrics()
    {
        // The four stage rings share one count and write index, so one pooled
        // scratch holds their windows back to back: copied under the lock,
        // sorted outside it.
        double[] scratch;
        int count;
        lock (_renderCpuTimingLock)
        {
            count = _renderCpuTimingCount;
            if (count <= 0)
            {
                return default;
            }

            scratch = ArrayPool<double>.Shared.Rent(count * 4);
            RingBufferHelpers.CopyNewest(_inputUploadCpuTimingWindowMs, count, _renderCpuTimingIndex, scratch.AsSpan(0, count));
            RingBufferHelpers.CopyNewest(_renderSubmitCpuTimingWindowMs, count, _renderCpuTimingIndex, scratch.AsSpan(count, count));
            RingBufferHelpers.CopyNewest(_presentCallTimingWindowMs, count, _renderCpuTimingIndex, scratch.AsSpan(count * 2, count));
            RingBufferHelpers.CopyNewest(_renderTotalCpuTimingWindowMs, count, _renderCpuTimingIndex, scratch.AsSpan(count * 3, count));
        }

        try
        {
            return new RenderCpuTimingMetrics(
                SummarizeCpuStageTiming(scratch.AsSpan(0, count)),
                SummarizeCpuStageTiming(scratch.AsSpan(count, count)),
                SummarizeCpuStageTiming(scratch.AsSpan(count * 2, count)),
                SummarizeCpuStageTiming(scratch.AsSpan(count * 3, count)));
        }
        finally
        {
            ArrayPool<double>.Shared.Return(scratch);
        }
    }

    public FrameLatencyWaitMetrics GetFrameLatencyWaitMetrics()
    {
        // Copy into pooled scratch under the lock, sort outside it: the render
        // thread takes this lock before every frame's waitable-object wait.
        double[]? scratch = null;
        int count;
        lock (_frameLatencyWaitTimingLock)
        {
            count = _frameLatencyWaitTimingCount;
            if (count > 0)
            {
                scratch = ArrayPool<double>.Shared.Rent(count);
                RingBufferHelpers.CopyNewest(
                    _frameLatencyWaitTimingWindowMs,
                    count,
                    _frameLatencyWaitTimingIndex,
                    scratch.AsSpan(0, count));
            }
        }

        CpuStageTimingMetrics timing = default;
        if (scratch != null)
        {
            try
            {
                timing = SummarizeCpuStageTiming(scratch.AsSpan(0, count));
            }
            finally
            {
                ArrayPool<double>.Shared.Return(scratch);
            }
        }

        var lastTicks = Interlocked.Read(ref _frameLatencyWaitLastTicks);
        return new FrameLatencyWaitMetrics(
            Enabled: _waitableSwapChainEnabled,
            HandleActive: _frameLatencyWaitHandle is { IsInvalid: false, IsClosed: false },
            CallCount: Interlocked.Read(ref _frameLatencyWaitCallCount),
            SignaledCount: Interlocked.Read(ref _frameLatencyWaitSignaledCount),
            TimeoutCount: Interlocked.Read(ref _frameLatencyWaitTimeoutCount),
            UnexpectedResultCount: Interlocked.Read(ref _frameLatencyWaitUnexpectedResultCount),
            LastResult: unchecked((uint)Interlocked.Read(ref _frameLatencyWaitLastResult)),
            LastWaitMs: lastTicks > 0 ? TicksToMs(lastTicks) : 0,
            Timing: timing);
    }

    public FrameOwnershipMetrics GetFrameOwnershipMetrics()
    {
        var schedulerToPresentTicks = Interlocked.Read(ref _lastRenderedSchedulerToPresentTicks);
        var pipelineLatencyTicks = Interlocked.Read(ref _lastRenderedPipelineLatencyTicks);
        return new FrameOwnershipMetrics(
            LastSubmittedPreviewPresentId: Interlocked.Read(ref _lastSubmittedPreviewPresentId),
            LastSubmittedSourceSequenceNumber: Interlocked.Read(ref _lastSubmittedSourceSequenceNumber),
            LastSubmittedSourcePtsTicks: Interlocked.Read(ref _lastSubmittedSourcePtsTicks),
            LastSubmittedQpc: Interlocked.Read(ref _lastSubmittedQpc),
            LastSubmittedUtcUnixMs: Interlocked.Read(ref _lastSubmittedUtcUnixMs),
            LastRenderedPreviewPresentId: Interlocked.Read(ref _lastRenderedPreviewPresentId),
            LastRenderedSourceSequenceNumber: Interlocked.Read(ref _lastRenderedSourceSequenceNumber),
            LastRenderedSourcePtsTicks: Interlocked.Read(ref _lastRenderedSourcePtsTicks),
            LastRenderedQpc: Interlocked.Read(ref _lastRenderedQpc),
            LastRenderedUtcUnixMs: Interlocked.Read(ref _lastRenderedUtcUnixMs),
            LastRenderedSchedulerToPresentMs: schedulerToPresentTicks > 0 ? TicksToMs(schedulerToPresentTicks) : 0,
            LastRenderedPipelineLatencyMs: pipelineLatencyTicks > 0 ? TicksToMs(pipelineLatencyTicks) : 0,
            LastDroppedPreviewPresentId: Interlocked.Read(ref _lastDroppedPreviewPresentId),
            LastDroppedSourceSequenceNumber: Interlocked.Read(ref _lastDroppedSourceSequenceNumber),
            LastDroppedSourcePtsTicks: Interlocked.Read(ref _lastDroppedSourcePtsTicks),
            LastDroppedQpc: Interlocked.Read(ref _lastDroppedQpc),
            LastDroppedUtcUnixMs: Interlocked.Read(ref _lastDroppedUtcUnixMs),
            LastDropReason: Volatile.Read(ref _lastDropReason));
    }

    public DxgiFrameStatisticsMetrics GetDxgiFrameStatisticsMetrics()
    {
        lock (_dxgiFrameStatisticsLock)
        {
            return new DxgiFrameStatisticsMetrics(
                SampleCount: _dxgiFrameStatisticsSampleCount,
                SuccessCount: _dxgiFrameStatisticsSuccessCount,
                FailureCount: _dxgiFrameStatisticsFailureCount,
                LastError: _dxgiFrameStatisticsLastError,
                PresentCount: _dxgiFrameStatisticsPresentCount,
                PresentRefreshCount: _dxgiFrameStatisticsPresentRefreshCount,
                SyncRefreshCount: _dxgiFrameStatisticsSyncRefreshCount,
                SyncQpcTime: _dxgiFrameStatisticsSyncQpcTime,
                LastPresentDelta: _dxgiFrameStatisticsLastPresentDelta,
                LastPresentRefreshDelta: _dxgiFrameStatisticsLastPresentRefreshDelta,
                LastSyncRefreshDelta: _dxgiFrameStatisticsLastSyncRefreshDelta,
                MissedRefreshCount: _dxgiFrameStatisticsMissedRefreshCount,
                CadenceMissedRefreshCount: _dxgiFrameStatisticsCadenceMissedRefreshCount);
        }
    }

    private void TrackDxgiFrameStatistics()
    {
        if (!_dxgiFrameStatisticsEnabled || _swapChain == null)
        {
            return;
        }

        var frameCounter = Interlocked.Increment(ref _dxgiFrameStatisticsFrameCounter);
        if (_dxgiFrameStatisticsSampleIntervalFrames > 1 &&
            frameCounter % _dxgiFrameStatisticsSampleIntervalFrames != 0)
        {
            return;
        }

        if (_compositionModeProbeEnabled && frameCounter % 120 == 0)
        {
            TraceCompositionMode(frameCounter);
        }

        try
        {
            if (_dxgiFrameStatisticsDwmFlushEnabled)
            {
                _ = DwmFlush();
            }

            var result = _swapChain.GetFrameStatistics(out var stats);
            lock (_dxgiFrameStatisticsLock)
            {
                _dxgiFrameStatisticsLastSampleFrameCounter = frameCounter;
                _dxgiFrameStatisticsSampleCount++;
                if (result.Failure)
                {
                    _dxgiFrameStatisticsFailureCount++;
                    _dxgiFrameStatisticsLastError = $"0x{result.Code:X8}";
                    return;
                }

                _dxgiFrameStatisticsSuccessCount++;
                _dxgiFrameStatisticsLastError = string.Empty;
                _dxgiFrameStatisticsGeneration = Volatile.Read(ref _displayGeneration);

                var presentCount = (long)stats.PresentCount;
                var presentRefreshCount = (long)stats.PresentRefreshCount;
                var syncRefreshCount = (long)stats.SyncRefreshCount;
                UpdateMeasuredRefreshInterval(
                    _dxgiFrameStatisticsSyncQpcTime,
                    _dxgiFrameStatisticsSyncRefreshCount,
                    stats.SyncQPCTime,
                    syncRefreshCount);
                _dxgiFrameStatisticsSyncQpcTime = stats.SyncQPCTime;

                if (_dxgiFrameStatisticsHasBaseline &&
                    _dxgiFrameStatisticsPresentCount > 0 &&
                    _dxgiFrameStatisticsPresentRefreshCount > 0 &&
                    _dxgiFrameStatisticsSyncRefreshCount > 0)
                {
                    _dxgiFrameStatisticsLastPresentDelta = presentCount - _dxgiFrameStatisticsPresentCount;
                    _dxgiFrameStatisticsLastPresentRefreshDelta = presentRefreshCount - _dxgiFrameStatisticsPresentRefreshCount;
                    _dxgiFrameStatisticsLastSyncRefreshDelta = syncRefreshCount - _dxgiFrameStatisticsSyncRefreshCount;
                    _dxgiFrameStatisticsLastCadenceMissedRefreshes = 0;
                    if (_dxgiFrameStatisticsLastPresentDelta < 0 ||
                        _dxgiFrameStatisticsLastPresentRefreshDelta < 0 ||
                        _dxgiFrameStatisticsLastSyncRefreshDelta < 0 ||
                        _dxgiFrameStatisticsLastPresentDelta > 100 ||
                        _dxgiFrameStatisticsLastPresentRefreshDelta > 100 ||
                        _dxgiFrameStatisticsLastSyncRefreshDelta > 100)
                    {
                        _dxgiFrameStatisticsLastPresentDelta = 0;
                        _dxgiFrameStatisticsLastPresentRefreshDelta = 0;
                        _dxgiFrameStatisticsLastSyncRefreshDelta = 0;
                    }
                    else if (_dxgiFrameStatisticsLastPresentDelta > 0 &&
                             _dxgiFrameStatisticsLastPresentRefreshDelta > _dxgiFrameStatisticsLastPresentDelta)
                    {
                        // Raw: every refresh beyond one per present, including the repeats a source slower than
                        // the display needs by design. Cadence: only refreshes where a new frame was due.
                        _dxgiFrameStatisticsMissedRefreshCount +=
                            _dxgiFrameStatisticsLastPresentRefreshDelta - _dxgiFrameStatisticsLastPresentDelta;
                        _dxgiFrameStatisticsLastCadenceMissedRefreshes = PreviewRefreshCadencePolicy.CountMissedRefreshes(
                            _dxgiFrameStatisticsLastPresentDelta,
                            _dxgiFrameStatisticsLastPresentRefreshDelta,
                            PreviewRefreshCadencePolicy.RefreshesPerSourceFrame(
                                _startupFps,
                                Interlocked.Read(ref _measuredRefreshIntervalTicks),
                                Stopwatch.Frequency));
                        _dxgiFrameStatisticsCadenceMissedRefreshCount += _dxgiFrameStatisticsLastCadenceMissedRefreshes;
                    }
                }
                else
                {
                    _dxgiFrameStatisticsLastPresentDelta = 0;
                    _dxgiFrameStatisticsLastPresentRefreshDelta = 0;
                    _dxgiFrameStatisticsLastSyncRefreshDelta = 0;
                    _dxgiFrameStatisticsLastCadenceMissedRefreshes = 0;
                }

                _dxgiFrameStatisticsPresentCount = presentCount;
                _dxgiFrameStatisticsPresentRefreshCount = presentRefreshCount;
                _dxgiFrameStatisticsSyncRefreshCount = syncRefreshCount;
                _dxgiFrameStatisticsHasBaseline =
                    presentCount > 0 &&
                    presentRefreshCount > 0 &&
                    syncRefreshCount > 0;
            }
        }
        catch (Exception ex)
        {
            lock (_dxgiFrameStatisticsLock)
            {
                _dxgiFrameStatisticsLastSampleFrameCounter = frameCounter;
                _dxgiFrameStatisticsSampleCount++;
                _dxgiFrameStatisticsFailureCount++;
                _dxgiFrameStatisticsLastError = $"{ex.GetType().Name}:0x{ex.HResult:X8}";
            }
        }
    }

    private void TraceCompositionMode(long frameCounter)
    {
        // Opt-in diagnostics use a short-lived interface on the render thread.
        // No retained COM ownership or presentation settings change is needed.
        try
        {
            using var media = _swapChain?.QueryInterfaceOrNull<IDXGISwapChainMedia>();
            if (media == null)
            {
                if (_lastCompositionProbeState != "unavailable")
                    Logger.Log("D3D11_PREVIEW_COMPOSITION unavailable=IDXGISwapChainMedia");
                _lastCompositionProbeState = "unavailable";
                return;
            }

            var stats = media.FrameStatisticsMedia;
            var state = stats.CompositionMode.ToString();
            if (state != _lastCompositionProbeState || frameCounter % 1200 == 0)
            {
                Logger.Log($"D3D11_PREVIEW_COMPOSITION mode={state} presentCount={stats.PresentCount} refreshCount={stats.PresentRefreshCount} approvedDuration={stats.ApprovedPresentDuration} swap=0x{_swapChain!.NativePointer.ToInt64():X}");
            }
            _lastCompositionProbeState = state;
        }
        catch (Exception ex)
        {
            // A diagnostic probe must not affect renderer health or frame flow.
            var state = $"error:0x{ex.HResult:X8}";
            if (state != _lastCompositionProbeState)
                Logger.Log($"D3D11_PREVIEW_COMPOSITION {state} type={ex.GetType().Name}");
            _lastCompositionProbeState = state;
        }
    }

    private long EstimateVisibleTick(long presentReturnTick)
    {
        var frameIntervalTicks = GetEstimatedDisplayFrameIntervalTicks();
        // Called exclusively on the render thread, which is the sole writer of
        // _dxgiFrameStatisticsSyncQpcTime — no lock needed on the hot path.
        var displayClockTick = _dxgiFrameStatisticsSyncQpcTime;

        if (displayClockTick <= 0)
        {
            return presentReturnTick + frameIntervalTicks;
        }

        var visibleTick = displayClockTick;
        if (visibleTick <= presentReturnTick)
        {
            var intervalsBehind = ((presentReturnTick - visibleTick) / frameIntervalTicks) + 1;
            visibleTick += intervalsBehind * frameIntervalTicks;
        }

        var maxLeadTicks = frameIntervalTicks * Math.Max(1, Math.Min(3, _dxgiMaxFrameLatency + 1));
        if (visibleTick - presentReturnTick > maxLeadTicks)
        {
            return presentReturnTick + frameIntervalTicks;
        }

        return visibleTick;
    }

    // Measured from DXGI frame statistics so display-clock pacing tracks the
    // monitor's real refresh rate. Assuming the display runs at the capture fps
    // walks the present grid off the actual vblank whenever they differ
    // (144 Hz panel with a 120 fps source, 119.88 vs 120.000, ...), producing
    // beat-frequency judder no amount of buffering can absorb.
    private long _measuredRefreshIntervalTicks;

    private void UpdateMeasuredRefreshInterval(
        long previousSyncQpcTime,
        long previousSyncRefreshCount,
        long syncQpcTime,
        long syncRefreshCount)
    {
        if (previousSyncQpcTime <= 0 || previousSyncRefreshCount <= 0)
        {
            return;
        }

        var qpcDelta = syncQpcTime - previousSyncQpcTime;
        var refreshDelta = syncRefreshCount - previousSyncRefreshCount;
        if (qpcDelta <= 0 || refreshDelta <= 0 || refreshDelta > 100)
        {
            return;
        }

        var sampleTicks = qpcDelta / refreshDelta;
        var minTicks = Stopwatch.Frequency / 500; // 500 Hz
        var maxTicks = Stopwatch.Frequency / 20;  // 20 Hz
        if (sampleTicks < minTicks || sampleTicks > maxTicks)
        {
            return;
        }

        var current = Interlocked.Read(ref _measuredRefreshIntervalTicks);
        var smoothed = current > 0 ? current + ((sampleTicks - current) / 8) : sampleTicks;
        Interlocked.Exchange(ref _measuredRefreshIntervalTicks, smoothed);
    }

    private long GetEstimatedDisplayFrameIntervalTicks()
    {
        var measured = Interlocked.Read(ref _measuredRefreshIntervalTicks);
        if (measured > 0)
        {
            return measured;
        }

        var fps = Math.Max(1.0, _startupFps);
        return Math.Max(1, (long)Math.Round(Stopwatch.Frequency / fps));
    }

    public bool TryGetDisplayClock(out PreviewDisplayClockSnapshot snapshot)
    {
        var fps = Math.Max(1.0, _startupFps);
        var intervalTicks = GetEstimatedDisplayFrameIntervalTicks();
        long lastPresentTick;
        int sampleCount;
        lock (_dxgiFrameStatisticsLock)
        {
            lastPresentTick = _dxgiFrameStatisticsSyncQpcTime > 0
                ? _dxgiFrameStatisticsSyncQpcTime
                : Interlocked.Read(ref _lastPresentTick);
            sampleCount = _dxgiFrameStatisticsSuccessCount > 0
                ? (int)Math.Min(int.MaxValue, _dxgiFrameStatisticsSuccessCount)
                : Volatile.Read(ref _presentIntervalCount);
        }

        snapshot = new PreviewDisplayClockSnapshot(
            LastPresentTick: lastPresentTick,
            FrameIntervalTicks: intervalTicks,
            ExpectedFrameIntervalMs: 1000.0 / fps,
            SampleCount: sampleCount);
        return lastPresentTick > 0;
    }

    private void TrackFrameSubmitted(PendingFrame frame, long submitTick)
    {
        Interlocked.Exchange(ref _lastSubmittedPreviewPresentId, frame.PreviewPresentId);
        Interlocked.Exchange(ref _lastSubmittedSourceSequenceNumber, frame.SourceSequenceNumber);
        Interlocked.Exchange(ref _lastSubmittedSourcePtsTicks, frame.SourcePtsTicks);
        Interlocked.Exchange(ref _lastSubmittedQpc, submitTick);
        Interlocked.Exchange(ref _lastSubmittedUtcUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private void TrackFramePresented(PendingFrame frame, long presentReturnTick, long estimatedVisibleTick)
    {
        Interlocked.Exchange(ref _lastRenderedPreviewPresentId, frame.PreviewPresentId);
        Interlocked.Exchange(ref _lastRenderedSourceSequenceNumber, frame.SourceSequenceNumber);
        Interlocked.Exchange(ref _lastRenderedSourcePtsTicks, frame.SourcePtsTicks);
        Interlocked.Exchange(ref _lastRenderedQpc, presentReturnTick);
        Interlocked.Exchange(ref _lastRenderedUtcUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var schedulerToPresentTicks = frame.SchedulerSubmitTick > 0 && presentReturnTick > frame.SchedulerSubmitTick
            ? presentReturnTick - frame.SchedulerSubmitTick
            : 0;
        var pipelineLatencyTicks = frame.ArrivalTick > 0 && estimatedVisibleTick > frame.ArrivalTick
            ? estimatedVisibleTick - frame.ArrivalTick
            : 0;
        Interlocked.Exchange(ref _lastRenderedSchedulerToPresentTicks, schedulerToPresentTicks);
        Interlocked.Exchange(ref _lastRenderedPipelineLatencyTicks, pipelineLatencyTicks);
    }

    // Capacity of the deferred-trace stamp buffer in DropPendingFrames: a drain holds at most _maxPendingFrames + 1
    // frames, and the configurable depth tops out at 8.
    private const int MaxDeferredDropStamps = 16;

    /// <summary>What a dropped frame's trace instant needs, captured while the frame is still in hand.</summary>
    private readonly record struct DroppedFrameStamp(long ArrivalTick, long DroppedTick, PreviewDropReason Reason);

    /// <summary>
    /// Counts a dropped frame and records its trace instant. <paramref name="code"/> is the reason's table entry,
    /// chosen by the call site (a literal there) so nothing classifies a string per drop.
    /// </summary>
    private void TrackFrameDropped(PendingFrame frame, string reason, PreviewDropReason code) =>
        TraceFrameDropped(CountFrameDropped(frame, reason, code));

    /// <summary>
    /// Drop bookkeeping and the per-reason counter: interlocked writes only, no string switch, no trace write. This is
    /// the part that may run inside <c>_lifecycleLock</c>; the caller records the trace instant from the returned
    /// stamp once the lock is released. The frame may be disposed after this returns.
    /// </summary>
    private DroppedFrameStamp CountFrameDropped(PendingFrame frame, string reason, PreviewDropReason code)
    {
        var droppedTick = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _framesDropped);
        Interlocked.Exchange(ref _lastDroppedPreviewPresentId, frame.PreviewPresentId);
        Interlocked.Exchange(ref _lastDroppedSourceSequenceNumber, frame.SourceSequenceNumber);
        Interlocked.Exchange(ref _lastDroppedSourcePtsTicks, frame.SourcePtsTicks);
        Interlocked.Exchange(ref _lastDroppedQpc, droppedTick);
        Interlocked.Exchange(ref _lastDroppedUtcUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Volatile.Write(ref _lastDropReason, reason);
        PerfMetrics.PreviewDrops.Increment((int)code);
        return new DroppedFrameStamp(frame.ArrivalTick, droppedTick, code);
    }

    /// <summary>Records the trace instant of a counted drop. A default stamp (no drop) is ignored. Lock-free.</summary>
    private static void TraceFrameDropped(in DroppedFrameStamp stamp)
    {
        if (stamp.DroppedTick != 0)
        {
            FrameTrace.RecordInstant(FrameTraceEventKind.PreviewDrop, stamp.DroppedTick, stamp.ArrivalTick, (ushort)stamp.Reason);
        }
    }

    // Direct seam invoked by PresentationPreviewD3DCadenceContractsTests via reflection.
    private double TrackPresentCadence(bool countSample)
        => TrackPresentCadenceAtTick(countSample, Stopwatch.GetTimestamp());

    private double TrackPresentCadenceAtTick(bool countSample, long nowTick)
    {
        var previousTick = Interlocked.Exchange(ref _lastPresentTick, nowTick);
        if (!countSample)
        {
            Interlocked.Exchange(ref _presentCadenceBaselinePending, 1);
            RecordPresentHistoryGap(nowTick);
            return 0;
        }

        if (previousTick <= 0)
        {
            RecordPresentHistoryGap(nowTick);
            return 0;
        }

        if (Interlocked.Exchange(ref _presentCadenceBaselinePending, 0) != 0)
        {
            RecordPresentHistoryGap(nowTick);
            return 0;
        }

        var intervalMs = (nowTick - previousTick) * 1000.0 / Stopwatch.Frequency;
        if (intervalMs <= 0 || intervalMs > 5000)
        {
            RecordPresentHistoryGap(nowTick);
            return 0;
        }

        PerfMetrics.PreviewPresentInterval.RecordTicks(nowTick - previousTick);

        lock (_presentCadenceLock)
        {
            _presentFrameTimeHistory.Append(nowTick, intervalMs);
            _presentIntervalWindowMs[_presentIntervalIndex] = intervalMs;
            _presentIntervalIndex = (_presentIntervalIndex + 1) % _presentIntervalWindowMs.Length;
            if (_presentIntervalCount < _presentIntervalWindowMs.Length)
            {
                _presentIntervalCount++;
            }
        }

        return intervalMs;
    }

    private void RecordPresentHistoryGap(long timestampQpc)
    {
        lock (_presentCadenceLock)
        {
            _presentFrameTimeHistory.Append(timestampQpc, 0, PreviewFrameTimeSampleFlags.GapBefore);
        }
    }

    private void TrackPipelineLatency(PendingFrame frame, long estimatedVisibleTick)
    {
        var arrivalTick = frame.ArrivalTick;
        if (arrivalTick <= 0 || estimatedVisibleTick <= arrivalTick)
        {
            return;
        }

        var latencyMs = (estimatedVisibleTick - arrivalTick) * 1000.0 / Stopwatch.Frequency;
        if (latencyMs < 0 || latencyMs > 10000)
        {
            return;
        }

        FrameTrace.Record(FrameTraceEventKind.PreviewPipeline, arrivalTick, estimatedVisibleTick - arrivalTick, arrivalTick);

        // Live capture frames only. Flashback playback frames carry no source sequence (their "arrival" is the
        // playback submit tick), so they would pollute a capture-to-visible distribution.
        if (frame.SourceSequenceNumber >= 0)
        {
            PerfMetrics.PreviewPipelineLatency.RecordTicks(estimatedVisibleTick - arrivalTick);

            // The read loop published this frame's MF sample time (as QPC) when the ingress clock is QPC-domain.
            if (PerfIngressSamples.TryGet(arrivalTick, out var sampleQpcTick))
            {
                if (estimatedVisibleTick > sampleQpcTick)
                {
                    PerfMetrics.PreviewIngressToVisible.RecordTicks(estimatedVisibleTick - sampleQpcTick);
                }
            }
            else if (PerfIngressClock.Kind == PerfIngressClockKind.Qpc)
            {
                // The clock is QPC-domain, so a sample time was expected: the frame was evicted from the ledger (or
                // was read before the classification completed). Count it so a thin tail is visible, not silent.
                PerfMetrics.PreviewIngressLookupMiss.Increment();
            }
        }

        lock (_pipelineLatencyLock)
        {
            _pipelineLatencyWindowMs[_pipelineLatencyIndex] = latencyMs;
            _pipelineLatencyIndex = (_pipelineLatencyIndex + 1) % _pipelineLatencyWindowMs.Length;
            if (_pipelineLatencyCount < _pipelineLatencyWindowMs.Length)
            {
                _pipelineLatencyCount++;
            }
        }
    }

    private void TrackRenderCpuTiming(long inputUploadTicks, long renderSubmitTicks, long presentCallTicks, long totalTicks)
    {
        if (totalTicks <= 0)
        {
            return;
        }

        var inputUploadMs = TicksToMs(inputUploadTicks);
        var renderSubmitMs = TicksToMs(renderSubmitTicks);
        var presentCallMs = TicksToMs(presentCallTicks);
        var totalMs = TicksToMs(totalTicks);
        if (!IsValidRenderCpuStageMs(totalMs))
        {
            return;
        }

        // Each stage is recorded only when its own value is plausible, so a bad stage reading does not enter its
        // distribution as zero.
        PerfMetrics.PreviewRenderTotal.RecordTicks(totalTicks);
        if (IsValidRenderCpuStageMs(inputUploadMs))
        {
            PerfMetrics.PreviewInputUpload.RecordTicks(inputUploadTicks);
        }

        if (IsValidRenderCpuStageMs(renderSubmitMs))
        {
            PerfMetrics.PreviewRenderSubmit.RecordTicks(renderSubmitTicks);
        }

        if (IsValidRenderCpuStageMs(presentCallMs))
        {
            PerfMetrics.PreviewPresentCall.RecordTicks(presentCallTicks);
        }

        lock (_renderCpuTimingLock)
        {
            _inputUploadCpuTimingWindowMs[_renderCpuTimingIndex] = IsValidRenderCpuStageMs(inputUploadMs) ? inputUploadMs : 0;
            _renderSubmitCpuTimingWindowMs[_renderCpuTimingIndex] = IsValidRenderCpuStageMs(renderSubmitMs) ? renderSubmitMs : 0;
            _presentCallTimingWindowMs[_renderCpuTimingIndex] = IsValidRenderCpuStageMs(presentCallMs) ? presentCallMs : 0;
            _renderTotalCpuTimingWindowMs[_renderCpuTimingIndex] = totalMs;
            _renderCpuTimingIndex = (_renderCpuTimingIndex + 1) % _renderTotalCpuTimingWindowMs.Length;
            if (_renderCpuTimingCount < _renderTotalCpuTimingWindowMs.Length)
            {
                _renderCpuTimingCount++;
            }
        }
    }

    private void TrackFrameLatencyWait(uint result, long waitTicks)
    {
        Interlocked.Increment(ref _frameLatencyWaitCallCount);
        Interlocked.Exchange(ref _frameLatencyWaitLastResult, result);
        Interlocked.Exchange(ref _frameLatencyWaitLastTicks, waitTicks);
        if (result == WaitObject0)
        {
            Interlocked.Increment(ref _frameLatencyWaitSignaledCount);
        }
        else if (result == WaitTimeout)
        {
            Interlocked.Increment(ref _frameLatencyWaitTimeoutCount);
        }
        else
        {
            Interlocked.Increment(ref _frameLatencyWaitUnexpectedResultCount);
        }

        var waitMs = TicksToMs(waitTicks);
        if (!IsValidRenderCpuStageMs(waitMs))
        {
            return;
        }

        PerfMetrics.PreviewFrameLatencyWait.RecordTicks(waitTicks);

        lock (_frameLatencyWaitTimingLock)
        {
            _frameLatencyWaitTimingWindowMs[_frameLatencyWaitTimingIndex] = waitMs;
            _frameLatencyWaitTimingIndex = (_frameLatencyWaitTimingIndex + 1) % _frameLatencyWaitTimingWindowMs.Length;
            if (_frameLatencyWaitTimingCount < _frameLatencyWaitTimingWindowMs.Length)
            {
                _frameLatencyWaitTimingCount++;
            }
        }
    }

    private void ResetPresentCadence()
    {
        Interlocked.Exchange(ref _lastPresentTick, 0);
        Interlocked.Exchange(ref _presentCadenceBaselinePending, 0);
        Interlocked.Exchange(ref _measuredRefreshIntervalTicks, 0);
        lock (_presentCadenceLock)
        {
            _presentFrameTimeHistory.Reset();
            Array.Clear(_presentIntervalWindowMs, 0, _presentIntervalWindowMs.Length);
            _presentIntervalCount = 0;
            _presentIntervalIndex = 0;
        }

        lock (_pipelineLatencyLock)
        {
            Array.Clear(_pipelineLatencyWindowMs, 0, _pipelineLatencyWindowMs.Length);
            _pipelineLatencyCount = 0;
            _pipelineLatencyIndex = 0;
        }

        lock (_renderCpuTimingLock)
        {
            Array.Clear(_inputUploadCpuTimingWindowMs, 0, _inputUploadCpuTimingWindowMs.Length);
            Array.Clear(_renderSubmitCpuTimingWindowMs, 0, _renderSubmitCpuTimingWindowMs.Length);
            Array.Clear(_presentCallTimingWindowMs, 0, _presentCallTimingWindowMs.Length);
            Array.Clear(_renderTotalCpuTimingWindowMs, 0, _renderTotalCpuTimingWindowMs.Length);
            _renderCpuTimingCount = 0;
            _renderCpuTimingIndex = 0;
        }

        lock (_frameLatencyWaitTimingLock)
        {
            Array.Clear(_frameLatencyWaitTimingWindowMs, 0, _frameLatencyWaitTimingWindowMs.Length);
            _frameLatencyWaitTimingCount = 0;
            _frameLatencyWaitTimingIndex = 0;
        }

        Interlocked.Exchange(ref _frameLatencyWaitCallCount, 0);
        Interlocked.Exchange(ref _frameLatencyWaitSignaledCount, 0);
        Interlocked.Exchange(ref _frameLatencyWaitTimeoutCount, 0);
        Interlocked.Exchange(ref _frameLatencyWaitUnexpectedResultCount, 0);
        Interlocked.Exchange(ref _frameLatencyWaitLastResult, 0);
        Interlocked.Exchange(ref _frameLatencyWaitLastTicks, 0);

        lock (_slowFrameDiagnosticsLock)
        {
            Array.Clear(_slowFrameDiagnostics, 0, _slowFrameDiagnostics.Length);
            _slowFrameDiagnosticsCount = 0;
            _slowFrameDiagnosticsIndex = 0;
        }
    }

    public PreviewSlowFrameDiagnostic[] GetRecentSlowFrameDiagnostics(int maxEntries = 16)
    {
        lock (_slowFrameDiagnosticsLock)
        {
            var take = Math.Min(Math.Max(0, maxEntries), _slowFrameDiagnosticsCount);
            if (take <= 0)
            {
                return Array.Empty<PreviewSlowFrameDiagnostic>();
            }

            var result = new PreviewSlowFrameDiagnostic[take];
            var start = (_slowFrameDiagnosticsIndex - take + _slowFrameDiagnostics.Length) % _slowFrameDiagnostics.Length;
            for (var i = 0; i < take; i++)
            {
                result[i] = _slowFrameDiagnostics[(start + i) % _slowFrameDiagnostics.Length];
            }

            return result;
        }
    }

    private void ResetFirstFrameNotification()
        => Interlocked.Exchange(ref _firstFrameRaised, 0);

    private void NotifyFirstFrameRendered(string message)
    {
        if (Interlocked.Exchange(ref _firstFrameRaised, 1) != 0)
        {
            return;
        }

        StartupTiming.MarkOnce("first_frame_rendered");
        Logger.Log(message);
        if (!_dispatcherQueue.TryEnqueue(() => FirstFrameRendered?.Invoke()))
        {
            Logger.Log("D3D_FIRST_FRAME_UI_ENQUEUE_FAILED");
        }
    }

    private void NotifyRenderThreadFailed(Exception ex)
    {
        Interlocked.Increment(ref _renderThreadFailureCount);
        Volatile.Write(ref _lastRenderThreadFailureType, ex.GetType().Name);
        Volatile.Write(ref _lastRenderThreadFailureMessage, ex.Message);
        Volatile.Write(ref _lastRenderThreadFailureHResult, ex.HResult);

        var reason = $"{ex.GetType().Name}: {ex.Message}";
        if (!_dispatcherQueue.TryEnqueue(() => RenderThreadFailed?.Invoke(reason)))
        {
            Logger.Log("D3D_RENDER_THREAD_FAILURE_UI_ENQUEUE_FAILED");
        }
    }

    private void RecordSlowFrameDiagnostic(
        PendingFrame frame,
        double presentIntervalMs,
        long inputUploadTicks,
        long renderSubmitTicks,
        long presentCallTicks,
        long totalTicks,
        long presentEndTick,
        long estimatedVisibleTick)
    {
        var inputUploadMs = TicksToMs(inputUploadTicks);
        var renderSubmitMs = TicksToMs(renderSubmitTicks);
        var presentCallMs = TicksToMs(presentCallTicks);
        var totalMs = TicksToMs(totalTicks);
        if (!IsValidRenderCpuStageMs(totalMs))
        {
            return;
        }

        var expectedIntervalMs = _startupFps > 0 ? 1000.0 / _startupFps : 8.333;
        var thresholdMs = _slowFrameDiagnosticThresholdMs > 0
            ? _slowFrameDiagnosticThresholdMs
            : Math.Max(expectedIntervalMs * 1.25, expectedIntervalMs + 2.0);

        var dxgiSlip = CaptureSlowFrameDxgiSlipSnapshot();
        if ((presentIntervalMs <= 0 || presentIntervalMs < thresholdMs) &&
            totalMs < thresholdMs &&
            presentCallMs < thresholdMs &&
            !dxgiSlip.IsRefreshSlip)
        {
            return;
        }

        var schedulerToPresentMs = frame.SchedulerSubmitTick > 0 && presentEndTick > frame.SchedulerSubmitTick
            ? TicksToMs(presentEndTick - frame.SchedulerSubmitTick)
            : 0;
        var pipelineLatencyMs = frame.ArrivalTick > 0 && estimatedVisibleTick > frame.ArrivalTick
            ? TicksToMs(estimatedVisibleTick - frame.ArrivalTick)
            : 0;
        var worstObservedMs = Math.Max(
            Math.Max(presentIntervalMs > 0 ? presentIntervalMs : 0, totalMs),
            presentCallMs);
        var worstOverBudgetMs = Math.Max(0, worstObservedMs - expectedIntervalMs);
        var slowReason = BuildSlowFrameDiagnosticReason(
            presentIntervalMs,
            totalMs,
            presentCallMs,
            dxgiSlip.IsRefreshSlip,
            thresholdMs);
        var sample = new PreviewSlowFrameDiagnostic
        {
            PreviewPresentId = frame.PreviewPresentId,
            SourceSequenceNumber = frame.SourceSequenceNumber,
            QpcTimestamp = presentEndTick,
            UtcUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PresentIntervalMs = presentIntervalMs,
            InputUploadCpuMs = IsValidRenderCpuStageMs(inputUploadMs) ? inputUploadMs : 0,
            RenderSubmitCpuMs = IsValidRenderCpuStageMs(renderSubmitMs) ? renderSubmitMs : 0,
            PresentCallMs = IsValidRenderCpuStageMs(presentCallMs) ? presentCallMs : 0,
            TotalFrameCpuMs = totalMs,
            SchedulerToPresentMs = schedulerToPresentMs,
            PipelineLatencyMs = pipelineLatencyMs,
            ExpectedIntervalMs = expectedIntervalMs,
            DiagnosticThresholdMs = thresholdMs,
            WorstOverBudgetMs = worstOverBudgetMs,
            SlowReason = slowReason,
            PendingFrameCount = PendingFrameCount,
            DxgiPresentDelta = dxgiSlip.PresentDelta,
            DxgiPresentRefreshDelta = dxgiSlip.PresentRefreshDelta,
            DxgiSyncRefreshDelta = dxgiSlip.SyncRefreshDelta,
            DxgiMissedRefreshCount = dxgiSlip.MissedRefreshCount
        };

        lock (_slowFrameDiagnosticsLock)
        {
            _slowFrameDiagnostics[_slowFrameDiagnosticsIndex] = sample;
            _slowFrameDiagnosticsIndex = (_slowFrameDiagnosticsIndex + 1) % _slowFrameDiagnostics.Length;
            if (_slowFrameDiagnosticsCount < _slowFrameDiagnostics.Length)
            {
                _slowFrameDiagnosticsCount++;
            }
        }
    }

    private SlowFrameDxgiSlipSnapshot CaptureSlowFrameDxgiSlipSnapshot()
    {
        // Called exclusively on the render thread right after TrackDxgiFrameStatistics,
        // which is the sole writer of these fields — read directly without taking the
        // stats lock on every presented frame.
        var frameStatisticsFrameCounter = Interlocked.Read(ref _dxgiFrameStatisticsFrameCounter);
        var presentDelta = _dxgiFrameStatisticsLastPresentDelta;
        var presentRefreshDelta = _dxgiFrameStatisticsLastPresentRefreshDelta;
        var syncRefreshDelta = _dxgiFrameStatisticsLastSyncRefreshDelta;
        var missedRefreshCount = _dxgiFrameStatisticsMissedRefreshCount;
        var lastCadenceMissedRefreshes = _dxgiFrameStatisticsLastCadenceMissedRefreshes;
        var frameStatisticsLastSampleFrameCounter = _dxgiFrameStatisticsLastSampleFrameCounter;

        // A slip is a refresh where a new frame was due, not every refresh beyond one per present: a 60 fps source on
        // a 120 Hz display spans two refreshes per frame by design and would otherwise fill the ring with on-time frames.
        var isRefreshSlip =
            frameStatisticsLastSampleFrameCounter == frameStatisticsFrameCounter &&
            lastCadenceMissedRefreshes > 0;

        return new SlowFrameDxgiSlipSnapshot(
            PresentDelta: presentDelta,
            PresentRefreshDelta: presentRefreshDelta,
            SyncRefreshDelta: syncRefreshDelta,
            MissedRefreshCount: missedRefreshCount,
            IsRefreshSlip: isRefreshSlip);
    }

    private static string BuildSlowFrameDiagnosticReason(
        double presentIntervalMs,
        double totalFrameCpuMs,
        double presentCallMs,
        bool dxgiRefreshSlip,
        double thresholdMs)
    {
        var reason = string.Empty;
        AppendSlowFrameReason(ref reason, presentIntervalMs >= thresholdMs, "present_interval");
        AppendSlowFrameReason(ref reason, totalFrameCpuMs >= thresholdMs, "total_cpu");
        AppendSlowFrameReason(ref reason, presentCallMs >= thresholdMs, "present_call");
        AppendSlowFrameReason(ref reason, dxgiRefreshSlip, "dxgi_refresh_slip");
        return reason.Length > 0 ? reason : "unknown";
    }

    private static void AppendSlowFrameReason(ref string reason, bool condition, string token)
    {
        if (!condition)
        {
            return;
        }

        reason = reason.Length == 0 ? token : $"{reason}+{token}";
    }

    // Sorts samples in place: callers pass private scratch, never a published window.
    private static CpuStageTimingMetrics SummarizeCpuStageTiming(Span<double> samples)
    {
        if (samples.IsEmpty)
        {
            return new CpuStageTimingMetrics(0, 0, 0, 0, 0);
        }

        samples.Sort();
        var sum = 0.0;
        var max = 0.0;
        for (var i = 0; i < samples.Length; i++)
        {
            sum += samples[i];
            if (samples[i] > max)
            {
                max = samples[i];
            }
        }

        return new CpuStageTimingMetrics(
            samples.Length,
            sum / samples.Length,
            PercentileHelpers.FromSorted(samples, 0.95),
            PercentileHelpers.FromSorted(samples, 0.99),
            max);
    }

    private static double TicksToMs(long ticks)
        => ticks <= 0 ? 0 : ticks * 1000.0 / Stopwatch.Frequency;

    private static bool IsValidRenderCpuStageMs(double value)
        => value >= 0 && value <= 5000 && !double.IsNaN(value) && !double.IsInfinity(value);
}
