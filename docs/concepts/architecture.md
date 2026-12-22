# Architecture

Gitberth is one container that runs next to the apps it manages, on the same Docker (or Podman) host. It has no database server, queue or reverse proxy of its own: it keeps its data in SQLite files in one volume, and does everything else through the host's engine, and through the API of any Proxmox VE server you add. This page shows the pieces and how they connect.

## The pieces

```mermaid
%%{init: {"flowchart": {"nodeSpacing": 24}}}%%
flowchart TB
    browser["Your browser"] -->|"HTTP, port 8080"| gitberth["Gitberth container"]
    agents["AI agents<br/>and scripts"] -->|"/mcp and /api/v1,<br/>with a token"| gitberth
    gitberth --- data[("gitberth-data<br/>volume")]
    gitberth -->|"Docker socket"| engine["Docker or<br/>Podman on<br/>the host"]
    gitberth -->|"Proxmox API"| pve["Proxmox VE<br/>servers"]
    gitberth -->|"git and APIs"| outside["GitHub or<br/>GitLab, and<br/>Cloudflare's<br/>API"]
    gitberth -->|"notifications"| notify["Email,<br/>Discord,<br/>Slack, ntfy,<br/>webhooks"]
    engine --> apps["App and<br/>helper<br/>containers"]
    engine -->|"pulls"| registries["Image<br/>registries"]
    pve --> lxc["LXC containers,<br/>Gitberth's agent<br/>in each app's"]
```

Visitors on your domains and devices on your LAN reach the apps without going through Gitberth. The tunnel brings
Gitberth only webhooks, and visits to its status page and down page. The apps' domains and the sites go through
Gitberth's edge, an nginx container of its own, which counts their visits; an app taken off the edge gets its domains
straight from the tunnel:

```mermaid
%%{init: {"flowchart": {"nodeSpacing": 24}}}%%
flowchart TB
    visitors["Visitors on<br/>your domains"] --> cfedge["Cloudflare"]
    cloudflared["cloudflared<br/>container"] -->|"tunnel"| cfedge
    cloudflared -->|"an app off the edge:<br/>host port, name,<br/>or own LAN address"| apps["Apps: containers<br/>here, or on a<br/>Proxmox server"]
    cloudflared -->|"apps' domains<br/>and sites"| edge["Gitberth's edge<br/>(gitberth-edge)"]
    edge -->|"an app's domain<br/>or site name"| apps
    cloudflared -->|"webhooks,<br/>status page,<br/>down page"| gitberth["Gitberth<br/>container"]
    lan["Devices on<br/>your LAN"] -->|"host address<br/>and port, or own<br/>LAN address"| apps
```

- **Gitberth container.** An ASP.NET Core app with a Blazor Server UI. The page in your browser keeps a live connection to it, so pages update as things change. It signs you in with a cookie and runs its background work in the same process. AI agents and scripts reach the same app at `/mcp` and `/api/v1`, with tokens of their own (see [AI agents and the API](../guides/ai-agents.md)).
- **The `gitberth-data` volume.** `gitberth.db` (settings, apps, history and encrypted secrets), the encryption keys, deploy logs, `stats.db` for the Health charts, `uptime.db` for uptime checks, `audit.db` for the audit log, `analytics.db` for the analytics' counts, `logs.db` for the apps' kept logs, Compose apps' releases, and the sites' files. See [Configuration](../reference/configuration.md#the-data-volume).
- **Docker Engine** (or Podman, which answers Docker's API on its own socket: see [Engines](engines.md#podman)). Gitberth reaches it through the mounted socket, two ways: the docker CLI (with BuildKit through buildx, and the Compose plugin) for builds, Compose apps and starting a Git app's containers, and the Engine API for everything it reads (containers, images, networks, stats, events) and for pulls, registry sign-ins and recreating containers.
- **gitberth-buildkit.** A BuildKit container of Gitberth's own, where [Railpack builds](../reference/railpack.md#which-builder-runs-it) run. Gitberth starts it when a Railpack build needs it, reaches it through buildx and `docker exec`, and stops it when no build has used it for 10 minutes. Its cache is in the `gitberth-buildkit` volume.
- **GitHub and GitLab.** `git ls-remote` to watch branches, a shallow `git clone` to build, and their APIs to check the token, read and write a repo's variables, list pull or merge requests for previews, and report deploys on commits.
- **Image registries.** Docker pulls images and Gitberth asks registries for the newest digest of a tag, through the engine, with the sign-ins saved in **Settings › Registries**. For a new app whose image isn't on the host yet, Gitberth reads the image's manifest and configuration straight from its registry, without pulling it, so **New app** can show its ports, volumes and health check.
- **Cloudflare.** Only when domains are on: Gitberth edits the tunnel's routes and the DNS records through Cloudflare's API. cloudflared, a container on the host, carries the visitors; Gitberth isn't in their path.
- **Gitberth's edge, `gitberth-edge`.** An nginx container Gitberth makes when something needs it, and removes when nothing does: the apps' domains (it counts their [visits](../guides/analytics.md), and applies their `vercel.json` routing rules and `www` redirects), and the [sites](../guides/sites.md). It's published on `127.0.0.1` only, for cloudflared. It passes an app's visitors on to the app, and serves the sites' files from a copy of its own in the `gitberth-sites` volume, where it also notes when each site was last visited. See [Domains](../guides/domains.md).
- **Image resizing, `gitberth-images` and `gitberth-imgproxy`.** Made when an app's `vercel.json` has `images`, removed when none does: the first (Gitberth's own image) answers `/_vercel/image` for the sites' nginx and the edge, checks each request and keeps the answers; imgproxy resizes the images it hands over, and fetches nothing else. Neither is published on the host. See [Image resizing at /_vercel/image](../guides/deploy-from-github.md#image-resizing-at-_vercelimage).
- **Helper containers.** Short-lived containers on Gitberth's own image that read the host's network: which ports are listening, the default route and the host's addresses, and whether addresses on the LAN answer. They run read-only, with no capabilities and 32 MiB of memory. Railpack plans a build in one too, read-only and with no capabilities, on Gitberth's network. One stays up: the stats helper, `gitberth-helper-stats-<id>`, which reads every container's CPU, memory and network from the host's cgroup files every 5 seconds for the stats collector, so those readings cost Docker no calls. It sees the host's processes and cgroups, read-only, and nothing else: no network, no capabilities, no log, 32 MiB of memory. It ends by itself after an hour, and Gitberth starts the next.
- **App containers.** Every container on the host is an app, whoever started it. Those Gitberth makes are on the shared `gitberth` network, where they reach each other by name.
- **Proxmox VE servers.** Only when you add one in **Settings › Engines**. Gitberth reads its guests through Proxmox's API (HTTPS, with the certificate you confirmed pinned, and an API token), every LXC container on it is an app, and Gitberth can deploy apps there: each in an LXC container of its own, made from the app's image with Gitberth's agent added, at its own address on your LAN. Builds stay on this host. See [Engines](engines.md) and [Proxmox VE servers](../guides/proxmox-servers.md).
- **Gitberth's agent.** The first process of every container Gitberth deploys to a server. It starts the app, keeps its output, runs its health check, and answers Gitberth's calls for its logs, terminal and files on port 7781, with the app's own key. See [Gitberth's agent](engines.md#gitberths-agent).

## Background work

Besides answering the UI, Gitberth runs these in its own process:

| Task | What it does |
|---|---|
| Repo watcher | Runs one `git ls-remote` per repo, every 30 seconds by default (or at once when a webhook from GitHub or GitLab says something changed; a repo whose webhook works only every 10 minutes, in case a delivery was lost), and queues a deploy when a branch moves. Retries a failed build a bounded number of times. Makes, deploys and removes [previews](../guides/previews.md) as pull requests and branches come and go. |
| Webhook keeper | Adds Gitberth's webhook to each GitHub repo and GitLab project it deploys while instant deploys are on, and moves it when the host name changes. Every 10 minutes it looks at each one: one deleted or turned off is added again, and the repo watcher hears which ones work. |
| Uptime monitor | Checks every app from outside every minute by default, keeps the history in `uptime.db`, and says when an app goes down and comes back. |
| Down watcher | Sends a domain to the down page while its app can't be served, and back to the app once it runs. |
| Notifier | Sends [notifications](../guides/notifications.md) of failed deploys, crashes, failing health checks, apps going down or brought back, certificates and tokens about to expire, and Docker's disk getting full. |
| Audit log | Writes every entry to `audit.db` in order, records Docker changes made outside Gitberth, and removes entries older than you keep, once a day. |
| Deploy queue | Runs one deploy at a time per app; a newer request replaces one that's still waiting. One image build runs at a time across all apps. |
| Update watcher | Checks images for a newer digest, every 6 hours by default (apps set to **When I ask** are left out), and runs automatic updates in their window. |
| Domain removal retry | Every 15 minutes, while domains are on, tries again to take out of Cloudflare the routes and DNS records of domains whose removal failed, and, when Cloudflare couldn't take the change or Cloudflare Access failed for a moment, to finish protecting a domain, taking its protection off, or removing a removed domain's Access application. An Access application Cloudflare refused to remove is tried once more after **Check again** in Settings › Domains › Protection finds Access working. |
| Site keeper | Every minute, reads the [sites](../guides/sites.md)' visits from the edge and deletes the sites of files past their [time to live](../guides/sites.md#time-to-live). Every 10 minutes, and whenever the edge is made again, checks the edge's copy of the sites' files and puts back whatever is missing. |
| Stats collector | Reads every running container's CPU, memory and network every 5 seconds, from the host's cgroup files through the stats helper (through Docker's stats API, a call per container, where the helper can't read them), and keeps 6 hours. A Proxmox server's containers are read through its API, in one list. |
| Event watcher | Follows Docker's events (starts, stops, crashes, health changes) for the Health charts and each app's **Activity**. While it follows them, the pages and the background tasks share one list of containers, which Gitberth reads again only after a change (an event, or a change Gitberth made itself) or once it's a minute old, so open pages and an idle Gitberth cost Docker almost no calls. Proxmox has no event stream: each server's list of containers is read every few seconds instead, and its changes are told the same way. |
| Network keeper | Joins containers again to the networks Gitberth keeps them on when something else recreates them. |
| App sync | Notices when a container is recreated outside Gitberth, and reads its settings again. |
| Job and restart schedulers | Run Git apps' scheduled jobs from `vercel.json`, and scheduled restarts of any container. |
| Startup tasks | After a restart: mark interrupted deploys as failed, finish or undo container changes that were cut short, start apps whose containers are missing, and remove leftover temporary containers. |
| Keep-running check | Every 30 seconds starts again an app that's meant to run but crashed with no restart policy left, stopped when Docker restarted, or lost its container: up to 4 times in a row, then it says so and tries again only every 6 hours. Leaves alone an app someone stopped. |
| Disk cleanup | Once a day removes build cache no build used for a week (and more when the disk is low), untagged images of old builds and leftover images of deleted apps, and says when Docker's disk is getting full. |
| Token checks | Every 6 hours checks the GitHub, GitLab and Cloudflare tokens with their services, and any of them or a registry sign-in at once when its service refuses it; says 3 weeks, a week and a day before one of those tokens expires (a week and a day before an API token in use does), once it has, and when one is refused. |

## How an app is reached

- **From your LAN:** at the host's address and a host port, through Docker's own port bindings, or at the container's own LAN address on `gitberth-lan`. See [Networking](../guides/networking.md).
- **From other containers:** by name on a shared Docker network, like `postgres:5432`.
- **From the internet:** through Cloudflare and cloudflared, to the app's web port. See [Domains](../guides/domains.md).
- **On a Proxmox server:** at the container's own LAN address, which the server's LAN hands out, on any port it listens on; its domains route there too. See [Proxmox VE servers](../guides/proxmox-servers.md#its-address).

Gitberth itself is never in the path of an app's traffic, so apps keep answering while Gitberth restarts or updates.

## What Gitberth isn't

- **Not a cluster manager.** One Gitberth manages the one Docker (or Podman) host it runs on, and the Proxmox VE servers you add. It doesn't spread apps over hosts, or move them between them.
- **Not a reverse proxy.** It doesn't terminate TLS itself; domains get HTTPS from Cloudflare.
- **Not in charge of someone else's Compose project.** It shows and manages Compose containers it didn't deploy, but gives a change that needs a recreate as lines for the Compose file, rather than fighting Compose. A [Compose app](../guides/compose-apps.md) it deploys itself is its own to change.

## Related

- [How deploys and changes work](how-deploys-work.md)
- [Engines](engines.md)
- [Security](security.md)
- [Configuration](../reference/configuration.md)
