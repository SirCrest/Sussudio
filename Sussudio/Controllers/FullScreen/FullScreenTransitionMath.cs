using System;

namespace Sussudio.Controllers;

internal readonly record struct ScreenPointInt(int X, int Y);

internal readonly record struct ScreenRectInt(int X, int Y, int Width, int Height)
{
    public bool IsValid => Width > 0 && Height > 0;
}

internal readonly record struct FullScreenFlipTransform(
    float Scale,
    float TranslationX,
    float TranslationY,
    bool HasMotion);

/// <summary>
/// Pure monitor-space FLIP geometry for fullscreen lift-off (enter) and settle-back (exit).
/// Maps the fitted preview rectangle from windowed client DIPs into physical monitor space so
/// fullscreen transitions always originate from and land back at the preview's exact on-screen
/// position regardless of window placement, DPI scaling, or multi-monitor coordinates.
/// </summary>
internal static class FullScreenTransitionMath
{
    private const float MinScale = 0.05f;
    private const float MaxScale = 4.0f;
    private const double MinScaleDelta = 0.002;
    private const double MinTranslationDelta = 0.5;

    public static PreviewLayoutRect ProjectClientRectToMonitorDip(
        PreviewLayoutRect clientRectDip,
        ScreenPointInt clientScreenOriginPhys,
        ScreenRectInt monitorOuterBoundsPhys,
        double sourceScale,
        double? targetScale = null)
    {
        if (!clientRectDip.IsValid ||
            !monitorOuterBoundsPhys.IsValid ||
            !double.IsFinite(sourceScale) || sourceScale <= 0)
        {
            return default;
        }

        var dstScale = targetScale ?? sourceScale;
        if (!double.IsFinite(dstScale) || dstScale <= 0)
        {
            return default;
        }

        var physCenterX = clientScreenOriginPhys.X + (clientRectDip.CenterX * sourceScale);
        var physCenterY = clientScreenOriginPhys.Y + (clientRectDip.CenterY * sourceScale);
        var physWidth = clientRectDip.Width * sourceScale;
        var physHeight = clientRectDip.Height * sourceScale;

        return new PreviewLayoutRect(
            CenterX: (physCenterX - monitorOuterBoundsPhys.X) / dstScale,
            CenterY: (physCenterY - monitorOuterBoundsPhys.Y) / dstScale,
            Width: physWidth / dstScale,
            Height: physHeight / dstScale);
    }

    public static PreviewLayoutRect ComputeMonitorFullScreenFittedRect(
        ScreenRectInt monitorOuterBoundsPhys,
        double scale,
        int? sourceWidth,
        int? sourceHeight)
    {
        if (!monitorOuterBoundsPhys.IsValid || !double.IsFinite(scale) || scale <= 0)
        {
            return default;
        }

        var monW = monitorOuterBoundsPhys.Width / scale;
        var monH = monitorOuterBoundsPhys.Height / scale;
        var container = new PreviewLayoutRect(monW * 0.5, monH * 0.5, monW, monH);
        return PreviewLayoutFlipMath.ComputeFittedRect(container, sourceWidth, sourceHeight);
    }

    /// <summary>
    /// Computes the starting Composition transform applied to the fullscreen preview host on
    /// frame 0 of Enter Fullscreen so it sits pixel-for-pixel at <paramref name="preVideoInMonDip"/>
    /// before lifting smoothly to (Scale=1, Translation=0).
    /// </summary>
    public static FullScreenFlipTransform ComputeEnterLiftStart(
        PreviewLayoutRect preVideoInMonDip,
        PreviewLayoutRect postFullScreenVideoDip)
    {
        return ComputeUniformTransform(fromRect: preVideoInMonDip, relativeToBaseRect: postFullScreenVideoDip);
    }

    /// <summary>
    /// Computes the target Composition transform applied to the fullscreen preview host during
    /// Exit Fullscreen so it shrinks smoothly from (Scale=1, Translation=0) directly onto
    /// <paramref name="targetWindowedVideoInMonDip"/> before restoring the windowed presenter.
    /// </summary>
    public static FullScreenFlipTransform ComputeExitSettleTarget(
        PreviewLayoutRect currentFullScreenVideoDip,
        PreviewLayoutRect targetWindowedVideoInMonDip)
    {
        return ComputeUniformTransform(fromRect: targetWindowedVideoInMonDip, relativeToBaseRect: currentFullScreenVideoDip);
    }

    public static float CompensateCornerRadiusForScale(float desiredScreenCornerRadius, float visualScale)
    {
        if (!float.IsFinite(desiredScreenCornerRadius) || desiredScreenCornerRadius <= 0f)
        {
            return 0f;
        }

        var safeScale = float.IsFinite(visualScale) && visualScale > 0.05f ? visualScale : 1f;
        return Math.Clamp(desiredScreenCornerRadius / safeScale, 0f, 48f);
    }

    /// <summary>
    /// Verifies that the fullscreen preview host has finished resizing to the target monitor's
    /// logical DIP dimensions so intermediate layout passes before <c>SetPresenter(FullScreen)</c>
    /// finishes do not launch the lift animation from an incomplete target rectangle.
    /// </summary>
    public static bool IsFullScreenHostLayoutReady(
        double hostWidthDip,
        double hostHeightDip,
        ScreenRectInt monitorOuterBoundsPhys,
        double scale,
        double toleranceDip = 4.0)
    {
        if (!double.IsFinite(hostWidthDip) || !double.IsFinite(hostHeightDip) ||
            hostWidthDip <= 0 || hostHeightDip <= 0)
        {
            return false;
        }

        if (!monitorOuterBoundsPhys.IsValid || !double.IsFinite(scale) || scale <= 0)
        {
            return true;
        }

        var expectedW = monitorOuterBoundsPhys.Width / scale;
        var expectedH = monitorOuterBoundsPhys.Height / scale;
        return Math.Abs(hostWidthDip - expectedW) <= toleranceDip &&
               Math.Abs(hostHeightDip - expectedH) <= toleranceDip;
    }

    /// <summary>
    /// Verifies that the root window layout has finished resizing back to its windowed
    /// logical DIP dimensions after <c>SetPresenter(Overlapped)</c> so chrome restoration and
    /// visual reset run in one atomic layout pass without an intermediate monitor-wide frame.
    /// Accounts for DPI changes while in fullscreen so saved DIP measurements from a previous
    /// scale do not stall restoration until the fallback timer fires.
    /// </summary>
    public static bool IsWindowedRootLayoutReady(
        double rootWidthDip,
        double rootHeightDip,
        double expectedRootWidthDip,
        double expectedRootHeightDip,
        ScreenRectInt preFullScreenBoundsPhys,
        ScreenRectInt monitorOuterBoundsPhys,
        double scale,
        double savedScale = 0.0,
        bool isMaximized = false,
        double toleranceDip = 8.0)
    {
        if (!double.IsFinite(rootWidthDip) || !double.IsFinite(rootHeightDip) ||
            rootWidthDip <= 0 || rootHeightDip <= 0)
        {
            return false;
        }

        var scaleUnchanged =
            !double.IsFinite(savedScale) || savedScale <= 0 ||
            !double.IsFinite(scale) || scale <= 0 ||
            Math.Abs(savedScale - scale) <= 0.005;

        if (scaleUnchanged &&
            double.IsFinite(expectedRootWidthDip) && expectedRootWidthDip > 0 &&
            double.IsFinite(expectedRootHeightDip) && expectedRootHeightDip > 0)
        {
            return Math.Abs(rootWidthDip - expectedRootWidthDip) <= toleranceDip &&
                   Math.Abs(rootHeightDip - expectedRootHeightDip) <= toleranceDip;
        }

        if (!double.IsFinite(scale) || scale <= 0)
        {
            return true;
        }

        if (isMaximized)
        {
            if (!monitorOuterBoundsPhys.IsValid)
            {
                return true;
            }

            var monH = monitorOuterBoundsPhys.Height / scale;
            // A maximized window on a monitor with a visible taskbar is shorter than the
            // full monitor height; once rootHeightDip drops below monitor height (or if
            // the window has no taskbar offset), accept immediately.
            return rootHeightDip < monH - toleranceDip ||
                   (scaleUnchanged &&
                    double.IsFinite(expectedRootHeightDip) &&
                    Math.Abs(expectedRootHeightDip - monH) <= toleranceDip);
        }

        if (!preFullScreenBoundsPhys.IsValid)
        {
            return true;
        }

        var maxWindowW = preFullScreenBoundsPhys.Width / scale;
        var maxWindowH = preFullScreenBoundsPhys.Height / scale;
        if (monitorOuterBoundsPhys.IsValid)
        {
            var monW = monitorOuterBoundsPhys.Width / scale;
            var monH = monitorOuterBoundsPhys.Height / scale;
            var windowSmallerThanMonitor =
                maxWindowW < monW - toleranceDip ||
                maxWindowH < monH - toleranceDip;
            if (!windowSmallerThanMonitor)
            {
                return true;
            }
        }

        return rootWidthDip <= maxWindowW + toleranceDip &&
               rootHeightDip <= maxWindowH + toleranceDip;
    }

    public static bool CanPreShrinkBeforeRestore(
        ScreenRectInt savedMonitorBounds,
        ScreenRectInt currentMonitorBounds,
        bool savedTimelineVisible,
        bool currentTimelineVisible,
        PreviewLayoutRect savedWindowedVideoInMonDip,
        bool savedStatsVisible = false,
        bool currentStatsVisible = false,
        bool savedSettingsVisible = false,
        bool currentSettingsVisible = false,
        int? savedSourceWidth = null,
        int? savedSourceHeight = null,
        int? currentSourceWidth = null,
        int? currentSourceHeight = null,
        double savedScale = 1.0,
        double currentScale = 1.0)
    {
        if (!savedWindowedVideoInMonDip.IsValid ||
            !savedMonitorBounds.IsValid ||
            savedMonitorBounds != currentMonitorBounds ||
            savedTimelineVisible != currentTimelineVisible ||
            savedStatsVisible != currentStatsVisible ||
            savedSettingsVisible != currentSettingsVisible ||
            !double.IsFinite(savedScale) || savedScale <= 0 ||
            !double.IsFinite(currentScale) || currentScale <= 0 ||
            Math.Abs(savedScale - currentScale) > 0.005)
        {
            return false;
        }

        var savedHasAspect = savedSourceWidth is > 0 && savedSourceHeight is > 0;
        var currentHasAspect = currentSourceWidth is > 0 && currentSourceHeight is > 0;
        if (savedHasAspect != currentHasAspect)
        {
            return false;
        }

        if (savedHasAspect)
        {
            var savedAspect = (double)savedSourceWidth!.Value / savedSourceHeight!.Value;
            var currentAspect = (double)currentSourceWidth!.Value / currentSourceHeight!.Value;
            if (Math.Abs(savedAspect - currentAspect) > 0.005)
            {
                return false;
            }
        }

        return true;
    }

    private static FullScreenFlipTransform ComputeUniformTransform(
        PreviewLayoutRect fromRect,
        PreviewLayoutRect relativeToBaseRect)
    {
        if (!fromRect.IsValid || !relativeToBaseRect.IsValid)
        {
            return new FullScreenFlipTransform(1f, 0f, 0f, false);
        }

        var sx = fromRect.Width / relativeToBaseRect.Width;
        var sy = fromRect.Height / relativeToBaseRect.Height;
        var uniform = (float)Math.Clamp(Math.Min(sx, sy), MinScale, MaxScale);
        var tx = fromRect.CenterX - relativeToBaseRect.CenterX;
        var ty = fromRect.CenterY - relativeToBaseRect.CenterY;

        var hasMotion =
            Math.Abs(uniform - 1.0f) >= MinScaleDelta ||
            Math.Abs(tx) >= MinTranslationDelta ||
            Math.Abs(ty) >= MinTranslationDelta;

        return hasMotion
            ? new FullScreenFlipTransform(uniform, (float)tx, (float)ty, true)
            : new FullScreenFlipTransform(1f, 0f, 0f, false);
    }
}
