using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// The "Connect without encryption?" prompt only appears after real TLS or certificate failures. A server restart
/// (connection refused, reset, timeout, 502/503/504) keeps HTTPS and retries quietly, with at most a one-line
/// "Reconnecting" status.
/// </summary>
public sealed class HttpsFallbackTlsOnlyTests
{
    private const string Https = "https://203.0.113.9:28443/match";

    /// <summary>Outcome probe: HTTPS answers with <see cref="HttpsOutcome"/> (or OK once <see cref="HttpsBack"/> is set); HTTP always answers.</summary>
    private sealed class Fake
    {
        public HttpsProbeOutcome HttpsOutcome = HttpsProbeOutcome.Transient;
        public bool HttpsBack;
        public Task<HttpsProbeOutcome> Probe(string url, bool master, CancellationToken ct)
        {
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(HttpsBack ? HttpsProbeOutcome.Ok : HttpsOutcome);
            return Task.FromResult(HttpsProbeOutcome.Ok);
        }
    }

    [Fact]
    public async Task A_restart_refused_then_ok_never_offers_the_unencrypted_fallback()
    {
        await using var c = await TestClient.Start();
        var e = c.Rt.Servers.Add(Https, "Pub");
        c.Rt.PreferHttpsOnAdd = true;
        var fake = new Fake();
        c.Rt.HttpsFirstOutcomeProbe = fake.Probe;
        var now = DateTimeOffset.Parse("2026-12-08T21:00:00Z");
        c.Rt.HttpsClock = () => now;

        // HTTPS worked before the restart
        fake.HttpsBack = true;
        await c.Rt.RefreshAutoHttpsAsync();
        Assert.Null(c.Rt.HttpsFallbackAsk);
        Assert.Null(c.Rt.HttpsReconnecting);

        // the server restarts: connections are refused for about 10 seconds, several checks run
        fake.HttpsBack = false;
        fake.HttpsOutcome = HttpsProbeOutcome.Transient;
        for (var i = 0; i < 4; i++)
        {
            now = now.AddSeconds(10);
            await c.Rt.RefreshAutoHttpsAsync();
            Assert.Null(c.Rt.HttpsFallbackAsk);
            Assert.Equal(Https, c.Rt.Servers.Get(e.Id).MatchUrl);
        }
        Assert.Equal(ClientRuntime.ReconnectingText, c.Rt.HttpsReconnecting);
        var status = await c.Get("api/status");
        Assert.Equal("Reconnecting", status["httpsReconnecting"]!.GetValue<string>());
        Assert.True(status["httpsFallbackAsk"] is null || status["httpsFallbackAsk"]!.GetValueKind() == System.Text.Json.JsonValueKind.Null);

        // back up on HTTPS: the line goes away, still no prompt
        fake.HttpsBack = true;
        await c.Rt.RefreshAutoHttpsAsync();
        Assert.Null(c.Rt.HttpsFallbackAsk);
        Assert.Null(c.Rt.HttpsReconnecting);
        Assert.Equal(Https, c.Rt.Servers.Get(e.Id).MatchUrl);
    }

    [Fact]
    public async Task A_real_cert_error_offers_the_prompt_after_several_checks_when_https_worked_recently()
    {
        await using var c = await TestClient.Start();
        var e = c.Rt.Servers.Add(Https, "Pub");
        c.Rt.PreferHttpsOnAdd = true;
        var fake = new Fake { HttpsBack = true };
        c.Rt.HttpsFirstOutcomeProbe = fake.Probe;
        var now = DateTimeOffset.Parse("2026-12-08T21:00:00Z");
        c.Rt.HttpsClock = () => now;
        await c.Rt.RefreshAutoHttpsAsync();

        fake.HttpsBack = false;
        fake.HttpsOutcome = HttpsProbeOutcome.TlsFailure;
        for (var i = 1; i < ClientRuntime.TlsFailuresBeforeAskAfterRecentHttps; i++)
        {
            await c.Rt.RefreshAutoHttpsAsync();
            Assert.Null(c.Rt.HttpsFallbackAsk);
        }
        await c.Rt.RefreshAutoHttpsAsync();
        Assert.NotNull(c.Rt.HttpsFallbackAsk);
        Assert.Equal(e.Id, c.Rt.HttpsFallbackAsk!.Id);
        Assert.Null(c.Rt.HttpsReconnecting);
        Assert.Equal(Https, c.Rt.Servers.Get(e.Id).MatchUrl);
    }

    [Fact]
    public async Task Passing_problems_between_tls_failures_reset_the_count()
    {
        await using var c = await TestClient.Start();
        c.Rt.Servers.Add(Https, "Pub");
        c.Rt.PreferHttpsOnAdd = true;
        var fake = new Fake { HttpsBack = true };
        c.Rt.HttpsFirstOutcomeProbe = fake.Probe;
        await c.Rt.RefreshAutoHttpsAsync();
        fake.HttpsBack = false;
        for (var round = 0; round < 3; round++)
        {
            fake.HttpsOutcome = HttpsProbeOutcome.TlsFailure;
            await c.Rt.RefreshAutoHttpsAsync();
            await c.Rt.RefreshAutoHttpsAsync();
            fake.HttpsOutcome = HttpsProbeOutcome.Transient;
            await c.Rt.RefreshAutoHttpsAsync();
            Assert.Null(c.Rt.HttpsFallbackAsk);
        }
    }

    [Fact]
    public async Task A_real_cert_error_without_a_recent_https_answer_offers_the_prompt_on_the_first_check()
    {
        await using var c = await TestClient.Start();
        var e = c.Rt.Servers.Add(Https, "Pub");
        c.Rt.PreferHttpsOnAdd = true;
        var fake = new Fake { HttpsOutcome = HttpsProbeOutcome.TlsFailure };
        c.Rt.HttpsFirstOutcomeProbe = fake.Probe;
        await c.Rt.RefreshAutoHttpsAsync();
        Assert.NotNull(c.Rt.HttpsFallbackAsk);
        Assert.Equal(e.Id, c.Rt.HttpsFallbackAsk!.Id);
    }

    // ---- real sockets: what .NET reports for each kind of failure ----

    private sealed class Listener : IDisposable
    {
        private readonly TcpListener _l = new(IPAddress.Loopback, 0);
        public int Port { get; }
        public Listener(Func<TcpClient, Task> serve)
        {
            _l.Start();
            Port = ((IPEndPoint)_l.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient c;
                    try { c = await _l.AcceptTcpClientAsync(); } catch { return; }
                    _ = Task.Run(() => serve(c));
                }
            });
        }
        public void Dispose() => _l.Stop();
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    private static X509Certificate2 SelfSigned(string cn, DateTimeOffset from, DateTimeOffset to)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=" + cn, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(cn);
        req.CertificateExtensions.Add(san.Build());
        using var ephemeral = req.CreateSelfSigned(from, to);
        // [0.1.0-pre.9] Windows (SChannel) cannot serve TLS with an in-memory key, so the test server certificate goes through a PFX copy
        return new X509Certificate2(ephemeral.Export(X509ContentType.Pfx));
    }

    private static Func<TcpClient, Task> Tls(X509Certificate2 cert, string reply) => async c =>
    {
        using (c)
        {
            try
            {
                var ssl = new SslStream(c.GetStream());
                await ssl.AuthenticateAsServerAsync(cert);
                var buf = new byte[8192];
                await ssl.ReadAsync(buf);
                await ssl.WriteAsync(System.Text.Encoding.ASCII.GetBytes(reply));
            }
            catch { }
        }
    };

    private const string OkStatus = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 40\r\nConnection: close\r\n\r\n{\"version\":\"1.0.0\",\"online\":1,\"x\":1}";

    [Fact]
    public async Task Real_sockets_refused_reset_closed_timeout_and_dns_are_passing_problems()
    {
        Assert.Equal(HttpsProbeOutcome.Transient, await HttpsFirst.ProbeMatchOutcomeAsync($"https://127.0.0.1:{FreePort()}/match"));

        using (var rst = new Listener(c => { c.Client.LingerState = new LingerOption(true, 0); c.Close(); return Task.CompletedTask; }))
            Assert.Equal(HttpsProbeOutcome.Transient, await HttpsFirst.ProbeMatchOutcomeAsync($"https://127.0.0.1:{rst.Port}/match"));

        using (var fin = new Listener(c => { c.Close(); return Task.CompletedTask; }))
            Assert.Equal(HttpsProbeOutcome.Transient, await HttpsFirst.ProbeMatchOutcomeAsync($"https://127.0.0.1:{fin.Port}/match"));

        using (var silent = new Listener(async c => { await Task.Delay(5000); c.Close(); }))
            Assert.Equal(HttpsProbeOutcome.Transient, await HttpsFirst.ProbeMatchOutcomeAsync($"https://127.0.0.1:{silent.Port}/match", timeout: TimeSpan.FromMilliseconds(700)));

        Assert.Equal(HttpsProbeOutcome.Transient, await HttpsFirst.ProbeMatchOutcomeAsync("https://nonexistent-host.invalid/match"));
    }

    [Fact]
    public async Task Real_sockets_bad_expired_and_mismatched_certificates_are_tls_failures()
    {
        var now = DateTimeOffset.UtcNow;
        using var untrusted = SelfSigned("localhost", now.AddDays(-1), now.AddDays(30));
        using (var l = new Listener(Tls(untrusted, OkStatus)))
            Assert.Equal(HttpsProbeOutcome.TlsFailure, await HttpsFirst.ProbeMatchOutcomeAsync($"https://localhost:{l.Port}/match"));

        using var expired = SelfSigned("localhost", now.AddDays(-30), now.AddDays(-1));
        using (var l = new Listener(Tls(expired, OkStatus)))
            Assert.Equal(HttpsProbeOutcome.TlsFailure, await HttpsFirst.ProbeMatchOutcomeAsync($"https://localhost:{l.Port}/match"));

        using var other = SelfSigned("other.example", now.AddDays(-1), now.AddDays(30));
        using (var l = new Listener(Tls(other, OkStatus)))
            Assert.Equal(HttpsProbeOutcome.TlsFailure, await HttpsFirst.ProbeMatchOutcomeAsync($"https://localhost:{l.Port}/match"));

        // plain HTTP answering on the HTTPS port: a protocol error
        using (var plain = new Listener(async c =>
        {
            using (c)
            {
                try
                {
                    var s = c.GetStream();
                    var buf = new byte[8192];
                    await s.ReadAsync(buf);
                    await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes(OkStatus));
                }
                catch { }
            }
        }))
            Assert.Equal(HttpsProbeOutcome.TlsFailure, await HttpsFirst.ProbeMatchOutcomeAsync($"https://127.0.0.1:{plain.Port}/match"));
    }

    [Fact]
    public async Task Real_sockets_a_502_over_tls_is_a_passing_problem_and_plain_http_is_never_tls()
    {
        var now = DateTimeOffset.UtcNow;
        using var cert = SelfSigned("localhost", now.AddDays(-1), now.AddDays(30));
        // trust this test certificate so the handshake completes and the 502 reply is read
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, c, _, _) => c is not null && c.GetCertHashString() == cert.GetCertHashString();
        using (var l = new Listener(Tls(cert, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")))
            Assert.Equal(HttpsProbeOutcome.Transient, await HttpsFirst.ProbeMatchOutcomeAsync($"https://localhost:{l.Port}/match", handler));

        // a plain HTTP address cannot have a TLS failure
        Assert.Equal(HttpsProbeOutcome.Transient, await HttpsFirst.ProbeMatchOutcomeAsync($"http://127.0.0.1:{FreePort()}/match"));
        Assert.Equal(HttpsProbeOutcome.Transient, HttpsFailure.Classify(new System.Security.Authentication.AuthenticationException("x"), https: false));
    }
}
