namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>[2026-11-22] Backup file names (".bak-web-yyyyMMdd-HHmmss-fff" etc.) can collide when two backups of the same file
/// happen within one millisecond (or under a fixed test clock). <see cref="Unique"/> returns the name as-is when it is free,
/// otherwise appends "-2", "-3", ... so an existing backup is never overwritten and the copy never throws.
/// The suffix keeps ordinal sort order: "…-123" &lt; "…-123-2" &lt; "…-124".</summary>
public static class BackupNames
{
    public static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        for (var i = 2; ; i++)
        {
            var p = path + "-" + i;
            if (!File.Exists(p)) return p;
        }
    }
}
