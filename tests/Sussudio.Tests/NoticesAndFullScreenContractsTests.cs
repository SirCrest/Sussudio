using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Sussudio.Tests;

public sealed class NoticesAndFullScreenContractsTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace WinUiNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    [Fact]
    public void NoticesDrawerLivesInsidePreviewStageRowAndStartsCollapsed()
    {
        var mainWindowPath = Path.Combine(RuntimeContractSource.GetRepoRoot(), "Sussudio", "MainWindow.xaml");
        var document = XDocument.Load(mainWindowPath);

        var drawer = document
            .Descendants()
            .Single(e => (string?)e.Attribute(XamlNs + "Name") == "NoticesDrawerPanel");

        var parentGrid = drawer.Parent;
        Assert.NotNull(parentGrid);
        Assert.Equal("Grid", parentGrid!.Name.LocalName);
        Assert.Equal("1", (string?)parentGrid.Attribute("Grid.Row"));
        Assert.Equal("Collapsed", (string?)drawer.Attribute("Visibility"));

        var infoBarNames = drawer
            .Descendants(WinUiNs + "InfoBar")
            .Select(e => (string?)e.Attribute(XamlNs + "Name"))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("RecordingUnavailableInfoBar", infoBarNames);
        Assert.Contains("DiskWarningInfoBar", infoBarNames);
        Assert.Contains("FlashbackHealthInfoBar", infoBarNames);
        Assert.Contains("RecordingRecoveryInfoBar", infoBarNames);

        var toggle = document
            .Descendants()
            .Single(e => (string?)e.Attribute(XamlNs + "Name") == "NoticesToggleButton");
        Assert.Equal("Collapsed", (string?)toggle.Attribute("Visibility"));
        Assert.Equal("{StaticResource GxSegmentToggleStyle}", (string?)toggle.Attribute("Style"));
    }

    [Fact]
    public void NoticeResourcesStayMonochromeWithNoUnusedSeverityPalette()
    {
        var resourcesPath = Path.Combine(RuntimeContractSource.GetRepoRoot(), "Sussudio", "Themes", "AppResources.xaml");
        var xaml = File.ReadAllText(resourcesPath);

        Assert.DoesNotContain("SeverityDot", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SeverityCriticalBrush", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SeverityWarningBrush", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SeverityInfoBrush", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SeveritySuccessBrush", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"SeverityGlyph\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void MainWindowCustomStaticResourcesAllResolveToDefinedKeys()
    {
        var repoRoot = RuntimeContractSource.GetRepoRoot();
        var mainWindowXaml = File.ReadAllText(Path.Combine(repoRoot, "Sussudio", "MainWindow.xaml"));
        var appResourcesXaml = File.ReadAllText(Path.Combine(repoRoot, "Sussudio", "Themes", "AppResources.xaml"));
        var appXaml = File.ReadAllText(Path.Combine(repoRoot, "Sussudio", "App.xaml"));

        var definedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in new[] { mainWindowXaml, appResourcesXaml, appXaml })
        {
            foreach (Match match in Regex.Matches(source, @"x:Key=""([^""]+)"""))
            {
                definedKeys.Add(match.Groups[1].Value);
            }
        }

        var missingKeys = Regex.Matches(mainWindowXaml, @"StaticResource\s+([A-Za-z0-9_]+)")
            .Select(m => m.Groups[1].Value)
            .Where(k => k.StartsWith("Gx", StringComparison.Ordinal) ||
                        k.StartsWith("Notice", StringComparison.Ordinal) ||
                        k.StartsWith("Severity", StringComparison.Ordinal) ||
                        k.StartsWith("SettingsShelf", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Where(k => !definedKeys.Contains(k))
            .ToArray();

        Assert.Empty(missingKeys);
    }

    [Fact]
    public void FullScreenControllerEnablesCompositionTranslationBeforeEveryTranslationWrite()
    {
        var controllerPath = Path.Combine(
            RuntimeContractSource.GetRepoRoot(),
            "Sussudio", "Controllers", "FullScreen", "FullScreenController.cs");
        var lines = File.ReadAllLines(controllerPath);

        var unguardedLines = new List<int>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].Contains("Properties.InsertVector3(\"Translation\"", StringComparison.Ordinal))
            {
                continue;
            }

            var lookbackStart = Math.Max(0, i - 10);
            var hasEnable = false;
            for (var j = lookbackStart; j < i; j++)
            {
                if (lines[j].Contains("SetIsTranslationEnabled(", StringComparison.Ordinal))
                {
                    hasEnable = true;
                    break;
                }
            }

            if (!hasEnable)
            {
                unguardedLines.Add(i + 1);
            }
        }

        Assert.Empty(unguardedLines);
    }

    [Theory]
    [InlineData(0, "Notices")]
    [InlineData(1, "1 notice")]
    [InlineData(2, "2 notices")]
    [InlineData(4, "4 notices")]
    public void NoticesDrawerControllerFormatsTooltipAndImplementsDisposal(int count, string expected)
    {
        var controllerType = SussudioAssembly.Load().GetType("Sussudio.Controllers.NoticesDrawerController", throwOnError: true)!;
        Assert.True(typeof(IDisposable).IsAssignableFrom(controllerType));

        var formatMethod = controllerType.GetMethod(
            "FormatNoticeTooltip",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var actual = (string)formatMethod.Invoke(null, new object[] { count })!;
        Assert.Equal(expected, actual);
    }
}
