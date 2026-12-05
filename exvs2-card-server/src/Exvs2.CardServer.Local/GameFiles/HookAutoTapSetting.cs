using System.Text.Json;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-05] "Tap my card automatically" (per cab, off by default). On: the hook taps the Client card after a short
/// wait. Off: the player taps with the same key or button the card reader already uses, and the hook then gives the
/// game the Client card. Only the cabs turned on are stored (card-vault/hook-auto-tap-on.json). A change applies at
/// the next card read (or at the next tap when this is off).
/// </summary>
public sealed class HookAutoTapSetting
{
    public const string HookKey = "ClientCardAutoTap";
    readonly string _file;
    readonly object _gate = new();

    public HookAutoTapSetting(string dataDir)
    {
        var dir = Path.Combine(dataDir, "card-vault");
        Directory.CreateDirectory(dir);
        _file = Path.Combine(dir, "hook-auto-tap-on.json");
    }

    HashSet<string> Load()
    {
        try { return File.Exists(_file) ? new HashSet<string>(JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_file)) ?? new(), StringComparer.Ordinal) : new(StringComparer.Ordinal); }
        catch (JsonException) { return new(StringComparer.Ordinal); }
    }

    /// <summary>True only when this cab was turned on (default is off).</summary>
    public bool On(string folderId) { lock (_gate) return Load().Contains(folderId); }

    public void Set(string folderId, bool on)
    {
        lock (_gate)
        {
            var onSet = Load();
            if (on ? !onSet.Add(folderId) : !onSet.Remove(folderId)) return;
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(onSet.OrderBy(x => x, StringComparer.Ordinal).ToList()));
            File.Move(tmp, _file, true);
        }
    }

    /// <summary>Saves the choice, then writes ClientCardAutoTap to the cab's xinput-hook.ini (backed up first). A running
    /// cab applies it at the next card read. Returns one plain line.</summary>
    public string Apply(GameFolderEntry cab, bool on, HookDllSettings? hooks)
    {
        Set(cab.Id, on);
        var what = on ? $"{cab.Name} taps your Client card automatically." : $"{cab.Name} waits for the usual card tap.";
        if (hooks is null) return what + " " + CabCardStore.LiveNote;
        try { hooks.SetValue(cab.Path, HookKey, on ? "1" : "0"); return what + " " + CabCardStore.LiveNote; }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
        { return what + " xinput-hook.ini could not be changed: " + ex.Message; }
    }
}
