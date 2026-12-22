namespace Gitberth.Cli;

public sealed partial class Cli
{
    internal const string MainHelp = """
        gitberth: deploy and run apps on your Gitberth from a terminal, with an API token.

        Usage: gitberth <command> [options]

          login                       Sign in: Gitberth's address and an API token, saved for you alone
          logout                      Forget the saved sign-in
          whoami                      The Gitberth and the token you're signed in with
          ls [filter]                 The apps: state, address, commit, last deploy
          deploy [folder]             Upload a folder: a new site, or an app's new version with --app
          env pull [file] --app NAME  An app's variables into .env.local
          logs <app> [-f]             An app's recent log lines; -f follows them
          promote <app> <preview>     Deploy a preview to production
          rollback <app> [deploy]     Go back to an earlier deploy
          open <app>                  Open an app's address in the browser
          version                     This command line's version, and Gitberth's

        gitberth <command> --help says more about one. GITBERTH_URL and GITBERTH_TOKEN, when set, sign in instead of the
        saved sign-in. Exit codes: 0 done, 1 failed, 2 wrong usage, 3 not signed in, 4 not allowed, 5 not found,
        6 Gitberth out of reach. Gitberth's Help has the whole guide (Command line).

        """;

    internal static string? Help(string command) => command switch
    {
        "login" => """
            gitberth login [--url ADDRESS] [--token-stdin]

            Asks for Gitberth's address (like http://192.168.1.10:8080) and an API token (made in Gitberth's Settings › AI agents
            and API; Operate is enough to deploy, Admin also pulls secret variables), checks them, and saves them in your config
            folder, where only you can read them.

              --url ADDRESS    Gitberth's address, without asking
              --token-stdin    Read the token from standard input: echo "$TOKEN" | gitberth login --url ... --token-stdin

            """,
        "logout" => """
            gitberth logout

            Forgets the saved sign-in. The token itself keeps working until it's revoked in Gitberth's Settings › AI agents and API.

            """,
        "whoami" => """
            gitberth whoami [--json]

            The token you're signed in with (its name, access and expiry), and Gitberth's version and address.

            """,
        "ls" or "list" => """
            gitberth ls [filter] [--json]

            Every app (or those whose name, key, image or repo has the filter in it): its state, its address, the commit it runs
            and its last deploy.

            """,
        "deploy" => """
            gitberth deploy [folder] [options]

            Uploads the folder (the current one by default), leaving out .git, node_modules, .venv, venv, __pycache__,
            .next/cache and .DS_Store, as New app's upload does. By default it's a new site (Sites need their domain, chosen on
            Gitberth's Sites page), named as the Sites page says; the address is printed. A folder that's a project (a
            package.json, a Dockerfile…) becomes an app, which takes an Admin token.

              --name NAME        That site's new version (a new site with the name when there's none)
              --replace ADDRESS  A new version of the site at that address (3fa9.example.net); never a new site
              --domain DOMAIN    A new site under that one of the sites' domains
              --app NAME         A new version of that uploaded app; a new app when none has the name (Admin)
              --no-wait          Don't wait for the deploy an upload starts
              --json             Print Gitberth's answer as JSON

            """,
        "env" or "env pull" => """
            gitberth env pull [file] --app NAME [options]

            Writes the app's variables, as its deploys get them, into the file (.env.local by default): its own and the shared
            ones that reach it. Values Gitberth keeps secret come only with an Admin token, and each such read is in Gitberth's
            audit log; with any other token they're comments that say so.

              --app NAME              The app
              -e, --environment ENV   production (the default), preview, or an environment's name (staging)
              -y, --yes               Replace the file without asking
              --no-secrets            Leave secret values out, even with an Admin token
              --json                  Print the variables as JSON instead of writing the file

            """,
        "logs" => """
            gitberth logs <app> [options]

            The app's recent log lines, with their times, newest last.

              -f, --follow        Keep printing new lines until Ctrl+C
              -n, --tail N        How many of the last lines (1 to 5000; 100 by default)
              --since WHEN        Only lines since then: 10m, 2h, 1d, or a time like 2026-11-15T10:00:00Z
              --grep TEXT         Only lines with the text in them (or /a regular expression/)
              --service NAME      A Compose app's service (its web service by default)
              --json              Print Gitberth's answer as JSON

            """,
        "promote" => """
            gitberth promote <app> <preview> [--no-wait] [--json]

            Deploys a preview's commit to production, as Promote on the app's Previews tab does. Name the preview by its branch,
            its pull request (#12), its key or the number of its deploy. Waits for production's deploy unless --no-wait.

            """,
        "rollback" => """
            gitberth rollback <app> [deploy] [--yes] [--no-wait] [--json]

            Rolls the app back to an earlier deploy (its number, like 12 or #12), or without one to the newest earlier deploy
            whose image Gitberth still keeps. An app that runs a registry's image goes back to the image it ran before its last
            update. Asks first unless --yes. Waits for it unless --no-wait.

            """,
        "open" => """
            gitberth open <app> [--page] [--print]

            Opens the app's address in the browser: its main domain, else its address on the LAN.

              --page    Open its page in Gitberth instead
              --print   Only print the address

            """,
        "version" => """
            gitberth version [--json]

            This command line's version, and Gitberth's when you're signed in.

            """,
        _ => null,
    };
}
