using System.Text;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Docs screenshots only: EXVS2_HISTORY_SHOTS=&lt;folder&gt; starts a Client with invented players (Amuro, Char, Sayla,
/// Kamille, Lalah, Bright), a few online matches (names from cards here, from the remembered room view, CPU seats and
/// one unnamed seat) and synthetic replays, writes url.txt and waits for &lt;folder&gt;/done. No game data. Does nothing in
/// normal test runs.
/// </summary>
public sealed class HistoryScreenshotHarness
{
    [Fact]
    public async Task Serve_FakeHistory_ForScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_HISTORY_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        c.Rt.Settings.Name = "Sample Arcade";
        var ctx = c.Rt.Server!.Context;
        var amuro = await CurrentRoomTests.MakeCard(c, 731, "Amuro");
        var chr = await CurrentRoomTests.MakeCard(c, 732, "Char");
        var none = Array.Empty<(string, uint, uint, float)>();
        var now = DateTimeOffset.UtcNow;
        var n = 0;
        void Match(uint room, uint partner, uint foe1, uint foe2, bool win, int minutesAgo, uint suit, (string Name, uint Pilot, bool Cpu)[] seats, bool cpuFoe2 = false, bool net = true,
            OnlineMatchingMode mode = OnlineMatchingMode.OmmFree)
        {
            var played = (ulong)now.AddMinutes(-minutesAgo).ToUnixTimeSeconds();
            var at = DateTimeOffset.FromUnixTimeSeconds((long)played);
            var payload = CurrentRoomTests.Payload(amuro.Pilot, partner, foe1, foe2, suit, win, "S-" + (++n), none, withNet: net, room: room, played: played,
                battle: r =>
                {
                    r.OnlineMatchingMode = mode; r.StageId = 3 + (uint)n; r.ResultScore = 21000 + 1300 * (uint)n; r.VsElapsedTime = 150 + 17 * (uint)n;
                    r.GivenDamage = 900 + 110 * (uint)n; r.TakenDamage = 700 + 60 * (uint)n; r.BurstType = (uint)(n % 3); r.DownedNum = (uint)(n % 3);
                    if (cpuFoe2) r.Foes[1].CpuFlag = 1;
                    r.Foes[0].DownNum = win ? 2u : 0u;
                });
            ctx.Cards.RecordResult(amuro.Id, amuro.Uid, "vsm-on", payload, at, 2, win, "Server A", apply: null);
            if (seats.Length > 0)
                c.Rt.Parity.Room.Snapshots.Note(new RoomSnap(room, "free", false, "Server A", 4, seats.Select(s =>
                    new RoomSeat(2, false, s.Cpu, "peer", "Server A", s.Name, false, "NA", 4, "wired", "stable", 0, 0, 0, SeatKeys.Pilot(room, s.Pilot), null)).ToArray()), at);
        }
        Match(41001, chr.Pilot, 9001, 9002, true, 12, 1001, new[] { ("Sayla", 9001u, false), ("Kamille", 9002u, false) });
        Match(41002, 9003, 9004, 9005, false, 40, 1002, new[] { ("Lalah", 9003u, false), ("Bright", 9004u, false) }, cpuFoe2: true, mode: OnlineMatchingMode.OmmClass);
        Match(41003, chr.Pilot, 9001, 9004, true, 95, 1001, new[] { ("Sayla", 9001u, false), ("Bright", 9004u, false) }, net: false);
        Match(41004, chr.Pilot, 7001, 7002, false, 180, 1003, Array.Empty<(string, uint, bool)>(), net: false);   // nobody named the foes
        Match(41005, 9002, 9003, 9001, true, 60 * 26, 1002, new[] { ("Kamille", 9002u, false), ("Lalah", 9003u, false), ("Sayla", 9001u, false) }, mode: OnlineMatchingMode.OmmClass);

        // Synthetic replays (fake names, no game data)
        var root = Path.Combine(c.Dir, "Games");
        var folder = ParityFixtures.GameFolder(root, "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path = folder, name = "EXVS2IB_V29" });
        var store = Path.Combine(folder, "29", "replay_store");
        Directory.CreateDirectory(store);
        var games = new[]
        {
            ("20261122_231800", 1795418280u, new[] { "Amuro", "Char", "Sayla", "CPU" }, 1),
            ("20261122_225500", 1795416900u, new[] { "Amuro", "Kamille", "Lalah", "Bright" }, 0),
            ("20261121_201000", 1795320600u, new[] { "Char", "Sayla", "Kamille", "CPU" }, 1),
        };
        var list = new Dictionary<string, object> { [".list.m_FileList.size"] = ParityFixtures.V(2, games.Length) };
        for (var i = 0; i < games.Length; i++)
        {
            var (stamp, t, names, win) = games[i];
            var p = $".list.m_FileList.[{i}].";
            foreach (var kv in ParityFixtures.Battle(p, names, win)) list[kv.Key] = kv.Value;
            list[p + "m_FileName"] = ParityFixtures.V(7, Convert.ToBase64String(Encoding.ASCII.GetBytes($"./29/replay_store/{stamp}_00000000.bin")));
            list[p + "m_SaveTimePosixUTC"] = ParityFixtures.V(4, new[] { t, 0u });
            File.WriteAllBytes(Path.Combine(store, $"{stamp}_00000000.bin"), ParityFixtures.Svd1(ParityFixtures.Battle(".data.", names, win)));
        }
        File.WriteAllBytes(Path.Combine(store, "replay_list.json"), ParityFixtures.Svd1(list));

        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl + "\n" + amuro.Id);
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 3000 && !File.Exists(done); i++) await Task.Delay(100);
    }
}
