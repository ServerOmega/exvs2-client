using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Local.Update;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-02] Update notification + safeguards, allowed-hooks list, hook-only update, version compatibility. Synthetic data, throwaway keys.</summary>
public class UpdateFlowTests
{
    static readonly string Sha1 = new('a', 64), Sha2 = new('b', 64), Sha3 = new('c', 64);

    sealed class Tmp : IDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "exvs2-flow-" + Guid.NewGuid().ToString("N"));
        public string Data => Path.Combine(Root, "data");
        public string Hook => Path.Combine(Root, "hook");
        public Tmp() { Directory.CreateDirectory(Data); Directory.CreateDirectory(Hook); }
        public void Dispose() { try { Directory.Delete(Root, true); } catch { } }
    }

    static (byte[] Json, string Sig) Signed(object doc, string? key = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc);
        return (bytes, UpdateSignature.Sign(bytes, key ?? FakeRelease.Key.Private));
    }

    static object List(long serial, params object[] hooks) => new { schema = 1, serial, published = "2026-12-01T00:00:00Z", hooks };
    static object Hook(string version, string sha, int proto = 0, int min = 0, int max = 0, bool revoked = false) => new { version, sha256 = sha, proto, minProto = min, maxProto = max, revoked };

    // ---- process guard -------------------------------------------------------------------------------------------

    [Fact]
    public void ProcessGuard_names_other_clients_cabs_and_the_LM_but_not_this_Client()
    {
        var procs = new[]
        {
            new ProcInfo(10, "exvs2-client", "/x/exvs2-client"),
            new ProcInfo(11, "exvs2-client.exe", @"C:\Apps\Client\exvs2-client.exe"),
            new ProcInfo(12, "VSAC29_Release.exe", @"D:\Games\EXVS2IB_V29\vsac29_Release.exe"),
            new ProcInfo(13, "vsac29_Release_LM.exe", @"D:\Games\EXVS2IB_V29\vsac29_Release_LM.exe"),
            new ProcInfo(14, "notepad.exe", null),
            new ProcInfo(15, "vsac29_Release.exe.bak", null),
            new ProcInfo(99, "exvs2-card-server", null),
        };
        var list = ProcessGuard.Classify(procs, selfPid: 99);
        Assert.Equal(new[] { BlockerKind.Client, BlockerKind.Client, BlockerKind.Cab, BlockerKind.Lm }, list.Select(b => b.Kind).ToArray());
        Assert.DoesNotContain(list, b => b.Pid is 99 or 14 or 15);
        var text = ProcessGuard.Describe(list)!;
        Assert.Contains("EXVS2IB_V29", text);            // the folder's own name helps the operator
        Assert.DoesNotContain("D:\\", text);            // never a full path
        Assert.DoesNotContain("Games", text);
        Assert.Null(ProcessGuard.Describe(Array.Empty<Blocker>()));
    }

    [Fact]
    public void ProcessGuard_scan_uses_the_lister_and_survives_one_that_throws()
    {
        Assert.Single(ProcessGuard.Scan(() => new[] { new ProcInfo(5, "vsac29_Release.exe", null) }, selfPid: 1));
        Assert.Empty(ProcessGuard.Scan(() => new[] { new ProcInfo(5, "other", null) }, selfPid: 1));
    }

    // ---- protocol windows ----------------------------------------------------------------------------------------

    [Fact]
    public void HookNet_pairs_when_each_protocol_is_in_the_others_range_and_unknown_pairs_with_anyone()
    {
        var v1 = HookNet.Make(1); var v2 = HookNet.Make(2, 1, 2); var v3 = HookNet.Make(3, 3, 3);
        Assert.True(HookNet.Compatible(v1, v1));
        Assert.False(HookNet.Compatible(v1, v2));      // v1 can't play protocol 2
        Assert.True(HookNet.Compatible(HookNet.Make(1, 1, 2), v2));   // a build that accepts 1..2 meets one that accepts 1..2
        Assert.False(HookNet.Compatible(v1, v3));
        Assert.False(HookNet.Compatible(v2, v3));
        Assert.True(HookNet.Compatible(HookNet.Unknown, v3));
        Assert.True(HookNet.Compatible(v3, HookNet.Unknown));
        Assert.Equal(HookNet.Unknown, HookNet.Make(0));
        Assert.Equal(HookNet.Unknown, HookNet.Make(5000));
        var weird = HookNet.Make(4, 9, 2);                // min above proto, max below proto: clamped around the protocol
        Assert.True(weird.Min <= 4 && weird.Max >= 4);
    }

    [Fact]
    public void HookNet_combine_takes_the_overlap_and_flags_folders_that_cant_play_each_other()
    {
        var (n, c) = HookNet.Combine(new[] { HookNet.Make(2, 1, 3), HookNet.Make(2, 2, 2) });
        Assert.False(c); Assert.Equal(2, n.Proto); Assert.Equal(2, n.Min); Assert.Equal(2, n.Max);
        var (n2, c2) = HookNet.Combine(new[] { HookNet.Make(1), HookNet.Make(3) });
        Assert.True(c2); Assert.Equal(1, n2.Proto);
        Assert.Equal((HookNet.Unknown, false), HookNet.Combine(new[] { HookNet.Unknown }));
    }

    // ---- allowed-hooks list --------------------------------------------------------------------------------------

    [Fact]
    public void AllowedHooks_accepts_a_signed_list_refuses_tampering_wrong_keys_and_older_serials()
    {
        using var t = new Tmp();
        var keys = new[] { FakeRelease.Key.Public };
        var store = new AllowedHooksStore(t.Data, keys);
        Assert.False(store.HasList);
        var (j, sig) = Signed(List(5, Hook("1.0.0", Sha1, 1), Hook("0.9.0", Sha2, 1, revoked: true)));
        Assert.Equal(AllowedHooksStore.Outcome.Updated, store.Apply(j, sig));
        Assert.True(store.IsAllowed(Sha1)); Assert.True(store.IsRevoked(Sha2)); Assert.False(store.IsAllowed(Sha2)); Assert.False(store.IsAllowed(Sha3));
        Assert.Equal("1.0.0", store.Find(Sha1)!.Version);
        Assert.Equal(AllowedHooksStore.Outcome.Same, store.Apply(j, sig));

        // tampered bytes, a signature from another key, a list without a serial: refused, held list unchanged
        var bad = (byte[])j.Clone(); bad[^3] ^= 1;
        Assert.Equal(AllowedHooksStore.Outcome.Invalid, store.Apply(bad, sig));
        var other = UpdateSignature.NewKeyPair();
        var (j2, sig2) = Signed(List(9, Hook("2.0.0", Sha3, 2)), other.PrivatePem);
        Assert.Equal(AllowedHooksStore.Outcome.Invalid, store.Apply(j2, sig2));
        var (j3, sig3) = Signed(new { schema = 1, hooks = new[] { Hook("2.0.0", Sha3) } });
        Assert.Equal(AllowedHooksStore.Outcome.Invalid, store.Apply(j3, sig3));
        Assert.Equal(5, store.Serial); Assert.False(store.IsAllowed(Sha3));

        // an older (even validly signed) list can't roll the allowed set back
        var (jo, so) = Signed(List(4, Hook("0.5.0", Sha3, 1)));
        Assert.Equal(AllowedHooksStore.Outcome.Older, store.Apply(jo, so));
        Assert.False(store.IsAllowed(Sha3));
        var (jn, sn) = Signed(List(6, Hook("1.1.0", Sha3, 2, 1, 2)));
        Assert.Equal(AllowedHooksStore.Outcome.Updated, store.Apply(jn, sn));
        Assert.False(store.IsAllowed(Sha1));              // the new list replaces, it doesn't add
        Assert.Equal(HookNet.Make(2, 1, 2), store.Find(Sha3)!.Net);

        // it is held across a restart, and re-verified: a file edited on disk is ignored
        Assert.True(new AllowedHooksStore(t.Data, keys).IsAllowed(Sha3));
        File.WriteAllText(Path.Combine(t.Data, AllowedHooks.FileName), File.ReadAllText(Path.Combine(t.Data, AllowedHooks.FileName)).Replace("1.1.0", "9.9.9"));
        Assert.False(new AllowedHooksStore(t.Data, keys).HasList);
        // and with no trusted key compiled in (a release build today) nothing is ever accepted
        using var t2 = new Tmp();
        Assert.Equal(AllowedHooksStore.Outcome.Invalid, new AllowedHooksStore(t2.Data, Array.Empty<string>()).Apply(jn, sn));
    }

    [Fact]
    public void AllowedHooks_can_ride_in_the_signed_release_manifest()
    {
        using var t = new Tmp();
        var store = new AllowedHooksStore(t.Data, new[] { FakeRelease.Key.Public });
        var (j, sig) = Signed(new { schema = 1, components = new { }, allowedHooks = List(3, Hook("1.2.0", Sha1, 2)) });
        Assert.Equal(AllowedHooksStore.Outcome.Updated, store.Apply(j, sig));
        Assert.True(store.IsAllowed(Sha1));
        // a manifest with no list is not an error and doesn't clear the held one
        var (jm, sm) = Signed(new { schema = 1, components = new { } });
        Assert.NotEqual(AllowedHooksStore.Outcome.Updated, store.Apply(jm, sm));
        Assert.True(store.IsAllowed(Sha1));
        Assert.True(new AllowedHooksStore(t.Data, new[] { FakeRelease.Key.Public }).IsAllowed(Sha1));
    }

    [Fact]
    public void HookTrust_follows_the_allowed_list_and_a_revoked_build_loses_its_trust()
    {
        using var t = new Tmp();
        var store = new AllowedHooksStore(t.Data, new[] { FakeRelease.Key.Public });
        var trust = new HookTrust(t.Data) { Allowed = store };
        Assert.False(trust.Official(Sha1));
        var (j, s) = Signed(List(1, Hook("1.0.0", Sha1, 1)));
        store.Apply(j, s);
        Assert.True(trust.Official(Sha1));
        var known = ExeFingerprints.KnownHookDllSha256.FirstOrDefault();
        if (known is not null)
        {
            Assert.True(trust.Official(known));
            var (jr, sr) = Signed(List(2, Hook("0.0.1", known, 1, revoked: true)));
            store.Apply(jr, sr);
            Assert.False(trust.Official(known));
        }
    }

    // ---- manifest: hook component --------------------------------------------------------------------------------

    static string HookManifest(params (string Version, string Sha, int Proto, string? MinClient, bool Pre)[] rels) => JsonSerializer.Serialize(new
    {
        schema = 1,
        components = new
        {
            hook = rels.Select(r => new
            {
                version = r.Version, prerelease = r.Pre, notes = "n " + r.Version, dllSha256 = r.Sha, proto = r.Proto, minProto = 1, maxProto = r.Proto, minClient = r.MinClient,
                assets = new[] { new { rid = "any", name = "hook.zip", url = "http://127.0.0.1:9/hook-" + r.Version + ".zip", sha256 = Sha3, size = 1 } },
            }).ToArray(),
        },
    });

    [Fact]
    public void Manifest_hook_releases_parse_and_PickHook_honours_version_sha_channel_and_minClient()
    {
        var rels = ReleaseManifest.Parse(HookManifest(("1.1.0", Sha1, 2, null, false), ("1.2.0", Sha2, 3, "9.0.0", false), ("1.3.0-beta", Sha3, 3, null, true)))!;
        Assert.Equal(3, rels.Count);
        Assert.Equal(HookNet.Make(2, 1, 2), rels[0].Hook!.Net);
        var client = AppVersion.Parse("0.5.0");
        Assert.Equal("1.1.0", ReleaseManifest.PickHook(rels, UpdateChannel.Stable, AppVersion.Parse("1.0.0"), null, client)!.Version.ToString());
        Assert.Equal("1.3.0-beta", ReleaseManifest.PickHook(rels, UpdateChannel.Beta, AppVersion.Parse("1.0.0"), null, client)!.Version.ToString());
        Assert.Null(ReleaseManifest.PickHook(rels, UpdateChannel.Stable, AppVersion.Parse("1.1.0"), null, client));        // 1.2.0 needs a newer Client
        Assert.NotNull(ReleaseManifest.PickHook(rels, UpdateChannel.Stable, AppVersion.Parse("1.1.0"), null, AppVersion.Parse("9.0.0")));
        Assert.Null(ReleaseManifest.PickHook(rels, UpdateChannel.Stable, null, Sha1, client)?.Hook is { DllSha256: var d } && d == Sha1 ? rels[0] : null);
        // a hook release without a DLL hash is dropped
        var noDll = ReleaseManifest.Parse("{\"schema\":1,\"components\":{\"hook\":[{\"version\":\"1.0.0\",\"assets\":[{\"rid\":\"any\",\"name\":\"h.zip\",\"url\":\"http://x/h.zip\",\"sha256\":\"" + Sha1 + "\"}]}]}}")!;
        Assert.Empty(noDll);
    }

    // ---- hook-only updater ---------------------------------------------------------------------------------------

    static byte[] HookZip(string dll, string version, bool extra = false)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Add(string n, string c) { using var w = new StreamWriter(z.CreateEntry(n).Open()); w.Write(c); }
            Add("hook/XINPUT9_1_0.dll", dll); Add("hook/VERSION.txt", version + "\n"); Add("hook/xinput-hook.ini", "[x]\n");
            if (extra) { Add("hook/evil.dll", "x"); Add("../escape.txt", "x"); }
        }
        return ms.ToArray();
    }

    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    sealed class HookRig : IDisposable
    {
        public readonly Tmp T = new(); public readonly FakeFeed Feed = new(); public string? Busy; public HookUpdater U = null!;
        public string Dll => Path.Combine(T.Hook, "XINPUT9_1_0.dll");
        public HookRig(string version = "1.0.0", string dll = "old-dll")
        {
            File.WriteAllText(Dll, dll); File.WriteAllText(Path.Combine(T.Hook, "VERSION.txt"), version + "\n"); File.WriteAllText(Path.Combine(T.Hook, "xinput-hook.ini"), "[old]\n");
            U = new HookUpdater(T.Hook, T.Data, () => Busy, new HttpClient(Feed), AppVersion.Parse("0.5.0"));
        }
        public IReadOnlyList<ManifestRelease> Publish(string version, string dllText, bool badArchiveSha = false, bool wrongDllSha = false, bool extra = false)
        {
            var zip = HookZip(dllText, version, extra);
            var url = "http://127.0.0.1:9/hook-" + version + ".zip";
            Feed.Files[url] = zip;
            var dllSha = wrongDllSha ? Sha1 : Sha(Encoding.UTF8.GetBytes(dllText));
            var json = JsonSerializer.Serialize(new { schema = 1, components = new { hook = new[] { new { version, notes = "Fixes.", dllSha256 = dllSha, proto = 2, minProto = 1, maxProto = 2,
                assets = new[] { new { rid = "any", name = "hook.zip", url, sha256 = badArchiveSha ? Sha3 : Sha(zip), size = zip.Length } } } } } });
            return ReleaseManifest.Parse(json)!;
        }
        public void Dispose() => T.Dispose();
    }

    [Fact]
    public async Task HookUpdater_downloads_verifies_installs_with_backup_and_rolls_back()
    {
        using var r = new HookRig();
        r.U.OnManifest(r.Publish("1.1.0", "new-dll"), UpdateChannel.Stable);
        Assert.Equal(HookUpdateState.Available, r.U.Status.State);
        Assert.Equal("1.1.0", r.U.Status.Available); Assert.Equal("Fixes.", r.U.Status.Notes);
        Assert.Equal(HookUpdateState.Ready, (await r.U.DownloadAsync()).State);
        Assert.Equal("old-dll", File.ReadAllText(r.Dll));                  // nothing changes until Install

        r.Busy = "a cab is running";
        Assert.Contains("cab", r.U.Install());                              // never replaced while a game runs
        Assert.Equal("old-dll", File.ReadAllText(r.Dll));
        r.Busy = null;
        var fired = 0; r.U.Installed += () => fired++;
        Assert.Null(r.U.Install());
        Assert.Equal(1, fired);
        Assert.Equal("new-dll", File.ReadAllText(r.Dll));
        Assert.Equal("1.1.0", File.ReadAllText(Path.Combine(r.T.Hook, "VERSION.txt")).Trim());
        Assert.Empty(Directory.GetFiles(r.T.Hook, "*.new"));                // no half-written leftovers
        var backup = Directory.GetDirectories(Path.Combine(r.T.Hook, "previous")).Single();
        Assert.Equal("old-dll", File.ReadAllText(Path.Combine(backup, "XINPUT9_1_0.dll")));
        Assert.Equal("1.0.0", r.U.PreviousVersion());

        // revert has the same guard, restores the old files, and the reverted-from hook isn't offered again
        r.Busy = "a game is running";
        Assert.NotNull(r.U.Revert()); Assert.Equal("new-dll", File.ReadAllText(r.Dll));
        r.Busy = null;
        Assert.Null(r.U.Revert());
        Assert.Equal("old-dll", File.ReadAllText(r.Dll));
        r.U.OnManifest(r.Publish("1.1.0", "new-dll"), UpdateChannel.Stable);
        Assert.NotEqual(HookUpdateState.Available, r.U.Status.State);
        r.U.OnManifest(r.Publish("1.2.0", "newer-dll"), UpdateChannel.Stable);
        Assert.Equal(HookUpdateState.Available, r.U.Status.State);
    }

    [Fact]
    public async Task HookUpdater_refuses_a_bad_archive_checksum_a_wrong_DLL_and_unexpected_files()
    {
        using (var r = new HookRig())
        {
            r.U.OnManifest(r.Publish("1.1.0", "new-dll", badArchiveSha: true), UpdateChannel.Stable);
            Assert.Equal(HookUpdateState.Failed, (await r.U.DownloadAsync()).State);
            Assert.NotNull(r.U.Install()); Assert.Equal("old-dll", File.ReadAllText(r.Dll));
        }
        using (var r = new HookRig())
        {
            r.U.OnManifest(r.Publish("1.1.0", "new-dll", wrongDllSha: true), UpdateChannel.Stable);
            Assert.Equal(HookUpdateState.Failed, (await r.U.DownloadAsync()).State);
            Assert.NotNull(r.U.Install()); Assert.Equal("old-dll", File.ReadAllText(r.Dll));
        }
        using (var r = new HookRig())
        {
            r.U.OnManifest(r.Publish("1.1.0", "new-dll", extra: true), UpdateChannel.Stable);
            Assert.Equal(HookUpdateState.Ready, (await r.U.DownloadAsync()).State);
            Assert.Null(r.U.Install());
            Assert.False(File.Exists(Path.Combine(r.T.Hook, "evil.dll")));      // only the four hook files are ever unpacked
            Assert.False(File.Exists(Path.Combine(r.T.Root, "escape.txt")));
        }
    }

    [Fact]
    public async Task HookUpdater_discards_staged_files_that_changed_after_verification()
    {
        using var r = new HookRig();
        r.U.OnManifest(r.Publish("1.1.0", "new-dll"), UpdateChannel.Stable);
        await r.U.DownloadAsync();
        File.WriteAllText(Directory.GetFiles(r.T.Data, "XINPUT9_1_0.dll", SearchOption.AllDirectories).Single(), "tampered");
        Assert.NotNull(r.U.Install());
        Assert.Equal("old-dll", File.ReadAllText(r.Dll));
        Assert.Empty(Directory.Exists(Path.Combine(r.T.Hook, "previous")) ? Directory.GetDirectories(Path.Combine(r.T.Hook, "previous")) : Array.Empty<string>());
    }

    [Fact]
    public async Task HookUpdater_keeps_only_the_last_three_backups()
    {
        using var r = new HookRig();
        for (var i = 1; i <= 5; i++)
        {
            r.U.OnManifest(r.Publish($"1.{i}.0", $"dll-{i}"), UpdateChannel.Stable);
            await r.U.DownloadAsync();
            Assert.Null(r.U.Install());
            await Task.Delay(30);
        }
        Assert.Equal(HookUpdater.KeepBackups, Directory.GetDirectories(Path.Combine(r.T.Hook, "previous")).Length);
        Assert.Equal("dll-5", File.ReadAllText(r.Dll));
    }

    [Fact]
    public void ShippedHookInfo_reads_version_hash_and_protocol_and_survives_junk()
    {
        using var t = new Tmp();
        Assert.Null(ShippedHookInfo.Read(t.Hook).Version);
        File.WriteAllText(Path.Combine(t.Hook, "VERSION.txt"), "1.4.0\nmore");
        File.WriteAllText(Path.Combine(t.Hook, "XINPUT9_1_0.dll"), "dll");
        File.WriteAllText(Path.Combine(t.Hook, "HOOK.json"), "{\"netProto\":2,\"minProto\":1,\"maxProto\":2}");
        var i = ShippedHookInfo.Read(t.Hook);
        Assert.Equal("1.4.0", i.Version); Assert.Equal(Sha(Encoding.UTF8.GetBytes("dll")), i.Sha256); Assert.Equal(HookNet.Make(2, 1, 2), i.Net);
        File.WriteAllText(Path.Combine(t.Hook, "HOOK.json"), "not json");
        File.WriteAllText(Path.Combine(t.Hook, "VERSION.txt"), "bad version $$");
        i = ShippedHookInfo.Read(t.Hook);
        Assert.Null(i.Version); Assert.False(i.Net.Known);
    }

    [Fact]
    public void HookPolicy_NetReport_uses_the_allowed_list_then_the_shipped_hook_and_flags_conflicts()
    {
        using var t = new Tmp();
        File.WriteAllText(Path.Combine(t.Hook, "VERSION.txt"), "1.0.0"); File.WriteAllText(Path.Combine(t.Hook, "XINPUT9_1_0.dll"), "shipped");
        File.WriteAllText(Path.Combine(t.Hook, "HOOK.json"), "{\"netProto\":1}");
        var shippedSha = HookTrust.HashOf(Path.Combine(t.Hook, "XINPUT9_1_0.dll"))!;
        var g1 = Path.Combine(t.Root, "g1"); var g2 = Path.Combine(t.Root, "g2"); Directory.CreateDirectory(g1); Directory.CreateDirectory(g2);
        File.WriteAllText(Path.Combine(g1, "XINPUT9_1_0.dll"), "shipped");
        File.WriteAllText(Path.Combine(g2, "XINPUT9_1_0.dll"), "newer");
        var newerSha = HookTrust.HashOf(Path.Combine(g2, "XINPUT9_1_0.dll"))!;
        var store = new AllowedHooksStore(t.Data, new[] { FakeRelease.Key.Public });
        var trust = new HookTrust(t.Data, () => Path.Combine(t.Hook, "XINPUT9_1_0.dll")) { Allowed = store };

        var one = HookPolicy.NetReport(trust, new[] { g1 }, t.Hook);
        Assert.Equal("1.0.0", one.Version); Assert.Equal(1, one.Net.Proto); Assert.False(one.Conflict);
        // g2's DLL isn't trusted yet: only g1 counts
        Assert.Equal("1.0.0", HookPolicy.NetReport(trust, new[] { g1, g2 }, t.Hook).Version);
        var (j, s) = Signed(List(1, Hook("2.0.0", newerSha, 3, 3, 3)));
        store.Apply(j, s);
        var both = HookPolicy.NetReport(trust, new[] { g1, g2 }, t.Hook);
        Assert.True(both.Conflict); Assert.Equal(1, both.Net.Proto); Assert.Equal("1.0.0+2.0.0", both.Version);
        Assert.False(HookPolicy.NetReport(trust, Array.Empty<string>(), t.Hook).Any);
        _ = shippedSha;
    }

    // ---- presence + matchmaker reply -----------------------------------------------------------------------------

    [Fact]
    public void ConnReply_parses_the_matchmakers_hook_compat_verdict()
    {
        var o = JsonNode.Parse("{\"hookCompat\":{\"state\":\"update_required\",\"message\":\"Update needed.\",\"proto\":1,\"serverMin\":2,\"serverMax\":3}}")!.AsObject();
        var c = PlayerListClient.ParseConn(o)!.HookCompat!;
        Assert.True(c.UpdateRequired); Assert.True(c.Blocks); Assert.Equal("Update needed.", c.Message); Assert.Equal((1, 2, 3), (c.Proto, c.ServerMin, c.ServerMax));
        var ok = PlayerListClient.ParseConn(JsonNode.Parse("{\"hookCompat\":{\"state\":\"ok\"}}")!.AsObject());
        Assert.False(ok?.HookCompat?.Blocks ?? false);
        Assert.Null(PlayerListClient.ParseConn(JsonNode.Parse("{}")!.AsObject())?.HookCompat);
        var long_ = PlayerListClient.ParseConn(JsonNode.Parse("{\"hookCompat\":{\"state\":\"update_required\",\"message\":\"" + new string('x', 5000) + "\"}}")!.AsObject())!.HookCompat!;
        Assert.True(long_.Message.Length <= 400);
    }

    // ---- Client runtime: banner data, guard, wait until closed ---------------------------------------------------

    static async Task<(TestClient C, string App)> WithUpdate(string notes = "Big fix.")
    {
        var c = await TestClient.Start();
        var feed = new FakeFeed();
        FakeRelease.Publish(feed, FakeRelease.Add(feed, "v9.9.9", false, "linux-x64", notes: notes));
        var app = Path.Combine(c.Dir, "app"); Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "exvs2-client"), "client v0.1.0");
        c.Rt.UseUpdater(new Updater(app, c.Data, c.Rt, null, AppVersion.Parse("0.1.0"), "linux-x64", feed, new[] { FakeRelease.Key.Public }));
        c.Rt.Settings.Update.FeedUrl = FakeRelease.FeedUrl;
        await c.Post("api/op/update/check", new { });
        return (c, app);
    }

    [Fact]
    public async Task Status_names_whats_blocking_the_update_and_a_busy_install_is_refused()
    {
        var (c, app) = await WithUpdate();
        await using var _ = c;
        Assert.Equal("ready", (await c.Get("api/status"))["update"]!["state"]!.GetValue<string>());
        Assert.Empty((await c.Get("api/op/update/preflight"))["processes"]!.AsArray());
        Assert.True((await c.Get("api/op/update/preflight"))["ok"]!.GetValue<bool>());

        c.Rt.ProcessScan = () => new[] { new Blocker(BlockerKind.Cab, 4242, "vsac29_Release.exe", "EXVS2IB_V29"), new Blocker(BlockerKind.Client, 77, "exvs2-client", null), new Blocker(BlockerKind.Lm, 78, "vsac29_Release_LM.exe", "EXVS2IB_V29") };
        var pre = await c.Get("api/op/update/preflight");
        Assert.False(pre["ok"]!.GetValue<bool>());
        Assert.Equal(new[] { "cab", "client", "lm" }, pre["processes"]!.AsArray().Select(p => p!["kind"]!.GetValue<string>()).ToArray());
        Assert.Contains("4242", pre["processes"]![0]!["text"]!.GetValue<string>());
        c.Rt.NotifyChanged();   // [2026-12-06 perf] the test changed the process scan directly: drop the 1 s status reuse
        var st = await c.Get("api/status");
        Assert.Equal(3, st["update"]!["blockers"]!["processes"]!.AsArray().Count);
        Assert.DoesNotContain(c.Dir, st.ToJsonString());                              // no paths in the status

        var r = await c.PostRaw("api/op/update/install", new { });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal("client v0.1.0", File.ReadAllText(Path.Combine(app, "exvs2-client")));
    }

    [Fact]
    public async Task Wait_until_closed_applies_the_update_only_after_everything_is_closed()
    {
        var (c, app) = await WithUpdate();
        await using var _ = c;
        var restarts = 0; c.Rt.RestartRequested += () => restarts++;
        c.Rt.WaitPoll = TimeSpan.FromMilliseconds(40);
        var open = true;
        c.Rt.ProcessScan = () => open ? new[] { new Blocker(BlockerKind.Cab, 1, "vsac29_Release.exe", null) } : Array.Empty<Blocker>();
        var w = await c.Post("api/op/update/wait", new { on = true });
        Assert.True(w["waiting"]!.GetValue<bool>());
        Assert.True((await c.Get("api/status"))["update"]!["waiting"]!.GetValue<bool>());
        await Task.Delay(400);
        Assert.Equal("client v0.1.0", File.ReadAllText(Path.Combine(app, "exvs2-client")));   // still blocked
        Assert.True(c.Rt.UpdateWaitArmed);
        open = false;
        for (var i = 0; i < 100 && c.Rt.UpdateWaitArmed; i++) await Task.Delay(50);
        Assert.False(c.Rt.UpdateWaitArmed);
        for (var i = 0; i < 40 && restarts == 0; i++) await Task.Delay(50);
        Assert.Equal(1, restarts);
        // [2026-12-04] the Client only plans the install; the update helper swaps the files once it has closed
        Assert.Equal("client v0.1.0", File.ReadAllText(Path.Combine(app, "exvs2-client")));
        Assert.NotNull(UpdateApply.ReadPlan(c.Data));
        Assert.Null(UpdateApply.Apply(app, c.Data));
        Assert.Equal("client v9.9.9", File.ReadAllText(Path.Combine(app, "exvs2-client")));
    }

    [Fact]
    public async Task Install_hands_off_once_and_a_second_press_gets_a_plain_answer()
    {
        var (c, app) = await WithUpdate();
        await using var _ = c;
        c.Rt.ProcessScan = Array.Empty<Blocker>;
        var restarts = 0; c.Rt.RestartRequested += () => restarts++;
        Assert.Equal(UpdateState.Ready, c.Rt.Updater!.Status.State);
        var r = await c.Post("api/op/update/install", new { });
        Assert.True(r["restarting"]!.GetValue<bool>());
        Assert.Equal(UpdateState.Installing, c.Rt.Updater.Status.State);
        Assert.Equal(Updater.HandOffMessage, c.Rt.Updater.Status.Message);
        Assert.Contains("installing", (await c.Get("api/status"))["update"]!.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        // nothing in the program folder changes while the Client runs; the helper does it after it closes
        Assert.Equal("client v0.1.0", File.ReadAllText(Path.Combine(app, "exvs2-client")));
        Assert.False(Directory.Exists(Path.Combine(app, "previous.new")));
        var again = await c.PostRaw("api/op/update/install", new { });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains(Updater.AlreadyUpdating, await again.Content.ReadAsStringAsync());
        for (var i = 0; i < 40 && restarts == 0; i++) await Task.Delay(50);
        Assert.Equal(1, restarts);
    }

    [Fact]
    public async Task Wait_can_be_cancelled_and_needs_an_update_to_wait_for()
    {
        await using (var none = await TestClient.Start())
            Assert.Equal(System.Net.HttpStatusCode.Conflict, (await none.PostRaw("api/op/update/wait", new { on = true })).StatusCode);
        var (c, app) = await WithUpdate();
        await using var _ = c;
        c.Rt.WaitPoll = TimeSpan.FromMilliseconds(30);
        c.Rt.ProcessScan = () => new[] { new Blocker(BlockerKind.Cab, 1, "vsac29_Release.exe", null) };
        await c.Post("api/op/update/wait", new { on = true });
        await c.Post("api/op/update/wait", new { on = false });
        c.Rt.ProcessScan = Array.Empty<Blocker>;
        await Task.Delay(400);
        Assert.False(c.Rt.UpdateWaitArmed);
        Assert.Equal("client v0.1.0", File.ReadAllText(Path.Combine(app, "exvs2-client")));
    }

    [Fact]
    public async Task Update_settings_round_trip_with_limits_and_notify_off_keeps_the_data_but_the_flag_says_so()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/settings", new { update = new { mode = "ask", checkOnStart = false, checkHours = 500, notify = false } });
        var u = (await c.Get("api/op/settings"))["update"]!;
        Assert.False(u["checkOnStart"]!.GetValue<bool>());
        Assert.False(u["notify"]!.GetValue<bool>());
        Assert.Equal(48, u["checkHours"]!.GetValue<int>());
        await c.Post("api/op/settings", new { update = new { checkHours = 0, notify = true, checkOnStart = true } });
        u = (await c.Get("api/op/settings"))["update"]!;
        Assert.Equal(1, u["checkHours"]!.GetValue<int>()); Assert.True(u["notify"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_page_serves_the_update_bar_and_the_status_page_has_a_mount_for_it()
    {
        await using var c = await TestClient.Start();
        var js = await (await c.Http.GetAsync("app.js")).Content.ReadAsStringAsync();
        Assert.Contains("renderUpdateUi", js); Assert.Contains("Wait until closed", js); Assert.Contains("Heads-up: ", js); Assert.DoesNotContain("Update required to match", js);
        c.Rt.Settings.SetupComplete = true;
        Assert.Contains("id=\"update\"", await (await c.Http.GetAsync("")).Content.ReadAsStringAsync());
        Assert.Contains("uphours", await (await c.Http.GetAsync("updates")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_hook_only_signed_feed_offers_the_hook_and_loads_the_allowed_list_without_a_new_Client()
    {
        await using var c = await TestClient.Start();
        var feed = new FakeFeed();
        var zip = HookZip("hook-dll-2", "2.0.0");
        var url = FakeRelease.Base + "hook-2.0.0.zip"; feed.Files[url] = zip;
        var dllSha = Sha(Encoding.UTF8.GetBytes("hook-dll-2"));
        var doc = new
        {
            schema = 1, published = "2026-12-01T00:00:00Z",
            components = new { hook = new[] { new { version = "2.0.0", notes = "Netcode fix.", dllSha256 = dllSha, proto = 2, minProto = 1, maxProto = 2,
                assets = new[] { new { rid = "any", name = "hook.zip", url, sha256 = Sha(zip), size = zip.Length } } } } },
            allowedHooks = List(7, Hook("2.0.0", dllSha, 2, 1, 2)),
        };
        var (j, sig) = Signed(doc);
        var murl = FakeRelease.Base + "manifest.json"; feed.Files[murl] = j; feed.Files[murl + ".sig"] = Encoding.UTF8.GetBytes(sig);
        var app = Path.Combine(c.Dir, "app"); Directory.CreateDirectory(app);
        c.Rt.UseUpdater(new Updater(app, c.Data, c.Rt, null, AppVersion.Parse("0.1.0"), "linux-x64", feed, new[] { FakeRelease.Key.Public }));
        c.Rt.Settings.Update.FeedUrl = murl;
        await c.Post("api/op/update/check", new { });
        Assert.True(c.Rt.AllowedHooks.IsAllowed(dllSha));
        Assert.Equal(7, c.Rt.AllowedHooks.Serial);
        var st = await c.Get("api/status");
        Assert.Equal("upToDate", st["update"]!["state"]!.GetValue<string>());
        var hk = st["update"]!["hook"]!;
        Assert.Equal("2.0.0", hk["available"]!.GetValue<string>());
        Assert.Equal("ready", hk["state"]!.GetValue<string>());
        Assert.Equal("Netcode fix.", hk["notes"]!.GetValue<string>());
        // installing is guarded the same way as the Client
        c.Rt.ProcessScan = () => new[] { new Blocker(BlockerKind.Cab, 3, "vsac29_Release.exe", null) };
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await c.PostRaw("api/op/update/hook/install", new { })).StatusCode);
    }

    [Fact]
    public async Task A_Client_update_whose_staged_files_changed_after_verification_is_discarded()
    {
        var (c, app) = await WithUpdate();
        await using var _ = c;
        var staged = Directory.GetFiles(Path.Combine(c.Data, "updates"), "exvs2-client", SearchOption.AllDirectories).First();
        File.WriteAllText(staged, "tampered");
        var r = await c.PostRaw("api/op/update/install", new { });
        Assert.False(r.IsSuccessStatusCode);
        Assert.Equal("client v0.1.0", File.ReadAllText(Path.Combine(app, "exvs2-client")));
        Assert.NotEqual("ready", (await c.Get("api/status"))["update"]!["state"]!.GetValue<string>());
    }

    // [2026-12-02 EXV-118 decisions] no built-in feed, no address in the Client; hook compatibility only informs.
    [Fact]
    public async Task NoBuiltInFeed_BlankDefault_AndOldSavedGitHubFeedIsInert()
    {
        Assert.Equal("", ReleaseFeed.DefaultFeed);
        Assert.Equal("", new UpdateSettings().FeedUrl);
        Assert.True(ReleaseFeed.IsGitHubReleasesApi("https://api.github.com/repos/someone/somerepo/releases"));
        Assert.False(ReleaseFeed.IsGitHubReleasesApi("https://updates.example.test/manifest.json"));
        Assert.False(ReleaseFeed.IsGitHubReleasesApi(""));
        using var t = new Tmp();
        var u = new Updater(t.Root, t.Root, new IdleGuard(), null, AppVersion.Parse("1.0.0"), "linux-x64", new ThrowingHandler(), new[] { "x" });
        foreach (var feed in new[] { "", "https://api.github.com/repos/someone/somerepo/releases" })
        {
            var st = await u.CheckAsync(new UpdateSettings { FeedUrl = feed });
            Assert.Equal(UpdateState.NoReleases, st.State);
        }
    }

    sealed class IdleGuard : IUpdateGuard { public string? Busy() => null; }

    sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw new InvalidOperationException("must not contact any feed");
    }
}
