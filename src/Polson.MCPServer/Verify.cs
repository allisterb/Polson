namespace Polson.MCPServer;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using Polson.Animation;
using Polson.Drawing.Skia;
using Polson.Drawing.Svg;
using Polson.ExtendedMind.DocumentProcessing;
using Polson.ExtendedMind.ParallelSearch;
using Polson.ExtendedMind.Photos;
using SkiaSharp;
using Svg;

/// <summary>
/// Checks a finished piece against what it set and where that came from: <c>Verify.film(comp, video)</c> for a film,
/// <c>Verify.image(canvas)</c> for a still.
/// </summary>
/// <remarks>
/// <para>
/// <b>Three things, and only one is a model's.</b> What the piece shows is read from the piece itself — every text a
/// composition sets and the seconds it is on screen (<c>comp.texts()</c>), or every line a canvas or paper drew and where.
/// Where each came from is looked up mechanically — the brief, the pages of the project's documents, the session's Qloo
/// answers and research, or a figure the script says it computed. Only the reading is a model's: Nemotron transcribes the
/// encoded film or the rendered image, and the transcription is compared with the ground truth. A text set but not read
/// is <b>missed</b> — usually too brief or too small; a reading of something never set is a <b>stray</b>, either the
/// watcher misreading or a real fault in the piece (a half-drawn figure, a frame of the wrong scene, a label painted over).
/// </para>
/// <para>
/// <b>A stray is not reported until it has been looked at.</b> The watcher misread $974M as $744M on a report film, and
/// the frame showed $974M. So each stray's frame (or, on a still, a crop around the line it resembles) is saved, and the
/// stray stays <i>pending</i> until the agent has looked and called it with <c>Verify.stray(n, 'misread' | 'real')</c>.
/// The studio shows a stray only then.
/// </para>
/// <para>
/// Exposed to the JavaScript sandbox. Members follow .NET naming here; Jint resolves the JS camelCase spelling onto them,
/// so a script calling <c>Verify.film(...)</c> reaches <c>Film(...)</c>.
/// </para>
/// </remarks>
public sealed partial class VerifyToolkit
{
    #region Constructors
    /// <param name="video">The watcher; unconfigured, a check answers why.</param>
    /// <param name="projectRoot">Where the piece, the brief and the documents are; nothing outside it is read or written.</param>
    /// <param name="session">Holds the Qloo answers and research this session fetched, and the latest check for <see cref="Stray"/>.</param>
    /// <param name="record">Records <c>film.verify</c> / <c>image.verify</c> and their strays for the studio's Verification view.</param>
    /// <param name="facts">Checks the <c>sources</c> option's stated facts on the web; null and they are recorded as unchecked.</param>
    public VerifyToolkit(VideoReader? video, string? projectRoot, SessionContext? session,
        Action<string, IReadOnlyDictionary<string, object?>>? record = null, FactChecker? facts = null, string? execution = null,
        PhotoToolkit? photos = null)
    {
        this.photos = photos;
        this.execution = execution;
        this.video = video;
        this.projectRoot = projectRoot;
        this.session = session;
        this.record = record;
        this.facts = facts;
    }
    #endregion

    #region Methods
    /// <summary>
    /// The film checked against what it set and where that came from: <c>{ ok, passed, items, strays, counts, summary }</c>,
    /// or <c>{ ok: false, failureName, error, remedy }</c> when the watcher could not watch (<c>Pending</c>: run it again
    /// unchanged). <paramref name="options"/>: <c>{ computed?: { 'text as set': 'its working' } }</c> for figures the script
    /// computed from sourced ones; <c>{ sources?: { 'text as set': { about, claim } } }</c> for a fact no document holds,
    /// checked on the web.
    /// </summary>
    public async Task<Dictionary<string, object?>> Film(MotionComposition comp, string videoPath, object? options = null)
    {
        ArgumentNullException.ThrowIfNull(comp);
        if (string.IsNullOrWhiteSpace(videoPath)) throw new ArgumentException("Verify.film needs the encoded film: Verify.film(comp, 'output.mp4').");
        var (computed, _, ignored, scale, stated) = Options(options, "Verify.film", allowName: false);
        if (video is null || !video.IsAvailable)
            return Failed("NotConfigured", "No reader is configured, so nothing can watch the film.", NoReader);

        var full = ProjectPath.Resolve(projectRoot, videoPath, "video", "Read");
        if (!File.Exists(full)) throw new FileNotFoundException($"Verify.film: '{videoPath}' is not in the project. Encode it first.", full);
        var (frameSize, length) = Measure(videoPath, full);

        // A film over the watcher's limit is watched as a smaller copy. becool2's grainy 1080 master was 65 MB, and the agent
        // made a 634 × 356 copy by hand after two refusals (2026-10-25). Strays' frames are still cut from the film itself.
        var watched = videoPath;
        long? over = null;
        var limit = video.MaxClipBytes;
        if (new FileInfo(full).Length is var size && size > limit)
        {
            watched = $"artifacts/verify/{Path.GetFileNameWithoutExtension(full)}-watch.mp4";
            // A copy newer than its film is reused, as Video.ask's is. x264 does not encode the same bytes twice, and the read
            // is cached by its bytes: polsonpromo3 (2026-11-27) made a new copy on each of 40 calls, so every call started a
            // fresh read of its 182 s film, answered Pending, and finished into a cache no later call could hit.
            var copy = ProjectPath.Resolve(projectRoot, watched, "video", "Write");
            var current = File.Exists(copy) && File.GetLastWriteTimeUtc(copy) >= File.GetLastWriteTimeUtc(full)
                && new FileInfo(copy).Length <= limit;
            if (!current && FFmpeg.WatchCopy(full, comp.Duration, copy, WatchHeight, limit) is { } why)
                return Failed("TooLarge", $"{videoPath} is {Megabytes(size)} MB, over the watcher's {Megabytes(limit)} MB, "
                    + $"and no smaller copy could be made: {why}", "Encode a shorter film, or check it in parts encoded as separate files.");
            over = size;
        }

        var answer = await video.Ask(watched, Question(comp.Duration), new DocumentOptions { Schema = Schema(comp.Duration) });
        if (!answer.Success)
            return Failed(answer.FailureName, answer.Error, answer.FailureName == "Pending"
                ? "The watcher is still reading; it finishes into the cache. Run the same call again, unchanged."
                : answer.Remedy);

        // Compared as prepared (a LaTeX reading as its linear form, a split equation joined), shown as read.
        var parsed = FilmReadBack.ParseReading(answer.Text);
        var prepared = MathReading.Prepare([.. parsed.Select(r => r.Text)]);
        var read = prepared.Select(p => new FilmReadBack.Reading(p.Compare, parsed[p.First].From, parsed[p.Last].To)).ToArray();
        var rawOf = prepared.GroupBy(p => p.Compare).ToDictionary(g => g.Key, g => g.First().Raw);
        string? Raw(string? compared) => compared is null ? null : rawOf.GetValueOrDefault(compared, compared);
        var texts = comp.Texts().OfType<Dictionary<string, object?>>().ToArray();
        var expected = texts
            .Select(t => new FilmReadBack.Shown((string)t["text"]!, t["from"] as double?, t["to"] as double?, t["seconds"] as double? ?? 0,
                [.. ((object?[])t["intervals"]!).OfType<double[]>()]))
            .ToArray();
        var sources = new FilmSources(projectRoot, session, Photos);
        // Read in the unit the texts best match, should the watcher have answered in another (see Question).
        var timeScale = FilmReadBack.TimeScale(expected, read, comp.Duration);
        if (timeScale != 1)
            read = [.. read.Select(r => r with { From = r.From * timeScale, To = r.To * timeScale })];
        // And moved back where its times jump partway through (see Realign).
        (read, var shifts) = FilmReadBack.Realign(expected, read, comp.Duration);
        var match = FilmReadBack.Match(expected, read);
        // A counting number caught mid-count is on the film, though not a claim. The watcher samples frames of its own, so it
        // reads values no frame of ours drew exactly ($380M and $924M on a count to $974M, 2026-10-23): a reading counts as
        // mid-count when it is one figure, written in the number's format, in its range, while it counted.
        var counting = comp.Counting();
        bool MidCount(FilmReadBack.Reading r) =>
            FilmReadBack.MatchFigures(r.Text) is [var figure]
            && double.TryParse(figure, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && counting.Any(c => c.Covers(value, r.From, FilmReadBack.Slack)
                && FilmReadBack.Normal(FilmReadBack.Canon(c.Format.Format(value))) == FilmReadBack.Normal(FilmReadBack.Canon(r.Text)));
        // A citation (`desc: 'source…'`) is where a figure came from, not a claim on screen, and is set at footnote size: the
        // watcher misreads small type ("2026" as "2025"), and a page number read wrong is the watcher's error, not the
        // film's. So it is neither graded nor raised as a stray; the figures it cites are checked as themselves.
        var citations = texts.Select(t => t.GetValueOrDefault("desc") is string d && d.TrimStart().StartsWith("source", StringComparison.OrdinalIgnoreCase)).ToArray();
        var cited = expected.Where((_, i) => citations[i]).Select(e => e.Text).ToHashSet();
        match = match with { Strays = [.. match.Strays.Where(s => !MidCount(s.Reading) && !(s.Near is { } near && cited.Contains(near)))] };

        var items = expected.Select((e, i) =>
        {
            // An axis label comp.axes drew is a ruler, not a claim: sourced as a scale without being declared.
            var source = citations[i] ? (Kind: "citation", Detail: (string?)"source line")
                : texts[i].GetValueOrDefault("kind") as string is "tick" or "axis" ? (Kind: "scale", Detail: (string?)"axis label")
                : sources.Classify(e.Text, computed, scale);
            var seen = match.Seen[i];
            return new Dictionary<string, object?>
            {
                ["text"] = e.Text,
                ["from"] = e.From,
                ["to"] = e.To,
                ["seconds"] = e.Seconds,
                ["source"] = source.Kind,
                ["detail"] = source.Detail,
                ["seen"] = seen is not null,
                ["readAs"] = Raw(seen?.Text),
                ["readAt"] = seen?.From,
                ["status"] = e.From is null ? "never shown" : citations[i] ? "citation" : seen is not null ? "seen"
                    : FilmReadBack.Symbol(e.Text) ? "symbol"
                    : FilmReadBack.Unreadable(e.Text, Nemotron) ? "unchecked" : "missed",
            };
        }).ToArray();

        var strays = match.Strays.Select((s, i) =>
        {
            var at = Math.Clamp((s.Reading.From ?? 0) + 0.25, 0, comp.Duration);
            // Named for the film: becool3 checked films B then C, and C's `stray-1.png` overwrote B's before it was looked at.
            var frame = $"artifacts/verify/{Path.GetFileNameWithoutExtension(full)}-stray-{i + 1}.png";
            var error = FFmpeg.Frame(full, at, ProjectPath.Resolve(projectRoot, frame, "frame", "Write"));
            return new ReadBackStray(i + 1, Raw(s.Reading.Text)!, s.Reading.From, error is null ? frame : null, error, s.Near,
                FilmReadBack.Unreadable(s.Reading.Text, Nemotron) ? "unreadable script" : s.Kind);
        }).ToList();

        await Attest(items, stated, t => sources.Wholly(t, computed, scale));
        var check = Hold(new FilmCheck(videoPath, comp.Duration, items, strays, answer.Provenance?.Model, answer.Provenance?.Endpoint)
            { Hash = Hash(full), Ignored = ignored, UnreadableScripts = Scripts, TimeScale = timeScale, Shifts = shifts,
              ReadTo = read.Select(r => r.To ?? r.From).Max(), Watched = over is null ? null : watched, FilmBytes = over, Limit = limit, Size = frameSize, Length = length });
        // Measured, so recorded as checks of their own: the read-back's verdict is about the film's text.
        if (frameSize is { Width: > 0 } s)
            record?.Invoke("check", new Dictionary<string, object?>
            {
                ["claim"] = SizeClaim(videoPath), ["passed"] = s.Fits, ["by"] = "verify",
                ["detail"] = $"{s.Width} × {s.Height} px; the brief asks for {string.Join(" or ", s.Asked)}.",
            });
        if (length is { Error: null } l)
            record?.Invoke("check", new Dictionary<string, object?>
            {
                ["claim"] = LengthClaim(videoPath), ["passed"] = l.Fits, ["by"] = "verify",
                ["detail"] = $"{l.Seconds:0.#} s; the brief asks for {l.Said}.",
            });
        if (AskedRoom(projectRoot) is not null) FilmLegibility(comp, videoPath);
        return check;
    }

    /// <summary>
    /// Whether every line is large enough where the piece is read: <c>{ passed, measure, rule, room, smallest, small,
    /// exempt, summary }</c>, recorded as its own check. <paramref name="source"/> is a film's composition, or a canvas, its
    /// context or a paper; <paramref name="options"/> is <c>{ name? }</c>, what the check calls the piece.
    /// <list type="bullet">
    /// <item>A film, and a still 1920 × 1080 (a projected slide), are held to the room the brief's <c>- Shown on:</c> line
    /// names: the 2010 ADA Standards' Table 703.5.5 in capital height, for a picture that wide. A film's texts are measured
    /// on the frame at the largest each is held (<c>comp.texts()</c>' <c>cap</c>).</item>
    /// <item>A phone screen (1080 × 1920) and an A4 or Letter page at 300 dpi are held to their floors in type size: 34 px
    /// and 38 px, every line.</item>
    /// </list>
    /// A line is the teacher's and exempt from the room rule when a film text's <c>desc</c> begins <c>'source'</c> or
    /// <c>'small print'</c>, or a paper's element carries <c>data-print-exempt="legibility"</c>. Anything else — a still of
    /// another size, or no room in the brief — is not measured, and <c>passed</c> is null.
    /// </summary>
    /// <remarks>
    /// set_notation_review (2026-12-04) wrote this check itself as <c>smallest.px &gt;= minCapPx || true</c>, and recorded a
    /// pass over a 21 px line against the 62 px the room asks; its direction.md claimed 90 px type. So the measuring and the
    /// verdict are the check's: <c>Stage.check</c> refuses the claim.
    /// </remarks>
    public Dictionary<string, object?> Legibility(object source, object? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var film = source is MotionComposition;
        var o = JsInterop.AsDict(options);
        var name = film ? "the film" : "image";
        if (o is not null)
            foreach (var key in o.Keys.Cast<object>().Select(k => k.ToString()!))
                name = key == "name" ? o[key]?.ToString()?.Trim() is { Length: > 0 } n ? n : name
                    : throw new ArgumentException($"Verify.legibility's options are {{ name }}; '{key}' is not one.");
        if (source is MotionComposition comp) return FilmLegibility(comp, name);
        if (source is not (SkiaCanvas or CanvasRenderingContext2D or SnapPaper))
            throw new ArgumentException("Verify.legibility measures a film's composition, or a still's canvas, its context or its paper, after everything is drawn.");
        return StillLegibility(Still.Of(source), name);
    }

    /// <summary>A film against the brief's room, recorded; unmeasured with no room.</summary>
    private Dictionary<string, object?> FilmLegibility(MotionComposition comp, string name)
    {
        if (AskedRoom(projectRoot) is not { } room) return Unmeasured(NoRoom);
        var shown = comp.Texts().OfType<Dictionary<string, object?>>().Where(t => t["from"] is not null && t["cap"] is double);
        static bool Exempt(Dictionary<string, object?> t) => t["desc"] is string d
            && (d.TrimStart().StartsWith("source", StringComparison.OrdinalIgnoreCase) || d.TrimStart().StartsWith("small print", StringComparison.OrdinalIgnoreCase));
        return Judged(name, [.. shown.Select(t => ((string)t["text"]!, (double)t["cap"]!, Exempt(t)))], RoomRule(room, comp.Width), "cap",
            RoomWords(room, comp.Width), room, "Set them larger, or move words to the voice and split the scene; never shrink below the rule.");
    }

    /// <summary>A still against the rule for its size, recorded; unmeasured for a size with none, or a slide with no room.</summary>
    private Dictionary<string, object?> StillLegibility(Still still, string name)
    {
        var page = SKRect.Create(0, 0, still.Width, still.Height);
        var on = still.Lines.Where(l => l.Box.IntersectsWith(page) && FilmReadBack.Normal(l.Text).Length > 0).ToArray();
        var floor = StillFloor(still.Width, still.Height);
        if (floor is { } f)
            return Judged(name, [.. on.Select(l => (l.Text, (double)l.Size, false))], f.Px, "size",
                $"the {f.Px:0} px floor of type for {f.What}, {still.Width} px wide", null,
                "Set them larger; a size that cannot hold its words splits the panel or moves words to the teacher's notes, never shrinks the type.");
        if ((still.Width, still.Height) != Projected) return Unmeasured($"No rule is set for a still {still.Width} × {still.Height}: "
            + "the floors are for phone screens (1080 × 1920) and A4 or Letter pages at 300 dpi, and the room is for a projected slide (1920 × 1080).");
        if (AskedRoom(projectRoot) is not { } room) return Unmeasured(NoRoom);
        return Judged(name, [.. on.Select(l => (l.Text, (double)(l.Cap ?? l.Size * 0.7f), l.Exempt))], RoomRule(room, still.Width), "cap",
            RoomWords(room, still.Width), room, "Set them larger; a projected panel holds a few words and a picture, and the handout carries the rest.");
    }

    /// <summary>A phone screen's and a 300-dpi page's floor of type size, in that size's own pixels; null for any other size.</summary>
    internal static (double Px, string What)? StillFloor(int width, int height) => (width, height) switch
    {
        (1080, 1920) => (34, "a phone screen"),
        (2480, 3508) => (38, "an A4 page at 300 dpi"),
        (2550, 3300) => (38, "a Letter page at 300 dpi"),
        _ => null,
    };

    /// <summary>A projected slide's size: the one still the room rule applies to.</summary>
    private static readonly (int, int) Projected = (1920, 1080);

    private const string NoRoom = "The brief's \"Shown on\" line names no room (the piece is seen up close, or it does not say), so there is no back row to measure for.";

    /// <summary>16 mm of capital height to 6 ft, and 3.175 mm for each foot beyond; in pixels of a picture <paramref name="width"/> wide.</summary>
    private static double RoomRule((double ScreenM, double BackRowM, string Said) room, int width) =>
        (16 + Math.Max(0, room.BackRowM * 1000 / 304.8 - 6) * 3.175) * width / (room.ScreenM * 1000);

    private static string RoomWords((double ScreenM, double BackRowM, string Said) room, int width) =>
        $"{RoomRule(room, width):0} px of capital height, the rule at {room.BackRowM:0.#} m from a {room.ScreenM:0.#} m picture {width} px wide";

    /// <summary>Lines held to a rule, the verdict recorded as the check's own.</summary>
    /// <param name="measure"><c>'cap'</c> for capital height, <c>'size'</c> for type size.</param>
    private Dictionary<string, object?> Judged(string name, (string Text, double Px, bool Exempt)[] lines, double rule, string measure,
        string where, (double ScreenM, double BackRowM, string Said)? room, string advice)
    {
        var read = lines.Where(l => !l.Exempt).ToArray();
        var exempt = lines.Where(l => l.Exempt).Select(l => l.Text).Distinct().ToArray();
        // Half a pixel of slack: a line set exactly at the rule rounds either way.
        var small = read.Where(r => r.Px < rule - 0.5).GroupBy(r => r.Text).Select(g => g.MinBy(r => r.Px)).OrderBy(r => r.Px).ToArray();
        var smallest = read.Length == 0 ? default : read.MinBy(r => r.Px);
        var summary = read.Length == 0 ? $"No line to measure against {where}."
            : small.Length == 0 ? $"All {read.Length} lines reach {where}; the smallest is {smallest.Px:0} px (\"{Clip(smallest.Text)}\")."
            : $"{small.Length} of {read.Length} lines are below {where}: "
                + string.Join(", ", small.Take(MaxSmall).Select(s => $"\"{Clip(s.Text)}\" {s.Px:0} px")) + (small.Length > MaxSmall ? $", and {small.Length - MaxSmall} more" : "")
                + $". {advice}";
        if (exempt.Length > 0) summary += $" {exempt.Length} exempt as the teacher's (source lines, small print).";
        var passed = read.Length > 0 && small.Length == 0;
        record?.Invoke("check", new Dictionary<string, object?>
        {
            ["claim"] = LegibilityClaim(name), ["passed"] = passed, ["by"] = "verify", ["detail"] = summary,
        });
        return new()
        {
            ["passed"] = passed,
            ["measure"] = measure,
            ["rule"] = Math.Round(rule, 1),
            ["room"] = room is { } r ? new Dictionary<string, object?> { ["screen"] = r.ScreenM, ["backRow"] = r.BackRowM, ["said"] = r.Said } : null,
            ["smallest"] = read.Length == 0 ? null : new Dictionary<string, object?> { ["text"] = smallest.Text, [measure] = Math.Round(smallest.Px, 1) },
            ["small"] = small.Select(s => (object?)new Dictionary<string, object?> { ["text"] = s.Text, [measure] = Math.Round(s.Px, 1) }).ToArray(),
            ["exempt"] = exempt,
            ["summary"] = summary,
        };

        static string Clip(string s) => s.Length <= 40 ? s : s[..39] + "…";
    }

    /// <summary>Nothing to measure: <c>passed</c> null, and nothing recorded.</summary>
    private static Dictionary<string, object?> Unmeasured(string why) => new()
    {
        ["passed"] = null, ["measure"] = null, ["rule"] = null, ["room"] = null, ["smallest"] = null,
        ["small"] = Array.Empty<object?>(), ["exempt"] = Array.Empty<string>(), ["summary"] = why,
    };

    /// <summary>The name in <c>data-print-exempt</c> that excuses a paper's line from the room rule: the teacher's source line.</summary>
    internal const string LegibilityExemption = "legibility";

    /// <summary>The lines a failing legibility check names before it counts the rest.</summary>
    private const int MaxSmall = 8;

    /// <summary>
    /// The room the brief's <c>- Shown on:</c> line names — <c>Classroom: 2.5 m screen, back row 8 m</c>, as the composer
    /// writes it — as the picture's width and the back row's distance in metres; null for none, or for <c>Up close</c>.
    /// </summary>
    internal static (double ScreenM, double BackRowM, string Said)? AskedRoom(string? projectRoot)
    {
        var brief = projectRoot is null ? null : Path.Combine(projectRoot, "brief.md");
        if (brief is null || !File.Exists(brief)) return null;
        var line = File.ReadLines(brief).FirstOrDefault(l => l.TrimStart().StartsWith("- Shown on:", StringComparison.OrdinalIgnoreCase));
        if (line is null || ShownOnRoom().Match(line) is not { Success: true } m) return null;
        var (screen, back) = (double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
        return screen > 0 && back > 0 ? (screen, back, line.Trim()["- Shown on:".Length..].Trim()) : null;
    }

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*m\s+screen\b.*?\bback\s+row\s+(\d+(?:\.\d+)?)\s*m\b", RegexOptions.IgnoreCase)]
    private static partial Regex ShownOnRoom();

    /// <summary>
    /// A still checked the same way: every line of text <paramref name="source"/> drew (a canvas, its context, or a paper),
    /// where each came from, and whether a reader of the rendered image read it as set. The image read is the source's
    /// pixels now, saved as <c>artifacts/verify/&lt;name&gt;.png</c>; so check the piece as delivered, after everything is
    /// drawn. <paramref name="options"/>: <c>{ computed?, sources?, name? }</c>, <c>name</c> defaulting to <c>'image'</c>.
    /// </summary>
    public async Task<Dictionary<string, object?>> Image(object source, object? options = null)
    {
        var (computed, name, ignored, scale, stated) = Options(options, "Verify.image", allowName: true);
        var still = Still.Of(source);
        if (video is null || !video.IsAvailable)
            return Failed("NotConfigured", "No reader is configured, so nothing can read the image.", NoReader);

        var imagePath = $"artifacts/verify/{name}.png";
        var full = ProjectPath.Resolve(projectRoot, imagePath, "image", "Write");
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        using (var bitmap = still.Flattened())
        using (var data = bitmap.Encode(SKEncodedImageFormat.Png, 100))
            File.WriteAllBytes(full, data.ToArray());

        var answer = await video.Ask(imagePath, ImageQuestion, new DocumentOptions { Schema = ImageSchema, MimeType = "image/png" });
        if (!answer.Success)
        {
            var pending = answer.FailureName == "Pending";
            if (pending && execution is not null) session?.PendingStills.Add((execution, still.Width, still.Height));
            return Failed(answer.FailureName, answer.Error, pending
                ? "The reader is still reading; it finishes into the cache. Run the same script again, unchanged."
                : answer.Remedy);
        }

        // Compared as prepared (a LaTeX reading as its linear form), shown as read.
        var prepared = MathReading.Prepare([.. FilmReadBack.ParseReading(answer.Text).Select(r => r.Text)]);
        var read = prepared.Select(p => p.Compare).ToArray();
        var rawOf = prepared.GroupBy(p => p.Compare).ToDictionary(g => g.Key, g => g.First().Raw);
        string? Raw(string? compared) => compared is null ? null : rawOf.GetValueOrDefault(compared, compared);
        var page = SKRect.Create(0, 0, still.Width, still.Height);
        var lines = still.Lines.Where(l => FilmReadBack.Normal(l.Text).Length > 0).ToArray();
        var shown = lines.GroupBy(l => FilmReadBack.Normal(l.Text))
            .Select(g => (Text: g.First().Text.Trim(), Lines: g.ToArray(), On: g.Where(l => l.Box.IntersectsWith(page)).ToArray()))
            .ToArray();
        var onCanvas = shown.Where(s => s.On.Length > 0).ToArray();
        var match = ImageReadBack.Match([.. onCanvas.Select(s => s.Text)], read);
        var seenOf = onCanvas.Select((s, i) => (s.Text, Seen: match.Seen[i], Closest: match.Closest[i])).ToDictionary(x => x.Text);
        var sources = new FilmSources(projectRoot, session, Photos);

        var items = shown.Select(s =>
        {
            var src = sources.Classify(s.Text, computed, scale);
            var at = s.On.FirstOrDefault() ?? s.Lines[0];
            var (_, seen, closest) = seenOf.GetValueOrDefault(s.Text);
            return new Dictionary<string, object?>
            {
                ["text"] = s.Text,
                ["count"] = s.Lines.Length,
                ["box"] = Box(at.Box),
                ["boxes"] = s.On.Take(MaxBoxes).Select(l => (object?)Box(l.Box)).ToArray(),
                ["size"] = Math.Round(at.Size, 1),
                ["source"] = src.Kind,
                ["detail"] = src.Detail,
                ["seen"] = seen is not null,
                ["readAs"] = Raw(seen),
                ["closest"] = seen is null ? Raw(closest) : null,
                ["status"] = s.On.Length == 0 ? "off the canvas" : seen is not null ? "seen" : FilmReadBack.Symbol(s.Text) ? "symbol"
                    : FilmReadBack.Unreadable(s.Text, Nemotron) ? "unchecked" : "missed",
            };
        }).ToArray();

        using var pixels = SKBitmap.Decode(File.ReadAllBytes(full));
        var strays = match.Strays.Select((s, i) =>
        {
            // A crop around the line the reading resembles, where to look; otherwise the whole image is where.
            var near = onCanvas.Where(o => o.Text == s.Near).SelectMany(o => o.On).FirstOrDefault();
            var kind = FilmReadBack.Unreadable(s.Reading.Text, Nemotron) ? "unreadable script" : s.Kind;
            if (near is null) return new ReadBackStray(i + 1, Raw(s.Reading.Text)!, null, imagePath, null, s.Near, kind);
            var crop = $"artifacts/verify/{name}-stray-{i + 1}.png";
            var error = Crop(pixels, near.Box, ProjectPath.Resolve(projectRoot, crop, "crop", "Write"));
            return new ReadBackStray(i + 1, Raw(s.Reading.Text)!, null, error is null ? crop : imagePath, error, s.Near, kind);
        }).ToList();
        // A line the reader missed waits like a stray, with a crop of it: on a still nothing excuses a miss but the crop.
        // lessonstd1 (2026-12-02) passed with its step title missed, painted over by its own mask; under half missed passed.
        foreach (var (text, box) in items.Where(i => (string?)i["status"] == "missed" && !strays.Any(s => s.Near == (string?)i["text"]))
                     .Select(i => ((string)i["text"]!, onCanvas.First(o => o.Text == (string)i["text"]!).On[0].Box)).ToArray())
        {
            var n = strays.Count + 1;
            var crop = $"artifacts/verify/{name}-stray-{n}.png";
            var error = Crop(pixels, box, ProjectPath.Resolve(projectRoot, crop, "crop", "Write"));
            strays.Add(new ReadBackStray(n, Raw(seenOf[text].Closest) ?? "", null, error is null ? crop : imagePath, error, text, ReadBackStray.NotRead));
        }

        await Attest(items, stated, t => sources.Wholly(t, computed, scale));
        // A lesson graphic's sizes have floors, and its slide a room: measured with every read-back, as a film's are.
        if (ClientWords.IsLesson(projectRoot)) StillLegibility(still, name);
        return Hold(new ImageCheck(imagePath, still.Kind, still.Width, still.Height, items, strays, answer.Provenance?.Model, answer.Provenance?.Endpoint)
            { Hash = Hash(full), Ignored = ignored, UnreadableScripts = Scripts, Execution = execution });
    }

    /// <summary>
    /// A derivation checked step by step: each step equals the one before it, as <c>Equation.equivalent</c> decides.
    /// <c>{ ok, passed, name, steps, given, pairs, counts, summary }</c>; each pair is <c>{ from, to, a, b, verdict, detail,
    /// at, values, provided, approximate, read }</c>. <paramref name="steps"/> are LaTeX strings or <c>comp.equation</c>
    /// handles, in order. A leading <c>=</c>, and the <c>&amp;</c> of an aligned line, are dropped, so the lines of a
    /// derivation can be given as written. Two equations in a row are a step of a solution. An equation beside an
    /// expression, or with two <c>=</c>, is a chain and is checked as its sides: <c>steps</c> is then the chain compared,
    /// <c>given</c> the steps as given, and a pair with <c>from</c> equal to <c>to</c> is within a step. When the latest read-back read
    /// the steps, the steps as read are checked too (<c>read</c>), which does not change <c>passed</c>.
    /// <paramref name="options"/>: <c>{ name?, domain?, integers?, samples?, budget? }</c>, <c>budget</c> being the
    /// milliseconds for the whole derivation (15,000).
    /// </summary>
    public Dictionary<string, object?> Derivation(object steps, object? options = null)
    {
        var result = DerivationCheck(steps, options, readBack: true);
        record?.Invoke("derivation.verify", new Dictionary<string, object?>
        {
            ["name"] = result["name"], ["steps"] = result["steps"], ["pairs"] = result["pairs"], ["counts"] = result["counts"],
            ["passed"] = result["passed"],
        });
        record?.Invoke("check", new Dictionary<string, object?>
        {
            ["claim"] = DerivationClaim((string)result["name"]!), ["passed"] = result["passed"], ["detail"] = result["summary"], ["by"] = "verify",
        });
        return result;
    }
    /// <summary>
    /// A stray of the latest check settled after looking at its frame or crop: <paramref name="verdict"/> <c>'misread'</c>
    /// (it shows what the piece set; the reader misread it), <c>'real'</c> (it shows what was read: a fault in the piece) or
    /// <c>'pictured'</c> (lettering inside a photograph <c>Photo.of</c> delivered).
    /// Returns the check as it now stands. Refused in the script that ran the check: nothing has been looked at yet.
    /// </summary>
    public Dictionary<string, object?> Stray(int number, string verdict, string? note = null) =>
        Settle((session?.ReadBack ?? last) ?? throw new InvalidOperationException("Verify.stray: run Verify.film or Verify.image first; there is no check to settle."),
            number, verdict, note);

    /// <summary>
    /// A stray of one piece's latest check, whichever was checked last: <paramref name="piece"/> is the film as it was
    /// checked (<c>'artifacts/final_b.mp4'</c>, or <c>'final_b'</c>), or a still's <c>name</c>.
    /// </summary>
    public Dictionary<string, object?> Stray(string piece, int number, string verdict, string? note = null)
    {
        var held = session?.ReadBacks ?? checks;
        var key = Key(piece);
        var check = held.Values.FirstOrDefault(c => Key(c.Name) == key || c.Name.Equals(piece?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Verify.stray: '{piece}' has not been checked"
                + (held.Count == 0 ? "; run Verify.film or Verify.image first." : $". Checked: {string.Join(", ", held.Values.Select(c => $"'{c.Name}'"))}."));
        return Settle(check, number, verdict, note);
    }
    #endregion

    #region Internal methods
    /// <summary>A piece's name as <c>Verify.stray</c> matches it: its file name without the folder or extension, lower case.</summary>
    internal static string Key(string? name) => Path.GetFileNameWithoutExtension((name ?? "").Trim()).ToLowerInvariant();

    /// <summary>
    /// The derivation check itself, recorded by neither: <see cref="Derivation"/> records it, and a claim's check calls it
    /// from inside <see cref="Claim"/>'s sandbox, where the claim is what is recorded. <paramref name="readBack"/> checks
    /// the steps as the latest read-back read them too.
    /// </summary>
    internal Dictionary<string, object?> DerivationCheck(object steps, object? options, bool readBack)
    {
        var (name, check, budget) = DerivationOptions(options);
        var given = (steps as System.Collections.IEnumerable is { } e && steps is not string ? e.Cast<object?>() : [])
            .Select(s => s switch
            {
                string latex => latex,
                MotionEquation equation => equation.Latex,
                _ => throw new ArgumentException("Verify.derivation's steps are LaTeX strings or comp.equation handles."),
            }).Select(Step).ToArray();
        if (given.Length is < 2 or > MaxSteps)
            throw new ArgumentException($"Verify.derivation needs 2 to {MaxSteps} steps, in order; it was given {given.Length}.");

        // The steps as the latest read-back read them, matched by linear form: read as set, or — misread, and so not seen —
        // the reading closest to it on a still, or the stray recorded beside it on a film.
        var linear = given.Select(s => EquationLayout.LinearFromLatex(s) ?? s).ToArray();
        var latest = readBack ? session?.ReadBack ?? last : null;
        var read = linear.Select(l =>
        {
            var item = latest?.ItemList.FirstOrDefault(i => (string?)i["text"] == l);
            var reading = item?["readAs"] as string ?? item?.GetValueOrDefault("closest") as string
                ?? latest?.Strays.FirstOrDefault(s => s.Near == l)?.Read;
            return reading is null ? null : Step(MathReading.Unwrap(reading));
        }).ToArray();

        // A step that is an equation beside one that is an expression is a chain, `∫₀² x² dx = [x³/3]₀²` then `2³/3 − 0³/3`,
        // and is checked as its sides: each side against the next, so the equation's own claim is checked as well as the
        // continuation. ftcexplainer1's plan wrote one (2026-10-23) and was told an equation and an expression do not compare.
        // A step with two `=` is a chain on its own. Equations among equations stay steps of a solution.
        var sides = given.Select(Sides).ToArray();
        bool Split(int i) => sides[i].Length > 2
            || sides[i].Length == 2 && (i > 0 && sides[i - 1].Length == 1 || i + 1 < given.Length && sides[i + 1].Length == 1);
        var chain = given.SelectMany((s, i) => Split(i) ? sides[i].Select(p => (Latex: p, Step: i)) : [(Latex: s, Step: i)]).ToArray();
        var readChain = given.SelectMany((_, i) => !Split(i) ? [read[i]]
            : read[i] is { } r && Sides(r) is var rs && rs.Length == sides[i].Length ? rs.Select(x => (string?)x)
            : Enumerable.Repeat((string?)null, sides[i].Length)).ToArray();

        var perPair = Math.Clamp(budget / (chain.Length - 1), MinPairMs, EquationCheck.DefaultBudgetMs);
        var options1 = check with { BudgetMs = perPair };
        var pairs = Enumerable.Range(0, chain.Length - 1).Select(i =>
        {
            var v = EquationCheck.Check(chain[i].Latex, chain[i + 1].Latex, options1);
            var pair = Pair(v);
            pair["from"] = chain[i].Step + 1;
            pair["to"] = chain[i + 1].Step + 1;
            pair["read"] = readChain[i] is { } ra && readChain[i + 1] is { } rb ? Pair(EquationCheck.Check(ra, rb, options1)) : null;
            return pair;
        }).ToArray();
        var chained = chain.Select(c => EquationLayout.LinearFromLatex(c.Latex) ?? c.Latex).ToArray();

        var count = (string kind) => pairs.Count(p => (string?)p["verdict"] == kind);
        var failing = pairs.Where(p => (string?)p["verdict"] is not ("proved" or "agrees")).ToArray();
        var readWrong = pairs.Where(p => p["read"] is Dictionary<string, object?> r && (string?)r["verdict"] == "differs").ToArray();
        var summary = $"{given.Length} steps"
            + (chain.Length == given.Length ? "" : $", {chain.Length} expressions with each equation's sides apart")
            + $", {pairs.Length} checked: {count("proved")} proved, {count("agrees")} agree without proof"
            + (count("differs") == 0 ? "" : $", {count("differs")} differ")
            + (count("unsettled") == 0 ? "" : $", {count("unsettled")} unsettled")
            + (count("unread") == 0 ? "" : $", {count("unread")} unread") + "."
            + string.Concat(failing.Take(4).Select(p => $" {Label(p)} {p["verdict"]}: {p["detail"]}{At(p)}"))
            + (failing.Length == 0 ? "" : " Fix the step, or give the domain it holds on.")
            + (readWrong.Length == 0 ? "" : $" As the watcher read them, "
                + $"{string.Join(", ", readWrong.Select(Label))} differ: the reading, not the derivation, is wrong there; see the read-back's strays.");
        var counts = new Dictionary<string, object?>
        {
            ["proved"] = count("proved"), ["agrees"] = count("agrees"), ["differs"] = count("differs"),
            ["unsettled"] = count("unsettled"), ["unread"] = count("unread"),
        };
        var passed = failing.Length == 0;
        return new()
        {
            ["ok"] = true, ["passed"] = passed, ["name"] = name, ["steps"] = chained.Cast<object?>().ToArray(),
            ["given"] = linear.Cast<object?>().ToArray(), ["pairs"] = pairs.Cast<object?>().ToArray(), ["counts"] = counts,
            ["summary"] = summary,
        };

        static string Step(string latex) => AlignedLine().Replace(latex.Replace("&", ""), "").Trim();

        static string Label(Dictionary<string, object?> p) => Equals(p["from"], p["to"]) ? $"Step {p["from"]}'s sides" : $"Step {p["from"]} → {p["to"]}";

        static string At(Dictionary<string, object?> p) => p["at"] is Dictionary<string, object?> at && at.Count > 0
            ? $" (at {string.Join(", ", at.Select(kv => $"{kv.Key} = {kv.Value}"))})"
            : "";

        static Dictionary<string, object?> Pair(EquationCheck.Verdict v) => new()
        {
            ["a"] = v.A, ["b"] = v.B, ["verdict"] = v.Kind, ["detail"] = v.Detail, ["provided"] = v.Provided,
            ["approximate"] = v.Approximate,
            ["at"] = v.At is { Count: > 0 } at ? at.ToDictionary(p => p.Key, p => (object?)p.Value) : null,
            ["values"] = v.ValueA is { } x && v.ValueB is { } y ? new object?[] { Real(x), Real(y) } : null,
        };

        static object Real(System.Numerics.Complex c) => Math.Abs(c.Imaginary) < 1e-12 * Math.Max(1, c.Magnitude)
            ? Math.Round(c.Real, 12) : c.ToString(CultureInfo.InvariantCulture);
    }

    #endregion

    #region Private methods
    /// <summary>Settles one stray of <paramref name="check"/>: refused in the script that ran the check.</summary>
    private Dictionary<string, object?> Settle(ReadBackCheck check, int number, string verdict, string? note)
    {
        var others = (session?.ReadBacks ?? checks).Count > 1;
        var stray = check.Strays.FirstOrDefault(s => s.Number == number)
            ?? throw new ArgumentException($"Verify.stray: there is no stray {number} in '{check.Name}'; its check has {check.Strays.Count}."
                + (others ? " To settle another piece's, name it: Verify.stray('artifacts/final_b.mp4', n, 'misread')." : ""));
        if (madeHere.Contains(check))
            throw new InvalidOperationException($"Verify.stray: look at the {check.Evidence} first. A stray is settled in a later script than the check, "
                + $"after you have seen {stray.Frame ?? check.Name} (return Skia.Image.load('{stray.Frame ?? check.Name}') from a script to see it).");
        var v = verdict?.Trim().ToLowerInvariant();
        if (v is not ("misread" or "real" or "pictured"))
            throw new ArgumentException($"Verify.stray's verdict is 'misread' (the {check.Evidence} shows what the {check.Piece} set), 'real' (a fault "
                + $"in the {check.Piece}) or 'pictured' (lettering inside a photograph Photo.of delivered: a sign, a placard).");
        // A misreading clears the check, so it says what was seen: the note is how the director knows the frame was looked at.
        if (v is ("misread" or "pictured") && string.IsNullOrWhiteSpace(note))
            throw new ArgumentException($"Verify.stray: say what the {check.Evidence} shows. Verify.stray('{check.Name}', {number}, '{v}', "
                + (v == "misread" ? $"'the {check.Evidence} shows \"…\" as set'): a misreading" : "'the placard in the photograph of …'): lettering in a photograph")
                + " is settled by what you saw there.");
        // Only a photograph the studio delivered carries its own lettering; anything else drawn is the piece's, and answers for it.
        if (v == "pictured" && Photos?.Library.Any(p => p.Success) != true)
            throw new ArgumentException("Verify.stray: 'pictured' is lettering inside a photograph Photo.of delivered, and none was delivered in this "
                + "session. Text the piece drew is 'misread' or 'real'.");
        if (settledHere >= MaxSettlesPerScript)
            throw new InvalidOperationException($"Verify.stray: {MaxSettlesPerScript} strays settled in this script already. Look at each "
                + $"{check.Evidence} and settle a few a script, each with what it shows; settling them all in a loop is not looking. "
                + "If many share one cause, say so in direction.md, and settle each as you confirm it.");
        settledHere++;
        stray.Verdict = v;
        stray.Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        record?.Invoke($"{check.Piece}.stray", new Dictionary<string, object?>
        {
            [check.NameKey] = check.Name, ["n"] = number, ["read"] = stray.Read, ["at"] = stray.At, ["frame"] = stray.Frame,
            ["near"] = stray.Near, ["verdict"] = v, ["note"] = stray.Note,
        });
        var result = check.Result();
        RecordCheck(check, result);
        return result;
    }

    /// <summary>
    /// The check held for <see cref="Stray"/>, recorded, and returned as the script receives it. Checking the same bytes
    /// again keeps the verdicts already given to the same readings, so a re-render that changed nothing is not re-settled.
    /// </summary>
    private Dictionary<string, object?> Hold(ReadBackCheck check)
    {
        var held = session?.ReadBacks ?? checks;
        if (held.GetValueOrDefault(check.Name) is { } before && before.Hash == check.Hash && check.Hash is not null)
            foreach (var s in check.Strays)
                if (before.Strays.FirstOrDefault(b => b.Verdict is not null && b.Read == s.Read && b.Near == s.Near) is { } settled)
                    (s.Verdict, s.Note) = (settled.Verdict, settled.Note);
        held[check.Name] = check;
        if (session is not null) session.ReadBack = check;
        else last = check;
        madeHere.Add(check);
        record?.Invoke($"{check.Piece}.verify", check.Event());
        var result = check.Result();
        RecordCheck(check, result);
        return result;
    }

    /// <summary>
    /// The read-back's verdict as a judged <c>check</c>, recorded by the check itself — as it stands after the reading
    /// and after each stray is settled — so the record's verdict is the one the check reached, not one written for it.
    /// </summary>
    private void RecordCheck(ReadBackCheck check, Dictionary<string, object?> result) =>
        record?.Invoke("check", new Dictionary<string, object?>
        {
            ["claim"] = ReadBackClaim(check.Name), ["passed"] = result["passed"], ["detail"] = result["summary"], ["judged"] = true,
            ["by"] = "verify",
        });

    /// <summary>The claim a read-back records: reserved for <c>Verify</c>; <c>Stage.check</c> refuses it.</summary>
    internal static string ReadBackClaim(string name) => $"{ReadBackPrefix}{name}: every text has a source and was read as set";

    internal const string ReadBackPrefix = "Read-back of ";

    /// <summary>The claim a derivation check records: reserved for <c>Verify</c>; <c>Stage.check</c> refuses it.</summary>
    internal static string DerivationClaim(string name) => $"{DerivationPrefix}{name}: every step follows from the last";

    internal const string DerivationPrefix = "Derivation ";

    /// <summary>The claim a film's size check records: reserved for <c>Verify</c>; <c>Stage.check</c> refuses it.</summary>
    internal static string SizeClaim(string name) => $"{SizePrefix}{name}: one the brief asks for";

    internal const string SizePrefix = "Delivered size of ";

    /// <summary>The claim a film's length check records: reserved for <c>Verify</c>; <c>Stage.check</c> refuses it.</summary>
    internal static string LengthClaim(string name) => $"{LengthPrefix}{name}: the length the brief asks for";

    internal const string LengthPrefix = "Delivered length of ";

    /// <summary>The claim a legibility check records: reserved for <c>Verify</c>; <c>Stage.check</c> refuses it.</summary>
    internal static string LegibilityClaim(string name) => $"{LegibilityPrefix}{name}: every line is large enough where it is read";

    internal const string LegibilityPrefix = "Measured legibility of ";

    /// <summary>
    /// The film's frame size and length against the brief's <c>- Sizes:</c> and <c>- Duration:</c>, when it is a deliverable
    /// (<c>final*</c>, <c>output*</c>) and the brief names them; each null otherwise. Read from the encoded file, which is
    /// what is delivered.
    /// </summary>
    /// <remarks>
    /// lanternkeeperadk3 (2026-11-15) encoded both trailers at 1280 × 720 to a brief asking for 1920 × 1080, and both
    /// read-backs passed: they read text, and nothing compared the size, as <c>ExecuteScript</c> does for a still.
    /// polson_graphics_studio_promo_5 (2026-11-30) delivered 90 s films to a brief asking for 3 minutes, citing "attention
    /// span", and nothing compared the length either.
    /// </remarks>
    private (FilmFrameSize? Size, FilmLength? Length) Measure(string videoPath, string full)
    {
        var asked = DrawingMcpTools.AskedSizes(videoPath, projectRoot);
        var length = DrawingMcpTools.AskedLength(videoPath, projectRoot);
        if (asked is null && length is null) return (null, null);
        var names = asked is null ? [] : DrawingMcpTools.SizeNames(asked);
        (FilmFrameSize?, FilmLength?) Unread(string why) =>
            (asked is null ? null : new(0, 0, names, false, why), length is { } l ? new(0, l.Seconds, l.Words, false, why) : null);
        FFmpeg.VideoFormat? format = Path.GetExtension(full).ToLowerInvariant() switch
        {
            ".mp4" => FFmpeg.VideoFormat.Mp4,
            ".webm" => FFmpeg.VideoFormat.WebM,
            _ => null,
        };
        if (format is null) return Unread("it is not an .mp4 or .webm");
        try
        {
            var info = FFmpeg.Probe(full, videoPath, format.Value, "Verify.film");
            return (asked is null ? null : new(info.Width, info.Height, names, asked.Any(a => a.W == info.Width && a.H == info.Height), null),
                length is { } l ? new(info.Seconds, l.Seconds, l.Words, FilmLength.Within(info.Seconds, l.Seconds), null) : null);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or TimeoutException or IOException)
        {
            return Unread(ex.Message);
        }
    }

    /// <summary>The derivation's options: its name, and what <c>Equation.equivalent</c> takes, with a budget for the whole.</summary>
    private static (string Name, EquationCheck.Options Check, int BudgetMs) DerivationOptions(object? options)
    {
        var o = JsInterop.AsDict(options);
        var forCheck = new System.Collections.Hashtable();
        string name = "derivation";
        var budget = DerivationBudgetMs;
        if (o is not null)
            foreach (var key in o.Keys.Cast<object>().Select(k => k.ToString()!))
                switch (key)
                {
                    case "name": name = o[key]?.ToString()?.Trim() is { Length: > 0 } n ? n : name; break;
                    case "budget": budget = (int)Math.Clamp(Convert.ToDouble(o[key], CultureInfo.InvariantCulture), 1000, MaxDerivationBudgetMs); break;
                    case "domain" or "integers" or "samples": forCheck[key] = o[key]; break;
                    default: throw new ArgumentException($"Verify.derivation's options are {{ name, domain, integers, samples, budget }}; '{key}' is not one.");
                }
        return (name, EquationCheck.ReadOptions(forCheck, "Verify.derivation"), budget);
    }

    /// <summary>
    /// LaTeX's sides at each <c>=</c> outside every brace and bracket, so <c>\sum_{k=1}</c> keeps its own; one side for an
    /// expression, and the whole when a side would be empty.
    /// </summary>
    internal static string[] Sides(string latex)
    {
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (var i = 0; i < latex.Length; i++)
        {
            var c = latex[i];
            if (c == '\\')      // a set's \{ … \} brackets; no command contains =
            {
                if (i + 1 < latex.Length) depth += latex[++i] switch { '{' => 1, '}' => -1, _ => 0 };
                continue;
            }
            if (c is '{' or '(' or '[') depth++;
            else if (c is '}' or ')' or ']') depth--;
            else if (c == '=' && depth == 0) { parts.Add(latex[start..i].Trim()); start = i + 1; }
        }
        parts.Add(latex[start..].Trim());
        return parts.Count > 1 && parts.All(p => p.Length > 0) ? [.. parts] : [latex];
    }

    /// <summary>An aligned derivation's line: a leading <c>=</c>, and a trailing <c>\\</c>.</summary>
    [GeneratedRegex(@"^\s*=\s*|\s*\\\\\s*$")]
    private static partial Regex AlignedLine();

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))[..32];

    /// <summary>
    /// The options: <c>computed</c> split into the entries whose working shows arithmetic, which are used, and those whose
    /// working does not (<c>'Period covered from FT methodology'</c>), which are set aside and named in the summary. A
    /// citation is not a computation, and a figure it labels is looked for in its source instead.
    /// </summary>
    private static (Dictionary<string, string> Computed, string Name, string[] Ignored, HashSet<string> Scale, Dictionary<string, (string About, string[] Claims)> Stated)
        Options(object? options, string method, bool allowName)
    {
        var o = JsInterop.AsDict(options);
        if (o is null) return ([], "image", [], [], []);
        var allowed = allowName ? "{ computed, sources, scale, name }" : "{ computed, sources, scale }";
        foreach (var key in o.Keys)
            if (key?.ToString() is not ("computed" or "sources" or "name" or "scale") || (key.ToString() == "name" && !allowName))
                throw new ArgumentException($"{method}'s options are {allowed}; '{key}' is not one.");
        var stated = new Dictionary<string, (string About, string[] Claims)>(StringComparer.Ordinal);
        if (o.Contains("sources") && o["sources"] is not null)
        {
            var given = JsInterop.AsDict(o["sources"])
                ?? throw new ArgumentException($"{method}'s sources map each text as set to the fact it states: {{ sources: {{ '{SourcesExample}' }} }}.");
            foreach (var key in given.Keys.Cast<object>())
            {
                var fact = JsInterop.AsDict(given[key]);
                var about = fact?.Contains("about") == true ? fact["about"]?.ToString()?.Trim() : null;
                // One claim, or a list for a line that states several facts (a billing line: one claim per name).
                string[] claims = fact?.Contains("claim") != true ? [] : fact["claim"] switch
                {
                    string s => [s.Trim()],
                    System.Collections.IEnumerable list => [.. list.Cast<object?>().Select(c => c?.ToString()?.Trim() ?? "")],
                    _ => [],
                };
                if (string.IsNullOrEmpty(about) || claims.Length == 0 || claims.Any(string.IsNullOrEmpty)
                    || fact!.Keys.Cast<object>().Any(k => k.ToString() is not ("about" or "claim")))
                    throw new ArgumentException($"{method}'s sources entry for '{key}' is {{ about, claim }}: what it is about, in English, "
                        + $"and the fact as a full sentence, or a list of them for a line stating several — {{ sources: {{ '{SourcesExample}' }} }}.");
                stated[key.ToString()!.Trim()] = (about, claims);
            }
        }
        HashSet<string> scale = o.Contains("scale") && o["scale"] is System.Collections.IEnumerable labels and not string
            ? [.. labels.Cast<object?>().Select(l => l?.ToString()?.Trim() ?? "").Where(l => l.Length > 0)]
            : o.Contains("scale") && o["scale"] is not null
                ? throw new ArgumentException($"{method}'s scale is a list of the axis labels as drawn: {{ scale: ['0%', '1,000%'] }}.")
                : [];
        var computed = JsInterop.AsDict(o.Contains("computed") ? o["computed"] : null) is { } c
            ? c.Keys.Cast<object>().ToDictionary(k => k.ToString()!, k => c[k]?.ToString() ?? "", StringComparer.Ordinal)
            : [];
        var name = o.Contains("name") ? o["name"]?.ToString() ?? "" : "image";
        if (!SafeName().IsMatch(name))
            throw new ArgumentException($"{method}'s name is a file name for the read image, letters, digits, '-' and '_': 'final_a', not '{name}'.");
        var ignored = computed.Where(c => !Arithmetic().IsMatch(c.Value)).Select(c => c.Key).ToArray();
        foreach (var key in ignored) computed.Remove(key);
        return (computed, name, ignored, scale, stated);
    }

    private const string SourcesExample = "DIRECTED BY F. GARY GRAY': { about: 'Be Cool (2005 film)', claim: 'F. Gary Gray is credited as director in the on-screen credits of Be Cool (2005).' }";

    /// <summary>
    /// Each text the lookup left as <c>own words</c> or <c>unsourced figure</c> that the <c>sources</c> option states a fact
    /// for, checked on the web and recorded as <c>web</c>: the verdict and its sources in <c>detail</c>, the whole check in
    /// <c>web</c>. A text sourced only by its figures keeps that source and has its words checked too, the verdict added to
    /// its <c>detail</c>. A text the brief or a document holds word for word is not sent: the filing outranks the web.
    /// </summary>
    private async Task Attest(Dictionary<string, object?>[] items, Dictionary<string, (string About, string[] Claims)> stated, Func<string, bool> wholly)
    {
        if (stated.Count == 0) return;
        foreach (var item in items)
        {
            var (text, kind) = ((string)item["text"]!, (string?)item["source"]);
            if (!stated.TryGetValue(text.Trim(), out var fact)) continue;
            // Own words are checked and become `web`. A line sourced only by its figures keeps that source, and its words
            // are checked as well: becool5's "2005 · Directed by F. Gary Gray" was sourced by the brief's 2005 alone.
            var own = kind is "own words" or "unsourced figure";
            if (!own && (kind is not ("brief" or "document" or "research" or "computed") || wholly(text))) continue;
            var checks = new List<FactCheck>();
            foreach (var claim in fact.Claims)
                checks.Add(facts is null
                    ? FactCheck.Unchecked(fact.About, claim, "no ApiKeys:Parallel is configured")
                    : await facts.Check(fact.About, claim));
            // A line stating several facts is as good as its weakest: one wrong name in a billing line fails the line.
            var weakest = checks.MinBy(c => Strength(c.Verdict) * 2 + (c.Probability ?? 1))!;
            var detail = checks.Count == 1 ? weakest.Detail()
                : $"{checks.Count} claims, the weakest {weakest.Detail()}" + (weakest.Verdict == FactCheck.Supported ? "" : $" ('{weakest.Claim}')");
            (item["source"], item["detail"]) = own ? ("web", detail) : (kind, $"{item["detail"]}; web: {detail}");
            item["web"] = new Dictionary<string, object?>
            {
                ["about"] = fact.About, ["claim"] = string.Join(" · ", fact.Claims), ["verdict"] = weakest.Verdict,
                ["probability"] = weakest.Probability, ["error"] = weakest.Error,
                ["checks"] = checks.Select(c => (object?)new Dictionary<string, object?>
                    { ["claim"] = c.Claim, ["verdict"] = c.Verdict, ["probability"] = c.Probability }).ToArray(),
                ["sources"] = checks.SelectMany(c => c.Sources).DistinctBy(s => s.Url).Select(s => (object?)new Dictionary<string, object?>
                    { ["url"] = s.Url, ["title"] = s.Title, ["recognised"] = s.Recognised }).ToArray(),
            };
        }

        // Lowest first: not supported, unsettled, not checked, supported.
        static int Strength(string verdict) => verdict switch
        {
            FactCheck.NotSupported => 0,
            FactCheck.Unsettled => 1,
            FactCheck.Supported => 3,
            _ => 2,
        };
    }

    internal static string Megabytes(long bytes) => (bytes / (1024 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture);

    private static Dictionary<string, object?> Failed(string? name, string? error, string? remedy) =>
        new() { ["ok"] = false, ["failureName"] = name, ["error"] = error, ["remedy"] = remedy };

    private static double[] Box(SKRect r) => [Math.Round(r.Left, 1), Math.Round(r.Top, 1), Math.Round(r.Width, 1), Math.Round(r.Height, 1)];

    /// <summary>The line's box with room around it, cut from the read image; null, or why not.</summary>
    private static string? Crop(SKBitmap? pixels, SKRect box, string path)
    {
        if (pixels is null) return "the read image could not be decoded";
        var pad = Math.Max(box.Height * 1.5f, 24f);
        var r = SKRectI.Round(SKRect.Create(box.Left - pad, box.Top - pad, box.Width + 2 * pad, box.Height + 2 * pad));
        r.Intersect(new SKRectI(0, 0, pixels.Width, pixels.Height));
        if (r.Width <= 0 || r.Height <= 0) return "the line is off the image";
        using var subset = new SKBitmap();
        if (!pixels.ExtractSubset(subset, r)) return "the crop could not be cut";
        using var data = subset.Encode(SKEncodedImageFormat.Png, 100);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data.ToArray());
        return null;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex SafeName();

    /// <summary>Working that shows arithmetic: a digit and an operator, a minus only when spaced as one.</summary>
    [GeneratedRegex(@"\d.*([+−×*/÷^=]|\s-\s)|([+−×*/÷^=]|\s-\s).*\d")]
    private static partial Regex Arithmetic();
    #endregion

    #region Fields
    /// <summary>
    /// What the watcher is asked. Every text, as written, and when, in seconds of a film it is told the length of: the
    /// transcription the ground truth is held against.
    /// </summary>
    /// <remarks>
    /// "The second it first appears" with no length and no unit came back from Nemotron on nightshift1 (2026-10-24) as every
    /// true time divided by ten, then by a hundred on a second encode — 5 s as 0.5, then as 0.05, as if a clock's 0:05 had
    /// been read as a decimal — and every text was reported missed and stray. So the unit, the range and an example are
    /// stated, and the schema bounds the numbers.
    /// </remarks>
    internal static string Question(double duration) =>
        "List every piece of text that appears on screen in this video, each exactly as it is written — keep numbers, units, "
        + "currency signs and punctuation as shown — with when it first appears and when it disappears. "
        + $"The video is {Seconds(duration)} seconds long. Give from and to as plain numbers of seconds from the start, between "
        + $"0 and {Seconds(duration)}: a line on screen from five seconds in until eight and a half is from 5, to 8.5 — not "
        + "0.05, not 0:05, not a fraction of the length. Give lines that appear at different times as separate items. Small "
        + "text counts: axis and tick labels, legends, footnotes. Write any mathematical expression or equation as one item, "
        + "however many lines it spans, in LaTeX. Only text: do not describe pictures.";

    internal static string Schema(double duration) =>
        "{\"type\":\"object\",\"required\":[\"items\"],\"properties\":{\"items\":{\"type\":\"array\",\"items\":{\"type\":\"object\","
        + "\"required\":[\"text\",\"from\",\"to\"],\"properties\":{\"text\":{\"type\":\"string\"},"
        + $"\"from\":{{\"type\":\"number\",\"minimum\":0,\"maximum\":{Seconds(duration)},\"description\":\"seconds from the start\"}},"
        + $"\"to\":{{\"type\":\"number\",\"minimum\":0,\"maximum\":{Seconds(duration)},\"description\":\"seconds from the start\"}}}}}}}}}}}}";

    private static string Seconds(double s) => Math.Round(s, 2).ToString(CultureInfo.InvariantCulture);

    /// <summary>What the reader of a still is asked: every line, as written. A line repeated may be listed once.</summary>
    internal const string ImageQuestion =
        "List every line of text in this image, each exactly as it is written — keep numbers, units, currency signs and "
        + "punctuation as shown. Give each line as a separate item, from the top of the image to the bottom; small print, axis "
        + "labels and footnotes count. A line that appears in several places may be listed once. Write any mathematical "
        + "expression or equation as one item, however many lines it spans, in LaTeX. Only text: do not describe pictures, "
        + "and never complete or correct a line you cannot read.";

    internal const string ImageSchema =
        "{\"type\":\"object\",\"required\":[\"items\"],\"properties\":{\"items\":{\"type\":\"array\",\"items\":{\"type\":\"object\","
        + "\"required\":[\"text\"],\"properties\":{\"text\":{\"type\":\"string\"}}}}}}";

    /// <summary>
    /// What <c>Video.ask</c> sends for a film over the watcher's limit (<see cref="VideoReader.Shrink"/>): a copy at most
    /// <see cref="WatchHeight"/> tall, as <c>Verify.film</c> watches, keeping its sound. Null when written, else why not.
    /// </summary>
    internal static string? AskCopy(string source, string output, long maxBytes)
    {
        try
        {
            var info = FFmpeg.Probe(source, Path.GetFileName(source), FFmpeg.VideoFormat.Mp4, "Video.ask");
            return FFmpeg.WatchCopy(source, info.Seconds, output, WatchHeight, maxBytes, audio: info.HasAudio);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or TimeoutException or IOException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// The watch copy's greatest height. becool2's copies read 8 of 8 texts at 356 px tall and 3 of 8 at 270, where its
    /// small type fell to 7 px; 720 keeps 1080's type at two thirds and fits 15 s in the limit at about 3.5 Mbps.
    /// </summary>
    internal const int WatchHeight = 720;

    /// <summary>Boxes given per text: an axis label repeated across small multiples needs a few to find, not all of them.</summary>
    private const int MaxBoxes = 12;

    /// <summary>A derivation's length and time: 30 steps, 15 s for the whole by default (25 s at most, under the 30 s script limit), at least 0.4 s a step.</summary>
    private const int MaxSteps = 30, DerivationBudgetMs = 15000, MaxDerivationBudgetMs = 25000, MinPairMs = 400;

    private readonly VideoReader? video;
    private readonly string? projectRoot;
    private readonly string? execution;
    private readonly SessionContext? session;
    /// <summary>The photographs delivered, whose credits and lettering are theirs; the engine's when none is given.</summary>
    private readonly PhotoToolkit? photos;
    private PhotoToolkit? Photos => photos ?? JsDrawingEngine.Photos;
    private readonly Action<string, IReadOnlyDictionary<string, object?>>? record;
    private readonly FactChecker? facts;
    private ReadBackCheck? last;

    /// <summary>What to configure when there is no reader.</summary>
    internal const string NoReader = "Verify:Reader gemini (the default) needs ApiKeys:GoogleAgentPlatform; nemotron needs ApiKeys:NvidiaNIM or "
        + "ApiKeys:NebiusTokenFactory with NebiusTokenFactory:BaseUrl.";

    /// <summary>Whether this reader is Nemotron, which cannot be trusted with Arabic or Hindi's Devanagari (see <see cref="FilmReadBack.Unreadable"/>).</summary>
    private bool Nemotron => video?.Reader == VideoReader.NemotronReader;

    /// <summary>The scripts a reader may leave unchecked, as a check's summary names them; Gemini leaves none.</summary>
    private const string Scripts = "Arabic or Hindi";

    /// <summary>Each piece's latest check without a session, as <see cref="SessionContext.ReadBacks"/> holds them with one.</summary>
    private readonly Dictionary<string, ReadBackCheck> checks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The checks this script ran: their strays cannot have been looked at yet.</summary>
    private readonly HashSet<ReadBackCheck> madeHere = [];

    /// <summary>Strays this script has settled, against <see cref="MaxSettlesPerScript"/>.</summary>
    private int settledHere;

    /// <summary>
    /// The strays one script may settle. lessonsets1 (2026-12-01) looked at 4 of its frames and settled 180 strays in three
    /// `for` loops with no note, which turned its read-back to passed while its own report said it failed. A few frames
    /// looked at a script is the work; a loop over every number is not.
    /// </summary>
    internal const int MaxSettlesPerScript = 10;
    #endregion

    #region Types
    /// <summary>One line of text as drawn on a still, in the read image's pixels.</summary>
    private sealed record Placed(string Text, SKRect Box, float Size, float? Cap = null, bool Exempt = false);

    /// <summary>A still to check: its lines as drawn and its pixels, from a canvas, its context, or a paper.</summary>
    private sealed class Still
    {
        public required string Kind { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required Placed[] Lines { get; init; }
        public required Func<SKBitmap> Pixels { get; init; }

        /// <summary>The pixels over white: a transparent ground reads as black to a model and is never what a page shows.</summary>
        public SKBitmap Flattened()
        {
            using var source = Pixels();
            var flat = new SKBitmap(new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(flat);
            canvas.Clear(SKColors.White);
            using var image = SKImage.FromBitmap(source);
            canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
            return flat;
        }

        public static Still Of(object source) => source switch
        {
            SkiaCanvas c => FromCanvas(c),
            CanvasRenderingContext2D ctx => FromCanvas(ctx.Canvas),
            SnapPaper p => FromPaper(p),
            _ => throw new ArgumentException("Verify.image checks what a canvas or a paper drew: Verify.image(canvas) — pass the canvas, its context, or the paper, after everything is drawn."),
        };

        private static Still FromCanvas(SkiaCanvas c) => new()
        {
            Kind = "canvas", Width = c.Width, Height = c.Height,
            Lines = [.. c.DrawnText.Select(l => new Placed(l.Words, l.Bounds, l.SizePaper, l.CapPaper))],
            Pixels = () => c.SkBitmap.Copy(),
        };

        /// <summary>A paper's lines are in paper units; they are mapped onto the pixels it renders to.</summary>
        private static Still FromPaper(SnapPaper p)
        {
            var (w, h) = (p.Width > 0 ? (int)MathF.Ceiling(p.Width) : 800, p.Height > 0 ? (int)MathF.Ceiling(p.Height) : 600);
            var document = PosterTypeAudit.Parse(p.ToString());
            var page = document.ViewBox is { Width: > 0, Height: > 0 } vb ? SKRect.Create(vb.MinX, vb.MinY, vb.Width, vb.Height) : SKRect.Create(0, 0, w, h);
            var (sx, sy) = (w / page.Width, h / page.Height);
            return new()
            {
                Kind = "paper", Width = w, Height = h,
                Lines = [.. PosterTypeAudit.Lines(document).Select(l => new Placed(l.Words,
                    SKRect.Create((l.Bounds.Left - page.Left) * sx, (l.Bounds.Top - page.Top) * sy, l.Bounds.Width * sx, l.Bounds.Height * sy), l.SizePaper * sy,
                    l.CapPaper * sy, l.Exempt.Contains(LegibilityExemption)))],
                Pixels = () => SKBitmap.Decode(p.ToImageBytes(w, h, "png", 100)),
            };
        }
    }
    #endregion
}

/// <summary>A film's frame size against the sizes its brief asks for; <c>Error</c> when the file could not be read.</summary>
public sealed record FilmFrameSize(int Width, int Height, string[] Asked, bool Fits, string? Error);

/// <summary>A film's length against the length its brief asks for (<c>Words</c> as the brief wrote it); <c>Error</c> when unread.</summary>
public sealed record FilmLength(double Seconds, double Asked, string Words, bool Fits, string? Error)
{
    /// <summary>Within a second, or 3% of a long film: an encode's last frame or an audio tail is not a different length.</summary>
    internal static bool Within(double seconds, double asked) => Math.Abs(seconds - asked) <= Math.Max(1, asked * 0.03);

    /// <summary>The brief's words, with the seconds beside them when it named minutes.</summary>
    internal string Said => Words.Contains("min", StringComparison.OrdinalIgnoreCase) ? $"{Words} ({Asked:0.#} s)" : Words;
}

/// <summary>One reading of something the piece never set, held until the agent has looked at its frame or crop.</summary>
public sealed class ReadBackStray(int number, string read, double? at, string? frame, string? frameError, string? near, string kind)
{
    public int Number { get; } = number;
    public string Read { get; } = read;

    /// <summary>The film second it was read at; null on a still.</summary>
    public double? At { get; } = at;

    /// <summary>Where to look: the film's frame, or a crop of the still around the line it resembles (else the whole still).</summary>
    public string? Frame { get; } = frame;
    public string? FrameError { get; } = frameError;

    /// <summary>The text set nearest to it, when the reading resembles one: a different figure in a line the piece did set.</summary>
    public string? Near { get; } = near;

    /// <summary><c>'different figure'</c>, <c>'never set'</c>, <c>'unreadable script'</c> — a reading of Arabic or Hindi by
    /// Nemotron, which cannot be trusted with them, so only the frame says whether it is the line as set — or <c>'not read'</c>:
    /// a still's line the reader missed (<see cref="Near"/>), <see cref="Read"/> being the closest reading or empty.</summary>
    public string Kind { get; } = kind;

    internal const string NotRead = "not read";

    /// <summary>Null until looked at; then <c>'misread'</c> or <c>'real'</c>.</summary>
    public string? Verdict { get; internal set; }

    public string? Note { get; internal set; }

    internal Dictionary<string, object?> Dict() => new()
    {
        ["n"] = Number, ["read"] = Read, ["at"] = At, ["frame"] = Frame, ["frameError"] = FrameError, ["near"] = Near,
        ["kind"] = Kind, ["verdict"] = Verdict, ["note"] = Note,
    };
}

/// <summary>A piece's latest check: what it set, where each came from, what the reader read, and its strays.</summary>
public abstract class ReadBackCheck(string name, Dictionary<string, object?>[] items, List<ReadBackStray> strays, string? model, string? endpoint)
{
    /// <summary>The film, or the still as read.</summary>
    public string Name { get; } = name;
    public List<ReadBackStray> Strays { get; } = strays;

    /// <summary>The scripts its reader cannot be trusted to read, as the summary names them.</summary>
    public string UnreadableScripts { get; init; } = "Arabic or Hindi";

    /// <summary>The bytes read, so checking them again can keep the verdicts already given.</summary>
    public string? Hash { get; init; }

    /// <summary>The <c>computed</c> keys set aside because their working shows no arithmetic.</summary>
    public string[] Ignored { get; init; } = [];

    /// <summary><c>'film'</c> or <c>'image'</c>: names the events, <c>film.verify</c> / <c>image.verify</c>.</summary>
    internal abstract string Piece { get; }

    /// <summary>The field that carries <see cref="Name"/>: <c>video</c> or <c>image</c>.</summary>
    internal abstract string NameKey { get; }

    /// <summary>What a stray is checked against: <c>frame</c> or <c>crop</c>.</summary>
    internal abstract string Evidence { get; }

    protected Dictionary<string, object?>[] Items { get; } = items;

    /// <summary>The items, for a later check that reads what this one read: <c>Verify.derivation</c>.</summary>
    internal IReadOnlyList<Dictionary<string, object?>> ItemList => Items;
    protected string? Model { get; } = model;
    protected string? Endpoint { get; } = endpoint;

    /// <summary>As recorded for the studio: every item, and every stray with its state.</summary>
    internal virtual Dictionary<string, object?> Event() => new()
    {
        [NameKey] = Name, ["model"] = Model, ["endpoint"] = Endpoint,
        ["items"] = Items.Cast<object?>().ToArray(),
        ["strays"] = Strays.Select(s => (object?)s.Dict()).ToArray(),
        ["counts"] = Counts(),
    };

    /// <summary>As the script receives it, with a summary and whether it passed.</summary>
    internal Dictionary<string, object?> Result()
    {
        var counts = Counts();
        var unsourced = Items.Count(i => (string?)i["source"] == "unsourced figure");
        var pending = Strays.Count(s => s.Verdict is null);
        var real = Strays.Count(s => s.Verdict == "real");
        var bySource = Items.GroupBy(i => (string)i["source"]!).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key}");
        var missed = Items.Where(i => (string?)i["status"] == "missed").ToArray();
        var unread = Strays.Where(s => s.Verdict is null && s.Kind == ReadBackStray.NotRead).ToArray();
        var pendingSet = pending - unread.Length;
        string Evidences(int n) => n == 1 ? $"its {Evidence}" : $"their {Evidence}s";
        var web = Items.Select(i => (Text: (string)i["text"]!, Web: i.GetValueOrDefault("web") as Dictionary<string, object?>))
            .Where(w => w.Web is not null).Select(w => (w.Text, Verdict: w.Web!["verdict"] as string, Error: w.Web["error"] as string)).ToArray();
        var unsupported = web.Where(w => w.Verdict == FactCheck.NotSupported).ToArray();
        var unsettled = web.Where(w => w.Verdict == FactCheck.Unsettled).ToArray();
        var notChecked = web.Where(w => w.Verdict is FactCheck.NotChecked or FactCheck.Failed or FactCheck.Refused).ToArray();
        string Texts(IEnumerable<(string Text, string? Verdict, string? Error)> ws) => string.Join(", ", ws.Take(4).Select(w => $"'{Clip(w.Text)}'"));
        string Facts(int n, string what) => $" {n} stated fact{(n == 1 ? "" : "s")} {what}";
        var summary = $"{Items.Length} texts {Where}: {counts["seen"]} seen by the reader"
            + (missed.Length == 0 ? "" : $", {missed.Length} missed ({string.Join("; ", missed.Take(4).Select(m => $"\"{Clip((string)m["text"]!)}\" {MissedNote(m)}"))})")
            + $". Sources: {string.Join(", ", bySource)}."
            // Named, as missed texts are: polsonpromo2 was told "3 figures have no source" and dumped the items to learn which.
            + (unsourced == 0 ? "" : $" {unsourced} text{(unsourced == 1 ? " has a figure" : "s have figures")} with no source ("
                + string.Join("; ", Items.Where(i => (string?)i["source"] == "unsourced figure").Take(6)
                    .Select(i => $"'{Clip((string)i["text"]!)}': {i["detail"]}"))
                + (unsourced > 6 ? $"; and {unsourced - 6} more in items" : "")
                + "): find each in a document or the brief, pass its working as computed, or, for a fact rather than arithmetic, state it in sources.")
            + (unsupported.Length == 0 ? "" : Facts(unsupported.Length, $"not supported by the sources the web check read ({Texts(unsupported)}): correct it, or find it in a document; a fact nothing supports comes off."))
            + (unsettled.Length == 0 ? "" : Facts(unsettled.Length, $"the sources leave unsettled ({Texts(unsettled)}): state it as they do if you can; otherwise the director sees it marked unsettled."))
            + (notChecked.Length == 0 ? "" : Facts(notChecked.Length, $"not checked on the web ({notChecked[0].Error ?? "no decision"}): recorded as unchecked."))
            + (pendingSet == 0 ? "" : $" {pendingSet} reading{(pendingSet == 1 ? "" : "s")} of text the {Piece} never set: look at {Evidences(pendingSet)} ({string.Join(", ", Strays.Where(s => s.Verdict is null && s.Kind != ReadBackStray.NotRead).Select(s => s.Frame ?? "none saved"))}), then Verify.stray('{Name}', n, 'misread' | 'real').")
            + (unread.Length == 0 ? "" : $" {unread.Length} line{(unread.Length == 1 ? "" : "s")} the reader did not read, each a stray of its own until its {Evidence} is looked at ("
                + string.Join("; ", unread.Take(4).Select(s => $"{s.Number}: \"{Clip(s.Near!)}\" in {s.Frame ?? "none saved"}"))
                + $"): where the {Evidence} shows the line plainly, Verify.stray('{Name}', n, 'misread', 'the {Evidence} shows \"…\" as set'); "
                + $"where it is hidden, covered or too small, 'real', and fix it. A line too small or covered is not read by its audience either.")
            + (real == 0 ? "" : $" {real} confirmed fault{(real == 1 ? "" : "s")} in the {Piece}: fix and {Again} again.")
            + (Ignored.Length == 0 ? "" : $" {Ignored.Length} computed entr{(Ignored.Length == 1 ? "y was" : "ies were")} not used, as the working shows no arithmetic ({string.Join(", ", Ignored.Take(4).Select(k => $"'{Clip(k)}'"))}): a figure from a document is found on its page without one, and a fact no document holds goes in sources.")
            + (Empty ? $" Nothing was checked: the {Piece} set no text and the reader read none, so this read-back vouches for nothing. "
                + $"Pass the canvas or paper the {Piece} was drawn on, after everything is drawn; a {Piece} with no words needs no read-back." : "")
            + FilmReadBack.UncheckedNote(counts["unchecked"] is int u ? u : 0, Evidence, UnreadableScripts)
            + (Inconclusive(counts) ? $" The reader saw {counts["seen"]} of the {(int)counts["seen"]! + (int)counts["missed"]!} texts it "
                + $"could check, under half, so this read-back cannot vouch for the {Piece}: hold texts longer or set them larger and "
                + $"{Again} again. If the {Evidence}s show them plainly, the reader is at fault: say so in direction.md." : "")
            + Note;
        var result = new Dictionary<string, object?>
        {
            ["ok"] = true,
            // The claim is that every text "was read as set": a reader that saw under half of them has not shown that.
            // nvdatenk1 passed with 0 of 92 seen, because coverage was never part of the verdict.
            // Nor has one that read nothing: coffee_1 failed on 15 unsourced figures, then passed on "0 texts on the image".
            ["passed"] = unsourced == 0 && unsupported.Length == 0 && pending == 0 && real == 0 && !Inconclusive(counts) && !Empty,
            [NameKey] = Name,
            ["items"] = Items.Cast<object?>().ToArray(),
            ["strays"] = Strays.Select(s => (object?)s.Dict()).ToArray(),
            ["counts"] = counts,
            ["model"] = Model,
            ["summary"] = summary,
        };
        return result;
    }

    /// <summary>Where the texts are, for the summary: <c>on screen</c>.</summary>
    protected abstract string Where { get; }

    /// <summary>Anything the reading itself needs said, appended to the summary; empty by default.</summary>
    internal virtual string Note => "";

    /// <summary>What a fault asks for: <c>encode</c> or <c>render</c>.</summary>
    protected abstract string Again { get; }

    /// <summary>Why a missed text may have been missed: its seconds on screen, or its size.</summary>
    protected abstract string MissedNote(Dictionary<string, object?> item);

    /// <summary>Whether the reader saw under half of the texts it could check (at least three), so the check says little.</summary>
    /// <summary>The piece set no text and the reader read none: nothing was compared, so nothing can pass.</summary>
    private bool Empty => Items.Length == 0 && Strays.Count == 0;

    private static bool Inconclusive(Dictionary<string, object?> counts) =>
        (int)counts["seen"]! + (int)counts["missed"]! is var checkable && checkable >= 3 && (int)counts["seen"]! * 2 < checkable;

    private Dictionary<string, object?> Counts() => new()
    {
        ["shown"] = Items.Length,
        ["seen"] = Items.Count(i => (string?)i["status"] == "seen"),
        ["missed"] = Items.Count(i => (string?)i["status"] == "missed"),
        ["citations"] = Items.Count(i => (string?)i["status"] == "citation"),
        ["unchecked"] = Items.Count(i => (string?)i["status"] == "unchecked"),
        ["symbols"] = Items.Count(i => (string?)i["status"] == "symbol"),
        ["unsourced"] = Items.Count(i => (string?)i["source"] == "unsourced figure"),
        ["strays"] = Strays.Count,
        ["pending"] = Strays.Count(s => s.Verdict is null),
        ["real"] = Strays.Count(s => s.Verdict == "real"),
    };

    private static string Clip(string s) => s.Length > 40 ? s[..39] + "…" : s.Replace('\n', ' ');
}

/// <summary>A film's latest check.</summary>
public sealed class FilmCheck(string video, double duration, Dictionary<string, object?>[] items, List<ReadBackStray> strays, string? model, string? endpoint)
    : ReadBackCheck(video, items, strays, model, endpoint)
{
    public string Video => Name;
    internal override string Piece => "film";
    internal override string NameKey => "video";
    internal override string Evidence => "frame";
    protected override string Where => "on screen";
    protected override string Again => "encode";

    /// <summary>What the watcher's times were multiplied by to be seconds: 1 unless it answered in another unit.</summary>
    public double TimeScale { get; init; } = 1;

    /// <summary>Where the watcher's times jumped and were moved back to the film's; empty when they ran true.</summary>
    internal FilmReadBack.Shift[] Shifts { get; init; } = [];

    /// <summary>The latest second the watcher read anything at, in the film's time; null when it read nothing dated.</summary>
    public double? ReadTo { get; init; }

    /// <summary>The smaller copy the watcher read, when the film was over its limit; null when it read the film.</summary>
    public string? Watched { get; init; }

    /// <summary>The film's size when a copy was read in its place.</summary>
    public long? FilmBytes { get; init; }

    /// <summary>The watcher's limit, in bytes.</summary>
    public long Limit { get; init; }

    /// <summary>The film's frame size against the brief's sizes; null when it is not a deliverable or the brief names none.</summary>
    public FilmFrameSize? Size { get; init; }

    /// <summary>The film's length against the brief's; null when it is not a deliverable or the brief names none.</summary>
    public FilmLength? Length { get; init; }

    internal override string Note => SizeNote + LengthNote + (TimeScale == 1 ? ""
        : $" The watcher's times came back in the wrong unit and were read ×{TimeScale:0.##} to match the film; its seconds are approximate.")
        + string.Concat(Shifts.Select(s => s.Clock > 0
            ? $" The watcher wrote its times as minutes and seconds run together: what it dated {s.From:0.##}–{s.To:0.##} s was read as "
              + $"m:ss ({s.From:0.##} as {Minutes(FilmReadBack.Clock(s.From, s.Clock) ?? 0)}) and moved to the film's time; its seconds there are approximate."
            : $" The watcher's times jumped: what it dated {s.From:0.#}–{s.To:0.#} s was {Math.Abs(s.By):0.#} s "
              + $"{(s.By > 0 ? "late" : "early")} and was moved back to the film's time; its seconds there are approximate."))
        + UnreadNote
        + (Watched is null ? ""
        : $" Read from {Watched}, a copy at most {VerifyToolkit.WatchHeight} px tall: {Video} is {VerifyToolkit.Megabytes(FilmBytes ?? 0)} MB, "
            + $"over the watcher's {VerifyToolkit.Megabytes(Limit)} MB. "
            + "Small type reads less reliably there; look at the film's frame before calling a missed line a fault.");

    internal override Dictionary<string, object?> Event()
    {
        var e = base.Event();
        e["duration"] = duration;
        if (TimeScale != 1) e["timeScale"] = TimeScale;
        if (Shifts.Length > 0) e["shifts"] = Shifts.Select(s => (object?)new Dictionary<string, object?>
            { ["from"] = s.From, ["to"] = s.To, ["by"] = s.By, ["clock"] = s.Clock > 0 ? s.Clock : null }).ToArray();
        if (ReadTo is { } readTo) e["readTo"] = readTo;
        if (Watched is not null) (e["watched"], e["filmBytes"]) = (Watched, FilmBytes);
        if (Size is { Error: null } s) (e["size"], e["asked"]) = ($"{s.Width} × {s.Height}", s.Asked);
        if (Length is { Error: null } l) (e["encodedSeconds"], e["askedSeconds"]) = (Math.Round(l.Seconds, 2), l.Asked);
        return e;
    }

    /// <summary>
    /// Texts missed only because the watcher stopped reading before they came: polsonpromo5's watcher read nothing past
    /// 136 s of 180, so the last four scenes were missed for want of being watched, not for being unreadable.
    /// </summary>
    private string UnreadNote
    {
        get
        {
            if (ReadTo is not { } last) return "";
            var after = Items.Count(i => i["status"] as string == "missed" && i["from"] is double from && from > last + FilmReadBack.Slack);
            return after < 3 ? "" : $" The watcher read nothing after {last:0.#} s, and {after} missed texts are set after that: "
                + "the watcher stopped short of them, so their misses say nothing about whether they read. Look at the film there before calling one a fault.";
        }
    }

    /// <summary>Seconds as the film's clock writes them: 123.5 is 2:03.5.</summary>
    private static string Minutes(double seconds) =>
        $"{Math.Floor(seconds / 60):0}:{(seconds % 60).ToString("00.#", CultureInfo.InvariantCulture)}";

    private string SizeNote => Size switch
    {
        null or { Fits: true } => "",
        { Error: { } why } unread => $" Its size could not be read ({why}), so it was not compared with the brief's {string.Join(" or ", unread.Asked)}.",
        var s => $" {Video} is {s.Width} × {s.Height} px, and the brief asks for {string.Join(" or ", s.Asked)}: build the composition "
            + "at a size the brief names (Motion.composition({ width, height, … })) and encode again. Draft small; deliver at size. "
            + "If one encode at that size runs past the script limit, encode it in parts, a span a script, and join them. "
            + "The size is recorded as a check of its own, apart from this read-back, and the run page shows it while it fails: "
            + "a size you leave is named in your report, with why.",
    };

    private string LengthNote => Length switch
    {
        null or { Fits: true } => "",
        { Error: { } why } unread => $" Its length could not be read ({why}), so it was not compared with the brief's {unread.Words}.",
        var l => $" {Video} runs {l.Seconds:0.#} s, and the brief asks for {l.Said}. The length is the director's "
            + "choice, not yours: make the film at it, and if the time left will not hold that, say so in your report and in "
            + "direction.md, with the length you delivered and why. Never shorten it quietly, or for a reason of taste. "
            + "The length is recorded as a check of its own, apart from this read-back, and the run page shows it while it fails.",
    };

    protected override string MissedNote(Dictionary<string, object?> item) => $"on screen {item["seconds"]:0.#} s";
}

/// <summary>A still's latest check.</summary>
public sealed class ImageCheck(string image, string source, int width, int height, Dictionary<string, object?>[] items, List<ReadBackStray> strays, string? model, string? endpoint)
    : ReadBackCheck(image, items, strays, model, endpoint)
{
    internal override string Piece => "image";
    internal override string NameKey => "image";
    internal override string Evidence => "crop";
    protected override string Where => "on the image";
    protected override string Again => "render";

    public int Width => width;
    public int Height => height;

    /// <summary>The script that read it, for the delivery check: a final written by a script that read no still of its size.</summary>
    internal string? Execution { get; init; }

    /// <summary>The claim a deliverable still records when it is written: kept under <see cref="VerifyToolkit.ReadBackPrefix"/>,
    /// so <c>Stage.check</c> cannot write it.</summary>
    internal static string DeliveredClaim(string artifact) => $"{VerifyToolkit.ReadBackPrefix}{artifact}: the delivered render was read back";

    internal override Dictionary<string, object?> Event()
    {
        var e = base.Event();
        (e["source"], e["width"], e["height"]) = (source, width, height);
        return e;
    }

    protected override string MissedNote(Dictionary<string, object?> item) => $"set at {item["size"]:0.#} px";
}

/// <summary>The read-back's comparison: what the watcher read against what the composition set.</summary>
internal static class FilmReadBack
{
    #region Types
    /// <summary>A text the film set, and when it is on screen.</summary>
    internal sealed record Shown(string Text, double? From, double? To, double Seconds, double[][] Intervals);

    /// <summary>One item of the watcher's transcription.</summary>
    internal sealed record Reading(string Text, double? From, double? To);

    /// <summary>A reading that matched nothing set: <c>Near</c> the set text it resembles, if any.</summary>
    internal sealed record Unmatched(Reading Reading, string? Near, string Kind);

    internal sealed record Outcome(Reading?[] Seen, Unmatched[] Strays);

    /// <summary>
    /// Readings the watcher dated <c>From</c>–<c>To</c> s, moved back <c>By</c> seconds to the film's time; or, with
    /// <c>Clock</c> set, read as minutes and seconds run together, the written time × <c>Clock</c> (see <see cref="FilmReadBack.Clock"/>).
    /// </summary>
    internal sealed record Shift(double From, double To, double By, double Clock = 0);
    #endregion

    #region Methods
    /// <summary>The watcher's items, from the schema'd answer; none when it is not that shape.</summary>
    internal static Reading[] ParseReading(string? json)
    {
        try
        {
            return [.. (JsonNode.Parse(json ?? "")?["items"]?.AsArray() ?? [])
                .Select(n => new Reading(n?["text"]?.GetValue<string>() ?? "", Num(n?["from"]), Num(n?["to"])))
                .Where(r => Normal(r.Text).Length > 0)];
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return [];
        }

        static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
    }

    /// <summary>
    /// Each set text's reading, or null when none matched; and each reading that matched nothing. A reading matches a text
    /// on screen within <see cref="Slack"/> seconds of its interval whose words it shares — and whose figures it has
    /// exactly: the same line with a different figure is a stray, kind <c>'different figure'</c>, not a match. A text of
    /// several lines is seen when every line is read.
    /// </summary>
    /// <remarks>
    /// **A reading of several lines that matches nothing is read again line by line.** The watcher can transcribe a whole
    /// scene as one block: nvdatenk1's (2026-10-28) eight-line scorecard came back as one reading per scene, no set line
    /// was similar enough to a block, and a film whose every line was read scored 0 of 92 seen with nine strays, each of
    /// them only lines the film set. Matched first as read, so a block that is one set text of several lines still pairs
    /// whole; split only where that leaves it unmatched, and the split kept only when it sees more.
    /// </remarks>
    internal static Outcome Match(IReadOnlyList<Shown> shown, IReadOnlyList<Reading> read)
    {
        var asRead = MatchOnce(shown, read);
        var blocks = asRead.Strays.Select(u => u.Reading).Where(r => r.Text.Contains('\n')).ToHashSet();
        if (blocks.Count == 0) return Joined(shown, asRead);
        var split = MatchOnce(shown, [.. read.SelectMany(r => blocks.Contains(r) ? Lines(r) : [r])]);
        return Joined(shown, split.Seen.Count(s => s is not null) > asRead.Seen.Count(s => s is not null) ? split : asRead);

        static IEnumerable<Reading> Lines(Reading r) =>
            r.Text.Split('\n').Select(l => l.Trim()).Where(l => Normal(l).Length > 0).Select(l => r with { Text = l });
    }

    /// <summary>
    /// **A reading of several set texts run together on one line is each of them.** becool3 (2026-10-28) set its credits
    /// as three texts, one under another, and the watcher read them as one string joined by spaces: all three were missed
    /// and the string was a stray, and "HE LEFT THE MOVIES" was missed because the reading of both lines paired with the
    /// second. Each set text on screen with the reading and found in it word for word, figures and all, is seen; the
    /// reading stops being a stray when those texts account for nearly all of it.
    /// </summary>
    private static Outcome Joined(IReadOnlyList<Shown> shown, Outcome outcome)
    {
        var seen = outcome.Seen.ToArray();
        var strays = outcome.Strays.ToList();
        var normal = shown.Select(s => Normal(Canon(s.Text))).ToArray();
        foreach (var r in outcome.Seen.OfType<Reading>().Concat(outcome.Strays.Select(u => u.Reading)).Distinct().ToArray())
        {
            var read = $" {Normal(Canon(r.Text))} ";
            var parts = Enumerable.Range(0, shown.Count)
                .Where(i => shown[i].From is not null && normal[i].Length > 0 && InTime(shown[i], r) && read.Contains($" {normal[i]} "))
                .ToArray();
            if (parts.Length < 2) continue;
            foreach (var i in parts) seen[i] ??= r with { Text = shown[i].Text };
            var words = read.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            if (parts.Sum(i => normal[i].Split(' ').Length) >= 0.8 * words)
                strays.RemoveAll(u => u.Reading == r);
        }
        return new Outcome(seen, [.. strays]);
    }

    private static Outcome MatchOnce(IReadOnlyList<Shown> shown, IReadOnlyList<Reading> read)
    {
        var used = new bool[read.Count];
        var seen = new Reading?[shown.Count];
        for (var i = 0; i < shown.Count; i++)
        {
            var s = shown[i];
            if (s.From is null) continue;
            var lines = s.Text.Split('\n').Select(l => l.Trim()).Where(l => Normal(l).Length > 0).ToArray();
            var whole = Best(s, s.Text, read, used);
            if (whole >= 0) { used[whole] = true; seen[i] = read[whole]; continue; }
            if (lines.Length < 2) continue;
            var parts = lines.Select(l => Best(s, l, read, used)).ToArray();
            if (parts.All(p => p >= 0) && parts.Distinct().Count() == parts.Length)
            {
                foreach (var p in parts) used[p] = true;
                seen[i] = new Reading(string.Join("\n", parts.Select(p => read[p].Text)), read[parts[0]].From, read[parts[^1]].To);
            }
        }

        // The same words and figures, read a little outside the interval, are the same text: the watcher's times drift.
        // uberpitch1 (2026-10-24) read six lines word for word 1.7–2.3 s before they arrived, and each was reported twice,
        // missed and stray, fourteen problems where there were none. Only an exact reading is paired this far out.
        for (var i = 0; i < shown.Count; i++)
        {
            var s = shown[i];
            if (seen[i] is not null || s.From is null) continue;
            var figures = MatchFigures(s.Text);
            var k = Enumerable.Range(0, read.Count).FirstOrDefault(k => !used[k] && InTime(s, read[k], DriftSlack)
                && Similarity(s.Text, read[k].Text) >= 0.95 && figures.SequenceEqual(MatchFigures(read[k].Text)), -1);
            if (k >= 0) { used[k] = true; seen[i] = read[k]; }
        }

        // A reading of one line of a text of several is that text, not a stray. A reading of the first line is near enough
        // the whole to pair with it above, which left the second line's reading over: lanternkeepermotion1 (2026-11-14) set
        // each two-line caption as one text, and every second line came back as text the film never set.
        for (var k = 0; k < read.Count; k++)
        {
            if (used[k]) continue;
            var figures = MatchFigures(read[k].Text);
            var i = Enumerable.Range(0, shown.Count).FirstOrDefault(i => seen[i] is not null && shown[i].Text.Contains('\n')
                && InTime(shown[i], read[k]) && shown[i].Text.Split('\n').Any(l => Normal(l).Length > 0
                    && Similarity(l, read[k].Text) >= 0.6 && figures.SequenceEqual(MatchFigures(l))), -1);
            if (i < 0) continue;
            used[k] = true;
            var had = seen[i]!;
            if (Similarity(read[k].Text, had.Text) < 0.95 && !Normal(had.Text).Contains(Normal(read[k].Text), StringComparison.Ordinal))
            {
                // Kept in the order the lines were set, so the reading reads as the text does.
                var lines = shown[i].Text.Split('\n');
                int Line(string t) => Array.FindIndex(lines, l => Similarity(l, t) >= 0.6) is var n and >= 0 ? n : int.MaxValue;
                var text = Line(read[k].Text) < Line(had.Text.Split('\n')[0]) ? read[k].Text + "\n" + had.Text : had.Text + "\n" + read[k].Text;
                seen[i] = had with { Text = text, From = Min(had.From, read[k].From), To = Max(had.To, read[k].To) };
            }
        }

        static double? Min(double? a, double? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);
        static double? Max(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

        // A text read again while it is still on screen is that text, not a stray. The watcher lists everything visible in
        // each scene it describes, and a label that stays up across scenes is set once: lessonsets1 (2026-12-01) kept one
        // Venn diagram's U, A, B and 1–6 up through four scenes, and each scene's re-reading of them came back as 40 strays.
        for (var k = 0; k < read.Count; k++)
        {
            if (used[k]) continue;
            var figures = MatchFigures(read[k].Text);
            used[k] = shown.Any(s => s.From is not null && InTime(s, read[k])
                && Similarity(s.Text, read[k].Text) >= 0.95 && figures.SequenceEqual(MatchFigures(s.Text)));
        }

        var strays = read.Select((r, k) => (r, k)).Where(x => !used[x.k]).Select(x =>
        {
            var near = shown.Where(s => s.From is not null && InTime(s, x.r)).Select(s => (s, score: Words(s.Text, x.r.Text)))
                .Where(p => p.score >= 0.5).OrderByDescending(p => p.score).Select(p => p.s.Text).FirstOrDefault();
            return new Unmatched(x.r, near, near is not null && MatchFigures(near).Length > 0 ? "different figure" : "never set");
        }).ToArray();
        return new Outcome(seen, strays);
    }

    /// <summary>
    /// What the watcher's times must be multiplied by to be seconds: 1, or 10, 60 or 100 where that unit matches clearly more
    /// of the set texts and puts no reading past the film's end.
    /// </summary>
    /// <remarks>
    /// The question states the unit (<see cref="VerifyToolkit.Question"/>); this is for when the watcher answers in another
    /// anyway. nightshift1's readings were every true time over ten, then over a hundred: in order and in proportion, so
    /// the transcription was right and only its unit wrong. A scale is taken only when it sees clearly more, so a correct
    /// reading with a few misses is never stretched to fit.
    /// </remarks>
    internal static double TimeScale(IReadOnlyList<Shown> shown, IReadOnlyList<Reading> read, double duration)
    {
        var times = read.SelectMany(r => new[] { r.From, r.To }).OfType<double>().ToArray();
        if (times.Length == 0 || duration <= 0) return 1;

        // How many texts a scale sees, and how far off its matched readings land: the true unit sees most and lands closest.
        (int Seen, double Error) Score(double k)
        {
            var seen = Match(shown, [.. read.Select(r => r with { From = r.From * k, To = r.To * k })]).Seen;
            var errors = shown.Zip(seen).Where(p => p.Second?.From is not null && p.First.From is not null)
                .Select(p => Math.Abs(p.Second!.From!.Value - p.First.From!.Value)).ToArray();
            return (errors.Length, errors.Length == 0 ? double.MaxValue : errors.Average());
        }

        var asRead = Score(1);
        var best = new[] { 10d, 60d, 100d }.Where(k => times.Max() * k <= duration * 1.1 + Slack)
            .Select(k => (Scale: k, Score: Score(k))).OrderByDescending(c => c.Score.Seen).ThenBy(c => c.Score.Error)
            .FirstOrDefault();
        // A margin, so one coincidence does not stretch a reading already in seconds. But where the reading as given sees
        // nothing at all, one line seen is enough: becool3's Hindi film (2026-10-28) was dated 0.02–0.1 s for texts at
        // 2–10 s, "0:09" written 0.09, and with its Devanagari lines misread only BE COOL could line up at ×100.
        var margin = asRead.Seen == 0 ? 0 : Math.Max(1, shown.Count / 5);
        return best.Scale > 0 && best.Score.Seen > asRead.Seen + margin ? best.Scale : 1;
    }

    /// <summary>
    /// The watcher's times where they jump: a run of readings off time, at least <see cref="MinShiftRun"/> of which read a
    /// set text word for word and figures and all, every one late (or early) by the same seconds, is moved back by them.
    /// A shift is kept only when it sees more; up to <see cref="MaxShifts"/> of them, for a watcher that jumps twice.
    /// </summary>
    /// <remarks>
    /// polsonpromo5 (2026-11-29, a 180 s film read from its 720p copy) was read on time to 56.5 s, then every reading from
    /// 105 s was exactly 40 s late ("02 // WORKFLOW", set at 65 s, read at 105 s), and nothing set after 136 s was read at
    /// all: 125 missed and 80 strays for lines read word for word, each stray settled by eye. A multiple
    /// (<see cref="TimeScale"/>) cannot fit a jump, and a slack wide enough to reach it would pair any repeated line.
    /// </remarks>
    internal static (Reading[] Read, Shift[] Shifts) Realign(IReadOnlyList<Shown> shown, IReadOnlyList<Reading> read, double duration)
    {
        var current = read.ToArray();
        var shifts = new List<Shift>();
        var seen = Match(shown, current).Seen.Count(s => s is not null);

        // The clock first, as the commonest cause: a run of off-time readings that each land on a text they read exactly once
        // their time is read as minutes and seconds run together (see Clock). Its errors are one offset per minute, so the
        // offsets below would fit it a minute at a time, and miss a minute with too few readings to agree.
        foreach (var scale in ClockScales)
        {
            var off = current.Where(r => r.From is not null && !OnTime(shown, r)).ToArray();
            var agreeing = off.Where(r => Clock(r.From!.Value, scale) is { } t && t <= duration + Slack
                && shown.Any(s => s.From is not null && Exact(s, r) && InTime(s, r with { From = t }))).ToArray();
            if (agreeing.Length < MinShiftRun) continue;
            var (from, to) = (agreeing.Min(r => r.From!.Value), agreeing.Max(r => r.From!.Value));
            var moved = current.Select(r => r.From is { } at && at >= from && at <= to
                && Clock(at, scale) is { } t && t <= duration + Slack && Movable(r, t)
                    ? r with { From = t, To = r.To is { } end && Clock(end, scale) is { } e && e >= t ? e : t } : r).ToArray();
            var now = Match(shown, moved).Seen.Count(s => s is not null);
            if (now <= seen) continue;
            (current, seen) = (moved, now);
            shifts.Add(new Shift(from, to, 0, scale));
        }

        // Then any jump the clock does not explain: one offset, agreed on by a run of exact readings.
        for (var pass = 0; pass < MaxShifts; pass++)
        {
            var late = current.Where(r => r.From is not null && !OnTime(shown, r)).ToArray();
            // Every offset that would put an off-time reading at the start of an interval of a text it reads exactly.
            var offsets = late.SelectMany(r => shown
                    .Where(s => s.From is not null && Similarity(s.Text, r.Text) >= 0.95 && MatchFigures(s.Text).SequenceEqual(MatchFigures(r.Text)))
                    .SelectMany(s => s.Intervals).Select(iv => (Reading: r, By: r.From!.Value - iv[0])))
                .Where(o => Math.Abs(o.By) > DriftSlack).ToArray();
            // The offset the most readings agree on, within the watcher's sampling.
            var best = offsets.Select(o => o.By).Distinct()
                .Select(by => (By: by, Run: offsets.Where(o => Math.Abs(o.By - by) <= Slack).Select(o => o.Reading).Distinct(ReferenceEqualityComparer.Instance).Count()))
                .OrderByDescending(c => c.Run).FirstOrDefault();
            if (best.Run < MinShiftRun) break;
            var agreeing = offsets.Where(o => Math.Abs(o.By - best.By) <= Slack).ToArray();
            var by = Median([.. agreeing.Select(o => o.By)]);
            var (from, to) = (agreeing.Min(o => o.Reading.From!.Value), agreeing.Max(o => o.Reading.From!.Value));
            // Every off-time reading in the run moves, matched to a text or not: its time is the watcher's error either way.
            var moved = current.Select(r => r.From is { } at && at >= from && at <= to && Movable(r, at - by)
                && at - by >= -Slack && at - by <= duration + Slack ? r with { From = at - by, To = r.To - by } : r).ToArray();
            var now = Match(shown, moved).Seen.Count(s => s is not null);
            if (now <= seen) break;
            (current, seen) = (moved, now);
            shifts.Add(new Shift(from, to, Math.Round(by, 2)));
        }
        return (current, [.. shifts]);

        static double Median(double[] xs) => xs.Order().ElementAt(xs.Length / 2);

        // A reading in a run moves when it is off time, or when it reads no text exactly where it was dated and reads one
        // exactly where it moves to. "On time" is loose (a text it resembles is up), and lessonsets1's "A ⊂ B", dated 21.1 s
        // for 2:11, resembled the question then on screen, "A ∩ B, A ∪ B and A′", so it stayed, a stray and a miss.
        bool Movable(Reading r, double to) => !OnTime(shown, r)
            || !shown.Any(s => s.From is not null && InTime(s, r) && Exact(s, r))
               && shown.Any(s => s.From is not null && Exact(s, r) && InTime(s, r with { From = to }));
        static bool Exact(Shown s, Reading r) =>
            Similarity(s.Text, r.Text) >= 0.95 && MatchFigures(s.Text).SequenceEqual(MatchFigures(r.Text));
    }

    /// <summary>
    /// A time the watcher wrote as minutes and seconds run together, as seconds: <c>203.5</c> (× 1), <c>20.35</c> (× 10) or
    /// <c>2.035</c> (× 100) is 2:03.5, 123.5 s. Null when it cannot be one: under a minute, or seconds past 59.
    /// </summary>
    /// <remarks>
    /// lessonsets1 (2026-12-01): every reading from 1:02 to 2:00 came back as 102–160 (40 s late, as m:ss with its colon
    /// dropped), then from 2:03 as 20.35–25.05. polsonpromo5's "exactly 40 s late" (2026-11-29, a text at 1:05 read at 105) was
    /// the same habit: any time in the second minute written that way is 40 s late, and in the third 80 s, which the first
    /// lessonsets1 film's read-back also showed. <see cref="Realign"/>'s offsets fit one minute at a time; this fits them all.
    /// </remarks>
    internal static double? Clock(double written, double scale)
    {
        var v = Math.Round(written * scale, 3);
        var minutes = Math.Floor(v / 100);
        var seconds = Math.Round(v - minutes * 100, 3);
        return minutes >= 1 && seconds < 60 ? minutes * 60 + seconds : null;
    }

    /// <summary>Whether a reading is on screen with a set text it resembles, or with one line of it.</summary>
    private static bool OnTime(IReadOnlyList<Shown> shown, Reading r) => shown.Any(s => s.From is not null && InTime(s, r)
        && s.Text.Split('\n').Prepend(s.Text).Any(l => Normal(l).Length > 0 && Similarity(l, r.Text) >= 0.6));

    /// <summary>The best unused reading of <paramref name="text"/> on screen with <paramref name="shown"/>, or -1.</summary>
    private static int Best(Shown shown, string text, IReadOnlyList<Reading> read, bool[] used)
    {
        var (best, bestScore) = (-1, 0.0);
        var figures = MatchFigures(text);
        for (var k = 0; k < read.Count; k++)
        {
            if (used[k] || !InTime(shown, read[k])) continue;
            if (!figures.SequenceEqual(MatchFigures(read[k].Text))) continue;
            var score = Similarity(text, read[k].Text);
            if (score > bestScore) (best, bestScore) = (k, score);
        }
        return bestScore >= 0.6 ? best : -1;
    }

    private static bool InTime(Shown s, Reading r, double slack = Slack) =>
        r.From is not { } at || s.Intervals.Length == 0 || s.Intervals.Any(iv => at >= iv[0] - slack && at <= iv[1] + slack);

    /// <summary>
    /// 1 for the same words in order; containment counts most of that when the shorter is at least half the longer;
    /// otherwise the share of words in common. Compared in <see cref="Canon"/> form, so <c>b²</c> and <c>b^2</c> agree.
    /// </summary>
    /// <remarks>Containment used to count at any length, and a split-off fragment, <c>2</c>, matched the line
    /// <c>aₙ = a₁ + (n − 2)d</c> (equation probe, 2026-10-23): a short reading inside a long line is not a reading of it.</remarks>
    internal static double Similarity(string a, string b)
    {
        var (na, nb) = (Normal(Canon(a)), Normal(Canon(b)));
        if (na.Length == 0 || nb.Length == 0) return 0;
        if (na == nb) return 1;
        // The same characters spaced differently: an equation's thin space, x² dx and x²dx. The figures are compared apart.
        if (na.Replace(" ", "") == nb.Replace(" ", "")) return 0.95;
        var ratio = (double)Math.Min(na.Length, nb.Length) / Math.Max(na.Length, nb.Length);
        if (ratio >= 0.5 && (na.Contains(nb, StringComparison.Ordinal) || nb.Contains(na, StringComparison.Ordinal)))
            return 0.6 + 0.4 * ratio;
        return Words(a, b);
    }

    /// <summary>The share of words two texts have in common, in <see cref="Canon"/> form.</summary>
    internal static double Words(string a, string b)
    {
        var (wa, wb) = (Normal(Canon(a)).Split(' ').ToHashSet(), Normal(Canon(b)).Split(' ').ToHashSet());
        return wa.Count == 0 || wb.Count == 0 ? 0 : wa.Intersect(wb).Count() / (double)wa.Union(wb).Count();
    }

    /// <summary>
    /// The figures a reader would compare, in <see cref="Canon"/> form and with their signs: <c>mc²</c> has the figure 2, so
    /// <c>mc³</c> is a different figure, and <c>−1</c> is not <c>1</c>. A minus is a sign when it is attached to the number
    /// and not to a word or number before it: <c>−1</c>, <c>(−3</c>, but not <c>n − 1</c> or <c>2016-19</c>. Sourcing keeps
    /// <see cref="Figures"/>, unsigned, where an exponent is not a claim and a page saying "fell 3%" sources −3%.
    /// </summary>
    /// <remarks>Unsigned, an axes film read the y axis's −1 as 1 and the check counted it seen (2026-10-23): a loss read as a
    /// gain would have passed the same way.</remarks>
    internal static string[] MatchFigures(string? text) =>
        [.. SignedFigure.Matches(Canon(text)).Select(m => m.Value.Replace(",", "").Replace("$", "").TrimEnd('.'))];

    /// <summary>
    /// A text with Unicode scripts spelled out and the minus sign as a hyphen: <c>x¹⁰ − aₙ</c> is <c>x^10 - a_n</c>. The
    /// linear form of an equation writes scripts as script characters, and a reader writes <c>^</c>; both compare alike.
    /// </summary>
    internal static string Canon(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length + 8);
        char? mode = null;
        foreach (var c in text)
        {
            char? mark = null;
            var plain = c;
            if (Superscript.TryGetValue(c, out var sup)) (mark, plain) = ('^', sup);
            else if (Subscript.TryGetValue(c, out var sub)) (mark, plain) = ('_', sub);
            if (mark is not null && mark != mode) sb.Append(mark.Value);
            sb.Append(plain == '−' ? '-' : plain);
            mode = mark;
        }
        return sb.ToString();
    }

    /// <summary>A text as compared: no case, accents or punctuation, straight quotes, single spaces.</summary>
    internal static string Normal(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(c) || c is '%' or '$' or '.' ? char.ToLowerInvariant(c) : ' ');
        }
        // A figure and a word meet at a token boundary: 2dx is 2 dx, as x² dx is, so a thin space read or not is one reading.
        var split = Regex.Replace(sb.ToString(), @"(?<=\d)(?=\p{L})|(?<=\p{L})(?=\d)", " ");
        return Regex.Replace(Regex.Replace(split, @"(?<!\d)\.|\.(?!\d)", " "), @"\s+", " ").Trim();
    }

    /// <summary>
    /// Whether a text is in a script the reader cannot be trusted to read: with <paramref name="nemotron"/> (the Nemotron
    /// reader), Arabic and Hindi's Devanagari; with Gemini, none. In the language probe (2026-10-27) Nemotron read a correctly
    /// drawn Arabic heading as different words, and on becool3's Hindi film (2026-10-28) it read the credits as unrelated
    /// sentences, so a match or a miss in those scripts says nothing about the film. Such a text is <c>unchecked</c> rather
    /// than missed, and a reading of it is a stray of kind <c>'unreadable script'</c>: the studio's own eye on the frame is the
    /// check. Gemini read the same Hindi film almost exactly, and in the Arabic probe (2026-10-29) read six correct Arabic
    /// lines exactly and five of six deliberately wrong ones as drawn, a reversed line included; it corrected one transposed
    /// letter pair, a typo the read-back's word tolerance passes in any script.
    /// </summary>
    internal static bool Unreadable(string? text, bool nemotron = false) =>
        nemotron && (text ?? "").Any(c => (c is >= '؀' and <= 'ۿ' or >= 'ݐ' and <= 'ݿ' or >= 'ࢠ' and <= 'ࣿ'
            or >= 'ﭐ' and <= '﷿' or >= 'ﹰ' and <= '﻿' or >= 'ऀ' and <= 'ॿ') && char.IsLetter(c));

    /// <summary>
    /// A text with no letter or digit, a lone "=" or "→" between two equations: a reader names none of these, so one not
    /// read is not missed. Riemann Hypothesis 2 had six "=" counted missed (2026-11-24).
    /// </summary>
    internal static bool Symbol(string? text) => !(text ?? "").Any(char.IsLetterOrDigit);

    /// <summary>What the summary says when texts were left unchecked for their script, <paramref name="scripts"/> naming them.</summary>
    internal static string UncheckedNote(int count, string piece, string scripts = "Arabic or Hindi") => count == 0 ? ""
        : $" {count} text{(count == 1 ? " is" : "s are")} in {scripts}, which the reader cannot be trusted to read: {(count == 1 ? "it is" : "they are")} "
          + $"unchecked, not missed. Look at each in its {piece} yourself and compare it with the line as set, and say in direction.md "
          + $"that the {scripts} was checked by eye and by translation back, not by the read-back.";

    /// <summary>The figures in a text, commas dropped, in order: "$40.4 billion (282 million)" is 40.4 and 282.</summary>
    internal static string[] Figures(string? text) =>
        [.. Figure.Matches(text ?? "").Select(m => m.Value.Replace(",", "").TrimEnd('.'))];

    /// <summary>A text with each figure as <c>#</c>: the shape a misread figure keeps. "Grew 2,205.8%" is "grew #%".</summary>
    internal static string Shape(string? text) => Figure.Replace(Normal(Canon(text)), "#");
    #endregion

    #region Fields
    /// <summary>How far a reading's time may sit outside a text's interval: the watcher samples about once a second.</summary>
    internal const double Slack = 1.5;

    /// <summary>How far an exact reading may sit outside its text's interval and still be that text (<see cref="Match"/>).</summary>
    internal const double DriftSlack = 4;

    /// <summary>How many exact readings must agree on a jump in the watcher's times before it is moved (<see cref="Realign"/>).</summary>
    internal const int MinShiftRun = 3;

    /// <summary>How many jumps one reading may be realigned at (<see cref="Realign"/>).</summary>
    internal const int MaxShifts = 3;

    /// <summary>What a clock-written time is multiplied by before it is read as minutes and seconds (<see cref="Clock"/>).</summary>
    private static readonly double[] ClockScales = [1, 10, 100];

    private static readonly Dictionary<char, char> Superscript = new()
    {
        ['⁰'] = '0', ['¹'] = '1', ['²'] = '2', ['³'] = '3', ['⁴'] = '4', ['⁵'] = '5', ['⁶'] = '6', ['⁷'] = '7', ['⁸'] = '8', ['⁹'] = '9',
        ['⁺'] = '+', ['⁻'] = '-', ['⁼'] = '=', ['⁽'] = '(', ['⁾'] = ')', ['ⁿ'] = 'n', ['ⁱ'] = 'i',
    };

    private static readonly Dictionary<char, char> Subscript = new()
    {
        ['₀'] = '0', ['₁'] = '1', ['₂'] = '2', ['₃'] = '3', ['₄'] = '4', ['₅'] = '5', ['₆'] = '6', ['₇'] = '7', ['₈'] = '8', ['₉'] = '9',
        ['₊'] = '+', ['₋'] = '-', ['₌'] = '=', ['₍'] = '(', ['₎'] = ')', ['ₐ'] = 'a', ['ₑ'] = 'e', ['ₕ'] = 'h', ['ᵢ'] = 'i', ['ⱼ'] = 'j',
        ['ₖ'] = 'k', ['ₗ'] = 'l', ['ₘ'] = 'm', ['ₙ'] = 'n', ['ₒ'] = 'o', ['ₚ'] = 'p', ['ᵣ'] = 'r', ['ₛ'] = 's', ['ₜ'] = 't', ['ᵤ'] = 'u',
        ['ᵥ'] = 'v', ['ₓ'] = 'x',
    };

    private static readonly Regex Figure = new(@"\d[\d,]*(?:\.\d+)?", RegexOptions.Compiled);

    /// <summary>A figure with its sign, which may stand before a currency symbol: <c>−1</c>, <c>−$974</c>.</summary>
    private static readonly Regex SignedFigure = new(@"(?:(?<![\w.)\]}])-\$?)?\d[\d,]*(?:\.\d+)?", RegexOptions.Compiled);
    #endregion
}

/// <summary>
/// A still's read-back: what the reader read against the lines the canvas drew. No time to place a reading, so a reading
/// is placed by its words; the reader may list a repeated line once, so each distinct text needs reading once.
/// </summary>
internal static class ImageReadBack
{
    /// <summary>
    /// Each distinct text's reading, or null when none matched; and each reading that matched nothing. A reading matches a
    /// text whose words it shares and whose figures it has exactly, as on film. A reading that runs several drawn lines
    /// together (a wrapped paragraph, or a table row read across its columns) reads every line it contains, and is a stray
    /// only if it carries a figure none of the drawn lines it contains has. A text not read gets the reading closest to it,
    /// for the agent to judge: <c>ORORO</c> read as <c>OROO</c> is a size fault, not an absence.
    /// </summary>
    internal static (string?[] Seen, string?[] Closest, FilmReadBack.Unmatched[] Strays) Match(IReadOnlyList<string> texts, IReadOnlyList<string> read)
    {
        var used = new bool[read.Count];
        var seen = new string?[texts.Count];
        var padded = read.Select(r => " " + FilmReadBack.Normal(FilmReadBack.Canon(r)) + " ").ToArray();
        // Contained, and every one of the line's figures, signs included, is among the reading's: −1 is not inside "1".
        var readFigures = read.Select(FilmReadBack.MatchFigures).ToArray();
        bool Contains(int k, int i) =>
            padded[k].Contains(" " + FilmReadBack.Normal(FilmReadBack.Canon(texts[i])) + " ", StringComparison.Ordinal)
            && FilmReadBack.MatchFigures(texts[i]).All(readFigures[k].Contains);

        // Longest first, so a heading is not taken by a reading of a one-word label inside it.
        foreach (var i in Enumerable.Range(0, texts.Count).OrderByDescending(i => FilmReadBack.Normal(texts[i]).Length))
        {
            var figures = FilmReadBack.MatchFigures(texts[i]);
            var (best, score) = (-1, 0.0);
            for (var k = 0; k < read.Count; k++)
            {
                if (used[k] || !figures.SequenceEqual(FilmReadBack.MatchFigures(read[k]))) continue;
                var s = FilmReadBack.Similarity(texts[i], read[k]);
                if (s > score) (best, score) = (k, s);
            }
            if (score >= 0.6) (used[best], seen[i]) = (true, read[best]);
        }

        for (var i = 0; i < texts.Count; i++)
        {
            if (seen[i] is not null) continue;
            var k = Enumerable.Range(0, read.Count).FirstOrDefault(k => Contains(k, i), -1);
            if (k >= 0) seen[i] = read[k];
        }

        // Every drawn line a reading contains explains it, whether or not that line was also read elsewhere: the reader
        // lists a table's figures on their own and again inside each row.
        var strays = new List<FilmReadBack.Unmatched>();
        for (var k = 0; k < read.Count; k++)
        {
            if (used[k]) continue;
            var reading = new FilmReadBack.Reading(read[k], null, null);
            var shape = " " + FilmReadBack.Shape(read[k]) + " ";
            var contained = Enumerable.Range(0, texts.Count).Where(i => Contains(k, i)).ToArray();
            var have = contained.SelectMany(i => FilmReadBack.MatchFigures(texts[i])).ToList();
            var extra = FilmReadBack.MatchFigures(read[k]).Where(f => !have.Remove(f)).ToArray();
            if (contained.Length > 0 && extra.Length == 0) continue;

            // Beside the drawn figure whose shape it carries, unread first; else the line it most resembles.
            var shaped = Enumerable.Range(0, texts.Count).Where(i => FilmReadBack.MatchFigures(texts[i]).Length > 0
                    && shape.Contains(" " + FilmReadBack.Shape(texts[i]) + " ", StringComparison.Ordinal))
                .OrderBy(i => seen[i] is null ? 0 : 1).ThenByDescending(i => FilmReadBack.Shape(texts[i]).Length).ToArray();
            var near = shaped.Length > 0 ? texts[shaped[0]]
                : contained.Length > 0 ? texts[contained[0]]
                : texts.Select(t => (t, score: FilmReadBack.Words(t, read[k]))).Where(p => p.score >= 0.5)
                    .OrderByDescending(p => p.score).Select(p => p.t).FirstOrDefault();
            strays.Add(new(reading, near, near is not null && (extra.Length > 0 || FilmReadBack.MatchFigures(near).Length > 0) ? "different figure" : "never set"));
        }

        var closest = texts.Select((t, i) => seen[i] is not null ? null : Closest(t, read)).ToArray();
        return (seen, closest, [.. strays]);
    }

    /// <summary>The reading carrying most of a text's words, at least half of them; null when none does.</summary>
    private static string? Closest(string text, IReadOnlyList<string> read)
    {
        var words = FilmReadBack.Normal(text).Split(' ').ToHashSet();
        return read.Select(r => (r, share: words.Intersect(FilmReadBack.Normal(r).Split(' ')).Count() / (double)words.Count))
            .Where(p => p.share >= 0.5).OrderByDescending(p => p.share).ThenByDescending(p => FilmReadBack.Similarity(text, p.r))
            .Select(p => p.r).FirstOrDefault();
    }
}

/// <summary>
/// Readings of mathematics, made comparable with the equations that were set: the reader writes LaTeX, the record holds the
/// linear form, and both go through the same parser and linearizer (<see cref="EquationLayout.LinearFromLatex"/>).
/// </summary>
/// <remarks>
/// Measured 2026-10-23 on Nebius: Nemotron transcribed twelve typeset equations as exact LaTeX down to 16 px, reported
/// twelve deliberately wrong ones as drawn rather than as the textbook forms, and in one run of two split built-up
/// equations into visual rows (<c>x = \frac{-b \pm \sqrt{b^2 - 5ac}</c>, then <c>2a</c>). A fragment that will not parse
/// alone is joined to the next reading when together they do.
/// </remarks>
internal static partial class MathReading
{
    /// <summary>
    /// Each reading as shown (<c>Raw</c>, with a joined fragment's lines), as compared (<c>Compare</c>), and which readings
    /// it came from (<c>First</c>, and <c>Last</c> when a fragment was joined to the next).
    /// </summary>
    internal static List<(string Raw, string Compare, int First, int Last)> Prepare(IReadOnlyList<string> read)
    {
        var prepared = new List<(string Raw, string Compare, int First, int Last)>();
        read = [.. read.Select(Unwrap)];
        for (var i = 0; i < read.Count; i++)
        {
            var r = read[i];
            if (!LooksLikeMath(r)) { prepared.Add((r, r, i, i)); continue; }
            // Delimiters still inside once the outer ones are off: words with mathematics among them, not one equation.
            if (r.Contains('$') || r.Contains(@"\(", StringComparison.Ordinal)) { prepared.Add((r, Symbols(r), i, i)); continue; }
            if (EquationLayout.LinearFromLatex(r) is { } linear && !Incomplete(r)) { prepared.Add((r, linear, i, i)); continue; }
            if (i + 1 < read.Count && Join(r, read[i + 1]) is { } joined && EquationLayout.LinearFromLatex(joined) is { } whole)
            {
                prepared.Add((r + "\n" + read[i + 1], whole, i, i + 1));
                i++;
                continue;
            }
            prepared.Add((r, EquationLayout.LinearFromLatex(r) ?? Symbols(r), i, i));
        }
        // A reading of a symbol alone (∅, =) is neither a match nor a stray, as a text with no letter or digit is never missed.
        prepared.RemoveAll(p => FilmReadBack.Symbol(p.Compare));
        return prepared;
    }

    /// <summary>
    /// A reading in LaTeX that will not parse as one equation, written in the symbols the piece sets: <c>A \cap B</c> is
    /// <c>A ∩ B</c>, <c>\emptyset</c> is <c>∅</c>, <c>\{4, 5\}</c> is <c>{4, 5}</c>, and <c>$A'$ and $B$</c> loses its
    /// delimiters and keeps its words.
    /// </summary>
    /// <remarks>
    /// lessonsets1 (2026-12-01), a lesson on set notation: the film set "∅" and "A ∩ B, A ∪ B and A′" as text, and the
    /// watcher wrote them as <c>\emptyset</c> and <c>A \cap B$, $A \cup B$ and $A'</c>. Prose around the mathematics will not
    /// parse, so the reading was compared as written, its "cap" and "cup" words the set text never had.
    /// </remarks>
    internal static string Symbols(string reading)
    {
        var s = reading.Replace(@"\$", "\u0001");
        s = Styled().Replace(s, "$1");                                      // \text{ and }, \mathrm{d}: the words themselves
        s = Spacing().Replace(s, " ");                                      // \; \, \quad
        s = Escaped().Replace(s, "$1");                                     // \{ \} \% \&
        s = Command().Replace(s, m => LatexSymbols.TryGetValue(m.Groups[1].Value, out var symbol) ? symbol : m.Value);
        s = Regex.Replace(s, @"\^\{?′\}?", "′");                             // A^{\prime}, A^\prime
        s = Regex.Replace(s, @"\\[()\[\]]|\$", "");                          // the delimiters, inline or display
        return Regex.Replace(s.Replace("\u0001", "$"), @"[ \t]{2,}", " ").Trim();
    }

    /// <summary>A command, a superscript, or a braced subscript: <c>\frac</c>, <c>b^2</c>, <c>x_{i}</c>.</summary>
    internal static bool LooksLikeMath(string reading) => EquationCheck.LooksLikeMath(reading);

    /// <summary>A reading as the reader meant it: delimiters off, JSON-eaten commands put back (see <c>EquationCheck.Unwrap</c>).</summary>
    internal static string Unwrap(string reading) => EquationCheck.Unwrap(reading);

    /// <summary>Unclosed braces, or a <c>\frac</c> with its numerator and no denominator: a fragment of a built-up equation.</summary>
    internal static bool Incomplete(string reading) => Depth(reading) > 0 || HalfFraction(reading);

    /// <summary>The fragment closed and the next reading set as what it lacks: a denominator, or the rest of a group.</summary>
    internal static string? Join(string fragment, string next)
    {
        var depth = Depth(fragment);
        if (depth < 0) return null;
        var closed = fragment + new string('}', depth);
        return HalfFraction(closed) ? closed + "{" + next + "}" : depth > 0 ? closed + " " + next : null;
    }

    private static int Depth(string s)
    {
        var depth = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length && s[i + 1] is '{' or '}') { i++; continue; }
            if (s[i] == '{') depth++;
            else if (s[i] == '}') depth--;
        }
        return depth;
    }

    /// <summary>The last <c>\frac</c> ends the text with one group: <c>= \frac{1}</c>.</summary>
    private static bool HalfFraction(string s)
    {
        var t = s.TrimEnd();
        var at = t.LastIndexOf(@"\frac", StringComparison.Ordinal);
        if (at < 0) return false;
        var i = at + 5;
        while (i < t.Length && t[i] == ' ') i++;
        if (i >= t.Length || t[i] != '{') return false;
        var depth = 0;
        for (; i < t.Length; i++)
        {
            if (t[i] == '{') depth++;
            else if (t[i] == '}' && --depth == 0) return i == t.Length - 1;
        }
        return false;
    }

    /// <summary>The LaTeX commands a reader writes for a symbol, and the symbol: what <see cref="Symbols"/> puts back.</summary>
    private static readonly Dictionary<string, string> LatexSymbols = new(StringComparer.Ordinal)
    {
        ["cap"] = "∩", ["cup"] = "∪", ["emptyset"] = "∅", ["varnothing"] = "∅", ["subset"] = "⊂", ["subseteq"] = "⊆",
        ["supset"] = "⊃", ["supseteq"] = "⊇", ["in"] = "∈", ["notin"] = "∉", ["ni"] = "∋", ["setminus"] = "∖", ["complement"] = "∁",
        ["prime"] = "′", ["times"] = "×", ["cdot"] = "·", ["div"] = "÷", ["pm"] = "±", ["mp"] = "∓", ["le"] = "≤", ["leq"] = "≤",
        ["ge"] = "≥", ["geq"] = "≥", ["ne"] = "≠", ["neq"] = "≠", ["approx"] = "≈", ["equiv"] = "≡", ["to"] = "→",
        ["rightarrow"] = "→", ["leftarrow"] = "←", ["Rightarrow"] = "⇒", ["iff"] = "⇔", ["infty"] = "∞", ["land"] = "∧",
        ["lor"] = "∨", ["neg"] = "¬", ["forall"] = "∀", ["exists"] = "∃", ["mid"] = "|", ["vert"] = "|", ["ldots"] = "…",
        ["cdots"] = "⋯", ["dots"] = "…", ["circ"] = "∘", ["angle"] = "∠", ["triangle"] = "△", ["perp"] = "⊥", ["parallel"] = "∥",
        ["degree"] = "°", ["left"] = "", ["right"] = "",
        ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ", ["epsilon"] = "ε", ["theta"] = "θ", ["lambda"] = "λ",
        ["mu"] = "μ", ["pi"] = "π", ["rho"] = "ρ", ["sigma"] = "σ", ["tau"] = "τ", ["phi"] = "φ", ["omega"] = "ω",
        ["Delta"] = "Δ", ["Sigma"] = "Σ", ["Omega"] = "Ω", ["Pi"] = "Π",
    };

    /// <summary>A styling command around words: <c>\text{ and }</c>, <c>\mathrm{d}</c>, <c>\textbf{x}</c>.</summary>
    [GeneratedRegex(@"\\(?:text|textrm|textbf|textit|mathrm|mathbf|mathit|operatorname)\s*\{([^{}]*)\}")]
    private static partial Regex Styled();

    /// <summary>A spacing command: <c>\;</c>, <c>\,</c>, <c>\:</c>, <c>\!</c>, <c>\ </c>, <c>\quad</c>, <c>\qquad</c>.</summary>
    [GeneratedRegex(@"\\(?:[;,:! ]|q?quad(?![A-Za-z]))")]
    private static partial Regex Spacing();

    /// <summary>An escaped character a reader writes for itself: <c>\{</c>, <c>\}</c>, <c>\%</c>, <c>\&amp;</c>, <c>\#</c>, <c>\_</c>.</summary>
    [GeneratedRegex(@"\\([{}%&#_])")]
    private static partial Regex Escaped();

    /// <summary>A command by name: <c>\cap</c>.</summary>
    [GeneratedRegex(@"\\([A-Za-z]+)")]
    private static partial Regex Command();
}

/// <summary>Where a text on screen came from, looked up rather than asked: the brief, a document page, Qloo, research.</summary>
internal sealed class FilmSources
{
    #region Constructors
    internal FilmSources(string? projectRoot, SessionContext? session, PhotoToolkit? photos = null)
    {
        var briefText = ReadBrief(projectRoot);
        brief = Normal(briefText);
        notation = IsMaths(projectRoot);
        briefFigures = [.. FilmReadBack.Figures(briefText)];
        pages = ReadPages(projectRoot);
        qloo = session?.Taste.All.Where(r => r.Ok)
            .SelectMany(r => r.Entities.OfType<Dictionary<string, object?>>()
                .Select(e => (Name: FilmReadBack.Normal(e.GetValueOrDefault("name") as string), r.Id)))
            .Where(x => x.Name.Length > 0).GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.First().Id) ?? [];
        // Figures taken as the brief's are, before Normal spaces out a thousands separator: matched against the normal text,
        // "$44,796 million" was "44 796 million", and anthropic_s_1_outside_cc's three 10-Q figures came back unsourced.
        research = session?.Research.All.Where(t => t.Status == "completed" && t.Result is not null)
            .Select(t => JsonSerializer.Serialize(t.Result, Unescaped) is var raw
                ? (t.Id, Text: Normal(raw), Figures: FilmReadBack.Figures(raw).ToHashSet()) : default).ToArray() ?? [];
        // A credit line Photo.of delivered is the photograph's terms, not a claim: "CC BY 4.0" is a licence's version, and
        // read as a figure it failed the read-back of a lesson that credited its portraits.
        credits = (photos ?? JsDrawingEngine.Photos)?.Library.Where(p => p.Success)
            .Select(p => (Line: Normal(p.CreditLine()), Title: p.Subject.Title ?? p.Subject.Query)).Where(c => c.Line.Length > 0)
            .GroupBy(c => c.Line).ToDictionary(g => g.Key, g => g.First().Title) ?? [];
    }
    #endregion

    #region Methods
    /// <summary>
    /// The source of a text set on screen: <c>(kind, detail)</c>, kind one of <c>scale</c> (an axis label the caller
    /// declared), <c>computed</c>, <c>brief</c>, <c>document</c>, <c>qloo</c>, <c>research</c>, <c>own words</c>, or
    /// <c>unsourced figure</c>. A text with figures is sourced figure by
    /// figure: one sentence may carry a document's figure and a computed one. Each figure is looked for on the documents'
    /// pages first, then among the figures of the <paramref name="computed"/> keys (so <c>{ 'Top 4.4%': '22 / 500' }</c>
    /// sources 4.4 wherever it is set), then research and the brief. The kind is the first of computed, document, research,
    /// brief among the figures' sources, and the detail names each.
    /// </summary>
    internal (string Kind, string? Detail) Classify(string text, IReadOnlyDictionary<string, string> computed, IReadOnlySet<string>? scale = null)
    {
        if (scale?.Contains(text.Trim()) == true) return ("scale", null);
        if (computed.TryGetValue(text, out var working) || computed.TryGetValue(text.Trim(), out working)) return ("computed", working);
        var n = Normal(text);
        if (credits.TryGetValue(n, out var pictured)) return ("photo credit", pictured);
        var figures = FilmReadBack.Figures(text);
        if (n.Length > 0 && brief.Contains(n, StringComparison.Ordinal)) return ("brief", null);
        if (qloo.TryGetValue(n, out var handle)) return ("qloo", handle);

        if (figures.Length == 0)
        {
            foreach (var (doc, number, pageText, _) in pages)
                if (n.Length >= 4 && pageText.Contains(n, StringComparison.Ordinal)) return ("document", $"{doc} p. {number}");
            foreach (var (id, body, _) in research)
                if (n.Length >= 4 && body.Contains(n, StringComparison.Ordinal)) return ("research", id);
            return ("own words", null);
        }

        // Each figure where it is found: a computed key's figure, a document's page (one page holding them all named
        // first), research, the brief.
        var computedFigures = computed.SelectMany(c => FilmReadBack.Figures(c.Key).Select(f => (f, c.Value))).GroupBy(x => x.f)
            .ToDictionary(g => g.Key, g => g.First().Value);
        var ordered = pages.OrderBy(p => figures.All(p.Figures.Contains) ? 0 : 1).ToArray();
        (string? Kind, string Where) SourceOf(string f)
        {
            // The document first: a figure on its pages is the document's, whatever a computed entry says about it.
            foreach (var p in ordered)
                if (p.Figures.Contains(f)) return ("document", $"{p.Doc} p. {p.Page}");
            if (computedFigures.TryGetValue(f, out var how)) return ("computed", $"{f} = {how}");
            foreach (var r in research)
                if (r.Figures.Contains(f)) return ("research", r.Id);
            return briefFigures.Contains(f) ? ("brief", "brief.md") : (null, f);
        }
        // In a maths explainer a single digit is notation, not a figure: the 1 in 1/n^s, the 2 in ½, k = 1, 2, 3, "Scene 3".
        // Riemann Hypothesis 2 (2026-11-24) failed its read-back on 27 such "unsourced figures"; its real facts (1859,
        // 14.135, 10¹³, $1,000,000) are all larger or decimal and still need their working or a source.
        var found = figures.Distinct().Where(f => !(notation && IsNotation(f))).Select(SourceOf).ToArray();
        if (found.Length == 0) return ("own words", "its digits are notation");

        var missing = found.Where(x => x.Kind is null).Select(x => x.Where).ToArray();
        if (missing.Length > 0) return ("unsourced figure", $"no source for {string.Join(", ", missing)}");
        var kind = new[] { "computed", "document", "research", "brief" }.First(k => found.Any(x => x.Kind == k));
        return (kind, string.Join("; ", found.Select(x => x.Where).Distinct()));
    }

    /// <summary>
    /// Whether the text itself is found, not only its figures: declared a scale, a computed key, in the brief, a Qloo
    /// title, or on a document's page or in research word for word. A line sourced by its figures alone (the year in
    /// <c>2005 · Directed by F. Gary Gray</c>) still makes a claim in its words.
    /// </summary>
    internal bool Wholly(string text, IReadOnlyDictionary<string, string> computed, IReadOnlySet<string>? scale)
    {
        if (scale?.Contains(text.Trim()) == true || computed.ContainsKey(text) || computed.ContainsKey(text.Trim())) return true;
        var n = Normal(text);
        return n.Length > 0 && (brief.Contains(n, StringComparison.Ordinal) || qloo.ContainsKey(n) || credits.ContainsKey(n)
            || n.Length >= 4 && (pages.Any(p => p.Text.Contains(n, StringComparison.Ordinal)) || research.Any(r => r.Text.Contains(n, StringComparison.Ordinal))));
    }
    #endregion

    #region Private methods
    private static string Normal(string? text) => FilmReadBack.Normal(text);

    /// <summary>A figure that is one digit, which a maths explainer's notation is full of.</summary>
    private static bool IsNotation(string figure) => figure.Length == 1 && char.IsAsciiDigit(figure[0]);

    /// <summary>Whether the project is a maths explainer, by its <c>project.json</c>: there, single digits are notation.</summary>
    private static bool IsMaths(string? root)
    {
        var path = root is null ? null : Path.Combine(root, "project.json");
        if (path is null || !File.Exists(path)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("workflow", out var w) && w.GetString() == "math_explainer";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The brief: the director's words between its markers, or the whole file.</summary>
    private static string ReadBrief(string? root)
    {
        if (root is null) return "";
        var path = Path.Combine(root, "brief.md");
        if (!File.Exists(path)) return "";
        var text = File.ReadAllText(path);
        var (a, b) = (text.IndexOf("BRIEF-BEGIN", StringComparison.Ordinal), text.IndexOf("BRIEF-END", StringComparison.Ordinal));
        return a >= 0 && b > a ? text[a..b] : text;
    }

    /// <summary>
    /// Every page of every document in <c>documents/</c> that <c>Documents.ask</c> has read as text, from its page cache
    /// (keyed by the file's hash, as the reader keys it): the document, its page number, the page's text and figures.
    /// </summary>
    private static (string Doc, int Page, string Text, HashSet<string> Figures)[] ReadPages(string? root)
    {
        if (root is null) return [];
        var docs = Path.Combine(root, "documents");
        var cache = Path.Combine(root, ".polson", "documents", "pages");
        if (!Directory.Exists(docs) || !Directory.Exists(cache)) return [];

        var found = new List<(string, int, string, HashSet<string>)>();
        foreach (var file in Directory.EnumerateFiles(docs))
        {
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))[..32];
            var json = Path.Combine(cache, hash, "pages.json");
            if (!File.Exists(json)) continue;
            var pagesNode = JsonNode.Parse(File.ReadAllText(json))?["Pages"]?.AsArray() ?? [];
            var name = "documents/" + Path.GetFileName(file);
            for (var i = 0; i < pagesNode.Count; i++)
            {
                var text = pagesNode[i]?.GetValue<string>() ?? "";
                found.Add((name, i + 1, Normal(text), [.. FilmReadBack.Figures(text)]));
            }
        }
        return [.. found];
    }
    #endregion

    #region Fields
    private readonly string brief;
    private readonly HashSet<string> briefFigures;
    /// <summary>A maths explainer: single digits are notation there. See <see cref="Classify"/>.</summary>
    private readonly bool notation;
    private readonly (string Doc, int Page, string Text, HashSet<string> Figures)[] pages;
    private readonly Dictionary<string, string> qloo;
    private readonly (string Id, string Text, HashSet<string> Figures)[] research;
    /// <summary>Each delivered photograph's credit line, normalised, and what it pictures.</summary>
    private readonly Dictionary<string, string> credits;

    /// <summary>For reading a research result, never for writing one: its words as written, not as <c>’</c>.</summary>
    private static readonly JsonSerializerOptions Unescaped = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    #endregion
}
