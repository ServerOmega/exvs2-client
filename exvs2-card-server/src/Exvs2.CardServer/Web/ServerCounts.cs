using Exvs2.CardServer.Local.Net;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-20 launcher counts] Live player counts for every server on the master list, for the Client window: each
/// listed matchmaker's own public /status (online / searching / inMatch), asked directly every
/// <see cref="RefreshSeconds"/> s with <see cref="MatchmakerProbe"/> (3 s timeout). A server that doesn't answer shows a
/// dash, never the master's older numbers. No master list set = no lines.
/// </summary>
public sealed class ServerCounts
{
    public const int RefreshSeconds = 12, MaxServers = 12;
    public sealed record Line(string Name, string Region, string MatchUrl, bool Current, MatchmakerStatus Status);

    private readonly ClientMasterList? _list;
    private readonly ClientServerCatalog? _catalog;
    private readonly Func<string?> _current;
    private readonly MatchmakerProbe? _probe;   // one HttpClient for all servers (its Last isn't used here)
    private volatile IReadOnlyList<Line> _lines = Array.Empty<Line>();

    public ServerCounts(ClientMasterList list, Func<string?> currentMatchUrl, HttpMessageHandler? handler = null)
    { _list = list; _current = currentMatchUrl; _probe = new MatchmakerProbe(handler); }

    public ServerCounts(ClientServerCatalog catalog, Func<string?> currentMatchUrl)
    { _catalog = catalog; _current = currentMatchUrl; }
    public IReadOnlyList<Line> Lines => _lines;
    /// <summary>Why the list is empty or partial ("" = fine), from the master fetch.</summary>
    public string Message { get; private set; } = "";
    public bool Configured => (_catalog?.Masters ?? _list) is { } list && list.DiscoveryEnabled;
    public event Action? Changed;

    /// <summary>"2 online · 0 searching · 1 playing"; a dash when the server isn't answering.</summary>
    public static string Counts(MatchmakerStatus s)
    {
        if (s.State != MatchState.Online) return s.State == MatchState.Checking || s.State == MatchState.NotSet && s.CheckedAt is null ? "…" : "—";
        static string N(int? v) => v is { } i ? i.ToString(System.Globalization.CultureInfo.InvariantCulture) : "—";
        return $"{N(s.Online)} online · {N(s.Searching)} searching · {N(s.InMatch)} playing";
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        if (!Configured) { _lines = Array.Empty<Line>(); Message = ""; Raise(); return; }
        if (_catalog is { } catalog)
        {
            var view = await catalog.ReadAsync(ct);
            Message = view.Message;
            _lines = view.Entries.Take(MaxServers).Select(e => new Line(e.Label, e.Region ?? "", e.MatchUrl,
                ServerBook.Key(e.MatchUrl) == ServerBook.Key(_current() ?? ""), view.Samples[e.Id].Status)).ToList();
            Raise(); return;
        }
        if (_list is null || _probe is null) throw new InvalidOperationException("No server count source configured.");
        var r = await _list.FetchAsync(ct);
        Message = r.Message ?? "";
        var cur = _current() is { Length: > 0 } c ? ServerBook.Key(c) : null;
        var rows = r.Rows.Where(x => !string.IsNullOrWhiteSpace(x.MatchUrl)).Take(MaxServers).ToList();
        var stats = await Task.WhenAll(rows.Select(x => _probe.CheckAsync(x.MatchUrl, ct)));
        _lines = rows.Select((x, i) => new Line(string.IsNullOrWhiteSpace(x.Name) ? x.MatchUrl : x.Name, x.Region ?? "", x.MatchUrl,
            cur is not null && ClientMasterList.MergeKey(x) == cur, stats[i])).ToList();
        Raise();
    }

    private void Raise() { try { Changed?.Invoke(); } catch { } }

    /// <summary>Refreshes until <paramref name="ct"/> is cancelled. Errors only blank the counts.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await RefreshAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (Exception) { _lines = _lines.Select(l => l with { Status = new MatchmakerStatus(MatchState.Unreachable, "", null, null, DateTimeOffset.Now) }).ToList(); Raise(); }
            try { await Task.Delay(TimeSpan.FromSeconds(RefreshSeconds), ct); } catch (OperationCanceledException) { break; }
        }
    }
}
