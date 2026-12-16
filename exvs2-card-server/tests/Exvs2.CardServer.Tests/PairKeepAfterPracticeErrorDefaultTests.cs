using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class PairKeepAfterPracticeErrorDefaultTests : IDisposable
{
    private sealed class Run : ICabRunningCheck
    {
        public bool Running;
        public string? RunningIn(string folder) => Running ? "the game is running" : null;
    }

    private const string Key = "PairKeepAfterPracticeError";
    private const string Marker = HookDllSettings.PairKeepAfterPracticeErrorDefaultMarker;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pkpe-default-" + Guid.NewGuid().ToString("N"));
    private readonly Run _run = new();
    private string Ini => Path.Combine(_root, HookDllSettings.IniName);
    private HookDllSettings Settings => new(_run, _root);

    public PairKeepAfterPracticeErrorDefaultTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private void OldIni(string? value)
    {
        var doc = IniText.Parse(Encoding.ASCII.GetBytes(HookDllSettings.DefaultIni()));
        doc.RemoveWithComment(HookDllSettings.Section, Marker);
        if (value is null) doc.RemoveWithComment(HookDllSettings.Section, Key);
        else doc.Set(HookDllSettings.Section, Key, value);
        doc.Set(HookDllSettings.Section, "OperatorNote", "keep this");
        File.WriteAllBytes(Ini, doc.ToBytes());
    }

    private string? Value(string key) =>
        IniText.Parse(File.ReadAllBytes(Ini)).Get(HookDllSettings.Section, key)?.Trim();

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("1")]
    public void Startup_moves_existing_or_missing_key_once_with_backup_and_keeps_later_off(string? original)
    {
        OldIni(original);
        var before = File.ReadAllText(Ini);
        var settings = Settings;
        settings.MigrateDefaults20261208(_root);
        Assert.Equal("1", Value(Key));
        Assert.Equal("1", Value(Marker));
        Assert.Equal("keep this", Value("OperatorNote"));
        Assert.Equal(before, File.ReadAllText(Assert.Single(Directory.GetFiles(_root, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"))));

        var doc = IniText.Parse(File.ReadAllBytes(Ini));
        doc.Set(HookDllSettings.Section, Key, "0");
        File.WriteAllBytes(Ini, doc.ToBytes());
        settings.MigrateDefaults20261208(_root);
        settings.EnsureIniKeys(_root);
        Assert.Equal("0", Value(Key));
        Assert.DoesNotContain(settings.LastNetcodeReset, line => line.Contains(Key, StringComparison.Ordinal));
    }

    [Fact]
    public void New_ini_and_backfill_default_on_without_locking_a_later_off()
    {
        var settings = Settings;
        settings.EnsureIniKeys(_root);
        Assert.Equal("1", Value(Key));
        Assert.Equal("1", Value(Marker));

        OldIni(null);
        settings.EnsureIniKeys(_root);
        Assert.Equal("1", Value(Key));
        Assert.Equal("1", Value(Marker));
        settings.Set(_root, Key, false);
        settings.EnsureIniKeys(_root);
        Assert.Equal("0", Value(Key));
        Assert.False(HookDllSettings.IsNetcodeResetKey(Key));
        Assert.False(HookDllSettings.IsNetcodeLocked(Key));
    }

    [Fact]
    public void Backfill_also_moves_an_existing_zero_when_startup_migration_has_not_run()
    {
        OldIni("0");
        Settings.EnsureIniKeys(_root);
        Assert.Equal("1", Value(Key));
        Assert.Equal("1", Value(Marker));
    }

    [Fact]
    public void Explicit_off_before_first_migration_is_preserved_by_later_upkeep()
    {
        OldIni("0");
        var settings = Settings;
        settings.Set(_root, Key, false);
        Assert.Equal("1", Value(Marker));
        settings.MigrateDefaults20261208(_root);
        settings.EnsureIniKeys(_root);
        Assert.Equal("0", Value(Key));
    }

    [Fact]
    public void Running_cab_is_not_changed_or_marked_until_closed()
    {
        OldIni("0");
        var before = File.ReadAllText(Ini);
        _run.Running = true;
        var settings = Settings;
        Assert.Null(settings.MigrateDefaults20261208(_root));
        Assert.Equal(before, File.ReadAllText(Ini));
        Assert.Empty(Directory.GetFiles(_root, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        _run.Running = false;
        Assert.NotNull(settings.MigrateDefaults20261208(_root));
        Assert.Equal("1", Value(Key));
        Assert.Equal("1", Value(Marker));
    }
}
