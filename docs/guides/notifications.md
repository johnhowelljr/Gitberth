# Notifications

Gitberth can tell you when something goes wrong, without you having to open it: a deploy that failed, an app that crashed or ran out of memory, a health check that started failing, a token about to expire, Docker's disk getting full. It sends a short message with a link to the deploy log or the app's logs, by email, to a Discord or Slack channel, to a Telegram chat, to your phone through [ntfy](https://ntfy.sh), [Gotify](https://gotify.net) or [Pushover](https://pushover.net), or to any URL that takes a JSON POST (Home Assistant, n8n, a script of your own).

Nothing is sent until you add somewhere to send it. Sending never holds up a deploy, and a deploy never fails because a message couldn't be sent.

## Add a destination

1. Open **Settings** and go to **Notifications**.
2. Click **Add a destination** and, under **Send to**, pick what kind: **Email**, **Discord**, **Slack**, **ntfy**,
   **Webhook**, **Telegram**, **Gotify** or **Pushover**.
3. Fill in its fields (below), and give it a **Name** if you like: the list calls it that.
4. Click **Add and send a test**. Gitberth saves it and sends a test right away. The message at the bottom right says whether the test went, and the destination's row keeps saying how its last message went.

![The Add a destination dialog for a Discord channel: its name, its webhook URL, and Add and send a test](../images/notification-dialog.webp)

You can add up to 10 destinations. Every message goes to all of them.

| Kind | What it needs |
|---|---|
| **Discord** | The channel's webhook URL: in Discord, the channel's settings › **Integrations** › **Webhooks** › **New Webhook** › **Copy Webhook URL**. A message is an embed with a colored edge (red for a failure, amber for a warning, green when something's fine again), and never pings anyone. |
| **Slack** | An incoming webhook URL: a Slack app with **Incoming Webhooks** turned on, and its webhook URL for the channel. |
| **ntfy** | The topic's URL, like `https://ntfy.sh/your-topic`, or your own ntfy server's (plain `http://` is fine on your LAN). Pick a topic nobody can guess: anyone who knows it can read it. For a topic that needs signing in, add an **Access token** from your ntfy server (`tk_…`). Failures come as high priority, with a tap that opens the link. |
| **Webhook** | Any URL that takes a POST. Optionally a **Bearer token**, sent as `Authorization: Bearer …`. See [What a webhook gets](#what-a-webhook-gets). |
| **Telegram** | A bot's **Bot token** and the **Chat ID** it writes to. In Telegram, talk to [@BotFather](https://t.me/BotFather): `/newbot` gives the bot and its token. Send the bot a message (or add it to a group or channel) first; a chat's ID is a number, a group's starts with `-`, and a public channel's `@name` works too. A message has the title in bold and a link to Gitberth, without a preview. |
| **Gotify** | Your Gotify server's **Server address** (plain `http://` is fine on your LAN) and an **Application token**: on Gotify's **Apps** page, **Create Application**, then copy its token. The priority follows how bad it is: 8 for a failure (it pops up on the phone), 6 for a warning, 4 for news, 2 (quiet) when something's fine again. Tapping it opens the link. |
| **Pushover** | Your **User key** (at the top of your Pushover dashboard, or a delivery group's key) and an **API token**: make an application for Gitberth on Pushover's website. The priority follows how bad it is: high for a failure (it comes through quiet hours), normal for a warning or news, low (no sound) when something's fine again. The link comes with it. |
| **Email** | Your mail server (`smtp.gmail.com`, `smtp.fastmail.com`, …), its port (587 or 465), **STARTTLS**, **TLS** or **None**, the user name and password it signs in with (often your mail address and an app password), the address the mail comes **From**, and the addresses it goes **To**, separated by commas. |

> **Note**
> **STARTTLS** on port 587 is what every big provider has. **TLS** is for port 465, where the connection is encrypted before the server says anything; picking it changes 587 to 465 (and **STARTTLS** changes it back). For Gmail, use an [app password](https://myaccount.google.com/apppasswords).

A webhook URL is the key to a Discord or Slack channel, so Gitberth keeps every destination encrypted, and never shows a saved URL, token, key or password again: the list shows only where it goes (`https://discord.com/…`, `ntfy.sh/yo••••`, `chat -1001234567890`, `user uQ••••`). To change one, click **Edit**; a secret field left empty keeps the saved one. A saved token is kept only while the address stays the same: give the token again with a new address. **Remove** asks first.

## What you're told about

Under **Tell me when**:

| Switch | What sends a message | Default |
|---|---|---|
| **A deploy fails** | A build that failed, a new version that didn't pass its checks (the previous version keeps running, and the message says so), a [rolling release](rolling-releases.md) rolled back (by hand or by itself, with both versions' numbers), and a [scheduled restart](scheduled-jobs-and-restarts.md) that didn't work. Not a deploy you cancelled, not one Gitberth's own restart cut short (that's tried again by itself, and the retry's outcome is told), and not one Gitberth made to bring an app back: **Gitberth brings an app back** tells those. | On |
| **A deploy succeeds** | Deploys that build a commit: a push, **Deploy**, a promote, a rollback. Not restarts, settings changes or starts, which would say the same thing again and again, and not a [skipped commit](deploys-and-rollbacks.md#skip-commits-that-dont-need-a-deploy), which changed nothing. | Off |
| **An app crashes** | Its process exits with an error, or it runs out of memory. A stop you or Gitberth asked for isn't a crash, and neither is a process ended by SIGTERM (a host shutting down, say). | On |
| **A health check fails** | Docker marks the app unhealthy: its [health check](health-and-monitoring.md) failed several times in a row. And a second message once it passes again. | On |
| **An app goes down** | Its [uptime check](uptime-and-status-page.md) from outside failed twice in a row: its domain or LAN address doesn't answer, answers with a server error, shows the down page, or has a certificate problem. And a second message once it's back up, saying how long it was down. | On |
| **Gitberth brings an app back** | An app that's meant to run stopped by itself, and Gitberth [started it again](health-and-monitoring.md#when-an-app-stops-by-itself): it crashed and its restart policy doesn't start it, it stopped when Docker or the host restarted, or its container was gone. One message once it runs again (apps brought back together after a Docker restart share one), one if Gitberth stops trying after 4 tries, and one if its try every 6 hours after that brings it back. An app you stopped is never started again. | On |
| **A certificate is about to expire** | The certificate of a domain Gitberth checks expires within 14 days, and again within 3 days. | On |
| **A token is about to expire or is refused** | A token Gitberth uses: GitHub's, GitLab's or Cloudflare's, a registry sign-in, or an API token in use. Told 3 weeks, a week and a day before it expires (an API token a week and a day before), once it has, and as soon as its service refuses it; a refusal that comes back within a day is shown, not told again. A registry never says when a sign-in expires, so only its refusal is told. See [Tokens and sign-ins](troubleshooting.md#tokens-and-sign-ins). | On |
| **Docker's disk gets full** | Free space on the disk Docker keeps images, build cache and volumes on drops under the warning line (not again within a day), and again when it's so low that Gitberth stops pulling images, each time after Gitberth [cleared what it could](troubleshooting.md#dockers-disk-is-filling-up) by itself. And a last message once there's room again. | On |
| **An automatic backup fails** | A scheduled [automatic backup](automatic-backups.md), or **Back up now**, didn't reach its destination: told once, again when the reason changes or a day later while it keeps failing, and once more when a backup works again. | On |
| **A new version is out** | A new version of Gitberth ([Updating Gitberth](updating-gitberth.md#update-from-gitberth)), unless **When a new version comes out** is **Do nothing**; or a newer image of an app set to **Tell me** ([Image updates](updates.md)). Once for each new version or image; an app left out isn't told about. And how an update of Gitberth itself ended: **Gitberth updated to 1.13.0**, or **The update of Gitberth to 1.13.0 failed** with why and the version it went back to. | On |
| **An app's CPU or memory stays high** | Its CPU or memory stayed above its [health alert's](health-and-monitoring.md#health-alerts) line for the alert's minutes (**website's CPU is high**), and once every reading of those minutes is back under it. | On |
| **Gitberth restarts an unhealthy app** | Docker said the app's health check kept failing and Gitberth [restarted it](health-and-monitoring.md#when-an-app-turns-unhealthy) (**website was unhealthy, so Gitberth restarted it**), and once more if it stops trying after 3 restarts in an hour. | On |
| **A scheduled command fails** | A run of one of an app's [scheduled commands](scheduled-jobs-and-restarts.md#scheduled-commands) ends with an error or runs past its time limit, each time. And a message once one passes again after failing. A skipped run isn't a failure. | On |
| **Sending logs fails** | A [destination of Settings › Logs](logs.md#send-logs-elsewhere) (Loki, a syslog server or a URL) hasn't taken the lines for 10 minutes. And a message once it works again, with how many lines couldn't wait meanwhile. | On |
| **Errors jump after a deploy** | In the 10 minutes after a deploy, the share of server errors (`5xx`) on the app's domains is at least 5%, and at least 3 times what it was in the hour before, with at least 50 requests and 5 errors among them (**website's errors jumped after its deploy**). Once per deploy, never for one whose errors didn't change; the app's page shows a banner with **Roll back**. Only apps whose domains Gitberth counts can raise it: see [The alert after a deploy](analytics.md#the-alert-after-a-deploy). | On |
| **Previews too** | Deploys of [previews](previews.md). Off, only production apps are told about. | Off |

Crashes of any container count, not only the apps Gitberth deploys. A crash while a deploy is still checking the new version isn't told on its own: the deploy's message says it.

### A crash loop

An app that crashes again and again sends one message, **website crashed**, saying whether it restarted itself or is stopped now. Gitberth then counts the crashes for 30 minutes, and if there were more sends one more message: **website keeps crashing: It crashed 14 more times in the last 30 minutes, and keeps restarting.** A failing health check is told once every 30 minutes at most, too.

### Leave an app out

Each app has a **Notifications** switch on its **Settings** tab, under **General**. Turned off, nothing is sent about that app: its deploys, crashes or health check. The sentence under **Tell me when** counts the apps left out.

## Links

Each message links to Gitberth: a deploy's message to its deploy log, a crash to the app's logs. The links use the address you last opened **Settings** at, so they work wherever that address does (usually your LAN). Open **Settings** once from another machine if a link shows an address only the host knows.

## What a webhook gets

A `POST` with `Content-Type: application/json`, the header `X-Gitberth-Event` and this body:

```json
{
  "event": "deploy.failed",
  "level": "critical",
  "title": "Deploy of website failed",
  "text": "Deploy #42 (New commit, commit 3f9c2ab) failed. npm ci exited with code 1",
  "url": "http://192.168.50.10:8080/apps/3/deployments/42",
  "app": "website",
  "appId": 3,
  "container": "gb-website",
  "preview": false,
  "deployment": 42,
  "commit": "3f9c2ab8d1e04c5a9b7f6e2d1c0b9a8f7e6d5c4b",
  "trigger": "Poll",
  "hook": null,
  "time": "2026-11-12T08:15:00Z"
}
```

`event` is one of `deploy.failed`, `deploy.succeeded`, `container.crashed`, `container.unhealthy`, `container.healthy`, `uptime.down`, `uptime.up`, `certificate.expiring`, `app.brought-back`, `app.gave-up` (Gitberth stopped bringing an app back), `token.expiring`, `token.refused`, `disk.low`, `disk.ok` (Docker's disk has room again), `backup.failed`, `backup.ok` (automatic backups work again), `update.available`, `gitberth.updated`, `gitberth.update-failed`, `resources.cpu-high`, `resources.memory-high`, `resources.ok` (both back under the line), `app.unhealthy-restarted`, `job.failed`, `job.ok` (a scheduled command passed again), `logs.destination-failed`, `logs.destination-ok` (sending logs works again), `deploy.errors-jumped` (an app's server errors jumped after a deploy) and `test`; `level` is `critical`, `warning`, `good` or `info`. The uptime events also carry `address`, what the check asked (`https://app.example.com/`). The token events carry `credential`, which token it is (`github`, `gitlab`, `cloudflare`, `registry:` and the registry's host, or `api-token:` and the token's name; never the token itself), and `expires`, when it expires or expired (`2026-12-01T00:00:00Z`), when that's known. Fields that don't apply are `null`: a crash has no `deployment`, an app Gitberth doesn't deploy has no `appId`, a message about Docker's disk or a token has no `app`, and `hook` names the [deploy hook](deploy-hooks.md) that started the deploy (its `trigger` is `Hook`).

## When a message doesn't arrive

The destination's row says how its last message went: **Sent 2 min ago** with the message, or **Failed 2 min ago** and why, like **Discord says the URL doesn't exist (404): the webhook was deleted, or the URL is wrong.** A service that's busy or down for a moment (a 5xx, a 429, no answer in time) gets one more try 30 seconds later. **Send a test** sends one straight away.

| What the row says | What to do |
|---|---|
| **… refused it (401)** or **(403)** | For Discord or Slack, the webhook was deleted: make a new one and paste its URL in **Edit**. For ntfy or a webhook, check the token. |
| **… says the URL doesn't exist (404)** | Paste the URL again; for Discord or Slack, the webhook was deleted. |
| **… couldn't be reached: its name isn't known (DNS)** | The host can't resolve the name: check the URL, and the host's DNS. |
| **Telegram refused the bot's token (401)** | Copy the token again from @BotFather (`/token`), and paste it in **Edit**. |
| **Telegram didn't take it (400): chat not found** | Check the chat's ID, and that the bot is in the chat: send it a message, or add it to the group or channel. |
| **Telegram refused it (403)** | The bot was blocked, or isn't in the group or channel any more. Send it `/start`, or add it again. |
| **Gotify refused the application's token (401)** | Copy the application's token again from Gotify's **Apps** page. |
| **Pushover didn't take it (400): …** | Pushover says what's wrong, like **user identifier is invalid**: check the user key and the API token. |
| **Pushover says this application has sent all its messages for the month (429)** | Pushover's monthly limit for the application is used up. It starts again next month. |
| **The mail server refused the sign-in or the connection** | Check the user name and password (an app password for Gmail), and that the security matches the port: **STARTTLS** on 587, **TLS** on 465. |
| **TLS didn't start on port …** | **TLS** is picked but the server waits for **STARTTLS** on that port: pick **STARTTLS** (port 587), or the port the provider gives for TLS (465). |
| **The mail server … couldn't be reached on port 587** | The host can't reach the mail server: some networks block outgoing mail ports. |

How each delivery went is kept until Gitberth restarts.

## Related

- [Gitberth settings](../reference/gitberth-settings.md#notifications)
- [App settings](../reference/app-settings.md)
- [Health and monitoring](health-and-monitoring.md)
- [Deploys and rollbacks](deploys-and-rollbacks.md)
