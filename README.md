# Gitberth

Deploy your apps from GitHub and run every container on your home server from one web page.

![Gitberth's dashboard](docs/images/dashboard.webp)

Gitberth is a single container that runs in a Proxmox LXC next to the apps it manages. Paste a GitHub URL, public or private, and it works out how to build the project, builds a Docker image, runs it with your ports, variables and volumes, and deploys every new commit. Images from Docker Hub or any registry, images already on the host, and `docker run` commands or Compose files you paste become apps the same way. So does every container already on the host, whoever started it.

Gitberth is free for personal use. Businesses need a license; see [License](#license).

## What it does

- **Builds from any Git host.** Node.js, Python, Go, .NET, Rust, Ruby, PHP, Java, static sites, or the repo's own Dockerfile, found by looking at the repo: on GitHub, gitlab.com or your own GitLab, Forgejo, Gitea, Bitbucket, or any Git server over https or ssh. Each push deploys within about 30 seconds, and a deploy that fails its checks leaves the running version in place. [How Gitberth builds your project](docs/reference/build-detection.md) · [GitLab](docs/guides/gitlab-integration.md) · [Git hosts](docs/guides/git-hosts.md)
- **Compose apps.** A repo with a `compose.yaml` (a web app, a worker, Redis) deploys as one app with all its services, with previews and rollbacks like any Git app; a pasted Compose file becomes one app the same way. [Compose apps](docs/guides/compose-apps.md)
- **One-click app templates.** A gallery of about 40 popular self-hosted apps (Uptime Kuma, Vaultwarden, n8n, Forgejo, Paperless-ngx, Nextcloud, Node-RED, ntfy and more): pick one, and Gitberth sets it up with its database, generated secrets and domain, then deploys it. [App templates](docs/guides/templates.md)
- **Move in from another host.** Bring apps over from Vercel, Netlify, Heroku, Render, Railway and Fly.io, with a token that's used once and forgotten, or from a repo's own host files: their repos, build settings, variables, Postgres with its data, and domains, which keep pointing at the old host until you switch each one. [Move in from another host](docs/guides/move-in.md)
- **Previews of every pull request.** Each pull request, and each branch if you like, runs next to production with its own address and its own data, with variables for production or for previews, and **Promote** puts a preview's commit into production. [Preview deployments](docs/guides/previews.md)
- **Says what's wrong, and fixes it.** When a deploy fails, Gitberth reads its log and tells you what's wrong and how to fix it, and one click has it do the fixing: a folder that needs a volume, a missing setting or database, the wrong port. [What's wrong and how to fix it](docs/guides/deploys-and-rollbacks.md#whats-wrong-and-how-to-fix-it)
- **Ship safely.** Staging environments that follow a branch and stay up, deploys that wait for your CI's checks, rolling releases that give a new version a share of the visitors first and roll it back when its errors go up, and a password (with share links) in front of any app. [Environments](docs/guides/environments.md) · [Wait for checks](docs/guides/deploys-and-rollbacks.md#wait-for-checks-before-going-live) · [Rolling releases](docs/guides/rolling-releases.md) · [Password protection](docs/guides/protection.md)
- **Talks to GitHub, GitLab and you.** Each deploy marks its commit on GitHub or GitLab, a pull request's (or merge request's) preview comments its address, a push deploys at once through a webhook, and a failed deploy or a crash sends a message by email, Discord, Slack, Telegram, ntfy, Gotify, Pushover or webhook. [GitHub integration](docs/guides/github-integration.md) · [GitLab](docs/guides/gitlab-integration.md) · [Notifications](docs/guides/notifications.md)
- **Deploy hooks.** A secret URL per app that deploys it when a CMS, a scheduled job or CI calls it, as on Vercel. [Deploy hooks](docs/guides/deploy-hooks.md)
- **Databases from the app page.** Add a Postgres, MySQL, MariaDB or MongoDB database, a Redis, or file storage (an S3 bucket of its own) to any app in a click: Gitberth makes it and its login, and puts the connection string in the app's variables, such as `DATABASE_URL`. Each preview gets its own, empty or a copy of production's, dropped when it goes. [Databases](docs/guides/databases.md)
- **Shared variables.** Set a value many apps use once (`TZ`, a mail server, an API key), for every app or the apps that pick it, and apply a change to all of them in one click. An app's own variable of the same name wins. [Shared variables](docs/guides/environment-variables.md#shared-variables)
- **Remembers how to sign in.** Every app has a **Notes** tab with its address, user name, password or key, encrypted: what an app prints at its first start is saved there by itself, next to whatever you write down. [Notes](docs/guides/manage-apps.md#notes)
- **Every container is an app.** The same page, settings and history for an app you deployed, a database you pulled and a container someone started by hand. [Manage apps](docs/guides/manage-apps.md)
- **Proxmox servers too.** Add a Proxmox VE server in Settings and its LXC containers show next to this host's, with their status, address and charts. On Proxmox VE 9.1 or later, apps deploy there too, each in a container of its own at its own LAN address: Git and image apps and most templates, with their own Postgres and Redis, previews, release and scheduled commands, health alerts, image updates and roll back, saved and restored with their data. An app moves with its data from this host to a server, back, or between servers. Logs, a terminal and files work through Gitberth's small agent, and nothing is installed on the server. [Proxmox VE servers](docs/guides/proxmox-servers.md) · [Engines](docs/concepts/engines.md)
- **An audit log of every change.** Who changed what, from where and how it ended, from a setting to a deploy to a sign-in, and Docker changes made outside Gitberth too, in a tamper-evident file that needs no database server. [Audit log](docs/guides/audit-log.md)
- **AI agents run it too.** An MCP server lets Claude Code, Claude Desktop, VS Code or Cursor list your apps, read their logs, deploy, roll back and change settings, and scripts get the same tools over HTTP. Each agent has a token of its own (read only, operate, or admin), and everything it does is in the audit log under its name. [AI agents and the API](docs/guides/ai-agents.md)
- **A command line, like Vercel's.** `gitberth deploy` puts a folder up and prints its address, `gitberth env pull` writes an app's variables into `.env.local`, and `logs -f`, `promote`, `rollback` and `ls` do the rest from a terminal, with an API token. One file for Windows, macOS or Linux, on every release. [The command line](docs/guides/cli.md)
- **Shows a change before it makes it.** Each change to a running app says what changes, what's kept and whether the app restarts, before you confirm it. [How deploys work](docs/concepts/how-deploys-work.md)
- **Keeps images up to date.** Checks registries for newer images, then tells you or updates in a window you choose. An update that fails puts the old container back. [Image updates](docs/guides/updates.md)
- **Makes networking visible.** Ports are reachable from your LAN by default, each one can be LAN, host only or internal, a container can have its own LAN address, and the Network page shows who holds every port. [Networking](docs/guides/networking.md)
- **Public domains** through a Cloudflare Tunnel (see [below](#putting-apps-on-the-internet)), with a www redirect in a click, and **CPU and memory charts** for every container. [Domains](docs/guides/domains.md) · [Health and monitoring](docs/guides/health-and-monitoring.md)
- **Sites: drop a folder, get an address.** Drop a folder on the Sites page and it's at `its-name.example.net` (or a random name, like `3fa9.example.net`) a moment later, or a script uploads it and gets the address back. A folder without an `index.html` shows a list of its files to open or download. Every name under a domain of yours (one, or several) goes to Gitberth through a single catch-all route each, so a new site needs nothing in Cloudflare and there can be thousands. Each upload is a version to roll back to and browse, a site goes by itself at the end of its time to live (24 hours, or 6 without a visit, unless you set otherwise), and any app can have a site name too. [Sites](docs/guides/sites.md)
- **vercel.json keeps working.** Its redirects, rewrites, headers, `cleanUrls`, `trailingSlash` and older `routes` apply as on Vercel: in a static site's own nginx, and on the domains of an app that runs its own server or a Compose app. [Routing rules from vercel.json](docs/guides/deploy-from-github.md#routing-rules-from-verceljson)
- **Projects made for Vercel run unchanged.** Functions in an `api/` folder (Node.js, TypeScript, Python), Vercel KV and Upstash code on the app's Redis, image resizing at `/_vercel/image`, and `ignoreCommand` all work as they do there. [Functions](docs/guides/functions.md) · [KV](docs/guides/databases.md#vercel-kv-and-upstash-code-on-a-redis)
- **Analytics for every app.** Visitors, pages, referrers, countries, errors and response times, counted at Gitberth's own edge: no script in your pages, no cookies, and no visitor's address stored. A jump in errors after a deploy says so, with **Roll back** right there. [Analytics](docs/guides/analytics.md)
- **Uptime checks, a status page and a down page.** Each app is checked from outside the way a visitor reaches it, so a broken tunnel, DNS record or certificate sends a message; a public status page shows 90 days of uptime; and a stopped or held-back app's domain shows a clean "temporarily unavailable" page instead of Cloudflare's error. [Uptime checks, the status page and the down page](docs/guides/uptime-and-status-page.md)
- **More than one person.** Invite people with a one-time link as an Owner, Admin, Developer or Viewer: a Developer deploys and runs apps but leaves Gitberth's own settings alone, a Viewer sees everything but secrets and changes nothing, and every API token is bounded by its person. Sign in with two-step codes, a passkey, or a linked Google or GitHub account. [Users and roles](docs/guides/users.md)
- **Light, dark and in between.** Seven themes, from Dark and Light to Dim, Graphite, High contrast and a network console's look, or a light one by day and a dark one by night as your device is set. [Appearance](docs/reference/gitberth-settings.md#appearance)

## Putting apps on the internet

Gitberth is built for your LAN. When an app should be reachable from the internet, give it a domain through a **Cloudflare Tunnel** instead of forwarding ports on your router. It's the way Gitberth is designed to publish apps, and the safest one for a home connection:

- **No open ports.** cloudflared, running on the host, connects out to Cloudflare. Nothing on your network accepts connections from the internet, and your home IP address isn't in your DNS records.
- **HTTPS without the work.** Cloudflare serves and renews a certificate for every domain.
- **Cloudflare stands in front.** Its DDoS protection, firewall rules and rate limits apply before a request ever reaches your server.
- **Works on any home connection,** including behind carrier-grade NAT and with an IP address that changes, with no dynamic DNS.
- **A sign-in in front of any app** with Cloudflare Access, for things meant only for you, such as admin pages and dashboards.
- **A firewall per app** at Cloudflare: block countries and addresses, let your own through, limit requests per visitor, and turn on Cloudflare's under attack check for one app's domains. [Firewall](docs/guides/firewall.md)
- **Gitberth does the wiring.** Add a domain on an app's page and Gitberth creates the tunnel route and the DNS record. Deploys move the domain to the new version without downtime where they can, and removing the domain cleans both up.

Keep Gitberth's own page on your LAN. It controls Docker on the host, so if you want to reach it from outside, put Cloudflare Access in front of it first. [Domains](docs/guides/domains.md) · [Putting a domain in front of Gitberth](docs/concepts/security.md#putting-a-domain-in-front-of-gitberth)

## Install

On a Proxmox host running PVE 9.1 or later (8.4.16 or later on 8.x), create an **unprivileged** Debian 13 LXC with 4 vCPU, 8 GB RAM, a 64 GB disk and a static IP, then run `pct set <id> --features nesting=1,keyctl=1` on the host. Inside the LXC, as root:

```bash
apt update && apt install -y curl
curl -fsSL https://raw.githubusercontent.com/johnhowelljr/Gitberth/main/install.sh | sh
```

The installer sets up Docker if it's missing, checks that the machine can run containers, starts Gitberth, waits until it answers, and prints its address with the username `admin` and a password it made up. If anything's in the way, it says what and how to fix it. Run it again at any time to update Gitberth; your settings and data stay.

The image, `ghcr.io/johnhowelljr/gitberth`, is ready-made for Intel/AMD and ARM machines. The [installation guide](docs/getting-started/install.md) covers the installer's settings, installing by hand, building from source, and running Gitberth on Podman instead of Docker.

## Documentation

Start with [the documentation's index](docs/README.md), or go straight to:

- [Install Gitberth](docs/getting-started/install.md) and [first steps](docs/getting-started/first-steps.md)
- Add an app: [from GitHub or GitLab](docs/guides/deploy-from-github.md), [a registry image](docs/guides/run-a-registry-image.md), [a local image](docs/guides/use-a-local-image.md), [a pasted docker run or Compose file](docs/guides/paste-docker-run-or-compose.md), [a template](docs/guides/templates.md)
- [Troubleshooting](docs/guides/troubleshooting.md) and the [FAQ](docs/faq.md)

## Development

- `dotnet test tests/Gitberth.Tests` runs the unit tests, and `tests/e2e` holds the end-to-end tests ([how to run them](tests/e2e/README.md)); both run on your own machines. On GitHub, every push and pull request gets a secret scan of the whole history ([gitleaks](https://github.com/gitleaks/gitleaks); the made-up values the tests use are listed in `.gitleaks.toml`): nothing is released while it finds one. A release such as `v1.2.0`, published on GitHub or made by pushing its tag, then builds `ghcr.io/johnhowelljr/gitberth:1.2.0`, `:1.2` and `:latest`; a push to `main` builds `:edge`.
- The engine contract tests check Docker, Podman, a Proxmox test server and Gitberth's agent against the same expectations; they run when you name a real engine ([how](CONTRIBUTING.md#engines-and-their-contract-tests)).
- `tests/samples` holds the smallest project of every kind Gitberth builds; `tests/samples/check-remote.ps1` builds and starts them all on a Docker host.
- `tests/Gitberth.UiTests` drives a running Gitberth in a browser. They're skipped unless `GITBERTH_UI_URL` and `GITBERTH_UI_PASSWORD` are set.
- `tests/regression` runs all of them with coverage in one go and writes a report of the failures and the lines no test covers ([how](tests/regression/README.md)). Each full run's numbers go on the [test stats page](https://github.com/johnhowelljr/Gitberth/blob/stats/STATS.md): tests run, passed and failed, and coverage, run by run.
- `dotnet run --project src/Gitberth` runs Gitberth locally, with data in `src/Gitberth/App_Data`. Deploys also need the docker CLI and git on your PATH.

## License

Gitberth is source-available, not open source. It's licensed under the [PolyForm Noncommercial License 1.0.0](LICENSE.md):

- **Free:** personal use with no commercial purpose, like your own home server, hobby projects or learning. Charities, schools, public research organizations and government can use it free too.
- **Needs a license:** any use by or for a business, a one-person business included, such as running it at work or hosting apps for clients. Write to business@objectstate.com.
- **Forks and modified versions** come under the same terms. They may be used only for the same free purposes, and every copy has to keep the license and its `Required Notice:` lines.

Contributions are welcome; see [CONTRIBUTING.md](CONTRIBUTING.md) for the terms.
