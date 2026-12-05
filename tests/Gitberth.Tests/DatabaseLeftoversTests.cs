using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Git;
using Gitberth.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// What a database's variable replaces, said in words, and asked when the repo's variables or the app's own environment
/// can't be read: it then replaces nothing that's known, and the Databases section still answers.
/// </summary>
public sealed class DatabaseLeftoversTests
{
    [Fact]
    public void What_a_variable_replaces_is_said_in_words()
    {
        Assert.Equal("It replaces the DATABASE_URL set on the Environment tab and the repo's GitLab variable.",
            new VariableReplaces(true, true, "GitLab").Text("DATABASE_URL"));
        Assert.Equal("It replaces the DATABASE_URL set on the Environment tab.", new VariableReplaces(true, false).Text("DATABASE_URL"));
        Assert.Equal("", VariableReplaces.Nothing.Text("DATABASE_URL"));
        Assert.False(VariableReplaces.Nothing.Any);
    }

    [Fact]
    public async Task A_variable_whose_repo_or_container_cant_be_read_replaces_nothing_known()
    {
        using var rig = new AppsRig();
        var registryApp = await rig.AddAsync(new AppDefinition { Name = "cache", Slug = "cache", Source = AppSource.Registry, Container = "gb-cache" });
        // The repo's variables come from GitHub, which can't be reached here; the app's settings can't be loaded either.
        var databases = new DatabaseService(rig.Db, rig.Cli, rig.Protector,
            new DatabaseServers(rig.Cli, rig.Settings, rig.Options, NullLogger<DatabaseServers>.Instance), rig.Options, NullLogger<DatabaseService>.Instance,
            settings: new Lazy<AppSettingsService>(() => throw new InvalidOperationException("The settings can't be read now.")),
            repoVariables: new RepoVariables(new GitHubApi(rig.Http), rig.Settings));

        Assert.False((await databases.ReplacesAsync(rig.OrbId, "DATABASE_URL")).Any);
        Assert.False((await databases.ReplacesAsync(registryApp, "DATABASE_URL")).Any);
    }
}
