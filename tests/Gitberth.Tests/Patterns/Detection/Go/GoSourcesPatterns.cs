namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Detection/Go/GoSources.cs: what a Go module's own files say: package, imports, cgo, embeds, commands and flags, where it listens, the variables it reads.</summary>
public sealed class GoSourcesPatterns : IPatternTable
{
    private const string Type = "Gitberth.Detection.GoSources";

    // A net/http server's main.go, as gofmt writes it.
    private static readonly string ShopMain = string.Join("\n",
        "// Command shop serves the shop's pages.",
        "package main",
        "",
        "import (",
        "\t\"cmp\"",
        "\t\"log\"",
        "\t\"net/http\"",
        "\t\"os\"",
        "",
        "\t\"github.com/go-chi/chi/v5\"",
        ")",
        "",
        "func main() {",
        "\tport := cmp.Or(os.Getenv(\"PORT\"), \"8080\")",
        "\tr := chi.NewRouter()",
        "\tr.Get(\"/\", func(w http.ResponseWriter, _ *http.Request) { w.Write([]byte(\"hi\")) })",
        "\tlog.Fatal(http.ListenAndServe(\":\"+port, r))",
        "}",
        "");

    // What comes before a generator script's package clause: the part of the file BuildIgnore reads.
    private static readonly string GenHeader = string.Join("\n",
        "// Copyright 2024 The Acme Authors.",
        "// Use of this source code is governed by a BSD-style license.",
        "",
        "//go:build ignore",
        "// +build ignore",
        "",
        "// gen.go writes tables.go.",
        "");

    // A cgo preamble in a block comment.
    private static readonly string VipsPreamble = string.Join("\n",
        "package img",
        "",
        "/*",
        "#cgo pkg-config: vips",
        "#cgo LDFLAGS: -lheif -lm",
        "#cgo CFLAGS: -O2",
        "#include <vips/vips.h>",
        "*/",
        "import \"C\"",
        "");

    // One in line comments, with build constraints.
    private static readonly string NativePreamble = string.Join("\n",
        "package native",
        "",
        "// #cgo linux LDFLAGS: -lrt -lpthread",
        "// #cgo !windows,amd64 LDFLAGS: -L${SRCDIR}/lib -lfoo",
        "// #cgo darwin CFLAGS: -mmacosx-version-min=11",
        "// #include <stdlib.h>",
        "import \"C\"",
        "");

    // A cobra app's cmd/serve.go.
    private static readonly string CobraServeGo = string.Join("\n",
        "package cmd",
        "",
        "import (",
        "\t\"net/http\"",
        "",
        "\t\"github.com/spf13/cobra\"",
        ")",
        "",
        "var addr string",
        "",
        "var serveCmd = &cobra.Command{",
        "\tUse:   \"serve\",",
        "\tShort: \"Start the web server\",",
        "\tRun:   func(cmd *cobra.Command, args []string) { http.ListenAndServe(addr, nil) },",
        "}",
        "",
        "func init() {",
        "\tserveCmd.Flags().StringVarP(&addr, \"addr\", \"a\", \":7000\", \"address to listen on\")",
        "\trootCmd.AddCommand(serveCmd)",
        "}",
        "");

    // An urfave/cli app's main.go.
    private static readonly string UrfaveMain = string.Join("\n",
        "package main",
        "",
        "import (",
        "\t\"log\"",
        "\t\"os\"",
        "",
        "\t\"github.com/urfave/cli/v2\"",
        ")",
        "",
        "func main() {",
        "\tapp := &cli.App{",
        "\t\tName: \"shop\",",
        "\t\tCommands: []*cli.Command{",
        "\t\t\t{Name: \"migrate\", Usage: \"Run the migrations\", Action: migrate},",
        "\t\t\t{Name: \"serve\", Usage: \"Start the server\", Action: serve},",
        "\t\t},",
        "\t}",
        "\tif err := app.Run(os.Args); err != nil {",
        "\t\tlog.Fatal(err)",
        "\t}",
        "}",
        "");

    // A main.go with the standard library's flags.
    private static readonly string FlagMain = string.Join("\n",
        "package main",
        "",
        "import (",
        "\t\"flag\"",
        "\t\"net/http\"",
        ")",
        "",
        "var (",
        "\taddr    = flag.String(\"addr\", \"localhost:8080\", \"http service address\")",
        "\tworkers = flag.Int(\"workers\", 4, \"number of workers\")",
        "\tdebug   = flag.Bool(\"debug\", false, \"log every request\")",
        ")",
        "",
        "func main() {",
        "\tvar port int",
        "\tflag.IntVar(&port, \"port\", 3000, \"port to listen on\")",
        "\tflag.Parse()",
        "\thttp.ListenAndServe(*addr, nil)",
        "}",
        "");

    // A gorilla/mux server's main.go.
    private static readonly string MuxMain = string.Join("\n",
        "func main() {",
        "\tr := mux.NewRouter()",
        "\tsrv := &http.Server{",
        "\t\tAddr:         \"0.0.0.0:8000\",",
        "\t\tHandler:      r,",
        "\t\tWriteTimeout: 15 * time.Second,",
        "\t}",
        "\tlog.Fatal(srv.ListenAndServe())",
        "}",
        "");

    // A gRPC server's main.go.
    private static readonly string GrpcMain = string.Join("\n",
        "const defaultPort = 50051",
        "",
        "func main() {",
        "\tlis, err := net.Listen(\"tcp\", \":50051\")",
        "\tif err != nil {",
        "\t\tlog.Fatalf(\"failed to listen: %v\", err)",
        "\t}",
        "\ts := grpc.NewServer()",
        "\ts.Serve(lis)",
        "}",
        "");

    // A config struct read with caarlos0/env.
    private static readonly string EnvConfig = string.Join("\n",
        "type Config struct {",
        "\tPort        int    `env:\"PORT\" envDefault:\"8080\"`",
        "\tDatabaseURL string `env:\"DATABASE_URL,required\"`",
        "\tLogLevel    string `env:\"LOG_LEVEL\" envDefault:\"info\"`",
        "}",
        "");

    // A main.go that reads its settings from the environment.
    private static readonly string EnvMain = string.Join("\n",
        "func main() {",
        "\tdsn := os.Getenv(\"DATABASE_URL\")",
        "\tredis, ok := os.LookupEnv(\"REDIS_URL\")",
        "\tsentry := getEnv(\"SENTRY_DSN\", \"\")",
        "\tos.Setenv(\"SET_BY_ITSELF\", \"1\")",
        "\tviper.BindEnv(\"db_name\")",
        "\tviper.BindEnv(\"stripe.key\", \"STRIPE_SECRET_KEY\")",
        "}",
        "");

    // A package that embeds its templates and a version file.
    private static readonly string AssetsGo = string.Join("\n",
        "package assets",
        "",
        "import \"embed\"",
        "",
        "//go:embed templates/*.html \"static files\"",
        "var FS embed.FS",
        "",
        "//go:embed version.txt",
        "var Version string",
        "");

    // Beego's conf/app.conf.
    private static readonly string AppConf = string.Join("\n",
        "appname = shop",
        "httpport = 8081",
        "runmode = prod",
        "autorender = false",
        "");

    public static IEnumerable<PatternCase> Cases =>
    [
        // The package clause: its name tells a main package from a library, and what comes before it is the header a
        // //go:build line sits in.
        // Not reached: Undo captures until it reaches the specified capture position.: the name is the match's last step, so
        // no failure comes after a capture.
        PatternCase.For(Type, "PackageClause", "c9b0a1db")
            .Matches(ShopMain, ("0", "package main"), ("1", "main"))
            .Matches(GenHeader + "package main\n\nimport \"os\"\n", ("0", "package main"), ("1", "main"))
            .Matches("// Copyright 2024 Acme.\n\npackage shop\n", ("0", "\npackage shop"), ("1", "shop"))
            .Matches("package store\n", ("1", "store"))
            .Matches("package v2", ("1", "v2"))
            .Matches("\tpackage\t_internal9 // import \"example.com/x\"", ("1", "_internal9"))
            // Go reads it too: no semicolon goes in after the keyword.
            .Matches("package\nmain", ("1", "main"))
            // A line of a block comment that starts with package is taken first. Go's doc comments start with Package,
            // capitalized, and only comments can come before the clause.
            .Matches("/*\npackage docs is here\n*/\npackage main\n", ("1", "docs"))
            .Rejects("")
            .Rejects("package")
            .Rejects("Package main")
            .Rejects("// package main")
            .Rejects("packagemain")
            .Rejects("package 9lives")
            .Rejects("package \n")
            .Rejects("xpackage main")
            .Rejects("xpackage main\nshort")
            .Rejects("var x = 1 // package main")
            .Rejects("import \"fmt\"\n\nfunc main() {}\n"),

        // A //go:build ignore (or old // +build ignore) line in that header: a generator script or the like, never built.
        PatternCase.For(Type, "BuildIgnore", "4aa1f6f0")
            .FindsAll(GenHeader, "\n//go:build ignore", "// +build ignore")
            .Matches("//go:build ignore\n", ("0", "//go:build ignore"))
            .Matches("// +build ignore\n\n", ("0", "// +build ignore"))
            .Matches("//+build ignore", ("0", "//+build ignore"))
            .Matches("//go:build\tignore && linux", ("0", "//go:build\tignore"))
            // Not a directive to Go (a space after //), but its author meant it, and only a file of that kind has one.
            .Matches("\t// go:build ignore", ("0", "\t// go:build ignore"))
            // Go builds this one on Linux; nobody writes ignore first and means that.
            .Matches("//go:build ignore || linux", ("0", "//go:build ignore"))
            .Rejects("")
            .Rejects("//go:build linux\n")
            .Rejects("//go:build !ignore")
            .Rejects("//go:build ignored")
            .Rejects("//go:build linux || ignore")
            .Rejects("//go:buildignore")
            .Rejects("//go:build ignor")
            .Rejects("// +builds ignore")
            .Rejects("x //go:build ignore")
            .Rejects("/go:build ignore")
            .Rejects("//go:generate stringer -type=Color\n")
            .Rejects("// +k8s:deepcopy-gen=package\n// +groupName=apps.example.com\n")
            .Rejects("// gen.go is not built: //go:build ignore")
            .Rejects("//" + new string(' ', 13)),

        // An import declaration at the start of a line, one import or a parenthesized block; body is what ImportPath
        // reads the paths from.
        // Not reached: Match the string "import".: its failure, as the search for a start stops only where import is.
        PatternCase.For(Type, "ImportDeclaration", "4bdfea0b")
            .FindsAll(ShopMain, "import (\n\t\"cmp\"\n\t\"log\"\n\t\"net/http\"\n\t\"os\"\n\n\t\"github.com/go-chi/chi/v5\"\n)")
            .Matches(ShopMain, ("body", "\n\t\"cmp\"\n\t\"log\"\n\t\"net/http\"\n\t\"os\"\n\n\t\"github.com/go-chi/chi/v5\"\n"))
            .FindsAll(VipsPreamble, "import \"C\"")
            .FindsAll("package main\n\nimport \"C\"\n\nimport (\n\t\"fmt\"\n)\n", "import \"C\"", "import (\n\t\"fmt\"\n)")
            .Matches("import \"fmt\"", ("body", "\"fmt\""))
            .Matches("import f \"fmt\"", ("body", "f \"fmt\""))
            .Matches("import . \"fmt\"", ("body", ". \"fmt\""))
            .Matches("import _ \"embed\"", ("body", "_ \"embed\""))
            .Matches("import chi \"github.com/go-chi/chi/v5\"", ("body", "chi \"github.com/go-chi/chi/v5\""))
            .Matches("import café \"example.com/cafe\"", ("body", "café \"example.com/cafe\""))
            .Matches("import(\"fmt\")", ("body", "\"fmt\""))
            .Matches("import ()", ("body", ""))
            // A ) in a // comment doesn't end the block.
            .Matches("import (\n\t\"database/sql\"\n\n\t_ \"github.com/lib/pq\" // Postgres driver (registers itself)\n\t\"github.com/labstack/echo/v4\"\n)\n",
                ("body", "\n\t\"database/sql\"\n\n\t_ \"github.com/lib/pq\" // Postgres driver (registers itself)\n\t\"github.com/labstack/echo/v4\"\n"))
            .Matches("import (\n\t// ) and / alone\n\t\"net/http\"\n)", ("body", "\n\t// ) and / alone\n\t\"net/http\"\n"))
            // One in a /* */ comment still does; gofmt'd import blocks comment with //.
            .Matches("import (\n\t\"fmt\" /* fmt) */\n\t\"os\"\n)", ("body", "\n\t\"fmt\" /* fmt"))
            // A word glued on reads as an alias; no gofmt'd line of Go starts so but an import.
            .Matches("imports \"fmt\"", ("body", "s \"fmt\""))
            .Rejects("")
            .Rejects("import fmt")
            .Rejects("import fmt x")
            .Rejects("import \"\"")
            .Rejects("import \"fmt")
            .Rejects("import (\n\t\"fmt\"\n")
            .Rejects("import (\n\t\"fmt\" // (fmt\n")
            .Rejects("import (\n\t\"fmt\" // fmt")
            .Rejects("\timport \"fmt\"")
            .Rejects("// import \"fmt\"")
            .Rejects("package main\n\nfunc main() {}\n"),

        // Each quoted import path in a declaration's body, unless it's in a // comment.
        // Not reached: Match '"'.: its failure, as the search for a start stops only at a quote.
        PatternCase.For(Type, "ImportPath", "4b3c9d8d")
            .FindsAll("\n\t\"cmp\"\n\t\"log\"\n\t\"net/http\"\n", "\"cmp\"", "\"log\"", "\"net/http\"")
            .Matches("\"C\"", ("1", "C"))
            .Matches("\"example.com/café\"", ("1", "example.com/café"))
            .Matches("chi \"github.com/go-chi/chi/v5\"", ("1", "github.com/go-chi/chi/v5"))
            .Matches("_ \"embed\"", ("1", "embed"))
            .FindsAll("\n\t\"log\"\n\t// \"net/http\"\n\t\"time\" // not \"strings\"\n", "\"log\"", "\"time\"")
            .FindsAll("\n\t\"database/sql\"\n\n\t_ \"github.com/lib/pq\" // Postgres driver (registers itself)\n\t\"github.com/labstack/echo/v4\"\n",
                "\"database/sql\"", "\"github.com/lib/pq\"", "\"github.com/labstack/echo/v4\"")
            .FindsAll("\"net/http\"; \"os\"", "\"net/http\"", "\"os\"")
            // A /* */ comment's still counts; gofmt'd import blocks comment with //.
            .Matches("/* \"net/http\" */", ("1", "net/http"))
            .Rejects("")
            .Rejects("\"\"")
            .Rejects("fmt")
            .Rejects("\"two words\"")
            .Rejects("\"unclosed")
            .Rejects("// \"net/http\"")
            .Rejects("\t//\t_ \"github.com/gin-gonic/gin\""),

        // A server start of the standard library (ListenAndServe, http.Serve, net.Listen, an http.Server literal): tells
        // the main package that serves from a command-line tool.
        PatternCase.For(Type, "ServeCall", "080b7de6")
            .Matches(ShopMain, ("0", "ListenAndServe("))
            .Matches(MuxMain, ("0", "http.Server{"))
            .Matches(GrpcMain, ("0", "net.Listen("))
            .Matches("log.Fatal(srv.ListenAndServeTLS(\"cert.pem\", \"key.pem\"))", ("0", "ListenAndServeTLS("))
            .Matches("log.Fatal(http.Serve(l, mux))", ("0", "http.Serve("))
            .Matches("err = http.ListenAndServe (addr, nil)", ("0", "ListenAndServe ("))
            .Matches("srv := http.Server {", ("0", "http.Server {"))
            .Rejects("")
            .Rejects("mux := http.NewServeMux()")
            .Rejects("http.ServeFile(w, r, \"index.html\")")
            .Rejects("var routes = http.ServeMux{}")
            .Rejects("srv := new(http.Server)")
            .Rejects("var srv *http.Server")
            .Rejects("ln, err := net.ListenPacket(\"udp\", \":53\")")
            .Rejects("srv.ListenAndServeTLSConfig(cfg)")
            .Rejects("fasthttp.Serve(ln, handler)")
            .Rejects("xnet.Listen(\"tcp\", \":9000\")")
            .Rejects("resp, err := http.Get(\"https://example.com\")")
            .Rejects("// It serves over HTTP."),

        // A #cgo LDFLAGS or pkg-config line of a cgo preamble, with or without // and a build constraint: the C libraries
        // the code links.
        // Not reached: "value" capture group. > Match a character other than '\n' greedily at least once.: giving characters
        // back, which only the end-of-line check after it would ask for, and the value runs to a line's end.
        // Not reached: Match if at the end of a line.: its failure, for the same reason.
        PatternCase.For(Type, "CgoDirective", "ef45407d")
            .FindsAll(VipsPreamble, "#cgo pkg-config: vips", "#cgo LDFLAGS: -lheif -lm")
            .Matches(VipsPreamble, ("kind", "pkg-config"), ("value", "vips"))
            .FindsAll(NativePreamble, "\n// #cgo linux LDFLAGS: -lrt -lpthread", "// #cgo !windows,amd64 LDFLAGS: -L${SRCDIR}/lib -lfoo")
            .Matches(NativePreamble, ("kind", "LDFLAGS"), ("value", "-lrt -lpthread"))
            .Matches("// #cgo pkg-config: --static libheif gtk+-3.0", ("kind", "pkg-config"), ("value", "--static libheif gtk+-3.0"))
            .Matches("//#cgo LDFLAGS:-lz", ("kind", "LDFLAGS"), ("value", "-lz"))
            .Matches("#cgo LDFLAGS : -lz", ("value", "-lz"))
            .Matches("// #cgo café LDFLAGS: -lz", ("value", "-lz"))
            // An LDFLAGS line with nothing after it takes the next line for its value (and that line is missed); cgo code
            // doesn't leave one empty, and it would only cost a warning.
            .Matches("// #cgo LDFLAGS:\n// #cgo pkg-config: vips\n", ("kind", "LDFLAGS"), ("value", "// #cgo pkg-config: vips"))
            // At the end of the text, trailing whitespace is the value, which names no library; a preamble is never last in its
            // file.
            .Matches("// #cgo LDFLAGS: \n", ("value", " "))
            .Rejects("")
            .Rejects("// #cgo LDFLAGS:")
            .Rejects("// #cgo LDFLAGS:\n")
            .Rejects("#cgo  LDFLAGS -lm")
            .Rejects("// #cgo CFLAGS: -I/usr/include")
            .Rejects("// #cgo ldflags: -lm")
            .Rejects("// #cgo LDFLAGS -lm")
            .Rejects("// #cgo pkg-config vips")
            .Rejects("#cgoLDFLAGS: -lm")
            .Rejects("// x #cgo LDFLAGS: -lm")
            .Rejects("// #include <stdlib.h>")
            // Two constraints (either of them) aren't read; it only costs the warning.
            .Rejects("// #cgo amd64 386 LDFLAGS: -lfoo"),

        // Each -l library of a #cgo LDFLAGS value.
        // Not reached: Undo captures until it reaches the specified capture position.: the name is the match's last step, so
        // no failure comes after a capture.
        PatternCase.For(Type, "LinkedLibrary", "9d90b7b9")
            .FindsAll("-lheif -lm", "-lheif", " -lm")
            .Matches("-lheif -lm", ("1", "heif"))
            .Matches("-lcafé", ("1", "café"))
            .FindsAll("-L${SRCDIR}/lib -lfoo -Wl,-rpath,/opt/lib", " -lfoo")
            .Matches("-lstdc++", ("1", "stdc++"))
            .FindsAll("-lgtk-3\t-lpython3.12", "-lgtk-3", "\t-lpython3.12")
            .Matches("-L/opt/lib -lgtk-3", ("1", "gtk-3"))
            .Rejects("")
            .Rejects("-l")
            .Rejects("-L/usr/local/lib")
            .Rejects("-Wl,-lfoo")
            .Rejects("x-lfoo")
            .Rejects("/usr/lib/libfoo.a")
            // gcc takes it apart too; cgo code doesn't write it so.
            .Rejects("-l foo"),

        // A cobra command named like a server's (Use: "serve [flags]"): the subcommand Gitberth starts. The name ends at a
        // space or the quote: api-key is a command of its own.
        PatternCase.For(Type, "CobraServe", "f42f2fd6")
            .Matches(CobraServeGo, ("cmd", "serve"))
            .Matches("Use: \"server [flags]\",", ("cmd", "server"))
            .Matches("Use:   \"start\",", ("cmd", "start"))
            .Matches("Use: \"web <dir>\",", ("cmd", "web"))
            .Matches("Use:\"run\"", ("cmd", "run"))
            .Matches("Use : \"http\tADDR\"", ("cmd", "http"))
            .Matches("Use: \"api\",", ("cmd", "api"))
            .Matches("Use: \"web <dir>\",", ("cmd", "web"))
            .FindsAll("Use: \"migrate\",\nUse: \"api-key\",\nUse: \"serve\",", "Use: \"serve")
            .Rejects("")
            .Rejects("Use: \"api-key\",")
            .Rejects("Use: \"serve-api\",")
            .Rejects("Use: \"servers\",")
            .Rejects("Use: \"starter\",")
            .Rejects("Use: \"webhook\",")
            .Rejects("Use: \"runner\",")
            .Rejects("Use: \"httpd\",")
            .Rejects("Use: \"apis\",")
            .Rejects("Use: \"runé\",")
            .Rejects("Use: \"migrate\",")
            .Rejects("Use: \"Serve\",")
            .Rejects("Use: \"serve")
            .Rejects("Use: serve")
            .Rejects("Use: `serve`")
            .Rejects("Usage: \"serve\",")
            .Rejects("Users: \"serve\",")
            .Rejects("MyUse: \"serve\",")
            .Rejects("Use" + new string(' ', 5)),

        // An urfave/cli command named like a server's (Name: "serve"): the subcommand Gitberth starts.
        PatternCase.For(Type, "UrfaveServe", "31f96ae9")
            .Matches(UrfaveMain, ("cmd", "serve"))
            .Matches("Name: \"server\",", ("cmd", "server"))
            .Matches("Name:  \"start\",", ("cmd", "start"))
            .Matches("{Name: \"web\", Usage: \"Run the web UI\"}", ("cmd", "web"))
            .Matches("Name:\"run\"", ("cmd", "run"))
            .Matches("Name : \"http\"", ("cmd", "http"))
            // A flag's Name reads the same: see the question in the notes.
            .Matches("&cli.StringFlag{Name: \"http\", Value: \":8080\"}", ("cmd", "http"))
            .Rejects("")
            .Rejects("Name: \"shop\",")
            .Rejects("Name: \"serve-api\",")
            .Rejects("Name: \"servers\",")
            .Rejects("Name: \"starter\",")
            .Rejects("Name: \"webhook\",")
            .Rejects("Name: \"https\",")
            .Rejects("Name: \"api\",")
            .Rejects("Name: \"Serve\",")
            .Rejects("Name: serve")
            .Rejects("Names: \"serve\",")
            .Rejects("AppName: \"serve\",")
            .Rejects("Name" + new string(' ', 6)),

        // A flag, pflag or cobra flag declaration (String, Int or Uint, with or without Var), with its name and default: a
        // listen flag Gitberth passes PORT to.
        // Not reached: Match with 2 alternative expressions. > Branch 1 > The loop iteration failed. Put state back to the way
        // it was before the iteration.: its way out with the count below zero, as nothing after the optional Persistent comes
        // back into it (the loop drops its backtracking state at its end).
        // Not reached: Match with 2 alternative expressions. > Branch 1 > Unable to match the remainder of the expression
        // after exhausting the loop.: the same way out.
        PatternCase.For(Type, "FlagDeclaration", "0def98ce")
            .FindsAll(FlagMain, "flag.String(\"addr\", \"localhost:8080\"", "flag.Int(\"workers\", 4", "flag.IntVar(&port, \"port\", 3000")
            .Matches("flag.String(\"addr\", \":8080\", \"listen address\")", ("type", "String"), ("name", "addr"), ("value", "\":8080\""))
            .Matches("flag.IntVar(&cfg.Port, \"port\", 8080, \"port\")", ("type", "Int"), ("name", "port"), ("value", "8080"))
            .Matches("pflag.StringVar(&opts.ListenAddress, \"listen-address\", \"[::]:9090\", \"\")", ("type", "String"), ("name", "listen-address"), ("value", "\"[::]:9090\""))
            .Matches("cmd.Flags().StringVar(&addr, \"addr\", \":7000\", \"address\")", ("type", "String"), ("name", "addr"), ("value", "\":7000\""))
            .Matches("rootCmd.PersistentFlags().UintVar(&port, \"http.port\", 9000, \"\")", ("type", "Uint"), ("name", "http.port"), ("value", "9000"))
            .Matches("flag.Uint(\"port\", 8080, \"\")", ("type", "Uint"), ("value", "8080"))
            .Matches("flag.String(\"addr\", \"\", \"\")", ("value", "\"\""))
            .Matches("flag.StringVar(\n\t&addr,\n\t\"addr\",\n\t\":8080\",\n\t\"listen address\",\n)", ("name", "addr"), ("value", "\":8080\""))
            .Matches("flag.IntVar(&cfg.Servers[0].Port, \"port\", 8080, \"\")", ("name", "port"))
            .Matches("flag.IntVar(&configuración.Puerto, \"port\", 8080, \"\")", ("name", "port"), ("value", "8080"))
            .Matches("flag.String(\"dirección\", \":8080\", \"\")", ("name", "dirección"), ("value", "\":8080\""))
            .Matches("flag.IntVar(&port , \"port\" , 8080, \"\")", ("name", "port"), ("value", "8080"))
            .Rejects("")
            .Rejects("flag.Bool(\"http\", true, \"serve HTTP\")")
            .Rejects("cmd.Flags().BoolVar(&debug, \"debug\", false, \"\")")
            .Rejects("flag.StringP(\"port\", \"p\", \"8080\", \"\")")
            .Rejects("flag.Int(\"port\", defaultPort, \"\")")
            .Rejects("flag.IntVar(port, \"port\", 8080, \"\")")
            .Rejects("flag.StringVar(\n\tcfg.Addr,\n\t\"addr\",\n\t\":8080\",\n\t\"\",\n)")
            .Rejects("flag.IntVar(&port)")
            .Rejects("flag.String(\"listen addr\", \":8080\", \"\")")
            .Rejects("flag.String(\"addr\", \":8080")
            .Rejects("cmd.LocalFlags().StringVar(&addr, \"addr\", \":7000\", \"\")")
            // Int64 and a FlagSet in a variable of its own aren't read; Gitberth then passes no flag, and reads the port
            // from the code.
            .Rejects("flag.Int64(\"port\", 8080, \"\")")
            .Rejects("flags.IntVar(&port, \"port\", 8080, \"\")"),

        // The same with pflag's one-letter shorthand (StringP, IntVarP…).
        // Not reached: Match with 2 alternative expressions. > Branch 1 > The loop iteration failed. Put state back to the way
        // it was before the iteration.: its way out with the count below zero, as nothing after the optional Persistent comes
        // back into it (the loop drops its backtracking state at its end).
        // Not reached: Match with 2 alternative expressions. > Branch 1 > Unable to match the remainder of the expression
        // after exhausting the loop.: the same way out.
        PatternCase.For(Type, "ShorthandFlagDeclaration", "65061744")
            .Matches(CobraServeGo, ("type", "String"), ("name", "addr"), ("value", "\":7000\""))
            .Matches("pflag.IntP(\"port\", \"p\", 8080, \"port\")", ("type", "Int"), ("name", "port"), ("value", "8080"))
            .Matches("rootCmd.PersistentFlags().UintVarP(&cfg.Port, \"port\", \"\", 9000, \"\")", ("type", "Uint"), ("value", "9000"))
            .Matches("cmd.Flags().StringP(\"listen\", \"l\", \"0.0.0.0:8443\", \"\")", ("name", "listen"), ("value", "\"0.0.0.0:8443\""))
            // pflag imported as flag, as its README suggests.
            .Matches("flag.StringVarP(&addr, \"addr\", \"a\", \"\", \"\")", ("value", "\"\""))
            .Matches("cmd.Flags().StringVarP(\n\t&addr,\n\t\"addr\",\n\t\"a\",\n\t\":7000\",\n\t\"address\",\n)", ("name", "addr"), ("value", "\":7000\""))
            .Matches("pflag.IntVarP(&configuración.Puerto, \"dirección\", \"d\", 8080, \"\")", ("name", "dirección"), ("value", "8080"))
            .Matches("pflag.IntVarP(&port , \"port\" , \"p\" , 8080, \"\")", ("name", "port"), ("value", "8080"))
            .Rejects("")
            .Rejects("cmd.Flags().StringVarP(&addr, \"addr\", \"ad\", \":7000\", \"\")")
            .Rejects("cmd.Flags().StringVar(&addr, \"addr\", \":7000\", \"\")")
            .Rejects("pflag.StringVarP(\n\tcfg.Addr,\n\t\"addr\",\n\t\"a\",\n\t\":8080\",\n\t\"\",\n)")
            .Rejects("pflag.IntP(\"port\", \"p\", defaultPort, \"\")")
            .Rejects("pflag.IntP(\"port\", 8080, \"\")")
            .Rejects("pflag.IntVarP(&port)")
            .Rejects("pflag.BoolP(\"http\", \"h\", true, \"\")")
            .Rejects("pflag.StringP(\"addr\", \"a\", \":8080"),

        // A flag's default when it's an address, host:port in its quotes ("localhost:8080", ":8080", "[::1]:8080").
        PatternCase.For(Type, "AddressLiteral", "fc31ea83")
            .Matches("\":8080\"", ("host", ""), ("port", "8080"))
            .Matches("\"localhost:8080\"", ("host", "localhost"), ("port", "8080"))
            .Matches("\"0.0.0.0:80\"", ("host", "0.0.0.0"), ("port", "80"))
            .Matches("\"[::1]:65535\"", ("host", "[::1]"), ("port", "65535"))
            .Matches("\"[::]:9090\"", ("host", "[::]"), ("port", "9090"))
            // $ takes a final newline; a flag's default is a Go string literal, which can't hold one.
            .Matches("\":8080\"\n", ("port", "8080"))
            .Rejects("")
            .Rejects("\"\"")
            .Rejects(":8080")
            .Rejects("\":8\"")
            .Rejects("\":123456\"")
            .Rejects("\"localhost\"")
            .Rejects("\"localhost")
            .Rejects("\":http\"")
            .Rejects("\"::1:8080\"")
            .Rejects("\"[::1]8080\"")
            .Rejects("\"[::1:8080\"")
            .Rejects("\"http://localhost:8080\"")
            .Rejects("\":8080/api\"")
            .Rejects("\":8080\" "),

        // A flag's default when it's a port alone in its quotes ("8080").
        PatternCase.For(Type, "BarePort", "7fc19cd6")
            .Matches("\"8080\"", ("1", "8080"))
            .Matches("\"80\"", ("1", "80"))
            .Matches("\"65535\"", ("1", "65535"))
            // $ takes a final newline; a flag's default is a Go string literal, which can't hold one.
            .Matches("\"8080\"\n", ("1", "8080"))
            .Rejects("")
            .Rejects("\"\"")
            .Rejects("8080")
            .Rejects("\"8\"")
            .Rejects("\"123456\"")
            .Rejects("\":8080\"")
            .Rejects("\" 8080\"")
            .Rejects("\"8080 \"")
            .Rejects("\"80a0\"")
            .Rejects("\"8080\"x")
            .Rejects("\"8080\"\n\n"),

        // PORT read with os.Getenv or LookupEnv, and the first quoted port within 200 characters after it, the fallback.
        // Not reached: Match with 2 alternative expressions.: its check for no text left and its failure for another first
        // letter, as the search for a start stops only at a G or an L with 17 more characters after it.
        // Not reached: Match with 2 alternative expressions. > Match the string "ookupEnv".: the lines after it, which are that
        // failure for another first letter.
        PatternCase.For(Type, "PortFromEnv", "32c2334f")
            .Matches(ShopMain, ("port", "8080"))
            .Matches("port := os.Getenv(\"PORT\")\nif port == \"\" {\n\tport = \"9000\"\n}", ("port", "9000"))
            .Matches("port, ok := os.LookupEnv(\"PORT\")\nif !ok {\n\tport = \":3000\"\n}", ("port", "3000"))
            .Matches("addr := cmp.Or(os.Getenv( \"PORT\" ), \"80\")", ("port", "80"))
            .Matches("os.Getenv(\"PORT\")" + new string(' ', 200) + "\"65535\"", ("port", "65535"))
            // Whatever the number is for: code right after reading PORT is about the port.
            .Matches("port := os.Getenv(\"PORT\")\nlog.Printf(\"%s since %s\", port, \"2024\")", ("port", "2024"))
            .Rejects("")
            .Rejects("os.Getenv(\"PORT\")" + new string(' ', 201) + "\"8080\"")
            .Rejects("port := os.Getenv(\"PORT\")\nhttp.ListenAndServe(\":\"+port, nil)")
            .Rejects("http.ListenAndServe(cmp.Or(os.Getenv(\"PORT\"), \"127.0.0.1:8080\"), nil)")
            .Rejects("port := os.Getenv(\"PORT\")\nif port == \"\" {\n\tport = \"123456\"\n}")
            .Rejects("port := os.Getenv(\"HTTP_PORT\")\nif port == \"\" {\n\tport = \"8080\"\n}")
            .Rejects("port := MustGetenv(\"PORT\", \"8080\")")
            .Rejects("port := utils.GetEnv(\"PORT\", \"8080\")")
            .Rejects("port := env.GetenvOrDefault(\"PORT\", \"8080\")")
            .Rejects("port := config.Getenv(\"PORT\", \"8080\")")
            .Rejects("addrs, err := net.LookupHost(\"db.example.com\")")
            .Rejects("os.Getenv(\"PORT\"), \"8")
            .Rejects("port := os.Getenv(\"PORT\"" + new string(' ', 5)),

        // PORT read through an env helper with a default (getEnv("PORT", "8080")).
        PatternCase.For(Type, "PortFromEnvHelper", "584daf2b")
            .Matches("port := getEnv(\"PORT\", \"8080\")", ("port", "8080"))
            .Matches("addr := envOr(\"PORT\", \":3000\")", ("port", "3000"))
            .Matches("cfg.Port = config.GetEnvOrDefault(\"PORT\", \"0.0.0.0:9000\")", ("port", "9000"))
            .Matches("p := EnvString( \"PORT\" , \"80\" )", ("port", "80"))
            .Matches("listen := env(\"PORT\", \"localhost:65535\")", ("port", "65535"))
            .Matches("addr := getEnv(\"PORT\", \"bücher.example.com:8080\")", ("port", "8080"))
            .Rejects("")
            .Rejects("port := getEnv(\"PORT\")")
            .Rejects("port := getEnv(\"PORT\", defaultPort)")
            .Rejects("port := getEnv(\"PORT\", \"\")")
            .Rejects("port := getEnv(\"PORT\", \"123456\")")
            .Rejects("port := getEnv(\"HTTP_PORT\", \"8080\")")
            .Rejects("port := lookup(\"PORT\", \"8080\")")
            .Rejects("port := os.Getenv(\"PORT\")")
            // An address in brackets isn't read; the port then comes from elsewhere.
            .Rejects("port := getEnv(\"PORT\", \"[::]:8080\")"),

        // PORT in a struct tag with a default: caarlos0/env, envconfig, or sethvargo's `env:"PORT, default=8080"`.
        // Not reached: The loop iteration failed. Put state back to the way it was before the iteration.: its way out with the
        // count below zero, as nothing after the optional config comes back into it (the loop drops its backtracking state at
        // its end).
        // Not reached: Unable to match the remainder of the expression after exhausting the loop.: the same way out.
        PatternCase.For(Type, "PortFromTag", "3d22aa3b")
            .Matches(EnvConfig, ("port", "8080"))
            .Matches("Port int `envconfig:\"PORT\" default:\"3000\"`", ("port", "3000"))
            .Matches("Port int `env:\"PORT, default=8080\"`", ("port", "8080"))
            .Matches("Addr string `env:\"PORT,default=:9090\"`", ("port", "9090"))
            .Matches("Port string `env:\"PORT\" json:\"port\" envDefault:\"0.0.0.0:8081\"`", ("port", "8081"))
            .Matches("Port int `json:\"port\" env:\"PORT\" envDefault:\"80\"`", ("port", "80"))
            .Matches("Port int `env:\"PORT,overwrite, default=65535\"`", ("port", "65535"))
            .Matches("Port int `env:\"PORT , default=8080\"`", ("port", "8080"))
            .Matches("Port string `env:\"PORT\" envDefault:\"bücher.example.com:8080\"`", ("port", "8080"))
            // Six digits keep five: no app listens there either way.
            .Matches("Port int `env:\"PORT,default=123456\"`", ("port", "12345"))
            // In a default of its own, the closing quote must follow them.
            .Rejects("Port int `env:\"PORT\" envDefault:\"123456\"`")
            .Rejects("")
            .Rejects("Port int `env:\"PORT\"`")
            .Rejects("Port int `env:\"PORT\" json:\"port\"")
            .Rejects("Port int `env:\"PORT\" json:\"port\"\nHost string `env:\"HOST\" envDefault:\"8080\"`")
            .Rejects("Port int `env:\"PORT,required\"`")
            .Rejects("Port int `env:\"PORT,default=\"`")
            .Rejects("Port int `env:\"PORT, required")
            .Rejects("Port int `env:\"PORTS\" envDefault:\"8080\"`")
            .Rejects("Port int `env:\"HTTP_PORT\" envDefault:\"8080\"`")
            .Rejects("Port int `env:\"PORT\" envDefault:\"http\"`")
            .Rejects("Port int `myenv:\"PORT\" envDefault:\"8080\"`")
            // A default written before the name isn't read; the tag libraries' own docs write it after.
            .Rejects("Port int `envDefault:\"8080\" env:\"PORT\"`"),

        // viper's default for the port setting (SetDefault("port", 8080)).
        // Not reached: Undo captures until it reaches the specified capture position.: the port is the match's last step, so
        // no failure comes after a capture.
        PatternCase.For(Type, "PortViperDefault", "52f5d31a")
            .Matches("viper.SetDefault(\"port\", 8080)", ("port", "8080"))
            .Matches("viper.SetDefault(\"PORT\", \"3000\")", ("port", "3000"))
            .Matches("v.SetDefault(\"http.port\", \":9000\")", ("port", "9000"))
            .Matches("viper.SetDefault( \"server.port\" , 80 )", ("port", "80"))
            .Matches("viper.SetDefault(\"http_port\", \"65535\")", ("port", "65535"))
            // Six digits keep five: no app listens there either way.
            .Matches("viper.SetDefault(\"port\", 123456)", ("port", "12345"))
            .Rejects("")
            .Rejects("viper.SetDefault(\"Port\", 8080)")
            .Rejects("viper.SetDefault(\"ports\", 8080)")
            .Rejects("viper.SetDefault(\"db.port\", 5432)")
            .Rejects("viper.SetDefault(\"http.host\", \"0.0.0.0\")")
            .Rejects("viper.SetDefault(\"server.addr\", \":8080\")")
            .Rejects("viper.SetDefault(\"http_ports\", 8080)")
            .Rejects("viper.SetDefault(\"port\", defaultPort)")
            .Rejects("viper.SetDefault(\"port\", 8)")
            .Rejects("viper.SetDefault(key, 8080)")
            .Rejects("viper.SetDefault(" + new string(' ', 9))
            .Rejects("viper.Set(\"port\", 8080)")
            .Rejects("mustSetDefault(\"port\", 8080)")
            // An address isn't read; the port then comes from elsewhere.
            .Rejects("viper.SetDefault(\"port\", \"0.0.0.0:8080\")"),

        // A listen call of net/http or a framework given a written-out address: where the app listens.
        PatternCase.For(Type, "ListenLiteral", "4bc46672")
            .Matches("log.Fatal(http.ListenAndServe(\":8080\", nil))", ("host", ""), ("port", "8080"))
            .Matches("http.ListenAndServeTLS(\":8443\", \"cert.pem\", \"key.pem\", nil)", ("host", ""), ("port", "8443"))
            .Matches("r.Run(\":9090\")", ("port", "9090"))
            .Matches("r.RunTLS(\"0.0.0.0:8443\", \"cert.pem\", \"key.pem\")", ("host", "0.0.0.0"), ("port", "8443"))
            .Matches("e.Logger.Fatal(e.Start(\"0.0.0.0:1323\"))", ("host", "0.0.0.0"), ("port", "1323"))
            .Matches("e.StartTLS(\":443\", \"cert.pem\", \"key.pem\")", ("port", "443"))
            .Matches("log.Fatal(app.Listen(\"[::1]:3000\"))", ("host", "[::1]"), ("port", "3000"))
            .Matches("h := server.Default(server.WithHostPorts(\"127.0.0.1:8888\"))", ("host", "127.0.0.1"), ("port", "8888"))
            .Matches("srv.Listen( \"localhost:80\" )", ("host", "localhost"), ("port", "80"))
            .FindsAll("go http.ListenAndServe(\":80\", redirect)\nlog.Fatal(http.ListenAndServeTLS(\":443\", \"cert.pem\", \"key.pem\", mux))",
                "ListenAndServe(\":80\"", "ListenAndServeTLS(\":443\"")
            .Rejects("")
            .Rejects("http.ListenAndServe(addr, nil)")
            .Rejects("http.ListenAndServe(\":\"+port, nil)")
            .Rejects("http.ListenAndServe(\":http\", nil)")
            .Rejects("net.Listen(\"tcp\", \":8080\")")
            .Rejects("r.Run()")
            .Rejects("e.Start(\":8\")")
            .Rejects("e.Start(\":123456\")")
            .Rejects("e.Start(\"localhost\")")
            .Rejects("app.Listen(\"localhost")
            .Rejects("app.Listen(\"[::1:3000\")")
            .Rejects("h := server.Default(server.WithHostPorts(addr))")
            .Rejects("e.Starting(\":8080\")")
            .Rejects("r.Runner(\":8080\")")
            .Rejects("srv.ListenAndServeTLSConfig(\":8443\")")
            .Rejects("myListenAndServe(\":8080\")")
            .Rejects("NewWithHostPorts(\":8888\")"),

        // An Addr field or assignment with a written-out address (http.Server{Addr: ":8080"}).
        PatternCase.For(Type, "AddrField", "fd87a8e4")
            .Matches(MuxMain, ("host", "0.0.0.0"), ("port", "8000"))
            .Matches("srv := &http.Server{Addr: \":8080\", Handler: mux}", ("host", ""), ("port", "8080"))
            .Matches("srv.Addr = \"127.0.0.1:9000\"", ("host", "127.0.0.1"), ("port", "9000"))
            .Matches("Addr:\"[::]:8443\"", ("host", "[::]"), ("port", "8443"))
            .Matches("s.Addr=\"localhost:80\"", ("host", "localhost"), ("port", "80"))
            // A Redis client's address reads the same: see the question in the notes.
            .Matches("rdb := redis.NewClient(&redis.Options{Addr: \"localhost:6379\"})", ("host", "localhost"), ("port", "6379"))
            .Rejects("")
            .Rejects("srv := &http.Server{Addr: addr}")
            .Rejects("srv.Addr = \":\" + port")
            .Rejects("ListenAddr: \":8080\"")
            .Rejects("Address: \":8080\"")
            .Rejects("Addr: \":8\"")
            .Rejects("Addr: \":123456\"")
            .Rejects("Addr: \"[::1]8080\"")
            .Rejects("Addr: \"[::1:8080\"")
            .Rejects("srv.Addr = \"localhost"),

        // net.Listen on TCP with a written-out address (a gRPC server's).
        PatternCase.For(Type, "NetListen", "7dffb5c1")
            .Matches(GrpcMain, ("host", ""), ("port", "50051"))
            .Matches("net.Listen(\"tcp4\", \"0.0.0.0:9000\")", ("host", "0.0.0.0"), ("port", "9000"))
            .Matches("net.Listen(\"tcp6\", \"[::]:9000\")", ("host", "[::]"), ("port", "9000"))
            .Matches("net.Listen( \"tcp\" , \"localhost:70\" )", ("host", "localhost"), ("port", "70"))
            .Rejects("")
            .Rejects("net.Listen(\"udp\", \":53\")")
            .Rejects("net.Listen(\"tcp5\", \":9000\")")
            .Rejects("net.Listen(\"tcp\", addr)")
            .Rejects("net.Listen(\"tcp\", fmt.Sprintf(\":%d\", port))")
            .Rejects("net.Listen(\"unix\", \"/tmp/app.sock\")")
            .Rejects("net.Listen(\"tcp\", \":9\")")
            .Rejects("net.Listen(\"tcp\", \"[::1:9000\")")
            .Rejects("net.Listen(\"tcp\", \"localhost")
            .Rejects("ln, err := net.Listen(\"tcp\"+family, \":9000\")")
            .Rejects("net.Listen(\"tcp\"" + new string(' ', 6))
            .Rejects("tls.Listen(\"tcp\", \":443\", cfg)")
            .Rejects("mynet.Listen(\"tcp\", \":9000\")"),

        // A port-like variable or constant (port := 8080, DefaultHTTPPort = "3000"): the last resort.
        PatternCase.For(Type, "PortConstant", "fc64be2a")
            .Matches(GrpcMain, ("0", "defaultPort = 50051"), ("port", "50051"))
            .Matches("port := \"3000\"", ("port", "3000"))
            .Matches("var HTTPPort = 80", ("port", "80"))
            .Matches("DefaultServerPort = \"9000\"", ("port", "9000"))
            .Matches("listenPort := 8081", ("port", "8081"))
            .Matches("webPort = 65535", ("port", "65535"))
            .Matches("AppPort=5000", ("port", "5000"))
            .Matches("const PORT = 8080", ("port", "8080"))
            .Rejects("")
            .Rejects("if port == \"8080\" {")
            .Rejects("port = os.Getenv(\"PORT\")")
            .Rejects("Port: 8080")
            .Rejects("portNumber := 8080")
            .Rejects("port = 8")
            .Rejects("port = 808000")
            .Rejects("dbPort = 5432")
            .Rejects("report = 2024")
            .Rejects("httport = 8080")
            .Rejects("deport = 8080")
            .Rejects("sport = 10")
            .Rejects("lport = 10")
            .Rejects("wport = 10")
            .Rejects("aport = 10")
            // DEFAULT_PORT isn't read: \b doesn't fall inside it.
            .Rejects("DEFAULT_PORT = 8080"),

        // An address-like variable or constant with a written-out port (addr := ":8080").
        PatternCase.For(Type, "AddrConstant", "b6288067")
            .Matches("addr := \":8080\"", ("port", "8080"))
            .Matches("const DefaultAddr = \"0.0.0.0:3000\"", ("port", "3000"))
            .Matches("listenAddress = \"[::]:9000\"", ("port", "9000"))
            .Matches("var httpAddr = \"localhost:8081\"", ("port", "8081"))
            .Matches("ServerAddress := \"127.0.0.1:80\"", ("port", "80"))
            .Matches("webAddr=\":65535\"", ("port", "65535"))
            .Matches("APPADDR = \":5000\"", ("port", "5000"))
            .Matches("const HTTPAddr = \":8080\"", ("port", "8080"))
            .Matches("serverAddr := \"0.0.0.0:9000\"", ("port", "9000"))
            .Matches("ListenAddr = \":443\"", ("port", "443"))
            .Matches("WebAddress = \"[::1]:3000\"", ("port", "3000"))
            .Rejects("")
            .Rejects("addr = flag.String(\"addr\", \":8080\", \"\")")
            .Rejects("if addr == \":8080\" {")
            .Rejects("addr := \":http\"")
            .Rejects("addr := \":\" + port")
            .Rejects("addr := \"[::1]8080\"")
            .Rejects("dbAddr := \"localhost:5432\"")
            .Rejects("DBAddr := \"localhost:5432\"")
            .Rejects("address := \"example.com\"")
            .Rejects("addresses := \":8080\"")
            .Rejects("addon := \":8080\"")
            .Rejects("addr := \":8\"")
            .Rejects("addr := \":123456\"")
            .Rejects("addr := \"[::1]:123456\"")
            .Rejects("addr := \"[::1")
            .Rejects("addr := \"localhost")
            // DEFAULT_ADDR isn't read: \b doesn't fall inside it.
            .Rejects("DEFAULT_ADDR = \":8080\""),

        // A listen call or Addr given localhost, 127.0.0.1 or [::1], written out or built: an app the container's port
        // can't reach.
        PatternCase.For(Type, "LocalListenCall", "1a941292")
            .Matches("http.ListenAndServe(\"localhost:8080\", nil)", ("host", "localhost"), ("port", "8080"))
            .Matches("http.ListenAndServe(\"127.0.0.1:\"+port, nil)", ("host", "127.0.0.1"), ("port", null))
            .Matches("http.ListenAndServe(fmt.Sprintf(\"127.0.0.1:%s\", port), nil)", ("host", "127.0.0.1"), ("port", null))
            .Matches("srv.ListenAndServeTLS(\"localhost:8443\", certFile, keyFile)", ("host", "localhost"), ("port", "8443"))
            .Matches("srv := &http.Server{Addr: \"localhost:8080\"}", ("host", "localhost"), ("port", "8080"))
            .Matches("srv.Addr = \"[::1]:8080\"", ("host", "[::1]"), ("port", "8080"))
            .Matches("lis, _ := net.Listen(\"tcp\", \"127.0.0.1:9000\")", ("host", "127.0.0.1"), ("port", "9000"))
            .Matches("lis, _ := net.Listen( \"tcp\" , \"127.0.0.1:9000\")", ("host", "127.0.0.1"), ("port", "9000"))
            .Matches("net.Listen(\"tcp4\", fmt.Sprintf( \"localhost:%d\", port))", ("host", "localhost"), ("port", null))
            .Matches("r.Run(\"localhost:8080\")", ("host", "localhost"), ("port", "8080"))
            .Matches("e.Start(\"[::1]:1323\")", ("host", "[::1]"), ("port", "1323"))
            .Matches("app.Listen( \"127.0.0.1:3000\")", ("host", "127.0.0.1"), ("port", "3000"))
            // Six digits aren't a port: the host alone is kept.
            .Matches("http.ListenAndServe(\"localhost:123456\", nil)", ("host", "localhost"), ("port", null))
            // A Redis client's address reads the same: see the question in the notes.
            .Matches("rdb := redis.NewClient(&redis.Options{Addr: \"localhost:6379\"})", ("host", "localhost"), ("port", "6379"))
            .Rejects("")
            .Rejects("http.ListenAndServe(\":8080\", nil)")
            .Rejects("http.ListenAndServe(\"0.0.0.0:8080\", nil)")
            .Rejects("http.ListenAndServe(\"localhost\", nil)")
            .Rejects("http.ListenAndServe(\"localhost.example.com:8080\", nil)")
            .Rejects("http.ListenAndServe(\"127.0.0.2:8080\", nil)")
            .Rejects("net.Listen(\"udp\", \"127.0.0.1:53\")")
            .Rejects("net.Listen(\"tcp5\", \"localhost:9000\")")
            .Rejects("lis, err := net.Listen(\"tcp\", addr)")
            .Rejects("net.Listen(\"tcp\")")
            .Rejects("net.Listen(\"tcp\"")
            .Rejects("net.Listen(\"tcp")
            .Rejects("conn, _ := net.Dial(\"tcp\", \"localhost:5432\")")
            .Rejects("resp, _ := client.Get(\"http://localhost:8080/health\")")
            .Rejects("srv.ListenAndServeTLSConfig(\"localhost:8443\")")
            .Rejects("ListenAddr: \"localhost:8080\"")
            // A written-out StartTLS or RunTLS address is ListenLiteral's, whose host says localhost itself.
            .Rejects("e.StartTLS(\"localhost:8443\", c, k)"),

        // A //go:embed directive and the patterns after it.
        // Not reached: 1st capture group. > Match a character other than '\n' greedily at least once.: giving characters back,
        // which only the end-of-line check after it would ask for, and the patterns run to a line's end.
        // Not reached: Match if at the end of a line.: its failure, for the same reason.
        // Not reached: Undo captures until it reaches the specified capture position.: the patterns are the match's last step,
        // so no failure comes after a capture.
        PatternCase.For(Type, "EmbedDirective", "d3032f01")
            .FindsAll(AssetsGo, "\n//go:embed templates/*.html \"static files\"", "\n//go:embed version.txt")
            .Matches(AssetsGo, ("1", "templates/*.html \"static files\""))
            .Matches("package web\n\nimport \"embed\"\n\n//go:embed all:dist\nvar Dist embed.FS\n", ("0", "\n//go:embed all:dist"), ("1", "all:dist"))
            .Matches("\t//go:embed\tstatic", ("1", "static"))
            .Matches("//go:embed  a.txt b.txt ", ("1", "a.txt b.txt "))
            // An empty one takes the next line; Go refuses a //go:embed without a pattern, so no module that builds has one.
            .Matches("//go:embed\nvar x embed.FS", ("1", "var x embed.FS"))
            // At the end of the text, trailing whitespace is the patterns, in which EmbedPattern finds none.
            .Matches("//go:embed  ", ("1", " "))
            .Rejects("")
            .Rejects("//go:embed")
            .Rejects("//go:embed ")
            .Rejects("\t//go:embed ")
            .Rejects("//go:embed\n\n")
            .Rejects("// go:embed static")
            .Rejects("//go:embedstatic")
            .Rejects("x //go:embed static")
            .Rejects("/* //go:embed static */")
            .Rejects("//go:generate go run gen.go"),

        // Each pattern of a //go:embed line: quoted ("…" or `…`) when it holds a space, else a run of other characters.
        PatternCase.For(Type, "EmbedPattern", "2b9a80e3")
            .FindsAll("templates/*.html \"static files\"", "templates/*.html", "\"static files\"")
            .Matches("\"static files\"", ("quoted", "static files"))
            .Matches("`assets dir`", ("quoted", "assets dir"))
            .Matches("all:dist", ("0", "all:dist"), ("quoted", null))
            .Matches("café/*.html", ("0", "café/*.html"), ("quoted", null))
            .FindsAll("a.txt\tb.txt  c/*.css", "a.txt", "b.txt", "c/*.css")
            .FindsAll("\"static files", "static", "files")
            .FindsAll("`static files", "static", "files")
            .FindsAll("a\"b", "a", "b")
            .Rejects("")
            .Rejects("   \t ")
            .Rejects("\"\"")
            .Rejects("``"),

        // httpport in Beego's conf/app.conf.
        // Not reached: Undo captures until it reaches the specified capture position.: the port is the match's last step, so
        // no failure comes after a capture.
        PatternCase.For(Type, "BeegoHttpPort", "bb0e8434")
            .Matches(AppConf, ("1", "8081"))
            .Matches("HttpPort = 8080", ("1", "8080"))
            .Matches("HTTPPORT=80", ("1", "80"))
            .Matches("  httpport\t=\t65535", ("1", "65535"))
            // The first one, whatever its section: Gitberth doesn't read runmode.
            .Matches("runmode = prod\n\n[dev]\nhttpport = 8080\n\n[prod]\nhttpport = 80\n", ("1", "8080"))
            // Six digits keep five: Beego refuses that port either way.
            .Matches("httpport = 123456", ("1", "12345"))
            .Rejects("")
            .Rejects("# httpport = 8080")
            .Rejects("; httpport = 8080")
            .Rejects("httpsport = 10443")
            .Rejects("httpport = ${HTTP_PORT||8080}")
            .Rejects("httpport = 8")
            .Rejects("httpaddr = 127.0.0.1")
            .Rejects("myhttpport = 8080")
            .Rejects("httpport: 8080"),

        // A variable read with os.Getenv or LookupEnv (or syscall's): one to suggest.
        // Not reached: Match with 2 alternative expressions.: their checks for no text left, as the search for a start stops
        // only with 13 more characters after it.
        // Not reached: Match with 2 alternative expressions. > Match the string "yscall".: the lines after it, which are the
        // failure for a first letter other than o or s, as the search for a start stops only at one of them.
        PatternCase.For(Type, "GetenvCall", "9c4bdc70")
            .FindsAll(EnvMain, "os.Getenv(\"DATABASE_URL\")", "os.LookupEnv(\"REDIS_URL\")")
            .Matches("dsn := os.Getenv(\"DATABASE_URL\")", ("1", "DATABASE_URL"))
            .Matches("v, ok := os.LookupEnv(\"REDIS_URL\")", ("1", "REDIS_URL"))
            .Matches("home, _ := syscall.Getenv(\"HOME\")", ("1", "HOME"))
            .Matches("os.Getenv( \"_private\" )", ("1", "_private"))
            .Matches("syscall.LookupEnv(\"lower_case9\")", ("1", "lower_case9"))
            .Rejects("")
            .Rejects("os.Getenv(\"1BAD\")")
            .Rejects("os.Getenv(\"WITH-DASH\")")
            .Rejects("os.Getenv(key)")
            .Rejects("os.Getenv(\"\")")
            .Rejects("os.Getenv(\"PREFIX_\" + name)")
            .Rejects("os.Getenv(\"DATABASE_URL")
            .Rejects("os.Setenv(\"X\", \"1\")")
            .Rejects("os.ExpandEnv(\"$HOME\")")
            .Rejects("wd, err := os.Getwd()\nif err != nil {")
            .Rejects("err := os.Link(\"a.txt\", \"b.txt\")")
            .Rejects("lookup := os.Getenv\nport := lookup(\"PORT\")")
            .Rejects("getenv := syscall.Getenv")
            .Rejects("osName := runtime.GOOS + \"/\" + runtime.GOARCH")
            .Rejects("myos.Getenv(\"X\")")
            .Rejects("syslog.Getenv(\"X\")")
            .Rejects("ox.Getenv(\"X\")")
            .Rejects("oyster.Getenv(\"KEY\")"),

        // A variable read through a helper with env in its name (getEnv("SENTRY_DSN", "")); upper-case names only, so map
        // keys don't count. os.Getenv's read here too, and os.Setenv's, which EnvKeys leaves out by the name.
        PatternCase.For(Type, "EnvHelperCall", "b55d1a84")
            .FindsAll(EnvMain, "Getenv(\"DATABASE_URL\")", "LookupEnv(\"REDIS_URL\")", "getEnv(\"SENTRY_DSN\",", "Setenv(\"SET_BY_ITSELF\",")
            .Matches("sentry := getEnv(\"SENTRY_DSN\", \"\")", ("fn", "getEnv"), ("key", "SENTRY_DSN"))
            .Matches("key := mustEnv(\"API_KEY\")", ("fn", "mustEnv"), ("key", "API_KEY"))
            .Matches("cfg.Name = config.GetEnvString(\"APP_NAME\", \"shop\")", ("fn", "GetEnvString"), ("key", "APP_NAME"))
            .Matches("os.Unsetenv(\"TMPDIR\")", ("fn", "Unsetenv"), ("key", "TMPDIR"))
            .Matches("Env( \"X9\" )", ("fn", "Env"), ("key", "X9"))
            .Matches("getEnv(\"LONG_NAME\"\n\t, \"x\")", ("key", "LONG_NAME"))
            .Rejects("")
            .Rejects("viper.BindEnv(\"db_name\")")
            .Rejects("getEnv(\"Mixed_Case\", \"\")")
            .Rejects("getEnv(\"9LIVES\")")
            .Rejects("getEnv(\"API-KEY\")")
            .Rejects("getEnv(\"KEY\" + suffix)")
            .Rejects("getEnv(\"API_KEY")
            .Rejects("getEnv(key)")
            .Rejects("lookup(\"API_KEY\")")
            // Case counts in the name's env; such a helper's variables aren't suggested.
            .Rejects("ENV(\"API_KEY\")"),

        // A variable named in an env or envconfig struct tag.
        // Not reached: The loop iteration failed. Put state back to the way it was before the iteration.: its way out with the
        // count below zero, as nothing after the optional config comes back into it (the loop drops its backtracking state at
        // its end).
        // Not reached: Unable to match the remainder of the expression after exhausting the loop.: the same way out.
        PatternCase.For(Type, "EnvStructTag", "ac94e555")
            .FindsAll(EnvConfig, "env:\"PORT\"", "env:\"DATABASE_URL,", "env:\"LOG_LEVEL\"")
            .Matches("SMTPHost string `env:\"SMTP_HOST\" envDefault:\"localhost\"`", ("1", "SMTP_HOST"))
            .Matches("Region string `envconfig:\"AWS_REGION\" default:\"eu-west-1\"`", ("1", "AWS_REGION"))
            .Matches("Token string `env:\"GITHUB_TOKEN,required\"`", ("1", "GITHUB_TOKEN"))
            .Matches("Debug bool `json:\"debug\" env:\"debug_mode\"`", ("1", "debug_mode"))
            .Matches("X string `env:\"_X\"`", ("1", "_X"))
            .Rejects("")
            .Rejects("Name string `env:\"\"`")
            .Rejects("Skip string `env:\"-\"`")
            .Rejects("Port int `envDefault:\"8080\"`")
            .Rejects("Region string `envconfig \"AWS_REGION\"`")
            .Rejects("Port int `myenv:\"PORT\"`")
            .Rejects("Port int `env:\"PORT NUMBER\"`")
            .Rejects("Port int `env:PORT`")
            .Rejects("Port int `env:\"9PORT\"`")
            .Rejects("Port int `env:\"PORT`")
            .Rejects("Port int `env:\"PORT"),

        // The variable viper's BindEnv binds a key to, when it names one (BindEnv("stripe.key", "STRIPE_SECRET_KEY")).
        PatternCase.For(Type, "ViperBindEnvNamed", "8d7aff06")
            .FindsAll(EnvMain, ".BindEnv(\"stripe.key\", \"STRIPE_SECRET_KEY\"")
            .Matches("viper.BindEnv(\"stripe.key\", \"STRIPE_SECRET_KEY\")", ("1", "STRIPE_SECRET_KEY"))
            .Matches("viper.BindEnv( \"\" , \"lower_name\" )", ("1", "lower_name"))
            .Matches("_ = v.BindEnv(\"port\",\n\t\"_PORT\")", ("1", "_PORT"))
            // Only the first of several names is suggested; viper reads them in turn.
            .Matches("v.BindEnv(\"db.url\", \"DATABASE_URL\", \"DB_URL\")", ("1", "DATABASE_URL"))
            .Rejects("")
            .Rejects("viper.BindEnv(\"port\")")
            .Rejects("viper.BindEnv(\"key\", envName)")
            .Rejects("viper.BindEnv(\"key\", \"9X\")")
            .Rejects("viper.BindEnv(\"key\", \"WITH-DASH\")")
            .Rejects("viper.BindEnv(\"key\", \"\")")
            .Rejects("viper.BindEnv(\"unclosed, \"KEY\")")
            .Rejects("viper.BindEnv(\"db.port")
            .Rejects("viper.BindEnv(\"key\", \"KEY")
            .Rejects("viper.BindEnv(\"key\", ")
            .Rejects("viper.BindEnv(key, \"KEY\")")
            .Rejects("viper.BindEnv(" + new string(' ', 6))
            .Rejects("viper.BindEnvs(\"a\", \"B\")")
            .Rejects("BindEnv(\"a\", \"B\")"),

        // A key viper's BindEnv binds alone, which reads the key's upper-case name.
        PatternCase.For(Type, "ViperBindEnvKey", "fbbdb171")
            .FindsAll(EnvMain, ".BindEnv(\"db_name\")")
            .Matches("viper.BindEnv(\"db_name\")", ("1", "db_name"))
            .Matches("v.BindEnv( \"PORT\" )", ("1", "PORT"))
            .Matches("_ = viper.BindEnv(\"redisUrl2\")", ("1", "redisUrl2"))
            .Rejects("")
            .Rejects("viper.BindEnv(\"stripe.key\")")
            .Rejects("viper.BindEnv(\"_x\")")
            .Rejects("viper.BindEnv(\"9x\")")
            .Rejects("viper.BindEnv(\"key\", \"ENV\")")
            .Rejects("viper.BindEnv(key)")
            .Rejects("viper.BindEnv(\"\")")
            .Rejects("viper.BindEnv(\"port")
            .Rejects("BindEnv(\"port\")"),
    ];
}
