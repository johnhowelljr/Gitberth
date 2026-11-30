namespace Gitberth.Components.Shared;

/// <summary>Icons of Gitberth's own, as SVG content for a 24 x 24 box (what <see cref="SvgIcon"/> draws), where Material's have none.</summary>
public static class GitberthIcons
{
    /// <summary>A database: a cylinder, in outline, with its two bands.</summary>
    public const string Database =
        "<path fill-rule=\"evenodd\" d=\"M12 2C7.58 2 4 3.79 4 6v12c0 2.21 3.58 4 8 4s8-1.79 8-4V6c0-2.21-3.58-4-8-4zm0 2c3.87 0 6 1.5 6 2s-2.13 2-6 2-6-1.5-6-2 2.13-2 6-2zM6 8.7c1.5.8 3.6 1.3 6 1.3s4.5-.5 6-1.3v2.7c-1.3 1-3.6 1.6-6 1.6s-4.7-.6-6-1.6zm0 4.9c1.5.9 3.6 1.4 6 1.4s4.5-.5 6-1.4v4c0 .6-2.1 2.4-6 2.4s-6-1.8-6-2.4z\"/>";

    /// <summary>GitLab's mark (the tanuki), in one colour like Material's GitHub one, where MudBlazor has none.</summary>
    public const string GitLab =
        "<path d=\"m23.6 9.59-.03-.09L20.3.98a.85.85 0 0 0-.34-.4.87.87 0 0 0-1 .05.87.87 0 0 0-.29.44l-2.2 6.75H7.54L5.33 1.07a.86.86 0 0 0-.29-.44.87.87 0 0 0-1-.05.86.86 0 0 0-.34.4L.43 9.5l-.03.09a6.07 6.07 0 0 0 2.01 7.01l.01.01.03.02 4.98 3.73 2.46 1.86 1.5 1.13a1 1 0 0 0 1.22 0l1.5-1.13 2.46-1.86 5.01-3.75.01-.01a6.07 6.07 0 0 0 2.01-7z\"/>";

    // ---- (builder A) any Git host ----

    /// <summary>Forgejo, as a simple mark of its own drawing: two branches from one commit, each to a commit of its own.</summary>
    public const string Forgejo =
        "<g fill=\"none\" stroke=\"currentColor\" stroke-width=\"2.2\" stroke-linecap=\"round\"><path d=\"M7 17.3V9a4.5 4.5 0 0 1 4.5-4.5h2.8\"/>"
        + "<path d=\"M7 17.3v-2.8a4.5 4.5 0 0 1 4.5-4.5h2.8\"/><circle cx=\"16.5\" cy=\"4.5\" r=\"2.2\"/><circle cx=\"16.5\" cy=\"10\" r=\"2.2\"/>"
        + "<circle cx=\"7\" cy=\"19.5\" r=\"2.2\"/></g>";

    /// <summary>Bitbucket's bucket, in one colour.</summary>
    public const string Bitbucket =
        "<path d=\"M.78 1.21a.77.77 0 0 0-.77.89l3.26 19.81c.09.5.52.87 1.03.88h15.65a.77.77 0 0 0 .77-.65l3.27-20.03a.77.77 0 0 0-.77-.9zM14.52 15.53H9.52L8.17 8.47h7.56z\"/>";

    /// <summary>Any other Git server: a commit graph in a diamond.</summary>
    public const string Git =
        "<path d=\"M12 2.6 21.4 12 12 21.4 2.6 12z\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.8\" stroke-linejoin=\"round\"/>"
        + "<path d=\"M9.3 9.3l4.9 4.9M11.75 11.75v3.4\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.5\" stroke-linecap=\"round\"/>"
        + "<circle cx=\"9.3\" cy=\"9.3\" r=\"1.35\"/><circle cx=\"14.2\" cy=\"14.2\" r=\"1.35\"/><circle cx=\"11.75\" cy=\"15.6\" r=\"1.35\"/>";

    /// <summary>A Git host's mark: GitHub's and GitLab's own, Forgejo's (or a teacup for Gitea), Bitbucket's, or plain Git's.</summary>
    public static string OfHost(Gitberth.Git.GitHost host, string? flavor = null) => host switch
    {
        Gitberth.Git.GitHost.GitLab => GitLab,
        Gitberth.Git.GitHost.Gitea => flavor == "Gitea" ? MudBlazor.Icons.Material.Outlined.EmojiFoodBeverage : Forgejo,
        Gitberth.Git.GitHost.Bitbucket => Bitbucket,
        Gitberth.Git.GitHost.Plain => Git,
        _ => MudBlazor.Icons.Custom.Brands.GitHub,
    };

    /// <summary>An app's repo's host's mark, from its Owner column.</summary>
    public static string OfOwner(string? owner) =>
        OfHost(Gitberth.Git.RepoRef.HostOf(owner), Gitberth.Git.RepoRef.HostOf(owner) == Gitberth.Git.GitHost.Gitea ? Gitberth.Git.GitHostWords.NameOf(owner) : null);
    // ---- (builder A) end ----
}
