using System.Net;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Parity;
using Exvs2LmStandin.Relay;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-16 partner store] "Play together" for Route Battle with a friend at another home (or Find a Partner).
/// Asks the matchmaker until the other player has asked too (short: <see cref="AskFor"/>), then moves this PC's LM onto
/// the pair's store on the hub, puts the cab on the seat the matchmaker gave it if it differs, and hands the cab's hook
/// its grant for the direct path. Stop puts the LM settings back as they were. One pair at a time per Client.
/// </summary>
public sealed class PartnerPlay
{
    public static readonly TimeSpan AskFor = TimeSpan.FromSeconds(30);

    public sealed record View(string State, string Message, uint Partner = 0, int Seat = 0, string? Cab = null);

    private readonly ClientRuntime _rt;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private LmSettings? _saved;
    private (string Url, string Secret, uint Pilot, long Card)? _asked;
    private View _view = new("idle", "");

    public PartnerStoreClient Http { get; set; } = new();
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public PartnerPlay(ClientRuntime rt) { _rt = rt; }

    public View Status() { lock (_gate) return _view; }

    private void Set(string state, string message, uint partner = 0, int seat = 0, string? cab = null)
    {
        lock (_gate) _view = new View(state, message, partner, seat, cab);
        if (state is "error") _rt.Log.Warn("partner", message);
        else if (message.Length > 0) _rt.Log.Info("partner", message);
    }

    /// <summary>Starts asking (partner 0 = Find a Partner). Returns at once; <see cref="Status"/> follows it.</summary>
    public View Start(long cardId, uint pilotId, uint partner)
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_view.State is "asking" or "joining") return _view;
            _cts?.Cancel();
            _cts = cts = new CancellationTokenSource();
            _view = new View("asking", partner == 0 ? "Looking for a partner…" : "Waiting for your friend to press Play together too…", partner);
        }
        _ = Task.Run(() => RunAsync(cardId, pilotId, partner, cts.Token));
        return Status();
    }

    private async Task RunAsync(long cardId, uint pilotId, uint partner, CancellationToken ct)
    {
        try
        {
            var lm = _rt.Lm.Settings;
            if (PartnerStore.Problem(_saved ?? lm) is { } why) { Set("error", why); return; }
            if (_rt.Parity.PresenceTarget(cardId) is not { } target) { Set("error", "This Client has no matchmaker for that card (Servers)."); return; }
            var cab = CabOf(cardId);
            if (cab is null) { Set("error", "Insert your card in a cab on this PC first."); return; }
            var seat = GameFolderService.ReadSeat(cab.Value.Path);
            var ipText = GameFolderService.ReadPcbIp(cab.Value.Path);
            if (seat is not int st || !IPAddress.TryParse(ipText, out var ip)) { Set("error", "Start the cab once so its seat and address are set, then try again."); return; }
            var cabId = PartnerStore.CabId(ip, st);
            var ownerKey = _rt.Lm.CardKeyFor?.Invoke((_saved ?? lm).HubCardUid.Trim());
            if (ownerKey is null) { Set("error", "Sign in to the LM hub with your card first (Settings → LM → Card sign-in)."); return; }
            using var key = CardSignin.CardKey(ownerKey);
            lock (_gate) _asked = (target.Url, target.Secret, pilotId, cardId);
            var until = DateTimeOffset.UtcNow + AskFor;
            PartnerAnswer a;
            while (true)
            {
                a = await Http.AskAsync(target.Url, target.Secret, pilotId, partner, cabId, st, CardSignin.MakeRequest(key, DateTimeOffset.UtcNow), ct);
                if (!a.Waiting) break;
                if (DateTimeOffset.UtcNow >= until)
                {
                    await Http.StopAsync(target.Url, target.Secret, pilotId, CancellationToken.None);
                    Set("idle", partner == 0 ? "Nobody else was looking for a partner. Try again in a bit." : "Your friend didn't press Play together. Ask them to press it, then try again.");
                    return;
                }
                await Delay(TimeSpan.FromMilliseconds(a.RetryMs), ct);
            }
            if (!a.Paired) { Set("error", a.Error ?? "The matchmaker refused."); return; }
            if (PartnerStore.HubProblem(_saved ?? lm, a, target.Url) is { } hubWhy)
            {
                await Http.StopAsync(target.Url, target.Secret, pilotId, CancellationToken.None);
                Set("error", hubWhy);
                return;
            }
            Set("joining", "Partner found. Moving this PC's LM to your shared store…", a.PartnerPilotId, a.Seat, cab.Value.Name);
            lock (_gate) _saved ??= lm;
            if (a.Seat != st)
            {
                // both cabs share one store, so seats must differ: this cab restarts on the seat the matchmaker gave it
                Set("joining", $"Partner found. Your cab restarts on seat {a.Seat} (your partner uses seat {a.PartnerSeat}); insert your card again when it's back.", a.PartnerPilotId, a.Seat, cab.Value.Name);
                var r = await _rt.SeatChange.ChangeSeatAsync(cab.Value.Name, a.Seat, "partner", ct);
                if (!r.Ok) { await Http.StopAsync(target.Url, target.Secret, pilotId, CancellationToken.None); await UndoAsync(); Set("error", "Couldn't move the cab to seat " + a.Seat + ": " + r.Message); return; }
            }
            _rt.Lm.ForgetPass();   // the next hub pass names the store
            await _rt.Lm.ApplyAsync(PartnerStore.PairSettings(_saved!, a), ct);
            _rt.Parity.Room.SetPartnerGrant(cardId, new RelayGrantInfo(a.RoomId, "", a.Grant!));
            Set("paired", "Paired. Both of you: pick Route Battle and choose your partner in the store.", a.PartnerPilotId, a.Seat, cab.Value.Name);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Set("error", "Play together stopped (" + ex.GetType().Name + ")."); }
    }

    /// <summary>Stops asking or leaves the pair, and puts the LM back as it was.</summary>
    public async Task<View> StopAsync()
    {
        (string Url, string Secret, uint Pilot, long Card)? asked;
        lock (_gate) { _cts?.Cancel(); asked = _asked; _asked = null; }
        if (asked is { } x)
        {
            await Http.StopAsync(x.Url, x.Secret, x.Pilot, CancellationToken.None);
            _rt.Parity.Room.SetPartnerGrant(x.Card, null);
        }
        await UndoAsync();
        Set("idle", "Stopped playing together. The LM is back to its usual settings.");
        return Status();
    }

    private async Task UndoAsync()
    {
        LmSettings? saved;
        lock (_gate) { saved = _saved; _saved = null; }
        if (saved is null) return;
        _rt.Lm.ForgetPass();
        await _rt.Lm.ApplyAsync(saved);
    }

    private (string Id, string Name, string Path)? CabOf(long cardId)
    {
        foreach (var g in _rt.Games.List())
            if (_rt.Parity.CardsInFolder(g.Path).Contains(cardId)) return (g.Id, g.Name, g.Path);
        return null;
    }
}
