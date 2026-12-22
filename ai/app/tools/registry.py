"""
Dict-keyed tool dispatch table (not an if/elif chain). Each handler is an async
function `(args: dict, ctx: ToolContext) -> dict`.

- Per-session result cache: in-process dict keyed by
  `(session_id, tool_name, json.dumps(args, sort_keys=True))` -> `(timestamp, result)`,
  30s TTL (plan §9.3). Fine as an in-memory dict for phase 1 -- no Redis needed.
- Every tool result is trimmed to ~6000 chars before being handed to the LLM: lists
  nested under any key get truncated with "and N more" appended (generic helper, not
  hardcoded per-tool).
- Every call's name/args/status/duration/result_chars/error is appended to
  `ctx.call_log`, which the orchestrator later persists into `ai.tool_call`.
"""
from __future__ import annotations

import functools
import json
import time
from dataclasses import dataclass, field
from typing import Any, Awaitable, Callable

from app.rag.retrieve import retrieve
from app.tools.api_client import ApiClient
from app.tools.definitions import TOOL_HTTP_ROUTES
from app.logs import get_logger, mask, short

log = get_logger("preconic_ai.tools")

CACHE_TTL_SECONDS = 30
MAX_RESULT_CHARS = 6000

_cache: dict[tuple, tuple[float, dict]] = {}


@dataclass
class ToolContext:
    session_id: str
    api_client: ApiClient
    pool: Any  # asyncpg pool, for search_knowledge
    embed_fn: Callable[[str], Awaitable[list[float]]]
    company_id: int
    project_id: int | None
    page: str | None = None
    trade_id: int | None = None
    # ids of the project/version/trade open in the app, used for any id the model leaves out
    defaults: dict[str, int] = field(default_factory=dict)
    call_log: list[dict] = field(default_factory=list)


def _cache_key(session_id: str, name: str, args: dict) -> tuple:
    return (session_id, name, json.dumps(args, sort_keys=True))


def trim_result(data: Any, max_chars: int = MAX_RESULT_CHARS) -> Any:
    """Trim a tool result to roughly `max_chars` when serialized. If truncating a
    list under some key would help, truncate it and append a sentinel string
    "and N more" as the list's last element, then re-check size."""
    if not isinstance(data, (dict, list)):
        return data

    def _size(obj) -> int:
        return len(json.dumps(obj, default=str))

    if _size(data) <= max_chars:
        return data

    def _trim_node(node):
        if isinstance(node, dict):
            return {k: _trim_node(v) for k, v in node.items()}
        if isinstance(node, list):
            trimmed = [_trim_node(v) for v in node]
            return trimmed
        return node

    trimmed = _trim_node(data)

    # If still too big, progressively shorten the longest lists found anywhere in the
    # structure until it fits (or we run out of lists to shrink).
    def _find_lists(node, path=()):
        found = []
        if isinstance(node, dict):
            for k, v in node.items():
                found.extend(_find_lists(v, path + (k,)))
        elif isinstance(node, list):
            found.append(path)
            for i, v in enumerate(node):
                found.extend(_find_lists(v, path + (i,)))
        return found

    def _get(node, path):
        for p in path:
            node = node[p]
        return node

    def _set(node, path, value):
        for p in path[:-1]:
            node = node[p]
        node[path[-1]] = value

    # Halve EVERY list over a small threshold on each pass (not just the single
    # largest) -- with many sibling lists of similar size (e.g. 50 trades each with
    # a "bids" list), shrinking one at a time would take hundreds of passes to
    # converge. Halving all of them together converges in ~log2(longest list) passes
    # regardless of how many lists there are.
    guard = 0
    while _size(trimmed) > max_chars and guard < 20:
        guard += 1
        # Deepest paths first: a nested list must be read/shrunk before its parent
        # container (if the parent is itself a list) gets shrunk, otherwise the
        # parent's shrink would invalidate index-based paths into its later children
        # within this same pass.
        list_paths = sorted(_find_lists(trimmed), key=len, reverse=True)
        shrank = False
        for path in list_paths:
            lst = _get(trimmed, path)
            if len(lst) <= 1:
                continue
            total = len(lst)
            keep = max(1, len(lst) // 2)
            new_list = lst[:keep]
            remaining = total - keep
            if remaining > 0:
                new_list.append(f"...and {remaining} more")
            _set(trimmed, path, new_list)
            shrank = True
        if not shrank:
            break

    return trimmed


_ID_HINT = {
    "projectId": "No project is open in the app. Ask the user which project they mean, or call find_projects to look it up.",
    "versionId": "No project version is open in the app. Call get_project_summary (or find_projects) to find the version first.",
    "tradeId": "No trade is selected in the app. Call get_bid_board to find the trade's id first.",
}


def _missing_id(path_template: str, args: dict) -> dict | None:
    """If the path needs an id the model didn't give and no default exists, say which and how to get it."""
    for key, hint in _ID_HINT.items():
        if "{" + key + "}" in path_template and args.get(key) in (None, ""):
            return {"error": "missing_id", "message": hint}
    return None


def with_defaults(args: dict, ctx: ToolContext) -> dict:
    """Fill projectId/versionId/tradeId from the page the user has open, when the model left them out."""
    merged = dict(args or {})
    for key, value in ctx.defaults.items():
        if merged.get(key) in (None, ""):
            merged[key] = value
    return merged


async def _dispatch_http(name: str, args: dict, ctx: ToolContext) -> dict:
    route = TOOL_HTTP_ROUTES[name]
    missing = _missing_id(route["path"], args)
    if missing:
        return missing
    path = route["path"].format(**args)
    params = {api_name: args[arg] for arg, api_name in route["query"].items() if args.get(arg) not in (None, "")}
    return await ctx.api_client.get(path, params=params or None)


async def _handle_get_precon(args: dict, ctx: ToolContext) -> dict:
    missing = _missing_id("{versionId}", args)
    if missing:
        return missing
    version_id = args["versionId"]
    team = await ctx.api_client.get(f"/versions/{version_id}/precon-team")
    tasks = await ctx.api_client.get(f"/versions/{version_id}/precon-tasks")
    return {"team": team, "tasks": tasks}


async def _handle_search_knowledge(args: dict, ctx: ToolContext) -> dict:
    query = args["query"]
    scope = args.get("scope", "both")
    chunks = await retrieve(
        ctx.pool, ctx.embed_fn, query,
        company_id=ctx.company_id, project_id=ctx.project_id,
        page=ctx.page, trade_id=ctx.trade_id, k=12,
    )
    if scope in ("product", "company"):
        chunks = [c for c in chunks if c.corpus == scope]
    return {
        "results": [
            {
                "source": c.source_key,
                "title": c.title,
                "url": c.url,
                "corpus": c.corpus,
                "content": c.content,
            }
            for c in chunks
        ]
    }


_HANDLERS: dict[str, Callable[[dict, ToolContext], Awaitable[dict]]] = {
    "get_precon": _handle_get_precon,
    "search_knowledge": _handle_search_knowledge,
}

for _name in TOOL_HTTP_ROUTES:
    # Bind the tool name: handlers are called as handler(args, ctx), but the generic HTTP
    # dispatcher also needs to know which route to use. (Registering _dispatch_http directly
    # made every HTTP tool fail with "missing 1 required positional argument: 'ctx'".)
    _HANDLERS.setdefault(_name, functools.partial(_dispatch_http, _name))


async def dispatch(name: str, args: dict, ctx: ToolContext) -> dict:
    handler = _HANDLERS.get(name)
    if name != "find_projects" and name != "search_knowledge":
        args = with_defaults(args, ctx)
    if handler is None:
        result = {"error": "unknown_tool", "message": f"Unknown tool '{name}'."}
        ctx.call_log.append(
            {"tool": name, "args": args, "status": None, "duration_ms": 0, "result_chars": 0, "error": "unknown_tool"}
        )
        return result

    key = _cache_key(ctx.session_id, name, args)
    now = time.monotonic()
    cached = _cache.get(key)
    if cached and (now - cached[0]) < CACHE_TTL_SECONDS:
        log.info("tool %s %s → cached", name, short(mask(args)))
        return cached[1]

    start = time.monotonic()
    error = None
    try:
        raw_result = await handler(args, ctx)
    except Exception as exc:  # noqa: BLE001
        raw_result = {"error": "exception", "message": str(exc)}
        error = str(exc)
    duration_ms = int((time.monotonic() - start) * 1000)

    result = trim_result(raw_result)
    result_chars = len(json.dumps(result, default=str))

    status = None
    if isinstance(raw_result, dict) and raw_result.get("error") == "no_access":
        status = 403
        error = error or "no_access"
    elif isinstance(raw_result, dict) and "error" in raw_result:
        error = error or raw_result.get("error")

    level = 30 if error else 20
    log.log(level, "tool %s %s → %s in %d ms · %d chars%s", name, short(mask(args)), status or ("error" if error else "ok"),
            duration_ms, result_chars, f" · {short(error, 160)}" if error else "")
    log.debug("tool %s result: %s", name, short(result, 1500))
    ctx.call_log.append(
        {
            "tool": name,
            "args": args,
            "status": status,
            "duration_ms": duration_ms,
            "result_chars": result_chars,
            "error": error,
        }
    )

    # Never cache errors -- a transient no_access/timeout shouldn't stick around for
    # the rest of the session.
    if error is None:
        _cache[key] = (now, result)

    return result
