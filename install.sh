#!/bin/sh
# Gitberth's installer: Docker if it's missing (or rootful Podman, when that's what this machine has), then Gitberth,
# started and answering, in one go.
#
#   curl -fsSL https://raw.githubusercontent.com/johnhowelljr/Gitberth/main/install.sh | sh
#
# Run it as root, or with sudo:  curl -fsSL .../install.sh | sudo sh
# Run it again at any time: it finds the Gitberth that's there, backs up its data, and updates it to the newest release,
# keeping its settings. Nothing is asked. Settings go just before `sh` (after sudo), like  ... | sudo GITBERTH_PORT=8090 sh
#
#   GITBERTH_PORT            the port Gitberth's page is on                           8080
#   GITBERTH_ADMIN_PASSWORD  the admin password for its first start (10+ characters)  made up, and shown at the end
#   GITBERTH_PUBLIC_HOST     this machine's LAN address, for the addresses it shows   detected
#   GITBERTH_TZ              its time zone, like Europe/London                         this machine's
#   GITBERTH_DIR             where its compose file and .env go                       /opt/gitberth, or where it is now
#   GITBERTH_IMAGE           the image to run                                         ghcr.io/johnhowelljr/gitberth:latest
#   GITBERTH_START=no        set everything up but don't start it (for restoring a backup onto a new machine)
#
# Nothing is changed until every check has passed. Everything happens in main() at the bottom, which runs only once the
# whole script has arrived, so a cut-off download does nothing.
#
# On a machine whose docker command is Podman's, or with rootful Podman 5 or later and Docker's CLI but no Docker Engine,
# Gitberth runs on Podman: Podman's API socket is turned on, containers keep their output in files (k8s-file) where
# journald doesn't run, Docker's CLI and Compose talk to Podman's socket, which the compose file mounts where Gitberth
# looks for Docker's, and the machine's services start Podman's API and Gitberth again after a reboot. Any other machine
# with Podman but no Docker Engine gets Docker, as one without either does.

REPO="johnhowelljr/Gitberth"
# Where the compose file comes from; GITBERTH_RAW points it elsewhere, to try a branch or a fork.
RAW="${GITBERTH_RAW:-https://raw.githubusercontent.com/$REPO/main}"
DOCS="https://github.com/$REPO/blob/main/docs"
VOLUME="gitberth_gitberth-data"
# Rootful Podman's API socket, and the compose file's socket line for Docker's and for Podman's.
PODMAN_SOCK="/run/podman/podman.sock"
DOCKER_SOCK_LINE="- /var/run/docker.sock:/var/run/docker.sock"
PODMAN_SOCK_LINE="- $PODMAN_SOCK:/var/run/docker.sock"
# Where the installer has an older Podman's podman-restart.service start the containers set to unless-stopped too.
PODMAN_RESTART_DROPIN="/etc/systemd/system/podman-restart.service.d/90-gitberth.conf"
# Every docker-compose.yml published before the current one (v1.0.0's, then 5c131d0's): an untouched copy of one of them
# is replaced with the current one. A copy someone changed is kept as it is.
OLD_COMPOSE="cbf5096b1fd6dee851dfcbf1376231000a8184104331f810a7523ef8ce46b63c f5616041a572cf9c69b531c1af89cb255a13aac6424805098b51a65abab03c3d"

if [ -t 1 ]; then B=$(printf '\033[1m'); R=$(printf '\033[31m'); Y=$(printf '\033[33m'); G=$(printf '\033[32m'); N=$(printf '\033[0m')
else B=; R=; Y=; G=; N=; fi

say() { printf '%s==>%s %s\n' "$B" "$N" "$*"; }
note() { printf '    %s\n' "$*"; }
warn() { printf '%s  ! %s%s\n' "$Y" "$*" "$N"; }
# fail "why" ["what to do" ...]: says so, puts back anything it moved aside, and stops.
failing=no
fail() {
    failing=yes
    put_back_stray
    printf '\n%sGitberth isn'"'"'t running:%s %s\n' "$R" "$N" "$1" >&2
    shift
    for line in "$@"; do printf '  %s\n' "$line" >&2; done
    printf '\n  The install guide: %s/getting-started/install.md\n' "$DOCS" >&2
    exit 1
}

# A URL's body on stdout, with curl or wget.
fetch() {
    if command -v curl > /dev/null 2>&1; then curl -fsSL --retry 3 "$1"
    elif command -v wget > /dev/null 2>&1; then wget -qO- "$1"
    else return 1; fi
}

# Whether a page on this machine answers, within 5 seconds, never through a proxy.
probe() {
    if command -v curl > /dev/null 2>&1; then curl -fsS -o /dev/null --max-time 5 --noproxy '*' "$1" 2> /dev/null
    else http_proxy='' HTTP_PROXY='' wget -q -O /dev/null -T 5 "$1" 2> /dev/null; fi
}

docker_up() { docker info > /dev/null 2>&1; }
dockerd_running() { pidof dockerd > /dev/null 2>&1 || pgrep -x dockerd > /dev/null 2>&1; }

# Whether this machine's docker command is Podman's (podman-docker's, which runs podman), and whether Docker Engine is
# installed here: its daemon, or a docker that answers as Docker (not as Podman, at a socket Podman serves).
docker_is_podman() { command -v docker > /dev/null 2>&1 && docker --version 2> /dev/null | grep -qi podman; }
docker_engine_here() {
    command -v dockerd > /dev/null 2>&1 && return 0
    docker_up && ! docker version 2> /dev/null | grep -qi podman
}

# Whether Podman's API service answers on its socket.
podman_up() { [ -S "$PODMAN_SOCK" ] && podman --remote --url "unix://$PODMAN_SOCK" version > /dev/null 2>&1; }

# Starts Podman's API service on its socket whichever way this machine starts services, and waits for it.
start_podman() {
    if command -v systemctl > /dev/null 2>&1 && [ -d /run/systemd/system ]; then
        systemctl enable --now podman.socket > /dev/null 2>&1 || true
    elif command -v rc-service > /dev/null 2>&1 && [ -f /etc/init.d/podman ]; then
        rc-update add podman default > /dev/null 2>&1 || true
        rc-service podman start > /dev/null 2>&1 || true
    fi
    i=0
    while [ "$i" -lt 30 ]; do podman_up && return 0; i=$((i + 1)); sleep 1; done
    # Nothing could start it: the service itself, in the background, as a last resort.
    mkdir -p "$(dirname "$PODMAN_SOCK")"
    nohup podman system service --time=0 "unix://$PODMAN_SOCK" > /var/log/gitberth-podman.log 2>&1 &
    i=0
    while [ "$i" -lt 30 ]; do
        if podman_up; then
            note "Podman's API service runs in the background, started by the installer. Its log: /var/log/gitberth-podman.log"
            return 0
        fi
        i=$((i + 1)); sleep 1
    done
    return 1
}

# Podman has no daemon to start containers again after a reboot: Gitberth's own (restart: unless-stopped) comes back only
# when a service of the machine's starts it, and Gitberth then brings the apps back itself. This makes sure that, after a
# reboot, Podman's API service starts (boot_api) and so do the containers with a restart policy (boot_containers), naming
# what does each; each is left empty when nothing on this machine can.
podman_at_boot() {
    boot_api=""; boot_containers=""
    if command -v systemctl > /dev/null 2>&1 && [ -d /run/systemd/system ]; then
        if systemctl enable podman.socket > /dev/null 2>&1; then boot_api=podman.socket; fi
        unit="$(systemctl show -p FragmentPath --value podman-restart.service 2> /dev/null || true)"
        [ -n "$unit" ] && [ -f "$unit" ] || return 0
        both=yes
        if grep -q -e should-start-on-boot -e unless-stopped "$unit"; then
            # This Podman's own unit starts both kinds (a newer Podman's does): what an older one needed goes.
            if [ -f "$PODMAN_RESTART_DROPIN" ]; then rm -f "$PODMAN_RESTART_DROPIN"; systemctl daemon-reload > /dev/null 2>&1 || true; fi
        else
            # An older one starts only the containers set to always: these lines start those, then the ones set to
            # unless-stopped (Gitberth's own) that weren't stopped, as Docker does. Neither stops the other on a failure.
            # Written under umask 022, readable as systemd's own files are.
            podman_bin="$(command -v podman)"
            if ( umask 022 && mkdir -p "$(dirname "$PODMAN_RESTART_DROPIN")" && cat > "$PODMAN_RESTART_DROPIN" ) << EOF
# Written by Gitberth's installer: this Podman's podman-restart.service starts only the containers whose restart policy is
# always after a reboot. These lines start those, then the ones with unless-stopped (Gitberth's own among them) that
# weren't stopped, as Docker does. Once Podman's own unit starts both, the installer takes this file out.
[Service]
ExecStart=
ExecStart=-$podman_bin \$LOGGING start --all --filter restart-policy=always
ExecStart=-/bin/sh -c 'for c in \$\$($podman_bin container ls -aq --filter restart-policy=unless-stopped); do [ "\$\$($podman_bin container inspect -f {{.State.StoppedByUser}} \$\$c)" = true ] || $podman_bin start \$\$c; done'
EOF
            then
                chmod 644 "$PODMAN_RESTART_DROPIN" || true
                systemctl daemon-reload > /dev/null 2>&1 || true
                note "After a reboot, Podman starts the containers set to unless-stopped too, as Docker does: $PODMAN_RESTART_DROPIN"
            else
                both=no
            fi
        fi
        # Without both, it doesn't start Gitberth's own.
        if systemctl enable podman-restart.service > /dev/null 2>&1 && [ "$both" = yes ]; then boot_containers=podman-restart.service; fi
    elif command -v rc-update > /dev/null 2>&1 && [ -f /etc/init.d/podman ]; then
        rc-update add podman default > /dev/null 2>&1 || true
        if rc-update show default 2> /dev/null | grep -q '^ *podman *|'; then
            boot_api="OpenRC's podman service"
            # Alpine's starts the containers set to always or unless-stopped once its API service is up.
            if grep -q 'unless-stopped' /etc/init.d/podman; then boot_containers="$boot_api"; fi
        fi
    fi
    return 0
}

# On Podman, what brings Gitberth back after a reboot (podman_at_boot); where nothing does, that plainly, and how to.
after_reboot() {
    [ "$engine" = podman ] || return 0
    if [ -n "$boot_api" ] && [ "$boot_api" = "$boot_containers" ]; then
        printf '  After a reboot, %s starts Podman'"'"'s API service and Gitberth again.\n' "$boot_api"
        return 0
    elif [ -n "$boot_api" ] && [ -n "$boot_containers" ]; then
        printf '  After a reboot, %s starts Podman'"'"'s API service again, and %s starts Gitberth.\n' "$boot_api" "$boot_containers"
        return 0
    fi
    if [ -z "$boot_api" ] && [ -z "$boot_containers" ]; then gone="Podman's API service or Gitberth"; them=them
    elif [ -z "$boot_api" ]; then gone="Podman's API service (Gitberth needs it)"; them=it
    else gone="Gitberth"; them=it; fi
    warn "Nothing on this machine starts $gone again after a reboot. After one, start $them yourself:"
    if [ -z "$boot_api" ]; then
        printf '        nohup podman system service --time=0 unix://%s > /var/log/gitberth-podman.log 2>&1 &\n' "$PODMAN_SOCK"
    fi
    if [ -z "$boot_containers" ]; then printf '        podman start gitberth      (Gitberth then starts your apps again itself)\n'; fi
}

# What goes before docker compose for this machine's engine: Podman's socket, or nothing for Docker's.
compose_host() { if [ "$engine" = podman ]; then printf 'DOCKER_HOST=unix://%s ' "$PODMAN_SOCK"; fi; }

# The compose file with its socket line for this machine's engine: Podman's socket where Gitberth looks for Docker's.
for_engine() {
    if [ "$engine" = podman ]; then sed "s#$DOCKER_SOCK_LINE#$PODMAN_SOCK_LINE#" "$1"; else cat "$1"; fi
}

# Starts Docker's daemon whichever way this machine starts services, and waits for it.
start_docker() {
    if command -v systemctl > /dev/null 2>&1 && [ -d /run/systemd/system ]; then
        systemctl enable --now docker > /dev/null 2>&1 || true
    elif command -v rc-service > /dev/null 2>&1; then
        rc-update add docker default > /dev/null 2>&1 || true
        rc-service docker start > /dev/null 2>&1 || true
    elif command -v service > /dev/null 2>&1; then
        service docker start > /dev/null 2>&1 || true
    fi
    i=0
    while [ "$i" -lt 30 ]; do docker_up && return 0; i=$((i + 1)); sleep 1; done
    # A daemon that's still starting (its service returned early, on a slow disk say): wait for it, never start a second.
    if dockerd_running; then
        i=0
        while [ "$i" -lt 120 ]; do docker_up && return 0; i=$((i + 1)); sleep 1; done
        return 1
    fi
    # Nothing could start it: the daemon itself, in the background, as a last resort.
    if command -v dockerd > /dev/null 2>&1; then
        nohup dockerd > /var/log/gitberth-dockerd.log 2>&1 &
        daemon=$!
        i=0
        while [ "$i" -lt 60 ]; do
            if docker_up; then
                if kill -0 "$daemon" 2> /dev/null; then
                    warn "Docker was started by hand: nothing on this machine starts it after a reboot. Its log: /var/log/gitberth-dockerd.log"
                fi
                return 0
            fi
            i=$((i + 1)); sleep 1
        done
    fi
    return 1
}

# Waits while another program installs packages (a fresh Ubuntu's unattended upgrades, say), up to 10 minutes.
wait_for_apt() {
    command -v fuser > /dev/null 2>&1 || return 0
    i=0
    while fuser /var/lib/dpkg/lock-frontend /var/lib/dpkg/lock /var/lib/apt/lists/lock > /dev/null 2>&1; do
        [ "$i" -eq 0 ] && note "Waiting for another package install on this machine to finish..."
        i=$((i + 1)); [ "$i" -ge 120 ] && return 0; sleep 5
    done
}

# Docker's compose plugin from its GitHub release, checked against the release's checksum before it's put in place.
install_compose_binary() {
    url="https://github.com/docker/compose/releases/latest/download/docker-compose-linux-$(uname -m)"
    bin="$(mktemp)"; sums="$(mktemp)"
    if fetch "$url" > "$bin" && fetch "$url.sha256" > "$sums"; then
        expected="$(awk '{print $1; exit}' "$sums")"
        actual="$(sha256sum "$bin" | awk '{print $1}')"
        if [ -n "$expected" ] && [ "$expected" = "$actual" ]; then
            chmod +x "$bin"
            if "$bin" version > /dev/null 2>&1; then
                mkdir -p /usr/local/lib/docker/cli-plugins
                mv "$bin" /usr/local/lib/docker/cli-plugins/docker-compose
                rm -f "$sums"
                note "Docker Compose was installed from its GitHub release in /usr/local/lib/docker/cli-plugins."
                return 0
            fi
        fi
    fi
    rm -f "$bin" "$sums"
    return 1
}

# The value of a key in a .env file as Compose reads it: the last line that sets it, without a CR, its quotes, or an
# inline comment after an unquoted value.
env_get() {
    [ -f "$1" ] || return 0
    awk -v k="$2" '
        { sub(/\r$/, "") }
        $0 ~ "^[ \t]*(export[ \t]+)?" k "[ \t]*=" {
            v = $0; sub(/^[^=]*=[ \t]*/, "", v)
            if (v ~ /^'\''/) { sub(/^'\''/, "", v); sub(/'\''.*$/, "", v) }
            else if (v ~ /^"/) { sub(/^"/, "", v); sub(/".*$/, "", v) }
            else { sub(/[ \t]+#.*$/, "", v); sub(/[ \t]+$/, "", v) }
            val = v
        }
        END { printf "%s", val }' "$1"
}

# Sets a key in a .env file (single-quoted), replacing every line that set it, keeping the file's mode.
env_set() {
    awk -v k="$2" -v line="$2='$3'" '
        { sub(/\r$/, "") }
        $0 ~ "^[ \t]*(export[ \t]+)?" k "[ \t]*=" { if (!done) { print line; done = 1 }; next }
        { print }
        END { if (!done) print line }' "$1" > "$1.tmp"
    cat "$1.tmp" > "$1"
    rm -f "$1.tmp"
}

# docker compose for Gitberth's project, with its files named, so nothing from the environment or elsewhere joins in.
dc() {
    if [ -f "$dir/docker-compose.override.yml" ]; then
        docker compose -p gitberth --project-directory "$dir" --env-file "$envfile" -f "$composefile" -f "$dir/docker-compose.override.yml" "$@"
    else
        docker compose -p gitberth --project-directory "$dir" --env-file "$envfile" -f "$composefile" "$@"
    fi
}

# A container's environment variable, as the container has it.
container_env() {
    docker container inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$1" 2> /dev/null | sed -n "s/^$2=//p" | head -n 1
}

# Who holds a host port: a running container (by name) other than the ones given, or "this machine" for anything else.
port_holder() {
    p="$1"; shift
    docker ps --format '{{.ID}} {{.Names}} {{.Ports}}' | while read -r id name ports; do
        for skip in "$@"; do
            if [ -n "$skip" ]; then case "$id" in "$skip"*) continue 2 ;; esac; fi
        done
        case " $ports" in *":$p->"*) echo "$name"; break ;; esac
    done
}
port_in_use_on_host() { command -v ss > /dev/null 2>&1 && ss -Hltn "sport = :$1" 2> /dev/null | grep -q .; }

# The first port from 8090 to 8099 that nothing holds, for the advice when the one asked for is taken.
free_port() {
    p=8090
    while [ "$p" -le 8099 ]; do
        if [ -z "$(port_holder "$p")" ] && ! port_in_use_on_host "$p"; then echo "$p"; return; fi
        p=$((p + 1))
    done
    echo 8090
}

# The installer's command again, with the settings given plus the one in $1, for advice (never the password itself).
again() {
    cmd="curl -fsSL $RAW/install.sh |"
    if [ "$(id -u)" -ne 0 ]; then cmd="$cmd sudo"; fi
    if [ -n "$want_dir" ]; then cmd="$cmd GITBERTH_DIR=$want_dir"; fi
    if [ -n "$want_image" ]; then cmd="$cmd GITBERTH_IMAGE=$want_image"; fi
    if [ -n "$want_host" ]; then cmd="$cmd GITBERTH_PUBLIC_HOST=$want_host"; fi
    if [ -n "$want_tz" ]; then cmd="$cmd GITBERTH_TZ=$want_tz"; fi
    if [ -n "$want_password" ]; then cmd="$cmd GITBERTH_ADMIN_PASSWORD=..."; fi
    if [ -n "$1" ]; then cmd="$cmd $1"; fi
    printf '%s sh' "$cmd"
}

# This machine's LAN address: the one its default route leaves from.
detect_host() {
    found=""
    if command -v ip > /dev/null 2>&1; then
        found="$(ip -4 route get 1.1.1.1 2> /dev/null | sed -n 's/.* src \([0-9.]*\).*/\1/p' | head -n 1)"
    fi
    if [ -z "$found" ]; then found="$(hostname -I 2> /dev/null | awk '{print $1}')"; fi
    printf '%s' "$found"
}

# Whether Gitberth's data volume holds a Gitberth already (its database), not just an empty volume a failed start left.
has_data() {
    docker volume inspect "$VOLUME" > /dev/null 2>&1 || return 1
    mount="$(docker volume inspect -f '{{.Mountpoint}}' "$VOLUME" 2> /dev/null)"
    if [ -n "$mount" ] && [ -d "$mount" ]; then [ -s "$mount/gitberth.db" ]; return; fi
    # The volume's folder isn't readable from here: assume it's in use.
    return 0
}

# A label of a container, from its labels as JSON (which works for a container without any).
label_of() {
    docker container inspect -f '{{json .Config.Labels}}' "$1" 2> /dev/null | sed -n "s/.*\"$2\":\"\([^\"]*\)\".*/\1/p"
}

# A Gitberth container the installer didn't make, moved aside (stopped, renamed, no restart policy) to make room. If the
# install then fails, it's put back as it was.
stray=""; stray_aside=""; stray_policy=""
put_back_stray() {
    [ -n "$stray_aside" ] || return 0
    docker rm -f gitberth > /dev/null 2>&1 || true
    docker rename "$stray_aside" gitberth > /dev/null 2>&1 || true
    docker update --restart "${stray_policy:-no}" gitberth > /dev/null 2>&1 || true
    docker start gitberth > /dev/null 2>&1 || true
    printf '  (The gitberth container that was there before is back as it was.)\n' >&2
    stray_aside=""
}

# Whatever ends the run: an unexpected error (a full disk, say) still says so and puts back what was moved aside, and
# the files a check was made with, never put in place, go.
finished=no
on_exit() {
    if [ "$finished" = no ] && [ "$failing" = no ]; then
        printf '\n%sGitberth isn'"'"'t running:%s the installer stopped on the error above, before it was done.\n' "$R" "$N" >&2
        printf '  If the disk is full or read-only, fix that and run this again: nothing it checked was lost.\n' >&2
        put_back_stray
    fi
    if [ -n "${dir:-}" ]; then rm -f "$dir/.env.new" "$dir/.env.new.tmp" "$dir/docker-compose.yml.new" "$dir/docker-compose.yml.fetched" "$dir/.gitberth-write-test"; fi
    if [ -n "${aptconf:-}" ]; then rm -f "$aptconf"; fi
}

# What to check when something can't be downloaded: IPv4 (github.com and ghcr.io have no IPv6), or a proxy.
net_hint() {
    if command -v ip > /dev/null 2>&1 && [ -z "$(ip -4 route show default 2> /dev/null)" ]; then
        printf '%s' "This machine has no IPv4 route, and github.com and ghcr.io only answer over IPv4: give it IPv4, or NAT64 with DNS64."
    else
        printf '%s' "Behind a proxy? Set https_proxy and run the installer with sudo -E; Docker needs it too, for pulls (https://docs.docker.com/engine/daemon/proxy/)."
    fi
}

main() {
    set -eu
    trap on_exit EXIT
    trap 'exit 130' INT TERM
    # The settings as given, read once and then cleared: Compose would otherwise take them from the environment over
    # .env, and the next plain `docker compose up -d` would undo them.
    want_dir="${GITBERTH_DIR:-}"; want_port="${GITBERTH_PORT:-}"; want_image="${GITBERTH_IMAGE:-}"
    want_password="${GITBERTH_ADMIN_PASSWORD:-}"; want_host="${GITBERTH_PUBLIC_HOST:-}"; want_tz="${GITBERTH_TZ:-}"
    start="${GITBERTH_START:-yes}"; use_published="${GITBERTH_USE_PUBLISHED:-}"; on_pve="${GITBERTH_ON_PROXMOX_HOST:-}"
    unset GITBERTH_DIR GITBERTH_PORT GITBERTH_IMAGE GITBERTH_ADMIN_PASSWORD GITBERTH_PUBLIC_HOST GITBERTH_TZ TZ \
        GITBERTH_DATA COMPOSE_FILE COMPOSE_PROJECT_NAME COMPOSE_PROFILES COMPOSE_ENV_FILES COMPOSE_PATH_SEPARATOR

    printf '%sGitberth installer%s\n\n' "$B" "$N"

    # ---- This machine ----
    [ "$(id -u)" -eq 0 ] || fail "the installer needs root." "Run it like this (your settings go after sudo):" "    $(again "")"
    case "$(uname -m)" in
        x86_64 | amd64 | aarch64 | arm64) ;;
        *) fail "Gitberth's image is for Intel/AMD (x86_64) and ARM (aarch64) machines; this one is $(uname -m)." ;;
    esac
    # A 64-bit kernel can run a 32-bit system (Raspberry Pi OS 32-bit on a Pi 4 or 5): its Docker can't run Gitberth.
    if command -v dpkg > /dev/null 2>&1; then
        case "$(dpkg --print-architecture 2> /dev/null)" in
            '' | amd64 | arm64) ;;
            *) fail "this system is 32-bit ($(dpkg --print-architecture)), and Gitberth's image is for 64-bit systems." \
                "Install the 64-bit version of the operating system, then run this again." ;;
        esac
    fi
    # apt waits for another package install (a fresh machine's unattended upgrades) instead of failing on its lock.
    aptconf=""
    if command -v apt-get > /dev/null 2>&1 && [ -z "${APT_CONFIG:-}" ]; then
        aptconf="$(mktemp)"
        printf 'DPkg::Lock::Timeout "600";\n' > "$aptconf"
        export APT_CONFIG="$aptconf"
    fi
    wsl=no
    if grep -qi microsoft /proc/sys/kernel/osrelease 2> /dev/null; then wsl=yes; fi
    if command -v pveversion > /dev/null 2>&1 && [ "$on_pve" != 1 ]; then
        fail "this is a Proxmox host." \
            "Docker on the Proxmox host changes its firewall, and the VMs and LXCs on its bridges can lose their network." \
            "Install Gitberth in an LXC or a VM instead; the install guide shows how."
    fi
    virt=""
    if command -v systemd-detect-virt > /dev/null 2>&1; then virt="$(systemd-detect-virt -c 2> /dev/null || true)"; fi
    if [ -z "$virt" ] || [ "$virt" = none ]; then
        if grep -qa 'container=lxc' /proc/1/environ 2> /dev/null; then virt=lxc; fi
    fi
    if ! command -v curl > /dev/null 2>&1 && ! command -v wget > /dev/null 2>&1; then
        if command -v apt-get > /dev/null 2>&1; then
            wait_for_apt
            if ! { apt-get update -qq > /dev/null 2>&1 && apt-get install -y -qq curl ca-certificates > /dev/null 2>&1; }; then
                fail "curl couldn't be installed."
            fi
        else fail "neither curl nor wget is installed." "Install curl, then run this again."; fi
    fi
    case "${DOCKER_HOST:-}" in
        '' | unix:///var/run/docker.sock | unix:///run/docker.sock) ;;
        *) fail "DOCKER_HOST points at $DOCKER_HOST." "The installer sets Gitberth up on this machine's own Docker: run it with DOCKER_HOST unset." ;;
    esac
    [ -n "${DOCKER_HOST:-}" ] || export DOCKER_CONTEXT=default

    # ---- Docker, or Podman ----
    # Podman when this machine's docker command is Podman's, or when it has rootful Podman 5 or later and Docker's CLI to
    # talk to it with (on Alpine the installer adds that) but no Docker Engine. Docker otherwise, installed when it isn't
    # here, as it always was: next to a Podman that's older, or that has no docker command to talk to it with.
    engine=docker
    podman_version=""
    if command -v podman > /dev/null 2>&1; then podman_version="$(podman version --format '{{.Client.Version}}' 2> /dev/null || true)"; fi
    podman_major="${podman_version%%.*}"
    case "$podman_major" in '' | *[!0-9]*) podman_major=0 ;; esac
    podman_too_old="Podman ${podman_version:-of an unknown version} is too old: Gitberth needs Podman 5 or later."
    podman_passed=""
    if docker_is_podman; then
        engine=podman
    elif command -v podman > /dev/null 2>&1 && ! docker_engine_here; then
        if [ "$podman_major" -lt 5 ]; then
            podman_passed="Podman ${podman_version:-of an unknown version} is here, and Gitberth runs on Podman 5 or later: it runs on Docker."
        elif ! command -v docker > /dev/null 2>&1 && [ ! -f /etc/alpine-release ]; then
            podman_passed="Podman is here without Docker's command line, which Gitberth's installer talks to it with: Gitberth runs on Docker."
        else
            engine=podman
        fi
    fi
    if [ "$engine" = podman ]; then
        say "Using Podman, which this machine has rather than Docker"
        [ "$podman_major" -ge 5 ] || fail "$podman_too_old" "Update Podman, then run this again."
        # Only on Alpine: anywhere else, a machine without a docker command runs Gitberth on Docker.
        if ! command -v docker > /dev/null 2>&1; then
            apk add --no-cache docker-cli docker-cli-compose > /dev/null || fail "Docker's CLI and Compose couldn't be installed with apk."
        fi
        # Containers keep their output, which Gitberth's Logs tab reads: journald does where journald runs, k8s-file anywhere.
        log_driver="$(podman info --format '{{.Host.LogDriver}}' 2> /dev/null || true)"
        keeps_logs=yes
        case "$log_driver" in
            k8s-file | json-file) ;;
            journald) [ -S /run/systemd/journal/socket ] || keeps_logs=no ;;
            *) keeps_logs=no ;;
        esac
        if [ "$keeps_logs" = no ]; then
            mkdir -p /etc/containers/containers.conf.d
            printf '%s\n' "# Written by Gitberth's installer: containers keep their output in files, which Gitberth's Logs tab reads." \
                '[containers]' 'log_driver = "k8s-file"' > /etc/containers/containers.conf.d/90-gitberth-logs.conf
            note "Podman keeps containers' output in files now (k8s-file): /etc/containers/containers.conf.d/90-gitberth-logs.conf"
            # A service that runs already started with the old setting: systemd's starts again with the new one.
            if podman_up && command -v systemctl > /dev/null 2>&1 && [ -d /run/systemd/system ]; then systemctl try-restart podman.service > /dev/null 2>&1 || true; fi
        fi
        podman_up || start_podman || fail "Podman is installed, but its API service isn't running and couldn't be started." \
            "Start it with:  systemctl enable --now podman.socket    (it listens on $PODMAN_SOCK)"
        # Every docker command from here on, Compose's too, talks to Podman's socket.
        export DOCKER_HOST="unix://$PODMAN_SOCK"
        unset DOCKER_CONTEXT
        note "Podman $podman_version, its API on $PODMAN_SOCK"
    fi

    # ---- Docker ----
    if [ -n "$podman_passed" ]; then note "$podman_passed"; fi
    if [ "$engine" = docker ] && ! command -v docker > /dev/null 2>&1; then
        say "Installing Docker"
        if [ -f /etc/alpine-release ]; then
            apk add --no-cache docker docker-cli-compose > /dev/null || fail "Docker couldn't be installed with apk."
        else
            installer="$(mktemp)"
            fetch https://get.docker.com > "$installer" || fail "Docker's installer couldn't be downloaded from get.docker.com." \
                "Check that this machine reaches the internet:  curl -sI https://get.docker.com" "$(net_hint)"
            if command -v apt-get > /dev/null 2>&1; then wait_for_apt; fi
            if ! sh "$installer" > /var/log/gitberth-docker-install.log 2>&1; then
                rm -f "$installer"
                if grep -q 'Could not get lock' /var/log/gitberth-docker-install.log; then
                    fail "another program was installing packages, so Docker couldn't be installed." "Wait a few minutes, then run this again."
                fi
                fail "Docker's installer failed." "What it said is in /var/log/gitberth-docker-install.log (the last lines:)" \
                    "$(tail -n 5 /var/log/gitberth-docker-install.log)"
            fi
            rm -f "$installer"
        fi
    fi
    # Ubuntu's snap of Docker can't open most folders, /opt among them, and isn't Docker's own build.
    if [ "$engine" = docker ] && { case "$(command -v docker)" in /snap/*) true ;; *) false ;; esac || { command -v snap > /dev/null 2>&1 && snap list docker > /dev/null 2>&1; }; }; then
        fail "Docker on this machine is the snap package, which can't use the folders Gitberth needs (/opt among them)." \
            "Remove it, then run this again and the installer puts in Docker's own packages:" \
            "    snap remove --purge docker      (this deletes the snap's containers, images and volumes)"
    fi
    if [ "$engine" = docker ]; then
        docker_up || start_docker || fail "Docker is installed but isn't running, and couldn't be started." \
            "See why with:  systemctl status docker   or   journalctl -u docker"
        if docker version 2> /dev/null | grep -qi podman; then
            # Podman's own command is here, but too old to run Gitberth on.
            if command -v podman > /dev/null 2>&1 && [ "$podman_major" -lt 5 ]; then fail "$podman_too_old" "Update Podman, then run this again."; fi
            fail "this machine's Docker socket is Podman's, and Podman's own command isn't here." \
                "Install Podman (rootful), or Docker Engine (https://docs.docker.com/engine/install/), then run this again."
        fi
    fi
    # The engine's architecture, and where it keeps its data: Podman's own say so on Podman (its docker command, when it's
    # podman-docker's, doesn't know Docker's fields for them).
    if [ "$engine" = podman ]; then
        engine_name=Podman; engine_cmd=podman; store_default=/var/lib/containers/storage
        engine_arch="$(podman info --format '{{.Host.Arch}}' 2> /dev/null || true)"
        docker_root="$(podman info --format '{{.Store.GraphRoot}}' 2> /dev/null || true)"
    else
        engine_name=Docker; engine_cmd=docker; store_default=/var/lib/docker
        engine_arch="$(docker version --format '{{.Server.Arch}}' 2> /dev/null || true)"
        docker_root="$(docker info --format '{{.DockerRootDir}}' 2> /dev/null || true)"
    fi
    case "$engine_arch" in
        '' | amd64 | arm64) ;;
        *) fail "$engine_name on this machine runs $engine_arch containers, and Gitberth's image is for amd64 and arm64." \
            "Install the 64-bit version of the operating system and $engine_name, then run this again." ;;
    esac
    # Room for Gitberth's image (about 400 MB) and its first data, where the engine keeps them.
    free_kb="$(df -Pk "${docker_root:-$store_default}" 2> /dev/null | awk 'NR == 2 {print $4}')"
    case "$free_kb" in '' | *[!0-9]*) free_kb="" ;; esac
    if [ -n "$free_kb" ] && [ "$free_kb" -lt 1048576 ]; then
        fail "there's only $((free_kb / 1024)) MB free where $engine_name keeps its data (${docker_root:-$store_default}); Gitberth needs about 1 GB." \
            "Free some space ($engine_cmd system df shows what $engine_name uses), then run this again."
    fi
    if [ "$engine" = docker ]; then
        version="$(docker version --format '{{.Server.Version}}' 2> /dev/null || echo 0)"
        major="${version%%.*}"
        case "$major" in '' | *[!0-9]*) major=0 ;; esac
        [ "$major" -ge 25 ] || fail "Docker $version is too old: Gitberth needs Docker 25 or later." \
            "Update Docker from Docker's own packages (https://docs.docker.com/engine/install/), then run this again."
        note "Docker $version"
    fi

    if ! docker compose version > /dev/null 2>&1; then
        say "Installing Docker Compose"
        if command -v apt-get > /dev/null 2>&1 && { wait_for_apt; apt-get install -y -qq docker-compose-plugin > /dev/null 2>&1; }; then :
        elif [ -f /etc/alpine-release ] && apk add --no-cache docker-cli-compose > /dev/null 2>&1; then :
        else install_compose_binary || true; fi
        docker compose version > /dev/null 2>&1 || fail "Docker Compose couldn't be installed." \
            "Install Docker's compose plugin (https://docs.docker.com/compose/install/linux/), then run this again."
    fi
    compose_version="$(docker compose version --short 2> /dev/null | sed 's/^v//')"
    compose_major="${compose_version%%.*}"; compose_minor="${compose_version#*.}"; compose_minor="${compose_minor%%.*}"
    case "$compose_major$compose_minor" in '' | *[!0-9]*) compose_major=0; compose_minor=0 ;; esac
    if [ "$compose_major" -lt 2 ] || { [ "$compose_major" -eq 2 ] && [ "$compose_minor" -lt 20 ]; }; then
        fail "Docker Compose $compose_version is too old: Gitberth needs 2.20 or later." \
            "Update Docker's compose plugin (https://docs.docker.com/compose/install/linux/), then run this again."
    fi

    # ---- The Gitberth that's here already ----
    existing="$(docker ps -aq --filter label=com.docker.compose.project=gitberth --filter label=com.docker.compose.service=gitberth | head -n 1)"
    existing_dir=""; existing_running=no
    if [ -n "$existing" ]; then
        if [ "$(docker container inspect -f '{{.State.Running}}' "$existing" 2> /dev/null)" = true ]; then existing_running=yes; fi
        existing_dir="$(label_of "$existing" com.docker.compose.project.working_dir)"
        files="$(label_of "$existing" com.docker.compose.project.config_files)"
        # Made with other compose files than the installer's (built from source, say): updated the way it was made.
        own=yes
        old_ifs="$IFS"; IFS=,
        for f in $files; do
            case "$f" in "$existing_dir/docker-compose.yml" | "$existing_dir/docker-compose.override.yml") ;; *) own=no ;; esac
        done
        IFS="$old_ifs"
        if [ "$own" = no ] && [ "$use_published" != 1 ]; then
            flags=""
            old_ifs="$IFS"; IFS=,
            for f in $files; do flags="$flags -f ${f#"$existing_dir"/}"; done
            IFS="$old_ifs"
            fail "this Gitberth was set up with its own compose files, not the installer's:" "    $files" "" \
                "Update it the way it was made:" \
                "    cd $existing_dir && git pull && docker compose$flags up -d --build    (git pull if it's built from source)" \
                "Or switch it to the published image (its data is backed up first):" \
                "    $(again GITBERTH_USE_PUBLISHED=1)"
        fi
        if [ -n "$want_dir" ]; then
            case "$want_dir" in /*) ;; *) want_dir="$(pwd -P)/$want_dir" ;; esac
            if [ "${want_dir%/}" != "$existing_dir" ]; then
                fail "Gitberth is installed from $existing_dir already, and one Docker host runs one Gitberth." \
                    "To update it, run this again without GITBERTH_DIR (or with GITBERTH_DIR=$existing_dir)."
            fi
        fi
    fi
    # Any other Gitberth container: one in another Compose project, one run by hand, or a second one.
    for id in $(docker ps -aq); do
        if [ "$id" = "$existing" ]; then continue; fi
        info="$(docker container inspect -f '{{.Name}}|{{.State.Running}}|{{.Config.Image}}' "$id" 2> /dev/null)" || continue
        name="${info%%|*}"; name="${name#/}"; rest="${info#*|}"
        running="${rest%%|*}"; image_of="${rest#*|}"
        case "$name" in gitberth-before-install-*) continue ;; esac
        case "$image_of" in
            *johnhowelljr/gitberth* | gitberth:*) ;;
            *) if [ "$name" != gitberth ]; then continue; fi ;;
        esac
        # Gitberth's own short-lived helpers run its image too.
        if [ -n "$(label_of "$id" gitberth.helper)" ]; then continue; fi
        project="$(label_of "$id" com.docker.compose.project)"
        project_dir="$(label_of "$id" com.docker.compose.project.working_dir)"
        if [ -n "$project" ] && [ "$project" != gitberth ]; then
            fail "Gitberth already runs as $name, in the Compose project $project ($project_dir)." \
                "Update it there:  cd $project_dir && docker compose pull && docker compose up -d"
        fi
        if [ "$name" = gitberth ]; then
            case "$image_of" in *johnhowelljr/gitberth* | gitberth:*) ;; *)
                fail "there's already a container called gitberth, running $image_of." \
                    "Rename or remove it (docker rename gitberth gitberth-old), then run this again." ;;
            esac
            if [ "$(docker container inspect -f '{{.HostConfig.AutoRemove}}' "$id")" = true ]; then
                fail "a gitberth container was started by hand with --rm: stopping it would delete it, and its data with it." \
                    "Copy its data out first:" \
                    "    docker run --rm --volumes-from gitberth -v \"\$PWD\":/backup alpine tar czf /backup/gitberth-data.tgz -C /data ." \
                    "then stop it (docker stop gitberth) and run this again."
            fi
            stray="$id"
        elif [ "$running" = true ]; then
            fail "another Gitberth runs here already, as the container $name." \
                "Two would manage the same containers. Stop it (docker stop $name), or keep it and skip this install."
        fi
    done

    # ---- The folder ----
    dir="${want_dir:-${existing_dir:-/opt/gitberth}}"
    case "$dir" in /*) ;; *) dir="$(pwd -P)/$dir" ;; esac
    mkdir -p "$dir" 2> /dev/null || fail "the folder $dir couldn't be made." "Choose another one with GITBERTH_DIR."
    cd "$dir" || fail "the folder $dir couldn't be opened."
    dir="$(pwd -P)"
    if ! touch "$dir/.gitberth-write-test" 2> /dev/null; then
        fail "nothing can be written in $dir." "Is the disk full or read-only? Fix that, or choose another folder with GITBERTH_DIR."
    fi
    rm -f "$dir/.gitberth-write-test"
    for other in compose.yaml compose.yml docker-compose.yaml; do
        if [ -f "$other" ]; then fail "$dir holds another Compose project ($other)." "Give Gitberth a folder of its own with GITBERTH_DIR."; fi
    done
    if [ -f .env ]; then
        for key in COMPOSE_PROJECT_NAME COMPOSE_FILE COMPOSE_PROFILES; do
            if [ -n "$(env_get .env "$key")" ]; then
                fail "$dir/.env sets $key." "That changes which containers Compose manages. Take the line out, then run this again."
            fi
        done
    fi
    umask 077
    # The compose file: kept as it is, or the current one when there's none or it's an untouched published copy.
    composefile="$dir/docker-compose.yml"
    new_compose=no
    # Kept, but for its socket line (on Podman): the file is still the one someone wrote.
    socket_line=no
    published_copy=no
    if [ -f docker-compose.yml ]; then
        # A published copy pointed at Podman's socket (by this installer, or by hand as the guide says) is still one.
        current="$(sed "s#$PODMAN_SOCK_LINE#$DOCKER_SOCK_LINE#" docker-compose.yml | sha256sum | awk '{print $1}')"
        for known in $OLD_COMPOSE; do if [ "$current" = "$known" ]; then published_copy=yes; fi; done
    fi
    if [ ! -f docker-compose.yml ] || [ "$published_copy" = yes ]; then
        fetch "$RAW/docker-compose.yml" > docker-compose.yml.fetched 2> /dev/null || { rm -f docker-compose.yml.fetched; fail "Gitberth's compose file couldn't be downloaded from GitHub." \
            "Check that this machine reaches it:  curl -sI $RAW/docker-compose.yml" "$(net_hint)"; }
        for_engine docker-compose.yml.fetched > docker-compose.yml.new
        rm -f docker-compose.yml.fetched
        chmod 644 docker-compose.yml.new
        composefile="$dir/docker-compose.yml.new"
        new_compose=yes
    elif [ "$engine" = podman ] && grep -qF -- "$DOCKER_SOCK_LINE" docker-compose.yml; then
        # Kept as it is, but for its socket line: Gitberth finds Podman's socket where it looks for Docker's.
        for_engine docker-compose.yml > docker-compose.yml.new
        chmod 644 docker-compose.yml.new
        composefile="$dir/docker-compose.yml.new"
        new_compose=yes
        socket_line=yes
    fi
    # The settings: the .env there is kept, with any setting given here written into it; a new one is made otherwise.
    envfile="$dir/.env.new"
    printf '' > "$envfile" || fail "nothing can be written in $dir." "Is the disk full or read-only?"
    data=no
    if has_data; then data=yes; fi

    if [ -n "$want_port" ]; then
        case "$want_port" in 0* | *[!0-9]*) fail "GITBERTH_PORT has to be a port number from 1 to 65535, like 8090." ;; esac
        [ "$want_port" -le 65535 ] || fail "GITBERTH_PORT has to be a port number from 1 to 65535, like 8090."
    fi
    if [ -n "$want_image" ]; then
        case "$want_image" in *[!A-Za-z0-9._/:@-]* | [!A-Za-z0-9]*) fail "GITBERTH_IMAGE isn't an image name: $want_image" ;; esac
    fi
    if [ -n "$want_host" ]; then
        case "$want_host" in *[!A-Za-z0-9.:-]*) fail "GITBERTH_PUBLIC_HOST has to be an address or a name, like 192.168.1.50." ;; esac
    fi
    if [ -n "$want_tz" ]; then
        case "$want_tz" in /* | :* | *[!A-Za-z0-9/_+-]*) fail "GITBERTH_TZ has to be a time zone name, like Europe/London." ;; esac
        if [ -d /usr/share/zoneinfo ] && [ ! -f "/usr/share/zoneinfo/$want_tz" ]; then fail "GITBERTH_TZ: there's no time zone called $want_tz."; fi
    fi
    if [ -n "$want_password" ]; then
        case "$want_password" in
            *"'"* | *\\* | " "* | *" " | "	"* | *"	")
                fail "GITBERTH_ADMIN_PASSWORD can't have a single quote ('), a backslash, or spaces at either end." ;;
        esac
        [ "${#want_password}" -ge 10 ] || fail "GITBERTH_ADMIN_PASSWORD needs at least 10 characters."
        nl='
'
        case "$want_password" in *"$nl"*) fail "GITBERTH_ADMIN_PASSWORD can't span lines." ;; esac
    fi
    if [ -n "$want_port" ] || [ -n "$want_image" ]; then
        if { [ "$new_compose" = no ] || [ "$socket_line" = yes ]; } && ! grep -q 'GITBERTH_PORT\|GITBERTH_IMAGE' docker-compose.yml; then
            fail "$dir/docker-compose.yml sets the port and image itself, so GITBERTH_PORT and GITBERTH_IMAGE can't." \
                "Change its lines to  image: \${GITBERTH_IMAGE:-ghcr.io/johnhowelljr/gitberth:latest}  and  - \"\${GITBERTH_PORT:-8080}:8080\"" \
                "or edit them to what you want, then run this again without those settings."
        fi
    fi

    saved=""; made_env=""
    if [ -f .env ]; then
        cat .env > "$envfile"
        for pair in "GITBERTH_PORT=$want_port" "GITBERTH_IMAGE=$want_image" "GITBERTH_PUBLIC_HOST=$want_host" "TZ=$want_tz"; do
            key="${pair%%=*}"; value="${pair#*=}"
            if [ -n "$value" ] && [ "$(env_get "$envfile" "$key")" != "$value" ]; then
                env_set "$envfile" "$key" "$value"
                saved="$saved $key=$value"
            fi
        done
        if [ -n "$want_password" ]; then
            if [ "$data" = yes ]; then
                warn "GITBERTH_ADMIN_PASSWORD only counts on Gitberth's first start, and this one has its data already, so its password stays."
                note "Forgot it? $DOCS/guides/troubleshooting.md#forgot-the-admin-password"
            else
                env_set "$envfile" GITBERTH_ADMIN_PASSWORD "$want_password"
            fi
        fi
    else
        # A password only for a Gitberth that starts afresh: one that has data, or takes it over from the container run by
        # hand, keeps the password it has.
        password=""
        if [ "$data" = no ] && [ -z "$stray" ]; then
            password="${want_password:-$(LC_ALL=C tr -dc 'A-Za-z0-9' < /dev/urandom | head -c 20)}"
        elif [ -n "$want_password" ]; then
            warn "GITBERTH_ADMIN_PASSWORD only counts on Gitberth's first start, and Gitberth has its data already, so its password stays."
        fi
        host="$want_host"
        if [ -z "$host" ]; then host="$(detect_host)"; fi
        tz="$want_tz"
        if [ -z "$tz" ] && command -v timedatectl > /dev/null 2>&1; then tz="$(timedatectl show -p Timezone --value 2> /dev/null || true)"; fi
        if [ -z "$tz" ] && [ -f /etc/timezone ]; then tz="$(head -n 1 /etc/timezone)"; fi
        if [ -z "$tz" ] && [ -L /etc/localtime ]; then tz="$(readlink /etc/localtime | sed 's|.*/zoneinfo/||')"; fi
        case "$tz" in '' | /* | :* | *[!A-Za-z0-9/_+-]*) tz=UTC ;; esac
        {
            printf '# Gitberth'"'"'s settings, made by its installer on %s. See .env.example in its repository.\n' "$(date -u +%Y-%m-%d)"
            if [ -n "$password" ]; then
                printf '# The admin password counts on the first start only: change it in Gitberth (Settings, Admin password) after that.\n'
            else
                printf '# Gitberth had its data already when this file was made, so it keeps the password it has.\n'
            fi
            printf "GITBERTH_ADMIN_PASSWORD='%s'\n" "$password"
            printf "GITBERTH_PUBLIC_HOST='%s'\n" "$host"
            printf "TZ='%s'\n" "$tz"
            [ -n "$want_port" ] && printf "GITBERTH_PORT='%s'\n" "$want_port"
            [ -n "$want_image" ] && printf "GITBERTH_IMAGE='%s'\n" "$want_image"
            :
        } > "$envfile"
        made_env="LAN address ${host:-not found}, time zone $tz"
    fi

    # What Compose makes of the files, as it'll run them: their mistakes show here, before anything changes.
    if ! services="$(dc config --services 2>&1)"; then
        fail "Docker Compose can't read $dir/docker-compose.yml with its settings." "$services"
    fi
    printf '%s\n' "$services" | grep -qx gitberth || fail "$dir/docker-compose.yml has no gitberth service: it isn't Gitberth's." \
        "Give Gitberth a folder of its own with GITBERTH_DIR."
    image="$(dc config --images 2> /dev/null | head -n 1)"
    [ -n "$image" ] || image="ghcr.io/johnhowelljr/gitberth:latest"
    port="$(dc config --format json gitberth 2> /dev/null | awk '
        /"target": *8080[,}]?[ \t]*$/ { t = 1 }
        t && /"published"/ { gsub(/[^0-9]/, ""); print; exit }
        /}/ { t = 0 }')"
    [ -n "$port" ] || port="${want_port:-8080}"

    # ---- Checks: the port, the image, and whether this machine can run containers at all ----
    holder="$(port_holder "$port" "$existing" "$stray")"
    if [ -n "$holder" ]; then
        fail "port $port is taken by the container $holder." "Run this again with another port:" "    $(again "GITBERTH_PORT=$(free_port)")"
    fi
    held_by_gitberth=no
    for id in $existing $stray; do
        if docker port "$id" 8080/tcp 2> /dev/null | grep -q ":$port\$"; then held_by_gitberth=yes; fi
    done
    if [ "$held_by_gitberth" = no ] && port_in_use_on_host "$port"; then
        fail "port $port is already in use on this machine." "Run this again with another port:" "    $(again "GITBERTH_PORT=$(free_port)")"
    fi

    say "Pulling $image"
    if ! out="$(docker pull -q "$image" 2>&1)"; then
        if docker image inspect "$image" > /dev/null 2>&1; then
            warn "The image couldn't be pulled, so the copy already on this machine is used:"
            note "$(printf '%s' "$out" | tail -n 1)"
        else
            fail "the image $image couldn't be pulled." "$out" "Check that this machine reaches ghcr.io:  curl -sI https://ghcr.io" "$(net_hint)"
        fi
    fi
    if ! out="$(docker run --rm --network none --entrypoint true "$image" 2>&1)"; then
        case "$out" in
            *ip_unprivileged_port_start*)
                fail "Docker can't start containers in this LXC: the Proxmox host needs an update." "$out" "" \
                    "This is the late-2025 runc change that older Proxmox LXC packages don't allow. On the Proxmox host:" \
                    "    apt update && apt full-upgrade      (lxc-pve 6.0.5-2 or later, Proxmox VE 9.1+ or 8.4.16+)" \
                    "then restart this LXC and run the installer again. Nesting isn't the problem." ;;
        esac
        if [ "$virt" = lxc ]; then
            fail "Docker can't start containers in this LXC." "$out" "" \
                "Docker needs nesting and keyctl turned on for the LXC. On the Proxmox host, run (with your LXC's ID):" \
                "    pct set <id> --features nesting=1,keyctl=1" \
                "then restart the LXC and run this installer again. If they're on already, update the Proxmox host" \
                "(apt update && apt full-upgrade) and restart the LXC."
        fi
        fail "Docker can't start containers on this machine." "$out"
    fi
    if [ "$start" = no ] && [ -n "$existing" ]; then
        fail "GITBERTH_START=no is for setting up a new machine, and Gitberth is here already." "Run this again without it to update it."
    fi
    # The time zone, against the ones Gitberth's image knows: one given has to be right; a detected one falls back to UTC.
    tz_now="$(env_get "$envfile" TZ)"
    if [ -n "$tz_now" ] && ! docker run --rm --network none --entrypoint test "$image" -f "/usr/share/zoneinfo/$tz_now" > /dev/null 2>&1; then
        if [ -n "$want_tz" ]; then fail "GITBERTH_TZ: there's no time zone called $want_tz."; fi
        if [ -n "$made_env" ]; then
            env_set "$envfile" TZ UTC
            made_env="LAN address ${host:-not found}, time zone UTC (this machine's, $tz_now, isn't one Gitberth knows)"
        fi
    fi

    # ---- Every check passed: the changes ----
    # Each file is replaced in one step (a rename), so a full disk can never leave half of one.
    if [ "$new_compose" = yes ]; then
        if [ "$socket_line" = yes ]; then note "Pointing docker-compose.yml's socket line at Podman's socket ($PODMAN_SOCK)"
        elif [ -f docker-compose.yml ]; then note "Updating docker-compose.yml to the current published one"; fi
        mv docker-compose.yml.new docker-compose.yml || fail "docker-compose.yml couldn't be written in $dir."
        composefile="$dir/docker-compose.yml"
    fi
    if [ -f .env ] && cmp -s .env "$envfile"; then rm -f "$envfile"
    else mv "$envfile" .env || fail ".env couldn't be written in $dir."; fi
    envfile="$dir/.env"
    if [ -n "$saved" ]; then note "Saved in .env:$saved"; fi
    if [ -n "$made_env" ]; then note "Made $dir/.env: $made_env"; fi
    # Podman starts nothing after a reboot by itself: the machine's services start its API service and Gitberth.
    if [ "$engine" = podman ]; then podman_at_boot; fi

    # A Gitberth run by hand gives way: stopped, renamed, kept from starting again, and its data copied to the new one.
    if [ -n "$stray" ]; then
        stray_policy="$(docker container inspect -f '{{.HostConfig.RestartPolicy.Name}}' "$stray")"
        stray_aside="gitberth-before-install-$(date +%Y%m%d%H%M%S)"
        docker stop gitberth > /dev/null 2>&1 || true
        docker rename gitberth "$stray_aside"
        docker update --restart no "$stray_aside" > /dev/null
        note "The gitberth container that was here is stopped and renamed $stray_aside."
        if [ "$data" = no ]; then
            dc create gitberth > /dev/null 2>&1 || fail "Gitberth's container couldn't be created."
            docker run --rm --security-opt label=disable --volumes-from "$stray_aside:ro" -v "$VOLUME:/to" --entrypoint sh "$image" \
                -c 'cp -a /data/. /to/' || fail "the old container's data couldn't be copied over."
            data=yes
            note "Its data was copied over, so Gitberth carries on with its settings, apps and password."
        fi
    fi

    # An update: a copy of Gitberth's data first, in case the new version is one to go back from.
    backup=""
    if [ -n "$existing" ] && [ "$data" = yes ]; then
        running_image="$(docker container inspect -f '{{.Image}}' "$existing" 2> /dev/null || true)"
        new_image="$(docker image inspect -f '{{.Id}}' "$image" 2> /dev/null || true)"
        if [ -n "$new_image" ] && [ "$running_image" != "$new_image" ]; then
            say "Backing up Gitberth's data"
            mkdir -p backups || fail "the folder $dir/backups couldn't be made, so Gitberth wasn't updated." "Is the disk full or read-only?"
            backup="backups/gitberth-data-$(date +%Y%m%d-%H%M%S).tgz"
            dc stop gitberth > /dev/null 2>&1 || true
            docker run --rm --security-opt label=disable -v "$VOLUME:/data:ro" -v "$dir/backups:/backup" --entrypoint sh "$image" \
                -c "umask 077 && tar czf /backup/${backup#backups/} -C /data ." \
                || { dc start gitberth > /dev/null 2>&1 || true; fail "Gitberth's data couldn't be backed up, so it wasn't updated."; }
            # The five newest are kept. The names are the installer's own, so ls is safe here.
            # shellcheck disable=SC2012
            ls -1t backups/gitberth-data-*.tgz 2> /dev/null | tail -n +6 | while read -r old; do rm -f "$old"; done
            note "$dir/$backup"
        fi
    fi

    first=yes
    if [ "$data" = yes ]; then first=no; fi
    if [ "$start" = no ]; then
        dc create gitberth > /dev/null 2>&1 || fail "Gitberth's container couldn't be created."
        printf '\n%sGitberth is set up, not started%s (GITBERTH_START=no).\n' "$G" "$N"
        printf '  Its data volume is %s. Start it with:  cd %s && %sdocker compose up -d\n\n' "$VOLUME" "$dir" "$(compose_host)"
        finished=yes
        return 0
    fi

    # ---- Start it, and wait until its page answers ----
    say "Starting Gitberth"
    if ! out="$(dc up -d gitberth 2>&1)"; then
        case "$out" in
            *"address already in use"* | *"port is already allocated"*)
                fail "port $port is already in use." "Run this again with another port:" "    $(again "GITBERTH_PORT=$(free_port)")" ;;
        esac
        fail "Docker Compose couldn't start it." "$out"
    fi
    container="$(docker ps -aq --filter label=com.docker.compose.project=gitberth --filter label=com.docker.compose.service=gitberth --no-trunc | head -n 1)"
    bound="$(dc port gitberth 8080 2> /dev/null | head -n 1)"
    probe_host="${bound%:*}"
    case "$probe_host" in '' | 0.0.0.0 | '[::]' | '::') probe_host=127.0.0.1 ;; esac
    if [ -n "$bound" ] && [ -n "${bound##*:}" ]; then port="${bound##*:}"; fi
    i=0
    until probe "http://$probe_host:$port/login"; do
        i=$((i + 1))
        state="$(docker container inspect -f '{{.State.Status}}' "$container" 2> /dev/null || echo missing)"
        if [ "$i" -ge 90 ] || [ "$state" = exited ] || [ "$state" = dead ] || [ "$state" = missing ]; then
            printf '\n' >&2
            dc ps -a >&2 || true
            printf '\n%sIts log:%s\n' "$B" "$N" >&2
            dc logs --tail 60 gitberth >&2 || true
            fail "Gitberth started, but its page didn't answer on port $port (the container is $state)." \
                "Its log is above. If it's a problem with this machine, fix it and run this again."
        fi
        sleep 2
    done
    if docker logs "$container" 2>&1 | grep -q "Docker isn't reachable"; then
        if docker info --format '{{.SecurityOptions}}' 2> /dev/null | grep -qi selinux; then
            fail "Gitberth started, but SELinux keeps it from using Docker's socket." \
                "Its docker-compose.yml needs  security_opt: [label=disable]  under the gitberth service, as the published one has."
        fi
        fail "Gitberth started, but it can't reach Docker through /var/run/docker.sock." \
            "Check that the socket is there (ls -l /var/run/docker.sock) and that docker-compose.yml still mounts it."
    fi
    stray_aside_done="$stray_aside"; stray_aside=""

    # ---- Done ----
    shown_version="$(docker image inspect -f '{{ index .Config.Labels "org.opencontainers.image.version" }}' "$image" 2> /dev/null || true)"
    host="$(container_env "$container" GITBERTH_PUBLIC_HOST)"
    [ -n "$host" ] || host="$(detect_host)"
    [ "$probe_host" = 127.0.0.1 ] || host="$probe_host"
    case "$host" in *:*) url_host="[$host]" ;; *) url_host="$host" ;; esac
    # Up to date: the same container, running before as now. Updated: a running one replaced. Running: started here.
    what="is running"
    if [ "$existing_running" = yes ]; then
        case "$container" in "$existing"*) what="was already up to date" ;; *) what="is updated" ;; esac
    fi
    case "$shown_version" in [0-9]*) ;; *) shown_version="" ;; esac
    printf '\n%sGitberth%s %s.%s\n\n' "$G" "${shown_version:+ $shown_version}" "$what" "$N"
    printf '  Open      http://%s:%s\n' "${url_host:-<this machine>}" "$port"
    printf '  Sign in   admin\n'
    if [ "$first" = yes ]; then
        password="$(container_env "$container" GITBERTH_ADMIN_PASSWORD | sed 's/^[ \t]*//; s/[ \t]*$//')"
        if [ -z "$password" ]; then
            password="$(docker exec "$container" cat /data/initial-admin-password 2> /dev/null | tr -d '\r\n')"
        fi
        printf '  Password  %s\n' "${password:-see  docker exec $container cat /data/initial-admin-password}"
        printf '            (change it in Settings once you'"'"'re in; it'"'"'s in %s/.env until then)\n' "$dir"
    else
        printf '  Password  your existing one (Gitberth had its data already)\n'
        printf '            Forgot it? %s/guides/troubleshooting.md#forgot-the-admin-password\n' "$DOCS"
    fi
    if [ -n "$host" ] && [ "$probe_host" = 127.0.0.1 ] && ! probe "http://$url_host:$port/login"; then
        printf '\n'
        warn "This machine couldn't open http://$url_host:$port itself. If other devices can't either, set this machine's"
        warn "LAN address with GITBERTH_PUBLIC_HOST, or check its firewall."
    elif [ "$wsl" = yes ] && [ -z "$want_host" ]; then
        printf '\n'
        warn "This is WSL: http://$url_host:$port works from this PC only. For other devices, turn on WSL's mirrored networking"
        warn "(or forward the port in Windows), then run this again with GITBERTH_PUBLIC_HOST set to the PC's LAN address."
    fi
    if [ -n "$backup" ]; then printf '\n  Gitberth'"'"'s data from before the update: %s/%s\n' "$dir" "$backup"; fi
    if [ -n "$stray_aside_done" ]; then
        printf '\n  The old gitberth container is kept, stopped, as %s.\n' "$stray_aside_done"
        printf '  Remove it, with its data, once you'"'"'re happy:  docker rm -v %s\n' "$stray_aside_done"
    fi
    if [ "$engine" = podman ]; then
        printf '\n  It runs on Podman. Compose talks to it with  %sdocker compose ...  in %s\n' "$(compose_host)" "$dir"
        after_reboot
    fi
    printf '\n  To update it later, run this installer again.\n'
    printf '  Docs: %s/README.md\n\n' "$DOCS"
    finished=yes
}

main "$@" < /dev/null
