"""
Thin async httpx wrapper for calling the .NET API as the signed-in user (their own
bearer token). Only GET is allowed in phases 1-2; an allow-list of URL patterns is
enforced here too (defense in depth, even though the tool definitions themselves are
also fixed) -- anything not matching a known pattern is rejected before it leaves this
module.

401/403/404 responses are returned as a structured `{"error": "no_access", "message": ...}`
dict, never raised/retried -- the caller (tools/registry.py dispatch) must hand that
message straight back to the model as the tool result.
"""
from __future__ import annotations

import re

import httpx

# Allow-listed GET path patterns (regex, matched against the path only, no query string).
# Mirrors the phase-1 tool set in tools/definitions.py -- keep these two files in sync.
ALLOWED_GET_PATTERNS = [
    re.compile(r"^/projects$"),
    re.compile(r"^/ai/projects/\d+/summary$"),
    re.compile(r"^/versions/\d+/price-roll-up$"),
    re.compile(r"^/versions/\d+/bid-board$"),
    re.compile(r"^/ai/trades/\d+/summary$"),
    re.compile(r"^/trades/\d+/scope$"),
    re.compile(r"^/versions/\d+/alternates$"),
    re.compile(r"^/versions/\d+/allowances$"),
    re.compile(r"^/versions/\d+/unit-prices$"),
    re.compile(r"^/projects/\d+/crew$"),
    re.compile(r"^/versions/\d+/precon-team$"),
    re.compile(r"^/versions/\d+/precon-tasks$"),
    re.compile(r"^/versions/\d+/costs$"),
    re.compile(r"^/projects/\d+/activity$"),
]


class ApiError(Exception):
    def __init__(self, message: str, status_code: int | None = None):
        super().__init__(message)
        self.message = message
        self.status_code = status_code


def _path_allowed(path: str) -> bool:
    return any(p.match(path) for p in ALLOWED_GET_PATTERNS)


class ApiClient:
    def __init__(self, base_url: str, token: str, timeout: float = 20.0):
        self.base_url = base_url.rstrip("/")
        self.token = token
        self.timeout = timeout

    async def get(self, path: str, params: dict | None = None) -> dict:
        if not path.startswith("/"):
            path = "/" + path
        if not _path_allowed(path):
            return {"error": "not_allowed", "message": f"Path '{path}' is not in the tool allow-list."}

        url = self.base_url + path
        headers = {"Authorization": f"Bearer {self.token}"}

        try:
            async with httpx.AsyncClient(timeout=self.timeout) as client:
                resp = await client.get(url, params=params, headers=headers)
        except httpx.TimeoutException:
            return {"error": "timeout", "message": f"Request to {path} timed out after {self.timeout}s."}
        except httpx.HTTPError as exc:
            return {"error": "network_error", "message": str(exc)}

        if resp.status_code in (401, 403, 404):
            return {
                "error": "no_access",
                "message": "You don't have access to that, or it doesn't exist.",
            }
        if resp.status_code >= 400:
            return {"error": "api_error", "message": f"API returned {resp.status_code}: {resp.text[:500]}"}

        try:
            return resp.json()
        except ValueError:
            return {"error": "bad_response", "message": "API response was not valid JSON."}
