using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Security.Secrets;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>SecretFiles and MmTrust are process-wide; these run alone so other tests keep plain secrets and no signature checks.</summary>
[CollectionDefinition("GlobalSecurityState", DisableParallelization = true)]
public sealed class GlobalSecurityStateCollection { }

/// <summary>[2026-11-27 plan §7] secrets at rest.</summary>
[Collection("GlobalSecurityState")]
public sealed class SecretFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "exvs2-secrets-" + Guid.NewGuid().ToString("N")[..8]);
    public SecretFilesTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { SecretFiles.Reset(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static SecretProbe Fail(string id) => new(id, false, "test");

    /// <summary>A stand-in for a keyring: values live in memory, the file holds only a reference.</summary>
    private sealed class FakeKeyring : ISecretCodec
    {
        public readonly Dictionary<string, string> Items = new();
        public string Id => "ss";
        public string Label => "fake keyring";
        public string Protect(string name, string value) { Items[name] = value; return "ref"; }
        public string? Unprotect(string name, string payload) => Items.TryGetValue(name, out var v) ? v : null;
        public void Forget(string name) => Items.Remove(name);
    }

    [Fact]
    public void Probe_order_falls_back_dpapi_then_keyring_then_key_file()
    {
        var ring = new FakeKeyring();
        SecretFiles.Configure(_dir, null, () => Fail("dpapi"), () => new("ss", true, "ok"), _ => ring);
        Assert.Equal("ss", SecretFiles.Active.Id);
        Assert.False(File.Exists(Path.Combine(_dir, KeyFileCodec.FileName)));   // not created when not needed
        var p = Path.Combine(_dir, "relay.token");
        SecretFiles.WriteText(p, "tok-123");
        Assert.DoesNotContain("tok-123", File.ReadAllText(p));
        Assert.Equal("tok-123", SecretFiles.ReadText(p));
        SecretFiles.Delete(p);
        Assert.Empty(ring.Items);   // the keyring item goes with the file

        SecretFiles.Configure(_dir, null, () => Fail("dpapi"), () => Fail("ss"));
        Assert.Equal("kf", SecretFiles.Active.Id);
        Assert.True(File.Exists(Path.Combine(_dir, KeyFileCodec.FileName)));
        Assert.Contains(SecretFiles.Probes, x => x.Id == "dpapi" && !x.Ok);
        Assert.Contains(SecretFiles.Probes, x => x.Id == "ss" && !x.Ok);
    }

    [Fact]
    public void Key_file_entries_are_gcm_sealed_bound_to_their_name_and_owner_only()
    {
        SecretFiles.Configure(_dir, "kf");
        var a = Path.Combine(_dir, "servers", "a.secret"); var b = Path.Combine(_dir, "servers", "b.secret");
        Directory.CreateDirectory(Path.GetDirectoryName(a)!);
        SecretFiles.WriteText(a, "secret-A");
        SecretFiles.WriteText(b, "secret-B");
        var raw = File.ReadAllText(a);
        Assert.StartsWith(SecretFiles.Prefix + "kf:", raw);
        Assert.DoesNotContain("secret-A", raw);
        Assert.True(OwnerOnlyFile.IsOwnerOnly(a));
        Assert.True(OwnerOnlyFile.IsOwnerOnly(Path.Combine(_dir, KeyFileCodec.FileName)));

        // swapping two files' contents doesn't swap the secrets: the name is in the GCM AAD
        File.WriteAllText(b, raw);
        Assert.Null(SecretFiles.ReadText(b));
        // a flipped byte is refused, not decoded into garbage
        var env = raw.ToCharArray(); var i = env.Length - 5; env[i] = env[i] == 'A' ? 'B' : 'A';
        File.WriteAllText(a, new string(env));
        Assert.Null(SecretFiles.ReadText(a));
    }

    [Fact]
    public void Passphrase_wraps_the_key_and_a_wrong_one_is_refused()
    {
        SecretFiles.Configure(_dir, "kf");
        var p = Path.Combine(_dir, "lm.code");
        SecretFiles.WriteText(p, "code-9");
        var kf = SecretFiles.KeyFile!;
        kf.SetPassphrase("correct horse battery");
        Assert.True(kf.Wrapped);
        Assert.Null(JsonNode.Parse(File.ReadAllText(kf.KeyPath))!["key"]?.GetValue<string>());   // only the wrapped copy is stored

        // next start: locked until unlocked
        SecretFiles.Configure(_dir, "kf");
        kf = SecretFiles.KeyFile!;
        Assert.True(kf.Locked);
        Assert.Null(SecretFiles.ReadText(p));
        Assert.False(kf.Unlock("wrong passphrase"));
        Assert.True(kf.Locked);
        Assert.True(kf.Unlock("correct horse battery"));
        Assert.Equal("code-9", SecretFiles.ReadText(p));

        kf.SetPassphrase(null);
        SecretFiles.Configure(_dir, "kf");
        Assert.False(SecretFiles.KeyFile!.Locked);
        Assert.Equal("code-9", SecretFiles.ReadText(p));
    }

    [Fact]
    public void Migration_backs_up_plain_files_owner_only_then_seals_them_once()
    {
        var p = Path.Combine(_dir, "relay.token");
        File.WriteAllText(p, "plain-token\n");
        string? logged = null;
        SecretFiles.Log = s => logged += s + "\n";
        try
        {
            SecretFiles.Configure(_dir, "kf");
            var r = SecretFiles.Migrate(new[] { p, Path.Combine(_dir, "missing.secret") });
            Assert.Equal(new[] { "relay.token" }, r.Moved);
            Assert.NotNull(r.BackupDir);
            var copy = Path.Combine(r.BackupDir!, "relay.token");
            Assert.Equal("plain-token\n", File.ReadAllText(copy));
            Assert.True(OwnerOnlyFile.IsOwnerOnly(copy));
            Assert.StartsWith(SecretFiles.Prefix, File.ReadAllText(p));
            Assert.Equal("plain-token", SecretFiles.ReadText(p));
            Assert.Empty(SecretFiles.Migrate(new[] { p }).Moved);   // idempotent
            Assert.DoesNotContain("plain-token", logged);            // the log names files, never values
        }
        finally { SecretFiles.Log = null; }
    }

    [Fact]
    public void Unconfigured_stays_plain_text()
    {
        SecretFiles.Reset();
        var p = Path.Combine(_dir, "x.secret");
        SecretFiles.WriteText(p, "v");
        Assert.Equal("v", File.ReadAllText(p));
        Assert.Equal("v", SecretFiles.ReadText(p));
    }

    [Fact]
    public void Write_keeps_the_file_when_the_owner_only_acl_step_fails()
    {
        var prev = OwnerOnlyFile.RestrictOverride;
        string? logged = null;
        OwnerOnlyFile.Log = s => logged += s + "\n";
        OwnerOnlyFile.RestrictOverride = _ => throw new UnauthorizedAccessException("Access to the path is denied.");
        try
        {
            var p = Path.Combine(_dir, "kept.secret");
            OwnerOnlyFile.WriteAllText(p, "hello");
            Assert.Equal("hello", File.ReadAllText(p));
            Assert.Contains("UnauthorizedAccessException", logged);
            Assert.DoesNotContain("hello", logged);
        }
        finally
        {
            OwnerOnlyFile.RestrictOverride = prev;
            OwnerOnlyFile.Log = null;
        }
    }

    /// <summary>A stand-in keyring keyed by instance + name, like Secret Service.</summary>
    private sealed class InstancedKeyring : ISecretCodec
    {
        public readonly Dictionary<(string Inst, string Name), string> Items = new();
        public string Instance { get; set; } = "";
        public string Id => "ss";
        public string Label => "fake keyring";
        public string Protect(string name, string value) { Items[(Instance, name)] = value; return Instance; }
        public string? Unprotect(string name, string payload) => Items.TryGetValue((payload, name), out var v) ? v : null;
        public void Forget(string name) => Items.Remove((Instance, name));
    }

    [Fact]
    public void Instance_id_prefers_install_id_so_a_copied_data_folder_keeps_the_tag_secret()
    {
        var a = Path.Combine(_dir, "oldpack", "data");
        var b = Path.Combine(_dir, "newpack", "data");
        Directory.CreateDirectory(a); Directory.CreateDirectory(b);
        Assert.Equal(SecretFiles.PathInstanceId(a), SecretFiles.InstanceId(a));
        Assert.NotEqual(SecretFiles.InstanceId(a), SecretFiles.InstanceId(b));

        var id = "0123456789abcdef0123456789abcdef";
        File.WriteAllText(Path.Combine(a, SecretFiles.InstallIdFile), id);
        File.WriteAllText(Path.Combine(b, SecretFiles.InstallIdFile), id);
        Assert.Equal(SecretFiles.InstanceId(a), SecretFiles.InstanceId(b));
        Assert.NotEqual(SecretFiles.PathInstanceId(a), SecretFiles.InstanceId(a));

        var ring = new InstancedKeyring();
        // older Client: no install.id, keyring item is stored under the data-dir hash
        File.Delete(Path.Combine(a, SecretFiles.InstallIdFile));
        SecretFiles.Configure(a, "ss", () => Fail("dpapi"), () => new("ss", true, "ok"), inst => { ring.Instance = inst; return ring; });
        Assert.Equal(SecretFiles.PathInstanceId(a), SecretFiles.ActiveInstance);
        var secret = Path.Combine(a, "tag.secret");
        SecretFiles.WriteText(secret, "invite-code-value");
        var oldInst = SecretFiles.ActiveInstance!;
        Assert.Equal(oldInst, File.ReadAllText(secret).Trim().Split(':').Last());
        Assert.Equal("invite-code-value", ring.Items[(oldInst, "tag.secret")]);

        // a new pack: copy the secret file and the same install.id; the data dir path changes
        File.WriteAllText(Path.Combine(a, SecretFiles.InstallIdFile), id);
        File.WriteAllText(Path.Combine(b, SecretFiles.InstallIdFile), id);
        File.Copy(secret, Path.Combine(b, "tag.secret"));
        SecretFiles.Configure(b, "ss", () => Fail("dpapi"), () => new("ss", true, "ok"), inst => { ring.Instance = inst; return ring; });
        Assert.Equal(SecretFiles.InstanceId(b), SecretFiles.ActiveInstance);
        Assert.NotEqual(oldInst, SecretFiles.ActiveInstance);
        Assert.Equal("invite-code-value", SecretFiles.ReadText(Path.Combine(b, "tag.secret")));
        // re-sealed under the install.id instance; the old pack's keyring item is still there
        Assert.Equal(SecretFiles.ActiveInstance, File.ReadAllText(Path.Combine(b, "tag.secret")).Trim().Split(':').Last());
        Assert.Equal("invite-code-value", ring.Items[(oldInst, "tag.secret")]);
        Assert.Equal("invite-code-value", ring.Items[(SecretFiles.ActiveInstance!, "tag.secret")]);
    }
}

/// <summary>[2026-11-27 plan §6] signed matchmaker replies, checked by the Client.</summary>
[Collection("GlobalSecurityState")]
public sealed class MmSignatureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "exvs2-mmtrust-" + Guid.NewGuid().ToString("N")[..8]);
    public MmSignatureTests() { Directory.CreateDirectory(_dir); MmTrust.Configure(_dir); }
    public void Dispose() { MmTrust.Reset(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    /// <summary>Signs like the matchmaker's ResponseSigningMiddleware (same string, ES256 P1363, srv1- id).</summary>
    private sealed class FakeMm : HttpMessageHandler
    {
        public ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public ECDsa? Prev;
        public bool Sign = true, Tamper;
        public string Body = "{\"ok\":true}";
        public HttpStatusCode Status = HttpStatusCode.OK;
        public byte[] Spki => Key.ExportSubjectPublicKeyInfo();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.RequestUri!.AbsolutePath == "/match/identity") return Identity();
            var reqBody = req.Content is null ? Array.Empty<byte>() : await req.Content.ReadAsByteArrayAsync(ct);
            var body = Encoding.UTF8.GetBytes(Body);
            var res = new HttpResponseMessage(Status) { Content = new ByteArrayContent(body) };
            var nonce = req.Headers.TryGetValues(MmSignatureHandler.NonceHeader, out var n) ? n.First() : null;
            if (Sign && nonce is not null)
            {
                var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var s = MmTrust.SignedString(req.Method.Method, req.RequestUri.PathAndQuery, (int)Status, ts, nonce, reqBody, Tamper ? Encoding.UTF8.GetBytes("other") : body);
                var sig = MmTrust.Url(Key.SignData(Encoding.UTF8.GetBytes(s), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
                res.Headers.TryAddWithoutValidation(MmSignatureHandler.SigHeader, $"v1.{MmTrust.IdOf(Spki)}.{ts}.{sig}");
                res.Headers.TryAddWithoutValidation(MmSignatureHandler.KeyHeader, MmTrust.Url(Spki));
            }
            return res;
        }

        private HttpResponseMessage Identity()
        {
            var spki = MmTrust.Url(Spki);
            var d = new JsonObject { ["v"] = 1, ["type"] = "exvs2-mm-identity", ["serverId"] = MmTrust.IdOf(Spki), ["spki"] = spki, ["issuedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
            if (Prev is not null)
            {
                d["prev"] = MmTrust.Url(Prev.ExportSubjectPublicKeyInfo());
                d["prevSig"] = MmTrust.Url(Prev.SignData(Encoding.UTF8.GetBytes("exvs2-mm-rotate-v1\n" + spki), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            }
            d["sig"] = MmTrust.Url(Key.SignData(MmTrust.Canonical(d), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(d.ToJsonString()) };
        }
    }

    private static HttpClient Client(FakeMm mm, long max = 1 << 20) => new(new MmSignatureHandler(mm, max)) { BaseAddress = new Uri("http://mm.test:28090/") };

    [Fact]
    public async Task First_signed_reply_pins_the_key_then_unsigned_or_forged_replies_are_refused()
    {
        var mm = new FakeMm();
        using var c = Client(mm);
        Assert.Equal("{\"ok\":true}", await c.GetStringAsync("match/servers"));
        var origin = "http://mm.test:28090";
        Assert.Equal(MmTrust.IdOf(mm.Spki), MmTrust.Pins[origin].ServerId);
        // a POST body is covered too
        Assert.True((await c.PostAsync("match/x?y=1", new StringContent("{\"a\":1}"))).IsSuccessStatusCode);

        mm.Sign = false;
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => c.GetStringAsync("match/servers"));
        Assert.Contains("refused", ex.Message);
        mm.Sign = true; mm.Tamper = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => c.GetStringAsync("match/servers"));
        // a busy/down server's own unsigned 503 still gets through (it's not data)
        mm.Sign = false; mm.Tamper = false; mm.Status = HttpStatusCode.ServiceUnavailable;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await c.GetAsync("match/servers")).StatusCode);
    }

    [Fact]
    public async Task Pin_mode_still_works_with_any_unsigned_server_and_off_skips_everything()
    {
        var mm = new FakeMm { Sign = false };
        using var c = Client(mm);
        Assert.Equal("{\"ok\":true}", await c.GetStringAsync("match/servers"));
        Assert.Equal("unsigned", MmTrust.Seen["http://mm.test:28090"].State);
        MmTrust.SetMode(MmSigMode.Require);
        await Assert.ThrowsAsync<HttpRequestException>(() => c.GetStringAsync("match/servers"));
        MmTrust.SetMode(MmSigMode.Off);
        Assert.Equal("{\"ok\":true}", await c.GetStringAsync("match/servers"));
    }

    [Fact]
    public async Task A_new_key_needs_a_rotation_proof_signed_by_the_old_one()
    {
        var mm = new FakeMm();
        using var c = Client(mm);
        await c.GetStringAsync("match/servers");
        var old = mm.Key;

        // an attacker's key with no proof: refused, state "changed" until the user accepts it
        mm.Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await Assert.ThrowsAsync<HttpRequestException>(() => c.GetStringAsync("match/servers"));
        Assert.Equal("changed", MmTrust.Seen["http://mm.test:28090"].State);
        Assert.True(MmTrust.AcceptNewKey("http://mm.test:28090"));
        Assert.Equal("{\"ok\":true}", await c.GetStringAsync("match/servers"));

        // the real server rotating: identity carries prev + prevSig from the pinned key → accepted on its own
        var pinned = mm.Key;
        mm.Key = ECDsa.Create(ECCurve.NamedCurves.nistP256); mm.Prev = pinned;
        Assert.Equal("{\"ok\":true}", await c.GetStringAsync("match/servers"));
        Assert.Equal(MmTrust.IdOf(mm.Spki), MmTrust.Pins["http://mm.test:28090"].ServerId);
        GC.KeepAlive(old);
    }

    [Fact]
    public async Task Trust_list_mode_accepts_only_listed_keys()
    {
        var mm = new FakeMm();
        using var c = Client(mm);
        Assert.Null(MmTrust.Trust("not a key", null));
        var id = MmTrust.Trust(MmTrust.Url(mm.Spki), "home");
        Assert.Equal(MmTrust.IdOf(mm.Spki), id);
        MmTrust.SetMode(MmSigMode.TrustList);
        Assert.Equal("{\"ok\":true}", await c.GetStringAsync("match/servers"));
        var other = new FakeMm();
        using var c2 = new HttpClient(new MmSignatureHandler(other)) { BaseAddress = new Uri("http://other.test:28090/") };
        await Assert.ThrowsAsync<HttpRequestException>(() => c2.GetStringAsync("match/servers"));
        Assert.Equal("untrusted", MmTrust.Seen["http://other.test:28090"].State);
    }

    [Fact]
    public async Task Reply_size_cap_applies_before_any_signature_check()
    {
        var mm = new FakeMm { Body = new string('x', 5000) };
        using var c = Client(mm, max: 1000);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => c.GetStringAsync("match/servers"));
        Assert.Contains("too large", ex.Message);
        Assert.False(MmTrust.Pins.ContainsKey("http://mm.test:28090"));
    }

    [Fact]
    public void Trust_file_survives_a_restart()
    {
        var mm = new FakeMm();
        MmTrust.Trust(MmTrust.Url(mm.Spki), "x");
        MmTrust.SetMode(MmSigMode.Require);
        MmTrust.Configure(_dir);
        Assert.Equal(MmSigMode.Require, MmTrust.Mode);
        Assert.Single(MmTrust.Trusted);
    }

    [Fact]
    public void TwinKey_pairs_the_usual_http_and_https_ports()
    {
        Assert.Equal(MmTrust.TwinKey("http://mm.test:28090"), MmTrust.TwinKey("https://mm.test:28443"));
        Assert.True(MmTrust.SameServer("http://mm.test:28090", "https://mm.test:28443"));
        Assert.True(MmTrust.SameServer("https://mm.test:8443", "http://mm.test:8080"));
        Assert.False(MmTrust.SameServer("http://mm.test:28090", "http://other.test:28090"));
    }

    [Fact]
    public async Task Https_and_http_of_one_matchmaker_share_the_same_remembered_key()
    {
        MmTrust.SetMode(MmSigMode.Pin);
        var httpsMm = new FakeMm();
        using var https = new HttpClient(new MmSignatureHandler(httpsMm)) { BaseAddress = new Uri("https://mm.test:28443/") };
        Assert.Equal("{\"ok\":true}", await https.GetStringAsync("match/servers"));
        Assert.Equal(MmTrust.IdOf(httpsMm.Spki), MmTrust.Pins["https://mm.test:28443"].ServerId);

        var httpMm = new FakeMm { Key = httpsMm.Key };
        using var http = new HttpClient(new MmSignatureHandler(httpMm)) { BaseAddress = new Uri("http://mm.test:28090/") };
        Assert.Equal("{\"ok\":true}", await http.GetStringAsync("match/servers"));
        Assert.Equal(MmTrust.IdOf(httpsMm.Spki), MmTrust.Pins["http://mm.test:28090"].ServerId);

        var rows = MmTrust.GroupedServers();
        Assert.Single(rows);
        Assert.Equal("https://mm.test:28443", rows[0].Origin);
        Assert.Equal("http://mm.test:28090", rows[0].HttpOrigin);
        Assert.Equal("signed", rows[0].State);

        // A different key on HTTP is refused (it is not remembered as a new first-seen key).
        httpMm.Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetStringAsync("match/servers"));
        Assert.Equal("changed", MmTrust.Seen["http://mm.test:28090"].State);
        Assert.Equal("changed", MmTrust.GroupedServers().Single().State);

        Assert.True(MmTrust.Unpin("https://mm.test:28443"));
        Assert.False(MmTrust.Pins.ContainsKey("https://mm.test:28443"));
        Assert.False(MmTrust.Pins.ContainsKey("http://mm.test:28090"));
    }

    [Fact]
    public async Task Unsigned_http_is_refused_once_https_of_the_same_server_is_remembered()
    {
        MmTrust.SetMode(MmSigMode.Pin);
        var httpsMm = new FakeMm();
        using var https = new HttpClient(new MmSignatureHandler(httpsMm)) { BaseAddress = new Uri("https://mm.test:28443/") };
        Assert.Equal("{\"ok\":true}", await https.GetStringAsync("match/servers"));

        var httpMm = new FakeMm { Key = httpsMm.Key, Sign = false };
        using var http = new HttpClient(new MmSignatureHandler(httpMm)) { BaseAddress = new Uri("http://mm.test:28090/") };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetStringAsync("match/servers"));
        Assert.Contains("refused", ex.Message);
    }

    // ---- [2026-12-08, from #15 by ahhlun] read-only signature check for public discovered reads ----

    [Fact]
    public async Task Public_read_verifies_signatures_without_pinning_or_recording_seen_identities()
    {
        MmTrust.SetMode(MmSigMode.Pin);
        var mm = new FakeMm();
        using var c = new HttpClient(MmHttp.PublicRead(mm, 4096)) { BaseAddress = new("https://listed.example.net/") };
        Assert.Equal(mm.Body, await c.GetStringAsync("players"));
        Assert.Empty(MmTrust.Pins);
        Assert.Empty(MmTrust.Seen);
        mm.Tamper = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => c.GetStringAsync("players"));
        Assert.Empty(MmTrust.Pins);
        Assert.Empty(MmTrust.Seen);
    }

    [Fact]
    public async Task Marked_public_read_through_the_normal_signed_handler_does_not_pin()
    {
        MmTrust.SetMode(MmSigMode.Pin);
        var mm = new FakeMm();
        using var c = new HttpClient(MmHttp.Signed(mm));
        using (var marked = new HttpRequestMessage(HttpMethod.Get, "https://listed.example.net/players").AsPublicRead(true))
            Assert.True((await c.SendAsync(marked)).IsSuccessStatusCode);
        Assert.Empty(MmTrust.Pins);
        // the same server read normally (the server in use) still pins as before
        Assert.Equal(mm.Body, await c.GetStringAsync("https://listed.example.net/players"));
        Assert.Single(MmTrust.Pins);
    }

    [Fact]
    public async Task Public_read_honors_a_saved_pin_but_cannot_rotate_it()
    {
        MmTrust.SetMode(MmSigMode.Pin);
        var mm = new FakeMm();
        using var ordinary = Client(mm);
        await ordinary.GetStringAsync("players");
        var origin = "http://mm.test:28090";
        var oldId = MmTrust.Pins[origin].ServerId;
        using var c = new HttpClient(MmHttp.PublicRead(mm, 4096)) { BaseAddress = new(origin + "/") };
        mm.Sign = false;
        await Assert.ThrowsAsync<HttpRequestException>(() => c.GetStringAsync("players"));
        mm.Sign = true;
        mm.Prev = mm.Key;   // a valid rotation proof from the old key
        mm.Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await Assert.ThrowsAsync<HttpRequestException>(() => c.GetStringAsync("players"));
        Assert.Equal(oldId, MmTrust.Pins[origin].ServerId);
        // an ordinary read accepts the proven rotation, as before
        Assert.Equal(mm.Body, await ordinary.GetStringAsync("players"));
        Assert.NotEqual(oldId, MmTrust.Pins[origin].ServerId);
    }

}

/// <summary>[2026-11-27 plan §8-§9] hardening that needs no global state.</summary>
public sealed class ClientHardening20261127Tests
{
    [Theory]
    [InlineData("peer 203.0.113.7 joined", "peer 203.0.113.x joined")]
    [InlineData("addr:198.51.100.20:5000", "addr:198.51.100.x:5000")]
    [InlineData("LAN 192.168.1.20 and 10.0.0.5 and 127.0.0.1", "LAN 192.168.1.20 and 10.0.0.5 and 127.0.0.1")]
    [InlineData("server http://198.51.100.77:28090/ ok", "server http://198.51.100.77:28090/ ok")]
    [InlineData("Client version 1.13.0.2 build 0.7.0.1", "Client version 1.13.0.2 build 0.7.0.1")]
    [InlineData("v6 2001:db8:85a3::8a2e:370:7334 here", "v6 2001:db8:x::x here")]
    [InlineData("link fe80::1 stays", "link fe80::1 stays")]
    [InlineData("at 12:30:45 ok", "at 12:30:45 ok")]
    public void Logs_mask_other_players_public_ips_only(string input, string expected)
    {
        var expect = expected.Replace("203.0.113.x", "203.0.x.x").Replace("198.51.100.x", "198.51.x.x");
        Assert.Equal(expect, LogFeed.MaskPublicIps(input));
    }

    private static DefaultHttpContext Ctx(string remote, string host, string? cookie = null, string? header = null)
    {
        var h = new DefaultHttpContext();
        h.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        h.Request.Host = new HostString(host);
        h.Request.Scheme = "http";
        h.Request.Headers["X-Requested-With"] = "exvs2";
        if (cookie is not null) h.Request.Headers.Cookie = WebSecurity.CsrfCookie + "=" + cookie;
        if (header is not null) h.Request.Headers[WebSecurity.CsrfHeader] = header;
        return h;
    }

    [Fact]
    public void Lan_writes_need_the_csrf_token_and_a_lan_host()
    {
        Assert.True(WebSecurity.SameOrigin(Ctx("127.0.0.1", "127.0.0.1:8080")));                       // this PC: unchanged
        Assert.False(WebSecurity.SameOrigin(Ctx("192.168.1.50", "192.168.1.10:8080")));                // LAN, no token
        Assert.False(WebSecurity.SameOrigin(Ctx("192.168.1.50", "192.168.1.10:8080", "0123456789abcdef0123456789abcdef", "ffffffffffffffffffffffffffffffff"))); // LAN, wrong token
        Assert.True(WebSecurity.SameOrigin(Ctx("192.168.1.50", "192.168.1.10:8080", "0123456789abcdef0123456789abcdef", "0123456789abcdef0123456789abcdef")));
        Assert.True(WebSecurity.HostOk(Ctx("192.168.1.50", "exvs2-pc.local:8080")));
        Assert.True(WebSecurity.HostOk(Ctx("192.168.1.50", "[fe80::1]:8080")));
        Assert.False(WebSecurity.HostOk(Ctx("192.168.1.50", "evil.example:8080")));   // DNS rebinding
    }

    [Fact]
    public async Task Web_responses_carry_security_headers_and_a_csrf_cookie()
    {
        await using var c = await TestClient.Start();
        var r = await c.Http.GetAsync("api/status");
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("camera=()", r.Headers.GetValues("Permissions-Policy").Single());
        Assert.Equal("same-origin", r.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
        Assert.Contains(r.Headers.GetValues("Set-Cookie"), v => v.StartsWith(WebSecurity.CsrfCookie + "=") && v.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("http://203.0.113.9:28090", true)]
    [InlineData("https://203.0.113.9:28443", false)]
    [InlineData("http://192.168.1.20:28090", false)]
    [InlineData("http://127.0.0.1:28090", false)]
    public void Plain_http_to_a_public_server_is_flagged(string url, bool risky) => Assert.Equal(risky, ClientRuntime.PlainHttpRisk(url) is not null);

    [Theory]
    [InlineData("http://203.0.113.9:28090/match", "https://203.0.113.9:28443/match")]
    [InlineData("203.0.113.9", "https://203.0.113.9:28443/match")]
    [InlineData("http://[2001:db8::9]:28090/match", "https://[2001:db8::9]:28443/match")]
    [InlineData("https://203.0.113.9:28443/match", null)]
    [InlineData("http://192.168.1.20:28090/match", null)]
    [InlineData("http://127.0.0.1:28090/match", null)]
    [InlineData("http://203.0.113.9:8080/match", null)]
    public void Https_upgrade_url_is_offered_only_for_public_plain_http_on_port_28090(string url, string? offer) =>
        Assert.Equal(offer, ClientRuntime.HttpsUpgradeUrl(url));

    [Fact]
    public void Combined_match_url_joins_the_typed_port()
    {
        Assert.Equal("http://203.0.113.9:28090/match", ClientRuntime.CombinedMatchUrl("203.0.113.9", "28090"));
        Assert.Equal("https://203.0.113.9:28443/match", ClientRuntime.CombinedMatchUrl("https://203.0.113.9:28443", "28443"));
        Assert.Equal("", ClientRuntime.CombinedMatchUrl("", "28090"));
        Assert.Equal("http://192.168.1.10:28090/match", ClientRuntime.CombinedMatchUrl("192.168.1.10", null));
    }

    [Fact]
    public void Advertised_public_https_is_preferred_over_plain_http()
    {
        Assert.Equal("https://203.0.113.9:28443/match",
            ClientRuntime.PreferAdvertisedHttps("http://203.0.113.9:28090/match", "https://203.0.113.9:28443/match"));
        Assert.Equal("http://203.0.113.9:28090/match",
            ClientRuntime.PreferAdvertisedHttps("http://203.0.113.9:28090/match", "http://203.0.113.9:28090/match"));
        Assert.Equal("http://203.0.113.9:28090/match",
            ClientRuntime.PreferAdvertisedHttps("http://203.0.113.9:28090/match", "https://127.0.0.1:28443/match"));
        Assert.Equal("https://master.example.net/api", ClientRuntime.MasterHttpsUpgradeUrl("http://master.example.net/api"));
        Assert.Null(ClientRuntime.MasterHttpsUpgradeUrl("https://master.example.net"));
        Assert.Null(ClientRuntime.MasterHttpsUpgradeUrl("http://192.168.1.10"));
    }

    [Fact]
    public async Task Switching_the_active_server_to_https_updates_the_saved_address()
    {
        await using var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, ConfigLoader.FileName);
            var cfg = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            cfg["matchmaking"] = new JsonObject { ["matchUrl"] = "http://203.0.113.9:28090/match", ["label"] = "Pub" };
            File.WriteAllText(path, cfg.ToJsonString());
        });
        var add = await c.Post("api/op/servers/add", new { matchUrl = "http://203.0.113.9:28090", label = "Pub" });
        var id = add["id"]!.GetValue<string>();
        Assert.Equal("https://203.0.113.9:28443/match", (await c.Get("api/op/settings"))["httpsUpgradeUrl"]!.GetValue<string>());
        c.Rt.HttpsFirstProbe = (_, _, _) => Task.FromResult(true);   // the manual switch checks that HTTPS answers first
        var sw = await c.Post($"api/op/servers/{id}/use-https", new { });
        Assert.True(sw["ok"]!.GetValue<bool>());
        Assert.Equal("https://203.0.113.9:28443/match", sw["matchUrl"]!.GetValue<string>());
        var settings = await c.Get("api/op/settings");
        Assert.Equal("https://203.0.113.9:28443/match", settings["matchUrl"]!.GetValue<string>());
        Assert.False(settings["plainHttp"]!.GetValue<bool>());
        Assert.True(settings["httpsUpgradeUrl"] is null || settings["httpsUpgradeUrl"]!.GetValue<string?>() is null);
        var list = await c.Get("api/op/servers");
        var row = list["servers"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == id)!;
        Assert.Equal("https://203.0.113.9:28443/match", row["matchUrl"]!.GetValue<string>());
        Assert.True(row["httpsUpgradeUrl"] is null || row["httpsUpgradeUrl"]!.GetValue<string?>() is null);
    }

    [Fact]
    public async Task Https_offer_probe_reports_the_usual_address_without_changing_settings()
    {
        await using var c = await TestClient.Start();
        var before = (await c.Get("api/op/settings"))["matchUrl"]!.GetValue<string>();
        var r = await c.Post("api/op/servers/https-offer", new { matchUrl = "http://203.0.113.9:28090/match" });
        Assert.Equal("https://203.0.113.9:28443/match", r["upgradeUrl"]!.GetValue<string>());
        Assert.NotEqual("none", r["state"]!.GetValue<string>());
        Assert.Equal(before, (await c.Get("api/op/settings"))["matchUrl"]!.GetValue<string>());
        var none = await c.Post("api/op/servers/https-offer", new { matchUrl = "http://192.168.1.20:28090/match" });
        Assert.True(none["upgradeUrl"] is null || none["upgradeUrl"]!.GetValue<string?>() is null);
        Assert.Equal("none", none["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Pasting_a_secret_for_a_public_plain_http_server_needs_a_confirmation()
    {
        await using var c = await TestClient.Start();
        var r = await c.PostRaw("api/op/servers/add", new { matchUrl = "http://203.0.113.9:28090", label = "pub", tagSecret = "s3cret-value" });
        Assert.Equal(409, (int)r.StatusCode);
        Assert.Contains("plain_http", await r.Content.ReadAsStringAsync());
        var ok = await c.PostRaw("api/op/servers/add", new { matchUrl = "http://203.0.113.9:28090", label = "pub", tagSecret = "s3cret-value", confirmPlainHttp = "true" });
        Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Card_pin_is_optional_owner_set_and_needed_for_access_code_sign_in()
    {
        await using var c = await TestClient.Start();
        using var f = new LegacyFixture();
        var a = FakeCard.Make(3901);
        f.AddCard(a, "PinPilot", 1, 0, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });

        Assert.Equal(401, (int)(await c.Http.GetAsync("api/card/pin")).StatusCode);   // signed out
        await c.Post("api/card/login", new { accessCode = a.AccessCode });
        Assert.False((await c.Get("api/card/pin"))["set"]!.GetValue<bool>());
        Assert.Equal(400, (int)(await c.PostRaw("api/card/pin", new { next = "12" })).StatusCode);   // too short
        await c.Post("api/card/pin", new { next = "4321" });
        var pins = File.ReadAllText(Path.Combine(c.Data, "card-pins.json"));
        Assert.DoesNotContain("4321", pins);
        Assert.True(OwnerOnlyFile.IsOwnerOnly(Path.Combine(c.Data, "card-pins.json")));

        await c.PostRaw("api/card/logout", new { });
        var noPin = await c.PostRaw("api/card/login", new { accessCode = a.AccessCode });
        var wrong = await c.PostRaw("api/card/login", new { accessCode = a.AccessCode, pin = "0000" });
        var unknown = await c.PostRaw("api/card/login", new { accessCode = "99999999999999999999" });
        Assert.Equal(401, (int)noPin.StatusCode);
        Assert.Equal(401, (int)wrong.StatusCode);
        // the same answer as an unknown code: a PIN-protected card doesn't confirm its access code
        Assert.Equal(JsonNode.Parse(await unknown.Content.ReadAsStringAsync())!["error"]?.ToJsonString(), JsonNode.Parse(await wrong.Content.ReadAsStringAsync())!["error"]?.ToJsonString());

        await Task.Delay(TimeSpan.FromSeconds(3));   // the sign-in backoff from the failures above
        await c.Post("api/card/login", new { accessCode = a.AccessCode, pin = "4321" });
        Assert.Equal(403, (int)(await c.PostRaw("api/card/pin", new { current = "1111", next = "" })).StatusCode);
        await c.Post("api/card/pin", new { current = "4321", next = "" });
        Assert.False((await c.Get("api/card/pin"))["set"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Unknown_hook_dll_allows_offline_play_with_a_warning_and_blocks_online_even_if_approved()
    {
        await using var c = await TestClient.Start();
        var folder = ParityFixtures.GameFolder(Path.Combine(c.Dir, "Games"), "EXVS2IB_HOOK");
        await c.Post("api/op/games/add", new { path = folder, name = "HookCab" });
        File.WriteAllBytes(Path.Combine(folder, ExeFingerprints.HookDllName), RandomNumberGenerator.GetBytes(64));
        var started = 0;
        var hooks = new HookTrust(c.Data);
        var clock = DateTime.UtcNow;
        var cabs = new CabLauncher(c.Data, c.Rt.Games, new ExactExeRunningCheck(() => Array.Empty<string?>()), _ => { started++; return 1; }, (_, _) => Task.CompletedTask, now: () => clock, hooks: hooks);
        // offline: unofficial hook starts with a warning (operator approve is not required to play locally)
        var r = await cabs.StartAsync(new[] { "HookCab" }, _ => Task.CompletedTask, TimeSpan.Zero);
        Assert.True(r.Single().Started, r.Single().Message);
        Assert.StartsWith(HookTrust.WarnOfflineUnofficialPrefix, r.Single().Message);
        Assert.Equal(1, started);

        var sha = hooks.Approve(folder);
        Assert.Contains(sha, hooks.Approved());
        Assert.Null(hooks.Check(folder));   // Approve still clears the local-trust warning in Check()
        Assert.False(hooks.Official(sha));  // but it does not unlock online play

        started = 0;
        clock = clock.AddSeconds(30);
        cabs.OfficialHookRequiredFor = _ => true;
        r = await cabs.StartAsync(new[] { "HookCab" }, _ => Task.CompletedTask, TimeSpan.Zero);
        // [2026-12-06 integrity gate] an unapproved hook no longer stops the start: the cab plays locally and the card server gives it no online matchmaker
        Assert.True(r.Single().Started, r.Single().Message);
        Assert.StartsWith(HookTrust.WarnOfflineUnofficialPrefix, r.Single().Message);
        Assert.Equal(1, started);

        // no DLL at all: Check() is still fine (nothing to approve); Evaluate warns offline and blocks online
        File.Delete(Path.Combine(folder, ExeFingerprints.HookDllName));
        Assert.Null(hooks.Check(folder));
        cabs.OfficialHookRequiredFor = _ => false;
        started = 0;
        clock = clock.AddSeconds(30);
        r = await cabs.StartAsync(new[] { "HookCab" }, _ => Task.CompletedTask, TimeSpan.Zero);
        Assert.True(r.Single().Started, r.Single().Message);
        // [2026-12-04] on Linux a missing socket shim adds its own sentence after the warning
        Assert.StartsWith(HookTrust.WarnOfflineMissing, r.Single().Message);
        Assert.Equal(1, started);
        cabs.OfficialHookRequiredFor = _ => true;
        started = 0;
        clock = clock.AddSeconds(30);
        r = await cabs.StartAsync(new[] { "HookCab" }, _ => Task.CompletedTask, TimeSpan.Zero);
        Assert.True(r.Single().Started, r.Single().Message);
        Assert.StartsWith(HookTrust.WarnOfflineMissing, r.Single().Message);
        Assert.Equal(1, started);
    }

    [Fact]
    public void Data_dir_is_made_private_on_unix()
    {
        if (OperatingSystem.IsWindows()) return;
        var d = Path.Combine(Path.GetTempPath(), "exvs2-perm-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        try
        {
            File.SetUnixFileMode(d, (UnixFileMode)Convert.ToInt32("755", 8));
            var cfg = Path.Combine(d, "client.json"); File.WriteAllText(cfg, "{}");
            File.SetUnixFileMode(cfg, (UnixFileMode)Convert.ToInt32("644", 8));
            var changed = LinuxHardening.TightenDataDir(d, cfg);
            Assert.Equal(2, changed.Count);
            Assert.Equal(LinuxHardening.DirMode, File.GetUnixFileMode(d));
            Assert.Equal(LinuxHardening.FileMode, File.GetUnixFileMode(cfg));
            Assert.Empty(LinuxHardening.TightenDataDir(d, cfg));   // only ever tightens, once
        }
        finally { Directory.Delete(d, true); }
    }
}

/// <summary>[2026-11-27 plan §9.1] replays from other people are hostile input: random damage only ever gives a format error.</summary>
public sealed class ReplayFuzzTests
{
    internal static byte[] Container(byte[] json, Action<byte[]>? mutateBody = null)
    {
        using var zms = new MemoryStream();
        using (var z = new ZLibStream(zms, CompressionLevel.Fastest, leaveOpen: true)) z.Write(json);
        var zb = zms.ToArray();
        var body = new byte[16 + zb.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), (uint)zb.Length);
        zb.CopyTo(body, 16);
        mutateBody?.Invoke(body);
        var data = new byte[36 + body.Length];
        "svd1"u8.CopyTo(data);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(8), (ulong)body.Length);
        body.CopyTo(data, 36);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(data.AsSpan(0, 16)); sha.AppendData(body);
        sha.GetHashAndReset().CopyTo(data, 16);
        return data;
    }

    private static byte[] SampleJson() => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["format_version"] = 1,
        ["storage"] = new Dictionary<string, object>
        {
            [".data.m_SaveTimeUTC"] = new { value = new[] { 1700000000, 0 } },
            [".data.m_BattleInfo.m_StageNetowrkId"] = new { value = 12 },
            [".data.m_BattleInfo.m_SpotName"] = new { value = "Test spot" },
            [".data.m_BattleInfo.m_PlayerInfo.[0].m_PlayerNo"] = new { value = 0 },
            [".data.m_BattleInfo.m_PlayerInfo.[0].m_Name"] = new { value = Convert.ToBase64String(Encoding.UTF8.GetBytes("PILOT\0\0\0")) },
            [".data.m_BattleInfo.m_TeamInfo.[0].m_PlayerNo.[0]"] = new { value = 0 },
        },
    }));

    private static void ParseAll(byte[] data)
    {
        var d = ReplayStore.Storage(ReplayStore.Unwrap(data), ".data.");
        ReplayStore.Entry(d, ".data.", "20261127_000000_00000000.bin", true, data.Length, false, "m_SaveTimeUTC");
    }

    [Fact]
    public void Valid_sample_parses()
    {
        var d = ReplayStore.Storage(ReplayStore.Unwrap(Container(SampleJson())), ".data.");
        var e = ReplayStore.Entry(d, ".data.", "a.bin", true, 1, false, "m_SaveTimeUTC");
        Assert.Equal(12, e.Stage);
        Assert.Equal("PILOT", e.Players.Single().Name);
    }

    [Fact]
    public void Random_damage_only_gives_format_errors()
    {
        var rng = new Random(20261127);
        var good = Container(SampleJson());
        var json = SampleJson();
        for (var i = 0; i < 3000; i++)
        {
            byte[] data;
            switch (i % 4)
            {
                case 0:   // raw byte damage anywhere (mostly caught by the checksum)
                    data = (byte[])good.Clone();
                    for (var k = rng.Next(1, 8); k > 0; k--) data[rng.Next(data.Length)] = (byte)rng.Next(256);
                    break;
                case 1:   // truncated or extended
                    data = good.AsSpan(0, rng.Next(good.Length)).ToArray();
                    if (rng.Next(2) == 0) data = data.Concat(RandomNumberGenerator.GetBytes(rng.Next(64))).ToArray();
                    break;
                case 2:   // damaged zlib stream with a valid checksum
                    data = Container(json, b => { for (var k = rng.Next(1, 6); k > 0; k--) b[16 + rng.Next(b.Length - 16)] = (byte)rng.Next(256); });
                    break;
                default:  // damaged JSON inside a perfectly valid container
                    var j = (byte[])json.Clone();
                    for (var k = rng.Next(1, 6); k > 0; k--) j[rng.Next(j.Length)] = (byte)rng.Next(32, 127);
                    data = Container(j);
                    break;
            }
            try { ParseAll(data); }
            catch (ReplayFormatException) { }
            catch (Exception ex) { Assert.Fail($"case {i}: {ex.GetType().Name}: {ex.Message}"); }
        }
    }

    [Fact]
    public void A_zip_bomb_stops_at_the_json_limit()
    {
        var big = new byte[ReplayStore.MaxJsonBytes + 1024];
        Assert.Throws<ReplayFormatException>(() => ReplayStore.Unwrap(Container(big)));
    }

    [Theory]
    [InlineData("../evil.bin")]
    [InlineData("..\\evil.bin")]
    [InlineData("C:evil.bin")]
    [InlineData("a/b.bin")]
    [InlineData("x.exe")]
    public void Replay_names_never_leave_the_replay_folder(string name) => Assert.False(ReplayStore.IsReplayName(name));
}

/// <summary>[2026-12-04] Settings → Security lists one row per matchmaker (HTTPS + saved or advertised name).</summary>
public sealed class MmTrustSettingsUiTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Security_page_lists_one_https_row_with_the_server_name()
    {
        var js = Asset("app.js");
        Assert.Contains("One row per matchmaker", js);
        Assert.Contains("x.name || x.origin", js);
        Assert.Contains("also ${x.httpOrigin}", js);
        Assert.Contains("label: x.name || \"\"", js);
        Assert.Contains("x.label && x.label !== x.serverId", js);
    }

}
