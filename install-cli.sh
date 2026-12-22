#!/bin/sh
# The `gitberth` command line, for Linux and macOS: the file for this system from Gitberth's newest release, checked
# against its SHA-256 sum, put in /usr/local/bin when it can write there, else in ~/.local/bin.
#
#   curl -fsSL https://raw.githubusercontent.com/johnhowelljr/Gitberth/main/install-cli.sh | sh
#
# Settings (environment variables):
#   GITBERTH_CLI_VERSION   a release's version, like 1.19.0          the newest release
#   GITBERTH_CLI_DIR       the folder to put it in                    /usr/local/bin, else ~/.local/bin
# Windows: see docs/guides/cli.md for the PowerShell line.
set -eu

REPO="johnhowelljr/Gitberth"

say() { printf '%s\n' "$*"; }
fail() {
    printf 'gitberth: %s\n' "$1" >&2
    shift
    for line in "$@"; do printf '  %s\n' "$line" >&2; done
    exit 1
}

case "$(uname -s)" in
    Linux) os=linux ;;
    Darwin) os=macos ;;
    *) fail "this installer is for Linux and macOS; on Windows, see docs/guides/cli.md for the PowerShell line." ;;
esac
case "$(uname -m)" in
    x86_64 | amd64) arch=x64 ;;
    aarch64 | arm64) arch=arm64 ;;
    *) fail "there's no gitberth for $(uname -m) yet: there is for x64 and arm64." ;;
esac
file="gitberth-cli-$os-$arch"

if [ -n "${GITBERTH_CLI_VERSION:-}" ]; then
    base="https://github.com/$REPO/releases/download/v${GITBERTH_CLI_VERSION#v}"
else
    base="https://github.com/$REPO/releases/latest/download"
fi

if command -v curl >/dev/null 2>&1; then
    get() { curl -fsSL -o "$2" "$1"; }
elif command -v wget >/dev/null 2>&1; then
    get() { wget -q -O "$2" "$1"; }
else
    fail "curl or wget is needed to download it."
fi

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT INT TERM
say "Downloading $file from $base…"
get "$base/$file" "$tmp/gitberth" || fail "$base/$file couldn't be downloaded." "A release from before the command line has no file for it: leave GITBERTH_CLI_VERSION out for the newest."
get "$base/$file.sha256" "$tmp/gitberth.sha256" || fail "its SHA-256 sum ($base/$file.sha256) couldn't be downloaded."

want="$(cut -d ' ' -f 1 "$tmp/gitberth.sha256")"
if command -v sha256sum >/dev/null 2>&1; then
    got="$(sha256sum "$tmp/gitberth" | cut -d ' ' -f 1)"
elif command -v shasum >/dev/null 2>&1; then
    got="$(shasum -a 256 "$tmp/gitberth" | cut -d ' ' -f 1)"
else
    fail "sha256sum or shasum is needed to check the download."
fi
if [ -z "$want" ] || [ "$want" != "$got" ]; then
    fail "the download isn't what the release says it is (its SHA-256 sum differs): nothing was installed."
fi
chmod 755 "$tmp/gitberth"

dir="${GITBERTH_CLI_DIR:-}"
if [ -z "$dir" ]; then
    if [ -w /usr/local/bin ]; then dir=/usr/local/bin; else dir="$HOME/.local/bin"; fi
fi
mkdir -p "$dir" || fail "$dir couldn't be made."
mv "$tmp/gitberth" "$dir/gitberth" || fail "gitberth couldn't be put in $dir." "Choose another folder: GITBERTH_CLI_DIR=~/bin sh install-cli.sh"
say "Installed: $("$dir/gitberth" version | head -n 1), in $dir."
case ":$PATH:" in
    *":$dir:"*) ;;
    *) say "$dir isn't on your PATH yet: add it (export PATH=\"$dir:\$PATH\" in your shell's profile), or run $dir/gitberth." ;;
esac
say "Next: gitberth login (with a token from Gitberth's Settings › AI agents and API)."
