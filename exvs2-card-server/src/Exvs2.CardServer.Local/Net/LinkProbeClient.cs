using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Exvs2.CardServer.Local.Net;

/// <summary>
/// [2026-11-20] Answers the matchmaker's link probes (exvs2-lobbies ONLINE_MATCHMAKING.md "Connection filter"): sends a
/// HELLO with the server-issued session token every 2 s from a socket routed like the game's matchmaker traffic, and
/// echoes each PING's random nonce right away. The matchmaker times the echoes itself, so this side can't make a link
/// look steadier than it is. Packets (25 bytes): "XLP1" | type (1 hello, 2 ping, 3 pong) | 16-byte token | 4-byte nonce.
/// </summary>
public sealed class LinkProbeClient : IAsyncDisposable
{
    public const int PacketSize = 25;
    private static readonly byte[] Magic = "XLP1"u8.ToArray();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _run;
    private readonly byte[] _token;

    public string Session { get; }
    private int _echoed;
    public int Echoed => Volatile.Read(ref _echoed);
    public DateTimeOffset LastUsed { get; set; } = DateTimeOffset.UtcNow;

    public LinkProbeClient(string host, int port, string session, TimeSpan? helloEvery = null)
    {
        Session = session;
        _token = Convert.FromHexString(session);
        if (_token.Length != 16) throw new ArgumentException("bad probe session");
        _run = RunAsync(host, port, helloEvery ?? TimeSpan.FromSeconds(2), _cts.Token);
    }

    public static bool ValidSession(string? s) => s is { Length: 32 } && s.All(Uri.IsHexDigit);

    public static byte[] Packet(byte type, ReadOnlySpan<byte> token, uint nonce)
    {
        var p = new byte[PacketSize];
        Magic.CopyTo(p, 0);
        p[4] = type;
        token.CopyTo(p.AsSpan(5, 16));
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(21, 4), nonce);
        return p;
    }

    private async Task RunAsync(string host, int port, TimeSpan helloEvery, CancellationToken ct)
    {
        await Task.Yield();
        IPAddress? ip = IPAddress.TryParse(host.Trim('[', ']'), out var a) ? a : null;
        if (ip is null) try { ip = (await Dns.GetHostAddressesAsync(host, ct)).OrderBy(x => x.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault(); } catch { }
        if (ip is null) return;
        using var udp = new UdpClient(ip.AddressFamily);
        try { udp.Connect(new IPEndPoint(ip, port)); } catch (SocketException) { return; }
        if (OperatingSystem.IsWindows()) try { udp.Client.IOControl(-1744830452, new byte[] { 0 }, null); } catch { }
        var hello = Packet(1, _token, 0);
        var helloLoop = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try { await udp.SendAsync(hello, ct); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
                catch (OperationCanceledException) { break; }
                try { await Task.Delay(helloEvery, ct); } catch (OperationCanceledException) { break; }
            }
        }, CancellationToken.None);
        // [2026-11-22] Echo on a dedicated above-normal thread with blocking receives: with four cabs busy on the same PC,
        // thread-pool scheduling can add milliseconds of echo jitter, which the matchmaker reads as a wireless-like link.
        var echo = new Thread(() => EchoLoop(udp, ct)) { IsBackground = true, Name = "link-probe-echo", Priority = ThreadPriority.AboveNormal };
        try { udp.Client.ReceiveTimeout = 500; } catch (SocketException) { }
        echo.Start();
        try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
        echo.Join(TimeSpan.FromSeconds(2));
        try { await helloLoop; } catch { }
    }

    private void EchoLoop(UdpClient udp, CancellationToken ct)
    {
        var b = new byte[64];
        while (!ct.IsCancellationRequested)
        {
            int n;
            try { n = udp.Client.Receive(b); }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut) { continue; }
            catch (SocketException) { if (ct.WaitHandle.WaitOne(50)) break; continue; }
            catch (ObjectDisposedException) { break; }
            if (n != PacketSize || !b.AsSpan(0, 4).SequenceEqual(Magic) || b[4] != 2 || !b.AsSpan(5, 16).SequenceEqual(_token)) continue;
            b[4] = 3;   // pong: same token and nonce
            try { udp.Client.Send(b, 0, PacketSize, SocketFlags.None); Interlocked.Increment(ref _echoed); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _run; } catch { }
        _cts.Dispose();
    }
}
