namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-06] The game (and the official LM) will not start when both InterfaceName and IpAddress are set in the
/// same network config. Before a launch, comment out InterfaceName, keep IpAddress, and leave the original file in a
/// timestamped backup next to it. Other launchers can still edit the real file; this only runs when both keys are set.
/// </summary>
public static class ConfigConflictFix
{
    public const string BackupTag = ".bak-netif-";
    public const string Notice = "A conflicting network setting was turned off so the game can start.";
    public const string LmNotice = "A conflicting network setting was turned off so the LM can start.";
    public const string WriteFailed = "Couldn't update the game's network settings, so it wasn't started.";
    public const string LmWriteFailed = "Couldn't update the LM's network settings, so it wasn't started.";

    /// <summary>True when [config] has both InterfaceName and IpAddress set to a non-empty value.</summary>
    public static bool HasConflict(IniText ini) =>
        !string.IsNullOrWhiteSpace(ini.Get("config", "InterfaceName"))
        && !string.IsNullOrWhiteSpace(ini.Get("config", "IpAddress"));

    /// <summary>Pure rewrite. Returns the new bytes when the file needed a change; otherwise null.</summary>
    public static byte[]? Rewrite(byte[] bytes)
    {
        var ini = IniText.Parse(bytes);
        if (!HasConflict(ini)) return null;
        while (ini.CommentWithSemicolon("config", "InterfaceName") is not null) { }
        return ini.ToBytes();
    }

    /// <summary>
    /// If <paramref name="path"/> has both keys set, copy it to a timestamped backup beside the file and comment out
    /// every active InterfaceName in [config]. Missing files are left alone. Returns the notice when the file changed.
    /// Use <paramref name="forLm"/> for the official LM's ini (lmnfig.ini).
    /// </summary>
    public static string? TryFix(string path, bool forLm = false, DateTime? now = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        var next = Rewrite(bytes);
        if (next is null) return null;
        var stamp = (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss-fff");
        var bak = BackupNames.Unique(path + BackupTag + stamp);
        File.Copy(path, bak, overwrite: false);
        var tmp = path + ".tmp-" + stamp;
        File.WriteAllBytes(tmp, next);
        File.Move(tmp, path, overwrite: true);
        return forLm ? LmNotice : Notice;
    }
}
