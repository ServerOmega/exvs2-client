using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>SwapWith / SwapWithName: the seat asked for is the configured seat of another one of this PC's cabs (so it can be
/// swapped, not just refused). SeatOwners: seat → that cab's folder id, for every other configured cab.</summary>
public sealed record SeatCheck(string Name, int? CurrentSeat, bool Running, IReadOnlyList<string> Warnings, string? Refused, IReadOnlyList<int> TakenSeats,
    string? SwapWith = null, string? SwapWithName = null, IReadOnlyDictionary<int, string>? SeatOwners = null);
/// <summary>[2026-11-28] The confirm dialog's facts for swapping two cabs' seats.</summary>
public sealed record SwapCheck(string A, string B, int? SeatA, int? SeatB, bool RunningA, bool RunningB, IReadOnlyList<string> Warnings, string? Refused);
public sealed record SeatRestartResult(bool Ok, string Message, IReadOnlyList<string> Steps);

/// <summary>
/// "Change seat and restart cab" (web Cabs page and the Client window). For one cab: refuse unless the card server and the
/// LM (or the operator's external LM) are up and the seat is free → close only that cab's exact exe (ask first, then end
/// that exact pid) → wait until it has exited → back up and write TERMINAL No. in its testmode_pcb.json (battleMode is
/// never touched) → start it again from its folder. Every step is logged. "Undo seat change" puts the backup back the
/// same way. The game has no restart signal, so this is what a person would do by hand.
/// </summary>
public sealed class SeatRestart
{
    private readonly ClientRuntime _rt;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public ICabProcessControl Processes { get; set; } = new CabProcessControl();
    public TimeSpan CloseWait { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan KillWait { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>[2026-11-20] How long a plain Stop waits for the cab to close by itself before ending that one process.</summary>
    public TimeSpan StopCloseWait { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>[2026-12-04] Default on: Stop ends the cab's process tree at once (Windows process tree, Linux/Proton the
    /// cab's own tree). Off: ask it to close first, then force-stop after <see cref="StopCloseWait"/>, or on a second press.</summary>
    public bool ForceQuit { get; set; } = true;

    /// <summary>[2026-11-20] Where each cab's Stop is (per cab, so several cabs stop at the same time).</summary>
    public sealed record StopState(string Phase, string Detail, DateTimeOffset Since);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, StopState> _stops = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>[2026-11-28] A second Stop press while a cab is still closing cancels this and ends the cab at once.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> _force = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Cabs being stopped right now (folder name → phase: closing, force-closing).</summary>
    public IReadOnlyDictionary<string, StopState> Stopping => _stops.Where(kv => kv.Value.Phase is "closing" or "force-closing").ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
    /// <summary>Last stop result per cab (closing, force-closing, stopped, failed), for the per-cab status.</summary>
    public StopState? StopStatus(string name) => _stops.TryGetValue(name, out var v) ? v : null;
    public bool AnyStopping => _stops.Values.Any(v => v.Phase is "closing" or "force-closing");
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public SeatRestart(ClientRuntime rt) { _rt = rt; }

    /// <summary>A seat change is running (stops are tracked per cab in <see cref="Stopping"/>).</summary>
    public bool Busy => _gate.CurrentCount == 0;

    /// <summary>What the confirm dialog shows. Refused = why it can't be done now.</summary>
    public SeatCheck Check(string name, int? seat, bool restart = true, bool allowSwap = false)
    {
        var e = _rt.Games.Find(name);
        var st = _rt.Games.State(name);
        var exe = CabLauncher.ExeIn(e.Path);
        var running = SafeFind(exe).Count > 0;
        var taken = TakenSeats(name);
        var owners = ConfiguredSeats(name);
        string? swapId = null, swapName = null;
        var warnings = new List<string>();
        if (running && restart) warnings.Add($"{name} is running: it will be closed and started again.");
        if (running && !restart) warnings.Add($"{name} is running: the new seat is saved now and applies the next time it starts. It isn't closed or started.");
        if (running && restart && _rt.MatchBusy()) warnings.Add("A card was inserted recently and no result has been saved since: this cab may be queued or in a match. Closing it now loses that game.");
        string? refused = restart ? NotReady(e.Id) : null;
        if (refused is null && restart && !File.Exists(exe)) refused = $"{ExactExeRunningCheck.CabExe} isn't in this folder.";
        if (refused is null && st.Terminal is null) refused = "This folder has no testmode_pcb.json TERMINAL No. yet (start the cab once and open its test menu).";
        if (refused is null && seat is int s)
        {
            if (s is < 1 or > 16) refused = "Seats are 1-16.";
            else if (s == st.Terminal) refused = $"{name} is already on seat {s}.";
            else if (allowSwap && owners.TryGetValue(s, out var other) && !LiveElsewhere(name, s))
            {
                // another one of this PC's cabs is set to that seat: offer a swap instead of a refusal
                swapId = other.Id; swapName = _rt.CabName(other.Name);
            }
            else if (taken.Contains(s)) refused = $"Seat {s} is taken (seat protection). Pick a free seat.";
        }
        return new SeatCheck(name, st.Terminal, running, warnings, refused, taken, swapId, swapName, owners.ToDictionary(kv => kv.Key, kv => kv.Value.Id));
    }

    /// <summary>Card server and LM must be up first (start order: card server → LM → cabs), unless this cab starts without an LM.</summary>
    private string? NotReady(string? idOrName = null)
    {
        if (!_rt.Started || _rt.Server is null) return "The card server isn't running. Start it first.";
        if (idOrName is { Length: > 0 })
        {
            try { if (_rt.Games.Find(idOrName).StartWithoutLm) return null; } catch (GameFolderException) { }
        }
        var lm = _rt.Lm.Status();
        if (lm.State != LmState.Running && !_rt.Parity.Settings.ExternalLm)
            return "The LM isn't running. Start the LM (or the relay) first, then change the seat.";
        return null;
    }

    /// <summary>Seat → another configured cab folder of this PC whose testmode_pcb.json TERMINAL No. is that seat.</summary>
    private Dictionary<int, (string Name, string Id)> ConfiguredSeats(string except)
    {
        var d = new Dictionary<int, (string, string)>();
        string exceptName;
        try { exceptName = _rt.Games.Find(except).Name; } catch (GameFolderException) { exceptName = except; }
        foreach (var g in _rt.Games.List())
        {
            if (string.Equals(g.Name, exceptName, StringComparison.OrdinalIgnoreCase)) continue;
            try { if (_rt.Games.State(g.Name).Terminal is int t && !d.ContainsKey(t)) d[t] = (g.Name, g.Id is { Length: > 0 } id ? id : g.Name); } catch { }
        }
        return d;
    }

    /// <summary>A cab that isn't one of this PC's configured folders (another home, or an unknown cab) is on the LM at <paramref name="seat"/>.</summary>
    private bool LiveElsewhere(string except, int seat)
    {
        if (_rt.Lm.HubBlockedSeats().Contains(seat)) return true;
        return false;
    }

    /// <summary>Seats used by another configured cab's TERMINAL No., or by a cab on the LM right now.</summary>
    public IReadOnlyList<int> TakenSeats(string except)
    {
        var s = new SortedSet<int>();
        int? mine = null;
        foreach (var g in _rt.Games.List())
        {
            int? t = null;
            try { t = _rt.Games.State(g.Name).Terminal; } catch { }
            if (g.Name == except) { mine = t; continue; }
            if (t is int v) s.Add(v);
        }
        foreach (var seat in _rt.Lm.Status().Seats) if (seat.Seat != mine) s.Add(seat.Seat);
        // [2026-11-19] relay mode on a shared hub LM: seats other homes hold (last hub listing, no network call here)
        foreach (var seat in _rt.Lm.HubBlockedSeats()) if (seat != mine) s.Add(seat);
        return s.ToList();
    }

    public Task<SeatRestartResult> ChangeSeatAsync(string name, int seat, string from, CancellationToken ct = default) =>
        RunAsync(name, from, $"change seat to {seat}", check: () => Check(name, seat).Refused, change: () =>
        {
            var p = _rt.Games.Preview(name, new GameFolderEdit { Terminal = seat, BattleModeOnline = false });
            if (p.Rows.Count == 0 || string.IsNullOrEmpty(p.Id)) return new GameFolderResult(false, "Nothing to change: " + string.Join(" ", p.Notes), Array.Empty<string>());
            return _rt.Games.Apply(p.Id);
        }, ct);

    public Task<SeatRestartResult> ChangeOrUndoAsync(string name, int? seat, string from, CancellationToken ct = default) =>
        seat is int s ? ChangeSeatAsync(name, s, from, ct) : UndoAsync(name, from, ct);

    public Task<SeatRestartResult> UndoAsync(string name, string from, CancellationToken ct = default) =>
        RunAsync(name, from, "undo the last seat change", check: () => Check(name, null).Refused, change: () => _rt.Games.Undo(name), ct);

    /// <summary>[2026-11-28] "Change and save": writes the new seat (backed up, read back, undoable) and nothing else. The cab is
    /// not closed or started; if it is running the seat applies the next time it starts.</summary>
    public async Task<SeatRestartResult> SaveSeatAsync(string name, int seat, string from, CancellationToken ct = default)
    {
        var steps = new List<string>();
        var shown = _rt.CabName(name);
        void Step(string s, bool warn = false) { steps.Add(s); if (warn) _rt.Log.Warn("cabs", $"{shown}: {s}"); else _rt.Log.Info("cabs", $"{shown}: {s}"); }
        if (!await _gate.WaitAsync(0, ct)) return new(false, "Another seat change is running. Wait for it to finish.", steps);
        try
        {
            var k = Check(name, seat, restart: false, allowSwap: true);
            if (k.Refused is { } why) { Step($"Not saved (change seat to {seat}): {why}", true); return new(false, why, steps); }
            if (k.SwapWith is not null) return new(false, $"Seat {seat} is {k.SwapWithName}'s seat. Use Swap seats.", steps);
            Step($"Asked from {from}: change seat to {seat} and save only (the cab is not started or restarted).");
            var p = _rt.Games.Preview(name, new GameFolderEdit { Terminal = seat, BattleModeOnline = false });
            if (p.Rows.Count == 0 || string.IsNullOrEmpty(p.Id)) return new(false, "Nothing to change: " + string.Join(" ", p.Notes), steps);
            var r = _rt.Games.Apply(p.Id);
            Step(r.Message, !r.Ok);
            if (!r.Ok) return new(false, r.Message, steps);
            return new(true, k.Running ? $"{shown}: seat {seat} saved. It is running, so the new seat applies the next time it starts." : $"{shown}: seat {seat} saved. It wasn't started.", steps);
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
        {
            Step("Stopped: " + ex.Message, true);
            return new(false, ex.Message, steps);
        }
        finally { _gate.Release(); }
    }

    /// <summary>What the swap confirm shows. Refused = why it can't be done now.</summary>
    public SwapCheck CheckSwap(string a, string b, bool restart)
    {
        var ea = _rt.Games.Find(a); var eb = _rt.Games.Find(b);
        var warnings = new List<string>();
        string? refused = null;
        if (string.Equals(ea.Name, eb.Name, StringComparison.OrdinalIgnoreCase)) refused = "Pick two different cabs.";
        var sa = _rt.Games.State(ea.Name); var sb = _rt.Games.State(eb.Name);
        var ra = SafeFind(CabLauncher.ExeIn(ea.Path)).Count > 0; var rb = SafeFind(CabLauncher.ExeIn(eb.Path)).Count > 0;
        if (refused is null && (sa.Terminal is null || sb.Terminal is null)) refused = "Both folders need a testmode_pcb.json TERMINAL No. (start each cab once and open its test menu).";
        if (refused is null && sa.Terminal == sb.Terminal) refused = "Both cabs are already on the same seat.";
        if (restart)
        {
            if (refused is null) refused = NotReady(ea.Id) ?? NotReady(eb.Id);
            if (refused is null && !File.Exists(CabLauncher.ExeIn(ea.Path))) refused = $"{ExactExeRunningCheck.CabExe} isn't in {ea.Name}'s folder.";
            if (refused is null && !File.Exists(CabLauncher.ExeIn(eb.Path))) refused = $"{ExactExeRunningCheck.CabExe} isn't in {eb.Name}'s folder.";
            if (ra) warnings.Add($"{ea.Name} is running: it will be closed and started again.");
            if (rb) warnings.Add($"{eb.Name} is running: it will be closed and started again.");
            if ((ra || rb) && _rt.MatchBusy()) warnings.Add("A card was inserted recently and no result has been saved since: a cab may be queued or in a match. Closing it now loses that game.");
        }
        else
        {
            if (ra) warnings.Add($"{ea.Name} is running: its new seat applies the next time it starts.");
            if (rb) warnings.Add($"{eb.Name} is running: its new seat applies the next time it starts.");
        }
        return new SwapCheck(ea.Name, eb.Name, sa.Terminal, sb.Terminal, ra, rb, warnings, refused);
    }

    /// <summary>
    /// [2026-11-28] Swap the TERMINAL No. of two of this PC's cabs in one step. Both files are previewed first (so a problem
    /// with either one stops before anything is written), then written with a backup each (Game folders Undo works per cab).
    /// If the second write fails the first is undone. <paramref name="restart"/>: close both cabs, swap, start both again;
    /// otherwise save only (a running cab keeps its seat until its next start).
    /// </summary>
    public async Task<SeatRestartResult> SwapSeatsAsync(string a, string b, bool restart, string from, CancellationToken ct = default)
    {
        var steps = new List<string>();
        void Step(string s, bool warn = false) { lock (steps) steps.Add(s); if (warn) _rt.Log.Warn("cabs", s); else _rt.Log.Info("cabs", s); }
        if (!await _gate.WaitAsync(0, ct)) return new(false, "Another seat change is running. Wait for it to finish.", steps);
        try
        {
            var ea = _rt.Games.Find(a); var eb = _rt.Games.Find(b);
            var sa = _rt.CabName(ea.Name); var sb = _rt.CabName(eb.Name);
            foreach (var n in new[] { ea.Name, eb.Name })
                if (StopStatus(n) is { Phase: "closing" or "force-closing" }) return new(false, $"{_rt.CabName(n)} is being stopped. Wait for it to finish.", steps);
            var k = CheckSwap(ea.Name, eb.Name, restart);
            if (k.Refused is { } why) { Step($"Not done (swap seats {sa} and {sb}): {why}", true); return new(false, why, steps); }
            int seatA = k.SeatA!.Value, seatB = k.SeatB!.Value;
            Step($"Asked from {from}: swap seats: {sa} {seatA} → {seatB}, {sb} {seatB} → {seatA}" + (restart ? ", restarting both." : ", save only (nothing is started or restarted)."));
            var pa = _rt.Games.Preview(ea.Name, new GameFolderEdit { Terminal = seatB, BattleModeOnline = false });
            var pb = _rt.Games.Preview(eb.Name, new GameFolderEdit { Terminal = seatA, BattleModeOnline = false });
            if (pa.Rows.Count == 0 || string.IsNullOrEmpty(pa.Id)) return new(false, $"Nothing to change in {sa}: " + string.Join(" ", pa.Notes), steps);
            if (pb.Rows.Count == 0 || string.IsNullOrEmpty(pb.Id)) return new(false, $"Nothing to change in {sb}: " + string.Join(" ", pb.Notes), steps);
            if (restart)
            {
                foreach (var n in new[] { ea.Name, eb.Name })
                    if (await CloseCabAsync(n, Step, ct) is { } err) return new(false, err, steps);
                // closing a cab can change its files: preview again so the fingerprints are current
                pa = _rt.Games.Preview(ea.Name, new GameFolderEdit { Terminal = seatB, BattleModeOnline = false });
                pb = _rt.Games.Preview(eb.Name, new GameFolderEdit { Terminal = seatA, BattleModeOnline = false });
                if (pa.Rows.Count == 0 || pb.Rows.Count == 0) return new(false, "Nothing to change after the cabs closed: " + string.Join(" ", pa.Notes.Concat(pb.Notes)), steps);
            }
            var r1 = _rt.Games.Apply(pa.Id);
            Step($"{sa}: {r1.Message}", !r1.Ok);
            if (!r1.Ok) return new(false, $"{sa}: {r1.Message} Nothing was changed.", steps);
            var r2 = _rt.Games.Apply(pb.Id);
            Step($"{sb}: {r2.Message}", !r2.Ok);
            if (!r2.Ok)
            {
                var u = _rt.Games.Undo(ea.Name);
                Step($"Put {sa}'s seat back: {u.Message}", !u.Ok);
                return new(false, $"{sb}: {r2.Message} " + (u.Ok ? $"{sa}'s seat was put back, so nothing changed." : $"{sa} was already changed and couldn't be put back automatically (use Undo on its row)."), steps);
            }
            if (!restart)
            {
                var running = k.RunningA || k.RunningB;
                return new(true, $"Swapped: {sa} is now on seat {seatB}, {sb} on seat {seatA}." + (running ? " A running cab keeps its old seat until its next start." : " Neither cab was started."), steps);
            }
            if ((NotReady(ea.Id) ?? NotReady(eb.Id)) is { } nr) { Step("Not started again: " + nr, true); return new(false, $"Seats swapped, but the cabs weren't started again: {nr}", steps); }
            var skipLm = _rt.Parity.SkipLm(new[] { ea.Name, eb.Name });
            _rt.Parity.ResetLmOffLaunchWarning();
            var started = await _rt.Parity.Cabs.StartAsync(new[] { ea.Name, eb.Name }, t => _rt.Parity.ReadyAsync(_rt.Parity.Settings.ExternalLm, t, delayForCabs: true, withoutLm: skipLm), TimeSpan.Zero, ct);
            foreach (var x in started) Step(x.Started ? "Started again." : x.Message, !x.Started);
            var ok = started.All(x => x.Started);
            return new(ok, $"Swapped: {sa} is on seat {seatB}, {sb} on seat {seatA}" + (ok ? " and both were started again." : ", but a cab didn't start: " + string.Join(" ", started.Where(x => !x.Started).Select(x => x.Message))), steps);
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
        {
            Step("Stopped: " + ex.Message, true);
            return new(false, ex.Message, steps);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Closes only this cab's exact exe (ask, then end that pid) and waits until nothing from its folder runs. Null = closed; else why not.</summary>
    private async Task<string?> CloseCabAsync(string name, Action<string, bool> Step0, CancellationToken ct)
    {
        void Step(string s, bool warn = false) => Step0(s, warn);
        var shown = _rt.CabName(name);
        var e = _rt.Games.Find(name);
        var exe = CabLauncher.ExeIn(e.Path);
        var pids = SafeFind(exe);
        if (pids.Count == 0) Step($"{shown} wasn't running.");
        foreach (var pid in pids)
        {
            Step($"Asking {shown} (pid {pid}) to close.");
            ClientEnded.Asked(pid);
            Processes.AskToClose(pid);
            if (!await WaitExit(pid, CloseWait, ct))
            {
                Step($"{shown} didn't close in {CloseWait.TotalSeconds:0} s; ending that one process (pid {pid}).", true);
                ClientEnded.Ending(pid);
                try { Processes.Kill(pid); } catch (Exception ex) { Step("Couldn't end it: " + ex.Message, true); }
                if (!await WaitExit(pid, KillWait, ct)) { ClientEnded.Forget(pid); Step($"{shown} is still running; nothing was changed.", true); return $"{shown} didn't close, so the seats weren't changed."; }
            }
            Step($"Closed {shown} (pid {pid}).");
        }
        _rt.Parity.Cabs.Closed(exe);
        for (var i = 0; i < 20 && _rt.Games.State(name).Running is not null; i++) await Delay(TimeSpan.FromMilliseconds(250), ct);
        if (_rt.Games.State(name).Running is { } still) { Step("Not changed: " + still + ".", true); return "Not changed: " + still + "."; }
        return null;
    }

    /// <summary>[2026-11-20 item 16] "Save and restart this cab" (Controls): when the cab is closed this is a plain save. When it
    /// runs, it is closed, the change is made (backed up, as a plain save) and the cab is started again, the same steps as a
    /// seat change. Refused while a card may be in a match (a card was inserted and no result saved since), so a game is never
    /// cut off; plain Save after closing the cab still works then. <paramref name="change"/> runs after the cab has closed.</summary>
    public async Task<SeatRestartResult> SaveAndRestartAsync(string name, string what, Func<GameFolderResult> change, string from, CancellationToken ct = default)
    {
        if (!IsRunning(name))
        {
            var r = change();
            return new(r.Ok, r.Ok ? r.Message + " The cab wasn't running, so nothing was restarted." : r.Message, new[] { r.Message });
        }
        var res = await RunAsync(name, from, what, check: () => NotReady(name) ?? (_rt.MatchBusy()
            ? "a card is in play and no result has been saved since, so this cab may be in a match. Not restarted; try again when it's idle, or close it and use Save."
            : null), change, ct);
        return res.Ok ? res with { Message = $"{_rt.CabName(name)}: saved, then started again." } : res;
    }

    private async Task<SeatRestartResult> RunAsync(string name, string from, string what, Func<string?> check, Func<GameFolderResult> change, CancellationToken ct)
    {
        var steps = new List<string>();
        var shown = _rt.CabName(name);   // [2026-11-22] the same cab name as the Client window rows (with the user's saved server name)
        void Step(string s, bool warn = false) { steps.Add(s); if (warn) _rt.Log.Warn("cabs", $"{shown}: {s}"); else _rt.Log.Info("cabs", $"{shown}: {s}"); }
        if (!await _gate.WaitAsync(0, ct)) return new(false, "Another seat change is running. Wait for it to finish.", steps);
        try
        {
            if (StopStatus(_rt.Games.Find(name).Name) is { Phase: "closing" or "force-closing" }) return new(false, $"{shown} is being stopped. Wait for it to finish.", steps);
            if (check() is { } why) { Step($"Not done ({what}): {why}", true); return new(false, why, steps); }
            var e = _rt.Games.Find(name);
            var exe = CabLauncher.ExeIn(e.Path);
            Step($"Asked from {from}: {what} and restart this cab.");

            // 1. close only this cab's exact exe
            var pids = SafeFind(exe);
            if (pids.Count == 0) Step("It wasn't running.");
            foreach (var pid in pids)
            {
                Step($"Asking the cab (pid {pid}) to close.");
                ClientEnded.Asked(pid);   // the cab watcher logs this exit as ours, not as a crash
                Processes.AskToClose(pid);
                if (!await WaitExit(pid, CloseWait, ct))
                {
                    Step($"It didn't close in {CloseWait.TotalSeconds:0} s; ending that one process (pid {pid}).", true);
                    ClientEnded.Ending(pid);
                    try { Processes.Kill(pid); } catch (Exception ex) { Step("Couldn't end it: " + ex.Message, true); }
                    if (!await WaitExit(pid, KillWait, ct)) { ClientEnded.Forget(pid); Step("It is still running; nothing was changed.", true); return new(false, $"{shown} didn't close, so the seat wasn't changed.", steps); }
                }
                Step($"Closed (pid {pid}).");
            }
            _rt.Parity.Cabs.Closed(exe);
            // 2. wait until nothing from this folder runs
            for (var i = 0; i < 20 && _rt.Games.State(name).Running is not null; i++) await Delay(TimeSpan.FromMilliseconds(250), ct);
            if (_rt.Games.State(name).Running is { } still) { Step("Not changed: " + still + ".", true); return new(false, "Not changed: " + still + ".", steps); }

            // 3. back up and write the seat (same engine as Game folders: backup, read-back, undo)
            var r = change();
            Step(r.Ok ? r.Message : "Not changed: " + r.Message, !r.Ok);
            var seatNow = _rt.Games.State(name).Terminal;

            // 4. start it again from its folder (card server and LM checked first)
            if (NotReady(name) is { } nr) { Step("Not started again: " + nr, true); return new(false, (r.Ok ? $"Seat is now {seatNow}, but " : "") + "the cab wasn't started again: " + nr, steps); }
            var skipLm = _rt.Parity.SkipLm(new[] { name });
            _rt.Parity.ResetLmOffLaunchWarning();
            var started = await _rt.Parity.Cabs.StartAsync(new[] { name }, t => _rt.Parity.ReadyAsync(_rt.Parity.Settings.ExternalLm, t, delayForCabs: true, withoutLm: skipLm), TimeSpan.Zero, ct);
            foreach (var x in started) Step(x.Started ? "Started again." : x.Message, !x.Started);
            var ok = r.Ok && started.All(x => x.Started);
            return new(ok, r.Ok ? $"{shown} is on seat {seatNow}" + (started.All(x => x.Started) ? " and was started again." : ", but it didn't start again: " + string.Join(" ", started.Select(x => x.Message))) : r.Message, steps);
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
        {
            Step("Stopped: " + ex.Message, true);
            return new(false, ex.Message, steps);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// [2026-11-19] Item 27: a cab's own Stop. Closes only this folder's exact exe (never by name, never another cab's
    /// process). [2026-12-04] By default (<see cref="ForceQuit"/>) it force-stops the cab's whole tree at once. [2026-11-28]
    /// The force stop ends the cab's whole tree: Windows, the process tree; Linux, its descendants and its own Wine prefix's
    /// processes (wineserver, Proton's launcher), only that cab's. With ForceQuit off, it asks the program to close first,
    /// then force-stops after a short wait; pressing Stop again while it is still closing force-stops it at once.
    /// [2026-11-20] Per cab: stopping one cab no longer waits for another cab's stop (there used to be one lock for every
    /// stop and seat change, so the second Stop was refused until the first cab had closed). Refused only while that same
    /// cab is already stopping, while its seat is being changed, or during a card import.
    /// </summary>
    public async Task<SeatRestartResult> StopAsync(string name, string from, CancellationToken ct = default)
    {
        var steps = new List<string>();
        var shown = _rt.CabName(name);
        void Step(string s, bool warn = false) { lock (steps) steps.Add(s); if (warn) _rt.Log.Warn("cabs", $"{shown}: {s}"); else _rt.Log.Info("cabs", $"{shown}: {s}"); }
        GameFolderEntry e;
        try { e = _rt.Games.Find(name); }
        catch (GameFolderException ex) { return new(false, ex.Message, steps); }
        name = e.Name;
        if (_rt.Importing) return new(false, "Not now: cards are being imported. Stop the cab when the import is done.", steps);
        if (Busy) return new(false, "A seat change is running. Wait for it to finish.", steps);
        var now = DateTimeOffset.Now;
        var forceQuit = ForceQuit;
        var mine = forceQuit
            ? new StopState("force-closing", "Force stop: ending it now…", now)
            : new StopState("closing", "Asking it to close…", now);
        // one stop per cab: a second Stop of the same cab is refused, other cabs are not affected
        while (true)
        {
            if (_stops.TryGetValue(name, out var cur))
            {
                if (cur.Phase is "force-closing") return new(false, $"{shown} is already being force-stopped.", steps);
                if (cur.Phase is "closing")
                {
                    // [2026-11-28] second press: don't wait out the close timeout, end the cab now
                    if (_force.TryGetValue(name, out var f)) { try { f.Cancel(); } catch (ObjectDisposedException) { } }
                    Step($"Stop pressed again from {from}: force-stopping now.", true);
                    return new(true, $"Force-stopping {shown} now.", steps);
                }
                if (_stops.TryUpdate(name, mine, cur)) break;
            }
            else if (_stops.TryAdd(name, mine)) break;
        }
        void Phase(string phase, string detail) => _stops[name] = new StopState(phase, detail, DateTimeOffset.Now);
        using var forceNow = new CancellationTokenSource();
        _force[name] = forceNow;
        try
        {
            var exe = CabLauncher.ExeIn(e.Path);
            var pids = SafeFind(exe);
            Step($"Asked from {from}: stop this cab.");
            if (pids.Count == 0) { Step("It wasn't running."); _rt.Parity.Cabs.Closed(exe); _rt.Parity.CabClosed(e.Path); Phase("stopped", "It wasn't running."); return new(true, $"{shown} wasn't running.", steps); }
            var results = await Task.WhenAll(pids.Select(async pid =>
            {
                if (!forceQuit)
                {
                    Step($"Asking the cab (pid {pid}) to close.");
                    ClientEnded.Asked(pid);
                    try { Processes.AskToClose(pid); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    bool closed;
                    using (var link = CancellationTokenSource.CreateLinkedTokenSource(ct, forceNow.Token))
                    {
                        try { closed = await WaitExit(pid, StopCloseWait, link.Token); }
                        catch (OperationCanceledException) when (forceNow.IsCancellationRequested && !ct.IsCancellationRequested) { closed = Processes.HasExited(pid); }
                    }
                    if (closed) { Step($"Closed (pid {pid})."); return true; }
                    Phase("force-closing", forceNow.IsCancellationRequested ? "Force stop: ending it now…" : $"Didn't close in {StopCloseWait.TotalSeconds:0} s; ending it…");
                    Step(forceNow.IsCancellationRequested ? $"Force stop: ending the cab and everything it started (pid {pid})." : $"It didn't close in {StopCloseWait.TotalSeconds:0} s; ending the cab and everything it started (pid {pid}).", true);
                }
                else
                {
                    Step($"Force stop: ending the cab and everything it started (pid {pid}).");
                }
                ClientEnded.Ending(pid);
                try
                {
                    var ended = Processes.KillTree(KillTargetFor(e, pid));
                    Step($"Ended {ended.Count} process(es) of this cab.");
                }
                catch (Exception ex) { Step("Couldn't end it: " + ex.Message, true); }
                if (await WaitExit(pid, KillWait, ct)) { Step($"Ended (pid {pid})."); return true; }
                ClientEnded.Forget(pid);
                Step("It is still running.", true);
                return false;
            }));
            if (results.Any(ok => !ok)) { Phase("failed", "It didn't close."); return new(false, $"{shown} didn't close.", steps); }
            _rt.Parity.Cabs.Closed(exe);
            _rt.Parity.CabClosed(e.Path);
            Phase("stopped", "Stopped.");
            return new(true, $"{shown} stopped.", steps);
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Step("Stopped: " + ex.Message, true);
            Phase("failed", ex.Message);
            return new(false, ex.Message, steps);
        }
        finally { _force.TryRemove(name, out _); }
    }

    /// <summary>[2026-11-28] What a force stop of this cab may end: its pid, and on Linux only its own Wine prefix (not shared with another running cab).</summary>
    public CabKillTarget KillTargetFor(GameFolderEntry e, int pid)
    {
        if (OperatingSystem.IsWindows()) return new CabKillTarget(pid);
        IReadOnlyList<CabLaunchProfile> profiles;
        try { profiles = _rt.Parity.Cabs.Profiles(); } catch (GameFolderException) { profiles = Array.Empty<CabLaunchProfile>(); }
        var linux = profiles.FirstOrDefault(p => p.Name == e.Name)?.Linux;
        var prefix = CabKill.WinePrefix(e.Path, linux);
        var shared = false;
        foreach (var other in _rt.Games.List())
        {
            if (string.Equals(other.Id, e.Id, StringComparison.Ordinal)) continue;
            var o = profiles.FirstOrDefault(p => p.Name == other.Name)?.Linux;
            if (CabKill.WinePrefix(other.Path, o) == prefix && IsRunning(other.Id)) { shared = true; break; }
        }
        return new CabKillTarget(pid, prefix, CabKill.WineServer(linux), shared);
    }

    /// <summary>This folder's own cab exe has a process right now (exact path).</summary>
    public bool IsRunning(string name) => SafeFind(CabLauncher.ExeIn(_rt.Games.Find(name).Path)).Count > 0;

    private IReadOnlyList<int> SafeFind(string exe) { try { return Processes.Find(exe); } catch { return Array.Empty<int>(); } }

    private async Task<bool> WaitExit(int pid, TimeSpan max, CancellationToken ct)
    {
        var until = DateTime.UtcNow + max;
        while (true)
        {
            if (Processes.HasExited(pid)) return true;
            if (DateTime.UtcNow >= until) return false;
            await Delay(TimeSpan.FromMilliseconds(200), ct);
        }
    }
}
