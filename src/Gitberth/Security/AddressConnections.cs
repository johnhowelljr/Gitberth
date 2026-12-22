using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Gitberth.Security;

/// <summary>
/// The connections one of Gitberth's helper servers (the KV stand-in, the image front) holds open, by the address they come
/// from: so many at once from one address, and the next one from it answered 503 and closed as it comes. So no container
/// can hold every connection the server takes and leave the other apps none, even with requests it never sends (the
/// security review of 2026-12-21). The waits that go with it, so an idle connection isn't kept long, are
/// <see cref="Limits"/>.
/// </summary>
/// <param name="perAddress">How many connections one address may hold open at once.</param>
public sealed class AddressConnections(int perAddress)
{
    private readonly Dictionary<IPAddress, int> _open = [];

    /// <summary>How many connections one address may hold open at once.</summary>
    public int PerAddress => perAddress;

    /// <summary>What a connection past an address's share is told before it's closed.</summary>
    internal static readonly byte[] Refusal = "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();

    /// <summary>Takes one of the address's connections: false when it holds as many as it may.</summary>
    public bool TryOpen(IPAddress address)
    {
        address = Plain(address);
        lock (_open)
        {
            var open = _open.GetValueOrDefault(address);
            if (open >= perAddress) return false;
            _open[address] = open + 1;
            return true;
        }
    }

    /// <summary>Gives one of the address's connections back.</summary>
    public void Close(IPAddress address)
    {
        address = Plain(address);
        lock (_open)
        {
            if (!_open.TryGetValue(address, out var open)) return;
            if (open <= 1) _open.Remove(address);
            else _open[address] = open - 1;
        }
    }

    /// <summary>How many connections the address holds open now.</summary>
    public int OpenFrom(IPAddress address)
    {
        address = Plain(address);
        lock (_open) return _open.GetValueOrDefault(address);
    }

    // An IPv4 address as itself, whether the socket gave it as IPv4 or IPv4-mapped IPv6.
    private static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>
    /// Kestrel's connection middleware (ListenOptions.Use): a connection from an address that holds its share already is
    /// answered 503 and closed before any request of it is read; the others go on, and give their place back when they end.
    /// A connection without an IP address (a test's pipe) isn't counted.
    /// </summary>
    public ConnectionDelegate Middleware(ConnectionDelegate next) => async connection =>
    {
        if (connection.RemoteEndPoint is not IPEndPoint { Address: var address })
        {
            await next(connection);
            return;
        }
        if (!TryOpen(address))
        {
            try
            {
                await connection.Transport.Output.WriteAsync(Refusal, connection.ConnectionClosed);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ConnectionResetException or InvalidOperationException)
            {
                // It went first.
            }
            return;
        }
        try
        {
            await next(connection);
        }
        finally
        {
            Close(address);
        }
    };

    /// <summary>How many connections a helper server takes at once in all, from every address together.</summary>
    public const int AllConnections = 4096;

    /// <summary>How long a helper waits for a request's headers, and for the next request on a connection it keeps.</summary>
    public static readonly TimeSpan IdleWait = TimeSpan.FromSeconds(10);

    /// <summary>The slowest a helper's answer may be read (after its first 5 seconds): a client that reads slower is cut off.</summary>
    public const double MinAnswerRate = 16 * 1024;

    /// <summary>
    /// What both helpers' Kestrel holds to: <see cref="AllConnections"/> at once, 10 seconds for a request's headers and
    /// between requests on a connection kept open (Kestrel's own are 30 and 130), and an answer read at
    /// <see cref="MinAnswerRate"/> at least. Their clients are other containers on the same host, which send and read at
    /// once; a connection that does neither is let go soon.
    /// </summary>
    public static void Limits(KestrelServerLimits limits)
    {
        limits.MaxConcurrentConnections = AllConnections;
        limits.KeepAliveTimeout = IdleWait;
        limits.RequestHeadersTimeout = IdleWait;
        limits.MinResponseDataRate = new MinDataRate(MinAnswerRate, TimeSpan.FromSeconds(5));
    }
}
