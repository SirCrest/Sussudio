using Sussudio.Controllers;
using Xunit;

namespace Sussudio.Tests;

public class FullScreenTransitionMathTests
{
    [Fact]
    public void ProjectClientRectToMonitorDip_SingleMonitor200PercentDpi_MapsExactPhysicalPosition()
    {
        // 3840x2160 monitor at 200% DPI (1920x1080 DIPs).
        // Window client origin at physical (300, 200) -> (150, 100) DIPs.
        var monitor = new ScreenRectInt(0, 0, 3840, 2160);
        var clientOrigin = new ScreenPointInt(300, 200);
        var clientVideo = new PreviewLayoutRect(CenterX: 700, CenterY: 420, Width: 1280, Height: 720);

        var projected = FullScreenTransitionMath.ProjectClientRectToMonitorDip(
            clientVideo, clientOrigin, monitor, sourceScale: 2.0);

        Assert.Equal(850.0, projected.CenterX, 3);
        Assert.Equal(520.0, projected.CenterY, 3);
        Assert.Equal(1280.0, projected.Width, 3);
        Assert.Equal(720.0, projected.Height, 3);
    }

    [Fact]
    public void ProjectClientRectToMonitorDip_SecondaryMonitorPositiveOffset_SubtractsMonitorOrigin()
    {
        // Secondary monitor starts at X = 3840, Y = 120, scale 1.5.
        var monitor = new ScreenRectInt(3840, 120, 2560, 1440);
        var clientOrigin = new ScreenPointInt(4140, 270); // +300px X (+200 DIP), +150px Y (+100 DIP)
        var clientVideo = new PreviewLayoutRect(CenterX: 500, CenterY: 300, Width: 960, Height: 540);

        var projected = FullScreenTransitionMath.ProjectClientRectToMonitorDip(
            clientVideo, clientOrigin, monitor, sourceScale: 1.5);

        Assert.Equal(700.0, projected.CenterX, 3);
        Assert.Equal(400.0, projected.CenterY, 3);
        Assert.Equal(960.0, projected.Width, 3);
        Assert.Equal(540.0, projected.Height, 3);
    }

    [Fact]
    public void ComputeEnterLiftStart_FloatingBottomRightWindow_StartsExactlyAtWindowLocation()
    {
        var monitor = new ScreenRectInt(0, 0, 3840, 2160);
        var fullScreenVideo = FullScreenTransitionMath.ComputeMonitorFullScreenFittedRect(
            monitor, scale: 2.0, sourceWidth: 3840, sourceHeight: 2160);
        var preVideoInMon = new PreviewLayoutRect(CenterX: 1400, CenterY: 750, Width: 960, Height: 540);

        var transform = FullScreenTransitionMath.ComputeEnterLiftStart(preVideoInMon, fullScreenVideo);

        Assert.True(transform.HasMotion);
        Assert.Equal(0.5f, transform.Scale, 4);
        // Fullscreen center is (960, 540), so starting translation is (+440, +210).
        Assert.Equal(440f, transform.TranslationX, 3);
        Assert.Equal(210f, transform.TranslationY, 3);
    }

    [Fact]
    public void ComputeExitSettleTarget_IsExactDualOfEnterLiftStart()
    {
        var fullScreenVideo = new PreviewLayoutRect(CenterX: 960, CenterY: 540, Width: 1920, Height: 1080);
        var windowedVideo = new PreviewLayoutRect(CenterX: 720, CenterY: 480, Width: 1280, Height: 720);

        var enter = FullScreenTransitionMath.ComputeEnterLiftStart(windowedVideo, fullScreenVideo);
        var exit = FullScreenTransitionMath.ComputeExitSettleTarget(fullScreenVideo, windowedVideo);

        Assert.Equal(enter.Scale, exit.Scale, 5);
        Assert.Equal(enter.TranslationX, exit.TranslationX, 5);
        Assert.Equal(enter.TranslationY, exit.TranslationY, 5);
        Assert.True(exit.HasMotion);
    }

    [Fact]
    public void CompensateCornerRadiusForScale_PreservesScreenSpaceSixPxRadius()
    {
        var localRadius = FullScreenTransitionMath.CompensateCornerRadiusForScale(6f, 0.5f);
        Assert.Equal(12f, localRadius, 3);
        Assert.Equal(0f, FullScreenTransitionMath.CompensateCornerRadiusForScale(0f, 0.5f));
    }

    [Fact]
    public void CanPreShrinkBeforeRestore_ReturnsFalseWhenTimelineOrMonitorChanged()
    {
        var mon = new ScreenRectInt(0, 0, 3840, 2160);
        var otherMon = new ScreenRectInt(0, 0, 2560, 1440);
        var rect = new PreviewLayoutRect(800, 450, 1280, 720);

        Assert.True(FullScreenTransitionMath.CanPreShrinkBeforeRestore(mon, mon, false, false, rect));
        Assert.False(FullScreenTransitionMath.CanPreShrinkBeforeRestore(mon, mon, false, true, rect));
        Assert.False(FullScreenTransitionMath.CanPreShrinkBeforeRestore(mon, otherMon, false, false, rect));
        Assert.False(FullScreenTransitionMath.CanPreShrinkBeforeRestore(mon, mon, false, false, default));
    }

    [Fact]
    public void CanPreShrinkBeforeRestore_ReturnsFalseWhenStatsSettingsOrSourceAspectChanged()
    {
        var mon = new ScreenRectInt(0, 0, 3840, 2160);
        var rect = new PreviewLayoutRect(800, 450, 1280, 720);

        Assert.True(FullScreenTransitionMath.CanPreShrinkBeforeRestore(
            mon, mon, false, false, rect,
            savedStatsVisible: true, currentStatsVisible: true,
            savedSettingsVisible: false, currentSettingsVisible: false,
            savedSourceWidth: 1920, savedSourceHeight: 1080,
            currentSourceWidth: 3840, currentSourceHeight: 2160));

        // Stats dock toggled while in fullscreen.
        Assert.False(FullScreenTransitionMath.CanPreShrinkBeforeRestore(
            mon, mon, false, false, rect,
            savedStatsVisible: true, currentStatsVisible: false));

        // Settings shelf toggled while in fullscreen.
        Assert.False(FullScreenTransitionMath.CanPreShrinkBeforeRestore(
            mon, mon, false, false, rect,
            savedSettingsVisible: false, currentSettingsVisible: true));

        // Source aspect changed (16:9 -> 4:3) while in fullscreen.
        Assert.False(FullScreenTransitionMath.CanPreShrinkBeforeRestore(
            mon, mon, false, false, rect,
            savedSourceWidth: 1920, savedSourceHeight: 1080,
            currentSourceWidth: 1440, currentSourceHeight: 1080));
    }

    [Fact]
    public void IsFullScreenHostLayoutReady_FiltersIntermediateWindowedSizes()
    {
        // 3840x2160 at 200% DPI -> expected 1920x1080 DIPs.
        var mon = new ScreenRectInt(0, 0, 3840, 2160);

        // Premature layout pass before SetPresenter(FullScreen) expands the window.
        Assert.False(FullScreenTransitionMath.IsFullScreenHostLayoutReady(1280, 720, mon, 2.0));
        // Fullscreen target within tolerance.
        Assert.True(FullScreenTransitionMath.IsFullScreenHostLayoutReady(1920, 1080, mon, 2.0));
        Assert.True(FullScreenTransitionMath.IsFullScreenHostLayoutReady(1918, 1079, mon, 2.0));
    }

    [Fact]
    public void IsWindowedRootLayoutReady_FiltersFullscreenRootUntilWmSizeDeliversWindowedSize()
    {
        // 3840x2160 monitor at 200% DPI (1920x1080 DIPs); floating window 1487x893 DIPs.
        var mon = new ScreenRectInt(0, 0, 3840, 2160);
        var winBounds = new ScreenRectInt(216, 80, 2974, 1786);

        // Fullscreen root (1920x1080) and wrong intermediate sizes must be rejected.
        Assert.False(FullScreenTransitionMath.IsWindowedRootLayoutReady(
            1920, 1080, 1487, 893, winBounds, mon, 2.0));
        Assert.False(FullScreenTransitionMath.IsWindowedRootLayoutReady(
            1700, 950, 1487, 893, winBounds, mon, 2.0));

        // Restored windowed root within tolerance must be accepted.
        Assert.True(FullScreenTransitionMath.IsWindowedRootLayoutReady(
            1487, 893, 1487, 893, winBounds, mon, 2.0));
        Assert.True(FullScreenTransitionMath.IsWindowedRootLayoutReady(
            1485, 892, 1487, 893, winBounds, mon, 2.0));
    }

    [Fact]
    public void IsWindowedRootLayoutReady_HandlesMaximizedAndMissingSavedRootDimensions()
    {
        var mon = new ScreenRectInt(0, 0, 3840, 2160);
        var floatingWin = new ScreenRectInt(320, 130, 3200, 1900);
        var maximizedWin = new ScreenRectInt(-16, -16, 3872, 2192);

        // Maximized window with taskbar (1920x1032) rejects fullscreen 1920x1080 and accepts 1920x1032.
        Assert.False(FullScreenTransitionMath.IsWindowedRootLayoutReady(
            1920, 1080, 1920, 1032, maximizedWin, mon, 2.0));
        Assert.True(FullScreenTransitionMath.IsWindowedRootLayoutReady(
            1920, 1032, 1920, 1032, maximizedWin, mon, 2.0));

        // Without saved root dimensions, floating window still rejects monitor-sized root.
        Assert.False(FullScreenTransitionMath.IsWindowedRootLayoutReady(
            1920, 1080, 0, 0, floatingWin, mon, 2.0));
        Assert.True(FullScreenTransitionMath.IsWindowedRootLayoutReady(
            1580, 940, 0, 0, floatingWin, mon, 2.0));
    }

    [Fact]
    public void DpiChangeDuringFullScreenSkipsPreShrinkAndAdaptsWindowedRootReadiness()
    {
        var mon = new ScreenRectInt(0, 0, 3840, 2160);
        var floatingWin = new ScreenRectInt(300, 150, 3000, 1800);
        var rect = new PreviewLayoutRect(800, 450, 1280, 720);

        // Pre-shrink must be skipped whenever DPI rasterization scale changes in fullscreen.
        Assert.True(FullScreenTransitionMath.CanPreShrinkBeforeRestore(
            mon, mon, false, false, rect, savedScale: 2.0, currentScale: 2.0));
        Assert.False(FullScreenTransitionMath.CanPreShrinkBeforeRestore(
            mon, mon, false, false, rect, savedScale: 2.0, currentScale: 1.5));

        // Window saved at 200% (1487x893 DIPs, 3000x1800 physical) restored at 150% (~2000x1200 DIPs):
        // fullscreen root at 150% (2560x1440) is rejected while restored 1987x1187 is accepted immediately.
        Assert.False(FullScreenTransitionMath.IsWindowedRootLayoutReady(
            2560, 1440, 1487, 893, floatingWin, mon, scale: 1.5, savedScale: 2.0));
        Assert.True(FullScreenTransitionMath.IsWindowedRootLayoutReady(
            1987, 1187, 1487, 893, floatingWin, mon, scale: 1.5, savedScale: 2.0));

        // Maximized window saved at 200% (1920x1032) restored at 150% (2560x1392):
        // fullscreen 2560x1440 is rejected while maximized 2560x1392 is accepted immediately.
        var maximizedWin = new ScreenRectInt(-16, -16, 3872, 2192);
        Assert.False(FullScreenTransitionMath.IsWindowedRootLayoutReady(
            2560, 1440, 1920, 1032, maximizedWin, mon, scale: 1.5, savedScale: 2.0, isMaximized: true));
        Assert.True(FullScreenTransitionMath.IsWindowedRootLayoutReady(
            2560, 1392, 1920, 1032, maximizedWin, mon, scale: 1.5, savedScale: 2.0, isMaximized: true));
    }

    [Fact]
    public void ResolveRestoredDrawerVisibility_HonorsChangesMadeDuringFullScreen()
    {
        var controllerType = SussudioAssembly.Load().GetType("Sussudio.Controllers.FullScreenController", throwOnError: true)!;
        var resolve = controllerType.GetMethod(
            "ResolveRestoredDrawerVisibility",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;

        bool Resolve(bool preVisual, bool preVm, bool curVm, bool curVisual)
            => (bool)resolve.Invoke(null, new object[] { preVisual, preVm, curVm, curVisual })!;

        // Entered closed, opened via VM/button during fullscreen -> stays open on exit.
        Assert.True(Resolve(preVisual: false, preVm: false, curVm: true, curVisual: true));
        Assert.True(Resolve(preVisual: false, preVm: false, curVm: false, curVisual: true));

        // Entered open, closed via VM during fullscreen -> stays closed on exit.
        Assert.False(Resolve(preVisual: true, preVm: true, curVm: false, curVisual: false));

        // Unchanged while temporarily collapsed for fullscreen -> restores original state.
        Assert.True(Resolve(preVisual: true, preVm: true, curVm: true, curVisual: false));
        Assert.False(Resolve(preVisual: false, preVm: false, curVm: false, curVisual: false));
    }
}
