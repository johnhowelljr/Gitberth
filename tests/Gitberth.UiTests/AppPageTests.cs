using Microsoft.Playwright;

namespace Gitberth.UiTests;

/// <summary>
/// The one App page, the same for every source: the hero, the tabs, the redirects from the old pages, the settings
/// editor with its apply bar, and the dashboard. It only looks: an edit is discarded, and the change dialog is cancelled.
/// (The Network tab's own tests are D2's.)
/// </summary>
[Collection(GitberthCollection.Name)]
public sealed class AppPageTests(GitberthBrowser gitberth)
{
    private static readonly LocatorWaitForOptions Slow = new() { Timeout = 60_000 };

    // The tabs every app has, whatever its source; a Git app adds its Previews after Network, and an app that isn't
    // Gitberth's own or its tunnel its Terminal and Files after Logs.
    private static string[] TabsOf(bool git, bool workbench, bool analytics) =>
        ["Overview", "Environment", "Network", .. git ? ["Environments", "Previews"] : Array.Empty<string>(), "Settings", "Logs",
         .. analytics ? ["Analytics"] : Array.Empty<string>(), .. workbench ? ["Terminal", "Files"] : Array.Empty<string>(), "Activity"];

    // A sample that runs: the first Node.js one the list shows.
    private async Task<string> SampleAsync()
    {
        var (page, _) = await gitberth.OpenAsync("/apps?q=sample-node");
        var link = page.Locator(".gb-arow:not(.gb-arow-head) a.gb-arow-title").First;
        await link.WaitForAsync(Slow);
        var href = (await link.GetAttributeAsync("href"))!;
        await page.Context.CloseAsync();
        return Uri.UnescapeDataString(href.TrimStart('/')["apps/".Length..]);
    }

    [UiFact]
    public async Task The_dashboard_has_its_figures_and_the_pinned_apps()
    {
        var (page, errors) = await gitberth.OpenAsync("/");
        await page.Locator(".gb-kpis2 .gb-hs").First.WaitForAsync(Slow);
        var figures = (await page.Locator(".gb-kpis2 .gb-hs-k").AllInnerTextsAsync()).Select(t => t.Trim()).ToList();
        Assert.Equal(["Apps", "Needs attention", "Deploys", "Updates"], figures);
        var pinned = page.Locator("section", new() { Has = page.Locator(".gb-card-title", new() { HasTextString = "Pinned" }) });
        await pinned.Locator(".gb-arow").First.WaitForAsync(Slow);
        var names = (await pinned.Locator(".gb-arow-title").AllInnerTextsAsync()).Select(t => t.Trim()).ToList();
        Assert.Contains("kanban", names);
        Assert.Contains("orb", names);
        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth + 1"));
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task A_pinned_apps_address_stays_in_reach_with_the_pointer_on_its_row()
    {
        var (page, errors) = await gitberth.OpenAsync("/");
        var pinned = page.Locator("section", new() { Has = page.Locator(".gb-card-title", new() { HasTextString = "Pinned" }) });
        var row = pinned.Locator(".gb-arow", new() { Has = page.Locator("a.gb-addrv") }).First;
        await row.WaitForAsync(Slow);

        // The pointer on the row brings its buttons up, beside its address and never over it.
        await row.Locator(".gb-arow-name").HoverAsync();
        var bar = row.Locator(".gb-hoverbar");
        await bar.WaitForAsync();
        var buttons = (await bar.BoundingBoxAsync())!;
        var address = (await row.Locator(".gb-c-addr").BoundingBoxAsync())!;
        Assert.True(buttons.X + buttons.Width <= address.X || address.X + address.Width <= buttons.X,
            $"The row's buttons ({buttons.X:0}-{buttons.X + buttons.Width:0}) cover its address ({address.X:0}-{address.X + address.Width:0}).");

        // So the open button beside the address opens the app in a new window, the pointer still on the row.
        var popup = await page.RunAndWaitForPopupAsync(() => row.Locator("a.gb-addrv .gb-i").ClickAsync());
        await popup.CloseAsync();
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task The_dashboard_fits_a_phone()
    {
        var (page, errors) = await gitberth.OpenAsync("/", width: 390, height: 844);
        await page.Locator(".gb-kpis2 .gb-hs").First.WaitForAsync(Slow);
        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth + 1"), "The dashboard scrolls sideways at 390px.");
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task Every_kind_of_app_has_the_same_tabs_and_each_opens()
    {
        // Every app has its Analytics tab but Gitberth's own containers: the tunnel carries every domain and has none.
        foreach (var (key, git, workbench, analytics) in new[] { ("gb-orb", true, true, true), ("postgres", false, true, true), (await SampleAsync(), false, true, true), ("cloudflare-tunnel", false, false, false) })
        {
            var (page, errors) = await gitberth.OpenAsync($"/apps/{key}");
            await page.Locator(".gb-hero h1").WaitForAsync(Slow);
            var tabs = (await page.Locator(".gb-tabbar .gb-tabbar-item").AllInnerTextsAsync()).Select(t => t.Trim().Split('\n')[0].Trim()).ToList();
            var expected = TabsOf(git, workbench, analytics);
            Assert.Equal(expected, tabs);
            foreach (var tab in expected.Skip(1))
            {
                // By its whole name: Environment's text is in Environments' too.
                await page.Locator(".gb-tabbar").GetByRole(AriaRole.Link, new() { Name = tab, Exact = true }).ClickAsync();
                await page.WaitForURLAsync(u => u.EndsWith("/" + tab.ToLowerInvariant(), StringComparison.Ordinal), new() { Timeout = 30_000 });
                Assert.Equal("page", await page.Locator(".gb-tabbar .gb-tabbar-item.on").GetAttributeAsync("aria-current"));
            }
            Assert.Empty(errors);
            await page.Context.CloseAsync();
        }
    }

    [UiFact]
    public async Task The_hero_is_the_same_for_every_source()
    {
        foreach (var (key, source) in new[] { ("gb-kanban", "Git"), ("postgres", "Existing") })
        {
            var (page, errors) = await gitberth.OpenAsync($"/apps/{key}");
            var hero = page.Locator(".gb-hero");
            await hero.WaitForAsync(Slow);
            Assert.Equal(1, await hero.Locator(".gb-logo--xl").CountAsync());
            Assert.Equal(1, await hero.Locator(".gb-st--hero").CountAsync());
            Assert.Contains(source, await hero.Locator(".gb-src").InnerTextAsync());
            Assert.Equal(6, await hero.Locator(".gb-hero-stat").CountAsync());
            // One primary action: Open for a web app, Connect for a database.
            Assert.Equal(1, await hero.Locator(".gb-hero-actions .gb-btn--primary").CountAsync());
            Assert.Empty(errors);
            await page.Context.CloseAsync();
        }
        var (pg, _) = await gitberth.OpenAsync("/apps/postgres");
        await pg.Locator(".gb-hero").WaitForAsync(Slow);
        Assert.Contains("Connect", await pg.Locator(".gb-hero-actions .gb-btn--primary").InnerTextAsync());
    }

    [UiFact]
    public async Task The_old_pages_redirect()
    {
        foreach (var (from, to) in new[] { ("/containers", "/apps"), ("/containers/postgres", "/apps/postgres"), ("/containers/postgres/network", "/apps/postgres/network") })
        {
            var (page, errors) = await gitberth.OpenAsync(from);
            await page.WaitForURLAsync(u => new Uri(u).AbsolutePath == to, new() { Timeout = 30_000 });
            Assert.Empty(errors);
            await page.Context.CloseAsync();
        }
        // A Git app's old numeric link goes to its container's name, and the old tab names to the new ones.
        var (app, appErrors) = await gitberth.OpenAsync("/apps/1/deployments");
        await app.WaitForURLAsync(u => u.Contains("/apps/gb-", StringComparison.Ordinal) && u.EndsWith("/activity", StringComparison.Ordinal), new() { Timeout = 30_000 });
        Assert.Empty(appErrors);
    }

    [UiFact]
    public async Task A_samples_settings_are_editable_and_the_apply_bar_says_what_applying_does()
    {
        var key = await SampleAsync();
        var (page, errors) = await gitberth.OpenAsync($"/apps/{key}/settings");
        var memory = page.Locator("input[aria-label='Memory limit']");
        await memory.WaitForAsync(Slow);
        Assert.True(await page.Locator("#set-cmd").IsEditableAsync());
        Assert.True(await memory.IsEditableAsync());
        // Its limit as it runs, in the unit beside it (empty when it has none), which Discard puts back. The change is to
        // 512 MiB (768 when it's that already), which any host has room for: a number is read in the unit shown.
        var limit = await memory.InputValueAsync();
        var unit = memory.Locator("xpath=following-sibling::select[@aria-label='Unit']");
        var unitBefore = await unit.InputValueAsync();
        await unit.SelectOptionAsync("MiB");
        await memory.FillAsync(unitBefore == "MiB" && limit == "512" ? "768" : "512");
        var bar = page.Locator(".gb-applybar:not(.gb-card-foot)");
        await bar.WaitForAsync(Slow);
        Assert.Contains("1 unsaved change", await bar.Locator(".gb-applybar-title").InnerTextAsync());
        // The consequence line comes from the plan.
        await page.WaitForFunctionAsync("() => (document.querySelector('.gb-applybar-sub')?.innerText ?? '').length > 5", null, new() { Timeout = 30_000 });
        Assert.Contains("Changed", await page.Locator("#sec-resources").InnerTextAsync());
        Assert.Equal(1, await page.Locator(".gb-toc a .gb-dot").CountAsync());

        // Review and apply opens the change dialog with its lines; cancelling changes nothing.
        await bar.Locator(".gb-btn--primary").ClickAsync();
        var dialog = page.Locator(".mud-dialog");
        await dialog.WaitForAsync(Slow);
        Assert.Contains("Memory", await dialog.InnerTextAsync(), StringComparison.OrdinalIgnoreCase);
        await page.Keyboard.PressAsync("Escape");
        await dialog.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 10_000 });

        await bar.Locator("button", new() { HasTextString = "Discard" }).ClickAsync();
        await bar.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 10_000 });
        Assert.Equal(limit, await memory.InputValueAsync());
        Assert.Equal(unitBefore, await unit.InputValueAsync());
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task Gitberths_own_settings_are_read_only_with_the_compose_note()
    {
        var (page, errors) = await gitberth.OpenAsync("/apps/gitberth/settings");
        var note = page.Locator(".gb-secs > .gb-ro-note");
        await note.WaitForAsync(Slow);
        // Gitberth runs under Docker Compose: the note names the file its settings are in.
        Assert.Matches(@"Its ports are set in \S*compose\S*\.ya?ml", await note.InnerTextAsync());
        Assert.False(await page.Locator("#set-cmd").IsEditableAsync());
        Assert.False(await page.Locator("#set-image").IsEditableAsync());
        // It can't be removed from here.
        Assert.Equal(0, await page.Locator("#sec-remove").CountAsync());
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task Long_variable_names_never_overlap_their_values()
    {
        foreach (var width in new[] { 1440, 390 })
        {
            var (page, errors) = await gitberth.OpenAsync("/apps/gb-kanban/environment", width);
            await page.Locator(".gb-envrow:not(.gb-envrow--head)").First.WaitForAsync(Slow);
            var overlaps = await page.EvaluateAsync<int>("""
                () => [...document.querySelectorAll('.gb-envrow')].filter(r => {
                  const k = r.querySelector('.gb-envkey'), v = r.querySelector('.gb-envval');
                  if (!k || !v) return false;
                  const a = k.getBoundingClientRect(), b = v.getBoundingClientRect();
                  return a.right > b.left + 1 && a.bottom > b.top + 1 && b.bottom > a.top + 1;
                }).length
                """);
            Assert.Equal(0, overlaps);
            Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth + 1"), $"The Environment tab scrolls sideways at {width}px.");
            Assert.Empty(errors);
            await page.Context.CloseAsync();
        }
    }

    [UiFact]
    public async Task A_variable_has_a_secret_switch_and_a_url_password_is_always_secret()
    {
        var key = await SampleAsync();
        var (page, errors) = await gitberth.OpenAsync($"/apps/{key}/environment");
        await page.Locator(".gb-envtbl").WaitForAsync(Slow);
        await page.Locator("button", new() { HasTextString = "Add variable" }).ClickAsync();
        var row = page.Locator(".gb-envrow--new").Last;
        await row.Locator("input[aria-label='Variable name']").FillAsync("GBTEST_PLAIN");
        await row.Locator("input[aria-label='Value of GBTEST_PLAIN']").FillAsync("hello");

        // A plain value: the switch is off, and turning it on masks it and marks it Secret. A click goes to the server and
        // back before the page shows it, so each check waits for it.
        var toggle = row.Locator("button.gb-secretbtn");
        var value = row.Locator("input[aria-label='Value of GBTEST_PLAIN']");
        Assert.Equal("false", await toggle.GetAttributeAsync("aria-pressed"));
        await toggle.ClickAsync();
        await Assertions.Expect(toggle).ToHaveAttributeAsync("aria-pressed", "true");
        await Assertions.Expect(value).ToHaveAttributeAsync("type", "password");

        // A URL with a password in it is secret whatever the switch says: it's on, and can't be turned off.
        await toggle.ClickAsync();
        await Assertions.Expect(toggle).ToHaveAttributeAsync("aria-pressed", "false");
        await value.FillAsync("postgres://app:pw@db/app");
        await Assertions.Expect(toggle).ToHaveAttributeAsync("aria-pressed", "true");
        await Assertions.Expect(toggle).ToBeDisabledAsync();

        var bar = page.Locator(".gb-applybar:not(.gb-card-foot)");
        await bar.Locator("button", new() { HasTextString = "Discard" }).ClickAsync();
        await bar.WaitForAsync(new() { State = WaitForSelectorState.Detached, Timeout = 10_000 });
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task The_tabs_fit_a_phone_without_scrolling()
    {
        var (page, errors) = await gitberth.OpenAsync("/apps/postgres", width: 390, height: 844);
        var bar = page.Locator(".gb-tabbar");
        await bar.WaitForAsync(Slow);
        Assert.True(await bar.EvaluateAsync<bool>("b => b.scrollWidth <= b.clientWidth + 1"), "The tab bar scrolls at 390px.");
        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth + 1"),
            "The page scrolls sideways at 390px:\n" + await GitberthBrowser.WiderThanTheScreenAsync(page));
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task On_a_phone_a_cards_choices_sit_under_its_title_and_nothing_covers_one()
    {
        // A Git app's Activity filters (Deploys among them) and its Overview's Resources time ranges: the card's title, its
        // info button and its count used to run under them on a phone.
        foreach (var path in new[] { "/apps/gb-orb/activity", "/apps/gb-orb" })
        {
            var (page, errors) = await gitberth.OpenAsync(path, width: 390, height: 844);
            var seg = page.Locator(".gb-card-head > .gb-card-actions > .gb-seg").First;
            await seg.WaitForAsync(Slow);
            var problems = await seg.EvaluateAsync<string[]>("""
                seg => {
                  const head = seg.closest('.gb-card-head'), card = head.closest('.gb-card');
                  const box = e => e.getBoundingClientRect();
                  const meets = (a, b) => a.left < b.right - 1 && b.left < a.right - 1 && a.top < b.bottom - 1 && b.top < a.bottom - 1;
                  const s = box(seg), c = box(card), out = [];
                  if (s.left < c.left - 1 || s.right > c.right + 1) out.push(`the choices run outside the card (${s.left}-${s.right} of ${c.left}-${c.right})`);
                  for (const e of [head.querySelector('.gb-card-title'), ...head.querySelectorAll('.gb-card-title *')])
                    if (meets(box(e), s)) out.push(`${e.getAttribute('class') || e.tagName} lies over the choices`);
                  return out;
                }
                """);
            Assert.True(problems.Length == 0, $"{path} at 390px: {string.Join("; ", problems)}");
            if (path.EndsWith("/activity", StringComparison.Ordinal))
            {
                // A click lands on Deploys itself (Playwright won't click a button something else covers).
                var deploys = seg.Locator(".gb-seg-btn", new() { HasTextString = "Deploys" });
                await deploys.ClickAsync();
                await Assertions.Expect(deploys).ToHaveAttributeAsync("aria-checked", "true");
            }
            Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth + 1"),
                $"{path} scrolls sideways at 390px:\n" + await GitberthBrowser.WiderThanTheScreenAsync(page));
            Assert.Empty(errors);
            await page.Context.CloseAsync();
        }
    }

    [UiFact]
    public async Task On_the_narrowest_phone_with_the_longest_name_on_More_the_tabs_give_way_and_the_page_stays_put()
    {
        var (page, errors) = await gitberth.OpenAsync("/apps/postgres/activity", width: 320, height: 640);
        var more = page.Locator(".gb-tabbar-more > summary");
        await Assertions.Expect(more).ToHaveTextAsync("Activity", new() { Timeout = 60_000 });
        Assert.True(await page.Locator(".gb-tabbar").EvaluateAsync<bool>("b => b.scrollWidth <= b.clientWidth + 1"), "The tab bar scrolls at 320px.");
        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth + 1"),
            "The page scrolls sideways at 320px:\n" + await GitberthBrowser.WiderThanTheScreenAsync(page));
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task On_a_phone_the_tabs_that_dont_fit_are_in_the_More_menu_which_closes_as_a_menu_does()
    {
        var (page, errors) = await gitberth.OpenAsync("/apps/postgres", width: 390, height: 844);
        var bar = page.Locator(".gb-tabbar");
        var more = bar.Locator(".gb-tabbar-more > summary");
        await more.WaitForAsync(Slow);
        // The bar shows the first tabs and More: the rest are in its menu, closed.
        Assert.Equal("More", (await more.InnerTextAsync()).Trim());
        await Assertions.Expect(bar.Locator(".gb-tabbar-item", new() { HasTextString = "Overview" })).ToBeVisibleAsync();
        await Assertions.Expect(bar.Locator(".gb-tabbar-item", new() { HasTextString = "Activity" })).ToBeHiddenAsync();
        var menu = bar.Locator(".gb-tabbar-menu");
        await Assertions.Expect(menu).ToBeHiddenAsync();

        // Opened, it lists them; a tap outside closes it, and so does Escape, which gives the focus back to its button.
        await more.ClickAsync();
        await Assertions.Expect(menu).ToBeVisibleAsync();
        Assert.Contains("Activity", (await menu.Locator(".gb-tabbar-menu-item").AllInnerTextsAsync()).Select(t => t.Trim()));
        await page.Locator(".gb-hero").ClickAsync(new() { Position = new() { X = 10, Y = 10 } });
        await Assertions.Expect(menu).ToBeHiddenAsync();
        await more.ClickAsync();
        await Assertions.Expect(menu).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(menu).ToBeHiddenAsync();
        await Assertions.Expect(more).ToBeFocusedAsync();

        // One of them chosen: its page opens, the menu is gone, and More reads the tab's name, underlined as the page's.
        await more.ClickAsync();
        await menu.Locator(".gb-tabbar-menu-item", new() { HasTextString = "Activity" }).ClickAsync();
        await page.WaitForURLAsync("**/apps/postgres/activity");
        await Assertions.Expect(more).ToHaveTextAsync("Activity");
        await Assertions.Expect(more).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bon\b"));
        await Assertions.Expect(bar.Locator(".gb-tabbar-menu")).ToBeHiddenAsync();
        Assert.True(await bar.EvaluateAsync<bool>("b => b.scrollWidth <= b.clientWidth + 1"), "The tab bar scrolls at 390px.");
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task On_a_wide_screen_every_tab_is_in_the_bar_and_there_is_no_More()
    {
        var (page, errors) = await gitberth.OpenAsync("/apps/postgres");
        var bar = page.Locator(".gb-tabbar");
        await bar.Locator(".gb-tabbar-item").First.WaitForAsync(Slow);
        await Assertions.Expect(bar.Locator(".gb-tabbar-item", new() { HasTextString = "Activity" })).ToBeVisibleAsync();
        await Assertions.Expect(bar.Locator(".gb-tabbar-more")).ToBeHiddenAsync();
        Assert.Empty(errors);
    }

    [UiFact]
    public async Task A_deploy_page_links_back_to_the_app_by_its_name()
    {
        var (page, errors) = await gitberth.OpenAsync("/apps/gb-kanban/activity");
        var log = page.Locator("a[href*='/deployments/']").First;
        await log.WaitForAsync(Slow);
        await log.ClickAsync();
        await page.Locator(".gb-phead").WaitForAsync(Slow);
        Assert.Equal("apps/gb-kanban", (await page.Locator(".gb-crumbs a").Nth(1).GetAttributeAsync("href"))?.TrimStart('/'));
        Assert.Empty(errors);
    }
}
