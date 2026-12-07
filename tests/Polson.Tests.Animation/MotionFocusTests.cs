namespace Polson.Tests.Animation;

using System;
using System.Collections.Generic;
using System.Linq;

using Polson.Animation;
using SkiaSharp;
using Xunit;

using static MotionCompositionTests;

/// <summary>
/// <c>comp.focus</c>: the parts named stay as drawn while the rest is mixed toward the ground, step by step; and its
/// problems, each proved by a fault planted in a scene that has none.
/// </summary>
/// <remarks>After Visualize's focus steps and <c>plant-look.mjs</c> (MIT, © 2026 Aaryan).</remarks>
public class MotionFocusTests : TestsRuntime
{
    #region Fields
    private static readonly SKColor Ground = new(0xf4, 0xf1, 0xea), Red = new(0xd0, 0x30, 0x30), Blue = new(0x20, 0x40, 0xc0),
        Stripe = new(0x10, 0x10, 0x10);
    #endregion

    #region Methods
    /// <summary>
    /// Three discs on a paper ground, 'a', 'b' and a pair 'c1' and 'c2' in a group 'pair', a label, and a dark stripe under
    /// 'b' that a faded 'b' would show through; 640 × 360, 6 s.
    /// </summary>
    private static (MotionComposition Comp, MotionText Label) Scene()
    {
        var comp = new MotionToolkit().Composition(Opts(("width", 640d), ("height", 360d), ("fps", 24d), ("duration", 6d)));
        comp.Fill(Opts(("color", "#f4f1ea")));
        comp.Rectangle(Opts(("point1", new[] { 300d, 60d }), ("point2", new[] { 320d, 300d }), ("color", "#101010"), ("desc", "stripe")));
        comp.Circle(Opts(("origin", new[] { 120d, 180d }), ("radius", 60d), ("color", "#d03030"), ("desc", "a")));
        comp.Circle(Opts(("origin", new[] { 310d, 180d }), ("radius", 60d), ("color", "#2040c0"), ("desc", "b")));
        var pair = comp.Group(Opts(("desc", "pair")));
        pair.Circle(Opts(("origin", new[] { 480d, 120d }), ("radius", 40d), ("color", "#d03030"), ("desc", "c1")));
        pair.Circle(Opts(("origin", new[] { 480d, 250d }), ("radius", 40d), ("color", "#2040c0"), ("desc", "c2")));
        var label = comp.Text(Opts(("text", "Lit"), ("family", "Arial"), ("size", 30d), ("origin", new[] { 120d, 300d }), ("desc", "label")));
        return (comp, label);
    }

    private static object[] Steps(params (double At, object? On)[] steps) => [.. steps.Select(s => Opts(("at", s.At), ("on", s.On)))];

    private static SKColor At(MotionComposition comp, double t, int x, int y) => comp.Render(t).SkBitmap.GetPixel(x, y);

    /// <summary>A colour mixed <paramref name="k"/> of the way toward the ground.</summary>
    private static SKColor Mixed(SKColor c, double k = 0.42) => new(
        (byte)Math.Round(c.Red + (Ground.Red - c.Red) * k), (byte)Math.Round(c.Green + (Ground.Green - c.Green) * k),
        (byte)Math.Round(c.Blue + (Ground.Blue - c.Blue) * k));

    private static void Near(SKColor expected, SKColor actual, string what)
    {
        var off = Math.Max(Math.Abs(expected.Red - actual.Red), Math.Max(Math.Abs(expected.Green - actual.Green), Math.Abs(expected.Blue - actual.Blue)));
        Assert.True(off <= 2 && actual.Alpha == 255, $"{what}: expected {expected}, got {actual}");
    }

    /// <summary>
    /// Before the first step nothing changes; at rest the part named is as drawn and the rest are mixed 42% toward the
    /// ground, the stripe under 'b' not showing through, and the ground itself untouched; the overview restores them all.
    /// </summary>
    [Fact]
    public void TestARecededPartIsMixedTowardTheGroundNotFaded()
    {
        var (comp, _) = Scene();
        var focus = comp.Focus(Steps((1, "a"), (3, null)));

        Near(Blue, At(comp, 0.5, 280, 180), "b before the first step");
        Near(Red, At(comp, 1.4, 120, 180), "a, named, at rest");
        Near(Mixed(Blue), At(comp, 1.4, 280, 180), "b at rest, off the stripe");
        Near(Mixed(Blue), At(comp, 1.4, 310, 180), "b at rest, over the stripe");          // mixed, not faded: the stripe stays hidden
        Near(Mixed(Red), At(comp, 1.4, 480, 120), "c1 at rest");
        Near(Ground, At(comp, 1.4, 20, 20), "the ground at rest");
        Near(Mixed(Stripe), At(comp, 1.4, 310, 70), "the stripe, a part too, where nothing covers it");
        Near(Blue, At(comp, 3.4, 280, 180), "b in the overview");

        var mid = At(comp, 1.2, 280, 180);                                                // eased between, not cut
        Assert.True(mid.Red > Blue.Red + 5 && mid.Red < Mixed(Blue).Red - 5, $"b mid-step: {mid}");
        Assert.Empty(focus.Problems);
        Assert.Equal(1.4, (double)((Dictionary<string, object?>)focus.Steps[0]!)["rest"]!, 6);
    }

    /// <summary>
    /// A group holding the part named is opened, and only its other parts recede; a switch holding it is lit whole. A label
    /// that recedes is put in a group of its own, and its handle follows it: the same bounds, still listed by texts.
    /// </summary>
    [Fact]
    public void TestAGroupHoldingTheNamedPartIsOpenedAndATextFollowsItsLayer()
    {
        var (comp, label) = Scene();
        var before = label.BoundsAt(1.4, Opts(("frame", true)));
        var focus = comp.Focus("c1", Opts(("at", 1d)));

        Near(Red, At(comp, 1.4, 480, 120), "c1, named, in the pair");
        Near(Mixed(Blue), At(comp, 1.4, 480, 250), "c2, beside it in the pair");
        Near(Mixed(Red), At(comp, 1.4, 120, 180), "a");
        Assert.Equal(before, label.BoundsAt(1.4, Opts(("frame", true))));
        Assert.NotNull(label.SettledAt(0));
        Assert.Contains(comp.Texts().Cast<Dictionary<string, object?>>(), t => (string)t["text"]! == "Lit");
        Assert.Empty(focus.Problems);

        var shown = new MotionToolkit().Composition(Opts(("width", 640d), ("height", 360d), ("duration", 3d)));
        shown.Fill(Opts(("color", "#f4f1ea")));
        var faces = shown.Switch(Opts(("active", "smile"), ("desc", "face")));
        faces.Circle(Opts(("origin", new[] { 200d, 180d }), ("radius", 50d), ("color", "#d03030"), ("desc", "smile")));
        faces.Circle(Opts(("origin", new[] { 200d, 180d }), ("radius", 50d), ("color", "#2040c0"), ("desc", "frown")));
        shown.Circle(Opts(("origin", new[] { 450d, 180d }), ("radius", 50d), ("color", "#2040c0"), ("desc", "other")));
        Assert.Empty(shown.Focus("smile", Opts(("at", 1d))).Problems);
        Near(Red, At(shown, 1.4, 200, 180), "the switch's shown face");
        Near(Mixed(Blue), At(shown, 1.4, 450, 180), "the other disc");
    }

    /// <summary>Every fault a focus reports, planted one at a time in a scene where it reports none.</summary>
    public static TheoryData<string> Plants => ["none", "lights nothing", "changes nothing", "drawn after", "blends"];

    /// <summary>
    /// The clean focus says nothing, and each plant says exactly its own problem: a step naming a part not yet drawn; a step
    /// repeating the one before; a part drawn after the call; a part blending by multiply, which a fill cannot recede alone.
    /// </summary>
    [Theory]
    [MemberData(nameof(Plants))]
    public void TestEachPlantedFaultIsSaidByItsOwnProblem(string plant)
    {
        var (comp, _) = Scene();
        comp.Circle(Opts(("origin", new[] { 560d, 320d }), ("radius", 20d), ("color", "#2040c0"),
            ("amount", new MotionToolkit().Nodes.Animated("real", new object[] { Opts(("time", 2.9), ("value", 0d)), Opts(("time", 3d), ("value", 1d)) })),
            ("desc", "late")));
        if (plant == "blends") comp.Circle(Opts(("origin", new[] { 60d, 60d }), ("radius", 30d), ("color", "#808080"), ("blend", "multiply"), ("desc", "shade")));
        var steps = plant switch
        {
            "lights nothing" => Steps((1, "late"), (3, "b")),
            "changes nothing" => Steps((1, "a"), (3, "a")),
            _ => Steps((1, "a"), (3, new[] { "b", "late" })),
        };
        var focus = comp.Focus(steps);
        if (plant == "drawn after") comp.Circle(Opts(("origin", new[] { 60d, 300d }), ("radius", 20d), ("color", "#2040c0"), ("desc", "after")));

        string Kind(string p) => p.Contains("lights nothing") ? "lights nothing" : p.Contains("changes nothing") ? "changes nothing"
            : p.Contains("drawn after") ? "drawn after" : p.Contains("blends by") ? "blends" : "unclaimed: " + p;
        var said = focus.Problems.Select(Kind).Distinct().ToArray();
        Assert.Equal(plant == "none" ? [] : new[] { plant }, said);
        if (plant == "lights nothing") Assert.Contains("lights nothing: none of it is on the frame when the step comes to rest at 1.4 s", focus.Problems[0]);
        if (plant == "drawn after") Assert.Contains("'after' stays lit at 1.4 s", focus.Problems[0]);
        if (plant == "blends") Assert.Contains("'shade' stays lit at 1.4 s though the focus on 'a' does not name it: it blends by 'multiply'", focus.Problems[0]);
    }

    /// <summary>The fills are ordinary layers: a .sif carries each one, onto (13), keyed, named for what it does.</summary>
    [Fact]
    public void TestTheFocusExportsToSif()
    {
        var (comp, _) = Scene();
        comp.Focus(Steps((1, "a"), (3, null)));
        var sif = comp.ToSif();
        Assert.Contains("desc=\"focus: recede\"", sif);
        Assert.Contains("<integer value=\"13\" />", sif);
        Assert.Throws<InvalidOperationException>(() => comp.ToSvg());
    }

    /// <summary>What focus refuses, each saying what to do instead.</summary>
    [Fact]
    public void TestFocusRefusesWhatItCannotDo()
    {
        Assert.Contains("'d', which no layer or group here has as its desc. The descs here are: 'a', 'b', 'c1'",
            Assert.Throws<ArgumentException>(() => Scene().Comp.Focus("d", Opts(("at", 1d)))).Message);
        Assert.Contains("starts before the one at 1 s comes to rest at 1.4 s",
            Assert.Throws<ArgumentException>(() => Scene().Comp.Focus(Steps((1, "a"), (1.2, "b")))).Message);
        var (comp, _) = Scene();
        comp.Focus("a", Opts(("at", 1d)));
        Assert.Contains("every step in one call", Assert.Throws<InvalidOperationException>(() => comp.Focus("b", Opts(("at", 3d)))).Message);

        var bare = new MotionToolkit().Composition(Opts(("width", 640d), ("height", 360d), ("duration", 3d)));
        bare.Circle(Opts(("origin", new[] { 100d, 100d }), ("radius", 20d), ("color", "#2040c0"), ("desc", "a")));
        bare.Circle(Opts(("origin", new[] { 300d, 100d }), ("radius", 20d), ("color", "#2040c0"), ("desc", "b")));
        Assert.Contains("give ground", Assert.Throws<ArgumentException>(() => bare.Focus("a", Opts(("at", 1d)))).Message);
        Assert.Empty(bare.Focus("a", Opts(("at", 1d), ("ground", "#ffffff"))).Problems);
    }
    #endregion
}
