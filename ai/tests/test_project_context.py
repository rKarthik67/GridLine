"""Project awareness: resolving the open project through the API, tool id defaults,
citation links, and the tool-dispatch fix (HTTP tools were registered without their name)."""
from __future__ import annotations

import asyncio

from app.history import make_title
from app.project_context import ProjectContext, resolve
from app.tools.registry import ToolContext, dispatch, with_defaults

SUMMARY = {
    "projectId": 10, "projectNo": "EST-26100", "projectName": "Harborview Mixed-Use Tower", "stage": "bidding",
    "clientName": "Harborview Development", "city": "Norfolk", "stateCode": "VA",
    "version": {"versionId": 11, "versionNo": 1, "versionLabel": "Base bid", "status": "draft"},
}
TRADE = {"tradeId": 379, "csiCode": "09 21 16", "tradeName": "Drywall"}


class FakeApi:
    def __init__(self, allowed=True):
        self.allowed = allowed
        self.calls: list[tuple[str, dict | None]] = []

    async def get(self, path, params=None):
        self.calls.append((path, params))
        if not self.allowed:
            return {"error": "no_access", "message": "no"}
        if path == "/ai/projects/10/summary":
            return SUMMARY
        if path == "/ai/trades/379/summary":
            return TRADE
        return {"path": path, "params": params}


def run(coro):
    return asyncio.run(coro)


def test_resolve_names_the_project_version_and_trade():
    pc = run(resolve(FakeApi(), {"projectId": 10, "versionId": 11, "page": "scope-match", "tradeId": 379}))
    assert pc.resolved
    text = pc.describe()
    assert "Harborview Mixed-Use Tower (EST-26100, projectId=10)" in text
    assert 'version v1 "Base bid" (versionId=11)' in text
    assert "page Scope match" in text
    assert "trade 09 21 16 Drywall (tradeId=379)" in text
    assert pc.defaults() == {"projectId": 10, "versionId": 11, "tradeId": 379}
    assert pc.status_text() == "Looking at Harborview Mixed-Use Tower \u00b7 Scope match \u00b7 09 21 16 Drywall"


def test_resolve_project_the_user_cannot_open_is_ignored():
    pc = run(resolve(FakeApi(allowed=False), {"projectId": 10, "versionId": 11}))
    assert not pc.resolved
    assert pc.describe() is None
    assert pc.defaults() == {}
    assert pc.note


def test_resolve_without_project():
    api = FakeApi()
    pc = run(resolve(api, {}))
    assert not pc.resolved and api.calls == []


def test_citation_links_only_for_the_open_version():
    pc = run(resolve(FakeApi(), {"projectId": 10, "versionId": 11, "tradeId": 379}))
    assert pc.citation_for_tool("get_bid_board", {"versionId": 11}) == {"label": "Bid board", "url": "/p/EST-26100/v/1/bid-board"}
    assert pc.citation_for_tool("get_trade_summary", {"tradeId": 379})["url"] == "/p/EST-26100/v/1/scope-match?trade=379"
    assert pc.citation_for_tool("get_bid_board", {"versionId": 99}) is None  # another version: no link
    assert ProjectContext().citation_for_tool("get_bid_board", {}) is None


def _ctx(api, defaults):
    return ToolContext(session_id="s-" + str(id(api)), api_client=api, pool=None, embed_fn=None,
                       company_id=1, project_id=defaults.get("projectId"), defaults=defaults)


def test_http_tools_dispatch_and_fill_open_project_ids():
    api = FakeApi()
    result = run(dispatch("get_bid_board", {}, _ctx(api, {"projectId": 10, "versionId": 11})))
    assert "error" not in result, result
    assert api.calls[-1][0] == "/versions/11/bid-board"


def test_tool_without_id_and_no_open_project_explains():
    result = run(dispatch("get_price_rollup", {}, _ctx(FakeApi(), {})))
    assert result["error"] == "missing_id"


def test_find_projects_maps_to_api_query_names():
    api = FakeApi()
    run(dispatch("find_projects", {"query": "harbor", "status": "bidding"}, _ctx(api, {"projectId": 10})))
    assert api.calls[-1] == ("/projects", {"search": "harbor", "stage": "bidding"})


def test_with_defaults_keeps_explicit_ids():
    ctx = _ctx(FakeApi(), {"projectId": 10, "versionId": 11})
    assert with_defaults({"versionId": 5}, ctx) == {"versionId": 5, "projectId": 10}


def test_make_title():
    assert make_title("  How is\nthis project   doing? ") == "How is this project doing?"
    assert len(make_title("x" * 200)) == 80
