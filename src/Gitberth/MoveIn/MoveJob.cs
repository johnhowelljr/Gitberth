namespace Gitberth.MoveIn;

/// <summary>Where a step of a move is: waiting its turn, under way, done, failed (with why), or skipped (with why).</summary>
public enum MoveStepState { Waiting, Running, Done, Failed, Skipped }

/// <summary>
/// One line of a move's list: a project's shared variables, an app made, a release command, a schedule, a database and
/// its data, private names, a domain, a first deploy. Its text names what it does; its detail says how it went, in words
/// that never hold a secret.
/// </summary>
public sealed class MoveStep
{
    internal MoveStep(string project, string text, string? service = null)
    {
        Project = project;
        Text = text;
        Service = service;
    }

    /// <summary>The project it's part of, by its name on the host.</summary>
    public string Project { get; }

    /// <summary>The service it's about (its <see cref="MoveService.Key"/>), when it's one's.</summary>
    public string? Service { get; }

    public string Text { get; internal set; }

    public MoveStepState State { get; internal set; } = MoveStepState.Waiting;

    /// <summary>How it went, or why it didn't: what the step's service said.</summary>
    public string? Detail { get; internal set; }

    /// <summary>
    /// A link that goes with <see cref="Detail"/>: the address an app came up on, a deploy's log. Its text is linked where
    /// the detail says it, else after it. Set with each detail: a detail without one has none.
    /// </summary>
    public MoveLink? Link { get; internal set; }

    /// <summary>The app it made or worked on, by its key (gb-shop), for its link.</summary>
    public string? AppKey { get; internal set; }
}

/// <summary>A link in a step's detail: its words, where it goes, and whether it's an app's own address (opened in a new tab).</summary>
public sealed record MoveLink(string Text, string Href, bool External = false);

/// <summary>An app a move made: its name and key, for the list's links and the end's "check each app".</summary>
public sealed record MovedApp(string Project, string Name, string Key);

/// <summary>
/// A move under way or done (<see cref="MoveInService.Start"/>): its steps as they fill in, the apps it made, and what's
/// left for the owner. It runs in the background, so the page can be left and come back to it. It keeps the token and the
/// databases' connection strings only while it makes the apps: they're dropped, with every variable's value, before it
/// follows the first deploys until each app answers.
/// </summary>
public sealed class MoveJob
{
    private readonly object _gate = new();
    private readonly List<MovedApp> _apps = [];
    // What's left, a line each with the project it's of; and the projects that made no app, with why.
    private readonly List<(string Project, string Line)> _todo = [];
    private readonly Dictionary<string, string> _unmoved = new(StringComparer.Ordinal);

    internal MoveJob(string id, HostAccess access, IReadOnlyList<MoveProject> projects, IReadOnlyList<MoveStep> steps)
    {
        Id = id;
        Host = access.Host;
        Access = access;
        Projects = projects;
        Steps = steps;
    }

    /// <summary>Its address on the page: apps/move-in?job=…</summary>
    public string Id { get; }

    public HostKind Host { get; }

    /// <summary>Where the page that started it was opened: the apps' LAN addresses are said as the pages say them.</summary>
    internal string? BaseUri { get; init; }

    public DateTime StartedAt { get; } = DateTime.UtcNow;

    /// <summary>Every step, in the order they run.</summary>
    public IReadOnlyList<MoveStep> Steps { get; }

    /// <summary>The projects' names, as the page heads the list.</summary>
    public IReadOnlyList<string> ProjectNames => Projects.Select(p => p.Name).ToList();

    /// <summary>The apps made so far, in order.</summary>
    public IReadOnlyList<MovedApp> Apps
    {
        get { lock (_gate) return [.. _apps]; }
    }

    /// <summary>
    /// What's left for the owner to do, a line each: a step that failed and how to finish it, a value to type, a domain to
    /// add. Only the projects that made an app have any: one that made none has nothing here to finish, and says why it
    /// wasn't moved in instead (<see cref="WhyNotMovedIn"/>).
    /// </summary>
    public IReadOnlyList<string> Todo
    {
        get { lock (_gate) return _todo.Where(t => !_unmoved.ContainsKey(t.Project)).Select(t => t.Line).ToList(); }
    }

    /// <summary>Why the project wasn't moved in (it made no app), in its apps' own words; null when it made one, or hasn't ended.</summary>
    public string? WhyNotMovedIn(string project)
    {
        lock (_gate) return _unmoved.GetValueOrDefault(project);
    }

    /// <summary>The move ended with nothing moved in: none of its projects made an app.</summary>
    public bool NothingMoved
    {
        get
        {
            if (!Done) return false;
            lock (_gate) return ProjectNames.All(_unmoved.ContainsKey);
        }
    }

    /// <summary>Ends once every step has run (or was skipped); it never faults.</summary>
    public Task Completion { get; internal set; } = Task.CompletedTask;

    private volatile bool _ended;

    /// <summary>
    /// The move ended: true from the last change it raises (<see cref="End"/>), so a page that draws it again then shows
    /// its end. <see cref="Completion"/> only completes after that change has been raised, from inside the move's task.
    /// </summary>
    public bool Done => _ended;

    /// <summary>How many steps failed.</summary>
    public int Failed => Steps.Count(s => s.State == MoveStepState.Failed);

    /// <summary>Raised after each step's change, from the move's own thread.</summary>
    public event Action? Changed;

    /// <summary>The token, while the move runs; null once it ended.</summary>
    internal HostAccess? Access { get; private set; }

    /// <summary>The job's own copy of the projects as the review left them; their connection strings and values go before it follows the first deploys.</summary>
    internal IReadOnlyList<MoveProject> Projects { get; }

    internal void Set(MoveStep step, MoveStepState state, string? detail = null, string? appKey = null, MoveLink? link = null)
    {
        lock (_gate)
        {
            step.State = state;
            if (detail is not null) (step.Detail, step.Link) = (detail, link);
            if (appKey is not null) step.AppKey = appKey;
        }
        Raise();
    }

    internal void Made(MovedApp app)
    {
        lock (_gate) _apps.Add(app);
        Raise();
    }

    internal void Left(string project, string line)
    {
        lock (_gate)
            if (!_todo.Contains((project, line))) _todo.Add((project, line));
        Raise();
    }

    /// <summary>The project made no app: it wasn't moved in, for this reason.</summary>
    internal void NotMovedIn(string project, string why)
    {
        lock (_gate) _unmoved[project] = why;
        Raise();
    }

    /// <summary>The move ended: what it held is dropped (<see cref="Forget"/>), it's <see cref="Done"/>, and its last change is raised.</summary>
    internal void End()
    {
        Forget();
        _ended = true;
        Raise();
    }

    /// <summary>The move ended: the token, every connection string and every variable's value are dropped from its copy.</summary>
    internal void Forget()
    {
        Access = null;
        foreach (var project in Projects)
        {
            foreach (var store in project.Datastores) store.Url = null;
            foreach (var v in project.Shared) v.Value = null;
            foreach (var v in project.Services.SelectMany(s => s.Variables)) v.Value = null;
        }
    }

    internal void Raise()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
            // A page that went away mid-render isn't the move's problem.
        }
    }
}
