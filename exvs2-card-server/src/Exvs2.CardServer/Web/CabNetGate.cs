using System.Collections.Concurrent;
using System.Net;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-06 netcode active] Per cab: may it queue online? Its game exe must pass the allowlist and its hook must report that its
/// netcode turned on (<see cref="CabNetStatus"/>). At the cab's RegisterPcb a failing cab gets no matchmaker for that boot, so it
/// plays offline but can't queue (this also covers cabs started outside the Client). The cab row and presence show the same status.
/// Folder paths and addresses stay in this process; logs name the cab only.
/// </summary>
public sealed class CabNetGate
{
    readonly Func<IReadOnlyList<GameFolderEntry>> _folders;
    readonly Func<GameExeTrust?> _exes;
    readonly Func<GameFolderEntry, bool> _running;
    readonly Func<IPAddress?, GameFolderEntry?> _byIp;
    readonly Func<string, string> _name;
    readonly Action<string>? _warn, _info;
    readonly TimeProvider _time;
    readonly ConcurrentDictionary<string, DateTimeOffset> _up = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, CabNetCheck> _held = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long RegisterPcb waits for the live file (tests shorten it).</summary>
    public TimeSpan BootWait { get; set; } = CabNetStatus.BootWait;
    /// <summary>Reads a cab folder's fresh live file (tests swap it).</summary>
    public Func<string, DateTimeOffset, HookLiveSnap?> ReadLive { get; set; } = HookLiveStats.Read;

    public CabNetGate(Func<IReadOnlyList<GameFolderEntry>> folders, Func<GameExeTrust?> exes, Func<GameFolderEntry, bool> running,
        Func<IPAddress?, GameFolderEntry?> byIp, Func<string, string> name, Action<string>? warn = null, Action<string>? info = null,
        TimeProvider? time = null)
    {
        _folders = folders; _exes = exes; _running = running; _byIp = byIp; _name = name; _warn = warn; _info = info;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The game folder this request came from: its PCB tag first, then the cab's address. Null = not a cab of this Client.</summary>
    public GameFolderEntry? FolderFor(string? pcb, IPAddress? ip)
    {
        IReadOnlyList<GameFolderEntry> all;
        try { all = _folders(); } catch (Exception) { return null; }
        if (!string.IsNullOrEmpty(pcb))
            foreach (var g in all)
                try { if (GameFolderService.IsPcbOf(g.Path, pcb)) return g; } catch (Exception) { }
        try { return _byIp(ip); } catch (Exception) { return null; }
    }

    GameExeTrust.Advice? Exe(GameFolderEntry g)
    {
        try
        {
            var t = _exes();
            if (t is null || !File.Exists(GameExeTrust.CabPath(g.Path))) return null;
            return t.Evaluate(g.Path, requireOfficial: true, forLaunch: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    bool Running(GameFolderEntry g) { try { return _running(g); } catch (Exception) { return false; } }

    /// <summary>The cab's status now, for its row and presence. A cab that was held back at its boot stays held until it closes.</summary>
    public CabNetCheck Check(GameFolderEntry g)
    {
        var now = _time.GetUtcNow();
        if (!Running(g))
        {
            _up.TryRemove(g.Path, out _); _held.TryRemove(g.Path, out _);
            var exe = Exe(g);
            return CabNetStatus.Decide(exe, null, null);
        }
        if (_held.TryGetValue(g.Path, out var held)) return held;
        var up = _up.GetOrAdd(g.Path, now);
        return CabNetStatus.Decide(Exe(g), ReadLive(g.Path, now), now - up);
    }

    /// <summary>RegisterPcb: true = this cab may get the matchmaker. Waits up to <see cref="BootWait"/> for the cab's live file.</summary>
    public bool AllowQueue(string? pcb, IPAddress? ip)
    {
        var g = FolderFor(pcb, ip);
        if (g is null) return true;   // not one of this Client's game folders: nothing to check
        var start = _time.GetUtcNow();
        _up.TryAdd(g.Path, start);
        var exe = Exe(g);
        HookLiveSnap? live = null;
        if (exe is not { Kind: GameExeTrust.Kind.Block })
        {
            while ((live = ReadLive(g.Path, _time.GetUtcNow())) is null && _time.GetUtcNow() - start < BootWait)
                Thread.Sleep(250);
        }
        var c = CabNetStatus.Decide(exe, live, TimeSpan.MaxValue);
        var name = _name(g.Id);
        if (c.BlocksOnline)
        {
            _held[g.Path] = c;
            _warn?.Invoke($"{name}: {c.Message}");
        }
        else _held.TryRemove(g.Path, out _);
        _info?.Invoke(CabNetStatus.LogLine(name, c, live?.Status));
        return !c.BlocksOnline;
    }

    /// <summary>One plain line for the cab row when this running cab can't go online (or is still being checked); else null.</summary>
    public string? RowLine(GameFolderEntry g)
    {
        if (!Running(g)) return null;
        var c = Check(g);
        return c.BlocksOnline ? c.Message : null;
    }
}
