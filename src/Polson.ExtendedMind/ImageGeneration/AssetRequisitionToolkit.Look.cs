namespace Polson.ExtendedMind.ImageGeneration;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using SkiaSharp;

public partial class AssetRequisitionToolkit
{
    #region Fields
    /// <summary>The longest look accepted. A look is a phrase about how things are drawn, not a brief.</summary>
    public const int MaxLookCharacters = 300;

    /// <summary>How a cutout is drawn when neither its call nor the project's look says.</summary>
    const string DefaultCutoutStyle = "loose graphite storyboard sketch, clean line, no rendering";

    /// <summary>Where the look is kept between scripts and server restarts; null holds it in memory only.</summary>
    readonly string? lookFile;

    /// <summary>The look in force, its sheet's bytes, and whether <see cref="lookFile"/> has been read yet.</summary>
    (string Id, string Style)? look;
    byte[]? lookSheet;
    bool lookRead;

    /// <summary>The sheet's measured swatches, kept with the look so they outlast the sheet in the cache; null until measured.</summary>
    string[]? lookPalette;
    #endregion

    #region Methods
    /// <summary>
    /// Sets how every picture this project requisitions is drawn: <c>await Assets.look('watercolour and fine marker, a warm
    /// muted palette of teal, ochre and coral')</c>. With no argument, the look in force.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>One generation, a style sheet, shown to every later <see cref="Cutout"/> and <see cref="Backdrop"/> with the
    /// words.</b> Measured 2026-12-05: three cutouts asked for in the same words came back in three illustration styles;
    /// shown the sheet as well, they shared one palette and one hand, and a backdrop matched them.
    /// </para>
    /// <para>
    /// <b>The sheet shows how things are drawn and nothing else</b>: plain solids and the palette, on a keyed ground, never
    /// on paper. A first sheet drawn as a page of paper was copied whole into every cutout it was shown to, card, torn
    /// edge and all, and a card does not key out. For the same reason a look names the medium, not the support: a ground
    /// in the words is refused, and the film's paper is a material the code lays down.
    /// </para>
    /// <para>
    /// Not applied to <see cref="Material"/> (a flat sample of a substance) or <see cref="Matte"/> (one channel), nor to
    /// a photograph, which is never generated. Kept in the project, so it holds across scripts and a restarted server.
    /// </para>
    /// </remarks>
    public async Task<LookAsset> Look(string? style = null)
    {
        if (string.IsNullOrWhiteSpace(style))
        {
            if (await HeldLook() is { } held) return Described(held.Id, held.Style, held.Sheet, null, []);
            const string none = "No look is set for this project. Set one with Assets.look('<how everything is drawn>') "
                + "before the first cutout or backdrop.";
            return new LookAsset { Success = false, Failure = ImageGenerationFailure.InvalidRequest, Error = none, Refusal = none };
        }

        style = style.Trim();
        var reason = style.Length > MaxLookCharacters
                ? $"the look is {style.Length} characters and at most {MaxLookCharacters} are taken. Say how things are drawn - "
                    + "the medium, line, edges and palette - in a phrase; what each picture shows belongs to its own call."
            : (NamedGround(style) ?? NamedSupport(style)) is { } word
                ? $"the look names '{word}', and a look says how things are drawn, not what they sit on: shown a support, the "
                    + "model drew every cutout on a card of it, and a card does not key out. Name the medium alone; lay the "
                    + "film's paper or ground down as a material."
            : NamedSource(style) is { } source
                ? $"the look names '{source}' as its source. Describe the qualities you want - the medium, the line, the "
                    + "edges, the palette - in your own words; the film's look is its own, never an imitation of someone's work."
            : null;
        if (reason is not null)
        {
            RequisitionScope.Record(new RequisitionRecord(
                "look", style, Success: false, Failure: nameof(ImageGenerationFailure.InvalidRequest),
                Reason: reason, Model: null, FromCache: false, Refused: true));
            RecordBudgetState();
            return new LookAsset { Success = false, Failure = ImageGenerationFailure.InvalidRequest, Error = reason, Refusal = reason, Style = style };
        }

        var generated = await Acquire(LookSheetPrompt(style), generator?.Model ?? ImageGenerator.DefaultModel, "1:1", null, "look", style);
        if (!generated.Success)
            return new LookAsset { Success = false, Failure = generated.Failure, Error = generated.Error, Style = style };

        string[] palette;
        using (var decoded = SKBitmap.Decode(generated.ImageBytes))
        {
            if (decoded is null)
                return new LookAsset { Success = false, Failure = ImageGenerationFailure.NoImageReturned, Error = "The style sheet decoded to nothing.", Style = style };
            palette = PlateAnalysis.MeasureSwatches(decoded).Palette;
        }

        var previous = await HeldLook();
        look = (generated.Hash, style);
        lookSheet = generated.ImageBytes;
        lookPalette = palette;
        SaveLook();

        string[] warnings = previous is { } was && was.Id != generated.Hash
            ? [$"This replaces the look '{was.Style}'. What was made under it keeps that look: requisition again anything that should change."]
            : [];
        return Described(generated.Hash, style, generated.ImageBytes, ProvenanceOf(generated, null), warnings);
    }

    /// <summary>Lifts the project's look, so later requisitions are drawn as their own calls say. True when there was one.</summary>
    public bool ClearLook()
    {
        var had = HeldLookSync() is not null;
        (look, lookSheet, lookPalette, lookRead) = (null, null, null, true);
        if (lookFile is not null && File.Exists(lookFile)) File.Delete(lookFile);
        return had;
    }

    /// <summary>The look a requisition should apply: none when the call opted out, or when the project has none.</summary>
    async Task<(string Id, string Style, byte[]? Sheet)?> LookFor(bool wanted) => wanted ? await HeldLook() : null;

    /// <summary>The look in force, read from the project the first time, with its sheet from the cache when it is still there.</summary>
    async Task<(string Id, string Style, byte[]? Sheet)?> HeldLook()
    {
        if (HeldLookSync() is not { } held) return null;
        lookSheet ??= (await cache.Get(held.Id))?.ImageBytes is { Length: > 0 } bytes ? bytes : null;
        if (lookPalette is null && lookSheet is not null)
        {
            // A look saved before its palette was measured: read it now, once, while the sheet is still in the cache.
            using var decoded = SKBitmap.Decode(lookSheet);
            if (decoded is not null)
            {
                lookPalette = PlateAnalysis.MeasureSwatches(decoded).Palette;
                SaveLook();
            }
        }
        return (held.Id, held.Style, lookSheet);
    }

    (string Id, string Style)? HeldLookSync()
    {
        if (lookRead) return look;
        lookRead = true;
        try
        {
            if (lookFile is not null && File.Exists(lookFile)
                && JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(lookFile)) is { } saved
                && saved.TryGetValue("id", out var id) && saved.TryGetValue("style", out var style)
                && !string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(style))
            {
                look = (id, style);
                lookPalette = saved.TryGetValue("palette", out var palette)
                    ? palette.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : null;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A look that cannot be read is no look, said loudly: the next cutout is drawn as its own call says.
            Warn("Could not read the project's look from {File}: {Message}", lookFile!, ex.Message);
        }
        return look;
    }

    void SaveLook()
    {
        lookRead = true;
        if (lookFile is null || look is not { } held) return;
        Directory.CreateDirectory(Path.GetDirectoryName(lookFile)!);
        var saved = new Dictionary<string, string> { ["id"] = held.Id, ["style"] = held.Style };
        if (lookPalette is not null) saved["palette"] = string.Join(",", lookPalette);
        File.WriteAllText(lookFile, JsonSerializer.Serialize(saved));
    }

    LookAsset Described(string id, string style, byte[]? sheet, Provenance? provenance, string[] warnings)
    {
        using var decoded = sheet is null ? null : SKBitmap.Decode(sheet);
        using var shown = decoded is null ? null : PlateAnalysis.Resize(decoded, 512);

        // Measured again while the sheet is here, for what the measurement has to say; the saved colours when it is not.
        var palette = decoded is not null
            ? PlateAnalysis.MeasureSwatches(decoded)
            : PlateAnalysis.Palette((lookPalette ?? []).Select(h => SKColor.TryParse(h, out var c) ? c : (SKColor?)null).OfType<SKColor>(), []);
        return new LookAsset
        {
            Success = true,
            Id = id,
            Style = style,
            Bytes = shown is null ? [] : PlateAnalysis.Encode(shown, "webp", 85),
            Width = shown?.Width ?? 0,
            Height = shown?.Height ?? 0,
            Palette = palette.Palette,
            Neutrals = palette.Neutrals,
            Accents = palette.Accents,
            Provenance = provenance,
            Warnings = [.. warnings, .. palette.Warnings, .. sheet is null ? [LookSheetMissing] : Array.Empty<string>()],
        };
    }

    /// <summary>Said when the sheet has left the cache: the words still apply, the picture of them cannot be shown.</summary>
    const string LookSheetMissing = "The look's style sheet is no longer in the asset cache, so requisitions get its words "
        + "without its picture and will agree less. Call Assets.look with the same words to draw it again.";

    /// <summary>The style sheet's prompt: how form, light and the palette are drawn, with nothing in it to copy.</summary>
    /// <remarks>The wording the 2026-12-05 probe settled on; a sheet asked for as a page came back as one, and was copied.</remarks>
    static string LookSheetPrompt(string style) =>
        $"A style sheet for an illustrated film, drawn as {style}: three plain geometric solids - a sphere, a cube and a "
        + "cylinder - in a row, showing how form, light and shadow are drawn, and below them a row of five round colour "
        + "swatches giving the whole palette. Nothing sits on paper or a card: every mark is on the background. "
        + GroundSentence("magenta", "#FF00FF");

    /// <summary>What the model is told the sheet is for; <paramref name="last"/> when other images come before it.</summary>
    static string LookSentence(bool last) =>
        $"{(last ? "The last attached image" : "The attached image")} is this film's style sheet. Take ONLY how things are "
        + "drawn from it: the medium, line, texture, edges and colour palette. Do not copy its solids, its swatches or its layout. ";

    /// <summary>A cutout under a look is the subject alone: the sheet and the medium both pull toward a card behind it.</summary>
    const string AloneSentence = "The subject alone, with no paper, card, page or backing behind it. ";

    /// <summary>The flat keyed ground a cutout or a style sheet is drawn on.</summary>
    static string GroundSentence(string name, string hex) =>
        $"Flat, perfectly uniform pure {name} ({hex}) background filling everything around the "
        + "subject. No cast shadow, no ground plane, no horizon, no vignette, no text, no labels, "
        + "no numbers, no frame, no border, no panel divisions.";

    /// <summary>The support a look puts things on - <c>on cream dotted paper</c>, <c>on canvas</c> - or null.</summary>
    /// <remarks>
    /// Only after <i>on</i>: <c>cut-paper edges</c> is how an edge is drawn, and is a medium. <c>on cream dotted paper</c>
    /// is what it sits on, and in the 2026-12-05 probe every cutout drawn in those words came back on a card of it.
    /// </remarks>
    internal static string? NamedSupport(string style) => SupportPhrase().Match(style) is { Success: true } m ? m.Value.Trim() : null;

    [GeneratedRegex(@"(?i)\bon\s+(?:[\p{L}-]+\s+){0,3}?(?:paper|card|cardboard|board|canvas|parchment|newsprint|vellum)\b")]
    private static partial Regex SupportPhrase();

    /// <summary>The name a look borrows its manner from - <c>in the style of …</c>, <c>inspired by …</c> - or null.</summary>
    internal static string? NamedSource(string style) => SourcePhrase().Match(style) is { Success: true } m ? m.Groups["name"].Value : null;

    [GeneratedRegex(@"(?i:\b(?:in\s+the\s+(?:style|manner)\s+of|style\s+of|inspired\s+by|after\s+the\s+manner\s+of|[aà]\s+la)\s+(?:the\s+)?)(?<name>\p{Lu}[\p{L}'’.\-]*(?:\s+\p{Lu}[\p{L}'’.\-]*)*)")]
    private static partial Regex SourcePhrase();
    #endregion
}

/// <summary>The project's look: the words every requisition is drawn in, and the style sheet shown with them.</summary>
public sealed record LookAsset : RequisitionResult, IDataUriSource
{
    /// <summary>The words, as set.</summary>
    public string Style { get; init; } = string.Empty;

    /// <summary>The style sheet at 512, as WebP, to look at. Empty when it has left the cache.</summary>
    public byte[] Bytes { get; init; } = [];

    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>The sheet's swatches as lowercase <c>#rrggbb</c>, darkest first. Empty when none could be read.</summary>
    public string[] Palette { get; init; } = [];

    /// <summary>The palette's neutrals (Oklch chroma under 0.04): for structure, ground and line.</summary>
    public string[] Neutrals { get; init; } = [];

    /// <summary>The palette's colours: each kept for one meaning, and one lit thing at a time.</summary>
    public string[] Accents { get; init; } = [];

    /// <summary>What to know about this look, in words. Empty is the expected result.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public string ToDataUri() => Bytes.Length > 0 ? $"data:image/webp;base64,{Convert.ToBase64String(Bytes)}" : string.Empty;

    /// <inheritdoc/>
    public override Dictionary<string, object?> ToJSON(string? key = null)
    {
        var json = base.ToJSON(key);
        json["style"] = Style;
        json["byteLength"] = Bytes.Length;
        json["width"] = Width;
        json["height"] = Height;
        json["palette"] = Palette;
        json["neutrals"] = Neutrals;
        json["accents"] = Accents;
        json["warnings"] = Warnings.ToArray();
        return json;
    }
}
