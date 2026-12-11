using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Sussudio.Tests;

/// <summary>
/// A partial class is not an architectural boundary. A type may span several files only when it is
/// one of the deliberate families below; every other split should be a real type with an owner.
/// Adding a family is a design decision: give it a reason here, in review.
/// </summary>
public sealed class PartialFamilyPolicyTests
{
    private static readonly IReadOnlyDictionary<string, string> DeliberateFamilies = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["CaptureService"] = "transition state, preview lifecycle, recording lifecycle, Flashback orchestration, snapshots",
        ["AutomationDiagnosticsHub"] = "polling loop, snapshot projection, realtime and Flashback evaluation",
        ["AutomationCommandDispatcher"] = "one port-typed router with perf, audio-probe and UI-automation command groups",
        ["D3D11PreviewRenderer"] = "facade/thread, render passes, resource lifetime, GPU timing",
        ["FlashbackPlaybackController"] = "public admission/state, playback-thread commands, frame decode and pacing",
        ["LibAvEncoder"] = "encoder lifecycle, video frame path, audio path",
        ["MainViewModel"] = "manual-binding facade with audio and Flashback state partials",
        ["NativeXuAudioControlService"] = "established two-way split of one XU control service",
        ["FrameRateTimingPolicy"] = "established two-way split of one selection policy",
        ["CommandHandlers"] = "ssctl command handlers grouped by command family",
    };

    // System.Text.Json and Regex source generators require a partial declaration.
    private static readonly Regex GeneratedContext = new(@"JsonContext$", RegexOptions.Compiled);

    private static readonly Regex PartialDeclaration = new(
        @"(?m)^[ \t]*(?:(?:public|internal|private|protected|sealed|static|abstract|unsafe|readonly)\s+)*partial\s+(?:class|struct|record|interface)\s+(\w+)",
        RegexOptions.Compiled);

    [Fact]
    public void OnlyDeliberateFamiliesSpanSeveralFiles()
    {
        var root = AutomationConsumerCoverageTests.FindRepositoryRoot();
        var filesByType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var projectRoot in new[] { "Sussudio", "Sussudio.Automation.Contracts", "tools" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root, projectRoot), "*.cs", SearchOption.AllDirectories))
            {
                if (IsBuildOutput(file))
                {
                    continue;
                }

                foreach (Match match in PartialDeclaration.Matches(File.ReadAllText(file)))
                {
                    var type = match.Groups[1].Value;
                    if (!filesByType.TryGetValue(type, out var files))
                    {
                        filesByType[type] = files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    }

                    files.Add(Path.GetRelativePath(root, file));
                }
            }
        }

        var unplanned = filesByType
            .Where(entry => entry.Value.Count > 1
                && !DeliberateFamilies.ContainsKey(entry.Key)
                && !GeneratedContext.IsMatch(entry.Key))
            .Select(entry => $"{entry.Key}: {string.Join(", ", entry.Value.OrderBy(path => path, StringComparer.Ordinal))}")
            .ToArray();
        Assert.True(unplanned.Length == 0,
            "A partial class is not an architectural boundary. These types span several files without being a deliberate family " +
            $"(see PartialFamilyPolicyTests.DeliberateFamilies):{Environment.NewLine}{string.Join(Environment.NewLine, unplanned)}");

        var retired = DeliberateFamilies.Keys
            .Where(type => !filesByType.TryGetValue(type, out var files) || files.Count < 2)
            .ToArray();
        Assert.True(retired.Length == 0,
            $"These families no longer span several files; delete them from DeliberateFamilies: {string.Join(", ", retired)}");
    }

    private static bool IsBuildOutput(string path)
        => path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
            || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}");
}
