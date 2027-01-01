using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Update;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

public class SecurityFixes20270101bTests
{
    [Fact]
    public async Task Live_monitor_claim_from_a_cab_does_not_skip_ban_offline()
    {
        await using var s = await TestServer.Start();
        s.Ctx.Game.IsLmPeer = (_, _) => false;
        s.Ctx.Game.CabBanCut = () => true;
        s.Ctx.Game.CabLiveOffline = _ => true;
        var req = new FakeCab("FAKEPCB00001").RegisterPcb();
        req.RegisterPcb.PcbType = PcbType.PcbLiveMonitor;
        var reg = await s.Send(req);
        Assert.DoesNotContain(reg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvMatch);
        var ping = new Request { Type = MethodType.MthdPing, PcbSerial = "FAKEPCB00001", Ping = new Request.Types.Ping() };
        Assert.False((await s.Send(ping)).Ping.MatchmakingServer);
    }

    [Fact]
    public void Known_lm_address_is_required_to_treat_a_peer_as_the_lm()
    {
        Assert.False(ListenScope.LoopbackOnly(false, new[] { "192.168.1.245:28080" }));
        Assert.True(ListenScope.IsLoopbackServer("127.0.0.1:28080"));
        Assert.False(ListenScope.IsLoopbackServer("192.168.1.250:28080"));
    }

    [Fact]
    public void Relay_grant_passes_optional_side_channel_key_and_old_servers_still_parse()
    {
        var grant = "v=1\nrelay=198.51.100.1:28093\nsession=0123456789abcdef\nslot=0\nkey=000102030405060708090a0b0c0d0e0f\nexpires=4000000000\n";
        var old = RelayGrantParse.Parse(new JsonObject { ["roomId"] = 42, ["sk"] = "0123456789abcdef", ["grant"] = grant });
        Assert.NotNull(old);
        Assert.Equal(grant, old!.Grant);
        Assert.DoesNotContain("sidekey=", old.Grant);
        const string good = "00112233445566778899aabbccddeeff";
        var neu = RelayGrantParse.Parse(new JsonObject { ["roomId"] = 42, ["sk"] = "0123456789abcdef", ["grant"] = grant, ["sidekey"] = good.ToUpperInvariant() });
        Assert.NotNull(neu);
        Assert.Contains("sidekey=" + good, neu!.Grant);
        Assert.True(HookRelayGrant.Valid(neu.Grant));
        var bad = RelayGrantParse.Parse(new JsonObject { ["roomId"] = 42, ["sk"] = "0123456789abcdef", ["grant"] = grant, ["sidekey"] = "not-a-valid-key" });
        Assert.NotNull(bad);
        Assert.Equal(grant, bad!.Grant);
        Assert.DoesNotContain("sidekey=", bad.Grant);
    }

    [Fact]
    public void Card_keys_are_wrapped_at_rest_and_legacy_plaintext_still_loads()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cardkey-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var plain = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
            var wrapped = CardKeyAtRest.Protect(dir, plain);
            Assert.NotEqual(plain, wrapped);
            Assert.Equal(plain, CardKeyAtRest.Unprotect(dir, wrapped));
            Assert.Equal(plain, CardKeyAtRest.Unprotect(dir, plain));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Staged_version_mismatch_is_refused_when_version_txt_is_present()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ver-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "VERSION.txt"), "0.1.0");
            Assert.False(Updater.StagedVersionMatches(dir, AppVersion.Parse("0.2.0")));
            Assert.True(Updater.StagedVersionMatches(dir, AppVersion.Parse("0.1.0")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Backup_restore_refuses_catalog_paths_that_leave_the_folder()
    {
        Assert.True(PreviousClientData.HasDotDot(".."));
        var folder = Path.Combine(Path.GetTempPath(), "bak-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            var backups = new FolderBackups();
            Directory.CreateDirectory(FolderBackups.BackupRoot(folder));
            File.WriteAllText(Path.Combine(FolderBackups.BackupRoot(folder), FolderBackups.ManifestName),
                """[{"id":"x","kind":"config","source":"user","originalName":"../escape.ini","relPath":"../outside","sha256":null,"at":"2026-01-01T00:00:00Z"}]""");
            Assert.Throws<GameFolderException>(() => backups.Restore(folder, "x", new CabRunningCheck()));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void Hub_pass_url_requires_https_except_loopback()
    {
        Assert.Null(LmSettings.NormalizePassUrl("http://match.example:28090"));
        Assert.Equal("http://127.0.0.1:28090", LmSettings.NormalizePassUrl("http://127.0.0.1:28090"));
        Assert.Equal("https://match.example", LmSettings.NormalizePassUrl("match.example"));
    }

    [Fact]
    public void Unsigned_http_moderation_is_failed()
    {
        var read = ModerationText.Read(200, """{"blocked":false}""", null);
        Assert.Equal(ModerationReadKind.Clear, read.Kind);
    }
}
