namespace Polson.Tests.Animation;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Polson.Animation;
using Xunit;

/// <summary>
/// <c>Motion.match</c>: layouts of named elements made into keyed moves. An element in two layouts glides between them; one
/// in only one arrives or leaves; the stagger follows each layout's order; and states too close together are refused.
/// </summary>
public class MotionMatchTests : TestsRuntime
{
    #region Methods
    /// <summary>
    /// A word's three cards in a row, then a tree with the word above them: each card glides to its place, the new one fades
    /// in where it lands, and a card in both layouts is held at rest on either side of its move.
    /// </summary>
    [Fact]
    public void TestACardInTwoLayoutsGlidesAndANewOneFadesIn()
    {
        var m = new MotionToolkit().Match(new object[]
        {
            new Hashtable { ["time"] = 1d, ["place"] = new Hashtable { ["un-"] = new object[] { 300d, 540d }, ["system"] = new object[] { 960d, 540d } } },
            new Hashtable { ["time"] = 3d, ["place"] = new Hashtable
            {
                ["un-"] = new object[] { 400d, 760d },
                ["system"] = new Hashtable { ["x"] = 800d, ["y"] = 720d, ["width"] = 200d, ["height"] = 80d },   // a rectangle: its centre
                ["word"] = new Hashtable { ["x"] = 700d, ["y"] = 400d, ["scale"] = 1.5d },
            } },
        }, new Hashtable { ["duration"] = 1d });

        Assert.Equal(0d, Amount(m, "un-", 0.5), 6);                                  // not yet arrived
        Assert.Equal(1d, Amount(m, "un-", 2.5), 6);                                  // arrived, at rest
        Assert.Equal((300d, 540d), Point(m, "un-", "offset", 2.9));                  // held until the move starts
        Assert.Equal((400d, 760d), Point(m, "un-", "offset", 4.5));                  // and after it ends
        var halfway = Point(m, "un-", "offset", 3.5);
        Assert.InRange(halfway.X, 300.1, 399.9);
        Assert.Equal((900d, 760d), Point(m, "system", "offset", 4.5));
        Assert.Equal((700d, 400d), Point(m, "word", "offset", 2d));                  // where it will land, before it shows
        Assert.Equal(0d, Amount(m, "word", 3.99), 6);                                // arrives once the moves have ended
        Assert.Equal(1d, Amount(m, "word", 5.5), 6);
        Assert.Equal((1.5d, 1.5d), Point(m, "word", "scale", 5.5));
    }

    /// <summary>A card in the first layout and not the second leaves where it stood; the stagger starts each in its order.</summary>
    [Fact]
    public void TestALeavingCardFadesWhereItStoodAndTheStaggerFollowsOrder()
    {
        var m = new MotionToolkit().Match(new object[]
        {
            // Ordered, as a JS object literal arrives: a first, b second.
            new Hashtable { ["time"] = 0d, ["place"] = new Dictionary<string, object?>
                { ["a"] = new object[] { 0d, 0d }, ["b"] = new object[] { 100d, 0d }, ["c"] = new object[] { 200d, 0d } } },
            new Hashtable { ["time"] = 2d, ["place"] = new Dictionary<string, object?> { ["a"] = new object[] { 0d, 200d } } },
        }, new Hashtable { ["duration"] = 0.5d, ["stagger"] = 0.25d, ["enter"] = "cut" });

        Assert.Equal(1d, Amount(m, "b", 0.3), 6);                                    // a cut: shown at once, a stagger after a
        Assert.Equal(0d, Amount(m, "b", 0.2), 6);
        Assert.InRange(Amount(m, "b", 2.24), 0.01, 0.99);                            // the first to leave starts with the moves
        Assert.Equal(1d, Amount(m, "c", 2.24), 6);                                   // the second a stagger later
        Assert.InRange(Amount(m, "c", 2.5), 0.01, 0.99);
        Assert.Equal(0d, Amount(m, "b", 3d), 6);                                     // gone, from where it stood
        Assert.Equal((100d, 0d), Point(m, "b", "offset", 3d));
        Assert.Equal((0d, 0d), Point(m, "a", "offset", 2d));
        Assert.Equal((0d, 200d), Point(m, "a", "offset", 2.5d));
    }

    /// <summary>A state's own enter overrides the options': the first row cuts in, and what arrives later fades.</summary>
    [Fact]
    public void TestAStatesOwnEnterOverridesTheOptions()
    {
        var m = new MotionToolkit().Match(new object[]
        {
            new Hashtable { ["time"] = 0d, ["enter"] = "cut", ["place"] = new Dictionary<string, object?> { ["a"] = new object[] { 0d, 0d } } },
            new Hashtable { ["time"] = 1d, ["place"] = new Dictionary<string, object?> { ["a"] = new object[] { 0d, 0d }, ["b"] = new object[] { 9d, 0d } } },
        }, new Hashtable { ["duration"] = 0.5d });

        Assert.Equal(1d, Amount(m, "a", 0.01), 6);
        Assert.InRange(Amount(m, "b", 1.75), 0.01, 0.99);                            // after a's (still) move, fading in
    }

    /// <summary>A state that starts before the moves into the last have ended would cross keys; it is refused, with when.</summary>
    [Fact]
    public void TestStatesTooCloseTogetherAreRefused()
    {
        var states = new object[]
        {
            new Hashtable { ["time"] = 0d, ["place"] = new Hashtable { ["a"] = new object[] { 0d, 0d } } },
            new Hashtable { ["time"] = 0.4d, ["place"] = new Hashtable { ["a"] = new object[] { 10d, 0d } } },
        };
        var refused = Assert.Throws<ArgumentException>(() => new MotionToolkit().Match(states, new Hashtable { ["duration"] = 0.6d }));
        Assert.Contains("have finished, at 0.6 s", refused.Message);
        Assert.Throws<ArgumentException>(() => new MotionToolkit().Match(states, new Hashtable { ["durration"] = 0.2d }));
    }

    /// <summary>
    /// <c>leave: 'first'</c>: what leaves is gone before anything moves, and what arrives comes after the moves, so no place
    /// holds two cards at once. Written from C# with anonymous objects, as a .NET caller would.
    /// </summary>
    [Fact]
    public void TestLeavingFirstClearsThePlaceBeforeTheMoves()
    {
        var m = new MotionToolkit().Match(new object[]
        {
            new { time = 0, enter = "cut", place = new { a = new[] { 0, 0 }, b = new[] { 100, 0 }, c = new[] { 200, 0 } } },
            new { time = 1, place = new { a = new[] { 0, 0 }, c = new[] { 100, 0 }, d = new[] { 200, 0 } } },
        }, new { duration = 0.5, leave = "first" });

        Assert.InRange(Amount(m, "b", 1.25), 0.01, 0.99);                            // b leaves first
        Assert.Equal((200d, 0d), Point(m, "c", "offset", 1.25));                     // while c waits
        Assert.Equal(0d, Amount(m, "b", 1.5), 6);
        Assert.InRange(Point(m, "c", "offset", 1.75).X, 100.1, 199.9);               // then c slides into b's place
        Assert.Equal(0d, Amount(m, "d", 1.99), 6);                                   // and d arrives after
        Assert.Equal(1d, Amount(m, "d", 2.5), 6);
    }

    /// <summary>
    /// <c>arc</c>: two cards trading places lift to the left of their travel, so one passes over and one under, a quarter of
    /// the distance each way at the middle of the move, and land where a glide would. The lift is keyed by time, so it
    /// peaks at the move's middle in time, not in distance: a clamped glide is not symmetric (37.5 of 100 at half time).
    /// </summary>
    [Fact]
    public void TestASwapArcsOnOppositeSides()
    {
        var states = new object[]
        {
            new { time = 0, enter = "cut", place = new { a = new[] { 0, 0 }, b = new[] { 100, 0 } } },
            new { time = 1, place = new { a = new[] { 100, 0 }, b = new[] { 0, 0 } } },
        };
        var arced = new MotionToolkit().Match(states, new { duration = 1, arc = true });
        var glided = new MotionToolkit().Match(states, new { duration = 1 });

        Assert.Equal(-25d, Point(arced, "a", "offset", 1.5).Y);                      // rightward: over, at the move's middle
        Assert.Equal(25d, Point(arced, "b", "offset", 1.5).Y);                       // leftward: under
        Assert.Equal(Point(glided, "a", "offset", 1.5).X, Point(arced, "a", "offset", 1.5).X);   // the lift is across the travel only

        // Where they cross, the glide alone puts them on one spot; the arc keeps them apart by the two lifts.
        var crossing = 1 + Array.Find([.. Enumerable.Range(1, 99)], i => Point(glided, "a", "offset", 1 + i / 100d).X >= Point(glided, "b", "offset", 1 + i / 100d).X) / 100d;
        Assert.Equal(0d, Point(glided, "a", "offset", crossing).Y - Point(glided, "b", "offset", crossing).Y);
        Assert.True(Point(arced, "b", "offset", crossing).Y - Point(arced, "a", "offset", crossing).Y > 40);
        Assert.Equal((100d, 0d), Point(arced, "a", "offset", 2.5));
        Assert.Equal((0d, 0d), Point(arced, "a", "offset", 0.5));
        Assert.IsType<MotionAdd>(Node(arced, "a", "offset"));                        // a glide plus a keyed lift, for .sif
        Assert.IsType<MotionAnimated>(Node(glided, "a", "offset"));                  // and nothing added without one
    }

    /// <summary>An arced card still exports: its offset is Synfig's <c>add</c> of the glide and the lift.</summary>
    [Fact]
    public void TestAnArcedMoveExportsToSynfig()
    {
        var motion = new MotionToolkit();
        var m = motion.Match(new object[]
        {
            new { time = 0, enter = "cut", place = new { a = new[] { 100, 100 } } },
            new { time = 1, place = new { a = new[] { 300, 100 } } },
        }, new { arc = true });
        var comp = motion.Composition(new { width = 400, height = 200, fps = 24, duration = 2 });
        var card = comp.Group(new { origin = new[] { 0, 0 }, offset = Node(m, "a", "offset"), amount = Node(m, "a", "amount") });
        card.Rectangle(new { point1 = new[] { -20, -20 }, point2 = new[] { 20, 20 }, color = "#000000" });

        var sif = comp.ToSif();
        Assert.Contains("<add type=\"vector\"", sif);
        Assert.NotNull(comp.Render(1.3));
    }

    /// <summary><c>leaveTo</c>: a departure glides to where it is sent as it fades, instead of fading where it stood.</summary>
    [Fact]
    public void TestALeaverGoesWhereItIsSent()
    {
        var m = new MotionToolkit().Match(new object[]
        {
            new { time = 0, enter = "cut", place = new { a = new[] { 0, 0 }, b = new[] { 100, 0 } } },
            new { time = 1, place = new { a = new[] { 0, 0 } }, leaveTo = new { b = new[] { 400, 0 } } },
        }, new { duration = 1 });

        Assert.InRange(Point(m, "b", "offset", 1.5).X, 100.1, 399.9);
        Assert.InRange(Amount(m, "b", 1.5), 0.01, 0.99);
        Assert.Equal((400d, 0d), Point(m, "b", "offset", 2.5));
        Assert.Equal(0d, Amount(m, "b", 2.5), 6);
    }

    /// <summary>What cannot be meant is refused: a leaveTo for a card that stays, an arc past the move's length, a leave that is neither.</summary>
    [Fact]
    public void TestTheNewOptionsRefuseWhatCannotBeMeant()
    {
        var staying = new object[]
        {
            new { time = 0, place = new { a = new[] { 0, 0 } } },
            new { time = 1, place = new { a = new[] { 10, 0 } }, leaveTo = new { a = new[] { 400, 0 } } },
        };
        Assert.Contains("is in its place", Assert.Throws<ArgumentException>(() => new MotionToolkit().Match(staying)).Message);
        var one = new object[] { new { time = 0, place = new { a = new[] { 0, 0 } } } };
        Assert.Contains("0 to 1", Assert.Throws<ArgumentException>(() => new MotionToolkit().Match(one, new { arc = 2 })).Message);
        Assert.Contains("'with' or 'first'", Assert.Throws<ArgumentException>(() => new MotionToolkit().Match(one, new { leave = "last" })).Message);
    }
    #endregion

    #region Private methods
    private static MotionNode Node(Dictionary<string, object> m, string name, string part) =>
        (MotionNode)((Dictionary<string, object>)m[name])[part];

    private static (double X, double Y) Point(Dictionary<string, object> m, string name, string part, double t) =>
        Node(m, name, part).At(t) is Dictionary<string, object?> p ? (Math.Round((double)p["x"]!, 6), Math.Round((double)p["y"]!, 6)) : default;

    private static double Amount(Dictionary<string, object> m, string name, double t) => (double)Node(m, name, "amount").At(t);
    #endregion
}
