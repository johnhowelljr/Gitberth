"""Gitberth's edge (gitberth-edge) as the scenarios see it. Every app's domains go through it: a domain's tunnel route goes
to the edge (cloudflared on the host's network reaches it on 127.0.0.1), and the edge's server for the host proxies to the
app. An app without vercel.json's rules gets there in two steps: its server goes into the edge while its route still goes
straight to it, and the route follows once the edge answers for it as the app does (a few seconds)."""
import json

from .engine import docker
from .wait import until

EDGE = "gitberth-edge"
# Where the edge keeps the configuration Gitberth writes.
CONFIG = "/etc/nginx/conf.d/gitberth-edge.conf"


def edge_inspect():
    """gitberth-edge's docker inspect, or None while there's none."""
    found = json.loads(docker("container", "inspect", EDGE, check=False).strip() or "[]")
    return found[0] if found else None


def edge_port():
    """The edge's port on 127.0.0.1, or None while it isn't published (it doesn't run)."""
    out = docker("port", EDGE, "80/tcp", check=False).strip().splitlines()
    try:
        return int(out[0].rsplit(":", 1)[1]) if out else None
    except (IndexError, ValueError):
        return None


def edge_service():
    """Where cloudflared (on the host's network, as in the rig) reaches the edge: http://127.0.0.1:<port>; None while it
    doesn't run."""
    port = edge_port()
    return f"http://127.0.0.1:{port}" if port else None


def edge_config():
    """The configuration the edge runs: its servers and their upstreams."""
    return docker("exec", EDGE, "cat", CONFIG)


def every_path_rule(cloudflare, host):
    """The tunnel's rule for every path of the host (not one of its path rules), or None."""
    return next((r for r in cloudflare.rules_for(host) if not r.get("path")), None)


def through_edge(cloudflare, host):
    """Whether the host's route goes to the edge."""
    rule, service = every_path_rule(cloudflare, host), edge_service()
    return rule is not None and service is not None and rule.get("service") == service


def wait_through_edge(cloudflare, host, timeout=120):
    """Waits until the host's route goes to the edge and cloudflared runs it; returns the rule."""
    until(lambda: through_edge(cloudflare, host), timeout, f"{host}'s route to go to Gitberth's edge", interval=1,
          seen=lambda: {"rule": every_path_rule(cloudflare, host), "edge": edge_service()})
    cloudflare.wait_runs()
    return every_path_rule(cloudflare, host)


def sent_to_edge(visit):
    """Whether cloudflared sent the visit (cloudflare.visit's answer) to the edge."""
    service = edge_service()
    return service is not None and ((visit.get("route") or {}).get("cloudflared") or {}).get("service") == service
