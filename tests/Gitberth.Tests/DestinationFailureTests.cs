using System.Net;
using System.Text;
using Gitberth.Backup;
using Gitberth.Docker;

namespace Gitberth.Tests;

/// <summary>
/// Automatic backups' destinations when they fail: a folder, a share, an FTP server or a bucket that refuses, is out of
/// reach or takes a backup only in part. Each says why in a sentence the owner reads, and nothing half-written stays.
/// </summary>
public sealed class DestinationFailureTests
{
    private const string File = "gitberth-auto-homelab-20261127-030000.gbak";

    private static readonly byte[] Backup = Encoding.UTF8.GetBytes("GBAK" + new string('x', 5000));

    private static BackupTestEngine Engine(bool transferImage = true)
    {
        var engine = new BackupTestEngine();
        if (transferImage) engine.AddImage("sha256:transfer", AutoDestinations.TransferImage);
        return engine;
    }

    private static DockerCli Docker(Func<IReadOnlyList<string>, ProcessResult>? answer = null) =>
        new(new GitberthOptions { DataDir = Path.GetTempPath() }) { Runner = (args, _, _) => Task.FromResult(answer?.Invoke(args) ?? new ProcessResult(0, "", "")) };

    // A helper's command as it's answered: smbclient's commands (after -c), curl's last argument, or the shell script.
    private static string What(IReadOnlyList<string> command) => command[0] switch
    {
        "smbclient" => command[command.ToList().IndexOf("-c") + 1],
        "sh" => command[2],
        _ => string.Join(' ', command),
    };

    private static void Answer(BackupTestEngine engine, string program, Func<string, (int Code, string StdErr, string StdOut)?> answer, bool readInput = true) =>
        engine.Exec = async (_, command, stdin, stdout) =>
        {
            if (command[0] != program || answer(What(command)) is not { } said) return null;
            if (readInput && stdin is not null) await stdin.CopyToAsync(Stream.Null);
            if (stdout is not null && said.StdOut.Length > 0) await stdout.WriteAsync(Encoding.UTF8.GetBytes(said.StdOut));
            return new ExecResult(said.Code, said.StdErr);
        };

    [Fact]
    public async Task A_stream_a_helper_reads_says_whether_it_ended_and_why_not_and_refuses_the_rest()
    {
        var ended = new EndStream(new MemoryStream([1, 2, 3]));
        Assert.True(ended.CanRead);
        Assert.False(ended.CanSeek);
        Assert.False(ended.CanWrite);
        Assert.Throws<NotSupportedException>(() => ended.Length);
        Assert.Throws<NotSupportedException>(() => ended.Position = 1);
        Assert.Throws<NotSupportedException>(() => ended.Seek(0, SeekOrigin.Begin));
        Assert.Throws<NotSupportedException>(() => ended.SetLength(1));
        Assert.Throws<NotSupportedException>(() => ended.Write([1], 0, 1));
        ended.Flush();
        var buffer = new byte[2];
        Assert.Equal(2, await ended.ReadAsync(buffer, 0, 2, default));
        Assert.False(ended.Ended);
        Assert.Equal("The backup ended before it was whole.", ended.Why().Message);
        Assert.Equal(1, ended.Read(buffer, 0, 2));
        Assert.Equal(0, ended.Read(buffer, 0, 2));
        Assert.True(ended.Ended);
        Assert.Equal(3, ended.Position);

        // What the content threw: an IOException or InvalidOperationException as it is, anything else as an IOException.
        var refused = new EndStream(new Throwing(new InvalidOperationException("The save was stopped.")));
        Assert.Throws<InvalidOperationException>(() => refused.Read(buffer, 0, 2));
        Assert.Same(refused.Failed, refused.Why());
        var slow = new EndStream(new Throwing(new TimeoutException("Docker took too long.")));
        await Assert.ThrowsAsync<TimeoutException>(() => slow.ReadAsync(buffer, 0, 2, default));
        var why = Assert.IsType<IOException>(slow.Why());
        Assert.Equal(("Docker took too long.", slow.Failed), (why.Message, why.InnerException));
    }

    private sealed class Throwing(Exception ex) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => ValueTask.FromException<int>(ex);
    }

    [Fact]
    public async Task A_folder_that_refuses_a_backup_or_takes_only_part_of_it_keeps_nothing_and_says_why()
    {
        var engine = Engine();
        await using var folder = new FolderDestination(engine, "gitberth:local", "/mnt/backups");
        var removed = new List<string>();
        engine.Exec = async (_, command, stdin, _) =>
        {
            if (command[0] == "rm") removed.Add(command[^1]);
            if (command[0] != "sh" || !command[2].Contains("cat >", StringComparison.Ordinal)) return null;
            if (stdin is not null) await stdin.CopyToAsync(Stream.Null);
            return new ExecResult(1, "");
        };

        var refused = await Assert.ThrowsAsync<DestinationException>(() => folder.WriteAsync(File, new MemoryStream(Backup), default));
        Assert.Equal("Writing to /mnt/backups failed: it said nothing.", refused.Message);

        // The helper took none of it and said it was fine: it ended early, as far as Gitberth can tell.
        engine.Exec = (_, command, _, _) =>
        {
            if (command[0] == "rm") removed.Add(command[^1]);
            return Task.FromResult<ExecResult?>(command[0] == "sh" && command[2].Contains("cat >", StringComparison.Ordinal) ? new ExecResult(0, "") : null);
        };
        var early = await Assert.ThrowsAsync<IOException>(() => folder.WriteAsync(File, new MemoryStream(Backup), default));
        Assert.Equal("The backup ended before it was whole.", early.Message);
        Assert.Equal([$"/dest/{File}.part", $"/dest/{File}.part"], removed);

        // A listing that fails with a long story is told in its first 300 characters.
        var story = "ls: /dest: " + new string('e', 400) + "\nsecond line";
        Answer(engine, "sh", script => script.StartsWith("cd /dest", StringComparison.Ordinal) ? (2, story, "") : null);
        var listing = await Assert.ThrowsAsync<DestinationException>(() => folder.ListAsync(false, default));
        Assert.Equal($"Listing /mnt/backups failed: {story[..300]}.", listing.Message);
    }

    [Fact]
    public void A_listings_header_that_isnt_base64_is_left_out()
    {
        var files = FolderDestination.ParseList($"{File}\t1234\t1764212400\t!!not base64!!\n");

        Assert.Equal((File, 1234L, (byte[]?)null), (files.Single().Name, files.Single().Bytes, files.Single().Header));
    }

    [Theory]
    [InlineData("session setup failed: NT_STATUS_LOGON_FAILURE", "the share refused the user name or password")]
    [InlineData("tree connect failed: NT_STATUS_BAD_NETWORK_NAME", "the server has no share by that name")]
    [InlineData("NT_STATUS_ACCESS_DENIED listing \\*", "the user may not write there")]
    [InlineData("cd \\gitberth\\: NT_STATUS_OBJECT_NAME_NOT_FOUND", "the folder isn't on the share")]
    [InlineData("cd \\gitberth\\: NT_STATUS_OBJECT_PATH_NOT_FOUND", "the folder isn't on the share")]
    [InlineData("do_connect: NT_STATUS_IO_TIMEOUT", "the server didn't answer")]
    [InlineData("do_connect: NT_STATUS_HOST_UNREACHABLE", "the server didn't answer")]
    [InlineData("do_connect: NT_STATUS_CONNECTION_REFUSED", "the server didn't answer")]
    [InlineData("Connection to nas failed", "the server didn't answer")]
    [InlineData("NT_STATUS_DISK_FULL.", "NT_STATUS_DISK_FULL")]
    [InlineData("", "it said nothing")]
    public async Task A_shares_refusal_is_told_in_the_owners_words(string said, string told)
    {
        var engine = Engine();
        await using var share = new SmbDestination(engine, Docker(), "//nas/backups", "gitberth", "backup", "s3cret pass", null);
        Answer(engine, "smbclient", commands => commands == "ls" ? (1, said, "") : null);

        var refused = await Assert.ThrowsAsync<DestinationException>(() => share.ListAsync(false, default));

        Assert.Equal($"Listing on //nas/backups/gitberth failed: {told}.", refused.Message);
    }

    [Fact]
    public async Task A_share_that_refuses_a_backup_or_takes_only_part_of_it_keeps_nothing()
    {
        var engine = Engine();
        await using var share = new SmbDestination(engine, Docker(), "//nas/backups", null, "backup", "s3cret pass", "WORKGROUP");
        var deleted = new List<string>();
        Answer(engine, "smbclient", commands =>
        {
            if (commands.StartsWith("del ", StringComparison.Ordinal)) deleted.Add(commands);
            // smbclient says it on its output, with exit code 0.
            return commands.StartsWith("put ", StringComparison.Ordinal) ? (0, "", "NT_STATUS_DISK_FULL writing remote file") : null;
        });

        var full = await Assert.ThrowsAsync<DestinationException>(() => share.WriteAsync(File, new MemoryStream(Backup), default));
        Assert.Equal("Writing on //nas/backups failed: NT_STATUS_DISK_FULL writing remote file.", full.Message);

        Answer(engine, "smbclient", commands =>
        {
            if (commands.StartsWith("del ", StringComparison.Ordinal)) deleted.Add(commands);
            return commands.StartsWith("put ", StringComparison.Ordinal) ? (0, "", "") : null;
        }, readInput: false);
        await Assert.ThrowsAsync<IOException>(() => share.WriteAsync(File, new MemoryStream(Backup), default));
        Assert.Equal([$"del \"{File}.part\"", $"del \"{File}.part\""], deleted);
    }

    [Fact]
    public async Task A_transfer_helper_that_cant_be_built_says_what_it_needs()
    {
        var engine = Engine(transferImage: false);
        var docker = Docker(args => args[0] == "build" ? new ProcessResult(1, "", "failed to resolve source metadata for docker.io/library/alpine:3.21\nmore") : null);
        await using var ftp = new FtpDestination(engine, docker, AutoBackupRules.Ftp("ftp://nas/backups")!, "backup", "pass");

        var refused = await Assert.ThrowsAsync<DestinationException>(() => ftp.ListAsync(false, default));

        Assert.Equal("Gitberth couldn't build its SMB and FTP helper from Alpine (it needs to reach Docker Hub and Alpine's packages): "
            + "failed to resolve source metadata for docker.io/library/alpine:3.21.", refused.Message);
    }

    [Fact]
    public async Task On_podman_the_transfer_helpers_build_loads_its_image_into_the_engine()
    {
        // Podman has no BuildKit of its own: buildx builds in a BuildKit container of its own, and its docker output brings the image to Podman.
        var builds = new List<IReadOnlyList<string>>();
        var docker = Docker(args =>
        {
            if (args[0] == "build") builds.Add(args);
            return new ProcessResult(1, "", "the test's docker builds nothing");
        });
        var podman = Gitberth.Engines.HomeEngine.CanOf(Gitberth.Engines.EngineKind.Podman);
        await using (var ftp = new FtpDestination(Engine(transferImage: false), docker, AutoBackupRules.Ftp("ftp://nas/backups")!, "backup", "pass", podman))
            await Assert.ThrowsAsync<DestinationException>(() => ftp.ListAsync(false, default));
        await using (var share = new SmbDestination(Engine(transferImage: false), docker, "//nas/backups", null, "backup", "s3cret pass", null, podman))
            await Assert.ThrowsAsync<DestinationException>(() => share.ListAsync(false, default));

        Assert.Equal(2, builds.Count);
        Assert.All(builds, b => Assert.Equal(["build", "--output=type=docker,oci-mediatypes=false", "-t", AutoDestinations.TransferImage], b.Take(4)));
    }

    [Fact]
    public async Task An_ftp_server_that_refuses_a_backup_or_takes_only_part_of_it_keeps_nothing()
    {
        var engine = Engine();
        await using var ftp = new FtpDestination(engine, Docker(), AutoBackupRules.Ftp("ftp://nas/backups")!, "backup", "pass");
        var deleted = new List<string>();
        Answer(engine, "curl", command =>
        {
            if (command.Contains("-DELE", StringComparison.Ordinal)) deleted.Add(command);
            return command.Contains(" -T - ", StringComparison.Ordinal) ? (25, "curl: (25) Failed FTP upload: 553", "") : null;
        });

        var refused = await Assert.ThrowsAsync<DestinationException>(() => ftp.WriteAsync(File, new MemoryStream(Backup), default));
        Assert.Equal("Writing on ftp://nas/backups failed: the server refused the file.", refused.Message);

        Answer(engine, "curl", command =>
        {
            if (command.Contains("-DELE", StringComparison.Ordinal)) deleted.Add(command);
            return command.Contains(" -T - ", StringComparison.Ordinal) ? (0, "", "") : null;
        }, readInput: false);
        await Assert.ThrowsAsync<IOException>(() => ftp.WriteAsync(File, new MemoryStream(Backup), default));
        Assert.Equal(2, deleted.Count(d => d.Contains($"-DELE {File}.part", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(6, "the server's name doesn't resolve here")]
    [InlineData(7, "the server didn't answer")]
    [InlineData(9, "the folder isn't there, or the user may not use it")]
    [InlineData(78, "the folder isn't there, or the user may not use it")]
    [InlineData(25, "the server refused the file")]
    [InlineData(28, "the server didn't answer in time")]
    [InlineData(35, "TLS with the server failed")]
    [InlineData(64, "the server wants TLS, and it failed")]
    [InlineData(18, "the connection broke")]
    [InlineData(56, "the connection broke")]
    public void Curls_exit_codes_are_told_in_the_owners_words(int code, string told) =>
        Assert.Equal(told, FtpDestination.Explain(code, "curl: (99) what curl said"));

    [Fact]
    public async Task A_helper_that_cant_be_removed_is_left_for_the_next_start()
    {
        var engine = Engine();
        var folder = new FolderDestination(engine, "gitberth:local", "/mnt/backups");
        await folder.DeleteAsync(File, default);
        engine.Failing["rm "] = "Error response from daemon: removal of container is already in progress";

        await folder.DisposeAsync();

        // Still there: the next start removes it (BackupService.RecoverAsync), by its label.
        Assert.Contains(AutoDestinations.HelperKind, Assert.Single(engine.Containers).Key, StringComparison.Ordinal);
    }

    // ---- S3 ----

    private static readonly S3Target Bucket = new(new Uri("https://s3.example.test"), "us-east-1", "backups", "gitberth", true);

    private static HttpResponseMessage S3Error(HttpStatusCode status, string code, string message) =>
        new(status) { Content = new StringContent($"<Error><Code>{code}</Code><Message>{message}</Message></Error>", Encoding.UTF8, "application/xml") };

    private static HttpResponseMessage Xml(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/xml") };

    private const string Started = "<InitiateMultipartUploadResult><UploadId>up-1</UploadId></InitiateMultipartUploadResult>";

    [Fact]
    public async Task A_bucket_that_refuses_the_upload_or_cant_be_reached_says_which()
    {
        var http = new FakeHttp { Answer = _ => S3Error(HttpStatusCode.Forbidden, "AccessDenied", "Access Denied") };
        await using var bucket = new S3Destination(http.CreateClient(S3Client.ClientName), Bucket, "AKIATEST", "secret") { PartSize = 1024 };

        var denied = await Assert.ThrowsAsync<DestinationException>(() => bucket.WriteAsync(File, new MemoryStream(Backup), default));
        Assert.Equal("Starting the upload at s3://backups/gitberth at s3.example.test failed: the bucket refused the access key or secret key (AccessDenied).", denied.Message);

        http.Answer = _ => throw new HttpRequestException("No such host is known.");
        var away = await Assert.ThrowsAsync<DestinationException>(() => bucket.WriteAsync(File, new MemoryStream(Backup), default));
        Assert.Equal("Starting the upload at s3://backups/gitberth at s3.example.test failed: s3.example.test couldn't be reached (No such host is known).", away.Message);
        Assert.IsType<HttpRequestException>(away.InnerException);
    }

    [Fact]
    public async Task An_upload_that_fails_part_way_is_aborted_even_when_the_abort_fails_too()
    {
        var http = new FakeHttp();
        var calls = new List<string>();
        http.Answer = request =>
        {
            var line = $"{request.Method} {request.RequestUri!.Query}";
            calls.Add(line);
            if (request.Method == HttpMethod.Post) return Xml(Started);
            if (request.Method == HttpMethod.Put) return S3Error(HttpStatusCode.NotFound, "NoSuchBucket", "The specified bucket does not exist");
            throw new HttpRequestException("The connection was reset.");
        };
        await using var bucket = new S3Destination(http.CreateClient(S3Client.ClientName), Bucket, "AKIATEST", "secret") { PartSize = 1024 };

        var missing = await Assert.ThrowsAsync<DestinationException>(() => bucket.WriteAsync(File, new MemoryStream(Backup), default));

        Assert.Equal("Uploading at s3://backups/gitberth at s3.example.test failed: there's no bucket called backups.", missing.Message);
        Assert.Equal("DELETE ?uploadId=up-1", calls[^1]);

        // A part refused, and the upload aborted as asked.
        http.Answer = request =>
        {
            calls.Add($"{request.Method} {request.RequestUri!.Query}");
            return request.Method == HttpMethod.Post ? Xml(Started)
                : request.Method == HttpMethod.Put ? S3Error(HttpStatusCode.BadRequest, "EntityTooSmall", "Your proposed upload is smaller than the minimum allowed object size.")
                : new HttpResponseMessage(HttpStatusCode.NoContent);
        };
        var small = await Assert.ThrowsAsync<DestinationException>(() => bucket.WriteAsync(File, new MemoryStream(Backup), default));
        Assert.Equal("Uploading at s3://backups/gitberth at s3.example.test failed: EntityTooSmall, Your proposed upload is smaller than the minimum allowed object size.", small.Message);
        Assert.Equal("DELETE ?uploadId=up-1", calls[^1]);

        // The backup's own failure (Gitberth stopped making it) is told as it is, once the upload is aborted.
        http.Answer = request => request.Method == HttpMethod.Post ? Xml(Started)
            : request.Method == HttpMethod.Delete ? S3Error(HttpStatusCode.NotFound, "NoSuchUpload", "The upload does not exist")
            : new HttpResponseMessage(HttpStatusCode.OK) { Headers = { ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"e1\"") } };
        var broken = new ThrowingAfter(Backup, 2000, new IOException("The save stopped: Docker went away."));
        var stopped = await Assert.ThrowsAsync<IOException>(() => bucket.WriteAsync(File, broken, default));
        Assert.Equal("The save stopped: Docker went away.", stopped.Message);
    }

    // A backup being made that fails once this many bytes are read.
    private sealed class ThrowingAfter(byte[] bytes, int good, Exception ex) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Position >= good) throw ex;
            return await base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, good - Position)], ct);
        }
    }

    [Fact]
    public async Task A_bucket_that_answers_something_that_isnt_xml_or_refuses_a_read_or_a_removal_says_so()
    {
        var http = new FakeHttp { Answer = _ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>bad gateway") } };
        await using var bucket = new S3Destination(http.CreateClient(S3Client.ClientName), Bucket, "AKIATEST", "secret");

        var listing = await Assert.ThrowsAsync<DestinationException>(() => bucket.ListAsync(false, default));
        Assert.Equal("Listing at s3://backups/gitberth at s3.example.test failed: 502, it answered 502 BadGateway.", listing.Message);

        http.Answer = _ => S3Error(HttpStatusCode.Forbidden, "SignatureDoesNotMatch", "The request signature we calculated does not match");
        var reading = await Assert.ThrowsAsync<DestinationException>(() => bucket.ReadAsync(File, Stream.Null, default));
        Assert.Equal($"Reading {File} at s3://backups/gitberth at s3.example.test failed: the bucket refused the access key or secret key (SignatureDoesNotMatch).", reading.Message);

        http.Answer = _ => S3Error(HttpStatusCode.Conflict, "OperationAborted", "A conflicting operation is in progress.");
        var removing = await Assert.ThrowsAsync<DestinationException>(() => bucket.DeleteAsync(File, default));
        Assert.Equal($"Removing {File} at s3://backups/gitberth at s3.example.test failed: OperationAborted, A conflicting operation is in progress.", removing.Message);
        Assert.Equal(HttpStatusCode.Conflict, Assert.IsType<S3Exception>(removing.InnerException).Status);
    }

    [Fact]
    public async Task A_backups_header_the_bucket_wont_give_is_left_out_of_the_listing()
    {
        var http = new FakeHttp
        {
            Answer = request => request.Headers.Contains("Range")
                ? S3Error(HttpStatusCode.Forbidden, "AccessDenied", "Access Denied")
                : Xml($"<ListBucketResult><Contents><Key>gitberth/{File}</Key><Size>1234</Size><LastModified>2026-11-27T03:00:05Z</LastModified></Contents></ListBucketResult>"),
        };
        await using var bucket = new S3Destination(http.CreateClient(S3Client.ClientName), Bucket, "AKIATEST", "secret");

        var files = await bucket.ListAsync(true, default);

        Assert.Equal((File, 1234L, (byte[]?)null), (files.Single().Name, files.Single().Bytes, files.Single().Header));
    }

    // ---- the settings' rules ----

    [Fact]
    public void Settings_that_cant_be_read_and_schedules_that_never_come_round_are_told_apart()
    {
        var unread = AutoBackupConfig.Parse("{not json");
        Assert.Equal((AutoSchedule.Off, AutoDestinationKind.Folder, 7, (SealedKeyPair?)null), (unread.Schedule, unread.Where, unread.Keep, unread.Key));
        Assert.Empty(AutoBackupState.Parse("[1, 2").Runs);
        var state = AutoBackupState.Parse("""{"runs":[{"at":"2026-11-27T03:00:00Z","manual":false,"ok":true,"bytes":10,"seconds":1.5}],"lastOk":"2026-11-27T03:00:00Z"}""");
        Assert.Equal((1, (DateTime?)new DateTime(2026, 11, 27, 3, 0, 0, DateTimeKind.Utc)), (state.Runs.Count, state.LastOk));

        // A weekly backup on a day that isn't one never comes round.
        var set = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Null(AutoBackupRules.Next(new AutoBackupConfig { Schedule = AutoSchedule.Weekly, Day = (DayOfWeek)9, SetAt = set }, null, TimeZoneInfo.Utc));
        Assert.Equal(TimeSpan.FromDays(7), AutoBackupRules.Interval(new AutoBackupConfig { Schedule = AutoSchedule.Weekly }));
        Assert.Equal(TimeSpan.FromHours(168), AutoBackupRules.Interval(new AutoBackupConfig { Schedule = AutoSchedule.Hours, EveryHours = 500 }));

        Assert.Equal("Give the address as ftp://server/folder (or ftps:// for TLS from the start): no user name or password in it, no quotes, semicolons or line breaks.",
            AutoBackupRules.FtpProblem("ftp://user:pass@nas/backups", "backup"));
        Assert.Equal("Give the share as //server/share or //server/share/folder: the server's name or address, then the share; no quotes, semicolons or line breaks.",
            AutoBackupRules.SmbProblem("nas/backups", "backup", null));
        Assert.Null(AutoBackupRules.SecretServer(new AutoBackupConfig { Folder = "/mnt/backups" }, AutoDestinationKind.Folder));
    }
}
