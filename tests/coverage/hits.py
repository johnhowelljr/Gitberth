#!/usr/bin/env python3
"""The coverage build's counts, one file per Gitberth lifetime, added up for its report (tests/coverage/report.sh).

  hits.py sum HITS_DIR NAME OUT [--lifetimes FILE]

Each start of the coverage build has a folder of its own under HITS_DIR (tests/coverage/entry.sh), and coverlet writes
the counts there as Gitberth stops, in a file named NAME (Gitberth_<id>, the build's own: hits-path.txt names it). Every
lifetime's NAME is added up into OUT. A folder without it is a lifetime that never stopped cleanly (killed before it
could write them), and one whose counts don't fit is another build's: both are said, and skipped. One line per lifetime
goes to stdout (and to --lifetimes FILE). Exit 0 with counts written, 1 when no lifetime left any.

A counts file is coverlet's: a little-endian int32 N, then N int32 counts. Standard library only.
"""
import array
import os
import sys

MAX = 2**31 - 1


def read(path):
    with open(path, "rb") as f:
        data = f.read()
    if len(data) < 4:
        raise ValueError(f"{len(data)} bytes")
    n = int.from_bytes(data[:4], "little", signed=True)
    if n < 0 or len(data) != 4 + 4 * n:
        raise ValueError(f"{len(data)} bytes for {n} counts")
    counts = array.array("i")
    counts.frombytes(data[4:])
    if sys.byteorder != "little":
        counts.byteswap()
    return counts


def write(path, counts):
    out = array.array("i", counts)
    if sys.byteorder != "little":
        out.byteswap()
    tmp = path + ".new"
    with open(tmp, "wb") as f:
        f.write(len(out).to_bytes(4, "little", signed=True))
        f.write(out.tobytes())
    os.replace(tmp, path)


def add(total, counts):
    """coverlet's own sums: a count past int32 is int32's largest (and a negative one, which it wrapped to, too)."""
    for i, v in enumerate(counts):
        if v:
            t = total[i] + (MAX if v < 0 else v)
            total[i] = MAX if t > MAX else t


def summed(root, name):
    """(total counts or None, [(lifetime, what it left)])."""
    total, said = None, []
    folders = sorted(d for d in os.listdir(root) if os.path.isdir(os.path.join(root, d))) if os.path.isdir(root) else []
    for d in folders:
        path = os.path.join(root, d, name)
        if not os.path.isfile(path):
            other = sorted(os.listdir(os.path.join(root, d)))
            said.append((d, "no counts: it didn't stop cleanly" + (f" (it holds {', '.join(other)})" if other else "")))
            continue
        try:
            counts = read(path)
        except (OSError, ValueError) as e:
            said.append((d, f"counts it couldn't read ({e}): skipped"))
            continue
        if total is None:
            total = array.array("i", bytes(4 * len(counts)))
        if len(counts) != len(total):
            said.append((d, f"{len(counts)} counts, not {len(total)}: another build's, skipped"))
            continue
        add(total, counts)
        said.append((d, f"{sum(1 for v in counts if v)} of {len(counts)} points reached"))
    return total, said


def main(argv):
    lifetimes_file = None
    if "--lifetimes" in argv:
        i = argv.index("--lifetimes")
        if i + 1 >= len(argv):
            print("--lifetimes takes a file", file=sys.stderr)
            return 2
        lifetimes_file = argv[i + 1]
        argv = argv[:i] + argv[i + 2:]
    if len(argv) != 4 or argv[0] != "sum":
        print(__doc__.strip(), file=sys.stderr)
        return 2
    root, name, out = argv[1:]
    total, said = summed(root, name)
    lines = [f"lifetime {d}: {what}" for d, what in said] or [f"no lifetimes in {root}"]
    kept = sum(1 for _, what in said if what.endswith("points reached"))
    lines.append(f"{len(said)} lifetime(s), {kept} with counts")
    print("\n".join(lines))
    if lifetimes_file:
        with open(lifetimes_file, "w", encoding="utf-8") as f:
            f.write("\n".join(lines) + "\n")
    if total is None or kept == 0:
        return 1
    write(out, total)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
