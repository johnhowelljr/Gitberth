using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Gitberth.Engines.Proxmox;
using Gitberth.Network;

namespace Gitberth.Tests.Engines.Proxmox;

/// <summary>
/// The Proxmox client: its token in every call, its calls' paths and forms, Proxmox's answers and failures in its own
/// words, task waits, the typed calls over answers shaped like the test server's, and TLS that trusts the pinned
/// certificate alone (over a loopback server with a certificate of the test's own).
/// </summary>
public sealed class ProxmoxApiTests
{
    private readonly ProxmoxStandIn _server = new();

    [Fact]
    public async Task Every_call_signs_in_with_the_token_at_the_servers_api()
    {
        using var api = _server.Api();

        await api.GetAsync("version");
        await api.PostAsync("nodes/pve/lxc/101/status/start", new Dictionary<string, string> { ["a"] = "b c" });

        Assert.All(_server.Authorizations, a => Assert.Equal($"PVEAPIToken={ProxmoxStandIn.TokenId}={ProxmoxStandIn.Secret}", a));
        Assert.All(_server.Authorities, a => Assert.Equal("pve.test:8006", a));
        Assert.Equal("pve.test:8006", api.Address);
    }

    [Fact]
    public async Task A_get_sends_its_values_in_the_query_and_a_post_or_put_as_a_form()
    {
        using var api = _server.Api();
        _server.Answer = (_, _) => ProxmoxStandIn.Data("done");

        await api.GetAsync("/cluster/resources", new Dictionary<string, string> { ["type"] = "vm", ["x"] = "a&b" });
        await api.PostAsync("a", new Dictionary<string, string> { ["k"] = "v w" });
        await api.PutAsync("b", new Dictionary<string, string> { ["env"] = "A=1\0B=2" });
        await api.PostAsync("c");
        await api.DeleteAsync("d", new Dictionary<string, string> { ["purge"] = "1" });
        await api.DeleteAsync("e");

        Assert.Equal(["GET cluster/resources?type=vm&x=a%26b", "POST a", "PUT b", "POST c", "DELETE d?purge=1", "DELETE e"], _server.Calls);
        Assert.Equal("v w", _server.Forms.Single(f => f.Call == "POST a").Form["k"]);
        Assert.Equal("A=1\0B=2", _server.Forms.Single(f => f.Call == "PUT b").Form["env"]);
        Assert.Empty(_server.Forms.Single(f => f.Call == "POST c").Form);
    }

    [Fact]
    public async Task An_answer_is_its_data()
    {
        using var api = _server.Api();

        var version = await api.GetAsync("version");

        Assert.Equal("9.3.1", version?["version"]?.GetValue<string>());
        // A detached copy: it can be kept and changed.
        version!["x"] = 1;
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData("{\"data\":null}", null)]
    [InlineData("[1,2]", null)]
    [InlineData("{\"other\":1}", null)]
    [InlineData("{\"data\":\"UPID:x\"}", "\"UPID:x\"")]
    public async Task An_answer_without_data_is_null(string body, string? data)
    {
        using var api = _server.Api();
        _server.Answer = (_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };

        Assert.Equal(data, (await api.GetAsync("x"))?.ToJsonString());
    }

    [Fact]
    public async Task An_answer_that_isnt_json_is_a_failure()
    {
        using var api = _server.Api();
        _server.Answer = (_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>proxy</html>") };

        var failed = await Assert.ThrowsAsync<EngineException>(() => api.GetAsync("nodes"));

        Assert.Equal(0, failed.Status);
        Assert.Equal("Proxmox at pve.test:8006 answered GET nodes with something that isn't JSON.", failed.Message);
    }

    [Fact]
    public async Task A_failure_is_proxmoxs_own_words_with_its_status()
    {
        using var api = _server.Api();
        _server.Answer = (_, _) => ProxmoxStandIn.Fail(HttpStatusCode.Forbidden, "Permission check failed (/vms/101, VM.Audit)");

        var failed = await Assert.ThrowsAsync<EngineException>(() => api.GetAsync("nodes/pve/lxc/101/config"));

        Assert.Equal(403, failed.Status);
        Assert.Equal("Permission check failed (/vms/101, VM.Audit)", failed.Message);
        Assert.DoesNotContain(ProxmoxStandIn.Secret, failed.Message);
    }

    [Fact]
    public async Task A_guest_that_isnt_there_is_a_404()
    {
        using var api = _server.Api();

        var failed = await Assert.ThrowsAsync<EngineException>(() => api.ConfigAsync("pve", 9099));

        Assert.True(failed.NotFound);
        Assert.Equal("Configuration file 'nodes/pve/lxc/9099.conf' does not exist", failed.Message);
    }

    [Theory]
    // Another 500 stays one.
    [InlineData(500, "hostname lookup 'nope' failed - failed to get address info for: nope: Name or service not known", 500)]
    [InlineData(500, "Configuration file 'nodes/pve/lxc/101.conf' is locked", 500)]
    [InlineData(500, "the Configuration file 'x' does not exist", 500)]
    [InlineData(404, "Configuration file 'nodes/pve/lxc/101.conf' does not exist", 404)]
    public async Task Only_proxmoxs_missing_configuration_is_a_404(int status, string message, int expected)
    {
        using var api = _server.Api();
        _server.Answer = (_, _) => ProxmoxStandIn.Fail((HttpStatusCode)status, message);

        Assert.Equal(expected, (await Assert.ThrowsAsync<EngineException>(() => api.GetAsync("x"))).Status);
    }

    [Fact]
    public async Task A_refused_parameter_is_named_with_why()
    {
        using var api = _server.Api();
        _server.Answer = (_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            ReasonPhrase = "Parameter verification failed.",
            Content = new StringContent("""{"errors":{"bogus":"property is not defined in schema and the schema does not allow additional properties","vmid":"invalid format\n"},"data":null,"message":"Parameter verification failed.\n"}"""),
        };

        var failed = await Assert.ThrowsAsync<EngineException>(() => api.GetAsync("nodes/pve/lxc"));

        Assert.Equal(400, failed.Status);
        Assert.Equal("Parameter verification failed. bogus: property is not defined in schema and the schema does not allow additional properties; vmid: invalid format",
            failed.Message);
    }

    [Theory]
    [InlineData("{\"errors\":{\"a\":\"bad\"},\"data\":null}", "a: bad")]
    [InlineData("{\"data\":null}", "Broken")]
    [InlineData("not json", "Broken")]
    [InlineData("", "Broken")]
    public async Task Without_a_message_the_status_lines_reason_says_why(string body, string expected)
    {
        using var api = _server.Api();
        _server.Answer = (_, _) => new HttpResponseMessage(HttpStatusCode.BadGateway) { ReasonPhrase = "Broken", Content = new StringContent(body) };

        Assert.Equal(expected, (await Assert.ThrowsAsync<EngineException>(() => api.GetAsync("x"))).Message);
    }

    [Theory]
    [InlineData(502, "")]
    // A status without words of its own has no reason unless one's given.
    [InlineData(599, null)]
    public async Task Without_a_reason_either_it_says_none_was_given(int status, string? reason)
    {
        using var api = _server.Api();
        _server.Answer = (_, _) => new HttpResponseMessage((HttpStatusCode)status) { ReasonPhrase = reason, Content = new StringContent("") };

        Assert.Equal("no reason given", (await Assert.ThrowsAsync<EngineException>(() => api.GetAsync("x"))).Message);
    }

    [Theory]
    [InlineData("No ticket")]
    [InlineData("Authentication failed!")]
    public async Task A_refused_token_says_to_check_it_and_never_shows_it(string reason)
    {
        using var api = _server.Api();
        _server.Answer = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized) { ReasonPhrase = reason, Content = new StringContent("") };

        var failed = await Assert.ThrowsAsync<EngineException>(() => api.VersionAsync());

        Assert.Equal(401, failed.Status);
        Assert.Equal($"Proxmox at pve.test:8006 refused the API token ({reason}): check its ID and secret.", failed.Message);
        Assert.DoesNotContain(ProxmoxStandIn.Secret, failed.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("secret")]
    public async Task Without_a_token_nothing_is_sent(string secret)
    {
        using var api = new ProxmoxApi(ProxmoxStandIn.Address, secret.Length == 0 ? ProxmoxStandIn.TokenId : "", secret, ProxmoxStandIn.Fingerprint, _server);

        var failed = await Assert.ThrowsAsync<EngineException>(() => api.VersionAsync());

        Assert.Equal(401, failed.Status);
        Assert.Equal("There's no API token to sign in to Proxmox at pve.test:8006 with: give it again in Settings › Engines.", failed.Message);
        Assert.Empty(_server.Calls);
    }

    [Fact]
    public async Task A_call_that_outlasts_its_time_is_a_failure_and_a_cancelled_one_stays_cancelled()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var api = new ProxmoxApi(ProxmoxStandIn.Address, "a@pam!b", "s", ProxmoxStandIn.Fingerprint, new Hanging()) { Timeout = TimeSpan.FromMilliseconds(50) };

        var late = await Assert.ThrowsAsync<EngineException>(() => api.GetAsync("version"));
        Assert.Equal(0, late.Status);
        Assert.Equal("Proxmox at pve.test:8006 didn't answer within 0.1 seconds.", late.Message);

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        using var patient = new ProxmoxApi(ProxmoxStandIn.Address, "a@pam!b", "s", ProxmoxStandIn.Fingerprint, new Hanging());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => patient.GetAsync("version", ct: cancel.Token));
    }

    [Fact]
    public async Task A_server_out_of_reach_is_a_failure_that_says_so()
    {
        using var api = new ProxmoxApi(ProxmoxStandIn.Address, "a@pam!b", "s", ProxmoxStandIn.Fingerprint,
            new Throwing(new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (pve.test:8006)")));

        var failed = await Assert.ThrowsAsync<EngineException>(() => api.GetAsync("version"));

        Assert.Equal(0, failed.Status);
        Assert.Equal("Couldn't reach Proxmox at pve.test:8006: Connection refused (pve.test:8006)", failed.Message);

        // One that takes no connection within the handler's own limit (its ConnectTimeout, seen once on the test server).
        using var silent = new ProxmoxApi(ProxmoxStandIn.Address, "a@pam!b", "s", ProxmoxStandIn.Fingerprint,
            new Throwing(new TaskCanceledException("The operation was canceled.", new TimeoutException("A connection could not be established within the configured ConnectTimeout."))));
        var unanswered = await Assert.ThrowsAsync<EngineException>(() => silent.GetAsync("version"));
        Assert.Equal((0, "Couldn't reach Proxmox at pve.test:8006: it took no connection in time."), (unanswered.Status, unanswered.Message));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_certificate_that_isnt_the_pinned_one_says_so(bool secureError)
    {
        var refused = secureError
            ? new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established, see inner exception.")
            : new HttpRequestException("The SSL connection could not be established.", new AuthenticationException("The remote certificate was rejected."));
        using var api = new ProxmoxApi(ProxmoxStandIn.Address, "a@pam!b", "s", ProxmoxStandIn.Fingerprint, new Throwing(refused));

        var failed = await Assert.ThrowsAsync<EngineException>(() => api.GetAsync("version"));

        Assert.Equal(0, failed.Status);
        Assert.StartsWith("The certificate Proxmox at pve.test:8006 showed isn't the one pinned when it was added.", failed.Message);
    }

    [Fact]
    public void An_address_that_isnt_one_is_refused()
    {
        Assert.Throws<ArgumentException>(() => new ProxmoxApi("not an address", "a@pam!b", "s", ProxmoxStandIn.Fingerprint, _server));
    }

    [Fact]
    public async Task A_task_is_followed_until_it_ends_well()
    {
        using var api = _server.Api();
        var guest = _server.App(101, "shop", running: false);
        _server.TaskPolls = 3;

        var task = await api.StartAsync("pve", 101);

        Assert.True(task.Succeeded);
        Assert.Equal("vzstart", task.Type);
        Assert.Equal("101", task.Id);
        Assert.Equal("pve", task.Node);
        Assert.True(guest.Running);
        // Asked for, then its status asked until it stopped: three times running, once stopped.
        Assert.Equal(1, _server.Calls.Count(c => c == "POST nodes/pve/lxc/101/status/start"));
        Assert.Equal(4, _server.Calls.Count(c => c.Contains("/tasks/UPID:pve:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_task_with_warnings_ended_well()
    {
        using var api = _server.Api();
        _server.App(101, "shop", running: false);
        _server.TaskExit = "WARNINGS: 2";

        Assert.Equal("WARNINGS: 2", (await api.StartAsync("pve", 101)).ExitStatus);
    }

    [Fact]
    public async Task A_task_that_failed_says_why()
    {
        using var api = _server.Api();
        _server.App(101, "shop", running: false);
        _server.TaskExit = "command 'lxc-start -n 101' failed: exit code 1";

        var failed = await Assert.ThrowsAsync<EngineException>(() => api.StartAsync("pve", 101));

        Assert.Equal(500, failed.Status);
        Assert.Equal("command 'lxc-start -n 101' failed: exit code 1", failed.Message);
    }

    [Fact]
    public async Task A_task_for_a_guest_that_isnt_there_fails_as_a_404()
    {
        using var api = _server.Api();

        // Proxmox answers a start of a guest that isn't there with a task, which fails.
        var failed = await Assert.ThrowsAsync<EngineException>(() => api.StartAsync("pve", 9099));

        Assert.True(failed.NotFound);
        Assert.Equal("Configuration file 'nodes/pve/lxc/9099.conf' does not exist", failed.Message);
    }

    [Fact]
    public async Task A_task_that_ended_without_saying_how_failed()
    {
        using var api = _server.Api();
        var upid = "UPID:pve:00196799:019277D8:6B18F32D:vzstart:101:root@pam:";
        _server.Answer = (_, _) => ProxmoxStandIn.Data(new JsonObject { ["status"] = "stopped" });

        var failed = await Assert.ThrowsAsync<EngineException>(() => api.WaitAsync(upid));

        Assert.Equal("Proxmox's vzstart task failed.", failed.Message);
    }

    [Fact]
    public async Task A_task_still_running_at_its_limit_is_a_failure_and_goes_on_there()
    {
        using var api = _server.Api();
        _server.App(101, "shop", running: false);
        _server.TaskPolls = int.MaxValue;
        var upid = ProxmoxJson.Text(await api.PostAsync("nodes/pve/lxc/101/status/start"));

        var failed = await Assert.ThrowsAsync<EngineException>(() => api.WaitAsync(upid, TimeSpan.FromMilliseconds(30)));

        Assert.Equal(0, failed.Status);
        Assert.Equal("Proxmox's vzstart task for 101 still hadn't ended after 0 seconds; it goes on there.", failed.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("UPID:pve:1:2")]
    [InlineData("TASK:pve:1:2:3:vzstart:101:root@pam:")]
    [InlineData("UPID::1:2:3:vzstart:101:root@pam:")]
    public async Task What_isnt_a_task_isnt_followed(string upid)
    {
        using var api = _server.Api();

        Assert.Equal(0, (await Assert.ThrowsAsync<EngineException>(() => api.WaitAsync(upid))).Status);
        Assert.Null(ProxmoxTask.Parse(upid));
        Assert.Null(ProxmoxTask.Parse(null));
        Assert.Empty(_server.Calls);
    }

    [Fact]
    public async Task A_change_that_didnt_start_a_task_is_a_failure()
    {
        using var api = _server.Api();
        _server.Answer = (_, _) => ProxmoxStandIn.Data(null);
        var failed = await Assert.ThrowsAsync<EngineException>(() => api.RunAsync(HttpMethod.Post, "nodes/pve/lxc/101/status/start"));
        Assert.Equal("Proxmox at pve.test:8006 didn't start a task for POST nodes/pve/lxc/101/status/start.", failed.Message);

        _server.Answer = (_, _) => ProxmoxStandIn.Data("nope");
        failed = await Assert.ThrowsAsync<EngineException>(() => api.RunAsync(HttpMethod.Post, "x"));
        Assert.Equal("Proxmox at pve.test:8006 didn't start a task for POST x (it said nope).", failed.Message);
    }

    [Fact]
    public void A_upid_says_its_node_type_and_guest()
    {
        var task = ProxmoxTask.Parse("UPID:proxmox:00196799:019277D8:6B18F32D:vzstart:9099:gitberth@pve!engine:")!;

        Assert.Equal(("proxmox", "vzstart", "9099"), (task.Node, task.Type, task.Id));
        Assert.False(task.Ended);
        Assert.False(task.Succeeded);
        Assert.False((task with { Status = "running", ExitStatus = "OK" }).Succeeded);
        Assert.True((task with { Status = "stopped", ExitStatus = "OK" }).Succeeded);
        Assert.False((task with { Status = "stopped", ExitStatus = "unable to create CT" }).Succeeded);
        Assert.False((task with { Status = "stopped" }).Succeeded);
    }

    [Fact]
    public async Task The_typed_calls_read_proxmoxs_answers()
    {
        using var api = _server.Api();
        _server.App(101, "shop");
        _server.System(102, "files", running: false, tags: "media;nas");
        _server.Guests[103] = new ProxmoxStandIn.Guest(103) { Type = "qemu", Status = "running", Config = { ["hostname"] = "windows" } };

        var version = await api.VersionAsync();
        Assert.Equal(new ProxmoxVersion("9.3.1", "9.3", "4cbab754a7da645d"), version);

        var node = Assert.Single(await api.NodesAsync());
        Assert.Equal(new ProxmoxNode("pve", "online", 20, 33_396_486_144L, 1_210_000, ProxmoxStandIn.Fingerprint), node);
        Assert.True(node.Online);
        Assert.False((node with { Status = "offline" }).Online);

        var guests = await api.GuestsAsync();
        Assert.Equal([101, 102, 103], guests.Select(g => g.Vmid));
        var shop = guests[0];
        Assert.Equal(["gitberth"], shop.Tags);
        Assert.Equal(new ProxmoxGuest(101, "pve", "lxc", "shop", "running", shop.Tags, false, 3600, 0.25, 1, 41_943_040, 536_870_912, 1_000, 2_000, "uid101", null),
            shop);
        Assert.True(shop.Container);
        Assert.Equal(["media", "nas"], guests[1].Tags);
        Assert.Null(guests[1].Uid);
        Assert.False(guests[2].Container);
        Assert.False((shop with { Template = true }).Container);

        var config = await api.ConfigAsync("pve", 101);
        Assert.Equal("shop", config.Hostname);

        var status = await api.StatusAsync("pve", 101);
        Assert.Equal(new ProxmoxStatus("running", 3600, 1_665_714, 0.25, 1, 41_943_040, 536_870_912, 1_000, 2_000), status);

        var cards = await api.InterfacesAsync("pve", 101);
        Assert.Equal(["lo", "eth0"], cards.Select(c => c.Name));
        Assert.Equal(new ProxmoxInterface("eth0", "BC:24:11:DA:AA:01", "10.1.1.121", 24, "fe80::be24:11ff:feda:aa01", 64), cards[1]);
        Assert.Empty(await api.InterfacesAsync("pve", 102));

        var storages = await api.StoragesAsync("pve");
        Assert.Equal(["local-lvm", "local", "movies"], storages.Select(s => s.Name));
        Assert.True(storages[0].Disks);
        Assert.False(storages[0].Templates);
        Assert.True(storages[1].Templates);
        Assert.Equal(["backup", "import", "vztmpl", "iso"], storages[1].Content);
        Assert.Equal(new ProxmoxStorage("local", "dir", storages[1].Content, true, true, 60_000_000_000L, 100_000_000_000L), storages[1]);

        var bridge = Assert.Single(await api.BridgesAsync("pve"));
        Assert.Equal(new ProxmoxBridge("vmbr0", "bridge", true, "10.1.3.22/16", "nic0"), bridge);
        Assert.Contains("GET nodes/pve/network?type=any_bridge", _server.Calls);
    }

    [Fact]
    public async Task Power_calls_ask_proxmox_as_it_expects()
    {
        using var api = _server.Api();
        var guest = _server.App(101, "shop");

        await api.ShutdownAsync("pve", 101, 20, force: true);
        Assert.False(guest.Running);
        await api.StartAsync("pve", 101);
        await api.RebootAsync("pve", 101, 15);
        Assert.True(guest.Running);
        await api.StopAsync("pve", 101);
        Assert.False(guest.Running);
        await api.StartAsync("pve", 101);
        await api.ShutdownAsync("pve", 101, 600, force: false);

        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "20", ["forceStop"] = "1" }, _server.Forms[0].Form);
        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "15" }, _server.Forms.Single(f => f.Call.EndsWith("/reboot", StringComparison.Ordinal)).Form);
        Assert.Equal(new Dictionary<string, string> { ["timeout"] = "600", ["forceStop"] = "0" }, _server.Forms[^1].Form);
        Assert.Equal(
            ["POST nodes/pve/lxc/101/status/shutdown", "POST nodes/pve/lxc/101/status/start", "POST nodes/pve/lxc/101/status/reboot",
             "POST nodes/pve/lxc/101/status/stop", "POST nodes/pve/lxc/101/status/start", "POST nodes/pve/lxc/101/status/shutdown"],
            _server.Calls.Where(c => c.StartsWith("POST", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("10.1.3.22", "10.1.3.22:8006")]
    [InlineData("10.1.3.22:8006", "10.1.3.22:8006")]
    [InlineData(" https://10.1.3.22:8006/#v1:0:=lxc%2F101 ", "10.1.3.22:8006")]
    [InlineData("HTTP://Proxmox.LAN/api2/json", "proxmox.lan:8006")]
    [InlineData("proxmox.lan:443", "proxmox.lan:443")]
    [InlineData("pve?x", "pve:8006")]
    [InlineData("[FE80::1]:8443", "[fe80::1]:8443")]
    [InlineData("[fe80::1]", "[fe80::1]:8006")]
    [InlineData("fe80::1", "[fe80::1]:8006")]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("pve:0", null)]
    [InlineData("pve:65536", null)]
    [InlineData("pve:x", null)]
    [InlineData("pve:", null)]
    [InlineData("[fe80::1", null)]
    [InlineData("[fe80::1]x", null)]
    [InlineData("[fe80::1]:", null)]
    [InlineData("[pve]:8006", null)]
    [InlineData("not an address", null)]
    [InlineData("a:b:c", null)]
    [InlineData("https://", null)]
    public void An_address_is_kept_as_host_and_port(string? given, string? kept)
    {
        Assert.Equal(kept, ProxmoxApi.NormalizeAddress(given));
    }

    [Theory]
    [InlineData("5A:E1:D6:28:2E:62:17:00:44:ED:C1:2C:D3:C6:E2:96:2F:28:FC:14:65:70:25:7B:3C:56:F8:C7:D8:39:CC:7C")]
    [InlineData("5ae1d6282e62170044edc12cd3c6e2962f28fc146570257b3c56f8c7d839cc7c")]
    [InlineData("sha256 Fingerprint=5A:E1:D6:28:2E:62:17:00:44:ED:C1:2C:D3:C6:E2:96:2F:28:FC:14:65:70:25:7B:3C:56:F8:C7:D8:39:CC:7C")]
    [InlineData(" 5a e1 d6 28 2e 62 17 00 44 ed c1 2c d3 c6 e2 96 2f 28 fc 14 65 70 25 7b 3c 56 f8 c7 d8 39 cc 7c ")]
    [InlineData("5a-e1-d6-28-2e-62-17-00-44-ed-c1-2c-d3-c6-e2-96-2f-28-fc-14-65-70-25-7b-3c-56-f8-c7-d8-39-cc-7c")]
    public void A_fingerprint_is_kept_in_one_form(string given)
    {
        Assert.Equal(ProxmoxStandIn.Fingerprint, ProxmoxApi.NormalizeFingerprint(given));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("5A:E1:D6")]
    [InlineData("5ae1d6282e62170044edc12cd3c6e2962f28fc146570257b3c56f8c7d839cc7")]
    [InlineData("5ae1d6282e62170044edc12cd3c6e2962f28fc146570257b3c56f8c7d839cc7c00")]
    [InlineData("ze1d6282e62170044edc12cd3c6e2962f28fc146570257b3c56f8c7d839cc7c")]
    public void What_isnt_a_fingerprint_is_refused(string? given)
    {
        Assert.Null(ProxmoxApi.NormalizeFingerprint(given));
    }

    [Fact]
    public async Task The_certificate_a_server_shows_is_read_without_trusting_it()
    {
        await using var server = await TlsServer.StartAsync();

        var seen = await ProxmoxApi.ReadCertificateAsync($"127.0.0.1:{server.Port}");

        Assert.Equal(server.Fingerprint, seen.Fingerprint);
        Assert.Equal("CN=pve.test, O=Proxmox Virtual Environment", seen.Subject);
        Assert.Equal("CN=pve.test, O=Proxmox Virtual Environment", seen.Issuer);
        Assert.Equal(server.NotAfter, seen.NotAfter);
    }

    [Fact]
    public async Task The_pinned_certificate_is_trusted_and_no_other()
    {
        await using var server = await TlsServer.StartAsync();

        using (var pinned = new ProxmoxApi($"127.0.0.1:{server.Port}", "a@pam!b", "s", server.Fingerprint))
            Assert.Equal("9.3.1", (await pinned.VersionAsync()).Version);

        using var other = new ProxmoxApi($"127.0.0.1:{server.Port}", "a@pam!b", "s", ProxmoxStandIn.Fingerprint);
        var refused = await Assert.ThrowsAsync<EngineException>(() => other.VersionAsync());
        Assert.StartsWith($"The certificate Proxmox at 127.0.0.1:{server.Port} showed isn't the one pinned", refused.Message);

        using var unreadable = new ProxmoxApi($"127.0.0.1:{server.Port}", "a@pam!b", "s", "not a fingerprint");
        await Assert.ThrowsAsync<EngineException>(() => unreadable.VersionAsync());
    }

    [Fact]
    public async Task A_certificate_that_cant_be_read_is_a_failure()
    {
        // Nothing listens there.
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var refused = await Assert.ThrowsAsync<EngineException>(() => ProxmoxApi.ReadCertificateAsync($"127.0.0.1:{port}"));
        Assert.StartsWith($"Couldn't read the certificate of 127.0.0.1:{port}:", refused.Message);

        // Something listens, and never answers.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var quiet = ((IPEndPoint)silent.LocalEndpoint).Port;
        var late = await Assert.ThrowsAsync<EngineException>(() => ProxmoxApi.ReadCertificateAsync($"127.0.0.1:{quiet}", TimeSpan.FromMilliseconds(200)));
        Assert.Equal($"127.0.0.1:{quiet} didn't answer within 0.2 seconds.", late.Message);

        // Something that isn't an address.
        Assert.Equal("'no address' isn't a server's address.", (await Assert.ThrowsAsync<EngineException>(() => ProxmoxApi.ReadCertificateAsync("no address"))).Message);

        // Cancelled by its caller: stays cancelled.
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProxmoxApi.ReadCertificateAsync($"127.0.0.1:{quiet}", TimeSpan.FromSeconds(30), cancel.Token));
    }

    [Fact]
    public async Task A_server_that_doesnt_speak_tls_is_a_failure()
    {
        // Plain text where TLS was expected: the handshake fails.
        using var plain = new TcpListener(IPAddress.Loopback, 0);
        plain.Start();
        var port = ((IPEndPoint)plain.LocalEndpoint).Port;
        var answering = Task.Run(async () =>
        {
            using var client = await plain.AcceptTcpClientAsync();
            var stream = client.GetStream();
            await stream.WriteAsync("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n"u8.ToArray());
        });

        var failed = await Assert.ThrowsAsync<EngineException>(() => ProxmoxApi.ReadCertificateAsync($"127.0.0.1:{port}"));

        Assert.StartsWith($"Couldn't read the certificate of 127.0.0.1:{port}:", failed.Message);
        await answering;
    }

    /// <summary>An engine that never answers, until its caller gives up.</summary>
    private sealed class Hanging : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Unreachable.");
        }
    }

    /// <summary>A handler that fails every call as <paramref name="failure"/>.</summary>
    private sealed class Throwing(Exception failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromException<HttpResponseMessage>(failure);
    }

    /// <summary>A handler that fails its first <paramref name="failing"/> calls as <paramref name="failure"/>, then answers each with Proxmox's {"data": …}.</summary>
    private sealed class FailingFirst(Exception failure, int failing = 1) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            return Asked.Count <= failing
                ? Task.FromException<HttpResponseMessage>(failure)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":"UPID:pve:1:2:3:vzstart:9000:gitberth@pve!test:"}""") });
        }
    }

    // ---- M6a3: one dropped connection never fails a call ----

    private static Exception NoConnectionInTime() =>
        new TaskCanceledException("The operation was canceled.", new TimeoutException("A connection could not be established within the configured ConnectTimeout."));

    private static Exception Refused() =>
        new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused (pve.test:8006)", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused));

    [Fact]
    public async Task A_call_whose_connection_couldnt_be_made_is_asked_once_more_on_a_new_one_reads_and_changes_alike()
    {
        foreach (var (failure, method) in new[] { (NoConnectionInTime(), "GET"), (Refused(), "GET"), (NoConnectionInTime(), "POST"), (Refused(), "PUT"), (NoConnectionInTime(), "DELETE") })
        {
            var handler = new FailingFirst(failure);
            using var api = new ProxmoxApi(ProxmoxStandIn.Address, "a@pam!b", "s", ProxmoxStandIn.Fingerprint, handler);

            var answer = method switch
            {
                "GET" => await api.GetAsync("nodes/pve/lxc/9000/status/current"),
                "POST" => await api.PostAsync("nodes/pve/lxc/9000/status/start"),
                "PUT" => await api.PutAsync("nodes/pve/lxc/9000/config", new Dictionary<string, string> { ["onboot"] = "1" }),
                _ => await api.DeleteAsync("nodes/pve/lxc/9000"),
            };

            Assert.NotNull(answer);
            Assert.Equal(2, handler.Asked.Count);
            Assert.Equal(1, api.Retried);
        }
    }

    [Fact]
    public async Task A_call_is_asked_again_only_once_and_never_when_the_request_may_have_reached_the_server()
    {
        // Twice without a connection: the call fails, as before, after its second try.
        var twice = new FailingFirst(NoConnectionInTime(), failing: 2);
        using (var api = new ProxmoxApi(ProxmoxStandIn.Address, "a@pam!b", "s", ProxmoxStandIn.Fingerprint, twice))
        {
            var failed = await Assert.ThrowsAsync<EngineException>(() => api.GetAsync("version"));
            Assert.Equal("Couldn't reach Proxmox at pve.test:8006: it took no connection in time.", failed.Message);
            Assert.Equal(2, twice.Asked.Count);
        }
        // A connection that was there and broke while the request went (the socket's error wrapped in an IOException):
        // a change may have been made, so it's never asked again.
        var broken = new FailingFirst(new HttpRequestException(HttpRequestError.ConnectionError, "Error while copying content to a stream.",
            new IOException("Broken pipe", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset))));
        using (var api = new ProxmoxApi(ProxmoxStandIn.Address, "a@pam!b", "s", ProxmoxStandIn.Fingerprint, broken))
        {
            await Assert.ThrowsAsync<EngineException>(() => api.PostAsync("nodes/pve/lxc/9000/status/start"));
            Assert.Single(broken.Asked);
        }
        // The caller's own cancel is never outlived by a second try.
        using var cancel = new CancellationTokenSource();
        var cancelling = new FailingFirst(NoConnectionInTime());
        using (var api = new ProxmoxApi(ProxmoxStandIn.Address, "a@pam!b", "s", ProxmoxStandIn.Fingerprint, cancelling))
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.GetAsync("version", ct: cancel.Token));
            Assert.True(cancelling.Asked.Count <= 1);
        }
    }

    /// <summary>
    /// A TLS server on loopback with a certificate the test makes (self-signed, as Proxmox's own is), answering every
    /// request with GET /version's answer.
    /// </summary>
    private sealed class TlsServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _certificate;
        private readonly CancellationTokenSource _stop = new();
        private Task? _serving;

        private TlsServer()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=pve.test, O=Proxmox Virtual Environment", key, HashAlgorithmName.SHA256);
            var notAfter = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(30), TimeSpan.Zero);
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), notAfter);
            // As a PKCS#12 load, so the key is one the server side can use on every platform.
            _certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
            NotAfter = notAfter.UtcDateTime;
            Fingerprint = string.Join(':', Convert.ToHexString(SHA256.HashData(_certificate.RawData)).Chunk(2).Select(c => new string(c)));
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public string Fingerprint { get; }

        public DateTime NotAfter { get; }

        public static Task<TlsServer> StartAsync()
        {
            var server = new TlsServer();
            server._listener.Start();
            server._serving = Task.Run(server.ServeAsync);
            return Task.FromResult(server);
        }

        private async Task ServeAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }
                _ = Task.Run(() => AnswerAsync(client));
            }
        }

        private async Task AnswerAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var tls = new SslStream(client.GetStream());
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
                    var head = new StringBuilder();
                    var buffer = new byte[4096];
                    while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var n = await tls.ReadAsync(buffer, _stop.Token);
                        if (n == 0) return;
                        head.Append(Encoding.ASCII.GetString(buffer, 0, n));
                    }
                    var body = """{"data":{"version":"9.3.1","release":"9.3","repoid":"4cbab754a7da645d"}}""";
                    await tls.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"), _stop.Token);
                }
                catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException or SocketException)
                {
                    // A client that only wanted the certificate, or one that refused it.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            if (_serving is not null) await _serving;
            _certificate.Dispose();
            _stop.Dispose();
        }
    }
}
