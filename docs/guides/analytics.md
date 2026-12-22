# Analytics

Gitberth counts the traffic of every app's domains, and of every site, from its own edge: no script in your pages,
nothing to sign up for, no cookies, and no visitor's address stored.

## How it works

Every app's domains go through Gitberth's edge, a small nginx container next to Gitberth (see
[Every domain goes through Gitberth's edge](networking.md#every-domain-goes-through-gitberths-edge)). The edge writes one
line for each request to its own log: when it came, which app or site it was for, the host, the method, the path
(without its query), the status, the bytes sent, how long it took, where the visitor came from (the referring page's
address without its query), the browser's user agent, the visitor's country (Cloudflare's `CF-IPCountry`), the visitor's
network, the answer's content type, and whether it was a browser's prefetch. The network is the visitor's address with
its end left off: an IPv4 address's first three numbers (`203.0.113.0`), an IPv6 address's first three groups
(`2001:db8:abcd::`). The whole address is never written.

Gitberth reads that log as it's written, counts each line, and keeps only the counts, in `analytics.db` in its data
folder (backups hold the counts). The edge's log itself is its container's output, which Docker keeps only a short while
(see [What's kept](#whats-kept)).

## What's counted

For each app and each site:

- **Requests**: every request, with its status (2xx, 3xx, 4xx, 5xx), the bytes sent, and how long it took (a
  histogram, for the median and the 95th percentile).
- **Page views**: a `GET` answered `2xx` with an HTML page, or a `304` for a page the browser already has. Not a
  prefetch or prerender, and not a bot. Images, scripts, styles, API calls and redirects are requests, not page views.
- **Visitors**: a visitor is a hash of their network (above) and user agent, made with a random key for the day. The key
  is thrown away when the day (UTC) is over, so nobody can tell whose hash it was, and the address itself is never
  written anywhere. A visitor who comes back on another day counts again that day. Since only the network goes into the
  hash, people on the same network (an office, a mobile carrier's block of addresses) with the same browser and version
  count as one visitor that day.
- **Top lists**, each day: pages, referrers (the referring site's name; a link from the app's own pages isn't a
  referrer), countries, browsers, operating systems and devices (desktop, mobile or tablet), and the paths that answered
  `5xx`. Each day's lists keep their first 200 entries; the rest are added up as **Other**.
- **The slowest pages**: each page's response times (a histogram, for its 95th percentile) and its average time.

### Bots

A request whose user agent is empty, or has one of these words in it, is a bot's, and is never a page view or a
visitor (it's still a request): `bot`, `crawl`, `spider`, `slurp`, `facebookexternalhit`, `whatsapp`, `preview`,
`headless`, `lighthouse`, `pingdom`, `uptime`, `monitor`, `curl/`, `wget/`, `python`, `go-http-client`, `java/`,
`okhttp`, `axios`, `node-fetch`, `httpclient`, `libwww`, `scrapy`, `gitberth`. Gitberth's own uptime checks are left out
that way too.

## What isn't counted

- **Visits on the LAN**: someone who opens the app at its LAN address (`http://10.1.1.80:3001`) reaches the app
  straight, not through the edge. Only its domains are counted.
- **Navigations inside a single-page app**, unless it ships Vercel's analytics: moving from page to page without
  loading a new page (client-side routing) asks the server for no page, so only the first page of the visit counts as
  a page view. An app with `@vercel/analytics` reports each navigation, and each one counts (see
  [Vercel's analytics calls](#vercels-analytics-calls)).
- **An app whose domains go straight to it**: one with **Through Gitberth's edge** turned off, or one Gitberth keeps
  off the edge (see [When an app stays off the edge](networking.md#when-an-app-stays-off-the-edge)).
- **An app or site with analytics turned off** (below).

## The Analytics tab

Every app has an **Analytics** tab (a preview has none of its own), and every site has one on its page. It shows what the edge counted on the app's
domains (or the site's address) over the period picked at its top: **24 hours**, **7 days**, **30 days** or **90
days**. The period goes in the page's address (`?range=7d`), so a link keeps it. The tab reads the counts again every
minute.

- **The tiles**: visitors, page views, requests, the error rate (the share of answers that were `5xx`), the median
  response time and the 95th percentile, each with its change from the period just before (the 7 days before the last
  7, say). A tile with nothing before to compare with says so.
- **Visitors and page views**: a point an hour for 24 hours and 7 days, a point a day for 30 and 90 days.
- **Requests by status**: the same points, split into `2xx` and `3xx` answers, `4xx` and `5xx` (the `5xx` line is
  dashed, so it's told apart without its colour too).
- **The lists**: top pages, referrers, countries (by name), browsers, operating systems and devices, each with a bar
  as long as its share of the first entry. Each shows its first 8 entries and adds the rest up as **Other**. The lists
  cover whole days (UTC): **24 hours** shows today's and yesterday's.
- **Slow pages and errors**: the slowest pages by their 95th percentile (the average beside it), and the pages that
  answered `5xx` most.

When nothing has been counted, the tab says why: counting is off for every app (**Settings › Domains**), it's off for
this app (its **Domains** card), the app has no domain (only domains are counted), its domains go straight to it, or
nothing has come yet. Counts from before stay readable when counting stops; a note above them says it stopped.

An app with a domain also has a **Requests** card on its **Overview**: the last hour's requests a minute and its
server errors, with the hour's requests, error rates and page views.

## The alert after a deploy

A new version that starts failing shows in its first minutes. Ten minutes after each deploy (counted from the minute
after it finished), Gitberth sets those minutes' share of server errors (`5xx`) against the hour before the deploy,
when the version before answered. It raises the alert when all of these hold:

| Threshold | Value |
|---|---|
| Requests in the 10 minutes after the deploy | at least 50 |
| `5xx` answers among them | at least 5 |
| Their share of `5xx` | at least 5% |
| Against the hour before | at least 3 times its share (an hour with no requests counts as 0%) |

The alert is raised once per deploy, never again for it, and not for a deploy whose errors didn't change. It sends
**Errors jump after a deploy** to the destinations of **Settings › Notifications** (on unless you turn it off; see
[Notifications](notifications.md#what-youre-told-about)), and puts a banner on the app's page: **Errors jumped after
deploy #42**, what was counted, and **Roll back**, which goes back to the deploy before it, as **Roll back to this**
does on the **Activity** tab. The banner goes once another deploy (the rollback too) succeeds, or when you close it.

It only sees what the edge counts: an app whose domains aren't counted, or that has too little traffic, never raises
it. A deploy is judged by Gitberth's counts, so a Gitberth that was stopped for more than an hour after a deploy
doesn't judge it any more.

## Vercel's analytics calls

An app that ships Vercel's Web Analytics (`@vercel/analytics`, its `<Analytics />` component or `inject()`) loads
`/_vercel/insights/script.js` and reports page views to `/_vercel/insights/view`. On Vercel, Vercel answers those
addresses. Gitberth's edge answers them for every app and every site, before the app sees them:

- **`/_vercel/insights/script.js`** is a small script of Gitberth's own (under 2 KB), served from the app's own
  domain. It takes the package's calls (`pageview`, and `beforeSend`, which can change or drop a view) and, unless the
  app turns it off, follows the page's own navigations. Each page after the first is posted to
  `/_vercel/insights/view`: the first was counted from its own request already. It sends the page's address without its
  query, and nothing else of the visitor's: no cookie, nothing stored in the browser.
- **`/_vercel/insights/view`**: each view posted counts as a page view of the page it names, with its visitor,
  country, browser and device, like a page the server sent. That's how a single-page app's navigations get counted.
  It isn't one of the app's requests: the edge answered it.
- **Custom events** (`track()`, posted to `/_vercel/insights/event`) are answered and not kept.
- **`@vercel/speed-insights`**: `/_vercel/speed-insights/script.js` is a script that does nothing, and anything sent
  to `/_vercel/speed-insights/` is answered and not kept. Web Vitals aren't recorded.

Only these default addresses are answered, and only on domains that go through the edge: an app that moved them
(`basePath`, `scriptSrc`, `endpoint`) gets nothing from the edge there, and on its LAN address the app answers them
itself (usually with a 404). With analytics off for the app (or for every app), the script is still served and the views are
answered, but nothing is counted. Of a posted view's body, the edge's log keeps only the page it names (its address up to
any `?` or `#`, 2,048 characters at most). A body that doesn't start with the page, as Gitberth's script sends it, is
logged without it, and counts as a request, not a page view.

## What's kept

Exactly this, and nothing else:

- **The edge's log**, its container's output: one line a request of a counted app or site, with what
  [How it works](#how-it-works) lists (the visitor's network, never their address), and for a posted view the page it
  names. nginx's own error lines go there too (an app that didn't answer, a request past the edge's
  [shares](networking.md#every-domain-goes-through-gitberths-edge)): they name the request as it came, its query
  included, and the address it came from, which is the tunnel's, never a visitor's. Docker keeps the log on the host's
  disk until it rotates it: with Docker's default log driver, three files of 10 MB for the edge, so a busy host keeps
  hours of it and a quiet one weeks. It's gone when the edge is made again.
- **`analytics.db`**: the counts (requests, page views, visitors, statuses, bytes, response times), each day's top lists,
  how each deploy's first minutes went, the day's random key, and the day's visitors as hashes of 8 bytes. No address,
  network or user agent.
- **Backups** hold `analytics.db` without the day's key and the visitors' hashes. A Gitberth restored from one counts that
  day's visitors again from the restore on.

## How long it's kept

| What | Kept |
|---|---|
| Counts by the minute | 48 hours |
| Counts by the hour | 90 days |
| Counts by the day, and each day's top lists | 400 days |
| The day's key and the visitors' hashes | Until the day (UTC) is over; never in a backup |
| The edge's log | Until Docker rotates it (three files of 10 MB) |

The cleanup runs once a day. When an app or a site is removed, its counts go with that cleanup.

## Turn it off

- **For the whole Gitberth**: **Settings › Domains (Cloudflare) › Count visits on app domains**. Off, the edge records
  nothing for any app or site.
- **For one app**: **Count visits** on the **Domains** card of its **Network** tab. Off, the edge records nothing of that
  app's requests.

Either one saves as you switch it, and takes effect within seconds.

## Read it from a script or an agent

`get_app_analytics` gives an app's totals, its series (a point a minute for the last hour, an hour for 24 hours and 7
days, a day for 30 and 90 days), its top lists, its slowest pages (with their 95th percentile), the totals of the
period before (for the change), and the alert after its last deploy if one was raised, to an AI agent or over the API
(`POST /api/v1/tools/get_app_analytics` with a token that has **Read** access). See the
[API reference](../reference/api.md#get_app_analytics).

## Related

- [Networking](networking.md#every-domain-goes-through-gitberths-edge)
- [Domains](domains.md)
- [Health and monitoring](health-and-monitoring.md)
- [Notifications](notifications.md)
- [Deploys and rollbacks](deploys-and-rollbacks.md)
