using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Gitberth.Data;
using Gitberth.Engines;
using Gitberth.Engines.Proxmox;

namespace Gitberth.Tests.Engines.Proxmox;

/// <summary>
/// A Proxmox VE server as the engine's tests need one, answering its API (api2/json) from what it holds: its nodes, its
/// guests (containers and a VM), their configurations, states and addresses, its storages and bridges, and the tasks its
/// changes run. Its answers are shaped like the test server's own (Proxmox VE 9.3.1). Its list of guests
/// (cluster/resources) shows what its status loop last read when <see cref="Lag"/> is on, until <see cref="Refresh"/>;
/// status/current always shows a guest as it is. Each call is written down as "METHOD path?query", with the
/// Authorization header it came with.
/// </summary>
internal sealed class ProxmoxStandIn : HttpMessageHandler
{
    public const string Address = "pve.test:8006";
    public const string Node = "pve";
    public const string TokenId = "gitberth@pve!engine";
    public const string Secret = "0c1d2e3f-4a5b-4c6d-8e7f-001122334455";
    public const string Fingerprint = "5A:E1:D6:28:2E:62:17:00:44:ED:C1:2C:D3:C6:E2:96:2F:28:FC:14:65:70:25:7B:3C:56:F8:C7:D8:39:CC:7C";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (string Type, int Vmid, int Polls, Action Done, string Exit)> _tasks = new(StringComparer.Ordinal);
    private JsonArray? _rows;
    private int _upids;

    /// <summary>Every call, in order: "GET cluster/resources?type=vm".</summary>
    public List<string> Calls { get; } = [];

    /// <summary>Every call so far, as a copy: for a test that looks while something else is still calling.</summary>
    public IReadOnlyList<string> CallsNow
    {
        get
        {
            lock (_gate) return [.. Calls];
        }
    }

    /// <summary>The form each POST or PUT sent, by its call.</summary>
    public List<(string Call, Dictionary<string, string> Form)> Forms { get; } = [];

    /// <summary>The Authorization header of each call.</summary>
    public List<string?> Authorizations { get; } = [];

    /// <summary>Each upload part's Content-Disposition header, as it came.</summary>
    public List<string> UploadHeaders { get; } = [];

    /// <summary>Where each call went: host:port.</summary>
    public List<string> Authorities { get; } = [];

    public Dictionary<int, Guest> Guests { get; } = [];

    public List<JsonObject> Nodes { get; } =
    [
        new() { ["node"] = Node, ["status"] = "online", ["maxcpu"] = 20, ["maxmem"] = 33_396_486_144L, ["uptime"] = 1_210_000, ["ssl_fingerprint"] = Fingerprint },
    ];

    public List<JsonObject> Storages { get; } =
    [
        new() { ["storage"] = "local-lvm", ["type"] = "lvmthin", ["content"] = "rootdir,images", ["active"] = 1, ["enabled"] = 1, ["avail"] = 300_000_000_000L, ["total"] = 400_000_000_000L },
        new() { ["storage"] = "local", ["type"] = "dir", ["content"] = "backup,import,vztmpl,iso", ["active"] = 1, ["enabled"] = 1, ["avail"] = 60_000_000_000L, ["total"] = 100_000_000_000L },
        new() { ["storage"] = "movies", ["type"] = "cifs", ["content"] = "images", ["active"] = 1, ["enabled"] = 1, ["avail"] = 1, ["total"] = 1 },
    ];

    public List<JsonObject> Bridges { get; } =
    [
        new() { ["iface"] = "vmbr0", ["type"] = "bridge", ["active"] = 1, ["cidr"] = "10.1.3.22/16", ["bridge_ports"] = "nic0", ["method"] = "static" },
    ];

    /// <summary>The list of guests shows what the status loop last read (<see cref="Refresh"/>), not what's there now.</summary>
    public bool Lag { get; set; }

    /// <summary>The Proxmox VE version it answers with: the test server's, unless a test says otherwise.</summary>
    public string Version { get; set; } = "9.3.1";

    /// <summary>How many times a task answers "running" before it ends.</summary>
    public int TaskPolls { get; set; }

    /// <summary>The exit status the next tasks end with (OK unless a test says otherwise), and whether they do what they say.</summary>
    public string TaskExit { get; set; } = "OK";

    /// <summary>A test's own answer for a call, asked first: null lets the stand-in answer.</summary>
    public Func<HttpRequestMessage, string, HttpResponseMessage?>? Answer { get; set; }

    /// <summary>The status loop reads every guest again.</summary>
    public void Refresh()
    {
        lock (_gate) _rows = RowsNow();
    }

    /// <summary>A ProxmoxApi over this stand-in, signed in with its token.</summary>
    public ProxmoxApi Api(string? secret = null) => new(Address, TokenId, secret ?? Secret, Fingerprint, this) { TaskPoll = TimeSpan.FromMilliseconds(1) };

    /// <summary>The row Settings › Engines would have saved for this server.</summary>
    public static EngineDefinition Row(string id = "pve-1", string name = "Rack") => new()
    {
        Id = id, Kind = EngineKind.ProxmoxLxc, Name = name, Address = Address, TokenId = TokenId, Fingerprint = Fingerprint, Node = Node,
        TemplateStorage = "local", DiskStorage = "local-lvm", Bridge = "vmbr0",
    };

    /// <summary>An engine over this stand-in, as the registry makes one.</summary>
    public ProxmoxEngine Engine(TimeProvider? time = null, string id = "pve-1") =>
        new(ProxmoxServer.Of(Row(id)), Api()) { Time = time ?? TimeProvider.System, PollEvery = TimeSpan.FromMilliseconds(1) };

    /// <summary>An engine over this stand-in that reaches its containers' agents with <paramref name="keys"/>, through <paramref name="agents"/> (a test's own).</summary>
    public ProxmoxEngine Engine(IAgentKeys keys, Func<string, string, Gitberth.Docker.DockerApi> agents, TimeProvider? time = null, string id = "pve-1") =>
        new(ProxmoxServer.Of(Row(id)), Api()) { Time = time ?? TimeProvider.System, PollEvery = TimeSpan.FromMilliseconds(1), Keys = keys, AgentClient = agents };

    /// <summary>
    /// An app container, as Proxmox makes one from an image (meta with its creation time and ID, an entrypoint, an
    /// environment, a network card the host runs DHCP for), with Gitberth's notes block when <paramref name="notes"/> is given.
    /// </summary>
    public Guest App(int vmid, string hostname, bool running = true, string? notes = null, string tags = "gitberth")
    {
        var guest = new Guest(vmid)
        {
            Status = running ? "running" : "stopped", Uptime = running ? 3600 : 0, Uid = $"uid{vmid}",
            Config =
            {
                ["arch"] = "amd64", ["cmode"] = "console", ["cores"] = 1, ["memory"] = 512, ["swap"] = 0, ["hostname"] = hostname, ["ostype"] = "unmanaged",
                ["unprivileged"] = 1, ["tags"] = tags, ["entrypoint"] = "/docker-entrypoint.sh nginx -g 'daemon off;'",
                ["env"] = "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin\0NGINX_VERSION=1.29.3",
                ["lxc"] = new JsonArray(new JsonArray("lxc.init.cwd", "/srv"), new JsonArray("lxc.signal.halt", "SIGQUIT")),
                ["meta"] = $"ctime=1796797335,rtime=1796797335808,uid=uid{vmid}",
                // A card address of its own (the owner's guests below 1000 as the test server's look; Gitberth's range apart).
                ["net0"] = $"name=eth0,bridge=vmbr0,host-managed=1,hwaddr=BC:24:11:DA:{(vmid < 1000 ? "AA" : (vmid / 100 % 100).ToString("D2", CultureInfo.InvariantCulture))}:{vmid % 100:D2},ip=dhcp,type=veth",
                ["rootfs"] = $"local-lvm:vm-{vmid}-disk-0,size=1G",
                ["digest"] = "406fb5a6d95131bcfe845b30e14cf63c9800ac63",
            },
            Address = $"10.1.1.{vmid % 200 + 20}",
        };
        if (notes is not null) guest.Config["description"] = notes;
        Guests[vmid] = guest;
        return guest;
    }

    /// <summary>A system container from before Proxmox kept a creation time (no meta, no uid): a distribution's, started at boot.</summary>
    public Guest System(int vmid, string hostname, bool running = true, string tags = "")
    {
        var guest = new Guest(vmid)
        {
            Status = running ? "running" : "stopped", Uptime = running ? 86_400 : 0,
            Config =
            {
                ["arch"] = "amd64", ["cores"] = 2, ["memory"] = 2048, ["swap"] = 512, ["hostname"] = hostname, ["ostype"] = "debian", ["onboot"] = 1,
                ["unprivileged"] = 1, ["net0"] = $"name=eth0,bridge=vmbr0,hwaddr=BC:24:11:00:01:{vmid % 100:D2},ip=10.1.2.{vmid % 200}/16,gw=10.1.0.1,type=veth",
                ["rootfs"] = $"local-lvm:vm-{vmid}-disk-0,size=8G",
            },
            Address = $"10.1.2.{vmid % 200}",
        };
        if (tags.Length > 0) guest.Config["tags"] = tags;
        Guests[vmid] = guest;
        return guest;
    }

    /// <summary>One guest: its configuration, its state, and while it runs its address and counters.</summary>
    public sealed class Guest(int vmid)
    {
        public int Vmid { get; } = vmid;
        public string Node { get; set; } = ProxmoxStandIn.Node;
        public string Type { get; set; } = "lxc";
        public bool Template { get; set; }
        public string Status { get; set; } = "stopped";
        public long Uptime { get; set; }
        public string? Uid { get; set; }
        public JsonObject Config { get; } = [];
        public string? Address { get; set; }
        public double Cpu { get; set; } = 0.25;
        public long Memory { get; set; } = 41_943_040;
        public long NetIn { get; set; } = 1_000;
        public long NetOut { get; set; } = 2_000;

        /// <summary>The status loop hasn't read it yet: its row says "unknown", with little else.</summary>
        public bool Unread { get; set; }

        public bool Running => Status == "running";

        public string Hostname => Config["hostname"]?.GetValue<string>() ?? "";

        public long MaxMem => (Config["memory"]?.GetValue<int>() ?? 512) * 1024L * 1024L;

        public int Cores => Config["cores"]?.GetValue<int>() ?? 20;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Assert.Equal("https", uri.Scheme);
        Assert.StartsWith("/api2/json/", uri.AbsolutePath, StringComparison.Ordinal);
        lock (_gate) Authorities.Add(uri.Authority);
        var path = Uri.UnescapeDataString(uri.AbsolutePath["/api2/json/".Length..]);
        var call = $"{request.Method} {path}{uri.Query}";
        // An upload's form: its parts as they came (the file read through, as pveproxy reads it), with their headers.
        (string Name, long Size, string Content)? uploaded = null;
        Dictionary<string, string> form;
        if (request.Content is MultipartFormDataContent multipart)
        {
            // pveproxy reads an unquoted boundary only, and the body's length first.
            lock (_gate)
            {
                UploadHeaders.Add(string.Join(", ", multipart.Headers.GetValues("Content-Type")));
                UploadHeaders.Add("Content-Length: " + multipart.Headers.ContentLength);
            }
            string? kind = null, name = null;
            long size = 0;
            foreach (var part in multipart)
            {
                var disposition = part.Headers.ContentDisposition;
                lock (_gate) UploadHeaders.Add(part.Headers.ToString().Trim());
                if (disposition?.Name?.Trim('"') == "content") kind = await part.ReadAsStringAsync(ct);
                else if (disposition?.Name?.Trim('"') == "filename")
                {
                    name = disposition.FileName?.Trim('"');
                    size = (await part.ReadAsByteArrayAsync(ct)).LongLength;
                }
            }
            if (name is not null) uploaded = (name, size, kind ?? "");
            form = new Dictionary<string, string>();
        }
        else
        {
            form = request.Content is null ? new Dictionary<string, string>() : Values(await request.Content.ReadAsStringAsync(ct));
        }
        lock (_gate)
        {
            Calls.Add(call);
            Authorizations.Add(request.Headers.TryGetValues("Authorization", out var auth) ? auth.Single() : null);
            if (request.Content is not null) Forms.Add((call, form));
        }
        if (Answer?.Invoke(request, call) is { } own) return own;
        var query = Values(uri.Query.TrimStart('?'));
        // Each part of the path on its own: a volume's name (local:vztmpl/x.tar) comes escaped, slash and all.
        var parts = uri.AbsolutePath["/api2/json/".Length..].Split('/').Select(Uri.UnescapeDataString).ToArray();
        lock (_gate)
        {
            return (request.Method.Method, parts) switch
            {
                ("GET", ["version"]) => Data(new JsonObject { ["version"] = Version, ["release"] = Version[..Version.LastIndexOf('.')], ["repoid"] = "4cbab754a7da645d" }),
                ("GET", ["nodes"]) => Data(new JsonArray([.. Nodes.Select(n => (JsonNode)n.DeepClone())])),
                ("GET", ["cluster", "resources"]) when query.GetValueOrDefault("type") == "vm" => Data((Lag ? _rows ??= RowsNow() : RowsNow()).DeepClone()),
                ("GET", ["nodes", var node, "storage"]) when node == Node || HasNode(node) => Data(new JsonArray([.. Storages.Select(s => (JsonNode)s.DeepClone())])),
                ("GET", ["nodes", var node, "network"]) when node == Node || HasNode(node) => Data(new JsonArray([.. Bridges.Select(b => (JsonNode)b.DeepClone())])),
                ("GET", ["nodes", var node, "tasks", var upid, "status"]) => TaskStatus(node, upid),
                ("GET", ["nodes", _, "lxc", var id, "config"]) => Find(id) is { } g ? Data(g.Config.DeepClone()) : Missing(id),
                ("GET", ["nodes", _, "lxc", var id, "status", "current"]) => Find(id) is { } g ? Data(Current(g)) : Missing(id),
                ("GET", ["nodes", _, "lxc", var id, "interfaces"]) => Data(Find(id) is { Running: true } g ? Interfaces(g) : null),
                ("POST", ["nodes", _, "lxc", var id, "status", var action]) => Power(id, action, form),
                ("GET", ["nodes", var node, "lxc"]) when node == Node => Data(new JsonArray([.. Guests.Values.Where(g => g.Type == "lxc").OrderBy(g => g.Vmid)
                    .Select(g => (JsonNode)new JsonObject { ["vmid"] = g.Vmid, ["status"] = g.Status, ["name"] = g.Hostname })])),
                ("GET", ["cluster", "nextid"]) => NextId(query),
                ("POST", ["nodes", var node, "lxc"]) when node == Node => Create(form),
                ("PUT", ["nodes", _, "lxc", var id, "config"]) => Configure(id, form),
                ("DELETE", ["nodes", _, "lxc", var id]) => Destroy(id, query),
                ("POST", ["nodes", _, "lxc", var id, "move_volume"]) => Move(id, form),
                ("POST", ["nodes", var node, "storage", var storage, "upload"]) when node == Node => Upload(storage, uploaded),
                ("GET", ["nodes", var node, "storage", var storage, "content"]) when node == Node => Data(new JsonArray([.. Content(storage, query.GetValueOrDefault("content"))
                    .Select(v => (JsonNode)new JsonObject { ["volid"] = v, ["content"] = v.Contains(":vztmpl/", StringComparison.Ordinal) ? "vztmpl" : "rootdir" })])),
                ("DELETE", ["nodes", var node, "storage", var storage, "content", var volume]) when node == Node => DeleteContent(storage, volume),
                _ => Fail(HttpStatusCode.NotImplemented, $"Method '{request.Method} /{path}' not implemented"),
            };
        }
    }

    // ---- What deploys do: create, configure, destroy, move a volume, upload a template, a storage's content ----

    /// <summary>The templates on the template storage ("local:vztmpl/x.tar"), with the size each was uploaded with.</summary>
    public Dictionary<string, long> Templates { get; } = new(StringComparer.Ordinal);

    /// <summary>The disks on the disk storage ("local-lvm:vm-9001-disk-1").</summary>
    public HashSet<string> Disks { get; } = new(StringComparer.Ordinal);

    /// <summary>Numbers another guest takes at the moment a create asks for them: the create finds them in use.</summary>
    public HashSet<int> TakenOnCreate { get; } = [];

    /// <summary>A destroy that leaves its container's own disk behind (its file system still in use), this many times in a row.</summary>
    public int DiskInUse { get; set; }

    /// <summary>What each card address gets from the LAN's DHCP: the same card, the same address.</summary>
    public Dictionary<string, string> Leases { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The environment Proxmox takes from the image a create unpacks: what a create's container starts with.</summary>
    public string ImageEnv { get; set; } = "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";

    private int _leases;

    // The LAN's DHCP: the card's address, the same one each time.
    private string Lease(Guest g)
    {
        var mac = ProxmoxText.PropertyString(g.Config["net0"]?.GetValue<string>(), "name").GetValueOrDefault("hwaddr", "");
        if (!Leases.TryGetValue(mac, out var address)) Leases[mac] = address = $"10.1.1.{160 + ++_leases}";
        return address;
    }

    private HttpResponseMessage NextId(Dictionary<string, string> query)
    {
        var vmid = int.Parse(query["vmid"], CultureInfo.InvariantCulture);
        return Guests.ContainsKey(vmid)
            ? new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                ReasonPhrase = "Parameter verification failed.",
                Content = new StringContent(new JsonObject { ["errors"] = new JsonObject { ["vmid"] = $"guest ID {vmid} is already in use" }, ["message"] = "Parameter verification failed.\n" }.ToJsonString()),
            }
            : Data(vmid);
    }

    private HttpResponseMessage Create(Dictionary<string, string> form)
    {
        var vmid = int.Parse(form["vmid"], CultureInfo.InvariantCulture);
        if (TakenOnCreate.Remove(vmid))
        {
            System(vmid, $"someone-{vmid}", running: false);
            return Fail(HttpStatusCode.InternalServerError, $"unable to create CT {vmid} - CT {vmid} already exists on node '{Node}'");
        }
        if (Guests.ContainsKey(vmid)) return Fail(HttpStatusCode.InternalServerError, $"unable to create CT {vmid} - CT {vmid} already exists on node '{Node}'");
        var template = form["ostemplate"];
        if (!Templates.ContainsKey(template)) return Data(NewTask("vzcreate", vmid, () => { }, $"volume '{template}' does not exist"));
        var rootfs = form["rootfs"];
        var storage = rootfs[..rootfs.IndexOf(':')];
        var size = rootfs[(rootfs.IndexOf(':') + 1)..];
        return Data(NewTask("vzcreate", vmid, () =>
        {
            var disk = $"{storage}:vm-{vmid}-disk-0";
            Disks.Add(disk);
            var guest = new Guest(vmid) { Status = "stopped", Uid = $"uid{vmid}" };
            guest.Config["arch"] = "amd64";
            guest.Config["cmode"] = "console";
            guest.Config["hostname"] = form["hostname"];
            guest.Config["ostype"] = "alpine";
            guest.Config["memory"] = 512;
            guest.Config["swap"] = 512;
            guest.Config["unprivileged"] = int.Parse(form.GetValueOrDefault("unprivileged", "0"), CultureInfo.InvariantCulture);
            guest.Config["onboot"] = int.Parse(form.GetValueOrDefault("onboot", "0"), CultureInfo.InvariantCulture);
            // Proxmox sorts a guest's tags.
            guest.Config["tags"] = string.Join(';', form.GetValueOrDefault("tags", "").Split(';', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
            guest.Config["description"] = form.GetValueOrDefault("description", "");
            guest.Config["net0"] = form["net0"] + ",type=veth";
            guest.Config["rootfs"] = $"{disk},size={size}G";
            guest.Config["entrypoint"] = "/.gitberth/gitberth-agent run";
            guest.Config["env"] = ImageEnv;
            guest.Config["meta"] = $"ctime={1_796_800_000 + vmid},rtime=1,uid=uid{vmid}";
            guest.Config["lxc"] = new JsonArray(new JsonArray("lxc.init.cwd", "/"), new JsonArray("lxc.signal.halt", "SIGPWR"));
            guest.Address = null;
            Guests[vmid] = guest;
        }, TaskExit));
    }

    private HttpResponseMessage Configure(string id, Dictionary<string, string> form)
    {
        if (Find(id) is not { } g) return Missing(id);
        if (form.TryGetValue("env", out var env) && env.Any(c => c is not '\t' and not '\0' && (c < ' ' || c == '\x7f')))
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                ReasonPhrase = "Parameter verification failed.",
                Content = new StringContent(new JsonObject { ["errors"] = new JsonObject { ["env"] = "value does not match the regex pattern" }, ["message"] = "Parameter verification failed.\n" }.ToJsonString()),
            };
        if (form.TryGetValue("description", out var notes) && notes.Length > 8192) return Fail(HttpStatusCode.BadRequest, "Parameter verification failed.");
        foreach (var (key, value) in form)
        {
            if (key.StartsWith("mp", StringComparison.Ordinal) && value.Split(',')[0] is var volume && !volume.Contains(":vm-", StringComparison.Ordinal))
            {
                // storage:size,mp=/path: a new volume of its own.
                var storage = volume[..volume.IndexOf(':')];
                var n = Enumerable.Range(1, 99).First(i => !Disks.Contains($"{storage}:vm-{g.Vmid}-disk-{i}"));
                var disk = $"{storage}:vm-{g.Vmid}-disk-{n}";
                Disks.Add(disk);
                g.Config[key] = $"{disk},{string.Join(',', value.Split(',').Skip(1))},size={volume[(volume.IndexOf(':') + 1)..]}G";
            }
            else if (value.Length == 0)
            {
                g.Config.Remove(key);
            }
            else
            {
                g.Config[key] = key is "memory" or "swap" or "cores" or "onboot" ? int.Parse(value, CultureInfo.InvariantCulture) : value;
            }
        }
        return Data(null);
    }

    private HttpResponseMessage Destroy(string id, Dictionary<string, string> query)
    {
        if (Find(id) is not { } g) return Data(NewTask("vzdestroy", int.Parse(id, CultureInfo.InvariantCulture), () => { }, $"Configuration file 'nodes/{Node}/lxc/{id}.conf' does not exist"));
        if (g.Running) return Data(NewTask("vzdestroy", g.Vmid, () => { }, $"CT {id} is running - destroy failed"));
        var stays = DiskInUse > 0;
        if (stays) DiskInUse--;
        return Data(NewTask("vzdestroy", g.Vmid, () =>
        {
            Guests.Remove(g.Vmid);
            foreach (var disk in DisksOf(g))
                if (!(stays && disk.EndsWith("-disk-0", StringComparison.Ordinal))) Disks.Remove(disk);
            if (query.GetValueOrDefault("destroy-unreferenced-disks") == "1")
                Disks.RemoveWhere(d => d.Contains($":vm-{g.Vmid}-", StringComparison.Ordinal) && !(stays && d.EndsWith("-disk-0", StringComparison.Ordinal)));
        }, stays ? "WARNINGS: 1" : TaskExit));
    }

    private static IEnumerable<string> DisksOf(Guest g) =>
        g.Config.Where(p => p.Key == "rootfs" || p.Key.StartsWith("mp", StringComparison.Ordinal)).Select(p => p.Value!.GetValue<string>().Split(',')[0]);

    private HttpResponseMessage Move(string id, Dictionary<string, string> form)
    {
        if (Find(id) is not { } from) return Missing(id);
        var key = form["volume"];
        var to = Guests.GetValueOrDefault(int.Parse(form["target-vmid"], CultureInfo.InvariantCulture));
        if (to is null) return Fail(HttpStatusCode.InternalServerError, $"Configuration file 'nodes/{Node}/lxc/{form["target-vmid"]}.conf' does not exist");
        if (from.Running || to.Running) return Data(NewTask("move_volume", from.Vmid, () => { }, "CT is running"));
        var target = form["target-volume"];
        return Data(NewTask("move_volume", from.Vmid, () =>
        {
            var value = from.Config[key]!.GetValue<string>();
            var volume = value.Split(',')[0];
            var storage = volume[..volume.IndexOf(':')];
            var n = int.Parse(volume[(volume.LastIndexOf('-') + 1)..], CultureInfo.InvariantCulture);
            var moved = $"{storage}:vm-{to.Vmid}-disk-{n}";
            Disks.Remove(volume);
            Disks.Add(moved);
            from.Config.Remove(key);
            to.Config[target] = moved + value[volume.Length..];
        }, TaskExit));
    }

    // The upload's file name and size, as the multipart form gave them.
    private HttpResponseMessage Upload(string storage, (string Name, long Size, string Content)? file)
    {
        if (file is not { } f) return Fail(HttpStatusCode.BadRequest, "no file");
        if (f.Content != "vztmpl") return Fail(HttpStatusCode.BadRequest, $"content '{f.Content}' isn't vztmpl");
        return Data(NewTask("imgcopy", 0, () => Templates[$"{storage}:vztmpl/{f.Name}"] = f.Size, TaskExit));
    }

    private IEnumerable<string> Content(string storage, string? content) =>
        content == "vztmpl" || storage == "local"
            ? Templates.Keys.Where(t => t.StartsWith(storage + ":", StringComparison.Ordinal)).Order(StringComparer.Ordinal)
            : Disks.Where(d => d.StartsWith(storage + ":", StringComparison.Ordinal)).Order(StringComparer.Ordinal);

    private HttpResponseMessage DeleteContent(string storage, string volume)
    {
        if (Templates.Remove(volume)) return Data(NewTask("imgdel", 0, () => { }, "OK"));
        if (Disks.Contains(volume))
        {
            if (DiskInUse > 0)
            {
                DiskInUse--;
                return Fail(HttpStatusCode.InternalServerError, $"lvremove '{volume}' error: Logical volume contains a filesystem in use.");
            }
            Disks.Remove(volume);
            return Data(null);
        }
        return Fail(HttpStatusCode.InternalServerError, $"volume '{volume}' does not exist");
    }

    // Another node the stand-in lists: its storages and bridges are answered as the main node's.
    private bool HasNode(string node) => Nodes.Any(n => n["node"]?.GetValue<string>() == node);

    private Guest? Find(string id) =>
        int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var vmid) && Guests.TryGetValue(vmid, out var g) && g.Type == "lxc" ? g : null;

    private static HttpResponseMessage Missing(string id) =>
        Fail(HttpStatusCode.InternalServerError, $"Configuration file 'nodes/{Node}/lxc/{id}.conf' does not exist");

    private JsonArray RowsNow() => new([.. Guests.Values.OrderBy(g => g.Vmid).Select(g => (JsonNode)RowOf(g))]);

    private static JsonObject RowOf(Guest g)
    {
        var tags = g.Config["tags"]?.GetValue<string>();
        var row = new JsonObject { ["id"] = $"{g.Type}/{g.Vmid}", ["type"] = g.Type, ["vmid"] = g.Vmid, ["node"] = g.Node };
        if (g.Uid is not null) row["uid"] = g.Uid;
        if (tags is not null) row["tags"] = tags;
        if (g.Unread)
        {
            row["status"] = "unknown";
            return row;
        }
        row["name"] = g.Hostname;
        row["status"] = g.Status;
        row["template"] = g.Template ? 1 : 0;
        row["uptime"] = g.Running ? g.Uptime : 0;
        row["cpu"] = g.Running ? g.Cpu : 0;
        row["maxcpu"] = g.Cores;
        row["mem"] = g.Running ? g.Memory : 0;
        row["memhost"] = 0;
        row["maxmem"] = g.MaxMem;
        row["netin"] = g.Running ? g.NetIn : 0;
        row["netout"] = g.Running ? g.NetOut : 0;
        row["disk"] = 4_853_760;
        row["maxdisk"] = 1_020_702_720;
        return row;
    }

    private static JsonObject Current(Guest g) => new()
    {
        ["status"] = g.Status, ["vmid"] = g.Vmid, ["name"] = g.Hostname, ["type"] = "lxc", ["uptime"] = g.Running ? g.Uptime : 0,
        ["pid"] = g.Running ? 1_665_714 : null, ["cpu"] = g.Running ? g.Cpu : 0, ["cpus"] = g.Cores, ["mem"] = g.Running ? g.Memory : 0,
        ["maxmem"] = g.MaxMem, ["netin"] = g.Running ? g.NetIn : 0, ["netout"] = g.Running ? g.NetOut : 0, ["pressurecpusome"] = "0.00",
        ["ha"] = new JsonObject { ["managed"] = 0 },
    };

    private static JsonArray Interfaces(Guest g)
    {
        var cards = new JsonArray(new JsonObject
        {
            ["name"] = "lo", ["hwaddr"] = "00:00:00:00:00:00", ["inet"] = "127.0.0.1/8", ["inet6"] = "::1/128",
        });
        var mac = ProxmoxText.PropertyString(g.Config["net0"]?.GetValue<string>(), "name").GetValueOrDefault("hwaddr", "").ToLowerInvariant();
        var eth0 = new JsonObject { ["name"] = "eth0", ["hwaddr"] = mac, ["inet6"] = $"fe80::be24:11ff:feda:aa{g.Vmid % 100:D2}/64" };
        if (g.Address is not null) eth0["inet"] = $"{g.Address}/24";
        cards.Add(eth0);
        return cards;
    }

    // A start, stop, shutdown or reboot: a task that does it when it ends (Proxmox answers a guest that isn't there with a
    // task that fails).
    private HttpResponseMessage Power(string id, string action, Dictionary<string, string> form)
    {
        var g = Find(id);
        var type = action switch { "start" => "vzstart", "stop" => "vzstop", "shutdown" => "vzshutdown", "reboot" => "vzreboot", _ => "" };
        if (type.Length == 0) return Fail(HttpStatusCode.NotImplemented, $"Method 'POST {action}' not implemented");
        var vmid = int.Parse(id, CultureInfo.InvariantCulture);
        if (g is null) return Data(NewTask(type, vmid, () => { }, $"Configuration file 'nodes/{Node}/lxc/{id}.conf' does not exist"));
        Action done = action switch
        {
            "start" => () => { g.Status = "running"; g.Uptime = 0; g.Address ??= Lease(g); },
            "reboot" => () => { g.Status = "running"; g.Uptime = 0; },
            _ => () => { g.Status = "stopped"; g.Uptime = 0; },
        };
        return Data(NewTask(type, vmid, done, TaskExit));
    }

    private string NewTask(string type, int vmid, Action done, string exit)
    {
        var upid = $"UPID:{Node}:{0x196799 + ++_upids:X8}:019277D8:6B18F32D:{type}:{vmid}:gitberth@pve!engine:";
        _tasks[upid] = (type, vmid, TaskPolls, done, exit);
        return upid;
    }

    private HttpResponseMessage TaskStatus(string node, string upid)
    {
        if (!_tasks.TryGetValue(upid, out var task)) return Fail(HttpStatusCode.InternalServerError, $"no such task '{upid}'");
        var status = new JsonObject
        {
            ["upid"] = upid, ["node"] = node, ["type"] = task.Type, ["id"] = task.Vmid.ToString(CultureInfo.InvariantCulture), ["user"] = "gitberth@pve",
            ["tokenid"] = "engine", ["pid"] = 1_664_921, ["pstart"] = 26_376_152, ["starttime"] = 1_796_797_229,
        };
        if (task.Polls > 0)
        {
            _tasks[upid] = task with { Polls = task.Polls - 1 };
            status["status"] = "running";
            return Data(status);
        }
        if (task.Exit == "OK" || task.Exit.StartsWith("WARNINGS", StringComparison.Ordinal))
        {
            task.Done();
            _tasks[upid] = task with { Done = () => { } };
        }
        status["status"] = "stopped";
        status["exitstatus"] = task.Exit;
        return Data(status);
    }

    private static Dictionary<string, string> Values(string text)
    {
        var parsed = HttpUtility.ParseQueryString(text);
        return parsed.AllKeys.Where(k => k is not null).ToDictionary(k => k!, k => parsed[k] ?? "", StringComparer.Ordinal);
    }

    /// <summary>Proxmox's answer: {"data": …}.</summary>
    public static HttpResponseMessage Data(JsonNode? data) =>
        new(HttpStatusCode.OK) { Content = new StringContent(new JsonObject { ["data"] = data }.ToJsonString(), Encoding.UTF8, "application/json") };

    /// <summary>Proxmox's failure: its message as the status line's reason and in the body, with the newline it adds.</summary>
    public static HttpResponseMessage Fail(HttpStatusCode status, string message) =>
        new(status)
        {
            ReasonPhrase = message,
            Content = new StringContent(new JsonObject { ["message"] = message + "\n", ["data"] = null }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
}
