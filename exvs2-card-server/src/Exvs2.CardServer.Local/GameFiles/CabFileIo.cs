using System.Runtime.InteropServices;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// Shared read/write for cab config files the running game may hold open. A sharing violation is reported clearly
/// and never ends the game process.
/// </summary>
public static class CabFileIo
{
    public const string LockedHint = "the running game has this file open, so it couldn't be written. The cab was not stopped. Try again in a moment, or close the cab and save again.";

    /// <summary>Read a cab file the running game may hold open: shared read, so its own handle doesn't fail the Client.</summary>
    public static byte[]? ReadShared(string path)
    {
        if (!File.Exists(path)) return null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream();
                f.CopyTo(ms);
                return ms.ToArray();
            }
            catch (IOException) when (attempt < 2 && File.Exists(path)) { Thread.Sleep(25); }
        }
    }

    public static bool IsLock(Exception ex)
    {
        if (ex is UnauthorizedAccessException) return true;
        if (ex is not IOException io) return false;
        var hr = io.HResult & 0xFFFF;
        if (hr is 32 or 33 or 5) return true;   // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION, ERROR_ACCESS_DENIED
        var m = io.Message;
        return m.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
            || m.Contains("sharing", StringComparison.OrdinalIgnoreCase)
            || m.Contains("locked", StringComparison.OrdinalIgnoreCase);
    }

    public static string LockedMessage(string file) => "Not saved: " + file + " is locked (" + LockedHint + ")";

    /// <summary>Write <paramref name="bytes"/> to a temp file beside <paramref name="dest"/>, then put it in place:
    /// File.Replace when the platform supports it, otherwise File.Move with overwrite. Retries when the file is briefly
    /// locked. Never deletes an earlier backup.</summary>
    public static void ReplaceWithRetry(string dest, byte[] bytes, int retries = 8)
    {
        var tmp = dest + ".tmp-web";
        Exception? last = null;
        for (var attempt = 0; attempt <= retries; attempt++)
        {
            try
            {
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(dest))
                {
                    try { File.Replace(tmp, dest, destinationBackupFileName: null); return; }
                    catch (PlatformNotSupportedException) { }
                    File.Move(tmp, dest, overwrite: true);
                }
                else
                    File.Move(tmp, dest, overwrite: true);
                return;
            }
            catch (Exception ex) when (IsLock(ex) && attempt < retries)
            {
                last = ex;
                Thread.Sleep(25 * (attempt + 1));
            }
        }
        if (last is not null) throw last;
    }
}
