namespace Gitberth.Docker;

/// <summary>
/// Labels Gitberth puts on the images it builds. What a build found out travels with its image, so a rollback or a
/// settings change that reuses an image gets what that image was built with.
/// </summary>
public static class ImageLabels
{
    /// <summary>The container port the image was built to be published on.</summary>
    public const string Port = "gitberth.port";

    /// <summary>The cron jobs from the app's vercel.json, as JSON: [{"path":"/api/x","schedule":"0 6 * * *"}].</summary>
    public const string Crons = "gitberth.crons";

    /// <summary>
    /// The routing in the app's vercel.json (redirects, rewrites, headers, cleanUrls, trailingSlash, routes), as compact JSON,
    /// on an image whose app serves itself: Gitberth's edge applies it on the app's domains. A site Gitberth serves with
    /// nginx has it in its nginx config instead, and no label.
    /// </summary>
    public const string Routes = "gitberth.routes";

    /// <summary>
    /// The other sites a static site's rewrites proxy to (https://api.example.com:443, a space between), on an image whose
    /// own nginx has their upstreams (Detection.NginxRouting.ProxiesFile): Gitberth writes their checked addresses into its
    /// container (Domains.StaticProxies). A static site's image whose nginx proxies rewrites without it was built before
    /// Gitberth checked them, and Health says so.
    /// </summary>
    public const string Proxies = "gitberth.proxies";

    /// <summary>
    /// "1" on an image (and a Compose web service's container) whose vercel.json has images: /_vercel/image resizes them
    /// through Gitberth's image helpers (ImageResizing.ImageResizer), which are kept while any container here has it.
    /// </summary>
    public const string Images = "gitberth.images";

    /// <summary>The prefix the app's framework gives Vercel's variables, like NEXT_PUBLIC_.</summary>
    public const string EnvPrefix = "gitberth.env-prefix";

    /// <summary>"true" when the app signs people in with Auth.js (next-auth), which needs to know its public address.</summary>
    public const string AuthJs = "gitberth.authjs";

    /// <summary>"true" when the app's code checks process.env.VERCEL itself.</summary>
    public const string ChecksVercel = "gitberth.checks-vercel";

    /// <summary>On every image Gitberth builds now: an image without it was built before Gitberth kept what a build finds out.</summary>
    public const string Traits = "gitberth.traits";

    /// <summary>"railpack" on an image Railpack built: its container gets PORT, and a Command runs through its bash -c.</summary>
    public const string Builder = "gitberth.builder";

    /// <summary>The Railpack release that built the image, like 0.46.1.</summary>
    public const string RailpackVersion = "gitberth.railpack";

    /// <summary>The tool versions Railpack resolved, as name@version pairs ("node@22.11.0 python@3.13.2"): a plain redeploy keeps them.</summary>
    public const string RailpackPackages = "gitberth.railpack.packages";
}
