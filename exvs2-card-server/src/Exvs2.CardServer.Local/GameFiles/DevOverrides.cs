namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-10] Whether this build reads the local test override files for the game exe (<c>data/dev-exe-override.json</c>), the hook
/// DLL (<c>data/dev-hook-override.json</c>) and bngrw.dll (<c>data/dev-cardreader-override.json</c>). Only dev builds do: Debug, or
/// <c>-p:DevFileOverrides=true</c>. A Release build (every release package is built <c>-c Release</c>) never reads them, so a file in the
/// data folder can't let a modified game exe, an unapproved hook DLL or an unsupported bngrw.dll online: a modified exe always keeps the
/// cab offline.
/// </summary>
public static class DevOverrides
{
    /// <summary>True only in a build compiled with <c>EXVS2_DEV_FILE_OVERRIDES</c>.</summary>
    public static bool HonoredInThisBuild =>
#if EXVS2_DEV_FILE_OVERRIDES
        true;
#else
        false;
#endif
}
