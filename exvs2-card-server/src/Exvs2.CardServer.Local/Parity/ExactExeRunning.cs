using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>Is this exact game executable running? Unknown process paths count as running, to be safe.</summary>
public interface IExeRunningCheck
{
    /// <summary>Null = not running; otherwise a short reason.</summary>
    string? Running(string exePath);
}

/// <summary>
/// Compares the <b>full</b> executable path, so <c>EXVS2IB_V29\vsac29_Release.exe</c> never matches
/// <c>EXVS2IB_V29_P2\vsac29_Release.exe</c> (no prefix or "starts with" matching anywhere), and the game LM
/// (<c>vsac29_Release_LM.exe</c>) in the same folder never counts as the cab. Linux: Wine/Proton command lines are
/// mapped back from <c>Z:\</c>; any other drive letter can't be mapped and counts as running.
/// </summary>
public sealed class ExactExeRunningCheck : IExeRunningCheck
{
    public const string CabExe = CabRunningCheck.CabExe;
    private readonly Func<IEnumerable<string?>> _paths;

    public ExactExeRunningCheck(Func<IEnumerable<string?>>? paths = null) { _paths = paths ?? (() => RunningPaths(CabExe)); }

    public static string Norm(string path) => CabRunningCheck.Norm(path);

    public static bool SameExe(string a, string b) => string.Equals(Norm(a), Norm(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public string? Running(string exePath)
    {
        foreach (var p in _paths())
        {
            if (p is null) return "a cab is running and its folder can't be told; close it first";
            if (SameExe(p, exePath)) return "this cab is already running";
        }
        return null;
    }

    /// <summary>Full paths of running processes whose file name is exactly <paramref name="exeName"/> (null = unknown path).</summary>
    public static IEnumerable<string?> RunningPaths(string exeName) =>
        CabRunningCheck.RunningExePaths(n => string.Equals(n, exeName, StringComparison.OrdinalIgnoreCase));

    public static string LastSegment(string arg) => CabRunningCheck.LastSegment(arg);
}
