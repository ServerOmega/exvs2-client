using System.Text;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-23] A stable id for this Client install, kept in the data folder as <c>install.id</c>.
/// The web UI uses it to scope the browser's Recent cards list so two Clients served at the same
/// 127.0.0.1 origin do not share it. Generated once; never derived from secrets, paths or names.
/// </summary>
public static class ClientInstallId
{
    public const string FileName = "install.id";

    /// <summary>Read the saved id, or create and persist a new one.</summary>
    public static string LoadOrCreate(string dataDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, FileName);
        if (TryRead(path, out var existing)) return existing;

        var id = NewId();
        try
        {
            var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var f = new FileStream(path, opts))
            using (var w = new StreamWriter(f, new UTF8Encoding(false))) w.Write(id);
            return id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (TryRead(path, out var raced)) return raced;
        }

        // The file was missing or invalid and CreateNew failed (invalid leftover, or no write access).
        try { File.WriteAllText(path, id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return id;
    }

    /// <summary>32 hex characters (a Guid "N"), nothing else.</summary>
    public static bool Valid(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.Length != 32) return false;
        foreach (var c in s) if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    internal static string NewId() => Guid.NewGuid().ToString("N");

    static bool TryRead(string path, out string id)
    {
        id = "";
        try
        {
            if (!File.Exists(path)) return false;
            var t = File.ReadAllText(path).Trim();
            if (!Valid(t)) return false;
            id = t;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
