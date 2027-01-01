using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Web;

/// <summary>Client-only settings, separate from the game server's config. No passwords or tokens here.</summary>
public sealed class ClientSettings
{
    public string Name { get; set; } = "EXVS2 Client";
    public bool SetupComplete { get; set; }
    public bool OpenSetupInBrowser { get; set; } = true;
    /// <summary>[2026-11-21] Setup wizard progress: the step the operator is on and which were saved or skipped. Cleared on Finish.</summary>
    public SetupProgress SetupProgress { get; set; } = new();
    /// <summary>[2026-11-19] Open the web UI in the default browser when the desktop Client starts (not on a second launch or a restart).</summary>
    public bool OpenWebOnStart { get; set; } = true;
    /// <summary>[2026-12-01 EXV-114] Where the desktop Client shows the web UI: "window" (default, the Client's own window on the
    /// system web view: WebView2 on Windows, WebKitGTK / WPE on Linux; or on Linux a window of an already-installed browser
    /// when WebKitGTK isn't there) or "browser" (the default browser, as before). Anything else reads as "window". The
    /// default browser is still used when no window can start.</summary>
    public string WebUiMode { get => _webUiMode; set => _webUiMode = NormalizeWebUiMode(value); }
    private string _webUiMode = WebUiWindow;
    public const string WebUiWindow = "window", WebUiBrowser = "browser";
    public static string NormalizeWebUiMode(string? v) => string.Equals(v?.Trim(), WebUiBrowser, StringComparison.OrdinalIgnoreCase) ? WebUiBrowser : WebUiWindow;
    /// <summary>[2026-12-01 web-UI-only Client] Closing the Client's window: true (default) keeps the Client running in the
    /// tray (card server, LM and cabs stay up); false quits the Client.</summary>
    public bool CloseToTray { get; set; } = true;
    /// <summary>[2026-11-24] Start the LM (built-in stand-in, Official, Lite, or Custom) when the desktop Client starts. Off: leave it stopped until Start LM is used. Default on, so current behavior is unchanged.</summary>
    public bool StartLmOnStart { get; set; } = true;
    /// <summary>[2026-12-13 Home facelift] Home page cards, order and columns (Customize on Home). Normalized on read.</summary>
    public HomeLayout HomeLayout { get => _homeLayout; set => _homeLayout = HomeLayout.Normalize(value); }
    private HomeLayout _homeLayout = HomeLayout.Default();
    /// <summary>[2026-11-19] Old desktop Client window: Log section shown or folded. [2026-12-01] Retired with that window (the Home page's log has its own Hide); kept so client.json still reads.</summary>
    public bool ShowLog { get; set; } = true;
    /// <summary>[2026-11-19] Feature flag: Custom rooms on My card (needs a matchmaker with the /tag/rooms registry).</summary>
    public bool CustomRooms { get; set; } = true;
    /// <summary>[2026-11-19] Friends and Teams sections on My card.</summary>
    public bool Friends { get; set; } = true;
    public bool Teams { get; set; } = true;
    /// <summary>[2026-11-19] Off: only the operator can download replay files. On: signed-in card owners too.</summary>
    public bool ReplayDownloadsForOwners { get; set; }
    /// <summary>[2026-11-19] Accept replay and result-screenshot uploads from cabs (data/uploads). Off by default.</summary>
    public bool CabUploads { get; set; }
    /// <summary>Bounded normalization of existing hook continuation logs; saved explicit false remains off.</summary>
    public bool ContinueHookDiagnostics { get; set; } = true;
    /// <summary>[2026-11-25 class-rank] Class promotion and demotion judged by this Client from class match results
    /// (Core/Cards/ClassProgression.cs). [2026-12-17] Always on: the setting was removed and a saved value (true or false) is
    /// ignored. Kept only so older client.json files still load.</summary>
    public bool ClassProgression { get; set; } = true;
    /// <summary>[2026-11-24 security audit M8] Off (default): the game/web port answers on 127.0.0.1 only while every
    /// cab's Server= is loopback. On: it answers on the address in cardserver.json (0.0.0.0 = the LAN). Needs a restart.</summary>
    public bool LanWebAccess { get; set; }
    /// <summary>[2026-12-05] Ask the router (UPnP, PCP, NAT-PMP) to open each running cab's game UDP port, and remove it when the cab
    /// stops. On by default; no administrator rights, no system change. docs/ROUTER-PORTS.md.</summary>
    public bool RouterPortMap { get; set; } = true;
    public LmSettings Lm { get; set; } = new();
    /// <summary>[2026-11-20] Setup's "Game patches" answer: folders added later get the hook DLL with these switches.</summary>
    public HookPatchChoice HookPatches { get; set; } = new();
    /// <summary>Copy third-party / other proxy DLLs (XINPUT, DirectInput, Direct3D) that aren't ours into exvs2-backups/ before they are replaced. Default on.</summary>
    public bool BackupOtherHooks { get; set; } = true;
    /// <summary>[2026-12-02 item 15] Advanced, operator only: lets this Client's cabs use netcode values other than the
    /// shared profile (testing). Off: every cab gets <see cref="Exvs2.CardServer.Local.GameFiles.HookDllSettings.NetcodeProfile"/>.</summary>
    public bool NetcodeUnlocked { get; set; }
    /// <summary>Micro duplicate sends (MicroDupSendMs). On by default: every start writes auto. Off: every start writes 0, and that choice stays.</summary>
    public bool MicroDupSend { get; set; } = true;
    /// <summary>Shared input delay (SharedInputDelay). Off by default: every start writes 0. On: every start writes 1, and that choice stays.</summary>
    public bool SharedInputDelay { get; set; } = false;
    /// <summary>Client-wide preferred maximum estimated player-to-player RTT; 0 means Any.</summary>
    public int MaxP2PPingMs { get; set; }
    /// <summary>Copy a game folder's existing configs into exvs2-backups/ before the Client writes its own. Default on.</summary>
    public bool BackupConfigs { get; set; } = true;
    /// <summary>How many catalogued hook or config copies of each kind to keep in a folder. 0 (default) keeps every copy; a positive number is an explicit cap and is the only time old backups are removed.</summary>
    public int BackupKeep { get; set; }
    /// <summary>[2026-11-22] Web UI language for this Client: "" follows each browser's language, else en, ja, zh-Hant,
    /// zh-Hans, ko, es or pt (<see cref="ClientI18n.Locales"/>). A browser's own pick (language menu in the top bar) wins.</summary>
    public string Language { get; set; } = "";
    /// <summary>[2026-11-23] Web UI look for this Client: "" (VS Mobile, the default) or one of <see cref="ClientSkins.Skins"/>.
    /// A browser's own pick (the theme menu in the top bar) wins. Colors only: no setting changes what a page does.</summary>
    public string UiSkin { get; set; } = "";
    /// <summary>[2026-11-24] Web UI animations for this Client: "" (Auto, the default), "on" or "off"
    /// (<see cref="ClientMotion.Modes"/>). Auto follows the device's prefers-reduced-motion (short fades when
    /// it asks to reduce motion). On plays the full animations anyway. A browser's own pick in Settings wins.</summary>
    public string UiMotion { get; set; } = "";
    public bool DiscordPresence { get; set; } = true;
    /// <summary>Optional Discord Application ID override. Empty = the built-in id (<see cref="Exvs2.CardServer.Local.Presence.DiscordPresence.DefaultAppId"/>).</summary>
    public string DiscordAppId { get; set; } = "";
    public bool Notifications { get; set; }
    public bool RestartNeeded { get; set; }
    public Exvs2.CardServer.Local.Update.UpdateSettings Update { get; set; } = new();
    /// <summary>Private folder of operator-supplied patch files. Empty = {data dir}/patches. Never ships with this program.</summary>
    public string PatchesDir { get; set; } = "";
    /// <summary>[2026-11-19] Folder with the old web UI's pictures (images/) and name lists (data/), e.g. the old card
    /// server's wwwroot. Empty = detect it. Pictures are only read from here at runtime; none ship with the Client.</summary>
    public string ImageFolder { get; set; } = "";
    /// <summary>[2026-11-19] The old card server folder the last import read (for detecting the image folder).</summary>
    public string OldServerFolder { get; set; } = "";
    public static readonly JsonSerializerOptions Json = new(ServerConfig.JsonOptions) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    public static ClientSettings Load(string dataDir)
    {
        var f = Path.Combine(dataDir, "client.json");
        if (!File.Exists(f)) return new();
        try
        {
            var s = JsonSerializer.Deserialize<ClientSettings>(File.ReadAllText(f), Json) ?? new();
            s.SetupProgress = SetupWizard.Migrate(s.SetupProgress);
            var was = s.Update.Channel;
            s.Update.NormalizeChannel();
            if (s.Update.Channel != was)
            {
                try { s.Save(dataDir); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return s;
        }
        catch (JsonException)
        {
            try
            {
                var bak = f + ".bak";
                if (File.Exists(bak))
                {
                    var s = JsonSerializer.Deserialize<ClientSettings>(File.ReadAllText(bak), Json);
                    if (s is not null) return s;
                }
            }
            catch (Exception) { }
            return new();
        }
    }

    public void Save(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var f = Path.Combine(dataDir, "client.json");
        AtomicSettings.Write(f, JsonSerializer.Serialize(this, Json));
    }
}

public static class AtomicSettings
{
    /// <summary>Temp file + rename. <paramref name="backup"/>: keep one <c>file.bak</c> of the previous text when it
    /// actually changes (line endings and a UTF-8 BOM do not count). Machine-written files (caches) pass false: no backup.</summary>
    public static void Write(string path, string text, bool backup = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var next = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
        if (File.Exists(path))
        {
            try
            {
                var existing = File.ReadAllBytes(path);
                if (SidecarBackup.Same(existing, next)) return;
                if (backup) WriteAtomic(path + SidecarBackup.Suffix, existing);
            }
            catch (IOException) { }
        }
        WriteAtomic(path, next);
    }

    static void WriteAtomic(string path, byte[] bytes)
    {
        var tmp = path + ".tmp";
        var opts = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var f = new FileStream(tmp, opts)) f.Write(bytes);
        File.Move(tmp, path, true);
    }

    /// <summary>[2026-11-20] Deletes leftover "<paramref name="fileName"/>.bak-web-*" files in <paramref name="dir"/>,
    /// keeping the newest <paramref name="keep"/>. Returns how many were deleted.</summary>
    public static int PruneBackups(string dir, string fileName, int keep = 1)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            var n = 0;
            foreach (var old in Directory.GetFiles(dir, fileName + ".bak-web-*").OrderDescending().Skip(Math.Max(0, keep)))
            {
                try { File.Delete(old); n++; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return n;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }
}

/// <summary>[2026-11-20] Optional hook patches for newly added game folders. The hook DLL is always installed when the Client has a bundled hook (required for online play). Install = false: optional patches off. Default: all on.</summary>
public sealed class HookPatchChoice
{
    public bool Install { get; set; } = true;
    public bool PairKeepSearching { get; set; } = true;
    public bool FreePlayNoEnd { get; set; } = true;
    public bool DynamicInputDelay { get; set; } = true;

    /// <summary>The ini switches (key → on) for <see cref="Exvs2.CardServer.Local.GameFiles.HookDllSettings.DefaultIni"/>.</summary>
    public Dictionary<string, bool> Switches() => new()
    {
        ["PairKeepSearching"] = PairKeepSearching, ["FreePlayNoEnd"] = FreePlayNoEnd, ["DynamicInputDelay"] = DynamicInputDelay,
    };
    /// <summary>Installs anything: picking every switch off is the same as "none".</summary>
    public bool Any => Install && (PairKeepSearching || FreePlayNoEnd || DynamicInputDelay);
}
