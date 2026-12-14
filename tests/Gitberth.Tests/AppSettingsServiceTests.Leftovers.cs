using System.Net.Http;
using System.Reflection;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Network;
using Gitberth.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The settings flow's rarer turns: ports changed by someone else since the form was loaded, a Git app's live change while
/// a deploy runs (left pending), the host's facts that can't be read, Gitberth's and Compose's labels, and an Activity entry
/// that can't be written.
/// </summary>
public sealed partial class AppSettingsServiceTests
{
    /// <summary>The engine, except that the host's facts can't be read (Docker's /info fails).</summary>
    public class HostFacts : DispatchProxy
    {
        internal IContainerEngine Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == nameof(IContainerEngine.HostAsync) ? throw new HttpRequestException("Docker isn't answering.") : method.Invoke(Inner, args);
    }

    [Fact]
    public async Task Ports_changed_by_someone_else_since_the_form_was_loaded_block_the_plan()
    {
        var row = new AppDefinition { Id = 3, Name = "web", Slug = "web", Source = AppSource.Registry, Ports = [new PortMapping { Id = 1, ContainerPort = 80, HostPort = 8080 }] };
        Container("sample-index", AppSource.Registry, row);

        var plan = await _service.PlanPortsAsync("sample-index", null, [new PortRow { ContainerPort = 80, HostPort = 8081 }], loaded: "80/tcp as it was");

        Assert.Equal("sample-index's ports changed since you started editing.", plan.Blocked);
    }

    [Fact]
    public async Task A_git_apps_live_change_while_a_deploy_runs_waits_for_the_next_deploy_and_activity_that_cant_be_written_is_let_go()
    {
        var row = new AppDefinition { Id = 1, Name = "kanban", Slug = "kanban" };
        Container("gb-kanban", AppSource.Git, row);
        var settings = ContainerSettingsJson.Read((await _engine.InspectContainerAsync("gb-kanban", default))!, null);
        var edit = new SettingsEdit(null, settings, settings with { Resources = settings.Resources with { MemoryBytes = 1L << 30 } }, new AppOptions(), new AppOptions());
        _apps.Saved = new GitSaved(false, false, new HashSet<SettingField> { SettingField.Memory }, []);
        _apps.DeployActive = true;
        _apps.ActivityFails = true;

        var outcome = await _service.ApplyAsync(await _service.PlanAsync("gb-kanban", edit));

        Assert.Equal((true, "Saved. It applies with the next deploy."), (outcome.Ok, outcome.Message));
        Assert.Contains("pending 1", _apps.Log);
    }

    [Fact]
    public async Task A_plan_is_made_without_the_hosts_facts_and_gitberths_and_composes_labels_cant_be_changed()
    {
        var engine = DispatchProxy.Create<IContainerEngine, HostFacts>();
        ((HostFacts)engine).Inner = _engine;
        var options = new GitberthOptions { DataDir = Path.GetTempPath() };
        PortChanger? changer = null;
        var updater = new ContainerUpdater(TestEngines.Home(recreate: _engine), _locks, new Lazy<PortChanger>(() => changer!), null!, NullLogger<ContainerUpdater>.Instance);
        changer = new PortChanger(TestEngines.Home(recreate: _engine), new MemoryJournal(), _locks, _host, _host, _host, _host, _host, options, NullLogger<PortChanger>.Instance, _clock, updater);
        var service = new AppSettingsService(_apps, changer, updater, engine, options, NullLogger<AppSettingsService>.Instance);
        Container("sample-index", AppSource.Existing);
        var loaded = (await service.LoadAsync("sample-index"))!;
        var labels = new Dictionary<string, string>(loaded.Container.Labels) { ["gitberth.app"] = "taken" };

        var plan = await service.PlanAsync("sample-index",
            new SettingsEdit(loaded.ContainerId, loaded.Container, loaded.Container with { Labels = labels }, loaded.Options, loaded.Options));

        Assert.Contains(plan.Problems, p => p.Message == "The gitberth.* and com.docker.compose.* labels are Gitberth's and Compose's: they can't be changed here.");
    }
}
