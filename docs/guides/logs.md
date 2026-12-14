# App logs

Gitberth keeps what every container writes, stdout and stderr, as it writes it. It keeps it by app, so an app's log goes on through its deploys, restarts and recreates: you can still read what the version before wrote after the new one took over, or why it crashed last night. You can search it, download it, and send a copy to Grafana Loki, a syslog server or any URL.

It works for every app, whatever it came from: a Git repository, an uploaded folder, a Compose file, an image from a registry, a local image, one made by hand, or a container Gitberth found already running. Previews are apps of their own, with their own logs. Only Gitberth's own short-lived helpers (a port scan, a backup's copy) are left out.

An app Gitberth deployed to a [Proxmox server](proxmox-servers.md) has its logs too: Gitberth's agent in its container keeps
its output, and Gitberth reads it from there, through its deploys like any app's. A container on a server that Gitberth
didn't deploy has no logs in Gitberth: Proxmox's own console shows its output.

## Live and History

An app's **Logs** tab has two views:

- **Live** is Docker's own log of the container, as it comes: its last lines, then each new one. It's the current container's only, so a deploy or a recreate starts it over.
- **History** is what Gitberth kept: every version's lines, oldest at the top, newest at the bottom. It shows the last day at first.

A Compose app's services each have a log of their own: pick the service above the log.

## Find a line

Above the History:

- **Last hour**, **Last day**, **7 days** or **Custom**: the time range. A custom range is in Gitberth's time zone (set with `TZ`), the one the lines' times are shown in.
- **Search**: lines that have every word you type, in any order. Put a phrase in quotes to find it as written, like `"connection refused"`. A word ending in `*` matches any word it starts: `conn*` finds `connect`, `connection` and `connected`. Case doesn't count, and punctuation only separates words, so `user_id` finds `user id` too. The words found are marked.
- **Both**, **stdout** or **stderr**: which stream. Lines from stderr have a red edge either way.

The History shows the newest 500 matching lines. **Load older lines** adds the 500 before them, up to 5,000 on the page. It reads only what it shows, so it's quick however much is kept.

## Where each version starts

The History marks, with a blue rule across the log:

- each new container: **Deploy #42 started this version: commit 3f9c2ab, from a push.** for an app Gitberth deploys, or **A new container started, from nginx:1.27.** for one it runs from an image;
- **The container started again.** when the same container stopped and started (a crash and a restart, say).

An amber rule marks lines that weren't kept: **Gitberth skipped 12,345 lines here: web wrote more than 1,000 lines a second.** (or **256 KB a second**; see [What's kept](#whats-kept)), and **Gitberth keeps this container's output from here on: the hour before it first saw it.** for a container that ran before Gitberth kept logs.

## What's kept

- Each line as Docker stamped it, and whether it came from stdout or stderr. A line longer than 16 KB is cut there.
- At most 1,000 lines, and 256 KB, a second of one container. Past either, the rest of that second is counted and skipped, with a marker that says how many. So an app stuck in a loop, or a flood of long requests to a public site that logs each one, can't slow Gitberth down or fill the disk.
- A container Gitberth starts following goes back to its own start, an hour at most. When Gitberth itself restarts or updates, it reads on from the last line it kept, so nothing is missed in between.
- A container whose log driver Docker can't read back (`--log-driver none`, say) has nothing kept; Gitberth's own log says so once.

## How long and how much

In **Settings › Logs**:

| Setting | What it does | Default |
|---|---|---|
| **Keep logs for** | Lines older than this go, oldest first. | 14 days |
| **At most** | The most room the logs may take. Past it, the oldest lines go until they take about 85% of it. | 2 GB |

The logs are trimmed every 10 minutes, as soon as you click **Save**, and each time new lines come to 5% of **At most**, so a burst never takes much more room than you allow. **Kept now** says what they take, from which time on, and how many containers Gitberth follows.

The logs are in `logs.db`, in Gitberth's data folder, on Docker's disk. **Settings › Disk** shows what they take there. While Docker's disk is getting low, Gitberth trims them every 2 minutes, to three quarters of **At most**, and to half of it when the disk is almost full.

## Download

**Download** gives every line of the History's range, search and stream as a text file, oldest first: each line with its time (in UTC), its stream (`stdout`, `stderr`, or `gitberth` for a marker) and its text. It isn't limited to what the page shows.

## Send logs elsewhere

Under **Settings › Logs › Send logs to**, add up to 10 destinations. Each new line goes to every destination that covers its app, in batches about once a second. Lines kept before a destination was added aren't sent.

1. Click **Add a destination** and pick **Loki**, **Syslog** or **HTTP**.
2. Fill in its fields (below), choose **Every app** or **Chosen apps**, and give it a **Name** if you like.
3. Click **Add and send a test**. Gitberth saves it and sends it a test line, from an app called `gitberth`. **Test** sends another.

Passwords and tokens are kept encrypted and never shown again; a field left empty keeps the saved one. A saved one only goes to the URL it was saved for: change the URL, and enter it again.

### Loki

The **Push URL** of Grafana Loki, like `http://loki:3100/loki/api/v1/push` (give only the server and Gitberth adds the path). Each line goes with three labels: `app` (the app's name, or the container's for one Gitberth didn't make), `container` and `stream` (`stdout` or `stderr`). In Grafana, `{app="website"}` shows an app's lines.

**Sign-in**: **None** for a Loki of your own on your network; **User and password** for Grafana Cloud (the user is your Loki's number, the password an access token with the `logs:write` scope); **Token** for a Loki behind a proxy that asks for a bearer token.

### Syslog

A syslog server, by its **Server** name or address and its **Port**, over:

- **UDP**: one datagram per line (port 514), up to 8 KB. Nothing confirms it arrived.
- **TCP**: one connection kept open, each message after its length (RFC 6587, port 514).
- **TLS**: TCP, encrypted (RFC 5425, port 6514). The server's certificate must be one this host trusts.

Each line is an RFC 5424 message: facility `daemon`, severity `info` for stdout and `err` for stderr (as Docker's own syslog driver sends them), the Docker host's name, the app as APP-NAME, the container as PROCID and the stream as MSGID:

```
<30>1 2026-11-28T21:31:00.123456Z docker website gb-website stdout - GET / 200
```

### Any URL

Gitberth POSTs each batch to the **URL** as a JSON array, with an optional **Bearer token** as `Authorization: Bearer …`:

```json
[
  { "time": "2026-11-28T21:31:00.1234567Z", "app": "website", "container": "gb-website", "stream": "stdout", "line": "GET / 200" }
]
```

Any answer from 200 to 299 counts as taken. Gitberth follows no redirect.

### Which apps

**Every app** sends every container's lines, apps you add later included, but not Gitberth's own: its lines may one day carry something that shouldn't leave this host, so they stay in Gitberth's **Logs**. To send them too, choose **Chosen apps** and tick Gitberth. **Chosen apps** sends only the apps you tick. A Compose app's services and an app's own Redis go with the app. A preview is an app of its own: tick it to send its lines.

## When a destination fails

Each destination's row says how it's doing: **Sent 12,345 lines, the last 2 s ago**, or **Failing for 3 min** and why, like **Loki refused the sign-in (401): check the user name and password.** While a destination doesn't answer:

- its newest 20,000 lines wait in its own queue, in 32 MB at most; older ones go and are counted (**… dropped since Gitberth started**);
- Gitberth tries again after 1 second, then 2, 4 and so on, at most a minute apart;
- after 10 minutes it tells you, if **Sending logs fails** is on in [Settings › Notifications](notifications.md), and tells you again once the destination works, with how many lines couldn't wait.

A destination that answers but refuses a batch for what's in it (a 400, say) gets the next batch; that one is counted as dropped. Sending never holds up keeping the logs, or anything else Gitberth does.

| What the row says | What to do |
|---|---|
| **… refused the sign-in (401)** or **(403)** | Check the user name and password, or the token, in **Edit**. |
| **… says the URL doesn't exist (404)** | Check the URL: Loki's ends in `/loki/api/v1/push`. |
| **… couldn't be reached: nothing answers there.** | The server is down, or listens on another port. |
| **… its TLS certificate isn't trusted.** | The syslog server's certificate isn't one this host trusts: use a certificate from a known authority, or TCP on your LAN. |

## Logs in backups

A backup leaves the logs out unless you tick **App logs**, under **Gitberth's data**, in [Save a backup](backups-and-restore.md) or in the list of an [automatic backup](automatic-backups.md). Restored with the whole backup, they replace this Gitberth's logs. A restore of picked apps leaves the logs here as they are.

## Related

- [Manage apps](manage-apps.md)
- [Health and monitoring](health-and-monitoring.md)
- [Notifications](notifications.md)
- [Gitberth settings](../reference/gitberth-settings.md#logs)
