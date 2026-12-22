#!/bin/sh
# Gitberth: a site's functions beside its nginx, written into the image by Gitberth. The functions server is started
# again whenever it stops; nginx serves until the container is told to stop, and then both finish what they're doing.
# Node runs with the C++ libraries it came with (from its own image), and only Node.

supervise() {
  stop=
  child=
  trap 'stop=1; [ -z "$child" ] || kill -TERM "$child" 2>/dev/null' TERM INT
  while [ -z "$stop" ]; do
    LD_LIBRARY_PATH=/srv/gitberth/lib node /srv/gitberth/functions.mjs &
    child=$!
    wait "$child"
    code=$?
    [ -z "$stop" ] || break
    echo "gitberth: the functions server stopped (exit $code); starting it again in a second" >&2
    sleep 1
  done
  [ -z "$child" ] || wait "$child" 2>/dev/null
}

# Image resizing's resolver (vercel.json's images): the container's own DNS, as nginx's entrypoint writes it for a site
# without functions.
if [ -f /etc/nginx/conf.d/gitberth-resolver.inc ]; then
  dns=$(awk 'BEGIN{ORS=" "} $1=="nameserver" {if ($2 ~ ":") {print "["$2"]"} else {print $2}}' /etc/resolv.conf)
  dns=${dns% }
  [ -z "$dns" ] || echo "resolver $dns ipv6=off valid=10s;" > /etc/nginx/conf.d/gitberth-resolver.inc
fi

supervise &
sup=$!
nginx -g 'daemon off;' &
web=$!
told=
trap 'told=1; kill -TERM "$sup" 2>/dev/null; kill -QUIT "$web" 2>/dev/null' TERM INT QUIT
wait "$web"
kill -TERM "$sup" 2>/dev/null
kill -QUIT "$web" 2>/dev/null
wait "$web" 2>/dev/null
wait "$sup" 2>/dev/null
[ -n "$told" ] || { echo "gitberth: nginx stopped by itself" >&2; exit 1; }
exit 0
