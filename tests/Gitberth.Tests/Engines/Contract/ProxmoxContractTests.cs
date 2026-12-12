using System.Globalization;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;

namespace Gitberth.Tests.Engines.Contract;

/// <summary>
/// The engine contract against a Proxmox test server: what it can do of it so far, the read side (its version and kind;
/// list, inspect, start, stop and restart, stats, events, its own address), through the engine as Gitberth makes it. It
/// runs when GITBERTH_CONTRACT_PROXMOX names a file with the server's API token (PVE_TOKEN_ID and PVE_TOKEN_SECRET lines,
/// never printed) and GITBERTH_CONTRACT_PROXMOX_ADDRESS its address (host:port). The certificate the server shows is the
/// one pinned, and checked against the one its node says it has.
/// <para>
/// The rig makes one throwaway container through Proxmox's own API, outside the engine's faces: on the first free number
/// from 9000 to 9099, tagged gitberth-test, from busybox pulled from Docker Hub into a template of the run's own name. Its
/// notes give it the run's gbcontract label and a port 8080, and it runs a shell that stops when asked. At the end the
/// container, its disk and the template go, whatever happened. Nothing else on the server is changed.
/// </para>
/// </summary>
[Collection(ProxmoxServer.Name)]
public sealed class ProxmoxContractTests(ProxmoxContractTests.Rig rig) : EngineContractTests(rig), IClassFixture<ProxmoxContractTests.Rig>, IContractClass
{
    /// <summary>The variable with the path of the file that holds the server's API token.</summary>
    public const string TokenVariable = "GITBERTH_CONTRACT_PROXMOX";

    /// <summary>The variable with the server's address.</summary>
    public const string AddressVariable = "GITBERTH_CONTRACT_PROXMOX_ADDRESS";

    public static string? NotRun => TokenFile is null || Address is null
        ? $"Runs the engine contract against a Proxmox test server: set {TokenVariable} (a file with PVE_TOKEN_ID and PVE_TOKEN_SECRET) and {AddressVariable} (host:port) to run it."
        : null;

    /// <summary>
    /// What the contract's own tests can ask of it: all it can do, but make containers from Docker's create body, which a
    /// server doesn't take (Gitberth makes its containers there through the deploys face, which the deploy tests cover).
    /// </summary>
    public static EngineCan Can => ProxmoxEngine.Capabilities & ~EngineCan.Creates;

    protected override EngineKind Kind => EngineKind.ProxmoxLxc;

    private static string? TokenFile => Variable(TokenVariable);

    private static string? Address => Variable(AddressVariable);

    // A variable's value, or the default when it isn't set.
    private static string? Variable(string name, string? fallback = null) =>
        Environment.GetEnvironmentVariable(name)?.Trim() is { Length: > 0 } value ? value : fallback;

    /// <summary>The server's engine, made once for the class, with the rig's own container on it.</summary>
    public sealed class Rig : ContractEngine
    {
        /// <summary>The numbers the tests' containers take, and their tag.</summary>
        public const int FirstVmid = 9000, LastVmid = 9099;

        public const string Tag = "gitberth-test";

        private readonly string _run = Guid.NewGuid().ToString("N")[..8];
        private ProxmoxApi? _raw;
        private ProxmoxEngine? _engine;
        // The server as Settings › Engines would keep it, and its token's secret (in memory only), for another engine over it.
        private EngineDefinition? _row;
        private string? _secret;
        private string _node = "", _templates = "", _disks = "", _bridge = "";
        private int? _vmid;
        private string? _template;
        private ContractContainer? _subject;

        public override ContractContainer? Subject => _subject;

        // Gitberth makes its containers there through the deploys face, never from Docker's create body.
        public override bool MakesContainers => false;

        /// <summary>The server's own API, for what the deploy tests look at beside the engine's faces.</summary>
        public ProxmoxApi Raw => _raw ?? throw new InvalidOperationException("The server isn't named.");

        /// <summary>The engine as Gitberth makes it.</summary>
        public ProxmoxEngine Proxmox => _engine ?? throw new InvalidOperationException("The server isn't named.");

        /// <summary>The node, template storage and disk storage the rig uses.</summary>
        public (string Node, string Templates, string Disks) Where => (_node, _templates, _disks);

        protected override string? Target => NotRun is null ? Address : null;

        protected override async Task<IEngine> MakeAsync(string address)
        {
            var (tokenId, secret) = Token(TokenFile!);
            // The certificate it shows now is the one pinned, as the owner would confirm it in Settings.
            var fingerprint = (await ProxmoxApi.ReadCertificateAsync(address)).Fingerprint;
            _raw = new ProxmoxApi(address, tokenId, secret, fingerprint, Handler(fingerprint));
            var nodes = await _raw.NodesAsync();
            var node = Variable("GITBERTH_CONTRACT_PROXMOX_NODE") is { } named ? nodes.Single(n => n.Name == named) : nodes.First(n => n.Online);
            Assert.Equal(fingerprint, node.Fingerprint);
            _node = node.Name;
            _templates = Variable("GITBERTH_CONTRACT_PROXMOX_TEMPLATES", "local")!;
            _disks = Variable("GITBERTH_CONTRACT_PROXMOX_DISKS", "local-lvm")!;
            _bridge = Variable("GITBERTH_CONTRACT_PROXMOX_BRIDGE", "vmbr0")!;
            var row = new EngineDefinition
            {
                Id = "pve-contract", Kind = EngineKind.ProxmoxLxc, Name = "Proxmox test server", Address = ProxmoxApi.NormalizeAddress(address)!, TokenId = tokenId,
                Fingerprint = fingerprint, Node = _node, TemplateStorage = _templates, DiskStorage = _disks, Bridge = _bridge, VmidFrom = FirstVmid, VmidTo = LastVmid,
            };
            (_row, _secret) = (row, secret);
            return _engine = ProxmoxEngine.Of(row, secret, Handler(fingerprint));
        }

        /// <summary>Another engine over the server, as the registry makes one with the keys of Gitberth's agents: it reaches its apps' containers' agents.</summary>
        public ProxmoxEngine EngineWith(IAgentKeys keys) =>
            _row is { } row && _secret is { } secret ? ProxmoxEngine.Of(row, secret, Handler(row.Fingerprint), keys) : throw new InvalidOperationException("The server isn't named.");

        // The handler Gitberth makes, with the proxy off: the unit tests' network guard is a proxy that refuses every host.
        private static SocketsHttpHandler Handler(string fingerprint)
        {
            var handler = ProxmoxApi.PinnedHandler(fingerprint);
            handler.UseProxy = false;
            return handler;
        }

        // The token's ID and secret, from the file's PVE_TOKEN_ID= and PVE_TOKEN_SECRET= lines.
        private static (string Id, string Secret) Token(string path)
        {
            var values = File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Contains('=') && !l.StartsWith('#'))
                .Select(l => l.Split('=', 2)).ToDictionary(p => p[0].Trim(), p => p[1].Trim().Trim('"', '\''), StringComparer.Ordinal);
            return (values["PVE_TOKEN_ID"], values["PVE_TOKEN_SECRET"]);
        }

        /// <summary>The rig's container, made through Proxmox's own API (pulled, created, then its command set), stopped.</summary>
        protected override async Task PrepareAsync()
        {
            var raw = _raw!;
            try
            {
                var taken = (await raw.GuestsAsync()).Select(g => g.Vmid).ToHashSet();
                var vmid = Enumerable.Range(FirstVmid, LastVmid - FirstVmid + 1).FirstOrDefault(v => !taken.Contains(v));
                if (vmid == 0) throw new InvalidOperationException($"Every number from {FirstVmid} to {LastVmid} is taken on the server: nothing was made.");

                // Proxmox adds .tar to the file name it's given.
                var file = $"gbcontract-{_run}-busybox";
                _template = $"{_templates}:vztmpl/{file}.tar";
                await raw.RunAsync(HttpMethod.Post, $"nodes/{_node}/storage/{_templates}/oci-registry-pull",
                    new Dictionary<string, string> { ["reference"] = "docker.io/library/busybox:1.37", ["filename"] = file });

                var hostname = $"gbcontract-{_run}";
                var notes = $"Made by Gitberth's engine contract (run {_run}); removed when it ends.\n\n```gitberth\n"
                    + new JsonObject
                    {
                        ["Labels"] = new JsonObject { ["gbcontract"] = _run },
                        ["ExposedPorts"] = new JsonObject { ["8080/tcp"] = new JsonObject() },
                    }.ToJsonString() + "\n```\n";
                _vmid = vmid;
                await raw.RunAsync(HttpMethod.Post, $"nodes/{_node}/lxc", new Dictionary<string, string>
                {
                    ["vmid"] = vmid.ToString(CultureInfo.InvariantCulture), ["ostemplate"] = _template, ["hostname"] = hostname, ["memory"] = "64", ["swap"] = "0",
                    ["cores"] = "1", ["rootfs"] = $"{_disks}:1", ["unprivileged"] = "1", ["tags"] = Tag, ["net0"] = $"name=eth0,bridge={_bridge},ip=dhcp",
                    ["description"] = notes,
                });
                // What it runs, set after it's made (Proxmox takes the image's own at create): a shell that stops when asked.
                await raw.PutAsync($"nodes/{_node}/lxc/{vmid}/config", new Dictionary<string, string>
                {
                    ["entrypoint"] = "/bin/sh -c 'trap \"exit 0\" TERM; while :; do sleep 1; done'",
                });

                var made = await Eventually.UntilAsync(() => Engine.Api.InspectContainerAsync(hostname), $"the engine to see {hostname} ({vmid})");
                _subject = new ContractContainer(made["Id"]!.GetValue<string>(), hostname, _run);
            }
            catch (Exception made)
            {
                try
                {
                    await CleanUpAsync();
                }
                catch (Exception cleanUp)
                {
                    throw new AggregateException("Making the rig's container failed, and so did taking away what was made.", made, cleanUp);
                }
                throw;
            }
        }

        /// <summary>The rig's container (stopped, then destroyed with its disks) and its template go; only what this run made.</summary>
        protected override async Task CleanUpAsync()
        {
            var raw = _raw!;
            var failures = new List<string>();
            if (_vmid is int vmid and >= FirstVmid and <= LastVmid)
            {
                try
                {
                    var config = await raw.ConfigAsync(_node, vmid);
                    if (config.Tags.Contains(Tag) && config.Hostname == $"gbcontract-{_run}")
                    {
                        if ((await raw.StatusAsync(_node, vmid)).Status == "running") await raw.StopAsync(_node, vmid);
                        await raw.RunAsync(HttpMethod.Delete, $"nodes/{_node}/lxc/{vmid}",
                            new Dictionary<string, string> { ["purge"] = "1", ["destroy-unreferenced-disks"] = "1" });
                    }
                }
                catch (EngineException ex) when (ex.NotFound)
                {
                    // Never made.
                }
                catch (EngineException ex)
                {
                    failures.Add($"container {vmid}: {ex.Message}");
                }
                _vmid = null;
            }
            if (_template is { } template)
            {
                try
                {
                    if ((await raw.GetAsync($"nodes/{_node}/storage/{_templates}/content", new Dictionary<string, string> { ["content"] = "vztmpl" }) as JsonArray ?? [])
                        .Any(t => ProxmoxJson.Str(t, "volid") == template))
                        await raw.RunAsync(HttpMethod.Delete, $"nodes/{_node}/storage/{_templates}/content/{Uri.EscapeDataString(template)}");
                }
                catch (EngineException ex)
                {
                    failures.Add($"template {template}: {ex.Message}");
                }
                _template = null;
            }
            if (failures.Count > 0) throw new InvalidOperationException("The rig couldn't take away all it made: " + string.Join("; ", failures));
        }

        protected override void Release()
        {
            _engine?.Dispose();
            _raw?.Dispose();
        }
    }
}
