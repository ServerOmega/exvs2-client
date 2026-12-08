using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class NetcodeFingerprintTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-netfp-" + Guid.NewGuid().ToString("N"));

    public NetcodeFingerprintTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    static IniText Ini(string text) => IniText.Parse(Encoding.UTF8.GetBytes(text));
    static string Locked() => HookDllSettings.DefaultIni(lockNetcode: true);

    /// <summary>The locked ini with one key set to another number (fails when the key isn't written, so a test can't pass by doing nothing).</summary>
    static string Replace(string ini, string key, int value)
    {
        var line = key + "=" + HookDllSettings.NetcodeProfile[key] + "\r\n";
        Assert.Contains(line, ini);
        return ini.Replace(line, key + "=" + value + "\r\n");
    }

    [Fact]
    public void Research_hash_reuses_normalized_netcode_only_and_rejects_non_numeric_metadata()
    {
        var ini = Locked();
        var hash = NetcodeFingerprint.ResearchHash(Ini(ini), null);
        Assert.NotNull(hash);
        Assert.Matches("^[0-9a-f]{64}$", hash);
        Assert.Equal(NetcodeFingerprint.Shared, "n1-" + hash[..16]);
        var unrelated = ini + "\r\n[private]\r\nCardId=do-not-hash\r\nAddress=192.0.2.1\r\nPath=C:\\private\r\n";
        Assert.Equal(hash, NetcodeFingerprint.ResearchHash(Ini(unrelated), null));
        Assert.Equal(hash, NetcodeFingerprint.ResearchHash(Ini(ini.Replace("TimeSyncTarget=1.0", "TimeSyncTarget=1")), null));
        Assert.Null(NetcodeFingerprint.ResearchHash(Ini(ini.Replace("MaxInputDelay=9", "MaxInputDelay=C:\\private-identity")), null));
        Assert.NotEqual(hash, NetcodeFingerprint.ResearchHash(Ini(Replace(ini, "MaxInputDelay", 8)), null));
    }

    [Fact]
    public void A_locked_ini_matches_the_shared_profile_and_spelling_the_dll_reads_the_same_doesnt_change_it()
    {
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.Of(Ini(Locked())));
        Assert.Matches("^n1-[0-9a-f]{16}$", NetcodeFingerprint.Shared);

        var respelled = Locked().Replace("SmartDelay=1\r\n", "SmartDelay = on\r\n").Replace("TimeSyncTarget=1.0", "TimeSyncTarget=1");
        Assert.Contains("SmartDelay = on", respelled);
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.Of(Ini(respelled)));

        // overlay and other non-netcode keys don't count (a locked ini already has the overlay on)
        var overlayOff = Locked().Replace("PingOverlay=1\r\n", "PingOverlay=0\r\n");
        Assert.Contains("PingOverlay=0\r\n", overlayOff);
        Assert.NotEqual(Locked(), overlayOff);
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.Of(Ini(overlayOff)));
    }

    [Fact]
    public void A_changed_netcode_key_a_disabled_hook_or_a_missing_ini_gives_a_different_fingerprint()
    {
        var shared = NetcodeFingerprint.Shared;
        // the values come from the locked profile, so a change to the cap or a High margin keeps the test valid
        var lockedCap = int.Parse(HookDllSettings.NetcodeProfile["MaxInputDelay"]);
        var lockedHighMargin = int.Parse(HookDllSettings.NetcodeProfile["PingProfileHigh.SmartDelayMargin"]);
        Assert.NotEqual(shared, NetcodeFingerprint.Of(Ini(Replace(Locked(), "MaxInputDelay", lockedCap + 3))));          // a cab still on a higher cap
        Assert.NotEqual(shared, NetcodeFingerprint.Of(Ini(Replace(Locked(), "MaxInputDelay", lockedCap - 1))));
        Assert.NotEqual(shared, NetcodeFingerprint.Of(Ini(Replace(Locked(), "PingProfileHigh.SmartDelayMargin", lockedHighMargin + 1))));
        // the start delay agreement and the over-154 ms profile settings are part of the shared profile
        Assert.Equal("1", HookDllSettings.NetcodeProfile["AgreedStartDelay"]);
        Assert.Equal(10, int.Parse(HookDllSettings.NetcodeProfile["PingProfileHigh.MaxInputDelay"]));
        Assert.Equal(9, lockedCap);
        Assert.NotEqual(shared, NetcodeFingerprint.Of(Ini(Replace(Locked(), "AgreedStartDelay", 0))));                   // a pre.5 cab (agreement off)
        Assert.NotEqual(shared, NetcodeFingerprint.Of(Ini(Replace(Locked(), "PingProfileHigh.MaxInputDelay", 9))));      // High cap 9
        Assert.NotEqual(shared, NetcodeFingerprint.Of(Ini(Replace(Locked(), "PingProfileHigh.SmartDelayMargin", 0))));   // High margin 0
        Assert.NotEqual(shared, NetcodeFingerprint.Of(Ini(Replace(Locked(), "PingProfileMid.MaxInputDelay", 10))));      // Mid stays at 9
        Assert.NotEqual(shared, NetcodeFingerprint.Of(Ini(Locked().Replace("FramePacer=1\r\n", "FramePacer=0\r\n"))));
        Assert.NotEqual(shared, NetcodeFingerprint.Of(Ini(Locked().Replace("Enabled=1\r\n", "Enabled=0\r\n"))));
        // no ini: the DLL runs its built-in defaults, which are not the shared profile
        Assert.NotEqual(shared, NetcodeFingerprint.Of(null));
        Assert.Equal(NetcodeFingerprint.Of(null), NetcodeFingerprint.OfFolder(Path.Combine(_root, "missing")));
    }

    [Fact]
    public void Report_covers_only_trusted_hook_folders_and_flags_cabs_that_disagree()
    {
        var shippedDir = Path.Combine(_root, "hook"); Directory.CreateDirectory(shippedDir);
        var shipped = Path.Combine(shippedDir, ExeFingerprints.HookDllName);
        File.WriteAllText(shipped, "official hook");
        var trust = new HookTrust(Path.Combine(_root, "data"), () => shipped);
        string Cab(string name, string? ini, string dll = "official hook")
        {
            var d = Path.Combine(_root, name); Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, ExeFingerprints.HookDllName), dll);
            if (ini is not null) File.WriteAllText(Path.Combine(d, HookDllSettings.IniName), ini);
            return d;
        }
        var a = Cab("a", Locked());
        var b = Cab("b", Locked());
        var unknown = Cab("unknown", Locked().Replace("SmartDelay=1\r\n", "SmartDelay=0\r\n"), dll: "someone else's hook");

        var same = HookPolicy.NetcodeReport(trust, new[] { a, b, unknown });
        Assert.Equal(new[] { NetcodeFingerprint.Shared }, same.Fingerprints);
        Assert.False(same.Conflict); Assert.True(same.Shared);
        Assert.Equal(NetcodeFingerprint.Shared, same.Wire);

        File.WriteAllText(Path.Combine(b, HookDllSettings.IniName), Locked().Replace("StallTrigger=4\r\n", "StallTrigger=8\r\n"));
        var differ = HookPolicy.NetcodeReport(trust, new[] { a, b });
        Assert.True(differ.Conflict); Assert.False(differ.Shared);
        Assert.Equal(2, differ.Fingerprints.Count);
        Assert.Equal(differ.Fingerprints.OrderBy(f => f, StringComparer.Ordinal), differ.Fingerprints);
        Assert.Equal(string.Join(",", differ.Fingerprints), differ.Wire);

        Assert.Null(HookPolicy.NetcodeReport(trust, new[] { unknown }).Wire);
    }

    private sealed class Capture : HttpMessageHandler
    {
        public string? Body;
        public string? ProfileHeader;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            if (r.Content is not null) Body = await r.Content.ReadAsStringAsync(ct);
            ProfileHeader = r.Headers.TryGetValues(HookReport.ProfileHeader, out var v) ? string.Join(",", v) : null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Presence_sends_only_well_formed_fingerprints()
    {
        var h = new Capture();
        var pl = new PlayerListClient(h);
        var good = NetcodeFingerprint.Shared;
        await pl.SendAsync("http://mm.example:28090/match", "fake-secret",
            new PresenceReport(1000001, "ANN", false, "wired", "stable") { NetcodeProfile = "junk,n1-XYZ," + good }, default);
        Assert.Equal(good, JsonNode.Parse(h.Body!)!["netcodeProfile"]!.GetValue<string>());

        // never a list: even when given two valid values only one goes out
        var other = NetcodeFingerprint.Of(Ini(Locked().Replace("StallTrigger=4\r\n", "StallTrigger=8\r\n")));
        Assert.NotEqual(good, other);
        await pl.SendAsync("http://mm.example:28090/match", "fake-secret",
            new PresenceReport(1000001, "ANN", false, "wired", "stable") { NetcodeProfile = good + "," + other }, default);
        Assert.Equal(good, JsonNode.Parse(h.Body!)!["netcodeProfile"]!.GetValue<string>());

        await pl.SendAsync("http://mm.example:28090/match", "fake-secret", new PresenceReport(1000001, "ANN", false, "wired", "stable"), default);
        Assert.Null(JsonNode.Parse(h.Body!)!["netcodeProfile"]);
    }

    [Fact]
    public async Task Presence_sends_only_the_fingerprint_of_the_cab_the_card_is_in()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        File.Copy(c.Rt.Hooks.ShippedDll, Path.Combine(dir, ExeFingerprints.HookDllName), true);
        File.WriteAllText(Path.Combine(dir, HookDllSettings.IniName), Locked());
        c.Rt.Games.Add(dir, "CAB1");
        // a second cab with the official hook but its own delay settings (it has no card in it)
        var other = ParityFixtures.GameFolder(c.Dir, "CAB2");
        File.AppendAllText(Path.Combine(other, "config.ini"), "IpAddress=127.0.0.2\r\n");
        File.Copy(c.Rt.Hooks.ShippedDll, Path.Combine(other, ExeFingerprints.HookDllName), true);
        File.WriteAllText(Path.Combine(other, HookDllSettings.IniName), Locked().Replace("StallTrigger=4\r\n", "StallTrigger=8\r\n"));
        c.Rt.Games.Add(other, "CAB2");
        var oddPrint = NetcodeFingerprint.OfFolder(other);
        Assert.NotEqual(NetcodeFingerprint.Shared, oddPrint);

        await ParityWebTests.CardIn(c, FakeCard.Make(44));
        Assert.True(c.Rt.NetcodeProfile().Conflict);                      // the Client as a whole has mixed cabs
        var seen = c.Rt.Parity.NetcodeKeyByCard();
        Assert.Equal(NetcodeFingerprint.Shared, Assert.Single(seen).Value);   // the card is in the locked cab
        async Task<string?> Sent()
        {
            var n0 = mm.Snapshot().Count(x => x.Path == "/tag/presence");
            await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
            await ParityWebTests.Until(() => mm.Snapshot().Count(x => x.Path == "/tag/presence") > n0);
            var body = mm.Snapshot().Where(x => x.Path == "/tag/presence").Select(x => JsonNode.Parse(x.Body)!).Last(b => b["name"] is not null);
            return body["netcodeProfile"]?.GetValue<string>();
        }
        var sent = await Sent();
        Assert.Equal(NetcodeFingerprint.Shared, sent);
        Assert.DoesNotContain(",", sent);

        // the card's own cab changes its settings: that is what it reports, and only that
        File.Copy(Path.Combine(other, HookDllSettings.IniName), Path.Combine(dir, HookDllSettings.IniName), true);
        Assert.Equal(oddPrint, await Sent());
    }

    [Fact]
    public void The_mismatch_banner_is_one_plain_line()
    {
        Assert.Equal("Your cabs use different netcode settings. Give every cab the same settings, or lock them again under Advanced.", ClientUpdateView.NetcodeMismatchMessage);
        Assert.DoesNotContain("\n", ClientUpdateView.NetcodeMismatchMessage);
    }

    [Fact]
    public async Task Signed_matchmaker_requests_carry_the_netcode_profile_header()
    {
        HookReport.CurrentProfile = () => NetcodeFingerprint.Shared;
        try
        {
            var inner = new Capture();
            using var client = new HttpClient(MmHttp.Signed(inner));
            await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:9/health"));
            Assert.Equal(NetcodeFingerprint.Shared, inner.ProfileHeader);
        }
        finally { HookReport.CurrentProfile = null; }
    }

    [Fact]
    public void ExactMath_is_in_the_locked_profile_and_changes_the_fingerprint()
    {
        // [0.1.0-pre.7] it ships on and locked, so every cab agrees by default
        Assert.Equal("1", HookDllSettings.NetcodeProfile["ExactMath"]);
        Assert.Contains("ExactMath=1\r\n", Locked());
        Assert.Contains("ExactMath=1\r\n", HookDllSettings.DefaultIni());

        // a cab that turns the floating-point fix off no longer matches an on cab
        var off = NetcodeFingerprint.Of(Ini(Locked().Replace("ExactMath=1\r\n", "ExactMath=0\r\n")));
        Assert.NotEqual(NetcodeFingerprint.Shared, off);

        // it is an on/off key: a spelling the DLL reads the same way is the same fingerprint
        var onSpelled = NetcodeFingerprint.Of(Ini(Locked().Replace("ExactMath=1\r\n", "ExactMath = on\r\n")));
        Assert.Equal(NetcodeFingerprint.Shared, onSpelled);
        var offSpelled = NetcodeFingerprint.Of(Ini(Locked().Replace("ExactMath=1\r\n", "ExactMath=false\r\n")));
        Assert.Equal(off, offSpelled);

        // an ini without the line means the shipped hook's default, which is on
        var noLine = NetcodeFingerprint.Of(Ini(Locked().Replace("ExactMath=1\r\n", "")));
        Assert.Equal(NetcodeFingerprint.Shared, noLine);
    }

    [Fact]
    public void An_older_hook_counts_as_ExactMath_off_whatever_its_ini_says()
    {
        var shared = NetcodeFingerprint.Shared;
        var off = NetcodeFingerprint.Of(Ini(Locked().Replace("ExactMath=1\r\n", "ExactMath=0\r\n")));
        // hooks built before ExactMath never run it, so an ini that says 1 still counts as off and never matches an on cab
        foreach (var old in ExeFingerprints.HooksWithoutExactMath)
        {
            Assert.Equal(off, NetcodeFingerprint.Of(Ini(Locked()), old));
            Assert.Equal(off, NetcodeFingerprint.Of(Ini(Locked()), old.ToUpperInvariant()));
        }
        Assert.Contains(ExeFingerprints.Hook135Sha256, ExeFingerprints.HooksWithoutExactMath);
        Assert.Contains(ExeFingerprints.Hook131Sha256, ExeFingerprints.HooksWithoutExactMath);
        Assert.Equal(6, ExeFingerprints.HooksWithoutExactMath.Count);

        // 1.3.5-nnm1 has ExactMath but keeps it off without a line: it follows its ini, and no line means off
        var nnm1 = ExeFingerprints.HookNnm1Sha256;
        Assert.Equal(shared, NetcodeFingerprint.Of(Ini(Locked()), nnm1));
        Assert.Equal(off, NetcodeFingerprint.Of(Ini(Locked().Replace("ExactMath=1\r\n", "")), nnm1));
        // with no ini at all every key is at its built-in default; for 1.3.5-nnm1 that includes ExactMath off
        Assert.Equal(NetcodeFingerprint.Of(Ini("[" + HookDllSettings.Section + "]\r\nExactMath=0\r\n")), NetcodeFingerprint.Of(null, nnm1));
        Assert.NotEqual(NetcodeFingerprint.Of(null, nnm1), NetcodeFingerprint.Of(null, ExeFingerprints.CurrentHookDllSha256));

        // the shipped hook (and any hook not listed) reads its ini, and no line means the new default (on)
        Assert.Equal(shared, NetcodeFingerprint.Of(Ini(Locked()), ExeFingerprints.CurrentHookDllSha256));
        Assert.Equal(shared, NetcodeFingerprint.Of(Ini(Locked().Replace("ExactMath=1\r\n", "")), ExeFingerprints.CurrentHookDllSha256));
        Assert.Equal(off, NetcodeFingerprint.Of(Ini(Locked().Replace("ExactMath=1\r\n", "ExactMath=0\r\n")), ExeFingerprints.CurrentHookDllSha256));
        Assert.DoesNotContain(ExeFingerprints.CurrentHookDllSha256, ExeFingerprints.HooksWithoutExactMath);
        Assert.DoesNotContain(ExeFingerprints.CurrentHookDllSha256, ExeFingerprints.HooksWithExactMathOffByDefault);
    }

    [Fact]
    public void A_folder_with_an_older_official_hook_reports_ExactMath_off()
    {
        var dir = Path.Combine(_root, "old-hook-cab");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, HookDllSettings.IniName), Locked());
        var off = NetcodeFingerprint.Of(Ini(Locked().Replace("ExactMath=1\r\n", "ExactMath=0\r\n")));
        Assert.Equal(off, NetcodeFingerprint.OfFolder(dir, ExeFingerprints.Hook135Sha256));
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.OfFolder(dir, ExeFingerprints.CurrentHookDllSha256));
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.OfFolder(dir));
    }

}
