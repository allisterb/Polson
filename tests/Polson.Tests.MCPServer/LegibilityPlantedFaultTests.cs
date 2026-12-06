namespace Polson.Tests.MCPServer;

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using global::Polson.Animation;
using global::Polson.Drawing.Skia;
using global::Polson.Drawing.Svg;
using global::Polson.MCPServer;
using global::Polson.Tests;
using Xunit;

/// <summary>
/// <c>Verify.legibility</c>, proved able to fail in every form a lesson is delivered in: a clean film, slide, phone screen
/// and A4 page that each pass, and faults planted in them one at a time, each of which must fail exactly the lines it
/// planted and no others.
/// </summary>
/// <remarks>
/// After Visualize's <c>plant-look.mjs</c> (MIT, © 2026 Aaryan): a plant proves a check only if the clean piece passes.
/// One plant is a control: moving the back row must fail the room's forms and leave the floors' alone, since a phone
/// screen and a page are read at arm's length wherever the class sits.
/// </remarks>
public class LegibilityPlantedFaultTests : TestsRuntime, IDisposable
{
    #region Fields
    private readonly string root = Path.Combine(Path.GetTempPath(), "polson-legibility-" + Guid.NewGuid().ToString("N"));

    private const string Classroom = "Classroom: 2.5 m screen, back row 8 m", FarBack = "Classroom: 2.5 m screen, back row 12 m";

    private const string Source = "MEP Unit 10, p. 13";

    /// <summary>Each form's clean lines: the size each is set at, and whether it is the teacher's (exempt from the room).</summary>
    private static readonly Dictionary<string, (string Text, double Px, bool Exempt)[]> Forms = new()
    {
        // 90 px of Arial is about 64 px of capital, over the 62 the classroom asks at 1920 wide.
        ["film"] = [("WHAT IS A ∩ B?", 110, false), ("Members in both", 90, false), ("A and B share them", 90, false), (Source, 24, true)],
        ["slide"] = [("WHAT IS A ∩ B?", 110, false), ("Members in both", 90, false), ("A and B share them", 90, false), (Source, 24, true)],
        ["phone"] = [("What is A ∩ B?", 44, false), ("Members in both", 40, false), ("Ch. 10, p. 13", 36, false)],
        ["A4"] = [("What is A ∩ B?", 46, false), ("Members in both", 42, false), ("Ch. 10, p. 13", 38, false)],
    };

    /// <summary>Under each form's rule: 80 px is 57 of capital in a room asking 62; 30 and 34 px are under the 34 and 38 px floors.</summary>
    private static readonly Dictionary<string, double> Small = new() { ["film"] = 80, ["slide"] = 80, ["phone"] = 30, ["A4"] = 34 };
    #endregion

    #region Constructors
    public LegibilityPlantedFaultTests() => Directory.CreateDirectory(root);
    #endregion

    #region Methods
    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Every form with every plant that applies to it, and the clean piece as the plant "none".</summary>
    public static TheoryData<string, string> Cases
    {
        get
        {
            var cases = new TheoryData<string, string>();
            foreach (var form in Forms.Keys)
                foreach (var plant in new[] { "none", "one line set small", "the source line's exemption taken off", "the back row moved to 12 m" })
                    if (plant != "the source line's exemption taken off" || Forms[form].Any(l => l.Exempt)) cases.Add(form, plant);
            return cases;
        }
    }

    /// <summary>The piece in a form, its lines set as given; a film's exempt line carries a desc beginning 'source'.</summary>
    private object Piece(string form, (string Text, double Px, bool Exempt)[] lines)
    {
        switch (form)
        {
            case "film":
                var comp = new MotionToolkit(root).Composition(new Hashtable { ["width"] = 1920d, ["height"] = 1080d, ["fps"] = 12d, ["duration"] = 1d });
                foreach (var (l, i) in lines.Select((l, i) => (l, i)))
                    comp.Text(new Hashtable { ["text"] = l.Text, ["family"] = "Arial", ["size"] = l.Px, ["origin"] = new[] { 960d, 160d + i * 240 },
                        ["desc"] = l.Exempt ? "source line" : "line " + i });
                return comp;
            case "slide":
                var paper = new SnapPaper(1920, 1080);
                foreach (var (l, i) in lines.Select((l, i) => (l, i)))
                {
                    var text = paper.Text(960, 160 + i * 240, l.Text).Attr("font-family", "Arial").Attr("font-size", l.Px.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (l.Exempt) text.Attr("data-print-exempt", VerifyToolkit.LegibilityExemption);
                }
                return paper;
            default:
                var (w, h) = form == "phone" ? (1080, 1920) : (2480, 3508);
                var canvas = new SkiaCanvas(w, h);
                var ctx = canvas.GetContext();
                var y = 150f;
                foreach (var l in lines) { ctx.Font = $"{l.Px}px Arial"; ctx.FillText(l.Text, 60, y); y += (float)l.Px * 3; }
                return canvas;
        }
    }

    /// <summary>
    /// The clean piece passes; one line set under the rule fails that line alone; the source line with its exemption taken off
    /// fails that line alone; and the back row moved further fails every line the room rules and none the floors rule.
    /// </summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void TestEachPlantFailsExactlyTheLinesItPlanted(string form, string plant)
    {
        if (!SkiaSharp.SKFontManager.Default.GetFontFamilies().Contains("Arial")) { Info("Skipped: needs Arial."); return; }
        var lines = Forms[form].ToArray();
        var room = Classroom;
        var roomRules = form is "film" or "slide";
        string[] expected = [];
        switch (plant)
        {
            case "one line set small":
                lines[1] = lines[1] with { Px = Small[form] };
                expected = [lines[1].Text];
                break;
            case "the source line's exemption taken off":
                lines[^1] = lines[^1] with { Exempt = false };
                expected = [Source];
                break;
            case "the back row moved to 12 m":
                room = FarBack;
                expected = roomRules ? [.. lines.Where(l => !l.Exempt).Select(l => l.Text)] : [];
                break;
        }
        File.WriteAllText(Path.Combine(root, "brief.md"), $"# Brief\n\n- Shown on: {room}\n");

        var checks = new List<IReadOnlyDictionary<string, object?>>();
        var verify = new VerifyToolkit(null, root, null, (type, data) => { if (type == "check") checks.Add(data); });
        var result = verify.Legibility(Piece(form, lines), new Hashtable { ["name"] = $"{form}, {plant}" });

        var small = ((object?[])result["small"]!).Cast<Dictionary<string, object?>>().Select(s => (string)s["text"]!).Order().ToArray();
        Assert.True(expected.Order().SequenceEqual(small), $"{form}, {plant}: expected [{string.Join(", ", expected)}], failed [{string.Join(", ", small)}]. {result["summary"]}");
        Assert.Equal(expected.Length == 0, result["passed"]);
        Assert.Equal(expected.Length == 0, Assert.Single(checks)["passed"]);        // the verdict recorded is the one returned
    }
    #endregion
}
