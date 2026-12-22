using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gitberth.Data;
using Gitberth.Docker;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gitberth.Backup;

/// <summary>
/// Saving (IBackupService): the save list with sizes, and a save made while the browser downloads it, straight into the
/// response, nothing on disk but SQLite snapshots for a moment. Order: the manifest, Gitberth's data, the database dumps,
/// the volumes (each one's users paused for exactly its copy), the images only this host has. Every part is compressed
/// and the whole file encrypted (<see cref="BackupWriter"/>). "Stop everything" writes the running containers down first,
/// stops them, saves, and starts exactly those again.
/// </summary>
/// <param name="audit">Where each save's end is recorded (backup.saved, backup.save.failed); none in tests.</param>
/// <param name="home">This host's engine, which a save is of; an app on a server has its data read there (<paramref name="servers"/>).</param>
/// <param name="servers">Apps on servers: each one's data is read through its containers' agents there; none, and only their settings are saved.</param>
/// <param name="protector">Reads the password a server app's Postgres is dumped with (its environment, never its command line).</param>
public sealed partial class BackupService(Engines.HomeEngine home, IDbContextFactory<GitberthDb> dbFactory, GitberthOptions options, ILogger<BackupService> logger,
    Audit.AuditLog? audit = null, Deploy.ServerApps? servers = null, Security.SecretProtector? protector = null)
    : IBackupService
{
    private readonly IBackupEngine _engine = home.Backup;

    /// <summary>How long a save's ticket waits for its download, and its progress is kept after it.</summary>
    public static readonly TimeSpan TicketLife = TimeSpan.FromMinutes(10);

    // How long volumes' sizes are kept before Docker is asked again (it walks every volume to size them).
    private static readonly TimeSpan SizesFor = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, SaveJob> _jobs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _saving = new(1, 1);
    private readonly BackupPaths _paths = new(options);
    private readonly object _sizesGate = new();
    private IReadOnlyDictionary<string, long> _sizes = new Dictionary<string, long>();
    private IReadOnlyDictionary<string, HostPathInfo> _folders = new Dictionary<string, HostPathInfo>();
    private DateTime _sizesAt = DateTime.MinValue;
    private Task? _measuring;

    /// <summary>The automatic backup being made now, for its card's progress line; null between them.</summary>
    internal SaveJob? AutoJob { get; private set; }

    /// <summary>PBKDF2's iterations and the chunk size of new files (fewer and smaller in tests).</summary>
    internal int Iterations { get; init; } = BackupFormat.DefaultIterations;

    internal int ChunkSize { get; init; } = BackupFormat.ChunkBytes;

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Whether a file opened for a save is another than its folder's (<see cref="OpenedElsewhere"/>); a stand-in in tests.</summary>
    internal Func<FileStream, string, bool> Elsewhere { get; init; } = OpenedElsewhere;

    public async Task<IReadOnlyList<BackupItem>> ItemsAsync(CancellationToken ct = default)
    {
        // Sizes come from Docker, which walks every volume: the first list waits a moment for them, later ones use what's
        // known (asked again every two minutes at most). The rest is read each time: an app made a moment ago is listed.
        var measuring = MeasureSizes();
        if (measuring is not null) await Task.WhenAny(measuring, Task.Delay(TimeSpan.FromSeconds(2), ct));
        var inventory = await BackupInventory.ReadAsync(_engine, dbFactory, options, _sizes, DataBytes(), ct, RegistryDigestAsync, _folders, servers is null ? null : servers.ServerName);
        return inventory.Items;
    }

    /// <summary>
    /// An automatic backup: the items <paramref name="choice"/> says (as the save list would tick them), written to
    /// <paramref name="output"/> with <paramref name="key"/> (format 2) as they're made. It waits up to
    /// <paramref name="wait"/> for a save being made to end; one at a time, never two. Returns how it ended (Problem set
    /// when it failed); the key is disposed when it's done.
    /// </summary>
    /// <param name="choose">The items to save, from the list as it is now (a new app is in it).</param>
    internal async Task<SaveProgress> SaveToAsync(Func<IReadOnlyList<BackupItem>, BackupChoice> choose, BackupKey key, string fileName, Stream output,
        TimeSpan wait, CancellationToken ct)
    {
        var now = Time.GetUtcNow().UtcDateTime;
        var job = new SaveJob(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(), new BackupChoice(new HashSet<string>(), false), key, fileName,
            now + TicketLife) { Auto = true, Choose = choose, Wait = wait };
        job.TryClaim();
        AutoJob = job;
        try
        {
            await WriteAsync(job, output, ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // How it ended is in its progress.
        }
        finally
        {
            AutoJob = null;
        }
        return job.Snapshot();
    }

    // How long what registries said about a reference is kept.
    private static readonly TimeSpan RegistryFor = TimeSpan.FromMinutes(30);
    private readonly ConcurrentDictionary<string, (string? Digest, DateTime At)> _registry = new(StringComparer.Ordinal);

    // Whether a registry has the reference (its digest), asked at most every half hour and for 15 s at most: a registry
    // that doesn't answer leaves the image saved whole, which always restores.
    private async Task<string?> RegistryDigestAsync(string reference, CancellationToken ct)
    {
        if (_registry.TryGetValue(reference, out var known) && DateTime.UtcNow - known.At < RegistryFor) return known.Digest;
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(15));
        string? digest;
        try
        {
            digest = await _engine.RegistryDigestAsync(reference, timer.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            digest = null;
        }
        _registry[reference] = (digest, DateTime.UtcNow);
        return digest;
    }

    public async Task<SaveTicket> StartSaveAsync(BackupChoice choice, string passphrase, CancellationToken ct = default)
    {
        Security.Rights.Demand(Security.Act.Backups);
        if (choice?.Included is null) throw new ArgumentException("Choose what to save.", nameof(choice));
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length < BackupFormat.MinPassphrase)
            throw new ArgumentException($"The passphrase needs {BackupFormat.MinPassphrase} characters at least.", nameof(passphrase));
        Prune();
        // The key is made now (PBKDF2 takes a moment on purpose) and only it is kept, until the download ends or the ticket expires.
        var key = await Task.Run(() => BackupKey.ForNewFile(passphrase, Iterations, ChunkSize), ct);
        var now = Time.GetUtcNow().UtcDateTime;
        string host;
        try
        {
            host = BackupInventory.Str(await _engine.InfoAsync(ct), "Name");
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TimeoutException or IOException)
        {
            host = "";
        }
        var file = $"gitberth-backup-{FileWord(host)}{now.ToString("yyyy-MM-dd-HHmm", CultureInfo.InvariantCulture)}{BackupFormat.Extension}";
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var job = new SaveJob(id, choice, key, file, now + TicketLife);
        _jobs[id] = job;
        return new SaveTicket(id, file, job.ExpiresAt);
    }

    public SaveProgress? Progress(string ticketId)
    {
        Prune();
        return _jobs.TryGetValue(ticketId, out var job) ? job.Snapshot() : null;
    }

    /// <summary>The ticket, once: a second download of it, or one after it expired, gets nothing.</summary>
    internal SaveJob? Claim(string ticketId)
    {
        Prune();
        return _jobs.TryGetValue(ticketId, out var job) && job.Key is not null && job.TryClaim() ? job : null;
    }

    /// <summary>Whether a save is being written now.</summary>
    internal bool Saving => _saving.CurrentCount == 0;

    /// <summary>
    /// The save itself, written to <paramref name="output"/> as it's made. A failure ends it (the file is then unusable,
    /// and refused when read) and says why in the job's progress. What it stopped or paused is started or unpaused again
    /// whatever happens.
    /// </summary>
    internal async Task WriteAsync(SaveJob job, Stream output, CancellationToken ct)
    {
        if (!await _saving.WaitAsync(job.Wait, ct))
        {
            // Lost to another save: this one's key goes now, and its progress says why.
            const string busy = "Another save is being made. Wait for it to end, then save again.";
            job.Key?.Dispose();
            job.Key = null;
            job.Finish(busy, Time.GetUtcNow().UtcDateTime + TicketLife);
            throw new InvalidOperationException(busy);
        }
        var stopped = new List<string>();
        var stoppedListed = false;
        // Apps on servers a save that stops everything stopped there (held for their files), by app: started again at its end.
        var held = new Dictionary<int, (string Name, IAsyncDisposable Hold)>();
        var stopAll = job.Choice.StopEverything;
        try
        {
            var key = job.Key ?? throw new InvalidOperationException("This save's ticket has expired. Save again.");
            job.Report("Reading what's on this host", null);
            // An automatic backup has nobody to wait for sizes: the host folders are measured now (a big one stays out
            // unless the owner ticked it).
            if (job.Auto && MeasureSizes() is { } measuring) await measuring.WaitAsync(HostFolders.MeasureFor + TimeSpan.FromSeconds(30), ct);
            var inventory = await BackupInventory.ReadAsync(_engine, dbFactory, options, _sizes, DataBytes(), ct, RegistryDigestAsync, _folders, servers is null ? null : servers.ServerName);
            if (job.Choose is { } choose)
            {
                job.Choice = choose(inventory.Items);
                stopAll = job.Choice.StopEverything;
            }
            var chosen = inventory.Items.Where(i => i.Required || job.Choice.Included.Contains(i.Id)).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);

            var containers = inventory.Containers.Values.Where(c => chosen.Contains(c.Item)).ToList();
            var saved = containers.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            var dumps = inventory.Databases.Values
                .Where(d => chosen.Contains("database:" + d.Container) && saved.Contains(d.Container) && d.CanDump && !stopAll).ToList();
            var dumped = dumps.SelectMany(d => d.DataVolumes).ToHashSet(StringComparer.Ordinal);
            var volumes = inventory.Volumes.Values
                .Where(v => chosen.Contains(v.Item) && !dumped.Contains(v.Volume.Name))
                .Select(v => v.Volume).OrderBy(v => v.Name, StringComparer.Ordinal).ToList();
            var images = inventory.Images.Values.Where(i => i.Item is { } item && chosen.Contains(item)).Select(i => i.Image).ToList();
            var folders = inventory.Folders.Values.Where(f => chosen.Contains(f.Item)).Select(f => f.Folder).OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
            foreach (var folder in folders) folder.Part = HostFolders.PartName(folder.Path);

            // Apps on servers: what of each can be read there, now (one that can't says why, and the rest is saved all the same).
            job.Report("Reading the apps on servers", null);
            var onServers = await ServerCopiesAsync(chosen, ct);
            foreach (var problem in onServers.Select(c => c.Saved.Problem).OfType<string>())
            {
                job.Notes.Add(problem);
                logger.LogWarning("Save: {Problem}", problem);
            }

            // Postgres servers are saved a database at a time: what each holds, and who dumps each, is read before the manifest says it.
            var apart = await PostgresApartAsync(dumps, job, ct);
            // MySQL and MariaDB servers too: their accounts, then each database as its app's own user (root for one no app has).
            var mysqlApart = await MySqlApartAsync(dumps, job, ct);
            foreach (var (container, mine) in mysqlApart) apart[container] = mine.Saved;
            // MongoDB servers too: their apps' users, then each database as its app's own user (the admin for one no app has).
            var mongoApart = await MongoApartAsync(dumps, job, ct);
            foreach (var (container, mine) in mongoApart) apart[container] = mine.Saved;

            // ---- The manifest: everything the restore needs to know, first.
            var manifest = await ManifestAsync(inventory, chosen, containers, dumps, apart, volumes, images, stopAll, ct);
            manifest.Format = manifest.Databases.Any(d => d.MongoApart is not null) ? BackupFormat.MongoApart
                : manifest.Databases.Any(d => d.MySqlApart is not null) ? BackupFormat.MySqlApart
                : manifest.Databases.Any(d => d.Apart is not null) ? BackupFormat.DatabasesApart : key.Header.Version;
            manifest.HostFolders = folders;
            var dataParts = DataParts(chosen.Contains(BackupInventory.LogsItem));
            manifest.DataParts = dataParts.Select(p => p.Part).ToList();
            manifest.Plan = RestorePlanner.Steps(manifest);
            if (onServers.Count > 0) manifest.AppsOnServers = onServers.Select(c => c.Saved).ToList();
            job.Total = 1 + dataParts.Count + dumps.Count + volumes.Count + folders.Count + images.Count + onServers.Sum(c => c.Files.Count + (c.Dump is null ? 0 : 1));

            // ---- Stop everything: the list first, so a restart in the middle still starts them again.
            if (stopAll)
            {
                job.Report("Stopping every container", null);
                var running = inventory.Inspects.Where(c => BackupInventory.Running(c.Value) && c.Key != inventory.SelfName
                        && !HostScanHelper.IsHelper(BackupInventory.Labels(c.Value), c.Key))
                    .Select(c => c.Key).ToList();
                await WriteListAsync(_paths.StoppedList, running, ct);
                stoppedListed = true;
                foreach (var name in running)
                {
                    // On the list before Docker is asked, and asked to the end: a stop cut short is started again too.
                    stopped.Add(name);
                    await _engine.StopContainerAsync(name, StopSeconds(inventory.Inspects[name]), CancellationToken.None);
                    ct.ThrowIfCancellationRequested();
                }
                // Apps on servers too: each stopped there cleanly, and started held when its files are to be read (its agent
                // answers, its app doesn't run); its databases keep running, with nothing of it writing to them.
                foreach (var copy in onServers)
                {
                    if (copy is not { Deploys: not null, App: { } app }) continue;
                    job.Report("Stopping every container", $"{copy.Name} on {copy.Saved.Server}");
                    if (await servers!.HoldForSaveAsync(app, copy.Vmid, copy.Files.Any(f => f.Ref.Member is null), ct) is { } hold) held[app.Id] = (copy.Name, hold);
                    else
                        job.Notes.Add($"{copy.Name} was busy on {copy.Saved.Server} (a deploy or a move), so it wasn't stopped for this save: its files were copied "
                            + "with it paused for each copy, and its database dumped while it ran.");
                }
            }

            using var writer = new BackupWriter(output, key);
            job.Writer = writer;
            job.Report("Saving", "the manifest");
            await writer.WritePartAsync(BackupPartKind.Manifest, "manifest.json", 0, new MemoryStream(manifest.ToBytes()), ct);
            job.Done++;

            // ---- Gitberth's data: SQLite snapshots (consistent while it runs), its keys, Compose releases and deploy logs.
            job.Report("Gitberth's data", null);
            foreach (var (part, path, folder) in dataParts)
            {
                job.Report("Gitberth's data", part);
                // Compose's folders hold its apps' relative binds, which their containers write: those are paused while
                // they're walked, so none can swap a folder for a link to Gitberth's own data on the way.
                if (folder && part == "data/compose")
                    await writer.WritePartAsync(BackupPartKind.DataFolder, part, 0, (sink, token) => TarComposeAsync(inventory, path, sink, token), ct);
                else if (folder) await writer.WritePartAsync(BackupPartKind.DataFolder, part, 0, (sink, token) => TarFolderAsync(path, sink, token), ct);
                else await WriteSnapshotAsync(writer, part, path, ct);
                job.Done++;
            }

            // ---- Database servers, dumped with their own tools while they keep serving: a Postgres a database at a time.
            foreach (var dump in dumps)
            {
                job.Report("Databases", "database " + dump.Container);
                if (mongoApart.TryGetValue(dump.Container, out var mongoSave))
                {
                    await WriteMongoApartAsync(writer, dump, mongoSave, job, ct);
                    job.Done++;
                    continue;
                }
                if (mysqlApart.TryGetValue(dump.Container, out var mySave))
                {
                    await WriteMySqlApartAsync(writer, dump, mySave, job, ct);
                    job.Done++;
                    continue;
                }
                if (apart.TryGetValue(dump.Container, out var server) && server.Apart is { } each)
                {
                    await WriteApartAsync(writer, dump, server, each, job, ct);
                    job.Done++;
                    continue;
                }
                await writer.WritePartAsync(BackupPartKind.Dump, "dump/" + dump.Container, 0, async (sink, token) =>
                {
                    var r = await _engine.ExecAsync(dump.Container, BackupInventory.DumpCommand(dump), BackupInventory.DumpEnv(dump), null, sink, token);
                    if (!r.Ok) throw new BackupSaveException($"The dump of {dump.Container} failed (exit code {r.ExitCode}): {FirstLine(r.StdErr) ?? "it said nothing"}");
                }, ct);
                job.Done++;
            }

            // ---- Volumes, through a helper of Gitberth's own image; what uses each is paused for exactly its copy.
            if (volumes.Count > 0 || folders.Count > 0)
            {
                var image = inventory.SelfName is { } self ? BackupInventory.Str(inventory.Inspects[self], "Image") : null;
                if (string.IsNullOrEmpty(image))
                    throw new BackupSaveException("Volumes are copied by a helper of Gitberth's own image, and Gitberth isn't running in a container here.");
                foreach (var volume in volumes)
                {
                    job.Report("Volumes", "volume " + volume.Name);
                    await CopyVolumeAsync(writer, volume.Part!, volume.Name + ":/v:ro", "/v", c => UsesVolume(c, volume.Name), image, inventory, ct);
                    job.Done++;
                }

                // ---- Host folders, the same way: mounted read-only in the helper, their users paused for the copy.
                foreach (var folder in folders)
                {
                    job.Report("Host folders", "folder " + folder.Path);
                    await CopyVolumeAsync(writer, folder.Part!, folder.Path + ":/h:ro", "/h", c => UsesFolder(c, folder.Path), image, inventory, ct,
                        BackupPartKind.HostFolder);
                    job.Done++;
                }
            }

            // ---- Apps on servers: each volume's files through its container's agent there (its app paused for exactly the copy,
            // as this host's are), its own Postgres dumped while it serves (pg_dumpall, as this host's), its own Redis's files.
            // With everything stopped, each was stopped there with this host's containers, its files read with its container
            // held (its agent answers, its app doesn't run); it starts again with them.
            foreach (var copy in onServers)
            {
                foreach (var f in copy.Files)
                {
                    job.Report("Apps on servers", $"{copy.Name}: {f.Path} on {copy.Saved.Server}");
                    await using (var tar = copy.App is { } app && held.ContainsKey(app.Id) && f.Ref.Member is null
                                     ? await Deploy.ServerApps.ReadHeldAsync(copy.Deploys!, f.Ref, f.Vmid, f.Path, TimeSpan.FromSeconds(60), ct)
                                     : await copy.Deploys!.ReadFilesAsync(f.Ref, f.Vmid, f.Path, pauseApp: true, ct))
                        await writer.WritePartAsync(BackupPartKind.Volume, f.Part, 0, tar, ct);
                    job.Done++;
                }
                if (copy.Dump is { } dump)
                {
                    job.Report("Apps on servers", $"{copy.Name}: its Postgres on {copy.Saved.Server}");
                    await writer.WritePartAsync(BackupPartKind.Dump, dump.Part, 0, async (sink, token) =>
                    {
                        var r = await copy.Deploys!.ExecAsync(dump.Ref, dump.Vmid, dump.Command, dump.Env, null, sink, token);
                        if (!r.Ok)
                            throw new BackupSaveException($"The dump of {copy.Name}'s Postgres on {copy.Saved.Server} failed (exit code {r.ExitCode}): {FirstLine(r.StdErr) ?? "it said nothing"}");
                    }, ct);
                    job.Done++;
                }
            }

            // ---- Images only this host has, as docker save writes them.
            foreach (var image in images)
            {
                job.Report("Images", "image " + (image.Tags.FirstOrDefault() ?? image.Id));
                await using (var tar = await _engine.SaveImagesAsync(image.Tags.Count > 0 ? image.Tags : [image.Id], ct))
                    await writer.WritePartAsync(BackupPartKind.Image, image.Part!, image.Bytes ?? 0, tar, ct);
                job.Done++;
            }

            await writer.FinishAsync(ct);
            job.Finish(null, Time.GetUtcNow().UtcDateTime + TicketLife);
            logger.LogInformation("Saved a backup: {Parts} parts, {Bytes} bytes", job.Total, writer.BytesWritten);
            if (!job.Auto) Audited(job, stopAll, null);
        }
        catch (Exception ex)
        {
            var why = ex switch
            {
                OperationCanceledException when job.Auto => "Gitberth stopped in the middle of it.",
                OperationCanceledException => "The download was stopped, so the save ended.",
                BackupSaveException or InvalidOperationException => ex.Message,
                _ => "The save failed: " + ex.Message,
            };
            job.Finish(why, Time.GetUtcNow().UtcDateTime + TicketLife);
            if (ex is not OperationCanceledException) logger.LogWarning(ex, "A save failed");
            if (!job.Auto) Audited(job, stopAll, why);
            throw;
        }
        finally
        {
            job.Key?.Dispose();
            job.Key = null;
            // The list goes once every container on it runs again; one that won't start stays on it for the next start.
            if (stoppedListed && await BringBackAsync(stopped, start: true)) TryDelete(_paths.StoppedList);
            foreach (var (name, hold) in held.Values)
                try
                {
                    await hold.DisposeAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    job.Notes.Add($"{name} didn't start on its server again after the save: {ex.Message.TrimEnd('.')}. Start it in Gitberth.");
                    logger.LogWarning(ex, "Save: {App} didn't start on its server again", name);
                }
            _saving.Release();
        }
    }

    // An app on a server as a save reads it: what the manifest says of it, and where each of its parts is read from there.
    private sealed record ServerCopy(string Name, SavedServerApp Saved, Engines.IEngineDeploys? Deploys, List<ServerFiles> Files, ServerDump? Dump,
        AppDefinition? App = null, int Vmid = 0);

    private sealed record ServerFiles(Engines.ServerAppRef Ref, int Vmid, string Path, string Part);

    private sealed record ServerDump(Engines.ServerAppRef Ref, int Vmid, IReadOnlyList<string> Command, IReadOnlyDictionary<string, string>? Env, string Part);

    /// <summary>
    /// The chosen apps on servers, each as its server has it now: its running container's volumes, its own Postgres (dumped)
    /// and Redis (its files). One whose server isn't in Settings › Engines, doesn't answer, or whose containers there don't
    /// run, says why in a sentence (only its settings are saved then), and the rest of the save goes on.
    /// </summary>
    private async Task<List<ServerCopy>> ServerCopiesAsync(HashSet<string> chosen, CancellationToken ct)
    {
        List<AppDefinition> apps;
        List<ManagedDatabase> rows;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            apps = (await db.Apps.AsNoTracking().Where(a => a.EngineId != null && a.ParentAppId == null).OrderBy(a => a.Name).ToListAsync(ct))
                .Where(a => chosen.Contains("app:" + a.Id.ToString(CultureInfo.InvariantCulture))).ToList();
            var ids = apps.Select(a => a.Id).ToList();
            rows = await db.ManagedDatabases.AsNoTracking().Where(d => ids.Contains(d.AppId)).OrderBy(d => d.Id).ToListAsync(ct);
        }
        var copies = new List<ServerCopy>();
        foreach (var app in apps)
        {
            var id = app.Id.ToString(CultureInfo.InvariantCulture);
            var saved = new SavedServerApp { AppId = app.Id, Engine = app.EngineId!, Server = servers?.ServerName(app) ?? app.EngineId! };
            if (servers is null)
            {
                saved.Problem = $"{app.Name}'s data on {saved.Server} can't be read by this Gitberth: only its settings are saved.";
                copies.Add(new ServerCopy(app.Name, saved, null, [], null));
                continue;
            }
            try
            {
                if (servers.Server(app.EngineId) is null)
                    throw new InvalidOperationException($"{app.Name} runs on {saved.Server}, which isn't in Settings › Engines any more: only its settings are saved.");
                var deploys = servers.Of(app)!.Value.Deploys;
                saved.Server = deploys.Name;
                var r = await servers.RefAsync(app, ct);
                var current = (await deploys.ContainersAsync(r, ct)).Where(c => c.Name == Engines.ServerNames.Current(app.Slug))
                    .OrderByDescending(c => c.Running).ThenByDescending(c => c.Volumes.Count).FirstOrDefault();
                if (current is not { Running: true })
                    throw new InvalidOperationException(current is null
                        ? $"{app.Name} has no container on {deploys.Name} yet, so it has no data there: only its settings are saved."
                        : $"{app.Name} is stopped on {deploys.Name}, and a stopped container's files can't be read there: only its settings are saved. Start it, then save again.");
                var files = new List<ServerFiles>();
                foreach (var (v, i) in current.Volumes.OrderBy(v => v.Key, StringComparer.Ordinal).Select((v, i) => (v, i)))
                {
                    var part = $"server/{id}/files{i.ToString(CultureInfo.InvariantCulture)}";
                    saved.Volumes.Add(new SavedServerFiles(v.Path, part));
                    files.Add(new ServerFiles(r, current.Vmid, v.Path, part));
                }
                ServerDump? dump = null;
                foreach (var row in rows.Where(d => d.AppId == app.Id))
                {
                    var member = Databases.DatabaseService.MemberOf(row.Kind);
                    var mine = r with { Member = member };
                    var what = Databases.DatabaseService.KindText(row.Kind);
                    var c = (await deploys.ContainersAsync(mine, ct)).OrderByDescending(c => c.Running).ThenByDescending(c => c.Volumes.Count).FirstOrDefault();
                    if (c is not { Running: true })
                        throw new InvalidOperationException($"{app.Name}'s {what} on {deploys.Name} {(c is null ? "isn't there" : "is stopped")}, so its data can't be read: only its settings are saved.");
                    if (row.Kind == DatabaseKind.Postgres)
                    {
                        var user = row.Role ?? row.Name;
                        IReadOnlyList<string> command = ["pg_dumpall", "-U", user];
                        var password = protector?.TryUnprotect(row.ProtectedPassword);
                        saved.Postgres = new SavedServerFiles("", $"server/{id}/postgres", string.Join(' ', command));
                        dump = new ServerDump(mine, c.Vmid, command, password is { Length: > 0 } p ? new Dictionary<string, string> { ["PGPASSWORD"] = p } : null, saved.Postgres.Part);
                    }
                    else if (c.Volumes.OrderBy(v => v.Key, StringComparer.Ordinal).FirstOrDefault() is { } data)
                    {
                        saved.Redis = new SavedServerFiles(data.Path, $"server/{id}/redis");
                        files.Add(new ServerFiles(mine, c.Vmid, data.Path, saved.Redis.Part));
                    }
                }
                copies.Add(new ServerCopy(app.Name, saved, deploys, files, dump, app, current.Vmid));
            }
            catch (Exception ex) when (ex is Network.EngineException or InvalidOperationException or HttpRequestException or TimeoutException or DockerApiException
                                           or NotSupportedException)
            {
                saved.Volumes.Clear();
                (saved.Postgres, saved.Redis) = (null, null);
                saved.Problem = ex is InvalidOperationException && ex.Message.Contains("only its settings are saved", StringComparison.Ordinal)
                    ? ex.Message
                    : $"{saved.Server} didn't answer, so {app.Name}'s data there isn't in this backup, only its settings: {ex.Message.TrimEnd('.')}.";
                copies.Add(new ServerCopy(app.Name, saved, null, [], null));
            }
        }
        return copies;
    }

    // The save's end in the audit log: what was saved, whether everything was stopped for it, and its size.
    private void Audited(SaveJob job, bool stopAll, string? problem)
    {
        var progress = job.Snapshot();
        audit?.Record(new Audit.AuditEntry(problem is null ? "backup.saved" : "backup.save.failed",
            problem is null ? $"Saved a backup: {job.FileName}." : $"A save didn't end: {Audit.AuditLog.Clean(problem, 300)?.TrimEnd('.')}.")
        {
            Outcome = problem is null ? Audit.AuditOutcome.Succeeded : Audit.AuditOutcome.Failed,
            Target = job.FileName,
            Changes =
            [
                new("Items", null, job.Choice.Included.Count.ToString(CultureInfo.InvariantCulture)),
                new("Stop everything", null, stopAll ? "yes" : "no"),
                new("Bytes", null, progress.BytesWritten.ToString(CultureInfo.InvariantCulture)),
                .. job.Notes.Count > 0 ? new[] { new Audit.AuditChange("Not saved", null, Audit.AuditLog.Clean(string.Join(" ", job.Notes), 300)) } : [],
            ],
        });
    }

    private async Task<BackupManifest> ManifestAsync(BackupInventory inventory, HashSet<string> chosen, List<SavedContainer> containers,
        List<DatabasePlan> dumps, IReadOnlyDictionary<string, SavedDatabase> apart, List<SavedVolume> volumes, List<SavedImage> images, bool stopAll,
        CancellationToken ct)
    {
        var info = await _engine.InfoAsync(ct);
        string? migration;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            migration = (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault();
        var dumpedBy = dumps.ToDictionary(d => d.Container, StringComparer.Ordinal);
        foreach (var image in images) image.Part = "image/" + image.Id;
        foreach (var volume in volumes) volume.Part = "volume/" + volume.Name;
        var saved = containers.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var networks = containers.SelectMany(c => (c.Inspect["NetworkSettings"]?["Networks"] as JsonObject ?? []).Select(n => n.Key)).ToHashSet(StringComparer.Ordinal);
        var created = containers.Where(c => c.How != ComesBack.Deploy).Select(c => BackupInventory.Str(c.Inspect, "Image")).ToHashSet(StringComparer.Ordinal);
        return new BackupManifest
        {
            GitberthVersion = AppVersion.Number,
            LastMigration = migration,
            SavedAt = Time.GetUtcNow().UtcDateTime,
            Host = BackupInventory.Str(info, "Name"),
            Architecture = BackupInventory.Str(info, "Architecture"),
            DockerVersion = await _engine.EngineVersionAsync(ct),
            DockerApi = (await _engine.ApiVersionAsync(ct)).ToString(2),
            StoppedEverything = stopAll,
            Items = inventory.Items.Where(i => chosen.Contains(i.Id)).ToList(),
            Apps = inventory.Apps.Where(a => chosen.Contains("app:" + a.Id.ToString(CultureInfo.InvariantCulture))).ToList(),
            Containers = containers.Select(c => new SavedContainer
            {
                Name = c.Name, Inspect = c.Inspect, Image = c.Image, Item = c.Item,
                How = dumpedBy.ContainsKey(c.Name) ? ComesBack.Database : c.How,
                // Running when saved, or before "stop everything" stopped it.
                Running = c.Running,
            }).ToList(),
            Volumes = inventory.Volumes.Values.Select(v => v.Volume)
                .Where(v => volumes.Contains(v) || dumps.Any(d => d.DataVolumes.Contains(v.Name)) || v.Users.Any(saved.Contains))
                .OrderBy(v => v.Name, StringComparer.Ordinal).ToList(),
            Databases = dumps.Select(d => apart.GetValueOrDefault(d.Container)
                ?? new SavedDatabase(d.Container, d.Engine, d.User, string.Join(' ', BackupInventory.DumpCommand(d)), "dump/" + d.Container, d.DataVolumes)).ToList(),
            Images = inventory.Images.Values.Select(i => i.Image).Where(i => created.Contains(i.Id)).ToList(),
            Networks = inventory.Networks.Where(n => networks.Contains(n.Name)).ToList(),
        };
    }

    // Gitberth's own data, by part: its databases (snapshots), then its keys, Compose releases and deploy logs (tars).
    // [builder B, logs that last] The apps' logs (a snapshot of logs.db) only when "App logs" was ticked.
    private List<(string Part, string Path, bool Folder)> DataParts(bool logs)
    {
        var parts = new List<(string, string, bool)>();
        foreach (var file in logs ? BackupPaths.AllDataFiles : BackupPaths.DataFiles)
            if (File.Exists(Path.Combine(options.DataDir, file))) parts.Add(("data/" + file, Path.Combine(options.DataDir, file), false));
        foreach (var folder in BackupPaths.DataFolders)
            if (Directory.Exists(Path.Combine(options.DataDir, folder))) parts.Add(("data/" + folder, Path.Combine(options.DataDir, folder), true));
        return parts;
    }

    // SQLite's online backup into a file of its own (consistent while Gitberth writes), streamed, then removed.
    private async Task WriteSnapshotAsync(BackupWriter writer, string part, string path, CancellationToken ct)
    {
        Directory.CreateDirectory(_paths.BackupDir);
        var snapshot = Path.Combine(_paths.BackupDir, "snapshot-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant() + ".db");
        try
        {
            await Task.Run(() =>
            {
                Snapshot(path, snapshot);
                // The day's salts and the visitors' hashes never go into a backup.
                if (Path.GetFileName(path) == Analytics.AnalyticsStore.FileName) Analytics.AnalyticsStore.ForBackup(snapshot);
            }, ct);
            await using var file = new FileStream(snapshot, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
            await writer.WritePartAsync(BackupPartKind.DataFile, part, file.Length, file, ct);
        }
        finally
        {
            TryDelete(snapshot);
        }
    }

    /// <summary>A consistent copy of a SQLite database, by SQLite's backup API.</summary>
    internal static void Snapshot(string source, string target)
    {
        using (var from = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        using (var to = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Pooling = false }.ToString()))
        {
            from.Open();
            to.Open();
            // The backup API doesn't wait for a lock by itself: it would fail at once ("database is locked") when another
            // connection holds the file a moment, as the last one to close does while it writes the log into it (audit.db's
            // and uptime.db's stores close theirs after every call). It waits as long as any of Gitberth's commands does.
            using (var wait = from.CreateCommand())
            {
                wait.CommandText = "PRAGMA busy_timeout = 30000";
                wait.ExecuteNonQuery();
            }
            from.BackupDatabase(to);
        }
    }

    // A path's name in a save: under the data folder, with / between its parts. On Linux a \\ is a character of a name like
    // any other, so it stays one: made a /, a file a container named ..\\..\\gitberth.db would climb out of its folder in a
    // restore (the security review of 2026-12-17).
    private string EntryName(string path)
    {
        var name = Path.GetRelativePath(options.DataDir, path);
        return OperatingSystem.IsWindows() ? name.Replace('\\', '/') : name;
    }

    // A folder as a tar, its entries named under the data folder (keys/…, compose/…), modes kept. Each file is read for the
    // length it had when its entry began (a deploy log still being written can't spoil the tar). Compose's empty working
    // folder (.run) isn't data.
    private async Task TarFolderAsync(string folder, Stream sink, CancellationToken ct)
    {
        await using var tar = new TarWriter(sink, TarEntryFormat.Pax, leaveOpen: true);
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        await WalkAsync(tar, root, RealPath(root), new DirectoryInfo(folder), ct);
    }

    /// <summary>
    /// Compose's folders (data/compose) as a tar, an app's folder at a time, with the running containers that write into
    /// that folder through a bind paused for its walk alone (<see cref="WhileWritersStillAsync"/>): a huge file in one app's
    /// folder keeps no other app paused (the security review of 2026-12-17). Its relative binds (./uploads) are folders of
    /// Gitberth's own data, which the walk reads in Gitberth's container: a container that swapped one of its folders for a
    /// link to /data on the way would put Gitberth's keys and database in the save, under its own folder, for a restore to
    /// give it. A paused one can't.
    /// </summary>
    private async Task TarComposeAsync(BackupInventory inventory, string folder, Stream sink, CancellationToken ct)
    {
        await using var tar = new TarWriter(sink, TarEntryFormat.Pax, leaveOpen: true);
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        var real = RealPath(root);
        var dir = new DirectoryInfo(root);
        await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, EntryName(dir.FullName) + "/") { Mode = ModeOf(dir, "755"), ModificationTime = dir.LastWriteTimeUtc }, ct);
        foreach (var entry in dir.EnumerateFileSystemInfos())
        {
            if (entry is not DirectoryInfo { LinkTarget: null } app) await EntryAsync(tar, real, entry, ct);
            else if (EntryName(app.FullName) != "compose/.run") await WhileWritersStillAsync(inventory, "compose/" + app.Name, () => WalkAsync(tar, root, real, app, ct), ct);
        }
    }

    // A folder's tree into the tar, from start (under root, whose real path is real).
    private async Task WalkAsync(TarWriter tar, string root, string real, DirectoryInfo start, CancellationToken ct)
    {
        var stack = new Stack<DirectoryInfo>([start]);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            // A folder that became a link since it was listed isn't walked into: it would lead out of this one.
            if (dir.FullName.TrimEnd(Path.DirectorySeparatorChar) != root && dir.LinkTarget is not null) continue;
            var name = EntryName(dir.FullName);
            if (name == "compose/.run") continue;
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, name + "/") { Mode = ModeOf(dir, "755"), ModificationTime = dir.LastWriteTimeUtc }, ct);
            foreach (var entry in dir.EnumerateFileSystemInfos())
                if (entry is DirectoryInfo { LinkTarget: null } sub) stack.Push(sub);
                else await EntryAsync(tar, real, entry, ct);
        }
    }

    // One entry that isn't a folder walked into: a link as a link, an empty file never opened (a pipe, a device or a socket
    // says 0 too, and opening a pipe nobody writes to never returns), a file read for the length it had when its entry began,
    // once what was opened is sure to be under the folder (real, its real path).
    private async Task EntryAsync(TarWriter tar, string real, FileSystemInfo entry, CancellationToken ct)
    {
        var entryName = EntryName(entry.FullName);
        if (entry.LinkTarget is { } target)
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.SymbolicLink, entryName) { LinkName = target, Mode = ModeOf(entry, "777") }, ct);
        else if (entry is FileInfo { Length: 0 } empty)
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, entryName) { Mode = ModeOf(empty, "644"), ModificationTime = empty.LastWriteTimeUtc }, ct);
        else if (entry is FileInfo file)
        {
            await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 128 * 1024, useAsync: true);
            // The file, or a folder on its way, swapped for a link since it was listed: what was opened is another's (Gitberth's
            // keys, say), and isn't saved (the security review of 2026-12-17).
            if (Elsewhere(stream, real))
            {
                logger.LogWarning("Save: {File} led out of its folder when it was opened (a link put in its place since it was listed), so it isn't saved", file.FullName);
                return;
            }
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, entryName)
            {
                Mode = ModeOf(file, "644"), ModificationTime = file.LastWriteTimeUtc, DataStream = new FixedLengthStream(stream, stream.Length),
            }, ct);
        }
    }

    /// <summary>
    /// Whether a file opened for a save is another than the folder's: the path the kernel has for it (/proc/self/fd) isn't
    /// under <paramref name="real"/>, the folder's real path. Linux's alone, where Gitberth runs.
    /// </summary>
    internal static bool OpenedElsewhere(FileStream stream, string real)
    {
        if (!OperatingSystem.IsLinux()) return false;
        var opened = new FileInfo("/proc/self/fd/" + stream.SafeFileHandle.DangerousGetHandle().ToInt64().ToString(CultureInfo.InvariantCulture)).LinkTarget;
        return opened is null || !(opened == real || opened.StartsWith(real.TrimEnd('/') + "/", StringComparison.Ordinal));
    }

    /// <summary>A path with each link on its way followed, as realpath(3) gives it (what the kernel names a file opened under it by).</summary>
    internal static string RealPath(string path)
    {
        var pending = new Stack<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse());
        var at = "";
        var hops = 0;
        while (pending.Count > 0)
        {
            var part = pending.Pop();
            if (part == ".") continue;
            if (part == "..")
            {
                at = at.Length == 0 ? "" : at[..at.LastIndexOf('/')];
                continue;
            }
            var next = at + "/" + part;
            // A link: what it leads to goes in its place (40 at most, as the kernel's own limit for a path).
            if (new FileInfo(next).LinkTarget is { } target && ++hops <= 40)
            {
                foreach (var p in target.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse()) pending.Push(p);
                if (target.StartsWith('/')) at = "";
                continue;
            }
            at = next;
        }
        return at.Length == 0 ? "/" : at;
    }

    /// <summary>
    /// A walk of a folder of Gitberth's data (<paramref name="under"/>, compose/&lt;app&gt;), with every running container that
    /// writes into it through a bind paused for exactly that walk, and unpaused whatever happens.
    /// </summary>
    private async Task WhileWritersStillAsync(BackupInventory inventory, string under, Func<Task> save, CancellationToken ct)
    {
        var own = (inventory.SelfName is { } self ? BackupInventory.DataSource(inventory.Inspects[self], options.DataDir) : null) ?? options.DataDir;
        var compose = own.TrimEnd('/') + "/" + under.Trim('/') + "/";
        bool Writes(JsonObject inspect) => (inspect["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Any(m =>
            BackupInventory.Str(m, "Type") == "bind" && m["RW"]?.GetValueKind() != System.Text.Json.JsonValueKind.False
            && (BackupInventory.Str(m, "Source").TrimEnd('/') + "/").StartsWith(compose, StringComparison.Ordinal));
        var writers = new List<string>();
        foreach (var name in inventory.Inspects.Where(c => c.Key != inventory.SelfName && Writes(c.Value)).Select(c => c.Key))
            if (await _engine.InspectContainerAsync(name, ct) is { } now && BackupInventory.Running(now) && !BackupInventory.Paused(now))
            {
                // One in Docker's restart back-off can't be paused: the save goes on without, as it did before the pause.
                if (BackupInventory.Restarting(now)) logger.LogWarning("{Container} is restarting, so it isn't paused while Compose's folders are saved", name);
                else writers.Add(name);
            }
        if (writers.Count == 0)
        {
            await save();
            return;
        }
        var paused = new List<string>();
        await WriteListAsync(_paths.PausedList, writers, ct);
        try
        {
            foreach (var writer in writers)
            {
                // On the list before Docker is asked, and asked to the end: a pause cut short is undone too.
                paused.Add(writer);
                await _engine.PauseContainerAsync(writer, CancellationToken.None);
                ct.ThrowIfCancellationRequested();
            }
            await save();
        }
        finally
        {
            // The list goes once every container on it runs again; one that won't unpause stays on it for the next start.
            if (await BringBackAsync(paused, start: false)) TryDelete(_paths.PausedList);
        }
    }

    private static UnixFileMode ModeOf(FileSystemInfo entry, string fallback) =>
        OperatingSystem.IsWindows() ? (UnixFileMode)Convert.ToInt32(fallback, 8) : File.GetUnixFileMode(entry.FullName);

    // A volume's (or a host folder's) files through a helper with it at /v (or /h), read-only: made and never started where
    // the engine's archive keeps owners, else started and read by tar in it (VolumeFiles). Its running users are paused for
    // exactly that copy, and unpaused whatever happens.
    private async Task CopyVolumeAsync(BackupWriter writer, string part, string bind, string at, Func<JsonObject, bool> uses, string image,
        BackupInventory inventory, CancellationToken ct, BackupPartKind kind = BackupPartKind.Volume)
    {
        var helper = $"{HostScanHelper.NamePrefix}backup-{Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant()}";
        var archive = (await home.ReadCanAsync(ct)).HasFlag(Engines.EngineCan.ArchiveKeepsOwners);
        await _engine.CreateContainerAsync(helper, archive ? HelperBody(image, bind) : VolumeFiles.Running(HelperBody(image, bind)), ct);
        var paused = new List<string>();
        var pausedListed = false;
        try
        {
            // Started before anything's paused, so the pause lasts the copy alone.
            if (!archive) await _engine.StartContainerAsync(helper, ct);
            // What runs now (a "stop everything" save stopped them all; something may have started or stopped since the list).
            var users = new List<string>();
            foreach (var name in inventory.Inspects.Where(c => c.Key != inventory.SelfName && uses(c.Value)).Select(c => c.Key))
                if (await _engine.InspectContainerAsync(name, ct) is { } now && BackupInventory.Running(now) && !BackupInventory.Paused(now))
                {
                    // One in Docker's restart back-off can't be paused (Docker refuses): copied as it is, not failing every save.
                    if (BackupInventory.Restarting(now)) logger.LogWarning("{Container} is restarting, so it isn't paused while {Part} is copied", name, part);
                    else users.Add(name);
                }
            if (users.Count > 0)
            {
                await WriteListAsync(_paths.PausedList, users, ct);
                pausedListed = true;
                foreach (var user in users)
                {
                    // On the list before Docker is asked, and asked to the end: a pause cut short is undone too.
                    paused.Add(user);
                    await _engine.PauseContainerAsync(user, CancellationToken.None);
                    ct.ThrowIfCancellationRequested();
                }
            }
            await using var files = archive ? await _engine.GetArchiveAsync(helper, at, ct) : VolumeFiles.TarOut(_engine, helper, at, ct);
            await writer.WritePartAsync(kind, part, 0, files, ct);
        }
        finally
        {
            // The list goes once every container on it runs again; one that won't unpause stays on it for the next start.
            if (pausedListed && await BringBackAsync(paused, start: false)) TryDelete(_paths.PausedList);
            try
            {
                await _engine.RemoveContainerAsync(helper, force: true, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Couldn't remove the helper {Helper}", helper);
            }
        }
    }

    /// <summary>
    /// A helper container's create body: Gitberth's own image, never started, no network, the volume bound, and a tmpfs at
    /// the image's own /data so Docker makes no anonymous volume for it (see <see cref="HostFolders.OwnDataTmpfs"/>).
    /// </summary>
    internal static JsonObject HelperBody(string image, string bind)
    {
        var host = new JsonObject { ["Binds"] = new JsonArray(bind), ["NetworkMode"] = "none" };
        if (HostFolders.OwnDataTmpfs([bind]) is { } tmpfs) host["Tmpfs"] = tmpfs;
        return new()
        {
            ["Image"] = image,
            ["User"] = "0:0",
            ["Labels"] = new JsonObject { [HostScanHelper.Label] = "backup" },
            ["NetworkDisabled"] = true,
            ["HostConfig"] = host,
        };
    }

    private static bool UsesVolume(JsonObject inspect, string volume) =>
        (inspect["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Any(m => BackupInventory.Str(m, "Type") == "volume" && BackupInventory.Str(m, "Name") == volume);

    // A container that bind-mounts the folder, or something in it, or a folder it's in.
    private static bool UsesFolder(JsonObject inspect, string path) =>
        (inspect["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Any(m => BackupInventory.Str(m, "Type") == "bind"
            && HostFolders.Clean(BackupInventory.Str(m, "Source")) is { } source && (HostFolders.Under(source, path) || HostFolders.Under(path, source)));

    // Its own stop timeout, else Docker's 10 s (a database 60 s: it flushes first).
    private static int StopSeconds(JsonObject inspect) =>
        inspect["Config"]?["StopTimeout"] is JsonValue v && v.TryGetValue<int>(out var seconds) ? seconds
        : Services.ContainerService.IsDatabase(BackupInventory.Str(inspect["Config"], "Image"), inspect["Config"]) ? 60 : 10;

    /// <summary>
    /// Starts (or unpauses) each again, whatever the save's own token says. True once every one is back: one that's gone,
    /// or (Docker's 409) isn't paused, counts as back; its list may then go.
    /// </summary>
    private async Task<bool> BringBackAsync(IReadOnlyList<string> names, bool start)
    {
        var all = true;
        foreach (var name in names)
            try
            {
                if (start) await _engine.StartContainerAsync(name, CancellationToken.None);
                else await _engine.UnpauseContainerAsync(name, CancellationToken.None);
            }
            catch (DockerApiException ex) when (ex.NotFound || !start && ex.Status == 409)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                all = false;
                logger.LogWarning(ex, "Couldn't {Action} {Container} again after the save; it's tried again when Gitberth starts", start ? "start" : "unpause", name);
            }
        return all;
    }

    /// <summary>
    /// At start: the containers a save stopped or paused and couldn't start or unpause again (Gitberth stopped in the
    /// middle) are started or unpaused now; each list goes once all its containers are back.
    /// </summary>
    public async Task RecoverAsync(CancellationToken ct)
    {
        // The helpers a copy left (made and never started, or running sleep where tar copies: Podman): they'd keep their volume in use.
        foreach (var c in await _engine.ListAllAsync(ct))
            if (c.Labels.TryGetValue(HostScanHelper.Label, out var kind) && kind is "backup" or "restore" or AutoDestinations.HelperKind)
                try
                {
                    await _engine.RemoveContainerAsync(c.Id, force: true, ct);
                }
                catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TimeoutException or IOException)
                {
                    logger.LogWarning(ex, "Couldn't remove the helper {Helper} a save or restore left", c.Name);
                }
        foreach (var (list, start) in new[] { (_paths.PausedList, false), (_paths.RestorePausedList, false), (_paths.StoppedList, true) })
        {
            if (!File.Exists(list)) continue;
            List<string> names;
            try
            {
                names = JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(list, ct)) ?? [];
            }
            catch (JsonException)
            {
                names = [];
            }
            var back = new List<string>();
            var all = true;
            foreach (var name in names)
                try
                {
                    if (await _engine.InspectContainerAsync(name, ct) is not { } c) continue;
                    if (start ? BackupInventory.Running(c) : !BackupInventory.Paused(c)) continue;
                    back.Add(name);
                    logger.LogWarning("{Container} was {What} by a save that didn't end; it's {Again} again", name, start ? "stopped" : "paused", start ? "started" : "unpaused");
                }
                catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TimeoutException or IOException)
                {
                    all = false;
                    logger.LogWarning(ex, "Couldn't look at {Container} after a save", name);
                }
            if (back.Count > 0 && !await BringBackAsync(back, start)) all = false;
            if (all) TryDelete(list);
        }
    }

    internal static async Task WriteListAsync(string path, IReadOnlyList<string> names, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(names), ct);
    }

    // Volumes' sizes, asked of Docker in the background at most every two minutes, and the host folders containers mount,
    // measured by a helper; the task while one is asked.
    private Task? MeasureSizes()
    {
        lock (_sizesGate)
        {
            if (_measuring is { IsCompleted: false }) return _measuring;
            if (DateTime.UtcNow - _sizesAt < SizesFor) return null;
            _sizesAt = DateTime.UtcNow;
            return _measuring = Task.Run(async () =>
            {
                try
                {
                    _sizes = await _engine.VolumeSizesAsync(CancellationToken.None);
                }
                catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TimeoutException or IOException or JsonException)
                {
                    logger.LogDebug(ex, "Docker didn't size the volumes");
                }
                try
                {
                    _folders = await MeasureFoldersAsync(CancellationToken.None);
                }
                catch (Exception ex) when (ex is DockerApiException or HttpRequestException or TimeoutException or IOException or JsonException)
                {
                    logger.LogDebug(ex, "The host folders couldn't be measured");
                }
            });
        }
    }

    // Every bind source a container (Gitberth aside) mounts that may be saved, looked at by one helper of Gitberth's own
    // image: a folder and its size, or not a folder. None outside a container (there's no own image to run).
    private async Task<IReadOnlyDictionary<string, HostPathInfo>> MeasureFoldersAsync(CancellationToken ct)
    {
        if (options.OwnContainer is not { } self || await _engine.InspectContainerAsync(self, ct) is not { } me
            || BackupInventory.Str(me, "Image") is not { Length: > 0 } image) return new Dictionary<string, HostPathInfo>();
        var ownData = BackupInventory.DataSource(me, options.DataDir);
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var c in await _engine.ListAllAsync(ct))
            if (c.Id != BackupInventory.Str(me, "Id") && !HostScanHelper.IsHelper(c.Labels, c.Name) && await _engine.InspectContainerAsync(c.Id, ct) is { } inspect)
                foreach (var (path, _) in BackupInventory.BindSources(inspect, ownData))
                    paths.Add(path);
        return await HostFolders.MeasureAsync(_engine, image, [.. paths], HostFolders.MeasureFor, ct);
    }

    // What Gitberth's own data takes on disk, roughly.
    private long? DataBytes()
    {
        try
        {
            long total = 0;
            foreach (var file in BackupPaths.DataFiles)
                foreach (var suffix in new[] { "", "-wal" })
                    if (new FileInfo(Path.Combine(options.DataDir, file + suffix)) is { Exists: true } f) total += f.Length;
            foreach (var folder in BackupPaths.DataFolders)
                if (Directory.Exists(Path.Combine(options.DataDir, folder)))
                    total += new DirectoryInfo(Path.Combine(options.DataDir, folder)).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Tickets nobody downloaded, and finished saves' progress, go when they expire; a key with them.
    private void Prune()
    {
        var now = Time.GetUtcNow().UtcDateTime;
        foreach (var (id, job) in _jobs)
            if (job.ExpiresAt < now && !job.Running && _jobs.TryRemove(id, out _))
            {
                job.Key?.Dispose();
                job.Key = null;
            }
    }

    private static string FileWord(string host)
    {
        var word = new string(host.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(40).ToArray());
        return word.Length > 0 ? word + "-" : "";
    }

    private static string? FirstLine(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Why a save stopped, in one sentence the owner reads (never a secret).</summary>
public sealed class BackupSaveException(string message) : Exception(message);

/// <summary>
/// Exactly <paramref name="length"/> bytes of a file being written meanwhile: what it grew by after is left out, and what
/// it lost is read as zeros, so a tar entry's size always matches its data.
/// </summary>
internal sealed class FixedLengthStream(Stream inner, long length) : Stream
{
    private long _position;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var want = (int)Math.Min(buffer.Length, length - _position);
        if (want <= 0) return 0;
        var n = await inner.ReadAsync(buffer[..want], ct);
        if (n == 0)
        {
            buffer.Span[..want].Clear();
            n = want;
        }
        _position += n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var want = (int)Math.Min(count, length - _position);
        if (want <= 0) return 0;
        var n = inner.Read(buffer, offset, want);
        if (n == 0)
        {
            Array.Clear(buffer, offset, want);
            n = want;
        }
        _position += n;
        return n;
    }

    // Only where it is already (a writer asking): it's read once, from its start.
    public override long Seek(long offset, SeekOrigin origin)
    {
        var to = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => length + offset };
        if (to != _position) throw new NotSupportedException("This stream is read once, from its start.");
        return _position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>One save: its ticket, its key until it's written, and its progress.</summary>
internal sealed class SaveJob(string id, BackupChoice choice, BackupKey key, string fileName, DateTime expiresAt)
{
    private int _claimed;
    private string _phase = "Waiting for the download";
    private string? _current;
    private string? _problem;
    private bool _done;

    public string Id { get; } = id;
    public BackupChoice Choice { get; set; } = choice;
    public BackupKey? Key { get; set; } = key;

    /// <summary>An automatic backup: no download, no ticket; it waits its turn (<see cref="Wait"/>) and records its own end.</summary>
    public bool Auto { get; init; }

    /// <summary>An automatic backup's items, chosen from the list as it is when it starts.</summary>
    public Func<IReadOnlyList<BackupItem>, BackupChoice>? Choose { get; init; }

    /// <summary>How long it waits for a save being made to end (none for a download).</summary>
    public TimeSpan Wait { get; init; } = TimeSpan.Zero;
    public string FileName { get; } = fileName;
    public DateTime ExpiresAt { get; private set; } = expiresAt;
    public BackupWriter? Writer { get; set; }
    public int Total { get; set; }
    public int Done { get; set; }

    /// <summary>What it couldn't save and why, a sentence each (an app on a server that didn't answer): the rest of it is saved.</summary>
    public List<string> Notes { get; } = [];

    public bool Running => _claimed == 1 && !_done;

    public bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;

    public void Report(string phase, string? current)
    {
        _phase = phase;
        _current = current;
    }

    public void Finish(string? problem, DateTime keepUntil)
    {
        if (Writer is { } w) _bytes = w.BytesWritten;
        _problem = problem;
        _phase = problem is null ? "Saved" : "Failed";
        _current = null;
        _done = true;
        Writer = null;
        ExpiresAt = keepUntil;
    }

    private long _bytes;

    public SaveProgress Snapshot()
    {
        if (Writer is { } w) _bytes = w.BytesWritten;
        return new SaveProgress(_phase, _current, _bytes, Done, Total, _done, _problem, Notes.Count > 0 ? [.. Notes] : null);
    }
}
