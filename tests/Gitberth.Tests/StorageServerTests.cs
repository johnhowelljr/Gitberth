using System.Diagnostics;
using System.Formats.Tar;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Backup;
using Gitberth.Data;
using Gitberth.Databases;
using Gitberth.Docker;
using Gitberth.MoveIn;
using Gitberth.MoveIn.Hosts;
using Gitberth.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// File storage: the server's docker run, an app's bucket and key made and removed through its admin commands (every value in
/// their environment, never a command line), the variables an app gets, "Anyone can read its files", and what backups take.
/// </summary>
public sealed class StorageServerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-storage-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly GitberthOptions _options;
    private readonly Factory _db;
    private readonly StandInDocker _docker = new();
    private readonly SecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly PolicyHandler _http = new();
    private readonly StorageServer _storage;
    private readonly int _shopId, _farId;
    // What the server's buckets hold, as its usage script would print it.
    private string _usage = "";

    private sealed class Factory(DbContextOptions<GitberthDb> options) : IDbContextFactory<GitberthDb>
    {
        public GitberthDb CreateDbContext() => new(options);
    }

    /// <summary>The server's S3 API as a bucket's policy calls reach it: each request kept, answered 204.</summary>
    private sealed class PolicyHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Auth, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.Method, request.RequestUri!.OriginalString, request.Headers.TryGetValues("Authorization", out var a) ? a.First() : null, body));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    public StorageServerTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new GitberthOptions { DataDir = _dir, OwnContainer = "gitberth" };
        _db = new Factory(new DbContextOptionsBuilder<GitberthDb>().UseSqlite($"Data Source={Path.Combine(_dir, "gitberth.db")}").Options);
        using (var db = _db.CreateDbContext())
        {
            db.Database.EnsureCreated();
            var shop = new AppDefinition { Name = "Shop", Slug = "shop", Owner = "acme", Repo = "shop" };
            var far = new AppDefinition { Name = "Far", Slug = "far", Owner = "acme", Repo = "far", EngineId = "pve" };
            db.Apps.AddRange(shop, far);
            db.SaveChanges();
            (_shopId, _farId) = (shop.Id, far.Id);
        }
        // The server's own commands: the network, its admin API's answers, and the usage script.
        _docker.Answers = a => a switch
        {
            ["network", ..] => new ProcessResult(0, "gitberth\n", ""),
            ["exec", .., "sh", "-c", var script] when script == StorageServer.UsageScript => new ProcessResult(0, _usage, ""),
            ["exec", ..] => new ProcessResult(0, "", ""),
            _ => null,
        };
        var cli = new DockerCli(_options) { Runner = _docker.RunAsync };
        _storage = new StorageServer(cli, _options, _protector, NullLogger<StorageServer>.Instance, _db,
            lanAddress: _ => Task.FromResult("10.1.1.80"), bindIp: _ => Task.FromResult(""), suggestPort: (_, _) => Task.FromResult(7071), http: new Clients(_http));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private DatabaseService Service()
    {
        var cli = new DockerCli(_options) { Runner = _docker.RunAsync };
        var servers = new DatabaseServers(TestEngines.Home(cli: cli), new Services.SettingsService(_db, _protector), _options, NullLogger<DatabaseServers>.Instance);
        return new DatabaseService(_db, TestEngines.Home(cli: cli), _protector, servers, _options, NullLogger<DatabaseService>.Instance, storage: _storage);
    }

    // The docker exec of a bucket's admin script: its arguments and the environment it was given.
    private List<(IReadOnlyList<string> Args, IReadOnlyDictionary<string, string>? Env)> Execs(string script) =>
        _docker.Commands.Select((c, i) => (c, i)).Where(x => x.c is ["exec", .., "sh", "-c", var s] && s == script)
            .Select(x => (x.c, _docker.Environments.GetValueOrDefault(x.i))).ToList();

    [Fact]
    public async Task An_apps_file_storage_is_a_bucket_and_a_key_of_its_own_made_through_the_admin_commands_with_every_value_in_their_environment()
    {
        var done = await Service().AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Storage, "ANYTHING"));
        Assert.True(done.Ok, done.Message);
        Assert.StartsWith("Added file storage, the bucket shop-files.", done.Message);

        // The server: this docker run, its root key by name only, its port the one picked (and kept), its files in its volume.
        var (args, env) = Assert.Single(_docker.Runs);
        Assert.Equal(
        [
            "run", "-d", "--name", "gitberth-storage",
            "--label", "gitberth.helper=storage", "--label", "gitberth.storage-port=7071",
            "--restart", "unless-stopped",
            "--network", "gitberth", "--network-alias", "storage.gitberth.internal",
            "-p", "7071:7070",
            "-v", "gitberth-storage-data:/data",
            "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--memory", "512m", "--cpus", Docker.HelperCpus.Of(2), "--pids-limit", "512",
            "-e", "ROOT_ACCESS_KEY_ID", "-e", "ROOT_SECRET_ACCESS_KEY",
            "--log-opt", "max-size=10m", "--log-opt", "max-file=3",
            "--entrypoint", "sh", StorageServer.Image, "-c", StorageServer.Command,
        ], args);
        Assert.StartsWith("versity/versitygw:v1.12.0@sha256:", StorageServer.Image);
        Assert.Contains("--admin-port 127.0.0.1:7080", StorageServer.Command);
        var root = env!["ROOT_SECRET_ACCESS_KEY"];
        Assert.Equal(40, root.Length);
        Assert.DoesNotContain(args, a => a.Contains(root, StringComparison.Ordinal));
        await using (var db = _db.CreateDbContext())
        {
            Assert.Equal("7071", (await db.Settings.SingleAsync(s => s.Key == StorageServer.PortKey)).Value);
            Assert.DoesNotContain(root, (await db.Settings.SingleAsync(s => s.Key == StorageServer.RootKey)).Value);
        }

        // The bucket and its key: the user made with the role user (its own buckets only), the bucket with it as its owner,
        // every value from the exec's environment, none on its command line.
        var row = (await Service().RowsAsync(_shopId)).Single();
        Assert.Equal((DatabaseKind.Storage, "gitberth-storage", "shop-files", "S3_BUCKET"), (row.Kind, row.Server, row.Name, row.Variable));
        var secret = _protector.TryUnprotect(row.ProtectedPassword);
        Assert.Matches("^GB[A-Z2-7]{18}$", row.Role!);
        Assert.Equal(40, secret.Length);
        var (open, openEnv) = Assert.Single(Execs(StorageServer.OpenScript));
        Assert.Equal(["exec", "-e", "ADMIN_ACCESS_KEY_ID", "-e", "ADMIN_SECRET_ACCESS_KEY", "-e", "ADMIN_ENDPOINT_URL", "-e", "GB_BUCKET", "-e", "GB_ACCESS", "-e", "GB_SECRET",
            "gitberth-storage", "sh", "-c", StorageServer.OpenScript], open);
        Assert.Equal(("shop-files", row.Role, secret, "http://127.0.0.1:7080"), (openEnv!["GB_BUCKET"], openEnv["GB_ACCESS"], openEnv["GB_SECRET"], openEnv["ADMIN_ENDPOINT_URL"]));
        Assert.DoesNotContain(_docker.Commands, c => c.Any(a => a.Contains(secret, StringComparison.Ordinal) || a.Contains(root, StringComparison.Ordinal)));
        Assert.Contains("--role user", StorageServer.OpenScript);
        Assert.Contains("create-bucket --owner \"$GB_ACCESS\" --bucket \"$GB_BUCKET\"", StorageServer.OpenScript);

        // One an app: a second is refused; an app on a server gets none.
        Assert.Equal("It has file storage already, the bucket shop-files.", (await Service().AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Storage, ""))).Message);
        Assert.Equal(DatabaseService.StorageOnServerRefusal, (await Service().AddAsync("gb-far", new DatabaseRequest(DatabaseKind.Storage, ""))).Message);
    }

    [Fact]
    public async Task The_variables_are_s3s_and_the_aws_sdks_with_the_servers_lan_address_and_only_the_secret_key_is_secret()
    {
        await Service().AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Storage, "S3_BUCKET"));
        var row = (await Service().RowsAsync(_shopId)).Single();
        var secret = _protector.TryUnprotect(row.ProtectedPassword);

        var values = await Service().ValuesAsync(_shopId);
        Assert.Equal(StorageServer.VariableNames, values.Select(v => v.Key));
        var map = values.ToDictionary(v => v.Key, v => v.Value);
        Assert.Equal(("http://10.1.1.80:7071", "http://10.1.1.80:7071", "us-east-1", "us-east-1"), (map["S3_ENDPOINT"], map["AWS_ENDPOINT_URL_S3"], map["S3_REGION"], map["AWS_REGION"]));
        Assert.Equal(("shop-files", row.Role, row.Role, "true"), (map["S3_BUCKET"], map["S3_ACCESS_KEY_ID"], map["AWS_ACCESS_KEY_ID"], map["S3_FORCE_PATH_STYLE"]));
        Assert.Equal((secret, secret), (map["S3_SECRET_ACCESS_KEY"], map["AWS_SECRET_ACCESS_KEY"]));
        Assert.Equal(["S3_SECRET_ACCESS_KEY", "AWS_SECRET_ACCESS_KEY"], values.Where(v => v.Secret).Select(v => v.Key));
        Assert.All(values, v => Assert.Equal("its file storage, shop-files", v.From));

        // What the Environment tab and the Databases section list; a name another database has stays that database's.
        await using (var db = _db.CreateDbContext())
        {
            db.ManagedDatabases.Add(new ManagedDatabase { AppId = _shopId, Kind = DatabaseKind.Redis, Server = "gb-shop_redis", Name = "shop-redis", Variable = "AWS_REGION", ProtectedPassword = _protector.Protect("pw") });
            await db.SaveChangesAsync();
        }
        var rows = await Service().RowsAsync(_shopId);
        Assert.Equal(StorageServer.VariableNames.Where(n => n != "AWS_REGION"), DatabaseService.VariablesOf(rows[0], rows, onServer: false));
        Assert.DoesNotContain(await Service().ValuesAsync(_shopId), v => v.Key == "AWS_REGION" && v.From.StartsWith("its file storage", StringComparison.Ordinal));
        // Copy variables gives them as a .env file has them.
        var copied = await Service().ConnectionStringAsync(_shopId, row.Id);
        Assert.Contains("S3_ENDPOINT=http://10.1.1.80:7071\n", copied);
        Assert.Contains($"S3_SECRET_ACCESS_KEY={secret}", copied);
        Assert.Empty(DatabaseUrls.PartNames("S3_BUCKET", DatabaseKind.Storage));
    }

    [Fact]
    public async Task Anyone_can_read_its_files_puts_a_get_only_policy_with_the_root_key_and_off_deletes_it()
    {
        await Service().AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Storage, "S3_BUCKET"));
        var row = (await Service().RowsAsync(_shopId)).Single();
        _usage = "shop-files 2048 3\n";

        var on = await Service().SetPublicAsync(_shopId, row.Id, true);
        Assert.True(on.Ok, on.Message);
        Assert.Equal("Anyone can read its files now, at http://10.1.1.80:7071/shop-files/ and the file's name.", on.Message);
        var put = Assert.Single(_http.Calls);
        Assert.Equal((HttpMethod.Put, "http://127.0.0.1:7071/shop-files?policy="), (put.Method, put.Url));
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=gitberth-", put.Auth);
        Assert.Contains("/us-east-1/s3/aws4_request", put.Auth);
        using (var policy = JsonDocument.Parse(put.Body))
        {
            var statement = Assert.Single(policy.RootElement.GetProperty("Statement").EnumerateArray());
            Assert.Equal(("Allow", "*"), (statement.GetProperty("Effect").GetString(), statement.GetProperty("Principal").GetString()));
            Assert.Equal(["s3:GetObject"], statement.GetProperty("Action").EnumerateArray().Select(a => a.GetString()));
            Assert.Equal(["arn:aws:s3:::shop-files/*"], statement.GetProperty("Resource").EnumerateArray().Select(a => a.GetString()));
        }
        var view = Assert.Single(await Service().ListAsync(_shopId));
        Assert.Equal((true, "http://10.1.1.80:7071/shop-files/", 2048L, 3L, "http://10.1.1.80:7071"), (view.Public, view.PublicUrl, view.SizeBytes, view.Files, view.Host));
        Assert.Equal("File storage", view.KindText);

        var off = await Service().SetPublicAsync(_shopId, row.Id, false);
        Assert.True(off.Ok, off.Message);
        Assert.Equal((HttpMethod.Delete, "http://127.0.0.1:7071/shop-files?policy="), (_http.Calls[^1].Method, _http.Calls[^1].Url));
        Assert.False((await Service().ListAsync(_shopId)).Single().Public);
        // Only file storage has public files.
        Assert.False((await Service().SetPublicAsync(_shopId, row.Id + 100, true)).Ok);
    }

    [Fact]
    public async Task Removing_it_deletes_its_key_and_files_and_an_app_deleted_with_its_data_kept_leaves_a_kept_bucket_settings_can_delete()
    {
        await Service().AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Storage, "S3_BUCKET"));
        var row = (await Service().RowsAsync(_shopId)).Single();
        await Service().SetPublicAsync(_shopId, row.Id, true);

        var removed = await Service().RemoveAsync(_shopId, row.Id, deleteData: true);
        Assert.True(removed.Ok, removed.Message);
        Assert.StartsWith("Deleted its file storage (shop-files) and its files.", removed.Message);
        var (_, env) = Assert.Single(Execs(StorageServer.DeleteScript));
        Assert.Equal(("shop-files", row.Role, "1"), (env!["GB_BUCKET"], env["GB_ACCESS"], env["GB_FILES"]));
        Assert.Contains("rm -rf -- \"/data/buckets/$GB_BUCKET\" \"/data/.meta/$GB_BUCKET\"", StorageServer.DeleteScript);
        Assert.Empty(await Service().RowsAsync(_shopId));
        await using (var db = _db.CreateDbContext())
            Assert.False(await db.Settings.AnyAsync(s => s.Key == StorageServer.PublicKey(row.Id)));

        // Again, then the app deleted without its data: its key goes and its public read is taken back, its files stay.
        await Service().AddAsync("gb-shop", new DatabaseRequest(DatabaseKind.Storage, "S3_BUCKET"));
        var again = (await Service().RowsAsync(_shopId)).Single();
        _http.Calls.Clear();
        await Service().DeleteWithAppAsync(_shopId, deleteData: false);
        Assert.Equal("0", Execs(StorageServer.DeleteScript)[^1].Env!["GB_FILES"]);
        Assert.Equal(HttpMethod.Delete, Assert.Single(_http.Calls).Method);
        await using (var db = _db.CreateDbContext())
            await db.ManagedDatabases.Where(d => d.Id == again.Id).ExecuteDeleteAsync();
        _usage = $"{again.Name} 10 1\nother-files 5 2\n";
        await using (var db = _db.CreateDbContext())
        {
            db.ManagedDatabases.Add(new ManagedDatabase { AppId = _shopId, Kind = DatabaseKind.Storage, Server = StorageServer.Container, Name = "other-files", Role = "GBX", Variable = "S3_BUCKET" });
            await db.SaveChangesAsync();
        }
        var view = await _storage.ViewAsync();
        Assert.Equal([new KeptBucket(again.Name, 10, 1)], view.Kept);
        Assert.Equal((1, new StorageUsage(15, 3), "http://10.1.1.80:7071", true), (view.Buckets, view.Usage, view.Endpoint, view.Running));
        Assert.Equal("An app has other-files: remove it on that app's Databases section.", await _storage.DeleteKeptAsync("other-files"));
        Assert.Null(await _storage.DeleteKeptAsync(again.Name));
        Assert.Equal("1", Execs(StorageServer.DeleteScript)[^1].Env!["GB_FILES"]);
        Assert.Equal("../x isn't a bucket name S3 takes.", await _storage.DeleteKeptAsync("../x"));
    }

    [Fact]
    public void Bucket_names_follow_the_app_and_s3s_rules_and_the_usage_script_is_read_by_bucket()
    {
        Assert.Equal("shop-files", StorageServer.BucketFor("shop", _ => false));
        Assert.Equal("shop-files-3", StorageServer.BucketFor("shop", n => n is "shop-files" or "shop-files-2"));
        Assert.Equal("my-shop-files", StorageServer.BucketFor("My_Shop", _ => false));
        Assert.True(StorageServer.IsBucketName("shop-files"));
        Assert.False(StorageServer.IsBucketName("Shop"));
        Assert.False(StorageServer.IsBucketName("a/b"));
        Assert.False(StorageServer.IsBucketName("shop-files\n"));
        Assert.False(StorageServer.IsBucketName("-x-"));
        Assert.All(Enumerable.Range(0, 20).Select(_ => StorageServer.BucketFor(new string('a', 60), _ => false)), b => Assert.True(StorageServer.IsBucketName(b)));
        Assert.Equal(new Dictionary<string, StorageUsage> { ["shop-files"] = new(1234, 5), ["blog-files"] = new(0, 0) },
            StorageServer.ParseUsage("shop-files 1234 5\nblog-files 0 0\nnot a line\n"));
        Assert.True(StorageServer.IsOurImage(StorageServer.Image));
        Assert.True(StorageServer.IsOurImage("versity/versitygw@" + StorageServer.Image.Split('@')[1]));
        Assert.False(StorageServer.IsOurImage("versity/versitygw:v1.12.0"));
        Assert.Equal(StorageServer.What, HostScanHelper.What(new Dictionary<string, string> { [HostScanHelper.Label] = StorageServer.HelperKind }));
    }

    // The admin scripts as sh runs them: every value from the environment, whatever it holds (spaces, quotes, $, a dash).
    [Fact]
    public async Task The_admin_scripts_pass_each_value_as_one_word_whatever_it_holds()
    {
        if (!OperatingSystem.IsLinux()) return;
        var bin = Path.Combine(_dir, "bin");
        Directory.CreateDirectory(bin);
        var fake = Path.Combine(bin, "versitygw");
        // Prints each argument on a line of its own, between brackets.
        await File.WriteAllTextAsync(fake, "#!/bin/sh\nfor a in \"$@\"; do printf '[%s]\\n' \"$a\"; done\n");
        File.SetUnixFileMode(fake, (UnixFileMode)0b111_101_101);
        var start = new ProcessStartInfo("/bin/sh", ["-c", StorageServer.OpenScript]) { RedirectStandardOutput = true };
        start.Environment["PATH"] = bin + ":/usr/bin:/bin";
        start.Environment["GB_ACCESS"] = "GBKEY";
        start.Environment["GB_SECRET"] = "-a b\"c$d `e`";
        start.Environment["GB_BUCKET"] = "shop-files";
        using var sh = Process.Start(start)!;
        var said = await sh.StandardOutput.ReadToEndAsync();
        await sh.WaitForExitAsync();
        Assert.Contains("[create-user]\n[--access]\n[GBKEY]\n[--secret]\n[-a b\"c$d `e`]\n[--role]\n[user]\n", said);
        Assert.Contains("[create-bucket]\n[--owner]\n[GBKEY]\n[--bucket]\n[shop-files]\n", said);
    }

    [Fact]
    public async Task A_picked_apps_files_come_out_of_the_saved_volume_alone_renamed_into_the_servers_data_and_a_copys_into_its_own_bucket()
    {
        var tar = new MemoryStream();
        await using (var w = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            void Dir(string name) => w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, name));
            void File(string name, string text) => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
            Dir("v/");
            Dir("v/buckets/");
            Dir("v/buckets/shop-files/");
            File("v/buckets/shop-files/photos/a.jpg", "jpeg");
            File("v/buckets/shop-files/.sgwtmp/upload-1", "half");
            File("v/buckets/other-files/b.txt", "not mine");
            File("v/.meta/shop-files/meta/policy", "{}");
            File("v/.meta/shop-files/photos/a.jpg/meta/content-type", "image/jpeg");
            File("v/.meta/other-files/meta/policy", "{}");
            File("v/.iam/users.json", "{\"accessAccounts\":{}}");
            File("v/buckets/shop-files/../../.iam/x", "escape");
        }
        tar.Position = 0;
        var output = new MemoryStream();
        // Both ends as a restore has them: the backup's part and the server's archive are streams that can't seek.
        var picked = await StorageFiles.FilterAsync(new Unseekable(tar), new Dictionary<string, string> { ["shop-files"] = "shop2-files" }, new Unseekable(output), CancellationToken.None);

        Assert.Equal(1, picked.Files["shop-files"]);
        Assert.Equal(["shop-files"], picked.Public);
        output.Position = 0;
        var names = new List<string>();
        var contents = new Dictionary<string, string>();
        await using (var r = new TarReader(output))
            while (await r.GetNextEntryAsync() is { } e)
            {
                names.Add(e.Name);
                if (e.DataStream is { } s) contents[e.Name] = await new StreamReader(s).ReadToEndAsync();
            }
        Assert.Equal(["data/buckets/shop2-files/", "data/buckets/shop2-files/photos/a.jpg", "data/buckets/shop2-files/.sgwtmp/upload-1", "data/.meta/shop2-files/meta/policy",
            "data/.meta/shop2-files/photos/a.jpg/meta/content-type"], names);
        Assert.Equal("jpeg", contents["data/buckets/shop2-files/photos/a.jpg"]);
    }

    [Fact]
    public async Task Backups_list_file_storages_volume_under_gitberths_data_ticked_though_its_server_is_a_helper()
    {
        using var host = new BackupHost();
        host.Engine.AddContainer(StorageServer.Container, StorageServer.Image, "sha256:vgw", volumes: [$"{StorageServer.Volume}:/data"],
            labels: new Dictionary<string, string> { [HostScanHelper.Label] = StorageServer.HelperKind });
        host.Engine.AddContainer("website", "nginx:1", "sha256:nginx", volumes: ["website-data:/usr/share/nginx/html"]);
        var items = await host.Backup().ItemsAsync();

        var files = Assert.Single(items, i => i.Id == BackupInventory.StorageItem);
        Assert.Equal(("File storage", BackupInventory.GitberthItem, true, false), (files.Title, files.Parent, files.Included, files.Required));
        Assert.DoesNotContain(items, i => i.Id == "container:" + StorageServer.Container);
        Assert.Contains(items, i => i.Id == "volume:website-data");
    }

    [Fact]
    public void Vercel_blob_is_a_file_store_the_review_leaves_on_vercel_or_starts_empty_here_as_file_storage()
    {
        var store = VercelSource.BlobStore([new VercelSource.VercelVariable("BLOB_READ_WRITE_TOKEN", "vercel_blob_rw_x", EnvScope.All, true, false, null, "blob-read-write-token", null, false)], "prj_shop");
        Assert.NotNull(store);
        Assert.Equal(("blob", DatastoreKind.Storage, "Vercel Blob", DataChoice.Keep), (store!.Key, store.Kind, store.Name, store.Suggested));
        Assert.Contains("Vercel Blob's files don't come", store.Unreachable);
        Assert.Equal([new DatastoreUse("prj_shop", "BLOB_READ_WRITE_TOKEN")], store.UsedBy);
        Assert.Null(VercelSource.BlobStore([new VercelSource.VercelVariable("API_KEY", "x", EnvScope.All, true, false, null, null, null, false)], "prj_shop"));

        // Copy it here can't be: file storage here starts empty; Keep is kept.
        store.Pick = DataChoice.Copy;
        Assert.Equal(DataChoice.Empty, MoveInService.ChoiceOf(store));
        store.Pick = DataChoice.Keep;
        Assert.Equal(DataChoice.Keep, MoveInService.ChoiceOf(store));
        Assert.Equal(DatabaseKind.Storage, MoveInService.DatabaseKindOf(DatastoreKind.Storage));
        Assert.Equal("file storage", MoveInService.KindWord(DatastoreKind.Storage));
    }

    [Fact]
    public async Task Netlify_blobs_is_on_the_review_once_an_apps_code_uses_it_and_goes_when_none_does()
    {
        // The code: @netlify/blobs among the app's own dependencies, or a package of the repo's it uses.
        var clone = Path.Combine(_dir, "clone");
        Directory.CreateDirectory(Path.Combine(clone, "web"));
        await File.WriteAllTextAsync(Path.Combine(clone, "web", "package.json"), """{"name":"web","dependencies":{"@netlify/blobs":"10.0.0","next":"15.0.0"}}""");
        Assert.Equal(HostDrivers.NetlifyBlobs, HostDrivers.FileStoreIn(HostDrivers.DependenciesInClone(clone, "web")));
        Assert.Null(HostDrivers.FileStoreIn(["next", "@vercel/blob"]));

        var project = Gitberth.Tests.MoveIn.MoveInServiceTests.ShopOn(HostKind.Netlify);
        var web = project.Services[0];
        var code = new Dictionary<string, AppCode> { [web.Key] = new([], FileStore: HostDrivers.NetlifyBlobs) };
        MoveInService.FileStores(project, code);
        var store = Assert.Single(project.Datastores, d => d.Key == MoveInService.NetlifyBlobsKey);
        Assert.Equal((DatastoreKind.Storage, "Netlify Blobs", DataChoice.Keep), (store.Kind, store.Name, store.Suggested));
        Assert.Equal([new DatastoreUse(web.Key, "NETLIFY_BLOBS_CONTEXT")], store.UsedBy);
        Assert.Contains("Netlify Blobs' files don't come", store.Unreachable);
        // Started empty here: S3's variables, and nothing of Netlify's to say it isn't set.
        store.Pick = DataChoice.Empty;
        Assert.EndsWith("from its new file storage at every deploy.", ComesUp.VariablesLine(project, store));
        // Read again, the same store; once no app's code uses it, it goes; never on another host.
        MoveInService.FileStores(project, code);
        Assert.Single(project.Datastores, d => d.Key == MoveInService.NetlifyBlobsKey);
        MoveInService.FileStores(project, new Dictionary<string, AppCode> { [web.Key] = new([]) });
        Assert.DoesNotContain(project.Datastores, d => d.Key == MoveInService.NetlifyBlobsKey);
        var vercel = Gitberth.Tests.MoveIn.MoveInServiceTests.Shop();
        MoveInService.FileStores(vercel, new Dictionary<string, AppCode> { [vercel.Services[0].Key] = new([], FileStore: HostDrivers.NetlifyBlobs) });
        Assert.DoesNotContain(vercel.Datastores, d => d.Key == MoveInService.NetlifyBlobsKey);
    }

    [Fact]
    public void The_review_says_a_blob_store_started_here_gives_s3s_variables_and_not_its_token_and_its_files_dont_come()
    {
        var project = Gitberth.Tests.MoveIn.MoveInServiceTests.Shop();
        var shop = project.Services[0];
        shop.Variables.Add(new MoveVariable { Key = "BLOB_READ_WRITE_TOKEN", Value = "vercel_blob_rw_not_real", Secret = true, PointsAt = "blob" });
        var blob = VercelSource.BlobStore([new VercelSource.VercelVariable("BLOB_READ_WRITE_TOKEN", "x", EnvScope.All, true, false, null, "blob-read-write-token", null, false)], shop.Key)!;
        project.Datastores.Add(blob);
        var token = shop.Variables.Single(v => v.Key == "BLOB_READ_WRITE_TOKEN");

        // Left on Vercel (the suggestion): its token comes over as it is.
        Assert.Equal(DataChoice.Keep, ComesUp.HintOf(project, blob, new Dictionary<string, AppCode>()).Choice);
        blob.Pick = DataChoice.Keep;
        Assert.Null(ComesUp.VariablesLine(project, blob));
        Assert.False(MoveInService.BoundToMovedStore(project, shop, token));

        // Started empty here: S3's variables from the new file storage, the token not set, and a point that its code must change.
        blob.Pick = DataChoice.Empty;
        Assert.Equal("Gitberth sets S3's variables of shop (S3_ENDPOINT, S3_BUCKET, S3_ACCESS_KEY_ID, S3_SECRET_ACCESS_KEY and the AWS SDK's) from its new file storage " +
                     "at every deploy; BLOB_READ_WRITE_TOKEN isn't set here.", ComesUp.VariablesLine(project, blob));
        Assert.True(MoveInService.BoundToMovedStore(project, shop, token));
        Assert.Equal("Not set here: Vercel Blob's files stay where they are, and the app gets its new file storage's S3 variables instead.",
            ComesUp.FromNewDatabase(project, shop, token));
        Assert.Equal((shop, "S3_BUCKET"), MoveInService.GitberthVariable(project, project.Services.Where(s => s.Role != ServiceRole.Cron).ToList(), blob));
        Assert.Contains(ComesUp.Points(project, new Dictionary<string, AppCode>(), []), p => p.Stops && p.Text.StartsWith("Vercel Blob starts as empty file storage here"));
    }
}

/// <summary>A stream read or written straight through, that can't seek or say its length: a pipe's, or a backup's part.</summary>
internal sealed class Unseekable(Stream inner) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
}
