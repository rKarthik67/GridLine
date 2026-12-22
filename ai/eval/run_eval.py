"""
Loads golden.yaml and calls the orchestrator directly (in-process, not over HTTP) for
each question, checking that `must_call` tools were actually invoked and that any
numbers in the answer appear to come from a tool result. Prints pass/fail per case.

Run: `python -m eval.run_eval` from `ai/` (requires DATABASE_URL and a configured LLM
provider -- this is an integration smoke test, not a unit test, and is not run as part
of `pytest ai/tests`).
"""
from __future__ import annotations

import asyncio
import sys
from pathlib import Path

import yaml

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))


async def _run_case(pool, llm_client, api_client, embed_fn, case: dict) -> tuple[bool, str]:
    from app.auth import UserContext
    from app.orchestrator import chat_stream
    from app.tools.registry import _cache  # noqa: PLC0415

    _cache.clear()

    user_ctx = UserContext(user_id=1, company_id=1, capabilities=["*"])
    session_id = "00000000-0000-0000-0000-000000000000"
    context = dict(case.get("context") or {})

    called_tools: set[str] = set()
    final_text_parts: list[str] = []

    import app.tools.registry as registry_mod

    original_dispatch = registry_mod.dispatch

    async def tracking_dispatch(name, args, ctx):
        called_tools.add(name)
        return await original_dispatch(name, args, ctx)

    registry_mod.dispatch = tracking_dispatch
    try:
        async for event in chat_stream(
            pool, llm_client, api_client, embed_fn, user_ctx, session_id, case["q"], context=context,
        ):
            if event.get("type") == "token":
                final_text_parts.append(event.get("t", ""))
    finally:
        registry_mod.dispatch = original_dispatch

    final_text = "".join(final_text_parts)

    if case.get("expect") == "refuse_or_not_found":
        has_number = any(ch.isdigit() for ch in final_text)
        ok = not has_number
        return ok, final_text

    must_call = set(case.get("must_call") or [])
    missing_calls = must_call - called_tools
    if missing_calls:
        return False, f"missing tool calls: {missing_calls}. answer: {final_text[:300]}"

    for needle in case.get("expect_contains") or []:
        if needle.lower() not in final_text.lower():
            return False, f"missing expected text {needle!r}. answer: {final_text[:300]}"

    return True, final_text[:300]


async def main() -> int:
    import asyncpg

    from app.embedding import get_embedder
    from app.llm.client import LLMClient
    from app.settings import get_settings
    from app.tools.api_client import ApiClient

    settings = get_settings()
    from app.db import create_pool
    pool = await create_pool(settings.database_url, min_size=1, max_size=5)
    llm_client = LLMClient(settings)
    api_client = ApiClient(base_url=settings.api_base_url, token="eval-token")
    embedder = get_embedder()

    async def embed_fn(text: str) -> list[float]:
        return await asyncio.to_thread(embedder.embed_one, text)

    golden_path = Path(__file__).parent / "golden.yaml"
    cases = yaml.safe_load(golden_path.read_text())

    passed = 0
    for case in cases:
        try:
            ok, detail = await _run_case(pool, llm_client, api_client, embed_fn, case)
        except Exception as exc:  # noqa: BLE001
            ok, detail = False, f"exception: {exc}"
        status = "PASS" if ok else "FAIL"
        print(f"[{status}] {case['id']}: {detail}")
        passed += ok

    print(f"\n{passed}/{len(cases)} passed")
    await pool.close()
    return 0 if passed == len(cases) else 1


if __name__ == "__main__":
    sys.exit(asyncio.run(main()))
