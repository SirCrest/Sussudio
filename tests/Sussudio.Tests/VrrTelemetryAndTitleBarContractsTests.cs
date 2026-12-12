using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Xunit;

namespace Sussudio.Tests;

public sealed class VrrTelemetryAndTitleBarContractsTests
{
    private const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void NativeXuResolveSignalFrameRate_HoldsLockedVicRateAcrossVrrDipsAndJitter()
    {
        var providerType = RequireType("Sussudio.Services.Telemetry.NativeXuAtCommandProvider");
        var stateType = providerType.GetNestedType("SignalFrameRateState", BindingFlags.NonPublic | BindingFlags.Public)!;
        var resolve = providerType.GetMethod("ResolveSignalFrameRate", StaticFlags)!;

        (double? Rate, object State) Resolve(int? vic, int? vfreqHz100, object state)
        {
            var tuple = resolve.Invoke(null, new object?[] { vic, vfreqHz100, state })!;
            var rate = (double?)tuple.GetType().GetField("Item1")!.GetValue(tuple);
            var next = tuple.GetType().GetField("Item2")!.GetValue(tuple)!;
            return (rate, next);
        }

        var state = Activator.CreateInstance(stateType)!;

        // Initial lock on 4K60 NTSC (VIC 97, Vfreq = 59.93 Hz).
        var locked = Resolve(97, 5993, state);
        Assert.NotNull(locked.Rate);
        Assert.Equal(60000.0 / 1001.0, locked.Rate!.Value, precision: 5);

        // VRR dips (54.82 Hz, 56.59 Hz, 52.45 Hz, and even passing through 50.00 Hz or 60.00 Hz)
        // while VIC 97 remains locked must never drop to 50 fps or flip to 60.00 fps.
        foreach (var vfreq in new[] { 5482, 5659, 5245, 5000, 6000, 4810 })
        {
            var next = Resolve(97, vfreq, locked.State);
            Assert.NotNull(next.Rate);
            Assert.Equal(60000.0 / 1001.0, next.Rate!.Value, precision: 5);
            locked = next;
        }

        // Real HDMI mode change to 4K50 (VIC 96) or 4K120 (VIC 118) updates immediately.
        var mode50 = Resolve(96, 5000, locked.State);
        Assert.Equal(50.0, mode50.Rate!.Value, precision: 5);

        var mode120 = Resolve(118, 11988, mode50.State);
        Assert.Equal(120000.0 / 1001.0, mode120.Rate!.Value, precision: 5);

        // VRR dip on 4K120 (87.40 Hz or 60.00 Hz) stays locked on 119.88 fps.
        var dip120 = Resolve(118, 8740, mode120.State);
        Assert.Equal(120000.0 / 1001.0, dip120.Rate!.Value, precision: 5);

        var dipThrough60 = Resolve(118, 6000, dip120.State);
        Assert.Equal(120000.0 / 1001.0, dipThrough60.Rate!.Value, precision: 5);
    }

    [Fact]
    public void NativeXuResolveSignalFrameRate_ColdStartupDuringVrrDipUsesVicNominalAndThenLocksExactFamily()
    {
        var providerType = RequireType("Sussudio.Services.Telemetry.NativeXuAtCommandProvider");
        var stateType = providerType.GetNestedType("SignalFrameRateState", BindingFlags.NonPublic | BindingFlags.Public)!;
        var resolve = providerType.GetMethod("ResolveSignalFrameRate", StaticFlags)!;

        (double? Rate, object State) Resolve(int? vic, int? vfreqHz100, object state)
        {
            var tuple = resolve.Invoke(null, new object?[] { vic, vfreqHz100, state })!;
            var rate = (double?)tuple.GetType().GetField("Item1")!.GetValue(tuple);
            var next = tuple.GetType().GetField("Item2")!.GetValue(tuple)!;
            return (rate, next);
        }

        var initial = Activator.CreateInstance(stateType)!;

        // Cold startup mid-VRR dip (VIC 97, Vfreq = 52.45 Hz) falls back to VIC nominal 60 fps instead of 50 fps.
        var startupDip = Resolve(97, 5245, initial);
        Assert.Equal(60.0, startupDip.Rate!.Value, precision: 5);

        // Once Vfreq hits nominal 59.93 Hz, exact NTSC 59.94 is confirmed and then held across subsequent dips.
        var confirmed = Resolve(97, 5993, startupDip.State);
        Assert.Equal(60000.0 / 1001.0, confirmed.Rate!.Value, precision: 5);

        var laterDip = Resolve(97, 5482, confirmed.State);
        Assert.Equal(60000.0 / 1001.0, laterDip.Rate!.Value, precision: 5);
    }

    [Fact]
    public void NativeXuResolveSignalFrameRate_NoVicPcVrrHoldsCanonicalRateDuringNonCanonicalDips()
    {
        var providerType = RequireType("Sussudio.Services.Telemetry.NativeXuAtCommandProvider");
        var stateType = providerType.GetNestedType("SignalFrameRateState", BindingFlags.NonPublic | BindingFlags.Public)!;
        var resolve = providerType.GetMethod("ResolveSignalFrameRate", StaticFlags)!;

        (double? Rate, object State) Resolve(int? vic, int? vfreqHz100, object state)
        {
            var tuple = resolve.Invoke(null, new object?[] { vic, vfreqHz100, state })!;
            var rate = (double?)tuple.GetType().GetField("Item1")!.GetValue(tuple);
            var next = tuple.GetType().GetField("Item2")!.GetValue(tuple)!;
            return (rate, next);
        }

        var state = Activator.CreateInstance(stateType)!;

        // PC 144 Hz (no CEA VIC).
        var locked144 = Resolve(null, 14400, state);
        Assert.Equal(144.0, locked144.Rate!.Value, precision: 5);

        // Non-canonical VRR dip (94.30 Hz) stays locked on 144 Hz.
        var dip = Resolve(null, 9430, locked144.State);
        Assert.Equal(144.0, dip.Rate!.Value, precision: 5);

        // Genuine canonical switch to 60 Hz updates cleanly.
        var switched60 = Resolve(null, 6000, dip.State);
        Assert.Equal(60.0, switched60.Rate!.Value, precision: 5);
    }

    [Fact]
    public void NativeXuAtCommandProvider_TryAdoptStartupPrewarm_SeedsFrameRateLockStateFromCachedSignal()
    {
        var providerType = RequireType("Sussudio.Services.Telemetry.NativeXuAtCommandProvider");
        var entryType = providerType.GetNestedType("StartupPrewarmEntry", BindingFlags.NonPublic)!;
        var resultsType = providerType.GetNestedType("NativeXuSnapshotCommandResults", BindingFlags.NonPublic)!;
        var commandType = providerType.GetNestedType("AtCommandResult", BindingFlags.NonPublic)!;
        var deviceType = RequireType("Sussudio.Models.CaptureDevice");
        var snapshotType = RequireType("Sussudio.Models.SourceSignalTelemetrySnapshot");
        var tryAdopt = providerType.GetMethod("TryAdoptStartupPrewarm", InstanceFlags)!;

        var resultsCtor = resultsType.GetConstructors().Single();
        var args = resultsCtor.GetParameters().Select(p => p.Name switch
        {
            "Vic" => Activator.CreateInstance(commandType, new object?[] { "VIC", 0x3C, true, BitConverter.GetBytes(97), null, null }),
            "Vfreq" => Activator.CreateInstance(commandType, new object?[] { "Vfreq", 0x86, true, BitConverter.GetBytes(5993), null, null }),
            _ => Activator.CreateInstance(commandType)
        }).ToArray();
        var cache = resultsCtor.Invoke(args);

        var device = Activator.CreateInstance(deviceType)!;
        deviceType.GetProperty("Id")!.SetValue(device, @"\\?\usb#vid_0fd9&pid_009b#vrr-test");
        deviceType.GetProperty("NativeXuInterfacePath")!.SetValue(device, @"\\?\usb#vid_0fd9&pid_009b#iface");

        var snapshot = Activator.CreateInstance(snapshotType)!;
        var entry = Activator.CreateInstance(
            entryType,
            new object?[] { @"\\?\usb#vid_0fd9&pid_009b#vrr-test", @"\\?\usb#vid_0fd9&pid_009b#iface", 3, cache, snapshot, 1000L })!;

        var provider = Activator.CreateInstance(providerType)!;
        Assert.True((bool)tryAdopt.Invoke(provider, new object?[] { entry, device, 1200L })!);

        var seededState = providerType.GetField("_frameRateState", InstanceFlags)!.GetValue(provider)!;
        Assert.Equal(97, (int?)seededState.GetType().GetProperty("LastConfirmedVic")!.GetValue(seededState));
        Assert.Equal(
            60000.0 / 1001.0,
            ((double?)seededState.GetType().GetProperty("LastConfirmedVicFrameRate")!.GetValue(seededState))!.Value,
            precision: 5);
    }

    [Fact]
    public void SourceTelemetryController_IgnoresNonCanonicalFrameRateJitterOnSameResolutionAndHdr()
    {
        var controllerType = RequireType("Sussudio.Controllers.MainViewModelSourceTelemetryController");
        var snapshotType = RequireType("Sussudio.Models.SourceSignalTelemetrySnapshot");
        var isTransient = controllerType.GetMethod("IsTransientNonCanonicalFrameRateChange", StaticFlags)!;

        object BuildSnapshot(int width, int height, double fps, bool? hdr)
        {
            var snap = Activator.CreateInstance(snapshotType)!;
            snapshotType.GetProperty("Width")!.SetValue(snap, width);
            snapshotType.GetProperty("Height")!.SetValue(snap, height);
            snapshotType.GetProperty("FrameRateExact")!.SetValue(snap, fps);
            snapshotType.GetProperty("IsHdr")!.SetValue(snap, hdr);
            return snap;
        }

        const string lockedModeKey = "3840x2160@60000/1001:sdr";

        // VRR / transient non-canonical rates on same 4K SDR mode are ignored.
        Assert.True((bool)isTransient.Invoke(null, new[] { lockedModeKey, BuildSnapshot(3840, 2160, 54.82, false) })!);
        Assert.True((bool)isTransient.Invoke(null, new[] { lockedModeKey, BuildSnapshot(3840, 2160, 52.45, false) })!);
        Assert.True((bool)isTransient.Invoke(null, new[] { lockedModeKey, BuildSnapshot(3840, 2160, 56.59, false) })!);

        // Genuine canonical frame-rate changes, resolution changes, or HDR changes are NOT ignored.
        Assert.False((bool)isTransient.Invoke(null, new[] { lockedModeKey, BuildSnapshot(3840, 2160, 50.0, false) })!);
        Assert.False((bool)isTransient.Invoke(null, new[] { lockedModeKey, BuildSnapshot(3840, 2160, 120.0, false) })!);
        Assert.False((bool)isTransient.Invoke(null, new[] { lockedModeKey, BuildSnapshot(1920, 1080, 54.82, false) })!);
        Assert.False((bool)isTransient.Invoke(null, new[] { lockedModeKey, BuildSnapshot(3840, 2160, 54.82, true) })!);
        Assert.False((bool)isTransient.Invoke(null, new object?[] { null, BuildSnapshot(3840, 2160, 54.82, false) })!);
    }

    [Fact]
    public void TitleBarIncludesBuildDateIndicatorAndFormatsInvariantly()
    {
        var mainWindowPath = Path.Combine(RuntimeContractSource.GetRepoRoot(), "Sussudio", "MainWindow.xaml");
        var document = XDocument.Load(mainWindowPath);

        var titleBar = document
            .Descendants()
            .Single(e => (string?)e.Attribute(XamlNs + "Name") == "CustomTitleBar");
        var buildDateText = titleBar
            .Descendants()
            .Single(e => (string?)e.Attribute(XamlNs + "Name") == "TitleBarBuildDateText");

        Assert.Equal("{StaticResource GxText3Brush}", (string?)buildDateText.Attribute("Foreground"));

        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var controllerType = RequireType("Sussudio.Controllers.WindowTitleController");
            var formatLabel = controllerType.GetMethod("FormatBuildDateLabel", StaticFlags)!;

            var buildTime = new DateTime(2026, 12, 11, 16, 25, 10, DateTimeKind.Local);
            Assert.Equal("build 2026-12-11 16:25:10", formatLabel.Invoke(null, new object?[] { buildTime }));
            Assert.Equal(string.Empty, formatLabel.Invoke(null, new object?[] { DateTime.MinValue }));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    private static Type RequireType(string fullName)
        => SussudioAssembly.Load().GetType(fullName, throwOnError: true)!;
}
