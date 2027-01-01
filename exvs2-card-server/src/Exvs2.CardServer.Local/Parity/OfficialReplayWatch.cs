using Exvs2LmStandin.Replays;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// Watch a replay with the official LM: verify the file, place it in the LM folder and each cab folder
/// (list entry first, old list backed up), write the one-shot auto-replay flag, then start
/// <c>vsac29_Release_LM.exe</c>. The official LM plays local replays itself; no cab needs to start.
/// </summary>
public static class OfficialReplayWatch
{
    public const string FlagFileName = "lm_auto_replay.flag";
    public const string ReadyText = "Official LM is running. The replay should start automatically in the LM window. If it doesn't, open Replay → Local in the LM and pick the first entry.";

    /// <summary>Full path of the one-shot flag next to the official LM exe.</summary>
    public static string FlagPath(string lmFolder) => Path.Combine(lmFolder, FlagFileName);

    /// <summary>Deletes a leftover auto-replay flag. Missing file is fine.</summary>
    public static void ClearAutoReplayFlag(string lmFolder)
    {
        var path = FlagPath(lmFolder);
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Deletes any stale flag, then writes a new one-shot flag with a timestamp and the replay file name.</summary>
    public static void WriteAutoReplayFlag(string lmFolder, string replayFile)
    {
        ClearAutoReplayFlag(lmFolder);
        var path = FlagPath(lmFolder);
        var json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["writtenAt"] = DateTimeOffset.UtcNow.ToString("o"),
            ["file"] = Path.GetFileName(replayFile) ?? "",
        });
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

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
