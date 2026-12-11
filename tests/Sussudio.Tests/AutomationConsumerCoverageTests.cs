using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Sussudio.Models;
using Xunit;

namespace Sussudio.Tests;

/// <summary>
/// A new <see cref="AutomationCommandKind"/> must be handled by the app dispatcher and
/// projected by both external consumers (ssctl and the MCP server). The pipe protocol has no
/// compile-time seam between those three projects, so completeness is checked by requiring each
/// consumer to name the typed command. AutomationClient and send-automation-command.ps1 resolve
/// any catalog command by name and need no per-command wiring.
/// </summary>
public sealed class AutomationConsumerCoverageTests
{
    // Deliberate gaps. Each entry must still be a real gap: a stale exemption fails the test, so
    // projecting the command later forces the exemption to be deleted.
    private static readonly IReadOnlyDictionary<string, string> SsctlExemptions = new Dictionary<string, string>
    {
        ["Authenticate"] = "Credentials travel in the request envelope; there is no operator-facing command.",
    };

    private static readonly IReadOnlyDictionary<string, string> McpExemptions = new Dictionary<string, string>
    {
        ["Authenticate"] = "Credentials travel in the request envelope; there is no tool for it.",
        ["GetAudioRampTrace"] = "Not projected as an MCP tool when this check was added.",
        ["GetAutomationManifest"] = "The MCP bridge reads the manifest internally; it is not exposed as a tool.",
    };

    [Fact]
    public void EveryCommandIsHandledByTheAppDispatcher()
        => AssertCovered("Sussudio/Services/Automation", new Dictionary<string, string>(), "app dispatcher");

    [Fact]
    public void EveryCommandIsProjectedBySsctl()
        => AssertCovered(new[] { "tools/ssctl", "tools/DiagnosticSession", "tools/Common" }, SsctlExemptions, "ssctl");

    [Fact]
    public void EveryCommandIsProjectedByTheMcpServer()
        => AssertCovered("tools/McpServer", McpExemptions, "MCP server");

    private static void AssertCovered(string directory, IReadOnlyDictionary<string, string> exemptions, string consumer)
        => AssertCovered(new[] { directory }, exemptions, consumer);

    private static void AssertCovered(string[] directories, IReadOnlyDictionary<string, string> exemptions, string consumer)
    {
        var root = FindRepositoryRoot();
        var source = string.Join("\n", directories.SelectMany(directory => EnumerateSource(Path.Combine(root, directory))));
        var named = Enum.GetNames<AutomationCommandKind>()
            .Where(name => Regex.IsMatch(source, @"\bAutomationCommandKind\." + Regex.Escape(name) + @"\b"))
            .ToHashSet(StringComparer.Ordinal);

        var missing = Enum.GetNames<AutomationCommandKind>()
            .Where(name => !named.Contains(name) && !exemptions.ContainsKey(name))
            .ToArray();
        Assert.True(missing.Length == 0,
            $"The {consumer} never names these AutomationCommandKind members: {string.Join(", ", missing)}. " +
            "Wire the command through every consumer (dispatcher, ssctl, MCP server) or add a reasoned exemption.");

        var stale = exemptions.Keys.Where(named.Contains).ToArray();
        Assert.True(stale.Length == 0,
            $"The {consumer} now names {string.Join(", ", stale)}; delete the exemption.");
    }

    private static IEnumerable<string> EnumerateSource(string directory)
        => Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(File.ReadAllText);

    internal static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Sussudio.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException($"Could not locate repository root from '{AppContext.BaseDirectory}'.");
    }
}
