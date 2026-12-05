using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Official bundled hook: install/rename/ini backfill, online block vs offline warning, packaging script, MM header.</summary>
public class HookMandatoryTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "hook-mand-" + Guid.NewGuid().ToString("n"));

    public HookMandatoryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    static string Repo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Exvs2CardServer.sln"))) d = d.Parent!;
        return d!.FullName;
    }

    HookDllSettings Ship(byte[]? dll = null)
    {
        var ship = Path.Combine(_root, "ship-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(ship);
        File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), dll ?? new byte[] { 1, 2, 3, 4 });
        return new HookDllSettings(shippedDir: ship);
    }

    string Cab(string name = "CAB")
    {
        var cab = Path.Combine(_root, name);
        Directory.CreateDirectory(cab);
        File.WriteAllBytes(Path.Combine(cab, "vsac29_Release.exe"), new byte[] { 9 });
        return cab;
    }

    [Fact]
    public void Official_is_the_known_list_or_the_shipped_dll_not_an_operator_approved_hash()
    {
        var installer = Ship();
        var sha = HookTrust.HashOf(installer.ShippedDll)!;
        var trust = new HookTrust(Path.Combine(_root, "data"), () => installer.ShippedDll);
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        Assert.True(trust.Official(sha));
        Assert.True(trust.Trusted(sha));

        var cab = Cab();
        File.WriteAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName), new byte[] { 7, 7, 7 });
        var other = HookTrust.HashOf(Path.Combine(cab, ExeFingerprints.HookDllName))!;
        Assert.False(trust.Official(other));
        Assert.False(trust.Trusted(other));
        trust.Approve(cab);
        Assert.True(trust.Trusted(other));
        Assert.False(trust.Official(other));
    }

    [Fact]
    public void Evaluate_warns_offline_and_blocks_online_for_a_missing_or_unofficial_hook()
    {
        var trust = new HookTrust(Path.Combine(_root, "data"));
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        var cab = Cab();
        var missing = trust.Evaluate(cab, requireOfficial: false);
        Assert.Equal(HookTrust.Kind.Warn, missing.Kind);
        Assert.Equal(HookTrust.WarnOfflineMissing, missing.Message);
        Assert.Equal(HookTrust.Kind.Block, trust.Evaluate(cab, requireOfficial: true).Kind);
        Assert.Equal(HookTrust.OnlineLaunchMissing, trust.Evaluate(cab, requireOfficial: true).Message);
        Assert.Equal(HookTrust.OnlineMissing, trust.Evaluate(cab, requireOfficial: true, forLaunch: false).Message);

        File.WriteAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName), RandomNumberGenerator.GetBytes(32));
        var warn = trust.Evaluate(cab, requireOfficial: false);
        Assert.Equal(HookTrust.Kind.Warn, warn.Kind);
        Assert.StartsWith(HookTrust.WarnOfflineUnofficialPrefix, warn.Message);
        var block = trust.Evaluate(cab, requireOfficial: true);
        Assert.Equal(HookTrust.Kind.Block, block.Kind);
        Assert.StartsWith(HookTrust.OnlineLaunchUnofficialPrefix, block.Message);
    }

    [Fact]
    public void Install_renames_an_existing_different_dll_and_never_deletes_it()
    {
        var installer = Ship(new byte[] { 1, 1, 1 });
        var cab = Cab();
        var dst = Path.Combine(cab, ExeFingerprints.HookDllName);
        File.WriteAllBytes(dst, new byte[] { 6, 6, 6 });
        installer.Install(cab);
        Assert.Equal(new byte[] { 1, 1, 1 }, File.ReadAllBytes(dst));
        var bak = Assert.Single(Directory.GetFiles(cab, ExeFingerprints.HookDllName + HookDllSettings.BackupTag + "*"));
        Assert.Equal(new byte[] { 6, 6, 6 }, File.ReadAllBytes(bak));
        Assert.NotEqual(dst, bak);
    }

    [Fact]
    public void EnsureIniKeys_adds_missing_keys_with_comments_keeps_values_and_renames_the_ini()
    {
        var installer = Ship();
        var cab = Cab();
        var path = Path.Combine(cab, HookDllSettings.IniName);
        File.WriteAllText(path, "[hook]\r\nPairKeepSearching=0\r\n");
        Assert.True(installer.EnsureIniKeys(cab));
        var bak = Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        Assert.Equal("[hook]\r\nPairKeepSearching=0\r\n", File.ReadAllText(bak));
        var text = File.ReadAllText(path);
        Assert.Contains("\r\n", text);
        Assert.Contains("PairKeepSearching=0", text);
        Assert.Contains("FreePlayNoEnd=1", text);
        Assert.Contains("Enabled=1", text);
        Assert.Contains("; Enabled:", text);
        Assert.Contains("; FreePlayNoEnd:", text);
        Assert.False(installer.Read(cab).Patches.Single(p => p.Key == "PairKeepSearching").On);
        Assert.False(installer.EnsureIniKeys(cab));
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
    }

    [Fact]
    public void BlocksOnline_is_null_after_auto_install_of_the_shipped_hook()
    {
        var installer = Ship();
        var trust = new HookTrust(Path.Combine(_root, "data"), () => installer.ShippedDll);
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        var cab = Cab("ONLINE");
        var none = new HookDllSettings(shippedDir: Path.Combine(_root, "no-ship"));
        Assert.Equal(HookTrust.OnlineMissing, HookPolicy.BlocksOnline(none, trust, new[] { ("ONLINE", cab) }));
        Assert.Null(HookPolicy.BlocksOnline(installer, trust, new[] { ("ONLINE", cab) }));   // AutoInstall puts the official hook in
        Assert.True(File.Exists(Path.Combine(cab, ExeFingerprints.HookDllName)));
        var fps = HookPolicy.OfficialFingerprints(trust, new[] { cab });
        Assert.Equal(HookTrust.HashOf(installer.ShippedDll), fps);
    }

    [Fact]
    public async Task Hook_header_is_added_to_signed_matchmaker_requests()
    {
        HookReport.Current = () => "abc123";
        try
        {
            var inner = new CaptureHandler();
            var h = MmHttp.Signed(inner);
            using var client = new HttpClient(h);
            var req = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:9/health");
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.True(inner.SawHeader);
            Assert.Equal("abc123", inner.Value);
        }
        finally { HookReport.Current = null; }
    }

    sealed class CaptureHandler : HttpMessageHandler
    {
        public bool SawHeader;
        public string? Value;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SawHeader = request.Headers.TryGetValues(HookReport.RequestHeader, out var v);
            Value = v is null ? null : string.Join(",", v);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(Array.Empty<byte>()) });
        }
    }

    [Fact]
    public void Bundle_hook_script_copies_a_matching_dll_and_fails_when_the_hash_or_file_is_missing()
    {
        var script = Path.Combine(Repo(), "packaging", "bundle-hook.sh");
        Assert.True(File.Exists(script));
        var dll = Path.Combine(_root, "XINPUT9_1_0.dll");
        File.WriteAllBytes(dll, new byte[] { 10, 20, 30, 40 });
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll))).ToLowerInvariant();
        var dest = Path.Combine(_root, "pkg");
        var ok = Run(script, dest, dll, sha);
        Assert.Equal(0, ok.Code);
        Assert.True(File.Exists(Path.Combine(dest, "hook", "XINPUT9_1_0.dll")));
        Assert.Equal(sha, File.ReadAllText(Path.Combine(dest, "hook", "SHA256")).Trim());

        var missing = Run(script, Path.Combine(_root, "pkg-miss"), dll + ".nope", sha);
        Assert.NotEqual(0, missing.Code);
        var bad = Run(script, Path.Combine(_root, "pkg-bad"), dll, "0" + sha[1..]);
        Assert.NotEqual(0, bad.Code);
        Assert.Contains("expected", bad.Text, StringComparison.OrdinalIgnoreCase);
        var noHash = Run(script, Path.Combine(_root, "pkg-nohash"), dll, "");
        Assert.NotEqual(0, noHash.Code);
    }

    [Fact]
    public void Packaging_scripts_require_the_official_hook_and_still_refuse_game_and_secrets()
    {
        var root = Repo();
        var appimage = File.ReadAllText(Path.Combine(root, "packaging", "appimage", "build-appimage.sh"));
        Assert.Contains("bundle-hook.sh", appimage);
        Assert.Contains("bundle-hook.sh", File.ReadAllText(Path.Combine(root, "tools", "release", "make-release.sh")));
        Assert.Contains("bundle-hook.sh", File.ReadAllText(Path.Combine(root, "packaging", "aur", "PKGBUILD")));
        Assert.Contains("bundle-hook.sh", File.ReadAllText(Path.Combine(root, "packaging", "flatpak", "org.serveromega.Exvs2Client.yml")));
        var readme = File.ReadAllText(Path.Combine(root, "packaging", "README.md"));
        Assert.Contains("Official hook DLL", readme);
        Assert.DoesNotContain("They never include the game executable, the hook DLL", readme);
        Assert.Contains("hook source", readme, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AMD", readme);
    }

    static (int Code, string Text) Run(string script, string dest, string dll, string sha)
    {
        var psi = new ProcessStartInfo("bash", new[] { script, dest })
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.Environment["HOOK_DLL"] = dll;
        if (sha.Length == 0) psi.Environment.Remove("HOOK_DLL_SHA256");
        else psi.Environment["HOOK_DLL_SHA256"] = sha;
        using var p = Process.Start(psi)!;
        var text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(15_000);
        return (p.ExitCode, text);
    }
}
