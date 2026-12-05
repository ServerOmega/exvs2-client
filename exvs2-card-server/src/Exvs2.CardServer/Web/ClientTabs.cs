using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-22] One web UI tab instead of a new one per click. Every web UI page opened on this PC (loopback only) holds a
/// small server-sent-events channel (/api/tabs/events). The Client window's "Open web UI" and per-cab "Settings" buttons
/// first ask the newest live tab to come forward (and, for a deep link, to go to that route); only when no tab answers
/// within <see cref="AckTimeout"/> is a new browser page opened. A tab that was closed or frozen without a clean
/// disconnect simply doesn't answer, so it never blocks the button.
///
/// Current room is the exception: its button always opens a new tab, and when a new game starts on a cab here every
/// open Current room tab is told to reload and come forward (<see cref="NewRoom"/>).
///
/// Browsers don't let another program switch to a specific tab: the page calls window.focus(), flashes its title and,
/// only when notification permission was already granted, shows a click-to-focus notification.
/// [2026-11-22] window.focus() from a background tab is ignored by Zen/Firefox and Chromium, so every focus request
/// also carries a short one-time marker. The tab shows it in its title for a few seconds; <see cref="Raise"/> (set by
/// the Windows Client) finds the browser window whose title has it and raises that window (<see cref="WindowPick"/>).
/// </summary>
public sealed class TabHub
{
    public static readonly TimeSpan AckTimeout = TimeSpan.FromMilliseconds(900);

    public sealed class Tab
    {
        public required string Id { get; init; }
        public required string Kind { get; init; }   // "ui", "room" or "shell" (the Client's own window)
        public DateTimeOffset Opened { get; init; }
        public DateTimeOffset LastActive { get; set; }
        internal readonly System.Threading.Channels.Channel<string> Out = System.Threading.Channels.Channel.CreateBounded<string>(
            new System.Threading.Channels.BoundedChannelOptions(16) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest });
    }

    private readonly ConcurrentDictionary<string, Tab> _tabs = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _acks = new();
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;
    /// <summary>[2026-11-22] Native window raise by title marker (Windows Client). Null = none (headless, Linux, tests).</summary>
    public Func<string, Task>? Raise { get; set; }
    /// <summary>The marker sent with the last focus or room request (tests).</summary>
    public string? LastMarker { get; private set; }

    public static string NewMarker() => Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    private async Task RaiseAsync(string marker)
    {
        if (Raise is not { } r) return;
        try { await r(marker); } catch (Exception) { /* best effort: the title flash still runs */ }
    }

    public int Count(string kind) => _tabs.Values.Count(t => t.Kind == kind);

    public Tab Add(string kind)
    {
        var t = new Tab { Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(), Kind = kind is "room" or "shell" ? kind : "ui", Opened = Now(), LastActive = Now() };
        _tabs[t.Id] = t;
        return t;
    }

    public void Remove(string id) { if (_tabs.TryRemove(id, out var t)) t.Out.Writer.TryComplete(); }

    /// <summary>A tab became visible / was used: it is the best one to bring forward next time.</summary>
    public void Touch(string id) { if (_tabs.TryGetValue(id, out var t)) t.LastActive = Now(); }

    public bool Ack(string nonce) => _acks.TryRemove(nonce, out var tcs) && tcs.TrySetResult(true);

    private static string Event(string name, object data) => $"event: {name}\ndata: {JsonSerializer.Serialize(data)}\n\n";

    /// <summary>
    /// [2026-12-02] The Client's own window registers as "shell", never "ui": its "Open in browser" button used to find
    /// itself here (it was the tab used last), acknowledge, and so no browser ever opened.
    /// Ask the most recently used live web UI tab (not Current room tabs, not the Client's own window) to come forward and open <paramref name="path"/>
    /// ("" = stay on its page). True when a tab acknowledged in time; false = open a new page.
    /// </summary>
    public Task<bool> FocusExisting(string path, TimeSpan? timeout = null) => FocusKind("ui", path, timeout, dropStale: true);

    /// <summary>
    /// [2026-12-02] Raise the Client's own window (kind "shell") and optionally go to <paramref name="path"/>.
    /// Used when that window is a Linux app-mode browser. Does not drop a quiet tab: the window may still be starting.
    /// Open in browser keeps using <see cref="FocusExisting"/>, which never picks "shell".
    /// </summary>
    public Task<bool> FocusShell(string path, TimeSpan? timeout = null) => FocusKind("shell", path, timeout, dropStale: false);

    async Task<bool> FocusKind(string kind, string path, TimeSpan? timeout, bool dropStale)
    {
        foreach (var t in _tabs.Values.Where(x => x.Kind == kind).OrderByDescending(x => x.LastActive).Take(3))
        {
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
            var marker = LastMarker = NewMarker();
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _acks[nonce] = tcs;
            if (!t.Out.Writer.TryWrite(Event("focus", new { nonce, marker, path = SafePath(path) }))) { _acks.TryRemove(nonce, out _); continue; }
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout ?? AckTimeout));
            _acks.TryRemove(nonce, out _);
            if (done == tcs.Task) { await RaiseAsync(marker); return true; }
            if (dropStale) Remove(t.Id);   // didn't answer: closed or frozen
        }
        return false;
    }

    /// <summary>A new game started on a cab here: every Current room tab reloads and asks for focus.</summary>
    public int NewRoom()
    {
        var n = 0;
        string? newest = null;
        // newest-opened last, so its marker is the one raised
        foreach (var t in _tabs.Values.Where(x => x.Kind == "room").OrderBy(x => x.Opened))
        {
            var marker = NewMarker();
            if (t.Out.Writer.TryWrite(Event("room", new { reload = true, marker }))) { n++; newest = marker; }
        }
        if (newest is not null) { LastMarker = newest; _ = Task.Run(() => RaiseAsync(newest)); }
        return n;
    }

    /// <summary>Only a same-site route ("/cabs?cab=x#net"); anything else is ignored.</summary>
    public static string SafePath(string? path)
    {
        var p = (path ?? "").Trim();
        if (p.Length == 0) return "";
        if (!p.StartsWith('/') || p.StartsWith("//") || p.Contains('\\') || p.Any(char.IsControl) || p.Length > 300) return "";
        return p;
    }

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var hub = rt.Tabs;
        app.MapGet("/api/tabs/events", async (HttpContext h) =>
        {
            if (!WebSecurity.Loopback(h)) { h.Response.StatusCode = 404; return; }   // other devices never get focus requests
            var tab = hub.Add(h.Request.Query["kind"].ToString());
            h.Response.Headers.ContentType = "text/event-stream";
            h.Response.Headers.CacheControl = "no-store";
            h.Response.Headers["X-Accel-Buffering"] = "no";
            var ct = h.RequestAborted;
            try
            {
                await h.Response.WriteAsync(Event("hello", new { id = tab.Id }), ct);
                await h.Response.Body.FlushAsync(ct);
                Task<bool>? wait = null;
                while (!ct.IsCancellationRequested)
                {
                    wait ??= tab.Out.Reader.WaitToReadAsync(ct).AsTask();
                    var beat = Task.Delay(TimeSpan.FromSeconds(20), ct);
                    if (await Task.WhenAny(wait, beat) == wait)
                    {
                        if (!await wait) break;
                        wait = null;
                        while (tab.Out.Reader.TryRead(out var msg)) await h.Response.WriteAsync(msg, ct);
                    }
                    else await h.Response.WriteAsync(": ping\n\n", ct);
                    await h.Response.Body.FlushAsync(ct);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
            finally { hub.Remove(tab.Id); }
        });
        app.MapPost("/api/tabs/{id}/ack", (HttpContext h, string id, string? nonce) =>
        {
            if (!WebSecurity.Loopback(h)) return Results.NotFound();
            hub.Touch(id);
            return Results.Json(new { ok = nonce is { Length: > 0 } && hub.Ack(nonce) });
        });
        app.MapPost("/api/tabs/{id}/active", (HttpContext h, string id) =>
        {
            if (!WebSecurity.Loopback(h)) return Results.NotFound();
            hub.Touch(id);
            return Results.Json(new { ok = true });
        });
        app.MapGet("/api/tabs", (HttpContext h) => WebSecurity.Loopback(h) ? Results.Json(new { ui = hub.Count("ui"), room = hub.Count("room"), shell = hub.Count("shell") }) : Results.NotFound());
    }
}

/// <summary>
/// [2026-11-22] Which top-level window is the web UI tab that was just asked to come forward. The tab puts
/// "⟦EXVS2 &lt;marker&gt;⟧ " at the start of its title; the browser shows that in its window title (plus its own suffix,
/// e.g. " — Zen Browser" or " - Chromium") only while it is the active tab of that window. Fallback when no window
/// has the marker: exactly one window showing a web UI page title ("… · EXVS2 Client …"); two or more is ambiguous and
/// nothing is raised. The Client's own window ("EXVS2 Client") never matches.
/// </summary>
public static class WindowPick
{
    public const string WebTitleSuffix = " · EXVS2 Client";

    public static string Tag(string marker) => "\u27e6EXVS2 " + marker + "\u27e7 ";

    public static bool ValidMarker(string? marker) =>
        marker is { Length: >= 4 and <= 16 } && marker.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>The window whose title carries this marker, or null.</summary>
    public static T? ByMarker<T>(IEnumerable<(T Handle, string Title)> windows, string marker) where T : struct
    {
        if (!ValidMarker(marker)) return null;
        var tag = Tag(marker);
        foreach (var (h, title) in windows)
            if (title is not null && title.Contains(tag, StringComparison.Ordinal)) return h;
        return null;
    }

    /// <summary>The only window showing a web UI page, or null when there are none or several.</summary>
    public static T? ByWebTitle<T>(IEnumerable<(T Handle, string Title)> windows) where T : struct
    {
        T? found = null; var n = 0;
        foreach (var (h, title) in windows)
        {
            if (string.IsNullOrEmpty(title) || !title.Contains(WebTitleSuffix, StringComparison.Ordinal)) continue;
            found = h; if (++n > 1) return null;
        }
        return found;
    }
}
