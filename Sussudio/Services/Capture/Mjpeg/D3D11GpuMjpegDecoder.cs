using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Sussudio.Services.Contracts;
using Sussudio.Services.Gpu;
using Sussudio.Services.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Sussudio.Services.Capture.Mjpeg;

/// <summary>
/// Native Direct3D 11 Compute Shader (cs_5_0) MJPEG decoder operating directly on
/// <see cref="SharedD3DDeviceManager.Device"/> and emitting GPU-resident DXGI_FORMAT_NV12
/// textures consumable without CPU readback by Preview, Recording (NVENC), and Flashback.
/// Supports two adaptive paths:
/// 1) 100% GPU fused Huffman + AAN IDCT -&gt; NV12 when restart markers (DRI &gt; 0) are present.
/// 2) Lightweight compact-sparse-token GPU AAN IDCT -&gt; NV12 when DRI == 0.
/// </summary>
internal sealed class D3D11GpuMjpegDecoder : IDisposable
{
    public const int DefaultTextureRingSize = 12;
    public const int MinTextureRingSize = 6;
    public const int MaxTextureRingSize = 24;
    public const int MinGpuRestartIntervals = 32;

    private const uint D3DCompileOptimizationLevel1 = 1u << 14;
    private const uint D3DCompileOptimizationLevel3 = 1u << 15;
    private const int InitialSparseTokenCapacity = 2 * 1024 * 1024; // 4 MB upload buffer, grows up to 16M tokens if needed.
    private const int InitialScanBufferBytes = 2 * 1024 * 1024;
    private const int InitialRestartIntervalCapacity = 2048;

    // Cache compiled DXBC bytecode across sessions/reinits so toggling CPU/GPU or changing
    // resolution never pays FXC compilation latency more than once per entry point.
    private static readonly ConcurrentDictionary<string, byte[]> ShaderBytecodeCache = new(StringComparer.Ordinal);

    [ComImport]
    [Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3DBlob
    {
        [PreserveSig]
        IntPtr GetBufferPointer();

        [PreserveSig]
        IntPtr GetBufferSize();
    }

    [DllImport("d3dcompiler_47.dll", EntryPoint = "D3DCompile", CallingConvention = CallingConvention.StdCall)]
    private static extern int D3DCompileNative(
        byte[] srcData,
        IntPtr srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? sourceName,
        IntPtr defines,
        IntPtr include,
        [MarshalAs(UnmanagedType.LPStr)] string entryPoint,
        [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1,
        uint flags2,
        out IntPtr code,
        out IntPtr errorMsgs);

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11Multithread? _multithread;
    private readonly int _ringSize;
    private readonly bool _requiresCopyToVideoSurface;

    // Lazily created per subsampling/mode so only actually-used shaders are compiled.
    private ID3D11ComputeShader? _sparseIdct420Cs;
    private ID3D11ComputeShader? _sparseIdct422Cs;
    private ID3D11ComputeShader? _sparseIdct444Cs;
    private ID3D11ComputeShader? _restartDecode420Cs;
    private ID3D11ComputeShader? _restartDecode422Cs;
    private ID3D11ComputeShader? _restartDecode444Cs;
    private ID3D11ComputeShader? _copyRawNv12Cs;
    private ID3D11Buffer? _copyRawConstantBuffer;

    private readonly ID3D11Buffer _sparseConstantBuffer;
    private readonly ID3D11Buffer _restartConstantBuffer;
    private readonly ID3D11Buffer _huffTableBuffer;
    private readonly ID3D11ShaderResourceView _huffTableSrv;
    private readonly uint[] _huffUploadScratch = new uint[8 * JpegHuffmanTable.GpuTableStrideUints];
    private ulong _uploadedHuffmanHash;
    private bool _hasUploadedHuffman;

    // Dynamic upload buffers for sparse-token IDCT path.
    private ID3D11Buffer? _blockMetaBuffer;
    private ID3D11ShaderResourceView? _blockMetaSrv;
    private ID3D11Buffer? _blockDcBuffer;
    private ID3D11ShaderResourceView? _blockDcSrv;
    private int _blockCapacity;

    private ID3D11Buffer? _sparseTokenBuffer;
    private ID3D11ShaderResourceView? _sparseTokenSrv;
    private int _sparseTokenCapacity;

    // Dynamic upload buffers for 100% GPU restart-interval path.
    private ID3D11Buffer? _scanDataBuffer;
    private ID3D11ShaderResourceView? _scanDataSrv;
    private int _scanDataCapacityBytes;

    private ID3D11Buffer? _intervalBuffer;
    private ID3D11ShaderResourceView? _intervalSrv;
    private int _intervalCapacity;

    // Output NV12 texture ring (+ optional UAV scratch surface if driver disallows VideoProcessorInputView on UAV textures).
    // Each slot tracks an active consumer lease flag so round-robin reuse never overwrites
    // a texture that is still queued in Preview, Recording, or Flashback.
    private sealed class OutputSlot
    {
        private readonly object _lock = new();
        private bool _inUse;
        private bool _retired;
        private bool _disposed;

        public OutputSlot(
            ID3D11Texture2D texture,
            ID3D11UnorderedAccessView? uavY,
            ID3D11UnorderedAccessView? uavUv,
            int width,
            int height,
            bool initiallyInUse = false,
            bool initiallyRetired = false)
        {
            Texture = texture;
            UavY = uavY;
            UavUv = uavUv;
            Width = width;
            Height = height;
            _inUse = initiallyInUse;
            _retired = initiallyRetired;
        }

        public ID3D11Texture2D Texture { get; }
        public ID3D11UnorderedAccessView? UavY { get; }
        public ID3D11UnorderedAccessView? UavUv { get; }
        public int Width { get; }
        public int Height { get; }

        public bool TryAcquireForWrite()
        {
            lock (_lock)
            {
                if (_inUse || _retired || _disposed)
                {
                    return false;
                }

                _inUse = true;
                return true;
            }
        }

        public void ReleaseFromConsumers()
        {
            bool disposeNow;
            lock (_lock)
            {
                _inUse = false;
                disposeNow = _retired && !_disposed;
                if (disposeNow)
                {
                    _disposed = true;
                }
            }

            if (disposeNow)
            {
                DisposeNativeResources();
            }
        }

        public void Retire()
        {
            bool disposeNow;
            lock (_lock)
            {
                _retired = true;
                disposeNow = !_inUse && !_disposed;
                if (disposeNow)
                {
                    _disposed = true;
                }
            }

            if (disposeNow)
            {
                DisposeNativeResources();
            }
        }

        private void DisposeNativeResources()
        {
            UavUv?.Dispose();
            UavY?.Dispose();
            Texture.Dispose();
        }
    }

    private OutputSlot[] _ringSlots = Array.Empty<OutputSlot>();
    private ID3D11Texture2D? _scratchUavTexture;
    private ID3D11UnorderedAccessView? _scratchUavY;
    private ID3D11UnorderedAccessView? _scratchUavUv;
    private ID3D11Texture2D? _readbackStagingTexture;
    private int _readbackStagingWidth;
    private int _readbackStagingHeight;
    private int _ringWidth;
    private int _ringHeight;
    private int _ringCursor;
    private long _overflowSlotAllocations;

    private bool _disposed;

    // Reusable zero-allocation clear arrays for unbinding UAVs/SRVs right after Dispatch.
    private static readonly ID3D11UnorderedAccessView[] NullUavs = [null!, null!];
    private static readonly ID3D11ShaderResourceView[] NullSrvs1 = [null!];
    private static readonly ID3D11ShaderResourceView[] NullSrvs3 = [null!, null!, null!];

    public int RingSize => _ringSize;
    public bool RequiresCopyToVideoSurface => _requiresCopyToVideoSurface;
    public long OverflowSlotAllocations => Interlocked.Read(ref _overflowSlotAllocations);
    internal ID3D11Device Device => _device;

    public D3D11GpuMjpegDecoder(
        SharedD3DDeviceManager d3dManager,
        int initialWidth,
        int initialHeight,
        int ringSize = DefaultTextureRingSize,
        bool allowSoftwareAdapter = false)
        : this(AcquireDeviceFromManager(d3dManager), initialWidth, initialHeight, ringSize, allowSoftwareAdapter)
    {
    }

    internal D3D11GpuMjpegDecoder(
        ID3D11Device ownedDeviceReference,
        int initialWidth,
        int initialHeight,
        int ringSize = DefaultTextureRingSize,
        bool allowSoftwareAdapter = false)
    {
        ArgumentNullException.ThrowIfNull(ownedDeviceReference);
        _device = ownedDeviceReference;
        _ringSize = Math.Clamp(ringSize, MinTextureRingSize, MaxTextureRingSize);

        try
        {
            if (!TryProbeSupport(_device, out var reason, out _requiresCopyToVideoSurface, allowSoftwareAdapter))
            {
                throw new NotSupportedException($"D3D11 GPU MJPEG decode is not supported on this device ({reason}).");
            }

            _context = _device.ImmediateContext;
            _multithread = _device.QueryInterfaceOrNull<ID3D11Multithread>();

            // Pre-create the common 4:2:0 sparse IDCT shader up front (fast ~40 ms, cached across sessions)
            // so compiler/device capability issues surface during InitializeAsync for clean CPU fallback.
            _sparseIdct420Cs = GetOrCreateShader(
                GpuMjpegShaders.SparseIdctSource,
                "SparseIdct420Main",
                "gpu_mjpeg_420.hlsl",
                D3DCompileOptimizationLevel3);

            _sparseConstantBuffer = CreateConstantBuffer(_device, 16 + 3 * 256);
            _restartConstantBuffer = CreateConstantBuffer(_device, 32 + 3 * 256);
            (_huffTableBuffer, _huffTableSrv) = CreateDynamicStructuredBuffer(
                _device,
                (uint)(8 * JpegHuffmanTable.GpuTableStrideUints),
                strideBytes: 4);

            if (initialWidth >= 2 && initialHeight >= 2 && (initialWidth & 1) == 0 && (initialHeight & 1) == 0)
            {
                EnsureOutputRing(initialWidth, initialHeight);
            }

            Logger.Log(
                $"GPU_MJPEG_DECODER_INIT width={initialWidth} height={initialHeight} " +
                $"ring={_ringSize} copy_to_vp_surface={_requiresCopyToVideoSurface.ToString().ToLowerInvariant()}");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static ID3D11Device AcquireDeviceFromManager(SharedD3DDeviceManager d3dManager)
    {
        ArgumentNullException.ThrowIfNull(d3dManager);
        if (!d3dManager.TryCreateDeviceReference(out var device, out var reason))
        {
            throw new InvalidOperationException($"Shared D3D11 device unavailable for GPU MJPEG decode ({reason}).");
        }

        return device;
    }

    public static bool TryProbeSupport(
        ID3D11Device device,
        out string reason,
        out bool requiresCopyToVideoSurface,
        bool allowSoftwareAdapter = false)
    {
        requiresCopyToVideoSurface = false;
        if (device == null)
        {
            reason = "null_device";
            return false;
        }

        if (device.FeatureLevel < FeatureLevel.Level_11_0)
        {
            reason = $"feature_level_{device.FeatureLevel}";
            return false;
        }

        if (!allowSoftwareAdapter)
        {
            try
            {
                using var dxgiDevice = device.QueryInterfaceOrNull<IDXGIDevice>();
                using var adapter = dxgiDevice?.GetAdapter();
                using var adapter1 = adapter?.QueryInterfaceOrNull<IDXGIAdapter1>();
                if (adapter1 != null && (adapter1.Description1.Flags & AdapterFlags.Software) != 0)
                {
                    reason = "software_adapter";
                    return false;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"GPU_MJPEG_PROBE_ADAPTER_WARN type={ex.GetType().Name} msg='{ex.Message}'");
            }
        }

        ID3D11Texture2D? directTex = null;
        ID3D11Texture2D? uavOnlyTex = null;
        ID3D11UnorderedAccessView? uavY = null;
        ID3D11UnorderedAccessView? uavUv = null;
        try
        {
            // Preferred path: single NV12 texture usable as CS UAV + SRV + VideoProcessorInputView (zero copy).
            var directDesc = new Texture2DDescription
            {
                Width = 16,
                Height = 16,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.NV12,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess | BindFlags.RenderTarget,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None,
            };

            try
            {
                directTex = device.CreateTexture2D(directDesc);
                uavY = CreateNv12YPlaneUav(device, directTex);
                uavUv = CreateNv12UvPlaneUav(device, directTex);

                if (!SupportsVideoProcessorInputView(device, directTex))
                {
                    requiresCopyToVideoSurface = true;
                }

                reason = requiresCopyToVideoSurface ? "ok_copy_surface" : "ok_direct";
                return true;
            }
            catch
            {
                uavUv?.Dispose(); uavUv = null;
                uavY?.Dispose(); uavY = null;
                directTex?.Dispose(); directTex = null;
            }

            // Secondary path: UAV-only NV12 scratch texture copied to SRV/RTV ring on GPU.
            var uavOnlyDesc = directDesc;
            uavOnlyDesc.BindFlags = BindFlags.UnorderedAccess;
            uavOnlyTex = device.CreateTexture2D(uavOnlyDesc);
            uavY = CreateNv12YPlaneUav(device, uavOnlyTex);
            uavUv = CreateNv12UvPlaneUav(device, uavOnlyTex);
            requiresCopyToVideoSurface = true;
            reason = "ok_uav_scratch_copy";
            return true;
        }
        catch (Exception ex)
        {
            reason = $"nv12_uav_unsupported_{ex.GetType().Name}_0x{ex.HResult:X8}";
            return false;
        }
        finally
        {
            uavUv?.Dispose();
            uavY?.Dispose();
            directTex?.Dispose();
            uavOnlyTex?.Dispose();
        }
    }

    private static bool SupportsVideoProcessorInputView(ID3D11Device device, ID3D11Texture2D texture)
    {
        using var videoDevice = device.QueryInterfaceOrNull<ID3D11VideoDevice>();
        if (videoDevice == null)
        {
            return true;
        }

        try
        {
            var contentDesc = new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputWidth = 16,
                InputHeight = 16,
                OutputWidth = 16,
                OutputHeight = 16,
                Usage = VideoUsage.PlaybackNormal,
            };
            using var enumerator = videoDevice.CreateVideoProcessorEnumerator(contentDesc);
            var viewDesc = new VideoProcessorInputViewDescription
            {
                FourCC = 0,
                ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 },
            };
            using var inputView = videoDevice.CreateVideoProcessorInputView(texture, enumerator, viewDesc);
            return inputView != null;
        }
        catch
        {
            return false;
        }
    }

    private ID3D11ComputeShader GetSparseShader(JpegSubsampling subsampling)
    {
        return subsampling switch
        {
            JpegSubsampling.Yuv420 => _sparseIdct420Cs ??= GetOrCreateShader(
                GpuMjpegShaders.SparseIdctSource, "SparseIdct420Main", "gpu_mjpeg_420.hlsl", D3DCompileOptimizationLevel3),
            JpegSubsampling.Yuv422 => _sparseIdct422Cs ??= GetOrCreateShader(
                GpuMjpegShaders.SparseIdctSource, "SparseIdct422Main", "gpu_mjpeg_422.hlsl", D3DCompileOptimizationLevel3),
            JpegSubsampling.Yuv444 => _sparseIdct444Cs ??= GetOrCreateShader(
                GpuMjpegShaders.SparseIdctSource, "SparseIdct444Main", "gpu_mjpeg_444.hlsl", D3DCompileOptimizationLevel3),
            _ => throw new NotSupportedException($"Unsupported JPEG subsampling: {subsampling}")
        };
    }

    private ID3D11ComputeShader GetRestartShader(JpegSubsampling subsampling)
    {
        return subsampling switch
        {
            JpegSubsampling.Yuv420 => _restartDecode420Cs ??= GetOrCreateShader(
                GpuMjpegShaders.RestartDecodeSource, "RestartDecode420Main", "gpu_mjpeg_rst420.hlsl", D3DCompileOptimizationLevel1),
            JpegSubsampling.Yuv422 => _restartDecode422Cs ??= GetOrCreateShader(
                GpuMjpegShaders.RestartDecodeSource, "RestartDecode422Main", "gpu_mjpeg_rst422.hlsl", D3DCompileOptimizationLevel1),
            JpegSubsampling.Yuv444 => _restartDecode444Cs ??= GetOrCreateShader(
                GpuMjpegShaders.RestartDecodeSource, "RestartDecode444Main", "gpu_mjpeg_rst444.hlsl", D3DCompileOptimizationLevel1),
            _ => throw new NotSupportedException($"Unsupported JPEG subsampling: {subsampling}")
        };
    }

    /// <summary>
    /// Runs the GPU AAN 8x8 IDCT compute shader from pre-unpacked compact sparse tokens
    /// directly into the next free NV12 texture slot and returns its native ID3D11Texture2D pointer.
    /// </summary>
    public IntPtr DecodeFromSparseTokens(
        JpegParsedFrameHeader header,
        uint[] blockMeta,
        short[] blockDc,
        ushort[] sparseTokens,
        int sparseTokenCount)
    {
        using var lease = DecodeFromSparseTokensLeased(header, blockMeta, blockDc, sparseTokens, sparseTokenCount);
        return lease.TexturePointer;
    }

    /// <summary>
    /// Runs the GPU AAN 8x8 IDCT compute shader from pre-unpacked compact sparse tokens
    /// directly into an exclusively leased NV12 texture slot. The slot will not be overwritten
    /// until the returned lease (and all child leases derived from it) are disposed.
    /// </summary>
    public unsafe GpuVideoFrameLease DecodeFromSparseTokensLeased(
        JpegParsedFrameHeader header,
        uint[] blockMeta,
        short[] blockDc,
        ushort[] sparseTokens,
        int sparseTokenCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var width = header.Width;
        var height = header.Height;
        var totalBlocks = header.TotalBlocks;
        var slot = AcquireWritableSlot(width, height);
        try
        {
            EnsureSparseBuffers(totalBlocks, Math.Max(2, sparseTokenCount));

            var targetTexture = slot.Texture;
            var uavY = _requiresCopyToVideoSurface ? _scratchUavY! : slot.UavY!;
            var uavUv = _requiresCopyToVideoSurface ? _scratchUavUv! : slot.UavUv!;

            var shader = GetSparseShader(header.Subsampling);
            var mcusPerGroup = header.Subsampling == JpegSubsampling.Yuv444 ? 32 : 16;
            var dispatchGroups = (uint)((header.TotalMcus + mcusPerGroup - 1) / mcusPerGroup);

            _multithread?.Enter();
            try
            {
                var mappedCb = _context.Map(_sparseConstantBuffer, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    var cbU32 = (uint*)mappedCb.DataPointer;
                    var cbF32 = (float*)mappedCb.DataPointer;
                    cbU32[0] = (uint)width;
                    cbU32[1] = (uint)height;
                    cbU32[2] = (uint)header.McusX;
                    cbU32[3] = (uint)header.McusY;
                    WriteAanQuantTables(header, cbF32 + 4);
                }
                finally
                {
                    _context.Unmap(_sparseConstantBuffer, 0);
                }

                var mappedMeta = _context.Map(_blockMetaBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    fixed (uint* src = blockMeta)
                    {
                        Buffer.MemoryCopy(src, (void*)mappedMeta.DataPointer, (long)_blockCapacity * 4, (long)totalBlocks * 4);
                    }
                }
                finally
                {
                    _context.Unmap(_blockMetaBuffer!, 0);
                }

                var dcCopyBytes = (long)((totalBlocks + 1) & ~1) * 2;
                var mappedDc = _context.Map(_blockDcBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    fixed (short* src = blockDc)
                    {
                        Buffer.MemoryCopy(src, (void*)mappedDc.DataPointer, (long)((_blockCapacity + 1) & ~1) * 2, dcCopyBytes);
                    }
                }
                finally
                {
                    _context.Unmap(_blockDcBuffer!, 0);
                }

                if (sparseTokenCount > 0)
                {
                    var tokenCopyBytes = (long)((sparseTokenCount + 1) & ~1) * 2;
                    var mappedSp = _context.Map(_sparseTokenBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                    try
                    {
                        fixed (ushort* src = sparseTokens)
                        {
                            Buffer.MemoryCopy(src, (void*)mappedSp.DataPointer, (long)_sparseTokenCapacity * 2, tokenCopyBytes);
                        }
                    }
                    finally
                    {
                        _context.Unmap(_sparseTokenBuffer!, 0);
                    }
                }

                _context.CSSetShader(shader);
                _context.CSSetConstantBuffer(0, _sparseConstantBuffer);
                _context.CSSetShaderResources(0, [_blockMetaSrv!, _blockDcSrv!, _sparseTokenSrv!]);
                _context.CSSetUnorderedAccessViews(0, [uavY, uavUv]);
                _context.Dispatch(dispatchGroups, 1, 1);

                _context.CSSetUnorderedAccessViews(0, NullUavs);
                _context.CSSetShaderResources(0, NullSrvs3);

                if (_requiresCopyToVideoSurface)
                {
                    _context.CopyResource(targetTexture, _scratchUavTexture!);
                }
            }
            finally
            {
                _multithread?.Leave();
            }

            return CreateSlotLease(slot);
        }
        catch
        {
            slot.ReleaseFromConsumers();
            throw;
        }
    }

    /// <summary>
    /// 100% pure GPU path for MJPEG frames with restart markers (DRI &gt; 0):
    /// uploads only the compressed JPEG scan bytes + tiny interval table, then runs
    /// fused parallel GPU Huffman + AAN IDCT directly into the NV12 texture ring.
    /// </summary>
    public IntPtr DecodeFromRestartIntervals(
        ReadOnlySpan<byte> jpegData,
        JpegParsedFrameHeader header)
    {
        using var lease = DecodeFromRestartIntervalsLeased(jpegData, header);
        return lease.TexturePointer;
    }

    /// <summary>
    /// 100% pure GPU path for MJPEG frames with restart markers (DRI &gt; 0) returning an
    /// exclusively leased NV12 texture slot protected from reuse until all consumers release it.
    /// </summary>
    public unsafe GpuVideoFrameLease DecodeFromRestartIntervalsLeased(
        ReadOnlySpan<byte> jpegData,
        JpegParsedFrameHeader header)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var width = header.Width;
        var height = header.Height;
        var intervalCount = header.RestartIntervals.Count;
        var scanLen = jpegData.Length - header.ScanOffset;
        if (intervalCount <= 0 || scanLen <= 0)
        {
            throw new ArgumentException("Frame has no valid restart intervals for GPU entropy decode.");
        }

        var slot = AcquireWritableSlot(width, height);
        try
        {
            EnsureRestartBuffers(scanLen, intervalCount);

            var targetTexture = slot.Texture;
            var uavY = _requiresCopyToVideoSurface ? _scratchUavY! : slot.UavY!;
            var uavUv = _requiresCopyToVideoSurface ? _scratchUavUv! : slot.UavUv!;

            var shader = GetRestartShader(header.Subsampling);
            var packedTables =
                ((uint)(header.CompDcTbl[0] & 3)) |
                ((uint)(header.CompAcTbl[0] & 3) << 4) |
                ((uint)(header.CompDcTbl[1] & 3) << 8) |
                ((uint)(header.CompAcTbl[1] & 3) << 12) |
                ((uint)(header.CompDcTbl[2] & 3) << 16) |
                ((uint)(header.CompAcTbl[2] & 3) << 20);

            var dispatchGroups = (uint)((intervalCount + 63) / 64);

            _multithread?.Enter();
            try
            {
                if (!_hasUploadedHuffman || _uploadedHuffmanHash != header.HuffmanSetHash)
                {
                    for (var t = 0; t < 8; t++)
                    {
                        Array.Copy(
                            header.ActiveTables[t].GpuPacked,
                            0,
                            _huffUploadScratch,
                            t * JpegHuffmanTable.GpuTableStrideUints,
                            JpegHuffmanTable.GpuTableStrideUints);
                    }

                    var mappedHuff = _context.Map(_huffTableBuffer, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                    try
                    {
                        fixed (uint* src = _huffUploadScratch)
                        {
                            Buffer.MemoryCopy(
                                src,
                                (void*)mappedHuff.DataPointer,
                                (long)_huffUploadScratch.Length * 4,
                                (long)_huffUploadScratch.Length * 4);
                        }
                    }
                    finally
                    {
                        _context.Unmap(_huffTableBuffer, 0);
                    }

                    _uploadedHuffmanHash = header.HuffmanSetHash;
                    _hasUploadedHuffman = true;
                }

                var mappedCb = _context.Map(_restartConstantBuffer, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    var cbU32 = (uint*)mappedCb.DataPointer;
                    var cbF32 = (float*)mappedCb.DataPointer;
                    cbU32[0] = (uint)width;
                    cbU32[1] = (uint)height;
                    cbU32[2] = (uint)header.McusX;
                    cbU32[3] = (uint)header.McusY;
                    cbU32[4] = (uint)header.RestartInterval;
                    cbU32[5] = (uint)intervalCount;
                    cbU32[6] = (uint)header.Subsampling;
                    cbU32[7] = packedTables;
                    WriteAanQuantTables(header, cbF32 + 8);
                }
                finally
                {
                    _context.Unmap(_restartConstantBuffer, 0);
                }

                var mappedScan = _context.Map(_scanDataBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    fixed (byte* srcBase = jpegData)
                    {
                        Buffer.MemoryCopy(
                            srcBase + header.ScanOffset,
                            (void*)mappedScan.DataPointer,
                            _scanDataCapacityBytes,
                            scanLen);
                    }
                }
                finally
                {
                    _context.Unmap(_scanDataBuffer!, 0);
                }

                var mappedIntervals = _context.Map(_intervalBuffer!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    var dst = (uint*)mappedIntervals.DataPointer;
                    for (var i = 0; i < intervalCount; i++)
                    {
                        var slice = header.RestartIntervals[i];
                        dst[i * 2] = slice.ByteOffset;
                        dst[i * 2 + 1] = slice.ByteLength;
                    }
                }
                finally
                {
                    _context.Unmap(_intervalBuffer!, 0);
                }

                _context.CSSetShader(shader);
                _context.CSSetConstantBuffer(0, _restartConstantBuffer);
                _context.CSSetShaderResources(0, [_scanDataSrv!, _intervalSrv!, _huffTableSrv]);
                _context.CSSetUnorderedAccessViews(0, [uavY, uavUv]);
                _context.Dispatch(dispatchGroups, 1, 1);

                _context.CSSetUnorderedAccessViews(0, NullUavs);
                _context.CSSetShaderResources(0, NullSrvs3);

                if (_requiresCopyToVideoSurface)
                {
                    _context.CopyResource(targetTexture, _scratchUavTexture!);
                }
            }
            finally
            {
                _multithread?.Leave();
            }

            return CreateSlotLease(slot);
        }
        catch
        {
            slot.ReleaseFromConsumers();
            throw;
        }
    }

    /// <summary>
    /// Copies a GPU-resident tightly-packed raw NV12 ByteAddressBuffer (populated via CUDA/NVDEC
    /// interop directly in VRAM) into the next free DXGI_FORMAT_NV12 ring texture via a lightweight
    /// compute shader pass with zero CPU readback.
    /// </summary>
    public IntPtr CopyRawNv12BufferToNextRingTexture(
        ID3D11ShaderResourceView rawNv12Srv,
        int width,
        int height,
        int rowStrideBytes)
    {
        using var lease = CopyRawNv12BufferToLeasedTexture(rawNv12Srv, width, height, rowStrideBytes);
        return lease.TexturePointer;
    }

    /// <summary>
    /// Copies a GPU-resident tightly-packed raw NV12 ByteAddressBuffer (populated via CUDA/NVDEC
    /// interop directly in VRAM) into an exclusively leased DXGI_FORMAT_NV12 texture slot.
    /// </summary>
    public unsafe GpuVideoFrameLease CopyRawNv12BufferToLeasedTexture(
        ID3D11ShaderResourceView rawNv12Srv,
        int width,
        int height,
        int rowStrideBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(rawNv12Srv);

        var groupsX = (uint)((width + 63) / 64);
        var groupsY = (uint)((height + 15) / 16);
        var yPlaneBytes = (uint)(height * rowStrideBytes);

        OutputSlot? slot = null;
        try
        {
            _multithread?.Enter();
            try
            {
                slot = AcquireWritableSlot(width, height);
                _copyRawNv12Cs ??= GetOrCreateShader(
                    GpuMjpegShaders.CopyRawNv12Source,
                    "CopyRawNv12Main",
                    "gpu_mjpeg_copy_nv12.hlsl",
                    D3DCompileOptimizationLevel3);
                _copyRawConstantBuffer ??= CreateConstantBuffer(_device, 16);

                var targetTexture = slot.Texture;
                var uavY = _requiresCopyToVideoSurface ? _scratchUavY! : slot.UavY!;
                var uavUv = _requiresCopyToVideoSurface ? _scratchUavUv! : slot.UavUv!;

                var mappedCb = _context.Map(_copyRawConstantBuffer, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    var cbU32 = (uint*)mappedCb.DataPointer;
                    cbU32[0] = (uint)width;
                    cbU32[1] = (uint)height;
                    cbU32[2] = (uint)rowStrideBytes;
                    cbU32[3] = yPlaneBytes;
                }
                finally
                {
                    _context.Unmap(_copyRawConstantBuffer, 0);
                }

                _context.CSSetShader(_copyRawNv12Cs);
                _context.CSSetConstantBuffer(0, _copyRawConstantBuffer);
                _context.CSSetShaderResource(0, rawNv12Srv);
                _context.CSSetUnorderedAccessViews(0, [uavY, uavUv]);
                _context.Dispatch(groupsX, groupsY, 1);

                _context.CSSetUnorderedAccessViews(0, NullUavs);
                _context.CSSetShaderResources(0, NullSrvs1);

                if (_requiresCopyToVideoSurface)
                {
                    _context.CopyResource(targetTexture, _scratchUavTexture!);
                }
            }
            finally
            {
                _multithread?.Leave();
            }

            return CreateSlotLease(slot);
        }
        catch
        {
            slot?.ReleaseFromConsumers();
            throw;
        }
    }

    private GpuVideoFrameLease CreateSlotLease(OutputSlot slot)
        => new(
            slot.Texture.NativePointer,
            subresourceIndex: 0,
            slot.Width,
            slot.Height,
            slot.ReleaseFromConsumers,
            destination => TryReadbackSlotNv12(slot, destination));

    private OutputSlot AcquireWritableSlot(int width, int height)
    {
        EnsureOutputRing(width, height);

        var count = _ringSlots.Length;
        for (var i = 0; i < count; i++)
        {
            var idx = (_ringCursor + i) % count;
            var candidate = _ringSlots[idx];
            if (candidate.TryAcquireForWrite())
            {
                _ringCursor = (idx + 1) % count;
                return candidate;
            }
        }

        // Every ring slot is currently leased by downstream consumers (e.g., Flashback stall
        // during segment rotation). Allocate a transient overflow slot that retires and frees
        // its D3D11 resources automatically as soon as its last consumer releases the lease.
        var overflow = CreateOutputSlot(width, height, initiallyInUse: true, initiallyRetired: true);
        var totalOverflow = Interlocked.Increment(ref _overflowSlotAllocations);
        if (totalOverflow == 1 || totalOverflow % 60 == 0)
        {
            Logger.Log(
                $"GPU_MJPEG_RING_OVERFLOW_SLOT_ALLOC count={totalOverflow} ring_size={count} " +
                $"size={width}x{height}");
        }

        return overflow;
    }

    private unsafe bool TryReadbackSlotNv12(OutputSlot slot, Span<byte> destination)
    {
        if (_disposed)
        {
            return false;
        }

        var width = slot.Width;
        var height = slot.Height;
        var expectedBytes = PooledVideoFrame.GetFrameSizeBytes(width, height, isP010: false);
        if (expectedBytes <= 0 || destination.Length < expectedBytes)
        {
            return false;
        }

        _multithread?.Enter();
        try
        {
            if (_disposed)
            {
                return false;
            }

            EnsureReadbackStagingTexture(width, height);
            var staging = _readbackStagingTexture!;
            _context.CopyResource(staging, slot.Texture);

            var mapped = _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var rowPitch = checked((int)mapped.RowPitch);
                var totalRows = height + (height >> 1);
                var srcBase = (byte*)mapped.DataPointer;
                fixed (byte* dstBase = destination)
                {
                    if (rowPitch == width)
                    {
                        Buffer.MemoryCopy(srcBase, dstBase, expectedBytes, expectedBytes);
                    }
                    else
                    {
                        for (var row = 0; row < totalRows; row++)
                        {
                            Buffer.MemoryCopy(
                                srcBase + ((long)row * rowPitch),
                                dstBase + ((long)row * width),
                                width,
                                width);
                        }
                    }
                }
            }
            finally
            {
                _context.Unmap(staging, 0);
            }

            return true;
        }
        catch (Exception ex)
        {
            Logger.Log($"GPU_MJPEG_NV12_READBACK_FAIL size={width}x{height} type={ex.GetType().Name} msg='{ex.Message}'");
            return false;
        }
        finally
        {
            _multithread?.Leave();
        }
    }

    private void EnsureReadbackStagingTexture(int width, int height)
    {
        if (_readbackStagingTexture != null &&
            _readbackStagingWidth == width &&
            _readbackStagingHeight == height)
        {
            return;
        }

        _readbackStagingTexture?.Dispose();
        _readbackStagingTexture = null;

        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        };
        _readbackStagingTexture = _device.CreateTexture2D(desc);
        _readbackStagingWidth = width;
        _readbackStagingHeight = height;
    }

    private static unsafe void WriteAanQuantTables(JpegParsedFrameHeader header, float* dst)
    {
        var qtY = header.CompQt[0] * 64;
        var qtCb = header.CompQt[1] * 64;
        var qtCr = header.CompQt[2] * 64;
        var qTables = header.QuantTables;
        var aan = JpegFrameParser.AanScaleFactors;

        for (var r = 0; r < 8; r++)
        {
            var aanR = aan[r] * 0.125f;
            var rowOff = r * 8;
            for (var c = 0; c < 8; c++)
            {
                var idx = rowOff + c;
                var scale = aanR * aan[c];
                dst[idx] = qTables[qtY + idx] * scale;
                dst[64 + idx] = qTables[qtCb + idx] * scale;
                dst[128 + idx] = qTables[qtCr + idx] * scale;
            }
        }
    }

    private OutputSlot CreateOutputSlot(int width, int height, bool initiallyInUse, bool initiallyRetired)
    {
        var ringBindFlags = _requiresCopyToVideoSurface
            ? BindFlags.ShaderResource | BindFlags.RenderTarget
            : BindFlags.ShaderResource | BindFlags.UnorderedAccess | BindFlags.RenderTarget;

        var ringDesc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = ringBindFlags,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };

        var texture = _device.CreateTexture2D(ringDesc);
        ID3D11UnorderedAccessView? uavY = null;
        ID3D11UnorderedAccessView? uavUv = null;
        try
        {
            if (!_requiresCopyToVideoSurface)
            {
                uavY = CreateNv12YPlaneUav(_device, texture);
                uavUv = CreateNv12UvPlaneUav(_device, texture);
            }

            return new OutputSlot(texture, uavY, uavUv, width, height, initiallyInUse, initiallyRetired);
        }
        catch
        {
            uavUv?.Dispose();
            uavY?.Dispose();
            texture.Dispose();
            throw;
        }
    }

    private void EnsureOutputRing(int width, int height)
    {
        if (_ringWidth == width && _ringHeight == height && _ringSlots.Length == _ringSize)
        {
            return;
        }

        DisposeOutputRing();

        var slots = new OutputSlot[_ringSize];
        try
        {
            for (var i = 0; i < _ringSize; i++)
            {
                slots[i] = CreateOutputSlot(width, height, initiallyInUse: false, initiallyRetired: false);
            }

            if (_requiresCopyToVideoSurface)
            {
                var scratchDesc = new Texture2DDescription
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.NV12,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.UnorderedAccess,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.None,
                };
                _scratchUavTexture = _device.CreateTexture2D(scratchDesc);
                _scratchUavY = CreateNv12YPlaneUav(_device, _scratchUavTexture);
                _scratchUavUv = CreateNv12UvPlaneUav(_device, _scratchUavTexture);
            }

            _ringSlots = slots;
            _ringWidth = width;
            _ringHeight = height;
            _ringCursor = 0;
        }
        catch
        {
            foreach (var s in slots)
            {
                s?.Retire();
            }

            DisposeOutputRing();
            throw;
        }
    }

    private void EnsureSparseBuffers(int totalBlocks, int sparseTokenCount)
    {
        var neededBlocks = (totalBlocks + 1) & ~1;
        if (neededBlocks > _blockCapacity || _blockMetaBuffer == null || _blockDcBuffer == null)
        {
            _blockMetaSrv?.Dispose();
            _blockMetaBuffer?.Dispose();
            _blockDcSrv?.Dispose();
            _blockDcBuffer?.Dispose();

            var newCap = Math.Max(neededBlocks, Math.Max(259200, _blockCapacity * 2));
            newCap = (newCap + 1) & ~1;
            (_blockMetaBuffer, _blockMetaSrv) = CreateDynamicStructuredBuffer(_device, (uint)newCap, strideBytes: 4);
            (_blockDcBuffer, _blockDcSrv) = CreateDynamicStructuredBuffer(_device, (uint)(newCap / 2), strideBytes: 4);
            _blockCapacity = newCap;
        }

        var neededTokens = (sparseTokenCount + 1) & ~1;
        if (neededTokens > _sparseTokenCapacity || _sparseTokenBuffer == null)
        {
            _sparseTokenSrv?.Dispose();
            _sparseTokenBuffer?.Dispose();

            var newCap = Math.Max(InitialSparseTokenCapacity, _sparseTokenCapacity * 2);
            while (newCap < neededTokens)
            {
                newCap *= 2;
            }
            newCap = Math.Min((newCap + 1) & ~1, (JpegFrameParser.MaxSparseTokensLimit + 1) & ~1);
            (_sparseTokenBuffer, _sparseTokenSrv) = CreateDynamicStructuredBuffer(_device, (uint)(newCap / 2), strideBytes: 4);
            _sparseTokenCapacity = newCap;
        }
    }

    private void EnsureRestartBuffers(int scanLenBytes, int intervalCount)
    {
        var alignedScanBytes = (scanLenBytes + 3) & ~3;
        if (alignedScanBytes > _scanDataCapacityBytes || _scanDataBuffer == null)
        {
            _scanDataSrv?.Dispose();
            _scanDataBuffer?.Dispose();

            var newCap = Math.Max(InitialScanBufferBytes, _scanDataCapacityBytes * 2);
            while (newCap < alignedScanBytes)
            {
                newCap *= 2;
            }
            newCap = (newCap + 3) & ~3;
            (_scanDataBuffer, _scanDataSrv) = CreateDynamicByteAddressBuffer(_device, (uint)newCap);
            _scanDataCapacityBytes = newCap;
        }

        if (intervalCount > _intervalCapacity || _intervalBuffer == null)
        {
            _intervalSrv?.Dispose();
            _intervalBuffer?.Dispose();

            var newCap = Math.Max(InitialRestartIntervalCapacity, _intervalCapacity * 2);
            while (newCap < intervalCount)
            {
                newCap *= 2;
            }
            (_intervalBuffer, _intervalSrv) = CreateDynamicStructuredBuffer(_device, (uint)newCap, strideBytes: 8);
            _intervalCapacity = newCap;
        }
    }

    private static ID3D11UnorderedAccessView CreateNv12YPlaneUav(ID3D11Device device, ID3D11Texture2D nv12Texture)
    {
        var desc = new UnorderedAccessViewDescription
        {
            Format = Format.R8_UNorm,
            ViewDimension = UnorderedAccessViewDimension.Texture2D,
            Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
        };
        return device.CreateUnorderedAccessView(nv12Texture, desc);
    }

    private static ID3D11UnorderedAccessView CreateNv12UvPlaneUav(ID3D11Device device, ID3D11Texture2D nv12Texture)
    {
        var desc = new UnorderedAccessViewDescription
        {
            Format = Format.R8G8_UNorm,
            ViewDimension = UnorderedAccessViewDimension.Texture2D,
            Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
        };
        return device.CreateUnorderedAccessView(nv12Texture, desc);
    }

    private static ID3D11Buffer CreateConstantBuffer(ID3D11Device device, int byteWidth)
    {
        var desc = new BufferDescription
        {
            ByteWidth = (uint)((byteWidth + 15) & ~15),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ConstantBuffer,
            CPUAccessFlags = CpuAccessFlags.Write,
            MiscFlags = ResourceOptionFlags.None,
            StructureByteStride = 0,
        };
        return device.CreateBuffer(desc);
    }

    private static (ID3D11Buffer Buffer, ID3D11ShaderResourceView Srv) CreateDynamicStructuredBuffer(
        ID3D11Device device,
        uint elementCount,
        uint strideBytes)
    {
        var desc = new BufferDescription
        {
            ByteWidth = elementCount * strideBytes,
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.Write,
            MiscFlags = ResourceOptionFlags.BufferStructured,
            StructureByteStride = strideBytes,
        };
        var buffer = device.CreateBuffer(desc);
        try
        {
            var srvDesc = new ShaderResourceViewDescription
            {
                Format = Format.Unknown,
                ViewDimension = ShaderResourceViewDimension.Buffer,
                Buffer = new BufferShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = elementCount,
                },
            };
            var srv = device.CreateShaderResourceView(buffer, srvDesc);
            return (buffer, srv);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static (ID3D11Buffer Buffer, ID3D11ShaderResourceView Srv) CreateDynamicByteAddressBuffer(
        ID3D11Device device,
        uint byteWidth)
    {
        var desc = new BufferDescription
        {
            ByteWidth = byteWidth,
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.Write,
            MiscFlags = ResourceOptionFlags.BufferAllowRawViews,
            StructureByteStride = 0,
        };
        var buffer = device.CreateBuffer(desc);
        try
        {
            var srvDesc = new ShaderResourceViewDescription
            {
                Format = Format.R32_Typeless,
                ViewDimension = ShaderResourceViewDimension.BufferExtended,
                BufferEx = new BufferExtendedShaderResourceView
                {
                    FirstElement = 0,
                    NumElements = byteWidth / 4,
                    Flags = BufferExtendedShaderResourceViewFlags.Raw,
                },
            };
            var srv = device.CreateShaderResourceView(buffer, srvDesc);
            return (buffer, srv);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private ID3D11ComputeShader GetOrCreateShader(string source, string entryPoint, string sourceName, uint compileFlags)
    {
        var bytecode = ShaderBytecodeCache.GetOrAdd(
            entryPoint,
            _ => CompileShaderBytecode(source, entryPoint, sourceName, compileFlags));
        return _device.CreateComputeShader(bytecode);
    }

    private static unsafe byte[] CompileShaderBytecode(
        string source,
        string entryPoint,
        string sourceName,
        uint compileFlags)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var hr = D3DCompileNative(
            bytes,
            (IntPtr)bytes.Length,
            sourceName,
            IntPtr.Zero,
            IntPtr.Zero,
            entryPoint,
            "cs_5_0",
            compileFlags,
            0,
            out var codePtr,
            out var errPtr);

        try
        {
            if (hr < 0 || codePtr == IntPtr.Zero)
            {
                var errMsg = string.Empty;
                if (errPtr != IntPtr.Zero)
                {
                    var errBlob = (ID3DBlob)Marshal.GetObjectForIUnknown(errPtr);
                    errMsg = Marshal.PtrToStringAnsi(errBlob.GetBufferPointer()) ?? string.Empty;
                }

                throw new InvalidOperationException(
                    $"Failed to compile GPU MJPEG compute shader '{entryPoint}' (hr=0x{hr:X8}): {errMsg}");
            }

            var codeBlob = (ID3DBlob)Marshal.GetObjectForIUnknown(codePtr);
            var bytecodePtr = codeBlob.GetBufferPointer();
            var bytecodeSize = checked((int)codeBlob.GetBufferSize());
            var managed = new byte[bytecodeSize];
            Marshal.Copy(bytecodePtr, managed, 0, bytecodeSize);
            return managed;
        }
        finally
        {
            if (codePtr != IntPtr.Zero)
            {
                Marshal.Release(codePtr);
            }

            if (errPtr != IntPtr.Zero)
            {
                Marshal.Release(errPtr);
            }
        }
    }

    private void DisposeOutputRing()
    {
        _scratchUavUv?.Dispose(); _scratchUavUv = null;
        _scratchUavY?.Dispose(); _scratchUavY = null;
        _scratchUavTexture?.Dispose(); _scratchUavTexture = null;

        foreach (var slot in _ringSlots)
        {
            slot?.Retire();
        }

        _ringSlots = Array.Empty<OutputSlot>();
        _ringWidth = 0;
        _ringHeight = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DisposeOutputRing();
        _readbackStagingTexture?.Dispose();
        _readbackStagingTexture = null;
        _readbackStagingWidth = 0;
        _readbackStagingHeight = 0;
        _intervalSrv?.Dispose();
        _intervalBuffer?.Dispose();
        _scanDataSrv?.Dispose();
        _scanDataBuffer?.Dispose();
        _sparseTokenSrv?.Dispose();
        _sparseTokenBuffer?.Dispose();
        _blockDcSrv?.Dispose();
        _blockDcBuffer?.Dispose();
        _blockMetaSrv?.Dispose();
        _blockMetaBuffer?.Dispose();
        _huffTableSrv?.Dispose();
        _huffTableBuffer?.Dispose();
        _restartConstantBuffer?.Dispose();
        _sparseConstantBuffer?.Dispose();
        _copyRawConstantBuffer?.Dispose();
        _copyRawNv12Cs?.Dispose();
        _restartDecode444Cs?.Dispose();
        _restartDecode422Cs?.Dispose();
        _restartDecode420Cs?.Dispose();
        _sparseIdct444Cs?.Dispose();
        _sparseIdct422Cs?.Dispose();
        _sparseIdct420Cs?.Dispose();
        _multithread?.Dispose();
        _device.Dispose();
    }

    private static class GpuMjpegShaders
    {
        private const string SharedIdctCore = """
            static const uint ZigZagToRaster[64] = {
                 0,  1,  8, 16,  9,  2,  3, 10, 17, 24, 32, 25, 18, 11,  4,  5,
                12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13,  6,  7, 14, 21, 28,
                35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
                58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63
            };

            void AanIdct1D(inout float v0, inout float v1, inout float v2, inout float v3,
                           inout float v4, inout float v5, inout float v6, inout float v7)
            {
                float tmp10 = v0 + v4;
                float tmp11 = v0 - v4;
                float tmp13 = v2 + v6;
                float tmp12 = (v2 - v6) * 1.414213562f - tmp13;

                float tmp0 = tmp10 + tmp13;
                float tmp3 = tmp10 - tmp13;
                float tmp1 = tmp11 + tmp12;
                float tmp2 = tmp11 - tmp12;

                float z13 = v5 + v3;
                float z10 = v5 - v3;
                float z11 = v1 + v7;
                float z12 = v1 - v7;

                float tmp7 = z11 + z13;
                float tmp11b = (z11 - z13) * 1.414213562f;
                float z5 = (z10 + z12) * 1.847759065f;
                float tmp10b = z5 - z12 * 1.082392200f;
                float tmp12b = z5 - z10 * 2.613125930f;

                float tmp6 = tmp12b - tmp7;
                float tmp5 = tmp11b - tmp6;
                float tmp4 = tmp10b - tmp5;

                v0 = tmp0 + tmp7; v7 = tmp0 - tmp7;
                v1 = tmp1 + tmp6; v6 = tmp1 - tmp6;
                v2 = tmp2 + tmp5; v5 = tmp2 - tmp5;
                v3 = tmp3 + tmp4; v4 = tmp3 - tmp4;
            }
            """;

        public const string SparseIdctSource = """
            cbuffer SparseParams : register(b0)
            {
                uint width;
                uint height;
                uint mcusX;
                uint mcusY;
                float4 quantY[16];
                float4 quantCb[16];
                float4 quantCr[16];
            };

            StructuredBuffer<uint> blockMeta : register(t0);
            StructuredBuffer<uint> blockDcPacked : register(t1);
            StructuredBuffer<uint> sparsePacked : register(t2);
            RWTexture2D<unorm float> outY : register(u0);
            RWTexture2D<unorm float2> outUV : register(u1);
            """ + SharedIdctCore + """

            void AanIdct8x8(inout float blk[64])
            {
                [unroll]
                for (uint c = 0; c < 8; c++)
                    AanIdct1D(blk[c+0], blk[c+8], blk[c+16], blk[c+24], blk[c+32], blk[c+40], blk[c+48], blk[c+56]);
                [unroll]
                for (uint r = 0; r < 8; r++)
                {
                    uint o = r * 8;
                    AanIdct1D(blk[o+0], blk[o+1], blk[o+2], blk[o+3], blk[o+4], blk[o+5], blk[o+6], blk[o+7]);
                }
            }

            float GetQuant(uint comp, uint r)
            {
                float4 v = (comp == 0) ? quantY[r >> 2] : ((comp == 1) ? quantCb[r >> 2] : quantCr[r >> 2]);
                uint lane = r & 3;
                return lane == 0 ? v.x : (lane == 1 ? v.y : (lane == 2 ? v.z : v.w));
            }

            uint ReadU16(StructuredBuffer<uint> buf, uint idx)
            {
                uint w = buf[idx >> 1];
                return (idx & 1) == 0 ? (w & 0xFFFFu) : (w >> 16);
            }

            void DecodeSparseBlock(uint blockIdx, uint comp, out float blk[64])
            {
                uint meta = blockMeta[blockIdx];
                uint start = meta & 0xFFFFFFu;
                uint count = meta >> 24;

                [unroll] for (uint k = 0; k < 64; k++) blk[k] = 0.0f;

                int dc = (int)(ReadU16(blockDcPacked, blockIdx) << 16) >> 16;
                blk[0] = (float)dc * GetQuant(comp, 0);

                uint j = 0;
                [loop]
                while (j < count)
                {
                    uint tok = ReadU16(sparsePacked, start + j);
                    j++;
                    uint zz = tok >> 10;
                    uint raw = tok & 0x3FFu;
                    int val;
                    if (raw == 0x200u && j < count)
                    {
                        val = (int)(ReadU16(sparsePacked, start + j) << 16) >> 16;
                        j++;
                    }
                    else
                    {
                        val = (int)(raw << 22) >> 22;
                    }
                    uint r = ZigZagToRaster[zz];
                    blk[r] = (float)val * GetQuant(comp, r);
                }

                AanIdct8x8(blk);
            }

            groupshared float g_cbBuf[16 * 64];

            [numthreads(96, 1, 1)]
            void SparseIdct420Main(uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex)
            {
                uint mcuInGroup = (gtid < 64) ? (gtid >> 2) : ((gtid < 80) ? (gtid - 64) : (gtid - 80));
                uint blockType = (gtid < 64) ? (gtid & 3) : ((gtid < 80) ? 4 : 5);
                uint mcuIdx = gid.x * 16 + mcuInGroup;
                bool valid = mcuIdx < (mcusX * mcusY);

                float blk[64];
                if (valid)
                {
                    uint comp = (blockType < 4) ? 0u : (blockType - 3u);
                    DecodeSparseBlock(mcuIdx * 6 + blockType, comp, blk);

                    uint mx = mcuIdx % mcusX;
                    uint my = mcuIdx / mcusX;

                    if (blockType < 4)
                    {
                        uint bx = mx * 16 + ((blockType & 1) * 8);
                        uint by = my * 16 + ((blockType >> 1) * 8);
                        [unroll]
                        for (uint y = 0; y < 8; y++)
                        {
                            uint py = by + y;
                            if (py < height)
                            {
                                [unroll]
                                for (uint x = 0; x < 8; x++)
                                {
                                    uint px = bx + x;
                                    if (px < width)
                                        outY[uint2(px, py)] = saturate((blk[y * 8 + x] + 128.0f) / 255.0f);
                                }
                            }
                        }
                    }
                    else if (blockType == 4)
                    {
                        uint baseIdx = mcuInGroup * 64;
                        [unroll]
                        for (uint ci = 0; ci < 64; ci++)
                            g_cbBuf[baseIdx + ci] = saturate((blk[ci] + 128.0f) / 255.0f);
                    }
                }

                GroupMemoryBarrierWithGroupSync();

                if (valid && blockType == 5)
                {
                    uint mx = mcuIdx % mcusX;
                    uint my = mcuIdx / mcusX;
                    uint baseIdx = mcuInGroup * 64;
                    uint cx = mx * 8;
                    uint cy = my * 8;
                    uint uvW = width >> 1;
                    uint uvH = height >> 1;
                    [unroll]
                    for (uint y = 0; y < 8; y++)
                    {
                        uint uy = cy + y;
                        if (uy < uvH)
                        {
                            [unroll]
                            for (uint x = 0; x < 8; x++)
                            {
                                uint ux = cx + x;
                                if (ux < uvW)
                                    outUV[uint2(ux, uy)] = float2(g_cbBuf[baseIdx + y * 8 + x], saturate((blk[y * 8 + x] + 128.0f) / 255.0f));
                            }
                        }
                    }
                }
            }

            [numthreads(64, 1, 1)]
            void SparseIdct422Main(uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex)
            {
                uint mcuInGroup = gtid >> 2;
                uint blockType = gtid & 3;
                uint mcuIdx = gid.x * 16 + mcuInGroup;
                bool valid = mcuIdx < (mcusX * mcusY);

                float blk[64];
                if (valid)
                {
                    uint comp = (blockType < 2) ? 0u : (blockType - 1u);
                    DecodeSparseBlock(mcuIdx * 4 + blockType, comp, blk);

                    uint mx = mcuIdx % mcusX;
                    uint my = mcuIdx / mcusX;

                    if (blockType < 2)
                    {
                        uint bx = mx * 16 + blockType * 8;
                        uint by = my * 8;
                        [unroll]
                        for (uint y = 0; y < 8; y++)
                        {
                            uint py = by + y;
                            if (py < height)
                            {
                                [unroll]
                                for (uint x = 0; x < 8; x++)
                                {
                                    uint px = bx + x;
                                    if (px < width)
                                        outY[uint2(px, py)] = saturate((blk[y * 8 + x] + 128.0f) / 255.0f);
                                }
                            }
                        }
                    }
                    else if (blockType == 2)
                    {
                        uint baseIdx = mcuInGroup * 32;
                        [unroll]
                        for (uint r = 0; r < 4; r++)
                        {
                            [unroll]
                            for (uint x = 0; x < 8; x++)
                            {
                                float top = saturate((blk[(r * 2) * 8 + x] + 128.0f) / 255.0f);
                                float bot = saturate((blk[(r * 2 + 1) * 8 + x] + 128.0f) / 255.0f);
                                g_cbBuf[baseIdx + r * 8 + x] = 0.5f * (top + bot);
                            }
                        }
                    }
                }

                GroupMemoryBarrierWithGroupSync();

                if (valid && blockType == 3)
                {
                    uint mx = mcuIdx % mcusX;
                    uint my = mcuIdx / mcusX;
                    uint baseIdx = mcuInGroup * 32;
                    uint cx = mx * 8;
                    uint cy = my * 4;
                    uint uvW = width >> 1;
                    uint uvH = height >> 1;
                    [unroll]
                    for (uint r = 0; r < 4; r++)
                    {
                        uint uy = cy + r;
                        if (uy < uvH)
                        {
                            [unroll]
                            for (uint x = 0; x < 8; x++)
                            {
                                uint ux = cx + x;
                                if (ux < uvW)
                                {
                                    float crTop = saturate((blk[(r * 2) * 8 + x] + 128.0f) / 255.0f);
                                    float crBot = saturate((blk[(r * 2 + 1) * 8 + x] + 128.0f) / 255.0f);
                                    outUV[uint2(ux, uy)] = float2(g_cbBuf[baseIdx + r * 8 + x], 0.5f * (crTop + crBot));
                                }
                            }
                        }
                    }
                }
            }

            [numthreads(96, 1, 1)]
            void SparseIdct444Main(uint3 gid : SV_GroupID, uint gtid : SV_GroupIndex)
            {
                uint mcuInGroup = gtid / 3;
                uint blockType = gtid - mcuInGroup * 3;
                uint mcuIdx = gid.x * 32 + mcuInGroup;
                bool valid = mcuIdx < (mcusX * mcusY);

                float blk[64];
                if (valid)
                {
                    DecodeSparseBlock(mcuIdx * 3 + blockType, blockType, blk);

                    uint mx = mcuIdx % mcusX;
                    uint my = mcuIdx / mcusX;

                    if (blockType == 0)
                    {
                        uint bx = mx * 8;
                        uint by = my * 8;
                        [unroll]
                        for (uint y = 0; y < 8; y++)
                        {
                            uint py = by + y;
                            if (py < height)
                            {
                                [unroll]
                                for (uint x = 0; x < 8; x++)
                                {
                                    uint px = bx + x;
                                    if (px < width)
                                        outY[uint2(px, py)] = saturate((blk[y * 8 + x] + 128.0f) / 255.0f);
                                }
                            }
                        }
                    }
                    else if (blockType == 1)
                    {
                        uint baseIdx = mcuInGroup * 16;
                        [unroll]
                        for (uint r = 0; r < 4; r++)
                        {
                            [unroll]
                            for (uint c = 0; c < 4; c++)
                            {
                                float s00 = saturate((blk[(r * 2) * 8 + (c * 2)] + 128.0f) / 255.0f);
                                float s01 = saturate((blk[(r * 2) * 8 + (c * 2 + 1)] + 128.0f) / 255.0f);
                                float s10 = saturate((blk[(r * 2 + 1) * 8 + (c * 2)] + 128.0f) / 255.0f);
                                float s11 = saturate((blk[(r * 2 + 1) * 8 + (c * 2 + 1)] + 128.0f) / 255.0f);
                                g_cbBuf[baseIdx + r * 4 + c] = 0.25f * (s00 + s01 + s10 + s11);
                            }
                        }
                    }
                }

                GroupMemoryBarrierWithGroupSync();

                if (valid && blockType == 2)
                {
                    uint mx = mcuIdx % mcusX;
                    uint my = mcuIdx / mcusX;
                    uint baseIdx = mcuInGroup * 16;
                    uint cx = mx * 4;
                    uint cy = my * 4;
                    uint uvW = width >> 1;
                    uint uvH = height >> 1;
                    [unroll]
                    for (uint r = 0; r < 4; r++)
                    {
                        uint uy = cy + r;
                        if (uy < uvH)
                        {
                            [unroll]
                            for (uint c = 0; c < 4; c++)
                            {
                                uint ux = cx + c;
                                if (ux < uvW)
                                {
                                    float s00 = saturate((blk[(r * 2) * 8 + (c * 2)] + 128.0f) / 255.0f);
                                    float s01 = saturate((blk[(r * 2) * 8 + (c * 2 + 1)] + 128.0f) / 255.0f);
                                    float s10 = saturate((blk[(r * 2 + 1) * 8 + (c * 2)] + 128.0f) / 255.0f);
                                    float s11 = saturate((blk[(r * 2 + 1) * 8 + (c * 2 + 1)] + 128.0f) / 255.0f);
                                    outUV[uint2(ux, uy)] = float2(g_cbBuf[baseIdx + r * 4 + c], 0.25f * (s00 + s01 + s10 + s11));
                                }
                            }
                        }
                    }
                }
            }
            """;

        // Specialized per-subsampling GPU restart-interval shaders keep only ONE copy of
        // DecodeBlockFromBitstream + AanIdct8x8 per entry point so FXC compiles in milliseconds.
        public const string RestartDecodeSource = """
            cbuffer RestartParams : register(b0)
            {
                uint width;
                uint height;
                uint mcusX;
                uint mcusY;
                uint restartInterval;
                uint intervalCount;
                uint subsampling;
                uint packedTables;
                float4 quantY[16];
                float4 quantCb[16];
                float4 quantCr[16];
            };

            ByteAddressBuffer scanData : register(t0);
            StructuredBuffer<uint2> intervals : register(t1);
            StructuredBuffer<uint> huffTables : register(t2);
            RWTexture2D<unorm float> outY : register(u0);
            RWTexture2D<unorm float2> outUV : register(u1);
            """ + SharedIdctCore + """

            struct BitReader
            {
                uint bytePos;
                uint byteEnd;
                uint bitBuf;
                int bitCnt;
            };

            void AanIdct8x8Looped(inout float blk[64])
            {
                [loop]
                for (uint c = 0; c < 8; c++)
                    AanIdct1D(blk[c+0], blk[c+8], blk[c+16], blk[c+24], blk[c+32], blk[c+40], blk[c+48], blk[c+56]);
                [loop]
                for (uint r = 0; r < 8; r++)
                {
                    uint o = r * 8;
                    AanIdct1D(blk[o+0], blk[o+1], blk[o+2], blk[o+3], blk[o+4], blk[o+5], blk[o+6], blk[o+7]);
                }
            }

            float GetQuant(uint comp, uint r)
            {
                float4 v = (comp == 0) ? quantY[r >> 2] : ((comp == 1) ? quantCb[r >> 2] : quantCr[r >> 2]);
                uint lane = r & 3;
                return lane == 0 ? v.x : (lane == 1 ? v.y : (lane == 2 ? v.z : v.w));
            }

            uint ReadScanByte(uint offset)
            {
                uint word = scanData.Load(offset & ~3u);
                return (word >> ((offset & 3u) * 8u)) & 0xFFu;
            }

            void Refill(inout BitReader br)
            {
                [loop]
                while (br.bitCnt <= 24 && br.bytePos < br.byteEnd)
                {
                    uint b = ReadScanByte(br.bytePos);
                    br.bytePos++;
                    if (b == 0xFFu)
                    {
                        if (br.bytePos < br.byteEnd)
                        {
                            uint next = ReadScanByte(br.bytePos);
                            br.bytePos++;
                            if (next != 0x00u)
                            {
                                br.bytePos = br.byteEnd;
                                break;
                            }
                        }
                    }
                    br.bitBuf = (br.bitBuf << 8) | b;
                    br.bitCnt += 8;
                }
            }

            int DecodeSym(inout BitReader br, uint tableBase)
            {
                if (br.bitCnt < 16)
                    Refill(br);

                uint peek;
                if (br.bitCnt >= 8)
                    peek = (br.bitBuf >> (br.bitCnt - 8)) & 0xFFu;
                else
                    peek = (br.bitBuf << (8 - br.bitCnt)) & 0xFFu;

                uint entry = huffTables[tableBase + peek];
                if (entry != 0u)
                {
                    br.bitCnt = max(0, br.bitCnt - (int)(entry >> 8));
                    return (int)(entry & 0xFFu);
                }

                int code = (int)peek;
                br.bitCnt = max(0, br.bitCnt - 8);
                [loop]
                for (int len = 9; len <= 16; len++)
                {
                    if (br.bitCnt == 0)
                        Refill(br);
                    uint bit = 0u;
                    if (br.bitCnt > 0)
                    {
                        br.bitCnt--;
                        bit = (br.bitBuf >> br.bitCnt) & 1u;
                    }
                    code = (code << 1) | (int)bit;
                    int mc = asint(huffTables[tableBase + 256u + (uint)len]);
                    if (code <= mc)
                    {
                        int vo = asint(huffTables[tableBase + 256u + 17u + (uint)len]);
                        uint valIdx = (uint)(vo + code);
                        if (valIdx < 256u)
                            return (int)((huffTables[tableBase + 256u + 34u + (valIdx >> 2)] >> ((valIdx & 3u) * 8u)) & 0xFFu);
                        return 0;
                    }
                }
                return 0;
            }

            int ReceiveExtend(inout BitReader br, int s)
            {
                if (s == 0)
                    return 0;
                if (br.bitCnt < s)
                    Refill(br);
                if (br.bitCnt < s)
                {
                    br.bitBuf <<= (s - br.bitCnt);
                    br.bitCnt = s;
                }
                br.bitCnt -= s;
                uint mask = (1u << s) - 1u;
                int v = (int)((br.bitBuf >> br.bitCnt) & mask);
                int halfVal = 1 << (s - 1);
                return (v < halfVal) ? (v - ((halfVal << 1) - 1)) : v;
            }

            void DecodeBlockFromBitstream(
                inout BitReader br,
                uint dcTableBase,
                uint acTableBase,
                uint comp,
                inout int dcPred,
                out float blk[64])
            {
                [loop] for (uint k = 0; k < 64; k++) blk[k] = 0.0f;

                int s = DecodeSym(br, dcTableBase) & 0x0F;
                dcPred += ReceiveExtend(br, s);
                blk[0] = (float)dcPred * GetQuant(comp, 0);

                uint idx = 1;
                [loop]
                while (idx < 64)
                {
                    int rs = DecodeSym(br, acTableBase);
                    if (rs == 0)
                        break;
                    uint run = (uint)(rs >> 4);
                    int sz = rs & 0x0F;
                    if (sz == 0)
                    {
                        if (run == 15)
                        {
                            idx += 16;
                            continue;
                        }
                        break;
                    }
                    idx += run;
                    if (idx >= 64)
                        break;
                    int ac = ReceiveExtend(br, sz);
                    uint r = ZigZagToRaster[idx];
                    blk[r] = (float)ac * GetQuant(comp, r);
                    idx++;
                }

                AanIdct8x8Looped(blk);
            }

            void WriteYBlock(float blk[64], uint bx, uint by)
            {
                [loop]
                for (uint y = 0; y < 8; y++)
                {
                    uint py = by + y;
                    if (py < height)
                    {
                        [loop]
                        for (uint x = 0; x < 8; x++)
                        {
                            uint px = bx + x;
                            if (px < width)
                                outY[uint2(px, py)] = saturate((blk[y * 8 + x] + 128.0f) / 255.0f);
                        }
                    }
                }
            }

            [numthreads(64, 1, 1)]
            void RestartDecode420Main(uint3 dtid : SV_DispatchThreadID)
            {
                uint tid = dtid.x;
                if (tid >= intervalCount)
                    return;

                uint startMcu = tid * restartInterval;
                uint endMcu = min(startMcu + restartInterval, mcusX * mcusY);
                uint2 slice = intervals[tid];
                BitReader br = { slice.x, slice.x + slice.y, 0u, 0 };

                uint dcYBase = (packedTables & 0xFu) * 384u;
                uint acYBase = (4u + ((packedTables >> 4) & 0xFu)) * 384u;
                uint dcCbBase = ((packedTables >> 8) & 0xFu) * 384u;
                uint acCbBase = (4u + ((packedTables >> 12) & 0xFu)) * 384u;
                uint dcCrBase = ((packedTables >> 16) & 0xFu) * 384u;
                uint acCrBase = (4u + ((packedTables >> 20) & 0xFu)) * 384u;

                int dcY = 0; int dcCb = 0; int dcCr = 0;
                uint uvW = width >> 1; uint uvH = height >> 1;
                float blk[64];
                uint cbPacked[16];

                [loop]
                for (uint mcuIdx = startMcu; mcuIdx < endMcu; mcuIdx++)
                {
                    uint mx = mcuIdx % mcusX;
                    uint my = mcuIdx / mcusX;

                    [loop]
                    for (uint b = 0; b < 6; b++)
                    {
                        uint comp = (b < 4) ? 0u : (b - 3u);
                        uint dcTbl = (b < 4) ? dcYBase : ((b == 4) ? dcCbBase : dcCrBase);
                        uint acTbl = (b < 4) ? acYBase : ((b == 4) ? acCbBase : acCrBase);
                        int pred = (b < 4) ? dcY : ((b == 4) ? dcCb : dcCr);
                        DecodeBlockFromBitstream(br, dcTbl, acTbl, comp, pred, blk);

                        if (b < 4)
                        {
                            dcY = pred;
                            WriteYBlock(blk, mx * 16 + ((b & 1) * 8), my * 16 + ((b >> 1) * 8));
                        }
                        else if (b == 4)
                        {
                            dcCb = pred;
                            [loop]
                            for (uint p = 0; p < 16; p++)
                            {
                                uint b0 = (uint)round(clamp(blk[p * 4 + 0] + 128.0f, 0.0f, 255.0f));
                                uint b1 = (uint)round(clamp(blk[p * 4 + 1] + 128.0f, 0.0f, 255.0f));
                                uint b2 = (uint)round(clamp(blk[p * 4 + 2] + 128.0f, 0.0f, 255.0f));
                                uint b3 = (uint)round(clamp(blk[p * 4 + 3] + 128.0f, 0.0f, 255.0f));
                                cbPacked[p] = b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
                            }
                        }
                        else
                        {
                            dcCr = pred;
                            uint cx = mx * 8;
                            uint cy = my * 8;
                            [loop]
                            for (uint y = 0; y < 8; y++)
                            {
                                uint uy = cy + y;
                                if (uy < uvH)
                                {
                                    [loop]
                                    for (uint x = 0; x < 8; x++)
                                    {
                                        uint ux = cx + x;
                                        if (ux < uvW)
                                        {
                                            uint ci = y * 8 + x;
                                            float cbVal = ((cbPacked[ci >> 2] >> ((ci & 3u) * 8u)) & 0xFFu) / 255.0f;
                                            float crVal = saturate((blk[ci] + 128.0f) / 255.0f);
                                            outUV[uint2(ux, uy)] = float2(cbVal, crVal);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            [numthreads(64, 1, 1)]
            void RestartDecode422Main(uint3 dtid : SV_DispatchThreadID)
            {
                uint tid = dtid.x;
                if (tid >= intervalCount)
                    return;

                uint startMcu = tid * restartInterval;
                uint endMcu = min(startMcu + restartInterval, mcusX * mcusY);
                uint2 slice = intervals[tid];
                BitReader br = { slice.x, slice.x + slice.y, 0u, 0 };

                uint dcYBase = (packedTables & 0xFu) * 384u;
                uint acYBase = (4u + ((packedTables >> 4) & 0xFu)) * 384u;
                uint dcCbBase = ((packedTables >> 8) & 0xFu) * 384u;
                uint acCbBase = (4u + ((packedTables >> 12) & 0xFu)) * 384u;
                uint dcCrBase = ((packedTables >> 16) & 0xFu) * 384u;
                uint acCrBase = (4u + ((packedTables >> 20) & 0xFu)) * 384u;

                int dcY = 0; int dcCb = 0; int dcCr = 0;
                uint uvW = width >> 1; uint uvH = height >> 1;
                float blk[64];
                uint cbPacked[8];

                [loop]
                for (uint mcuIdx = startMcu; mcuIdx < endMcu; mcuIdx++)
                {
                    uint mx = mcuIdx % mcusX;
                    uint my = mcuIdx / mcusX;

                    [loop]
                    for (uint b = 0; b < 4; b++)
                    {
                        uint comp = (b < 2) ? 0u : (b - 1u);
                        uint dcTbl = (b < 2) ? dcYBase : ((b == 2) ? dcCbBase : dcCrBase);
                        uint acTbl = (b < 2) ? acYBase : ((b == 2) ? acCbBase : acCrBase);
                        int pred = (b < 2) ? dcY : ((b == 2) ? dcCb : dcCr);
                        DecodeBlockFromBitstream(br, dcTbl, acTbl, comp, pred, blk);

                        if (b < 2)
                        {
                            dcY = pred;
                            WriteYBlock(blk, mx * 16 + b * 8, my * 8);
                        }
                        else if (b == 2)
                        {
                            dcCb = pred;
                            [loop]
                            for (uint r = 0; r < 4; r++)
                            {
                                uint packedLo = 0u;
                                uint packedHi = 0u;
                                [loop]
                                for (uint x = 0; x < 4; x++)
                                {
                                    float t0 = clamp(blk[(r * 2) * 8 + x] + 128.0f, 0.0f, 255.0f);
                                    float b0 = clamp(blk[(r * 2 + 1) * 8 + x] + 128.0f, 0.0f, 255.0f);
                                    packedLo |= ((uint)round(0.5f * (t0 + b0))) << (x * 8u);

                                    float t1 = clamp(blk[(r * 2) * 8 + (x + 4)] + 128.0f, 0.0f, 255.0f);
                                    float b1 = clamp(blk[(r * 2 + 1) * 8 + (x + 4)] + 128.0f, 0.0f, 255.0f);
                                    packedHi |= ((uint)round(0.5f * (t1 + b1))) << (x * 8u);
                                }
                                cbPacked[r * 2] = packedLo;
                                cbPacked[r * 2 + 1] = packedHi;
                            }
                        }
                        else
                        {
                            dcCr = pred;
                            uint cx = mx * 8;
                            uint cy = my * 4;
                            [loop]
                            for (uint r2 = 0; r2 < 4; r2++)
                            {
                                uint uy = cy + r2;
                                if (uy < uvH)
                                {
                                    [loop]
                                    for (uint x = 0; x < 8; x++)
                                    {
                                        uint ux = cx + x;
                                        if (ux < uvW)
                                        {
                                            uint word = cbPacked[r2 * 2 + (x >> 2)];
                                            float cbVal = ((word >> ((x & 3u) * 8u)) & 0xFFu) / 255.0f;
                                            float crTop = saturate((blk[(r2 * 2) * 8 + x] + 128.0f) / 255.0f);
                                            float crBot = saturate((blk[(r2 * 2 + 1) * 8 + x] + 128.0f) / 255.0f);
                                            outUV[uint2(ux, uy)] = float2(cbVal, 0.5f * (crTop + crBot));
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            [numthreads(64, 1, 1)]
            void RestartDecode444Main(uint3 dtid : SV_DispatchThreadID)
            {
                uint tid = dtid.x;
                if (tid >= intervalCount)
                    return;

                uint startMcu = tid * restartInterval;
                uint endMcu = min(startMcu + restartInterval, mcusX * mcusY);
                uint2 slice = intervals[tid];
                BitReader br = { slice.x, slice.x + slice.y, 0u, 0 };

                uint dcYBase = (packedTables & 0xFu) * 384u;
                uint acYBase = (4u + ((packedTables >> 4) & 0xFu)) * 384u;
                uint dcCbBase = ((packedTables >> 8) & 0xFu) * 384u;
                uint acCbBase = (4u + ((packedTables >> 12) & 0xFu)) * 384u;
                uint dcCrBase = ((packedTables >> 16) & 0xFu) * 384u;
                uint acCrBase = (4u + ((packedTables >> 20) & 0xFu)) * 384u;

                int dcY = 0; int dcCb = 0; int dcCr = 0;
                uint uvW = width >> 1; uint uvH = height >> 1;
                float blk[64];
                uint cbPacked[4];

                [loop]
                for (uint mcuIdx = startMcu; mcuIdx < endMcu; mcuIdx++)
                {
                    uint mx = mcuIdx % mcusX;
                    uint my = mcuIdx / mcusX;

                    [loop]
                    for (uint b = 0; b < 3; b++)
                    {
                        uint dcTbl = (b == 0) ? dcYBase : ((b == 1) ? dcCbBase : dcCrBase);
                        uint acTbl = (b == 0) ? acYBase : ((b == 1) ? acCbBase : acCrBase);
                        int pred = (b == 0) ? dcY : ((b == 1) ? dcCb : dcCr);
                        DecodeBlockFromBitstream(br, dcTbl, acTbl, b, pred, blk);

                        if (b == 0)
                        {
                            dcY = pred;
                            WriteYBlock(blk, mx * 8, my * 8);
                        }
                        else if (b == 1)
                        {
                            dcCb = pred;
                            [loop]
                            for (uint r = 0; r < 4; r++)
                            {
                                uint packedRow = 0u;
                                [loop]
                                for (uint c = 0; c < 4; c++)
                                {
                                    float s00 = clamp(blk[(r * 2) * 8 + (c * 2)] + 128.0f, 0.0f, 255.0f);
                                    float s01 = clamp(blk[(r * 2) * 8 + (c * 2 + 1)] + 128.0f, 0.0f, 255.0f);
                                    float s10 = clamp(blk[(r * 2 + 1) * 8 + (c * 2)] + 128.0f, 0.0f, 255.0f);
                                    float s11 = clamp(blk[(r * 2 + 1) * 8 + (c * 2 + 1)] + 128.0f, 0.0f, 255.0f);
                                    packedRow |= ((uint)round(0.25f * (s00 + s01 + s10 + s11))) << (c * 8u);
                                }
                                cbPacked[r] = packedRow;
                            }
                        }
                        else
                        {
                            dcCr = pred;
                            uint cx = mx * 4;
                            uint cy = my * 4;
                            [loop]
                            for (uint r2 = 0; r2 < 4; r2++)
                            {
                                uint uy = cy + r2;
                                if (uy < uvH)
                                {
                                    [loop]
                                    for (uint c2 = 0; c2 < 4; c2++)
                                    {
                                        uint ux = cx + c2;
                                        if (ux < uvW)
                                        {
                                            float cbVal = ((cbPacked[r2] >> (c2 * 8u)) & 0xFFu) / 255.0f;
                                            float s00 = saturate((blk[(r2 * 2) * 8 + (c2 * 2)] + 128.0f) / 255.0f);
                                            float s01 = saturate((blk[(r2 * 2) * 8 + (c2 * 2 + 1)] + 128.0f) / 255.0f);
                                            float s10 = saturate((blk[(r2 * 2 + 1) * 8 + (c2 * 2)] + 128.0f) / 255.0f);
                                            float s11 = saturate((blk[(r2 * 2 + 1) * 8 + (c2 * 2 + 1)] + 128.0f) / 255.0f);
                                            outUV[uint2(ux, uy)] = float2(cbVal, 0.25f * (s00 + s01 + s10 + s11));
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            """;

        public const string CopyRawNv12Source = """
            cbuffer CopyRawNv12Constants : register(b0)
            {
                uint Width;
                uint Height;
                uint RowStride;
                uint YPlaneBytes;
            };

            ByteAddressBuffer RawNv12 : register(t0);
            RWTexture2D<unorm float> outY : register(u0);
            RWTexture2D<unorm float2> outUV : register(u1);

            [numthreads(16, 8, 1)]
            void CopyRawNv12Main(uint3 dtid : SV_DispatchThreadID)
            {
                uint px = dtid.x * 4u;
                uint py = dtid.y * 2u;
                if (px >= Width || py >= Height)
                {
                    return;
                }

                uint y0 = RawNv12.Load(py * RowStride + px);
                outY[uint2(px, py)] = (y0 & 0xFFu) / 255.0f;
                if (px + 1u < Width) outY[uint2(px + 1u, py)] = ((y0 >> 8u) & 0xFFu) / 255.0f;
                if (px + 2u < Width) outY[uint2(px + 2u, py)] = ((y0 >> 16u) & 0xFFu) / 255.0f;
                if (px + 3u < Width) outY[uint2(px + 3u, py)] = ((y0 >> 24u) & 0xFFu) / 255.0f;

                if (py + 1u < Height)
                {
                    uint y1 = RawNv12.Load((py + 1u) * RowStride + px);
                    outY[uint2(px, py + 1u)] = (y1 & 0xFFu) / 255.0f;
                    if (px + 1u < Width) outY[uint2(px + 1u, py + 1u)] = ((y1 >> 8u) & 0xFFu) / 255.0f;
                    if (px + 2u < Width) outY[uint2(px + 2u, py + 1u)] = ((y1 >> 16u) & 0xFFu) / 255.0f;
                    if (px + 3u < Width) outY[uint2(px + 3u, py + 1u)] = ((y1 >> 24u) & 0xFFu) / 255.0f;
                }

                uint ux = dtid.x * 2u;
                uint uy = dtid.y;
                uint uvW = Width >> 1u;
                uint uvH = Height >> 1u;
                if (uy < uvH && ux < uvW)
                {
                    uint uv = RawNv12.Load(YPlaneBytes + uy * RowStride + px);
                    outUV[uint2(ux, uy)] = float2((uv & 0xFFu) / 255.0f, ((uv >> 8u) & 0xFFu) / 255.0f);
                    if (ux + 1u < uvW)
                    {
                        outUV[uint2(ux + 1u, uy)] = float2(((uv >> 16u) & 0xFFu) / 255.0f, ((uv >> 24u) & 0xFFu) / 255.0f);
                    }
                }
            }
            """;
    }
}
