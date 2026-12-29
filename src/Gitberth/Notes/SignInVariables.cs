using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Network;

namespace Gitberth.Notes;

/// <summary>One of an app's variables that somebody signs in to it with. Its text form never holds the value.</summary>
public sealed record SignInVariable(string Key, string Value, bool Secret)
{
    public override string ToString() => $"SignInVariable {{ Key = {Key}, Secret = {Secret} }}";
}

/// <summary>
/// Which of an app's variables are for signing in to it: an admin's password or token (ADMIN_PASSWORD, GF_SECURITY_ADMIN_PASSWORD,
/// PASSWORD, ADMIN_TOKEN, MASTER_KEY) and the user name set beside it. The Notes tab shows them as they are now, next to what
/// it keeps itself; they stay the Environment tab's to change. A database's, a mail server's and a signing key aren't, unless
/// the app is that database. Pure.
/// </summary>
public static class SignInVariables
{
    // The word a password's or a token's name ends in, and the one right before it that says whose it is.
    private static readonly HashSet<string> PasswordWords = new(StringComparer.Ordinal) { "PASSWORD", "PASS", "PASSWD", "PWD", "PASSPHRASE" };
    private static readonly HashSet<string> TokenWords = new(StringComparer.Ordinal) { "TOKEN", "KEY", "SECRET" };
    private static readonly HashSet<string> UserWords = new(StringComparer.Ordinal) { "USER", "USERNAME", "EMAIL", "MAIL", "LOGIN", "NAME" };
    private static readonly HashSet<string> PasswordOf = new(StringComparer.Ordinal)
    {
        "ADMIN", "ADMINISTRATOR", "ROOT", "SUPERUSER", "OWNER", "USER", "INITIAL", "DEFAULT", "BOOTSTRAP", "INIT", "MASTER", "WEB", "WEBUI", "UI", "GUI",
        "LOGIN", "AUTH", "BASICAUTH", "ACCESS", "API", "ELASTIC", "DASHBOARD",
    };
    private static readonly HashSet<string> TokenOf = new(StringComparer.Ordinal) { "ADMIN", "ROOT", "MASTER", "BOOTSTRAP", "SETUP", "JUPYTER", "LOGIN" };

    // What makes it another service's, wherever it stands in the name.
    private static readonly HashSet<string> Services = new(StringComparer.Ordinal)
    {
        "DB", "DATABASE", "POSTGRES", "POSTGRESQL", "PG", "PGSQL", "MYSQL", "MARIADB", "MONGO", "MONGODB", "REDIS", "VALKEY", "RABBITMQ", "AMQP", "SMTP", "MAIL",
        "MAILER", "IMAP", "LDAP", "S3", "AWS",
    };

    /// <param name="env">The app's variables. A preview's or an environment's own aren't looked at.</param>
    /// <param name="image">What it runs: a database's own user and password are for signing in to it.</param>
    public static IReadOnlyList<SignInVariable> Of(IReadOnlyList<EnvSetting> env, string image)
    {
        var database = ConnectionDetails.EngineOf(image) is not null;
        var all = env.Where(e => e.Value.Length > 0 && e.Scope is EnvScope.All or EnvScope.Production).Select(e => (Env: e, Parts: Parts(e.Key))).ToList();
        var shown = new List<SignInVariable>();
        foreach (var (secret, parts) in all)
        {
            if (!IsSecret(parts, database) || Hashed(secret.Value)) continue;
            // The user name set beside it: the same name but for its last word, or that name itself (KEYCLOAK_ADMIN).
            var whose = parts[..^1];
            foreach (var (user, words) in all)
                if (shown.All(s => s.Key != user.Key) && (words.AsSpan().SequenceEqual(whose) || IsUser(words, whose)))
                    shown.Add(new SignInVariable(user.Key, user.Value, user.Secret));
            shown.Add(new SignInVariable(secret.Key, secret.Value, Secret: true));
        }
        return shown;
    }

    private static string[] Parts(string key) => key.ToUpperInvariant().Split(['_', '-', '.'], StringSplitOptions.RemoveEmptyEntries);

    private static bool IsSecret(string[] parts, bool database)
    {
        if (parts.Length == 0) return false;
        // The app's own password and nothing more: PASSWORD, or Pi-hole's WEBPASSWORD.
        if (parts is ["PASSWORD"] or ["WEBPASSWORD"]) return true;
        if (parts.Length < 2) return false;
        var (whose, what) = (parts[^2], parts[^1]);
        if (database && PasswordWords.Contains(what)) return true;
        if (parts.Any(Services.Contains)) return false;
        return PasswordWords.Contains(what) && PasswordOf.Contains(whose) || TokenWords.Contains(what) && TokenOf.Contains(whose);
    }

    private static bool IsUser(string[] parts, string[] whose) =>
        parts.Length > whose.Length && parts.AsSpan(0, whose.Length).SequenceEqual(whose) && parts[whose.Length..] is { Length: 1 or 2 } rest
        && rest.All(UserWords.Contains);

    // A hash isn't what somebody types: Argon2's, bcrypt's.
    private static bool Hashed(string value) =>
        value.StartsWith("$argon2", StringComparison.Ordinal) || value.StartsWith("$2a$", StringComparison.Ordinal)
        || value.StartsWith("$2b$", StringComparison.Ordinal) || value.StartsWith("$2y$", StringComparison.Ordinal);
}
