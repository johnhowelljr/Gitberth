namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Diagnosis/DiagnosisRules.Network.cs: databases that can't be reached, ports, and the health check's words.</summary>
public sealed class DiagnosisRulesNetworkPatterns : IPatternTable
{
    private const string Type = "Gitberth.Diagnosis.DiagnosisRules";

    public static IEnumerable<PatternCase> Cases =>
    [
        PatternCase.For(Type, "NoTable", "d0d03511")
            .Matches("error: relation \"orders\" does not exist", ("0", "relation \"orders\" does not exist"))
            .Matches("SqliteError: no such table: orders", ("0", "no such table"))
            .Matches("SQLSTATE[42S02]: 1146 Table 'shop.orders' doesn't exist", ("0", "Table 'shop.orders' doesn't exist"))
            .Matches("ActiveRecord::StatementInvalid (PG::UndefinedTable: ERROR:", ("0", "PG::UndefinedTable"))
            .Matches("The table `public.Order` does not exist in the current database.", ("0", "The table `public.Order` does not exist"))
            .Matches("The table main.Order does not exist in the current database.")
            .Rejects("column \"total\" does not exist")
            .Rejects("relation \"orders\" already exists")
            .Rejects("Table 'orders' already exists")
            .Rejects("The table is empty and does not exist")
            .Rejects("no such file")
            .Rejects(""),

        PatternCase.For(Type, "WrongPassword", "b0d3466d")
            .Matches("FATAL:  password authentication failed for user \"shop\"")
            .Matches("Access denied for user 'shop'@'172.18.0.5' (using password: YES)")
            .Matches("WRONGPASS invalid username-password pair or user is disabled.")
            .Matches("ReplyError: NOAUTH Authentication required.")
            .Matches("MongoServerError: Authentication failed.")
            .Matches("MongoServerError: bad auth : Authentication failed.")
            .Rejects("password authentication succeeded")
            .Rejects("Access denied for table 'orders'")
            .Rejects("MongoServerError: not authorized on shop")
            .Rejects("401 Authentication required")
            .Rejects(""),

        // Only a database's usual port, and only the container itself.
        PatternCase.For(Type, "Refused", "03d14d3b")
            .Matches("Error: connect ECONNREFUSED 127.0.0.1:5432", ("port", "5432"))
            .Matches("Error: connect ECONNREFUSED ::1:6379", ("port", "6379"))
            .Matches("connection to server at \"localhost\" (127.0.0.1), port 5432 failed: Connection refused", ("port", "5432"))
            .Matches("redis.exceptions.ConnectionError: Error 111 connecting to localhost:6379. Connection refused.", ("port", "6379"))
            .Matches("dial tcp 127.0.0.1:3306: connect: connection refused", ("port", "3306"))
            .Matches("dial tcp [::1]:27017: connect: connection refused", ("port", "27017"))
            .Matches("Npgsql.NpgsqlException (0x80004005): Failed to connect to 127.0.0.1:5432", ("port", "5432"))
            .Matches("Can't reach database server at `localhost:5432`", ("port", "5432"))
            .Matches("Can't reach database server at `localhost`:`5432`", ("port", "5432"))
            .Matches("MongoServerSelectionError: localhost:27017 refused the connection", ("port", "27017"))
            .Rejects("Error: connect ECONNREFUSED 172.18.0.9:5432")
            .Rejects("Error: connect ECONNREFUSED 127.0.0.1:8080")
            .Rejects("Postgres is ready at localhost:5432")
            .Rejects("Can't reach database server at `db:5432`")
            .Rejects("localhost:54321 refused")
            .Rejects(""),

        PatternCase.For(Type, "NoHost", "1eb0e7b3")
            .Matches("Error: getaddrinfo ENOTFOUND db", ("host", "db"))
            .Matches("Error: getaddrinfo EAI_AGAIN postgres", ("host", "postgres"))
            .Matches("getaddrinfo ENOTFOUND shop-db.example.net", ("host", "shop-db.example.net"))
            .Matches("could not translate host name \"db\" to address: Name or service not known", ("host", "db"))
            .Matches("dial tcp: lookup redis on 127.0.0.11:53: no such host", ("host", "redis"))
            .Matches("lookup db: server misbehaving", ("host", "db"))
            .Matches("Can't reach database server at `db`:`5432`", ("host", "db"))
            .Matches("Can't reach database server at `db:5432`", ("host", "db"))
            .Matches("(2005, \"Unknown MySQL server host 'mysql' (-2)\")", ("host", "mysql"))
            .Matches("php_network_getaddresses: getaddrinfo for mysql failed: Name or service not known", ("host", "mysql"))
            .Matches("nginx: [emerg] host not found in upstream \"api\" in /etc/nginx/nginx.conf:1", ("host", "api"), ("file", "/etc/nginx/nginx.conf:1"))
            .Matches("[emerg] 1#1: host not found in upstream \"api:3000\" in /etc/nginx/conf.d/default.conf:4", ("host", "api"), ("file", "/etc/nginx/conf.d/default.conf:4"))
            .Matches("System.Net.Sockets.SocketException (0xFFFDFFFF): Name or service not known (db:5432)", ("host", "db"), ("file", null))
            .Matches("Name does not resolve (db:5432)", ("host", "db"))
            .Matches("java.net.UnknownHostException: db", ("host", "db"))
            .Rejects("host not found in upstream api")
            .Rejects("socket.gaierror: [Errno -2] Name does not resolve")
            .Rejects("Can't reach database server at `localhost`:`5432`")
            .Rejects("Can't reach database server at `127.0.0.1:5432`")
            .Rejects("lookup db on 127.0.0.11:53: i/o timeout")
            .Rejects("ENOTFOUND")
            .Rejects("could not translate host name")
            .Rejects(""),

        PatternCase.For(Type, "LocalDatabase", "12f224dd")
            .Matches("postgres://shop:pw@localhost:5432/shop", ("port", "5432"))
            .Matches("redis://127.0.0.1", ("port", null))
            .Matches("mysql://root@[::1]:3306/shop", ("port", "3306"))
            .Matches("postgresql+asyncpg://localhost/shop", ("port", null))
            .Matches("redis://localhost?db=1", ("port", null))
            .Rejects("postgres://shop:pw@db:5432/shop")
            .Rejects("postgres://localhost.test/shop")
            .Rejects("redis://localhost:x")
            .Rejects("localhost:5432")
            .Rejects("postgres://db/x@localhost/shop")
            .Rejects(""),

        PatternCase.For(Type, "DatabaseScheme", "791b9a76")
            .Matches("postgres://db/shop", ("scheme", "postgres"))
            .Matches("postgresql+asyncpg://db/shop", ("scheme", "postgresql"))
            .Matches("redis://cache", ("scheme", "redis"))
            .Matches("rediss://cache", ("scheme", "rediss"))
            .Matches("mysql2://db/shop", ("scheme", "mysql2"))
            .Matches("MYSQL://db/shop", ("scheme", "MYSQL"))
            .Matches("mariadb://db/shop", ("scheme", "mariadb"))
            .Matches("mongodb+srv://db/shop", ("scheme", "mongodb"))
            .Rejects("https://db/shop")
            .Rejects("jdbc:postgresql://db/shop")
            .Rejects("postgres:/db")
            .Rejects("postgresql+://db")
            .Rejects("sqlite:///shop.db")
            .Rejects(""),

        PatternCase.For(Type, "PortTaken", "35c22fd7")
            .Matches("driver failed programming external connectivity: Bind for 0.0.0.0:8080 failed: port is already allocated.", ("port", "8080"))
            .Matches("Bind for :::8080 failed: port is already allocated", ("port", "8080"))
            .Matches("failed to bind host port: listen tcp4 0.0.0.0:3000: bind: address already in use", ("port", "3000"))
            .Matches("listen tcp :80: bind: address already in use", ("port", "80"))
            .Matches("listen tcp6 [::]:443: bind: address already in use", ("port", "443"))
            .Matches("ports are not available: exposing port TCP 0.0.0.0:5000 -> 127.0.0.1:0: listen tcp 0.0.0.0:5000: bind: refused", ("port", "5000"))
            // The app's own port, inside its container.
            .Rejects("Error: listen EADDRINUSE: address already in use :::3000")
            .Rejects("Bind for 0.0.0.0:8080 failed: no such address")
            .Rejects("listen tcp 0.0.0.0:80: bind: permission denied")
            .Rejects(""),

        PatternCase.For(Type, "Unanswered", "a3039296")
            .Matches("gb-shop didn't open port 8080 within 60 seconds.", ("0", "didn't open port"))
            .Matches("Health check failed for http://172.18.0.5:8080/: HTTP 500", ("0", "Health check failed for "))
            .Rejects("The new container exited (code 1).")
            .Rejects("The Health check failed for a reason")
            .Rejects("didn't open the port")
            .Rejects(""),

        PatternCase.For(Type, "Elsewhere", "1f084499")
            .Matches("It listens on 4000, not 8080: set its web port on the Network tab, or have it listen on $PORT.", ("ports", "4000"), ("inside", null))
            .Matches("It listens on 3000, 4000 and 9000, not 8080: set its web port", ("ports", "3000, 4000 and 9000"), ("inside", null))
            .Matches("It listens on 5000 only inside its container (127.0.0.1): have it listen on 0.0.0.0, on $PORT.", ("ports", "5000"), ("inside", " only inside its container"))
            .Rejects("It listens on port 4000, not 8080, so its web port moves to 4000.")
            .Rejects("It listens on 4000.")
            .Rejects("It doesn't listen on any other port either: have it listen on $PORT.")
            .Rejects(""),

        PatternCase.For(Type, "Numbers", "973e1ba8")
            .FindsAll("3000, 4000 and 9000", "3000", "4000", "9000")
            .Matches("4000", ("0", "4000"))
            .Rejects("none")
            .Rejects(""),

        PatternCase.For(Type, "Listening", "51bbb378")
            .Matches("Server listening on http://localhost:3000", ("host", "localhost"), ("port", "3000"))
            .Matches("[INFO] Listening at: http://0.0.0.0:8000 (1)", ("host", "0.0.0.0"), ("port", "8000"))
            .Matches("ready - started server on 0.0.0.0:3000, url: http://localhost:3000", ("host", "0.0.0.0"), ("port", "3000"))
            .Matches("serving on *:8080", ("host", "*"), ("port", "8080"))
            .Matches("bound to [::1]:5000", ("host", "[::1]"), ("port", "5000"))
            .Matches("Example app listening on port 4000", ("host", null), ("port", "4000"))
            .Matches("Server is running at port: 8081", ("host", null), ("port", "8081"))
            .Matches("➜  Local:   http://127.0.0.1:5173/", ("host", "127.0.0.1"), ("port", "5173"))
            .Matches("INFO:     Uvicorn running on http://10.0.0.4:8000 (Press CTRL+C to quit)", ("host", "10.0.0.4"), ("port", "8000"))
            .Matches("Now listening on: http://[::]:8080", ("host", "[::]"), ("port", "8080"))
            .Matches("* Running on http://192.168.1.4:5000", ("host", "192.168.1.4"), ("port", "5000"))
            .Rejects("listening")
            .Rejects("started at 10:30")
            .Rejects("the port is 3000")
            .Rejects("listening on port 1")
            .Rejects("listening on port 123456")
            .Rejects("Local time: 12:30")
            .Rejects(""),

        PatternCase.For(Type, "HealthFailed", "a95a0dd4")
            .Matches("Health check failed for http://172.18.0.5:8080/healthz: HTTP 404", ("path", "/healthz"), ("status", "404"))
            .Matches("Health check failed for https://172.18.0.5/: HTTP 500", ("path", "/"), ("status", "500"))
            .Rejects("Health check failed for http://172.18.0.5:8080/healthz: it didn't answer in time")
            .Rejects("Health check failed for http://172.18.0.5:8080: HTTP 500")
            .Rejects("Health check failed for http://172.18.0.5:8080/: HTTP 50")
            .Rejects("Health check failed for http://172.18.0.5:8080/: HTTP 5000")
            .Rejects("The Health check failed for http://172.18.0.5:8080/: HTTP 500")
            .Rejects(""),

        PatternCase.For(Type, "NobodyListens", "90adb7a6")
            .Matches("Error: connect ECONNREFUSED 127.0.0.1:5432", ("address", "127.0.0.1:5432"), ("unknown", null))
            .Matches("Error: connect ECONNREFUSED ::1:5432", ("address", "::1:5432"))
            .Matches("dial tcp [::1]:5432: connect: connection refused", ("address", "[::1]:5432"))
            .Matches("dial tcp 172.18.0.3:6379: connect: connection refused", ("address", "172.18.0.3:6379"))
            .Matches("System.Net.Http.HttpRequestException: Connection refused (localhost:9200)", ("address", "localhost:9200"))
            .Matches("ConnectionRefusedError: [Errno 111] Connection refused", ("address", null), ("unknown", null))
            .Matches("socket.gaierror: [Errno -2] Name does not resolve", ("unknown", "Name does not resolve"), ("address", null))
            .Matches("socket.gaierror: [Errno -2] Name or service not known", ("unknown", "Name or service not known"))
            .Matches("java.net.ConnectException: Connection refused", ("address", null))
            .Rejects("ECONNREFUSED")
            .Rejects("dial tcp 172.18.0.3:6379: i/o timeout")
            .Rejects("connection refused")
            .Rejects("[Errno 110] Connection timed out")
            .Rejects(""),

        PatternCase.For(Type, "NoUrl", "5867128e")
            .Matches("TypeError: Invalid URL", ("input", null))
            .Matches("requests.exceptions.MissingSchema: Invalid URL 'shop.example/api': No scheme supplied.", ("input", "shop.example/api"))
            .Matches("System.UriFormatException: Invalid URI: The format of the URI could not be determined.", ("input", null))
            .Matches("java.net.MalformedURLException: no protocol: shop.example", ("input", "shop.example"))
            .Rejects("Invalid URL")
            .Rejects("java.net.MalformedURLException: unknown protocol: shop")
            .Rejects(""),

        PatternCase.For(Type, "UrlInput", "2b71df78")
            .Matches("input: 'shop.example'", ("input", "shop.example"))
            .Matches("input: ''", ("input", ""))
            .Rejects("the input: 'shop.example'")
            .Rejects("input: undefined")
            .Rejects(""),

        PatternCase.For(Type, "HoldsAddress", "7887d621")
            .Matches("DATABASE_URL")
            .Matches("SearchUri")
            .Matches("API_ENDPOINT")
            .Matches("CORS_ORIGIN")
            .Rejects("URL_PREFIX")
            .Rejects("API_KEY")
            .Rejects("ORIGINS")
            .Rejects(""),

        PatternCase.For(Type, "HostName", "5761db3f")
            .Matches("shop.example")
            .Matches("api-2.shop.example.net")
            .Matches("Shop.Example/api/v1")
            .Matches("shop.example/")
            .Rejects("https://shop.example")
            .Rejects("localhost")
            .Rejects("10.0.0.80")
            .Rejects("shop.example:8080")
            .Rejects("-shop.example")
            .Rejects("the shop.example")
            .Rejects("shop.example is it")
            .Rejects(""),

        PatternCase.For(Type, "NoSsl", "719c1725")
            .Matches("Error: The server does not support SSL connections")
            .Matches("connection to server at \"db\" (172.18.0.3), port 5432 failed: server does not support SSL, but SSL was required")
            .Matches("pq: SSL is not enabled on the server")
            .Rejects("server does not support SSL")
            .Rejects("The server does not support secure connections")
            .Rejects("self signed certificate in certificate chain")
            .Rejects(""),

        PatternCase.For(Type, "NoDatabase", "4ba39ad0")
            .Matches("FATAL:  database \"shop\" does not exist", ("name", "shop"))
            .Matches("ERROR 1049 (42000): Unknown database 'shop'", ("name", "shop"))
            .Rejects("ERROR:  relation \"orders\" does not exist")
            .Rejects("database \"shop\" already exists")
            .Rejects("mydatabase \"shop\" does not exist")
            .Rejects("Unknown database ''")
            .Rejects(""),

        PatternCase.For(Type, "HostRefused", "b4fd5e22")
            .Matches("django.core.exceptions.DisallowedHost: Invalid HTTP_HOST header: '172.18.0.5:8080'. You may need to add '172.18.0.5' to ALLOWED_HOSTS.", ("django", "Invalid HTTP_HOST header"), ("host", "172.18.0.5:8080"))
            .Matches("[ActionDispatch::HostAuthorization::DefaultResponseApp] Blocked hosts: 172.18.0.5:8080", ("django", null), ("host", "172.18.0.5:8080"))
            .Matches("Blocked host: shop.example", ("host", "shop.example"))
            .Matches("Blocked hosts: shop.example, www.shop.example", ("host", "shop.example"))
            .Rejects("Invalid HTTP_HOST header")
            .Rejects("Blocked hosts:")
            .Rejects(""),

        PatternCase.For(Type, "InUse", "8d69f26a")
            .Matches("Error: listen EADDRINUSE: address already in use :::3000", ("port", "3000"))
            .Matches("Error: listen EADDRINUSE: address already in use 0.0.0.0:3000", ("port", "3000"))
            .Matches("listen tcp :8080: bind: address already in use", ("port", "8080"))
            .Matches("listen tcp4 0.0.0.0:8080: bind: address already in use", ("port", "8080"))
            .Matches("[ERROR] Connection in use: ('0.0.0.0', 8000)", ("port", "8000"))
            .Matches("-e:1:in `initialize': Address in use - bind(2) for \"0.0.0.0\" port 3000 (Errno::EADDRINUSE)", ("port", "3000"))
            .Matches("OSError: [Errno 98] Address in use", ("port", null))
            .Matches("OSError: [Errno 98] Address already in use", ("port", null))
            .Rejects("the port is in use")
            .Rejects("EADDRINUSE")
            .Rejects("email address already used")
            .Rejects(""),

        PatternCase.For(Type, "PortDenied", "efae95f4")
            .Matches("Error: listen EACCES: permission denied 0.0.0.0:80", ("port", "80"))
            .Matches("Error: listen EACCES: permission denied :::443", ("port", "443"))
            .Matches("listen tcp :80: bind: permission denied", ("port", "80"))
            .Matches("listen tcp4 0.0.0.0:80: bind: permission denied", ("port", "80"))
            .Matches("nginx: [emerg] bind() to 0.0.0.0:80 failed (13: Permission denied)", ("port", "80"))
            .Rejects("Error: listen EACCES: permission denied /run/app.sock")
            .Rejects("bind() to 0.0.0.0:80 failed (98: Address in use)")
            .Rejects("listen tcp :80: bind: address already in use")
            .Rejects(""),
    ];
}
