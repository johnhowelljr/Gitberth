namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Databases/DatabaseUrls.cs: a MySQL and a MongoDB connection string's parts (the file's other patterns are still on StillToWrite.txt).</summary>
public sealed class DatabaseUrlsPatterns : IPatternTable
{
    private const string Type = "Gitberth.Databases.DatabaseUrls";

    public static IEnumerable<PatternCase> Cases =>
    [
        // mysql://, mysql2:// or mariadb://, then user:password@ (both may be missing), a host (or [IPv6]), :port, /database, ?query.
        PatternCase.For(Type, "MySqlPattern", "3f1ee237")
            .Matches("mysql://shop:p%40ss@mysql:3306/shop?ssl-mode=REQUIRED",
                ("scheme", "mysql"), ("user", "shop"), ("pass", "p%40ss"), ("host", "mysql"), ("port", "3306"), ("db", "shop"), ("rest", "?ssl-mode=REQUIRED"))
            .Matches("mariadb://h/db", ("scheme", "mariadb"), ("user", null), ("host", "h"), ("port", null), ("db", "db"), ("rest", null))
            .Matches("MYSQL2://u@[::1]:3307/d", ("scheme", "MYSQL2"), ("user", "u"), ("pass", null), ("host", "[::1]"), ("port", "3307"))
            .Matches("mysql://u:p@h", ("db", null))
            .Rejects("postgres://u:p@h/d")
            .Rejects("mysqlx://u:p@h/d")
            .Rejects("mysql:/h/d")
            .Rejects("mysql://u:p@h:123456/d")
            .Rejects("jdbc:mysql://h/d"),
        // mongodb:// or mongodb+srv://, then user:password@ (both may be missing), one or more hosts (with ports, or [IPv6]), /database, ?options.
        PatternCase.For(Type, "MongoPattern", "e2a4a7b5")
            .Matches("mongodb://shop:p%40ss@mongodb:27017/shop?authSource=shop",
                ("scheme", "mongodb"), ("user", "shop"), ("pass", "p%40ss"), ("hosts", "mongodb:27017"), ("db", "shop"), ("rest", "?authSource=shop"))
            .Matches("mongodb+srv://u:p@cluster0.example.net/?retryWrites=true", ("scheme", "mongodb+srv"), ("hosts", "cluster0.example.net"), ("db", ""), ("rest", "?retryWrites=true"))
            .Matches("MONGODB://a:1,b:2,[::1]:3", ("scheme", "MONGODB"), ("user", null), ("hosts", "a:1,b:2,[::1]:3"), ("db", null), ("rest", null))
            .Matches("mongodb://u@h/d", ("user", "u"), ("pass", null), ("hosts", "h"), ("db", "d"))
            .Rejects("mongodb://u:p@/d")
            .Rejects("mongodb:/h/d")
            .Rejects("mongo://h/d")
            .Rejects("mongodb://u:p@h@x/d")
            .Rejects("postgres://u:p@h/d"),
    ];
}
