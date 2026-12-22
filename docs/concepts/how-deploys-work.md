# How deploys and changes work

Gitberth changes a running app in three ways: a Git deploy builds a new image from the repo and swaps the container, an image update pulls a newer image and recreates the container on it, and a settings change does whichever is least disruptive, from nothing at all to a recreate. Each one checks the new container before it takes over, and puts the old one back when the check fails. This page walks through each, step by step.

## A Git deploy

A deploy starts when Gitberth sees a new commit on the app's branch (**New commit**, or **Push on GitHub** and **Push on GitLab** when a webhook told it), when you click **Deploy** (**Manual**), when a failed build is tried again (**Automatic retry**), when a [deploy hook](../guides/deploy-hooks.md) is called (**Deploy hook "…"**), when you promote a preview (**Promoted**), and for an app's **First deploy**. The deploy's page shows these on its tag, and its state as it goes: **Queued**, **Cloning**, **Building**, **Starting**, then **Succeeded**, **Failed**, **Rolled back**, **Cancelled** or **Skipped**. A [Compose app](../guides/compose-apps.md#what-a-deploy-does)'s deploy runs its file with `docker compose` instead of building one container.

```mermaid
%%{init: {"flowchart": {"nodeSpacing": 24}}}%%
flowchart TD
    start["New commit, Deploy,<br/>a hook or a retry"] --> queue["Queue: one deploy<br/>at a time per app"]
    queue --> vars["Read the repo's GitHub<br/>or GitLab variables"]
    vars --> clone["Clone the<br/>branch tip"]
    vars -->|"rollback, settings<br/>change, restart"| built["Use an image<br/>already built"]
    clone -->|"build filters<br/>or [skip ci]"| skipped["Skipped: the<br/>running container<br/>is untouched"]
    clone --> dockerfile["Detect the project,<br/>write the Dockerfile,<br/>or plan it with Railpack"]
    dockerfile --> build["Build the image"]
    build -->|"build fails"| untouched["Failed: the<br/>running container<br/>is untouched"]
    build --> swap{"Domain, no<br/>volume, tunnel on<br/>host ports?"}
    built --> swap
    swap -->|"yes"| side["New version<br/>starts next to<br/>the old one"]
    swap -->|"no"| usual["Old container<br/>stops, new<br/>one starts"]
    side --> checks{"Stays up 15 s,<br/>healthy, health<br/>URL answers?"}
    usual --> checks
    checks -->|"no"| back["New one removed,<br/>old one runs"]
    checks -->|"yes"| done["Succeeded: domains<br/>routed, last 3<br/>images kept"]
```

1. **Queue.** Each app has its own queue and runs one deploy at a time. A deploy queued while another waits replaces it; the one replaced says **Superseded by a newer deploy**.
2. **Variables.** Gitberth reads the repo's GitHub Actions variables (a GitLab project's CI/CD variables, by scope), and the app's own values in Gitberth win over them; the app's [databases](../guides/databases.md) set theirs over both. If GitHub or GitLab can't be reached, it uses an encrypted copy of the last successful read, and the log says so. `PORT`, `HOST`, `HOSTNAME`, `ASPNETCORE_URLS` and `ASPNETCORE_HTTP_PORTS` from GitHub are ignored, because Gitberth sets where the app listens.
3. **Clone.** A shallow clone of the branch's newest commit, into a work folder in Gitberth's volume. The log names the commit and its author. For a new commit (not **Deploy** or a retry), its message is read for `[skip ci]` and the like, and when the app has build filters, Gitberth fetches the commit the app runs too and lists the files that changed since. A commit they leave out ends here as **Skipped**, before GitHub hears of a build, and the running container isn't touched. See [Skip commits that don't need a deploy](../guides/deploys-and-rollbacks.md#skip-commits-that-dont-need-a-deploy).
4. **Dockerfile or plan.** Your custom Dockerfile when the app has one, else the repo's own Dockerfile, else one Gitberth writes for what it detected (see [How Gitberth builds](../reference/build-detection.md)). It's written outside the clone, so your repo is never changed. When Gitberth finds nothing it knows, or the app's **Build** is **Railpack**, Railpack plans the build instead, in a throwaway container (see [Railpack builds](../reference/railpack.md)). When the app now listens on another port than before, its container port moves with it, unless you set that port yourself. `vercel.json` cron jobs are read here too.
5. **Build.** `docker build` with BuildKit, one build at a time across all apps. The build runs on the host's network with every container on `gitberth` added by name, so a build step can reach `postgres:5432`. In a Dockerfile Gitberth writes, secret values go in as BuildKit secrets, so they're never written into the image's history, and other values as build arguments; a Dockerfile in your repo gets build arguments for the `ARG`s it declares. The image is `gitberth/<app>:<commit>`. **Deploy without the build cache** adds `--no-cache --pull`: every step runs again, and the base images are pulled. A Railpack build runs in gitberth-buildkit, Gitberth's own BuildKit container on the `gitberth` network, with every build-time value as a BuildKit secret; Gitberth then adds its labels and `PORT` to the image. Without the build cache, it runs every step again and looks the tools' versions up again. A build that fails ends the deploy here, and the running container isn't touched.
6. **Swap.** If the app has a domain and can swap without downtime, the new version starts next to the old one (see [Deploys without downtime](#deploys-without-downtime)). Otherwise the old container stops and is renamed `gb-<app>_prev`, and the new one starts as `gb-<app>`. An app that was stopped while the deploy waited isn't started again.
7. **Checks.** The new container has to stay up for 15 seconds: no exit, no restart, not out of memory. A container with a Docker health check has to report healthy, within 60 seconds after that. Then, if the app has a health URL, it has to answer below 400 within 60 seconds.
8. **Done.** Gitberth records the new image and commit, makes the app's domains point at the running container, and keeps the images of the last 3 successful deploys for rollbacks. GitHub or GitLab gets the commit's status (pending since the build started), a preview's pull or merge request its comment, and the [notifications](../guides/notifications.md) you chose go out.

When the checks fail, Gitberth writes the new container's last output into the log, removes it, and starts the previous container again: the deploy ends **Rolled back** with **Rolled back to the previous container.**

A build of a commit whose image is still on the host takes the same tag, `gitberth/<app>:<commit>`: the commit the app runs, built again without the build cache, for a [base image update](../guides/updates.md#base-image-updates) or with other build-time values, or an earlier commit a rollback goes back to. When that deploy doesn't take over (its checks fail, it's cancelled, or something after its build fails), the tag goes back to the image it named before, and the log says so: **gitberth/website:3f2a1c9 names the image the app runs again.** So a settings change, a scheduled restart or a rollback afterwards starts the image that ran, never the one that failed. A Compose app's built services get theirs back the same way, before the release that ran before is brought back. Only if Gitberth's own process is killed in the middle of such a deploy does the tag stay on the new image.

**Rollbacks, settings changes and scheduled restarts** of a Git app are deploys without a build: they skip the clone and build, and start from an image that's already on the host, with the same swap and checks. A rollback goes to the image of the deploy you picked, and is offered only while that image is still on the host. **Start** of a Git app whose container is gone is one too when its last image is still on the host; when it isn't, **Start** runs a full deploy of the branch.

## Deploys without downtime

For an app with a domain, the new version starts next to the old one, and the domain's visitors move to it before the old one stops.

```mermaid
%%{init: {"sequence": {"width": 100, "actorMargin": 24}}}%%
sequenceDiagram
    participant G as Gitberth
    participant N as gb-website_next
    participant T as Tunnel
    participant O as gb-website
    G->>N: Start on 127.0.0.1, on a<br/>spare port from 8100 up
    G->>N: Check that it stays up,<br/>is healthy and opens<br/>its port
    G->>T: Send the domains<br/>to the new version
    T-->>G: cloudflared logs<br/>the new route
    G->>O: Stop the old one,<br/>rename it<br/>gb-website_prev
    G->>O: Start the new version<br/>as gb-website, on<br/>its own port
    G->>O: Check again
    G->>T: Send the domains<br/>back to the app's<br/>own port
    G->>N: Remove it, and<br/>remove<br/>gb-website_prev
```

- The temporary container publishes only the web port, on `127.0.0.1`, where the tunnel reaches it and the LAN doesn't. Other apps only reach it by the app's name once it has passed its checks.
- A new version that fails its checks never interrupts the running one: the log says **The new version didn't pass its checks, so the current one kept running throughout.**
- Gitberth waits up to 20 seconds for cloudflared to log that it runs the changed route. If the tunnel can't be changed, the deploy carries on the usual way.
- People who open the app by its host port, rather than its domain, still see a few seconds' gap.

It's used when domains are on, the app has a domain and is running, cloudflared runs on the host's network, the web port is published (LAN or Host only) and isn't moving with this deploy, and a spare host port is free. **An app with a volume always swaps the usual way**, because two copies writing the same files at once isn't safe. When it can't be used, the log says why, starting with **The swap takes a few seconds of downtime:**.

With [rolling releases](../guides/rolling-releases.md) on, a step comes between the checks and sending the domains to the
new version: Gitberth's edge gives it a share of the visitors for each stage (each version's answers counted apart), and
the old one keeps the rest. After the last stage the steps above go on; a release rolled back sends everyone back to
the old version and removes the temporary container instead. Other apps reach the new version by the app's name only
once everyone goes to it.

## An image update

An app that runs an image updates through the change engine, the same one that recreates any container for a change.

```mermaid
flowchart TD
    update["Update"] --> pull["Pull the tag"]
    pull --> review["Change dialog: what changes, what's kept"]
    review --> create["Create the new container next to the old one"]
    create --> disarm["Turn off the old one's restart policy"]
    disarm --> stop["Stop the old one"]
    stop --> names["Swap names: the old one becomes name_old_id"]
    names --> run["Start the new one"]
    run --> checks{"Stays up or healthy, health URL, LAN answers?"}
    checks -->|"yes"| remove["Remove the old one, keep its volumes"]
    checks -->|"no"| putback["Put the old one back as it was"]
```

1. **Pull.** Gitberth pulls the tag the app follows, before anything else. If the tag moves again during the pull, or the app already runs that image, it stops there and says so.
2. **Review.** The change dialog shows what changes, what's kept and the impact. Nothing changes until you click **Update**.
3. **Recreate.** The steps below, under [The change engine](#the-change-engine), with the new image.
4. **Afterwards.** The image the app ran before stays on the host, for **Roll back**; the one before that is removed once no container uses it and no other app keeps it for its own **Roll back**. The **Updates** card reads the app's status again.

An automatic update runs the same steps without the dialog, in the window set in **Settings › Updates**. See [Image updates](../guides/updates.md).

**A rollback** of an image update takes the same path back: nothing is pulled, the change dialog shows the plan, and the change engine recreates the container on the image the app ran before its last update, with the same checks. Once it's done, there's nothing left to roll back to, and an app set to **Automatically** goes back to **Tell me**. See [Roll back an update](../guides/updates.md#roll-back-an-update).

## A settings change on any other app

For an app that isn't built from Git, each setting applies in the least disruptive way it can. The change dialog tags the lines that don't recreate the container with **Gitberth** or **no restart**:

| How it applies | Settings | What happens |
|---|---|---|
| Gitberth's own data (**Gitberth**) | Name, pinned, **Gather stats**, health URL, update choice, the web port marker | Saved at once. Nothing in Docker changes. |
| In place (**no restart**) | Restart policy, memory, CPU and process limits | Docker changes them in place (`docker update`). When nothing else changes, the button is **Apply, no restart**. |
| Network | Joining or leaving a network, an own LAN address | Instant; nothing restarts. |
| Recreate | Everything else: image, command, environment, ports, volumes, health check, labels, logging and the advanced settings | The change engine recreates the container. |
| Compose | Anything that needs a recreate, on a container Docker Compose manages | Gitberth gives the lines for the Compose file and the command to run, and changes nothing itself. |
| No container | Any setting, while the app has no container | Saved, and used when the container is created. |

### The change engine

When a container has to be recreated, for a setting, a port or an update:

1. **Preflight.** Gitberth checks the change, that the temporary names are free, and that new host ports are free (it binds them for a moment to be sure).
2. **Create.** The new container is created next to the old one, without a restart policy yet. A setting Docker refuses fails here, while nothing has stopped.
3. **Disarm.** The old container's restart policy goes to "no", so nothing starts it next to the new one.
4. **Stop.** The old one stops, with its own stop signal and timeout: 60 seconds for a database without one of its own, Docker's 10 seconds for anything else.
5. **Swap names.** The old one becomes `<name>_old_<id>`, and the new one takes the name.
6. **Start and check.** The new one starts and has to stay up for 15 seconds, or report healthy when it has a health check, publish every port, answer its health URL if it has one, and answer at its LAN address (checked from the host) if the old one answered there.
7. **Finish.** It gets its restart policy, and the old container is removed, never with its volumes.

If a step fails, each one has its undo: the old container comes back as it was, with its name and restart policy, and the dialog says **Not applied: … runs as before**. A stopped container is recreated stopped, and its original is kept until the new one's first start passes the same checks.

Gitberth writes each step down as it goes. If Gitberth restarts in the middle of a change, it finishes or undoes it when it starts again; when it can't tell which, the app's page asks you with **A change is waiting for you**.

**What stays and what changes.** The new container keeps the old one's name, image (unless the change is the image), command, environment, volumes (anonymous ones too), networks with its names and fixed IPs, restart policy, limits, health check and hostname. Its container ID, start time, restart count and log so far change. Files it wrote outside its volumes are lost, and the dialog names them.

## A settings change on a Git app

A Git app's settings (and a Compose app's variables and ports) are saved in Gitberth first, then made live:

- **Restart policy, memory and CPU** change at once, without a restart.
- **Most other settings** (environment, ports, volumes, health check) apply with a deploy without a build, through the same swap and checks as a deploy. **Save for next deploy** keeps them for later instead, and the app shows **Saved, not live yet** with **Apply now**.
- **Settings that change the build** (branch, folder, build settings, build-time variables) need a new build: **Rebuild and deploy**.

## A deploy to a Proxmox server

An app on a [Proxmox VE server](../guides/proxmox-servers.md) is built or pulled on this host as above. Then Gitberth
adds its agent to the image, ships the result to the server as a template, makes the app's new container there, stopped,
and swaps it in: the old container shuts down cleanly, the app's volumes move to the new one, and the new one starts and
is checked (its address on the LAN, its agent, its web port, its health check and health URL). The app is down for those
few seconds, with the down page on its domains, and keeps its address. If the new container fails its checks, the old
one comes back with its volumes, and stays as it was.

Every settings change of such an app is made live this way, by a deploy: its memory and CPUs too, which its container
takes when it's made. What its server can't run yet is refused before anything is built. See
[What a deploy does](../guides/proxmox-servers.md#what-a-deploy-does).

## Related

- [Deploys and rollbacks](../guides/deploys-and-rollbacks.md)
- [Proxmox VE servers](../guides/proxmox-servers.md)
- [Image updates](../guides/updates.md)
- [Networking](../guides/networking.md)
- [Architecture](architecture.md)
