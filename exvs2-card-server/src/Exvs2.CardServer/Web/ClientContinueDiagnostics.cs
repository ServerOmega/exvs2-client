using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

internal sealed class ClientContinueDiagnostics(ClientRuntime rt)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Watch> _watches = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private int _cab;
    private sealed class Watch(int cab, long resultId, uint room, DateTimeOffset at, long offset)
    {
        public readonly int Cab = cab;
        public readonly long ResultId = resultId;
        public readonly uint Room = room;
        public readonly DateTimeOffset At = at;
        public long Offset = offset;
        public int Count;
        public readonly HashSet<string> Warned = new();
    }

    internal void ResultSaved(long cardId)
    {
        if (!rt.Settings.ContinueHookDiagnostics || rt.Server?.Context is not { } ctx) return;
        var row = new MatchNetStore(ctx.Db).Latest(cardId, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60);
        if (row is null || row.Report.RoomId == 0 || row.Report.Shuffle || row.Report.Partner is not { Cpu: false }) return;
        foreach (var folder in rt.Games.List().Where(f => rt.Parity.CardsInFolder(f.Path).Contains(cardId)))
        {
            var path = Path.Combine(folder.Path, "xinput-hook.log");
            var ini = Path.Combine(folder.Path, "xinput-hook.ini");
            var doc = IniText.Parse(File.Exists(ini) ? File.ReadAllBytes(ini) : Array.Empty<byte>());
            var availability = doc.Get("hook", "Log") == "0" ? "hook-log-off" :
                doc.Get("hook", "RelayFallback") == "0" ? "relay-fallback-off" :
                doc.Get("hook", "LivePing") == "0" ? "network-hooks-not-enabled" :
                "requires-hook-startup-byte-plan-and-network-attachment";
            lock (_gate)
            {
                if (_watches.TryGetValue(folder.Path, out var old) && old.ResultId == row.ResultId) continue;
                if (_watches.Count >= 8 && !_watches.ContainsKey(folder.Path)) continue;
                var watch = new Watch(old?.Cab ?? ++_cab, row.ResultId, row.Report.RoomId, DateTimeOffset.UtcNow, File.Exists(path) ? new FileInfo(path).Length : 0);
                _watches[folder.Path] = watch;
                rt.Log.Info("continue-diagnostic", $"Hook continuation v1: run={_run} cab={watch.Cab} room={watch.Room} resultObservedUtc={watch.At:O} availability={availability}; source=existing-hook-log; resultPartnerHuman={!row.Report.Partner.Cpu}; resultShuffle={row.Report.Shuffle}; no button/partner-loss inference");
            }
        }
    }

    internal void Poll()
    {
        lock (_gate)
        {
            if (!rt.Settings.ContinueHookDiagnostics) { _watches.Clear(); return; }
            foreach (var (folder, watch) in _watches.ToArray())
            {
                if (DateTimeOffset.UtcNow - watch.At > TimeSpan.FromMinutes(3) || watch.Count >= 32)
                {
                    _watches.Remove(folder);
                    if (watch.Count == 0 || watch.Count >= 32)
                        rt.Log.Info("continue-diagnostic", $"Hook continuation v1: run={_run} cab={watch.Cab} room={watch.Room} coverage={(watch.Count == 0 ? "no-matching-observations" : "event-cap-reached")}");
                    continue;
                }
                try
                {
                    var path = Path.Combine(folder, "xinput-hook.log");
                    if (!File.Exists(path)) continue;
                    var result = ContinueHookLog.Read(path, watch.Offset, TimeZoneInfo.Local, watch.At);
                    watch.Offset = result.Offset;
                    if ((result.Reset || result.Truncated) && watch.Warned.Add(result.Reset ? "log-reset" : "tail-truncated"))
                        rt.Log.Warn("continue-diagnostic", $"Hook continuation v1: run={_run} cab={watch.Cab} room={watch.Room} coverage={(result.Reset ? "log-reset" : "tail-truncated")}");
                    foreach (var observation in result.Observations.Take(32 - watch.Count))
                    {
                        watch.Count++;
                        rt.Log.Info("continue-diagnostic", $"Hook continuation v1: run={_run} cab={watch.Cab} room={watch.Room} hookUtc={observation.At:O} afterResultMs={(long)(observation.At - watch.At).TotalMilliseconds} transition={observation.Transition}; source=hook-log; not button choice or proven partner loss");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    _watches.Remove(folder);
                    rt.Log.Warn("continue-diagnostic", $"Hook continuation v1: run={_run} cab={watch.Cab} room={watch.Room} coverage=unreadable-log");
                }
            }
        }
    }
}
