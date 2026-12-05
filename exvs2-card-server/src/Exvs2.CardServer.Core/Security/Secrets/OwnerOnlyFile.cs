using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Exvs2.CardServer.Core.Security.Secrets;

/// <summary>
/// [2026-11-27 plan §7] Writes a file only the current user can open, atomically (temp file in the same folder, then
/// rename). Linux/macOS: mode 0600. Windows: an ACL with only the current user (full control) and inheritance removed.
/// If the Windows ACL tighten fails (stripped Windows, missing privilege, Controlled Folder Access), the file is still
/// kept and a warning is logged: losing the value is worse than a slightly weaker ACL on a file the user just created.
/// </summary>
public static class OwnerOnlyFile
{
    /// <summary>Called with a short warning (never file contents). Tests and the Client log hook this.</summary>
    public static Action<string>? Log { get; set; }

    /// <summary>Tests: replace the Windows ACL step (can throw). Null uses the real <see cref="RestrictToCurrentUser"/>.</summary>
    internal static Action<string>? RestrictOverride { get; set; }

    public static void WriteAllText(string path, string content) => WriteAllBytes(path, new UTF8Encoding(false).GetBytes(content));

    public static void WriteAllBytes(string path, byte[] content)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, "." + Path.GetFileName(full) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var fs = new FileStream(tmp, opts)) { fs.Write(content); fs.Flush(true); }
            TryTightenAcl(tmp);
            File.Move(tmp, full, overwrite: true);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(full, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    static void TryTightenAcl(string path)
    {
        if (RestrictOverride is not null)
        {
            try { RestrictOverride(path); }
            catch (Exception ex) when (IsAclTightenFailure(ex))
            {
                Log?.Invoke("Couldn't make the file owner-only (" + ex.GetType().Name + "); it was still written.");
            }
            return;
        }
        if (!OperatingSystem.IsWindows()) return;
        try { RestrictToCurrentUser(path); }
        catch (Exception ex) when (IsAclTightenFailure(ex))
        {
            Log?.Invoke("Couldn't make the file owner-only (" + ex.GetType().Name + "); it was still written.");
        }
    }

    static bool IsAclTightenFailure(Exception ex) =>
        ex is UnauthorizedAccessException or IOException or InvalidOperationException
            or NotSupportedException or PlatformNotSupportedException
            || ex.GetType().Name is "PrivilegeNotHeldException" or "IdentityNotMappedException";

    /// <summary>Copy a file keeping it owner-only (used for the one-time pre-migration backup).</summary>
    public static void Copy(string from, string to) => WriteAllBytes(to, File.ReadAllBytes(from));

    [SupportedOSPlatform("windows")]
    public static void RestrictToCurrentUser(string path)
    {
        var me = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No current user SID");
        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        // SetOwner often needs SeTakeOwnershipPrivilege / SeRestorePrivilege and can fail on locked-down Windows
        // even when the current user already owns a file they just created. The DACL is the part that matters.
        try { sec.SetOwner(me); }
        catch (Exception ex) when (IsAclTightenFailure(ex)) { }
        sec.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(sec);
    }

    /// <summary>True when only the owner can read the file (Unix mode check; on Windows, every allow rule is for the current user).</summary>
    public static bool IsOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var me = WindowsIdentity.GetCurrent().User;
            var rules = new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule r in rules) if (r.AccessControlType == AccessControlType.Allow && !r.IdentityReference.Equals(me)) return false;
            return true;
        }
        var m = File.GetUnixFileMode(path);
        return (m & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0;
    }
}
