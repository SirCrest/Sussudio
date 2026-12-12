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

    [Fact]
    public void PreviewRendererOrdersResizeAfterLatencyWaitAndDequeueAndAppliesTransformBeforePresent()
    {
        var repoRoot = RuntimeContractSource.GetRepoRoot();
        var rendererPath = Path.Combine(repoRoot, "Sussudio", "Services", "Preview", "D3D11PreviewRenderer.cs");
        var resourcesPath = Path.Combine(repoRoot, "Sussudio", "Services", "Preview", "D3D11PreviewRenderer.Resources.cs");
        var passesPath = Path.Combine(repoRoot, "Sussudio", "Services", "Preview", "D3D11PreviewRenderer.RenderPasses.cs");

        var rendererSource = File.ReadAllText(rendererPath);
        var resourcesSource = File.ReadAllText(resourcesPath);
        var passesSource = File.ReadAllText(passesPath);

        // In ProcessRenderThreadFrameOrIdle, latency wait and frame dequeue must happen before ResizeBuffers,
        // and ResizeBuffers must happen before RenderFrame so resize->render->transform->present is atomic.
        var methodStart = rendererSource.IndexOf("private bool ProcessRenderThreadFrameOrIdle()", StringComparison.Ordinal);
        var methodEnd = rendererSource.IndexOf("private void TryResizeOutputForPendingFrame()", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var methodBody = rendererSource.Substring(methodStart, methodEnd - methodStart);

        var waitIndex = methodBody.IndexOf("WaitForFrameLatencySignal()", StringComparison.Ordinal);
        var dequeueIndex = methodBody.IndexOf("TryDequeuePendingFrame(out var frame)", StringComparison.Ordinal);
        var resizeIndex = methodBody.IndexOf("TryResizeOutputForPendingFrameCore(enforceNativeFence: true)", StringComparison.Ordinal);
        var renderIndex = methodBody.IndexOf("RenderFrame(frame)", StringComparison.Ordinal);

        Assert.True(waitIndex > 0 && dequeueIndex > waitIndex && resizeIndex > dequeueIndex && renderIndex > resizeIndex,
            $"Expected wait({waitIndex}) < dequeue({dequeueIndex}) < resize({resizeIndex}) < render({renderIndex}).");

        // OnPanelSizeChanged must attempt immediate synchronous MatrixTransform update on the UI thread.
        Assert.Contains("TryApplyCompositionScaleTransformImmediate()", rendererSource, StringComparison.Ordinal);

        // SetLayoutTransitionActive(false) must not subtract ResizeDebounceMilliseconds (must respect settle window).
        Assert.DoesNotContain("- PreviewOutputSizePolicy.ResizeDebounceMilliseconds", rendererSource, StringComparison.Ordinal);

        // ResizeCompositionSwapChain must defer MatrixTransform via _pendingPostResizeTransformUpdate instead of calling it early.
        var resizeStart = resourcesSource.IndexOf("private void ResizeCompositionSwapChain(", StringComparison.Ordinal);
        Assert.True(resizeStart >= 0);
        var resizeBody = resourcesSource.Substring(resizeStart, 1800);
        Assert.Contains("_pendingPostResizeTransformUpdate", resizeBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ApplyCompositionScaleTransform(", resizeBody, StringComparison.Ordinal);

        // PresentAndTrackFrame must apply pending post-resize MatrixTransform right before Present
        // and only clear _pendingPostResizeTransformUpdate after Present succeeds.
        var presentStart = passesSource.IndexOf("private void PresentAndTrackFrame(", StringComparison.Ordinal);
        Assert.True(presentStart >= 0);
        var presentEnd = passesSource.IndexOf("private static void TraceRenderedFrame(", presentStart, StringComparison.Ordinal);
        Assert.True(presentEnd > presentStart);
        var presentBody = passesSource.Substring(presentStart, presentEnd - presentStart);
        var applyBeforePresentIndex = presentBody.IndexOf("ApplyCompositionScaleTransform(", StringComparison.Ordinal);
        var swapChainPresentIndex = presentBody.IndexOf("swapChain.Present(", StringComparison.Ordinal);
        var clearPostResizeIndex = presentBody.IndexOf("Interlocked.Exchange(ref _pendingPostResizeTransformUpdate, 0)", StringComparison.Ordinal);
        Assert.True(
            applyBeforePresentIndex > 0 &&
            swapChainPresentIndex > applyBeforePresentIndex &&
            clearPostResizeIndex > swapChainPresentIndex,
            $"Expected transform apply ({applyBeforePresentIndex}) < swapChain.Present ({swapChainPresentIndex}) < clearPostResize ({clearPostResizeIndex}).");
    }

    [Fact]
    public void FullScreenControllerRestoresWindowedPresenterAtomicallyWithoutBlankChromeFlash()
    {
        var controllerPath = Path.Combine(
            RuntimeContractSource.GetRepoRoot(),
            "Sussudio", "Controllers", "FullScreen", "FullScreenController.cs");
        var source = File.ReadAllText(controllerPath);

        // Must use single atomic MoveAndResize rather than separate Move + Resize calls.
        Assert.Contains("appWindow.MoveAndResize(_preFullScreenBounds)", source, StringComparison.Ordinal);
        Assert.DoesNotContain("appWindow.Move(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("appWindow.Resize(", source, StringComparison.Ordinal);

        // Must filter restored root layout readiness before unhiding chrome and never blank out chrome to opacity 0.
        Assert.Contains("FullScreenTransitionMath.IsWindowedRootLayoutReady(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("SetRestoredChromeOpacityImmediate(0f)", source, StringComparison.Ordinal);

        // Must never swallow synchronous restoration exceptions and must support shutdown cancellation.
        Assert.DoesNotContain("return done ? Task.CompletedTask : completion.Task;", source, StringComparison.Ordinal);
        Assert.Contains("public void CancelForShutdown()", source, StringComparison.Ordinal);
    }
}
