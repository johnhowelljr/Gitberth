# App settings

Every setting on an app's **Settings**, **Environment** and **Network** tabs, field by field, in the order the page shows
them, and the uptime check on its **Overview**. Each entry says what the setting does, its default, and when you'd change
it. To learn how to edit and apply settings, see [Change settings](../guides/manage-apps.md#change-settings).

Which sections an app has depends on where it comes from: a Git app has **Source**, **Build and start** and **Previews**, an app that runs an
image has **Image**, a [Compose app](../guides/compose-apps.md) has **Compose** in place of the container's own sections,
and a [preview](../guides/previews.md) has no **Settings** tab at all (its parent's settings are its own).

![An app's Settings tab, with the section list on the left](../images/app-settings.webp)

## How changes apply

Nothing changes until you apply it with the bar at the bottom of the page. The **Applies** column below says what
applying does:

| Applies | Meaning |
|---|---|
| At once | Gitberth's own data. Saved when you apply; nothing restarts. |
| Live | Changed on the running container with `docker update`. No restart. |
| Recreate | The container is recreated with the new setting. For a Git app, a deploy without a build does it. |
| Build | Git apps: saved, and the next deploy builds the app with it. |

A container that Docker Compose made takes **Live** changes in place; anything else gives you the lines for its Compose
file. Gitberth's own container shows its settings, and every change gives the lines for its Compose file. An app on a
Proxmox server takes every change at its next deploy: see [An app on a Proxmox server](#an-app-on-a-proxmox-server).

## Settings tab

The list on the left jumps to each section, with a dot by any section that has unsaved changes. **Environment** opens the
Environment tab, and **Ports and networks** opens the Network tab.

### General

How the app shows up in Gitberth. Nothing here restarts it.

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Name** | What Gitberth calls the app everywhere. The container keeps its own name, so other containers still reach it by it. | The name it was created with, or the container's name | At once |
| **Health URL** | A path, starting with `/`, that a new container must answer (with a status below 400) before it takes over from the old one, after a deploy or a change. Shown for Git apps and apps with a web port. Set it when "it started" isn't enough to know the app works. | None | At once |
| **Pinned** | Shows the app in the sidebar and on the dashboard. | Off | At once |
| **Gather stats** | Reads its CPU, memory and network every 5 seconds and keeps 6 hours, for the Health page and the Overview charts. Turn it off for a container you don't care about. | On | At once |
| **Notifications** | Whether [notifications](../guides/notifications.md) tell about this app: its deploys, crashes and health check. Off leaves it out, wherever Settings › Notifications sends them. | On | At once |

Under them, **Runs on** says where the app runs, once **Settings › Engines** has a Proxmox server: **this host**, or the
server's name. An app on this host has **Move to a server**, which moves it there with its data (its volumes, its Postgres
and its Redis), after a dialog that says what happens first: it's down while its data is copied, it gets its own address
on your LAN, and the address it had here stops answering. An app on a server has **Move…**, back to this host (its data
into volumes and databases of its own here, reached on a port of this host) or onto another server (its network card
its own, so it may get the same address). See [Moving an app](../guides/proxmox-servers.md#moving-an-app).

### Source

Git apps only: where the code comes from and how it's built. The section names the repository and what Gitberth last
detected. The app's image is built from the repository, so it has no **Image** field.

![An app's Settings tab, Source section: its repository, branch and subfolder, Deploy on push, and Build's three ways, Detect automatically chosen, Railpack and Custom Dockerfile](../images/app-settings-build.webp)

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Branch** | The branch Gitberth builds and watches. | The branch you picked when you added the app | Build |
| **Subfolder** | The app's folder in the repository. Leave it empty for the repository's root. | Empty | Build |
| **Deploy on push** | A new commit on the branch deploys by itself. Turn it off to deploy only with **Deploy**. | On | At once |
| **Base image updates** | What a new build of an image its Dockerfile starts from (`FROM node:22-alpine`) does: **Rebuild** builds the commit it runs again with it, in the hours set in **Settings** › **Updates**; **Tell me** shows **Base image update: …** on its page and the dashboard, with a **Rebuild** button, and sends a notification; **Off** checks nothing until you press **Check now**. An uploaded app has it too; a preview follows its app's. See [Base image updates](../guides/updates.md#base-image-updates). | **Base image updates of new apps** in **Settings** › **Updates** (**Tell me** unless changed); **Tell me** for apps from before | At once |
| **Vercel's variables** | Sets `VERCEL_URL`, `VERCEL_GIT_COMMIT_SHA` and the rest. See [Variables Gitberth sets](../guides/environment-variables.md#variables-gitberth-sets-like-vercel). | On | Build |
| **Build** | **Detect automatically** generates the Dockerfile on every deploy (or uses the repository's own); when it finds nothing it knows, Railpack builds the app. **Railpack** always builds with [Railpack](railpack.md), from the repository's `railpack.json` and the app's `RAILPACK_` variables; the repository's Dockerfile isn't used. **Custom Dockerfile** uses the one you write here. | **Detect automatically** | Build |
| **Dockerfile** | With **Custom Dockerfile**: your Dockerfile. Keep the `# gitberth:build-args` and `# gitberth:volumes` lines; Gitberth fills them in. | The generated one | Build |
| **Project to run** | .NET only: which project of the solution runs, such as `src/MyApp/MyApp.csproj`. | The one Gitberth picked | Build |
| **Watch paths** | Build filters, one pattern per line, like a `.gitignore`: a new commit deploys by itself only when it changes a file one of these matches. An app in a subfolder offers **Watch website/** to fill in its folder. | Empty: any file | At once |
| **Ignored paths** | A new commit whose changed files all match these doesn't deploy by itself, such as `*.md` and `docs/`. | Empty | At once |
| **Ignored build step** | One command, as Vercel's Ignored Build Step: run before a new commit deploys by itself, in the app's folder; exit 0 skips the commit, any other exit builds it. A `vercel.json` `ignoreCommand` is used in its place, and a line under it says so. | Empty: none | At once |
| **Wait for checks before going live** | **Off**, **All checks** or **These checks** (their names, one per line): a new commit that deploys by itself is built, then waits for its checks on its Git host (your CI) before it goes live; one that fails, or isn't done in time, ends the deploy **Failed** and the running version stays. Not for an app on a plain Git server. See [Wait for checks before going live](../guides/deploys-and-rollbacks.md#wait-for-checks-before-going-live). | **Off** | At once |
| **Previews wait too** | With **Wait for checks**: a preview's new commit waits for its checks as well. | Off | At once |
| **Give up after** | With **Wait for checks**: the minutes a deploy waits for its checks before it ends **Failed**, 1 to 720. | 60 | At once |
| **Rolling releases** | **Off**, **Automatic** or **By hand**: a new version that passed its checks gets a share of the domains' visitors for each stage, then everyone, or it's rolled back. Production only, for an app without a volume whose domain goes through Gitberth's edge. See [Rolling releases](../guides/rolling-releases.md). | **Off** | Next deploy |
| **Stages** | With **Rolling releases**: each stage as `percent:minutes`, up to 4, shares rising from 1% to 99% (`10:5, 50:10`); after the last, everyone. | `10:5` | Next deploy |
| **Roll back by itself** | With **Rolling releases**: rolled back when the new version's share of server errors is at least 5% and 3 times the running one's, after 20 requests and 5 errors. | On | Next deploy |

When Railpack builds the app (its **Build** is **Railpack**, or it's **Detect automatically** and Railpack built it last
time), the section says **Railpack 0.46.1 builds it, from the repository's railpack.json and the app's RAILPACK_
variables.**, with a link to [How Gitberth runs Railpack](railpack.md#how-gitberth-runs-it), and has no **Dockerfile** or
**Project to run**.

A commit the build filters leave out, that the ignored build step skips, or whose message says `[skip ci]`, ends
**Skipped** and the app keeps running its version; **Deploy** still builds it. When the last production build's
`vercel.json` turns off automatic deploys (`git.deploymentEnabled`), a read-only line says which branches, like
**vercel.json: main doesn't deploy by itself**. A pattern starting with `!` gives back what an earlier one took, and each field takes at most 50
patterns of at most 200 characters. See [Skip commits that don't need a deploy](../guides/deploys-and-rollbacks.md#skip-commits-that-dont-need-a-deploy).

### Build and start

Git apps only, not Compose apps (whose file says how each service is built) or previews (which take their parent's):
how the app is installed, built and started where its repository doesn't say, like a host's build settings. Leave a
field empty and Gitberth works it out as usual (see [How Gitberth builds each kind of project](build-detection.md)).
Saved with the page's other changes: the next deploy builds with them.

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Install command** | Installs the dependencies in place of the command Gitberth picks from the lockfile, such as `npm ci`. Used for Node.js apps, and by Railpack. | The lockfile's | Build |
| **Build command** | Builds the app in place of its build script, such as `npm run build`. Used for Node.js apps, and by Railpack. | Its build script | Build |
| **Start command** | Starts the app in place of the command Gitberth finds, in any language, such as `node server.js`. A shell runs it, and the app should listen on `$PORT`. | Detected | Build |
| **Output folder** | The folder a site's build writes, from the app's folder, such as `dist`. | The framework's | Build |
| **Framework** | Under **More**. The framework, in Vercel's names (`nextjs`, `vite`, `astro`). It picks the prefix of the variables a front end is built with, like `NEXT_PUBLIC_`. | Detected | Build |
| **Dockerfile** | Under **More**. Builds with this Dockerfile of the repository's, as it is, such as `docker/Dockerfile`, from the app's folder. A deploy stops when it isn't there. | Detected | Build |
| **Process** | Under **More**. Starts the app with this line of its folder's Procfile, in any language: `worker` runs the `worker:` line. | `web` | Build |
| **Node version** | Under **More**. The Node.js major version, such as `22`, when the repository pins none (`engines.node`, `.nvmrc` or `.node-version`). | Gitberth's default | Build |

**More** shows the last four, and they show by themselves when one has a value. Each field is one line of at most
1,000 characters, with no control character (a tab, say), and the output folder and the Dockerfile are inside the app's
folder. The same goes for the commands and folders the repository's files give (below): a deploy stops, and says which
one, when one has a line break or another control character in it, since it goes on a line of the Dockerfile.

The repository's own files win:

- A `vercel.json` in the app's folder that sets `installCommand`, `buildCommand`, `outputDirectory` or `framework`, and a
  `netlify.toml` that sets a build `command` or a `publish` folder (see [Netlify's files](build-detection.md#netlifys-files)),
  are used in place of the fields.
- A Dockerfile of the repository's says how the app is built and started, so **Start command** and **Process** aren't
  used with it: the deploy log says so. Use [Command](#command) to start it another way. **Command** wins over the start
  command too.
- **Process** runs the Procfile's line for that process, in any language, and a **Start command** wins over it. A deploy
  stops, and says why, when the app's folder has no Procfile or the Procfile has no such line; but `web` with no Procfile
  at all starts the app as Gitberth detects it.

With **Build** set to **Custom Dockerfile**, your Dockerfile says how the app is built and started: the section says so,
and the fields are used only under **Detect automatically** or **Railpack**. Railpack gets the three commands as
`RAILPACK_INSTALL_CMD`, `RAILPACK_BUILD_CMD` and `RAILPACK_START_CMD`, unless the app sets one of those variables itself
(see [Railpack builds](railpack.md)). The deploy log has a line for each field used, like **Starts with the start command
in its build settings**.

An app that came in with [Move in](../guides/move-in.md) gets them from its host: the review's **Build and start**
fields, and the framework, Dockerfile, process and Node version the host had. It can also bring the routing made in its
host's dashboard (Vercel's redirects and rules, a Render static site's): it's used while the repository has no
`vercel.json` or Netlify files of its own, and isn't shown here.

### Compose

[Compose apps](../guides/compose-apps.md) only: a Git app deployed with Compose has this section after **Source** (its
**Build** field is the Compose file's then), and an inline Compose app has it in place of **Image**. Saved on its own with
**Save and deploy**, which says what changes first (**New: …**, **Removed, with their containers (their volumes stay):
…**) and then deploys; **Undo** drops the edits. A Compose app has no **Command**, **Volumes**, **Resources**, **Health
check**, **Labels**, **Logging** or **Advanced** section, and **Restart** has only the scheduled restart: those are its
Compose file's, service by service.

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Compose file** | A Git app's: the file's path in the app's folder, such as `compose.yaml`. An inline app's: the whole file, as `docker compose` reads it; `${NAME}` takes the app's variables. Saving shows the services that come and go. | The file it was created from | **Save and deploy** |
| **Web service** | The service whose container is the app's: its domains, LAN port, health URL, logs and uptime checks. The others stay inside the app. | The one that publishes a web port | **Save and deploy** |
| **Put every service on Gitberth's network** | Every service joins Gitberth's shared network too, with no name of its own there, so a worker or a cron service reaches the app's database server and other apps by name. Off: only the web service, as the app's name. Its previews follow it. | Off | **Save and deploy** |

### Previews

Git apps only: a preview of each pull request, or branch, as an app of its own. Saved on its own with **Save previews**;
nothing here restarts the app. See [Preview deployments](../guides/previews.md).

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Previews** | **Off**, **Pull requests**, or **Pull requests and branches** (a branch once it gets a new commit). Turning them off removes the previews, after asking. | **Off** | At once |
| **At most running** | How many previews run at once (1 to 20). More wait, and start when one goes. | 3 | At once |
| **Remove after (days without a new commit)** | A preview with no new commit for this long is removed (1 to 365). | 7 | At once |
| **Also pull requests from forks** | Previews pull requests from other people's copies of the repo. Their code is built and run on this server, without added capabilities, security options, sysctls or GPUs (no preview gets the host's devices or privileged mode). Turning it off removes their previews, and turns off **Forks' previews get secrets**. | Off | At once |
| **Forks' previews get secrets** | Shown while forks are on. A fork's preview gets the app's secret variables too: its own, the secret shared ones that reach it, and the repo's; and a copy of production's database when **Each preview's database** says so. Off, it gets the plain ones only and an empty database, and its deploy log names the secrets it wasn't given. See [Forks and secrets](../guides/previews.md#forks-and-secrets). | Off (on for an app that previewed forks before this switch came) | At once: forks' previews that run get their variables again without a build, and an empty database in place of a copy |
| **Protect previews' domains** | Visitors sign in through Cloudflare Access before they reach a preview's domain. | On | At once |
| **Each preview's database** | **None of its own**, **An empty one** or **A copy of production's**: a database and a role of the preview's own on the same Postgres server, made before its first build and dropped with it, for the app's own database and for a variable whose production value is a `postgres://` URL to a server on this host Gitberth can use; and a Redis of its own for an app with one. A copy holds production's personal data too. See [Databases](../guides/databases.md#previews). | **An empty one** | Each preview's next deploy |
| **Previews and environments get extra permissions** | Shown while the app has capabilities beyond Docker's own, security options other than `no-new-privileges`, sysctls or GPUs (or while it's on): its previews and environments get them too, but never a pull request from a fork. Off, they run without them, and the deploy log says so. Only an Owner or Admin changes it. See [Extra permissions](../guides/previews.md#extra-permissions). | Off | At once: the previews and environments that run get their settings again without a build |

**Undo** drops the section's edits. Turning previews off asks first (**Turn previews off?**, **Turn off and remove**),
since it removes them.

### Image

Apps that run an image: what it runs. The section says where the image came from, its ID, age and size, and where its
updates come from.

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Image** | A name and tag, such as `postgres:18`, or a digest. Changing it pulls the new image first, then recreates the app on it; what the old image set is left behind. If the image isn't on the host, **Pull it** appears in the bar. **Choose tag…** beside it lists the image's tags, newest stable first, with the one the app runs marked **Running now**, and puts the one you use in the field (see [Go back to an older version](../guides/updates.md#go-back-to-an-older-version)). | The image it was created from | Recreate |
| **Updates** | **When I ask**: nothing's checked until you ask, and no badge shows. **Tell me**: a badge appears on the app when its registry has a newer image. **Automatically**: Gitberth pulls and recreates it when the tag moves, in the hours set in **Settings** › **Updates**. For an image no registry is known to have, the lines speak of a newer build of its tag on this host instead. Never automatic for a database. See [Image updates](../guides/updates.md). | For an app Gitberth created, **New apps from an image** in **Settings** › **Updates** (**Tell me** unless changed); **When I ask** for an image pinned by digest or ID; never **Automatically** for a database | At once |

### Deploy hooks

Git apps, Compose apps, and apps that run a registry's tag: secret URLs that deploy the app when something calls them,
such as a CMS, a scheduled job or CI. A Git app's hook builds its branch's newest commit again; a Compose app's deploys
its file again with its images pulled anew; an image app's pulls its tag and updates it when the image moved. Saved on
its own; nothing here restarts the app. See [Deploy hooks](../guides/deploy-hooks.md).

| Field or button | What it does | Default | Applies |
|---|---|---|---|
| **New hook's name** and **Create hook** | Makes a hook named for what will call it, like `Contentful`, up to 50 characters, one of each name per app and at most 10 hooks. The new hook shows a `curl` line to try it. | No hooks | At once |
| **On your network** | The hook's URL on Gitberth's own address, with a copy button. | | |
| **From the internet** | The hook's URL on the host name in **Settings** › **GitHub integration**, shown once instant deploys have one. | | |
| **Delete** (bin) | Deletes the hook, after asking. Its URL answers 404 from then on. | | At once |

Each hook also says when it was last used (**Last used 2 h ago**, or **Never used**).

### Release command

Every app but Gitberth itself, its tunnel, previews (which run their parent's) and containers another Compose project
looks after: a command that runs once for each new version, in a one-off container of it, before it takes over. If it
fails, the running version stays. Saved on its own; nothing here restarts the app. See
[Release command](../guides/deploys-and-rollbacks.md#release-command).

| Field or button | What it does | Default | Applies |
|---|---|---|---|
| **Command** | One line, run with `/bin/sh -c` and the app's variables, like `npm run migrate`. Empty: none. | None | From the next new version |
| **Time limit** | Minutes it may run, from 1 to 60. Still running then, it's stopped and the new version doesn't take over. | 10 minutes | From the next new version |
| **Service** | Compose apps: the service whose one-off container runs it. | The web service | From the next new version |
| **Save release command** | Saves the three. **Undo** puts back what's saved. | | At once |

### Config files

Every app but Gitberth itself, its tunnel and previews: files Gitberth keeps for the app and mounts read-only at a path in
its container. Saved on its own. See [Config files](../guides/terminal-and-files.md#config-files).

| Field or button | What it does | Default | Applies |
|---|---|---|---|
| **Path in the container** | Where the app reads it, like `/etc/nginx/conf.d/site.conf`. Not under `/proc`, `/sys` or `/dev`. | | A new path: at the next deploy (Git, uploaded and Compose apps), else with **Review and apply** |
| **Mode** | Its permissions, in octal as `chmod` takes them. | `0644` | At once |
| **Service** | Compose apps: the service whose container mounts it. | The web service | At the next deploy |
| **Secret** | Its contents are never shown again once saved; to change them, write new ones. | Off | At once |
| **Contents** | Up to 256 KiB of text. A change is written over the mounted file, so the app sees it at once; **Restart** is offered. | | At once |
| **Remove** (bin) | Takes it out, after asking: at the next deploy, or with **Review and apply**. | | |

Each file says whether its container has it: **Mounted**, **At the next deploy** or **Review and apply**.

### Databases

Every app but Gitberth itself, its tunnel and previews (whose follow their parent's): a Postgres database, a Redis or file storage of
the app's own, with its connection string in a variable Gitberth sets. Saved on its own; the app takes a change as any
settings change: a Git or Compose app with a deploy without a build, any other app recreated by the change engine. See
[Databases](../guides/databases.md).

| Field or button | What it does | Default | Applies |
|---|---|---|---|
| **Add** | **Postgres**: a database and a role of the app's own on a Postgres server, named after the app, that only it may connect to. **Redis**: a container of the app's own with a password and its data on a volume of its own. **File storage**: an S3 bucket of the app's own (`<app>-files`) on Gitberth's file storage server, with a key that reaches only it; its variables are S3's and the AWS SDK's (see [File storage](../guides/databases.md#file-storage)), and one app has one. Not for an app on a Proxmox server. | **Postgres** | |
| **Server** | Postgres: the server it goes on, among those Gitberth can use (**· default** marks the default). With none, a **No Postgres server for it yet** box links to **Settings › Databases**. | The default in **Settings › Databases** | |
| **Container** | Redis: its container's name, the app's container with `_redis` added (`gb-website_redis`). Read-only. | | |
| **Variable** | The variable its connection string goes in. Says when it takes the place of the app's own value or a GitHub variable: Gitberth's value wins. | `DATABASE_URL`, `REDIS_URL` | |
| **Add database** | Makes it and sets the variable. | | At once, then the app takes it |
| **Copy connection string** | Copies the URL with its password; the page never shows it. File storage has **Copy variables** instead: its variables as a `.env` file has them, secret key included. | | |
| **Anyone can read its files** | File storage: anyone on the LAN reads a file without a key at the bucket's address and the file's name (never lists or writes); off, only the app's key and its presigned URLs do. | Off | At once; the app isn't deployed |
| **Import data** | A Postgres database on this host: copies another Postgres database into it, from its connection string or an uploaded dump. One that holds something is emptied first only with **Replace what's there**, a copy of it kept. See [Import data](../guides/databases.md#import-data). | | At once |
| **Remove** (bin) | **Keep the data**: the variable goes, and the database stays where it is (a Postgres database on its server, a Redis's data in its volume); click **Remove it**. **Delete the data**: it's dropped too, once its name is typed in; click **Delete it**. A database Gitberth didn't make is only ever kept. File storage goes with its files, once its bucket's name is typed in. | | At once, then the app takes it |

Each database shows its kind, name, server and size, its **Variable**, where it's **Reached at** (and as which role), and
when it was **Made** (**By Gitberth**, or **Taken over**: Gitberth never deletes a taken-over one's data).

### Command

Leave a field empty to use the image's own value, which shows greyed.

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Entrypoint** | The program the container runs. | The image's | Recreate |
| **Command** | The arguments it runs with, or the command when the image has no entrypoint. A secret in it, such as `cloudflared`'s `--token`, is shown masked; edit around it and it's kept. | The image's | Recreate |
| **Working directory** | The folder it starts in. | The image's | Recreate |
| **User** | The user it runs as. | The image's, else `root` | Recreate |

### Volumes

Storage that outlives the container. Recreating never deletes a volume.

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Volume or folder** | A named volume, a folder on the host (a full path such as `/srv/data`), or a temporary one in memory. An unnamed volume Docker made shows as **anonymous** and keeps its data. | None | Recreate |
| **Path in the container** | Where it's mounted, such as `/data`. | | Recreate |
| **read and write** / **read-only** | Click to switch. | **read and write** | Recreate |

**Named volume**, **Host folder** and **Temporary (tmpfs)** add a row. Add a volume for any data that must stay: without
one, what the app writes goes when the container is recreated. A volume that's new to a deployed app is given to the user
the app runs as, and gets the files the app kept in that folder: see
[A new volume](../guides/deploys-and-rollbacks.md#a-new-volume).

A Git app's named volume is called `gb-<app>-<name>`, so one app's name can spell another's: `test-data` on `website`
and `data` on `website-test` are both `gb-website-test-data`. Gitberth refuses to save a named volume whose name another app has
already, or that one of the app's [previews](../guides/previews.md) would then share with another app.

### Restart

| Field | What it does | Default | Applies |
|---|---|---|---|
| **When it stops** | Docker's restart policy. **Never**: Docker doesn't start it again after a crash or a host reboot. **On failure**: it comes back after a crash, but not after a reboot or if you stop it. **Unless stopped**: it comes back after a crash or a host reboot, but stays down if you stop it. **Always**: like **Unless stopped**, and it also comes back after you stop it, once Docker restarts. With **Never** or **On failure**, a crash Docker doesn't start again is started by Gitberth, up to 4 times, and so is a stop with a host reboot (see [When an app stops by itself](../guides/health-and-monitoring.md#when-an-app-stops-by-itself)); an app you stopped stays down. | **Unless stopped** for an app Gitberth created | Live |
| **Tries before it gives up** | With **On failure**: how many times Docker restarts it. 0 tries for ever. | 0 | Live |
| **Scheduled restart** | **Off**, or **Every** so many **minutes**, **hours** or **days**, counted from when it last started. From 5 minutes to 365 days. The help under it says what a restart does to this app: a Git app is recreated with a deploy's checks, anything else gets `docker restart`. See [Scheduled restarts](../guides/scheduled-jobs-and-restarts.md#scheduled-restarts). | Off | At once |

### Resources

Limits stop one app from starving the others.

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Memory limit** | The most memory it may use, in **MiB** or **GiB**, at least 6 MiB. Empty for no limit. A Java app sizes its heap from it. | No limit | Live |
| **CPU limit** | How many of the host's CPUs it may use, such as `0.5` or `2`; the field says **of N CPUs**. Empty: it may use every core. | No limit | Live |
| **Shared memory** | The size of `/dev/shm`, in MiB. Databases and browsers use it. | Docker's 64 MiB | Recreate |
| **CPU priority** | **Low**, **Normal** or **High**. Only matters when the host is busy. | **Normal** | Live |
| **Process limit** | How many processes it may run. Empty for no limit. | No limit | Live |

### Health check

Docker runs the check inside the container and marks it healthy or not. Gitberth waits for healthy after a change or a
deploy, and the Health page marks when it starts failing.

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Check** | **Image default** (the image's own `HEALTHCHECK`, if it has one), **Command** (one of your own), or **None**. | **Image default** | Recreate |
| **Command** | With **Command**: run by the shell inside the container; it passes when it exits with 0. For example `curl -fsS http://localhost:3000/health \|\| exit 1`. | | Recreate |
| **Every** | Seconds between checks. | 30 | Recreate |
| **Timeout** | Seconds a check may take. | 30 | Recreate |
| **Retries** | Failed checks in a row before it's unhealthy. | 3 | Recreate |
| **Grace period** | Seconds after it starts during which failures don't count. | 0 | Recreate |

### Health alerts and restarts

The app's own [health alerts](../guides/health-and-monitoring.md#health-alerts) and whether Gitberth restarts it when it [turns unhealthy](../guides/health-and-monitoring.md#when-an-app-turns-unhealthy). Every app has it, Compose apps and Gitberth itself too. Kept by container name and saved with **Save alerts and restarts**: nothing in the container changes.

| Field | What it does | Default |
|---|---|---|
| **Alerts** | **Gitberth's defaults** (Settings › Health alerts), **Its own** (the four numbers below), or **Off**. | **Gitberth's defaults** |
| **CPU above**, **For**, **Memory above**, **For** | With **Its own**: the app's line, 10 to 100% and 1 to 60 minutes. | 90% for 10 min, 90% for 5 min |
| **Restart it when it turns unhealthy** | Gitberth restarts it when Docker says it's unhealthy, at most 3 times in an hour, while Settings › Keep apps running has it on. Never for Gitberth itself. | On |

### Labels

Notes on the container that other tools read, such as Traefik, Watchtower or Homepage. Each label is a row with its value;
**Add label** adds one. Labels starting with `gitberth.` are Gitberth's own, and `com.docker.compose.` ones are Compose's:
both are shown locked. The image's own labels are listed underneath, read-only. Applies: Recreate.

### Logging

Where the container's output goes. The **Logs** tab reads it either way.

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Driver** | **The host's default**, `json-file`, `local`, `journald`, `syslog` or `none`. | **The host's default** | Recreate |
| **Options** | `key=value`, one per line, such as `max-size=10m` and `max-file=3` for `json-file`. | None | Recreate |

### Advanced

Everything else Docker can set. Most apps never need these. Every field here applies with a recreate.

| Field | What it does | Default |
|---|---|---|
| **Hostname** | The container's host name. | Docker's own |
| **Stop signal** | The signal Docker sends to stop it. | The image's, else `SIGTERM` |
| **Stop timeout** | Seconds Docker waits after the stop signal before it kills the container. | 10 |
| **Network mode** | **Its networks**, **The host's** (it uses the host's network directly, with no ports of its own) or **None**. A Git app always runs on its networks. | **Its networks** |
| **Init process** | Runs a small init process that reaps zombie processes and passes on signals. | Off |
| **Privileged** | Gives the container full access to the host's devices. A [preview](../guides/previews.md) never gets it, nor the app's **Devices**. | Off |
| **Read-only root** | Makes the container's own files read-only; only volumes are writable. | Off |
| **Terminal (TTY)** | Gives it a terminal. | Off |
| **Capabilities added** / **Capabilities dropped** | Linux capabilities, such as `NET_ADMIN`. | None |
| **DNS servers** | DNS servers it uses instead of the host's. | The host's |
| **GPUs** | `all`, a number, or `device=0,1`. | None |
| **Extra hosts** | `host:ip`, one per line, added to its `/etc/hosts`, such as `homelab:192.168.50.10`. | None |
| **Devices** | `host path:container path`, one per line, such as `/dev/dri:/dev/dri`. | None |
| **Ulimits** | `name=soft:hard`, one per line, such as `nofile=65536:65536`. | None |
| **Security options** | One per line, such as `no-new-privileges`. | None |
| **Sysctls** | `key=value`, one per line, such as `net.core.somaxconn=1024`. | None |

### Remove

**Remove …** removes the app. A Git app's container goes with its deploy history; its images and volumes go only if you
tick them. A Compose app's whole project goes (`docker compose down`), its named volumes and images only if you tick them. Any other app's volumes stay unless you tick them. See [Remove an app](../guides/manage-apps.md#remove-an-app).
Gitberth's own container has no **Remove** section.

## Environment tab

The app's environment variables. See [Environment variables](../guides/environment-variables.md) for how to use them.

| Part | What it does | Applies |
|---|---|---|
| **Name** / **Value** | Each variable the container gets. Change a value in place; a new row takes a name too. | Recreate |
| **Secret** (lock) | Masks the value wherever it's shown. Always on for names and values that look secret. Off, and can't be turned on, for a Git app's `RAILPACK_` variable, which Railpack writes into its plan and the image: one that holds a password isn't saved, and the secret goes in a variable of its own, written as `$NAME` in the setting (see [Railpack's settings](railpack.md#settings)). | At once |
| **Build time** (wrench) | Git apps: passes the variable to the image build too. Always on, and can't be turned off, for a `RAILPACK_` variable: it configures [Railpack's build](railpack.md#settings). | Build |
| **All deploys** / **Production** / **Previews** / an environment's name | Git apps: which deploys get the variable: every one, production, previews, or one of the app's [environments that last](../guides/environments.md#variables) (staging). One name can have a value for each; a **Production**, **Previews** or environment's one wins over **All deploys**. See [Environments](../guides/previews.md#environments). | Recreate (production), or the previews' or environment's next deploy |
| **N from the image** | The image's own variables, folded. Edit one to make it the app's own. | Recreate |
| **Add variable**, **Paste .env** | Add one variable, or several from `.env` lines. | Recreate |
| **Shared variables** | The [shared variables](../guides/environment-variables.md#shared-variables) that reach the app: every app's, and the ones it picks here (**Pick a shared variable…**, **Use it**; the cross lets one go). Each says how it does: used, **Its own wins** (the app's own variable of the same name, tagged **Wins over shared**), **Its database's wins**, **Previews only**, or **For previews** (a **Production** value of the same name wins in production). **Not live yet** says what changed, with **Apply** (**Apply now** or **Build and deploy** for a Git, upload or Compose app). Any other app's row of one Gitberth put in its container says **Shared**. | Apply |
| **Stored in GitHub**, **Stored in GitLab** | Git apps: the repository's GitHub variables, or the GitLab project's CI/CD variables with their scope (**Every deploy (\*)**, **Production (production)**, **Previews (preview/\*)**). **Save to GitHub** (**Save to GitLab**) and delete act there at once; the app gets them with its next deploy. **Open in GitHub** opens their page. | Next deploy |
| **Set by Gitberth, like on Vercel** | Git apps: the variables Gitberth adds, read-only. Turned off with **Vercel's variables** in **Source**. | |
| **Set by Gitberth from its databases** | The variables the app's [databases](../guides/databases.md) give it, with where each comes from, read-only. For a Git or Compose app they win over a value of the same name above (tagged **Replaced by Gitberth**) and over GitHub's; any other app's row of one says **Set by Gitberth**. A Compose app's come in parts too (`DATABASE_URL_HOST` …). | |
| **Set by Gitberth: where it's reached** | Apps installed from a [template](../guides/templates.md): `APP_URL`, `APP_HOST`, `APP_SCHEME` and `APP_HTTPS`, from its main domain or its LAN address, read-only. A variable of the same name above wins, tagged **Yours above**. | Each deploy |

A [Compose app](../guides/compose-apps.md)'s variables are what its Compose file's `${…}` are filled with: Gitberth writes
them to the project's `.env` too, so `env_file: .env` takes them. A service gets one only when the file passes it on
(`environment:` or `env_file:`). A change applies with a deploy without a build.

## Network tab

How the app is reached. The diagram at the top, **How … is reached**, draws every way in, as Docker and the tunnel have it
now. [Networking](../guides/networking.md) and [Domains](../guides/domains.md) explain these in depth.

![An app's Network tab, with how it's reached: from the internet through Cloudflare, from your LAN, and on the gitberth network](../images/app-network.webp)

### Ports

| Column | What it does | Default |
|---|---|---|
| **Web** | Marks the web port: the one **Open**, domains, the health URL and scheduled jobs use. Moving it restarts nothing. | The first web port Gitberth found |
| **Container port** | The port the app listens on inside the container. | From the image, the paste, or detection |
| **Protocol** | **TCP** or **UDP**. | **TCP** |
| **Access** | **Internal**: not published; containers on its networks reach it by name. **LAN**: every device on your network, at this host's address and the host port. **Host only**: programs on the host itself (`127.0.0.1`), like the Cloudflare tunnel. | **LAN** for a new app |
| **Host port** | The port on the host. It says as you type whether the port is free, and who has it if not. | The container port when it's free, else the next free one above it |
| **Address** | The address this gives, with a copy button. | |

**Add port** adds a row. The bar at the bottom applies a change: **Save** when nothing restarts, **Apply** for a Git app
(a deploy without a build), or **Review and apply** for any other app (a recreate, through the change dialog). A Git app
also offers **Save for next deploy**. A container Compose manages gets the lines for its Compose file instead.

### Domains

The app's domains, through the Cloudflare tunnel, once domains are turned on in **Settings** › **Domains (Cloudflare)**.
Type a domain such as `app.example.com` and click **Add domain** (or **Add domain and publish** when the web port is
**Internal**). Each domain shows **Live**, **Not working** or **Down page**, with **Make main**, **Serve every path**,
**Point it here** or **Fix** when they apply, a button that previews its down page, and a button to remove it. See
[Domains](../guides/domains.md).

A zone's apex (`example.com`) and its `www` name have a switch under them, **Redirect www.example.com here** (or
**Redirect example.com here**): the other name answers with a `308` to this domain. It's off until you turn it on. See
[www and the apex](../guides/domains.md#www-and-the-apex). An app whose `vercel.json` has routing and that runs its own
server (or a Compose app's web service) says that its rules apply on these domains, through Gitberth's edge. When nginx
refuses them, the card shows **vercel.json's rules are left out** with nginx's words instead: see
[When nginx refuses an app's rules](../guides/domains.md#when-nginx-refuses-an-apps-rules).

#### Down page

At the foot of the **Domains** card, once the app has a domain.

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Down page** | While the app can't be served (stopped, its container down, a deploy replacing it, or its protection not applied yet), its domains show a clean "temporarily unavailable" page instead of Cloudflare's error. See [The down page](../guides/uptime-and-status-page.md#the-down-page). | On | At once, saved on its own |
| **Message** | A sentence of yours on the down page, up to 280 characters, like "Back by 9:00 UTC." A protected domain's down page leaves it out. **Save message** saves it. | None | At once, saved on its own |

#### Gitberth's edge

Under the down page, once the app has a domain.

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Through Gitberth's edge** | The tunnel sends the app's domains to Gitberth's edge, which passes every request on to it and counts its visits. Off, they go straight to the app (for one that needs gRPC or HTTP/2 to it), and nothing is counted. When Gitberth keeps the app off the edge, the card says why. See [Every domain goes through Gitberth's edge](../guides/networking.md#every-domain-goes-through-gitberths-edge). | On | At once, saved on its own |
| **Count visits** | The edge counts the app's requests, page views and visitors. Off, it records nothing of its requests. See [Analytics](../guides/analytics.md). | On | At once, saved on its own |

### Protection

Who may open the app's domains. A preview's card says it follows its app's. See [Password protection](../guides/protection.md).

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Protection** | **Off**, **Password** (Gitberth's edge asks visitors for it, on a page at the app's own address) or **Cloudflare Access** (an emailed code, as the Domains card's **Protected** switch). Choosing one turns the other off. | Off | On **Save protection** |
| **Applies to** | **Production and previews**, **Previews only** or **Production only**. An app that isn't deployed from a repo has only its own domains. | Production and previews | On **Save protection** |
| **Password** / **New password** | At least 8 characters; Gitberth keeps only its hash. A new one signs every visitor out; empty keeps the one it has. | None | On **Save protection** |
| **Signed in for (days)** | How long a visitor stays signed in on one browser, 1 to 365. | 30 | On **Save protection** |
| **Share links** | **Make a share link** for one of its protected addresses, for 1, 7 or 30 days or until revoked; the list says who made each and when it was last used, copies it again, and **Revoke** stops it. | None | At once |
| **Bypass for automation** | **Make a secret** for scripts and test runs (the `x-vercel-protection-bypass` header); **Show** shows it, **Make it again** replaces it. | None | At once |

### Firewall

Rules Cloudflare applies to the app's domains (and the other names of their www redirects), as Gitberth's own rules in your zones there. Not for a preview. It needs Gitberth's Cloudflare token to have **Zone › Zone WAF › Edit** and **Zone › Config Rules › Edit**. Above the fields, each zone of the app's domains says **In place**, **Not yet** or **Can't change**; **Check again** reads Cloudflare again. See [Firewall](../guides/firewall.md).

| Field | What it does | Default | Applies |
|---|---|---|---|
| **Blocked countries** | Countries whose visitors get Cloudflare's block page: type a name or a code. Tor (T1) and Unknown (XX) too. | None | On **Save firewall** |
| **Rate limit** | **Off** or **On**: so many **requests** per visitor's address **per** 10 seconds to an hour, **then blocked for** 10 seconds to a day. Cloudflare's Free plan can't limit one domain. | Off (100 per 10 seconds, then 1 minute, once on) | On **Save firewall** |
| **Blocked addresses** | Addresses and ranges (`203.0.113.7`, `198.51.100.0/24`, `2001:db8::/32`), one per line, up to 200, that get the block page. | None | On **Save firewall** |
| **Allowed addresses** | Addresses and ranges that always get through: the blocks, the rate limit and under attack skip them. | None | On **Save firewall** |
| **Under attack** | Cloudflare's "I'm Under Attack" check on the app's domains: a few seconds' browser check for every visitor. | Off | On **Save firewall** |

### Networks

The Docker networks the container is on, with the names other containers use to reach it there, its IP address, and
who else is on each. **Join a network…** with an optional extra name, then **Join**, adds one; it's instant and restarts
nothing. **Leave…** asks first. See [Networking](../guides/networking.md).

### Own LAN address

An address of the app's own on your LAN, once own LAN addresses are turned on in **Settings** › **Own LAN addresses**.
Choose **Off**, **Automatic** (the next free address of the block) or **Static** (one you type), and click **Apply**. It's
instant and restarts nothing. **Change** and **Remove…** change it later. See [Networking](../guides/networking.md).

![An app's Network tab with an own LAN address on](../images/own-lan-address.webp)

## Overview tab: Uptime

The **Uptime** card on the app's **Overview** checks the app from outside, the way a visitor reaches it. See
[Uptime checks](../guides/uptime-and-status-page.md).

| Field or button | What it does | Default | Applies |
|---|---|---|---|
| **Uptime check** | Checks the app every minute (as set in **Settings › Uptime and status page**): its main domain over HTTPS, else its web port on the LAN. Off, it isn't checked, sends no down or back-up notifications, and the status page leaves it out unless you picked it there. | On | At once, saved on its own |
| **Path** | The path the check asks for, like `/health`. | `/` | At once, saved on its own |
| **Check now** | Checks it at once. A stopped app isn't checked: it says why instead. | | |

## Overview tab: Scheduled commands

The **Scheduled commands** card on the app's **Overview** runs commands of the app on a schedule, in Gitberth's time zone.
Every app has it but Gitberth's own containers and previews. See
[Scheduled commands](../guides/scheduled-jobs-and-restarts.md#scheduled-commands).

| Field or button | What it does | Default | Applies |
|---|---|---|---|
| **Add** | Schedules a command: its **Name**, **Command**, when it **Runs** (**Every N minutes**, **Hourly**, **Daily**, **Weekly** or **Cron**), **Where it runs** (**In the running container** or **In a new container**; an app on a Proxmox server's always run in its running container there), a Compose app's **Service**, and its **Time limit** (1 minute to 24 hours). | Daily at 03:00, in the running container, 30 minutes | At once, saved on its own |
| **Run now** | Runs the command at once, unless it's running. | | |
| **Last runs** (clock) | Its last 20 runs, each with how it ended, when, how long and what started it; click one to see its output. | | |
| **Change** (pencil), **Remove** (bin) | Changes the command, or removes it with its runs, after asking. | | At once |

## An app on a Proxmox server

An app Gitberth deployed to a [Proxmox VE server](../guides/proxmox-servers.md) has the same three tabs, with what a
server's container can carry. The line at the top of its **Settings** tab says: **A change here is saved, then made live
by a deploy, which replaces its container on** the server.

- **Everything applies at its next deploy**, which **Apply** starts while the app runs: its container there takes its
  memory and CPUs when it's made, as the line under **Resources** says. **Save for next deploy** keeps a change for
  later.
- **Not there:** **Logging** (Gitberth's agent keeps its logs) and **Databases**; **Previews** only while the app still
  has them on, to turn them off. **Restart** has no policy to pick: the app starts when its server does, and Gitberth
  starts it again when it stops by itself; its **Scheduled restart** restarts its container there as **Restart** does (a
  clean shutdown, then a start). **Health alerts and restarts** is there as for any app: its CPU and memory are read
  from the server, and its health check runs in Gitberth's agent there (see
  [Health, alerts and updates](../guides/proxmox-servers.md#health-alerts-and-updates)).
- **Release command**: it runs in the app's new container there, once the old one has stopped and its volumes have
  moved, before its app starts, so the app is down while it runs; one that fails puts the old container back. See
  [Release command](../guides/proxmox-servers.md#release-command).
- **Config files**: each goes into the image its deploys ship there, with its mode, so every change (its contents too)
  takes effect at its next deploy; a row says **In its container** or **At the next deploy**. None can be at or under
  `/.gitberth`, the agent's own folder there. A secret one is in that image on the server too. See
  [Config files](../guides/proxmox-servers.md#config-files), which says exactly where its contents are.
- **Scheduled commands** (its **Overview**): each runs in its running container there, through Gitberth's agent; the
  dialog has no **Where it runs**. See [Scheduled commands](../guides/proxmox-servers.md#scheduled-commands).
- **Updates** (an app from an image): the same choices as here. Its update is a deploy there, which pulls its tag again
  here and ships it, and **Automatically** deploys it in the nightly window. What it runs is what its last deploy shipped.
  See [Apps on a Proxmox server](../guides/updates.md#apps-on-a-proxmox-server).
- **Resources and Advanced**: a CPU priority, a process limit or a shared memory size keeps it from deploying there. They
  show while they're set, with **Clear them** (**Clear it** for one), which clears them and keeps its memory and CPUs.
  Under **Advanced**, its host name, DNS, devices, capabilities and Docker's other settings don't apply on a server yet;
  its stop signal and timeout are passed on by Gitberth's agent.
- **Volumes**: a volume can be added, and its next deploy makes it. Taking one away, moving it to another path, or
  changing **Read-only** isn't done on a server yet: the tab says so, and **Apply** stays off.
- **Environment**: a variable Proxmox can't keep as it is (a character outside ASCII, a line break, a space or tab at
  the end of its value) is named, never its value, and **Apply** stays off until it's changed.
- **Network**: **How it's reached** (its own LAN address), **Ports** (the ports its program listens on, with the web
  one, and no host ports) and **Domains**. It has no networks or own LAN address from this host. See
  [Apps on a Proxmox server](../guides/networking.md#apps-on-a-proxmox-server).

When a change would make its next deploy refused, **Apply** and **Save for next deploy** stay off, and the bar says why.

## Related

- [Manage apps](../guides/manage-apps.md)
- [Proxmox VE servers](../guides/proxmox-servers.md)
- [Environment variables](../guides/environment-variables.md)
- [Networking](../guides/networking.md)
- [Gitberth's settings](gitberth-settings.md)
