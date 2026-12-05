using Exvs2.CardServer.Local.Update;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-04] Install and "go back" only plan the change now; the update helper carries it out after the Client closes.
/// Tests that check the files run the helper's step right after.</summary>
internal static class UpdaterTestExtensions
{
    public static string? InstallAndApply(this Updater u) => u.Install() ?? UpdateApply.Apply(u.AppDir, u.DataDir);
    public static string? RollbackAndApply(this Updater u) => u.Rollback() ?? UpdateApply.Apply(u.AppDir, u.DataDir);
}
