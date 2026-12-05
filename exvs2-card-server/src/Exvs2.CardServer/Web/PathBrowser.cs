namespace Exvs2.CardServer.Web;

/// <summary>Lists one folder for the in-page Browse dialog (operator only). Names only; nothing is read or opened.</summary>
public static class PathBrowser
{
    public const int MaxEntries = 2000;

    public sealed record Entry(string Name, string Path, bool Dir);
    public sealed record Listing(string Path, string? Parent, IReadOnlyList<Entry> Entries, bool Truncated, string? Message);

    public static Listing List(string? path)
    {
        path = (path ?? "").Trim().Trim('"');
        if (path.Length == 0) return Roots();
        string full;
        try { full = System.IO.Path.GetFullPath(path); } catch { return Roots("That isn't a valid path."); }
        if (File.Exists(full)) full = System.IO.Path.GetDirectoryName(full) ?? full;
        if (!Directory.Exists(full)) return Roots("That folder doesn't exist.");
        var parent = Directory.GetParent(full)?.FullName;
        var list = new List<Entry>();
        string? msg = null;
        try
        {
            var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System, RecurseSubdirectories = false };
            foreach (var d in Directory.EnumerateDirectories(full, "*", opts).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                list.Add(new Entry(System.IO.Path.GetFileName(d), d, true));
            foreach (var f in Directory.EnumerateFiles(full, "*", opts).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                list.Add(new Entry(System.IO.Path.GetFileName(f), f, false));
        }
        catch (UnauthorizedAccessException) { msg = "This folder can't be opened (no permission)."; }
        catch (IOException e) { msg = e.Message; }
        bool cut = list.Count > MaxEntries;
        return new Listing(full, parent ?? "", cut ? list.Take(MaxEntries).ToList() : list, cut, msg);
    }

    static Listing Roots(string? msg = null)
    {
        var roots = new List<Entry>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var d in DriveInfo.GetDrives())
                try { if (d.IsReady) roots.Add(new Entry(d.Name, d.RootDirectory.FullName, true)); } catch { }
        }
        else roots.Add(new Entry("/", "/", true));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0 && Directory.Exists(home)) roots.Add(new Entry("Home (" + home + ")", home, true));
        return new Listing("", null, roots, false, msg);
    }
}
