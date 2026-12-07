namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>The three files of a game folder whose state decides whether that cab may go online.</summary>
public enum IntegrityPart { Exe, Hook, Reader }

/// <summary>What is wrong with one of the three files.</summary>
public enum IntegrityState { Modified, Missing, Unreadable }

/// <summary>One file of one game folder that fails the check.</summary>
public sealed record IntegrityProblem(IntegrityPart Part, IntegrityState State)
{
    /// <summary>The file's plain name in a line ("game exe", "hook file", "bngrw.dll").</summary>
    public string PartName => Part switch { IntegrityPart.Exe => "game exe", IntegrityPart.Hook => "hook file", _ => "bngrw.dll" };

    /// <summary>"is modified", "is missing", "couldn't be checked" (a bngrw.dll that isn't a supported build: "isn't a supported one").</summary>
    public string Phrase => State switch
    {
        IntegrityState.Missing => "is missing",
        IntegrityState.Unreadable => "couldn't be checked",
        _ => Part == IntegrityPart.Reader ? "isn't a supported one" : "is modified",
    };

    /// <summary>Plain text, e.g. "game exe is modified".</summary>
    public string Text => PartName + " " + Phrase;
}

/// <summary>
/// [2026-12-06 integrity gate] One verdict for one game folder: its game exe, hook DLL and bngrw.dll, each ok or not. A test override
/// (data/dev-exe-override.json, dev-hook-override.json, dev-cardreader-override.json) counts as ok, exactly as it does for the
/// separate checks. <see cref="Later"/> is set for a cab that is running on files that were fine when it booted but have changed on disk
/// since: the change takes effect at its next start.
/// </summary>
public sealed record IntegrityVerdict(IReadOnlyList<IntegrityProblem> Problems, bool Later = false)
{
    public static readonly IntegrityVerdict Clean = new(Array.Empty<IntegrityProblem>());

    public bool Ok => Problems.Count == 0;

    /// <summary>True when this verdict cuts the cab off from online play right now (a pending change does not).</summary>
    public bool Blocks => !Ok && !Later;

    public const string OffSuffix = "Online play is off for this cab.";
    public const string LaterSuffix = "Online play will be off for this cab when it restarts.";
    public const string HookHint = "Press Play to install it.";
    /// <summary>[2026-12-07] Said beside a cab that is cut off right now: its game greys out every online mode and leaves only Local Match.</summary>
    public const string LocalMatchHint = "Use Local Match.";

    string Suffix(IntegrityProblem p) =>
        (Later ? LaterSuffix : OffSuffix) + (p is { Part: IntegrityPart.Hook, State: IntegrityState.Missing } ? " " + HookHint : "");

    /// <summary>One plain line per problem for the top banner: "Cab 2: game exe is modified. Online play is off for this cab."</summary>
    public IReadOnlyList<string> BannerLines(string cabName) =>
        Problems.Select(p => $"{cabName}: {p.Text}. {Suffix(p)}").ToList();

    /// <summary>One plain line for the cab's row: "Game exe is modified; hook file is missing. Online play is off for this cab. Use Local Match."
    /// (the Local Match sentence only while the cab is cut off, not for a change that waits for its restart).</summary>
    public string? RowLine
    {
        get
        {
            if (Ok) return null;
            var parts = string.Join("; ", Problems.Select(p => p.Text));
            var tail = Later ? LaterSuffix : OffSuffix + " " + LocalMatchHint;
            if (Problems.Any(p => p is { Part: IntegrityPart.Hook, State: IntegrityState.Missing })) tail += " " + HookHint;
            return char.ToUpperInvariant(parts[0]) + parts[1..] + ". " + tail;
        }
    }
}

/// <summary>
/// [2026-12-06 integrity gate] Read-only check of a game folder's game exe, hook DLL and bngrw.dll against their allow lists
/// (<see cref="GameExeTrust"/>, <see cref="HookTrust"/>, <see cref="CardReaderTrust"/>), always the way an online cab is judged:
/// an unknown, missing or unreadable file fails. Folders without the cab exe aren't game folders and are not judged. Never writes,
/// installs, replaces or deletes anything, and never logs a path; hashes stay inside the three trust types.
/// </summary>
public sealed class CabIntegrity(GameExeTrust exes, HookTrust hooks, CardReaderTrust readers)
{
    public GameExeTrust Exes => exes;
    public HookTrust Hooks => hooks;
    public CardReaderTrust Readers => readers;

    /// <summary>True when this folder holds the game (and so is judged).</summary>
    public static bool Judged(string? folder)
    {
        try { return !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder) && File.Exists(GameExeTrust.CabPath(folder)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The folder's verdict right now (files are read each call; the exe and bngrw.dll hashes are remembered by size and write time).</summary>
    public IntegrityVerdict Evaluate(string? folder)
    {
        if (!Judged(folder)) return IntegrityVerdict.Clean;
        var list = new List<IntegrityProblem>();
        var e = exes.Evaluate(folder!, requireOfficial: true, forLaunch: false);
        if (e.Kind == GameExeTrust.Kind.Block)
            list.Add(new(IntegrityPart.Exe, e.Missing ? IntegrityState.Missing : e.Sha256 is "" ? IntegrityState.Unreadable : IntegrityState.Modified));
        var h = hooks.Evaluate(folder!, requireOfficial: true, forLaunch: false);
        if (h.Kind == HookTrust.Kind.Block)
            list.Add(new(IntegrityPart.Hook, h.Sha256 is null ? IntegrityState.Missing : h.Sha256 is "" ? IntegrityState.Unreadable : IntegrityState.Modified));
        var r = readers.Evaluate(folder!, requireSupported: true, forLaunch: false);
        if (r.Kind == CardReaderTrust.Kind.Block)
            list.Add(new(IntegrityPart.Reader, r.Missing ? IntegrityState.Missing : r.Sha256 is "" ? IntegrityState.Unreadable : IntegrityState.Modified));
        return list.Count == 0 ? IntegrityVerdict.Clean : new IntegrityVerdict(list);
    }
}
