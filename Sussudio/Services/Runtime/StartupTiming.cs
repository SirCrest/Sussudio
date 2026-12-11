using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace Sussudio.Services.Runtime;

/// <summary>
/// Lightweight QPC milestone recorder for measuring app launch latency from process entry
/// through window reveal, capture init, first rendered frame, and splash dismissal.
/// </summary>
internal static class StartupTiming
{
    private static long _originTimestamp = Stopwatch.GetTimestamp();
    private static readonly ConcurrentDictionary<string, byte> LoggedMilestones = new(StringComparer.Ordinal);

    public static void MarkProcessStart()
    {
        Interlocked.Exchange(ref _originTimestamp, Stopwatch.GetTimestamp());
    }

    public static double ElapsedMilliseconds
    {
        get
        {
            var elapsedTicks = Stopwatch.GetTimestamp() - Interlocked.Read(ref _originTimestamp);
            return elapsedTicks > 0
                ? elapsedTicks * 1000.0 / Stopwatch.Frequency
                : 0.0;
        }
    }

    public static void MarkOnce(string stage, string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(stage) || !LoggedMilestones.TryAdd(stage, 0))
        {
            return;
        }

        var elapsedMs = ElapsedMilliseconds.ToString("0.0", CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(detail))
        {
            Logger.Log($"STARTUP_TIMING stage={stage} elapsed_ms={elapsedMs}");
            return;
        }

        Logger.Log($"STARTUP_TIMING stage={stage} elapsed_ms={elapsedMs} {detail}");
    }
}
