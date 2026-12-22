"""
Verifies the `X-Preconic-User` header sent by the .NET API on every proxied request.

Header format (the exact contract shared with the .NET side -- must match byte for byte):

    X-Preconic-User: {payload}.{signature}

  - `payload`    = base64url(json.dumps(payload_dict), no padding)
  - `signature`  = base64url(HMAC_SHA256(payload_json_bytes, shared_secret_utf8), no padding)
  - both segments use URL-safe base64 **without** `=` padding (RFC 4648 §5, trailing `=`
    stripped), exactly like the two non-header segments of a JWT (this is "a JWT without
    the header segment": `payload.signature`, nothing else).
  - `payload_json_bytes` is the exact UTF-8 bytes of the JSON that was base64url-encoded
    into `payload` -- the signature is computed over the encoded JSON text, not over the
    decoded dict (so whitespace/key-order in the JSON the .NET side sends is irrelevant,
    as long as it signs the same bytes it put in the payload segment).

Payload JSON shape:

    {
      "userId": <int>,
      "companyId": <int>,
      "capabilities": [<string>, ...],
      "exp": <int unix seconds>,
      "name": <string, optional>,          -- display name, used in the system prompt
      "companyName": <string, optional>    -- company display name, used in the system prompt
    }

`project_id` is NOT part of the header -- it travels in the request body's `context`
object instead, since it changes per question/page and the .NET proxy does not need to
sign it (the .NET API already checked the user's access to that project before forwarding).

Verification:
  1. Split on the single "." -- reject if not exactly two segments.
  2. Recompute the HMAC-SHA256 of the payload segment's raw bytes (the undecoded base64url
     text, encoded as ASCII) using `AI_SHARED_SECRET`, compare to the decoded signature
     with `hmac.compare_digest` (constant-time).
  3. Decode and JSON-parse the payload; reject if `exp` is missing or <= current unix time.
  4. Return a `UserContext`.

Any failure (malformed header, bad signature, expired) raises `AuthError`, which the
caller (main.py) turns into an HTTP 401.
"""
from __future__ import annotations

import base64
import hashlib
import hmac
import json
import time
from dataclasses import dataclass, field


class AuthError(Exception):
    """Raised when the X-Preconic-User header is missing, malformed, unsigned, or expired."""


@dataclass
class UserContext:
    user_id: int
    company_id: int
    capabilities: list[str] = field(default_factory=list)
    project_id: int | None = None  # filled in by the caller from the request body's context, not the header
    name: str | None = None          # display name, e.g. "Karthik Raman" (optional in the header)
    company_name: str | None = None  # e.g. "Northshore Builders" (optional in the header)

    def has_capability(self, capability: str) -> bool:
        return "*" in self.capabilities or capability in self.capabilities


def _b64url_encode(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")


def _b64url_decode(text: str) -> bytes:
    padding = "=" * (-len(text) % 4)
    return base64.urlsafe_b64decode(text + padding)


def sign_header(payload: dict, secret: str) -> str:
    """Build an `X-Preconic-User` header value. Used by tests and anything that needs
    to simulate the .NET side locally."""
    payload_json = json.dumps(payload, separators=(",", ":")).encode("utf-8")
    payload_b64 = _b64url_encode(payload_json)
    sig = hmac.new(secret.encode("utf-8"), payload_b64.encode("ascii"), hashlib.sha256).digest()
    sig_b64 = _b64url_encode(sig)
    return f"{payload_b64}.{sig_b64}"


def verify_header(header_value: str, secret: str) -> UserContext:
    if not header_value or "." not in header_value:
        raise AuthError("missing or malformed X-Preconic-User header")

    parts = header_value.split(".")
    if len(parts) != 2:
        raise AuthError("malformed X-Preconic-User header: expected payload.signature")
    payload_b64, sig_b64 = parts

    expected_sig = hmac.new(secret.encode("utf-8"), payload_b64.encode("ascii"), hashlib.sha256).digest()
    try:
        given_sig = _b64url_decode(sig_b64)
    except Exception as exc:  # noqa: BLE001
        raise AuthError("malformed signature encoding") from exc

    if not hmac.compare_digest(expected_sig, given_sig):
        raise AuthError("signature verification failed")

    try:
        payload = json.loads(_b64url_decode(payload_b64))
    except Exception as exc:  # noqa: BLE001
        raise AuthError("malformed payload encoding") from exc

    exp = payload.get("exp")
    if exp is None or int(exp) <= int(time.time()):
        raise AuthError("token expired")

    try:
        user_id = int(payload["userId"])
        company_id = int(payload["companyId"])
    except (KeyError, TypeError, ValueError) as exc:
        raise AuthError("payload missing userId/companyId") from exc

    capabilities = payload.get("capabilities") or []
    if not isinstance(capabilities, list):
        raise AuthError("capabilities must be a list")

    name = payload.get("name")
    company_name = payload.get("companyName")
    return UserContext(
        user_id=user_id, company_id=company_id, capabilities=[str(c) for c in capabilities],
        name=str(name) if name else None, company_name=str(company_name) if company_name else None,
    )
