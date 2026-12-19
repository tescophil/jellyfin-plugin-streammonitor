using System.Collections.Concurrent;

namespace Jellyfin.Plugin.StreamMonitor.Tv;

/// <summary>An RGB colour.</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static Rgb Hex(int v) => new((byte)(v >> 16), (byte)(v >> 8), (byte)v);
}

/// <summary>
/// A tiny dependency-free RGB24 drawing surface: rectangles, rounded rectangles, circles and anti-aliased text.
/// Glyph outlines come from embedded Liberation Sans fonts (SIL OFL) in the plugin's own compact format
/// (see scripts/make_font.py); each glyph is rasterised once per size and cached.
/// </summary>
public sealed class Canvas
{
    private const int SubSamples = 4;
    private static readonly Lazy<FontData?> Regular = new(() => LoadFont("regular.bin"));
    private static readonly Lazy<FontData?> Bold = new(() => LoadFont("bold.bin"));
    private static readonly ConcurrentDictionary<(bool Bold, int Cp, int Px), GlyphMask> Masks = new();

    public Canvas(int width, int height)
    {
        Width = width;
        Height = height;
        Pixels = new byte[width * height * 3];
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>The picture, as rgb24 rows top to bottom.</summary>
    public byte[] Pixels { get; }

    private sealed class Glyph
    {
        public int Advance;
        public List<(short X, short Y)[]> Contours = new();
    }

    private sealed class FontData
    {
        public int UnitsPerEm;
        public Dictionary<int, Glyph> Glyphs = new();
    }

    private sealed class GlyphMask
    {
        public int Left;
        public int Top;
        public int W;
        public int H;
        public byte[] Alpha = Array.Empty<byte>();
    }

    private static FontData? LoadFont(string file)
    {
        try
        {
            var asm = typeof(Canvas).Assembly;
            var resource = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("." + file, StringComparison.Ordinal));
            if (resource == null)
            {
                return null;
            }

            using var stream = asm.GetManifestResourceStream(resource)!;
            using var r = new BinaryReader(stream);
            var count = r.ReadUInt16();
            var font = new FontData { UnitsPerEm = r.ReadUInt16() };
            for (var i = 0; i < count; i++)
            {
                var cp = r.ReadUInt16();
                var glyph = new Glyph { Advance = r.ReadInt16() };
                var contours = r.ReadUInt16();
                for (var c = 0; c < contours; c++)
                {
                    var n = r.ReadUInt16();
                    var pts = new (short, short)[n];
                    for (var p = 0; p < n; p++)
                    {
                        pts[p] = (r.ReadInt16(), r.ReadInt16());
                    }

                    glyph.Contours.Add(pts);
                }

                font.Glyphs[cp] = glyph;
            }

            return font;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or EndOfStreamException)
        {
            return null;
        }
    }

    private static Glyph? GlyphFor(FontData font, char c) =>
        font.Glyphs.TryGetValue(c, out var g) ? g : font.Glyphs.TryGetValue('?', out var q) ? q : null;

    // ---------- shapes ----------

    public void Clear(Rgb c) => FillRect(0, 0, Width, Height, c);

    public void FillRect(double x, double y, double w, double h, Rgb c, double alpha = 1)
    {
        int x0 = Math.Max(0, (int)Math.Round(x)), y0 = Math.Max(0, (int)Math.Round(y));
        int x1 = Math.Min(Width, (int)Math.Round(x + w)), y1 = Math.Min(Height, (int)Math.Round(y + h));
        for (var yy = y0; yy < y1; yy++)
        {
            var o = ((yy * Width) + x0) * 3;
            for (var xx = x0; xx < x1; xx++, o += 3)
            {
                Blend(o, c, alpha);
            }
        }
    }

    /// <summary>A rectangle with round corners, anti-aliased at the corners.</summary>
    public void FillRoundRect(double x, double y, double w, double h, double r, Rgb c, double alpha = 1)
    {
        r = Math.Max(0, Math.Min(r, Math.Min(w, h) / 2));
        int x0 = Math.Max(0, (int)Math.Floor(x)), y0 = Math.Max(0, (int)Math.Floor(y));
        int x1 = Math.Min(Width, (int)Math.Ceiling(x + w)), y1 = Math.Min(Height, (int)Math.Ceiling(y + h));
        for (var yy = y0; yy < y1; yy++)
        {
            var py = yy + 0.5;
            var o = ((yy * Width) + x0) * 3;
            for (var xx = x0; xx < x1; xx++, o += 3)
            {
                var px = xx + 0.5;
                // Distance outside the rounded shape (negative inside).
                var qx = Math.Max(Math.Abs(px - (x + (w / 2))) - ((w / 2) - r), 0);
                var qy = Math.Max(Math.Abs(py - (y + (h / 2))) - ((h / 2) - r), 0);
                var d = Math.Sqrt((qx * qx) + (qy * qy)) - r;
                var edge = Math.Min(
                    Math.Min(px - x, x + w - px),
                    Math.Min(py - y, y + h - py));
                var cov = Math.Clamp(0.5 - d, 0, 1) * Math.Clamp(edge + 0.5, 0, 1);
                if (cov > 0)
                {
                    Blend(o, c, alpha * cov);
                }
            }
        }
    }

    public void FillCircle(double cx, double cy, double r, Rgb c, double alpha = 1) =>
        FillRoundRect(cx - r, cy - r, 2 * r, 2 * r, r, c, alpha);

    private void Blend(int o, Rgb c, double a)
    {
        if (a >= 0.999)
        {
            Pixels[o] = c.R;
            Pixels[o + 1] = c.G;
            Pixels[o + 2] = c.B;
            return;
        }

        Pixels[o] = (byte)(Pixels[o] + ((c.R - Pixels[o]) * a));
        Pixels[o + 1] = (byte)(Pixels[o + 1] + ((c.G - Pixels[o + 1]) * a));
        Pixels[o + 2] = (byte)(Pixels[o + 2] + ((c.B - Pixels[o + 2]) * a));
    }

    /// <summary>Draws an rgb24 image scaled (bilinear) into the box, with rounded corners.</summary>
    public void Image(byte[] rgb, int iw, int ih, double x, double y, double w, double h, double radius = 0)
    {
        int x0 = Math.Max(0, (int)Math.Floor(x)), y0 = Math.Max(0, (int)Math.Floor(y));
        int x1 = Math.Min(Width, (int)Math.Ceiling(x + w)), y1 = Math.Min(Height, (int)Math.Ceiling(y + h));
        for (var yy = y0; yy < y1; yy++)
        {
            for (var xx = x0; xx < x1; xx++)
            {
                double px = xx + 0.5, py = yy + 0.5;
                var cov = 1.0;
                if (radius > 0)
                {
                    var qx = Math.Max(Math.Abs(px - (x + (w / 2))) - ((w / 2) - radius), 0);
                    var qy = Math.Max(Math.Abs(py - (y + (h / 2))) - ((h / 2) - radius), 0);
                    cov = Math.Clamp(0.5 - (Math.Sqrt((qx * qx) + (qy * qy)) - radius), 0, 1);
                }

                if (cov <= 0)
                {
                    continue;
                }

                var sx = Math.Clamp(((px - x) / w * iw) - 0.5, 0, iw - 1);
                var sy = Math.Clamp(((py - y) / h * ih) - 0.5, 0, ih - 1);
                int ax = (int)sx, ay = (int)sy, bx = Math.Min(ax + 1, iw - 1), by = Math.Min(ay + 1, ih - 1);
                double fx = sx - ax, fy = sy - ay;
                var o = ((yy * Width) + xx) * 3;
                for (var ch = 0; ch < 3; ch++)
                {
                    var v = (rgb[(((ay * iw) + ax) * 3) + ch] * (1 - fx) * (1 - fy))
                            + (rgb[(((ay * iw) + bx) * 3) + ch] * fx * (1 - fy))
                            + (rgb[(((by * iw) + ax) * 3) + ch] * (1 - fx) * fy)
                            + (rgb[(((by * iw) + bx) * 3) + ch] * fx * fy);
                    Pixels[o + ch] = (byte)(Pixels[o + ch] + ((v - Pixels[o + ch]) * cov));
                }
            }
        }
    }

    // ---------- text ----------

    /// <summary>Width of the text in pixels.</summary>
    public static double Measure(string text, double px, bool bold = false)
    {
        var font = (bold ? Bold : Regular).Value;
        if (font == null || string.IsNullOrEmpty(text))
        {
            return 0;
        }

        double w = 0;
        foreach (var ch in text)
        {
            w += GlyphFor(font, ch)?.Advance ?? 0;
        }

        return w / font.UnitsPerEm * Math.Round(px);
    }

    /// <summary>The text, cut short with "…" so it fits in maxWidth.</summary>
    public static string Fit(string text, double px, bool bold, double maxWidth)
    {
        text ??= string.Empty;
        if (Measure(text, px, bold) <= maxWidth)
        {
            return text;
        }

        var lo = 0;
        var hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (Measure(text[..mid].TrimEnd() + "…", px, bold) <= maxWidth)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo == 0 ? "…" : text[..lo].TrimEnd() + "…";
    }

    /// <summary>
    /// Draws text with its baseline at y. align: 0 left (x is the left edge), 1 centre, 2 right (x is the right edge).
    /// With maxWidth the text is cut short with "…". Returns the width drawn.
    /// </summary>
    public double Text(string text, double x, double y, double px, Rgb c, bool bold = false, double maxWidth = 0, int align = 0, double alpha = 1)
    {
        var font = (bold ? Bold : Regular).Value;
        if (font == null || string.IsNullOrEmpty(text))
        {
            return 0;
        }

        if (maxWidth > 0)
        {
            text = Fit(text, px, bold, maxWidth);
        }

        var size = (int)Math.Round(px);
        var width = Measure(text, size, bold);
        if (align == 1)
        {
            x -= width / 2;
        }
        else if (align == 2)
        {
            x -= width;
        }

        var pen = x;
        var by = (int)Math.Round(y);
        foreach (var ch in text)
        {
            var g = GlyphFor(font, ch);
            if (g == null)
            {
                continue;
            }

            var mask = Masks.GetOrAdd((bold, ch, size), k => Rasterise(font, g, k.Px));
            DrawMask(mask, (int)Math.Round(pen), by, c, alpha);
            pen += g.Advance / (double)font.UnitsPerEm * size;
        }

        return width;
    }

    private void DrawMask(GlyphMask m, int penX, int baseline, Rgb c, double alpha)
    {
        for (var my = 0; my < m.H; my++)
        {
            var yy = baseline + m.Top + my;
            if (yy < 0 || yy >= Height)
            {
                continue;
            }

            for (var mx = 0; mx < m.W; mx++)
            {
                var a = m.Alpha[(my * m.W) + mx];
                if (a == 0)
                {
                    continue;
                }

                var xx = penX + m.Left + mx;
                if (xx < 0 || xx >= Width)
                {
                    continue;
                }

                Blend(((yy * Width) + xx) * 3, c, a / 255.0 * alpha);
            }
        }
    }

    private static GlyphMask Rasterise(FontData font, Glyph g, int px)
    {
        var scale = px / (double)font.UnitsPerEm;
        var edges = new List<(double X0, double Y0, double X1, double Y1)>();
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var contour in g.Contours)
        {
            for (var i = 0; i < contour.Length; i++)
            {
                var a = contour[i];
                var b = contour[(i + 1) % contour.Length];
                double ax = a.X * scale, ay = -a.Y * scale, bx = b.X * scale, by = -b.Y * scale;
                minX = Math.Min(minX, Math.Min(ax, bx));
                maxX = Math.Max(maxX, Math.Max(ax, bx));
                minY = Math.Min(minY, Math.Min(ay, by));
                maxY = Math.Max(maxY, Math.Max(ay, by));
                if (ay != by)
                {
                    edges.Add((ax, ay, bx, by));
                }
            }
        }

        if (edges.Count == 0)
        {
            return new GlyphMask();
        }

        var left = (int)Math.Floor(minX);
        var top = (int)Math.Floor(minY);
        var w = (int)Math.Ceiling(maxX) - left + 1;
        var h = (int)Math.Ceiling(maxY) - top + 1;
        var cov = new double[w * h];
        var crossings = new List<(double X, int Dir)>();
        for (var y = 0; y < h; y++)
        {
            for (var k = 0; k < SubSamples; k++)
            {
                var sy = top + y + ((k + 0.5) / SubSamples);
                crossings.Clear();
                foreach (var (x0, y0, x1, y1) in edges)
                {
                    if ((y0 <= sy && sy < y1) || (y1 <= sy && sy < y0))
                    {
                        var t = (sy - y0) / (y1 - y0);
                        crossings.Add((x0 + (t * (x1 - x0)) - left, y1 > y0 ? 1 : -1));
                    }
                }

                crossings.Sort((p, q) => p.X.CompareTo(q.X));
                var winding = 0;
                for (var i = 0; i < crossings.Count - 1; i++)
                {
                    winding += crossings[i].Dir;
                    if (winding == 0)
                    {
                        continue;
                    }

                    var xa = Math.Max(crossings[i].X, 0);
                    var xb = Math.Min(crossings[i + 1].X, w);
                    if (xb <= xa)
                    {
                        continue;
                    }

                    var ia = (int)xa;
                    var ib = (int)xb;
                    var row = y * w;
                    if (ia == ib)
                    {
                        cov[row + ia] += (xb - xa) / SubSamples;
                        continue;
                    }

                    cov[row + ia] += (ia + 1 - xa) / SubSamples;
                    if (ib < w)
                    {
                        cov[row + ib] += (xb - ib) / SubSamples;
                    }

                    for (var p = ia + 1; p < ib; p++)
                    {
                        cov[row + p] += 1.0 / SubSamples;
                    }
                }
            }
        }

        var alpha = new byte[w * h];
        for (var i = 0; i < alpha.Length; i++)
        {
            alpha[i] = (byte)Math.Round(Math.Clamp(cov[i], 0, 1) * 255);
        }

        return new GlyphMask { Left = left, Top = top, W = w, H = h, Alpha = alpha };
    }
}
