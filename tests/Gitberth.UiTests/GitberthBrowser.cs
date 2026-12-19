using Microsoft.Playwright;

namespace Gitberth.UiTests;

/// <summary>
/// The running Gitberth these tests drive, from environment variables. They need one with Docker behind it, so they're
/// skipped unless GITBERTH_UI_URL and GITBERTH_UI_PASSWORD (the admin password) are set:
/// <code>
/// $env:GITBERTH_UI_URL = "http://192.168.1.50:8080"; $env:GITBERTH_UI_PASSWORD = "…"; dotnet test tests/Gitberth.UiTests
/// </code>
/// GITBERTH_UI_BROWSER picks an installed browser (msedge or chrome). Without it Playwright's own Chromium runs, which
/// needs installing once: <c>pwsh tests/Gitberth.UiTests/bin/Debug/net10.0/playwright.ps1 install chromium</c>.
/// The tests only look, apart from renaming a container, which they put back.
/// </summary>
public static class UiTarget
{
    public static string? Url => Get("GITBERTH_UI_URL")?.TrimEnd('/');

    public static string? Password => Get("GITBERTH_UI_PASSWORD");

    public static string? Browser => Get("GITBERTH_UI_BROWSER");

    public const string Missing = "Set GITBERTH_UI_URL and GITBERTH_UI_PASSWORD to run the UI tests against a running Gitberth.";

    private static string? Get(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value.Trim() : null;
}

/// <summary>A test that drives a running Gitberth in a browser, skipped when there's none to drive.</summary>
public sealed class UiFactAttribute : FactAttribute
{
    public UiFactAttribute()
    {
        if (UiTarget.Url is null || UiTarget.Password is null) Skip = UiTarget.Missing;
    }
}

/// <summary>One browser for all the tests, signed in once.</summary>
public sealed class GitberthBrowser : IAsyncLifetime
{
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private string? _signedIn;

    public async Task InitializeAsync()
    {
        if (UiTarget.Url is not { } url || UiTarget.Password is not { } password) return;
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new() { Channel = UiTarget.Browser, Headless = true });
        var context = await _browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync($"{url}/login");
        await page.FillAsync("#username", "admin");
        await page.FillAsync("#password", password);
        await page.ClickAsync("button[type=submit]");
        // Signed in, it goes to the dashboard: as slow as any first page on a busy host. If it doesn't, every test fails
        // with this, so it says where the page got to. Its address is enough: the page streams in what it reads, and its
        // load event can come late on a busy host (with every sample starting), when the dashboard is long there.
        try
        {
            await page.WaitForURLAsync(url + "/", new() { Timeout = 60_000, WaitUntil = WaitUntilState.Commit });
        }
        catch (TimeoutException e)
        {
            string text;
            try
            {
                text = (await page.Locator("body").InnerTextAsync(new() { Timeout = 5_000 })).ReplaceLineEndings(" ");
            }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
            {
                text = "(its text couldn't be read)";
            }
            throw new TimeoutException($"Signing in to {url} didn't reach the dashboard in 60 s: the page is {page.Url}: {text}", e);
        }
        _signedIn = await context.StorageStateAsync();
        await context.CloseAsync();
    }

    /// <summary>
    /// A browser context of its own: not signed in, or with the tests' sign-in cookie alone, as an app published on another
    /// port of Gitberth's host gets it (none of the storage of Gitberth's own address, which holds the sign-in's key).
    /// </summary>
    public async Task<IBrowserContext> ContextAsync(bool cookieOnly)
    {
        if (!cookieOnly) return await _browser!.NewContextAsync();
        var state = System.Text.Json.Nodes.JsonNode.Parse(_signedIn!)!.AsObject();
        state["origins"] = new System.Text.Json.Nodes.JsonArray();
        return await _browser!.NewContextAsync(new() { StorageState = state.ToJsonString() });
    }

    /// <summary>A signed-in page at <paramref name="path"/>, collecting the browser's errors as it goes.</summary>
    public async Task<(IPage Page, List<string> Errors)> OpenAsync(string path, int width = 1440, int height = 1000)
    {
        var context = await _browser!.NewContextAsync(new()
        {
            StorageState = _signedIn,
            ViewportSize = new() { Width = width, Height = height },
            ColorScheme = ColorScheme.Dark,
        });
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        page.Console += (_, m) => { if (m.Type == "error") errors.Add("console: " + m.Text); };
        page.PageError += (_, e) => errors.Add("page: " + e);
        await page.GotoAsync(UiTarget.Url + path);
        return (page, errors);
    }

    /// <summary>
    /// What makes a page scroll sideways: the outermost elements that end past the screen's right edge (each with its
    /// classes, its right edge and the start of its words), leaving out what's inside a box that scrolls or clips on its
    /// own, and what's fixed to the screen (a drawer, a toast). Empty when nothing sticks out.
    /// </summary>
    public static Task<string> WiderThanTheScreenAsync(IPage page) => page.EvaluateAsync<string>("""
        () => {
          const w = document.documentElement.clientWidth;
          const clips = e => {
            if (getComputedStyle(e).position === 'fixed') return true;
            for (let a = e.parentElement; a && a !== document.body; a = a.parentElement) {
              const s = getComputedStyle(a);
              if (s.overflowX !== 'visible' || s.position === 'fixed') return true;
            }
            return false;
          };
          const out = [];
          for (const e of document.body.querySelectorAll('*')) {
            const r = e.getBoundingClientRect();
            if (r.width === 0 || r.right <= w + 1 || clips(e)) continue;
            const p = e.parentElement?.getBoundingClientRect();
            if (p && p.right > w + 1 && e.parentElement !== document.body) continue;
            const words = (e.innerText || '').trim().replace(/\s+/g, ' ').slice(0, 50);
            out.push(`<${e.tagName.toLowerCase()} class="${e.getAttribute('class') ?? ''}"> to ${Math.round(r.right)}px: "${words}"`);
          }
          return out.join('\n');
        }
        """);

    public async Task DisposeAsync()
    {
        if (_browser is not null) await _browser.DisposeAsync();
        _playwright?.Dispose();
    }
}

[CollectionDefinition(Name)]
public sealed class GitberthCollection : ICollectionFixture<GitberthBrowser>
{
    public const string Name = "A running Gitberth";
}
