using System.Collections.Concurrent;
using System.Net;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>[2026-12-15] One setting of a cab whose value isn't the standard one: the plain name, the file key, the cab's value and the standard value.</summary>
public sealed record NetcodeDiffItem(string Setting, string Key, string Current, string Standard);

/// <summary>[2026-12-15] A cab's netcode check: what differs from the standard settings, and whether the settings file couldn't be read.</summary>
public sealed record NetcodeCabVerdict(IReadOnlyList<NetcodeDiffItem> Items, bool Unreadable)
{
    public static readonly NetcodeCabVerdict Clean = new(Array.Empty<NetcodeDiffItem>(), false);
    /// <summary>True when the cab must play offline: a setting differs, or the file couldn't be read so the settings can't be trusted.</summary>
    public bool Blocks => Unreadable || Items.Count > 0;
}

/// <summary>[2026-12-15] One cab for the red netcode banner.</summary>
public sealed record NetcodeBannerCab(string Id, string Cab, bool Running, string Heading, IReadOnlyList<NetcodeDiffItem> Items, string Fix);

/// <summary>[2026-12-15] The red netcode banner: one entry per cab whose netcode settings aren't the standard ones (empty = no banner).</summary>
public sealed record NetcodeBannerView(IReadOnlyList<NetcodeBannerCab> Cabs);

/// <summary>
/// [2026-12-15] Offline cab mode for netcode. Every Client start puts each cab's netcode settings (every netcode key of its
/// xinput-hook.ini, and the dev menu input latency in 29/testmode_pcb.json) back to the standard values. When a cab's settings still
/// differ after that (the reset couldn't run because the cab was running or the file was locked, or something changed them since),
/// that cab plays offline: the card server gives it no online matchmaker, no STUN and no room, friend or claim traffic, exactly like a cab
/// whose files failed the integrity check (<see cref="CabIntegrityGate"/>). Local play through the stand-in LM still works.
/// <para>The files are read again at every cab boot (RegisterPcb) and that verdict is held until the cab closes, because the running game
/// and hook read those files when it started. Logs name the cab only, never a path.</para>
/// </summary>
public sealed class NetcodeCabGate
{
    readonly Func<IReadOnlyList<GameFolderEntry>> _folders;
    readonly Func<GameFolderEntry, bool> _running;
    readonly Func<string, string> _name;
    readonly Action<string>? _warn;
    readonly ConcurrentDictionary<string, NetcodeCabVerdict> _held = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The hook ini mismatches of a folder; replaceable for tests.</summary>
    public Func<string, IReadOnlyList<HookDllSettings.NetcodeMismatch>> HookMismatches { get; set; } = HookDllSettings.NetcodeMismatches;

    /// <summary>The dev menu input latency (keyDelay) of a folder, null = no file or no entry; replaceable for tests.</summary>
    public Func<string, int?> KeyDelay { get; set; } = GameFolderService.ReadKeyDelay;

    public NetcodeCabGate(Func<IReadOnlyList<GameFolderEntry>> folders, Func<GameFolderEntry, bool> running, Func<string, string> name, Action<string>? warn = null)
    {
        _folders = folders; _running = running; _name = name; _warn = warn;
    }

    IReadOnlyList<GameFolderEntry> Folders()
    {
        try { return _folders(); } catch (Exception) { return Array.Empty<GameFolderEntry>(); }
    }

    bool Running(GameFolderEntry g) { try { return _running(g); } catch (Exception) { return false; } }

    string SafeName(GameFolderEntry g) { try { return _name(g.Id); } catch (Exception) { return g.Name; } }

    /// <summary>Plain value text: "(not set)" for a missing line, "(blank)" for an empty one.</summary>
    static string Shown(string? v) => v is null ? "(not set)" : v.Length == 0 ? "(blank)" : v;

    /// <summary>The folder's settings now, read only. Never throws.</summary>
    public NetcodeCabVerdict Fresh(GameFolderEntry g)
    {
        var items = new List<NetcodeDiffItem>();
        var unreadable = false;
        try
        {
            foreach (var m in HookMismatches(g.Path)) items.Add(new NetcodeDiffItem(m.Setting, m.Key, Shown(m.Current), Shown(m.Template)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable = true; }
        try
        {
            if (KeyDelay(g.Path) is int k && k != DevMenuSupport.KeyDelayDefault)
                items.Add(new NetcodeDiffItem("Input latency (dev menu)", "keyDelay",
                    k.ToString(System.Globalization.CultureInfo.InvariantCulture) + " frames",
                    DevMenuSupport.KeyDelayDefault.ToString(System.Globalization.CultureInfo.InvariantCulture) + " frames"));
            if (GameFolderService.ReadInputDelayLock(g.Path) is int fixedDelay && fixedDelay != 0)
                items.Add(new NetcodeDiffItem("Input delay lock (dev menu)", "debugParams[3]", "on", "off"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unreadable = true; }
        catch (Exception) { }
        return items.Count == 0 && !unreadable ? NetcodeCabVerdict.Clean : new NetcodeCabVerdict(items, unreadable);
    }

    /// <summary>The verdict to show and act on now: a closed cab, its files now; a running cab, the verdict it booted with (its files now
    /// when it booted before this Client started).</summary>
    public NetcodeCabVerdict Check(GameFolderEntry g)
    {
        if (!Running(g)) { _held.TryRemove(g.Path, out _); return Fresh(g); }
        return _held.TryGetValue(g.Path, out var held) ? held : Fresh(g);
    }

    /// <summary>A cab registers (RegisterPcb). Reads its settings now and holds that until it closes. True = it may get an online
    /// matchmaker; false = offline cab mode. A cab that isn't one of this Client's folders (null) can't be judged and is allowed.</summary>
    public bool AllowBoot(GameFolderEntry? g)
    {
        if (g is null) return true;
        var v = Fresh(g);
        _held[g.Path] = v;
        if (!v.Blocks) return true;
        try { _warn?.Invoke(LogLine(SafeName(g), v)); } catch (Exception) { }
        return false;
    }

    /// <summary>Any later request from a cab: true when it must look offline (the verdict it booted with, else its files now).</summary>
    public bool Blocked(GameFolderEntry? g) => g is not null && (_held.TryGetValue(g.Path, out var held) ? held.Blocks : Fresh(g).Blocks);

    /// <summary>One plain log line: the cab and which settings differ (never a path).</summary>
    public static string LogLine(string cab, NetcodeCabVerdict v) =>
        $"{cab}: offline cab mode, because its netcode settings aren't the standard settings ("
        + (v.Unreadable && v.Items.Count == 0 ? "the settings file couldn't be read" : string.Join(", ", v.Items.Take(8).Select(i => $"{i.Key} {i.Current} instead of {i.Standard}")) + (v.Items.Count > 8 ? $", and {v.Items.Count - 8} more" : "") + (v.Unreadable ? "; a settings file couldn't be read" : ""))
        + "). Local play still works.";

    /// <summary>The one red line for a cab row (and Play) when this cab plays offline because of its netcode settings; else null.</summary>
    public string? RowLine(GameFolderEntry g)
    {
        var v = Check(g);
        if (!v.Blocks) return null;
        return v.Items.Count == 0
            ? "Offline cab mode: the netcode settings file couldn't be read, so this cab plays offline. Local play still works."
            : $"Offline cab mode: {Count(v.Items.Count)} different from the standard settings, so this cab plays offline. Local play still works.";
    }

    static string Count(int n) => n == 1 ? "1 netcode setting is" : $"{n} netcode settings are";

    /// <summary>The red banner: every cab whose settings differ, with each setting, the cab's value and the standard value. Read only.</summary>
    public NetcodeBannerView View()
    {
        var list = new List<NetcodeBannerCab>();
        foreach (var g in Folders())
        {
            NetcodeCabVerdict v;
            try { v = Check(g); } catch (Exception) { continue; }
            if (!v.Blocks) continue;
            var cab = SafeName(g);
            var running = Running(g);
            var heading = $"{cab} is in offline cab mode: its netcode settings are different from the standard settings every player uses, so it can't play online. Local play still works.";
            var fix = v.Unreadable
                ? $"The Client couldn't read a settings file of {cab}. Close anything that has it open, close the game on {cab}, then start it again with Play (or restart the Client). The Client puts the standard settings back for you."
                : running
                    ? $"Close the game on {cab}, then start it again with Play (or restart the Client). The Client puts the standard settings back for you."
                    : $"Start {cab} with Play (or restart the Client). The Client puts the standard settings back for you.";
            list.Add(new NetcodeBannerCab(g.Id, cab, running, heading, v.Items, fix));
        }
        return new NetcodeBannerView(list);
    }
}
