namespace Gitberth.MoveIn.Files;

/// <summary>
/// What a host's files in a repo say, in Move in's model: the services they describe, the databases those use, variables
/// several services share, and notes for what the files hold that doesn't come over. Each host's reader (Heroku's Procfile
/// and app.json, netlify.toml, render.yaml, fly.toml) is pure: the files' text in, this out. "A repository" reads a repo
/// with no token this way, into the same review; a host's source reads a file where its API leaves something out.
/// </summary>
public sealed class HostFiles
{
    public List<MoveService> Services { get; init; } = [];
    public List<MoveDatastore> Datastores { get; init; } = [];
    public List<MoveVariable> Shared { get; init; } = [];
    public List<MoveNote> Notes { get; init; } = [];
}
