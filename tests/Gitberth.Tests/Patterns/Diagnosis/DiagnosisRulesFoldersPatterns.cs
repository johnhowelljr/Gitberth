namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Diagnosis/DiagnosisRules.Folders.cs: a write that was refused, and the paths an app's settings name.</summary>
public sealed class DiagnosisRulesFoldersPatterns : IPatternTable
{
    private const string Type = "Gitberth.Diagnosis.DiagnosisRules";

    public static IEnumerable<PatternCase> Cases =>
    [
        PatternCase.For(Type, "Denied", "50a5c861")
            .Matches("Unhandled exception. System.UnauthorizedAccessException: Access to the path '/data' is denied.", ("path", "/data"), ("ro", null))
            .Matches("Error: EACCES: permission denied, mkdir '/app/uploads'", ("path", "/app/uploads"), ("ro", null))
            .Matches("Error: EROFS: read-only file system, open '/app/log.txt'", ("path", "/app/log.txt"), ("ro", "EROFS: read-only file system"))
            .Matches("PermissionError: [Errno 13] Permission denied: '/data/shop.db'", ("path", "/data/shop.db"), ("ro", null))
            .Matches("OSError: [Errno 30] Read-only file system: '/srv/cache'", ("path", "/srv/cache"), ("ro", "30"))
            .Matches("panic: open /data/store.json: permission denied", ("path", "/data/store.json"), ("ro", null))
            .Matches("mkdir /var/lib/shop: read-only file system", ("path", "/var/lib/shop"), ("ro", "read-only file system"))
            .Matches("unlink /data/a.lock: permission denied", ("path", "/data/a.lock"))
            .Matches("mkdir: can't create directory '/data/cache': Permission denied", ("path", "/data/cache"), ("ro", null))
            .Matches("mkdir: cannot create directory ‘/data/my cache’: Permission denied", ("path", "/data/my cache"))
            .Matches("/bin/sh: 1: cannot create /data/x: Permission denied", ("path", "/data/x"))
            .Matches("cp: cannot create file '/etc/x': Read-only file system", ("path", "/etc/x"), ("ro", "Read-only file system"))
            .Matches("touch: cannot touch '/data/x': Permission denied", ("path", "/data/x"))
            .Matches("java.nio.file.AccessDeniedException: /data/index", ("path", "/data/index"))
            .Matches("java.io.FileNotFoundException: /data/shop.log (Permission denied)", ("path", "/data/shop.log"))
            .Matches("PHP Warning:  file_put_contents(/var/www/html/storage/x.log): Failed to open stream: Permission denied in /var/www/html/a.php", ("path", "/var/www/html/storage/x.log"))
            .Matches("Errno::EACCES: Permission denied @ dir_s_mkdir - /app/tmp", ("path", "/app/tmp"))
            // A path of its own folder's: nothing says which that is.
            .Rejects("Access to the path 'data' is denied.")
            .Rejects("Error: EACCES: permission denied, mkdir 'uploads'")
            .Rejects("open store.json: permission denied")
            // Something else was refused, or something else is wrong with the path.
            .Rejects("Error: listen EACCES: permission denied 0.0.0.0:80")
            .Rejects("ERROR:  permission denied for table orders")
            .Rejects("Error: ENOENT: no such file or directory, open '/data/x'")
            .Rejects("FileNotFoundError: [Errno 2] No such file or directory: '/data/x'")
            .Rejects("reopen /data/x: permission denied")
            .Rejects("java.io.FileNotFoundException: /data/shop.log (No such file or directory)")
            .Rejects("Permission denied")
            .Rejects(""),

        PatternCase.For(Type, "SqliteShut", "80f0bc00")
            .Matches("SQLite Error 14: 'unable to open database file'.", ("0", "unable to open database file"))
            .FindsAll("SQLITE_CANTOPEN: unable to open database file", "SQLITE_CANTOPEN", "unable to open database file")
            .Matches("SqliteError: attempt to write a readonly database", ("0", "attempt to write a readonly database"))
            .Matches("code: 'SQLITE_READONLY_DIRECTORY'", ("0", "SQLITE_READONLY"))
            .Rejects("SQLITE_BUSY: database is locked")
            .Rejects("unable to open file")
            .Rejects("no such table: orders")
            .Rejects(""),

        // A value that is a path, or a SQLite connection string or URL with one.
        PatternCase.For(Type, "DataPath", "42ad0aac")
            .Matches("/data/files", ("path", "/data/files"), ("sqlite", null))
            .Matches("Data Source=/data/shop.db;Cache=Shared", ("path", "/data/shop.db"), ("sqlite", "Data Source="))
            .Matches("DataSource = /data/shop.db", ("path", "/data/shop.db"), ("sqlite", "DataSource = "))
            .Matches("Mode=ReadWrite;Filename=/var/lib/shop.db", ("path", "/var/lib/shop.db"), ("sqlite", "Filename="))
            .Matches("file:/data/dev.db?connection_limit=1", ("path", "/data/dev.db"), ("sqlite", "file:"))
            .Matches("file:///data/dev.db", ("path", "/data/dev.db"), ("sqlite", "file://"))
            // SQLAlchemy: three slashes, then the path, which has one of its own when it's absolute.
            .Matches("sqlite:////data/shop.db", ("path", "/data/shop.db"), ("sqlite", "sqlite:///"))
            .Matches("sqlite3:/data/shop.db", ("path", "/data/shop.db"), ("sqlite", "sqlite3:"))
            .Rejects("sqlite:///shop.db")
            .Rejects("Data Source=shop.db")
            .Rejects("file:./dev.db")
            .Rejects("./data/files")
            .Rejects("data/files")
            .Rejects("/")
            .Rejects("//cdn.example.com/x")
            .Rejects("https://example.com/data")
            .Rejects("postgres://shop@db:5432/shop")
            .Rejects("profile:/x")
            .Rejects(""),

        PatternCase.For(Type, "DatabaseFile", "e2ea8940")
            .Matches("/data/shop.db", ("1", "db"))
            .Matches("/data/SHOP.DB3", ("1", "DB3"))
            .Matches("shop.sqlite", ("1", "sqlite"))
            .Matches("shop.sqlite3", ("1", "sqlite3"))
            .Rejects("shop.db-wal")
            .Rejects("shop.dbx")
            .Rejects("shop.sqlite4")
            .Rejects("shopdb")
            .Rejects("shop.db/x")
            .Rejects(""),

        PatternCase.For(Type, "KeepsFiles", "9422442a")
            .Matches("UPLOADS_DIR", ("1", "UPLOADS"), ("2", "DIR"))
            .Matches("Files__Folder", ("1", "Files"), ("2", "Folder"))
            .Matches("Email__FolderPath", ("1", "Email"), ("2", "FolderPath"))
            .Matches("STORAGE_PATH", ("1", "STORAGE"), ("2", "PATH"))
            .Matches("SHOP_DATA_DIRECTORY", ("1", "DATA"), ("2", "DIRECTORY"))
            .Matches("MEDIA_ROOT")
            .Matches("DATADIR")
            .Matches("backup.location")
            .Matches("MAILS_FOLDER_PATH", ("2", "FOLDER_PATH"))
            .Rejects("BASE_PATH")
            .Rejects("NODE_PATH")
            .Rejects("PATH")
            .Rejects("UPLOADS_DIRS")
            .Rejects("UPLOADS_URL")
            .Rejects("DATA")
            .Rejects("DATA_DIR_MODE")
            .Rejects(""),

        // A file by its name alone, in the app's own folder.
        PatternCase.For(Type, "FileInValue", "831a34c1")
            .Matches("Data Source=shop.db", ("whole", "shop.db"), ("file", "shop.db"))
            .Matches("file:./dev.db", ("whole", "./dev.db"), ("file", "dev.db"))
            .Matches("file:./dev.db?connection_limit=1", ("whole", "./dev.db"))
            .Matches("shop.db", ("file", "shop.db"))
            .Matches("./shop.old.db", ("file", "shop.old.db"))
            .FindsAll("Data Source=shop.db;Log=shop.log", "=shop.db", "=shop.log")
            .Rejects("/data/shop.db")
            .Rejects("Data Source=/data/shop.db")
            .Rejects("data/shop.db")
            .Rejects("../shop.db")
            .Rejects("shop")
            .Rejects("shop.db-wal")
            .Rejects("1.2")
            .Rejects("my shop.db")
            .Rejects(""),
    ];
}
