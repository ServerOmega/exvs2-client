using System.Net;
using System.Security.Cryptography;
using System.Text;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] Replays page: per-row download (read-only, operator by default) and copy into another folder (preview, backup, refused while that cab runs). Synthetic replays.</summary>
public class ReplayDownloadTests
{
    private sealed class Procs : ICabProcessControl
    {
        public string? RunningExe;
        public IReadOnlyList<int> Find(string exePath) => RunningExe is { } r && ExactExeRunningCheck.SameExe(r, exePath) ? new[] { 42 } : Array.Empty<int>();
        public bool AskToClose(int pid) => true;
        public bool HasExited(int pid) => true;
        public void Kill(int pid) { }
    }

    private const string File1 = "20261025_085524_00000000.bin";

    private static async Task<(TestClient C, string A, string B, string StoreA, string StoreB)> Setup()
    {
        var c = await TestClient.Start();
        var a = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        var b = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29_P2");
        var sa = Path.Combine(a, "29", "replay_store"); Directory.CreateDirectory(sa);
        var sb = Path.Combine(b, "29", "replay_store"); Directory.CreateDirectory(sb);
        File.WriteAllBytes(Path.Combine(sa, File1), ParityFixtures.Svd1(ParityFixtures.Battle(".data.", new[] { "PILOT-A" }, 0)));
        File.WriteAllBytes(Path.Combine(sb, "replay_list.json"), ParityFixtures.Svd1(new Dictionary<string, object>()));
        await c.Post("api/op/games/add", new { path = a, name = "V29" });
        await c.Post("api/op/games/add", new { path = b, name = "V29P2" });
        return (c, a, b, sa, sb);
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public async Task Download_gives_the_exact_bytes_and_changes_nothing()
    {
        var (c, _, _, sa, _) = await Setup();
        await using var _c = c;
        var before = Hash(Path.Combine(sa, File1));
        var r = await c.Http.GetAsync($"api/replays/download?folder=V29&file={File1}");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(File1, r.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Equal(before, Convert.ToHexString(SHA256.HashData(await r.Content.ReadAsByteArrayAsync())));
        Assert.Equal(before, Hash(Path.Combine(sa, File1)));
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("api/replays/download?folder=V29&file=../../cardserver.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("api/replays/download?folder=V29&file=20990101_000000_00000000.bin")).StatusCode);
    }

    [Fact]
    public async Task Copy_previews_then_copies_with_backup_and_never_edits_the_list()
    {
        var (c, _, b, sa, sb) = await Setup();
        await using var _c = c;
        var listHash = Hash(Path.Combine(sb, "replay_list.json"));
        var pv = await c.Post("api/op/replays/copy", new { from = "V29", to = "V29P2", file = File1 });
        Assert.True(pv["preview"]!.GetValue<bool>());
        Assert.False(File.Exists(Path.Combine(sb, File1)));                // preview writes nothing

        var procs = new Procs { RunningExe = CabLauncher.ExeIn(b) };
        c.Rt.SeatChange.Processes = procs;
        var busy = await c.PostRaw("api/op/replays/copy", new { from = "V29", to = "V29P2", file = File1, apply = true });
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        Assert.False(File.Exists(Path.Combine(sb, File1)));

        procs.RunningExe = null;
        var done = await c.Post("api/op/replays/copy", new { from = "V29", to = "V29P2", file = File1, apply = true });
        Assert.True(done["copied"]!.GetValue<bool>());
        Assert.Equal(Hash(Path.Combine(sa, File1)), Hash(Path.Combine(sb, File1)));
        Assert.Equal(listHash, Hash(Path.Combine(sb, "replay_list.json")));   // list untouched
        var backup = Assert.Single(Directory.GetDirectories(Path.Combine(c.Data, "replay-backups")));
        Assert.True(File.Exists(Path.Combine(backup, "replay_list.json")));

        var again = await c.Post("api/op/replays/copy", new { from = "V29", to = "V29P2", file = File1, apply = true });
        Assert.False(again["copied"]!.GetValue<bool>());                    // same file: nothing to do
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/op/replays/copy", new { from = "V29", to = "V29", file = File1 })).StatusCode);
    }

    [Fact]
    public async Task Card_owners_need_the_setting_and_page_has_the_buttons()
    {
        var (c, _, _, _, _) = await Setup();
        await using var _c = c;
        Assert.False(c.Rt.Settings.ReplayDownloadsForOwners);
        var js = Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("parity.js")!);
        Assert.Contains("/api/replays/download?", js);
        Assert.Contains("/api/op/replays/copy", js);
    }

    [Fact]
    public async Task Card_owners_only_get_replays_linked_to_their_own_card()
    {
        // [2026-11-24 security audit L10] an owner (not the operator) may download a replay only when Replays links it
        // to their card; with no linked match result (or no such file) it is refused
        var (c, _, _, _, _) = await Setup();
        await using var _c = c;
        var f = c.Rt.Games.Find("V29");
        Assert.False(Exvs2.CardServer.Web.ClientParity.OwnerMayDownload(c.Rt.Server!.Context, f, File1, 1));
        Assert.False(Exvs2.CardServer.Web.ClientParity.OwnerMayDownload(c.Rt.Server!.Context, f, "20990101_000000_00000000.bin", 1));
    }
}
