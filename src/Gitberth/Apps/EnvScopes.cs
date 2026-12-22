using Gitberth.Data;

namespace Gitberth.Apps;

/// <summary>
/// Whose variables a deploy takes, as Vercel's environments: production's (the app's own container), a preview's, or one
/// environment's that lasts (staging), by its name.
/// </summary>
public readonly record struct EnvTarget(EnvScope Scope, string Environment = "")
{
    public static readonly EnvTarget Production = new(EnvScope.Production);
    public static readonly EnvTarget Preview = new(EnvScope.Preview);

    /// <summary>An environment's deploy (staging).</summary>
    public static EnvTarget For(string environment) => new(EnvScope.Environment, environment);

    /// <summary>A preview's deploy, or production's.</summary>
    public static EnvTarget Of(bool preview) => preview ? Preview : Production;

    /// <summary>The deploy of a preview or environment (<paramref name="info"/>), or production's when there's none.</summary>
    public static EnvTarget Of(PreviewInfo? info) => info is null ? Production : info is { IsEnvironment: true, Environment: { } name } ? For(name) : Preview;

    /// <summary>A value of this scope (and environment) is this target's own: it wins over an All one of the same name.</summary>
    public bool Owns(EnvScope scope, string? environment) =>
        scope == Scope && (Scope != EnvScope.Environment || string.Equals(environment ?? "", Environment, StringComparison.Ordinal));

    /// <summary>A value of this scope reaches this target's deploys: every deploy's, or its own.</summary>
    public bool Takes(EnvScope scope, string? environment) => scope == EnvScope.All || Owns(scope, environment);

    /// <summary>It's a preview's or an environment's deploy, not production's.</summary>
    public bool NotProduction => Scope != EnvScope.Production;

    /// <summary>As sentences say it: "production", "previews", "the staging environment".</summary>
    public string Words => Scope switch
    {
        EnvScope.Preview => "previews",
        EnvScope.Environment => $"the {Environment} environment",
        _ => "production",
    };
}

/// <summary>
/// Which of a Git app's variables a deploy gets, as Vercel's environments: production (the app's own container) gets the
/// All and Production ones, a preview its parent's All and Preview ones, an environment (staging) its parent's All ones and
/// its own. A Production, Preview or environment's value wins over an All one with the same name. The repo's GitHub
/// variables have no scope: every deploy gets them.
/// </summary>
public static class EnvScopes
{
    /// <summary>The variables a deploy gets, in the order they were added.</summary>
    /// <param name="preview">A preview's deploy (its parent's variables are passed); false for production.</param>
    public static List<EnvVar> ForDeploy(IEnumerable<EnvVar> vars, bool preview) => ForDeploy(vars, EnvTarget.Of(preview));

    /// <summary>The variables a deploy of <paramref name="target"/> gets, in the order they were added.</summary>
    public static List<EnvVar> ForDeploy(IEnumerable<EnvVar> vars, EnvTarget target) =>
        Pick(vars, v => v.Scope, v => v.Environment, v => v.Key, target).OrderBy(v => v.Id).ToList();

    /// <summary>The same choice over the settings' rows (the Environment tab's), in their order.</summary>
    public static List<EnvSetting> ForDeploy(IEnumerable<EnvSetting> vars, bool preview) => ForDeploy(vars, EnvTarget.Of(preview));

    /// <summary>The same choice over the settings' rows for <paramref name="target"/>, in their order.</summary>
    public static List<EnvSetting> ForDeploy(IEnumerable<EnvSetting> vars, EnvTarget target) => Pick(vars, v => v.Scope, v => v.Environment, v => v.Key, target).ToList();

    /// <summary>[B6] The same choice over shared variables (Settings › Shared variables), oldest first.</summary>
    public static List<SharedVariable> ForDeploy(IEnumerable<SharedVariable> vars, bool preview) => ForDeploy(vars, EnvTarget.Of(preview));

    /// <summary>The same choice over shared variables for <paramref name="target"/>, oldest first.</summary>
    public static List<SharedVariable> ForDeploy(IEnumerable<SharedVariable> vars, EnvTarget target) =>
        Pick(vars, v => v.Scope, v => v.Environment, v => v.Key, target).OrderBy(v => v.Id).ToList();

    private static IEnumerable<T> Pick<T>(IEnumerable<T> vars, Func<T, EnvScope> scopeOf, Func<T, string?> environmentOf, Func<T, string> keyOf, EnvTarget target)
    {
        var list = vars.Where(v => target.Takes(scopeOf(v), environmentOf(v))).ToList();
        var scoped = list.Where(v => target.Owns(scopeOf(v), environmentOf(v))).Select(keyOf).ToHashSet(StringComparer.Ordinal);
        return list.Where(v => target.Owns(scopeOf(v), environmentOf(v)) || !scoped.Contains(keyOf(v)));
    }

    /// <summary>The scope as the Environment tab names it: an environment's is its name.</summary>
    public static string Label(EnvScope scope, string? environment = null) => scope switch
    {
        EnvScope.Production => "Production",
        EnvScope.Preview => "Preview",
        EnvScope.Environment => environment is { Length: > 0 } name ? name : "Environment",
        _ => "All",
    };

    /// <summary>
    /// A variable's name with its scope, where two of the same name have to be told apart (a review line, a problem):
    /// API_URL, API_URL (Production), API_URL (Preview), API_URL (staging).
    /// </summary>
    public static string Named(string key, EnvScope scope, string? environment = null) => scope == EnvScope.All ? key : $"{key} ({Label(scope, environment)})";
}
