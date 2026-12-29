using Gitberth.Data;

namespace Gitberth.Diagnosis;

/// <summary>How much a finding matters: a Problem stops the app or its deploy; Advice is worth a look while it runs.</summary>
public enum FindingLevel { Advice, Problem }

/// <summary>
/// One thing that's wrong with an app, as Gitberth reads it from a deploy's log, the container's output and the app's
/// settings: what's wrong, how to fix it, and, where Gitberth can, a fix it does itself when asked.
/// </summary>
/// <param name="Id">Its name among the app's findings (folder:/data), the same each time it's found: a fix asks for it by this.</param>
/// <param name="Title">What's wrong, in one line without a full stop: "It can't write to /data".</param>
/// <param name="What">Why it's wrong, in a sentence or two.</param>
/// <param name="How">How a person puts it right.</param>
public sealed record Finding(string Id, FindingLevel Level, string Title, string What, string How)
{
    /// <summary>The line of the log that says it (secrets masked, as the log has them); null when the settings say it.</summary>
    public string? Line { get; init; }

    /// <summary>What Gitberth does about it when asked; null when only a person can.</summary>
    public FindingFix? Fix { get; init; }

    /// <summary>Where a person does it by hand; null when it's not a page of Gitberth's.</summary>
    public FindingLink? Link { get; init; }
}

/// <summary>A page to put a finding right on: "Environment", apps/gb-shop/environment.</summary>
public sealed record FindingLink(string Label, string Href);

/// <summary>What Gitberth does about a finding: its steps, then a deploy.</summary>
/// <param name="Does">The same in words, as the panel says it before the button is pressed.</param>
/// <param name="Steps">What's changed before the deploy; none when a deploy is all it takes.</param>
/// <param name="Label">The button's words.</param>
public sealed record FindingFix(string Does, IReadOnlyList<FixStep> Steps, string Label = "Fix it")
{
    /// <summary>The values only a person knows, asked for before it runs.</summary>
    public IReadOnlyList<FixStep.Ask> Asks => Steps.OfType<FixStep.Ask>().ToList();
}

/// <summary>How a made-up secret is written, as what reads it expects.</summary>
public enum SecretShape
{
    /// <summary>32 random bytes, as 64 hex digits.</summary>
    Hex,
    /// <summary>64 random bytes, as 128 hex digits (Rails' secret_key_base).</summary>
    LongHex,
    /// <summary>base64: and 32 random bytes (Laravel's APP_KEY).</summary>
    Laravel,
}

/// <summary>One change a fix makes to the app.</summary>
public abstract record FixStep
{
    private FixStep() { }

    /// <summary>A named volume at a folder, handed to the user the app runs as; what the running version keeps there comes along.</summary>
    public sealed record Volume(string Name, string Target) : FixStep;

    /// <summary>The volume the app has at this folder is handed, files and all, to the user it runs as.</summary>
    public sealed record OwnVolume(string Target) : FixStep;

    /// <summary>The mount at this folder is no longer read-only.</summary>
    public sealed record Writable(string Target) : FixStep;

    /// <summary>The container's own files are no longer read-only.</summary>
    public sealed record WritableRoot : FixStep;

    /// <summary>A variable's value.</summary>
    public sealed record Variable(string Key, string Value, bool BuildTime = false) : FixStep;

    /// <summary>A variable the app has is passed to its build too, or no longer.</summary>
    public sealed record ToBuild(string Key, bool On = true) : FixStep;

    /// <summary>A variable that gets a long random value, made when the fix runs and shown nowhere.</summary>
    public sealed record Secret(string Key, SecretShape Shape = SecretShape.Hex, bool BuildTime = false) : FixStep;

    /// <summary>A variable whose value the person types.</summary>
    /// <param name="Hint">What it looks like, in the empty field.</param>
    public sealed record Ask(string Key, bool Hidden, string? Hint = null, bool BuildTime = false) : FixStep;

    /// <summary>Its web port is this one.</summary>
    public sealed record WebPort(int ContainerPort) : FixStep;

    /// <summary>The port it publishes on this taken host port gets a free one.</summary>
    public sealed record OtherHostPort(int HostPort) : FixStep;

    /// <summary>Its memory limit.</summary>
    public sealed record Memory(long Bytes) : FixStep;

    /// <summary>Its health URL; null for none.</summary>
    public sealed record HealthPath(string? Path) : FixStep;

    /// <summary>The command that installs its dependencies.</summary>
    public sealed record Install(string Command) : FixStep;

    /// <summary>The Node.js major version it's built with and runs on.</summary>
    public sealed record Node(string Major) : FixStep;

    /// <summary>The command that runs before each new version takes over.</summary>
    public sealed record Release(string Command) : FixStep;

    /// <summary>A database of its own, its address in the variable <paramref name="Key"/>.</summary>
    public sealed record Database(DatabaseKind Kind, string Key) : FixStep;
}

/// <summary>An app's findings, and where they were read.</summary>
/// <param name="Key">The app's key (its container's name).</param>
/// <param name="DeploymentId">The deploy whose log they're from; null when they're from the container's output or the settings.</param>
/// <param name="Source">Where they're from, as the panel says it: "From deploy #12's log".</param>
/// <param name="Findings">What's wrong, the worst first.</param>
/// <param name="Note">Why nothing here can be fixed by Gitberth any more, or by it at all; null when it can.</param>
public sealed record AppFindings(string Key, int? DeploymentId, string Source, IReadOnlyList<Finding> Findings, string? Note = null)
{
    public bool Any => Findings.Count > 0;

    /// <summary>Something stops the app or its deploy, rather than only being worth a look.</summary>
    public bool Broken => Findings.Any(f => f.Level == FindingLevel.Problem);
}

/// <summary>What a fix did.</summary>
/// <param name="DeploymentId">The deploy that makes it live, for an app Gitberth deploys.</param>
/// <param name="AppId">That app's ID, for the deploy's page.</param>
public sealed record FixOutcome(bool Ok, string Message, int? DeploymentId = null, int? AppId = null);
