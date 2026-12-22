# Move in from another host

**Move in** brings apps over from Vercel, Netlify, Heroku, Render, Railway or Fly.io. You paste a token and pick the
projects, and Gitberth reads each one whole: where its code is, how it's built and started, its variables, its databases
and its domains. The review shows what each project becomes, and you can change any of it. Nothing is made until you
click **Move in**: then Gitberth makes the apps, copies the databases' data, adds the domains and starts each app's first
deploy.

Nothing changes on the old host: Gitberth only reads it. Your domains keep sending visitors there until you switch each
one yourself, so you can check every app here first. A repo whose host files say how it ran (a `render.yaml`, a
Procfile, a `netlify.toml`) can come over with no token at all: see [A repository](#a-repository).

The examples use a Vercel project, `shop`, with a Next.js app, a Postgres database and the domains `example.com` and
`www.example.com`, moving to Gitberth on `homelab` at `192.168.50.10`.

```mermaid
flowchart TB
    pick["Pick the host,<br/>paste a token"] --> projects["Tick the projects"]
    projects --> review["Review what each<br/>becomes; change it"]
    review --> move["Move in: apps, variables,<br/>data, domains, deploys"]
    move --> check["Check each app<br/>on its LAN address"]
    check --> dns["Point it here,<br/>domain by domain"]
    dns --> off["Turn the old<br/>host off"]
```

## Before you start

- **The host turned on in Settings › Features.** Move in's hosts are off until you turn them on there: each one you turn
  on gets its button on **New app**. See [Features](../reference/gitberth-settings.md#features).
- **A token for the host**, made on the host. A read-only one is enough where the host has them, but on Fly.io an
  organization token also brings the secrets' values: see [The token](#the-token).
- **Gitberth can clone the apps' repos.** Each app is made as **New app › Git repository** makes one: a public repo, or a
  private one through Gitberth's GitHub access or the sign-in it has for the Git host (see
  [Deploy an app from GitHub or GitLab](deploy-from-github.md#before-you-start)). The review checks this, and asks for a
  GitHub or GitLab token right there when one is missing: see [Repository access](#repository-access).
- **A Postgres server**, for the databases to come over. **Settings › Databases** has **Create a Postgres server** when
  there's none (see [Postgres servers](databases.md#postgres-servers)).
- **Gitberth's domains turned on**, for the domains to come over (see [Domains](domains.md#before-you-start)). Without
  them the apps still come over, and the move lists their domains for you to add later.

## Move apps in

Click **New app** in the top bar. Under the source cards, **Move in from another host** has a button per host:
**Vercel**, **Netlify**, **Heroku**, **Render**, **Railway** and **Fly.io**. Click the one your apps are on now: the
**Move in** page opens on that host's token. Its steps show at the top: **Where from**, **Token**, **Projects**,
**Review** and **Move**.

### Where from

**Where from** is the host you clicked. To pick another, click **Back** on the token step: the Move in page shows every
host's card. **No token? Read a repo's host files** (beside New app's buttons), or the **A repository** card here, reads
a repo's host files with no token: see [A repository](#a-repository).

### The token

**How to get one** walks you through making the token on the host, in three steps: its first opens the host's page where
tokens are made, in a new tab (for Fly.io, its guide to `fly tokens create org`, the command that makes one).
Paste the token in **Token**, and click **Continue**.

The token is used once and forgotten. Gitberth keeps it in memory while you plan and make this move, and forgets it when
the move ends. It never goes on disk, in a log or in the audit log, and the box never shows it back. Gitberth only reads
with it: nothing on the host changes.

| Host | Where to make it | What the token can do |
|---|---|---|
| Vercel | [Account Settings › Tokens](https://vercel.com/account/tokens), with its scope the team the projects are in (or **Full Account**). | Everything your account can: Vercel has no read-only tokens. |
| Netlify | [User settings › Applications](https://app.netlify.com/user/applications#personal-access-tokens), **New access token**. For a team with SAML single sign-on, tick its box. | Everything your account can: Netlify has no read-only tokens. |
| Heroku | [Account settings › Applications](https://dashboard.heroku.com/account/applications), **Create authorization** with the `read-protected` scope, or `heroku authorizations:create --scope read-protected`. | Read only. Without `read-protected` (or `global`), Heroku hides config vars and database addresses from it. |
| Render | [Account Settings › API Keys](https://dashboard.render.com/u/settings?add-api-key), **Create API key** with the **Read only** preset. | Read only, in one workspace. |
| Railway | [Account › Tokens](https://railway.com/account/tokens): an account token (its workspace left at **No workspace**, to reach them all) or a workspace token. | Everything your account can: Railway has no read-only tokens. |
| Fly.io | `fly tokens create org <organization> --expiry 1h` on your computer. A read-only one (`fly tokens create readonly`) brings everything but the secrets' values. | One organization's apps: it can run `env` in a machine, which is how the secrets come over. |

When the token reaches more than one team, workspace or account, the step lists them under **Team**: pick one, then
click **List its projects**. A token the host turns away empties the box, and the line under it says why: wrong, expired,
or not allowed to read what the move needs.

### The projects

The list has every project the token sees: its name, its repo, what it runs, and when it last changed. Tick the ones to
bring over, as many as you like, and click **Review it** (or **Review 2 projects**). Each is read whole.

What a project is depends on the host: a Vercel or Railway project, a Netlify site, a Heroku or Fly.io app, or a Render
service, project environment or Blueprint.

### The review

Each project has a card that says what it becomes, like **From Vercel's project shop: 1 app, 1 database and 2 domains.**
Everything on it can change before anything is made.

- **Its apps.** Each service becomes an app: a site, a web app, a private web app, a worker, or a scheduled job (a
  scheduled command of the app built from the same code). The switch beside its name leaves it out. Each has:
  - **Name**, **Repository**, **Branch** and **Folder**: where its code is. A host that doesn't know the repo (Heroku,
    Fly.io) leaves **Repository** empty for you to fill in. A service the host ran from an image shows its **Image**
    instead, and is made as **New app › Registry image** makes an app.
  - **Runs as**: **Web app** (on its port, on the LAN and on its domains), **Private** (only Gitberth's other apps reach
    it, by its name) or **Worker** (no port). A site and a scheduled job stay as the host had them. A web app, private or not, has its
    **Port** (empty: the one Gitberth detects) and **Health path**.
  - **Build and start**: **Install**, **Build**, **Start** and **Output folder**, as the host built it. They become the
    app's [Build and start](../reference/app-settings.md#build-and-start) settings.
  - **Release command**: runs before each new version takes over: Heroku's release phase, Render's and Railway's
    pre-deploy command, Fly.io's `release_command`.
  - **Schedules**: commands the host ran on a schedule, each to become a
    [scheduled command](scheduled-jobs-and-restarts.md#scheduled-commands) of the app. Change one, or leave it out with
    the bin.
  - **Volumes** and **Limits**, listed. A volume starts empty here. The memory and CPUs change on the app's
    **Settings › Resources** once it's made.
  - **Variables**, each **All**, **Production** or **Previews**, ticked to come over. A secret one shows dots until
    **Show**. One the host never shows again has a box: see [Values still missing](#values-still-missing). Every
    variable of a Vercel, Heroku, Render or Railway project reaches the app's build too, as it did there: when Gitberth
    writes the app's Dockerfile or Railpack builds it, a secret one goes in as a build secret, never written into the
    image or its build log; a Dockerfile in the repo gets each as a build argument, for the `ARG`s it declares. Fly.io's
    secrets, and Netlify's variables that weren't for its builds, reach only the running app, as there.
  - **Domains**, ticked to be added. A worker and a private web app answer no visitors, so theirs aren't added.
- **Shared variables**: values several apps used (a Render env group, Railway's shared variables, a Vercel or Netlify
  team's). They go to **Settings › Shared variables**, picked by the apps that used them.
- **Databases**: **Copy it here**, **Start empty here** or **Leave it where it is** for each, none picked until you pick,
  and **Where** a Postgres made here goes. See [Databases](#databases).
- **Not brought over**, **Steps for you** and **Worth knowing**: what can't come over and why, what only you can do and
  how, and what works a little differently here.

When something has to be filled in first, a banner under the cards says what, like **Give shop-worker of shop its
repository.** Then click **Move in**.

#### Will it come right up?

At the top of each project's card, a line says whether everything it needs comes over: **Everything shop needs comes
over: it should come right up.** When something would stop it, the line says **What would stop shop coming right up:**
and lists each thing, with what to do:

- a value the host didn't give that's still empty, by name (see [Values still missing](#values-still-missing));
- a repository Gitberth can't read yet, or an app whose repository isn't given;
- a volume that starts empty, or a database that starts without its data;
- a database whose choice isn't picked yet, or a Postgres made here whose server isn't (see [Databases](#databases));
- a database made here that its app can't reach (see
  [A database its app can only reach where it is](#a-database-its-app-can-only-reach-where-it-is)).

What's only worth saying comes after: a database that stays where it is, which the apps keep reaching over the internet
as now (a MySQL, MongoDB or Redis you chose to keep, too), a Redis that starts new and empty, and a name set in more than one place,
with which value wins (see [Variables, and which value wins](#variables-and-which-value-wins)).

#### Values still missing

Some values a host never shows to a token. Each has a box on the review, and the ones still empty are named once, above
the app's variables: **2 values Vercel didn't give: SESSION_SECRET and MAIL_TOKEN. Type each, or paste a .env.**

- Type each value in its box, or
- click **Paste a .env**, paste `KEY=value` lines (a `.env` file, or what `vercel env pull` writes), and click **Fill
  in**: every box named in it is filled at once. `export`, quotes and `#` comments are read as a `.env` reads them.

What you paste is never shown again: the box empties, each box it filled says **Filled in from the .env**, and a line
says which names it filled, which it had empty, and which it didn't use (no value here is missing by them), never a
value. A value left empty doesn't stop the move: the app comes over without it, and **Left for you** says to add it on
its **Environment** tab.

#### Repository access

Before the review shows, Gitberth reads each app's repository the way making the app will: with the token in **Settings ›
GitHub access**, Gitberth's GitLab token, or the sign-in **Settings › Git hosts** has for another host. A public repo
needs none, and an app made from an image or a scheduled job has no repo of its own to read. A repo you type or change on
the review is read as soon as you leave its box.

When Gitberth can't read one, a **Repository access** card above the projects says which, like **Gitberth can't read
acme/shop yet.**, and **Move in** waits, with a line beside it: **Gitberth can't read 1 repository yet: give it access
above, or untick shop.** The card says how to give it access:

- **GitHub**: numbered steps to make a fine-grained token on GitHub that reads those repos, with **Contents: Read-only**
  and the other permissions [Settings › GitHub access](../reference/gitberth-settings.md#github-access) asks for. Paste it
  in **GitHub token** and click **Check and save**.
- **GitLab**: the same with a personal access token with the `read_api` and `read_repository` scopes, whose user is a
  member of those projects, in **GitLab token**.
- **Another Git host** (Forgejo, Gitea, Bitbucket, any Git server): add its sign-in in **Settings › Git hosts**, which
  opens in a new tab, then click **Check again**.

**Check and save** tries the token on each of the repos first. One that can't read them all isn't saved, and the line
under the box says which it can't read and why. One that can is saved as Settings saves it: encrypted, in place of any
token saved before, with an entry in the [audit log](audit-log.md) that names who it signs in as (never the token). Then
every repo is read again, and once Gitberth can read them all the card becomes one line, like **Gitberth can read
acme/shop now.** Unticking an app takes its repo off the card too.

Gitberth keeps one GitHub token (and one for its GitLab), so a new one takes the saved one's place. It must also read
every repo your apps here already deploy from: one that can't is refused, with the repos it would cut off named, and
nothing changes. Either add those repos to the new token, or give the saved token access to the repos you're moving in
(on GitHub, under its **Repository access**) and click **Check again**.

Gitberth reads every repo again when you click **Move in**. If one can't be read any more (its token was removed
meanwhile), the move doesn't start, nothing is made, and the review says why.

### The move

The page lists each project's steps in the order they run, and checks each one off:

1. The shared variables.
2. Each app, made but not deployed yet.
3. Scheduled jobs, release commands and schedules.
4. A new Postgres server, when one was picked under **Where**; then each database, the new address in every variable that
   held the old one, and its data copied in.
5. Private names: a variable that reached another service by the host's private name (`api.railway.internal`, Render's
   internal host name, `api.internal` on Fly.io) reaches that app by its name here.
6. The domains.
7. Each app's first deploy, once its data is in, since its release command may migrate it. An app made from an image
   starts instead. Until then, Gitberth doesn't deploy an app the move made by itself, from the commit it was made from
   (a newer commit pushed meanwhile is deployed as usual).

The move then follows each first deploy until its app answers, on its health path or its port: up to 20 minutes for the
deploy, then up to 3 minutes for the app to answer. Its step says where it came up, like **shop came up on
http://192.168.50.10:3001**, the address a link to it; a worker says it's running. One that didn't come up says why,
like **shop didn't come up: deploy #41 failed (The image build failed). Its log says why.**, with a link to the deploy's
log, or to the app's logs when it started but doesn't answer, and **Left for you** says what to do. The token and every
value are forgotten before this wait: it needs none of them.

A step that fails doesn't stop the others: it says why, and the steps that needed it are skipped. **Open** beside a step
opens its app.

You can leave the page: the move goes on. Opening **Move in** again shows it while it runs, and once it's done a banner
says how it ended, with **See its steps**. Gitberth keeps this list of moves until it restarts; what they made stays.

When the move ends, the page says **Moved in** (or **Moved in, with some steps left**), then **Left for you**: each thing
the move couldn't do, with how to finish it. An **Open** button for each app takes you to it, and **Move in more** starts
again.

When none of a project's apps could be made, nothing of it was moved in, and the page says so first, in red, with why:
**shop wasn't moved in**, then the reason, like **The repository has no branch main.** (or **Nothing was moved
in**, with each project's reason, when the move had several). There's no **Moved in** then, and nothing of that project
under **Left for you**: fix what it says, and **Move in more** to try again. When other projects did come over, the move
says **Moved in, with some steps left**, and the one that didn't says why under its name.

Each app's page says where it came from, like **Moved in from Vercel (project shop) on 16 December**. The
[audit log](audit-log.md) has one entry for each project, with names and counts only, like **Moved in shop from Vercel: 1
app, 1 database, 2 domains.**, or for a project that wasn't moved in, why: **Didn't move in shop from Vercel:** and the
reason.

## What comes over

| | Vercel | Netlify | Heroku | Render | Railway | Fly.io |
|---|---|---|---|---|---|---|
| **Its apps** | The project: a site or a web app | The site: a site or a web app | One for each process type | One for each service | One for each service | One for each process group |
| **Where the code is** | Read | Read | You give the repo | Read | Read, or its image | You give the repo |
| **How it's built** | Its build settings | Its build settings, `netlify.toml` | Its Procfile's line | Its build and start commands | Its build and start commands | Its Dockerfile; Fly.io's config |
| **Variables** | By environment | By deploy context | Config vars | Its own and env groups' | Its own and shared ones | `[env]` and secrets |
| **Read where the app runs** | None | None | None | None | None | Secrets (in a running machine) |
| **Pasted or typed on the review** | Sensitive variables | Secret variables | None | None | Sealed variables | With no machine running, or a read-only token |
| **Domains** | With their redirects | Custom domain and aliases | Custom domains | With their redirects | Custom domains | Its certificates' names |
| **Postgres** | Copied | Netlify DB: copied | Copied | Copied | Copied, with Public Access on | From an uploaded dump |
| **Redis** | Upstash (KV): stays there, or new and empty | Stays where it is | New, empty | Key Value: new, empty | New, empty | None |
| **Files** | Blob: stays there, or new and empty file storage | Netlify Blobs (an app's code tells it): stays there, or new and empty file storage | None | None | None | None |
| **Schedules** | `vercel.json`'s crons, as before | Listed | Scheduler: a step for you | Cron jobs | Cron schedules | Listed |
| **Release command** | None | None | The release phase | The pre-deploy command | The pre-deploy command | `release_command` |
| **Listed, not brought over** | Firewall, protection, KV's data, Blob's files, Edge Config | Functions, forms, Identity, Blobs | Other add-ons, review apps, dyno sizes | Disks' files, secret files | Volumes' files, replicas | Volumes' files, regions, sizes |

A MySQL database is copied here as a Postgres one is (onto a MySQL server, see [MySQL and MariaDB](databases.md#mysql-and-mariadb)), and so is a MongoDB (onto a MongoDB server, see [MongoDB](databases.md#mongodb)). Each host's own addresses
(`shop.vercel.app`, `shop.herokuapp.com`…) stay with it.

### Values the host hides

Some hosts never show a variable's value again once it's saved, not even on their own dashboard: Vercel's **Sensitive**
variables, Netlify's secret values, Railway's sealed variables, and every Fly.io secret. Move in only reads through the
host's API: it never builds, starts or changes anything on the old host to get at them. So:

- **Vercel, Netlify and Railway**: those values can't be read by anyone, so the review lists them once, above the app's
  variables, with a box for each and **Paste a .env**, which fills them all at once from a `.env` you have (yours, from
  your computer or a password manager). Leave one empty to add it later on the app's **Environment** tab.
- **Fly.io**: Fly.io shows a secret's value only inside the app's machines, so Gitberth runs `env` once inside one that's
  already running, through Fly.io's Machines API, and keeps only the secrets. It never starts, stops or changes a machine:
  when none is running, the secrets are left to paste or type. This needs an organization token
  (`fly tokens create org`): a read-only one brings everything else and leaves the secrets to paste.

A value read inside a Fly.io machine says so (**Read inside one of the app's machines on Fly.io.**) and comes over as a
secret variable. Production variables Vercel hides from the token altogether (it shows only their count): a step says how
many.

### Vercel

- **The token** has full access: Vercel has no read-only ones. Its **Team** list has your own account and each team.
- **A project** becomes one app, built from its repo, production branch and root directory, with its install, build and
  output settings, framework and Node.js version. A static framework (Vite, Create React App, Gatsby, Hugo…) is a site;
  the others are web apps. A project deployed from the command line, or from v0, has no repo Gitberth can reach: give one.
- **Variables**: Production's, Preview's, or both (**All**), and each custom environment's as that
  [environment's own](environments.md#variables). Ones only for development or for a branch are listed, not brought over.
  Vercel's own system variables (VERCEL_URL and the rest) aren't copied: Gitberth makes its own on every deploy, from the
  app's domain and commit, without asking Vercel.
- **Custom environments** (staging and the like) become the app's [environments that last](environments.md), each
  following its branch: Vercel's "branch is" gives that branch, "starts with" and "ends with" a pattern (`release/*`).
  One that follows no branch, or whose name Gitberth can't take (`production`), is said on the review: its values still
  come over when it has a name, and you add it on the Environments tab. Their domains are listed, not brought over.
- **Sensitive variables** (and the older Secret ones) are never shown again, not even on Vercel's dashboard, so each has
  a box on the review, and **Paste a .env** fills them at once: see [Values the host hides](#values-the-host-hides).
- **Postgres** (Vercel Postgres, Neon) is copied from its direct address. `POSTGRES_URL`, `PGHOST` and the rest get the
  new database's address or its parts. An app that reaches it with Neon's own driver gets it copied all the same, through
  [Gitberth's stand-in for Neon](#neons-driver-on-a-copied-database); for one that signs people in with Neon Auth, leaving
  it at Neon is suggested: see [A database its app can only reach where it is](#a-database-its-app-can-only-reach-where-it-is).
- **Domains** come with their redirects: `www.example.com` redirecting to `example.com` becomes `example.com`'s
  [www redirect](domains.md#www-and-the-apex).
- **Routing made in Vercel's dashboard** (its redirects and rules) comes over as the app's routing, used while the repo
  has no `vercel.json`. The repo's `vercel.json`, with its crons, is read on every deploy as before.
- **Upstash Redis (Vercel KV)**: leave it at Upstash, where its variables keep pointing, or **Start empty here**: the app
  gets a Redis of its own, and Gitberth sets `KV_REST_API_URL`, `KV_REST_API_TOKEN` and the rest from it, so `@vercel/kv`
  and `@upstash/redis` work unchanged (see [Vercel KV and Upstash code on a Redis](databases.md#vercel-kv-and-upstash-code-on-a-redis)).
  Upstash's data isn't copied.
- **Vercel Blob**: leave it on Vercel, where `BLOB_READ_WRITE_TOKEN` keeps reaching its files, or **Start empty here**:
  the app gets [file storage](databases.md#file-storage) of its own, an empty S3 bucket (`S3_ENDPOINT`, `S3_BUCKET` and
  its key), and `BLOB_READ_WRITE_TOKEN` isn't set. Blob's files can't be read into it from here, so they don't come, and
  the app's code has to talk to S3 instead of Blob's API: the move's list of what's left to do says so. A Blob store
  reached only through Vercel's OIDC token needs a read-write token to stay on Vercel: a step says so.
- **Listed**: Edge Config keeps working from here through its variable, and its data stays where it is.
  The firewall, Password Protection, Vercel Authentication and Trusted IPs don't come over: Cloudflare Access and
  Cloudflare's firewall can take their place. Functions in an `api/` folder run here as they did there, for a site of
  files or a front end (see [Functions in an api/ folder](functions.md)); Go and Ruby ones, and an `api/` folder next to
  a framework with its own server, don't yet. An Ignored Build Step that's a `git diff` of paths becomes the app's build filters; any other becomes the app's
  [Ignored build step](deploys-and-rollbacks.md#ignored-build-step), which runs it as Vercel did.

### Netlify

- **The token** has full access: Netlify has no read-only ones.
- **A site** becomes a site, or a web app when it runs a server framework, built from its repo and branch with its build
  command, publish folder and Node.js version.
- **Its base folder** isn't in Netlify's API. When the site builds from a folder of the repo (`base` in its
  `netlify.toml`), give that folder as **Folder** on the review.
- **The repo's `netlify.toml`, `_redirects` and `_headers`** are read on every deploy, as they were on Netlify: see
  [Netlify's files](../reference/build-detection.md#netlifys-files).
- **Variables** come by deploy context: production's are **Production**, deploy previews' are **Previews**, and the same
  value in both is **All**. Values for branch deploys and local development are listed, not brought over.
- **Secret variables** give the API only their local development value, so each has a box: type its value.
- **Netlify DB** is copied, and `NETLIFY_DATABASE_URL` gets the new database's address.
- **Domains**: the custom domain and its aliases, with the `www` twin redirecting to it. A domain on Netlify DNS needs
  its zone moved to Cloudflare before you switch it: a step says so.
- **Listed**: Netlify Functions (scheduled and edge ones too) don't run here yet. Forms and their submissions, Identity,
  Large Media, split tests, password protection and build plugins don't come over, apart from the framework plugins,
  whose work Gitberth does itself. Each build hook is listed: the app gets a [deploy hook](deploy-hooks.md) of its own.
- **Netlify Blobs**: no variable names it, so the review lists it once an app's code is read and its `package.json`
  depends on `@netlify/blobs`. Leave it on Netlify, where its files stay (the app reaches them from here only when its
  code gives `getStore()` the site's ID and a token), or **Start empty here**: the app gets
  [file storage](databases.md#file-storage) of its own, an empty S3 bucket, and its code has to talk to S3 instead of
  `@netlify/blobs`. Netlify Blobs' files don't come over.

### Heroku

- **The token** with the `read-protected` scope reads everything the move needs, and can change nothing.
- **Each process type** of the app becomes an app: `web` is a web app named after the Heroku app (`shop`), and the others
  are workers (`shop-worker`). Each starts with its Procfile line; with no Procfile, `web` starts as Gitberth detects it.
  A process type Heroku ran no dynos of is left out unless you tick it.
- **The repo is asked**: Heroku's API doesn't say where the code is. Give each app the repo it's pushed from on the
  review. The notes name the commit Heroku runs, to check against.
- **The release phase** becomes the web app's release command.
- **Config vars** all come over, on every app of the project.
- **Heroku Postgres** is copied. Its Private and Shield plans take no connections from outside, so they're kept, with
  what to do instead. **Heroku Key-Value Store** (Redis) becomes a new, empty Redis.
- **Heroku Scheduler's jobs** aren't in Heroku's API or the repo, so the review has a step: open the Scheduler from the
  app's **Resources** tab on Heroku, and add each job here as a
  [scheduled command](scheduled-jobs-and-restarts.md#add-a-scheduled-command) of its app, with the same command and time.
  Scheduler's times are UTC; Gitberth's are in its own time zone.
- **Listed**: other add-ons (their variables come over as they are, but the add-on goes when the Heroku app is
  deleted), buildpacks other than Heroku's language ones, dyno sizes and counts (each app runs once here), pipelines and
  review apps. An app Heroku built with Docker is built from the repo's Dockerfile; `heroku.yml` isn't read.

### Render

- **The key** reaches one workspace. Services in several workspaces move one workspace at a time, each with a key of
  its own.
- **The list** has a row for each Render project environment and each Blueprint, with their services together, and a row
  for each service that's in neither. Move a web service with its cron jobs and env groups in one row, so they find
  each other.
- **Each service** becomes an app: a web service a web app, a private service a private web app, a background worker a
  worker, a static site a site. A cron job becomes a scheduled command of the app built from the same repo, branch and
  folder; one on its own is left for you to add.
- **Its settings** come over: the build and start commands, the publish folder, the Dockerfile path, the pre-deploy
  command, the health check path, the build filters and auto-deploy. A disk becomes an empty volume.
- **Env groups** become shared variables, picked by the services that linked them.
- **Postgres** is copied through its external address. When its access control lets in only some addresses, a step
  says to add Gitberth's public address there first. When it lets in none, it can't be copied: start it empty and
  [import its data later](#import-data-later). **Key Value** becomes a new, empty Redis.
- **Listed**: secret files (by name: their contents aren't read), inbound IP rules, previews, and instances past the
  first (each app runs once here).

### Railway

- **The token** has full access: Railway has no read-only ones. A project token can't list projects, so it isn't taken.
- **A project** comes over as its production environment; its other environments are listed.
- **Each service** becomes an app: a web app when it has a domain, a private web app when other services reach it by its
  private name, a worker otherwise. A service with a cron schedule becomes a scheduled command, and one that runs an
  image is made as **New app › Registry image** makes an app.
- **Variables** come with Railway's references worked out, like `${{Postgres.DATABASE_URL}}` and
  `${{shared.API_KEY}}`. One that points at a database that moves here gets the new database's address. Sealed
  variables are never shown, so each has a box: type its value.
- **Shared variables** become Gitberth's shared variables, picked by the apps that use them.
- **Postgres** is copied through its public address, so it needs **Public Access** on: on Railway, the database's
  **Settings › Networking › TCP Proxy**. With it off, the review has a step: turn it on and read the project again, or
  start the database empty and [import its data later](#import-data-later). **MySQL** and **MongoDB** are copied the same
  way, onto a MySQL or MongoDB server here. **Redis** becomes a new, empty one.
- **Its settings** come over: the build and start commands, the pre-deploy command, the health check path, the watch
  paths, and the memory and CPU limits. Volumes start empty.
- **Listed**: replicas and regions (each app runs once here), and storage buckets.

### Fly.io

- **The token** from `fly tokens create org` reads one organization and can run `env` in its apps' machines, which is how
  the secrets come over. One from `fly tokens create readonly` reads everything but the secrets' values.
- **Each app** becomes an app, and each process group in its `[processes]` an app of its own, with the port and health
  checks its machines had.
- **The repo is asked**: Fly.io doesn't keep where an app's code came from. Give its repo on the review; it's built as
  New app would build it (with the repo's Dockerfile when it has one). The processes, their commands and the release
  command come from the config Fly.io ran.
- **Secrets** are never shown outside Fly.io's own machines, so Gitberth reads them in one: see
  [Values the host hides](#values-the-host-hides). With a read-only token, each has a box on the review instead. Plain
  `[env]` values come over as they are.
- **Domains**: the names the app has certificates for.
- **`release_command`** becomes the release command.
- **Postgres** is on Fly.io's private network only, so Gitberth can't copy it. Pick **Start empty here** on the review.
  After the move, open a tunnel to it from your computer with `fly proxy` (`fly mpg proxy` for Managed Postgres), dump it
  with `pg_dump -Fc`, and load the file with [Import data](databases.md#import-data) on the app's new database.
- **Listed**: volumes (they start empty: copy their files in), scheduled machines (add them as scheduled commands),
  regions and machine sizes (each app runs once here).

## A repository

**A repository** moves in what a repo's own host files say, with no host to sign in to and no token.

1. On **Where from**, click **A repository**.
2. Paste the repo's URL in **Repository**: github.com, your GitLab, a Forgejo, Gitea or Bitbucket host, or any Git
   server over https or ssh. A private repo is read with the sign-in Gitberth has for its host, as **New app** reads it.
3. Click **Continue**. When the repo has more than one branch, pick one under **Branch** (its default branch first, or
   the one a pasted link names) and click **Read it**.

Gitberth clones that branch, reads the host files at the repo's root, and goes straight to the review:

| File | What comes over |
|---|---|
| `render.yaml` (a Render Blueprint) | Every service, its env groups, and its databases, made empty. |
| `fly.toml` | The app and each process group, with its port, checks and release command. |
| `Procfile` and `app.json` | An app for each process, with `app.json`'s variables, and its Heroku Postgres and Redis add-ons, made empty. A `heroku.yml` is only noted. |
| `netlify.toml` | The site, in its base folder, with its build settings and variables. Its redirects and headers are checked, and read on every deploy. |
| `vercel.json` | One app, in its `rootDirectory`. The rest of the file is read on every deploy. |

Each app is built from that repo and branch, in the folder its file names (a `render.yaml` service that names another
repo keeps it). A variable a file declares without a value (`sync: false` in `render.yaml`, a required one in
`app.json`) has a box on the review. One the host would have made up (`generateValue`, a `generator: secret`) gets a
random value made here. An app two files describe in the same folder comes over once.

The domains a file lists (a `render.yaml` service's `domains`) come in unticked: a repo's file can name any domain, and a
name that has no DNS record yet gets one pointing here when it's added. Tick the ones that are yours.

Gitberth reads only files that are really in the clone: a host file that's a link, or one reached through a link that
leads out of the repo, is passed over as if it weren't there. Netlify's `_redirects` and `_headers` are read that way at
every deploy too.

A repo with none of these files is refused: add it with **New app › Git repository**, which works out how to build it.

## Databases

Nothing is picked for a database until you pick it. Each one the apps use has three buttons on the review, and **Move in**
waits until each has one, with a line beside it like **Pick what happens to neondb.** (the line at the top of the
project's card says it too):

| Choice | What happens |
|---|---|
| **Copy it here** | A Postgres (or MySQL, or MongoDB) of the app's own, on the server you pick under **Where** (or a new one the move sets up), with the old one's data copied in before the first deploy. Offered only for a database Gitberth has an address for that reaches it. A MySQL's variables lose their TLS options (`ssl-mode`, `sslaccept`): Gitberth's own network has none a client can check. An app whose code uses PlanetScale's serverless driver (`@planetscale/database`) can't reach a plain MySQL, so its review suggests **Leave it where it is**. A MongoDB's variables lose the options a server here refuses (`tls`, SRV's, `replicaSet`, `authSource`: its own now); its database is named as the old one was when that's free, and a connection string that names no database (Atlas's and Railway's often don't) copies the one its user has there. |
| **Start empty here** | The same new database, empty: a Postgres, MySQL or MongoDB on the server you pick, or a Redis of the app's own. The app's migrations or its own setup fill it. |
| **Leave it where it is** | Nothing is made: the apps keep the old database's address, so it has to stay reachable from this host. |

Beside the buttons, **Suggested** says what Gitberth would pick, and why: **Copy it here** when the host gave an address it
can copy the data from, and for one its app reaches with Neon's own driver (Gitberth stands in for Neon in front of the
copy); **Start empty here** when the data can't be reached from here (it can come later: see
[Import data later](#import-data-later)); **Leave it where it is** for a Neon database whose app signs people in with Neon
Auth (see [below](#a-database-its-app-can-only-reach-where-it-is)). It's only a suggestion: nothing is picked for you.

### Where a database goes

When you pick **Copy it here** or **Start empty here** for a Postgres, **Where** lists every Postgres server Gitberth can
use, with its version and how many of your apps' databases it has, like **postgres · Postgres 18.1, 3 databases**, then
**A new Postgres server**. Pick one: **Move in** waits for it (**Pick where neondb goes.**). On a Gitberth with no Postgres
server yet, **A new Postgres server** is all there is, and it's picked for you. A server that holds the database now (one
on Gitberth's own network that its address names) isn't listed: it's where the database already is.

- **A new Postgres server** is set up by the move before the databases that go on it, as **Settings › Databases › Create a
  Postgres server** sets one up (Postgres 18, on Gitberth's network), and the move waits until it takes connections. One new
  server takes every database of the move that goes on one. When it can't be set up, its databases aren't made, the apps
  that use them aren't deployed, and **Left for you** says what to do.
- When the server you pick runs an older Postgres than the database you copy, a line says so: **neondb is Postgres 17;
  postgres is 15: the copy may fail. Pick another, or a new server.** When the host doesn't say a database's version,
  Gitberth asks the database itself, through a server here, as the copy will. A copy from a newer Postgres than the
  server's stops before anything changes, and says why.

A Redis has no **Where**: **Start empty here** gives the app a Redis of its own, as **Add a database** does.

### The connection strings

The new database goes to the first app that used it, under the same variable: `DATABASE_URL` stays `DATABASE_URL`, and
Gitberth sets it from the database at every deploy. Every other variable of the project's apps that held the old
database's address, or a part of it, gets the new one's, in every scope it had (**All**, **Production**, **Previews**):

- whole URLs: `DATABASE_URL`, `POSTGRES_URL`, `POSTGRES_PRISMA_URL`, `POSTGRES_URL_NON_POOLING`, `DATABASE_URL_UNPOOLED`,
  `POSTGRES_URL_NO_SSL`, `NETLIFY_DATABASE_URL` and the like. Pooled and direct ones point at the same database: there's
  no pooler here. (For an app on Neon's own driver they point at Gitberth's stand-in for Neon instead, under the name
  that matches: see [Neon's driver on a copied database](#neons-driver-on-a-copied-database).)
- parts: `PGHOST`, `PGHOST_UNPOOLED`, `PGPORT`, `PGUSER`, `PGPASSWORD`, `PGDATABASE`, `POSTGRES_HOST`, `POSTGRES_USER`,
  `POSTGRES_PASSWORD` and `POSTGRES_DATABASE`, and a Redis's.

Each URL keeps what its old one asked of the connection that a Postgres here takes (`connect_timeout`, `application_name`,
Prisma's `schema`, `pgbouncer=true` and `connection_limit`), and gets `sslmode=disable`: Gitberth's network has no TLS,
whatever the app's client would ask by default. What a Postgres here can't take is left out: `sslmode=require` and
`verify-…`, `channel_binding`, TLS files, an address, user or password in the query, and what only the old host's proxy
reads (Neon's `options=endpoint=…`, Supabase's `supa=`). An app whose every Postgres moves here gets `PGSSLMODE=disable` in
place of one that asked for TLS (Heroku's `no-verify`, say). A Redis's URL becomes `redis://`, with nothing of the old
one's query. Under each database, the review says which variables get its address.

A variable for previews alone that pointed at another database (a Neon branch of the previews' own) stays as it was.
**Leave it where it is** changes none of them: the apps keep reaching the old database over the internet, as now.

### Variables, and which value wins

Every variable comes over in the scopes it had, as the app's own (its **Environment** tab), beside what Gitberth sets
itself (`PORT` and the rest), and the review says how many each app gets, like **inkwell gets 42 variables, in the scopes
they had**. A value moved in takes the place of the app's own of the same name and scope; nothing else the app has goes.
When a name is set in more than one place, the app gets one value of it, by one rule:

1. A database made here: Gitberth's own variable of it (`DATABASE_URL`), with the options its old URL asked for.
2. The app's own values: a **Production** or **Previews** one over one for **All**.
3. Shared variables (**Settings › Shared variables**).
4. The repo's variables on its Git host: GitHub's repo variables, GitLab's CI/CD variables.

When the rule decides anything for a project, because one of its apps' names is a shared variable too, or one of the
repo's variables, the line at the top of its card says so, like **API_KEY of shop is in the repo's GitHub variables too,
and the value moved in wins.** A shared variable that held the address of a database that moves here isn't shared: each
app that used it gets the new address as its own.

### A database its app can only reach where it is

Some apps reach their database through its host's own driver, over the web instead of Postgres's own connection: Neon's
serverless driver (`@neondatabase/serverless`), Vercel Postgres's (`@vercel/postgres`), Prisma's Neon adapter
(`@prisma/adapter-neon`), or Drizzle with Neon's driver. These only ever reach Neon, so Gitberth stands in for Neon in
front of a copy (see [below](#neons-driver-on-a-copied-database)), and the app keeps working, unchanged. Once Gitberth can
read an app's repository, the review reads its `package.json` (in a monorepo, with the repo's own packages it uses), and
for a Postgres such an app uses it suggests **Copy it here**, and says why:

> Suggested: Copy it here. inkwell talks to Neon with Neon's own driver (@neondatabase/serverless): copied here, Gitberth
> stands in for Neon's endpoint, so it works unchanged.

Left at Neon instead, a line under it says the app comes right up as it is, and that a copy would work too.

What can only stay where it is is a database whose app signs people in with Neon Auth (a `NEON_AUTH_BASE_URL`,
`NEXT_PUBLIC_NEON_AUTH_…` or `VITE_NEON_AUTH_URL` variable): its users live in that Neon database, where Neon Auth reaches
them. For it the review suggests **Leave it where it is**:

> Suggested: Leave it where it is. inkwell signs people in with Neon Auth, which keeps its users in this database: left at
> Neon, everyone can still sign in.

**Copy it here** and **Start empty here** are still there, and say what they'd do: the app's sign-ins stop working. You
pick. A repository Gitberth can't read yet is read once you give it access on the review.

An app built with its repo's own Dockerfile is the one thing the stand-in can't change: Gitberth builds that file as it is,
so a query the app makes while it builds (a page Next.js renders then) can't reach the copy. Once it runs, it can. The
review and the move's step say so for such an app. A build Gitberth writes the Dockerfile for, or Railpack's, reaches it.

### Neon's driver on a copied database

Neon's driver doesn't open a Postgres connection: it sends each query over the web to Neon, either as a web request
(`https://api.…/sql`) or over a WebSocket to the database's own address. So Gitberth can put a stand-in in front of a
copied database that answers those the way Neon does, and the app keeps its code. Think of it as a forwarding address:
the app writes to the same kind of address it always did, and the stand-in hands everything to the Postgres here.

There's one stand-in for each Postgres server, a small container of Gitberth's own called `gitberth-neon-<server>`. Apps
reach it on Gitberth's network as `db.<server>.neon.gitberth.internal`, and as `db-pooler.<server>.neon.gitberth.internal`
for a variable that held Neon's pooled address (`@vercel/postgres` needs `-pooler` in `POSTGRES_URL`). Nothing about it
is open on the host or the LAN. It signs in to Postgres with the app's own role and password, the ones in its connection
string, so it keeps no password of its own. It also answers Postgres's own connections on port 5432 at the same
address, so a migration or `psql` that reads the same `DATABASE_URL` works too.

The stand-in's connections are encrypted with a certificate from a small certificate authority that Gitberth makes once
and keeps in its data folder, where its key stays, and which a backup saves with the rest of Gitberth's data. It can only
vouch for names under `neon.gitberth.internal`: never for another website, and never for an address. The app gets that
authority's certificate as a file, `/etc/gitberth/neon-ca.pem`, and the variable `NODE_EXTRA_CA_CERTS` pointing at it,
which Node reads when it starts: Node then trusts the stand-in, with no change to the code.

The move sets it all up once the data is copied, and the database's step says so, like **inkwell reaches it with Neon's
own driver through Gitberth's stand-in for Neon (DATABASE_URL_UNPOOLED, PGHOST and NODE_EXTRA_CA_CERTS set)**: the
stand-in, the certificate as one of the app's [config files](terminal-and-files.md#config-files), and every variable that
held the database's address pointed at the stand-in, in each scope it had. Gitberth's own variable of the database
(`DATABASE_URL`) points there at every deploy. A variable that held Neon's pooled address gets the pooled-looking name, any
other the direct one; one whose value the host never showed goes by its name (`…_UNPOOLED` and `…NON_POOLING` are
direct). When the stand-in can't be set up, **Left for you** says why.

The app's build gets the same: `NODE_EXTRA_CA_CERTS` reaches it, and so does the certificate, at the same path (see
[config files in the build](terminal-and-files.md#in-the-build-too)), so a Next.js page that queries the database while
it's built works too. That's for a build Gitberth writes the Dockerfile for, and Railpack's; a repo's own Dockerfile is
built as it is.

Gitberth starts the stand-in again after a reboot and makes it again when Gitberth is updated, and it removes it once no
app's database goes through it. It doesn't take Neon's sign-in by token (the driver's `authToken`, Neon's row-level
security), and the review can't tell from `package.json` that an app uses it: leave such an app's database at Neon.

### What copied means

Gitberth copies the data with Postgres's own tools, as [Import data](databases.md#import-data) does: `pg_dump` reads the
old database, and `pg_restore` writes the new one, inside Gitberth's Postgres server. The tables and their rows, views,
sequences and functions come over, owned by the app's own role. What had to be left out, like an extension only a
superuser can make, is listed in the step.

The old database is only read. It keeps running and taking writes, so the copy is its data as it was at the move. For an
app whose data changes all the time, copy it again just before you switch its domains: **Import data** on its database,
from the old database's connection string, with **Replace what's there**.

A copy that fails holds back the first deploy of the apps that use the database, and **Left for you** says to import it
again with **Replace what's there**, then deploy.

### Import data later

A database Gitberth can't reach from here can't be copied by the move: Fly.io's Postgres, a Render Postgres closed to
outside addresses, a Railway one with Public Access off. Pick **Start empty here**, so the app gets a new, empty database,
and **Left for you** reminds you. Then make a dump where the database is (`pg_dump -Fc`), and load it with **Import data**
and **Upload a dump** on the app's **Settings › Databases**. See [Import data](databases.md#import-data).

## Domains

Each domain left ticked on the review is added to its app, with its route in your Cloudflare Tunnel. Its DNS isn't
touched: it still sends visitors to the old host, and nothing changes for them until you switch it. The app's **Network**
tab lists such a domain as **Not working**, with **Its DNS points somewhere else (…)** and a **Point it here** button.

Switch each domain once its app works here:

1. Open the app's page and click the **Network** tab.
2. In the **Domains** card, click **Point it here** next to the domain, and confirm.
   Gitberth replaces the domain's DNS records in Cloudflare with one that sends it to your tunnel, and the domain turns
   **Live**. Some visitors reach the old host for a while still, until the old record runs out in their DNS caches.

- **A redirect to the `www` or apex twin** (`www.example.com` to `example.com`) comes over as that domain's
  [www redirect](domains.md#www-and-the-apex). A redirect to anywhere else is left for you to set up where its DNS is.
- **A domain whose zone isn't on your Cloudflare account** says **Gitberth's token can't see a Cloudflare zone for it…**.
  Add the domain to that Cloudflare account first: Cloudflare copies its records, so visitors still reach the old host.
  Change its nameservers at the registrar, then click **Point it here**.

## After the move

1. **Check each app on its LAN address.** Its first deploy's step says where it came up, like
   `http://192.168.50.10:3001`: open it from there, or from its page's header. Try what matters: its pages, a sign-in,
   its data. When [Sites](sites.md) has a domain here, each web app also gets a sites address as it comes up, like
   `https://3fa9.example.net`, so it's public at once while its own domain still points at the old host: the step says
   **…and is public at https://3fa9.example.net until you point example.com here**, and links it. A web app that didn't
   come up gets one too: its line in **Left for you** ends **It's public at https://3fa9.example.net once it answers**,
   so fixing it and deploying again is all it takes. Its page's **Site name** card changes or removes it.
2. **Do what's left.** Each line of **Left for you** says what the move couldn't do, and how: a value to type, a
   scheduled command to add, a volume's files to copy in with the app's **Files** tab.
3. **Switch the domains** one at a time, with **Point it here** (see [Domains](#domains)). Copy a busy database again
   first (see [What copied means](#what-copied-means)).
4. **Turn the old host off.** When nothing reaches it any more, stop or delete the apps there. Keep its databases until
   you're sure the copies here have everything.

A project moves once. After the move, Gitberth never contacts the old host again: its token is forgotten, and a change
made there later doesn't follow. Make it on the app here.

## What isn't done yet

- A Redis's data isn't copied. A MySQL is copied onto a MySQL server (MariaDB isn't offered as its Where). A MongoDB copy
  takes one database: an old host's user with several, and a connection string that names none, says which to name.
- Netlify Functions, Netlify Forms and Netlify Identity don't run here. Vercel Functions in an `api/` folder do
  ([Functions in an api/ folder](functions.md)), but not Go or Ruby ones, nor an `api/` folder next to a framework with
  its own server.
- A Heroku app's code comes from the repo you give, and so does a Fly.io app's: copying the code from Heroku's own Git,
  or running a Fly.io app's image from Fly.io's registry, comes later. A Netlify site deployed by hand, with no repo,
  can't come over as its files yet.
- Production comes over, with the previews' variables where the host had them, and Vercel's custom environments as
  environments: branch deploys, and the custom environments' domains, are listed, not brought over. Railway's, Render's
  and Fly.io's other environments aren't read.
- `render.yaml` and `fly.toml` are read once, when A repository moves an app in, and their values go into the apps'
  settings. Only `vercel.json`, `netlify.toml` and the Procfile (for the app's process) are read again on every deploy.

## Related

- [Add an app](add-an-app.md)
- [Databases](databases.md#import-data)
- [Domains](domains.md)
- [Environment variables](environment-variables.md#shared-variables)
- [App settings: Build and start](../reference/app-settings.md#build-and-start)
- [How Gitberth builds each kind of project](../reference/build-detection.md)
