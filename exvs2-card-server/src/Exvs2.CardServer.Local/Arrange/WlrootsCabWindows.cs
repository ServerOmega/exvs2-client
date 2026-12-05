using System.Globalization;
using System.Text.Json;

namespace Exvs2.CardServer.Local.Arrange;

/// <summary>
/// [2026-11-28 Linux tiler] Hyprland: reads <c>hyprctl -j monitors</c> / <c>hyprctl -j clients</c> and places a cab
/// window with one <c>hyprctl --batch</c>: make it floating, then <c>resizewindowpixel exact</c> and
/// <c>movewindowpixel exact</c> on its address. Borderless sets the window's <c>noborder</c> property. Coordinates are
/// Hyprland's layout (logical) pixels.
/// </summary>
public sealed class HyprlandCabWindows : ICabWindowSystem
{
    private readonly IArrangeShell _sh;
    private readonly Func<int, IReadOnlyList<int>> _owners;
    private readonly Dictionary<nint, Insets> _unframed = new();   // window → its frame before we hid it
    private readonly object _gate = new();

    public HyprlandCabWindows(IArrangeShell shell, Func<int, IReadOnlyList<int>>? owners = null)
    {
        _sh = shell; _owners = owners ?? (pid => LinuxProcTree.WindowOwners(pid));
    }

    public string? Unsupported => null;
    public string? Note => LinuxArrangeText.HyprlandNote;

    public IReadOnlyList<CabMonitor> Monitors() => ParseMonitors(_sh.Run("hyprctl", new[] { "-j", "monitors" }));

    public static IReadOnlyList<CabMonitor> ParseMonitors(string? json)
    {
        var list = new List<CabMonitor>();
        if (json is null) return list;
        try
        {
            using var d = JsonDocument.Parse(json);
            foreach (var m in d.RootElement.EnumerateArray())
            {
                if (m.TryGetProperty("disabled", out var dis) && dis.ValueKind == JsonValueKind.True) continue;
                var scale = m.TryGetProperty("scale", out var sc) && sc.ValueKind == JsonValueKind.Number && sc.GetDouble() > 0 ? sc.GetDouble() : 1.0;
                var transform = m.TryGetProperty("transform", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : 0;
                int pw = m.GetProperty("width").GetInt32(), ph = m.GetProperty("height").GetInt32();
                if (transform % 2 == 1) (pw, ph) = (ph, pw);
                int w = (int)Math.Round(pw / scale), h = (int)Math.Round(ph / scale);
                var b = new PxRect(m.GetProperty("x").GetInt32(), m.GetProperty("y").GetInt32(), w, h);
                var work = b;
                if (m.TryGetProperty("reserved", out var r) && r.ValueKind == JsonValueKind.Array && r.GetArrayLength() >= 4)
                {
                    int l = r[0].GetInt32(), tp = r[1].GetInt32(), rr = r[2].GetInt32(), bt = r[3].GetInt32();
                    work = new PxRect(b.X + l, b.Y + tp, Math.Max(1, b.W - l - rr), Math.Max(1, b.H - tp - bt));
                }
                var name = m.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                list.Add(new CabMonitor(name, list.Count + 1, b, work, scale, false));
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return new List<CabMonitor>(); }
        // Hyprland has no primary monitor: the one at 0,0 (else the first) is treated as primary
        var p = list.FindIndex(m => m.Bounds.X == 0 && m.Bounds.Y == 0);
        if (p < 0 && list.Count > 0) p = 0;
        if (p >= 0) list[p] = list[p] with { Primary = true };
        return list;
    }

    public IReadOnlyList<CabWindow> WindowsOf(int pid)
    {
        var owners = _owners(pid);
        return ParseClients(_sh.Run("hyprctl", new[] { "-j", "clients" })).Where(w => owners.Contains(w.Pid)).Select(w => w with { Pid = pid }).ToList();
    }

    public static IReadOnlyList<CabWindow> ParseClients(string? json)
    {
        var list = new List<CabWindow>();
        if (json is null) return list;
        try
        {
            using var d = JsonDocument.Parse(json);
            foreach (var c in d.RootElement.EnumerateArray())
            {
                if (c.TryGetProperty("mapped", out var mp) && mp.ValueKind == JsonValueKind.False) continue;
                var addr = c.GetProperty("address").GetString() ?? "";
                if (!long.TryParse(addr.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? addr[2..] : addr, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h)) continue;
                var at = c.GetProperty("at"); var sz = c.GetProperty("size");
                var hidden = c.TryGetProperty("hidden", out var hd) && hd.ValueKind == JsonValueKind.True;
                var fs = c.TryGetProperty("fullscreen", out var f) && (f.ValueKind == JsonValueKind.True || (f.ValueKind == JsonValueKind.Number && f.GetInt32() > 0));
                list.Add(new CabWindow((nint)h, c.GetProperty("pid").GetInt32(), new PxRect(at[0].GetInt32(), at[1].GetInt32(), sz[0].GetInt32(), sz[1].GetInt32()), Insets.Zero,
                    Visible: true, Minimized: hidden, HasCaption: !fs));
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return new List<CabWindow>(); }
        return list;
    }

    public Insets FrameAfter(CabWindow w, bool borderless) => Insets.Zero;   // Hyprland's border is drawn outside the window
    public bool FrameRemovedByUs(CabWindow w) { lock (_gate) return _unframed.ContainsKey(w.Handle); }

    public static string Batch(nint handle, PxRect r, int border)
    {
        var a = "address:0x" + ((long)handle).ToString("x", CultureInfo.InvariantCulture);
        string I(int v) => v.ToString(CultureInfo.InvariantCulture);
        var cmds = new List<string> { $"dispatch setfloating {a}" };
        if (border == 1) cmds.Add($"dispatch setprop {a} noborder 1");
        if (border == 0) cmds.Add($"dispatch setprop {a} noborder 0");
        cmds.Add($"dispatch resizewindowpixel exact {I(r.W)} {I(r.H)},{a}");
        cmds.Add($"dispatch movewindowpixel exact {I(r.X)} {I(r.Y)},{a}");
        return string.Join(" ; ", cmds);
    }

    public PlaceOutcome Place(CabWindow w, PxRect visible, bool borderless)
    {
        int border;
        lock (_gate) border = borderless ? 1 : _unframed.ContainsKey(w.Handle) ? 0 : -1;
        var r = _sh.Run("hyprctl", new[] { "--batch", Batch(w.Handle, visible, border) });
        if (r is null) return PlaceOutcome.Failed;
        if (r.Contains("No such window", StringComparison.OrdinalIgnoreCase) || r.Contains("window not found", StringComparison.OrdinalIgnoreCase)) return PlaceOutcome.Gone;
        lock (_gate) { if (border == 1) _unframed[w.Handle] = w.Frame; else if (border == 0) _unframed.Remove(w.Handle); }
        return PlaceOutcome.Moved;
    }
}

/// <summary>
/// [2026-11-28 Linux tiler] Sway: reads <c>swaymsg -t get_outputs</c> / <c>get_tree</c> and places a cab window with one
/// command on its con_id: floating enable, border none (when borderless), resize set, move absolute position.
/// </summary>
public sealed class SwayCabWindows : ICabWindowSystem
{
    private readonly IArrangeShell _sh;
    private readonly Func<int, IReadOnlyList<int>> _owners;
    private readonly Dictionary<nint, Insets> _unframed = new();   // window → its frame before we hid it
    private readonly object _gate = new();

    public SwayCabWindows(IArrangeShell shell, Func<int, IReadOnlyList<int>>? owners = null)
    {
        _sh = shell; _owners = owners ?? (pid => LinuxProcTree.WindowOwners(pid));
    }

    public string? Unsupported => null;
    public string? Note => LinuxArrangeText.SwayNote;

    public IReadOnlyList<CabMonitor> Monitors() => ParseOutputs(_sh.Run("swaymsg", new[] { "-r", "-t", "get_outputs" }), _sh.Run("swaymsg", new[] { "-r", "-t", "get_workspaces" }));

    public static IReadOnlyList<CabMonitor> ParseOutputs(string? outputs, string? workspaces)
    {
        var list = new List<CabMonitor>();
        if (outputs is null) return list;
        try
        {
            var work = new Dictionary<string, PxRect>();
            if (workspaces is not null)
            {
                using var wd = JsonDocument.Parse(workspaces);
                foreach (var w in wd.RootElement.EnumerateArray())
                    if (w.TryGetProperty("visible", out var v) && v.ValueKind == JsonValueKind.True && w.TryGetProperty("output", out var o) && w.TryGetProperty("rect", out var wr))
                        work[o.GetString() ?? ""] = Rect(wr);
            }
            using var d = JsonDocument.Parse(outputs);
            foreach (var m in d.RootElement.EnumerateArray())
            {
                if (m.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.False) continue;
                var name = m.GetProperty("name").GetString() ?? "";
                var b = Rect(m.GetProperty("rect"));
                var scale = m.TryGetProperty("scale", out var sc) && sc.ValueKind == JsonValueKind.Number && sc.GetDouble() > 0 ? sc.GetDouble() : 1.0;
                list.Add(new CabMonitor(name, list.Count + 1, b, work.TryGetValue(name, out var wk) && b.Contains(wk) ? wk : b, scale, false));
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return new List<CabMonitor>(); }
        var p = list.FindIndex(m => m.Bounds.X == 0 && m.Bounds.Y == 0);
        if (p < 0 && list.Count > 0) p = 0;
        if (p >= 0) list[p] = list[p] with { Primary = true };
        return list;
    }

    private static PxRect Rect(JsonElement r) => new(r.GetProperty("x").GetInt32(), r.GetProperty("y").GetInt32(), r.GetProperty("width").GetInt32(), r.GetProperty("height").GetInt32());

    public IReadOnlyList<CabWindow> WindowsOf(int pid)
    {
        var owners = _owners(pid);
        return ParseTree(_sh.Run("swaymsg", new[] { "-r", "-t", "get_tree" })).Where(w => owners.Contains(w.Pid)).Select(w => w with { Pid = pid }).ToList();
    }

    public static IReadOnlyList<CabWindow> ParseTree(string? json)
    {
        var list = new List<CabWindow>();
        if (json is null) return list;
        try
        {
            using var d = JsonDocument.Parse(json);
            void Walk(JsonElement n, bool scratch)
            {
                var type = n.TryGetProperty("type", out var t) ? t.GetString() : null;
                var name = n.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString() : null;
                if (type == "workspace" && name == "__i3_scratch") scratch = true;
                if (type is "con" or "floating_con" && n.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number)
                {
                    var r = Rect(n.GetProperty("rect"));
                    var deco = n.TryGetProperty("deco_rect", out var dr) ? Rect(dr) : default;
                    var fs = n.TryGetProperty("fullscreen_mode", out var f) && f.ValueKind == JsonValueKind.Number && f.GetInt32() > 0;
                    var frame = new Insets(0, Math.Max(0, deco.H), 0, 0);
                    var outer = new PxRect(r.X, r.Y - frame.Top, r.W, r.H + frame.Top);
                    list.Add(new CabWindow((nint)n.GetProperty("id").GetInt64(), p.GetInt32(), outer, frame, Visible: true, Minimized: scratch, HasCaption: !fs && frame.Top > 0));
                }
                foreach (var key in new[] { "nodes", "floating_nodes" })
                    if (n.TryGetProperty(key, out var kids) && kids.ValueKind == JsonValueKind.Array)
                        foreach (var k in kids.EnumerateArray()) Walk(k, scratch);
            }
            Walk(d.RootElement, false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return new List<CabWindow>(); }
        return list;
    }

    public Insets FrameAfter(CabWindow w, bool borderless) { if (borderless) return Insets.Zero; lock (_gate) return _unframed.TryGetValue(w.Handle, out var f) && f.Vertical + f.Horizontal > 0 ? f : w.Frame; }
    public bool FrameRemovedByUs(CabWindow w) { lock (_gate) return _unframed.ContainsKey(w.Handle); }

    public static string Command(nint conId, PxRect r, int border)
    {
        string I(long v) => v.ToString(CultureInfo.InvariantCulture);
        var parts = new List<string> { "floating enable" };
        if (border == 1) parts.Add("border none");
        if (border == 0) parts.Add("border normal");
        parts.Add($"resize set width {I(r.W)} px height {I(r.H)} px");
        parts.Add($"move absolute position {I(r.X)} px {I(r.Y)} px");
        return $"[con_id={I((long)conId)}] " + string.Join(", ", parts);
    }

    public PlaceOutcome Place(CabWindow w, PxRect visible, bool borderless)
    {
        int border;
        lock (_gate) border = borderless ? 1 : _unframed.ContainsKey(w.Handle) ? 0 : -1;
        var r = _sh.Run("swaymsg", new[] { Command(w.Handle, visible, border) });
        if (r is null) return PlaceOutcome.Failed;
        if (r.Contains("No matching node", StringComparison.OrdinalIgnoreCase)) return PlaceOutcome.Gone;
        if (r.Contains("\"success\": false", StringComparison.Ordinal) || r.Contains("\"success\":false", StringComparison.Ordinal)) return PlaceOutcome.Failed;
        lock (_gate) { if (border == 1) _unframed[w.Handle] = w.Frame; else if (border == 0) _unframed.Remove(w.Handle); }
        return PlaceOutcome.Moved;
    }
}
