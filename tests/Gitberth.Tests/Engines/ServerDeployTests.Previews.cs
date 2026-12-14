using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Deploy;
using Gitberth.Engines;
using Gitberth.Network;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Tests.Engines;

/// <summary>
/// A preview of an app on a server, deployed (M6c): an app of its own on the same server, deployed as its parent is (its
/// image gets the agent and is shipped), in a container of its own with its own card, agent key, address and volumes; its
/// parent's running container is never touched. Its databases follow its parent's Previews settings: one of its own on the
/// server for each of the parent's, empty; none; or a copy of production's, made once through the two Postgres containers' agents
/// (M6d2). A preview made for another place than its parent's isn't deployed.
/// </summary>
public sealed partial class ServerDeployTests
{
    // The preview of the branch feature, as the watcher makes it on its parent's server (PreviewService.CreateAsync).
    private async Task<int> PreviewAsync(string? engineId = "pve-1")
    {
        await using var db = _db.CreateDbContext();
        var preview = new AppDefinition
        {
            Name = "Shop · feature", Slug = "shop-feature", Owner = "acme", Repo = "shop", Branch = "feature", ParentAppId = _appId, EngineId = engineId,
            DesiredState = DesiredState.Running,
        };
        db.Apps.Add(preview);
        await db.SaveChangesAsync();
        db.Previews.Add(new PreviewInfo { AppId = preview.Id, ParentAppId = _appId, Kind = PreviewKind.Branch, Branch = "feature", Ref = "refs/heads/feature", HeadSha = new string('a', 40) });
        await db.SaveChangesAsync();
        _home.Images["gitberth/shop-feature:1"] = HomeDocker.Image("sha256:" + new string('3', 64));
        return preview.Id;
    }

    private async Task<(Deployment Deployment, string Log)> DeployPreviewAsync(int previewId)
    {
        int id;
        await using (var db = _db.CreateDbContext())
        {
            var dep = new Deployment { AppId = previewId, Trigger = DeployTrigger.Manual, ImageTag = "gitberth/shop-feature:1" };
            db.Deployments.Add(dep);
            await db.SaveChangesAsync();
            id = dep.Id;
        }
        await _pipeline.RunAsync(new DeployRequest(previewId, id, Build: false, Image: "gitberth/shop-feature:1"), CancellationToken.None);
        await using var after = _db.CreateDbContext();
        var log = DeployPaths.LogFile(_options, id);
        return (await after.Deployments.SingleAsync(d => d.Id == id), File.Exists(log) ? await File.ReadAllTextAsync(log) : "");
    }

    private async Task<AppDefinition> RowAsync(int id)
    {
        await using var db = _db.CreateDbContext();
        return await db.Apps.AsNoTracking().Include(a => a.Ports).Include(a => a.Volumes).SingleAsync(a => a.Id == id);
    }

    [Fact]
    public async Task A_preview_of_an_app_on_a_server_runs_beside_it_in_a_container_of_its_own_with_its_own_card_key_and_volumes()
    {
        var (parentDeploy, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, parentDeploy.Status);
        var parentGuest = GuestNamed("gb-shop");
        var previewId = await PreviewAsync();

        var (dep, log) = await DeployPreviewAsync(previewId);

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        var parent = await AppAsync();
        var preview = await RowAsync(previewId);
        Assert.Equal("gitberth/shop-feature:1", preview.CurrentImage);
        // Its own card address and agent key, made at its first deploy, never its parent's.
        Assert.True(ServerNames.IsMac(preview.LanMac));
        Assert.NotEqual(parent.LanMac, preview.LanMac);
        Assert.NotEqual(_servers.KeyOf(parent), _servers.KeyOf(preview));
        var guest = GuestNamed("gb-shop-feature");
        Assert.True(guest.Running);
        var create = _server.Forms.Single(f => f.Call == "POST nodes/pve/lxc" && f.Form["hostname"] == "gb-shop-feature").Form;
        Assert.Contains(preview.LanMac!, create["net0"], StringComparison.Ordinal);
        Assert.Contains("GITBERTH_AGENT_KEY=" + _servers.KeyOf(preview), EnvOf(guest.Vmid));
        // Its own volume at its parent's path, new with its container; its web port at its own address.
        Assert.Contains("mp=/data", (string)guest.Config["mp0"]!, StringComparison.Ordinal);
        Assert.NotEqual((string)parentGuest.Config["mp0"]!, (string)guest.Config["mp0"]!);
        var web = Assert.Single(preview.Ports);
        Assert.Equal((8080, PortAccess.Internal, (int?)null), (web.ContainerPort, web.Access, web.HostPort));
        Assert.Contains("A preview of Shop (feature)", log);
        // Its parent's container was never stopped or changed.
        Assert.True(parentGuest.Running);
        Assert.DoesNotContain(_server.Calls, c => c == $"POST nodes/pve/lxc/{parentGuest.Vmid}/status/stop");
    }

    [Fact]
    public async Task A_previews_database_on_a_server_is_a_container_of_its_own_there_and_starts_empty()
    {
        var production = await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        var previewId = await PreviewAsync();

        var (dep, log) = await DeployPreviewAsync(previewId);

        Assert.Equal(DeployStatus.Succeeded, dep.Status);
        await using var db = _db.CreateDbContext();
        var own = await db.ManagedDatabases.AsNoTracking().SingleAsync(d => d.AppId == previewId);
        Assert.Equal(("gb-shop-feature--postgres", "shop_feature", "shop_feature", "DATABASE_URL"), (own.Server, own.Name, own.Role, own.Variable));
        var database = GuestNamed("gb-shop-feature--postgres");
        Assert.True(database.Running);
        var password = _protector.TryUnprotect(own.ProtectedPassword);
        Assert.Contains("POSTGRES_DB=shop_feature", EnvOf(database.Vmid));
        // The preview reaches its own, never production's (which this deploy didn't make or touch).
        var app = GuestNamed("gb-shop-feature");
        Assert.Contains($"DATABASE_URL=postgres://shop_feature:{password}@{database.Address}:5432/shop_feature", EnvOf(app.Vmid));
        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname == "gb-shop--postgres");
        Assert.DoesNotContain(_protector.TryUnprotect(production.ProtectedPassword), string.Join('\n', EnvOf(app.Vmid)), StringComparison.Ordinal);
        Assert.Contains("==> The preview gets a Postgres of its own on Rack, empty, for DATABASE_URL: gb-shop-feature--postgres", log);
        Assert.DoesNotContain(password, log, StringComparison.Ordinal);

        // A second deploy keeps it: one database of its own, the same container.
        var (again, _) = await DeployPreviewAsync(previewId);
        Assert.Equal(DeployStatus.Succeeded, again.Status);
        Assert.Single(_server.Guests.Values, g => g.Hostname == "gb-shop-feature--postgres");
    }

    [Fact]
    public async Task A_preview_on_a_server_gets_no_database_when_previews_get_none_and_a_copy_of_productions_through_the_two_postgres_containers()
    {
        var production = await AddDatabaseAsync(DatabaseKind.Postgres, "DATABASE_URL");
        var (parentDeploy, _) = await DeployAsync();
        Assert.Equal(DeployStatus.Succeeded, parentDeploy.Status);
        var previewId = await PreviewAsync();
        await ChangeAppAsync(a => a.PreviewDatabases = PreviewDatabaseMode.Off);

        var (none, _) = await DeployPreviewAsync(previewId);

        Assert.Equal(DeployStatus.Succeeded, none.Status);
        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname == "gb-shop-feature--postgres");
        Assert.DoesNotContain(EnvOf(GuestNamed("gb-shop-feature").Vmid), e => e.StartsWith("DATABASE_URL=", StringComparison.Ordinal));

        // M6d2: a copy of production's, made once, from production's Postgres container into the preview's own, which answers.
        await ChangeAppAsync(a => a.PreviewDatabases = PreviewDatabaseMode.CopyOfProduction);
        var copies = new List<(ServerAppRef From, int FromVmid, ServerCopy.Login Source, ServerAppRef To, int ToVmid, ServerCopy.Login Target)>();
        var fails = true;
        _pipeline.CopyDatabase = (_, from, fromVmid, source, to, toVmid, target, _) =>
        {
            copies.Add((from, fromVmid, source, to, toVmid, target));
            return Task.FromResult(fails ? new ServerCopy.Result(false, [], "pg_restore: error: could not read from input file") : new ServerCopy.Result(true, [], null));
        };

        // One that fails fails the deploy, and the preview's Postgres goes again with its volume (half a copy is no copy).
        var (failed, failedLog) = await DeployPreviewAsync(previewId);
        Assert.Equal(DeployStatus.Failed, failed.Status);
        Assert.Equal("Production's data couldn't be copied into the preview's own Postgres: pg_restore: error: could not read from input file.", failed.Error);
        Assert.DoesNotContain(_server.Guests.Values, g => g.Hostname == "gb-shop-feature--postgres");
        Assert.Contains("the next deploy makes it anew, and copies production's data again", failedLog, StringComparison.Ordinal);

        fails = false;
        var (copy, log) = await DeployPreviewAsync(previewId);

        Assert.Equal(DeployStatus.Succeeded, copy.Status);
        Assert.Equal(2, copies.Count);
        var c = copies[^1];
        Assert.Equal((GuestNamed("gb-shop--postgres").Vmid, "shop", "postgres", "shop", "shop"), (c.FromVmid, c.From.Slug, c.From.Member, c.Source.User, c.Source.Database));
        Assert.Equal((GuestNamed("gb-shop-feature--postgres").Vmid, "shop-feature", "postgres", "shop_feature", "shop_feature"),
            (c.ToVmid, c.To.Slug, c.To.Member, c.Target.User, c.Target.Database));
        Assert.Equal(_protector.TryUnprotect(production.ProtectedPassword), c.Source.Password);
        Assert.Contains("The preview gets a Postgres of its own on Rack, a copy of production's, for DATABASE_URL: gb-shop-feature--postgres", failedLog);
        Assert.Contains("Copying production's data from gb-shop--postgres into the preview's own Postgres (gb-shop-feature--postgres) on Rack", log);
        Assert.Contains("Copied production's data into shop_feature.", log);
        Assert.DoesNotContain(c.Source.Password, log, StringComparison.Ordinal);
        Assert.DoesNotContain(c.Target.Password, log, StringComparison.Ordinal);

        // Made once: the next deploy keeps it, and copies nothing again.
        var (again, _) = await DeployPreviewAsync(previewId);
        Assert.Equal(DeployStatus.Succeeded, again.Status);
        Assert.Equal(2, copies.Count);
    }
}
