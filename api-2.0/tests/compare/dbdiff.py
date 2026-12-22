"""After suite.py: compare what the two APIs wrote to their databases.

    python dbdiff.py pc_old pc_new  [--host localhost --user postgres]

Dumps the data of both databases (schemas preconicai and ai) with pg_dump, masks values that are
different on every run (timestamps, guids, password salts, token hashes, timings, random colours),
and prints the rows that are left different. Needs pg_dump on the PATH and PGPASSWORD set.
"""
import argparse
import re
import subprocess
import sys

MASKS = [
    (re.compile(r"'\d{4}-\d{2}-\d{2} [0-9:.]+(\+00)?'"), "'<ts>'"),
    (re.compile(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"), "<guid>"),
    (re.compile(r"'pbkdf2[^']*'"), "'<password>'"),
    (re.compile(r"'\\x[0-9a-f]+'"), "'<hash>'"),
    (re.compile(r'"ms": \d+'), '"ms": <n>'),
    (re.compile(r"'#[0-9a-fA-F]{6}'"), "'<colour>'"),
    # timing columns: calc runs, export runs, AI tool calls
    (re.compile(r"^(INSERT INTO preconicai\.calcrun .*'<ts>', )\d+\);"), r"\1<ms>);"),
    (re.compile(r"^(INSERT INTO preconicai\.exportrun .*, \d+, )\d+(, \d+, '<ts>'\);)"), r"\1<ms>\2"),
    (re.compile(r"^(INSERT INTO ai\.tool_call .*, NULL, )\d+(, \d+, NULL, '<ts>'\);)"), r"\1<ms>\2"),
]


def rows(db: str, host: str, user: str) -> list[str]:
    out = subprocess.run(
        ["pg_dump", "-h", host, "-U", user, "-d", db, "--data-only", "--inserts", "--rows-per-insert=1",
         "-n", "preconicai", "-n", "ai"],
        check=True, capture_output=True, text=True).stdout
    result = []
    for line in out.splitlines():
        if not line.startswith("INSERT"):
            continue
        for rx, rep in MASKS:
            line = rx.sub(rep, line)
        result.append(line)
    return sorted(result)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("a")
    ap.add_argument("b")
    ap.add_argument("--host", default="localhost")
    ap.add_argument("--user", default="postgres")
    args = ap.parse_args()
    ra, rb = rows(args.a, args.host, args.user), rows(args.b, args.host, args.user)
    only_a = sorted(set(ra) - set(rb))
    only_b = sorted(set(rb) - set(ra))
    print(f"{args.a}: {len(ra)} rows   {args.b}: {len(rb)} rows")
    for r in only_a[:20]:
        print("  only in", args.a, ":", r[:200])
    for r in only_b[:20]:
        print("  only in", args.b, ":", r[:200])
    if not only_a and not only_b:
        print("identical data (after masking timestamps, salts, tokens and timings)")
        return 0
    print(f"{len(only_a)} + {len(only_b)} rows differ")
    return 1


if __name__ == "__main__":
    sys.exit(main())
