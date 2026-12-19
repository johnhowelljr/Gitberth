"""Scenario 60: the Neon stand-in, with Neon's own driver.

An app moved in from Vercel whose code reaches its database with Neon's own driver (@neondatabase/serverless, or
@vercel/postgres on it) never speaks Postgres's protocol: it calls Neon's endpoint over HTTPS (/sql at api.<the rest of
its host>) and over a WebSocket (/v2 at its host). Gitberth's Neon stand-in answers both in front of a plain Postgres.

- A Postgres server on Gitberth's network with a table of rows and a role whose password is full of special characters.
- Gitberth makes its stand-in as a move does (dotnet Gitberth.dll --neon-standin-ensure, in Gitberth's own container):
  gitberth-neon-<server>, Gitberth's own image, labelled as its helper with its server, back after a reboot, on the shared
  network as db.<server>.neon.gitberth.internal, db-pooler.… and api.…, nothing published, nobody's user, a read-only
  root; the local CA's key stays in Gitberth's data folder (never in the stand-in). Asked again, it's left as it is.
- A Node app (tests/e2e/apps/neon-driver) given only DATABASE_URL, POSTGRES_URL (pooled), POSTGRES_URL_NON_POOLING and
  NODE_EXTRA_CA_CERTS (the CA's certificate as a file) reads the rows, typed: neon() over HTTP (a parameter, a read-only
  transaction, an error with its SQLSTATE), Pool and Client over the WebSocket (a transaction rolled back), the driver's
  0.10 and 0.7 lines, and @vercel/postgres's sql and createClient. A wrong password is Postgres's own refusal both ways.
- psql reaches the same name on 5432 with TLS checked against the CA (sslmode=verify-full), as migrations would.
"""
import io
import json
import secrets
import subprocess
import tarfile
from urllib.parse import quote

from e2e import config
from e2e.engine import docker
from e2e.wait import until

SHARED = "gitberth"
ROLE = DATABASE = "shop"
APP_IMAGE = "gbe2e-neon-driver:1"
CA_PATH = "/etc/gitberth/neon-ca.pem"
ROWS = [
    {"id": 1, "name": "kettle", "ok": True, "price": "12.50", "meta": {"tags": ["kitchen"]}, "at": "2026-12-17T10:00:00.000Z", "note": None},
    {"id": 2, "name": "café", "ok": False, "price": "3.25", "meta": {"n": 2}, "at": "2026-12-17T11:30:00.000Z", "note": "ünïcode ✓"},
]


def ensure(server, pooled=False):
    """What a move's database step does: the stand-in for the server, from Gitberth's own container; its answer as JSON."""
    args = ["exec", config.GITBERTH_CONTAINER, "dotnet", "Gitberth.dll", "--neon-standin-ensure", server, DATABASE, ROLE]
    return json.loads(docker(*args, *(["pooled"] if pooled else []), timeout=180).strip().splitlines()[-1])


def cp_into(container, path, text):
    """docker cp of one file into a container made but not started, its folders made too (as a config file's mount is)."""
    data = io.BytesIO()
    with tarfile.open(fileobj=data, mode="w") as tar:
        body = text.encode()
        info = tarfile.TarInfo(path.lstrip("/"))
        info.size, info.mode = len(body), 0o644
        tar.addfile(info, io.BytesIO(body))
    subprocess.run(["docker", "cp", "-", f"{container}:/"], input=data.getvalue(), check=True, capture_output=True, timeout=60)


def test_neons_own_driver_reads_a_copied_database_through_the_stand_in(engine, uniq):
    server = uniq("neonpg")
    app = uniq("neonapp")
    password = f"Ne on@p:w/rd#?&%'\"$;{secrets.token_hex(2)}"
    superuser = secrets.token_hex(12)
    standin = None
    try:
        # ---- A Postgres with a table, as a copy leaves it: the role owns its database and its rows.
        docker("run", "-d", "--name", server, "--network", SHARED, "--label", "gbe2e.part=neon-server",
               "-e", f"POSTGRES_PASSWORD={superuser}", "postgres:18", timeout=600)
        until(lambda: "accepting connections" in engine.exec(server, "pg_isready", "-h", "127.0.0.1", "-U", "postgres", check=False),
              120, f"{server} to take connections", seen=lambda: engine.logs(server, tail=5))

        def psql(sql, user="postgres", database="postgres"):
            return engine.exec(server, "psql", "-X", "-q", "-t", "-A", "-v", "ON_ERROR_STOP=1", "-U", user, "-d", database, "-c", sql)

        psql(f"CREATE ROLE {ROLE} LOGIN PASSWORD '{password.replace(chr(39), chr(39) * 2)}'")
        psql(f"CREATE DATABASE {DATABASE} OWNER {ROLE}")
        psql("CREATE TABLE items (id int PRIMARY KEY, name text NOT NULL, ok boolean NOT NULL, price numeric(6,2), meta jsonb, at timestamptz, note text);"
             "INSERT INTO items VALUES (1, 'kettle', true, 12.50, '{\"tags\": [\"kitchen\"]}', '2026-12-17T10:00:00Z', NULL),"
             "(2, 'café', false, 3.25, '{\"n\": 2}', '2026-12-17T11:30:00Z', 'ünïcode ✓');", user="postgres", database=DATABASE)
        psql(f"ALTER TABLE items OWNER TO {ROLE}", database=DATABASE)

        # ---- Gitberth makes its stand-in.
        use = ensure(server)
        standin = use["container"]
        domain = f"{server}.neon.gitberth.internal"
        assert (standin, use["host"], use["pooledHost"], use["apiHost"]) == (
            f"gitberth-neon-{server}", f"db.{domain}", f"db-pooler.{domain}", f"api.{domain}"), use
        assert use["variables"] == {"NODE_EXTRA_CA_CERTS": CA_PATH} and use["caPath"] == CA_PATH, use
        assert use["caPem"].startswith("-----BEGIN CERTIFICATE-----") and "PRIVATE KEY" not in use["caPem"], use
        made = engine.wait_running(standin, timeout=60)
        gitberths = engine.inspect(config.GITBERTH_CONTAINER)
        assert made["Image"] == gitberths["Image"], (made["Image"], gitberths["Image"])
        labels = made["Config"]["Labels"]
        assert (labels.get("gitberth.helper"), labels.get("gitberth.neon-server"), labels.get("gitberth.neon-backend")) == ("neon", server, f"{server}:5432"), labels
        host = made["HostConfig"]
        assert host["RestartPolicy"]["Name"] == "unless-stopped" and host["ReadonlyRootfs"] and host["CapDrop"] == ["ALL"], host
        assert not host.get("PortBindings") and not made["NetworkSettings"].get("Ports", {}).get("443/tcp"), (host.get("PortBindings"), made["NetworkSettings"].get("Ports"))
        assert made["Config"]["User"] == "65534:65534", made["Config"]["User"]
        aliases = made["NetworkSettings"]["Networks"][SHARED]["Aliases"] or []
        assert {use["host"], use["pooledHost"], use["apiHost"]} <= set(aliases), aliases
        # The CA's key stays in Gitberth's data folder: the stand-in has a key of its own.
        ca_key = engine.exec(config.GITBERTH_CONTAINER, "cat", "/data/neon/ca.key")
        assert "PRIVATE KEY" in ca_key and ca_key.strip() not in json.dumps(made), "the CA's key is in the stand-in"
        # Asked again: the same stand-in, the same CA.
        again = ensure(server)
        assert again["caPem"] == use["caPem"] and engine.inspect(standin)["Id"] == made["Id"], again

        # ---- The app: only its connection strings and NODE_EXTRA_CA_CERTS.
        docker("build", "-q", "-t", APP_IMAGE, "/e2e/apps/neon-driver", timeout=600)
        secret = quote(password, safe="")
        direct = f"postgresql://{ROLE}:{secret}@{use['host']}/{DATABASE}?sslmode=require"
        pooled = f"postgresql://{ROLE}:{secret}@{use['pooledHost']}/{DATABASE}?sslmode=require"
        docker("create", "--name", app, "--network", SHARED, "--label", "gbe2e.part=neon-app",
               "-e", f"DATABASE_URL={direct}", "-e", f"POSTGRES_URL={pooled}", "-e", f"POSTGRES_URL_NON_POOLING={direct}",
               "-e", f"NODE_EXTRA_CA_CERTS={CA_PATH}", APP_IMAGE)
        cp_into(app, CA_PATH, use["caPem"])
        printed = docker("start", "-a", app, timeout=180)
        lines = [line for line in printed.splitlines() if line.startswith("{")]
        assert lines, printed
        read = json.loads(lines[-1])
        # What the driver read, kept with the run's report.
        with open(f"{config.OUT}/neon-standin-read.json", "w", encoding="utf-8") as f:
            json.dump(read, f, ensure_ascii=False, indent=1)

        for way in ("http", "ws", "http_0_10", "ws_0_10", "http_0_7", "vercel_sql"):
            assert read[way] == ROWS, (way, read[way])
        assert read["http_param"] == [{"name": "café"}], read["http_param"]
        assert read["ws_param"] == [{"name": "kettle"}], read["ws_param"]
        assert read["http_transaction"] == {"n": 2, "who": ROLE}, read["http_transaction"]
        assert read["http_error"]["code"] == "42P01" and "nothing_here" in read["http_error"]["error"], read["http_error"]
        assert read["ws_client"] == [{"name": "from a WebSocket"}], read["ws_client"]
        assert read["vercel_client"] == [{"id": 1, "name": "kettle"}, {"id": 2, "name": "café"}], read["vercel_client"]
        for way in ("http_wrong_password", "ws_wrong_password"):
            assert read[way].get("code") == "28P01" and f'password authentication failed for user "{ROLE}"' in read[way]["error"], (way, read[way])
        # The WebSocket's transaction was rolled back.
        assert psql("SELECT count(*) FROM items", database=DATABASE).strip() == "2"

        # ---- Postgres's own protocol on the same name, with TLS checked against the CA, as migrations reach it.
        checked = f"postgresql://{ROLE}:{secret}@{use['host']}:5432/{DATABASE}?sslmode=verify-full&sslrootcert=/tmp/ca.pem"
        names = docker("run", "--rm", "--name", f"{app}-psql", "--network", SHARED, "--label", "gbe2e.tool=1", "-e", f"CA={use['caPem']}", "-e", f"URL={checked}",
                       "--entrypoint", "sh", "postgres:18", "-c",
                       'printf "%s" "$CA" > /tmp/ca.pem && psql "$URL" -XAtc "SELECT string_agg(name, \',\' ORDER BY id) || \' \' || ssl FROM items, pg_stat_ssl WHERE pid = pg_backend_pid() GROUP BY ssl"',
                       timeout=180).strip()
        # The stand-in's TLS ends at the stand-in: from there to the server it's Gitberth's network.
        assert names == "kettle,café false", names
        with open(f"{config.OUT}/neon-standin.log", "w", encoding="utf-8") as f:
            f.write(engine.logs(standin))
    finally:
        for name in (app, standin, server):
            if name:
                docker("rm", "-fv", name, check=False)
        # Its image too: one left in the rig's engine shows in New app's list of local images (the docs' pictures).
        docker("image", "rm", "-f", APP_IMAGE, check=False)
