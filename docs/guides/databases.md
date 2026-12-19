# Databases

An app can have a Postgres database or a Redis of its own, added from its page, like a database integration on Vercel.
Gitberth makes the database and its login, and puts the connection string in a variable the app reads, such as
`DATABASE_URL`. Each [preview](previews.md) gets its own, empty or a copy of production's, and loses it when it goes.
An app on a [Proxmox server](proxmox-servers.md) gets its own there instead: a container of its own beside the app's,
at its own address on your LAN (see [Its databases](proxmox-servers.md#its-databases)).

```mermaid
flowchart TD
    add["Settings, Databases: Add database"] --> kind{"Postgres or Redis?"}
    kind -->|"Postgres"| pg["A database and a role on the server, named after the app"]
    kind -->|"Redis"| redis["A Redis container of its own, with a volume"]
    pg --> pgvar["Its connection string in DATABASE_URL"]
    redis --> redisvar["Its connection string in REDIS_URL"]
    pgvar --> app{"What kind of app?"}
    redisvar --> app
    app -->|"Git or Compose"| deploy["A deploy without a build sets the variable"]
    app -->|"any other"| recreate["The container is recreated with it"]
    deploy -->|"previews on"| preview["Each preview gets its own: empty, or a copy"]
    preview --> dropped["Dropped when the preview goes"]
```

## Postgres servers

Gitberth puts each app's Postgres database on a Postgres server of this host: a container of a Postgres image
(`postgres`, `postgis`, `timescaledb`, `pgvector`…). **Settings › Databases** lists the ones it found, and says for each
whether Gitberth can use it:

| A server Gitberth can use | Why |
|---|---|
| Runs | Gitberth works on it inside its container. |
| Is on Gitberth's network (`gitberth`) | Apps reach it by its name there, such as `postgres`. |
| Lets Gitberth sign in as its superuser inside its container | Gitberth runs `psql` there as its `POSTGRES_USER` (else `postgres`). The official image trusts that local sign-in; with another, Gitberth passes its `POSTGRES_PASSWORD`. |

New databases go on the **Default** server. When Gitberth can use only one, it's the default by itself; with several, click
**Make it the default** on one. An app can still pick another when it adds a database.

### Create a Postgres server

With none yet, click **Create a Postgres server** in **Settings › Databases**. Gitberth pulls `postgres:18` and makes an
app of it, like [New app from a registry image](run-a-registry-image.md):

| What it gets | |
|---|---|
| Container | `postgres`, or the first free name after it (`postgres-2`) when that one is taken |
| Network | Gitberth's network, where apps reach it as `postgres` (its own name) |
| Ports | None published: only containers on its network reach it |
| Data | A named volume at the image's data path, `gb-postgres-postgresql` |
| Superuser password | Generated, kept as a secret variable, `POSTGRES_PASSWORD` |
| Updates | **Tell me**: a badge when there's a newer image. A database is never updated by itself. |

It shows in **Apps** like any other app, and becomes the default server unless you chose one before.

## Add a database to an app

1. Open the app's **Settings** tab and go to **Databases**.
2. Choose **Postgres** or **Redis**. For Postgres, choose the **Server** (the default is chosen).
3. Check the **Variable**: `DATABASE_URL` for Postgres and `REDIS_URL` for Redis unless you type another. When the app
   already has a value by that name, on its **Environment** tab or in the repo's GitHub variables, the field says so:
   Gitberth's value takes its place.
4. Click **Add database**.

![An app's Settings tab at Databases: its Postgres database with Copy connection string and Import data, its variable and where it's reached, and the row that adds another](../images/app-databases.webp)

| | Postgres | Redis |
|---|---|---|
| What Gitberth makes | A database and a role of the app's own, both named after the app (`website`, `orders_api`; `website_2` when the server has a `website` already). The role owns the database, and only it (and the server's superusers) may connect. The database starts as a copy of `template0`, which nobody connects to, so nothing another app put in `template1` is in it. | A container of the app's own, `gb-website_redis`, from `redis:8-alpine`, with a password, its data appended to a named volume of its own (`gb-website_redis-data`). |
| Where the app reaches it | The server's name on Gitberth's network | `website-redis` on Gitberth's network, a name no app can ever take |
| The variable | `postgres://website:<password>@postgres:5432/website` | `redis://:<password>@website-redis:6379` |

The app takes the variable the way it takes any change of its settings:

| App | How it gets it |
|---|---|
| A [Git app](deploy-from-github.md) | Every deploy sets it, over a value of the same name on the **Environment** tab or in GitHub. A deploy without a build makes the running app take it now; a stopped app gets it when it starts. It's masked in the deploy log, and the build gets it too, as a secret build value (for a framework that migrates while it builds). |
| A [Compose app](compose-apps.md) (a repo's, a pasted file's or a [template's](templates.md)) | As a Git app, in the project's `.env`, and in parts too (`DATABASE_URL_HOST`, `_PORT`, `_NAME`, `_USER`, `_PASSWORD`) for a file that wants them one by one: see [Use a database's parts](compose-apps.md#use-a-databases-parts). A service gets them where its file uses them. |
| Any other app: from a registry, a local image, made by hand, or a container already on the host | It's put in the container's environment by the change engine, which recreates it with its checks, as an edit on its **Environment** tab would. A container that isn't on Gitberth's network joins it first, so it reaches the database by name. |

Every app can have databases but Gitberth itself and its tunnel (the app's **Settings** tab has no **Databases** section for them). A preview's follow its parent's (see [Previews](#previews)),
and a container that Docker Compose made can't get one from here: Compose would undo the change to its environment.

> **Note**
> Gitberth never touches a database or role it didn't make. Its names never clash with one the server has, and only a
> database Gitberth made is ever dropped.

## What you see

- **Settings › Databases** on the app lists each database: Postgres or Redis, its name, its server, its size (the
  database's for Postgres, the memory it holds for Redis), its variable, and when Gitberth made it. **Copy connection
  string** copies the URL with its password; the page never shows it.
- The **Environment** tab lists the variables under **Set by Gitberth from its databases**, with where each comes from.
  For an app that isn't a Git or Compose app, its row in the environment says **Set by Gitberth**, and isn't edited there.
  For a Git or Compose app, a value of the same name above says **Replaced by Gitberth**; for a Compose app, so does one
  named like a part (`DATABASE_URL_HOST`), and the card lists each variable's parts.
- The **Overview** has a **Databases** card.
- The [audit log](audit-log.md) records each database added, removed, made for a preview or dropped with one, and each
  server set up, by name only: no password ever goes in it.

## Connect to a database

**Connect** gives the host, port, user, password and database of a database container, ready to copy, from your PC or
from another app. It works for any container Gitberth recognizes as one, whoever started it: Postgres (and PostGIS,
TimescaleDB, pgvector), MySQL and MariaDB, MongoDB, Redis (and Valkey, KeyDB, Dragonfly) and RabbitMQ. The user, password
and database come from the container's own settings, such as its `POSTGRES_USER`, `POSTGRES_PASSWORD` and `POSTGRES_DB`
(or Redis's `--requirepass`), with the image's defaults where it sets none.

1. Open the database's page and click **Connect** in the header. It's there while the database runs; the **Overview**'s
   **Addresses** card and the **Network** tab have it too.
2. **Connect to postgres** opens on the tab that reaches it:
   - **LAN**: **From any device on your network.** Use it for a database client on your PC. The host is the host's LAN
     address and the port its host port, like `192.168.50.10:5432`. A database reached at more than one address (its
     own LAN address too, say) has **Reach it at**, to pick one.
   - **Internal**: **From containers on gitberth.** Use it for another app. The host is the container's name, like
     `postgres`, on its own port. The line says which apps' settings name it already, like **Used by website.**
3. Copy what you need: **Host**, **Port**, **User**, **Password**, **Database**, or the **URL** that puts them together,
   like `postgres://postgres:…@postgres:5432/postgres`. The password shows as dots until **Show**; copying always copies
   the password itself.

When the database isn't published, the **LAN** tab says so (**postgres isn't published on the LAN.**, or that it's
published on the host only, where the LAN can't reach it) and offers **Publish on LAN**. From the header, that opens the
**Network** tab; on the **Network** tab, it picks the database's port and a free host port, and goes straight to the
change dialog (for a container Docker Compose manages, to the lines for its Compose file). See
[Publish a port on the LAN](networking.md#publish-a-port-on-the-lan). When it's on no shared network, the
**Internal** tab says to join `gitberth` under **Networks** on its **Network** tab first.

To connect another app, put the **Internal** URL in one of its variables on its **Environment** tab, such as
`DATABASE_URL`: the two must be on the same network, and every app Gitberth makes is on `gitberth`. A database added to
an app in **Settings › Databases** needs none of this: Gitberth sets the variable for it (see
[Add a database to an app](#add-a-database-to-an-app)).

## Import data

**Import data** copies another Postgres database into one of the app's: its tables and their rows, views, sequences and
functions, owned by the app's role. It's how an app's data comes over from another host, and
[Move in](move-in.md#databases) copies databases with it too. It's on each Postgres database of the app's on this host
(not on a Redis, and not on an app on a Proxmox server).

1. Open the app's **Settings** tab and go to **Databases**.
2. Click **Import data** on the database.
3. Under **From**, choose **Connection string** or **Upload a dump**, and give it (see below).
4. When the database already holds something, the dialog offers **Replace what's there**: turn it on to empty it first
   (see [Empty, or replace](#empty-or-replace)).
5. Click **Import** (**Replace and import**). It takes as long as the data does: the dialog stays until it's done.

It ends with one of three banners:

- **Copied**: everything went in.
- **Copied, with some things left out**: the lines under it are what the copy went on past (see
  [What was left out](#what-was-left-out)).
- **The copy didn't go through**, with why. **Back** goes back to the dialog to try again. When part of the data went in
  before it stopped, the message says so: import again with **Replace what's there** to start over.

While it runs, the app's databases can't be added or removed, and a deploy of the app waits for it. Each import is in
the [audit log](audit-log.md) (`app.database.imported`) with the source's host or the file's name, never a user or a
password.

### From a connection string

Paste the other database's connection string, like `postgres://shop:…@db.example.com:5432/shop`, as hosts give it.
Gitberth reaches it from this host and copies it with Postgres's own tools: `pg_dump` from the source into `pg_restore`,
inside the database's Postgres server, with nothing written in between.

- The connection string is used for this copy only: never saved, logged or shown.
- The connection is encrypted (`sslmode=require`) unless the string says otherwise: end it with `?sslmode=disable` for a
  server on your own network without TLS.
- The source has to answer from this host within 30 seconds, and can't run a newer Postgres than the server here: the
  `postgres:18` server Gitberth makes copies from any Postgres up to 18.
- An address that would be the server itself is refused: `localhost`, `127.0.0.1` or `0.0.0.0` in any spelling (`::1`,
  `0`, `2130706433`…), a name that resolves to one in the server's container, and the server's own name or address.
  Inside the server's container those are the server. Give the address the database is reached at from this host.

### From an uploaded dump

For a database Gitberth can't reach (one on a host's private network, say), make a dump where it is and upload it.

- **Choose a dump file…** sends the file to Gitberth's data folder, with its progress. Nothing is loaded until
  **Import**. An uploaded file waits an hour at most, and it's removed once it's loaded or failed. One left behind (a
  closed tab, a dropped connection) is removed after its hour, within ten minutes, and whenever Gitberth starts.
- It can be plain SQL (`.sql`), gzipped SQL (`.sql.gz`), or `pg_dump`'s custom format (`.dump` or `.backup`, from
  `pg_dump -Fc`) or tar format (`.tar`, from `pg_dump -Ft`). Gitberth tells them apart by their contents.
- Up to 2 GiB, as for every upload. A bigger database comes over by its connection string.
- It's loaded as the database's own role, never as the server's superuser: plain SQL by `psql` in its restricted mode,
  which doesn't run the file's own backslash commands, like `\!` or `\connect`, and the custom and tar formats by
  `pg_restore --no-owner --no-privileges`. So a file can do nothing the app's role can't.
- Plain SQL needs the `psql` in the server's container to be from the release of August 2025 or later (18, 17.6, 16.10,
  15.14, 14.19 or 13.22), which has that mode: Gitberth asks that `psql` its version before anything changes, and a load
  whose `psql` can't enter the mode after all stops before the file runs. An older one takes the custom and tar formats
  only.

For example, a dump made through a tunnel to the database on your computer:

```bash
pg_dump -Fc -d "postgres://shop:<password>@localhost:15432/shop" -f shop.dump
```

### Empty, or replace

Data goes into an empty database as it is. One that holds tables, views or sequences is refused unless **Replace
what's there** is on. Then:

1. Gitberth keeps a copy of what the database holds, in its data folder: `/data/dumps/<server>/<database>-<time>.dump`,
   the time in UTC, like `/data/dumps/postgres/shop-20261216T193512Z.dump`, in `pg_dump`'s custom format. Each
   **Replace** keeps a new one, and none is ever written over: a **Replace** that failed and the one you run again each
   keep their own. The message names the file. They stay until you delete them, and backups don't carry them. If that
   copy can't be kept, nothing is emptied.
2. The database is made again, empty, with the same name, role and password, so the app's connection string doesn't
   change.
3. The data goes in.

Only a database Gitberth made is ever emptied: one it took over takes data only while it's empty.

To put a kept copy back, copy it out of Gitberth's container on the host, then import it with **Upload a dump** and
**Replace what's there**:

```bash
docker cp gitberth:/data/dumps/postgres/shop-20261216T193512Z.dump .
```

To see the kept copies, and to delete one you no longer need:

```bash
docker exec gitberth ls -l /data/dumps/postgres
docker exec gitberth rm /data/dumps/postgres/shop-20261216T193512Z.dump
```

### What was left out

`pg_restore` and `psql` go on past an object they can't make, and the rest still goes in. Then the banner is **Copied,
with some things left out**, its message ends **without what pg_restore went on past below** (or `psql`, for plain SQL),
and each line under it is one such object, like:

- an extension only a superuser can make, like `pg_stat_statements`, and its comment;
- in plain SQL, a line that gives an object to a role this server doesn't have (`ALTER TABLE … OWNER TO …`; the object
  stays the database role's), or a command the restricted mode refuses.

Most apps never miss these. When one needs something listed, like an extension, make it in the database as the
server's superuser.

### What's refused

| The dialog says | Why |
|---|---|
| shop isn't empty: it holds 12 tables, views or sequences. Choose Replace what's there to empty it first… | Data goes only into an empty database, unless you replace what it holds. |
| shop is being deployed: import the data once its deploy is done… | Its release command could reach the database meanwhile. |
| Gitberth didn't make shop, so it never empties it… | **Replace what's there** is for a database Gitberth made. |
| That's shop's own connection string… | It would copy the database into itself. |
| localhost would be postgres itself… | Inside the server's container, `localhost` is the server. |
| db.example.com runs Postgres 19.1, newer than postgres's Postgres 18.1… | A server's `pg_dump` reads servers up to its own version. |
| Gitberth couldn't reach the source at db.example.com: … | It didn't answer from this host, or turned the sign-in away. When it has no TLS, add `?sslmode=disable`. |
| The file is larger than 2 GiB… | The most Gitberth takes in an upload: import it from its connection string. |
| postgres's psql is 16.4, which can't keep a SQL file's own commands from running… | Upload the custom format (`pg_dump -Fc`), or update the server. |
| The uploaded file is gone (it waits an hour at most)… | Upload it again. |

## Previews

Each preview of a Git app can get a database of its own, so its migrations and test data never touch production's.
Choose what in the app's **Settings › Previews**, under **Each preview's database**:

| Choice | Each preview gets |
|---|---|
| **None of its own** | No database. A variable that would give it production's database [stops its deploy](previews.md#productions-database), as before. |
| **An empty one** (the default) | A database and a role of its own on the same server, empty, so its migrations make their own tables. |
| **A copy of production's** | The same, with production's data copied in when it's made (`pg_dump` piped into `pg_restore`, inside the server's container, owned by the preview's role). For an app on a Proxmox server, `pg_dump` runs in production's Postgres container there and `pg_restore` in the preview's own (see [Previews on a Proxmox server](previews.md#on-a-proxmox-server)). |

> **Note**
> **A copy of production's** puts whatever production's database holds, people's personal data too, in every preview,
> which runs a pull request's code. Choose it only when everyone who can open a pull request may see that data.

A preview of a pull request from a fork gets an empty database even then, unless the app's **Forks' previews get
secrets** is on (see [Forks and secrets](previews.md#forks-and-secrets)). Turned off later, the copy a fork's preview has
is dropped at its next deploy and made again, empty.

Gitberth copies only a database the app may read itself: the app's own database (added as above), or the one a
`postgres://` URL names when that URL's own user and password sign in to the server, and that role owns the database, was
granted `CONNECT` on it, or is a superuser. A URL that doesn't (one pointed at another app's database in the repo's GitHub
variables, say) gets the preview an empty database instead, and its deploy log says why.

A preview gets its own database for a variable when:

- the app has a Postgres database of its own (added as above), for that database's variable; or
- production's value of a variable (on the **Environment** tab, or one of the repo's GitHub variables) is a
  `postgres://` or `postgresql://` URL whose host is a Postgres server on this host that Gitberth can use. So an app set
  up by hand, whose `DATABASE_URL` points at the shared `postgres`, gets previews with one switch.

A variable the app gives a value for **Previews** on its **Environment** tab is yours: Gitberth leaves it as it is.

The preview's database is named after production's and the preview, such as `website_pr_12` for pull request 12 of `website`,
and is made before the preview's first build. The preview's deploys set the same variable, pointing at it: the same URL
as production's, with the preview's own role, password and database (its query, such as `?schema=public`, stays). Two
variables that name the same database (Prisma's `DATABASE_URL` and `DIRECT_URL`) point at the same preview database, each
with its own query. An app with a Redis of its own gives each preview a Redis of its own too, empty. The preview's deploy
log says what it made.

When the preview goes (its pull request closed or merged, its branch deleted, it expired, or you removed it), its
database and role are dropped and its Redis removed, with their data. That holds while its first deploy is still making
them too: a database whose copy of production's data was cut short (the preview removed meanwhile, Gitberth restarted)
is dropped, and made again by the preview's next deploy if it stays.

## Remove a database

Click the bin (**Remove**) next to it, then choose, and click **Remove it** (or **Delete it**):

| Choice | What happens |
|---|---|
| **Keep the data** | The variable goes from the app. A Postgres database stays on its server as it is, with its role: Gitberth forgets it. A Redis's container goes, and its data stays in its volume. |
| **Delete the data** | The same, and the data goes for good: the Postgres database and its role are dropped (whoever is connected is disconnected), or the Redis's volume is removed. Type the database's name to confirm. |

The app takes the change as it took the database: a deploy without a build, or a recreate. A database Gitberth didn't
make can only be removed with its data kept.

## Delete an app

Deleting an app lists its databases. Unless you tick **Also delete their data**, their data stays where it is (a Postgres
database on its server, a Redis's in its volume) and only Gitberth forgets them. Its previews' own databases always go,
with their previews.

**Forget…** (for an app whose container is gone or was renamed outside Gitberth) lets go of its databases the same way,
their data kept: its Redis's container goes with the record rather than run on with no app to look after it.

## Related

- [App templates](templates.md): apps that come with their database, made at install
- [Move in from another host](move-in.md): apps and their databases' data from Vercel, Heroku and others
- [Preview deployments](previews.md)
- [Environment variables](environment-variables.md)
- [App settings](../reference/app-settings.md#databases)
- [Gitberth settings](../reference/gitberth-settings.md#databases)
