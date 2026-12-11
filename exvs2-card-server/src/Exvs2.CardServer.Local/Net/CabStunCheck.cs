using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Exvs2.CardServer.Local.Net;

public enum CabStunResult { Ok, NoAnswer, CantUse }

/// <summary>
/// [2026-12-09] The same first step the cab takes before it will queue for an online match: send a STUN binding request to the matchmaker's STUN
/// server from the cab's own network address and wait for the answer. A cab that is set to an address the internet can't answer on (a VPN address,
/// an address from another PC) never gets one, so it never sends EntryMatching and just sits in Practice. The Client runs this when a cab boots,
/// so the player gets one plain line instead of a silent miss. Pure parts (request, answer check, messages) are tested; the socket part is small.
/// Nothing here logs or returns an address.
/// </summary>
public static class CabStunCheck
{
    /// <summary>One plain line for a cab on an ordinary address that can't reach the matchmaker's network check.</summary>
    public const string NoAnswerLine = "The cab can't reach the online matchmaker, so Online won't start. Check that this PC is connected to the internet, then start the cab again.";
    /// <summary>One plain line for a cab that is on a VPN address (Radmin, Hamachi and the like).</summary>
    public const string VpnLine = "The cab is on a VPN address (Radmin, Hamachi or similar), so it can't reach the online matchmaker. The Client moves it to your real network address when the cab is closed.";

    /// <summary>The 20-byte STUN binding request (RFC 5389): type 0x0001, length 0, magic cookie, 12-byte transaction id.</summary>
    public static byte[] BuildRequest(ReadOnlySpan<byte> txn)
    {
        if (txn.Length != 12) throw new ArgumentException("A STUN transaction id is 12 bytes.", nameof(txn));
        var b = new byte[20];
        b[0] = 0x00; b[1] = 0x01; b[2] = 0; b[3] = 0;
        b[4] = 0x21; b[5] = 0x12; b[6] = 0xA4; b[7] = 0x42;
        txn.CopyTo(b.AsSpan(8));
        return b;
    }

    /// <summary>A binding success answer (0x0101) with the magic cookie and our transaction id.</summary>
    public static bool IsAnswer(ReadOnlySpan<byte> data, ReadOnlySpan<byte> txn) =>
        data.Length >= 20 && txn.Length == 12 && data[0] == 0x01 && data[1] == 0x01
        && data[4] == 0x21 && data[5] == 0x12 && data[6] == 0xA4 && data[7] == 0x42
        && data.Slice(8, 12).SequenceEqual(txn);

    /// <summary>The line to show when the check failed for a cab on <paramref name="cabIp"/>.</summary>
    public static string LineFor(string? cabIp) => CabIpRepair.IsVpnAddress(cabIp) ? VpnLine : NoAnswerLine;

    /// <summary>Binds <paramref name="cabIp"/> (port picked by the system), asks <paramref name="host"/>:<paramref name="port"/> twice, waits
    /// <paramref name="each"/> for each answer. CantUse when the address can't be bound on this PC or the host has no IPv4 address (nothing to say
    /// about the cab then).</summary>
    public static async Task<CabStunResult> CheckAsync(IPAddress cabIp, string host, int port, TimeSpan each, CancellationToken ct = default)
    {
        IPAddress? target;
        try
        {
            target = IPAddress.TryParse(host, out var lit) ? lit
                : (await Dns.GetHostAddressesAsync(host, ct)).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException) { return CabStunResult.CantUse; }
        if (target is null || target.AddressFamily != AddressFamily.InterNetwork) return CabStunResult.CantUse;
        UdpClient udp;
        try { udp = new UdpClient(new IPEndPoint(cabIp, 0)); }
        catch (Exception ex) when (ex is SocketException or ArgumentException) { return CabStunResult.CantUse; }
        using (udp)
        {
            var txn = RandomNumberGenerator.GetBytes(12);
            var req = BuildRequest(txn);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try { await udp.SendAsync(req, req.Length, new IPEndPoint(target, port)); }
                catch (SocketException) { return CabStunResult.NoAnswer; }
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(each);
                try
                {
                    while (true)
                    {
                        var got = await udp.ReceiveAsync(cts.Token);
                        if (IsAnswer(got.Buffer, txn)) return CabStunResult.Ok;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (SocketException) { return CabStunResult.NoAnswer; }
            }
            return CabStunResult.NoAnswer;
        }
    }
}
