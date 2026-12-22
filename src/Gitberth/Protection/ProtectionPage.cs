using System.Net;

namespace Gitberth.Protection;

/// <summary>
/// The page a visitor without the cookie gets on a password-protected address: the app's (or site's) name, a password
/// field and a button, in Gitberth's look, and nothing else about Gitberth or the app. Its form posts to
/// <see cref="FormPath"/> on the same address, so the cookie it sets is that address's own. Self-contained: no script, no
/// file of its own to load, so nothing else on the address has to stay open for it.
/// </summary>
public static class ProtectionPage
{
    /// <summary>Where the page's form posts the password, on the protected address itself (the edge sends it to Gitberth).</summary>
    public const string FormPath = "/_gitberth/protection";

    /// <summary>What a wrong password is told.</summary>
    public const string WrongWords = "That isn't the password. Try again.";

    /// <summary>What an address that gave too many wrong passwords is told, with how many minutes it waits.</summary>
    public static string ThrottledWords(TimeSpan wait)
    {
        var minutes = Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes));
        return $"Too many wrong passwords from your address. Wait {(minutes == 1 ? "1 minute" : $"{minutes} minutes")}, then try again.";
    }

    /// <summary>What the page says when too many passwords are being tried at once (on this app, or everywhere): the try wasn't counted.</summary>
    public const string BusyWords = "Too many people are entering a password right now. Wait a moment, then try again.";

    /// <summary>What a share link that doesn't let anyone in any more is told.</summary>
    public const string ShareWords = "This share link doesn't work any more: it was revoked, or its time is up. Enter the password, or ask for a new link.";

    /// <summary>
    /// Where a visitor goes after the right password: the address they asked for, when it's a path on this address (one
    /// that starts with a single /), else its home page. Never another site.
    /// </summary>
    public static string Next(string? next)
    {
        if (string.IsNullOrEmpty(next) || next.Length > 4096 || next[0] != '/' || next.StartsWith("//", StringComparison.Ordinal)
            || next.StartsWith("/\\", StringComparison.Ordinal) || next.Any(c => c < 0x20 || c == 0x7f)) return "/";
        // Never back to the form itself.
        return next.StartsWith(FormPath, StringComparison.OrdinalIgnoreCase) ? "/" : next;
    }

    /// <summary>The page, for <paramref name="name"/> (the app's or site's), with what went wrong when something did.</summary>
    /// <param name="next">The address the visitor asked for: where they go once the password is right.</param>
    public static string Html(string name, string? problem, string next)
    {
        var title = WebUtility.HtmlEncode(name);
        var said = problem is null ? "" : $"<p class=\"bad\" role=\"alert\">{WebUtility.HtmlEncode(problem)}</p>";
        return $$"""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <meta name="robots" content="noindex"><title>{{title}}</title>
            <style>
            body{margin:0;min-height:100vh;display:grid;place-items:center;background:#0b0f15;color:#e6edf3;font:15px/1.55 system-ui,-apple-system,Segoe UI,Roboto,sans-serif}
            main{width:min(400px,calc(100vw - 32px));padding:28px;border:1px solid #232b36;border-radius:12px;background:#11161e}
            h1{font-size:20px;margin:0 0 6px;overflow-wrap:anywhere}p{margin:0 0 16px;color:#b6c2cf}
            label{display:block;font-size:13px;color:#8b98a5;margin-bottom:6px}
            input{box-sizing:border-box;width:100%;padding:10px 12px;border:1px solid #2c3644;border-radius:8px;background:#0b0f15;color:#e6edf3;font:15px system-ui,sans-serif}
            input:focus{outline:none;border-color:#4c8dff;box-shadow:0 0 0 3px rgba(76,141,255,.25)}
            button{margin-top:14px;width:100%;padding:10px 18px;border:0;border-radius:8px;background:#2f6fe4;color:#fff;font:600 14px system-ui,sans-serif;cursor:pointer}
            button:hover{background:#3b7bf0}.bad{color:#ff8a92}
            </style></head>
            <body><main><h1>{{title}}</h1><p>This site is protected. Enter its password to continue.</p>
            {{said}}
            <form method="post" action="{{FormPath}}">
              <input type="hidden" name="next" value="{{WebUtility.HtmlEncode(Next(next))}}">
              <label for="password">Password</label>
              <input id="password" name="password" type="password" autocomplete="current-password" autofocus required maxlength="256">
              <button type="submit">Continue</button>
            </form>
            </main></body></html>
            """;
    }

    /// <summary>What the edge answers while it can't ask Gitberth (it's restarting): a short page that says to try again, as nginx's return text (no quote or $ in it).</summary>
    internal const string WaitHtml =
        "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
        + "<meta name=\"robots\" content=\"noindex\"><title>One moment</title><style>body{margin:0;min-height:100vh;display:grid;place-items:center;"
        + "background:#0b0f15;color:#e6edf3;font:16px/1.5 system-ui,-apple-system,Segoe UI,Roboto,sans-serif}main{text-align:center;padding:24px}"
        + "h1{font-size:22px;margin:0 0 8px}p{margin:0;color:#8b98a5}</style></head><body><main><h1>One moment</h1>"
        + "<p>This site is checking passwords again in a moment. Try again in a few seconds.</p></main></body></html>";
}
