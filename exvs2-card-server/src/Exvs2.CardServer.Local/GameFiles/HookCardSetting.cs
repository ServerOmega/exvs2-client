using System.Text.Json;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-05] "Use my Client card in this cab" (per cab, on by default). Off: the Client gives that cab no card handoff
/// and writes ClientCard=0 to its xinput-hook.ini, so the game reads the folder's card.ini through its own card reader.
/// On: handoff as usual and ClientCard=1. Only the cabs turned off are stored (card-vault/hook-card-off.json).
/// </summary>
public sealed class HookCardSetting
{
    public const string HookKey = "ClientCard";
    readonly string _file;
    readonly object _gate = new();

    public HookCardSetting(string dataDir)
    {
        var dir = Path.Combine(dataDir, "card-vault");
        Directory.CreateDirectory(dir);
        _file = Path.Combine(dir, "hook-card-off.json");
    }

    HashSet<string> Load()
    {
        try { return File.Exists(_file) ? new HashSet<string>(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_file)) ?? new(), StringComparer.Ordinal) : new(StringComparer.Ordinal); }
        catch (JsonException) { return new(StringComparer.Ordinal); }   // damaged file: back to the default (on)
    }

    /// <summary>True unless this cab was turned off.</summary>
    public bool On(string folderId) { lock (_gate) return !Load().Contains(folderId); }

    public void Set(string folderId, bool on)
    {
        lock (_gate)
        {
            var off = Load();
            if (on ? !off.Remove(folderId) : !off.Add(folderId)) return;
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(off.OrderBy(x => x, StringComparer.Ordinal).ToList()));
            File.Move(tmp, _file, true);
        }
    }

    /// <summary>Saves the choice, then writes ClientCard to the cab's xinput-hook.ini (backed up first). The choice is kept
    /// even when the ini can't be written (no handoff alone already leaves card.ini to the game). Returns one plain line.</summary>
    public string Apply(GameFolderEntry cab, bool on, HookDllSettings? hooks)
    {
        Set(cab.Id, on);
        var what = on ? $"{cab.Name} uses your Client card." : $"{cab.Name} reads card.ini from its game folder.";
        if (hooks is null) return what;
        try { hooks.SetValue(cab.Path, HookKey, on ? "1" : "0"); return what + " It applies the next time the cab starts."; }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
        { return what + " xinput-hook.ini could not be changed: " + ex.Message; }
    }
}
