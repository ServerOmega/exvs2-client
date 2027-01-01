using System.Text.Json;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-05] One-time fix for cabs whose Client card was made (minted) but never really played. Until the Client could
/// match the game's pcb id (prefix + serial), the game kept signing in with the folder's card.ini card, so that card holds
/// the profile and stats, while the minted Client card was never seen by the card server. Once the Client card took over,
/// the cab showed up as a brand-new card. For each cab, once: when the cab uses its Client card, that card has no profile on
/// this card server, and the folder's card.ini card does have one, the folder card becomes the cab's Client card (the
/// minted one stays in Your cards and as the Undo card). Nothing is deleted, card.ini is only read, and no stats move.
/// </summary>
public static class FolderCardAdopt
{
    public const string MarkerFile = "folder-card-adopt.json";

    public sealed record Note(string FolderId, string Cab, string Message);

    /// <param name="onServer">True when the card server has a profile for this card (by its derived uid).</param>
    /// <param name="markerDir">Where the once-per-cab marker is kept.</param>
    public static IReadOnlyList<Note> Run(string markerDir, IReadOnlyList<GameFolderEntry> folders, CabCardStore store, Func<CardIdentity, bool> onServer,
        Func<string, CardIdentity?>? readFolder = null)
    {
        readFolder ??= CardIdentity.ReadFolder;
        var file = Path.Combine(markerDir, MarkerFile);
        var done = Load(file);
        var notes = new List<Note>();
        var changed = false;
        CardIdentity? Active(GameFolderEntry f) => store.Get(f.Id) is { UseClientCard: true } ? store.Identity(f.Id) : SafeRead(readFolder, f.Path);
        foreach (var f in folders)
        {
            if (done.Contains(f.Id)) continue;
            bool clientHas, folderHas;
            CardIdentity? cur, folder;
            try
            {
                if (store.Get(f.Id) is not { UseClientCard: true }) { done.Add(f.Id); changed = true; continue; }
                cur = store.Identity(f.Id);
                folder = SafeRead(readFolder, f.Path);
                if (cur is null || folder is not { Valid: true } || folder.SameCard(cur)) { done.Add(f.Id); changed = true; continue; }
                clientHas = onServer(cur);
                folderHas = onServer(folder);
            }
            catch (Exception) { continue; }   // card server not readable now: look again next start
            if (!clientHas && folderHas)
            {
                var folderCard = folder;
                if (folders.Where(o => o.Id != f.Id).Any(o => Active(o) is { } k && k.SameCard(folderCard)))
                {
                    notes.Add(new(f.Id, f.Name, $"{f.Name}: its game folder card has the profile, but that card is in another cab now. Nothing was changed."));
                    continue;   // try again next start, once that card is free
                }
                store.Assign(f.Id, folderCard);
                notes.Add(new(f.Id, f.Name, $"{f.Name} now uses its game folder card ({folderCard.Masked}) as its Client card, because that card has its profile and stats. The unused Client card ({cur.Masked}) is kept in Your cards and for Undo."));
            }
            done.Add(f.Id); changed = true;
        }
        if (changed) Save(file, done);
        return notes;
    }

    static CardIdentity? SafeRead(Func<string, CardIdentity?> read, string path)
    {
        try { return read(path); } catch (Exception) { return null; }
    }

    static HashSet<string> Load(string file)
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(file)) ?? new() : new(); }
        catch (Exception) { return new(); }
    }

    static void Save(string file, HashSet<string> done)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(done.OrderBy(x => x, StringComparer.Ordinal)));
            File.Move(tmp, file, true);
        }
        catch (Exception) { }
    }
}
