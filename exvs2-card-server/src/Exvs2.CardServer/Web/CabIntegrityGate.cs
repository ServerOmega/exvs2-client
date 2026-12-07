using System.Collections.Concurrent;
using System.Net;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-06 integrity gate] Per game folder: do its game exe, hook DLL and bngrw.dll all pass? A cab that fails gets no online
/// matchmaker from this card server at all, whether or not a server is picked, which server its dropdown shows, or how the cab was
/// started (Play or by hand), so to the game it is a cab with no online network. Local play through the stand-in LM is unaffected.
/// <para>The files are read again at every cab boot (RegisterPcb); that verdict is held until the cab closes, because the running game
/// loaded those files then. A change on disk while a cab runs is shown (<see cref="IntegrityVerdict.Later"/>) and takes effect at its next
/// start. Folder paths and addresses stay in this process; logs name the cab only.</para>
/// </summary>
public sealed class CabIntegrityGate
{
    readonly Func<IReadOnlyList<GameFolderEntry>> _folders;
    readonly CabIntegrity _check;
    readonly Func<GameFolderEntry, bool> _running;
    readonly Func<IPAddress?, GameFolderEntry?> _byIp;
    readonly Func<string, string> _name;
    readonly Action<string>? _warn, _info;
    readonly ConcurrentDictionary<string, IntegrityVerdict> _held = new(StringComparer.OrdinalIgnoreCase);
    // [2026-12-06] banner problems the operator dismissed, kept in this process only (never in a file, never in an override), so a Client
    // restart shows them again. One key per cab + file + what is wrong with it.
    readonly ConcurrentDictionary<string, byte> _dismissed = new(StringComparer.OrdinalIgnoreCase);

    public CabIntegrityGate(Func<IReadOnlyList<GameFolderEntry>> folders, CabIntegrity check, Func<GameFolderEntry, bool> running,
        Func<IPAddress?, GameFolderEntry?> byIp, Func<string, string> name, Action<string>? warn = null, Action<string>? info = null)
    {
        _folders = folders; _check = check; _running = running; _byIp = byIp; _name = name; _warn = warn; _info = info;
    }

    IReadOnlyList<GameFolderEntry> Folders()
    {
        try { return _folders(); } catch (Exception) { return Array.Empty<GameFolderEntry>(); }
    }

    bool Running(GameFolderEntry g) { try { return _running(g); } catch (Exception) { return false; } }

    /// <summary>The game folder this request's PCB tag belongs to (null = none of this Client's folders).</summary>
    public GameFolderEntry? FolderOfPcb(string? pcb)
    {
        if (string.IsNullOrEmpty(pcb)) return null;
        foreach (var g in Folders())
            try { if (GameFolderService.IsPcbOf(g.Path, pcb)) return g; } catch (Exception) { }
        return null;
    }

    /// <summary>The folder a booting cab belongs to: its PCB tag first, then its address. Null = not one of this Client's cabs.</summary>
    public GameFolderEntry? FolderFor(string? pcb, IPAddress? ip)
    {
        if (FolderOfPcb(pcb) is { } g) return g;
        try { return _byIp(ip); } catch (Exception) { return null; }
    }

    /// <summary>The folder's verdict from its files right now.</summary>
    public IntegrityVerdict Fresh(GameFolderEntry g)
    {
        try { return _check.Evaluate(g.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return IntegrityVerdict.Clean; }
    }

    /// <summary>
    /// The verdict to show and to act on now. A closed cab: its files now. A running cab: the verdict it booted with while that one failed;
    /// otherwise its files now, marked as taking effect at the next start when they have started to fail.
    /// </summary>
    public IntegrityVerdict Check(GameFolderEntry g)
    {
        if (!Running(g)) { _held.TryRemove(g.Path, out _); return Fresh(g); }
        var fresh = Fresh(g);
        if (_held.TryGetValue(g.Path, out var held) && held.Blocks) return held;
        return fresh.Ok ? fresh : fresh with { Later = _held.ContainsKey(g.Path) };
    }

    /// <summary>RegisterPcb of a cab: reads its files now, holds the verdict until it closes, and says whether it may get a matchmaker.
    /// A cab that isn't one of this Client's folders can't be judged and is allowed.</summary>
    public bool AllowBoot(string? pcb, IPAddress? ip)
    {
        var g = FolderFor(pcb, ip);
        if (g is null) return true;
        var v = Fresh(g);
        _held[g.Path] = v;
        Reshow(g);   // a boot is a fresh check: a dismissed banner line for this cab comes back if the file is still bad
        var name = SafeName(g);
        if (v.Ok) { _info?.Invoke($"{name}: its game exe, hook file and bngrw.dll passed the check."); return true; }
        foreach (var line in v.BannerLines(name)) _warn?.Invoke(line);
        // [2026-12-07] the found SHA-256 and every approved hash, for each failing file only (the short banner line stays as it is)
        foreach (var h in v.HashLines) _info?.Invoke($"{name}: {h.Text}");
        return false;
    }

    /// <summary>Any later request from a cab (presence, card, rooms, results): true when this cab must look offline. Uses the verdict from its
    /// boot; a cab that booted before this Client started is judged by its files now.</summary>
    public bool BlockedForPcb(string? pcb)
    {
        var g = FolderOfPcb(pcb);
        if (g is null) return false;
        if (_held.TryGetValue(g.Path, out var held)) return held.Blocks;
        return Fresh(g).Blocks;
    }

    string SafeName(GameFolderEntry g) { try { return _name(g.Id); } catch (Exception) { return g.Name; } }

    /// <summary>Every game folder that fails, with its cab name and verdict, for the banner. Read only.</summary>
    public IReadOnlyList<(GameFolderEntry Folder, string Cab, IntegrityVerdict Verdict)> Problems()
    {
        var list = new List<(GameFolderEntry, string, IntegrityVerdict)>();
        foreach (var g in Folders())
        {
            var v = Check(g);
            if (!v.Ok) list.Add((g, SafeName(g), v));
        }
        return list;
    }

    /// <summary>The key of one problem of one cab ("cab1|Exe|Modified"). Dismissal is per problem, never global.</summary>
    public static string KeyOf(GameFolderEntry g, IntegrityProblem p) => $"{g.Id}|{p.Part}|{p.State}";

    /// <summary>Hides the banner lines for these problem keys until a fresh check (cab boot, Play/launch of that cab, a Client restart) finds
    /// them again. Only keys that are failing right now count; anything else is ignored. Returns how many were hidden.</summary>
    public int Dismiss(IEnumerable<string>? keys)
    {
        if (keys is null) return 0;
        var live = new HashSet<string>(Problems().SelectMany(x => x.Verdict.Problems.Select(pr => KeyOf(x.Folder, pr))), StringComparer.OrdinalIgnoreCase);
        var n = 0;
        foreach (var k in keys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase))
            if (live.Contains(k) && _dismissed.TryAdd(k, 0)) n++;
        return n;
    }

    /// <summary>A fresh check of this cab (it booted, or Play/launch started it): its dismissed banner lines come back if still failing.</summary>
    public void Reshow(GameFolderEntry g)
    {
        var prefix = g.Id + "|";
        foreach (var k in _dismissed.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList()) _dismissed.TryRemove(k, out _);
    }

    /// <summary>Banner entries still showing: every failing problem that wasn't dismissed. A dismissal whose problem has since been fixed is
    /// forgotten here, so breaking the file again shows it again.</summary>
    public IReadOnlyList<IntegrityItem> VisibleItems(IReadOnlyList<(GameFolderEntry Folder, string Cab, IntegrityVerdict Verdict)> problems)
    {
        var all = problems.SelectMany(x => x.Verdict.Problems.Select(pr => (Key: KeyOf(x.Folder, pr), Line: x.Verdict.BannerLines(x.Cab)[x.Verdict.Problems.ToList().IndexOf(pr)]))).ToList();
        var live = new HashSet<string>(all.Select(a => a.Key), StringComparer.OrdinalIgnoreCase);
        foreach (var k in _dismissed.Keys.Where(k => !live.Contains(k)).ToList()) _dismissed.TryRemove(k, out _);
        return all.Where(a => !_dismissed.ContainsKey(a.Key)).Select(a => new IntegrityItem(a.Key, a.Line)).ToList();
    }

    /// <summary>The banner's lines: one per failing file per cab.</summary>
    public IReadOnlyList<string> BannerLines() => Problems().SelectMany(p => p.Verdict.BannerLines(p.Cab)).ToList();

    /// <summary>True when every game folder fails (and there is at least one): nothing on this PC could go online.</summary>
    public bool AllBlocked()
    {
        var judged = 0; var bad = 0;
        foreach (var g in Folders())
        {
            if (!CabIntegrity.Judged(g.Path)) continue;
            judged++;
            if (Check(g).Blocks) bad++;
        }
        return judged > 0 && bad == judged;
    }
}
