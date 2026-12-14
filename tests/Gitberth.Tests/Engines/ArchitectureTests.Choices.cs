using System.Reflection;
using System.Reflection.Emit;
using Gitberth.Backup;
using Gitberth.Docker;
using Gitberth.Engines;
using Gitberth.Images;
using Gitberth.Network;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests.Engines;

/// <summary>
/// The middleware's second rule: every engine choice is made by name. Dependency injection hands out the engines (IEngines,
/// and HomeEngine, this host's), never one of an engine's faces on its own (its API, its commands, its recreate calls, save
/// and restore's calls, its list of containers) nor the bare IEngine, which would quietly mean this host's whatever app a
/// service acts on: what acts on an app asks IEngines for the app's engine, and what only ever works on this host takes
/// the home engine. So outside src/Gitberth/Docker, src/Gitberth/Engines and Program.cs nothing DI builds (a registered
/// service's constructor, an AI tool, a component's @inject) takes a face, and nothing runs a docker command line itself
/// (the command face's RunAsync, or the docker program): it asks a face, or an engine, for what it wants by name. These
/// are checked on what the code is, not how it reads: Program.cs is run up to its built host (<see cref="RealServices"/>),
/// and the compiled code is read for the calls it makes (<see cref="IlCalls"/>).
/// </summary>
public sealed partial class ArchitectureTests(RealServices real) : IClassFixture<RealServices>
{
    /// <summary>An engine's faces, which dependency injection never hands out on its own.</summary>
    private static readonly Type[] Faces =
        [typeof(IDockerApi), typeof(IDockerCli), typeof(IContainerEngine), typeof(IEngine), typeof(IBackupEngine), typeof(IImageEngine), typeof(ContainerSnapshot)];

    /// <summary>What a type built by dependency injection outside the engines never takes: the faces, and the home engine's own clients.</summary>
    private static readonly Type[] NotInjected = [.. Faces, typeof(DockerApi), typeof(DockerCli), typeof(DockerEngine)];

    [Fact]
    public void Program_registers_the_engines_and_no_face_of_one()
    {
        Assert.Null(real.Error);
        var faces = real.Services.Where(d => Faces.Contains(d.ServiceType)).Select(d => d.ServiceType.Name).Distinct().ToList();
        Assert.True(faces.Count == 0, "Program.cs registers an engine's face on its own, which would be this host's whatever it's asked for: "
            + string.Join(", ", faces) + ". Register the engines (IEngines, HomeEngine), and take the engine an app is on from them.");
        Assert.Contains(real.Services, d => d.ServiceType == typeof(IEngines));
        Assert.Contains(real.Services, d => d.ServiceType == typeof(HomeEngine));
        Assert.True(real.Services.Count > 300, $"Only {real.Services.Count} services: not Gitberth's.");
    }

    [Fact]
    public void Nothing_dependency_injection_builds_outside_the_engines_takes_a_face()
    {
        var found = Injected(real.Services).Concat(InjectedInto(typeof(Program).Assembly)).ToList();
        Assert.True(found.Count == 0,
            "These take an engine's face from dependency injection, which would be this host's whatever app they act on. Take IEngines and ask it "
            + "for the app's engine (For), or take HomeEngine for what only ever works on this host:\n" + string.Join('\n', found));
    }

    [Fact]
    public async Task Every_service_program_registers_resolves()
    {
        // Built with ValidateOnBuild and ValidateScopes: every service a type is built from is registered, and none is
        // scoped under a singleton.
        Assert.True(real.Error is null, $"Program.cs's services don't build: {real.Error}");
        var failed = new List<string>();
        var provider = real.Provider!;
        await using var scope = provider.CreateAsyncScope();
        var ours = real.Services.Where(Ours).DistinctBy(d => d.ServiceType).ToList();
        Assert.True(ours.Count > 150, $"Only {ours.Count} of Gitberth's own services: not Program.cs's.");
        foreach (var d in ours)
        {
            try
            {
                // A factory's own asks (sp.GetRequiredService<…>()) are only made when it runs.
                _ = (d.Lifetime == ServiceLifetime.Scoped ? scope.ServiceProvider : provider).GetServices(d.ServiceType).ToList();
            }
            catch (Exception ex)
            {
                failed.Add($"{Name(d.ServiceType)}: {ex.GetBaseException().Message}");
            }
        }
        // And what every component injects is a service.
        var services = provider.GetRequiredService<IServiceProviderIsService>();
        failed.AddRange(Components(typeof(Program).Assembly)
            .SelectMany(c => InjectedProperties(c).Where(p => !services.IsService(p.PropertyType)).Select(p => $"{Name(c)}'s @inject {Name(p.PropertyType)} {p.Name}: not a service")));
        Assert.True(failed.Count == 0, "Not every service Program.cs registers can be made:\n" + string.Join('\n', failed));
    }

    [Fact]
    public void A_forgotten_injection_fails_the_build_not_production()
    {
        // A service that still takes a face Program.cs no longer hands out: the host isn't built.
        using var broken = new RealServices(services => services.AddSingleton<TakesCli>());

        Assert.NotNull(broken.Error);
        Assert.Contains(nameof(IDockerCli), broken.Error!.ToString());
    }

    [Fact]
    public void Nothing_outside_the_engines_runs_a_docker_command_line()
    {
        var src = Path.Combine(RepoRoot(), "src", "Gitberth");
        // The engines' folders are their namespaces: what's said of the one is so of the other.
        foreach (var (folder, space) in new[] { ("Docker", "Gitberth.Docker"), ("Engines", "Gitberth.Engines") })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(src, folder), "*.cs", SearchOption.AllDirectories))
                Assert.Matches(@"(?m)^namespace " + System.Text.RegularExpressions.Regex.Escape(space) + @"(\.\w+)*;", File.ReadAllText(file));

        // Gitberth's own code is read: the docker CLI's client runs its command lines itself.
        Assert.NotEmpty(CommandLines(typeof(DockerCli)));
        var found = typeof(Program).Assembly.GetTypes().Where(t => t.DeclaringType is null && !InTheEngines(t)).SelectMany(CommandLines).ToList();
        Assert.True(found.Count == 0,
            "These run a docker command line themselves, outside src/Gitberth/Docker and src/Gitberth/Engines. Ask the engine's face for what it "
            + "is by name (IDockerCli.LogsAsync, ContainerInspectAsync, PullAsync…; RunContainerAsync, BuildAsync and ComposeAsync for the three "
            + "families of command lines), so each engine answers it as it can:\n" + string.Join('\n', found));
    }

    // ---- What counts, and what doesn't ----

    [Fact]
    public void A_service_that_takes_a_face_is_found_and_one_that_takes_an_engine_isnt()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TakesCli>();
        services.AddSingleton<TakesApiLater>();
        services.AddSingleton<TakesTheHomeEnginesList>();
        services.AddSingleton<TakesBareEngine>();
        services.AddSingleton<TakesTheClient>();
        services.AddHostedService<HostedOnAFace>();
        services.AddSingleton<TakesHome>();
        services.AddSingleton<TakesEngines>();
        services.AddSingleton(_ => new MadeByName(null!));
        services.AddSingleton<IDockerCli>(_ => null!);

        Assert.Equal(["TakesCli takes IDockerCli", "TakesApiLater takes IDockerApi", "TakesTheHomeEnginesList takes ContainerSnapshot",
            "TakesBareEngine takes IEngine", "TakesTheClient takes DockerCli", "HostedOnAFace takes IContainerEngine"],
            Injected(services).Select(f => f[(f.LastIndexOf('+') + 1)..]));
    }

    [Fact]
    public void A_component_that_injects_a_face_is_found_and_one_that_injects_an_engine_isnt()
    {
        Assert.Equal(["InjectsCli injects IDockerCli Docker"],
            new[] { typeof(InjectsCli), typeof(InjectsEngines) }.SelectMany(c => InjectedProperties(c).Where(p => NotInjected.Contains(p.PropertyType))
                .Select(p => $"{c.Name} injects {p.PropertyType.Name} {p.Name}")));
    }

    [Fact]
    public void A_command_line_run_anywhere_in_a_type_is_found_and_a_call_by_name_isnt()
    {
        // Each case by its own name: a call in its async method's state machine, or in its lambda's class, is the case's.
        Assert.Equal(["RunsALine", "RunsALineLater", "RunsALineInALambda", "RunsTheClient", "RunsTheProgram"],
            new[] { typeof(RunsALine), typeof(RunsALineLater), typeof(RunsALineInALambda), typeof(RunsTheClient), typeof(RunsTheProgram), typeof(AsksByName) }
                .SelectMany(CommandLines).Select(f => System.Text.RegularExpressions.Regex.Match(f, @"ArchitectureTests\+(\w+)").Groups[1].Value).Distinct());
    }

    // ---- The checks ----

    // What a registered type (a service, a hosted service, an AI tool) outside the engines takes from dependency injection
    // that it mustn't: every public constructor's every parameter, optional ones too (DI gives null for one it doesn't have).
    private static IEnumerable<string> Injected(IEnumerable<ServiceDescriptor> services) =>
        services.Where(d => d.ImplementationType is { } t && !InTheEngines(t)).Select(d => d.ImplementationType!).Distinct()
            .SelectMany(t => t.GetConstructors().SelectMany(c => c.GetParameters()).Where(p => NotInjected.Contains(p.ParameterType))
                .Select(p => $"{Name(t)} takes {p.ParameterType.Name}")).Distinct();

    // What a component outside the engines injects that it mustn't.
    private static IEnumerable<string> InjectedInto(Assembly assembly) =>
        Components(assembly).Where(c => !InTheEngines(c))
            .SelectMany(c => InjectedProperties(c).Where(p => NotInjected.Contains(p.PropertyType)).Select(p => $"{Name(c)} injects {p.PropertyType.Name} {p.Name}"));

    private static IEnumerable<Type> Components(Assembly assembly) =>
        assembly.GetTypes().Where(t => typeof(IComponent).IsAssignableFrom(t) && !t.IsAbstract);

    private static IEnumerable<PropertyInfo> InjectedProperties(Type component) =>
        component.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Where(p => p.IsDefined(typeof(InjectAttribute), inherit: true));

    // Where a docker command line is run by a type (its nested ones too: lambdas, async state machines): a call to the
    // command face's own RunAsync, the docker CLI client's, or a read of the docker program's path.
    internal static IEnumerable<string> CommandLines(Type type) =>
        IlCalls.Of(type).Where(c => IsACommandLine(c.Callee)).Select(c => $"{Name(c.Caller.DeclaringType!)}.{c.Caller.Name} runs {Name(c.Callee.DeclaringType!)}.{c.Callee.Name}").Distinct();

    private static bool IsACommandLine(MethodBase callee) =>
        (callee.DeclaringType == typeof(IDockerCli) || callee.DeclaringType == typeof(DockerCli)) && callee.Name == nameof(IDockerCli.RunAsync)
        || callee.DeclaringType == typeof(GitberthOptions) && callee.Name == "get_" + nameof(GitberthOptions.DockerPath);

    // The engines' own code and Program.cs (the top-level statements' Program, and what the compiler makes in it).
    private static bool InTheEngines(Type type)
    {
        while (type.DeclaringType is { } outer) type = outer;
        return type.Namespace is "Gitberth.Docker" or "Gitberth.Engines" || type.Namespace?.StartsWith("Gitberth.Engines.", StringComparison.Ordinal) == true
            || type.Namespace is null && type.Name == "Program";
    }

    // Gitberth's own registrations (theirs or their factories'), and every hosted service: the framework's own are its to get right.
    private static bool Ours(ServiceDescriptor d) =>
        !d.ServiceType.ContainsGenericParameters
        && (d.ServiceType.Assembly == typeof(Program).Assembly || d.ImplementationType?.Assembly == typeof(Program).Assembly
            || d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
            || d.ServiceType.IsGenericType && d.ServiceType.GetGenericArguments().Any(a => a.Assembly == typeof(Program).Assembly));

    private static string Name(Type type) => type.FullName ?? type.Name;

    // ---- The cases ----

    private sealed class TakesCli(IDockerCli cli)
    {
        public IDockerCli Cli => cli;
    }

    private sealed class TakesApiLater(IDockerApi? api = null)
    {
        public IDockerApi? Api => api;
    }

    private sealed class TakesTheHomeEnginesList(ContainerSnapshot? containers = null)
    {
        public ContainerSnapshot? Containers => containers;
    }

    private sealed class TakesBareEngine(IEngine engine)
    {
        public IEngine Engine => engine;
    }

    private sealed class TakesTheClient(DockerCli cli)
    {
        public DockerCli Cli => cli;
    }

    private sealed class HostedOnAFace(IContainerEngine engine) : Microsoft.Extensions.Hosting.BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => engine.VersionAsync(stoppingToken);
    }

    private sealed class TakesHome(HomeEngine home)
    {
        public IDockerCli Cli => home.Cli;
    }

    private sealed class TakesEngines(IEngines engines)
    {
        public IEngine For(Data.AppDefinition app) => engines.For(app);
    }

    // Given its face by the one who makes it (a factory names it): not built by dependency injection.
    private sealed class MadeByName(IDockerCli cli)
    {
        public IDockerCli Cli => cli;
    }

    private sealed class InjectsCli : ComponentBase
    {
        [Inject] private IDockerCli Docker { get; set; } = null!;

        public IDockerCli Cli => Docker;
    }

    private sealed class InjectsEngines : ComponentBase
    {
        [Inject] private IEngines Engines { get; set; } = null!;

        public IEngine Home => Engines.Home;
    }

    private sealed class RunsALine
    {
        public Task<ProcessResult> Go(IDockerCli cli) => cli.RunAsync(["logs", "web"]);
    }

    private sealed class RunsALineLater
    {
        public async Task<ProcessResult> Go(IDockerCli cli)
        {
            await Task.Yield();
            return await cli.RunAsync(["ps", "-a"]);
        }
    }

    private sealed class RunsALineInALambda
    {
        public Func<IDockerCli, Task<ProcessResult>> Go { get; } = cli => cli.RunAsync(["ps"]);
    }

    private sealed class RunsTheClient
    {
        public Task<ProcessResult> Go(DockerCli cli) => cli.RunAsync(["ps"]);
    }

    private sealed class RunsTheProgram
    {
        public Task<ProcessResult> Go(GitberthOptions options) => ProcessRunner.RunAsync(options.DockerPath, ["ps"]);
    }

    private sealed class AsksByName
    {
        public async Task<ProcessResult> Go(IDockerCli cli)
        {
            await cli.ContainerInspectAsync(["web"], "{{.Id}}");
            await cli.RunContainerAsync(["run", "--rm", "busybox"]);
            return await cli.LogsAsync("web", new LogsQuery(Tail: 10));
        }
    }
}

/// <summary>
/// The methods a type's compiled code calls, makes or points at (call, callvirt, newobj, ldftn, ldvirtftn), its nested
/// types' too (its lambdas, iterators and async state machines), read from its IL.
/// </summary>
internal static class IlCalls
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => o.Value);

    public static IEnumerable<(MethodBase Caller, MethodBase Callee)> Of(Type type) =>
        WithNested(type).SelectMany(t => t.GetMethods(Declared).Cast<MethodBase>().Concat(t.GetConstructors(Declared)))
            .SelectMany(m => Callees(m).Select(c => (m, c)));

    private static IEnumerable<Type> WithNested(Type type) => [type, .. type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(WithNested)];

    private static List<MethodBase> Callees(MethodBase method)
    {
        var found = new List<MethodBase>();
        if (method.GetMethodBody()?.GetILAsByteArray() is not { } il) return found;
        var typeArgs = method.DeclaringType is { IsGenericType: true } declaring ? declaring.GetGenericArguments() : null;
        var methodArgs = method is MethodInfo { IsGenericMethod: true } generic ? generic.GetGenericArguments() : null;
        for (var i = 0; i < il.Length;)
        {
            var value = il[i] == 0xFE ? (short)(0xFE00 | il[i + 1]) : il[i];
            i += il[i] == 0xFE ? 2 : 1;
            var code = Codes[value];
            if (code.OperandType == OperandType.InlineMethod)
            {
                try
                {
                    if (method.Module.ResolveMethod(BitConverter.ToInt32(il, i), typeArgs, methodArgs) is { } callee) found.Add(callee);
                }
                catch (ArgumentException)
                {
                    // A token of another generic context: not one of the calls looked for.
                }
            }
            i += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                _ => 4,
            };
        }
        return found;
    }
}
