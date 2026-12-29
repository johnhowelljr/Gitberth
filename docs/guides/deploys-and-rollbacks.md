# Deploys and rollbacks

A deploy builds a Git app's image from its repository and swaps the running container for a new one. Gitberth deploys by
itself when the branch gets a new commit, and you can deploy by hand. This page covers when deploys happen, which commits
are skipped, how to read the deploy log, what Gitberth checks before a new version takes over, waiting for your CI's
checks before going live, a release command that runs before it does, how failed builds are retried, and how to roll back
to an earlier version.

Deploys are for Git apps and [Compose apps](compose-apps.md). An app that runs an image is updated, and rolled back, from
its **Updates** card instead; see [Image updates](updates.md).

## From a push to live

```mermaid
flowchart TD
    push["You push to the<br/>app's branch"] -->|"checked every 30 s"| watcher["Gitberth sees<br/>the new commit"]
    push -->|"instant deploys"| webhook["GitHub or GitLab calls<br/>Gitberth through the tunnel"]
    webhook --> watcher
    watcher --> queued["Queued: one deploy<br/>at a time per app"]
    queued --> clone["Cloning the branch's<br/>newest commit"]
    clone --> filters{"Only filtered<br/>files changed,<br/>or [skip ci]?"}
    filters -->|"yes"| skipped["Skipped: the running<br/>version stays"]
    filters -->|"no: status pending"| build["Building the image"]
    build -->|"build fails"| failed["Failed: the running<br/>version stays"]
    build --> start["Starting the<br/>new container"]
    start --> checks{"Up 15 s, healthy,<br/>health URL<br/>answers?"}
    checks -->|"no"| rolled["Rolled back: the<br/>old container runs"]
    checks -->|"yes"| live["Succeeded: live,<br/>domains point at it"]
```

When the app waits for checks, a new commit's deploy waits between the build and the start for the commit's checks (your
CI) to pass: see [Wait for checks before going live](#wait-for-checks-before-going-live).

The commit gets a status on GitHub or GitLab as it goes: pending once it builds, then success (a skipped commit gets
success too) or failure. See [Commit statuses](github-integration.md#commit-statuses). A failed deploy can also send a
[notification](notifications.md). [How deploys work](../concepts/how-deploys-work.md) goes through each step in detail.

## When a deploy happens

Each deploy records what started it:

| Trigger | When |
|---|---|
| **First deploy** | You created the app with **Create and deploy**. |
| **New commit** | Gitberth saw a new commit on the app's branch. |
| **Push on GitHub**, **Push on GitLab** | GitHub or GitLab told Gitberth about the push the moment it happened ([instant deploys](github-integration.md#instant-deploys)). |
| **Manual** | You clicked **Deploy** on the app's page. |
| **Settings change** | You applied settings that need a new container. This deploy reuses the current image and builds nothing. |
| **Start** | You started a stopped app whose saved settings weren't live yet, one that was never deployed, or one whose container is gone. |
| **Rollback** | You clicked **Roll back to this** on an earlier deploy. |
| **Automatic retry** | Gitberth tried a commit again after its build failed. See [Retries](#retries). |
| **Scheduled restart** | The app's [scheduled restart](scheduled-jobs-and-restarts.md#scheduled-restarts) came due. |
| **Brought back** | Gitberth made the app's container again because it was gone, from its last image without a build, or built it again from the commit it ran when its image was gone too. See [When an app stops by itself](health-and-monitoring.md#when-an-app-stops-by-itself). |
| **Promoted** | You promoted one of the app's [previews](previews.md#promote-to-production): production builds its commit. |
| **Deploy hook "Contentful"** | Something called one of the app's [deploy hooks](deploy-hooks.md), named in quotes. |
| **Base image update** | An image its Dockerfile starts from got a new build: the commit it runs is built again with its base images pulled (see [Base image updates](updates.md#base-image-updates)). |

When a person or an [API token](ai-agents.md) asked for the deploy, its page and the **Activity** tab say who, next to the
trigger: **by admin**, or **by the token Claude Code**. A deploy Gitberth started on its own (a new commit, a schedule)
names no one.

## Automatic deploys

Gitberth checks every watched repository for new commits every 30 seconds, with one `git ls-remote` per repository, however
many apps use it. When an app's branch has a commit it hasn't run or tried yet, it deploys it. A repository whose webhook
works ([instant deploys](github-integration.md#instant-deploys)) tells Gitberth about a push at once, so Gitberth asks it
only every 10 minutes, in case a delivery was lost ([how often Gitberth still checks](github-integration.md#how-often-gitberth-still-checks)).

- **Change how often.** Go to **Settings** › **Deploys** and set **Check for new commits every**, from 10 to 3600 seconds.
  Saving it also checks right away.

  ![Settings, Deploys, with how often Gitberth checks for new commits](../images/settings-deploys.webp)

- **Turn it off for one app.** Turn off **Deploy on push** in the app's **Settings** › **Source**. The app then deploys
  only when you click **Deploy**.
- **Stopped apps aren't deployed.** While an app is stopped, Gitberth doesn't watch its branch.
- **A commit is deployed once.** A commit that was already tried isn't deployed again as if it were new, so a broken
  commit doesn't loop. See [Retries](#retries) for the exceptions.
- **Some commits are skipped.** A commit that changes only files the app's build filters leave out, or whose message
  says `[skip ci]`, isn't deployed by itself. See [Skip commits that don't need a deploy](#skip-commits-that-dont-need-a-deploy).
- If GitHub or GitLab can't be reached, Gitberth tries that repository again 5 minutes later.

## Skip commits that don't need a deploy

A commit that only changes the docs doesn't need a new build. Like Vercel's Ignored Build Step and Railway's watch
paths, Gitberth leaves such a commit alone: its deploy ends **Skipped**, nothing is built, and the app keeps running the
version it runs. A commit is asked, in this order: its message, its `vercel.json`'s branches that don't deploy, the
build filters, then the ignored build step.

### Build filters

Set them in the app's **Settings** › **Source**, one pattern per line:

- **Watch paths**: a new commit deploys by itself only when it changes a file one of these matches. Empty means any file.
- **Ignored paths**: a commit whose changed files all match these doesn't deploy by itself.

With both, a commit deploys when it changes a watched file that isn't ignored. Saving them restarts and rebuilds
nothing.

Patterns work like the lines of a `.gitignore`, from the repo's root:

| Pattern | Matches |
|---|---|
| `*.md` | Every Markdown file, in any folder. |
| `README.md` | Every file called `README.md`, in any folder. |
| `docs/` | Every folder called `docs`, and everything in it. |
| `/website/` | Only the `website` folder at the root, and everything in it. |
| `docs/**` | Everything in the root's `docs` folder. |
| `src/**/*.ts` | Every `.ts` file in `src` or a folder in it. |
| `config?.json` | `config1.json` or `configA.json`: `?` is one character. |

- `*` matches within one name, `**` any number of folders, and `?` one character.
- A pattern without a slash matches a name at any depth. One with a slash at its start or in its middle is anchored to
  the repo's root; a leading `/` only anchors.
- A trailing `/` means a folder and everything in it.
- Blank lines and lines that start with `#` are left out. `\` takes the next character as it is, as in `\#notes.md`.
- `!` gives back what an earlier pattern in the same field took: the last pattern that matches a file decides, as in a
  `.gitignore`. So **Watch paths** `src/**` then `!src/**/*.md` watches everything in `src` except Markdown, and
  **Ignored paths** `docs/**` then `!docs/api.md` leaves out `docs` but still deploys for `docs/api.md`. Unlike git, a
  file comes back even when an earlier pattern took its whole folder. A field of only `!` lines would do nothing, so
  Gitberth refuses it when you save. `\!` starts a pattern with a real `!`.
- A field takes at most 50 patterns of at most 200 characters each.

For an app in a subfolder, **Watch website/** under **Watch paths** fills in its folder with one click. It isn't the
default, because an app in a subfolder can build from the repo's root and use the rest of it, like a shared package:
add those folders too.

Gitberth compares the new commit with the commit the app runs, not with the one before it. So the changes of skipped
commits add up: when a later commit changes a watched file, it's built with all of them.

### Commit messages

A commit whose message says `[skip deploy]`, `[deploy skip]`, `[skip gitberth]`, `[skip ci]`, `[ci skip]` or `[no ci]`
isn't deployed by itself, in any case and anywhere in its subject or body. It needs no build filter.

### Ignored build step

A command that decides, as Vercel's Ignored Build Step does: before a new commit deploys by itself, Gitberth runs it,
and **exit 0 skips the commit**. Any other exit builds it. Set it in the app's **Settings** › **Source**, under the
build filters, or in the repository's `vercel.json`:

```json
{ "ignoreCommand": "git diff --quiet HEAD^ HEAD -- ." }
```

When both are set, `vercel.json`'s is used, as on Vercel, and the setting says so. The deploy log, and the API's
`get_app`, show the command with a secret it carries hidden (a `--token`, a `KEY=value` with a secret name, a header
like `Authorization: Bearer …`), as they show the app's command. Common commands:

| Command | Builds when |
|---|---|
| `git diff --quiet HEAD^ HEAD -- .` | The newest commit changed a file in the app's folder. |
| `git diff --quiet HEAD^ HEAD -- . ../../packages/ui` | It changed the app's folder or a shared package (an app in `apps/web`). |
| `git diff --quiet $VERCEL_GIT_PREVIOUS_SHA HEAD -- .` | Anything in the app's folder changed since the commit the app runs. |
| `npx turbo-ignore` | Turborepo says the app is affected. |
| `bash ignore.sh` | Your script in the app's folder exits with 1. |
| `[ "$VERCEL_ENV" = production ] && exit 1 \|\| exit 0` | It's production: previews never build by themselves. |

What it runs with:

- **A throwaway container** of `node:24-bookworm` (pinned), which has git, bash, curl and Node. The first run pulls it;
  that time isn't counted. The command runs with `bash -c`, in the app's folder of the repository (`/vercel/path0`, its
  subfolder for an app in one), sandboxed like a build's steps: the internet, but none of Gitberth's containers by
  name, no privileges to gain, 1 GiB of memory.
- **The commit's last 10 commits**, as Vercel's clone has them, so `git diff HEAD^ HEAD` works, and the commit the app
  runs, so `$VERCEL_GIT_PREVIOUS_SHA` does too.
- **Vercel's variables**: `VERCEL=1`, `CI=1`, `VERCEL_ENV` (`production` or `preview`), `VERCEL_GIT_COMMIT_REF`,
  `VERCEL_GIT_COMMIT_SHA`, `VERCEL_GIT_PREVIOUS_SHA`, `VERCEL_GIT_REPO_OWNER`, `VERCEL_GIT_REPO_SLUG`,
  `VERCEL_GIT_PULL_REQUEST_ID` and the rest, and the app's own variables for that environment. A preview of a pull
  request from a fork gets none of the app's secrets, as its build doesn't.
- **60 seconds.** A command still running then is stopped, and the commit is built. So is one that can't run at all
  (the image can't be pulled, Docker refuses the container). The log says which.

What it printed goes into the deploy's log, with secret values hidden. It's asked only after the build filters let a
commit through, and only for new commits: **Deploy** by hand always builds. A change to it needs no new build.

### Branches that don't deploy

`vercel.json`'s `git.deploymentEnabled` turns off automatic deploys, as on Vercel:

```json
{ "git": { "deploymentEnabled": { "dev": false, "internal-*": false } } }
```

- `false` for a branch, or for a pattern like `internal-*` (`*` is any characters but `/`, `**` any at all), and its
  new commits don't deploy by themselves: the production branch's deploy ends **Skipped**, and the other branches get
  no previews (a preview it has is removed). A branch that several rules match deploys when any of them says `true`.
- `"deploymentEnabled": false` turns them all off: no commit deploys by itself, and there are no previews. The older
  `"github": { "enabled": false }` counts the same.
- **Deploy** by hand still builds.

Each new commit is checked against its own `vercel.json`, so a commit that turns deploys back on deploys. The app's
**Settings** › **Source** shows what its last production build's `vercel.json` turns off, such as **vercel.json: main
doesn't deploy by itself**, and its previews follow that until the next production build.

### What a skipped commit does

- **Only new commits are skipped**, the ones the watcher or a webhook from GitHub or GitLab starts. **Deploy**, a first deploy, a
  retry, a promote, a rollback, a restart and a settings change always build or run.
- **When Gitberth can't tell, it builds.** The log says why: no commit has run yet, the commit that runs is gone from
  the repository (after a force-push), or git can't compare the two. It builds too when there's no version to keep running,
  because the app was never deployed or its image was removed.
- **The running version stays.** The app keeps its commit, image, container and domains. Nothing is pruned or routed,
  and no notification is sent.
- **It isn't tried again.** The commit counts as tried, so it doesn't deploy by itself later. To build it anyway, click
  **Deploy**.
- **The deploy says why.** Its page shows **Skipped: the running version stays** with the reason, such as **Only files
  the build filters leave out changed: README.md, docs/guide.md** or **The commit message says [skip ci]**, and its log
  says the same.
- **GitHub or GitLab gets a success.** The commit's status is **Skipped: nothing the app builds from changed**, **Skipped: the
  commit asked not to be deployed**, **Skipped: the ignored build step said to skip it** or **Skipped: vercel.json turns
  off automatic deploys of the branch**, linking to the deploy's log, so branch protection that requires Gitberth's
  status still passes. See [Commit statuses](github-integration.md#commit-statuses).

A preview's new commits go through its parent's build filters and ignored build step, compared with the commit the
preview runs. Like every skip, the ignored build step only skips a commit when there's a version to keep running: a
preview's first commit, and any commit while nothing runs, is built without asking it. See
[Preview deployments](previews.md).

## Deploy by hand

Click **Deploy** on the app's page. Gitberth clones the branch's latest commit, builds it and opens the deploy's page.
It goes live as soon as it's built, even when the app [waits for checks](#wait-for-checks-before-going-live): to wait for
them, click **⋯** › **Deploy after its checks pass** instead.

### Without the build cache

Docker keeps each step of a build in its build cache and doesn't run a step again when nothing it uses changed. To build
every step again, click **⋯** › **Deploy without the build cache** on the app's page. Docker pulls the base images too, so
a newer image under the same tag (`node:24`) is used; a base image that's only on this host, in no registry, is used as it
is. Use it when a build gives a result the cache got wrong. It takes
longer than a usual build. The deploy's page and the app's **Activity** tab say **Without the build cache**.

The new image takes the commit's tag (`gitberth/<app>:<commit>`), which the image the app runs has when it runs the same
commit. When the new version doesn't pass its checks, the tag goes back to the image the app runs, and the log says
**… names the image the app runs again.**: a settings change or a restart afterwards starts that image, not the one that
failed.

For an app [Railpack](../reference/railpack.md) builds, every step runs again too, and the tools' versions are looked up
again instead of kept from the running image, so Node.js 22 can move to its newest release. The log says **… with
Railpack without the build cache: every step runs again, and the tools' versions are looked up again**.

When only a base image moved, **Rebuild** on the app's **Base images** card (or its **Base image updates** set to
**Rebuild**) pulls the base images and keeps the cache: see [Base image updates](updates.md#base-image-updates).

To clear the whole build cache, see [Settings › Disk](../reference/gitberth-settings.md#disk). Gitberth also removes the
build cache no build used for a week by itself, and more of it when Docker's disk gets low.

## The deploy page

A deploy's page shows its number, its state, what started it, the commit with its message and author, when it started,
how long it took, and the image it built (such as `gitberth/website:3f9c2a1`). Below is the **Build and deploy log**, which
follows the deploy live.

![A deploy's page with its build and deploy log](../images/deploy-log.webp)

The state is one of **Queued**, **Cloning**, **Building**, **Waiting for checks** (built, and waiting for the commit's
checks: see [Wait for checks before going live](#wait-for-checks-before-going-live)), **Starting**, **Rolling out** (a
[rolling release](rolling-releases.md): the new version has a share of the visitors), **Succeeded**,
**Failed**, **Rolled back**, **Cancelled** or **Skipped**.

- While it runs, **Cancel** stops it. The running container isn't touched.
- When it succeeds, a **Live** box shows where the app answers, and **Open** opens it.
- When it fails, **The deploy failed** says why. **Rolled back: the old version kept running** means the build worked
  but the new container didn't pass its checks. **What's wrong and how to fix it** below it names the cause, and a button
  has Gitberth fix it: see [What's wrong and how to fix it](#whats-wrong-and-how-to-fix-it).
- During a [rolling release](rolling-releases.md), **Rolling release** above the log shows its stage, each version's share
  and errors, **Advance** and **Roll back**, and how it ended once it's over.
- When it was skipped, **Skipped: the running version stays** says why. See
  [Skip commits that don't need a deploy](#skip-commits-that-dont-need-a-deploy).
- **Without the build cache** next to the trigger means every step was built again.
- **Back to the app** returns to the app's page.

The log shows each step, in order:

- How many variables came from the repo's GitHub or GitLab variables, if any.
- **Cloning** the repository and branch, then the **Commit** it got.
- For a new commit with build filters, what the filters found: **The build filters let it through: src/app.ts changed
  since 3f9c2a1**, or **Skipped: …** and the end of the deploy.
- **Detected …** with the generated Dockerfile, **Using the repo's …** Dockerfile, or **Using your custom Dockerfile**,
  with any warnings. For a [Railpack build](../reference/railpack.md): **Gitberth doesn't know this kind of project, so
  Railpack builds it** (or **Building with Railpack, as the app's settings say**), then **Planning the build with
  Railpack 0.46.1** with Railpack's plan, and what it found, such as **Railpack found Shell script with Railpack**.
- **Building** the image, and **without the build cache** when you chose that. Gitberth builds one image at a time;
  another deploy waits with **Waiting for another build to finish…**. A build reaches the containers on Gitberth's
  network by name, such as `postgres:5432`, so it can run database migrations; the log lists them after **Reachable by
  name while building**. A Railpack build ends with **Adding Gitberth's labels to the image, and PORT=8080**.
- Which of Vercel's variables are set.
- **Starting the new container**, then **Checking that it stays up for 15 seconds…**, and the health URL, if you set one.
- **Deploy succeeded**, and the app's domains, if it has any.

To find an older deploy's log, click **Log** next to it on the app's **Activity** tab.

## What's wrong and how to fix it

When a deploy fails or is rolled back, Gitberth reads its log together with the app's settings and shows **What's wrong
and how to fix it** above the log. Each thing it found says what's wrong and why, the line of the log that says so, and
how to fix it yourself, with a link to the setting. Where Gitberth can fix it, there's a button too:

- **Fix it** does what's written next to it: it changes the app's settings as you would on its tabs, then deploys the
  app. The change is in the [audit log](audit-log.md), and you can change it back.
- **Fix all** does every fix, then deploys the app once.
- **Save and deploy** is for values only you know, such as a payment service's key: type them in, and Gitberth saves them
  on the app's **Environment** tab. Those that look like secrets are marked **Secret**.
- **Deploy again** is for what passes by itself, such as a download that broke off.

What Gitberth can fix:

| What's wrong | What Gitberth does |
|---|---|
| The app can't write to a folder, such as `/data`, because it has no volume there | Adds the volume |
| The app has a volume there, and its files belong to another user, or it's read-only | Gives the files to the user the app runs as, or makes the volume **read and write** |
| It writes next to its own code, and **Read-only root** is on | Turns **Read-only root** off |
| A setting is missing | Makes up a long random value for a secret only the app uses, sets the app's own address to its main domain, passes a variable to the build that only the running app had, or asks you for the value |
| A setting holds half an address, such as `shop.example.com` | Puts `https://` in front of it |
| It has no database, or looks for one on `localhost` | Makes one and puts its address in the variable the app reads |
| It asks its database for an encrypted connection, and the database has none | Sets `sslmode=disable` in the database's address |
| Its database has no tables yet | Sets the framework's command (Prisma, Django, Rails, Laravel) as the [release command](#release-command) |
| It listens on another port than its web port, only inside its container, or on a port under 1024 that its user may not open | Sets the web port, or the variable that has it listen for everyone |
| A host port it publishes is taken | Picks a free one |
| Its health URL answers 404, or asks for a sign-in | Takes the health URL away |
| It ran out of memory | Doubles its memory limit, to at least 512 MB |
| Its lock file is missing or doesn't fit `package.json`, its packages don't fit together, or it needs another Node.js version | Sets the install command or the Node.js version |
| A package needs git or a compiler to install, and the build image has none | Has the build put them in first |
| `NODE_ENV=production` or `CI` stops the build | Keeps `NODE_ENV` for the running app, or sets `CI` to `false` for the build |

Some things only you can fix: code that doesn't compile, a package that isn't installed, a base image that doesn't exist,
a wrong password, or anything about how your own Dockerfile builds. Those are shown with their line and what to do,
without a button. When Gitberth doesn't know the failure, it shows the line of the log that looks most like the reason.

A preview's settings are its app's, and a Compose app's are in its Compose file. For those two the panel says what's
wrong and how to fix it, and you make the change there.

An app's **Overview** shows the same while its last deploy failed, and when its container doesn't stay up, read from the
container's output. While the app runs well, **Worth a look** there warns of what goes wrong later: files the app keeps in
its container instead of a volume, which the next deploy would throw away, and variables that still have an example's
value (`https://your-address`, `changeme`). **Don't show again** puts one away.

A fix needs the Developer role, as changing the settings and deploying do; a Viewer sees what's wrong and how to fix it.
See [Users and roles](users.md).

### A new volume

Docker makes a new volume empty, and only root can write in it. When a deploy brings a volume the app didn't have, and the
app's image runs as another user, Gitberth gives the volume to that user before the app starts.

When the running version kept files in that folder, inside its own container, the deploy copies them into the volume: after
the old container has stopped, and before the new one starts. The release command runs after the copy. If the new version
then fails its checks, the old one goes on with its own files, and the next deploy copies them again.

## What Gitberth checks before the new version takes over

- **A failed build never touches the running container.** The app keeps running the last good version.
- **The new container must stay up for 15 seconds**: no exit, no restart, and, if the image has a `HEALTHCHECK`, not
  unhealthy. If the image's check is still starting, Gitberth waits up to another 60 seconds for it to report healthy.
- **It must answer the health URL**, if you set one in **Settings** › **General**, with a status below 400 within 60
  seconds.
- **If it fails a check, the previous container comes back.** Gitberth removes the new one, starts the old one again and
  shows the new container's last output in the log. The deploy ends as **Rolled back**.

### Downtime

An app with a domain is deployed without downtime for its domain's visitors, when it can be. The new version starts next
to the old one on a spare port, passes the same checks, and the tunnel moves the domain to it before the old one stops.
That needs domains turned on, a running app with no volume, a web port published on the host, and `cloudflared` on the
host's network. The log says when it can't, and why.

Every other deploy swaps the containers with a few seconds offline: the old one stops, then the new one starts on the
same host port. Visitors who use the host port rather than the domain always see that gap.
[How deploys work](../concepts/how-deploys-work.md) describes both, step by step.

### Rolling releases

With **Rolling releases** on (**Settings** › **Source**), a new version that passed its checks gets a share of the domains'
visitors first, 10% for 5 minutes unless you set other stages, while the running version keeps the rest; then everyone,
or it's rolled back, by you or by itself when its server errors go up. Its deploy is **Rolling out** meanwhile, and its
page shows the stage, both versions' numbers, **Advance** and **Roll back**. [Rolling releases](rolling-releases.md) has
the stages, the rule and the limits.

## Wait for checks before going live

Gitberth can hold a new commit back until your CI says it's good, as Vercel's deployment checks do: the deploy builds the
new version as usual, then waits for the commit's checks on its Git host before it takes over. The running version keeps
serving the whole time, and nothing of it changes until the checks pass.

1. Open the app's **Settings** › **Source**.
2. Under **Wait for checks before going live**, pick **All checks**, or **These checks** and write the checks' names, one
   per line.
3. If you like, turn on **Previews wait too**, and change **Give up after** (60 minutes unless you change it, up to 720).
4. Click **Review and apply**. Nothing restarts: the next new commit waits.

With the API or an agent, it's `update_app_settings` with `wait_for_checks` (`off`, `all` or `named`), `check_names`,
`checks_for_previews` and `checks_minutes`; `get_app` shows it. See [the API reference](../reference/api.md#update_app_settings).

Gitberth reads the checks with the credentials it already has for the repository:

| Host | What counts as a check |
|---|---|
| GitHub | The commit's check runs (each GitHub Actions job, and other apps' checks) and its commit statuses. A fine-grained token needs **Checks: Read-only** and **Commit statuses: Read-only** on the repo; a classic one the `repo` scope. Without a token, a public repo is read within GitHub's limit of 60 calls an hour. |
| GitLab | The commit's pipeline jobs and the statuses others set on it. When it lists no job, its pipeline counts as one check named `pipeline`, so one that failed before it had any jobs (an error in `.gitlab-ci.yml`) fails the deploy. The token needs `read_api` (or `api`). |
| Forgejo, Gitea | The commit's statuses (Forgejo and Gitea Actions set one for each job). |
| Bitbucket | The commit's build statuses (Bitbucket Pipelines sets them). |
| A plain Git server | Nothing: it has no API to read them from, so the setting isn't there. |

Every 20 to 30 seconds, Gitberth reads them again and decides:

- **All of them passed: it goes live.** A check passes on success, and also when it was skipped or ended neutral (as a
  GitLab job allowed to fail, or a Forgejo **warning**). The log says **Checks passed: build, test**, then the new
  container starts and is checked as usual.
- **One failed or was cancelled: it ends Failed.** The page says **CI didn't pass: build (failure)**, the running version
  stays, and a [notification](notifications.md) for a failed deploy goes out when that's on.
- **Not all done in time: it ends Failed.** After **Give up after**, the page says **CI didn't finish in 60 minutes:
  test (in progress)**.
- **A check that hasn't appeared counts as not finished.** Under **These checks**, a name the commit doesn't have keeps it
  waiting (**build (not there yet)**). Under **All checks**, a commit with no checks at all waits too, until the time runs
  out: when your CI skips some commits (a workflow's `paths`), leave those out of Gitberth's deploys too with
  [build filters](#build-filters), or name the checks.
- **Gitberth's own status never counts**, any app's (**Gitberth: website**), so two apps of one repository never wait on
  each other.
- **When the host can't be read** (it's down, or the token lacks a permission), Gitberth asks again at the next look, and
  the page says why. When its rate limit is used up, Gitberth leaves it alone as long as it asks. When the time runs out,
  the error names what stood in the way.

While it waits, the deploy's state is **Waiting for checks**, and its page says where the checks are: **Waiting for
checks: build (in progress), test (queued)**. **Cancel** ends the wait, and the running version stays. Commits pushed
meanwhile wait for it, as for any deploy under way: when this one ends, the newest of them builds and waits for its own
checks. So does an update of Gitberth itself. A [Compose app](compose-apps.md) waits once its services are built, before
any of them is brought up. With the API, `get_deployment` says `waiting_for` while it waits.

Which deploys wait:

- **A new commit that deploys by itself** (Gitberth saw it, or a webhook said so), and Gitberth's [retry](#retries) of
  one whose deploy failed. A commit whose checks failed is read again at its retry 15 minutes later, so re-running a
  failed job in your CI can still bring it live.
- **Not a manual deploy.** **Deploy** goes live as soon as it's built. To wait anyway, click **⋯** › **Deploy after its
  checks pass** (`deploy_app` with `wait_for_checks`, with the API). A promote, a rollback, a restart, a settings change,
  a [deploy hook](deploy-hooks.md)'s deploy and a base image rebuild don't wait either.
- **Previews** only when **Previews wait too** is on. See [Previews and your CI](previews.md#previews-and-your-ci).

Write each name under **These checks** as your Git host names the check. Names compare without regard to case; up to 20
names, each up to 100 characters.

- **GitHub**: a workflow job's name (`build`), or the way GitHub's pages show it, `CI / build (push)`; a matrix job by its
  whole name (`test (ubuntu-latest, 22)`); a commit status by its context (`ci/circleci: build`).
- **GitLab**: the job's name (`test`), or `pipeline` for the pipeline of a commit that lists no jobs.
- **Forgejo and Gitea**: the status's context, as the commit's page shows it.
- **Bitbucket**: the build status's name, or its key.

## Release command

A release command runs once for each new version, before it takes over: database migrations, such as `npm run migrate`
or `python manage.py migrate`. It runs in a one-off container of the new version's image, with the variables, volumes
and networks the new container gets, but no ports, no domains and no restart policy, so nothing reaches it while it runs.
Its output is in the deploy log, with secret values masked like the rest of the log.

Every app can have one, whatever its source. A Git or uploaded app runs it on each deploy of a new version. A
[Compose app](compose-apps.md) runs it with `docker compose run` in a one-off container of its web service, or of the
service you pick. The services it depends on are used as they run: they change only once the new release takes over, so
a release command that fails leaves them as they were. On the app's first deploy, or when one of them isn't running,
they're started first. An app that runs an image runs it before an
[update](updates.md), a rollback or a new image or tag replaces its container.

An app on a [Proxmox server](proxmox-servers.md#release-command) runs it in its new container there instead, once the
old container has stopped and the volumes have moved, before its app starts: its two containers can't run at once there,
so the app is down while the command runs. One that fails puts the old container back.

### Set a release command

1. Open the app's **Settings** tab and go to **Release command**.
2. Type the command. It runs with `/bin/sh -c`, so `&&` joins several, and the image needs a shell.
3. Change **Time limit** if it needs longer than 10 minutes. It can be up to 60.
4. For a Compose app, pick the **Service** whose new container runs it.
5. Click **Save release command**. Nothing restarts: it runs from the app's next new version on.

To remove it, empty the field and save. Each change is recorded in the [audit log](audit-log.md). A
[preview](previews.md) runs its parent's release command, with its own variables and databases.

### When it runs

It runs when the image changes: a deploy that builds (a new commit, **Deploy**, a deploy hook, a new upload, a promote),
a rollback to an earlier version, and an image app's update, rollback or new image. It doesn't run on a restart, a
scheduled restart, or a settings change that recreates the container on the same image. The migrations Gitberth's build
detection runs when a container starts stay as they are.

### When it fails

A command that ends with a non-zero exit code, or still runs at its time limit, stops the deploy: it ends as **Failed**,
the log shows the command's output and says why, and the running version stays as it was, since nothing of it was
touched. For an image app, nothing changes, and the change says why, with the command's last lines of output.

## Retries

A commit whose build failed is retried by itself, but only twice:

- **Once, 15 minutes later**, in case it was a network or registry hiccup.
- **Once after each update of Gitberth**, which may have fixed how the repository builds.

It never loops. A deploy that built but was rolled back isn't retried, because that would take the running app down again.
A build cut short because Gitberth restarted is retried. A skipped commit isn't: nothing failed. A deploy that ended
**Failed** because its commit's checks failed, or didn't finish, is retried too, and the retry waits for the checks again
(see [Wait for checks before going live](#wait-for-checks-before-going-live)).

## The Activity tab

The app's **Activity** tab lists what happened to it, newest first. **Show** filters it: **All**, **Deploys** (for an app
Gitberth deploys), **Changes**, or **Starts and stops**. Docker's own events (starts, stops, crashes) are kept for 7 hours;
Gitberth's own entries stay. **All changes to … in the audit log**, at the bottom, opens the [audit log](audit-log.md)
filtered to the app, over its whole life.

![A Git app's Activity tab: its deploys, each with its commit, how long it took, its log and Roll back to this, and its setting changes](../images/app-activity.webp)

Each deploy shows its state, its commit, what started it, **without the build cache** when it was built that way, and how
long it took, with:

- **Log**, which opens the deploy's page;
- **Roll back to this**, on an earlier successful deploy whose image is still on the host.

A skipped commit shows as **Skipped**, with why, such as `Deploy #12 (New commit) skipped: the commit message says [skip ci]`.
The **Last deploy** at the top of the app's page is the last one that wasn't skipped.

Gitberth keeps the images of the last 3 successful deploys, as the tab's footer says, so those are the ones you can roll
back to. An older deploy has no **Roll back to this**: its image was cleaned up, and a deploy always builds the branch's
newest commit, so Gitberth can't make it again. A [Compose app](compose-apps.md) keeps the releases of its last 3
successful deploys instead, its file and every service's image.

## Roll back to an earlier deploy

1. Open the app's **Activity** tab.
2. Find the deploy you want and click **Roll back to this**.
3. Gitberth asks **Roll back to #N?** and says the container restarts from the image built from that commit. Click
   **Roll back**.

Gitberth starts a deploy that recreates the container from that image, without building, and opens its page. It goes
through the same checks as any deploy.

A rollback stays until the branch gets a new commit: new commits still deploy by themselves. To stay on the old version
while you fix things, turn off **Deploy on push** in **Settings** › **Source** first.

## Recent deploys on the dashboard

The dashboard's **Deploys** figure counts the deploys of the last 24 hours and names the last one. Its **Recent deploys**
card lists the latest of every app and site: new apps, pushes, updates, rollbacks and changes that recreate a container,
and each [site](sites.md) put up, a new one or a new version (`docs: site put up from docs.zip (7 files)`). Click one to
open it. A skipped commit is listed too, as `website: deploy #12 skipped: …`, but it deployed nothing, so **Deploys**
doesn't count it.

## Related

- [Deploy an app from GitHub](deploy-from-github.md)
- [Rolling releases](rolling-releases.md)
- [How deploys work](../concepts/how-deploys-work.md)
- [Domains](domains.md)
- [Troubleshooting](troubleshooting.md)
