using System.Text.Json;

namespace Exvs2.CardServer.Web;

/// <summary>[2026-12-13 Home facelift] Where the Client's own window was (data/window.json): position in screen pixels,
/// size in window units (DIPs), and whether it was maximized. Read when the window opens and fitted onto a screen that
/// still exists, so a monitor that was unplugged never leaves the window off-screen.</summary>
public sealed class WindowPlacement
{
    public const double DefaultWidth = 1240, DefaultHeight = 800, MinWidth = 760, MinHeight = 560;
    public const string FileName = "window.json";

    public int X { get; set; }
    public int Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }

    /// <summary>A screen's usable area in pixels and its scaling (pixels per DIP).</summary>
    public readonly record struct Area(int X, int Y, int Width, int Height, double Scaling);

    /// <summary>The result: Center = true means "center on the primary screen" (X/Y unused).</summary>
    public readonly record struct Fit(int X, int Y, double Width, double Height, bool Maximized, bool Center);

    public static WindowPlacement? Load(string dataDir)
    {
        try
        {
            var f = Path.Combine(dataDir, FileName);
            if (!File.Exists(f)) return null;
            var p = JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(f), ClientSettings.Json);
            return p is { Width: > 0, Height: > 0 } && double.IsFinite(p.Width) && double.IsFinite(p.Height) ? p : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Save(string dataDir)
    {
        try { AtomicSettings.Write(Path.Combine(dataDir, FileName), JsonSerializer.Serialize(this, ClientSettings.Json), backup: false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Fits <paramref name="saved"/> (or the 1240×800 default) onto <paramref name="areas"/>: the size is capped to the
    /// screen's usable area, and a saved window that is no longer at least partly on a screen is centered on the primary one.</summary>
    public static Fit FitTo(WindowPlacement? saved, IReadOnlyList<Area> areas, int primary = 0)
    {
        if (areas.Count == 0) return new Fit(0, 0, saved?.Width ?? DefaultWidth, saved?.Height ?? DefaultHeight, saved?.Maximized ?? false, true);
        var home = areas[Math.Clamp(primary, 0, areas.Count - 1)];
        static (double W, double H) Cap(double w, double h, Area a)
        {
            var s = a.Scaling > 0 ? a.Scaling : 1;
            double maxW = a.Width / s, maxH = a.Height / s;
            return (Math.Max(Math.Min(w, maxW), Math.Min(MinWidth, maxW)), Math.Max(Math.Min(h, maxH), Math.Min(MinHeight, maxH)));
        }
        if (saved is not null)
        {
            // the screen showing the largest part of the saved window (at least 120 × 80 pixels of it)
            Area? best = null; long bestArea = 0;
            foreach (var a in areas)
            {
                var s = a.Scaling > 0 ? a.Scaling : 1;
                int w = (int)(saved.Width * s), h = (int)(saved.Height * s);
                int ix = Math.Max(0, Math.Min(saved.X + w, a.X + a.Width) - Math.Max(saved.X, a.X));
                int iy = Math.Max(0, Math.Min(saved.Y + h, a.Y + a.Height) - Math.Max(saved.Y, a.Y));
                if (ix >= 120 && iy >= 80 && (long)ix * iy > bestArea) { best = a; bestArea = (long)ix * iy; }
            }
            if (best is { } on)
            {
                var (w, h) = Cap(saved.Width, saved.Height, on);
                var s = on.Scaling > 0 ? on.Scaling : 1;
                int pw = (int)Math.Round(w * s), ph = (int)Math.Round(h * s);
                int x = Math.Clamp(saved.X, on.X, Math.Max(on.X, on.X + on.Width - pw));
                int y = Math.Clamp(saved.Y, on.Y, Math.Max(on.Y, on.Y + on.Height - ph));
                return new Fit(x, y, w, h, saved.Maximized, false);
            }
            var (sw, sh) = Cap(saved.Width, saved.Height, home);
            return new Fit(0, 0, sw, sh, saved.Maximized, true);
        }
        var (dw, dh) = Cap(DefaultWidth, DefaultHeight, home);
        return new Fit(0, 0, dw, dh, false, true);
    }
}
