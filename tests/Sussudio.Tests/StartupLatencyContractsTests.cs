using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Sussudio.Tests;

public sealed class StartupLatencyContractsTests
{
    private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    [Fact]
    public void SplitEncodeProbeCache_HitsOnMatchingKeyAndInvalidatesOnChangeOrCorruption()
    {
        using var directory = new TempDirectory();
        var cachePath = Path.Combine(directory.Path, "split-encode-probe-cache.json");
        var cacheType = RequireType("Sussudio.Services.Runtime.SplitEncodeProbeCache");
        var keyType = RequireType("Sussudio.Services.Runtime.SplitEncodeProbeCacheKey");
        var supportType = RequireType("Sussudio.Models.SplitEncodeSupport");
        var tryRead = cacheType.GetMethod("TryRead", StaticFlags)!;
        var tryWrite = cacheType.GetMethod("TryWrite", StaticFlags)!;

        object BuildKey(
            int protocol = 1,
            string root = @"C:\Sussudio\ffmpeg",
            string versions = "62/62/60/6",
            string driver = "32.0.15.6603|1000|123456",
            string gpu = "10DE:2684:12345678:A1:RTX 4090")
            => Activator.CreateInstance(keyType, protocol, root, versions, driver, gpu)!;

        (bool Hit, bool TwoWay, bool ThreeWay) Read(object key)
        {
            var args = new object?[] { cachePath, key, null };
            var hit = (bool)tryRead.Invoke(null, args)!;
            if (!hit)
            {
                return (false, false, false);
            }

            var support = args[2]!;
            return (
                true,
                (bool)supportType.GetProperty("Supports2Way")!.GetValue(support)!,
                (bool)supportType.GetProperty("Supports3Way")!.GetValue(support)!);
        }

        var baselineKey = BuildKey();
        Assert.False(Read(baselineKey).Hit);

        var writtenSupport = Activator.CreateInstance(supportType, true, false)!;
        tryWrite.Invoke(null, new[] { cachePath, baselineKey, writtenSupport });

        var hit = Read(baselineKey);
        Assert.True(hit.Hit);
        Assert.True(hit.TwoWay);
        Assert.False(hit.ThreeWay);

        // Case-insensitive root path should still hit.
        Assert.True(Read(BuildKey(root: @"c:\sussudio\FFMPEG")).Hit);

        // Changing any component of the cache key invalidates the cached result.
        Assert.False(Read(BuildKey(protocol: 2)).Hit);
        Assert.False(Read(BuildKey(root: @"C:\Other\ffmpeg")).Hit);
        Assert.False(Read(BuildKey(versions: "63/63/61/6")).Hit);
        Assert.False(Read(BuildKey(driver: "32.0.15.7000|1024|999999")).Hit);
        Assert.False(Read(BuildKey(gpu: "10DE:2B85:00000000:A1:RTX 5090")).Hit);

        // Corrupt JSON gracefully misses rather than throwing.
        File.WriteAllText(cachePath, "{not valid json");
        Assert.False(Read(baselineKey).Hit);
    }

    [Fact]
    public void NativeXuGroup0InitialSnapshot_DecodesSignalWithoutUnavailableNoiseFromUnqueriedGroups()
    {
        var providerType = RequireType("Sussudio.Services.Telemetry.NativeXuAtCommandProvider");
        var commandType = providerType.GetNestedType("AtCommandResult", BindingFlags.NonPublic)!;
        var resultsType = providerType.GetNestedType("NativeXuSnapshotCommandResults", BindingFlags.NonPublic)!;
        var constructor = resultsType.GetConstructors().Single();
        var group0Payloads = new Dictionary<string, byte[]>
        {
            ["Vic"] = BitConverter.GetBytes(118),
            ["Vfreq"] = BitConverter.GetBytes(12000),
            ["AviInfo"] = new byte[] { 0x82, 0x02, 0x0D, 0x00, 0x60, 0xC0, 0x68, 0x00 },
            ["HdrMetadata"] = new byte[] { 0x87, 0x01, 0x1A, 0x00, 0x00 }
        };

        var arguments = constructor.GetParameters().Select(parameter =>
        {
            var name = parameter.Name!;
            if (group0Payloads.TryGetValue(name, out var payload))
            {
                return Activator.CreateInstance(commandType, new object?[] { name, 0, true, payload, null, null });
            }

            // Default unqueried AtCommandResult (Name == null, Success == false, Response == null).
            return Activator.CreateInstance(commandType);
        }).ToArray();

        var results = constructor.Invoke(arguments);
        var attempt = providerType.GetMethod("BuildSnapshotFromCommandResults", StaticFlags)!
            .Invoke(null, new object[] { results, "synthetic-interface", 3, false, false, false })!;
        var snapshot = attempt.GetType().GetProperty("Snapshot")!.GetValue(attempt)!;

        Assert.Equal(3840, snapshot.GetType().GetProperty("Width")!.GetValue(snapshot));
        Assert.Equal(2160, snapshot.GetType().GetProperty("Height")!.GetValue(snapshot));
        Assert.Equal(120.0, snapshot.GetType().GetProperty("FrameRateExact")!.GetValue(snapshot));
        Assert.Equal(false, snapshot.GetType().GetProperty("IsHdr")!.GetValue(snapshot));

        var detailEntries = ((IEnumerable)snapshot.GetType().GetProperty("DetailEntries")!.GetValue(snapshot)!)
            .Cast<object>()
            .ToArray();
        Assert.NotEmpty(detailEntries);
        Assert.DoesNotContain(
            detailEntries,
            row => string.Equals(
                row.GetType().GetProperty("DisplayValue")!.GetValue(row) as string,
                "Unavailable",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task FlashbackBufferManager_DeferredStartupHousekeepingCleansStaleSessionsAsynchronously()
    {
        using var directory = new TempDirectory();
        var staleDir = Path.Combine(directory.Path, "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(staleDir);
        var staleSegment = Path.Combine(staleDir, "fb_0001.ts");
        File.WriteAllText(staleSegment, "stale-segment-data");
        var agedUtc = DateTime.UtcNow.AddHours(-24);
        File.SetLastWriteTimeUtc(staleSegment, agedUtc);
        Directory.SetLastWriteTimeUtc(staleDir, agedUtc);

        var optionsType = RequireType("Sussudio.Models.FlashbackBufferOptions");
        var options = Activator.CreateInstance(optionsType)!;
        optionsType.GetProperty("TempDirectory")!.SetValue(options, directory.Path);
        optionsType.GetProperty("DeferStartupHousekeeping")!.SetValue(options, true);

        var bufferType = RequireType("Sussudio.Services.Flashback.FlashbackBufferManager");
        using var buffer = (IDisposable)Activator.CreateInstance(bufferType, options)!;
        bufferType.GetMethod("Initialize", InstanceFlags)!.Invoke(buffer, new object[] { "current-startup-session" });

        Assert.True((bool)bufferType.GetProperty("IsInitialized")!.GetValue(buffer)!);

        var deadline = Stopwatch.StartNew();
        while (Directory.Exists(staleDir) && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(20);
        }

        Assert.False(Directory.Exists(staleDir));
    }

    [Fact]
    public void NvmlMonitor_InitializesOffCallerThreadAndDisposesCleanly()
    {
        var monitorType = RequireType("Sussudio.Services.Gpu.NvmlMonitor");
        var demandType = RequireType("Sussudio.Services.Gpu.NvmlPollingDemand");
        var statsDockDemand = Enum.Parse(demandType, "StatsDock");

        using var monitor = (IDisposable)Activator.CreateInstance(monitorType, new object[] { 1000 })!;
        // Demand toggled right after construction should never throw even while async init is in flight.
        _ = monitorType.GetMethod("SetPollingDemand")!.Invoke(monitor, new[] { statsDockDemand, true });
        _ = monitorType.GetMethod("SetPollingDemand")!.Invoke(monitor, new[] { statsDockDemand, false });
    }

    [Fact]
    public void NativeXuAtCommandProvider_TryAdoptStartupPrewarm_AdoptsFreshMatchAndRejectsMismatchOrStale()
    {
        var providerType = RequireType("Sussudio.Services.Telemetry.NativeXuAtCommandProvider");
        var entryType = providerType.GetNestedType("StartupPrewarmEntry", BindingFlags.NonPublic)!;
        var resultsType = providerType.GetNestedType("NativeXuSnapshotCommandResults", BindingFlags.NonPublic)!;
        var deviceType = RequireType("Sussudio.Models.CaptureDevice");
        var snapshotType = RequireType("Sussudio.Models.SourceSignalTelemetrySnapshot");
        var tryAdopt = providerType.GetMethod("TryAdoptStartupPrewarm", InstanceFlags)!;

        var device = Activator.CreateInstance(deviceType)!;
        deviceType.GetProperty("Id")!.SetValue(device, @"\\?\usb#vid_0fd9&pid_009b#test");
        deviceType.GetProperty("NativeXuInterfacePath")!.SetValue(device, @"\\?\usb#vid_0fd9&pid_009b#iface");

        var snapshot = Activator.CreateInstance(snapshotType)!;
        var defaultCache = Activator.CreateInstance(resultsType)!;
        var entry = Activator.CreateInstance(
            entryType,
            new object?[] { @"\\?\usb#vid_0fd9&pid_009b#test", @"\\?\usb#vid_0fd9&pid_009b#iface", 3, defaultCache, snapshot, 1000L })!;

        var provider = Activator.CreateInstance(providerType)!;

        // Stale prewarm entry (> 5000ms) is rejected.
        Assert.False((bool)tryAdopt.Invoke(provider, new object?[] { entry, device, 7000L })!);
        Assert.False((bool)providerType.GetField("_hasInitialSignalRead", InstanceFlags)!.GetValue(provider)!);

        // Mismatched device id is rejected.
        var otherDevice = Activator.CreateInstance(deviceType)!;
        deviceType.GetProperty("Id")!.SetValue(otherDevice, @"\\?\usb#vid_0fd9&pid_009b#other");
        deviceType.GetProperty("NativeXuInterfacePath")!.SetValue(otherDevice, @"\\?\usb#vid_0fd9&pid_009b#iface");
        Assert.False((bool)tryAdopt.Invoke(provider, new object?[] { entry, otherDevice, 1500L })!);

        // Fresh matching entry is adopted and advances rolling poll to group 1.
        Assert.True((bool)tryAdopt.Invoke(provider, new object?[] { entry, device, 1500L })!);
        Assert.True((bool)providerType.GetField("_hasInitialSignalRead", InstanceFlags)!.GetValue(provider)!);
        Assert.Equal(1, (int)providerType.GetField("_rollingGroup", InstanceFlags)!.GetValue(provider)!);
        Assert.Equal(3, (int?)providerType.GetField("_rollingNodeId", InstanceFlags)!.GetValue(provider));
    }

    [Fact]
    public async Task UnifiedVideoCapture_HasDeliveredValidVideoFrame_DistinguishesArrivedFromDeliveredFrames()
    {
        var captureType = RequireType("Sussudio.Services.Capture.UnifiedVideoCapture");
        var pooledFrameType = RequireType("Sussudio.Services.Contracts.PooledVideoFrame");
        var pixelFormatType = RequireType("Sussudio.Services.Contracts.PooledVideoPixelFormat");
        var nv12Format = Enum.Parse(pixelFormatType, "Nv12");

        await using var capture = (IAsyncDisposable)Activator.CreateInstance(captureType)!;
        var hasValidProp = captureType.GetProperty("HasDeliveredValidVideoFrame", InstanceFlags)!;
        var validCountProp = captureType.GetProperty("ValidVideoFramesDelivered", InstanceFlags)!;

        Assert.False((bool)hasValidProp.GetValue(capture)!);
        Assert.Equal(0L, (long)validCountProp.GetValue(capture)!);

        // Simulating a dropped startup MJPEG packet increments _videoFramesArrived without emitting a decoded frame.
        captureType.GetField("_videoFramesArrived", InstanceFlags)!.SetValue(capture, 1L);
        Assert.False((bool)hasValidProp.GetValue(capture)!);

        // Once the MJPEG reorder emitter releases a real decoded frame, readiness flips true.
        var rentMethod = pooledFrameType.GetMethod("Rent", StaticFlags)!;
        using var frame = (IDisposable)rentMethod.Invoke(null, new object[] { 0L, 100L, 110L, 16, 16, nv12Format, 16 * 24 })!;
        captureType.GetMethod("OnMjpegPipelineFrameEmitted", InstanceFlags)!.Invoke(capture, new[] { frame });

        Assert.True((bool)hasValidProp.GetValue(capture)!);
        Assert.Equal(1L, (long)validCountProp.GetValue(capture)!);
    }

    [Fact]
    public async Task CaptureService_TryApplyRestoredRecordingFailure_GuardsAgainstNewerRecordingActivity()
    {
        var captureServiceType = RequireType("Sussudio.Services.Capture.CaptureService");
        var recoveryStateType = RequireType("Sussudio.Services.Recording.RecordingFailureRecoveryState");
        var captureGen = captureServiceType.GetMethod("CaptureRecordingActivityGeneration", InstanceFlags)!;
        var notifyStarted = captureServiceType.GetMethod("NotifyRecordingActivityStarted", InstanceFlags)!;
        var tryApply = captureServiceType.GetMethod("TryApplyRestoredRecordingFailure", InstanceFlags)!;

        var recoveryState = Activator.CreateInstance(
            recoveryStateType,
            new object?[]
            {
                @"C:\Captures\old.mp4.recording-finalization-unresolved.txt",
                @"C:\Captures\old.mp4",
                "Previous session interrupted",
                DateTimeOffset.UtcNow.AddMinutes(-5),
                (IReadOnlyList<string>)new[] { @"C:\Captures\old.mp4.tmp" }
            })!;

        // Case 1: Baseline matches and no recording activity has occurred -> applies recovered failure.
        await using (var freshService = (IAsyncDisposable)Activator.CreateInstance(captureServiceType)!)
        {
            var baselineGen = (long)captureGen.Invoke(freshService, null)!;
            Assert.True((bool)tryApply.Invoke(freshService, new object[] { recoveryState, baselineGen })!);
            Assert.Equal(@"C:\Captures\old.mp4", captureServiceType.GetField("_lastOutputPath", InstanceFlags)!.GetValue(freshService));
            Assert.Equal("Failed", captureServiceType.GetField("_lastFinalizeOutcome", InstanceFlags)!.GetValue(freshService)?.ToString());
            Assert.True((bool)captureServiceType.GetField("_lastRecordingEncodingFailed", InstanceFlags)!.GetValue(freshService)!);
        }

        // Case 2: Recording activity starts while background recovery scan is in flight -> stale recovery is skipped.
        await using (var activeService = (IAsyncDisposable)Activator.CreateInstance(captureServiceType)!)
        {
            var baselineGen = (long)captureGen.Invoke(activeService, null)!;
            notifyStarted.Invoke(activeService, null);
            captureServiceType.GetField("_lastOutputPath", InstanceFlags)!.SetValue(activeService, @"C:\Captures\newer.mp4");

            Assert.False((bool)tryApply.Invoke(activeService, new object[] { recoveryState, baselineGen })!);
            Assert.Equal(@"C:\Captures\newer.mp4", captureServiceType.GetField("_lastOutputPath", InstanceFlags)!.GetValue(activeService));
            Assert.Equal("None", captureServiceType.GetField("_lastFinalizeOutcome", InstanceFlags)!.GetValue(activeService)?.ToString());
            Assert.False((bool)captureServiceType.GetField("_lastRecordingEncodingFailed", InstanceFlags)!.GetValue(activeService)!);
        }
    }

    private static Type RequireType(string name)
        => SussudioAssembly.Load().GetType(name, throwOnError: true)!;

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "sussudio-startup-tests-" + Guid.NewGuid().ToString("N"));

        public TempDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
