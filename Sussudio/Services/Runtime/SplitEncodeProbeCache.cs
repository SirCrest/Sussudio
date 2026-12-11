using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sussudio.Models;
using Vortice.DXGI;

namespace Sussudio.Services.Runtime;

internal sealed record SplitEncodeProbeCacheKey(
    int ProtocolVersion,
    string RuntimeRoot,
    string RuntimeVersions,
    string NvEncodeApiSignature,
    string GpuAdapterSignature);

internal sealed class SplitEncodeProbeCacheEntry
{
    public int ProtocolVersion { get; set; }
    public string RuntimeRoot { get; set; } = string.Empty;
    public string RuntimeVersions { get; set; } = string.Empty;
    public string NvEncodeApiSignature { get; set; } = string.Empty;
    public string GpuAdapterSignature { get; set; } = string.Empty;
    public bool Supports2Way { get; set; }
    public bool Supports3Way { get; set; }
    public DateTimeOffset VerifiedUtc { get; set; }
}

[JsonSerializable(typeof(SplitEncodeProbeCacheEntry))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class SplitEncodeProbeCacheJsonContext : JsonSerializerContext;

/// <summary>
/// Caches conclusive native split-encode trial outcomes on disk keyed by FFmpeg ABI/root,
/// NVENC driver binary signature, and primary hardware GPU identity so repeat launches skip
/// spawning two 4K NVENC child processes (~700-1300 ms of startup CPU/GPU contention).
/// </summary>
internal static class SplitEncodeProbeCache
{
    private const string CacheFileName = "split-encode-probe-cache.json";

    internal static string GetDefaultCacheFilePath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Sussudio",
            CacheFileName);

    internal static SplitEncodeProbeCacheKey BuildKey(string runtimeRoot, string runtimeVersions)
    {
        var normalizedRoot = string.IsNullOrWhiteSpace(runtimeRoot)
            ? string.Empty
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtimeRoot));
        return new SplitEncodeProbeCacheKey(
            ProtocolVersion: NativeFfmpegCapabilityProbe.ProtocolVersion,
            RuntimeRoot: normalizedRoot,
            RuntimeVersions: runtimeVersions ?? string.Empty,
            NvEncodeApiSignature: ReadNvEncodeApiSignature(),
            GpuAdapterSignature: ReadPrimaryHardwareGpuSignature());
    }

    internal static bool TryRead(string cacheFilePath, SplitEncodeProbeCacheKey expectedKey, out SplitEncodeSupport support)
    {
        support = new SplitEncodeSupport(false, false);
        if (string.IsNullOrWhiteSpace(cacheFilePath) || !File.Exists(cacheFilePath))
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(cacheFilePath);
            var entry = JsonSerializer.Deserialize(json, SplitEncodeProbeCacheJsonContext.Default.SplitEncodeProbeCacheEntry);
            if (entry == null)
            {
                return false;
            }

            if (entry.ProtocolVersion != expectedKey.ProtocolVersion ||
                !string.Equals(entry.RuntimeRoot, expectedKey.RuntimeRoot, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(entry.RuntimeVersions, expectedKey.RuntimeVersions, StringComparison.Ordinal) ||
                !string.Equals(entry.NvEncodeApiSignature, expectedKey.NvEncodeApiSignature, StringComparison.Ordinal) ||
                !string.Equals(entry.GpuAdapterSignature, expectedKey.GpuAdapterSignature, StringComparison.Ordinal))
            {
                return false;
            }

            support = new SplitEncodeSupport(entry.Supports2Way, entry.Supports3Way);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Log($"LIBAV_SPLIT_PROBE_CACHE_READ_WARN type={ex.GetType().Name} msg='{ex.Message}'");
            return false;
        }
    }

    internal static void TryWrite(string cacheFilePath, SplitEncodeProbeCacheKey key, SplitEncodeSupport support)
    {
        if (string.IsNullOrWhiteSpace(cacheFilePath))
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(cacheFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var entry = new SplitEncodeProbeCacheEntry
            {
                ProtocolVersion = key.ProtocolVersion,
                RuntimeRoot = key.RuntimeRoot,
                RuntimeVersions = key.RuntimeVersions,
                NvEncodeApiSignature = key.NvEncodeApiSignature,
                GpuAdapterSignature = key.GpuAdapterSignature,
                Supports2Way = support.Supports2Way,
                Supports3Way = support.Supports3Way,
                VerifiedUtc = DateTimeOffset.UtcNow
            };
            var json = JsonSerializer.Serialize(entry, SplitEncodeProbeCacheJsonContext.Default.SplitEncodeProbeCacheEntry);
            var tempPath = $"{cacheFilePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, cacheFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Logger.Log($"LIBAV_SPLIT_PROBE_CACHE_WRITE_WARN type={ex.GetType().Name} msg='{ex.Message}'");
        }
    }

    private static string ReadNvEncodeApiSignature()
    {
        try
        {
            var systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var dllPath = Path.Combine(systemDir, "nvEncodeAPI64.dll");
            if (!File.Exists(dllPath))
            {
                return "missing";
            }

            var info = new FileInfo(dllPath);
            var version = FileVersionInfo.GetVersionInfo(dllPath).FileVersion ?? string.Empty;
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{version}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
        }
        catch (Exception ex)
        {
            Logger.Log($"LIBAV_SPLIT_PROBE_DRIVER_SIG_WARN type={ex.GetType().Name} msg='{ex.Message}'");
            return "error";
        }
    }

    private static string ReadPrimaryHardwareGpuSignature()
    {
        try
        {
            var result = DXGI.CreateDXGIFactory1<IDXGIFactory1>(out var factory);
            using (factory)
            {
                if (result.Failure || factory == null)
                {
                    return "dxgi-unavailable";
                }

                string? fallback = null;
                for (uint index = 0; ; index++)
                {
                    var enumResult = factory.EnumAdapters1(index, out var adapter);
                    using (adapter)
                    {
                        if (enumResult == ResultCode.NotFound || enumResult.Failure || adapter == null)
                        {
                            break;
                        }

                        var desc = adapter.Description1;
                        if ((desc.Flags & AdapterFlags.Software) != 0)
                        {
                            continue;
                        }

                        var signature = string.Create(
                            CultureInfo.InvariantCulture,
                            $"{desc.VendorId:X4}:{desc.DeviceId:X4}:{desc.SubsystemId:X8}:{desc.Revision:X2}:{desc.Description}");
                        if (desc.VendorId == 0x10DE)
                        {
                            return signature;
                        }

                        fallback ??= signature;
                    }
                }

                return fallback ?? "none";
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"LIBAV_SPLIT_PROBE_GPU_SIG_WARN type={ex.GetType().Name} msg='{ex.Message}'");
            return "error";
        }
    }
}
