# Engines

An engine is where containers run. Gitberth always has one: **this host's engine**, the Docker (or Podman) it runs on
itself. It can also have **Proxmox VE servers**, added in **Settings › Engines**, whose LXC containers show in **Apps** and
where Gitberth can deploy apps too.

Gitberth talks to every engine the same way, in Docker's terms: containers, images, volumes, logs, stats and events. Each
engine says what it can do, and Gitberth goes by that, never by which engine it is: a page leaves out, turns off or
explains what an engine can't do, and a deploy that would need it is refused before anything is built.

```mermaid
flowchart TB
    gitberth["Gitberth"] -->|"socket"| home["This host's engine:<br/>Docker or Podman"]
    gitberth -->|"Proxmox's API,<br/>port 8006"| pve["Proxmox VE<br/>servers"]
    gitberth -->|"port 7781,<br/>with the app's key"| agent["Gitberth's agent, in each<br/>app container it deploys there"]
    home --> apps["Its apps, builds<br/>and helpers"]
    pve --> lxc["LXC containers:<br/>Gitberth's apps and<br/>the server's own"]
```

## This host's engine

The engine Gitberth itself runs on, through the socket mounted into its container. Gitberth finds out by itself whether
it's Docker or Podman, from the engine's own answer, and **Settings › Engines** shows it first, read-only: **This host**,
with **Docker** or **Podman** and its version, **where Gitberth itself runs and builds**.

Every build runs here, for the apps on a server too, and so do Gitberth's own containers and helpers: the stats helper,
gitberth-buildkit for Railpack, and the edge for `vercel.json`'s rules. Existing apps, and every new app that isn't given
a server, run here.

## Proxmox VE servers

A server added in **Settings › Engines** is reached through Proxmox's API with an API token, over HTTPS that trusts only
the certificate you confirmed when you added it. Every LXC container on it is an app in Gitberth, with its status, address
and stats, and **Start**, **Stop** and **Restart**. On Proxmox VE 9.1 or later, Gitberth deploys apps there too, each in a
container of its own made from the app's image, with Gitberth's agent inside for its logs, terminal, files and health
check. See [Proxmox VE servers](../guides/proxmox-servers.md).

A call to the server's API that couldn't make its connection (none taken within 10 seconds, or the connection refused)
is asked once more, on a new connection, within the same time limit. That holds for changes too: such a request never
left Gitberth, since a request is only sent on a connection that's made. A call that broke after its connection was made
isn't asked again.

## What each engine can do

| | This host (Docker or Podman) | Gitberth's apps on a server | The server's other containers |
|---|---|---|---|
| Build images | Yes | Built on this host, then shipped | No |
| Compose apps | Yes | Not yet | No |
| Templates | Yes | With one service | No |
| Previews | Yes | Yes: each a container of its own on the same server | No |
| Deploy, and change settings | Yes | Yes: a deploy replaces its container | No: their settings are Proxmox's |
| Start, stop, restart | Yes | Yes | Only when you click |
| Where it's reached | Host ports on this host's address, names on the `gitberth` network, or an [own LAN address](../guides/networking.md#give-a-container-its-own-lan-address) | Its own LAN address, from your DHCP | Its own LAN address |
| Logs, terminal, files | Yes | Through Gitberth's agent | No |
| Health checks | Yes | Through Gitberth's agent, shown in **Apps** from a look every 30 seconds | No |
| Restarts of unhealthy apps | Yes | Yes, through the server, as **Restart** does | No |
| Health alerts | Yes | Yes, from the server's readings, against its own CPUs and memory or the server's | No |
| Image updates | Yes | Yes: an update is a deploy there, against what its last deploy shipped | No |
| Disk clean-up | This host's build cache and images | Each deploy's old templates, and daily, this Gitberth's templates no app keeps | No: Gitberth never removes them |
| CPU, memory and network charts | Yes | Yes, read through the server | Yes, read through the server |
| A CPU or memory change | Live | At its next deploy | No |
| Domains | Yes | Yes, to its own address | No |
| Keep running | Yes | Yes | No |
| Release commands | Yes, in a one-off container while the old version serves | Yes, in its new container before its app starts: the app is down meanwhile | No |
| Scheduled commands, jobs from `vercel.json` | Yes | Yes: commands in its running container, through Gitberth's agent; jobs at its own address | No |
| Config files | Yes, mounted read-only | Yes, in the image each deploy ships: a change waits for the next deploy | No |
| Images from a registry Gitberth signs in to | Yes | Yes, pulled on this host with the saved sign-in | No |
| Scheduled restarts | Yes | Yes, as **Restart** does | No |
| Save and restore | Yes | Yes: its volumes' files and its own databases, read and put back through Gitberth's agent; it comes back on its server, or on this host when that server isn't here (or it's picked so) | No |
| Move an app, its data with it | To a server | Back to this host, or to another server | No: only apps Gitberth made move |

[What doesn't reach a server yet](../guides/proxmox-servers.md#what-doesnt-reach-a-server-yet) has the whole list.

### How the pages show it

- **New app** shows **Runs on** once there's a server. A server that can't take this app (a Compose app, a template with
  more than one service, a network mode of its own, a Proxmox VE older than 9.1) is shown off, with one sentence why.
- **An app's page** has only the tabs its engine gives it. A container on a server that Gitberth didn't make has its
  **Overview**, and a line that says **Logs**, **Terminal** and **Files** come with Gitberth's agent; its row in **Apps**
  has no **Logs**, **Settings** or **Network**.
- **An app on a server** has every tab, **Previews** too. Its **Network** tab shows its own address and its ports, with no
  host ports or networks. Its **Settings** tab leaves out what a server can't carry, says how what's there applies (at
  its next deploy), and turns off **Apply** for a change the next deploy would refuse.
- **The dashboard** counts every app **Apps** lists, a server's containers too, while its memory is this host's apps' only;
  a server that can't be read is one banner there, as in **Apps**.
- **Before a deploy**, a banner on the app's page and the **Deploy** button's warning say what its server can't run yet,
  so a deploy is never refused for something a form let through. The API and the agents' tools refuse the same things,
  with the same sentences.

## Podman

Gitberth runs on rootful Podman, which serves Docker's API on its own socket: Gitberth's container gets that socket where
it would get Docker's. How to set it up is in [Install Gitberth](../getting-started/install.md#on-podman-instead-of-docker).

Gitberth works there as it does on Docker, with these differences:

- **Builds.** Podman has no BuildKit of its own, so a Dockerfile build runs in a BuildKit container that buildx makes on
  Podman (`buildx_buildkit_default`), and Gitberth loads each image it builds into Podman. Before a build, that container
  joins the `gitberth` network, so the build reaches the other containers there by name, as on Docker. A Dockerfile that
  starts `FROM` an image that's only on this host (in no registry) gets this host's copy of it, and the deploy log says
  so. That works whether Docker's CLI named the image or Podman did (`podman build -t base:1` names it
  `localhost/base:1`). Railpack's builds run in gitberth-buildkit, as on Docker, and their last step on Podman's own
  builder.
- **buildx's builder** is Gitberth's own, like its helpers: it isn't in **Apps** or in a save, and **Settings › Disk**
  shows its build cache (**Image builds**), cleans it up with the rest and clears it with **Clear build cache**. The next
  build makes it again.
- **After a reboot**, Podman has no daemon to start Gitberth again: the machine's services do, and the installer turns
  them on ([how](../getting-started/install.md#on-podman-instead-of-docker)). Gitberth then starts the apps itself.
- **Gitberth's edge** looks the apps up at the `gitberth` network's own DNS (at the network's gateway), where Docker has
  its DNS at `127.0.0.11` in every container.
- **Compose apps** run with Gitberth's own `docker compose`, against Podman's socket.
- **Image names** show as Docker writes them (`redis:8`), though Podman keeps them in full (`docker.io/library/redis:8`).
- **A volume's files**, in a save, a restore or a move: Podman's copy calls give every file to the container's own user,
  and write what goes through a volume of a container that isn't running beside the volume. So Gitberth copies a volume's
  or a host folder's files with `tar` in a helper of its own image, started for the copy and removed after it, as root and
  with owners by number. The backup is the same as Docker's, and restores on either.
- **An image's own health check** (`HEALTHCHECK`): Podman keeps it only for an image in Docker's format, so Gitberth
  loads what it builds there in Docker's format, and reads the check from Podman's own API (its Docker API's details of
  an image leave it out). An app Gitberth builds runs its image's check on this host and on a
  [Proxmox server](../guides/proxmox-servers.md), as on Docker.

What doesn't work the same yet:

- A static site's own rewrite to another site (a `vercel.json` rewrite to another site's address, served by the site's
  own nginx rather than the edge) looks the other site up at `127.0.0.11`, which Podman doesn't answer.
- An image Podman keeps in the OCI format, as it keeps many pulled from a registry, has no health check there: Podman
  doesn't run its `HEALTHCHECK` or say it, so the app doesn't run it on a server either. Give such an app a health check
  in its **Settings**.
- Rootless Podman isn't supported yet.

## Gitberth's agent

Gitberth adds its agent to every image it ships to a Proxmox server, and it runs in each container Gitberth makes there
for an app. This is what it is, what it does, and what it doesn't.

**What it is.** One static program (`src/Gitberth.Agent` in the repo), with nothing it loads at run time, so it runs on
any Linux image, musl's or glibc's. It's for Intel/AMD (linux/amd64), the platform a server runs Gitberth's images on.
It comes in Gitberth's own image (both published images, Intel/AMD and ARM, carry it; one built on a machine that isn't
Intel/AMD doesn't, and then Gitberth says up front that servers can't run its apps), and a deploy adds it to the app's
image in one layer: the program and a `run.json` in `/.gitberth/`, with the agent as the image's entrypoint. Proxmox
shows the agent as the container's command; Gitberth's **Container** card shows the app's own, the one `run.json`
starts. Nothing is installed on the server itself.

**Where it runs.** As the container's first process, as root inside the container (the containers are unprivileged).
It starts the app from `run.json`: the image's own command, folder and user, with the app's own settings over them, as
`docker run` would. For a deploy that runs the app's release command, it first runs that (from `run.json` too, once for
that deploy, which it notes in `/.gitberth/release-done`), keeps what it prints and how it ends for the deploy, and starts
the app only once it has worked. One that fails leaves the app unstarted: the agent answers for 2 minutes, long enough for
the deploy to read how it ended and put the old container back, then ends, so a container no deploy follows shows as
stopped. A restore's new container is held: the agent answers while nothing of the app runs, until Gitberth has put
the app's data back through it and says so (`/gitberth/start`, noted in `/.gitberth/hold-done`), so the app never starts
on an empty volume; later starts don't wait. It passes stop signals on (a clean shutdown of the container reaches the app
as the image's own stop signal), reaps every process that ends, and ends with the app's exit code.

**What it does.**

- **Logs.** It keeps the app's output in `/.gitberth/logs` (at most two files of 10 MiB), and copies it to the console,
  so Proxmox's own console shows it too.
- **Its API.** It answers Docker's Engine API for its one container, on port 7781 at the container's address, as
  Gitberth's own Docker client calls it: the logs (the last lines, since and until a time, or followed), commands and a
  terminal, copying files in and out (a save's copy of a volume pauses the app for exactly that copy), and the health
  check's state. The Files tab's operations run through it as root, each path checked to stay in its volume, and the
  app's scheduled commands run through its commands. Its own extras are the health check's state and the release
  command's (`/gitberth/health`, `/gitberth/release`), and a held app's start (`/gitberth/start`). Anything else is the
  server's API's to answer, and the agent says it doesn't.
- **Health check.** It runs the image's `HEALTHCHECK` (or the app's own) on its interval, as Docker would.

**Its key.** Every call needs `Authorization: Bearer <key>`, compared in constant time; a call without it, or with
another, gets 401. The key is one per app: 32 random bytes, made at the app's first deploy to a server and kept encrypted
in Gitberth's database. It reaches the container in its environment, `GITBERTH_AGENT_KEY`, which the agent wipes from its
own environment as it starts; neither the app nor any command run through the agent gets it. Proxmox keeps a container's
environment in its configuration, so whoever can read that container's configuration on the server can read the key, as
with the app's own variables there.

**What it doesn't do.** It opens no connection of its own, and answers only on port 7781. Its API is plain HTTP on your
LAN, so the key and what passes (logs, a terminal, files) cross the LAN unencrypted between Gitberth's host and the
container. It doesn't update itself: each deploy adds the agent of the Gitberth that deploys. Containers Gitberth didn't
make have no agent, and Gitberth never adds one to them.

## Related

- [Proxmox VE servers](../guides/proxmox-servers.md)
- [Architecture](architecture.md)
- [Security](security.md#proxmox-servers-and-gitberths-agent)
- [Gitberth's settings: Engines](../reference/gitberth-settings.md#engines)
