"""
The core chat orchestration loop, ported from the demo's `rag_service.py::chat_stream()`
and re-architected per the plan: retrieval is tenant-filtered in SQL (rag/retrieve.py),
tools are dispatched through tools/registry.py (not a single hardcoded SQL tool), access
control comes from the real `UserContext` (app/auth.py), and citations are emitted as
`citation` SSE events.

SSE event *types* emitted to the browser deliberately match plan §13's exact contract,
since the web app (built by a different agent in parallel) expects exactly these:
`status`, `token`, `citation`, `done`, `error` -- plus one internal-only type,
`keepalive`, which main.py must translate into a raw `": keepalive\n\n"` SSE comment
line (not a `data:` event) so intermediaries/clients don't choke on an unknown event
type while still resetting their idle timeout during a slow tool round.

Anything from the old demo's richer internal event set (ultrathink/stats/sources/
tool_call/tool_result) is folded into `status` text messages instead of being its own
event type, since those are not part of the agreed frontend contract.

Flat (non-recursive) tool loop: up to 6 rounds (12 in deep-analysis/"ultrathink" mode),
20s per tool call, 120s for the whole answer. The whole generator is wrapped in
try/except so a crash still yields an `error` event followed by a terminal `done`
event -- the frontend's reader loop must always see `done`.

Project awareness: main.py resolves the open project/version/trade through the API as the
user (app/project_context.py) before calling chat_stream; the names go into the system
prompt and the ids become tool defaults, so "this project" always means the one open.

Citations: (1) every successful tool call on the open project links to the screen that
shows the same numbers (Price roll-up, Bid board, Scope match ...); (2) retrieved
knowledge blocks are cited only when the answer references them as [n].
"""
from __future__ import annotations

import asyncio
import json
import re
import time
from typing import Any, AsyncIterator

from app.history import save_message, save_tool_call, save_usage
from app.project_context import ProjectContext
from app.rag.prompts import build_system_prompt, format_context_block, ordered_chunks
from app.rag.retrieve import retrieve
from app.tools.definitions import TOOL_DEFINITIONS
from app.tools.registry import ToolContext, dispatch, with_defaults
from app.logs import get_logger

log = get_logger("preconic_ai.chat")

MAX_TOOL_ROUNDS = 6
MAX_TOOL_ROUNDS_ULTRA = 12
TOOL_TIMEOUT_SECONDS = 20
ANSWER_TIMEOUT_SECONDS = 120
MAX_HISTORY_TURNS = 10

ULTRATHINK_TRIGGER = "ultrathink"

TOOL_STATUS = {
    "find_projects": "Searching your projects",
    "get_project_summary": "Reading the project summary",
    "get_price_rollup": "Reading the Price roll-up",
    "get_bid_board": "Reading the Bid board",
    "get_trade_summary": "Reading the trade's bids",
    "get_trade_scope": "Reading the Scope match lines",
    "get_alternates": "Reading Alternates & VE",
    "get_allowances": "Reading Allowances",
    "get_unit_prices": "Reading Unit prices",
    "get_crew_plan": "Reading the Crew plan",
    "get_precon": "Reading Precon services",
    "get_overheads": "Reading Project overheads",
    "get_activity": "Reading the activity log",
    "search_knowledge": "Searching documents and notes",
}


def _tool_status(name: str) -> str:
    return TOOL_STATUS.get(name, f"Running {name}") + "\u2026"


def _strip_ultrathink(message: str) -> tuple[str, bool]:
    lowered = message.lower()
    idx = lowered.find(ULTRATHINK_TRIGGER)
    if idx == -1:
        return message, False
    cleaned = (message[:idx] + message[idx + len(ULTRATHINK_TRIGGER):]).strip()
    return (cleaned or message), True


CITATION_REF = re.compile(r"\[(\d{1,2})\]")


def _chunk_citation(chunk) -> dict | None:
    """In-app links ("/p/...", "/admin/...") are clickable in the panel; product docs get a
    "doc:" url so the panel shows them as a plain source label instead of a broken link."""
    label = chunk.title or chunk.source_key
    if not label:
        return None
    url = chunk.url or chunk.source_key
    if not str(url).startswith("/"):
        url = f"doc:{url}"
    return {"label": label, "url": url}


async def chat_stream(
    pool,
    llm_client,
    api_client,
    embed_fn,
    user_ctx,
    session_id: str,
    user_message: str,
    context: dict | None = None,
    history: list[dict] | None = None,
    project_ctx: ProjectContext | None = None,
) -> AsyncIterator[dict]:
    """Public entry point. Always terminates with a `done` event."""
    t0 = time.monotonic()
    done_emitted = False
    try:
        async with asyncio.timeout(ANSWER_TIMEOUT_SECONDS):
            async for event in _chat_stream_inner(
                pool, llm_client, api_client, embed_fn, user_ctx, session_id,
                user_message, context or {}, history or [], project_ctx or ProjectContext(),
            ):
                if event.get("type") == "done":
                    done_emitted = True
                yield event
    except TimeoutError:
        log.warning("answer timed out after %d s · session %s", ANSWER_TIMEOUT_SECONDS, session_id)
        yield {"type": "error", "message": "The assistant took too long to answer. Please try again."}
    except Exception as exc:  # noqa: BLE001
        log.exception("answer failed · session %s", session_id)
        yield {"type": "error", "message": f"Something went wrong: {exc}"}
    finally:
        if not done_emitted:
            yield {"type": "done", "sessionId": session_id, "total_ms": int((time.monotonic() - t0) * 1000)}


async def _chat_stream_inner(
    pool, llm_client, api_client, embed_fn, user_ctx, session_id, user_message, context, history, pc,
) -> AsyncIterator[dict]:
    t0 = time.monotonic()
    cleaned_message, is_ultra = _strip_ultrathink(user_message)

    if is_ultra:
        yield {"type": "status", "text": "Deep analysis mode: taking extra tool rounds to check every detail."}

    max_rounds = MAX_TOOL_ROUNDS_ULTRA if is_ultra else MAX_TOOL_ROUNDS
    thinking_budget = 10000 if is_ultra else 0
    max_tokens = 16000 if is_ultra else 8192

    # Only ids the API confirmed this user can open are used from here on (project_context.resolve).
    project_id = pc.project_id if pc.resolved else None
    page = pc.page
    trade_id = pc.trade_id

    yield {"type": "status", "text": pc.status_text()}
    log.info("project: %s", pc.describe() or (pc.note or "none open"))

    chunks = await retrieve(
        pool, embed_fn, cleaned_message,
        company_id=user_ctx.company_id, project_id=project_id,
        page=page, trade_id=trade_id, k=12,
    )
    numbered = ordered_chunks(chunks)
    log.info("retrieved %d knowledge chunks (%s)", len(chunks), ", ".join(c.title or c.source_key for c in numbered[:5]) or "-")

    citations: list[dict] = []
    seen_citation_urls: set[str] = set()

    def add_citation(citation: dict | None):
        if citation and citation["url"] not in seen_citation_urls:
            seen_citation_urls.add(citation["url"])
            citations.append(citation)
            return citation
        return None

    # What the user had open, with names -- stored with the message so history shows it.
    saved_context = {
        **{k: v for k, v in context.items() if v is not None},
        **({"projectNo": pc.project_no, "projectName": pc.project_name, "versionNo": pc.version_no,
            "tradeName": pc.trade_name} if pc.resolved else {}),
    }
    await save_message(pool, session_id, "user", cleaned_message, context=saved_context)

    system_prompt = build_system_prompt(
        user_name=user_ctx.name or f"user #{user_ctx.user_id}",
        company_name=user_ctx.company_name or f"company #{user_ctx.company_id}",
        today=time.strftime("%Y-%m-%d"),
        project_context=pc.describe(),
        is_ultra=is_ultra,
        project_facts=pc.facts(),
        project_note=pc.note,
    )
    knowledge_block = format_context_block(chunks)

    messages: list[dict] = [
        {"role": "system", "content": system_prompt},
        {"role": "system", "content": f"Retrieved knowledge for this question:\n\n{knowledge_block}"},
    ]
    for turn in history[-(MAX_HISTORY_TURNS * 2):]:
        messages.append({"role": turn["role"], "content": turn["content"]})
    messages.append({"role": "user", "content": cleaned_message})

    tool_ctx = ToolContext(
        session_id=session_id, api_client=api_client, pool=pool, embed_fn=embed_fn,
        company_id=user_ctx.company_id, project_id=project_id, page=page, trade_id=trade_id,
        defaults=pc.defaults(),
    )

    final_text_parts: list[str] = []
    model_name = getattr(llm_client, "_model", None) or getattr(llm_client, "provider", "unknown")
    hit_round_limit = False

    for depth in range(max_rounds + 1):
        round_text = ""
        round_tool_calls: list[dict] = []
        thinking_shown = False

        async for kind, payload in llm_client.stream_chat(
            messages, tools=TOOL_DEFINITIONS, temperature=0.2,
            max_tokens=max_tokens, thinking_budget=thinking_budget,
        ):
            if kind == "text":
                round_text += payload
                final_text_parts.append(payload)
                yield {"type": "token", "t": payload}
            elif kind == "thinking":
                # extended-thinking content is never sent to the client — only a status line, once per round
                if not thinking_shown:
                    thinking_shown = True
                    yield {"type": "status", "text": "Thinking it through\u2026"}
                continue
            elif kind == "tool_call":
                round_tool_calls.append(payload)
            elif kind == "done":
                pass

        if not round_tool_calls:
            break

        if depth >= max_rounds:
            hit_round_limit = True
            break

        yield {"type": "keepalive"}

        tool_results = []
        for call in round_tool_calls:
            yield {"type": "status", "text": _tool_status(call["name"])}
            try:
                result = await asyncio.wait_for(
                    dispatch(call["name"], call["input"], tool_ctx), timeout=TOOL_TIMEOUT_SECONDS
                )
            except asyncio.TimeoutError:
                result = {"error": "timeout", "message": f"{call['name']} timed out after {TOOL_TIMEOUT_SECONDS}s."}
                tool_ctx.call_log.append(
                    {
                        "tool": call["name"], "args": call["input"], "status": None,
                        "duration_ms": TOOL_TIMEOUT_SECONDS * 1000, "result_chars": 0, "error": "timeout",
                    }
                )

            tool_results.append({"id": call["id"], "content": json.dumps(result, default=str)})

            if isinstance(result, dict) and "error" not in result:
                added = add_citation(pc.citation_for_tool(call["name"], with_defaults(call["input"] or {}, tool_ctx)))
                if added:
                    yield {"type": "citation", **added}

        llm_client.append_tool_interaction(messages, round_text, round_tool_calls, tool_results)
        yield {"type": "keepalive"}

    final_text = "".join(final_text_parts)

    # Knowledge blocks the answer actually cited as [n].
    for ref in dict.fromkeys(int(m) for m in CITATION_REF.findall(final_text)):
        if 1 <= ref <= len(numbered):
            added = add_citation(_chunk_citation(numbered[ref - 1]))
            if added:
                yield {"type": "citation", **added}

    if hit_round_limit:
        final_text += "\n\n*(Stopped after the maximum number of tool-call rounds; the answer above may be incomplete.)*"
        yield {"type": "token", "t": "\n\n*(Stopped after the maximum number of tool-call rounds; the answer above may be incomplete.)*"}

    assistant_msg_id = await save_message(pool, session_id, "assistant", final_text, citations=citations, context=context)

    for call_info in tool_ctx.call_log:
        await save_tool_call(
            pool, assistant_msg_id, call_info["tool"], call_info["args"],
            call_info["status"], call_info["duration_ms"], call_info["result_chars"], call_info["error"],
        )

    # Rough token estimate (char/4) since we stream manually and don't always get a
    # provider usage object back; good enough for cost tracking, not billing-precise.
    input_chars = sum(len(m.get("content") or "") for m in messages if isinstance(m.get("content"), str))
    input_tokens_est = input_chars // 4
    output_tokens_est = len(final_text) // 4

    await save_usage(pool, user_ctx.company_id, user_ctx.user_id, assistant_msg_id, str(model_name), input_tokens_est, output_tokens_est)

    log.info("answer → %d chars · %d tool calls · %d citations · ~%d in / ~%d out tokens · %d ms · message %s · model %s",
             len(final_text), len(tool_ctx.call_log), len(citations), input_tokens_est, output_tokens_est,
             int((time.monotonic() - t0) * 1000), assistant_msg_id, model_name)
    yield {
        "type": "done",
        "messageId": assistant_msg_id,
        "sessionId": session_id,
        "usage": {"in": input_tokens_est, "out": output_tokens_est},
        "total_ms": int((time.monotonic() - t0) * 1000),
    }
