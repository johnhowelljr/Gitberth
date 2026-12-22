"""Scenario 71: the `gitberth` command line (src/Gitberth.Cli), its file published as a release publishes it, against the
rig's Gitberth.

- login with an Admin token (piped in with --token-stdin) saves the sign-in for its user alone; whoami says the token and
  its access; a token Gitberth doesn't know is exit code 3, and a Gitberth out of reach 6.
- deploy puts a folder up as a new site under the sites' domain and prints its address, served through the edge, with
  node_modules left out; --replace puts its next version up at the same address.
- deploy --app makes an uploaded app from a folder and waits for its deploy; ls lists it with the upload it runs and its
  last deploy.
- env pull writes the app's variables into .env.local: its secret one's value with the Admin token (and that read is in
  the audit log by name, never by value), a comment instead with an Operate token (GITBERTH_TOKEN over the saved one).
- logs prints the app's lines.

Left to the unit tests (tests/Gitberth.Cli.Tests, CliEndpointsTests): every option, the quoting of .env.local, logs -f,
promote, rollback, open, the exit codes of each refusal.
"""
import json
import os
import re
import shutil
import stat
import subprocess
import tempfile

from e2e import audit
from e2e.net import call
from e2e.wait import until
from test_12_commit_statuses import domains_turned_on
from test_29_mcp import make_token
from test_56_sites import add_domain, remove_domain, visit_until


def cli_file(where):
    """The command line's file, copied out of the rig's gbe2e-cli image (inner.sh up builds it from the tree)."""
    box = "gbe2e-cli-copy"
    subprocess.run(["docker", "rm", "-f", box], capture_output=True)
    subprocess.run(["docker", "create", "--name", box, "gbe2e-cli:latest"], check=True, capture_output=True)
    try:
        subprocess.run(["docker", "cp", f"{box}:/gitberth", os.path.join(where, "gitberth")], check=True, capture_output=True)
    finally:
        subprocess.run(["docker", "rm", "-f", box], capture_output=True)
    path = os.path.join(where, "gitberth")
    os.chmod(path, 0o755)
    return path


class Cli:
    """Runs the command line in a folder of its own, with its own config file: (exit code, stdout, stderr)."""

    def __init__(self, exe, home):
        self.exe = exe
        self.home = home
        self.config = os.path.join(home, "config", "gitberth", "config.json")
        self.work = os.path.join(home, "work")
        os.makedirs(self.work, exist_ok=True)

    def run(self, *args, stdin=None, env=None, timeout=660):
        environment = {"PATH": os.environ.get("PATH", ""), "HOME": self.home, "GITBERTH_CONFIG": self.config}
        environment.update(env or {})
        done = subprocess.run([self.exe, *args], input=stdin, capture_output=True, text=True, cwd=self.work, env=environment, timeout=timeout)
        return done.returncode, done.stdout, done.stderr


def folder(base, name, files):
    path = os.path.join(base, name)
    for rel, text in files.items():
        full = os.path.join(path, rel)
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "w", encoding="utf-8") as f:
            f.write(text)
    return path


def tool(gitberth, token, name, args, timeout=660):
    status, _, text = call("POST", gitberth.url(f"/api/v1/tools/{name}"), body=args, headers={"Authorization": f"Bearer {token}"}, timeout=timeout)
    assert status == 200, (name, status, text)
    return json.loads(text)


def test_the_command_line_signs_in_deploys_a_folder_pulls_variables_and_reads_logs(page, new_page, gitberth, cloudflare, apps, uniq):
    home = tempfile.mkdtemp(prefix="gbcli-")
    zone = f"{uniq('cl')}.test"
    cloudflare.zone(zone)
    try:
        cli = Cli(cli_file(home), home)
        code, out, err = cli.run("version")
        assert code == 0 and re.fullmatch(r"gitberth \d+\.\d+\.\d+\S*\n", out), (code, out, err)

        # ---- Sign in ----
        admin, _ = make_token(gitberth, page, uniq("cli-admin"), "Admin")
        code, out, err = cli.run("login", "--url", gitberth.base, "--token-stdin", stdin=admin + "\n")
        assert code == 0, (out, err)
        assert "(Admin access)" in err, err
        assert stat.S_IMODE(os.stat(cli.config).st_mode) == 0o600, oct(os.stat(cli.config).st_mode)
        with open(cli.config, encoding="utf-8") as f:
            assert json.load(f) == {"url": gitberth.base, "token": admin}
        code, out, err = cli.run("whoami", "--json")
        assert code == 0 and json.loads(out)["access"] == "Admin", (out, err)
        code, _, err = cli.run("whoami", env={"GITBERTH_TOKEN": "gbt_" + "x" * 43})
        assert code == 3, err
        code, _, err = cli.run("ls", env={"GITBERTH_URL": "http://127.0.0.1:9"})
        assert code == 6 and "can't be reached" in err, err

        with domains_turned_on(gitberth, new_page, cloudflare):
            try:
                add_domain(gitberth, page, zone, "Save")

                # ---- A folder up as a site, its address printed ----
                site = folder(home, "launch", {"index.html": "<h1>launch v1</h1>", "node_modules/big.js": "x" * 1000})
                code, out, err = cli.run("deploy", site)
                assert code == 0, (out, err)
                address = out.strip()
                assert re.fullmatch(rf"https://[a-z0-9-]+\.{re.escape(zone)}", address), (out, err)
                assert "Left out, as New app's upload leaves them: node_modules." in err, err
                cloudflare.wait_runs()
                visit_until(cloudflare, address + "/", lambda r: r["status"] == 200 and "launch v1" in (r["body"] or ""), "the site's page")
                assert cloudflare.visit(address + "/node_modules/big.js")["status"] == 404

                # Its next version at the same address.
                with open(os.path.join(site, "index.html"), "w", encoding="utf-8") as f:
                    f.write("<h1>launch v2</h1>")
                code, out, err = cli.run("deploy", site, "--replace", address.replace("https://", ""))
                assert code == 0 and out.strip() == address, (out, err)
                visit_until(cloudflare, address + "/", lambda r: "launch v2" in (r["body"] or ""), "the site's next version")
            finally:
                remove_domain(gitberth, page, zone)

        # ---- A folder as an app: made, deployed, listed ----
        name = uniq("cliapp")
        app_folder = folder(home, "web", {"index.html": "<h1>the cli's app</h1>"})
        code, out, err = cli.run("deploy", app_folder, "--app", name)
        made = gitberth.app(name) if gitberth.db.app(name) else None
        if made is not None:
            apps.track(made)
        assert code == 0, (out, err)
        assert made is not None, err
        assert out.strip().startswith("http"), (out, err)
        # A visit, so its log has a request in it too (best effort: the log has nginx's start already).
        try:
            call("GET", out.strip(), timeout=5)
        except Exception:  # noqa: BLE001 - only for the log's sake
            pass
        code, out, err = cli.run("ls", name)
        assert code == 0, (out, err)
        row = next(line for line in out.splitlines() if line.startswith(name))
        sha = gitberth.db.app(name)["CurrentCommit"][:7]
        assert sha in row and re.search(r"#\d+ Succeeded", row), out

        # ---- env pull: the secret value with the Admin token, a comment with an Operate one ----
        tool(gitberth, admin, "set_env_vars", {"app": made.key, "wait": True, "set": [
            {"name": "PUBLIC_URL", "value": "https://cli.example.com"},
            {"name": "SIGNING_KEY", "value": "s3cret-value-71", "secret": True},
        ]})
        mark = audit.last_id()
        code, out, err = cli.run("env", "pull", "--app", name)
        assert code == 0, (out, err)
        with open(os.path.join(cli.work, ".env.local"), encoding="utf-8") as f:
            pulled = f.read()
        assert "PUBLIC_URL='https://cli.example.com'\n" in pulled and "SIGNING_KEY='s3cret-value-71'\n" in pulled, pulled
        assert stat.S_IMODE(os.stat(os.path.join(cli.work, ".env.local")).st_mode) == 0o600
        read = until(lambda: audit.since(mark, "action = 'app.env.secrets.read'"), 15, "the secret read in the audit log")
        assert "SIGNING_KEY" in read[0]["summary"] and "s3cret" not in json.dumps(read[0]), read

        operate, _ = make_token(gitberth, page, uniq("cli-operate"), "Operate")
        code, out, err = cli.run("env", "pull", ".env.operate", "--app", name, env={"GITBERTH_TOKEN": operate})
        assert code == 0, (out, err)
        with open(os.path.join(cli.work, ".env.operate"), encoding="utf-8") as f:
            pulled = f.read()
        assert "# SIGNING_KEY is secret: an Admin token pulls its value." in pulled and "s3cret" not in pulled, pulled
        assert "PUBLIC_URL='https://cli.example.com'" in pulled, pulled

        # ---- logs ----
        code, out, err = cli.run("logs", name, "-n", "20")
        assert code == 0, (out, err)
        assert out.strip(), err
    finally:
        shutil.rmtree(home, ignore_errors=True)
