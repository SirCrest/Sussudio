using System;
using System.Runtime.InteropServices;
using System.Threading;
using Sussudio.Services.Interop;

namespace Sussudio.Services.Audio;

internal enum EDataFlow
{
    eRender = 0,
    eCapture = 1,
    eAll = 2
}

internal enum ERole
{
    eConsole = 0,
    eMultimedia = 1,
    eCommunications = 2
}

internal enum WasapiSampleType
{
    Float32,
    Float64,
    Pcm16,
    Pcm24,
    Pcm32
}

internal readonly record struct WasapiAudioFormat(
    int SampleRate,
    int Channels,
    int ContainerBitsPerSample,
    int ValidBitsPerSample,
    int BlockAlign,
    uint ChannelMask,
    WasapiSampleType SampleType)
{
    public int BitsPerSample => ValidBitsPerSample;

    public int BytesPerSample => checked((ContainerBitsPerSample + 7) / 8);

    // Precomputed once per negotiated format so the per-sample PCM decode
    // (WasapiAudioCapture.ReadPcm) does not re-derive shift and scale per sample.
    public int PcmPaddingBits { get; } = ContainerBitsPerSample - ValidBitsPerSample;
    public double PcmInverseScale { get; } =
        ValidBitsPerSample is > 0 and < 64 ? 1.0 / (1L << (ValidBitsPerSample - 1)) : 0.0;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WAVEFORMATEX
{
    public ushort wFormatTag;
    public ushort nChannels;
    public uint nSamplesPerSec;
    public uint nAvgBytesPerSec;
    public ushort nBlockAlign;
    public ushort wBitsPerSample;
    public ushort cbSize;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WAVEFORMATEXTENSIBLE
{
    public WAVEFORMATEX Format;
    public ushort wValidBitsPerSample;
    public uint dwChannelMask;
    public Guid SubFormat;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PROPERTYKEY
{
    public Guid fmtid;
    public uint pid;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PropVariant : IDisposable
{
    private const ushort VT_LPWSTR = 31;

    public ushort vt;
    private ushort wReserved1;
    private ushort wReserved2;
    private ushort wReserved3;
    public IntPtr pValue;
    private IntPtr pValueReserved;

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    public string? GetString()
    {
        if (vt == VT_LPWSTR && pValue != IntPtr.Zero)
        {
            return Marshal.PtrToStringUni(pValue);
        }

        return null;
    }

    public void Dispose()
    {
        _ = PropVariantClear(ref this);
    }
}

[ComImport]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    [PreserveSig]
    int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);

    [PreserveSig]
    int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice endpoint);

    [PreserveSig]
    int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice endpoint);

    [PreserveSig]
    int RegisterEndpointNotificationCallback(IMMNotificationClient client);

    [PreserveSig]
    int UnregisterEndpointNotificationCallback(IMMNotificationClient client);
}

[ComImport]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig]
    int Activate(
        ref Guid iid,
        uint clsCtx,
        IntPtr activationParams,
        [MarshalAs(UnmanagedType.IUnknown)] out object interfacePointer);

    [PreserveSig]
    int OpenPropertyStore(uint access, out IPropertyStore properties);

    [PreserveSig]
    int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

    [PreserveSig]
    int GetState(out int state);
}

[ComImport]
[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceCollection
{
    [PreserveSig]
    int GetCount(out uint count);

    [PreserveSig]
    int Item(uint index, out IMMDevice device);
}

[ComImport]
[Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPropertyStore
{
    [PreserveSig]
    int GetCount(out uint cProps);

    [PreserveSig]
    int GetAt(uint iProp, out PROPERTYKEY pkey);

    [PreserveSig]
    int GetValue(ref PROPERTYKEY key, out PropVariant pv);

    [PreserveSig]
    int SetValue(ref PROPERTYKEY key, ref PropVariant propvar);

    [PreserveSig]
    int Commit();
}

[ComImport]
[Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMNotificationClient
{
    [PreserveSig]
    int OnDeviceStateChanged(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceId,
        uint newState);

    [PreserveSig]
    int OnDeviceAdded(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceId);

    [PreserveSig]
    int OnDeviceRemoved(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceId);

    [PreserveSig]
    int OnDefaultDeviceChanged(
        EDataFlow flow,
        ERole role,
        [MarshalAs(UnmanagedType.LPWStr)] string? defaultDeviceId);

    [PreserveSig]
    int OnPropertyValueChanged(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceId,
        PROPERTYKEY key);
}

[ComImport]
[Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    [PreserveSig]
    int Initialize(
        int shareMode,
        uint streamFlags,
        long bufferDuration,
        long periodicity,
        IntPtr format,
        IntPtr audioSessionGuid);

    [PreserveSig]
    int GetBufferSize(out uint bufferFrameCount);

    [PreserveSig]
    int GetStreamLatency(out long latency);

    [PreserveSig]
    int GetCurrentPadding(out uint paddingFrameCount);

    [PreserveSig]
    int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);

    [PreserveSig]
    int GetMixFormat(out IntPtr format);

    [PreserveSig]
    int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

    [PreserveSig]
    int Start();

    [PreserveSig]
    int Stop();

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int SetEventHandle(IntPtr eventHandle);

    [PreserveSig]
    int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

// Native vtable: IUnknown (3), IAudioClient (12), IAudioClient2 (3), IAudioClient3 (3).
// Built-in [ComImport] interop does not inherit vtable slots from a managed base
// interface (only source-generated COM does), so every base method must be
// redeclared here, in native order, ahead of the methods this interface adds.
// The C# base-interface list only makes the RCW castable to IAudioClient.
// Before this declaration carried the three IAudioClient2 slots, the three
// IAudioClient3 methods were bound to IAudioClient2's positions, so the
// low-latency shared-mode path failed and fell back to legacy Initialize.
[ComImport]
[Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient3 : IAudioClient
{
    // IAudioClient slots 3-14, redeclared for vtable position.
    [PreserveSig]
    new int Initialize(
        int shareMode,
        uint streamFlags,
        long bufferDuration,
        long periodicity,
        IntPtr format,
        IntPtr audioSessionGuid);

    [PreserveSig]
    new int GetBufferSize(out uint bufferFrameCount);

    [PreserveSig]
    new int GetStreamLatency(out long latency);

    [PreserveSig]
    new int GetCurrentPadding(out uint paddingFrameCount);

    [PreserveSig]
    new int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);

    [PreserveSig]
    new int GetMixFormat(out IntPtr format);

    [PreserveSig]
    new int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);

    [PreserveSig]
    new int Start();

    [PreserveSig]
    new int Stop();

    [PreserveSig]
    new int Reset();

    [PreserveSig]
    new int SetEventHandle(IntPtr eventHandle);

    [PreserveSig]
    new int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);

    // IAudioClient2 slots 15-17. Never called; declared for vtable position only.
    [PreserveSig]
    int IsOffloadCapable(int category, out int offloadCapable);

    [PreserveSig]
    int SetClientProperties(IntPtr properties);

    [PreserveSig]
    int GetBufferSizeLimits(
        IntPtr format,
        int eventDriven,
        out long minBufferDuration,
        out long maxBufferDuration);

    // IAudioClient3 slots 18-20.
    [PreserveSig]
    int GetSharedModeEnginePeriod(
        IntPtr format,
        out uint defaultPeriodInFrames,
        out uint fundamentalPeriodInFrames,
        out uint minPeriodInFrames,
        out uint maxPeriodInFrames);

    [PreserveSig]
    int GetCurrentSharedModeEnginePeriod(out IntPtr format, out uint currentPeriodInFrames);

    [PreserveSig]
    int InitializeSharedAudioStream(
        uint streamFlags,
        uint periodInFrames,
        IntPtr format,
        IntPtr audioSessionGuid);
}

[ComImport]
[Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    [PreserveSig]
    int GetBuffer(
        out IntPtr data,
        out uint numFramesAvailable,
        out uint flags,
        out ulong devicePosition,
        out ulong qpcPosition);

    [PreserveSig]
    int ReleaseBuffer(uint numFramesRead);

    [PreserveSig]
    int GetNextPacketSize(out uint numFramesInNextPacket);
}

[ComImport]
[Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioRenderClient
{
    [PreserveSig]
    int GetBuffer(uint numFramesRequested, out IntPtr data);

    [PreserveSig]
    int ReleaseBuffer(uint numFramesWritten, uint flags);
}

[ComImport]
[Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioEndpointVolume
{
    [PreserveSig]
    int RegisterControlChangeNotify(IntPtr pNotify);

    [PreserveSig]
    int UnregisterControlChangeNotify(IntPtr pNotify);

    [PreserveSig]
    int GetChannelCount(out uint pnChannelCount);

    [PreserveSig]
    int SetMasterVolumeLevel(float fLevelDB, Guid pguidEventContext);

    [PreserveSig]
    int SetMasterVolumeLevelScalar(float fLevel, Guid pguidEventContext);

    [PreserveSig]
    int GetMasterVolumeLevel(out float pfLevelDB);

    [PreserveSig]
    int GetMasterVolumeLevelScalar(out float pfLevel);

    [PreserveSig]
    int SetChannelVolumeLevel(uint nChannel, float fLevelDB, Guid pguidEventContext);

    [PreserveSig]
    int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, Guid pguidEventContext);

    [PreserveSig]
    int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);

    [PreserveSig]
    int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);

    [PreserveSig]
    int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, Guid pguidEventContext);

    [PreserveSig]
    int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);

    [PreserveSig]
    int GetVolumeStepInfo(out uint pnStep, out uint pnStepCount);

    [PreserveSig]
    int VolumeStepUp(Guid pguidEventContext);

    [PreserveSig]
    int VolumeStepDown(Guid pguidEventContext);

    [PreserveSig]
    int QueryHardwareSupport(out uint pdwHardwareSupportMask);

    [PreserveSig]
    int GetVolumeRange(out float pflVolumeMindB, out float pflVolumeMaxdB, out float pflVolumeIncrementdB);
}

// Minimal WASAPI/Core Audio interop surface used by capture, playback, and
// device watching. Keeping the COM declarations centralized avoids subtle ABI
// drift between the low-latency audio feature blocks.
internal static class WasapiComInterop
{
    internal const uint CLSCTX_ALL = 0x17;
    internal const uint DEVICE_STATE_ACTIVE = 0x00000001;
    internal const uint STGM_READ = 0;
    internal const int AUDCLNT_SHAREMODE_SHARED = 0;
    internal const int AUDCLNT_SHAREMODE_EXCLUSIVE = 1;
    internal const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    internal const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    internal const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    internal const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    internal const uint AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY = 0x00000001;
    internal const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
    internal const uint AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR = 0x00000004;

    internal const int WAVE_FORMAT_PCM = 0x0001;
    internal const int WAVE_FORMAT_IEEE_FLOAT = 0x0003;
    internal const int WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    internal const int S_OK = 0;
    internal const int S_FALSE = 1;

    internal static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    internal static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    internal static readonly Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    internal static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    internal static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");
    internal static readonly PROPERTYKEY PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 14
    };

    [DllImport("ole32.dll")]
    internal static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object ppv);

    [DllImport("ole32.dll")]
    internal static extern void CoTaskMemFree(IntPtr ptr);

    internal const uint WaitObject0 = 0;
    internal const uint WaitTimeout = 0x00000102;

    [DllImport("kernel32.dll")]
    internal static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    internal static void ThrowIfFailed(int hr, string operation)
    {
        if (hr >= 0)
        {
            return;
        }

        throw new COMException($"{operation} failed with HRESULT 0x{hr:X8}.", hr);
    }

    internal static void ReleaseComObject<T>(ref T? comObject)
        where T : class
        => ComObjectReleaser.ReleaseComObject(ref comObject, "WasapiComInterop.ReleaseComObject<T>");

    internal static void ReleaseComObjectSafe(object? obj)
        => ComObjectReleaser.ReleaseComObjectSafe(obj, $"{nameof(WasapiComInterop)}.{nameof(ReleaseComObjectSafe)}");


    internal static IntPtr AllocFloatStereo48kFormat()
    {
        var format = new WAVEFORMATEXTENSIBLE
        {
            Format = new WAVEFORMATEX
            {
                wFormatTag = WAVE_FORMAT_EXTENSIBLE,
                nChannels = 2,
                nSamplesPerSec = 48_000,
                nAvgBytesPerSec = 48_000 * 2 * 4,
                nBlockAlign = 8,
                wBitsPerSample = 32,
                cbSize = (ushort)(Marshal.SizeOf<WAVEFORMATEXTENSIBLE>() - Marshal.SizeOf<WAVEFORMATEX>())
            },
            wValidBitsPerSample = 32,
            dwChannelMask = 0x3,
            SubFormat = KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
        };

        var ptr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WAVEFORMATEXTENSIBLE>());
        Marshal.StructureToPtr(format, ptr, false);
        return ptr;
    }

    internal static WasapiAudioFormat ReadAudioFormat(IntPtr formatPtr)
    {
        if (formatPtr == IntPtr.Zero)
        {
            throw new InvalidOperationException("WASAPI format pointer is null.");
        }

        var wave = Marshal.PtrToStructure<WAVEFORMATEX>(formatPtr);
        var formatTag = wave.wFormatTag;
        var channels = wave.nChannels;
        var sampleRate = wave.nSamplesPerSec;
        var containerBitsPerSample = wave.wBitsPerSample;
        var validBitsPerSample = containerBitsPerSample;
        var blockAlign = wave.nBlockAlign;
        var channelMask = 0u;
        var subFormat = Guid.Empty;

        if (formatTag == WAVE_FORMAT_EXTENSIBLE && wave.cbSize >= 22)
        {
            var extensible = Marshal.PtrToStructure<WAVEFORMATEXTENSIBLE>(formatPtr);
            subFormat = extensible.SubFormat;
            validBitsPerSample = extensible.wValidBitsPerSample == 0
                ? extensible.Format.wBitsPerSample
                : extensible.wValidBitsPerSample;
            containerBitsPerSample = extensible.Format.wBitsPerSample;
            blockAlign = extensible.Format.nBlockAlign;
            channelMask = extensible.dwChannelMask;
        }

        var sampleType = ResolveSampleType(formatTag, subFormat, validBitsPerSample);
        if (channels <= 0)
        {
            throw new InvalidOperationException("WASAPI format has invalid channel count.");
        }

        if (channels > 32)
        {
            throw new InvalidOperationException($"Unsupported WASAPI channel count: {channels}.");
        }

        if (sampleRate < 8_000 || sampleRate > 384_000)
        {
            throw new InvalidOperationException($"Unsupported WASAPI sample rate: {sampleRate}.");
        }

        var containerBytesPerSample = (containerBitsPerSample + 7) / 8;
        if (containerBytesPerSample <= 0 ||
            validBitsPerSample <= 0 ||
            validBitsPerSample > containerBitsPerSample)
        {
            throw new InvalidOperationException(
                $"WASAPI format has invalid sample width: container={containerBitsPerSample}, valid={validBitsPerSample}.");
        }

        ValidateSampleLayout(sampleType, containerBitsPerSample, validBitsPerSample);

        var expectedBlockAlign = checked(channels * containerBytesPerSample);
        if (blockAlign != expectedBlockAlign)
        {
            throw new InvalidOperationException(
                $"WASAPI format has invalid block alignment: {blockAlign} (expected {expectedBlockAlign}).");
        }

        var expectedAverageBytesPerSecond = checked((long)sampleRate * blockAlign);
        if (wave.nAvgBytesPerSec != expectedAverageBytesPerSecond)
        {
            throw new InvalidOperationException(
                $"WASAPI format has inconsistent average byte rate: {wave.nAvgBytesPerSec} (expected {expectedAverageBytesPerSecond}).");
        }

        if (channelMask != 0)
        {
            if (CountSetBits(channelMask) != channels)
            {
                throw new InvalidOperationException(
                    $"WASAPI channel mask 0x{channelMask:X8} does not describe {channels} channels.");
            }

            if (channels > 1 && (channelMask & 0x3u) != 0x3u)
            {
                throw new InvalidOperationException(
                    $"WASAPI multichannel mask 0x{channelMask:X8} has no front-left/front-right pair.");
            }
        }

        return new WasapiAudioFormat(
            (int)sampleRate,
            channels,
            containerBitsPerSample,
            validBitsPerSample,
            blockAlign,
            channelMask,
            sampleType);
    }

    private static void ValidateSampleLayout(
        WasapiSampleType sampleType,
        int containerBitsPerSample,
        int validBitsPerSample)
    {
        var supported = sampleType switch
        {
            WasapiSampleType.Float32 => containerBitsPerSample == 32 && validBitsPerSample == 32,
            WasapiSampleType.Float64 => containerBitsPerSample == 64 && validBitsPerSample == 64,
            WasapiSampleType.Pcm16 => containerBitsPerSample == 16 && validBitsPerSample == 16,
            WasapiSampleType.Pcm24 =>
                validBitsPerSample == 24 &&
                (containerBitsPerSample == 24 || containerBitsPerSample == 32),
            WasapiSampleType.Pcm32 => containerBitsPerSample == 32 && validBitsPerSample == 32,
            _ => false
        };

        if (!supported)
        {
            throw new InvalidOperationException(
                $"Unsupported WASAPI sample layout: type={sampleType}, container={containerBitsPerSample}, valid={validBitsPerSample}.");
        }
    }

    private static int CountSetBits(uint value)
    {
        var count = 0;
        while (value != 0)
        {
            value &= value - 1;
            count++;
        }

        return count;
    }

    private static WasapiSampleType ResolveSampleType(int formatTag, Guid subFormat, int bitsPerSample)
    {
        if (formatTag == WAVE_FORMAT_IEEE_FLOAT ||
            (formatTag == WAVE_FORMAT_EXTENSIBLE && subFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT))
        {
            return bitsPerSample switch
            {
                32 => WasapiSampleType.Float32,
                64 => WasapiSampleType.Float64,
                _ => throw new InvalidOperationException($"Unsupported floating-point bit depth: {bitsPerSample}.")
            };
        }

        if (formatTag == WAVE_FORMAT_PCM ||
            (formatTag == WAVE_FORMAT_EXTENSIBLE && subFormat == KSDATAFORMAT_SUBTYPE_PCM))
        {
            return bitsPerSample switch
            {
                16 => WasapiSampleType.Pcm16,
                24 => WasapiSampleType.Pcm24,
                32 => WasapiSampleType.Pcm32,
                _ => throw new InvalidOperationException($"Unsupported PCM bit depth: {bitsPerSample}.")
            };
        }

        throw new InvalidOperationException(
            $"Unsupported WASAPI sample format: formatTag=0x{formatTag:X4}, subFormat={subFormat}, bits={bitsPerSample}.");
    }

    internal static IMMDeviceEnumerator CreateDeviceEnumerator()
    {
        var clsid = CLSID_MMDeviceEnumerator;
        var iid = typeof(IMMDeviceEnumerator).GUID;
        var hr = CoCreateInstance(
            ref clsid,
            IntPtr.Zero,
            CLSCTX_ALL,
            ref iid,
            out var obj);
        ThrowIfFailed(hr, "CoCreateInstance(MMDeviceEnumerator)");
        return (IMMDeviceEnumerator)obj;
    }

    internal static float GetEndpointVolume(string deviceId)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            enumerator = CreateDeviceEnumerator();
            var hr = enumerator.GetDevice(deviceId, out device);
            if (hr < 0 || device == null)
            {
                return 1.0f;
            }

            var iid = typeof(IAudioEndpointVolume).GUID;
            hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj);
            if (hr < 0 || obj is not IAudioEndpointVolume volume)
            {
                if (obj != null) ReleaseComObjectSafe(obj);
                return 1.0f;
            }

            try
            {
                hr = volume.GetMasterVolumeLevelScalar(out var level);
                return hr >= 0 ? Math.Clamp(level, 0f, 1f) : 1.0f;
            }
            finally
            {
                ReleaseComObjectSafe(obj);
            }
        }
        finally
        {
            ReleaseComObject(ref device);
            ReleaseComObject(ref enumerator);
        }
    }

    internal static void SetEndpointVolume(string deviceId, float level)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        try
        {
            enumerator = CreateDeviceEnumerator();
            var hr = enumerator.GetDevice(deviceId, out device);
            if (hr < 0 || device == null)
            {
                return;
            }

            var iid = typeof(IAudioEndpointVolume).GUID;
            hr = device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj);
            if (hr < 0 || obj is not IAudioEndpointVolume volume)
            {
                if (obj != null) ReleaseComObjectSafe(obj);
                return;
            }

            try
            {
                _ = volume.SetMasterVolumeLevelScalar(Math.Clamp(level, 0f, 1f), Guid.Empty);
            }
            finally
            {
                ReleaseComObjectSafe(obj);
            }
        }
        finally
        {
            ReleaseComObject(ref device);
            ReleaseComObject(ref enumerator);
        }
    }

    internal static IAudioClient ActivateAudioClient(IMMDevice device, out IAudioClient3? audioClient3)
    {
        var iidAudioClient3 = typeof(IAudioClient3).GUID;
        var hr = device.Activate(ref iidAudioClient3, CLSCTX_ALL, IntPtr.Zero, out var client3Object);
        if (hr >= 0 && client3Object is IAudioClient3 client3)
        {
            audioClient3 = client3;
            return client3;
        }

        ReleaseComObjectSafe(client3Object);

        var iidAudioClient = typeof(IAudioClient).GUID;
        ThrowIfFailed(
            device.Activate(ref iidAudioClient, CLSCTX_ALL, IntPtr.Zero, out var clientObject),
            "IMMDevice.Activate(IAudioClient)");
        audioClient3 = clientObject as IAudioClient3;
        return (IAudioClient)clientObject;
    }

    // MMCSS class for the WASAPI capture and render workers. The video threads
    // register as "Capture"/"Playback"; audio workers use the audio class so
    // the scheduler treats them as the audio engine's own clients.
    internal const string AudioMmcssTask = "Pro Audio";
    internal const int AudioMmcssPriority = 1;

    // Low-latency shared mode: request the engine's minimum period first (about
    // 2.7 ms on typical HD Audio versus the 10 ms default), fall back to the
    // default period, and let the caller fall back to legacy Initialize when
    // both fail. Every outcome is logged because the periods are otherwise
    // invisible and decide the audio path's latency floor.
    internal static bool TryInitializeSharedStreamWithAudioClient3(
        IAudioClient3? audioClient3,
        IntPtr format,
        uint extraStreamFlags = 0,
        string streamLabel = "stream")
    {
        if (audioClient3 == null)
        {
            Logger.Log($"WASAPI_CLIENT3_UNAVAILABLE stream={streamLabel}");
            return false;
        }

        var hr = audioClient3.GetSharedModeEnginePeriod(
            format,
            out var defaultPeriodInFrames,
            out var fundamentalPeriodInFrames,
            out var minPeriodInFrames,
            out var maxPeriodInFrames);
        if (hr < 0)
        {
            Logger.Log($"WASAPI_CLIENT3_PERIOD_QUERY_FAILED stream={streamLabel} hr=0x{hr:X8}");
            return false;
        }

        var streamFlags = AUDCLNT_STREAMFLAGS_EVENTCALLBACK | extraStreamFlags;
        var requestedPeriodInFrames = minPeriodInFrames > 0 ? minPeriodInFrames : defaultPeriodInFrames;
        var periodMode = requestedPeriodInFrames == defaultPeriodInFrames ? "default" : "minimum";
        hr = audioClient3.InitializeSharedAudioStream(streamFlags, requestedPeriodInFrames, format, IntPtr.Zero);
        if (hr < 0 && requestedPeriodInFrames != defaultPeriodInFrames)
        {
            Logger.Log(
                $"WASAPI_CLIENT3_MIN_PERIOD_REJECTED stream={streamLabel} hr=0x{hr:X8} " +
                $"requested_frames={requestedPeriodInFrames} retrying_default_frames={defaultPeriodInFrames}");
            requestedPeriodInFrames = defaultPeriodInFrames;
            periodMode = "default";
            hr = audioClient3.InitializeSharedAudioStream(streamFlags, requestedPeriodInFrames, format, IntPtr.Zero);
        }

        var sampleRate = ReadAudioFormat(format).SampleRate;
        var periodMs = sampleRate > 0 ? requestedPeriodInFrames * 1000.0 / sampleRate : 0.0;
        Logger.Log(
            $"WASAPI_CLIENT3_INIT stream={streamLabel} hr=0x{hr:X8} period_mode={periodMode} " +
            $"period_frames={requestedPeriodInFrames} period_ms={periodMs:F2} " +
            $"default_frames={defaultPeriodInFrames} fundamental_frames={fundamentalPeriodInFrames} " +
            $"min_frames={minPeriodInFrames} max_frames={maxPeriodInFrames}");
        return hr >= 0;
    }
}

// Debounced Core Audio endpoint watcher. It tells the view model when audio
// devices changed without forcing a refresh for every low-level notification.
internal sealed class AudioDeviceWatcher : IMMNotificationClient, IDisposable
{
    private const int DebounceMs = 500;

    private readonly object _registrationLock = new();
    private IMMDeviceEnumerator? _enumerator;
    private Timer? _debounceTimer;
    private int _disposed;

    public event Action? DevicesChanged;

    public AudioDeviceWatcher()
    {
        // Register Core Audio endpoint notifications off the UI thread so MainWindow
        // construction does not block on synchronous COM CoCreateInstance/RPC calls.
        ThreadPool.QueueUserWorkItem(static state => ((AudioDeviceWatcher)state!).RegisterOnBackgroundThread(), this);
    }

    private void RegisterOnBackgroundThread()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = WasapiComInterop.CreateDeviceEnumerator();
            WasapiComInterop.ThrowIfFailed(
                enumerator.RegisterEndpointNotificationCallback(this),
                "IMMDeviceEnumerator.RegisterEndpointNotificationCallback");

            var disposedBeforeStore = false;
            lock (_registrationLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    disposedBeforeStore = true;
                }
                else
                {
                    _enumerator = enumerator;
                    enumerator = null;
                }
            }

            if (disposedBeforeStore)
            {
                UnregisterAndRelease(ref enumerator);
                return;
            }

            Logger.Log("AudioDeviceWatcher: registered for endpoint notifications.");
        }
        catch (Exception ex)
        {
            Logger.Log($"AudioDeviceWatcher: failed to register - {ex.Message}");
            WasapiComInterop.ReleaseComObject(ref enumerator);
        }
    }

    private void UnregisterAndRelease(ref IMMDeviceEnumerator? enumerator)
    {
        if (enumerator == null)
        {
            return;
        }

        try
        {
            enumerator.UnregisterEndpointNotificationCallback(this);
        }
        catch (Exception ex)
        {
            Logger.Log($"AudioDeviceWatcher: unregister warning - {ex.Message}");
        }

        WasapiComInterop.ReleaseComObject(ref enumerator);
    }

    private void ScheduleNotification()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var newTimer = new Timer(_ =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                DevicesChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Log($"AudioDeviceWatcher: callback error - {ex.Message}");
            }
        }, null, DebounceMs, Timeout.Infinite);
        Interlocked.Exchange(ref _debounceTimer, newTimer)?.Dispose();
    }

    int IMMNotificationClient.OnDeviceStateChanged(string deviceId, uint newState)
    {
        Logger.Log($"AudioDeviceWatcher: device state changed - {deviceId} -> 0x{newState:X}");
        ScheduleNotification();
        return 0;
    }

    int IMMNotificationClient.OnDeviceAdded(string deviceId)
    {
        Logger.Log($"AudioDeviceWatcher: device added - {deviceId}");
        ScheduleNotification();
        return 0;
    }

    int IMMNotificationClient.OnDeviceRemoved(string deviceId)
    {
        Logger.Log($"AudioDeviceWatcher: device removed - {deviceId}");
        ScheduleNotification();
        return 0;
    }

    int IMMNotificationClient.OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? defaultDeviceId)
    {
        return 0; // Not relevant for our use case.
    }

    int IMMNotificationClient.OnPropertyValueChanged(string deviceId, PROPERTYKEY key)
    {
        return 0; // Not relevant for our use case.
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _debounceTimer, null)?.Dispose();

        IMMDeviceEnumerator? enumerator;
        lock (_registrationLock)
        {
            enumerator = _enumerator;
            _enumerator = null;
        }

        UnregisterAndRelease(ref enumerator);
        Logger.Log("AudioDeviceWatcher: disposed.");
    }
}
