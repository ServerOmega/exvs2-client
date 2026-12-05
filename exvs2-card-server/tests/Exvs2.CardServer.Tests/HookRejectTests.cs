using System.Net;
using System.Text;
using Exvs2.CardServer.Core.Matchmaking;
using Xunit;

namespace Exvs2.CardServer.Tests;

// [2026-12-03] Show the matchmaker's hook-required message as-is; don't treat it as a rejected key.
public class HookRejectTests
{
    public const string Official = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    public HookRejectTests() => HookReject.ClearRemembered();

    [Fact]
    public void ParseBody_uses_the_message_field_as_is_and_falls_back_safely()
    {
        Assert.Equal(HookReject.DefaultMessage, HookReject.ParseBody(""));
        Assert.Equal(HookReject.DefaultMessage, HookReject.ParseBody("{not json"));
        Assert.Equal(HookReject.DefaultMessage, HookReject.ParseBody("{\"error\":\"hook-required\"}"));
        Assert.Equal(HookReject.DefaultMessage, HookReject.ParseBody(new string('x', HookReject.MaxMessageChars + 1)));
        Assert.Equal(HookReject.DefaultMessage, HookReject.ParseBody("{\"message\":\"has\\u0000nul\"}"));
        Assert.Equal(HookReject.DefaultMessage, HookReject.ParseBody("{\"message\":\"" + HookReject.DefaultMessage + "\"}"));
        Assert.Equal("Please update your Client.", HookReject.ParseBody("{\"error\":\"hook-required\",\"message\":\"Please update your Client.\"}"));
        Assert.Equal("Please update your Client.", HookReject.ParseBody("Please update your Client."));
    }

    [Fact]
    public async Task Handler_remembers_the_server_message_and_clears_it_after_a_successful_presence_post()
    {
        HookReject.ClearRemembered();
        var hook = new HookRejectHandler(new Hook403());
        using var http = new HttpClient(hook);
        var r = await http.PostAsync("http://mm.test/tag/presence", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.True(HookReject.IsHookRefuse(r));
        Assert.Equal(HookReject.DefaultMessage, await HookReject.MessageAsync(r));
        Assert.Equal(HookReject.DefaultMessage, HookReject.Remembered);
        // later readers can still get the body
        Assert.Contains("hook-required", await r.Content.ReadAsStringAsync());

        var ok = new HookRejectHandler(new Ok());
        using var http2 = new HttpClient(ok);
        var s = await http2.PostAsync("http://mm.test/tag/presence", new StringContent("{}"));
        Assert.True(s.IsSuccessStatusCode);
        Assert.Null(HookReject.Remembered);
    }

    [Fact]
    public async Task Signed_pipeline_still_sends_the_hash_and_records_a_hook_403()
    {
        HookReject.ClearRemembered();
        HookReport.Current = () => Official;
        try
        {
            var inner = new Capture403();
            using var http = new HttpClient(MmHttp.Signed(inner));
            await http.PostAsync("http://mm.test/tag/rooms", new StringContent("{}"));
            Assert.True(inner.SawHeader);
            Assert.Equal(Official, inner.Header);
            Assert.Equal(HookReject.DefaultMessage, HookReject.Remembered);
        }
        finally { HookReport.Current = null; HookReject.ClearRemembered(); }
    }

    private sealed class Hook403 : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var m = new HttpResponseMessage(HttpStatusCode.Forbidden);
            m.Headers.TryAddWithoutValidation(HookReport.ReasonHeader, "unknown");
            m.Content = new StringContent("{\"error\":\"hook-required\",\"message\":\"" + HookReject.DefaultMessage + "\"}", Encoding.UTF8, "application/json");
            return Task.FromResult(m);
        }
    }

    private sealed class Ok : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") });
    }

    private sealed class Capture403 : HttpMessageHandler
    {
        public bool SawHeader;
        public string? Header;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            SawHeader = request.Headers.TryGetValues(HookReport.RequestHeader, out var v);
            Header = v?.FirstOrDefault();
            var m = new HttpResponseMessage(HttpStatusCode.Forbidden);
            m.Headers.TryAddWithoutValidation(HookReport.ReasonHeader, "missing");
            m.Content = new StringContent("{\"error\":\"hook-required\",\"message\":\"" + HookReject.DefaultMessage + "\"}", Encoding.UTF8, "application/json");
            return Task.FromResult(m);
        }
    }
}
