# The command line

`gitberth` is a small program for Windows, macOS and Linux that does from a terminal what you'd otherwise do on
Gitberth's pages: put a folder up, pull an app's variables into `.env.local`, read its logs, promote a preview, roll
back, list the apps. It works like Vercel's command line, so the commands you know from there have a Gitberth
counterpart. It talks to Gitberth's [HTTP API](../reference/api.md) with an API token, so everything it does is in the
[audit log](audit-log.md) under the token's name.

## Get it

Each Gitberth release has the command line as one file per system, with nothing else to install.

**Linux and macOS:**

```bash
curl -fsSL https://raw.githubusercontent.com/johnhowelljr/Gitberth/main/install-cli.sh | sh
```

It downloads the file for your system from the newest release, checks it against its SHA-256 sum, and puts it in
`/usr/local/bin` when it can write there (run it with `sudo sh` for that), else in `~/.local/bin`. `GITBERTH_CLI_DIR`
picks another folder, and `GITBERTH_CLI_VERSION=1.19.0` another release.

**Windows** (PowerShell), into a folder of your own that's then on your PATH:

```powershell
$d = "$env:LOCALAPPDATA\Programs\gitberth"; New-Item -ItemType Directory -Force $d | Out-Null; Invoke-WebRequest https://github.com/johnhowelljr/Gitberth/releases/latest/download/gitberth-cli-windows-x64.exe -OutFile "$d\gitberth.exe"; [Environment]::SetEnvironmentVariable("Path", [Environment]::GetEnvironmentVariable("Path", "User") + ";$d", "User")
```

Open a new terminal afterwards for the PATH to take. The files are also on each release's page to download by hand:
`gitberth-cli-linux-x64`, `gitberth-cli-linux-arm64`, `gitberth-cli-macos-x64`, `gitberth-cli-macos-arm64` and
`gitberth-cli-windows-x64.exe`, each with its `.sha256`.

## Sign in

Make a token in **Settings › AI agents and API** (see [AI agents and the API](ai-agents.md#make-a-token)): **Operate**
is enough to deploy, roll back and read logs; only an **Admin** token pulls secret variables' values, and only Admin
makes a new app from a folder. The section's **Command line** row has the sign-in line for your Gitberth, ready to copy.

```bash
gitberth login --url http://192.168.50.10:8080
```

It asks for the token without showing it, checks both with Gitberth, and saves them in your config folder
(`%APPDATA%\gitberth\config.json` on Windows, `~/.config/gitberth/config.json` on Linux and macOS), which only you can
read. In a script, give them as variables instead: `GITBERTH_URL` and `GITBERTH_TOKEN` win over the saved sign-in
(`GITBERTH_CONFIG` names another file). `echo "$TOKEN" | gitberth login --url … --token-stdin` signs in without a
question.

`gitberth whoami` says which Gitberth and token you're signed in with; `gitberth logout` forgets the saved sign-in (the
token itself works until you revoke it in Settings).

## Commands

| Command | What it does |
|---|---|
| `gitberth ls [filter]` | Every app: its state, address, the commit it runs and its last deploy. |
| `gitberth deploy [folder]` | Puts the folder (the current one by default) up as a new [site](sites.md) and prints its address. |
| `gitberth deploy [folder] --replace <address>` | A new version of the site at that address. |
| `gitberth deploy [folder] --name <name>` | That site's new version, or a new site with the name. |
| `gitberth deploy [folder] --app <name>` | A new version of that [uploaded app](deploy-a-folder.md); a new app when none has the name (Admin). |
| `gitberth env pull [file] --app <name>` | The app's variables into `.env.local` (or the file named). |
| `gitberth logs <app> [-f]` | The app's last 100 log lines; `-f` keeps printing new ones until Ctrl+C. |
| `gitberth promote <app> <preview>` | Deploys a [preview](previews.md)'s commit to production. |
| `gitberth rollback <app> [deploy]` | Back to an earlier [deploy](deploys-and-rollbacks.md). |
| `gitberth open <app>` | Opens the app's address in your browser. |
| `gitberth version` | The command line's version, and Gitberth's. |

`gitberth <command> --help` says every option of a command. Data goes to standard output (an address, a table, or JSON
with `--json` on `ls`, `whoami`, `deploy`, `env pull`, `logs`, `promote` and `rollback`), and what's happening to
standard error, so `url=$(gitberth deploy ./public)` takes the address alone.

### Deploy a folder

```bash
gitberth deploy ./public                       # a new site: https://3fa9.example.net
gitberth deploy ./public --replace 3fa9.example.net
gitberth deploy . --app orders-api             # orders-api's new version, built and deployed
```

The folder leaves out what New app's [Upload a folder](deploy-a-folder.md) leaves out: `.git`, `node_modules`, `.venv`,
`venv`, `__pycache__`, `.next/cache` and `.DS_Store`, at any depth. It goes up as one archive of at most 2 GiB.

- **A site** needs the sites' domain, chosen on Gitberth's **Sites** page; until then `deploy` says so (and that
  `--app` works without one). A new site is named as the Sites page's **New sites' names** says, after the folder or
  with a random name; `--domain` puts it under another of the sites' domains. A folder that's a project (a
  `package.json`, a `Dockerfile`…) becomes an app with the site's name, which takes an Admin token.
- **An app** (`--app`) takes a new version with an Operate token when it runs one container, and an Admin token when
  it's a Compose app, as the [upload API](../reference/api.md#upload-a-folder-or-an-archive) says.
- It waits for the deploy an upload starts (up to 10 minutes), prints the app's address, and ends with exit code 1 and
  the last lines of the deploy's log when it failed. `--no-wait` returns once the upload is in.

### Pull an app's variables

```bash
gitberth env pull --app orders-api                       # production's, into .env.local
gitberth env pull .env.preview --app orders-api -e preview
gitberth env pull .env.staging --app orders-api -e staging  # one of its environments, by name
```

It writes the variables a deploy of that environment gets: the app's own (a Production or Preview value winning over
one for every deploy) and the [shared variables](environment-variables.md) that reach it. Each line is `NAME='value'`,
sorted by name, quoted so dotenv, Next.js, Vite and Node's `--env-file` read the value back as it is (a value with a
line break or a single quote goes in double quotes, with line breaks written `\n`, as Vercel writes them).

- **Secret values** (marked secret, or secret by their name or value) come only with an **Admin** token, and every such
  read is in the audit log with the variables' names, never their values. With a Read or Operate token each secret is
  a comment that says so, and `env pull` lists them. `--no-secrets` leaves them out even with an Admin token.
- The file is readable by you alone on Linux and macOS. Keep it out of Git.
- A file that's there already is replaced only when you say so: it asks, and in a script `--yes` says it.
- Gitberth has production and preview, no development environment: pull production's or preview's.

### Logs, promote, roll back

```bash
gitberth logs orders-api -f --grep error       # follow, only lines with "error"
gitberth logs shop --service worker -n 500     # a Compose app's other service
gitberth promote orders-api '#42'              # the pull request's preview (or its branch, or its key)
gitberth rollback orders-api                   # the newest earlier deploy whose image is kept
gitberth rollback orders-api 118 --yes         # deploy #118, without asking
```

`rollback` asks before it rolls back; in a script, `--yes` says it's meant. Without a deploy's number it goes back to
the newest earlier deploy Gitberth still has the image of; an app that runs a registry's image goes back to the image it
ran before its last update. `promote` and `rollback` wait for the deploy they start, unless `--no-wait`.

`open <app>` opens the app's main domain, else its address on your network; `--page` opens its page in Gitberth, and
`--print` only prints the address.

## From Vercel's command line

| Vercel | Gitberth |
|---|---|
| `vercel login` | `gitberth login` (Gitberth's address and an API token) |
| `vercel whoami` | `gitberth whoami` |
| `vercel deploy` / `vercel` | `gitberth deploy` (a site), or `gitberth deploy --app <name>` |
| `vercel deploy --prod` | `gitberth deploy --app <name>` (an uploaded app has production only), or a push to its branch for a Git app |
| `vercel env pull [file]` | `gitberth env pull [file] --app <name>` |
| `vercel env pull --environment=preview` | `gitberth env pull --app <name> -e preview` |
| `vercel logs <deployment>` | `gitberth logs <app>` (`-f` to follow) |
| `vercel promote <deployment>` | `gitberth promote <app> <preview>` |
| `vercel rollback [deployment]` | `gitberth rollback <app> [deploy]` |
| `vercel ls` / `vercel list` | `gitberth ls` |
| `vercel open` | `gitberth open <app> --page` |
| `vercel --version` | `gitberth --version` |

Not there: `vercel link` (name the app with `--app`), `vercel env add` (set variables on the app's **Environment**
tab, or with the API's `set_env_vars`), `vercel dev`, `vercel domains` and `vercel inspect`.

## Exit codes

| Code | When |
|---|---|
| 0 | It worked (or Ctrl+C stopped `logs -f`). |
| 1 | Gitberth refused it or it failed: a deploy that failed, an upload it didn't take, a file that's there already. |
| 2 | The command line itself was wrong: an unknown command or option, a missing argument, `rollback` without `--yes` in a script. |
| 3 | Not signed in, or Gitberth didn't take the token (unknown, revoked or expired). |
| 4 | The token's access doesn't allow it. |
| 5 | What it names isn't there: an app, a preview, a deploy, a site. |
| 6 | Gitberth can't be reached at its address. |

## Limits

- It needs a Gitberth of the same release or newer: an older one is said plainly (`whoami` and `env pull` use reads
  that came with the command line).
- Tokens work on your network only, never through the tunnel: run it where Gitberth's address answers.
- On Linux it needs OpenSSL for an `https://` address, as nearly every distribution has.
