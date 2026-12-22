using Gitberth.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests;

/// <summary>
/// A database on a file of its own (each context its own connection, so several can be open at once), whose opens wait for
/// one another while told to (<see cref="Expect"/>), or 300 ms: requests that arrive at the same moment, as a script sends
/// them, for the tests of what must hold then.
/// </summary>
internal sealed class TogetherDb : IDbContextFactory<GitberthDb>, IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"gitberth-together-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<GitberthDb> _options;
    private int _expected, _waiting;
    private TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TogetherDb()
    {
        _options = new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={_file};Pooling=False").Options;
        using var db = new GitberthDb(_options);
        db.Database.EnsureCreated();
    }

    /// <summary>The next <paramref name="n"/> opens wait until all of them are there (or 300 ms); 0 stops it.</summary>
    public void Expect(int n)
    {
        _waiting = 0;
        _all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _expected, n);
    }

    public GitberthDb CreateDbContext() => new(_options);

    public async Task<GitberthDb> CreateDbContextAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _expected) is var expected and > 0)
        {
            if (Interlocked.Increment(ref _waiting) >= expected) _all.TrySetResult();
            await Task.WhenAny(_all.Task, Task.Delay(300, ct));
        }
        return new GitberthDb(_options);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            File.Delete(_file);
        }
        catch (IOException)
        {
            // A leftover in the temp folder.
        }
    }
}
