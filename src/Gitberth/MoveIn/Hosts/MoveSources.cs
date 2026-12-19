using Gitberth.Images;

namespace Gitberth.MoveIn.Hosts;

/// <summary>How each host's source is registered (Program.cs): one line per host.</summary>
public static class MoveSources
{
    /// <summary>
    /// The host's source as a typed HttpClient: the host's real API as its base address, <see cref="HostApi.Timeout"/>,
    /// Gitberth/&lt;version&gt; as its User-Agent, and no request logging at all (so no header, and no token, is ever
    /// logged). It's an <see cref="IMoveSource"/> too, for the Move in page to list.
    /// </summary>
    public static IServiceCollection AddMoveSource<TSource>(this IServiceCollection services, string apiBase) where TSource : class, IMoveSource
    {
        services.AddHttpClient<TSource>(c =>
            {
                c.BaseAddress = new Uri(apiBase);
                c.Timeout = HostApi.Timeout;
                c.DefaultRequestHeaders.UserAgent.Add(HostGates.UserAgent);
            })
            .RemoveAllLoggers();
        services.AddTransient<IMoveSource>(sp => sp.GetRequiredService<TSource>());
        return services;
    }
}
