using Gitberth.Engines;

namespace Gitberth.Deploy;

/// <summary>
/// A restore's data for an app's next deploy to its server (the backup's, <see cref="Backup.ServerAppFill"/>): that deploy
/// makes the app's new container held (its agent starts nothing of the app's until the data is back,
/// <see cref="ServerContainerSpec.Hold"/>), its Redis's too, and has this put the data back into each before it lets it
/// start: the volumes' files through the agent, and its Postgres's dump once it takes connections, before the app starts.
/// </summary>
public interface IServerFill
{
    /// <summary>Whether the container of <paramref name="member"/> (null: the app's own; "redis") is made held, its files put back before it starts.</summary>
    bool Holds(string? member);

    /// <summary>
    /// Puts its data back into a new container of the app's (member null), its Redis's or its Postgres's, which runs (held, but
    /// for the Postgres, which takes connections). What it did, for the deploy's log; a failure throws, saying why in a sentence.
    /// </summary>
    Task<string> PutBackAsync(string? member, IEngineDeploys deploys, ServerAppRef app, ServerContainer container, CancellationToken ct);

    /// <summary>What its deploy's log says before it puts the data into <paramref name="what"/> (its volumes, its Redis, its Postgres) on <paramref name="server"/>.</summary>
    string StepFor(string? member, string what, string server) => member == "postgres"
        ? $"Loading the backup's dump into its Postgres on {server}, before the app starts"
        : $"Putting the backup's data back into {what} on {server}, before anything of it starts";

    /// <summary>Why its deploy fails when the data couldn't go into <paramref name="what"/>, in the words before the reason.</summary>
    string FailedFor(string what) => $"The backup's data couldn't be put back into {what}";
}
