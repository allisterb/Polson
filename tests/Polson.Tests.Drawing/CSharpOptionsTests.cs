namespace Polson.Tests.Drawing;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Dynamic;
using System.Linq;
using Polson.Drawing.Skia;
using Xunit;

/// <summary>
/// A C# caller's options object. Toolkit options are typed <c>object</c> because a script passes an object literal, and
/// until 2026-12-06 only a dictionary was read as one: <c>new { horizonY = 100 }</c> from C# was not an error, it was
/// no options at all. These hold an anonymous object to the path the same literal takes from a script.
/// </summary>
public class CSharpOptionsTests : TestsRuntime
{
    #region Conversion Tests
    [Fact]
    public void TestAnAnonymousObjectReadsAsTheLiteralItStandsFor()
    {
        var dict = JsInterop.AsDict(new { Width = 3, ratio = 0.5f, name = "a", on = true, at = new[] { 1, 2 }, stroke = new { Color = "#000" } });

        Assert.NotNull(dict);
        Assert.Equal(["at", "name", "on", "ratio", "stroke", "width"], dict!.Keys.Cast<string>().Order());
        Assert.Equal(3d, dict["width"]);
        Assert.Equal(0.5d, dict["ratio"]);
        Assert.Equal(new object[] { 1d, 2d }, dict["at"]);
        Assert.Equal("#000", ((IDictionary<string, object?>)Assert.IsType<ExpandoObject>(dict["stroke"]))["color"]);
    }

    [Fact]
    public void TestOtherValuesAreNotTakenForOptions()
    {
        Assert.Null(JsInterop.AsDict(new ConstructiveDrawingToolkit.Point2D(1, 2)));
        Assert.Null(JsInterop.AsDict("width"));
        Assert.Same("width", JsInterop.FromClr("width"));
    }
    #endregion

    #region Toolkit Tests
    [Fact]
    public void TestAnAnonymousObjectIsHonouredByAToolkit()
    {
        var toolkit = new ConstructiveDrawingToolkit();

        var camel = toolkit.CreatePerspectiveGrid(new { horizonY = 100, focalLength = 500 });
        var pascal = toolkit.CreatePerspectiveGrid(new { HorizonY = 100, FocalLength = 500 });

        Assert.Equal(100f, Convert.ToSingle(camel["horizonY"]));
        Assert.Equal(500f, Convert.ToSingle(camel["focalLength"]));
        Assert.Equal(100f, Convert.ToSingle(pascal["horizonY"]));
    }

    [Fact]
    public void TestAnAnonymousObjectDrawsWhatADictionaryDraws()
    {
        var anonymous = Grid(new { opacity = 1.0, lineWidth = 4 });
        var dictionary = Grid(new Dictionary<string, object?> { ["opacity"] = 1.0, ["lineWidth"] = 4d });

        Assert.Equal(dictionary, anonymous);
        Assert.NotEqual(Grid(null), anonymous);
    }

    [Fact]
    public void TestAStrictCallRefusesAMisspeltMember()
    {
        var motion = new Polson.Animation.MotionToolkit();

        motion.Grade(new { saturation = 0.5 });
        var error = Assert.Throws<ArgumentException>(() => motion.Grade(new { saturaton = 0.5 }));
        Assert.Contains("'saturaton'", error.Message);
    }
    #endregion

    #region Methods
    private static byte[] Grid(object? options)
    {
        using var canvas = new SkiaCanvas(400, 400);
        var ctx = canvas.GetContext();
        ctx.FillStyle = "#fff";
        ctx.FillRect(0, 0, 400, 400);
        new ConstructiveDrawingToolkit().DrawCompositionGrid(ctx, "dynamicSymmetry", options);
        return canvas.ToImageBytes("png", 90);
    }
    #endregion
}
