#!/bin/sh
# The rig's inner half. It runs inside the rig's own Docker engine container (gitberth-e2e, docker:dind), against that
# engine, which nothing but the rig uses. run.sh copies the tree to /e2e/src first, then calls:
#   inner.sh up              build what changed and (re)start only what changed: stand-ins, Gitberth, fake cloudflared
#   inner.sh reset           a fresh Gitberth (data wiped, every app and its containers, images and volumes removed) and
#                            empty stand-ins
#   inner.sh test [args]     collect every scenario file (one that doesn't import stops the run), run the scenarios
#                            (pytest args; the results also go to /e2e/out/junit.xml), then print the report
#   inner.sh logs [what] [n] gitberth, standin, cloudflared, or any container's name
#   inner.sh password        the rig's admin password, for a person who wants to look at the UI
#   inner.sh ui-setup        after a reset: what the UI tests (tests/Gitberth.UiTests) look at, as a long-lived install
#                            has it: the Git apps orb and kanban (scenarios/ui_setup.py, its report in /e2e/out/setup), a
#                            Postgres started by hand on the shared network, the samples (E2E_UI_SAMPLES names them) on
#                            ports 9100 and up, and something listening on the host's ports 22 and 2375
#   inner.sh ui-clean        those taken away again (a reset takes them too)
#   inner.sh coverage        a coverage run's results so far, into /e2e/out/coverage (after the UI tests)
# E2E_TEST_TIMINGS (from run.sh, through docker exec) reaches docker compose from this script's environment: unset, the
# rig's compose file gives Gitberth its shorter waits; empty, none. E2E_TEMPLATES goes on to the scenarios.
# E2E_COVERAGE=1 (run.sh --coverage): Gitberth is the coverage build (tests/coverage/Dockerfile, compiled with the SDK
# image E2E_COV_SDK names), which keeps each start's counts in /e2e/cov/hits; the runner takes the pages' JS coverage;
# after the scenarios, test leaves both as Cobertura in /e2e/out/coverage (server.xml, js.xml).
set -eu

SRC=/e2e/src
E2E=$SRC/tests/e2e
OUT=/e2e/out
LOGS=/e2e/logs
NET=gbe2e
SUBNET=10.89.0.0/24
STANDIN=gbe2e-standin
STANDIN_IP=10.89.0.2
GITBERTH_IP=10.89.0.3
PUBLIC_HOST=${E2E_PUBLIC_HOST:-192.168.70.10}
# The name Gitberth's image runs under: gitberth:e2e, or another tag of it (the docs' screenshots use gitberth:local).
IMAGE=${E2E_GITBERTH_IMAGE:-gitberth:e2e}
ENV_FILE=/e2e/gitberth.env
# A coverage run: tests/coverage's build and scripts, and where the counts go (hits/<each start>/), outside Gitberth.
COVERAGE=${E2E_COVERAGE:-}
COV=$SRC/tests/coverage
COV_DIR=/e2e/cov

say() { echo "[rig] $*"; }
die() { echo "[rig] $*" >&2; exit 1; }

compose() {
  if [ "$COVERAGE" = 1 ]; then
    docker compose -p gitberth -f "$SRC/docker-compose.yml" -f "$E2E/rig/compose.e2e.yml" -f "$COV/compose.coverage.yml" \
      --env-file "$ENV_FILE" "$@"
  else
    docker compose -p gitberth -f "$SRC/docker-compose.yml" -f "$E2E/rig/compose.e2e.yml" --env-file "$ENV_FILE" "$@"
  fi
}

image_id() { docker image inspect -f '{{.Id}}' "$1" 2>/dev/null || true; }
container_image() { docker container inspect -f '{{.Image}}' "$1" 2>/dev/null || true; }
running() { [ "$(docker container inspect -f '{{.State.Running}}' "$1" 2>/dev/null || true)" = "true" ]; }

# build [--pull] <tag> <context> [dockerfile [docker build's options...]]: quiet unless it fails. BuildKit's cache makes
# an unchanged build give the same image, so nothing restarts: without provenance and SBOM attestations, whose timestamps
# would make every build new. --pull, for a build FROM public images only: the rig's engine keeps its images from run to
# run (the regression framework's cache), so each base image is checked for a newer one, as a new engine would pull it;
# what didn't change still comes from the cache.
build() {
  pull=""
  if [ "$1" = --pull ]; then pull=--pull; shift; fi
  tag=$1
  ctx=$2
  log="$LOGS/build-$(echo "$tag" | tr '/:' '__').log"
  mkdir -p "$LOGS"
  shift 2
  if [ -n "${1:-}" ]; then file=$1; shift; set -- -f "$file" "$@"; else set --; fi
  # The Podman rig (E2E_INSTANCE=p) builds with Podman's own builder: BuildKit's attestation flags don't apply there.
  if command -v podman >/dev/null 2>&1; then
    set -- podman build --layers ${pull:+"$pull"} "$@" -t "$tag" "$ctx"
  else
    set -- docker build --progress=plain --provenance=false --sbom=false ${pull:+"$pull"} "$@" -t "$tag" "$ctx"
  fi
  if ! "$@" >"$log" 2>&1; then
    tail -n 80 "$log" >&2
    die "building $tag failed (full log in the rig at $log)"
  fi
}

# wait_http <url> <seconds>
wait_http() {
  i=0
  while [ "$i" -lt "$2" ]; do
    if wget -q -O /dev/null -T 3 "$1" 2>/dev/null; then return 0; fi
    sleep 1
    i=$((i + 1))
  done
  return 1
}

# E2E_HIDE_RIG=1 (the docs' screenshots, shots/run.sh): the rig's own network and containers carry Gitberth's helper
# label, so Gitberth leaves them out of its pages (Apps, Health, Network) and its audit log, as it does its own
# short-lived helpers; it finds the fake cloudflared all the same. Otherwise they carry a label of the rig's that nothing
# reads, and Gitberth shows them as it always has.
if [ "${E2E_HIDE_RIG:-}" = 1 ]; then RIG_LABEL=gitberth.helper=rig; else RIG_LABEL=gbe2e.hidden=no; fi
# Whether a container (or, with --network, the network) carries RIG_LABEL. A run of the other kind may have made it (the
# screenshots after other tests on the same rig, as a regression run's queue does), and Docker can't change a label: so
# the network, the stand-ins and the fake cloudflared are made again with this run's, else Gitberth would show them in
# the screenshots (and a backup there would take them along), or hide them from the other tests.
rig_labeled() {
  if [ "$1" = --network ]; then
    got=$(docker network inspect -f "{{index .Labels \"${RIG_LABEL%%=*}\"}}" "$2" 2>/dev/null || true)
  else
    got=$(docker container inspect -f "{{index .Config.Labels \"${RIG_LABEL%%=*}\"}}" "$1" 2>/dev/null || true)
  fi
  [ "$got" = "${RIG_LABEL#*=}" ]
}

network() {
  if docker network inspect "$NET" >/dev/null 2>&1 && ! rig_labeled --network "$NET"; then
    # Made by a run of the other kind: Gitberth and the stand-ins taken off it (both start again below: up_standin,
    # up_gitberth), and whatever else is on it, then made anew.
    say "the rig's network carries the other kind of run's label: making it again"
    compose down --remove-orphans >"$LOGS/compose-down.log" 2>&1 || true
    docker rm -f "$STANDIN" >/dev/null 2>&1 || true
    for c in $(docker network inspect -f '{{range .Containers}}{{.Name}} {{end}}' "$NET" 2>/dev/null || true); do
      docker network disconnect -f "$NET" "$c" >/dev/null 2>&1 || true
    done
    docker network rm "$NET" >/dev/null || die "the rig's network $NET couldn't be removed"
  fi
  docker network inspect "$NET" >/dev/null 2>&1 || docker network create --subnet "$SUBNET" --label "$RIG_LABEL" "$NET" >/dev/null
  for v in gbe2e-state gbe2e-trust; do docker volume inspect "$v" >/dev/null 2>&1 || docker volume create "$v" >/dev/null; done
}

up_standin() {
  build --pull gbe2e-standin:latest "$E2E" "$E2E/standins/Dockerfile"
  if [ "$(container_image "$STANDIN")" != "$(image_id gbe2e-standin:latest)" ] || ! running "$STANDIN" || ! rig_labeled "$STANDIN"; then
    docker rm -f "$STANDIN" >/dev/null 2>&1 || true
    docker run -d --name "$STANDIN" --hostname "$STANDIN" --network "$NET" --ip "$STANDIN_IP" --restart unless-stopped \
      -v gbe2e-state:/state -v gbe2e-trust:/trust -e E2E_GITBERTH_URL=http://gitberth:8080 \
      --label gbe2e.part=standin --label "$RIG_LABEL" gbe2e-standin:latest >/dev/null
    say "stand-ins started"
  fi
  wait_http "http://$STANDIN_IP:8099/__control/health" 60 || { docker logs --tail 60 "$STANDIN"; die "the stand-ins didn't answer"; }
}

write_env() {
  pw=$(docker exec "$STANDIN" cat /state/admin-password)
  [ "$IMAGE" = gitberth:e2e ] || docker tag gitberth:e2e "$IMAGE"
  (umask 077 && cat >"$ENV_FILE" <<EOF
GITBERTH_IMAGE=$IMAGE
GITBERTH_ADMIN_PASSWORD=$pw
GITBERTH_PUBLIC_HOST=$PUBLIC_HOST
GITBERTH_PORT=8080
TZ=UTC
E2E_STANDIN_IP=$STANDIN_IP
E2E_GITBERTH_IP=$GITBERTH_IP
EOF
  )
}

wait_gitberth() {
  wait_http "http://$GITBERTH_IP:8080/login" 180 || { docker logs --tail 80 gitberth 2>&1; die "Gitberth didn't answer on /login"; }
}

start_gitberth() {
  write_env
  [ "$COVERAGE" != 1 ] || mkdir -p "$COV_DIR/hits"
  compose up -d --remove-orphans gitberth >"$LOGS/compose.log" 2>&1 || { cat "$LOGS/compose.log"; die "docker compose up failed"; }
  wait_gitberth
  # The waits Gitberth really has (only that one variable is printed: its environment holds the admin password too).
  timings=$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' gitberth | sed -n 's/^GITBERTH_TEST_TIMINGS=//p')
  say "Gitberth's test timings: ${timings:-none (production timings)}"
}

up_gitberth() {
  before=$(image_id gitberth:e2e)
  say "building Gitberth from the tree (only what changed; the very first build takes a few minutes)"
  if [ "$COVERAGE" = 1 ]; then
    # The coverage build is gitberth:e2e, so whatever starts gitberth:e2e starts it (a newer version scenario 44 builds
    # FROM it, and its way back): the image as it ships (gitberth:e2e-plain) with its /app compiled by the unit run's SDK
    # and instrumented. gitberth:e2e-covtool makes the report.
    sdk=${E2E_COV_SDK:-mcr.microsoft.com/dotnet/sdk:10.0}
    # Its /app is replaced by the coverage build's, so it's built without ReadyToRun: what that compiles ahead of time
    # would be thrown away, and it makes the build half again as long.
    build --pull gitberth:e2e-plain "$SRC" "$SRC/Dockerfile" --build-arg READYTORUN=false
    say "building the coverage build (tests/coverage/Dockerfile, compiled with $sdk)"
    build gitberth:e2e-covtool "$SRC" "$COV/Dockerfile" --target tool --build-arg "SDK=$sdk"
    build gitberth:e2e "$SRC" "$COV/Dockerfile" --build-arg "SDK=$sdk" --build-arg BASE=gitberth:e2e-plain
  else
    build --pull gitberth:e2e "$SRC"
  fi
  [ "$before" = "$(image_id gitberth:e2e)" ] || say "Gitberth's image changed"
  # The CA bundle Gitberth trusts: its own image's system CAs, plus the rig's test CA.
  docker run --rm --entrypoint sh -v gbe2e-trust:/trust gitberth:e2e -c \
    'cat /etc/ssl/certs/ca-certificates.crt /trust/ca.pem >/trust/gitberth-bundle.pem.new && mv /trust/gitberth-bundle.pem.new /trust/gitberth-bundle.pem'
  start_gitberth
}

# The stand-ins' container back on the rig's network alone: a scenario that ran the fake cloudflared on another network
# joined the stand-ins to that one (engine.py, recreate_fake_cloudflared).
standin_home() {
  for n in $(docker container inspect -f '{{range $k, $v := .NetworkSettings.Networks}}{{$k}} {{end}}' "$STANDIN" 2>/dev/null || true); do
    [ "$n" = "$NET" ] || docker network disconnect -f "$n" "$STANDIN" >/dev/null 2>&1 || true
  done
}

up_cloudflared() {
  # Built from standins/: it reads ingress with the stand-ins' ingress.py.
  build --pull gbe2e-cloudflared:fake "$E2E/standins" "$E2E/standins/cloudflared/Dockerfile"
  token=$(wget -q -O - "http://$STANDIN_IP:8099/__control/cloudflare/cloudflared-token")
  # Recreated when its image or the tunnel changed, when a run of the other kind started it (rig_labeled), or when a
  # scenario left it on another network than the host's. On the host's network, like the live install's, its edge port
  # (7844) is where the stand-in sends the tunnel's traffic.
  if [ "$(container_image cloudflare-tunnel)" != "$(image_id gbe2e-cloudflared:fake)" ] || ! running cloudflare-tunnel \
     || ! rig_labeled cloudflare-tunnel \
     || [ "$(docker container inspect -f '{{.HostConfig.NetworkMode}}' cloudflare-tunnel 2>/dev/null || true)" != "host" ] \
     || ! docker container inspect -f '{{json .Args}}' cloudflare-tunnel 2>/dev/null | grep -qF "$token"; then
    docker rm -f cloudflare-tunnel >/dev/null 2>&1 || true
    standin_home
    docker run -d --name cloudflare-tunnel --network host --restart unless-stopped -e STANDIN="http://$STANDIN_IP:8099" \
      -e E2E_NETWORK=host --label gbe2e.part=cloudflared --label "$RIG_LABEL" gbe2e-cloudflared:fake tunnel run --token "$token" >/dev/null
    say "fake cloudflared started"
  fi
  # It's running the tunnel once the stand-in has heard from it. One that runs a newer version than the stand-in now has
  # (its state was lost) ignores the older ones, as cloudflared does, until it restarts and takes the current one.
  i=0
  until wget -q -O - "http://$STANDIN_IP:8099/__control/cloudflare/connector" 2>/dev/null | grep -q '"runs_current": *true'; do
    i=$((i + 1))
    if [ "$i" -eq 15 ]; then docker restart cloudflare-tunnel >/dev/null 2>&1 || true; fi
    if [ "$i" -ge 40 ]; then docker logs --tail 40 cloudflare-tunnel 2>&1; die "the fake cloudflared doesn't run the tunnel"; fi
    sleep 1
  done
}

up() {
  network
  up_standin
  up_gitberth
  up_cloudflared
  build --pull gbe2e-runner:latest "$E2E/scenarios"
  # The `gitberth` command line, as a release publishes it, for scenario 71 (tests/e2e/rig/cli).
  build gbe2e-cli:latest "$SRC" "$E2E/rig/cli/Dockerfile"
  say "up: Gitberth http://$GITBERTH_IP:8080 (inside), stand-ins $STANDIN ($STANDIN_IP)"
}

# Every app Gitberth made in the rig's engine: its containers (and helpers), images and volumes. The lists split into one
# argument each on purpose.
# shellcheck disable=SC2086
remove_apps() {
  ids=$(docker ps -aq --filter label=gitberth.managed=true)
  [ -z "$ids" ] || docker rm -f $ids >/dev/null 2>&1 || true
  if [ "$RIG_LABEL" = gitberth.helper=rig ]; then
    # Gitberth's own helpers; the rig's stand-ins and cloudflared carry the label too (E2E_HIDE_RIG), and stay.
    ids=$(docker ps -a --filter label=gitberth.helper --format '{{.ID}} {{.Label "gbe2e.part"}}' | awk '$2 == "" { print $1 }')
  else
    ids=$(docker ps -aq --filter label=gitberth.helper)
  fi
  [ -z "$ids" ] || docker rm -f $ids >/dev/null 2>&1 || true
  images=$(docker image ls --format '{{.Repository}}:{{.Tag}}' | grep '^gitberth/' || true)
  [ -z "$images" ] || docker rmi -f $images >/dev/null 2>&1 || true
  volumes=$(docker volume ls -q | grep '^gb-' || true)
  [ -z "$volumes" ] || docker volume rm -f $volumes >/dev/null 2>&1 || true
  # Compose apps' own networks (gb-<slug>_default).
  networks=$(docker network ls --format '{{.Name}}' | grep '^gb-' || true)
  [ -z "$networks" ] || docker network rm $networks >/dev/null 2>&1 || true
  for n in gitberth gitberth-lan; do docker network rm "$n" >/dev/null 2>&1 || true; done
}

# ---- the UI tests' world (inner.sh ui-setup): what a long-lived install has beside Gitberth's own apps

# Each container started by hand carries the label, so ui-clean and a reset find it. The samples and the listeners run
# busybox's httpd under a local name (gitberth-sample-*), which Gitberth never asks a registry about, as it never asks
# about the real samples' images.
UI_LABEL=gbe2e.ui=1
UI_BUSYBOX=${E2E_UI_BUSYBOX:-busybox:1.37}
UI_POSTGRES=${E2E_UI_POSTGRES:-postgres:18}
UI_SAMPLE_IMAGE=gitberth-sample-ui:1

ui_clean() {
  ids=$(docker ps -aq --filter "label=$UI_LABEL")
  # The IDs, one word each.
  # shellcheck disable=SC2086
  [ -z "$ids" ] || docker rm -fv $ids >/dev/null 2>&1 || true
  docker image rm "$UI_SAMPLE_IMAGE" >/dev/null 2>&1 || true
}

# ui_sample <name> <host port> <memory>: a container that answers HTTP on its port 8080, published on the host's port,
# with the memory limit check-on-docker.sh gives it.
ui_sample() {
  docker run -d --name "$1" --restart unless-stopped --label "$UI_LABEL" --label "gitberth.sample=$1" --memory "$3" \
    -p "$2:8080" "$UI_SAMPLE_IMAGE" sh -c "mkdir -p /www && echo '<h1>$1</h1>' >/www/index.html && exec httpd -f -p 8080 -h /www" \
    >/dev/null
}

ui_setup() {
  mkdir -p "$OUT"
  rm -rf "${OUT:?}"/* 2>/dev/null || true
  ui_clean
  pw=$(docker exec "$STANDIN" cat /state/admin-password)
  docker rm -f gbe2e-runner >/dev/null 2>&1 || true
  # Gitberth's own part, through its pages: the Git apps, pinned, and kanban's variables.
  rc=0
  runner --junitxml=/out/junit.xml /e2e/scenarios/ui_setup.py || rc=$?
  mkdir -p "$OUT/setup"
  for f in "$OUT"/*; do
    [ -e "$f" ] || continue
    case $f in "$OUT/setup"|"$OUT/jscov") ;; *) mv "$f" "$OUT/setup/" ;; esac
  done
  cat "$OUT/setup/report.txt" 2>/dev/null || echo "(no report: pytest exited with $rc before writing one)"
  # The rest by hand, as their owner started them: a Postgres on the shared network (Gitberth makes the network with
  # its first app; here if it hasn't), not published.
  docker network inspect gitberth >/dev/null 2>&1 || docker network create gitberth >/dev/null
  docker image inspect "$UI_POSTGRES" >/dev/null 2>&1 || docker pull -q "$UI_POSTGRES" >/dev/null || say "couldn't pull $UI_POSTGRES"
  docker run -d --name postgres --restart unless-stopped --network gitberth --label "$UI_LABEL" \
    -e POSTGRES_PASSWORD="$(head -c 18 /dev/urandom | base64 | tr -dc 'A-Za-z0-9')" "$UI_POSTGRES" >/dev/null || rc=1
  docker image inspect "$UI_BUSYBOX" >/dev/null 2>&1 || docker pull -q "$UI_BUSYBOX" >/dev/null || say "couldn't pull $UI_BUSYBOX"
  docker tag "$UI_BUSYBOX" "$UI_SAMPLE_IMAGE" || rc=1
  # The samples (tests/samples), as tests/samples/check-on-docker.sh --keep leaves them: their index on 9100, each one
  # from 9101 up.
  ui_sample sample-index 9100 64m || rc=1
  port=9101
  n=0
  for name in ${E2E_UI_SAMPLES:-}; do
    ui_sample "sample-$name" "$port" 1g || rc=1
    port=$((port + 1))
    n=$((n + 1))
  done
  # The host's own listeners, which the Network page names by their ports: SSH (22) and Docker's API (2375). On the
  # host's network, and one of Gitberth's helpers by its label, so the sockets are the host's, not a container's.
  docker run -d --name gbe2e-ui-hostports --network host --restart unless-stopped --label "$UI_LABEL" \
    --label gitberth.helper=rig "$UI_SAMPLE_IMAGE" sh -c 'mkdir -p /www && httpd -p 22 -h /www && exec httpd -f -p 2375 -h /www' \
    >/dev/null || rc=1
  say "ui-setup: orb and kanban (above), postgres, sample-index and $n sample(s) from port 9101, listeners on 22 and 2375"
  return "$rc"
}

reset() {
  say "reset: a fresh Gitberth with no apps, and empty stand-ins"
  compose down -v --remove-orphans >"$LOGS/compose-down.log" 2>&1 || true
  # Off Gitberth's network before it's removed (a network with containers on it can't be): the stand-ins, and a fake
  # cloudflared a scenario left off the host's network (up_cloudflared below makes it again, on the host's).
  standin_home
  [ "$(docker container inspect -f '{{.HostConfig.NetworkMode}}' cloudflare-tunnel 2>/dev/null || echo host)" = "host" ] \
    || docker rm -f cloudflare-tunnel >/dev/null 2>&1 || true
  remove_apps
  ui_clean
  wget -q -O /dev/null --post-data='{}' --header='Content-Type: application/json' "http://$STANDIN_IP:8099/__control/reset" \
    || die "the stand-ins didn't reset"
  # Counts start afresh too: those of the Gitberth just stopped, and any an earlier run left.
  rm -rf "${COV_DIR:?}/hits" "$COV_DIR/meta" "$COV_DIR/sum.hits"
  start_gitberth
  # The fake cloudflared starts afresh too (its log, and the configuration it runs), on the host's network.
  docker restart cloudflare-tunnel >/dev/null 2>&1 || true
  up_cloudflared
}

# runner [pytest args]: pytest in the scenario runner, against this rig.
runner() {
  # The runner sees GitHub's, GitLab's and Cloudflare's names as Gitberth does (the stand-in, trusted through the rig's
  # CA), so a scenario can call them as Gitberth would, and nothing in it can reach the real ones.
  hosts=""
  for h in github.com www.github.com api.github.com codeload.github.com uploads.github.com raw.githubusercontent.com \
           objects.githubusercontent.com api.cloudflare.com gitlab.e2e.test gitlab.com \
           bitbucket.org api.bitbucket.org git.e2e.test \
           api.vercel.com api.netlify.com api.heroku.com api.render.com backboard.railway.com api.fly.io api.machines.dev; do
    hosts="$hosts --add-host $h:$STANDIN_IP"
  done
  # The tree's own docs pictures, read-only: the docs' screenshots keep only a picture that looks different.
  docs=""
  [ ! -d "$SRC/docs/images" ] || docs="-v $SRC/docs/images:/docs-images:ro -e E2E_DOCS_IMAGES=/docs-images"
  # With STDIN=-i (run.sh's E2E_STDIN=1, the run itself only): this script's stdin goes to pytest, which reads it once
  # into memory before anything else (scenarios/e2e/given.py, loaded first as a plugin).
  given=""
  [ -z "${STDIN:-}" ] || given="-p e2e.given"
  # shellcheck disable=SC2086
  docker run --rm ${STDIN:-} --name gbe2e-runner --network "$NET" --shm-size 1g --label "$RIG_LABEL" $hosts $docs \
    -v gbe2e-trust:/trust:ro -e SSL_CERT_FILE=/trust/gitberth-bundle.pem \
    -v /var/run/docker.sock:/var/run/docker.sock -v "$E2E":/e2e:ro -v gitberth_gitberth-data:/gbdata -v "$OUT":/out \
    -e E2E_GITBERTH_URL=http://gitberth:8080 -e E2E_STANDIN_URL="http://$STANDIN:8099" -e E2E_ADMIN_PASSWORD="$pw" \
    -e E2E_PUBLIC_HOST="$PUBLIC_HOST" -e E2E_KEEP="${E2E_KEEP:-}" -e E2E_TEMPLATES="${E2E_TEMPLATES:-}" \
    -e E2E_SHOTS_ONLY="${E2E_SHOTS_ONLY:-}" -e E2E_GITBERTH_CONTAINER=gitberth -e E2E_OUT=/out -e E2E_COVERAGE="$COVERAGE" \
    -w /e2e/scenarios gbe2e-runner:latest python3 -m pytest -p no:cacheprovider $given "$@"
}

# helper <image> <args>: a short-lived container of the rig's for the coverage's scripts, on no network.
helper() {
  image=$1
  shift
  docker run --rm --network none --label "$RIG_LABEL" -v "$COV_DIR:/cov" -v "$COV:/tool:ro" -v "$OUT:/out" -v "$SRC:/src:ro" \
    "$image" "$@"
}

# A coverage run's results, after its scenarios, into $OUT/coverage: Gitberth is stopped (it writes its last start's
# counts as it stops), every start's counts are added up (hits.py) and reported by coverlet itself in the tool image
# (report.sh: server.xml), and the pages' JS coverage is turned into Cobertura lines (jscov.py: js.xml). The state and
# where the counts go come from the build that ran (its container; else gitberth:e2e). Then Gitberth starts again, as a
# run leaves it. Nothing here fails the run: what's missing is said.
collect_coverage() {
  mkdir -p "$OUT/coverage" "$COV_DIR"
  docker stop -t 120 gitberth >/dev/null 2>&1 || true
  rm -rf "$COV_DIR/meta" "$COV_DIR/sum.hits"
  mkdir -p "$COV_DIR/meta"
  if ! docker cp gitberth:/cov/. "$COV_DIR/meta" >/dev/null 2>&1; then
    docker rm -f gbe2e-covmeta >/dev/null 2>&1 || true
    if docker create --name gbe2e-covmeta --label "$RIG_LABEL" gitberth:e2e >/dev/null 2>&1; then
      docker cp gbe2e-covmeta:/cov/. "$COV_DIR/meta" >/dev/null 2>&1 || true
    fi
    docker rm -f gbe2e-covmeta >/dev/null 2>&1 || true
  fi
  hits=$(cat "$COV_DIR/meta/hits-path.txt" 2>/dev/null || true)
  if [ -z "$hits" ]; then
    say "coverage: Gitberth's image has no coverage state (/cov/hits-path.txt): no server.xml"
  elif ! helper gbe2e-runner:latest python3 /tool/hits.py sum /cov/hits "${hits##*/}" /cov/sum.hits \
        --lifetimes /out/coverage/lifetimes.txt >"$LOGS/coverage-hits.log" 2>&1; then
    cat "$LOGS/coverage-hits.log"
    say "coverage: no start of Gitberth left counts: no server.xml"
  else
    say "coverage: $(tail -n 1 "$LOGS/coverage-hits.log") (each in out/coverage/lifetimes.txt)"
    if helper gitberth:e2e-covtool sh /cov-tool/report.sh /cov/meta/state.xml.gz /cov/meta/hits-path.txt /cov/sum.hits \
         /out/coverage/server.xml >"$LOGS/coverage-report.log" 2>&1; then
      say "coverage: Gitberth's lines in out/coverage/server.xml"
    else
      tail -n 30 "$LOGS/coverage-report.log"
      say "coverage: coverlet's report failed (above): no server.xml"
    fi
  fi
  if helper gbe2e-runner:latest python3 /tool/jscov.py /out/jscov /src /out/coverage/js.xml >"$LOGS/coverage-js.log" 2>&1; then
    say "coverage: $(tail -n 1 "$LOGS/coverage-js.log" | sed 's/^jscov: //; s/ -> .*//'), in out/coverage/js.xml"
  else
    cat "$LOGS/coverage-js.log"
    say "coverage: the JS coverage couldn't be converted: no js.xml"
  fi
  docker start gitberth >/dev/null 2>&1 || true
}

run_tests() {
  mkdir -p "$OUT"
  rm -rf "${OUT:?}"/* 2>/dev/null || true
  pw=$(docker exec "$STANDIN" cat /state/admin-password)
  docker rm -f gbe2e-runner >/dev/null 2>&1 || true
  # Every scenario file must import, the ones this run leaves out too: they import each other's helpers, so a broken
  # one breaks the groups that import it. That takes a few seconds.
  if ! runner --collect-only -q >"$LOGS/collect.log" 2>&1; then
    tail -n 40 "$LOGS/collect.log" >&2
    first=$(grep -m 1 '^ERROR ' "$LOGS/collect.log" || true)
    echo "[rig] a scenario file doesn't import: ${first:-see above}" >&2
    exit 2
  fi
  rm -rf "${OUT:?}"/* 2>/dev/null || true
  rc=0
  # run.sh's E2E_STDIN=1: the run (not the import check above) gets this script's stdin.
  [ "${E2E_STDIN:-}" != 1 ] || STDIN=-i
  runner --junitxml=/out/junit.xml "$@" || rc=$?
  STDIN=
  echo "===== E2E REPORT ====="
  cat "$OUT/report.txt" 2>/dev/null || echo "(no report: pytest exited with $rc before writing one)"
  echo "===== END OF REPORT ====="
  [ "$COVERAGE" != 1 ] || collect_coverage
  return "$rc"
}

case "${1:-}" in
  up) up ;;
  reset) reset ;;
  test) shift; run_tests "$@" ;;
  logs)
    what=${2:-gitberth}
    case "$what" in standin) what=$STANDIN ;; cloudflared) what=cloudflare-tunnel ;; esac
    docker logs --timestamps --tail "${3:-200}" "$what" 2>&1 ;;
  password) docker exec "$STANDIN" cat /state/admin-password; echo ;;
  status) docker ps -a --format '{{.Names}}\t{{.Image}}\t{{.Status}}' ;;
  ui-setup) ui_setup ;;
  ui-clean) ui_clean ;;
  coverage) collect_coverage ;;
  *) die "usage: inner.sh up | reset | test [pytest args] | logs [what] [lines] | password | status | ui-setup | ui-clean | coverage" ;;
esac
