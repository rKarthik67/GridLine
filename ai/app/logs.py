"""
Console logging for the ai service, in the same spirit as the API's RequestLog and the web app's
api/debug.ts: one line per request (method, path, status, time, user), one line per tool call the
assistant makes (tool, arguments, status, time, size), and a summary per answer.

Level: LOG_LEVEL env var (default INFO). DEBUG also prints each tool result (trimmed).
Secrets in tool arguments are masked; message text is shortened to 200 characters.
"""
from __future__ import annotations

import json
import logging
import os
import re

_SECRET = re.compile(r"pass(word)?|token|secret|key$", re.IGNORECASE)


def get_logger(name: str = "preconic_ai") -> logging.Logger:
    log = logging.getLogger(name)
    root = logging.getLogger("preconic_ai")
    if not root.handlers:
        h = logging.StreamHandler()
        h.setFormatter(logging.Formatter("%(asctime)s %(levelname)-5s %(name)s · %(message)s", "%H:%M:%S"))
        root.addHandler(h)
        root.setLevel(os.environ.get("LOG_LEVEL", "INFO").upper())
        root.propagate = False
    return log


def mask(value, depth: int = 0):
    if depth > 6 or value is None:
        return value
    if isinstance(value, dict):
        return {k: ("•••" if _SECRET.search(str(k)) else mask(v, depth + 1)) for k, v in value.items()}
    if isinstance(value, list):
        return [mask(v, depth + 1) for v in value]
    return value


def short(value, limit: int = 200) -> str:
    text = value if isinstance(value, str) else json.dumps(value, default=str)
    text = " ".join(text.split())
    return text if len(text) <= limit else text[: limit - 1] + "…"
