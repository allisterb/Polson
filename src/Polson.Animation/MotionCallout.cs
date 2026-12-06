namespace Polson.Animation;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using SkiaSharp;

/// <summary>
/// A label with a hand-drawn arrow to what it names, as <c>comp.callout(...)</c> returns it: where it was put, and what it
/// covers or crosses now.
/// </summary>
/// <remarks>
/// <para>
/// <b>Made of what the composition already has</b>: a text, an outline whose <c>trimEnd</c> is keyed for the write-on, and
/// a second outline for the open head, in a group of their own. So it fades, moves, exports to <c>.sif</c> and SVG, and its
/// label is listed by <c>comp.texts()</c> and read back with the film.
/// </para>
/// <para>
/// <see cref="Problems"/> is measured when it is read, against everything in the stack then, so a check made after the
/// rest of the scene is drawn sees the rest of the scene.
/// </para>
/// <para>
/// Exposed to the JavaScript sandbox. Members follow .NET naming here; Jint resolves the JS camelCase spelling onto them,
/// so a script calling <c>x.doThing()</c> reaches <c>DoThing()</c>. The camelCase form is the one documented in
/// <c>docs/Polson.core.md</c> and the studio manuals.
/// </para>
/// </remarks>
public sealed class MotionCallout
{
    #region Constructors
    internal MotionCallout(MotionLayerList stack, MotionGroup group, MotionText label, string side, SKRect box, SKRect target,
        SKPoint tail, SKPoint tip, SKPoint[] shaft, double shown, double until, double pad, double gap)
    {
        (this.stack, Group, Label, Side, this.box, this.target, this.tail, this.tip, this.shaft, Shown, this.until, this.pad, this.gap) =
            (stack, group, label, side, box, target, tail, tip, shaft, shown, until, pad, gap);
    }
    #endregion

    #region Properties
    /// <summary>The group holding the label and the arrow, to move or fade them together.</summary>
    public MotionGroup Group { get; }

    /// <summary>The label, a text like any other.</summary>
    public MotionText Label { get; }

    /// <summary>Where the label went from the target: <c>'right'</c>, <c>'upperLeft'</c>, ..., or <c>'given'</c> for <c>at</c>.</summary>
    public string Side { get; }

    /// <summary>The label's box when drawn, <c>{ x, y, width, height }</c> in the stack's units.</summary>
    public Dictionary<string, object?> Box => new()
    {
        ["x"] = (double)box.Left, ["y"] = (double)box.Top, ["width"] = (double)box.Width, ["height"] = (double)box.Height,
    };

    /// <summary>Where the arrow starts, by the label, <c>[x, y]</c>.</summary>
    public double[] Tail => [tail.X, tail.Y];

    /// <summary>Where the arrow's head points, <c>[x, y]</c>.</summary>
    public double[] Tip => [tip.X, tip.Y];

    /// <summary>The time, in the stack's seconds, from which the label and the whole arrow are drawn.</summary>
    public double Shown { get; }

    /// <summary>
    /// What is wrong with it now, as sentences; empty when nothing is. The label outside title-safe, the label over other
    /// ink, the arrow across a text or off the frame, the arrow longer than 80% of the frame's shorter side, or painted over
    /// a shape other than its target for more than 25% of it, all while it shows, against everything in the stack at the
    /// time this is read. Shapes covering two fifths of the frame or more are taken as grounds and not counted.
    /// </summary>
    public string[] Problems => [.. MotionLayerList.CalloutProblems(stack, Group.Layer, box, target, shaft, Shown, until, pad, gap, Label, Group)];
    #endregion

    #region Fields
    private readonly MotionLayerList stack;
    private readonly SKRect box, target;
    private readonly SKPoint tail, tip;
    private readonly SKPoint[] shaft;
    private readonly double until, pad, gap;
    #endregion
}

public abstract partial class MotionLayerList
{
    #region Fields
    /// <summary>The eight sides a label can take, as unit steps with y down.</summary>
    private static readonly (string Name, double X, double Y)[] CalloutSides =
    [
        ("right", 1, 0), ("upperRight", 1, -1), ("above", 0, -1), ("upperLeft", -1, -1),
        ("left", -1, 0), ("lowerLeft", -1, 1), ("below", 0, 1), ("lowerRight", 1, 1),
    ];

    private const double CalloutFade = 0.3, CalloutHead = 0.15;

    // In the frame's shorter side, after Visualize's look checks (MIT): its worst good page, a bicycle derailleur, measured
    // 0.74 and 0.19. A leader past 0.8 no longer reads as pointing; one painted over another part for 0.25 reads as part of it.
    private const double LeaderLong = 0.8, LeaderCross = 0.25;
    #endregion

    #region Methods
    /// <summary>
    /// A label with a hand-drawn arrow that writes on to what it names:
    /// <c>{ target, text, family, weight?, size?, color?, arrowColor?, width?, at?, side?, reach?, gap?, start?, draw?, lead?,
    /// end?, bend?, rough?, seed?, desc? }</c>. <c>target</c> is a point <c>[x, y]</c>, a box <c>{ x, y, width, height }</c>
    /// (as <c>boundsAt</c> gives), or the <c>desc</c> of a layer or group here. Without <c>at</c> the label is placed on the
    /// side that keeps it inside title-safe and off other ink. Returns the callout, whose <c>problems</c> say what it still
    /// covers or crosses.
    /// </summary>
    public MotionCallout Callout(object? options)
    {
        var o = new MotionOptions(options, "callout", "target", "text", "family", "weight", "size", "color", "arrowColor", "width",
            "at", "side", "reach", "gap", "start", "draw", "lead", "end", "bend", "rough", "seed", "desc");
        var root = Root ?? throw new InvalidOperationException("callout needs its composition.");
        var view = root.ViewRect;
        var down = root.YDown ? 1d : -1d;

        // Type: the size a classroom reads by default, never below what the read-back's watcher reads (16 px at 720 lines).
        var least = view.Height * MinLabelShare;
        var size = o.Number("size", Math.Max(view.Height * 0.05, least));
        if (size < least - 1e-9)
            throw new ArgumentException($"callout's size {MotionAxes.Label(size)} is below {MotionAxes.Label(Math.Round(least, 1))}, "
                + "the smallest a viewer reads at this frame (16 px at 720 lines).");
        var color = o.Raw("color") as string ?? "#1b1b1b";
        var stroke = o.Number("width", Math.Max(2, size * 0.085));
        var gap = o.Number("gap", size * 0.35);
        var reach = o.Number("reach", size * 2.2);
        var pad = size * 0.15;

        // Timing: the label fades in, then the arrow writes on from it to the target and its head is drawn (lead 'label');
        // or the arrow first and the label after it (lead 'arrow').
        var start = o.Number("start", 0);
        var draw = o.Number("draw", 0.6);
        if (!(draw > 0)) throw new ArgumentException("callout's draw is the seconds the arrow takes to write on, above 0.");
        var lead = o.Raw("lead") as string ?? "label";
        var (labelAt, arrowAt) = lead switch
        {
            "label" => (start, start + CalloutFade * 0.8),
            "arrow" => (start + draw + CalloutHead, start),
            _ => throw new ArgumentException($"callout's lead is 'label' (the label, then the arrow to the target) or 'arrow'; '{lead}' is not."),
        };
        var headAt = arrowAt + draw;
        var shown = Math.Max(labelAt + CalloutFade, headAt + CalloutHead);
        double? end = o.Has("end") ? o.Number("end", 0) : null;
        if (end is { } e && e < shown)
            throw new ArgumentException($"callout's end, {MotionAxes.Label(e)} s, comes before it is fully drawn at {MotionAxes.Label(Math.Round(shown, 2))} s: "
                + "start it earlier, shorten draw, or end it later.");
        var until = end ?? root.Duration;

        var target = CalloutTarget(o.Raw("target"), start, shown);

        // The label measured where it would stand at the origin, so its box can be placed before it is drawn.
        var text = new Hashtable { ["text"] = o.Raw("text"), ["family"] = o.Raw("family"), ["size"] = size, ["color"] = color, ["orient"] = new[] { 0.5, 0.5 } };
        if (o.Has("weight")) text["weight"] = o.Raw("weight");
        var probe = new MotionTextLayer(new MotionOptions(text, "callout", "text", "family", "weight", "size", "color", "orient"), root.YDown, root);
        var letters = probe.Letters(0).Where(l => l.Ink.Width > 0).Select(l => l.Ink).ToList();
        if (letters.Count == 0) throw new ArgumentException("callout's text draws nothing: give it words.");
        var ink = letters.Skip(1).Aggregate(letters[0], SKRect.Union);

        // The label's box with its centre at c.
        SKRect BoxAt(SKPoint c) => SKRect.Create(c.X - ink.Width / 2, c.Y - ink.Height / 2, ink.Width, ink.Height);

        var seed = o.Has("seed") ? (int)o.Number("seed", 0) : StableHash(o.Raw("text")?.ToString() ?? "");
        var bend = o.Number("bend", 0.18);
        var rough = Math.Clamp(o.Number("rough", 0.3), 0, 1);

        SKPoint CentreOn((string Name, double X, double Y) s, double r) => new(
            (float)(target.MidX + s.X * (target.Width / 2 + r + ink.Width / 2)),
            (float)(target.MidY + s.Y * (target.Height / 2 + r + ink.Height / 2)));

        string side;
        SKPoint centre;
        if (o.Has("at"))
        {
            if (o.Has("side")) throw new ArgumentException("callout takes at (where the label's centre goes) or side, not both.");
            var at = Pair(o, "at") ?? throw new ArgumentException("callout's at is the label's centre, [x, y].");
            (side, centre) = ("given", new((float)at[0], (float)at[1]));
        }
        else
        {
            var asked = o.Raw("side") as string ?? "auto";
            var sides = asked == "auto" ? CalloutSides.Select(s => (s.Name, s.X, Y: s.Y * down)).ToArray()
                : CalloutSides.Where(s => s.Name == asked).Select(s => (s.Name, s.X, Y: s.Y * down)).ToArray();
            if (sides.Length == 0)
                throw new ArgumentException($"callout's side is 'auto' or one of {string.Join(", ", CalloutSides.Select(s => $"'{s.Name}'"))}; '{asked}' is not.");

            // Outward first: the side facing away from the frame's centre has the most room.
            var (ox, oy) = (target.MidX - view.MidX, target.MidY - view.MidY);
            var ranked = sides.OrderByDescending(s => (s.X * ox + s.Y * oy) / Math.Sqrt(s.X * s.X + s.Y * s.Y)).ToList();
            var parts = CalloutTimes(shown, until).Select(t => PartsAt(t, null)).ToList();
            var safe = SafeInStack(view, shown);
            // Each side near, then further out: a longer arrow only when nothing nearer is clear.
            var best = new[] { 1, 1.7, 2.6, 3.6 }.SelectMany((k, j) => ranked.Select((s, i) => (s, r: reach * k, rank: j * ranked.Count + i)))
                .Select(c =>
                {
                    var box = BoxAt(CentreOn(c.s, c.r));
                    var (tl, tp) = Ends(box, target, gap, o.Raw("target") is IList);
                    var shaft = Shaft(tl, tp, bend, rough, seed, down, view).Points;
                    var cost = (safe.Contains(box) ? 0 : 1e12)
                        + parts.Sum(ps => ps.Sum(p => Overlap(Grow(box, pad), p.Box)) + ps.Count(p => p.Layer is MotionTextLayer && Crosses(shaft, p.Box)) * 1e6)
                        + Overlap(Grow(box, pad), target) * 10;
                    return (c.s.Name, Centre: CentreOn(c.s, c.r), Cost: cost, c.rank);
                })
                .OrderBy(c => c.Cost).ThenBy(c => c.rank).First();
            (side, centre) = (best.Name, best.Centre);
        }

        var labelBox = BoxAt(centre);
        var (tail, tip) = Ends(labelBox, target, gap, o.Raw("target") is IList);
        var (points, curve) = Shaft(tail, tip, bend, rough, seed, down, view);

        // The parts, in a group that fades them out together at end.
        var group = Group(new Hashtable
        {
            ["desc"] = o.Raw("desc") as string ?? "callout",
            ["amount"] = end is { } fin ? Keys(MotionType.Real, (fin, 1, MotionEase.Halt), (fin + CalloutFade, 0, MotionEase.Halt)) : 1d,
        });

        text["origin"] = new double[] { centre.X - (ink.MidX), centre.Y - (ink.MidY) };
        text["amount"] = Keys(MotionType.Real, (labelAt, 0, MotionEase.Halt), (labelAt + CalloutFade, 1, MotionEase.Halt));
        var label = group.Text(text);

        var arrowColor = o.Raw("arrowColor") as string ?? color;
        group.Outline(new Hashtable
        {
            ["points"] = curve, ["width"] = stroke, ["color"] = arrowColor, ["roundTips"] = true,
            ["trimEnd"] = Keys(MotionType.Real, (arrowAt, 0, MotionEase.Halt), (headAt, 1, MotionEase.Halt)),
            ["amount"] = Shows(arrowAt),
        });

        // An open head, drawn as one stroke from wing to tip to wing, as a hand draws it.
        var (dx, dy) = Unit(tip.X - points[^2].X, tip.Y - points[^2].Y);
        var arm = Math.Max(size * 0.42, stroke * 4);
        var rnd = new Random(seed + 7);
        var spread = 28 * Math.PI / 180;
        double[] Wing(double sign)
        {
            var a = spread * (1 + rough * 0.25 * (rnd.NextDouble() - 0.5)) * sign;
            var (c, s) = (Math.Cos(a), Math.Sin(a));
            var len = arm * (1 + rough * 0.2 * (rnd.NextDouble() - 0.5));
            return [tip.X - len * (dx * c - dy * s), tip.Y - len * (dx * s + dy * c)];
        }
        group.Outline(new Hashtable
        {
            ["points"] = new object[] { Wing(1), new double[] { tip.X, tip.Y }, Wing(-1) },
            ["width"] = stroke, ["color"] = arrowColor, ["roundTips"] = true, ["sharpCusps"] = true,
            ["trimEnd"] = Keys(MotionType.Real, (headAt, 0, MotionEase.Linear), (headAt + CalloutHead, 1, MotionEase.Linear)),
            ["amount"] = Shows(headAt),
        });

        return new MotionCallout(this, group, label, side, labelBox, target, tail, tip, points, shown, until, pad, gap);

        static MotionNode Shows(double at) => Keys(MotionType.Real, (at - 0.001, 0, MotionEase.Constant), (at, 1, MotionEase.Constant));
    }
    #endregion

    #region Internal methods
    /// <summary>What a callout covers or crosses now: see <see cref="MotionCallout.Problems"/>.</summary>
    internal static IEnumerable<string> CalloutProblems(MotionLayerList stack, MotionLayer own, SKRect box, SKRect target,
        SKPoint[] shaft, double shown, double until, double pad, double gap, MotionText label, MotionGroup group)
    {
        var root = stack.Root!;
        var words = label.Text.Replace('\n', ' ');
        var shorter = Math.Min(root.ViewRect.Width, root.ViewRect.Height);

        if (label.BoundsAt(shown, new Hashtable { ["frame"] = true }) is { } b)
        {
            var (x, y, w, h) = ((double)b["x"]!, (double)b["y"]!, (double)b["width"]!, (double)b["height"]!);
            if (x < root.Width * 0.05 || y < root.Height * 0.05 || x + w > root.Width * 0.95 || y + h > root.Height * 0.95)
                yield return $"the label '{words}' runs outside title-safe (the frame less 5% on each side): it spans "
                    + $"{F(x)}, {F(y)} to {F(x + w)}, {F(y + h)} px on a {root.Width} × {root.Height} frame. Give it a side with room, or at.";
        }
        if (group.BoundsAt(shown, new Hashtable { ["frame"] = true }) is { } a)
        {
            var (x, y, w, h) = ((double)a["x"]!, (double)a["y"]!, (double)a["width"]!, (double)a["height"]!);
            if (x < 0 || y < 0 || x + w > root.Width || y + h > root.Height)
                yield return $"the callout '{words}' runs off the frame: it spans {F(x)}, {F(y)} to {F(x + w)}, {F(y + h)} px.";
        }

        // The arrow as drawn, in stretches: each one's length on the frame, and its midpoint to test against other ink.
        var fine = shaft.Zip(shaft.Skip(1)).SelectMany(s => Enumerable.Range(0, 4).Select(i => s.First + new SKPoint(
            (s.Second.X - s.First.X) * i / 4f, (s.Second.Y - s.First.Y) * i / 4f))).Append(shaft[^1]).ToArray();
        var framed = stack.SpaceAt(shown).Space.Plane.MapPoints(fine);
        var stretch = framed.Zip(framed.Skip(1), (a, b) => (double)SKPoint.Distance(a, b)).ToArray();
        var mids = fine.Zip(fine.Skip(1), (a, b) => new SKPoint((a.X + b.X) / 2, (a.Y + b.Y) / 2)).ToArray();
        if (stretch.Sum() is var length && length > LeaderLong * shorter)
            yield return $"the arrow from '{words}' is {P(length)} of the frame's shorter side long, over {P(LeaderLong * shorter)}: "
                + "that far from its target a label no longer reads as naming it. Put it nearer, with a side or a closer at.";

        // What the arrow points at is not counted against it, as it must reach into it: a shape whose ink is under the
        // target's centre or the arrow's tip, and the pieces of a target that is a group or a box.
        var aimed = Grow(target, gap);
        var probe = mids.Append(new SKPoint(target.MidX, target.MidY)).Append(shaft[^1]).ToArray();

        var covered = new Dictionary<string, double>();
        var crossed = new Dictionary<string, double>();
        var painted = new Dictionary<object, (string Name, double Length, double Time)>();
        foreach (var t in CalloutTimes(shown, until))
        {
            var over = new Dictionary<object, (string Name, bool[] Hits)>();
            var targets = new HashSet<object>();
            foreach (var p in stack.PartsAt(t, own, probe))
            {
                var name = Name(p.Layer, p.Name);
                if (Overlap(Grow(box, pad), p.Box) > 0) covered.TryAdd(name, t);
                if (p.Layer is MotionTextLayer && Crosses(shaft, p.Box)) crossed.TryAdd(name, t);
                // A shape's parts under one desc are one part; a text crossed is already said above.
                if (p.Hits is not { } hits || p.Layer is MotionTextLayer) continue;
                var key = (object?)p.Name ?? p.Layer;
                if (hits[^1] || hits[^2] || aimed.Contains(p.Box)) targets.Add(key);
                over[key] = over.TryGetValue(key, out var was) ? (name, [.. was.Hits.Zip(hits, (a, b) => a || b)]) : (name, hits);
            }
            foreach (var (key, (name, hits)) in over.Where(o => !targets.Contains(o.Key)))
                if (stretch.Select((s, i) => hits[i] ? s : 0).Sum() is var run && run > (painted.TryGetValue(key, out var most) ? most.Length : 0))
                    painted[key] = (name, run, t);
        }
        foreach (var (name, t) in covered)
            yield return $"the label '{words}' covers {name} at {F(t)} s.";
        foreach (var (name, t) in crossed)
            yield return $"the arrow from '{words}' crosses {name} at {F(t)} s.";
        foreach (var (name, run, t) in painted.Values.Where(v => v.Length > LeaderCross * shorter))
            yield return $"the arrow from '{words}' is painted over {name} for {P(run)} of the frame's shorter side at {F(t)} s, "
                + $"over {P(LeaderCross * shorter)}, and reads as part of it. Put the label on its target's open side, or give at.";

        static string F(double v) => MotionAxes.Label(Math.Round(v, 1));
        string P(double v) => $"{Math.Round(100 * v / shorter)}%";
    }

    /// <summary>
    /// Every visible shape below this stack at <paramref name="time"/> with its ink box in this stack's units and the nearest
    /// <c>desc</c> naming it, leaving out <paramref name="skip"/> and grounds (two fifths of the frame or more); with
    /// <paramref name="probe"/>, which of those points (in this stack's units) each one's ink covers, or null when its box
    /// misses them all.
    /// </summary>
    internal List<(MotionLayer Layer, string? Name, SKRect Box, bool[]? Hits)> PartsAt(double time, MotionLayer? skip, SKPoint[]? probe = null)
    {
        var parts = new List<(MotionLayer, string?, SKRect, bool[]?)>();
        if (!SpaceAt(time).Space.Plane.TryInvert(out var outer)) return parts;
        var ground = Root is { } root ? root.ViewRect.Width * root.ViewRect.Height * 0.4 : double.MaxValue;
        probe = probe is { Length: > 0 } ? probe : null;
        var reach = probe is null ? SKRect.Empty : new SKRect(probe.Min(p => p.X), probe.Min(p => p.Y), probe.Max(p => p.X), probe.Max(p => p.Y));
        Walk(this, null);
        return parts;

        void Walk(MotionLayerList stack, string? name)
        {
            foreach (var layer in stack.layers)
            {
                if (ReferenceEquals(layer, skip)) continue;
                var mine = layer.Desc ?? name;
                if (layer is MotionLayer.GroupLayer g)
                {
                    Walk(g.Children, mine);
                    continue;
                }
                var (space, local, own, visible) = stack.SpaceAt(time);
                if (!visible || stack is MotionGroup sg && !sg.Layer.Shows(own, layer) || stack.AmountAbove(time) <= 0) continue;
                var at = stack.TimeFor(layer, local);
                if (layer.AmountAt(at) <= 0) continue;
                using var ink = layer.Ink(at);
                if (ink is null || ink.IsEmpty) continue;
                ink.Transform(SKMatrix.Concat(outer, space.Plane));
                var box = ink.TightBounds;
                if (box.Width * box.Height >= ground) continue;
                var touches = probe is not null && box.Left <= reach.Right && box.Right >= reach.Left && box.Top <= reach.Bottom && box.Bottom >= reach.Top;
                parts.Add((layer, mine, box, touches ? [.. probe!.Select(q => box.Contains(q) && ink.Contains(q.X, q.Y))] : null));
            }
        }
    }
    #endregion

    #region Private methods
    /// <summary>The target as a box in this stack's units; a point is a box of no size.</summary>
    private SKRect CalloutTarget(object? value, double start, double shown)
    {
        switch (value)
        {
            case IList { Count: 2 } p:
                var (x, y) = (Convert.ToDouble(p[0], CultureInfo.InvariantCulture), Convert.ToDouble(p[1], CultureInfo.InvariantCulture));
                return new SKRect((float)x, (float)y, (float)x, (float)y);
            case string desc:
                // Where it is when the callout starts, or once the callout is drawn if it arrives meanwhile.
                var found = BoundsAt(start, new Hashtable { ["desc"] = desc }) ?? BoundsAt(shown, new Hashtable { ["desc"] = desc });
                if (found is null) throw new ArgumentException($"callout's target '{desc}' shows nothing when the callout is drawn: draw it first, or give a point.");
                return Rect(found);
            default:
                if (JsInterop.AsDict(value) is { } d && d.Contains("x") && d.Contains("width"))
                    return Rect(d);
                throw new ArgumentException("callout's target is a point [x, y], a box { x, y, width, height }, or the desc of a layer here.");
        }

        static SKRect Rect(IDictionary d)
        {
            double V(string k) => Convert.ToDouble(d[k], CultureInfo.InvariantCulture);
            return SKRect.Create((float)V("x"), (float)V("y"), (float)V("width"), (float)V("height"));
        }
    }

    /// <summary>Title-safe, the view less 5% on each side, carried into this stack's units.</summary>
    private SKRect SafeInStack(SKRect view, double time)
    {
        var safe = SKRect.Inflate(view, -view.Width * 0.05f, -view.Height * 0.05f);
        return SpaceAt(time).Space.Plane.TryInvert(out var back) ? back.MapRect(safe) : safe;
    }

    /// <summary>
    /// Where the arrow starts and ends: from the label's box toward the target, stopping <paramref name="gap"/> short of the
    /// ellipse inscribed in the target's box (a circle's rim, a word's ends), or of a point.
    /// </summary>
    private static (SKPoint Tail, SKPoint Tip) Ends(SKRect label, SKRect target, double gap, bool point)
    {
        var (ux, uy) = Unit(target.MidX - label.MidX, target.MidY - label.MidY);
        // Out of the label's box along the line to the target, then the gap.
        var hx = label.Width / 2 + gap;
        var hy = label.Height / 2 + gap;
        var s = Math.Min(Math.Abs(ux) > 1e-9 ? hx / Math.Abs(ux) : double.MaxValue, Math.Abs(uy) > 1e-9 ? hy / Math.Abs(uy) : double.MaxValue);
        var tail = new SKPoint((float)(label.MidX + ux * s), (float)(label.MidY + uy * s));

        double r = 0;
        if (!point && target.Width + target.Height > 0)
        {
            var (a, b) = (Math.Max(target.Width / 2, 1e-6), Math.Max(target.Height / 2, 1e-6));
            r = 1 / Math.Sqrt(ux * ux / (a * a) + uy * uy / (b * b));
        }
        var tip = new SKPoint((float)(target.MidX - ux * (r + gap)), (float)(target.MidY - uy * (r + gap)));
        // A label so close that the ends cross: point straight at the target's edge from the label's.
        if ((tip.X - tail.X) * ux + (tip.Y - tail.Y) * uy < gap) tip = new((float)(tail.X + ux * gap), (float)(tail.Y + uy * gap));
        return (tail, tip);
    }

    /// <summary>
    /// The shaft, a gentle cubic bowed by <paramref name="bend"/> of its length and nudged by <paramref name="rough"/>, as
    /// sampled points (for the checks) and as two spline points (for the outline).
    /// </summary>
    private static (SKPoint[] Points, object[] Curve) Shaft(SKPoint tail, SKPoint tip, double bend, double rough, int seed, double down, SKRect view)
    {
        var (dx, dy) = (tip.X - tail.X, tip.Y - tail.Y);
        var len = Math.Sqrt(dx * dx + dy * dy);
        var (ux, uy) = Unit(dx, dy);
        var (nx, ny) = (-uy, ux);
        // Bow upward on screen; a near-vertical arrow bows away from the frame's centre.
        var upward = -ny * down;
        var outward = nx * (tail.X - view.MidX) + ny * (tail.Y - view.MidY);
        var sign = Math.Abs(upward) > 0.2 ? Math.Sign(upward) : outward >= 0 ? 1 : -1;
        var rnd = new Random(seed);
        double J() => rough * len * 0.06 * (rnd.NextDouble() * 2 - 1);
        var bow = sign * bend * len;
        var c1 = new SKPoint((float)(tail.X + dx / 3 + nx * bow + J()), (float)(tail.Y + dy / 3 + ny * bow + J()));
        var c2 = new SKPoint((float)(tail.X + 2 * dx / 3 + nx * bow * 0.8 + J()), (float)(tail.Y + 2 * dy / 3 + ny * bow * 0.8 + J()));

        var points = Enumerable.Range(0, 17).Select(i =>
        {
            var t = i / 16f;
            var m = 1 - t;
            return new SKPoint(m * m * m * tail.X + 3 * m * m * t * c1.X + 3 * m * t * t * c2.X + t * t * t * tip.X,
                m * m * m * tail.Y + 3 * m * m * t * c1.Y + 3 * m * t * t * c2.Y + t * t * t * tip.Y);
        }).ToArray();

        // Synfig's tangents: the curve leaves a point toward point + t2 / 3 and reaches the next toward next − t1 / 3.
        var curve = new object[]
        {
            new Hashtable { ["point"] = new double[] { tail.X, tail.Y }, ["t1"] = new double[] { 3 * (c1.X - tail.X), 3 * (c1.Y - tail.Y) } },
            new Hashtable { ["point"] = new double[] { tip.X, tip.Y }, ["t1"] = new double[] { 3 * (tip.X - c2.X), 3 * (tip.Y - c2.Y) } },
        };
        return (points, curve);
    }

    /// <summary>The times a callout is checked at: from when it is drawn to when it goes, every quarter second, at most 40.</summary>
    private static IEnumerable<double> CalloutTimes(double shown, double until)
    {
        var span = Math.Max(0, until - shown);
        var n = (int)Math.Clamp(Math.Ceiling(span / 0.25), 1, 40);
        return Enumerable.Range(0, n + 1).Select(i => shown + span * i / n);
    }

    private static MotionAnimated Keys(MotionType type, params (double Time, double Value, MotionEase Ease)[] keys) =>
        new(type, [.. keys.Select(k => new MotionWaypoint(k.Time, [k.Value], k.Ease, k.Ease, 0, 0, 0, 0))]);

    private static (double X, double Y) Unit(double x, double y)
    {
        var l = Math.Sqrt(x * x + y * y);
        return l < 1e-9 ? (1, 0) : (x / l, y / l);
    }

    private static SKRect Grow(SKRect r, double by) => SKRect.Inflate(r, (float)by, (float)by);

    private static double Overlap(SKRect a, SKRect b) =>
        Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left)) * Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top));

    /// <summary>Whether the sampled shaft passes through a box.</summary>
    private static bool Crosses(SKPoint[] shaft, SKRect box) =>
        shaft.Zip(shaft.Skip(1)).Any(s => Enumerable.Range(0, 5).Any(i =>
        {
            var t = i / 4f;
            return box.Contains(s.First.X + (s.Second.X - s.First.X) * t, s.First.Y + (s.Second.Y - s.First.Y) * t);
        }));

    /// <summary>A shape as a sentence names it: its desc, or a text's words, or what kind of layer it is.</summary>
    private static string Name(MotionLayer layer, string? desc) => layer switch
    {
        _ when desc is not null => $"'{desc}'",
        MotionTextLayer t => $"the text '{t.Words.Replace('\n', ' ')}'",
        _ => "a " + layer.GetType().Name.Replace("Motion", "").Replace("Layer", "").ToLowerInvariant() + " with no desc",
    };

    /// <summary>A hash of the words that is the same in every process, so a callout is drawn the same way every run.</summary>
    private static int StableHash(string s) => s.Aggregate(17, (h, c) => unchecked(h * 31 + c)) & 0x7fffffff;
    #endregion
}
