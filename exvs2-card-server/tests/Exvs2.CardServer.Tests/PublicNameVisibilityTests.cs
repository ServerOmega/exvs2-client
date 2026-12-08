using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class PublicNameVisibilityTests
{
    [Fact]
    public void Missing_preferences_are_visible_but_retired_legacy_hides_and_explicit_choices_survive()
    {
        var dir = Directory.CreateTempSubdirectory("public-name-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, PlayerHideStore.FileName + ".bak-web-20261201-120000"), "[7]");
            var store = new PlayerHideStore(dir, Assert.Fail);
            Assert.True(store.IsHidden(7));
            Assert.False(store.IsHidden(8));
            store.Set(7, false);
            store.Set(8, true);
            var again = new PlayerHideStore(dir, Assert.Fail);
            Assert.False(again.IsHidden(7));
            Assert.True(again.IsHidden(8));
            Assert.False(again.IsHidden(9));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(PlayerHideStore.PreferencesFileName)]
    [InlineData(PlayerHideStore.FileName)]
    public void Corrupt_visibility_fails_closed_instead_of_reenabling_public_names(string file)
    {
        var dir = Directory.CreateTempSubdirectory("public-name-bad-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, file), "{bad");
            var warnings = new List<string>();
            var store = new PlayerHideStore(dir, warnings.Add);
            Assert.True(store.IsHidden(7));
            Assert.True(store.IsHidden(8));
            Assert.Single(warnings);
            store.Set(7, false);
            var again = new PlayerHideStore(dir, _ => { });
            Assert.False(again.IsHidden(7));
            Assert.True(again.IsHidden(8));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Owner_only_hide_is_immediate_blank_and_preserves_profile_preferences()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var lifetime = c;
        var card = FakeCard.Make(961);
        await ParityWebTests.CardIn(c, card);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostRaw("api/card/public-name", new { visible = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.Http.GetAsync("api/card/public-name")).StatusCode);
        await c.Post("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId });
        var id = Assert.Single(c.Rt.Parity.Here.Active());
        var other = await CurrentRoomTests.MakeCard(c, 962, "OTHER");
        Assert.True((await c.Get("api/card/public-name"))["visible"]!.GetValue<bool>());
        await c.Post("api/card/profile-share", new { share = false });
        var profile = c.Rt.Parity.Share.IsSharing(id);
        var hidden = await c.Post("api/card/public-name", new { visible = false, cardId = other.Id });
        Assert.False(hidden["visible"]!.GetValue<bool>());
        Assert.True(hidden["presenceUpdated"]!.GetValue<bool>());
        Assert.False(c.Rt.Parity.Hidden.IsHidden(other.Id));
        Assert.True(new PlayerHideStore(c.Data, Assert.Fail).IsHidden(id));
        Assert.Equal(profile, c.Rt.Parity.Share.IsSharing(id));
        var calls = mm.Snapshot().Where(x => x.Path == "/tag/presence").ToList();
        Assert.Contains(calls, x => JsonNode.Parse(x.Body)?["leave"]?.GetValue<bool>() == true);
        var last = JsonNode.Parse(calls.Last(x => JsonNode.Parse(x.Body)?["leave"] is null).Body)!;
        Assert.True(last["hidden"]!.GetValue<bool>());
        Assert.Equal("", last["name"]!.GetValue<string>());
        Assert.False(last["shareProfile"]!.GetValue<bool>());
        Assert.Null(last["profile"]);
        Assert.Empty((await c.Get("api/players"))["here"]!.AsArray());
        using var crossSite = new HttpRequestMessage(HttpMethod.Post, "api/card/public-name")
        { Content = new StringContent("{\"visible\":true}", Encoding.UTF8, "application/json") };
        crossSite.Headers.Add("Origin", "https://not-this-client.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.SendAsync(crossSite)).StatusCode);
        Assert.True(c.Rt.Parity.Hidden.IsHidden(id));
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/card/public-name", new { })).StatusCode);
        var visible = await c.Post("api/card/public-name", new { visible = true });
        Assert.True(visible["visible"]!.GetValue<bool>());
        last = JsonNode.Parse(mm.Snapshot().Last(x => x.Path == "/tag/presence" && JsonNode.Parse(x.Body)?["leave"] is null).Body)!;
        Assert.False(last["hidden"]!.GetValue<bool>());
        Assert.False(string.IsNullOrEmpty(last["name"]!.GetValue<string>()));
        Assert.Equal(profile, c.Rt.Parity.Share.IsSharing(id));
    }

    [Fact]
    public async Task Card_out_uses_same_authenticated_endpoint_and_does_not_broadcast_to_other_servers()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var lifetime = c;
        await ParityWebTests.CardIn(c, FakeCard.Make(963));
        var id = Assert.Single(c.Rt.Parity.Here.Active());
        await c.Rt.Parity.SendAsync(new[] { id }, default);
        var ended = await c.Rt.Server!.Context.Game.HandleAsync(new FakeCab().Charge(), default);
        Assert.Equal(Error.Success, ended.Error);
        Assert.DoesNotContain(id, c.Rt.Parity.Here.Active());
        await c.Rt.Parity.SendAsync(Array.Empty<long>(), default);
        var calls = mm.Snapshot().Where(x => x.Path == "/tag/presence").ToList();
        Assert.Contains(calls, x => JsonNode.Parse(x.Body)?["leave"]?.GetValue<bool>() == true);
        Assert.All(calls, x => Assert.Equal("fake-tag-secret-for-tests", x.Secret));
    }

    [Fact]
    public async Task Hide_waits_out_an_inflight_visible_report_then_leaves_and_sends_only_hidden_metadata()
    {
        var (c, _) = await ParityWebTests.Start();
        await using var lifetime = c;
        await ParityWebTests.CardIn(c, FakeCard.Make(965));
        var id = Assert.Single(c.Rt.Parity.Here.Active());
        await c.Rt.Parity.SendAsync(new[] { id }, default);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new Capture
        {
            BeforeResponse = async (body, ct) =>
            {
                if (JsonNode.Parse(body)?["hidden"]?.GetValue<bool>() != false) return;
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            },
        };
        c.Rt.Parity.Remote = new PlayerListClient(capture);
        var sending = c.Rt.Parity.SendAsync(new[] { id }, default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var hiding = c.Rt.Parity.SetPublicNameAsync(id, false, default);
            Assert.True(c.Rt.Parity.Hidden.IsHidden(id));
            release.TrySetResult();
            await sending;
            Assert.True(await hiding);
            Assert.True(capture.Calls.Count >= 3);
            foreach (var call in capture.Calls.Skip(1))
            {
                var body = JsonNode.Parse(call.Body)!;
                Assert.True(body["leave"]?.GetValue<bool>() == true ||
                    (body["hidden"]?.GetValue<bool>() == true && body["name"]!.GetValue<string>() == ""));
            }
        }
        finally { release.TrySetResult(); }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Optional_presence_failure_does_not_block_preference_save_or_matching_and_has_no_tight_retry_loop(HttpStatusCode status)
    {
        var (c, _) = await ParityWebTests.Start();
        await using var lifetime = c;
        var savedServer = c.Rt.Servers.Add(c.Rt.Config.Config.Matchmaking.MatchUrl, "Fixture server");
        c.Rt.Servers.SetSecret(savedServer.Id, "synthetic-existing-server-key");
        var missing = new Capture(status);
        c.Rt.Parity.Remote = new PlayerListClient(missing);
        var card = FakeCard.Make(964);
        await ParityWebTests.CardIn(c, card);
        await c.Post("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId });
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), default);
        var before = missing.Calls.Count;
        var result = await c.Post("api/card/public-name", new { visible = false });
        Assert.False(result["visible"]!.GetValue<bool>());
        Assert.False(result["presenceUpdated"]!.GetValue<bool>());
        Assert.InRange(missing.Calls.Count - before, 2, 3);
        Assert.True(c.Rt.Server is not null);
        Assert.False(c.Rt.TagKeys.AccessBlocked(savedServer.Id));
        var ctx = c.Rt.Server!.Context;
        var allowed = ctx.Game.GateMatchmaking!.Invoke(ctx.Matchmaking);
        Assert.NotNull(allowed);
        Assert.Equal(c.Rt.Config.Config.Matchmaking.MatchUrl, allowed.MatchUrl);
    }

    internal sealed class Capture(HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        internal List<(string Origin, string Path, string Body, string? Secret, string? Proof)> Calls { get; } = new();
        internal Func<string, CancellationToken, Task>? BeforeResponse { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.RequestUri!.GetLeftPart(UriPartial.Authority), request.RequestUri.AbsolutePath, body,
                request.Headers.TryGetValues("X-Tag-Secret", out var secret) ? secret.Single() : null,
                request.Headers.TryGetValues(PilotProofSigner.Header, out var proof) ? proof.Single() : null));
            if (BeforeResponse is { } before) await before(body, ct);
            return new(status) { Content = new StringContent("{\"ok\":true}") };
        }
    }

    [Fact]
    public async Task Oversize_presence_is_not_sent_or_retried()
    {
        var capture = new Capture();
        var client = new PlayerListClient(capture);
        var report = new PresenceReport(123, "Fixture", false, "wired", "unknown", 1)
        { ShareProfile = true, Profile = new { title = new string('x', 40 * 1024) } };
        Assert.False(await client.SendAsync("https://presence.example/match", "synthetic-fixture-key", report, default));
        Assert.Empty(capture.Calls);
    }

    [Fact]
    public async Task Existing_serializer_and_card_proof_cover_visible_hidden_and_leave_with_bounded_sanitized_bodies()
    {
        const uint pilot = 2_000_009_991;
        var key = SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-public-presence-fixture-owner"));
        var signer = new PilotProofSigner { CardKeyFor = id => id == pilot ? key : null };
        var capture = new Capture();
        var handler = PilotProofSigner.Wrap(capture, signer);
        var client = new PlayerListClient(handler);
        var visible = new PresenceReport(pilot, "Arena Fixture", false, "wired", "stable", 1);
        Assert.True(await client.SendAsync("https://presence.example/match", "synthetic-scoped-fixture-key", visible, default));
        Assert.True(await client.SendAsync("https://presence.example/match", "synthetic-scoped-fixture-key",
            visible with { Hidden = true, Name = "PRIVATE-NAME", Connection = "adapter-secret", Quality = "unverified-text",
                ShareProfile = true, Profile = new { name = "PRIVATE-PROFILE-NAME", key = "PRIVATE-PROFILE-KEY" } }, default));
        await client.LeaveAsync("https://presence.example/match", "synthetic-scoped-fixture-key", pilot, default);
        Assert.Equal(3, capture.Calls.Count);
        foreach (var call in capture.Calls)
        {
            Assert.Equal("https://presence.example", call.Origin);
            Assert.Equal("/tag/presence", call.Path);
            Assert.NotNull(call.Proof);
            var parts = call.Proof!.Split('.');
            Assert.Equal(6, parts.Length);
            static byte[] Decode(string text)
            {
                var b64 = text.Replace('-', '+').Replace('_', '/');
                return Convert.FromBase64String(b64.PadRight((b64.Length + 3) / 4 * 4, '='));
            }
            using var proofKey = ECDsa.Create();
            proofKey.ImportSubjectPublicKeyInfo(Decode(parts[2]), out _);
            var signed = PilotProofSigner.Text(pilot, "POST", "/tag/presence", long.Parse(parts[3]), parts[4],
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(call.Body))).ToLowerInvariant());
            Assert.True(proofKey.VerifyData(signed, Decode(parts[5]), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            Assert.InRange(Encoding.UTF8.GetByteCount(call.Body), 1, 32768);
            Assert.DoesNotContain("synthetic-scoped-fixture-key", call.Body);
            Assert.DoesNotContain("PRIVATE-NAME", call.Body);
            Assert.DoesNotContain("adapter-secret", call.Body);
            Assert.DoesNotContain("unverified-text", call.Body);
            Assert.DoesNotContain("PRIVATE-PROFILE", call.Body);
        }
        var hidden = JsonNode.Parse(capture.Calls[1].Body)!;
        Assert.True(hidden["hidden"]!.GetValue<bool>());
        Assert.Equal("", hidden["name"]!.GetValue<string>());
        Assert.Equal("unknown", hidden["connection"]!.GetValue<string>());
        Assert.Equal("unknown", hidden["quality"]!.GetValue<string>());
        var leave = JsonNode.Parse(capture.Calls[2].Body)!.AsObject();
        Assert.Equal(2, leave.Count);
        Assert.True(leave["leave"]!.GetValue<bool>());
        var fixtureDir = Environment.GetEnvironmentVariable("EXVS2_PUBLIC_PRESENCE_FIXTURES");
        if (!string.IsNullOrEmpty(fixtureDir))
        {
            Directory.CreateDirectory(fixtureDir);
            for (var i = 0; i < 3; i++)
                File.WriteAllText(Path.Combine(fixtureDir, new[] { "public-presence-visible.json", "public-presence-hidden.json", "public-presence-leave.json" }[i]), capture.Calls[i].Body);
        }
    }
}
