# Configuration

This page covers how Gitberth itself is set up on the host: the environment variables it reads, its volume and port, the files in its data volume, and the names and labels it gives the things it makes in Docker. Most settings live in the UI instead (see [Gitberth's settings](gitberth-settings.md)); these are the few that have to be known before Gitberth starts.

## The compose file

The `docker-compose.yml` from the install looks like this:

```yaml
name: gitberth  # fixes the data volume's name (gitberth_gitberth-data), whatever the folder is called
services:
  gitberth:
    image: ${GITBERTH_IMAGE:-ghcr.io/johnhowelljr/gitberth:latest}
    container_name: gitberth
    restart: unless-stopped
    ports:
      - "${GITBERTH_PORT:-8080}:8080"
    security_opt:
      - label=disable  # on SELinux hosts (Fedora, RHEL), so Gitberth may use the Docker socket; nothing elsewhere
    environment:
      GITBERTH_ADMIN_PASSWORD: ${GITBERTH_ADMIN_PASSWORD:-}  # used on first start only; change it in the UI later
      GITBERTH_PUBLIC_HOST: ${GITBERTH_PUBLIC_HOST:-}        # this machine's LAN address, used for app links
      TZ: ${TZ:-UTC}
    volumes:
      - /var/run/docker.sock:/var/run/docker.sock
      - gitberth-data:/data

volumes:
  gitberth-data:
```

Its variables come from the `.env` file next to it, which the installer writes:

```bash
GITBERTH_ADMIN_PASSWORD='kX4pQ7vRt2LmN9sWb3Ye'
GITBERTH_PUBLIC_HOST='192.168.50.10'
TZ='UTC'
GITBERTH_PORT='8090'
```

`GITBERTH_PORT` (the port Gitberth's page is on, 8080 if it's not set) and `GITBERTH_IMAGE` (the image it runs, the newest release if it's not set) are only in `.env` when they're changed.

After you change `.env` or `docker-compose.yml`, run `docker compose up -d` in `/opt/gitberth` to recreate Gitberth with the change, or run the installer again, which checks the change first. Your apps keep running.

## Environment variables

| Variable | What it does | Default |
|---|---|---|
| `GITBERTH_ADMIN_PASSWORD` | The admin password, read on the first start only, when no password is saved yet. Later, change it in **Settings › Admin password**; changing this variable does nothing. | Empty: Gitberth makes a 20-character password and writes it to `initial-admin-password` in its data folder, readable by its owner alone (`docker exec gitberth cat /data/initial-admin-password`), never to its log. The file goes once you change the password. |
| `GITBERTH_PUBLIC_HOST` | The LAN address of this host, used for every LAN address and connection string Gitberth shows. An IP or a name your PC resolves. **LAN address of this host** in **Settings › Network** wins over it when set. | Empty: the address detected on the host's default route, else the address your browser used. |
| `TZ` | Gitberth's time zone: every time its pages show, its log, and the window for automatic updates. A name like `UTC` or `America/New_York`. | `UTC` (from the compose file) |
| `GITBERTH_DATA` | The folder Gitberth keeps its data in. The image sets it to `/data`, where the volume is mounted. | `/data` in a container; `App_Data` next to Gitberth when it runs outside one |
| `GITBERTH_NETWORK` | The name of the shared Docker network every app is on, which Gitberth creates if it's missing. | `gitberth` |
| `DOCKER_HOST` | The Docker engine's address (or Podman's, which answers Docker's API), read the way the docker CLI reads it. `unix://` addresses and plain `tcp://host:port` addresses (without TLS) work. | `unix:///var/run/docker.sock` |
| `GITBERTH_DOCKER` | The docker CLI Gitberth runs. The image includes one. | `docker` |
| `GITBERTH_GIT` | The git Gitberth runs. The image includes one. | `git` |
| `ASPNETCORE_HTTP_PORTS` | The port Gitberth listens on inside its container. The image sets it. | `8080` |
| `DOTNET_RUNNING_IN_CONTAINER` | Set by the .NET base image. Gitberth reads it to know it runs in a container: it then keeps its data in `/data`, finds its own container, and can run its helper containers. | `true` in the image |
| `GITBERTH_UPTIME_CONNECT_TO` | A diagnostic setting: `host[:port]` (443 when there's no port). Every [uptime check](../guides/uptime-and-status-page.md) over HTTPS connects there instead of where the domain's DNS leads, keeping the domain as the request's host and TLS server name. Gitberth's test rig uses it to stand in for Cloudflare's edge; leave it unset. | Unset |
| `GITBERTH_UPDATE_IMAGE` | A diagnostic setting: the image that counts as Gitberth's published one when it [updates itself](../guides/updating-gitberth.md#update-from-gitberth). Gitberth's test rig sets it to its own builds; leave it unset. | `ghcr.io/johnhowelljr/gitberth` |

Only the first three, plus `GITBERTH_PORT` and `GITBERTH_IMAGE` (which the compose file reads, not Gitberth), belong in `.env` for a normal install. To change one of the others, add it under `environment:` in `docker-compose.yml`.

A `GITBERTH_*` variable or `DOCKER_HOST` that's set but empty counts as unset, so it gets its default: an empty `GITBERTH_DATA` still means `/data` in a container.

Gitberth is an ASP.NET Core app, so the framework's own variables work too, such as `Logging__LogLevel__Default=Debug` for a more detailed log.

## Port

Gitberth listens on port 8080 inside its container, published on port 8080 of the host. To open it on another host port, change the left side of the `ports:` line and run `docker compose up -d`:

```yaml
    ports:
      - "8081:8080"
```

Gitberth's own container isn't recreated from its page: its **Network** tab shows its ports as they are and says they're set in its Compose file.

## Volumes

| Mount | What it's for |
|---|---|
| `/var/run/docker.sock` | The host's Docker engine. Gitberth builds, runs and watches containers through it. Without it, Gitberth can't see Docker. See [Security](../concepts/security.md#the-docker-socket). |
| `gitberth-data` at `/data` | Everything Gitberth knows. Docker names the volume `gitberth_gitberth-data`, because the compose project is called `gitberth`. |

## The data volume

| File or folder | What it holds |
|---|---|
| `gitberth.db` | Gitberth's SQLite database: settings, apps, ports, networks, domains, deploy history, activity, update checks, the Proxmox servers in **Settings › Engines**, and every secret, encrypted. While Gitberth runs, `gitberth.db-wal` and `gitberth.db-shm` sit next to it. |
| `keys/` | The keys Gitberth encrypts secrets with (ASP.NET Core Data Protection). They also sign the sign-in cookie. |
| `logs/deploy-<number>.log` | Each deploy's log. `logs/deploy-<number>.Dockerfile` is the Dockerfile it built with, and `logs/deploy-<number>.railpack.json` the plan a [Railpack build](railpack.md) used. They go when the app is deleted. |
| `stats.db` | The Health page's readings and Docker's events for the last few hours, so the charts carry on after a restart. Nothing in it is needed to run. |
| `uptime.db` | The [uptime checks'](../guides/uptime-and-status-page.md) history: every check for 7 days, an hourly summary and the incidents for 400 days, and what each domain's certificate said. The status page and the Uptime cards read it. |
| `audit.db` | The [audit log](../guides/audit-log.md): every change, who made it and how it ended, each entry hashed with the one before it. While Gitberth runs, `audit.db-wal` and `audit.db-shm` sit next to it. |
| `analytics.db` | The [analytics](../guides/analytics.md)' counts: the apps' and sites' requests, page views and visitors, each day's top lists, and how each deploy's first minutes went. No visitor's address is kept. |
| `logs.db` | The apps' kept [logs](../guides/logs.md): every container's output, 14 days and 2 GB at most by default. |
| `compose/<app>/` | A [Compose app](../guides/compose-apps.md)'s releases (the file each deploy ran, and its `.env`), the last three and the one that runs, and the folders its services write to. Only Gitberth can open them: they hold the app's variables. |
| `sites/<id>/<sha>.tar` | The [sites](../guides/sites.md)' files: the newest five versions of each site, and the one it serves. The edge's own copy is made again from them. |
| `work/` | Clones and build folders while a deploy runs. Emptied when Gitberth starts. |

Gitberth upgrades its database when a new version starts. See [Back up and restore](../guides/backups-and-restore.md) for what to copy.

## What Gitberth makes in Docker

| Kind | Name | What it is |
|---|---|---|
| Network | `gitberth` (or `GITBERTH_NETWORK`) | The shared network every app is on, where containers reach apps by name. Gitberth's own container joins it at start. |
| Network | `gitberth-lan` | Only while own LAN addresses are on: an ipvlan network on the host's interface. |
| Container | `gb-<app>` | A Git app's container, like `gb-website`, and any other app Gitberth creates. A [preview](../guides/previews.md)'s is `gb-<app>-pr-<n>` or `gb-<app>-<branch>`. |
| Container | `gb-<app>_<service>` | A [Compose app](../guides/compose-apps.md)'s services, in the Compose project `gb-<app>`. |
| Container | `<app's container>_redis` | An app's own Redis, like `gb-website_redis`, with its data in the volume `gb-website_redis-data`. See [Databases](../guides/databases.md). |
| Container | `postgres` | A Postgres server set up from **Settings › Databases** (or `postgres-2` when that name is taken). |
| Container | `gb-<app>_next`, `gb-<app>_prev` | A deploy's temporary containers: the new version starting next to the old one, and the old one moved aside. Gitberth removes them when the deploy is done. |
| Container | `<name>_new_<id>`, `<name>_old_<id>` | The new and old container while Gitberth recreates a container for a change or an update. |
| Container | Labelled `gitberth.helper` | Short-lived helpers that read the host's network and test LAN addresses. They run Gitberth's own image, read-only, with no capabilities and 32 MiB of memory. Railpack plans a build in one too, `gitberth-helper-railpack-<id>`. |
| Container | `gitberth-helper-stats-<id>` | The stats helper, which reads every container's counters from the host's cgroup files for [Health](../guides/health-and-monitoring.md#where-the-readings-come-from). It stays up, and Gitberth starts a new one every hour. |
| Container | `gitberth-edge` | Gitberth's edge (nginx), for vercel.json's rules on domains, www redirects and the [sites](../guides/sites.md): published on `127.0.0.1` only, for cloudflared. Made when something needs it, removed when nothing does. |
| Container | `gitberth-images`, `gitberth-imgproxy` | [Image resizing at /_vercel/image](../guides/deploy-from-github.md#image-resizing-at-_vercelimage): Gitberth's image front (its own image) and imgproxy, on `gitberth`, nothing published. Made with the deploy of an app whose `vercel.json` has `images`, removed when no app needs them. |
| Volume | `gitberth-sites` | The edge's copy of the sites' files, the version each one serves, and `.visits`, a file a site where the edge notes its visits (for the [time to live](../guides/sites.md#time-to-live)). Gitberth makes it again from `/data/sites` when it's missing. |
| Container | `gitberth-buildkit` | The BuildKit container [Railpack builds](railpack.md#which-builder-runs-it) run in: privileged, on `gitberth`, started when a build needs it and stopped when idle. |
| Image | `gitberth/<app>:<commit>` | A Git app's image, tagged with the first 7 characters of its commit. The last 3 good ones are kept for rollbacks. |
| Volume | `gb-<app>-<name>` | A Git app's named volume: a volume called `data` on `website` is `gb-website-data`. |
| Volume | `gitberth-buildkit` | gitberth-buildkit's cache. **Clear build cache** removes it, and so does the daily cleanup once no app uses Railpack. |
| Image | `gitberth-server/<app>:<deploy>` | An app on a Proxmox server's image with Gitberth's agent added, tagged only while a deploy saves it to ship it. |

### Labels

Gitberth labels the containers and images it makes. Don't remove these labels: Gitberth uses them to recognize its own.

| Label | On | Meaning |
|---|---|---|
| `gitberth.managed` | Containers, networks | Made by Gitberth. |
| `gitberth.app` | Containers, images | The app it belongs to. |
| `gitberth.source` | Containers | How the app came to Gitberth: `registry`, `local`, `manual`, or `git`. |
| `gitberth.deployment`, `gitberth.trigger` | Containers | The deploy that started it, and what started that deploy. The Health page's marks come from these. |
| `gitberth.bridge` | Containers | A deploy's temporary container. |
| `gitberth.service` | Containers | A Compose app's service. |
| `gitberth.database` | Containers | An app's own database, such as its Redis. |
| `gitberth.helper` | Containers, networks | A helper, or a network a test made for a moment. |
| `gitberth.commit` | Images | The commit a Git app's image was built from. |
| `gitberth.port`, `gitberth.crons` and other `gitberth.*` labels | Images | What a build found out: the web port, the scheduled jobs from `vercel.json`, what Vercel's variables need, the other sites a static site's rewrites proxy to (`gitberth.proxies`), and whether its `vercel.json` has `images` (`gitberth.images`, which keeps the image resizing helpers up while a container of it is here). A rollback to that image uses them. |
| `gitberth.builder`, `gitberth.railpack`, `gitberth.railpack.packages` | Images | An image [Railpack](railpack.md) built: `railpack`, the Railpack version, and the tools' versions it was built with, which the next deploy keeps. |

## What Gitberth makes on a Proxmox server

For each app it deploys to a [Proxmox VE server](../guides/proxmox-servers.md), on the server's node, in its container
numbers:

| Kind | Name | What it is |
|---|---|---|
| Container | `gb-<app>` | The app's container, which runs and starts when the server does. Unprivileged, tagged `gitberth`, with Gitberth's agent as its first process. |
| Container | `gb-<app>--next` | A deploy's new container, until it takes over. |
| Container | `gb-<app>--prev` | The one before, kept stopped to go back to when a deploy fails. |
| Container | `gb-<app>--old` | The one before that, while the deploy that replaces it isn't over. |
| Container | `gb-<app>--postgres`, `gb-<app>--redis` | The app's own Postgres or Redis (**Settings › Databases**), from `postgres:18` or `redis:8-alpine` with the agent, at its own address, its data in a volume of its own. It starts when the server does, and goes, with its data, when the database is removed or the app deleted. Its notes carry the app's labels and `gitberth.database` (`postgres`, `redis`). Its template goes once it's made. |
| Template | `gitberth-<app>-<install>-<image>.tar` | The app's image with the agent, on the template storage: the start of this Gitberth's install ID, and of the image's ID. Templates no container uses go after each deploy, and the daily disk clean-up deletes this Gitberth's that no app of it keeps (a deleted app's, say). |
| Disk | The container's own disk and its volumes (`mp0`, `mp1`…) | On the disk storage. A volume is 8 GiB when it's made, and moves to each new container. |

Each container's notes in Proxmox say what it is, then hold a fenced `gitberth` block of JSON: the image it was made
from, the ports its app listens on, and its labels: `gitberth.managed`, `gitberth.install` (this Gitberth's install ID),
`gitberth.app` (the app's ID), `gitberth.slug`, `gitberth.deployment` and `gitberth.trigger` (the deploy that made it,
and what started that deploy) and `gitberth.template`, with the app's own labels. Don't change them: Gitberth changes a
container only when its number is in the server's range and its notes carry this install's ID and the app's.

## Related

- [Install](../getting-started/install.md)
- [Gitberth's settings](gitberth-settings.md)
- [Back up and restore](../guides/backups-and-restore.md)
- [Updating Gitberth](../guides/updating-gitberth.md)
