namespace Gitberth.Templates;

/// <summary>The templates' icons for the gallery, signed in only: /templates/&lt;id&gt;/icon.</summary>
public static class TemplateEndpoints
{
    /// <summary>The address of a template's icon, as the gallery's img tags use it.</summary>
    public static string IconPath(string id) => $"templates/{Uri.EscapeDataString(id)}/icon";

    public static void Map(WebApplication app)
    {
        // A template that didn't pass its checks is left out of the gallery: said once, at start.
        WarnLeftOut(app.Logger, TemplateCatalog.Bundled);
        // (The templates Gitberth ships pass them all, as TemplateTests makes sure.)

        app.MapGet("/templates/{id}/icon", (string id, TemplateCatalog catalog, HttpContext context) =>
        {
            if (catalog.Icon(id) is not { } icon) return Results.NotFound();
            // A picture and nothing more: an SVG opened on its own runs no script and loads nothing.
            context.Response.Headers.CacheControl = "private, max-age=86400";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox; frame-ancestors 'none'";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Bytes(icon.Bytes, icon.ContentType);
        }).RequireAuthorization(Security.Rights.Policy(Security.Act.See));
    }

    /// <summary>Says in the log, once each, why a template of the catalog was left out of the gallery.</summary>
    internal static void WarnLeftOut(ILogger logger, TemplateCatalog catalog)
    {
        foreach (var problem in catalog.LoadProblems)
            logger.LogWarning("App template left out: {Problem}", problem);
    }
}
