using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sussudio.Models;
using Sussudio.Services.Contracts;
using Sussudio.Services.Runtime;

namespace Sussudio.Services.Recording;

// Strict post-recording verifier. It compares ffprobe evidence against the
// negotiated runtime snapshot, so Auto/native modes verify against what the
// capture device actually delivered rather than only what the user requested.
public sealed class RecordingVerifier
{
    private static readonly Lazy<string> CachedFfprobePath = new(FindFfprobePath);
    private readonly IProcessSupervisor _processSupervisor;
    private readonly string _ffprobePath;
    private readonly Func<string, long> _readFileLength;

    public RecordingVerifier() : this(new ProcessSupervisor(), CachedFfprobePath.Value)
    {
    }

    internal RecordingVerifier(IProcessSupervisor processSupervisor, string ffprobePath)
        : this(processSupervisor, ffprobePath, static path => new FileInfo(path).Length)
    {
    }

    internal RecordingVerifier(IProcessSupervisor processSupervisor, string ffprobePath, Func<string, long> readFileLength)
    {
        _processSupervisor = processSupervisor ?? throw new ArgumentNullException(nameof(processSupervisor));
        _ffprobePath = string.IsNullOrWhiteSpace(ffprobePath) ? "ffprobe.exe" : ffprobePath;
        _readFileLength = readFileLength ?? throw new ArgumentNullException(nameof(readFileLength));
    }

    public async Task<RecordingVerificationResult> VerifyAsync(
        string? outputPath,
        CaptureRuntimeSnapshot runtimeSnapshot,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return CreateEarlyFailure(outputPath, "No output file path is available for verification.", RecordingFailureCodes.VerificationMissingOutputPath);
        }

        if (!File.Exists(outputPath))
        {
            return CreateEarlyFailure(outputPath, $"Output file does not exist: {outputPath}", RecordingFailureCodes.VerificationOutputNotFound);
        }

        long fileSize;
        try
        {
            fileSize = _readFileLength(outputPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CreateEarlyFailure(outputPath,
                $"Output file length is unavailable ({ex.GetType().Name}: {ex.Message}): {outputPath}",
                RecordingFailureCodes.VerificationOutputStatFailed, fileExists: true);
        }

        if (fileSize <= 0)
        {
            return CreateEarlyFailure(outputPath, $"Output file is empty: {outputPath}", RecordingFailureCodes.VerificationOutputEmpty, fileExists: true, fileSizeBytes: fileSize);
        }

        var availability = await ProbeFfprobeAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        if (availability.GetOutputReadFailure() is { } availabilityReadFailure)
        {
            return CreateFfprobeFailure(outputPath, fileSize, $"ffprobe availability output capture failed: {availabilityReadFailure.Message}");
        }

        if (!availability.Started || availability.TimedOut || availability.ExitCode != 0)
        {
            return CreateEarlyFailure(outputPath, "Strict verification failed: ffprobe is not accessible.", RecordingFailureCodes.FfprobeUnavailable, fileExists: true, fileSizeBytes: fileSize);
        }

        var ffprobeArgs =
            $"-v error " +
            "-select_streams v:0 " +
            "-show_entries stream=codec_name,width,height,avg_frame_rate,r_frame_rate,pix_fmt,color_primaries,color_transfer,color_space " +
            "-show_entries format=format_name " +
            "-of default=noprint_wrappers=1:nokey=0 " +
            $"\"{outputPath}\"";

        var probe = await _processSupervisor.RunAsync(
            CreateFfprobeProcessSpec(outputPath, ffprobeArgs, timeoutMs: 10000),
            cancellationToken).ConfigureAwait(false);

        var metadataReadFailure = probe.GetOutputReadFailure();
        if (!probe.Started || probe.TimedOut || probe.ExitCode != 0 || metadataReadFailure != null)
        {
            var startError = probe.StartException?.Message ?? "unknown";
            var reason = !probe.Started
                ? $"ffprobe could not start ({startError})"
                : probe.TimedOut
                    ? "ffprobe timed out"
                    : probe.ExitCode != 0
                        ? $"ffprobe exit code {probe.ExitCode}"
                        : "ffprobe metadata output capture failed";
            if (metadataReadFailure != null)
            {
                reason += $": {metadataReadFailure.Message}";
            }

            return CreateFfprobeFailure(outputPath, fileSize, reason);
        }

        var keyValues = ParseKeyValueOutput(probe.StdOut + Environment.NewLine + probe.StdErr);
        keyValues.TryGetValue("format_name", out var formatName);
        keyValues.TryGetValue("codec_name", out var codecName);
        keyValues.TryGetValue("width", out var widthRaw);
        keyValues.TryGetValue("height", out var heightRaw);
        keyValues.TryGetValue("avg_frame_rate", out var avgFpsRaw);
        keyValues.TryGetValue("r_frame_rate", out var rFpsRaw);
        keyValues.TryGetValue("pix_fmt", out var pixelFormatRaw);
        keyValues.TryGetValue("color_primaries", out var colorPrimariesRaw);
        keyValues.TryGetValue("color_transfer", out var colorTransferRaw);
        keyValues.TryGetValue("color_space", out var colorSpaceRaw);

        var detectedWidth = TryParseUInt(widthRaw);
        var detectedHeight = TryParseUInt(heightRaw);
        var detectedFrameRate = TryParseRational(avgFpsRaw) ?? TryParseRational(rFpsRaw);
        var expectedFrameRate = ResolveExpectedFrameRate(runtimeSnapshot);
        var hdrSideDataTask = (runtimeSnapshot.RequestedHdrEnabled ?? false)
            ? ProbeHdrSideDataAsync(outputPath, cancellationToken)
            : Task.FromResult(new HdrSideDataProbeResult(null, Array.Empty<string>()));
        var cadenceTask = AnalyzeCadenceMetricsAsync(
            outputPath,
            expectedFrameRate ?? detectedFrameRate,
            cancellationToken);
        await Task.WhenAll(hdrSideDataTask, cadenceTask).ConfigureAwait(false);
        var hdrSideDataProbe = await hdrSideDataTask.ConfigureAwait(false);
        var cadenceProbe = await cadenceTask.ConfigureAwait(false);
        if (hdrSideDataProbe.OutputReadFailure != null || cadenceProbe.OutputReadFailure != null)
        {
            var failures = new List<string>(capacity: 2);
            if (hdrSideDataProbe.OutputReadFailure is { } hdrReadFailure)
            {
                failures.Add($"ffprobe HDR side-data output capture failed: {hdrReadFailure.Message}");
            }

            if (cadenceProbe.OutputReadFailure is { } cadenceReadFailure)
            {
                failures.Add($"ffprobe cadence output capture failed: {cadenceReadFailure.Message}");
            }

            return CreateFfprobeFailure(outputPath, fileSize, string.Join("; ", failures));
        }

        var cadenceMetrics = cadenceProbe.Metrics;
        if ((!detectedFrameRate.HasValue || detectedFrameRate.Value <= 0) &&
            cadenceMetrics.HasValue &&
            cadenceMetrics.Value.ObservedFps > 0)
        {
            detectedFrameRate = cadenceMetrics.Value.ObservedFps;
        }

        var mismatches = new List<string>();
        ValidateContainer(runtimeSnapshot, formatName, outputPath, mismatches);
        ValidateCodec(runtimeSnapshot, codecName, outputPath, mismatches);
        ValidateDimensions(runtimeSnapshot, detectedWidth, detectedHeight, mismatches);
        ValidateFrameRate(runtimeSnapshot, detectedFrameRate, expectedFrameRate, mismatches);
        var hdrValidation = ValidateHdrMetadata(
            runtimeSnapshot,
            codecName,
            pixelFormatRaw,
            colorPrimariesRaw,
            colorTransferRaw,
            colorSpaceRaw,
            hdrSideDataProbe.MetadataPresent,
            mismatches);
        ValidateCadence(cadenceMetrics, mismatches);

        Logger.Log(
            "HDR validator ffprobe fields: " +
            $"codec_name={codecName ?? "unknown"}, pix_fmt={pixelFormatRaw ?? "unknown"}, " +
            $"color_primaries={colorPrimariesRaw ?? "unknown"}, color_transfer={colorTransferRaw ?? "unknown"}, " +
            $"color_space={colorSpaceRaw ?? "unknown"}, side_data_types={string.Join("|", hdrSideDataProbe.SideDataTypes)}");

        var success = mismatches.Count == 0;
        var hdrParity = BuildHdrParityResult(runtimeSnapshot, hdrValidation, mismatches);
        var primaryMismatch = mismatches.Count > 0 && !string.IsNullOrWhiteSpace(mismatches[0])
            ? hdrParity.MismatchTaxonomy[0]
            : null;
        return new RecordingVerificationResult
        {
            Succeeded = success,
            Message = success
                ? "Strict verification passed."
                : $"Strict verification found {mismatches.Count} mismatch(es).",
            OutputPath = outputPath,
            FileExists = true,
            FileSizeBytes = fileSize,
            VerificationMode = "ffprobe",
            DetectedContainer = formatName,
            DetectedVideoCodec = codecName,
            DetectedPixelFormat = pixelFormatRaw,
            DetectedColorPrimaries = colorPrimariesRaw,
            DetectedColorTransfer = colorTransferRaw,
            DetectedColorSpace = colorSpaceRaw,
            DetectedHdrSideDataTypes = hdrSideDataProbe.SideDataTypes,
            HdrMetadataPresent = hdrValidation.HdrMetadataPresent,
            HdrColorimetryValid = hdrValidation.ColorimetryValid,
            HdrMasteringMetadataPresent = hdrValidation.MasteringMetadataPresent,
            HdrVerificationLevel = hdrValidation.VerificationLevel,
            DetectedWidth = detectedWidth,
            DetectedHeight = detectedHeight,
            DetectedFrameRate = detectedFrameRate,
            CadenceSampleCount = cadenceMetrics?.SampleCount,
            CadenceObservedFps = cadenceMetrics?.ObservedFps,
            CadenceExpectedIntervalMs = cadenceMetrics?.ExpectedIntervalMs,
            CadenceAverageIntervalMs = cadenceMetrics?.AverageIntervalMs,
            CadenceP95IntervalMs = cadenceMetrics?.P95IntervalMs,
            CadenceMaxIntervalMs = cadenceMetrics?.MaxIntervalMs,
            CadenceJitterStdDevMs = cadenceMetrics?.JitterStdDevMs,
            CadenceSevereGapCount = cadenceMetrics?.SevereGapCount,
            CadenceSevereGapPercent = cadenceMetrics?.SevereGapPercent,
            CadenceEstimatedDroppedFrames = cadenceMetrics?.EstimatedDroppedFrames,
            CadenceEstimatedDropPercent = cadenceMetrics?.EstimatedDropPercent,
            PrimaryMismatchCode = primaryMismatch?.Code,
            PrimaryMismatchExpected = primaryMismatch?.Expected,
            PrimaryMismatchActual = primaryMismatch?.Actual,
            Mismatches = mismatches,
            HdrParity = hdrParity
        };
    }

    private readonly record struct HdrValidationResult(
        bool? HdrMetadataPresent,
        bool? ColorimetryValid,
        bool? MasteringMetadataPresent,
        string VerificationLevel);

    private static void ValidateContainer(
        CaptureRuntimeSnapshot runtimeSnapshot,
        string? detectedContainer,
        string outputPath,
        List<string> mismatches)
    {
        var expectedFormat = ResolveExpectedFormat(runtimeSnapshot, outputPath);

        if (string.IsNullOrWhiteSpace(detectedContainer))
        {
            mismatches.Add("container-undetected");
            return;
        }

        var normalizedContainer = detectedContainer.ToLowerInvariant();
        if (!normalizedContainer.Contains("mp4") && !normalizedContainer.Contains("mov"))
        {
            mismatches.Add($"container-mismatch(expected=mp4,actual={detectedContainer})");
            return;
        }

        var extension = Path.GetExtension(outputPath);
        var expectsMov = expectedFormat.Contains("Mov", StringComparison.OrdinalIgnoreCase) ||
                         (expectedFormat.Length == 0 && extension.Equals(".mov", StringComparison.OrdinalIgnoreCase));
        if (expectsMov)
        {
            if (!normalizedContainer.Contains("mov"))
            {
                mismatches.Add($"container-mismatch(expected=mov,actual={detectedContainer})");
            }

            return;
        }

        var expectsMp4 = expectedFormat.Contains("H264", StringComparison.OrdinalIgnoreCase) ||
                         expectedFormat.Contains("Hevc", StringComparison.OrdinalIgnoreCase) ||
                         expectedFormat.Contains("Av1", StringComparison.OrdinalIgnoreCase) ||
                         (expectedFormat.Length == 0 && extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase));
        if (expectsMp4 && !normalizedContainer.Contains("mp4"))
        {
            mismatches.Add($"container-mismatch(expected=mp4,actual={detectedContainer})");
        }
    }

    private static void ValidateCodec(
        CaptureRuntimeSnapshot runtimeSnapshot,
        string? detectedCodec,
        string outputPath,
        List<string> mismatches)
    {
        var expectedFormat = ResolveExpectedFormat(runtimeSnapshot, outputPath);
        if (expectedFormat.Length == 0 || string.IsNullOrWhiteSpace(detectedCodec))
        {
            if (string.IsNullOrWhiteSpace(detectedCodec))
            {
                mismatches.Add("codec-undetected");
            }

            return;
        }

        var codec = detectedCodec.ToLowerInvariant();
        bool codecMatch = expectedFormat switch
        {
            var f when f.Contains("H264", StringComparison.OrdinalIgnoreCase) => codec.Contains("h264"),
            var f when f.Contains("Hevc", StringComparison.OrdinalIgnoreCase) => codec.Contains("hevc") || codec.Contains("h265"),
            var f when f.Contains("Av1", StringComparison.OrdinalIgnoreCase) => codec.Contains("av1"),
            _ => true
        };

        if (!codecMatch)
        {
            mismatches.Add($"codec-mismatch(expected={expectedFormat},actual={detectedCodec})");
        }
    }

    private static void ValidateDimensions(
        CaptureRuntimeSnapshot runtimeSnapshot,
        uint? detectedWidth,
        uint? detectedHeight,
        List<string> mismatches)
    {
        // Verify the output file against the negotiated capture geometry when available;
        // requested values are only a fallback if negotiation metadata is missing.
        var expectedWidth = runtimeSnapshot.NegotiatedWidth ?? runtimeSnapshot.RequestedWidth;
        var expectedHeight = runtimeSnapshot.NegotiatedHeight ?? runtimeSnapshot.RequestedHeight;
        if (!expectedWidth.HasValue || !expectedHeight.HasValue)
        {
            return;
        }

        if (!detectedWidth.HasValue || !detectedHeight.HasValue)
        {
            mismatches.Add("resolution-undetected");
            return;
        }

        if (detectedWidth.Value != expectedWidth.Value ||
            detectedHeight.Value != expectedHeight.Value)
        {
            mismatches.Add(
                $"resolution-mismatch(expected={expectedWidth.Value}x{expectedHeight.Value},actual={detectedWidth}x{detectedHeight})");
        }
    }

    private static void ValidateFrameRate(
        CaptureRuntimeSnapshot runtimeSnapshot,
        double? detectedFrameRate,
        double? expectedFrameRate,
        List<string> mismatches)
    {
        if (!expectedFrameRate.HasValue)
        {
            return;
        }

        if (!detectedFrameRate.HasValue)
        {
            mismatches.Add("fps-undetected");
            return;
        }

        var expected = expectedFrameRate.Value;
        var actual = detectedFrameRate.Value;
        const double tolerance = 0.75;
        if (Math.Abs(expected - actual) > tolerance)
        {
            mismatches.Add($"fps-mismatch(expected={expected:0.###},actual={actual:0.###})");
        }
    }

    private static double? ResolveExpectedFrameRate(CaptureRuntimeSnapshot runtimeSnapshot)
    {
        static double? ResolveFrameRate(uint? numerator, uint? denominator, string? rateArg, double? frameRate)
        {
            if (numerator.HasValue &&
                denominator.HasValue &&
                denominator.Value > 0)
            {
                return numerator.Value / (double)denominator.Value;
            }

            if (TryParseRational(rateArg) is { } parsedArg)
            {
                return parsedArg;
            }

            return frameRate;
        }

        // Verify the output file against the negotiated capture timing when available;
        // requested values are only a fallback if negotiation metadata is missing.
        return ResolveFrameRate(
                   runtimeSnapshot.NegotiatedFrameRateNumerator,
                   runtimeSnapshot.NegotiatedFrameRateDenominator,
                   runtimeSnapshot.NegotiatedFrameRateArg,
                   runtimeSnapshot.NegotiatedFrameRate)
               ?? ResolveFrameRate(
                   runtimeSnapshot.RequestedFrameRateNumerator,
                   runtimeSnapshot.RequestedFrameRateDenominator,
                   runtimeSnapshot.RequestedFrameRateArg,
                   runtimeSnapshot.RequestedFrameRate);
    }

    private static void ValidateCadence(CadenceMetrics? metrics, List<string> mismatches)
    {
        if (!metrics.HasValue)
        {
            return;
        }

        var cadence = metrics.Value;
        if (cadence.SampleCount < 120)
        {
            return;
        }

        if (cadence.EstimatedDropPercent >= 5.0)
        {
            mismatches.Add($"cadence-drop-high(percent={cadence.EstimatedDropPercent:0.###},estimated={cadence.EstimatedDroppedFrames})");
        }

        if (cadence.SevereGapPercent >= 3.0)
        {
            mismatches.Add($"cadence-gaps-high(percent={cadence.SevereGapPercent:0.###},count={cadence.SevereGapCount})");
        }

        if (cadence.ExpectedIntervalMs > 0 &&
            cadence.P95IntervalMs >= cadence.ExpectedIntervalMs * 2.5)
        {
            mismatches.Add(
                $"cadence-p95-high(expectedMs={cadence.ExpectedIntervalMs:0.###},p95Ms={cadence.P95IntervalMs:0.###})");
        }
    }

    private static HdrValidationResult ValidateHdrMetadata(
        CaptureRuntimeSnapshot runtimeSnapshot,
        string? detectedCodec,
        string? detectedPixelFormat,
        string? detectedColorPrimaries,
        string? detectedColorTransfer,
        string? detectedColorSpace,
        bool? hdrSideDataPresent,
        List<string> mismatches)
    {
        var hdrExpected = runtimeSnapshot.HdrOutputActive ||
                          (runtimeSnapshot.RequestedHdrEnabled ?? false);
        if (!hdrExpected)
        {
            return new HdrValidationResult(
                HdrMetadataPresent: null,
                ColorimetryValid: null,
                MasteringMetadataPresent: null,
                VerificationLevel: "NotHdr");
        }

        var codecLooksHdrCapable = !string.IsNullOrWhiteSpace(detectedCodec) &&
                                   (detectedCodec.Contains("hevc", StringComparison.OrdinalIgnoreCase) ||
                                    detectedCodec.Contains("h265", StringComparison.OrdinalIgnoreCase) ||
                                    detectedCodec.Contains("av1", StringComparison.OrdinalIgnoreCase));
        if (!codecLooksHdrCapable)
        {
            mismatches.Add($"codec-not-hdr-capable(actual={detectedCodec ?? "unknown"})");
        }

        var pixelFormatLooksHdr = !string.IsNullOrWhiteSpace(detectedPixelFormat) &&
                                  (PixelFormatIds.IsP010(detectedPixelFormat) ||
                                   string.Equals(detectedPixelFormat, "yuv420p10le", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(detectedPixelFormat, "yuv422p10le", StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(detectedPixelFormat, "yuv444p10le", StringComparison.OrdinalIgnoreCase));
        if (!pixelFormatLooksHdr)
        {
            mismatches.Add($"pixfmt-not-10bit(actual={detectedPixelFormat ?? "unknown"})");
        }

        var primariesOk = !string.IsNullOrWhiteSpace(detectedColorPrimaries) &&
                          detectedColorPrimaries.Contains("bt2020", StringComparison.OrdinalIgnoreCase);
        if (!primariesOk)
        {
            mismatches.Add($"colorimetry-mismatch(primaries={detectedColorPrimaries ?? "unknown"})");
        }

        var transferOk = !string.IsNullOrWhiteSpace(detectedColorTransfer) &&
                         detectedColorTransfer.Contains("smpte2084", StringComparison.OrdinalIgnoreCase);
        if (!transferOk)
        {
            mismatches.Add($"colorimetry-mismatch(transfer={detectedColorTransfer ?? "unknown"})");
        }

        var spaceOk = !string.IsNullOrWhiteSpace(detectedColorSpace) &&
                      (string.Equals(detectedColorSpace, "bt2020nc", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(detectedColorSpace, "bt2020c", StringComparison.OrdinalIgnoreCase));
        if (!spaceOk)
        {
            mismatches.Add($"colorimetry-mismatch(space={detectedColorSpace ?? "unknown"})");
        }

        var masteringMetadataRequested = runtimeSnapshot.RequestedHdrMasteringMetadata == true;
        var masteringMetadataPresent = hdrSideDataPresent == true;
        if (masteringMetadataRequested && !masteringMetadataPresent)
        {
            mismatches.Add("hdr-metadata-missing");
        }

        var colorimetryValid = codecLooksHdrCapable &&
                               pixelFormatLooksHdr &&
                               primariesOk &&
                               transferOk &&
                               spaceOk;
        var verificationLevel = masteringMetadataRequested
            ? "FullMetadata"
            : "ColorimetryOnly";

        return new HdrValidationResult(
            HdrMetadataPresent: colorimetryValid && (!masteringMetadataRequested || masteringMetadataPresent),
            ColorimetryValid: colorimetryValid,
            MasteringMetadataPresent: masteringMetadataPresent,
            VerificationLevel: verificationLevel);
    }

    private static string ResolveExpectedFormat(CaptureRuntimeSnapshot runtimeSnapshot, string? outputPath)
    {
        if (!string.IsNullOrWhiteSpace(outputPath) &&
            !string.IsNullOrWhiteSpace(runtimeSnapshot.FlashbackExportOutputPath) &&
            !string.IsNullOrWhiteSpace(runtimeSnapshot.FlashbackExportVerificationFormat) &&
            string.Equals(
                Path.GetFullPath(outputPath),
                Path.GetFullPath(runtimeSnapshot.FlashbackExportOutputPath),
                StringComparison.OrdinalIgnoreCase))
        {
            return runtimeSnapshot.FlashbackExportVerificationFormat;
        }

        if (!string.IsNullOrWhiteSpace(outputPath) &&
            !string.IsNullOrWhiteSpace(runtimeSnapshot.LastOutputPath) &&
            !string.IsNullOrWhiteSpace(runtimeSnapshot.FlashbackExportVerificationFormat) &&
            IsFlashbackRecording(runtimeSnapshot) &&
            string.Equals(
                Path.GetFullPath(outputPath),
                Path.GetFullPath(runtimeSnapshot.LastOutputPath),
                StringComparison.OrdinalIgnoreCase))
        {
            return runtimeSnapshot.FlashbackExportVerificationFormat;
        }

        return runtimeSnapshot.RequestedFormat ?? string.Empty;
    }

    private static bool IsFlashbackRecording(CaptureRuntimeSnapshot runtimeSnapshot)
        => string.Equals(runtimeSnapshot.RecordingBackend, "Flashback", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(runtimeSnapshot.RecordingIntegrityBackend, "Flashback", StringComparison.OrdinalIgnoreCase);

    private static (string? Code, string? Expected, string? Actual) ParseMismatch(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null, null);
        }

        var openParen = raw.IndexOf('(');
        var closeParen = raw.LastIndexOf(')');
        if (openParen <= 0 || closeParen <= openParen)
        {
            return (raw.Trim(), null, null);
        }

        var code = raw[..openParen].Trim();
        var detail = raw[(openParen + 1)..closeParen];
        var expected = TryGetMismatchPart(detail, "expected=");
        var actual = TryGetMismatchPart(detail, "actual=");
        return (code, expected, actual);
    }

    private static HdrParityResult BuildHdrParityResult(
        CaptureRuntimeSnapshot runtimeSnapshot,
        HdrValidationResult hdrValidation,
        IReadOnlyList<string> mismatches)
    {
        var hdrRequested = runtimeSnapshot.HdrOutputActive || (runtimeSnapshot.RequestedHdrEnabled ?? false);
        var taxonomy = BuildMismatchTaxonomy(mismatches);
        var hasHdrFailure = taxonomy.Any(entry =>
            entry.Category.Equals("HDR", StringComparison.OrdinalIgnoreCase) ||
            entry.Category.Equals("Colorimetry", StringComparison.OrdinalIgnoreCase));
        var verified = hdrRequested
            ? hdrValidation.HdrMetadataPresent == true && !hasHdrFailure
            : true;
        var status = !hdrRequested
            ? "NotRequested"
            : verified
                ? "Verified"
                : runtimeSnapshot.HdrAutoDowngraded
                    ? "Downgraded"
                    : "Mismatch";
        return new HdrParityResult
        {
            Requested = hdrRequested,
            Activated = runtimeSnapshot.HdrOutputActive,
            Verified = verified,
            Downgraded = runtimeSnapshot.HdrAutoDowngraded,
            VerificationLevel = hdrValidation.VerificationLevel,
            Status = status,
            MismatchTaxonomy = taxonomy
        };
    }

    private static IReadOnlyList<MismatchTaxonomyEntry> BuildMismatchTaxonomy(IReadOnlyList<string> mismatches)
    {
        if (mismatches == null || mismatches.Count == 0)
        {
            return Array.Empty<MismatchTaxonomyEntry>();
        }

        var entries = new List<MismatchTaxonomyEntry>(mismatches.Count);
        foreach (var mismatch in mismatches)
        {
            var (code, expected, actual) = ParseMismatch(mismatch);
            var normalizedCode = code ?? mismatch;
            var category = normalizedCode switch
            {
                var c when c.StartsWith("pixfmt", StringComparison.OrdinalIgnoreCase) => "HDR",
                var c when c.StartsWith("colorimetry", StringComparison.OrdinalIgnoreCase) => "Colorimetry",
                var c when c.StartsWith("hdr-metadata", StringComparison.OrdinalIgnoreCase) => "HDR",
                var c when c.StartsWith("cadence", StringComparison.OrdinalIgnoreCase) => "Cadence",
                var c when c.StartsWith("fps", StringComparison.OrdinalIgnoreCase) => "Timing",
                var c when c.StartsWith("resolution", StringComparison.OrdinalIgnoreCase) => "Geometry",
                _ => "General"
            };
            var severity = category is "HDR" or "Colorimetry"
                ? "Error"
                : category == "Cadence"
                    ? "Warning"
                    : "Info";

            entries.Add(new MismatchTaxonomyEntry
            {
                Category = category,
                Code = normalizedCode,
                Severity = severity,
                Expected = expected,
                Actual = actual
            });
        }

        return entries;
    }

    private static string? TryGetMismatchPart(string detail, string keyPrefix)
    {
        var index = detail.IndexOf(keyPrefix, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return null;
        }

        var start = index + keyPrefix.Length;
        if (start >= detail.Length)
        {
            return null;
        }

        var end = detail.IndexOf(',', start);
        if (end < 0)
        {
            end = detail.Length;
        }

        return detail[start..end].Trim();
    }

    private static RecordingVerificationResult CreateEarlyFailure(
        string? outputPath, string message, string mismatchCode,
        bool fileExists = false, long? fileSizeBytes = null)
        => new()
        {
            Succeeded = false,
            Message = message,
            OutputPath = outputPath,
            FileExists = fileExists,
            FileSizeBytes = fileSizeBytes ?? 0,
            VerificationMode = "none",
            PrimaryMismatchCode = mismatchCode,
            Mismatches = new[] { mismatchCode }
        };

    private static RecordingVerificationResult CreateFfprobeFailure(string outputPath, long fileSize, string reason)
        => new()
        {
            Succeeded = false,
            Message = $"Strict verification failed: {reason}",
            OutputPath = outputPath,
            FileExists = true,
            FileSizeBytes = fileSize,
            VerificationMode = "ffprobe",
            PrimaryMismatchCode = RecordingFailureCodes.FfprobeFailed,
            Mismatches = new[] { RecordingFailureCodes.FfprobeFailed }
        };

    private readonly record struct CadenceMetrics(
        int SampleCount,
        double ObservedFps,
        double ExpectedIntervalMs,
        double AverageIntervalMs,
        double P95IntervalMs,
        double MaxIntervalMs,
        double JitterStdDevMs,
        long SevereGapCount,
        double SevereGapPercent,
        long EstimatedDroppedFrames,
        double EstimatedDropPercent);

    private readonly record struct HdrSideDataProbeResult(
        bool? MetadataPresent,
        IReadOnlyList<string> SideDataTypes,
        Exception? OutputReadFailure = null);

    private readonly record struct CadenceProbeResult(
        CadenceMetrics? Metrics,
        Exception? OutputReadFailure = null);

    private async Task<CadenceProbeResult> AnalyzeCadenceMetricsAsync(
        string outputPath,
        double? expectedFrameRate,
        CancellationToken cancellationToken)
    {
        // Use -show_packets instead of -show_frames so ffprobe reads container
        // packet timestamps directly without software-decoding every 4K120 frame.
        var cadenceArgs =
            "-v error " +
            "-select_streams v:0 " +
            "-show_packets " +
            "-show_entries packet=pts_time,dts_time " +
            "-of json " +
            $"\"{outputPath}\"";

        var probe = await _processSupervisor.RunAsync(
            CreateFfprobeProcessSpec(outputPath, cadenceArgs, timeoutMs: 20000),
            cancellationToken).ConfigureAwait(false);

        if (probe.GetOutputReadFailure() is { } readFailure)
        {
            return new CadenceProbeResult(null, readFailure);
        }

        if (!probe.Started || probe.TimedOut || probe.ExitCode != 0 || string.IsNullOrWhiteSpace(probe.StdOut))
        {
            return default;
        }

        try
        {
            using var document = JsonDocument.Parse(probe.StdOut);
            JsonElement entriesElement;
            if (document.RootElement.TryGetProperty("packets", out var packetsElement) &&
                packetsElement.ValueKind == JsonValueKind.Array)
            {
                entriesElement = packetsElement;
            }
            else if (document.RootElement.TryGetProperty("frames", out var framesElement) &&
                     framesElement.ValueKind == JsonValueKind.Array)
            {
                entriesElement = framesElement;
            }
            else
            {
                return default;
            }

            var timestamps = new List<double>(capacity: 4096);
            var isSorted = true;
            var lastRawTimestamp = double.NegativeInfinity;
            foreach (var entry in entriesElement.EnumerateArray())
            {
                var timestamp = TryGetFrameTimestampSeconds(entry);
                if (!timestamp.HasValue)
                {
                    continue;
                }

                if (timestamp.Value < lastRawTimestamp)
                {
                    isSorted = false;
                }

                lastRawTimestamp = timestamp.Value;
                timestamps.Add(timestamp.Value);
            }

            if (!isSorted && timestamps.Count > 1)
            {
                // Packet stream order is DTS order; sort into presentation order so B-frames do not look like jitter.
                timestamps.Sort();
            }

            var intervalsMs = new List<double>(capacity: Math.Max(0, timestamps.Count - 1));
            for (var i = 1; i < timestamps.Count; i++)
            {
                var deltaMs = (timestamps[i] - timestamps[i - 1]) * 1000.0;
                if (deltaMs > 0 && deltaMs < 5000)
                {
                    intervalsMs.Add(deltaMs);
                }
            }

            if (intervalsMs.Count < 1)
            {
                return default;
            }

            return new CadenceProbeResult(ComputeCadenceMetrics(intervalsMs, expectedFrameRate));
        }
        catch (Exception ex)
        {
            Logger.Log($"AnalyzeCadenceMetricsAsync ffprobe JSON parse failed: {ex.Message}");
            return default;
        }
    }

    private static CadenceMetrics ComputeCadenceMetrics(IReadOnlyList<double> intervalsMs, double? expectedFrameRate)
    {
        var sampleCount = intervalsMs.Count;
        var sum = 0.0;
        var max = 0.0;
        for (var i = 0; i < sampleCount; i++)
        {
            var value = intervalsMs[i];
            sum += value;
            if (value > max)
            {
                max = value;
            }
        }

        var average = sum / sampleCount;
        var observedFps = average > double.Epsilon ? 1000.0 / average : 0;
        var expectedIntervalMs = expectedFrameRate.HasValue && expectedFrameRate.Value > 0
            ? 1000.0 / expectedFrameRate.Value
            : average;
        var severeGapThresholdMs = expectedIntervalMs * 2.25;

        var varianceSum = 0.0;
        long severeGapCount = 0;
        long estimatedDroppedFrames = 0;
        for (var i = 0; i < sampleCount; i++)
        {
            var value = intervalsMs[i];
            var delta = value - average;
            varianceSum += delta * delta;

            if (value >= severeGapThresholdMs)
            {
                severeGapCount++;
            }

            if (expectedIntervalMs > double.Epsilon)
            {
                var missingFrames = (long)Math.Floor((value + expectedIntervalMs * 0.20) / expectedIntervalMs) - 1;
                if (missingFrames > 0)
                {
                    estimatedDroppedFrames += missingFrames;
                }
            }
        }

        var jitterStdDevMs = Math.Sqrt(varianceSum / sampleCount);
        var sorted = intervalsMs.ToArray();
        Array.Sort(sorted);
        var p95IntervalMs = PercentileHelpers.FromSorted(sorted, 0.95);
        var severeGapPercent = severeGapCount <= 0
            ? 0
            : (double)severeGapCount / Math.Max(1, sampleCount) * 100.0;
        var estimatedDropPercent = estimatedDroppedFrames <= 0
            ? 0
            : (double)estimatedDroppedFrames / Math.Max(1, sampleCount + estimatedDroppedFrames) * 100.0;

        return new CadenceMetrics(
            SampleCount: sampleCount,
            ObservedFps: observedFps,
            ExpectedIntervalMs: expectedIntervalMs,
            AverageIntervalMs: average,
            P95IntervalMs: p95IntervalMs,
            MaxIntervalMs: max,
            JitterStdDevMs: jitterStdDevMs,
            SevereGapCount: severeGapCount,
            SevereGapPercent: severeGapPercent,
            EstimatedDroppedFrames: estimatedDroppedFrames,
            EstimatedDropPercent: estimatedDropPercent);
    }

    private static double? TryGetFrameTimestampSeconds(JsonElement frame)
    {
        return TryGetJsonDouble(frame, "pts_time")
            ?? TryGetJsonDouble(frame, "best_effort_timestamp_time")
            ?? TryGetJsonDouble(frame, "pkt_pts_time")
            ?? TryGetJsonDouble(frame, "dts_time")
            ?? TryGetJsonDouble(frame, "pkt_dts_time");
    }

    private static double? TryGetJsonDouble(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.Number when property.TryGetDouble(out var number) => number,
            JsonValueKind.String when double.TryParse(property.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private async Task<HdrSideDataProbeResult> ProbeHdrSideDataAsync(
        string outputPath,
        CancellationToken cancellationToken)
    {
        var args =
            "-v error " +
            "-select_streams v:0 " +
            "-show_entries stream=side_data_list " +
            "-of json " +
            $"\"{outputPath}\"";

        var probe = await _processSupervisor.RunAsync(
            CreateFfprobeProcessSpec(outputPath, args, timeoutMs: 10000),
            cancellationToken).ConfigureAwait(false);

        if (probe.GetOutputReadFailure() is { } readFailure)
        {
            return new HdrSideDataProbeResult(null, Array.Empty<string>(), readFailure);
        }

        if (!probe.Started || probe.TimedOut || probe.ExitCode != 0 || string.IsNullOrWhiteSpace(probe.StdOut))
        {
            return new HdrSideDataProbeResult(null, Array.Empty<string>());
        }

        try
        {
            using var document = JsonDocument.Parse(probe.StdOut);
            if (!document.RootElement.TryGetProperty("streams", out var streams) ||
                streams.ValueKind != JsonValueKind.Array ||
                streams.GetArrayLength() == 0)
            {
                return new HdrSideDataProbeResult(null, Array.Empty<string>());
            }

            var stream = streams[0];
            if (!stream.TryGetProperty("side_data_list", out var sideDataList) ||
                sideDataList.ValueKind != JsonValueKind.Array)
            {
                return new HdrSideDataProbeResult(false, Array.Empty<string>());
            }

            var sideDataTypes = new List<string>();
            foreach (var sideData in sideDataList.EnumerateArray())
            {
                if (!sideData.TryGetProperty("side_data_type", out var typeProperty))
                {
                    continue;
                }

                var type = typeProperty.GetString();
                if (string.IsNullOrWhiteSpace(type))
                {
                    continue;
                }

                sideDataTypes.Add(type);
                if (type.Contains("Mastering", StringComparison.OrdinalIgnoreCase) ||
                    type.Contains("Content light", StringComparison.OrdinalIgnoreCase))
                {
                    return new HdrSideDataProbeResult(true, sideDataTypes);
                }
            }

            return new HdrSideDataProbeResult(false, sideDataTypes);
        }
        catch (Exception ex)
        {
            Logger.Log($"ProbeHdrSideDataAsync ffprobe JSON parse failed: {ex.Message}");
            return new HdrSideDataProbeResult(null, Array.Empty<string>());
        }
    }

    private Task<ProcessRunResult> ProbeFfprobeAvailabilityAsync(CancellationToken cancellationToken)
        => _processSupervisor.RunAsync(
            CreateFfprobeProcessSpec(outputPath: null, arguments: "-version", timeoutMs: 4000),
            cancellationToken);

    private static Dictionary<string, string> ParseKeyValueOutput(string output)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = rawLine.IndexOf('=');
            if (idx <= 0 || idx >= rawLine.Length - 1)
            {
                continue;
            }

            var key = rawLine[..idx].Trim();
            var value = rawLine[(idx + 1)..].Trim();
            if (key.Length == 0)
            {
                continue;
            }

            values[key] = value;
        }

        return values;
    }

    private static uint? TryParseUInt(string? value)
    {
        return uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static double? TryParseRational(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        var slash = trimmed.IndexOf('/');
        if (slash > 0 && slash < trimmed.Length - 1)
        {
            var numRaw = trimmed[..slash];
            var denRaw = trimmed[(slash + 1)..];
            if (double.TryParse(numRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator) &&
                double.TryParse(denRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator) &&
                Math.Abs(denominator) > double.Epsilon)
            {
                return numerator / denominator;
            }
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var direct))
        {
            return direct;
        }

        return null;
    }

    private ProcessSpec CreateFfprobeProcessSpec(string? outputPath, string arguments, int timeoutMs)
        => new()
        {
            FileName = _ffprobePath,
            Arguments = arguments,
            TimeoutMs = timeoutMs,
            WorkingDirectory = string.IsNullOrWhiteSpace(outputPath)
                ? null
                : Path.GetDirectoryName(outputPath),
            PriorityClass = ProcessPriorityClass.BelowNormal
        };

    private static string FindFfprobePath()
    {
        return FfmpegRuntimeLocator.FindToolPath("ffprobe.exe");
    }
}
