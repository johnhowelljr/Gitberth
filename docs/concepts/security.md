# Security

Gitberth drives the Docker engine on the host, so whoever may give an app access to the host (an Owner or an Admin) can do anything Docker can on that machine, and take over Gitberth with it. Developers and Viewers can't: see [Access to the host](../guides/users.md#access-to-the-host). This page describes how sign-in works, how Gitberth stores the secrets you give it, what access it has to the host, and what to do before you put its page on a domain.

## Sign-in and the lockout

![The sign-in page](../images/login.webp)

- **Users and roles.** Each person signs in with a user name and password of their own, and has a role: **Owner**, **Admin**, **Developer** or **Viewer** (see [Users and roles](../guides/users.md)). One place in Gitberth decides what each role may do, and every page, button, endpoint, agent tool and API token asks it; a refusal says why in plain words. Access to the host (a host folder such as Docker's socket, privileged mode, devices and the like) is an Owner's and an Admin's to give, and so is what runs in an app that has it; restoring a whole backup, which brings back its people and tokens, is an Owner's alone. An Admin can therefore take over the host and Gitberth: give Admin only to people you'd trust with the server. New people come in through a one-time invitation link (32 random bytes, valid 24 hours, kept as its SHA-256 only).
- **The first user** is an Owner called `admin`. Its password comes from `GITBERTH_ADMIN_PASSWORD` in `.env`, read on the first start only. If it's empty, Gitberth makes a 20-character password and writes it to `/data/initial-admin-password`, a file only its owner reads (`docker exec gitberth cat /data/initial-admin-password`), never to its log, which an API token with Read access can read. The file goes once that password is changed. A Gitberth from before users keeps its admin as this Owner, with the same password, signed in.
- **Changing a password.** On **Your account**, with the current password, and a new one of at least 10 characters. It signs every other browser of that person out, and nobody else's (see Sessions below). A forgotten one: a reset link from an Owner or Admin, or `--reset-password [user]` in Gitberth's container (with `--two-step-off`, their two-step sign-in goes too). A reset link never stands in for two-step sign-in: the code is still asked after it. An invitation or reset link counts only while the person who made it may still make it (still here, still managing people, and managing Owners for an Owner's link): removing someone or changing their role takes back the links they made and those for them.
- **How it's stored.** As a salted PBKDF2-SHA256 hash, with 210,000 iterations, in Gitberth's database. The password itself isn't kept.
- **Two-step sign-in.** A person can add a code from an authenticator app (TOTP, RFC 6238: six digits, 30 seconds) after their password, and an Owner can require it of everyone ([Two-step sign-in](../guides/users.md#two-step-sign-in)). The app's key is kept encrypted like the other secrets below; its QR code is drawn by Gitberth. A code is taken once, one step either side of now; wrong codes count toward the lockout. Ten recovery codes, shown once, are kept as SHA-256 hashes and each works once. Until the second step is done, a sign-in is only a random token in an HTTP-only cookie of its own, kept in memory for ten minutes, which opens no page.
- **Passkeys** ([Passkeys](../guides/users.md#passkeys)) are checked by .NET's own WebAuthn code: the challenge, Gitberth's origin and host, the signature against the passkey's public key, and the device's counter; the device must confirm its user (fingerprint, face or PIN). Gitberth keeps the public keys only. Browsers offer them on https or localhost only.
- **Google and GitHub** ([Sign in with Google or GitHub](../guides/users.md#sign-in-with-google-or-github)) use the authorization code flow with PKCE and a random state that must come back in the same browser (an HTTP-only cookie), once, within ten minutes; Google's ID token must be Google's, for this client, unexpired and carry the flow's nonce. Accounts are matched by the provider's own ID, which a person links while signed in: a link starts only with a one-time ticket from their account page's live connection (which needs the sign-in's key) and comes back only to that same sign-in, so a copy of the cookie links nothing; a password reset (a reset link, or the command line's) takes the person's linked accounts and passkeys with the old password. A sign-in never makes a user, and an email address links nothing. The client secrets are kept encrypted.
- **Sessions.** Signing in sets an HTTP-only cookie, `gitberth.auth`, that lasts 14 days from your last visit. **Sign out** is in the account menu (**A**) at the top right. A sign-in counts only from the address it was made from (for IPv6, its /64): a browser sends Gitberth's cookie to every port of Gitberth's host, so an app you open from Gitberth gets it too, and from anywhere else it's refused. When your computer's address changes, you sign in again. Each sign-in also has a key of its own, kept in your browser's storage for Gitberth's address, which the browser never gives an app on another port: Gitberth's pages, the upload of a backup file and the audit log's and app logs' downloads work only with it, so a copy of the cookie alone opens nothing, even through something on your own machine that forwards to Gitberth (Docker Desktop, WSL's port forwarding, a local proxy), where an app's copy comes from your browser's own address. A browser that keeps no site data for Gitberth's address can't sign in, and the sign-in page says so. A guest pass's sign-in isn't tied to an address and has no key: its cookie belongs to the pass's own address, which only Gitberth answers. Each sign-in is tied to its person's password as it was when it was made, so changing the password signs every other browser of theirs out: on its next request, and within a minute for a page that's left open. The browser you changed it in stays signed in, and says **Password changed. Every other browser of yours is signed out.** Removing someone ends their sign-ins the same way.
- **The lockout.** After 5 failed sign-ins for one user name within 15 minutes from the same address (an IPv6 address counts with the rest of its /64), or 20 for any names, that user name from there (or the whole address) gets **Too many failed attempts. Try again in a few minutes.** until 15 minutes after the first failure, even with the right password. Each try is counted before its password or code is checked, and a sign-in's codes are checked one at a time, so tries sent all at once get no more than tries sent one after another. The count is kept in memory, so restarting Gitberth clears it. Gitberth counts by the address a request reaches it from: through Cloudflare Tunnel, every visitor arrives from cloudflared's side, so they share one count.

Gitberth serves its page over plain HTTP on port 8080. Through a domain, Cloudflare serves it over HTTPS.

If you lose a password, see [A forgotten password](../guides/users.md#a-forgotten-password).

## How secrets are stored

Gitberth encrypts these at rest in its database, with ASP.NET Core Data Protection:

- the GitHub and GitLab tokens, the Forgejo, Gitea and Bitbucket tokens, Git servers' passwords and SSH keys, the Cloudflare API token, and the webhook secrets;
- registry passwords and tokens;
- notification destinations: webhook URLs, tokens and keys (a Telegram bot's, a Gotify application's, Pushover's) and the
  mail password;
- every environment variable value set in Gitberth, secret or not, the [shared variables](../guides/environment-variables.md#shared-variables)
  included, and what Gitberth last put into each app's container from them;
- the copy it keeps of each repo's variables on its host (GitHub's, GitLab's CI/CD variables, Forgejo's, Gitea's or
  Bitbucket's), used when they can't be read during a deploy;
- deploy hooks' tokens, the passwords of apps' [databases](../guides/databases.md), and the Compose file of a Compose app
  Gitberth keeps;
- the saved settings of apps from images, which Gitberth uses to create a missing container again;
- the secrets of Proxmox servers' API tokens (**Settings › Engines**), and the key of each app's agent on a server;
- each person's two-step sign-in key, and the client secrets for signing in with Google and GitHub (**Settings › Sign-in**).

API tokens aren't stored at all: only their SHA-256. The [audit log](../guides/audit-log.md) never holds a secret value,
only its name.

The keys are in `/data/keys`, in the same volume as the database. Anyone with a copy of the volume can read the secrets, so keep copies of it private. A backup from **Settings › Save and restore** carries the keys too, but the whole file is encrypted with a passphrase Gitberth never keeps (see [Back up and restore](../guides/backups-and-restore.md#the-file-is-compressed-and-encrypted)). Keep the keys with the database: without them, Gitberth can't read the secrets, and tokens, passwords and variable values have to be entered again. **Settings › Registries** marks a sign-in whose password it can't read with **needs its password again: enter it below**.

**Where secrets go:**

- **On screen and in logs**, values are masked (`••••`) when they're marked **Secret**, when their name looks secret (like `DATABASE_PASSWORD` or `TUNNEL_TOKEN`), or when they're a URL with a password in it. The same goes for secret-looking options in a command, like `--token`. Build logs mask the app's secret values too, and so does a deploy's error.
- **To a container**, environment values are passed in the process environment, never on `docker`'s command line. Once a container runs, its environment is part of its settings in Docker, as with any container: anyone who can use Docker on the host can read it with `docker inspect`.
- **To a build**, secret values go in as BuildKit secrets in a Dockerfile Gitberth writes, so they're never written into the image's history. In a [Railpack build](../reference/railpack.md#build-time-variables-and-secrets), every build-time value goes in as a BuildKit secret, and every build step gets all of them as environment variables, your dependencies' install scripts included. Railpack's planning never sees a secret value. A `RAILPACK_` variable can't be secret, since Railpack writes it into the plan and the image: Gitberth doesn't save one that's marked secret or holds a password, and one that's secret anyway (a GitLab variable masked there) isn't passed to Railpack at all. Name the secret as `$NAME` in the setting instead, from a variable of its own.
- **To git**, the GitHub token goes through git's configuration in the environment, never into `.git/config`, the remote URL or the process arguments.
- **To Docker**, a registry sign-in is passed with each pull or check that needs it. It's never logged.
- **To a registry**, when **New app** reads an image that isn't on the host yet, Gitberth sends the registry's saved sign-in itself, over HTTPS only.

A repo's GitHub Actions variables aren't secret: anyone who can see the repo can read them. Forgejo's, Gitea's and Bitbucket's repository variables aren't either. Their secrets (Forgejo's and Gitea's Actions secrets, Bitbucket's secured variables) can't be read by Gitberth, so no app gets them. Use **Secret** variables in Gitberth for passwords and keys (see [Environment variables](../guides/environment-variables.md)).

A preview of a pull request from a fork runs someone else's code, which can read every variable it gets. So it gets none of the app's secrets unless the app's **Forks' previews get secrets** is on (see [Forks and secrets](../guides/previews.md#forks-and-secrets)), and no copy of production's database either: its own database starts empty. Its build runs Docker's official Dockerfile frontend and fetches nothing from the host's network: a Dockerfile it builds that `ADD`s a URL, or a source with a variable in it, stops the deploy, read as it's built, and a command or folder from the repo's files never becomes a line of its own in the Dockerfile Gitberth makes (see [Previews](../guides/previews.md)).

## The Docker socket

Gitberth mounts the host's Docker socket, `/var/run/docker.sock`, and runs as root in its container. Access to that socket is root-equivalent on the host: whoever controls Gitberth controls Docker, and through it the machine. The same goes for rootful Podman's socket, mounted there in its place.

- **Builds** of your repos run with the host's network, so a build step can reach the containers on the `gitberth` network by name, and anything else the host can reach.
- **Helper containers** that read the host's network run Gitberth's own image, read-only, with no capabilities, 32 MiB of memory and no log.
- **The stats helper** shares the host's process and cgroup namespaces, so it can read every container's counters from `/sys/fs/cgroup` (read-only) and its traffic from `/proc/<pid>/net/dev`, for the [Health page](../guides/health-and-monitoring.md#where-the-readings-come-from). It runs Gitberth's own image as nobody, read-only, with no network, no capabilities, no SELinux label (the files it reads are other containers'), 32 MiB of memory and no log, and prints only numbers, to Gitberth.
- **Railpack's planning** runs in a throwaway container of Gitberth's own image, with no Docker socket, none of Gitberth's data, a read-only file system and no capabilities, on Gitberth's network. A repo's `railpack.json`, `mise.toml` and `.tool-versions` are read there by Railpack, never inside Gitberth's own container.
- **Railpack's builds** run in gitberth-buildkit, a privileged BuildKit container on the `gitberth` network. It opens no port, so no other container can reach BuildKit: Gitberth talks to it through `docker exec`. Its build steps reach the containers on the `gitberth` network by name, and the internet. See [Railpack builds](../reference/railpack.md#which-builder-runs-it).
- **Gitberth's own container** can't be stopped, removed or recreated from its page.

## Where Gitberth connects

- `github.com` with git, and `api.github.com`, for repos, the token and repo variables, statuses, comments and webhooks.
- The GitLab in **Settings › GitLab** (gitlab.com unless you changed it), with git and its API, for the same.
- The Forgejo and Gitea instances in **Settings › Git hosts**, and `bitbucket.org` and `api.bitbucket.org`, with git and their
  APIs, for the same (and, with git, a Bitbucket fork whose pull request gets a preview). Any other Git server your apps
  use, with git only.
- Image registries, through the Docker engine, for pulls and update checks, and directly, when **New app** reads an image's ports, volumes and health check before it's pulled.
- Docker Hub, anonymously, for **New app**'s image search and the tag picker: `hub.docker.com` (the search, and a public image's tags) and `index.docker.io` (its basic search, when the full one doesn't answer). No sign-in is ever sent there.
- A registry's own tag list, for the tag picker (**New app**, and **Choose tag…** on an app's **Settings** tab): anonymously, or with the sign-in saved for that registry, sent only to that registry and to the sign-in service its answer names, over HTTPS. Tag lists, searches and their answers are kept in memory for a few minutes, never on disk.
- `api.cloudflare.com`, only while domains are on.
- The Proxmox VE servers in **Settings › Engines**, at their API (port 8006 unless you gave another), over HTTPS that
  trusts only the certificate you confirmed, with their API tokens. And Gitberth's agent in each app container it
  deployed there, on port 7781 at the container's own LAN address, with the app's key (see
  [below](#proxmox-servers-and-gitberths-agent)).
- For a [Railpack build](../reference/railpack.md): mise's version list while Railpack plans, for the versions of the
  tools the app needs, and `ghcr.io` for Railpack's own images.
- The [notification](../guides/notifications.md) destinations you add: a mail server, Discord, Slack, ntfy, your webhook,
  `api.telegram.org` (a bot's token is in the path of its URL, which Gitberth never logs or shows), your Gotify server, or
  `api.pushover.net` (its token and key in the body).
- Your apps, for their health URLs, scheduled jobs and [uptime checks](../guides/uptime-and-status-page.md) (through their
  domains, as a visitor would).

## Proxmox servers and Gitberth's agent

A Proxmox server in **Settings › Engines** is reached with an API token: its secret is kept encrypted, never shown
again, never written to the audit log, and only ever sent to the address it was saved for, so a server whose address is
changed needs it given again. Before the token is sent at all, you confirm the fingerprint of the certificate the server
shows, and Gitberth pins it: from then on it trusts no other certificate at that address, whoever signed it. What the
token needs permission for is in [Make an API token](../guides/proxmox-servers.md#make-an-api-token).

What Gitberth does there is bounded (see [What Gitberth touches on a server](../guides/proxmox-servers.md#what-gitberth-touches-on-a-server)):

- It starts, stops or restarts a container it didn't make only when you click, and changes nothing else of it.
- It changes only its own containers: in the server's **Container numbers**, with this Gitberth's install ID and the
  app's ID in their notes, read again right before each change. Their containers are unprivileged.
- It ships and deletes only the app's own templates, and the daily disk clean-up deletes only this Gitberth's own that no
  app of it keeps any more (by the install ID in their names): never another Gitberth's, nor any other template there.

Each app container Gitberth deploys there runs [Gitberth's agent](engines.md#gitberths-agent) as its first process. It
answers on port 7781 at the container's LAN address, to calls with the app's own key (32 random bytes, kept encrypted
here); anything else gets 401. Two things to know:

- **Its API is plain HTTP.** The key, and what Gitberth reads and sends through it (logs, a terminal, files), cross your
  LAN unencrypted between this host and the container.
- **The key is in the container's configuration on the server**, with the app's variables, as Proxmox keeps a container's
  environment. Whoever can read that container's configuration in Proxmox can read them. The agent wipes the key from its
  own environment as it starts, and neither the app nor a command run through it gets it.
- **Its config files and release command are in its image on the server.** Each deploy ships them in the image it adds
  to the server's template storage, a secret config file too: whoever can read that storage, or the container's own disk,
  can read them. On this host, the copy made for that image's build goes as soon as it's built, and the image once it's
  shipped, but where Docker's BuildKit builds it, its build cache keeps the files until that's cleared or cleaned up.
  Gitberth's data folder never has them ([Config files](../guides/proxmox-servers.md#config-files) says exactly where).

## Putting a domain in front of Gitberth

Gitberth's own page is an app like any other, so you can give it a domain on its **Network** tab. With a domain, a single password is all that stands between the internet and Docker on your host. Put Cloudflare Access in front of the domain before you add it:

1. In Cloudflare's Zero Trust dashboard, create an Access application for the hostname you'll use, like `gitberth.example.com`, with a policy that lets in only you.
2. Add the domain on Gitberth's **Network** tab (see [Domains](../guides/domains.md)).
3. Open the hostname in a private browser window, and check that Cloudflare asks you to sign in before Gitberth's sign-in page shows.

Gitberth keeps a route's settings when it rewrites the route, Cloudflare Access included. With [protection](../guides/domains.md#protect-a-domain) set up, you can instead turn on **Protected** next to the domain and let Gitberth make the Access application.

## One edge for every app's rules

The apps whose `vercel.json` has routing rules share one nginx, Gitberth's edge, and so do the www redirects. One app's rules can't change what another app's visitors get. nginx makes a variable of every named group in a regular expression, so Gitberth gives each group a name only that rule uses, and skips a pattern whose groups it can't rename. Each match may take at most 100,000 steps, so no single pattern can hold up the edge. See [Routing rules from vercel.json](../guides/deploy-from-github.md#routing-rules-from-verceljson).

Every app's domains go through the edge, so no one app or visitor may take all of it: each domain has up to 2,048 requests at once, each visitor up to 512 over every domain, the edge waits 2 minutes for an app that sends nothing (an hour for a WebSocket or an event stream), and its workers take 16,384 connections each (see [Every domain goes through Gitberth's edge](../guides/networking.md#every-domain-goes-through-gitberths-edge)). Its log never holds a visitor's address, only its network, and a backup never holds the day's key for the visitors' hashes (see [What's kept](../guides/analytics.md#whats-kept)). Gitberth's KV stand-in and image front take 128 and 256 connections from one container at once, and let a connection that sends nothing go after 10 seconds.

## Webhooks from Git hosts

With [instant deploys](../guides/github-integration.md#instant-deploys) on, these addresses are open to the internet without a sign-in: `https://<the host name you chose>/hooks/github`, `/hooks/gitlab`, `/hooks/gitea/<id>`, `/hooks/bitbucket` and `/hooks/git/<id>/<key>`, and nothing else on that host name but deploy hooks' (below). GitHub's only accepts deliveries signed with the secret Gitberth made; Forgejo's, Gitea's and Bitbucket's only those signed with the secret of the repository they name, which Gitberth made for that repository's webhook alone, from a key no webhook ever carried (HMAC-SHA256, compared in fixed time); GitLab's only those that carry its own secret token; a [Git server's](../guides/git-hosts.md#a-git-servers-own-webhook) only a URL that carries its key (both compared in fixed time). Each refuses bodies over 1 MB (a Git server's over 16 KB), answers a sender that keeps getting it wrong with `429` for 10 minutes, and never deploys anything by itself: it only makes Gitberth check the repo now, as it would anyway within 30 seconds.

## The status page and the down page

The [status page](../guides/uptime-and-status-page.md#the-status-page) is off until you turn it on. Then it answers on
your network at `/status` without a sign-in, and on the internet only at the host name you give it. The down page answers
only for a domain whose app can't be served. Neither ever shows an address, a container's name or an error's text.

## Deploy hooks

A [deploy hook](../guides/deploy-hooks.md)'s URL, `/hooks/deploy/<token>`, does deploy, with no sign-in: its token is all that guards it, so keep it as you would a password. The token is 32 random bytes; Gitberth keeps it encrypted, and finds a call's hook by the token's SHA-256. An unknown token gets `404`, and after 10 of them in 10 minutes from one address, that address gets `429`. The URLs answer on your network, and from the internet only on the host name above. A hook whose URL got out is deleted in a click; a new one gets a new URL.

## API tokens

[AI agents and scripts](../guides/ai-agents.md) use API tokens instead of signing in, on `/mcp` and `/api` only: a token
never works on any other page, and the sign-in cookie never works there. A token is `gbt_` and 32 random bytes; Gitberth
keeps only its SHA-256 (compared in fixed time) and its first characters, so it's shown once. Each has an access level
(Read, Operate or Admin), may expire, and is revoked in a click. Each belongs to the person who made it and never does
more than they may: its access and their role are both asked (a Developer's Admin token changes no Gitberth settings and gives
no app access to the host, a Viewer's reads only), their role as it is now, and their tokens go when they're removed. Whatever a token changes is in
the audit log as the token and its person, such as `ci (dana)`. Requests from a browser page (with an `Origin` header) are
refused, against DNS rebinding; after 10 bad tokens in 15 minutes from one address, its bad ones get `429`. `/mcp` and
`/api` are on Gitberth's own address only, never on the tunnel's host names. Everything a token changes is in the audit
log under its name, and a tool it isn't allowed is refused and recorded (at most once a minute per token and tool, with a
count of the refusals in between).

**An Owner's or Admin's Admin token is full control of this host, like signing in.** It can create apps, and an app's
container can be given the Docker socket or the host's files, which reach everything on the host; treat it like their
password. A Developer's Admin token can't give any of that, nor reach into an app that has it. No tool manages tokens or people, changes a password or stops the audit log recording changes made
outside Gitberth, but
that's a promise about the tools: only for Read and Operate tokens is it the whole story.

## The terminal and the Files tab

An app's [terminal and files](../guides/terminal-and-files.md) are for a signed-in person only, from Gitberth's own pages.
The terminal's WebSocket needs a one-time ticket the page gets from Gitberth a moment before (32 random bytes, good once,
for 30 seconds, for that person), and its `Origin` must be Gitberth's own address; a download or an upload needs a ticket
of its own just the same. Opening and closing a terminal are recorded with who and from where, never what's typed. A terminal closes as soon as its person is removed, gets a role without it (or without the host, in an app that reaches it), or changes their password. The
files are reached through a helper container of Gitberth's own image with only that volume mounted and no network; every
path is checked to stay in the volume, links followed. On an app on a Proxmox server, Gitberth's agent in its container
does the same operations, as root, with the same checks. Docker's socket and Gitberth's own data are never offered, and
Gitberth's own containers have neither tab. In an app that has access to the host (a host folder, a volume a container with
such access uses, privileged mode, a device and the like), only an Owner or Admin opens either: a Developer is told why.

## Related

- [Configuration](../reference/configuration.md)
- [Back up and restore](../guides/backups-and-restore.md)
- [Architecture](architecture.md)
- [Users and roles](../guides/users.md)
- [Gitberth's settings](../reference/gitberth-settings.md#users)
