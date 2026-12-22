# Deploy an app from GitHub or GitLab

Give Gitberth a GitHub repository or a GitLab project and it works out how to build it, builds a Docker image, and runs it
with your ports, environment variables and volumes. After that it deploys every new commit on the branch by itself. Use
this for your own code: a static site, a Node.js or Python API, a Go, Rust or .NET service, anything with a Dockerfile,
anything [Railpack](../reference/railpack.md) builds (an Elixir app or a shell script, say), or a repo with a Compose
file.

The examples deploy `github.com/you/website`, a static site.

## Before you start

- The repository is on github.com, or on the GitLab set in **Settings** › **GitLab** (gitlab.com unless you changed it).
  See [GitLab](gitlab-integration.md) for a GitLab of your own. A repository on Forgejo, Gitea, Bitbucket or any other
  Git server works the same way: see [Git hosts](git-hosts.md).
- A private repository needs a token: a GitHub token in **Settings** › **GitHub access** (see
  [Connect GitHub](../getting-started/first-steps.md#connect-github)), or a GitLab token in **Settings** › **GitLab**.
  Without one, New app says **Public repositories only, for now** (or **Public projects only, for now** for GitLab).

## Pick the repository

1. Click **New app** in the top bar.
2. Click the **Git repository** card.

   ![New app, choosing where the app comes from: Git repository, Registry image, Local image, By hand or Templates](../images/new-app-sources.webp)

3. Paste the repository's URL into the field and click **Check**, or press **Enter**.

   Any of these work:

   ```text
   https://github.com/you/website
   github.com/you/website
   https://github.com/you/website.git
   git@github.com:you/website.git
   https://github.com/you/website/tree/main/site
   https://gitlab.com/you/website
   https://gitlab.com/you/team/website/-/tree/main/site
   ```

   A link to a branch and a folder (`/tree/<branch>/<folder>`, or GitLab's `/-/tree/<branch>/<folder>`) fills in
   **Branch** and **Subfolder** for you. A GitLab project can sit in groups and subgroups.

   Gitberth reads the repository's branches, clones the default one and looks for everything in it that it can run.

   ![New app from a GitLab project: the GitLab mark in the field, its branch, and how it will run](../images/new-app-gitlab.webp)


4. If the repository holds more than one app, Gitberth says **This repo has N apps Gitberth can run. The most likely one is
   picked.** Click another card to pick a different one. See
   [Repos with several apps](../reference/build-detection.md#repos-with-several-apps).
5. Check **Branch** (the repository's default is marked **(default)**) and **Subfolder (optional)**. If you change either,
   click **Analyze again**.

## A repo with a Compose file

When the app's folder has a `compose.yaml` (or `compose.yml`, `docker-compose.yaml`, `docker-compose.yml`), Gitberth says
**This repo has a compose.yaml with N services** and offers **With Compose** (all its services as one app) or **As one
container** (the repo built into one image, as below). With several services, or nothing else to build, Compose is the
first choice. Pick the **Compose file** when there are several, and the **Web service**: the one whose container is the
app's, with its ports, domains and health URL. The **Settings** card then has the web service's ports and the variables
the file uses; restart policy, volumes and limits are the file's own. See [Compose apps](compose-apps.md).

![New app from a repository with a compose.yaml of three services: With Compose picked, its web service, and the Settings card below](../images/new-app-git-compose.webp)


## Check how it will run

Gitberth shows **How it will run:** and the kind of project it found, such as **Static website**, with:

- the commit it looked at, like `At 3f9c2a1 · Update the home page`;
- ticks for what it found, such as which file it serves or which command starts the app;
- **Worth knowing** notes about anything that might trip the app up, such as a missing lockfile or a server that only
  listens on `localhost`;
- the **Generated Dockerfile**, or **Gitberth builds with the repo's own Dockerfile** when the repo has one.

![New app from a Git repository: a folder's URL in the repository, its branch and subfolder, and the start of what Gitberth detected](../images/new-app-github.webp)

A .NET solution with several runnable projects also shows **Project to run**.

To write the Dockerfile yourself, turn on **Customize the Dockerfile**. The text box starts with the generated one. Your
Dockerfile is stored with the app and used as it is on every deploy, and your repository is never changed. Keep the
`# gitberth:build-args` and `# gitberth:volumes` lines: Gitberth fills them in with the build-time variables and the
volume folders. When neither Gitberth nor Railpack can work out how to build the project, this switch is on already
with a starter Dockerfile.

**Build with Railpack** has Railway's builder make the image instead of the Dockerfile Gitberth would write, or instead
of the repo's own Dockerfile: for a repo set up for Railway, or to build an app the way Railway does. It's on by itself
when the app's folder has a `railpack.json` and no Dockerfile. It and **Customize the Dockerfile** turn each other off.
If Railpack can't plan the build while it's on, the card says why, and **Create and deploy** is refused with it.

[How Gitberth builds each kind of project](../reference/build-detection.md) lists everything it detects.

### A project Gitberth doesn't know

When Gitberth finds nothing it knows how to build, it asks Railpack, Railway's open-source builder (**Asking
Railpack…**). The card then says what Railpack found, such as **How it will run: Shell script with Railpack**, with a
tick for each file it went by, **Railpack 0.46.1 plans the build: no Dockerfile needed**, the command that starts the
app, and **Gets PORT=8080, the port Gitberth publishes**. **Railpack's plan** shows the steps Railpack will run, as it
prints them. Railpack plans the build again on every deploy. See [Railpack builds](../reference/railpack.md).

![New app from a repository with a shell script, a kind of project Gitberth doesn't build itself: How it will run: Shell script with Railpack, the note that Railpack builds it, and Railpack's plan](../images/new-app-railpack.webp)

When Railpack can't work out how to build it either, the card says why, **Railpack couldn't work out how to build it
either: …**, and **Customize the Dockerfile** is on with a starter Dockerfile.

## Fill in the settings

The **Settings** card below holds the app's settings. Everything here can change later, on the app's **Settings** tab.

1. **Name**: the app's name, filled in from the repository (and folder). The line under it shows the network name other
   containers use to reach it and its container's name, like **Network name website · container gb-website**.
2. **Health URL (optional)**: a path such as `/health`. A new version must answer it before it replaces the running one.
3. **Restart**: what Docker does when the container stops: **Never**, **On failure**, **Unless stopped** (the default) or
   **Always**. A Compose app has no **Restart** here: its services' restart policies are its file's.
4. **Deploy on push**: on by default, so a new commit on the branch deploys by itself. Turn it off to deploy only when
   you click **Deploy**.
5. **Ports**: the port Gitberth detected, published on the LAN at a free host port: the same number when it's free, else
   the next free one above it. Click **Add port** for more. See [Networking](networking.md).
6. **Environment variables**: what Gitberth found in `.env.example` and in the code, with empty values for the ones it
   can't guess. Fill in what the app needs, tick **Secret** for passwords, and tick **Build-time** for values the build
   needs, like `VITE_*` or `NEXT_PUBLIC_*`. **Add variable** and **Paste .env** add more. An empty value means "not set". A variable the repo already keeps shows **Set in the
   repo's GitHub variables** (or **Set in the project's GitLab CI/CD variables**). For a Compose app these are
   **Variables (they fill the Compose file's ${…})**. See [Environment variables](environment-variables.md).
7. **Volumes**: storage that outlives the container. Click **Add volume**, then type a name such as `data` for a Docker
   volume (it becomes `gb-website-data`) or a path such as `/srv/website` for a folder on the host under **Volume name or
   host folder**, and the **Path in the container**. Tick **Read-only** if the app only reads it. Without a volume, files
   the app writes inside its container are lost on every deploy.
8. **Resources**: the same fields as the app's **Settings** tab: **Memory limit** (in **MiB** or **GiB**, at least 6 MiB),
   **CPU limit** (of the host's CPUs), **Shared memory**, **CPU priority** and **Process limit**. Leave them empty for no
   limit. See [App settings](../reference/app-settings.md#resources).

![The Settings card of a new app from a Git repository: name, restart policy, ports, environment variables and volumes](../images/new-app-github-settings.webp)

## Create and deploy

Click **Create and deploy**. Gitberth creates the app (its container will be `gb-website`), starts its first deploy and
opens the app's page. **Cancel** goes back to the Apps list without creating anything.

While it builds, the app shows **Deploying**. To watch the build, open the **Activity** tab and click **Log** on the
deploy, or click the deploy's number under **Last deploy** in the header. The log shows each step: cloning, detecting,
building the image, starting the container and checking that it stays up.

![A deploy's page with its build and deploy log](../images/deploy-log.webp)

When the deploy succeeds, its page shows **Live** with the app's LAN address (this host's address and the app's host
port), and its domain once it has one. **Open** opens the app.

If the build fails, nothing runs yet: fix the problem in the repository or the app's settings and click **Deploy** on the
app's page. [Deploys and rollbacks](deploys-and-rollbacks.md) explains what each step checks.

If **Create and deploy** finds a problem, such as a host port that's taken, it shows it under the field or in a **Not
created yet** box, and creates nothing.

## What happens next

- **New commits deploy by themselves.** Gitberth checks the branch every 30 seconds and deploys a new commit within about
  that long, or at once with [instant deploys](github-integration.md#instant-deploys). The interval is in **Settings** ›
  **Deploys**. A commit whose message says `[skip ci]`, or that changes only files the app's build filters leave out, is
  skipped.
- **The Dockerfile follows the repo.** Unless you customized it, Gitberth generates it again on every deploy, so a new
  Node.js or .NET version in the repo is picked up by itself. Railpack plans an app's build again on every deploy too.
- **The container port follows the app.** When a deploy finds the app now listens on another port, Gitberth moves the
  container port to match and keeps the host port. A container port you set yourself stays.
- **GitHub or GitLab hears how it went**, when the token allows it: a status on each commit, and a comment on each pull
  or merge request that has a [preview](previews.md). See [GitHub integration](github-integration.md) and
  [GitLab](gitlab-integration.md).

## Routing rules from vercel.json

A repo set up for Vercel keeps working: Gitberth reads the routing in its `vercel.json`, with Vercel's meaning, on every
deploy. A Git app, an uploaded folder and a preview read it alike. A site's functions in an `api/` folder run too, in the
same order as on Vercel: see [Functions in an api/ folder](functions.md).

| Key | What Gitberth does |
|---|---|
| `redirects` | The first that matches answers: `308` when `permanent` (the default), `307` when it's `false`, or its `statusCode` (301, 302, 303, 307 or 308). The query is kept. |
| `rewrites` | The first that matches serves its destination. A destination that's a URL (`https://api.example.com/:path*`) is proxied there, if it names a public site the rule itself says: a rewrite to an IP address, to a name only a private network has (`localhost`, a container's name, `nas.lan`), or to a site the request picks (`https://:sub.example.com/`) is skipped, as the edge would reach it for anyone. Gitberth looks the other site up itself and keeps only its public addresses, and nginx connects to those alone, with the site's own name in the request and for TLS, and looks no name up itself: so a public name that leads to an address on your network (a machine on your LAN, a container, the host) reaches nothing. For an app that serves itself, that's Gitberth's edge, on the app's domains; a static site's own nginx does it on its domains and its LAN port alike, with the addresses its deploy found built in. Each site is looked up again every 5 minutes, so one switched to a private address later stops being proxied then (a static site on a [Proxmox server](../concepts/engines.md#proxmox-ve-servers) keeps the addresses of its last deploy: redeploy it when the other site moves). A site with no public address isn't proxied (its rewrite answers `502`), and the deploy's log says so in a warning. A static site built before Gitberth checked these addresses still looks the other site up itself: the dashboard shows a banner for it until it's redeployed. As on Vercel, a rewrite applies only to an address that the site's own files (or the app's own server) don't answer. A `statusCode` of its own is the status the answer goes out with, like `404` for a custom not-found page. |
| `headers` | Every rule that matches adds its headers. The last one wins for a header two rules set. `Content-Type` takes the place of the one nginx would send. |
| `cleanUrls` | `/about` serves `about.html`, and `/about.html` and `/about/index.html` redirect to `/about`. |
| `trailingSlash` | `true` adds a slash to addresses without a file extension, `false` takes it off, with a `308`. |
| `routes` | The older form, next to the others or on its own: see [The older routes](#the-older-routes). |
| `images` | `/_vercel/image` resizes images as Vercel's does: see [Image resizing at /_vercel/image](#image-resizing-at-_vercelimage). |

Sources are Vercel's patterns, like `/blog/:slug`, `/docs/:path*` and `/(.*)`, or regular expressions, and they match
exactly, case and trailing slash included. `has` and `missing` look at the host, a header, a query value or a cookie,
and a `has` value's named groups (and `:host`) can be used in the destination.

A `has` or `missing` value is a regular expression the whole value must match, or an object of conditions that must
all hold, as on Vercel:

| Condition | Holds when the value… |
|---|---|
| `eq`, `neq` | is (or isn't) this text. Given as a number, it's compared as one: `3` matches `3.0`. |
| `inc`, `ninc` | is (or isn't) one of these. |
| `pre`, `suf` | starts or ends with this. |
| `re` | has a match for this regular expression anywhere in it. |
| `gt`, `gte`, `lt`, `lte` | is a number greater than (or equal to), or less than (or equal to), this one. |

A number is compared when the value is a plain number: an optional sign, then digits with an optional fraction, like
`3`, `-1.5` or `.5`. A value like `1e3` or `0x10` never matches a comparison.

Where the rules apply depends on what serves the app:

- **A static site, or a front end Gitberth builds and serves with nginx** (React, Vite, Angular, Astro, a static export):
  the rules go into its nginx configuration when it's built. They apply on every address, the LAN port and its domains
  alike. nginx checks them as the image is built, so a rule it can't take fails the build with nginx's own words.
- **An app with its own server** (Node, Next.js, Nuxt, a Dockerfile, Railpack…): the rules apply on its domains,
  through Gitberth's edge (see [Redirects, rewrites and headers on domains](domains.md#redirects-rewrites-and-headers-on-domains)).
  The LAN port is the app itself. With `cleanUrls`, the edge asks the app for `/page.html` when it has nothing at
  `/page`.
- **A Compose app** deployed from a repo or a folder: the rules apply on its web service's domains, through Gitberth's
  edge, as for an app with its own server.

The deploy log says what's applied, like **Routing from vercel.json: 2 redirects, 1 rewrite and clean URLs.** Anything
Gitberth can't do gets a line of its own that starts with **Skipped:** and says why, and the rest still applies. For
example, a header nginx always sets itself (`Date`, `Server`, `Content-Length`), or a `has` value whose regular
expression nginx can't take.

Regular expressions are kept to themselves:

- **Named groups get names of their own.** nginx makes a variable of each named group, and every app at the edge shares
  them, so Gitberth gives each group a name only that rule uses. A pattern with a group Gitberth can't rename that way is
  skipped, and so is one that turns on extended mode (`(?x)`), which JavaScript's regular expressions don't have.
- **Each one has a limit.** One match may take at most 100,000 steps (nginx's own limit is 10,000,000). Gitberth's
  own patterns need far fewer, even on the longest address nginx takes. A pattern that would backtrack on and on stops
  within a few milliseconds, and that request gets a `500` at once, before the app's other rules run. So no single
  pattern can hold up the edge every app's domains go through. nginx has no limit for all of a request's rules
  together, though: an app with thousands of slow patterns still makes its own requests slow.

### The older routes

`routes` is the form `vercel.json` had before the keys above. Gitberth reads it with Vercel's meaning, in order:

- **Its matching:** `src` is a regular expression, matched without regard to case unless `caseSensitive` is `true`, as
  on Vercel. `methods` limits a route to those methods, like `["POST"]`. `has` and `missing` work as above.
- **Before any `handle`:** a `3xx` status with a `Location` header redirects, and a `status` alone (like
  `{ "src": "/legacy", "status": 410 }`) answers with it, before the files. A `dest` rewrites, after the files, as
  rewrites do. Headers with `continue` apply to every answer at the address, and a route's headers go with its redirect
  or rewrite.
- **After `"handle": "filesystem"`** (and `miss`, `rewrite` or `resource`): each applies only once the files (or the
  app) have nothing at the address: a redirect, a status alone, or a rewrite, with a `status` of its own if it has one.
- **After `"handle": "hit"`:** headers apply to answers that aren't errors.
- **After `"handle": "error"`:** headers apply to errors, and a route with a `dest` is the error page for its
  `status`, like `{ "src": "/(.*)", "dest": "/404.html", "status": 404 }`. Without a `status`, it's the page for 404 and
  for 500, 502, 503 and 504. The page keeps the error's status.
- **`check`** makes no difference: Gitberth always looks a rewrite's destination up first, as `check: true` does.

What Gitberth can't follow is skipped with why: a route with `continue` that changes the path or the status for the
routes after it, a redirect or a status alone in the `hit` or `error` phase, an error page on another site, and the
keys it doesn't read (`transforms`, `mitigate`, `locale`, `middlewarePath`, `env`).

### Image resizing at /_vercel/image

When `vercel.json` has `images`, `/_vercel/image?url=…&w=…&q=…` answers with the image resized, as Vercel's image
optimization does, so pages and code written for it keep working:

```json
{
  "images": {
    "sizes": [640, 1080, 1920],
    "formats": ["image/avif", "image/webp"],
    "remotePatterns": [{ "protocol": "https", "hostname": "images.example.com" }],
    "minimumCacheTTL": 3600
  }
}
```

| Key | What Gitberth does |
|---|---|
| `sizes` | The widths `w` may be (required: without it there's no `/_vercel/image`). Any other width answers `400`. An image is never made wider than it is. |
| `qualities` | The values `q` may be. Without it, `q` may be 1 to 100. A request without `q` gets 75, or the allowed value closest to it. |
| `localPatterns` | The site's own paths `url` may be, each with a `pathname` and a `search`. Without it, any path; with `[]`, none. |
| `domains`, `remotePatterns` | The other sites' images `url` may be: a host in `domains`, or an address a pattern matches (`protocol`, `hostname`, `port`, `pathname`, `search`). Any other address answers `400`. |
| `formats` | `image/avif` and `image/webp`: the image comes in the first of them the browser's `Accept` names; otherwise in its own format. |
| `minimumCacheTTL` | How long a resized image is kept, in seconds (60 without it), or longer when the image's own `Cache-Control` says so. Browsers are told the same `max-age`. |
| `dangerouslyAllowSVG` | An SVG image is refused unless it's `true`. Then it's served as it is, with the policy below. |
| `contentSecurityPolicy` | The `Content-Security-Policy` every answer goes out with (`script-src 'none'; frame-src 'none'; sandbox;` without it). Gitberth adds `frame-ancestors 'none'` when the policy says nothing of it, so no other page can frame an image's address. |
| `contentDispositionType` | `inline`, or `attachment` (the default, as on Vercel), in each answer's `Content-Disposition`. |

A `hostname` or `pathname` that starts with `^` is a regular expression, as in Vercel's Build Output API. Anything else
is a pattern like Next.js's: `*` stands for one part of a host name or path, and `**` for any number of parts. A
pattern matches the whole host name or path. `port` and `search` must be exactly the same (`""` for none). Gitberth runs
every pattern without backtracking, so none can take long: a `^` one with a lookaround or a backreference (`(?=…)`,
`\1`) is skipped, and the deploy log says so.

It answers where the rules above apply: on a static site's LAN port and domains alike, and on the domains of an app
with its own server or a Compose app's web service, through Gitberth's edge. A request Vercel would refuse gets Vercel's
answer, like `400` with `"w" parameter (width) of 641 is not allowed`. vercel.json's redirects, rewrites and headers
don't apply to `/_vercel/image` itself.

Two helper containers of Gitberth's do the work, on its network, with nothing published on the host:
**gitberth-images** checks each request and keeps the resized images, and **gitberth-imgproxy**
([imgproxy](https://imgproxy.net)) resizes them. Gitberth makes them with the deploy of an app whose `vercel.json` has
`images` (the deploy's log says when they're running), keeps them up, and removes them when no app needs them any more.

- **The site's own images** are fetched from the site itself, the way the visitor's request came in: from a static
  site's nginx, or for an app with its own server through the edge, so its routing applies.
- **Other sites' images** are fetched only from public addresses. Gitberth looks the name up itself, and refuses one
  that leads to an address on your network (a machine on your LAN, a container, the host), also after a redirect.

Limits:

- An image may be up to 20 MB and 40 megapixels, and fetching it may take 7 seconds; up to 3 redirects are followed.
- JPEG, PNG, GIF (an animated one too, up to 100 frames), WebP, AVIF and TIFF images are resized. ICO, ICNS, BMP,
  JPEG XL and HEIC images (and SVG, when it's allowed) are served as they are, as on Vercel. Anything else answers `400`.
- Resized images are kept in memory, up to 128 MB in all, and are gone when the helper is made again (after an update
  of Gitberth). After a deploy, a kept image of the site's own still shows until it's older than `minimumCacheTTL`.
- 6 images are fetched and resized at once, for every site together, and no sender takes them all: one sender (the
  address a request comes from and the site it names) gets 2 at once, and one address 4, whatever sites it names. More
  wait their turn, up to 64 of a sender's (128 of an address's) for 20 seconds at most; past that the answer is `503`, and the browser can ask
  again. A sender's AVIF images, the slowest to make, are made one at a time.
- One address (a site's own nginx, or Gitberth's edge, which sends every app's) may hold 256 connections to the image
  front at once; one more is answered `503` and closed. A connection that sends no request is closed after 10 seconds.
- **gitberth-images** may use 1 CPU and **gitberth-imgproxy** 2 (or every CPU the host has, when it has fewer), so
  resizing never takes the cores your apps run on.
- Another site reached only over IPv6 isn't fetched.
- A static site on a [Proxmox server](../concepts/engines.md#proxmox-ve-servers) or another engine answers `503` at
  `/_vercel/image`: the helpers run on Gitberth's own host. An app with its own server there gets it on its domains,
  through the edge. While the helpers aren't running yet, the site answers `503` there too.

## Change it later

On the app's **Settings** tab, the **Source** section holds:

- **Branch** and **Subfolder**.
- **Deploy on push**: the same switch as when you created it.
- **Vercel's variables**: see [Environment variables](environment-variables.md#variables-gitberth-sets-like-vercel).
- **Build**: **Detect automatically** (Railpack builds a project Gitberth doesn't know), **Railpack** (always), or
  **Custom Dockerfile**, with the Dockerfile to edit.
- **Project to run**, for a .NET solution.
- **Watch paths** and **Ignored paths**: build filters, so a commit that only changes the docs isn't deployed. See
  [Skip commits that don't need a deploy](deploys-and-rollbacks.md#skip-commits-that-dont-need-a-deploy).

A change of branch, folder or build is saved for the next build. The page then says **Saved, not live yet**; click
**Rebuild and deploy** to build it now. See [App settings](../reference/app-settings.md#source). An app deployed with
Compose has a **Compose** section too, with its Compose file and web service. The **Previews**, **Deploy hooks** and
**Databases** sections are there too: see [Preview deployments](previews.md), [Deploy hooks](deploy-hooks.md) and
[Databases](databases.md).

## If Check fails

Gitberth says what went wrong in a **Gitberth couldn't use it** box. The usual causes:

- **Gitberth deploys from github.com and from its GitLab, gitlab.com. For another GitLab, set its address in Settings ›
  GitLab.** The URL is on another host.
- **This repository has no branches yet. Push a commit first.**
- The repository is private and no token is saved, or the token can't see it.
- **The subfolder '…' doesn't exist on main.** Check the folder's name and the branch.

See [Troubleshooting](troubleshooting.md) for more.

## Related

- [Compose apps](compose-apps.md)
- [GitLab](gitlab-integration.md)
- [How Gitberth builds each kind of project](../reference/build-detection.md)
- [Deploys and rollbacks](deploys-and-rollbacks.md)
