"""
asyncpg-based persistence against the `ai` schema (ai.chat_session / chat_message /
tool_call / usage / feedback), replacing the demo's pyodbc -> SQL Server chat history
service. Always keyed by the real `company_id`/`user_id` from `UserContext`
(app/auth.py), never a demo sentinel user.

Ownership: every read/write that takes a session id or message id from the client also
checks `company_id` + `user_id`, so one user can never read, continue, rename or delete
another user's conversation by guessing/replaying an id.
"""
from __future__ import annotations

import json
import uuid
from typing import Any

TITLE_MAX = 80


def _as_uuid(value: str | None) -> uuid.UUID | None:
    if not value:
        return None
    try:
        return uuid.UUID(str(value))
    except (ValueError, TypeError):
        return None


def make_title(message: str) -> str:
    """First line of the first question, trimmed to TITLE_MAX characters."""
    first = " ".join(message.strip().split())
    return first if len(first) <= TITLE_MAX else first[: TITLE_MAX - 1].rstrip() + "\u2026"


async def create_session(
    pool, company_id: int, user_id: int, project_id: int | None,
    title: str | None = None, session_id: str | None = None,
) -> str:
    """Return a session id this user owns.

    The web client generates its own `sessionId` (a client-side uuid) up front and sends
    it on every message, including the first. So:
      - unknown id            -> created with that id (first message of a new chat)
      - id owned by this user -> reused (follow-up message); title filled if still empty
      - id owned by someone else, archived, or not a uuid -> a NEW session id is minted
        and returned; the caller sends it back in the `done` event so the client switches.
    """
    sid = _as_uuid(session_id)
    async with pool.acquire() as conn:
        if sid is not None:
            row = await conn.fetchrow(
                "SELECT company_id, user_id, archived_at, title FROM ai.chat_session WHERE session_id = $1", sid,
            )
            if row is None:
                await conn.execute(
                    """
                    INSERT INTO ai.chat_session (session_id, company_id, user_id, project_id, title)
                    VALUES ($1, $2, $3, $4, $5)
                    """,
                    sid, company_id, user_id, project_id, title,
                )
                return str(sid)
            if row["company_id"] == company_id and row["user_id"] == user_id and row["archived_at"] is None:
                if not row["title"] and title:
                    await conn.execute("UPDATE ai.chat_session SET title = $2 WHERE session_id = $1", sid, title)
                return str(sid)
        new_id = await conn.fetchval(
            """
            INSERT INTO ai.chat_session (company_id, user_id, project_id, title)
            VALUES ($1, $2, $3, $4)
            RETURNING session_id
            """,
            company_id, user_id, project_id, title,
        )
        return str(new_id)


async def save_message(
    pool,
    session_id: str,
    role: str,
    content: str,
    citations: list[dict] | None = None,
    context: dict | None = None,
) -> int:
    async with pool.acquire() as conn:
        row = await conn.fetchrow(
            """
            INSERT INTO ai.chat_message (session_id, role, content, citations, context)
            VALUES ($1, $2, $3, $4, $5)
            RETURNING message_id
            """,
            _as_uuid(session_id), role, content,
            json.dumps(citations) if citations is not None else None,
            json.dumps(context) if context is not None else None,
        )
        await conn.execute(
            "UPDATE ai.chat_session SET updated_at = now() WHERE session_id = $1", _as_uuid(session_id)
        )
        return row["message_id"]


async def save_tool_call(
    pool,
    message_id: int,
    tool: str,
    args: dict,
    status: int | None,
    duration_ms: int | None,
    result_chars: int | None,
    error: str | None,
) -> None:
    async with pool.acquire() as conn:
        await conn.execute(
            """
            INSERT INTO ai.tool_call (message_id, tool, args, status, duration_ms, result_chars, error)
            VALUES ($1, $2, $3, $4, $5, $6, $7)
            """,
            message_id, tool, json.dumps(args), status, duration_ms, result_chars, error,
        )


async def save_usage(
    pool,
    company_id: int,
    user_id: int,
    message_id: int | None,
    model: str,
    input_tokens: int | None,
    output_tokens: int | None,
    cost_usd: float | None = None,
) -> None:
    async with pool.acquire() as conn:
        await conn.execute(
            """
            INSERT INTO ai.usage (company_id, user_id, message_id, model, input_tokens, output_tokens, cost_usd)
            VALUES ($1, $2, $3, $4, $5, $6, $7)
            """,
            company_id, user_id, message_id, model, input_tokens, output_tokens, cost_usd,
        )


async def get_recent_messages(pool, session_id: str, limit: int = 20) -> list[dict[str, Any]]:
    """Last `limit` messages of a session, oldest first (for the model's history).
    Only call with a session id that already went through create_session (ownership checked)."""
    async with pool.acquire() as conn:
        rows = await conn.fetch(
            """
            SELECT message_id, role, content, citations, context, created_at
            FROM ai.chat_message
            WHERE session_id = $1
            ORDER BY created_at DESC, message_id DESC
            LIMIT $2
            """,
            _as_uuid(session_id), limit,
        )
    return [dict(r) for r in reversed(rows)]


def _jsonish(value):
    if value is None or not isinstance(value, str):
        return value
    try:
        return json.loads(value)
    except ValueError:
        return None


async def list_sessions(
    pool, company_id: int, user_id: int, project_id: int | None = None, limit: int = 50,
) -> list[dict[str, Any]]:
    """The user's conversations, pinned first then most recent. With `project_id`, only
    conversations started on that project (plus pinned ones from anywhere)."""
    async with pool.acquire() as conn:
        rows = await conn.fetch(
            """
            SELECT s.session_id, coalesce(s.title, 'New conversation') AS title, s.pinned, s.project_id,
                   s.created_at, s.updated_at,
                   (SELECT count(*) FROM ai.chat_message m WHERE m.session_id = s.session_id) AS message_count
            FROM ai.chat_session s
            WHERE s.company_id = $1 AND s.user_id = $2 AND s.archived_at IS NULL
              AND EXISTS (SELECT 1 FROM ai.chat_message m WHERE m.session_id = s.session_id)
              AND ($3::bigint IS NULL OR s.project_id = $3 OR s.pinned)
            ORDER BY s.pinned DESC, s.updated_at DESC
            LIMIT $4
            """,
            company_id, user_id, project_id, limit,
        )
    return [
        {
            "sessionId": str(r["session_id"]), "title": r["title"], "pinned": r["pinned"],
            "projectId": r["project_id"], "createdAt": r["created_at"].isoformat(),
            "updatedAt": r["updated_at"].isoformat(), "messageCount": r["message_count"],
        }
        for r in rows
    ]


async def get_session(pool, company_id: int, user_id: int, session_id: str) -> dict[str, Any] | None:
    """One conversation with all its messages, or None if it isn't this user's."""
    sid = _as_uuid(session_id)
    if sid is None:
        return None
    async with pool.acquire() as conn:
        head = await conn.fetchrow(
            """
            SELECT session_id, coalesce(title, 'New conversation') AS title, pinned, project_id, created_at, updated_at
            FROM ai.chat_session
            WHERE session_id = $1 AND company_id = $2 AND user_id = $3 AND archived_at IS NULL
            """,
            sid, company_id, user_id,
        )
        if head is None:
            return None
        rows = await conn.fetch(
            """
            SELECT m.message_id, m.role, m.content, m.citations, m.context, m.created_at, f.rating
            FROM ai.chat_message m
            LEFT JOIN ai.feedback f ON f.message_id = m.message_id
            WHERE m.session_id = $1
            ORDER BY m.created_at, m.message_id
            """,
            sid,
        )
    return {
        "sessionId": str(head["session_id"]), "title": head["title"], "pinned": head["pinned"],
        "projectId": head["project_id"], "createdAt": head["created_at"].isoformat(),
        "updatedAt": head["updated_at"].isoformat(),
        "messages": [
            {
                "messageId": r["message_id"], "role": r["role"], "content": r["content"],
                "citations": _jsonish(r["citations"]) or [], "context": _jsonish(r["context"]),
                "createdAt": r["created_at"].isoformat(), "rating": r["rating"],
            }
            for r in rows
        ],
    }


async def update_session(
    pool, company_id: int, user_id: int, session_id: str,
    title: str | None = None, pinned: bool | None = None,
) -> bool:
    sid = _as_uuid(session_id)
    if sid is None:
        return False
    clean_title = make_title(title) if title and title.strip() else None
    async with pool.acquire() as conn:
        result = await conn.execute(
            """
            UPDATE ai.chat_session
            SET title = coalesce($4, title), pinned = coalesce($5, pinned)
            WHERE session_id = $1 AND company_id = $2 AND user_id = $3 AND archived_at IS NULL
            """,
            sid, company_id, user_id, clean_title, pinned,
        )
    return result.endswith(" 1")


async def archive_session(pool, company_id: int, user_id: int, session_id: str) -> bool:
    """Soft delete: hidden from the list and can't be continued; rows kept for audit/usage."""
    sid = _as_uuid(session_id)
    if sid is None:
        return False
    async with pool.acquire() as conn:
        result = await conn.execute(
            """
            UPDATE ai.chat_session SET archived_at = now()
            WHERE session_id = $1 AND company_id = $2 AND user_id = $3 AND archived_at IS NULL
            """,
            sid, company_id, user_id,
        )
    return result.endswith(" 1")


async def save_feedback(
    pool, company_id: int, user_id: int, message_id: int, rating: int, comment: str | None = None,
) -> bool:
    """Thumbs up (1) / down (-1) on an assistant message in one of this user's conversations."""
    async with pool.acquire() as conn:
        owned = await conn.fetchval(
            """
            SELECT 1 FROM ai.chat_message m JOIN ai.chat_session s ON s.session_id = m.session_id
            WHERE m.message_id = $1 AND m.role = 'assistant' AND s.company_id = $2 AND s.user_id = $3
            """,
            message_id, company_id, user_id,
        )
        if not owned:
            return False
        await conn.execute(
            """
            INSERT INTO ai.feedback (message_id, user_id, rating, comment)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT (message_id) DO UPDATE SET rating = EXCLUDED.rating, comment = EXCLUDED.comment, created_at = now()
            """,
            message_id, user_id, rating, comment,
        )
    return True
