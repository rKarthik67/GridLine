"""Side-by-side comparison of two PreconicAI API servers.

Every call is sent to the first API (A) and then to API 2.0 (B), each with its own sign-in.
Status code, content type and the JSON body must match; values that are different on every
run (timestamps, tokens, trace ids, session ids) are masked before comparing.

Each server must run against its own copy of the same database snapshot, so ids line up:
    createdb -T preconicai pc_old ; createdb -T preconicai pc_new
"""
from __future__ import annotations

import io
import json
import re
import sys
import tempfile
import zipfile
from pathlib import Path
from dataclasses import dataclass, field

import httpx

TS = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}")
GUID = re.compile(r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", re.I)
VOLATILE_KEYS = {"time", "traceid", "accesstoken", "refreshtoken", "token", "expiresat", "lastseenat",
                 "sessionid", "backend", "db", "elapsedms", "ms", "durationms", "tabid", "connectionid"}


def mask(v, key: str = ""):
    k = key.lower()
    if k in VOLATILE_KEYS or k.endswith("token"):
        return "<masked>"
    if isinstance(v, dict):
        return {kk: mask(vv, kk) for kk, vv in v.items() if kk != "backend"}   # 2.0 says which backend answered
    if isinstance(v, list):
        return [mask(x) for x in v]
    if isinstance(v, str):
        if TS.match(v):
            return "<ts>"
        if GUID.match(v):
            return "<guid>"
        # trace id at the end of a 500 message, temp tokens inside URLs
        v = re.sub(r"Reference: \S+", "Reference: <trace>", v)
        v = re.sub(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", "<guid>", v, flags=re.I)
        v = re.sub(r"(token=|/portal/|/reset/|/invite/|/bid/)[A-Za-z0-9_\-]{16,}", r"\1<tok>", v)
        v = re.sub(r"localhost:\d+", "localhost:<port>", v)
        # timings inside streamed (SSE) JSON lines
        v = re.sub(r'"(\w*_ms|ms|\w*[Ll]atency\w*|elapsed\w*|duration\w*)": ?[\d.]+', r'"\1": <n>', v)
    return v


def diff(a, b, path="$", out=None, limit=8):
    out = [] if out is None else out
    if len(out) >= limit:
        return out
    if type(a) is not type(b) and not (isinstance(a, (int, float)) and isinstance(b, (int, float))):
        out.append(f"{path}: {short(a)} != {short(b)}")
    elif isinstance(a, dict):
        for k in sorted(set(a) | set(b)):
            if k not in a:
                out.append(f"{path}.{k}: missing in A")
            elif k not in b:
                out.append(f"{path}.{k}: missing in B")
            else:
                diff(a[k], b[k], f"{path}.{k}", out, limit)
    elif isinstance(a, list):
        if len(a) != len(b):
            out.append(f"{path}: {len(a)} items != {len(b)} items")
        for i, (x, y) in enumerate(zip(a, b)):
            diff(x, y, f"{path}[{i}]", out, limit)
    elif isinstance(a, str) and "\n" in a and a != b:
        la, lb = a.splitlines(), b.splitlines()
        i = next((i for i, (x, y) in enumerate(zip(la, lb)) if x != y), min(len(la), len(lb)))
        out.append(f"{path} line {i + 1}: {short(la[i] if i < len(la) else None)} != {short(lb[i] if i < len(lb) else None)}")
    elif a != b:
        out.append(f"{path}: {short(a)} != {short(b)}")
    return out


def short(v, n=90):
    s = json.dumps(v, default=str)
    return s if len(s) < n else s[:n - 3] + "..."


def xlsx_text(data: bytes) -> str:
    """Cell text of a workbook (sheets + shared strings), without the zip timestamps."""
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        parts = [n for n in sorted(z.namelist()) if n.startswith("xl/worksheets/") or n == "xl/sharedStrings.xml"]
        txt = "".join(z.read(n).decode("utf-8", "replace") for n in parts)
    txt = re.sub(r"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z?", "<ts>", txt)
    # "Exported 21 Dec 2026 14:05" in sheet headers: a minute can tick over between the two calls
    txt = re.sub(r"Exported \d{1,2} \w{3} \d{4} \d{2}:\d{2}", "Exported <when>", txt)
    # date-times stored as Excel serial numbers (days since 1900 with a time fraction) differ by milliseconds
    return re.sub(r"<v>[45]\d{4}\.\d{5,}</v>", "<v><datetime></v>", txt)


@dataclass
class Side:
    name: str
    base: str
    token: str | None = None
    vars: dict = field(default_factory=dict)
    client: httpx.Client = field(default_factory=lambda: httpx.Client(timeout=60))


@dataclass
class Result:
    method: str
    path: str
    status_a: int
    status_b: int
    ok: bool
    notes: list
    known: str | None = None


class Dual:
    def __init__(self, a: str, b: str):
        self.a = Side("A", a.rstrip("/") + "/api")
        self.b = Side("B", b.rstrip("/") + "/api")
        self.results: list[Result] = []
        self.routes_hit: set[tuple[str, str]] = set()

    # -------------------------------------------------------------------------------------
    def call(self, method: str, path: str, body=None, *, route: str | None = None, auth: bool = True,
             files=None, data=None, expect: int | None = None, save=None, binary=False, token: str | None = None,
             known: str | None = None, ignore: set | None = None):
        """Send one request to both servers. `path` may hold {name} placeholders filled from
        each side's own saved values (tokens, guids). `save` = {name: fn(json) -> value}."""
        try:
            path.format(**self.a.vars), path.format(**self.b.vars)
        except KeyError as e:
            # an earlier call did not give the value this one needs (e.g. AI turned off): skip it
            print(f"  skip {method:6} {path[:70]:70} (no {e} from an earlier call)")
            return None
        outs = []
        for side in (self.a, self.b):
            p = path.format(**side.vars)
            headers = {"X-Tab-Id": "compare"}
            tok = side.vars.get(token) if token else side.token
            if auth and tok:
                headers["Authorization"] = f"Bearer {tok}"
            kw = {}
            if files is not None:
                kw["files"] = files
                if data:
                    kw["data"] = data
            elif body is not None:
                kw["json"] = fill(body, side.vars)
            r = side.client.request(method, side.base + p, headers=headers, **kw)
            outs.append(r)
        ra, rb = outs
        notes = []
        if ra.status_code != rb.status_code:
            notes.append(f"status {ra.status_code} != {rb.status_code}")
        cta = ra.headers.get("content-type", "").split(";")[0]
        ctb = rb.headers.get("content-type", "").split(";")[0]
        if cta != ctb:
            notes.append(f"content-type {cta!r} != {ctb!r}")
        ja = jb = None
        if (binary and "json" not in cta) or cta.startswith(("application/vnd", "application/pdf", "application/octet")):
            da, db_ = ra.headers.get("content-disposition", ""), rb.headers.get("content-disposition", "")
            if da != db_:
                notes.append(f"content-disposition {da!r} != {db_!r}")
            if "spreadsheetml" in cta and ra.status_code == 200 and rb.status_code == 200:
                if xlsx_text(ra.content) != xlsx_text(rb.content):
                    keep = Path(tempfile.gettempdir()) / "preconic-compare-files"
                    keep.mkdir(exist_ok=True)
                    stem = re.sub(r"\W+", "_", path.strip("/"))[:60]
                    (keep / f"{stem}-A.xlsx").write_bytes(ra.content)
                    (keep / f"{stem}-B.xlsx").write_bytes(rb.content)
                    notes.append(f"workbook cells differ (both saved in {keep})")
            elif cta == "application/pdf" and ra.status_code == 200:
                la, lb = len(ra.content), len(rb.content)
                if abs(la - lb) > max(200, la * 0.02):
                    notes.append(f"pdf size {la} vs {lb}")
            elif ra.content != rb.content and not cta.startswith("application/pdf"):
                notes.append(f"bytes differ ({len(ra.content)} vs {len(rb.content)})")
        else:
            ja, jb = parse(ra), parse(rb)
            d = [x for x in diff(mask(ja), mask(jb)) if not ignore or not any(f".{k}" in x.split(":")[0] for k in ignore)]
            notes += d
        if expect is not None and ra.status_code != expect:
            notes.append(f"A answered {ra.status_code}, test expected {expect}: {ra.text[:160]}")
        if save:
            for side, r in ((self.a, ra), (self.b, rb)):
                j = parse(r)
                for k, fn in save.items():
                    try:
                        side.vars[k] = fn(j)
                    except Exception as e:  # noqa: BLE001
                        if r.status_code >= 400:
                            continue   # an error answer has nothing to save; later calls that need it are skipped
                        notes.append(f"could not save {k} on {side.name}: {e!r} in {short(j, 400)}")
        ok = not notes
        self.results.append(Result(method, route or path, ra.status_code, rb.status_code, ok, notes, known if notes else None))
        self.routes_hit.add((method, route or path))
        mark = "ok " if ok else ("KNOWN" if known else "DIFF")
        print(f"  {mark} {method:6} {path[:70]:70} {ra.status_code}/{rb.status_code}" + ("" if ok else "\n        " + "\n        ".join(notes)))
        return ja

    def login(self, email: str, password: str, var: str | None = None):
        j = self.call("POST", "/auth/login", {"email": email, "password": password}, auth=False,
                      save={var or "_tok": lambda j: j["accessToken"]})
        for s in (self.a, self.b):
            if var is None:
                s.token = s.vars.pop("_tok", None)
        return j

    def summary(self, routes_file: str | None = None) -> int:
        bad = [r for r in self.results if not r.ok and not r.known]
        known = [r for r in self.results if not r.ok and r.known]
        same = len(self.results) - len(bad) - len(known)
        print(f"\n{len(self.results)} calls: {same} identical, {len(known)} known differences, {len(bad)} unexpected differences")
        for r in known:
            print(f"  known  {r.method} {r.path}: {r.known}")
        for r in bad:
            print(f"  DIFF   {r.method} {r.path}: " + "; ".join(r.notes[:3]))
        if routes_file:
            def norm(p):
                p = re.sub(r"\{[^}]*\}", "{}", p.split("?")[0])
                return re.sub(r"/(\d+|[0-9a-f]{8}-[0-9a-f-]{27})(?=/|$)", "/{}", p)
            hit = {(m, norm(p)) for m, p in self.routes_hit}
            routes = [tuple(l.split("\t")[:2]) for l in open(routes_file) if l.strip()]
            missed = [(m, p) for m, p in routes if (m, norm(p)) not in hit]
            print(f"\nroutes covered: {len(routes) - len(missed)} of {len(routes)}")
            for m, p in missed:
                print(f"  not called: {m} {p}")
            good = {(r.method, norm(r.path)) for r in self.results if 200 <= r.status_a < 300}
            never = [(m, p) for m, p in routes if (m, norm(p)) not in good and (m, norm(p)) in hit]
            print(f"routes with at least one successful (2xx) call: {len(routes) - len(missed) - len(never)} of {len(routes)}")
            for m, p in never:
                print(f"  only error answers: {m} {p}")
        return 1 if bad else 0


def find(j, key):
    """Last value of `key` anywhere inside a JSON answer (depth first)."""
    found = []

    def walk(x):
        if isinstance(x, dict):
            for k, v in x.items():
                if k == key:
                    found.append(v)
                walk(v)
        elif isinstance(x, list):
            for v in x:
                walk(v)
    walk(j)
    if not found:
        raise KeyError(key)
    return found[-1]


def fill(v, vars_):
    """Put each side's own saved values into "{name}" strings inside a request body."""
    if isinstance(v, dict):
        return {k: fill(x, vars_) for k, x in v.items()}
    if isinstance(v, list):
        return [fill(x, vars_) for x in v]
    if isinstance(v, str) and re.fullmatch(r"\{\w+\}", v):
        return vars_.get(v[1:-1], v)
    return v


def parse(r: httpx.Response):
    if not r.content:
        return None
    try:
        return r.json()
    except ValueError:
        return r.text


if __name__ == "__main__":
    print("import this module from suite.py", file=sys.stderr)
