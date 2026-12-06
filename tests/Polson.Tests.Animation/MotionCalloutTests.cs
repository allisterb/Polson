namespace Polson.Tests.Animation;

using System;
using System.Collections.Generic;
using System.Linq;

using Polson.Animation;
using SkiaSharp;
using Xunit;

using static MotionCompositionTests;

/// <summary>
/// <c>comp.callout</c>: a label placed clear of the drawing and inside title-safe, an arrow that writes on from it to the
/// target and then takes its head, and the problems it still has measured against the scene as it is when asked.
/// </summary>
public class MotionCalloutTests : TestsRuntime
{
    #region Methods
    /// <summary>Two overlapping circles, as a Venn diagram draws them, on a 1280 × 720 frame.</summary>
    private static MotionComposition Venn(double duration = 4)
    {
        var comp = new MotionToolkit().Composition(Opts(("width", 1280d), ("height", 720d), ("fps", 24d), ("duration", duration)));
        comp.Fill(Opts(("color", "#ffffff")));
        comp.Circle(Opts(("origin", new[] { 540d, 380d }), ("radius", 170d), ("color", "#e6394655"), ("desc", "set A")));
        comp.Circle(Opts(("origin", new[] { 740d, 380d }), ("radius", 170d), ("color", "#457b9d55"), ("desc", "set B")));
        return comp;
    }

    /// <summary>Whether the arrow's near-black ink is drawn within <paramref name="r"/> pixels of a point.</summary>
    private static bool Inked(MotionComposition comp, double t, double[] p, int r = 3)
    {
        var bitmap = comp.Render(t).SkBitmap;
        for (var dx = -r; dx <= r; dx++)
            for (var dy = -r; dy <= r; dy++)
            {
                var (x, y) = ((int)Math.Round(p[0]) + dx, (int)Math.Round(p[1]) + dy);
                if (x < 0 || y < 0 || x >= bitmap.Width || y >= bitmap.Height) continue;
                var c = bitmap.GetPixel(x, y);
                if (c.Red < 90 && c.Green < 90 && c.Blue < 90) return true;
            }
        return false;
    }

    private static SKRect Rect(Dictionary<string, object?> b) =>
        SKRect.Create((float)(double)b["x"]!, (float)(double)b["y"]!, (float)(double)b["width"]!, (float)(double)b["height"]!);

    /// <summary>
    /// A label for the middle of a Venn diagram goes where it covers neither circle and stays in title-safe, the arrow stops
    /// short of the point it names, and nothing is left to report.
    /// </summary>
    [Fact]
    public void TestALabelIsPlacedClearOfTheDrawingAndInsideTitleSafe()
    {
        var comp = Venn();
        var c = comp.Callout(Opts(("target", new[] { 640d, 380d }), ("text", "A ∩ B"), ("family", "Arial")));

        var box = Rect(c.Box);
        Assert.False(box.IntersectsWith(SKRect.Create(370, 210, 540, 340)), $"the label at {box} covers the circles");
        Assert.True(SKRect.Create(64, 36, 1152, 648).Contains(box), $"the label at {box} is outside title-safe");
        Assert.Empty(c.Problems);
        Assert.NotEqual("given", c.Side);

        var gap = Math.Sqrt(Math.Pow(c.Tip[0] - 640, 2) + Math.Pow(c.Tip[1] - 380, 2));
        Assert.InRange(gap, 10, 16);                                    // the default gap, 0.35 of a 36 px label
        Assert.Contains(comp.Texts().Cast<Dictionary<string, object?>>(), t => (string)t["text"]! == "A ∩ B");
    }

    /// <summary>
    /// The label comes first, then the arrow writes on from it and takes its head on arrival; with lead 'arrow', the arrow
    /// first and the label after.
    /// </summary>
    [Fact]
    public void TestTheArrowWritesOnAfterTheLabelAndTakesItsHeadOnArrival()
    {
        var comp = Venn();
        var c = comp.Callout(Opts(("target", new[] { 640d, 380d }), ("text", "A ∩ B"), ("family", "Arial"), ("start", 1d), ("draw", 1d)));
        Assert.Equal(2.39, c.Shown, 6);                                 // start + 0.24 + draw + the head's 0.15

        Assert.False(Inked(comp, 1.1, c.Tail));                         // only the label so far
        Assert.True(Inked(comp, 1.6, c.Tail));                          // the shaft has left the label
        Assert.False(Inked(comp, 1.6, c.Tip));                          // and not reached the target
        Assert.True(Inked(comp, 2.5, c.Tip));

        var late = Venn();
        var a = late.Callout(Opts(("target", new[] { 640d, 380d }), ("text", "A ∩ B"), ("family", "Arial"), ("lead", "arrow"), ("draw", 1d)));
        Assert.True(Inked(late, 1.05, a.Tip));                          // the arrow has arrived
        var shown = late.Texts().Cast<Dictionary<string, object?>>().Single(t => (string)t["text"]! == "A ∩ B");
        Assert.InRange((double)shown["from"]!, 1.15, 1.25);             // and the label follows it, after the head
        Assert.Equal(1.45, a.Shown, 6);                                 // draw + head + the label's 0.3 fade
    }

    /// <summary>
    /// A label put on the drawing by hand, and off title-safe, is drawn where it was put and says so; the problems are
    /// measured when asked, so a text added afterwards across the arrow's path is reported too.
    /// </summary>
    [Fact]
    public void TestProblemsNameWhatTheLabelCoversAndWhatTheArrowCrosses()
    {
        var comp = Venn();
        var c = comp.Callout(Opts(("target", new[] { 640d, 380d }), ("text", "only in A"), ("family", "Arial"), ("at", new[] { 120d, 380d }), ("bend", 0d), ("rough", 0d)));
        Assert.Equal("given", c.Side);
        Assert.Equal(["title-safe"], c.Problems.Select(p => p.Contains("title-safe") ? "title-safe" : p));

        var over = comp.Callout(Opts(("target", new[] { 640d, 380d }), ("text", "here"), ("family", "Arial"), ("at", new[] { 520d, 300d }), ("desc", "over")));
        Assert.Contains(over.Problems, p => p.Contains("covers 'set A'"));
        Assert.DoesNotContain(over.Problems, p => p.Contains("title-safe"));

        Assert.DoesNotContain(c.Problems, p => p.Contains("crosses"));
        comp.Text(Opts(("text", "X"), ("family", "Arial"), ("size", 40d), ("origin", new[] { 330d, 380d })));
        Assert.Contains(c.Problems, p => p.Contains("crosses the text 'X'"));
    }

    /// <summary>A target named by desc is pointed at on its rim; a side can be asked for; the same words draw the same way.</summary>
    [Fact]
    public void TestATargetByNameIsPointedAtOnItsRimAndTheDrawingRepeats()
    {
        var comp = Venn();
        var c = comp.Callout(Opts(("target", "set B"), ("text", "set B"), ("family", "Arial"), ("side", "right")));
        Assert.Equal("right", c.Side);
        Assert.Equal(910 + 12.6, c.Tip[0], 1);                         // the circle's rim and the gap, straight across
        Assert.Equal(380, c.Tip[1], 1);
        Assert.Empty(c.Problems);

        var again = Venn().Callout(Opts(("target", "set B"), ("text", "set B"), ("family", "Arial"), ("side", "right")));
        Assert.Equal(c.Tail, again.Tail);
        Assert.Equal(c.Tip, again.Tip);
    }

    /// <summary>The leader checks a callout's problems carry, by the words each one's sentence is known by.</summary>
    private static string[] Leader(MotionCallout c) =>
        [.. c.Problems.Select(p => p.Contains("of the frame's shorter side long") ? "long" : p.Contains("is painted over") ? "painted" : null).OfType<string>()];

    /// <summary>The Venn diagram with a key box in its upper right: the clean scene the leader faults are planted in.</summary>
    private static MotionComposition Keyed()
    {
        var comp = Venn();
        comp.Rectangle(Opts(("point1", new[] { 1060d, 140d }), ("point2", new[] { 1200d, 350d }), ("color", "#2a9d8f"), ("desc", "key")));
        return comp;
    }

    /// <summary>
    /// The two leader checks, each proved the way Visualize proves its look checks: the clean scene's callouts say neither,
    /// even an arrow that runs through the circle it points into, and each planted fault says its own.
    /// </summary>
    [Fact]
    public void TestEachLeaderCheckSaysItsPlantedFaultAndNotTheCleanScene()
    {
        var clean = Keyed();
        MotionCallout[] good =
        [
            clean.Callout(Opts(("target", new[] { 640d, 380d }), ("text", "A ∩ B"), ("family", "Arial"))),
            clean.Callout(Opts(("target", "set A"), ("text", "set A"), ("family", "Arial"))),
            clean.Callout(Opts(("target", "set B"), ("text", "set B"), ("family", "Arial"))),
            clean.Callout(Opts(("target", "key"), ("text", "key"), ("family", "Arial"))),
            // Into A, from outside it: the circle under the target is what the arrow names, so is not counted.
            clean.Callout(Opts(("target", new[] { 600d, 380d }), ("text", "only in A"), ("family", "Arial"), ("at", new[] { 200d, 380d }), ("bend", 0d), ("rough", 0d))),
        ];
        foreach (var c in good) Assert.Empty(Leader(c));

        (string Plant, Func<MotionComposition, MotionCallout> Make, string Says)[] plants =
        [
            ("a corner-to-corner leader", comp => comp.Callout(Opts(("target", new[] { 1150d, 600d }), ("text", "far"), ("family", "Arial"), ("at", new[] { 140d, 90d }))), "long"),
            ("a leader down through the key to a point below it", comp => comp.Callout(Opts(("target", new[] { 1130d, 380d }), ("text", "below"), ("family", "Arial"),
                ("at", new[] { 1130d, 90d }), ("bend", 0d), ("rough", 0d))), "painted"),
        ];
        foreach (var (plant, make, says) in plants)
            Assert.True(Leader(make(Keyed())).Contains(says), $"{plant} does not say it is {says}.");

        // The sentence names the part and how far, in the frame's terms.
        var over = Keyed().Callout(Opts(("target", new[] { 1130d, 380d }), ("text", "below"), ("family", "Arial"), ("at", new[] { 1130d, 90d }), ("bend", 0d), ("rough", 0d)));
        Assert.Contains(over.Problems, p => p.Contains("painted over 'key' for 29% of the frame's shorter side"));
    }

    /// <summary>A shape the arrow crosses briefly, as an arrow passes over a line, is not painted over: it is the length that counts.</summary>
    [Fact]
    public void TestAnArrowCrossingAThinLineIsNotPaintedOverIt()
    {
        var comp = Venn();
        comp.Rectangle(Opts(("point1", new[] { 1000d, 100d }), ("point2", new[] { 1006d, 620d }), ("color", "#000000"), ("desc", "rule")));
        var c = comp.Callout(Opts(("target", new[] { 1150d, 380d }), ("text", "past it"), ("family", "Arial"), ("at", new[] { 820d, 160d }), ("bend", 0d), ("rough", 0d)));
        Assert.Empty(Leader(c));
    }

    [Fact]
    public void TestACalloutExportsAndRefusesWhatItCannotDo()
    {
        var comp = Venn();
        comp.Callout(Opts(("target", new[] { 640d, 380d }), ("text", "A ∩ B"), ("family", "Arial"), ("end", 3d)));
        Assert.Contains("type=\"advanced_outline\"", comp.ToSif());     // a trimmed outline is Synfig's advanced one
        Assert.Contains("dasharray", comp.ToSvg());

        var p = new[] { 640d, 380d };
        Assert.Throws<ArgumentException>(() => comp.Callout(Opts(("target", p), ("text", "a"), ("family", "Arial"), ("end", 0.5d))));
        Assert.Throws<ArgumentException>(() => comp.Callout(Opts(("target", p), ("text", "a"), ("family", "Arial"), ("lead", "head"))));
        Assert.Throws<ArgumentException>(() => comp.Callout(Opts(("target", "set C"), ("text", "a"), ("family", "Arial"))));
        Assert.Throws<ArgumentException>(() => comp.Callout(Opts(("target", p), ("text", "a"), ("family", "Arial"), ("size", 10d))));
        Assert.Throws<ArgumentException>(() => comp.Callout(Opts(("target", p), ("text", "a"), ("family", "Arial"), ("side", "up"))));
        Assert.Throws<ArgumentException>(() => comp.Callout(Opts(("target", p), ("text", "a"), ("family", "Arial"), ("side", "left"), ("at", p))));
        Assert.Throws<ArgumentException>(() => comp.Callout(Opts(("target", p), ("text", "a"), ("family", "Arial"), ("colour", "#000"))));
    }
    #endregion
}
