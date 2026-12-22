using System.Net;
using System.Net.Sockets;
using System.Text;
using Gitberth.Databases;
using Gitberth.ImageResizing;
using Gitberth.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Gitberth.Tests;

/// <summary>
/// The connections Gitberth's helper servers take (the KV stand-in, the image front), on a real Kestrel on loopback: no
/// one address holds them all (the security review of 2026-12-21).
/// </summary>
public sealed class HelperConnectionsTests
{
    [Fact]
    public void An_address_holds_its_share_of_connections_and_gives_them_back()
    {
        var connections = new AddressConnections(2);
        var one = IPAddress.Parse("172.18.0.5");
        Assert.True(connections.TryOpen(one));
        // The same address as IPv4-mapped IPv6 is the same address.
        Assert.True(connections.TryOpen(IPAddress.Parse("::ffff:172.18.0.5")));
        Assert.False(connections.TryOpen(one));
        Assert.True(connections.TryOpen(IPAddress.Parse("172.18.0.6")));
        connections.Close(one);
        Assert.Equal(1, connections.OpenFrom(one));
        Assert.True(connections.TryOpen(one));
        connections.Close(one);
        connections.Close(one);
        connections.Close(one);
        Assert.Equal(0, connections.OpenFrom(one));
    }

    // The server started on a port of its own; its port.
    private static async Task<int> StartAsync(WebApplication app)
    {
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new Uri(address.Replace("[::]", "localhost", StringComparison.Ordinal).Replace("0.0.0.0", "localhost", StringComparison.Ordinal)).Port;
    }

    // What the server writes first on a connection, within the time given: "" when it closed with nothing, null when it
    // wrote nothing in that time.
    private static async Task<string?> FirstWordsAsync(TcpClient client, TimeSpan within)
    {
        var buffer = new byte[256];
        using var wait = new CancellationTokenSource(within);
        try
        {
            var read = await client.GetStream().ReadAsync(buffer, wait.Token);
            return Encoding.ASCII.GetString(buffer, 0, read);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (IOException)
        {
            return "";
        }
    }

    // Connections from 127.0.0.1 that send nothing (as many as the server takes from one address), then one more: it's
    // answered 503 at once and closed, and once one of the others goes, a new one is served.
    private static async Task OneAddressGetsItsShareAsync(int port, int share, string answered)
    {
        var idle = new List<TcpClient>();
        try
        {
            for (var i = 0; i < share; i++)
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                idle.Add(client);
            }
            // Each was taken (none was told anything).
            Assert.Null(await FirstWordsAsync(idle[^1], TimeSpan.FromMilliseconds(300)));

            using var extra = new TcpClient();
            await extra.ConnectAsync(IPAddress.Loopback, port);
            var said = await FirstWordsAsync(extra, TimeSpan.FromSeconds(5));
            Assert.NotNull(said);
            Assert.StartsWith("HTTP/1.1 503 Service Unavailable", said, StringComparison.Ordinal);

            idle[0].Dispose();
            idle.RemoveAt(0);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            string? words = null;
            while (watch.Elapsed < TimeSpan.FromSeconds(5))
            {
                using var next = new TcpClient();
                await next.ConnectAsync(IPAddress.Loopback, port);
                await next.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET /_vercel/image HTTP/1.1\r\nHost: inkwell.example.com\r\nConnection: close\r\n\r\n"));
                words = await FirstWordsAsync(next, TimeSpan.FromSeconds(5));
                if (words?.StartsWith(answered, StringComparison.Ordinal) == true) break;
                await Task.Delay(50);
            }
            Assert.StartsWith(answered, words, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var client in idle) client.Dispose();
        }
    }

    private static void HoldsTheHelpersLimits(WebApplication app)
    {
        var limits = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits;
        Assert.Equal(AddressConnections.AllConnections, limits.MaxConcurrentConnections);
        Assert.Equal(TimeSpan.FromSeconds(10), limits.KeepAliveTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), limits.RequestHeadersTimeout);
        Assert.Equal(AddressConnections.MinAnswerRate, limits.MinResponseDataRate!.BytesPerSecond);
    }

    [Fact]
    public async Task The_kv_stand_in_takes_so_many_connections_from_one_address_and_lets_idle_ones_go_soon()
    {
        // 1,100 connections that sent nothing, opened again every two minutes, left every app's @vercel/kv calls refused.
        var dir = Path.Combine(Path.GetTempPath(), "gitberth-kvconn-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var (app, state) = KvStandInServer.Build(Path.Combine(dir, KvTokens.FileName), 0);
        await using (state)
        await using (app)
        {
            HoldsTheHelpersLimits(app);
            var port = await StartAsync(app);
            await OneAddressGetsItsShareAsync(port, KvStandInServer.PerAddress, "HTTP/1.1 401");
            await app.StopAsync();
        }
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public async Task The_image_front_takes_so_many_connections_from_one_address_and_lets_idle_ones_go_soon()
    {
        var app = ImageFrontServer.Builder(0).Build();
        await using (app)
        {
            app.Run(context =>
            {
                context.Response.StatusCode = 404;
                return Task.CompletedTask;
            });
            HoldsTheHelpersLimits(app);
            var port = await StartAsync(app);
            await OneAddressGetsItsShareAsync(port, ImageFrontServer.PerAddress, "HTTP/1.1 404");
            await app.StopAsync();
        }
    }
}
