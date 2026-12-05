using System.Text.Json;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Docs screenshots only: EXVS2_ROOM_PORTRAIT_SHOTS=&lt;folder&gt; starts a Client with invented names
/// (Amuro, Char, Sayla, Kamille). Optional EXVS2_ROOM_PORTRAIT_IMAGES=&lt;folder&gt; is an image-source
/// root (images/ + data/). Without it, the pages show name-tile placeholders. Writes url.txt and
/// login.json (fake card codes) and waits for &lt;folder&gt;/done. Does nothing in normal test runs.
/// </summary>
public sealed class RoomPortraitsScreenshotHarness
{
    private const uint Room = 3396861957;
    private static readonly string[] Serials = { "SERIAL-AAAA-0001", "SERIAL-BBBB-0002", "SERIAL-CCCC-0003", "SERIAL-DDDD-0004" };

    [Fact]
    public async Task Serve_FakeRoom_ForPortraitScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_ROOM_PORTRAIT_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);

        var img = Environment.GetEnvironmentVariable("EXVS2_ROOM_PORTRAIT_IMAGES");
        await using var c = await TestClient.Start(dir =>
        {
            File.WriteAllText(Path.Combine(dir, "data", "tag.secret"), "screenshot-demo-secret");
        });
        c.Rt.Settings.SetupComplete = true;
        c.Rt.Settings.Name = "Sample Arcade";
        if (!string.IsNullOrWhiteSpace(img)) c.Rt.Settings.ImageFolder = img;
        // Hook traces so the post-match Delay column shows Adaptive (min–max, avg), not "fixed".
        async Task AddCab(string folderName, string serial, string report)
        {
            var path = BindsFixtures.Folder(Path.Combine(c.Dir, "Games"), folderName, snow: false);
            File.WriteAllText(Path.Combine(path, "config.ini"), BindsFixtures.ConfigIni.Replace("serial=FAKE", "serial=" + serial, StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(path, HookDllSettings.IniName), "[hook]\r\nDynamicInputDelay=1\r\nMaxInputDelay=12\r\n");
            File.WriteAllText(Path.Combine(path, HookDelayStats.TraceFileName), report);
            await c.Post("api/op/games/add", new { path, name = folderName, devMenu = "0", hook = "0" });
        }
        await AddCab("EXVS2IB_V29", Serials[0],
            "12:10:00.000 PAD +1 caller=+0x1 delay(before)=4 peers=4 exceed=1 freeze=0\n" +
            "12:10:05.000 PAD +1 caller=+0x1 delay(before)=6 peers=4 exceed=2 freeze=0\n" +
            "12:13:00.000 REPORT SaveResult=1 pad_input_delay=4 delay_src_flag=0 stalls=10 stall_frames=20 | controller start=4 last=11 cap=12\n");
        await AddCab("EXVS2IB_V29_P2", Serials[1],
            "12:10:00.000 PAD +1 caller=+0x1 delay(before)=5 peers=4 exceed=1 freeze=0\n" +
            "12:10:05.000 PAD +1 caller=+0x1 delay(before)=8 peers=4 exceed=2 freeze=0\n" +
            "12:13:00.000 REPORT SaveResult=1 pad_input_delay=5 delay_src_flag=0 stalls=10 stall_frames=20 | controller start=5 last=10 cap=12\n");


        var amuro = await CurrentRoomTests.MakeCard(c, 701, "Amuro");
        var chr = await CurrentRoomTests.MakeCard(c, 702, "Char");
        var now = DateTimeOffset.UtcNow;
        var played = (ulong)now.AddMinutes(-3).ToUnixTimeSeconds();
        var at = DateTimeOffset.FromUnixTimeSeconds((long)played);
        var peers = new[]
        {
            (Serials[0], 18u, 24u, 0f), (Serials[1], 22u, 28u, 0f),
            (Serials[2], 48u, 62u, 0f), (Serials[3], 80u, 140u, 0.01f),
        };
        var ctx = c.Rt.Server!.Context;
        ctx.Cards.RecordResult(amuro.Id, amuro.Uid, "vsm-on",
            CurrentRoomTests.Payload(amuro.Pilot, chr.Pilot, 9001, 9002, 1, true, Serials[0], peers, played: played, room: Room,
                battle: CurrentRoomTests.Winner, partnerSuit: 8, foeSuit1: 20, foeSuit2: 50),
            at, 2, true, "Sample Arcade", apply: null);
        ctx.Cards.RecordResult(chr.Id, chr.Uid, "vsm-on",
            CurrentRoomTests.Payload(chr.Pilot, amuro.Pilot, 9001, 9002, 8, true, Serials[1], peers, inputDelay: 5, played: played, room: Room,
                partnerSuit: 1, foeSuit1: 20, foeSuit2: 50),
            at, 2, true, "Sample Arcade", apply: null);

        var snap = new RoomSnap(Room, "free", false, "Sample Arcade", 4, new[]
        {
            new RoomSeat(1, true, false, "self", "Sample Arcade", "Amuro", false, "NA", 5, "wired", "stable", 1, 2, 3, SeatKeys.Pilot(Room, amuro.Pilot), SeatKeys.Serial(Room, Serials[0])),
            new RoomSeat(1, false, false, "self", "Sample Arcade", "Char", false, "NA", 5, "wired", "stable", 8, 2, 3, SeatKeys.Pilot(Room, chr.Pilot), SeatKeys.Serial(Room, Serials[1])),
            new RoomSeat(2, false, false, "peer", "Server B", "Sayla", false, "EU", 4, "wired", "stable", 20, 0, 0, SeatKeys.Pilot(Room, 9001), SeatKeys.Serial(Room, Serials[2])),
            new RoomSeat(2, false, false, "peer", "Server B", "Kamille", false, "EU", 3, "wifi", "unstable", 50, 0, 0, SeatKeys.Pilot(Room, 9002), SeatKeys.Serial(Room, Serials[3])),
        });
        c.Rt.Parity.Room.Apply(amuro.Id, RoomAnswer.InRoom, snap, at);
        c.Rt.Parity.Room.Apply(chr.Id, RoomAnswer.InRoom, snap, at);
        c.Rt.Parity.Room.Apply(amuro.Id, RoomAnswer.NotInRoom, null, now);
        c.Rt.Parity.Room.Apply(chr.Id, RoomAnswer.NotInRoom, null, now);

        var login = FakeCard.Make(701);
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        File.WriteAllText(Path.Combine(outDir, "login.json"), JsonSerializer.Serialize(new { accessCode = login.AccessCode, chipId = login.ChipId }));
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 9000 && !File.Exists(done); i++) await Task.Delay(100);
    }
}
