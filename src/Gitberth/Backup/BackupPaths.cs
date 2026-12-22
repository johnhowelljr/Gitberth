namespace Gitberth.Backup;

/// <summary>Where save and restore keep their few files, under Gitberth's data folder.</summary>
public sealed class BackupPaths(GitberthOptions options)
{
    /// <summary>/data/backup: the lists a save writes before it stops or pauses containers, and its SQLite snapshots for a moment.</summary>
    public string BackupDir => Path.Combine(options.DataDir, "backup");

    /// <summary>The mark key's file name, in Gitberth's data folder and in a whole restore's staged data.</summary>
    public const string MarkFile = "backup-mark.key";

    /// <summary>
    /// /data/backup-mark.key: automatic backups' mark key and its key pair's ID (SealedKeys), only its owner's to read, and
    /// never in a backup: no part of one holds this folder's top-level files but Gitberth's databases.
    /// </summary>
    public string MarkKey => Path.Combine(options.DataDir, MarkFile);

    /// <summary>The containers a "stop everything" save stopped: started again when it ends, or at the next start.</summary>
    public string StoppedList => Path.Combine(BackupDir, "stopped.json");

    /// <summary>The containers paused for a volume's copy: unpaused when it ends, or at the next start.</summary>
    public string PausedList => Path.Combine(BackupDir, "paused.json");

    /// <summary>The containers a folder's restore paused (a save keeps its own list): unpaused at the next start if it didn't end.</summary>
    public string RestorePausedList => Path.Combine(BackupDir, "paused-restore.json");

    /// <summary>/data/restore: the upload, Gitberth's staged data, the plan and the log.</summary>
    public string RestoreDir => Path.Combine(options.DataDir, "restore");

    public string Upload => Path.Combine(RestoreDir, "upload.gbak");
    public string UploadPart => Path.Combine(RestoreDir, "upload.gbak.part");

    /// <summary>Gitberth's data from the backup, put in place at the next start, before the database is opened.</summary>
    public string Staged => Path.Combine(RestoreDir, "staged");

    /// <summary>Written last into <see cref="Staged"/>: only a complete staging is put in place.</summary>
    public string StagedReady => Path.Combine(Staged, ".ready");

    /// <summary>
    /// A whole restore's file key for its apps on servers, sealed with the saved Gitberth's own keys (never in clear): phase
    /// two's deploys there put their data back from the upload with it. It goes with the staged data, at the restore's end.
    /// </summary>
    public string ServerKey => Path.Combine(RestoreDir, "server-key");

    /// <summary>What the staged data replaced (the fresh install's), kept until the next restore.</summary>
    public string Before => Path.Combine(RestoreDir, "before");

    /// <summary>The restore's steps and how each ended: a restore that stopped runs again from it, skipping what's done.</summary>
    public string Plan => Path.Combine(RestoreDir, "plan.json");

    /// <summary>The restore's log (secrets masked), kept across the restart.</summary>
    public string Log => Path.Combine(RestoreDir, "restore.log");

    /// <summary>Gitberth's own files and folders a backup holds, as they're named under the data folder.</summary>
    public static readonly IReadOnlyList<string> DataFiles = ["gitberth.db", "stats.db", "uptime.db", "audit.db", Analytics.AnalyticsStore.FileName];

    // [builder B, logs that last] The apps' kept logs (Settings › Logs): saved only when "App logs" is ticked, and put back
    // with the rest of Gitberth's data when a backup has them.
    public const string LogsFile = Logs.LogStore.FileName;

    /// <summary>Every file of Gitberth's own a backup may hold: the ones it always does, and the logs when they were ticked.</summary>
    public static readonly IReadOnlyList<string> AllDataFiles = [.. DataFiles, LogsFile];

    // [builder B] uploads: uploaded apps' archives (B6); configs: apps' config files (B3), mounted into their containers.
    // sites: every version of the sites' files Gitberth keeps (/data/sites/<id>/<sha>.tar); the edge gets them back from there.
    // neon: the Neon stand-ins' local CA (Databases.NeonCertificates), whose certificate moved-in apps trust: a new one would
    // leave every such app's copy of it wrong.
    public static readonly IReadOnlyList<string> DataFolders = ["keys", "compose", "logs", "uploads", "configs", "sites", "neon"];
}
