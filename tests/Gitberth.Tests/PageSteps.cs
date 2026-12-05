using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace Gitberth.Tests;

/// <summary>
/// The steps the component tests share: a dialog opened as a page opens it, a question answered, a MudBlazor select or
/// menu picked from, and the database made to fail the way a full disk or a lost table does.
/// </summary>
internal static class PageSteps
{
    /// <summary>How long a look waits for the page: a full run is busy, and a passing test never waits it out.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    /// <summary>A dialog shown the way a page shows it (MudBlazor's dialog service), in <see cref="PageRig.Layer"/>.</summary>
    public static async Task<IDialogReference> ShowDialogAsync<T>(PageRig page, DialogParameters<T> parameters, DialogOptions? options = null) where T : IComponent
    {
        _ = page.Snackbar;
        var layer = page.Layer;
        var dialogs = page.Services.GetRequiredService<IDialogService>();
        IDialogReference? shown = null;
        await layer.InvokeAsync(async () => shown = await dialogs.ShowAsync<T>(null, parameters, options ?? new DialogOptions()));
        layer.WaitForAssertion(() => Assert.NotEmpty(layer.FindAll(".mud-dialog")), Wait);
        return shown!;
    }

    /// <summary>A click that asks first (a MudBlazor message box or dialog): the question shows, it's answered, and the click finishes.</summary>
    public static Task AnswerAsync(PageRig page, IElement button, string question, string answer) => AnsweredAsync(page, button.PressAsync(), question, answer);

    /// <summary>As <see cref="AnswerAsync(PageRig, IElement, string, string)"/>, the button found as it's clicked (<see cref="PageRig.PressAsync(Func{IElement})"/>).</summary>
    public static Task AnswerAsync(PageRig page, Func<IElement> button, string question, string answer) => AnsweredAsync(page, page.PressAsync(button), question, answer);

    // The answer, too, is found as it's clicked (PageRig.PressAsync).
    private static async Task AnsweredAsync(PageRig page, Task click, string question, string answer)
    {
        page.Layer.WaitForAssertion(() => Assert.Contains(question, PageRig.Text(page.Layer.Find(".mud-dialog"))), Wait);
        await page.PressAsync(() => PageRig.Button(page.Layer, answer));
        await click.WaitAsync(Wait);
        page.Layer.WaitForAssertion(() => Assert.Empty(page.Layer.FindAll(".mud-dialog")), Wait);
    }

    /// <summary>The open dialog's button whose text is <paramref name="text"/>.</summary>
    public static IElement DialogButton(PageRig page, string text) => PageRig.Button(page.Layer.Find(".mud-dialog"), text);

    /// <summary>A MudBlazor select (by its label) opened, and the option with this text picked.</summary>
    public static async Task SelectAsync(PageRig page, IElement within, string label, string option)
    {
        var select = within.QuerySelectorAll(".mud-select").First(s => PageRig.Text(s).Contains(label, StringComparison.Ordinal));
        await select.QuerySelector(".mud-input-control")!.MouseDownAsync(new MouseEventArgs());
        page.Layer.WaitForAssertion(() => Assert.Contains(page.Layer.FindAll(".mud-popover-open .mud-list-item"), i => PageRig.Text(i) == option), Wait);
        await page.Layer.FindAll(".mud-popover-open .mud-list-item").First(i => PageRig.Text(i) == option).ClickAsync(new MouseEventArgs());
    }

    /// <summary>A MudBlazor menu (its button) opened, its items read, and the one with this text picked.</summary>
    public static async Task<IReadOnlyList<string>> PickAsync(PageRig page, IElement menuButton, string item)
    {
        await menuButton.ClickAsync(new MouseEventArgs());
        return await PickedAsync(page, item);
    }

    /// <summary>As <see cref="PickAsync(PageRig, IElement, string)"/>, the menu's button found as it's clicked (<see cref="PageRig.PressAsync(Func{IElement})"/>).</summary>
    public static async Task<IReadOnlyList<string>> PickAsync(PageRig page, Func<IElement> menuButton, string item)
    {
        await page.Renderer.Dispatcher.InvokeAsync(() => menuButton().ClickAsync(new MouseEventArgs()));
        return await PickedAsync(page, item);
    }

    // The item, too, is found as it's clicked: the menu's page may render again meanwhile (its own refresh), and the menu with it.
    private static async Task<IReadOnlyList<string>> PickedAsync(PageRig page, string item)
    {
        page.Layer.WaitForAssertion(() => Assert.Contains(page.Layer.FindAll(".mud-popover-open .mud-menu-item"), i => PageRig.Text(i) == item), Wait);
        var items = page.Layer.FindAll(".mud-popover-open .mud-menu-item").Select(PageRig.Text).ToList();
        await page.Renderer.Dispatcher.InvokeAsync(() =>
            page.Layer.FindAll(".mud-popover-open .mud-menu-item").First(i => PageRig.Text(i) == item).ClickAsync(new MouseEventArgs()));
        return items;
    }

    public static async Task SqlAsync(PageRig page, string sql)
    {
        await using var db = page.Rig.Db.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    /// <summary>The database refuses every change to the table from now on, as a full disk would; it reads as before.</summary>
    public static Task RefuseWritesAsync(PageRig page, string table) => SqlAsync(page,
        string.Join('\n', new[] { "INSERT", "UPDATE", "DELETE" }.Select(on =>
            $"CREATE TRIGGER \"refuse_{on}_{table}\" BEFORE {on} ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END;")));

    /// <summary>The table takes changes again.</summary>
    public static Task AllowWritesAsync(PageRig page, string table) => SqlAsync(page,
        string.Join('\n', new[] { "INSERT", "UPDATE", "DELETE" }.Select(on => $"DROP TRIGGER \"refuse_{on}_{table}\";")));

    /// <summary>The table is gone: every read and change of it fails.</summary>
    public static Task LoseAsync(PageRig page, string table) => SqlAsync(page, $"PRAGMA foreign_keys=OFF; ALTER TABLE \"{table}\" RENAME TO \"{table}Gone\";");

    /// <summary>The table is back.</summary>
    public static Task FindAsync(PageRig page, string table) => SqlAsync(page, $"PRAGMA foreign_keys=OFF; ALTER TABLE \"{table}Gone\" RENAME TO \"{table}\";");

    /// <summary>What happens without a render (a snackbar from a timer, a JS call after a delay): asked again until it holds.</summary>
    public static void Eventually(Action holds)
    {
        var until = DateTime.UtcNow + Wait;
        while (true)
        {
            try
            {
                holds();
                return;
            }
            catch (Exception) when (DateTime.UtcNow < until)
            {
                Thread.Sleep(50);
            }
        }
    }
}
