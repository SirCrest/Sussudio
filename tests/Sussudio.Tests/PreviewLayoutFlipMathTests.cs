using System;
using System.Numerics;
using Sussudio.Controllers;
using Xunit;

namespace Sussudio.Tests;

public sealed class PreviewLayoutFlipMathTests
{
    [Fact]
    public void ComputeFittedRect_PreservesSourceAspectInWiderAndTallerContainers()
    {
        var widerContainer = new PreviewLayoutRect(CenterX: 800, CenterY: 450, Width: 1600, Height: 600);
        var fittedInWider = PreviewLayoutFlipMath.ComputeFittedRect(widerContainer, 1920, 1080);

        Assert.Equal(800, fittedInWider.CenterX, precision: 3);
        Assert.Equal(450, fittedInWider.CenterY, precision: 3);
        Assert.Equal(600, fittedInWider.Height, precision: 3);
        Assert.Equal(600 * (16.0 / 9.0), fittedInWider.Width, precision: 2);

        var tallerContainer = new PreviewLayoutRect(CenterX: 500, CenterY: 600, Width: 800, Height: 1000);
        var fittedInTaller = PreviewLayoutFlipMath.ComputeFittedRect(tallerContainer, 1920, 1080);

        Assert.Equal(500, fittedInTaller.CenterX, precision: 3);
        Assert.Equal(600, fittedInTaller.CenterY, precision: 3);
        Assert.Equal(800, fittedInTaller.Width, precision: 3);
        Assert.Equal(800 / (16.0 / 9.0), fittedInTaller.Height, precision: 2);
    }

    [Fact]
    public void ComputeFittedRect_FillsContainerWhenSourceUnknown()
    {
        var container = new PreviewLayoutRect(CenterX: 400, CenterY: 300, Width: 800, Height: 600);

        var fitted = PreviewLayoutFlipMath.ComputeFittedRect(container, null, null);

        Assert.Equal(container, fitted);
    }

    [Fact]
    public void ComputeInvert_MapsPostRectBackToPreRectWithUniformScale()
    {
        var pre = new PreviewLayoutRect(CenterX: 600, CenterY: 400, Width: 1280, Height: 720);
        var post = new PreviewLayoutRect(CenterX: 480, CenterY: 340, Width: 960, Height: 540);

        var flip = PreviewLayoutFlipMath.ComputeInvert(pre, post, uniformScale: true);

        Assert.True(flip.HasMotion);
        Assert.Equal(1280f / 960f, flip.StartScaleX, precision: 4);
        Assert.Equal(flip.StartScaleX, flip.StartScaleY, precision: 4);
        Assert.Equal(120f, flip.StartTranslationX, precision: 3);
        Assert.Equal(60f, flip.StartTranslationY, precision: 3);
    }

    [Fact]
    public void ComputeInvert_SuppressesSubPixelLayoutJitter()
    {
        var pre = new PreviewLayoutRect(CenterX: 500.0, CenterY: 300.0, Width: 1000.0, Height: 562.5);
        var post = new PreviewLayoutRect(CenterX: 500.2, CenterY: 300.1, Width: 1000.2, Height: 562.6);

        var flip = PreviewLayoutFlipMath.ComputeInvert(pre, post, uniformScale: true);

        Assert.False(flip.HasMotion);
        Assert.Equal(1f, flip.StartScaleX);
        Assert.Equal(0f, flip.StartTranslationX);
    }

    [Fact]
    public void InterpolateRect_InterpolatesCenterAndSizeLinearly()
    {
        var from = new PreviewLayoutRect(CenterX: 100, CenterY: 200, Width: 800, Height: 450);
        var to = new PreviewLayoutRect(CenterX: 300, CenterY: 400, Width: 1200, Height: 675);

        var mid = PreviewLayoutFlipMath.InterpolateRect(from, to, 0.5);

        Assert.Equal(200, mid.CenterX, precision: 4);
        Assert.Equal(300, mid.CenterY, precision: 4);
        Assert.Equal(1000, mid.Width, precision: 4);
        Assert.Equal(562.5, mid.Height, precision: 4);
    }

    [Fact]
    public void EvaluateCubicBezier_RespectsEndpointsAndEaseOutProfile()
    {
        var p1 = new Vector2(0.16f, 1.0f);
        var p2 = new Vector2(0.30f, 1.0f);

        Assert.Equal(0.0, PreviewLayoutFlipMath.EvaluateCubicBezier(0.0, p1, p2), precision: 6);
        Assert.Equal(1.0, PreviewLayoutFlipMath.EvaluateCubicBezier(1.0, p1, p2), precision: 6);

        var quarter = PreviewLayoutFlipMath.EvaluateCubicBezier(0.25, p1, p2);
        var half = PreviewLayoutFlipMath.EvaluateCubicBezier(0.50, p1, p2);
        var threeQuarter = PreviewLayoutFlipMath.EvaluateCubicBezier(0.75, p1, p2);

        // Ease-out curves advance faster early and remain monotonically increasing.
        Assert.True(quarter > 0.5);
        Assert.True(half > quarter);
        Assert.True(threeQuarter > half);
        Assert.True(threeQuarter < 1.0);
    }
}
