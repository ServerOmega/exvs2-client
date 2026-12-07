using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Adding a master list or matchmaker URL prefers HTTPS when it answers (valid certificate, short timeout,
/// the same list or status endpoint the Client already uses). Typed https:// is never rewritten to http.
/// </summary>
public sealed class HttpsFirstTests
{
    private static Func<string, CancellationToken, Task<bool>> Answers(params string[] ok) =>
        (url, _) => Task.FromResult(ok.Contains(url, StringComparer.OrdinalIgnoreCase));

    [Fact]
    public void Typed_https_is_detected_and_a_bare_host_is_not()
    {
        Assert.True(HttpsFirst.TypedHttps("https://master.example.net"));
        Assert.True(HttpsFirst.TypedHttps("HTTPS://master.example.net/api"));
        Assert.False(HttpsFirst.TypedHttps("http://master.example.net"));
        Assert.False(HttpsFirst.TypedHttps("master.example.net"));
        Assert.False(HttpsFirst.TypedScheme("master.example.net"));
        Assert.True(HttpsFirst.TypedScheme("http://master.example.net"));
    }

    [Fact]
    public void Match_candidate_uses_the_usual_https_port_or_flips_the_scheme()
    {
        Assert.Equal("https://203.0.113.9:28443/match", HttpsFirst.MatchCandidate("http://203.0.113.9:28090/match"));
        Assert.Equal("https://192.168.1.20:28443/match", HttpsFirst.MatchCandidate("http://192.168.1.20:28090/match"));
        Assert.Equal("https://203.0.113.9/match", HttpsFirst.MatchCandidate("http://203.0.113.9:80/match"));
        Assert.Equal("https://203.0.113.9:8080/match", HttpsFirst.MatchCandidate("http://203.0.113.9:8080/match"));
        Assert.Null(HttpsFirst.MatchCandidate("https://203.0.113.9:28443/match"));
        Assert.Null(HttpsFirst.MatchCandidate(""));
    }

    [Fact]
    public void Master_candidate_flips_http_to_https_including_on_a_lan_address()
    {
        Assert.Equal("https://master.example.net/api", HttpsFirst.MasterCandidate("http://master.example.net/api"));
        Assert.Equal("https://192.168.1.10", HttpsFirst.MasterCandidate("http://192.168.1.10"));
        Assert.Null(HttpsFirst.MasterCandidate("https://master.example.net"));
    }

    [Fact]
    public void Default_probe_handler_validates_certificates()
    {
        using var h = HttpsFirst.Handler();
        Assert.Null(h.SslOptions.RemoteCertificateValidationCallback);
        Assert.False(h.AllowAutoRedirect);
        Assert.False(h.UseCookies);
    }

    [Fact]
    public async Task Match_bare_host_is_saved_as_https_when_the_usual_https_address_answers()
    {
        var url = await HttpsFirst.PreferMatchAsync("203.0.113.9", Answers("https://203.0.113.9:28443/match"));
        Assert.Equal("https://203.0.113.9:28443/match", url);
    }

    [Fact]
    public async Task Match_http_url_is_upgraded_when_https_answers()
    {
        var url = await HttpsFirst.PreferMatchAsync("http://203.0.113.9:28090/match", Answers("https://203.0.113.9:28443/match"));
        Assert.Equal("https://203.0.113.9:28443/match", url);
    }

    [Fact]
    public async Task Match_http_url_stays_http_silently_when_https_does_not_answer()
    {
        var url = await HttpsFirst.PreferMatchAsync("http://203.0.113.9:28090/match", Answers());
        Assert.Equal("http://203.0.113.9:28090/match", url);
    }

    [Fact]
    public async Task Match_bare_host_falls_back_to_http_when_only_http_answers()
    {
        var url = await HttpsFirst.PreferMatchAsync("203.0.113.9", Answers("http://203.0.113.9:28090/match"));
        Assert.Equal("http://203.0.113.9:28090/match", url);
    }

    [Fact]
    public async Task Match_bare_host_errors_in_one_line_when_neither_answers()
    {
        var ex = await Assert.ThrowsAsync<ApiException>(() => HttpsFirst.PreferMatchAsync("203.0.113.9", Answers()));
        Assert.Equal(400, ex.Status);
        Assert.Equal("match_url", ex.Code);
        Assert.Equal(HttpsFirst.BothFailed, ex.Message);
        Assert.DoesNotContain('\n', ex.Message);
        Assert.DoesNotContain("203.0.113.9", ex.Message);
        Assert.DoesNotContain("28090", ex.Message);
        Assert.DoesNotContain("28443", ex.Message);
    }

    [Fact]
    public async Task Typed_https_match_url_is_never_downgraded_and_is_not_probed()
    {
        var calls = new List<string>();
        var url = await HttpsFirst.PreferMatchAsync("https://203.0.113.9:28443/match", (u, _) => { calls.Add(u); return Task.FromResult(false); });
        Assert.Equal("https://203.0.113.9:28443/match", url);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Master_http_url_is_saved_as_https_when_the_list_endpoint_answers()
    {
        var url = await HttpsFirst.PreferMasterAsync("http://master.example.net", Answers("https://master.example.net"));
        Assert.Equal("https://master.example.net", url);
    }

    [Fact]
    public async Task Master_http_url_stays_http_silently_when_https_does_not_answer()
    {
        var url = await HttpsFirst.PreferMasterAsync("http://master.example.net:28200/", Answers());
        Assert.Equal("http://master.example.net:28200", url);
    }

    [Fact]
    public async Task Master_bare_host_is_saved_as_https_when_https_answers()
    {
        var url = await HttpsFirst.PreferMasterAsync("master.example.net", Answers("https://master.example.net"));
        Assert.Equal("https://master.example.net", url);
    }

    [Fact]
    public async Task Master_bare_host_falls_back_to_http_when_only_http_answers()
    {
        var url = await HttpsFirst.PreferMasterAsync("master.example.net", Answers("http://master.example.net"));
        Assert.Equal("http://master.example.net", url);
    }

    [Fact]
    public async Task Master_bare_host_errors_in_one_line_when_neither_answers()
    {
        var ex = await Assert.ThrowsAsync<ApiException>(() => HttpsFirst.PreferMasterAsync("master.example.net", Answers()));
        Assert.Equal(400, ex.Status);
        Assert.Equal("master_url", ex.Code);
        Assert.Equal(HttpsFirst.BothFailed, ex.Message);
        Assert.DoesNotContain('\n', ex.Message);
        Assert.DoesNotContain("master.example.net", ex.Message);
    }

    [Fact]
    public async Task Typed_https_master_url_is_never_downgraded_and_is_not_probed()
    {
        var calls = new List<string>();
        var url = await HttpsFirst.PreferMasterAsync("https://master.example.net", (u, _) => { calls.Add(u); return Task.FromResult(true); });
        Assert.Equal("https://master.example.net", url);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Real_probe_rejects_a_self_signed_certificate_and_http_is_kept()
    {
        await using var tls = await TlsListener.Start(path => path is "/status" or "/api/v1/servers",
            """{"version":"0.7.0+test","online":1,"searching":0,"inMatch":0}""");
        Assert.False(await HttpsFirst.ProbeMatchAsync(tls.MatchUrl));
        Assert.False(await HttpsFirst.ProbeMasterAsync(tls.MasterUrl));
        var saved = await HttpsFirst.PreferMatchAsync(tls.HttpMatchUrl, (u, ct) => HttpsFirst.ProbeMatchAsync(u, handler: null, ct));
        Assert.Equal(tls.HttpMatchUrl, saved);
    }

    [Fact]
    public async Task Adding_a_server_through_the_API_saves_https_when_the_probe_succeeds()
    {
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (url, _, _) => Task.FromResult(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        var add = await c.Post("api/op/servers/add", new { matchUrl = "203.0.113.9", label = "Pub" });
        var id = add["id"]!.GetValue<string>();
        var row = (await c.Get("api/op/servers"))["servers"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == id)!;
        Assert.Equal("https://203.0.113.9:28443/match", row["matchUrl"]!.GetValue<string>());
        Assert.Equal(HttpsFirst.ModeAuto, row["httpsMode"]!.GetValue<string>());
        Assert.True(add["httpsNote"] is null || add["httpsNote"]!.GetValue<string?>() is null);
    }

    [Fact]
    public async Task Adding_a_server_through_the_API_keeps_http_when_https_does_not_answer()
    {
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (_, _, _) => Task.FromResult(false);
        var add = await c.Post("api/op/servers/add", new { matchUrl = "http://203.0.113.9:28090", label = "Pub" });
        var id = add["id"]!.GetValue<string>();
        var row = (await c.Get("api/op/servers"))["servers"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == id)!;
        Assert.Equal("http://203.0.113.9:28090/match", row["matchUrl"]!.GetValue<string>());
        Assert.Equal(HttpsFirst.ModeAuto, row["httpsMode"]!.GetValue<string>());
        Assert.Equal(HttpsFirst.FellBackHttp, add["httpsNote"]!.GetValue<string>());
    }

    [Fact]
    public async Task Saving_a_master_list_through_the_API_prefers_https()
    {
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (url, master, _) => Task.FromResult(master && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        var r = await c.Post("api/op/servers/master", new { masters = "http://master.example.net" });
        Assert.Equal("https://master.example.net", r["url"]!.GetValue<string>());
        Assert.Equal("https://master.example.net", r["masters"]!.AsArray().Single()!.GetValue<string>());
    }

    [Fact]
    public async Task Typed_https_master_list_is_not_rewritten_to_http()
    {
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (_, _, _) => Task.FromResult(false);
        var r = await c.Post("api/op/servers/master", new { masters = "https://master.example.net" });
        Assert.Equal("https://master.example.net", r["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Setup_check_drops_the_plain_http_tick_when_https_answers()
    {
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (url, _, _) => Task.FromResult(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        var r = await c.Post("api/op/setup/check", new { step = "match", fields = new Dictionary<string, string?> { ["s-match"] = "203.0.113.9", ["s-matchport"] = "28090", ["s-master"] = "", ["s-plainhttp"] = "" } });
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Equal("https://203.0.113.9:28443/match", r["preferredMatchUrl"]!.GetValue<string>());
        Assert.False(r["plainHttp"]!.GetValue<bool>());
        Assert.True(r["errors"] is null || r["errors"]!.AsObject().Count == 0 || r["errors"]!["s-plainhttp"] is null);
    }

    [Fact]
    public void Setup_script_applies_a_preferred_https_url_without_a_confirm_prompt()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("preferredMatchUrl", js);
        var i = js.IndexOf("if (r.preferredMatchUrl)", StringComparison.Ordinal);
        Assert.True(i >= 0);
        var slice = js.Substring(i, 500);
        Assert.DoesNotContain("confirm(", slice);
        Assert.DoesNotContain("198.51.100.11", js);
        Assert.DoesNotContain("198.51.100.12", js);
        Assert.DoesNotContain("198.51.100.13", js);
    }

    [Fact]
    public void Match_typed_input_keeps_a_bare_host_bare()
    {
        Assert.Equal("203.0.113.9:28090/match", HttpsFirst.MatchTypedInput("203.0.113.9", "28090"));
        Assert.False(HttpsFirst.TypedScheme(HttpsFirst.MatchTypedInput("203.0.113.9", "28090")));
        Assert.Equal("http://203.0.113.9:28090", HttpsFirst.MatchTypedInput("http://203.0.113.9:28090", "28090"));
        Assert.Equal("https://203.0.113.9:28443", HttpsFirst.MatchTypedInput("https://203.0.113.9:28443", "28443"));
    }

    [Fact]
    public void Http_candidate_uses_the_usual_http_port_or_flips_the_scheme()
    {
        Assert.Equal("http://203.0.113.9:28090/match", HttpsFirst.HttpCandidate("https://203.0.113.9:28443/match"));
        Assert.Equal("http://203.0.113.9:8080/match", HttpsFirst.HttpCandidate("https://203.0.113.9:8080/match"));
        Assert.Null(HttpsFirst.HttpCandidate("http://203.0.113.9:28090/match"));
        Assert.Null(HttpsFirst.HttpCandidate(""));
    }

    [Fact]
    public async Task Auto_reconcile_upgrades_http_when_https_answers()
    {
        var (url, note) = await HttpsFirst.ReconcileMatchAsync("http://203.0.113.9:28090/match", HttpsFirst.ModeAuto, Answers("https://203.0.113.9:28443/match"));
        Assert.Equal("https://203.0.113.9:28443/match", url);
        Assert.Equal(HttpsFirst.SwitchedHttps, note);
    }

    [Fact]
    public async Task Auto_reconcile_keeps_https_and_asks_before_falling_back_when_https_fails()
    {
        var (url, note) = await HttpsFirst.ReconcileMatchAsync("https://203.0.113.9:28443/match", HttpsFirst.ModeAuto, Answers("http://203.0.113.9:28090/match"));
        Assert.Equal("https://203.0.113.9:28443/match", url);
        Assert.Equal(HttpsFirst.NeedsFallbackAsk, note);
    }

    [Fact]
    public async Task Manual_https_does_not_fall_back_when_https_fails()
    {
        var (url, note) = await HttpsFirst.ReconcileMatchAsync("https://203.0.113.9:28443/match", HttpsFirst.ModeHttps, Answers("http://203.0.113.9:28090/match"));
        Assert.Equal("https://203.0.113.9:28443/match", url);
        Assert.Null(note);
    }

    [Fact]
    public async Task Manual_http_does_not_upgrade_when_https_answers()
    {
        var (url, note) = await HttpsFirst.ReconcileMatchAsync("http://203.0.113.9:28090/match", HttpsFirst.ModeHttp, Answers("https://203.0.113.9:28443/match"));
        Assert.Equal("http://203.0.113.9:28090/match", url);
        Assert.Null(note);
    }

    [Fact]
    public void Missing_https_mode_in_a_saved_list_is_auto()
    {
        var dir = Directory.CreateTempSubdirectory("httpsmode-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "servers.json"),
                """[{"id":"aabbccddeeff","label":"Pub","matchUrl":"http://203.0.113.9:28090/match","region":"EU"}]""");
            var book = new ServerBook(dir);
            var e = Assert.Single(book.List());
            Assert.Equal(HttpsFirst.ModeAuto, e.HttpsMode);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Refresh_upgrades_an_existing_auto_http_server_when_https_answers()
    {
        await using var c = await TestClient.Start();
        var e = c.Rt.Servers.Add("http://203.0.113.9:28090/match", "Pub");
        Assert.Equal(HttpsFirst.ModeAuto, e.HttpsMode);
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (url, _, _) => Task.FromResult(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        var note = await c.Rt.RefreshAutoHttpsAsync();
        Assert.Equal(HttpsFirst.SwitchedHttps, note);
        Assert.Equal("https://203.0.113.9:28443/match", c.Rt.Servers.Get(e.Id).MatchUrl);
        Assert.Equal(HttpsFirst.ModeAuto, c.Rt.Servers.Get(e.Id).HttpsMode);
        var row = (await c.Get("api/op/servers"))["servers"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == e.Id)!;
        Assert.Equal("https://203.0.113.9:28443/match", row["matchUrl"]!.GetValue<string>());
        Assert.Equal(HttpsFirst.ModeAuto, row["httpsMode"]!.GetValue<string>());
        Assert.Equal(HttpsFirst.SwitchedHttps, (await c.Get("api/op/servers"))["httpsNote"]!.GetValue<string>());
    }

    [Fact]
    public async Task Refresh_does_not_change_a_manual_http_server()
    {
        await using var c = await TestClient.Start();
        var e = c.Rt.Servers.Add("http://203.0.113.9:28090/match", "Pub", httpsMode: HttpsFirst.ModeHttp);
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (url, _, _) => Task.FromResult(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        Assert.Null(await c.Rt.RefreshAutoHttpsAsync());
        Assert.Equal("http://203.0.113.9:28090/match", c.Rt.Servers.Get(e.Id).MatchUrl);
    }

    [Fact]
    public async Task Https_mode_api_sets_always_https_and_switches_the_address()
    {
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (_, _, _) => Task.FromResult(false);
        var add = await c.Post("api/op/servers/add", new { matchUrl = "http://203.0.113.9:28090", label = "Pub" });
        var id = add["id"]!.GetValue<string>();
        var r = await c.Post($"api/op/servers/{id}/https-mode", new { mode = "https" });
        Assert.Equal("https://203.0.113.9:28443/match", r["matchUrl"]!.GetValue<string>());
        Assert.Equal(HttpsFirst.ModeHttps, r["httpsMode"]!.GetValue<string>());
        c.Rt.HttpsFirstProbe = (url, _, _) => Task.FromResult(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase));
        Assert.Null(await c.Rt.RefreshAutoHttpsAsync());
        Assert.Equal("https://203.0.113.9:28443/match", c.Rt.Servers.Get(id).MatchUrl);
    }

    [Fact]
    public async Task Typed_https_is_saved_as_a_manual_https_override()
    {
        await using var c = await TestClient.Start();
        c.Rt.PreferHttpsOnAdd = true;
        c.Rt.HttpsFirstProbe = (_, _, _) => Task.FromResult(true);
        var add = await c.Post("api/op/servers/add", new { matchUrl = "https://203.0.113.9:28443", label = "Pub" });
        Assert.Equal(HttpsFirst.ModeHttps, add["httpsMode"]!.GetValue<string>());
        var row = (await c.Get("api/op/servers"))["servers"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == add["id"]!.GetValue<string>())!;
        Assert.Equal(HttpsFirst.ModeHttps, row["httpsMode"]!.GetValue<string>());
        Assert.Equal("https://203.0.113.9:28443/match", row["matchUrl"]!.GetValue<string>());
    }

    [Fact]
    public void Servers_page_and_settings_offer_only_the_plain_http_override()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        var settings = Encoding.UTF8.GetString(ClientWeb.Asset("settings.html")!);
        Assert.Contains("/api/op/servers/", js);
        Assert.Contains("plainHttp", js);
        Assert.Contains("id=\"plainhttp\"", settings);
        Assert.Contains("data-stab=\"matchmaking\"", settings);
        Assert.DoesNotContain("198.51.100.11", js);
        Assert.DoesNotContain("198.51.100.12", js);
        Assert.DoesNotContain("198.51.100.13", js);
    }

    /// <summary>Loopback HTTPS with a self-signed certificate, plus the matching plain HTTP URL (no listener).</summary>
    private sealed class TlsListener : IAsyncDisposable
    {
        public required string MatchUrl { get; init; }
        public required string MasterUrl { get; init; }
        public required string HttpMatchUrl { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required Task Run { get; init; }

        public static async Task<TlsListener> Start(Func<string, bool> acceptPath, string body)
        {
            var cert = SelfSigned();
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            var cts = new CancellationTokenSource();
            var run = Task.Run(async () =>
            {
                try
                {
                    while (!cts.IsCancellationRequested)
                    {
                        var client = await l.AcceptTcpClientAsync(cts.Token);
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                using (client)
                                await using (var ssl = new SslStream(client.GetStream(), false))
                                {
                                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                                {
                                    ServerCertificate = cert,
                                    ClientCertificateRequired = false,
                                }, cts.Token);
                                var buf = new byte[4096];
                                var n = await ssl.ReadAsync(buf, cts.Token);
                                var req = Encoding.ASCII.GetString(buf, 0, n);
                                var line = req.Split('\r', '\n')[0];
                                var path = line.Split(' ').Length > 1 ? line.Split(' ')[1] : "/";
                                var ok = acceptPath(path);
                                var payload = ok ? body : "no";
                                var res = "HTTP/1.1 " + (ok ? "200 OK" : "404 Not Found") + "\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(payload) + "\r\nConnection: close\r\n\r\n" + payload;
                                var bytes = Encoding.UTF8.GetBytes(res);
                                await ssl.WriteAsync(bytes, cts.Token);
                                }
                            }
                            catch { /* listener is only for the probe */ }
                        }, cts.Token);
                    }
                }
                catch (Exception) when (cts.IsCancellationRequested) { }
                finally { l.Stop(); }
            }, cts.Token);
            await Task.Yield();
            return new TlsListener
            {
                MatchUrl = $"https://127.0.0.1:{port}/match",
                MasterUrl = $"https://127.0.0.1:{port}",
                HttpMatchUrl = $"http://127.0.0.1:{port}/match",
                Cts = cts,
                Run = run,
            };
        }

        public async ValueTask DisposeAsync()
        {
            Cts.Cancel();
            try { await Run.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
            Cts.Dispose();
        }

        private static X509Certificate2 SelfSigned()
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            san.AddDnsName("localhost");
            req.CertificateExtensions.Add(san.Build());
            using var tmp = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
            return new X509Certificate2(tmp.Export(X509ContentType.Pfx), "", X509KeyStorageFlags.Exportable);
        }
    }
}
