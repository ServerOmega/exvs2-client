using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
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
    public void A_locked_ini_matches_the_shared_profile_and_spelling_the_dll_reads_the_same_doesnt_change_it()
    {
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.Of(Ini(Locked())));
        Assert.Matches("^n1-[0-9a-f]{16}$", NetcodeFingerprint.Shared);

        var respelled = Locked().Replace("SmartDelay=1\r\n", "SmartDelay = on\r\n").Replace("TimeSyncTarget=1.0", "TimeSyncTarget=1");
        Assert.Contains("SmartDelay = on", respelled);
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.Of(Ini(respelled)));

        // overlay and other non-netcode keys don't count
        var overlayOn = Locked().Replace("PingOverlay=0\r\n", "PingOverlay=1\r\n");
        Assert.NotEqual(Locked(), overlayOn);
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.Of(Ini(overlayOn)));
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
            new PresenceReport(1000001, "ANN", false, "wired", "stable") { NetcodeProfile = good + ", junk,n1-XYZ," + good }, default);
        Assert.Equal(good, JsonNode.Parse(h.Body!)!["netcodeProfile"]!.GetValue<string>());

        await pl.SendAsync("http://mm.example:28090/match", "fake-secret", new PresenceReport(1000001, "ANN", false, "wired", "stable"), default);
        Assert.Null(JsonNode.Parse(h.Body!)!["netcodeProfile"]);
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
}
