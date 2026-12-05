namespace Polson.Tests.Animation;

using System;
using System.Linq;

using Polson.Animation;

using SkiaSharp;

using Xunit;
using Xunit.Abstractions;

using static MotionCompositionTests;

/// <summary>
/// Noise distort (<c>comp.noiseDistort</c>) and the hand-made line built on it (<c>comp.roughen</c>): edges pushed by
/// noise, the field held or boiled in steps, refused where it cannot go, and drawn as Synfig's own noise distort draws it.
/// </summary>
public class MotionNoiseDistortTests(ITestOutputHelper output) : TestsRuntime
{
    #region Methods
    /// <summary>Dark bars and a disc on white: sharp edges in both directions, for a distortion to move.</summary>
    private static MotionComposition Bars(double width = 160, double height = 96, double fps = 1, double duration = 2)
    {
        var comp = new MotionToolkit().Composition(Opts(("width", width), ("height", height), ("fps", fps), ("duration", duration)));
        comp.Fill(Opts(("color", "#ffffff")));
        for (var x = 10d; x < width; x += 30)
            comp.Rectangle(Opts(("point1", new[] { x, 8d }), ("point2", new[] { x + 12, height - 8 }), ("color", "#1d3557")));
        comp.Circle(Opts(("origin", new[] { width / 2, height / 2 }), ("radius", height / 4), ("color", "#e63946")));
        return comp;
    }

    private static SKBitmap Frame(MotionComposition comp, double t)
    {
        using var frame = comp.Render(t);
        return frame.SkBitmap.Copy();
    }

    private static double Changed(SKBitmap a, SKBitmap b) => Differing(a, b, 24);

    /// <summary>Synfig draws the same distortion from the .sif's native noise distort, still, drifting, turbulent and boiling.</summary>
    [Theory]
    [InlineData("cosine", 0d, false, 0d)]
    [InlineData("linear", 0d, false, 0d)]
    [InlineData("cubic", 0d, false, 0d)]
    [InlineData("cosine", 0.6, false, 0d)]
    [InlineData("cosine", 0d, true, 0d)]
    [InlineData("cosine", 0d, false, 1d)]
    public void SynfigDrawsTheSameDistortion(string smooth, double speed, bool turbulent, double boil)
    {
        if (SynfigOracle.Find() is not { } synfig) return;

        var comp = Bars();
        var options = Opts(("displacement", new[] { 10d, 6d }), ("size", 40d), ("seed", 5d), ("detail", 3d), ("smooth", smooth), ("turbulent", turbulent));
        if (speed > 0) options["speed"] = speed;
        if (boil > 0) options["boil"] = boil;
        comp.NoiseDistort(options);
        var name = $"distort-{smooth}-{speed}-{turbulent}-{boil}";
        var theirs = SynfigOracle.Render(synfig, comp, name, output);
        Assert.Equal(comp.FrameCount, theirs.Length);
        for (var i = 0; i < theirs.Length; i++)
        {
            using var ours = comp.Render(i);
            using var bitmap = theirs[i];
            SynfigOracle.Dump(ours.SkBitmap, bitmap, $"{name}-{i}");
            var differing = Differing(ours.SkBitmap, bitmap, 24);
            output.WriteLine($"{name} frame {i}: {differing:P2} differ by more than 24, {Differing(ours.SkBitmap, bitmap, 8):P2} by more than 8");
            Assert.True(differing < 0.02, $"{differing:P2} differ from synfig at frame {i}");
        }
    }

    /// <summary>A slow field, its finest octave 16 px or more, is evaluated on a 4 px grid and interpolated: still Synfig's.</summary>
    [Fact]
    public void SynfigDrawsTheSameSlowFieldFromTheGrid()
    {
        if (SynfigOracle.Find() is not { } synfig) return;

        var comp = Bars(duration: 0);
        comp.NoiseDistort(Opts(("displacement", 16d), ("size", 120d), ("seed", 9d), ("detail", 2d)));
        var theirs = SynfigOracle.Render(synfig, comp, "distort-slow", output);
        using var ours = comp.Render(0);
        using var bitmap = theirs[0];
        SynfigOracle.Dump(ours.SkBitmap, bitmap, "distort-slow");
        var differing = Differing(ours.SkBitmap, bitmap, 24);
        output.WriteLine($"slow field: {differing:P2} differ by more than 24, {Differing(ours.SkBitmap, bitmap, 8):P2} by more than 8");
        Assert.True(differing < 0.02, $"{differing:P2} differ from synfig");
    }

    /// <summary>Without boil the field holds; with boil 12 it holds within a twelfth of a second and changes at the next.</summary>
    [Fact]
    public void BoilRedrawsTheFieldInStepsAndOnlyThen()
    {
        var still = Bars(fps: 24);
        still.NoiseDistort(Opts(("displacement", 8d), ("size", 30d), ("detail", 2d)));
        using (var a = Frame(still, 0))
        using (var b = Frame(still, 1))
            Assert.Equal(0, Changed(a, b));

        var boiling = Bars(fps: 24);
        boiling.NoiseDistort(Opts(("displacement", 8d), ("size", 30d), ("detail", 2d), ("boil", 12d)));
        using var f0 = Frame(boiling, 0);
        using var f1 = Frame(boiling, 1 / 24d);           // the same step
        using var f2 = Frame(boiling, 2 / 24d);           // the next
        Assert.Equal(0, Changed(f0, f1));
        Assert.True(Changed(f0, f2) > 0.01, "the next step should be a new field");
        Assert.Contains("<animated type=\"integer\">", boiling.ToSif());
    }

    /// <summary>
    /// Roughen moves edges by about its swing and no further: the middle of a bar is still the bar, and pixels change only
    /// along edges. A group of nothing stays nothing.
    /// </summary>
    [Fact]
    public void RoughenMovesEdgesByItsSwingOnly()
    {
        var clean = Bars(width: 640, height: 360);
        var rough = Bars(width: 640, height: 360);
        rough.Roughen(Opts(("edge", 2d), ("wobble", 3d)));
        using var a = Frame(clean, 0);
        using var b = Frame(rough, 0);
        Assert.InRange(Changed(a, b), 0.005, 0.15);
        Assert.Equal(a.GetPixel(16, 180), b.GetPixel(16, 180));          // the middle of the first bar
        Assert.Equal(a.GetPixel(320, 180), b.GetPixel(320, 180));        // the middle of the disc
        Assert.Equal(a.GetPixel(30, 180), b.GetPixel(30, 180));          // white between bars, beyond the swing

        var empty = new MotionToolkit().Composition(Opts(("width", 64d), ("height", 64d)));
        empty.Fill(Opts(("color", "#ffffff")));
        empty.Group().Roughen();
        using var e = Frame(empty, 0);
        Assert.Equal(SKColors.White, e.GetPixel(32, 32));
    }

    [Fact]
    public void BadOptionsAreRefusedAndSvgCannotHoldIt()
    {
        var comp = new MotionToolkit().Composition();
        Assert.Throws<ArgumentException>(() => comp.NoiseDistort(Opts(("smooth", "perlin"))));
        Assert.Throws<ArgumentException>(() => comp.NoiseDistort(Opts(("detail", 11d))));
        Assert.Throws<ArgumentException>(() => comp.NoiseDistort(Opts(("boil", 12d), ("speed", 1d))));
        Assert.Throws<ArgumentException>(() => comp.NoiseDistort(Opts(("blend", "multiply"))));
        Assert.Throws<ArgumentException>(() => comp.Roughen(Opts(("edge", 0d), ("wobble", 0d))));
        Assert.Throws<ArgumentException>(() => comp.Roughen(Opts(("edge", -1d))));
        Assert.Throws<ArgumentException>(() => comp.Roughen(Opts(("jitter", 2d))));
        comp.Roughen();
        Assert.Contains("cannot be written as animated SVG", Assert.Throws<InvalidOperationException>(() => comp.ToSvg()).Message);
    }
    #endregion
}
