using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using Sussudio.Services.Contracts;
using Sussudio.Services.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sussudio.Services.Capture.Mjpeg;

/// <summary>
/// Hardware-accelerated NVIDIA CUVID/NVDEC MJPEG decoder backed directly by driver-bundled
/// <c>nvcuda.dll</c> and <c>nvcuvid.dll</c> (zero external SDK dependencies).
/// Decodes baseline MJPEG streams (including DRI == 0 streams such as the Elgato 4K X)
/// across isolated per-worker CUVID decoders and transfers decoded NV12 frames purely in
/// VRAM via CUDA-&gt;D3D11 interop into <see cref="D3D11GpuMjpegDecoder"/>'s shared NV12 ring.
/// </summary>
internal sealed unsafe class NvdecGpuMjpegDecoder : IDisposable
{
    private const int CudaVideoCodecJpeg = 5;
    private const int CudaVideoChroma420 = 1;
    private const int CudaVideoChroma422 = 2;
    private const int CudaVideoChroma444 = 3;
    private const int CudaVideoSurfaceFormatNv12 = 0;
    private const int CudaVideoDeinterlaceWeave = 0;
    private const uint CudaVideoCreateDefault = 0;

    private const uint CuD3D11DeviceListAll = 1;
    private const uint CuCtxSchedBlockingSync = 4;
    private const uint CuStreamDefault = 0;
    private const uint CuStreamNonBlocking = 1;
    private const uint CuEventDisableTiming = 2;
    private const uint CuGraphicsMapFlagsWriteDiscard = 2;
    private const int CuMemoryTypeDevice = 2;

    private readonly NvdecApi _api;
    private readonly ID3D11Device _d3dDevice;
    private readonly IntPtr _cuCtx;
    private readonly IntPtr _submitStream;
    private readonly string _deviceName;
    private readonly WorkerSlot[] _workers;
    private readonly ConcurrentBag<CudaNv12Frame> _framePool = new();
    private int _pooledFrameCount;
    private int MaxPooledCudaFrames => Math.Max(8, _workers.Length * 3 + 4);

    private readonly bool _supports420;
    private readonly bool _supports422;
    private readonly bool _supports444;
    private readonly int _minWidth;
    private readonly int _minHeight;
    private readonly int _maxWidth;
    private readonly int _maxHeight;
    private readonly uint _maxMbCount;

    // Interop staging ByteAddressBuffer owned exclusively by the GPU submit thread.
    private ID3D11Buffer? _rawNv12Buffer;
    private ID3D11ShaderResourceView? _rawNv12Srv;
    private IntPtr _cudaRawBufRes;
    private int _rawNv12BufferBytes;

    private bool _disposed;

    public int WorkerCount => _workers.Length;
    public string DeviceName => _deviceName;

    internal sealed class CudaNv12Frame
    {
        public ulong DevicePtr;
        public IntPtr ReadyEvent;
        public int Width;
        public int Height;
        public int RowStride;
        public int ByteSize;
    }

    private sealed class WorkerSlot
    {
        public IntPtr VidLock;
        public IntPtr Stream;
        public IntPtr Decoder;
        public int DecoderWidth;
        public int DecoderHeight;
        public JpegSubsampling DecoderSubsampling;
    }

    private NvdecGpuMjpegDecoder(
        NvdecApi api,
        ID3D11Device d3dDevice,
        IntPtr cuCtx,
        IntPtr submitStream,
        string deviceName,
        WorkerSlot[] workers,
        bool supports420,
        bool supports422,
        bool supports444,
        int minWidth,
        int minHeight,
        int maxWidth,
        int maxHeight,
        uint maxMbCount)
    {
        _api = api;
        _d3dDevice = d3dDevice;
        _cuCtx = cuCtx;
        _submitStream = submitStream;
        _deviceName = deviceName;
        _workers = workers;
        _supports420 = supports420;
        _supports422 = supports422;
        _supports444 = supports444;
        _minWidth = minWidth;
        _minHeight = minHeight;
        _maxWidth = maxWidth;
        _maxHeight = maxHeight;
        _maxMbCount = maxMbCount;
    }

    public static bool TryCreate(
        ID3D11Device d3dDevice,
        int width,
        int height,
        out NvdecGpuMjpegDecoder? decoder,
        out string reason)
    {
        decoder = null;
        if (d3dDevice == null)
        {
            reason = "null_d3d_device";
            return false;
        }

        if (!NvdecApi.TryGet(out var api, out reason))
        {
            return false;
        }

        var rcInit = api.CuInit(0);
        if (rcInit != 0)
        {
            reason = $"cuInit_failed_{rcInit}";
            return false;
        }

        int cudaDev = 0;
        var rcMatch = api.CuD3D11GetDevices(out var devCount, &cudaDev, 1, d3dDevice.NativePointer, CuD3D11DeviceListAll);
        if (rcMatch != 0 || devCount == 0)
        {
            reason = $"non_nvidia_or_unmatched_d3d11_adapter_rc_{rcMatch}_count_{devCount}";
            return false;
        }

        var deviceName = ReadDeviceName(api, cudaDev);

        var rcCtx = api.CuCtxCreate(out var cuCtx, CuCtxSchedBlockingSync, cudaDev);
        if (rcCtx != 0 || cuCtx == IntPtr.Zero)
        {
            reason = $"cuCtxCreate_failed_{rcCtx}";
            return false;
        }

        var contextActive = true;
        IntPtr submitStream = IntPtr.Zero;
        WorkerSlot[]? workers = null;
        try
        {
            var caps420 = QueryCaps(api, CudaVideoChroma420);
            var caps422 = QueryCaps(api, CudaVideoChroma422);
            var caps444 = QueryCaps(api, CudaVideoChroma444);

            var supports420 = IsCapsUsableForNv12(caps420);
            var supports422 = IsCapsUsableForNv12(caps422);
            var supports444 = IsCapsUsableForNv12(caps444);

            if (!supports420 && !supports422 && !supports444)
            {
                reason = $"nvdec_jpeg_nv12_unsupported_420={caps420.IsSupported}_mask=0x{caps420.OutputFormatMask:X}";
                return false;
            }

            var refCaps = supports420 ? caps420 : (supports422 ? caps422 : caps444);
            var minW = Math.Max(16, (int)refCaps.MinWidth);
            var minH = Math.Max(16, (int)refCaps.MinHeight);
            var maxW = (int)refCaps.MaxWidth;
            var maxH = (int)refCaps.MaxHeight;
            var maxMb = refCaps.MaxMbCount;

            if (width > 0 && height > 0 && !FitsLimits(width, height, minW, minH, maxW, maxH, maxMb))
            {
                reason = $"resolution_{width}x{height}_outside_nvdec_limits_{minW}x{minH}_to_{maxW}x{maxH}";
                return false;
            }

            var rcStream = api.CuStreamCreate(out submitStream, CuStreamNonBlocking);
            if (rcStream != 0 || submitStream == IntPtr.Zero)
            {
                reason = $"cuStreamCreate_submit_failed_{rcStream}";
                return false;
            }

            var workerCount = ChooseWorkerCount(api);
            workers = new WorkerSlot[workerCount];
            for (var i = 0; i < workerCount; i++)
            {
                var rcLock = api.CuvidCtxLockCreate(out var vidLock, cuCtx);
                if (rcLock != 0 || vidLock == IntPtr.Zero)
                {
                    reason = $"cuvidCtxLockCreate_failed_{rcLock}";
                    return false;
                }

                // Use CU_STREAM_DEFAULT (0) rather than CU_STREAM_NON_BLOCKING so worker
                // cuMemcpy2DAsync calls implicitly order after CUVID JPEG kernels launched
                // on the legacy default stream (stream 0).
                var rcWStream = api.CuStreamCreate(out var wStream, CuStreamDefault);
                if (rcWStream != 0 || wStream == IntPtr.Zero)
                {
                    api.CuvidCtxLockDestroy(vidLock);
                    reason = $"cuStreamCreate_worker_{i}_failed_{rcWStream}";
                    return false;
                }

                workers[i] = new WorkerSlot
                {
                    VidLock = vidLock,
                    Stream = wStream,
                };
            }

            // Leave the creating thread with a clean CUDA context stack; worker and submit
            // threads attach explicitly via AttachCurrentThread / DetachCurrentThread.
            api.CuCtxPopCurrent(out _);
            contextActive = false;

            decoder = new NvdecGpuMjpegDecoder(
                api,
                d3dDevice,
                cuCtx,
                submitStream,
                deviceName,
                workers,
                supports420,
                supports422,
                supports444,
                minW,
                minH,
                maxW,
                maxH,
                maxMb);
            reason = "ok";

            Logger.Log(
                $"GPU_MJPEG_NVDEC_INIT device='{deviceName}' workers={workerCount} " +
                $"caps=420:{(supports420 ? 1 : 0)},422:{(supports422 ? 1 : 0)},444:{(supports444 ? 1 : 0)} " +
                $"max={maxW}x{maxH}");
            return true;
        }
        catch (Exception ex)
        {
            reason = $"nvdec_init_exception_{ex.GetType().Name}";
            Logger.Log($"GPU_MJPEG_NVDEC_INIT_FAIL reason={reason} msg='{ex.Message}'");
            return false;
        }
        finally
        {
            if (decoder == null)
            {
                if (workers != null)
                {
                    for (var i = 0; i < workers.Length; i++)
                    {
                        if (workers[i] == null) continue;
                        if (workers[i].Stream != IntPtr.Zero) api.CuStreamDestroy(workers[i].Stream);
                        if (workers[i].VidLock != IntPtr.Zero) api.CuvidCtxLockDestroy(workers[i].VidLock);
                    }
                }

                if (submitStream != IntPtr.Zero)
                {
                    api.CuStreamDestroy(submitStream);
                }

                if (contextActive)
                {
                    api.CuCtxPopCurrent(out _);
                }

                api.CuCtxDestroy(cuCtx);
            }
        }
    }

    public bool SupportsFrame(int width, int height, JpegSubsampling subsampling)
    {
        if (_disposed || width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0)
        {
            return false;
        }

        var subOk = subsampling switch
        {
            JpegSubsampling.Yuv420 => _supports420,
            JpegSubsampling.Yuv422 => _supports422,
            JpegSubsampling.Yuv444 => _supports444,
            _ => false,
        };
        return subOk && FitsLimits(width, height, _minWidth, _minHeight, _maxWidth, _maxHeight, _maxMbCount);
    }

    public void AttachCurrentThread()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var rc = _api.CuCtxPushCurrent(_cuCtx);
        if (rc != 0)
        {
            throw new InvalidOperationException($"cuCtxPushCurrent failed (rc={rc}).");
        }
    }

    public void DetachCurrentThread()
    {
        if (_disposed)
        {
            return;
        }

        _api.CuCtxPopCurrent(out _);
    }

    /// <summary>
    /// Decodes a single baseline MJPEG frame on the calling worker thread's dedicated CUVID
    /// decoder and copies the decoded NV12 surface asynchronously in VRAM into a pooled
    /// linear CUDA buffer so the decoder surface can be reused immediately with zero contention.
    /// </summary>
    public bool TryDecodeOnWorker(
        int workerIndex,
        ReadOnlySpan<byte> jpegData,
        JpegParsedFrameHeader header,
        out CudaNv12Frame? decodedFrame,
        out string? errorReason)
    {
        decodedFrame = null;
        errorReason = null;

        if (_disposed || (uint)workerIndex >= (uint)_workers.Length)
        {
            errorReason = "invalid_worker_or_disposed";
            return false;
        }

        var width = header.Width;
        var height = header.Height;
        var subsampling = header.Subsampling;
        if (!SupportsFrame(width, height, subsampling))
        {
            errorReason = $"unsupported_frame_{width}x{height}_{subsampling}";
            return false;
        }

        var slot = _workers[workerIndex];
        if (!EnsureWorkerDecoder(slot, width, height, subsampling, out errorReason))
        {
            return false;
        }

        ulong mappedDevPtr = 0;
        var mapped = false;
        CudaNv12Frame? frame = null;

        try
        {
            fixed (byte* jpgPtr = jpegData)
            {
                uint sliceOffset = 0;
                CuvidPicParams pic = default;
                pic.PicWidthInMbs = (width + 15) >> 4;
                pic.FrameHeightInMbs = (height + 15) >> 4;
                pic.CurrPicIdx = 0;
                pic.BitstreamDataLen = (uint)jpegData.Length;
                pic.BitstreamData = jpgPtr;
                pic.NumSlices = 1;
                pic.SliceDataOffsets = &sliceOffset;
                pic.IntraPicFlag = 1;

                var rcDec = _api.CuvidDecodePicture(slot.Decoder, &pic);
                if (rcDec != 0)
                {
                    errorReason = $"cuvidDecodePicture_rc_{rcDec}";
                    return false;
                }
            }

            CuvidProcParams vpp = default;
            vpp.ProgressiveFrame = 1;
            vpp.OutputStream = slot.Stream;

            var rcMap = _api.CuvidMapVideoFrame64(slot.Decoder, 0, out mappedDevPtr, out var pitch, &vpp);
            if (rcMap != 0 || mappedDevPtr == 0)
            {
                errorReason = $"cuvidMapVideoFrame64_rc_{rcMap}";
                return false;
            }

            mapped = true;
            frame = RentCudaFrame(width, height, out errorReason);
            if (frame == null)
            {
                return false;
            }

            CudaMemcpy2D cp = default;
            cp.SrcMemoryType = CuMemoryTypeDevice;
            cp.SrcDevice = mappedDevPtr;
            cp.SrcPitch = pitch;
            cp.DstMemoryType = CuMemoryTypeDevice;
            cp.DstDevice = frame.DevicePtr;
            cp.DstPitch = (nuint)frame.RowStride;
            cp.WidthInBytes = (nuint)width;
            cp.Height = (nuint)(height + (height >> 1));

            var rcCopy = _api.CuMemcpy2DAsync(&cp, slot.Stream);
            if (rcCopy != 0)
            {
                errorReason = $"cuMemcpy2DAsync_rc_{rcCopy}";
                return false;
            }

            // Ensure the async VRAM copy from the mapped CUVID surface finishes before
            // cuvidUnmapVideoFrame64 releases the mapping in finally; under heavy GPU
            // contention unmapping early can let CUVID reclaim/zero the surface mid-copy.
            var rcSync = _api.CuStreamSynchronize(slot.Stream);
            if (rcSync != 0)
            {
                errorReason = $"cuStreamSynchronize_worker_rc_{rcSync}";
                return false;
            }

            var rcEv = _api.CuEventRecord(frame.ReadyEvent, slot.Stream);
            if (rcEv != 0)
            {
                errorReason = $"cuEventRecord_rc_{rcEv}";
                return false;
            }

            decodedFrame = frame;
            frame = null;
            return true;
        }
        finally
        {
            if (mapped)
            {
                _api.CuvidUnmapVideoFrame64(slot.Decoder, mappedDevPtr);
            }

            if (frame != null)
            {
                ReturnFrame(frame);
            }
        }
    }

    /// <summary>
    /// Copies a worker-decoded VRAM NV12 frame into the shared D3D11 interop ByteAddressBuffer
    /// and dispatches <see cref="D3D11GpuMjpegDecoder.CopyRawNv12BufferToNextRingTexture"/>
    /// to produce a zero-copy DXGI_FORMAT_NV12 texture pointer on the shared D3D11 device.
    /// Must be called strictly from the GPU submit thread after <see cref="AttachCurrentThread"/>.
    /// </summary>
    public IntPtr CopyFrameToD3D11RingTexture(CudaNv12Frame frame, D3D11GpuMjpegDecoder d3dDecoder)
    {
        using var lease = CopyFrameToD3D11LeasedTexture(frame, d3dDecoder);
        return lease.TexturePointer;
    }

    /// <summary>
    /// Copies a worker-decoded VRAM NV12 frame into the shared D3D11 interop ByteAddressBuffer
    /// and dispatches <see cref="D3D11GpuMjpegDecoder.CopyRawNv12BufferToLeasedTexture"/>
    /// returning an exclusively leased DXGI_FORMAT_NV12 texture slot.
    /// Must be called strictly from the GPU submit thread after <see cref="AttachCurrentThread"/>.
    /// </summary>
    public GpuVideoFrameLease CopyFrameToD3D11LeasedTexture(CudaNv12Frame frame, D3D11GpuMjpegDecoder d3dDecoder)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(d3dDecoder);

        EnsureRawInteropBuffer(frame.ByteSize);

        var rcWait = _api.CuStreamWaitEvent(_submitStream, frame.ReadyEvent, 0);
        if (rcWait != 0)
        {
            throw new InvalidOperationException($"cuStreamWaitEvent failed (rc={rcWait}).");
        }

        var res = _cudaRawBufRes;
        var rcMap = _api.CuGraphicsMapResources(1, &res, _submitStream);
        if (rcMap != 0)
        {
            throw new InvalidOperationException($"cuGraphicsMapResources failed (rc={rcMap}).");
        }

        try
        {
            var rcPtr = _api.CuGraphicsResourceGetMappedPointer(out var dstDevPtr, out var mappedSize, res);
            if (rcPtr != 0 || dstDevPtr == 0 || mappedSize < (nuint)frame.ByteSize)
            {
                throw new InvalidOperationException($"cuGraphicsResourceGetMappedPointer failed (rc={rcPtr}, size={mappedSize}).");
            }

            var rcCopy = _api.CuMemcpyDtoDAsync(dstDevPtr, frame.DevicePtr, (nuint)frame.ByteSize, _submitStream);
            if (rcCopy != 0)
            {
                throw new InvalidOperationException($"cuMemcpyDtoDAsync failed (rc={rcCopy}).");
            }
        }
        finally
        {
            _api.CuGraphicsUnmapResources(1, &res, _submitStream);
        }

        var rcSync = _api.CuStreamSynchronize(_submitStream);
        if (rcSync != 0)
        {
            throw new InvalidOperationException($"cuStreamSynchronize failed (rc={rcSync}).");
        }

        return d3dDecoder.CopyRawNv12BufferToLeasedTexture(
            _rawNv12Srv!,
            frame.Width,
            frame.Height,
            frame.RowStride);
    }

    public void ReturnFrame(CudaNv12Frame frame)
    {
        if (frame == null)
        {
            return;
        }

        if (_disposed)
        {
            // During disposal the disposing thread frees everything inside _framePool.
            _framePool.Add(frame);
            Interlocked.Increment(ref _pooledFrameCount);
            return;
        }

        if (Interlocked.Increment(ref _pooledFrameCount) <= MaxPooledCudaFrames)
        {
            _framePool.Add(frame);
            return;
        }

        Interlocked.Decrement(ref _pooledFrameCount);
        var pushed = _api.CuCtxPushCurrent(_cuCtx) == 0;
        try
        {
            if (pushed)
            {
                FreeCudaFrame(frame);
            }
            else
            {
                _framePool.Add(frame);
                Interlocked.Increment(ref _pooledFrameCount);
            }
        }
        finally
        {
            if (pushed)
            {
                _api.CuCtxPopCurrent(out _);
            }
        }
    }

    private CudaNv12Frame? RentCudaFrame(int width, int height, out string? errorReason)
    {
        errorReason = null;
        var rowStride = (width + 3) & ~3;
        var byteSize = rowStride * (height + (height >> 1));

        while (_framePool.TryTake(out var cached))
        {
            Interlocked.Decrement(ref _pooledFrameCount);
            if (cached.ByteSize == byteSize)
            {
                cached.Width = width;
                cached.Height = height;
                cached.RowStride = rowStride;
                return cached;
            }

            FreeCudaFrame(cached);
        }

        var rcAlloc = _api.CuMemAlloc(out var devPtr, (nuint)byteSize);
        if (rcAlloc != 0 || devPtr == 0)
        {
            errorReason = $"cuMemAlloc_{byteSize}_rc_{rcAlloc}";
            return null;
        }

        var rcEv = _api.CuEventCreate(out var ev, CuEventDisableTiming);
        if (rcEv != 0 || ev == IntPtr.Zero)
        {
            _api.CuMemFree(devPtr);
            errorReason = $"cuEventCreate_rc_{rcEv}";
            return null;
        }

        return new CudaNv12Frame
        {
            DevicePtr = devPtr,
            ReadyEvent = ev,
            Width = width,
            Height = height,
            RowStride = rowStride,
            ByteSize = byteSize,
        };
    }

    private void FreeCudaFrame(CudaNv12Frame frame)
    {
        if (frame.ReadyEvent != IntPtr.Zero)
        {
            _api.CuEventDestroy(frame.ReadyEvent);
            frame.ReadyEvent = IntPtr.Zero;
        }

        if (frame.DevicePtr != 0)
        {
            _api.CuMemFree(frame.DevicePtr);
            frame.DevicePtr = 0;
        }
    }

    private bool EnsureWorkerDecoder(
        WorkerSlot slot,
        int width,
        int height,
        JpegSubsampling subsampling,
        out string? errorReason)
    {
        errorReason = null;
        if (slot.Decoder != IntPtr.Zero &&
            slot.DecoderWidth == width &&
            slot.DecoderHeight == height &&
            slot.DecoderSubsampling == subsampling)
        {
            return true;
        }

        if (slot.Decoder != IntPtr.Zero)
        {
            _api.CuvidDestroyDecoder(slot.Decoder);
            slot.Decoder = IntPtr.Zero;
        }

        var chroma = subsampling switch
        {
            JpegSubsampling.Yuv420 => CudaVideoChroma420,
            JpegSubsampling.Yuv422 => CudaVideoChroma422,
            JpegSubsampling.Yuv444 => CudaVideoChroma444,
            _ => CudaVideoChroma420,
        };

        CuvidDecodeCreateInfo ci = default;
        ci.Width = (uint)width;
        ci.Height = (uint)height;
        ci.NumDecodeSurfaces = 1;
        ci.CodecType = CudaVideoCodecJpeg;
        ci.ChromaFormat = chroma;
        ci.CreationFlags = CudaVideoCreateDefault;
        ci.BitDepthMinus8 = 0;
        ci.IntraDecodeOnly = 1;
        ci.MaxWidth = (uint)width;
        ci.MaxHeight = (uint)height;
        ci.DisplayArea = new RectShort { Left = 0, Top = 0, Right = (short)width, Bottom = (short)height };
        ci.OutputFormat = CudaVideoSurfaceFormatNv12;
        ci.DeinterlaceMode = CudaVideoDeinterlaceWeave;
        ci.TargetWidth = (uint)width;
        ci.TargetHeight = (uint)height;
        ci.NumOutputSurfaces = 1;
        ci.VidLock = slot.VidLock;
        ci.TargetRect = new RectShort { Left = 0, Top = 0, Right = (short)width, Bottom = (short)height };

        var rc = _api.CuvidCreateDecoder(out var dec, &ci);
        if (rc != 0 || dec == IntPtr.Zero)
        {
            errorReason = $"cuvidCreateDecoder_{width}x{height}_{subsampling}_rc_{rc}";
            return false;
        }

        slot.Decoder = dec;
        slot.DecoderWidth = width;
        slot.DecoderHeight = height;
        slot.DecoderSubsampling = subsampling;
        return true;
    }

    private void EnsureRawInteropBuffer(int requiredBytes)
    {
        if (_rawNv12Buffer != null && _rawNv12BufferBytes >= requiredBytes)
        {
            return;
        }

        DisposeRawInteropBuffer();

        var alignedBytes = (uint)((requiredBytes + 15) & ~15);
        var bufDesc = new BufferDescription
        {
            ByteWidth = alignedBytes,
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.BufferAllowRawViews,
            StructureByteStride = 0,
        };

        var buffer = _d3dDevice.CreateBuffer(bufDesc);
        ID3D11ShaderResourceView? srv = null;
        IntPtr cudaRes = IntPtr.Zero;
        try
        {
            var srvDesc = new ShaderResourceViewDescription
            {
                Format = Format.R32_Typeless,
                ViewDimension = ShaderResourceViewDimension.BufferExtended,
                BufferEx = new BufferExtendedShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = alignedBytes / 4u,
                    Flags = BufferExtendedShaderResourceViewFlags.Raw,
                },
            };
            srv = _d3dDevice.CreateShaderResourceView(buffer, srvDesc);

            var rcReg = _api.CuGraphicsD3D11RegisterResource(out cudaRes, buffer.NativePointer, 0);
            if (rcReg != 0 || cudaRes == IntPtr.Zero)
            {
                throw new InvalidOperationException($"cuGraphicsD3D11RegisterResource failed (rc={rcReg}).");
            }

            _api.CuGraphicsResourceSetMapFlags(cudaRes, CuGraphicsMapFlagsWriteDiscard);

            _rawNv12Buffer = buffer;
            _rawNv12Srv = srv;
            _cudaRawBufRes = cudaRes;
            _rawNv12BufferBytes = (int)alignedBytes;
        }
        catch
        {
            if (cudaRes != IntPtr.Zero) _api.CuGraphicsUnregisterResource(cudaRes);
            srv?.Dispose();
            buffer.Dispose();
            throw;
        }
    }

    private void DisposeRawInteropBuffer()
    {
        if (_cudaRawBufRes != IntPtr.Zero)
        {
            _api.CuGraphicsUnregisterResource(_cudaRawBufRes);
            _cudaRawBufRes = IntPtr.Zero;
        }

        _rawNv12Srv?.Dispose();
        _rawNv12Srv = null;
        _rawNv12Buffer?.Dispose();
        _rawNv12Buffer = null;
        _rawNv12BufferBytes = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        var pushed = _api.CuCtxPushCurrent(_cuCtx) == 0;
        try
        {
            DisposeRawInteropBuffer();

            while (_framePool.TryTake(out var frame))
            {
                FreeCudaFrame(frame);
            }

            for (var i = 0; i < _workers.Length; i++)
            {
                var slot = _workers[i];
                if (slot.Decoder != IntPtr.Zero)
                {
                    _api.CuvidDestroyDecoder(slot.Decoder);
                    slot.Decoder = IntPtr.Zero;
                }

                if (slot.Stream != IntPtr.Zero)
                {
                    _api.CuStreamDestroy(slot.Stream);
                    slot.Stream = IntPtr.Zero;
                }

                if (slot.VidLock != IntPtr.Zero)
                {
                    _api.CuvidCtxLockDestroy(slot.VidLock);
                    slot.VidLock = IntPtr.Zero;
                }
            }

            if (_submitStream != IntPtr.Zero)
            {
                _api.CuStreamDestroy(_submitStream);
            }
        }
        finally
        {
            if (pushed)
            {
                _api.CuCtxPopCurrent(out _);
            }

            _api.CuCtxDestroy(_cuCtx);
        }
    }

    private static CuvidDecodeCaps QueryCaps(NvdecApi api, int chromaFormat)
    {
        CuvidDecodeCaps caps = default;
        caps.CodecType = CudaVideoCodecJpeg;
        caps.ChromaFormat = chromaFormat;
        caps.BitDepthMinus8 = 0;
        if (api.CuvidGetDecoderCaps(&caps) != 0)
        {
            return default;
        }

        return caps;
    }

    private static bool IsCapsUsableForNv12(in CuvidDecodeCaps caps)
        => caps.IsSupported != 0 &&
           (caps.OutputFormatMask & (1 << CudaVideoSurfaceFormatNv12)) != 0 &&
           caps.MaxWidth >= 64 &&
           caps.MaxHeight >= 64;

    private static bool FitsLimits(int width, int height, int minW, int minH, int maxW, int maxH, uint maxMb)
    {
        if (width < minW || height < minH || width > maxW || height > maxH)
        {
            return false;
        }

        var mbW = (uint)((width + 15) >> 4);
        var mbH = (uint)((height + 15) >> 4);
        return maxMb == 0 || (ulong)mbW * mbH <= maxMb;
    }

    private static int ChooseWorkerCount(NvdecApi api)
    {
        ulong freeVram = 0;
        if (api.CuMemGetInfo(out var freeBytes, out _) == 0)
        {
            freeVram = freeBytes;
        }

        // Each 4K single-surface CUVID JPEG worker allocates ~110 MB VRAM and processes ~95 fps
        // on 1.45 MB Elgato 4K X frames (~360 fps on 300 KB frames). 3 workers sustain ~280 fps
        // (>2.3x headroom over 120 fps) while saving ~162 MB VRAM / ~300 MB commit vs 4 workers.
        var cores = Environment.ProcessorCount;
        if (cores >= 6 && freeVram >= (2560UL << 20))
        {
            return 3;
        }

        return 2;
    }

    private static string ReadDeviceName(NvdecApi api, int cudaDev)
    {
        var buf = stackalloc byte[128];
        buf[0] = 0;
        return api.CuDeviceGetName(buf, 128, cudaDev) == 0
            ? (Marshal.PtrToStringAnsi((IntPtr)buf) ?? "NVIDIA GPU")
            : "NVIDIA GPU";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CudaMemcpy2D
    {
        public nuint SrcXInBytes, SrcY;
        public int SrcMemoryType;
        public IntPtr SrcHost;
        public ulong SrcDevice;
        public IntPtr SrcArray;
        public nuint SrcPitch;
        public nuint DstXInBytes, DstY;
        public int DstMemoryType;
        public IntPtr DstHost;
        public ulong DstDevice;
        public IntPtr DstArray;
        public nuint DstPitch;
        public nuint WidthInBytes, Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CuvidDecodeCaps
    {
        public int CodecType;
        public int ChromaFormat;
        public uint BitDepthMinus8;
        public uint Reserved1_0, Reserved1_1, Reserved1_2;
        public byte IsSupported;
        public byte NumNvdecs;
        public ushort OutputFormatMask;
        public uint MaxWidth;
        public uint MaxHeight;
        public uint MaxMbCount;
        public ushort MinWidth;
        public ushort MinHeight;
        public byte IsHistogramSupported;
        public byte CounterBitDepth;
        public ushort MaxHistogramBins;
        public fixed uint Reserved3[10];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectShort
    {
        public short Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CuvidDecodeCreateInfo
    {
        public uint Width, Height, NumDecodeSurfaces;
        public int CodecType, ChromaFormat;
        public uint CreationFlags, BitDepthMinus8, IntraDecodeOnly, MaxWidth, MaxHeight, Reserved1;
        public RectShort DisplayArea;
        public int OutputFormat, DeinterlaceMode;
        public uint TargetWidth, TargetHeight, NumOutputSurfaces;
        public IntPtr VidLock;
        public RectShort TargetRect;
        public uint EnableHistogram;
        public fixed uint Reserved2[4];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CuvidPicParams
    {
        public int PicWidthInMbs, FrameHeightInMbs, CurrPicIdx, FieldPicFlag, BottomFieldFlag, SecondField;
        public uint BitstreamDataLen;
        public byte* BitstreamData;
        public uint NumSlices;
        public uint* SliceDataOffsets;
        public int RefPicFlag, IntraPicFlag;
        public fixed uint Reserved[30];
        public fixed uint CodecSpecific[1024];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CuvidProcParams
    {
        public int ProgressiveFrame, SecondField, TopFieldFirst, UnpairedField;
        public uint ReservedFlags, ReservedZero;
        public ulong RawInputDptr;
        public uint RawInputPitch, RawInputFormat;
        public ulong RawOutputDptr;
        public uint RawOutputPitch, Reserved1;
        public IntPtr OutputStream;
        public fixed uint Reserved[46];
        public ulong HistogramDptr;
        public IntPtr Reserved2;
    }

    private sealed class NvdecApi
    {
        private static readonly object LoadLock = new();
        private static bool _loadAttempted;
        private static NvdecApi? _instance;
        private static string _loadFailureReason = "uninitialized";

        public readonly delegate* unmanaged[Stdcall]<uint, int> CuInit;
        public readonly delegate* unmanaged[Stdcall]<out uint, int*, uint, IntPtr, uint, int> CuD3D11GetDevices;
        public readonly delegate* unmanaged[Stdcall]<byte*, int, int, int> CuDeviceGetName;
        public readonly delegate* unmanaged[Stdcall]<out IntPtr, uint, int, int> CuCtxCreate;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, int> CuCtxDestroy;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, int> CuCtxPushCurrent;
        public readonly delegate* unmanaged[Stdcall]<out IntPtr, int> CuCtxPopCurrent;
        public readonly delegate* unmanaged[Stdcall]<out nuint, out nuint, int> CuMemGetInfo;
        public readonly delegate* unmanaged[Stdcall]<out ulong, nuint, int> CuMemAlloc;
        public readonly delegate* unmanaged[Stdcall]<ulong, int> CuMemFree;
        public readonly delegate* unmanaged[Stdcall]<out IntPtr, uint, int> CuStreamCreate;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, int> CuStreamDestroy;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, int> CuStreamSynchronize;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int> CuStreamWaitEvent;
        public readonly delegate* unmanaged[Stdcall]<out IntPtr, uint, int> CuEventCreate;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, int> CuEventDestroy;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int> CuEventRecord;
        public readonly delegate* unmanaged[Stdcall]<CudaMemcpy2D*, IntPtr, int> CuMemcpy2DAsync;
        public readonly delegate* unmanaged[Stdcall]<ulong, ulong, nuint, IntPtr, int> CuMemcpyDtoDAsync;
        public readonly delegate* unmanaged[Stdcall]<out IntPtr, IntPtr, uint, int> CuGraphicsD3D11RegisterResource;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, int> CuGraphicsUnregisterResource;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, uint, int> CuGraphicsResourceSetMapFlags;
        public readonly delegate* unmanaged[Stdcall]<uint, IntPtr*, IntPtr, int> CuGraphicsMapResources;
        public readonly delegate* unmanaged[Stdcall]<uint, IntPtr*, IntPtr, int> CuGraphicsUnmapResources;
        public readonly delegate* unmanaged[Stdcall]<out ulong, out nuint, IntPtr, int> CuGraphicsResourceGetMappedPointer;

        public readonly delegate* unmanaged[Stdcall]<CuvidDecodeCaps*, int> CuvidGetDecoderCaps;
        public readonly delegate* unmanaged[Stdcall]<out IntPtr, IntPtr, int> CuvidCtxLockCreate;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, int> CuvidCtxLockDestroy;
        public readonly delegate* unmanaged[Stdcall]<out IntPtr, CuvidDecodeCreateInfo*, int> CuvidCreateDecoder;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, int> CuvidDestroyDecoder;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, CuvidPicParams*, int> CuvidDecodePicture;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, int, out ulong, out uint, CuvidProcParams*, int> CuvidMapVideoFrame64;
        public readonly delegate* unmanaged[Stdcall]<IntPtr, ulong, int> CuvidUnmapVideoFrame64;

        private NvdecApi(IntPtr cudaLib, IntPtr cuvidLib)
        {
            CuInit = (delegate* unmanaged[Stdcall]<uint, int>)RequireExport(cudaLib, "cuInit");
            CuD3D11GetDevices = (delegate* unmanaged[Stdcall]<out uint, int*, uint, IntPtr, uint, int>)RequireExport(cudaLib, "cuD3D11GetDevices");
            CuDeviceGetName = (delegate* unmanaged[Stdcall]<byte*, int, int, int>)RequireExport(cudaLib, "cuDeviceGetName");
            CuCtxCreate = (delegate* unmanaged[Stdcall]<out IntPtr, uint, int, int>)RequireExport(cudaLib, "cuCtxCreate_v2");
            CuCtxDestroy = (delegate* unmanaged[Stdcall]<IntPtr, int>)RequireExport(cudaLib, "cuCtxDestroy_v2");
            CuCtxPushCurrent = (delegate* unmanaged[Stdcall]<IntPtr, int>)RequireExport(cudaLib, "cuCtxPushCurrent_v2");
            CuCtxPopCurrent = (delegate* unmanaged[Stdcall]<out IntPtr, int>)RequireExport(cudaLib, "cuCtxPopCurrent_v2");
            CuMemGetInfo = (delegate* unmanaged[Stdcall]<out nuint, out nuint, int>)RequireExport(cudaLib, "cuMemGetInfo_v2");
            CuMemAlloc = (delegate* unmanaged[Stdcall]<out ulong, nuint, int>)RequireExport(cudaLib, "cuMemAlloc_v2");
            CuMemFree = (delegate* unmanaged[Stdcall]<ulong, int>)RequireExport(cudaLib, "cuMemFree_v2");
            CuStreamCreate = (delegate* unmanaged[Stdcall]<out IntPtr, uint, int>)RequireExport(cudaLib, "cuStreamCreate");
            CuStreamDestroy = (delegate* unmanaged[Stdcall]<IntPtr, int>)RequireExport(cudaLib, "cuStreamDestroy_v2");
            CuStreamSynchronize = (delegate* unmanaged[Stdcall]<IntPtr, int>)RequireExport(cudaLib, "cuStreamSynchronize");
            CuStreamWaitEvent = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)RequireExport(cudaLib, "cuStreamWaitEvent");
            CuEventCreate = (delegate* unmanaged[Stdcall]<out IntPtr, uint, int>)RequireExport(cudaLib, "cuEventCreate");
            CuEventDestroy = (delegate* unmanaged[Stdcall]<IntPtr, int>)RequireExport(cudaLib, "cuEventDestroy_v2");
            CuEventRecord = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)RequireExport(cudaLib, "cuEventRecord");
            CuMemcpy2DAsync = (delegate* unmanaged[Stdcall]<CudaMemcpy2D*, IntPtr, int>)RequireExport(cudaLib, "cuMemcpy2DAsync_v2");
            CuMemcpyDtoDAsync = (delegate* unmanaged[Stdcall]<ulong, ulong, nuint, IntPtr, int>)RequireExport(cudaLib, "cuMemcpyDtoDAsync_v2");
            CuGraphicsD3D11RegisterResource = (delegate* unmanaged[Stdcall]<out IntPtr, IntPtr, uint, int>)RequireExport(cudaLib, "cuGraphicsD3D11RegisterResource");
            CuGraphicsUnregisterResource = (delegate* unmanaged[Stdcall]<IntPtr, int>)RequireExport(cudaLib, "cuGraphicsUnregisterResource");
            CuGraphicsResourceSetMapFlags = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)RequireExport(cudaLib, "cuGraphicsResourceSetMapFlags_v2");
            CuGraphicsMapResources = (delegate* unmanaged[Stdcall]<uint, IntPtr*, IntPtr, int>)RequireExport(cudaLib, "cuGraphicsMapResources");
            CuGraphicsUnmapResources = (delegate* unmanaged[Stdcall]<uint, IntPtr*, IntPtr, int>)RequireExport(cudaLib, "cuGraphicsUnmapResources");
            CuGraphicsResourceGetMappedPointer = (delegate* unmanaged[Stdcall]<out ulong, out nuint, IntPtr, int>)RequireExport(cudaLib, "cuGraphicsResourceGetMappedPointer_v2");

            CuvidGetDecoderCaps = (delegate* unmanaged[Stdcall]<CuvidDecodeCaps*, int>)RequireExport(cuvidLib, "cuvidGetDecoderCaps");
            CuvidCtxLockCreate = (delegate* unmanaged[Stdcall]<out IntPtr, IntPtr, int>)RequireExport(cuvidLib, "cuvidCtxLockCreate");
            CuvidCtxLockDestroy = (delegate* unmanaged[Stdcall]<IntPtr, int>)RequireExport(cuvidLib, "cuvidCtxLockDestroy");
            CuvidCreateDecoder = (delegate* unmanaged[Stdcall]<out IntPtr, CuvidDecodeCreateInfo*, int>)RequireExport(cuvidLib, "cuvidCreateDecoder");
            CuvidDestroyDecoder = (delegate* unmanaged[Stdcall]<IntPtr, int>)RequireExport(cuvidLib, "cuvidDestroyDecoder");
            CuvidDecodePicture = (delegate* unmanaged[Stdcall]<IntPtr, CuvidPicParams*, int>)RequireExport(cuvidLib, "cuvidDecodePicture");
            CuvidMapVideoFrame64 = (delegate* unmanaged[Stdcall]<IntPtr, int, out ulong, out uint, CuvidProcParams*, int>)RequireExport(cuvidLib, "cuvidMapVideoFrame64");
            CuvidUnmapVideoFrame64 = (delegate* unmanaged[Stdcall]<IntPtr, ulong, int>)RequireExport(cuvidLib, "cuvidUnmapVideoFrame64");
        }

        public static bool TryGet(out NvdecApi api, out string reason)
        {
            lock (LoadLock)
            {
                if (!_loadAttempted)
                {
                    _loadAttempted = true;
                    try
                    {
                        if (!NativeLibrary.TryLoad("nvcuda.dll", out var cudaLib))
                        {
                            _loadFailureReason = "nvcuda_not_found";
                        }
                        else if (!NativeLibrary.TryLoad("nvcuvid.dll", out var cuvidLib))
                        {
                            NativeLibrary.Free(cudaLib);
                            _loadFailureReason = "nvcuvid_not_found";
                        }
                        else
                        {
                            _instance = new NvdecApi(cudaLib, cuvidLib);
                            _loadFailureReason = "ok";
                        }
                    }
                    catch (Exception ex)
                    {
                        _loadFailureReason = $"nvdec_export_error_{ex.Message}";
                    }
                }

                api = _instance!;
                reason = _loadFailureReason;
                return _instance != null;
            }
        }

        private static IntPtr RequireExport(IntPtr lib, string name)
        {
            if (!NativeLibrary.TryGetExport(lib, name, out var ptr) || ptr == IntPtr.Zero)
            {
                throw new EntryPointNotFoundException(name);
            }

            return ptr;
        }
    }
}
