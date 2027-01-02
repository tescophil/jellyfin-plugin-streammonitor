using System.Globalization;
using Jellyfin.Plugin.StreamMonitor.Services;

namespace Jellyfin.Plugin.StreamMonitor.Tv;

/// <summary>
/// Draws one frame of the Stream Monitor channel: header with the time, counters, the Streaming now list (one line
/// per stream, as on the dashboard page), the last few finished streams, and CPU and bandwidth. Laid out on a
/// 1280x720 grid and scaled for 1080p, with margins kept clear of TV overscan.
/// </summary>
public static class DashboardRenderer
{
    private const int RowsPerPage = 5;
    private const int PageSeconds = 8;

    private static readonly Rgb Bg = Rgb.Hex(0x0e1116);
    private static readonly Rgb Panel = Rgb.Hex(0x1a1e25);
    private static readonly Rgb Line = Rgb.Hex(0x2a2f38);
    private static readonly Rgb White = Rgb.Hex(0xf2f4f7);
    private static readonly Rgb Dim = Rgb.Hex(0x9aa3ae);
    private static readonly Rgb Accent = Rgb.Hex(0x00a4dc);
    private static readonly Rgb Green = Rgb.Hex(0x3cb45a);
    private static readonly Rgb Amber = Rgb.Hex(0xe6aa28);
    private static readonly Rgb Red = Rgb.Hex(0xe53935);
    private static readonly Rgb Blue = Rgb.Hex(0x42a5f5);
    private static readonly Rgb Purple = Rgb.Hex(0xab47bc);
    private static readonly Rgb Orange = Rgb.Hex(0xffa726);

    private static readonly Dictionary<string, string> TypeLabels = new()
    {
        [StreamKinds.LiveTv] = "Live TV",
        [StreamKinds.Recording] = "Recording",
        [StreamKinds.RecordedTv] = "Recorded TV",
        [StreamKinds.Movie] = "Movie",
        [StreamKinds.Episode] = "Episode",
        [StreamKinds.Music] = "Music",
        [StreamKinds.Audiobook] = "Audiobook",
        [StreamKinds.Video] = "Video",
        [StreamKinds.Other] = "Other"
    };

    /// <param name="c">The canvas to draw on (any 16:9 size).</param>
    /// <param name="snap">What is streaming now.</param>
    /// <param name="recent">The newest history entries.</param>
    /// <param name="localNow">The time to show, in the server's time zone.</param>
    /// <param name="serverName">The server's name for the header.</param>
    public static void Draw(Canvas c, NowSnapshot snap, IReadOnlyList<StreamRecord> recent, DateTime localNow, string serverName)
    {
        var s = c.Height / 720.0;
        double X(double v) => v * s;

        c.Clear(Bg);
        const double M = 48; // left/right margin (overscan)

        // ---------- header ----------
        Mark(c, X(M), X(30), X(52));
        c.Text("Stream Monitor", X(M + 66), X(58), X(28), White, true);
        c.Text(string.IsNullOrEmpty(serverName) ? "Everything streaming from Jellyfin" : "Everything streaming from " + serverName,
            X(M + 67), X(78), X(15), Dim, maxWidth: X(560));
        c.Text(localNow.ToString("HH:mm", CultureInfo.InvariantCulture), X(1280 - M), X(62), X(36), White, true, align: 2);
        c.Text(localNow.ToString("ddd d MMM", CultureInfo.InvariantCulture), X(1280 - M), X(82), X(14), Dim, align: 2);

        // ---------- counters ----------
        var counts = snap.Counts;
        var tiles = new (string Label, int N, Rgb Col)[]
        {
            ("Streaming", counts.Streams, Accent),
            ("Live TV", counts.LiveTv, Blue),
            ("TV recordings", counts.Recordings, Red),
            ("Local media", counts.Local, Green),
            ("Transcoding", counts.Transcoding, Amber)
        };
        const double TileY = 100, TileH = 50, Gap = 12;
        var tileW = (1280 - (2 * M) - (Gap * (tiles.Length - 1))) / tiles.Length;
        for (var i = 0; i < tiles.Length; i++)
        {
            var tx = M + (i * (tileW + Gap));
            c.FillRoundRect(X(tx), X(TileY), X(tileW), X(TileH), X(8), Panel);
            c.FillRoundRect(X(tx), X(TileY), X(4), X(TileH), X(2), tiles[i].Col);
            c.Text(tiles[i].N.ToString(CultureInfo.InvariantCulture), X(tx + 18), X(TileY + 35), X(26), White, true);
            c.Text(tiles[i].Label, X(tx + 58), X(TileY + 31), X(15), Dim, maxWidth: X(tileW - 66));
        }

        // ---------- streaming now ----------
        const double PY = 164, RowH = 52;
        var panelH = 44 + 22 + (RowsPerPage * RowH) + 8;
        c.FillRoundRect(X(M), X(PY), X(1280 - (2 * M)), X(panelH), X(10), Panel);
        var list = snap.Streams;
        var pages = Math.Max(1, (int)Math.Ceiling(list.Count / (double)RowsPerPage));
        var page = (int)(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond / PageSeconds % pages);
        c.Text($"Streaming now ({list.Count})", X(M + 18), X(PY + 30), X(18), White, true);
        if (pages > 1)
        {
            c.Text($"Page {page + 1} of {pages}", X(1280 - M - 18), X(PY + 30), X(14), Dim, align: 2);
        }

        // Columns (left edges).
        double cTitle = M + 44, cType = 470, cUser = 590, cDevice = 720, cPlay = 900, cProg = 1060, right = 1280 - M - 18;
        var hy = PY + 56;
        c.Text("Title", X(cTitle), X(hy), X(12), Dim);
        c.Text("Type", X(cType), X(hy), X(12), Dim);
        c.Text("User", X(cUser), X(hy), X(12), Dim);
        c.Text("Device", X(cDevice), X(hy), X(12), Dim);
        c.Text("Playback", X(cPlay), X(hy), X(12), Dim);
        c.Text("Progress", X(cProg), X(hy), X(12), Dim);
        c.FillRect(X(M + 18), X(hy + 8), X(1280 - (2 * M) - 36), Math.Max(1, X(1)), Line);

        var ry = hy + 10;
        if (list.Count == 0)
        {
            c.Text("Nothing is streaming right now.", X(640), X(ry + (RowsPerPage * RowH / 2) + 6), X(18), Dim, align: 1);
        }

        foreach (var r in list.Skip(page * RowsPerPage).Take(RowsPerPage))
        {
            var mid = ry + (RowH / 2);
            var dot = r.Kind == StreamKinds.Recording ? Red : r.Stale || r.Stopping ? Dim : r.Paused ? Amber : Green;
            c.FillCircle(X(M + 26), X(mid - 6), X(7), dot);

            var sub = r.Kind == StreamKinds.LiveTv ? (r.Subtitle ?? "No guide data") : r.Subtitle;
            c.Text(r.Title, X(cTitle), X(mid - 2), X(18), White, true, X(cType - cTitle - 16));
            if (!string.IsNullOrEmpty(sub))
            {
                c.Text(sub, X(cTitle), X(mid + 17), X(14), Dim, maxWidth: X(cType - cTitle - 16));
            }

            var type = TypeLabels.TryGetValue(r.Kind, out var t) ? t : r.Kind;
            c.Text(type, X(cType), X(mid - 2), X(15), r.Kind is StreamKinds.LiveTv ? Blue : r.Group == "recordings" ? Red : White,
                maxWidth: X(cUser - cType - 12));
            if (!string.IsNullOrEmpty(r.Source))
            {
                c.Text("Source " + r.Source, X(cType), X(mid + 17), X(12), Dim, maxWidth: X(cUser - cType - 12));
            }

            c.Text(r.Kind == StreamKinds.Recording ? "Server" : r.User, X(cUser), X(mid - 2), X(15), White, maxWidth: X(cDevice - cUser - 12));
            c.Text(r.Kind == StreamKinds.Recording ? (r.Channel ?? "Live TV") : (r.Device ?? "-"), X(cDevice), X(mid - 2), X(15), White,
                maxWidth: X(cPlay - cDevice - 12));
            if (r.Kind != StreamKinds.Recording && !string.IsNullOrEmpty(r.Client))
            {
                c.Text(r.Location == null ? r.Client : r.Client + " · " + r.Location, X(cDevice), X(mid + 17), X(12), Dim, maxWidth: X(cPlay - cDevice - 12));
            }

            // Playback: coloured pill + codecs.
            if (r.Kind == StreamKinds.Recording)
            {
                c.Text("Recording", X(cPlay), X(mid - 2), X(15), Red, true);
                if (r.Ends is { } ends)
                {
                    c.Text("until " + ends.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), X(cPlay), X(mid + 17), X(12), Dim);
                }
            }
            else
            {
                var (label, col) = r.Method switch
                {
                    "Transcode" when r.Repackaged => ("Repackaging", Blue),
                    "Transcode" => ("Transcoding", Amber),
                    "DirectStream" => ("Direct stream", Blue),
                    "DirectPlay" => ("Direct play", Green),
                    _ => (r.Method ?? "-", Dim)
                };
                var pw = Canvas.Measure(label, X(13), true) + X(16);
                c.FillRoundRect(X(cPlay), X(mid - 18), pw, X(22), X(11), col, 0.25);
                c.Text(label, X(cPlay) + X(8), X(mid - 2), X(13), col, true);
                c.Text(Codecs(r), X(cPlay), X(mid + 17), X(12), Dim, maxWidth: X(cProg - cPlay - 12));
            }

            // Progress.
            var elapsed = (snap.Now - r.Start).TotalSeconds;
            double? frac = null;
            string text;
            if (r.Kind == StreamKinds.Recording && r.Ends is { } end)
            {
                var total = (end - r.Start).TotalSeconds;
                frac = total > 0 ? elapsed / total : null;
                text = Clock(elapsed) + " / " + Clock(total);
            }
            else if (r.RuntimeTicks is long run && run > 0 && r.PositionTicks is long pos)
            {
                frac = pos / (double)run;
                text = Clock(pos / 1e7) + " / " + Clock(run / 1e7);
            }
            else
            {
                text = (r.Kind == StreamKinds.LiveTv ? "Live · " : string.Empty) + Span(elapsed);
            }

            var bw = right - cProg;
            if (frac is double f)
            {
                c.FillRoundRect(X(cProg), X(mid - 15), X(bw), X(6), X(3), Line);
                c.FillRoundRect(X(cProg), X(mid - 15), X(bw * Math.Clamp(f, 0, 1)), X(6), X(3), r.Kind == StreamKinds.Recording ? Red : Accent);
                c.Text(text, X(cProg), X(mid + 4), X(12), Dim, maxWidth: X(bw));
            }
            else
            {
                c.Text(text, X(cProg), X(mid - 2), X(14), White, maxWidth: X(bw));
            }

            var note = r.Stopping ? "Stopping" : r.Stale ? "Not responding" : r.Paused ? "Paused" : "since " + r.Start.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
            note += r.Cpu is { } use ? " · CPU " + Pct(use) : r.NoFfmpeg ? " · CPU ~0%" : string.Empty;
            c.Text(note, X(cProg), X(mid + (frac == null ? 17 : 19)), X(11), r.Stopping || r.Stale || r.Paused ? Amber : Dim);

            ry += RowH;
            c.FillRect(X(M + 18), X(ry), X(1280 - (2 * M) - 36), Math.Max(1, X(1)), Line, 0.6);
        }

        // ---------- recently finished ----------
        var hY = PY + panelH + 12;
        const double HRow = 24;
        var hPanel = 36 + (Math.Max(1, Math.Min(4, recent.Count)) * HRow) + 6;
        c.FillRoundRect(X(M), X(hY), X(1280 - (2 * M)), X(hPanel), X(10), Panel);
        c.Text("Recently finished", X(M + 18), X(hY + 26), X(16), White, true);
        var y = hY + 50;
        if (recent.Count == 0)
        {
            c.Text("Nothing has finished yet.", X(M + 18), X(y), X(14), Dim);
        }

        foreach (var h in recent.Take(4))
        {
            var start = h.Start.ToLocalTime();
            var day = start.Date == localNow.Date ? start.ToString("HH:mm", CultureInfo.InvariantCulture)
                : start.ToString("ddd HH:mm", CultureInfo.InvariantCulture);
            c.Text(day, X(M + 18), X(y), X(14), Dim);
            var title = string.IsNullOrEmpty(h.Subtitle) ? h.Title : h.Title + " · " + h.Subtitle;
            c.Text(title, X(M + 110), X(y), X(14), White, maxWidth: X(cType - M - 110 + 60));
            c.Text(TypeLabels.TryGetValue(h.Kind, out var ht) ? ht : h.Kind, X(cUser - 60), X(y), X(14), Dim, maxWidth: X(110));
            c.Text(h.Kind == StreamKinds.Recording ? "Server" : h.User, X(cDevice - 60), X(y), X(14), White, maxWidth: X(120));
            c.Text(h.Kind == StreamKinds.Recording ? (h.Channel ?? string.Empty) : (h.Device ?? string.Empty), X(cPlay - 80), X(y), X(14), Dim, maxWidth: X(170));
            var dur = h.End is { } e ? (e - h.Start).TotalSeconds : 0;
            var how = h.Kind == StreamKinds.Recording ? (h.Completed ? "complete" : "stopped early")
                : h.Kind == StreamKinds.LiveTv ? "live"
                : h.Completed ? "finished"
                : h.RuntimeTicks is long rt && rt > 0 && h.PositionTicks is long hp ? Math.Round(100.0 * hp / rt).ToString(CultureInfo.InvariantCulture) + "%"
                : string.Empty;
            c.Text(Span(dur) + (how.Length > 0 ? " · " + how : string.Empty), X(right), X(y), X(14), Dim, align: 2);
            y += HRow;
        }

        // ---------- footer: CPU and bandwidth ----------
        var fy = 720 - 34;
        var cpu = snap.Cpu;
        var ff = Math.Clamp(cpu.Ffmpeg, 0, 100);
        var jf = Math.Clamp(cpu.Jellyfin ?? 0, 0, 100 - ff);
        var total2 = cpu.Machine == null ? (double?)null : Math.Max(cpu.Machine.Value, jf + ff);
        var rest = total2 == null ? 0 : Math.Max(0, total2.Value - jf - ff);
        const double BarW = 360;
        c.FillRoundRect(X(M), X(fy), X(BarW), X(10), X(5), Line);
        double bx = M;
        foreach (var (v, col) in new[] { (jf, Blue), (ff, Purple), (rest, Orange) })
        {
            var w = BarW * Math.Min(v, 100) / 100;
            if (w > 0.5)
            {
                c.FillRect(X(bx), X(fy), X(w), X(10), col);
            }

            bx += w;
        }

        // Colour key, as on the dashboard page: a square of each bar colour, its name and its share.
        var lx = M + BarW + 20;
        foreach (var (label, value, col) in new[]
        {
            ("Jellyfin", cpu.Ready ? Pct(cpu.Jellyfin) : "...", Blue),
            ($"ffmpeg ({cpu.FfmpegCount})", cpu.Ready ? Pct(cpu.Ffmpeg) : "...", Purple),
            ("Rest of system", !cpu.Ready ? "..." : total2 == null ? "n/a" : Pct(rest), Orange)
        })
        {
            c.FillRoundRect(X(lx), X(fy - 1), X(12), X(12), X(2), col);
            lx += 18;
            lx += c.Text(label + " ", X(lx), X(fy + 10), X(14), Dim) / s;
            lx += c.Text(value, X(lx), X(fy + 10), X(14), White, true) / s + 22;
        }

        var bwText = counts.Bandwidth > 0 ? "Bandwidth " + Rate(counts.Bandwidth) : "No traffic";
        var bwW = Canvas.Measure(bwText, X(14)) / s;
        c.Text(cpu.Ready ? $"CPU {Pct(total2)} of {cpu.Cores} cores" : "Measuring CPU", X(right + 18 - bwW - 28), X(fy + 10), X(14), Dim, align: 2);
        c.Text(bwText, X(right + 18), X(fy + 10), X(14), Dim, align: 2);
    }

    private const int MarkSize = 160;

    private static readonly Lazy<byte[]?> MarkPixels = new(() =>
    {
        var asm = typeof(DashboardRenderer).Assembly;
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(".Tv.mark.rgb", StringComparison.Ordinal));
        if (name == null)
        {
            return null;
        }

        using var st = asm.GetManifestResourceStream(name)!;
        using var ms = new MemoryStream();
        st.CopyTo(ms);
        var bytes = ms.ToArray();
        return bytes.Length == MarkSize * MarkSize * 3 ? bytes : null;
    });

    /// <summary>The plugin's logo, from the embedded picture.</summary>
    private static void Mark(Canvas c, double x, double y, double size)
    {
        if (MarkPixels.Value is { } px)
        {
            c.Image(px, MarkSize, MarkSize, x, y, size, size, size * 0.18);
        }
    }

    private static string Codecs(StreamRecord r)
    {
        var parts = new List<string>();
        var codec = new List<string>();
        if (!string.IsNullOrEmpty(r.VideoCodec))
        {
            codec.Add(r.VideoCodec);
        }

        if (!string.IsNullOrEmpty(r.AudioCodec))
        {
            codec.Add(r.AudioCodec);
        }

        if (codec.Count > 0)
        {
            parts.Add(string.Join('/', codec));
        }

        if (r.Height is int h && h > 0)
        {
            parts.Add(h.ToString(CultureInfo.InvariantCulture) + "p");
        }

        if (r.Bitrate is int b && b > 0)
        {
            parts.Add(Rate(b));
        }

        if (r.Transcoded && !string.IsNullOrEmpty(r.HwAccel))
        {
            parts.Add(r.HwAccel);
        }

        return string.Join(" ", parts);
    }

    private static string Rate(long bps) => bps >= 1_000_000
        ? (bps / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + " Mbps"
        : Math.Round(bps / 1e3).ToString(CultureInfo.InvariantCulture) + " kbps";

    private static string Pct(double? v) => v == null ? "?" : (v < 10 ? v.Value.ToString("0.0", CultureInfo.InvariantCulture) : Math.Round(v.Value).ToString(CultureInfo.InvariantCulture)) + "%";

    private static string Clock(double sec)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(sec)));
        return t.TotalHours >= 1
            ? ((int)t.TotalHours).ToString(CultureInfo.InvariantCulture) + ":" + t.ToString(@"mm\:ss", CultureInfo.InvariantCulture)
            : ((int)t.TotalMinutes).ToString(CultureInfo.InvariantCulture) + ":" + t.ToString(@"ss", CultureInfo.InvariantCulture);
    }

    private static string Span(double sec)
    {
        sec = Math.Max(0, Math.Floor(sec));
        if (sec < 60)
        {
            return ((int)sec).ToString(CultureInfo.InvariantCulture) + "s";
        }

        var m = (int)(sec / 60);
        return m >= 60 ? $"{m / 60}h {m % 60}m" : $"{m} min";
    }
}
