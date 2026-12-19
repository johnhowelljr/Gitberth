using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Sources;
using Gitberth.Workbench;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.MoveIn;

/// <summary>
/// The Neon stand-in, as the move asks it (<see cref="IHostDriverStandIn"/>), once a Postgres is made here for an app whose
/// code talks to it with Neon's own driver or one built on it (<see cref="ComesUp.StandsIn"/>): its server's stand-in is
/// made, or found as it should be (<see cref="NeonStandIn.EnsureAsync"/>, which marks the database, so its own variable is
/// the stand-in's URL at every deploy, under the name its old value had: Neon's pooler, or its endpoint); the local CA's
/// certificate is saved as the app's config file (<see cref="NeonStandInUse.CaPath"/>); and every other variable of the
/// app that held the database's address, in each scope it had, gets the stand-in's: a URL under its pooled-looking name
/// when its old value was Neon's pooler and its direct one otherwise, with the query the move gave it; a host the same;
/// the port 5432; the rest as the move set them. NODE_EXTRA_CA_CERTS names the certificate, for the app and its build
/// (a build Gitberth writes the Dockerfile of, or Railpack's, gets the file too). Nothing of a value is logged.
/// </summary>
public sealed class NeonDriverStandIn(NeonStandIn standIns, ConfigFiles configFiles, IDbContextFactory<GitberthDb> dbFactory, ILogger<NeonDriverStandIn> logger)
    : IHostDriverStandIn
{
    /// <exception cref="NeonStandInException">The stand-in couldn't be made, or its CA couldn't be saved on the app: said in plain words.</exception>
    public async Task<IReadOnlyList<GitAppVariable>> VariablesAsync(StandInAsk ask, CancellationToken ct = default)
    {
        if (!ComesUp.StandsIn(ask.Driver)) return [];
        ManagedDatabase? row;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            row = await db.ManagedDatabases.AsNoTracking().FirstOrDefaultAsync(d => d.Id == ask.DatabaseId, ct);
        if (row is not { Kind: DatabaseKind.Postgres } || DatabaseUrls.ParsePostgres(ask.ConnectionString) is not { User: { } user } fresh) return [];

        // The database's own variable, on its own app: Gitberth sets it from the database at every deploy, so it isn't one
        // of the app's, and the mark gives it its name. Another app's ask leaves the mark's name as it is.
        var own = row.AppId == ask.AppId ? row.Variable : null;
        var use = await standIns.EnsureAsync(row.Server, row.Name, row.Role ?? row.Name, own is null ? null : Pooled(own, OldOf(ask, own)), ct);
        var kept = (await configFiles.ListAsync(ask.AppId, ct)).FirstOrDefault(f => f.Path == NeonStandInUse.CaPath);
        var saved = await configFiles.SaveAsync(ask.AppKey, kept?.Id, use.CaFile, ct);
        if (!saved.Ok)
            throw new NeonStandInException($"its certificate couldn't be saved as {ask.AppName}'s config file {NeonStandInUse.CaPath}: {saved.Message.TrimEnd('.')}");

        string Url(bool pooled) => DatabaseUrls.Postgres(user, fresh.Password ?? "", pooled ? use.PooledHost : use.Host, NeonStandIn.PostgresPort, fresh.Database ?? row.Name);
        var set = new List<GitAppVariable>();
        foreach (var v in ask.Olds.Where(v => v.Key != own))
            if (MoveInService.MovedValue(Url(Pooled(v.Key, v.Old)), v.Old, v.Part, DatastoreKind.Postgres) is { } value)
                set.Add(new GitAppVariable(v.Key, value, Secret: v.Part is DatastorePart.Url or DatastorePart.Password, BuildTime: v.BuildTime, Scope: v.Scope));
        // Its build trusts the stand-in too, where a Dockerfile Gitberth writes or Railpack builds it (the file goes in there).
        set.Add(new GitAppVariable(NeonStandInUse.CaVariable, NeonStandInUse.CaPath, Secret: false, BuildTime: true));
        set = set.DistinctBy(v => (v.Key, v.Scope)).ToList();
        logger.LogInformation("{App} reaches {Database} on {Server} through {Container}: {Names} set", ask.AppName, row.Name, row.Server, use.Container,
            string.Join(", ", set.Select(v => v.Key).Distinct()));
        return set;
    }

    /// <summary>
    /// Whether a variable gets the stand-in's pooled-looking name: its old value was Neon's pooler (-pooler. in it); one
    /// whose value couldn't be read goes by its name, as Neon and Vercel name them (…_UNPOOLED, …NON_POOLING and …DIRECT…
    /// are direct, and the rest pooled: @vercel/postgres's sql takes POSTGRES_URL only pooled).
    /// </summary>
    internal static bool Pooled(string key, string? old) =>
        old is { Length: > 0 } ? NeonStandIn.IsPooled(old)
            : !(key.EndsWith("_UNPOOLED", StringComparison.Ordinal) || key.Contains("NON_POOLING", StringComparison.Ordinal) || key.Contains("DIRECT", StringComparison.Ordinal));

    // A variable's old value, production's first (what Gitberth's own variable is made from).
    private static string? OldOf(StandInAsk ask, string key) =>
        ask.Olds.Where(v => v.Key == key).OrderBy(v => v.Scope == EnvScope.Preview ? 1 : 0).Select(v => v.Old).FirstOrDefault(o => o is { Length: > 0 });
}
