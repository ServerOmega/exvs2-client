using System.Diagnostics;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-11-29] When the Client runs as a Flatpak, game tools (Proton, Wine, gamescope, gamemoderun) live on the
/// host, not in the sandbox. Launch them with <c>flatpak-spawn --host</c> (needs <c>--talk-name=org.freedesktop.Flatpak</c>,
/// which lets this app start host processes). Tests set <see cref="InFlatpakOverride"/> and <see cref="WhichOverride"/>.
/// </summary>
public static class HostProcess
{
    public const string Spawn = "flatpak-spawn";

    public static Func<bool>? InFlatpakOverride { get; set; }
    public static Func<string, string?>? WhichOverride { get; set; }
    public static Func<string, IReadOnlyList<string>, string?>? RunOverride { get; set; }

    public static bool InFlatpak => InFlatpakOverride?.Invoke() ?? !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FLATPAK_ID"));

    /// <summary>Resolve a command on this PATH, or on the host PATH when running as a Flatpak.</summary>
    public static string? Which(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        if (WhichOverride is { } o) return o(command);
        if (InFlatpak) return HostWhich(command);
        return CabLaunch.WhichOnPath(command);
    }

    public static string? HostWhich(string command)
    {
        if (command.IndexOfAny(['/', Path.DirectorySeparatorChar]) >= 0)
            return File.Exists(command) ? command : null;
        var outp = Run(Spawn, new[] { "--host", "sh", "-c", "command -v -- " + ShQuote(command) }, 2000);
        if (string.IsNullOrWhiteSpace(outp)) return null;
        var line = outp.Trim().Split('\n')[0].Trim();
        return line.StartsWith('/') ? line : null;
    }

    static string ShQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    /// <summary>
    /// Wrap a launch so it runs on the host: <c>flatpak-spawn --host --directory=… --env=K=V command args</c>.
    /// Only <paramref name="forwardEnv"/> is forwarded (sandbox paths must not leak into the host environment).
    /// Already-wrapped starts are left as they are.
    /// </summary>
    public static ProcessStartInfo Wrap(ProcessStartInfo psi, IEnumerable<KeyValuePair<string, string>>? forwardEnv = null)
    {
        if (string.Equals(Path.GetFileName(psi.FileName), Spawn, StringComparison.Ordinal)) return psi;
        var wrap = new ProcessStartInfo(Spawn) { UseShellExecute = false, WorkingDirectory = psi.WorkingDirectory };
        wrap.ArgumentList.Add("--host");
        if (!string.IsNullOrWhiteSpace(psi.WorkingDirectory))
            wrap.ArgumentList.Add("--directory=" + psi.WorkingDirectory);
        if (forwardEnv is not null)
        {
            foreach (var (k, v) in forwardEnv)
            {
                if (string.IsNullOrEmpty(k) || k.Contains('=') || k.Contains('\0') || (v is not null && v.Contains('\0'))) continue;
                wrap.ArgumentList.Add("--env=" + k + "=" + (v ?? ""));
            }
        }
        wrap.ArgumentList.Add(psi.FileName);
        foreach (var a in psi.ArgumentList) wrap.ArgumentList.Add(a);
        return wrap;
    }

    /// <summary>Run a short command and return combined stdout+stderr, or null. Tests replace this with <see cref="RunOverride"/>.</summary>
    public static string? Run(string file, IReadOnlyList<string> args, int timeoutMs)
    {
        if (RunOverride is { } o) return o(file, args);
        try
        {
            var psi = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return null; }
            var text = stdout.Result + "\n" + stderr.Result;
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}
