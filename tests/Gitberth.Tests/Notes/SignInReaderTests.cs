using Gitberth.Notes;

namespace Gitberth.Tests.Notes;

/// <summary>What apps print about signing in when they first start, as they really write it, and what only looks like it.</summary>
public sealed class SignInReaderTests
{
    private static string Read(string output)
    {
        var reader = new SignInReader();
        return string.Join(" | ", output.Split('\n').SelectMany(line => reader.Read(line.TrimEnd('\r'))).Select(f => $"{f.Label}={f.Value}{(f.Secret ? "" : " (shown)")}"));
    }

    public static TheoryData<string, string, string> Real => new()
    {
        {
            "qBittorrent",
            """
            ******** Information ********
            To control qBittorrent, access the WebUI at: http://localhost:8080
            The WebUI administrator username is: admin
            The WebUI administrator password was not set. A temporary password is provided for this session: QGvbCS5vE
            You should set your own password in program preferences.
            """,
            "User name=admin (shown) | Temporary password=QGvbCS5vE"
        },
        {
            "File Browser",
            """
            2026/07/19 07:52:52 No config file used
            2026/07/19 07:52:52 User 'admin' initialized with randomly generated password: w1KjT2nq8ZxP
            2026/07/19 07:52:52 Listening on [::]:80
            """,
            "User name=admin (shown) | Password=w1KjT2nq8ZxP"
        },
        {
            "Jenkins",
            """
            *************************************************************
            *************************************************************

            Jenkins initial setup is required. An admin user has been created and a password generated.
            Please use the following password to proceed to installation:

            5f1c6a0f3e9b4d5e8a7c2b1d0e9f8a7b

            This may also be found at: /var/jenkins_home/secrets/initialAdminPassword

            *************************************************************
            """,
            "Password=5f1c6a0f3e9b4d5e8a7c2b1d0e9f8a7b"
        },
        {
            "Elasticsearch",
            """
            ✅ Elasticsearch security features have been automatically configured!
            ✅ Authentication is enabled and cluster connections are encrypted.

            ℹ️  Password for the elastic user (reset with `bin/elasticsearch-reset-password -u elastic`):
              lhQpLELkjkrawaBoaz0Q

            ℹ️  HTTP CA certificate SHA-256 fingerprint:
              a52dd93511e8c6045e21f16654b77c9ee0f34aea26d9f40320b531c474676228
            """,
            "User name=elastic (shown) | Password=lhQpLELkjkrawaBoaz0Q"
        },
        {
            "Jupyter",
            """
            [I 2026-01-01 12:00:00.000 ServerApp] Serving notebooks from local directory: /home/jovyan
            [I 2026-01-01 12:00:00.000 ServerApp] http://4f5d0e7d0b5a:8888/lab?token=4bdaa3a9c1f04e6d8b7a5c3e2f1d0b9a8c7e6f5d4b3a2c1e
                Or copy and paste one of these URLs:
                    http://127.0.0.1:8888/lab?token=4bdaa3a9c1f04e6d8b7a5c3e2f1d0b9a8c7e6f5d4b3a2c1e
            """,
            "Token=4bdaa3a9c1f04e6d8b7a5c3e2f1d0b9a8c7e6f5d4b3a2c1e | Token=4bdaa3a9c1f04e6d8b7a5c3e2f1d0b9a8c7e6f5d4b3a2c1e"
        },
        {
            "Vault",
            """
            The unseal key and root token are displayed below in case you want to
            seal/unseal the Vault or re-authenticate.

            Unseal Key: 1+yv+v5mz+aSCK67X6slL3ECxb4UDL8ujWZU/ONBpn0=
            Root Token: s.XmpNPoi9sRhYtdKHaQhkHP6x
            """,
            "Unseal key=1+yv+v5mz+aSCK67X6slL3ECxb4UDL8ujWZU/ONBpn0= | Root token=s.XmpNPoi9sRhYtdKHaQhkHP6x"
        },
        {
            "MySQL",
            """
            2026-01-01 00:00:00+00:00 [Note] [Entrypoint]: Database files initialized
            2026-01-01 00:00:00+00:00 [Note] [Entrypoint]: GENERATED ROOT PASSWORD: Ahpie3shieyo7Oo
            """,
            "Root password=Ahpie3shieyo7Oo"
        },
        { "ArangoDB", "GENERATED ROOT PASSWORD: JX3aDcRtYSW6Gm1F", "Root password=JX3aDcRtYSW6Gm1F" },
        { "Rancher", "2026/01/01 00:00:00 [INFO] Bootstrap Password: 7kq2hx9tz4", "Bootstrap password=7kq2hx9tz4" },
        { "Pi-hole", "  [i] No password set in environment or config file, assigning random password: gkW1Ff-Z", "Password=gkW1Ff-Z" },
        {
            "Directus",
            """
            [09:05:22.123] INFO: Adding first admin user...
            [09:05:22.124] INFO: No admin email provided. Defaulting to "admin@example.com"
            [09:05:22.125] INFO: No admin password provided. Defaulting to "8eFmz5VbQxT2"
            """,
            "User name=admin@example.com (shown) | Password=8eFmz5VbQxT2"
        },
        {
            "Nginx Proxy Manager",
            "[1/1/2026] [12:00:00 AM] [Setup    ] › ℹ  info      Creating a new user: admin@example.com with password: changeme",
            "User name=admin@example.com (shown) | Password=changeme"
        },
        {
            "MinIO",
            """
            API: http://172.17.0.2:9000  http://127.0.0.1:9000
               RootUser: minioadmin
               RootPass: minioadmin
            """,
            "User name=minioadmin (shown) | Root password=minioadmin"
        },
        {
            "MinIO's warning",
            "WARNING: Detected default credentials 'minioadmin:minioadmin', we recommend that you change these values with 'MINIO_ROOT_USER' and 'MINIO_ROOT_PASSWORD' environment variables",
            "User name=minioadmin (shown) | Password=minioadmin"
        },
        {
            "GitLab",
            """
            Notes:
            Default admin account has been configured with following details:
            Username: root
            Password: You didn't opt-in to print initial root password to STDOUT.
            Password stored to /etc/gitlab/initial_root_password. This file will be cleaned up in first reconfigure run after 24 hours.
            """,
            "User name=root (shown) | Password file=/etc/gitlab/initial_root_password (shown)"
        },
        {
            "code-server",
            "[2026-01-01T00:00:00.000Z] info    - Using password from /home/coder/.config/code-server/config.yaml",
            "Password file=/home/coder/.config/code-server/config.yaml (shown)"
        },
        {
            "Airflow",
            "standalone | Login with username: admin  password: x8Vw5cF2QmZt",
            "User name=admin (shown) | Password=x8Vw5cF2QmZt"
        },
        {
            "Airflow 3",
            "Simple auth manager | Password for user 'admin': x8Vw5cF2QmZt",
            "User name=admin (shown) | Password=x8Vw5cF2QmZt"
        },
        {
            "Spring Boot",
            """
            2026-01-01T00:00:00.000Z  WARN 1 --- [main] .s.s.UserDetailsServiceAutoConfiguration :

            Using generated security password: 8e557245-73e2-4286-969a-ff57fe326336

            This generated password is for development use only. Your security configuration must be updated before running your application in production.
            """,
            "Password=8e557245-73e2-4286-969a-ff57fe326336"
        },
        {
            "Frigate",
            """
            [2026-01-01 00:00:00] frigate.app                    INFO    : ********************************************************
            [2026-01-01 00:00:00] frigate.app                    INFO    : ***    Auth is enabled, but no users exist.          ***
            [2026-01-01 00:00:00] frigate.app                    INFO    : ***    Created a default user:                       ***
            [2026-01-01 00:00:00] frigate.app                    INFO    : ***    User: admin                                   ***
            [2026-01-01 00:00:00] frigate.app                    INFO    : ***    Password: 2b6d0fa2c4e8                        ***
            """,
            "User name=admin (shown) | Password=2b6d0fa2c4e8"
        },
        {
            "TeamCity",
            "[TeamCity] Super user authentication token: 5843782387457863123 (use empty username with the token as the password to access the server)",
            "Super user token=5843782387457863123"
        },
        {
            "OpenVPN Access Server",
            "Auto-generated pass = \"7iHqvKt5FjjW\". Setting in db...",
            "Password=7iHqvKt5FjjW"
        },
        {
            "NiFi",
            """
            Generated Username [3c7d8b5d-2b28-4c9f-a5c1-1df4e2e4e4a9]
            Generated Password [fM1vBqXq1l6eQ5d8bW1tXo4f0a3rJmQk]
            """,
            "User name=3c7d8b5d-2b28-4c9f-a5c1-1df4e2e4e4a9 (shown) | Password=fM1vBqXq1l6eQ5d8bW1tXo4f0a3rJmQk"
        },
        {
            "Komga",
            "Initial user created. Login: admin@example.org, Password: kM3nQ8xZ",
            "User name=admin@example.org (shown) | Password=kM3nQ8xZ"
        },
        {
            "Stalwart",
            "🔑 Your administrator account is 'admin' with password 'w95Yuiu36E'.",
            "User name=admin (shown) | Password=w95Yuiu36E"
        },
        {
            "mongo-express",
            "basicAuth credentials are \"admin:pass\", it is recommended you change this in your config.js!",
            "User name=admin (shown) | Password=pass"
        },
        // Home-made ones.
        { "a home-made app", "Admin password: hunter2", "Password=hunter2" },
        { "a home-made app's box", "│  Password: k3jh4k5j  │", "Password=k3jh4k5j" },
        { "a home-made app's key", "Your sign-in key is ej_3kXbQ9vT2mZc7RpL", "Sign-in key=ej_3kXbQ9vT2mZc7RpL" },
        { "a new API key", "Created your first API key: sk_9f3kX2vQ7mT4", "API key=sk_9f3kX2vQ7mT4" },
        { "a setup code on its own line", "Open the app and enter this setup code:\n\n  483920174652\n", "Setup code=483920174652" },
        { "default credentials", "Default credentials: admin / admin123", "User name=admin (shown) | Password=admin123" },
        { "a password that's the user name", "Default login: user admin, password: admin", "User name=admin (shown) | Password=admin" },
        { "a user name in the sentence", "Login with user owner, password: x7Kq29Lm", "User name=owner (shown) | Password=x7Kq29Lm" },
        { "nothing but a space before it", "Created user owner with password x7Kq29Lm", "User name=owner (shown) | Password=x7Kq29Lm" },
        { "a token with nothing but a space before it", "Admin token 9f3kX2vQ7mT4", "Admin token=9f3kX2vQ7mT4" },
        { "the user's password isn't a user name", "Dashboard user password: x7Kq29Lm", "Password=x7Kq29Lm" },
        { "nor is a login code", "Your login code: 7KQ29-LMP83", "Login code=7KQ29-LMP83" },
        { "a name in one word", "Wrote the config, adminPassword=x7Kq29Lm", "Password=x7Kq29Lm" },
        { "a password with a full stop", "The admin password is x7Kq29Lm.", "Password=x7Kq29Lm" },
        { "the user name after", "Generated password: x7Kq29Lm\nUsername: owner", "Password=x7Kq29Lm | User name=owner (shown)" },
        { "colors", "\u001b[32minfo\u001b[0m Admin password: \u001b[1mx7Kq29Lm\u001b[0m", "Password=x7Kq29Lm" },
        { "JSON's message", """{"level":"info","time":1767225600,"msg":"Admin password: x7Kq29Lm"}""", "Password=x7Kq29Lm" },
        { "JSON's fields", """{"level":"info","message":"Created the default admin","username":"admin","password":"x7Kq29Lm"}""", "User name=admin (shown) | Password=x7Kq29Lm" },
        { "logfmt", "level=info msg=\"created default admin\" user=admin password=x7Kq29Lm", "User name=admin (shown) | Password=x7Kq29Lm" },
        { "unseal keys", "Unseal Key 1: 1+yv+v5mz+aSCK67X6slL3ECxb4U\nUnseal Key 2: 9+yv+v5mz+aSCK67X6slL3ECxb4U", "Unseal key 1=1+yv+v5mz+aSCK67X6slL3ECxb4U | Unseal key 2=9+yv+v5mz+aSCK67X6slL3ECxb4U" },
    };

    [Theory, MemberData(nameof(Real))]
    public void What_an_app_prints_about_signing_in_is_read(string app, string output, string expected)
    {
        Assert.True(Read(output) == expected, $"{app}: {Read(output)}");
    }

    public static TheoryData<string> Others =>
    [
        // Nothing's given.
        "Admin password: not set",
        "Admin password: ********",
        "Admin password: <hidden>",
        "Admin password: ${ADMIN_PASSWORD}",
        "Admin password: [redacted]",
        "admin password = xxxxxxxx",
        "Admin password: configured",
        "Admin password:",
        "The default password is insecure",
        "Your password is weak",
        "Enter your password to continue",
        "Your password must be at least 12 characters",
        "Password: the one you chose when you signed up",
        "A password is required for the admin user",
        "Set the admin password with ADMIN_PASSWORD",
        "[NOTICE] You are using a plain text `ADMIN_TOKEN` which is insecure.",
        "Admin password hash: $2b$10$N9qo8uLOickgx2ZMRZoMyeIjZAgcfl7p92ldGxad68LJZdL17lhWy",
        "Created admin with password $argon2id$v=19$m=65536,t=3,p=4$c29tZXNhbHQ",
        "Reset your password at: https://example.com/reset/3f9c2a1b",
        // Another service's, or somebody else's.
        "Database password: x7Kq29Lm",
        "DB_PASSWORD=x7Kq29Lm",
        "dbPassword: x7Kq29Lm",
        "appDbPassword: x7Kq29Lm",
        "Password hashing uses argon2id",
        "Default password hashing: argon2id",
        "Connecting to postgres with user app and password x7Kq29Lm",
        "smtp password: x7Kq29Lm",
        "JWT secret: x7Kq29LmPq83",
        "Login failed for user 'bob' with password 'x7Kq29Lm'",
        "Password authentication failed for user \"postgres\"",
        "OpenAI API key: sk-x7Kq29LmPq83",
        "Using access token: eyJhbGciOiJIUzI1NiJ9",
        "Using password from /run/secrets/admin_password",
        "172.17.0.1 - - [01/Jan/2026:00:00:00 +0000] \"GET /login?user=bob&password=x7Kq29Lm HTTP/1.1\" 200 512",
        "172.17.0.1 - - \"POST /api/admin?token=3f9c2a1b3f9c2a1b3f9c2a1b HTTP/2.0\" 200",
        "GET /socket?token=3f9c2a1b3f9c2a1b3f9c2a1b 101",
        "Reading credentials: /root/.aws/credentials",
        "Default login page: localhost:8080",
        "Default login page: example.com/dashboard",
        // Words that only look like it.
        "Token bucket: 100 per minute",
        "Loaded 12 keys",
        "public key: x7Kq29LmPq83",
        "User UID: 911",
        "Running as user: node",
        "3 passwords checked",
        "Listening on port 3000",
        "Error: Database is uninitialized and superuser password is not specified.",
        "       You must specify POSTGRES_PASSWORD to a non-empty value for the",
        "       superuser. For example, \"-e POSTGRES_PASSWORD=password\" on \"docker run\".",
        "We generated a new secure master key for you (you can safely use this token):\n\n>> --master-key 2OxOEQ9vT2mZc7RpL3kXbQ <<\n\nRestart Meilisearch",
        "Please use the following password to proceed to installation:\nThe installation goes on in the browser now\nand takes a few minutes\nor so it says\n5f1c6a0f3e9b4d5e8a7c2b1d0e9f8a7b",
        """{"level":"info","msg":"signed in","user":"bob"}""",
        """{"level":"info","password":""",
        "",
        "   ",
        "***",
    ];

    [Theory, MemberData(nameof(Others))]
    public void What_only_looks_like_it_isnt_read(string output) => Assert.Equal("", Read(output));

    [Fact]
    public void A_user_name_goes_with_a_password_only_when_its_near()
    {
        var far = "Username: admin\n" + string.Join('\n', Enumerable.Range(1, 20).Select(i => $"token bucket {i}")) + "\nGenerated password: x7Kq29Lm";
        Assert.Equal("Password=x7Kq29Lm", Read(far));

        var late = "Generated password: x7Kq29Lm\n" + string.Join('\n', Enumerable.Range(1, 20).Select(i => $"token bucket {i}")) + "\nUsername: admin";
        Assert.Equal("Password=x7Kq29Lm", Read(late));
    }

    [Fact]
    public void Its_text_never_holds_the_value() => Assert.DoesNotContain("x7Kq29Lm", new FoundDetail("Password", "x7Kq29Lm").ToString());
}
