using System;
using System.Runtime.InteropServices;
using System.Threading;
using Sussudio.Services.Flashback;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Sussudio.Services.Preview;

internal sealed partial class D3D11PreviewRenderer
{
    private const int ThumbnailWidth = FlashbackThumbnailStripStore.ThumbnailWidth;
    private const int ThumbnailHeight = FlashbackThumbnailStripStore.ThumbnailHeight;
    private const int ThumbnailStagingSlotCount = 2;

    private Func<int>? _thumbnailIntervalMsProvider;
    private Action<int, int, byte[]>? _thumbnailCapturedCallback;
    private long _lastThumbnailDispatchTick;
    private int _cachedThumbnailIntervalMs;
    private long _lastThumbnailIntervalPollTick;
    private bool _loggedThumbnailFailure;

    private ID3D11Texture2D? _thumbRenderTarget;
    private ID3D11RenderTargetView? _thumbRtv;
    private ID3D11Texture2D?[]? _thumbStaging;
    private bool[]? _thumbStagingPending;
    private int _thumbStagingWriteIndex;

    private ID3D11VideoProcessorEnumerator? _thumbVpEnumerator;
    private ID3D11VideoProcessor? _thumbVp;
    private ID3D11VideoProcessorOutputView? _thumbVpOutputView;
    private int _thumbVpInputWidth;
    private int _thumbVpInputHeight;
    private bool _thumbVpInputHdr;
    private bool _thumbVpFullRange;

    /// <summary>
    /// Attaches an optional zero-stall live thumbnail tap used to populate the Flashback
    /// timeline filmstrip. Passing null callbacks disables thumbnail capture completely.
    /// </summary>
    public void SetThumbnailCaptureCallbacks(
        Func<int>? intervalMsProvider,
        Action<int, int, byte[]>? thumbnailCapturedCallback)
    {
        Volatile.Write(ref _thumbnailIntervalMsProvider, intervalMsProvider);
        Volatile.Write(ref _thumbnailCapturedCallback, thumbnailCapturedCallback);
        Interlocked.Exchange(ref _lastThumbnailDispatchTick, 0);
        Volatile.Write(ref _cachedThumbnailIntervalMs, 0);
        Interlocked.Exchange(ref _lastThumbnailIntervalPollTick, 0);
    }

    private bool ShouldDispatchThumbnailNow(out int stagingSlot)
    {
        stagingSlot = -1;
        var callback = Volatile.Read(ref _thumbnailCapturedCallback);
        var intervalProvider = Volatile.Read(ref _thumbnailIntervalMsProvider);
        if (callback == null || intervalProvider == null || _device == null || _deviceContext == null)
        {
            return false;
        }

        // Check the cheap monotonic tick gate before querying intervalProvider so the
        // 120-240 Hz render loop skips unnecessary delegate calls between captures.
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastThumbnailDispatchTick);
        var cachedInterval = Volatile.Read(ref _cachedThumbnailIntervalMs);
        if (last != 0 && cachedInterval > 0 && now - last < cachedInterval)
        {
            return false;
        }

        if (cachedInterval <= 0)
        {
            var lastPoll = Interlocked.Read(ref _lastThumbnailIntervalPollTick);
            if (lastPoll != 0 && now - lastPoll < 250)
            {
                return false;
            }
        }

        var intervalMs = intervalProvider();
        Volatile.Write(ref _cachedThumbnailIntervalMs, intervalMs);
        Interlocked.Exchange(ref _lastThumbnailIntervalPollTick, now);
        if (intervalMs <= 0)
        {
            return false;
        }

        if (last != 0 && now - last < intervalMs)
        {
            return false;
        }

        EnsureThumbnailStagingArrays();
        var candidate = _thumbStagingWriteIndex;
        if (_thumbStagingPending![candidate])
        {
            return false;
        }

        stagingSlot = candidate;
        return true;
    }

    private void TryCaptureShaderThumbnail(
        ID3D11PixelShader? pixelShader,
        ID3D11ShaderResourceView ySrv,
        ID3D11ShaderResourceView uvSrv,
        int sourceWidth,
        int sourceHeight)
    {
        if (pixelShader == null || _fullscreenVS == null || _linearSampler == null)
        {
            return;
        }

        if (!ShouldDispatchThumbnailNow(out var stagingSlot))
        {
            return;
        }

        try
        {
            if (!EnsureThumbnailTargets() || _thumbRtv == null || _thumbRenderTarget == null || _thumbStaging?[stagingSlot] == null)
            {
                return;
            }

            var thumbViewport = ComputeThumbnailViewport(sourceWidth, sourceHeight);
            _rtvArray[0] = _thumbRtv;
            _deviceContext!.OMSetRenderTargets(1, _rtvArray, null);
            _deviceContext.ClearRenderTargetView(_thumbRtv, new Color4(0.0f, 0.0f, 0.0f, 1.0f));
            _viewportArray[0] = thumbViewport;
            _deviceContext.RSSetViewports(1, _viewportArray);
            _deviceContext.IASetInputLayout(null);
            _deviceContext.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _deviceContext.VSSetShader(_fullscreenVS, EmptyClassInstances, 0);
            _deviceContext.PSSetShader(pixelShader, EmptyClassInstances, 0);
            _samplerArray[0] = _linearSampler;
            _deviceContext.PSSetSamplers(0, 1, _samplerArray);
            _srvArray2[0] = ySrv;
            _srvArray2[1] = uvSrv;
            _deviceContext.PSSetShaderResources(0, 2, _srvArray2);
            UpdateViewportConstantBuffer(thumbViewport);

            _deviceContext.Draw(3, 0);
            _deviceContext.CopyResource(_thumbStaging![stagingSlot]!, _thumbRenderTarget);

            _thumbStagingPending![stagingSlot] = true;
            _thumbStagingWriteIndex = (stagingSlot + 1) % ThumbnailStagingSlotCount;
            Interlocked.Exchange(ref _lastThumbnailDispatchTick, Environment.TickCount64);
        }
        catch (Exception ex) when (!IsDeviceLostException(ex))
        {
            LogThumbnailFailureOnce("shader", ex);
        }
    }

    private void TryCaptureVideoProcessorThumbnail(PendingFrame frame)
    {
        if (!ShouldDispatchThumbnailNow(out var stagingSlot))
        {
            return;
        }

        ID3D11Texture2D? sourceTexture;
        int subresourceIndex;
        if (frame.D3DTexture != null)
        {
            sourceTexture = frame.D3DTexture;
            subresourceIndex = frame.D3DSubresourceIndex;
        }
        else if (_inputTextures.Length > 0)
        {
            var lastRingIdx = (_inputTextureRingIndex + _inputTextures.Length - 1) % _inputTextures.Length;
            sourceTexture = _inputTextures[lastRingIdx];
            subresourceIndex = 0;
        }
        else
        {
            return;
        }

        if (sourceTexture == null || _videoDevice == null || _videoContext == null || _videoContext1 == null)
        {
            return;
        }

        try
        {
            if (!EnsureThumbnailTargets() || _thumbRenderTarget == null || _thumbStaging?[stagingSlot] == null)
            {
                return;
            }

            if (!EnsureThumbnailVideoProcessor(frame.Width, frame.Height, frame.IsHdr) ||
                _thumbVp == null ||
                _thumbVpEnumerator == null ||
                _thumbVpOutputView == null)
            {
                return;
            }

            var desc = sourceTexture.Description;
            var mipLevels = Math.Max(1, (int)desc.MipLevels);
            var arraySize = Math.Max(1, (int)desc.ArraySize);
            var normalizedSubresource = PreviewInputViewCache<ExternalInputView>.NormalizeSubresource(subresourceIndex, mipLevels, arraySize);
            var inputViewDesc = new VideoProcessorInputViewDescription
            {
                ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorInputView
                {
                    MipSlice = (uint)(normalizedSubresource % mipLevels),
                    ArraySlice = (uint)(normalizedSubresource / mipLevels)
                }
            };

            using var thumbInputView = _videoDevice.CreateVideoProcessorInputView(sourceTexture, _thumbVpEnumerator, inputViewDesc);
            _vpStreamArray[0] = new VideoProcessorStream { Enable = true, InputSurface = thumbInputView };
            var bltResult = _videoContext.VideoProcessorBlt(_thumbVp, _thumbVpOutputView, 0, 1, _vpStreamArray);
            if (bltResult.Failure)
            {
                return;
            }

            _deviceContext!.CopyResource(_thumbStaging![stagingSlot]!, _thumbRenderTarget);
            _thumbStagingPending![stagingSlot] = true;
            _thumbStagingWriteIndex = (stagingSlot + 1) % ThumbnailStagingSlotCount;
            Interlocked.Exchange(ref _lastThumbnailDispatchTick, Environment.TickCount64);
        }
        catch (Exception ex) when (!IsDeviceLostException(ex))
        {
            LogThumbnailFailureOnce("vp", ex);
        }
    }

    private void TryDrainPendingThumbnailReadback()
    {
        if (_deviceContext == null || _thumbStaging == null || _thumbStagingPending == null)
        {
            return;
        }

        var callback = Volatile.Read(ref _thumbnailCapturedCallback);
        var slotCount = Math.Min(_thumbStaging.Length, _thumbStagingPending.Length);
        for (var i = 0; i < slotCount; i++)
        {
            if (!_thumbStagingPending[i])
            {
                continue;
            }

            var staging = _thumbStaging[i];
            if (staging == null)
            {
                _thumbStagingPending[i] = false;
                continue;
            }

            try
            {
                var mapResult = _deviceContext.Map(
                    staging,
                    0,
                    MapMode.Read,
                    Vortice.Direct3D11.MapFlags.DoNotWait,
                    out var mapped);
                if (mapResult.Failure)
                {
                    // GPU copy is still in flight; try again on the next frame with zero stall.
                    continue;
                }

                byte[]? pixels = null;
                try
                {
                    if (callback != null)
                    {
                        var rowBytes = ThumbnailWidth * 4;
                        pixels = new byte[rowBytes * ThumbnailHeight];
                        for (var y = 0; y < ThumbnailHeight; y++)
                        {
                            var srcRow = IntPtr.Add(mapped.DataPointer, y * (int)mapped.RowPitch);
                            Marshal.Copy(srcRow, pixels, y * rowBytes, rowBytes);
                        }
                    }
                }
                finally
                {
                    _deviceContext.Unmap(staging, 0);
                    _thumbStagingPending[i] = false;
                }

                if (pixels != null && callback != null)
                {
                    callback(ThumbnailWidth, ThumbnailHeight, pixels);
                }
            }
            catch (Exception ex) when (!IsDeviceLostException(ex))
            {
                _thumbStagingPending[i] = false;
                LogThumbnailFailureOnce("readback", ex);
            }
        }
    }

    private void EnsureThumbnailStagingArrays()
    {
        if (_thumbStaging == null || _thumbStaging.Length != ThumbnailStagingSlotCount)
        {
            _thumbStaging = new ID3D11Texture2D?[ThumbnailStagingSlotCount];
        }

        if (_thumbStagingPending == null || _thumbStagingPending.Length != ThumbnailStagingSlotCount)
        {
            _thumbStagingPending = new bool[ThumbnailStagingSlotCount];
        }
    }

    private bool EnsureThumbnailTargets()
    {
        if (_device == null)
        {
            return false;
        }

        EnsureThumbnailStagingArrays();
        if (_thumbRenderTarget != null && _thumbRtv != null && _thumbStaging![0] != null)
        {
            return true;
        }

        DisposeThumbnailTargets();
        EnsureThumbnailStagingArrays();

        _thumbRenderTarget = _device.CreateTexture2D(new Texture2DDescription(
            Format.B8G8R8A8_UNorm,
            ThumbnailWidth,
            ThumbnailHeight,
            1,
            1,
            BindFlags.RenderTarget,
            ResourceUsage.Default,
            CpuAccessFlags.None,
            1,
            0,
            ResourceOptionFlags.None));

        _thumbRtv = _device.CreateRenderTargetView(_thumbRenderTarget);

        var stagingDesc = new Texture2DDescription(
            Format.B8G8R8A8_UNorm,
            ThumbnailWidth,
            ThumbnailHeight,
            1,
            1,
            BindFlags.None,
            ResourceUsage.Staging,
            CpuAccessFlags.Read,
            1,
            0,
            ResourceOptionFlags.None);

        for (var i = 0; i < ThumbnailStagingSlotCount; i++)
        {
            _thumbStaging![i] = _device.CreateTexture2D(stagingDesc);
            _thumbStagingPending![i] = false;
        }

        _thumbStagingWriteIndex = 0;
        return true;
    }

    private bool EnsureThumbnailVideoProcessor(int inputWidth, int inputHeight, bool isHdr)
    {
        if (_videoDevice == null || _videoContext == null || _videoContext1 == null || _thumbRenderTarget == null)
        {
            return false;
        }

        var fullRange = Volatile.Read(ref _fullRangeInput);
        if (_thumbVp != null &&
            _thumbVpEnumerator != null &&
            _thumbVpOutputView != null &&
            _thumbVpInputWidth == inputWidth &&
            _thumbVpInputHeight == inputHeight &&
            _thumbVpInputHdr == isHdr &&
            _thumbVpFullRange == fullRange)
        {
            return true;
        }

        DisposeThumbnailVideoProcessor();

        var frameRate = new Rational(60, 1);
        var contentDesc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = frameRate,
            InputWidth = (uint)Math.Max(2, inputWidth),
            InputHeight = (uint)Math.Max(2, inputHeight),
            OutputFrameRate = frameRate,
            OutputWidth = ThumbnailWidth,
            OutputHeight = ThumbnailHeight,
            Usage = VideoUsage.PlaybackNormal
        };

        _thumbVpEnumerator = _videoDevice.CreateVideoProcessorEnumerator(contentDesc);
        _thumbVp = _videoDevice.CreateVideoProcessor(_thumbVpEnumerator, 0);
        _thumbVpOutputView = _videoDevice.CreateVideoProcessorOutputView(
            _thumbRenderTarget,
            _thumbVpEnumerator,
            new VideoProcessorOutputViewDescription
            {
                ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 }
            });

        var srcRect = new Vortice.RawRect(0, 0, inputWidth, inputHeight);
        var dstRect = ComputeLetterboxRect(inputWidth, inputHeight, ThumbnailWidth, ThumbnailHeight);
        var targetRect = new Vortice.RawRect(0, 0, ThumbnailWidth, ThumbnailHeight);
        _videoContext.VideoProcessorSetStreamFrameFormat(_thumbVp, 0, VideoFrameFormat.Progressive);
        _videoContext.VideoProcessorSetStreamAutoProcessingMode(_thumbVp, 0, false);
        _videoContext.VideoProcessorSetStreamSourceRect(_thumbVp, 0, true, srcRect);
        _videoContext.VideoProcessorSetStreamDestRect(_thumbVp, 0, true, dstRect);
        _videoContext.VideoProcessorSetOutputTargetRect(_thumbVp, true, targetRect);
        _videoContext.VideoProcessorSetOutputBackgroundColor(_thumbVp, false, new VideoColor());

        var inputColorSpace = isHdr
            ? ColorSpaceType.YcbcrStudioG2084LeftP2020
            : fullRange
                ? ColorSpaceType.YcbcrFullG22LeftP709
                : ColorSpaceType.YcbcrStudioG22LeftP709;
        _videoContext1.VideoProcessorSetStreamColorSpace1(_thumbVp, 0, inputColorSpace);
        _videoContext1.VideoProcessorSetOutputColorSpace1(_thumbVp, ColorSpaceType.RgbFullG22NoneP709);

        _thumbVpInputWidth = inputWidth;
        _thumbVpInputHeight = inputHeight;
        _thumbVpInputHdr = isHdr;
        _thumbVpFullRange = fullRange;
        return true;
    }

    private static Viewport ComputeThumbnailViewport(int sourceWidth, int sourceHeight)
    {
        var rect = ComputeLetterboxRect(sourceWidth, sourceHeight, ThumbnailWidth, ThumbnailHeight);
        return new Viewport(
            rect.Left,
            rect.Top,
            Math.Max(1, rect.Right - rect.Left),
            Math.Max(1, rect.Bottom - rect.Top),
            0.0f,
            1.0f);
    }

    private void DisposeThumbnailVideoProcessor()
    {
        _thumbVpOutputView?.Dispose();
        _thumbVpOutputView = null;
        _thumbVp?.Dispose();
        _thumbVp = null;
        _thumbVpEnumerator?.Dispose();
        _thumbVpEnumerator = null;
        _thumbVpInputWidth = 0;
        _thumbVpInputHeight = 0;
    }

    private void DisposeThumbnailTargets()
    {
        DisposeThumbnailVideoProcessor();
        _thumbRtv?.Dispose();
        _thumbRtv = null;
        _thumbRenderTarget?.Dispose();
        _thumbRenderTarget = null;
        if (_thumbStaging != null)
        {
            for (var i = 0; i < _thumbStaging.Length; i++)
            {
                _thumbStaging[i]?.Dispose();
                _thumbStaging[i] = null;
            }
        }

        if (_thumbStagingPending != null)
        {
            Array.Clear(_thumbStagingPending, 0, _thumbStagingPending.Length);
        }
    }

    private void DisposeThumbnailResources()
    {
        DisposeThumbnailTargets();
    }

    private void LogThumbnailFailureOnce(string stage, Exception ex)
    {
        if (_loggedThumbnailFailure)
        {
            return;
        }

        _loggedThumbnailFailure = true;
        Logger.Log($"D3D11_PREVIEW_THUMBNAIL_WARN stage={stage} type={ex.GetType().Name} hr=0x{ex.HResult:X8} msg='{ex.Message}'");
    }
}
