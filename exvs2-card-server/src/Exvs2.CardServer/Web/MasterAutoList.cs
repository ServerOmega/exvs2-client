using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-08] Servers on a master list the player added show up on the Servers page by themselves, and stay current
/// when the list refreshes. With no master saved nothing happens. This only lists: it never switches the active server,
/// never asks a server for a key and never sends card data. A listed server asks for an invite code only when the player
/// picks it (Use this server), like any other row. Names, addresses and regions come only from the player's own masters.
/// </summary>
public sealed class MasterAutoList
{
    /// <summary>A server a master stops listing is only hidden after this long without being listed, so a missed heartbeat doesn't make rows flicker.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);
    /// <summary>Passes closer together than this reuse the last one (the page polls every 15 s).</summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromSeconds(30);

    private readonly ClientRuntime _rt;
    private readonly ClientMasterList _list;
    private readonly Func<DateTime> _now;
    private readonly SemaphoreSlim _one = new(1, 1);
    private DateTime _last = DateTime.MinValue;

    public MasterAutoList(ClientRuntime rt, ClientMasterList list, Func<DateTime>? now = null)
    {
        _rt = rt; _list = list; _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>Run one pass unless one ran within <see cref="MinGap"/> (or <paramref name="force"/>). Never throws.</summary>
    public async Task<ServerBook.AutoListResult?> RunAsync(CancellationToken ct, bool force = false)
    {
        if (!await _one.WaitAsync(0, ct).ConfigureAwait(false)) return null;   // one at a time; a pass already running covers this one
        try
        {
            if (!force && _now() - _last < MinGap) return null;
            if (_list.Masters.Count == 0) return null;   // no master added: nothing changes
            var r = await _list.FetchAsync(ct).ConfigureAwait(false);
            _last = _now();
            if (!r.Ok || r.Stale) return null;   // a master that didn't answer never hides or changes anything
            // hide only on a complete picture: every master answered, so a server listed only on a silent master stays
            var complete = r.Masters is { Count: > 0 } st && st.All(m => m.Ok);
            var res = Apply(r.Rows, complete);
            if (res.Changed)
            {
                _rt.Log.Info("client", $"Master list: {res.Added} server(s) listed, {res.Relisted} listed again, {res.Updated} updated, {res.Hidden} no longer listed.");
                if (res.Added + res.Relisted > 0)
                    try { await _rt.RefreshAutoHttpsAsync(ct).ConfigureAwait(false); }   // HTTPS first when the server answers on it
                    catch (Exception ex) when (ex is ApiException or IOException or OperationCanceledException) { }
            }
            return res;
        }
        catch (Exception ex) when (ex is ApiException or IOException or HttpRequestException or OperationCanceledException or UnauthorizedAccessException)
        {
            return null;
        }
        finally { _one.Release(); }
    }

    /// <summary>The listing step without any network: used by <see cref="RunAsync"/> and the tests.</summary>
    public ServerBook.AutoListResult Apply(IEnumerable<ClientMasterList.Row> rows, bool complete)
    {
        var listed = rows.Select(r => new ServerBook.Listed(r.MatchUrl, r.Name, string.IsNullOrWhiteSpace(r.Region) ? r.RegionCode : r.Region, r.Id));
        return _rt.Servers.AutoList(listed, complete, _now(), Grace, InUse);
    }

    /// <summary>True when the player relies on this row, so it is never hidden: a saved key, the live or pending server,
    /// a cab or extra listen port using it, or a mode they chose.</summary>
    private bool InUse(ServerBook.Entry e)
    {
        try
        {
            if (_rt.Servers.HasSecret(e.Id)) return true;
            if (HttpsFirst.NormalizeMode(e.HttpsMode) != HttpsFirst.ModeAuto) return true;
            var key = ServerBook.Key(e.MatchUrl);
            if (_rt.Config.Config.Matchmaking.MatchUrl is { Length: > 0 } live && ServerBook.Key(live) == key) return true;
            if (_rt.SelectedMatchUrl() is { Length: > 0 } sel && ServerBook.Key(sel) == key) return true;
            if (_rt.Games.List().Any(g => string.Equals(g.MatchServerId, e.Id, StringComparison.OrdinalIgnoreCase))) return true;
            foreach (var x in _rt.Config.Config.Listen.ExtraGame ?? new())
                if (!string.IsNullOrWhiteSpace(x.Server) && (x.Server.Trim() == e.Id || string.Equals(x.Server.Trim(), e.Label, StringComparison.OrdinalIgnoreCase))) return true;
            return false;
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or InvalidOperationException) { return true; }   // unsure: keep it
    }
}
