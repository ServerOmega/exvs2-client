using System.Globalization;
using Exvs2.CardServer.Protocol.Game;
using Microsoft.Extensions.Logging;

namespace Exvs2.CardServer.Core.Game;

/// <summary>Bounded, process-local observations; never a verdict about a player's continue/menu choice.</summary>
internal sealed class PostMatchDiagnostics
{
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    internal const int MaxCabs = 32;
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private readonly object _gate = new();
    private readonly Dictionary<string, Cab> _cabs = new(StringComparer.Ordinal);
    private int _nextCab;

    private sealed class Cab(int number, DateTimeOffset now)
    {
        public readonly int Number = number;
        public DateTimeOffset Seen = now;
        public int Boot, Session, Episode;
        public string? SessionToken;
        public uint? Room;
        public DateTimeOffset ResultAt;
        public readonly HashSet<string> Events = new(StringComparer.Ordinal);
        public readonly Queue<(uint Room, ulong Played)> RecentResults = new();
    }

    internal void Observe(Request request, Response response, string pcb, DateTimeOffset now, ILogger log)
    {
        // Exact request identity stays in bounded memory; never join cabinets using a shortened log hash.
        if (string.IsNullOrWhiteSpace(pcb) || pcb.Length > 128) return;
        var transition = request.Type switch
        {
            MethodType.MthdRegisterPcb when request.RegisterPcb is { HasPcbType: true, PcbType: PcbType.PcbCabinet } => "cabinet-register",
            MethodType.MthdPreLoadCard => "card-preload",
            MethodType.MthdLoadCard => "card-load",
            MethodType.MthdSaveCharge => "charge",
            MethodType.MthdSavePracticeResult => "practice-result",
            MethodType.MthdCheckCommunication => "communication-check",
            MethodType.MthdSaveVsmOnResult => "online-result",
            _ => null,
        };
        if (transition is null) return;
        lock (_gate)
        {
            foreach (var old in _cabs.Where(p => now - p.Value.Seen > Window).Select(p => p.Key).ToList())
                _cabs.Remove(old);
            if (!_cabs.TryGetValue(pcb, out var cab))
            {
                if (_cabs.Count >= MaxCabs) return;
                _cabs[pcb] = cab = new(++_nextCab, now);
            }
            cab.Seen = now;
            if (response.Error == Error.Success && transition == "cabinet-register")
            {
                cab.Boot++;
                cab.SessionToken = null;
            }
            if (response.Error == Error.Success && response.PreLoadCard is { SessionId.Length: > 0 } preload &&
                preload.SessionId != cab.SessionToken)
            {
                cab.Session++;
                cab.SessionToken = preload.SessionId;
            }

            var save = request.SaveVsmOnResult;
            var result = transition == "online-result" ? save?.Result : null;
            if (transition == "online-result")
            {
                if (response.Error != Error.Success || result is null || !result.HasRoomId ||
                    result.RoomId == 0 || GameService.IsWaitingPracticeRoom(result.RoomId)) return;
                var key = (result.RoomId, result.PlayedAt);
                if (cab.RecentResults.Contains(key)) return;
                cab.RecentResults.Enqueue(key);
                if (cab.RecentResults.Count > 32) cab.RecentResults.Dequeue();
                cab.Room = result.RoomId;
                cab.ResultAt = now;
                cab.Episode++;
                cab.Events.Clear();
            }
            if (cab.Room is null || now < cab.ResultAt || now - cab.ResultAt > Window) return;
            // Repeated polls/retries are not a trace. Distinguish an error from a later successful transition.
            var found = transition == "communication-check" && request.CheckCommunication is { HasFoundPlayerFlag: true } check ? (bool?)check.FoundPlayerFlag : null;
            if (cab.Events.Count >= 16 || !cab.Events.Add($"{transition}:{response.Error}:{found}:{cab.Boot}:{cab.Session}")) return;
            log.LogInformation(
                "Post-match observation v1 (handled request, not button choice or receipt): run={DiagnosticRun} cab={DiagnosticCab} boot={DiagnosticBoot} session={DiagnosticSession} episode={DiagnosticEpisode} receivedUtc={ReceivedUtc} room={RoomId} afterResultMs={AfterResultMs} transition={Transition} responseError={ResponseError} bodyPresent={BodyPresent} mode={MatchingMode} win={Win} shuffle={Shuffle} consecutiveWin={ConsecutiveWin} tagTeamPresent={TagTeamPresent} partnerPresent={PartnerPresent} partnerCpuFlag={PartnerCpuFlag} instantTeam={InstantTeam} partnerRecruit={PartnerRecruit} foundPlayer={FoundPlayer} communicationPeers={CommunicationPeers} chargeItems={ChargeItems}",
                _run, cab.Number, cab.Boot, cab.Session, cab.Episode, now.ToString("O", CultureInfo.InvariantCulture),
                cab.Room, (long)(now - cab.ResultAt).TotalMilliseconds, transition, response.Error.ToString(),
                BodyPresent(request), result is { HasOnlineMatchingMode: true } ? (int?)result.OnlineMatchingMode : null,
                result is { HasWinFlag: true } ? (bool?)result.WinFlag : null,
                result is not null && save is { HasShuffleFlag: true } ? (bool?)save.ShuffleFlag : null,
                result is { HasConsecutiveWin: true } ? (uint?)result.ConsecutiveWin : null,
                result is null ? null : (bool?)result.HasTagTeamId, result is null ? null : (bool?)(result.Partner is not null),
                result?.Partner is { HasCpuFlag: true } partner ? (uint?)partner.CpuFlag : null,
                result is { HasInstantTeamFlag: true } ? (bool?)result.InstantTeamFlag : null,
                result is { HasPartnerRecruitFlag: true } ? (bool?)result.PartnerRecruitFlag : null,
                found, request.CheckCommunication?.Players.Count, request.SaveCharge?.ChargeData.Count);
        }
    }

    private static bool BodyPresent(Request request) => request.Type switch
    {
        MethodType.MthdRegisterPcb => request.RegisterPcb is not null,
        MethodType.MthdPreLoadCard => request.PreLoadCard is not null,
        MethodType.MthdLoadCard => request.LoadCard is not null,
        MethodType.MthdSaveCharge => request.SaveCharge is not null,
        MethodType.MthdSavePracticeResult => request.SavePracticeResult is not null,
        MethodType.MthdCheckCommunication => request.CheckCommunication is not null,
        MethodType.MthdSaveVsmOnResult => request.SaveVsmOnResult is not null,
        _ => false,
    };
}
