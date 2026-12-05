using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Local.Presence;

/// <summary>
/// Discord Rich Presence over Discord's local IPC (same framing as exvs2-launcher's DiscordIpc, our GPL-3.0 code):
/// int32 opcode, int32 length, UTF-8 JSON. Windows: \\.\pipe\discord-ipc-N. Linux/macOS: a Unix socket
/// discord-ipc-N in $XDG_RUNTIME_DIR, $TMPDIR, /tmp (and the Flatpak/Snap sub-folders). Only handshake + SET_ACTIVITY.
/// </summary>
public sealed class DiscordPresence : IAsyncDisposable
{
    /// <summary>The Client's built-in Discord Application ID (not a secret). Players don't need to create one.</summary>
    public const string DefaultAppId = "1572280922043064454";

    private Stream? _s;
    private string? _appId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<CancellationToken, Task<Stream?>> _connect;
    public string? LastError { get; private set; }
    public bool Connected => _s is not null;

    public DiscordPresence(Func<CancellationToken, Task<Stream?>>? connect = null) => _connect = connect ?? ConnectDefaultAsync;

    public static bool IsValidAppId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Trim().Length is >= 15 and <= 22 && id.Trim().All(char.IsAsciiDigit);

    /// <summary>The Application ID to handshake with: a valid override, otherwise <see cref="DefaultAppId"/>.</summary>
    public static string EffectiveAppId(string? overrideId) => IsValidAppId(overrideId) ? overrideId!.Trim() : DefaultAppId;

    public static byte[] Frame(int op, string json)
    {
        var p = Encoding.UTF8.GetBytes(json); var b = new byte[8 + p.Length];
        BinaryPrimitives.WriteInt32LittleEndian(b, op); BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), p.Length); p.CopyTo(b, 8); return b;
    }

    /// <summary>Reads one opcode + length + UTF-8 JSON frame from a buffer. Throws on a bad length.</summary>
    public static bool TryParseFrame(ReadOnlySpan<byte> buf, out int opcode, out string json, out int consumed)
    {
        opcode = 0; json = ""; consumed = 0;
        if (buf.Length < 8) return false;
        opcode = BinaryPrimitives.ReadInt32LittleEndian(buf);
        int len = BinaryPrimitives.ReadInt32LittleEndian(buf[4..]);
        if (len is < 0 or > 65536) throw new InvalidDataException("bad Discord frame");
        if (buf.Length < 8 + len) return false;
        json = Encoding.UTF8.GetString(buf.Slice(8, len));
        consumed = 8 + len;
        return true;
    }

    private static async Task<(int, string)> ReadAsync(Stream s, CancellationToken ct)
    {
        var h = new byte[8]; await s.ReadExactlyAsync(h, ct);
        int op = BinaryPrimitives.ReadInt32LittleEndian(h), len = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(4));
        if (len is < 0 or > 65536) throw new InvalidDataException("bad Discord frame");
        var p = new byte[len]; await s.ReadExactlyAsync(p, ct); return (op, Encoding.UTF8.GetString(p));
    }

    /// <summary>Sets the activity (null clears it). Connects on demand; false when Discord isn't running.</summary>
    public async Task<bool> SetAsync(string appId, JsonObject? activity, CancellationToken ct)
    {
        if (!IsValidAppId(appId)) { LastError = "The Discord Application ID must be 15-22 digits."; return false; }
        appId = appId.Trim();
        await _gate.WaitAsync(ct);
        try
        {
            using var to = CancellationTokenSource.CreateLinkedTokenSource(ct); to.CancelAfter(5000);
            if (_s is not null && !string.Equals(_appId, appId, StringComparison.Ordinal)) await CloseAsync();
            if (_s is null)
            {
                var s = await _connect(to.Token);
                if (s is null) { LastError = "Discord isn't running."; return false; }
                await s.WriteAsync(Frame(0, new JsonObject { ["v"] = 1, ["client_id"] = appId }.ToJsonString()), to.Token);
                var (op, json) = await ReadAsync(s, to.Token);
                if (op == 2 || !json.Contains("\"READY\"", StringComparison.Ordinal)) { await s.DisposeAsync(); LastError = "Discord refused the Application ID."; return false; }
                _s = s;
                _appId = appId;
            }
            var cmd = new JsonObject { ["cmd"] = "SET_ACTIVITY", ["nonce"] = Guid.NewGuid().ToString("N"), ["args"] = new JsonObject { ["pid"] = Environment.ProcessId, ["activity"] = activity?.DeepClone() } };
            await _s.WriteAsync(Frame(1, cmd.ToJsonString()), to.Token);
            while (true)
            {
                var (op, json) = await ReadAsync(_s, to.Token);
                if (op == 3) { await _s.WriteAsync(Frame(4, json), to.Token); continue; }
                if (op == 2) { await CloseAsync(); LastError = "Discord closed the connection."; return false; }
                if (json.Contains("\"ERROR\"", StringComparison.Ordinal)) { LastError = "Discord rejected the status."; return false; }
                LastError = null; return true;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException or EndOfStreamException)
        {
            await CloseAsync(); LastError = "Discord isn't answering."; return false;
        }
        finally { _gate.Release(); }
    }

    private async Task CloseAsync()
    {
        var s = _s; _s = null; _appId = null; if (s is null) return;
        try { await s.WriteAsync(Frame(2, "{}")); } catch { }
        try { await s.DisposeAsync(); } catch { }
    }

    public static IEnumerable<string> UnixSocketCandidates()
    {
        var roots = new[] { Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), Environment.GetEnvironmentVariable("TMPDIR"), Environment.GetEnvironmentVariable("TMP"), Environment.GetEnvironmentVariable("TEMP"), "/tmp" }
            .Where(r => !string.IsNullOrEmpty(r)).Distinct();
        foreach (var r in roots)
            foreach (var sub in new[] { "", "app/com.discordapp.Discord", "snap.discord", ".flatpak/com.discordapp.Discord/xdg-run" })
                for (int i = 0; i < 10; i++) yield return Path.Combine(r!, sub, "discord-ipc-" + i);
    }

    private static async Task<Stream?> ConnectDefaultAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            for (int i = 0; i < 10; i++)
            {
                var p = new NamedPipeClientStream(".", "discord-ipc-" + i, PipeDirection.InOut, PipeOptions.Asynchronous);
                try { await p.ConnectAsync(300, ct); return p; } catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { await p.DisposeAsync(); }
            }
            return null;
        }
        foreach (var path in UnixSocketCandidates().Where(File.Exists))
        {
            var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try { await sock.ConnectAsync(new UnixDomainSocketEndPoint(path), ct); return new NetworkStream(sock, ownsSocket: true); }
            catch (SocketException) { sock.Dispose(); }
        }
        return null;
    }

    public async ValueTask DisposeAsync() { await _gate.WaitAsync(); try { await CloseAsync(); } finally { _gate.Release(); } }
}
