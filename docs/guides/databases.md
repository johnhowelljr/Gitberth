# Databases

An app can have a Postgres, [MySQL or MariaDB](#mysql-and-mariadb) or [MongoDB](#mongodb) database, a Redis or
[file storage](#file-storage) of its own, added from its page, like a database integration on Vercel. Gitberth makes the database and its login, and puts
the connection string in a variable the app reads, such as `DATABASE_URL`. Each [preview](previews.md) gets its own, empty
or a copy of production's, and loses it when it goes. An app on a [Proxmox server](proxmox-servers.md) gets its own there
instead: a container of its own beside the app's, at its own address on your LAN (see [Its databases](proxmox-servers.md#its-databases)).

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
2. Choose **Postgres**, **MySQL**, **MariaDB**, **MongoDB** or **Redis**. For Postgres, MySQL, MariaDB and MongoDB, choose
   the **Server** (the default is chosen).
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

## Vercel KV and Upstash code on a Redis

An app's Redis on this host also answers [Upstash's REST API](https://upstash.com/docs/redis/features/restapi), the way
Vercel KV gave it, so code written for `@vercel/kv` or `@upstash/redis` runs unchanged: `kv.get(...)`,
`Redis.fromEnv()`, pipelines and `multi()` transactions. Besides `REDIS_URL`, the app gets:

| Variable | What it holds |
|---|---|
| `KV_REST_API_URL`, `UPSTASH_REDIS_REST_URL` | `http://kv.gitberth.internal`, Gitberth's KV stand-in |
| `KV_REST_API_TOKEN`, `UPSTASH_REDIS_REST_TOKEN` | A token that reads and writes the app's Redis, and no other |
| `KV_REST_API_READ_ONLY_TOKEN` | A token that only reads: Redis's own list of commands decides what writes, and those are refused with `NOPERM` |
| `KV_URL` | The same `redis://` URL as `REDIS_URL` |

They follow the same rule as `REDIS_URL`: each deploy sets them over values of the same names on the **Environment** tab
or in GitHub, masked in the log (the address isn't a secret). A name one of the app's databases already uses is left to
it. Each preview's own Redis gets tokens of its own.

The stand-in is one container for the whole Gitberth, `gitberth-kv`, made from Gitberth's own image the first time an
app's Redis needs it and removed when no app has a Redis. It's reached only on Gitberth's network, runs as nobody with a
read-only filesystem, and holds no token: it reads a file Gitberth writes (`/data/kv/tokens.json`) that holds each
token's fingerprint and its Redis's password locked with the token, so only a request that brings the token opens it.
Gitberth keeps the tokens with its other secrets.

Limits:

- Subscriptions and streaming (`subscribe`, `monitor`) aren't served, and neither are commands that would change the
  connection the stand-in shares (`select`, `auth`, a `multi` outside a transaction request).
- Commands that wait for something to happen are refused, for every token: `blpop`, `brpop`, `brpoplpush`, `blmove`,
  `blmpop`, `bzpopmin`, `bzpopmax`, `bzmpop`, `wait`, `waitaof`, and `xread` or `xreadgroup` with `BLOCK`. Ask again
  instead, or use `REDIS_URL` for them.
- A request has 30 seconds from its turn: its body, its commands and its answer. One that takes longer is answered `504`
  (or, once its answer has started, cut off).
- One Redis gets 8 requests at once (its two tokens together), and up to 64 more wait their turn for 10 seconds at most;
  past that the answer is `429`. Every app's Redis has turns of its own, so one app's requests never hold up another's.
- A request may carry 16 MiB, and its answers may hold 16 MiB and 100,000 items in all (a value of up to 16 MiB); a
  bigger one is answered `400` with an error, and nothing of it is sent. Answers are sent as they're written.
- The stand-in may use 256 MiB and 1 CPU, for every app together. The requests in flight may hold 96 MiB between them
  (their bodies, as they come, and answers), and one Redis's requests 24 MiB of that; one past either is answered `503`,
  and goes when it asks again.
- One container may hold 128 connections to the stand-in at once; one more is answered `503` and closed. A connection
  that sends no request is closed after 10 seconds, and so is one left idle that long between requests.
- An app [moved in](move-in.md) from Vercel or Upstash starts with an empty Redis: the data at Upstash isn't copied.

## File storage

An app can have file storage of its own too, like Vercel Blob or an S3 bucket: in **Settings › Databases**, pick **File
storage** and click **Add file storage**. Gitberth gives the app a bucket of its own (`<app>-files`) on its file storage
server and a key that reaches only that bucket, and sets the variables S3 clients read, so the AWS SDK (and any other S3
client) works with it as it is:

| Variable | What it holds |
|---|---|
| `S3_ENDPOINT`, `AWS_ENDPOINT_URL_S3` | The server's address on your LAN, such as `http://10.1.1.80:7070` |
| `S3_REGION`, `AWS_REGION` | `us-east-1` (the server takes requests signed for any region, `auto` too) |
| `S3_BUCKET` | The app's bucket |
| `S3_ACCESS_KEY_ID`, `AWS_ACCESS_KEY_ID` | Its key's ID |
| `S3_SECRET_ACCESS_KEY`, `AWS_SECRET_ACCESS_KEY` | Its key's secret, masked in the log |
| `S3_FORCE_PATH_STYLE` | `true`: address the bucket as `<endpoint>/<bucket>/<file>` |

With the AWS SDK for JavaScript:

```js
import { S3Client, PutObjectCommand } from "@aws-sdk/client-s3";

const s3 = new S3Client({
  endpoint: process.env.S3_ENDPOINT,
  region: process.env.S3_REGION,
  forcePathStyle: process.env.S3_FORCE_PATH_STYLE === "true",
  credentials: { accessKeyId: process.env.S3_ACCESS_KEY_ID, secretAccessKey: process.env.S3_SECRET_ACCESS_KEY },
});
await s3.send(new PutObjectCommand({ Bucket: process.env.S3_BUCKET, Key: "photos/cat.jpg", Body: file }));
```

They follow the same rule as a database's variable: each deploy sets them over values of the same names on the
**Environment** tab or in GitHub (an app that used `AWS_ACCESS_KEY_ID` for something else gets Gitberth's), and a name one
of the app's databases already uses is left to it. An app has one file storage; each [preview](previews.md) gets an empty
bucket of its own, deleted with the preview.

The address is this host's LAN address (**Settings › Network › LAN address of this host**) and the server's port,
because a presigned URL is signed for the address the app used: the app and the browsers its presigned URLs go to both
reach the server there. Uploads in parts, presigned URLs (to read or to upload from a browser) and requests from web
pages on other addresses (CORS) all work.

### Anyone can read its files

Turn on **Anyone can read its files** under the bucket to let anyone on your LAN read a file without a key, at the
server's address, the bucket and the file's name (`http://10.1.1.80:7070/photos-files/cat.jpg`): for images a page
shows, say. Nobody can list the bucket or write to it that way. Turn it off and only the app's key and the presigned URLs
it makes read its files again. The app isn't deployed for either.

### The file storage server

**Settings › Databases** shows the server, `gitberth-storage`: an S3-compatible server (Versity S3 Gateway, pinned to its
version's digest) that Gitberth makes when the first app gets file storage and keeps running, made again after an update
or a restore. Its files are in the volume `gitberth-storage-data`; it's on Gitberth's network as
`storage.gitberth.internal` and published on your LAN at its port, 7070 unless that one was taken. Its own key and its
admin commands never leave Gitberth: each app's key is made with access to its own bucket alone, and can't make others.
It's one of Gitberth's helpers, so it isn't listed with the apps.

A bucket whose app was deleted with its data kept is listed there under **No app**, with what it holds: **Delete**
deletes it and its files.

### Backups

A backup holds **File storage** under Gitberth's data, ticked: every app's files. Restoring everything brings them back
as they were. Restoring one app from a backup brings back its own bucket, its files and its key (and **Anyone can read its
files**, when it was on); a copy of the app gets a bucket and a key of its own, with the files. A backup without **File
storage** brings an app back with its bucket empty.

Limits:

- Public files are reached on your LAN only, at the server's address: the server has no address on the internet of its
  own (put a domain's route to its port yourself if you need one).
- An app on a [Proxmox server](proxmox-servers.md) can't have file storage yet, and an app with file storage can't move
  to a server until it's removed.
- A container on its own LAN address (macvlan) can't reach this host's own address, so it can't reach the server.
- The server keeps files on a plain folder of the volume: there's no quota per app, and its size is what the disk has.
- [Moved in](move-in.md) from Vercel or Netlify, Vercel Blob's and Netlify Blobs' files don't come over: the app starts
  with an empty bucket, and its code has to talk to S3 instead of the old store's API.

## MySQL and MariaDB

An app can have a MySQL or MariaDB database of its own too, as it has a Postgres one: in **Settings › Databases**, pick
**MySQL** or **MariaDB**, check the **Server** and the **Variable**, then **Add database**. Gitberth makes a database and a
user of the same name on that server (the app's slug with each `-` an `_`, 32 characters at most), with a strong password,
and gives the user every right on that database and on nothing else (`GRANT ALL ON shop.*`): it sees no other app's
database. In a grant, `_` and `%` in a database's name are wildcards (`my_shop.*` would also reach `myxshop`), so
Gitberth escapes them (`` GRANT ALL ON `my\_shop`.* ``). Databases an older Gitberth made had their names as patterns:
after the update, once each server can be reached, Gitberth gives each app's and preview's user a grant on its database's
name alone and takes the pattern's away, once, and says so in its log. Apps on a [Proxmox server](proxmox-servers.md)
can't have one yet.

The app gets its connection string in its variable, `DATABASE_URL` unless you type another, as `mysql://` (MariaDB's too:
its clients read the same URL). An app's first MySQL or MariaDB database gives MySQL's parts beside it, as MySQL's images
and many frameworks read them, unless another of its databases' variables has the name:

| Variable | What it holds |
|---|---|
| `DATABASE_URL` (or the one you chose) | `mysql://shop:password@mysql:3306/shop` |
| `MYSQL_URL` | The same URL |
| `MYSQL_HOST`, `MYSQL_PORT` | The server's name on Gitberth's network, and `3306` |
| `MYSQL_USER`, `MYSQL_PASSWORD`, `MYSQL_DATABASE` | The app's user, its password, and its database |

They're set as Postgres's are: on every deploy, over the **Environment** tab's and the repo's values of those names, masked
in the log. What reads them:

| Framework | What it reads |
|---|---|
| Prisma, Node's `mysql2`, Drizzle, Django with `dj-database-url` | `DATABASE_URL` as it is |
| Rails 7.2 and later | `DATABASE_URL` as it is (older Rails want `mysql2://`: give it its own variable on the **Environment** tab) |
| Laravel | `DB_URL` (11 and later) or `DATABASE_URL` (10 and before), with `DB_CONNECTION=mysql`: add the database in `DB_URL`, and set `DB_CONNECTION` on the **Environment** tab |

MySQL 8.4 signs users in with `caching_sha2_password`; a client that doesn't know it (very old ones) can't sign in.
MySQL keeps a binary log, so an app's user makes a stored function only when it's declared `DETERMINISTIC`, `NO SQL` or
`READS SQL DATA`, as on any MySQL.

### MySQL and MariaDB servers

**Settings › Databases** lists the MySQL and MariaDB containers on this host (`mysql`, `mariadb`, Percona's) and whether
Gitberth can use each: it runs, it's on Gitberth's network, and Gitberth signs in to it as `root` inside its container,
with the root password its settings give (`MYSQL_ROOT_PASSWORD` or `MARIADB_ROOT_PASSWORD`). One whose root password is
random, or in a file, says so and isn't used. Each kind has its own **Default** server.

### Create a MySQL or MariaDB server

Click **Create a MySQL server** or **Create a MariaDB server**. Gitberth pulls the long-term release, pinned by its digest
(`mysql:8.4` or `mariadb:11.4`), and makes an app of it, as **Create a Postgres server** does: container `mysql` or
`mariadb`, on Gitberth's network by that name, nothing published, its data on a named volume, a generated root password
kept as a secret variable, and updates that only tell. It becomes its kind's default unless you chose one before.

### Backups, previews and Import data

- **Backups** save a MySQL or MariaDB server a database at a time: its accounts first (each user, its password as the
  server keeps it, and its grants), then each app's database dumped with `mysqldump --single-transaction --routines
  --triggers --events` (or `mariadb-dump`) signed in as that app's own user, never as `root`. A restore of the server,
  whole or ticked on its own (as it was or as a copy), makes its accounts again, then loads each database back as its own
  user, so nothing in a dump can reach past its own database; a database no app has is saved and loaded as `root`. Each
  account gets its saved password back after. Restoring one app from a backup brings its database back the same way,
  what the database held here kept first in a file under `dumps/` in Gitberth's data folder. An older Gitberth refuses
  such a backup rather than restore part of it. A backup made before this saved the server whole: restore the server
  from it, as before.
- **Previews** get their own, empty or a copy of production's, as for Postgres: production read as its own user, the copy
  written as the preview's.
- **Import data** takes a `mysql://` connection string (TLS unless it says `?ssl-mode=DISABLED`) or an uploaded `.sql` or
  `.sql.gz` from `mysqldump`, loaded as the app's own user. As imports into a managed MySQL go: each `DEFINER` clause is
  taken out (its views, triggers and routines become the app's user's), statements only `root` may run (`SET
  @@GLOBAL.GTID_PURGED`, `SQL_LOG_BIN`, `CHANGE MASTER`, any `SET GLOBAL`) are left out, and a dump of one database made
  with `--databases` goes into the app's. All of it is said after the import. The client loads it in its binary mode, so
  no client command in the file (`system`, `source`) ever runs. A file that holds more than one database is refused.
- **Move in** copies a MySQL database from the old host (PlanetScale, Railway, a `mysql://` variable) onto a MySQL server
  here or a new one, and points every variable that held it at the new one, without its TLS options. An app whose code
  uses PlanetScale's serverless driver (`@planetscale/database`) can't reach a plain MySQL, which speaks MySQL's own
  protocol, not HTTP: its review suggests **Leave it where it is**.

## MongoDB

An app can have a MongoDB database of its own too: in **Settings › Databases**, pick **MongoDB**, check the **Server** and
the **Variable**, then **Add database**. Gitberth makes a user named after the app (the app's slug with each `-` an `_`)
and keeps it in a database of the same name, with a strong password and one role, `readWrite` on that database and nothing
else: it can't read, write or even list another app's data. The database itself comes to be with the first thing the app
writes in it. Apps on a [Proxmox server](proxmox-servers.md) can't have one yet.

The app gets its connection string in its variable, `DATABASE_URL` unless you type another:

```
mongodb://shop:password@mongodb:27017/shop?authSource=shop
```

An app's first MongoDB database also puts the same URL in `MONGODB_URI` and `MONGO_URL` (and in `DATABASE_URL` when you
chose another name), the names MongoDB's drivers, Mongoose and Prisma read, unless another of its databases' variables has
the name. They're set as Postgres's are: on every deploy, over the **Environment** tab's and the repo's values of those
names, masked in the log. The URL names the app's database, so `client.db()` and Mongoose use it as they are; code that
names another database itself (`client.db("other")`) gets refused there, since the app's user reaches its own alone.

### MongoDB servers

**Settings › Databases** lists the MongoDB containers on this host (`mongo`, `mongodb/mongodb-community-server`,
`bitnami/mongodb`) and whether Gitberth can use each: it runs, it's on Gitberth's network, authentication is on, and its
settings give its admin (`MONGO_INITDB_ROOT_USERNAME` and `MONGO_INITDB_ROOT_PASSWORD`, or Bitnami's
`MONGODB_ROOT_PASSWORD`), who may make users. Gitberth signs in as that admin inside the server's container only to make
and drop apps' databases and users and to read their sizes. A server without authentication isn't used: every app could
read every other's data there.

### Create a MongoDB server

Click **Create a MongoDB server**. Gitberth pulls `mongo:8.0`, MongoDB's supported major line, pinned by its digest, and
makes an app of it, as **Create a Postgres server** does: container `mongodb`, on Gitberth's network by that name, nothing
published, its data on a named volume, authentication on with an admin of Gitberth's (`root`) whose generated password is
kept as a secret variable, and updates that only tell. It becomes the default unless you chose one before. MongoDB is
under the SSPL: Gitberth runs MongoDB's own image, unmodified, as a container of its own.

### MongoDB's backups, previews and Import data

- **Backups** save a MongoDB server a database at a time: its apps' users first (each one's name, password and database),
  then each app's database as a gzipped archive, `mongodump --archive --gzip` signed in as that app's own user, never as
  the admin. A restore of the server, whole or ticked on its own (as it was or as a copy), makes each user again, then
  restores each archive with `mongorestore` signed in as its own user, taking only that database's collections: nothing
  in an archive can reach past its own database. A database no app has is saved and restored as the admin; users someone
  made by hand in it aren't saved. Restoring one app from a backup brings its database back the same way, what the
  database held here kept first in a file under `dumps/` in Gitberth's data folder. An older Gitberth refuses such a
  backup rather than restore part of it.
- **Previews** get their own, empty or a copy of production's, as for Postgres: production dumped as its own user, the
  copy restored as the preview's.
- **Import data** takes a `mongodb://` connection string, or Atlas's `mongodb+srv://` one (its SRV and TXT records are
  looked up as a driver does), with the database to copy after the host; one that names none copies the one database its
  user has there. Its options (`tls`, `authSource`, `replicaSet`…) are used as they are. Or upload an archive of one
  database from `mongodump --db shop --archive` (`.archive`), gzipped with `--gzip` or not (`.gz`, `.agz`): it's restored as
  the app's user, its collections renamed into the app's database. An archive that holds more than one database is refused.
- **Move in** copies a MongoDB from the old host (Atlas, Railway, a `mongodb://` variable) onto a MongoDB server here or a
  new one, named as the old database was when that name is free, and points every variable that held it at the new one,
  without the options a server here refuses (`tls`, `ssl`, SRV's, `replicaSet`, `authSource`: its own now).

## What you see

- **Settings › Databases** on the app lists each database: Postgres or Redis, its name, its server, its size (the
  database's for Postgres, the memory it holds for Redis), its variable, and when Gitberth made it. A Redis shows its
  **REST API** too, with the variables Gitberth sets for it. **Copy connection string** copies the URL with its password;
  the page never shows it.
- The **Environment** tab lists the variables under **Set by Gitberth from its databases**, with where each comes from.
  For an app that isn't a Git or Compose app, its row in the environment says **Set by Gitberth**, and isn't edited there.
  For a Git or Compose app, a value of the same name above says **Replaced by Gitberth**; for a Compose app, so does one
  named like a part (`DATABASE_URL_HOST`), and the card lists each variable's parts.
- File storage shows its bucket, the server's address, its key's ID, what its files take and how many there are, and
  **Anyone can read its files**. **Copy variables** copies its variables as a `.env` file has them, secret key included.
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

File storage is removed with its files: its bucket, every file in it and its key go, once you type the bucket's name.

The app takes the change as it took the database: a deploy without a build, or a recreate. A database Gitberth didn't
make can only be removed with its data kept.

## Delete an app

Deleting an app lists its databases. Unless you tick **Also delete their data**, their data stays where it is (a Postgres
database on its server, a Redis's in its volume) and only Gitberth forgets them. Its previews' own databases always go,
with their previews. File storage kept that way keeps its files in its bucket while its key stops working; **Settings ›
Databases** lists the bucket under **No app**, where you can delete it.

**Forget…** (for an app whose container is gone or was renamed outside Gitberth) lets go of its databases the same way,
their data kept: its Redis's container goes with the record rather than run on with no app to look after it.

## Related

- [App templates](templates.md): apps that come with their database, made at install
- [Move in from another host](move-in.md): apps and their databases' data from Vercel, Heroku and others
- [Preview deployments](previews.md)
- [Environment variables](environment-variables.md)
- [App settings](../reference/app-settings.md#databases)
- [Gitberth settings](../reference/gitberth-settings.md#databases)
