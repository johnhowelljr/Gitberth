using System.Text.RegularExpressions;
using Gitberth.Data;
using Gitberth.Security;
using Gitberth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The admin password reset from the command line (docker exec gitberth dotnet Gitberth.dll --reset-admin-password): a
/// new password in the database file, printed once, which the running Gitberth takes in within seconds, signing every
/// browser out and ending lock-outs; or at its next start when it was stopped.
/// </summary>
public sealed partial class AdminPasswordResetTests : IDisposable
{
    private const string First = "first-password-1234";
    private readonly string _data = Directory.CreateTempSubdirectory("gb-reset-").FullName;
    private readonly GitberthOptions _options;
    private readonly SettingsService _settings;
    private DateTime _now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    public AdminPasswordResetTests()
    {
        _options = new GitberthOptions { DataDir = _data, InitialAdminPassword = First };
        var db = new PooledDbContextFactory<GitberthDb>(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={_options.DbPath};Pooling=False").Options);
        using (var context = db.CreateDbContext()) context.Database.EnsureCreated();
        _settings = new SettingsService(db, new SecretProtector(new EphemeralDataProtectionProvider()));
    }

    public void Dispose()
    {
        try { Directory.Delete(_data, true); } catch (IOException) { }
    }

    // Gitberth as it runs (a new one is Gitberth after a restart).
    private async Task<AdminAuthService> GitberthAsync(LoginThrottle? throttle = null)
    {
        var auth = new AdminAuthService(_settings, _options, throttle ?? new LoginThrottle(), NullLogger<AdminAuthService>.Instance) { Now = () => _now };
        await auth.EnsureAdminPasswordAsync();
        return auth;
    }

    private async Task<(int Code, string Out, string Error)> ResetAsync()
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await AdminAuthService.ResetAsync(_options, output, error);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task A_reset_prints_a_new_password_that_the_running_Gitberth_takes_in_within_seconds()
    {
        var throttle = new LoginThrottle();
        var gitberth = await GitberthAsync(throttle);
        var signedIn = await gitberth.PrincipalAsync();
        for (var i = 0; i < 5; i++) throttle.Fail("10.1.1.20");
        Assert.True(throttle.IsLocked("10.1.1.20"));
        await File.WriteAllTextAsync(Path.Combine(_data, AdminAuthService.InitialPasswordFile), "made-at-first-start\n");

        var (code, said, error) = await ResetAsync();

        Assert.Equal((0, ""), (code, error));
        var password = Printed().Match(said).Groups[1].Value;
        Assert.True(password.Length >= 20, said);
        Assert.Contains("change it on your account page", said);
        Assert.False(File.Exists(Path.Combine(_data, AdminAuthService.InitialPasswordFile)));
        Assert.True(File.Exists(Path.Combine(_data, AdminAuthService.ResetMarkFile)));

        // A moment later the running Gitberth has seen it: the old sign-in is out, the new password works, the old doesn't,
        // and the lock-out is over.
        _now += AdminAuthService.ResetLook;
        Assert.False(await gitberth.IsCurrentAsync(signedIn));
        Assert.False(File.Exists(Path.Combine(_data, AdminAuthService.ResetMarkFile)));
        Assert.False(throttle.IsLocked("10.1.1.20"));
        Assert.True((await gitberth.ValidateAsync("admin", password, "10.1.1.20")).Ok);
        Assert.False((await gitberth.ValidateAsync("admin", First, "10.1.1.21")).Ok);
        Assert.True(await gitberth.IsCurrentAsync(await gitberth.PrincipalAsync()));
    }

    [Fact]
    public async Task Gitberth_looks_for_a_reset_at_most_every_few_seconds()
    {
        var gitberth = await GitberthAsync();
        var signedIn = await gitberth.PrincipalAsync();
        Assert.True(await gitberth.IsCurrentAsync(signedIn));

        await ResetAsync();

        // Checking a request stays cheap: within the moment, the stamp it keeps still counts.
        _now += AdminAuthService.ResetLook / 2;
        Assert.True(await gitberth.IsCurrentAsync(signedIn));
        _now += AdminAuthService.ResetLook / 2;
        Assert.False(await gitberth.IsCurrentAsync(signedIn));
    }

    [Fact]
    public async Task A_reset_made_while_Gitberth_was_stopped_counts_from_its_start()
    {
        var before = await GitberthAsync();
        var signedIn = await before.PrincipalAsync();

        var (_, said, _) = await ResetAsync();
        var password = Printed().Match(said).Groups[1].Value;

        var after = await GitberthAsync();
        Assert.False(File.Exists(Path.Combine(_data, AdminAuthService.ResetMarkFile)));
        Assert.False(await after.IsCurrentAsync(signedIn));
        Assert.True((await after.ValidateAsync("admin", password, "10.1.1.20")).Ok);
    }

    [Fact]
    public async Task Without_Gitberths_database_it_says_where_to_run_it()
    {
        var elsewhere = new GitberthOptions { DataDir = Path.Combine(_data, "nothing-here") };

        var output = new StringWriter();
        var error = new StringWriter();
        var code = await AdminAuthService.ResetAsync(elsewhere, output, error);

        Assert.Equal(1, code);
        Assert.Equal("", output.ToString());
        Assert.StartsWith($"There's no Gitberth database at {elsewhere.DbPath}. Run this in Gitberth's container: docker exec gitberth dotnet Gitberth.dll --reset-password [user]", error.ToString());
    }

    [GeneratedRegex(@"admin's password is now: (\S+)")]
    private static partial Regex Printed();
}
