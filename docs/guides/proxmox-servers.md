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
| **Container numbers** | The numbers (VMIDs) Gitberth's own containers take on this server: the only ones it makes or changes. From 100 up. | 9000 to 9099 |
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
  Gitberth's lists.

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
  them.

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
| **Registry image** and **Local image** | Offered. A public image only: an image from a registry Gitberth signs in to stays on this host. |
| **By hand**: a pasted `docker run` command, or a blank form | Offered, but off with a network mode of its own (`host`, `none` or another container's). |
| **By hand**: a pasted Compose file | Off: Compose apps run on this host only. |
| **Templates** | Off: templates install on this host only for now. |

A server older than Proxmox VE 9.1 is shown off, with why. With a server picked, the **Configure** step leaves out what a
server can't carry (host ports, networks, a log driver), shows the name of its **Container** there (`gb-shop`), and names
anything else the server can't run yet: take it out, or keep the app on this host. The review says where it runs, and
**Create and deploy** saves the app and starts its first deploy.

An app stays on the engine it was made on: moving one between this host and a server, or between servers, comes later.

### What a deploy does

1. **Checks what the server can't run yet**, before anything is built (see
   [What doesn't reach a server yet](#what-doesnt-reach-a-server-yet)). The app's page says it before you deploy, in a
   **Its next deploy to Rack would be refused** banner.
2. **Builds or pulls the image on this host**, as for any app: a Git or uploaded app is built; a registry image is pulled
   for linux/amd64; an app made by hand uses the image on this host, pulled for linux/amd64 only when it isn't here; a
   local image is used as it is. The image must be for linux/amd64 and have a command to run.
3. **Checks the variables** the container will get: Proxmox keeps printable ASCII only, so a variable with a character
   outside ASCII, a line break, or a space at the end of its value is refused, by its name (never its value).
4. **Adds Gitberth's agent** to the image, in one layer of its own, and ships the result to the server's template
   storage as a template. A template the server has already isn't sent again.
5. **Makes the new container** on the node, stopped: the first free number in the server's range, unprivileged, with the
   app's network card address, its memory and CPUs, its variables, and Gitberth's agent as its first process. Its own
   disk is twice the image and 1 GiB more, at least 2 GiB, on the disk storage.
6. **Swaps it in.** The app's domains show the [down page](uptime-and-status-page.md#the-down-page), the old container
   shuts down cleanly (the agent passes the app its stop signal), each volume moves to the new container, a volume the
   app got since its last deploy is made new, and the new container starts.
7. **Checks it**: it gets its address on the LAN, its agent answers, the app opens its web port there, it stays up (its
   health check healthy, when it has one), and its health URL answers. Then its domains go back to it.

The app is down for a few seconds, from the old container's stop until the new one answers. The old container stays
stopped on the server as the one to go back to; the one before it goes, and so do templates no container uses any more.

If the new container fails its checks, or anything goes wrong after the old one stopped, Gitberth puts the old one back:
the new one stops, the volumes move back, and the old one starts again. The deploy says so. If a deploy is cut short
(Gitberth restarted), the next deploy, start or keep-running check finishes or undoes it first.

An app's first deploy makes its container with new, empty volumes. If that container fails its checks, it stays stopped
with them, so nothing is lost, and the next deploy takes it from there.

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

### Start, stop and keep it running

**Start**, **Stop** and **Restart** act on the app's container there. A stopped app stays stopped, and doesn't start when
the server does. A running one starts when the server starts, and Gitberth's keep-running check starts it again when it
stops by itself (see [When an app stops by itself](health-and-monitoring.md#when-an-app-stops-by-itself)). There's no
restart policy to pick.

Its memory and CPUs are set when its container is made, so a change waits for the next deploy, which **Apply** starts
while the app runs.

### Roll back

**Roll back to this** on an earlier deploy, on the app's **Activity** tab, works as for an app on this host: it deploys
that deploy's image again (it must still be on this host), through the same swap. See
[Roll back to an earlier deploy](deploys-and-rollbacks.md#roll-back-to-an-earlier-deploy).

## What works through the agent

Every container Gitberth deploys to a server runs Gitberth's agent as its first process. Through it, the app's page has
what an app on this host has:

- **Logs**: its output, live and kept through deploys (see [App logs](logs.md)). Proxmox's own console shows it too.
- **Terminal**: a shell in the container (see [Terminal, files and config files](terminal-and-files.md)).
- **Files**: its volumes' files, browsed, downloaded, uploaded and changed.
- **Health check**: the image's `HEALTHCHECK`, or the app's own, run in the container; the app's status shows healthy or
  unhealthy.

The app's page has every tab but **Previews**. Uptime checks, the status page, the down page and
[domains](#domains) work at its own address. How the agent works, and what it doesn't do, is in
[Gitberth's agent](../concepts/engines.md#gitberths-agent).

## What doesn't reach a server yet

The app's pages leave these out or say so where they'd be set, and a deploy that would need one is refused before
anything is built, with the sentence the page shows:

- **Compose apps**, **templates** and **previews**: Compose apps and templates run on this host only, and an app on a
  server deploys only with previews off.
- **Release commands**, **scheduled commands** and jobs from `vercel.json`.
- **Config files**, and **databases from Settings › Databases** (a Postgres or a Redis of its own).
- **Networks**: Docker networks, a network mode, host ports and an own LAN address from this host. A server's container
  has its own address and nothing else.
- **Volumes other than its own**: a folder of this host, a tmpfs mount, or a volume another app has.
- **An image from a registry Gitberth signs in to** (**Settings › Registries**): public images only.
- **Docker's other settings**: a host name, extra hosts, DNS settings, restart retries, a memory reservation or swap,
  CPU shares or pinned CPUs, a process limit, a shared memory size, ulimits, devices or GPUs, security settings, a
  read-only file system, sysctls, a log driver, and a terminal or open stdin. Its memory, CPUs, stop signal and timeout,
  health check, labels, command, folder and user are carried.
- **Image updates**: Gitberth doesn't look for a newer image of an app on a server. **Deploy** pulls a registry image's
  tag again, so it takes a newer one. An app made by hand uses the image this host has (it's pulled only when this host
  hasn't got it), and a local image is used as it is.
- **Scheduled restarts**, **health alerts** and **restarts of unhealthy apps**: they look at this host's containers only.
  Its health check still runs, and its page shows what it says.
- **Save and restore**: a backup doesn't hold an app on a server's data.
- **Moving an app** to another engine, and a container Gitberth took over, which stays where it is.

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

An app on a server keeps its data in its containers' volumes, which go with them. So when it has volumes, the dialog says
so, and **Delete app** stays off until you tick **Also delete its volumes on its server (their data is lost)**. Over the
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
  deploy, start, stop or restart destroys it.
- **Templates:** only the app's own (named `gitberth-<app>-…`) on the template storage.
- **Its network card address:** Gitberth makes no container of the app while another container in the cluster has that
  address, and starts none while another with it runs: two cards with one address can't share the LAN.
- **Data:** volumes move only between stopped containers, and a container that holds the app's data is destroyed only
  when the app is deleted with its volumes.

What Gitberth's containers are called and labelled there is in
[Configuration](../reference/configuration.md#what-gitberth-makes-on-a-proxmox-server).

## Related

- [Engines](../concepts/engines.md): this host's engine, Proxmox servers, and Gitberth's agent
- [Gitberth's settings: Engines](../reference/gitberth-settings.md#engines)
- [Manage apps](manage-apps.md)
- [Security](../concepts/security.md#proxmox-servers-and-gitberths-agent)
