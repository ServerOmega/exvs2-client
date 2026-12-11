using System.Security.Cryptography;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-10] data/dev-hook-override.json and data/dev-cardreader-override.json only count in dev builds (Debug, or
/// -p:DevFileOverrides=true). A Release build ignores them, so they can't let an unapproved hook or an unsupported bngrw.dll online.
/// [2026-12-10] data/dev-exe-override.json follows the same rule: in a Release build a listed modified exe keeps the cab offline.
/// </summary>
public class DevFileOverridesBuildTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "devov-build-" + Guid.NewGuid().ToString("n")[..12]);
    string Data => Path.Combine(_root, "data");
    public DevFileOverridesBuildTests() { Directory.CreateDirectory(Data); }
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    string Cab(byte[] exe, byte[] hook, byte[] reader)
    {
        var d = Path.Combine(_root, "CAB"); Directory.CreateDirectory(d);
        File.WriteAllBytes(Path.Combine(d, GameExeTrust.CabFileName), exe);
        File.WriteAllBytes(Path.Combine(d, ExeFingerprints.HookDllName), hook);
        File.WriteAllBytes(Path.Combine(d, CardReaderTrust.FileName), reader);
        return d;
    }

    void Override(string file, string sha) => File.WriteAllText(Path.Combine(Data, file), JsonSerializer.Serialize(new[] { sha }));

    [Fact]
    public void A_listed_hook_counts_only_in_a_dev_build()
    {
        var hook = RandomNumberGenerator.GetBytes(24);
        var cab = Cab(new byte[] { 1 }, hook, new byte[] { 2 });
        Override(HookTrust.OverrideFileName, Sha(hook));
        var trust = new HookTrust(Data);
        Assert.Equal(DevOverrides.HonoredInThisBuild, trust.DevOverride(Sha(hook)));
        Assert.Equal(DevOverrides.HonoredInThisBuild ? HookTrust.Kind.Warn : HookTrust.Kind.Block, trust.Evaluate(cab, requireOfficial: true).Kind);
    }

    [Fact]
    public void A_listed_bngrw_counts_only_in_a_dev_build()
    {
        var reader = RandomNumberGenerator.GetBytes(24);
        var cab = Cab(new byte[] { 1 }, new byte[] { 2 }, reader);
        Override(CardReaderTrust.OverrideFileName, Sha(reader));
        var trust = new CardReaderTrust(Data);
        Assert.Equal(DevOverrides.HonoredInThisBuild, trust.DevOverride(Sha(reader)));
        Assert.Equal(DevOverrides.HonoredInThisBuild ? CardReaderTrust.Kind.Warn : CardReaderTrust.Kind.Block, trust.Evaluate(cab, requireSupported: true).Kind);
    }

    [Fact]
    public void A_listed_exe_counts_only_in_a_dev_build()
    {
        var exe = RandomNumberGenerator.GetBytes(24);
        var cab = Cab(exe, new byte[] { 2 }, new byte[] { 3 });
        Override(GameExeTrust.OverrideFileName, Sha(exe));
        var trust = new GameExeTrust(Data);
        Assert.Equal(DevOverrides.HonoredInThisBuild, trust.DevOverride(Sha(exe)));
        Assert.Equal(DevOverrides.HonoredInThisBuild ? GameExeTrust.Kind.Warn : GameExeTrust.Kind.Block, trust.Evaluate(cab, requireOfficial: true).Kind);
        if (!DevOverrides.HonoredInThisBuild)
            Assert.Equal(GameExeTrust.OnlineModified, GameExePolicy.BlocksOnline(trust, new[] { ("CAB", cab) }));
    }

    [Fact]
    public void A_listed_lm_exe_counts_only_in_a_dev_build()
    {
        var lm = RandomNumberGenerator.GetBytes(24);
        var lmPath = Path.Combine(_root, "LM"); Directory.CreateDirectory(lmPath);
        var exe = Path.Combine(lmPath, GameExeTrust.LmFileName); File.WriteAllBytes(exe, lm);
        Override(GameExeTrust.OverrideFileName, Sha(lm));
        var trust = new GameExeTrust(Data);
        Assert.Equal(DevOverrides.HonoredInThisBuild ? GameExeTrust.Kind.Warn : GameExeTrust.Kind.Block, trust.EvaluateLm(exe, requireOfficial: true).Kind);
    }

    [Fact]
    public void The_integrity_verdict_follows_the_build_for_the_exe_hook_and_bngrw()
    {
        var exe = RandomNumberGenerator.GetBytes(16); var hook = RandomNumberGenerator.GetBytes(16); var reader = RandomNumberGenerator.GetBytes(16);
        var cab = Cab(exe, hook, reader);
        Override(GameExeTrust.OverrideFileName, Sha(exe));
        Override(HookTrust.OverrideFileName, Sha(hook));
        Override(CardReaderTrust.OverrideFileName, Sha(reader));
        var check = new CabIntegrity(new GameExeTrust(Data), new HookTrust(Data), new CardReaderTrust(Data));
        var parts = check.Evaluate(cab).Problems.Select(p => p.Part).ToArray();
        Assert.Equal(DevOverrides.HonoredInThisBuild ? Array.Empty<IntegrityPart>() : new[] { IntegrityPart.Exe, IntegrityPart.Hook, IntegrityPart.Reader }, parts);
    }
}
