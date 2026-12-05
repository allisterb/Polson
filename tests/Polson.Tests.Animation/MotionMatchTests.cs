namespace Polson.Tests.Animation;

using System;
using System.Collections;
using System.Collections.Generic;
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
    #endregion

    #region Private methods
    private static MotionNode Node(Dictionary<string, object> m, string name, string part) =>
        (MotionNode)((Dictionary<string, object>)m[name])[part];

    private static (double X, double Y) Point(Dictionary<string, object> m, string name, string part, double t) =>
        Node(m, name, part).At(t) is Dictionary<string, object?> p ? (Math.Round((double)p["x"]!, 6), Math.Round((double)p["y"]!, 6)) : default;

    private static double Amount(Dictionary<string, object> m, string name, double t) => (double)Node(m, name, "amount").At(t);
    #endregion
}
