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
/// [2026-12-07] One failing file's SHA-256 next to every approved hash on its allow list. Matching files are omitted.
/// Hashes are full uppercase hex. A missing file is "Not found"; a file that couldn't be read is "Couldn't be checked".
/// </summary>
public sealed record IntegrityHashCompare(IntegrityPart Part, string? FoundSha256, IReadOnlyList<string> ApprovedSha256)
{
    public const string NotFound = "Not found";
    public const string Unreadable = "Couldn't be checked";

    /// <summary>"Game exe", "Hook file", or "bngrw.dll".</summary>
    public string PartLabel => Part switch { IntegrityPart.Exe => "Game exe", IntegrityPart.Hook => "Hook file", _ => "bngrw.dll" };

    /// <summary>The file's path relative to the cab folder: vsac29_Release.exe, XINPUT9_1_0.dll, or bngrw.dll.</summary>
    public string File => RelativePath(Part);

    /// <summary>The found side: a full uppercase SHA-256, or <see cref="NotFound"/> / <see cref="Unreadable"/>.</summary>
    public string FoundLabel => FoundSha256 is null ? NotFound : FoundSha256.Length == 0 ? Unreadable : FoundSha256;

    /// <summary>Approved hashes as full uppercase hex, in allow-list order, with duplicates removed.</summary>
    public IReadOnlyList<string> Approved => ApprovedSha256;

    /// <summary>One plain line, e.g. "vsac29_Release.exe: Found ABC… · Approved DEF…" or "XINPUT9_1_0.dll: Not found · Approved DEF…".</summary>
    public string Text => Approved.Count == 0
        ? $"{File}: Found {FoundLabel}"
        : FoundSha256 is { Length: > 0 }
            ? $"{File}: Found {FoundLabel} · Approved {string.Join(", ", Approved)}"
            : $"{File}: {FoundLabel} · Approved {string.Join(", ", Approved)}";

    /// <summary>One Client log line: cab name, relative file, found SHA-256 and the approved list. Never includes the folder path.</summary>
    public string LogLine(string cabName)
    {
        var cab = string.IsNullOrWhiteSpace(cabName) ? "Cab" : cabName.Trim();
        if (FoundSha256 is { Length: > 0 })
            return Approved.Count == 0
                ? $"{cab}: {File}: found SHA-256 {FoundLabel}"
                : $"{cab}: {File}: found SHA-256 {FoundLabel}; approved SHA-256 {string.Join(", ", Approved)}";
        return Approved.Count == 0
            ? $"{cab}: {File}: {FoundLabel}"
            : $"{cab}: {File}: {FoundLabel}; approved SHA-256 {string.Join(", ", Approved)}";
    }

    /// <summary>The path of the checked file, relative to the cab folder (never a full path).</summary>
    public static string RelativePath(IntegrityPart part) => part switch
    {
        IntegrityPart.Exe => GameExeTrust.CabFileName,
        IntegrityPart.Hook => ExeFingerprints.HookDllName,
        _ => CardReaderCheck.ReaderFile,
    };

    /// <summary>A SHA-256 as 64 uppercase hex characters, or empty when it isn't one.</summary>
    public static string Hex(string? sha)
    {
        if (string.IsNullOrWhiteSpace(sha)) return "";
        var h = sha.Trim();
        return h.Length == 64 && h.All(char.IsAsciiHexDigit) ? h.ToUpperInvariant() : "";
    }

    public static IReadOnlyList<string> HexList(IEnumerable<string> list)
    {
        var outList = new List<string>();
        foreach (var s in list)
        {
            var h = Hex(s);
            if (h.Length == 0 || outList.Contains(h, StringComparer.OrdinalIgnoreCase)) continue;
            outList.Add(h);
        }
        return outList;
    }

    /// <summary>Found is null when the file is missing, "" when it couldn't be read, otherwise its SHA-256 (any case).</summary>
    public static IntegrityHashCompare Of(IntegrityPart part, string? found, IEnumerable<string> approved) =>
        new(part, found is null ? null : Hex(found), HexList(approved));
}

/// <summary>
/// [2026-12-06 integrity gate] One verdict for one game folder: its game exe, hook DLL and bngrw.dll, each ok or not. A test override
/// (data/dev-exe-override.json, dev-hook-override.json, dev-cardreader-override.json) counts as ok, exactly as it does for the
/// separate checks. [2026-12-10] Only in dev builds: a Release build ignores all three files (<see cref="DevOverrides"/>). <see cref="Later"/> is set for a cab that is running on files that were fine when it booted but have changed on disk
/// since: the change takes effect at its next start.
/// </summary>
public sealed record IntegrityVerdict(IReadOnlyList<IntegrityProblem> Problems, bool Later = false, IReadOnlyList<IntegrityHashCompare>? Hashes = null)
{
    public static readonly IntegrityVerdict Clean = new(Array.Empty<IntegrityProblem>());

    /// <summary>SHA-256 comparisons for each failing file only (never for a file that passed).</summary>
    public IReadOnlyList<IntegrityHashCompare> HashLines => Hashes ?? Array.Empty<IntegrityHashCompare>();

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

    IntegrityHashCompare? HashOf(IntegrityProblem p) => HashLines.FirstOrDefault(h => h.Part == p.Part);

    /// <summary>
    /// Parenthetical for the banner: the relative file and its found SHA-256. One approved hash stays in the same
    /// sentence; several approved hashes go on <see cref="ApprovedBannerLine"/>.
    /// </summary>
    public static string HashClause(IntegrityHashCompare? h)
    {
        if (h is null) return "";
        if (h.FoundSha256 is { Length: > 0 })
            return h.Approved.Count == 1
                ? $" ({h.File}, found SHA-256 {h.FoundLabel}; approved {h.Approved[0]})"
                : $" ({h.File}, found SHA-256 {h.FoundLabel})";
        return h.Approved.Count == 1
            ? $" ({h.File}, {h.FoundLabel}; approved {h.Approved[0]})"
            : $" ({h.File}, {h.FoundLabel})";
    }

    /// <summary>A second banner line listing every approved SHA-256 when there is more than one; else null.</summary>
    public string? ApprovedBannerLine(IntegrityProblem p)
    {
        var h = HashOf(p);
        return h is not null && h.Approved.Count > 1 ? "Approved SHA-256: " + string.Join(", ", h.Approved) : null;
    }

    /// <summary>
    /// One plain line per problem for the top banner: "Cab 2: game exe is modified. Online play is off for this cab."
    /// When <paramref name="withHashes"/> is set, the relative file and found SHA-256 are in the same sentence
    /// (and a single approved hash too): "Cab 2: game exe is modified (vsac29_Release.exe, found SHA-256 …; approved …). Online play is off for this cab."
    /// </summary>
    public string BannerLine(string cabName, IntegrityProblem p, bool withHashes = false) =>
        $"{cabName}: {p.Text}{(withHashes ? HashClause(HashOf(p)) : "")}. {Suffix(p)}";

    /// <summary>One plain line per problem for the top banner. See <see cref="BannerLine"/>.</summary>
    public IReadOnlyList<string> BannerLines(string cabName, bool withHashes = false) =>
        Problems.Select(p => BannerLine(cabName, p, withHashes)).ToList();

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
/// installs, replaces or deletes anything, and never logs a path. When a file fails, its found SHA-256 and the approved allow-list hashes are attached for the banner, the cab row and the Client log (matching files stay quiet).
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
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return IntegrityVerdict.Clean;
        if (!Judged(folder))
            return new IntegrityVerdict(new[] { new IntegrityProblem(IntegrityPart.Exe, IntegrityState.Missing) });
        var list = new List<IntegrityProblem>();
        var hashes = new List<IntegrityHashCompare>();
        var e = exes.Evaluate(folder!, requireOfficial: true, forLaunch: false);
        if (e.Kind == GameExeTrust.Kind.Block)
        {
            list.Add(new(IntegrityPart.Exe, e.Missing ? IntegrityState.Missing : e.Sha256 is "" ? IntegrityState.Unreadable : IntegrityState.Modified));
            hashes.Add(IntegrityHashCompare.Of(IntegrityPart.Exe, e.Missing ? null : e.Sha256, exes.OfficialCabHashes()));
        }
        var h = hooks.Evaluate(folder!, requireOfficial: true, forLaunch: false);
        if (h.Kind == HookTrust.Kind.Block)
        {
            list.Add(new(IntegrityPart.Hook, h.Sha256 is null ? IntegrityState.Missing : h.Sha256 is "" ? IntegrityState.Unreadable : IntegrityState.Modified));
            hashes.Add(IntegrityHashCompare.Of(IntegrityPart.Hook, h.Sha256, hooks.OfficialHashes()));
        }
        var r = readers.Evaluate(folder!, requireSupported: true, forLaunch: false);
        if (r.Kind == CardReaderTrust.Kind.Block)
        {
            list.Add(new(IntegrityPart.Reader, r.Missing ? IntegrityState.Missing : r.Sha256 is "" ? IntegrityState.Unreadable : IntegrityState.Modified));
            hashes.Add(IntegrityHashCompare.Of(IntegrityPart.Reader, r.Missing ? null : r.Sha256, readers.SupportedHashes()));
        }
        return list.Count == 0 ? IntegrityVerdict.Clean : new IntegrityVerdict(list, Hashes: hashes);
    }
}
