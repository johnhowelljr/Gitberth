"""The stand-ins for the hosts Move in reads apps from, never the real ones: Vercel (api.vercel.com), Netlify
(api.netlify.com), Heroku (api.heroku.com), Render (api.render.com), Railway (backboard.railway.com) and Fly.io
(api.fly.io, api.machines.dev). One module, chosen by Host: each host answers its own API's paths, in its own shapes,
from what a scenario loaded. Only a token the scenario loaded for that host is taken; any other (or none) is the host's
401. Every call is recorded by the stand-ins' server (kind "host-<name>", call["host_name"]), and failures are injected
there (POST /__control/failures, by host, method and path): a rule without a body answers in the host's own error shape,
and a 429 carries Retry-After (1 second unless the rule's headers say otherwise). A path a host doesn't answer yet is a
404 marked unrouted.

The control API (/__control/hosts/...):
- POST /hosts/<name>/load: replaces what the host knows, in its own JSON shapes (each host's part below says which);
- GET /hosts/<name>: what it knows now;
- POST /hosts/reset: every host empty again (POST /__control/reset does it too).

Vercel (vercel): {tokens: [...], user: {id, username, name, defaultTeamId}, teams: [Vercel's team objects],
projects: [GET /v9/projects/{id}'s objects; accountId is the team's ID, or the user's for their own account],
env: {projectId: [env objects, values in clear]}, domains: {projectId: [project domain objects]},
routes: {projectId: [routing rule objects]}, bulk_redirects: {projectId: [bulk redirect objects]},
custom_environments: {projectId: [custom environment objects: id, slug, branchMatcher {type, pattern}]} (an env object's
customEnvironmentIds names them),
shared_env: [shared env objects, values in clear, projectId: [...]], decrypt_in_list: true}. An encrypted value is
decrypted in the env list when it's asked with decrypt=true (unless decrypt_in_list is false: then only one at a time,
GET /v1/projects/{id}/env/{envId}); a sensitive or secret one never is. Lists page as Vercel's do (limit, then until
the last item's time), bulk redirects by page and per_page. Move in only reads: nothing here builds or changes a project.

Heroku (heroku): {tokens: [...], token_scopes: {token: ["read", ...]} (optional: every token is "global" unless named here;
config vars need global, read-protected or write-protected, the account global or identity), account: {id, email, name},
teams: [team objects], apps: [app objects: a team's has team {id, name} or the team's name; one without is the
account's own], and, by app ID or name: formation: [formation objects], config_vars: {KEY: value}, domains: [domain
objects; the app's *.herokuapp.com one is added], addons: [add-on objects], attachments: [add-on attachment objects],
buildpacks: [buildpack installation objects], releases: [release objects, newest first], pipeline_couplings: {coupling
object}; slugs: {slugId: slug object}; review_app_configs: {pipelineId: review app config}}. Missing IDs, times and
links are filled in. Every request must ask for version 3 (Accept: application/vnd.heroku+json; version=3), else 406.
Lists page as Heroku's do: by the Range header (id ..; max=200 when there's none), 206 with Next-Range while there are
more.

Netlify (netlify): {tokens: [...], accounts: [account objects: id, name, slug], sites: [site objects: account_slug (or
account_id) names the site's account, the first one's when it's left out; build_settings, published_deploy, ...],
env: {siteId: [env var objects, values in clear]}, shared_env: {accountSlug: [the team's env var objects]},
shared_env_refused: [account slugs whose shared variables the token may not see: 403, as for a member who isn't an
Owner], forms: {siteId: [form objects]}, traffic_splits: {siteId: [split test objects]}, build_hooks: {siteId: [build
hook objects]}, databases: {siteId: connection string}}. Sites and maps may be keyed by site name or ID; missing IDs,
slugs, times and addresses are filled in. A secret variable (is_secret) comes back with no value but in its dev
contexts', as Netlify's does. Sites page as Netlify's do: page and per_page (100 at most), a Link header naming the
next, last, prev and first pages.

Render (render): {tokens: [...], token_owners: {token: [owner IDs]} (optional: a key of the newer kind reads one
workspace; a token not named here reads every owner), owners: [owner objects: id, name, email, type (team|user)],
services: [service objects: type, name, ownerId (the first owner's when it's left out), environmentId, repo, branch,
rootDir, serviceDetails, ...], env_vars: {service: [{key, value}]}, secret_files: {service: [{name, content}]},
custom_domains: {service: [custom domain objects]}, routes: {service: [route objects]}, headers: {service: [header
objects]}, projects: [project objects], environments: [environment objects: projectId (or the project's name)],
blueprints: [blueprint objects: resources [{id or name, type}]], env_groups: [env group objects: serviceLinks (IDs or
names), envVars, secretFiles], postgres: [postgres objects], postgres_connection: {postgres: connection info},
key_value: [key value objects]}. Services, databases and maps may be named by name or ID; missing IDs (srv-, crn-, dpg-,
red-, evg-, evm-, prj-, exs-), slugs, owners, times, an environment's serviceIds and the like are filled in, and a
Postgres's connection info is made up from it when none is loaded. Lists page as Render's do: limit (20 by default, 100
at most), each item in its kind with a cursor ([{"service": {...}, "cursor": "..."}]), ?cursor= the last one seen. A
token reads only its owners' things: another owner's is a 404 (named in ownerId, a 403).

Railway (railway): {tokens: [...], token_workspaces: {token: [workspace IDs or names]} (optional: a workspace token reads
its one workspace and may not ask `me`; a token not named here is an account token, reading every workspace), user: {id,
name, email}, workspaces: [{id, name}], projects: [{id, name, workspaceId (or the workspace's name; the first one's when
left out), updatedAt, services: [{id, name}], environments: [{id, name, isEphemeral}] (one, production, when left out),
volumes: [{id, name}]}], configs: {environment ID or "<project>/<environment>": the environment's config as
environment(id) { config } gives it: services keyed by ID or name (a service only a config names joins its project), each
with source, build, deploy, networking (serviceDomains, customDomains, tcpProxies, privateNetworkEndpoint), volumeMounts,
variables {KEY: {value written with ${{...}} references, isSealed}}; sharedVariables; volumes; buckets}, tcp_proxies:
{service ID or name: {domain, proxyPort}} (optional: the public address of a service with a TCP proxy, roundhouse.proxy.rlwy.net
and a made-up port when it's left out)}. One route, POST /graphql/v2, answers the root fields apiToken, me, projects
(workspaceId, first, after), project(id), environment(id, projectId) (its config's values only with decryptVariables:
true; a sealed one's never) and variables(projectId, environmentId, serviceId, unrendered): resolved the way Railway
resolves them (${{shared.KEY}}, ${{Service.KEY}}, ${{KEY}}, and Railway's own RAILWAY_PRIVATE_DOMAIN, RAILWAY_PUBLIC_DOMAIN,
RAILWAY_TCP_PROXY_DOMAIN and _PORT…), or as written with unrendered: true; never a sealed one. Aliases and $variables are
read; selection sets aren't applied (every field comes back). A database service of a known image with no variables gets
its template's (DATABASE_URL, DATABASE_PUBLIC_URL, PGHOST…; REDIS_URL…; MYSQL_URL…; MONGO_URL…). A field that fails is
an error with its path, and the answer's data is null, as Railway's root fields are non-null. Each call is recorded with
its operation (call["operation"]: Projects, Environment…).

Fly.io (fly): {tokens: [... as fly tokens create prints them, "FlyV1 fm2_…" (Fly takes them with the prefix or without),
or a personal token], token_orgs: {token: [org slugs]} (optional: an organization token reads its one organization, and
tokens/current names it; a token not named here is a personal one, reading every organization, which tokens/current
doesn't name), orgs: [{slug, name, type (PERSONAL|SHARED)}] (one personal one when left out), apps: [{name, organization
(an org's slug; the first one's when left out), status, ...}], machines: {app: [machine objects: config {image, env, init,
services, checks, mounts, metadata {fly_process_group}, schedule, guest}, region, state, image_ref]}, secrets: {app:
[names]}, ips: {app: [IP assignment objects]}, certificates: {app: [certificate objects]}, volumes: {app: [volume
objects]}, configs: {app: the config it was deployed with (fly.toml's keys, as JSON)}, postgres: [Managed Postgres
clusters: name, organization (slug), attached_apps (names), pg_major_version], token_readonly: [tokens that may not run a
command in, start or stop a machine: 403], env_without_minus_0: [apps whose env refuses -0, as BusyBox's]}. A secret may
be {name, value}: its value is only ever in a running machine's environment. Missing IDs, states, times, machine and
volume counts and image references are filled in. A secret's value is never given by the API (show_secrets: 403, as from
outside the app's machines): POST .../machines/{id}/exec runs env (-0) or printenv NAME in a started machine (412 for one
that isn't), with Fly's own variables, the config's [env] and the secrets' values; .../start and .../stop start and stop
one (each kept in started and stopped: [ids]). Lists page as Fly's do: all at once without limit; with it, ?cursor= the one the page before gave
(next_cursor in the apps' and certificates' answers, the fly-next-cursor header for machines and volumes). POST /graphql
on api.fly.io answers organizations(first, after) and app(name) { currentReleaseUnprocessed { configDefinition } }, a
refusal inside a 200 (errors, the field null), as Fly's does; each call is recorded with its operation."""
import base64
import copy
import json
import os
import re
import shutil
import tempfile
import threading
import time
import urllib.parse
import uuid

from common import ApiError, Response, log, token_of

# The names each host's API answers on, and the host they belong to.
HOSTS = {
    "api.vercel.com": "vercel",
    "api.netlify.com": "netlify",
    "api.heroku.com": "heroku",
    "api.render.com": "render",
    "backboard.railway.com": "railway",
    "api.fly.io": "fly",
    "api.machines.dev": "fly",
}
NAMES = ("vercel", "netlify", "heroku", "render", "railway", "fly")


def error_body(name, status, message, code=None):
    """An error answer's body in the host's own shape."""
    if name == "vercel":
        return {"error": {"code": code or {401: "not_authorized", 403: "forbidden", 404: "not_found", 429: "rate_limited"}.get(status, "error"),
                          "message": message}}
    if name == "netlify":
        return {"code": status, "message": message}
    if name == "heroku":
        return {"id": code or {401: "unauthorized", 403: "forbidden", 404: "not_found", 429: "rate_limit"}.get(status, "error"), "message": message}
    if name == "render":
        return {"id": code or {400: "bad_request", 401: "unauthorized", 403: "forbidden", 404: "not_found", 429: "rate_limited"}.get(status, "error"),
                "message": message}
    if name == "railway":
        return {"errors": [{"message": message}], "data": None}
    if name == "fly":
        return {"error": message}
    return {"message": message}


def messages(status):
    return {401: "The request is not authorized.", 403: "You don't have permission to access this resource.", 404: "Not Found",
            429: "Rate limit exceeded", 500: "Internal Server Error", 503: "Service Unavailable"}.get(status, f"HTTP {status}")


# ---- routes: (host name, method, compiled path, handler(hosts, state, req, **groups)) ----

ROUTES = []

# What a host checks of every request with a good token before its routes (Heroku's API version): host name ->
# fn(state, req) returning a refusal Response, or None to go on.
CHECKS = {}


def route(name, method, pattern):
    def add(fn):
        ROUTES.append((name, method, re.compile("^" + pattern + "$"), fn))
        return fn
    return add


class Hosts:
    HOSTS = HOSTS

    def __init__(self):
        self.lock = threading.RLock()
        self.reset()

    def reset(self):
        with self.lock:
            self.state = {name: {} for name in NAMES}

    def load(self, name, body):
        if name not in NAMES:
            raise ApiError(404, f"No host {name!r}: one of {', '.join(NAMES)}")
        if not isinstance(body, dict):
            raise ApiError(400, "The body is an object: the host's data, in its own shapes")
        state = copy.deepcopy(body)
        if name == "vercel":
            vercel_prepare(state)
        if name == "heroku":
            heroku_prepare(state)
        if name == "netlify":
            netlify_prepare(state)
        if name == "render":
            render_prepare(state)
        if name == "railway":
            railway_prepare(state)
        if name == "fly":
            fly_prepare(state)
        with self.lock:
            self.state[name] = state
        return self.public(name)

    def public(self, name):
        if name not in NAMES:
            raise ApiError(404, f"No host {name!r}: one of {', '.join(NAMES)}")
        with self.lock:
            return copy.deepcopy(self.state[name])

    # ---- what a call is about ----

    def kind_of(self, req):
        return "host-" + HOSTS[req.host]

    def describe(self, req, call):
        call["host_name"] = HOSTS[req.host]
        if HOSTS[req.host] == "railway" or (HOSTS[req.host] == "fly" and req.path == FLY_GRAPH):
            # Every GraphQL call is one POST: which query it was (Projects, Environment, DeployedConfig…) tells them apart.
            call["operation"] = railway_operation(req)

    def injected_response(self, rule, req):
        """An injected failure in the host's own shape when the rule has no body: its status, a 429 with Retry-After."""
        status = rule.get("status") or (429 if rule.get("rate_limit") else None)
        if not status:
            return None
        name = HOSTS[req.host]
        headers = {"Retry-After": "1"} if int(status) == 429 else {}
        headers.update(rule.get("headers") or {})
        body = rule.get("body")
        if body is None:
            return Response.json(int(status), error_body(name, int(status), messages(int(status))), headers)
        if isinstance(body, (dict, list)):
            return Response.json(int(status), body, headers)
        headers.setdefault("Content-Type", "text/plain; charset=utf-8")
        return Response(int(status), str(body).encode(), headers)

    # ---- the HTTPS side ----

    def api(self, req, call):
        name = HOSTS[req.host]
        with self.lock:
            state = self.state[name]
            token = token_of(req.headers)
            known = state.get("tokens") or []
            # Fly takes a token with its FlyV1 prefix or without it.
            if not token or (token not in known if name != "fly" else fly_token(token) not in {fly_token(t) for t in known}):
                return Response.json(401, error_body(name, 401, messages(401)))
            if name in CHECKS:
                refused = CHECKS[name](state, req)
                if refused is not None:
                    return refused
            for host_name, method, rx, fn in ROUTES:
                if host_name != name or method != req.method:
                    continue
                m = rx.match(req.path)
                if m:
                    try:
                        return fn(self, state, req, **m.groupdict())
                    except ApiError as e:
                        return Response.json(e.status, error_body(name, e.status, e.message, e.code))
        call["unrouted"] = True
        log(f"no stand-in route: {req.method} {req.host}{req.path}")
        return Response.json(404, error_body(name, 404, f"The rig's {name} stand-in has no route for {req.method} {req.path}"))


# ---- paging ----

def page_by_time(items, key, req, default_limit=20, most=100):
    """A page as Vercel lists them: newest first by `key` (milliseconds), `limit` of them, those before `until`; next is
    the last one's time when there are more."""
    try:
        limit = max(1, min(most, int(req.query.get("limit") or default_limit)))
    except ValueError:
        raise ApiError(400, "Invalid request: `limit` should be a number.")
    ordered = sorted(items, key=lambda i: i.get(key) or 0, reverse=True)
    if req.query.get("until"):
        until = int(req.query["until"])
        ordered = [i for i in ordered if (i.get(key) or 0) < until]
    page = ordered[:limit]
    more = len(ordered) > limit
    return page, {"count": len(page), "next": page[-1].get(key) if more and page else None,
                  "prev": page[0].get(key) if page and req.query.get("until") else None}


# ---- Vercel ----

def vercel_prepare(state):
    """Times for whatever has none, in the order loaded (the first loaded is the newest), so lists page as Vercel's do."""
    base = 1_765_000_000_000
    for kind, key in (("teams", "createdAt"), ("projects", "updatedAt")):
        items = state.get(kind) or []
        for n, item in enumerate(items):
            item.setdefault(key, base - n * 1000)
            item.setdefault("createdAt", item[key])
    for project_id, domains in (state.get("domains") or {}).items():
        for n, d in enumerate(domains):
            d.setdefault("createdAt", base - n * 1000)
            d.setdefault("projectId", project_id)
            d.setdefault("apexName", ".".join(d.get("name", "").split(".")[-2:]))
            d.setdefault("verified", True)
    for envs in (state.get("env") or {}).values():
        for n, e in enumerate(envs):
            e.setdefault("id", f"env_{n + 1}")
            e.setdefault("type", "encrypted")
            e.setdefault("target", ["production", "preview"])
    for n, e in enumerate(state.get("shared_env") or []):
        e.setdefault("id", f"senv_{n + 1}")
        e.setdefault("type", "encrypted")
        e.setdefault("target", ["production", "preview"])
        e.setdefault("projectId", [])


def vercel_scope(state, req):
    """The account a call is for: ?teamId= or ?slug= names a team; without, the token's own account (its user's ID)."""
    teams = state.get("teams") or []
    if req.query.get("teamId"):
        team = next((t for t in teams if t.get("id") == req.query["teamId"]), None)
        if team is None:
            raise ApiError(403, "You don't have permission to access this resource.", "forbidden")
        return team["id"]
    if req.query.get("slug"):
        team = next((t for t in teams if t.get("slug") == req.query["slug"]), None)
        if team is None:
            raise ApiError(403, "You don't have permission to access this resource.", "forbidden")
        return team["id"]
    return (state.get("user") or {}).get("id")


def vercel_project(state, req, id_or_name):
    account = vercel_scope(state, req)
    for p in state.get("projects") or []:
        if p.get("accountId", account) == account and id_or_name in (p.get("id"), p.get("name")):
            return p
    raise ApiError(404, "Project not found", "not_found")


def vercel_env_out(e, decrypt):
    """An env object as Vercel lists it: a sensitive or secret value never in clear; an encrypted one only when decrypted."""
    out = dict(e)
    kind = out.get("type")
    if kind in ("sensitive", "secret") or out.get("visibility") == "secret":
        out["value"] = ""
        out["decrypted"] = False
    elif kind == "encrypted":
        if decrypt:
            out["decrypted"] = True
        else:
            out["value"] = "eyJ2IjoidjIiLCJjIjoic3RhbmQtaW4ifQ=="
            out["decrypted"] = False
    return out


@route("vercel", "GET", "/v2/user")
def v_user(hosts, state, req):
    return Response.json(200, {"user": state.get("user") or {}})


@route("vercel", "GET", "/v2/teams")
def v_teams(hosts, state, req):
    page, pagination = page_by_time(state.get("teams") or [], "createdAt", req)
    return Response.json(200, {"teams": page, "pagination": pagination})


@route("vercel", "GET", "/v10/projects")
def v_projects(hosts, state, req):
    account = vercel_scope(state, req)
    mine = [p for p in state.get("projects") or [] if p.get("accountId", account) == account]
    page, pagination = page_by_time(mine, "updatedAt", req)
    return Response.json(200, {"projects": page, "pagination": pagination})


@route("vercel", "GET", r"/v9/projects/(?P<id_or_name>[^/]+)")
def v_project(hosts, state, req, id_or_name):
    return Response.json(200, vercel_project(state, req, id_or_name))


@route("vercel", "GET", r"/v10/projects/(?P<id_or_name>[^/]+)/env")
def v_env(hosts, state, req, id_or_name):
    p = vercel_project(state, req, id_or_name)
    decrypt = req.query.get("decrypt") == "true" and state.get("decrypt_in_list", True) is not False
    envs = [vercel_env_out(e, decrypt) for e in (state.get("env") or {}).get(p["id"], [])]
    if req.query.get("gitBranch"):
        envs = [e for e in envs if e.get("gitBranch") == req.query["gitBranch"]]
    return Response.json(200, {"envs": envs})


@route("vercel", "GET", r"/v1/projects/(?P<id_or_name>[^/]+)/env/(?P<env_id>[^/]+)")
def v_env_one(hosts, state, req, id_or_name, env_id):
    p = vercel_project(state, req, id_or_name)
    e = next((e for e in (state.get("env") or {}).get(p["id"], []) if e.get("id") == env_id), None)
    if e is None:
        raise ApiError(404, "Environment Variable not found", "not_found")
    return Response.json(200, vercel_env_out(e, decrypt=True))


@route("vercel", "GET", r"/v9/projects/(?P<id_or_name>[^/]+)/custom-environments")
def vercel_custom_environments(hosts, state, req, id_or_name):
    """A project's custom environments (staging…), as Vercel's CLI lists them: state["custom_environments"][project id]."""
    p = vercel_project(state, req, id_or_name)
    return Response.json(200, {"environments": (state.get("custom_environments") or {}).get(p["id"], [])})


@route("vercel", "GET", r"/v9/projects/(?P<id_or_name>[^/]+)/domains")
def v_domains(hosts, state, req, id_or_name):
    p = vercel_project(state, req, id_or_name)
    page, pagination = page_by_time((state.get("domains") or {}).get(p["id"], []), "createdAt", req)
    return Response.json(200, {"domains": page, "pagination": pagination})


@route("vercel", "GET", r"/v1/projects/(?P<project_id>[^/]+)/routes")
def v_routes(hosts, state, req, project_id):
    p = vercel_project(state, req, project_id)
    rules = (state.get("routes") or {}).get(p["id"], [])
    return Response.json(200, {"routes": rules, "version": {"id": "rv_standin", "s3Key": "standin", "lastModified": 1765000000000,
                                                           "createdBy": (state.get("user") or {}).get("id", ""), "isLive": True,
                                                           "ruleCount": len(rules)}})


@route("vercel", "GET", "/v1/bulk-redirects")
def v_bulk(hosts, state, req):
    if not req.query.get("projectId"):
        raise ApiError(400, "Invalid request: missing required property `projectId`.", "bad_request")
    p = vercel_project(state, req, req.query["projectId"])
    redirects = (state.get("bulk_redirects") or {}).get(p["id"], [])
    try:
        page = max(1, int(req.query.get("page") or 1))
        per_page = max(1, min(250, int(req.query.get("per_page") or 50)))
    except ValueError:
        raise ApiError(400, "Invalid request: `page` and `per_page` are numbers.", "bad_request")
    pages = max(1, -(-len(redirects) // per_page))
    return Response.json(200, {"redirects": redirects[(page - 1) * per_page: page * per_page],
                               "pagination": {"page": page, "per_page": per_page, "numPages": pages},
                               "version": {"id": "bv_standin", "key": "standin", "lastModified": 1765000000000,
                                           "createdBy": (state.get("user") or {}).get("id", ""), "isLive": True,
                                           "redirectCount": len(redirects)}})


def shared_out(e, decrypt):
    out = vercel_env_out(e, decrypt)
    out.setdefault("created", "2026-01-01T00:00:00.000Z")
    return out


@route("vercel", "GET", "/v1/env")
def v_shared(hosts, state, req):
    vercel_scope(state, req)
    items = state.get("shared_env") or []
    if req.query.get("projectId"):
        items = [e for e in items if req.query["projectId"] in (e.get("projectId") or [])]
    return Response.json(200, {"data": [shared_out(e, decrypt=False) for e in items],
                               "pagination": {"count": len(items), "next": None, "prev": None}})


@route("vercel", "GET", r"/v1/env/(?P<env_id>[^/]+)")
def v_shared_one(hosts, state, req, env_id):
    vercel_scope(state, req)
    e = next((e for e in state.get("shared_env") or [] if e.get("id") == env_id), None)
    if e is None:
        raise ApiError(404, "Shared Environment Variable not found", "not_found")
    return Response.json(200, shared_out(e, decrypt=True))


# ---- Heroku ----

HEROKU_ACCEPT = "application/vnd.heroku+json; version=3"
# The lists that are an app's own, by the load shape's name.
HEROKU_APP_LISTS = ("formation", "domains", "addons", "attachments", "buildpacks", "releases")


def heroku_id(kind, name):
    """A made-up ID, the same for the same thing on every load (Heroku's IDs are UUIDs)."""
    return str(uuid.uuid5(uuid.NAMESPACE_URL, f"https://standin.heroku/{kind}/{name}"))


def heroku_prepare(state):
    """Fill in what a scenario left out: IDs, times, links, each app's team and its *.herokuapp.com domain; the app maps
    keyed by app ID (a scenario may key them by name)."""
    when = "2026-01-01T00:00:00Z"
    account = state.setdefault("account", {})
    account.setdefault("id", heroku_id("account", account.get("email") or "owner"))
    account.setdefault("email", "owner@example.com")
    account.setdefault("name", None)
    teams = state.setdefault("teams", [])
    for t in teams:
        t.setdefault("id", heroku_id("team", t.get("name")))
        t.setdefault("role", "admin")
        t.setdefault("type", "team")
        t.setdefault("default", False)
        t.setdefault("created_at", when)
        t.setdefault("updated_at", when)
    apps = state.setdefault("apps", [])
    for a in apps:
        name = a.get("name") or "app"
        a.setdefault("id", heroku_id("app", name))
        team = a.get("team")
        if isinstance(team, str):
            found = next((t for t in teams if team in (t["id"], t.get("name"))), None)
            a["team"] = {"id": found["id"], "name": found.get("name")} if found else {"id": heroku_id("team", team), "name": team}
        a.setdefault("team", None)
        a.setdefault("owner", {"id": account["id"], "email": account["email"]})
        a.setdefault("region", {"id": heroku_id("region", "us"), "name": "us"})
        a.setdefault("stack", {"id": heroku_id("stack", "heroku-24"), "name": "heroku-24"})
        a.setdefault("build_stack", a["stack"])
        a.setdefault("generation", {"id": heroku_id("generation", "cedar"), "name": "cedar"})
        a.setdefault("git_url", f"https://git.heroku.com/{name}.git")
        a.setdefault("web_url", f"https://{name}-0a1b2c3d4e5f.herokuapp.com/")
        a.setdefault("internal_routing", False)
        a.setdefault("maintenance", False)
        a.setdefault("space", None)
        a.setdefault("buildpack_provided_description", None)
        a.setdefault("created_at", when)
        a.setdefault("updated_at", when)
        a.setdefault("released_at", when)
    # Each app's lists and maps by its ID.
    for kind in HEROKU_APP_LISTS + ("config_vars", "pipeline_couplings"):
        given = state.get(kind) or {}
        keyed = {}
        for key, value in given.items():
            app = next((a for a in apps if key in (a["id"], a["name"])), None)
            keyed[app["id"] if app else key] = value
        state[kind] = keyed
    for a in apps:
        ref = {"id": a["id"], "name": a["name"]}
        for n, f in enumerate(state["formation"].get(a["id"], [])):
            f.setdefault("id", heroku_id("formation", f"{a['name']}/{f.get('type')}"))
            f.setdefault("app", ref)
            f.setdefault("quantity", 1)
            f.setdefault("size", "Basic")
            f.setdefault("dyno_size", {"id": heroku_id("dyno-size", f["size"]), "name": f["size"]})
            f.setdefault("created_at", when)
            f.setdefault("updated_at", when)
        domains = state["domains"].setdefault(a["id"], [])
        default = a["web_url"].split("//", 1)[1].rstrip("/")
        if not any(d.get("hostname") == default for d in domains):
            domains.insert(0, {"hostname": default, "kind": "heroku", "cname": None, "status": "none", "acm_status": None})
        for n, d in enumerate(domains):
            d.setdefault("id", heroku_id("domain", d.get("hostname")))
            d.setdefault("kind", "custom")
            d.setdefault("cname", f"standin-{n}.herokudns.com" if d["kind"] == "custom" else None)
            d.setdefault("status", "succeeded")
            d.setdefault("acm_status", None)
            d.setdefault("sni_endpoint", None)
            d.setdefault("app", ref)
            d.setdefault("created_at", f"2026-01-{min(28, n + 1):02d}T00:00:00Z")
        for n, x in enumerate(state["addons"].get(a["id"], [])):
            service = (x.get("addon_service") or {}).get("name") or (x.get("plan") or {}).get("name", "addon").split(":")[0]
            x.setdefault("name", f"{service}-standin-{n + 1}")
            x.setdefault("id", heroku_id("addon", x["name"]))
            x.setdefault("addon_service", {"id": heroku_id("addon-service", service), "name": service})
            x.setdefault("plan", {"id": heroku_id("plan", service), "name": f"{service}:standard"})
            x.setdefault("app", ref)
            x.setdefault("config_vars", [])
            x.setdefault("state", "provisioned")
        addons = state["addons"].get(a["id"], [])
        for x in state["attachments"].get(a["id"], []):
            x.setdefault("id", heroku_id("attachment", f"{a['name']}/{x.get('name')}"))
            x.setdefault("namespace", None)
            x.setdefault("app", ref)
            # The add-on it attaches, by its name or ID: one of the app's own (another app's names its ID and app itself).
            attached = x.setdefault("addon", {})
            own = next((y for y in addons if attached.get("id") == y["id"] or attached.get("name") == y["name"]), None)
            if own:
                attached.setdefault("id", own["id"])
                attached.setdefault("name", own["name"])
                attached.setdefault("app", own["app"])
        releases = state["releases"].get(a["id"], [])
        for n, r in enumerate(releases):
            r.setdefault("version", len(releases) - n)
            r.setdefault("id", heroku_id("release", f"{a['name']}/{r['version']}"))
            r.setdefault("current", n == 0)
            r.setdefault("status", "succeeded")
            r.setdefault("app", ref)
            r.setdefault("created_at", when)


def heroku_check(state, req):
    """Every request asks for version 3 of the Platform API."""
    accept = req.headers.get("Accept") or ""
    if "application/vnd.heroku+json" not in accept or "version=3" not in accept.replace(" ", ""):
        return Response.json(406, error_body("heroku", 406, f"Accept header must be {HEROKU_ACCEPT}.", "not_acceptable"))
    return None


CHECKS["heroku"] = heroku_check


def heroku_scopes(state, req):
    return set((state.get("token_scopes") or {}).get(token_of(req.headers)) or ["global"])


def heroku_page(items, req, fields=("id",)):
    """A page as Heroku's lists are: by the Range header (`id ..; max=200` when there's none; `id ]<last>..; max=n`
    after the last one seen; `order=desc`), 206 with Next-Range while there are more, else 200; a field the list doesn't
    range by is a 416."""
    raw = (req.headers.get("Range") or "").strip()
    field, start, exclusive, desc, limit = "id", None, False, False, 200
    if raw:
        m = re.match(r"^(?P<field>[a-z_]+)\s+(?P<start>\]?[^.;]*)\.\.(?P<end>[^;]*)(?:;\s*(?P<opts>.*))?$", raw)
        if not m or m["field"] not in fields:
            raise ApiError(416, f"Invalid Range header: this list ranges by {', '.join(fields)}.", "requested_range_not_satisfiable")
        field, start = m["field"], m["start"].strip() or None
        if start and start.startswith("]"):
            exclusive, start = True, start[1:] or None
        for opt in re.split(r"[,;]", m["opts"] or ""):
            k, _, v = opt.strip().partition("=")
            try:
                if k == "max":
                    limit = max(1, min(1000, int(v)))
            except ValueError:
                raise ApiError(416, "Invalid Range header: max is a number.", "requested_range_not_satisfiable")
            if k == "order":
                desc = v.strip() == "desc"

    def value(item):
        v = item.get(field)
        return v if isinstance(v, int) else str(v or "")

    ordered = sorted(items, key=value, reverse=desc)
    if start is not None:
        s = int(start) if field == "version" and start.lstrip("-").isdigit() else start
        ordered = [i for i in ordered if (value(i) < s if desc else value(i) > s) or (not exclusive and value(i) == s)]
    page = ordered[:limit]
    headers = {"Accept-Ranges": ", ".join(fields)}
    if page:
        headers["Content-Range"] = f"{field} {value(page[0])}..{value(page[-1])}"
    if len(ordered) > limit:
        headers["Next-Range"] = f"{field} ]{value(page[-1])}..; max={limit}" + (", order=desc" if desc else "")
        return Response.json(206, page, headers)
    return Response.json(200, page, headers)


def heroku_app(state, app_ref):
    for a in state.get("apps") or []:
        if app_ref in (a["id"], a["name"]):
            return a
    raise ApiError(404, "Couldn't find that app.", "not_found")


def heroku_list(state, kind, app):
    return (state.get(kind) or {}).get(app["id"]) or []


@route("heroku", "GET", "/account")
def h_account(hosts, state, req):
    if not heroku_scopes(state, req) & {"global", "identity"}:
        raise ApiError(403, "This OAuth authorization doesn't allow access to account information.", "forbidden")
    return Response.json(200, state.get("account") or {})


@route("heroku", "GET", "/teams")
def h_teams(hosts, state, req):
    return heroku_page(state.get("teams") or [], req, ("id", "name"))


@route("heroku", "GET", "/apps")
def h_apps(hosts, state, req):
    return heroku_page(state.get("apps") or [], req, ("id", "name"))


@route("heroku", "GET", r"/users/(?P<user>[^/]+)/apps")
def h_user_apps(hosts, state, req, user):
    account = state.get("account") or {}
    if user not in ("~", account.get("id"), account.get("email")):
        raise ApiError(404, "Couldn't find that user.", "not_found")
    return heroku_page([a for a in state.get("apps") or [] if not a.get("team")], req, ("id", "name"))


@route("heroku", "GET", r"/teams/(?P<team>[^/]+)/apps")
def h_team_apps(hosts, state, req, team):
    found = next((t for t in state.get("teams") or [] if team in (t["id"], t.get("name"))), None)
    if found is None:
        raise ApiError(404, "Couldn't find that team.", "not_found")
    return heroku_page([a for a in state.get("apps") or [] if (a.get("team") or {}).get("id") == found["id"]], req, ("id", "name"))


@route("heroku", "GET", r"/apps/(?P<app>[^/]+)")
def h_app(hosts, state, req, app):
    return Response.json(200, heroku_app(state, app))


@route("heroku", "GET", r"/apps/(?P<app>[^/]+)/formation")
def h_formation(hosts, state, req, app):
    return heroku_page(heroku_list(state, "formation", heroku_app(state, app)), req, ("id", "type"))


@route("heroku", "GET", r"/apps/(?P<app>[^/]+)/config-vars")
def h_config_vars(hosts, state, req, app):
    a = heroku_app(state, app)
    if not heroku_scopes(state, req) & {"global", "read-protected", "write-protected"}:
        raise ApiError(403, "This OAuth authorization doesn't allow access to config vars.", "forbidden")
    return Response.json(200, (state.get("config_vars") or {}).get(a["id"]) or {})


@route("heroku", "GET", r"/apps/(?P<app>[^/]+)/domains")
def h_domains(hosts, state, req, app):
    return heroku_page(heroku_list(state, "domains", heroku_app(state, app)), req, ("id", "hostname"))


@route("heroku", "GET", r"/apps/(?P<app>[^/]+)/addons")
def h_addons(hosts, state, req, app):
    return heroku_page(heroku_list(state, "addons", heroku_app(state, app)), req, ("id", "name"))


@route("heroku", "GET", r"/apps/(?P<app>[^/]+)/addon-attachments")
def h_attachments(hosts, state, req, app):
    return heroku_page(heroku_list(state, "attachments", heroku_app(state, app)), req, ("id", "name"))


@route("heroku", "GET", r"/apps/(?P<app>[^/]+)/buildpack-installations")
def h_buildpacks(hosts, state, req, app):
    return Response.json(200, heroku_list(state, "buildpacks", heroku_app(state, app)))


@route("heroku", "GET", r"/apps/(?P<app>[^/]+)/releases")
def h_releases(hosts, state, req, app):
    return heroku_page(heroku_list(state, "releases", heroku_app(state, app)), req, ("id", "version"))


@route("heroku", "GET", r"/apps/(?P<app>[^/]+)/slugs/(?P<slug_id>[^/]+)")
def h_slug(hosts, state, req, app, slug_id):
    heroku_app(state, app)
    slug = (state.get("slugs") or {}).get(slug_id)
    if slug is None:
        raise ApiError(404, "Couldn't find that slug.", "not_found")
    return Response.json(200, dict(slug, id=slug_id))


@route("heroku", "GET", r"/apps/(?P<app>[^/]+)/pipeline-couplings")
def h_coupling(hosts, state, req, app):
    a = heroku_app(state, app)
    coupling = (state.get("pipeline_couplings") or {}).get(a["id"])
    if coupling is None:
        raise ApiError(404, "Couldn't find that pipeline coupling.", "not_found")
    return Response.json(200, dict(coupling, app={"id": a["id"]}))


@route("heroku", "GET", r"/pipelines/(?P<pipeline>[^/]+)/review-app-config")
def h_review_apps(hosts, state, req, pipeline):
    config = (state.get("review_app_configs") or {}).get(pipeline)
    if config is None:
        raise ApiError(404, "Couldn't find that review app config.", "not_found")
    return Response.json(200, dict(config, pipeline_id=pipeline))


# ---- Netlify ----

NETLIFY_API = "/api/v1"
# The lists and maps that are a site's own, by the load shape's name.
NETLIFY_SITE_MAPS = ("env", "forms", "traffic_splits", "build_hooks", "databases")


def netlify_id(kind, name, hex24=False):
    """A made-up ID, the same for the same thing on every load (sites have UUIDs, accounts 24 hex digits)."""
    made = uuid.uuid5(uuid.NAMESPACE_URL, f"https://standin.netlify/{kind}/{name}")
    return made.hex[:24] if hex24 else str(made)


def netlify_prepare(state):
    """Fill in what a scenario left out: IDs, slugs, times, each site's account and addresses, its build settings' and
    published deploy's lists; the site maps keyed by site ID (a scenario may key them by name), the shared variables by
    account slug."""
    when = "2026-01-01T00:00:00.000Z"
    accounts = state.setdefault("accounts", [])
    for a in accounts:
        name = a.get("name") or a.get("slug") or "team"
        a.setdefault("slug", re.sub(r"[^a-z0-9]+", "-", name.lower()).strip("-") or "team")
        a.setdefault("name", name)
        a.setdefault("id", netlify_id("account", a["slug"], hex24=True))
        a.setdefault("type_name", "Starter")
        a.setdefault("created_at", when)
        a.setdefault("updated_at", when)
    sites = state.setdefault("sites", [])
    for s in sites:
        name = s.get("name") or "site"
        s.setdefault("name", name)
        s.setdefault("id", netlify_id("site", name))
        s.setdefault("site_id", s["id"])
        ref = s.get("account_slug") or s.get("account_id")
        account = next((a for a in accounts if ref in (a["slug"], a["id"], a["name"])), accounts[0] if accounts else None)
        if account:
            s["account_slug"], s["account_id"] = account["slug"], account["id"]
            s.setdefault("account_name", account["name"])
        default = f"{name}.netlify.app"
        s.setdefault("url", f"http://{default}")
        s.setdefault("ssl_url", f"https://{default}")
        s.setdefault("admin_url", f"https://app.netlify.com/sites/{name}")
        s.setdefault("default_domain", default)
        s.setdefault("custom_domain", None)
        s.setdefault("domain_aliases", [])
        s.setdefault("managed_dns", False)
        s.setdefault("state", "current")
        s.setdefault("created_at", when)
        s.setdefault("updated_at", when)
        settings = s.setdefault("build_settings", {})
        if settings.get("repo_branch"):
            settings.setdefault("allowed_branches", [settings["repo_branch"]])
        if "published_deploy" not in s:
            s["published_deploy"] = {}
        deploy = s["published_deploy"]
        if deploy is not None:
            deploy.setdefault("id", netlify_id("deploy", name, hex24=True))
            deploy.setdefault("site_id", s["id"])
            deploy.setdefault("state", "ready")
            deploy.setdefault("context", "production")
            deploy.setdefault("branch", settings.get("repo_branch"))
            deploy.setdefault("function_schedules", [])
            deploy.setdefault("available_functions", [])
    for kind in NETLIFY_SITE_MAPS:
        keyed = {}
        for key, value in (state.get(kind) or {}).items():
            site = next((x for x in sites if key in (x["id"], x["name"])), None)
            keyed[site["id"] if site else key] = value
        state[kind] = keyed
    shared = {}
    for key, value in (state.get("shared_env") or {}).items():
        account = next((a for a in accounts if key in (a["slug"], a["id"], a["name"])), None)
        shared[account["slug"] if account else key] = value
    state["shared_env"] = shared
    for envs in list(state["env"].values()) + list(shared.values()):
        for n, e in enumerate(envs):
            e.setdefault("scopes", ["builds", "functions", "runtime", "post-processing"])
            e.setdefault("is_secret", False)
            e.setdefault("updated_at", when)
            for m, v in enumerate(e.setdefault("values", [])):
                v.setdefault("id", netlify_id("env-value", f"{e.get('key')}/{n}/{m}", hex24=True))
                v.setdefault("context", "all")
    for kind in ("forms", "traffic_splits", "build_hooks"):
        for site_id, items in state[kind].items():
            for n, item in enumerate(items):
                item.setdefault("id", netlify_id(kind, f"{site_id}/{n}", hex24=True))
                item.setdefault("site_id", site_id)
                item.setdefault("created_at", when)
                if kind == "build_hooks":
                    item.setdefault("url", f"https://api.netlify.com/build_hooks/{item['id']}")


def netlify_page(items, req):
    """A page as Netlify's lists are: page (from 1) and per_page (100 at most); a Link header naming the next and last
    pages while there are more, the prev and first ones after the first."""
    try:
        page = max(1, int(req.query.get("page") or 1))
        per_page = max(1, min(100, int(req.query.get("per_page") or 100)))
    except ValueError:
        raise ApiError(422, "page and per_page are numbers")
    pages = max(1, -(-len(items) // per_page))

    def link(n, rel):
        query = urllib.parse.urlencode(dict(req.query, page=str(n), per_page=str(per_page)))
        return f'<https://{req.host}{req.path}?{query}>; rel="{rel}"'

    links = []
    if page < pages:
        links += [link(page + 1, "next"), link(pages, "last")]
    if page > 1:
        links += [link(page - 1, "prev"), link(1, "first")]
    return Response.json(200, items[(page - 1) * per_page: page * per_page], {"Link": ", ".join(links)} if links else {})


def netlify_site(state, ref):
    for s in state.get("sites") or []:
        if ref in (s["id"], s["name"]):
            return s
    raise ApiError(404, "Not Found")


def netlify_account(state, ref):
    for a in state.get("accounts") or []:
        if ref in (a["slug"], a["id"]):
            return a
    raise ApiError(404, "Not Found")


def netlify_env_out(e):
    """An env var as Netlify lists it: a secret one's values only in its dev contexts."""
    out = copy.deepcopy(e)
    if out.get("is_secret"):
        for v in out.get("values") or []:
            if v.get("context") not in ("dev", "dev-server"):
                v.pop("value", None)
    return out


@route("netlify", "GET", NETLIFY_API + "/accounts")
def n_accounts(hosts, state, req):
    return Response.json(200, state.get("accounts") or [])


@route("netlify", "GET", NETLIFY_API + "/sites")
def n_sites(hosts, state, req):
    return netlify_page(state.get("sites") or [], req)


@route("netlify", "GET", NETLIFY_API + r"/sites/(?P<site>[^/]+)")
def n_site(hosts, state, req, site):
    return Response.json(200, netlify_site(state, site))


@route("netlify", "GET", NETLIFY_API + r"/sites/(?P<site>[^/]+)/(?P<kind>forms|traffic_splits|build_hooks)")
def n_site_list(hosts, state, req, site, kind):
    s = netlify_site(state, site)
    return Response.json(200, (state.get(kind) or {}).get(s["id"]) or [])


@route("netlify", "GET", NETLIFY_API + r"/sites/(?P<site>[^/]+)/database")
def n_database(hosts, state, req, site):
    s = netlify_site(state, site)
    if req.query.get("role") not in ("netlifydb_owner", "netlifydb_readonly"):
        raise ApiError(422, "role must be netlifydb_owner or netlifydb_readonly")
    url = (state.get("databases") or {}).get(s["id"])
    if not url:
        raise ApiError(404, "Not Found")
    return Response.json(200, {"connection_string": url})


@route("netlify", "GET", NETLIFY_API + r"/accounts/(?P<account>[^/]+)/env")
def n_env(hosts, state, req, account):
    a = netlify_account(state, account)
    if req.query.get("site_id"):
        s = netlify_site(state, req.query["site_id"])
        if s.get("account_id") != a["id"]:
            raise ApiError(404, "Not Found")
        envs = (state.get("env") or {}).get(s["id"]) or []
    else:
        if a["slug"] in (state.get("shared_env_refused") or []):
            raise ApiError(403, "You don't have permission to access this resource")
        envs = (state.get("shared_env") or {}).get(a["slug"]) or []
    if req.query.get("context_name"):
        envs = [e for e in envs if any(v.get("context") in (req.query["context_name"], "all") for v in e.get("values") or [])]
    return Response.json(200, [netlify_env_out(e) for e in envs])


@route("netlify", "GET", NETLIFY_API + r"/(?P<account>[^/]+)/sites")
def n_account_sites(hosts, state, req, account):
    a = netlify_account(state, account)
    return netlify_page([s for s in state.get("sites") or [] if s.get("account_id") == a["id"]], req)


# ---- Render ----

RENDER_API = "/v1"
# The maps that are a service's own, by the load shape's name.
RENDER_SERVICE_MAPS = ("env_vars", "secret_files", "custom_domains", "routes", "headers")
RENDER_LIST_KINDS = (("projects", "prj"), ("environments", "evm"), ("blueprints", "exs"), ("env_groups", "evg"),
                     ("postgres", "dpg"), ("key_value", "red"))


def render_id(prefix, name):
    """A made-up ID as Render's look (srv-, then 20 letters and digits), the same for the same thing on every load."""
    return f"{prefix}-" + uuid.uuid5(uuid.NAMESPACE_URL, f"https://standin.render/{prefix}/{name}").hex[:20]


def render_slug(name):
    return re.sub(r"[^a-z0-9]+", "-", (name or "service").lower()).strip("-") or "service"


def render_find(items, ref):
    return next((i for i in items if ref in (i.get("id"), i.get("name"))), None)


def render_prepare(state):
    """Fill in what a scenario left out: IDs, slugs, owners, times, addresses; the service maps keyed by service ID (a
    scenario may key them by name); an environment's serviceIds, databasesIds, redisIds and envGroupIds from what names
    it; a Blueprint's resources and an env group's links by ID, name and type; each Postgres's connection info."""
    when = "2026-01-01T00:00:00Z"
    owners = state.setdefault("owners", [])
    for o in owners:
        o.setdefault("type", "team")
        o.setdefault("id", render_id("usr" if o["type"] == "user" else "tea", o.get("name") or o.get("email") or "owner"))
        o.setdefault("name", o["id"])
        o.setdefault("email", f"{render_slug(o['name'])}@example.com")
    first_owner = owners[0]["id"] if owners else None
    for kind, prefix in RENDER_LIST_KINDS:
        for item in state.setdefault(kind, []):
            item.setdefault("id", render_id(prefix, item.get("name") or kind))
            item.setdefault("ownerId", first_owner)
            item.setdefault("createdAt", when)
            item.setdefault("updatedAt", when)
    services = state.setdefault("services", [])
    for s in services:
        s.setdefault("type", "web_service")
        s.setdefault("name", "service")
        s.setdefault("id", render_id("crn" if s["type"] == "cron_job" else "srv", s["name"]))
        s.setdefault("slug", render_slug(s["name"]))
        s.setdefault("ownerId", first_owner)
        s.setdefault("autoDeployTrigger", "commit")
        s.setdefault("suspended", "not_suspended")
        s.setdefault("suspenders", [])
        s.setdefault("createdAt", when)
        s.setdefault("updatedAt", when)
        s.setdefault("dashboardUrl", f"https://dashboard.render.com/web/{s['id']}")
        details = s.setdefault("serviceDetails", {})
        if s["type"] in ("web_service", "static_site"):
            details.setdefault("url", f"https://{s['slug']}.onrender.com")
    for kind in RENDER_SERVICE_MAPS:
        keyed = {}
        for key, value in (state.get(kind) or {}).items():
            s = render_find(services, key)
            keyed[s["id"] if s else key] = value
        state[kind] = keyed
    for service_id, domains in state["custom_domains"].items():
        s = render_find(services, service_id) or {"id": service_id, "name": service_id}
        for n, d in enumerate(domains):
            name = d.get("name") or "example.com"
            d.setdefault("id", render_id("cdm", f"{service_id}/{name}"))
            d.setdefault("domainType", "apex" if name.count(".") == 1 else "subdomain")
            d.setdefault("publicSuffix", ".".join(name.split(".")[-2:]))
            d.setdefault("redirectForName", "")
            d.setdefault("verificationStatus", "verified")
            d.setdefault("createdAt", f"2026-01-{min(28, n + 1):02d}T00:00:00Z")
            d.setdefault("server", {"id": s["id"], "name": s.get("name")})
    for service_id, rules in state["routes"].items():
        for n, r in enumerate(rules):
            r.setdefault("id", render_id("rdr", f"{service_id}/{n}"))
            r.setdefault("type", "redirect")
            r.setdefault("priority", n)
    for service_id, headers in state["headers"].items():
        for n, h in enumerate(headers):
            h.setdefault("id", render_id("hdr", f"{service_id}/{n}"))
    projects = state["projects"]
    for e in state["environments"]:
        project = render_find(projects, e.get("projectId"))
        if project:
            e["projectId"] = project["id"]
        e.setdefault("name", "production")
        e.setdefault("protectedStatus", "unprotected")
        e.setdefault("networkIsolationEnabled", False)
        e["ownerId"] = project["ownerId"] if project else e["ownerId"]
        for s in services:
            if s.get("environmentId") in (e["id"], e.get("name")) and s.get("environmentId") is not None:
                s["environmentId"] = e["id"]
        e.setdefault("serviceIds", [s["id"] for s in services if s.get("environmentId") == e["id"]])
        for kind, key in (("postgres", "databasesIds"), ("key_value", "redisIds"), ("env_groups", "envGroupIds")):
            e.setdefault(key, [x["id"] for x in state[kind] if x.get("environmentId") in (e["id"], e.get("name"))])
    for p in projects:
        owner = render_find(owners, p["ownerId"]) or {"id": p["ownerId"], "name": None}
        p.setdefault("owner", {"id": owner["id"], "name": owner.get("name"), "email": owner.get("email"), "type": owner.get("type")})
        p.setdefault("environmentIds", [e["id"] for e in state["environments"] if e.get("projectId") == p["id"]])
    everything = [(s, s["type"]) for s in services] + [(x, "postgres") for x in state["postgres"]] + \
        [(x, "key_value") for x in state["key_value"]] + [(x, "env_group") for x in state["env_groups"]]
    for b in state["blueprints"]:
        b.setdefault("status", "created")
        b.setdefault("autoSync", True)
        b.setdefault("path", "render.yaml")
        b.setdefault("lastSync", when)
        resources = []
        for r in b.setdefault("resources", []):
            ref = r.get("id") or r.get("name")
            found = next(((x, t) for x, t in everything if ref in (x.get("id"), x.get("name"))), None)
            resources.append({"id": found[0]["id"], "name": found[0].get("name"), "type": found[1]} if found else
                             dict({"name": ref, "type": "web_service"}, **r))
        b["resources"] = resources
    for g in state["env_groups"]:
        links = []
        for link in g.setdefault("serviceLinks", []):
            ref = link.get("id") or link.get("name") if isinstance(link, dict) else link
            s = render_find(services, ref)
            links.append({"id": s["id"], "name": s["name"], "type": s["type"]} if s else {"id": ref, "name": ref, "type": "web_service"})
        g["serviceLinks"] = links
        g.setdefault("envVars", [])
        g.setdefault("secretFiles", [])
    connections = {}
    for key, value in (state.get("postgres_connection") or {}).items():
        db = render_find(state["postgres"], key)
        connections[db["id"] if db else key] = value
    for db in state["postgres"]:
        db.setdefault("databaseName", re.sub(r"[^a-z0-9]+", "_", (db.get("name") or "db").lower()))
        db.setdefault("databaseUser", db["databaseName"] + "_user")
        db.setdefault("version", "16")
        db.setdefault("plan", "basic_256mb")
        db.setdefault("region", "oregon")
        db.setdefault("status", "available")
        db.setdefault("ipAllowList", [{"cidrBlock": "0.0.0.0/0", "description": "everywhere"}])
        db.setdefault("highAvailabilityEnabled", False)
        db.setdefault("readReplicas", [])
        if db["id"] not in connections:
            password = "not-a-real-password"
            internal = f"postgresql://{db['databaseUser']}:{password}@{db['id']}-a/{db['databaseName']}"
            external = f"postgresql://{db['databaseUser']}:{password}@{db['id']}-a.{db['region']}-postgres.render.com/{db['databaseName']}"
            connections[db["id"]] = {"password": password, "internalConnectionString": internal, "externalConnectionString": external,
                                     "psqlCommand": f"PGPASSWORD={password} psql -h {db['id']}-a.{db['region']}-postgres.render.com -U {db['databaseUser']} {db['databaseName']}"}
    state["postgres_connection"] = connections
    for kv in state["key_value"]:
        kv.setdefault("plan", "starter")
        kv.setdefault("region", "oregon")
        kv.setdefault("status", "available")
        kv.setdefault("ipAllowList", [])
        kv.setdefault("version", "8.1.4")


def render_owners(state, req):
    """The owners the token reads: those token_owners names for it, else every one."""
    named = (state.get("token_owners") or {}).get(token_of(req.headers))
    return set(named) if named else {o["id"] for o in state.get("owners") or []} | {None}


def render_scope(state, req):
    """The owners a list is for: ?ownerId= (one or several, comma-separated; another's is refused), else every one the token reads."""
    readable = render_owners(state, req)
    if not req.query.get("ownerId"):
        return readable
    asked = set(req.query["ownerId"].split(","))
    if not asked <= readable:
        raise ApiError(403, "You don't have access to this workspace.", "forbidden")
    return asked


def render_page(items, wrapper, req, cursor_of=lambda i: i.get("id")):
    """A page as Render's lists are: limit (20 by default, 100 at most), each item wrapped in its kind with a cursor (the
    item's ID here; an env var's key, a secret file's name), ?cursor= the last one seen; a short page is the last."""
    try:
        limit = max(1, min(100, int(req.query.get("limit") or 20)))
    except ValueError:
        raise ApiError(400, "invalid limit: must be a number from 1 to 100", "bad_request")
    start = 0
    if req.query.get("cursor"):
        at = next((n for n, i in enumerate(items) if cursor_of(i) == req.query["cursor"]), None)
        if at is None:
            raise ApiError(400, "invalid cursor", "bad_request")
        start = at + 1
    return Response.json(200, [{wrapper: i, "cursor": cursor_of(i)} for i in items[start:start + limit]])


def render_mine(state, req, kind, ref):
    """One of the token's things by ID or name; another owner's is a 404, as one that isn't there."""
    found = render_find(state.get(kind) or [], ref)
    if found is None or found.get("ownerId") not in render_owners(state, req):
        raise ApiError(404, "Not Found", "not_found")
    return found


@route("render", "GET", RENDER_API + "/owners")
def r_owners(hosts, state, req):
    readable = render_owners(state, req)
    return render_page([o for o in state.get("owners") or [] if o["id"] in readable], "owner", req)


@route("render", "GET", RENDER_API + "/services")
def r_services(hosts, state, req):
    owners = render_scope(state, req)
    items = [s for s in state.get("services") or [] if s.get("ownerId") in owners]
    for name, field in (("environmentId", "environmentId"), ("type", "type"), ("name", "name")):
        if req.query.get(name):
            wanted = set(req.query[name].split(","))
            items = [s for s in items if s.get(field) in wanted]
    if req.query.get("includePreviews") == "false":
        items = [s for s in items if not s.get("parentServer")]
    return render_page(items, "service", req)


@route("render", "GET", RENDER_API + r"/services/(?P<service>[^/]+)")
def r_service(hosts, state, req, service):
    return Response.json(200, render_mine(state, req, "services", service))


@route("render", "GET", RENDER_API + r"/services/(?P<service>[^/]+)/(?P<kind>env-vars|secret-files|custom-domains|routes|headers)")
def r_service_list(hosts, state, req, service, kind):
    s = render_mine(state, req, "services", service)
    key, wrapper = {"env-vars": ("env_vars", "envVar"), "secret-files": ("secret_files", "secretFile"),
                    "custom-domains": ("custom_domains", "customDomain"), "routes": ("routes", "route"),
                    "headers": ("headers", "header")}[kind]
    if kind in ("routes", "headers") and s["type"] != "static_site":
        raise ApiError(400, f"{kind} are only for static sites", "bad_request")
    if kind == "custom-domains" and s["type"] not in ("web_service", "static_site"):
        raise ApiError(400, "custom domains are only for web services and static sites", "bad_request")
    items = (state.get(key) or {}).get(s["id"]) or []
    # Env vars and secret files have no ID of their own: their key or name is the cursor.
    return render_page(items, wrapper, req, lambda i: i.get("id") or i.get("key") or i.get("name"))


def render_out(item):
    """A project or environment as Render shows it: the owner it's kept under here isn't a field of Render's."""
    return {k: v for k, v in item.items() if k != "ownerId"}


@route("render", "GET", RENDER_API + "/projects")
def r_projects(hosts, state, req):
    owners = render_scope(state, req)
    return render_page([render_out(p) for p in state.get("projects") or [] if p.get("ownerId") in owners], "project", req)


@route("render", "GET", RENDER_API + r"/projects/(?P<project>[^/]+)")
def r_project(hosts, state, req, project):
    return Response.json(200, render_out(render_mine(state, req, "projects", project)))


@route("render", "GET", RENDER_API + "/environments")
def r_environments(hosts, state, req):
    if not req.query.get("projectId"):
        raise ApiError(400, "projectId is required", "bad_request")
    project = render_mine(state, req, "projects", req.query["projectId"])
    return render_page([render_out(e) for e in state.get("environments") or [] if e.get("projectId") == project["id"]], "environment", req)


@route("render", "GET", RENDER_API + r"/environments/(?P<environment>[^/]+)")
def r_environment(hosts, state, req, environment):
    return Response.json(200, render_out(render_mine(state, req, "environments", environment)))


@route("render", "GET", RENDER_API + "/blueprints")
def r_blueprints(hosts, state, req):
    owners = render_scope(state, req)
    items = [{k: v for k, v in b.items() if k != "resources"} for b in state.get("blueprints") or [] if b.get("ownerId") in owners]
    return render_page(items, "blueprint", req)


@route("render", "GET", RENDER_API + r"/blueprints/(?P<blueprint>[^/]+)")
def r_blueprint(hosts, state, req, blueprint):
    return Response.json(200, render_mine(state, req, "blueprints", blueprint))


@route("render", "GET", RENDER_API + "/env-groups")
def r_env_groups(hosts, state, req):
    owners = render_scope(state, req)
    items = [{k: v for k, v in g.items() if k not in ("envVars", "secretFiles")}
             for g in state.get("env_groups") or [] if g.get("ownerId") in owners]
    if req.query.get("environmentId"):
        items = [g for g in items if g.get("environmentId") in req.query["environmentId"].split(",")]
    return render_page(items, "envGroup", req)


@route("render", "GET", RENDER_API + r"/env-groups/(?P<group>[^/]+)")
def r_env_group(hosts, state, req, group):
    return Response.json(200, render_mine(state, req, "env_groups", group))


@route("render", "GET", RENDER_API + "/postgres")
def r_postgres_list(hosts, state, req):
    owners = render_scope(state, req)
    return render_page([p for p in state.get("postgres") or [] if p.get("ownerId") in owners], "postgres", req)


@route("render", "GET", RENDER_API + r"/postgres/(?P<db>[^/]+)")
def r_postgres(hosts, state, req, db):
    return Response.json(200, render_mine(state, req, "postgres", db))


@route("render", "GET", RENDER_API + r"/postgres/(?P<db>[^/]+)/connection-info")
def r_postgres_connection(hosts, state, req, db):
    found = render_mine(state, req, "postgres", db)
    return Response.json(200, (state.get("postgres_connection") or {})[found["id"]])


@route("render", "GET", RENDER_API + "/key-value")
def r_key_value_list(hosts, state, req):
    owners = render_scope(state, req)
    return render_page([k for k in state.get("key_value") or [] if k.get("ownerId") in owners], "keyValue", req)


@route("render", "GET", RENDER_API + r"/key-value/(?P<kv>[^/]+)")
def r_key_value(hosts, state, req, kv):
    return Response.json(200, render_mine(state, req, "key_value", kv))


# ---- Railway ----

RAILWAY_GRAPH = "/graphql/v2"
RAILWAY_REF = re.compile(r"\$\{\{\s*([^{}]+?)\s*\}\}")
RAILWAY_PROXY_DOMAIN = "roundhouse.proxy.rlwy.net"

# What Railway's database templates set on their service, by the image's kind: a scenario's database service with no
# variables gets these (its addresses made from Railway's own variables, as the templates make them).
RAILWAY_TEMPLATES = {
    "postgres": {
        "POSTGRES_USER": "postgres", "POSTGRES_PASSWORD": "not-a-real-password", "POSTGRES_DB": "railway",
        "PGUSER": "${{POSTGRES_USER}}", "PGPASSWORD": "${{POSTGRES_PASSWORD}}", "PGDATABASE": "${{POSTGRES_DB}}",
        "PGHOST": "${{RAILWAY_PRIVATE_DOMAIN}}", "PGPORT": "5432", "PGDATA": "/var/lib/postgresql/data/pgdata",
        "DATABASE_URL": "postgresql://${{PGUSER}}:${{POSTGRES_PASSWORD}}@${{RAILWAY_PRIVATE_DOMAIN}}:5432/${{PGDATABASE}}",
        "DATABASE_PUBLIC_URL": "postgresql://${{PGUSER}}:${{POSTGRES_PASSWORD}}@${{RAILWAY_TCP_PROXY_DOMAIN}}:${{RAILWAY_TCP_PROXY_PORT}}/${{PGDATABASE}}",
    },
    "redis": {
        "REDIS_PASSWORD": "not-a-real-password", "REDISUSER": "default", "REDISPASSWORD": "${{REDIS_PASSWORD}}",
        "REDISHOST": "${{RAILWAY_PRIVATE_DOMAIN}}", "REDISPORT": "6379",
        "REDIS_URL": "redis://${{REDISUSER}}:${{REDIS_PASSWORD}}@${{REDISHOST}}:${{REDISPORT}}",
        "REDIS_PUBLIC_URL": "redis://default:${{REDIS_PASSWORD}}@${{RAILWAY_TCP_PROXY_DOMAIN}}:${{RAILWAY_TCP_PROXY_PORT}}",
    },
    "mysql": {
        "MYSQL_ROOT_PASSWORD": "not-a-real-password", "MYSQL_DATABASE": "railway", "MYSQLUSER": "root", "MYSQLPASSWORD": "${{MYSQL_ROOT_PASSWORD}}",
        "MYSQLDATABASE": "${{MYSQL_DATABASE}}", "MYSQLHOST": "${{RAILWAY_PRIVATE_DOMAIN}}", "MYSQLPORT": "3306",
        "MYSQL_URL": "mysql://${{MYSQLUSER}}:${{MYSQL_ROOT_PASSWORD}}@${{RAILWAY_PRIVATE_DOMAIN}}:3306/${{MYSQL_DATABASE}}",
        "MYSQL_PUBLIC_URL": "mysql://${{MYSQLUSER}}:${{MYSQL_ROOT_PASSWORD}}@${{RAILWAY_TCP_PROXY_DOMAIN}}:${{RAILWAY_TCP_PROXY_PORT}}/${{MYSQL_DATABASE}}",
    },
    "mongo": {
        "MONGO_INITDB_ROOT_USERNAME": "mongo", "MONGO_INITDB_ROOT_PASSWORD": "not-a-real-password", "MONGOUSER": "${{MONGO_INITDB_ROOT_USERNAME}}",
        "MONGOPASSWORD": "${{MONGO_INITDB_ROOT_PASSWORD}}", "MONGOHOST": "${{RAILWAY_PRIVATE_DOMAIN}}", "MONGOPORT": "27017",
        "MONGO_URL": "mongodb://${{MONGOUSER}}:${{MONGOPASSWORD}}@${{RAILWAY_PRIVATE_DOMAIN}}:27017",
        "MONGO_PUBLIC_URL": "mongodb://${{MONGOUSER}}:${{MONGOPASSWORD}}@${{RAILWAY_TCP_PROXY_DOMAIN}}:${{RAILWAY_TCP_PROXY_PORT}}",
    },
}


def railway_id(kind, name):
    """A made-up ID as Railway's look (a UUID), the same for the same thing on every load."""
    return str(uuid.uuid5(uuid.NAMESPACE_URL, f"https://standin.railway/{kind}/{name}"))


def railway_slug(name):
    return re.sub(r"[^a-z0-9]+", "-", (name or "service").lower()).strip("-") or "service"


def railway_template(image):
    """Which database template an image is (postgres, redis, mysql, mongo); None for any other."""
    name = (image or "").lower().split("@")[0].rsplit("/", 1)[-1].split(":")[0]
    if name.startswith(("postgres", "postgis", "timescaledb", "pgvector")):
        return "postgres"
    if name in ("redis", "valkey") or name.startswith("redis-stack"):
        return "redis"
    if name in ("mysql", "mariadb"):
        return "mysql"
    if name in ("mongo", "mongodb"):
        return "mongo"
    return None


def railway_find(items, ref):
    return next((i for i in items if ref in (i.get("id"), i.get("name"))), None)


def railway_prepare(state):
    """Fill in what a scenario left out: workspaces' and projects' IDs, a project's workspace (by name or ID; the first
    one's when left out), its services', environments' (production when none is given) and volumes' IDs and times; each
    environment's config keyed by environment ID (a scenario may key it "<project>/<environment>"), its services and
    volumes by ID (a scenario may name them; a service only the config names joins the project), and a database service
    with no variables given Railway's template's."""
    when = "2026-01-01T00:00:00.000Z"
    workspaces = state.setdefault("workspaces", [])
    for w in workspaces:
        w.setdefault("name", "workspace")
        w.setdefault("id", railway_id("workspace", w["name"]))
    first = workspaces[0]["id"] if workspaces else None
    for p in state.setdefault("projects", []):
        p.setdefault("name", "project")
        p.setdefault("id", railway_id("project", p["name"]))
        workspace = railway_find(workspaces, p.get("workspaceId"))
        p["workspaceId"] = workspace["id"] if workspace else p.get("workspaceId") or first
        p.setdefault("createdAt", when)
        p.setdefault("updatedAt", when)
        environments = p.setdefault("environments", [{"name": "production"}])
        for e in environments:
            e.setdefault("name", "production")
            e.setdefault("id", railway_id("environment", f"{p['name']}/{e['name']}"))
            e.setdefault("isEphemeral", False)
        p.setdefault("baseEnvironmentId", next((e["id"] for e in environments if not e["isEphemeral"]), None))
        for s in p.setdefault("services", []):
            s.setdefault("name", "service")
            s.setdefault("id", railway_id("service", f"{p['name']}/{s['name']}"))
        for v in p.setdefault("volumes", []):
            v.setdefault("name", "volume")
            v.setdefault("id", railway_id("volume", f"{p['name']}/{v['name']}"))
    configs = {}
    for key, config in (state.get("configs") or {}).items():
        project, env = railway_environment(state, key)
        config = config or {}
        if env is None:
            configs[key] = config
            continue
        services = {}
        for ref, service in (config.get("services") or {}).items():
            s = railway_find(project["services"], ref)
            if s is None:
                s = {"name": ref, "id": railway_id("service", f"{project['name']}/{ref}")}
                project["services"].append(s)
            service = service or {}
            template = railway_template((service.get("source") or {}).get("image"))
            if template and not service.get("variables") and not (service.get("source") or {}).get("repo"):
                service["variables"] = {k: {"value": v} for k, v in RAILWAY_TEMPLATES[template].items()}
            mounts = {}
            for vref, mount in (service.get("volumeMounts") or {}).items():
                mounts[railway_volume(project, vref)["id"]] = mount
            if mounts:
                service["volumeMounts"] = mounts
            services[s["id"]] = service
        config["services"] = services
        if config.get("volumes"):
            config["volumes"] = {railway_volume(project, vref)["id"]: v for vref, v in config["volumes"].items()}
        configs[env["id"]] = config
    state["configs"] = configs
    proxies = {}
    for ref, proxy in (state.get("tcp_proxies") or {}).items():
        s = next((s for p in state["projects"] for s in p["services"] if ref in (s["id"], s["name"])), None)
        proxies[s["id"] if s else ref] = proxy
    state["tcp_proxies"] = proxies


def railway_volume(project, ref):
    v = railway_find(project["volumes"], ref)
    if v is None:
        v = {"name": ref, "id": railway_id("volume", f"{project['name']}/{ref}")}
        project["volumes"].append(v)
    return v


def railway_environment(state, ref):
    """The project and environment an ID names (or "<project>/<environment>", by name or ID); (None, None) when none does."""
    for p in state.get("projects") or []:
        for e in p.get("environments") or []:
            if ref == e["id"] or ref in (f"{p['name']}/{e['name']}", f"{p['id']}/{e['name']}"):
                return p, e
    return None, None


def railway_operation(req):
    """A GraphQL request's operation: its name (query Projects…), else its first field; None when it isn't one."""
    try:
        body = json.loads(req.body.decode("utf-8")) if req.body else {}
    except (ValueError, UnicodeDecodeError):
        return None
    m = re.match(r"\s*(?:query|mutation)\s+([_A-Za-z]\w*)|\s*(?:query\b[^{]*)?\{\s*(?:\w+\s*:\s*)?([_A-Za-z]\w*)", (body or {}).get("query") or "")
    return (m.group(1) or m.group(2)) if m else None


# ---- GraphQL, as much of it as a stand-in reads: an operation's root fields, their aliases and arguments ----

GQL_TOKEN = re.compile(r'\s+|,|#[^\n]*|(?P<punct>\.\.\.|[!$():=@\[\]{}|&])|(?P<name>[_A-Za-z][_0-9A-Za-z]*)'
                       r'|(?P<number>-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?)|(?P<block>"""(?:[^"\\]|\\.|"(?!""))*""")|(?P<string>"(?:[^"\\\n]|\\.)*")')


class GraphQL:
    """A query's root fields: [(alias, name, {argument: value})], $variables filled in; selection sets are skipped (the
    stand-in answers whole objects). ValueError for what it can't read; a mutation is refused."""

    def __init__(self, text, variables):
        self.tokens = []
        pos = 0
        while pos < len(text):
            m = GQL_TOKEN.match(text, pos)
            if not m or m.end() == pos:
                raise ValueError(f"Unexpected character {text[pos]!r}")
            pos = m.end()
            if m.lastgroup:
                self.tokens.append((m.lastgroup, m.group(m.lastgroup)))
        self.at = 0
        self.variables = variables or {}

    def peek(self):
        return self.tokens[self.at] if self.at < len(self.tokens) else (None, None)

    def take(self, kind=None, value=None):
        k, v = self.peek()
        if k is None or (kind and k != kind) or (value is not None and v != value):
            raise ValueError(f"Expected {value or kind}, found {v!r}")
        self.at += 1
        return v

    def fields(self):
        k, v = self.peek()
        if k == "name" and v in ("mutation", "subscription"):
            raise ValueError(f"The stand-in reads only: no {v}s")
        if k == "name" and v == "query":
            self.take()
            if self.peek()[0] == "name":
                self.take()
            if self.peek() == ("punct", "("):
                self.skip("(", ")")
            self.directives()
        self.take("punct", "{")
        fields = []
        while self.peek() != ("punct", "}"):
            alias = name = self.take("name")
            if self.peek() == ("punct", ":"):
                self.take()
                name = self.take("name")
            args = {}
            if self.peek() == ("punct", "("):
                self.take()
                while self.peek() != ("punct", ")"):
                    arg = self.take("name")
                    self.take("punct", ":")
                    args[arg] = self.value()
                self.take("punct", ")")
            self.directives()
            if self.peek() == ("punct", "{"):
                self.skip("{", "}")
            fields.append((alias, name, args))
        self.take("punct", "}")
        return fields

    def value(self):
        k, v = self.peek()
        if (k, v) == ("punct", "$"):
            self.take()
            return self.variables.get(self.take("name"))
        if (k, v) == ("punct", "["):
            self.take()
            items = []
            while self.peek() != ("punct", "]"):
                items.append(self.value())
            self.take("punct", "]")
            return items
        if (k, v) == ("punct", "{"):
            self.take()
            obj = {}
            while self.peek() != ("punct", "}"):
                key = self.take("name")
                self.take("punct", ":")
                obj[key] = self.value()
            self.take("punct", "}")
            return obj
        self.take()
        if k == "string":
            return json.loads(v)
        if k == "block":
            return v[3:-3]
        if k == "number":
            return float(v) if any(c in v for c in ".eE") else int(v)
        if k == "name":
            return {"true": True, "false": False, "null": None}.get(v, v)
        raise ValueError(f"Unexpected {v!r}")

    def directives(self):
        while self.peek() == ("punct", "@"):
            self.take()
            self.take("name")
            if self.peek() == ("punct", "("):
                self.skip("(", ")")

    def skip(self, opening, closing):
        depth = 0
        while self.at < len(self.tokens):
            k, v = self.tokens[self.at]
            self.at += 1
            if k == "punct" and v == opening:
                depth += 1
            elif k == "punct" and v == closing:
                depth -= 1
                if depth == 0:
                    return
        raise ValueError(f"Missing {closing}")


# ---- what Railway's API answers ----

def railway_workspaces(state, req):
    """The workspaces the token reads: those token_workspaces names for it (a workspace token), else every one."""
    named = (state.get("token_workspaces") or {}).get(token_of(req.headers))
    workspaces = state.get("workspaces") or []
    return [w for w in workspaces if w["id"] in named or w["name"] in named] if named else list(workspaces)


def railway_project(state, req, project_id):
    p = railway_find(state.get("projects") or [], project_id)
    if p is None:
        raise ApiError(404, "Project not found", "NOT_FOUND")
    if p["workspaceId"] not in {w["id"] for w in railway_workspaces(state, req)}:
        raise ApiError(403, "Not Authorized", "FORBIDDEN")
    return p


def railway_connection(items, cursor_of=lambda i: i.get("id")):
    """A Relay connection of these items: edges with nodes and cursors, and its pageInfo (one page)."""
    return {"edges": [{"node": i, "cursor": cursor_of(i)} for i in items],
            "pageInfo": {"hasNextPage": False, "hasPreviousPage": False,
                         "startCursor": cursor_of(items[0]) if items else None, "endCursor": cursor_of(items[-1]) if items else None}}


def railway_project_node(state, p):
    """A project as Railway's GraphQL gives it, its services, environments (with their service instances) and volumes."""
    names = {s["id"]: s["name"] for s in p["services"]}
    environments = []
    for e in p["environments"]:
        config = (state.get("configs") or {}).get(e["id"]) or {}
        instances = [{"id": railway_id("instance", f"{e['id']}/{sid}"), "serviceId": sid, "serviceName": names.get(sid, sid), "environmentId": e["id"],
                      "source": {"repo": (service.get("source") or {}).get("repo"), "image": (service.get("source") or {}).get("image")}}
                     for sid, service in (config.get("services") or {}).items() if not (service or {}).get("isDeleted")]
        environments.append(dict(e, projectId=p["id"], serviceInstances=railway_connection(instances)))
    return {"id": p["id"], "name": p["name"], "description": p.get("description"), "workspaceId": p["workspaceId"],
            "baseEnvironmentId": p.get("baseEnvironmentId"), "createdAt": p["createdAt"], "updatedAt": p["updatedAt"], "isPublic": False,
            "prDeploys": bool(p.get("prDeploys")),
            "services": railway_connection([{"id": s["id"], "name": s["name"], "projectId": p["id"]} for s in p["services"]]),
            "environments": railway_connection(environments),
            "volumes": railway_connection([{"id": v["id"], "name": v["name"], "projectId": p["id"]} for v in p["volumes"]])}


class RailwayEnv:
    """One environment's services and shared variables, for resolving ${{…}} references as Railway does."""

    def __init__(self, state, project, env):
        self.state, self.project, self.env = state, project, env
        self.config = (state.get("configs") or {}).get(env["id"]) or {}
        self.services = self.config.get("services") or {}
        self.names = {s["id"]: s["name"] for s in project["services"]}

    def named(self, name):
        for sid in self.services:
            if self.names.get(sid) == name or sid == name:
                return sid
        return next((sid for sid in self.services if (self.names.get(sid) or "").lower() == name.lower()), None)

    def provided(self, sid):
        """What Railway gives a service by itself: its names, its private and public domains, its TCP proxy's address."""
        service = self.services.get(sid) or {}
        name = self.names.get(sid, sid)
        networking = service.get("networking") or {}
        endpoint = networking.get("privateNetworkEndpoint") or railway_slug(name)
        out = {"RAILWAY_SERVICE_ID": sid, "RAILWAY_SERVICE_NAME": name, "RAILWAY_ENVIRONMENT": self.env["name"],
               "RAILWAY_ENVIRONMENT_NAME": self.env["name"], "RAILWAY_ENVIRONMENT_ID": self.env["id"],
               "RAILWAY_PROJECT_NAME": self.project["name"], "RAILWAY_PROJECT_ID": self.project["id"],
               "RAILWAY_PRIVATE_DOMAIN": endpoint if "." in endpoint else endpoint + ".railway.internal"}
        domains = list((networking.get("serviceDomains") or {}).keys())
        if domains:
            out["RAILWAY_PUBLIC_DOMAIN"] = domains[0]
            out["RAILWAY_STATIC_URL"] = domains[0]
        proxies = networking.get("tcpProxies") or {}
        if proxies:
            given = (self.state.get("tcp_proxies") or {}).get(sid) or {}
            out["RAILWAY_TCP_PROXY_DOMAIN"] = given.get("domain") or RAILWAY_PROXY_DOMAIN
            out["RAILWAY_TCP_PROXY_PORT"] = str(given.get("proxyPort") or 10000 + int(uuid.UUID(railway_id("proxy", sid)).hex[:4], 16) % 50000)
            out["RAILWAY_TCP_APPLICATION_PORT"] = str(next(iter(proxies)))
        return out

    def written(self, sid):
        """A service's variables as written (or the shared ones, sid None), but sealed ones, which the API never gives."""
        variables = (self.config.get("sharedVariables") if sid is None else (self.services.get(sid) or {}).get("variables")) or {}
        return {k: v["value"] for k, v in variables.items() if isinstance(v, dict) and v.get("value") is not None and not v.get("isSealed")}

    def render(self, sid, value, depth=0):
        """A value with its references resolved: ${{shared.KEY}}, ${{Service.KEY}} (by its name), ${{KEY}} (its own, or Railway's)."""
        if depth > 5:
            return ""

        def resolve(m):
            target, dot, name = m.group(1).strip().rpartition(".")
            if not dot:
                return self.lookup(sid, name, depth)
            if target.strip() == "shared":
                shared = self.written(None)
                return self.render(None, shared[name], depth + 1) if name in shared else ""
            other = self.named(target.strip())
            return self.lookup(other, name, depth) if other else ""
        return RAILWAY_REF.sub(resolve, value or "")

    def lookup(self, sid, name, depth):
        if sid is None:
            return ""
        own = self.written(sid)
        if name in own:
            return self.render(sid, own[name], depth + 1)
        return self.provided(sid).get(name, "")

    def variables(self, sid, unrendered):
        written = self.written(sid)
        if unrendered:
            return written
        out = {k: self.render(sid, v) for k, v in written.items()}
        if sid is not None:
            out.update({k: v for k, v in self.provided(sid).items() if k not in out})
        return out


def railway_env_of(state, req, args, project_key="projectId", env_key="environmentId"):
    p = railway_project(state, req, args.get(project_key))
    e = next((e for e in p["environments"] if e["id"] == args.get(env_key)), None)
    if e is None:
        raise ApiError(404, "Environment not found", "NOT_FOUND")
    return RailwayEnv(state, p, e)


def ry_api_token(state, req, args, query):
    return {"workspaces": [{"id": w["id"], "name": w["name"]} for w in railway_workspaces(state, req)]}


def ry_me(state, req, args, query):
    if token_of(req.headers) in (state.get("token_workspaces") or {}):
        # A workspace token is no person's.
        raise ApiError(403, "Not Authorized", "FORBIDDEN")
    user = state.get("user") or {}
    return {"id": user.get("id") or railway_id("user", "me"), "name": user.get("name"), "email": user.get("email") or "pat@example.com",
            "username": user.get("username"), "workspaces": [{"id": w["id"], "name": w["name"]} for w in railway_workspaces(state, req)]}


def ry_projects(state, req, args, query):
    readable = {w["id"] for w in railway_workspaces(state, req)}
    if args.get("workspaceId"):
        if args["workspaceId"] not in readable:
            raise ApiError(403, "Not Authorized", "FORBIDDEN")
        readable = {args["workspaceId"]}
    items = [p for p in state.get("projects") or [] if p["workspaceId"] in readable]
    start = 0
    if args.get("after"):
        start = next((n + 1 for n, p in enumerate(items) if p["id"] == args["after"]), None)
        if start is None:
            raise ApiError(400, "Invalid cursor", "BAD_USER_INPUT")
    first = args.get("first") or 100
    page = items[start:start + first]
    connection = railway_connection([railway_project_node(state, p) for p in page])
    connection["pageInfo"]["hasNextPage"] = start + first < len(items)
    connection["pageInfo"]["hasPreviousPage"] = start > 0
    return connection


def ry_project(state, req, args, query):
    return railway_project_node(state, railway_project(state, req, args.get("id")))


def ry_environment(state, req, args, query):
    p, e = railway_environment(state, args.get("id"))
    if e is None or e["id"] != args.get("id") or (args.get("projectId") and args["projectId"] != p["id"]):
        raise ApiError(404, "Environment not found", "NOT_FOUND")
    railway_project(state, req, p["id"])
    config = copy.deepcopy((state.get("configs") or {}).get(e["id"]) or {})
    decrypt = railway_decrypt(query)
    for variables in [s.get("variables") or {} for s in (config.get("services") or {}).values() if s] + [config.get("sharedVariables") or {}]:
        for v in variables.values():
            if isinstance(v, dict) and (v.get("isSealed") or not decrypt):
                v.pop("value", None)
    return {"id": e["id"], "name": e["name"], "projectId": p["id"], "isEphemeral": e["isEphemeral"],
            "createdAt": p["createdAt"], "updatedAt": p["updatedAt"], "config": config}


def railway_decrypt(query):
    """Whether the query asks for config(decryptVariables: true), written out or as a variable."""
    m = re.search(r"config\s*\(\s*decryptVariables\s*:\s*(true|\$(\w+))", query.text)
    return bool(m) and (m.group(1) == "true" or query.variables.get(m.group(2)) is True)


def ry_variables(state, req, args, query):
    env = railway_env_of(state, req, args)
    sid = args.get("serviceId")
    if sid is not None and sid not in env.services:
        raise ApiError(404, "Service not found", "NOT_FOUND")
    return env.variables(sid, bool(args.get("unrendered")))


RAILWAY_FIELDS = {"apiToken": ry_api_token, "me": ry_me, "projects": ry_projects, "project": ry_project,
                  "environment": ry_environment, "variables": ry_variables}


class RailwayQuery:
    def __init__(self, text, variables):
        self.text, self.variables = text, variables or {}


@route("railway", "POST", RAILWAY_GRAPH)
def ry_graphql(hosts, state, req):
    """Railway's GraphQL API, read-only: each root field answered whole (the selection sets aren't applied: the stand-in
    gives every field), under its alias. A field that fails is an error with its path, and, as every root field Railway
    has is non-null, the answer's data is null then."""
    body = req.json({}) or {}
    query = RailwayQuery(body.get("query") or "", body.get("variables"))
    try:
        fields = GraphQL(query.text, query.variables).fields()
    except ValueError as e:
        return Response.json(400, {"errors": [{"message": f"Syntax Error: {e}", "extensions": {"code": "GRAPHQL_PARSE_FAILED"}}]})
    unknown = [name for _, name, _ in fields if name not in RAILWAY_FIELDS]
    if unknown:
        return Response.json(400, {"errors": [{"message": f'Cannot query field "{unknown[0]}" on type "Query".',
                                               "extensions": {"code": "GRAPHQL_VALIDATION_FAILED"}}]})
    data, errors = {}, []
    for alias, name, args in fields:
        try:
            data[alias] = RAILWAY_FIELDS[name](state, req, args, query)
        except ApiError as e:
            errors.append({"message": e.message, "locations": [], "path": [alias], "extensions": {"code": e.code or "INTERNAL_SERVER_ERROR"}})
    return Response.json(200, {"data": None, "errors": errors} if errors else {"data": data})


# ---- Fly.io ----

FLY_GRAPH = "/graphql"
FLY_PASSING_GROUPS = ("fly_app_release_command", "fly_app_console", "fly_app_test_machine_command")


def fly_token(token):
    """A Fly token as it's compared: without the FlyV1 prefix fly tokens create prints (Fly takes it with or without)."""
    t = (token or "").strip()
    return t[6:].strip() if t.lower().startswith("flyv1 ") else t


def fly_hex(seed, n=14):
    return uuid.uuid5(uuid.NAMESPACE_URL, "fly/" + seed).hex[:n]


def fly_image_ref(image):
    """A machine's image_ref, from its config's image (registry.fly.io/shop:deployment-…, flyio/postgres-flex:16.4…)."""
    name, _, digest = (image or "").partition("@")
    registry, _, rest = name.partition("/")
    if not rest or ("." not in registry and ":" not in registry and registry != "localhost"):
        registry, rest = "registry-1.docker.io", name if "/" in name else "library/" + name
    repository, tag = rest, None
    if ":" in rest.rsplit("/", 1)[-1]:
        repository, _, tag = rest.rpartition(":")
    return {"registry": registry, "repository": repository, "tag": tag, "digest": digest or "sha256:" + fly_hex(image or "none", 64), "labels": {}}


def fly_prepare(state):
    """IDs, states, times, counts and image references for whatever has none, so answers look like Fly's."""
    orgs = state.setdefault("orgs", [{"slug": "personal", "name": "Personal", "type": "PERSONAL"}])
    for o in orgs:
        o.setdefault("name", o.get("slug"))
        o.setdefault("type", "SHARED")
        o.setdefault("id", fly_hex("org/" + o["slug"], 6))
    first = orgs[0]["slug"] if orgs else "personal"
    machines = state.setdefault("machines", {})
    volumes = state.setdefault("volumes", {})
    for n, app in enumerate(state.get("apps") or []):
        app.setdefault("id", fly_hex("app/" + app["name"], 12))
        org = app.get("organization") or first
        if isinstance(org, str):
            found = next((o for o in orgs if org in (o["slug"], o.get("name"))), {"slug": org, "name": org})
            app["organization"] = {"slug": found["slug"], "name": found.get("name", found["slug"])}
        app.setdefault("status", "deployed" if machines.get(app["name"]) else "pending")
        app.setdefault("network", "default")
        app.setdefault("internal_numeric_id", 1000 + n)
    for app_name, items in machines.items():
        for n, m in enumerate(items):
            m.setdefault("id", fly_hex(f"machine/{app_name}/{n}"))
            m.setdefault("name", f"{app_name}-machine-{n + 1}")
            m.setdefault("state", "started")
            m.setdefault("region", "iad")
            m.setdefault("instance_id", "01J" + fly_hex(m["id"], 23).upper())
            m.setdefault("version", m["instance_id"])
            m.setdefault("private_ip", f"fdaa:0:1:a7b:{n + 1:x}::2")
            m.setdefault("created_at", "2026-01-01T00:00:00Z")
            m.setdefault("updated_at", "2026-12-01T10:00:00Z")
            m.setdefault("host_status", "ok")
            config = m.setdefault("config", {})
            config.setdefault("image", f"registry.fly.io/{app_name}:deployment-01JSTANDIN")
            meta = config.setdefault("metadata", {})
            meta.setdefault("fly_process_group", "app")
            meta.setdefault("fly_platform_version", "v2")
            m.setdefault("image_ref", fly_image_ref(config["image"]))
    for app_name, items in volumes.items():
        for n, v in enumerate(items):
            v.setdefault("id", "vol_" + fly_hex(f"volume/{app_name}/{n}", 16))
            v.setdefault("name", "data")
            v.setdefault("size_gb", 1)
            v.setdefault("region", "iad")
            v.setdefault("state", "created")
            v.setdefault("created_at", "2026-01-01T00:00:00Z")
    for items in (state.get("certificates") or {}).values():
        for n, c in enumerate(items):
            c.setdefault("configured", True)
            c.setdefault("status", "Ready" if c["configured"] else "Awaiting configuration")
            c.setdefault("acme_requested", True)
            c.setdefault("created_at", f"2026-01-{n + 1:02d}T00:00:00Z")
    for app in state.get("apps") or []:
        app.setdefault("machine_count", len([m for m in machines.get(app["name"], []) if m["state"] != "destroyed"]))
        app.setdefault("volume_count", len(volumes.get(app["name"], [])))
    for c in state.get("postgres") or []:
        c.setdefault("id", fly_hex("mpg/" + c["name"], 10))
        c.setdefault("status", "ready")
        c.setdefault("plan", "basic")
        c.setdefault("region", "iad")
        c.setdefault("pg_major_version", "17")
        c.setdefault("organization", first)
        c["attached_apps"] = [a if isinstance(a, dict) else {"name": a} for a in c.get("attached_apps") or []]


def fly_orgs(state, req):
    """The organizations the token reads: the one(s) token_orgs names for it (an organization token), else every one."""
    named = {fly_token(k): v for k, v in (state.get("token_orgs") or {}).items()}.get(fly_token(token_of(req.headers)))
    orgs = state.get("orgs") or []
    return [o for o in orgs if o["slug"] in named] if named else list(orgs)


def fly_org(state, req, slug):
    """An org_slug the token may read (personal: the PERSONAL one); another's, or one that isn't there, Fly's 404."""
    if not slug:
        raise ApiError(400, "org_slug is required")
    for o in fly_orgs(state, req):
        if slug == o["slug"] or (slug == "personal" and o.get("type") == "PERSONAL"):
            return o
    raise ApiError(404, f"Could not find organization {slug}")


def fly_app(state, req, name):
    readable = {o["slug"] for o in fly_orgs(state, req)}
    for app in state.get("apps") or []:
        if app["name"] == name and app["organization"]["slug"] in readable:
            return app
    raise ApiError(404, f'Could not find App "{name}"')


def fly_page(items, req, key, most, default=None):
    """A page as Fly's lists are: everything without limit (or `default` of them, for a list that always pages); with it,
    that many after ?cursor= (the last one the page before gave), and the next cursor when there are more."""
    asked = req.query.get("limit") or (str(default) if default else None)
    if not asked:
        if req.query.get("cursor"):
            raise ApiError(400, "cursor requires limit")
        return list(items), None
    try:
        limit = max(1, min(most, int(asked)))
    except ValueError:
        raise ApiError(400, f"limit must be a number between 1 and {most}")
    start = 0
    if req.query.get("cursor"):
        at = next((n for n, i in enumerate(items) if key(i) == req.query["cursor"]), None)
        if at is None:
            raise ApiError(400, "invalid or expired cursor")
        start = at + 1
    page = items[start:start + limit]
    more = start + limit < len(items)
    return page, (key(page[-1]) if more and page else None)


@route("fly", "GET", r"/v1/tokens/current")
def f_tokens_current(hosts, state, req):
    """The token's own organization when it's an organization token; nothing to say of a personal one's."""
    token = fly_token(token_of(req.headers))
    named = {fly_token(k): v for k, v in (state.get("token_orgs") or {}).items()}.get(token)
    if not named:
        return Response.json(200, {"tokens": []})
    return Response.json(200, {"tokens": [{"org_slug": o["slug"], "organization": o["name"], "token_id": "tok_" + fly_hex(token + o["slug"], 10),
                                           "user": fly_hex("user", 7)} for o in fly_orgs(state, req)]})


@route("fly", "GET", r"/v1/apps")
def f_apps(hosts, state, req):
    org = fly_org(state, req, req.query.get("org_slug"))
    apps = sorted((a for a in state.get("apps") or [] if a["organization"]["slug"] == org["slug"]), key=lambda a: a["name"])
    page, cursor = fly_page(apps, req, lambda a: a["name"], 5000)
    body = {"apps": page, "total_apps": len(apps)}
    if cursor:
        body["next_cursor"] = cursor
    return Response.json(200, body)


@route("fly", "GET", r"/v1/apps/(?P<app>[^/]+)")
def f_app(hosts, state, req, app):
    return Response.json(200, fly_app(state, req, app))


@route("fly", "GET", r"/v1/apps/(?P<app>[^/]+)/machines")
def f_machines(hosts, state, req, app):
    """The app's machines; a destroyed one only with include_deleted. Pages by the fly-next-cursor header."""
    fly_app(state, req, app)
    machines = [m for m in (state.get("machines") or {}).get(app, []) if req.query.get("include_deleted") == "true" or m["state"] != "destroyed"]
    page, cursor = fly_page(machines, req, lambda m: m["id"], 1000)
    if req.query.get("summary") == "true":
        page = [{k: v for k, v in m.items() if k not in ("config", "checks", "events", "host_status")} for m in page]
    return Response.json(200, page, {"fly-next-cursor": cursor} if cursor else None)


def fly_machine(state, req, app, machine_id):
    fly_app(state, req, app)
    for m in (state.get("machines") or {}).get(app, []):
        if m["id"] == machine_id and m["state"] != "destroyed":
            return m
    raise ApiError(404, f"machine not found: {machine_id}")


def fly_may_run(state, req):
    """A token that may run commands in, start and stop machines: any but a read-only one (token_readonly), which Fly refuses."""
    if fly_token(token_of(req.headers)) in {fly_token(t) for t in state.get("token_readonly") or []}:
        raise ApiError(403, "unauthorized: this token is read-only")


def fly_machine_env(state, app, m):
    """A running machine's environment as env prints it: the image's, Fly's own, the config's [env] values, and the app's
    secrets with their values (a secret wins over a plain value of its name)."""
    env = {"PATH": "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin", "HOSTNAME": m["id"], "HOME": "/root",
           "FLY_APP_NAME": app, "FLY_MACHINE_ID": m["id"], "FLY_REGION": m.get("region", "iad"),
           "FLY_PRIVATE_IP": m.get("private_ip", ""), "FLY_IMAGE_REF": m.get("config", {}).get("image", "")}
    env.update({k: str(v) for k, v in (m.get("config", {}).get("env") or {}).items()})
    for s in (state.get("secrets") or {}).get(app, []):
        if isinstance(s, dict) and "value" in s:
            env[s["name"]] = s["value"]
    return env


@route("fly", "GET", r"/v1/apps/(?P<app>[^/]+)/machines/(?P<machine_id>[^/]+)")
def f_machine(hosts, state, req, app, machine_id):
    return Response.json(200, fly_machine(state, req, app, machine_id))


@route("fly", "POST", r"/v1/apps/(?P<app>[^/]+)/machines/(?P<machine_id>[^/]+)/start")
def f_machine_start(hosts, state, req, app, machine_id):
    """Starts a stopped or suspended machine (at once, here); each start is kept in started for the scenario to see."""
    fly_may_run(state, req)
    m = fly_machine(state, req, app, machine_id)
    previous = m["state"]
    m["state"] = "started"
    state.setdefault("started", []).append(machine_id)
    return Response.json(200, {"previous_state": previous, "migrated": False, "new_host": ""})


@route("fly", "POST", r"/v1/apps/(?P<app>[^/]+)/machines/(?P<machine_id>[^/]+)/stop")
def f_machine_stop(hosts, state, req, app, machine_id):
    fly_may_run(state, req)
    m = fly_machine(state, req, app, machine_id)
    m["state"] = "stopped"
    state.setdefault("stopped", []).append(machine_id)
    return Response.json(200, {"ok": True})


@route("fly", "POST", r"/v1/apps/(?P<app>[^/]+)/machines/(?P<machine_id>[^/]+)/exec")
def f_machine_exec(hosts, state, req, app, machine_id):
    """Runs a command in a started machine (412 for one that isn't), as the Machines API's exec answers: its words in
    command (or cmd, split as a shell would), then stdout, stderr and exit_code (left out when it's 0, as Fly's is). env (with
    -0: NUL after each entry; an app in env_without_minus_0 has a BusyBox env that refuses it), printenv NAME, and anything
    else not found (127)."""
    fly_may_run(state, req)
    m = fly_machine(state, req, app, machine_id)
    if m["state"] != "started":
        raise ApiError(412, f"failed to exec: machine {machine_id} is not running")
    body = req.json({}) or {}
    words = body.get("command") or (body.get("cmd") or "").split()
    env = fly_machine_env(state, app, m)
    stdout, stderr, code = "", "", 0
    if words[:1] == ["env"] and words[1:] in ([], ["-0"]):
        if words[1:] == ["-0"] and app in (state.get("env_without_minus_0") or []):
            stderr, code = "env: unrecognized option: 0\nBusyBox v1.36.1 multi-call binary.", 1
        else:
            end = "\0" if words[1:] == ["-0"] else "\n"
            stdout = "".join(f"{k}={v}{end}" for k, v in env.items())
    elif words[:1] == ["printenv"] and len(words) == 2:
        if words[1] in env:
            stdout = env[words[1]] + "\n"
        else:
            code = 1
    else:
        stderr, code = f"exec: \"{words[0] if words else ''}\": executable file not found in $PATH", 127
    answer = {"stdout": stdout, "stderr": stderr}
    if code:
        answer["exit_code"] = code
    return Response.json(200, answer)


@route("fly", "GET", r"/v1/apps/(?P<app>[^/]+)/secrets")
def f_secrets(hosts, state, req, app):
    """Secrets by name; their values only from the app's own machines (never here)."""
    fly_app(state, req, app)
    if req.query.get("show_secrets") == "true":
        raise ApiError(403, "show_secrets is only allowed from the app's Machines")
    names = (state.get("secrets") or {}).get(app, [])
    return Response.json(200, {"secrets": [{"name": n if isinstance(n, str) else n["name"], "digest": fly_hex("secret/" + app + str(n), 16),
                                            "created_at": "2026-01-01T00:00:00Z", "updated_at": "2026-01-01T00:00:00Z"} for n in names]})


@route("fly", "GET", r"/v1/apps/(?P<app>[^/]+)/ip_assignments")
def f_ips(hosts, state, req, app):
    fly_app(state, req, app)
    return Response.json(200, {"ips": (state.get("ips") or {}).get(app, [])})


@route("fly", "GET", r"/v1/apps/(?P<app>[^/]+)/certificates")
def f_certificates(hosts, state, req, app):
    fly_app(state, req, app)
    certificates = (state.get("certificates") or {}).get(app, [])
    page, cursor = fly_page(certificates, req, lambda c: c["hostname"], 500, default=25)
    body = {"certificates": page, "total_count": len(certificates)}
    if cursor:
        body["next_cursor"] = cursor
    return Response.json(200, body)


@route("fly", "GET", r"/v1/apps/(?P<app>[^/]+)/volumes")
def f_volumes(hosts, state, req, app):
    fly_app(state, req, app)
    page, cursor = fly_page((state.get("volumes") or {}).get(app, []), req, lambda v: v["id"], 1000)
    return Response.json(200, page, {"fly-next-cursor": cursor} if cursor else None)


@route("fly", "GET", r"/v1/postgres")
def f_postgres_list(hosts, state, req):
    org = fly_org(state, req, req.query.get("org_slug"))
    return Response.json(200, {"data": [{k: v for k, v in c.items() if k in ("id", "name", "plan", "region", "status", "attached_apps", "created_at")}
                                        for c in state.get("postgres") or [] if c["organization"] == org["slug"]]})


@route("fly", "GET", r"/v1/postgres/(?P<cluster>[^/]+)")
def f_postgres(hosts, state, req, cluster):
    readable = {o["slug"] for o in fly_orgs(state, req)}
    for c in state.get("postgres") or []:
        if cluster in (c["id"], c["name"]) and c["organization"] in readable:
            org = next((o for o in state.get("orgs") or [] if o["slug"] == c["organization"]), {"slug": c["organization"], "name": c["organization"]})
            return Response.json(200, {"data": dict(c, organization={"slug": org["slug"], "name": org["name"]})})
    raise ApiError(404, "Postgres cluster not found")


# ---- Fly's GraphQL API (api.fly.io), as much as Move in asks of it ----

def fy_organizations(state, req, args):
    orgs = sorted(fly_orgs(state, req), key=lambda o: o["slug"])
    start = 0
    if args.get("after"):
        start = next((n + 1 for n, o in enumerate(orgs) if o["slug"] == args["after"]), len(orgs))
    first = int(args.get("first") or 100)
    page = orgs[start:start + first]
    return {"nodes": [{"id": o["id"], "slug": o["slug"], "name": o["name"], "type": o["type"]} for o in page],
            "pageInfo": {"hasNextPage": start + first < len(orgs), "endCursor": page[-1]["slug"] if page else None}, "totalCount": len(orgs)}


def fy_app(state, req, args):
    app = fly_app(state, req, args.get("name") or "")
    return dict(app, currentReleaseUnprocessed={"configDefinition": (state.get("configs") or {}).get(app["name"])})


FLY_FIELDS = {"organizations": fy_organizations, "app": fy_app}


@route("fly", "POST", FLY_GRAPH)
def fy_graphql(hosts, state, req):
    """Fly's GraphQL API, read-only: organizations and app(name) answered whole (selection sets aren't applied). Fly answers
    a refusal inside a 200: errors with the field's path, its data null."""
    if req.host != "api.fly.io":
        raise ApiError(404, "Not Found")
    body = req.json({}) or {}
    try:
        fields = GraphQL(body.get("query") or "", body.get("variables")).fields()
    except ValueError as e:
        return Response.json(200, {"data": None, "errors": [{"message": f"Parse error: {e}"}]})
    unknown = [name for _, name, _ in fields if name not in FLY_FIELDS]
    if unknown:
        return Response.json(200, {"data": None, "errors": [{"message": f"Field '{unknown[0]}' doesn't exist on type 'Queries'"}]})
    data, errors = {}, []
    for alias, name, args in fields:
        try:
            data[alias] = FLY_FIELDS[name](state, req, args)
        except ApiError as e:
            data[alias] = None
            errors.append({"message": e.message, "path": [alias], "extensions": {"code": "NOT_FOUND" if e.status == 404 else "UNAUTHORIZED"}})
    return Response.json(200, {"data": data, "errors": errors} if errors else {"data": data})


# ---- the control API's part ----

def control_routes(hosts):
    """The control API's routes, /__control/hosts/...: (method, compiled pattern, handler(req, **groups))."""
    routes = []

    def add(method, pattern):
        def wrap(fn):
            routes.append((method, re.compile("^/__control/hosts" + pattern + "$"), fn))
            return fn
        return wrap

    @add("POST", "/reset")
    def c_reset(req):
        """Every host empty again (no tokens, no projects): this stand-in's part of POST /__control/reset."""
        hosts.reset()
        return {"ok": True}

    @add("POST", r"/(?P<name>[a-z]+)/load")
    def c_load(req, name):
        """What the host knows from now on, in its own shapes (see the module's description)."""
        return hosts.load(name, req.json({}) or {})

    @add("GET", r"/(?P<name>[a-z]+)")
    def c_state(req, name):
        return hosts.public(name)

    return routes
