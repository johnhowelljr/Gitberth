using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SQLitePCL;

namespace Gitberth.Data;

/// <summary>
/// A change the database refused, in plain words. EF Core says "An error occurred while saving the entity changes. See the
/// inner exception for details." for every refused save, and SQLite "SQLite Error 19: 'UNIQUE constraint failed:
/// Apps.Slug'."; neither tells a person, or an AI agent, what happened. These words do, from SQLite's own error: a name or
/// other value that's taken (and which), the database busy for a moment, the disk full or failing, the database read-only,
/// what it belongs to removed meanwhile, or the row changed meanwhile; anything else gets a general sentence, and Gitberth's
/// log has the details (EF Core writes every refusal there). They never repeat SQL, nor a value that's secret (a token's
/// hash), nor a value the change didn't carry.
/// <para>
/// Every write says them: <see cref="GitberthDb"/> throws a refused save again in them, and a write that doesn't go through
/// SaveChanges (ExecuteUpdate, ExecuteDelete) ends in <see cref="InPlainWords"/>. Pages, the agents' tools and jobs show an
/// exception's message as they do for any other failure.
/// </para>
/// </summary>
public static partial class SaveProblem
{
    internal const string Busy = "The database was busy, so the change wasn't saved. Try again in a moment.";
    internal const string Full = "The disk Gitberth keeps its data on is full, so the change wasn't saved. Free some space, then try again.";
    internal const string ReadOnly = "Gitberth's database is read-only, so the change wasn't saved. Make its data folder writable, then try again.";
    internal const string DiskFailed = "The disk Gitberth keeps its data on couldn't be written to, so the change wasn't saved. Check the disk, then try again.";
    internal const string Gone = "The change wasn't saved: what it belongs to was removed in the meantime.";
    internal const string Changed = "It was changed or removed in the meantime, so this change wasn't saved. Try again.";
    internal const string General = "The database refused the change, so it wasn't saved. Gitberth's log says why.";
    // Two changes saved the same row at once (a setting, a check of an image): the other one is there now.
    internal const string Raced = "Another change saved the same thing at the same moment, so this one wasn't saved. Try again.";
    // A unique value nothing below names (a new table's): what's known without naming a column.
    internal const string Duplicate = "The change wasn't saved: one just like it is there already.";

    /// <summary>The plain words for a refused change, or null when <paramref name="ex"/> isn't one and doesn't wrap one.</summary>
    public static string? Words(Exception ex)
    {
        DbUpdateException? save = null;
        SqliteException? sqlite = null;
        for (var e = ex; e is not null; e = e.InnerException)
        {
            save ??= e as DbUpdateException;
            sqlite ??= e as SqliteException;
        }
        if (save is DbUpdateConcurrencyException) return Changed;
        if (sqlite is null) return save is null ? null : General;
        return (sqlite.SqliteErrorCode & 0xFF) switch
        {
            raw.SQLITE_BUSY or raw.SQLITE_LOCKED => Busy,
            raw.SQLITE_FULL => Full,
            raw.SQLITE_READONLY or raw.SQLITE_PERM => ReadOnly,
            raw.SQLITE_IOERR => DiskFailed,
            raw.SQLITE_CONSTRAINT => sqlite.SqliteExtendedErrorCode switch
            {
                raw.SQLITE_CONSTRAINT_UNIQUE or raw.SQLITE_CONSTRAINT_PRIMARYKEY => Taken(sqlite.Message, save),
                raw.SQLITE_CONSTRAINT_FOREIGNKEY => Gone,
                _ => General,
            },
            _ => General,
        };
    }

    /// <summary>What to tell someone about a failure: <see cref="Words"/> when it's a refused change, else its own message.</summary>
    public static string Say(Exception ex) => Words(ex) ?? ex.Message;

    /// <summary>
    /// The same refusal in plain words: the same type, the same entries, and SQLite's own exception still inside, for the
    /// log. A concurrency refusal stays one, with EF Core's own inside (it has no database error: EF Core finds it by the
    /// rows a change touched), entries and all: its type takes them only in EF Core's internal form.
    /// </summary>
    internal static DbUpdateException Plain(DbUpdateException ex)
    {
        var words = Words(ex) ?? General;
        return ex is DbUpdateConcurrencyException
            ? new DbUpdateConcurrencyException(words, ex)
            : new DbUpdateException(words, ex.InnerException, ex.Entries);
    }

    /// <summary>SQLite's refusal of a write, again with its codes, in plain words.</summary>
    internal static SqliteException Plain(SqliteException ex) => new(Words(ex), ex.SqliteErrorCode, ex.SqliteExtendedErrorCode);

    /// <summary>
    /// A write that doesn't go through SaveChanges (ExecuteUpdate, ExecuteDelete): its refusal is SQLite's exception, with
    /// its codes, in plain words, as a save's is. Everything else it throws goes as it is.
    /// </summary>
    public static async Task<int> InPlainWords(this Task<int> write)
    {
        try
        {
            return await write;
        }
        catch (SqliteException ex)
        {
            throw Plain(ex);
        }
    }

    // "UNIQUE constraint failed: EnvVars.AppId, EnvVars.Key, EnvVars.Scope": the table's columns that clash, as SQLite names
    // them (a primary key's too).
    [GeneratedRegex(@"UNIQUE constraint failed: (?<columns>\w+\.\w+(?:, \w+\.\w+)*)")]
    private static partial Regex UniqueColumns();

    // Which value is taken, in the words the pages use for it. The value comes from the save's own row (SQLite's message
    // doesn't carry it); a write without one (ExecuteUpdate) says "that". A token's hash is never shown.
    private static string Taken(string message, DbUpdateException? save)
    {
        if (UniqueColumns().Match(message) is not { Success: true } match) return Duplicate;
        var columns = match.Groups["columns"].Value;
        var table = columns[..columns.IndexOf('.', StringComparison.Ordinal)];
        string? Value(string column) => ValueOf(save, table, column);
        return columns switch
        {
            "Apps.Slug" => $"{The("network name", Value("Slug"))} is taken: another app has it.",
            "Apps.Container" => $"{The("container name", Value("Container"))} is taken: another app has it.",
            "Domains.Hostname" => $"{The("domain", Value("Hostname"))} is in use already.",
            "Registries.Host" => $"There's a sign-in for {Value("Host") ?? "that registry"} already.",
            "EnvVars.AppId, EnvVars.Key, EnvVars.Scope" or "EnvVars.AppId, EnvVars.Key, EnvVars.Scope, EnvVars.Environment" =>
                $"It has {Called("a variable", Value("Key"))}{Scope(Value("Scope"), Value("Environment"))} already.",
            "SharedVariables.Key, SharedVariables.Scope" or "SharedVariables.Key, SharedVariables.Scope, SharedVariables.Environment" =>
                $"There's {Called("a shared variable", Value("Key"))}{Scope(Value("Scope"), Value("Environment"))} already.",
            "ConfigFiles.AppId, ConfigFiles.Path" => $"It has a config file at {Value("Path") ?? "that path"} already.",
            "AppNetworks.AppId, AppNetworks.Network" => $"It's on {Named("network", Value("Network"))} already.",
            "KeptNetworks.ContainerName, KeptNetworks.Network" => $"{Value("ContainerName") ?? "It"} is on {Named("network", Value("Network"))} already.",
            "ContainerPortNotes.ContainerName, ContainerPortNotes.Port, ContainerPortNotes.Protocol" => "That port has a note already.",
            "SharedVariableApps.SharedVariableId, SharedVariableApps.AppId" => "That app has it already.",
            "ApiTokens.TokenHash" or "DeployHooks.TokenHash" => "Its new token happened to match another one, so it wasn't saved. Try again.",
            "ShareLinks.TokenHash" => "The new share link's token happened to match another one's, so it wasn't made. Try again.",
            "Sites.Name" => $"There's a site called {Value("Name") ?? "that"} already.",
            "GuestPasses.Label" => "The new guest pass's random address happened to match another one's, so it wasn't made. Try again.",
            "Users.NormalizedName" => $"Someone is called {Value("NormalizedName") ?? "that"} already. Pick another user name.",
            "UserLinks.TokenHash" => "The new link's token happened to match another one's, so it wasn't made. Try again.",
            "UserLogins.Provider, UserLogins.Subject" => "That account is linked to someone here already: one account signs in one person.",
            "UserPasskeys.CredentialId" => "That passkey was added already.",
            "Sites.AppId" => "That app has a site name already.",
            // Two servers added at once both took the next ID (Settings › Engines).
            "Settings.Key" or "ImageChecks.Reference" or "Previews.AppId" or "DomainRemovals.Hostname" or "Engines.Id" => Raced,
            _ => Duplicate,
        };
    }

    // "the network name web", or "that network name" when the value isn't known; The() starts a sentence with it.
    private static string Named(string what, string? value) => value is null ? $"that {what}" : $"the {what} {value}";

    private static string The(string what, string? value) => string.Concat(char.ToUpperInvariant(Named(what, value)[0]).ToString(), Named(what, value)[1..]);

    private static string Called(string what, string? name) => name is null ? $"{what} with that name" : $"{what} called {name}";

    // A variable's scope, as the Environment tab says it: every deploy (nothing to add), production's, the previews', or an environment's.
    private static string Scope(string? scope, string? environment = null) => scope switch
    {
        nameof(EnvScope.Production) => " for production",
        nameof(EnvScope.Preview) => " for previews",
        nameof(EnvScope.Environment) => environment is { Length: > 0 } name ? $" for the {name} environment" : " for that environment",
        _ => "",
    };

    // The value the refused row has in that column: from the save's entries (one row per command with SQLite), null when
    // there's none.
    private static string? ValueOf(DbUpdateException? save, string table, string column) =>
        (save?.Entries ?? []).Where(e => e.Metadata.GetTableName() == table)
            .Select(e => e.Properties.FirstOrDefault(p => p.Metadata.GetColumnName() == column)?.CurrentValue)
            .OfType<object>().Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)).FirstOrDefault();
}
