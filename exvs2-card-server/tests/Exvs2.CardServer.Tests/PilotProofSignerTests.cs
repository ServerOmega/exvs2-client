using System.Net;
using System.Security.Cryptography;
using System.Text;
using Exvs2.CardServer.Core.Matchmaking;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24 security audit H1] The Client's side of the matchmaker card proof (X-Pilot-Proof).</summary>
public class PilotProofSignerTests
{
    static readonly byte[] Owner = SHA256.HashData(Encoding.UTF8.GetBytes("test card owner key"));
    const uint Pilot = 2_012_345_678;

    sealed class Capture : HttpMessageHandler
    {
        public readonly List<(HttpRequestMessage Req, byte[] Body)> Seen = new();
        public Func<int, HttpResponseMessage>? Answer;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var body = r.Content is null ? Array.Empty<byte>() : await r.Content.ReadAsByteArrayAsync(ct);
            Seen.Add((r, body));
            return Answer?.Invoke(Seen.Count) ?? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    static PilotProofSigner Signer(Func<DateTimeOffset>? now = null) => new()
    {
        CardKeyFor = p => p == Pilot ? Owner : null,
        Now = now ?? (() => DateTimeOffset.UtcNow),
    };

    /// <summary>The matchmaker's check (exvs2-matchmaking PilotProof.CheckOne), minus the nonce cache.</summary>
    static (uint Pilot, long Ts, string PassId) Verify(string item, string method, string path, byte[] body)
    {
        var parts = item.Split('.');
        Assert.Equal(6, parts.Length);
        Assert.Equal("v1", parts[0]);
        static byte[] FromB64(string s) { s = s.Replace('-', '+').Replace('_', '/'); return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=')); }
        var spki = FromB64(parts[2]);
        var sig = FromB64(parts[5]);
        Assert.Equal(64, sig.Length);
        Assert.InRange(parts[4].Length, 16, 64);
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(spki, out _);
        var text = Encoding.UTF8.GetBytes($"exvs2-tag-pilot-v1\n{parts[1]}\n{method}\n{path}\n{parts[3]}\n{parts[4]}\n{Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant()}");
        Assert.True(key.VerifyData(text, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        return (uint.Parse(parts[1]), long.Parse(parts[3]), PilotProofSigner.B64(SHA256.HashData(spki))[..22]);
    }

    [Fact]
    public void Acting_pilots_match_the_matchmakers_rules()
    {
        Assert.Equal(new uint[] { 7, 9 }, PilotProofSigner.ActingPilots("/tag/rooms", Encoding.UTF8.GetBytes("{\"ownerPilotId\":7,\"toPilotId\":8,\"AmId\":\"9\",\"pilotId\":0}")));
        Assert.Equal(new uint[] { 5 }, PilotProofSigner.ActingPilots("/tag/friends/request", Encoding.UTF8.GetBytes("{\"fromPilotId\":5,\"toPilotId\":6}")));
        Assert.Equal(new uint[] { 42 }, PilotProofSigner.ActingPilots("/mm/tag/room/42", Array.Empty<byte>()));
        Assert.Equal(new uint[] { 42 }, PilotProofSigner.ActingPilots("/tag/rooms/pilot/42/selected", Array.Empty<byte>()));
        Assert.Empty(PilotProofSigner.ActingPilots("/tag/presence", Encoding.UTF8.GetBytes("{\"inner\":{\"pilotId\":3}}")));   // top level only
        Assert.Empty(PilotProofSigner.ActingPilots("/players", Encoding.UTF8.GetBytes("{\"pilotId\":3}")));
        Assert.Empty(PilotProofSigner.ActingPilots("/tag/names", Encoding.UTF8.GetBytes("not json")));
    }

    [Fact]
    public void Card_key_is_the_hub_card_sign_in_key()
    {
        using var ours = PilotProofSigner.CardKey(Owner);
        using var hub = Exvs2LmStandin.Relay.CardSignin.CardKey(Owner);
        Assert.Equal(hub.ExportSubjectPublicKeyInfo(), ours.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public async Task A_card_on_this_client_signs_its_tag_request_and_the_body_is_unchanged()
    {
        var cap = new Capture();
        using var http = new HttpClient(PilotProofSigner.Wrap(cap, Signer()));
        var json = "{\"pilotId\":" + Pilot + ",\"name\":\"ＡＢＣ\"}";
        using var resp = await http.PostAsync("http://mm.test/tag/names", new StringContent(json, Encoding.UTF8, "application/json"));
        var (req, body) = Assert.Single(cap.Seen);
        Assert.Equal(json, Encoding.UTF8.GetString(body));
        Assert.Equal("application/json", req.Content!.Headers.ContentType!.MediaType);
        var header = Assert.Single(req.Headers.GetValues(PilotProofSigner.Header));
        var (p, ts, passId) = Verify(header, "POST", "/tag/names", body);
        Assert.Equal(Pilot, p);
        Assert.InRange(ts, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 5);
        using var k = PilotProofSigner.CardKey(Owner);
        Assert.Equal(PilotProofSigner.B64(SHA256.HashData(k.ExportSubjectPublicKeyInfo()))[..22], passId);
    }

    [Fact]
    public async Task Get_routes_sign_the_pilot_in_the_path()
    {
        var cap = new Capture();
        using var http = new HttpClient(PilotProofSigner.Wrap(cap, Signer()));
        using var resp = await http.GetAsync($"http://mm.test/tag/room/{Pilot}");
        var header = Assert.Single(cap.Seen[0].Req.Headers.GetValues(PilotProofSigner.Header));
        Assert.Equal(Pilot, Verify(header, "GET", $"/tag/room/{Pilot}", Array.Empty<byte>()).Pilot);
    }

    [Fact]
    public async Task Other_players_and_other_paths_go_out_unsigned()
    {
        var cap = new Capture();
        using var http = new HttpClient(PilotProofSigner.Wrap(cap, Signer()));
        using var a = await http.PostAsync("http://mm.test/tag/names", new StringContent("{\"pilotId\":123}", Encoding.UTF8, "application/json"));
        using var b = await http.PostAsync("http://mm.test/match", new StringContent("{\"pilotId\":" + Pilot + "}", Encoding.UTF8, "application/json"));
        using var c = await http.GetAsync("http://mm.test/players");
        Assert.All(cap.Seen, s => Assert.False(s.Req.Headers.Contains(PilotProofSigner.Header)));
        var off = new PilotProofSigner { CardKeyFor = _ => Owner, Enabled = false };
        using var http2 = new HttpClient(PilotProofSigner.Wrap(cap, off));
        using var d = await http2.GetAsync($"http://mm.test/tag/room/{Pilot}");
        Assert.False(cap.Seen[^1].Req.Headers.Contains(PilotProofSigner.Header));
    }

    [Fact]
    public async Task A_far_off_pc_clock_is_corrected_from_the_matchmakers_date_and_retried_once()
    {
        var serverNow = DateTimeOffset.UtcNow.AddHours(2);
        var cap = new Capture
        {
            Answer = n =>
            {
                var r = n == 1
                    ? new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"error\":\"pilot-proof-invalid\"}") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
                if (n == 1) r.Headers.TryAddWithoutValidation("X-Tag-Key", "proof-invalid");
                r.Headers.Date = serverNow;
                return r;
            },
        };
        var signer = Signer();
        using var http = new HttpClient(PilotProofSigner.Wrap(cap, signer));
        var json = "{\"pilotId\":" + Pilot + "}";
        using var resp = await http.PostAsync("http://mm.test/tag/presence", new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(2, cap.Seen.Count);
        var first = Verify(cap.Seen[0].Req.Headers.GetValues(PilotProofSigner.Header).Single(), "POST", "/tag/presence", cap.Seen[0].Body);
        var second = Verify(cap.Seen[1].Req.Headers.GetValues(PilotProofSigner.Header).Single(), "POST", "/tag/presence", cap.Seen[1].Body);
        Assert.Equal(json, Encoding.UTF8.GetString(cap.Seen[1].Body));
        Assert.InRange(second.Ts - first.Ts, 7000, 7400);
        Assert.InRange(signer.ServerOffset.TotalMinutes, 119, 121);
    }

    [Fact]
    public async Task A_missing_card_proof_is_not_a_rejected_key()
    {
        var cap = new Capture
        {
            Answer = _ =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}") };
                r.Headers.TryAddWithoutValidation("X-Tag-Key", "proof-required");
                return r;
            },
        };
        var watch = new TagAuthWatch(cap);
        using var http = new HttpClient(watch);
        using var resp = await http.GetAsync("http://mm.test/tag/room/5");
        Assert.False(watch.Rejected);
        Assert.True(PilotProofSigner.IsProofRefusal("proof-invalid"));
        Assert.False(PilotProofSigner.IsProofRefusal("revoked"));
    }
}
