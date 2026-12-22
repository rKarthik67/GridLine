import pytest

from app.tools.api_client import ApiClient
from app.tools.registry import MAX_RESULT_CHARS, ToolContext, _HANDLERS, _cache, dispatch, trim_result


@pytest.mark.asyncio
async def test_allow_list_rejects_unknown_path():
    client = ApiClient(base_url="http://app:8080/api", token="t")
    result = await client.get("/admin/delete-everything")
    assert result["error"] == "not_allowed"


@pytest.mark.asyncio
async def test_allow_list_accepts_known_path_pattern():
    # We don't want a real network call in a unit test -- just confirm the path
    # matcher itself doesn't reject a known-good pattern before it tries httpx.
    from app.tools.api_client import _path_allowed

    assert _path_allowed("/versions/123/price-roll-up")
    assert _path_allowed("/projects")
    assert not _path_allowed("/admin/company")
    assert not _path_allowed("/versions/123/price-roll-up/../../admin")


def _make_ctx(session_id: str) -> ToolContext:
    async def embed_fn(text):
        return [0.0]

    return ToolContext(
        session_id=session_id,
        api_client=None,
        pool=None,
        embed_fn=embed_fn,
        company_id=1,
        project_id=None,
    )


@pytest.mark.asyncio
async def test_cache_hit_within_ttl_avoids_redispatch():
    call_count = {"n": 0}

    async def fake_handler(args, ctx):
        call_count["n"] += 1
        return {"ok": True, "n": call_count["n"]}

    _HANDLERS["_test_echo"] = fake_handler
    try:
        ctx = _make_ctx("session-a")
        first = await dispatch("_test_echo", {"x": 1}, ctx)
        second = await dispatch("_test_echo", {"x": 1}, ctx)
        assert first == second
        assert call_count["n"] == 1  # second call was served from cache

        # Different args -> cache miss -> handler runs again.
        third = await dispatch("_test_echo", {"x": 2}, ctx)
        assert call_count["n"] == 2
        assert third["n"] == 2
    finally:
        del _HANDLERS["_test_echo"]
        _cache.clear()


@pytest.mark.asyncio
async def test_unknown_tool_returns_error_without_raising():
    ctx = _make_ctx("session-b")
    result = await dispatch("not_a_real_tool", {}, ctx)
    assert result["error"] == "unknown_tool"
    assert ctx.call_log[-1]["error"] == "unknown_tool"


def test_trim_result_truncates_long_list_with_and_n_more():
    data = {"items": [f"item-{i}" for i in range(2000)]}
    trimmed = trim_result(data, max_chars=200)

    import json

    assert len(json.dumps(trimmed)) <= 400  # should be meaningfully smaller than the original
    last_entry = trimmed["items"][-1]
    assert "more" in last_entry
    assert any(ch.isdigit() for ch in last_entry)


def test_trim_result_leaves_small_results_untouched():
    data = {"a": 1, "b": "small"}
    assert trim_result(data) == data


def test_trim_result_handles_nested_lists():
    data = {"trades": [{"name": f"trade{i}", "bids": list(range(200))} for i in range(50)]}
    trimmed = trim_result(data, max_chars=MAX_RESULT_CHARS)
    import json

    assert len(json.dumps(trimmed, default=str)) <= MAX_RESULT_CHARS * 3  # bounded, not necessarily exact
