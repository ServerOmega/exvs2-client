using Exvs2LmStandin.Replays;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// Watch a replay with the official LM: verify the file, place it in the LM folder and each cab folder
/// (list entry first, old list backed up), then the Client starts <c>vsac29_Release_LM.exe</c>.
/// The game still uses its own Replay → Local menu; this match is the first entry.
/// </summary>
public static class OfficialReplayWatch
{
    public const string ReadyText = "Official LM is running. Start one cab with Play, then in the game open Replay → Local. This match is the first replay in the list.";

    /// <summary>Reads and checks one replay file (svd1 SHA-1, CRC-64, zlib, battle info). Throws with a plain reason.</summary>
    public static byte[] LoadAndVerify(string path)
    {
        byte[] bytes;
        try { bytes = ReplayStore.ReadFile(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ReplayFormatException)
        { throw new ReplayFormatException("That replay couldn't be read. Nothing was changed."); }
        Verify(bytes);
        return bytes;
    }

    public static void Verify(byte[] fileOrBody)
    {
        byte[] body;
        try
        {
            try { body = Svd1.Unwrap(fileOrBody); }
            catch (Svd1Exception) { body = fileOrBody; }
            var json = Svd1.Json(body);
            if (ReplayPayload.Parse(json) is null) throw new ReplayFormatException("That file isn't a replay. Nothing was changed.");
        }
        catch (Svd1Exception)
        { throw new ReplayFormatException("That replay couldn't be read. Nothing was changed."); }
        catch (System.Text.Json.JsonException)
        { throw new ReplayFormatException("That replay couldn't be read. Nothing was changed."); }
    }

    /// <summary>Places the replay in one game or LM folder. The list is left unchanged when it fails its checks.</summary>
    public static ReplayStoreWriter.ReplayPlaceResult Place(string folder, byte[] fileBytes, string? preferredName, string backupDir)
    {
        var writer = new ReplayStoreWriter(folder) { BackupDir = backupDir };
        return writer.PlaceForWatch(fileBytes, preferredName);
    }
}
