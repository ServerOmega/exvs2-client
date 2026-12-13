using System.Collections.Concurrent;
using Exvs2.CardServer.Local.Update;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-13] An out-of-date Client plays offline (see <see cref="OutdatedClient"/>). This holds the live verdict (from the update check and
/// from a matchmaker's "client_outdated" word) and which game folders booted offline because of it. A cab that is already running keeps the
/// connection it booted with (a match is never cut off); the next cab start is offline. Updating clears it: the new version starts
/// with no memory of a matchmaker's word. Logs one plain line each time online play turns off or on again; never a path or an address.
/// </summary>
public sealed class ClientOutdatedGate
{
    readonly Func<UpdateStatus?> _status;
    readonly Func<AppVersion> _current;
    readonly Func<bool> _updatesOff;
    readonly Action<string>? _info;
    readonly bool _developerBuild;
    readonly ConcurrentDictionary<string, byte> _held = new(StringComparer.OrdinalIgnoreCase);
    readonly object _lock = new();
    volatile bool _serverSaid;
    OutdatedState _last = OutdatedState.None;

    public ClientOutdatedGate(Func<UpdateStatus?> status, Func<AppVersion> current, Func<bool> updatesOff, bool developerBuild, Action<string>? info = null)
    {
        _status = status; _current = current; _updatesOff = updatesOff; _developerBuild = developerBuild; _info = info;
    }

    /// <summary>The verdict now. Never throws.</summary>
    public OutdatedState State()
    {
        OutdatedState s;
        try { s = OutdatedClient.Compute(_status(), _current(), _updatesOff(), _developerBuild, _serverSaid); }
        catch (Exception) { s = _serverSaid ? new(true, OutdatedWhy.ServerSaid, null) : OutdatedState.None; }
        lock (_lock)
        {
            if (s.Active != _last.Active || (s.Active && s.Version != _last.Version))
            {
                try { _info?.Invoke(s.Active ? OutdatedClient.LogLine(s) : "This Client is up to date again, so online play is back on for the next cab start."); } catch (Exception) { }
            }
            _last = s;
        }
        return s;
    }

    public bool Active => State().Active;

    /// <summary>A matchmaker's presence reply said <c>updateNeeded: client_outdated</c>. Kept until the Client restarts (an update restarts it).</summary>
    public void NoteServerSaid()
    {
        _serverSaid = true;
        State();
    }

    /// <summary>A cab registers (RegisterPcb). True = it gets no online matchmaker this boot. The folder (when it is one of this Client's) is
    /// remembered while the verdict holds; a later boot that is not cut off forgets it.</summary>
    public bool CutBoot(string? folderPath)
    {
        var on = Active;
        if (!string.IsNullOrEmpty(folderPath))
        {
            if (on) _held[folderPath] = 0; else _held.TryRemove(folderPath, out _);
        }
        return on;
    }

    /// <summary>True when this game folder's running cab booted offline because the Client is out of date.</summary>
    public bool Holds(string folderPath) => _held.ContainsKey(folderPath);

    /// <summary>The one line for a cab row when its cab plays offline because the Client is out of date; else null.</summary>
    public string? RowLine() => Active ? OutdatedClient.Line : null;
}
