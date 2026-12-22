# Back up and restore

**Settings › Save and restore** saves everything this host runs in one file: Gitberth's settings and secrets, every app, the other containers, the data in their volumes and host folders, and the databases. The file is compressed and encrypted with a passphrase you choose. Bring back the apps you pick into any Gitberth (an app deleted by mistake, say), or restore all of it onto a fresh install, on this host or another: the apps run again once their repos are cloned and built.

To save one on a schedule, to a folder, a network share or an S3 bucket, see [Automatic backups](automatic-backups.md).

## What a backup holds

| What | How it's saved |
|---|---|
| Gitberth's data (always) | Its database (settings, apps, ports, domains, variables, deploy history), the keys its secrets are encrypted with, the Health, uptime and audit history, Compose apps' releases, and the sites' files. Copied from a consistent snapshot while Gitberth runs. |
| App logs (when ticked) | The apps' kept output ([App logs](logs.md)), under **Gitberth's data**. Left out unless you tick it, since it can be large. Restored with the whole backup, it replaces this Gitberth's logs; a restore of picked apps leaves the logs here as they are. |
| Apps | Their settings come with Gitberth's data. A Git or Compose app is built again from its repo, at the commit it ran; an app from an image is made again from its image. |
| Volumes | Their files. The containers that use a volume are paused for the moment its copy takes, then go on. |
| Host folders | A folder of the host a container mounts (`/srv/photos:/photos`), listed under that container: its files, copied the same way. One over 2 GiB is left unticked. Never Docker's socket, the host's system folders or Gitberth's own data ([more](automatic-backups.md#host-folders)). |
| Database servers | Postgres, MySQL, MariaDB and MongoDB are dumped with their own tools, which take a consistent copy while they keep serving. A Postgres server is saved a database at a time: its roles, then each database, dumped signed in as the database's owner when it can ([how it comes back](#how-a-postgres-server-comes-back)). A MySQL or MariaDB server is saved a database at a time too: its accounts, then each app's database dumped as that app's own user, and loaded back as it ([MySQL and MariaDB's backups](databases.md#backups-previews-and-import-data)). A MongoDB server is saved a database at a time as well: its apps' users, then each app's database as a gzipped `mongodump` archive made as that app's own user, and restored as it ([MongoDB's backups](databases.md#mongodbs-backups-previews-and-import-data)). Their own data volumes aren't copied: the dump is. |
| Other containers | cloudflared, a container started by hand, an app's Redis: everything `docker inspect` says about them (image, command, environment, ports, volumes, networks, restart policy). |
| Images only this host has | Saved whole, so their apps can come back. An image from a registry is pulled again instead. |
| Apps on a Proxmox server | Their volumes' files, their own Postgres's dump and their own Redis's files, read on the server through Gitberth's agent ([more](#apps-on-a-proxmox-server)). |

Never saved: Gitberth's own container and its helpers, `gitberth-buildkit` (Railpack's build cache), buildx's builder on Podman (`buildx_buildkit_default` and its volume: the build cache, which the next build makes again), and previews, which Gitberth makes again from their pull requests and branches.

The server's own containers on a [Proxmox server](proxmox-servers.md), the ones Gitberth didn't make, aren't saved.

Saving changes nothing on the host: it's a backup as much as a move.

## The file is compressed and encrypted

- **Compressed.** Every part of it (each dump, each volume's files, Gitberth's own data) is compressed before it's encrypted. A part that doesn't shrink, such as photos or video, is stored as it is, so it costs no time.
- **Encrypted.** The whole file is encrypted with AES-256-GCM, with a key made from your passphrase (PBKDF2-HMAC-SHA256, 600,000 rounds). A wrong passphrase, or a file with a byte changed, removed or moved, is refused before anything is restored.
- **The passphrase is never kept.** It's 12 characters at least, and Gitberth holds it in memory only while it saves or opens the file. It never writes it anywhere, and nobody can recover it: without it, nobody can open the file, Gitberth included. Keep it in a password manager.

The file holds every secret Gitberth has (tokens, passwords, variables) and the keys they're encrypted with, so the passphrase is all that protects them.

## Save a backup

1. Open **Settings › Save and restore**.
2. Look through the list. Each row shows its size on this host; an app's volumes and databases sit under it. Untick what you don't need back, such as a cache's volume or a sample container: unticking an app unticks what's under it. **Gitberth's data** is always saved; tick **App logs** under it to take the apps' logs too.
3. Type a passphrase in **Passphrase** and again in **Passphrase again**.
4. Click **Save backup**. Your browser downloads `gitberth-backup-<date>.gbak` while Gitberth makes it, so it never takes room on the host. The line under the button says what's being saved and how much is written, then **Saved**.

Keep the file somewhere other than this host, with its passphrase somewhere else again.

### Stop everything while saving

Off, the containers keep running: databases are dumped while they serve, and a container is paused only while its own volume is copied, or, for a Compose app's service that writes into its app's folder (a relative bind such as `./uploads`), while that app's folder of Gitberth's data is saved: each app's on its own, so a big file in one keeps no other app paused. A file of Gitberth's data that leads out of its folder when it's opened (a link put in its place meanwhile) isn't saved. That gives each part a consistent copy of its own, but two apps that write to each other's data may be saved a few seconds apart.

On, Gitberth writes down which containers run, stops them all (itself aside), saves, and starts exactly those again. Everything is saved at one moment, at the cost of downtime for the whole save. If Gitberth restarts in the middle, it starts the containers on its list again when it comes back. Apps on a Proxmox server are stopped too, each held for its files ([below](#apps-on-a-proxmox-server)).

## Restore a backup

**Restore from a file** works in any Gitberth. Once the file is open, you pick what comes back:

- **Bring back one app**, or a few, into the Gitberth you use, as it runs: an app deleted by mistake, an app as it was when it was saved, or a copy of it next to the one you have. Nothing else here changes.
- **Restore everything**, onto a Gitberth with no apps yet: a fresh install on a new machine, or on this one after a reinstall. Gitberth's own settings, tokens and history come back too.

Open Gitberth by its LAN address to upload the file: through a Cloudflare domain, an upload stops at 100 MB.

### Bring back one app

1. Open **Settings › Save and restore** and, under **Restore from a file**, click **Choose a backup file…**. The file uploads with its progress.
2. Type its passphrase and click **Open the file**. Gitberth lists what the file holds, and restores nothing yet.
3. Tick the apps and containers to bring back; their volumes, databases and images come with them. Under each one you tick:
   - one that isn't here (deleted, or saved on another machine) says **Comes back as it was**;
   - one that's here offers **Replace it**, or **Restore as a copy named** with a name that's free here, like `website2`, which you can change.

   A line under a row says what's worth knowing here, such as a host port another app has now.
4. Click **Restore the picked items** and confirm; when one replaces what's here, type `restore`.
5. The **Restoring** page shows each step and the live log. There's no restart: Gitberth keeps running, and its settings, tokens and other apps stay as they are. It says **Restored** when it's done.

The file stays uploaded, so you can bring back more from it: open it again with its passphrase. **Remove the file** deletes it from Gitberth.

| Choice | What happens |
|---|---|
| **Comes back as it was** | Its settings, variables (secrets too), ports, volumes with their files, database and domains come back under its own name, and it's deployed at the commit it ran; an app from an image is made again from its image. A host port another app has now gets a free one, and a domain another app has now is left off. |
| **Replace it** | Its saved settings and data replace what it has now, under the same app: its volumes are emptied and filled from the file, and its database is restored. Its database as it is now is kept, renamed `<name>_before_<date and time>`, and the log names it. |
| **Restore as a copy named …** | A new app with that name, next to the one here: its own container and volumes, free host ports, and a copy of its database under its own name, user and password. No domains, deploy hooks or previews. |

An app's database comes from its own dump in the file, loaded here into a database of its own first, and given its name only once that worked. A backup made before Gitberth saved Postgres a database at a time holds its server's whole dump instead: the app's database is taken out of it in a throwaway Postgres server first. It's loaded signed in as a role the restore makes for itself, which may act only as the database's own role and is dropped right after, never as the server's superuser: nothing in the data (a check's function, say) can do more on the server than the app's role. An extension a superuser made in it is made again first, by the superuser. A dump that makes something of that role's own, beyond the app's role, isn't restored, and the step says so. Nor is one whose role here has more than an app's rights, such as a superuser.

A container that isn't an app (cloudflared, one started by hand) comes back from what `docker inspect` said about it. One whose name is taken here can be replaced or copied, not restored as itself.

A database server you tick on its own (Postgres, MySQL, MariaDB or MongoDB) comes back empty, and its dump is then loaded into it as **Restore everything** loads one: every database it held, each loaded with only its own user's rights ([how a Postgres server comes back](#how-a-postgres-server-comes-back)). Its dump only ever goes into a server with no data yet: one whose data volume is here can only come back as a copy, beside it, never in its place.

The [shared variables](environment-variables.md#shared-variables) an app used come back with it, and never overwrite one that's here. One with the same name and scope here keeps its own value, and the app uses that one. One that isn't here comes back for the restored app alone, even if it was for every app. The restore's log names each.

### Apps on a Proxmox server

An app Gitberth deployed to a [Proxmox server](proxmox-servers.md) is listed as **… · on pve-test, its data read there**,
and saved with its data, read on the server through Gitberth's agent in its containers:

- **Its volumes**: each one's files, as the agent reads them. The app is paused for the moment its copy takes, then goes
  on, as this host's apps are.
- **Its own Postgres**: dumped whole with `pg_dumpall` while it serves (it holds that app's database alone). **Its own Redis**: its files.

With **Stop everything while saving**, it's stopped on its server too, cleanly, with this host's containers. A stopped
container's files can't be read on a server, so it's started again *held*: Gitberth's agent in it answers and reads its
files, and its app doesn't run. Its databases keep running, with nothing of it writing to them. At the end of the save
it's stopped, let go of its hold, and started as it was. One that's busy then (a deploy or a move of it) isn't stopped:
it's paused for each copy and its database dumped while it runs, and the save says so in a line under its progress.

A server that isn't in **Settings › Engines**, doesn't answer, or an app that's stopped there, is said in a line under the
save's progress, such as **pve-test didn't answer, so shop's data there isn't in this backup, only its settings**; the
rest of the backup is saved.

Picked to restore, it comes back **on its server**, and the restore's list says where under each one:

| Choice | On its server |
|---|---|
| **Comes back as it was** | Its settings come back, then its deploy there makes its containers again, its Postgres and Redis too, and puts the saved data back into them before anything of it starts: the files into its volumes, the dump into its Postgres. It keeps its network card address, so the LAN gives it its address again. |
| **Replace it** | Its containers on the server and its databases' are stopped and set aside first (`gb-shop--aside` there), with their data, then it comes back as above. Once the restored app has passed its deploy's checks, what was set aside goes; if any step of the restore fails, what it made there goes and what was set aside comes back as it was, started again when it ran. One saved stopped isn't deployed, so nothing of it is found to work: what it had there comes back, stopped. If Gitberth stops in the middle, the app's next deploy, start or keep-running check finishes it: what was set aside goes when the app has a container that works, and comes back otherwise; deleting the app takes it too. The app here must be on the same server. |
| **Restore as a copy named …** | A new app on the same server, beside the original: its own name, card, address and containers, the saved data in them. Its Postgres's database and role are its own (`shop2`): the saved ones its dump makes take the copy's names once it's loaded. |

Its new containers wait for their data: Gitberth's agent in each starts nothing of the app's (its release command
neither) until the data is back, since a server can't write into a stopped container's volume and an app started on an
empty one could set it up as new. A restore that stops in the middle leaves them stopped, never running on half the data.

Where a server app can come back:

- **On its server**, when that server is in **Settings › Engines** here, as above.
- **On this host**, when its server isn't in **Settings › Engines** here (the restore's list says so under it), or when
  you tick **Bring it onto this host instead** under its pick (not for **Replace it**, which brings an app back where it
  runs). Its settings come back on this host, then its saved data goes into volumes and databases of its own here before
  it starts: its volumes' files into its volumes here, its database taken out of its Postgres's dump (in a throwaway
  Postgres server) and loaded into a database of its own on this host's Postgres server for new databases (**Settings ›
  Databases**), its Redis's files into a Redis container of its own; then a Git app is deployed and an image app's
  container is made from its settings. It's reached on a port of this host. An app with a Postgres needs a Postgres
  server here that Gitberth can use: with none, the pick is refused in a sentence that says how to make one. One saved
  stopped comes back with its settings alone.

A backup made before Gitberth saved an app's data on a server brings it back with its settings alone, empty.

**Restore everything** brings it back with its data too. Its data comes back after the restart, when its deploy there
runs, and the passphrase isn't kept: before the restart, the file's key is sealed with the saved Gitberth's own keys (the
ones its secrets are encrypted with, which it runs on after the restart) into `/data/restore/server-key`, never in clear,
and goes with the uploaded file when the restore ends. An app whose containers are still on its server keeps its data
there as it is, as a volume that's here already is kept on this host; one whose deploy there a restart cut short is
made again, what that deploy made going first, and its data put back anew.

### Restore everything

On a Gitberth with no apps yet, **Restore everything…** brings back all of it, Gitberth's own settings, tokens, keys and history too, then Gitberth restarts on them. Only an **Owner** restores everything, since it brings back the backup's people and their API tokens in place of this Gitberth's: an Admin is told so, and picks the apps to bring back instead. Restoring picked apps is an Owner's or an Admin's (they can bring back an app's access to the host).

#### Before you start

- Install Gitberth on the new machine (see [Install](../getting-started/install.md)) and sign in with its own password. Its dashboard says **Moving from another machine? Restore a backup.**
- If the backup brings back cloudflared and the old machine still runs it, stop it there once the new one is up: two machines on the same tunnel share its visitors.
- If the backup has apps on a [Proxmox server](proxmox-servers.md), stop Gitberth on the old machine for good before you restore, and don't run the two at once: the restored Gitberth has the old one's install ID, so both would manage the same containers on the server, each starting, deploying and cleaning up what the other does. To keep both machines running, use **Bring back one app** on the new one instead, with **Restore as a copy named …**: a fresh Gitberth has an install ID of its own, so its copies are containers of its own on the server.

#### Steps

1. Open **Settings › Save and restore** (or click **Restore a backup** on the dashboard's banner) and, under **Restore from a file**, click **Choose a backup file…**. The file uploads with its progress.
2. Type its passphrase and click **Open the file**. Gitberth reads what the file holds, and restores nothing yet: where and when it was saved, what it brings back, and what to know first (see [What the warnings mean](#what-the-warnings-mean)).

   ![Restore from a file: where and when the backup was saved, what it brings back, what to know first, and Restore…](../images/settings-restore-summary.webp)

3. Click **Restore everything…** and type `restore` to confirm.
4. The **Restoring** page shows each step and the live log. First, from the file: networks, volumes and their data, images, database servers with their dumps loaded, and the other containers, databases first. Then Gitberth restarts on the saved data.
5. The page comes back by itself after the restart. Sign in with your user name and password from the machine the backup was saved on, not the new one's.
6. Gitberth deploys each Git and Compose app at the commit it ran, one at a time, then routes the domains. The page says **Restored** when it's done.

The uploaded file is deleted from Gitberth when the restore ends.

#### How a Postgres server comes back

A Postgres server is made again empty, then filled a database at a time. Its roles come first: they hold no code. Each database is then made fresh and loaded signed in as a role the restore makes for itself, which may act only as the database's owner and is dropped right after: nothing in an app's database (a check's function, say) runs with more than its owner's rights. An extension a superuser made in it is made again first, by the superuser. Its privileges, settings and comment are made again as they were saved, and it takes its name.

A database owned by the superuser, or by a role with as much, is loaded as the superuser only when nothing in it was made by a role with an app's rights alone. Otherwise it's left out, and the step says so: loading it would run that role's code with the superuser's rights. On a server with no such role at all, such as one app's own Postgres, every database is loaded as the superuser.

A backup made before Gitberth saved Postgres a database at a time holds the server's whole dump. Its roles are loaded first. When every role has more than an app's rights, the whole dump is loaded, as before. When apps shared the server, the dump is loaded into a throwaway server of the same image first, with no network, and each app's database is copied out of it with only its owner's rights. Apps that shared that server could have changed each other's data in the saved copy, so they can't be kept fully apart, and a database of the superuser's that holds tables isn't restored from such a backup: the step says so.

Only this version of Gitberth and later restore a backup with a Postgres server saved a database at a time: an older one says the file was made by a newer Gitberth.

#### What the warnings mean

| Warning | What happens |
|---|---|
| **Stop the tunnel on the other machine** | The backup brings back cloudflared. If the old machine still runs it, both share the tunnel's visitors: stop it there. |
| **A host port is taken here** | Another program on this host uses a port an app had. That app can't publish it until the port is free. |
| **A container's name is taken here** | A container with a saved container's name already runs here. It's left as it is, and the saved one isn't restored. |
| **A volume here holds data already** | A volume with a saved volume's name has files. They're kept, and the saved ones aren't copied over them. |
| **Another kind of CPU** | The backup was saved on another architecture (`amd64` and `arm64`, say). Images that only the old host had may not run. |
| **Docker is older here** | This host's Docker is older than the old one's, or older than Gitberth needs. |
| **A host folder isn't here** | A folder a container mounted from the old host doesn't exist here: it's made, and filled when the backup holds it. Otherwise copy its files over yourself. |
| **Not enough disk space** | What the backup holds doesn't fit. Free some room first: the restore can't start until it does. |
| **Can't be told from a forgery** | An [automatic backup](automatic-backups.md#the-passphrase) locked with a key from before Gitberth marked them: someone with a copy of Gitberth's settings could have made a file like it. Nothing is restored, whole or picked, until you tick **It's one of mine**. |

A warning in red stops the restore until it's dealt with; the others only say what will happen.

#### After a restore

- **Secrets** read as before: the keys they're encrypted with come in the file. Tokens, registry sign-ins and variables need nothing.
- **Your browsers** sign in again, with the user names and passwords of the saved machine: its people come back with it.
- **Domains** work again once the apps answer on their old host ports and cloudflared runs with its token.
- **The LAN address.** If the new machine has another address, **Settings › Network** says the saved one isn't the host's any more and offers the detected one with **Use it**.
- **Own LAN addresses.** `gitberth-lan` isn't restored: its block is the old network's. **Settings › Own LAN addresses** offers to turn it on again.
- **Health, uptime and audit history** carry on from the backup.

A step that fails is marked on the **Restoring** page, and the log says why; the others go on.

## By hand

Gitberth's data and your apps' volumes can also be copied with plain Docker commands, for example before an update.

### What's in Gitberth's volume

Everything Gitberth knows lives in the `gitberth-data` volume, which Docker names `gitberth_gitberth-data`, mounted at `/data`:

| File or folder | What it holds |
|---|---|
| `gitberth.db` (with `gitberth.db-wal` and `gitberth.db-shm` while it runs) | Settings, apps, ports, domains, deploy history and every secret, encrypted |
| `keys/` | The keys those secrets are encrypted with |
| `logs/` | Each deploy's log and the Dockerfile (or Railpack plan) it used |
| `stats.db` | The Health page's last 6 hours of readings and events |
| `uptime.db` | The uptime checks' history and incidents, for the Uptime cards and the status page |
| `audit.db` | The [audit log](audit-log.md) |
| `analytics.db` | The [analytics](analytics.md)' counts (a backup leaves out the day's key and the visitors' hashes) |
| `compose/` | Compose apps' releases, and the folders their services write to |
| `sites/` | Every version of the [sites](sites.md)' files Gitberth keeps; the edge gets them back from here. A site keeps its age: one restored past its [time to live](sites.md#time-to-live) goes within a minute |
| `work/` | Clones and build folders while a deploy runs. Emptied when Gitberth starts; no need to keep it. |

[Configuration](../reference/configuration.md#the-data-volume) has the details. The keys sit next to the database, so anyone with a copy of the volume can read every secret in it: keep copies private, and keep the keys with the database.

### Back up Gitberth's data

Gitberth writes its database while it runs. For a consistent copy, stop it for the moment the copy takes; your apps keep running.

```bash
cd /opt/gitberth
docker compose stop gitberth
docker run --rm -v gitberth_gitberth-data:/data:ro -v "$PWD":/backup alpine \
  tar czf /backup/gitberth-data-$(date +%F).tgz -C /data .
docker compose start gitberth
```

The same command copies any named volume (`docker volume ls` lists them): stop the app first, so its files don't change during the copy. For a database you'd rather not stop, use its own dump tool, such as `docker exec postgres pg_dumpall -U postgres > postgres.sql`.

To put a copy back, unpack it into the volume of a Gitberth that isn't running (the installer's `GITBERTH_START=no` sets one up without starting it), as [Updating Gitberth](updating-gitberth.md#go-back-to-an-earlier-version) shows.

## Related

- [Gitberth's settings](../reference/gitberth-settings.md#save-and-restore)
- [Configuration](../reference/configuration.md)
- [Updating Gitberth](updating-gitberth.md)
- [Security](../concepts/security.md#how-secrets-are-stored)
- [Install](../getting-started/install.md)
