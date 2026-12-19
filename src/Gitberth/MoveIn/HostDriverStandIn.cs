using Gitberth.Data;
using Gitberth.Sources;

namespace Gitberth.MoveIn;

/// <summary>
/// What the move asks a host driver's stand-in once a database is made here (and its data copied), for one app whose code
/// talks to it with a driver that only reaches its own host (<see cref="HostDriver"/>: Neon's serverless driver and the
/// ones built on it).
/// </summary>
/// <param name="AppId">The app the move made.</param>
/// <param name="AppKey">Its key (gb-inkwell).</param>
/// <param name="DatabaseId">The database made here (its Settings › Databases row).</param>
/// <param name="Driver">The driver its code uses, as the review read it.</param>
/// <param name="ConnectionString">The new database's connection string, as the app's own variable of it has it: memory only.</param>
/// <param name="Variables">The app's variables that hold the database's address or a part of it (POSTGRES_URL, PGHOST…), by name.</param>
/// <param name="Values">
/// Each of those in each scope it had, with its value at the old host (memory only): what the stand-in reads which of its
/// names a variable gets from (Neon's pooler, or its endpoint). Null: none was given.
/// </param>
public sealed record StandInAsk(int AppId, string AppKey, string AppName, int DatabaseId, HostDriver Driver, string ConnectionString, IReadOnlyList<string> Variables,
    IReadOnlyList<StandInValue>? Values = null)
{
    /// <summary>Never the connection string or an old value, should this end up in a log.</summary>
    public override string ToString() => $"StandInAsk {{ App = {AppName}, Database = {DatabaseId}, Driver = {Driver.Package} }}";

    /// <summary>Every scope's value of each variable, as the move had them; none when none was given.</summary>
    public IReadOnlyList<StandInValue> Olds => Values ?? [];
}

/// <summary>
/// One of an app's variables that held the old database's address or a part of it, in one scope: its name, the part it
/// holds, its scope, whether its build gets it, and its value at the old host (null when that couldn't be read). Memory
/// only: its text form never holds the value.
/// </summary>
public sealed record StandInValue(string Key, DatastorePart Part, EnvScope Scope, string? Old, bool BuildTime)
{
    public override string ToString() => $"StandInValue {{ Key = {Key}, Part = {Part}, Scope = {Scope} }}";
}

/// <summary>
/// Stands in for a host's own endpoint (Neon's HTTP and WebSocket proxy) in front of a database made here, so an app whose
/// driver only reaches that host works unchanged once its database moves. Move in asks it after a database's data is
/// copied, for each app of the database that uses such a driver: the variables it answers with are set on that app over
/// the ones the move set (the host its driver should use, say). <see cref="NeonDriverStandIn"/> is the one registered;
/// <see cref="NoHostDriverStandIn"/> answers none. ComesUp.StandsIn is what the review says about it.
/// </summary>
public interface IHostDriverStandIn
{
    /// <summary>The variables that point the app's driver at the stand-in; none when there's no stand-in for its driver.</summary>
    Task<IReadOnlyList<GitAppVariable>> VariablesAsync(StandInAsk ask, CancellationToken ct = default);
}

/// <summary>No stand-in for any driver: the move changes nothing for such an app.</summary>
public sealed class NoHostDriverStandIn : IHostDriverStandIn
{
    public Task<IReadOnlyList<GitAppVariable>> VariablesAsync(StandInAsk ask, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<GitAppVariable>>([]);
}
