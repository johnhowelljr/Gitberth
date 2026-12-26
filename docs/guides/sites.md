# Sites

Put a folder on the web and get its address back: drop it on the **Sites** page, and it's at `my-site.example.net` a
moment later. Every site is a name under one domain of yours, and Gitberth's edge answers them all through a single
catch-all route in your Cloudflare Tunnel, so a new site needs nothing in Cloudflare and there can be as many as you
like: hundreds, or thousands. A site lasts a day to begin with: it goes 24 hours after it's put up, or after 6 hours
without a visit ([Time to live](#time-to-live)).

The examples use `example.net` as the sites' domain, `my-site`, a folder with an `index.html`, and `todo-api`, a folder
with a small Node.js server.

## Before you start

- **Gitberth's domains, turned on**, with a Cloudflare API token and cloudflared running on the host: see
  [Domains](domains.md#before-you-start). Sites use the same tunnel and token.
- **A domain on that Cloudflare account** for the sites. A spare one just for them is best: it keeps them apart from
  your other sites. It can be a domain you already use: names that have a DNS record or a route of their own (the
  domain itself, `www`, an app's domain) keep going where they go now, and every other name becomes a site.

Who does what: everyone with an account sees the sites. Developers, Admins and Owners put sites up, roll them back,
rename, move and delete them, and give apps site names. The sites' domains, new sites' names and the time to live are
Gitberth's own settings: only Owners and Admins change them, on the **Sites** page or in **Settings › Sites** (for the
others those controls are greyed out, saying why).

## Choose the sites' domain

1. Click **Sites** in the menu (or open **Settings › Sites**, which has the same settings).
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

More domains, the default one, and taking one off are in **Settings › Sites**: see
[More than one domain](#more-than-one-domain).

## More than one domain

Sites can live under several domains: `docs.example.net` and `shop.example.org`, say. In **Settings › Sites**:

- **Add a domain**: type it under **Add a domain** and click **Add**. It's checked as the first one is, and gets its own
  catch-all route and DNS record.
- **Make default**: new sites go under the default domain, tagged **Default**. The sites there are stay where they are.
- **Remove**: takes the sites off a domain. Its catch-all route and the DNS record Gitberth added go, and its sites go
  under the default domain, keeping their names (Gitberth says how many and asks first). With no other domain, no site
  answers until there's one again; the sites and their versions stay.

Each domain's row says **Routed** once its route and record work, and how many sites are under it.

With more than one, the drop zone on the **Sites** page has **Under**, the domain a new site goes under. A site's page
has **Domain** and **Move**: the site keeps its name, and its address moves at once. An app's **Site name** has its
domain too. From a script, `?domain=example.org` puts a new site under that domain (a name given with one,
`?name=blog.example.org`, says it too), and `POST /api/v1/sites/my-site/move?domain=example.org` moves one.

A site's name is its own under every domain: there's one `blog`, under one of them. Gitberth's edge answers a site under
its own domain only; under another, its name is **Nothing here**.

## New sites' names

**New sites' names**, under the domain on the **Sites** page and in **Settings › Sites**, says what a new site is called when nobody names it:

- **After the folder**, to begin with: `my-site.zip` is `my-site.example.net`.
- **Random**: 4 hex digits, like `3fa9.example.net`, one of 65,536 names. Good on a domain you use for other things too:
  the sites' names stay out of the way of the ones you give its other hosts.

A name given on purpose is kept as it's given, whichever you choose: **Rename** on a site's page, `?name=` from a
script, an app's **Site name**. The sites there are keep their names when you switch.

## Time to live

**Time to live**, under the domain on the **Sites** page and in **Settings › Sites**, says how long a site of files lasts. It goes at whichever of
these comes first:

- **Hours at most**, 24 to begin with: the site goes that long after it was put up, visited or not. A new version
  doesn't make it younger.
- **Hours without a visit**, 6 to begin with: the site goes once nobody has visited it for that long. A new version, a
  roll back or a rename counts as a visit.

0 is no limit, for either; with both at 0, sites stay until you delete them. Type the hours and click **Save**. When the
new time to live would delete sites you have now, Gitberth says how many and asks first.

The list's **Expires** column says when each site goes, like **in 5 h 12 min** (hover it for the time and why), and a
site's page has its **Last visit** and when it **Expires**. A site that goes is deleted as **Delete** does it: its address
stops answering and every version Gitberth kept of it goes. The [audit log](audit-log.md) says which and why, done by
Gitberth.

An app's site name has no time to live: it stays until you take it off or delete the app. A project dropped on the page
is an app too, so it stays.

Gitberth's edge notes every page a site serves (its 404s don't count), and Gitberth reads those notes every minute.
While it can't read them (the sites have no domain, or the edge isn't running), a site goes only for its age, never for
want of a visit.

A site restored from a [backup](backups-and-restore.md) keeps its age, so one already past its time to live goes within
a minute. A Gitberth updated from 1.14.0 that had sites of files then starts with 0 for both, so the update deletes none
of them: choose a time to live when you want one.

## Put up a site

1. Drop a folder on the box at the top of the **Sites** page, or a `.zip`, `.tar` or `.tar.gz` of one. **Choose a
   folder** and **Choose a file** do the same.
2. That's all: the upload goes to Gitberth, which unpacks it safely (as it does
   [an uploaded app](deploy-a-folder.md#what-an-upload-can-hold)), keeps the files and puts them in place.

The site is named after the folder or the file (`my-site.zip` is `my-site`; `My Site` is `my-site` too). When that name
is taken, it gets a short random tag: `my-site-x7k2`. With [random names](#new-sites-names), it gets a random one
instead, like `3fa9`. The page says **my-site is up**, with **Open it**, and the site is in the list below.

The list shows each site's name and address, what it serves, when it expires (its [time to live](#time-to-live)), and when
it last changed, newest first, a page of 50 at a time. Click a column's heading to sort by it (**Site**, **Serves**,
**Expires**, **Changed**); again, the other way. **Search** finds sites by name. The trash at the end of a row deletes the
site, after one question (for an app's site name, it takes the name off; the app keeps running).

![The Sites page: the sites' domain, Routed, New sites' names, Time to live, the box to drop a folder on, and the sites under example.net, newest first, with when each goes](../images/sites.webp)

## What a site serves

A site is served as its files are: nothing is built.

- **Its root** is the folder with its `index.html`: the upload's top, or else the first of `public/`, `www/`, `site/`,
  `docs/`, `html/`, `src/`, `dist/` and `build/` that has one. With none, it's the whole upload, which
  [lists its files](#a-folder-without-an-indexhtml).
- **A file** is served at its own address, and without `.html`: `/about` serves `about.html`.
- **A folder** is served by its `index.html`, after a redirect that adds the slash.
- **A missing address** gets the site's own `404.html`, when it has one, or a short **Nothing here** page. So does a name
  with no site.
- **Names that start with a dot** (`.env`, `.git`) aren't served, apart from `.well-known`. Links inside the upload are
  left out.
- **Every answer says to check back** (`Cache-Control: max-age=0, must-revalidate`), so Cloudflare and browsers see a new
  version at once.

### A folder without an index.html

A folder of photos, PDFs or downloads needs no page of its own. When there's no `index.html` for a site to start from and
nothing to build, the site shows a list of the folder's files and folders, with their sizes: click a file to open or
download it, and a folder to go in. A folder further down that has an `index.html` of its own shows that instead.

Names that start with a dot and links aren't listed, as they aren't served. To show a page of your own instead of the
list, add an `index.html` and drop the folder again as [a new version](#a-new-version).

Anyone with the address sees the list and can open everything on it, so look through the folder first. Only what's at its
top decides whether it's a project: a project in a folder further down is listed like the rest, its code and settings
included. To keep a site to the people you choose, give it a [password](protection.md#protect-a-site).

## A site's page

Click a site's name in the list. Its page has its address (**Open** opens it, the copy button copies it), the version it
serves, its files to browse, its versions, its **Password** (see [Password protection](protection.md#protect-a-site)),
and its name (and domain). Its **Analytics** tab has what Gitberth's edge counted on its address (an app's site name
shows the app's counts); see [Analytics](analytics.md#the-analytics-tab).

**Browse** shows the site's folders and files as the version it serves has them, with their sizes: click a folder to go
in, the path above to go back up, and a file for a look at its text (or its picture). Each file opens at the site's
address. **Version** browses another version Gitberth keeps.

![A site's page: its address, the version it serves, its last visit and when it goes, the box for a new version, its two versions with Roll back to this on the earlier one, and its name](../images/site-page.webp)

### A new version

Drop the folder again on **Upload a new version**, or an archive of it. The site serves the new version as soon as it's
unpacked: Gitberth unpacks it beside the one it serves, then switches to it in one step, so nobody gets half of each.
An upload that holds exactly what the site serves already changes nothing.

### Roll back

**Versions** lists the newest five versions Gitberth keeps, and the one the site serves. **Roll back to this** serves an
earlier one again, at once; the newer ones stay in the list. Older versions go as new ones come.

### Rename or delete a site

- **Name**: type the new one and click **Rename**. The address follows the name: the old one stops answering at once.
- **Domain** (with more than one): choose another and click **Move**. The site keeps its name; its address moves.
- **Delete**: type the site's name to confirm (or use the trash on its row in the list). Its address stops answering,
  and every version Gitberth kept of it goes.
  A site also goes by itself at the end of its [time to live](#time-to-live).

## Projects become apps

A folder that's a project Gitberth builds and runs (a `package.json`, a `Dockerfile`, a `requirements.txt`, anything
[New app](deploy-a-folder.md) would build) isn't served as files: dropping `todo-api` on the **Sites** page makes it an app,
as **New app › Upload a folder** does, and gives the app the name `todo-api`, so it's at `todo-api.example.net` once its
first deploy works. With [random names](#new-sites-names), the app is still called `todo-api`, and it's at a random name,
like `3fa9.example.net`. Its page is an app's page, with its deploys, logs and settings.

To serve a front end's built files instead (a Vite or React app, say), drop the folder they're built into: `dist/` or
`build/`.

## Give an app a site name

Any app can have a name under the sites' domain (or one of them), on top of its own domains:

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
- **Replace a site you put up before**: `/api/v1/sites?replace=3fa9.example.net`, with the address the earlier answer had
  (its host, or all of it: `?replace=https://3fa9.example.net`). That site serves the upload as its new version, at the
  same address, and the version before stays to roll back to. It's never made anew: when the site is gone (deleted, or
  at the end of its [time to live](#time-to-live)), the answer is `404`, so a script can tell and put up a new one.

  ```sh
  curl -X POST -H "Authorization: Bearer $GITBERTH_TOKEN" -F file=@site.zip \
    "http://192.168.50.10:8080/api/v1/sites?replace=https://3fa9.example.net"
  ```
- **A project**: an upload that's a project becomes an app, which takes a token with **Admin** access, as making any app
  does. Add `?wait=true` to wait for its first deploy.
- **The list**: `GET /api/v1/sites` (with `?search=`, `?page=`, and `?sort=changed|name|serves|expires` with `?dir=asc|desc`;
  it has `domains`, the default first), and one site with its versions:
  `GET /api/v1/sites/my-site`. **Read** access is enough. Each site has `visited_at`, its last visit, and `expires_at`,
  when it goes at the end of its [time to live](#time-to-live) (left out for an app's name, or with no limit).
- **Roll back**: `POST /api/v1/sites/my-site/rollback?version=ID`, with a version's `id` from the list.
- **Move**: `POST /api/v1/sites/my-site/move?domain=example.org`, with more than one domain.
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
- **Visits**: the edge notes each page a site of files serves (not its 404s) in a small file of the site's own, in the
  same volume (a byte a page; its time is the last visit). It notes nothing else: no address, page or browser. Gitberth reads them every minute, for the [time to live](#time-to-live).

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
