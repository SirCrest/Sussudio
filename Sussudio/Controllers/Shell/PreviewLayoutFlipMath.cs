using System;
using System.Numerics;

namespace Sussudio.Controllers;

internal readonly record struct PreviewLayoutRect(double CenterX, double CenterY, double Width, double Height)
{
    public bool IsValid =>
        double.IsFinite(CenterX) &&
        double.IsFinite(CenterY) &&
        double.IsFinite(Width) &&
        double.IsFinite(Height) &&
        Width > 0 &&
        Height > 0;
}

internal readonly record struct PreviewFlipTransform(
    float StartScaleX,
    float StartScaleY,
    float StartTranslationX,
    float StartTranslationY,
    bool HasMotion);

/// <summary>
/// Pure FLIP (First-Last-Invert-Play) geometry and easing helpers for smooth
/// GPU-composited preview layout transitions. Kept WinUI-free so unit tests
/// exercise the exact math directly.
/// </summary>
internal static class PreviewLayoutFlipMath
{
    private const double MinScaleDelta = 0.002;
    private const double MinTranslationDeltaPx = 0.5;
    private const double MinScaleFactor = 0.25;
    private const double MaxScaleFactor = 4.0;

    /// <summary>
    /// Computes the fitted video rectangle (centered inside <paramref name="container"/>)
    /// for a given source aspect ratio. Falls back to the container rect when source
    /// dimensions are unavailable.
    /// </summary>
    public static PreviewLayoutRect ComputeFittedRect(
        PreviewLayoutRect container,
        int? sourceWidth,
        int? sourceHeight)
    {
        if (!container.IsValid)
        {
            return default;
        }

        var srcW = (double)(sourceWidth ?? 0);
        var srcH = (double)(sourceHeight ?? 0);
        if (srcW <= 0 || srcH <= 0)
        {
            return container;
        }

        var srcAspect = srcW / srcH;
        var dstAspect = container.Width / container.Height;
        double fitW;
        double fitH;
        if (srcAspect > dstAspect)
        {
            fitW = container.Width;
            fitH = container.Width / srcAspect;
        }
        else
        {
            fitH = container.Height;
            fitW = container.Height * srcAspect;
        }

        return new PreviewLayoutRect(container.CenterX, container.CenterY, fitW, fitH);
    }

    /// <summary>
    /// Computes the starting GPU composition transform that visually places the
    /// <paramref name="post"/> layout back onto the <paramref name="pre"/> rectangle.
    /// Animating from this transform to identity glides the preview smoothly without
    /// per-frame layout passes.
    /// </summary>
    public static PreviewFlipTransform ComputeInvert(
        PreviewLayoutRect pre,
        PreviewLayoutRect post,
        bool uniformScale = true)
    {
        if (!pre.IsValid || !post.IsValid)
        {
            return new PreviewFlipTransform(1f, 1f, 0f, 0f, HasMotion: false);
        }

        var rawScaleX = Math.Clamp(pre.Width / post.Width, MinScaleFactor, MaxScaleFactor);
        var rawScaleY = Math.Clamp(pre.Height / post.Height, MinScaleFactor, MaxScaleFactor);
        var scaleX = uniformScale ? Math.Sqrt(rawScaleX * rawScaleY) : rawScaleX;
        var scaleY = uniformScale ? scaleX : rawScaleY;
        var tx = pre.CenterX - post.CenterX;
        var ty = pre.CenterY - post.CenterY;

        var hasMotion =
            Math.Abs(scaleX - 1.0) >= MinScaleDelta ||
            Math.Abs(scaleY - 1.0) >= MinScaleDelta ||
            Math.Abs(tx) >= MinTranslationDeltaPx ||
            Math.Abs(ty) >= MinTranslationDeltaPx;

        if (!hasMotion)
        {
            return new PreviewFlipTransform(1f, 1f, 0f, 0f, HasMotion: false);
        }

        return new PreviewFlipTransform((float)scaleX, (float)scaleY, (float)tx, (float)ty, HasMotion: true);
    }

    /// <summary>
    /// Evaluates the visually rendered rectangle partway through an active FLIP
    /// animation so mid-flight interruptions seamlessly pick up from the current
    /// on-screen position instead of popping to the settled target.
    /// </summary>
    public static PreviewLayoutRect InterpolateRect(
        PreviewLayoutRect from,
        PreviewLayoutRect to,
        double easedProgress)
    {
        var t = Math.Clamp(easedProgress, 0.0, 1.0);
        return new PreviewLayoutRect(
            from.CenterX + ((to.CenterX - from.CenterX) * t),
            from.CenterY + ((to.CenterY - from.CenterY) * t),
            from.Width + ((to.Width - from.Width) * t),
            from.Height + ((to.Height - from.Height) * t));
    }

    /// <summary>
    /// Evaluates the cubic-bezier easing curve <c>(x1, y1, x2, y2)</c> at normalized
    /// time <paramref name="t"/> using Newton-Raphson refinement with bisection fallback.
    /// Matches WinUI Composition's <c>CreateCubicBezierEasingFunction</c>.
    /// </summary>
    public static double EvaluateCubicBezier(double t, Vector2 p1, Vector2 p2)
    {
        if (t <= 0.0) return 0.0;
        if (t >= 1.0) return 1.0;

        // Solve Bx(u) = t for u in [0, 1].
        var u = t;
        var lo = 0.0;
        var hi = 1.0;
        for (var i = 0; i < 8; i++)
        {
            var x = SampleBezier(u, p1.X, p2.X) - t;
            if (Math.Abs(x) < 1e-5)
            {
                break;
            }

            if (x < 0) lo = u;
            else hi = u;

            var dx = SampleBezierDerivative(u, p1.X, p2.X);
            if (Math.Abs(dx) > 1e-6)
            {
                var next = u - (x / dx);
                u = next > lo && next < hi ? next : 0.5 * (lo + hi);
            }
            else
            {
                u = 0.5 * (lo + hi);
            }
        }

        return Math.Clamp(SampleBezier(u, p1.Y, p2.Y), 0.0, 1.0);
    }

    private static double SampleBezier(double u, double p1, double p2)
    {
        var inv = 1.0 - u;
        return (3.0 * inv * inv * u * p1) +
               (3.0 * inv * u * u * p2) +
               (u * u * u);
    }

    private static double SampleBezierDerivative(double u, double p1, double p2)
    {
        var inv = 1.0 - u;
        return (3.0 * inv * inv * p1) +
               (6.0 * inv * u * (p2 - p1)) +
               (3.0 * u * u * (1.0 - p2));
    }
}
