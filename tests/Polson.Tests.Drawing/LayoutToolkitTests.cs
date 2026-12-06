namespace Polson.Tests.Drawing;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Polson.Drawing.Skia;
using Polson.MCPServer;
using Xunit;

/// <summary>
/// <c>Layout.*</c> rectangle arithmetic and <c>ctx.measureWrappedText(...)</c> — the primitive that
/// lets a script place a second block under a first one.
/// </summary>
/// <remarks>
/// The measurement tests matter more than the arithmetic ones. A layout whose measuring and drawing
/// disagree produces boxes that do not contain their contents, and the disagreement is invisible in
/// any single render — it shows up as collisions later, in the one composition nobody checked.
/// </remarks>
public class LayoutToolkitTests : TestsRuntime
{
    #region Methods
    private static object? Eval(string body)
    {
        var result = new JsDrawingEngine().Execute($$"""
            const c = createCanvas(400, 300);
            const ctx = c.getContext('2d');
            {{body}}
            """, 400, 300, null, "png", 100);

        Assert.True(result.Success, result.Error);
        return result.ReturnValue;
    }

    private static float Number(string body) =>
        Convert.ToSingle(Eval(body), CultureInfo.InvariantCulture);

    private static string Text(string body) => Eval(body)?.ToString() ?? string.Empty;
    #endregion

    #region Dividing
    /// <summary>
    /// Bands sum back to the container, gaps included.
    /// </summary>
    /// <remarks>
    /// Gaps have to come out of the total before dividing. Dividing first and inserting gaps
    /// afterwards overflows by exactly the gap total, which is the commonest way a hand-rolled grid
    /// walks off its page — and it only shows at the far edge, after everything else looks right.
    /// </remarks>
    [Fact]
    public void TestRowsSumBackToTheContainer()
    {
        var span = Number("""
            const r = Layout.rect(10, 20, 300, 240);
            const bands = Layout.rows(r, 4, 12);
            bands[bands.length - 1].y2 - bands[0].y;
            """);

        Assert.Equal(240f, span, 3);
    }

    /// <summary>Columns divide the other axis and leave the container's own edges alone.</summary>
    [Fact]
    public void TestColumnsSumBackToTheContainer()
    {
        Assert.Equal(300f, Number("""
            const bands = Layout.columns(Layout.rect(10, 20, 300, 240), 3, 15);
            bands[bands.length - 1].x2 - bands[0].x;
            """), 3);
    }

    /// <summary>Weighted divisions follow the ratios given, whatever they sum to.</summary>
    [Fact]
    public void TestWeightedRowsFollowTheirRatios()
    {
        // 70-20-10, Manual 09's big/medium/small law, over 300px with no gaps.
        Assert.Equal("210,60,30", Text("""
            const bands = Layout.rows(Layout.rect(0, 0, 100, 300), [70, 20, 10], 0);
            bands.map(b => Math.round(b.height)).join(',');
            """));
    }

    /// <summary>Weights need not be normalised — only their proportions matter.</summary>
    [Fact]
    public void TestWeightsNeedNotSumToAnythingParticular()
    {
        Assert.Equal("200,100", Text("""
            const bands = Layout.rows(Layout.rect(0, 0, 50, 300), [2, 1], 0);
            bands.map(b => Math.round(b.height)).join(',');
            """));
    }

    /// <summary>A grid is row-major, so cell (row, column) is at row * columns + column.</summary>
    [Fact]
    public void TestGridIsRowMajor()
    {
        // 3 columns x 2 rows over 300x200. Index 4 is row 1, column 1.
        Assert.Equal("100,100", Text("""
            const cells = Layout.grid(Layout.rect(0, 0, 300, 200), 3, 2, 0);
            Math.round(cells[4].x) + ',' + Math.round(cells[4].y);
            """));
    }

    /// <summary>Gaps wider than the container collapse the bands rather than inverting them.</summary>
    /// <remarks>
    /// A negative extent silently reverses every comparison downstream — <c>x2 &lt; x</c>, a
    /// containment test that always fails — so it must not be representable.
    /// </remarks>
    [Fact]
    public void TestImpossibleGapsCollapseRatherThanInvert()
    {
        Assert.Equal(0f, Number("""
            const bands = Layout.rows(Layout.rect(0, 0, 100, 50), 4, 400);
            Math.min.apply(null, bands.map(b => b.height));
            """), 3);
    }
    #endregion

    #region Padding and placement
    /// <summary>Inset takes CSS shorthand in the order a stylesheet uses.</summary>
    [Fact]
    public void TestInsetFollowsCssShorthandOrder()
    {
        // top 10, right 20, bottom 30, left 40 on a 200x100 box at the origin.
        Assert.Equal("40,10,140,60", Text("""
            const r = Layout.inset(Layout.rect(0, 0, 200, 100), 10, 20, 30, 40);
            [r.x, r.y, r.width, r.height].map(Math.round).join(',');
            """));
    }

    /// <summary>One value pads all four sides.</summary>
    [Fact]
    public void TestSingleValueInsetPadsEverySide()
    {
        Assert.Equal("12,12,176,76", Text("""
            const r = Layout.inset(Layout.rect(0, 0, 200, 100), 12);
            [r.x, r.y, r.width, r.height].map(Math.round).join(',');
            """));
    }

    /// <summary>Padding bigger than the box collapses it to zero, never past it.</summary>
    [Fact]
    public void TestOverlargeInsetCollapsesToZero()
    {
        Assert.Equal("0,0", Text("""
            const r = Layout.inset(Layout.rect(0, 0, 40, 40), 90);
            [r.width, r.height].join(',');
            """));
    }

    /// <summary>Outset is inset's inverse, so the two round-trip.</summary>
    [Fact]
    public void TestOutsetInvertsInset()
    {
        Assert.Equal("0,0,200,100", Text("""
            const r = Layout.outset(Layout.inset(Layout.rect(0, 0, 200, 100), 15), 15);
            [r.x, r.y, r.width, r.height].map(Math.round).join(',');
            """));
    }

    /// <summary>The nine anchors put a box where they say.</summary>
    [Fact]
    public void TestPlaceHonoursItsAnchor()
    {
        Assert.Equal("180,80", Text("""
            const r = Layout.place(Layout.rect(0, 0, 200, 100), 20, 20, 'bottomRight');
            [r.x, r.y].map(Math.round).join(',');
            """));
        Assert.Equal("90,40", Text("""
            const r = Layout.center(Layout.rect(0, 0, 200, 100), 20, 20);
            [r.x, r.y].map(Math.round).join(',');
            """));
    }

    /// <summary>Anchor spelling is forgiving about case and separators.</summary>
    [Fact]
    public void TestAnchorSpellingIsForgiving()
    {
        var canonical = Text("const r = Layout.place(Layout.rect(0,0,200,100), 20, 20, 'bottomRight'); r.x + ',' + r.y;");
        Assert.Equal(canonical, Text("const r = Layout.place(Layout.rect(0,0,200,100), 20, 20, 'bottom-right'); r.x + ',' + r.y;"));
        Assert.Equal(canonical, Text("const r = Layout.place(Layout.rect(0,0,200,100), 20, 20, 'BOTTOM RIGHT'); r.x + ',' + r.y;"));
    }

    /// <summary>Bounds wraps a set of placed rectangles.</summary>
    [Fact]
    public void TestBoundsWrapsEveryRectangle()
    {
        Assert.Equal("10,5,140,95", Text("""
            const b = Layout.bounds([
                Layout.rect(10, 20, 40, 40),
                Layout.rect(120, 5, 30, 30),
                Layout.rect(50, 60, 20, 40)
            ]);
            [b.x, b.y, b.width, b.height].map(Math.round).join(',');
            """));
    }

    /// <summary>An empty set returns a zero rectangle rather than throwing.</summary>
    [Fact]
    public void TestEmptyBoundsIsZeroNotAnError()
    {
        Assert.Equal("0,0,0,0", Text("""
            const b = Layout.bounds([]);
            [b.x, b.y, b.width, b.height].join(',');
            """));
    }

    /// <summary>
    /// Layout accepts any object shaped like a rectangle, whoever produced it.
    /// </summary>
    /// <remarks>
    /// The toolkit is structural on purpose: this is what lets it compose with <c>getBBox()</c>,
    /// <c>subdivideProportions</c> and <c>measureWrappedText</c> without any of them knowing about
    /// each other.
    /// </remarks>
    [Fact]
    public void TestAnyRectangleShapedObjectIsAccepted()
    {
        Assert.Equal("20,20,60,60", Text("""
            const literal = { x: 10, y: 10, width: 80, height: 80 };
            const r = Layout.inset(literal, 10);
            [r.x, r.y, r.width, r.height].map(Math.round).join(',');
            """));
    }
    #endregion

    #region Measuring before placing
    /// <summary>
    /// A measured block reports the same size the drawn block occupies.
    /// </summary>
    /// <remarks>
    /// The property the whole stage rests on. Measuring and drawing share one wrapping and one
    /// measurement path, so this cannot drift — which is exactly what a width-estimating layout
    /// engine cannot promise.
    /// </remarks>
    [Fact]
    public void TestAMeasuredBlockMatchesTheDrawnBlock()
    {
        Assert.Equal("same", Text("""
            ctx.font = '400 15px sans-serif';
            const body = 'Every block reports the box it will occupy, so the next one knows where to begin.';
            const measured = ctx.measureWrappedText(body, 220, 22);
            const drawn = ctx.fillWrappedText(body, 10, 10, 220, 22);
            (measured.height === drawn.height && measured.width === drawn.width &&
             measured.lineCount === drawn.lineCount) ? 'same' : 'drifted';
            """));
    }

    /// <summary>Height is the line count times the line height, so stacking is exact.</summary>
    [Fact]
    public void TestBlockHeightIsLineCountTimesLineHeight()
    {
        Assert.Equal("exact", Text("""
            ctx.font = '400 15px sans-serif';
            const m = ctx.measureWrappedText('one two three four five six seven eight nine ten', 120, 20);
            (m.lineCount > 1 && m.height === m.lineCount * m.lineHeight) ? 'exact' : 'off';
            """));
    }

    /// <summary>A measurement is unanchored — only its size is meaningful.</summary>
    [Fact]
    public void TestAMeasurementIsNotPositioned()
    {
        Assert.Equal("0,0,false", Text("""
            ctx.font = '400 15px sans-serif';
            const m = ctx.measureWrappedText('some words to wrap here', 100);
            [m.x, m.y, m.positioned].join(',');
            """));
    }

    /// <summary>A drawn block is anchored, and reports where the ink actually landed.</summary>
    [Fact]
    public void TestADrawnBlockIsPositionedWhereTheInkLanded()
    {
        // textBaseline 'top' is the case where the reported box starts at the y that was passed.
        Assert.Equal("40,60,true", Text("""
            ctx.font = '400 15px sans-serif';
            ctx.textBaseline = 'top';
            const b = ctx.fillWrappedText('some words to wrap here', 40, 60, 100);
            [Math.round(b.x), Math.round(b.y), b.positioned].join(',');
            """));
    }

    /// <summary>Under a centred alignment the box moves left, because the ink did.</summary>
    [Fact]
    public void TestACentredBlockReportsItsLeftEdge()
    {
        Assert.Equal("shifted left", Text("""
            ctx.font = '400 15px sans-serif';
            ctx.textBaseline = 'top';
            ctx.textAlign = 'center';
            const b = ctx.fillWrappedText('some words to wrap here', 200, 10, 140);
            (Math.abs(b.cx - 200) < 1.5) ? 'shifted left' : 'anchor ignored';
            """));
    }

    /// <summary>Tracking widens a measured block, because it widens the drawn one.</summary>
    [Fact]
    public void TestTrackingIsReflectedInTheMeasurement()
    {
        Assert.Equal("wider", Text("""
            ctx.font = '400 15px sans-serif';
            const plain = ctx.measureWrappedText('spacing changes the wrap', 300).width;
            ctx.letterSpacing = '4px';
            const tracked = ctx.measureWrappedText('spacing changes the wrap', 300).width;
            tracked > plain ? 'wider' : 'ignored';
            """));
    }

    /// <summary>Empty text is a zero-height block, not a failure.</summary>
    [Fact]
    public void TestEmptyTextMeasuresAsZeroHeight()
    {
        Assert.Equal("0,0", Text("""
            const m = ctx.measureWrappedText('', 200);
            [m.height, m.lineCount].join(',');
            """));
    }

    /// <summary>
    /// Measure, stack, draw — the whole point of the stage, end to end.
    /// </summary>
    /// <remarks>
    /// Asserts the thing an agent actually needs: that the second block begins below the first and
    /// they do not overlap, at a height nobody had to guess.
    /// </remarks>
    [Fact]
    public void TestMeasureStackDrawDoesNotOverlap()
    {
        Assert.Equal("clear", Text("""
            ctx.textBaseline = 'top';
            const panel = Layout.inset(Layout.rect(0, 0, 400, 300), 20);

            ctx.font = '700 22px sans-serif';
            const head = ctx.measureWrappedText('A heading that is long enough to wrap', panel.width);
            ctx.font = '400 14px sans-serif';
            const body = ctx.measureWrappedText('Body copy that also wraps across several lines of the panel.', panel.width, 20);

            const boxes = Layout.stack(panel, [head.height, body.height], 14);

            ctx.font = '700 22px sans-serif';
            const drawnHead = ctx.fillWrappedText('A heading that is long enough to wrap', boxes[0].x, boxes[0].y, boxes[0].width);
            ctx.font = '400 14px sans-serif';
            const drawnBody = ctx.fillWrappedText('Body copy that also wraps across several lines of the panel.', boxes[1].x, boxes[1].y, boxes[1].width, 20);

            (drawnBody.y >= drawnHead.y2) ? 'clear' : 'overlap';
            """));
    }

    /// <summary>Stack reports overflow by position rather than clipping it away.</summary>
    [Fact]
    public void TestStackLetsOverflowBeVisible()
    {
        Assert.Equal("overflowing", Text("""
            const panel = Layout.rect(0, 0, 200, 100);
            const boxes = Layout.stack(panel, [60, 60, 60], 10);
            (boxes[boxes.length - 1].y2 > panel.y2) ? 'overflowing' : 'silently fitted';
            """));
    }
    #endregion

    #region Trees
    /// <summary>
    /// A word's morphemes as a tree: each parent centred over its children, siblings apart by the gap, levels apart by
    /// the level gap, the whole centred in its rectangle, and every link from a parent's foot to a child's head.
    /// </summary>
    [Fact]
    public void TestATreeCentresEachParentOverItsChildren()
    {
        Assert.Equal("centred 30 100 elbow true 660 1:4", Text("""
            const t = Layout.tree(Layout.rect(0, 0, 1000, 400),
                { name: 'unsystematic', children: ['un-', { name: 'systematic', children: ['system', '-atic'] }] },
                { size: [200, 60], gap: 30, levelGap: 40 });
            const n = t.nodes;
            const mid = b => b.x + b.width / 2;
            const centred = Math.abs(mid(n['unsystematic']) - (mid(n['un-']) + mid(n['systematic'])) / 2) < 0.01
                && Math.abs(mid(n['systematic']) - (mid(n['system']) + mid(n['-atic'])) / 2) < 0.01;
            const e = t.edges.find(e => e.to === '-atic');
            `${centred ? 'centred' : 'off'} ${n['-atic'].x - n['system'].x2} ${n['system'].y - n['systematic'].y}`
                + ` elbow ${e.y1 === n['systematic'].y2 && e.y2 === n['-atic'].y && e.elbow.length === 4} ${t.bounds.width}`
                + ` ${t.fits ? 1 : 0}:${t.edges.length}`;
            """));
    }

    /// <summary>Sideways, a wide node, and a tree too big for its rectangle: placed anyway, and said not to fit.</summary>
    [Fact]
    public void TestATreeRunsSidewaysAndSaysWhenItDoesNotFit()
    {
        Assert.Equal("right true false", Text("""
            const t = Layout.tree(Layout.rect(0, 0, 300, 100), { name: 'A', size: [80, 30], children: ['B', 'C', 'D'] },
                { direction: 'right', size: [60, 40] });
            const n = t.nodes;
            `${n['B'].x > n['A'].x2 ? 'right' : 'wrong'} ${n['B'].x === n['C'].x && n['C'].y > n['B'].y2} ${t.fits}`;
            """));
    }

    /// <summary>Names key the result, so a repeated one is refused rather than one node silently overwriting another.</summary>
    [Fact]
    public void TestATreeRefusesARepeatedName()
    {
        var result = new JsDrawingEngine().Execute("Layout.tree(Layout.rect(0, 0, 100, 100), { name: 'a', children: ['b', 'b'] });",
            100, 100, null, "png", 100);
        Assert.False(result.Success);
        Assert.Contains("'b' is used twice", result.Error);
    }
    #endregion

    #region Routes
    /// <summary>Two boxes level with each other join with one straight line, facing side to facing side.</summary>
    [Fact]
    public void TestLevelBoxesJoinStraight()
    {
        var route = new LayoutToolkit().Route(new { x = 0, y = 100, width = 100, height = 60 }, new { x = 300, y = 100, width = 100, height = 60 });

        Assert.Equal([(100f, 130f), (300f, 130f)], Points(route));
        Assert.Equal(("right", "left", true), ((string)route["fromSide"], (string)route["toSide"], (bool)route["clear"]));
        Assert.Equal(200f, (float)route["length"]);
        Assert.Equal("M 100 130 L 300 130", route["path"]);
    }

    /// <summary>Boxes out of line join with a two-bend route that turns halfway, its corners rounded in the path.</summary>
    [Fact]
    public void TestBoxesOutOfLineJoinWithTwoBends()
    {
        var route = new LayoutToolkit().Route(new { x = 0, y = 0, width = 100, height = 60 }, new { x = 300, y = 200, width = 100, height = 60 });

        Assert.Equal([(100f, 30f), (200f, 30f), (200f, 230f), (300f, 230f)], Points(route));
        Assert.Contains(" Q 200 30 ", (string)route["path"]);
        Assert.Equal([200f, 130f], (float[])route["midpoint"]);
    }

    /// <summary>
    /// A box in the way is gone round, clear of it by the padding, and the same boxes give the same route; the ends' own
    /// boxes passed among the obstacles, as a tree's nodes would be, are not in their own way.
    /// </summary>
    [Fact]
    public void TestABoxInTheWayIsGoneRound()
    {
        var (from, to) = (new { x = 0, y = 100, width = 60, height = 60 }, new { x = 400, y = 100, width = 60, height = 60 });
        var wall = new { x = 180, y = 60, width = 100, height = 140 };
        var options = new { obstacles = new object[] { from, wall, to } };
        var route = new LayoutToolkit().Route(from, to, options);

        Assert.True((bool)route["clear"]);
        var points = Points(route);
        Assert.True(points.Count > 2);
        Assert.False(Crosses(points, 180 - 12, 60 - 12, 100 + 24, 140 + 24));
        Assert.Equal(points, Points(new LayoutToolkit().Route(from, to, options)));
    }

    /// <summary>A box walled in on every side gets the plain route back, marked not clear, rather than a silent collision.</summary>
    [Fact]
    public void TestAnEnclosedBoxSaysItCouldNotBeReached()
    {
        var ring = new object[]
        {
            new { x = 260, y = 60, width = 200, height = 20 }, new { x = 260, y = 240, width = 200, height = 20 },
            new { x = 260, y = 60, width = 20, height = 200 }, new { x = 440, y = 60, width = 20, height = 200 },
        };
        var route = new LayoutToolkit().Route(new { x = 0, y = 130, width = 60, height = 60 }, new { x = 330, y = 130, width = 60, height = 60 },
            new { obstacles = ring, padding = 4 });

        Assert.False((bool)route["clear"]);
        Assert.NotEmpty(Points(route));
    }

    /// <summary>From a script, a tree's nodes go in as the obstacles as they are, and what cannot be meant is refused.</summary>
    [Fact]
    public void TestARouteRoundATreeFromAScript()
    {
        Assert.Equal("true left", Text("""
            const t = Layout.tree(Layout.rect(0, 0, 400, 300), { name: 'root', children: ['a', 'b', 'c'] }, { size: [80, 40] });
            const r = Layout.route(t.nodes['a'], [395, 20], { obstacles: t.nodes, toSide: 'left' });
            `${r.clear} ${r.toSide}`;
            """));
        var bad = new JsDrawingEngine().Execute("Layout.route([0, 0], [10, 10], { sides: 'left' });", 100, 100, null, "png", 90);
        Assert.Contains("has no option 'sides'", bad.Error);
    }

    private static List<(float X, float Y)> Points(Dictionary<string, object> route) =>
        [.. ((object[])route["points"]).Cast<float[]>().Select(p => (p[0], p[1]))];

    /// <summary>Whether any leg of the route passes through the rectangle's interior, sampled every pixel.</summary>
    private static bool Crosses(List<(float X, float Y)> points, float x, float y, float w, float h)
    {
        for (var i = 0; i + 1 < points.Count; i++)
        {
            var (a, b) = (points[i], points[i + 1]);
            var steps = (int)Math.Ceiling(Math.Max(Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y)));
            for (var s = 0; s <= steps; s++)
            {
                var (px, py) = (a.X + (b.X - a.X) * s / Math.Max(1, steps), a.Y + (b.Y - a.Y) * s / Math.Max(1, steps));
                if (px > x + 0.01 && px < x + w - 0.01 && py > y + 0.01 && py < y + h - 0.01) return true;
            }
        }
        return false;
    }
    #endregion
}
