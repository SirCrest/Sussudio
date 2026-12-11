using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Sussudio.Models;
using Sussudio.Services.Audio;
using Sussudio.Services.Contracts;
using Sussudio.Services.NativeXu;
using Sussudio.Services.Runtime;
using Sussudio.Services.Telemetry;

namespace Sussudio.Services.Capture;

// Serializable cache entry for one media mode exposed by a capture device.
// The cache avoids slow full Media Foundation enumeration on every startup,
// but DeviceService still refreshes from live devices when the cache is absent
// or stale.
internal sealed class CachedMediaFormat
{
    public uint Width { get; set; }
    public uint Height { get; set; }
    public double FrameRate { get; set; }
    public uint FrameRateNumerator { get; set; }
    public uint FrameRateDenominator { get; set; }
    public string PixelFormat { get; set; } = string.Empty;
    public bool IsHdr { get; set; }
}

internal sealed class DeviceFormatCacheFile
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public bool IsHdrCapable { get; set; }
    public DateTimeOffset CachedAtUtc { get; set; }
    public int FormatCount { get; set; }
    public List<CachedMediaFormat> Formats { get; set; } = new();
}

[JsonSerializable(typeof(DeviceFormatCacheFile))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class DeviceFormatCacheJsonContext : JsonSerializerContext;

// Enumerates capture/audio devices and builds the format lists shown by the UI.
// It is the boundary between slow native discovery and view-model option state,
// so it owns cache hydration, capability filtering, and friendly labels.
public class DeviceService
{
    private const int FormatProbeConcurrency = 2;
    private const int WarmCacheBackgroundFormatProbeDelayMs = 2500;
    private const string PreferredNativeXuInterfaceFragment = "{65e8773d-8f56-11d0-a3b9-00a0c9223196}";
    private static int _startupPrewarmStarted;
    private static Task<(DeviceDiscoveryResult Result, string Summary)>? _prewarmedStartupDiscoveryTask;
    private readonly SemaphoreSlim _formatProbeGate = new(FormatProbeConcurrency, FormatProbeConcurrency);
    private readonly Func<Task<List<MfDeviceEnumerator.MfVideoDeviceInfo>>> _enumerateVideoDevicesAsync;
    private readonly Func<Task<List<AudioInputDevice>>> _enumerateAudioCaptureEndpointsAsync;
    private readonly Func<string, Task<List<MediaFormat>>> _probeVideoFormatsAsync;
    private readonly bool _allowPrewarmedStartupDiscovery;

    internal static void BeginStartupPrewarm()
    {
        if (Interlocked.Exchange(ref _startupPrewarmStarted, 1) != 0)
        {
            return;
        }

        _prewarmedStartupDiscoveryTask = Task.Run(async () =>
        {
            var service = new DeviceService(
                MfDeviceEnumerator.EnumerateVideoDevicesAsync,
                MfDeviceEnumerator.EnumerateAudioCaptureEndpointsAsync,
                MfDeviceEnumerator.ProbeVideoFormatsAsync,
                allowPrewarmedStartupDiscovery: false);
            var result = await service.EnumerateCaptureDeviceDiscoveryAsync(waitForFormatProbes: false)
                .ConfigureAwait(false);
            StartupTiming.MarkOnce("prewarm_devices_done");
            if (result.Succeeded && result.CaptureDevices.Count > 0)
            {
                var savedDeviceId = SettingsService.TryPeekPrewarmedSelectedDeviceId();
                var targetDevice = (!string.IsNullOrWhiteSpace(savedDeviceId)
                    ? result.CaptureDevices.FirstOrDefault(d =>
                        string.Equals(d.Id, savedDeviceId, StringComparison.OrdinalIgnoreCase))
                    : null)
                    ?? result.CaptureDevices[0];
                NativeXuAtCommandProvider.BeginStartupPrewarm(
                    targetDevice,
                    detail => StartupTiming.MarkOnce("prewarm_nativexu_done", detail));
            }
            return (result, service.LastDiscoverySummary);
        });
    }

    public DeviceService()
        : this(
            MfDeviceEnumerator.EnumerateVideoDevicesAsync,
            MfDeviceEnumerator.EnumerateAudioCaptureEndpointsAsync,
            MfDeviceEnumerator.ProbeVideoFormatsAsync,
            allowPrewarmedStartupDiscovery: true)
    {
    }

    internal DeviceService(
        Func<Task<List<MfDeviceEnumerator.MfVideoDeviceInfo>>> enumerateVideoDevicesAsync,
        Func<Task<List<AudioInputDevice>>> enumerateAudioCaptureEndpointsAsync)
        : this(enumerateVideoDevicesAsync, enumerateAudioCaptureEndpointsAsync, MfDeviceEnumerator.ProbeVideoFormatsAsync, allowPrewarmedStartupDiscovery: false)
    {
    }

    internal DeviceService(
        Func<Task<List<MfDeviceEnumerator.MfVideoDeviceInfo>>> enumerateVideoDevicesAsync,
        Func<Task<List<AudioInputDevice>>> enumerateAudioCaptureEndpointsAsync,
        Func<string, Task<List<MediaFormat>>> probeVideoFormatsAsync)
        : this(enumerateVideoDevicesAsync, enumerateAudioCaptureEndpointsAsync, probeVideoFormatsAsync, allowPrewarmedStartupDiscovery: false)
    {
    }

    private DeviceService(
        Func<Task<List<MfDeviceEnumerator.MfVideoDeviceInfo>>> enumerateVideoDevicesAsync,
        Func<Task<List<AudioInputDevice>>> enumerateAudioCaptureEndpointsAsync,
        Func<string, Task<List<MediaFormat>>> probeVideoFormatsAsync,
        bool allowPrewarmedStartupDiscovery)
    {
        _enumerateVideoDevicesAsync = enumerateVideoDevicesAsync ?? throw new ArgumentNullException(nameof(enumerateVideoDevicesAsync));
        _enumerateAudioCaptureEndpointsAsync = enumerateAudioCaptureEndpointsAsync ?? throw new ArgumentNullException(nameof(enumerateAudioCaptureEndpointsAsync));
        _probeVideoFormatsAsync = probeVideoFormatsAsync ?? throw new ArgumentNullException(nameof(probeVideoFormatsAsync));
        _allowPrewarmedStartupDiscovery = allowPrewarmedStartupDiscovery;
    }

    private static readonly string[] PreferredDeviceNames =
    {
        "Game Capture Neo",
        "HD60 S+",
        "HD60 X",
        "4K60 Pro",
        "4K X",
        "4K S",
    };

    private static readonly string[] CaptureKeywords =
    {
        "elgato",
        "capture",
        "hdmi",
        "4k",
        "stream",
        "usb video"
    };

    private static readonly string[] ModelHints =
    {
        "4k x",
        "4k s",
        "4k60",
        "hd60 s+",
        "hd60",
        "neo",
        "pro"
    };

    private static readonly Regex TokenizeRegex = new("[A-Za-z0-9\\+]+", RegexOptions.Compiled);

    public string LastDiscoverySummary { get; private set; } = "No discovery run yet";
    public event EventHandler<DeviceFormatProbeCompletedEventArgs>? FormatProbeCompleted;

    /// <exception cref="InvalidOperationException">Device enumeration failed; an empty collection represents only a successful scan.</exception>
    public async Task<ObservableCollection<CaptureDevice>> EnumerateVideoCaptureDevicesAsync(bool waitForFormatProbes = true)
    {
        var discovery = await EnumerateCaptureDeviceDiscoveryAsync(waitForFormatProbes).ConfigureAwait(false);
        if (!discovery.Succeeded)
        {
            throw new InvalidOperationException(discovery.Error);
        }

        return discovery.CaptureDevices;
    }

    // Native delegates can block before returning a task. Keep the entire scan,
    // including XU lookup and cache hydration, on an MTA thread-pool worker.
    public async Task<DeviceDiscoveryResult> EnumerateCaptureDeviceDiscoveryAsync(bool waitForFormatProbes = true)
    {
        if (_allowPrewarmedStartupDiscovery && !waitForFormatProbes)
        {
            var prewarmedTask = Interlocked.Exchange(ref _prewarmedStartupDiscoveryTask, null);
            if (prewarmedTask != null)
            {
                var prewarmed = await prewarmedTask.ConfigureAwait(false);
                LastDiscoverySummary = prewarmed.Summary;
                StartupTiming.MarkOnce("devices_discovered", "prewarmed=true");
                return prewarmed.Result;
            }
        }

        var result = await Task.Run(() => EnumerateCaptureDeviceDiscoveryOnWorkerAsync(waitForFormatProbes)).ConfigureAwait(false);
        if (_allowPrewarmedStartupDiscovery)
        {
            StartupTiming.MarkOnce("devices_discovered", "prewarmed=false");
        }
        return result;
    }

    public Task<List<AudioInputDevice>> EnumerateAudioCaptureEndpointsAsync()
        => Task.Run(_enumerateAudioCaptureEndpointsAsync);

    private async Task<DeviceDiscoveryResult> EnumerateCaptureDeviceDiscoveryOnWorkerAsync(bool waitForFormatProbes)
    {
        var discoveryStopwatch = Stopwatch.StartNew();
        var discovered = new ObservableCollection<CaptureDevice>();
        var noAudioDevices = Array.Empty<AudioInputDevice>();

        List<MfDeviceEnumerator.MfVideoDeviceInfo> videoDevices;
        List<AudioInputDevice> audioDevices;
        try
        {
            var videoTask = _enumerateVideoDevicesAsync();
            var audioTask = _enumerateAudioCaptureEndpointsAsync();
            await Task.WhenAll(videoTask, audioTask).ConfigureAwait(false);
            videoDevices = videoTask.Result;
            audioDevices = audioTask.Result;
        }
        catch (Exception ex)
        {
            var error = $"Device enumeration failed ({ex.GetType().Name}: {ex.Message})";
            LastDiscoverySummary = error;
            Logger.Log($"Device discovery failed while querying MF/WASAPI enumerators: {ex}");
            return new DeviceDiscoveryResult(discovered, noAudioDevices, Error: error);
        }

        if (videoDevices.Count == 0)
        {
            Logger.Log("Device discovery returned zero video devices from MFEnumDeviceSources.");
        }

        var evaluated = new List<DeviceCandidate>();
        foreach (var videoDevice in videoDevices)
        {
            var captureDevice = new CaptureDevice
            {
                Id = videoDevice.SymbolicLink,
                Name = videoDevice.Name,
                NativeXuInterfacePath = ResolveNativeXuInterfacePath(videoDevice.SymbolicLink)
            };

            var hasEnumeratedFormats = false;
            if (waitForFormatProbes)
            {
                try
                {
                    hasEnumeratedFormats = await QuerySupportedFormatsAsync(captureDevice).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    var error = DescribeFormatProbeFailure(captureDevice.Name, ex);
                    LastDiscoverySummary = error;
                    Logger.Log($"{error}: {ex}");
                    return new DeviceDiscoveryResult(discovered, noAudioDevices, Error: error);
                }
            }
            else
            {
                TryLoadFormatCache(captureDevice);
            }

            var preferredByName = PreferredDeviceNames.Any(name =>
                captureDevice.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            var likelyByName = CaptureKeywords.Any(keyword =>
                captureDevice.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            var likelyByCapability = LooksLikeHighBandwidthCapture(captureDevice);

            var include = !waitForFormatProbes || preferredByName || likelyByName || likelyByCapability || !hasEnumeratedFormats;

            evaluated.Add(new DeviceCandidate(
                captureDevice.Name,
                captureDevice,
                hasEnumeratedFormats,
                include,
                preferredByName,
                likelyByCapability,
                likelyByName));
        }

        var selected = evaluated.Where(x => x.Include).ToList();
        if (selected.Count == 0)
        {
            Logger.Log("Capability-first filtering found no strong candidates; falling back to all video devices");
            selected = evaluated;
        }

        foreach (var candidate in selected.OrderByDescending(GetDevicePriority))
        {
            AttachBestAudioDevice(candidate.SourceName, candidate.Device, audioDevices);
            discovered.Add(candidate.Device);
        }

        var filteredOut = Math.Max(0, evaluated.Count - selected.Count);
        discoveryStopwatch.Stop();
        LastDiscoverySummary =
            $"Video devices: total={videoDevices.Count}, accepted={discovered.Count}, filtered={filteredOut}, audio inputs={audioDevices.Count}, " +
            $"first-list-ms={discoveryStopwatch.ElapsedMilliseconds}, format-probes={(waitForFormatProbes ? "inline" : "background")}";
        Logger.Log($"Device discovery summary: {LastDiscoverySummary}");

        return new DeviceDiscoveryResult(discovered, audioDevices);
    }

    private sealed record DeviceCandidate(
        string SourceName,
        CaptureDevice Device,
        bool HasEnumeratedFormats,
        bool Include,
        bool PreferredByName,
        bool LikelyByCapability,
        bool LikelyByName);

    private static int GetDevicePriority(DeviceCandidate candidate)
    {
        var maxPixelCount = candidate.Device.SupportedFormats
            .Select(f => (long)f.Width * f.Height)
            .DefaultIfEmpty(0)
            .Max();
        var maxFrameRate = candidate.Device.SupportedFormats
            .Select(f => f.FrameRate)
            .DefaultIfEmpty(0)
            .Max();

        var priority = 0;
        if (candidate.PreferredByName) priority += 400;
        if (candidate.LikelyByCapability) priority += 200;
        if (candidate.LikelyByName) priority += 100;
        if (candidate.HasEnumeratedFormats) priority += 50;
        priority += (int)Math.Min(maxFrameRate, 120);
        priority += (int)Math.Min(maxPixelCount / 500_000, 40);
        return priority;
    }

    private static bool LooksLikeHighBandwidthCapture(CaptureDevice device)
    {
        foreach (var format in device.SupportedFormats)
        {
            if ((format.Width >= 1920 && format.FrameRate >= 50) ||
                (format.Width >= 2560 && format.FrameRate >= 30) ||
                (format.Width >= 3840 && format.FrameRate >= 24))
            {
                return true;
            }
        }

        return false;
    }

    private static void AttachBestAudioDevice(
        string videoDeviceName,
        CaptureDevice captureDevice,
        IReadOnlyList<AudioInputDevice> audioDevices)
    {
        var bestMatch = audioDevices
            .Select(audioDevice => new
            {
                Device = audioDevice,
                Score = ScoreAudioAssociation(videoDeviceName, audioDevice.Name)
            })
            .OrderByDescending(x => x.Score)
            .FirstOrDefault();

        if (bestMatch == null || bestMatch.Score <= 0)
        {
            Logger.Log($"No associated audio device found for {captureDevice.Name}");
            return;
        }

        captureDevice.AudioDeviceId = bestMatch.Device.Id;
        captureDevice.AudioDeviceName = bestMatch.Device.Name;
        Logger.Log($"Associated audio device for {captureDevice.Name}: {bestMatch.Device.Name} (score={bestMatch.Score})");
    }

    private static int ScoreAudioAssociation(string videoDeviceName, string audioDeviceName)
    {
        var score = 0;

        var videoTokens = Tokenize(videoDeviceName);
        var audioTokens = Tokenize(audioDeviceName);
        var overlap = videoTokens.Intersect(audioTokens).Count();
        score += overlap * 20;

        if (videoDeviceName.Contains("Elgato", StringComparison.OrdinalIgnoreCase) &&
            audioDeviceName.Contains("Elgato", StringComparison.OrdinalIgnoreCase))
        {
            score += 40;
        }

        var videoModel = GetModelHint(videoDeviceName);
        var audioModel = GetModelHint(audioDeviceName);
        if (!string.IsNullOrEmpty(videoModel) &&
            string.Equals(videoModel, audioModel, StringComparison.OrdinalIgnoreCase))
        {
            score += 50;
        }

        return score;
    }

    private static string? GetModelHint(string deviceName)
    {
        foreach (var modelHint in ModelHints)
        {
            if (deviceName.Contains(modelHint, StringComparison.OrdinalIgnoreCase))
            {
                return modelHint;
            }
        }

        return null;
    }

    private static HashSet<string> Tokenize(string text)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in TokenizeRegex.Matches(text))
        {
            var token = match.Value.Trim();
            if (token.Length >= 2)
            {
                tokens.Add(token);
            }
        }

        return tokens;
    }

    private static string? ResolveNativeXuInterfacePath(string deviceId)
    {
        var probeDevice = new CaptureDevice { Id = deviceId };
        if (!NativeXuDeviceSupport.TryGetSupported4kXIds(probeDevice, out var vendorId, out var productId))
        {
            return null;
        }

        try
        {
            var interfaces = KsExtensionUnitNative.EnumerateKsInterfaces(vendorId, productId);
            if (interfaces.Count == 0)
            {
                return null;
            }

            var deviceInstanceKey = GetDeviceInstanceKey(deviceId);
            var sameDeviceInterfaces = interfaces
                .Where(ksInterface => string.Equals(
                    GetDeviceInstanceKey(ksInterface.Path),
                    deviceInstanceKey,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (sameDeviceInterfaces.Length == 0)
            {
                Logger.Log($"Native XU interface resolution found no matching interface for device '{deviceId}'");
                return null;
            }

            return sameDeviceInterfaces
                .Select(ksInterface => ksInterface.Path)
                .OrderByDescending(path =>
                    path.IndexOf(PreferredNativeXuInterfaceFragment, StringComparison.OrdinalIgnoreCase) >= 0)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }
        catch (Exception ex)
        {
            Logger.Log($"Native XU interface resolution failed for device '{deviceId}': {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static string GetDeviceInstanceKey(string interfacePath)
    {
        var categoryStart = interfacePath.LastIndexOf("#{", StringComparison.Ordinal);
        return categoryStart > 0
            ? interfacePath[..categoryStart]
            : interfacePath;
    }

    public sealed record DeviceDiscoveryResult(
        ObservableCollection<CaptureDevice> CaptureDevices,
        IReadOnlyList<AudioInputDevice> AudioInputDevices,
        string? Error = null)
    {
        public bool Succeeded => string.IsNullOrWhiteSpace(Error);
    }

    public sealed record DeviceFormatProbeCompletedEventArgs(
        string DeviceId,
        string DeviceName,
        IReadOnlyList<MediaFormat> Formats,
        bool IsHdrCapable,
        bool HasEnumeratedFormats,
        long RequestId,
        string? Error)
    {
        public bool Succeeded => string.IsNullOrWhiteSpace(Error);
    }

    private static IReadOnlyList<MediaFormat> CloneFormats(IEnumerable<MediaFormat> formats)
        => formats.Select(f => new MediaFormat
        {
            Width = f.Width,
            Height = f.Height,
            FrameRate = f.FrameRate,
            FrameRateNumerator = f.FrameRateNumerator,
            FrameRateDenominator = f.FrameRateDenominator,
            PixelFormat = f.PixelFormat,
            IsHdr = f.IsHdr
        }).ToList();

    private static MediaFormat ToMediaFormat(CachedMediaFormat cached) => new()
    {
        Width = cached.Width,
        Height = cached.Height,
        FrameRate = cached.FrameRate,
        FrameRateNumerator = cached.FrameRateNumerator,
        FrameRateDenominator = cached.FrameRateDenominator,
        PixelFormat = cached.PixelFormat,
        IsHdr = cached.IsHdr
    };

    private static CachedMediaFormat ToCachedMediaFormat(MediaFormat format) => new()
    {
        Width = format.Width,
        Height = format.Height,
        FrameRate = format.FrameRate,
        FrameRateNumerator = format.FrameRateNumerator,
        FrameRateDenominator = format.FrameRateDenominator,
        PixelFormat = format.PixelFormat,
        IsHdr = format.IsHdr
    };

    private static string GetFormatCacheDirectory()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Sussudio");

    private static string SanitizeDeviceIdForFilename(string deviceId)
    {
        var sb = new StringBuilder(deviceId.Length);
        foreach (var ch in deviceId)
        {
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        }

        var sanitized = sb.ToString();
        return sanitized.Length > 200 ? sanitized[..200] : sanitized;
    }

    private static string GetCacheFilePath(string deviceId)
    {
        return Path.Combine(GetFormatCacheDirectory(), $"format_cache_{SanitizeDeviceIdForFilename(deviceId)}.json");
    }

    private static void TryDeleteFormatCache(string deviceId)
    {
        try
        {
            var path = GetCacheFilePath(deviceId);
            if (File.Exists(path))
            {
                File.Delete(path);
                Logger.Log($"FORMAT_CACHE: deleted corrupt cache for {deviceId}");
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"Suppressed exception in {nameof(DeviceService)}.{nameof(TryDeleteFormatCache)} type={ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void TryLoadFormatCache(CaptureDevice device)
    {
        try
        {
            var path = GetCacheFilePath(device.Id);
            if (!File.Exists(path))
            {
                return;
            }

            var json = File.ReadAllText(path);
            var cache = JsonSerializer.Deserialize(json, DeviceFormatCacheJsonContext.Default.DeviceFormatCacheFile);
            if (cache == null || cache.Formats.Count == 0)
            {
                TryDeleteFormatCache(device.Id);
                return;
            }

            foreach (var cached in cache.Formats)
            {
                device.SupportedFormats.Add(ToMediaFormat(cached));
            }

            device.IsHdrCapable = cache.IsHdrCapable;
            Logger.Log($"FORMAT_CACHE: warm from cache for {device.Name}: {cache.Formats.Count} formats (cached {cache.CachedAtUtc:u})");
        }
        catch (Exception ex)
        {
            Logger.Log($"FORMAT_CACHE: failed to load cache for {device.Name} ({ex.GetType().Name}: {ex.Message}), deleting");
            TryDeleteFormatCache(device.Id);
        }
    }

    private static void TrySaveFormatCache(CaptureDevice device, IReadOnlyList<MediaFormat> formats)
    {
        try
        {
            Directory.CreateDirectory(GetFormatCacheDirectory());
            var cache = new DeviceFormatCacheFile
            {
                DeviceId = device.Id,
                DeviceName = device.Name,
                IsHdrCapable = device.IsHdrCapable,
                CachedAtUtc = DateTimeOffset.UtcNow,
                FormatCount = formats.Count,
                Formats = new List<CachedMediaFormat>(formats.Count)
            };

            foreach (var fmt in formats)
            {
                cache.Formats.Add(ToCachedMediaFormat(fmt));
            }

            var json = JsonSerializer.Serialize(cache, DeviceFormatCacheJsonContext.Default.DeviceFormatCacheFile);
            var path = GetCacheFilePath(device.Id);
            var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, path, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception cleanupEx)
                {
                    Logger.Log($"FORMAT_CACHE: failed to clean temporary cache '{tempPath}' ({cleanupEx.GetType().Name}: {cleanupEx.Message})");
                }
            }
            Logger.Log($"FORMAT_CACHE: saved {formats.Count} formats for {device.Name}");
        }
        catch (Exception ex)
        {
            Logger.Log($"FORMAT_CACHE: failed to save cache for {device.Name} ({ex.GetType().Name}: {ex.Message})");
        }
    }

    public void BeginBackgroundFormatProbe(CaptureDevice device, long requestId = 0)
    {
        ArgumentNullException.ThrowIfNull(device);
        var deviceId = device.Id;
        var deviceName = device.Name;
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(deviceName))
        {
            return;
        }

        // When formats were already hydrated from disk cache, briefly yield the
        // Media Foundation device-activation pipeline so startup UVC lock-in does
        // not contend with background format re-probing.
        var delayMs = _allowPrewarmedStartupDiscovery && device.SupportedFormats.Count > 0
            ? WarmCacheBackgroundFormatProbeDelayMs
            : 0;
        _ = Task.Run(() => RunBackgroundFormatProbeAsync(deviceId, deviceName, requestId, delayMs));
    }

    private async Task RunBackgroundFormatProbeAsync(string deviceId, string deviceName, long requestId, int delayMs)
    {
        if (delayMs > 0)
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
        }

        await _formatProbeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var probeDevice = new CaptureDevice
            {
                Id = deviceId,
                Name = deviceName,
                NativeXuInterfacePath = ResolveNativeXuInterfacePath(deviceId)
            };

            var hasEnumeratedFormats = await QuerySupportedFormatsAsync(probeDevice).ConfigureAwait(false);
            var snapshot = CloneFormats(probeDevice.SupportedFormats);
            if (hasEnumeratedFormats)
            {
                TrySaveFormatCache(probeDevice, snapshot);
            }

            FormatProbeCompleted?.Invoke(
                this,
                new DeviceFormatProbeCompletedEventArgs(
                    deviceId,
                    deviceName,
                    snapshot,
                    probeDevice.IsHdrCapable,
                    hasEnumeratedFormats,
                    requestId,
                    Error: null));
        }
        catch (Exception ex)
        {
            var error = DescribeFormatProbeFailure(deviceName, ex);
            Logger.Log(error);
            FormatProbeCompleted?.Invoke(
                this,
                new DeviceFormatProbeCompletedEventArgs(
                    deviceId,
                    deviceName,
                    Array.Empty<MediaFormat>(),
                    IsHdrCapable: false,
                    HasEnumeratedFormats: false,
                    requestId,
                    Error: error));
        }
        finally
        {
            _formatProbeGate.Release();
        }
    }

    private async Task<bool> QuerySupportedFormatsAsync(CaptureDevice device)
    {
        var uniqueFormats = new HashSet<MediaFormat>();
        var isHdrCapable = false;

        var nativeFormats = await _probeVideoFormatsAsync(device.Id).ConfigureAwait(false);
        foreach (var nativeFormat in nativeFormats)
        {
            var width = nativeFormat.Width;
            var height = nativeFormat.Height;
            if (width == 0 || height == 0)
            {
                continue;
            }

            var rawFps = nativeFormat.FrameRate;
            if (rawFps <= 0 &&
                nativeFormat.FrameRateNumerator > 0 &&
                nativeFormat.FrameRateDenominator > 0)
            {
                rawFps = (double)nativeFormat.FrameRateNumerator / nativeFormat.FrameRateDenominator;
            }

            if (rawFps <= 0)
            {
                continue;
            }

            var pixelFormat = NormalizePixelFormat(nativeFormat.PixelFormat);
            var (numerator, denominator, normalizedFps) = NormalizeFrameRate(rawFps);
            var isHdr = MediaFormat.IsHdrPixelFormat(pixelFormat) || MediaFormat.IsTrue10BitPixelFormat(pixelFormat);
            isHdrCapable |= isHdr;

            uniqueFormats.Add(new MediaFormat
            {
                Width = width,
                Height = height,
                FrameRate = normalizedFps,
                FrameRateNumerator = numerator,
                FrameRateDenominator = denominator,
                PixelFormat = pixelFormat,
                IsHdr = isHdr
            });
        }

        var sortedFormats = uniqueFormats
            .OrderByDescending(f => (long)f.Width * f.Height)
            .ThenByDescending(f => f.FrameRate)
            .ThenBy(f => MediaFormat.GetPixelFormatPriority(f.PixelFormat))
            .ToList();

        if (sortedFormats.Count == 0)
        {
            Logger.Log($"MF source-reader format discovery produced no rows for {device.Name}.");
        }

        device.SupportedFormats.Clear();
        foreach (var format in sortedFormats)
        {
            device.SupportedFormats.Add(format);
        }

        device.IsHdrCapable = isHdrCapable;
        return sortedFormats.Count > 0;
    }

    private static string DescribeFormatProbeFailure(string deviceName, Exception exception)
        => $"Format probe failed for {deviceName} ({exception.GetType().Name}: {exception.Message})";

    private static (uint Numerator, uint Denominator, double Fps) NormalizeFrameRate(double fps)
    {
        if (fps <= 0)
        {
            return (30, 1, 30);
        }

        var rounded = Math.Round(fps);
        if (Math.Abs(fps - rounded) <= 0.01 && rounded > 0)
        {
            return ((uint)rounded, 1, rounded);
        }

        var ntscBase = Math.Round(fps * 1001.0 / 1000.0);
        var ntscFps = ntscBase * 1000.0 / 1001.0;
        if (ntscBase > 0 && Math.Abs(fps - ntscFps) <= 0.03)
        {
            return ((uint)(ntscBase * 1000), 1001, ntscFps);
        }

        var numerator = (uint)Math.Round(fps * 1000.0);
        return (numerator, 1000, numerator / 1000.0);
    }

    private static string NormalizePixelFormat(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "UNKNOWN";
        }

        var token = raw.Trim();
        if (token.Equals("yuyv422", StringComparison.OrdinalIgnoreCase))
        {
            return "YUY2";
        }

        if (token.Equals("uyvy422", StringComparison.OrdinalIgnoreCase))
        {
            return "UYVY";
        }

        if (PixelFormatIds.IsP010(token))
        {
            return "P010";
        }

        return token.ToUpperInvariant();
    }
}
