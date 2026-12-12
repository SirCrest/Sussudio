using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Sussudio.Models;
using Sussudio.Services.Contracts;
using AviInfoFrameInfo = Sussudio.Services.Telemetry.NativeXuAtProtocol.AviInfoFrameInfo;
using HdrMetadataInfo = Sussudio.Services.Telemetry.NativeXuAtProtocol.HdrMetadataInfo;
using Sussudio.Services.NativeXu;

namespace Sussudio.Services.Telemetry;

// Null-object telemetry provider used when source telemetry is unavailable or
// intentionally disabled.
public sealed class DisabledSourceSignalTelemetryProvider : ISourceSignalTelemetryProvider
{
    public Task<SourceSignalTelemetrySnapshot> ReadAsync(
        CaptureDevice? device,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(SourceSignalTelemetrySnapshot.CreateUnavailable("telemetry-provider-disabled"));
    }
}

public sealed class NativeXuAtCommandProvider : ISourceSignalTelemetryProvider
{
    private static readonly Guid XuGuid = NativeXuDeviceSupport.ExtensionUnitGuid;

    private const int AtPayloadSelector = 1;
    private const int AtTriggerSelector = 2;
    private const int MaxAtResponseFrameSize = 0x200;

    private const int CmdSetAdcOnOff = 0x08;
    private const int CmdSetDacHpOnOff = 0x09;
    private const int CmdSetAdcVolumeGain = 0x0A;
    private const int CmdCableConnect = 0x36;
    private const int CmdVideoStable = 0x38;
    private const int CmdVic = 0x3C;
    private const int CmdSystemInfo = 0x23;
    private const int CmdHdrMetadata = 0x65;
    private const int CmdVfreq = 0x86;
    private const int CmdSetHdr2Sdr = 0x1F;
    private const int CmdSetInputSource = 0x34;
    private const int CmdAdcVolumeGain = 0x0B;
    private const int CmdUacVolumeGain = 0x11;
    private const int CmdUacOut2MixerSource = 0x27;
    private const int CmdDacHpMixerSource = 0x29;
    private const int CmdUacOut1Mute = 0x2D;
    private const int CmdUacOut2Mute = 0x2F;
    private const int CmdDacHpMute = 0x31;
    private const int CmdHdr2Sdr = 0x90;
    private const int CmdAviInfoFrame = 0x92;
    private const int CmdAudioFormat = 0x04;
    private const int CmdAudioSamplingRate = 0x06;
    private const int CmdInputSource = 0x35;
    private const int CmdTxEdidValid = 0x43;
    private const int CmdRawTiming = 0x37;
    private const int CmdUsbHostProtocol = 0x40;
    private const int CmdTxHpdStatus = 0x41;
    private const int CmdTxVrr = 0x42;
    private const int CmdUvcOutputTiming = 0x44;
    private const int CmdUvcVideoFormat = 0x45;
    private const int CmdUvcErrStatus = 0x46;
    private const int CmdHdcpMode = 0x72;
    private const int CmdAdcOnOff = 0x74;
    private const int CmdDacHpOnOff = 0x75;
    private const int CmdHdr2SdrExtended = 0x76;
    private const int CmdCustomerVersion = 0x77;
    private const int CmdRescueVersion = 0x78;
    private const int CmdVtem = 0x7D;
    private const int CmdFlashSetCustomerProprietary = 0x51;
    private const int CmdFlashGetCustomerProprietary = 0x52;
    private const int CmdGpioSetParam = 0x5B;
    private const int CmdI2cWrite = 0x1C;
    private const int CmdI2cRead = 0x1B;
    private const int I2cSelector = 4;
    private const int I2cPayloadSize = 525;
    private const int CmdHdcpVersion = 0x7E;
    private const int CmdSetLedLight = 0x84;
    private const int CmdSetHpOutGain = 0x66;
    private const int CmdHpOutGain = 0x67;
    private const int CmdRxTxHdcpVersion = 0x8A;
    private const int CmdUsbCdcOnOff = 0x8B;
    private const int CmdUsbLinkState = 0x8C;
    private const int CmdUsbForceSpeed = 0x8D;
    private const int CmdColorRangeSetting = 0x91;
    private const int CmdBitError = 0x93;
    private const int CmdHdr2SdrColorParam = 0x9B;

    private const long StartupPrewarmMaxAgeMs = 5_000;
    private static int _startupPrewarmStarted;
    private static Task<StartupPrewarmEntry?>? _startupPrewarmTask;
    private readonly bool _allowStartupPrewarmAdoption;

    private sealed record StartupPrewarmEntry(
        string DeviceId,
        string InterfacePath,
        int? NodeId,
        NativeXuSnapshotCommandResults Cache,
        SourceSignalTelemetrySnapshot Snapshot,
        long CompletedTickMs);

    public NativeXuAtCommandProvider()
        : this(allowStartupPrewarmAdoption: true)
    {
    }

    private NativeXuAtCommandProvider(bool allowStartupPrewarmAdoption)
    {
        _allowStartupPrewarmAdoption = allowStartupPrewarmAdoption;
    }

    internal static void BeginStartupPrewarm(CaptureDevice? device, Action<string>? onCompleted = null)
    {
        if (device == null ||
            string.IsNullOrWhiteSpace(device.Id) ||
            string.IsNullOrWhiteSpace(device.NativeXuInterfacePath) ||
            !NativeXuDeviceSupport.TryGetSupported4kXIds(device, out _, out _))
        {
            return;
        }

        if (Interlocked.Exchange(ref _startupPrewarmStarted, 1) != 0)
        {
            return;
        }

        var prewarmDevice = new CaptureDevice
        {
            Id = device.Id,
            Name = device.Name,
            NativeXuInterfacePath = device.NativeXuInterfacePath
        };
        _startupPrewarmTask = Task.Run(() => RunStartupPrewarmAsync(prewarmDevice, onCompleted));
    }

    private static async Task<StartupPrewarmEntry?> RunStartupPrewarmAsync(
        CaptureDevice device,
        Action<string>? onCompleted)
    {
        try
        {
            var provider = new NativeXuAtCommandProvider(allowStartupPrewarmAdoption: false);
            var snapshot = await provider.ReadAsync(device, CancellationToken.None).ConfigureAwait(false);
            var availabilityDetail = $"availability={snapshot.Availability}";
            Logger.Log($"NATIVEXU_PREWARM_DONE {availabilityDetail}");
            onCompleted?.Invoke(availabilityDetail);

            var hasSignalCache = provider._hasInitialSignalRead &&
                provider._rollingInterfacePath != null &&
                provider._rollingNodeId.HasValue;
            var summary = snapshot.DiagnosticSummary ?? string.Empty;
            var isTerminalSignalState = snapshot.Availability == SourceTelemetryAvailability.Unavailable &&
                (summary.StartsWith("nativexu-no-cable", StringComparison.Ordinal) ||
                 summary.StartsWith("nativexu-signal-unstable", StringComparison.Ordinal));
            if (!hasSignalCache && !isTerminalSignalState)
            {
                return null;
            }

            return new StartupPrewarmEntry(
                DeviceId: device.Id,
                InterfacePath: provider._rollingInterfacePath ?? device.NativeXuInterfacePath!,
                NodeId: hasSignalCache ? provider._rollingNodeId : null,
                Cache: hasSignalCache ? provider._cache : default,
                Snapshot: snapshot,
                CompletedTickMs: Environment.TickCount64);
        }
        catch (Exception ex)
        {
            Logger.Log($"NATIVEXU_PREWARM_FAILED type={ex.GetType().Name} message={ex.Message}");
            return null;
        }
    }

    private bool TryAdoptStartupPrewarm(StartupPrewarmEntry? entry, CaptureDevice device, long nowTickMs)
    {
        if (entry == null ||
            !string.Equals(entry.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(entry.InterfacePath, device.NativeXuInterfacePath, StringComparison.OrdinalIgnoreCase) ||
            nowTickMs - entry.CompletedTickMs > StartupPrewarmMaxAgeMs)
        {
            return false;
        }

        if (entry.NodeId.HasValue)
        {
            _rollingInterfacePath = entry.InterfacePath;
            _rollingNodeId = entry.NodeId;
            _cache = entry.Cache;
            _hasInitialSignalRead = true;
            _rollingGroup = 1;
            var prewarmVic = entry.Cache.Vic.Success ? ExtractInt32AsVicCode(entry.Cache.Vic.Response) : null;
            var prewarmVfreq = entry.Cache.Vfreq.Success && TryReadInt32(entry.Cache.Vfreq.Response, out var rawVfreq)
                ? (int?)rawVfreq
                : null;
            (_, _frameRateState) = ResolveSignalFrameRate(prewarmVic, prewarmVfreq, default);
        }

        return true;
    }

    public async Task<SourceSignalTelemetrySnapshot> ReadAsync(
        CaptureDevice? device,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (device == null || string.IsNullOrWhiteSpace(device.Id))
        {
            return SourceSignalTelemetrySnapshot.CreateUnavailable("device-unavailable");
        }

        if (!NativeXuDeviceSupport.TryGetSupported4kXIds(device, out _, out _))
        {
            return SourceSignalTelemetrySnapshot.CreateUnavailable("nativexu-device-unsupported");
        }

        if (string.IsNullOrWhiteSpace(device.NativeXuInterfacePath))
        {
            return SourceSignalTelemetrySnapshot.CreateUnavailable(
                "nativexu-interface-ambiguous",
                "Selected capture device has no resolved native XU interface path.");
        }

        if (_allowStartupPrewarmAdoption && !_hasInitialSignalRead)
        {
            var prewarmTask = Interlocked.Exchange(ref _startupPrewarmTask, null);
            if (prewarmTask != null)
            {
                var prewarmed = await prewarmTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (TryAdoptStartupPrewarm(prewarmed, device, Environment.TickCount64))
                {
                    Logger.Log("NATIVEXU_PREWARM_HIT");
                    return prewarmed!.Snapshot;
                }
            }
        }

        var gateAcquired = false;
        string? unavailableReason = null;
        string? unavailableDetail = null;

        try
        {
            gateAcquired = await NativeXuDeviceSupport.TryAcquireTransportGateAsync(cancellationToken).ConfigureAwait(false);
            if (!gateAcquired)
            {
                return SourceSignalTelemetrySnapshot.CreateUnavailable(
                    "nativexu-native-busy",
                    $"{NativeXuDeviceSupport.DefaultTransportGateTimeoutMs}ms");
            }

            IReadOnlyList<KsExtensionUnitNative.KsInterfacePath> interfaces;
            try
            {
                interfaces = NativeXuDeviceSupport.EnumerateSelectedInterfacePath(device.NativeXuInterfacePath);
            }
            catch (Exception ex)
            {
                Logger.Log($"NATIVEXU_ENUMERATE_FAILED type={ex.GetType().Name} message={ex.Message}");
                return SourceSignalTelemetrySnapshot.CreateUnavailable("nativexu-enumerate-failed", ex.Message);
            }

            if (interfaces.Count == 0)
            {
                return SourceSignalTelemetrySnapshot.CreateUnavailable("nativexu-interface-not-found");
            }

            foreach (var ksInterface in interfaces)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var attempt = TryReadInterface(ksInterface, cancellationToken);
                if (attempt.Snapshot != null)
                {
                    return attempt.Snapshot;
                }

                if (!string.IsNullOrWhiteSpace(attempt.UnavailableReason))
                {
                    unavailableReason = attempt.UnavailableReason;
                    unavailableDetail = attempt.UnavailableDetail;
                }
            }

            return SourceSignalTelemetrySnapshot.CreateUnavailable(
                unavailableReason ?? "nativexu-read-failed",
                unavailableDetail);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Log($"NATIVEXU_PROVIDER_EXCEPTION type={ex.GetType().Name} message={ex.Message}");
            return SourceSignalTelemetrySnapshot.CreateUnavailable("nativexu-exception", $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (gateAcquired)
            {
                NativeXuDeviceSupport.ReleaseTransportGate();
            }
        }
    }

    private NodeReadAttempt TryReadInterface(
        KsExtensionUnitNative.KsInterfacePath ksInterface,
        CancellationToken cancellationToken)
    {
        try
        {
            using var handle = KsExtensionUnitNative.TryOpen(ksInterface.Path, out var openErrorCode);
            if (handle is null)
            {
                var detail = DescribeWin32Detail(ksInterface.Path, openErrorCode);
                Logger.Log($"NATIVEXU_OPEN_FAILED path='{ksInterface.Path}' detail='{detail}'");
                return new NodeReadAttempt(null, false, "nativexu-open-failed", detail);
            }

            if (!KsExtensionUnitNative.TryReadTopologyNodes(handle, out var nodes, out var topologyError))
            {
                var detail = $"{ksInterface.Path}: {topologyError}";
                Logger.Log($"NATIVEXU_TOPOLOGY_FAILED path='{ksInterface.Path}' error='{topologyError}'");
                return new NodeReadAttempt(null, false, "nativexu-topology-read-failed", detail);
            }

            var nodeList = nodes;
            var devSpecificIds = new List<int>();
            foreach (var node in nodeList)
            {
                if (node.IsDevSpecific)
                {
                    devSpecificIds.Add(node.NodeId);
                }
            }

            LogTopology(ksInterface.Path, nodeList.Count, devSpecificIds);

            var candidateNodes = devSpecificIds.Count > 0
                ? nodeList.Where(node => node.IsDevSpecific)
                : nodeList.AsEnumerable();

            string? unavailableReason = null;
            string? unavailableDetail = null;

            foreach (var node in candidateNodes)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var attempt = TryReadRolling(handle, node.NodeId, ksInterface.Path, cancellationToken);
                if (attempt.Snapshot != null)
                {
                    return attempt;
                }

                if (attempt.UnsupportedNode)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(attempt.UnavailableReason))
                {
                    unavailableReason = attempt.UnavailableReason;
                    unavailableDetail = attempt.UnavailableDetail;
                }
            }

            return new NodeReadAttempt(null, false, unavailableReason, unavailableDetail);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var detail = $"{ksInterface.Path}: {ex.GetType().Name}: {ex.Message}";
            Logger.Log($"NATIVEXU_INTERFACE_EXCEPTION path='{ksInterface.Path}' type={ex.GetType().Name} message={ex.Message}");
            return new NodeReadAttempt(null, false, "nativexu-interface-exception", detail);
        }
    }

    private static NodeReadAttempt CreateUnavailableNodeResult(string interfacePath, string reason)
        => new(null, false, reason, interfacePath);

    private static NodeReadAttempt CreateFailedCommandResult(string reason, string interfacePath, AtCommandResult result)
    {
        if (IsUnsupportedNodeFailure(result.Win32Code))
        {
            return new NodeReadAttempt(null, true, null, null);
        }

        var detail = DescribeCommandFailure(interfacePath, result);
        return new NodeReadAttempt(null, false, reason, detail);
    }

    private static bool IsUnsupportedNodeFailure(int? win32Code)
        => win32Code is KsExtensionUnitNative.ErrorNotFound
            or KsExtensionUnitNative.ErrorSetNotFound
            or KsExtensionUnitNative.ErrorInvalidParameter
            or KsExtensionUnitNative.ErrorInvalidFunction;

    private static string DescribeCommandFailure(string interfacePath, AtCommandResult result)
        => $"{interfacePath}: {result.Name}:{result.FailureStage ?? "unknown"} win32={FormatWin32Code(result.Win32Code)}";

    private static string DescribeWin32Detail(string path, int? win32Code)
    {
        if (!win32Code.HasValue)
        {
            return $"{path}: unknown";
        }

        return $"{path}: win32={win32Code.Value} ({new Win32Exception(win32Code.Value).Message})";
    }

    private readonly record struct NodeReadAttempt(
        SourceSignalTelemetrySnapshot? Snapshot,
        bool UnsupportedNode,
        string? UnavailableReason,
        string? UnavailableDetail);

    private readonly record struct AtCommandResult(
        string Name,
        int CommandCode,
        bool Success,
        byte[] Response,
        int? Win32Code,
        string? FailureStage);

    // Rolling poll
    // Commands are spread across ticks instead of all at once.
    // Each tick: gates (CableConnect + VideoStable) + one rotating group.
    // 6 groups -> full cycle in 6 ticks (3 seconds at 500ms interval).
    //
    // Group 0: VIC, Vfreq, AviInfoFrame, HdrMetadata  (signal - most important)
    // Group 1: AudioFormat, AudioSamplingRate, InputSource, FlashAudioInput
    // Group 2: AdcOnOff, AdcVolumeGain, UacVolumeGain, UacOut1Mute, UacOut2Mute, UacOut2MixerSource
    // Group 3: SystemInfo, Hdr2Sdr, Hdr2SdrExtended, Hdr2SdrColorParam, ColorRangeSetting
    // Group 4: UsbHostProtocol, UsbCdc, UsbLinkState, UsbForceSpeed, TxHpd, TxVrr, TxEdidValid
    // Group 5: UvcOutputTiming, UvcVideoFormat, UvcErrStatus, HdcpMode, HdcpVersion, RxTxHdcpVersion,
    //          CustomerVersion, RescueVersion, Vtem, BitError, RawTiming
    private int _rollingGroup;
    private const int RollingGroupCount = 6;
    private bool _hasInitialSignalRead;

    private NativeXuSnapshotCommandResults _cache;
    private string? _rollingInterfacePath;
    private int? _rollingNodeId;
    private SignalFrameRateState _frameRateState;

    /// <summary>
    /// Rolling poll: fires gates + one rotating command group per call,
    /// caching results. First call fires only Group 0 (signal dimensions,
    /// frame rate, AVI/HDR metadata) so startup is not blocked by ~1.3 s
    /// of diagnostic AT commands; subsequent ticks backfill Groups 1-5.
    /// </summary>
    private NodeReadAttempt TryReadRolling(
        SafeFileHandle handle,
        int nodeId,
        string interfacePath,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(_rollingInterfacePath, interfacePath, StringComparison.OrdinalIgnoreCase) ||
            _rollingNodeId != nodeId)
        {
            _rollingInterfacePath = interfacePath;
            _rollingNodeId = nodeId;
            _hasInitialSignalRead = false;
            _rollingGroup = 0;
            _cache = default;
            _frameRateState = default;
        }

        var cable = SendRollingCommand(handle, nodeId, "CableConnect", CmdCableConnect, cancellationToken);
        if (!cable.Success)
        {
            return CreateFailedCommandResult("nativexu-read-failed", interfacePath, cable);
        }

        if (TryReadInt32(cable.Response, out var cableState) && cableState == 0)
        {
            Logger.Log($"NATIVEXU_SIGNAL_UNAVAILABLE path='{interfacePath}' node={nodeId} reason=no-cable");
            _hasInitialSignalRead = false;
            _cache = default;
            _frameRateState = default;
            return CreateUnavailableNodeResult(interfacePath, "nativexu-no-cable");
        }

        var videoStable = SendRollingCommand(handle, nodeId, "VideoStable", CmdVideoStable, cancellationToken);
        if (!videoStable.Success)
        {
            return CreateFailedCommandResult("nativexu-read-failed", interfacePath, videoStable);
        }

        if (TryReadInt32(videoStable.Response, out var stableValue) && stableValue == 0)
        {
            Logger.Log($"NATIVEXU_SIGNAL_UNAVAILABLE path='{interfacePath}' node={nodeId} reason=signal-unstable");
            _hasInitialSignalRead = false;
            _cache = default;
            _frameRateState = default;
            return CreateUnavailableNodeResult(interfacePath, "nativexu-signal-unstable");
        }

        var isFreshSignalSample = !_hasInitialSignalRead || _rollingGroup == 0;
        if (!_hasInitialSignalRead)
        {
            _cache = default;
            RefreshRollingGroup(handle, nodeId, 0, cancellationToken);
            _hasInitialSignalRead = true;
            _rollingGroup = 1;
        }
        else
        {
            RefreshRollingGroup(handle, nodeId, _rollingGroup, cancellationToken);
            _rollingGroup = (_rollingGroup + 1) % RollingGroupCount;
        }

        return BuildSnapshotFromCachedResults(interfacePath, nodeId, isFreshSignalSample);
    }

    private AtCommandResult SendRollingCommand(
        SafeFileHandle handle,
        int nodeId,
        string name,
        int commandCode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return SendAtCommand(handle, nodeId, name, commandCode);
    }

    private void RefreshRollingGroup(
        SafeFileHandle handle,
        int nodeId,
        int rollingGroup,
        CancellationToken cancellationToken)
    {
        switch (rollingGroup)
        {
            case 0: // Signal (most important - cycles every pass)
                _cache = _cache with
                {
                    Vic = SendRollingCommand(handle, nodeId, "VIC", CmdVic, cancellationToken),
                    Vfreq = SendRollingCommand(handle, nodeId, "Vfreq", CmdVfreq, cancellationToken),
                    AviInfo = SendRollingCommand(handle, nodeId, "AviInfoFrame", CmdAviInfoFrame, cancellationToken),
                    HdrMetadata = SendRollingCommand(handle, nodeId, "HdrMetadata", CmdHdrMetadata, cancellationToken)
                };
                break;
            case 1: // Audio
                _cache = _cache with
                {
                    AudioFormat = SendRollingCommand(handle, nodeId, "AudioFormat", CmdAudioFormat, cancellationToken),
                    AudioSamplingRate = SendRollingCommand(handle, nodeId, "AudioSamplingRate", CmdAudioSamplingRate, cancellationToken),
                    InputSource = SendRollingCommand(handle, nodeId, "InputSource", CmdInputSource, cancellationToken),
                    FlashAudio = SendRollingCommand(handle, nodeId, "FlashAudioInput", CmdFlashGetCustomerProprietary, cancellationToken)
                };
                break;
            case 2: // Audio routing
                _cache = _cache with
                {
                    AdcOnOff = SendRollingCommand(handle, nodeId, "AdcOnOff", CmdAdcOnOff, cancellationToken),
                    AdcVolumeGain = SendRollingCommand(handle, nodeId, "AdcVolumeGain", CmdAdcVolumeGain, cancellationToken),
                    UacVolumeGain = SendRollingCommand(handle, nodeId, "UacVolumeGain", CmdUacVolumeGain, cancellationToken),
                    UacOut1Mute = SendRollingCommand(handle, nodeId, "UacOut1Mute", CmdUacOut1Mute, cancellationToken),
                    UacOut2Mute = SendRollingCommand(handle, nodeId, "UacOut2Mute", CmdUacOut2Mute, cancellationToken),
                    UacOut2MixerSource = SendRollingCommand(handle, nodeId, "UacOut2MixerSource", CmdUacOut2MixerSource, cancellationToken)
                };
                break;
            case 3: // HDR/color
                _cache = _cache with
                {
                    SystemInfo = SendRollingCommand(handle, nodeId, "SystemInfo", CmdSystemInfo, cancellationToken),
                    Hdr2Sdr = SendRollingCommand(handle, nodeId, "Hdr2Sdr", CmdHdr2Sdr, cancellationToken),
                    Hdr2SdrExtended = SendRollingCommand(handle, nodeId, "Hdr2SdrExtended", CmdHdr2SdrExtended, cancellationToken),
                    Hdr2SdrColorParam = SendRollingCommand(handle, nodeId, "Hdr2SdrColorParam", CmdHdr2SdrColorParam, cancellationToken),
                    ColorRangeSetting = SendRollingCommand(handle, nodeId, "ColorRangeSetting", CmdColorRangeSetting, cancellationToken)
                };
                break;
            case 4: // USB/HDMI status
                _cache = _cache with
                {
                    UsbHostProtocol = SendRollingCommand(handle, nodeId, "UsbHostProtocol", CmdUsbHostProtocol, cancellationToken),
                    UsbCdc = SendRollingCommand(handle, nodeId, "UsbCdc", CmdUsbCdcOnOff, cancellationToken),
                    UsbLinkState = SendRollingCommand(handle, nodeId, "UsbLinkState", CmdUsbLinkState, cancellationToken),
                    UsbForceSpeed = SendRollingCommand(handle, nodeId, "UsbForceSpeed", CmdUsbForceSpeed, cancellationToken),
                    TxHpd = SendRollingCommand(handle, nodeId, "TxHpd", CmdTxHpdStatus, cancellationToken),
                    TxVrr = SendRollingCommand(handle, nodeId, "TxVrr", CmdTxVrr, cancellationToken),
                    TxEdidValid = SendRollingCommand(handle, nodeId, "TxEdidValid", CmdTxEdidValid, cancellationToken)
                };
                break;
            case 5: // Diagnostics (least critical)
                _cache = _cache with
                {
                    UvcOutputTiming = SendRollingCommand(handle, nodeId, "UvcOutputTiming", CmdUvcOutputTiming, cancellationToken),
                    UvcVideoFormat = SendRollingCommand(handle, nodeId, "UvcVideoFormat", CmdUvcVideoFormat, cancellationToken),
                    UvcErrStatus = SendRollingCommand(handle, nodeId, "UvcErrStatus", CmdUvcErrStatus, cancellationToken),
                    HdcpMode = SendRollingCommand(handle, nodeId, "HdcpMode", CmdHdcpMode, cancellationToken),
                    HdcpVersion = SendRollingCommand(handle, nodeId, "HdcpVersion", CmdHdcpVersion, cancellationToken),
                    RxTxHdcpVersion = SendRollingCommand(handle, nodeId, "RxTxHdcpVersion", CmdRxTxHdcpVersion, cancellationToken),
                    CustomerVersion = SendRollingCommand(handle, nodeId, "CustomerVersion", CmdCustomerVersion, cancellationToken),
                    RescueVersion = SendRollingCommand(handle, nodeId, "RescueVersion", CmdRescueVersion, cancellationToken),
                    Vtem = SendRollingCommand(handle, nodeId, "Vtem", CmdVtem, cancellationToken),
                    BitError = SendRollingCommand(handle, nodeId, "BitError", CmdBitError, cancellationToken),
                    RawTiming = SendRollingCommand(handle, nodeId, "RawTiming", CmdRawTiming, cancellationToken)
                };
                break;
        }
    }

    private NodeReadAttempt BuildSnapshotFromCachedResults(string interfacePath, int nodeId, bool isFreshSignalSample)
    {
        if (_cache.Vic.Name == null && _cache.Vfreq.Name == null)
        {
            return new NodeReadAttempt(null, false, "nativexu-cache-incomplete", interfacePath);
        }

        var (attempt, nextFrameRateState) = BuildSnapshotFromCommandResultsCore(
            _cache,
            interfacePath,
            nodeId,
            logDecodeSummary: false,
            logNoDecodableSourceData: false,
            useDetailedAudioInputOrigin: false,
            _frameRateState,
            isFreshSignalSample);
        _frameRateState = nextFrameRateState;
        return attempt;
    }

    private static AtCommandResult SendAtCommand(
        SafeFileHandle handle,
        int nodeId,
        string name,
        int cmdCode)
    {
        var requestFrame = NativeXuAtProtocol.BuildAtReadFrame(cmdCode);
        var triggerData = new byte[]
        {
            (byte)(requestFrame.Length & 0xFF),
            (byte)((requestFrame.Length >> 8) & 0xFF)
        };

        if (!KsExtensionUnitNative.TryXuSetViaOutput(handle, nodeId, XuGuid, AtTriggerSelector, triggerData, out var triggerWin32))
        {
            Logger.Log($"NATIVEXU_AT_FAILED cmd={name} code=0x{cmdCode:X2} stage=trigger win32={FormatWin32Code(triggerWin32)}");
            return new AtCommandResult(name, cmdCode, false, Array.Empty<byte>(), triggerWin32, "trigger");
        }

        if (!KsExtensionUnitNative.TryXuSetViaOutput(handle, nodeId, XuGuid, AtPayloadSelector, requestFrame, out var sendWin32))
        {
            Logger.Log($"NATIVEXU_AT_FAILED cmd={name} code=0x{cmdCode:X2} stage=send win32={FormatWin32Code(sendWin32)}");
            return new AtCommandResult(name, cmdCode, false, Array.Empty<byte>(), sendWin32, "send");
        }

        if (!KsExtensionUnitNative.TryXuGetDirect(
                handle,
                nodeId,
                XuGuid,
                AtTriggerSelector,
                2,
                out var lengthData,
                out var lengthBytes,
                out var lengthWin32))
        {
            Logger.Log($"NATIVEXU_AT_FAILED cmd={name} code=0x{cmdCode:X2} stage=getlength win32={FormatWin32Code(lengthWin32)}");
            return new AtCommandResult(name, cmdCode, false, Array.Empty<byte>(), lengthWin32, "getlength");
        }

        var responseFrameLen = lengthBytes >= 2
            ? (int)BitConverter.ToUInt16(lengthData, 0)
            : 0;

        if (responseFrameLen <= 0 || responseFrameLen > MaxAtResponseFrameSize)
        {
            Logger.Log($"NATIVEXU_AT_FAILED cmd={name} code=0x{cmdCode:X2} stage=framelen len={responseFrameLen}");
            return new AtCommandResult(name, cmdCode, false, Array.Empty<byte>(), null, "framelen");
        }

        if (!KsExtensionUnitNative.TryXuGetDirect(
                handle,
                nodeId,
                XuGuid,
                AtPayloadSelector,
                responseFrameLen,
                out var responseFrame,
                out var responseBytes,
                out var responseWin32))
        {
            Logger.Log($"NATIVEXU_AT_FAILED cmd={name} code=0x{cmdCode:X2} stage=getresponse win32={FormatWin32Code(responseWin32)}");
            return new AtCommandResult(name, cmdCode, false, Array.Empty<byte>(), responseWin32, "getresponse");
        }

        var rawData = NativeXuAtProtocol.StripAtFrameEnvelope(responseFrame, responseBytes);
        LogAtResponse(name, cmdCode, responseFrameLen, rawData);
        return new AtCommandResult(name, cmdCode, true, rawData, null, null);
    }

    // The poll re-reads every command each cycle and almost every answer is the same as the last one, so logging each
    // read wrote thousands of identical lines (7,678 of 10,043 log-tap lines in one live window). A command's first
    // answer and every change are logged at once. An unchanged answer is logged only under Logger.VerboseEnabled (Debug
    // builds), and then at most once per UnchangedLogIntervalMs per command, as a sign that the poll is still reading.
    // "Changed" is judged on the bytes the line shows (the first AtLogPreviewBytes): a change past them would print an
    // identical line (RawTiming carries a counter in its last 8 bytes that moves on every read). Nothing parses these
    // lines (they are for a person reading the log).
    private const long UnchangedLogIntervalMs = 30_000;
    private const int AtLogPreviewBytes = 32;

    private sealed record LoggedAtResponse(byte[] Data, long LoggedAtMs);

    private static readonly ConcurrentDictionary<int, LoggedAtResponse> LastLoggedAtResponses = new();

    // The rolling poll re-reads the topology on every cycle too (about one identical line a second). It is logged when
    // a path's node layout is first seen or changes.
    private static readonly ConcurrentDictionary<string, string> LastLoggedTopologies = new(StringComparer.Ordinal);

    private static void LogTopology(string path, int nodeCount, List<int> devSpecificIds)
    {
        var layout = $"nodeCount={nodeCount} devSpecificNodes=[{string.Join(",", devSpecificIds)}]";
        if (LastLoggedTopologies.TryGetValue(path, out var last) && string.Equals(last, layout, StringComparison.Ordinal))
        {
            return;
        }

        LastLoggedTopologies[path] = layout;
        Logger.Log($"NATIVEXU_TOPOLOGY path='{path}' {layout}");
    }

    private static void LogAtResponse(string name, int cmdCode, int responseFrameLen, byte[] rawData)
    {
        var nowMs = Environment.TickCount64;
        LastLoggedAtResponses.TryGetValue(cmdCode, out var last);
        var shown = rawData.AsSpan(0, Math.Min(AtLogPreviewBytes, rawData.Length));
        var changed = last is null || !last.Data.AsSpan().SequenceEqual(shown);
        if (!changed && !(Logger.VerboseEnabled && nowMs - last!.LoggedAtMs >= UnchangedLogIntervalMs))
        {
            return;
        }

        LastLoggedAtResponses[cmdCode] = new LoggedAtResponse(shown.ToArray(), nowMs);

        Logger.Log(
            $"NATIVEXU_AT cmd={name} code=0x{cmdCode:X2} frameLen={responseFrameLen} " +
            $"rawBytes={rawData.Length} preview={GetHexPreview(rawData, rawData.Length, AtLogPreviewBytes)}");
    }

    private static bool SendAtSetCommand(
        SafeFileHandle handle,
        int nodeId,
        int cmdCode,
        byte[] inputData,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requestFrame = NativeXuAtProtocol.BuildAtWriteFrame(cmdCode, inputData);
        var triggerData = new byte[]
        {
            (byte)(requestFrame.Length & 0xFF),
            (byte)((requestFrame.Length >> 8) & 0xFF)
        };

        cancellationToken.ThrowIfCancellationRequested();
        if (!KsExtensionUnitNative.TryXuSetViaOutput(handle, nodeId, XuGuid, AtTriggerSelector, triggerData, out var triggerWin32))
        {
            Logger.Log($"NATIVEXU_SET_FAILED cmd=0x{cmdCode:X2} stage=trigger win32={FormatWin32Code(triggerWin32)}");
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!KsExtensionUnitNative.TryXuSetViaOutput(handle, nodeId, XuGuid, AtPayloadSelector, requestFrame, out var sendWin32))
        {
            Logger.Log($"NATIVEXU_SET_FAILED cmd=0x{cmdCode:X2} stage=send win32={FormatWin32Code(sendWin32)}");
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        KsExtensionUnitNative.TryXuGetDirect(handle, nodeId, XuGuid, AtTriggerSelector, 2, out _, out _, out _);
        return true;
    }

    private static bool SendSelector4Command(
        SafeFileHandle handle,
        int nodeId,
        int cmdCode,
        byte[] inputData,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var atFrame = NativeXuAtProtocol.BuildAtWriteFrame(cmdCode, inputData);
        var payload = new byte[I2cPayloadSize];
        Array.Copy(atFrame, 0, payload, 0, atFrame.Length);

        cancellationToken.ThrowIfCancellationRequested();
        if (!KsExtensionUnitNative.TryXuSetViaOutput(handle, nodeId, XuGuid, I2cSelector, payload, out var win32))
        {
            Logger.Log($"NATIVEXU_SEL4_FAILED cmd=0x{cmdCode:X2} win32={FormatWin32Code(win32)}");
            return false;
        }

        return true;
    }

    private static string FormatWin32Code(int? win32Code)
        => win32Code.HasValue ? win32Code.Value.ToString(CultureInfo.InvariantCulture) : "unknown";

    private static string GetHexPreview(byte[] buffer, int bytesReturned, int maxBytes)
    {
        if (buffer.Length == 0 || bytesReturned <= 0)
        {
            return "empty";
        }

        var previewLength = Math.Min(Math.Min(bytesReturned, buffer.Length), maxBytes);
        return previewLength > 0
            ? Convert.ToHexString(buffer.AsSpan(0, previewLength))
            : "empty";
    }

    private static int? ExtractInt32AsVicCode(byte[] buffer)
    {
        if (buffer.Length < 4 || !HasNonZeroData(buffer))
        {
            return null;
        }

        var value = BitConverter.ToInt32(buffer, 0);
        return value > 0 ? value : null;
    }

    private static bool TrySnapToCanonicalFrameRate(double measured, out double canonical)
    {
        const double tolerance = 0.05;
        var bestDistance = double.MaxValue;
        canonical = 0;
        var matched = false;
        foreach (var candidate in CanonicalFrameRates)
        {
            var distance = Math.Abs(measured - candidate);
            if (distance <= tolerance && distance < bestDistance)
            {
                bestDistance = distance;
                canonical = candidate;
                matched = true;
            }
        }

        return matched;
    }

    private static double SnapToCanonicalFrameRate(double measured)
        => TrySnapToCanonicalFrameRate(measured, out var canonical) ? canonical : measured;

    private const int NoVicDownshiftConfirmationSamples = 3;

    internal readonly record struct SignalFrameRateState(
        int? LastConfirmedVic,
        double? LastConfirmedVicFrameRate,
        double? LastConfirmedNoVicFrameRate,
        double? PendingNoVicDownshiftRate = null,
        int PendingNoVicDownshiftCount = 0);

    /// <summary>
    /// Resolves the nominal signal mode frame rate from CEA-861 VIC and instantaneous Vfreq.
    /// Under HDMI VRR, CmdVfreq measures the live fluctuating refresh rate (e.g. 52.45 Hz or
    /// 54.82 Hz on a 4K60 VIC 97 signal). Holding the VIC's nominal ceiling (and its locked
    /// NTSC/integer family once confirmed) prevents VRR dips from triggering spurious capture
    /// reinitializations or stepping down to 50 fps while keeping raw Vfreq in diagnostics.
    /// </summary>
    internal static (double? FrameRateExact, SignalFrameRateState NextState) ResolveSignalFrameRate(
        int? vicCode,
        int? vfreqHz100,
        SignalFrameRateState previousState)
        => ResolveSignalFrameRate(vicCode, vfreqHz100, previousState, isFreshSignalSample: true);

    internal static (double? FrameRateExact, SignalFrameRateState NextState) ResolveSignalFrameRate(
        int? vicCode,
        int? vfreqHz100,
        SignalFrameRateState previousState,
        bool isFreshSignalSample)
    {
        var timing = vicCode.HasValue && VicTimingMap.TryGetValue(vicCode.Value, out var mappedTiming)
            ? mappedTiming
            : (VicTiming?)null;

        if (timing.HasValue)
        {
            var nominal = SnapToCanonicalFrameRate(timing.Value.NominalFrameRate);
            var nominalBucket = (int)Math.Round(nominal, MidpointRounding.AwayFromZero);
            var hasConfirmedForVic = vicCode.HasValue &&
                previousState.LastConfirmedVic == vicCode.Value &&
                previousState.LastConfirmedVicFrameRate.HasValue;

            if (vfreqHz100.HasValue && vfreqHz100.Value > 0)
            {
                var measuredHz = vfreqHz100.Value / 100.0;
                if (TrySnapToCanonicalFrameRate(measuredHz, out var snapped))
                {
                    var snappedBucket = (int)Math.Round(snapped, MidpointRounding.AwayFromZero);
                    if (snappedBucket == nominalBucket)
                    {
                        if (hasConfirmedForVic)
                        {
                            return (previousState.LastConfirmedVicFrameRate!.Value, previousState);
                        }

                        var confirmed = new SignalFrameRateState(vicCode, snapped, null);
                        return (snapped, confirmed);
                    }

                    // VRR never exceeds the nominal refresh ceiling; a strictly higher canonical
                    // rate indicates a real upshift where VIC has not yet updated.
                    if (measuredHz > nominal + 1.0)
                    {
                        return (snapped, new SignalFrameRateState(null, null, snapped));
                    }
                }
            }

            if (hasConfirmedForVic)
            {
                return (previousState.LastConfirmedVicFrameRate!.Value, previousState);
            }

            return (nominal, default);
        }

        if (vfreqHz100.HasValue && vfreqHz100.Value > 0)
        {
            var measuredHz = vfreqHz100.Value / 100.0;
            if (TrySnapToCanonicalFrameRate(measuredHz, out var snapped))
            {
                if (previousState.LastConfirmedNoVicFrameRate.HasValue &&
                    snapped < previousState.LastConfirmedNoVicFrameRate.Value - 1.0)
                {
                    // Under PC VRR without a CEA VIC, instantaneous Vfreq can momentarily pass
                    // through a lower canonical rate (e.g. 144 -> 120 -> 94.30 Hz). Require
                    // consecutive fresh signal samples before lowering the latched ceiling.
                    if (!isFreshSignalSample)
                    {
                        return (previousState.LastConfirmedNoVicFrameRate.Value, previousState);
                    }

                    var matchingPending =
                        previousState.PendingNoVicDownshiftRate.HasValue &&
                        Math.Abs(previousState.PendingNoVicDownshiftRate.Value - snapped) <= 0.15;
                    var nextCount = matchingPending ? previousState.PendingNoVicDownshiftCount + 1 : 1;
                    if (nextCount >= NoVicDownshiftConfirmationSamples)
                    {
                        return (snapped, new SignalFrameRateState(null, null, snapped));
                    }

                    var pendingState = new SignalFrameRateState(
                        null,
                        null,
                        previousState.LastConfirmedNoVicFrameRate.Value,
                        snapped,
                        nextCount);
                    return (previousState.LastConfirmedNoVicFrameRate.Value, pendingState);
                }

                return (snapped, new SignalFrameRateState(null, null, snapped));
            }

            if (previousState.LastConfirmedNoVicFrameRate.HasValue &&
                measuredHz <= previousState.LastConfirmedNoVicFrameRate.Value + 1.0)
            {
                // A non-canonical VRR dip clears any pending canonical downshift confirmation.
                var heldState = new SignalFrameRateState(null, null, previousState.LastConfirmedNoVicFrameRate.Value);
                return (previousState.LastConfirmedNoVicFrameRate.Value, heldState);
            }

            return (measuredHz, default);
        }

        return (null, default);
    }

    private static string? InferFrameRateRational(double? frameRate)
    {
        if (!frameRate.HasValue || frameRate.Value <= 0)
        {
            return null;
        }

        var value = frameRate.Value;
        var rounded = Math.Round(value);
        if (Math.Abs(value - rounded) <= 0.01 && rounded > 0)
        {
            return $"{(int)rounded}/1";
        }

        if (rounded > 0)
        {
            var ntscCandidate = rounded * 1000.0 / 1001.0;
            if (Math.Abs(value - ntscCandidate) <= 0.03)
            {
                return $"{(int)rounded * 1000}/1001";
            }
        }

        return value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static SourceTelemetryConfidence ResolveConfidence(
        bool hasVicCode,
        HdrMetadataInfo hdrInfo,
        AviInfoFrameInfo aviInfoFrame,
        double? frameRateExact)
    {
        if (hasVicCode && hdrInfo.HasMetadata)
        {
            return SourceTelemetryConfidence.High;
        }

        if (hasVicCode)
        {
            return SourceTelemetryConfidence.Medium;
        }

        if (aviInfoFrame.HasData || hdrInfo.HasMetadata || frameRateExact.HasValue)
        {
            return SourceTelemetryConfidence.Low;
        }

        return SourceTelemetryConfidence.Unknown;
    }

    private static bool TryReadInt32(byte[] buffer, out int value)
    {
        value = 0;
        if (buffer.Length < 4)
        {
            return false;
        }

        value = BitConverter.ToInt32(buffer, 0);
        return true;
    }

    private static int? TryReadInt16(byte[] buffer)
        => buffer.Length >= 2 ? BitConverter.ToInt16(buffer, 0) : null;

    private static bool? TryReadBoolean(byte[] buffer)
        => buffer.Length >= 1 ? buffer[0] != 0 : null;

    private static string? TryDecodePrintableAscii(byte[] buffer)
    {
        if (!HasNonZeroData(buffer))
        {
            return null;
        }

        var terminatorIndex = Array.IndexOf(buffer, (byte)0);
        if (terminatorIndex < 0)
        {
            terminatorIndex = buffer.Length;
        }

        if (terminatorIndex == 0)
        {
            return null;
        }

        for (var i = 0; i < terminatorIndex; i++)
        {
            var value = buffer[i];
            if (value < 0x20 || value > 0x7E)
            {
                return null;
            }
        }

        var decoded = Encoding.ASCII.GetString(buffer, 0, terminatorIndex).Trim();
        return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
    }

    private static string? DecodeCString(byte[] buffer)
    {
        if (!HasNonZeroData(buffer))
        {
            return null;
        }

        var terminatorIndex = Array.IndexOf(buffer, (byte)0);
        if (terminatorIndex < 0)
        {
            terminatorIndex = buffer.Length;
        }

        var decoded = Encoding.ASCII.GetString(buffer, 0, terminatorIndex).Trim();
        return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
    }

    private static string BoolToToken(bool? value)
        => value switch
        {
            true => "true",
            false => "false",
            _ => "unknown"
        };

    private static bool HasNonZeroData(byte[] buffer)
        => buffer.AsSpan().IndexOfAnyExcept((byte)0) >= 0;

    private static readonly IReadOnlyDictionary<int, VicTiming> VicTimingMap = new Dictionary<int, VicTiming>
    {
        [117] = new(3840, 2160, 100.0, false),
        [118] = new(3840, 2160, 120.0, false),
        [119] = new(3840, 2160, 100.0, false),
        [120] = new(3840, 2160, 120.0, false),
        [97] = new(3840, 2160, 60.0, false),
        [96] = new(3840, 2160, 50.0, false),
        [95] = new(3840, 2160, 30.0, false),
        [94] = new(3840, 2160, 25.0, false),
        [93] = new(3840, 2160, 24.0, false),
        [63] = new(1920, 1080, 120.0, false),
        [16] = new(1920, 1080, 60.0, false),
        [31] = new(1920, 1080, 50.0, false),
        [34] = new(1920, 1080, 30.0, false),
        [32] = new(1920, 1080, 24.0, false),
        [5] = new(1920, 1080, 60.0, true),
        [4] = new(1280, 720, 60.0, false),
        [19] = new(1280, 720, 50.0, false)
    };

    private static readonly double[] CanonicalFrameRates =
    {
        24000.0 / 1001.0,
        24.0,
        25.0,
        30000.0 / 1001.0,
        30.0,
        50.0,
        60000.0 / 1001.0,
        60.0,
        100.0,
        120000.0 / 1001.0,
        120.0,
        144.0,
        240.0
    };

    private readonly record struct VicTiming(int Width, int Height, double NominalFrameRate, bool IsInterlaced);

    private readonly record struct NativeXuSnapshotCommandResults(
        AtCommandResult Vic,
        AtCommandResult Vfreq,
        AtCommandResult AviInfo,
        AtCommandResult HdrMetadata,
        AtCommandResult SystemInfo,
        AtCommandResult Hdr2Sdr,
        AtCommandResult AudioFormat,
        AtCommandResult AudioSamplingRate,
        AtCommandResult InputSource,
        AtCommandResult FlashAudio,
        AtCommandResult AdcOnOff,
        AtCommandResult AdcVolumeGain,
        AtCommandResult UacVolumeGain,
        AtCommandResult UacOut1Mute,
        AtCommandResult UacOut2Mute,
        AtCommandResult UacOut2MixerSource,
        AtCommandResult UsbHostProtocol,
        AtCommandResult UsbCdc,
        AtCommandResult UsbLinkState,
        AtCommandResult UsbForceSpeed,
        AtCommandResult TxHpd,
        AtCommandResult TxVrr,
        AtCommandResult TxEdidValid,
        AtCommandResult UvcOutputTiming,
        AtCommandResult UvcVideoFormat,
        AtCommandResult UvcErrStatus,
        AtCommandResult HdcpMode,
        AtCommandResult HdcpVersion,
        AtCommandResult RxTxHdcpVersion,
        AtCommandResult Hdr2SdrExtended,
        AtCommandResult CustomerVersion,
        AtCommandResult RescueVersion,
        AtCommandResult Hdr2SdrColorParam,
        AtCommandResult ColorRangeSetting,
        AtCommandResult Vtem,
        AtCommandResult BitError,
        AtCommandResult RawTiming);

    private static NodeReadAttempt BuildSnapshotFromCommandResults(
        NativeXuSnapshotCommandResults results,
        string interfacePath,
        int nodeId,
        bool logDecodeSummary,
        bool logNoDecodableSourceData,
        bool useDetailedAudioInputOrigin)
        => BuildSnapshotFromCommandResultsCore(
            results,
            interfacePath,
            nodeId,
            logDecodeSummary,
            logNoDecodableSourceData,
            useDetailedAudioInputOrigin,
            default).Attempt;

    private static (NodeReadAttempt Attempt, SignalFrameRateState NextFrameRateState) BuildSnapshotFromCommandResultsCore(
        NativeXuSnapshotCommandResults results,
        string interfacePath,
        int nodeId,
        bool logDecodeSummary,
        bool logNoDecodableSourceData,
        bool useDetailedAudioInputOrigin,
        SignalFrameRateState previousFrameRateState,
        bool isFreshSignalSample = true)
    {
        var aviInfo = results.AviInfo.Success ? NativeXuAtProtocol.DecodeAviInfoFrame(results.AviInfo.Response) : AviInfoFrameInfo.Empty;
        var hdrInfo = results.HdrMetadata.Success ? NativeXuAtProtocol.DecodeHdrMetadata(results.HdrMetadata.Response) : new HdrMetadataInfo(false, null, null);
        if (results.HdrMetadata.Success && !hdrInfo.HasMetadata)
        {
            hdrInfo = new HdrMetadataInfo(true, 0, false);
        }

        var systemInfo = results.SystemInfo.Success ? DecodeCString(results.SystemInfo.Response) : null;
        var vicCode = results.Vic.Success ? ExtractInt32AsVicCode(results.Vic.Response) : null;
        var vfreqHz100 = results.Vfreq.Success && TryReadInt32(results.Vfreq.Response, out var vfreqRaw) ? (int?)vfreqRaw : null;
        var timing = vicCode.HasValue && VicTimingMap.TryGetValue(vicCode.Value, out var mappedTiming)
            ? mappedTiming
            : (VicTiming?)null;
        var (frameRateExact, nextFrameRateState) = ResolveSignalFrameRate(vicCode, vfreqHz100, previousFrameRateState, isFreshSignalSample);

        var hdr2SdrState = results.Hdr2Sdr.Success && TryReadInt32(results.Hdr2Sdr.Response, out var hdr2SdrValue)
            ? (hdr2SdrValue == 1 ? (byte)1 : (byte)0)
            : (byte?)null;
        var adcOnOff = TryReadBoolean(results.AdcOnOff.Success ? results.AdcOnOff.Response : Array.Empty<byte>());
        var adcVolumeGain = TryReadInt16(results.AdcVolumeGain.Success ? results.AdcVolumeGain.Response : Array.Empty<byte>());
        var uacVolumeGain = TryReadInt16(results.UacVolumeGain.Success ? results.UacVolumeGain.Response : Array.Empty<byte>());
        var uacOut1Mute = TryReadBoolean(results.UacOut1Mute.Success ? results.UacOut1Mute.Response : Array.Empty<byte>());
        var uacOut2Mute = TryReadBoolean(results.UacOut2Mute.Success ? results.UacOut2Mute.Response : Array.Empty<byte>());
        var uacOut2MixerSource = TryReadInt16(results.UacOut2MixerSource.Success ? results.UacOut2MixerSource.Response : Array.Empty<byte>());
        var sourceAudioFormat = TryFormatAtDetailValue(results.AudioFormat, FormatAudioFormatDetail);
        var sourceAudioSampleRate = TryFormatAtDetailValue(results.AudioSamplingRate, FormatAudioSampleRateDetail);
        var sourceInputSource = TryFormatAtDetailValue(results.InputSource, FormatInputSourceDetail);
        var sourceUsbHostProtocol = TryFormatAtDetailValue(results.UsbHostProtocol, FormatUsbHostProtocolDetail);
        var txEdidValid = TryReadBoolean(results.TxEdidValid.Success ? results.TxEdidValid.Response : Array.Empty<byte>());
        var sourceHdcpMode = TryFormatAtDetailValue(results.HdcpMode, FormatHdcpModeDetail);
        var sourceHdcpVersion = TryFormatAtDetailValue(results.HdcpVersion, FormatHdcpVersionDetail);
        var sourceRxTxHdcpVersion = TryFormatAtDetailValue(results.RxTxHdcpVersion, FormatRxTxHdcpVersionDetail);
        var customerVersion = TryFormatAtDetailValue(results.CustomerVersion, FormatAsciiOrHexDetail);
        var rescueVersion = results.RescueVersion.Success && TryReadInt32(results.RescueVersion.Response, out var rescueVersionValue)
            ? (int?)rescueVersionValue
            : null;
        var sourceRawTimingHex = results.RawTiming.Success && results.RawTiming.Response.Length > 0
            ? Convert.ToHexString(results.RawTiming.Response)
            : null;

        if (!vicCode.HasValue && !timing.HasValue && !frameRateExact.HasValue && !hdrInfo.HasMetadata && !aviInfo.HasData)
        {
            if (logNoDecodableSourceData)
            {
                Logger.Log($"NATIVEXU_SIGNAL_UNAVAILABLE path='{interfacePath}' node={nodeId} reason=no-decodable-source-data");
            }

            return (new NodeReadAttempt(null, false, "nativexu-no-signal-data", $"{interfacePath}: node={nodeId}"), previousFrameRateState);
        }

        if (logDecodeSummary)
        {
            Logger.Log(
                $"NATIVEXU_DECODE vic={(vicCode.HasValue ? vicCode.Value.ToString(CultureInfo.InvariantCulture) : "none")} " +
                $"size={timing?.Width.ToString(CultureInfo.InvariantCulture) ?? "?"}x{timing?.Height.ToString(CultureInfo.InvariantCulture) ?? "?"} " +
                $"fps={(frameRateExact.HasValue ? frameRateExact.Value.ToString("0.###", CultureInfo.InvariantCulture) : "?")} " +
                $"vfreq={(vfreqHz100.HasValue ? vfreqHz100.Value.ToString(CultureInfo.InvariantCulture) : "?")} " +
                $"hdr={BoolToToken(hdrInfo.IsHdr)} colorspace={aviInfo.ColorSpace ?? "unknown"} " +
                $"colorimetry={aviInfo.Colorimetry ?? "unknown"} firmware={systemInfo ?? "unknown"}");
        }

        var baseDiagnosticSummary = BuildDiagnosticSummary(vicCode, timing, frameRateExact, hdrInfo, aviInfo, vfreqHz100, hdr2SdrState, systemInfo);
        var fullDiagnosticSummary = AppendExtendedDiagnostics(baseDiagnosticSummary, in results);

        var effectiveInputSource = results.InputSource;
        if (IsValidFlashAudioData(results.FlashAudio))
        {
            effectiveInputSource = new AtCommandResult(
                "InputSource", CmdInputSource, true,
                new[] { results.FlashAudio.Response[0] }, null, null);
        }

        var detailEntries = BuildDetailEntries(
            aviInfo, hdrInfo, hdr2SdrState,
            in results, effectiveInputSource, vicCode, vfreqHz100);

        detailEntries = AppendFlashAudioAnalogGainDetail(detailEntries, results.FlashAudio);
        var analogGainByte = ResolveAnalogGainByte(results.FlashAudio);

        return (new NodeReadAttempt(
            new SourceSignalTelemetrySnapshot
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                Availability = SourceTelemetryAvailability.Available,
                Origin = SourceTelemetryOrigin.NativeXu,
                OriginDetail = $"NativeXu:{interfacePath}",
                Confidence = ResolveConfidence(vicCode.HasValue, hdrInfo, aviInfo, frameRateExact),
                Width = timing?.Width,
                Height = timing?.Height,
                FrameRateExact = frameRateExact,
                FrameRateArg = InferFrameRateRational(frameRateExact),
                IsHdr = hdrInfo.IsHdr,
                VideoFormat = aviInfo.ColorSpace,
                Colorimetry = aviInfo.Colorimetry,
                Quantization = aviInfo.Quantization,
                HdrTransferFunction = ResolveHdrTransferFunction(hdrInfo.Eotf),
                HdrTransferCode = hdrInfo.Eotf,
                Firmware = systemInfo ?? customerVersion,
                AudioFormat = sourceAudioFormat,
                AudioSampleRate = sourceAudioSampleRate,
                InputSource = ResolveAudioInputSource(results.FlashAudio, sourceInputSource),
                AdcOnOff = adcOnOff,
                AdcVolumeGain = adcVolumeGain,
                AnalogGainByte = analogGainByte,
                UacVolumeGain = uacVolumeGain,
                UacOut1Mute = uacOut1Mute,
                UacOut2Mute = uacOut2Mute,
                UacOut2MixerSource = uacOut2MixerSource,
                UsbHostProtocol = sourceUsbHostProtocol,
                TxEdidValid = txEdidValid,
                HdcpMode = sourceHdcpMode,
                HdcpVersion = sourceHdcpVersion,
                RxTxHdcpVersion = sourceRxTxHdcpVersion,
                CustomerVersion = customerVersion,
                RescueVersion = rescueVersion,
                RawTimingHex = sourceRawTimingHex,
                DetailEntries = detailEntries,
                DiagnosticSummary = fullDiagnosticSummary,
                AudioInputAvailability = results.InputSource.Success
                    ? SourceAudioInputAvailability.Available
                    : SourceAudioInputAvailability.Unavailable,
                AudioInputMode = ResolveAudioInputMode(results.FlashAudio, results.InputSource),
                AudioInputOrigin = ResolveSnapshotAudioInputOrigin(results.FlashAudio, results.InputSource, useDetailedAudioInputOrigin)
            },
            false,
            null,
            null), nextFrameRateState);
    }

    private static string BuildDiagnosticSummary(
        int? vicCode,
        VicTiming? timing,
        double? frameRateExact,
        HdrMetadataInfo hdrInfo,
        AviInfoFrameInfo aviInfoFrame,
        int? vfreqHz100,
        byte? hdr2SdrState,
        string? systemInfo)
    {
        var resolutionToken = timing.HasValue
            ? $"{timing.Value.Width}x{timing.Value.Height}{(timing.Value.IsInterlaced ? "i" : "p")}"
            : "unknown";
        var hdr2SdrToken = hdr2SdrState.HasValue
            ? (hdr2SdrState.Value == 1 ? "on" : "off")
            : "unknown";

        return string.Join(
            ":",
            "nativexu",
            $"vic={(vicCode.HasValue ? vicCode.Value.ToString(CultureInfo.InvariantCulture) : "unknown")}",
            resolutionToken,
            FormatFrameRate(frameRateExact),
            hdrInfo.IsHdr switch
            {
                true => "hdr",
                false => "sdr",
                _ => "unknown"
            },
            $"vfreq={(vfreqHz100.HasValue ? vfreqHz100.Value.ToString(CultureInfo.InvariantCulture) : "unknown")}",
            aviInfoFrame.ColorSpace ?? "unknown-space",
            aviInfoFrame.Colorimetry ?? "unknown-color",
            $"quant={aviInfoFrame.Quantization ?? "unknown"}",
            $"hdr2sdr={hdr2SdrToken}",
            $"eotf={(hdrInfo.Eotf.HasValue ? hdrInfo.Eotf.Value.ToString(CultureInfo.InvariantCulture) : "unknown")}",
            $"fw={systemInfo ?? "unknown"}");
    }

    private static string AppendExtendedDiagnostics(
        string baseSummary,
        in NativeXuSnapshotCommandResults results)
    {
        var sb = new StringBuilder(baseSummary);

        AppendResultField(sb, "audiofmt", results.AudioFormat, FormatByte);
        AppendResultField(sb, "audiosrate", results.AudioSamplingRate, FormatByte);
        AppendResultField(sb, "inputsrc", results.InputSource, FormatByte);
        AppendResultField(sb, "usbproto", results.UsbHostProtocol, FormatInt32);
        AppendResultField(sb, "usbcdc", results.UsbCdc, FormatByte);
        AppendResultField(sb, "usblinkst", results.UsbLinkState, FormatByte);
        AppendResultField(sb, "usbspeed", results.UsbForceSpeed, FormatByte);
        AppendResultField(sb, "txhpd", results.TxHpd, FormatInt32);
        AppendResultField(sb, "txvrr", results.TxVrr, FormatInt32);
        AppendResultField(sb, "uvctiming", results.UvcOutputTiming, FormatHex);
        AppendResultField(sb, "uvcfmt", results.UvcVideoFormat, FormatByte);
        AppendResultField(sb, "uvcerr", results.UvcErrStatus, FormatByte);
        AppendResultField(sb, "hdcpmode", results.HdcpMode, FormatByte);
        AppendResultField(sb, "hdcpver", results.HdcpVersion, FormatHex);
        AppendResultField(sb, "rxtxhdcp", results.RxTxHdcpVersion, FormatInt16);
        AppendResultField(sb, "hdr2sdrext", results.Hdr2SdrExtended, FormatInt32);
        AppendResultField(sb, "hdr2sdrcolor", results.Hdr2SdrColorParam, FormatInt32);
        AppendResultField(sb, "colorrangesetting", results.ColorRangeSetting, FormatByte);
        AppendResultField(sb, "vtem", results.Vtem, FormatInt16);
        AppendResultField(sb, "biterr", results.BitError, FormatInt64);
        AppendResultField(sb, "rawtiming", results.RawTiming, FormatHex);

        return sb.ToString();
    }

    private static void AppendResultField(StringBuilder sb, string key, AtCommandResult result, Func<byte[], string> formatter)
    {
        sb.Append(':');
        sb.Append(key);
        sb.Append('=');
        if (result.Success && result.Response.Length > 0)
        {
            sb.Append(formatter(result.Response));
        }
        else
        {
            sb.Append("n/a");
        }
    }

    private static string FormatByte(byte[] data)
        => data.Length >= 1 ? data[0].ToString(CultureInfo.InvariantCulture) : "n/a";

    private static string FormatInt16(byte[] data)
        => data.Length >= 2 ? BitConverter.ToInt16(data, 0).ToString(CultureInfo.InvariantCulture) : "n/a";

    private static string FormatInt32(byte[] data)
        => data.Length >= 4 ? BitConverter.ToInt32(data, 0).ToString(CultureInfo.InvariantCulture) : "n/a";

    private static string FormatInt64(byte[] data)
        => data.Length >= 8 ? BitConverter.ToInt64(data, 0).ToString(CultureInfo.InvariantCulture) : "n/a";

    private static string FormatHex(byte[] data)
        => data.Length > 0 ? Convert.ToHexString(data) : "n/a";

    private static string FormatFrameRate(double? value)
        => value.HasValue && value.Value > 0
            ? value.Value.ToString("0.###", CultureInfo.InvariantCulture)
            : "unknown";

    private static IReadOnlyList<SourceTelemetryDetailEntry> BuildDetailEntries(
        AviInfoFrameInfo aviInfoFrame,
        HdrMetadataInfo hdrInfo,
        byte? hdr2SdrState,
        in NativeXuSnapshotCommandResults results,
        AtCommandResult effectiveInputSource,
        int? vicCode,
        int? vfreqHz100)
    {
        var details = new List<SourceTelemetryDetailEntry>();

        // Rows follow the signal path so the stats dock reads top to bottom: the HDMI
        // signal and link entering the card, the card's color processing, its UVC/USB
        // side toward the host, then audio and firmware. Each group stays contiguous;
        // the dock starts a new group header whenever the group name changes.
        AddDetail(details, "HDMI Signal", "VIC", vicCode?.ToString(CultureInfo.InvariantCulture));
        AddDetail(details, "HDMI Signal", "Vert Freq", vfreqHz100.HasValue ? $"{vfreqHz100.Value / 100.0:0.##} Hz" : null, vfreqHz100?.ToString(CultureInfo.InvariantCulture));
        AddDetail(details, "HDMI Signal", "Video Format", aviInfoFrame.ColorSpace);
        AddDetail(details, "HDMI Signal", "Colorimetry", aviInfoFrame.Colorimetry);
        AddDetail(details, "HDMI Signal", "Quantization", aviInfoFrame.Quantization);
        AddDetail(
            details,
            "HDMI Signal",
            "HDR Transfer",
            ResolveHdrTransferFunction(hdrInfo.Eotf),
            hdrInfo.Eotf?.ToString(CultureInfo.InvariantCulture));

        AddAtDetail(details, "HDMI Link / HDCP", "HDCP Mode", results.HdcpMode, FormatHdcpModeDetail);
        AddAtDetail(details, "HDMI Link / HDCP", "HDCP Version", results.HdcpVersion, FormatHdcpVersionDetail);
        AddAtDetail(details, "HDMI Link / HDCP", "RX/TX HDCP", results.RxTxHdcpVersion, FormatRxTxHdcpVersionDetail);
        AddAtDetail(details, "HDMI Link / HDCP", "TX Hot Plug", results.TxHpd, FormatModeInt32Detail);
        AddAtDetail(details, "HDMI Link / HDCP", "TX EDID Valid", results.TxEdidValid, FormatValidByteDetail);
        AddAtDetail(details, "HDMI Link / HDCP", "TX VRR", results.TxVrr, FormatModeInt32Detail);

        AddDetail(
            details,
            "Color Processing",
            "HDR to SDR",
            hdr2SdrState switch
            {
                0 => "Off",
                1 => "On",
                _ => null
            },
            hdr2SdrState?.ToString(CultureInfo.InvariantCulture));
        AddAtDetail(details, "Color Processing", "HDR2SDR Status", results.Hdr2SdrExtended, FormatModeInt32Detail);
        AddAtDetail(details, "Color Processing", "HDR2SDR Color", results.Hdr2SdrColorParam, FormatHexDetail);
        AddAtDetail(details, "Color Processing", "Color Range", results.ColorRangeSetting, FormatCodeByteDetail);

        AddAtDetail(details, TelemetryLabels.GroupCaptureCard, "UVC Format", results.UvcVideoFormat, FormatHexDetail);
        AddAtDetail(details, TelemetryLabels.GroupCaptureCard, "UVC Timing", results.UvcOutputTiming, FormatHexDetail);
        AddAtDetail(details, TelemetryLabels.GroupCaptureCard, "UVC Error", results.UvcErrStatus, FormatCodeByteDetail);

        AddAtDetail(details, "USB Link", "USB Protocol", results.UsbHostProtocol, FormatUsbHostProtocolDetail);
        AddAtDetail(details, "USB Link", "USB Speed", results.UsbForceSpeed, FormatCodeByteDetail);
        AddAtDetail(details, "USB Link", "USB Link State", results.UsbLinkState, FormatCodeByteDetail);
        AddAtDetail(details, "USB Link", "USB CDC", results.UsbCdc, FormatCodeByteDetail);

        AddAtDetail(details, TelemetryLabels.GroupAudioInput, "Input Source", effectiveInputSource, FormatInputSourceDetail);
        AddAtDetail(details, TelemetryLabels.GroupAudioInput, "Audio Format", results.AudioFormat, FormatAudioFormatDetail);
        AddAtDetail(details, TelemetryLabels.GroupAudioInput, "Audio Sample Rate", results.AudioSamplingRate, FormatAudioSampleRateDetail);
        AddAtDetail(details, TelemetryLabels.GroupAudioInput, TelemetryLabels.AdcAnalog, results.AdcOnOff, FormatOnOffByteDetail);
        AddAtDetail(details, TelemetryLabels.GroupAudioInput, "ADC Gain", results.AdcVolumeGain, FormatDecimalInt16Detail);

        AddAtDetail(details, "Audio / USB", "UAC Volume", results.UacVolumeGain, FormatDecimalInt16Detail);
        AddAtDetail(details, "Audio / USB", "UAC Out1 Mute", results.UacOut1Mute, FormatMuteByteDetail);
        AddAtDetail(details, "Audio / USB", "UAC Out2 Mute", results.UacOut2Mute, FormatMuteByteDetail);
        AddAtDetail(details, "Audio / USB", "UAC Out2 Mixer", results.UacOut2MixerSource, FormatDecimalInt16Detail);

        AddAtDetail(details, "Firmware / Raw", "Customer Version", results.CustomerVersion, FormatAsciiOrHexDetail);
        AddAtDetail(details, "Firmware / Raw", "Rescue Version", results.RescueVersion, FormatDecimalInt32Detail);
        AddAtDetail(details, "Firmware / Raw", "Raw Timing", results.RawTiming, FormatHexDetail);

        return details;
    }

    private static void AddDetail(
        ICollection<SourceTelemetryDetailEntry> details,
        string group,
        string label,
        string? value,
        string? rawValue = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var displayValue = string.IsNullOrWhiteSpace(rawValue) || string.Equals(value, rawValue, StringComparison.OrdinalIgnoreCase)
            ? value
            : $"{value} ({rawValue})";

        details.Add(new SourceTelemetryDetailEntry(group, label, displayValue, rawValue));
    }

    private static void AddAtDetail(
        ICollection<SourceTelemetryDetailEntry> details,
        string group,
        string label,
        AtCommandResult result,
        Func<byte[], (string Value, string? RawValue)> formatter)
    {
        if (result.Name == null)
        {
            return;
        }

        if (!result.Success || result.Response.Length == 0)
        {
            details.Add(new SourceTelemetryDetailEntry(group, label, "Unavailable", result.FailureStage));
            return;
        }

        var formatted = formatter(result.Response);
        AddDetail(details, group, label, formatted.Value, formatted.RawValue);
    }

    private static string? TryFormatAtDetailValue(
        AtCommandResult result,
        Func<byte[], (string Value, string? RawValue)> formatter)
    {
        if (!result.Success || result.Response.Length == 0)
        {
            return null;
        }

        return BuildDisplayValue(formatter(result.Response));
    }

    private static string? ResolveHdrTransferFunction(byte? eotf)
        => eotf switch
        {
            0 => "SDR",
            1 => "Traditional HDR",
            2 => "HDR10 / PQ",
            3 => "HLG",
            _ => eotf.HasValue ? "Unknown" : null
        };

    private static string? BuildDisplayValue((string Value, string? RawValue) formatted)
    {
        if (string.IsNullOrWhiteSpace(formatted.Value))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(formatted.RawValue) ||
               string.Equals(formatted.Value, formatted.RawValue, StringComparison.OrdinalIgnoreCase)
            ? formatted.Value
            : $"{formatted.Value} ({formatted.RawValue})";
    }

    /// <summary>
    /// Validates flash audio data: [source, 0x80, gainByte, 0xAA, 0x55, ...].
    /// Byte[2] is the gain value (0x00-0xFF), NOT part of the magic signature.
    /// </summary>
    private static bool IsValidFlashAudioData(AtCommandResult flashResult)
        => flashResult.Success && flashResult.Response.Length >= 5 &&
           flashResult.Response[1] == 0x80 &&
           flashResult.Response[3] == 0xAA && flashResult.Response[4] == 0x55;

    /// <summary>
    /// Resolves the audio input source from flash proprietary data (AT 0x52).
    /// The flash response contains 0x80, the gain byte, 0xAA, 0x55 at bytes 1-4
    /// and the source byte at offset 0: 0x00=HDMI, 0x01=Analog.
    /// Falls back to the AT 0x35 telemetry value if flash read fails.
    /// </summary>
    private static string? ResolveAudioInputSource(AtCommandResult flashResult, string? fallback)
    {
        if (IsValidFlashAudioData(flashResult))
        {
            return flashResult.Response[0] == 0 ? DeviceAudioMode.Hdmi : DeviceAudioMode.Analog;
        }

        return fallback;
    }

    private static SourceAudioInputMode? ResolveAudioInputMode(AtCommandResult flashResult, AtCommandResult inputSourceResult)
    {
        if (IsValidFlashAudioData(flashResult))
        {
            return flashResult.Response[0] == 0 ? SourceAudioInputMode.Hdmi : SourceAudioInputMode.Analog;
        }

        if (inputSourceResult.Success && inputSourceResult.Response.Length >= 1)
        {
            return inputSourceResult.Response[0] == 0 ? SourceAudioInputMode.Hdmi : SourceAudioInputMode.Analog;
        }

        return null;
    }

    private static string ResolveSnapshotAudioInputOrigin(
        AtCommandResult flashAudioResult,
        AtCommandResult inputSourceResult,
        bool useDetailedAudioInputOrigin)
    {
        if (useDetailedAudioInputOrigin)
        {
            return flashAudioResult.Success && flashAudioResult.Response.Length >= 5
                ? $"NativeXu:Flash=0x{flashAudioResult.Response[0]:X2}"
                : (inputSourceResult.Success && inputSourceResult.Response.Length >= 1
                    ? $"NativeXu:InputSource={inputSourceResult.Response[0]}"
                    : "not-implemented");
        }

        return flashAudioResult.Success && flashAudioResult.Response.Length >= 5
            ? "nativexu-flash-audio"
            : (inputSourceResult.Success ? "nativexu-input-source" : "unknown");
    }

    private static int? ResolveAnalogGainByte(AtCommandResult flashResult)
        => IsValidFlashAudioData(flashResult)
            ? flashResult.Response[2]
            : null;

    private static IReadOnlyList<SourceTelemetryDetailEntry> AppendFlashAudioAnalogGainDetail(
        IReadOnlyList<SourceTelemetryDetailEntry> detailEntries,
        AtCommandResult flashResult)
    {
        var analogGainByte = ResolveAnalogGainByte(flashResult);
        if (!analogGainByte.HasValue)
        {
            return detailEntries;
        }

        var mutable = new List<SourceTelemetryDetailEntry>(detailEntries);
        var lastAudioIdx = mutable.FindLastIndex(d => d.Group == TelemetryLabels.GroupAudioInput);
        var insertIdx = lastAudioIdx >= 0 ? lastAudioIdx + 1 : mutable.Count;
        mutable.Insert(insertIdx,
            new SourceTelemetryDetailEntry(
                TelemetryLabels.GroupAudioInput,
                TelemetryLabels.AnalogGain,
                FormatAnalogGainDisplayValue((byte)analogGainByte.Value),
                analogGainByte.Value.ToString(CultureInfo.InvariantCulture)));
        return mutable;
    }

    private static string FormatAnalogGainDisplayValue(byte gainByte)
    {
        var y = gainByte / 255.0;
        var gainPct = (Math.Exp(4.0 * y) - 1.0) / (Math.Exp(4.0) - 1.0) * 100.0;
        return $"0x{gainByte:X2} ({gainPct:0}%)";
    }

    private static (string Value, string? RawValue) FormatInputSourceDetail(byte[] data)
    {
        var raw = data[0].ToString(CultureInfo.InvariantCulture);
        var value = data[0] switch
        {
            0 => DeviceAudioMode.Hdmi,
            1 => DeviceAudioMode.Analog,
            _ => "Unknown"
        };
        return (value, raw);
    }

    private static (string Value, string? RawValue) FormatAudioFormatDetail(byte[] data)
    {
        var raw = data[0].ToString(CultureInfo.InvariantCulture);
        return ("Unknown", raw);
    }

    private static (string Value, string? RawValue) FormatAudioSampleRateDetail(byte[] data)
    {
        var raw = data[0].ToString(CultureInfo.InvariantCulture);
        return ("Unknown", raw);
    }

    private static (string Value, string? RawValue) FormatUsbHostProtocolDetail(byte[] data)
    {
        if (data.Length < 4)
        {
            return ("Unavailable", null);
        }

        var rawValue = BitConverter.ToInt32(data, 0);
        var raw = rawValue.ToString(CultureInfo.InvariantCulture);
        var value = rawValue switch
        {
            0 => "Undefined",
            1 => "Bulk",
            2 => "Isochronous",
            _ => "Unknown"
        };
        return (value, raw);
    }

    private static (string Value, string? RawValue) FormatHdcpModeDetail(byte[] data)
    {
        var raw = data[0].ToString(CultureInfo.InvariantCulture);
        return ("Unknown", raw);
    }

    private static (string Value, string? RawValue) FormatHdcpVersionDetail(byte[] data)
    {
        var raw = Convert.ToHexString(data);
        return (raw, raw);
    }

    private static (string Value, string? RawValue) FormatRxTxHdcpVersionDetail(byte[] data)
    {
        if (data.Length < 2)
        {
            return ("Unavailable", null);
        }

        var raw = BitConverter.ToInt16(data, 0).ToString(CultureInfo.InvariantCulture);
        return ("Unknown", raw);
    }

    private static (string Value, string? RawValue) FormatCodeByteDetail(byte[] data)
    {
        var raw = data[0].ToString(CultureInfo.InvariantCulture);
        return ($"Code {raw}", raw);
    }

    private static (string Value, string? RawValue) FormatOnOffByteDetail(byte[] data)
    {
        var raw = data[0].ToString(CultureInfo.InvariantCulture);
        var value = data[0] switch
        {
            0 => "Off",
            1 => "On",
            _ => "Unknown"
        };
        return (value, raw);
    }

    private static (string Value, string? RawValue) FormatMuteByteDetail(byte[] data)
    {
        var raw = data[0].ToString(CultureInfo.InvariantCulture);
        var value = data[0] switch
        {
            0 => "Unmuted",
            1 => "Muted",
            _ => "Unknown"
        };
        return (value, raw);
    }

    private static (string Value, string? RawValue) FormatValidByteDetail(byte[] data)
    {
        var raw = data[0].ToString(CultureInfo.InvariantCulture);
        var value = data[0] switch
        {
            0 => "Invalid",
            1 => "Valid",
            _ => "Unknown"
        };
        return (value, raw);
    }

    private static (string Value, string? RawValue) FormatDecimalInt16Detail(byte[] data)
    {
        if (data.Length < 2)
        {
            return ("Unavailable", null);
        }

        var raw = BitConverter.ToInt16(data, 0).ToString(CultureInfo.InvariantCulture);
        return (raw, raw);
    }

    private static (string Value, string? RawValue) FormatDecimalInt32Detail(byte[] data)
    {
        if (data.Length < 4)
        {
            return ("Unavailable", null);
        }

        var raw = BitConverter.ToInt32(data, 0).ToString(CultureInfo.InvariantCulture);
        return (raw, raw);
    }

    private static (string Value, string? RawValue) FormatModeInt16Detail(byte[] data)
    {
        if (data.Length < 2)
        {
            return ("Unavailable", null);
        }

        var raw = BitConverter.ToInt16(data, 0).ToString(CultureInfo.InvariantCulture);
        return ($"Mode {raw}", raw);
    }

    private static (string Value, string? RawValue) FormatModeInt32Detail(byte[] data)
    {
        if (data.Length < 4)
        {
            return ("Unavailable", null);
        }

        var raw = BitConverter.ToInt32(data, 0).ToString(CultureInfo.InvariantCulture);
        return ($"Mode {raw}", raw);
    }

    private static (string Value, string? RawValue) FormatHexDetail(byte[] data)
    {
        var raw = Convert.ToHexString(data);
        return (raw, raw);
    }

    private static (string Value, string? RawValue) FormatAsciiOrHexDetail(byte[] data)
    {
        var raw = Convert.ToHexString(data);
        var ascii = TryDecodePrintableAscii(data);
        return string.IsNullOrWhiteSpace(ascii)
            ? (raw, raw)
            : (ascii, raw);
    }

    /// <summary>
    /// Sends an AT SET command to the Realtek chip. Opens its own KS handle.
    /// </summary>
    public static async Task<bool> SendAtSetCommandAsync(
        CaptureDevice? device,
        int cmdCode,
        byte[] inputData,
        CancellationToken cancellationToken = default)
    {
        if (device == null || string.IsNullOrWhiteSpace(device.Id))
        {
            return false;
        }

        if (!NativeXuDeviceSupport.TryGetSupported4kXIds(device, out _, out _))
        {
            return false;
        }

        if (!NativeXuDeviceSupport.HasSelectedInterface(device, "SET"))
        {
            return false;
        }

        var gateAcquired = false;
        try
        {
            gateAcquired = await NativeXuDeviceSupport.TryAcquireTransportGateAsync(cancellationToken).ConfigureAwait(false);
            if (!gateAcquired)
            {
                return false;
            }

            var interfaces = NativeXuDeviceSupport.EnumerateSelectedInterfacePath(device.NativeXuInterfacePath);
            foreach (var ksInterface in interfaces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var handle = KsExtensionUnitNative.TryOpen(ksInterface.Path, out var openErrorCode);
                if (handle is null)
                {
                    Logger.Log($"NATIVEXU_OPEN_FAILED path='{ksInterface.Path}' detail='{DescribeWin32Detail(ksInterface.Path, openErrorCode)}'");
                    continue;
                }

                if (!KsExtensionUnitNative.TryReadTopologyNodes(handle, out var nodes, out var topologyError))
                {
                    Logger.Log($"NATIVEXU_TOPOLOGY_FAILED path='{ksInterface.Path}' error='{topologyError}'");
                    continue;
                }

                var nodeList = nodes;
                foreach (var node in nodeList)
                {
                    if (!node.IsDevSpecific)
                    {
                        continue;
                    }

                    var result = SendAtSetCommand(handle, node.NodeId, cmdCode, inputData, cancellationToken);
                    if (result)
                    {
                        Logger.Log($"NATIVEXU_SET_OK cmd=0x{cmdCode:X2} inputLen={inputData.Length}");
                        return true;
                    }
                }
            }

            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Log($"NATIVEXU_SET_EXCEPTION cmd=0x{cmdCode:X2} type={ex.GetType().Name} msg={ex.Message}");
            return false;
        }
        finally
        {
            if (gateAcquired)
            {
                NativeXuDeviceSupport.ReleaseTransportGate();
            }
        }
    }

    public static async Task<byte[]?> ReadAtCommandAsync(
        CaptureDevice? device,
        int cmdCode,
        string label,
        CancellationToken cancellationToken = default)
    {
        if (device == null || string.IsNullOrWhiteSpace(device.Id))
        {
            return null;
        }

        if (!NativeXuDeviceSupport.TryGetSupported4kXIds(device, out _, out _))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(device.NativeXuInterfacePath))
        {
            return null;
        }

        var gateAcquired = false;
        try
        {
            gateAcquired = await NativeXuDeviceSupport.TryAcquireTransportGateAsync(cancellationToken).ConfigureAwait(false);
            if (!gateAcquired)
            {
                return null;
            }

            var interfaces = NativeXuDeviceSupport.EnumerateSelectedInterfacePath(device.NativeXuInterfacePath);
            foreach (var ksInterface in interfaces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var handle = KsExtensionUnitNative.TryOpen(ksInterface.Path, out var openErrorCode);
                if (handle is null)
                {
                    Logger.Log($"NATIVEXU_OPEN_FAILED path='{ksInterface.Path}' detail='{DescribeWin32Detail(ksInterface.Path, openErrorCode)}'");
                    continue;
                }

                if (!KsExtensionUnitNative.TryReadTopologyNodes(handle, out var nodes, out var topologyError))
                {
                    Logger.Log($"NATIVEXU_TOPOLOGY_FAILED path='{ksInterface.Path}' error='{topologyError}'");
                    continue;
                }

                var nodeList = nodes;
                foreach (var node in nodeList)
                {
                    if (!node.IsDevSpecific)
                    {
                        continue;
                    }

                    var result = SendAtCommand(handle, node.NodeId, label, cmdCode);
                    if (result.Success)
                    {
                        return result.Response;
                    }
                }
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Log($"NATIVEXU_GET_EXCEPTION cmd=0x{cmdCode:X2} type={ex.GetType().Name} msg={ex.Message}");
            return null;
        }
        finally
        {
            if (gateAcquired)
            {
                NativeXuDeviceSupport.ReleaseTransportGate();
            }
        }
    }

    public static Task<bool> SetInputSourceAsync(
        CaptureDevice? device,
        int source,
        CancellationToken ct = default)
        => SendNamedSetCommandAsync(
            device,
            CmdSetInputSource,
            new byte[] { (byte)source },
            $"InputSource source={source}",
            ct);

    // dead-surface: nothing in the app calls the typed AT writes from here to
    // SetHpOutGainAsync. They stay as the device's write table: each pins an
    // opcode to its payload width (1-byte flags for 0x1F and 0x30, a 2-byte gain
    // for 0x66, 4-byte ints elsewhere), which a raw SendNamedSetCommandAsync
    // caller must get right and NativeXuAudioProbe's 4-byte default does not.
    public static Task<bool> SetAdcOnOffAsync(
        CaptureDevice? device,
        bool on,
        CancellationToken ct = default)
        => SendNamedSetCommandAsync(
            device,
            CmdSetAdcOnOff,
            BitConverter.GetBytes(on ? 1 : 0),
            $"AdcOnOff on={on}",
            ct);

    // dead-surface: uncalled typed AT write, kept with the write table (see SetAdcOnOffAsync).
    public static Task<bool> SetAdcVolumeGainAsync(
        CaptureDevice? device,
        int gain,
        CancellationToken ct = default)
        => SendNamedSetCommandAsync(
            device,
            CmdSetAdcVolumeGain,
            BitConverter.GetBytes(gain),
            $"AdcVolumeGain gain={gain}",
            ct);

    // dead-surface: uncalled typed AT write, kept with the write table (see SetAdcOnOffAsync).
    public static Task<bool> SetHdr2SdrOnOffAsync(
        CaptureDevice? device,
        bool on,
        CancellationToken ct = default)
        => SendNamedSetCommandAsync(
            device,
            CmdSetHdr2Sdr,
            new byte[] { on ? (byte)1 : (byte)0 },
            $"Hdr2Sdr on={on}",
            ct);

    // dead-surface: uncalled typed AT write, kept with the write table (see SetAdcOnOffAsync).
    public static Task<bool> SetLedLightAsync(
        CaptureDevice? device,
        int value,
        CancellationToken ct = default)
        => SendNamedSetCommandAsync(
            device,
            CmdSetLedLight,
            BitConverter.GetBytes(value),
            $"LedLight value={value}",
            ct);

    // dead-surface: uncalled typed AT write, kept with the write table (see SetAdcOnOffAsync).
    public static Task<bool> SetDacHpOnOffAsync(
        CaptureDevice? device,
        bool on,
        CancellationToken ct = default)
        => SendNamedSetCommandAsync(
            device,
            CmdSetDacHpOnOff,
            BitConverter.GetBytes(on ? 1 : 0),
            $"DacHpOnOff on={on}",
            ct);

    // dead-surface: uncalled typed AT write, kept with the write table (see SetAdcOnOffAsync).
    public static Task<bool> SetDacHpMuteAsync(
        CaptureDevice? device,
        bool mute,
        CancellationToken ct = default)
        => SendNamedSetCommandAsync(
            device,
            0x30,
            new byte[] { mute ? (byte)1 : (byte)0 },
            $"DacHpMute mute={mute}",
            ct);

    // dead-surface: uncalled typed AT write, kept with the write table (see SetAdcOnOffAsync).
    public static Task<bool> SetHpOutGainAsync(
        CaptureDevice? device,
        int gain,
        CancellationToken ct = default)
        => SendNamedSetCommandAsync(
            device,
            CmdSetHpOutGain,
            BitConverter.GetBytes((short)gain),
            $"HpOutGain gain={gain}",
            ct);

    public static async Task<bool> SendNamedSetCommandAsync(
        CaptureDevice? device,
        int cmdCode,
        byte[] inputData,
        string operation,
        CancellationToken cancellationToken = default)
    {
        Logger.Log(
            $"NATIVEXU_SET_REQUEST op='{operation}' cmd=0x{cmdCode:X2} " +
            $"inputLen={inputData.Length} input={GetHexPreview(inputData, inputData.Length, inputData.Length)}");
        var success = await SendAtSetCommandAsync(device, cmdCode, inputData, cancellationToken).ConfigureAwait(false);
        Logger.Log($"NATIVEXU_SET_RESULT op='{operation}' cmd=0x{cmdCode:X2} success={success}");
        return success;
    }

    /// <summary>
    /// Switches the audio input source (HDMI/Analog) using the same sequence
    /// that Elgato Studio uses: flash persistence plus I2C codec register writes.
    /// This is seamless: no USB re-enumeration, no preview interruption.
    /// DO NOT use SetInputSourceAsync (AT 0x34); it causes USB re-enumeration
    /// and can permanently corrupt firmware audio state.
    /// </summary>
    public static async Task<bool> SwitchAudioInputAsync(
        CaptureDevice? device,
        bool analog,
        byte gainByte = 0xFF,
        CancellationToken ct = default)
    {
        var sourceLabel = analog ? DeviceAudioMode.Analog : DeviceAudioMode.Hdmi;
        Logger.Log($"NATIVEXU_SWITCH_AUDIO begin source={sourceLabel} gain=0x{gainByte:X2}");

        if (device == null || string.IsNullOrWhiteSpace(device.Id))
        {
            return false;
        }

        if (!NativeXuDeviceSupport.TryGetSupported4kXIds(device, out _, out _))
        {
            return false;
        }

        if (!NativeXuDeviceSupport.HasSelectedInterface(device, "SWITCH_AUDIO"))
        {
            return false;
        }

        var gateAcquired = false;
        try
        {
            gateAcquired = await NativeXuDeviceSupport.TryAcquireTransportGateAsync(
                NativeXuDeviceSupport.DefaultTransportGateTimeoutMs * 4,
                ct).ConfigureAwait(false);
            if (!gateAcquired)
            {
                Logger.Log("NATIVEXU_SWITCH_AUDIO FAILED stage=gate_timeout");
                return false;
            }

            var interfaces = NativeXuDeviceSupport.EnumerateSelectedInterfacePath(device.NativeXuInterfacePath);
            foreach (var ksInterface in interfaces)
            {
                ct.ThrowIfCancellationRequested();
                using var handle = KsExtensionUnitNative.TryOpen(ksInterface.Path, out var openErrorCode);
                if (handle is null)
                {
                    Logger.Log($"NATIVEXU_OPEN_FAILED path='{ksInterface.Path}' detail='{DescribeWin32Detail(ksInterface.Path, openErrorCode)}'");
                    continue;
                }

                if (!KsExtensionUnitNative.TryReadTopologyNodes(handle, out var nodes, out var topologyError))
                {
                    Logger.Log($"NATIVEXU_TOPOLOGY_FAILED path='{ksInterface.Path}' error='{topologyError}'");
                    continue;
                }

                var nodeList = nodes;
                foreach (var node in nodeList)
                {
                    if (!node.IsDevSpecific)
                    {
                        continue;
                    }

                    var ok = ExecuteAudioSwitch(handle, node.NodeId, analog, gainByte, sourceLabel, ct);
                    if (ok)
                    {
                        Logger.Log($"NATIVEXU_SWITCH_AUDIO OK source={sourceLabel}");
                        return true;
                    }
                }
            }

            Logger.Log("NATIVEXU_SWITCH_AUDIO FAILED stage=no_device");
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Log($"NATIVEXU_SWITCH_AUDIO EXCEPTION type={ex.GetType().Name} msg={ex.Message}");
            return false;
        }
        finally
        {
            if (gateAcquired)
            {
                NativeXuDeviceSupport.ReleaseTransportGate();
            }
        }
    }

    /// <summary>
    /// Sets the analog input gain via I2C codec register writes plus flash persistence.
    /// The gain byte maps 0x00-0xFF (0-100%) to a 3-zone codec register configuration:
    /// Zone 1 (0x00-0x7F): digital attenuation only, regs 0x0C/0x0D = 0x80 + gain.
    /// Zone 2 (0x80-0x97): PGA gain, regs 0x0A/0x0B = gain - 0x80.
    /// Zone 3 (0x98-0xAF): PGA maxed plus output gain, regs 0x0E/0x0F = gain - 0x98.
    /// Zone 4 (0xB0-0xFF): all stages maxed (PGA=0x18, OutGain=0x18).
    /// </summary>
    public static async Task<bool> SetAnalogGainAsync(
        CaptureDevice? device,
        byte gainByte,
        bool persistFlash = true,
        CancellationToken ct = default)
    {
        var logPct = (Math.Exp(4.0 * (gainByte / 255.0)) - 1.0) / (Math.Exp(4.0) - 1.0) * 100.0;
        Logger.Log($"NATIVEXU_SET_GAIN begin gain=0x{gainByte:X2} ({logPct:0}%) flash={persistFlash}");

        if (device == null || string.IsNullOrWhiteSpace(device.Id))
        {
            return false;
        }

        if (!NativeXuDeviceSupport.TryGetSupported4kXIds(device, out _, out _))
        {
            return false;
        }

        if (!NativeXuDeviceSupport.HasSelectedInterface(device, "SET_GAIN"))
        {
            return false;
        }

        var gateAcquired = false;
        try
        {
            gateAcquired = await NativeXuDeviceSupport.TryAcquireTransportGateAsync(
                NativeXuDeviceSupport.DefaultTransportGateTimeoutMs * 4,
                ct).ConfigureAwait(false);
            if (!gateAcquired)
            {
                Logger.Log("NATIVEXU_SET_GAIN FAILED stage=gate_timeout");
                return false;
            }

            var interfaces = NativeXuDeviceSupport.EnumerateSelectedInterfacePath(device.NativeXuInterfacePath);
            foreach (var ksInterface in interfaces)
            {
                ct.ThrowIfCancellationRequested();
                using var handle = KsExtensionUnitNative.TryOpen(ksInterface.Path, out var openErrorCode);
                if (handle is null)
                {
                    Logger.Log($"NATIVEXU_OPEN_FAILED path='{ksInterface.Path}' detail='{DescribeWin32Detail(ksInterface.Path, openErrorCode)}'");
                    continue;
                }

                if (!KsExtensionUnitNative.TryReadTopologyNodes(handle, out var nodes, out var topologyError))
                {
                    Logger.Log($"NATIVEXU_TOPOLOGY_FAILED path='{ksInterface.Path}' error='{topologyError}'");
                    continue;
                }

                var nodeList = nodes;
                foreach (var node in nodeList)
                {
                    if (!node.IsDevSpecific)
                    {
                        continue;
                    }

                    var ok = ExecuteGainChange(handle, node.NodeId, gainByte, persistFlash, ct);
                    if (ok)
                    {
                        Logger.Log($"NATIVEXU_SET_GAIN OK gain=0x{gainByte:X2} flash={persistFlash}");
                        return true;
                    }
                }
            }

            Logger.Log("NATIVEXU_SET_GAIN FAILED stage=no_device");
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Log($"NATIVEXU_SET_GAIN EXCEPTION type={ex.GetType().Name} msg={ex.Message}");
            return false;
        }
        finally
        {
            if (gateAcquired)
            {
                NativeXuDeviceSupport.ReleaseTransportGate();
            }
        }
    }

    private static bool ExecuteAudioSwitch(
        SafeFileHandle handle,
        int nodeId,
        bool analog,
        byte gainByte,
        string sourceLabel,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SendAtSetCommand(handle, nodeId, CmdGpioSetParam, new byte[] { 0x00, 0x05, 0x00 }, cancellationToken))
        {
            Logger.Log("NATIVEXU_SWITCH_AUDIO FAILED stage=gpio");
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!SendAtSetCommand(handle, nodeId, CmdFlashGetCustomerProprietary, Array.Empty<byte>(), cancellationToken))
        {
            Logger.Log("NATIVEXU_SWITCH_AUDIO FAILED stage=flash_read");
            return false;
        }

        var flashData = new byte[32];
        flashData[0] = analog ? (byte)0x01 : (byte)0x00;
        flashData[1] = 0x80;
        flashData[2] = gainByte;
        flashData[3] = 0xAA;
        flashData[4] = 0x55;

        cancellationToken.ThrowIfCancellationRequested();
        if (!SendAtSetCommand(handle, nodeId, CmdFlashSetCustomerProprietary, flashData, cancellationToken))
        {
            Logger.Log("NATIVEXU_SWITCH_AUDIO FAILED stage=flash_write");
            return false;
        }

        Logger.Log($"NATIVEXU_SWITCH_AUDIO flash_ok source={sourceLabel}");

        byte reg0E = analog ? (byte)0x18 : (byte)0x98;
        byte reg0F = analog ? (byte)0x18 : (byte)0x98;
        byte reg10 = analog ? (byte)0x80 : (byte)0x00;
        byte reg11 = analog ? (byte)0x80 : (byte)0x00;

        var i2cCommands = new (int cmd, byte[] data)[]
        {
            (CmdI2cWrite, new byte[] { 0x00, 0x4A, 0x02, 0x00, 0x09, 0x42 }),
            (CmdI2cRead,  new byte[] { 0x00, 0x4A, 0x01, 0x00, 0x04, 0x01, 0x00 }),
            (CmdI2cWrite, new byte[] { 0x00, 0x4A, 0x02, 0x00, 0x03, 0xA0 }),
            (CmdI2cRead,  new byte[] { 0x00, 0x4A, 0x01, 0x00, 0x0E, 0x01, 0x00 }),
            (CmdI2cRead,  new byte[] { 0x00, 0x4A, 0x01, 0x00, 0x10, 0x01, 0x00 }),
            (CmdI2cRead,  new byte[] { 0x00, 0x4A, 0x01, 0x00, 0x04, 0x01, 0x00 }),
            (CmdI2cWrite, new byte[] { 0x00, 0x4A, 0x02, 0x00, 0x04, 0x0E }),
            (CmdI2cWrite, new byte[] { 0x00, 0x4A, 0x02, 0x00, 0x07, 0x00 }),
            (CmdI2cWrite, new byte[] { 0x00, 0x4A, 0x02, 0x00, 0x0E, reg0E }),
            (CmdI2cWrite, new byte[] { 0x00, 0x4A, 0x02, 0x00, 0x0F, reg0F }),
            (CmdI2cWrite, new byte[] { 0x00, 0x4A, 0x02, 0x00, 0x10, reg10 }),
            (CmdI2cWrite, new byte[] { 0x00, 0x4A, 0x02, 0x00, 0x11, reg11 }),
            (CmdI2cWrite, new byte[] { 0x00, 0x4A, 0x02, 0x00, 0x04, 0x0E }),
            (CmdI2cWrite, new byte[] { 0x00, 0x4A, 0x02, 0x00, 0x07, 0x00 }),
        };

        for (var i = 0; i < i2cCommands.Length; i++)
        {
            var (cmd, data) = i2cCommands[i];
            cancellationToken.ThrowIfCancellationRequested();
            if (!SendSelector4Command(handle, nodeId, cmd, data, cancellationToken))
            {
                Logger.Log($"NATIVEXU_SWITCH_AUDIO FAILED stage=i2c_{i} cmd=0x{cmd:X2}");
                return false;
            }
        }

        Logger.Log($"NATIVEXU_SWITCH_AUDIO i2c_ok source={sourceLabel} commands=14");
        return true;
    }

    private static bool ExecuteGainChange(
        SafeFileHandle handle,
        int nodeId,
        byte gainByte,
        bool persistFlash,
        CancellationToken cancellationToken)
    {
        ComputeGainRegisters(gainByte, out var pga, out var digAtt, out var outGain);

        Logger.Log($"NATIVEXU_SET_GAIN regs gain=0x{gainByte:X2} PGA=0x{pga:X2} DigAtt=0x{digAtt:X2} OutGain=0x{outGain:X2} flash={persistFlash}");

        var i2cWrites = new (byte reg, byte val)[]
        {
            (0x0A, pga),
            (0x0B, pga),
            (0x0E, outGain),
            (0x0F, outGain),
            (0x0C, digAtt),
            (0x0D, digAtt),
        };

        foreach (var (reg, val) in i2cWrites)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SendSelector4Command(
                    handle,
                    nodeId,
                    CmdI2cWrite,
                    new byte[] { 0x00, 0x4A, 0x02, 0x00, reg, val },
                    cancellationToken))
            {
                Logger.Log($"NATIVEXU_SET_GAIN FAILED stage=i2c_write_r{reg:X2}");
                return false;
            }
        }

        if (!persistFlash)
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!SendAtSetCommand(handle, nodeId, CmdFlashGetCustomerProprietary, Array.Empty<byte>(), cancellationToken))
        {
            Logger.Log("NATIVEXU_SET_GAIN FAILED stage=flash_read");
            return false;
        }

        var flashData = new byte[32];
        flashData[0] = 0x01;
        flashData[1] = 0x80;
        flashData[2] = gainByte;
        flashData[3] = 0xAA;
        flashData[4] = 0x55;

        cancellationToken.ThrowIfCancellationRequested();
        if (!SendAtSetCommand(handle, nodeId, CmdFlashSetCustomerProprietary, flashData, cancellationToken))
        {
            Logger.Log("NATIVEXU_SET_GAIN FAILED stage=flash_write");
            return false;
        }

        return true;
    }

    internal static void ComputeGainRegisters(byte gainByte, out byte pga, out byte digAtt, out byte outGain)
    {
        if (gainByte < 0x80)
        {
            pga = 0x00;
            digAtt = (byte)(0x80 + gainByte);
            outGain = 0x00;
        }
        else if (gainByte < 0x98)
        {
            pga = (byte)(gainByte - 0x80);
            digAtt = 0x00;
            outGain = 0x00;
        }
        else if (gainByte < 0xB0)
        {
            pga = 0x18;
            digAtt = 0x00;
            outGain = (byte)(gainByte - 0x98);
        }
        else
        {
            pga = 0x18;
            digAtt = 0x00;
            outGain = 0x18;
        }
    }
}
