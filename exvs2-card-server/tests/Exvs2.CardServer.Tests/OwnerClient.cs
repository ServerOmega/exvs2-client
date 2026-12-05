using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Tests;

/// <summary>What a launcher does: derive K from the card, sign in with a challenge, sign every request, check every reply.</summary>
public sealed class OwnerClient(HttpClient http, byte[] cardKey)
{
    public string? SessionId { get; private set; }
    public long CardId { get; private set; }
    private byte[] _sessionKey = Array.Empty<byte>();

    public static OwnerClient For(TestServer s, FakeCard c) => new(s.Owner, CardKeys.Derive(c.AccessCode, c.ChipId).Key);

    public async Task<HttpResponseMessage> SignIn(string? lookupOverride = null)
    {
        var lookup = lookupOverride ?? CardKeys.FromKey(cardKey).Uid;
        var ch = await http.PostAsync("owner/v1/auth/challenge", Json(new JsonObject { ["lookup"] = lookup }));
        var chText = await ch.Content.ReadAsStringAsync();
        Assert.True(ch.IsSuccessStatusCode, chText);
        var c = JsonNode.Parse(chText)!;
        var clientNonce = OwnerCrypto.RandomB64(18);
        var proof = OwnerCrypto.B64Url(OwnerCrypto.Proof(cardKey, (string)c["serverId"]!, (string)c["challengeId"]!, (string)c["nonce"]!, clientNonce));
        var resp = await http.PostAsync("owner/v1/auth/session", Json(new JsonObject { ["challengeId"] = c["challengeId"]!.DeepClone(), ["clientNonce"] = clientNonce, ["proof"] = proof }));
        if (!resp.IsSuccessStatusCode) return resp;
        _sessionKey = OwnerCrypto.SessionKey(cardKey, (string)c["serverId"]!, (string)c["challengeId"]!, (string)c["nonce"]!, clientNonce);
        var body = await resp.Content.ReadAsByteArrayAsync();
        VerifyResponse(resp, clientNonce, body);
        var n = JsonNode.Parse(body)!;
        SessionId = (string)n["sessionId"]!;
        CardId = (long)n["cardId"]!;
        return resp;
    }

    public async Task<(int Status, JsonNode? Body)> Call(HttpMethod method, string path, JsonNode? body = null, byte[]? keyOverride = null, string? nonceOverride = null)
    {
        var bytes = body is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body.ToJsonString());
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = nonceOverride ?? OwnerCrypto.RandomB64(18);
        var sig = OwnerCrypto.Sign(keyOverride ?? _sessionKey, OwnerCrypto.RequestString(method.Method, "/" + path, ts, nonce, OwnerCrypto.Sha256Hex(bytes)));
        using var req = new HttpRequestMessage(method, path);
        req.Headers.TryAddWithoutValidation("Authorization", $"EXVS2-Card session={SessionId}, ts={ts}, nonce={nonce}, sig={sig}");
        if (body is not null) { req.Content = new ByteArrayContent(bytes); req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json"); }
        using var resp = await http.SendAsync(req);
        var rb = await resp.Content.ReadAsByteArrayAsync();
        if (resp.IsSuccessStatusCode || (int)resp.StatusCode == 409) VerifyResponse(resp, nonce, rb);
        return ((int)resp.StatusCode, rb.Length == 0 ? null : JsonNode.Parse(rb));
    }

    private void VerifyResponse(HttpResponseMessage resp, string nonce, byte[] body)
    {
        Assert.True(resp.Headers.TryGetValues("X-EXVS2-Signature", out var v), "reply must be signed");
        var expected = OwnerCrypto.Sign(_sessionKey, OwnerCrypto.ResponseString((int)resp.StatusCode, nonce, OwnerCrypto.Sha256Hex(body)));
        Assert.Equal(expected, v!.First());
    }

    private static StringContent Json(JsonNode n) => new(n.ToJsonString(), Encoding.UTF8, "application/json");
}
