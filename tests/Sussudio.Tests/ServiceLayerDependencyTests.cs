using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Sussudio.Tests;

/// <summary>
/// Services depend in one direction: Automation -> Capture -> Flashback. Lower-level services
/// (Audio, Telemetry, Preview, Recording, Gpu, NativeXu, Performance, Runtime, Contracts, Interop)
/// must not reach up into Capture, Flashback or Automation. Namespaces mirror the folder under
/// Sussudio/Services, so a reference to a higher layer has to be a using directive or a qualified
/// name; both are visible once comments and string literals are removed.
/// </summary>
public sealed class ServiceLayerDependencyTests
{
    private static readonly string[] LowerLayers =
        { "Audio", "Telemetry", "Preview", "Recording", "Gpu", "NativeXu", "Performance", "Runtime", "Contracts", "Interop" };

    private static readonly IReadOnlyDictionary<string, string[]> ForbiddenTargets = BuildForbiddenTargets();

    public static IEnumerable<object[]> Layers() => ForbiddenTargets.Keys.Select(layer => new object[] { layer });

    [Theory]
    [MemberData(nameof(Layers))]
    public void LayerDoesNotReferenceHigherLayers(string layer)
    {
        var folder = Path.Combine(AutomationConsumerCoverageTests.FindRepositoryRoot(), "Sussudio", "Services", layer);
        Assert.True(Directory.Exists(folder), $"Service layer folder is missing: {folder}");

        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
        {
            var code = StripCommentsAndStrings(File.ReadAllText(file));
            foreach (var target in ForbiddenTargets[layer])
            {
                var match = Regex.Match(code, @"(?<![\w.])(?:Sussudio\.Services\.)?" + target + @"\.[A-Z]\w*|using\s+Sussudio\.Services\." + target + @"\b");
                if (match.Success)
                {
                    violations.Add($"{Path.GetRelativePath(folder, file)} -> {target} ('{match.Value}')");
                }
            }
        }

        Assert.True(violations.Count == 0,
            $"Services/{layer} must not depend on a higher layer:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    private static IReadOnlyDictionary<string, string[]> BuildForbiddenTargets()
    {
        var map = new Dictionary<string, string[]>
        {
            ["Flashback"] = new[] { "Capture", "Automation" },
            ["Capture"] = new[] { "Automation" },
        };
        foreach (var layer in LowerLayers)
        {
            map[layer] = new[] { "Capture", "Flashback", "Automation" };
        }

        return map;
    }

    private static string StripCommentsAndStrings(string code)
    {
        var withoutBlocks = Regex.Replace(code, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var withoutLines = Regex.Replace(withoutBlocks, @"//[^\r\n]*", string.Empty);
        var withoutVerbatim = Regex.Replace(withoutLines, "@\"(?:[^\"]|\"\")*\"", "\"\"");
        return Regex.Replace(withoutVerbatim, "\"(?:[^\"\\\\\\r\\n]|\\\\.)*\"", "\"\"");
    }
}
