using Gitberth.Sources;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Gitberth.Databases;

/// <summary>
/// POST /databases/dump-upload?app=&lt;id&gt;&amp;database=&lt;id&gt;: Import data's uploaded dump, from Gitberth's own page (the
/// Import data dialog), for signed-in people only: multipart/form-data, the page's antiforgery token
/// (__RequestVerificationToken) first, checked before a byte of the file is read, then the file (file), streamed to the
/// data folder (<see cref="DatabaseService.ReceiveDumpAsync"/>), never held, at most <see cref="DumpFiles.MaxSize"/>. It
/// answers {id, name, size}; the dialog then loads it with Import. A refusal answers one plain sentence.
/// </summary>
public static class DumpEndpoints
{
    public const string Path = "/databases/dump-upload";

    /// <summary>The address the dialog sends a dump to (relative, as the page's other uploads).</summary>
    public static string UrlFor(int appId, int databaseId) =>
        $"{Path.TrimStart('/')}?app={appId.ToString(System.Globalization.CultureInfo.InvariantCulture)}&database={databaseId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    public static void Map(WebApplication app) => app.MapPost(Path, UploadAsync).WithMetadata(new Security.ChecksActAttribute(Security.Act.ChangeApps));

    private static async Task UploadAsync(HttpContext context, IAntiforgery antiforgery, IOptions<AntiforgeryOptions> antiforgeryOptions, DatabaseService databases,
        ILoggerFactory loggers)
    {
        var ct = context.RequestAborted;
        if (context.User.Identity?.IsAuthenticated != true)
        {
            await PlainAsync(context, StatusCodes.Status401Unauthorized, "You're signed out. Sign in again, then upload the file.");
            return;
        }
        if (Security.Rights.RefusalFor(context, Security.Act.ChangeApps) is { } refused)
        {
            await PlainAsync(context, StatusCodes.Status403Forbidden, refused);
            return;
        }
        if (!int.TryParse(context.Request.Query["app"], out var appId) || !int.TryParse(context.Request.Query["database"], out var databaseId))
        {
            await PlainAsync(context, StatusCodes.Status400BadRequest, "Say which app's database the file is for. Reload the page and try again.");
            return;
        }
        // The limit is Gitberth's own (DumpFiles.MaxSize, counted as it's written), not the server's default.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
        if (UploadEndpoints.Boundary(context.Request) is not { } boundary)
        {
            await PlainAsync(context, StatusCodes.Status400BadRequest, "The file has to come as a form upload.");
            return;
        }
        var options = antiforgeryOptions.Value;
        var reader = new MultipartReader(boundary, context.Request.Body) { HeadersLengthLimit = 16 * 1024 };

        // The page's token first: checked before anything of the file is read (put where the antiforgery check reads it).
        var section = await reader.ReadNextSectionAsync(ct);
        if (section is null || UploadEndpoints.FieldName(section) != options.FormFieldName || options.HeaderName is null)
        {
            await PlainAsync(context, StatusCodes.Status400BadRequest, "The page's form token didn't come first. Reload the page and try again.");
            return;
        }
        var token = await ReadSmallAsync(section.Body, 8 * 1024, ct);
        context.Request.Headers[options.HeaderName] = token;
        if (token is null || !await antiforgery.IsRequestValidAsync(context))
        {
            await PlainAsync(context, StatusCodes.Status400BadRequest, "The page's form token wasn't accepted. Reload the page and try again.");
            return;
        }

        section = await reader.ReadNextSectionAsync(ct);
        if (section is null || UploadEndpoints.FieldName(section) != "file")
        {
            await PlainAsync(context, StatusCodes.Status400BadRequest, "No file came with the upload.");
            return;
        }
        try
        {
            var dump = await databases.ReceiveDumpAsync(appId, databaseId, UploadEndpoints.FileName(section), section.Body, ct);
            await Results.Json(new { id = dump.Id, name = dump.Name, size = dump.Size }).ExecuteAsync(context);
        }
        catch (UploadRefusedException ex)
        {
            await PlainAsync(context, StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            await PlainAsync(context, StatusCodes.Status409Conflict, ex.Message);
        }
        catch (IOException ex) when (!ct.IsCancellationRequested)
        {
            loggers.CreateLogger("Gitberth.Databases").LogWarning(ex, "An uploaded dump couldn't be written");
            await PlainAsync(context, StatusCodes.Status507InsufficientStorage, "The file couldn't be written here: " + ex.Message.TrimEnd('.') + ".");
        }
    }

    // A form field's value, never more than max bytes of it.
    private static async Task<string?> ReadSmallAsync(Stream body, int max, CancellationToken ct)
    {
        var buffer = new byte[max + 1];
        var read = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        return read > max ? null : System.Text.Encoding.UTF8.GetString(buffer, 0, read).Trim();
    }

    private static Task PlainAsync(HttpContext context, int status, string sentence)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync(sentence);
    }
}
