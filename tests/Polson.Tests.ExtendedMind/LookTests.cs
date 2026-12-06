namespace Polson.Tests.ExtendedMind;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using global::Polson.Tests;
using Polson.ExtendedMind.ImageGeneration;
using SkiaSharp;
using Xunit;

/// <summary><c>Assets.look(style)</c>: one style sheet for the project, shown with its words to every cutout and backdrop.</summary>
/// <remarks>
/// Offline: the generator is a fake that records every prompt and every image it was shown, so what is under test is what
/// the look adds to a request, that a request without one is word for word what it was (so its cache entry is still found),
/// that the look outlives the toolkit, and that what is decidable is refused for nothing.
/// </remarks>
public class LookTests : TestsRuntime
{
    #region Tests
    [Fact]
    public async Task TestALookIsDrawnOnceAndShownWithItsWordsToEveryCutoutAndBackdrop()
    {
        var budget = new AssetBudget(5);
        var generator = new Fake(StyleSheet());
        var toolkit = Toolkit(generator, budget, out _);

        var look = await toolkit.Look("watercolour and fine marker, a warm muted palette of teal, ochre and coral");
        Assert.True(look.Success, look.Error);
        Assert.Contains("style sheet", generator.Prompts[0]);
        Assert.Contains("geometric solids", generator.Prompts[0]);
        Assert.Empty(generator.Shown[0]);
        Assert.Equal(512, look.Width);
        Assert.NotEmpty(look.Bytes);
        Assert.Empty(look.Warnings);
        Assert.Equal(5, look.Palette.Length);

        generator.Next = Sheet();
        var cutout = await toolkit.Cutout("an old brass telescope on a tripod");
        Assert.True(cutout.Success, cutout.Error);
        Assert.Single(generator.Shown[1]);                                 // the sheet, laid on the cutout's ground
        Assert.StartsWith("The attached image is this film's style sheet.", generator.Prompts[1]);
        Assert.Contains("A single drawing of an old brass telescope on a tripod, drawn as watercolour and fine marker", generator.Prompts[1]);
        Assert.Contains("The subject alone", generator.Prompts[1]);
        Assert.Equal(look.Id, cutout.Look);
        Assert.Empty(cutout.References);

        generator.Next = Plate();
        var plate = await toolkit.Backdrop("a quiet harbour at dawn");
        Assert.True(plate.Success, plate.Error);
        Assert.Single(generator.Shown[2]);
        Assert.Contains("never a colour of this picture", generator.Prompts[2]);
        Assert.Contains("a quiet harbour at dawn, drawn as watercolour and fine marker", generator.Prompts[2]);
        Assert.Contains("edge to edge", generator.Prompts[2]);
        Assert.Equal(look.Id, plate.Look);
        Assert.Equal(3, budget.Spent);

        // The same words again are the same sheet, from the cache.
        var again = await toolkit.Look("watercolour and fine marker, a warm muted palette of teal, ochre and coral");
        Assert.Equal(look.Id, again.Id);
        Assert.Equal(3, budget.Spent);
    }

    /// <summary>A character's sheet keeps its place and its say; the look comes after it and says only how it is drawn.</summary>
    [Fact]
    public async Task TestACharacterReferenceComesFirstAndTheLookLast()
    {
        var generator = new Fake(Sheet());
        var toolkit = Toolkit(generator, new AssetBudget(5), out _);
        var keeper = await toolkit.Cutout("a keeper, full figure", new CutoutOptions { Variants = ["front view", "back view"] });
        await toolkit.Look("ink and flat colour, bold line");

        var more = await toolkit.Cutout("the keeper, full figure", new CutoutOptions { Reference = keeper, Variants = ["waving", "pointing"] });

        Assert.True(more.Success, more.Error);
        Assert.Equal(2, generator.Shown[2].Count);
        Assert.StartsWith("The first attached image shows this character.", generator.Prompts[2]);
        Assert.Contains("The last attached image is this film's style sheet.", generator.Prompts[2]);
        Assert.Contains("A reference sheet of 2 drawings of the keeper, full figure, each drawn as ink and flat colour, bold line,", generator.Prompts[2]);
        Assert.Equal([keeper.Id], more.References);
    }

    /// <summary>Without a look, or with <c>look: false</c>, a request is exactly what it was before looks: the cache still finds it.</summary>
    [Fact]
    public async Task TestWithoutALookTheRequestIsUnchanged()
    {
        var generator = new Fake(Sheet());
        var toolkit = Toolkit(generator, new AssetBudget(9), out _);

        await toolkit.Cutout("a telescope");
        generator.Next = Plate();
        await toolkit.Backdrop("a harbour");
        Assert.Equal(
            "A single loose graphite storyboard sketch, clean line, no rendering of a telescope, the whole subject within the "
            + "frame with a clear margin on every side, centred, seen straight on. Flat, perfectly uniform pure magenta (#FF00FF) "
            + "background filling everything around the subject. No cast shadow, no ground plane, no horizon, no vignette, no "
            + "text, no labels, no numbers, no frame, no border, no panel divisions.", generator.Prompts[0]);
        Assert.Equal(
            "Generate a BACKGROUND PLATE: a harbour.\nNo foreground objects of any kind: no buildings, trees, people, or creatures. "
            + "No horizon line and no ground plane. Flat and even, no vignette.", generator.Prompts[1]);

        generator.Next = Sheet();
        await toolkit.Look("ink and flat colour, bold line");
        var calls = generator.Calls;
        var outside = await toolkit.Cutout("a telescope", new CutoutOptions { Look = false });
        Assert.Equal(calls, generator.Calls);                              // the same words, so the first sheet, from the cache
        Assert.True(outside.FromCache);
        Assert.Null(outside.Look);
    }

    /// <summary>The look is the project's: a new server reads it back, and clearing it clears it there too.</summary>
    [Fact]
    public async Task TestTheLookOutlivesTheToolkitUntilCleared()
    {
        var generator = new Fake(Sheet());
        var first = Toolkit(generator, new AssetBudget(5), out var cacheDir, lookFile: out var lookFile);
        var look = await first.Look("ink and flat colour, bold line");

        var second = new AssetRequisitionToolkit(generator, new RequisitionCache(cacheDir), new AssetBudget(5), "Builder", lookFile: lookFile);
        var read = await second.Look();
        Assert.True(read.Success, read.Error);
        Assert.Equal(look.Id, read.Id);
        Assert.Equal("ink and flat colour, bold line", read.Style);
        Assert.Equal(look.Id, (await second.Cutout("a telescope")).Look);

        Assert.True(second.ClearLook());
        Assert.False(File.Exists(lookFile));
        Assert.False((await second.Look()).Success);
        Assert.Null((await second.Cutout("a lighthouse")).Look);
        Assert.False(second.ClearLook());
    }

    /// <summary>A look whose sheet has left the cache still applies its words, and says it can no longer show them.</summary>
    [Fact]
    public async Task TestALookWhoseSheetIsGoneAppliesItsWordsAndSaysSo()
    {
        var generator = new Fake(Sheet());
        await Toolkit(generator, new AssetBudget(5), out _, lookFile: out var lookFile).Look("ink and flat colour, bold line");

        var emptied = new AssetRequisitionToolkit(generator, new RequisitionCache(ImageGeneratorTests.TempCacheDir()), new AssetBudget(5), "Builder", lookFile: lookFile);
        var cutout = await emptied.Cutout("a telescope");

        Assert.True(cutout.Success, cutout.Error);
        Assert.Empty(generator.Shown[^1]);
        Assert.Contains("drawn as ink and flat colour", generator.Prompts[^1]);
        Assert.DoesNotContain("style sheet", generator.Prompts[^1]);
        Assert.Contains(cutout.Warnings, w => w.Contains("no longer in the asset cache"));
    }

    /// <summary>Everything decidable before the network is refused there, and costs nothing.</summary>
    [Fact]
    public async Task TestWhatALookCannotSayIsRefusedForFree()
    {
        var budget = new AssetBudget(5);
        var generator = new Fake(Sheet());
        var toolkit = Toolkit(generator, budget, out _);

        Assert.False((await toolkit.Look()).Success);                                     // nothing set yet
        Assert.Contains("No look is set", (await toolkit.Look()).Remedy);
        foreach (var style in new[]
                 {
                     "watercolour on a cream paper background",                          // a ground
                     "watercolour and marker on cream dotted paper",                     // a support
                     "in the style of Quentin Blake, loose ink",                         // someone's work
                     "loose ink, inspired by Studio Ghibli",
                     new string('a', AssetRequisitionToolkit.MaxLookCharacters + 1),
                 })
        {
            var refused = await toolkit.Look(style);
            Assert.False(refused.Success, style);
            Assert.Equal(ImageGenerationFailure.InvalidRequest, refused.Failure);
        }
        Assert.Equal(0, generator.Calls);
        Assert.Null(AssetRequisitionToolkit.NamedSupport("gouache, cut-paper edges, torn-paper texture"));   // a medium, not a support

        await toolkit.Look("ink and flat colour, bold line");
        var styled = await toolkit.Cutout("a telescope", new CutoutOptions { Style = "pencil sketch" });
        Assert.False(styled.Success);
        Assert.Contains("look: false", styled.Remedy);
        Assert.Equal(1, generator.Calls);
        Assert.Equal(1, budget.Spent);
    }

    /// <summary>A mounted plate loses its mount; a plate with flat bands of its own keeps them.</summary>
    [Fact]
    public async Task TestAMountIsTrimmedAndAPictureIsNot()
    {
        using var mounted = SKBitmap.Decode(Plate(mount: 30));
        using var trimmed = PlateAnalysis.TrimBorder(mounted);
        Assert.NotNull(trimmed);
        Assert.InRange(trimmed!.Width, 1344 - 2 * 36, 1344 - 2 * 30);
        Assert.InRange(trimmed.Height, 768 - 2 * 36, 768 - 2 * 30);

        using var plain = SKBitmap.Decode(Plate());
        Assert.Null(PlateAnalysis.TrimBorder(plain));

        // And through a backdrop under a look, which reports it.
        var generator = new Fake(Sheet());
        var toolkit = Toolkit(generator, new AssetBudget(5), out _);
        await toolkit.Look("ink and flat colour, bold line");
        generator.Next = Plate(mount: 30);
        var plate = await toolkit.Backdrop("a quiet harbour at dawn");
        Assert.True(plate.Success, plate.Error);
        Assert.True(plate.Trimmed);
    }

    /// <summary>Under a look a charcoal lower third is quiet; without one the same plate is refused as not black.</summary>
    [Fact]
    public async Task TestAQuietBandIsJudgedAsAWashUnderALook()
    {
        var generator = new Fake(Sheet());
        var toolkit = Toolkit(generator, new AssetBudget(5), out _);
        await toolkit.Look("ink and flat colour, bold line");
        generator.Next = Plate(foot: new SKColor(46, 46, 50));

        // look: false is outside the look, so the old test applies.
        var bare = await toolkit.Backdrop("a quiet harbour at dawn", new BackdropOptions { KeepQuiet = QuietRegion.LowerThird, Look = false });
        Assert.False(bare.Success);
        Assert.Equal(ImageGenerationFailure.ConstraintNotMet, bare.Failure);
        Assert.Contains("near-black", bare.Error);

        var looked = await toolkit.Backdrop("a quiet harbour at dawn", new BackdropOptions { KeepQuiet = QuietRegion.LowerThird });
        Assert.True(looked.Success, looked.Error);
        Assert.True(looked.Metrics!.QuietRegionHonoured);
    }
    #endregion

    #region Palette Tests
    /// <summary>
    /// The swatch row is read off the sheet, darkest first and split by chroma; the sphere above it is round too, but
    /// alone on its line, and the ground is the model's magenta, not the one asked for.
    /// </summary>
    [Fact]
    public void TestTheSwatchRowIsTheLooksPalette()
    {
        using var sheet = SKBitmap.Decode(StyleSheet());
        var reading = PlateAnalysis.MeasureSwatches(sheet);

        Assert.Empty(reading.Warnings);
        Assert.Equal(["#2d3036", "#2563eb", "#0d9488", "#e05a1e", "#f7f6f2"], reading.Palette);
        Assert.Equal(["#2d3036", "#f7f6f2"], reading.Neutrals);
        Assert.Equal(["#2563eb", "#0d9488", "#e05a1e"], reading.Accents);
    }

    /// <summary>A swatch painted as a wash is kept and said; a repeat is dropped and said; no row is no palette, said.</summary>
    [Fact]
    public void TestWhatTheSwatchRowCannotSayIsSaid()
    {
        using var washed = SKBitmap.Decode(StyleSheet(wash: true));
        var reading = PlateAnalysis.MeasureSwatches(washed);
        Assert.Equal(5, reading.Palette.Length);
        Assert.Contains(reading.Warnings, w => w.StartsWith("Swatch 5 is painted as a wash"));

        using var repeated = SKBitmap.Decode(StyleSheet(repeat: true));
        reading = PlateAnalysis.MeasureSwatches(repeated);
        Assert.Equal(4, reading.Palette.Length);
        Assert.Contains(reading.Warnings, w => w.StartsWith("Swatch 5 repeats"));

        using var none = SKBitmap.Decode(Sheet());
        reading = PlateAnalysis.MeasureSwatches(none);
        Assert.Empty(reading.Palette);
        Assert.Contains("no row of round swatches", Assert.Single(reading.Warnings));
    }

    /// <summary>The palette is kept with the look, so it is still there when the sheet has left the cache.</summary>
    [Fact]
    public async Task TestThePaletteOutlivesTheSheet()
    {
        var generator = new Fake(StyleSheet());
        var look = await Toolkit(generator, new AssetBudget(5), out _, lookFile: out var lookFile).Look("ink and flat colour, bold line");
        Assert.Contains("\"palette\":\"#2d3036,", File.ReadAllText(lookFile));

        var emptied = new AssetRequisitionToolkit(generator, new RequisitionCache(ImageGeneratorTests.TempCacheDir()), new AssetBudget(5), "Builder", lookFile: lookFile);
        var read = await emptied.Look();
        Assert.Empty(read.Bytes);
        Assert.Equal(look.Palette, read.Palette);
        Assert.Equal(look.Neutrals, read.Neutrals);
    }
    #endregion

    #region Helpers
    static AssetRequisitionToolkit Toolkit(Fake generator, AssetBudget budget, out string cacheDir) =>
        Toolkit(generator, budget, out cacheDir, lookFile: out _);

    static AssetRequisitionToolkit Toolkit(Fake generator, AssetBudget budget, out string cacheDir, out string lookFile)
    {
        cacheDir = ImageGeneratorTests.TempCacheDir();
        lookFile = Path.Combine(ImageGeneratorTests.TempCacheDir(), "look.json");
        return new(generator, new RequisitionCache(cacheDir), budget, "Framer", lookFile: lookFile);
    }

    /// <summary>Two blue shapes on the model's not-quite magenta: a cutout sheet, or a style sheet.</summary>
    static byte[] Sheet()
    {
        using var bitmap = new SKBitmap(400, 200);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0xF4, 0x10, 0xE8));
            using var paint = new SKPaint { Color = new SKColor(40, 90, 160) };
            canvas.DrawRect(SKRect.Create(40, 30, 80, 140), paint);
            canvas.DrawRect(SKRect.Create(260, 30, 80, 140), paint);
        }
        return Encode(bitmap);
    }

    /// <summary>
    /// A style sheet as the model draws one: a sphere, a cube and a cylinder on its not-quite magenta, and below them a row
    /// of five swatches. With <paramref name="wash"/> the last swatch runs from cobalt into gold; with
    /// <paramref name="repeat"/> it is the first colour again.
    /// </summary>
    static byte[] StyleSheet(bool wash = false, bool repeat = false)
    {
        using var bitmap = new SKBitmap(1024, 1024);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0xD3, 0x40, 0x90));
            using var solid = new SKPaint { Color = new SKColor(0x0d, 0x94, 0x88), IsAntialias = true };
            canvas.DrawCircle(200, 450, 120, solid);
            canvas.DrawRect(SKRect.Create(400, 340, 220, 220), solid);
            canvas.DrawRect(SKRect.Create(720, 330, 180, 240), solid);

            string[] swatches = ["#2d3036", "#e05a1e", "#f7f6f2", "#2563eb", repeat ? "#2d3036" : "#0d9488"];
            for (var i = 0; i < swatches.Length; i++)
            {
                var centre = new SKPoint(260 + i * 128, 720);
                using var paint = new SKPaint { Color = SKColor.Parse(swatches[i]), IsAntialias = true };
                if (wash && i == swatches.Length - 1)
                    paint.Shader = SKShader.CreateLinearGradient(new SKPoint(centre.X - 48, centre.Y - 48), new SKPoint(centre.X + 48, centre.Y + 48),
                        [SKColor.Parse("#2563eb"), SKColor.Parse("#d69624")], SKShaderTileMode.Clamp);
                canvas.DrawCircle(centre, 48, paint);
            }
        }
        return Encode(bitmap);
    }

    /// <summary>
    /// A 16:9 plate: a sky graded top to foot, dark below. With <paramref name="mount"/>, a cream margin and a drawn edge round it;
    /// with <paramref name="foot"/>, that colour as the darkest tone instead of near-black.
    /// </summary>
    static byte[] Plate(int mount = 0, SKColor? foot = null)
    {
        using var bitmap = new SKBitmap(1344, 768);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0xF5, 0xEE, 0xDC));
            var picture = SKRect.Create(mount, mount, 1344 - 2 * mount, 768 - 2 * mount);
            using var sky = new SKPaint
            {
                Shader = SKShader.CreateLinearGradient(new SKPoint(0, picture.Top), new SKPoint(0, picture.Bottom),
                    [new SKColor(60, 120, 140), new SKColor(240, 150, 120), foot ?? new SKColor(10, 10, 12)], [0f, 0.55f, 0.7f], SKShaderTileMode.Clamp),
            };
            canvas.DrawRect(picture, sky);
            using var noise = new SKPaint { Color = new SKColor(255, 255, 255, 40) };
            var random = new Random(3);
            for (var i = 0; i < 400; i++)
                canvas.DrawCircle(picture.Left + (float)random.NextDouble() * picture.Width, picture.Top + (float)random.NextDouble() * picture.Height * 0.5f, 3, noise);
            if (mount > 0)
            {
                using var edge = new SKPaint { Color = new SKColor(30, 30, 30), Style = SKPaintStyle.Stroke, StrokeWidth = 2 };
                canvas.DrawRect(picture, edge);
            }
        }
        return Encode(bitmap);
    }

    static byte[] Encode(SKBitmap bitmap)
    {
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Returns <see cref="Next"/>, and records every prompt and every image shown.</summary>
    sealed class Fake(byte[] first) : IImageGenerator
    {
        public string Model => "fake-image-model";
        public byte[] Next { get; set; } = first;
        public int Calls { get; private set; }
        public List<string> Prompts { get; } = [];
        public List<IReadOnlyList<byte[]>> Shown { get; } = [];

        public Task<ImageGenerationResult> GenerateImage(string prompt, string? model = null, string? aspectRatio = null,
            IReadOnlyList<byte[]>? conditionOn = null, CancellationToken ct = default)
        {
            Calls++;
            Prompts.Add(prompt);
            Shown.Add(conditionOn ?? []);
            ImageGenerator.TryReadPngSize(Next, out var width, out var height);
            return Task.FromResult(new ImageGenerationResult
            {
                Success = true, ImageBytes = Next, Width = width, Height = height, MimeType = "image/png",
                Model = model ?? Model, Prompt = prompt,
                Hash = ImageGenerator.HashOf(model ?? Model, prompt, aspectRatio, conditionOn),
                Charged = true,
            });
        }
    }
    #endregion
}
