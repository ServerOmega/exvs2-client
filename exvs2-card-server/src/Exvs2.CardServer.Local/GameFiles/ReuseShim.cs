using System.Diagnostics;
using System.Reflection;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-11-28] Linux: finds (or builds) <c>libexvs2reuse.so</c>, the small LD_PRELOAD shim that lets a cab and the
/// stand-in LM share UDP 48000/49000 on one PC under Wine/Proton (source: native/linux/exvs2reuse/exvs2reuse.c, no game data).
/// Without it every launch shows 21-01. Order: the release pack's <c>native/</c> folder next to the program, then a copy
/// already built into the data folder, then (once per run, if <c>cc</c> exists) built from the embedded source into
/// <c>data/native/</c>. Returns null when none works; the launch still proceeds and says so.
/// </summary>
public static class ReuseShim
{
    public const string FileName = "libexvs2reuse.so";
    private static int _triedBuild;

    public static string? Locate(string[] programDirs, string dataDir, Func<string, string, bool>? compile = null, bool allowBuild = true)
    {
        if (OperatingSystem.IsWindows()) return null;
        foreach (var d in programDirs)
        {
            if (string.IsNullOrWhiteSpace(d)) continue;
            var p = Path.Combine(d, "native", FileName);
            if (!File.Exists(p)) continue;
            // [2026-11-29] Flatpak: the program folder is /app, which the host Proton process can't read.
            // Copy the shim into the data folder (under the real home) and preload that path instead.
            if (HostProcess.InFlatpak && !string.IsNullOrWhiteSpace(dataDir))
            {
                var dest = Path.Combine(dataDir, "native", FileName);
                if (TryCopy(p, dest)) return dest;
            }
            return p;
        }
        var built = Path.Combine(dataDir, "native", FileName);
        if (File.Exists(built)) return built;
        if (!allowBuild || Interlocked.Exchange(ref _triedBuild, 1) == 1) return null;
        return Build(dataDir, compile ?? Compile) ? built : null;
    }

    /// <summary>Test seam: allow another build attempt in this process.</summary>
    internal static void ResetBuildAttempt() => Interlocked.Exchange(ref _triedBuild, 0);

    static bool TryCopy(string src, string dest)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (File.Exists(dest) && new FileInfo(dest).Length == new FileInfo(src).Length) return true;
            var tmp = dest + ".tmp";
            File.Copy(src, tmp, overwrite: true);
            File.Move(tmp, dest, overwrite: true);
            return File.Exists(dest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }


    internal static bool Build(string dataDir, Func<string, string, bool> compile)
    {
        try
        {
            using var s = typeof(ReuseShim).Assembly.GetManifestResourceStream("exvs2reuse.c");
            if (s is null) return false;
            var dir = Path.Combine(dataDir, "native");
            Directory.CreateDirectory(dir);
            var src = Path.Combine(dir, "exvs2reuse.c");
            using (var f = File.Create(src)) s.CopyTo(f);
            var tmp = Path.Combine(dir, FileName + ".tmp");
            if (!compile(src, tmp) || !File.Exists(tmp)) { try { File.Delete(tmp); } catch (IOException) { } return false; }
            File.Move(tmp, Path.Combine(dir, FileName), true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool Compile(string src, string output)
    {
        foreach (var cc in new[] { "cc", "gcc" })
        {
            try
            {
                var psi = new ProcessStartInfo(cc) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
                foreach (var a in new[] { "-shared", "-fPIC", "-O2", "-o", output, src, "-ldl" }) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi);
                if (p is null) continue;
                p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd();
                if (!p.WaitForExit(30000)) { try { p.Kill(true); } catch (InvalidOperationException) { } continue; }
                if (p.ExitCode == 0) return true;
            }
            catch (System.ComponentModel.Win32Exception) { }
        }
        return false;
    }

    /// <summary>LD_PRELOAD value with the shim first, then whatever the user already had (no duplicates).</summary>
    public static string Merge(string shim, params string?[] existing)
    {
        var parts = new List<string> { shim };
        foreach (var e in existing)
            foreach (var p in (e ?? "").Split(new[] { ':', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                if (!parts.Contains(p, StringComparer.Ordinal)) parts.Add(p);
        return string.Join(":", parts);
    }

    public const string Missing =
        "Started, but the socket helper (libexvs2reuse.so) wasn't found or built, so the cab may show 21-01 while the LM runs on this PC. Use the release pack, or install gcc and press Start again.";
}
