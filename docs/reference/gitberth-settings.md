# Gitberth's settings

The **Settings** page holds the settings for Gitberth as a whole: the people who sign in, its theme, GitHub, GitLab and registry access, notifications, image updates, domains, sites, uptime checks and the status page, keeping apps running, the engines apps run on (this host's and Proxmox servers), the network, deploys, Docker's disk, apps' databases, saving and restoring backups, tokens for AI agents and the API, the audit log, and what this installation runs on. It's for Owners and Admins: a Developer or Viewer who opens it is told why not (see [Users and roles](../guides/users.md)). Open it from **Settings** at the bottom of the sidebar, or from the account menu at the top right. Your own password is on **Your account**, in the same menu. Each app has its own settings on its page instead; see [App settings](app-settings.md).

The list on the left jumps to each section, in alphabetical order, as the page has them: **AI agents and API**, **Appearance**, **Audit log**, **Automatic backups**, **Databases**, **Deploys**, **Disk**, **Domains** (the **Domains (Cloudflare)** section), **Engines**, **Git hosts**, **GitHub access**, **GitHub integration**, **GitLab**, **Guest passes**, **Health alerts**, **Keep apps running**, **Logs**, **Network**, **Notifications**, **Own LAN addresses**, **Registries**, **Save and restore**, **Shared variables**, **Sites**, **System**, **Updates**, **Uptime and status page** and **Users**. Each section saves on its own, and every change is recorded in the [audit log](../guides/audit-log.md).

![The Settings page](../images/settings.webp)

Gitberth's own process settings, such as the data folder and the Docker address, are environment variables instead: see [Configuration](configuration.md).

## Appearance

Gitberth's colours. A pick is saved at once and the page changes straight away; it's kept in Gitberth, so every browser and device you sign in from gets it.

![Settings, Appearance: One theme or Match my device, and the seven themes, each card drawn in its own colours](../images/settings-appearance.webp)

| Field or button | What it does |
|---|---|
| **Theme**: **One theme** | The same theme on every device. Pick it from the cards: each shows a little of Gitberth in that theme. |
| **Theme**: **Match my device** | A light theme while the device is set to light, and a dark one while it's set to dark (some devices switch by the time of day), changing as soon as the device does. Pick one under **By day** and one under **By night**. |

The themes:

| Theme | What it looks like |
|---|---|
| **Dark** | Gitberth's own: near-black with a blue cast. |
| **Dim** | A softer dark: slate grays that are easier on the eyes for long sessions. |
| **Graphite** | Plain grays with no tint, and an indigo accent. |
| **High contrast** | Black and white, strong lines and a yellow focus ring. |
| **Uplink dark** | A network console's look: neutral grays and a bright blue. |
| **Light** | White and soft grays, with Gitberth's blue. |
| **Uplink light** | The network console's look by day: white, light grays and a bright blue. |

Terminals, deploy logs, code and the file editor stay dark in every theme. The status page and the down page aren't Gitberth's own pages: they follow each visitor's own light or dark setting.

Default: **One theme**, **Dark**; with **Match my device**, **Light** by day and **Dark** by night. Each change is recorded in the [audit log](../guides/audit-log.md) as `ui.theme`.

## GitHub access

For private repositories, and the repo variables apps keep their environment in.

![Settings, GitHub access](../images/settings-github.webp)

| Field or button | What it does |
|---|---|
| **Token** (**Replace the token** once one is saved) | A GitHub personal access token. A fine-grained token needs **Contents: Read-only** and **Variables: Read and write** on the repositories you deploy, and for [GitHub integration](#github-integration) **Commit statuses: Read and write**, **Pull requests: Read and write** and **Webhooks: Read and write**; a classic token needs the **repo** and **admin:repo_hook** scopes. Gitberth never changes your code. |
| **Save token** / **Replace token** | Asks GitHub who owns the token, then saves it encrypted. An invalid or expired token isn't saved. |
| **Check the token** | Asks GitHub now whether it takes the saved token, whose it is and when it expires: "GitHub took the token: it's …'s, and it expires on Dec 1, 2026.", "GitHub refused the token: it has expired or was revoked. Save a new one." or "Couldn't ask GitHub: …. Nothing changed." |
| **Remove** | Forgets the token. Private repos can't be cloned until you add one again. |

Once saved, the section shows **Token saved**, the GitHub account it belongs to, and when it expires. In its last 3 weeks the expiry is highlighted with **renew it soon**, and once it has passed it says **expired** in red; its tip says when Gitberth last checked the token. Without a token it shows **No token** and **Private repositories can't be cloned yet.** Public repos need no token.

Gitberth checks the token with GitHub every 6 hours, and at once when GitHub turns it away. A banner at the top of the section (and on the dashboard) says when the token expires within 3 weeks, a week or a day, when it has expired, and when GitHub refused it: see [Tokens and sign-ins](../guides/troubleshooting.md#tokens-and-sign-ins).

Default: no token. Saving a token makes Gitberth check every repo again right away, and try again whatever GitHub refused the last token. See [Deploy from GitHub](../guides/deploy-from-github.md) for how to create one.

## GitHub integration

Deploys reported on GitHub, and deploys that start the moment you push. See [GitHub integration](../guides/github-integration.md).

| Field or button | What it does | Default |
|---|---|---|
| **Commit statuses** | Each deploy that builds a commit marks it on GitHub: pending while it builds, then live (linking to the app) or failed (linking to the deploy log). A commit that was skipped gets success, saying why. One status per app, named **Gitberth: &lt;app&gt;**, and **Gitberth preview: &lt;app&gt;** for its previews. Needs **Commit statuses: Read and write**. | On |
| **Comments on pull requests** | A preview of a pull request keeps one comment on it up to date: its state, address, commit and time. Needs **Pull requests: Read and write**. | On |
| **Host name for GitHub's webhooks** | Instant deploys, shown while domains are on: a host name nothing else uses, like `hooks.example.com`. Only its addresses `/hooks/github`, `/hooks/gitlab` ([GitLab's project hooks](#gitlab)), `/hooks/gitea/<id>`, `/hooks/bitbucket` and `/hooks/git/<id>/<key>` ([Git hosts](#git-hosts)) and `/hooks/deploy/<token>` ([deploy hooks](../guides/deploy-hooks.md)) go to Gitberth through the tunnel, never behind Access; every other address answers 404. **Turn on** routes it and adds the DNS record; **Save** moves it to another name; **Turn off** asks first, then takes its route out. | None: Gitberth checks every 30 seconds, and deploy hooks work on your network only |
| **Payload URL**, **Content type**, **Secret**, **Events** | What GitHub's webhook needs, to add it by hand when the token can't (no **Webhooks: Read and write**). **Show** reveals the secret; the copy buttons copy. | |

When GitHub refuses one of these on a repo, a banner says which permission is missing (for example **Commit statuses aren't set on you/website**) and Gitberth stops asking on that repo for an hour, or until a token is saved again; the banner goes with the hour, and comes back if GitHub refuses again. Other repos carry on. A token GitHub refuses outright stops it everywhere (**Commit statuses aren't set: GitHub refused the token**). A list under the webhook values says, per repo, **Webhook added**, **Webhook set up** or why not. With domains off, the section says instant deploys need them.

## GitLab

Projects on gitlab.com or your own GitLab: private ones, their CI/CD variables, merge request previews, statuses and instant deploys. See [GitLab](../guides/gitlab-integration.md).

![Settings, GitLab with a token saved: its user, expiry and scopes, the GitLab address, what deploys tell GitLab, and instant deploys](../images/settings-gitlab.webp)

The switches **Commit statuses** and **Comments on merge requests** sit under **What deploys tell GitLab**, and the hook's
values under **Instant deploys**.

| Field or button | What it does | Default |
|---|---|---|
| **GitLab address** | gitlab.com, or your own GitLab's address, with the path it's served under if it has one (`https://gitlab.example.com`, or `http://192.168.50.10:8929/gitlab` for one on this host). GitLab apps follow it: a project is kept by its path, never with the address. | `https://gitlab.com` |
| **Token** (**Replace the token** once one is saved) | A personal, project or group access token. **api** does everything; **read_api** and **read_repository** alone deploy, preview and read the variables, and report nothing. Kept encrypted, never shown again. | None: public projects only |
| **Save** / **Save token** / **Replace token** | Saves the address and, when one is typed, the token, once GitLab took it (it's asked who the token is and which scopes it has). A token GitLab refuses isn't saved. | |
| **Check the token** | Asks GitLab again who the token is, its scopes and when it expires. A token GitLab refuses gets its banner at once. | |
| **Remove token** | Asks first, then forgets the token. Project hooks Gitberth added stay on GitLab. | |
| **Commit statuses** | Each deploy that builds a commit marks it on GitLab: running while it builds, then success (linking to the app) or failed (linking to the deploy log); canceled when it was. Named **Gitberth: &lt;app&gt;** and **Gitberth preview: &lt;app&gt;**. Needs **api**. | On |
| **Comments on merge requests** | A preview of a merge request keeps one comment on it up to date: its state, address, commit and time. Needs **api**. | On |
| **URL**, **Secret token**, **Trigger** | Shown while there's a host name for webhooks (**GitHub integration › Instant deploys**): what GitLab's project hook needs, to add it by hand when the token can't (no **api**, or no Maintainer role). **Show** reveals the secret token; the copy buttons copy. | |

Once saved, the section shows **Token saved**, whose it is, on which GitLab, when it expires (**renew it soon** in its last 3 weeks, **expired** after) and its scopes, and a banner naming each scope it lacks and what for. As for GitHub's, a banner says when the token expires within 3 weeks, a week or a day, when it has expired, and when GitLab refused it ([Tokens and sign-ins](../guides/troubleshooting.md#tokens-and-sign-ins)). When GitLab refuses something on a project, a banner says so (for example **Commit statuses aren't set on you/website**) and Gitberth stops asking on that project for an hour, or until a token is saved again; a token GitLab refuses outright stops it everywhere. A list under the hook's values says, per project, **Webhook added**, **Webhook set up** or why not.

## Git hosts

Every Git host besides GitHub and GitLab: Forgejo and Gitea instances, Bitbucket, and any other Git server. See
[Git hosts](../guides/git-hosts.md).

Each host is a row: its mark, its name (**Forgejo at git.example.com**, **Bitbucket**, or a server's host name), what it is
and whose token it has, and its buttons. **Change** opens its panel under the row.

| Field or button | What it does | Default |
|---|---|---|
| **Add a host** | Opens the form: pick **Forgejo or Gitea**, **Bitbucket** or **Another Git server**, fill in its fields, and save. | |
| **Address** (Forgejo or Gitea) | The instance's address, with the path it's served under if any. | |
| **Access token** (**Replace the token** once one is saved) | Read and write on repository, read on user. Kept encrypted, never shown again, and sent only to the address it was saved for: a new address needs it again. | None: public repositories only |
| **User name or email**, **API token or app password** (Bitbucket) | Your Atlassian email with an API token, or your Bitbucket user name with an app password. | |
| **Server**, **User name (https)**, **Password or token (https)** (another Git server) | The server's host name, and the sign-in for its https URLs. A saved password is sent only to that server: a new name needs it again (or **Forget the password**). | None |
| **Check and save** / **Save** | Asks a Forgejo or Gitea instance what it is and who the token is, and Bitbucket who the credentials are, then saves; a token they refuse isn't saved. | |
| **Test** | Asks the host again who the token is. For another Git server: lists the branches of the repository in **Test with a repository**. | |
| **Commit statuses**, **Comments on pull requests** (Forgejo, Gitea, Bitbucket) | What deploys tell the host, as for GitHub. | On |
| **URL** (Forgejo, Gitea, Bitbucket) | The host's webhook URL, shown while there's a host name for webhooks (**GitHub integration › Instant deploys**). Gitberth adds the webhook to every repository it deploys there, each with a secret of its own. | |
| **On your network**, **From the internet**, **hooks/post-receive** (another Git server) | The server's own webhook URL, at Gitberth's address and (with a host name for webhooks) through the tunnel, and the post-receive hook that calls them after each push. Put the script in each repository on the server. See [A Git server's own webhook](../guides/git-hosts.md#a-git-servers-own-webhook). | |
| **Make a new URL** (another Git server) | Asks first, then makes a new key for the server's webhook URL: the old one stops working at once. | |
| **Make an SSH key** / **Make a new key** (another Git server) | Makes the key pair Gitberth signs in with over ssh, and shows its public key to add as a deploy key. | None |
| **Pinned host keys**, **Forget** (another Git server) | The server's host keys Gitberth pinned on first use, by fingerprint, one for each port it's reached on. Once one is pinned, any other key is refused, of whatever type. **Forget** asks first: the next connection pins the server's key again. | |
| **Remove** | Asks first, then forgets the host and its secrets. Its apps stay, and clone without a sign-in. | |

## Notifications

Failed deploys, crashes, failing health checks, apps that go down, tokens about to expire and a disk getting full, by email, Discord, Slack, ntfy, Telegram, Gotify, Pushover or a webhook. See [Notifications](../guides/notifications.md).

![Settings, Notifications with a Discord channel and an ntfy topic, each with its last delivery, then Add a destination and Tell me when](../images/settings-notifications.webp)

The events are switches under **Tell me when**. With no destination the section says **Nothing is sent yet**.

| Field or button | What it does | Default |
|---|---|---|
| **Add a destination** | Opens a dialog for one place messages go (**Send to** picks the kind; **Name** is what the list calls it): **Email** (mail server, port, **STARTTLS**, **TLS** or **None**, user name and password, **From**, **To**), **Discord** or **Slack** (the channel's webhook URL), **ntfy** (the topic's URL, and an access token for a topic that needs one), **Webhook** (a URL, and a bearer token if it wants one), **Telegram** (a bot's token and the chat's ID), **Gotify** (the server's address and an application token) or **Pushover** (a user key and an application's API token). **Add and send a test** saves it encrypted and sends a test. Up to 10. | None: nothing is sent |
| **Send a test** | Sends a test to that destination now. | |
| **Edit** | The same dialog. A secret field (a webhook URL, a token, a key, the password) left empty keeps the saved one; saved secrets are never shown again. A saved token is kept only while the address stays the same. | |
| **Remove** | Asks first, then forgets the destination and its secrets. | |
| **A deploy fails** | A failed build, a new version that didn't pass its checks, a scheduled restart that didn't work. | On |
| **A deploy succeeds** | Deploys that build a commit; not restarts, settings changes or starts. | Off |
| **An app crashes** | An error exit or running out of memory, of any container. A crash loop sends one message, then a count every 30 minutes. | On |
| **A health check fails** | Docker marks an app unhealthy, and again once it passes. | On |
| **An app goes down** | Its [uptime check](../guides/uptime-and-status-page.md) fails twice in a row, and again once it's back up. | On |
| **Gitberth brings an app back** | An app meant to run stopped by itself and Gitberth started it again (see [Keep apps running](#keep-apps-running)): once it runs again, once more if Gitberth stops trying after 4 tries, and if its try every 6 hours after that brings it back. | On |
| **A certificate is about to expire** | A domain's certificate expires within 14 days, and again within 3. | On |
| **A token is about to expire or is refused** | A GitHub, GitLab or Cloudflare token, a registry sign-in or an API token in use: 3 weeks, a week and a day before it expires (an API token a week and a day before), once it has, and the moment its service refuses it. | On |
| **Docker's disk gets full** | Free space drops under the warning line (see [Disk](#disk)), again when it's so low Gitberth stops pulling images, and once there's room again. | On |
| **An automatic backup fails** | A scheduled backup or **Back up now** didn't reach its destination: once, again when the reason changes or a day later, and once a backup works again (see [Automatic backups](#automatic-backups)). | On |
| **A new version is out** | A new version of Gitberth (see [Updates](#updates)), or a newer image of an app set to **Tell me**: once for each; and how an update of Gitberth itself ended. | On |
| **An app's CPU or memory stays high** | Above the line of [Health alerts](#health-alerts) (or the app's own) for its minutes, and once it's back under. | On |
| **Gitberth restarts an unhealthy app** | Each restart of an app Docker says is unhealthy, and once more if Gitberth stops trying after 3 in an hour (see [Keep apps running](#keep-apps-running)). | On |
| **A scheduled command fails** | A run of an app's scheduled command ends with an error or runs too long, and once one passes again. | On |
| **Sending logs fails** | A destination of [Logs](#logs) hasn't taken the lines for 10 minutes, and once it works again. | On |
| **Errors jump after a deploy** | In the 10 minutes after a deploy, at least 5% of the app's domains' answers are server errors (`5xx`), 3 times the share of the hour before, with at least 50 requests. Once per deploy; see [The alert after a deploy](../guides/analytics.md#the-alert-after-a-deploy). | On |
| **Previews too** | Deploys of previews as well. | Off |

Each destination's row shows where it goes without its secret (`https://discord.com/…`), and how its last message went: **Sent 2 min ago** or **Failed 2 min ago** with the reason. An app's own **Notifications** switch (its Settings tab, **General**) leaves it out; the line under the switches counts the apps left out.

## Registries

Sign-ins for private images, used to pull them and to check them for updates. Public images need none.

![Settings, Registries](../images/settings-registries.webp)

| Field or button | What it does |
|---|---|
| **Registry** | The registry's address, like `ghcr.io`, `docker.io` or a registry on your LAN with its port. Docker Hub's other names count as `docker.io`. |
| **Username** | The user name it signs in with. |
| **Password or token** | Never shown again once it's saved. For GitHub's registry, use a token that can read packages. |
| **Verify and save** | Signs in once through Docker to check it works, then saves it encrypted. For a registry that already has a sign-in, the new one replaces it once it's verified. If the registry refuses, the **Not saved** banner says why and nothing is saved. |
| **Remove** | Asks first. Apps on that registry's private images can't be pulled or checked for updates until you add a sign-in again. Nothing that runs changes. |

Each saved sign-in shows its registry, user name, when it was added, and **signed in …** with when it was last verified (or **saved**). When Gitberth can't read its saved password any more, for example because its keys were lost, it says **needs its password again: enter it below**: type the registry, user name and password again and click **Verify and save**. When the registry turned the sign-in away in an update check, and again when Gitberth signed in with it at once, it says **refused on …: enter its password again**, with a banner at the top of the section and on the dashboard; entering it again takes them away. A registry never says when a sign-in expires, so only its refusal is told. There's one sign-in per registry. Default: none.

**New app** also uses a registry's sign-in to read an image's ports, volumes and health check before it's pulled.

## Updates

Gitberth's own new versions, how often images are checked for a newer version, and when apps may update on their own. See [Updating Gitberth](../guides/updating-gitberth.md) and [Image updates](../guides/updates.md).

**Gitberth** comes first: the version this Gitberth runs (and its commit), the newest release and when it came out, **What's new in …** with the release's notes, and how the last update of Gitberth ended (**Updated to 1.19.0.**, or why it went back).

| Field or button | What it does | Default |
|---|---|---|
| **Check now** | Asks GitHub for Gitberth's newest release now. Gitberth also asks a few minutes after it starts and then every 6 hours. | |
| **Update to …** | Shown when a newer version is out and this Gitberth can replace itself (it runs in a container from its published image). Pulls the new version (a failed pull changes nothing), keeps a copy of Gitberth's databases and keys, and starts the update; each step shows as it runs, and the page comes back by itself on the new version. Refused while a deploy, a backup or a restore runs. | |
| **When a new version comes out** | **Tell me**: a notification once for each new version, and **Update to …** here. **Update by itself**: between 03:00 and 05:00 in Gitberth's time zone, once no deploy, backup or restore runs. **Do nothing**: the new version only shows here. | **Tell me** |

A Gitberth that can't replace itself (one you built yourself, one pinned by digest, one not in a container) says why, and still tells you about new versions.

**Apps' images** follow:

![Settings, Updates](../images/settings-updates.webp)

| Field | What it does | Default | When to change it |
|---|---|---|---|
| **Check for updates every** | How many hours apart Gitberth asks a registry about each image, 1 to 168. One request per image, however many apps use it. Apps set to **When I ask** aren't checked. | 6 hours | Shorter to hear of updates sooner; longer to send fewer requests. |
| **Automatic updates run between** | The hours in which apps set to **Automatically** update. A window can run past midnight. The times are in Gitberth's time zone, the `TZ` in its `.env`; the help under the field names it, like **Gitberth's time zone: UTC (set with TZ). Only apps set to update on their own, and never a database.** | 03:00 and 05:00 | To update at a time when nobody uses the apps. |
| **New apps Gitberth builds: a new build of a base image** | The **Base image updates** choice a new Git or uploaded app gets: **Rebuild** (the commit it runs is built again with the new build, in the window above), **Tell me** (its page, the dashboard and a notification say so, with a **Rebuild** button) or **Off**. It covers the images an app's Dockerfile starts from (`FROM node:22-alpine`) and Railpack's, checked on the schedule above. Apps from before have **Tell me**. | **Tell me** | Each app's own choice is in its **Settings › Source**. See [Base image updates](../guides/updates.md#base-image-updates). |
| **New apps from an image** | The **Updates** choice a new app gets, from a registry, a local image, a pasted `docker run` or Compose service, or the blank form: **When I ask**, **Tell me** or **Automatically**. The line under it says what that means. An image pinned by digest or ID gets **When I ask**, since it can't update, and a database gets **Tell me** instead of **Automatically**. Databases, Gitberth itself and Compose containers never update by themselves. | **Tell me** | Each app's own choice is in its **Settings › Image**. |

Click **Save** to save the section. It refuses an interval outside 1 to 168 hours ("Every 1 to 168 hours."), and a window that starts and ends at the same time ("Give the window some length.").

## Domains (Cloudflare)

Optional: apps on their own domains through the Cloudflare Tunnel on the host. See [Domains](../guides/domains.md).

![Settings, Domains (Cloudflare)](../images/settings-domains.webp)

| Field or button | What it does |
|---|---|
| **Manage app domains through Cloudflare** | Off by default. Off, Gitberth doesn't contact Cloudflare or read your tunnel's settings, and your tunnel and DNS stay exactly as you set them. Turned on with a token saved, Gitberth routes every app's domains right away. |
| **Count visits on app domains** | On by default. Gitberth's edge counts each app's and site's requests, page views and visitors, without cookies or stored addresses. Off, it records nothing for any of them. Each app can also be left out on its Network tab. See [Analytics](../guides/analytics.md). |
| **Cloudflare API token** (**Replace the API token** once one is saved) | A custom Cloudflare API token with **Account › Cloudflare Tunnel › Edit, Zone › DNS › Edit and Zone › Zone › Read**, for your account and your domains' zones, and **Account › Access: Apps and Policies › Edit** plus **Account › Access: Organizations, Identity Providers, and Groups › Read** to protect domains, and **Zone › Zone WAF › Edit** plus **Zone › Config Rules › Edit** for apps' firewalls. |
| **Save token** / **Replace token** | Finds the cloudflared container on the host, checks the token against its tunnel, saves it encrypted, and routes the domains. Routes you already made in Cloudflare that go to an app become its domains. |
| **Check the token** | Asks Cloudflare now whether it takes the saved token, and when it expires: "Cloudflare took the token, and it expires on Dec 1, 2026." (or "and it doesn't expire."), "Cloudflare refused the token: it has expired, or was disabled or deleted. Save a new one." or "Couldn't ask Cloudflare: …. Nothing changed." |
| **Remove** | Forgets the token. Routes already in your tunnel stay as they are. |
| **Who may sign in** (under **Protection**, once a token is saved) | The email addresses that may sign in to protected domains through Cloudflare Access, one per line. **Save** updates every protected domain's Access application. It refuses an address that isn't one, and an empty list while a domain is protected. Default: nobody. |
| **Check again** | Asks Cloudflare again whether protection is ready. |
| **Check the firewall** (under **Firewall**) | Reads the custom, rate limiting and configuration rules of every zone apps' domains are in, to see whether Gitberth's token may use them. When every zone answers while an app has a firewall, the firewalls go to Cloudflare within 15 minutes. |

With domains on, the section shows **Token saved** or **No token**, when a token with an end date expires (**token expires Dec 1, 2026**, with **renew it soon** in its last 3 weeks), and the tunnel Gitberth uses, like **Tunnel 1a2b3c4d from the cloudflared container**, or why it can't use one. Notes under the help text say what the last sync did, and what needs attention. With domains off and a token saved, it shows **Token saved** with **Not used while domains are off.**

While domains are on, Gitberth checks the token with Cloudflare every 6 hours, and at once when Cloudflare turns it away. A banner at the top of the section (and on the dashboard) says when the token expires within 3 weeks, a week or a day, when it has expired, and **Cloudflare refused Gitberth's API token** when it did: domains can't be added, moved or removed until a new token is saved, though the routes already in the tunnel keep working. See [Tokens and sign-ins](../guides/troubleshooting.md#tokens-and-sign-ins).

**Protection** is tagged **Ready** (with where visitors sign in, like **Visitors sign in at homelab.cloudflareaccess.com.**, and how many domains are protected) or **Not set up**, with a **Protection isn't ready** banner saying what's missing. A domain is protected with its **Protected** switch on the app's Network tab; see [Protect a domain](../guides/domains.md#protect-a-domain).

**Firewall** is tagged **Ready** when Gitberth's token can read the rules of every zone apps' domains are in, or **Not ready**, with a banner saying what the token lacks for which zone; each zone is listed under it. An app's firewall is set on its Network tab; see [Firewall](../guides/firewall.md).

The domain the [sites](../guides/sites.md) live under is set in [Sites](#sites) below, and on the **Sites** page: it uses
this section's token and tunnel, so domains have to be on first.

## Sites

Sites of files, each at its own name under a domain of yours (one or several): drop a folder on the **Sites** page and it's at
`my-site.example.net` at once. The **Sites** page has the same settings above the sites, and the two stay in step. See
[Sites](../guides/sites.md).

| Field or button | What it does | Default |
|---|---|---|
| **Domains** | Each domain the sites live under, tagged **Routed** once its catch-all route and DNS record work (**Not routed yet**, with why and **Check again**, until then), with how many sites are under it. The first is tagged **Default**: new sites go under it. **Make default** makes another one the default (the sites there stay where they are); **Remove** takes the sites off a domain, and its sites go under the default, keeping their names (with none left, no site answers until there's a domain again). See [More than one domain](../guides/sites.md#more-than-one-domain). | None |
| **The sites' domain** / **Add a domain** | A domain on your Cloudflare account for the sites: the first (**Save**), or another (**Add**). It's checked first, then gets its own catch-all route and DNS record. It needs Gitberth's domains on, with a Cloudflare token ([Domains (Cloudflare)](#domains-cloudflare)). **Open the Sites page** goes to the sites. | |
| **New sites' names** | What a new site nobody named is called: **After the folder** (`my-site`, with a short tag when that's taken) or **Random**, 4 hex digits like `3fa9`. A name given on purpose is kept as it's given. See [New sites' names](../guides/sites.md#new-sites-names). | After the folder |
| **Time to live** | **Hours at most** after a site is put up, and **hours without a visit**: at whichever comes first, the site goes, with every version Gitberth kept of it. 0 is no limit. **Save** asks first when sites there are past the new hours. An app's site name never goes by itself. See [Time to live](../guides/sites.md#time-to-live). | 24 and 6 |

Each change is recorded in the [audit log](../guides/audit-log.md): `sites.domain` (a domain added, made the default or
taken off), `sites.names` and `sites.lifetime`.

## Features

Parts of Gitberth that stay hidden until you turn them on.

- **Move in from another host**: a switch for each host [Move in](../guides/move-in.md) brings apps over from (Vercel,
  Netlify, Heroku, Render, Railway, Fly.io, and A repository). Each is off until you turn it on. A host that's on gets
  its button on **New app**, under **Move in from another host**, and Move in lists it; one that's off isn't shown
  anywhere, and no move starts from it. With every host off, New app shows only its own sources. Each change is in the
  [audit log](../guides/audit-log.md).

## Uptime and status page

How often every app is checked from outside, and the public status page. See
[Uptime checks, the status page and the down page](../guides/uptime-and-status-page.md).

![Settings, Uptime and status page: how often apps are checked, and the status page on, with its title, description, apps and host name](../images/settings-uptime.webp)

| Field or button | What it does | Default |
|---|---|---|
| **Check each app every** | How many seconds apart each app is checked, 30 to 900. Two failed checks in a row make an app down. **Save** saves it. | 60 seconds |
| **Status page** | A public page with each listed app's state, 90 days of uptime and the last 14 days' incidents. On your network at `/status` and `/status.json` without signing in; while it's off both answer 404. | Off |
| **Title** | The page's title, up to 60 characters. | **Status** |
| **Description** | A sentence under the title, up to 280 characters. | None |
| **Apps it lists** | **Every app with uptime checks** (apps added later too), or **Only the apps I pick**, from the list under it. | Every app with uptime checks |
| **Show response times** | Each app's average response time over the last 24 hours. | Off |
| **Host name on the internet** | Needs domains: a host name nothing else uses, like `status.example.com`. The tunnel sends the whole host to the status page, with its DNS record like any domain, and nothing else of Gitberth's answers there. Not an app's domain, nor GitHub's webhook host. Emptied, its route and the DNS record Gitberth added go. | None |
| **Save status page** | Saves the status page's settings. The line next to it links the page on your network and on the internet, or says **Off: /status answers 404.** | |

Every change is recorded in the audit log.

## Keep apps running

Apps that stop by themselves, and containers that go missing, are started again: an app that's meant to run but crashed
and that its restart policy doesn't start, stopped when Docker or the host restarted, or lost its container. An app you
stopped, in Gitberth or with `docker stop`, stays stopped. See
[When an app stops by itself](../guides/health-and-monitoring.md#when-an-app-stops-by-itself).

![Settings, Keep apps running: Bring apps back by themselves, on](../images/settings-keep.webp)

| Field or button | What it does | Default |
|---|---|---|
| **Bring apps back by themselves** | Every 30 seconds Gitberth looks at every app that's meant to run and brings back one that stopped by itself: up to 4 tries in a row (at once, then 1, 5 and 15 minutes after the try before), then it tells you and only tries every 6 hours. Off, every stopped app is left as it is. Saved at once. | On |
| **Gitberth stopped bringing these back** | Shown only when there are some: each app it gave up on, why, and when. **Start** starts it as its own Start button does; its tries count from the first again. | |
| The line under them | How many times Gitberth brought an app back in the last 24 hours, and which apps, like **Brought back 3 times in the last 24 hours: orders-api and website.** | |
| **Restart apps that turn unhealthy** | Every 30 seconds Gitberth restarts a running container Docker says is unhealthy: at most 3 times in an hour, then it tells you and leaves it as it is until its health check passes again or someone restarts it. An app can be left out on its Settings tab. The apps it stopped restarting are named under the switch. Saved at once. See [When an app turns unhealthy](../guides/health-and-monitoring.md#when-an-app-turns-unhealthy). | On |

Every change of the switches is recorded in the audit log.

## Logs

Every container's output (stdout and stderr), kept by app through its deploys, restarts and recreates, and searchable on
its **Logs** tab under **History**. A copy can go to Grafana Loki, a syslog server or any URL. See
[App logs](../guides/logs.md).

| Field or button | What it does | Default |
|---|---|---|
| **Kept now** | What the logs take, from which time on, about how many lines, and how many containers Gitberth follows. | |
| **Keep logs for** | Lines older than this go, oldest first, every 10 minutes. 1 to 365 days. | 14 days |
| **At most** | The most room the logs may take, 0.1 to 1000 GB. Past it, the oldest lines go until they take about 85% of it; while Docker's disk is low, three quarters of it, and half when it's almost full. Checked every 10 minutes, and each time new lines come to 5% of it. | 2 GB |
| **Save** | Saves both and trims the logs to them at once. | |
| **Add a destination** | Opens a dialog for one place a copy goes: **Loki** (its push URL, and **None**, **User and password** or **Token** to sign in), **Syslog** (server, port, and **UDP**, **TCP** or **TLS**) or **HTTP** (a URL, and a bearer token if it wants one), for **Every app** (Gitberth's own container left out: tick it under **Chosen apps** to send its lines) or **Chosen apps**. **Add and send a test** saves it encrypted and sends a test line. Up to 10. | None |
| **Test** | Sends a test line to that destination now. | |
| **Edit** | The same dialog. A password or token left empty keeps the saved one while the URL stays the same; a new URL needs it again. Saved ones are never shown again. | |
| **Remove** | Asks first, then stops sending there and forgets its secrets. The logs kept here stay. | |

Each destination's row says where it goes (without its secrets) and which apps, and how it's doing: **Sent 12,345 lines,
the last 2 s ago**, or **Failing for 3 min** with the reason and how many lines wait. While one fails, its newest 20,000
lines (32 MB at most) wait and Gitberth tries again, at most a minute apart; after 10 minutes, **Sending logs fails** in
[Notifications](#notifications) tells you. A backup takes the logs only when **App logs** is ticked (see
[Save and restore](#save-and-restore)). Every change is recorded in the audit log, without addresses' secrets,
passwords or tokens.

## Health alerts

A notification, an entry in the app's Activity, and a banner on the dashboard when an app's CPU or memory stays high, and again once it's back under. See [Health alerts](../guides/health-and-monitoring.md#health-alerts).

| Field or button | What it does | Default |
|---|---|---|
| **Alert on high CPU and memory** | On or off, for every app. | On |
| **CPU above** and **For** | The line: the app's average CPU over that many minutes, as a share of its CPU limit, or of the host's CPUs when it has none. 10 to 100%, 1 to 60 minutes. | 90% for 10 minutes |
| **Memory above** and **For** | The same for memory, against its memory limit, or the host's memory. | 90% for 5 minutes |
| **Save** | Saves the four numbers and the switch. | |

The line under the fields names the apps that are high now, and how many have numbers of their own or no alerts (each app's **Settings** tab, **Health alerts and restarts**). Gitberth's apps on a Proxmox server are watched too, from the server's readings, against their own CPUs and memory or the server's; the server's other containers aren't. Every change is recorded in the audit log.

## Engines

Where apps run: this host's engine, and the Proxmox VE servers whose containers show in **Apps** and where Gitberth can
deploy apps. See [Engines](../concepts/engines.md) and [Proxmox VE servers](../guides/proxmox-servers.md).

![Settings, Engines: this host's Docker, and Add a Proxmox server with the server's address typed, before its certificate is read](../images/settings-engines.webp)

The first row, **This host**, is read-only: **Docker** or **Podman** and its version, **where Gitberth itself runs and
builds**. Each server added below it shows its name, address and node, how it is (**connected**, **can't be read now**,
what **Test** found, or **needs its token's secret again**), and when it was added.

| Field or button | What it does | Default |
|---|---|---|
| **Add a Proxmox server** | Opens the form below, in two steps. | |
| **Address** | The server's IP address or name, as this host reaches it, with its port when it isn't Proxmox's 8006. | |
| **Read its certificate** | Asks the address for its certificate without trusting it, and shows its **Fingerprint** (SHA-256), **Subject**, **Issuer** and **Expires**, to compare with Proxmox's own (the node's **System › Certificates**). | |
| **It's my server's** | Pins that fingerprint: Gitberth trusts no other certificate at this address. **Change** goes back to the address. | |
| **API token ID** | The token Gitberth signs in with, as Proxmox shows it under **Datacenter › Permissions › API Tokens**: `user@realm!name`. | |
| **Secret** | The token's secret, kept encrypted and never shown again. Sent only to the address it was saved for. When editing, empty keeps the saved one (a new address needs it again). | |
| **Check** | Signs in with the token over the pinned certificate, and lists each node's storages and bridges. Nothing is saved. | |
| **Node** | The node Gitberth's own containers go on. Containers on every node show in **Apps**. | The first node online |
| **Template storage** | A storage that holds container templates (`vztmpl`), where the images Gitberth ships go. | The node's first |
| **Disk storage** | A storage that holds container disks (`rootdir`), where Gitberth's own containers' disks go. | The node's first |
| **Bridge** | The bridge Gitberth's own containers join, and get their own LAN address through. | The node's first |
| **Container numbers** | The numbers (VMIDs) Gitberth's own containers take there, from 100 up: the only ones it makes or changes. It starts, stops or restarts any other only when you click. | 9000 to 9099 |
| **Name** | What Gitberth calls the server, on its containers' mark in **Apps**. | `Proxmox` and its address |
| **Add the server** (**Save** when editing) | Checks the server once more with what's picked, then keeps it, its secret encrypted. Nothing is saved when a check fails. | |
| **Test** | Signs in with the saved token and certificate, and says its Proxmox VE version and how many containers it has. | |
| **Edit** | The same form with what's saved, never the secret. | |
| **Remove** | Asks first, then forgets the server and its token. Its containers stay on it as they are, and leave Gitberth's lists. | |

Two servers can't have the same address. While Gitberth's apps run on a server, it can't be removed, and its node, its
template storage, its address (but to the same server's) and a container number range that leaves one of their
containers out can't change: the message names the apps. Every change, and every **Test**, is recorded in the audit log,
never the secret.

## Network

How devices on your LAN reach containers. See [Networking](../guides/networking.md).

![Settings, Network](../images/settings-network.webp)

| Field | What it does | Default | When to change it |
|---|---|---|---|
| **LAN address of this host** | The address every LAN address and connection string Gitberth shows uses: an IP, or a name your PC resolves. The help under it shows the address Gitberth detected and the interface it's on. | Empty: Gitberth uses `GITBERTH_PUBLIC_HOST` if it's set, else the detected address, else the address your browser used. | When the detected address is the wrong one, or you'd rather use a name. |

Click **Save** to save it. When the saved address isn't one of the host's any more, a banner says so, shows the detected address, and **Use it** saves that one instead.

**Shared network** shows the Docker network every app is on (`gitberth` by default), its driver, subnet and how many containers are on it, with **Open in Network ›**.

## Own LAN addresses

Lets a container have an address of its own on your LAN, from a block you keep out of the router's DHCP range. Off by default; the tag next to the title says **On** or **Off**. See [Give a container its own LAN address](../guides/networking.md#give-a-container-its-own-lan-address).

![Settings, Own LAN addresses](../images/settings-own-lan.webp)

While it's off:

| Field or button | What it does |
|---|---|
| **Block** | The addresses Gitberth gives out: a /24 to a /30 like `192.168.50.224/28`, or a range of 4 to 256 addresses. The line under it says what the block covers, or what's wrong with it. |
| **Suggest a block** | Fills in the highest /28 of the host's network where no device answers. |
| **Test** | A helper tries every address of the block and the router, and lists what it found. Nothing is kept. |
| **Turn on** | Makes the Docker network `gitberth-lan` on the host's interface, tests the block from it, and keeps it only when the test passes. |

The section also shows what Gitberth detected: the interface, the network and the router. If Gitberth can't set this up, a **Gitberth can't set this up yet** banner says why.

While it's on, the section shows the **Block**, the **Containers** that have an address (each links to its app), and **Turn off…**, which lists the containers that would lose their address and asks first.

## Deploys

How often Gitberth looks for new commits. Docker's build cache is under [Disk](#disk).

![Settings, Deploys](../images/settings-deploys.webp)

| Field | What it does | Default | When to change it |
|---|---|---|---|
| **Check for new commits every** | How many seconds apart Gitberth runs one `git ls-remote` per repo, 10 to 3600. | 30 seconds | Longer for fewer requests to GitHub; each app also has its own **Deploy on push** switch. |

Click **Save** to save it. Gitberth checks right away with the new interval.

## Shared variables

Values many apps use, set once: for every app, or for the apps that pick them on their **Environment** tab. An app's own
variable of the same name wins. See [Shared variables](../guides/environment-variables.md#shared-variables).

| Field or button | What it does | Default |
|---|---|---|
| **Add a shared variable** | Opens a dialog: **Name**, **Value**, **Secret**, **Build time**, **Which deploys get it** (**All deploys**, **Production**, **Previews**) and **Used by** (**Every app** or **Apps that pick it**). One value per name and scope. Saved encrypted; nothing restarts. | **All deploys**, **Every app** |
| The list | Each one's name with its tags (**Secret**, **Build time**, its scope, who uses it), its value (a secret one masked, with the eye to show it), copy, **Edit** and **Remove**. | |
| **Not live in N apps yet** | Every app a change hasn't reached yet, with what changed and how **Apply** makes it live: a deploy without a build, a new build (a **Build time** value changed), or a recreate of the container. One that can't take them (a container Compose made, say) says why. | |
| **Apply**, **Apply to all** | Makes the change live in one app, or in each listed one after the other. | |

## Disk

Docker's disk: how full it is, what takes the room, and what Gitberth cleans up by itself so that it doesn't fill up. See
[Docker's disk is filling up](../guides/troubleshooting.md#dockers-disk-is-filling-up).

![Settings, Disk: the free space with its bar, the build cache and Clear build cache, the images, Clean up by itself with the days unused build cache is kept, the last cleanup and Clean up now](../images/settings-disk.webp)

| Field or button | What it does | Default |
|---|---|---|
| **Free space** | What's free of the disk's size, like **41.2 GB free of 64.0 GB**, with a bar, and **Getting low** or **Almost full**. The line under it says where the two lines are on this disk: "Gitberth warns under 15.0 GB free and stops pulling images under 5.0 GB." It's measured on Gitberth's data folder, which is on Docker's disk. | |
| **Build cache** | How much room Docker's build cache takes on the host, such as **1.2 GB on this host**, and how much of it no build used for the days below: what the next cleanup removes. The cache keeps each step of every app's builds, so a step whose files didn't change isn't run again and builds are quick. Once a Railpack build has run, a line under it says what [Railpack's builds](railpack.md#which-builder-runs-it) take in their own cache: **Railpack's builds (gitberth-buildkit): 1.2 GB**. On Podman, whose image builds run in buildx's builder, another says what that one keeps: **Image builds (buildx_buildkit_default): 850 MB** (see [Engines](../concepts/engines.md#podman)). | |
| **Clear build cache** | Asks first, then deletes all of the build cache, Railpack's too: gitberth-buildkit and its volume go, and the next Railpack build makes them again. On Podman buildx's builder and its volume go as well, and the next build makes them again. Nothing that runs changes, but the next build of each app runs every step again, so it takes longer. Afterwards Gitberth says how much it freed, like **Cleared the build cache: 3.4 GB freed, Railpack's own cache included. The next builds take longer, since every step runs again.** While a build or a cleanup runs, it's refused, and says which: clear it once that's done. To build one app without the cache instead, use **Deploy without the build cache**; see [Deploys and rollbacks](../guides/deploys-and-rollbacks.md#without-the-build-cache). | |
| **Images** | What every image on the host takes, each layer counted once. Not shown on Docker engines older than 23 (API 1.42). | |
| **App logs** | What the apps' kept logs take (`logs.db` in Gitberth's data folder), and a link to [Logs](#logs), which sets how much they may. While the disk is getting low they're trimmed harder. | |
| **Clean up by itself** | Once a day Gitberth removes the build cache no build used for the days below, keeps the cache under a tenth of the disk (2 to 20 GB), removes the untagged images of its own old builds and the images of deleted apps it was asked to remove, and each app's images beyond the ones it keeps for **Roll back**. When the disk is getting low it also removes the build cache no build used for a day; when it's almost full, all the build cache no build is using. It never removes an image an app runs, names, rolls back to or a container uses, nor anything a build uses: it holds builds off while it runs, and a deploy that gets to its build waits for it. A cleanup Docker fails or refuses is tried again a few minutes later. Railpack's cache too: while gitberth-buildkit runs, the cleanup removes what no Railpack build used for the days below, and once no app uses Railpack, it removes gitberth-buildkit and its volume. On Podman, the same age goes for buildx's builder's cache while it runs. On each Proxmox server in **Settings › Engines**, the daily cleanup also deletes the templates of this Gitberth that no app of it keeps any more (a deleted app's, a deploy's whose own tidy-up failed): only names that carry this Gitberth's install ID, never another's or yours (see [What Gitberth touches on a server](../guides/proxmox-servers.md#what-gitberth-touches-on-a-server)). Off, it only warns. | On |
| **Keep unused build cache for** | How many days the build cache a build hasn't used is kept, 1 to 90. **Save** saves it. | 7 days |
| **Last cleanup** | When the disk was last cleaned up and by whom, what it freed, and what was free after it, like **Today 04:12, by Gitberth: 2.1 GB freed (build cache 2.0 GB, 3 images). 41.2 GB free after.** When it removed templates on a server, it says which: **On servers: removed 2 templates no app keeps (Rack: gitberth-old-3f2a9c1d-….tar, …).** | |
| **Clean up now** | Runs the daily cleanup now, as you, and says what it freed: **Cleaned up: 2.1 GB freed.** or **Nothing to clean up.**, with **And 2 templates no app keeps on servers.** when it removed some there. When Docker fails or refuses it, it says what Docker said. Refused while a build runs or the build cache is being cleared, and while another cleanup does. | |
| **Images of deleted apps** | Shown only when there are some: each deleted app's images still on the host, with how many and about how much room they take. **Kept when the app was deleted** when it was deleted with **Also delete its images** unticked; **Waiting to be removed: a container uses it** when its deletion asked for them to go, and Gitberth removes them once nothing uses them. An image another app names (an app made from a local image, say) isn't listed: it's that app's. | |
| **Remove these images** | Asks first, listing them, then removes the images it listed: an app deleted meanwhile keeps its own until they're listed and asked about too. One a container still uses stays, and Gitberth removes it once nothing does. | |

Every change of the switch or the days, and every cleanup that removed something, is recorded in the
[audit log](../guides/audit-log.md).

## Databases

The Postgres servers apps' databases go on, and the file storage server. Each app adds its own on its Settings tab ›
**Databases**: a database and a role of its own, a Redis, or file storage. See [Databases](../guides/databases.md).

![Settings, Databases with the postgres server Gitberth uses: its image, how apps reach it, who Gitberth signs in as, and Create a Postgres server](../images/settings-databases.webp)

| Field or button | What it does | Default |
|---|---|---|
| The servers | Every container of a Postgres image on the host: **Gitberth uses it**, or **Not usable** with why (it isn't running, it isn't on Gitberth's network, or Gitberth can't sign in to it as its superuser inside its container). Each shows its **Image** and version, how **Apps reach it as** (`postgres:5432` on `gitberth`), and who **Gitberth signs in as**. With none, the section says **No Postgres server yet**. | |
| **Default** / **Make it the default** | The server new databases go on. An app can still pick another when it adds a database. With several and none chosen, a **Choose where new databases go** box asks you to. | The only server Gitberth can use, when there's one |
| **Create a Postgres server** | Pulls `postgres:18` and makes an app of it: container `postgres` (or the first free name after it), reached by that name on Gitberth's network and published nowhere, its data on a volume of its own, a generated superuser password kept as a secret variable, updates that only tell. It becomes the default unless one was chosen. | |
| **File storage** | The file storage server, `gitberth-storage`, once the first app has file storage: whether it's **Running**, its **Image** (Versity S3 Gateway, pinned), where **Apps reach it at** (this host's LAN address and its port, 7070 unless that was taken), **Its files** (the volume `gitberth-storage-data`, which backups save), and buckets whose app is gone (**No app**), each with **Delete**. Before that, a line says Gitberth makes it when the first app gets file storage. See [The file storage server](../guides/databases.md#the-file-storage-server). | |

Choosing the default and setting up a server are recorded in the audit log.

## Automatic backups

Backups on a schedule, to a folder on this host, a network share, an FTP server or an S3 bucket, encrypted so only your
passphrase opens them. See [Automatic backups](../guides/automatic-backups.md).

| Field or button | What it does | Default |
|---|---|---|
| The status lines | The last backup (when, its size and how long it took, or why it failed), and when the next runs. While one is made, its progress. | |
| **Back up now** | Makes one now, to the destination as saved. Not while a backup downloads to your browser or a restore runs. | |
| **Passphrase** and **Passphrase again**, **Set passphrase** | Makes the key pair backups are locked with. Gitberth keeps the public key and the private key sealed with the passphrase, never the passphrase. **Change passphrase…** makes a new pair for new backups; older ones keep opening with theirs. | None: backups can't run until one is set |
| **When** | **Off**, **Every day** or **Every week** at a time (and day), or **Every N hours** (1 to 168), in Gitberth's time zone. A backup missed while Gitberth was down runs 5 minutes after it starts. | Off |
| **Where** | **A folder on this host** (its whole path), **A network share (SMB)** (`//server/share[/folder]`, user, password, domain), **An FTP server** (`ftp://server/folder` or `ftps://…`, user, password; TLS whenever the server offers it) or **An S3 bucket** (endpoint, region, bucket, folder, access key, secret key, path-style addresses). Passwords and secret keys are kept encrypted; left empty, the saved one stays. | A folder on this host |
| **Test the destination** | Writes a small file there, lists it, reads it back and removes it, with the settings as typed. | |
| **Keep the last** | How many of this Gitberth's automatic backups stay at the destination; older ones go after each backup. Nothing else there is touched. | 7 |
| **What's saved** | The same list as **Save a backup**'s. What you untick is kept as left out, so a new app is saved by itself. | Everything the list ticks |
| **Stop everything while saving** | As under **Save a backup**. | Off |
| **The last runs** | The last 20 backups: when, how each started, its size and time, or why it failed. | |

Every change, test and backup is recorded in the [audit log](../guides/audit-log.md).

## Save and restore

One file with everything this host runs, compressed and encrypted with a passphrase, to bring it all back here or on
another machine. See [Back up and restore](../guides/backups-and-restore.md).

![Settings, Save and restore: what's saved with each size, Stop everything while saving, the passphrase twice and Save backup](../images/settings-backup.webp)

Under **Save a backup**:

| Field or button | What it does | Default |
|---|---|---|
| The list | Everything that can be saved, each with its size on this host (**measuring…** while Docker measures a volume): **Gitberth's data** (always saved, with **App logs** under it, left out unless ticked: see [Logs](#logs)), each app with its volumes and databases under it, database servers (dumped while they serve), other containers such as cloudflared, and images only this host has. Unticking an app unticks what's under it; ticking a volume ticks its app. The line under it sums up what's chosen, like **6 items chosen: about 1.2 GB before compression.** | Everything ticked but caches and samples |
| **Stop everything while saving** | Stops every running container (Gitberth aside) for the whole save, then starts exactly those again: one moment for all of them, at the cost of downtime. The list is written down first, so a restart of Gitberth in the middle still starts them again. Apps on a [Proxmox server](../guides/proxmox-servers.md) are stopped there too, and held while their files are read (see [Apps on a Proxmox server](../guides/backups-and-restore.md#apps-on-a-proxmox-server)). Off, databases are dumped while they serve, and a container is paused only while its own volume is copied. | Off |
| **Passphrase** and **Passphrase again** | The passphrase the file is encrypted with, twice: at least 12 characters. Gitberth never keeps it: without it, the file can't be opened. | |
| **Save backup** | The browser downloads `gitberth-backup-<date>.gbak` while Gitberth makes it. The line under it says what's being saved and how much is written, then **Saved 6 items: 1.1 GB, compressed and encrypted.**, or **The save failed: …** with why. | |

Under **Restore from a file**, offered in any Gitberth (while a restore runs, it says so instead):

| Field or button | What it does |
|---|---|
| **Choose a backup file…** | Uploads a `.gbak` file, with its progress and **Cancel**. Upload it from Gitberth's LAN address: through a Cloudflare domain an upload stops at 100 MB. |
| **Its passphrase** and **Open the file** | Opens the file and lists what it holds, restoring nothing: where and when it was saved, by which Gitberth, and each app and container with what's under it. A wrong passphrase says **This passphrase doesn't open the file.**; a damaged file, one that isn't a backup, or one from a newer Gitberth says so in a banner. |
| The list's boxes | One per app and container in the file: tick what comes back. Its volumes, databases and images come with it. Under one that isn't here, **Comes back as it was**; under one that's here, **Replace it** or **Restore as a copy named** with a free name you can change. A line under a row says what's worth knowing here, such as a host port that's taken. See [Bring back one app](../guides/backups-and-restore.md#bring-back-one-app). |
| **Restore the picked items** | Asks first (type `restore` when one replaces what's here), then opens the **Restoring** page: its steps and live log. There's no restart, and nothing else here changes. |
| **Restore everything…** | Only on a Gitberth with no apps yet, with the warnings for this host. Asks you to type `restore`, then brings back all of it and opens the **Restoring** page. Gitberth restarts on the saved data partway through; afterwards you sign in with your user name and password from the machine the backup was saved on. A warning in red keeps it off until it's dealt with. |
| **Remove the file** | Deletes the uploaded file without restoring it. |
| **List them** and **Use this one** | Once automatic backups have a destination: the backups there with their date, size, host and key; **Use this one** fetches one into Gitberth as an upload would, then **Its passphrase** and **Open the file** as above. |

While this Gitberth has no apps, the dashboard says **Moving from another machine? Restore a backup.**, and while a
restore runs, **A restore is running** with a link to its page.

## AI agents and API

Tokens for AI agents (over MCP, at `/mcp`) and scripts (the HTTP API, at `/api/v1`), which use them instead of signing in. See [AI agents and the API](../guides/ai-agents.md). Here an Owner or Admin sees everyone's tokens, each with whose it is, and can revoke any; everyone has their own on **Your account**. A token never does more than the person it belongs to may.

| Field or button | What it does | Default |
|---|---|---|
| **Name** | What will use the token, like `Claude Code`. The audit log names the token for everything it does. Up to 50 characters, and no two tokens in use share one. | |
| **Expires** | **30 days**, **90 days**, **1 year** or **Never**. An expired token stops working by itself, and its expiry is recorded in the audit log. | 90 days |
| **Access** | **Read** (sees everything, changes nothing), **Operate** (Read, plus deploy, restart, start, stop, roll back, cancel, promote, updates, cron jobs and previews on or off) or **Admin** (everything its person may do, like signing in as them: for an Owner or Admin, full control of this host, with apps whose containers reach it all, so treat it like a password). A Viewer's tokens are Read only. | Read |
| **Create token** | Makes it and shows it once (`gbt_` and 43 characters), with a copy button and the setup for **Claude Code**, **VS Code**, **Cursor**, **Claude Desktop**, **Other MCP clients** and the **HTTP API (curl)**. Gitberth keeps only its SHA-256 and its first characters. | |
| **Revoke** | Ends the token at once: every request with it gets 401. It stays in the list, marked **Revoked**. | |

The fields are under **Create a token**. Each token in the list shows its name, access, first characters (`gbt_AbCd1234…`), when it was **Created**, when and from which address it was **Last used**, and when it **Expires** (or **Expired**), with **expires in 5 days** (or **tomorrow**, **today**) by its name in its last week. A token something used in the last 30 days is also warned about with a banner, here and on the dashboard, a week and a day before it expires and once it has (see [When a token expires](../guides/ai-agents.md#when-a-token-expires)). The section also shows the **MCP server**'s and the **HTTP API**'s addresses, with copy buttons, and where the OpenAPI description is (`/api/v1/openapi.json`). Its **Command line** row has the
sign-in line for the [`gitberth` command line](../guides/cli.md) (`gitberth login --url …`, with a copy button) and a
link to getting it.

No tool makes, lists or revokes tokens, manages people, changes a password, or turns off the audit log's recording of changes made outside Gitberth. That's a promise about the tools: for a Read or Operate token it's the whole story, but an Admin token can create an app whose container reaches the whole host, and from there those too. Making and revoking a token, and its expiry, are recorded in the audit log, by name and access, never the token.

## Guest passes

Gitberth from anywhere, for someone you give a pass's address and key. See [Guest passes](../guides/guest-passes.md).

| Field or button | What it does | Default |
|---|---|---|
| **Key** | **One-time**: the key signs a guest in once. **Until revoked**: as often as it's given, while the pass is alive. | Until revoked |
| **Address open** | How long the pass's address is open, and the pass alive: **30 minutes**, **1 hour**, **1 day** or **Always** (until it's revoked). | 1 hour |
| **Create guest pass** | Makes a pass: an address under the sites' default domain, a random name of 8 hex digits, and a key of 256 hex characters, both shown once with copy buttons. It needs the sites' domain ([Sites](#sites)). | |
| **Revoke** | Ends a pass at once: its key signs no one in, a guest signed in with it is signed out, and its address goes. | |

The list has every pass alive and those that ended in the last 30 days: its address, the key's last 4 characters, until
when it's open, and what it's doing (**Waiting**, **Signed in 2×**, **Used**) or why it ended. Three wrong keys at a
pass's address end it. Signed in with a guest pass, this section, **Users**, **Your account** and **AI agents and API**'s
**Create token** are for Gitberth's own address only. Each change is recorded in the [audit log](../guides/audit-log.md):
`guest.create`, `guest.revoke`, `guest.signin`, `guest.wrongkey` and `guest.end`.

## Audit log

Every change to this Gitberth and its apps, who made it and how it ended, in a file of its own. See [Audit log](../guides/audit-log.md).

![Settings, Audit log: how long entries are kept, Record changes made outside Gitberth, the log's file, size and entries, and its buttons](../images/settings-audit.webp)

| Field or button | What it does | Default |
|---|---|---|
| **Keep entries for** | How many days entries are kept, 30 to 3650. Older ones are removed once a day, and the rest still check out. | 365 days |
| **Record changes made outside Gitberth** | Containers, images, networks and volumes changed with `docker` on the host, Compose or another tool, each recorded as Docker's. Gitberth's own changes are recorded either way. | On |
| **Save** | Saves both. The change is itself an entry in the log, made off or on. It refuses a number of days outside the limits ("Keep entries for 30 to 3650 days."). | |
| **Open the audit log** | The **Audit log** page, where entries are searched, filtered and opened. | |
| **Export everything (CSV)**, **JSON Lines** | Downloads every entry in the log. | |
| **Check its integrity** | Walks the chain of hashes and says **The audit log is intact**, or which entry was changed. | |

The section also shows the log's **File** (`/data/audit.db`), its **Size**, and how many **Entries** it holds and since when.

## System

What this Gitberth installation is talking to. Nothing here can be changed.

| Line | What it shows |
|---|---|
| **Docker engine** | The engine's version and the docker CLI's, or **Not reachable** with the reason. |
| **git** | The version of git Gitberth uses, or **Not found**. |
| **Railpack** | The version of Railpack in this image, and the state of gitberth-buildkit, where its builds run: `0.46.1 · builds in gitberth-buildkit (running)`, `(stopped until a build needs it)` or `(made on the first Railpack build)`. **Not in this image** for an image built without it. See [Railpack builds](railpack.md#which-builder-runs-it). |
| **Data folder** | Where Gitberth keeps its data inside its container, `/data` in the published image. |
| **Version** | Gitberth's version, and the commit a published image was built from, like `1.19.0 (3f9c2ab)`. |

## Sign-in

How people sign in besides their password (an Owner's to change). See
[Users and roles](../guides/users.md#two-step-sign-in).

| Field or button | What it does | Default |
|---|---|---|
| **Require two-step sign-in** | Everyone signs in with a code from their phone after the password; whoever hasn't set it up does so at their next sign-in. A passkey counts as both steps. | Off |
| **Callback address to register** | The address to give GitHub or Google for this Gitberth, as you opened it. | |
| **Client ID** and **Client secret** (GitHub, Google) | The OAuth app's or client's, from GitHub or Google. The secret is kept encrypted and never shown again; leave it empty to keep the saved one. | |
| **Save** | Turns the provider's button on (both fields saved): people link their account on their account page, then sign in with it. | |
| **Remove** | Takes the provider's button away. Linked accounts stay linked for when it's back. | |

Changes are recorded in the audit log as `auth.twostep.required`, `auth.provider.changed` and `auth.provider.removed`,
never a secret.

## Users

Everyone who signs in to this Gitberth, with their role (**Owner**, **Admin**, **Developer** or **Viewer**), user name,
display name and email, and when they last signed in. See [Users and roles](../guides/users.md).

| Field or button | What it does | Default |
|---|---|---|
| **Role** (in a person's row) | Their role, changed at once. An Admin can't change an Owner or make one; nobody changes their own; the last Owner stays one. | |
| **Reset password** | A one-time link, valid 24 hours and shown once, at which they pick a new password. | |
| **Reset two-step** | For a lost phone: turns their two-step sign-in off, so they sign in with the password alone and set it up again. An Admin can't reset an Owner's. | |
| **Remove** | Takes them out: their sign-ins end and their API tokens go. Not yourself, and not the last Owner. | |
| **Role** (under **Invite someone**) | The role the invitation gives. | Developer |
| **Who it's for** | A note for the list of open links: a name or an email address. Optional. | |
| **Create invitation link** | A one-time link, valid 24 hours and shown once, at which someone picks a user name and password and comes in. | |
| **Take back** | Ends a link that hasn't been used. | |

Every change is recorded in the audit log: `auth.user.invited`, `auth.user.joined`, `auth.user.role`,
`auth.user.reset-link`, `auth.user.link-revoked`, `auth.user.removed`, `auth.password.reset` and `auth.twostep.reset`.
A person with two-step sign-in on has a **Two-step** tag by their name.

## Related

- [Configuration](configuration.md)
- [App settings](app-settings.md)
- [Tools for AI agents and the HTTP API](api.md)
- [Security](../concepts/security.md)
