# Tools for AI agents and the HTTP API

Gitberth gives AI agents (over MCP, at `/mcp`) and scripts (over plain HTTP, at `/api/v1`) the same tools: what each one
does, the access a token needs for it, and its arguments. Each tool calls the same service the UI's button or form does,
with the same checks, so an agent can't do anything a signed-in person couldn't, and every change it makes is in the
[audit log](../guides/audit-log.md) under the token's name. To make a token and connect a client, see
[AI agents and the API](../guides/ai-agents.md).

## Calling a tool

Every request carries a token: `Authorization: Bearer gbt_…`. Requests from a browser page (with an `Origin` header) are
refused with 403.

| | |
|---|---|
| `POST /mcp` | The MCP server: stateless Streamable HTTP. `initialize`, `tools/list` (only the tools the token may call) and `tools/call`. |
| `GET /api/v1/tools` | Every tool, whatever the token's access: name, title, description, the access it needs, whether this token may call it (`allowed`: `false` for one above its access, which answers 403), its hints and its JSON input schema. |
| `POST /api/v1/tools/<name>` | Calls a tool. The body is a JSON object of its arguments (`{}` for none), each named once; an argument the tool doesn't take is refused. The answer is the tool's JSON result. |
| `GET /api/v1/openapi.json` | An OpenAPI 3.1 document of the tools, for agent frameworks and API clients that read one. |

```bash
curl -s -X POST http://192.168.50.10:8080/api/v1/tools/deploy_app \
  -H "Authorization: Bearer gbt_…" -H "Content-Type: application/json" \
  -d '{"app": "orders-api", "wait": true}'
```

Name an app by its key from `list_apps` (`gb-orders-api`), its name (`orders-api`) or its number. Results are compact JSON with
snake_case names; a secret variable comes back by name only, and no tool returns a token, a password, a connection
string or a deploy hook's URL (except the new hook's, once, from `create_deploy_hook`).

Deploys and updates run in the background: a tool returns at once with the `deployment_id`, which `get_deployment`
follows. Pass `wait: true` to have it follow the deploy for up to 10 minutes and return how it ended, with the last lines
of its log; one still going after 10 minutes comes back as an ordinary answer with `still_running: true` and its number.

Logs come back bounded: a line longer than 8 KB is cut (it ends with `…`), and at most about 1 MB of lines is returned,
the oldest dropped first; `truncated: true` says when either happened. A `grep` is plain text (case-insensitive), or a
regular expression between slashes (`/timeout|refused/`) of up to 200 characters, which runs without backtracking: no
backreferences or lookarounds. `get_deployment` greps the last 5000 lines of a deploy's log.

Tools that stop, delete or roll back (`stop_app`, `rollback_app`, `delete_app`, `remove_database` with its data,
`remove_domain`, and `set_previews` turning previews off while the app has some) need `confirm` set to the app's name
(or the domain), the way the UI asks for it to be typed.

### Errors

Over MCP a refusal or failure is a tool error whose text is the plain sentence the UI shows. Over HTTP it's
`{"error": "…"}` with a status code:

| Status | When |
|---|---|
| 400 | The body isn't a JSON object (or names an argument twice), the arguments aren't what the tool takes, or it refused them (a missing `confirm`, say). |
| 401 | No token, or one that's unknown, revoked or expired; the body says which. `WWW-Authenticate` is `Bearer realm="Gitberth"`, with `error="invalid_token"` and a fixed `error_description` for a token that was sent but isn't accepted. |
| 403 | The token's access doesn't allow the tool, or the request came from a browser page. |
| 404 | No such tool, or what it names (an app, a deploy, a domain) doesn't exist. |
| 409 | It can't be done now, as the UI would say (an app being changed, a deploy that didn't succeed). |
| 429 | Too many requests with a bad token from this address: wait a few minutes. A good token always gets in. |
| 500 | Something failed on Gitberth's side; its log says what. Still `{"error": "…"}`. |

## Access levels

| Access | What a token with it may call |
|---|---|
| **Read** | Every read tool: apps, logs, stats, deploys, previews, health, domains, uptime, the audit log, databases, updates, settings, Docker Hub's search, an image's tags. |
| **Operate** | Read, plus deploy, restart, start, stop, roll back, cancel a deploy, promote a preview, check for and apply updates, run a cron job now, and previews on or off. |
| **Admin** | Every tool below. For an Owner or Admin it's full control of this host, like signing in: it can create apps whose containers reach the whole host, so treat their Admin token like their password. Shared variables are Admin's, listing them too: `get_app` says which reach an app, with no values. |

A token belongs to the person who made it, and never does more than they may: Gitberth asks its access level and its
person's role (see [Users and roles](../guides/users.md#api-tokens)). A Viewer's tokens are Read only; a Developer's Admin
token creates, changes and deletes apps and reads a bypass secret, but calls none of the tools that change Gitberth's own
settings (`list_shared_variables`, `set_shared_variable`, `set_notifications`, `set_update_settings`,
`set_uptime_settings`, `set_status_page`, `create_mysql_server`, `create_mongodb_server`, `create_postgres_server`), gives
no app access to the host (a Compose file asking for it is held at its deploy; a change, a config file, a command or an
upload reaching into an app that has it is refused: see [Access to the host](../guides/users.md#access-to-the-host)). A tool
its person may not use is left out of `tools/list` (and `allowed: false` in `GET /api/v1/tools`), and a call is refused
with 403 and the reason. Whatever a token changes is in the audit log as the token and its person: `ci (dana)`.

No tool makes, lists or revokes tokens, manages people, changes a password, or stops the audit log recording Docker changes made
outside Gitberth. That's a promise about the tools: only for Read and Operate tokens is it the whole story, since an app
an Admin token creates can reach the whole host.

## Apps on a Proxmox server

The tools act on an app Gitberth deployed to a [Proxmox VE server](../guides/proxmox-servers.md) as its page does,
through its server, and refuse what its page refuses:

- `create_app` makes apps on this host only: it has no argument for a server. Make an app on a server (an image app, or a
  template with one service) with **Runs on** in **New app**.
- A settings change (`update_app_settings`, `set_env_vars`) is made live by a deploy, which replaces its container
  there.
- What doesn't reach a server yet is refused with the sentence its page shows, like `shop runs on a server, and Docker
  networks don't reach a server yet.`: a Docker network, and a setting its server can't run, such as
  `restart_retries`. Its previews run on the same server (`set_previews`), with a database of their own there: none, an
  empty one or a copy of production's (`set_preview_settings` with `databases`). `add_database` gives it a Postgres or a Redis of its own there, a container its next deploy
  makes (see [Its databases](../guides/proxmox-servers.md#its-databases)). A `deploy_app` that its server would refuse ends failed, with that
  sentence.
- `get_app_logs` takes `since` and `until` through Gitberth's agent there, and `run_cron_now` calls the app at its own
  address there. Of an app whose server is gone from **Settings › Engines**, the tools say so.
- `delete_app` of an app whose containers there hold volumes needs `remove_volumes: true`, since its data goes with
  them. Without it the answer is 409, like `shop runs on Rack: deleting it destroys its containers there, and the data
  in its volumes goes with them for good. Pass remove_volumes: true to delete it with them, or keep it.`
- A Proxmox server's own containers aren't in the tools' lists: `list_apps` and the rest see this host's apps and
  Gitberth's apps on servers, and no tool starts, stops or changes the server's other containers.

<!-- tools:start (made from the tools themselves: a unit test checks it) -->

## Read tools

### `list_apps`

Every app on this Gitberth host (Git apps, registry and local images, Compose apps, containers made by hand), as the Apps page lists them: its key (use it to name the app in other tools), name, source, state, image or commit, address, its last deploy (number, status and when), uptime and whether an update is waiting. Previews aren't listed here: list_previews lists an app's.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `filter` | string | no | Only apps whose name, key, image or repo contains this text (case-insensitive). Leave out for every app. |

### `get_app`

Everything the app's page shows: state, source (repo, branch and commit, or image), addresses and domains, ports, environment variables (secret ones by name only: their values are never returned), volumes, resources, restart policy, health check, build filters, previews, databases, deploy hooks (names only), Compose services, cron jobs, update status, uptime, the down page, and the latest deploys.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key from list_apps (gb-web), its name, or its number. |

### `get_app_logs`

The app's container logs (stdout and stderr, with timestamps), newest last, as its Logs tab shows them. Filter with grep, limit with tail, since and until. A Compose app's logs are its web service's unless you name another service. A line longer than 8 KB is cut, and at most about 1 MB comes back (the oldest lines go first): truncated says when.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `tail` | integer | no | How many of the last lines to read (1 to 5000). Default 200. |
| `since` | string | no | Only lines since then: a duration like 10m, 2h or 1d, or a UTC time like 2026-11-15T10:00:00Z. |
| `grep` | string | no | Only lines that contain this text (case-insensitive), or match it as a regular expression when it starts and ends with / (at most 200 characters; no backreferences or lookarounds). |
| `service` | string | no | A Compose app's service whose logs to read; leave out for its web service. |
| `until` | string | no | Only lines until then: a duration back from now like 10m, 2h or 1d, or a UTC time like 2026-11-15T11:00:00Z. |

### `get_app_stats`

The app's CPU, memory and network now, and its last hour in 5-minute averages, as its Overview's charts show them. CPU is a percentage of one core (200 = two cores busy).

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |

### `get_app_analytics`

What Gitberth's edge counted on the app's domains, as its Analytics tab shows it: requests, page views, visitors, bytes, the share of 4xx and 5xx answers and response times (p50, p95) for the last hour, 24 hours, 7, 30 or 90 days, with a point a minute, an hour or a day; and the top pages, referrers, countries, browsers, operating systems and devices, the slowest pages (95th percentile) and the paths that answered 5xx (whole days, UTC); the totals of the period just before (for the change); and the alert after its last deploy, when its server errors jumped. Visitors are counted a day at a time, without cookies or stored addresses. Only requests to the app's domains are counted, not its LAN port. Page views a single-page app posts with Vercel's analytics (@vercel/analytics) count too.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `range` | string | no | 1h, 24h (the default), 7d, 30d or 90d. |
| `top` | integer | no | How many entries each list has (1 to 50). Default 10. |

### `list_deployments`

A Git or Compose app's deploys, newest first: number, status, trigger, commit, who asked, and when. get_deployment reads one with its log; rollback_app goes back to one that succeeded.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `limit` | integer | no | How many (1 to 100). Default 20. |

### `get_deployment`

One deploy: its status, what it built, how it ended, and its log (secrets are masked in it). The log is its last lines; grep picks lines from its last 5000. A deploy still running shows its log so far. A line longer than 8 KB is cut, and at most about 1 MB comes back: truncated says when.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `deployment_id` | integer | yes | The deploy's number (deployment_id from deploy_app or list_deployments). |
| `tail` | integer | no | How many of the log's last lines (1 to 5000). Default 100. |
| `grep` | string | no | Only log lines that contain this text (case-insensitive), or match it as a regular expression when it starts and ends with / (at most 200 characters; no backreferences or lookarounds). |

### `list_previews`

A Git app's preview deployments (one per branch or pull request, as its Previews tab lists them): key, branch or pull request, state, commit, address, when it expires, and whether it can be promoted to production.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The parent app: its key, name or number. |

### `list_environments`

A Git app's environments that last (staging, qa: each follows a branch or a pattern such as release/*, deploys on every push to it and never expires), as its Environments tab lists them: key, name, the branch it follows, state, commit, address, its database, how many variables are its own, and whether it can be promoted to production.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |

### `get_app_firewall`

The app's firewall, as its Network tab's Firewall card shows it: the countries and addresses it blocks, the addresses it always lets through, its rate limit (requests per period per visitor's address, then blocked for a while) and whether Cloudflare's under attack check is on; the names it covers; why it can't be put at Cloudflare now (off); how it's doing in each zone of its domains, read from Cloudflare now; and what of it Cloudflare can't take (notes).

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |

### `get_app_protection`

Who may open the app's domains, as its Network tab's Protection card shows it: off, a password Gitberth's edge asks for, or Cloudflare Access; where it applies (production and previews, previews only, production only); how long a visitor stays signed in; whether it has a bypass secret; the addresses it protects; and its share links (who made each, when, until when it lets anyone in, when it was last used). Never the password, the secret or a link's address.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |

### `get_health`

How this host is doing: the Docker engine (version, CPUs, memory), the disk Docker uses, Gitberth's version, and the problems worth knowing about now: apps crashed, unhealthy, missing or down, deploys failing, a full disk, and what the dashboard's banners warn about.

Access: **Read** · read-only

No arguments.

### `list_domains`

The domains apps are served on through the Cloudflare Tunnel: which app, main or not, protected by Cloudflare Access or not. Name an app to have each of its domains checked as its Domains card does (working or not, and why).

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | no | Only this app's domains, checked live: its key, name or number. Leave out for every domain. |

### `get_uptime`

Uptime checks, as the app's Uptime card shows them: up or down now, the last check, uptime over 24 hours, 7 and 30 days, and incidents. Without an app: every app's state now and the public status page's data (when it's on).

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | no | The app: its key, name or number. Leave out for every app and the status page. |

### `query_audit_log`

The audit log: every change to this Gitberth, who made it (a person, a token, a hook, GitHub or GitLab, Gitberth itself, or something outside Gitberth), how and with what outcome, newest first, with the same filters as its page. Page with before_id (the last id you got).

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `range` | string | no | How far back: day, week (default), month or all. |
| `who` | string | no | Who made the changes, as kind:name, like User:admin, ApiToken:my-agent, DeployHook:cms, GitHub:GitHub, GitLab:GitLab, Docker:outside Gitberth. |
| `app` | string | no | Only this app's entries: its key, name or number. |
| `area` | string | no | Only one part: apps, deploys, domains, settings, signins or outside (Docker changes made outside Gitberth). |
| `outcome` | string | no | Only entries that ended so: succeeded, failed or denied. |
| `text` | string | no | Words in the summary, the target, the actor, the app or the action. |
| `limit` | integer | no | How many entries (1 to 500). Default 50. |
| `before_id` | integer | no | For the next page: only entries numbered below this one. |

### `list_databases`

Apps' databases (Postgres, MySQL, MariaDB and MongoDB databases, Redis and file storage that Gitberth made or took over): kind, server, name (file storage: its bucket), the variable their connection string is set in, and size (file storage: its files and how many, and whether anyone can read them, at public_url). Never a connection string, a password or a key. Without an app: the Postgres, MySQL, MariaDB and MongoDB servers on this host, the file storage server and every app's databases.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | no | Only this app's databases: its key, name or number. |

### `list_updates`

Apps that run a registry's image, and whether a newer image is waiting for each, as Gitberth last checked (check_updates asks the registry again; apply_update updates one).

Access: **Read** · read-only

No arguments.

### `list_images`

The images on this host with a name, newest first, as New app's local images list them: tags, size, age, how many containers use each, and whether Gitberth built it (a Git app's build).

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `filter` | string | no | Only images whose tag contains this text (case-insensitive). |

### `search_images`

Searches Docker Hub as New app does, anonymously, in Docker Hub's order (at most 25): each image's name as it's pulled, its badge (official, verified_publisher or sponsored_oss), description, stars, pulls, when it was updated, its architectures, and fits_host (false when Docker Hub lists no image for this host's architecture). basic is true when only Docker Hub's basic search answered (official images marked, no dates or architectures). When Docker Hub can't be searched, problem and message say why (retry_at: when it may be asked again); typing a full image name still works. list_image_tags lists an image's tags.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `query` | string | yes | What to search for, 2 to 100 characters: a name or a word, like postgres or nginx. |

### `list_image_tags`

An image's tags as New app's tag picker ranks them, newest stable first: from Docker Hub (with push dates, sizes and platforms), or any registry's own tag list (anonymously, or with the sign-in saved for it in Settings › Registries; no dates there, and floating tags inferred from their names). Each row is one image: its tag in the variant asked for, the floating tags that follow it now (1.31 and latest for 1.31.2), and also its tags in other variants. variants lists the variant chips ("" is the plain one); recommended is the newest stable row for this host, and default_tag the tag New app preselects (one part shorter: 1.31, so patch releases arrive as updates and majors don't). Channels that name no version (bookworm, nightly), other schemes and unparsed names are in other. Signatures, commit and CI tags, single-arch copies and other OSes' tags are left out. When the tags can't be listed, problem and message say why. update_app_settings image changes an app's tag.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `image` | string | yes | The image, like nginx, nginx:1.27, louislam/uptime-kuma or ghcr.io/owner/app; a tag or digest only picks the variant. |
| `variant` | string | no | The variant: a name variants lists (alpine), "" or standard for the plain one, or all. Leave out for the image's own (its tag's), else the default. |
| `pre_releases` | boolean | no | Include pre-releases (rc, beta, alpha, nightly…), marked. |
| `filter` | string | no | Only tags containing this text (any case), in every variant, pre-releases included. |
| `pages` | integer | no | Docker Hub: how many pages of 100 tags to read, newest push first (1 to 10). Default 3. |
| `limit` | integer | no | How many rows to return (1 to 200). Default 30. |

### `list_templates`

Gitberth's app templates, as New app's Templates gallery shows them: what each one is, what it needs (a Postgres server, Redis, memory), and the inputs create_app takes for it (source template). The secrets it gets are made when it's installed, and never shown.

Access: **Read** · read-only

| Argument | Type | Required | What it is |
|---|---|---|---|
| `query` | string | no | Only templates with every word of this in their name, description, category or id (any case). |
| `category` | string | no | Only this category, like Monitoring (categories lists them). |

### `list_git_hosts`

The Git hosts in Settings › Git hosts, besides GitHub and GitLab: Forgejo and Gitea instances (address, which of the two, version, whose token), Bitbucket (user name, whose token), and plain Git servers (host name, user name for https, the public half of Gitberth's SSH key and the pinned host keys' fingerprints). Whether a secret is saved, never the secret. create_app takes a repository on any of them, and any other Git URL too.

Access: **Read** · read-only

No arguments.

### `get_settings`

Gitberth's own settings, as its Settings page shows them, without a secret: notifications (where to by name and kind only, and about what), updates, domains, uptime checks and the status page, deploys, the audit log, and the version.

Access: **Read** · read-only

No arguments.

## Operate tools

### `deploy_app`

Deploys a Git app (clone, build, start, zero-downtime where it can) or a Compose app (its images pulled anew), like the Deploy button: production always builds the app's own branch, its newest commit, or with commit one earlier commit of that branch (or one production ran before), to go back or forward to it. A preview's code reaches production only through promote_preview. Returns at once with the deployment_id; with wait it follows the deploy (up to 10 minutes) and returns how it ended with the log's last lines. It goes live once built, without waiting for the commit's checks, unless wait_for_checks asks it to. An app that runs a registry's image isn't deployed: use apply_update.

Access: **Operate**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `no_cache` | boolean | no | Build without the build cache: every step runs again and base images are pulled. |
| `commit` | string | no | A Git app: build exactly this commit of the app's own branch (its SHA, 7 to 40 hex characters) instead of its newest. Only a commit on the branch, or one production ran before, is built: any other fails when it's fetched. |
| `wait` | boolean | no | Wait for the deploy to end (up to 10 minutes) and return its outcome. |
| `wait_for_checks` | boolean | no | A Git app whose settings wait for checks before going live (update_app_settings' wait_for_checks): this deploy waits for its commit's checks too, as a new commit's would, though it was started by hand. |

### `restart_app`

Restarts the app's container (a Compose app: every service), like Restart on its page. Nothing is rebuilt or recreated.

Access: **Operate**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |

### `start_app`

Starts a stopped app, like Start on its page. A Git app whose settings changed while it was stopped is recreated with them; one whose container is gone is made again (from its last image, or built).

Access: **Operate** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |

### `stop_app`

Stops the app until it's started again (its domains show the down page meanwhile, and a Git app's new commits aren't deployed). Destructive for whoever uses it: pass confirm with the app's name, exactly as get_app or list_apps names it.

Access: **Operate** · destructive: needs `confirm`, idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `confirm` | string | no | The app's name, repeated, to show the stop is meant. |

### `rollback_app`

Rolls the app back. A Git or Compose app goes back to an earlier successful deploy whose image is still kept (list_deployments says can_roll_back): pass its deployment_id. An app that runs a registry's image goes back to the image it ran before its last update: leave deployment_id out (on a Proxmox server, that's a deploy of the image its deploy before shipped there). Pass confirm with the app's name. Returns at once (with the new deployment_id, for a Git app or an app on a server); with wait it follows it to the end.

Access: **Operate** · destructive: needs `confirm`

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `confirm` | string | no | The app's name, repeated, to show the rollback is meant. |
| `deployment_id` | integer | no | The earlier deploy to go back to (a Git or Compose app's). |
| `wait` | boolean | no | Wait for it to end (up to 10 minutes) and return the outcome. |

### `cancel_deploy`

Cancels the app's running deploy, like Cancel on the deploy's page. The app keeps running what it ran before.

Access: **Operate** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |

### `advance_rollout`

The app's rolling release under way goes to its next stage now, like Advance on the deploy's page: after the last stage, everyone goes to the new version and the old one is removed. A release set to by_hand waits for this at each stage. get_deployment shows where it is.

Access: **Operate**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |

### `roll_back_rollout`

The app's rolling release under way is rolled back, like Roll back on the deploy's page: everyone goes back to the running version, the new version is removed, and the deploy ends RolledBack. Deploy again to try it once more.

Access: **Operate** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |

### `promote_preview`

Deploys a preview's commit to production, like Promote on the Previews tab: production runs that commit until its branch gets a newer one. Name the preview by its key from list_previews.

Access: **Operate**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `preview` | string | yes | The preview: its key (from list_previews) or number. |
| `wait` | boolean | no | Wait for production's deploy to end (up to 10 minutes) and return the outcome. |

### `promote_environment`

Deploys the commit an environment (staging) runs to production, like Promote on its Environments tab: production builds that commit with its own variables and runs it until its branch gets a newer one. Name the environment by its key from list_environments.

Access: **Operate**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `environment` | string | yes | The environment: its key (from list_environments) or number. |
| `wait` | boolean | no | Wait for production's deploy to end (up to 10 minutes) and return the outcome. |

### `check_updates`

Asks the registry whether a newer image is waiting for an app that runs a registry's tag, like Check for updates on its page. Nothing is pulled or changed.

Access: **Operate** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |

### `apply_update`

Updates an app that runs a registry's tag, like Update on its page: pulls the tag and recreates the app on the new image, putting the old one back if the new one doesn't stay up (on a Proxmox server, a deploy there, which pulls the tag again and ships it). Returns once it started; with wait it follows it to the end.

Access: **Operate**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `wait` | boolean | no | Wait for the update to end (up to 10 minutes) and return the outcome. |

### `run_cron_now`

Runs one of the app's cron jobs (from its vercel.json) now, like Run now on its Scheduled jobs card, and returns how it went. get_app lists the jobs.

Access: **Operate**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `path` | string | yes | The job's path, as get_app's cron_jobs gives it (/api/cron/cleanup). |

### `set_previews`

Turns a Git app's preview deployments on or off, as the choice at the top of its Settings tab's Previews section does: off, pull_requests, or pull_requests_and_branches. Nothing else about previews changes (set_preview_settings changes the rest, with Admin access). Turning previews off removes every preview the app has, with its containers, images, volumes, domains and databases: when it has any, pass confirm with the app's name.

Access: **Operate** · destructive: needs `confirm`, idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `mode` | string | yes | off, pull_requests, or pull_requests_and_branches. |
| `confirm` | string | no | When mode is off and the app has previews: the app's name, repeated, to show removing them is meant. |

## Admin tools

### `move_app`

Moves an app, its data included, as its Settings' Move does: from this host onto a Proxmox server in Settings › Engines, or from its server back to this host (server: "this host") or onto another server. It's down while its data is copied: on this host it's stopped and its volumes' files, its Postgres database and its Redis are read; on a server it's stopped first, and they're read through its agents while its app doesn't run (its container held). It's made where it goes with its data in place (on this host: its volumes, a database of its own on this host's Postgres server for new databases, a Redis container of its own), and only once it passes its checks is it switched there and what it had where it was removed. On a server it gets its own address on the LAN (moved between servers, its network card stays its own, so DHCP may give it the same one); on this host, this host's address and a port of it. Its domains follow it; its previews are removed and come back at their next commit. If anything fails before the switch, it stays where it was, started again as it was. Pass confirm with the app's name. Returns at once with the deployment_id of the move's run; with wait it follows it (up to 10 minutes).

Access: **Admin** · destructive: needs `confirm`

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `confirm` | string | no | The app's name, repeated, to show the move is meant. |
| `server` | string | no | Where it goes: a server's ID or name in Settings › Engines, or "this host". Leave out when there's only one place it can go. |
| `wait` | boolean | no | Wait for the move to end (up to 10 minutes) and return how it went. |

### `create_app`

Creates an app as New app does, checked the same way, and deploys or starts it. Sources: git (any repository URL: a GitHub repo, a project on Gitberth's GitLab (Settings › GitLab: gitlab.com unless another is set), groups and subgroups too, a repo on a Forgejo or Gitea instance or on Bitbucket (Settings › Git hosts, list_git_hosts), or any other Git server over https or ssh, cloned with that host's credentials in Settings › Git hosts if there are any; built with what Gitberth detects (Railpack builds a project Gitberth doesn't know), or with its Compose file when it has one: give repo, and maybe branch, subdirectory and build); image (a registry's image like nginx:1.27 or ghcr.io/owner/app:latest: give image); compose (a whole Compose file deployed as one app: give compose_yaml, and maybe web_service); template (one of Gitberth's app templates, as list_templates lists them: give template, its inputs, and maybe a domain; its databases and secrets are made as its page in New app makes them, and a template that needs Postgres needs a Postgres server first: create_postgres_server). Returns the app's key, and the deployment_id of a Git, Compose or template app's first deploy (wait follows it).

Access: **Admin**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `source` | string | yes | git, image, compose or template. |
| `name` | string | no | The app's name; leave out to take the repo's, the image's or the Compose file's. |
| `repo` | string | no | git: the repository's URL, like https://github.com/owner/repo, https://gitlab.com/group/subgroup/project, https://bitbucket.org/workspace/repo, https://git.example.com/owner/repo or git@git.example.com:team/web.git (a link to a branch or folder works too). |
| `branch` | string | no | git: the branch to deploy; the repo's default when left out. |
| `subdirectory` | string | no | git: the folder the app is in, when it isn't the repo's root. |
| `use_compose` | boolean | no | git: true to deploy with the repo's Compose file, false to build one container; leave out to choose as New app does. |
| `build` | string | no | git: auto (the default: what Gitberth detects, and Railpack, Railway's builder, for a project Gitberth doesn't know; Railpack when the repo has a railpack.json and no Dockerfile) or railpack (always Railpack). |
| `image` | string | no | image: the image reference, like nginx:1.27. |
| `compose_yaml` | string | no | compose: the whole Compose file (YAML). |
| `web_service` | string | no | git with Compose, or compose: the service that's the app's web service (domains, LAN port, health check); leave out to pick as New app does. |
| `env` | array of objects | no | Variables to set (Git and Compose apps: the Compose file's variables too). |
| `template` | string | no | template: the template's id, as list_templates gives it (like uptime-kuma). |
| `inputs` | object | no | template: its inputs by name, as list_templates lists them, like {"ADMIN_USER": "admin"}. An input left out takes its default. |
| `domain` | string | no | template: a domain for it, like wiki.example.com, when domains are on (Settings › Domains). Its address variables (APP_URL) follow its main domain, else its LAN address. A template whose first visitor sets it up (open_until_setup in list_templates) takes a domain only behind Cloudflare Access (Settings › Protection), until a person turns that off. |
| `wait` | boolean | no | Wait for the first deploy or start to end (up to 10 minutes). |

### `delete_app`

Deletes an app as its page's Delete does: its container goes, its domains come out of the tunnel, and (when asked) its images, volumes and databases' data. A preview goes with everything of its own. Pass confirm with the app's name. This can't be undone.

Access: **Admin** · destructive: needs `confirm`

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `confirm` | string | no | The app's name, repeated, to show the delete is meant. |
| `remove_images` | boolean | no | Also delete its images. |
| `remove_volumes` | boolean | no | Also delete its volumes (their data is gone for good). |
| `remove_databases` | boolean | no | Also delete its databases' data (Settings › Databases). A preview's always go. |

### `set_env_vars`

Sets and removes an app's environment variables, as its Environment tab does, and applies them: a Git app is redeployed without a build (or rebuilt when a build-time variable changed), any other app's container is recreated with them. Secret values are written and never returned. Variables Gitberth sets from the app's databases aren't changed here.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `set` | array of objects | no | Variables to add or change. |
| `remove` | array of strings | no | Names of variables to remove (every scope of the name, unless remove_scope says one). |
| `remove_scope` | string | no | Git apps: only remove the names' values for this scope: all, production, preview, or an environment's name (staging). |
| `next_deploy` | boolean | no | Git apps: save them for the next deploy instead of deploying now. |
| `wait` | boolean | no | Wait for the change (or its deploy) to end, up to 10 minutes. |

### `update_app_settings`

Changes an app's settings, as its Settings and Network tabs do, and applies them the way the page would (live where Docker can, else a redeploy or a recreate): name, health check path, memory and CPU limits, restart policy, an image app's image and tag (pulled first when it isn't on this host) and updates policy, a Git app's auto-deploy, build filters, ignored build step, base image updates and whether a new commit waits for its checks (your CI) before going live, the down page and its message, the uptime check, whether its domains go through Gitberth's edge and whether the edge counts its visits, or the whole list of ports (on its own: not with other container settings in the same call). Only what's given changes. Previews: set_previews and set_preview_settings.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `name` | string | no | The app's name as Gitberth shows it. |
| `health_path` | string | no | The path the health check asks for, like /health; empty for none. |
| `memory_mb` | integer | no | Memory limit in MiB; 0 for none. |
| `cpus` | number | no | CPU limit in cores, like 0.5 or 2; 0 for none. |
| `restart_policy` | string | no | no, always, unless-stopped or on-failure. |
| `restart_retries` | integer | no | With on-failure only: how many times Docker restarts it before giving up (0: no limit). |
| `image` | string | no | Image apps: the image and tag or digest to run, like nginx:1.31 (list_image_tags lists them). Pulled first when it isn't on this host, with the app's registry sign-in; then the app is recreated on it. |
| `updates` | string | no | Image apps: off (when I ask), notify (tell me) or auto (update by itself). |
| `auto_deploy` | boolean | no | Git apps: deploy new commits by themselves. |
| `watch_paths` | string | no | Git apps: build filters, one pattern per line as in a .gitignore (a !pattern line gives back what an earlier one took): a commit deploys by itself only when it changes a file these match. Empty for any file. |
| `ignored_paths` | string | no | Git apps: a commit whose changed files all match these patterns doesn't deploy by itself; a !pattern line gives back what an earlier one took. Empty for none. |
| `ignored_build_step` | string | no | Git apps: the ignored build step, as Vercel's: one command run before a new commit deploys by itself, in the app's folder (git, bash, curl and Node, the commit's last 10 commits, Vercel's variables); exit 0 skips the commit, any other exit builds it. A vercel.json ignoreCommand wins. Empty for none. |
| `build` | string | no | Git apps: auto (what Gitberth detects, else Railpack) or railpack (always Railpack). A custom Dockerfile is written in the app's Settings tab. |
| `base_image_updates` | string | no | Git and uploaded apps: what a new build of a base image their image was built from (a FROM line's tag) does: rebuild (the commit it runs, built again with it in the automatic updates' hours), notify (tell me: its page, the dashboard and a notification) or off. |
| `wait_for_checks` | string | no | Git apps: wait for checks before going live: off, all (every check the commit has on its Git host must pass) or named (the checks in check_names). A new commit that deploys by itself is built, then waits: all passed, it goes live; one failed or was cancelled, or not done in time, it ends Failed and the running version stays. Gitberth's own status never counts. Not on a plain Git server. |
| `check_names` | string | no | Git apps, with wait_for_checks named: the checks to wait for, one per line, as the Git host names them (a GitHub workflow job's name, like build; a commit status's context; a GitLab job's name). |
| `checks_for_previews` | boolean | no | Git apps: whether previews wait for their commit's checks too (off by default). |
| `checks_minutes` | integer | no | Git apps: the minutes a deploy waits for its checks before it gives up and ends Failed (1 to 720; 60 by default). |
| `rolling_releases` | string | no | Git and uploaded apps: rolling releases: off, automatic (each stage gives the new version its share of visitors for its minutes, then everyone) or by_hand (each stage waits for advance_rollout). Production only; the new version must be able to run next to the old one (no volume, a domain through Gitberth's edge). A rollback, a restart or a settings change goes live at once. |
| `rollout_stages` | string | no | With rolling_releases: the stages as percent:minutes, comma between, up to 4, shares rising (like 10:5, 50:10; after the last, everyone). 10:5 by default. |
| `rollout_auto_rollback` | boolean | no | With rolling_releases: roll back by itself when the new version's share of server errors (5xx) goes well above the running one's (on by default). |
| `down_page` | boolean | no | Show the down page on the app's domains while it can't be served. |
| `down_page_message` | string | no | The down page's message; empty for none. |
| `uptime_check` | boolean | no | Check the app from outside (its main domain, else its LAN address). |
| `uptime_path` | string | no | The path the uptime check asks for; empty for /. |
| `through_edge` | boolean | no | Its domains go through Gitberth's edge, which counts their traffic (on by default). Off sends them straight to the app, for one that needs gRPC or HTTP/2 to it; then nothing is counted. Turning it on again also tries the edge again after a check held it back. |
| `analytics` | boolean | no | Gitberth's edge counts the app's visits (on by default); off, nothing is recorded for it. |
| `ports` | array of objects | no | The app's ports, as a whole new list. |
| `next_deploy` | boolean | no | Git apps: save container changes for the next deploy instead of deploying now. |
| `wait` | boolean | no | Wait for the change (or its deploy) to end, up to 10 minutes. |

### `set_preview_settings`

Changes a Git app's preview settings, as its Settings tab's Previews section does: how many previews run at most, the days without a new commit before one is removed, whether pull requests from forks get previews and whether those get the app's secret variables, whether previews' domains are behind Cloudflare Access, each preview's database (none of its own, an empty one, or a copy of production's), and whether previews and environments get the app's extra permissions (an Owner's or Admin's to change). Only what's given changes; previews on or off is set_previews. Forks: Whoever opens a pull request from a fork decides what its preview builds and runs here, on your network. Turn this on only if you trust everyone who can open one. Their secrets: A fork's code can read every variable its preview gets, so whoever opens a pull request from a fork can read the app's secrets, the shared ones that reach it, and the repo's. A copy of production's database: A copy holds whatever production's database holds, people's personal data too, and a preview runs a pull request's code with it. Choose it only when everyone who can open a pull request may see that data. A pull request from a fork gets an empty one unless forks' previews get secrets. Extra permissions: A preview or an environment runs whatever its branch holds, with the app's extra permissions. Turn this on only if you trust everyone who can push a branch to the repo.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `limit` | integer | no | How many previews run at most (1 to 20); more wait for one to be removed. |
| `expiry_days` | integer | no | Days without a new commit before a preview is removed (1 to 365). |
| `forks` | boolean | no | Whether pull requests from forks get previews: anyone's code, built and run on this server. Turning it off turns fork_secrets off too. |
| `fork_secrets` | boolean | no | Whether previews of pull requests from forks get the app's secret variables (its own, the shared ones and the repo's), and a copy of production's database when previews get one; off, they get its plain ones only and an empty database. Needs forks on. |
| `protect` | boolean | no | Whether previews' domains are behind Cloudflare Access (visitors sign in first). |
| `databases` | string | no | Each preview's database: none (none of its own), empty (an empty one, the default) or copy_of_production. |
| `host_access` | boolean | no | Whether previews and environments of the repo's own branches get the app's extra permissions: capabilities beyond Docker's own, security options but no-new-privileges, sysctls and GPUs (a pull request from a fork never does). Only an Owner's or Admin's token can change it. |

### `add_database`

Gives the app a database of its own, as its Settings tab › Databases does: a Postgres database and role on a Postgres server, a MySQL or MariaDB database and a user that reaches only it on a MySQL or MariaDB server, a MongoDB database and a user with readWrite on it alone on a MongoDB server, a Redis of its own, or file storage (an S3 bucket of its own on Gitberth's file storage server, with a key that reaches only it). An app on a Proxmox server gets a Postgres or a Redis container of its own there instead, made by its next deploy (file storage is for apps on this host). Its connection string goes in the variable (DATABASE_URL or REDIS_URL by default; file storage's are S3's: S3_ENDPOINT, S3_BUCKET, S3_ACCESS_KEY_ID, S3_SECRET_ACCESS_KEY, the AWS SDK's and S3_FORCE_PATH_STYLE; an app's first MySQL or MariaDB database adds MYSQL_URL, MYSQL_HOST, MYSQL_PORT, MYSQL_USER, MYSQL_PASSWORD and MYSQL_DATABASE; an app's first MongoDB database adds MONGODB_URI and MONGO_URL, the same mongodb:// URL), and the app is redeployed or recreated with it. MySQL, MariaDB and MongoDB are for apps on this host. The connection string is never returned.

Access: **Admin**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `kind` | string | yes | postgres, mysql, mariadb, mongodb, redis or storage (file storage). |
| `variable` | string | no | The variable the connection string goes in; DATABASE_URL for Postgres, REDIS_URL for Redis when left out. Not used for file storage. |
| `server` | string | no | Postgres, MySQL, MariaDB or MongoDB on this host: the server's container (list_databases lists them); the kind's default server when left out. Not used for an app on a Proxmox server. |

### `remove_database`

Takes a database off the app, as Remove on its Settings tab › Databases does: its variable goes, and the app is redeployed or recreated without it. With delete_data its data is deleted for good (only a database Gitberth made): then pass confirm with the app's name.

Access: **Admin** · destructive: needs `confirm`

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `database` | string | yes | The database: its id (list_databases) or its variable (DATABASE_URL). |
| `delete_data` | boolean | no | Delete its data too. Without it the data stays on the server. |
| `confirm` | string | no | With delete_data: the app's name, repeated, to show it's meant. |

### `set_file_storage_public`

Turns "Anyone can read its files" on or off for the app's file storage, as its Settings tab › Databases does: on, anyone on the LAN reads (GET) its files at the file storage server's address, the bucket and the file's key, without a key (never lists or writes them); off, only keys and presigned URLs do. The app isn't deployed for it.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `anyone` | boolean | yes | true: anyone can read its files; false: only the app (and presigned URLs). |

### `create_deploy_hook`

Makes a deploy hook for the app, as its Settings tab › Deploy hooks does: a secret URL that deploys it (a Git or Compose app) or updates it (a registry image app) when called with POST. The URL is returned this once: keep it as you would a password.

Access: **Admin**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `name` | string | yes | What will call it, like Contentful or Nightly build. |

### `delete_deploy_hook`

Deletes one of the app's deploy hooks: its URL answers 404 from then on.

Access: **Admin** · destructive: needs `confirm`, idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `hook` | string | yes | The hook: its name or id (get_app lists them). |

### `add_environment`

Adds an environment that lasts to a Git app, like Add environment on its Environments tab: staging, qa and the like. It follows a branch (or the newest of the branches a pattern such as release/* matches), deploys on every push to it with the app's settings (build filters, ignored build step, Wait for checks), never expires, and has its own container, LAN port, domain (under the app's main one when domains are on), site name, variables (set_env_vars with its name as the scope) and database. Its first deploy starts at once.

Access: **Admin**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `name` | string | yes | The environment's name: lower-case letters, digits and '-', like staging. |
| `branch` | string | yes | The branch it follows, like staging, or a pattern like release/* (not the app's production branch). |
| `database` | string | no | What it gets for its database: none (none of its own), empty (an empty one of its own, the default) or copy (a copy of production's). |
| `site_name` | string | no | Its name under the sites' domain (inkwell-staging), when sites have a domain; empty for none. |

### `remove_environment`

Removes one of a Git app's environments, like Remove on its Environments tab: its container, images, volumes, own databases with their data, domain, and the app's variables scoped to it. Production isn't touched. Pass confirm with the environment's name.

Access: **Admin** · destructive: needs `confirm`

| Argument | Type | Required | What it is |
|---|---|---|---|
| `environment` | string | yes | The environment: its key (from list_environments) or number. |
| `confirm` | string | no | The environment's name (staging), repeated, to show it's meant. |

### `set_app_firewall`

Sets the app's firewall, as Save firewall on its Network tab does, and puts it at Cloudflare at once (the zones of its domains, as Gitberth's own rules: rules made in Cloudflare stay). Each argument left out keeps what the app has. block_countries: ISO codes (FR, US; T1 is Tor, XX unknown), [] for none. block_addresses and allow_addresses: addresses and ranges (203.0.113.7, 198.51.100.0/24, 2001:db8::/32), [] for none; allowed ones skip the blocks, the rate limit and under attack. rate_limit_requests 0 turns the rate limit off; with it, rate_limit_period (10, 60, 120, 300, 600 or 3600 seconds) and rate_limit_block (10, 60, 120, 300, 600, 3600 or 86400 seconds). Cloudflare's Free plan can't limit one domain's requests. Needs Gitberth's Cloudflare token to have Zone › Zone WAF › Edit and Zone › Config Rules › Edit. Returns the firewall and what happened at Cloudflare.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `block_countries` | array of strings | no | Countries to block, by ISO code. [] for none. |
| `block_addresses` | array of strings | no | Addresses and ranges to block. [] for none. |
| `allow_addresses` | array of strings | no | Addresses and ranges always let through. [] for none. |
| `rate_limit_requests` | integer | no | Requests a visitor may send in the period; 0 turns the rate limit off. |
| `rate_limit_period` | integer | no | The period the requests are counted over, in seconds. Default 10. |
| `rate_limit_block` | integer | no | How long a visitor over the limit is blocked, in seconds. Default 60. |
| `under_attack` | boolean | no | Cloudflare's under attack check for the app's domains: true or false. |

### `add_domain`

Serves the app on a domain through the Cloudflare Tunnel, as Add domain on its Domains card does: the tunnel's route and the DNS record are written in Cloudflare. Needs domains on in Settings, and a web port on the app. When the tunnel reaches apps through a host port, the app's web port is published on the host first (it may restart once).

Access: **Admin**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `hostname` | string | yes | The domain, like shop.example.com. |

### `remove_domain`

Takes a domain off the app, as Remove on its Domains card does: its route leaves the tunnel and the DNS record Gitberth added goes. The app keeps running. Pass confirm with the domain.

Access: **Admin** · destructive: needs `confirm`, idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `hostname` | string | yes | The domain to remove. |
| `confirm` | string | no | The domain, repeated, to show it's meant. |

### `set_main_domain`

Makes one of the app's domains its main one: the address Gitberth gives the app (VERCEL_URL and friends) with its next build, and the one uptime checks ask.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `hostname` | string | yes | One of the app's domains. |

### `protect_domain`

Puts one of the app's domains behind Cloudflare Access (visitors sign in with an emailed code; only Settings › Domains › Protection's addresses get in), or takes it out again. Anything that calls a protected domain without a browser can't any more.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `hostname` | string | yes | One of the app's domains. |
| `on` | boolean | yes | true to protect it, false to open it to everyone again. |

### `set_domain_redirect`

Turns a domain's www redirect on or off, as the switch under it on the Domains card does: on, the domain's other name (www.example.com for example.com, or example.com for www.example.com) gets a DNS record and a tunnel route to Gitberth's edge, which answers 308 to the domain with the path and query kept. Off, that route goes, and the DNS record if Gitberth added it. For a zone's apex and its www name; the other name must be free.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `hostname` | string | yes | One of the app's domains: the zone's apex (example.com) or its www name. |
| `on` | boolean | yes | true to redirect the other name here, false to stop. |

### `save_app_notes`

Saves how to sign in to an app, and anything its owner should know about it, on its Notes tab, where they find it later. Use it whenever you make or learn a key, a password or a first user while setting an app up: what's only in a chat or a terminal is lost. Its addresses are on the tab by themselves. Kept encrypted; no tool reads them back.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `details` | array of objects | no | What's needed to sign in, one by one: a key, a user name, a password. |
| `text` | string | no | Text for its notes, in Markdown: how to make another key, where its settings are. Added after what's there. No secrets in it: they go in details. |
| `replace_text` | boolean | no | true to put text in the place of what's there instead of after it. |

### `set_app_protection`

Sets who may open the app's domains, as Save protection on its Network tab does: mode off, password (Gitberth's edge asks visitors for it; nothing to set up outside Gitberth) or access (Cloudflare Access, an emailed code; needs Settings › Domains › Protection). applies is all (production and previews), previews or production; an app that isn't deployed from a repo has only production. A new password signs every visitor out; leave it out to keep the one the app has. Choosing one mode turns the other off. A protected domain always goes through Gitberth's edge.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `mode` | string | yes | off, password or access. |
| `applies` | string | no | all (production and previews, the default), previews or production. |
| `password` | string | no | A new password, at least 8 characters. Leave it out to keep the app's. |
| `days` | integer | no | How long a visitor stays signed in, in days (1 to 365). Default 30. |

### `make_share_link`

Makes a share link for a password-protected app, as Make a share link on its Network tab does: an address with a token (?_vercel_share=…) that lets whoever opens it in without the password, then goes on to the same address without the token. It works until it's revoked, or for the days given.

Access: **Admin**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `host` | string | no | One of its protected addresses (a domain, or a preview's). Default: its main one. |
| `days` | integer | no | How many days it lets anyone in (1 to 365). Leave it out for until it's revoked. |

### `revoke_share_link`

Revokes one of the app's share links, by its id (get_app_protection lists them): it lets nobody in any more, and whoever came in with it is signed out.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |
| `link` | integer | yes | The share link's id. |

### `get_bypass_secret`

The app's bypass secret for automation: a request with it in the x-vercel-protection-bypass header (or x-gitberth-protection-bypass) gets past the password; add x-vercel-set-bypass-cookie: true (or samesitenone) to get the visitor's cookie too. Null when it has none: make_bypass_secret makes one.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |

### `make_bypass_secret`

Makes the app's bypass secret, or makes it again: the old one stops working at once. Returns the new secret.

Access: **Admin**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `app` | string | yes | The app: its key, name or number. |

### `list_shared_variables`

Settings › Shared variables: each variable many apps use (its name, scope, value unless it's secret, whether it's for every app or the apps that picked it), and every app a change of them isn't live in yet, with what changed and how applying makes it live. Secret values are never returned.

Access: **Admin** · idempotent

No arguments.

### `set_shared_variable`

Adds or changes a shared variable (Settings › Shared variables), found by its name and scope, or removes it with remove. Only what's given changes; a new one needs a value. apps makes it the picked apps' only (exactly those). Nothing restarts unless apply is true: then every app it isn't live in yet gets it (a deploy for Git, upload and Compose apps, a recreate for any other). An app's own variable of the same name always wins.

Access: **Admin**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `name` | string | yes | The variable's name, like TZ or SMTP_HOST. |
| `value` | string | no | Its value; leave out to keep the saved one. |
| `scope` | string | no | Which deploys get it: all (the default), production or previews. |
| `secret` | boolean | no | Masked everywhere and kept out of logs (always for a name or value that looks secret). |
| `build_time` | boolean | no | Also passed to builds of Git, upload and Compose apps. |
| `every_app` | boolean | no | Every app gets it; false: only the apps that pick it. |
| `apps` | array of strings | no | The apps that pick it (keys, names or numbers), exactly these: it's then for these apps only. |
| `remove` | boolean | no | Remove it instead: no app gets it any more once that's applied. |
| `apply` | boolean | no | Make the change live in every app it isn't live in yet. |

### `set_notifications`

Chooses what Settings › Notifications sends to its destinations (where they go is set by a person, with their addresses and tokens). Only what's given changes.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `deploy_failed` | boolean | no | When a deploy fails. |
| `deploy_succeeded` | boolean | no | When a deploy succeeds. |
| `crashed` | boolean | no | When an app crashes. |
| `unhealthy` | boolean | no | When a health check fails (and passes again). |
| `down` | boolean | no | When an uptime check finds an app down (and back up). |
| `brought_back` | boolean | no | When Gitberth brings back an app that stopped by itself (and when it stops trying). |
| `certificate_expiring` | boolean | no | When a domain's certificate is about to expire. |
| `token_expiring` | boolean | no | When a token Gitberth uses is about to expire or is refused. |
| `disk_low` | boolean | no | When Docker's disk gets full (and has room again). |
| `backup_failed` | boolean | no | When an automatic backup fails (and works again). |
| `update_available` | boolean | no | When a new version of Gitberth, or a newer image of an app set to Tell me, is out (and how Gitberth's own update went). |
| `high_usage` | boolean | no | When an app's CPU or memory stays above its health alert's line (and is back under it). |
| `unhealthy_restarted` | boolean | no | When Gitberth restarts an app Docker says is unhealthy (and when it stops trying). |
| `job_failed` | boolean | no | When a scheduled command fails (and passes again). |
| `logs_failed` | boolean | no | When sending logs to a destination of Settings › Logs fails for 10 minutes (and works again). |
| `errors_after_deploy` | boolean | no | When the share of server errors (5xx) on an app's domains jumps in the 10 minutes after a deploy. |
| `previews` | boolean | no | About previews' deploys too. |

### `set_update_settings`

Changes Settings › Updates: how often apps' images are checked for updates, when automatic updates run (in Gitberth's time zone), the policy new image apps start with, and the base image updates new Git and uploaded apps start with. Only what's given changes.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `check_every_hours` | integer | no | Check every this many hours (1 to 168). |
| `automatic_window` | string | no | Automatic updates run between these times, like 03:00-05:00. |
| `default_policy` | string | no | New apps from an image: off (when I ask), notify (tell me) or auto. |
| `default_base_images` | string | no | New Git and uploaded apps: what a new build of a base image their image was built from does: rebuild, notify (tell me) or off. |

### `set_uptime_settings`

Changes how often every app is checked from outside (Settings › Uptime and status page). An app's own check is turned on or off with update_app_settings.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `interval_seconds` | integer | yes | Check every this many seconds (30 to 900). |

### `set_status_page`

Changes the public status page (Settings › Uptime and status page): on or off, its title and description, which apps it lists, whether it shows response times, and the host name it's served on through the tunnel. Only what's given changes.

Access: **Admin** · idempotent

| Argument | Type | Required | What it is |
|---|---|---|---|
| `enabled` | boolean | no | Serve the status page (on the LAN at /status, and on its host name). |
| `title` | string | no | Its title. |
| `description` | string | no | A short description under the title; empty for none. |
| `apps` | array of strings | no | The apps it lists (keys, names or numbers); an empty list for every app with uptime checks. |
| `response_times` | boolean | no | Show each app's response time. |
| `host` | string | no | The host name it's served on through the tunnel, like status.example.com; empty for none. |

### `create_mysql_server`

Sets up a MySQL or MariaDB server for apps' databases, as Settings › Databases' Create a MySQL server and Create a MariaDB server do: an app called mysql or mariadb (or a free variant) running mysql:8.4@sha256:2eefa37102820b382a2655dd5f0d3c237dc9e7101881cf8606f0552b134676ac or mariadb:11.4@sha256:a106fece95d9c406df814614fb6c7922df0687a04b38810c794223e12758eca0 (pinned by digest), on Gitberth's network with no published port, its root password a secret variable. New databases of its kind go on it when no other server was chosen; list_databases says whether there is one.

Access: **Admin**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `kind` | string | yes | mysql or mariadb. |
| `wait` | boolean | no | Wait for it to be set up (pulled, created and checked), up to 10 minutes. |

### `create_mongodb_server`

Sets up a MongoDB server for apps' databases, as Settings › Databases' Create a MongoDB server does: an app called MongoDB (container mongodb, or a free variant) running mongo:8.0@sha256:409c6c0c62512e19f2b24460e17d5114ed147d555ef4b782d72c902cb816c81c (pinned by digest), on Gitberth's network with no published port, authentication on with an admin of Gitberth's (root) whose password is a secret variable. New MongoDB databases go on it when no other server was chosen; list_databases says whether there is one.

Access: **Admin**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `wait` | boolean | no | Wait for it to be set up (pulled, created and checked), up to 10 minutes. |

### `create_postgres_server`

Sets up a Postgres server for apps' databases, as Settings › Databases' Create a Postgres server does: an app called postgres (or a free variant) running postgres:18, on Gitberth's network with no published port, its password a secret variable. New databases go on it when no other server was chosen. Templates that need Postgres need one, and so does add_database's Postgres; list_databases says whether there is one.

Access: **Admin**

| Argument | Type | Required | What it is |
|---|---|---|---|
| `wait` | boolean | no | Wait for it to be set up (pulled, created and checked), up to 10 minutes. |

<!-- tools:end -->

## Upload a folder or an archive

`POST /api/v1/apps/<name>/upload` sends an uploaded app a new version, or makes one: it isn't a tool, since it carries a
file. The body is a form upload with the archive as `file` (a `.zip`, `.tar`, `.tar.gz` or `.tgz`, up to 2 GiB), checked
and unpacked as New app's **Upload a folder** does (see [What an upload can hold](../guides/deploy-a-folder.md#what-an-upload-can-hold)).

```bash
curl -X POST -H "Authorization: Bearer $GITBERTH_TOKEN" -F file=@site.zip \
  http://192.168.50.10:8080/api/v1/apps/gb-site/upload
```

- **An uploaded app's name or key** takes a new version, deployed at once. It needs **Operate** for an app that runs one
  container, and **Admin for a Compose app's new version**: its Compose file runs as it's written, and could give its
  services the host's folders or Docker's socket. An Operate token is refused with 403 there, and the refusal is in the
  audit log. A new version never changes what kind of app it is: a Compose file in an upload for an app that runs one
  container is built as that one container. Another kind of app (a Git app, an image app) is refused with 409.
- **A name no app has** makes that app from the upload, as New app would (its most likely app, with New app's
  defaults), and deploys it. It needs **Admin**, as `create_app` does. One Gitberth can't tell how to build is refused
  with 400, saying what would make it work.
- `?wait=true` follows the deploy for up to 10 minutes and returns how it ended, as a tool's `wait` does.

The answer is `{"app", "key", "created", "deployment_id", "upload": {"name", "sha", "size"}, "message"}`, with `deploy`
in place of `deployment_id` when it waited. A refused upload is `{"error": "…"}` with 400, saying why (a path that leaves
its folder, a link outside it, a file over the limits).

## Sites

[Sites](../guides/sites.md) have endpoints of their own under `/api/v1/sites`. They aren't tools, since an upload carries a
file. Each needs the sites to have a domain (chosen on the **Sites** page or in **Settings › Sites**); without one, an upload
is refused with 409.

| Request | Access | What it does |
|---|---|---|
| `GET /api/v1/sites` | Read | The sites, newest change first, 50 a page: `?search=` for names that contain it, `?page=`, `?page_size=` (up to 500), `?sort=changed`, `name`, `serves` (by size, apps last) or `expires`, and `?dir=asc` or `desc`. The answer is `{"domain", "domains", "total", "page", "page_size", "sites": [...]}`: `domain` is the default, `domains` every one the sites live under, the default first. |
| `GET /api/v1/sites/<name>` | Read | One site, and every version Gitberth keeps of it: `{"site", "versions": [{"id", "sha", "file", "size", "files", "by", "at", "current"}]}`. |
| `POST /api/v1/sites` | Operate | A new site from the archive in `file`, named after the file (with a short tag when that name is taken) or with a random name of 4 hex digits, as the Sites page's **New sites' names** says, or `?name=my-site`. It goes under the default domain, or `?domain=example.org`, one of the sites' domains (a name given with one, `?name=blog.example.org`, says it too). |
| `POST /api/v1/sites/<name>` | Operate | That site's new version; a new site with that name when there's none. |
| `POST /api/v1/sites?replace=<address>` | Operate | A new version of the site at that address, as an earlier answer gave it (`3fa9.example.net`, or `https://3fa9.example.net`). Never a new site: `404` when it's gone (deleted, or at the end of its time to live). |
| `POST /api/v1/sites/<name>/rollback?version=<id>` | Operate | The site serves that version again. |
| `POST /api/v1/sites/<name>/move?domain=<domain>` | Operate | The site goes under another of the sites' domains, keeping its name: its address moves at once. |
| `DELETE /api/v1/sites/<name>` | Operate | A site of files goes with its versions; an app's site name comes off (the app stays). Sites of files also go by themselves at the end of their [time to live](../guides/sites.md#time-to-live). |

```bash
curl -X POST -H "Authorization: Bearer $GITBERTH_TOKEN" -F file=@site.zip \
  http://192.168.50.10:8080/api/v1/sites/my-site
```

An upload's answer is `{"site", "created", "unchanged", "deployment_id", "message"}`. Its `site` is
`{"name", "domain", "address", "kind", "app", "version", "versions", "created_at", "updated_at", "visited_at", "expires_at"}`:
`kind` is `files` or `app`, `domain` is the one it's under, `address` is `https://my-site.example.net`, and `version` is
the one it serves.
`visited_at` is its last visit, as Gitberth's edge noted it (left out before the first), and `expires_at` is when it
goes at the end of the sites' [time to live](../guides/sites.md#time-to-live) (left out for an app's site name, or with
no limit). `unchanged` is true when the upload held what the site serves already.

An upload that's a project (a `package.json`, a `Dockerfile`…) becomes an app with the site's name, as an upload to
`/api/v1/apps/<name>/upload` does: that needs **Admin**, and is refused with 400 for a token without it. `?wait=true` waits
for the app's first deploy, and the answer has `deploy` with how it ended. A folder with no `index.html` and nothing to
build is served with [a list of its files](../guides/sites.md#a-folder-without-an-indexhtml), and `message` says so. An
upload with no files to serve is refused with 400; a name that can't be a site's, or that's taken, with 400 or 409.

## The token, and an app's variables

Two reads the [`gitberth` command line](../guides/cli.md) uses, open to any script. They aren't tools, so an AI agent over
MCP is never handed a secret value by them.

| Request | Access | What it does |
|---|---|---|
| `GET /api/v1/whoami` | Read | The token itself: `{"token", "access", "user", "role", "expires_at", "version", "address"}`, its name and access, the person it belongs to and their role, when it expires (left out when it doesn't), and Gitberth's version and address. |
| `GET /api/v1/apps/<name>/env` | Read | The app's variables as a deploy gets them: `?environment=production` (the default) or `preview` (a Git app's previews). Its own (a Production or Preview value wins over one for every deploy, and an empty one isn't set), then the [shared variables](../guides/environment-variables.md) that reach it, less the names it sets itself. The answer is `{"app", "key", "environment", "secrets", "variables": [{"name", "value", "secret", "build_time", "from"}]}`, `from` being `app` or `shared`. A secret one (marked secret, or secret by its name or value, like a URL with a password) comes by name only, its `value` null. |
| `GET /api/v1/apps/<name>/env?secrets=true` | Admin | The same with the secret ones' values. A Read or Operate token is refused with 403, and so is a Viewer's. Every such read is in the [audit log](../guides/audit-log.md) under the token's name, with the variables' names and never their values (`app.env.secrets.read`), and so is a refusal. |

```bash
curl -s -H "Authorization: Bearer $GITBERTH_TOKEN" "http://192.168.50.10:8080/api/v1/apps/orders-api/env?environment=preview"
```

An app that isn't deployed by Gitberth (an image, a container made by hand) has its container's own variables, for
production only.

## Related

- [The command line](../guides/cli.md): `gitberth deploy`, `env pull`, `logs`, `promote`, `rollback` and `ls`, with an API token.
- [AI agents and the API](../guides/ai-agents.md): making a token and connecting Claude Code, VS Code, Cursor, Claude Desktop or a script.
- [Gitberth settings](gitberth-settings.md#ai-agents-and-api): the **AI agents and API** section.
- [Audit log](../guides/audit-log.md): what every token did.
