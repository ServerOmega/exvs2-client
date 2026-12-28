using System.Text.Json;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>A known unmodified game exe: only its SHA-256 and size (never any exe or patch bytes).</summary>
public sealed record KnownExe(string Target, string Sha256, long Size, string Label, string Source);

/// <summary>
/// Fingerprints of ORIGINAL game exes, so the Exe patches page can say "Original" without any patch file.
/// Built-in entries are hashes only. Operators can add the exe in front of them as original (with a warning),
/// kept in exe-originals.json in the data directory.
/// </summary>
public static class ExeFingerprints
{
    /// <summary>
    /// IB 1.13 (GIB113-1-ST-MPRO-A30, build 106547) vsac29_Release.exe. Hash read 2026-11-19 (read-only) from four
    /// independent copies on the operator's PC that agree: two pre-patch backups made before the first patch, an
    /// untouched install, and an earlier original-exe backup.
    /// </summary>
    public static readonly IReadOnlyList<KnownExe> BuiltIn = new[]
    {
        new KnownExe("vsac29_Release.exe", "e4509672c9e61d91c7c3cc6f3390197264dcce40e39a9bb67f1b7f32676ed91c", 41_198_080, "IB 1.13 (build 106547)", "built-in"),
    };

    /// <summary>
    /// [2026-11-19] Known PATCHED exes (hash only): the operator's patch-pack build of IB 1.13 with "pair keep searching"
    /// and "free play never ends". Read-only from three cab folders that agree. No patch bytes are kept here.
    /// </summary>
    public static readonly IReadOnlyList<KnownPatchedExe> KnownPatched = new[]
    {
        new KnownPatchedExe("vsac29_Release.exe", "85b35bcdefc4328481a980715985e00d8bde89ee00298c9edef285fe58c8b5c9", 41_198_080,
            new[] { "Pair keep searching", "Free play never ends" }, "patch pack (IB 1.13)"),
    };

    public static KnownPatchedExe? FindPatched(string target, string sha, long size) =>
        KnownPatched.FirstOrDefault(k => k.Sha256.Equals(sha, StringComparison.OrdinalIgnoreCase) && k.Size == size
            && Path.GetFileName(k.Target).Equals(Path.GetFileName(target), StringComparison.OrdinalIgnoreCase));

    /// <summary>[2026-11-19] Our XINPUT9_1_0.dll hook (in-memory patches; the exe on disk stays original). Hash only.</summary>
    public const string HookDllName = "XINPUT9_1_0.dll";
    /// <summary>[0.1.0-pre.22] The hook this Client ships: 1.3.20 = 1.3.19 + the Mix 1v1 results-screen fix (Mix2HumanResultsFix, on by default) + Mix in-session recall (ShuffleInSessionRecall, on by default) (release/hook-141 adcbfed).
    /// [0.1.0-pre.21] Before that: 1.3.19 = 1.3.18 + lmexm1 (official LM replay playback uses matching ExactMath when LmExactMath=1, on by default) + psd2 (pair post-results diagnostics distinguish the original session check and snapshot mediator shutdown) + a transparent ping overlay background when no saved value exists (release/hook-140 b79b49d).
    /// [0.1.0-pre.20] Before that: 1.3.18 = 1.3.17 + sr1v6 (an IPv6-only queued partner is kept when the game redoes its entry) + gp1 (a same-session relay grant re-read adds peers a partial first read missed) (release/hook-140 5a9e0e2).
    /// [0.1.0-pre.19] Before that: 1.3.17 = 1.3.16 + psd1 / pp1 (per-player link diagnostics and live per-player link data) + sr1 (seats of a room the game already left are ignored) + fpo1 (FastRoomFail practice wait acts on the partner seat only) + ads1 (adaptive per-player duplicate sends under MicroDupSendMs=auto) (release/hook-140 f731ec6).
    /// [0.1.0-pre.18] Before that: 1.3.16 = 1.3.15 + UnlimitedReturnMatch on by default + PairKeepAfterPracticeError crash guard + packet auth (feat/default-unlimited-return-match 128f35e).
    /// [0.1.0-pre.16] Before that: 1.3.15 = 1.3.14 + cf1 / cf2 (connection fixes on the relay, hole punch and IPv6 paths; connection keys always on) + pkpe2 (PairKeepAfterPracticeError on by default) + ro1 (a room that can't play ends instead of waiting out the practice) + v6c1 / v6h1 (IPv6 only after game data gets through both ways) (release/hook-1315-pre16 c00eb41).
    /// [0.1.0-pre.15] Before that: 1.3.14 = 1.3.13 + lease1 (keeps a queued pair's direct connection through the room handoff; release/hook-140 b49259b, which adds the PairTransportLease ini switch, default on).
    /// [0.1.0-pre.13] Before that: 1.3.13 = 1.3.12 + pkpe1 (PairKeepAfterPracticeError, off by default) + rdg1 (RoomDiag, read-only room diagnostics).
    /// [2026-12-13] Before that: 1.3.12 = 1.3.11 + pr1 (post-results rescue) + lli1 (lower input latency) + lag1 (lag-wait report)
    /// + dsg1 (desync guard) + sdup1 (slim duplicate sends, REPORT-TX) + ncl1 (delay netcode always on) + fok1 (keyboard ignored while the game window is not focused).
    /// [0.1.0-pre.12] Before that: 1.3.11 (1.3.7-dly3-lmalt1-lsc1-smo1-cc4-lat1-esc1-dsf3-vso1-fpc1-rly1-hp1-frf5-mg1-frf6d2-sdly1-pc1-v6d1-on2-swr4-rp1-lfs1f-dxl1-lrt2c-pb1-dad1-nres1). It is 1.3.10 plus lower-latency frame timing and display, a short-wait input rescue, a fix for loading stalls over mixed local and internet addresses, and native resolution on by default.
    /// A newer one comes through the signed allowed-hooks list or a newer Client.</summary>
    public const string CurrentHookDllSha256 = "74ff583c27c19da46cf8f3252137894e46eb181ce1db0448f753bcbab88018ee";
    /// <summary>[0.1.0-pre.22] Hook 1.3.19 (release/hook-140 b79b49d), shipped in 0.1.0-pre.21. Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook1319Sha256 = "17c514e2d0d5cc8179ba6d4ade0abac502bac92fa79b4637754901286b4f76dc";
    /// <summary>[0.1.0-pre.21] Hook 1.3.18 (release/hook-140 5a9e0e2), shipped in 0.1.0-pre.20. Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook1318Sha256 = "53453e1fdae82def8125af3bc62b52c3728c4c7e6612c0aeb36c1bc202a06a98";
    /// <summary>[0.1.0-pre.20] Hook 1.3.17 (release/hook-140 f731ec6), shipped in 0.1.0-pre.19. Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook1317Sha256 = "4ae4c43bbd5f14e9b666d22211e647fff18d8f9c88a88b793bc22dfb29289a96";
    /// <summary>[0.1.0-pre.19] Hook 1.3.16 (feat/default-unlimited-return-match 128f35e), shipped in 0.1.0-pre.18. Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook1316Sha256 = "59b2fdd2c82aa9a48dc624bb528827158a9a26f81123dc149b6885f27a1c8b39";
    /// <summary>[0.1.0-pre.18] Hook 1.3.15 (release/hook-1315-pre16 c00eb41), shipped in 0.1.0-pre.16 and 0.1.0-pre.17. Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook1315Sha256 = "0dd274446a638f015588e21406c3058208269c7602377076c06348ad5eeaafa3";
    /// <summary>[0.1.0-pre.16] Hook 1.3.14 (release/hook-140 b49259b), shipped in 0.1.0-pre.15. Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook1314Sha256 = "5d02e9f23397f26cec6ebc0cc406508bfca35c0a4bbe6a40fa5c51f284391413";
    /// <summary>[0.1.0-pre.15] Hook 1.3.13 (release/hook-140 869cb97), shipped in 0.1.0-pre.13 and 0.1.0-pre.14. Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook1313Sha256 = "47c4751708c084fac1c4d1d85f2d36260f6144ff1bcad6256a1e544542d09d09";
    /// <summary>[0.1.0-pre.13] Hook 1.3.12 (release/hook-140 f27158e), the hook of the last test builds. Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook1312Sha256 = "3bb0b89e2ddd9e055bc870764a61019434ec912a4898c4676c06145d6282bb39";
    /// <summary>[2026-12-13 test build 4d0e9d8] Hook 1.3.12 before fok1 (release/hook-140 8164dc9), only in that unreleased test build. Still official so a
    /// cab that got it there can play online; Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook1312PreFok1TestSha256 = "8f623093bb5b4a74b728b95800d23e40ad9536eaa6f45b924de4e53ca02cc3e8";
    /// <summary>[2026-12-13 test build a7c486b] Hook 1.3.11-ncl1 (1.3.11 with the netcode lock), only in that unreleased test build. Still official so a
    /// cab that got it there can play online; Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string HookNcl1TestSha256 = "48b691294e9f4705fc396a6284ff1b707e676a4f5c8b93c1eca8d7e69d18c5a6";
    /// <summary>[2026-12-13 test build] Hook 1.3.11 (shipped in 0.1.0-pre.12). Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook (1.3.11-ncl1, the delay netcode always on) when the cab is closed.</summary>
    public const string Hook1311Sha256 = "6f5228237562b9eb76d99888e72b5875d9a1d18a73b1e6bffcd85435ecaacf80";
    /// <summary>[0.1.0-pre.12] Hook 1.3.10 (shipped in 0.1.0-pre.11). Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook1310Sha256 = "16dc2a36961395f7e027f7fa8b14ea554549baf9c07741ca0256cc1c5b43111c";
    /// <summary>[0.1.0-pre.11] Hook 1.3.9 (shipped in 0.1.0-pre.10). Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook139Sha256 = "9b01565dc9faad8e0d1a330b5c46a343ab5ba86cbaca4bef0d1b520ab6f628b4";
    /// <summary>[0.1.0-pre.9] Hook 1.3.8 (shipped in 0.1.0-pre.9). Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook138Sha256 = "a772abf75361a6cd9b7c4f9664f172f13f275e037c72f4fa9fba7a0bb35a29e3";
    /// <summary>[0.1.0-pre.8] Hook 1.3.7 (shipped in 0.1.0-pre.8): the game-start crash fixed. Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook137Sha256 = "86ddbecea069e5e019e8730792631413c14f7c2db8350533be3e47eabf5f545a";
    /// <summary>[0.1.0-pre.7] Hook 1.3.6 (shipped in 0.1.0-pre.7): 1.3.5-nnm1 with ExactMath on by default. It crashes at game start
    /// (0xc0000142). Still official so a cab that has it can be updated; Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook136Sha256 = "a205a729d2cfe77606aef955139923c4c38b057206732f3c630f799cec735502";
    /// <summary>[0.1.0-pre.6] Hook 1.3.5-nnm1 (shipped in 0.1.0-pre.6). It has ExactMath, but off unless its ini turns it on. Still official so a
    /// cab that has it can play online; Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string HookNnm1Sha256 = "a9b8e7e357a4b082bc90263936d76c589e5786a2730dfb1b7124f8b8ee6479bd";
    /// <summary>[2026-12-07] The asd2 hook from test builds before 0.1.0-pre.6 (1.3.5-nnm1 without NoNightMixMatch). Still official so a cab that has it
    /// can play online; Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string HookAsd2TestSha256 = "3b13110e22bf9dcc535cada399c974fe860a1b585ab4d039eeeaa4e8e6546444";
    /// <summary>[0.1.0-pre.5] Hook 1.3.5 (release build, shipped in 0.1.0-pre.5). Still official so a cab that has it can play online;
    /// Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook135Sha256 = "d8dde2547bc41a09c7aac7e3265f04809c342c9f4bf702097bc5d8382d7c1536";
    /// <summary>[2026-12-06] Hook 1.3.4 with spike hold (test builds before 0.1.0-pre.5). Still official so a cab that has it can play
    /// online; Play replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook134Hold1Sha256 = "630cac06b2ca68316e5d98987b0a51a46dc5d0aec330fdc6be0e603ba02871ac";
    /// <summary>[2026-12-06] Hook 1.3.4 without spike hold. Still official so a cab that still has it can play online. Play still
    /// replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook134Sha256 = "01feffe80a49ae477bf58ffb454cbf6ee5e34a5c1ee1c4748d8dbecb3176407f";
    /// <summary>[2026-12-06] Hook 1.3.3. Still official so a cab that still has it can play online. Play still replaces it with the
    /// bundled hook when the cab is closed.</summary>
    public const string Hook133Sha256 = "9184312bf8d3bb4f3fb07742219724ec01aea9e81b770f2ca1c090c4f7f0cff2";
    /// <summary>[2026-12-06] Hook 1.3.2, shipped in 0.1.0-pre.4. Still official so a cab that still has it can play online. Play
    /// still replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook132Sha256 = "796403656ff19abaddd8c5be57b7f61362b10a640f9d96e842bf73edfd6bd01a";
    /// <summary>[0.1.0-pre.4] Hook 1.3.1, shipped in 0.1.0-pre.3. Still official so a cab that still has it (for example one that was
    /// running when the Client updated) can play online. Play still replaces it with the bundled hook when the cab is closed.</summary>
    public const string Hook131Sha256 = "c4a4e0a47937a9251cce35cf0d0f852f4890711b3adf755c6392605317c1a641";
    public static readonly IReadOnlyList<string> KnownHookDllSha256 = new[] { CurrentHookDllSha256, Hook1319Sha256, Hook1318Sha256, Hook1317Sha256, Hook1316Sha256, Hook1315Sha256, Hook1314Sha256, Hook1313Sha256, Hook1312Sha256, Hook1312PreFok1TestSha256, HookNcl1TestSha256, Hook1311Sha256, Hook1310Sha256, Hook139Sha256, Hook138Sha256, Hook137Sha256, Hook136Sha256, HookNnm1Sha256, HookAsd2TestSha256, Hook135Sha256, Hook134Hold1Sha256, Hook134Sha256, Hook133Sha256, Hook132Sha256, Hook131Sha256 };
    /// <summary>[0.1.0-pre.7] Official hooks built before ExactMath existed: they always run the CPU's approximate reciprocal math, whatever
    /// their ini says, so their cabs count as ExactMath off in the netcode fingerprint and never share a match with a cab that has it on.</summary>
    public static readonly IReadOnlyList<string> HooksWithoutExactMath = new[] { Hook135Sha256, Hook134Hold1Sha256, Hook134Sha256, Hook133Sha256, Hook132Sha256, Hook131Sha256 };
    /// <summary>[0.1.0-pre.7] Official hooks that have ExactMath but keep it off when their ini has no ExactMath line (1.3.5-nnm1 and the asd2 test hook).</summary>
    public static readonly IReadOnlyList<string> HooksWithExactMathOffByDefault = new[] { HookNnm1Sha256, HookAsd2TestSha256 };
    /// <summary>[2026-12-04] Older official hook builds. No longer trusted online; Play still replaces them with the
    /// bundled hook and calls that an update (not a foreign DLL).</summary>
    public static readonly IReadOnlyList<string> RetiredHookDllSha256 = new[] { "8ddf93a2ba154aa036f1f21400c312bc77962f8498a666d0586258434abe2700", "8da80c2b7f6f1ea63280ef354c80e93cb4aa340f9db76efc81d54fed5469b650", "9adad7d07644a65453a01d6ffed4c3a0f8e6b1217873e27d222d7d2b331e9e7c", HookDll110Sha256 };
    /// <summary>[0.1.0-pre.5] True when a DLL's bytes look like an EXVS2 hook build of any version (official, retired or a test build):
    /// every build names its own xinput-hook.ini. Only used for wording (an older EXVS2 hook rather than a different DLL); it never
    /// makes a DLL official or lets it go online.</summary>
    public static bool LooksLikeExvs2Hook(ReadOnlySpan<byte> dll) =>
        dll.IndexOf(HookIniWide) >= 0 || dll.IndexOf("xinput-hook.ini"u8) >= 0;

    private static readonly byte[] HookIniWide = System.Text.Encoding.Unicode.GetBytes("xinput-hook.ini");

    /// <summary>[2026-11-20] Hook 1.1.0: adds DynamicInputDelay, and a site already patched in the exe on disk counts as done,
    /// so it also works next to the patch-pack exe (the other patches still apply).</summary>
    public const string HookDll110Sha256 = "4239309ca898b2424ee127b3184264d7ea926afce3bdb84acfcfe1b3304d3414";

    /// <summary>[2026-12-06 card reader allowlist, Phase 1] SHA-256 of the <c>bngrw.dll</c> builds this Client accepts for online play.
    /// Hash only: no bytes, no addresses, and the Client never ships or replaces this file. The first entry is the PC loader the
    /// operator's cabs run (the same file on all four). More builds join through <c>data/dev-cardreader-override.json</c> (local
    /// test only) or a later Client build. Bandai Namco's own BanaPassRW library is deliberately not listed.</summary>
    public const string CardDllCommunityLoaderSha256 = "3a73c79115f288de544093d5f9bb77e972f4764e9d3e7688099b443e6675428f";
    public static readonly IReadOnlyList<string> KnownCardDllSha256 = new[] { CardDllCommunityLoaderSha256 };

    /// <summary>[2026-12-06 game exe allowlist] SHA-256 of the unmodified game exes this Client accepts for online play (game 13.30,
    /// GIB1). Hash only: no bytes, no addresses. <c>vsac29_Release.exe</c> is the cab; <c>vsac29_Release_LM.exe</c> is the official LM,
    /// the same build with two bytes different. Both were read-only hashes of the operator's own untouched copies (the same cab exe on
    /// every box copy, the LM exe on all four cabs). More builds join through <c>data/dev-exe-override.json</c> (local test only, and only in dev
    /// builds since 2026-12-10: a Release build ignores it) or a later Client build. This is the file on disk: the hook patches the running game in memory and never changes it.</summary>
    public const string CabExeOfficialSha256 = "e4509672c9e61d91c7c3cc6f3390197264dcce40e39a9bb67f1b7f32676ed91c";
    public const string LmExeOfficialSha256 = "228266db6d1f3bf9f97b0156fdfa5daa3783e1d11b445f7962689e1cfc843524";
    public static readonly IReadOnlyList<string> KnownCabExeSha256 = new[] { CabExeOfficialSha256 };
    public static readonly IReadOnlyList<string> KnownLmExeSha256 = new[] { LmExeOfficialSha256 };

    public static KnownExe? Find(IEnumerable<KnownExe> list, string target, string sha, long size) =>
        list.FirstOrDefault(k => k.Sha256.Equals(sha, StringComparison.OrdinalIgnoreCase) && k.Size == size
            && Path.GetFileName(k.Target).Equals(Path.GetFileName(target), StringComparison.OrdinalIgnoreCase));
}

/// <summary>A known patched exe: hash, size and the names of the patches it carries (never any bytes).</summary>
public sealed record KnownPatchedExe(string Target, string Sha256, long Size, IReadOnlyList<string> Patches, string Source);

/// <summary>[2026-11-19] The hook DLL next to the exe: whether it is ours, and the last result line of xinput-hook.log.</summary>
public sealed record HookDllStatus(bool Present, bool Known, string? LastResult, string? Warning);

/// <summary>One patch the Client applied: names and hashes only, so names still show after the patch file is removed.</summary>
public sealed record ExePatchLedgerEntry(string Folder, string Target, string PatchName, string PatchId, string PatchIntegrity,
    string BeforeSha256, string AfterSha256, DateTime AppliedAt);

/// <summary>Small JSON stores in the data directory: the patch ledger and operator-marked originals.</summary>
internal sealed class ExeStores(string dataDir)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private string LedgerPath => Path.Combine(dataDir, "exe-patch-ledger.json");
    private string OriginalsPath => Path.Combine(dataDir, "exe-originals.json");

    public List<ExePatchLedgerEntry> Ledger() => Read<List<ExePatchLedgerEntry>>(LedgerPath) ?? new();
    public void SaveLedger(List<ExePatchLedgerEntry> l) => Write(LedgerPath, l);
    public List<KnownExe> Marked() => Read<List<KnownExe>>(OriginalsPath) ?? new();
    public void SaveMarked(List<KnownExe> l) => Write(OriginalsPath, l);

    private static T? Read<T>(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : default; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return default; }
    }

    private static void Write<T>(string path, T value)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
        File.Move(tmp, path, true);
    }
}
