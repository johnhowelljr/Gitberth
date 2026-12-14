using System.Globalization;
using System.Text;
using Gitberth.Apps;
using Gitberth.Deploy;
using Gitberth.Network;
using Gitberth.Sources;

namespace Gitberth.Templates;

/// <summary>
/// A template installed onto a server (Runs on): a server runs one container per app, so only a template whose Compose file
/// has one service (its web one) goes there, as an image app (<see cref="Services.AppService.CreateTemplateOnServerAsync"/>):
/// the service's image, command, user, variables, volumes and health check as an image app's, its web port reached at its own
/// address on the LAN, and its databases containers of their own beside it (as any server app's). The file's values that are
/// made of others (BASE_URL: ${APP_URL}, DATABASE_URL: ${DATABASE_URL}?sslmode=disable) are kept as they're written, and each
/// deploy fills them in (<see cref="Resolve"/>) from the app's variables, its databases' and its built-ins, as Compose fills in
/// the file on this host; so is a command word that uses one. What the service asks that a server can't carry
/// (<see cref="ServerRules"/>) is said before Install, never after a build.
/// </summary>
public static class TemplateOnServer
{
    /// <summary>What a template's container on a server may use at most: twice what it needs at least, and 512 MB at the least.</summary>
    public static int MemoryMb(AppTemplate t) => Math.Max(512, t.MemoryMb * 2);

    /// <summary>
    /// Why a template installs on this host only, in one sentence: it runs more than one service, and a server runs one
    /// container per app. Null for one that can go to a server.
    /// </summary>
    public static string? OnThisHostOnly(AppTemplate t) => t.Services.Count <= 1 ? null
        : $"It runs {t.Services.Count.ToString(CultureInfo.InvariantCulture)} services ({string.Join(", ", t.Services)}), and a server runs one container per app, so it installs on this host only.";

    /// <summary>
    /// The template's service as an image app's settings on a server, its volumes named for <paramref name="slug"/>, or why it
    /// can't go there (each a sentence). Its variables are the file's environment, but for those that only pass one of the
    /// template's own on (ADMIN_USER: ${ADMIN_USER}): the app has that one already, as an input, a secret or its database's.
    /// </summary>
    public static (ContainerSettings? Settings, List<string> Problems) Settings(AppTemplate t, string slug)
    {
        if (OnThisHostOnly(t) is { } many) return (null, [many]);
        // Every $ escaped, so the file is read as it's written: ${…} stays in the values, for each deploy to fill in.
        var parsed = ComposeParser.Parse(t.Compose.Replace("$", "$$", StringComparison.Ordinal), t.Web.Service);
        var problems = parsed.Issues.Where(i => i.Severity != ParseSeverity.Note).Select(i => $"Its Compose file: {i.Text}").ToList();
        var s = parsed.Settings;
        if (ServerRules.NotCarried(s) is { Count: > 0 } notCarried)
            problems.Add($"Its service asks for {ServerRules.Join([.. notCarried.Select(n => n.What)])}, which a server can't run yet, so it installs on this host only.");
        foreach (var word in new[] { s.User, s.WorkingDir }.Concat(s.Health.Test ?? []).Concat(s.Mounts.Select(m => m.Target)).OfType<string>().Where(w => w.Contains('$')))
            problems.Add($"Its service uses a variable in {word}, which a server can't fill in there yet, so it installs on this host only.");
        if (problems.Count > 0) return (null, problems);

        // The template's own names, which reach the app as its variables already.
        var own = t.Inputs.Select(i => i.Name).Concat(t.Secrets.Select(x => x.Name)).Concat(t.Databases.Select(d => d.Variable))
            .Concat(t.Databases.SelectMany(TemplateCatalog.PartsOf)).ToHashSet(StringComparer.Ordinal);
        var env = s.Env.Where(e => !(own.Contains(e.Key) && e.Value == "${" + e.Key + "}")).Select(e => e with { FromImage = false }).ToList();
        // One of its settings or secrets that its file sets to something else (its database's variable may be: each deploy fills it in).
        var settingNames = t.Inputs.Select(i => i.Name).Concat(t.Secrets.Select(x => x.Name)).ToHashSet(StringComparer.Ordinal);
        if (env.FirstOrDefault(e => settingNames.Contains(e.Key)) is { } clash)
            return (null, [$"Its service sets {clash.Key} to something other than its setting of that name, which an app on a server can't keep apart yet, so it installs on this host only."]);
        // Its named volumes as an image app's on a server: gb-<slug>-<name>.
        var serviceSlug = Services.AppService.Slugify(t.Web.Service);
        var mounts = s.Mounts.Select(m => m.Kind == MountKind.Volume && m.Source.StartsWith($"gb-{serviceSlug}-", StringComparison.Ordinal)
            ? m with { Source = $"gb-{slug}-{m.Source[$"gb-{serviceSlug}-".Length..]}" } : m).ToList();
        var settings = ServerRules.ForServer(s with
        {
            Env = env,
            Mounts = mounts,
            Ports = [new PortRule(t.Web.Port, "tcp", PortAccess.Internal)],
            Resources = s.Resources with { MemoryBytes = s.Resources.MemoryBytes ?? MemoryMb(t) * 1024L * 1024L },
        });
        return (settings, []);
    }

    /// <summary>Whether a value is made of others (it has a ${…}, $NAME or $$ in it), as a template's file wrote it.</summary>
    public static bool IsComposed(string value) => value.Contains('$', StringComparison.Ordinal);

    /// <summary>
    /// A value as Compose fills it in: ${NAME} and $NAME from <paramref name="lookup"/> (empty when it has none),
    /// ${NAME:-default} and ${NAME-default}, ${NAME:+other} and ${NAME+other}, ${NAME:?error} and ${NAME?error} (empty), and $$
    /// as $. With a colon, an empty value counts as none. <paramref name="used"/> gets each name looked up.
    /// </summary>
    public static string Resolve(string text, Func<string, string?> lookup, ISet<string>? used = null)
    {
        if (!text.Contains('$', StringComparison.Ordinal)) return text;
        var output = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c != '$' || i + 1 >= text.Length)
            {
                output.Append(c);
                i++;
                continue;
            }
            var next = text[i + 1];
            if (next == '$')
            {
                output.Append('$');
                i += 2;
                continue;
            }
            if (next == '{')
            {
                var depth = 0;
                var end = -1;
                for (var j = i + 1; j < text.Length; j++)
                {
                    if (text[j] == '{') depth++;
                    else if (text[j] == '}' && --depth == 0)
                    {
                        end = j;
                        break;
                    }
                }
                if (end < 0)
                {
                    output.Append(text[i..]);
                    break;
                }
                output.Append(Expand(text[(i + 2)..end], lookup, used));
                i = end + 1;
                continue;
            }
            if (char.IsAsciiLetter(next) || next == '_')
            {
                var j = i + 1;
                while (j < text.Length && (char.IsAsciiLetterOrDigit(text[j]) || text[j] == '_')) j++;
                var name = text[(i + 1)..j];
                used?.Add(name);
                output.Append(lookup(name) ?? "");
                i = j;
                continue;
            }
            output.Append(c);
            i++;
        }
        return output.ToString();
    }

    private static string Expand(string inner, Func<string, string?> lookup, ISet<string>? used)
    {
        var n = 0;
        while (n < inner.Length && (char.IsAsciiLetterOrDigit(inner[n]) || inner[n] == '_')) n++;
        var name = inner[..n];
        if (name.Length == 0) return "";
        used?.Add(name);
        var value = lookup(name);
        var rest = inner[n..];
        var colon = rest.StartsWith(':');
        var op = colon ? rest[1..] : rest;
        var set = colon ? value is { Length: > 0 } : value is not null;
        if (op.Length == 0) return value ?? "";
        return op[0] switch
        {
            '-' => set ? value! : Resolve(op[1..], lookup, used),
            '+' => set ? Resolve(op[1..], lookup, used) : "",
            '?' => set ? value! : "",
            _ => value ?? "",
        };
    }
}
