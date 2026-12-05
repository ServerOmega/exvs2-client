namespace Exvs2.CardServer.Local.Arrange;

/// <summary>A rectangle in physical (device) pixels on the virtual desktop.</summary>
public readonly record struct PxRect(int X, int Y, int W, int H)
{
    public int Right => X + W;
    public int Bottom => Y + H;
    public long Area => (long)Math.Max(0, W) * Math.Max(0, H);
    public bool Contains(PxRect r) => r.X >= X && r.Y >= Y && r.Right <= Right && r.Bottom <= Bottom;
    /// <summary>Same place and size, give or take <paramref name="slack"/> pixels on each edge.</summary>
    public bool Near(PxRect r, int slack = 1) =>
        Math.Abs(X - r.X) <= slack && Math.Abs(Y - r.Y) <= slack && Math.Abs(Right - r.Right) <= slack && Math.Abs(Bottom - r.Bottom) <= slack;
}

/// <summary>Frame thickness around a window's client area (caption and borders), in physical pixels.</summary>
public readonly record struct Insets(int Left, int Top, int Right, int Bottom)
{
    public static readonly Insets Zero = new(0, 0, 0, 0);
    public int Horizontal => Left + Right;
    public int Vertical => Top + Bottom;
}

/// <summary>
/// Auto = 1 full, 2 side by side, 3-4 in a 2x2 grid. Row = 1x4 (one row). Column = 4x1 (one column).
/// Spread = one cab per monitor (cabs that share a monitor use the Auto grid there).
/// </summary>
public enum CabLayoutKind { Auto, Row, Column, Spread }

/// <summary>
/// One display. <see cref="Bounds"/> is the whole monitor; <see cref="Work"/> leaves out the taskbar and docked bars.
/// <see cref="Scale"/> is the monitor's DPI scale (1.0 = 96 DPI, 1.5 = 150 %).
/// </summary>
public sealed record CabMonitor(string Id, int Number, PxRect Bounds, PxRect Work, double Scale, bool Primary);

/// <summary>
/// [2026-11-27 arrange cabs] Pure layout math for the cab window tiler: no Win32, so tests cover every case.
/// Tiles are laid out inside a monitor's work area (the taskbar stays visible). With "keep 16:9" the game's client area
/// (not the window frame) is 16:9 and the leftover space becomes even letterbox margins around the whole grid; a third
/// cab in a 2x2 grid sits centred on the bottom row. The gap is in logical pixels and scaled by the monitor's DPI.
/// </summary>
public static class CabLayout
{
    /// <summary>The tiler places at most this many cab windows (cabs 1-4); any more are left where they are.</summary>
    public const int MaxTiles = 4;
    public const int MaxGap = 64;
    public const double Aspect = 16.0 / 9.0;

    public static (int Cols, int Rows) Grid(CabLayoutKind kind, int count)
    {
        count = Math.Clamp(count, 0, MaxTiles);
        if (count == 0) return (0, 0);
        return kind switch
        {
            CabLayoutKind.Row => (count, 1),
            CabLayoutKind.Column => (1, count),
            _ => count switch { 1 => (1, 1), 2 => (2, 1), _ => (2, 2) },   // Spread uses this per monitor
        };
    }

    /// <summary>A gap in logical pixels as physical pixels on a monitor with this DPI scale.</summary>
    public static int GapPx(int gapDip, double scale) =>
        (int)Math.Round(Math.Clamp(gapDip, 0, MaxGap) * (scale is > 0 and < 8 ? scale : 1.0), MidpointRounding.AwayFromZero);

    /// <summary>The biggest 16:9 size that fits in w × h (whole pixels, never bigger than the space).</summary>
    public static (int W, int H) Fit169(int w, int h)
    {
        if (w <= 0 || h <= 0) return (0, 0);
        var fw = w; var fh = (int)Math.Floor(w * 9.0 / 16.0);
        if (fh > h) { fh = h; fw = (int)Math.Floor(h * 16.0 / 9.0); }
        return (Math.Max(1, fw), Math.Max(1, fh));
    }

    /// <summary>
    /// The outer rectangle of each of <paramref name="count"/> windows (in cab order) inside <paramref name="area"/>.
    /// <paramref name="frame"/> is the window frame around the game picture (zero for borderless windows); with
    /// <paramref name="keepAspect"/> the picture inside the frame is 16:9.
    /// </summary>
    public static IReadOnlyList<PxRect> Tiles(PxRect area, int count, CabLayoutKind kind, int gapPx, bool keepAspect, Insets frame = default)
    {
        var (cols, rows) = Grid(kind, count);
        count = Math.Clamp(count, 0, MaxTiles);
        if (cols == 0 || area.W <= 0 || area.H <= 0) return Array.Empty<PxRect>();
        var gap = Math.Max(0, gapPx);
        // a gap that would leave less than a quarter of the space per cab is shrunk
        while (gap > 0 && (area.W - gap * (cols - 1)) / cols < area.W / (cols * 4) + 1) gap /= 2;
        while (gap > 0 && (area.H - gap * (rows - 1)) / rows < area.H / (rows * 4) + 1) gap /= 2;
        var cellW = Math.Max(1, (area.W - gap * (cols - 1)) / cols);
        var cellH = Math.Max(1, (area.H - gap * (rows - 1)) / rows);
        int tw = cellW, th = cellH;
        if (keepAspect)
        {
            var (pw, ph) = Fit169(cellW - frame.Horizontal, cellH - frame.Vertical);
            tw = Math.Min(cellW, pw + frame.Horizontal);
            th = Math.Min(cellH, ph + frame.Vertical);
        }
        var gridW = tw * cols + gap * (cols - 1);
        var gridH = th * rows + gap * (rows - 1);
        var x0 = area.X + (area.W - gridW) / 2;
        var y0 = area.Y + (area.H - gridH) / 2;
        var list = new List<PxRect>(count);
        for (var i = 0; i < count; i++)
        {
            int r = i / cols, c = i % cols;
            var inRow = Math.Min(cols, count - r * cols);
            var shift = (cols - inRow) * (tw + gap) / 2;   // a short last row is centred
            list.Add(new PxRect(x0 + shift + c * (tw + gap), y0 + r * (th + gap), tw, th));
        }
        return list;
    }

    /// <summary>The monitor named by <paramref name="id"/> ("primary", blank or unknown = the primary monitor).</summary>
    public static CabMonitor? Pick(IReadOnlyList<CabMonitor> monitors, string? id, out bool fellBack)
    {
        fellBack = false;
        if (monitors.Count == 0) return null;
        var primary = monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
        if (string.IsNullOrWhiteSpace(id) || id == CabArrangeSettings.PrimaryMonitor) return primary;
        var hit = monitors.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
        if (hit is null) { fellBack = true; return primary; }
        return hit;
    }

    /// <summary>Spread's default monitor order: the primary monitor first, then left to right (top to bottom on a tie).</summary>
    public static IReadOnlyList<CabMonitor> DefaultOrder(IReadOnlyList<CabMonitor> monitors) =>
        monitors.OrderByDescending(m => m.Primary).ThenBy(m => m.Bounds.X).ThenBy(m => m.Bounds.Y).ThenBy(m => m.Number).ToList();

    /// <summary>
    /// Spread across monitors: cab i goes to <paramref name="map"/>[i] when that names a connected monitor; the other cabs
    /// take the next free monitor in <see cref="DefaultOrder"/>. When there are more cabs than monitors, the extras go to
    /// <paramref name="fallback"/> ("last" = the last monitor in that order). Cabs on the same monitor share it with the
    /// Auto grid, in cab order. Each monitor uses its own work area and DPI-scaled gap. <paramref name="missing"/> = a
    /// saved monitor isn't connected (its cab was placed as if set to Auto).
    /// </summary>
    public static IReadOnlyList<(PxRect Rect, CabMonitor Monitor)> Spread(IReadOnlyList<CabMonitor> monitors, int count, IReadOnlyList<string?>? map,
        string? fallback, int gapDip, bool keepAspect, Insets frame, out bool missing)
    {
        missing = false;
        count = Math.Clamp(count, 0, MaxTiles);
        if (count == 0 || monitors.Count == 0) return Array.Empty<(PxRect, CabMonitor)>();
        var order = DefaultOrder(monitors);
        CabMonitor? Find(string? id) => string.IsNullOrWhiteSpace(id) ? null : order.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
        var chosen = new CabMonitor?[count];
        for (var i = 0; i < count; i++)
        {
            var id = map is not null && i < map.Count ? map[i] : null;
            chosen[i] = Find(id);
            if (chosen[i] is null && !string.IsNullOrWhiteSpace(id) && id != CabArrangeSettings.AutoMonitor) missing = true;
        }
        var used = new HashSet<CabMonitor>(chosen.OfType<CabMonitor>());
        var spare = new Queue<CabMonitor>(order.Where(m => !used.Contains(m)));
        CabMonitor extra;
        if (string.IsNullOrWhiteSpace(fallback) || fallback == CabArrangeSettings.LastMonitor) extra = order[^1];
        else if (Find(fallback) is { } fb) extra = fb;
        else { extra = order[^1]; missing = true; }
        for (var i = 0; i < count; i++)
            chosen[i] ??= spare.Count > 0 ? spare.Dequeue() : extra;
        var result = new (PxRect, CabMonitor)[count];
        foreach (var group in Enumerable.Range(0, count).GroupBy(i => chosen[i]!))
        {
            var idx = group.ToList();
            var tiles = Tiles(group.Key.Work, idx.Count, CabLayoutKind.Auto, GapPx(gapDip, group.Key.Scale), keepAspect, frame);
            for (var k = 0; k < idx.Count; k++) result[idx[k]] = (tiles[k], group.Key);
        }
        return result;
    }

    public static CabLayoutKind ParseKind(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "spread" => CabLayoutKind.Spread,
        "row" or "1x4" => CabLayoutKind.Row,
        "column" or "4x1" => CabLayoutKind.Column,
        _ => CabLayoutKind.Auto,
    };

    public static string Word(CabLayoutKind k) => k switch { CabLayoutKind.Row => "row", CabLayoutKind.Column => "column", CabLayoutKind.Spread => "spread", _ => "auto" };
}
