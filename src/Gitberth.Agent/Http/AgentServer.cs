using System.Net;
using System.Net.Sockets;

namespace Gitberth.Agent;

/// <summary>
/// The agent's listener (0.0.0.0:7781): its own small HTTP/1.1 server on a plain socket, one thread per connection.
/// Kestrel can't serve Gitberth's exec start: it won't hand over a connection whose request has a body, and Gitberth's has
/// its JSON; and a client's half-close must stay the end of a command's input while its output still flows back. At most
/// <see cref="MaxConnections"/> at once; one more is closed at once.
/// </summary>
internal sealed class AgentServer : IDisposable
{
    public const int DefaultPort = 7781;
    public const int MaxConnections = 128;

    private readonly Socket _listener;
    private readonly AgentApi _api;
    private int _connections;
    private volatile bool _stopped;

    public AgentServer(IPEndPoint endpoint, AgentApi api)
    {
        _api = api;
        _listener = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        _listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Bind(endpoint);
        _listener.Listen(64);
        Port = ((IPEndPoint)_listener.LocalEndPoint!).Port;
    }

    /// <summary>The port it listens on (the one asked for, or the one the system gave for 0).</summary>
    public int Port { get; }

    /// <summary>How many connections it serves now.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>Accepts connections on a thread of its own until <see cref="Dispose"/>.</summary>
    public void Start() => AgentThreads.Start("listener", Accept);

    private void Accept()
    {
        while (!_stopped)
        {
            Socket client;
            try
            {
                client = _listener.Accept();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (_stopped) return;
                Thread.Sleep(100);
                continue;
            }
            if (Interlocked.Increment(ref _connections) > MaxConnections)
            {
                Interlocked.Decrement(ref _connections);
                client.Dispose();
                continue;
            }
            AgentThreads.Start("connection", () =>
            {
                try
                {
                    using var connection = new HttpConnection(client);
                    _api.Serve(connection);
                }
                finally
                {
                    Interlocked.Decrement(ref _connections);
                }
            });
        }
    }

    public void Dispose()
    {
        _stopped = true;
        _listener.Dispose();
    }
}
