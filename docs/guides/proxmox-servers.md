# Proxmox VE servers

Besides the Docker (or Podman) it runs on, Gitberth can work with Proxmox VE servers on your LAN. Add one in
**Settings › Engines**, and its containers show in **Apps** next to this host's, with their status, address, CPU and
memory, and **Start**, **Stop** and **Restart**. On a server with Proxmox VE 9.1 or later, Gitberth can also deploy apps
there: each app gets an LXC container of its own, made from the app's image, at an address of its own on your LAN.

How engines fit together, and what each one can do, is in [Engines](../concepts/engines.md).

The examples use a server called `Rack` at `192.168.50.2` and an app called `shop`.

## What you need

- **Proxmox VE 9.1 or later, for apps.** That's the first version that makes a container from an OCI image (a tech
  preview in Proxmox). On an older server Gitberth shows the containers and starts, stops and restarts them, but makes
  no app there: **New app** shows the server off, with why.
- **An API token** for Gitberth (see [Make an API token](#make-an-api-token)).
- **Its API reachable from Gitberth's host**, on port 8006 unless you give another.
- **For apps:** a storage that holds container templates, a storage that holds container disks, and a network bridge on
  your LAN where a DHCP server (your router, say) hands out addresses. Gitberth's containers get their address there,
  and Gitberth's host must reach it: Gitberth talks to each app's agent on port 7781 and checks its web port there.
- **Images for Intel/AMD (linux/amd64).** A server runs no other. A registry image is pulled for linux/amd64 whatever
  this host is; an image this host has already (a local image, or the one an app made by hand runs) is used as it is, so
  it must be for linux/amd64. A Git app is built for this host's own platform, so Git apps go to a server only from a
  Gitberth on an Intel/AMD machine.
- **Gitberth's published image, for apps.** Gitberth adds its agent to every app it ships to a server, and the agent
  comes in Gitberth's image: both published images (Intel/AMD and ARM) carry it. An image you build yourself on a machine
  that isn't Intel/AMD leaves it out; then **New app** shows every server off and **Settings › Engines** says why, before
  anything is built.

Nothing is installed on the server: no Docker, and no agent of its own. Builds run on this host.

## Make an API token

In Proxmox, open **Datacenter › Permissions › API Tokens**, add a token for a user, and copy its secret: Proxmox shows it
once. Its ID is the user, its realm and the token's name, like `gitberth@pve!engine`.

Gitberth signs in with the token and does this on the server, so the token needs permission for it:

- **Always:** read the cluster's guests and their status (CPU, memory, network, uptime), each container's configuration
  and network addresses, and the nodes with their storages and bridges; start, stop (a clean shutdown) and restart
  containers when you click.
- **To deploy apps:** upload templates to the template storage, list and delete what's there; create, configure, start,
  stop and destroy Gitberth's own containers on the node you pick, with disks on the disk storage and a network card on
  the bridge; and move volumes between them.

Gitberth doesn't name a role for this: give the token's user the Proxmox privileges that cover it (a token with
**Privilege Separation** gets only what's granted to the token itself). Without them, the server's own error is what
Gitberth shows.

## Add a server

Go to **Settings › Engines** and click **Add a Proxmox server**. It takes two steps.

![Settings, Engines: this host's Docker, and Add a Proxmox server with the server's address typed, before its certificate is read](../images/settings-engines.webp)

**1. The server's address and its certificate.**

1. Type the server's IP address or name in **Address**, with its port when it isn't 8006, like `192.168.50.2`.
2. Click **Read its certificate**. Gitberth reads the certificate the address shows, without trusting it yet, and shows
   its **Fingerprint**, **Subject**, **Issuer** and **Expires**.
3. Check it's your server's: in Proxmox, open the node, then **System › Certificates**, and compare the fingerprint of
   `pve-ssl.pem` (or of your own certificate) with the one Gitberth shows.
4. Click **It's my server's**. Gitberth pins that fingerprint, and from then on trusts no other certificate at this
   address, whoever signed it.

**2. Its API token, and where Gitberth's own containers will go.**

| Field or button | What it does | Default |
|---|---|---|
| **API token ID** | The token's ID as Proxmox shows it: `user@realm!name`, like `gitberth@pve!engine`. | |
| **Secret** | The token's secret. Gitberth keeps it encrypted, sends it only to the address it was saved for, and never shows it again. | |
| **Check** | Signs in with the token over the pinned certificate, and lists each node's storages and bridges to pick from. Nothing is saved yet. | |
| **Node** | The node Gitberth's own containers go on when it deploys there. Containers on every node show in **Apps**. | The first node online |
| **Template storage** | A storage that holds container templates (`vztmpl`): the images Gitberth ships go there. | The node's first |
| **Disk storage** | A storage that holds container disks (`rootdir`): Gitberth's own containers' disks and volumes go there. | The node's first |
| **Bridge** | The network bridge Gitberth's own containers join, and get their address on the LAN through. | The node's first |
| **Container numbers** | The numbers (VMIDs) Gitberth's own containers take on this server: the only ones it makes or changes. From 100 up. Keep the range for Gitberth alone: when it destroys one of its containers, Proxmox also deletes every disk left with that number on its storages (`vm-<number>-disk-…`), such as one an earlier guest of yours left there. | 9000 to 9099 |
| **Name** | What Gitberth calls the server, on its containers' mark in **Apps** and here. | `Proxmox` and its address |

Click **Add the server**. Gitberth checks it once more with what's picked (the node online, a storage that can hold
templates, one that can hold disks, the bridge there), then keeps it, its secret encrypted. Its containers show in
**Apps** within seconds. If a check fails, nothing is saved, and the banner says why.

Each change in **Settings › Engines** is in the [audit log](audit-log.md), never the token's secret.

### The server's row

Each server shows its name, address and node, and how it is: **connected** while Gitberth reads it every few seconds,
**can't be read now**, what **Test** found the last time, or **needs its token's secret again** when Gitberth's keys
changed and the saved secret can't be read (give it again in **Edit**).

- **Test** signs in with the saved token and pinned certificate, and says its Proxmox VE version and how many containers
  it has. Nothing on the server changes.
- **Edit** opens the same form with what's saved; the secret is never shown. Leave **Secret** empty to keep the saved
  one. A new address needs its certificate read and confirmed, and the secret again: a saved secret only ever goes to the
  address it was saved for.
- **Remove** asks first, then forgets the server and its token. Its containers stay on it as they are, and leave
  Gitberth's lists. While Gitberth's own apps run on the server, **Remove** isn't offered: the server's row says which
  apps run there (the first few by name, then how many more), and that they're deleted first.

While Gitberth's apps run on a server, Gitberth refuses what would put them out of its reach, and says which apps:

- removing the server (delete the apps first);
- changing its node or its template storage;
- changing its address to another server's (an address that shows the certificate it was added with is fine);
- narrowing its container numbers so that one of their containers is left out.

## The server's own containers

Every LXC container on the server, on every node, is an app in Gitberth, whoever made it. Virtual machines aren't shown.

- **In Apps**, its row has a small server mark after its name (the server's name when you point at it), its status,
  its own LAN address, CPU and memory. Its menu has **Restart**, **Stop** or **Start**, and **Open its page**. A server
  that's slow answers from its last list; one that can't be read is one banner, **Rack can't be read**, with a
  **Settings** button, and this host's apps aren't held up by it. The tile at the top counts every app in the list, while
  its memory is this host's apps' only.
- **Its page** has its **Overview**: its addresses, its CPU, memory and network charts, and what the server knows of it
  (server, node, VMID, tags, CPUs, memory, disk, and whether it starts when the server does). **Open in Proxmox** opens
  Proxmox's own page for it, with its console. A container Gitberth didn't make has no **Logs**, **Terminal** or
  **Files**: the page says they come with Gitberth's agent, in the containers Gitberth deploys.
- **On the Health page** each server's containers are a group of their own, read through the server every 5 seconds.
  Their starts and stops aren't counted there, and [health alerts](health-and-monitoring.md#health-alerts) don't watch
  them (they watch Gitberth's own apps there: see [Health, alerts and updates](#health-alerts-and-updates)).
- **On the dashboard** they count as apps, as in **Apps**: the **Apps** tile counts them, while **Memory the apps use** is
  this host's apps' only, and a server that can't be read is one banner there too.

Gitberth starts, stops or restarts one of these containers only when you click. **Stop** asks it to shut down, as
Proxmox's own **Shutdown** does, and waits up to 10 minutes; it never kills it. **Restart** is that stop, then a start.
Each is in the audit log. Nothing that runs by itself (keeping apps running, scheduled restarts, updates, backups) ever
touches them, nor does **Start N stopped** on the Apps list, and Gitberth changes nothing else of theirs: their settings
are Proxmox's.

## Deploy an app to a server

**New app** shows **Runs on** once **Settings › Engines** has a server: **This host** (the default), or each server.
Pick the server, then configure and create the app as usual. See [Add an app](add-an-app.md).

| Source | Runs on |
|---|---|
| **Git repository** and **Upload a folder** | Offered, but off for a Compose app: Compose apps run on this host only. |
| **Registry image** and **Local image** | Offered. An image from a registry Gitberth signs in to (**Settings › Registries**) is pulled on this host with the saved sign-in, as for an app on this host, then shipped. |
| **By hand**: a pasted `docker run` command, or a blank form | Offered, but off with a network mode of its own (`host`, `none` or another container's). |
| **By hand**: a pasted Compose file | Off: Compose apps run on this host only. |
| **Templates** | Offered for a template with one service, which installs there as an image app with its databases beside it (see [App templates](templates.md#on-a-server)). Off for one with more (Ghost, WordPress), with why: a server runs one container per app. |

A server older than Proxmox VE 9.1 is shown off, with why. With a server picked, the **Configure** step leaves out what a
server can't carry (host ports, networks, a log driver), shows the name of its **Container** there (`gb-shop`), and names
anything else the server can't run yet: take it out, or keep the app on this host. The review says where it runs, and
**Create and deploy** saves the app and starts its first deploy.

An app made on this host can move to a server later, its data with it, and back to this host or onto another server: see
[Moving an app](#moving-an-app).

### What a deploy does

1. **Checks what the server can't run yet**, before anything is built (see
   [What doesn't reach a server yet](#what-doesnt-reach-a-server-yet)). The app's page says it before you deploy, in a
   **Its next deploy to Rack would be refused** banner.
2. **Builds or pulls the image on this host**, as for any app: a Git or uploaded app is built; a registry image is pulled
   for linux/amd64, with the sign-in saved in **Settings › Registries** for its registry when it has one; an app made by
   hand uses the image on this host, pulled for linux/amd64 only when it isn't here; a local image is used as it is. The
   image must be for linux/amd64 and have a command to run.
3. **Checks the variables** the container will get: Proxmox keeps printable ASCII only, so a variable with a character
   outside ASCII, a line break, or a space at the end of its value is refused, by its name (never its value).
4. **Adds Gitberth's agent** to the image, in one layer of its own with the app's [config files](#config-files) and its
   [release command](#release-command), and ships the result to the server's template storage as a template. A template
   the server has already isn't sent again.
5. **Makes the new container** on the node, stopped: the first free number in the server's range, unprivileged, with the
   app's network card address, its memory and CPUs, its variables, and Gitberth's agent as its first process. Its own
   disk is twice the image and 1 GiB more, at least 2 GiB, on the disk storage.
6. **Swaps it in.** The app's domains show the [down page](uptime-and-status-page.md#the-down-page), the old container
   shuts down cleanly (the agent passes the app its stop signal), each volume moves to the new container, a volume the
   app got since its last deploy is made new, and the new container starts. The agent starts the app once the container
   has its address from DHCP (30 seconds at most), so an app that reaches its database as it starts finds the network.
   When the deploy runs the app's release command, the agent runs it there first, and starts the app only once it has
   worked.
7. **Checks it**: it gets its address on the LAN, its agent answers, its release command (when it runs one) works, the
   app opens its web port there, it stays up (its health check healthy, when it has one), and its health URL answers.
   Then its domains go back to it.

The app is down for a few seconds, from the old container's stop until the new one answers, and for as long as its
release command runs when the deploy runs one. The old container stays stopped on the server as the one to go back to;
the one before it goes, and so do templates no container uses any more.

If the new container fails its checks, or anything goes wrong after the old one stopped, Gitberth puts the old one back:
the new one stops, the volumes move back, and the old one starts again. The deploy says so. If a deploy is cut short
(Gitberth restarted), the next deploy, start or keep-running check finishes or undoes it first.

An app's first deploy makes its container with new, empty volumes. If that container fails its checks, it stays stopped
with them, so nothing is lost, and the next deploy takes it from there.

A container that never worked is never a way back. If the next deploy's container fails its checks too, nothing is
started: the new container keeps the app's name and volumes, stopped, as a first deploy's does, and the one that never
worked goes. Once a deploy works, the one that never worked goes too, instead of staying as the one to go back to. The
keep-running check leaves an app alone while none of its containers there has ever worked, and none of them starts when
the server boots.

### Its address

The container's address comes from your LAN's DHCP server, for the network card Gitberth gives the app at its first
deploy (a `BC:24:11:…` address, Proxmox's own prefix). Every later container of the app gets the same card, so DHCP gives
it the same address again. To be sure it never changes, reserve that address for the card in your router.

Devices reach the app at that address, on any port it listens on: the **Address** column in **Apps**, **Open**, and the
**Network** tab show it. Nothing of it is published on this host. See [Networking](networking.md#apps-on-a-proxmox-server).

### Its data

An app on a server keeps its data in volumes: Proxmox disks on the disk storage, mounted at the app's volume paths. A
volume is 8 GiB when it's made (on a thin storage it takes only what's written). Each deploy moves the volumes, as they
are, from the old container to the new one, both stopped, so the data is always in exactly one of the app's containers.

A volume can be added to the app's settings at any time: its next deploy makes it. Taking a volume away, moving it to
another path, or changing whether it's read-only isn't done on a server yet: the **Settings** tab says so before you
save, and the next deploy would be refused until it's put back.

### Its databases

**Settings › Databases** › **Add database** gives an app on a server a Postgres or a Redis of its own, as it does on
this host (see [Databases](databases.md)). There it's a container of its own on the app's server, beside the app's:

- **Made by the app's next deploy, before anything else.** Adding one starts a deploy without a build when the app runs
  (else its next deploy or start makes it). That deploy pulls the image this host's databases run (`postgres:18`,
  `redis:8-alpine`) here for `linux/amd64`, adds Gitberth's agent, ships it as a template (deleted once the container is
  made), and makes the container `gb-<app>--postgres` or `gb-<app>--redis`, with a network card and an address of its own
  on your LAN, 512 MB of memory, and its data in a volume of its own (8 GiB, at the image's own data path). Then the app's
  own container is deployed, with the variable.
- **The app reaches it at its address.** `DATABASE_URL` (or the variable you chose) is
  `postgres://<app>:<password>@<its address>:5432/<app>`, and `REDIS_URL` is `redis://:<password>@<its address>:6379`, set
  at each deploy, masked in the deploy's log. Its password is made by Gitberth and kept, encrypted, with the app's
  settings; the container gets it in its environment (its image makes the user and the database from it at its first
  start).
- **Its address.** DHCP gives its own card an address, as for the app's. If it changes (after a reboot, say), Gitberth
  notices it in the server's list it keeps, says so in the app's **Activity**, and deploys the app again without a build
  with the new address. As for the app's own, reserve the address for its card in your router, so it never changes.
- **It runs with the app.** It starts when the server boots, and when the app is started; the keep-running check starts it
  when it stops while the app runs. It's never an app of its own in **Apps**: it's part of its app.
- **Its data goes with its container.** On a server a volume can't stay without its container, so **Remove** offers only
  **Delete the data** (the container goes with its volume), and deleting the app deletes its databases there with it.
  One app has at most one Postgres and one Redis on a server; a second variable can carry the same connection string.
- **A missing one isn't made again empty.** When the container of a database made before isn't among the app's on its
  server any more, the deploy stops and says so, because its data may still be there: on another node of the cluster, or
  outside the server's VMID range. Check those in **Settings › Engines**. If it's really gone, delete the database in
  **Settings › Databases**, add it again, then deploy. A restore or a move that brings its data makes it again with that
  data in it.

### Release command

An app on a server can have a [release command](deploys-and-rollbacks.md#release-command), like
`npm run migrate`, set in its **Settings › Release command**. It runs when the image changes, as on this host (a build,
an upload, a registry image's **Deploy**, a rollback), never on a restart or a deploy of the same image. It runs with the
app's variables, as the app's user, in its folder, through `/bin/sh -c`, within its time limit (10 minutes unless you
set one, up to 60).

It runs somewhere else than on this host. On Docker it runs in a one-off container of the new version while the old one
still serves. On a server the app's new container has the running one's network card address and takes its volumes,
so the two can't run at once. So the release command runs **in the new container**, once the old one has stopped and
the volumes have moved there, **before its app starts**:

- The app is **down while it runs**. The deploy's log says so, then shows what the command prints as it prints it.
- If it fails (a non-zero exit), runs past its time limit (the agent stops it), can't run (no `/bin/sh` in the image), or
  the container stops meanwhile, the deploy puts the old container back with its volumes, as for a new container that
  fails its checks: the app runs its current version again. On an app's first deploy its container stays stopped.
- **Cancel** while it runs stops it with the new container, and puts the old one back the same way. The deploy is then
  **Cancelled**, as one cancelled during a release command on this host is.
- It runs once per deploy: a restart of that container, or the server's own restart, doesn't run it again.
- What it prints goes to the deploy's log only, not to the app's logs. Proxmox's console shows it too. The agent keeps
  its last 64 KB. If more comes between two of the deploy's looks, the log says some of it wasn't kept, and goes on from
  its next whole line.

A container whose release command hasn't worked yet runs it again when it starts with no deploy following it: a
person's **Start** of a first deploy's container that stayed stopped, or the server restarting while a release ran. If
it fails then, the agent waits 2 minutes for a deploy that might read how it ended, then ends, so the container stops.
The app shows as stopped, never as running with nothing behind it.

The command is kept in the image the deploy ships (its `/.gitberth/run.json`), so it sits in the server's template
storage as the app's variables sit in its container's configuration there.

### Config files

An app on a server can have [config files](terminal-and-files.md#config-files) (its **Settings › Config files**). Each
goes into the image its deploys ship there, at its path, with its mode, owned by root: there's no folder of this host to
mount from. So:

- **Every change**, a file's contents too, takes effect at the app's **next deploy**: there's nothing to rewrite in
  place, and no restart applies it. Its row says **In its container** or **At the next deploy**.
- The file is part of the container's own disk, not mounted read-only: an app running as root could change it, until its
  next deploy puts it back.
- **Not in `/.gitberth`.** That's Gitberth's own folder in the container: its agent, `run.json` (how it starts the app)
  and its notes. A file at or under it is refused when it's saved. A deploy stops, in the same words, at one saved
  before that was refused, before anything is built.
- Any other path the file can have on this host works, with spaces, quotes or `$` in it: the file lands at exactly its
  path. On a Gitberth that runs on Podman, a path with a letter outside ASCII (like `naïve.conf`) fails the image's
  build: Podman's builder can't write such a name. Give it an ASCII path there.

**Where a secret config file's contents are.** Its row in Gitberth's database, encrypted, as for any app (so backups
have it too), and:

- **On the server:** in the image in its template storage, the app's newest template and the one to go back to, as the
  app's variables are in its container's configuration there. Also on the container's own disk. Anyone who can read
  that storage, or that disk, can read it.
- **On this host,** for a while after each deploy, in the build of that image. The file goes into the image's build
  folder and is deleted from there as soon as the image is built. The built image is removed once it's shipped. Where
  Docker's BuildKit builds the image (Docker Engine), its **build cache** still has the file twice: the build folder's
  copy and the image's layer. They stay until the build cache is cleared (**Settings › Disk › Clear build cache**) or
  Gitberth's daily clean-up removes build cache that no build used for a week. On Podman, its own builder makes the image
  and keeps nothing once the image is removed.
- **Never** in Gitberth's data folder (`/data/configs`, where an app on this host's files are mounted from). A copy an
  earlier version left there goes at the file's next save, or the app's next deploy. No log shows its contents.

### Scheduled commands

An app on a server can have [scheduled commands](scheduled-jobs-and-restarts.md#scheduled-commands) on its
**Overview**, with **Run now**. Each runs **in the app's running container**, through Gitberth's agent, as
**In the running container** does on this host (under `timeout` when the image has one, its output kept, its secrets
masked). **In a new container** isn't offered: a second container can't run beside the app's with its address and its
volumes, so the card and its dialog say a command runs in its running container there. A command whose app isn't
running fails with **Shop isn't running on Rack, so the command didn't run in it**, and so does one whose server can't
be read, in its own words.

What a command prints is masked with the app's secrets as Gitberth keeps them: its secret variables, the secret shared
variables that reach it, and its agent's key. The secret variables its container has there are masked as well, when the
server's API answers. When Gitberth can't read its own, the command doesn't run, and its run says so. A server that drops
off without a word (its power, its network) is noticed within about a minute: the run fails then, rather than at the end
of its time limit.

Jobs from the app's `vercel.json` run too, as for an app on this host: Gitberth calls each job's path at the
container's own address and web port (like `http://192.168.50.61:3000/api/cron`), with `Authorization: Bearer` and the
`CRON_SECRET` its container there has. See [Scheduled jobs](scheduled-jobs-and-restarts.md#scheduled-jobs). Its
container is looked up on the server as part of each job's run, so a server that's slow or down never holds up the jobs
of other apps. Gitberth reads the jobs from the app's image on this host: if that image is removed from here, the app's
jobs don't run until its next deploy brings the image back.

### Start, stop and keep it running

**Start**, **Stop** and **Restart** act on the app's container there. A stopped app stays stopped, and doesn't start when
the server does. A running one starts when the server starts, and Gitberth's keep-running check starts it again when it
stops by itself (see [When an app stops by itself](health-and-monitoring.md#when-an-app-stops-by-itself)). There's no
restart policy to pick.

A [scheduled restart](scheduled-jobs-and-restarts.md#scheduled-restarts) (**Settings › Restart**) restarts its container
there, as **Restart** does: a clean shutdown, then a start, so it's down for a few seconds. It's counted from when the
container last started. Unlike a Git app on this host, it isn't a deploy: a deploy would replace its container. A
**Stop** wins: an app you stop as its restart comes stays stopped. One that's being deployed or changed when its
restart is due is restarted at a later look, if it's still due then.

Its memory and CPUs are set when its container is made, so a change waits for the next deploy, which **Apply** starts
while the app runs.

### Health, alerts and updates

The same rules as for an app on this host, read from the server and from the app's agent:

- **Its health.** Its health check (the image's `HEALTHCHECK`, or its own from **Settings › Health check**) runs in
  Gitberth's agent in its container. Every 30 seconds Gitberth asks each running app's agent how it goes, in one look
  for all its apps on servers: one call to each agent, and none to the server's API (the server's list Gitberth keeps
  anyway says where each container is). An agent that says the image has no health check is asked again 10 minutes
  later, not before. **Apps** and the app's page show **Healthy**, **Unhealthy** or **Starting** from that look, never
  asking the agent for a page; it's **Starting** while a deploy's release command runs. An agent that doesn't answer
  leaves its health unknown until the next look, and the app shows **Running**.
- **Unhealthy restarts.** With **Restart apps that turn unhealthy** on, an app whose health check keeps failing is
  restarted through its server (a clean shutdown, then a start), at most 3 times in an hour, then Gitberth stops trying
  and says so, as on this host (see [When an app turns unhealthy](health-and-monitoring.md#when-an-app-turns-unhealthy)).
  Never while a deploy, a change or a deletion has it, and a person's **Stop** wins.
- **Health alerts** watch its CPU and memory from the server's readings: its CPU against its own CPU limit, or the
  server's CPUs; its memory against its own memory limit, or the server's memory. They're told, kept on the dashboard
  and written in its **Activity** as on this host. While the server can't be read, its apps' alerts stay as they are, and
  aren't told again once it's back. Its **Settings** tab has the same **Health alerts and restarts** section.
- **Image updates.** An image app follows its tag: **Tell me** shows the update badge, **Automatically** deploys it in
  the nightly window. What it runs is the image its last deploy pulled here (that deploy keeps its digest), and its update
  is a deploy there. See [Apps on a Proxmox server](updates.md#apps-on-a-proxmox-server).

### Roll back

**Roll back to this** on an earlier deploy, on the app's **Activity** tab, works as for an app on this host: it deploys
that deploy's image again (it must still be on this host), through the same swap. See
[Roll back to an earlier deploy](deploys-and-rollbacks.md#roll-back-to-an-earlier-deploy). That's for an app built
here (from Git or an upload). An image app's way back is its **Updates** card's **Roll back to**, after an update: it
deploys the image the deploy before shipped again, by its digest (whatever its tag names now), while that image is still
on this host.

## What works through the agent

Every container Gitberth deploys to a server runs Gitberth's agent as its first process. Through it, the app's page has
what an app on this host has:

- **Logs**: its output, live and kept through deploys (see [App logs](logs.md)). Proxmox's own console shows it too.
  `get_app_logs` takes `since` and `until` there too.
- **Terminal**: a shell in the container (see [Terminal, files and config files](terminal-and-files.md)).
- **Files**: its volumes' files, browsed, downloaded, uploaded and changed.
- **Health check**: the image's `HEALTHCHECK`, or the app's own, run in the container; the app's status shows healthy or
  unhealthy in **Apps** and on its page, read from the agent every 30 seconds.

The app's page has every tab, **Previews** too: each preview runs on the same server in a container of its own (see
[Previews on a Proxmox server](previews.md#on-a-proxmox-server)). Uptime checks, the status page, the down page and
[domains](#domains) work at its own address. How the agent works, and what it doesn't do, is in
[Gitberth's agent](../concepts/engines.md#gitberths-agent).

## What doesn't reach a server yet

The app's pages leave these out or say so where they'd be set, and a deploy that would need one is refused before
anything is built, with the sentence the page shows:

- **Compose apps** and **templates with more than one service**: Compose apps, and templates whose file has more than
  one service (Ghost and WordPress), run on this host only. A template with one service installs on a server as an
  image app (see [App templates](templates.md#on-a-server)).
- **Networks**: Docker networks, a network mode, host ports and an own LAN address from this host. A server's container
  has its own address and nothing else.
- **Volumes other than its own**: a folder of this host, a tmpfs mount, or a volume another app has.
- **Docker's other settings**: a host name, extra hosts, DNS settings, restart retries, a memory reservation or swap,
  CPU shares or pinned CPUs, a process limit, a shared memory size, ulimits, devices or GPUs, security settings, a
  read-only file system, sysctls, a log driver, and a terminal or open stdin. Its memory, CPUs, stop signal and timeout,
  health check, labels, command, folder and user are carried.
- **Snapshots before a deploy**: Proxmox won't move a volume that a snapshot holds to another container ("Cannot move
  volume used by a snapshot to another container"), and every deploy moves the app's volumes from its old container to
  its new one. A snapshot takes in every volume of the container, so there's no snapshot that leaves the data out, and
  none is taken. The way back is the one before instead: the previous container stays, stopped, after each deploy, and
  [Roll back](#roll-back) deploys an earlier image; for the data, [save](backups-and-restore.md) the app (automatic
  backups save it on a schedule) and restore it.
- **A container Gitberth took over** stays where it is: only apps Gitberth made move (see [Moving an app](#moving-an-app)).

## Moving an app

An app moves from its **Settings** tab, its data with it: **General** says where it runs. An app on this host has **Move
to a server**; an app on a server has **Move…**, back to this host or onto another server. Either opens a dialog that says
what happens before anything does; with several places it could go, pick one. **Move to …** starts it, and its page shows
the move's log, as a deploy's. The API's `move_app` does the same, in every direction.

### From this host to a server

1. **It's stopped here**, cleanly (its stop signal and timeout), and stays down while its data is copied: its Redis too.
2. **Its container is made on the server, held**: Gitberth's agent starts nothing of the app's yet. Its image is the one
   it runs here (a Git app's last build, an image app's own: by the name it was made from, or as `gitberth/shop:moved`
   when that name has moved on to another image since), shipped as for a deploy. An image app's settings are read from
   its container here, and what a server can't carry keeps it here (see below).
3. **Its data goes in**: each volume's files, read from its stopped container here; its Postgres database, dumped here
   straight into a Postgres of its own made on the server (`pg_dump` into `pg_restore`, owned by its role); its Redis's
   files into a Redis of its own there. Nothing of it is kept on the way.
4. **It starts there and passes its checks**, as a deploy's new container does.
5. **Only then is it switched** to the server. Its container, its volumes and its databases here are removed, and its
   previews too: they come back on the server at their next commit.

What changes for it:

- **Its address**: it gets its own address on your LAN there, and the address it had here (a port of this host) stops
  answering. Its page and **Apps** show where it runs now.
- **Its domains follow it**: they're routed to its new address once it's switched.
- **Its databases** are containers of its own on the server, beside it, with the same database, role and password; its
  `DATABASE_URL` and `REDIS_URL` point at their new addresses.

**If anything fails before the switch**, it stays here: what was made on the server goes, and it's started again as it
was, its Redis too. Its Activity and the audit log say it moved (from where to where, and its new address) or why it
didn't.

The dialog says why a move isn't offered: an app that's stopped (start it, so the move can check it works there), one
with a deploy under way, a preview (it follows its app), a database Gitberth took over rather than made, and what a server
can't carry yet (see [What doesn't reach a server yet](#what-doesnt-reach-a-server-yet)). The API's `move_app` does the
same, with `confirm` and `wait` (see [the API reference](../reference/api.md)).

### From a server back to this host

1. **It's stopped on the server**, cleanly, once the move has checked that this host has room for its data (its size is
   read there through its agents; a move that wouldn't fit is refused in a sentence before anything stops). It stays down
   from here until it starts on this host, so nothing it writes after its data is copied is lost.
2. **Its data is read on the server**, through Gitberth's agent in its containers. A server can't read a stopped
   container's files, so its container is started again *held*: the agent answers, and its app doesn't run. Its volumes'
   files are read, its Redis's (Redis paused for that copy), and its Postgres database dumped (`pg_dump`) while nothing of
   it writes to them; then it's stopped again. Its data is kept in the move's own folder in Gitberth's data until the move
   ends, never in a log.
3. **Its data goes in here first**: its volumes are made on this host and filled; its Postgres database becomes a
   database of its own (and a role, with a new password) on this host's Postgres server for new databases
   (**Settings › Databases**), made as **Add a database** makes one, and the dump is loaded into it; its Redis becomes a
   Redis container of its own here, its files in its volume before it starts.
4. **It's made here**: a Git app is deployed (its last build, or built again at the commit it ran when its image isn't
   here any more); an image app's container is made from its settings, as **New app** makes one, its image pulled when
   it isn't here. It starts and passes its checks.
5. **Only then is it switched** to this host, and its containers, their volumes, its databases' containers and its
   templates on the server are removed, its previews too (they come back here at their next commit).

It's reached at this host's address again, on a port of this host: the one it had here before, or a free one (the
dialog says which). Its domains follow it. A move here needs a Postgres server that Gitberth can use for an app with a
Postgres: with none, it's refused in a sentence before anything happens, saying to make one in **Settings › Databases**.
A container or a volume on this host with its names refuses it too, until it's removed.

### Between two servers

The same, from one server to another: it's stopped on the old one, its data is read there through its agents while its
app doesn't run (its container held), and its containers on the new one are made held, its data put in before anything
of it starts, as for a move from this host. Its network card stays its own, so the new server's DHCP may give it the
address it had: the move's log, its Activity and the audit log say which address it got. Its databases become
containers of its own on the new server, with the same database, role and password.

**If anything fails before the switch** (in either direction), it stays on its server: what was made where it was going
goes, and it's started there again as it was. A move cut short by a Gitberth restart leaves the app where it was, and
what it made goes at Gitberth's next start.

## Save and restore

A backup holds an app on a server with its data there: its volumes' files and its own Postgres's dump and Redis's files,
read through Gitberth's agent in its containers. Picked to restore, it comes back on its server, its data put back before
anything of it starts; a copy runs beside it there, with a database and a role of its own. **Replace** keeps what the app
had there, stopped, until the restored app has passed its checks, and brings it back as it was if the restore fails.
**Restore everything** brings it back with its data too. See
[Apps on a Proxmox server](backups-and-restore.md#apps-on-a-proxmox-server).

## Domains

An app on a server gets domains as any app does (see [Domains](domains.md)). Its tunnel route goes straight to the
container's own address and the web port, like `http://192.168.50.61:3000`, and the Domains card says **Port 3000, at its
own address on the LAN (192.168.50.61:3000)**. No host port is needed.

cloudflared must be able to reach that address. A cloudflared on this host does when this host reaches the server's LAN.
The down page, the www redirect and `vercel.json`'s routing rules (read from the app's image) work as for an app on this
host.

## Delete an app on a server

**⋯** › **Remove…** on the app's page, or **Remove shop…** at the bottom of its **Settings** tab, opens the dialog. Deleting
the app destroys its containers on the server, with its templates there, and deletes its deploy history and logs. It
can't be undone.

An app on a server keeps its data in its containers' volumes, its databases' containers' too, which go with them. So when
it has volumes or databases there, the dialog says so, and **Delete app** stays off until you tick **Also delete its volumes on its server (their data is lost)**. Over the
API, `delete_app` needs `remove_volumes: true` for such an app (see
[the API reference](../reference/api.md#apps-on-a-proxmox-server)). **Also delete its images on this host** removes the
images it was built or pulled as here.

## What Gitberth touches on a server

- **Containers it didn't make:** only your own click on their **Start**, **Stop** or **Restart**, as above.
- **Its own containers:** only those whose number is in the server's **Container numbers**, and whose notes carry this
  Gitberth's install ID and the app's ID. Gitberth reads a container's configuration again right before each change, and
  refuses one that isn't the app's, whatever its name. A container moved out of the range is left alone. One renamed by
  hand is still the app's (its notes say so), and goes when the app is deleted. Until then, while it runs or holds
  volumes, Gitberth leaves it as it is, won't start the app's own container beside it while it runs, and, if it was
  `gb-shop`, refuses the app's deploys until it's renamed back. Once it's stopped with no volumes, the app's next
  deploy, start, stop or restart destroys it. Destroying one also deletes the disks left on the server's storages with
  its number, so keep **Container numbers** for Gitberth alone. Two Gitberths with one install ID (a **Restore
  everything** onto a second machine while the first still runs) would both act on the same containers: run only one of
  them (see [Restore everything](backups-and-restore.md#before-you-start)).
- **Templates:** only the app's own (named `gitberth-<app>-…`) on the template storage. Each deploy deletes the app's
  templates no container of it was made from. The daily [disk clean-up](../reference/gitberth-settings.md#disk), and
  **Clean up now**, also deletes, on each server in **Settings › Engines**, the templates of this Gitberth that no app of
  it keeps any more: a deleted app's whose server couldn't be reached when it was deleted, and a deploy's whose own tidy-up
  failed. Only names that carry this Gitberth's install ID (`gitberth-<app>-<install>-<image>.tar`) are ever looked at:
  never another Gitberth's, and never a template of yours. An app's own stay while a deploy of it is queued or under way,
  and one of an app on another server that shares the template storage is left to that server's run. **Settings › Disk**
  says what it removed there.
- **Its network card address:** Gitberth makes no container of the app while another container in the cluster has that
  address, and starts none while another with it runs: two cards with one address can't share the LAN.
- **Data:** volumes move only between stopped containers, and a container that holds the app's data is destroyed only
  when the app is deleted with its volumes.
- **Its databases' containers** (`gb-<app>--postgres`, `gb-<app>--redis`): their notes carry the app's IDs and a
  `gitberth.database` label, so the app's own deploys never touch them; each is destroyed, with its volume, only when the
  database is removed in **Settings › Databases** or the app is deleted.

What Gitberth's containers are called and labelled there is in
[Configuration](../reference/configuration.md#what-gitberth-makes-on-a-proxmox-server).

## Related

- [Engines](../concepts/engines.md): this host's engine, Proxmox servers, and Gitberth's agent
- [Gitberth's settings: Engines](../reference/gitberth-settings.md#engines)
- [Manage apps](manage-apps.md)
- [Security](../concepts/security.md#proxmox-servers-and-gitberths-agent)
