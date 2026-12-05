namespace Polson.Animation;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Xml.Linq;

using Polson.Drawing.Skia;

using SkiaSharp;

/// <summary>
/// Synfig's noise distort layer: everything below it in its stack, each point pushed by two noise fields — rough edges on
/// a drawn line, a wobble, and with <c>boil</c> a wobble redrawn several times a second, as a hand redraws each frame.
/// </summary>
/// <remarks>
/// <para>
/// <b>Ported from Synfig</b> (<c>modules/mod_noise/distort.cpp</c>'s <c>NoiseDistort::point_func</c>, GPL-2-or-later),
/// on the same random noise as <see cref="MotionNoiseLayer"/>: the point in lattice units is <c>p / size × 2^detail</c>;
/// each octave adds the noise at salt <c>(detail − i)·5</c> (x) and <c>1 + (detail − i)·5</c> (y) to half the running
/// value, clamped to −1…1 (folded by <c>turbulent</c>), and halves the point; then, unless turbulent, the value is mapped
/// to 0…1, and the point read is <c>p + (v − ½)·displacement</c>. So <c>displacement</c> is the whole swing, half each
/// way. Each output pixel reads the stack at the point its raster corner maps to, bilinearly.
/// </para>
/// <para>
/// <b><c>boil</c> is ours</b>: the seed steps every <c>1 / boil</c> seconds, so the field is a new one at 8 to 12 a second
/// and holds between, the boil of hand-drawn animation. It is written to <c>.sif</c> as Synfig's seed keyed with constant
/// steps, which Synfig draws the same way.
/// </para>
/// <para>The result replaces the stack below at full <c>amount</c> (Synfig's straight blend) and fades to it at less.</para>
/// </remarks>
internal sealed class MotionNoiseDistortLayer : MotionLayer, IMotionStackFilter
{
    #region Constructors
    public MotionNoiseDistortLayer(MotionOptions o, double duration) : base(o)
    {
        if (!Blend.IsComposite)
            throw new ArgumentException($"{o.Who} replaces the stack below it, as Synfig's straight blend does; it takes amount, not blend.");
        displacement = Vector(o, "displacement", 15);
        size = MotionBlurLayer.ReadSize(o, 60);
        seed = (int)o.Number("seed", 0);
        var name = o.Has("smooth") ? o.Raw("smooth") as string ?? throw new ArgumentException($"{o.Who}'s smooth is a name: {string.Join(", ", MotionNoiseLayer.Smooths)}.") : "cosine";
        smooth = Array.IndexOf(MotionNoiseLayer.Smooths, name) is var i and >= 0 ? i
            : throw new ArgumentException($"{o.Who} has no smooth '{name}'. It takes: {string.Join(", ", MotionNoiseLayer.Smooths)}.");
        detail = (int)o.Number("detail", 4);
        if (detail is < 1 or > 10) throw new ArgumentException($"{o.Who}'s detail is the number of octaves, 1 to 10, not {detail}.");
        speed = o.Node("speed", MotionType.Real, 0d);
        turbulent = o.Bool("turbulent", false);
        boil = o.Number("boil", 0);
        if (boil is < 0 or > 60) throw new ArgumentException($"{o.Who}'s boil is how many times a second the field is redrawn, 0 (never) to 60; 8 to 12 is a hand's.");
        if (boil > 0 && o.Has("speed")) throw new ArgumentException($"{o.Who} takes boil (steps) or speed (a smooth drift), not both.");
        this.duration = duration;
    }
    #endregion

    #region Fields
    /// <summary>How far apart two boil steps' seeds are: past every salt an octave uses, so no step reuses another's field.</summary>
    private const int SeedStride = 7919;

    private readonly MotionNode displacement, size, speed;
    private readonly int seed, smooth, detail;
    private readonly bool turbulent;
    private readonly double boil, duration;
    #endregion

    #region Methods
    public override IEnumerable<MotionNode> Nodes() => [Amount, displacement, size, speed];

    protected override int SifBlendMethod => 1;

    protected override void Draw(SkiaCanvas surface, double time, double amount) =>
        throw new InvalidOperationException("A noise distort is applied by its stack, to what is below it.");

    /// <summary>The seed at a time: fixed, or stepped <c>boil</c> times a second.</summary>
    internal int SeedAt(double time) => boil > 0 ? seed + (int)Math.Floor(time * boil + 1e-9) * SeedStride : seed;

    public bool IsIdle(SKMatrix matrix, double time)
    {
        if (AmountAt(time) <= 0) return true;
        var d = displacement.Evaluate(time);
        return Math.Abs(d[0]) < 1e-10 && Math.Abs(d[1]) < 1e-10;
    }

    /// <summary>Half the swing each way, in device pixels, and a pixel for the bilinear read.</summary>
    public (int X, int Y) Margin(SKMatrix matrix, double time)
    {
        var d = displacement.Evaluate(time);
        var (sx, sy) = (Math.Sqrt(matrix.ScaleX * matrix.ScaleX + matrix.SkewY * matrix.SkewY), Math.Sqrt(matrix.SkewX * matrix.SkewX + matrix.ScaleY * matrix.ScaleY));
        var r = Math.Max(Math.Abs(d[0]) * sx, Math.Abs(d[1]) * sy) / 2;
        return ((int)Math.Ceiling(r) + 2, (int)Math.Ceiling(r) + 2);
    }

    public SkiaCanvas Apply(SkiaCanvas below, SKMatrix matrix, double time)
    {
        var amount = AmountAt(time);
        var (w, h) = (below.Width, below.Height);
        var result = new SkiaCanvas(w, h, below.SkBitmap.ColorType);
        result.SkCanvas.Clear(SKColors.Transparent);
        var sz = size.Evaluate(time);
        if (amount <= 0 || !matrix.TryInvert(out var back) || sz[0] == 0 || sz[1] == 0 || below.SkBitmap.ColorType != SKColorType.Rgba8888 && below.SkBitmap.ColorType != SKColorType.Bgra8888)
        {
            result.SkCanvas.DrawBitmap(below.SkBitmap, 0, 0);
            return result;
        }

        var d = displacement.Evaluate(time);
        var (dx, dy) = ((float)d[0], (float)d[1]);
        var (sx, sy) = ((float)sz[0], (float)sz[1]);
        var v = speed.Evaluate(time)[0];
        var mode = smooth == MotionNoiseLayer.Spline && v == 0 ? MotionNoiseLayer.FastSpline : smooth;
        var ftime = (float)(v * time);
        var scale = (float)(1 << detail);
        var s = SeedAt(time);

        var source = below.SkBitmap.GetPixelSpan().ToArray();
        var pixels = new byte[source.Length];

        // Only where there is ink, and as far around it as the field can pull it: in a group of line drawing most of the
        // frame is empty, and an empty pixel pushed anywhere stays empty.
        var reach = Margin(matrix, time).X;
        if (Inked(source, w, h) is not { } ink) return result;
        var (left, top) = (Math.Max(0, ink.Left - reach), Math.Max(0, ink.Top - reach));
        var (right, bottom) = (Math.Min(w, ink.Right + reach), Math.Min(h, ink.Bottom + reach));

        // A field is evaluated on a grid as coarse as its finest octave allows — a quarter of it, in powers of two up to 8 px
        // — and interpolated between: within about a twentieth of a pixel of the exact push. And a tile whose neighbourhood,
        // out to the swing, is one colour (a flat fill, empty ground) is that colour pushed anywhere, so it is copied: a
        // line drawing is mostly such tiles. 1080p, a frame-wide diagram: 194 ms a frame for both of roughen's layers before.
        var device = Math.Min(Math.Abs(sx) * Math.Sqrt(matrix.ScaleX * matrix.ScaleX + matrix.SkewY * matrix.SkewY),
            Math.Abs(sy) * Math.Sqrt(matrix.SkewX * matrix.SkewX + matrix.ScaleY * matrix.ScaleY)) / scale;
        var step = 1;
        while (step < 8 && step * 2 <= device / 4) step *= 2;
        const int Tile = 16;
        var (tx, ty) = ((right - left + Tile - 1) / Tile, (bottom - top + Tile - 1) / Tile);
        Parallel.For(0, tx * ty, k =>
        {
            var (x0, y0) = (left + k % tx * Tile, top + k / tx * Tile);
            var (x1, y1) = (Math.Min(x0 + Tile, right), Math.Min(y0 + Tile, bottom));
            var out32 = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
            if (Uniform(MemoryMarshal.Cast<byte, uint>(source.AsSpan()), w, h, x0 - reach, y0 - reach, x1 + reach, y1 + reach) is { } flat)
            {
                for (var row = y0; row < y1; row++) out32.Slice(row * w + x0, x1 - x0).Fill(flat);
                return;
            }

            var gw = (x1 - x0 + step - 1) / step + 1;
            var gh = (y1 - y0 + step - 1) / step + 1;
            Span<float> field = stackalloc float[gw * gh * 2];
            for (var gy = 0; gy < gh; gy++)
                for (var gx = 0; gx < gw; gx++)
                {
                    var (col, row) = (x0 + gx * step, y0 + gy * step);
                    float px = back.ScaleX * col + back.SkewX * row + back.TransX, py = back.SkewY * col + back.ScaleY * row + back.TransY;
                    (field[(gy * gw + gx) * 2], field[(gy * gw + gx) * 2 + 1]) = Field(s, mode, px / sx * scale, py / sy * scale, ftime);
                }

            for (var row = y0; row < y1; row++)
            {
                var gy = Math.DivRem(row - y0, step, out var ry);
                var fy = (float)ry / step;
                for (var col = x0; col < x1; col++)
                {
                    var gx = Math.DivRem(col - x0, step, out var rx);
                    var at = (gy * gw + gx) * 2;
                    var (vx, vy) = (field[at], field[at + 1]);
                    if (step > 1)
                    {
                        var fx = (float)rx / step;
                        var (b, c, e) = (at + 2, at + gw * 2, at + gw * 2 + 2);
                        vx = (vx * (1 - fx) + field[b] * fx) * (1 - fy) + (field[c] * (1 - fx) + field[e] * fx) * fy;
                        vy = (vy * (1 - fx) + field[b + 1] * fx) * (1 - fy) + (field[c + 1] * (1 - fx) + field[e + 1] * fx) * fy;
                    }
                    // The raster corner in the layer's units, pushed by the field, and back to device pixels.
                    float px = back.ScaleX * col + back.SkewX * row + back.TransX, py = back.SkewY * col + back.ScaleY * row + back.TransY;
                    var (qx, qy) = (px + (vx - 0.5f) * dx, py + (vy - 0.5f) * dy);
                    var ix = matrix.ScaleX * qx + matrix.SkewX * qy + matrix.TransX;
                    var iy = matrix.SkewY * qx + matrix.ScaleY * qy + matrix.TransY;
                    Sample(source, w, h, ix, iy, pixels.AsSpan((row * w + col) * 4, 4));
                }
            }
        });

        // Straight blend on premultiplied colour: (distorted − below)·amount + below. At full amount the pushed pixels are the
        // result, written straight into it: through a bitmap of their own and a draw, they cost 11 ms a 1080p frame more.
        if (amount >= 1)
        {
            pixels.AsSpan().CopyTo(result.SkBitmap.GetPixelSpan());
            result.SkBitmap.NotifyPixelsChanged();
            return result;
        }
        using var distorted = new SKBitmap(new SKImageInfo(w, h, below.SkBitmap.ColorType, SKAlphaType.Premul));
        pixels.CopyTo(distorted.GetPixelSpan());
        distorted.NotifyPixelsChanged();
        using var fade = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round((1 - amount) * 255)) };
        result.SkCanvas.DrawBitmap(below.SkBitmap, 0, 0, fade);
        using var add = new SKPaint { Color = SKColors.White.WithAlpha((byte)Math.Round(amount * 255)), BlendMode = SKBlendMode.Plus };
        result.SkCanvas.DrawBitmap(distorted, 0, 0, add);
        return result;
    }

    public override XElement ToSif(SifWriter sif) => Element("noise_distort", "0.0", sif,
        sif.Param("displacement", displacement),
        sif.Param("size", size),
        SifWriter.Param("seed", SifSeed()),
        SifWriter.Param("smooth", new XElement("integer", new XAttribute("value", smooth))),
        SifWriter.Param("detail", new XElement("integer", new XAttribute("value", detail))),
        sif.Param("speed", speed),
        SifWriter.Param("turbulent", SifWriter.Bool(turbulent)));

    public override XElement ToSvg(SvgAnimationWriter svg, MotionTimeMap map) =>
        throw new InvalidOperationException($"The noise distort{(Desc is null ? "" : $" '{Desc}'")} cannot be written as animated SVG. "
            + "Write a .sif, or capture the composition as frames.");
    #endregion

    #region Private methods
    /// <summary><c>point_func</c>'s octave loop: the two field values at a lattice point, 0…1 (or folded, when turbulent).</summary>
    private (float X, float Y) Field(int s, int mode, float x, float y, float t)
    {
        float vx = 0, vy = 0;
        for (var i = 0; i < detail; i++)
        {
            vx = Math.Clamp(MotionNoiseLayer.Noise(s, mode, (detail - i) * 5, x, y, t) + vx * 0.5f, -1f, 1f);
            vy = Math.Clamp(MotionNoiseLayer.Noise(s, mode, 1 + (detail - i) * 5, x, y, t) + vy * 0.5f, -1f, 1f);
            if (turbulent)
            {
                vx = MathF.Abs(vx);
                vy = MathF.Abs(vy);
            }
            x *= 0.5f;
            y *= 0.5f;
        }
        return turbulent ? (vx, vy) : (vx / 2 + 0.5f, vy / 2 + 0.5f);
    }

    /// <summary>
    /// The one pixel value every pixel of a box has, or null when they differ. A box past the bitmap's edge reads transparent
    /// there, so it is uniform only if its value is transparent.
    /// </summary>
    private static uint? Uniform(ReadOnlySpan<uint> src, int w, int h, int left, int top, int right, int bottom)
    {
        var inside = left >= 0 && top >= 0 && right <= w && bottom <= h;
        (left, top, right, bottom) = (Math.Max(0, left), Math.Max(0, top), Math.Min(w, right), Math.Min(h, bottom));
        var value = src[top * w + left];
        if (!inside && value != 0) return null;
        for (var y = top; y < bottom; y++)
            if (src.Slice(y * w + left, right - left).IndexOfAnyExcept(value) >= 0) return null;
        return value;
    }

    /// <summary>The box of pixels with any alpha, or null when there are none.</summary>
    private static SKRectI? Inked(byte[] src, int w, int h)
    {
        int left = w, top = h, right = -1, bottom = -1;
        for (var y = 0; y < h; y++)
        {
            var row = y * w * 4;
            int first = -1, last = -1;
            for (var x = 0; x < w; x++)
                if (src[row + x * 4 + 3] != 0) { first = x; break; }
            if (first < 0) continue;
            for (var x = w - 1; x >= first; x--)
                if (src[row + x * 4 + 3] != 0) { last = x; break; }
            (left, right) = (Math.Min(left, first), Math.Max(right, last));
            top = Math.Min(top, y);
            bottom = y;
        }
        return right < 0 ? null : new SKRectI(left, top, right + 1, bottom + 1);
    }

    /// <summary>The premultiplied pixel at a fractional place, bilinear, pixel centres on whole numbers; transparent outside.</summary>
    private static void Sample(byte[] src, int w, int h, float x, float y, Span<byte> into)
    {
        var (x0, y0) = ((int)MathF.Floor(x), (int)MathF.Floor(y));
        var (fx, fy) = (x - x0, y - y0);
        Span<float> acc = stackalloc float[4];
        for (var j = 0; j < 2; j++)
            for (var i = 0; i < 2; i++)
            {
                var (cx, cy) = (x0 + i, y0 + j);
                if (cx < 0 || cy < 0 || cx >= w || cy >= h) continue;
                var weight = (i == 0 ? 1 - fx : fx) * (j == 0 ? 1 - fy : fy);
                if (weight == 0) continue;
                var at = (cy * w + cx) * 4;
                for (var c = 0; c < 4; c++) acc[c] += src[at + c] * weight;
            }
        for (var c = 0; c < 4; c++) into[c] = (byte)Math.Clamp(MathF.Round(acc[c]), 0, 255);
    }

    /// <summary>The seed as Synfig takes it: an integer, or with boil an integer keyed in constant steps over the film.</summary>
    private XElement SifSeed()
    {
        if (boil <= 0) return new XElement("integer", new XAttribute("value", seed));
        var steps = (int)Math.Ceiling(duration * boil + 1e-9);
        return new XElement("animated", new XAttribute("type", "integer"),
            Enumerable.Range(0, steps + 1).Select(k => new XElement("waypoint",
                new XAttribute("time", MotionTypes.Time(k / boil)),
                new XAttribute("before", "constant"), new XAttribute("after", "constant"),
                new XElement("integer", new XAttribute("value", seed + k * SeedStride)))));
    }

    /// <summary>A vector option that a single number gives both parts of.</summary>
    private static MotionNode Vector(MotionOptions o, string key, double fallback) => o.Raw(key) switch
    {
        IConvertible n and not string => MotionNodeFactory.Node(new[] { Convert.ToDouble(n), Convert.ToDouble(n) }, MotionType.Vector, $"{o.Who}'s {key}"),
        MotionNode { Kind: MotionType.Real } r => new MotionComposite(r, r),
        _ => o.Node(key, MotionType.Vector, new[] { fallback, fallback }),
    };
    #endregion
}

public abstract partial class MotionLayerList
{
    #region Methods
    /// <summary>
    /// Everything below it in this stack, each point pushed by noise: <c>{ displacement?, size?, seed?, smooth?, detail?,
    /// speed?, turbulent?, boil?, amount?, desc? }</c>. <c>displacement</c> is the whole swing in units (15), <c>size</c> the
    /// coarsest feature (60), each a number or <c>[x, y]</c>; <c>boil</c> redraws the field that many times a second.
    /// Synfig's noise distort layer; it stops at its own group.
    /// </summary>
    public MotionLayerList NoiseDistort(object? options = null)
    {
        var o = new MotionOptions(options, "noiseDistort", "displacement", "size", "seed", "smooth", "detail", "speed", "turbulent", "boil",
            "amount", "desc");
        layers.Add(new MotionNoiseDistortLayer(o, Root?.Duration ?? 0));
        return this;
    }

    /// <summary>
    /// A hand-made line for everything below it in this stack: <c>{ edge?, wobble?, boil?, seed?, desc? }</c>. <c>edge</c>
    /// roughens edges by that swing in units (1.5 px at 720 lines), <c>wobble</c> bends lines by that swing over a longer
    /// stretch (3 px at 720), and <c>boil</c> redraws both that many times a second (12; 0 holds them still). Two noise
    /// distorts, the wobble's then the edge's; 0 leaves either out.
    /// </summary>
    public MotionLayerList Roughen(object? options = null)
    {
        var o = new MotionOptions(options, "roughen", "edge", "wobble", "boil", "seed", "desc");
        var k = Root is { } root ? root.ViewRect.Height / 720d : 1;
        var (edge, wobble, boil) = (o.Number("edge", 1.5 * k), o.Number("wobble", 3 * k), o.Number("boil", 12));
        if (edge < 0 || wobble < 0) throw new ArgumentException("roughen's edge and wobble are swings in units, 0 or more.");
        if (edge == 0 && wobble == 0) throw new ArgumentException("roughen with edge and wobble both 0 does nothing: leave it out.");
        var seed = o.Number("seed", 0);

        Hashtable Layer(double swing, double size, int detail, double salt)
        {
            var l = o.Subset("desc");
            (l["displacement"], l["size"], l["detail"], l["seed"], l["boil"]) = (swing, size, detail, seed + salt, boil);
            return l;
        }
        if (wobble > 0) NoiseDistort(Layer(wobble, 90 * k, 1, 0));
        if (edge > 0) NoiseDistort(Layer(edge, 28 * k, 2, 1));
        return this;
    }
    #endregion
}
