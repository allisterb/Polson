namespace Polson.Tests.Drawing;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Polson.Drawing.Svg;
using Xunit;

/// <summary>
/// Every audit a paper's type gets, proved able to fail: one clean poster that all of them pass together, and faults
/// planted in it one at a time, each of which must draw its own check's sentence and no other check's.
/// </summary>
/// <remarks>
/// <para>
/// After Visualize's <c>plant-look.mjs</c> (MIT, © 2026 Aaryan): a plant only proves a check if the clean page does not
/// already say the same thing, so the clean page is asserted silent first. Each check's own tests already plant faults in
/// fixtures of their own; what this adds is the one artifact, so that a check firing on another's fix — the panel the
/// background check asks for, a ground the whole page sits on — is caught, and so is a plant that says nothing.
/// </para>
/// <para>
/// The audits are run as the studio runs them: <see cref="FontAudit"/> and <see cref="LayoutAudit"/> on every paper
/// render, and <see cref="PosterTypeAudit"/>'s three on a print file (<c>SvgPdfWriter</c>), without writing the PDF.
/// </para>
/// </remarks>
public class PlantedFaultTests : TestsRuntime
{
    #region Fields
    private const string Face = "font-family=\"Arial, DejaVu Sans, sans-serif\"";

    private const string Legal = "Unofficial poster study — not affiliated with the film's studio or distributors.";

    /// <summary>Each check by the words only its sentences carry.</summary>
    private static readonly (string Check, Regex Says)[] Checks =
    [
        ("line length", new(@"runs to \d+ characters on one line")),
        ("group spacing", new("too much to read as one group")),
        ("busy background", new("is set over a busy background")),
        ("uneven background", new("points of lightness from dark to light")),
        ("on top", new("are set on top of each other")),
        ("off the page", new(@"runs off the \w+ edge of the page")),
        ("rule through", new("(line|bar) running through it")),
        ("box too small", new(@"runs past the \w+ side of the")),
        ("into a neighbour", new("runs into the .* beside it")),
        ("straddle", new("runs across the edge of a")),
        ("font", new("names (no installed|only a generic) family")),
    ];
    #endregion

    #region Methods
    /// <summary>
    /// A screening poster: texture under a titled panel, a rule, a four-line body, two credits after a clear break, a
    /// labelled swatch and the exempt legal line, on a ground the size of the page.
    /// </summary>
    private static Dictionary<string, string> Clean() => new()
    {
        ["ground"] = """<rect width="1000" height="1414" fill="#f7f3ea"/>""",
        ["texture"] = $"""<image width="1000" height="640" xlink:href="{Noise()}"/>""",
        ["panel"] = """<rect x="80" y="430" width="840" height="130" fill="#ffffff"/>""",
        ["title"] = $"""<text x="110" y="520" {Face} font-size="72" fill="#111">Night Screenings</text>""",
        ["under body"] = "",
        ["rule"] = """<line x1="80" y1="700" x2="920" y2="700" stroke="#111" stroke-width="2"/>""",
        ["body"] = Lines(110, 780, 40, "Saturday 14 June, from dusk", "The old bandstand, Mill Park", "Bring a blanket and a torch", "Three short films, one long one"),
        ["credits"] = Lines(110, 1000, 40, "Programmed by the Park Friends", "Projection by Lantern Cinema"),
        ["swatch"] = """<rect x="700" y="1150" width="220" height="80" fill="#2a9d8f"/>""",
        ["swatch label"] = $"""<text x="720" y="1200" {Face} font-size="28" fill="#fff">Doors 7pm</text>""",
        ["extra"] = "",
        ["legal"] = $"""<text x="80" y="1330" {Face} font-size="18" fill="#555" data-print-exempt="line-length">{Legal}</text>""",
    };

    private static string Lines(float x, float y, float step, params string[] words) =>
        string.Concat(words.Select((w, i) => FormattableString.Invariant($"""<text x="{x}" y="{y + i * step}" {Face} font-size="28" fill="#111">{w}</text>""")));

    private static string Svg(Dictionary<string, string> parts) =>
        $"""<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="1000" height="1414" viewBox="0 0 1000 1414">{string.Concat(parts.Values)}</svg>""";

    /// <summary>Every sentence every audit says about the poster.</summary>
    private static string[] Audit(string svg)
    {
        var lines = PosterTypeAudit.Lines(PosterTypeAudit.Parse(svg));
        return
        [
            .. FontAudit.Check(svg),
            .. LayoutAudit.Check(svg),
            .. PosterTypeAudit.CheckLineLength(lines),
            .. PosterTypeAudit.CheckGroupSpacing(lines),
            .. PosterTypeAudit.CheckBackgrounds(PosterTypeAudit.MeasureBackgrounds(svg, lines)),
        ];
    }

    /// <summary>The checks a set of sentences comes from; a sentence no check claims is returned whole, so it fails loudly.</summary>
    private static string[] Said(string[] sentences) =>
        [.. sentences.Select(s => Checks.FirstOrDefault(c => c.Says.IsMatch(s)).Check ?? $"unclaimed: {s}").Distinct().Order()];

    /// <summary>Raw greyscale pixel noise as a data URI: photographic texture at its worst.</summary>
    private static string Noise()
    {
        var rng = new Random(7);
        using var image = new SkiaSharp.SKBitmap(500, 320);
        for (var y = 0; y < image.Height; y++)
            for (var x = 0; x < image.Width; x++) { var v = (byte)rng.Next(256); image.SetPixel(x, y, new SkiaSharp.SKColor(v, v, v)); }
        using var data = SkiaSharp.SKImage.FromBitmap(image).Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return "data:image/png;base64," + Convert.ToBase64String(data.ToArray());
    }

    /// <summary>Each fault, as the parts it changes, and the checks that must say it — no more and no fewer.</summary>
    public static TheoryData<string> Plants => [.. PlantsByName.Keys];

    private static readonly Dictionary<string, (Action<Dictionary<string, string>> Plant, string[] Says)> PlantsByName = new()
    {
        ["the legal line's exemption taken off"] = (p => p["legal"] = p["legal"].Replace(" data-print-exempt=\"line-length\"", ""), ["line length"]),
        ["the last body line set 5 units low"] = (p => p["body"] = Lines(110, 780, 40, "Saturday 14 June, from dusk", "The old bandstand, Mill Park", "Bring a blanket and a torch")
            + Lines(110, 905, 0, "Three short films, one long one"), ["group spacing"]),
        ["the title's panel taken away"] = (p => p["panel"] = "", ["busy background"]),
        ["a hard light-to-dark edge under the body"] = (p => p["under body"] = """
            <defs><linearGradient id="edge" x1="0" x2="1"><stop offset="0.3" stop-color="#f7f3ea"/><stop offset="0.3" stop-color="#111"/></linearGradient></defs>
            <rect x="0" y="730" width="1000" height="200" fill="url(#edge)"/>
            """, ["uneven background"]),
        ["a second credit set over the first"] = (p => p["extra"] = $"""<text x="150" y="1000" {Face} font-size="28" fill="#111">Free entry</text>""", ["on top"]),
        ["a credit moved to the right edge"] = (p => p["credits"] = Lines(800, 1000, 40, "Programmed by the Park Friends") + Lines(110, 1040, 0, "Projection by Lantern Cinema"), ["off the page"]),
        ["the rule moved into the body"] = (p => p["rule"] = """<line x1="80" y1="810" x2="920" y2="810" stroke="#111" stroke-width="2"/>""", ["rule through"]),
        ["the swatch narrowed under its label"] = (p => p["swatch"] = """<rect x="700" y="1150" width="150" height="80" fill="#2a9d8f"/>""", ["box too small"]),
        ["a line ending inside the swatch beside it"] = (p => p["extra"] = $"""<text x="480" y="1200" {Face} font-size="28" fill="#111">Tickets at the door</text>""", ["into a neighbour"]),
        ["the title half off its panel"] = (p => p["panel"] = """<rect x="80" y="430" width="400" height="130" fill="#ffffff"/>""", ["busy background", "straddle"]),
        ["a face that is not installed"] = (p => p["swatch label"] = p["swatch label"].Replace(Face, "font-family=\"Imaginary Grotesk\""), ["font"]),
    };

    /// <summary>The clean poster says nothing: every exemption, panel, ground and label in it is one a check allows.</summary>
    [Fact]
    public void TestTheCleanPosterPassesEveryAudit() => Assert.Empty(Audit(Svg(Clean())));

    /// <summary>Each planted fault draws its own check's sentence, and no other check's.</summary>
    [Theory]
    [MemberData(nameof(Plants))]
    public void TestEachPlantedFaultIsSaidByItsOwnCheck(string plant)
    {
        var (change, says) = PlantsByName[plant];
        var parts = Clean();
        change(parts);
        Assert.Equal(says.Order(), Said(Audit(Svg(parts))));
    }
    #endregion
}
