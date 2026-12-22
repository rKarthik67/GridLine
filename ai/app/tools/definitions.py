"""
Phase-1 tool JSON schemas (OpenAI function-calling format) and their URL templates,
per plan §9.1/§9.2.

Route confirmation (checked against api/src/Preconic.Api/Endpoints/*.cs on this branch):
  - GET /projects?search=&stage=         ProjectEndpoints.cs:56
  - GET /versions/{id}/price-roll-up     SummaryEndpoints.cs:51
  - GET /versions/{id}/bid-board         TradeEndpoints.cs:107
  - GET /trades/{id}/scope               ScopeEndpoints.cs:74
  - GET /versions/{id}/alternates        PricingExtrasEndpoints.cs:29
  - GET /versions/{id}/allowances        PricingExtrasEndpoints.cs:120
  - GET /versions/{id}/unit-prices       PricingExtrasEndpoints.cs:221
  - GET /projects/{id}/crew              TeamEndpoints.cs:176
  - GET /versions/{id}/precon-team       PreconEndpoints.cs:64
  - GET /versions/{id}/precon-tasks      PreconEndpoints.cs:167
  - GET /versions/{id}/costs?area=..     TeamEndpoints.cs:432 (area must be 'precon' or 'genreq' -- TeamEndpoints.cs:537)
  - GET /projects/{id}/activity?before=  ProjectEndpoints.cs:373

AI view endpoints (AiEndpoints.cs):
  - GET /ai/projects/{id}/summary
  - GET /ai/trades/{id}/summary

`search_knowledge` is not an HTTP tool -- it is dispatched directly to rag/retrieve.py
inside tools/registry.py.
"""
from __future__ import annotations


def _tool(name: str, description: str, properties: dict, required: list[str]) -> dict:
    return {
        "type": "function",
        "function": {
            "name": name,
            "description": description,
            "parameters": {
                "type": "object",
                "properties": properties,
                "required": required,
            },
        },
    }


TOOL_DEFINITIONS: list[dict] = [
    _tool(
        "find_projects",
        "Search the caller's company's projects by name/number or stage. Use for "
        "\"which project...\" or portfolio-list questions, and to find the projectId of a project "
        "the user names that isn't the one they have open.",
        {
            "query": {"type": "string", "description": "Free-text search on project name, number, client or city."},
            "status": {
                "type": "string",
                "enum": ["lead", "pursuit", "bidding", "submitted", "awarded", "lost"],
                "description": "Optional project stage filter.",
            },
        },
        [],
    ),
    _tool(
        "get_project_summary",
        "Live project header: status, key dates, versions, roll-up total, budget, "
        "variance, and counts (trades, bids posted, gaps). Use for general "
        "\"how's this project doing\" questions.",
        {"projectId": {"type": "integer", "description": "Project id. Leave out to use the project the user has open."}},
        [],
    ),
    _tool(
        "get_price_rollup",
        "Live price roll-up for one version: totals, markups, fee, per-area "
        "breakdown. Amounts are in USD exactly as shown on Price roll-up.",
        {"versionId": {"type": "integer", "description": "Project version id. Leave out to use the version the user has open."}},
        [],
    ),
    _tool(
        "get_bid_board",
        "Live bid board for one version: every trade, its bidders, low bid, "
        "carried bid, and scope-answer coverage.",
        {"versionId": {"type": "integer", "description": "Project version id. Leave out to use the version the user has open."}},
        [],
    ),
    _tool(
        "get_trade_summary",
        "Live numbers for ONE trade in the current project version: every bidder's "
        "base bid, scope adjustments and total, which bid is carried, the lowest "
        "bid, budget and variance, and the reason the carried bid was chosen. Use "
        "this whenever the user asks about a trade's bids, carry, low bidder or "
        "budget. Amounts are in USD exactly as shown on Scope match.",
        {"tradeId": {"type": "integer", "description": "Trade id from get_bid_board. Leave out to use the trade the user has open."}},
        [],
    ),
    _tool(
        "get_trade_scope",
        "Scope lines for one trade and each bidder's answers to them (included/"
        "excluded/clarified, with notes). Use for \"which bidders excluded X\" "
        "or scope-comparison questions.",
        {
            "tradeId": {"type": "integer", "description": "Trade id. Leave out to use the trade the user has open."},
        },
        [],
    ),
    _tool(
        "get_alternates",
        "Alternates and value-engineering options priced for this version.",
        {"versionId": {"type": "integer", "description": "Project version id. Leave out to use the version the user has open."}},
        [],
    ),
    _tool(
        "get_allowances",
        "Allowances (provisional sums) for this version.",
        {"versionId": {"type": "integer", "description": "Project version id. Leave out to use the version the user has open."}},
        [],
    ),
    _tool(
        "get_unit_prices",
        "Unit prices (rates per unit) for this version.",
        {"versionId": {"type": "integer", "description": "Project version id. Leave out to use the version the user has open."}},
        [],
    ),
    _tool(
        "get_crew_plan",
        "Project team/crew plan: staff, hours, rates, actual vs quoted, per diem.",
        {"projectId": {"type": "integer", "description": "Project id. Leave out to use the project the user has open."}},
        [],
    ),
    _tool(
        "get_precon",
        "Preconstruction services for this version: the precon team and the precon "
        "task list, combined.",
        {"versionId": {"type": "integer", "description": "Project version id. Leave out to use the version the user has open."}},
        [],
    ),
    _tool(
        "get_overheads",
        "Project overheads (general requirements) and/or preconstruction cost lines "
        "for this version.",
        {
            "versionId": {"type": "integer", "description": "Project version id. Leave out to use the version the user has open."},
            "area": {
                "type": "string",
                "enum": ["precon", "genreq"],
                "description": "'precon' for preconstruction costs, 'genreq' for project overheads / general requirements.",
            },
        },
        ["area"],
    ),
    _tool(
        "get_activity",
        "Recent activity feed for a project (who changed what, when). Use for "
        "\"who changed...\" / \"what changed since...\" questions.",
        {
            "projectId": {"type": "integer", "description": "Project id. Leave out to use the project the user has open."},
            "before": {"type": "integer", "description": "Optional: only events before this EventId (for paging back)."},
        },
        [],
    ),
    _tool(
        "search_knowledge",
        "Extra on-demand search of product documentation and this project's indexed "
        "content (scope lines, clarifications, notes, proposal text), beyond what was "
        "already retrieved for this turn. Use when the first retrieval wasn't enough.",
        {
            "query": {"type": "string", "description": "Search query."},
            "scope": {
                "type": "string",
                "enum": ["product", "company", "both"],
                "description": "Which corpus to search. Defaults to both.",
            },
        },
        ["query"],
    ),
]


# Maps tool name -> path template + query-string args.
# path_template uses str.format with the tool's args (after the open project/version/trade
# have been filled in for any id the model left out -- see tools/registry.py).
# `query` maps tool arg name -> API query-string name (they differ for find_projects).
TOOL_HTTP_ROUTES: dict[str, dict] = {
    "find_projects": {"path": "/projects", "query": {"query": "search", "status": "stage"}},
    "get_project_summary": {"path": "/ai/projects/{projectId}/summary", "query": {}},
    "get_price_rollup": {"path": "/versions/{versionId}/price-roll-up", "query": {}},
    "get_bid_board": {"path": "/versions/{versionId}/bid-board", "query": {}},
    "get_trade_summary": {"path": "/ai/trades/{tradeId}/summary", "query": {}},
    "get_trade_scope": {"path": "/trades/{tradeId}/scope", "query": {}},
    "get_alternates": {"path": "/versions/{versionId}/alternates", "query": {}},
    "get_allowances": {"path": "/versions/{versionId}/allowances", "query": {}},
    "get_unit_prices": {"path": "/versions/{versionId}/unit-prices", "query": {}},
    "get_crew_plan": {"path": "/projects/{projectId}/crew", "query": {}},
    "get_overheads": {"path": "/versions/{versionId}/costs", "query": {"area": "area"}},
    "get_activity": {"path": "/projects/{projectId}/activity", "query": {"before": "before"}},
}
