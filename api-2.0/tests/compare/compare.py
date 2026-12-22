"""One command to compare the first API (api/) with API 2.0 (api-2.0/), side by side.

    python compare.py                      (Windows: ai\\.venv\\Scripts\\python api-2.0\\tests\\compare\\compare.py)

What it does (nothing in your real database or code is changed):
 1. copies your database twice (pc_compare_a, pc_compare_b) from preconicai
 2. builds both APIs and starts them on :5090 (first API) and :5091 (API 2.0), each on its own copy
 3. runs suite.py: every route, the same calls in the same order to both, answers compared
 4. runs dbdiff.py: what both wrote to their copies must be the same
 5. stops both APIs and drops the two copies (--keep to keep them)

Asks for the postgres password (or set PGPASSWORD) and the PreconicAI sign-in used by the suite
(an administrator of the company that owns project EST-24031; or set COMPARE_EMAIL / COMPARE_PASSWORD).
Needs: dotnet 10 SDK, PostgreSQL client tools (psql, pg_dump, pg_restore) and httpx (in ai/.venv).
"""
import argparse
import getpass
import os
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import httpx

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]                       # the PreconicAI folder
FIRST = ROOT / "api" / "src" / "Preconic.Api"
SECOND = ROOT / "api-2.0" / "src" / "Preconic.Api2"
EXE = ".exe" if os.name == "nt" else ""


def tool(name: str, pg_bin: str | None) -> str:
    if pg_bin:
        return str(Path(pg_bin) / (name + EXE))
    found = shutil.which(name)
    if found:
        return found
    if os.name == "nt":   # the usual Windows install places
        for v in ("17", "16", "15"):
            p = Path(rf"C:\Program Files\PostgreSQL\{v}\bin\{name}.exe")
            if p.exists():
                return str(p)
    sys.exit(f"{name} not found: add PostgreSQL's bin folder to PATH or pass --pg-bin")


def run(cmd, env=None, quiet=False, check=True):
    r = subprocess.run(cmd, env=env, capture_output=True, text=True)
    if check and r.returncode != 0:
        print(r.stdout[-2000:], r.stderr[-2000:])
        sys.exit(f"failed: {' '.join(map(str, cmd[:3]))} ...")
    if not quiet and r.stdout.strip():
        print(r.stdout.strip()[-1500:])
    return r


def copy_db(a, env, src, dst, work: Path):
    psql, pg_dump, pg_restore = (tool(n, a.pg_bin) for n in ("psql", "pg_dump", "pg_restore"))
    base = ["-h", a.db_host, "-p", str(a.db_port), "-U", a.db_user]
    run([psql, *base, "-d", "postgres", "-qc", f'DROP DATABASE IF EXISTS "{dst}" WITH (FORCE)'], env, quiet=True)
    r = run([psql, *base, "-d", "postgres", "-qc", f'CREATE DATABASE "{dst}" TEMPLATE "{src}"'], env, quiet=True, check=False)
    if r.returncode == 0:
        return
    # the source is in use (your API or AI service is running): copy with dump + restore instead
    dump = work / f"{src}.dump"
    if not dump.exists():
        print(f"   {src} is in use, copying with pg_dump (a minute) ...")
        run([pg_dump, *base, "-d", src, "-Fc", "-f", str(dump)], env, quiet=True)
    run([psql, *base, "-d", "postgres", "-qc", f'CREATE DATABASE "{dst}"'], env, quiet=True)
    run([pg_restore, *base, "-d", dst, "--no-owner", str(dump)], env, quiet=True, check=False)


def start(project: Path, dll: str, port: int, db: str, a, env, work: Path) -> subprocess.Popen:
    # a content root of its own (no private settings file there), so the connection string below is used
    root = work / f"root-{port}"
    root.mkdir(parents=True, exist_ok=True)
    for f in ("appsettings.json", "appsettings.Development.json"):
        if (project / f).exists():
            shutil.copy(project / f, root / f)
    e = dict(env)
    e.update({
        "ASPNETCORE_ENVIRONMENT": "Development",
        "ASPNETCORE_URLS": f"http://localhost:{port}",
        "ConnectionStrings__PreconicAi": f"Host={a.db_host};Port={a.db_port};Database={db};Username={a.db_user};"
                                         f"Password={env['PGPASSWORD']};Search Path=preconicai,public",
        "Storage__Root": str(work / f"data-{port}"),
        "Web__Dist": str(work / "no-web"),
        "Ai__Enabled": "false",
        "DOTNET_NOLOGO": "1",
    })
    exe = project / "bin" / "Debug" / "net10.0" / dll
    log = open(work / f"api-{port}.log", "w")
    p = subprocess.Popen(["dotnet", str(exe), "--contentRoot", str(root)], cwd=root, env=e, stdout=log, stderr=subprocess.STDOUT)
    for _ in range(120):
        try:
            if httpx.get(f"http://localhost:{port}/api/health", timeout=2).status_code == 200:
                return p
        except httpx.HTTPError:
            pass
        if p.poll() is not None:
            break
        time.sleep(0.5)
    sys.exit(f"the API on :{port} did not start, see {work / f'api-{port}.log'}")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--source-db", default="preconicai")
    ap.add_argument("--db-host", default="localhost")
    ap.add_argument("--db-port", type=int, default=5432)
    ap.add_argument("--db-user", default="postgres")
    ap.add_argument("--pg-bin", help="folder with psql / pg_dump / pg_restore")
    ap.add_argument("--keep", action="store_true", help="keep the two database copies afterwards")
    ap.add_argument("--no-build", action="store_true")
    a = ap.parse_args()

    env = dict(os.environ)
    if not env.get("PGPASSWORD"):
        env["PGPASSWORD"] = getpass.getpass(f"postgres password for {a.db_user}@{a.db_host}: ")
    if not env.get("COMPARE_PASSWORD"):
        env["COMPARE_EMAIL"] = input("PreconicAI sign-in email [k.raman@northshore.example]: ").strip() or "k.raman@northshore.example"
        env["COMPARE_PASSWORD"] = getpass.getpass("PreconicAI password: ")

    work = Path(tempfile.mkdtemp(prefix="preconic-compare-"))
    print(f"1. copying {a.source_db} -> pc_compare_a, pc_compare_b")
    copy_db(a, env, a.source_db, "pc_compare_a", work)
    copy_db(a, env, a.source_db, "pc_compare_b", work)

    if not a.no_build:
        print("2. building both APIs")
        for proj in (FIRST / "Preconic.Api.csproj", SECOND / "Preconic.Api2.csproj"):
            run(["dotnet", "build", str(proj), "-c", "Debug", "-nologo", "-v", "q"], env, quiet=True)
    print("   starting the first API on :5090 and API 2.0 on :5091")
    procs = [start(FIRST, "Preconic.Api.dll", 5090, "pc_compare_a", a, env, work),
             start(SECOND, "Preconic.Api2.dll", 5091, "pc_compare_b", a, env, work)]
    code = 1
    try:
        print("3. calling every route on both")
        r1 = subprocess.run([sys.executable, str(HERE / "suite.py"), "http://localhost:5090", "http://localhost:5091"],
                            env=env, capture_output=True, text=True)
        (work / "suite.txt").write_text(r1.stdout + r1.stderr, encoding="utf-8")
        tail = r1.stdout[r1.stdout.find("calls:") - 6:] if "calls:" in r1.stdout else r1.stdout[-3000:] + r1.stderr[-3000:]
        print(tail)
        print("4. comparing what both wrote to their database copies")
        dump_env = dict(env, PATH=str(Path(tool("pg_dump", a.pg_bin)).parent) + os.pathsep + env.get("PATH", ""))
        r2 = subprocess.run([sys.executable, str(HERE / "dbdiff.py"), "pc_compare_a", "pc_compare_b",
                             "--host", a.db_host, "--user", a.db_user], env=dump_env, capture_output=True, text=True)
        print(r2.stdout + r2.stderr)
        code = r1.returncode or r2.returncode
        print(f"full log: {work / 'suite.txt'}")
    finally:
        for p in procs:
            p.terminate()
        for p in procs:
            try:
                p.wait(10)
            except subprocess.TimeoutExpired:
                p.kill()
        if not a.keep:
            psql = tool("psql", a.pg_bin)
            for db in ("pc_compare_a", "pc_compare_b"):
                run([psql, "-h", a.db_host, "-p", str(a.db_port), "-U", a.db_user, "-d", "postgres", "-qc",
                     f'DROP DATABASE IF EXISTS "{db}" WITH (FORCE)'], env, quiet=True, check=False)
    print("RESULT:", "the two APIs answered and wrote the same" if code == 0 else "differences found (see above)")
    return code


if __name__ == "__main__":
    sys.exit(main())
