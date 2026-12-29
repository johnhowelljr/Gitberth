namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Diagnosis/DiagnosisRules.Start.cs: why a program didn't start, as Docker, shells and package managers say it.</summary>
public sealed class DiagnosisRulesStartPatterns : IPatternTable
{
    private const string Type = "Gitberth.Diagnosis.DiagnosisRules";

    public static IEnumerable<PatternCase> Cases =>
    [
        PatternCase.For(Type, "HeapFull", "069fd453")
            .Matches("FATAL ERROR: Reached heap limit Allocation failed - JavaScript heap out of memory", ("node", "JavaScript heap out of memory"))
            .Matches("Exception in thread \"main\" java.lang.OutOfMemoryError: Java heap space", ("node", null))
            .Matches("Out of memory: Killed process 4121 (node)", ("node", null))
            .Matches("PHP Fatal error:  Allowed memory size of 134217728 bytes exhausted (tried to allocate 20480 bytes)", ("node", null))
            .Matches("Next.js build worker exited with code: null and signal: SIGKILL", ("node", null))
            .Rejects("Next.js build worker exited with code: 1 and signal: null")
            .Rejects("out of memory")
            .Rejects("java.lang.OutOfRangeError")
            .Rejects("Allowed memory size of all bytes exhausted")
            .Rejects(""),

        PatternCase.For(Type, "Code", "a2df8cd0")
            .Matches("The new container exited (code 137).", ("code", "137"))
            .Matches("web exited (code 0).", ("code", "0"))
            .Matches("The new container exited (code -1).", ("code", "-1"))
            .Rejects("exited (137)")
            .Rejects("exited (code )")
            .Rejects("exited with code 137")
            .Rejects(""),

        PatternCase.For(Type, "OtherProcessor", "5f0efd5d")
            .Matches("exec /usr/local/bin/docker-entrypoint.sh: exec format error")
            .Matches("standard_init_linux.go:228: exec user process caused: exec format error")
            .Matches("OSError: [Errno 8] Exec format error: './tool'")
            .Rejects("a format error")
            .Rejects("exec format")
            .Rejects(""),

        PatternCase.For(Type, "NotExecutable", "83dcf832")
            .Matches("exec: \"./start.sh\": permission denied: unknown", ("file", "./start.sh"))
            .Matches("exec /app/start.sh: permission denied", ("file", "/app/start.sh"))
            .Matches("/bin/sh: ./run.sh: Permission denied", ("file", "./run.sh"))
            .Matches("sh: 1: ./start.sh: Permission denied", ("file", "./start.sh"))
            .Matches("bash: line 1: ./start.sh: Permission denied", ("file", "./start.sh"))
            .Rejects("mkdir: can't create directory '/data': Permission denied")
            .Rejects("exec: \"yarn\": executable file not found in $PATH")
            .Rejects("/bin/sh: ./run.sh: Permission denied by policy")
            .Rejects("zsh: ./run.sh: Permission denied")
            .Rejects("Permission denied")
            .Rejects(""),

        PatternCase.For(Type, "NoCommand", "8f2272ba")
            .Matches("runc create failed: exec: \"yarn\": executable file not found in $PATH: unknown", ("file", "yarn"))
            .Matches("exec: \"/app/server\": stat /app/server: no such file or directory: unknown", ("file", "/app/server"))
            .Matches("exec \"/app/server\": no such file or directory", ("file", "/app/server"))
            .Matches("exec /app/entrypoint.sh: no such file or directory", ("file", "/app/entrypoint.sh"))
            .Matches("/bin/sh: next: not found", ("file", "next"))
            .Matches("sh: 1: vite: not found", ("file", "vite"))
            .Matches("bash: line 1: gunicorn: command not found", ("file", "gunicorn"))
            .Rejects("/bin/sh: ./run.sh: Permission denied")
            .Rejects("Error: page: not found")
            .Rejects("exec: \"yarn\": permission denied")
            .Rejects("run exec /app/entrypoint.sh: no such file or directory")
            .Rejects(""),

        PatternCase.For(Type, "NoModule", "f335ed24")
            .Matches("Error: Cannot find module 'express'", ("name", "express"), ("python", null))
            .Matches("Error: Cannot find module '/app/dist/server.js'", ("name", "/app/dist/server.js"))
            .Matches("Error [ERR_MODULE_NOT_FOUND]: Cannot find package 'zod' imported from /app/index.js", ("name", "zod"))
            .Matches("error: Could not resolve 'hono'", ("name", "hono"))
            .Matches("ModuleNotFoundError: No module named 'flask'", ("name", "flask"), ("python", "ModuleNotFoundError"), ("ruby", null))
            .Matches("kernel_require.rb>:136:in `require': cannot load such file -- sinatra (LoadError)", ("name", "sinatra"), ("ruby", "cannot load such file"))
            .Matches("cannot load such file -- /app/config/shop", ("name", "/app/config/shop"))
            .Rejects("cannot load such file: sinatra")
            .Rejects("Cannot find module")
            .Rejects("Cannot find module \"express\"")
            .Rejects("ImportError: No module named flask")
            .Rejects("Cannot find module ''")
            .Rejects(""),

        PatternCase.For(Type, "NoScript", "af04ea75")
            .Matches("npm error Missing script: \"start\"", ("name", "start"))
            .Matches("npm ERR! missing script: build:prod", ("name", "build:prod"))
            .Matches("ERR_PNPM_NO_SCRIPT  Missing script: build", ("name", "build"))
            .Matches("ERR_PNPM_NO_SCRIPT_OR_SERVER  Missing script start or file server.js", ("name", "start"))
            .Matches("error Command \"build\" not found.", ("name", "build"))
            .Matches("Usage Error: Couldn't find a script named \"build\".", ("name", "build"))
            .Matches("error: Script not found \"start\"", ("name", "start"))
            .Rejects("Missing script start")
            .Rejects("MISSING SCRIPT: start")
            .Rejects("Command \"build\" not found")
            .Rejects("Couldn't find a script")
            .Rejects("Script not found")
            .Rejects(""),

        PatternCase.For(Type, "NoProgramFile", "0092181c")
            .Matches("python: can't open file '/app/manage.py': [Errno 2] No such file or directory", ("name", "/app/manage.py"))
            .Matches("* You intended to execute a .NET program, but dotnet-Shop.dll does not exist.", ("name", "Shop.dll"))
            .Matches("The application to execute does not exist: '/app/Shop.dll'.", ("name", "/app/Shop.dll"))
            .Matches("Error: Unable to access jarfile app.jar", ("name", "app.jar"))
            .Matches("Error: Could not find or load main class com.example.Shop", ("name", "com.example.Shop"))
            .Matches("Could not open input file: artisan", ("name", "artisan"))
            .Matches("ruby: No such file or directory -- server.rb (LoadError)", ("name", "server.rb"))
            .Matches("ERROR:    Error loading ASGI app. Could not import module \"main\".", ("name", "main"))
            .Rejects("python: can't open file '/app/manage.py': [Errno 13] Permission denied")
            .Rejects("ERROR:    Error loading ASGI app. Attribute \"app\" not found in module \"main\".")
            .Rejects("jruby: No such file or directory -- server.rb")
            .Rejects("Could not open input file")
            .Rejects(""),

        PatternCase.For(Type, "ModuleKind", "e2798aaf")
            .Matches("SyntaxError: Cannot use import statement outside a module", ("import", "Cannot use import statement outside a module"), ("require", null))
            .Matches("ReferenceError: require is not defined in ES module scope, you can use import instead", ("require", "require is not defined in ES module scope"), ("import", null))
            .Matches("Error [ERR_REQUIRE_ESM]: require() of ES Module /app/node_modules/chalk/source/index.js from /app/a.js not supported.", ("import", null), ("require", null))
            .Rejects("ReferenceError: require is not defined")
            .Rejects("ERR_REQUIRE_ESM")
            .Rejects(""),

        PatternCase.For(Type, "Syntax", "f9c467ff")
            .Matches("SyntaxError: Unexpected token ';'", ("file", null))
            .Matches("IndentationError: expected an indented block after 'if' statement on line 1")
            .Matches("TabError: inconsistent use of tabs and spaces in indentation")
            .Matches("PHP Parse error:  syntax error, unexpected end of file in /app/index.php on line 3", ("file", "/app/index.php"), ("line", "3"))
            .Rejects("x SyntaxError: no")
            .Rejects("SyntaxErrors: no")
            .Rejects("Parse error: x in index.php on line 3")
            .Rejects("mainParse error: x in /app/index.php on line 3")
            .Rejects(""),

        PatternCase.For(Type, "At", "9914f6e9")
            .Matches("/app/a.js:2", ("file", "/app/a.js"), ("line", "2"))
            .Matches("file:///app/a.js:1", ("file", "/app/a.js"), ("line", "1"))
            .Matches("File \"/app/a.py\", line 1", ("file", "/app/a.py"), ("line", "1"))
            .Matches("File \"/usr/local/lib/python3.12/socket.py\", line 865, in create_connection", ("file", "/usr/local/lib/python3.12/socket.py"), ("line", "865"))
            .Rejects("at /app/a.js:2")
            .Rejects("/app/a.js:2:5")
            .Rejects("app/a.js:2")
            .Rejects("File \"/app/a.py\"")
            .Rejects(""),

        PatternCase.For(Type, "FileMissing", "6c1db892")
            .Matches("Error: ENOENT: no such file or directory, open '/app/config.json'", ("path", "/app/config.json"))
            .Matches("Error: ENOENT: no such file or directory, stat 'public'", ("path", "public"))
            .Matches("Error: ENOENT: no such file or directory, scandir '/app/pages'", ("path", "/app/pages"))
            .Matches("Error: ENOENT: no such file or directory, access '/run/key'", ("path", "/run/key"))
            .Matches("FileNotFoundError: [Errno 2] No such file or directory: 'config.toml'", ("path", "config.toml"))
            .Matches("System.IO.FileNotFoundException: Could not find file '/app/shop.json'.", ("path", "/app/shop.json"))
            .Matches("panic: open config.yaml: no such file or directory", ("path", "config.yaml"))
            .Matches("PHP Warning:  require(/app/vendor/autoload.php): Failed to open stream: No such file or directory in /app/index.php on line 1", ("path", "/app/vendor/autoload.php"))
            .Matches("PHP Warning:  require(/app/vendor/autoload.php): failed to open stream: No such file or directory", ("path", "/app/vendor/autoload.php"))
            .Matches("nginx: [emerg] open() \"/etc/nginx/sites/shop.conf\" failed (2: No such file or directory)", ("path", "/etc/nginx/sites/shop.conf"))
            .Matches("nginx: [emerg] cannot load certificate \"/x\": BIO_new_file(\"/etc/ssl/shop.crt\") failed (SSL: error:80000002)", ("path", "/etc/ssl/shop.crt"))
            .Matches("1:C 28 Dec 2026 21:47:07.262 # Fatal error, can't open config file '/etc/redis.conf': No such file or directory", ("path", "/etc/redis.conf"))
            // One it wanted to make is a folder that isn't there: another rule's.
            .Rejects("Error: ENOENT: no such file or directory, mkdir '/data/x'")
            .Rejects("open() \"/etc/nginx/nginx.conf\" failed (13: Permission denied)")
            .Rejects("No such file or directory")
            .Rejects("reopen: no such file or directory")
            .Rejects(""),

        PatternCase.For(Type, "NginxRefused", "b252d40c")
            .Matches("nginx: [emerg] unknown directive \"listn\" in /etc/nginx/nginx.conf:1", ("why", "unknown directive \"listn\""), ("file", "/etc/nginx/nginx.conf:1"))
            .Matches("nginx: [emerg] \"server\" directive is not allowed here in /etc/nginx/conf.d/default.conf:12", ("why", "\"server\" directive is not allowed here"), ("file", "/etc/nginx/conf.d/default.conf:12"))
            // A name it can't find is said as such.
            .Rejects("nginx: [emerg] host not found in upstream \"api\" in /etc/nginx/nginx.conf:1")
            .Rejects("nginx: [warn] the \"user\" directive makes sense only if the master process runs with super-user privileges in /etc/nginx/nginx.conf:2")
            .Rejects("nginx: [emerg] bind() to 0.0.0.0:80 failed (13: Permission denied)")
            .Rejects("nginx: configuration file /etc/nginx/nginx.conf test failed")
            .Rejects(""),
    ];
}
