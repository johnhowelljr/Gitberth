using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using Gitberth.Apps;
using Gitberth.Data;
using Gitberth.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Gitberth.Tests;

/// <summary>
/// The rest of what an upload can be refused for, or come through: an archive whose entries are a device, a link that's
/// absolute, empty or too long, a hard link to nothing, a file twice or under a file, data shorter than it says, an entry
/// type an upload can't have, more than the limits; a folder upload of nothing, or too many files; a new app made from an
/// upload with a Compose file, with its variables, or one Railpack would have to build; and the store's own corners.
/// </summary>
public sealed class UploadLeftoversTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gitberth-upload-left-" + Guid.NewGuid().ToString("N")[..8]);

    public UploadLeftoversTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed record T(TarEntryType Type, string Name, string? Text = null, string? Link = null);

    private string Tar(string name, params T[] entries) => Tar(name, false, entries);

    private string Tar(string name, bool gzip, params T[] entries)
    {
        var path = Path.Combine(_dir, name);
        using (var file = File.Create(path))
        using (Stream sink = gzip ? new GZipStream(file, CompressionLevel.SmallestSize) : file)
        using (var tar = new TarWriter(sink, TarEntryFormat.Pax, leaveOpen: true))
            foreach (var e in entries)
            {
                var entry = new PaxTarEntry(e.Type, e.Name) { Mode = (UnixFileMode)0x1A4 };
                if (e.Link is not null) entry.LinkName = e.Link;
                if (e.Text is not null) entry.DataStream = new MemoryStream(Encoding.UTF8.GetBytes(e.Text));
                tar.WriteEntry(entry);
            }
        return path;
    }

    // A zip whose entries carry Unix modes (Info-ZIP's way): the mode in the high half of the external attributes.
    private string Zip(string name, params (string Path, int Mode, byte[] Content)[] entries)
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entryPath, mode, content) in entries)
        {
            var entry = zip.CreateEntry(entryPath, CompressionLevel.NoCompression);
            entry.ExternalAttributes = mode << 16;
            using var s = entry.Open();
            s.Write(content);
        }
        return path;
    }

    private async Task<string> RefusedAsync(string archive, UploadKind kind, UnpackLimits? limits = null)
    {
        var target = Path.Combine(_dir, "out-" + Guid.NewGuid().ToString("N")[..6]);
        var refused = await Assert.ThrowsAsync<UploadRefusedException>(() => UploadArchives.UnpackAsync(archive, kind, target, CancellationToken.None, limits));
        Assert.False(Directory.Exists(target));
        return refused.Message;
    }

    [Fact]
    public async Task A_zips_devices_and_links_are_read_from_their_modes_and_refused_when_they_cant_be_kept()
    {
        Assert.Equal("fifo is a device, a FIFO or a socket, which an upload can't have, so it isn't unpacked.",
            await RefusedAsync(Zip("fifo.zip", ("fifo", 0x1000 | 0x1A4, [])), UploadKind.Zip));
        Assert.Equal("long is a link with a target too long to be one, so the upload isn't unpacked.",
            await RefusedAsync(Zip("long.zip", ("long", 0xA000 | 0x1FF, Encoding.ASCII.GetBytes(new string('a', 5000)))), UploadKind.Zip));
        Assert.Equal("empty is a link without a usable target, so the upload isn't unpacked.",
            await RefusedAsync(Zip("empty.zip", ("empty", 0xA000 | 0x1FF, [])), UploadKind.Zip));
        Assert.Equal("abs is a link to /etc/passwd, outside its folder, so the upload isn't unpacked.",
            await RefusedAsync(Zip("abs.zip", ("abs", 0xA000 | 0x1FF, "/etc/passwd"u8.ToArray())), UploadKind.Zip));
        // A file name no file system takes: the unpack says it couldn't be written here.
        Assert.StartsWith("The upload couldn't be unpacked here: ",
            await RefusedAsync(Zip("long-name.zip", (new string('n', 300) + ".txt", 0x81A4, "x"u8.ToArray())), UploadKind.Zip));
        if (OperatingSystem.IsWindows()) return;
        // A link inside the upload is made.
        var target = Path.Combine(_dir, "linked");
        var unpacked = await UploadArchives.UnpackAsync(Zip("ok.zip", ("index.html", 0x81A4, "<p>hi</p>"u8.ToArray()), ("home.html", 0xA000 | 0x1FF, "index.html"u8.ToArray())),
            UploadKind.Zip, target, CancellationToken.None);
        Assert.Equal("index.html", new FileInfo(Path.Combine(target, "home.html")).LinkTarget);
        Assert.Equal(1, unpacked.Files);
    }

    [Fact]
    public async Task A_tars_entries_that_clash_link_to_nothing_or_end_early_are_refused()
    {
        Assert.Equal("copy is a hard link to missing.txt, which isn't a file earlier in the archive, so it isn't unpacked.",
            await RefusedAsync(Tar("hard.tar", new T(TarEntryType.HardLink, "copy", Link: "missing.txt")), UploadKind.Tar));
        Assert.Equal("a/b.txt goes inside a, which is a file, so the upload isn't unpacked.",
            await RefusedAsync(Tar("under.tar", new T(TarEntryType.RegularFile, "a", "x"), new T(TarEntryType.RegularFile, "a/b.txt", "y")), UploadKind.Tar));
        Assert.Equal("a is both a folder and a file or link in the archive, so it isn't unpacked.",
            await RefusedAsync(Tar("dir.tar", new T(TarEntryType.RegularFile, "a", "x"), new T(TarEntryType.Directory, "a/")), UploadKind.Tar));
        Assert.Equal("a is in the archive twice, as a file and as a folder or link, so it isn't unpacked.",
            await RefusedAsync(Tar("file.tar", new T(TarEntryType.Directory, "a/"), new T(TarEntryType.RegularFile, "a", "x")), UploadKind.Tar));
        Assert.Equal("a is in the archive twice, so it isn't unpacked.",
            await RefusedAsync(Tar("twice.tar", new T(TarEntryType.RegularFile, "a", "x"), new T(TarEntryType.SymbolicLink, "a", Link: "b")), UploadKind.Tar));

        // Data cut off inside its entry: shorter than its header says.
        var whole = File.ReadAllBytes(Tar("cut.tar", new T(TarEntryType.RegularFile, "big.txt", new string('z', 3000))));
        var cut = Path.Combine(_dir, "cut-short.tar");
        File.WriteAllBytes(cut, whole[..(whole.Length / 2)]);
        Assert.Equal("big.txt is shorter than the archive says, so the archive is damaged and isn't unpacked.", await RefusedAsync(cut, UploadKind.Tar));

        // A gzipped tar that isn't gzip: the header check leaves it to the reader, which says it's damaged.
        var notGzip = Path.Combine(_dir, "plain.tgz");
        File.WriteAllBytes(notGzip, whole);
        Assert.StartsWith("The archive is damaged or isn't a gzipped tar file", await RefusedAsync(notGzip, UploadKind.TarGz));
    }

    [Fact]
    public async Task A_hard_link_to_a_file_earlier_in_the_tar_is_a_copy_of_it()
    {
        var target = Path.Combine(_dir, "hard");
        var unpacked = await UploadArchives.UnpackAsync(Tar("hard-ok.tar", new T(TarEntryType.RegularFile, "a.txt", "same"), new T(TarEntryType.HardLink, "b.txt", Link: "a.txt")),
            UploadKind.Tar, target, CancellationToken.None);

        Assert.Equal(("same", 2), (File.ReadAllText(Path.Combine(target, "b.txt")), unpacked.Files));
    }

    // A tar header block as GNU tar writes it, of any type flag, with its checksum.
    private static byte[] Header(string name, char type, long size)
    {
        var block = new byte[512];
        Encoding.ASCII.GetBytes(name).CopyTo(block, 0);
        Encoding.ASCII.GetBytes("0000644\0").CopyTo(block, 100);
        Encoding.ASCII.GetBytes("0000000\0").CopyTo(block, 108);
        Encoding.ASCII.GetBytes("0000000\0").CopyTo(block, 116);
        Encoding.ASCII.GetBytes(Convert.ToString(size, 8).PadLeft(11, '0') + "\0").CopyTo(block, 124);
        Encoding.ASCII.GetBytes("14707377000\0").CopyTo(block, 136);
        block[156] = (byte)type;
        Encoding.ASCII.GetBytes("ustar  \0").CopyTo(block, 257);
        for (var i = 148; i < 156; i++) block[i] = (byte)' ';
        var sum = block.Sum(b => (int)b);
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(block, 148);
        return block;
    }

    [Fact]
    public async Task A_tar_entry_of_a_type_an_upload_cant_have_is_refused_by_its_name()
    {
        // A GNU volume header ('V'): neither a file, a folder nor a link.
        var path = Path.Combine(_dir, "volume.tar");
        File.WriteAllBytes(path, [.. Header("label", 'V', 0), .. new byte[1024]]);

        Assert.Equal("label is a TapeVolume entry, which an upload can't have, so it isn't unpacked.", await RefusedAsync(path, UploadKind.Tar));
    }

    [Fact]
    public async Task A_tars_headers_say_too_much_before_anything_is_unpacked()
    {
        var two = Tar("two.tar", new T(TarEntryType.RegularFile, "a.txt", new string('a', 600)), new T(TarEntryType.RegularFile, "b.txt", new string('b', 600)));
        Assert.Equal("The archive unpacks to more than 1000 bytes, so it isn't unpacked.",
            await RefusedAsync(two, UploadKind.Tar, UnpackLimits.Default with { MaxUnpacked = 1000 }));
        Assert.Equal("The archive unpacks to more than 5 times its own size, as a zip bomb does, so it isn't unpacked.",
            await RefusedAsync(Tar("bomb.tgz", true, new T(TarEntryType.RegularFile, "zeros", new string('\0', 20_000))), UploadKind.TarGz,
                UnpackLimits.Default with { RatioFloor = 100, MaxRatio = 5 }));

        // Global attributes aren't entries to the header check, but the reader hands them out as entries: counted there.
        var global = Path.Combine(_dir, "global.tar");
        await using (var file = File.Create(global))
        await using (var tar = new TarWriter(file, TarEntryFormat.Pax, leaveOpen: true))
        {
            await tar.WriteEntryAsync(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = "made by hand" }));
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "a.txt") { DataStream = new MemoryStream("a"u8.ToArray()) });
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "b.txt") { DataStream = new MemoryStream("b"u8.ToArray()) });
        }
        Assert.Equal("The archive has more than 2 entries, so it isn't unpacked.", await RefusedAsync(global, UploadKind.Tar, UnpackLimits.Default with { MaxEntries = 2 }));

        // A tar without its end blocks: the check reads to its end and leaves the rest to the reader.
        var whole = File.ReadAllBytes(Tar("open.tar", new T(TarEntryType.RegularFile, "a.txt", "a")));
        var open = Path.Combine(_dir, "open-ended.tar");
        File.WriteAllBytes(open, whole[..1024]);
        await UploadArchives.CheckTarHeadersAsync(open, false, UnpackLimits.Default, CancellationToken.None);
        Assert.Null(UploadArchives.KindOfExtension(".rar"));
    }

    // ---- the store ----

    /// <summary>
    /// A sender that says it sent more than it did (two bytes, then int.MaxValue more: just over the 2 GiB an upload may
    /// be): the store counts what it's told before it writes any of it.
    /// </summary>
    private sealed class Boasting : Stream
    {
        private readonly Queue<int> _claims = new([2, int.MaxValue]);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _claims.TryDequeue(out var n) ? n : 0;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => ValueTask.FromResult(_claims.TryDequeue(out var n) ? n : 0);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task The_store_refuses_too_much_a_folder_of_nothing_or_too_many_files_and_forgets_what_it_cant_read()
    {
        var options = new GitberthOptions { DataDir = _dir };
        var store = new UploadStore(options, NullLogger<UploadStore>.Instance);
        Assert.Equal(Path.Combine(_dir, "uploads"), store.Root);

        var big = await Assert.ThrowsAsync<UploadRefusedException>(() => store.ReceiveArchiveAsync("site.zip", new Boasting(), default));
        Assert.StartsWith("The upload is larger than ", big.Message);
        await using (var folder = store.BeginFolder())
        {
            await Assert.ThrowsAsync<UploadRefusedException>(() => folder.AddAsync("site/index.html", new Boasting(), default));
        }

        // Only what Gitberth leaves out came: nothing to deploy.
        await using (var folder = store.BeginFolder())
        {
            await folder.AddAsync("site/.git/config", new MemoryStream("[core]"u8.ToArray()), default);
            await folder.AddAsync("site/node_modules/x/index.js", new MemoryStream("x"u8.ToArray()), default);
            Assert.Equal(2, folder.LeftOut);
            var nothing = await Assert.ThrowsAsync<UploadRefusedException>(() => folder.FinishAsync(default));
            Assert.Equal("Every file of the folder is one Gitberth leaves out (.git, node_modules and the like): there's nothing to deploy.", nothing.Message);
        }

        // As many files as an upload may have: the next one is refused.
        await using (var folder = store.BeginFolder())
        {
            typeof(UploadStore.FolderUpload).GetField("_files", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(folder, UploadLimits.MaxEntries);
            var many = await Assert.ThrowsAsync<UploadRefusedException>(() => folder.AddAsync("site/one-more.txt", new MemoryStream("x"u8.ToArray()), default));
            Assert.StartsWith("The folder has more than ", many.Message);
        }

        // A staged upload whose record can't be read is gone as far as anyone asks.
        var staged = await store.ReceiveArchiveAsync("site.zip", File.OpenRead(Zip("site.zip", ("index.html", 0x81A4, "<p>hi</p>"u8.ToArray()))), default);
        Assert.Equal(Path.Combine(store.StagingRoot, staged.Id, "src"), store.UnpackedDir(staged));
        Assert.NotNull(store.Find(staged.Id));
        File.WriteAllText(Path.Combine(store.StagingRoot, staged.Id, "upload.json"), "{not json");
        Assert.Null(store.Find(staged.Id));
    }

    // ---- new apps from an upload ----

    private static async Task<StagedUpload> StageAsync(UploadStore store, params (string Path, string Text)[] files)
    {
        var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, text) in files)
            {
                using var w = new StreamWriter(archive.CreateEntry(path).Open());
                w.Write(text);
            }
        zip.Position = 0;
        return await store.ReceiveArchiveAsync("upload.zip", zip, default);
    }

    [Fact]
    public async Task An_upload_with_a_compose_file_becomes_a_compose_app_with_its_ports_and_variables()
    {
        await using var page = new PageRig();
        // The app service as Program.cs builds it: with the audit log and the host-port map.
        page.Services.AddSingleton<Services.AppService>();
        var store = page.Services.GetRequiredService<UploadStore>();
        var uploads = page.Services.GetRequiredService<UploadApps>();
        // nginx's web port comes from its image: no port is written for it.
        var staged = await StageAsync(store, ("compose.yaml", "services:\n  web:\n    image: nginx:1.27\n    environment:\n      - API_KEY=${API_KEY}\n  cache:\n    image: redis:7\n"),
            ("index.html", "<p>hi</p>"));

        var made = await uploads.CreateDetectedAsync(staged, "shop", default);

        await using var db = await page.Rig.Db.CreateDbContextAsync();
        var app = await db.Apps.Include(a => a.Ports).Include(a => a.EnvVars).SingleAsync(a => a.Id == made.AppId);
        Assert.Equal(("compose.yaml", "web"), (app.ComposeFile, app.WebService));
        Assert.Equal(80, Assert.Single(app.Ports).ContainerPort);
        Assert.Equal("API_KEY", Assert.Single(app.EnvVars).Key);
        var created = await page.Audit.RecordedAsync(e => e.Action == "app.created" && e.AppId == made.AppId);
        Assert.Contains(created.Changes, c => c.Field == "Web service" && c.To == "web");
    }

    [Fact]
    public async Task An_upload_of_loose_files_becomes_an_app_that_serves_them_unless_an_app_is_in_it()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton<Services.AppService>();
        var store = page.Services.GetRequiredService<UploadStore>();
        var uploads = page.Services.GetRequiredService<UploadApps>();

        var made = await uploads.CreateDetectedAsync(await StageAsync(store, ("report.pdf", "%PDF"), ("photos/beach.jpg", "jpg")), "stuff", default);

        Assert.StartsWith("Created stuff from upload.zip (Folder of files): deploy #", made.Message);
        await using var db = await page.Rig.Db.CreateDbContextAsync();
        var app = await db.Apps.Include(a => a.Ports).SingleAsync(a => a.Id == made.AppId);
        Assert.Equal((DockerfileMode.Auto, "Folder of files", 80, null), (app.DockerfileMode, app.DetectedSummary, Assert.Single(app.Ports).ContainerPort, app.Subdirectory));

        // The app in it is what's run, as before.
        made = await uploads.CreateDetectedAsync(await StageAsync(store, ("report.pdf", "%PDF"),
            ("shop/package.json", """{"name":"shop","scripts":{"start":"node server.js"},"dependencies":{"express":"4.21.0"}}"""), ("shop/server.js", "x")), "shop", default);
        app = await db.Apps.SingleAsync(a => a.Id == made.AppId);
        Assert.Equal(("NodeServer", "shop"), (app.DetectedKind, app.Subdirectory));
    }

    [Fact]
    public async Task A_compose_upload_whose_file_gitberth_cant_run_is_refused_with_its_ports_worked_out_even_when_docker_cant_say()
    {
        await using var page = new PageRig();
        page.Services.AddSingleton<Services.AppService>();
        var store = page.Services.GetRequiredService<UploadStore>();
        var uploads = page.Services.GetRequiredService<UploadApps>();
        var staged = await StageAsync(store,
            ("compose.yaml", "services:\n  web:\n    image: nginx:1.27\n    ports:\n      - \"8080:80\"\n      - \"9000\"\n  worker:\n    image: busybox:1\n    deploy:\n      replicas: 2\n"));
        page.Rig.Engine.BeforeRequest = _ => throw new HttpRequestException("Docker isn't answering.");

        var refused = await Assert.ThrowsAsync<UploadRefusedException>(() => uploads.CreateDetectedAsync(staged, "shop", default));

        Assert.Contains("The service worker asks for 2 containers", refused.Message);
    }

    [Fact]
    public async Task An_upload_railpack_should_build_is_refused_when_railpack_cant_plan_it_and_a_node_apps_variables_are_suggested()
    {
        await using var page = new PageRig();
        var store = page.Services.GetRequiredService<UploadStore>();
        var uploads = new UploadApps(store, page.Rig.Db, page.Services.GetRequiredService<Services.AppService>(), page.Rig.Actions, page.Rig.Catalog,
            new Detection.ProjectAnalyzer(), NullLogger<UploadApps>.Instance);

        var railpack = await StageAsync(store, ("index.html", "<p>hi</p>"), ("railpack.json", "{}"));
        await Assert.ThrowsAsync<UploadRefusedException>(() => uploads.CreateDetectedAsync(railpack, "plan", default));

        var node = await StageAsync(store, ("package.json", """{"name":"api","scripts":{"start":"node server.js"},"dependencies":{"express":"4.21.0"}}"""),
            ("server.js", "const port = process.env.PORT || 3000;\nconst key = process.env.STRIPE_KEY;\nrequire('express')().listen(port);\n"));
        var made = await uploads.CreateDetectedAsync(node, "api", default);
        await using var db = await page.Rig.Db.CreateDbContextAsync();
        Assert.Contains(await db.EnvVars.Where(v => v.AppId == made.AppId).Select(v => v.Key).ToListAsync(), k => k == "STRIPE_KEY");
    }

    [Fact]
    public async Task An_upload_that_cant_be_kept_a_folder_it_hasnt_and_a_new_version_of_an_app_that_isnt_uploaded_are_refused()
    {
        await using var page = new PageRig();
        var store = page.Services.GetRequiredService<UploadStore>();
        var uploads = page.Services.GetRequiredService<UploadApps>();
        var staged = await StageAsync(store, ("index.html", "<p>hi</p>"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => uploads.AnalyzeAsync(staged, "nope"));
        var notUploaded = await Assert.ThrowsAsync<InvalidOperationException>(() => uploads.NewVersionAsync(page.Rig.OrbId, staged));
        Assert.EndsWith("so it takes no upload: it's deployed from its repo.", notUploaded.Message);

        // Where kept uploads go is a file: the app is made, its upload can't be kept.
        Directory.CreateDirectory(Path.GetDirectoryName(store.Root)!);
        File.WriteAllText(store.Root, "not a folder");
        var lost = await Assert.ThrowsAsync<InvalidOperationException>(() => uploads.CreateDetectedAsync(staged, "lost", default));
        Assert.StartsWith("lost was made, but its upload couldn't be kept here", lost.Message);
    }
}
