"""The Move in hosts' stand-in (hosts.py), its handlers called directly: the token check, each host's routes in its own
shapes, paging, the control routes. Run: python3 -m unittest discover -s tests/e2e/standins -p hosts_test.py
Each host's builder adds its own part here, with the shapes its unit tests use."""
import copy
import json
import os
import sys
import time
import unittest
import urllib.parse

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from hosts import Hosts, control_routes  # noqa: E402

TOKEN = "test-token-not-real-vercel"


class FakeRequest:
    """What hosts.py reads of a request: as common.Request has it."""

    def __init__(self, method, url, host="api.vercel.com", token=TOKEN, body=None, headers=None):
        parts = urllib.parse.urlsplit(url)
        self.method = method
        self.path = parts.path
        self.query_string = parts.query
        self.query = {k: v[-1] for k, v in urllib.parse.parse_qs(parts.query, keep_blank_values=True).items()}
        self.headers = {"Authorization": f"Bearer {token}"} if token else {}
        self.headers.update(headers or {})
        self.host = host
        self.client = "203.0.113.10"
        self.body = json.dumps(body).encode() if body is not None else b""

    def json(self, default=None):
        return json.loads(self.body) if self.body else default


VERCEL = {
    "tokens": [TOKEN],
    "user": {"id": "usr_1", "username": "pat", "name": "Pat", "email": "pat@example.com", "defaultTeamId": None},
    "teams": [{"id": "team_acme", "slug": "acme", "name": "Acme"}, {"id": "team_lab", "slug": "lab", "name": "Lab"}],
    "projects": [
        {"id": "prj_shop", "name": "shop", "accountId": "team_acme", "framework": "nextjs", "nodeVersion": "22.x", "rootDirectory": "apps/web",
         "link": {"type": "github", "org": "acme", "repo": "shop", "productionBranch": "main", "deployHooks": []}},
        {"id": "prj_docs", "name": "docs", "accountId": "team_acme", "framework": "vite", "nodeVersion": "20.x"},
        {"id": "prj_mine", "name": "mine", "accountId": "usr_1", "framework": None, "nodeVersion": "22.x"},
    ],
    "env": {"prj_shop": [
        {"id": "env_1", "key": "NEXT_PUBLIC_SITE_NAME", "value": "Shop", "type": "plain", "target": ["production", "preview"]},
        {"id": "env_2", "key": "STRIPE_SECRET_KEY", "value": "not-a-real-key", "type": "sensitive", "target": ["production"]},
        {"id": "env_3", "key": "DATABASE_URL", "value": "postgres://app:not-a-real-password@db.example.com/shopdb", "type": "encrypted",
         "target": ["production", "preview"], "contentHint": {"type": "postgres-url", "storeId": "store_db1"}},
    ]},
    "domains": {"prj_shop": [
        {"name": "example.com"}, {"name": "www.example.com", "redirect": "example.com", "redirectStatusCode": 308}, {"name": "shop.vercel.app"},
    ]},
    "routes": {"prj_shop": [{"id": "rt_1", "name": "Old blog", "enabled": True,
                             "route": {"src": "^/blog/([^/]+?)$", "headers": {"Location": "/news/$1"}, "status": 308}}]},
    "bulk_redirects": {"prj_shop": [{"source": f"/old-{n}", "destination": f"/new-{n}", "permanent": True} for n in range(5)]},
    "shared_env": [{"id": "senv_1", "key": "LOG_LEVEL", "value": "info", "type": "encrypted", "projectId": ["prj_shop", "prj_docs"]}],
}


class VercelStandIn(unittest.TestCase):
    def setUp(self):
        self.hosts = Hosts()
        self.hosts.load("vercel", VERCEL)

    def get(self, url, token=TOKEN, host="api.vercel.com"):
        call = {}
        resp = self.hosts.api(FakeRequest("GET", url, host, token), call)
        return resp.status, json.loads(resp.body) if resp.body else None, call

    def test_only_a_loaded_token_is_taken(self):
        status, body, _ = self.get("/v2/teams", token="test-token-somebody-elses")
        self.assertEqual(401, status)
        self.assertEqual("not_authorized", body["error"]["code"])
        self.assertEqual(401, self.get("/v2/teams", token=None)[0])

    def test_teams_page_by_time(self):
        status, first, _ = self.get("/v2/teams?limit=1")
        self.assertEqual(200, status)
        self.assertEqual(["team_acme"], [t["id"] for t in first["teams"]])
        self.assertIsNotNone(first["pagination"]["next"])
        _, second, _ = self.get(f"/v2/teams?limit=1&until={first['pagination']['next']}")
        self.assertEqual(["team_lab"], [t["id"] for t in second["teams"]])
        self.assertIsNone(second["pagination"]["next"])

    def test_projects_are_the_teams_or_the_users_own(self):
        _, team, _ = self.get("/v10/projects?limit=100&teamId=team_acme")
        self.assertEqual(["prj_shop", "prj_docs"], [p["id"] for p in team["projects"]])
        _, own, _ = self.get("/v10/projects?limit=100")
        self.assertEqual(["prj_mine"], [p["id"] for p in own["projects"]])
        _, paged, _ = self.get("/v10/projects?limit=1&teamId=team_acme")
        self.assertEqual(1, len(paged["projects"]))
        self.assertEqual(403, self.get("/v10/projects?teamId=team_nobody")[0])

    def test_a_project_by_id_or_name_and_a_gone_one(self):
        self.assertEqual("prj_shop", self.get("/v9/projects/shop?teamId=team_acme")[1]["id"])
        status, body, _ = self.get("/v9/projects/prj_gone?teamId=team_acme")
        self.assertEqual(404, status)
        self.assertEqual("not_found", body["error"]["code"])

    def test_env_values_come_decrypted_only_when_allowed(self):
        _, listed, _ = self.get("/v10/projects/prj_shop/env?decrypt=true&teamId=team_acme")
        by_key = {e["key"]: e for e in listed["envs"]}
        self.assertEqual("postgres://app:not-a-real-password@db.example.com/shopdb", by_key["DATABASE_URL"]["value"])
        self.assertTrue(by_key["DATABASE_URL"]["decrypted"])
        self.assertEqual("", by_key["STRIPE_SECRET_KEY"]["value"])
        _, hidden, _ = self.get("/v10/projects/prj_shop/env?teamId=team_acme")
        self.assertFalse({e["key"]: e for e in hidden["envs"]}["DATABASE_URL"]["decrypted"])
        _, one, _ = self.get("/v1/projects/prj_shop/env/env_3?teamId=team_acme")
        self.assertTrue(one["decrypted"])
        self.hosts.load("vercel", dict(VERCEL, decrypt_in_list=False))
        _, kept, _ = self.get("/v10/projects/prj_shop/env?decrypt=true&teamId=team_acme")
        self.assertFalse({e["key"]: e for e in kept["envs"]}["DATABASE_URL"]["decrypted"])

    def test_domains_routes_bulk_redirects_and_shared_env(self):
        _, domains, _ = self.get("/v9/projects/prj_shop/domains?limit=2&teamId=team_acme")
        self.assertEqual(["example.com", "www.example.com"], [d["name"] for d in domains["domains"]])
        _, rest, _ = self.get(f"/v9/projects/prj_shop/domains?limit=2&teamId=team_acme&until={domains['pagination']['next']}")
        self.assertEqual(["shop.vercel.app"], [d["name"] for d in rest["domains"]])
        self.assertEqual("Old blog", self.get("/v1/projects/prj_shop/routes?teamId=team_acme")[1]["routes"][0]["name"])
        _, bulk, _ = self.get("/v1/bulk-redirects?projectId=prj_shop&page=2&per_page=2&teamId=team_acme")
        self.assertEqual(["/old-2", "/old-3"], [r["source"] for r in bulk["redirects"]])
        self.assertEqual(3, bulk["pagination"]["numPages"])
        _, shared, _ = self.get("/v1/env?projectId=prj_shop&teamId=team_acme")
        self.assertFalse(shared["data"][0]["decrypted"])
        self.assertEqual("info", self.get("/v1/env/senv_1?teamId=team_acme")[1]["value"])

    def test_a_path_vercel_doesnt_answer_here_is_unrouted(self):
        status, _, call = self.get("/v6/deployments")
        self.assertEqual(404, status)
        self.assertTrue(call["unrouted"])

    def test_an_injected_failure_has_vercels_shape_and_a_retry_after(self):
        resp = self.hosts.injected_response({"status": 429, "headers": {}}, FakeRequest("GET", "/v2/teams"))
        self.assertEqual(429, resp.status)
        self.assertEqual("1", resp.headers["Retry-After"])
        self.assertEqual("rate_limited", json.loads(resp.body)["error"]["code"])

    def test_move_in_only_reads_so_a_deployment_isnt_routed(self):
        # Move in never builds or changes anything on Vercel: no deployment can be made on the stand-in.
        status, _, call = self.get("/v13/deployments")
        self.assertEqual(404, status)
        self.assertTrue(call["unrouted"])


HEROKU_TOKEN = "test-token-not-real-heroku"
READ_ONLY = "test-token-not-real-heroku-read"
VERSION_3 = {"Accept": "application/vnd.heroku+json; version=3"}

HEROKU = {
    "tokens": [HEROKU_TOKEN, READ_ONLY],
    "token_scopes": {READ_ONLY: ["read"]},
    "account": {"email": "pat@example.com", "name": "Pat"},
    "teams": [{"name": "acme"}, {"name": "lab"}],
    "apps": [{"name": "shop", "team": "acme", "buildpack_provided_description": "Ruby/Rack"}, {"name": "blog", "team": "acme"}, {"name": "mine"}],
    "formation": {"shop": [{"type": "web", "command": "bundle exec puma -C config/puma.rb"},
                           {"type": "worker", "command": "bundle exec sidekiq", "quantity": 2, "size": "Standard-2X"}]},
    "config_vars": {"shop": {"DATABASE_URL": "postgres://u:not-a-real-password@db.example.com:5432/d1", "RAILS_ENV": "production"}},
    "domains": {"shop": [{"hostname": "www.example.com"}, {"hostname": "example.com"}]},
    "addons": {"shop": [{"name": "postgresql-standin-1", "addon_service": {"name": "heroku-postgresql"},
                         "plan": {"name": "heroku-postgresql:essential-0"}, "config_vars": ["DATABASE_URL"]}]},
    "attachments": {"shop": [{"name": "DATABASE", "addon": {"name": "postgresql-standin-1"}}]},
    "buildpacks": {"shop": [{"ordinal": 0, "buildpack": {"name": "heroku/ruby", "url": "heroku/ruby"}}]},
    "releases": {"shop": [{"slug": {"id": "slug-2"}}, {"slug": {"id": "slug-1"}}]},
    "slugs": {"slug-2": {"process_types": {"web": "bundle exec puma -C config/puma.rb", "release": "bin/rails db:migrate"},
                         "commit": "60883d9e8947a57e04dc9124f25df004866a2051"}},
    "pipeline_couplings": {"shop": {"stage": "production", "pipeline": {"id": "pipe-1", "name": "shop-pipeline"}}},
    "review_app_configs": {"pipe-1": {"automatic_review_apps": True}},
}


class HerokuStandIn(unittest.TestCase):
    def setUp(self):
        self.hosts = Hosts()
        self.hosts.load("heroku", HEROKU)

    def get(self, url, token=HEROKU_TOKEN, headers=VERSION_3):
        resp = self.hosts.api(FakeRequest("GET", url, "api.heroku.com", token, headers=headers), {})
        return resp.status, json.loads(resp.body) if resp.body else None, resp.headers

    def test_only_a_loaded_token_asking_for_version_3_is_taken(self):
        status, body, _ = self.get("/teams", token="test-token-somebody-elses")
        self.assertEqual((401, "unauthorized"), (status, body["id"]))
        status, body, _ = self.get("/teams", headers={})
        self.assertEqual((406, "not_acceptable"), (status, body["id"]))
        self.assertEqual(200, self.get("/teams")[0])

    def test_teams_and_apps_page_by_range(self):
        status, first, headers = self.get("/teams", headers=dict(VERSION_3, Range="name ..; max=1"))
        self.assertEqual((206, ["acme"]), (status, [t["name"] for t in first]))
        status, second, _ = self.get("/teams", headers=dict(VERSION_3, Range=headers["Next-Range"]))
        self.assertEqual((200, ["lab"]), (status, [t["name"] for t in second]))
        self.assertEqual(["blog", "shop"], sorted(a["name"] for a in self.get("/teams/acme/apps", headers=dict(VERSION_3, Range="id ..; max=1000"))[1]))
        acme = first[0]["id"]
        self.assertEqual(2, len(self.get(f"/teams/{acme}/apps")[1]))
        self.assertEqual(["mine"], [a["name"] for a in self.get("/users/~/apps")[1]])
        self.assertEqual(404, self.get("/teams/nobody/apps")[0])
        status, body, _ = self.get("/teams", headers=dict(VERSION_3, Range="hostname ..; max=1"))
        self.assertEqual((416, "requested_range_not_satisfiable"), (status, body["id"]))

    def test_an_app_by_id_or_name_with_its_team_and_a_gone_one(self):
        _, shop, _ = self.get("/apps/shop")
        self.assertEqual(("acme", "https://git.heroku.com/shop.git"), (shop["team"]["name"], shop["git_url"]))
        self.assertEqual("shop", self.get(f"/apps/{shop['id']}")[1]["name"])
        status, body, _ = self.get("/apps/nope")
        self.assertEqual((404, "not_found"), (status, body["id"]))

    def test_an_apps_formation_config_vars_domains_and_add_ons(self):
        self.assertEqual(["web", "worker"], sorted(f["type"] for f in self.get("/apps/shop/formation")[1]))
        self.assertEqual("production", self.get("/apps/shop/config-vars")[1]["RAILS_ENV"])
        domains = self.get("/apps/shop/domains")[1]
        self.assertEqual({"heroku": 1, "custom": 2}, {k: sum(d["kind"] == k for d in domains) for k in ("heroku", "custom")})
        addon = self.get("/apps/shop/addons")[1][0]
        attachment = self.get("/apps/shop/addon-attachments")[1][0]
        self.assertEqual(addon["id"], attachment["addon"]["id"])
        self.assertEqual("heroku/ruby", self.get("/apps/shop/buildpack-installations")[1][0]["buildpack"]["name"])

    def test_config_vars_and_the_account_need_their_scopes(self):
        status, body, _ = self.get("/apps/shop/config-vars", token=READ_ONLY)
        self.assertEqual((403, "forbidden"), (status, body["id"]))
        self.assertEqual(403, self.get("/account", token=READ_ONLY)[0])
        self.assertEqual("Pat", self.get("/account")[1]["name"])
        self.assertEqual(200, self.get("/apps/shop/formation", token=READ_ONLY)[0])

    def test_releases_newest_first_their_slug_and_the_pipeline(self):
        status, newest, headers = self.get("/apps/shop/releases", headers=dict(VERSION_3, Range="version ..; order=desc, max=1"))
        self.assertEqual((206, [2], True), (status, [r["version"] for r in newest], newest[0]["current"]))
        _, older, _ = self.get("/apps/shop/releases", headers=dict(VERSION_3, Range=headers["Next-Range"]))
        self.assertEqual([1], [r["version"] for r in older])
        self.assertEqual("bin/rails db:migrate", self.get("/apps/shop/slugs/slug-2")[1]["process_types"]["release"])
        self.assertEqual(404, self.get("/apps/shop/slugs/slug-9")[0])
        coupling = self.get("/apps/shop/pipeline-couplings")[1]
        self.assertEqual(("production", "pipe-1"), (coupling["stage"], coupling["pipeline"]["id"]))
        self.assertTrue(self.get("/pipelines/pipe-1/review-app-config")[1]["automatic_review_apps"])
        self.assertEqual(404, self.get("/apps/blog/pipeline-couplings")[0])


NETLIFY_TOKEN = "test-token-not-real-netlify"
NETLIFY_DB = "postgresql://reader:not-a-real-password@ep-calm-1.eu-central-1.aws.neon.tech/neondb?sslmode=require"

NETLIFY = {
    "tokens": [NETLIFY_TOKEN],
    "accounts": [{"name": "Acme", "slug": "acme"}, {"name": "Lab", "slug": "lab"}],
    "sites": [
        {"name": "shop", "account_slug": "acme", "custom_domain": "example.com", "domain_aliases": ["shop.example.org"],
         "build_settings": {"provider": "github", "repo_path": "acme/shop", "repo_url": "https://github.com/acme/shop", "repo_branch": "main",
                            "cmd": "npm run build", "dir": "dist"},
         "published_deploy": {"framework": "next", "function_schedules": [{"name": "nightly", "cron": "@daily"}]}},
        {"name": "docs", "account_slug": "acme", "published_deploy": None},
        {"name": "lab-site", "account_slug": "lab"},
    ],
    "env": {"shop": [
        {"key": "NODE_VERSION", "values": [{"value": "20", "context": "all"}]},
        {"key": "STRIPE_SECRET_KEY", "is_secret": True,
         "values": [{"value": "not-a-real-key", "context": "production"}, {"value": "test-value-not-real", "context": "dev"}]},
    ]},
    "shared_env": {"acme": [{"key": "SENTRY_DSN", "values": [{"value": "https://public@sentry.example.com/1"}]}]},
    "shared_env_refused": ["lab"],
    "forms": {"shop": [{"name": "contact", "submission_count": 3}]},
    "traffic_splits": {"shop": [{"name": "checkout", "branches": [{"branch": "main", "percentage": 50}], "active": True}]},
    "build_hooks": {"shop": [{"title": "CMS", "branch": "main"}]},
    "databases": {"shop": NETLIFY_DB},
}


class NetlifyStandIn(unittest.TestCase):
    def setUp(self):
        self.hosts = Hosts()
        self.hosts.load("netlify", NETLIFY)
        self.shop = next(s for s in self.hosts.public("netlify")["sites"] if s["name"] == "shop")

    def get(self, url, token=NETLIFY_TOKEN):
        resp = self.hosts.api(FakeRequest("GET", url, "api.netlify.com", token), {})
        return resp.status, json.loads(resp.body) if resp.body else None, resp.headers

    def test_only_a_loaded_token_is_taken(self):
        status, body, _ = self.get("/api/v1/accounts", token="test-token-somebody-elses")
        self.assertEqual((401, 401), (status, body["code"]))
        self.assertEqual(["acme", "lab"], [a["slug"] for a in self.get("/api/v1/accounts")[1]])

    def test_sites_page_by_the_link_header(self):
        status, first, headers = self.get("/api/v1/acme/sites?page=1&per_page=1")
        self.assertEqual((200, ["shop"]), (status, [s["name"] for s in first]))
        self.assertIn('rel="next"', headers["Link"])
        _, second, headers = self.get("/api/v1/acme/sites?page=2&per_page=1")
        self.assertEqual(["docs"], [s["name"] for s in second])
        self.assertNotIn('rel="next"', headers["Link"])
        self.assertIn('rel="prev"', headers["Link"])
        self.assertEqual(3, len(self.get("/api/v1/sites?filter=all&page=1&per_page=100")[1]))
        self.assertNotIn("Link", self.get("/api/v1/sites?filter=all")[2])
        self.assertEqual(["shop", "docs"], [s["name"] for s in self.get(f"/api/v1/{self.shop['account_id']}/sites")[1]])
        self.assertEqual(404, self.get("/api/v1/nobody/sites")[0])

    def test_a_site_by_id_or_name_with_its_addresses_and_a_gone_one(self):
        _, shop, _ = self.get("/api/v1/sites/shop")
        self.assertEqual((self.shop["id"], "acme", "https://shop.netlify.app"), (shop["id"], shop["account_slug"], shop["ssl_url"]))
        self.assertEqual(["main"], shop["build_settings"]["allowed_branches"])
        self.assertEqual("nightly", shop["published_deploy"]["function_schedules"][0]["name"])
        self.assertIsNone(self.get("/api/v1/sites/docs")[1]["published_deploy"])
        self.assertEqual("shop", self.get(f"/api/v1/sites/{shop['id']}")[1]["name"])
        status, body, _ = self.get("/api/v1/sites/nope")
        self.assertEqual((404, 404), (status, body["code"]))

    def test_variables_hide_a_secrets_values_but_its_dev_one_and_the_teams_need_an_owner(self):
        _, env, _ = self.get(f"/api/v1/accounts/acme/env?site_id={self.shop['id']}")
        by_key = {e["key"]: e for e in env}
        self.assertEqual("20", by_key["NODE_VERSION"]["values"][0]["value"])
        self.assertEqual(["builds", "functions", "runtime", "post-processing"], by_key["NODE_VERSION"]["scopes"])
        values = {v["context"]: v for v in by_key["STRIPE_SECRET_KEY"]["values"]}
        self.assertNotIn("value", values["production"])
        self.assertEqual("test-value-not-real", values["dev"]["value"])
        self.assertEqual("SENTRY_DSN", self.get("/api/v1/accounts/acme/env")[1][0]["key"])
        self.assertEqual(403, self.get("/api/v1/accounts/lab/env")[0])
        # A site of another team's isn't this one's.
        self.assertEqual(404, self.get(f"/api/v1/accounts/lab/env?site_id={self.shop['id']}")[0])
        # The data loaded stays as it was: only the answer hides the value.
        self.assertEqual("not-a-real-key", self.hosts.public("netlify")["env"][self.shop["id"]][1]["values"][0]["value"])

    def test_forms_split_tests_build_hooks_and_the_database(self):
        self.assertEqual(3, self.get("/api/v1/sites/shop/forms")[1][0]["submission_count"])
        self.assertTrue(self.get("/api/v1/sites/shop/traffic_splits")[1][0]["active"])
        self.assertTrue(self.get("/api/v1/sites/shop/build_hooks")[1][0]["url"].startswith("https://api.netlify.com/build_hooks/"))
        self.assertEqual([], self.get("/api/v1/sites/docs/forms")[1])
        self.assertEqual(NETLIFY_DB, self.get("/api/v1/sites/shop/database?role=netlifydb_readonly")[1]["connection_string"])
        self.assertEqual(422, self.get("/api/v1/sites/shop/database")[0])
        self.assertEqual(404, self.get("/api/v1/sites/docs/database?role=netlifydb_readonly")[0])

    def test_an_injected_failure_has_netlifys_shape(self):
        resp = self.hosts.injected_response({"status": 429}, FakeRequest("GET", "/api/v1/accounts", "api.netlify.com"))
        self.assertEqual((429, "1"), (resp.status, resp.headers["Retry-After"]))
        self.assertEqual(429, json.loads(resp.body)["code"])


RENDER_TOKEN = "test-token-not-real-render"
RENDER_ONE_WORKSPACE = "test-token-not-real-render-lab"

RENDER = {
    "tokens": [RENDER_TOKEN, RENDER_ONE_WORKSPACE],
    "owners": [{"name": "Acme"}, {"name": "Lab"}, {"name": "Pat", "type": "user"}],
    "services": [
        {"name": "shop-web", "type": "web_service", "environmentId": "production", "repo": "https://github.com/acme/shop", "branch": "main",
         "serviceDetails": {"runtime": "node", "envSpecificDetails": {"buildCommand": "npm ci", "startCommand": "npm start"}}},
        {"name": "shop-nightly", "type": "cron_job", "environmentId": "production", "serviceDetails": {"schedule": "0 3 * * *"}},
        {"name": "docs", "type": "static_site", "serviceDetails": {"publishPath": "dist"}},
        {"name": "lab-api", "type": "private_service"},
    ],
    "env_vars": {"shop-web": [{"key": "DATABASE_URL", "value": "postgresql://shop:not-a-real-password@dpg-standin-a/shop"},
                              {"key": "LOG_LEVEL", "value": "info"}, {"key": "PORT", "value": "10000"}]},
    "secret_files": {"shop-web": [{"name": ".env", "content": "not-a-real-file-content"}]},
    "custom_domains": {"shop-web": [{"name": "example.com"}, {"name": "www.example.com", "redirectForName": "example.com"}]},
    "routes": {"docs": [{"type": "rewrite", "source": "/*", "destination": "/index.html"}]},
    "headers": {"docs": [{"path": "/*", "name": "X-Frame-Options", "value": "DENY"}]},
    "projects": [{"name": "shop"}],
    "environments": [{"name": "production", "projectId": "shop"}],
    "blueprints": [{"name": "docs-stack", "repo": "https://github.com/acme/docs", "resources": [{"name": "docs"}, {"name": "docs-db"}]}],
    "env_groups": [{"name": "shared-config", "environmentId": "production", "serviceLinks": ["shop-web"],
                    "envVars": [{"key": "SENTRY_DSN", "value": "https://public@sentry.example.com/1"}]}],
    "postgres": [{"name": "shop-db", "environmentId": "production"}, {"name": "docs-db", "ipAllowList": []}],
    "key_value": [{"name": "shop-cache", "environmentId": "production"}],
}


class RenderStandIn(unittest.TestCase):
    def setUp(self):
        self.hosts = Hosts()
        state = dict(RENDER)
        self.hosts.load("render", state)
        loaded = self.hosts.public("render")
        self.lab = next(o["id"] for o in loaded["owners"] if o["name"] == "Lab")
        # The lab key reads only Lab's workspace, where lab-api is.
        loaded["token_owners"] = {RENDER_ONE_WORKSPACE: [self.lab]}
        for s in loaded["services"]:
            if s["name"] == "lab-api":
                s["ownerId"] = self.lab
        self.hosts.load("render", loaded)
        self.state = self.hosts.public("render")
        self.ids = {x["name"]: x["id"] for kind in ("services", "postgres", "key_value", "env_groups", "projects", "environments", "blueprints")
                    for x in self.state[kind]}

    def get(self, url, token=RENDER_TOKEN):
        resp = self.hosts.api(FakeRequest("GET", url, "api.render.com", token), {})
        return resp.status, json.loads(resp.body) if resp.body else None

    def test_only_a_loaded_token_is_taken_and_a_one_workspace_key_reads_its_own(self):
        status, body = self.get("/v1/owners", token="test-token-somebody-elses")
        self.assertEqual((401, "unauthorized"), (status, body["id"]))
        self.assertEqual(["Acme", "Lab", "Pat"], [o["owner"]["name"] for o in self.get("/v1/owners")[1]])
        self.assertEqual(["Lab"], [o["owner"]["name"] for o in self.get("/v1/owners", token=RENDER_ONE_WORKSPACE)[1]])
        self.assertEqual(["lab-api"], [s["service"]["name"] for s in self.get("/v1/services", token=RENDER_ONE_WORKSPACE)[1]])
        self.assertEqual(404, self.get(f"/v1/services/{self.ids['shop-web']}", token=RENDER_ONE_WORKSPACE)[0])
        status, body = self.get(f"/v1/services?ownerId={self.state['owners'][0]['id']}", token=RENDER_ONE_WORKSPACE)
        self.assertEqual((403, "forbidden"), (status, body["id"]))
        self.assertTrue(self.state["owners"][2]["id"].startswith("usr-"))

    def test_lists_page_by_cursor_with_each_item_in_its_kind(self):
        status, first = self.get("/v1/services?limit=2")
        self.assertEqual((200, ["shop-web", "shop-nightly"]), (status, [s["service"]["name"] for s in first]))
        _, rest = self.get(f"/v1/services?limit=2&cursor={first[-1]['cursor']}")
        self.assertEqual(["docs", "lab-api"], [s["service"]["name"] for s in rest])
        self.assertEqual((400, "bad_request"), (self.get("/v1/services?cursor=nope")[0], self.get("/v1/services?cursor=nope")[1]["id"]))
        _, env = self.get(f"/v1/services?environmentId={self.ids['production']}&includePreviews=false&limit=100")
        self.assertEqual(["shop-web", "shop-nightly"], [s["service"]["name"] for s in env])
        self.assertTrue(self.ids["shop-nightly"].startswith("crn-"))
        self.assertTrue(self.ids["shop-web"].startswith("srv-"))

    def test_a_services_details_variables_files_domains_and_a_sites_rules(self):
        web = self.ids["shop-web"]
        _, service = self.get(f"/v1/services/{web}")
        self.assertEqual(("shop-web", "shop-web", "https://shop-web.onrender.com"), (service["name"], service["slug"], service["serviceDetails"]["url"]))
        _, envs = self.get(f"/v1/services/{web}/env-vars?limit=2")
        self.assertEqual(["DATABASE_URL", "LOG_LEVEL"], [e["envVar"]["key"] for e in envs])
        _, more = self.get(f"/v1/services/{web}/env-vars?limit=2&cursor={envs[-1]['cursor']}")
        self.assertEqual(["PORT"], [e["envVar"]["key"] for e in more])
        self.assertEqual(".env", self.get(f"/v1/services/{web}/secret-files")[1][0]["secretFile"]["name"])
        domains = [d["customDomain"] for d in self.get(f"/v1/services/{web}/custom-domains")[1]]
        self.assertEqual([("example.com", "apex", ""), ("www.example.com", "subdomain", "example.com")],
                         [(d["name"], d["domainType"], d["redirectForName"]) for d in domains])
        docs = self.ids["docs"]
        self.assertEqual("/index.html", self.get(f"/v1/services/{docs}/routes")[1][0]["route"]["destination"])
        self.assertEqual("DENY", self.get(f"/v1/services/{docs}/headers")[1][0]["header"]["value"])
        self.assertEqual(400, self.get(f"/v1/services/{web}/routes")[0])
        self.assertEqual(404, self.get("/v1/services/srv-nope")[0])

    def test_projects_environments_blueprints_and_env_groups(self):
        _, projects = self.get("/v1/projects")
        self.assertEqual([self.ids["production"]], projects[0]["project"]["environmentIds"])
        self.assertEqual(400, self.get("/v1/environments")[0])
        _, envs = self.get(f"/v1/environments?projectId={self.ids['shop']}")
        environment = envs[0]["environment"]
        self.assertEqual(([self.ids["shop-web"], self.ids["shop-nightly"]], [self.ids["shop-db"]], [self.ids["shop-cache"]], [self.ids["shared-config"]]),
                         (environment["serviceIds"], environment["databasesIds"], environment["redisIds"], environment["envGroupIds"]))
        self.assertEqual("production", self.get(f"/v1/environments/{self.ids['production']}")[1]["name"])
        _, blueprints = self.get("/v1/blueprints")
        self.assertNotIn("resources", blueprints[0]["blueprint"])
        _, blueprint = self.get(f"/v1/blueprints/{self.ids['docs-stack']}")
        self.assertEqual([(self.ids["docs"], "static_site"), (self.ids["docs-db"], "postgres")], [(r["id"], r["type"]) for r in blueprint["resources"]])
        _, groups = self.get("/v1/env-groups")
        self.assertNotIn("envVars", groups[0]["envGroup"])
        self.assertEqual([self.ids["shop-web"]], [l["id"] for l in groups[0]["envGroup"]["serviceLinks"]])
        self.assertEqual("SENTRY_DSN", self.get(f"/v1/env-groups/{self.ids['shared-config']}")[1]["envVars"][0]["key"])

    def test_postgres_with_its_connection_info_and_key_value(self):
        _, dbs = self.get("/v1/postgres")
        shop = dbs[0]["postgres"]
        self.assertEqual(("shop_db", "16", [{"cidrBlock": "0.0.0.0/0", "description": "everywhere"}]), (shop["databaseName"], shop["version"], shop["ipAllowList"]))
        self.assertEqual([], dbs[1]["postgres"]["ipAllowList"])
        _, info = self.get(f"/v1/postgres/{shop['id']}/connection-info")
        self.assertTrue(info["externalConnectionString"].startswith("postgresql://shop_db_user:"))
        self.assertIn(f"@{shop['id']}-a.oregon-postgres.render.com/shop_db", info["externalConnectionString"])
        self.assertIn(f"@{shop['id']}-a/shop_db", info["internalConnectionString"])
        _, kvs = self.get("/v1/key-value")
        self.assertEqual(("shop-cache", []), (kvs[0]["keyValue"]["name"], kvs[0]["keyValue"]["ipAllowList"]))
        self.assertTrue(kvs[0]["keyValue"]["id"].startswith("red-"))

    def test_an_injected_failure_has_renders_shape(self):
        resp = self.hosts.injected_response({"status": 429}, FakeRequest("GET", "/v1/owners", "api.render.com"))
        self.assertEqual((429, "1"), (resp.status, resp.headers["Retry-After"]))
        self.assertEqual("rate_limited", json.loads(resp.body)["id"])


RAILWAY_TOKEN = "test-token-not-real-railway"
RAILWAY_WORKSPACE_TOKEN = "test-token-not-real-railway-lab"

RAILWAY = {
    "tokens": [RAILWAY_TOKEN, RAILWAY_WORKSPACE_TOKEN],
    "token_workspaces": {RAILWAY_WORKSPACE_TOKEN: ["Lab"]},
    "user": {"name": "Pat", "email": "pat@example.com"},
    "workspaces": [{"name": "Acme"}, {"name": "Lab"}],
    "projects": [
        {"name": "shop", "workspaceId": "Acme", "services": [{"name": "web"}, {"name": "api"}], "volumes": [{"name": "uploads"}],
         "environments": [{"name": "production"}, {"name": "staging"}, {"name": "shop-pr-3", "isEphemeral": True}]},
        {"name": "blog", "workspaceId": "Acme"},
        {"name": "lab", "workspaceId": "Lab"},
    ],
    "configs": {
        "shop/production": {
            "services": {
                "web": {"source": {"repo": "acme/shop", "branch": "main"},
                        "networking": {"serviceDomains": {"web-production.up.railway.app": {"port": 8080}}, "customDomains": {"shop.example.com": {}}},
                        "volumeMounts": {"uploads": {"mountPath": "/data"}},
                        "variables": {"DATABASE_URL": {"value": "${{Postgres.DATABASE_URL}}"}, "PGHOST": {"value": "${{Postgres.PGHOST}}"},
                                      "API_URL": {"value": "http://${{api.RAILWAY_PRIVATE_DOMAIN}}:${{api.PORT}}"},
                                      "SENTRY_DSN": {"value": "${{shared.SENTRY_DSN}}"}, "STRIPE_SECRET_KEY": {"value": "not-a-real-key", "isSealed": True}}},
                "api": {"source": {"repo": "acme/shop"}, "networking": {"privateNetworkEndpoint": "api"}, "variables": {"PORT": {"value": "3000"}}},
                "Postgres": {"source": {"image": "ghcr.io/railwayapp-templates/postgres-ssl:17"}, "networking": {"tcpProxies": {"5432": {}}}},
                "Redis": {"source": {"image": "redis:8.2.1"}},
            },
            "sharedVariables": {"SENTRY_DSN": {"value": "https://public@sentry.example.com/1"}, "LOCKED": {"value": "not-a-real-value", "isSealed": True}},
            "buckets": {"bkt-1": {"region": "us-west2"}},
        },
    },
    "tcp_proxies": {"Postgres": {"domain": "pg.standin.example", "proxyPort": 15432}},
}


class RailwayStandIn(unittest.TestCase):
    def setUp(self):
        self.hosts = Hosts()
        self.state = self.hosts.load("railway", RAILWAY)
        self.ids = {x["name"]: x["id"] for x in self.state["workspaces"] + self.state["projects"]}
        shop = self.state["projects"][0]
        self.ids.update({x["name"]: x["id"] for x in shop["services"] + shop["environments"] + shop["volumes"]})

    def graph(self, query, variables=None, token=RAILWAY_TOKEN):
        req = FakeRequest("POST", "/graphql/v2", "backboard.railway.com", token, body={"query": query, "variables": variables or {}})
        call = {}
        resp = self.hosts.api(req, call)
        self.hosts.describe(req, call)
        return resp.status, json.loads(resp.body) if resp.body else None, call

    def test_the_token_reads_its_workspaces_and_a_workspace_token_only_its_own(self):
        status, body, call = self.graph("query Workspaces { apiToken { workspaces { id name } } }")
        self.assertEqual((200, ["Acme", "Lab"], "Workspaces"), (status, [w["name"] for w in body["data"]["apiToken"]["workspaces"]], call["operation"]))
        _, body, _ = self.graph("query Workspaces { apiToken { workspaces { id name } } }", token=RAILWAY_WORKSPACE_TOKEN)
        self.assertEqual(["Lab"], [w["name"] for w in body["data"]["apiToken"]["workspaces"]])
        _, body, _ = self.graph("query Me { me { workspaces { id name } } }")
        self.assertEqual(2, len(body["data"]["me"]["workspaces"]))
        _, body, _ = self.graph("query Me { me { workspaces { id name } } }", token=RAILWAY_WORKSPACE_TOKEN)
        self.assertEqual((None, "Not Authorized", ["me"]), (body["data"], body["errors"][0]["message"], body["errors"][0]["path"]))
        status, body, _ = self.graph("query { apiToken { workspaces { id } } }", token="test-token-somebody-elses")
        self.assertEqual(401, status)
        self.assertIn("errors", body)

    def test_projects_page_by_cursor_with_their_services_and_instances(self):
        query = ("query Projects($workspaceId: String, $after: String) { projects(workspaceId: $workspaceId, first: 1, after: $after) "
                 "{ edges { node { id } } pageInfo { hasNextPage endCursor } } }")
        _, first, _ = self.graph(query, {"workspaceId": self.ids["Acme"], "after": None})
        page = first["data"]["projects"]
        shop = page["edges"][0]["node"]
        self.assertEqual(("shop", True), (shop["name"], page["pageInfo"]["hasNextPage"]))
        self.assertEqual(["web", "api", "Postgres", "Redis"], [e["node"]["name"] for e in shop["services"]["edges"]])
        production = next(e["node"] for e in shop["environments"]["edges"] if e["node"]["name"] == "production")
        self.assertEqual(("acme/shop", "ghcr.io/railwayapp-templates/postgres-ssl:17"),
                         tuple(i["node"]["source"]["repo"] or i["node"]["source"]["image"] for i in production["serviceInstances"]["edges"][::2]))
        _, rest, _ = self.graph(query, {"workspaceId": self.ids["Acme"], "after": page["pageInfo"]["endCursor"]})
        self.assertEqual((["blog"], False), ([e["node"]["name"] for e in rest["data"]["projects"]["edges"]], rest["data"]["projects"]["pageInfo"]["hasNextPage"]))
        _, refused, _ = self.graph(query, {"workspaceId": self.ids["Acme"]}, token=RAILWAY_WORKSPACE_TOKEN)
        self.assertEqual("Not Authorized", refused["errors"][0]["message"])

    def test_a_project_and_its_environments_config_with_values_only_when_decrypted(self):
        _, body, _ = self.graph("query Project($id: String!) { project(id: $id) { id name } }", {"id": self.ids["shop"]})
        project = body["data"]["project"]
        self.assertEqual((self.ids["production"], ["production", "staging", "shop-pr-3"]),
                         (project["baseEnvironmentId"], [e["node"]["name"] for e in project["environments"]["edges"]]))
        _, gone, _ = self.graph('query { project(id: "prj-nope") { id } }')
        self.assertEqual(("Project not found", None), (gone["errors"][0]["message"], gone["data"]))
        query = ("query Environment($id: String!, $projectId: String) { environment(id: $id, projectId: $projectId) "
                 "{ id name config(decryptVariables: true) } }")
        _, body, call = self.graph(query, {"id": self.ids["production"], "projectId": self.ids["shop"]})
        config = body["data"]["environment"]["config"]
        self.assertEqual("Environment", call["operation"])
        web = config["services"][self.ids["web"]]
        self.assertEqual("${{Postgres.DATABASE_URL}}", web["variables"]["DATABASE_URL"]["value"])
        self.assertEqual({"isSealed": True}, web["variables"]["STRIPE_SECRET_KEY"])
        self.assertEqual({self.ids["uploads"]: {"mountPath": "/data"}}, web["volumeMounts"])
        # A database service of a known image gets its template's variables.
        self.assertIn("DATABASE_PUBLIC_URL", config["services"][self.ids["Postgres"]]["variables"])
        _, plain, _ = self.graph(query.replace("decryptVariables: true", "decryptVariables: false"), {"id": self.ids["production"]})
        self.assertNotIn("value", plain["data"]["environment"]["config"]["services"][self.ids["web"]]["variables"]["DATABASE_URL"])

    def test_variables_resolve_references_as_railway_does_and_come_as_written_unrendered(self):
        query = ("query Variables($projectId: String!, $environmentId: String!, $s0: String!) {"
                 " shared: variables(projectId: $projectId, environmentId: $environmentId)"
                 " s0: variables(projectId: $projectId, environmentId: $environmentId, serviceId: $s0)"
                 " r0: variables(projectId: $projectId, environmentId: $environmentId, serviceId: $s0, unrendered: true) }")
        _, body, _ = self.graph(query, {"projectId": self.ids["shop"], "environmentId": self.ids["production"], "s0": self.ids["web"]})
        data = body["data"]
        self.assertEqual({"SENTRY_DSN": "https://public@sentry.example.com/1"}, data["shared"])
        web = data["s0"]
        self.assertEqual("postgresql://postgres:not-a-real-password@postgres.railway.internal:5432/railway", web["DATABASE_URL"])
        self.assertEqual(("postgres.railway.internal", "http://api.railway.internal:3000", "https://public@sentry.example.com/1"),
                         (web["PGHOST"], web["API_URL"], web["SENTRY_DSN"]))
        self.assertEqual(("web-production.up.railway.app", "web.railway.internal"), (web["RAILWAY_PUBLIC_DOMAIN"], web["RAILWAY_PRIVATE_DOMAIN"]))
        self.assertNotIn("STRIPE_SECRET_KEY", web)
        self.assertEqual("${{Postgres.DATABASE_URL}}", data["r0"]["DATABASE_URL"])
        self.assertNotIn("RAILWAY_PRIVATE_DOMAIN", data["r0"])
        # The Postgres's public address goes through its TCP proxy; the Redis has none, so its public address has no host.
        _, pg, _ = self.graph('query($p: String!, $e: String!, $s: String!) { variables(projectId: $p, environmentId: $e, serviceId: $s) }',
                              {"p": self.ids["shop"], "e": self.ids["production"], "s": self.ids["Postgres"]})
        self.assertEqual("postgresql://postgres:not-a-real-password@pg.standin.example:15432/railway", pg["data"]["variables"]["DATABASE_PUBLIC_URL"])
        _, redis, _ = self.graph('query($p: String!, $e: String!, $s: String!) { variables(projectId: $p, environmentId: $e, serviceId: $s) }',
                                 {"p": self.ids["shop"], "e": self.ids["production"], "s": self.ids["Redis"]})
        self.assertEqual("redis://default:not-a-real-password@:", redis["data"]["variables"]["REDIS_PUBLIC_URL"])

    def test_a_field_it_doesnt_have_and_a_mutation_are_refused(self):
        status, body, _ = self.graph("query { deployments { edges { node { id } } } }")
        self.assertEqual((400, "GRAPHQL_VALIDATION_FAILED"), (status, body["errors"][0]["extensions"]["code"]))
        status, body, _ = self.graph('mutation { projectDelete(id: "x") }')
        self.assertEqual(400, status)
        status, body, _ = self.graph("query { project(id: ")
        self.assertEqual((400, "GRAPHQL_PARSE_FAILED"), (status, body["errors"][0]["extensions"]["code"]))

    def test_an_injected_failure_has_railways_shape(self):
        resp = self.hosts.injected_response({"status": 429}, FakeRequest("POST", "/graphql/v2", "backboard.railway.com"))
        self.assertEqual((429, "1"), (resp.status, resp.headers["Retry-After"]))
        self.assertEqual("Rate limit exceeded", json.loads(resp.body)["errors"][0]["message"])


FLY_TOKEN = "FlyV1 fm2_test-token-not-real-fly"
FLY_PERSONAL = "fo1_test-token-not-real-fly"

FLY = {
    "tokens": [FLY_TOKEN, FLY_PERSONAL],
    "token_orgs": {FLY_TOKEN: ["acme"]},
    "orgs": [{"slug": "personal", "name": "Pat Doe", "type": "PERSONAL"}, {"slug": "acme", "name": "Acme"}],
    "apps": [{"name": "shop", "organization": "acme"}, {"name": "api", "organization": "acme"}, {"name": "blog", "organization": "acme"},
             {"name": "mine", "organization": "personal"}],
    "machines": {"shop": [
        {"region": "iad", "config": {"image": "registry.fly.io/shop:deployment-01JSTANDIN", "env": {"PORT": "8080"}, "init": {"cmd": ["./bin/rails", "server"]},
                                     "services": [{"protocol": "tcp", "internal_port": 8080, "ports": [{"port": 443, "handlers": ["tls", "http"]}]}]}},
        {"region": "lhr", "config": {"image": "registry.fly.io/shop:deployment-01JSTANDIN", "metadata": {"fly_process_group": "worker"}}},
        {"state": "destroyed", "config": {"metadata": {"fly_process_group": "fly_app_release_command"}}},
    ]},
    "secrets": {"shop": ["DATABASE_URL", "SECRET_KEY_BASE"]},
    "ips": {"shop": [{"ip": "66.241.124.10", "shared": True}]},
    "certificates": {"shop": [{"hostname": f"site{n}.example.com"} for n in range(30)]},
    "volumes": {"shop": [{"name": "data", "size_gb": 3}]},
    "configs": {"shop": {"app": "shop", "deploy": {"release_command": "./bin/rails db:prepare"}, "processes": {"app": "./bin/rails server", "worker": "bin/jobs"}}},
    "postgres": [{"name": "shop-db", "organization": "acme", "attached_apps": ["shop"]}, {"name": "lab-db", "organization": "personal", "attached_apps": ["mine"]}],
}


class FlyStandIn(unittest.TestCase):
    def setUp(self):
        self.hosts = Hosts()
        self.state = self.hosts.load("fly", FLY)

    def get(self, url, token=FLY_TOKEN, host="api.machines.dev", scheme=None):
        auth = {"Authorization": f"{scheme} {token}" if scheme else token}
        resp = self.hosts.api(FakeRequest("GET", url, host, None, headers=auth), {})
        return resp.status, json.loads(resp.body) if resp.body else None, resp.headers

    def graph(self, query, variables=None, token=FLY_TOKEN):
        auth = token if token.startswith("FlyV1 ") else "Bearer " + token
        req = FakeRequest("POST", "/graphql", "api.fly.io", None, body={"query": query, "variables": variables or {}}, headers={"Authorization": auth})
        call = {}
        resp = self.hosts.api(req, call)
        self.hosts.describe(req, call)
        return resp.status, json.loads(resp.body), call

    def test_a_loaded_token_is_taken_with_its_flyv1_prefix_or_without_and_another_is_flys_401(self):
        self.assertEqual(200, self.get("/v1/tokens/current")[0])
        self.assertEqual(200, self.get("/v1/tokens/current", FLY_TOKEN, scheme="Bearer")[0])
        self.assertEqual(200, self.get("/v1/tokens/current", "fm2_test-token-not-real-fly", scheme="FlyV1")[0])
        self.assertEqual(200, self.get("/v1/tokens/current", FLY_PERSONAL, scheme="Bearer")[0])
        status, body, _ = self.get("/v1/tokens/current", "FlyV1 fm2_test-token-somebody-elses")
        self.assertEqual((401, ["error"]), (status, list(body)))

    def test_an_organization_token_names_its_organization_and_reads_only_its_apps(self):
        _, body, _ = self.get("/v1/tokens/current")
        self.assertEqual([("acme", "Acme")], [(t["org_slug"], t["organization"]) for t in body["tokens"]])
        self.assertEqual([], self.get("/v1/tokens/current", FLY_PERSONAL, scheme="Bearer")[1]["tokens"])
        status, body, _ = self.get("/v1/apps?org_slug=acme&limit=2")
        self.assertEqual((200, ["api", "blog"], "blog", 3), (status, [a["name"] for a in body["apps"]], body["next_cursor"], body["total_apps"]))
        self.assertEqual({"slug": "acme", "name": "Acme"}, body["apps"][0]["organization"])
        _, rest, _ = self.get("/v1/apps?org_slug=acme&limit=2&cursor=blog")
        self.assertEqual((["shop"], False), ([a["name"] for a in rest["apps"]], "next_cursor" in rest))
        self.assertEqual(3, len(self.get("/v1/apps?org_slug=acme")[1]["apps"]))
        self.assertEqual(404, self.get("/v1/apps?org_slug=personal")[0])
        self.assertEqual(["mine"], [a["name"] for a in self.get("/v1/apps?org_slug=personal", FLY_PERSONAL, scheme="Bearer")[1]["apps"]])
        self.assertEqual(400, self.get("/v1/apps")[0])
        self.assertEqual(404, self.get("/v1/apps/mine")[0])

    def test_an_apps_machines_page_by_the_next_cursor_header_with_their_config_filled_in(self):
        _, app, _ = self.get("/v1/apps/shop")
        self.assertEqual(("deployed", 2, 1), (app["status"], app["machine_count"], app["volume_count"]))
        status, first, headers = self.get("/v1/apps/shop/machines?limit=1")
        self.assertEqual((200, 1), (status, len(first)))
        self.assertEqual(("app", "registry.fly.io", "shop", "deployment-01JSTANDIN"),
                         (first[0]["config"]["metadata"]["fly_process_group"], first[0]["image_ref"]["registry"], first[0]["image_ref"]["repository"], first[0]["image_ref"]["tag"]))
        _, second, headers2 = self.get(f"/v1/apps/shop/machines?limit=1&cursor={headers['fly-next-cursor']}")
        self.assertEqual(("worker", "lhr", None), (second[0]["config"]["metadata"]["fly_process_group"], second[0]["region"], headers2.get("fly-next-cursor")))
        self.assertEqual(2, len(self.get("/v1/apps/shop/machines")[1]))
        self.assertEqual(3, len(self.get("/v1/apps/shop/machines?include_deleted=true")[1]))
        self.assertNotIn("config", self.get("/v1/apps/shop/machines?summary=true")[1][0])

    def test_secrets_come_by_name_and_certificates_volumes_and_addresses_as_fly_lists_them(self):
        _, secrets, _ = self.get("/v1/apps/shop/secrets")
        self.assertEqual(["DATABASE_URL", "SECRET_KEY_BASE"], [s["name"] for s in secrets["secrets"]])
        self.assertTrue(all("value" not in s for s in secrets["secrets"]))
        self.assertEqual(403, self.get("/v1/apps/shop/secrets?show_secrets=true")[0])
        _, certificates, _ = self.get("/v1/apps/shop/certificates")
        self.assertEqual((25, 30, "site24.example.com", "Ready"),
                         (len(certificates["certificates"]), certificates["total_count"], certificates["next_cursor"], certificates["certificates"][0]["status"]))
        _, rest, _ = self.get("/v1/apps/shop/certificates?limit=500&cursor=site24.example.com")
        self.assertEqual((5, False), (len(rest["certificates"]), "next_cursor" in rest))
        self.assertEqual(["data"], [v["name"] for v in self.get("/v1/apps/shop/volumes?limit=500")[1]])
        self.assertEqual(["66.241.124.10"], [i["ip"] for i in self.get("/v1/apps/shop/ip_assignments")[1]["ips"]])

    def test_managed_postgres_lists_its_organizations_clusters_with_their_attached_apps(self):
        _, body, _ = self.get("/v1/postgres?org_slug=acme")
        cluster = body["data"][0]
        self.assertEqual((["shop-db"], [{"name": "shop"}]), ([c["name"] for c in body["data"]], cluster["attached_apps"]))
        _, detail, _ = self.get(f"/v1/postgres/{cluster['id']}")
        self.assertEqual(("17", {"slug": "acme", "name": "Acme"}), (detail["data"]["pg_major_version"], detail["data"]["organization"]))
        self.assertEqual(404, self.get("/v1/postgres/lab-db")[0])
        self.assertEqual(400, self.get("/v1/postgres")[0])

    def test_graphql_answers_organizations_and_the_deployed_config_on_api_fly_io(self):
        query = "query Organizations($after: String) { organizations(first: 1, after: $after) { nodes { slug name type } pageInfo { hasNextPage endCursor } } }"
        status, body, call = self.graph(query, {"after": None}, FLY_PERSONAL)
        page = body["data"]["organizations"]
        self.assertEqual((200, ["acme"], True, "Organizations"), (status, [o["slug"] for o in page["nodes"]], page["pageInfo"]["hasNextPage"], call["operation"]))
        _, body, _ = self.graph(query, {"after": "acme"}, FLY_PERSONAL)
        self.assertEqual([("personal", "PERSONAL")], [(o["slug"], o["type"]) for o in body["data"]["organizations"]["nodes"]])
        config_query = "query DeployedConfig($appName: String!) { app(name: $appName) { currentReleaseUnprocessed { configDefinition } } }"
        _, body, call = self.graph(config_query, {"appName": "shop"})
        self.assertEqual(("./bin/rails db:prepare", "DeployedConfig"),
                         (body["data"]["app"]["currentReleaseUnprocessed"]["configDefinition"]["deploy"]["release_command"], call["operation"]))
        _, gone, _ = self.graph(config_query, {"appName": "mine"})
        self.assertEqual((None, ["app"]), (gone["data"]["app"], gone["errors"][0]["path"]))
        _, unknown, _ = self.graph("query { viewer { email } }")
        self.assertIn("errors", unknown)
        req = FakeRequest("POST", "/graphql", "api.machines.dev", None, body={"query": query}, headers={"Authorization": FLY_TOKEN})
        self.assertEqual(404, self.hosts.api(req, {}).status)

    def test_an_injected_failure_has_flys_shape(self):
        resp = self.hosts.injected_response({"status": 429}, FakeRequest("GET", "/v1/apps", "api.machines.dev"))
        self.assertEqual((429, "1"), (resp.status, resp.headers["Retry-After"]))
        self.assertEqual({"error": "Rate limit exceeded"}, json.loads(resp.body))

    # ---- running a command in a machine (exec), starting and stopping one ----

    def post(self, url, body=None, token=FLY_TOKEN):
        resp = self.hosts.api(FakeRequest("POST", url, "api.machines.dev", None, body=body, headers={"Authorization": token}), {})
        return resp.status, json.loads(resp.body) if resp.body else None

    def with_values(self, **extra):
        state = copy.deepcopy(FLY)
        state["secrets"] = {"shop": [{"name": "DATABASE_URL", "value": "postgres://app:not-a-real-password@shop-db.flycast:5432/shop"},
                                     {"name": "SECRET_KEY_BASE", "value": "line one=1\nline two"}, "UNSET_ONE"]}
        state.update(extra)
        self.hosts.load("fly", state)
        return [m["id"] for m in self.get("/v1/apps/shop/machines")[1]]

    def test_exec_runs_env_and_printenv_in_a_running_machine_with_the_secrets_values(self):
        web, _ = self.with_values()
        status, out = self.post(f"/v1/apps/shop/machines/{web}/exec", {"command": ["env", "-0"]})
        entries = dict(e.split("=", 1) for e in out["stdout"].split("\0") if e)
        self.assertEqual((200, "line one=1\nline two", "8080", "shop"), (status, entries["SECRET_KEY_BASE"], entries["PORT"], entries["FLY_APP_NAME"]))
        self.assertNotIn("UNSET_ONE", entries)
        self.assertNotIn("exit_code", out)
        self.assertEqual("postgres://app:not-a-real-password@shop-db.flycast:5432/shop\n", self.post(f"/v1/apps/shop/machines/{web}/exec", {"cmd": "printenv DATABASE_URL"})[1]["stdout"])
        self.assertEqual(1, self.post(f"/v1/apps/shop/machines/{web}/exec", {"command": ["printenv", "UNSET_ONE"]})[1]["exit_code"])
        self.assertEqual(127, self.post(f"/v1/apps/shop/machines/{web}/exec", {"command": ["cat", "/etc/passwd"]})[1]["exit_code"])
        # The secrets list still never has a value.
        self.assertTrue(all("value" not in s for s in self.get("/v1/apps/shop/secrets")[1]["secrets"]))
        # A BusyBox env refuses -0.
        web, _ = self.with_values(env_without_minus_0=["shop"])
        _, busybox = self.post(f"/v1/apps/shop/machines/{web}/exec", {"command": ["env", "-0"]})
        self.assertEqual((1, ""), (busybox["exit_code"], busybox["stdout"]))

    def test_a_stopped_machine_takes_no_command_until_started_and_stops_again(self):
        web, _ = self.with_values()
        self.post(f"/v1/apps/shop/machines/{web}/stop")
        status, body = self.post(f"/v1/apps/shop/machines/{web}/exec", {"command": ["env", "-0"]})
        self.assertEqual((412, ["error"]), (status, list(body)))
        status, started = self.post(f"/v1/apps/shop/machines/{web}/start")
        self.assertEqual((200, "stopped"), (status, started["previous_state"]))
        self.assertEqual("started", self.get(f"/v1/apps/shop/machines/{web}")[1]["state"])
        self.assertEqual(200, self.post(f"/v1/apps/shop/machines/{web}/exec", {"command": ["env", "-0"]})[0])
        self.assertEqual((200, {"ok": True}), self.post(f"/v1/apps/shop/machines/{web}/stop"))
        state = self.hosts.public("fly")
        self.assertEqual(([web], [web, web]), (state["started"], state["stopped"]))
        self.assertEqual(404, self.get("/v1/apps/shop/machines/m-nope")[0])

    def test_a_read_only_token_may_not_run_start_or_stop_anything(self):
        web, _ = self.with_values(token_readonly=[FLY_TOKEN])
        for action, body in (("exec", {"command": ["env", "-0"]}), ("start", None), ("stop", None)):
            self.assertEqual(403, self.post(f"/v1/apps/shop/machines/{web}/{action}", body)[0], action)
        self.assertEqual(200, self.get("/v1/apps/shop/machines")[0])


class EveryHost(unittest.TestCase):
    def test_each_host_takes_only_its_own_loaded_token(self):
        hosts = Hosts()
        for host, shape in (("api.netlify.com", "code"), ("api.heroku.com", "id"), ("api.render.com", "message"),
                            ("backboard.railway.com", "errors"), ("api.fly.io", "error"), ("api.machines.dev", "error")):
            resp = hosts.api(FakeRequest("GET", "/anything", host), {})
            self.assertEqual(401, resp.status, host)
            self.assertIn(shape, json.loads(resp.body), host)

    def test_the_control_routes_load_show_and_reset(self):
        hosts = Hosts()
        routes = {(m, rx.pattern): fn for m, rx, fn in control_routes(hosts)}
        load = next(fn for (m, p), fn in routes.items() if m == "POST" and p.endswith("/load$"))
        state = next(fn for (m, p), fn in routes.items() if m == "GET")
        reset = next(fn for (m, p), fn in routes.items() if m == "POST" and p.endswith("/reset$"))
        load(FakeRequest("POST", "/__control/hosts/netlify/load", body={"tokens": ["test-token-not-real-netlify"]}), name="netlify")
        self.assertEqual(["test-token-not-real-netlify"], state(FakeRequest("GET", "/__control/hosts/netlify"), name="netlify")["tokens"])
        reset(FakeRequest("POST", "/__control/hosts/reset"))
        self.assertEqual({}, state(FakeRequest("GET", "/__control/hosts/netlify"), name="netlify"))


if __name__ == "__main__":
    unittest.main()
