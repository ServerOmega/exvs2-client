using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-23] After the operator loads a master list, add every listed server to this PC's server browser
/// (idempotent by address+port, never overwriting a label the operator already set). If this Client has a card,
/// listed hubs that offer card sign-in are offered for join. If no matchmaking server is set, pick one: a listed
/// server whose region code matches a known player region, otherwise the first server on the list. Names, addresses
/// and regions come only from the master list and this Client's saved data, never from built-in defaults.
/// </summary>
public static class MasterListImport
{
    public const string PickKept = "kept", PickRegion = "region", PickFirst = "first", PickRegionFallback = "region-fallback";

    public sealed record Item(string Id, string Label, string MatchUrl, string? Name);
    public sealed record Fail(string MatchUrl, string Name, string Error);
    public sealed record HubOffer(string Host, int Port, bool CardSignin, string? HubKey, string? PassUrl, string Name, string MatchUrl, int Offered, int Skipped);
    public sealed record Result(
        IReadOnlyList<Item> Added,
        IReadOnlyList<Item> Already,
        IReadOnlyList<Fail> Failed,
        bool HasCard,
        Item? Picked,
        string? Pick,
        string? PickRegion,
        bool Activated,
        HubOffer? Hub);

    /// <param name="activate">When a new server is picked and this returns true after <c>UseServer</c>, <see cref="Result.Activated"/> is true.</param>
    public static Result Run(
        ServerBook book,
        IReadOnlyList<ClientMasterList.Row> rows,
        bool hasCard,
        string? currentMatchUrl,
        string? preferRegion,
        Func<string, bool>? activate = null)
    {
        var added = new List<Item>();
        var already = new List<Item>();
        var failed = new List<Fail>();
        foreach (var row in rows)
        {
            try
            {
                var e = book.Ensure(row.MatchUrl ?? "", row.Name, string.IsNullOrWhiteSpace(row.Region) ? row.RegionCode : row.Region, out var wasAdded, row.Id);
                var item = new Item(e.Id, e.Label, e.MatchUrl, row.Name);
                (wasAdded ? added : already).Add(item);
            }
            catch (Exception ex) when (ex is ApiException or ArgumentException or UriFormatException)
            {
                failed.Add(new Fail(row.MatchUrl ?? "", row.Name ?? "", ex is ApiException ax ? ax.Message : "Couldn't add this server."));
            }
        }

        var (pickKind, pickRegion, pickedRow) = Choose(rows, currentMatchUrl, preferRegion);
        Item? picked = null;
        if (pickedRow is not null)
        {
            var e = book.FindByUrl(pickedRow.MatchUrl);
            if (e is not null) picked = new Item(e.Id, e.Label, e.MatchUrl, pickedRow.Name);
        }
        else if (pickKind == PickKept && !string.IsNullOrWhiteSpace(currentMatchUrl))
        {
            var e = book.FindByUrl(currentMatchUrl);
            if (e is not null) picked = new Item(e.Id, e.Label, e.MatchUrl, e.Label);
        }

        var activated = false;
        if (picked is not null && pickKind is PickRegion or PickFirst or PickRegionFallback && activate is not null)
        {
            try { activated = activate(picked.Id); }
            catch (ApiException) { /* leave unactivated; the caller still has the pick to fill in */ }
        }

        HubOffer? hub = null;
        if (hasCard)
        {
            var offers = rows.Where(r => r.Hub is { CardSignin: true }).ToList();
            var skipped = rows.Count(r => r.Hub is not { CardSignin: true });
            var chosen = (pickedRow is { Hub.CardSignin: true } ? pickedRow : null) ?? offers.FirstOrDefault();
            if (chosen?.Hub is { } h)
            {
                var pass = ClientMasterList.HubRow.Clean(h)?.CardSignin == true
                    ? Exvs2.CardServer.Local.Lm.LmSettings.NormalizePassUrl(chosen.MatchUrl)
                    : null;
                hub = new HubOffer(h.Host, h.Port, true, h.HubKey, pass, chosen.Name, chosen.MatchUrl, offers.Count, skipped);
            }
            else if (rows.Count > 0)
                hub = new HubOffer("", 0, false, null, null, "", "", 0, skipped);
        }

        return new Result(added, already, failed, hasCard, picked, pickKind, pickRegion, activated, hub);
    }

    /// <summary>Pick a listed server when none is already set. <paramref name="preferRegion"/> is a region code only (never AUTO/NONE).</summary>
    public static (string? Kind, string? Region, ClientMasterList.Row? Row) Choose(
        IReadOnlyList<ClientMasterList.Row> rows,
        string? currentMatchUrl,
        string? preferRegion)
    {
        if (rows.Count == 0) return (null, null, null);
        if (!string.IsNullOrWhiteSpace(currentMatchUrl) && ClientRuntime.NormalizeMatchUrl(currentMatchUrl) is { Length: > 0 })
            return (PickKept, null, null);
        var region = RegionCodes.Clean(preferRegion);
        if (region.Length > 0)
        {
            var hit = rows.FirstOrDefault(r => string.Equals(r.RegionCode, region, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return (PickRegion, region, hit);
            return (PickRegionFallback, region, rows[0]);
        }
        return (PickFirst, null, rows[0]);
    }
}
