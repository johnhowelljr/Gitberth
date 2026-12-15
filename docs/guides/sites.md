# Sites

Put a folder on the web and get its address back: drop it on the **Sites** page, and it's at `my-site.example.net` a
moment later. Every site is a name under one domain of yours, and Gitberth's edge answers them all through a single
catch-all route in your Cloudflare Tunnel, so a new site needs nothing in Cloudflare and there can be as many as you
like: hundreds, or thousands.

The examples use `example.net` as the sites' domain, `my-site`, a folder with an `index.html`, and `todo-api`, a folder
with a small Node.js server.

## Before you start

- **Gitberth's domains, turned on**, with a Cloudflare API token and cloudflared running on the host: see
  [Domains](domains.md#before-you-start). Sites use the same tunnel and token.
- **A domain on that Cloudflare account** for the sites. A spare one just for them is best: it keeps them apart from
  your other sites. It can be a domain you already use: names that have a DNS record or a route of their own (the
  domain itself, `www`, an app's domain) keep going where they go now, and every other name becomes a site.

## Choose the sites' domain

1. Click **Sites** in the menu.
2. Type the domain in **Domain**, like `example.net`, and click **Save**.

   Gitberth checks it first: domains are on, the token can see the domain's zone, and neither the tunnel nor the DNS
   sends `*.example.net` anywhere else. Then it adds two things to Cloudflare, once:

   - a route in the tunnel, `*.example.net` to Gitberth's edge, after every other route, so names with a route of their
     own still go there;
   - a proxied DNS record, `*.example.net` to the tunnel, marked **Added by Gitberth**.

The line at the top of the page says **Sites live at \*.example.net** and **Routed** once both are there. A site's name
sits right under the domain (`my-site.example.net`), which Cloudflare's free certificate covers. A domain further down,
like `sites.example.com`, works too, but its names (`my-site.sites.example.com`) need Total TLS or an advanced
certificate in Cloudflare, and the page says so.

**Change** moves the sites to another domain, or **Take the sites off** the one they're under. The sites keep their
names; the old catch-all route and the DNS record Gitberth added go.

## New sites' names

**New sites' names**, under the domain on the **Sites** page, says what a new site is called when nobody names it:

- **After the folder**, to begin with: `my-site.zip` is `my-site.example.net`.
- **Random**: 4 hex digits, like `3fa9.example.net`, one of 65,536 names. Good on a domain you use for other things too:
  the sites' names stay out of the way of the ones you give its other hosts.

A name given on purpose is kept as it's given, whichever you choose: **Rename** on a site's page, `?name=` from a
script, an app's **Site name**. The sites there are keep their names when you switch.

## Put up a site

1. Drop a folder on the box at the top of the **Sites** page, or a `.zip`, `.tar` or `.tar.gz` of one. **Choose a
   folder** and **Choose a file** do the same.
2. That's all: the upload goes to Gitberth, which unpacks it safely (as it does
   [an uploaded app](deploy-a-folder.md#what-an-upload-can-hold)), keeps the files and puts them in place.

The site is named after the folder or the file (`my-site.zip` is `my-site`; `My Site` is `my-site` too). When that name
is taken, it gets a short random tag: `my-site-x7k2`. With [random names](#new-sites-names), it gets a random one
instead, like `3fa9`. The page says **my-site is up**, with **Open it**, and the site is in the list below.

The list shows each site's name and address, what it serves, and when it last changed, newest first, a page of 50 at a
time. **Search** finds sites by name.

![The Sites page: the sites' domain, Routed, the box to drop a folder on, and the sites under example.net, newest first](../images/sites.webp)

## What a site serves

A site is served as its files are: nothing is built.

- **Its root** is the folder with its `index.html`: the upload's top, or else the first of `public/`, `www/`, `site/`,
  `docs/`, `html/`, `src/`, `dist/` and `build/` that has one.
- **A file** is served at its own address, and without `.html`: `/about` serves `about.html`.
- **A folder** is served by its `index.html`, after a redirect that adds the slash.
- **A missing address** gets the site's own `404.html`, when it has one, or a short **Nothing here** page. So does a name
  with no site.
- **Names that start with a dot** (`.env`, `.git`) aren't served, apart from `.well-known`. Links inside the upload are
  left out.
- **Every answer says to check back** (`Cache-Control: max-age=0, must-revalidate`), so Cloudflare and browsers see a new
  version at once.

With no `index.html` anywhere, Gitberth says so and makes nothing.

## A site's page

Click a site's name in the list. Its page has its address (**Open** opens it, the copy button copies it), the version it
serves, its versions, and its name.

![A site's page: its address, the box for a new version, its two versions with Roll back to this on the earlier one, and its name](../images/site-page.webp)

### A new version

Drop the folder again on **Upload a new version**, or an archive of it. The site serves the new version as soon as it's
unpacked: Gitberth unpacks it beside the one it serves, then switches to it in one step, so nobody gets half of each.
An upload that holds exactly what the site serves already changes nothing.

### Roll back

**Versions** lists the newest five versions Gitberth keeps, and the one the site serves. **Roll back to this** serves an
earlier one again, at once; the newer ones stay in the list. Older versions go as new ones come.

### Rename or delete a site

- **Name**: type the new one and click **Rename**. The address follows the name: the old one stops answering at once.
- **Delete**: type the site's name to confirm. Its address stops answering, and every version Gitberth kept of it goes.

## Projects become apps

A folder that's a project Gitberth builds and runs (a `package.json`, a `Dockerfile`, a `requirements.txt`, anything
[New app](deploy-a-folder.md) would build) isn't served as files: dropping `todo-api` on the **Sites** page makes it an app,
as **New app › Upload a folder** does, and gives the app the name `todo-api`, so it's at `todo-api.example.net` once its
first deploy works. With [random names](#new-sites-names), the app is still called `todo-api`, and it's at a random name,
like `3fa9.example.net`. Its page is an app's page, with its deploys, logs and settings.

To serve a front end's built files instead (a Vite or React app, say), drop the folder they're built into: `dist/` or
`build/`.

## Give an app a site name

Any app can have a name under the sites' domain, on top of its own domains:

1. Open the app's page and click the **Network** tab.
2. In the **Site name** card, check the name (it's the app's to begin with, or a random one with
   [random names](#new-sites-names)) and click **Give it this name**.

The app is at `my-app.example.net` at once, with nothing added in Cloudflare. The name goes to the app's web port,
through Gitberth's edge, with the app's `vercel.json` rules if it has any; an app on a
[Proxmox server](proxmox-servers.md) is reached at its own address there. While the app isn't running, its name answers
`502`. **Change** gives it another name; **Remove** takes it off (the app keeps running). The name goes with the app when
it's deleted.

The **Sites** list shows such a name as **The app todo-api**, and its page has a link to the app.

## From a script

The **Sites** page has the same as a `curl` line, for a script or CI that makes the archive itself:

```sh
curl -X POST -H "Authorization: Bearer $GITBERTH_TOKEN" -F file=@site.zip http://192.168.50.10:8080/api/v1/sites
```

It needs an API token with **Operate** access (**Settings** › **AI agents and API**). The answer is JSON, with the site's
address:

```json
{
  "site": { "name": "site", "address": "https://site.example.net", "kind": "files", "version": { "sha": "…", "files": 12 } },
  "created": true,
  "message": "site is up at https://site.example.net."
}
```

- **A name of your choosing**: `/api/v1/sites?name=my-site`. Without one, the site is named as
  [New sites' names](#new-sites-names) says: after the file, or random.
- **A new version of a site**: POST to `/api/v1/sites/my-site`. It makes the site when there's none of that name.
- **A project**: an upload that's a project becomes an app, which takes a token with **Admin** access, as making any app
  does. Add `?wait=true` to wait for its first deploy.
- **The list**: `GET /api/v1/sites` (with `?search=` and `?page=`), and one site with its versions:
  `GET /api/v1/sites/my-site`. **Read** access is enough.
- **Roll back**: `POST /api/v1/sites/my-site/rollback?version=ID`, with a version's `id` from the list.
- **Delete**: `DELETE /api/v1/sites/my-site`.

See [The sites endpoints](../reference/api.md#sites).

## How it works

```mermaid
flowchart TD
    visitor["A visitor opens<br/>https://my-site.example.net"] --> dns["Cloudflare: the DNS record<br/>*.example.net, proxied"]
    dns --> tunnel["The tunnel's route *.example.net,<br/>to cloudflared on the host"]
    tunnel --> edge["Gitberth's edge<br/>(gitberth-edge)"]
    edge --> which{"Whose name is it?"}
    which -->|"a site of files"| files["Its files, from the<br/>edge's own copy"]
    which -->|"an app's site name"| app["The app's web port"]
    which -->|"no site"| none["Nothing here (404)"]
```

- **Gitberth keeps every version** it was sent, as `/data/sites/<id>/<sha>.tar`, and
  [backups](backups-and-restore.md) carry them.
- **The edge serves the files** from a copy of its own, in the `gitberth-sites` volume. Gitberth checks that copy against
  its own every 10 minutes, whenever the edge is made again, and on **Check again**, and puts back whatever is missing.
- **No site has a route or a DNS record of its own**, so making one is quick, and the size of your Cloudflare plan
  doesn't limit how many there are.

## When the sites aren't reachable

The banner at the top of the **Sites** page says what's missing; **Check again** routes the domains again and fixes what
Gitberth can:

| What the banner says | What to do |
|---|---|
| Domains are turned off in Settings › Domains (Cloudflare). | Turn them on, with a token. |
| The tunnel has no route for \*.example.net yet. | Click **Check again**. |
| The tunnel sends \*.example.net to …, which isn't Gitberth's. | Remove that route in Cloudflare's tunnel settings, then **Check again**. |
| \*.example.net has no DNS record yet. | Click **Check again**. |
| \*.example.net: Its DNS points somewhere else (…). | Remove that record in Cloudflare, then **Check again**. |
| Gitberth's edge doesn't run yet. | Click **Check again**. |
| Cloudflare's free certificate covers example.com and \*.example.com only, so \*.sites.example.com needs Total TLS or an advanced certificate in Cloudflare. | Turn on Total TLS in Cloudflare, or put the sites right under a zone. |

A name that has a DNS record or a route of its own in Cloudflare goes there, not to the sites: remove those to use the
name for a site.

## Related

- [Domains](domains.md)
- [Deploy a folder](deploy-a-folder.md)
- [Tools for AI agents and the HTTP API](../reference/api.md#sites)
- [Back up and restore](backups-and-restore.md)
