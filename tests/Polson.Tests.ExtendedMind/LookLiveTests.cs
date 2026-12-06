namespace Polson.Tests.ExtendedMind;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using global::Polson.Tests;
using Polson.ExtendedMind.ImageGeneration;
using Xunit;
using Xunit.Abstractions;

/// <summary>Whether pictures requisitioned under one <c>Assets.look</c> come back alike, against the real image model.</summary>
/// <remarks>
/// <b>Live and billed: four generations</b> — the style sheet, a single cutout, a two-view sheet and a backdrop. Runs only
/// with <c>POLSON_LIVE_IMAGE_TESTS=1</c> and a key in <c>testappsettings.json</c>. Whether they agree is a question only
/// looking answers, so the images go to <c>POLSON_LIVE_OUT</c> (a temp folder otherwise); the assertions say each call
/// succeeded in the look, keyed cleanly, and that the plate filled its frame. The cache is in the same folder, so a
/// second run costs nothing.
/// </remarks>
public class LookLiveTests(ITestOutputHelper output) : TestsRuntime
{
    [Fact]
    public async Task Look_Live_CutoutsAndABackdropAreDrawnAlike()
    {
        var apiKey = config["ApiKeys:GoogleAgentPlatform"];
        if (string.IsNullOrWhiteSpace(apiKey)) return;                                       // no key configured
        if (Environment.GetEnvironmentVariable("POLSON_LIVE_IMAGE_TESTS") != "1") return;   // opt-in: this one bills

        var dir = Environment.GetEnvironmentVariable("POLSON_LIVE_OUT") ?? Path.Combine(Path.GetTempPath(), "polson-look-live");
        Directory.CreateDirectory(dir);

        using var generator = new ImageGenerator(apiKey);
        var budget = new AssetBudget(4);
        var toolkit = new AssetRequisitionToolkit(generator, new RequisitionCache(Path.Combine(dir, "cache")), budget, "live",
            lookFile: Path.Combine(dir, "look.json"));

        var look = await toolkit.Look("watercolour and fine marker illustration, scissor-cut edges, a warm muted palette of teal, ochre and coral");
        Assert.True(look.Success, look.Error);
        File.WriteAllBytes(Path.Combine(dir, "0-look.webp"), look.Bytes);
        output.WriteLine($"look palette {string.Join(" ", look.Palette)} (neutrals {look.Neutrals.Length}, accents {look.Accents.Length})"
            + (look.Warnings.Count > 0 ? " | " + string.Join(" | ", look.Warnings) : ""));
        Assert.NotEmpty(look.Palette);

        var scope = await toolkit.Cutout("an old brass telescope on a tripod");
        var reader = await toolkit.Cutout("a young woman reading a book, full figure",
            new CutoutOptions { Variants = ["standing", "sitting cross-legged"], Tolerance = 0.10 });
        // A drawn medium's darkest wash is charcoal: this look's harbour came back with a lower third of 46 under a sky of 138,
        // refused by the near-black ceiling on 2026-12-05 and the case the relative test under a look was written for.
        var sky = await toolkit.Backdrop("a quiet harbour at dawn",
            new BackdropOptions { Width = 1280, Height = 720, KeepQuiet = QuietRegion.LowerThird });

        foreach (var (name, cutout) in new[] { ("1-scope", scope), ("2-reader", reader) })
        {
            Assert.True(cutout.Success, cutout.Error);
            Assert.Equal(look.Id, cutout.Look);
            File.WriteAllBytes(Path.Combine(dir, name + "-sheet.png"), cutout.Bytes);
            foreach (var (cell, i) in cutout.Cells.Select((c, i) => (c, i)))
            {
                File.WriteAllBytes(Path.Combine(dir, $"{name}-cell{i}.png"), cell.Bytes);
                Assert.InRange(cell.Coverage, 0.05, 0.9);                                     // a subject, not a card or nothing
            }
            output.WriteLine($"{name}: split {cutout.Split}; " + string.Join("; ", cutout.Cells.Select(c => $"{c.Name} {c.Width}x{c.Height} coverage {c.Coverage:F2} holes {c.Holes:F3}"))
                + (cutout.Warnings.Count > 0 ? " | " + string.Join(" | ", cutout.Warnings) : ""));
        }

        Assert.True(sky.Success, sky.Error);
        Assert.Equal(look.Id, sky.Look);
        File.WriteAllBytes(Path.Combine(dir, "3-sky.webp"), sky.Bytes);
        Assert.True(sky.Metrics!.QuietRegionHonoured);
        output.WriteLine($"sky: {sky.Width}x{sky.Height} trimmed {sky.Trimmed}, bands {string.Join(", ", sky.Metrics.BandLuminance.Select(b => b.ToString("F0")))}"
            + $", detail {string.Join(", ", sky.Metrics.BandDetail.Select(b => b.ToString("F2")))}");
        output.WriteLine($"spent {budget.Spent}, cache hits {budget.CacheHits}; images in {dir}");
    }
}
