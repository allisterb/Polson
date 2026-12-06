// SPDX-License-Identifier: MIT
namespace Polson.Animation;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>
/// Matched moves: layouts of named elements, in order, made into each element's keyed <c>offset</c>, <c>scale</c> and
/// <c>amount</c>, so an element in two layouts glides from one place to the other and one in only one fades or grows in
/// or out. Keynote calls it Magic Move. <c>Motion.match(states, options)</c>.
/// </summary>
/// <remarks>
/// Keying every card of a layout change by hand is where a film's moves go wrong: a key missed, a card that jumps, two
/// cards that start a frame apart. Here a layout is data, the same data a still uses (<c>Layout.tree</c>'s nodes, a
/// grid's cells), and the moves follow from it. The nodes are ordinary <see cref="MotionAnimated"/> nodes, so they key,
/// link, graph and export to <c>.sif</c> as any key does.
/// </remarks>
internal static class MotionMatch
{
    #region Methods
    /// <summary>
    /// <paramref name="states"/> is <c>[{ time, place: { name: where } }]</c>, in time order; <c>where</c> is a point
    /// (<c>[x, y]</c> or <c>{ x, y }</c>), a rectangle (its centre), or either with <c>scale</c> and <c>amount</c>
    /// (<c>{ x, y, scale: 1.2, amount: 0.4 }</c>); a state's own <c>enter</c> and <c>exit</c> override the options' for its
    /// arrivals and departures, and its <c>leaveTo: { name: where }</c> sends a departure somewhere instead of fading where
    /// it stood. <paramref name="options"/>: <c>{ duration?, ease?, stagger?, enter?, exit?, arrive?, leave?, arc? }</c>.
    /// </summary>
    /// <remarks>
    /// <c>leave: 'first'</c>, <c>arc</c> and <c>leaveTo</c> follow three rules in <i>Visualize</i> (Aaryan, 2026, MIT),
    /// <c>references/craft.md</c> "Motion", each written after the defect it names: departures before moves before
    /// arrivals, or a slot briefly holds two things; a reorder hops over its neighbours rather than passing through them;
    /// and a departure goes somewhere that says why it left. The lift is theirs too (<c>engine-c.ts</c>,
    /// <c>computeLiftArcOffset</c>: <c>peak · sin(πu)</c>); here it is keyed, so it exports to <c>.sif</c>.
    /// </remarks>
    public static Dictionary<string, object> Build(object? states, object? options)
    {
        var o = JsInterop.AsDict(options);
        foreach (var key in o?.Keys.Cast<object>().Select(k => k.ToString()!) ?? [])
            if (key is not ("duration" or "ease" or "stagger" or "enter" or "exit" or "arrive" or "leave" or "arc"))
                throw new ArgumentException($"Motion.match has no option '{key}'. Its options are duration, ease, stagger, enter, exit, arrive, leave and arc.");
        var duration = o?["duration"] is { } d ? Number(d, "Motion.match's duration") : 0.6;
        var stagger = o?["stagger"] is { } s ? Number(s, "Motion.match's stagger") : 0;
        var ease = o?["ease"] is { } e ? MotionNodeFactory.Ease(e, "Motion.match's ease") : MotionEase.Clamped;
        var enterAll = Way(o?["enter"], "enter") ?? "fade";
        var exitAll = Way(o?["exit"], "exit") ?? "fade";
        var arrive = o?["arrive"]?.ToString()?.Trim().ToLowerInvariant() ?? "after";
        var leave = o?["leave"]?.ToString()?.Trim().ToLowerInvariant() ?? "with";
        var arc = o?["arc"] switch
        {
            null or false => 0,
            true => DefaultArc,
            var a => Number(a, "Motion.match's arc"),
        };
        if (duration <= 0) throw new ArgumentException($"Motion.match's duration is above 0 seconds, not {duration}.");
        if (stagger < 0) throw new ArgumentException($"Motion.match's stagger is 0 or more seconds, not {stagger}.");
        if (arrive is not ("after" or "with")) throw new ArgumentException($"Motion.match's arrive is 'after' or 'with', not '{arrive}'.");
        if (leave is not ("with" or "first")) throw new ArgumentException($"Motion.match's leave is 'with' or 'first', not '{leave}'.");
        if (arc is < 0 or > 1) throw new ArgumentException($"Motion.match's arc is a share of each move's length, 0 to 1 (or true for {DefaultArc}), not {arc}.");

        // Each layout's schedule: when each element's move, arrival or departure starts. Those leaving start at the layout's
        // time, each a stagger after the one before it in its own layout; those moving start with them, or once they have
        // gone ('first'); those arriving start once the moves have ended ('after'), so a card never fades in over one still
        // passing through its place, or with them.
        var layouts = ReadStates(states);
        var starts = new Dictionary<string, double>[layouts.Length];
        for (var k = 0; k < layouts.Length; k++)
        {
            var (layout, before) = (layouts[k], k > 0 ? layouts[k - 1].Place : new Dictionary<string, Spot>());
            var named = layout.Place.Keys.OrderBy(n => layout.Order[n]).ToArray();
            var movers = named.Where(before.ContainsKey).ToArray();
            var leavers = before.Keys.Where(n => !layout.Place.ContainsKey(n)).OrderBy(n => layouts[k - 1].Order[n]).ToArray();
            var arrivers = named.Where(n => !before.ContainsKey(n)).ToArray();
            foreach (var name in layout.LeaveTo.Keys.Where(n => !leavers.Contains(n)))
                throw new ArgumentException($"The Motion.match state at {Seconds(layout.Time)} sends '{name}' somewhere with leaveTo, but '{name}' "
                    + (layout.Place.ContainsKey(name) ? "is in its place." : "is not in the state before it."));
            var moveAt = leave == "first" && leavers.Length > 0 ? layout.Time + (leavers.Length - 1) * stagger + duration : layout.Time;
            var moved = movers.Length == 0 ? moveAt : moveAt + (movers.Length - 1) * stagger + duration;
            var from = arrive == "after" ? moved : moveAt;
            starts[k] = movers.Select((n, i) => (n, moveAt + i * stagger))
                .Concat(leavers.Select((n, i) => (n, layout.Time + i * stagger)))
                .Concat(arrivers.Select((n, i) => (n, from + i * stagger)))
                .ToDictionary(x => x.n, x => x.Item2, StringComparer.Ordinal);
            // The next layout may not start before this one's last move ends: keys that cross make a card jump.
            var settled = starts[k].Values.Max() + duration;
            if (k + 1 < layouts.Length && layouts[k + 1].Time < settled - Instant)
                throw new ArgumentException($"Motion.match: the state at {Seconds(layouts[k + 1].Time)} starts before the moves into the one at "
                    + $"{Seconds(layout.Time)} have finished, at {Seconds(settled)}. Start it later, or shorten the duration or stagger.");
        }

        var names = layouts.SelectMany(l => l.Place.Keys).Distinct(StringComparer.Ordinal).ToArray();
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var (offset, scale, amount, lift) = (new List<Key>(), new List<Key>(), new List<Key>(), new List<Key>());
            Spot? was = null;
            for (var k = 0; k < layouts.Length; k++)
            {
                var layout = layouts[k];
                var now = layout.Place.GetValueOrDefault(name);
                if (now is null && was is null) continue;
                var from = starts[k][name];
                var to = from + duration;
                if (now is not null && was is not null)
                {
                    offset.Add(new(from, [was.X, was.Y], ease)); offset.Add(new(to, [now.X, now.Y], ease));
                    scale.Add(new(from, [was.Scale, was.Scale], ease)); scale.Add(new(to, [now.Scale, now.Scale], ease));
                    amount.Add(new(from, [was.Amount], ease)); amount.Add(new(to, [now.Amount], ease));
                    Lift(lift, was, now, from, to, arc, ease);
                }
                else if (now is not null)
                {
                    // Arriving: it is where it lands from the moment it starts to show, and jumps there unseen.
                    var enter = layout.Enter ?? enterAll;
                    Jump(offset, from, [now.X, now.Y], ease);
                    if (enter == "scale") { Jump(scale, from, [0, 0], ease); scale.Add(new(to, [now.Scale, now.Scale], ease)); }
                    else Jump(scale, from, [now.Scale, now.Scale], ease);
                    if (enter == "fade") { Jump(amount, from, [0], ease); amount.Add(new(to, [now.Amount], ease)); }
                    else if (enter == "cut") { Jump(amount, from, [0], ease); Jump(amount, from + Instant, [now.Amount], ease); }
                    else Jump(amount, from, [now.Amount], ease);
                }
                else if (was is not null)
                {
                    // Leaving: it stays where it was, or goes where leaveTo sends it, and fades, shrinks or cuts away; sent
                    // somewhere, it cuts on arriving, so the move is seen.
                    var exit = layout.Exit ?? exitAll;
                    if (layout.LeaveTo.GetValueOrDefault(name) is { } there)
                    {
                        offset.Add(new(from, [was.X, was.Y], ease)); offset.Add(new(to, [there.X, there.Y], ease));
                        Lift(lift, was, there, from, to, arc, ease);
                    }
                    if (exit == "scale") { scale.Add(new(from, [was.Scale, was.Scale], ease)); scale.Add(new(to, [0, 0], ease)); }
                    if (exit == "cut") Jump(amount, layout.LeaveTo.ContainsKey(name) ? to : from, [0], ease);
                    else { amount.Add(new(from, [was.Amount], ease)); amount.Add(new(to, [0], ease)); }
                }
                was = now;
            }
            MotionNode glide = Node(MotionType.Vector, offset);
            result[name] = new Dictionary<string, object>
            {
                ["offset"] = lift.Count == 0 ? glide
                    : new MotionAdd(MotionType.Vector, glide, Node(MotionType.Vector, lift), new MotionConstant(MotionType.Real, [1])),
                ["scale"] = Node(MotionType.Vector, scale), ["amount"] = Node(MotionType.Real, amount),
            };
        }
        return result;
    }
    #endregion

    #region Child types
    private sealed record Spot(double X, double Y, double Scale, double Amount);

    /// <summary>
    /// A state: when it starts, where each element is and in what order, how its arrivals and departures go, and where any
    /// departures are sent.
    /// </summary>
    private sealed record Layout(double Time, Dictionary<string, Spot> Place, Dictionary<string, int> Order, string? Enter, string? Exit,
        Dictionary<string, Spot> LeaveTo);

    /// <summary>A key: its time, value, and the eases on its two sides.</summary>
    private sealed record Key(double Time, double[] Value, MotionEase Before, MotionEase After)
    {
        public Key(double time, double[] value, MotionEase ease) : this(time, value, ease, ease) { }
    }
    #endregion

    #region Fields
    /// <summary>A cut's length: the key after a jump, a millisecond on, so the value changes within one frame.</summary>
    private const double Instant = 0.001;

    /// <summary><c>arc: true</c>'s lift, as a share of the move's length: two neighbours swapping pass half a pitch apart.</summary>
    private const double DefaultArc = 0.25;
    #endregion

    #region Private methods
    /// <summary>
    /// A move's lift, keyed to rise from nothing to <paramref name="arc"/> of its length at its middle and back, to the left
    /// of its travel (up for a move rightward on screen), so two elements trading places pass on opposite sides.
    /// </summary>
    private static void Lift(List<Key> lift, Spot was, Spot now, double from, double to, double arc, MotionEase ease)
    {
        var (dx, dy) = (now.X - was.X, now.Y - was.Y);
        if (arc <= 0 || dx * dx + dy * dy < 1e-9) return;
        lift.Add(new(from, [0, 0], ease));
        lift.Add(new((from + to) / 2, [dy * arc, -dx * arc], MotionEase.Clamped));
        lift.Add(new(to, [0, 0], ease));
    }

    /// <summary>
    /// A key that jumps to <paramref name="value"/> at <paramref name="time"/>: the value holds until then, as a segment with
    /// either side constant does, and goes on from it under <paramref name="after"/>.
    /// </summary>
    private static void Jump(List<Key> keys, double time, double[] value, MotionEase after)
    {
        while (keys.Count > 0 && keys[^1].Time >= time) keys.RemoveAt(keys.Count - 1);
        if (keys.Count > 0) keys[^1] = keys[^1] with { After = MotionEase.Constant };
        keys.Add(new(time, value, MotionEase.Constant, after));
    }

    private static MotionAnimated Node(MotionType type, List<Key> keys)
    {
        // Keys at one time collapse to the later; a value whose keys never change is still a keyed node, one key long.
        var kept = keys.GroupBy(k => k.Time).Select(g => g.Last()).OrderBy(k => k.Time).ToList();
        return new MotionAnimated(type, [.. kept.Select(k => new MotionWaypoint(k.Time, k.Value, k.Before, k.After, 0, 0, 0, 0))]);
    }

    private static Layout[] ReadStates(object? states)
    {
        if (states is not IList list || list.Count == 0)
            throw new ArgumentException("Motion.match(states, options?) takes a non-empty array of { time, place: { name: [x, y] } }.");
        var layouts = new List<Layout>();
        foreach (var item in list)
        {
            var d = JsInterop.AsDict(item) ?? throw new ArgumentException("Each of Motion.match's states is { time, place }.");
            foreach (var key in d.Keys.Cast<object>().Select(k => k.ToString()!))
                if (key is not ("time" or "place" or "enter" or "exit" or "leaveTo"))
                    throw new ArgumentException($"A Motion.match state has no '{key}': it is {{ time, place: {{ name: [x, y] }}, enter?, exit?, leaveTo? }}.");
            var time = d["time"] is { } t ? Number(t, "a Motion.match state's time") : throw new ArgumentException("Each Motion.match state needs its time.");
            if (layouts.Count > 0 && time <= layouts[^1].Time)
                throw new ArgumentException($"Motion.match's states are in time order; {time} s comes after {layouts[^1].Time} s.");
            // In the order the script wrote it, which sets the stagger: a JS object arrives as an ordered generic dictionary,
            // and JsInterop.AsDict's Hashtable would lose that order.
            var entries = Entries(d["place"]) ?? throw new ArgumentException($"The Motion.match state at {Seconds(time)} needs a place: {{ name: [x, y] }}.");
            var spots = new Dictionary<string, Spot>(StringComparer.Ordinal);
            var order = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (name, value) in entries)
            {
                order[name] = order.Count;
                spots[name] = ReadSpot(value, $"'{name}' at {Seconds(time)}");
            }
            var sent = d["leaveTo"] is null ? []
                : Entries(d["leaveTo"]) ?? throw new ArgumentException($"The Motion.match state at {Seconds(time)} has a leaveTo of {{ name: where }}.");
            var leaveTo = sent.ToDictionary(e => e.Key, e => ReadSpot(e.Value, $"where '{e.Key}' leaves to at {Seconds(time)}"), StringComparer.Ordinal);
            layouts.Add(new Layout(time, spots, order, Way(d["enter"], "enter"), Way(d["exit"], "exit"), leaveTo));
        }
        return [.. layouts];

        static (string Key, object? Value)[]? Entries(object? value) => value switch
        {
            IDictionary<string, object?> ordered => [.. ordered.Select(e => (e.Key, e.Value))],
            IDictionary plain => [.. plain.Cast<DictionaryEntry>().Select(e => (Key: e.Key.ToString()!, e.Value))],
            _ => null,
        };
    }

    /// <summary>Where an element is: a point, a rectangle's centre, either with a scale and an amount.</summary>
    private static Spot ReadSpot(object? value, string who)
    {
        var d = JsInterop.AsDict(value);
        double Field(string key, double fallback) => d?[key] is { } v ? Number(v, $"{who}'s {key}") : fallback;
        var (x, y) = value switch
        {
            IList { Count: 2 } p => (Number(p[0], $"{who}'s x"), Number(p[1], $"{who}'s y")),
            _ when d is not null && d.Contains("width") && d.Contains("height") =>
                (Field("x", 0) + Field("width", 0) / 2, Field("y", 0) + Field("height", 0) / 2),
            _ when d is not null && d.Contains("x") && d.Contains("y") => (Field("x", 0), Field("y", 0)),
            _ => throw new ArgumentException($"{who} is a point ([x, y] or {{ x, y }}) or a rectangle, optionally with scale and amount."),
        };
        var amount = Field("amount", 1);
        if (amount is < 0 or > 1) throw new ArgumentException($"{who}'s amount is 0 to 1, not {amount}.");
        return new Spot(x, y, Field("scale", 1), amount);
    }

    private static string Seconds(double t) => t.ToString("0.###", CultureInfo.InvariantCulture) + " s";

    /// <summary>How an element arrives or leaves, or null when unsaid.</summary>
    private static string? Way(object? value, string which)
    {
        var way = value?.ToString()?.Trim().ToLowerInvariant();
        return way is null or "fade" or "scale" or "cut"
            ? way : throw new ArgumentException($"Motion.match's {which} is 'fade', 'scale' or 'cut', not '{way}'.");
    }

    private static double Number(object? value, string who) => value switch
    {
        double d when double.IsFinite(d) => d,
        int i => i,
        float f when float.IsFinite(f) => f,
        long l => l,
        _ => throw new ArgumentException($"{who} is a finite number, not {value ?? "nothing"}."),
    };
    #endregion
}
