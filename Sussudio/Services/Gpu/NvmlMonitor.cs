using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Sussudio.Services.Performance;

namespace Sussudio.Services.Gpu;

// Optional NVML telemetry snapshot. All values are nullable because the monitor
// is diagnostic-only and must gracefully degrade on non-NVIDIA systems.
public sealed record NvmlSnapshot(
    string? GpuName,
    uint? GpuUtilizationPercent,
    uint? GpuMemoryUtilizationPercent,
    uint? NvdecUtilizationPercent,
    uint? NvencUtilizationPercent,
    uint? PcieTxKBps,
    uint? PcieRxKBps,
    ulong? VramUsedBytes,
    ulong? VramTotalBytes,
    uint? GpuTemperatureC,
    uint? GpuPowerMilliwatts,
    uint? GpuClockMHz,
    uint? GpuMemClockMHz)
{
    public double? GpuPowerW => GpuPowerMilliwatts.HasValue ? GpuPowerMilliwatts.Value / 1000.0 : null;
    public double? PcieTxMBps => PcieTxKBps.HasValue ? PcieTxKBps.Value / 1024.0 : null;
    public double? PcieRxMBps => PcieRxKBps.HasValue ? PcieRxKBps.Value / 1024.0 : null;
    public ulong? VramUsedMB => VramUsedBytes.HasValue ? VramUsedBytes.Value / (1024 * 1024) : null;
    public ulong? VramTotalMB => VramTotalBytes.HasValue ? VramTotalBytes.Value / (1024 * 1024) : null;
}

/// <summary>
/// Who currently wants NVML values. The poll timer runs while any source is set and is parked when none is.
/// </summary>
[Flags]
public enum NvmlPollingDemand
{
    None = 0,

    /// <summary>The stats dock is showing the GPU rows.</summary>
    StatsDock = 1,

    /// <summary>The telemetry sensor supervisor: a measurement window is open, a frame trace runs, or the sensors knob is on.</summary>
    TelemetrySensors = 2,
}

// Polls NVIDIA GPU utilization/encoder/decoder counters for stats overlays and
// diagnostic sessions. Missing nvml.dll disables the feature without affecting
// capture, preview, or recording.
public sealed class NvmlMonitor : IDisposable
{
    private const int InitPending = 0;
    private const int InitAvailable = 1;
    private const int InitUnavailable = 2;

    private int _initState;
    private IntPtr _device;
    private string? _gpuName;
    private Timer? _pollTimer;
    private readonly int _pollIntervalMs;
    private readonly Task _initTask;
    private NvmlSnapshot? _latestSnapshot;
    private int _pollInProgress;
    private readonly object _demandGate = new();
    private NvmlPollingDemand _pollingDemand;
    private int _disposed;

    public NvmlMonitor(int pollIntervalMs = 1000)
    {
        _pollIntervalMs = Math.Max(250, pollIntervalMs);
        // Load nvml.dll and initialize NVML off the UI thread so MainWindow construction
        // does not pay ~60-90 ms of synchronous NVIDIA driver initialization.
        _initTask = Task.Run(InitializeNative);
    }

    private void InitializeNative()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            Volatile.Write(ref _initState, InitUnavailable);
            return;
        }

        var nvmlInitialized = false;
        try
        {
            if (!TryLoadNativeLibrary())
            {
                Logger.Log("NVML_MONITOR_INIT unavailable=true reason=nvml.dll_not_found");
                Volatile.Write(ref _initState, InitUnavailable);
                return;
            }

            var initResult = nvmlInit_v2();
            if (initResult != NVML_SUCCESS)
            {
                Logger.Log($"NVML_MONITOR_INIT unavailable=true reason=nvmlInit_failed code={initResult}");
                Volatile.Write(ref _initState, InitUnavailable);
                return;
            }

            nvmlInitialized = true;
            var getDeviceResult = nvmlDeviceGetHandleByIndex_v2(0, out var device);
            if (getDeviceResult != NVML_SUCCESS)
            {
                Logger.Log($"NVML_MONITOR_INIT unavailable=true reason=nvmlDeviceGetHandle_failed code={getDeviceResult}");
                nvmlShutdown();
                nvmlInitialized = false;
                Volatile.Write(ref _initState, InitUnavailable);
                return;
            }

            var gpuName = GetDeviceName(device);
            var disposedDuringInit = false;
            lock (_demandGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    disposedDuringInit = true;
                }
                else
                {
                    _device = device;
                    _gpuName = gpuName;
                    // Avoid polling synchronously during startup/GPU pipeline transitions.
                    // NVML driver calls can raise corrupted-state access violations that
                    // bypass managed catch blocks; keep polling serialized and delayed.
                    // The timer stays parked until SetPollingDemand(..., true) arrives.
                    _pollTimer = new Timer(Poll, null, Timeout.Infinite, Timeout.Infinite);
                    Volatile.Write(ref _initState, InitAvailable);
                    if (_pollingDemand != NvmlPollingDemand.None)
                    {
                        _pollTimer.Change(0, _pollIntervalMs);
                    }
                }
            }

            if (disposedDuringInit)
            {
                nvmlShutdown();
                Volatile.Write(ref _initState, InitUnavailable);
                return;
            }

            Logger.Log($"NVML_MONITOR_INIT available=true gpu='{gpuName}'");
        }
        catch (Exception ex)
        {
            if (nvmlInitialized)
            {
                try { nvmlShutdown(); }
                catch { /* best-effort cleanup after partial init failure */ }
            }

            Logger.Log($"NVML_MONITOR_INIT unavailable=true reason=exception type={ex.GetType().Name} msg={ex.Message}");
            Volatile.Write(ref _initState, InitUnavailable);
        }
    }

    public bool IsAvailable => Volatile.Read(ref _initState) == InitAvailable;

    public NvmlSnapshot? GetLatestSnapshot() => Volatile.Read(ref _latestSnapshot);

    /// <summary>The demand sources currently holding the poll timer running.</summary>
    public NvmlPollingDemand PollingDemand
    {
        get
        {
            lock (_demandGate)
            {
                return _pollingDemand;
            }
        }
    }

    /// <summary>
    /// Sets or clears one consumer's demand. Polling starts when the first source appears (the first poll runs
    /// immediately) and the timer is parked when the last one leaves, so neither the stats dock nor the telemetry
    /// sensors can stop the poll the other still needs. Returns true when this source's demand changed. Control plane
    /// only: the gate serializes the timer changes, so two sources toggling at once cannot leave the timer parked while
    /// demand is set.
    /// </summary>
    public bool SetPollingDemand(NvmlPollingDemand source, bool active)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _initState) == InitUnavailable)
        {
            return false;
        }

        NvmlPollingDemand next;
        lock (_demandGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _initState) == InitUnavailable)
            {
                return false;
            }

            var previous = _pollingDemand;
            next = active ? previous | source : previous & ~source;
            if (next == previous)
            {
                return false;
            }

            _pollingDemand = next;
            var wasPolling = previous != NvmlPollingDemand.None;
            var polling = next != NvmlPollingDemand.None;
            if (wasPolling != polling && _pollTimer != null)
            {
                try
                {
                    if (polling)
                    {
                        _pollTimer.Change(0, _pollIntervalMs);
                    }
                    else
                    {
                        _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Dispose won the race; nothing to schedule.
                    return false;
                }
            }
        }

        Logger.Log($"NVML_MONITOR_DEMAND sources={next} interval_ms={_pollIntervalMs}");
        return true;
    }

    private void Poll(object? state)
    {
        if (Volatile.Read(ref _initState) != InitAvailable || Volatile.Read(ref _disposed) != 0)
            return;

        if (Interlocked.Exchange(ref _pollInProgress, 1) != 0)
            return;

        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Exchange(ref _pollInProgress, 0);
            return;
        }

        try
        {
            uint? gpuUtil = null, memUtil = null;
            if (nvmlDeviceGetUtilizationRates(_device, out var utilization) == NVML_SUCCESS)
            {
                gpuUtil = utilization.gpu;
                memUtil = utilization.memory;
            }

            uint? nvdecUtil = null;
            if (nvmlDeviceGetDecoderUtilization(_device, out var decoderUtil, out _) == NVML_SUCCESS)
                nvdecUtil = decoderUtil;

            uint? nvencUtil = null;
            if (nvmlDeviceGetEncoderUtilization(_device, out var encoderUtil, out _) == NVML_SUCCESS)
                nvencUtil = encoderUtil;

            uint? pcieTx = null;
            if (nvmlDeviceGetPcieThroughput(_device, NVML_PCIE_UTIL_TX_BYTES, out var txKBps) == NVML_SUCCESS)
                pcieTx = txKBps;

            uint? pcieRx = null;
            if (nvmlDeviceGetPcieThroughput(_device, NVML_PCIE_UTIL_RX_BYTES, out var rxKBps) == NVML_SUCCESS)
                pcieRx = rxKBps;

            ulong? vramUsed = null, vramTotal = null;
            var memInfo = new NvmlMemory_v2 { version = NvmlMemory_v2.StructVersion };
            if (nvmlDeviceGetMemoryInfo_v2(_device, ref memInfo) == NVML_SUCCESS)
            {
                vramUsed = memInfo.used;
                vramTotal = memInfo.total;
            }

            uint? temp = null;
            if (nvmlDeviceGetTemperature(_device, NVML_TEMPERATURE_GPU, out var gpuTemp) == NVML_SUCCESS)
                temp = gpuTemp;

            uint? power = null;
            if (nvmlDeviceGetPowerUsage(_device, out var powerMilliwatts) == NVML_SUCCESS)
                power = powerMilliwatts;

            uint? gpuClock = null;
            if (nvmlDeviceGetClockInfo(_device, NVML_CLOCK_GRAPHICS, out var gfxClock) == NVML_SUCCESS)
                gpuClock = gfxClock;

            uint? memClock = null;
            if (nvmlDeviceGetClockInfo(_device, NVML_CLOCK_MEM, out var mClock) == NVML_SUCCESS)
                memClock = mClock;

            // One utilization sample per poll into the performance histograms, only for values NVML actually returned.
            if (gpuUtil is { } gpuUtilSample)
            {
                PerfMetrics.GpuNvmlGpuUtil.Record(gpuUtilSample);
            }

            if (nvencUtil is { } nvencUtilSample)
            {
                PerfMetrics.GpuNvmlEncoderUtil.Record(nvencUtilSample);
            }

            if (nvdecUtil is { } nvdecUtilSample)
            {
                PerfMetrics.GpuNvmlDecoderUtil.Record(nvdecUtilSample);
            }

            Volatile.Write(ref _latestSnapshot, new NvmlSnapshot(
                _gpuName, gpuUtil, memUtil, nvdecUtil, nvencUtil,
                pcieTx, pcieRx, vramUsed, vramTotal,
                temp, power, gpuClock, memClock));
        }
        catch (Exception ex)
        {
            Logger.Log($"NVML_MONITOR_POLL_FAIL type={ex.GetType().Name} msg={ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _pollInProgress, 0);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Wait briefly for background initialization to finish so nvmlShutdown never
        // races with an in-flight nvmlInit_v2 or device handle query.
        var initDrained = _initTask.Wait(TimeSpan.FromSeconds(2));

        Timer? timer;
        lock (_demandGate)
        {
            _pollingDemand = NvmlPollingDemand.None;
            timer = _pollTimer;
            _pollTimer = null;
        }

        var timerDrained = true;
        if (timer != null)
        {
            var waitHandle = new ManualResetEvent(false);
            var disposeWaitHandle = true;
            try
            {
                if (timer.Dispose(waitHandle))
                {
                    timerDrained = waitHandle.WaitOne(TimeSpan.FromSeconds(2));
                    // If the callback is still stuck in nvml.dll, leave the wait handle
                    // alive so the late timer completion can signal it without crashing.
                    disposeWaitHandle = timerDrained;
                }
            }
            finally
            {
                if (disposeWaitHandle)
                {
                    waitHandle.Dispose();
                }
            }
        }

        if (Volatile.Read(ref _initState) == InitAvailable)
        {
            if (initDrained && timerDrained && Volatile.Read(ref _pollInProgress) == 0)
            {
                nvmlShutdown();
            }
            else
            {
                // Calling nvmlShutdown while a Poll() or init driver call is still in flight can
                // trigger an uncatchable AccessViolationException in nvml.dll.
                Logger.Log("NVML_MONITOR_SHUTDOWN_SKIPPED reason=poll_in_flight");
            }
        }
    }

    private const uint NVML_SUCCESS = 0;
    private const uint NVML_PCIE_UTIL_TX_BYTES = 0;
    private const uint NVML_PCIE_UTIL_RX_BYTES = 1;
    private const uint NVML_TEMPERATURE_GPU = 0;
    private const uint NVML_CLOCK_GRAPHICS = 0;
    private const uint NVML_CLOCK_MEM = 2;

    private static bool TryLoadNativeLibrary()
        => NativeLibrary.TryLoad("nvml.dll", out _);

    private static unsafe string? GetDeviceName(IntPtr device)
    {
        var buffer = stackalloc byte[96];
        return nvmlDeviceGetName(device, buffer, 96) == NVML_SUCCESS
            ? Marshal.PtrToStringAnsi((IntPtr)buffer)
            : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint gpu;
        public uint memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory_v2
    {
        public uint version;
        public ulong total;
        public ulong reserved;
        public ulong free;
        public ulong used;

        public static uint StructVersion =>
            (uint)(Marshal.SizeOf<NvmlMemory_v2>() | (2 << 24));
    }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint nvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint nvmlDeviceGetDecoderUtilization(IntPtr device, out uint utilization, out uint samplingPeriodUs);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint nvmlDeviceGetEncoderUtilization(IntPtr device, out uint utilization, out uint samplingPeriodUs);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint nvmlDeviceGetPcieThroughput(IntPtr device, uint counter, out uint value);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint nvmlDeviceGetMemoryInfo_v2(IntPtr device, ref NvmlMemory_v2 memory);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint nvmlDeviceGetTemperature(IntPtr device, uint sensorType, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint nvmlDeviceGetPowerUsage(IntPtr device, out uint power);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint nvmlDeviceGetClockInfo(IntPtr device, uint clockType, out uint clock);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe uint nvmlDeviceGetName(IntPtr device, byte* name, uint length);
}
