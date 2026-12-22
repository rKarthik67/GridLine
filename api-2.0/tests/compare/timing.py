"""Rough speed comparison: the same read requests, many times, against both APIs.

    python timing.py [http://localhost:5080] [http://localhost:5081] [rounds]
"""
import statistics
import sys
import time

import httpx

A = sys.argv[1] if len(sys.argv) > 1 else "http://localhost:5080"
B = sys.argv[2] if len(sys.argv) > 2 else "http://localhost:5081"
ROUNDS = int(sys.argv[3]) if len(sys.argv) > 3 else 30
PATHS = ["/projects", "/versions/2/bid-board", "/trades/21/scope", "/versions/2/price-roll-up",
         "/projects/1/crew", "/lookups", "/admin/template-library"]


def login(base):
    r = httpx.post(base + "/api/auth/login", json={"email": "sam.patel@northshore.example", "password": "Demo@123"})
    r.raise_for_status()
    return httpx.Client(base_url=base + "/api", headers={"Authorization": "Bearer " + r.json()["accessToken"]}, timeout=60)


ca, cb = login(A), login(B)
print(f"{'request':32} {'first API':>12} {'API 2.0':>12}   (median of {ROUNDS}, ms)")
for p in PATHS:
    ta, tb = [], []
    for _ in range(3):   # warm up
        ca.get(p), cb.get(p)
    for _ in range(ROUNDS):   # alternate so both see the same load
        t = time.perf_counter(); ca.get(p); ta.append((time.perf_counter() - t) * 1000)
        t = time.perf_counter(); cb.get(p); tb.append((time.perf_counter() - t) * 1000)
    print(f"{p:32} {statistics.median(ta):12.1f} {statistics.median(tb):12.1f}")
