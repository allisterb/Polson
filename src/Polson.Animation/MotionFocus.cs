namespace Polson.Animation;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

using SkiaSharp;

/// <summary>
/// Steps that light some parts of a scene and recede the rest, as <c>comp.focus(...)</c> returns them: when each step comes
/// to rest, and what is wrong with them now.
/// </summary>
/// <remarks>
/// <para>
/// After Visualize's focus steps and its emphasis rules (MIT, © 2026 Aaryan). A receded part is mixed toward the ground, not
/// faded, since a faded part shows what is behind it; 42% because their 50% dissolved light metals into the ground. And each
/// step must light something at rest: their "The reply is lost." first showed a dimmed scene with nothing lit, because the
/// loss happened mid-transition.
/// </para>
/// <para>
/// <b>Made of what the composition already has</b>: a fill in the ground's colour laid <c>onto</c> each receded group, its
/// <c>amount</c> keyed from step to step, so it exports to <c>.sif</c> as it renders. SVG cannot say <c>onto</c>; a film
/// with a focus is captured as frames. A plain layer that recedes is put in a group of its own, which changes nothing about
/// where or when it is drawn.
/// </para>
/// <para>
/// Exposed to the JavaScript sandbox. Members follow .NET naming here; Jint resolves the JS camelCase spelling onto them,
/// so a script calling <c>x.doThing()</c> reaches <c>DoThing()</c>. The camelCase form is the one documented in
/// <c>docs/Polson.core.md</c> and the studio manuals.
/// </para>
/// </remarks>
public sealed class MotionFocus
{
    #region Constructors
    internal MotionFocus(MotionLayerList stack, (double At, string[]? On)[] steps, double duration,
        Dictionary<MotionGroup, (MotionLayer Fill, double[] Values)> fills)
    {
        (this.stack, this.steps, this.duration, this.fills) = (stack, steps, duration, fills);
    }
    #endregion

    #region Properties
    /// <summary>
    /// Each step, <c>{ at, rest, on }</c>: when it starts, when it comes to rest, and the descs it lights, null for the
    /// overview with nothing receded.
    /// </summary>
    public object?[] Steps => [.. steps.Select(s => new Dictionary<string, object?>
    {
        ["at"] = s.At, ["rest"] = s.At + duration, ["on"] = s.On is null ? null : s.On.Cast<object?>().ToArray(),
    })];

    /// <summary>
    /// What is wrong with it now, as sentences; empty when nothing is. A step that lights nothing drawn when it comes to rest,
    /// one that changes nothing from the step before, and a part left lit that is not named: drawn after <c>focus</c> was
    /// called, or blending other than by compositing. Read against everything in the stack at the time this is read.
    /// </summary>
    public string[] Problems => [.. MotionLayerList.FocusProblems(stack, steps, duration, fills)];
    #endregion

    #region Fields
    private readonly MotionLayerList stack;
    private readonly (double At, string[]? On)[] steps;
    private readonly double duration;
    private readonly Dictionary<MotionGroup, (MotionLayer Fill, double[] Values)> fills;
    #endregion
}

public abstract partial class MotionLayerList
{
    #region Fields
    private const double FocusDuration = 0.4, FocusRecede = 0.42;

    private const string FocusFill = "focus: recede";
    #endregion

    #region Methods
    /// <summary>
    /// Lights the parts named and recedes the rest toward the ground, step by step: <c>focus(steps, { duration?, recede?,
    /// ground? })</c>, <c>steps</c> as <c>[{ at, on }, ...]</c> where <c>on</c> is a desc, an array of them, or null for the
    /// overview; or <c>focus(on, { at, ... })</c> for one step. Each step takes <c>duration</c> (0.4 s) to come to rest, and a
    /// receded part is mixed <c>recede</c> (0.42) of the way to <c>ground</c>, by default the colour of this stack's fill.
    /// Called once, after the scene is drawn. Returns the focus, whose <c>problems</c> say what does not read.
    /// </summary>
    public MotionFocus Focus(object? steps, object? options = null)
    {
        var o = new MotionOptions(options, "focus", "at", "duration", "recede", "ground");
        var root = Root ?? throw new InvalidOperationException("focus needs its composition.");
        if (root.Focused)
            throw new InvalidOperationException("This composition already has a focus: give focus every step in one call, [{ at, on }, ...].");
        var duration = o.Number("duration", FocusDuration);
        if (!(duration > 0)) throw new ArgumentException("focus's duration is the seconds a step takes to come to rest, above 0.");
        var recede = o.Number("recede", FocusRecede);
        if (!(recede > 0 && recede < 1))
            throw new ArgumentException("focus's recede is how far a receded part is mixed toward the ground, between 0 and 1: 0.42 by default.");

        var list = FocusSteps(steps, o);
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i].At < 0 || list[i].At > root.Duration)
                throw new ArgumentException($"focus's step at {Secs(list[i].At)} s is outside the film, 0 to {Secs(root.Duration)} s.");
            if (i > 0 && list[i].At < list[i - 1].At + duration - MotionAnimated.TimeEpsilon)
                throw new ArgumentException($"focus's step at {Secs(list[i].At)} s starts before the one at {Secs(list[i - 1].At)} s comes to rest "
                    + $"at {Secs(list[i - 1].At + duration)} s: space the steps at least duration apart, or shorten it.");
        }

        var known = new HashSet<string>();
        Descs(this);
        if (list.SelectMany(s => s.On ?? []).FirstOrDefault(n => !known.Contains(n)) is { } unknown)
            throw new ArgumentException($"focus names '{unknown}', which no layer or group here has as its desc. "
                + (known.Count > 0 ? $"The descs here are: {string.Join(", ", known.Order().Select(d => $"'{d}'"))}." : "Name each part with desc."));

        object ground = o.Has("ground") ? o.Raw("ground")!
            : layers.Concat(root.layers).OfType<MotionLayer.SolidColor>().FirstOrDefault(l => l.Blend.IsComposite)?.Color
            ?? throw new ArgumentException("focus recedes parts toward the ground's colour, and there is no fill here to take it from: give ground, "
                + "the colour behind the parts.");

        // Which part recedes at each step: whatever is not named and holds nothing named. A group holding a named part is
        // opened and its other parts recede one by one; a switch holding one is lit whole, since it shows one at a time.
        var dims = new Dictionary<MotionLayer, (MotionLayerList Stack, double[] Values)>(ReferenceEqualityComparer.Instance);
        for (var s = 0; s < list.Length; s++)
            if (list[s].On is { } on) Mark(this, s, list[s].At + duration, on.ToHashSet());

        var fills = new Dictionary<MotionGroup, (MotionLayer, double[])>();
        foreach (var (layer, (stack, values)) in dims)
        {
            var group = layer is MotionLayer.GroupLayer g ? g.Children : stack.Wrap(layer);
            var fill = new MotionLayer.SolidColor(new MotionOptions(new Hashtable
            {
                ["color"] = ground, ["amount"] = FocusKeys(list, duration, values), ["blend"] = "onto", ["desc"] = FocusFill,
            }, "focus", "color", "amount", "blend", "desc"));
            group.layers.Add(fill);
            fills[group] = (fill, values);
        }
        root.Focused = true;
        return new MotionFocus(this, list, duration, fills);

        void Descs(MotionLayerList stack)
        {
            foreach (var layer in stack.layers)
            {
                if (layer.Desc is { } d) known.Add(d);
                if (layer is MotionLayer.GroupLayer g) Descs(g.Children);
            }
        }

        void Mark(MotionLayerList stack, int s, double rest, HashSet<string> on)
        {
            foreach (var layer in stack.layers)
            {
                if (layer.Desc is { } d && on.Contains(d)) continue;
                if (layer is MotionLayer.GroupLayer g)
                {
                    if (Holds(g.Children, on))
                    {
                        if (!g.IsSwitch) Mark(g.Children, s, rest, on);
                    }
                    else if (g.Children.HasFigure(this, rest)) Dim(layer, stack, s);
                }
                else if (layer.Blend.IsComposite && stack.IsFigure(this, layer, rest)) Dim(layer, stack, s);
            }
        }

        void Dim(MotionLayer layer, MotionLayerList stack, int s)
        {
            if (!dims.TryGetValue(layer, out var d)) dims[layer] = d = (stack, new double[list.Length]);
            d.Values[s] = recede;
        }
    }
    #endregion

    #region Internal methods
    /// <summary>What a focus fails to say now: see <see cref="MotionFocus.Problems"/>.</summary>
    internal static IEnumerable<string> FocusProblems(MotionLayerList stack, (double At, string[]? On)[] steps, double duration,
        Dictionary<MotionGroup, (MotionLayer Fill, double[] Values)> fills)
    {
        var root = stack.Root!;
        var frame = SKRect.Create(root.Width, root.Height);
        var said = new HashSet<string>();
        for (var s = 0; s < steps.Length; s++)
        {
            var (at, on) = steps[s];
            var rest = at + duration;
            var what = on is null ? "the overview" : $"the focus on {string.Join(", ", on.Select(n => $"'{n}'"))}";
            if (fills.Values.All(f => f.Values[s] == (s == 0 ? 0 : f.Values[s - 1])))
                yield return $"{what} at {Secs(at)} s changes nothing: "
                    + (s == 0 ? "nothing in it recedes. " : "it lights and recedes what the step before it did. ") + "Drop the step, or name something else.";
            if (on is null) continue;

            if (!on.Any(n => stack.BoundsAt(rest, new Hashtable { ["desc"] = n, ["frame"] = true }) is { } b
                && SKRect.Create((float)(double)b["x"]!, (float)(double)b["y"]!, (float)(double)b["width"]!, (float)(double)b["height"]!).IntersectsWith(frame)))
                yield return $"{what} at {Secs(at)} s lights nothing: none of it is on the frame when the step comes to rest at {Secs(rest)} s, "
                    + "so the scene recedes with nothing lit. Draw what it names first, or start the step later.";

            // Every visible part, whether a fill above it in its group recedes it, and whether it or a group above is named.
            var seen = new Dictionary<MotionLayer, (bool Dimmed, bool Lit)>(ReferenceEqualityComparer.Instance);
            var named = on.ToHashSet();
            Walk(stack, false, false);
            foreach (var p in stack.PartsAt(rest, null).Where(p => seen.TryGetValue(p.Layer, out var w) && !w.Dimmed && !w.Lit))
            {
                var name = Name(p.Layer, p.Name);
                if (!said.Add(name)) continue;
                yield return p.Layer.Blend.IsComposite
                    ? $"{name} stays lit at {Secs(rest)} s though {what} does not name it: it was drawn after focus was called. Call focus once the scene is drawn."
                    : $"{name} stays lit at {Secs(rest)} s though {what} does not name it: it blends by '{p.Layer.Blend.Name}', so focus cannot recede it alone. "
                        + "Put it in a group with what it blends with.";
            }

            void Walk(MotionLayerList list, bool dimmed, bool lit)
            {
                var top = list is MotionGroup g && fills.TryGetValue(g, out var f) && f.Values[s] > 0 ? list.layers.IndexOf(f.Fill) : -1;
                for (var i = 0; i < list.layers.Count; i++)
                {
                    var layer = list.layers[i];
                    var d = dimmed || i < top;
                    var l = lit || layer.Desc is { } desc && named.Contains(desc);
                    if (layer is MotionLayer.GroupLayer gl) Walk(gl.Children, d, l || gl.IsSwitch && Holds(gl.Children, named));
                    else seen[layer] = (d, l);
                }
            }
        }
    }
    #endregion

    #region Private methods
    /// <summary>The steps as given, in time order: <c>[{ at, on }, ...]</c>, or one step's descs with <c>at</c> in the options.</summary>
    private static (double At, string[]? On)[] FocusSteps(object? steps, MotionOptions o)
    {
        static string[]? On(object? value, string who) => value switch
        {
            null => null,
            string s => [s],
            IList { Count: > 0 } l when l.Cast<object?>().All(x => x is string) => [.. l.Cast<string>()],
            IList { Count: 0 } => throw new ArgumentException($"{who} names nothing: give null for the overview, with nothing receded."),
            _ => throw new ArgumentException($"{who} is a desc, an array of them, or null for the overview."),
        };

        if (steps is IList list && list.Count > 0 && list.Cast<object?>().All(x => x is not string))
        {
            if (o.Has("at")) throw new ArgumentException("focus takes at in each step, { at, on }, when given steps; at in the options is for one step.");
            return [.. list.Cast<object?>().Select((x, i) => JsInterop.AsDict(x) is { } d && d.Contains("at")
                    ? (MotionTypes.Read(d["at"], MotionType.Real, $"focus's step {i}'s at")[0], On(d.Contains("on") ? d["on"] : null, $"focus's step {i}'s on"))
                    : throw new ArgumentException($"focus's step {i} is {{ at, on }}: when it starts, and the desc or descs it lights."))
                .OrderBy(x => x.Item1)];
        }
        if (steps is null) throw new ArgumentException("focus needs steps, [{ at, on }, ...], or the descs to light with { at } in the options.");
        return [(o.Number("at", 0), On(steps, "focus's on"))];
    }

    /// <summary>A fill's amount: 0 before the first step, then easing to each step's value over its duration.</summary>
    private static MotionNode FocusKeys((double At, string[]? On)[] steps, double duration, double[] values)
    {
        var keys = new List<MotionWaypoint>();
        var was = 0d;
        for (var s = 0; s < steps.Length; s++)
        {
            if (values[s] == was) continue;
            Key(steps[s].At, was);
            Key(steps[s].At + duration, values[s]);
            was = values[s];
        }
        return new MotionAnimated(MotionType.Real, keys);

        // Steps a duration apart share a key: the value there is the same either way.
        void Key(double t, double v)
        {
            if (keys.Count == 0 || Math.Abs(keys[^1].Time - t) >= MotionAnimated.TimeEpsilon)
                keys.Add(new MotionWaypoint(t, [v], MotionEase.Halt, MotionEase.Halt, 0, 0, 0, 0));
        }
    }

    /// <summary>Whether a layer here or in a group below has a desc in <paramref name="on"/>.</summary>
    private static bool Holds(MotionLayerList stack, HashSet<string> on) =>
        stack.layers.Any(l => l.Desc is { } d && on.Contains(d) || l is MotionLayer.GroupLayer g && Holds(g.Children, on));

    /// <summary>
    /// Whether a layer here draws a figure at <paramref name="time"/>, its amount aside so a part that arrives later recedes
    /// too: an outline of its own, smaller than a ground (two fifths of the frame), measured in <paramref name="frame"/>'s units.
    /// </summary>
    private bool IsFigure(MotionLayerList frame, MotionLayer layer, double time)
    {
        var (space, local, _, _) = SpaceAt(time);
        if (!frame.SpaceAt(time).Space.Plane.TryInvert(out var outer)) return false;
        using var ink = layer.Ink(TimeFor(layer, local));
        if (ink is null || ink.IsEmpty) return false;
        ink.Transform(SKMatrix.Concat(outer, space.Plane));
        var box = ink.TightBounds;
        var view = Root!.ViewRect;
        return box.Width * box.Height < view.Width * view.Height * 0.4;
    }

    /// <summary>Whether anything here or in a group below draws a figure: see <see cref="IsFigure"/>.</summary>
    private bool HasFigure(MotionLayerList frame, double time) =>
        layers.Any(l => l is MotionLayer.GroupLayer g ? g.Children.HasFigure(frame, time) : IsFigure(frame, l, time));

    /// <summary>
    /// Puts a layer in a group of its own where it stood, so a fill can be laid onto it alone; a text's handle follows it.
    /// </summary>
    private MotionGroup Wrap(MotionLayer layer)
    {
        var group = new MotionGroup(new MotionOptions(null, "focus")) { Root = Root, Parent = this };
        layers[layers.FindIndex(l => ReferenceEquals(l, layer))] = group.Layer;
        group.layers.Add(layer);
        if (layer is MotionTextLayer text)
            foreach (var handle in Root?.TextHandles ?? [])
                if ((handle as MotionText ?? (handle as MotionNumber)?.Digits) is { } t && ReferenceEquals(t.Layer, text)) t.MoveTo(group);
        return group;
    }

    private static string Secs(double v) => MotionAxes.Label(Math.Round(v, 2));
    #endregion
}
