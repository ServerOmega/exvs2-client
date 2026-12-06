using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Exvs2.CardServer.Local.Net.PortMap;

/// <summary>One UDP request and its reply, with a few quick retries. Bound to the cab's LAN address so the router sees the right
/// source address. Tests answer from a loopback socket.</summary>
internal static class GatewayUdp
{
    public static readonly int[] RetryMs = { 250, 500, 1000 };

    public static async Task<byte[]?> ExchangeAsync(IPEndPoint gateway, IPAddress? local, byte[] request, Func<byte[], bool> accept, CancellationToken ct, int[]? retryMs = null)
    {
        using var s = new Socket(gateway.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try { s.Bind(new IPEndPoint(local ?? IPAddress.Any, 0)); } catch (SocketException) { return null; }
        var buf = new byte[1100];
        foreach (var ms in retryMs ?? RetryMs)
        {
            try { await s.SendToAsync(request, SocketFlags.None, gateway, ct); } catch (SocketException) { return null; }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ms);
            try
            {
                while (true)
                {
                    var r = await s.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token);
                    if (r.RemoteEndPoint is IPEndPoint from && from.Address.Equals(gateway.Address) && from.Port == gateway.Port)
                    {
                        var data = buf.AsSpan(0, r.ReceivedBytes).ToArray();
                        if (accept(data)) return data;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* timed out: retry */ }
            catch (SocketException) { return null; }
        }
        return null;
    }
}

/// <summary>NAT-PMP (RFC 6886): UDP to the gateway's port 5351. The router maps for the address the request comes from.</summary>
public sealed class NatPmpBackend : IPortMapBackend
{
    public const int Port = 5351;
    public string Name => "NAT-PMP";
    private readonly IPEndPoint _gateway;
    private readonly int[]? _retryMs;

    public NatPmpBackend(IPAddress gateway, int port = Port, int[]? retryMs = null) { _gateway = new IPEndPoint(gateway, port); _retryMs = retryMs; }

    internal static byte[] MapRequest(int internalPort, int externalPort, int lease)
    {
        var b = new byte[12];
        b[0] = 0; b[1] = 1;   // version 0, opcode 1 = map UDP
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4), (ushort)internalPort);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6), (ushort)externalPort);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), (uint)lease);
        return b;
    }

    internal static string ResultText(int code) => code switch
    {
        1 => "unsupported version", 2 => "not authorized", 3 => "network failure", 4 => "out of resources", 5 => "unsupported opcode", _ => "result " + code,
    };

    public async Task<MapOutcome> MapAsync(MapRequest req, CancellationToken ct)
    {
        var ask = MapRequest(req.InternalPort, req.ExternalPort, req.LeaseSeconds);
        var reply = await GatewayUdp.ExchangeAsync(_gateway, req.LanIp, ask,
            d => d.Length >= 16 && d[0] == 0 && d[1] == 129 && BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(8)) == req.InternalPort, ct, _retryMs);
        if (reply is null) return MapOutcome.Fail("no answer");
        var code = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(2));
        if (code != 0) return MapOutcome.Fail("NAT-PMP " + ResultText(code));
        var ext = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(10));
        var life = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(12)), int.MaxValue);
        return new MapOutcome(true, ext, life, null, await ExternalAddressAsync(ct));
    }

    public async Task<IPAddress?> ExternalAddressAsync(CancellationToken ct)
    {
        var reply = await GatewayUdp.ExchangeAsync(_gateway, null, new byte[] { 0, 0 }, d => d.Length >= 12 && d[0] == 0 && d[1] == 128, ct, _retryMs);
        if (reply is null || BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(2)) != 0) return null;
        return new IPAddress(reply.AsSpan(8, 4));
    }

    public async Task UnmapAsync(IPAddress lanIp, int internalPort, int externalPort, CancellationToken ct) =>
        await GatewayUdp.ExchangeAsync(_gateway, lanIp, MapRequest(internalPort, 0, 0),
            d => d.Length >= 16 && d[0] == 0 && d[1] == 129 && BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(8)) == internalPort, ct, _retryMs);

    public Task<int> CleanStaleAsync(IReadOnlyCollection<int> ports, IReadOnlyCollection<IPAddress> ownIps, CancellationToken ct) => Task.FromResult(0);   // mappings end with their lease
}

/// <summary>PCP (RFC 6887) MAP for UDP: UDP to the gateway's port 5351. A router that only knows NAT-PMP answers "unsupported
/// version", and the mapper then moves on to <see cref="NatPmpBackend"/>.</summary>
public sealed class PcpBackend : IPortMapBackend
{
    public string Name => "PCP";
    private readonly IPEndPoint _gateway;
    private readonly int[]? _retryMs;
    private readonly Dictionary<int, byte[]> _nonces = new();
    private IPAddress? _external;

    public PcpBackend(IPAddress gateway, int port = NatPmpBackend.Port, int[]? retryMs = null) { _gateway = new IPEndPoint(gateway, port); _retryMs = retryMs; }

    private static byte[] V6(IPAddress a) => (a.AddressFamily == AddressFamily.InterNetwork ? a.MapToIPv6() : a).GetAddressBytes();

    internal static byte[] MapRequest(IPAddress lan, byte[] nonce, int internalPort, int externalPort, int lease)
    {
        var b = new byte[60];
        b[0] = 2; b[1] = 1;   // version 2, request, opcode MAP
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4), (uint)lease);
        V6(lan).CopyTo(b, 8);
        nonce.CopyTo(b, 24);
        b[36] = 17;   // UDP
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(40), (ushort)internalPort);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(42), (ushort)externalPort);
        // suggested external address: all zeros = any (bytes 44-59)
        return b;
    }

    internal static string ResultText(int code) => code switch
    {
        1 => "unsupported version", 2 => "not authorized", 3 => "malformed request", 4 => "unsupported opcode", 7 => "network failure",
        8 => "no resources", 9 => "unsupported protocol", 10 => "quota exceeded", 11 => "cannot provide external port", 12 => "address mismatch", _ => "result " + code,
    };

    private static bool IsReplyTo(byte[] d, byte[] nonce, int internalPort) =>
        d.Length >= 60 && d[0] == 2 && (d[1] & 0x80) != 0 && (d[1] & 0x7F) == 1
        && d.AsSpan(24, 12).SequenceEqual(nonce) && BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(40)) == internalPort;

    public async Task<MapOutcome> MapAsync(MapRequest req, CancellationToken ct)
    {
        if (!_nonces.TryGetValue(req.InternalPort, out var nonce)) _nonces[req.InternalPort] = nonce = RandomNumberGenerator.GetBytes(12);
        var ext = req.ExternalPort;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var ask = MapRequest(req.LanIp, nonce, req.InternalPort, ext, req.LeaseSeconds);
            var reply = await GatewayUdp.ExchangeAsync(_gateway, req.LanIp, ask, d => IsReplyTo(d, nonce, req.InternalPort) || (d.Length >= 4 && d[0] != 2 && (d[1] & 0x80) != 0), ct, _retryMs);
            if (reply is null) return MapOutcome.Fail("no answer");
            if (reply[0] != 2) return MapOutcome.Fail("PCP unsupported version");   // a NAT-PMP-only router
            var code = reply[3];
            if (code == 0)
            {
                var life = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(4)), int.MaxValue);
                var got = BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(42));
                var addr = new IPAddress(reply.AsSpan(44, 16));
                _external = addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr;
                return new MapOutcome(true, got, life, null, _external);
            }
            // the preferred port is taken or not allowed: ask the router to choose
            if (code == 11 && ext != 0) { ext = 0; continue; }
            return MapOutcome.Fail("PCP " + ResultText(code));
        }
        return MapOutcome.Fail("PCP no port");
    }

    public Task<IPAddress?> ExternalAddressAsync(CancellationToken ct) => Task.FromResult(_external);

    public async Task UnmapAsync(IPAddress lanIp, int internalPort, int externalPort, CancellationToken ct)
    {
        if (!_nonces.TryGetValue(internalPort, out var nonce)) return;   // not ours any more: it ends with its lease
        await GatewayUdp.ExchangeAsync(_gateway, lanIp, MapRequest(lanIp, nonce, internalPort, externalPort, 0), d => IsReplyTo(d, nonce, internalPort), ct, _retryMs);
        _nonces.Remove(internalPort);
    }

    public Task<int> CleanStaleAsync(IReadOnlyCollection<int> ports, IReadOnlyCollection<IPAddress> ownIps, CancellationToken ct) => Task.FromResult(0);
}
