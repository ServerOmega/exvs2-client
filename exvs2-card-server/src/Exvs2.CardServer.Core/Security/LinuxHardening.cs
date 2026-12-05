using System.Runtime.InteropServices;

namespace Exvs2.CardServer.Core.Security;

/// <summary>
/// [2026-11-27 plan §8] Linux/macOS client hygiene: refuse to run as root (unless asked), and keep the data folder
/// (cards, secrets, logs) private to the user: 0700 on the folder, 0600 on the settings file. Only ever tightens,
/// and only on paths this user owns; a portable folder shared on purpose is left alone if chmod isn't allowed.
/// Windows: no-op (the data folder lives under the user's profile; secret files get their own ACL).
/// </summary>
public static class LinuxHardening
{
    [DllImport("libc", EntryPoint = "geteuid")] private static extern uint GetEuid();

    public static bool IsRoot()
    {
        if (OperatingSystem.IsWindows()) return false;
        try { return GetEuid() == 0; } catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
    }

    public const UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    public const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Returns what was changed (for the log); never throws.</summary>
    public static IReadOnlyList<string> TightenDataDir(string dataDir, string? configFile)
    {
        var done = new List<string>();
        if (OperatingSystem.IsWindows()) return done;
        try
        {
            Directory.CreateDirectory(dataDir);
            var m = File.GetUnixFileMode(dataDir);
            if ((m & ~DirMode) != 0) { File.SetUnixFileMode(dataDir, DirMode); done.Add(dataDir); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (configFile is not null)
            try
            {
                if (File.Exists(configFile) && (File.GetUnixFileMode(configFile) & ~FileMode) != 0) { File.SetUnixFileMode(configFile, FileMode); done.Add(configFile); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return done;
    }
}
