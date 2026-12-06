// SPDX-License-Identifier: MIT
//
// Layout.route is a port of routeOrthogonal and its helpers from Visualize, src/studio/engine-c.ts (3.2.0), rewritten in
// C#. Where it departs from the original, the comment at that place says so. The original's notice:
//
// MIT License
//
// Copyright (c) 2026 Aaryan
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.
namespace Polson.Drawing.Skia;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

public partial class LayoutToolkit
{
    #region Methods
    /// <summary>
    /// A right-angled connector from one box to another that goes round the boxes in between:
    /// <c>Layout.route(from, to, { obstacles })</c>.
    /// </summary>
    /// <remarks>
    /// <paramref name="from"/> and <paramref name="to"/> are rectangles or points (<c>[x, y]</c>, <c>{ x, y }</c>).
    /// <paramref name="options"/>: <c>{ obstacles?, fromSide?, toSide?, padding?, radius?, stub? }</c> — rectangles to keep
    /// clear of, an array or <c>Layout.tree(...).nodes</c> as it is (the two ends' own boxes are left out); the side each end
    /// leaves or arrives by, <c>'left'</c>, <c>'right'</c>, <c>'top'</c>, <c>'bottom'</c> or <c>'auto'</c> (default: the
    /// side facing the other box); the clearance kept from every obstacle (12); the radius its corners are rounded to (10);
    /// and how far it runs straight out of each side before it may turn (18, shortened between close boxes). Returns
    /// <c>{ points, path, length, midpoint, fromSide, toSide, clear }</c>: the corners as <c>[x, y]</c>, an SVG path with
    /// them rounded, its length, the point halfway along it (for a label), the sides used, and whether it misses every
    /// obstacle.
    /// <para>
    /// It tries a straight line, then the four one- and two-bend routes, scored by length plus 26 a bend; then A* over the
    /// lines the obstacles' edges make, a turn costing 28; then a detour round the outside of everything. When nothing gets
    /// through it returns the plain two-bend route with <c>clear: false</c>, where the original said nothing. The same
    /// boxes always give the same route.
    /// </para>
    /// </remarks>
    public Dictionary<string, object> Route(object from, object to, object? options = null)
    {
        var o = JsInterop.AsDict(options);
        foreach (var key in o?.Keys.Cast<object>().Select(k => k.ToString()!) ?? [])
            if (key is not ("obstacles" or "fromSide" or "toSide" or "padding" or "radius" or "stub"))
                throw new ArgumentException($"Layout.route has no option '{key}'. Its options are obstacles, fromSide, toSide, padding, radius and stub.");
        double Option(string key, double fallback) => o?[key] is { } v ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : fallback;
        var (padding, radius, stub) = (Option("padding", 12), Option("radius", 10), Option("stub", 18));
        if (padding < 0 || radius < 0 || stub < 0)
            throw new ArgumentException("Layout.route's padding, radius and stub are 0 or more.");

        var (a, b) = (Box(from, "from"), Box(to, "to"));
        var fromSide = Side(a, b, o?["fromSide"], false);
        var toSide = Side(a, b, o?["toSide"], true);
        var (start, end) = (Anchor(a, fromSide), Anchor(b, toSide));
        var (nStart, nEnd) = (Normal(fromSide), Normal(toSide));

        // The ends' own boxes, and any obstacle a port sits inside, are not obstacles to their own connector.
        var raw = Obstacles(o?["obstacles"])
            .Where(r => r.W > 0 && r.H > 0 && !Near(r, a) && !Near(r, b) && !Inside(start, r) && !Inside(end, r))
            .ToArray();

        // A stub shortened between close boxes, so the two stay clear of each other; and, departing from the original, to
        // half the room in front of its port, so it never ends inside a neighbour.
        var gap = Math.Sqrt(Square(end.X - start.X) + Square(end.Y - start.Y));
        var reach = Math.Min(stub, Math.Max(6, gap * 0.35));
        var (reachStart, reachEnd) = (Math.Min(reach, Room(start, nStart, raw) / 2), Math.Min(reach, Room(end, nEnd, raw) / 2));
        var sStart = new RoutePoint(start.X + nStart.X * reachStart, start.Y + nStart.Y * reachStart);
        var sEnd = new RoutePoint(end.X + nEnd.X * reachEnd, end.Y + nEnd.Y * reachEnd);

        // Padding gives way at the ends, again departing from the original: Layout.tree sets siblings 24 apart, so a stub
        // leaving one node stood inside its neighbour's padding and no route could start. An obstacle nearer a stub than the
        // padding is kept clear of by what room there is.
        var obstacles = raw.Select(r =>
        {
            var pad = Math.Clamp(Math.Min(Distance(sStart, r), Distance(sEnd, r)) - 1, 0, padding);
            return new RouteBox(r.X - pad, r.Y - pad, r.W + pad * 2, r.H + pad * 2);
        }).ToArray();
        var (midX, midY) = ((sStart.X + sEnd.X) / 2, (sStart.Y + sEnd.Y) / 2);

        var candidates = new List<RoutePoint[]>();
        var vertical = fromSide is "top" or "bottom";
        if (Math.Abs(start.X - end.X) < 1 && vertical) candidates.Add([start, end]);
        if (Math.Abs(start.Y - end.Y) < 1 && !vertical) candidates.Add([start, end]);
        RoutePoint[] acrossX = [start, sStart, new(midX, sStart.Y), new(midX, sEnd.Y), sEnd, end];
        RoutePoint[] acrossY = [start, sStart, new(sStart.X, midY), new(sEnd.X, midY), sEnd, end];
        RoutePoint[] cornerA = [start, sStart, new(sEnd.X, sStart.Y), sEnd, end];
        RoutePoint[] cornerB = [start, sStart, new(sStart.X, sEnd.Y), sEnd, end];
        candidates.AddRange(vertical ? [acrossY, cornerA, cornerB, acrossX] : [acrossX, cornerB, cornerA, acrossY]);

        RoutePoint[]? best = null;
        var bestScore = double.PositiveInfinity;
        void Consider(RoutePoint[] raw)
        {
            var simple = Simplify(raw);
            if (Hits(simple, obstacles)) return;
            var score = Length(simple) + Bends(simple) * BendScore;
            if (score < bestScore) (best, bestScore) = (simple, score);
        }
        foreach (var c in candidates) Consider(c);

        if (best is null && Search(sStart, sEnd, obstacles, a, b, Math.Max(padding + 12, 24)) is { Length: >= 2 } found)
        {
            var full = Simplify([start, .. found, end]);
            if (!Hits(full, obstacles)) best = full;
        }

        if (best is null)
        {
            // Round the outside of everything, on whichever side is shortest.
            var all = obstacles.Append(a).Append(b).ToArray();
            var (minX, maxX) = (Math.Min(all.Min(r => r.X), Math.Min(start.X, end.X)), Math.Max(all.Max(r => r.X + r.W), Math.Max(start.X, end.X)));
            var (minY, maxY) = (Math.Min(all.Min(r => r.Y), Math.Min(start.Y, end.Y)), Math.Max(all.Max(r => r.Y + r.H), Math.Max(start.Y, end.Y)));
            var outside = Math.Max(20, padding + 10);
            Consider([start, sStart, new(sStart.X, minY - outside), new(sEnd.X, minY - outside), sEnd, end]);
            Consider([start, sStart, new(sStart.X, maxY + outside), new(sEnd.X, maxY + outside), sEnd, end]);
            Consider([start, sStart, new(minX - outside, sStart.Y), new(minX - outside, sEnd.Y), sEnd, end]);
            Consider([start, sStart, new(maxX + outside, sStart.Y), new(maxX + outside, sEnd.Y), sEnd, end]);
        }

        var clear = best is not null;
        best ??= Simplify(acrossY);
        var length = Length(best);
        var midpoint = Along(best, length / 2);
        return new()
        {
            ["points"] = best.Select(p => (object)new[] { (float)p.X, (float)p.Y }).ToArray(),
            ["path"] = Rounded(best, radius),
            ["length"] = (float)length,
            ["midpoint"] = new[] { (float)midpoint.X, (float)midpoint.Y },
            ["fromSide"] = fromSide,
            ["toSide"] = toSide,
            ["clear"] = clear,
        };
    }
    #endregion

    #region Child types
    private readonly record struct RoutePoint(double X, double Y);

    private readonly record struct RouteBox(double X, double Y, double W, double H);
    #endregion

    #region Fields
    /// <summary>What a bend costs a candidate route, in pixels of length; and a turn on the A* grid.</summary>
    private const double BendScore = 26, TurnCost = 28;
    #endregion

    #region Methods (private)
    /// <summary>A rectangle, or a point as a rectangle of no size.</summary>
    private static RouteBox Box(object value, string which)
    {
        if (value is IList { Count: 2 } p)
            return new(Convert.ToDouble(p[0], CultureInfo.InvariantCulture), Convert.ToDouble(p[1], CultureInfo.InvariantCulture), 0, 0);
        var d = JsInterop.AsDict(value)
            ?? throw new ArgumentException($"Layout.route's {which} is a rectangle or a point ([x, y] or {{ x, y }}); got {Describe(value)}.");
        return new(Field(d, "x"), Field(d, "y"), Math.Max(0, Field(d, "width")), Math.Max(0, Field(d, "height")));
    }

    /// <summary>The obstacles: an array of rectangles, a map of them such as a tree's nodes, or one rectangle.</summary>
    private static IEnumerable<RouteBox> Obstacles(object? value)
    {
        if (value is null) return [];
        if (value is not IList && JsInterop.AsDict(value) is { } map)
            return map.Contains("width") ? [Box(value, "obstacle")] : map.Values.Cast<object?>().OfType<object>().Select(v => Box(v, "obstacle"));
        if (value is IEnumerable items and not string) return items.Cast<object?>().OfType<object>().Select(v => Box(v, "obstacle"));
        throw new ArgumentException($"Layout.route's obstacles are an array of rectangles or a map of them, as Layout.tree's nodes are; got {Describe(value)}.");
    }

    /// <summary>The side an end uses: the one given, or the one facing the other box.</summary>
    private static string Side(RouteBox from, RouteBox to, object? given, bool target)
    {
        var side = given?.ToString()?.Trim().ToLowerInvariant() ?? "auto";
        if (side is "left" or "right" or "top" or "bottom") return side;
        if (side is not "auto") throw new ArgumentException($"Layout.route's {(target ? "toSide" : "fromSide")} is 'left', 'right', 'top', 'bottom' or 'auto', not '{side}'.");
        var (dx, dy) = (to.X + to.W / 2 - (from.X + from.W / 2), to.Y + to.H / 2 - (from.Y + from.H / 2));
        return Math.Abs(dx) >= Math.Abs(dy)
            ? (dx >= 0) != target ? "right" : "left"
            : (dy >= 0) != target ? "bottom" : "top";
    }

    private static RoutePoint Anchor(RouteBox r, string side) => side switch
    {
        "left" => new(r.X, r.Y + r.H / 2),
        "right" => new(r.X + r.W, r.Y + r.H / 2),
        "top" => new(r.X + r.W / 2, r.Y),
        _ => new(r.X + r.W / 2, r.Y + r.H),
    };

    private static RoutePoint Normal(string side) => side switch
    {
        "left" => new(-1, 0),
        "right" => new(1, 0),
        "top" => new(0, -1),
        _ => new(0, 1),
    };

    private static bool Near(RouteBox a, RouteBox b) =>
        Math.Abs(a.X - b.X) < 1 && Math.Abs(a.Y - b.Y) < 1 && Math.Abs(a.W - b.W) < 1 && Math.Abs(a.H - b.H) < 1;

    private static bool Inside(RoutePoint p, RouteBox r, double eps = 1e-4) =>
        p.X > r.X + eps && p.X < r.X + r.W - eps && p.Y > r.Y + eps && p.Y < r.Y + r.H - eps;

    private static double Square(double v) => v * v;

    /// <summary>How far a point is from a rectangle; 0 inside it.</summary>
    private static double Distance(RoutePoint p, RouteBox r)
    {
        var dx = Math.Max(0, Math.Max(r.X - p.X, p.X - (r.X + r.W)));
        var dy = Math.Max(0, Math.Max(r.Y - p.Y, p.Y - (r.Y + r.H)));
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>How far a port can run straight out along <paramref name="normal"/> before it meets an obstacle.</summary>
    private static double Room(RoutePoint port, RoutePoint normal, RouteBox[] obstacles)
    {
        var room = double.PositiveInfinity;
        foreach (var r in obstacles)
        {
            // Only an obstacle across the line the stub runs along is in front of it.
            var across = normal.X != 0 ? port.Y > r.Y && port.Y < r.Y + r.H : port.X > r.X && port.X < r.X + r.W;
            if (!across) continue;
            var ahead = (normal.X, normal.Y) switch
            {
                (> 0, _) => r.X - port.X,
                (< 0, _) => port.X - (r.X + r.W),
                (_, > 0) => r.Y - port.Y,
                _ => port.Y - (r.Y + r.H),
            };
            if (ahead >= 0) room = Math.Min(room, ahead);
        }
        return room;
    }

    /// <summary>Whether a segment crosses a rectangle's open interior; running along its edge does not.</summary>
    private static bool Crosses(RoutePoint a, RoutePoint b, RouteBox r)
    {
        const double eps = 1e-3;
        var (minX, maxX, minY, maxY) = (Math.Min(a.X, b.X), Math.Max(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y));
        if (maxX <= r.X + eps || minX >= r.X + r.W - eps || maxY <= r.Y + eps || minY >= r.Y + r.H - eps) return false;
        if (Math.Abs(a.Y - b.Y) <= eps) return a.Y > r.Y + eps && a.Y < r.Y + r.H - eps;
        if (Math.Abs(a.X - b.X) <= eps) return a.X > r.X + eps && a.X < r.X + r.W - eps;

        // A slanted segment, which only the straight candidate can be: Liang-Barsky.
        var (dx, dy) = (b.X - a.X, b.Y - a.Y);
        double t0 = 0, t1 = 1;
        foreach (var (p, q) in new[] { (-dx, a.X - (r.X + eps)), (dx, r.X + r.W - eps - a.X), (-dy, a.Y - (r.Y + eps)), (dy, r.Y + r.H - eps - a.Y) })
        {
            if (Math.Abs(p) < 1e-9) { if (q < 0) return false; continue; }
            var t = q / p;
            if (p < 0) { if (t > t1) return false; t0 = Math.Max(t0, t); }
            else { if (t < t0) return false; t1 = Math.Min(t1, t); }
        }
        return t0 <= t1;
    }

    private static bool Hits(RoutePoint[] points, RouteBox[] obstacles)
    {
        for (var i = 0; i + 1 < points.Length; i++)
            foreach (var r in obstacles)
                if (Crosses(points[i], points[i + 1], r)) return true;
        return false;
    }

    /// <summary>Drops repeated points and the middle of any three in a line.</summary>
    private static RoutePoint[] Simplify(IEnumerable<RoutePoint> raw)
    {
        var kept = new List<RoutePoint>();
        foreach (var p in raw)
            if (kept.Count == 0 || Math.Sqrt(Square(p.X - kept[^1].X) + Square(p.Y - kept[^1].Y)) > 0.5) kept.Add(p);
        if (kept.Count <= 2) return [.. kept];
        var simple = new List<RoutePoint> { kept[0] };
        for (var i = 1; i < kept.Count - 1; i++)
        {
            var (a, b, c) = (simple[^1], kept[i], kept[i + 1]);
            var sameX = Math.Abs(a.X - b.X) < 0.5 && Math.Abs(b.X - c.X) < 0.5;
            var sameY = Math.Abs(a.Y - b.Y) < 0.5 && Math.Abs(b.Y - c.Y) < 0.5;
            if (!sameX && !sameY) simple.Add(b);
        }
        simple.Add(kept[^1]);
        return [.. simple];
    }

    private static double Length(RoutePoint[] points)
    {
        var total = 0d;
        for (var i = 0; i + 1 < points.Length; i++) total += Math.Sqrt(Square(points[i + 1].X - points[i].X) + Square(points[i + 1].Y - points[i].Y));
        return total;
    }

    private static int Bends(RoutePoint[] points) => Math.Max(0, points.Length - 2);

    /// <summary>The point <paramref name="distance"/> along a polyline.</summary>
    private static RoutePoint Along(RoutePoint[] points, double distance)
    {
        for (var i = 0; i + 1 < points.Length; i++)
        {
            var (a, b) = (points[i], points[i + 1]);
            var step = Math.Sqrt(Square(b.X - a.X) + Square(b.Y - a.Y));
            if (distance <= step && step > 0) return new(a.X + (b.X - a.X) * distance / step, a.Y + (b.Y - a.Y) * distance / step);
            distance -= step;
        }
        return points[^1];
    }

    /// <summary>The corners as an SVG path, each rounded by a quadratic of up to <paramref name="radius"/>.</summary>
    private static string Rounded(RoutePoint[] points, double radius)
    {
        static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
        var d = new StringBuilder($"M {N(points[0].X)} {N(points[0].Y)}");
        for (var i = 1; i < points.Length - 1; i++)
        {
            var (prev, at, next) = (points[i - 1], points[i], points[i + 1]);
            var (dx1, dy1, dx2, dy2) = (at.X - prev.X, at.Y - prev.Y, next.X - at.X, next.Y - at.Y);
            var (len1, len2) = (Math.Sqrt(dx1 * dx1 + dy1 * dy1), Math.Sqrt(dx2 * dx2 + dy2 * dy2));
            if (len1 < 1e-4 || len2 < 1e-4 || radius <= 0.1) { d.Append($" L {N(at.X)} {N(at.Y)}"); continue; }
            var r = Math.Min(radius, Math.Min(len1, len2) * 0.45);
            d.Append($" L {N(at.X - dx1 / len1 * r)} {N(at.Y - dy1 / len1 * r)}");
            d.Append($" Q {N(at.X)} {N(at.Y)} {N(at.X + dx2 / len2 * r)} {N(at.Y + dy2 / len2 * r)}");
        }
        if (points.Length > 1) d.Append($" L {N(points[^1].X)} {N(points[^1].Y)}");
        return d.ToString();
    }

    /// <summary>
    /// A* over the grid the obstacles' edges make, from stub to stub: a step costs its length, a turn <see cref="TurnCost"/>
    /// more, and no step crosses an obstacle. Null when nothing gets through within its 12,000 steps.
    /// </summary>
    /// <remarks>
    /// The original scans its open list for the lowest score; this keeps a priority queue ordered by score and then by when
    /// each state was queued, which is as deterministic and does not slow down as the grid grows.
    /// </remarks>
    private static RoutePoint[]? Search(RoutePoint start, RoutePoint end, RouteBox[] obstacles, RouteBox from, RouteBox to, double margin)
    {
        List<double> rawXs = [start.X, end.X, (start.X + end.X) / 2], rawYs = [start.Y, end.Y, (start.Y + end.Y) / 2];
        var (minX, maxX) = (Math.Min(Math.Min(start.X, end.X), Math.Min(from.X, to.X)), Math.Max(Math.Max(start.X, end.X), Math.Max(from.X + from.W, to.X + to.W)));
        var (minY, maxY) = (Math.Min(Math.Min(start.Y, end.Y), Math.Min(from.Y, to.Y)), Math.Max(Math.Max(start.Y, end.Y), Math.Max(from.Y + from.H, to.Y + to.H)));
        foreach (var r in obstacles)
        {
            rawXs.AddRange([r.X, r.X + r.W]);
            rawYs.AddRange([r.Y, r.Y + r.H]);
            (minX, maxX, minY, maxY) = (Math.Min(minX, r.X), Math.Max(maxX, r.X + r.W), Math.Min(minY, r.Y), Math.Max(maxY, r.Y + r.H));
        }
        rawXs.AddRange([minX - margin, maxX + margin]);
        rawYs.AddRange([minY - margin, maxY + margin]);
        var (xs, ys) = (Distinct(rawXs), Distinct(rawYs));

        static int Nearest(double[] values, double v)
        {
            var best = 0;
            for (var i = 1; i < values.Length; i++) if (Math.Abs(values[i] - v) < Math.Abs(values[best] - v)) best = i;
            return best;
        }
        var (sx, sy, gx, gy) = (Nearest(xs, start.X), Nearest(ys, start.Y), Nearest(xs, end.X), Nearest(ys, end.Y));

        // A state is a grid point and the direction it was reached in: 0 none yet, 1 across, 2 up or down.
        var (strideY, strideD) = (xs.Length, xs.Length * ys.Length);
        int Encode(int ix, int iy, int dir) => dir * strideD + iy * strideY + ix;
        double Heuristic(int ix, int iy) => Math.Abs(xs[gx] - xs[ix]) + Math.Abs(ys[gy] - ys[iy]);

        var g = new Dictionary<int, double>();
        var came = new Dictionary<int, int>();
        var closed = new HashSet<int>();
        var open = new PriorityQueue<int, (double F, long Seq)>();
        long seq = 0;
        var first = Encode(sx, sy, 0);
        g[first] = 0;
        open.Enqueue(first, (Heuristic(sx, sy), seq++));
        (int Dx, int Dy, int Dir)[] steps = [(1, 0, 1), (-1, 0, 1), (0, 1, 2), (0, -1, 2)];

        var found = -1;
        var limit = Math.Min(12000, strideD * 6 + 200);
        for (var iteration = 0; open.Count > 0 && iteration < limit; iteration++)
        {
            var key = open.Dequeue();
            if (!closed.Add(key)) continue;
            var (dir, rest) = (key / strideD, key % strideD);
            var (iy, ix) = (rest / strideY, rest % strideY);
            if (ix == gx && iy == gy) { found = key; break; }

            var here = new RoutePoint(xs[ix], ys[iy]);
            foreach (var (dx, dy, nextDir) in steps)
            {
                var (nx, ny) = (ix + dx, iy + dy);
                if (nx < 0 || nx >= xs.Length || ny < 0 || ny >= ys.Length) continue;
                var there = new RoutePoint(xs[nx], ys[ny]);
                if (obstacles.Any(r => Crosses(here, there, r))) continue;
                var next = Encode(nx, ny, nextDir);
                if (closed.Contains(next)) continue;
                var cost = g[key] + Math.Abs(there.X - here.X) + Math.Abs(there.Y - here.Y) + (dir != 0 && dir != nextDir ? TurnCost : 0);
                if (cost >= g.GetValueOrDefault(next, double.PositiveInfinity)) continue;
                (came[next], g[next]) = (key, cost);
                open.Enqueue(next, (cost + Heuristic(nx, ny), seq++));
            }
        }
        if (found < 0) return null;

        var path = new List<RoutePoint>();
        for (int? k = found; k is { } at; k = came.TryGetValue(at, out var prev) ? prev : null)
        {
            var rest = at % strideD;
            path.Add(new(xs[rest % strideY], ys[rest / strideY]));
        }
        path.Reverse();
        return [.. path];

        // Sorted, with values within 1.5 of the last kept dropped.
        static double[] Distinct(List<double> values)
        {
            var kept = new List<double>();
            foreach (var v in values.Where(double.IsFinite).Order())
                if (kept.Count == 0 || Math.Abs(v - kept[^1]) > 1.5) kept.Add(v);
            return [.. kept];
        }
    }
    #endregion
}
