# Preview deployments

A Git app can give each pull request, and each branch if you like, a preview of its own: the app built from that code
and run next to production, with its own address, like a preview deployment on Vercel. Try a change on its preview,
then **Promote** it, and production builds that commit.

This page covers turning previews on, what a preview is, its address, the limit and how previews go, environments
(variables for production or for previews), and Promote. For a branch that stays up with its own address and variables,
such as staging, see [Environments that last](environments.md). The previews of an app on a
[Proxmox server](proxmox-servers.md) run on the same server, each in a container of its own (see
[On a Proxmox server](#on-a-proxmox-server)).

```mermaid
flowchart TD
    open["A pull or merge request opens, or a branch gets a commit"] --> seen["Gitberth sees it: polling, or a webhook"]
    seen --> fork{"From a fork, with forks off?"}
    fork -->|"yes"| none["No preview"]
    fork -->|"no"| room{"Fewer than At most running?"}
    room -->|"no"| wait["Waiting"]
    wait -->|"one goes"| room
    room -->|"yes"| db["Its own database is made, if chosen"]
    db --> deploy["Built and started as an app of its own"]
    deploy --> ready["Ready: its address, and a comment on the request"]
    ready -->|"new commit"| deploy
    ready -->|"Promote"| prod["Production builds its commit"]
    ready --> gone{"Closed, merged, deleted or expired?"}
    gone -->|"yes"| removed["Removed, with its volumes, domain and database"]
```

## Turn previews on

1. Open the Git app and click the **Settings** tab, then **Previews**.
2. Under **Previews**, choose:
   - **Pull requests**: every open pull request gets a preview, and a new commit on it deploys the preview again.
   - **Pull requests and branches**: pull requests, and every branch other than the app's own once it gets a new
     commit. Branches that are already there when you turn this on wait for their next commit, so old branches aren't
     all built at once. So does the branch of a pull request that's closed or merged and kept.
3. Set the other choices, then click **Save previews**:

| Setting | What it does | Default |
|---|---|---|
| **At most running** | How many previews run at once, 1 to 20. More wait, and start when one is removed. | 3 |
| **Remove after (days without a new commit)** | A preview with no new commit for this long is removed, 1 to 365. A closed or merged pull request, or a deleted branch, takes its preview at once. | 7 |
| **Also pull requests from forks** | Previews pull requests whose code is in someone else's copy of the repo. On Forgejo and Gitea, also any pull request that isn't from one of the repo's branches (see [Git hosts](git-hosts.md#pull-requests-from-forks)). | Off |
| **Forks' previews get secrets** | Shown while forks are on: a fork's preview gets the app's secret variables too. See [Forks and secrets](#forks-and-secrets). | Off (on for an app that previewed forks before this switch came) |
| **Protect previews' domains** | Visitors sign in through Cloudflare Access before they see a preview. | On |
| **Each preview's database** | **None of its own**, **An empty one** or **A copy of production's**. See [Production's database](#productions-database). | **An empty one** |
| **Previews and environments get extra permissions** | Shown while the app has some: its added capabilities, security options, sysctls and GPUs reach its previews and environments too. Only an Owner or Admin changes it. See [Extra permissions](#extra-permissions). | Off |

![An app's Settings tab at Previews: pull requests and branches, how many may run, when they're removed, and each preview's database](../images/settings-previews.webp)

Gitberth looks at the repo again as soon as you save. A preview shows up within a minute of a new pull request or commit,
or at once when GitHub or GitLab tells Gitberth about it (see [Instant deploys](github-integration.md#instant-deploys)).

Previews follow the app's repository only while the app deploys by itself: **Deploy on push** on, and the app running.

### Forks and secrets

**Also pull requests from forks** builds and runs anyone's code on this server: whoever opens a pull request decides what
its preview runs. Leave it off unless you trust everyone who can open one. Turning it off removes the previews of forks'
pull requests at once, and none of their code is built or run again.

That code can also read every variable its preview gets. So a fork's preview gets none of the app's secrets, unless
**Forks' previews get secrets** is on:

- **Left out**: the app's own secret variables (marked **Secret**, or secret by their name or value), the secret
  [shared variables](environment-variables.md#shared-variables) that reach the app, and the repo's secret ones (a GitLab
  variable masked there, or one that looks secret). A left-out name isn't given at all, so no other value of it stands in.
- **Given**: the plain variables, Vercel's, and a database of the preview's own that Gitberth makes for it. It starts
  empty, even when **Each preview's database** is **A copy of production's**: production's data is no less secret.
- The deploy log names each secret it left out, and says when the database is empty for that reason.

Turning the switch on or off gives the forks' previews that run their variables again at once, without a build. Turned
off, a fork's preview that has a database that may hold production's data (a copy made while the switch was on) gets a
new, empty one in its place: the deploy log and the audit log say so. An app that already previewed forks before this
switch came has it on, so its previews keep what they had; every other app starts with it off. Turning forks off turns
it off too.

> **Note**
> With **Forks' previews get secrets** on, whoever can open a pull request from a fork can read the app's secrets, the
> shared ones that reach it, and the repo's. Turn it on only for a repository whose pull requests you trust.

A fork's preview builds on its own terms too: from registries' images only (pulled), without the host's network, never
with Railpack, and always with Docker's official Dockerfile frontend, whatever a `# syntax=` line asks for (another one
could read any image on this host). It fetches nothing from the network in its build: a Dockerfile that `ADD`s a URL or a
git repo (`https://…`, `git@host:…`, any `user@host:path`), or a Compose build from a context on the network, stops the
deploy, as Docker's daemon would fetch it from the host's own network. So does an `ADD` whose source has a variable in it
(`ADD $URL /file`): Docker puts `ARG` and `ENV` values in, a Compose service's `build.args` among them, before it decides
what a source is. A variable in the destination or a flag is fine (`ADD --chown=$UID ./app $HOME/app`). Download such a
file in a `RUN` step instead. That goes for every Dockerfile a fork's preview builds, read as it's built: the repo's own,
the one Gitberth makes from the repo's files, the app's custom one, and each Compose service's, which must be one Gitberth
can read (not a link, at most 1 MB). Every line is read, a heredoc's too, so a line that only looks like such an `ADD` (a
Python requirement named `add` with a URL) stops the deploy as well, and so does an `ONBUILD ADD` that does.

> **Note**
> What Gitberth can't read before the build isn't checked: the `ONBUILD` steps of a base image the fork's Dockerfile
> starts `FROM`, and an image on a registry the host reaches (`FROM 127.0.0.1:5000/app`, or a registry on your LAN).
> Docker's daemon runs and pulls those from the host's network, so a fork's build can still reach it that way. Turn on
> previews of forks only for a repository whose pull requests you trust.

### Extra permissions

An app can be given more than Docker gives a container on its own, under **Settings › Advanced**: a capability beyond
Docker's default ones (`NET_ADMIN`, say), a security option other than `no-new-privileges` (`seccomp=unconfined`), a
sysctl, or GPUs. Each one reaches past the container into the host, and a preview or an
[environment](environments.md) runs whatever its branch holds. So they get none of these unless an Owner or Admin turns
on **Previews and environments get extra permissions**:

- **Left out**: the capabilities beyond Docker's own, the security options but `no-new-privileges`, the sysctls and the
  GPUs. The deploy log says which.
- **Kept**: Docker's own capabilities that the app adds back after dropping them (`cap_drop: ALL` with
  `NET_BIND_SERVICE`, say), `no-new-privileges`, and the rest of its settings.
- **Never**: a pull request from a fork gets none of them, whatever the switch says.

Turning the switch on or off gives the previews and environments that run their settings again at once, without a build.
Only an Owner or Admin can change it: a Developer sees it greyed out. The switch shows while the app has any of these, or
while it's on.

> **Note**
> With it on, whoever can push a branch to the repository decides what runs with these permissions in a preview or an
> environment. Turn it on only if you trust everyone who can.

### Pull requests and GitHub

Gitberth finds a repo's branches and pull request commits with git, like it does for deploys, and asks GitHub's API
which pull requests are open. A public repository needs no token, but GitHub then allows only 60 questions an hour from
your host, so Gitberth asks when a pull request changes, when GitHub tells it about the repo, and every 5 minutes. With a
token saved in Settings, private repositories work too; the token needs **Pull requests** access to the repo. When
GitHub can't be asked, the **Previews** tab says why, and previews already there keep following their commits.

### Merge requests and GitLab

An app from GitLab previews its project's merge requests the same way: GitLab's API says which are open, each preview
is called **MR !12** and fetches `refs/merge-requests/12/head` from the project (a fork's merge request too, while
**Also pull requests from forks** is on), and a merged or closed one takes its preview. See [GitLab](gitlab-integration.md).

## What a preview is

A preview is an app of its own, made from its parent's settings:

- **Its own container, image, volumes and name**: `gb-website-pr-12` for pull request 12 (or merge request 12) of the
  app `website`, or `gb-website-feature-login` for the branch `feature/login`. Long names are cut and given a short
  hash, and so is a name that would give one of its volumes the name of another app's volume, or of one Docker already
  has: the branch `test` of `website` with the volumes `data` and `test-data` is `website-test-` and a hash, because as
  `website-test` its `data` would be `gb-website-test-data`, production's `test-data`.
- **Its parent's settings**, copied again before each of its deploys: the subfolder, how it's built, the health URL,
  memory and CPU limits, restart policy, Vercel's variables, and its command, labels, logging and other advanced
  settings. Its ports are the parent's container ports; only the web port is published.
- **Its parent's build filters.** A new commit on the pull request or branch that changes only files the parent's
  **Watch paths** and **Ignored paths** leave out, compared with the commit the preview runs, or whose message says
  `[skip ci]`, or that the [ignored build step](deploys-and-rollbacks.md#ignored-build-step) skips, is skipped: the
  preview keeps running, and its comment on the pull request stays as it was. A preview's first deploy always builds.
  See [Skip commits that don't need a deploy](deploys-and-rollbacks.md#skip-commits-that-dont-need-a-deploy).
- **Its parent's Wait for checks**, only when it says **Previews wait too**: then a new commit's preview is built, and
  waits for the commit's checks before it goes live. See [Previews and your CI](#previews-and-your-ci).
- **Its own volumes.** A named volume of the parent (`data`) is the preview's own (`gb-website-pr-12-data`), so a
  preview starts with empty data and never touches production's. It keeps every volume it has until it's removed: one
  added to the parent is added to the preview with its next deploy (unless the preview has one at that path already),
  and one removed or renamed on the parent stays the preview's, even when the parent keeps that folder in memory (tmpfs)
  now: Docker mounts one thing at a path, so the preview's volume stays there and its deploy log says so. No volume is
  shared when they change later either: a volume you add to the parent is refused when its name, production's or a
  preview's copy, is another app's already; a folder an image declares as a volume gets a number (`data-2`) when its
  name would be another app's, or, in a preview, one Docker has already; and a deploy stops before it starts anything
  when it would put a preview and another app on one volume, or give a preview a new volume Docker has already (another
  app's data, or a removed app's). Removing a preview deletes its volumes, but never one another app has.
- **Its own database**, when the parent has one: see [Production's database](#productions-database).
- **No host folders.** A folder of the host mounted into production isn't mounted into a preview: a preview never writes
  into production's files. The preview's page says which ones it leaves out.
- **No host devices.** A device of the host given to production (a Zigbee or serial stick, say) isn't given to a
  preview, and neither is privileged mode, which gives a container every device of the host: production never loses
  one. The preview's deploy log says what it leaves out.
- **No extra permissions, unless given.** The app's capabilities beyond Docker's own, its security options (except
  `no-new-privileges`, which only takes rights away), sysctls and GPUs aren't given to a preview either, unless an Owner
  or Admin turns on **Previews and environments get extra permissions** (see [Extra permissions](#extra-permissions)).
  The deploy log says what it left out.
- **Less for a fork.** A preview of a pull request from a fork never gets those extra permissions, so its code can't
  reach the host, and it runs without the app's secrets unless the app gives them (see
  [Forks and secrets](#forks-and-secrets)). The deploy log says what it left out. Its build starts from registries' images only (they're pulled, and an image only this host has, such as
  Gitberth's build of another app, is never handed to it), without the host's network or the names of Gitberth's
  containers; a Compose file's build doesn't get `network: host`, and its preview joins none of the parent's networks.
  It isn't built with Railpack, whose builds run where Gitberth's containers are reachable: give the pull request a
  Dockerfile. A preview never runs or mounts an image Gitberth built for another app, by any of its names.
  A preview that turns out to be a fork's (a Forgejo or Gitea pull request pushed for review, from before
  Gitberth counted those as forks') is put right at the next look: it's a fork's from then on, and its container gets its
  settings again without a build.
- **No fixed addresses.** Its parent's own LAN address, a fixed address on a network, and the names production answers
  to on its networks stay production's.
- **No scheduled jobs.** The `crons` in `vercel.json` run only in production, as on Vercel (see
  [Scheduled jobs and restarts](scheduled-jobs-and-restarts.md)).

A preview's own page shows **Preview of website for PR #12** at the top, with **Pull request** (or **Merge request**, or
**Branch**) and **All previews**, and has no **Settings** or **Environment** tab: change the parent's, and the preview
takes them with its next deploy.

Previews stay out of the Apps list, the menu, search and the dashboard's counts. They're on their parent's **Previews**
tab. Their deploys show in **Recent deploys** on the dashboard as `website · PR #12: deployed abc1234`.

## Addresses

Every preview's web port is published on the LAN on a host port of its own, picked like any new app's, so the LAN
reaches it at `http://192.168.50.10:3002`. A preview on a Proxmox server is reached at its container's own address
instead (see [On a Proxmox server](#on-a-proxmox-server)).

When [domains](domains.md) are on and the parent has a domain, a preview also gets one, next to the parent's main domain:

| Parent's main domain | Pull request 12 | Branch `feature/login` |
|---|---|---|
| `app.example.com` | `app-pr-12.example.com` | `app-git-feature-login.example.com` |
| `example.com` | `website-pr-12.example.com` | `website-git-feature-login.example.com` |

The name is one level below the zone, so Cloudflare's free certificate covers it. With **Protect previews' domains** on,
visitors sign in with Cloudflare Access (an emailed code) before they reach the preview, once Access is set up in
**Settings** › **Domains** (see [Domains](domains.md)). To ask for a password instead, with nothing to set up in
Cloudflare, choose **Password** and **Previews only** (or **Production and previews**) on the app's **Protection** card:
see [Password protection](protection.md).

## On a Proxmox server

The previews of an app on a [Proxmox VE server](proxmox-servers.md) run on the same server. Each one is deployed the way
its parent is: built on this host, given Gitberth's agent, shipped there, and run in a container of its own, with its
own network card, address on the LAN, agent key and volumes (`gb-website-pr-12` there). So:

- **Its address** is its container's own: the **Previews** tab and its page show it, like `http://192.168.50.62:3000`,
  and no host port is published here. Its domain's route goes straight to that address, as its parent's does.
- **Its database**, with **An empty one**, is a Postgres or a Redis of its own on the server, in a container of its own
  beside it (`gb-website-pr-12--postgres`), made before its first build like its parent's (see
  [Its databases](proxmox-servers.md#its-databases)), empty; with **None of its own** it gets none. With **A copy of
  production's**, its Postgres gets production's data once, when it's made: `pg_dump` runs in production's Postgres
  container and `pg_restore` in the preview's, through Gitberth's agent in each, the dump streaming from one to the
  other through Gitberth (never kept), each one's password only in its own container. A copy that fails fails the
  deploy and takes the preview's Postgres away again, so the next deploy makes it anew and copies again. A fork's
  preview that gets none of the app's secrets gets an empty one; a Redis always starts empty.
- **Its health**: its image's health check is read from its agent, as its parent's is, and an unhealthy preview is
  restarted through the server, as any app there (see [Health, alerts and updates](proxmox-servers.md#health-alerts-and-updates)).
- **Removing it** destroys its containers there, its database's too, with their volumes, and its templates, as
  deleting an app on a server does.

The limit, expiry, forks and Cloudflare Access settings work as they do on this host. A preview stays on the server it
was made on.

## The Previews tab

A Git app's **Previews** tab lists its previews, newest activity first. The card's heading says how they're set (**Pull
requests · 1 of 3 running**), and **Settings** opens the app's **Settings › Previews**. While previews are off and
there are none, the tab says **Previews are off**, with **Turn previews on**. For each preview:

- the pull request (its number and title, linking to GitHub), the merge request (**MR !12**, linking to GitLab) or the
  branch, tagged **Fork** when its code comes from someone else's copy of the repo (its tip names a Bitbucket fork);
- its state: **Building** (as **Queued…**, **Fetching the code…**, **Building…** or **Starting…**), **Ready**,
  **Failed**, **Waiting** or **Stopped**;
- its commit, its last commit and when it's removed without a new one, its domain and LAN address, and **Its page**;
- **Open**, **Log** (its newest deploy that wasn't skipped), and in **⋯**: **Redeploy**, **Redeploy without the build
  cache**, **Promote to production…** and **Remove…**.

![The website app's Previews tab: pull request #12 ready, and the branch feature/login building](../images/app-previews.webp)

A skipped commit never changes a preview's state: it shows as its deploy before left it. When GitHub or GitLab can't
say which requests are open, a **Pull requests couldn't be read** (or **Merge requests couldn't be read**) banner says
why, and the previews already there keep following their commits.

## The limit, and how previews go

A preview only starts when fewer than **At most running** previews of the app run. Otherwise it shows
**Waiting: 3 previews run already**, and starts when one goes. A preview that runs already deploys its new commits
whatever the limit.

A preview is removed, with its container, images, volumes and domain (its tunnel route and DNS record too), when:

- its pull request is closed or merged;
- its branch is deleted, or a pull request is opened from it (the pull request's preview takes over);
- it has had no new commit for the days you chose;
- previews are turned off (Gitberth asks first), or branch previews, or pull requests from forks;
- the parent's `vercel.json` turns off automatic deploys of its branch (`git.deploymentEnabled`, as its last production
  build found it): such a branch gets no preview at all. See [Branches that don't deploy](deploys-and-rollbacks.md#branches-that-dont-deploy);
- its parent is removed;
- you click **Remove…**.

Each removal is noted on the parent's **Activity**, such as `Preview PR #12 removed: the pull request was merged.`
A preview that expired or that you removed comes back with the next commit on its pull request or branch.

## Environments

Each of a Git app's variables on its **Environment** tab is for one environment, chosen at the end of its row:

| Choice | Who gets it |
|---|---|
| **All deploys** | Production, every preview and every environment. |
| **Production** | Only the app's own container. |
| **Previews** | Only its previews. |
| An environment's name (**staging**) | Only that [environment](environments.md#variables). |

One name can have a value in each: `API_URL` for all deploys, and another `API_URL` for previews. A **Production**,
**Previews** or environment's value wins over an **All deploys** one of the same name. The repo's variables in GitHub, Forgejo, Gitea or
Bitbucket go to every deploy; a GitLab project's go by their environment scope (see
[CI/CD variables](gitlab-integration.md#cicd-variables)).

Changing a variable for previews never marks production as needing a new build or restart; previews take it with their
next deploy.

### Production's database

A preview never uses production's database unless you tell it to. A preview's build can run migrations, and its code is a
pull request's, so a variable that says where a database is stops a preview's deploy before anything is built when it
would reach the preview with production's value: one set for **All deploys**, or one of the repo's GitHub variables
(which every deploy gets). Variables count by their name (`DATABASE_URL`, `POSTGRES_PRISMA_URL`, `PGHOST`, `MONGODB_URI`,
`REDIS_URL`, `ConnectionStrings__Default`, …) or by their value (`postgres://…`, `mysql://…`, `mongodb+srv://…`,
`redis://…`). The deploy log says which:

**DATABASE_URL would reach this preview with production's value (from the repo's GitHub variables), so the preview's
build and code would use production's database. On website's Environment tab, give it a value for Previews: a database of
the previews' own, or the same value if previews may share production's.**

Gitberth gives each preview a database of its own instead, with no variable to set, when it can: when the app has a
[database of its own](databases.md), or when production's value is a `postgres://` URL whose host is a Postgres server on
this host that Gitberth can use (the shared `postgres`, say). Choose what each preview gets in the app's **Settings ›
Previews**, under **Each preview's database**:

| Choice | Each preview gets |
|---|---|
| **None of its own** | No database: a variable that would give it production's database stops its deploy, as above. |
| **An empty one** (the default) | A database and a role of its own on the same server (`website_pr_12`), empty. |
| **A copy of production's** | The same, with production's data copied in when it's made. It holds production's personal data too: choose it only when everyone who can open a pull request may see that. A pull request from a fork gets an empty one unless **Forks' previews get secrets** is on (see [Forks and secrets](#forks-and-secrets)). |

The preview's database is made before its first build, its deploys set the same variable pointing at it (production's
URL with the preview's own role, password and database), and it's dropped with the preview. An app with a Redis of its own
gives each preview a Redis of its own too. See [Databases](databases.md#previews).

For a database Gitberth can't make (one on another host…), give the variable a **Previews** value on the
**Environment** tab: a database for previews, or production's own value again if previews may share it. When the build
uses it too (to run migrations, say), mark it **Build time** as well: a value set in Gitberth takes the GitHub one's place
in the build too. The **Previews** section of the app's **Settings** says which variables would stop a preview, and which
get a database of their own, before you turn previews on.

### Vercel's variables in a preview

A preview gets Vercel's variables for a preview:

| Variable | In a preview |
|---|---|
| `VERCEL_ENV`, `VERCEL_TARGET_ENV` | `preview` |
| `VERCEL_URL`, `VERCEL_BRANCH_URL` | The preview's own domain; not set when it has none. |
| `VERCEL_PROJECT_PRODUCTION_URL` | The parent's main domain. |
| `VERCEL_GIT_COMMIT_REF` | The branch (a pull request's head branch). |
| `VERCEL_GIT_PULL_REQUEST_ID` | The pull request's number. |

`AUTH_URL` and `NEXTAUTH_URL` (Auth.js) are the preview's own domain.

## Previews and your CI

A preview goes live as soon as it's built, even when its parent [waits for checks](deploys-and-rollbacks.md#wait-for-checks-before-going-live)
before going live: a preview is there to be looked at, often while the checks still run. To make previews wait too, turn
on **Previews wait too** under **Wait for checks before going live** in the parent's **Settings** › **Source**. Then each
new commit of a pull request or branch is built, and waits for its checks (all of them, or the ones the parent names)
before its preview takes over; one that fails ends **Failed**, and the preview keeps running the version it had. The
pull request's comment says **Building** while it waits.

A preview of a Bitbucket pull request from a fork reads its checks from the parent's repository, where Bitbucket keeps
none for the fork's commit: it waits until the time runs out. Leave **Previews wait too** off for a repository that takes
pull requests from forks on Bitbucket.

## Promote to production

When a preview is ready, open the app's **Previews** tab, click **⋯** on it, then **Promote to production…** and
**Promote**.

- Production builds the preview's exact commit again, with production's variables, and deploys it on its own address.
  The deploy shows as **Promoted** in its history.
- Production stays on that commit: Gitberth doesn't deploy the production branch's commit of that moment over it. The
  next new commit on the production branch is deployed as usual, and so is a **Deploy** you click.
- The preview keeps running.
- If the promoted build fails, or never runs (Gitberth restarts first, you stop the app, or another deploy takes its
  place), production keeps what it ran, and follows its branch again, unless you promoted another preview since: that
  promote holds production off its branch in its place.
- A preview of a Bitbucket pull request from a fork can't be promoted: Bitbucket keeps its commit in the fork only, and
  production builds from its own repository. Merge the pull request instead.

## Related

- [Deploy an app from GitHub or GitLab](deploy-from-github.md)
- [Deploys and rollbacks](deploys-and-rollbacks.md)
- [Environment variables](environment-variables.md)
- [Environments that last (staging)](environments.md)
- [Databases](databases.md)
- [GitHub integration](github-integration.md)
