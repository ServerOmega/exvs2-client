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
    private sealed record Inactive(DateTimeOffset Since, DateTimeOffset FirstSample);
    readonly ConcurrentDictionary<string, Inactive> _inactive = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, string> _logged = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, DateTimeOffset> _lastActive = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Cabs whose hook reported its netcode off (confirmed) during this boot: missing evidence afterwards does not lift that.</summary>
    readonly ConcurrentDictionary<string, byte> _offSeen = new(StringComparer.OrdinalIgnoreCase);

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
            _inactive.TryRemove(g.Path, out _); _logged.TryRemove(g.Path, out _);
            _lastActive.TryRemove(g.Path, out _); _offSeen.TryRemove(g.Path, out _);
            var exe = Exe(g);
            return CabNetStatus.Decide(exe, null, null);
        }
        if (_held.TryGetValue(g.Path, out var held)) return held;
        var up = _up.GetOrAdd(g.Path, now);
        var live = ReadLive(g.Path, now);
        var check = CabNetStatus.Decide(Exe(g), live, now - up);
        if (check.State == CabNetState.NetcodeOff && live is not null)
        {
            var observed = _inactive.AddOrUpdate(g.Path, _ => new(now, live.At),
                (_, old) => now < old.Since || live.At < old.FirstSample ? new(now, live.At) : old);
            if (now - observed.Since < CabNetStatus.OffConfirmation || live.At <= observed.FirstSample)
                check = new(CabNetState.Unknown, null, check.ExeOk, null);
        }
        else _inactive.TryRemove(g.Path, out _);
        if (check.State is CabNetState.NetcodeOff or CabNetState.ExeFailed)
        {
            _lastActive.TryRemove(g.Path, out _);
            if (check.State == CabNetState.NetcodeOff) _offSeen[g.Path] = 1;
        }
        else if (live?.Status is { Active: true }) { _lastActive[g.Path] = now; _offSeen.TryRemove(g.Path, out _); }
        if (check.NetActive is null && check.State != CabNetState.ExeFailed)
        {
            if (_offSeen.ContainsKey(g.Path))
                // the hook said off earlier this boot: a missing or stale file afterwards is still off, not unknown
                check = new(CabNetState.NetcodeOff, CabNetStatus.NetcodeOffLine, check.ExeOk, false);
            else if (_lastActive.TryGetValue(g.Path, out var confirmed)
                && now >= confirmed && now - confirmed <= CabNetStatus.ActiveCarry)
                check = new(CabNetState.Unknown, null, check.ExeOk, true);
            else if (live is null && check.State == CabNetState.Unknown && !_lastActive.ContainsKey(g.Path))
                // never verified on during this boot: no fresh status stays "off", as before, on every server
                check = new(CabNetState.NetcodeOff, CabNetStatus.NoStatusLine, check.ExeOk, false);
        }
        var line = CabNetStatus.LogLine(_name(g.Id), check, live?.Status);
        if (!_logged.TryGetValue(g.Path, out var previous) || previous != line)
        {
            _logged[g.Path] = line;
            _info?.Invoke(line);
        }
        return check;
    }

    /// <summary>RegisterPcb: true = this cab may get the matchmaker. Waits up to <see cref="BootWait"/> for the cab's live file.</summary>
    public bool AllowQueue(string? pcb, IPAddress? ip)
    {
        var g = FolderFor(pcb, ip);
        if (g is null) return true;   // not one of this Client's game folders: nothing to check
        var start = _time.GetUtcNow();
        _inactive.TryRemove(g.Path, out _);
        _lastActive.TryRemove(g.Path, out _);
        _offSeen.TryRemove(g.Path, out _);
        _up.TryAdd(g.Path, start);
        var exe = Exe(g);
        HookLiveSnap? live = null;
        if (exe is not { Kind: GameExeTrust.Kind.Block })
        {
            while ((live = ReadLive(g.Path, _time.GetUtcNow())) is null && _time.GetUtcNow() - start < BootWait)
                Thread.Sleep(250);
        }
        var c = CabNetStatus.Decide(exe, live, TimeSpan.MaxValue);
        // Boot still fails closed without a live file; absence is not evidence that netcode is off.
        if (live is null && c.State == CabNetState.Unknown)
            c = new(CabNetState.Checking, CabNetStatus.NoStatusLine, c.ExeOk, null);
        if (c.NetActive == true && !c.BlocksOnline) _lastActive[g.Path] = _time.GetUtcNow();
        // Boot verdict: a hook that reports its netcode off is held even when its failure details are incomplete.
        if (live?.Status is { Active: false } && c.State == CabNetState.Unknown)
            c = new(CabNetState.NetcodeOff, CabNetStatus.NetcodeOffLine, c.ExeOk, false);
        if (c.State == CabNetState.NetcodeOff && live?.Status is not null) _offSeen[g.Path] = 1;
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
