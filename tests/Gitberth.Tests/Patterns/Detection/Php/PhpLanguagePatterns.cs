namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Detection/Php/PhpLanguage.cs: what a PHP app's code and config say it needs: its database, extensions and variables.</summary>
public sealed class PhpLanguagePatterns : IPatternTable
{
    private const string Type = "Gitberth.Detection.PhpLanguage";

    // A Laravel 11 app's config/database.php, cut short.
    private static readonly string LaravelDatabase = string.Join("\n",
        "<?php",
        "",
        "use Illuminate\\Support\\Str;",
        "",
        "return [",
        "",
        "    /*",
        "    | Default Database Connection Name",
        "    */",
        "",
        "    'default' => env('DB_CONNECTION', 'sqlite'),",
        "",
        "    'connections' => [",
        "        'sqlite' => [",
        "            'driver' => 'sqlite',",
        "            'url' => env('DB_URL'),",
        "            'database' => env('DB_DATABASE', database_path('database.sqlite')),",
        "        ],",
        "        'mysql' => [",
        "            'host' => env('DB_HOST', '127.0.0.1'),",
        "            'port' => env('DB_PORT', '3306'),",
        "        ],",
        "    ],",
        "",
        "    'redis' => [",
        "        'default' => [",
        "            'url' => env('REDIS_URL'),",
        "        ],",
        "    ],",
        "];",
        "");

    // A Laravel 11 app's config/app.php, cut short.
    private static readonly string LaravelApp = string.Join("\n",
        "<?php",
        "",
        "return [",
        "    'name' => env('APP_NAME', 'Laravel'),",
        "    'env' => env('APP_ENV', 'production'),",
        "    'debug' => (bool) env('APP_DEBUG', false),",
        "    'url' => env('APP_URL', 'http://localhost'),",
        "    'timezone' => env('APP_TIMEZONE', 'UTC'),",
        "    'key' => env('APP_KEY'),",
        "    'previous_keys' => [",
        "        ...array_filter(",
        "            explode(',', env('APP_PREVIOUS_KEYS', ''))",
        "        ),",
        "    ],",
        "];",
        "");

    // A plain PHP app's index.php.
    private static readonly string PlainPhp = string.Join("\n",
        "<?php",
        "$pdo = new PDO(",
        "    'pgsql:host=' . getenv('DB_HOST') . ';dbname=' . getenv('DB_NAME'),",
        "    $_ENV['DB_USER'],",
        "    $_ENV[\"DB_PASSWORD\"]",
        ");",
        "$base = 'https://' . $_SERVER['HTTP_HOST'];",
        "$from = $_SERVER['MAIL_FROM'] ?? 'noreply@example.com';",
        "");

    // A PHP app's upload.php that makes thumbnails.
    private static readonly string Upload = string.Join("\n",
        "<?php",
        "require __DIR__ . '/vendor/autoload.php';",
        "",
        "$db = new mysqli(getenv('DB_HOST'), getenv('DB_USER'), getenv('DB_PASSWORD'), 'shop');",
        "$src = imagecreatefromjpeg($_FILES['photo']['tmp_name']);",
        "$thumb = imagecreatetruecolor(200, 200);",
        "imagecopyresampled($thumb, $src, 0, 0, 0, 0, 200, 200, imagesx($src), imagesy($src));",
        "imagewebp($thumb, __DIR__ . '/thumbs/photo.webp');",
        "$zip = new ZipArchive();",
        "$total = bcadd($price, $tax, 2);",
        "");

    // A Symfony app's config/packages, two files' worth.
    private static readonly string SymfonyConfig = string.Join("\n",
        "doctrine:",
        "    dbal:",
        "        url: '%env(resolve:DATABASE_URL)%'",
        "        server_version: '16'",
        "framework:",
        "    secret: '%env(APP_SECRET)%'",
        "    messenger:",
        "        transports:",
        "            async: '%env(MESSENGER_TRANSPORT_DSN)%'",
        "");

    public static IEnumerable<PatternCase> Cases =>
    [
        // The connection a Laravel app's config/database.php falls back to ('default' => env('DB_CONNECTION', 'sqlite')),
        // when .env.example doesn't say.
        PatternCase.For(Type, "DefaultConnection", "b72eccde")
            .Matches(LaravelDatabase, ("1", "sqlite"))
            .Matches("    'default' => env('DB_CONNECTION', 'mysql'),", ("1", "mysql"))
            .Matches("'default'=>env( 'DB_CONNECTION' , 'pgsql' ),", ("1", "pgsql"))
            .Matches("'default' =>\n    env(\n        'DB_CONNECTION',\n        'sqlsrv'\n    ),", ("1", "sqlsrv"))
            .Matches("'default' => env('CACHE_STORE', 'database'),\n'default' => env('DB_CONNECTION', 'mariadb'),", ("1", "mariadb"))
            .Rejects("'default' => env('DB_CONNECTION'),")
            .Rejects("'default' => env('DB_CONNECTION', ''),")
            .Rejects("'default' => env('DB_CONNECTION', 'my-sql'),")
            .Rejects("$config['default'] = env('DB_CONNECTION', 'mysql');")
            .Rejects("    'default' => env('DB_CONNECTION',")
            .Rejects("    'default' => env('DB_CONNECTION', 'mysql")
            .Rejects("'default' => env('DB_DRIVER', 'mysql'),")
            .Rejects("'default' => 'mysql',")
            .Rejects("'connection' => env('DB_CONNECTION', 'mysql'),")
            .Rejects("    'redis' => [\n        'default' => [\n            'url' => env('REDIS_URL'),\n")
            .Rejects("")
            // Only single quotes, as Laravel writes them: in double quotes it's not read, and the Laravel version decides.
            .Rejects("'default' => env(\"DB_CONNECTION\", \"mysql\"),")
            .Rejects("'default' => env('DB_CONNECTION', \"mysql\"),"),

        // The PHP extensions an app's own code uses, each by a call or class only that extension has; the group that took
        // part names the extension.
        // Not reached: Undo captures until it reaches the specified capture position.: each branch captures its group as its
        // last step, so a branch that fails never has a capture to undo.
        PatternCase.For(Type, "ExtensionUse", "962e3a2e")
            .FindsAll(Upload, "new mysqli", "imagecreatefromjpeg(", "imagecreatetruecolor(", "imagecopyresampled(", "imagewebp(", "ZipArchive", "bcadd(")
            .Matches("$link = mysqli_connect('db', 'app', $password, 'shop');", ("mysqli", "mysqli_connect("), ("pdo_mysql", null))
            .Matches("$db = new \\mysqli($host, $user, $pass);", ("mysqli", "new \\mysqli"))
            .Matches("$db = new\tmysqli;", ("mysqli", "new\tmysqli"))
            .Matches("$pdo = new PDO('mysql:host=db;dbname=shop', $user, $pass);", ("pdo_mysql", "'mysql:"), ("mysqli", null))
            .Matches("$dsn = \"mysql:host=db;port=3306;dbname=shop\";", ("pdo_mysql", "\"mysql:"))
            .Matches("$pdo = new PDO(\"pgsql:host=db;dbname=shop\");", ("pdo_pgsql", "\"pgsql:"), ("pgsql", null))
            .Matches("$dsn = 'pgsql:host=db;port=5432;dbname=shop';", ("pdo_pgsql", "'pgsql:"))
            .Matches("$conn = pg_connect(\"host=db dbname=shop\");", ("pgsql", "pg_connect("), ("pdo_pgsql", null))
            .Matches("$db = pg_connect($connectionString);", ("pgsql", "pg_connect("))
            .Matches("$im = imagecreate(100, 100);", ("gd", "imagecreate("))
            .Matches("imagejpeg($im, 'out.jpg');", ("gd", "imagejpeg("))
            .Matches("imagepng($im);", ("gd", "imagepng("))
            .Matches("$zip = new \\ZipArchive;", ("zip", "ZipArchive"))
            .Matches("if ($zip->open($path, ZipArchive::CREATE) === true) {", ("zip", "ZipArchive"))
            .Matches("$total = bcadd($price, $tax, 2);", ("bcmath", "bcadd("), ("gmp", null))
            .Matches("if (bccomp($balance, '0', 2) < 0) {", ("bcmath", "bccomp("))
            .FindsAll("bcadd($a, $b); bcsub($a, $b); bcmul($a, $b); bcdiv($a, $b); bcmod($a, $b); bcpow($a, $b); bcsqrt($a); bccomp($a, $b); bcscale(2);",
                "bcadd(", "bcsub(", "bcmul(", "bcdiv(", "bcmod(", "bcpow(", "bcsqrt(", "bccomp(", "bcscale(")
            .Matches("$redis = new Redis();", ("redis", "new Redis("))
            .Matches("$redis = new \\Redis();", ("redis", "new \\Redis("))
            .Matches("$fmt = new NumberFormatter('de_DE', NumberFormatter::CURRENCY);", ("intl", "NumberFormatter"))
            .Matches("$f = new IntlDateFormatter('en_US', IntlDateFormatter::LONG, IntlDateFormatter::NONE);", ("intl", "IntlDateFormatter"))
            .Matches("$c = new Collator('sv_SE');", ("intl", "Collator"))
            .Matches("$exif = exif_read_data($path);", ("exif", "exif_read_data("))
            .Matches("$tags = exif_read_data($upload, 'IFD0');", ("exif", "exif_read_data("))
            .Matches("$n = gmp_init('123456789012345678901234567890');", ("gmp", "gmp_init("))
            .Matches("$sum = gmp_add($a, $b);", ("gmp", "gmp_add("), ("bcmath", null))
            .Matches("$client = new SoapClient($wsdl);", ("soap", "SoapClient"))
            .Matches("$server = new SoapServer(null, ['uri' => $uri]);", ("soap", "SoapServer"))
            .Matches("$img = new Imagick($path);", ("imagick", "new Imagick"))
            .Matches("$img = new \\Imagick;", ("imagick", "new \\Imagick"))
            .Rejects("$result = $mysqli->query($sql);")
            .Rejects("$link = mysqli_connect;")
            .Rejects("mysqli_($x);")
            .Rejects("$db = new mysqlix();")
            .Rejects("$db = newmysqli();")
            .Rejects("$dsn = 'mysqli:host=db';")
            .Rejects("$dsn = 'sqlite:' . $path;")
            .Rejects("$conn = pg_pconnect($dsn);")
            .Rejects("$im = imagecreatefromjpeg;")
            .Rejects("imagepngx($im);")
            .Rejects("$z = new ZipArchiver();")
            .Rejects("$z = new MyZipArchive();")
            .Rejects("$f = new NumberFormatterFactory();")
            .Rejects("$f = new MyCollator();")
            .Rejects("$n = gmp_($a);")
            .Rejects("$s = new SoapFault('x');")
            .Rejects("")
            // The usual first call of each, not all of them: an app that draws with GD makes its image (imagecreate…) before
            // imagegif; ImagickDraw comes with new Imagick; bcpowmod with bcadd and the like.
            .Rejects("$im = imagegif($im);")
            .Rejects("$i = new ImagickDraw();")
            .Rejects("$s = bcpowmod($a, $b, $m);")
            // Redis needs its parentheses, so "a new Redis connection" in a comment doesn't count (new Redis; isn't read
            // either); "new mysqli" in a comment does, which only installs mysqli.
            .Rejects("// open a new Redis connection")
            .Rejects("$redis = new Redis;")
            .Matches("// open a new mysqli connection", ("mysqli", "new mysqli"))
            // Calls are read as code writes them: in lower case, the parenthesis right after the name (PSR-12).
            .Rejects("$x = MySQLi_connect();")
            .Rejects("$e = exif_read_data ($path);"),

        // A Symfony config file's %env(…)% parameter: the variable comes last, after any processors (resolve:, int:, json:file:).
        PatternCase.For(Type, "SymfonyEnv", "225ce8df")
            .FindsAll(SymfonyConfig, "%env(resolve:DATABASE_URL)%", "%env(APP_SECRET)%", "%env(MESSENGER_TRANSPORT_DSN)%")
            .Matches("        url: '%env(resolve:DATABASE_URL)%'", ("1", "resolve:DATABASE_URL"))
            .Matches("    secret: '%env(APP_SECRET)%'", ("1", "APP_SECRET"))
            .Matches("<argument>%env(MAILER_DSN)%</argument>", ("1", "MAILER_DSN"))
            .Matches("        port: '%env(int:REDIS_PORT)%'", ("1", "int:REDIS_PORT"))
            .Matches("'%env(json:file:resolve:SECRETS_FILE)%'", ("1", "json:file:resolve:SECRETS_FILE"))
            .Matches("'%env(key:db-host:json:SERVICES)%'", ("1", "key:db-host:json:SERVICES"))
            .Matches("%env(x)%", ("1", "x"))
            .Rejects("%env()%")
            .Rejects("    secret: '%env()%'")
            .Rejects("    secret: '%env(APP_SECRET")
            .Rejects("%env(APP_SECRET)")
            .Rejects("%env(APP_SECRET%")
            .Rejects("env(APP_SECRET)%")
            .Rejects("%ENV(APP_SECRET)%")
            .Rejects("%env(APP SECRET)%")
            .Rejects("%env APP_SECRET%")
            .Rejects("")
            // A processor's argument with a dot (a parameter's name) isn't read, so that variable isn't suggested.
            .Rejects("%env(default:kernel.secret:APP_SECRET)%")
            // A name Symfony itself refuses, read anyway: the scanner then drops the empty variable name.
            .Matches("%env(resolve:)%", ("1", "resolve:")),

        // getenv('X'), $_ENV['X'] and $_SERVER['X'] in PHP code, with an upper-case name; server says it's $_SERVER, which
        // also holds the web server's own request variables.
        PatternCase.For(Type, "PhpEnv", "57f4d482")
            .FindsAll(PlainPhp, "getenv('DB_HOST'", "getenv('DB_NAME'", "$_ENV['DB_USER'", "$_ENV[\"DB_PASSWORD\"", "$_SERVER['HTTP_HOST'", "$_SERVER['MAIL_FROM'")
            .Matches("$host = getenv('DB_HOST');", ("key", "DB_HOST"), ("server", null))
            .Matches("$key = $_ENV[\"STRIPE_KEY\"] ?? '';", ("key", "STRIPE_KEY"), ("server", null))
            .Matches("$h = $_SERVER['HTTP_HOST'];", ("key", "HTTP_HOST"), ("server", "$_SERVER["))
            .Matches("$dsn = $_SERVER[ 'DATABASE_URL' ];", ("key", "DATABASE_URL"), ("server", "$_SERVER[ "))
            .Matches("getenv( \"S3_BUCKET\" )", ("key", "S3_BUCKET"), ("server", null))
            .Matches("$_ENV['X']", ("key", "X"))
            .Matches("$dsn = $_ENV[ 'MAILER_DSN' ];", ("key", "MAILER_DSN"), ("server", null))
            .Matches("getenv('APP2_KEY_9')", ("key", "APP2_KEY_9"))
            .Rejects("getenv('db_host')")
            .Rejects("getenv('Db_Host')")
            .Rejects("getenv($name)")
            .Rejects("getenv()")
            .Rejects("getenv('2FA_SECRET')")
            .Rejects("mygetenv('DB_HOST')")
            .Rejects("getenv('DB-HOST')")
            .Rejects("getenv('DB_HOST)")
            .Rejects("$host = getenv('DB_HOST")
            .Rejects("$h = $_SERVER['http_host'];")
            .Rejects("$h = $_SERVER[$name];")
            .Rejects("$_ENV[DB_HOST]")
            .Rejects("$_ENVIRONMENT['DB_HOST']")
            .Rejects("$_SERVERS['DB_HOST']")
            .Rejects("$_GET['PAGE']")
            .Rejects("$_POST['TOKEN']")
            .Rejects("getenv")
            .Rejects("")
            // The quotes needn't pair up: PHP itself refuses such a line.
            .Matches("getenv('DB_HOST\")", ("key", "DB_HOST")),

        // env('X') and env('X', default) in a Laravel config file; the default (a quoted text, a number, true or false) is shown
        // with the suggestion.
        // Not reached: Match a whitespace character greedily any number of times.: giving spaces back, which only a failure
        // after them asks for, and the optional default after them can't fail.
        // Not reached: The loop iteration failed. Put state back to the way it was before the iteration.: its way back into
        // those spaces, for the same reason.
        // Not reached: Match with 5 alternative expressions, atomically. > Match a Unicode digit greedily at least once.:
        // giving digits back, as the optional fraction after them can't fail and the atomic group is never backed into.
        // Not reached: Match with 5 alternative expressions, atomically. > The loop iteration failed. Put state back to the
        // way it was before the iteration.: its way back into those digits, for the same reason.
        PatternCase.For(Type, "LaravelEnv", "f7d157d5")
            .FindsAll(LaravelApp, "env('APP_NAME', 'Laravel'", "env('APP_ENV', 'production'", "env('APP_DEBUG', false",
                "env('APP_URL', 'http://localhost'", "env('APP_TIMEZONE', 'UTC'", "env('APP_KEY'", "env('APP_PREVIOUS_KEYS', ''")
            .FindsAll(LaravelDatabase, "env('DB_CONNECTION', 'sqlite'", "env('DB_URL'", "env('DB_DATABASE'", "env('DB_HOST', '127.0.0.1'",
                "env('DB_PORT', '3306'", "env('REDIS_URL'")
            .Matches("    'name' => env('APP_NAME', 'Laravel'),", ("key", "APP_NAME"), ("default", "'Laravel'"))
            .Matches("    'key' => env('APP_KEY'),", ("0", "env('APP_KEY'"), ("key", "APP_KEY"), ("default", null))
            .Matches("'port' => env('REDIS_PORT', 6379),", ("key", "REDIS_PORT"), ("default", "6379"))
            .Matches("'threshold' => env('SLOW_QUERY_SECONDS', 2.5),", ("default", "2.5"))
            .Matches("'offset' => env('UTC_OFFSET', -5),", ("default", "-5"))
            .Matches("'secure' => env('SESSION_SECURE_COOKIE', true),", ("default", "true"))
            .Matches("'encrypt' => env('SESSION_ENCRYPT', false),", ("default", "false"))
            .Matches("'timezone' => env(\"APP_TIMEZONE\", \"UTC\"),", ("key", "APP_TIMEZONE"), ("default", "\"UTC\""))
            .Matches("env( 'APP_NAME' , 'Acme' )", ("key", "APP_NAME"), ("default", "'Acme'"))
            .Matches("env('LOG_LEVEL',\"debug\")", ("key", "LOG_LEVEL"), ("default", "\"debug\""))
            .Matches("env('app_name')", ("key", "app_name"), ("default", null))
            .Matches("env('_SECRET')", ("key", "_SECRET"))
            .Matches("env('X', null)", ("0", "env('X'"), ("default", null))
            .Matches("env('X', 'a\nb')", ("0", "env('X'"), ("default", null))
            .Matches("env('X', \"a\nb\")", ("0", "env('X'"), ("default", null))
            .Matches("'name' => env('APP_NAME', 'Lara", ("0", "env('APP_NAME'"), ("default", null))
            .Matches("'name' => env('APP_NAME', \"Lara", ("0", "env('APP_NAME'"), ("default", null))
            .Matches("env('X', --5)", ("0", "env('X'"), ("default", null))
            .FindsAll("'from' => ['name' => env('MAIL_FROM_NAME', env('APP_NAME'))],", "env('MAIL_FROM_NAME'", "env('APP_NAME'")
            .Rejects("getenv('APP_NAME')")
            .Rejects("env(APP_NAME)")
            .Rejects("env('1APP')")
            .Rejects("env('APP-NAME')")
            .Rejects("env('APP_NAME)")
            .Rejects("'name' => env('APP_NAME")
            .Rejects("Env::get('APP_NAME')")
            .Rejects("env ('APP_NAME')")
            .Rejects("")
            // Defaults as Laravel writes them: TRUE and 1e3 are read in part or not at all, which only changes the default shown.
            .Matches("env('X', TRUE)", ("0", "env('X'"), ("default", null))
            .Matches("env('X', 1e3)", ("default", "1")),

        // The web server's own request variables, by their prefix (HTTP_HOST, REQUEST_URI, PHP_AUTH_USER …): a $_SERVER read of
        // one isn't an environment variable the app needs.
        PatternCase.For(Type, "ServerVariable", "6b21599d")
            .Matches("HTTP_HOST", ("0", "HTTP_"))
            .Matches("REQUEST_URI", ("0", "REQUEST_"))
            .Matches("SERVER_NAME", ("0", "SERVER_"))
            .Matches("REMOTE_ADDR", ("0", "REMOTE_"))
            .Matches("SCRIPT_FILENAME", ("0", "SCRIPT_"))
            .Matches("PHP_AUTH_USER", ("0", "PHP_"))
            .Matches("CONTENT_TYPE", ("0", "CONTENT_"))
            .Matches("PATH_INFO", ("0", "PATH_"))
            .Matches("QUERY_STRING", ("0", "QUERY_"))
            .Matches("DOCUMENT_ROOT", ("0", "DOCUMENT_"))
            .Matches("GATEWAY_INTERFACE", ("0", "GATEWAY_"))
            .Matches("REDIRECT_STATUS", ("0", "REDIRECT_"))
            .Matches("ORIG_PATH_INFO", ("0", "ORIG_"))
            .Matches("CONTEXT_DOCUMENT_ROOT", ("0", "CONTEXT_"))
            .Matches("AUTH_TYPE", ("0", "AUTH_"))
            .Rejects("DB_HOST")
            .Rejects("APP_URL")
            .Rejects("HTTPS")
            .Rejects("HTTPS_PROXY")
            .Rejects("PATH")
            .Rejects("PASSWORD_SALT")
            .Rejects("REQUESTS_PER_MINUTE")
            .Rejects("RESULT_TTL")
            .Rejects("SERVERNAME")
            .Rejects("SECRET_KEY")
            .Rejects("SCRIPTS_DIR")
            .Rejects("PHPUNIT_FLAGS")
            .Rejects("COOKIE_DOMAIN")
            .Rejects("CONTENTFUL_TOKEN")
            .Rejects("QUEUE_CONNECTION")
            .Rejects("DOCKER_HOST")
            .Rejects("GATE_KEY")
            .Rejects("REDIS_URL")
            .Rejects("ORIGIN_URL")
            .Rejects("AUTHOR_NAME")
            .Rejects("XHTTP_HOST")
            .Rejects("http_host")
            .Rejects(""),
    ];
}
