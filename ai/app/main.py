"""
FastAPI app factory for preconic-ai.

- POST /chat: SSE (text/event-stream). Reached only via the .NET API's `/api/ai/chat`
  proxy (plan §5/§6) -- this service has no published port and is not reachable from
  the internet.
- GET/PATCH/DELETE /sessions[/{id}], POST /feedback: chat history for the panel's
  history list, via the .NET API's `/api/ai/sessions...` and `/api/ai/feedback`.
- GET /health: checks DB connectivity + embedding model loaded.

No CORS (internal-only service, single caller). No voice/agents routes. `/docs` is left
enabled (harmless for an internal service, useful for manual testing).
"""
from __future__ import annotations

import asyncio
import contextlib
import json
from contextlib import asynccontextmanager

import asyncpg
from fastapi import FastAPI, Header, HTTPException, Request
from fastapi.responses import StreamingResponse

from app.auth import AuthError, verify_header
from app.embedding import get_embedder
from app.history import (
    archive_session, create_session, get_recent_messages, get_session, list_sessions,
    make_title, save_feedback, update_session,
)
from app.project_context import resolve as resolve_project
from app.llm.client import LLMClient, LLMConfigError
from app.orchestrator import chat_stream
from app.settings import get_settings
from app.tools.api_client import ApiClient
from app.db import create_pool
from app.logs import get_logger, short

log = get_logger("preconic_ai.requests")


@asynccontextmanager
async def lifespan(app: FastAPI):
    settings = get_settings()
    app.state.settings = settings
    app.state.pool = await create_pool(settings.database_url, min_size=1, max_size=10)
    try:
        app.state.llm_client = LLMClient(settings)
        app.state.llm_error = None
    except LLMConfigError as exc:
        # Don't crash the whole service if the configured provider is mis-set --
        # /health should report it, and /chat should fail per-request with a clear error.
        app.state.llm_client = None
        app.state.llm_error = str(exc)
    try:
        app.state.embedder = get_embedder()
        app.state.embed_error = None
    except Exception as exc:  # noqa: BLE001
        app.state.embedder = None
        app.state.embed_error = str(exc)
    yield
    await app.state.pool.close()


app = FastAPI(title="preconic-ai", lifespan=lifespan)


@app.middleware("http")
async def request_log(request: Request, call_next):
    """One line per call: method, path, status, time and the signed user (like the API's Preconic.Requests)."""
    import time as _t
    started = _t.monotonic()
    who = "-"
    hdr = request.headers.get("X-Preconic-User")
    if hdr:
        try:
            u = verify_header(hdr, request.app.state.settings.ai_shared_secret)
            who = f"user {u.user_id}" + (f" {u.name}" if u.name else "") + f" · company {u.company_id}"
        except AuthError:
            who = "bad signature"
    try:
        response = await call_next(request)
    except Exception:
        log.exception("%s %s → 500 in %d ms · %s", request.method, request.url.path, (_t.monotonic() - started) * 1000, who)
        raise
    ms = (_t.monotonic() - started) * 1000
    level = 40 if response.status_code >= 500 else 30 if response.status_code >= 400 else 20
    # /chat streams: this line marks the start of the stream; the orchestrator logs the finished answer
    log.log(level, "%s %s%s → %d in %d ms · %s", request.method, request.url.path,
            ("?" + request.url.query) if request.url.query else "", response.status_code, ms, who)
    return response


HEARTBEAT_SECONDS = 10.0


async def _with_heartbeat(events, every: float = HEARTBEAT_SECONDS):
    """Pass the orchestrator's events through, adding a keepalive whenever it has been quiet for
    `every` seconds (the model is thinking, a tool is slow). Without this a long silence trips
    nginx's 60 s read timeout or the browser's idle check, and the chat looks stuck."""
    it = events.__aiter__()
    nxt = asyncio.ensure_future(it.__anext__())
    try:
        while True:
            done, _ = await asyncio.wait({nxt}, timeout=every)
            if not done:
                yield {"type": "keepalive"}
                continue
            try:
                event = nxt.result()
            except StopAsyncIteration:
                return
            yield event
            nxt = asyncio.ensure_future(it.__anext__())
    finally:
        if not nxt.done():
            nxt.cancel()
            with contextlib.suppress(BaseException):
                await nxt
        with contextlib.suppress(Exception):
            await events.aclose()


def _sse_format(event: dict) -> str:
    """Map an orchestrator event dict to raw SSE wire format."""
    if event.get("type") == "keepalive":
        return ": keepalive\n\n"
    payload = {k: v for k, v in event.items() if k != "type"}
    return f"event: {event['type']}\ndata: {json.dumps(payload)}\n\n"


async def _embed_fn_factory(app: FastAPI):
    async def embed_fn(text: str) -> list[float]:
        embedder = app.state.embedder
        if embedder is None:
            raise RuntimeError(f"embedding model not loaded: {app.state.embed_error}")
        return await asyncio.to_thread(embedder.embed_one, text)

    return embed_fn


def _user(request: Request, x_preconic_user: str | None):
    """Verify the signed X-Preconic-User header the .NET API adds; 401 if missing/bad/expired."""
    if not x_preconic_user:
        raise HTTPException(status_code=401, detail="missing X-Preconic-User header")
    try:
        return verify_header(x_preconic_user, request.app.state.settings.ai_shared_secret)
    except AuthError as exc:
        raise HTTPException(status_code=401, detail=str(exc)) from exc


@app.post("/chat")
async def chat(
    request: Request,
    x_preconic_user: str | None = Header(default=None, alias="X-Preconic-User"),
    authorization: str | None = Header(default=None),
):
    settings: object = request.app.state.settings
    user_ctx = _user(request, x_preconic_user)

    if request.app.state.llm_client is None:
        raise HTTPException(status_code=503, detail=f"LLM provider not configured: {request.app.state.llm_error}")

    body = await request.json()
    message = body.get("message")
    if not message or not isinstance(message, str) or not message.strip():
        raise HTTPException(status_code=400, detail="body.message is required")
    if len(message) > 8000:
        raise HTTPException(status_code=400, detail="That question is too long (8,000 characters max).")

    context = body.get("context") or {}
    if not isinstance(context, dict):
        context = {}
    log.info("chat ← %r · session %s · context %s", short(message), body.get("sessionId"), short(context))

    token = (authorization or "").removeprefix("Bearer ").strip()
    api_client = ApiClient(base_url=settings.api_base_url, token=token)

    # Which project is open -- looked up through the API as this user, so only a project
    # they can open is ever put in front of the model.
    project_ctx = await resolve_project(api_client, context)
    user_ctx.project_id = project_ctx.project_id if project_ctx.resolved else None

    # The web client sends its own sessionId on every message (including the first).
    # create_session reuses it only if it's this user's; otherwise a new id is minted and
    # sent back in the `done` event.
    session_id = await create_session(
        request.app.state.pool, user_ctx.company_id, user_ctx.user_id, user_ctx.project_id,
        title=make_title(message), session_id=body.get("sessionId"),
    )

    embed_fn = await _embed_fn_factory(request.app)

    history = await get_recent_messages(request.app.state.pool, session_id, limit=20)
    history_pairs = [{"role": h["role"], "content": h["content"]} for h in history]

    async def event_generator():
        async for event in _with_heartbeat(chat_stream(
            request.app.state.pool,
            request.app.state.llm_client,
            api_client,
            embed_fn,
            user_ctx,
            session_id,
            message,
            context=context,
            history=history_pairs,
            project_ctx=project_ctx,
        )):
            yield _sse_format(event)

    return StreamingResponse(
        event_generator(), media_type="text/event-stream",
        headers={"Cache-Control": "no-cache", "X-Accel-Buffering": "no"},
    )


# ---------------------------------------------------------------------- chat history
# Reached through the .NET API (/api/ai/sessions...), which signs X-Preconic-User.
# Every query is scoped to the signed company + user (app/history.py).

@app.get("/sessions")
async def sessions_list(
    request: Request, projectId: int | None = None,
    x_preconic_user: str | None = Header(default=None, alias="X-Preconic-User"),
):
    u = _user(request, x_preconic_user)
    return {"sessions": await list_sessions(request.app.state.pool, u.company_id, u.user_id, projectId)}


@app.get("/sessions/{session_id}")
async def sessions_get(
    request: Request, session_id: str,
    x_preconic_user: str | None = Header(default=None, alias="X-Preconic-User"),
):
    u = _user(request, x_preconic_user)
    found = await get_session(request.app.state.pool, u.company_id, u.user_id, session_id)
    if found is None:
        raise HTTPException(status_code=404, detail="Conversation not found")
    return found


@app.patch("/sessions/{session_id}")
async def sessions_update(
    request: Request, session_id: str,
    x_preconic_user: str | None = Header(default=None, alias="X-Preconic-User"),
):
    u = _user(request, x_preconic_user)
    body = await request.json()
    title = body.get("title") if isinstance(body.get("title"), str) else None
    pinned = body.get("pinned") if isinstance(body.get("pinned"), bool) else None
    if title is None and pinned is None:
        raise HTTPException(status_code=400, detail="Send a title and/or pinned")
    if not await update_session(request.app.state.pool, u.company_id, u.user_id, session_id, title, pinned):
        raise HTTPException(status_code=404, detail="Conversation not found")
    return {"ok": True}


@app.delete("/sessions/{session_id}")
async def sessions_delete(
    request: Request, session_id: str,
    x_preconic_user: str | None = Header(default=None, alias="X-Preconic-User"),
):
    u = _user(request, x_preconic_user)
    if not await archive_session(request.app.state.pool, u.company_id, u.user_id, session_id):
        raise HTTPException(status_code=404, detail="Conversation not found")
    return {"ok": True}


@app.post("/feedback")
async def feedback(
    request: Request,
    x_preconic_user: str | None = Header(default=None, alias="X-Preconic-User"),
):
    u = _user(request, x_preconic_user)
    body = await request.json()
    try:
        message_id = int(body.get("messageId"))
    except (TypeError, ValueError):
        raise HTTPException(status_code=400, detail="messageId is required") from None
    rating = body.get("rating")
    if rating not in (1, -1):
        raise HTTPException(status_code=400, detail="rating must be 1 or -1")
    comment = body.get("comment") if isinstance(body.get("comment"), str) else None
    if not await save_feedback(request.app.state.pool, u.company_id, u.user_id, message_id, rating, (comment or "")[:2000] or None):
        raise HTTPException(status_code=404, detail="Message not found")
    return {"ok": True}


@app.get("/health")
async def health(request: Request):
    db_ok = False
    try:
        async with request.app.state.pool.acquire() as conn:
            await conn.fetchval("SELECT 1")
        db_ok = True
    except Exception:  # noqa: BLE001
        db_ok = False

    embed_ok = request.app.state.embedder is not None
    llm_ok = request.app.state.llm_client is not None

    ok = db_ok and embed_ok and llm_ok
    llm = request.app.state.llm_client
    return {
        "ok": ok,
        "db": db_ok,
        "embedding_model_loaded": embed_ok,
        "llm_configured": llm_ok,
        "llm_provider": request.app.state.settings.llm_provider,
        "llm_model": getattr(llm, "_model", None) if llm else None,
        "llm_error": request.app.state.llm_error,
    }
