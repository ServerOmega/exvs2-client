using Exvs2.CardServer.Core.Config;

namespace Exvs2.CardServer.Local.Update;

/// <summary>
/// [2026-12-10 update banner] What the big "new version" banner at the top of the web UI shows, worked out from the update
/// check's status. Words and versions only: no paths, addresses or secrets.
/// </summary>
/// <param name="Show">A newer Client release is known (and the banner setting is on).</param>
/// <param name="Version">The newer version, without a "v".</param>
/// <param name="Action">"update" (this copy updates itself), "wait" (the update is being installed) or "instructions"
/// (this copy can't replace itself: AppImage, Flatpak, AUR / distro package, developer build).</param>
/// <param name="State">The update state the banner was worked out from (available, downloading, ready, installing).</param>
/// <param name="Package">portable, appimage, flatpak, pacman or system.</param>
/// <param name="How">For "instructions": appimage, flatpak, pacman, system or dev; null otherwise.</param>
/// <param name="Command">For flatpak / pacman: the one command that updates it.</param>
/// <param name="Page">The release page from the (signed or GitHub) feed, when it gives one and it is https.</param>
/// <param name="Offline">[2026-12-13] This Client is out of date, so online play is off until it is updated (see <see cref="OutdatedClient"/>).
/// The banner then can't be dismissed. <paramref name="Version"/> may be null (a matchmaker said so, but no newer release is known); the
/// <paramref name="Action"/> is then "updates" (open the Updates page).</param>
public sealed record UpdateBannerState(bool Show, string? Version, string Action, string State, string Package, string? How, string? Command, string? Page, bool Offline = false)
{
    public static readonly UpdateBannerState Hidden = new(false, null, "none", "idle", "portable", null, null, null);
}

public static class UpdateBanner
{
    public const string ActUpdate = "update", ActWait = "wait", ActInstructions = "instructions", ActUpdates = "updates";

    /// <summary>
    /// [2026-12-13] The banner for an out-of-date Client (online play is off): the normal banner for the newer release marked
    /// <see cref="UpdateBannerState.Offline"/>, shown whatever the "Show a banner" setting says (the player has to know why online play is
    /// off). With no newer release known (a matchmaker refused this version), a banner that opens the Updates page.
    /// </summary>
    public static UpdateBannerState ForOutdated(UpdateBannerState normal, OutdatedState outdated, string package)
    {
        if (!outdated.Active) return normal;
        if (normal.Show) return normal with { Offline = true };
        return new(true, outdated.Version, ActUpdates, "available", package, null, null, null, Offline: true);
    }

    /// <summary>
    /// The banner shows when the check found a Client release newer than this one: states available, downloading and ready,
    /// and installing (then it only says it is updating). Never for hook-only releases, never when Updates are Off or the
    /// "Show a banner" setting is off, and never when the found version isn't actually newer.
    /// </summary>
    public static UpdateBannerState Compute(UpdateStatus? st, AppVersion current, bool notify, bool updatesOff, bool selfUpdate, AppInstall install)
    {
        var kind = install.KindName;
        if (st is null || !notify || updatesOff || st.Available is null) return UpdateBannerState.Hidden with { Package = kind };
        if (st.State is not (UpdateState.Available or UpdateState.Downloading or UpdateState.Ready or UpdateState.Installing))
            return UpdateBannerState.Hidden with { Package = kind };
        if (!AppVersion.TryParse(st.Available, out var newer) || !(newer > current)) return UpdateBannerState.Hidden with { Package = kind };
        string action;
        string? how = null, command = null;
        if (st.State == UpdateState.Installing) action = ActWait;
        else if (selfUpdate && !install.IsPackaged) action = ActUpdate;
        else
        {
            action = ActInstructions;
            how = install.IsPackaged ? kind : "dev";
            command = install.Kind is PackageKind.Flatpak or PackageKind.Pacman ? install.UpdateCommand : null;
        }
        var page = Uri.TryCreate(st.Page, UriKind.Absolute, out var p) && p.Scheme == Uri.UriSchemeHttps ? st.Page : null;
        return new(true, newer.ToString(), action, st.State.ToString().ToLowerInvariant(), kind, how, command, page);
    }
}
