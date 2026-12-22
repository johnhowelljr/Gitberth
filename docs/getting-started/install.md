# Install Gitberth

Gitberth is one container that runs next to the apps it manages. This page sets up a Proxmox LXC for it, installs Docker,
starts Gitberth from its Compose file and signs you in. When you're done, Gitberth answers at
`http://192.168.50.10:8080` (your container's address in place of `192.168.50.10`).

The examples use a container called `homelab` at `192.168.50.10`. To run Gitberth on Podman instead of Docker, see
[On Podman instead of Docker](#on-podman-instead-of-docker).

## Before you start

- **Proxmox VE 9.1 or later**, or 8.4.16 or later on 8.x. Late-2025 runc security updates broke Docker inside LXCs with
  `open sysctl net.ipv4.ip_unprivileged_port_start … permission denied`. `lxc-pve` 6.0.5-2 and later fix it, so update
  the Proxmox host first.
- **A free static address on your LAN** for the container. Gitberth and every app it runs are reached at this address.
- **A 64-bit system**, Intel/AMD (amd64) or ARM (arm64), with about 1 GB free for Docker. On a Raspberry Pi, that means
  the 64-bit Raspberry Pi OS. Docker from Ubuntu's snap doesn't work: the installer explains how to swap it for Docker's
  own packages.

## 1. Create the LXC

1. In Proxmox, create a container from the **Debian 13** template, and leave it **unprivileged**.
2. Give it 4 vCPU, 8 GB of RAM (4 GB is enough for small apps), a 64 GB disk and a static IP, such as
   `192.168.50.10/24`.
3. On the Proxmox host, turn on nesting and keyctl for it. Replace `<id>` with the container's ID:

   ```bash
   pct set <id> --features nesting=1,keyctl=1
   ```

4. Start the container and open its console.

## 2. Run the installer

Inside the LXC, as root:

```bash
apt update && apt install -y curl
curl -fsSL https://raw.githubusercontent.com/johnhowelljr/Gitberth/main/install.sh | sh
```

It does every step below for you, checking each one, and ends with Gitberth's address, the username `admin` and a
password it made up:

```text
Gitberth 1.19.0 is running.

  Open      http://192.168.50.10:8080
  Sign in   admin
  Password  kX4pQ7vRt2LmN9sWb3Ye
            (change it in Settings once you're in; it's in /opt/gitberth/.env until then)
```

What the installer does:

- **Installs Docker** if it's missing (with Docker's own installer), starts it, and checks that it's Docker 25 or later
  with Compose 2.20 or later. On a machine with rootful Podman 5 or later and no Docker Engine, whose `docker` command
  is Podman's or Docker's CLI, it sets Gitberth up on Podman instead (see
  [On Podman instead of Docker](#on-podman-instead-of-docker)).
- **Checks everything before it changes anything:** the folder, your settings, the port, the image, and that this
  machine can start a container at all. In an LXC it tells you whether the Proxmox host needs nesting turned on or an
  update. If a check fails, nothing has changed.
- **Writes `/opt/gitberth/.env`** with a made-up admin password, this machine's LAN address and its time zone.
- **Gives way carefully to a Gitberth that's here already:**
  - Gitberth installed before, by the installer or by hand with the compose file: it's updated in its own folder, with
    its data backed up first to `/opt/gitberth/backups` (the five newest are kept).
  - A `gitberth` container you started with `docker run`: it's stopped, renamed and kept, and its data is copied to the
    new Gitberth, so you carry on where you were. If it was started with `--rm`, the installer stops and shows how to
    save its data first, because stopping it would delete it.
  - A Gitberth built from source, or set up with other compose files: the installer stops and shows the command that
    updates it the way it was made.
- **Starts Gitberth and waits until its page answers.** If it doesn't, it shows the container's log and puts back
  anything it moved aside.

Change what it picks by putting settings just before `sh` (after `sudo`, if you use it), for example
`curl -fsSL https://raw.githubusercontent.com/johnhowelljr/Gitberth/main/install.sh | GITBERTH_PORT=8090 sh`:

| Setting | What it does | Default |
|---|---|---|
| `GITBERTH_PORT` | The port Gitberth's page is on. | `8080` |
| `GITBERTH_ADMIN_PASSWORD` | The admin password for the first start, at least 10 characters. | Made up, and shown at the end |
| `GITBERTH_PUBLIC_HOST` | This machine's LAN address, for the addresses Gitberth shows. | Detected |
| `GITBERTH_TZ` | Gitberth's time zone, like `Europe/London`. | This machine's |
| `GITBERTH_DIR` | Where the compose file and `.env` go. | `/opt/gitberth`, or wherever Gitberth is installed already |
| `GITBERTH_IMAGE` | The image to run, such as a pinned version: `ghcr.io/johnhowelljr/gitberth:1.0`. | The newest release |
| `GITBERTH_START` | `no` sets everything up without starting Gitberth, to restore a backup first. | Starts it |

A setting given on a later run is saved in `.env`, so it stays. Run the installer again at any time to update Gitberth:
it keeps `.env`, the compose file and Gitberth's data, and shows the address again (the password only on the first
run; after that it's yours). Then go on to [Sign in](#7-sign-in).

The rest of this page does the same by hand.

## 3. Install Docker

Inside the LXC, run:

```bash
apt update && apt install -y curl
curl -fsSL https://get.docker.com | sh
```

## 4. Get the Compose file and the settings file

```bash
mkdir -p /opt/gitberth && cd /opt/gitberth
curl -fsSLO https://raw.githubusercontent.com/johnhowelljr/Gitberth/main/docker-compose.yml
curl -fsSL https://raw.githubusercontent.com/johnhowelljr/Gitberth/main/.env.example -o .env
```

`docker-compose.yml` runs the ready-made image `ghcr.io/johnhowelljr/gitberth`, built for Intel/AMD and ARM, so nothing
is compiled on your machine. It publishes port 8080, gives Gitberth the Docker socket, and keeps its data in a volume
called `gitberth_gitberth-data`. [Configuration](../reference/configuration.md) describes the file line by line.

## 5. Fill in `.env`

Open the file with `nano .env` and set three values:

```text
GITBERTH_ADMIN_PASSWORD=choose-a-long-password
GITBERTH_PUBLIC_HOST=192.168.50.10
TZ=UTC
```

| Setting | What it does |
|---|---|
| `GITBERTH_ADMIN_PASSWORD` | The password you sign in with as `admin`. It's read on the first start only; after that you change it in Gitberth. Leave it empty to have one generated. |
| `GITBERTH_PUBLIC_HOST` | This machine's LAN address. Gitberth uses it in every app address and connection string it shows. |
| `TZ` | The time zone for every time Gitberth shows, its logs and the window for automatic updates, like `UTC` or `America/New_York`. |

## 6. Start Gitberth

```bash
docker compose up -d
```

Docker pulls the image and starts a container called `gitberth`.

## 7. Sign in

1. Open `http://192.168.50.10:8080` in your browser.
2. Sign in with the username `admin` and the password from `.env`.

![The Gitberth sign-in page: a user name and a password](../images/login.webp)

If you left the password empty, Gitberth made one and wrote it to a file in its data folder (never to its log):

```bash
docker exec gitberth cat /data/initial-admin-password
```

The file goes once you change the password.

This password is the first Owner's, `admin`. To change it later, open **Your account** in the account menu at the top
right. The new one needs at least 10 characters, and changing it signs every other browser of yours out. To let other
people in, invite them in **Settings › Users** (see [Users and roles](../guides/users.md)).

> **Note**
> After 5 failed sign-ins from one address within 15 minutes, Gitberth refuses that address for a while and says
> **Too many failed attempts. Try again in a few minutes.** See [Security](../concepts/security.md).

## Build it yourself instead

You can build the image on your own machine rather than pull it. It's the same container with the same data; only where
the image comes from changes.

```bash
apt install -y git
git clone https://github.com/johnhowelljr/Gitberth.git /opt/gitberth
cd /opt/gitberth
cp .env.example .env
nano .env
docker compose -f docker-compose.yml -f docker-compose.build.yml up -d --build
```

To update a Gitberth you built, run `git pull` and the same `docker compose` command again. [Updating
Gitberth](../guides/updating-gitberth.md) covers both ways of installing it.

## On Podman instead of Docker

Gitberth runs on Podman running as root (rootful), which serves Docker's API on a socket of its own: Gitberth's container
gets that socket where it would get Docker's. [The installer](#2-run-the-installer) sets Gitberth up on Podman when the
machine has no Docker Engine and either:

- its `docker` command is Podman's (the `podman-docker` package), or
- it has Podman 5 or later and Docker's CLI to talk to it (install Docker's CLI, not Docker Engine: `docker-ce-cli` from
  Docker's packages). On Alpine the installer adds the CLI itself.

Run it as root, as on Docker:

```bash
curl -fsSL https://raw.githubusercontent.com/johnhowelljr/Gitberth/main/install.sh | sh
```

Any other machine with Podman but no Docker Engine (an older Podman, or one without a `docker` command) gets Docker, as
a machine with neither does; the installer says why. A machine whose `docker` is Podman's needs Podman 5 or later: with
an older one the installer stops and says so.

On top of what it does on Docker, it:

1. Installs Docker's Compose plugin if it's missing, as on Docker (Podman's `podman compose` uses it too).
2. Makes sure Podman keeps containers' output, which the **Logs** tab reads. The `journald` log driver does on a host
   where journald runs. Anywhere else it sets `k8s-file`, in `/etc/containers/containers.conf.d/90-gitberth-logs.conf`.
3. Starts Podman's API service: `systemctl enable --now podman.socket` with systemd, Podman's service on OpenRC, or
   `podman system service` in the background when there's neither. It listens on `/run/podman/podman.sock`.
4. Makes sure Gitberth starts again after a reboot. Podman has no daemon to do it, so the machine's services do:
   - With systemd, `podman.socket` and `podman-restart.service` are turned on. The latter starts the containers whose
     restart policy is `always` or `unless-stopped` (Gitberth's own is `unless-stopped`), but not one you stopped. An
     older Podman's starts only the `always` ones, so the installer adds
     `/etc/systemd/system/podman-restart.service.d/90-gitberth.conf`, which starts the others too. It takes the file out
     again once Podman's own unit starts both.
   - On OpenRC (Alpine), Podman's own `podman` service is added to the default runlevel. It starts those containers once
     its API service is up.
   - With neither, nothing can: the installer's last lines say so, with the two commands to run after a reboot.

   Once Gitberth is up, it starts your apps again itself.
5. Points the compose file's socket line at Podman's socket, so Gitberth finds it where it looks for Docker's:

   ```yaml
       volumes:
         - /run/podman/podman.sock:/var/run/docker.sock
         - gitberth-data:/data
   ```

6. Runs Compose against Podman's socket. To run it yourself afterwards, give it the same address:

   ```bash
   cd /opt/gitberth
   DOCKER_HOST=unix:///run/podman/podman.sock docker compose ps
   ```

Running it again updates Gitberth in place and keeps its data, as on Docker. **Settings › Engines** shows **Podman** and
its version for this host.

What works differently on Podman, and what doesn't work there yet, is in [Engines](../concepts/engines.md#podman).
Rootless Podman isn't supported yet.

## If something's wrong

- **Run the installer.** It's safe on an install that's already there, made by it or by hand: it keeps your settings
  and data, checks Docker, the LXC, the port and the container, and says what's wrong in plain words.
- **The page doesn't load.** Check that the container runs with `docker compose ps`, and read
  `docker compose logs gitberth`.
- **The container never starts in an LXC.** If the error mentions `ip_unprivileged_port_start`, the Proxmox host needs
  updating (see [Before you start](#before-you-start)). Otherwise nesting is probably off: on the Proxmox host run
  `pct set <id> --features nesting=1,keyctl=1`, then restart the LXC. The installer tells the two apart for you.
- **The dashboard says Docker can't be read.** Gitberth can't reach the Docker socket. Check that the `volumes:` section of
  `docker-compose.yml` still mounts `/var/run/docker.sock` (on Podman, Podman's socket there).
- **App addresses show the wrong host.** Set `GITBERTH_PUBLIC_HOST`, or set the address in **Settings** › **Network**.

[Troubleshooting](../guides/troubleshooting.md) has more.

## Related

- [First steps](first-steps.md): a tour of Gitberth and connecting GitHub
- [Configuration](../reference/configuration.md): Gitberth's own environment variables, volume and port
- [Updating Gitberth](../guides/updating-gitberth.md)
- [Security](../concepts/security.md)
