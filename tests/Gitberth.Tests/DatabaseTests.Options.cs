using Gitberth.Data;
using Gitberth.Databases;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests;

/// <summary>
/// A database made with connection options (Move in: what an app's own URL asked of its connection, fixed for a server here):
/// they're in its connection string wherever Gitberth gives it (each deploy's value, Copy connection string, a preview's own
/// copy of it), and go with it.
/// </summary>
public sealed partial class DatabaseServiceTests
{
    [Fact]
    public async Task A_database_made_with_options_gives_them_in_its_connection_string_everywhere_and_they_go_with_it()
    {
        var done = await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Postgres, "DATABASE_URL", Options: "connect_timeout=15&sslmode=disable"));
        Assert.True(done.Ok, done.Message);
        var row = Assert.Single(await RowsAsync());
        var password = _protector.Unprotect(row.ProtectedPassword);
        var url = $"postgres://shop:{password}@postgres:5432/shop?connect_timeout=15&sslmode=disable";

        // The one value of DATABASE_URL: what each deploy sets, and what Copy connection string gives.
        Assert.Equal(url, Assert.Single(await _service.ValuesAsync(_shopId)).Value);
        Assert.Equal(url, await _service.ConnectionStringAsync(_shopId, row.Id));
        // A preview's own copy of it takes them along.
        var previewId = await AddAppAsync(new AppDefinition { Name = "Shop · PR #3", Slug = "shop-pr-3", ParentAppId = _shopId, Owner = "acme", Repo = "shop" });
        var preview = Assert.Single(await _service.ForPreviewAsync(await AppAsync(previewId), await AppAsync(_shopId), new Dictionary<string, string>(), new HashSet<string>(), new Log()));
        Assert.EndsWith("@postgres:5432/shop_pr_3?connect_timeout=15&sslmode=disable", preview.Value, StringComparison.Ordinal);

        // One added on the Databases section has none, and a Redis takes none.
        Assert.True((await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Postgres, "OTHER_DATABASE_URL"))).Ok);
        Assert.DoesNotContain("?", (await _service.ValuesAsync(_shopId)).Single(v => v.Key == "OTHER_DATABASE_URL").Value, StringComparison.Ordinal);
        Assert.True((await _service.AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Redis, "REDIS_URL", Options: "sslmode=disable"))).Ok);
        Assert.DoesNotContain("?", (await _service.ValuesAsync(_shopId)).Single(v => v.Key == "REDIS_URL").Value, StringComparison.Ordinal);

        // Removed: its options go with it.
        Assert.True((await _service.RemoveAsync(_shopId, row.Id, deleteData: true)).Ok);
        await using var db = _db.CreateDbContext();
        Assert.DoesNotContain(await db.Settings.AsNoTracking().Select(s => s.Key).ToListAsync(), k => k.StartsWith("databases.options.", StringComparison.Ordinal));
    }
}
