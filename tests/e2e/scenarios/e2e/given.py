"""What a run was given on its stdin (run.sh test with E2E_STDIN=1): NAME=value lines, read once into this process's
memory, never into a variable, a file or a command line. A secret a scenario needs comes this way, such as a Proxmox
server's API token (test_51_server_app).

rig/inner.sh loads this module first, as a pytest plugin (-p e2e.given), when the run has a stdin: it reads it before
pytest captures it. Without one (any other run) nothing is read, and value() gives None. Nothing here prints a value."""
import sys

_VALUES = {}


def _read():
    try:
        if sys.stdin is None or sys.stdin.isatty():
            return
        text = sys.stdin.read()
    except (OSError, ValueError):
        return
    for line in text.splitlines():
        name, eq, value = line.strip().partition("=")
        if eq and name and not name.startswith("#"):
            _VALUES[name.strip()] = value.strip().strip("\"'")


_read()


def value(name):
    """The value given for name; None when there's none."""
    return _VALUES.get(name)
