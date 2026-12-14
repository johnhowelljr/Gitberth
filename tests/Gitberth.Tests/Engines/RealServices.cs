using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gitberth.Tests.Engines;

/// <summary>
/// Gitberth's services as Program.cs registers them, for the architecture tests: Program runs, on a data folder of its own,
/// up to the moment its host is built (with ValidateOnBuild and ValidateScopes, so a service whose constructor asks for
/// something nothing registers fails here), and stops there: nothing of it starts, and nothing reaches Docker or the
/// network. Built the way the EF Core tools and WebApplicationFactory reach an app's services: through the hosting
/// DiagnosticListener's HostBuilding and HostBuilt events, on the thread that runs Program alone (other tests build hosts
/// of their own meanwhile).
/// </summary>
public sealed class RealServices : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(2);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-real-" + Guid.NewGuid().ToString("N")[..8]);

    /// <summary>What Program.cs registered (with <paramref name="also"/>'s).</summary>
    public IServiceCollection Services { get; private set; } = new ServiceCollection();

    /// <summary>The services built from them; null when they couldn't be (<see cref="Error"/>).</summary>
    public IServiceProvider? Provider { get; private set; }

    /// <summary>Why the host wasn't built; null when it was.</summary>
    public Exception? Error { get; private set; }

    public RealServices() : this(null)
    {
    }

    /// <param name="also">More registrations after Program.cs's (a test's own).</param>
    internal RealServices(Action<IServiceCollection>? also)
    {
        var root = Path.Combine(_dir, "root");
        Directory.CreateDirectory(root);
        string[] args = [$"--contentRoot={root}", $"--GITBERTH_DATA={Path.Combine(_dir, "data")}", "--environment=Production"];
        IHost? host = null;
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            using var listening = DiagnosticListener.AllListeners.Subscribe(new Hosting(Environment.CurrentManagedThreadId, builder =>
            {
                builder.UseDefaultServiceProvider(o =>
                {
                    o.ValidateOnBuild = true;
                    o.ValidateScopes = true;
                });
                builder.ConfigureServices((_, services) =>
                {
                    Services = services;
                    also?.Invoke(services);
                });
            }, built => host = built));
            try
            {
                typeof(Program).Assembly.EntryPoint!.Invoke(null, [args]);
                failed = new InvalidOperationException("Program ran to its end without building its host.");
            }
            catch (Exception ex) when (Unwrap(ex) is not HostAbortedException)
            {
                failed = Unwrap(ex);
            }
            catch (Exception)
            {
                // Stopped once its host was built.
            }
        }) { IsBackground = true, Name = "Gitberth's Program, to its built host" };
        thread.Start();
        if (!thread.Join(Wait)) failed = new TimeoutException($"Program didn't build its host within {Wait.TotalMinutes} minutes.");
        if (host is not null && failed is null) Provider = host.Services;
        else Error = failed ?? new InvalidOperationException("No host was built.");
    }

    private static Exception Unwrap(Exception ex) => ex is TargetInvocationException { InnerException: { } inner } ? Unwrap(inner) : ex;

    public void Dispose()
    {
        if (Provider is IAsyncDisposable disposable) disposable.DisposeAsync().AsTask().GetAwaiter().GetResult();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file still open (SQLite's): the temporary folder goes with the next clean-up.
        }
    }

    // The hosting listener's two events, on Program's own thread: the builder before it builds (validation on, the
    // registrations read), then the host once it's built, where Program is stopped.
    private sealed class Hosting(int thread, Action<IHostBuilder> building, Action<IHost> built) : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.Extensions.Hosting" && Environment.CurrentManagedThreadId == thread) listener.Subscribe(this);
        }

        public void OnNext(KeyValuePair<string, object?> e)
        {
            if (Environment.CurrentManagedThreadId != thread) return;
            if (e.Key == "HostBuilding" && e.Value is IHostBuilder builder) building(builder);
            if (e.Key == "HostBuilt" && e.Value is IHost host)
            {
                built(host);
                throw new HostAbortedException();
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }
}
