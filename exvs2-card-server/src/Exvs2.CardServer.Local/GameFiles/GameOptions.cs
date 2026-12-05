using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>Allowed values for the fields the game folder editor writes (from our launcher's documented lists).</summary>
public static class GameOptions
{
    public static readonly string[] Resolutions = { "144p", "240p", "480p", "720p", "1080p", "2k", "4k", "8k" };
    /// <summary>Serial characters (no look-alikes 0/O, 1/l/I), as the launcher's randomizer.</summary>
    public const string SerialAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    public static string NewSerial(IEnumerable<string?> taken)
    {
        var used = new HashSet<string>(taken.Where(t => t is not null)!, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 1000; i++)
        {
            var s = new string(Enumerable.Range(0, 4).Select(_ => SerialAlphabet[RandomNumberGenerator.GetInt32(SerialAlphabet.Length)]).ToArray());
            if (!used.Contains(s)) return s;
        }
        throw new InvalidOperationException("no free serial");
    }

    public static bool IsIPv4(string? s) => IPAddress.TryParse(s, out var a) && a.AddressFamily == AddressFamily.InterNetwork && s!.Count(c => c == '.') == 3;

    /// <summary>A card server address for config.ini Server=: host[:port] (port defaults to 28080).</summary>
    public static string? NormalizeServer(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        s = s.TrimEnd('/');
        var host = s; var port = 28080;
        var i = s.LastIndexOf(':');
        if (i > 0) { host = s[..i]; if (!int.TryParse(s[(i + 1)..], out port) || port is < 1 or > 65535) return null; }
        if (host.Length is 0 or > 253 || host.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))) return null;
        return $"{host}:{port}";
    }

    /// <summary>Keyboard keys the game hook reads in [keyboard] (config.ini and lmnfig.ini).</summary>
    public static readonly string[] KeyboardFields = { "Up", "Down", "Left", "Right", "A", "B", "C", "D", "Start", "Coin", "Card", "Test", "Service", "Kill" };

    /// <summary>Key names the hook understands (Windows virtual-key names as the launcher writes them).</summary>
    public static readonly string[] KeyNames = BuildKeyNames();

    private static string[] BuildKeyNames()
    {
        var l = new List<string> { "Backspace", "Tab", "Return", "Pause", "Esc", "Space", "PgUp", "PgDown", "End", "Home", "LeftArr", "UpArr", "RightArr", "DownArr", "Insert", "Delete" };
        for (var c = '0'; c <= '9'; c++) l.Add(c.ToString());
        for (var c = 'A'; c <= 'Z'; c++) l.Add(c.ToString());
        for (var n = 0; n <= 9; n++) l.Add($"{n} (NumPad)");
        l.AddRange(new[] { "* (NumPad)", "+ (NumPad)", "- (NumPad)", ". (NumPad)", "/ (NumPad)" });
        for (var f = 1; f <= 24; f++) l.Add("F" + f);
        return l.ToArray();
    }

    /// <summary>A comma-separated key list with known names only (Enter is written as Return). Null = invalid.</summary>
    public static string? NormalizeKeyList(string? value, out string? bad)
    {
        bad = null;
        if (value is null) return null;
        var parts = new List<string>();
        foreach (var raw in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var t = raw.Equals("Enter", StringComparison.OrdinalIgnoreCase) ? "Return" : raw;
            var known = KeyNames.FirstOrDefault(k => k.Equals(t, StringComparison.OrdinalIgnoreCase));
            if (known is null) { bad = raw; return null; }
            if (!parts.Contains(known)) parts.Add(known);
        }
        return string.Join(",", parts);
    }

    /// <summary>[controller] keys we let the page edit (raw values as the game reads them).</summary>
    public static readonly string[] ControllerFields = { "Enabled", "DeviceId", "A", "B", "C", "D", "Start", "Coin", "Card", "Test", "Service", "Kill" };

    public static bool IsControllerValue(string field, string v) => field switch
    {
        "Enabled" => v is "True" or "False",
        "DeviceId" => int.TryParse(v, out var d) && d is >= 0 and <= 16,
        _ => v.Length <= 64 && v.All(c => char.IsAsciiLetterOrDigit(c) || c is ',' or '+' or '-' or '_' or ' '),
    };
}
