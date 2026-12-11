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
Gitberth 1.12.0 is running.

  Open      http://192.168.50.10:8080
  Sign in   admin
  Password  kX4pQ7vRt2LmN9sWb3Ye
            (change it in Settings once you're in; it's in /opt/gitberth/.env until then)
```

What the installer does:

- **Installs Docker** if it's missing (with Docker's own installer), starts it, and checks that it's Docker 25 or later
  with Compose 2.20 or later.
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

![The Gitberth sign-in page, with the username admin filled in](../images/login.webp)

If you left the password empty, find the generated one in the log:

```bash
docker compose logs gitberth
```

Look for the line that starts with `No GITBERTH_ADMIN_PASSWORD was set. Sign in as 'admin' with this generated password:`.

To change the password later, go to **Settings** › **Admin password**. The new one needs at least 10 characters, and
changing it signs every other browser out.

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
gets that socket where it would get Docker's. The installer sets up Docker only, and stops on a machine whose `docker`
command is Podman's, so set it up by hand:

1. Start Podman's API service as root. With systemd, `systemctl enable --now podman.socket` makes it listen on
   `/run/podman/podman.sock`.
2. Make sure Podman keeps containers' output, which the **Logs** tab reads. The `journald` log driver does on a host
   where journald runs; `k8s-file` does anywhere: set `log_driver = "k8s-file"` under `[containers]` in
   `/etc/containers/containers.conf`, as Gitberth's own Podman test rig does.
3. Get the compose file and `.env` as in [step 4](#4-get-the-compose-file-and-the-settings-file) and fill in `.env` as in
   [step 5](#5-fill-in-env). In `docker-compose.yml`, change the socket line under `volumes:`, so Gitberth finds Podman's
   socket where it looks for Docker's:

   ```yaml
       volumes:
         - /run/podman/podman.sock:/var/run/docker.sock
         - gitberth-data:/data
   ```

4. Start it with a Compose that talks to Podman's socket, such as Docker's CLI with its Compose plugin:

   ```bash
   DOCKER_HOST=unix:///run/podman/podman.sock docker compose up -d
   ```

5. [Sign in](#7-sign-in). **Settings › Engines** shows **Podman** and its version for this host.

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
